using System.Diagnostics;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Precision regression tests covering Holdout App 1 Classes 1, 3, and 4 (generic across apps):
/// <list type="bullet">
/// <item>Class 1 (<c>MSEC001</c>): static absence of <c>[Authorize]</c> is capped at <c>Medium</c> (never <c>Critical</c>)
/// and silent on auth-flow endpoints, OpenAPI documents, and public front-end catch-all routes.</item>
/// <item>Class 3 (<c>MSEC311</c>): in-process notification/domain-event handlers crashing on synthetic payloads are
/// capped at <c>Low</c> (not attacker-reachable over the wire), while wire-reachable broker consumers retain <c>High</c>.</item>
/// <item>Class 4 (<c>MSEC004</c>): config-secret scanning inspects only checked-in files inside the target source tree,
/// ignoring out-of-tree temp/harness dirs, <c>bin</c>/<c>obj</c>, and git-untracked runtime files.</item>
/// </list>
/// </summary>
[Collection("SqlDiagnosticListenerSequential")]
public sealed class HoldoutPrecisionClasses1To4Tests
{
    // =========================================================================
    // Class 1: Evidence-Based Public Classifier (Zero Route-Name Lists) + RO46 Runtime Promotion
    // =========================================================================

    [Fact]
    public async Task Class1_EvidenceBasedPublicClassifier_SilencesConfiguredLoginPathAndSignInIl_NeverSilencesRegisterAdmin()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        builder.Services
            .AddAuthentication("AppCookie")
            .AddCookie("AppCookie", opts =>
            {
                opts.LoginPath = "/custom-gate/door";
                opts.LogoutPath = "/custom-gate/exit";
                opts.AccessDeniedPath = "/custom-gate/denied";
            });
        builder.Services.AddAuthorization();
        builder.Services.AddHealthChecks();
        builder.Services.AddControllers()
            .ConfigureApplicationPartManager(apm =>
            {
                apm.ApplicationParts.Clear();
                apm.FeatureProviders.Add(new ExplicitControllerFeatureProvider(typeof(EvidencePublicClassifierTestController)));
            });

        await using WebApplication app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapHealthChecks("/custom-alive");
        app.MapFallback(() => Results.Content("<html><body></body></html>", "text/html"));
        await app.StartAsync();

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(
            app.Services,
            new MuonroiSecurityTestOptions { Profile = SecurityAuditProfile.SingleTenant });
        await app.StopAsync();

        // Verify live evidence metadata directly on scanned nodes:
        graph.Endpoints.Should().Contain(e =>
            e.EndpointId == "GET /custom-gate/door"
            && e.EndpointAuth.HasEvidenceVerifiedPublicFlow
            && e.EndpointAuth.PublicFlowEvidenceReason == "ConfiguredAuthPath:AppCookie.LoginPath");

        graph.Endpoints.Should().Contain(e =>
            e.EndpointId == "POST /v9/portal/enter"
            && e.EndpointAuth.HasEvidenceVerifiedPublicFlow
            && e.EndpointAuth.PublicFlowEvidenceReason == "ActionIl:SignInAsync");

        graph.Endpoints.Should().Contain(e =>
            e.EndpointId == "GET /v9/portal/enter"
            && e.EndpointAuth.HasEvidenceVerifiedPublicFlow
            && e.EndpointAuth.PublicFlowEvidenceReason == "PairedForm:ActionIl:SignInAsync");

        graph.Endpoints.Should().Contain(e =>
            e.EndpointId == "GET /custom-alive"
            && e.EndpointAuth.HasEvidenceVerifiedPublicFlow
            && e.EndpointAuth.PublicFlowEvidenceReason == "MiddlewareMetadata:HealthCheck");

        StaticPolicyAuditor auditor = new();
        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(
            graph,
            new MuonroiSecurityTestOptions { Profile = SecurityAuditProfile.SingleTenant });
        List<MSecurityFinding> msec001 = findings.Where(static f => f.RuleId == MSecurityRuleIds.MSEC001).ToList();

        // 1. Configured LoginPath / LogoutPath / AccessDeniedPath -> silent
        msec001.Should().NotContain(f => f.EndpointId.Contains("/custom-gate/", StringComparison.OrdinalIgnoreCase));

        // 2. Unusual-route action calling SignInAsync (+ paired GET form) -> silent
        msec001.Should().NotContain(f => f.EndpointId.Contains("/v9/portal/enter", StringComparison.OrdinalIgnoreCase));

        // 3. Framework HealthChecks and MapFallback -> silent
        msec001.Should().NotContain(f => f.EndpointId.Contains("/custom-alive", StringComparison.OrdinalIgnoreCase));
        msec001.Should().NotContain(f => f.EndpointId.Contains("{*path:nonfile}", StringComparison.OrdinalIgnoreCase));

        // 4. Privileged action at POST /api/register-admin (even with "register" in route!) -> REPORTED at Medium!
        MSecurityFinding registerAdmin = msec001.Should().ContainSingle(f =>
            f.EndpointId == "POST /api/register-admin").Subject;
        registerAdmin.Severity.Should().Be(MSecuritySeverity.Medium);

        // 5. Ordinary unprotected endpoint -> REPORTED at Medium (never Critical statically)!
        MSecurityFinding exportFinding = msec001.Should().ContainSingle(f =>
            f.EndpointId == "GET /api/reports/export").Subject;
        exportFinding.Severity.Should().Be(MSecuritySeverity.Medium);
    }

    [Fact]
    public void Class1_AuthenticatedEndpointEvenWithConfiguredPathOrIl_RemainsUnderAuthTesting()
    {
        MApiSecurityEndpointNode protectedLogout = MakeEndpoint(
            "POST",
            "/api/auth/logout",
            "AuthController",
            "Logout",
            hasAuthorize: true);
        protectedLogout.EndpointAuth.HasEvidenceVerifiedPublicFlow = true;
        protectedLogout.EndpointAuth.PublicFlowEvidenceReason = "ActionIl:SignOutAsync";

        MApiSecurityEndpointNode unprotectedAdmin = MakeEndpoint(
            "DELETE",
            "/api/auth/sessions/{id}",
            "AuthController",
            "DeleteSession",
            hasAuthorize: false);

        PublicEndpointRouteClassifier.IsPublicByDesignForMissingAuth(protectedLogout).Should().BeFalse();
        PublicEndpointRouteClassifier.IsPublicByDesignForMissingAuth(unprotectedAdmin).Should().BeFalse();
    }

    [Fact]
    public void Class1_Ro46_RuntimeAnonymousDataHelper_PromotesRealDataHtmlAndJson_NeverLoginFormsOrEmptyShells()
    {
        SecurityAuditOrchestrator.HasRuntimeAnonymousSubstantiveData(
            "text/html",
            "<!doctype html><html><head><base href=\"/\"></head><body><div id=\"app\"><td>salary of user 1: 91234</td></div></body></html>")
            .Should().BeTrue();

        SecurityAuditOrchestrator.HasRuntimeAnonymousSubstantiveData(
            "text/html",
            "<!doctype html><html><head><title>Sign in</title></head><body><form><input name=\"user\" /><input type=\"password\" name=\"pw\" /></form></body></html>")
            .Should().BeFalse();

        SecurityAuditOrchestrator.HasRuntimeAnonymousSubstantiveData(
            "text/html",
            "<!doctype html><html><head><base href=\"/\"></head><body></body></html>")
            .Should().BeFalse();

        SecurityAuditOrchestrator.HasRuntimeAnonymousSubstantiveData(
            "application/json",
            """{"isSuccess":false,"error":"unauthorized"}""")
            .Should().BeFalse();

        SecurityAuditOrchestrator.HasRuntimeAnonymousSubstantiveData(
            "application/json",
            """{"users":[{"id":1,"email":"alice@corp.local"}]}""")
            .Should().BeTrue();
    }

    // =========================================================================
    // Class 3: MSEC311 In-Process Notification Handler NRE Capped at Low
    // =========================================================================

    [Fact]
    public async Task Class3_Msec311_InProcessNotificationHandlerNre_IsCappedAtLow_WhileBrokerConsumerStaysHigh()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableEventConsumerSimulation = true
        };

        using MuonroiSecurityWebAppFactory<Class3NotificationVsBrokerStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "PrecisionClass3App" },
            Client = client,
            TenantAId = "tenant-a",
            TenantBId = "tenant-b"
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        // In-process INotificationHandler<T> crashing with NRE on synthetic payload -> Low (never High/Medium)
        MSecurityFinding inProcNotification = result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC311
            && f.EndpointId.Contains(nameof(InProcessContentSavedHandler), StringComparison.Ordinal)).Subject;
        inProcNotification.Severity.Should().Be(MSecuritySeverity.Low);
        inProcNotification.Evidence.Should().Contain("TransportScope=InProcessNotificationHandler");
        inProcNotification.Evidence.Should().Contain("NotAttackerReachableOverWire=True");

        // In-process IDomainEventHandler<T> crashing with NRE on synthetic payload -> Low (never High/Medium)
        MSecurityFinding inProcDomainEvent = result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC311
            && f.EndpointId.Contains(nameof(InProcessMemberUpdatedDomainHandler), StringComparison.Ordinal)).Subject;
        inProcDomainEvent.Severity.Should().Be(MSecuritySeverity.Low);
        inProcDomainEvent.Evidence.Should().Contain("TransportScope=InProcessNotificationHandler");

        // Wire-reachable broker consumer (IIntegrationEventHandler<T>) crashing on valid+poison payload -> STILL High!
        MSecurityFinding brokerConsumer = result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC311
            && f.EndpointId.Contains(nameof(WireBrokerOrderIntegrationConsumer), StringComparison.Ordinal)).Subject;
        brokerConsumer.Severity.Should().Be(MSecuritySeverity.High);
        brokerConsumer.Evidence.Should().Contain("TransportScope=BrokerConsumer");
    }

    // =========================================================================
    // Class 4: MSEC004 Restricted to Checked-In Files Inside Target Source Tree
    // =========================================================================

    [Fact]
    public async Task Class4_Msec004_SkipsHarnessTempDir_BuildOutput_AndOutOfTreeConfigFiles()
    {
        const string fakeSecret = "K9vQ2mX8rT4wL7pN3zB6cF1jH5sY0dA2+9kQ/mZ=";

        string harnessTempDir = Path.Combine(Path.GetTempPath(), "muonroi-precision-class4-temp-" + Guid.NewGuid().ToString("N"));
        string binOutputDir = Path.Combine(harnessTempDir, "bin", "Debug", "net8.0");
        string otherSourceTree = Path.Combine(Path.GetTempPath(), "muonroi-precision-class4-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(harnessTempDir);
        Directory.CreateDirectory(binOutputDir);
        Directory.CreateDirectory(otherSourceTree);

        try
        {
            string secretJson = $$"""
                {
                  "TokenConfigs": {
                    "SymmetricSecretKey": "{{fakeSecret}}"
                  }
                }
                """;

            // 1. Temp/harness directory with NO .csproj and NO .git -> 0 MSEC004
            await File.WriteAllTextAsync(Path.Combine(harnessTempDir, "appsettings.json"), secretJson);
            IReadOnlyList<MSecurityFinding> tempFindings = await ScanConfigRootAsync(harnessTempDir, options: null);
            tempFindings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC004 && f.CweId == "CWE-798");

            // 2. Build output directory (bin/Debug/net8.0) even with explicit TargetSourceRootPath -> 0 MSEC004
            await File.WriteAllTextAsync(Path.Combine(binOutputDir, "appsettings.json"), secretJson);
            IReadOnlyList<MSecurityFinding> binFindings = await ScanConfigRootAsync(
                binOutputDir,
                new MuonroiSecurityTestOptions { TargetSourceRootPath = harnessTempDir });
            binFindings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC004 && f.CweId == "CWE-798");

            // 3. Project directory OUTSIDE explicit TargetSourceRootPath -> 0 MSEC004
            await File.WriteAllTextAsync(Path.Combine(harnessTempDir, "HarnessProject.csproj"), "<Project />");
            IReadOnlyList<MSecurityFinding> outOfTreeFindings = await ScanConfigRootAsync(
                harnessTempDir,
                new MuonroiSecurityTestOptions { TargetSourceRootPath = otherSourceTree });
            outOfTreeFindings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC004 && f.CweId == "CWE-798");
        }
        finally
        {
            if (Directory.Exists(harnessTempDir))
            {
                Directory.Delete(harnessTempDir, recursive: true);
            }

            if (Directory.Exists(otherSourceTree))
            {
                Directory.Delete(otherSourceTree, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Class4_Msec004_InsideGitRepo_FlagsTrackedConfigSecret_AndSkipsUntrackedHarnessConfig()
    {
        const string trackedSecret = "T8wR3nY9qU5xM6kP2aC7dF4gJ1vB0hT8+LsQ=";
        const string untrackedHarnessSecret = "H4pL9mN2qW7rT3yU8iO1pA5sD6fG0hJ2+XkZ=";

        string repoDir = Path.Combine(Path.GetTempPath(), "muonroi-precision-class4-git-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repoDir);

        try
        {
            RunGit(repoDir, "init");
            await File.WriteAllTextAsync(Path.Combine(repoDir, "TargetWeb.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
            await File.WriteAllTextAsync(
                Path.Combine(repoDir, "appsettings.Production.json"),
                $$"""
                {
                  "TokenConfigs": {
                    "SymmetricSecretKey": "{{trackedSecret}}"
                  }
                }
                """);
            RunGit(repoDir, "add", "TargetWeb.csproj", "appsettings.Production.json");

            // Harness writes an untracked runtime config file inside the repo working directory:
            await File.WriteAllTextAsync(
                Path.Combine(repoDir, "appsettings.Harness.json"),
                $$"""
                {
                  "TokenConfigs": {
                    "SymmetricSecretKey": "{{untrackedHarnessSecret}}"
                  }
                }
                """);

            IReadOnlyList<MSecurityFinding> findings = await ScanConfigRootAsync(repoDir, options: null);

            // Tracked checked-in file -> MSEC004 Critical reported
            findings.Should().ContainSingle(f =>
                f.RuleId == MSecurityRuleIds.MSEC004
                && f.Severity == MSecuritySeverity.Critical
                && f.CweId == "CWE-798"
                && f.LocationMember == "appsettings.Production.json");

            // Untracked harness-written file -> skipped (0 MSEC004)
            findings.Should().NotContain(f =>
                f.RuleId == MSecurityRuleIds.MSEC004
                && f.LocationMember == "appsettings.Harness.json");
        }
        finally
        {
            if (Directory.Exists(repoDir))
            {
                ForceDeleteDirectory(repoDir);
            }
        }
    }

    // =========================================================================
    // Helpers & Fixtures
    // =========================================================================

    private static MApiSecurityEndpointNode MakeEndpoint(
        string method,
        string route,
        string controller,
        string action,
        bool hasAuthorize = false)
    {
        return new MApiSecurityEndpointNode
        {
            EndpointId = $"{method} {route}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = method,
                RouteTemplate = route,
                ControllerTypeName = controller,
                ActionMethodName = action
            },
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = hasAuthorize
            }
        };
    }

    private static async Task<IReadOnlyList<MSecurityFinding>> ScanConfigRootAsync(
        string contentRootPath,
        MuonroiSecurityTestOptions? options)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            ContentRootPath = contentRootPath
        });
        builder.WebHost.UseTestServer();

        await using WebApplication app = builder.Build();
        await app.StartAsync();

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(app.Services, options);
        await app.StopAsync();

        StaticPolicyAuditor auditor = new();
        return auditor.Audit(graph, options ?? new MuonroiSecurityTestOptions { Profile = SecurityAuditProfile.SingleTenant });
    }

    private static void RunGit(string workingDir, params string[] args)
    {
        using Process p = new();
        p.StartInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string arg in args)
        {
            p.StartInfo.ArgumentList.Add(arg);
        }

        p.Start().Should().BeTrue();
        p.WaitForExit(10_000).Should().BeTrue();
        p.ExitCode.Should().Be(0, $"git {string.Join(' ', args)} failed: {p.StandardError.ReadToEnd()}");
    }

    private static void ForceDeleteDirectory(string path)
    {
        foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(path, recursive: true);
    }

    public interface INotificationHandler<in TNotification>
    {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }

    public interface IDomainEventHandler<in TEvent>
    {
        Task Handle(TEvent domainEvent, CancellationToken cancellationToken);
    }

    public interface IIntegrationEventHandler<in TEvent>
    {
        Task Handle(TEvent integrationEvent, CancellationToken cancellationToken);
    }

    public sealed class ContentNodePayload
    {
        public string Title { get; set; } = string.Empty;
    }

    public sealed class ContentSavedNotification
    {
        public ContentNodePayload? Node { get; set; }
    }

    public sealed class MemberUpdatedDomainEvent
    {
        public ContentNodePayload? Profile { get; set; }
    }

    public sealed class OrderPlacedIntegrationEvent
    {
        public Guid EventId { get; set; }
        public ContentNodePayload? Order { get; set; }
    }

    public sealed class InProcessContentSavedHandler : INotificationHandler<ContentSavedNotification>
    {
        public Task Handle(ContentSavedNotification notification, CancellationToken cancellationToken)
        {
            // Dereference synthetic nested property unconditionally -> NRE on both poison and valid synthetic payloads.
            string? alwaysNull = null;
            _ = alwaysNull!.Length + (notification.Node?.Title.Length ?? 0);
            return Task.CompletedTask;
        }
    }

    public sealed class InProcessMemberUpdatedDomainHandler : IDomainEventHandler<MemberUpdatedDomainEvent>
    {
        public Task Handle(MemberUpdatedDomainEvent domainEvent, CancellationToken cancellationToken)
        {
            string? alwaysNull = null;
            _ = alwaysNull!.Length + (domainEvent.Profile?.Title.Length ?? 0);
            return Task.CompletedTask;
        }
    }

    public sealed class WireBrokerOrderIntegrationConsumer : IIntegrationEventHandler<OrderPlacedIntegrationEvent>
    {
        public Task Handle(OrderPlacedIntegrationEvent integrationEvent, CancellationToken cancellationToken)
        {
            string? alwaysNull = null;
            _ = alwaysNull!.Length + (integrationEvent.Order?.Title.Length ?? 0);
            return Task.CompletedTask;
        }
    }

    public sealed class Class3NotificationVsBrokerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddScoped<INotificationHandler<ContentSavedNotification>, InProcessContentSavedHandler>();
            services.AddScoped<IDomainEventHandler<MemberUpdatedDomainEvent>, InProcessMemberUpdatedDomainHandler>();
            services.AddScoped<IIntegrationEventHandler<OrderPlacedIntegrationEvent>, WireBrokerOrderIntegrationConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    [ApiController]
    public sealed class EvidencePublicClassifierTestController : ControllerBase
    {
        [HttpGet("/custom-gate/door")]
        public IActionResult ConfiguredLoginPage() => Ok(new { form = true });

        [HttpPost("/custom-gate/exit")]
        public IActionResult ConfiguredLogout() => Ok();

        [HttpGet("/custom-gate/denied")]
        public IActionResult ConfiguredAccessDenied() => Ok();

        [HttpGet("/v9/portal/enter")]
        public IActionResult UnusualSignInForm() => Ok(new { prompt = "credentials" });

        [HttpPost("/v9/portal/enter")]
        public async Task<IActionResult> UnusualSignInPost()
        {
            ClaimsPrincipal principal = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "demo")], "AppCookie"));
            await HttpContext.SignInAsync("AppCookie", principal);
            return Ok();
        }

        [HttpPost("/api/register-admin")]
        public IActionResult RegisterAdmin() => Ok(new { created = true, role = "Admin" });

        [HttpGet("/api/reports/export")]
        public IActionResult ExportReports() => Ok(new { rows = 10 });
    }

    private sealed class ExplicitControllerFeatureProvider(params Type[] controllerTypes)
        : Microsoft.AspNetCore.Mvc.ApplicationParts.IApplicationFeatureProvider<Microsoft.AspNetCore.Mvc.Controllers.ControllerFeature>
    {
        public void PopulateFeature(
            IEnumerable<Microsoft.AspNetCore.Mvc.ApplicationParts.ApplicationPart> parts,
            Microsoft.AspNetCore.Mvc.Controllers.ControllerFeature feature)
        {
            feature.Controllers.Clear();
            foreach (Type type in controllerTypes)
            {
                feature.Controllers.Add(System.Reflection.IntrospectionExtensions.GetTypeInfo(type));
            }
        }
    }
}
