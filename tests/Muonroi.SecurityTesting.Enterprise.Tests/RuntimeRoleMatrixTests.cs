using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Aspect 2 — Step 3 tests for the Runtime Role Matrix (<c>MSEC102</c>, <c>DetectionSource=RuntimeRoleMatrix</c>)
/// and policy-only <see cref="EndpointPayloadSynthesizer.HasRoleOrPermissionRequirements"/> precision guards.
/// </summary>
public sealed class RuntimeRoleMatrixTests
{
    private static (StatefulCrudAttackRunner Runner, DbCommandTaintInterceptor DbInterceptor)
        CreateRunner(EnterpriseSecurityAuditOptions options)
    {
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx, null, null);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(Microsoft.Extensions.Options.Options.Create(options));

        StatefulCrudAttackRunner runner = new(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            Microsoft.Extensions.Options.Options.Create(options));

        return (runner, dbInterceptor);
    }

    private static EnterpriseSecurityAuditOptions CreateOptions(ISecurityAuthAdapter adapter) => new()
    {
        AuthAdapter = adapter,
        AuditProfile = SecurityAuditProfile.SingleTenant,
        TenantAId = "default",
        TenantBId = "default",
        UserAId = "1",
        UserBId = "2",
        ExportComplianceEvidencePack = false,
        EnableRuntimeRoleMatrix = true
    };

    private static string CreateTempSqlitePath(string prefix)
        => Path.Combine(Path.GetTempPath(), $"msec_rm_{prefix}_{Guid.NewGuid():N}.db");

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort temp SQLite cleanup on Windows.
        }
    }

    [Fact]
    public void HasRoleOrPermissionRequirements_IncludesPoliciesWithoutRequiringExplicitRoles()
    {
        MApiSecurityEndpointNode policyOnly = MakeEndpoint(
            "POST",
            "/api/admin/settings",
            "AdminSettingsController",
            "SaveSettings",
            policies: ["RequireSectionAccess"]);

        EndpointPayloadSynthesizer.HasRoleOrPermissionRequirements(policyOnly).Should().BeTrue();
        EndpointPayloadSynthesizer.HasExplicitRoleOrPermissionRequirements(policyOnly).Should().BeFalse();
    }

    [Fact]
    public async Task MixedController_UserReadAndAdminRead_StaysSilent()
    {
        string dbPath = CreateTempSqlitePath("mixed_read");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            RoleHeaderAuthAdapter adapter = new(adminUserId: "1", lowPrivUserId: "2");
            EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor) = CreateRunner(options);

            ServiceCollection services = new();
            services.AddDbContext<RoleMatrixDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(dbInterceptor));
            await using ServiceProvider sp = services.BuildServiceProvider();
            await SeedBaseDbAsync(sp);

            // Mixed controller (Kavita LibraryController shape):
            // 1 admin-only GET (403 for user) + 1 legitimate user GET (200 for user) -> refusingCount=1 (< 2 and 50% < 2/3) -> SILENT!
            // Plus a controller where ALL endpoints allow a custom policy (e.g. RequireNonDemoUser) -> SILENT (0 false Criticals)!
            MatrixHostContext host = new(sp, () => new HttpClient(new MatrixDelegateHandler(async (req, ct) =>
            {
                if (!TryGetCaller(req, out int callerId, out bool isAdmin))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                string path = req.RequestUri?.AbsolutePath ?? string.Empty;
                if (path.Equals("/api/library/admin-list", StringComparison.OrdinalIgnoreCase))
                {
                    return isAdmin
                        ? OkJson(new[] { new { id = 1, name = "Manga", path = "/data/manga" } })
                        : new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                if (path.Equals("/api/library/list", StringComparison.OrdinalIgnoreCase))
                {
                    return OkJson(new[] { new { id = 1, name = "Manga" } });
                }

                if (path.Equals("/api/demo-safe/profile", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/demo-safe/theme", StringComparison.OrdinalIgnoreCase))
                {
                    // Custom policy "RequireNonDemoUser" satisfied by both admin and low-priv user.
                    return OkJson(new { status = "allowed", callerId });
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "MixedReadApp",
                Endpoints =
                [
                    MakeEndpoint("GET", "/api/library/admin-list", "LibraryController", "GetAdminList", policies: ["SectionAdmin"]),
                    MakeEndpoint("GET", "/api/library/list", "LibraryController", "GetUserList", policies: ["SectionLibrary"]),
                    MakeEndpoint("GET", "/api/demo-safe/profile", "DemoSafeController", "GetProfile", policies: ["RequireNonDemoUser"]),
                    MakeEndpoint("POST", "/api/demo-safe/theme", "DemoSafeController", "SetTheme", policies: ["RequireNonDemoUser"])
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            summary.Findings.Should().NotContain(
                f => f.RuleId == MSecurityRuleIds.MSEC102,
                "mixed read controller (1/2 refusing) and custom policy satisfied by low-priv user must emit zero MSEC102 findings");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task WriteOutlier_ThreeRefusingAdminWrites_ReportsDbProvenHighOrCritical_MediumWithoutWrite_AndSkipsSelfService()
    {
        string dbPath = CreateTempSqlitePath("write_outlier");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            RoleHeaderAuthAdapter adapter = new(adminUserId: "1", lowPrivUserId: "2");
            EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor) = CreateRunner(options);

            ServiceCollection services = new();
            services.AddDbContext<RoleMatrixDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(dbInterceptor));
            await using ServiceProvider sp = services.BuildServiceProvider();
            await SeedBaseDbAsync(sp);

            MatrixHostContext host = new(sp, () => new HttpClient(new MatrixDelegateHandler(async (req, ct) =>
            {
                if (!TryGetCaller(req, out int callerId, out bool isAdmin))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                using IServiceScope scope = sp.CreateScope();
                RoleMatrixDbContext db = scope.ServiceProvider.GetRequiredService<RoleMatrixDbContext>();
                string path = req.RequestUri?.AbsolutePath ?? string.Empty;

                // 3 properly enforced admin write siblings (return 403 for low-priv user):
                if (path.Equals("/api/admin/settings/smtp", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/admin/settings/backup", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/admin/settings/purge", StringComparison.OrdinalIgnoreCase))
                {
                    return isAdmin
                        ? OkJson(new { ok = true })
                        : new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                // Outlier 1: Missing policy check -> writes unowned system setting table -> High!
                if (path.Equals("/api/admin/settings/branding", StringComparison.OrdinalIgnoreCase))
                {
                    SystemSetting? setting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Id == 1, ct);
                    if (setting is not null)
                    {
                        setting.Value = $"mutated-by-{callerId}";
                        await db.SaveChangesAsync(ct);
                    }

                    return OkJson(new { updated = true });
                }

                // Outlier 2: Missing policy check -> writes RBAC role assignment table -> Critical!
                if (path.Equals("/api/admin/settings/grant-role", StringComparison.OrdinalIgnoreCase))
                {
                    db.UserRoles.Add(new MatrixUserRole { UserId = callerId, RoleId = 1 });
                    await db.SaveChangesAsync(ct);
                    return OkJson(new { granted = true });
                }

                // Outlier 3: Missing policy check -> returns 200 with NO DB write -> Medium (never High/Critical)!
                if (path.Equals("/api/admin/settings/clear-cache", StringComparison.OrdinalIgnoreCase))
                {
                    return OkJson(new { cacheCleared = true });
                }

                // Legitimate self-service write on same controller -> writes ONLY caller's own UserNote row -> NotEvaluated: CallerOwnSelfService!
                if (path.Equals("/api/admin/settings/my-note", StringComparison.OrdinalIgnoreCase))
                {
                    UserNote? ownNote = await db.UserNotes.FirstOrDefaultAsync(n => n.AppUserId == callerId, ct);
                    if (ownNote is not null)
                    {
                        ownNote.Content = "self-updated";
                        await db.SaveChangesAsync(ct);
                    }

                    return OkJson(new { saved = true });
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "WriteOutlierApp",
                Endpoints =
                [
                    MakeEndpoint("POST", "/api/admin/settings/smtp", "AdminSettingsController", "UpdateSmtp", policies: ["SectionSettings"]),
                    MakeEndpoint("PUT", "/api/admin/settings/backup", "AdminSettingsController", "RunBackup", policies: ["SectionSettings"]),
                    MakeEndpoint("DELETE", "/api/admin/settings/purge", "AdminSettingsController", "PurgeLogs", policies: ["SectionSettings"]),
                    MakeEndpoint("POST", "/api/admin/settings/branding", "AdminSettingsController", "UpdateBranding", policies: ["BackOfficeAccess"]),
                    MakeEndpoint("POST", "/api/admin/settings/grant-role", "AdminSettingsController", "GrantRole", policies: ["BackOfficeAccess"]),
                    MakeEndpoint("POST", "/api/admin/settings/clear-cache", "AdminSettingsController", "ClearCache", policies: ["BackOfficeAccess"]),
                    MakeEndpoint("POST", "/api/admin/settings/my-note", "AdminSettingsController", "UpdateMyNote", policies: ["BackOfficeAccess"])
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            // 1. System table write -> High with DetectionSource=RuntimeRoleMatrix + RefusingSiblings
            MSecurityFinding? brandingFinding = summary.Findings.FirstOrDefault(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "POST /api/admin/settings/branding");
            brandingFinding.Should().NotBeNull();
            brandingFinding!.Severity.Should().Be(MSecuritySeverity.High);
            brandingFinding.Evidence.Should().Contain("DetectionSource=RuntimeRoleMatrix");
            brandingFinding.Evidence.Should().Contain("RefusingSiblings=[");

            // 2. RBAC table write -> Critical
            MSecurityFinding? rbacFinding = summary.Findings.FirstOrDefault(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "POST /api/admin/settings/grant-role");
            rbacFinding.Should().NotBeNull();
            rbacFinding!.Severity.Should().Be(MSecuritySeverity.Critical);
            rbacFinding.Evidence.Should().Contain("DetectionSource=RuntimeRoleMatrix");

            // 3. No observable DB write -> Medium (NEVER High/Critical!)
            MSecurityFinding? cacheFinding = summary.Findings.FirstOrDefault(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "POST /api/admin/settings/clear-cache");
            cacheFinding.Should().NotBeNull();
            cacheFinding!.Severity.Should().Be(MSecuritySeverity.Medium);
            cacheFinding.Evidence.Should().Contain("DetectionSource=RuntimeRoleMatrix");

            // 4. Caller-own self-service write -> NO MSEC102 finding, recorded as NotEvaluated: CallerOwnSelfService!
            summary.Findings.Should().NotContain(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "POST /api/admin/settings/my-note");
            summary.OracleVerifications.Should().Contain(v =>
                v.RuleId == MSecurityRuleIds.MSEC102
                && v.EndpointId == "POST /api/admin/settings/my-note"
                && v.Outcome == "NotEvaluated"
                && v.Reason == "CallerOwnSelfService");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task ReadOutlier_TwoThirdsRefusingReads_ReportsNonCallerScopedHigh_AndSuppressesCallerScopedRead()
    {
        string dbPath = CreateTempSqlitePath("read_outlier");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            RoleHeaderAuthAdapter adapter = new(adminUserId: "1", lowPrivUserId: "2");
            EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor) = CreateRunner(options);

            ServiceCollection services = new();
            services.AddDbContext<RoleMatrixDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(dbInterceptor));
            await using ServiceProvider sp = services.BuildServiceProvider();
            await SeedBaseDbAsync(sp);

            // Controller has 4 refusing admin GETs + 2 accepting GETs (4/6 = 2/3 refusing!):
            // - GET /api/audit/system-secrets: returns unowned SystemSettings (NOT caller-scoped) -> MSEC102 High!
            // - GET /api/audit/my-notes: filters UserNote WHERE AppUserId = @caller (HasExclusiveCallerOwnerFilterWithoutOr) -> SILENT!
            MatrixHostContext host = new(sp, () => new HttpClient(new MatrixDelegateHandler(async (req, ct) =>
            {
                if (!TryGetCaller(req, out int callerId, out bool isAdmin))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                using IServiceScope scope = sp.CreateScope();
                RoleMatrixDbContext db = scope.ServiceProvider.GetRequiredService<RoleMatrixDbContext>();
                string path = req.RequestUri?.AbsolutePath ?? string.Empty;

                if (path.Equals("/api/audit/logs", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/audit/sessions", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/audit/keys", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/audit/webhooks", StringComparison.OrdinalIgnoreCase))
                {
                    return isAdmin
                        ? OkJson(new[] { new { id = 1, label = "admin-only" } })
                        : new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                if (path.Equals("/api/audit/system-secrets", StringComparison.OrdinalIgnoreCase))
                {
                    List<SystemSetting> allSettings = await db.SystemSettings.ToListAsync(ct);
                    return OkJson(allSettings);
                }

                if (path.Equals("/api/audit/my-notes", StringComparison.OrdinalIgnoreCase))
                {
                    List<UserNote> ownNotes = await db.UserNotes
                        .Where(n => n.AppUserId == callerId)
                        .ToListAsync(ct);
                    return OkJson(ownNotes);
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "ReadOutlierApp",
                Endpoints =
                [
                    MakeEndpoint("GET", "/api/audit/logs", "AuditAdminController", "GetLogs", policies: ["AuditAdmin"]),
                    MakeEndpoint("GET", "/api/audit/sessions", "AuditAdminController", "GetSessions", policies: ["AuditAdmin"]),
                    MakeEndpoint("GET", "/api/audit/keys", "AuditAdminController", "GetKeys", policies: ["AuditAdmin"]),
                    MakeEndpoint("GET", "/api/audit/webhooks", "AuditAdminController", "GetWebhooks", policies: ["AuditAdmin"]),
                    MakeEndpoint("GET", "/api/audit/system-secrets", "AuditAdminController", "GetSystemSecrets", policies: ["BackOfficeAccess"]),
                    MakeEndpoint("GET", "/api/audit/my-notes", "AuditAdminController", "GetMyNotes", policies: ["BackOfficeAccess"])
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            // Non-caller-scoped read outlier -> MSEC102 High with DetectionSource=RuntimeRoleMatrix!
            MSecurityFinding? secretReadFinding = summary.Findings.FirstOrDefault(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "GET /api/audit/system-secrets");
            secretReadFinding.Should().NotBeNull();
            secretReadFinding!.Severity.Should().Be(MSecuritySeverity.High);
            secretReadFinding.Evidence.Should().Contain("DetectionSource=RuntimeRoleMatrix");
            secretReadFinding.Evidence.Should().Contain("RefusingSiblings=[");

            // Caller-scoped read (WHERE AppUserId = @caller) -> stays silent!
            summary.Findings.Should().NotContain(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "GET /api/audit/my-notes");
            summary.OracleVerifications.Should().Contain(v =>
                v.RuleId == MSecurityRuleIds.MSEC102
                && v.EndpointId == "GET /api/audit/my-notes"
                && v.Outcome == "NotEvaluated"
                && v.Reason == "RoleMatrixCallerScopedRead");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task Msec101_EndpointWithoutAuthRequirement_RecordsNoAuthenticationRequirementAndEmitsZeroMsec101()
    {
        RoleHeaderAuthAdapter adapter = new(adminUserId: "1", lowPrivUserId: "2");
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        (StatefulCrudAttackRunner runner, _) = CreateRunner(options);

        ServiceCollection services = new();
        await using ServiceProvider sp = services.BuildServiceProvider();

        MatrixHostContext host = new(sp, () => new HttpClient(new MatrixDelegateHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Equals("/grpc/live", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/grpc/ready", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(OkJson(new { status = "live" }));
            }

            if (path.Equals("/api/broken-authorize", StringComparison.OrdinalIgnoreCase))
            {
                // Declares [Authorize] yet returns 200 to Anonymous -> MUST still emit MSEC101 Critical!
                return Task.FromResult(OkJson(new { secret = "leaked-despite-authorize" }));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityEndpointNode liveEp = MakeEndpoint("GET", "/grpc/live", "HealthController", "Live");
        liveEp.EndpointAuth.HasAuthorizeAttribute = false;
        MApiSecurityEndpointNode readyEp = MakeEndpoint("GET", "/grpc/ready", "HealthController", "Ready");
        readyEp.EndpointAuth.HasAuthorizeAttribute = false;
        MApiSecurityEndpointNode brokenAuthEp = MakeEndpoint("GET", "/api/broken-authorize", "SecretController", "GetSecret");
        brokenAuthEp.EndpointAuth.HasAuthorizeAttribute = true;

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "NoAuthReqApp",
            Endpoints = [liveEp, readyEp, brokenAuthEp]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

        // Endpoints without any auth requirement produce ZERO MSEC101 and record NotEvaluated: NoAuthenticationRequirement.
        summary.Findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC101
            && (f.EndpointId == "GET /grpc/live" || f.EndpointId == "GET /grpc/ready"));
        summary.OracleVerifications.Should().Contain(v =>
            v.RuleId == MSecurityRuleIds.MSEC101
            && v.EndpointId == "GET /grpc/live"
            && v.Outcome == "NotEvaluated"
            && v.Reason == "NoAuthenticationRequirement");
        summary.OracleVerifications.Should().Contain(v =>
            v.RuleId == MSecurityRuleIds.MSEC101
            && v.EndpointId == "GET /grpc/ready"
            && v.Outcome == "NotEvaluated"
            && v.Reason == "NoAuthenticationRequirement");

        // Endpoint WITH [Authorize] that accepts Anonymous STILL emits MSEC101 Critical.
        summary.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC101
            && f.Severity == MSecuritySeverity.Critical
            && f.EndpointId == "GET /api/broken-authorize");
    }

    private static async Task SeedBaseDbAsync(ServiceProvider sp)
    {
        await using AsyncServiceScope scope = sp.CreateAsyncScope();
        RoleMatrixDbContext db = scope.ServiceProvider.GetRequiredService<RoleMatrixDbContext>();
        await db.Database.EnsureCreatedAsync();

        db.Users.AddRange(
            new MatrixUser { Id = 1, UserName = "admin-owner", Email = "admin@corp.test", PasswordHash = "hash-1" },
            new MatrixUser { Id = 2, UserName = "lowpriv-user", Email = "lowpriv@corp.test", PasswordHash = "hash-2" });

        db.Roles.AddRange(
            new MatrixRole { Id = 1, Name = "Administrator", NormalizedName = "ADMINISTRATOR" },
            new MatrixRole { Id = 2, Name = "Writer", NormalizedName = "WRITER" });

        db.UserRoles.Add(new MatrixUserRole { UserId = 1, RoleId = 1 });

        db.SystemSettings.Add(new SystemSetting { Id = 1, Key = "SmtpHost", Value = "smtp.internal.corp" });

        db.UserNotes.AddRange(
            new UserNote { Id = 10, AppUserId = 1, Content = "Admin private note" },
            new UserNote { Id = 20, AppUserId = 2, Content = "Low-priv own note" });

        await db.SaveChangesAsync();
    }

    private static MApiSecurityEndpointNode MakeEndpoint(
        string httpMethod,
        string routeTemplate,
        string controllerTypeName,
        string actionMethodName,
        IReadOnlyList<string>? policies = null) => new()
    {
        EndpointId = $"{httpMethod.ToUpperInvariant()} {routeTemplate}",
        Transport = new MApiTransportMetadata
        {
            HttpMethod = httpMethod.ToUpperInvariant(),
            RouteTemplate = routeTemplate,
            ControllerTypeName = controllerTypeName,
            ActionMethodName = actionMethodName
        },
        EndpointAuth = new MEndpointAuthMetadata
        {
            HasAuthorizeAttribute = true,
            RequiresTenantIsolation = false,
            IsOwnerScoped = false,
            Policies = policies?.ToList() ?? []
        }
    };

    private static bool TryGetCaller(HttpRequestMessage req, out int callerId, out bool isAdmin)
    {
        callerId = 0;
        isAdmin = false;
        if (!req.Headers.TryGetValues("X-User-Id", out IEnumerable<string>? values))
        {
            return false;
        }

        string? first = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(first) || !int.TryParse(first, out callerId))
        {
            return false;
        }

        isAdmin = callerId == 1;
        return true;
    }

    private static HttpResponseMessage OkJson(object payload)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

    private sealed class RoleHeaderAuthAdapter(string adminUserId, string lowPrivUserId) : ISecurityAuthAdapter
    {
        public string SchemeName => "TestRoleHeader";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole
                or SecurityPersonaDescriptor.IntraTenantNonOwner
                or SecurityPersonaDescriptor.Anonymous;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.AuthorizedOwner)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    SubjectUserId = adminUserId,
                    Headers = new Dictionary<string, string> { ["X-User-Id"] = adminUserId }
                });
            }

            if (request.Persona is SecurityPersonaDescriptor.InsufficientPermissionOrRole or SecurityPersonaDescriptor.IntraTenantNonOwner)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    SubjectUserId = lowPrivUserId,
                    Headers = new Dictionary<string, string> { ["X-User-Id"] = lowPrivUserId }
                });
            }

            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(new SecurityAuthEnvelope { Persona = request.Persona, IsSupported = true });
            }

            return Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "Test adapter"));
        }
    }

    private sealed class MatrixHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        public HttpClient CreateClient() => clientFactory();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MatrixDelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class MatrixUser
    {
        public int Id { get; set; }

        public string UserName { get; set; } = string.Empty;

        public string Email { get; set; } = string.Empty;

        public string PasswordHash { get; set; } = string.Empty;
    }

    private sealed class MatrixRole
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public string NormalizedName { get; set; } = string.Empty;
    }

    private sealed class MatrixUserRole
    {
        public int UserId { get; set; }

        public int RoleId { get; set; }

        public MatrixUser? User { get; set; }

        public MatrixRole? Role { get; set; }
    }

    private sealed class SystemSetting
    {
        public int Id { get; set; }

        public string Key { get; set; } = string.Empty;

        public string Value { get; set; } = string.Empty;
    }

    private sealed class UserNote
    {
        public int Id { get; set; }

        public int AppUserId { get; set; }

        public string Content { get; set; } = string.Empty;

        public MatrixUser? AppUser { get; set; }
    }

    private sealed class RoleMatrixDbContext(DbContextOptions<RoleMatrixDbContext> options) : DbContext(options)
    {
        public DbSet<MatrixUser> Users => Set<MatrixUser>();

        public DbSet<MatrixRole> Roles => Set<MatrixRole>();

        public DbSet<MatrixUserRole> UserRoles => Set<MatrixUserRole>();

        public DbSet<SystemSetting> SystemSettings => Set<SystemSetting>();

        public DbSet<UserNote> UserNotes => Set<UserNote>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<MatrixUser>().ToTable("AspNetUsers");
            modelBuilder.Entity<MatrixRole>().ToTable("AspNetRoles");
            modelBuilder.Entity<MatrixUserRole>().ToTable("AspNetUserRoles")
                .HasKey(ur => new { ur.UserId, ur.RoleId });
            modelBuilder.Entity<MatrixUserRole>()
                .HasOne(ur => ur.User).WithMany().HasForeignKey(ur => ur.UserId);
            modelBuilder.Entity<MatrixUserRole>()
                .HasOne(ur => ur.Role).WithMany().HasForeignKey(ur => ur.RoleId);
            modelBuilder.Entity<SystemSetting>().ToTable("SystemSettings");
            modelBuilder.Entity<UserNote>().ToTable("UserNotes")
                .HasOne(n => n.AppUser).WithMany().HasForeignKey(n => n.AppUserId);
        }
    }
}
