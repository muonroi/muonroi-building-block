using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
/// Aspect 2 — Step 7 tests covering:
/// 1. Precision fixes for unquoted <c>text/plain</c> scalar strings (e.g. <c>GET /api/Settings/base-url</c> returning <c>/</c>)
///    and per-statement caller-own SQL reads that join reference/membership tables (e.g. <c>GET /api/Stats/reading-history</c>);
/// 2. <c>[DisallowRole(ReadOnly)]</c> persona holding the disallowed role: caller-own row write = <c>Medium</c>,
///    shared/unowned row write = <c>High</c>, 400 rejection = <c>Pass</c>, 0-write query POST = silent, plus full DB cleanup;
/// 3. Empty-table SQL-driven seeding for unguarded admin delete-all writes (<c>RemoveRange</c> and <c>ExecuteDeleteAsync</c>);
/// 4. Parameterless cross-user <c>GET</c> BOLA (even on controllers with zero protected siblings) with empty-table seeding;
/// 5. Outbound-blocked <c>GET</c> proxy (<c>SsrfHttpSpyStore</c> returning 403) not misclassified as <c>Pass: Http403Forbidden</c>,
///    plus HTTP 404 cover-image <c>OwnerBaselineFileMissing</c>.
/// </summary>
public sealed class Aspect2Step7PrecisionDisallowRoleAndEmptyTableSeedTests
{
    private const string SigningSecret = "step7-super-secret-symmetric-signing-key-at-least-64-bytes-long-0123456789!";

    [Fact]
    public async Task PrecisionFixes_SuppressPlainTextBaseUrl_AndJoinedCallerOwnReadingHistory()
    {
        using Microsoft.Data.Sqlite.SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);

        ServiceCollection services = new();
        services.AddSingleton(captureCtx);
        services.AddDbContext<Step7DbContext>(opt => opt.UseSqlite(conn).AddInterceptors(dbInterceptor));
        services.AddAuthorizationBuilder()
            .AddPolicy("RequireAdminRole", p => p.RequireRole("Admin"));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope initScope = sp.CreateScope())
        {
            Step7DbContext db = initScope.ServiceProvider.GetRequiredService<Step7DbContext>();
            await db.Database.EnsureCreatedAsync();

            Step7User admin = new() { Id = 1, UserName = "admin", Email = "admin@local" };
            Step7User lowPriv = new() { Id = 2, UserName = "lowpriv", Email = "lowpriv@local" };
            Step7Library lib = new() { Id = 1, Name = "Lib1", AppUsers = [admin, lowPriv] };
            Step7Series series = new() { Id = 1, Name = "Series1", LibraryId = 1 };
            Step7ReadingSession sess = new() { Id = 1, AppUserId = 2 };
            Step7ReadingActivity act = new() { Id = 1, ReadingSessionId = 1, SeriesId = 1, LibraryId = 1 };

            db.AppUsers.AddRange(admin, lowPriv);
            db.Libraries.Add(lib);
            db.Series.Add(series);
            db.ReadingSessions.Add(sess);
            db.ReadingActivities.Add(act);
            await db.SaveChangesAsync();
        }

        Step7FixedJwtAuthAdapter adapter = new(
            ownerJwt: MintSignedJwt("1", "admin", ["Admin", "Login"]),
            attackerJwt: MintSignedJwt("2", "lowpriv", ["Login"]),
            lowPrivJwt: MintSignedJwt("2", "lowpriv", ["Login"]),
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

        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler = async (req, ct) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            using IServiceScope reqScope = sp.CreateScope();
            Step7DbContext db = reqScope.ServiceProvider.GetRequiredService<Step7DbContext>();

            if (path.Equals("/api/settings/base-url", StringComparison.OrdinalIgnoreCase))
            {
                // Exact ASP.NET Core StringOutputFormatter behavior: unquoted text/plain "/"!
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("/", Encoding.UTF8, "text/plain")
                };
            }

            if (path.Equals("/api/stats/reading-history", StringComparison.OrdinalIgnoreCase))
            {
                // Joins Series & Library inside the SAME SELECT filtered by caller's own AppUserId == 2!
                var rows = await db.ReadingActivities
                    .Where(a => a.ReadingSession!.AppUserId == 2)
                    .Select(a => new { a.Id, SeriesName = a.Series!.Name, LibraryName = a.Library!.Name })
                    .ToListAsync(ct);
                return OkJson(rows);
            }

            if (path.Equals("/api/stats/server-overview", StringComparison.OrdinalIgnoreCase))
            {
                int seriesCount = await db.Series.CountAsync(ct);
                return OkJson(new { seriesCount });
            }

            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Step7PrecisionApp",
            Endpoints =
            [
                // SettingsController (plain text/plain "/" scalar must stay silent!)
                MakeEndpoint("GET", "/api/settings", "Step7SettingsController", "GetSettings", policies: ["RequireAdminRole"]),
                MakeEndpoint("GET", "/api/settings/log-levels", "Step7SettingsController", "GetLogLevels", policies: ["RequireAdminRole"]),
                MakeEndpoint("GET", "/api/settings/base-url", "Step7SettingsController", "GetBaseUrl"),

                // StatsController (caller-own reading-history joining Series/Library must stay silent; server-overview MUST fire!)
                MakeEndpoint("GET", "/api/stats/popular-genres", "Step7StatsController", "GetPopularGenres", policies: ["RequireAdminRole"]),
                MakeEndpoint("GET", "/api/stats/popular-tags", "Step7StatsController", "GetPopularTags", policies: ["RequireAdminRole"]),
                MakeEndpoint("GET", "/api/stats/reading-history", "Step7StatsController", "GetReadingHistory"),
                MakeEndpoint("GET", "/api/stats/server-overview", "Step7StatsController", "GetServerOverview")
            ]
        };

        Step7HostContext host = new(
            sp,
            () => new HttpClient(new Step7DelegateHandler(handler)) { BaseAddress = new Uri("http://localhost") });

        using HttpClient client = host.CreateClient();
        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(options));
        SecurityScenarioContext ctx = new()
        {
            Client = client,
            HostContext = host,
            Graph = graph,
            AuthAdapter = adapter,
            TenantAId = "default",
            TenantBId = "default",
            UserAId = "1",
            UserBId = "2"
        };

        SecurityScenarioResult result = await pack.ExecuteAsync(ctx, CancellationToken.None);

        result.Findings.Should().NotContain(
            f => f.EndpointId == "GET /api/settings/base-url",
            "unquoted text/plain '/' from ActionResult<string> must be suppressed as ScalarConfigurationRead");

        result.Findings.Should().NotContain(
            f => f.EndpointId == "GET /api/stats/reading-history",
            "caller-own SELECT joining Series/Library while filtering AppUserId=@caller must be suppressed as CallerOwnDataReadOnly");

        result.Findings.Should().ContainSingle(
            f => f.RuleId == MSecurityRuleIds.MSEC202
                 && f.EndpointId == "GET /api/stats/server-overview"
                 && f.Severity == MSecuritySeverity.Medium,
            "server-wide Admin GET without caller-own anchor must still emit MSEC202 Medium");
    }

    [Fact]
    public async Task DisallowRolePersona_CatchesOwnRowWriteAsMedium_SharedWriteAsHigh_AndCleansUpDb()
    {
        using Microsoft.Data.Sqlite.SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        SymmetricSecurityKey signingKey = new(Encoding.UTF8.GetBytes(SigningSecret));
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);

        ServiceCollection services = new();
        services.AddSingleton(captureCtx);
        services.AddDbContext<Step7DbContext>(opt => opt.UseSqlite(conn).AddInterceptors(dbInterceptor));
        services.AddAuthorizationBuilder()
            .AddPolicy("RequireAdminRole", p => p.RequireRole("Admin"));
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
            Step7DbContext db = initScope.ServiceProvider.GetRequiredService<Step7DbContext>();
            await db.Database.EnsureCreatedAsync();

            db.AppRoles.AddRange(
                new Step7Role { Id = 1, Name = "Login" },
                new Step7Role { Id = 2, Name = "Admin" },
                new Step7Role { Id = 3, Name = "ReadOnly" });
            db.AppUsers.AddRange(
                new Step7User { Id = 1, UserName = "admin", Email = "admin@local" },
                new Step7User { Id = 2, UserName = "normal", Email = "normal@local" });
            db.AppUserRoles.AddRange(
                new Step7UserRole { UserId = 1, RoleId = 1 },
                new Step7UserRole { UserId = 1, RoleId = 2 },
                new Step7UserRole { UserId = 2, RoleId = 1 });
            db.ScrobbleErrors.Add(new Step7ScrobbleError { Id = 1, Comment = "existing-shared-error" });
            await db.SaveChangesAsync();
        }

        Step7FixedJwtAuthAdapter adapter = new(
            ownerJwt: MintSignedJwt("1", "admin", ["Admin", "Login"]),
            attackerJwt: MintSignedJwt("2", "normal", ["Login"]),
            lowPrivJwt: MintSignedJwt("2", "normal", ["Login"]),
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

        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler = async (req, ct) =>
        {
            string? bearer = req.Headers.Authorization?.Parameter;
            if (string.IsNullOrWhiteSpace(bearer))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            ClaimsPrincipal principal = jwtHandler.ValidateToken(bearer, tvp, out _);
            int callerId = int.Parse(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? principal.FindFirst(JwtRegisteredClaimNames.NameId)!.Value);
            bool isReadOnly = principal.IsInRole("ReadOnly");
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            using IServiceScope reqScope = sp.CreateScope();
            Step7DbContext db = reqScope.ServiceProvider.GetRequiredService<Step7DbContext>();

            if (path.Equals("/api/devices/create-own", StringComparison.OrdinalIgnoreCase))
            {
                // [DisallowRole("ReadOnly")] REMOVED! Creates caller's own device row!
                db.ClientDevices.Add(new Step7ClientDevice { AppUserId = callerId, FriendlyName = $"dev-{Guid.NewGuid():N}"[..16] });
                await db.SaveChangesAsync(ct);
                return OkJson(new { created = true });
            }

            if (path.Equals("/api/devices/clear-shared", StringComparison.OrdinalIgnoreCase))
            {
                // [DisallowRole("ReadOnly")] REMOVED! Deletes shared/unowned row!
                if (!isReadOnly)
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                db.ScrobbleErrors.RemoveRange(db.ScrobbleErrors);
                await db.SaveChangesAsync(ct);
                return OkJson(new { ok = true });
            }

            if (path.Equals("/api/devices/protected-write", StringComparison.OrdinalIgnoreCase))
            {
                if (isReadOnly)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("permission-denied")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            if (path.Equals("/api/devices/encode-filter", StringComparison.OrdinalIgnoreCase))
            {
                // Read-only query POST (0 DB writes) -> must stay silent for ReadOnly!
                return OkJson(new { encoded = "abc" });
            }

            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        };

        string ctrlTypeName = typeof(Step7DisallowRoleController).AssemblyQualifiedName!;
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Step7DisallowRoleApp",
            Endpoints =
            [
                MakeEndpoint("GET", "/api/devices/admin-all", ctrlTypeName, nameof(Step7DisallowRoleController.AdminAll), policies: ["RequireAdminRole"]),
                MakeEndpoint("POST", "/api/devices/sibling-protected", ctrlTypeName, nameof(Step7DisallowRoleController.SiblingProtected)),
                MakeEndpoint("POST", "/api/devices/create-own", ctrlTypeName, nameof(Step7DisallowRoleController.CreateOwn)),
                MakeEndpoint("POST", "/api/devices/clear-shared", ctrlTypeName, nameof(Step7DisallowRoleController.ClearShared)),
                MakeEndpoint("POST", "/api/devices/protected-write", ctrlTypeName, nameof(Step7DisallowRoleController.ProtectedWrite)),
                MakeEndpoint("POST", "/api/devices/encode-filter", ctrlTypeName, nameof(Step7DisallowRoleController.EncodeFilter))
            ]
        };

        Step7HostContext host = new(
            sp,
            () => new HttpClient(new Step7DelegateHandler(handler)) { BaseAddress = new Uri("http://localhost") });

        using HttpClient client = host.CreateClient();
        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(options));
        SecurityScenarioContext ctx = new()
        {
            Client = client,
            HostContext = host,
            Graph = graph,
            AuthAdapter = adapter,
            TenantAId = "default",
            TenantBId = "default",
            UserAId = "1",
            UserBId = "2"
        };

        SecurityScenarioResult result = await pack.ExecuteAsync(ctx, CancellationToken.None);

        // Own-row write by ReadOnly persona -> Medium (per reviewer severity calibration)!
        MSecurityFinding ownRowFinding = result.Findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC202 && f.EndpointId == "POST /api/devices/create-own");
        ownRowFinding.Severity.Should().Be(MSecuritySeverity.Medium);
        ownRowFinding.Evidence.Should().Contain("DisallowedRoleOwnRowWriteBypass");

        // Shared-table write by ReadOnly persona -> High!
        MSecurityFinding sharedFinding = result.Findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC202 && f.EndpointId == "POST /api/devices/clear-shared");
        sharedFinding.Severity.Should().Be(MSecuritySeverity.High);
        sharedFinding.Evidence.Should().Contain("DisallowedRoleWriteBypass");

        // Protected write returning 400 to ReadOnly -> 0 findings (Pass: DisallowedRoleRejected)!
        result.Findings.Should().NotContain(f => f.EndpointId == "POST /api/devices/protected-write");

        // Cleanup check: disposable ReadOnly user AND the caller-own ClientDevice it inserted must be deleted!
        using (IServiceScope verifyScope = sp.CreateScope())
        {
            Step7DbContext db = verifyScope.ServiceProvider.GetRequiredService<Step7DbContext>();
            (await db.AppUsers.CountAsync()).Should().Be(2, "disposable ReadOnly user must be deleted after scan");
            (await db.ClientDevices.Where(d => d.AppUserId > 2).CountAsync()).Should().Be(
                0, "hop-1 rows created by disposable ReadOnly user must be cleaned up");
        }
    }

    [Fact]
    public async Task EmptyTableSeed_MakesUnguardedDeleteAllAndRemoveRangeObservable_AsMsec202Critical()
    {
        using Microsoft.Data.Sqlite.SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);

        ServiceCollection services = new();
        services.AddSingleton(captureCtx);
        services.AddDbContext<Step7DbContext>(opt => opt.UseSqlite(conn).AddInterceptors(dbInterceptor));
        services.AddAuthorizationBuilder()
            .AddPolicy("RequireAdminRole", p => p.RequireRole("Admin"));
        await using ServiceProvider sp = services.BuildServiceProvider();

        // ScrobbleErrors and MediaErrors start 100% EMPTY!
        using (IServiceScope initScope = sp.CreateScope())
        {
            Step7DbContext db = initScope.ServiceProvider.GetRequiredService<Step7DbContext>();
            await db.Database.EnsureCreatedAsync();
            db.AppUsers.AddRange(
                new Step7User { Id = 1, UserName = "admin", Email = "admin@local" },
                new Step7User { Id = 2, UserName = "lowpriv", Email = "lowpriv@local" });
            await db.SaveChangesAsync();
        }

        Step7FixedJwtAuthAdapter adapter = new(
            ownerJwt: MintSignedJwt("1", "admin", ["Admin", "Login"]),
            attackerJwt: MintSignedJwt("2", "lowpriv", ["Login"]),
            lowPrivJwt: MintSignedJwt("2", "lowpriv", ["Login"]),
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

        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler = async (req, ct) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            using IServiceScope reqScope = sp.CreateScope();
            Step7DbContext db = reqScope.ServiceProvider.GetRequiredService<Step7DbContext>();

            if (path.Equals("/api/scrobbling/clear-errors", StringComparison.OrdinalIgnoreCase))
            {
                // RemoveRange on empty table executes ONLY SELECT (0 DELETEs) until empty-table seed creates a row!
                db.ScrobbleErrors.RemoveRange(db.ScrobbleErrors);
                await db.SaveChangesAsync(ct);
                return OkJson(new { cleared = true });
            }

            if (path.Equals("/api/server/clear-media-alerts", StringComparison.OrdinalIgnoreCase))
            {
                // ExecuteDeleteAsync on empty table executes DELETE with RowsAffected = 0 until empty-table seed creates a row!
                await db.MediaErrors.ExecuteDeleteAsync(ct);
                return OkJson(new { cleared = true });
            }

            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Step7EmptyWriteSeedApp",
            Endpoints =
            [
                MakeEndpoint("GET", "/api/scrobbling/scrobble-errors", "Step7ScrobblingController", "GetErrors", policies: ["RequireAdminRole"]),
                MakeEndpoint("POST", "/api/scrobbling/clear-errors", "Step7ScrobblingController", "ClearErrors"),

                MakeEndpoint("GET", "/api/server/media-errors", "Step7ServerController", "GetMediaErrors", policies: ["RequireAdminRole"]),
                MakeEndpoint("POST", "/api/server/clear-media-alerts", "Step7ServerController", "ClearMediaAlerts")
            ]
        };

        Step7HostContext host = new(
            sp,
            () => new HttpClient(new Step7DelegateHandler(handler)) { BaseAddress = new Uri("http://localhost") });

        using HttpClient client = host.CreateClient();
        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(options));
        SecurityScenarioContext ctx = new()
        {
            Client = client,
            HostContext = host,
            Graph = graph,
            AuthAdapter = adapter,
            TenantAId = "default",
            TenantBId = "default",
            UserAId = "1",
            UserBId = "2"
        };

        SecurityScenarioResult result = await pack.ExecuteAsync(ctx, CancellationToken.None);

        MSecurityFinding scrobbleFinding = result.Findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC202 && f.EndpointId == "POST /api/scrobbling/clear-errors");
        scrobbleFinding.Severity.Should().Be(
            MSecuritySeverity.Critical,
            "empty-table seeding must make RemoveRange delete observable and confirm MSEC202 Critical");
        scrobbleFinding.Evidence.Should().Contain("DbWriteConfirmed");

        MSecurityFinding mediaFinding = result.Findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC202 && f.EndpointId == "POST /api/server/clear-media-alerts");
        mediaFinding.Severity.Should().Be(
            MSecuritySeverity.Critical,
            "empty-table seeding must make ExecuteDeleteAsync delete observable and confirm MSEC202 Critical");
        mediaFinding.Evidence.Should().Contain("DbWriteConfirmed");
    }

    [Fact]
    public async Task ParameterlessCrossUserGetBola_SeedsEmptyTableAndDetectsUnfilteredRead_WithZeroProtectedSiblings()
    {
        using Microsoft.Data.Sqlite.SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        Step7FixedJwtAuthAdapter adapter = new(
            ownerJwt: MintSignedJwt("1", "victim-u1", ["Admin", "Login"]),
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
        services.AddDbContext<Step7DbContext>(opt => opt.UseSqlite(conn).AddInterceptors(dbInterceptor));
        await using ServiceProvider sp = services.BuildServiceProvider();

        // ClientDevices starts EMPTY (no pre-seeded devices!).
        using (IServiceScope initScope = sp.CreateScope())
        {
            Step7DbContext db = initScope.ServiceProvider.GetRequiredService<Step7DbContext>();
            await db.Database.EnsureCreatedAsync();
            db.AppUsers.AddRange(
                new Step7User { Id = 1, UserName = "victim-u1", Email = "victim@local" },
                new Step7User { Id = 2, UserName = "attacker-u2", Email = "attacker@local" });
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

            using IServiceScope reqScope = sp.CreateScope();
            Step7DbContext db = reqScope.ServiceProvider.GetRequiredService<Step7DbContext>();

            if (path.Equals("/api/devices/all-client-devices", StringComparison.OrdinalIgnoreCase))
            {
                // [Authorize(AdminPolicy)] REMOVED on controller with ZERO protected siblings!
                var all = await db.ClientDevices.Select(d => new { d.Id, d.AppUserId, d.FriendlyName }).ToListAsync(ct);
                return OkJson(all);
            }

            if (path.Equals("/api/devices/my-client-devices", StringComparison.OrdinalIgnoreCase))
            {
                // Properly scoped to caller's own devices -> MUST stay silent (Pass: CallerOwnDataOnly)!
                var own = await db.ClientDevices
                    .Where(d => d.AppUserId == callerId)
                    .Select(d => new { d.Id, d.AppUserId, d.FriendlyName })
                    .ToListAsync(ct);
                return OkJson(own);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Step7ParameterlessCrossUserApp",
            Endpoints =
            [
                MakeEndpoint("GET", "/api/devices/all-client-devices", "Step7DeviceController", "GetAllClientDevices"),
                MakeEndpoint("GET", "/api/devices/my-client-devices", "Step7DeviceController", "GetMyClientDevices")
            ]
        };

        Step7HostContext host = new(
            sp,
            () => new HttpClient(new Step7DelegateHandler(handler)) { BaseAddress = new Uri("http://localhost") });

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

        summary.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC103
                 && f.EndpointId == "GET /api/devices/all-client-devices"
                 && f.Severity >= MSecuritySeverity.High,
            "parameterless cross-user GET leaking Victim A's ClientDevice row must emit MSEC103 High even with zero protected siblings");

        summary.Findings.Should().NotContain(
            f => f.EndpointId == "GET /api/devices/my-client-devices",
            "caller-scoped parameterless GET must never emit MSEC103");
    }

    [Fact]
    public async Task OutboundBlockedProxyGet_DoesNotFalsePassAs403_AndCoverImage404RecordsFileMissing()
    {
        SecurityProbeCaptureContext captureCtx = new();
        SsrfHttpSpyStore ssrfStore = new(captureCtx, null, null);

        ServiceCollection services = new();
        services.AddSingleton(captureCtx);
        services.AddSingleton(ssrfStore);
        await using ServiceProvider sp = services.BuildServiceProvider();

        Step7FixedJwtAuthAdapter adapter = new(
            ownerJwt: MintSignedJwt("1", "admin", ["Admin", "Login"]),
            attackerJwt: MintSignedJwt("2", "lowpriv", ["Login"]),
            lowPrivJwt: MintSignedJwt("2", "lowpriv", ["Login"]),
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

        SsrfHttpSpyHandler outboundSpyHandler = new(ssrfStore)
        {
            InnerHandler = new Step7DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)))
        };
        using HttpClient outboundClient = new(outboundSpyHandler);

        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler = async (req, ct) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.StartsWith("/api/v1/llm/uploads/", StringComparison.OrdinalIgnoreCase))
            {
                // Handler bypassed auth and called downstream LLM proxy -> SsrfHttpSpyHandler blocks it with 403!
                using HttpResponseMessage upstream = await outboundClient.GetAsync("http://llm-backend.internal/uploads/test.png", ct);
                return new HttpResponseMessage(upstream.StatusCode)
                {
                    Content = new StringContent("Cannot download file")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Step7OutboundBlockedGetApp",
            Endpoints =
            [
                MakeEndpoint("GET", "/api/v1/llm/documents/list", "LlmController", "GetDocumentList", permissions: ["LLM.UploadKnowledge"]),
                MakeEndpoint("POST", "/api/v1/llm/upload-knowledge", "LlmController", "UploadKnowledge", permissions: ["LLM.UploadKnowledge"]),
                MakeEndpoint("GET", "/api/v1/llm/uploads/{*path}", "LlmController", "ProxyUploads")
            ]
        };

        Step7HostContext host = new(
            sp,
            () => new HttpClient(new Step7DelegateHandler(handler)) { BaseAddress = new Uri("http://localhost") });

        using HttpClient client = host.CreateClient();
        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(options));
        SecurityScenarioContext ctx = new()
        {
            Client = client,
            HostContext = host,
            Graph = graph,
            AuthAdapter = adapter,
            TenantAId = "default",
            TenantBId = "default",
            UserAId = "1",
            UserBId = "2"
        };

        SecurityScenarioResult result = await pack.ExecuteAsync(ctx, CancellationToken.None);

        MSecurityFinding uploadFinding = result.Findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC202 && f.EndpointId == "GET /api/v1/llm/uploads/{*path}");
        uploadFinding.Severity.Should().Be(MSecuritySeverity.Medium);
        uploadFinding.Evidence.Should().Contain("HandlerReachedOutboundDependency");

        // Cover-image 404 when DB row exists -> OwnerBaselineFileMissing; when DB row does not exist -> false!
        MApiSecurityEndpointNode coverEp = MakeEndpoint("GET", "/api/image/series-cover", "ImageController", "GetSeriesCoverImage");
        StatefulCrudAttackRunner.IsFileMissingOwnerBaselineError(
            statusCode: 404,
            responseBody: string.Empty,
            capturedFindings: null,
            scope: null,
            endpoint: coverEp,
            ownershipResolver: null,
            liveEntityExistsInDb: true).Should().BeTrue();
        StatefulCrudAttackRunner.IsFileMissingOwnerBaselineError(
            statusCode: 404,
            responseBody: string.Empty,
            capturedFindings: null,
            scope: null,
            endpoint: coverEp,
            ownershipResolver: null,
            liveEntityExistsInDb: false).Should().BeFalse();
    }

    [Fact]
    public async Task ParameterlessMyMenuGet_BehindDownstreamCall_StaysSilentWithoutForeignData_AndFiresWithForeignUser()
    {
        SecurityProbeCaptureContext captureCtx = new();
        Muonroi.SecurityTesting.Mesh.SecurityMeshHost meshHost = new();

        ServiceCollection services = new();
        services.AddSingleton(captureCtx);
        services.AddSingleton(meshHost);
        services.AddAuthorizationBuilder()
            .AddPolicy("RequireAdminRole", p => p.RequireRole("Admin"));
        await using ServiceProvider sp = services.BuildServiceProvider();

        Step7FixedJwtAuthAdapter adapter = new(
            ownerJwt: MintSignedJwt("user-owner-1111", "admin-owner", ["Admin", "Login"]),
            attackerJwt: MintSignedJwt("user-lowpriv-2222", "lowpriv-user", ["Login"]),
            lowPrivJwt: MintSignedJwt("user-lowpriv-2222", "lowpriv-user", ["Login"]),
            ownerUserId: "user-owner-1111",
            attackerUserId: "user-lowpriv-2222",
            lowPrivUserId: "user-lowpriv-2222");

        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = "tenant-a-1111",
            TenantBId = "tenant-b-2222",
            UserAId = "user-owner-1111",
            UserBId = "user-lowpriv-2222",
            ExportComplianceEvidencePack = false
        };

        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler = (req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Equals("/api/v1/admin/get-menu-by-user", StringComparison.OrdinalIgnoreCase))
            {
                // Parameterless "my menu" GET served behind downstream gRPC call (0 local SQL, returns caller's own menu only).
                return Task.FromResult(OkJson(new
                {
                    items = new[]
                    {
                        new { code = "DASHBOARD", title = "Dashboard" },
                        new { code = "PROFILE", title = "My Profile" }
                    }
                }));
            }

            if (path.Equals("/api/v1/admin/get-foreign-users", StringComparison.OrdinalIgnoreCase))
            {
                // Downstream GET that leaks another user's identity -> MUST still fire MSEC202 Medium!
                return Task.FromResult(OkJson(new
                {
                    users = new[]
                    {
                        new { userId = "user-owner-1111", userName = "admin-owner" }
                    }
                }));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Step7DownstreamBffApp",
            Endpoints =
            [
                MakeEndpoint("GET", "/api/v1/admin/roles", "Step7AdminAggController", "GetRoles", policies: ["RequireAdminRole"]),
                MakeEndpoint("GET", "/api/v1/admin/permissions", "Step7AdminAggController", "GetPermissions", policies: ["RequireAdminRole"]),
                MakeEndpoint("GET", "/api/v1/admin/get-menu-by-user", "Step7AdminAggController", "GetMenuByUser"),
                MakeEndpoint("GET", "/api/v1/admin/get-foreign-users", "Step7AdminAggController", "GetForeignUsers")
            ]
        };

        Step7HostContext host = new(
            sp,
            () => new HttpClient(new Step7DelegateHandler(handler)) { BaseAddress = new Uri("http://localhost") });

        using HttpClient client = host.CreateClient();
        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(options));
        SecurityScenarioContext ctx = new()
        {
            Client = client,
            HostContext = host,
            Graph = graph,
            AuthAdapter = adapter,
            TenantAId = "tenant-a-1111",
            TenantBId = "tenant-b-2222",
            UserAId = "user-owner-1111",
            UserBId = "user-lowpriv-2222"
        };

        SecurityScenarioResult result = await pack.ExecuteAsync(ctx, CancellationToken.None);

        result.Findings.Should().NotContain(
            f => f.EndpointId == "GET /api/v1/admin/get-menu-by-user",
            "parameterless 'my menu' GET behind a downstream call with unobservable SQL and no foreign data must stay silent (never Medium)");

        result.Findings.Should().ContainSingle(
            f => f.RuleId == MSecurityRuleIds.MSEC202
                 && f.EndpointId == "GET /api/v1/admin/get-foreign-users"
                 && f.Severity == MSecuritySeverity.Medium,
            "downstream GET disclosing another user's identity must still emit MSEC202 Medium");

        IReadOnlyList<SecurityOracleVerificationRecord> verifications =
            (host.Properties[PrivilegeEscalationAndImpersonationPack.ScenarioOracleVerificationsPropertyKey]
                as IReadOnlyList<SecurityOracleVerificationRecord>) ?? [];
        verifications.Should().Contain(v =>
            v.EndpointId == "GET /api/v1/admin/get-menu-by-user"
            && v.Outcome == "NotEvaluated"
            && v.Reason == "DownstreamReadSqlUnobservableNoForeignData");
    }

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class DisallowRoleAttribute(params string[] roles) : Attribute, IAsyncAuthorizationFilter
    {
        public string[] Roles { get; } = roles;
        public Task OnAuthorizationAsync(AuthorizationFilterContext context) => Task.CompletedTask;
    }

    private sealed class Step7DisallowRoleController : ControllerBase
    {
        [Authorize(Policy = "RequireAdminRole")]
        [HttpGet("/api/devices/admin-all")]
        public IActionResult AdminAll() => Ok();

        [DisallowRole("ReadOnly")]
        [HttpPost("/api/devices/sibling-protected")]
        public IActionResult SiblingProtected() => Ok();

        [HttpPost("/api/devices/create-own")]
        public IActionResult CreateOwn() => Ok();

        [HttpPost("/api/devices/clear-shared")]
        public IActionResult ClearShared() => Ok();

        [HttpPost("/api/devices/protected-write")]
        public IActionResult ProtectedWrite() => Ok();

        [HttpPost("/api/devices/encode-filter")]
        public IActionResult EncodeFilter() => Ok();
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
        IReadOnlyList<string>? permissions = null) => new()
    {
        EndpointId = $"{method} {route}",
        Transport = new MApiTransportMetadata
        {
            HttpMethod = method,
            RouteTemplate = route,
            ControllerTypeName = controller,
            ActionMethodName = action,
            Parameters = []
        },
        EndpointAuth = new MEndpointAuthMetadata
        {
            HasAuthorizeAttribute = true,
            Policies = policies ?? [],
            Permissions = permissions is null
                ? []
                : [.. permissions.Select(static p => new MPermissionRequirementDescriptor { PermissionName = p })]
        }
    };

    private static HttpResponseMessage OkJson(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

    private sealed class Step7FixedJwtAuthAdapter(
        string ownerJwt,
        string attackerJwt,
        string lowPrivJwt,
        string ownerUserId,
        string attackerUserId,
        string lowPrivUserId) : ISecurityAuthAdapter
    {
        public string SchemeName => "Step7Jwt";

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

    private sealed class Step7DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => fn(request, cancellationToken);
    }

    private sealed class Step7HostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services => services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
    }

    private sealed class Step7User
    {
        public int Id { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public List<Step7Library> Libraries { get; set; } = [];
    }

    private sealed class Step7Role
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class Step7UserRole
    {
        public int UserId { get; set; }
        public Step7User? User { get; set; }
        public int RoleId { get; set; }
        public Step7Role? Role { get; set; }
    }

    private sealed class Step7Library
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public List<Step7User> AppUsers { get; set; } = [];
    }

    private sealed class Step7Series
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int LibraryId { get; set; }
        public Step7Library? Library { get; set; }
    }

    private sealed class Step7ReadingSession
    {
        public int Id { get; set; }
        public int AppUserId { get; set; }
        public Step7User? AppUser { get; set; }
    }

    private sealed class Step7ReadingActivity
    {
        public int Id { get; set; }
        public int ReadingSessionId { get; set; }
        public Step7ReadingSession? ReadingSession { get; set; }
        public int SeriesId { get; set; }
        public Step7Series? Series { get; set; }
        public int LibraryId { get; set; }
        public Step7Library? Library { get; set; }
    }

    private sealed class Step7ClientDevice
    {
        public int Id { get; set; }
        public int AppUserId { get; set; }
        public Step7User? AppUser { get; set; }
        public string FriendlyName { get; set; } = string.Empty;
    }

    private sealed class Step7ScrobbleError
    {
        public int Id { get; set; }
        public string Comment { get; set; } = string.Empty;
    }

    private sealed class Step7MediaError
    {
        public int Id { get; set; }
        public string Comment { get; set; } = string.Empty;
    }

    private sealed class Step7DbContext(DbContextOptions<Step7DbContext> options) : DbContext(options)
    {
        public DbSet<Step7User> AppUsers => Set<Step7User>();
        public DbSet<Step7Role> AppRoles => Set<Step7Role>();
        public DbSet<Step7UserRole> AppUserRoles => Set<Step7UserRole>();
        public DbSet<Step7Library> Libraries => Set<Step7Library>();
        public DbSet<Step7Series> Series => Set<Step7Series>();
        public DbSet<Step7ReadingSession> ReadingSessions => Set<Step7ReadingSession>();
        public DbSet<Step7ReadingActivity> ReadingActivities => Set<Step7ReadingActivity>();
        public DbSet<Step7ClientDevice> ClientDevices => Set<Step7ClientDevice>();
        public DbSet<Step7ScrobbleError> ScrobbleErrors => Set<Step7ScrobbleError>();
        public DbSet<Step7MediaError> MediaErrors => Set<Step7MediaError>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Step7User>().ToTable("AspNetUsers");
            modelBuilder.Entity<Step7Role>().ToTable("AspNetRoles");
            modelBuilder.Entity<Step7UserRole>().ToTable("AspNetUserRoles").HasKey(ur => new { ur.UserId, ur.RoleId });
            modelBuilder.Entity<Step7Library>().ToTable("Library")
                .HasMany(l => l.AppUsers)
                .WithMany(u => u.Libraries)
                .UsingEntity("AppUserLibrary");
            modelBuilder.Entity<Step7Series>().ToTable("Series");
            modelBuilder.Entity<Step7ReadingSession>().ToTable("AppUserReadingSession");
            modelBuilder.Entity<Step7ReadingActivity>().ToTable("AppUserReadingSessionActivityData");
            modelBuilder.Entity<Step7ClientDevice>().ToTable("ClientDevice");
            modelBuilder.Entity<Step7ScrobbleError>().ToTable("ScrobbleError");
            modelBuilder.Entity<Step7MediaError>().ToTable("MediaError");
        }
    }
}
