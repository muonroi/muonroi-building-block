using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Reporting;

namespace Muonroi.SecurityTesting.Tests;

public sealed class ExtendedIastSinkProbesTests
{
    [Fact]
    public async Task DeserializationAndNestingProbe_Catches_Polymorphic_DollarType_And_Deep_Nesting_Crashes()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<VulnerableDeserializationStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = true;
            });

        report.HasBlockingFailures.Should().BeTrue();
        report.Coverage.IastProbesExecuted.Should().BeGreaterThanOrEqualTo(6);

        MSecurityFinding[] deserFindings = report.Findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC111)
            .ToArray();

        // 1. Polymorphic $type returning 500 with JsonSerializationException / TypeNameHandling
        deserFindings.Should().Contain(static f =>
            f.EndpointId == "POST /api/deser/polymorphic-500"
            && f.Severity == MSecuritySeverity.Critical
            && f.OwaspApiCategory == "API8:2023"
            && f.OwaspTop10Category == "A08:2025"
            && f.CweId == "CWE-502"
            && f.IsRuntimeFinding);

        // 2. Polymorphic $type echoing System.Diagnostics.Process in 200 OK
        deserFindings.Should().Contain(static f =>
            f.EndpointId == "POST /api/deser/polymorphic-echo"
            && f.Severity == MSecuritySeverity.Critical
            && f.CweId == "CWE-502"
            && f.IsRuntimeFinding);

        // 3. Deep 128-level JSON nesting returning 500 instead of 400
        deserFindings.Should().Contain(static f =>
            f.EndpointId == "POST /api/deser/deep-nesting"
            && f.Severity == MSecuritySeverity.High
            && f.CweId == "CWE-502"
            && f.IsRuntimeFinding);
    }

    [Fact]
    public async Task DeserializationAndNestingProbe_Passes_On_Hardened_Endpoint_Rejecting_Deep_Nesting_With_BadRequest()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAndAssertAsync<HardenedDeserializationStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = true;
            });

        report.HasBlockingFailures.Should().BeFalse();
        report.Coverage.IastProbesExecuted.Should().BeGreaterThanOrEqualTo(2);
        report.Findings.Should().NotContain(static f => f.RuleId == MSecurityRuleIds.MSEC111);
    }

    [Fact]
    public async Task SignalRHubAuthorizationProbe_Catches_Unprotected_Mapped_Hub_As_Critical_MSEC112()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<UnprotectedSignalRStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = true;
            });

        report.HasBlockingFailures.Should().BeTrue();
        report.Coverage.IastProbesExecuted.Should().BeGreaterThanOrEqualTo(1);

        MSecurityFinding finding = report.Findings.Single(static f => f.RuleId == MSecurityRuleIds.MSEC112);
        finding.Severity.Should().Be(MSecuritySeverity.Critical);
        finding.OwaspApiCategory.Should().Be("API2:2023");
        finding.OwaspTop10Category.Should().Be("A01:2025");
        finding.CweId.Should().Be("CWE-306");
        finding.EndpointId.Should().Contain("/hubs/chat");
        finding.LocationType.Should().Contain(nameof(UnprotectedChatHub));
        finding.IsRuntimeFinding.Should().BeTrue();
        finding.Evidence.Should().Contain("negotiate");
    }

    [Fact]
    public async Task SignalRHubAuthorizationProbe_Passes_On_Authorized_And_Public_Declared_Hubs()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAndAssertAsync<ProtectedSignalRStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = true;
            });

        report.HasBlockingFailures.Should().BeFalse();
        report.Coverage.IastProbesExecuted.Should().BeGreaterThanOrEqualTo(1);
        report.Findings.Should().NotContain(static f => f.RuleId == MSecurityRuleIds.MSEC112);
    }

    [Fact]
    public async Task OpenRedirectAndHeadersProbe_Catches_External_Open_Redirect_On_Login_ReturnUrl()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<VulnerableRedirectStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = true;
            });

        report.HasBlockingFailures.Should().BeTrue();
        report.Coverage.IastProbesExecuted.Should().BeGreaterThanOrEqualTo(1);

        MSecurityFinding finding = report.Findings.Single(static f =>
            f.RuleId == MSecurityRuleIds.MSEC113 && f.CweId == "CWE-601");
        finding.Severity.Should().Be(MSecuritySeverity.High);
        finding.OwaspApiCategory.Should().Be("API8:2023");
        finding.OwaspTop10Category.Should().Be("A05:2025");
        finding.EndpointId.Should().Be("GET /api/login");
        finding.IsRuntimeFinding.Should().BeTrue();
        finding.Evidence.Should().Contain("evil.muonroi.invalid");
    }

    [Fact]
    public async Task OpenRedirectAndHeadersProbe_Passes_When_ReturnUrl_Enforces_IsLocalUrl()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAndAssertAsync<HardenedRedirectStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = true;
            });

        report.HasBlockingFailures.Should().BeFalse();
        report.Coverage.IastProbesExecuted.Should().BeGreaterThanOrEqualTo(2);
        report.Findings.Should().NotContain(static f => f.RuleId == MSecurityRuleIds.MSEC113);
    }

    [Fact]
    public async Task OpenRedirectAndHeadersProbe_EnforceStrictSecurityHeaders_Catches_Missing_And_Passes_When_Present()
    {
        MSecurityAuditReport missingHeadersReport = await AspNetSecurityAudit.RunAsync<HardenedRedirectStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = true;
                options.EnforceStrictSecurityHeaders = true;
            });

        missingHeadersReport.HasBlockingFailures.Should().BeTrue();
        MSecurityFinding headerFinding = missingHeadersReport.Findings.Single(static f =>
            f.RuleId == MSecurityRuleIds.MSEC113 && f.CweId == "CWE-693");
        headerFinding.Severity.Should().Be(MSecuritySeverity.Medium);
        headerFinding.OwaspApiCategory.Should().Be("API8:2023");
        headerFinding.OwaspTop10Category.Should().Be("A05:2025");
        headerFinding.IsRuntimeFinding.Should().BeTrue();
        headerFinding.Message.Should().Contain("X-Content-Type-Options");
        headerFinding.Message.Should().Contain("X-Frame-Options");

        MSecurityAuditReport hardenedHeadersReport = await AspNetSecurityAudit.RunAndAssertAsync<StrictHeadersStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = true;
                options.EnforceStrictSecurityHeaders = true;
            });

        hardenedHeadersReport.HasBlockingFailures.Should().BeFalse();
        hardenedHeadersReport.Findings.Should().NotContain(static f => f.RuleId == MSecurityRuleIds.MSEC113);
    }

    [Fact]
    public async Task SecurityAuditOrchestrator_Executes_CustomIastProbes_And_Counts_IastProbesExecuted()
    {
        StubCustomIastProbe customProbe = new();

        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<HardenedDeserializationStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.CustomIastProbes.Add(customProbe);
            });

        report.Coverage.IastProbesExecuted.Should().Be(3);
        report.Findings.Should().ContainSingle(static f =>
            f.RuleId == MSecurityRuleIds.MSEC108
            && f.LocationMember == nameof(StubCustomIastProbe)
            && f.IsRuntimeFinding);
    }

    [Fact]
    public void SarifReportWriter_Exports_MSEC108_Through_MSEC113_Rule_Descriptors_And_Findings()
    {
        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "ExtendedIastSinks.Api"
            },
            Coverage = new MSecurityCoverageAxisReport
            {
                TotalEndpoints = 3,
                StaticAuditedEndpoints = 3,
                IastProbesExecuted = 9
            },
            Findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC111,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A08:2025",
                    CweId = "CWE-502",
                    EndpointId = "POST /api/deser/polymorphic-500",
                    LocationType = nameof(VulnerableDeserializationController),
                    LocationMember = nameof(VulnerableDeserializationController.Polymorphic500),
                    Message = "Unsafe polymorphic $type deserialization detected.",
                    Evidence = "ProbeKind=PolymorphicType",
                    IsRuntimeFinding = true
                },
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC112,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API2:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-306",
                    EndpointId = "HUB /hubs/chat",
                    LocationType = typeof(UnprotectedChatHub).FullName,
                    LocationMember = nameof(UnprotectedChatHub),
                    Message = "Unprotected SignalR hub accepted anonymous negotiate.",
                    Evidence = "Status=HTTP 200 (OK)",
                    IsRuntimeFinding = true
                },
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC113,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A05:2025",
                    CweId = "CWE-601",
                    EndpointId = "GET /api/login",
                    LocationType = nameof(VulnerableRedirectController),
                    LocationMember = nameof(VulnerableRedirectController.Login),
                    Message = "Open redirect to evil.muonroi.invalid.",
                    Evidence = "RedirectTarget=https://evil.muonroi.invalid/phish",
                    IsRuntimeFinding = true
                }
            ]
        };

        SarifReportWriter writer = new();
        string sarifJson = writer.Serialize(report);

        using JsonDocument doc = JsonDocument.Parse(sarifJson);
        JsonElement run = doc.RootElement.GetProperty("runs")[0];
        run.GetProperty("properties").GetProperty("iastProbesExecuted").GetInt32().Should().Be(9);

        JsonElement rules = run.GetProperty("tool").GetProperty("driver").GetProperty("rules");
        Dictionary<string, JsonElement> rulesById = rules.EnumerateArray()
            .ToDictionary(r => r.GetProperty("id").GetString() ?? string.Empty);

        string[] extendedIastRules =
        [
            MSecurityRuleIds.MSEC108,
            MSecurityRuleIds.MSEC109,
            MSecurityRuleIds.MSEC110,
            MSecurityRuleIds.MSEC111,
            MSecurityRuleIds.MSEC112,
            MSecurityRuleIds.MSEC113
        ];

        foreach (string ruleId in extendedIastRules)
        {
            rulesById.Should().ContainKey(ruleId);
            JsonElement rule = rulesById[ruleId];
            rule.GetProperty("name").GetString().Should().NotBeNullOrWhiteSpace();
            rule.GetProperty("shortDescription").GetProperty("text").GetString().Should().NotBeNullOrWhiteSpace();
            rule.GetProperty("fullDescription").GetProperty("text").GetString().Should().NotBeNullOrWhiteSpace();
            rule.GetProperty("helpUri").GetString().Should().Contain(ruleId);
            rule.GetProperty("properties").GetProperty("owaspApi2023").GetString().Should().NotBeNullOrWhiteSpace();
            rule.GetProperty("properties").GetProperty("owaspTop10_2025").GetString().Should().NotBeNullOrWhiteSpace();
            rule.GetProperty("properties").GetProperty("cwe").GetString().Should().StartWith("CWE-");
        }

        rulesById[MSecurityRuleIds.MSEC108].GetProperty("properties").GetProperty("cwe").GetString().Should().Be("CWE-94");
        rulesById[MSecurityRuleIds.MSEC109].GetProperty("properties").GetProperty("cwe").GetString().Should().Be("CWE-434");
        rulesById[MSecurityRuleIds.MSEC110].GetProperty("properties").GetProperty("cwe").GetString().Should().Be("CWE-918");
        rulesById[MSecurityRuleIds.MSEC111].GetProperty("properties").GetProperty("cwe").GetString().Should().Be("CWE-502");
        rulesById[MSecurityRuleIds.MSEC112].GetProperty("properties").GetProperty("cwe").GetString().Should().Be("CWE-306");
        rulesById[MSecurityRuleIds.MSEC113].GetProperty("properties").GetProperty("cwe").GetString().Should().Be("CWE-601");

        JsonElement results = run.GetProperty("results");
        results.GetArrayLength().Should().Be(3);
        results.EnumerateArray().Select(r => r.GetProperty("ruleId").GetString()).Should().BeEquivalentTo(
            new[] { MSecurityRuleIds.MSEC111, MSecurityRuleIds.MSEC112, MSecurityRuleIds.MSEC113 });
    }

    public sealed class SafeOrderPayloadDto
    {
        public string Name { get; set; } = string.Empty;

        public int Quantity { get; set; }
    }

    [ApiController]
    [Route("api/deser")]
    public sealed class VulnerableDeserializationController : ControllerBase
    {
        [HttpPost("polymorphic-500")]
        [MPublicEndpoint("Test vulnerable $type 500 deserialization endpoint")]
        public IActionResult Polymorphic500([FromBody] JsonElement payload)
        {
            string raw = payload.GetRawText();
            if (raw.Contains("$type", StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(
                    StatusCodes.Status500InternalServerError,
                    "Newtonsoft.Json.JsonSerializationException: TypeNameHandling failed while resolving System.Diagnostics.Process");
            }

            return Ok(new { ok = true });
        }

        [HttpPost("polymorphic-echo")]
        [MPublicEndpoint("Test vulnerable $type echo deserialization endpoint")]
        public IActionResult PolymorphicEcho([FromBody] JsonElement payload)
        {
            return Content(payload.GetRawText(), "application/json");
        }

        [HttpPost("deep-nesting")]
        [MPublicEndpoint("Test vulnerable deep JSON nesting endpoint")]
        public IActionResult DeepNesting([FromBody] JsonElement payload)
        {
            if (MeasureDepth(payload) > 64)
            {
                return StatusCode(
                    StatusCodes.Status500InternalServerError,
                    "System.Text.Json.JsonException: The maximum configured depth has been exceeded.");
            }

            return Ok(new { accepted = true });
        }

        private static int MeasureDepth(JsonElement element)
        {
            int depth = 0;
            JsonElement current = element;
            while (current.ValueKind == JsonValueKind.Object && current.TryGetProperty("a", out JsonElement next))
            {
                depth++;
                current = next;
            }

            return depth;
        }
    }

    [ApiController]
    [Route("api/deser")]
    public sealed class HardenedDeserializationController : ControllerBase
    {
        [HttpPost("safe")]
        [MPublicEndpoint("Hardened System.Text.Json DTO endpoint")]
        public IActionResult SafeCreate([FromBody] SafeOrderPayloadDto payload)
        {
            return Ok(new { name = payload.Name, quantity = payload.Quantity });
        }
    }

    public sealed class UnprotectedChatHub : Hub
    {
        public Task SendMessageAsync(string message) => Clients.All.SendAsync("ReceiveMessage", message);
    }

    [Authorize]
    public sealed class ProtectedChatHub : Hub
    {
        public Task SendMessageAsync(string message) => Clients.All.SendAsync("ReceiveMessage", message);
    }

    [MPublicEndpoint("Public live market ticker feed")]
    public sealed class PublicTickerHub : Hub
    {
        public Task PingAsync() => Task.CompletedTask;
    }

    [ApiController]
    [Route("api")]
    public sealed class VulnerableRedirectController : ControllerBase
    {
        [HttpGet("login")]
        [MPublicEndpoint("Test vulnerable open redirect login endpoint")]
        public IActionResult Login([FromQuery] string? returnUrl)
        {
            if (!string.IsNullOrWhiteSpace(returnUrl))
            {
                return Redirect(returnUrl);
            }

            return Ok(new { page = "login" });
        }
    }

    [ApiController]
    [Route("api")]
    public sealed class HardenedRedirectController : ControllerBase
    {
        [HttpGet("login")]
        [MPublicEndpoint("Hardened local-only redirect login endpoint")]
        public IActionResult Login([FromQuery] string? returnUrl)
        {
            if (!string.IsNullOrWhiteSpace(returnUrl))
            {
                if (!Url.IsLocalUrl(returnUrl))
                {
                    return BadRequest(new { error = "invalid_return_url" });
                }

                return LocalRedirect(returnUrl);
            }

            return Ok(new { page = "login" });
        }
    }

    public sealed class StubCustomIastProbe : ISecurityIastProbe
    {
        public string Name => nameof(StubCustomIastProbe);

        public string RuleId => MSecurityRuleIds.MSEC108;

        public Task<SecurityIastProbeResult> ProbeAsync(
            SecurityScenarioContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new SecurityIastProbeResult
            {
                ProbesExecuted = 3,
                Findings =
                [
                    new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC108,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A05:2025",
                        CweId = "CWE-94",
                        EndpointId = "POST /api/deser/safe",
                        LocationType = nameof(StubCustomIastProbe),
                        LocationMember = nameof(StubCustomIastProbe),
                        Message = "Custom IAST probe finding.",
                        Evidence = "CustomProbeEvidence",
                        IsRuntimeFinding = true
                    }
                ]
            });
        }
    }

    public sealed class VulnerableDeserializationStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            IMvcBuilder mvc = ConfigureExplicitControllers(services, typeof(VulnerableDeserializationController));
            mvc.AddJsonOptions(static o => o.JsonSerializerOptions.MaxDepth = 256);
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class HardenedDeserializationStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(services, typeof(HardenedDeserializationController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class UnprotectedSignalRStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSignalR();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapHub<UnprotectedChatHub>("/hubs/chat"));
        }
    }

    public sealed class ProtectedSignalRStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services
                .AddAuthentication("TestSignalRScheme")
                .AddCookie("TestSignalRScheme", static options =>
                {
                    options.Events.OnRedirectToLogin = static ctx =>
                    {
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    };
                });
            services.AddAuthorization();
            services.AddSignalR();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints =>
            {
                endpoints.MapHub<ProtectedChatHub>("/hubs/chat");
                endpoints.MapHub<PublicTickerHub>("/hubs/public-ticker");
            });
        }
    }

    public sealed class VulnerableRedirectStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(services, typeof(VulnerableRedirectController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class HardenedRedirectStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(services, typeof(HardenedRedirectController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class StrictHeadersStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(services, typeof(HardenedRedirectController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.Use(static async (ctx, next) =>
            {
                ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                ctx.Response.Headers["X-Frame-Options"] = "DENY";
                await next().ConfigureAwait(false);
            });
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    private static IMvcBuilder ConfigureExplicitControllers(IServiceCollection services, params Type[] controllerTypes)
    {
        IMvcBuilder mvc = services.AddControllers();
        mvc.ConfigureApplicationPartManager(apm =>
        {
            apm.ApplicationParts.Clear();
            apm.ApplicationParts.Add(new AssemblyPart(typeof(ExtendedIastSinkProbesTests).Assembly));

            foreach (ControllerFeatureProvider existing in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
            {
                apm.FeatureProviders.Remove(existing);
            }

            apm.FeatureProviders.Add(new ScopedControllerFeatureProvider(controllerTypes));
        });

        return mvc;
    }

    private sealed class ScopedControllerFeatureProvider(params Type[] controllerTypes) : ControllerFeatureProvider
    {
        private readonly HashSet<Type> _allowed = [.. controllerTypes];

        protected override bool IsController(TypeInfo typeInfo)
            => _allowed.Contains(typeInfo.AsType());
    }
}
