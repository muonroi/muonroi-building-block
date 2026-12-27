using System.Diagnostics;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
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
    // Class 1: MSEC001 Static Cap (Medium) + Silent on Public-By-Design Routes
    // =========================================================================

    [Fact]
    public void Class1_Msec001_IsSilentOnAuthFlowOpenApiAndCatchAll_AndCappedAtMediumOnUnprotectedApi()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "PrecisionClass1App",
            Endpoints =
            [
                // Auth-flow endpoints (must be completely silent for MSEC001)
                MakeEndpoint("GET", "/account/login", "AccountController", "Login"),
                MakeEndpoint("POST", "/account/login", "AccountController", "Login"),
                MakeEndpoint("POST", "/account/login-with-2fa", "AccountController", "LoginWith2fa"),
                MakeEndpoint("POST", "/account/register", "AccountController", "Register"),
                MakeEndpoint("POST", "/account/sign-out", "AccountController", "SignOut"),
                MakeEndpoint("GET", "/account/external-login", "AccountController", "ExternalLogin"),
                MakeEndpoint("GET", "/signin-oidc", "OidcController", "Callback"),
                MakeEndpoint("POST", "/connect/token", "TokenController", "Exchange"),

                // OpenAPI documents (must be completely silent for MSEC001)
                MakeEndpoint("GET", "/swagger/v1/swagger.json", "SwaggerDocumentController", "GetDocument"),
                MakeEndpoint("GET", "/openapi/v1.json", "OpenApiEndpoint", "Get"),

                // Public front-end catch-all routes (with and without :nonfile; must be silent for MSEC001)
                MakeEndpoint("GET", "/{*slug}", "FrontEndController", "Render"),
                MakeEndpoint("GET", "/{**path}", "CmsRenderController", "Index"),

                // Ordinary unprotected API endpoint -> MUST emit MSEC001 at Medium (NEVER Critical)
                MakeEndpoint("GET", "/api/reports/export", "ReportsController", "Export"),
                MakeEndpoint("POST", "/api/documents/publish", "DocumentsController", "Publish")
            ]
        };

        StaticPolicyAuditor auditor = new();
        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(
            graph,
            new MuonroiSecurityTestOptions { Profile = SecurityAuditProfile.SingleTenant });
        List<MSecurityFinding> msec001 = findings.Where(static f => f.RuleId == MSecurityRuleIds.MSEC001).ToList();

        msec001.Should().HaveCount(2);
        msec001.Should().OnlyContain(static f => f.Severity == MSecuritySeverity.Medium);
        msec001.Should().NotContain(static f => f.Severity >= MSecuritySeverity.High);
        msec001.Select(static f => f.EndpointId).Should().BeEquivalentTo(
            ["GET /api/reports/export", "POST /api/documents/publish"]);
    }

    [Fact]
    public void Class1_AuthenticatedLogoutAndAdminRoutes_AreNotTreatedAsPublicByDesign()
    {
        MApiSecurityEndpointNode protectedLogout = MakeEndpoint(
            "POST",
            "/api/auth/logout",
            "AuthController",
            "Logout",
            hasAuthorize: true);
        MApiSecurityEndpointNode unprotectedAdmin = MakeEndpoint(
            "DELETE",
            "/api/auth/sessions/{id}",
            "AuthController",
            "DeleteSession",
            hasAuthorize: false);

        PublicEndpointRouteClassifier.IsPublicByDesignForMissingAuth(protectedLogout).Should().BeFalse();
        PublicEndpointRouteClassifier.IsPublicByDesignForMissingAuth(unprotectedAdmin).Should().BeFalse();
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
}
