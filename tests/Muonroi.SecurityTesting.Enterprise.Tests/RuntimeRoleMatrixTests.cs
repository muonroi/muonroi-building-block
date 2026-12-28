using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Aspect 2 — Step 3 tests for the Runtime Role Matrix (<c>MSEC102</c>, <c>DetectionSource=RuntimeRoleMatrix</c>),
/// stricter <c>&gt;= 2/3</c> Read &amp; Write sibling-outlier rules, deferred post-simulation state isolation,
/// cross-rule duplicate corroboration (<c>Corroborates=MSEC103</c>), and policy-only
/// <see cref="EndpointPayloadSynthesizer.HasRoleOrPermissionRequirements"/> precision guards.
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

    private static EnterpriseSecurityAuditOptions CreateOptions(ISecurityAuthAdapter adapter, bool enableRoleMatrix = true) => new()
    {
        AuthAdapter = adapter,
        AuditProfile = SecurityAuditProfile.SingleTenant,
        TenantAId = "default",
        TenantBId = "default",
        UserAId = "1",
        UserBId = "2",
        ExportComplianceEvidencePack = false,
        EnableRuntimeRoleMatrix = enableRoleMatrix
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
            MatrixHostContext host = new(sp, () => new HttpClient(new MatrixDelegateHandler((req, _) =>
            {
                if (!TryGetCaller(req, out int callerId, out bool isAdmin))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                }

                string path = req.RequestUri?.AbsolutePath ?? string.Empty;
                if (path.Equals("/api/library/admin-list", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(isAdmin
                        ? OkJson(new[] { new { id = 1, name = "Manga", path = "/data/manga" } })
                        : new HttpResponseMessage(HttpStatusCode.Forbidden));
                }

                if (path.Equals("/api/library/list", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(OkJson(new[] { new { id = 1, name = "Manga" } }));
                }

                if (path.Equals("/api/demo-safe/profile", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/demo-safe/theme", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(OkJson(new { status = "allowed", callerId }));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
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
    public async Task WriteOutlier_TwoThirdsRefusingWrites_ReportsDbProvenHighOrCritical_MediumWithoutWrite_AndSkipsSelfService()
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

            // Four controllers, each with 3 refusing admin writes + 1 accepting write (3/4 = 75% >= 2/3):
            // 1. BrandingController -> unowned SystemSettings write -> High
            // 2. RoleGrantController -> RBAC AspNetUserRoles write -> Critical
            // 3. CacheAdminController -> 200 with NO observable DB write -> Medium
            // 4. SelfServiceAdminController -> writes ONLY caller's own UserNote row -> NotEvaluated: CallerOwnSelfService
            MatrixHostContext host = new(sp, () => new HttpClient(new MatrixDelegateHandler(async (req, ct) =>
            {
                if (!TryGetCaller(req, out int callerId, out bool isAdmin))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                using IServiceScope scope = sp.CreateScope();
                RoleMatrixDbContext db = scope.ServiceProvider.GetRequiredService<RoleMatrixDbContext>();
                string path = req.RequestUri?.AbsolutePath ?? string.Empty;

                if (path.EndsWith("/locked-1", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith("/locked-2", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith("/locked-3", StringComparison.OrdinalIgnoreCase))
                {
                    return isAdmin
                        ? OkJson(new { ok = true })
                        : new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                if (path.Equals("/api/branding/update", StringComparison.OrdinalIgnoreCase))
                {
                    SystemSetting? setting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Id == 1, ct);
                    if (setting is not null)
                    {
                        setting.Value = $"mutated-by-{callerId}";
                        await db.SaveChangesAsync(ct);
                    }

                    return OkJson(new { updated = true });
                }

                if (path.Equals("/api/roles/grant", StringComparison.OrdinalIgnoreCase))
                {
                    db.UserRoles.Add(new MatrixUserRole { UserId = callerId, RoleId = 1 });
                    await db.SaveChangesAsync(ct);
                    return OkJson(new { granted = true });
                }

                if (path.Equals("/api/cache/clear", StringComparison.OrdinalIgnoreCase))
                {
                    return OkJson(new { cacheCleared = true });
                }

                if (path.Equals("/api/notes/my-note", StringComparison.OrdinalIgnoreCase))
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
                    // Controller 1: 3/4 refusing -> SystemSettings write -> High
                    MakeEndpoint("POST", "/api/branding/locked-1", "BrandingController", "Locked1", policies: ["SectionSettings"]),
                    MakeEndpoint("PUT", "/api/branding/locked-2", "BrandingController", "Locked2", policies: ["SectionSettings"]),
                    MakeEndpoint("DELETE", "/api/branding/locked-3", "BrandingController", "Locked3", policies: ["SectionSettings"]),
                    MakeEndpoint("POST", "/api/branding/update", "BrandingController", "UpdateBranding", policies: ["BackOfficeAccess"]),

                    // Controller 2: 3/4 refusing -> RBAC write -> Critical
                    MakeEndpoint("POST", "/api/roles/locked-1", "RoleGrantController", "Locked1", policies: ["SectionUsers"]),
                    MakeEndpoint("PUT", "/api/roles/locked-2", "RoleGrantController", "Locked2", policies: ["SectionUsers"]),
                    MakeEndpoint("DELETE", "/api/roles/locked-3", "RoleGrantController", "Locked3", policies: ["SectionUsers"]),
                    MakeEndpoint("POST", "/api/roles/grant", "RoleGrantController", "GrantRole", policies: ["BackOfficeAccess"]),

                    // Controller 3: 3/4 refusing -> 200 with NO DB write -> Medium
                    MakeEndpoint("POST", "/api/cache/locked-1", "CacheAdminController", "Locked1", policies: ["SectionSettings"]),
                    MakeEndpoint("PUT", "/api/cache/locked-2", "CacheAdminController", "Locked2", policies: ["SectionSettings"]),
                    MakeEndpoint("DELETE", "/api/cache/locked-3", "CacheAdminController", "Locked3", policies: ["SectionSettings"]),
                    MakeEndpoint("POST", "/api/cache/clear", "CacheAdminController", "ClearCache", policies: ["BackOfficeAccess"]),

                    // Controller 4: 3/4 refusing -> caller-own self-service write -> NotEvaluated: CallerOwnSelfService
                    MakeEndpoint("POST", "/api/notes/locked-1", "SelfServiceAdminController", "Locked1", policies: ["SectionSettings"]),
                    MakeEndpoint("PUT", "/api/notes/locked-2", "SelfServiceAdminController", "Locked2", policies: ["SectionSettings"]),
                    MakeEndpoint("DELETE", "/api/notes/locked-3", "SelfServiceAdminController", "Locked3", policies: ["SectionSettings"]),
                    MakeEndpoint("POST", "/api/notes/my-note", "SelfServiceAdminController", "UpdateMyNote", policies: ["BackOfficeAccess"])
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            // 1. System table write -> High with DetectionSource=RuntimeRoleMatrix + RefusingSiblings
            MSecurityFinding? brandingFinding = summary.Findings.FirstOrDefault(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "POST /api/branding/update");
            brandingFinding.Should().NotBeNull();
            brandingFinding!.Severity.Should().Be(MSecuritySeverity.High);
            brandingFinding.Evidence.Should().Contain("DetectionSource=RuntimeRoleMatrix");
            brandingFinding.Evidence.Should().Contain("RefusingSiblings=[");

            // 2. RBAC table write -> Critical
            MSecurityFinding? rbacFinding = summary.Findings.FirstOrDefault(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "POST /api/roles/grant");
            rbacFinding.Should().NotBeNull();
            rbacFinding!.Severity.Should().Be(MSecuritySeverity.Critical);
            rbacFinding.Evidence.Should().Contain("DetectionSource=RuntimeRoleMatrix");

            // 3. No observable DB write -> Medium (NEVER High/Critical!)
            MSecurityFinding? cacheFinding = summary.Findings.FirstOrDefault(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "POST /api/cache/clear");
            cacheFinding.Should().NotBeNull();
            cacheFinding!.Severity.Should().Be(MSecuritySeverity.Medium);
            cacheFinding.Evidence.Should().Contain("DetectionSource=RuntimeRoleMatrix");

            // 4. Caller-own self-service write -> NO MSEC102 finding, recorded as NotEvaluated: CallerOwnSelfService!
            summary.Findings.Should().NotContain(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "POST /api/notes/my-note");
            summary.OracleVerifications.Should().Contain(v =>
                v.RuleId == MSecurityRuleIds.MSEC102
                && v.EndpointId == "POST /api/notes/my-note"
                && v.Outcome == "NotEvaluated"
                && v.Reason == "CallerOwnSelfService");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task WriteOutlier_ThreeRefusingOutOfNineEvaluated_EBerthPlanningShape_StaysSilent()
    {
        string dbPath = CreateTempSqlitePath("planning_shape");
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

            // Reproduces eBerth planning controller: 3 supervisor-only actions (approve/reject/unpublish -> 403)
            // alongside 6 normal member writes (3/9 = 33% < 2/3) -> MUST stay 100% silent!
            // Also reproduces Kavita Scrobbling: 2 admin GETs (403) + 2 user writes (200) -> MUST NOT trigger writes from GETs!
            MatrixHostContext host = new(sp, () => new HttpClient(new MatrixDelegateHandler(async (req, ct) =>
            {
                if (!TryGetCaller(req, out int callerId, out bool isAdmin))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                using IServiceScope scope = sp.CreateScope();
                RoleMatrixDbContext db = scope.ServiceProvider.GetRequiredService<RoleMatrixDbContext>();
                string path = req.RequestUri?.AbsolutePath ?? string.Empty;

                if (path.Equals("/api/workspaces/approve", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/workspaces/reject", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/workspaces/unpublish", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/scrobbling/errors", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/scrobbling/events", StringComparison.OrdinalIgnoreCase))
                {
                    return isAdmin
                        ? OkJson(new { ok = true })
                        : new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                if (path.StartsWith("/api/workspaces/", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/api/scrobbling/", StringComparison.OrdinalIgnoreCase))
                {
                    SystemSetting? setting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Id == 1, ct);
                    if (setting is not null)
                    {
                        setting.Value = $"member-write-{callerId}-{path}";
                        await db.SaveChangesAsync(ct);
                    }

                    return OkJson(new { ok = true });
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "PlanningAndScrobblingShapeApp",
                Endpoints =
                [
                    MakeEndpoint("POST", "/api/workspaces/approve", "WorkspacesController", "Approve", policies: ["Supervisor"]),
                    MakeEndpoint("POST", "/api/workspaces/reject", "WorkspacesController", "Reject", policies: ["Supervisor"]),
                    MakeEndpoint("POST", "/api/workspaces/unpublish", "WorkspacesController", "Unpublish", policies: ["Supervisor"]),
                    MakeEndpoint("POST", "/api/workspaces/create", "WorkspacesController", "Create"),
                    MakeEndpoint("PUT", "/api/workspaces/edit", "WorkspacesController", "Edit"),
                    MakeEndpoint("POST", "/api/workspaces/restore", "WorkspacesController", "Restore"),
                    MakeEndpoint("PATCH", "/api/workspaces/draft", "WorkspacesController", "Draft"),
                    MakeEndpoint("POST", "/api/workspaces/clone", "WorkspacesController", "Clone"),
                    MakeEndpoint("DELETE", "/api/workspaces/pending", "WorkspacesController", "DiscardPending"),

                    // Scrobbling shape: 2 admin GETs refused + 2 member writes accepted -> 0 refusing writes -> silent!
                    MakeEndpoint("GET", "/api/scrobbling/errors", "ScrobblingController", "GetErrors", policies: ["Admin"]),
                    MakeEndpoint("GET", "/api/scrobbling/events", "ScrobblingController", "GetEvents", policies: ["Admin"]),
                    MakeEndpoint("POST", "/api/scrobbling/add-hold", "ScrobblingController", "AddHold"),
                    MakeEndpoint("DELETE", "/api/scrobbling/remove-hold", "ScrobblingController", "RemoveHold")
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            summary.Findings.Should().NotContain(
                f => f.RuleId == MSecurityRuleIds.MSEC102,
                "3/9 refusing writes (< 2/3) and cross-verb refused GETs must emit zero MSEC102 findings");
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

            // Controller has 4 refusing admin GETs + 3 accepting GETs (4/7... make 5 refusing + 2 accepting, or 6 refusing + 3 accepting = 2/3!):
            // - GET /api/audit/all-user-notes: returns unfiltered UserNotes (proven non-caller user data!) -> MSEC102 High!
            // - GET /api/audit/tree-catalog: returns unowned SystemSettings / navigation tree -> MSEC102 Medium (conservative High)!
            // - GET /api/audit/my-notes: filters UserNote WHERE AppUserId = @caller -> SILENT!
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
                    || path.Equals("/api/audit/webhooks", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/audit/tokens", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/audit/grants", StringComparison.OrdinalIgnoreCase))
                {
                    return isAdmin
                        ? OkJson(new[] { new { id = 1, label = "admin-only" } })
                        : new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                if (path.Equals("/api/audit/all-user-notes", StringComparison.OrdinalIgnoreCase))
                {
                    List<UserNote> allNotes = await db.UserNotes.ToListAsync(ct);
                    return OkJson(allNotes);
                }

                if (path.Equals("/api/audit/tree-catalog", StringComparison.OrdinalIgnoreCase))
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
                    MakeEndpoint("GET", "/api/audit/tokens", "AuditAdminController", "GetTokens", policies: ["AuditAdmin"]),
                    MakeEndpoint("GET", "/api/audit/grants", "AuditAdminController", "GetGrants", policies: ["AuditAdmin"]),
                    MakeEndpoint("GET", "/api/audit/all-user-notes", "AuditAdminController", "GetAllUserNotes", policies: ["BackOfficeAccess"]),
                    MakeEndpoint("GET", "/api/audit/tree-catalog", "AuditAdminController", "GetTreeCatalog", policies: ["BackOfficeAccess"]),
                    MakeEndpoint("GET", "/api/audit/my-notes", "AuditAdminController", "GetMyNotes", policies: ["BackOfficeAccess"])
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            MSecurityFinding? userNotesReadFinding = summary.Findings.FirstOrDefault(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "GET /api/audit/all-user-notes");
            userNotesReadFinding.Should().NotBeNull();
            userNotesReadFinding!.Severity.Should().Be(
                MSecuritySeverity.High,
                "unfiltered read of a user-owned table (non-caller data) must remain High");
            userNotesReadFinding.Evidence.Should().Contain("DetectionSource=RuntimeRoleMatrix");
            userNotesReadFinding.Evidence.Should().Contain("RefusingSiblings=[");

            MSecurityFinding? catalogReadFinding = summary.Findings.FirstOrDefault(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "GET /api/audit/tree-catalog");
            catalogReadFinding.Should().NotBeNull();
            catalogReadFinding!.Severity.Should().Be(
                MSecuritySeverity.Medium,
                "unowned/catalog/tree read without proven non-caller user data must stay conservative Medium");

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
    public async Task DeferredPostSimulation_CorroboratesStrongerMsec103_AndLeavesEarlierRuleFindingsIdentical()
    {
        string dbPath = CreateTempSqlitePath("deferred_corroborate");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            RoleHeaderAuthAdapter adapter = new(adminUserId: "1", lowPrivUserId: "2");
            ServiceCollection services = new();
            SecurityProbeCaptureContext sharedCapture = new();
            DbCommandTaintInterceptor sharedInterceptor = new(sharedCapture);
            services.AddDbContext<RoleMatrixDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(sharedInterceptor));
            await using ServiceProvider sp = services.BuildServiceProvider();
            await SeedBaseDbAsync(sp);

            MatrixHostContext MakeHost() => new(sp, () => new HttpClient(new MatrixDelegateHandler(async (req, ct) =>
            {
                if (!TryGetCaller(req, out _, out bool isAdmin))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                using IServiceScope scope = sp.CreateScope();
                RoleMatrixDbContext db = scope.ServiceProvider.GetRequiredService<RoleMatrixDbContext>();
                string path = req.RequestUri?.AbsolutePath ?? string.Empty;

                if (path.Equals("/api/stats/a", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/stats/b", StringComparison.OrdinalIgnoreCase))
                {
                    return isAdmin
                        ? OkJson(new[] { new { metric = "admin-only" } })
                        : new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                if (path.Equals("/api/stats/activity", StringComparison.OrdinalIgnoreCase))
                {
                    List<SystemSetting> allSettings = await db.SystemSettings.ToListAsync(ct);
                    return OkJson(allSettings);
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "DeferredCorroborationApp",
                Endpoints =
                [
                    MakeEndpoint("GET", "/api/stats/a", "StatsController", "GetA", policies: ["Admin"]),
                    MakeEndpoint("GET", "/api/stats/b", "StatsController", "GetB", policies: ["Admin"]),
                    MakeEndpoint("GET", "/api/stats/activity", "StatsController", "GetActivity", policies: ["BackOffice"])
                ]
            };

            // 1. Run with matrix OFF -> baseline of all non-matrix rules.
            EnterpriseSecurityAuditOptions offOptions = CreateOptions(adapter, enableRoleMatrix: false);
            (StatefulCrudAttackRunner offRunner, _) = CreateRunner(offOptions);
            StatefulCrudAttackRunSummary offSummary = await offRunner.RunAsync(MakeHost(), graph, CancellationToken.None);

            // 2. Run with matrix ON + deferred (orchestrator mode) -> RunAsync MUST emit identical non-matrix findings!
            EnterpriseSecurityAuditOptions onOptions = CreateOptions(adapter, enableRoleMatrix: true);
            (StatefulCrudAttackRunner onRunner, _) = CreateRunner(onOptions);
            MatrixHostContext deferredHost = MakeHost();
            deferredHost.Properties[StatefulCrudAttackRunner.DeferRuntimeRoleMatrixPropertyKey] = true;
            StatefulCrudAttackRunSummary onInitialSummary = await onRunner.RunAsync(deferredHost, graph, CancellationToken.None);

            onInitialSummary.Findings.Select(static f => $"{f.RuleId}|{f.Severity}|{f.EndpointId}")
                .Should().BeEquivalentTo(offSummary.Findings.Select(static f => $"{f.RuleId}|{f.Severity}|{f.EndpointId}"));

            // 3. Simulate a stronger MSEC103 High finding already proven on GET /api/stats/activity before Phase 7b runs:
            MSecurityFinding priorMsec103 = new()
            {
                RuleId = MSecurityRuleIds.MSEC103,
                Severity = MSecuritySeverity.High,
                EndpointId = "GET /api/stats/activity",
                Message = "Direct BOLA proven on GET /api/stats/activity",
                Evidence = "VictimRowDisclosed=True",
                IsRuntimeFinding = true
            };

            StatefulCrudAttackRunSummary? postMatrixSummary = await onRunner.ExecuteDeferredRuntimeRoleMatrixAsync(
                deferredHost,
                graph,
                priorFindings: [priorMsec103],
                CancellationToken.None);

            postMatrixSummary.Should().NotBeNull();
            postMatrixSummary!.Findings.Should().NotContain(
                f => f.RuleId == MSecurityRuleIds.MSEC102 && f.EndpointId == "GET /api/stats/activity",
                "duplicate MSEC102 must be suppressed when MSEC103 already proves the same endpoint");
            priorMsec103.Evidence.Should().Contain("Corroborates=MSEC102(RuntimeRoleMatrix)");
            postMatrixSummary.OracleVerifications.Should().Contain(v =>
                v.RuleId == MSecurityRuleIds.MSEC102
                && v.EndpointId == "GET /api/stats/activity"
                && v.Outcome == "NotEvaluated"
                && v.Reason == "Corroborates=MSEC103"
                && v.Details!.Contains("Corroborates=MSEC103", StringComparison.Ordinal));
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

        summary.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC101
            && f.Severity == MSecuritySeverity.Critical
            && f.EndpointId == "GET /api/broken-authorize");
    }

    [Fact]
    public async Task VerticalSlice_SingleActionControllers_MergeByRoutePrefixAndDetectOutlier_AndNullTargetNotBlocked()
    {
        string dbPath = CreateTempSqlitePath("vertical_slice");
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

            // Vertical-slice architecture: every action is in its own controller class!
            // Read group (/umbraco/management/api/v1/indexer): 2 refusing + 1 accepting -> MSEC102 High
            // Write group (/umbraco/management/api/v1/template): 2 refusing + 1 accepting with route {id} & no seeded ID -> MSEC102 High (and ZERO RoleMatrixProtectedPersonaTarget!)
            MatrixHostContext host = new(sp, () => new HttpClient(new MatrixDelegateHandler(async (req, ct) =>
            {
                if (!TryGetCaller(req, out int callerId, out bool isAdmin))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                using IServiceScope scope = sp.CreateScope();
                RoleMatrixDbContext db = scope.ServiceProvider.GetRequiredService<RoleMatrixDbContext>();
                string path = req.RequestUri?.AbsolutePath ?? string.Empty;

                if (path.Equals("/umbraco/management/api/v1/indexer", StringComparison.OrdinalIgnoreCase)
                    || (path.StartsWith("/umbraco/management/api/v1/indexer/", StringComparison.OrdinalIgnoreCase)
                        && !path.Equals("/umbraco/management/api/v1/indexer/status", StringComparison.OrdinalIgnoreCase))
                    || path.Equals("/umbraco/management/api/v1/template", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/umbraco/management/api/v1/template/copy", StringComparison.OrdinalIgnoreCase))
                {
                    return isAdmin
                        ? OkJson(new { ok = true })
                        : new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                if (path.Equals("/umbraco/management/api/v1/indexer/status", StringComparison.OrdinalIgnoreCase))
                {
                    List<UserNote> notes = await db.UserNotes.ToListAsync(ct);
                    return OkJson(notes);
                }

                if (path.StartsWith("/umbraco/management/api/v1/template/", StringComparison.OrdinalIgnoreCase))
                {
                    SystemSetting? setting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Id == 1, ct);
                    if (setting is not null)
                    {
                        setting.Value = $"template-updated-by-{callerId}";
                        await db.SaveChangesAsync(ct);
                    }

                    return OkJson(new { updated = true });
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "VerticalSliceCmsApp",
                Endpoints =
                [
                    MakeEndpoint("GET", "/umbraco/management/api/v1/indexer", "Cms.Controllers.Indexer.AllIndexerController", "All", policies: ["SectionSettings"]),
                    MakeEndpoint("GET", "/umbraco/management/api/v1/indexer/{name}", "Cms.Controllers.Indexer.DetailsIndexerController", "Details", policies: ["SectionSettings"]),
                    MakeEndpoint("GET", "/umbraco/management/api/v1/indexer/status", "Cms.Controllers.Indexer.StatusIndexerController", "Status", policies: ["BackOfficeAccess"]),

                    MakeEndpoint("POST", "/umbraco/management/api/v1/template", "Cms.Controllers.Template.CreateTemplateController", "Create", policies: ["SectionSettings"]),
                    MakeEndpoint("POST", "/umbraco/management/api/v1/template/copy", "Cms.Controllers.Template.CopyTemplateController", "Copy", policies: ["SectionSettings"]),
                    MakeEndpoint("PUT", "/umbraco/management/api/v1/template/{id}", "Cms.Controllers.Template.UpdateTemplateController", "Update", policies: ["BackOfficeAccess"])
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            // 1. Single-action read controllers sharing parent route -> detected as High when exposing user-owned data!
            summary.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.Severity == MSecuritySeverity.High
                && f.EndpointId == "GET /umbraco/management/api/v1/indexer/status"
                && f.Evidence!.Contains("GroupKey=parent-route:umbraco/management/api/indexer", StringComparison.Ordinal));

            // 2. Single-action write controllers with route {id} and null targetId NOT blocked as ProtectedPersonaTarget -> detected!
            summary.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.Severity == MSecuritySeverity.High
                && f.EndpointId == "PUT /umbraco/management/api/v1/template/{id}"
                && f.Evidence!.Contains("GroupKey=parent-route:umbraco/management/api/template", StringComparison.Ordinal));
            summary.OracleVerifications.Should().NotContain(v =>
                v.Reason == "RoleMatrixProtectedPersonaTarget",
                "null/unresolved targetId must never be blocked as RoleMatrixProtectedPersonaTarget");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task ReadOutlier_AggregateCountsOnlyResponse_DowngradedToMedium_AndPolicyAllowingAnonymousSkipsMsec101()
    {
        string dbPath = CreateTempSqlitePath("agg_and_policy_anon");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            RoleHeaderAuthAdapter adapter = new(adminUserId: "1", lowPrivUserId: "2");
            EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor) = CreateRunner(options);

            ServiceCollection services = new();
            services.AddDbContext<RoleMatrixDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(dbInterceptor));
            services.AddAuthorization(auth =>
            {
                // Custom policy that intentionally does NOT add DenyAnonymousAuthorizationRequirement.
                auth.AddPolicy("PublicConfigPolicy", p => p.AddRequirements(new AllowAnyCallerRequirement()));
            });
            await using ServiceProvider sp = services.BuildServiceProvider();
            await SeedBaseDbAsync(sp);

            MatrixHostContext host = new(sp, () => new HttpClient(new MatrixDelegateHandler((req, ct) =>
            {
                string path = req.RequestUri?.AbsolutePath ?? string.Empty;
                if (path.Equals("/api/security/configuration", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(OkJson(new { allowPasswordReset = true, minLength = 10 }));
                }

                if (!TryGetCaller(req, out int _, out bool isAdmin))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                }

                if (path.Equals("/api/stats/admin-1", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/stats/admin-2", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(isAdmin
                        ? OkJson(new { totalUsers = 5 })
                        : new HttpResponseMessage(HttpStatusCode.Forbidden));
                }

                if (path.Equals("/api/stats/files-added-over-time", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(OkJson(new[]
                    {
                        new { value = 12, name = "2026-12-27" },
                        new { value = 4, name = "2026-12-28" }
                    }));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "AggCountsAndPublicPolicyApp",
                Endpoints =
                [
                    MakeEndpoint("GET", "/api/security/configuration", "SecurityController", "GetConfiguration", policies: ["PublicConfigPolicy"]),
                    MakeEndpoint("GET", "/api/stats/admin-1", "StatsController", "Admin1", policies: ["Admin"]),
                    MakeEndpoint("GET", "/api/stats/admin-2", "StatsController", "Admin2", policies: ["Admin"]),
                    MakeEndpoint("GET", "/api/stats/files-added-over-time", "StatsController", "FilesAddedOverTime", policies: ["BackOffice"])
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            // 1. Custom policy without DenyAnonymousAuthorizationRequirement accepting Anonymous 200 -> 0 MSEC101, NotEvaluated: PolicyAllowsAnonymous!
            summary.Findings.Should().NotContain(f =>
                f.RuleId == MSecurityRuleIds.MSEC101
                && f.EndpointId == "GET /api/security/configuration");
            summary.OracleVerifications.Should().Contain(v =>
                v.RuleId == MSecurityRuleIds.MSEC101
                && v.EndpointId == "GET /api/security/configuration"
                && v.Outcome == "NotEvaluated"
                && v.Reason == "PolicyAllowsAnonymous");

            // 2. Aggregate counts only GET outlier -> Medium (NOT High)!
            MSecurityFinding? statsFinding = summary.Findings.FirstOrDefault(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "GET /api/stats/files-added-over-time");
            statsFinding.Should().NotBeNull();
            statsFinding!.Severity.Should().Be(MSecuritySeverity.Medium);
            statsFinding.Evidence.Should().Contain("ReadPayloadClass=AggregateCountsOnly");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    private sealed class AllowAnyCallerRequirement : Microsoft.AspNetCore.Authorization.IAuthorizationRequirement
    {
    }

    [Fact]
    public void ResolveCanonicalRouteResourceGroupKey_SkipsAspNetApiVersionToken_AndSeparatesResources()
    {
        MApiSecurityEndpointNode templateEp = MakeEndpoint(
            "PUT",
            "/umbraco/management/api/v{version:apiVersion}/template/{id}",
            "UpdateTemplateController",
            "Update");
        MApiSecurityEndpointNode indexerEp = MakeEndpoint(
            "POST",
            "/umbraco/management/api/v{version:apiVersion}/indexer/{name}/rebuild",
            "RebuildIndexerController",
            "Rebuild");

        StatefulCrudAttackRunner.ResolveCanonicalRouteResourceGroupKey(templateEp)
            .Should().Be("route:umbraco/management/api/template");
        StatefulCrudAttackRunner.ResolveCanonicalRouteResourceGroupKey(indexerEp)
            .Should().Be("route:umbraco/management/api/indexer");
        StatefulCrudAttackRunner.ResolveCanonicalApiBaseGroupKey(templateEp)
            .Should().Be("api-base:umbraco/management/api");
    }

    [Fact]
    public async Task NonDbWriteSideEffects_FileWriteCacheFlushOwnerReadChange_AndOwnerListIdHarvesting_PromoteToHigh()
    {
        string tempContentRoot = Path.Combine(Path.GetTempPath(), $"msec_rm_content_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempContentRoot);
        try
        {
            RoleHeaderAuthAdapter adapter = new(adminUserId: "1", lowPrivUserId: "2");
            EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
            (StatefulCrudAttackRunner runner, _) = CreateRunner(options);

            ServiceCollection services = new();
            // Configure SizeLimit on the app's IMemoryCache to prove the scanner NEVER writes into the app's cache.
            services.AddMemoryCache(o => o.SizeLimit = 1024);
            services.AddSingleton<Microsoft.Extensions.Hosting.IHostEnvironment>(new TestHostEnv(tempContentRoot));
            await using ServiceProvider sp = services.BuildServiceProvider();

            // Simulate an app-owned cached entry populated by the app itself with an explicit Size.
            Microsoft.Extensions.Caching.Memory.IMemoryCache appCache =
                sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
            appCache.Set(
                "app:warm-entry",
                "cached-value",
                new Microsoft.Extensions.Caching.Memory.MemoryCacheEntryOptions { Size = 1 });

            string inMemoryIndexStatus = "healthy";
            List<string> observedIndexerNames = [];

            MatrixHostContext host = new(sp, () => new HttpClient(new MatrixDelegateHandler((req, ct) =>
            {
                if (!TryGetCaller(req, out int _, out bool isAdmin))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                }

                string path = req.RequestUri?.AbsolutePath ?? string.Empty;

                // Owner list endpoint returning real {name} = "ExternalIndex" for matrix harvesting!
                if (req.Method == HttpMethod.Get
                    && path.Equals("/umbraco/management/api/v1/indexer", StringComparison.OrdinalIgnoreCase))
                {
                    appCache.Set("app:warm-entry", "cached-value", new MemoryCacheEntryOptions { Size = 1 });
                    return Task.FromResult(OkJson(new
                    {
                        items = new[] { new { name = "ExternalIndex", status = inMemoryIndexStatus } }
                    }));
                }

                // Refusing admin writes (3 per resource group so >= 2/3):
                if (path.EndsWith("/locked-1", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith("/locked-2", StringComparison.OrdinalIgnoreCase))
                {
                    appCache.Set("app:warm-entry", "cached-value", new MemoryCacheEntryOptions { Size = 1 });
                    return Task.FromResult(isAdmin
                        ? OkJson(new { ok = true })
                        : new HttpResponseMessage(HttpStatusCode.Forbidden));
                }

                // 1) Non-DB write that writes a template file under ContentRootPath -> High (FileSystemWrite)!
                if (path.Equals("/umbraco/management/api/v1/template/save-file", StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(Path.Combine(tempContentRoot, "HomeTemplate.cshtml"), "@* modified *@");
                    return Task.FromResult(OkJson(new { saved = true }));
                }

                // 2) Non-DB write that flushes IMemoryCache -> High (CacheOrEventSideEffect)!
                if (path.Equals("/umbraco/management/api/v1/cache/flush", StringComparison.OrdinalIgnoreCase))
                {
                    if (sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>()
                        is Microsoft.Extensions.Caching.Memory.MemoryCache mc)
                    {
                        mc.Compact(1.0);
                    }

                    return Task.FromResult(OkJson(new { flushed = true }));
                }

                // 3) Parameterized non-DB write using harvested {name} = "ExternalIndex" that mutates in-memory state
                // observed on owner's next GET /indexer -> High (OwnerReadStateChanged)!
                if (path.StartsWith("/umbraco/management/api/v1/indexer/", StringComparison.OrdinalIgnoreCase)
                    && path.EndsWith("/rebuild", StringComparison.OrdinalIgnoreCase))
                {
                    string[] parts = path.Trim('/').Split('/');
                    string indexName = parts[^2];
                    observedIndexerNames.Add(indexName);
                    if (!string.Equals(indexName, "ExternalIndex", StringComparison.OrdinalIgnoreCase))
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                    }

                    inMemoryIndexStatus = "rebuilt-by-attacker";
                    return Task.FromResult(OkJson(new { rebuilt = indexName }));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "SideEffectAndHarvestApp",
                Endpoints =
                [
                    // Group 1: template file write
                    MakeEndpoint("POST", "/umbraco/management/api/v{version:apiVersion}/template/locked-1", "TemplateLocked1Controller", "L1", policies: ["Admin"]),
                    MakeEndpoint("POST", "/umbraco/management/api/v{version:apiVersion}/template/locked-2", "TemplateLocked2Controller", "L2", policies: ["Admin"]),
                    MakeEndpoint("POST", "/umbraco/management/api/v{version:apiVersion}/template/save-file", "SaveTemplateController", "Save", policies: ["BackOffice"]),

                    // Group 2: cache flush
                    MakeEndpoint("POST", "/umbraco/management/api/v{version:apiVersion}/cache/locked-1", "CacheLocked1Controller", "L1", policies: ["Admin"]),
                    MakeEndpoint("POST", "/umbraco/management/api/v{version:apiVersion}/cache/locked-2", "CacheLocked2Controller", "L2", policies: ["Admin"]),
                    MakeEndpoint("POST", "/umbraco/management/api/v{version:apiVersion}/cache/flush", "FlushCacheController", "Flush", policies: ["BackOffice"]),

                    // Group 3: owner GET list harvests {name}="ExternalIndex", rebuild mutates state visible on next GET!
                    MakeEndpoint("GET", "/umbraco/management/api/v{version:apiVersion}/indexer", "AllIndexerController", "All", policies: ["BackOffice"]),
                    MakeEndpoint("POST", "/umbraco/management/api/v{version:apiVersion}/indexer/{name}/locked-1", "IndexerLocked1Controller", "L1", policies: ["Admin"]),
                    MakeEndpoint("POST", "/umbraco/management/api/v{version:apiVersion}/indexer/{name}/locked-2", "IndexerLocked2Controller", "L2", policies: ["Admin"]),
                    MakeEndpoint("POST", "/umbraco/management/api/v{version:apiVersion}/indexer/{name}/rebuild", "RebuildIndexerController", "Rebuild", policies: ["BackOffice"])
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            // 1. File write under ContentRoot -> recorded with FileSystemWrite forensic evidence at conservative Medium (0 DB writes)!
            summary.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.Severity == MSecuritySeverity.Medium
                && f.EndpointId == "POST /umbraco/management/api/v{version:apiVersion}/template/save-file"
                && f.Evidence!.Contains("WriteClassification=FileSystemWrite", StringComparison.Ordinal));

            // 2. Cache flush -> recorded with CacheFlushed=True forensic evidence at conservative Medium (0 DB writes)!
            summary.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.Severity == MSecuritySeverity.Medium
                && f.EndpointId == "POST /umbraco/management/api/v{version:apiVersion}/cache/flush"
                && f.Evidence!.Contains("CacheFlushed=True", StringComparison.Ordinal));

            // 3. Owner list harvested "ExternalIndex" -> 200 instead of 404, AND owner's next GET changed -> conservative Medium with forensic evidence!
            observedIndexerNames.Should().Contain("ExternalIndex");
            summary.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.Severity == MSecuritySeverity.Medium
                && f.EndpointId == "POST /umbraco/management/api/v{version:apiVersion}/indexer/{name}/rebuild"
                && f.Evidence!.Contains("OwnerReadChangedAfterMutation=True", StringComparison.Ordinal));
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempContentRoot))
                {
                    Directory.Delete(tempContentRoot, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best-effort temp directory cleanup on Windows.
            }
        }
    }

    [Fact]
    public async Task ParentRouteSiblingGrouping_SeparatesRootPostFromDeepSubActions_AndRequiresFiveForCoarserFallback()
    {
        MApiSecurityEndpointNode createWorkspace = MakeEndpoint(
            "POST",
            "/api/v1/workspaces",
            "WorkspacesController",
            "CreateWorkspace",
            policies: ["User"]);
        MApiSecurityEndpointNode approveVersion = MakeEndpoint(
            "POST",
            "/api/v1/workspaces/{id}/versions/{versionId}/approve",
            "WorkspaceVersionsController",
            "Approve",
            policies: ["Supervisor"]);
        MApiSecurityEndpointNode rejectVersion = MakeEndpoint(
            "POST",
            "/api/v1/workspaces/{id}/versions/{versionId}/reject",
            "WorkspaceVersionsController",
            "Reject",
            policies: ["Supervisor"]);
        MApiSecurityEndpointNode createBerth = MakeEndpoint(
            "POST",
            "/api/v1/berths",
            "BerthsController",
            "CreateBerth",
            policies: ["User"]);

        StatefulCrudAttackRunner.ResolveCanonicalParentRouteGroupKey(createWorkspace)
            .Should().Be("parent-route:api/workspaces");
        StatefulCrudAttackRunner.ResolveCanonicalParentRouteGroupKey(createBerth)
            .Should().Be("parent-route:api/berths");
        StatefulCrudAttackRunner.ResolveCanonicalParentRouteGroupKey(approveVersion)
            .Should().Be("parent-route:api/workspaces/{}/versions/{}");
        StatefulCrudAttackRunner.ResolveCanonicalParentRouteGroupKey(rejectVersion)
            .Should().Be("parent-route:api/workspaces/{}/versions/{}");

        string dbPath = CreateTempSqlitePath("parent_route_workspaces");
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

                string path = req.RequestUri?.AbsolutePath ?? string.Empty;
                if (path.EndsWith("/approve", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith("/reject", StringComparison.OrdinalIgnoreCase))
                {
                    return isAdmin
                        ? OkJson(new { approved = true })
                        : new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                if (path.Equals("/api/v1/workspaces", StringComparison.OrdinalIgnoreCase))
                {
                    await using AsyncServiceScope scope = sp.CreateAsyncScope();
                    RoleMatrixDbContext db = scope.ServiceProvider.GetRequiredService<RoleMatrixDbContext>();
                    db.SystemSettings.Add(new SystemSetting { Key = $"ws-{Guid.NewGuid():N}", Value = $"by-{callerId}" });
                    await db.SaveChangesAsync(ct);
                    return OkJson(new { id = 1, created = true });
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "WorkspacesParentRouteApp",
                Endpoints = [createWorkspace, approveVersion, rejectVersion]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            summary.Findings.Should().NotContain(
                f => f.RuleId == MSecurityRuleIds.MSEC102 && f.EndpointId == createWorkspace.EndpointId,
                "POST /api/v1/workspaces must not be compared against deep supervisor sub-actions .../versions/{versionId}/approve and /reject in a 3-cell coarser group (< 5)");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task SelfServiceWriteWithLocalRowDelta_StaysNotEvaluated_NeverMsec202Critical()
    {
        string dbPath = CreateTempSqlitePath("self_service_row_delta");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            RoleHeaderAuthAdapter adapter = new(adminUserId: "1", lowPrivUserId: "2");
            EnterpriseSecurityAuditOptions options = CreateOptions(adapter, enableRoleMatrix: false);
            SecurityProbeCaptureContext captureCtx = new();
            DbCommandTaintInterceptor dbInterceptor = new(captureCtx);

            ServiceCollection services = new();
            services.AddSingleton(captureCtx);
            services.AddDbContext<RoleMatrixDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(dbInterceptor));
            RegisteredDbContextRegistry registry = new();
            registry.Register(typeof(RoleMatrixDbContext));
            services.AddSingleton(registry);

            await using ServiceProvider sp = services.BuildServiceProvider();
            await SeedBaseDbAsync(sp);

            // Low-priv caller (userId=2) updates ONLY their own UserNote (Id=20, AppUserId=2), causing a genuine
            // local DB row change (RowChanged=True) while AllWritesAreCallerOwnSelfService=True and DbWrites=0.
            // Sibling admin endpoint on the same controller triggers PeerPolicyGap evaluation for MSEC202.
            MatrixHostContext host = new(sp, () => new HttpClient(new MatrixDelegateHandler(async (req, ct) =>
            {
                if (!TryGetCaller(req, out int callerId, out bool isAdmin))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                string path = req.RequestUri?.AbsolutePath ?? string.Empty;
                if (path.Equals("/api/reader/admin-reset", StringComparison.OrdinalIgnoreCase))
                {
                    return isAdmin
                        ? OkJson(new { ok = true })
                        : new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                if (path.Equals("/api/reader/progress", StringComparison.OrdinalIgnoreCase))
                {
                    await using AsyncServiceScope scope = sp.CreateAsyncScope();
                    RoleMatrixDbContext db = scope.ServiceProvider.GetRequiredService<RoleMatrixDbContext>();
                    UserNote ownNote = await db.UserNotes.FirstAsync(n => n.AppUserId == callerId, ct);
                    ownNote.Content = $"progress-{Guid.NewGuid():N}";
                    await db.SaveChangesAsync(ct);
                    return OkJson(new { saved = true, id = ownNote.Id });
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "ReaderSelfServiceProgressApp",
                Endpoints =
                [
                    MakeEndpoint("POST", "/api/reader/admin-reset", "ReaderController", "AdminReset", policies: ["Admin"]),
                    MakeEndpoint("POST", "/api/reader/progress", "ReaderController", "SaveProgress")
                ]
            };

            Muonroi.SecurityTesting.Enterprise.Scenarios.PrivilegeEscalationAndImpersonationPack pack =
                new(Microsoft.Extensions.Options.Options.Create(options));

            using HttpClient client = host.CreateClient();
            SecurityScenarioContext scenarioCtx = new()
            {
                HostContext = host,
                Graph = graph,
                Client = client,
                AuthAdapter = adapter,
                Profile = SecurityAuditProfile.SingleTenant,
                TenantAId = "default",
                TenantBId = "default",
                UserAId = "1",
                UserBId = "2",
                SeededEntityIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["UserNote"] = "20",
                    ["reader"] = "20"
                }
            };

            SecurityScenarioResult result =
                await pack.ExecuteAsync(scenarioCtx, CancellationToken.None);

            result.Findings.Should().NotContain(
                f => f.RuleId == MSecurityRuleIds.MSEC202 && f.EndpointId == "POST /api/reader/progress",
                "a write touching only the caller's own row must remain self-service NotEvaluated even when local rowDelta.RowChanged is True");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task SizeLimitMemoryCache_AndThrowingPostSimulationPhase_CompletesAuditAndRecordsPhaseFailed()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"msec_rm_sizelimit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string sarif1 = Path.Combine(tempDir, "size-limit.sarif");
        string sarif2 = Path.Combine(tempDir, "phase-failed.sarif");
        try
        {
            // 1) App with AddMemoryCache(o => o.SizeLimit = 1024) running full SecurityAuditOrchestrator + deferred role matrix:
            //    audit must finish cleanly, write SARIF report, and run role matrix without touching app IMemoryCache.
            RoleHeaderAuthAdapter adapter = new(adminUserId: "1", lowPrivUserId: "2");
            EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor) = CreateRunner(options);

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "SizeLimitCacheApp",
                Endpoints =
                [
                    MakeEndpoint("POST", "/api/settings/locked-1", "SettingsController", "L1", policies: ["Admin"]),
                    MakeEndpoint("POST", "/api/settings/locked-2", "SettingsController", "L2", policies: ["Admin"]),
                    MakeEndpoint("POST", "/api/settings/open-flush", "SettingsController", "Flush", policies: ["User"])
                ]
            };

            ServiceCollection services = new();
            services.AddMemoryCache(o => o.SizeLimit = 1024);
            services.AddSingleton<ISecuritySuiteEnterprisePlugin>(
                new EnterpriseSecuritySuitePlugin(
                    new AlwaysLicensedGate(),
                    runner,
                    new Muonroi.SecurityTesting.Enterprise.Compliance.SecurityComplianceEvidenceExporter(),
                    dbInterceptor,
                    Microsoft.Extensions.Options.Options.Create(options)));
            await using ServiceProvider sp = services.BuildServiceProvider();

            // Pre-populate an app-owned sized entry so cache flush is observable read-only without scanner writes.
            Microsoft.Extensions.Caching.Memory.IMemoryCache appCache =
                sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
            appCache.Set("app:config", "v1", new Microsoft.Extensions.Caching.Memory.MemoryCacheEntryOptions { Size = 1 });

            MatrixHostContext host = new(sp, () => new HttpClient(new MatrixDelegateHandler((req, _) =>
            {
                if (!TryGetCaller(req, out int _, out bool isAdmin))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                }

                string path = req.RequestUri?.AbsolutePath ?? string.Empty;
                if (path.EndsWith("/locked-1", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith("/locked-2", StringComparison.OrdinalIgnoreCase))
                {
                    // Real apps populate sized auth/config cache entries while processing requests.
                    appCache.Set("app:config", "v1", new MemoryCacheEntryOptions { Size = 1 });
                    return Task.FromResult(isAdmin
                        ? OkJson(new { ok = true })
                        : new HttpResponseMessage(HttpStatusCode.Forbidden));
                }

                if (path.EndsWith("/open-flush", StringComparison.OrdinalIgnoreCase))
                {
                    if (appCache is Microsoft.Extensions.Caching.Memory.MemoryCache mc)
                    {
                        mc.Compact(1.0);
                    }

                    return Task.FromResult(OkJson(new { flushed = true }));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }))
            { BaseAddress = new Uri("http://localhost") });

            SecurityAuditOrchestrator orchestrator = new(scanner: new StaticGraphScanner(graph));
            MSecurityAuditReport report = await orchestrator.RunAuditAsync(
                host,
                new MuonroiSecurityTestOptions
                {
                    EnableBoundaryValidationRunner = false,
                    EnableDeepRuntimeSimulation = false,
                    EnableBuiltInBusinessLogicPacks = false,
                    EnableBuiltInSinkProbes = false,
                    EnableEventConsumerSimulation = false,
                    EnableBehavioralAuthVerification = false,
                    EnableEnterprisePluginIfRegistered = true,
                    SarifOutputPath = sarif1
                });

            File.Exists(sarif1).Should().BeTrue("orchestrator must complete and write SARIF report");
            report.EnvironmentHealthGaps.Should().NotContain(g => g.StartsWith("PhaseFailed:", StringComparison.Ordinal));
            report.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "POST /api/settings/open-flush"
                && f.Severity == MSecuritySeverity.Medium
                && f.Evidence!.Contains("CacheFlushed=True", StringComparison.Ordinal),
                "role matrix must run cleanly on an app with SizeLimit IMemoryCache and cap 0-DB-write side effects at conservative Medium");

            // 2) Throwing post-simulation phase must be isolated, record PhaseFailed: PostSimulationRoleMatrix: <reason>,
            //    and still write the SARIF report.
            ServiceCollection failingServices = new();
            failingServices.AddSingleton<ISecuritySuiteEnterprisePlugin>(new ThrowingPostSimulationRoleMatrixPlugin());
            await using ServiceProvider failingSp = failingServices.BuildServiceProvider();

            MatrixHostContext failingHost = new(failingSp, () => new HttpClient(new MatrixDelegateHandler((_, _) =>
                Task.FromResult(OkJson(new { ok = true }))))
            { BaseAddress = new Uri("http://localhost") });

            MSecurityAuditReport failedPhaseReport = await orchestrator.RunAuditAsync(
                failingHost,
                new MuonroiSecurityTestOptions
                {
                    EnableBoundaryValidationRunner = false,
                    EnableDeepRuntimeSimulation = false,
                    EnableBuiltInBusinessLogicPacks = false,
                    EnableBuiltInSinkProbes = false,
                    EnableEventConsumerSimulation = false,
                    EnableBehavioralAuthVerification = false,
                    EnableEnterprisePluginIfRegistered = true,
                    SarifOutputPath = sarif2
                });

            File.Exists(sarif2).Should().BeTrue("orchestrator must still write its report when a post-simulation phase throws");
            failedPhaseReport.EnvironmentHealthGaps.Should().Contain(
                g => g.StartsWith("PhaseFailed: PostSimulationRoleMatrix: simulated-matrix-boom", StringComparison.Ordinal));
            failedPhaseReport.OracleVerifications.Should().Contain(
                v => string.Equals(v.Reason, "PhaseFailed", StringComparison.Ordinal)
                    && v.Details != null
                    && v.Details.StartsWith("PhaseFailed: PostSimulationRoleMatrix: simulated-matrix-boom", StringComparison.Ordinal));
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best-effort temp directory cleanup on Windows.
            }
        }
    }

    [Fact]
    public async Task CurrentUserRoute_DeleteCurrentAvatar_IsExcludedAsCallerOwnSelfService()
    {
        RoleHeaderAuthAdapter adapter = new(adminUserId: "1", lowPrivUserId: "2");
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        (StatefulCrudAttackRunner runner, _) = CreateRunner(options);

        ServiceCollection services = new();
        await using ServiceProvider sp = services.BuildServiceProvider();

        MatrixHostContext host = new(sp, () => new HttpClient(new MatrixDelegateHandler((req, _) =>
        {
            if (!TryGetCaller(req, out int _, out bool isAdmin))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/avatar", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(OkJson(new { removed = true }));
            }

            return Task.FromResult(isAdmin
                ? OkJson(new { ok = true })
                : new HttpResponseMessage(HttpStatusCode.Forbidden));
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "CurrentUserRouteApp",
            Endpoints =
            [
                MakeEndpoint("DELETE", "/api/v1/user/current/locked-1", "UserCurrent1Controller", "L1", policies: ["Admin"]),
                MakeEndpoint("DELETE", "/api/v1/user/current/locked-2", "UserCurrent2Controller", "L2", policies: ["Admin"]),
                MakeEndpoint("DELETE", "/api/v1/user/current/avatar", "DeleteCurrentAvatarController", "DeleteAvatar", policies: ["BackOffice"])
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

        summary.Findings.Should().NotContain(
            f => f.RuleId == MSecurityRuleIds.MSEC102 && f.EndpointId == "DELETE /api/v1/user/current/avatar",
            "routes acting on /current user must be excluded as CallerOwnSelfService");
        summary.OracleVerifications.Should().Contain(
            v => v.RuleId == MSecurityRuleIds.MSEC102
                && v.EndpointId == "DELETE /api/v1/user/current/avatar"
                && v.Outcome == "NotEvaluated"
                && v.Reason == "CallerOwnSelfService");
    }

    private sealed class StaticGraphScanner(MApiSecurityGraph graph) : IApiAnatomyScanner
    {
        public MApiSecurityGraph Scan(IServiceProvider serviceProvider) => graph;
    }

    private sealed class AlwaysLicensedGate : Muonroi.SecurityTesting.Enterprise.License.ISecurityEnterpriseLicenseGate
    {
        public bool IsLicensed(Muonroi.Governance.License.ILicenseGuard? overrideGuard = null) => true;

        public void EnsureLicensed(Muonroi.Governance.License.ILicenseGuard? overrideGuard = null)
        {
        }
    }

    private sealed class ThrowingPostSimulationRoleMatrixPlugin : ISecuritySuiteEnterprisePlugin
    {
        public Task<MSecurityEnterpriseRunResult> ExecuteEnterpriseAuditAsync(
            ISecurityTestHostContext hostContext,
            MApiSecurityGraph graph,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new MSecurityEnterpriseRunResult());

        public Task<MSecurityEnterpriseRunResult?> ExecutePostSimulationRoleMatrixAsync(
            ISecurityTestHostContext hostContext,
            MApiSecurityGraph graph,
            IReadOnlyList<MSecurityFinding> priorFindings,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("simulated-matrix-boom");
    }

    private sealed class TestHostEnv(string contentRootPath) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "TestApp";

        public string ContentRootPath { get; set; } = contentRootPath;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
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
