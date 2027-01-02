using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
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
/// Aspect 2 — Step 6 tests covering:
/// 1. Regression test for <c>GET</c> policy-gap probes actually sending <see cref="HttpMethod.Get"/> (fails if sent as POST),
///    404-as-refusal (<c>Http404NotFoundRefusal</c>), scalar config suppression on mixed controllers, and caller-own SQL suppression;
/// 2. Model-driven role personas synthesized from <see cref="AuthorizationOptions"/> + custom-scheme <see cref="JwtBearerOptions"/>
///    when no harness persona lacks the sibling policy role (e.g. <c>RequireDownloadRole</c>), plus full DB cleanup afterward;
/// 3. SQL-driven on-demand stats seeding + proactive <c>[FromQuery]</c> membership-filter population for empty <c>userId</c> reads
///    (including implicit EF Core many-to-many join tables and composite-PK join tables with SQL enum predicates);
/// 4. <c>OwnerBaselineFileMissing</c> oracle classification on file-backed HTTP 500 baselines.
/// </summary>
public sealed class Aspect2Step6RolePersonaStatsSeedAnd404Tests
{
    private const string SigningSecret = "step6-super-secret-symmetric-signing-key-at-least-64-bytes-long-0123456789!";

    [Fact]
    public async Task GetPolicyGap_SendsActualHttpGetMethod_Treats404AsRefusal_AndSuppressesScalarAndCallerOwnReads()
    {
        using Microsoft.Data.Sqlite.SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);

        ServiceCollection services = new();
        services.AddSingleton(captureCtx);
        services.AddDbContext<Step6RoleDbContext>(opt => opt.UseSqlite(conn).AddInterceptors(dbInterceptor));
        services.AddAuthorizationBuilder()
            .AddPolicy("RequireAdminRole", p => p.RequireRole("Admin"));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope initScope = sp.CreateScope())
        {
            Step6RoleDbContext db = initScope.ServiceProvider.GetRequiredService<Step6RoleDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.AppUsers.AddRange(
                new Step6User { Id = 1, UserName = "admin-u1", Email = "admin@local" },
                new Step6User { Id = 2, UserName = "lowpriv-u2", Email = "lowpriv@local" });
            db.ReadingSessions.Add(new Step6ReadingSession { Id = 1, AppUserId = 1, PagesRead = 42 });
            await db.SaveChangesAsync();
        }

        string lowPrivJwt = MintSignedJwt("2", "lowpriv-u2", ["Login"]);
        Step6FixedJwtAuthAdapter adapter = new(
            ownerJwt: MintSignedJwt("1", "admin-u1", ["Admin", "Login"]),
            attackerJwt: MintSignedJwt("2", "lowpriv-u2", ["Login"]),
            lowPrivJwt: lowPrivJwt,
            ownerUserId: "1",
            attackerUserId: "2",
            lowPrivUserId: "2");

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

        // Track exact HTTP methods received by each GET route to prove GET is never sent as POST.
        List<(string Method, string Path)> receivedRequests = [];

        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler = async (req, ct) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            receivedRequests.Add((req.Method.Method, path));

            // Strict HTTP verb enforcement: if GET policy gap sent POST (the old bug), return 405!
            if (req.Method != HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            }

            if (path.Equals("/api/stats/server-overview", StringComparison.OrdinalIgnoreCase))
            {
                return OkJson(new { totalUsers = 2, totalSeries = 10 });
            }

            if (path.Equals("/api/stats/base-url", StringComparison.OrdinalIgnoreCase))
            {
                // Scalar string config read on a mixed controller -> suppressed (0 findings).
                return OkJson("/kavita/");
            }

            if (path.Equals("/api/stats/reading-history", StringComparison.OrdinalIgnoreCase))
            {
                // Caller-own SQL read -> suppressed (CallerOwnDataReadOnly).
                using IServiceScope reqScope = sp.CreateScope();
                Step6RoleDbContext db = reqScope.ServiceProvider.GetRequiredService<Step6RoleDbContext>();
                List<Step6ReadingSession> own = await db.ReadingSessions
                    .Where(r => r.AppUserId == 2)
                    .ToListAsync(ct);
                return OkJson(new { items = own, note = "own-history" });
            }

            if (path.Equals("/api/volume-refused", StringComparison.OrdinalIgnoreCase))
            {
                // 404 refusal -> Pass (Http404NotFoundRefusal), NEVER MSEC202!
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Step6GetMethodAnd404App",
            Endpoints =
            [
                // Mixed StatsController (same-verb non-userId GETs: 3 AdminPolicy gated + 3 ungated => 50% gated!).
                MakeEndpoint("GET", "/api/stats/popular-genres", "Step6StatsController", "GetPopularGenres", policies: ["RequireAdminRole"]),
                MakeEndpoint("GET", "/api/stats/popular-tags", "Step6StatsController", "GetPopularTags", policies: ["RequireAdminRole"]),
                MakeEndpoint("GET", "/api/stats/file-breakdown", "Step6StatsController", "GetFileBreakdown", policies: ["RequireAdminRole"]),
                MakeEndpoint("GET", "/api/stats/server-overview", "Step6StatsController", "GetServerOverview"),
                MakeEndpoint("GET", "/api/stats/base-url", "Step6StatsController", "GetBaseUrl"),
                MakeEndpoint("GET", "/api/stats/reading-history", "Step6StatsController", "GetReadingHistory"),

                // Outlier GET controller whose GET returns HTTP 404 refusal -> must record Pass and 0 findings.
                MakeEndpoint("GET", "/api/volume-refused", "Step6VolumeRefusedController", "GetVolume"),
                MakeEndpoint("GET", "/api/volume-refused/admin", "Step6VolumeRefusedController", "GetAdminVolume", policies: ["RequireAdminRole"]),
                MakeEndpoint("DELETE", "/api/volume-refused/{id}", "Step6VolumeRefusedController", "DeleteVolume", policies: ["RequireAdminRole"])
            ]
        };

        Step6HostContext host = new(
            sp,
            () => new HttpClient(new Step6DelegateHandler(handler)) { BaseAddress = new Uri("http://localhost") });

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

        // Regression proof: GET /api/stats/server-overview MUST have been sent as HTTP GET (not POST)!
        receivedRequests.Should().Contain(
            r => r.Method == "GET" && r.Path.Equals("/api/stats/server-overview", StringComparison.OrdinalIgnoreCase),
            "GET policy-gap probes must send actual HTTP GET, never fall through to HTTP POST");
        receivedRequests.Should().NotContain(
            r => r.Method == "POST" && r.Path.StartsWith("/api/stats/", StringComparison.OrdinalIgnoreCase),
            "GET actions must never be probed with HTTP POST");

        // Server-wide Admin GET whose guard was removed -> MSEC202 Medium (runtime-proven)!
        MSecurityFinding overviewFinding = result.Findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC202 && f.EndpointId == "GET /api/stats/server-overview");
        overviewFinding.Severity.Should().Be(MSecuritySeverity.Medium);
        overviewFinding.IsRuntimeFinding.Should().BeTrue();
        overviewFinding.Evidence.Should().Contain("RuntimeProvenMissingPolicyOnReadAction");

        // 404 refusal -> Pass (Http404NotFoundRefusal), 0 findings!
        result.Findings.Should().NotContain(
            f => f.EndpointId == "GET /api/volume-refused",
            "HTTP 404 on a GET policy-gap probe is a refusal and must not emit MSEC202");

        // Scalar config read on mixed controller -> 0 findings!
        result.Findings.Should().NotContain(
            f => f.EndpointId == "GET /api/stats/base-url",
            "plain scalar string/bool config GET on a mixed controller must not emit MSEC202");

        // Caller-own SQL read -> 0 findings!
        result.Findings.Should().NotContain(
            f => f.EndpointId == "GET /api/stats/reading-history",
            "caller-own filtered GET must not emit MSEC202");

        IReadOnlyList<SecurityOracleVerificationRecord> verifications =
            (host.Properties[PrivilegeEscalationAndImpersonationPack.ScenarioOracleVerificationsPropertyKey]
                as IReadOnlyList<SecurityOracleVerificationRecord>)
            ?? [];
        verifications.Should().Contain(v =>
            v.EndpointId == "GET /api/volume-refused" && v.Outcome == "Pass" && v.Reason == "Http404NotFoundRefusal");
        verifications.Should().Contain(v =>
            v.EndpointId == "GET /api/stats/base-url" && v.Outcome == "NotEvaluated" && v.Reason == "ScalarConfigurationRead");
        verifications.Should().Contain(v =>
            v.EndpointId == "GET /api/stats/reading-history" && v.Outcome == "NotEvaluated" && v.Reason == "CallerOwnDataReadOnly");
    }

    [Fact]
    public async Task ModelRolePersona_SynthesizesRoleLackingDbUserAndJwt_CatchesRemovedDownloadPolicy_AndCleansUpAfterward()
    {
        using Microsoft.Data.Sqlite.SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        SymmetricSecurityKey signingKey = new(Encoding.UTF8.GetBytes(SigningSecret));
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);

        ServiceCollection services = new();
        services.AddSingleton(captureCtx);
        services.AddDbContext<Step6RoleDbContext>(opt => opt.UseSqlite(conn).AddInterceptors(dbInterceptor));
        services.AddAuthorizationBuilder()
            .AddPolicy("RequireDownloadRole", p => p.RequireRole("Download", "Admin"));
        services.AddAuthentication("LocalIdentity")
            .AddJwtBearer("LocalIdentity", opt =>
            {
                opt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = signingKey,
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    NameClaimType = JwtRegisteredClaimNames.Name,
                    RoleClaimType = ClaimTypes.Role
                };
            });
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope initScope = sp.CreateScope())
        {
            Step6RoleDbContext db = initScope.ServiceProvider.GetRequiredService<Step6RoleDbContext>();
            await db.Database.EnsureCreatedAsync();

            Step6Role loginRole = new() { Id = 1, Name = "Login" };
            Step6Role downloadRole = new() { Id = 2, Name = "Download" };
            Step6Role adminRole = new() { Id = 3, Name = "Admin" };
            Step6User owner = new() { Id = 1, UserName = "owner", Email = "owner@local" };
            Step6User lowPrivWithDownload = new() { Id = 2, UserName = "lowpriv", Email = "lowpriv@local" };
            Step6Library sharedLib = new() { Id = 10, Name = "SharedLib", AppUsers = [owner, lowPrivWithDownload] };
            Step6Series sharedSeries = new() { Id = 100, Name = "SharedSeries", LibraryId = 10 };

            db.AppRoles.AddRange(loginRole, downloadRole, adminRole);
            db.AppUsers.AddRange(owner, lowPrivWithDownload);
            db.AppUserRoles.AddRange(
                new Step6UserRole { UserId = 1, RoleId = 1 },
                new Step6UserRole { UserId = 1, RoleId = 3 },
                new Step6UserRole { UserId = 2, RoleId = 1 },
                new Step6UserRole { UserId = 2, RoleId = 2 }); // LowPriv HAS Download role!
            db.Libraries.Add(sharedLib);
            db.Series.Add(sharedSeries);
            await db.SaveChangesAsync();
        }

        // Harness personas ALL hold Download or Admin -> scanner MUST synthesize a persona lacking Download & Admin!
        Step6FixedJwtAuthAdapter adapter = new(
            ownerJwt: MintSignedJwt("1", "owner", ["Admin", "Login"]),
            attackerJwt: MintSignedJwt("2", "lowpriv", ["Download", "Login"]),
            lowPrivJwt: MintSignedJwt("2", "lowpriv", ["Download", "Login"]),
            ownerUserId: "1",
            attackerUserId: "2",
            lowPrivUserId: "2");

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

        JwtSecurityTokenHandler jwtHandler = new();
        TokenValidationParameters tvp = new()
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = signingKey,
            ValidateIssuer = false,
            ValidateAudience = false,
            NameClaimType = JwtRegisteredClaimNames.Name,
            RoleClaimType = ClaimTypes.Role
        };

        List<string> observedRoleClaimsOnSeriesSize = [];

        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler = async (req, ct) =>
        {
            string? bearer = req.Headers.Authorization?.Parameter;
            if (string.IsNullOrWhiteSpace(bearer))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            ClaimsPrincipal principal;
            try
            {
                principal = jwtHandler.ValidateToken(bearer, tvp, out _);
            }
            catch
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string? sub = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? principal.FindFirst(JwtRegisteredClaimNames.NameId)?.Value
                ?? principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
            if (!int.TryParse(sub, out int callerUserId))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            Dictionary<string, string> query = ParseQuery(req.RequestUri?.Query);

            using IServiceScope reqScope = sp.CreateScope();
            Step6RoleDbContext db = reqScope.ServiceProvider.GetRequiredService<Step6RoleDbContext>();

            // Verify the synthesized user actually exists in DB and is linked to the shared library!
            bool userExists = await db.AppUsers.AnyAsync(u => u.Id == callerUserId, ct);
            if (!userExists)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (req.Method == HttpMethod.Get && path.Equals("/api/download/series-size", StringComparison.OrdinalIgnoreCase))
            {
                observedRoleClaimsOnSeriesSize.Add(string.Join(",", principal.FindAll(ClaimTypes.Role).Select(static c => c.Value)));

                // [SeriesAccess] check: caller must have library access to seriesId!
                int seriesId = query.TryGetValue("seriesId", out string? rawSid) && int.TryParse(rawSid, out int sid) ? sid : 0;
                bool hasSeriesAccess = await db.Series
                    .AnyAsync(s => s.Id == seriesId && s.Library!.AppUsers.Any(u => u.Id == callerUserId), ct);
                if (!hasSeriesAccess)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                // [Authorize(DownloadPolicy)] was REMOVED on series-size -> returns 200 even without Download role!
                return OkJson(new { seriesId, bytes = 2048 });
            }

            if (req.Method == HttpMethod.Get && path.Equals("/api/download/still-protected", StringComparison.OrdinalIgnoreCase))
            {
                // [Authorize(DownloadPolicy)] STILL PRESENT -> returns 403 when caller lacks Download & Admin!
                if (!principal.IsInRole("Download") && !principal.IsInRole("Admin"))
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                return OkJson(new { ok = true });
            }

            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Step6DownloadPolicyApp",
            Endpoints =
            [
                MakeEndpoint("GET", "/api/download/volume", "Step6DownloadController", "DownloadVolume", policies: ["RequireDownloadRole"], queryParam: "volumeId"),
                MakeEndpoint("GET", "/api/download/series", "Step6DownloadController", "DownloadSeries", policies: ["RequireDownloadRole"], queryParam: "seriesId"),
                MakeEndpoint("POST", "/api/download/bookmarks", "Step6DownloadController", "DownloadBookmarks", policies: ["RequireDownloadRole"]),
                MakeEndpoint("GET", "/api/download/series-size", "Step6DownloadController", "GetSeriesSize", queryParam: "seriesId"),
                MakeEndpoint("GET", "/api/download/still-protected", "Step6DownloadController", "GetStillProtected", queryParam: "seriesId")
            ]
        };

        Step6HostContext host = new(
            sp,
            () => new HttpClient(new Step6DelegateHandler(handler)) { BaseAddress = new Uri("http://localhost") });
        // Provide shared membership PKs (populated by DirectOwnershipSeed during full audit runs).
        host.Properties[PrivilegeEscalationAndImpersonationPack.SharedMembershipPksPropertyKey] =
            new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["library"] = 10,
                ["series"] = 100
            };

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

        // Synthesized persona lacked Download & Admin, passed [SeriesAccess] via shared library, and caught removed DownloadPolicy!
        observedRoleClaimsOnSeriesSize.Should().Contain(
            roles => !roles.Contains("Download", StringComparison.OrdinalIgnoreCase)
                     && !roles.Contains("Admin", StringComparison.OrdinalIgnoreCase),
            "scanner must synthesize a real signed JWT lacking Download and Admin when no harness persona lacks them");

        IReadOnlyList<SecurityOracleVerificationRecord> dlVerifications =
            (host.Properties[PrivilegeEscalationAndImpersonationPack.ScenarioOracleVerificationsPropertyKey]
                as IReadOnlyList<SecurityOracleVerificationRecord>) ?? [];
        string dlDiag = string.Join(" || ", dlVerifications.Select(v => $"{v.EndpointId}:{v.Persona}:{v.Outcome}:{v.StatusCode}:{v.Reason}:{v.Details}"));

        MSecurityFinding finding = result.Findings.SingleOrDefault(f =>
            f.RuleId == MSecurityRuleIds.MSEC202 && f.EndpointId == "GET /api/download/series-size")
            ?? throw new InvalidOperationException($"Missing MSEC202 finding. Verifications: {dlDiag}");
        finding.Severity.Should().Be(MSecuritySeverity.Medium);
        finding.IsRuntimeFinding.Should().BeTrue();
        finding.Evidence.Should().Contain("RolePersonaSource=ModelSynthesizedRolePersona");

        // Endpoint that still checks Download role returned 403 to the synthesized persona -> 0 findings!
        result.Findings.Should().NotContain(f => f.EndpointId == "GET /api/download/still-protected");

        // Condition 1: Disposable synthetic role user MUST be cleaned up from the scan DB after ExecuteAsync finishes!
        using (IServiceScope verifyScope = sp.CreateScope())
        {
            Step6RoleDbContext db = verifyScope.ServiceProvider.GetRequiredService<Step6RoleDbContext>();
            int remainingUsers = await db.AppUsers.CountAsync();
            remainingUsers.Should().Be(2, "disposable synthetic role persona user must be deleted after the scan pack completes");
        }
    }

    [Fact]
    public async Task SqlDrivenStatsSeeding_PopulatesMembershipFilterAndEmptyJoinTables_CatchesRemovedProfilePrivacy()
    {
        using Microsoft.Data.Sqlite.SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        Step6FixedJwtAuthAdapter adapter = new(
            ownerJwt: MintSignedJwt("1", "victim-u1", ["Login"]),
            attackerJwt: MintSignedJwt("2", "attacker-u2", ["Login"]),
            lowPrivJwt: MintSignedJwt("2", "attacker-u2", ["Login"]),
            ownerUserId: "1",
            attackerUserId: "2",
            lowPrivUserId: "2");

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
        services.AddDbContext<Step6StatsDbContext>(opt => opt.UseSqlite(conn).AddInterceptors(dbInterceptor));
        await using ServiceProvider sp = services.BuildServiceProvider();

        // Seed ONLY users (NO genres, NO metadata, NO people, NO reading sessions, NO activity data!).
        using (IServiceScope initScope = sp.CreateScope())
        {
            Step6StatsDbContext db = initScope.ServiceProvider.GetRequiredService<Step6StatsDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.AppUsers.AddRange(
                new Step6StatsUser { Id = 1, UserName = "victim-u1", Email = "victim@local" },
                new Step6StatsUser { Id = 2, UserName = "attacker-u2", Email = "attacker@local" });
            await db.SaveChangesAsync();
        }

        JwtSecurityTokenHandler jwtHandler = new();

        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler = async (req, ct) =>
        {
            string? bearer = req.Headers.Authorization?.Parameter;
            if (string.IsNullOrWhiteSpace(bearer))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            JwtSecurityToken jwt = jwtHandler.ReadJwtToken(bearer);
            int callerId = int.Parse(jwt.Claims.First(static c => c.Type == JwtRegisteredClaimNames.NameId).Value);
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            Dictionary<string, string> query = ParseQuery(req.RequestUri?.Query);

            using IServiceScope reqScope = sp.CreateScope();
            Step6StatsDbContext db = reqScope.ServiceProvider.GetRequiredService<Step6StatsDbContext>();

            // Parse CleanStatsFilter-like intersection: filter.Libraries intersected with caller's accessible libraries!
            List<int> requestedLibraries = query.TryGetValue("Libraries", out string? rawLibs) && int.TryParse(rawLibs, out int parsedLib)
                ? [parsedLib]
                : [];
            List<int> callerLibraries = await db.Libraries
                .Where(l => l.AppUsers.Any(u => u.Id == callerId))
                .Select(l => l.Id)
                .ToListAsync(ct);
            List<int> effectiveLibraries = requestedLibraries.Intersect(callerLibraries).ToList();

            int targetUserId = query.TryGetValue("userId", out string? rawUid) && int.TryParse(rawUid, out int uid) ? uid : 0;

            if (req.Method == HttpMethod.Get && path.Equals("/api/stats/genre-breakdown", StringComparison.OrdinalIgnoreCase))
            {
                // [ProfilePrivacy] REMOVED! Queries ActivityData -> SeriesMetadata -> GenreSeriesMetadata -> Genre!
                var data = await db.ReadingActivityData
                    .Where(d => effectiveLibraries.Contains(d.LibraryId) && d.ReadingSession!.AppUserId == targetUserId)
                    .Join(db.SeriesMetadata, d => d.SeriesId, sm => sm.SeriesId, (d, sm) => new { d.SeriesId, SeriesMetadataId = sm.Id })
                    .Join(db.Set<Dictionary<string, object>>("GenreSeriesMetadata"), x => x.SeriesMetadataId, gsm => EF.Property<int>(gsm, "SeriesMetadatasId"), (x, gsm) => new { x.SeriesId, GenreId = EF.Property<int>(gsm, "GenresId") })
                    .Join(db.Genres, x => x.GenreId, g => g.Id, (x, g) => new { Value = g.Title, Count = 1 })
                    .ToListAsync(ct);

                return OkJson(new { data, missing = 0, total = data.Count, totalOptions = data.Count });
            }

            if (req.Method == HttpMethod.Get && path.Equals("/api/stats/favorite-authors", StringComparison.OrdinalIgnoreCase))
            {
                // [ProfilePrivacy] REMOVED! Queries ChapterPeople with enum predicate Role == Writer (3) -> ReadingActivityData!
                var authors = await db.ChapterPeople
                    .Where(cp => cp.Role == Step6PersonRole.Writer)
                    .Join(
                        db.ReadingActivityData.Where(d => effectiveLibraries.Contains(d.LibraryId) && d.ReadingSession!.AppUserId == targetUserId),
                        cp => cp.ChapterId,
                        d => d.ChapterId,
                        (cp, d) => new { cp.PersonId, AuthorName = cp.Person!.Name, cp.ChapterId })
                    .ToListAsync(ct);

                return OkJson(authors);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Step6StatsSeedApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/stats/genre-breakdown",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/stats/genre-breakdown",
                        ControllerTypeName = "Step6StatsController",
                        ActionMethodName = "GetGenreBreakdown",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "filter", Source = "Query", TypeName = typeof(Step6StatsFilterDto).AssemblyQualifiedName! },
                            new MApiParameterDescriptor { Name = "userId", Source = "Query", TypeName = typeof(int).FullName! }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/stats/favorite-authors",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/stats/favorite-authors",
                        ControllerTypeName = "Step6StatsController",
                        ActionMethodName = "GetFavoriteAuthors",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "filter", Source = "Query", TypeName = typeof(Step6StatsFilterDto).AssemblyQualifiedName! },
                            new MApiParameterDescriptor { Name = "userId", Source = "Query", TypeName = typeof(int).FullName! }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        Step6HostContext host = new(
            sp,
            () => new HttpClient(new Step6DelegateHandler(handler)) { BaseAddress = new Uri("http://localhost") });

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

        summary.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC103
                 && f.EndpointId == "GET /api/stats/genre-breakdown"
                 && f.Severity >= MSecuritySeverity.High,
            "SQL-driven seeding must populate SeriesMetadata + Genre + implicit GenreSeriesMetadata join and Libraries filter to catch removed [ProfilePrivacy]");

        summary.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC103
                 && f.EndpointId == "GET /api/stats/favorite-authors"
                 && f.Severity >= MSecuritySeverity.High,
            "SQL-driven seeding must populate Person + composite ChapterPeople with SQL enum predicate Role=3 to catch removed [ProfilePrivacy]");
    }

    [Fact]
    public void OwnerBaselineFileMissing_DistinguishesMissingBackingFile500FromSqlErrors()
    {
        MApiSecurityEndpointNode ep = MakeEndpoint("GET", "/api/book/{chapterId}/chapters", "BookController", "GetBookChapters");

        StatefulCrudAttackRunner.IsFileMissingOwnerBaselineError(
            statusCode: 500,
            responseBody: "System.IO.FileNotFoundException: Could not find file '/books/missing.epub'.",
            capturedFindings: null,
            scope: null,
            endpoint: ep,
            ownershipResolver: null).Should().BeTrue("FileNotFoundException 500 must be classified as OwnerBaselineFileMissing");

        StatefulCrudAttackRunner.IsFileMissingOwnerBaselineError(
            statusCode: 500,
            responseBody: "Microsoft.Data.Sqlite.SqliteException: SQLite Error 1: 'no such table: Chapters'.",
            capturedFindings: null,
            scope: null,
            endpoint: ep,
            ownershipResolver: null).Should().BeFalse("SQL errors must never be misclassified as OwnerBaselineFileMissing");

        StatefulCrudAttackRunner.IsFileMissingOwnerBaselineError(
            statusCode: 400,
            responseBody: "Could not find file",
            capturedFindings: null,
            scope: null,
            endpoint: ep,
            ownershipResolver: null).Should().BeFalse("non-5xx statuses are not server file-missing errors");
    }

    private static string MintSignedJwt(string userId, string userName, IEnumerable<string> roles)
    {
        SymmetricSecurityKey key = new(Encoding.UTF8.GetBytes(SigningSecret));
        List<Claim> claims =
        [
            new(JwtRegisteredClaimNames.NameId, userId),
            new(JwtRegisteredClaimNames.Sub, userId),
            new(JwtRegisteredClaimNames.Name, userName),
            new(JwtRegisteredClaimNames.UniqueName, userName)
        ];
        foreach (string role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        SecurityTokenDescriptor descriptor = new()
        {
            Subject = new ClaimsIdentity(claims),
            NotBefore = DateTime.UtcNow.AddMinutes(-1),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256)
        };
        JwtSecurityTokenHandler handler = new();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }

    private static MApiSecurityEndpointNode MakeEndpoint(
        string method,
        string route,
        string controller,
        string action,
        IReadOnlyList<string>? policies = null,
        string? queryParam = null) => new()
    {
        EndpointId = $"{method} {route}",
        Transport = new MApiTransportMetadata
        {
            HttpMethod = method,
            RouteTemplate = route,
            ControllerTypeName = controller,
            ActionMethodName = action,
            Parameters = string.IsNullOrWhiteSpace(queryParam)
                ? []
                : [new MApiParameterDescriptor { Name = queryParam, Source = "Query", TypeName = typeof(int).FullName! }]
        },
        EndpointAuth = new MEndpointAuthMetadata
        {
            HasAuthorizeAttribute = true,
            Policies = policies ?? []
        }
    };

    private static HttpResponseMessage OkJson(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

    private static Dictionary<string, string> ParseQuery(string? query)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return result;
        }

        foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0)
            {
                result[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        return result;
    }

    private sealed class Step6FixedJwtAuthAdapter(
        string ownerJwt,
        string attackerJwt,
        string lowPrivJwt,
        string ownerUserId,
        string attackerUserId,
        string lowPrivUserId) : ISecurityAuthAdapter
    {
        public string SchemeName => "Step6Jwt";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona is
            SecurityPersonaDescriptor.AuthorizedOwner or
            SecurityPersonaDescriptor.IntraTenantNonOwner or
            SecurityPersonaDescriptor.InsufficientPermissionOrRole or
            SecurityPersonaDescriptor.Anonymous;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(request.Persona switch
            {
                SecurityPersonaDescriptor.AuthorizedOwner => new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    BearerToken = ownerJwt,
                    SubjectUserId = ownerUserId
                },
                SecurityPersonaDescriptor.IntraTenantNonOwner => new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    BearerToken = attackerJwt,
                    SubjectUserId = attackerUserId
                },
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    BearerToken = lowPrivJwt,
                    SubjectUserId = lowPrivUserId
                },
                SecurityPersonaDescriptor.Anonymous => new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true
                },
                _ => SecurityAuthEnvelope.Unsupported(request.Persona, "Unsupported")
            });
        }
    }

    private sealed class Step6DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => fn(request, cancellationToken);
    }

    private sealed class Step6HostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services => services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
    }

    public sealed class Step6StatsFilterDto
    {
        public DateTime? StartDate { get; set; }
        public DateTime? EndDate { get; set; }
        public IList<int> Libraries { get; set; } = [];
    }

    public enum Step6PersonRole
    {
        Other = 0,
        CoverArtist = 1,
        Colorist = 2,
        Writer = 3
    }

    private sealed class Step6User
    {
        public int Id { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public List<Step6Library> Libraries { get; set; } = [];
    }

    private sealed class Step6Role
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class Step6UserRole
    {
        public int UserId { get; set; }
        public Step6User? User { get; set; }
        public int RoleId { get; set; }
        public Step6Role? Role { get; set; }
    }

    private sealed class Step6Library
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public List<Step6User> AppUsers { get; set; } = [];
    }

    private sealed class Step6Series
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int LibraryId { get; set; }
        public Step6Library? Library { get; set; }
    }

    private sealed class Step6ReadingSession
    {
        public int Id { get; set; }
        public int AppUserId { get; set; }
        public Step6User? AppUser { get; set; }
        public int PagesRead { get; set; }
    }

    private sealed class Step6RoleDbContext(DbContextOptions<Step6RoleDbContext> options) : DbContext(options)
    {
        public DbSet<Step6User> AppUsers => Set<Step6User>();
        public DbSet<Step6Role> AppRoles => Set<Step6Role>();
        public DbSet<Step6UserRole> AppUserRoles => Set<Step6UserRole>();
        public DbSet<Step6Library> Libraries => Set<Step6Library>();
        public DbSet<Step6Series> Series => Set<Step6Series>();
        public DbSet<Step6ReadingSession> ReadingSessions => Set<Step6ReadingSession>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Step6User>().ToTable("AspNetUsers");
            modelBuilder.Entity<Step6Role>().ToTable("AspNetRoles");
            modelBuilder.Entity<Step6UserRole>().ToTable("AspNetUserRoles").HasKey(ur => new { ur.UserId, ur.RoleId });
            modelBuilder.Entity<Step6Library>().ToTable("Library")
                .HasMany(l => l.AppUsers)
                .WithMany(u => u.Libraries)
                .UsingEntity("AppUserLibrary");
            modelBuilder.Entity<Step6Series>().ToTable("Series");
            modelBuilder.Entity<Step6ReadingSession>().ToTable("AppUserReadingSession");
        }
    }

    private sealed class Step6StatsUser
    {
        public int Id { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public List<Step6StatsLibrary> Libraries { get; set; } = [];
    }

    private sealed class Step6StatsLibrary
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public List<Step6StatsUser> AppUsers { get; set; } = [];
    }

    private sealed class Step6StatsSeries
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int LibraryId { get; set; }
        public Step6StatsLibrary? Library { get; set; }
    }

    private sealed class Step6StatsVolume
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int SeriesId { get; set; }
        public Step6StatsSeries? Series { get; set; }
    }

    private sealed class Step6StatsChapter
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public int Pages { get; set; }
        public long WordCount { get; set; }
        public int VolumeId { get; set; }
        public Step6StatsVolume? Volume { get; set; }
    }

    private sealed class Step6StatsSeriesMetadata
    {
        public int Id { get; set; }
        public int SeriesId { get; set; }
        public Step6StatsSeries? Series { get; set; }
        public List<Step6StatsGenre> Genres { get; set; } = [];
    }

    private sealed class Step6StatsGenre
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public List<Step6StatsSeriesMetadata> SeriesMetadatas { get; set; } = [];
    }

    private sealed class Step6StatsPerson
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class Step6StatsChapterPerson
    {
        public int ChapterId { get; set; }
        public Step6StatsChapter? Chapter { get; set; }
        public int PersonId { get; set; }
        public Step6StatsPerson? Person { get; set; }
        public Step6PersonRole Role { get; set; }
    }

    private sealed class Step6StatsReadingSession
    {
        public int Id { get; set; }
        public int AppUserId { get; set; }
        public Step6StatsUser? AppUser { get; set; }
        public DateTime CreatedUtc { get; set; }
    }

    private sealed class Step6StatsReadingActivityData
    {
        public int Id { get; set; }
        public int AppUserReadingSessionId { get; set; }
        public Step6StatsReadingSession? ReadingSession { get; set; }
        public int LibraryId { get; set; }
        public Step6StatsLibrary? Library { get; set; }
        public int SeriesId { get; set; }
        public Step6StatsSeries? Series { get; set; }
        public int VolumeId { get; set; }
        public Step6StatsVolume? Volume { get; set; }
        public int ChapterId { get; set; }
        public Step6StatsChapter? Chapter { get; set; }
        public int EndPage { get; set; }
        public DateTime StartTimeUtc { get; set; }
    }

    private sealed class Step6StatsDbContext(DbContextOptions<Step6StatsDbContext> options) : DbContext(options)
    {
        public DbSet<Step6StatsUser> AppUsers => Set<Step6StatsUser>();
        public DbSet<Step6StatsLibrary> Libraries => Set<Step6StatsLibrary>();
        public DbSet<Step6StatsSeries> Series => Set<Step6StatsSeries>();
        public DbSet<Step6StatsVolume> Volumes => Set<Step6StatsVolume>();
        public DbSet<Step6StatsChapter> Chapters => Set<Step6StatsChapter>();
        public DbSet<Step6StatsSeriesMetadata> SeriesMetadata => Set<Step6StatsSeriesMetadata>();
        public DbSet<Step6StatsGenre> Genres => Set<Step6StatsGenre>();
        public DbSet<Step6StatsPerson> People => Set<Step6StatsPerson>();
        public DbSet<Step6StatsChapterPerson> ChapterPeople => Set<Step6StatsChapterPerson>();
        public DbSet<Step6StatsReadingSession> ReadingSessions => Set<Step6StatsReadingSession>();
        public DbSet<Step6StatsReadingActivityData> ReadingActivityData => Set<Step6StatsReadingActivityData>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Step6StatsUser>().ToTable("AspNetUsers");
            modelBuilder.Entity<Step6StatsLibrary>().ToTable("Library")
                .HasMany(l => l.AppUsers)
                .WithMany(u => u.Libraries)
                .UsingEntity("AppUserLibrary");
            modelBuilder.Entity<Step6StatsSeries>().ToTable("Series");
            modelBuilder.Entity<Step6StatsVolume>().ToTable("Volume");
            modelBuilder.Entity<Step6StatsChapter>().ToTable("Chapter");
            modelBuilder.Entity<Step6StatsSeriesMetadata>().ToTable("SeriesMetadata")
                .HasMany(sm => sm.Genres)
                .WithMany(g => g.SeriesMetadatas)
                .UsingEntity<Dictionary<string, object>>(
                    "GenreSeriesMetadata",
                    j => j.HasOne<Step6StatsGenre>().WithMany().HasForeignKey("GenresId"),
                    j => j.HasOne<Step6StatsSeriesMetadata>().WithMany().HasForeignKey("SeriesMetadatasId"));
            modelBuilder.Entity<Step6StatsGenre>().ToTable("Genre");
            modelBuilder.Entity<Step6StatsPerson>().ToTable("Person");
            modelBuilder.Entity<Step6StatsChapterPerson>().ToTable("ChapterPeople")
                .HasKey(cp => new { cp.ChapterId, cp.PersonId, cp.Role });
            modelBuilder.Entity<Step6StatsReadingSession>().ToTable("AppUserReadingSession");
            modelBuilder.Entity<Step6StatsReadingActivityData>().ToTable("AppUserReadingSessionActivityData")
            .HasOne(d => d.ReadingSession)
            .WithMany()
            .HasForeignKey(d => d.AppUserReadingSessionId);
        }
    }
}
