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
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Aspect 2 — Step 5 tests for:
/// 1. Single-boolean <c>MSEC103</c> responses (e.g. <c>GET /api/Scrobbling/library-allows-scrobbling</c> returning <c>true</c>)
///    capped at <see cref="MSecuritySeverity.Medium"/>, while user counts and dates (e.g. <c>Stats/day-breakdown</c>,
///    <c>Reader/first-progress-date</c>) remain <see cref="MSecuritySeverity.High"/>;
/// 2. <c>GET</c> peer-action policy gaps (<c>MSEC202</c>, Aspect 2 Gate item 2 guard removal): bare-<c>[Authorize]</c>
///    <c>GET</c> actions on controllers with protected siblings emit <see cref="MSecuritySeverity.Medium"/> (never higher
///    without runtime proof), while <c>[AllowAnonymous]</c> actions, runtime-403 actions, mixed CRUD controllers with
///    multiple unprotected reads and 0 protected reads, and controllers with no protected siblings stay silent.
/// </summary>
public sealed class Aspect2Step5BoolCapAndGetPolicyGapTests
{
    [Fact]
    public async Task SingleBooleanMsec103Read_IsCappedAtMedium_WhileUserCountsAndDatesStayHigh()
    {
        using Microsoft.Data.Sqlite.SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        Step5AuthAdapter adapter = new(victimUserId: "1", attackerUserId: "2");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            AuditProfile = SecurityAuditProfile.SingleTenant,
            TenantAId = "default",
            TenantBId = "default",
            UserAId = "1",
            UserBId = "2",
            ExportComplianceEvidencePack = false
        };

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

        ServiceCollection services = new();
        services.AddSingleton(captureCtx);
        services.AddDbContext<Step5BoolCapDbContext>(opt => opt.UseSqlite(conn).AddInterceptors(dbInterceptor));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope initScope = sp.CreateScope())
        {
            Step5BoolCapDbContext db = initScope.ServiceProvider.GetRequiredService<Step5BoolCapDbContext>();
            await db.Database.EnsureCreatedAsync();

            Step5User victim = new() { Id = 1, UserName = "victim-u1", Email = "victim@local" };
            Step5User attacker = new() { Id = 2, UserName = "attacker-u2", Email = "attacker@local" };
            Step5Library privLib = new() { Id = 1, Name = "VictimPrivateLib", AllowScrobbling = true, AppUsers = [victim] };
            Step5Series privSeries = new() { Id = 1, Name = "SecretSeries", LibraryId = 1 };
            db.AppUsers.AddRange(victim, attacker);
            db.Libraries.Add(privLib);
            db.Series.Add(privSeries);
            db.ReadingSessions.AddRange(
                new Step5ReadingSession
                {
                    Id = 1,
                    AppUserId = 1,
                    PagesRead = 14,
                    CreatedUtc = new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc)
                },
                new Step5ReadingSession
                {
                    Id = 2,
                    AppUserId = 2,
                    PagesRead = 5,
                    CreatedUtc = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc)
                });
            await db.SaveChangesAsync();
        }

        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler = async (req, ct) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            Dictionary<string, string> query = ParseQuery(req.RequestUri?.Query);
            if (!TryGetCallerId(req, out int callerId))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            using IServiceScope reqScope = sp.CreateScope();
            Step5BoolCapDbContext db = reqScope.ServiceProvider.GetRequiredService<Step5BoolCapDbContext>();

            // 1. Single-boolean library setting (missing library check, returns bare `true`) -> Medium!
            if (req.Method == HttpMethod.Get && path.Equals("/api/Scrobbling/library-allows-scrobbling", StringComparison.OrdinalIgnoreCase))
            {
                int seriesId = query.TryGetValue("seriesId", out string? rawSid) && int.TryParse(rawSid, out int sid) ? sid : 0;
                bool? allows = await db.Series
                    .Where(s => s.Id == seriesId)
                    .Select(s => (bool?)s.Library!.AllowScrobbling)
                    .FirstOrDefaultAsync(ct);
                return allows is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : OkJson(allows.Value);
            }

            // 2. User counts (Stats/day-breakdown) -> MUST stay High!
            if (req.Method == HttpMethod.Get && path.Equals("/api/Stats/day-breakdown", StringComparison.OrdinalIgnoreCase))
            {
                int userId = query.TryGetValue("userId", out string? rawUid) && int.TryParse(rawUid, out int uid) ? uid : 0;
                List<Step5ReadingSession> sessions = await db.ReadingSessions
                    .Where(r => r.AppUserId == userId)
                    .ToListAsync(ct);
                return OkJson(sessions.Select(r => new { value = 3, count = r.PagesRead }).ToList());
            }

            // 3. User date (Reader/first-progress-date) -> MUST stay High!
            if (req.Method == HttpMethod.Get && path.Equals("/api/Reader/first-progress-date", StringComparison.OrdinalIgnoreCase))
            {
                int userId = query.TryGetValue("userId", out string? rawUid) && int.TryParse(rawUid, out int uid) ? uid : 0;
                DateTime? first = await db.ReadingSessions
                    .Where(r => r.AppUserId == userId)
                    .Select(r => (DateTime?)r.CreatedUtc)
                    .FirstOrDefaultAsync(ct);
                return first is null
                    ? new HttpResponseMessage(HttpStatusCode.NoContent)
                    : OkJson(first.Value);
            }

            // 4. Caller-own progress check using libraryId only for metadata type (GET /api/Users/has-reading-progress) -> 0 findings (Pass)!
            if (req.Method == HttpMethod.Get && path.Equals("/api/Users/has-reading-progress", StringComparison.OrdinalIgnoreCase))
            {
                int libraryId = query.TryGetValue("libraryId", out string? rawLid) && int.TryParse(rawLid, out int lid) ? lid : 0;
                Step5Library? lib = await db.Libraries.FirstOrDefaultAsync(l => l.Id == libraryId, ct);
                if (lib is null)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                }

                bool callerHasProgress = await db.ReadingSessions
                    .AnyAsync(r => r.AppUserId == callerId && r.PagesRead > 0, ct);
                return OkJson(callerHasProgress);
            }

            // 5. Enum/lookup option list (GET /api/Metadata/age-ratings) -> Medium (NOT High)!
            if (req.Method == HttpMethod.Get && path.Equals("/api/Metadata/age-ratings", StringComparison.OrdinalIgnoreCase))
            {
                int libraryId = query.TryGetValue("libraryIds", out string? rawLid) && int.TryParse(rawLid, out int lid) ? lid : 0;
                bool exists = await db.Libraries.AnyAsync(l => l.Id == libraryId, ct);
                if (!exists)
                {
                    return OkJson(Array.Empty<object>());
                }

                return OkJson(new[] { new { value = 0, title = "Unknown" } });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Step5BoolCapApp",
            Endpoints =
            [
                MakeQueryEndpoint("GET", "/api/Scrobbling/library-allows-scrobbling", "ScrobblingController", "LibraryAllowsScrobbling", "seriesId"),
                MakeQueryEndpoint("GET", "/api/Stats/day-breakdown", "StatsController", "GetDayBreakdown", "userId"),
                MakeQueryEndpoint("GET", "/api/Reader/first-progress-date", "ReaderController", "GetFirstProgressDate", "userId"),
                MakeQueryEndpoint("GET", "/api/Users/has-reading-progress", "UsersController", "HasReadingProgress", "libraryId"),
                MakeQueryEndpoint("GET", "/api/Metadata/age-ratings", "MetadataController", "GetAllAgeRatings", "libraryIds")
            ]
        };

        Step5HostContext host = new(
            sp,
            () => new HttpClient(new Step5DelegateHandler(handler)) { BaseAddress = new Uri("http://localhost") });

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

        // Single boolean response -> Medium (NOT High, NOT Critical)!
        MSecurityFinding boolFinding = summary.Findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "GET /api/Scrobbling/library-allows-scrobbling");
        boolFinding.Severity.Should().Be(
            MSecuritySeverity.Medium,
            "a single-boolean setting response discloses no victim row value or PII and must be capped at Medium");
        boolFinding.Evidence.Should().Contain("SingleBooleanResponseCap=Medium");

        // Enum/lookup option list -> Medium (NOT High)!
        MSecurityFinding enumListFinding = summary.Findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "GET /api/Metadata/age-ratings");
        enumListFinding.Severity.Should().Be(
            MSecuritySeverity.Medium,
            "library enum/lookup metadata lists disclose no user data and must be capped at Medium");
        enumListFinding.Evidence.Should().Contain("EnumLookupListResponseCap=Medium");

        // Caller-own progress lookup using libraryId only for library.Type -> 0 findings (Pass: CallerOwnDataOnly)!
        summary.Findings.Should().NotContain(
            f => f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "GET /api/Users/has-reading-progress",
            "GET returning caller's own AppUserProgresses filtered by callerId must not emit MSEC103");
        summary.OracleVerifications.Should().Contain(
            v => v.RuleId == MSecurityRuleIds.MSEC103
                 && v.EndpointId == "GET /api/Users/has-reading-progress"
                 && v.Outcome == "Pass"
                 && v.Reason == "CallerOwnDataOnly",
            "caller-filtered progress check must record Pass (CallerOwnDataOnly)");

        // User count breakdown -> High!
        MSecurityFinding countFinding = summary.Findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "GET /api/Stats/day-breakdown");
        countFinding.Severity.Should().Be(
            MSecuritySeverity.High,
            "responses with user counts must stay High");

        // User first-progress-date -> High!
        MSecurityFinding dateFinding = summary.Findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "GET /api/Reader/first-progress-date");
        dateFinding.Severity.Should().Be(
            MSecuritySeverity.High,
            "responses with user dates must stay High");
    }

    [Fact]
    public async Task GetPeerActionPolicyGap_DetectsMissingPermissionOnReads_AndStaysSilentOnAllowAnonymousMixedCrudRuntime403AndUnprotectedControllers()
    {
        // 1. Static controller policy gap classification check across all 5 controller patterns.
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Step5GuardRemovalApp",
            Endpoints =
            [
                // Controller A (ConversationsController — Chatbot outlier shape): all other non-anon actions have
                // [Permission], target GET had [Permission] removed -> GAP!
                MakeAuthEndpoint("GET", "/api/v1/conversations", "ConversationsController", "List", hasAuthorize: true, permissions: ["Conversations.Read"]),
                MakeAuthEndpoint("POST", "/api/v1/conversations", "ConversationsController", "Create", hasAuthorize: true, permissions: ["Conversations.Create"]),
                MakeAuthEndpoint("GET", "/api/v1/conversations/{id}", "ConversationsController", "GetById", hasAuthorize: true),
                MakeAuthEndpoint("GET", "/api/v1/conversations/public-status", "ConversationsController", "GetPublicStatus", hasAuthorize: false, allowAnonymous: true),

                // Controller A2 (Runtime403Controller — outlier GET that enforces 403 at runtime): static candidate,
                // suppressed at runtime -> 0 findings!
                MakeAuthEndpoint("GET", "/api/v1/audit-entries", "Runtime403Controller", "List", hasAuthorize: true, permissions: ["Audit.Read"]),
                MakeAuthEndpoint("POST", "/api/v1/audit-entries/export", "Runtime403Controller", "Export", hasAuthorize: true, permissions: ["Audit.Export"]),
                MakeAuthEndpoint("GET", "/api/v1/conversations/runtime-403", "Runtime403Controller", "GetRuntimeForbidden", hasAuthorize: true),

                // Controller B (AgentsController): 1 GET had [Permission] removed, POST/DELETE siblings have [Permission] -> GAP (sole unprotected action)!
                MakeAuthEndpoint("GET", "/api/v1/agents", "AgentsController", "List", hasAuthorize: true),
                MakeAuthEndpoint("POST", "/api/v1/agents", "AgentsController", "Create", hasAuthorize: true, permissions: ["Agents.Create"]),
                MakeAuthEndpoint("DELETE", "/api/v1/agents/{id}", "AgentsController", "Delete", hasAuthorize: true, permissions: ["Agents.Delete"]),

                // Controller C (UnprotectedController): 0 protected siblings -> SILENT!
                MakeAuthEndpoint("GET", "/api/v1/catalog/items", "UnprotectedController", "List", hasAuthorize: true),
                MakeAuthEndpoint("GET", "/api/v1/catalog/items/{id}", "UnprotectedController", "GetById", hasAuthorize: true),

                // Controller D (MixedCrudController — Kavita ThemeController/SeriesController shape):
                // multiple unprotected user-facing GETs, 0 protected GETs, only admin POST protected -> SILENT on GETs!
                MakeAuthEndpoint("GET", "/api/v1/themes", "MixedCrudController", "List", hasAuthorize: true),
                MakeAuthEndpoint("GET", "/api/v1/themes/browse", "MixedCrudController", "Browse", hasAuthorize: true),
                MakeAuthEndpoint("POST", "/api/v1/themes/update-default", "MixedCrudController", "UpdateDefault", hasAuthorize: true, policies: ["AdminPolicy"]),

                // Controller E (KavitaUsersLikeController — Kavita Account/Settings/Users/Opds shape):
                // bare class-level [Authorize], a few admin GET/DELETE actions, many normal user GET reads -> SILENT on all user GETs!
                MakeAuthEndpoint("GET", "/api/v1/kavita-users/admin-list", "KavitaUsersLikeController", "AdminList", hasAuthorize: true, policies: ["AdminPolicy"]),
                MakeAuthEndpoint("GET", "/api/v1/kavita-users/admin-tokens", "KavitaUsersLikeController", "AdminTokens", hasAuthorize: true, policies: ["AdminPolicy"]),
                MakeAuthEndpoint("DELETE", "/api/v1/kavita-users/{id}", "KavitaUsersLikeController", "DeleteUser", hasAuthorize: true, policies: ["AdminPolicy"]),
                MakeAuthEndpoint("GET", "/api/v1/kavita-users/base-url", "KavitaUsersLikeController", "GetBaseUrl", hasAuthorize: true),
                MakeAuthEndpoint("GET", "/api/v1/kavita-users/has-license", "KavitaUsersLikeController", "HasLicense", hasAuthorize: true),
                MakeAuthEndpoint("GET", "/api/v1/kavita-users/opds-info", "KavitaUsersLikeController", "GetOpdsInfo", hasAuthorize: true),
                MakeAuthEndpoint("GET", "/api/v1/kavita-users/account-summary", "KavitaUsersLikeController", "GetAccountSummary", hasAuthorize: true),
                MakeAuthEndpoint("GET", "/api/v1/kavita-users/preferences", "KavitaUsersLikeController", "GetPreferences", hasAuthorize: true),
                MakeAuthEndpoint("GET", "/api/v1/kavita-users/reading-state", "KavitaUsersLikeController", "GetReadingState", hasAuthorize: true),

                // Controller F (ReviewLikeController — Kavita ReviewController shape):
                // NO privilege policy at all; siblings only carry a denylist filter [DisallowRole(ReadOnlyRole)] -> SILENT on GET!
                MakeAuthEndpoint("GET", "/api/v1/review/all", typeof(Step5ReviewLikeController).AssemblyQualifiedName!, nameof(Step5ReviewLikeController.GetAll), hasAuthorize: true),
                MakeAuthEndpoint("POST", "/api/v1/review/create", typeof(Step5ReviewLikeController).AssemblyQualifiedName!, nameof(Step5ReviewLikeController.Create), hasAuthorize: true, recognizedCustomAuthGateName: "DisallowRoleAttribute"),
                MakeAuthEndpoint("DELETE", "/api/v1/review/{id}", typeof(Step5ReviewLikeController).AssemblyQualifiedName!, nameof(Step5ReviewLikeController.Delete), hasAuthorize: true, recognizedCustomAuthGateName: "DisallowRoleAttribute"),

                // Controller G (AnnotationLikeController — Kavita patched AnnotationController shape):
                // siblings carry object-access filters [ChapterAccess]/[SeriesAccess], NOT privilege gates -> SILENT on GET Annotation/{id}!
                MakeAuthEndpoint("GET", "/api/v1/annotation/{id}", typeof(Step5AnnotationLikeController).AssemblyQualifiedName!, nameof(Step5AnnotationLikeController.GetById), hasAuthorize: true),
                MakeAuthEndpoint("GET", "/api/v1/annotation/all", typeof(Step5AnnotationLikeController).AssemblyQualifiedName!, nameof(Step5AnnotationLikeController.GetAllForChapter), hasAuthorize: true, recognizedCustomAuthGateName: "ChapterAccessAttribute"),
                MakeAuthEndpoint("GET", "/api/v1/annotation/all-for-series", typeof(Step5AnnotationLikeController).AssemblyQualifiedName!, nameof(Step5AnnotationLikeController.GetAllForSeries), hasAuthorize: true, recognizedCustomAuthGateName: "SeriesAccessAttribute"),
                MakeAuthEndpoint("POST", "/api/v1/annotation/create", typeof(Step5AnnotationLikeController).AssemblyQualifiedName!, nameof(Step5AnnotationLikeController.Create), hasAuthorize: true, recognizedCustomAuthGateName: "ChapterAccessAttribute")
            ]
        };

        Dictionary<string, PrivilegeEscalationAndImpersonationPack.PeerActionPolicyGapInfo> gaps =
            PrivilegeEscalationAndImpersonationPack.AnalyzeControllerPolicyGaps(graph);

        gaps.Should().ContainKey("GET /api/v1/conversations/{id}");
        gaps["GET /api/v1/conversations/{id}"].IsReadOnlyAction.Should().BeTrue();
        gaps.Should().ContainKey("GET /api/v1/conversations/runtime-403");
        gaps.Should().ContainKey("GET /api/v1/agents");
        gaps["GET /api/v1/agents"].IsReadOnlyAction.Should().BeTrue();

        gaps.Should().NotContainKey("GET /api/v1/conversations/public-status", "[AllowAnonymous] actions must stay silent");
        gaps.Should().NotContainKey("GET /api/v1/catalog/items", "controllers with no protected sibling must stay silent");
        gaps.Should().NotContainKey("GET /api/v1/catalog/items/{id}", "controllers with no protected sibling must stay silent");
        gaps.Should().NotContainKey("GET /api/v1/themes", "mixed CRUD controllers with multiple unprotected reads and 0 protected reads must stay silent");
        gaps.Should().NotContainKey("GET /api/v1/themes/browse", "mixed CRUD controllers with multiple unprotected reads and 0 protected reads must stay silent");
        gaps.Should().NotContainKey("GET /api/v1/kavita-users/base-url", "Kavita-like controllers with a few admin actions and many normal user reads must stay silent");
        gaps.Should().NotContainKey("GET /api/v1/kavita-users/has-license", "Kavita-like controllers with a few admin actions and many normal user reads must stay silent");
        gaps.Should().NotContainKey("GET /api/v1/kavita-users/opds-info", "Kavita-like controllers with a few admin actions and many normal user reads must stay silent");
        gaps.Should().NotContainKey("GET /api/v1/kavita-users/account-summary", "Kavita-like controllers with a few admin actions and many normal user reads must stay silent");
        gaps.Should().NotContainKey("GET /api/v1/kavita-users/preferences", "Kavita-like controllers with a few admin actions and many normal user reads must stay silent");
        gaps.Should().NotContainKey("GET /api/v1/kavita-users/reading-state", "Kavita-like controllers with a few admin actions and many normal user reads must stay silent");
        gaps.Should().NotContainKey("GET /api/v1/review/all", "denylist filters like [DisallowRole] are not privilege gates and must stay silent on GET");
        gaps.Should().NotContainKey("GET /api/v1/annotation/{id}", "object-access filters like [ChapterAccess]/[SeriesAccess] are not privilege gates and must stay silent on GET");

        // 2. Runtime execution of PrivilegeEscalationAndImpersonationPack:
        //    - GET /api/v1/conversations/{id} returns 200 -> MSEC202 Medium (NEVER High/Critical!)
        //    - GET /api/v1/agents returns 200 -> MSEC202 Medium (NEVER High/Critical!)
        //    - GET /api/v1/conversations/runtime-403 returns 403 -> 0 findings (Pass!)
        Step5AuthAdapter adapter = new(victimUserId: "1", attackerUserId: "2");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            AuditProfile = SecurityAuditProfile.SingleTenant,
            TenantAId = "default",
            TenantBId = "default",
            UserAId = "1",
            UserBId = "2",
            ExportComplianceEvidencePack = false
        };

        ServiceCollection services = new();
        services.AddSingleton(new SecurityProbeCaptureContext());
        await using ServiceProvider sp = services.BuildServiceProvider();

        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler = (req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Equals("/api/v1/conversations/runtime-403", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }

            return Task.FromResult(OkJson(new { items = new[] { new { id = 1, name = "item-1" } } }));
        };

        Step5HostContext host = new(
            sp,
            () => new HttpClient(new Step5DelegateHandler(handler)) { BaseAddress = new Uri("http://localhost") });

        using HttpClient scenarioClient = host.CreateClient();
        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(options));
        SecurityScenarioContext ctx = new()
        {
            Client = scenarioClient,
            HostContext = host,
            Graph = graph,
            AuthAdapter = adapter,
            TenantAId = "default",
            TenantBId = "default",
            UserAId = "1",
            UserBId = "2"
        };

        SecurityScenarioResult result = await pack.ExecuteAsync(ctx, CancellationToken.None);

        result.Findings.Should().ContainSingle(
            f => f.RuleId == MSecurityRuleIds.MSEC202
                 && f.EndpointId == "GET /api/v1/conversations/{id}"
                 && f.Severity == MSecuritySeverity.Medium,
            "GET action missing sibling [Permission] must emit MSEC202 Medium");

        result.Findings.Should().ContainSingle(
            f => f.RuleId == MSecurityRuleIds.MSEC202
                 && f.EndpointId == "GET /api/v1/agents"
                 && f.Severity == MSecuritySeverity.Medium,
            "sole unprotected GET on permission-protected controller must emit MSEC202 Medium");

        result.Findings.Should().NotContain(
            f => f.EndpointId == "GET /api/v1/conversations/runtime-403",
            "GET action enforcing HTTP 403 at runtime must not emit a policy-gap finding");

        result.Findings.Should().NotContain(
            f => f.Severity >= MSecuritySeverity.High,
            "GET peer-action policy gaps without explicit runtime RBAC/foreign-account proof must never exceed Medium");
    }

    private static MApiSecurityEndpointNode MakeQueryEndpoint(
        string method,
        string route,
        string controller,
        string action,
        string queryParam) => new()
    {
        EndpointId = $"{method} {route}",
        Transport = new MApiTransportMetadata
        {
            HttpMethod = method,
            RouteTemplate = route,
            ControllerTypeName = controller,
            ActionMethodName = action,
            Parameters = [new MApiParameterDescriptor { Name = queryParam, Source = "Query", TypeName = typeof(int).FullName! }]
        },
        EndpointAuth = new MEndpointAuthMetadata
        {
            HasAuthorizeAttribute = true,
            RequiresTenantIsolation = false,
            IsOwnerScoped = false
        }
    };

    private static MApiSecurityEndpointNode MakeAuthEndpoint(
        string method,
        string route,
        string controller,
        string action,
        bool hasAuthorize,
        bool allowAnonymous = false,
        string[]? permissions = null,
        string[]? policies = null,
        string? recognizedCustomAuthGateName = null) => new()
    {
        EndpointId = $"{method} {route}",
        Transport = new MApiTransportMetadata
        {
            HttpMethod = method,
            RouteTemplate = route,
            ControllerTypeName = controller,
            ActionMethodName = action,
            Parameters = route.Contains("{id}", StringComparison.OrdinalIgnoreCase)
                ? [new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = typeof(int).FullName! }]
                : []
        },
        EndpointAuth = new MEndpointAuthMetadata
        {
            HasAuthorizeAttribute = hasAuthorize,
            HasAllowAnonymous = allowAnonymous,
            Permissions = permissions?.Select(static p => new MPermissionRequirementDescriptor { PermissionName = p }).ToList() ?? [],
            Policies = policies?.ToList() ?? [],
            HasRecognizedCustomAuthGate = !string.IsNullOrWhiteSpace(recognizedCustomAuthGateName),
            RecognizedCustomAuthGateName = recognizedCustomAuthGateName
        }
    };

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class DisallowRoleAttribute : Attribute, Microsoft.AspNetCore.Mvc.Filters.IAuthorizationFilter
    {
        public void OnAuthorization(Microsoft.AspNetCore.Mvc.Filters.AuthorizationFilterContext context)
        {
        }
    }

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class ChapterAccessAttribute : Attribute, Microsoft.AspNetCore.Mvc.Filters.IAsyncAuthorizationFilter
    {
        public Task OnAuthorizationAsync(Microsoft.AspNetCore.Mvc.Filters.AuthorizationFilterContext context) => Task.CompletedTask;
    }

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class SeriesAccessAttribute : Attribute, Microsoft.AspNetCore.Mvc.Filters.IAsyncAuthorizationFilter
    {
        public Task OnAuthorizationAsync(Microsoft.AspNetCore.Mvc.Filters.AuthorizationFilterContext context) => Task.CompletedTask;
    }

    [Microsoft.AspNetCore.Authorization.Authorize]
    private sealed class Step5ReviewLikeController
    {
        public void GetAll()
        {
        }

        [DisallowRole]
        public void Create()
        {
        }

        [DisallowRole]
        public void Delete()
        {
        }
    }

    [Microsoft.AspNetCore.Authorization.Authorize]
    private sealed class Step5AnnotationLikeController
    {
        public void GetById()
        {
        }

        [ChapterAccess]
        public void GetAllForChapter()
        {
        }

        [SeriesAccess]
        public void GetAllForSeries()
        {
        }

        [ChapterAccess]
        public void Create()
        {
        }
    }

    private static bool TryGetCallerId(HttpRequestMessage req, out int callerId)
    {
        callerId = 0;
        return req.Headers.TryGetValues("X-User-Id", out IEnumerable<string>? vals)
            && int.TryParse(vals.FirstOrDefault(), out callerId);
    }

    private static Dictionary<string, string> ParseQuery(string? query)
    {
        Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return map;
        }

        foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0)
            {
                map[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
            }
        }

        return map;
    }

    private static HttpResponseMessage OkJson(object payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
    };

    private sealed class Step5AuthAdapter(string victimUserId, string attackerUserId) : ISecurityAuthAdapter
    {
        public string SchemeName => "Step5HeaderTest";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.IntraTenantNonOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole
                or SecurityPersonaDescriptor.Anonymous;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(SecurityPersonaAuthRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.AuthorizedOwner)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    SubjectUserId = victimUserId,
                    Headers = new Dictionary<string, string> { ["X-User-Id"] = victimUserId }
                });
            }

            if (request.Persona is SecurityPersonaDescriptor.IntraTenantNonOwner or SecurityPersonaDescriptor.InsufficientPermissionOrRole)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    SubjectUserId = attackerUserId,
                    Headers = new Dictionary<string, string> { ["X-User-Id"] = attackerUserId }
                });
            }

            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(new SecurityAuthEnvelope { Persona = request.Persona, IsSupported = true });
            }

            return Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "Single-tenant test"));
        }
    }

    private sealed class Step5HostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        public HttpClient CreateClient() => clientFactory();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Step5DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class Step5User
    {
        public int Id { get; set; }

        public string UserName { get; set; } = string.Empty;

        public string Email { get; set; } = string.Empty;

        public ICollection<Step5Library> Libraries { get; set; } = [];
    }

    private sealed class Step5Library
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public bool AllowScrobbling { get; set; }

        public ICollection<Step5User> AppUsers { get; set; } = [];
    }

    private sealed class Step5Series
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public int LibraryId { get; set; }

        public Step5Library? Library { get; set; }
    }

    private sealed class Step5ReadingSession
    {
        public int Id { get; set; }

        public int AppUserId { get; set; }

        public int PagesRead { get; set; }

        public DateTime CreatedUtc { get; set; }

        public Step5User? AppUser { get; set; }
    }

    private sealed class Step5BoolCapDbContext(DbContextOptions<Step5BoolCapDbContext> options) : DbContext(options)
    {
        public DbSet<Step5User> AppUsers => Set<Step5User>();

        public DbSet<Step5Library> Libraries => Set<Step5Library>();

        public DbSet<Step5Series> Series => Set<Step5Series>();

        public DbSet<Step5ReadingSession> ReadingSessions => Set<Step5ReadingSession>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Step5User>().ToTable("AspNetUsers");
            modelBuilder.Entity<Step5Library>().ToTable("Library")
                .HasMany(l => l.AppUsers)
                .WithMany(u => u.Libraries)
                .UsingEntity(j => j.ToTable("AppUserLibrary"));
            modelBuilder.Entity<Step5Series>().ToTable("Series")
                .HasOne(s => s.Library).WithMany().HasForeignKey(s => s.LibraryId);
            modelBuilder.Entity<Step5ReadingSession>().ToTable("AppUserReadingSession")
                .HasOne(r => r.AppUser).WithMany().HasForeignKey(r => r.AppUserId);
        }
    }
}
