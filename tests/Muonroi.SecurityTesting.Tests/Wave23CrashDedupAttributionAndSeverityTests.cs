using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

public sealed class Wave23CrashDedupAttributionAndSeverityTests
{
    [Fact]
    public async Task I3_Controlled500Base64Bug_DeduplicatesCrossRuleToSingleMediumFindingAttributedToNonce()
    {
        using MuonroiSecurityWebAppFactory<Wave23TurnstileStartup> factory = new(new MuonroiSecurityTestOptions
        {
            EnvironmentName = Environments.Production,
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableDeepRuntimeSimulation = true,
            EnableIlBranchSeedFuzzing = true,
            EnableCoverageGuidedFuzzing = true,
            EnablePairwiseMultiFieldMutations = true,
            MaxBoundaryMutationsPerEndpoint = 24,
            MaxCoverageFuzzIterations = 20,
            MaxSimulationRequests = 80,
            SimulationSeed = 0x23232323UL
        });

        using HttpClient client = factory.CreateSecurityClient();

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave23TurnstileApp",
            Posture = new MApiRuntimePostureMetadata { EnvironmentName = Environments.Production },
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/auth/turnstile-token",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/auth/turnstile-token",
                        ControllerTypeName = typeof(Wave23TurnstileController).FullName,
                        ActionMethodName = nameof(Wave23TurnstileController.IssueToken),
                        RequestBodyTypeName = typeof(Wave23TurnstileRequest).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor { FieldPath = "Difficulty", TypeName = typeof(int).FullName! },
                            new MFieldConstraintDescriptor { FieldPath = "Nonce", TypeName = typeof(string).FullName! }
                        ]
                    }
                }
            ]
        };

        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Client = client,
            Graph = graph,
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        // 1. Run ValidationCoverageRunner (MSEC003)
        ValidationCoverageRunner boundaryRunner = new();
        ValidationCoverageRunResult boundaryResult = await boundaryRunner.RunAsync(factory, graph, factory.SecurityOptions);

        MSecurityFinding boundaryFinding = boundaryResult.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC003
            && f.EndpointId == "POST /api/v1/auth/turnstile-token").Subject;
        boundaryFinding.LocationMember.Should().Be("Nonce");
        boundaryFinding.Severity.Should().Be(MSecuritySeverity.Medium);
        boundaryFinding.Evidence.Should().Contain("ServerException=FormatException");
        boundaryFinding.Evidence.Should().Contain("LeakedStackTrace=False");

        // 2. Run BranchGuidedFuzzSimulationModule (MSEC307) — MUST isolate Nonce via baseline ablation, NEVER blame Difficulty!
        BranchGuidedFuzzSimulationModule branchModule = new(factory.SecurityOptions);
        SecurityDeepSimulationModuleResult branchResult = await branchModule.ExecuteAsync(context);

        MSecurityFinding branchFinding = branchResult.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "POST /api/v1/auth/turnstile-token").Subject;
        branchFinding.Severity.Should().Be(MSecuritySeverity.Medium);
        branchFinding.Evidence.Should().Contain("Field=Nonce");
        branchFinding.Evidence.Should().Contain("CausalAttribution=VerifiedByBaselineAblation");
        branchFinding.Evidence.Should().NotContain("Field=Difficulty");
        branchFinding.Message.Should().NotContain("Difficulty='-2'");

        // 3. Run CoverageGuidedFuzzEngine (MSEC307)
        CoverageGuidedFuzzEngine coverageEngine = new(factory.SecurityOptions);
        SecurityDeepSimulationModuleResult coverageResult = await coverageEngine.ExecuteAsync(context);

        MSecurityFinding coverageFinding = coverageResult.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "POST /api/v1/auth/turnstile-token").Subject;
        coverageFinding.Severity.Should().Be(MSecuritySeverity.Medium);

        // 4. Consolidate all findings -> EXACTLY 1 canonical finding survives!
        List<MSecurityFinding> combined =
        [
            .. boundaryResult.Findings,
            .. branchResult.Findings,
            .. coverageResult.Findings
        ];
        combined.Count.Should().Be(3);

        SecurityAuditOrchestrator.ConsolidateFindings(combined);

        MSecurityFinding canonical = combined.Should().ContainSingle().Subject;
        canonical.EndpointId.Should().Be("POST /api/v1/auth/turnstile-token");
        canonical.Severity.Should().Be(MSecuritySeverity.Medium);
        canonical.Evidence.Should().Contain("Field=Nonce");
        canonical.Evidence.Should().NotContain("Field=Difficulty");
        canonical.Evidence.Should().Contain("ServerException=FormatException");
        canonical.Evidence.Should().Contain("AlsoTriggeredBy=[");
    }

    [Fact]
    public async Task I3_UnconditionalBaselineCrash_AttributesToBaselinePayload_NeverUnrelatedField()
    {
        using MuonroiSecurityWebAppFactory<Wave23AlwaysCrashStartup> factory = new(new MuonroiSecurityTestOptions
        {
            EnvironmentName = Environments.Production,
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableDeepRuntimeSimulation = true,
            EnableIlBranchSeedFuzzing = true,
            MaxSimulationRequests = 40
        });

        using HttpClient client = factory.CreateSecurityClient();

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave23AlwaysCrashApp",
            Posture = new MApiRuntimePostureMetadata { EnvironmentName = Environments.Production },
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/always-crash",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/always-crash",
                        ControllerTypeName = typeof(Wave23AlwaysCrashController).FullName,
                        ActionMethodName = nameof(Wave23AlwaysCrashController.Execute),
                        RequestBodyTypeName = typeof(Wave23TurnstileRequest).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Client = client,
            Graph = graph,
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        BranchGuidedFuzzSimulationModule branchModule = new(factory.SecurityOptions);
        SecurityDeepSimulationModuleResult result = await branchModule.ExecuteAsync(context);

        MSecurityFinding finding = result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "POST /api/v1/always-crash").Subject;
        finding.Severity.Should().Be(MSecuritySeverity.Medium);
        finding.Evidence.Should().Contain("Field=BaselinePayload");
        finding.Evidence.Should().Contain("CausalAttribution=UnmutatedBaselineCrashed");
        finding.Evidence.Should().NotContain("Field=Difficulty");
    }

    [Fact]
    public void I3_ConsolidateFindings_DoesNotMergeDistinctExceptions_DistinctTopAppFrames_OrLatencyAnomalies()
    {
        const string endpointId = "POST /api/v1/orders/process";

        List<MSecurityFinding> findings =
        [
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC003,
                Severity = MSecuritySeverity.Medium,
                CweId = "CWE-20",
                EndpointId = endpointId,
                LocationMember = "Nonce",
                Message = "Format crash on Nonce.",
                Evidence = "Cause=ApplicationUnhandledError; Field=Nonce; ServerException=FormatException: Invalid Base-64; LeakedStackTrace=False",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Medium,
                CweId = "CWE-755",
                EndpointId = endpointId,
                LocationMember = "Process",
                Message = "InvalidOperation crash on Mode.",
                Evidence = "Cause=ApplicationUnhandledError; Field=Mode; SeedKind=IlStringBody; ServerException=InvalidOperationException: Sequence contains no elements; LeakedStackTrace=False",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Medium,
                CweId = "CWE-400",
                EndpointId = endpointId,
                LocationMember = "Process",
                Message = "Latency anomaly.",
                Evidence = "ElapsedMs=4200; ThresholdMs=3000; Mutation=Mode=SLOW",
                IsRuntimeFinding = true
            }
        ];

        SecurityAuditOrchestrator.ConsolidateFindings(findings);

        findings.Should().HaveCount(3, "FormatException, InvalidOperationException, and CWE-400 latency anomaly are distinct issues and must never be merged");
        findings.Should().ContainSingle(f => f.Evidence != null && f.Evidence.Contains("FormatException", StringComparison.Ordinal));
        findings.Should().ContainSingle(f => f.Evidence != null && f.Evidence.Contains("InvalidOperationException", StringComparison.Ordinal));
        findings.Should().ContainSingle(f => f.CweId == "CWE-400");

        // Distinct TopAppFrame sites with the same exception type must also stay separate.
        List<MSecurityFinding> distinctFrameFindings =
        [
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC003,
                Severity = MSecuritySeverity.Medium,
                CweId = "CWE-20",
                EndpointId = endpointId,
                LocationMember = "FieldA",
                Message = "NullRef at HandlerA.",
                Evidence = "Cause=ApplicationUnhandledError; Field=FieldA; ServerException=NullReferenceException: Object ref; TopAppFrame=Acme.HandlerA.Run (HandlerA.cs:10)",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Medium,
                CweId = "CWE-755",
                EndpointId = endpointId,
                LocationMember = "FieldB",
                Message = "NullRef at HandlerB.",
                Evidence = "Cause=ApplicationUnhandledError; Field=FieldB; SeedKind=IlStringBody; ServerException=NullReferenceException: Object ref; TopAppFrame=Acme.HandlerB.Run (HandlerB.cs:42)",
                IsRuntimeFinding = true
            }
        ];

        SecurityAuditOrchestrator.ConsolidateFindings(distinctFrameFindings);
        distinctFrameFindings.Should().HaveCount(2);
    }

    [Fact]
    public async Task I3_Controlled500WithRawStackTraceLeak_RemainsHighAcrossAllCrashRulesAndConsolidation()
    {
        using MuonroiSecurityWebAppFactory<Wave23LeakyStack500Startup> factory = new(new MuonroiSecurityTestOptions
        {
            EnvironmentName = Environments.Production,
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableDeepRuntimeSimulation = true,
            EnableIlBranchSeedFuzzing = true,
            EnableCoverageGuidedFuzzing = true,
            MaxBoundaryMutationsPerEndpoint = 16,
            MaxCoverageFuzzIterations = 16,
            MaxSimulationRequests = 60,
            SimulationSeed = 0x23232324UL
        });

        using HttpClient client = factory.CreateSecurityClient();

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave23LeakyStackApp",
            Posture = new MApiRuntimePostureMetadata { EnvironmentName = Environments.Production },
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/auth/leaky-turnstile",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/auth/leaky-turnstile",
                        ControllerTypeName = typeof(Wave23LeakyTurnstileController).FullName,
                        ActionMethodName = nameof(Wave23LeakyTurnstileController.IssueToken),
                        RequestBodyTypeName = typeof(Wave23TurnstileRequest).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor { FieldPath = "Difficulty", TypeName = typeof(int).FullName! },
                            new MFieldConstraintDescriptor { FieldPath = "Nonce", TypeName = typeof(string).FullName! }
                        ]
                    }
                }
            ]
        };

        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Client = client,
            Graph = graph,
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        ValidationCoverageRunner boundaryRunner = new();
        ValidationCoverageRunResult boundaryResult = await boundaryRunner.RunAsync(factory, graph, factory.SecurityOptions);
        MSecurityFinding msec003 = boundaryResult.Findings.Should().ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC003).Subject;
        msec003.Severity.Should().Be(MSecuritySeverity.High);
        msec003.Evidence.Should().Contain("LeakedStackTrace=True");

        BranchGuidedFuzzSimulationModule branchModule = new(factory.SecurityOptions);
        SecurityDeepSimulationModuleResult branchResult = await branchModule.ExecuteAsync(context);
        MSecurityFinding branchMsec307 = branchResult.Findings.Should().ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC307).Subject;
        branchMsec307.Severity.Should().Be(MSecuritySeverity.High);
        branchMsec307.Evidence.Should().Contain("LeakedStackTrace=True");

        CoverageGuidedFuzzEngine coverageEngine = new(factory.SecurityOptions);
        SecurityDeepSimulationModuleResult coverageResult = await coverageEngine.ExecuteAsync(context);
        MSecurityFinding coverageMsec307 = coverageResult.Findings.Should().ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC307).Subject;
        coverageMsec307.Severity.Should().Be(MSecuritySeverity.High);
        coverageMsec307.Evidence.Should().Contain("LeakedStackTrace=True");

        List<MSecurityFinding> combined = [.. boundaryResult.Findings, .. branchResult.Findings, .. coverageResult.Findings];
        SecurityAuditOrchestrator.ConsolidateFindings(combined);
        MSecurityFinding canonical = combined.Should().ContainSingle().Subject;
        canonical.Severity.Should().Be(MSecuritySeverity.High);
        canonical.Evidence.Should().Contain("LeakedStackTrace=True");
    }

    // =========================================================================
    // Test Fixtures
    // =========================================================================

    public sealed class Wave23TurnstileRequest
    {
        // Intentionally declare Difficulty before Nonce to reproduce Wave 22b reflection order!
        public int Difficulty { get; set; }
        public string Nonce { get; set; } = string.Empty;
    }

    [ApiController]
    [Route("api/v1/auth")]
    public sealed class Wave23TurnstileController : ControllerBase
    {
        [HttpPost("turnstile-token")]
        [AllowAnonymous]
        public IActionResult IssueToken([FromBody] Wave23TurnstileRequest request)
        {
            // Harmless numeric branch so IlBranchSeedExtractor extracts numeric seed -2 for Difficulty.
            int effectiveDifficulty = request.Difficulty == -2 ? 4 : Math.Clamp(request.Difficulty, 1, 8);
            byte[] decoded = Convert.FromBase64String(request.Nonce ?? string.Empty);
            return Ok(new { difficulty = effectiveDifficulty, nonceBytes = decoded.Length });
        }
    }

    public sealed class Wave23TurnstileStartup
    {
        public void ConfigureServices(IServiceCollection services)
            => ConfigureSingleController(services, typeof(Wave23TurnstileController));

        public void Configure(IApplicationBuilder app)
        {
            app.UseExceptionHandler(static errApp => errApp.Run(static async ctx =>
            {
                Exception? error = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
                string code = error is FormatException ? "DEV:Format" : "DEV:Unhandled";
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(
                    $$"""{"ErrorCode":"{{code}}","Message":"Controlled error envelope without stack trace"}""");
            }));

            app.UseRouting();
            app.UseEndpoints(static e => e.MapControllers());
        }
    }

    [ApiController]
    [Route("api/v1")]
    public sealed class Wave23AlwaysCrashController : ControllerBase
    {
        [HttpPost("always-crash")]
        [AllowAnonymous]
        public IActionResult Execute([FromBody] Wave23TurnstileRequest request)
        {
            int effectiveDifficulty = request.Difficulty == -2 ? 4 : Math.Clamp(request.Difficulty, 1, 8);
            throw new InvalidOperationException($"Unconditional server failure independent of field format (d={effectiveDifficulty})");
        }
    }

    public sealed class Wave23AlwaysCrashStartup
    {
        public void ConfigureServices(IServiceCollection services)
            => ConfigureSingleController(services, typeof(Wave23AlwaysCrashController));

        public void Configure(IApplicationBuilder app)
        {
            app.UseExceptionHandler(static errApp => errApp.Run(static async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"ErrorCode":"DEV:InvalidOperation","Message":"Controlled failure"}""");
            }));

            app.UseRouting();
            app.UseEndpoints(static e => e.MapControllers());
        }
    }

    [ApiController]
    [Route("api/v1/auth")]
    public sealed class Wave23LeakyTurnstileController : ControllerBase
    {
        [HttpPost("leaky-turnstile")]
        [AllowAnonymous]
        public IActionResult IssueToken([FromBody] Wave23TurnstileRequest request)
        {
            int effectiveDifficulty = request.Difficulty == -2 ? 4 : Math.Clamp(request.Difficulty, 1, 8);
            byte[] decoded = Convert.FromBase64String(request.Nonce ?? string.Empty);
            return Ok(new { difficulty = effectiveDifficulty, nonceBytes = decoded.Length });
        }
    }

    public sealed class Wave23LeakyStack500Startup
    {
        public void ConfigureServices(IServiceCollection services)
            => ConfigureSingleController(services, typeof(Wave23LeakyTurnstileController));

        public void Configure(IApplicationBuilder app)
        {
            app.UseExceptionHandler(static errApp => errApp.Run(static async ctx =>
            {
                Exception? error = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                ctx.Response.ContentType = "text/plain";
                await ctx.Response.WriteAsync(
                    $"System.FormatException: {error?.Message}\n   at Acme.Auth.Wave23LeakyTurnstileController.IssueToken() in Wave23LeakyTurnstileController.cs:line 42");
            }));

            app.UseRouting();
            app.UseEndpoints(static e => e.MapControllers());
        }
    }

    private static void ConfigureSingleController(IServiceCollection services, Type controllerType)
    {
        IMvcBuilder mvc = services.AddControllers();
        mvc.ConfigureApplicationPartManager(apm =>
        {
            apm.ApplicationParts.Clear();
            apm.ApplicationParts.Add(new AssemblyPart(typeof(Wave23CrashDedupAttributionAndSeverityTests).Assembly));

            foreach (ControllerFeatureProvider existing in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
            {
                apm.FeatureProviders.Remove(existing);
            }

            apm.FeatureProviders.Add(new SingleControllerFeatureProvider(controllerType));
        });
    }

    private sealed class SingleControllerFeatureProvider(Type allowed) : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo) => typeInfo.AsType() == allowed;
    }
}
