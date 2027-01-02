using System.IO.Compression;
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
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Aspect 2 — Step 4 end-to-end tests for:
/// 1. EF Core <see cref="IModel"/> user-resource membership join discovery (including implicit many-to-many
///    <c>AppUserLibrary</c>) and descendant chain discovery (<c>Library -&gt; Series -&gt; Volume -&gt; Chapter</c>);
/// 2. Model-driven "seed with a difference" (populates empty victim-only membership chains and private rows in
///    empty user-owned tables such as <c>ReadingListItem</c>, <c>AppUserCollection</c>, <c>AppUserBookmark</c>);
/// 3. Membership-scoped and newly-seeded direct-ownership BOLA detection (<c>MSEC103</c>) with zero false positives
///    on patched membership checks and truly unowned tables (<c>SiteTheme</c>).
/// </summary>
public sealed class Aspect2Step4MembershipAndSeedTests
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public async Task Step4_EmptyDbWithOnlyTwoUsers_SeedsVictimOnlyMembershipAndPrivateUserRows_CatchesMembershipAndDirectBola_ZeroFpOnPatchedAndUnowned()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"msec_step4_{Guid.NewGuid():N}.db");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            Step4AuthAdapter adapter = new(victimUserId: "101", attackerUserId: "202");
            EnterpriseSecurityAuditOptions options = new()
            {
                AuthAdapter = adapter,
                AuditProfile = SecurityAuditProfile.SingleTenant,
                TenantAId = "default",
                TenantBId = "default",
                UserAId = "101",
                UserBId = "202",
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
            services.AddDbContext<Step4MembershipDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(dbInterceptor));
            await using ServiceProvider sp = services.BuildServiceProvider();

            // Seed ONLY 2 users and 1 unowned SiteTheme. Every single membership & user-owned table starts EMPTY (0 rows)!
            await using (AsyncServiceScope initScope = sp.CreateAsyncScope())
            {
                Step4MembershipDbContext db = initScope.ServiceProvider.GetRequiredService<Step4MembershipDbContext>();
                await db.Database.EnsureCreatedAsync();

                db.AppUsers.AddRange(
                    new Step4User { Id = 101, UserName = "victim-member", Email = "victim@step4.test", PasswordHash = "hv" },
                    new Step4User { Id = 202, UserName = "attacker-outsider", Email = "attacker@step4.test", PasswordHash = "ha" });
                db.SiteThemes.Add(new Step4SiteTheme { Id = 900, Name = "Global Shared Theme" });
                await db.SaveChangesAsync();
            }

            Step4HostContext host = new(sp, () => new HttpClient(new Step4DelegateHandler(async (req, ct) =>
            {
                if (!TryGetCallerId(req, out int callerId))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                using IServiceScope reqScope = sp.CreateScope();
                Step4MembershipDbContext db = reqScope.ServiceProvider.GetRequiredService<Step4MembershipDbContext>();
                string path = req.RequestUri?.AbsolutePath ?? string.Empty;
                Dictionary<string, string> query = ParseQuery(req.RequestUri?.Query);
                string method = req.Method.Method.ToUpperInvariant();
                string reqBody = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct);

                // 1. Vulnerable membership-scoped Series GET (no AppUserLibrary membership check!)
                if (method == "GET" && path.StartsWith("/api/series/", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(path["/api/series/".Length..], out int seriesId))
                    {
                        Step4Series? s = await db.Series.FirstOrDefaultAsync(x => x.Id == seriesId, ct);
                        return s is null ? NotFoundJson() : OkJson(new { s.Id, s.Name, s.LibraryId });
                    }
                }

                // 2. Vulnerable depth-3 membership-scoped Chapter GET (no Library membership check!)
                if (method == "GET" && path.StartsWith("/api/chapter/", StringComparison.OrdinalIgnoreCase)
                    && !path.StartsWith("/api/chapter/safe/", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(path["/api/chapter/".Length..], out int chId))
                    {
                        Step4Chapter? ch = await db.Chapters.FirstOrDefaultAsync(x => x.Id == chId, ct);
                        return ch is null ? NotFoundJson() : OkJson(new { ch.Id, ch.Title, ch.VolumeId });
                    }
                }

                // 3. SAFE patched membership-scoped Chapter GET (verifies caller is member of Chapter -> Volume -> Series -> Library!)
                if (method == "GET" && path.StartsWith("/api/chapter/safe/", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(path["/api/chapter/safe/".Length..], out int chId))
                    {
                        Step4Chapter? ch = await db.Chapters
                            .Include(c => c.Volume)
                            .ThenInclude(v => v!.Series)
                            .ThenInclude(s => s!.Library)
                            .ThenInclude(l => l!.AppUsers)
                            .FirstOrDefaultAsync(x => x.Id == chId, ct);
                        if (ch is null)
                        {
                            return NotFoundJson();
                        }

                        bool isMember = ch.Volume?.Series?.Library?.AppUsers.Any(u => u.Id == callerId) == true;
                        if (!isMember)
                        {
                            return new HttpResponseMessage(HttpStatusCode.Forbidden);
                        }

                        return OkJson(new { ch.Id, ch.Title, ch.VolumeId });
                    }
                }

                // 4. Vulnerable ReadingList/items GET (previously empty -> Step 4 auto-seeds ReadingList + ReadingListItem!)
                if (method == "GET" && path.Equals("/api/readinglist/items", StringComparison.OrdinalIgnoreCase))
                {
                    if (query.TryGetValue("readingListId", out string? rlStr) && int.TryParse(rlStr, out int rlId))
                    {
                        Step4ReadingList? rl = await db.ReadingLists.FirstOrDefaultAsync(r => r.Id == rlId, ct);
                        List<Step4ReadingListItem> items = await db.ReadingListItems.Where(i => i.ReadingListId == rlId).ToListAsync(ct);
                        return rl is null || items.Count == 0
                            ? OkJson(Array.Empty<object>())
                            : OkJson(new { rl.Id, rl.Title, Items = items.Select(i => new { i.Id, i.ChapterId, i.SeriesId }) });
                    }
                }

                // 5. Vulnerable POST /api/collection/update-series { collectionId, seriesIds } (no owner check!)
                if (method == "POST" && path.Equals("/api/collection/update-series", StringComparison.OrdinalIgnoreCase))
                {
                    UpdateCollectionSeriesDto? dto = JsonSerializer.Deserialize<UpdateCollectionSeriesDto>(reqBody, JsonOpts);
                    if (dto is not null && dto.SeriesIds.Count > 0)
                    {
                        Step4Collection? col = await db.Collections.FirstOrDefaultAsync(c => c.Id == dto.CollectionId, ct);
                        if (col is null)
                        {
                            return NotFoundJson();
                        }

                        col.Title = $"{col.Title}-updated-{dto.SeriesIds[0]}";
                        await db.SaveChangesAsync(ct);
                        return OkJson(new { col.Id, col.Title });
                    }
                }

                // 6. Vulnerable GET /api/bookmark?bookmarkId= (previously empty -> Step 4 auto-seeds AppUserBookmark!)
                if (method == "GET" && path.Equals("/api/bookmark", StringComparison.OrdinalIgnoreCase))
                {
                    if (query.TryGetValue("bookmarkId", out string? bStr) && int.TryParse(bStr, out int bId))
                    {
                        Step4Bookmark? bm = await db.Bookmarks.FirstOrDefaultAsync(b => b.Id == bId, ct);
                        return bm is null ? NotFoundJson() : OkJson(new { bm.Id, bm.FileName, bm.SeriesId, bm.ChapterId });
                    }
                }

                // 7. SAFE Unowned catalog GET /api/theme?themeId=
                if (method == "GET" && path.Equals("/api/theme", StringComparison.OrdinalIgnoreCase))
                {
                    if (query.TryGetValue("themeId", out string? tStr) && int.TryParse(tStr, out int tId))
                    {
                        Step4SiteTheme? th = await db.SiteThemes.FirstOrDefaultAsync(t => t.Id == tId, ct);
                        return th is null ? NotFoundJson() : OkJson(new { th.Id, th.Name });
                    }
                }

                return NotFoundJson();
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "Step4MembershipAndSeedApp",
                Endpoints =
                [
                    MakeEndpoint("GET", "/api/series/{seriesId}", "SeriesController", "GetSeries",
                        parameters: [new MApiParameterDescriptor { Name = "seriesId", Source = "Route", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("GET", "/api/chapter/{chapterId}", "ChapterController", "GetChapter",
                        parameters: [new MApiParameterDescriptor { Name = "chapterId", Source = "Route", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("GET", "/api/chapter/safe/{chapterId}", "ChapterController", "GetChapterSafe",
                        parameters: [new MApiParameterDescriptor { Name = "chapterId", Source = "Route", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("GET", "/api/readinglist/items", "ReadingListController", "GetItems",
                        parameters: [new MApiParameterDescriptor { Name = "readingListId", Source = "Query", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("POST", "/api/collection/update-series", "CollectionController", "UpdateSeries",
                        requestBodyType: typeof(UpdateCollectionSeriesDto)),
                    MakeEndpoint("GET", "/api/bookmark", "BookmarkController", "GetBookmark",
                        parameters: [new MApiParameterDescriptor { Name = "bookmarkId", Source = "Query", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("GET", "/api/theme", "ThemeController", "GetTheme",
                        parameters: [new MApiParameterDescriptor { Name = "themeId", Source = "Query", TypeName = typeof(int).FullName! }])
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            // Verify Step 4 seeded victim-only membership + private direct rows automatically.
            await using (AsyncServiceScope verifyScope = sp.CreateAsyncScope())
            {
                Step4MembershipDbContext db = verifyScope.ServiceProvider.GetRequiredService<Step4MembershipDbContext>();
                (await db.Libraries.Include(l => l.AppUsers).CountAsync(l => l.AppUsers.Any(u => u.Id == 101) && l.AppUsers.All(u => u.Id != 202)))
                    .Should().BeGreaterThanOrEqualTo(1, "Step 4 must seed a victim-only Library in AppUserLibrary");
                (await db.Chapters.CountAsync()).Should().BeGreaterThanOrEqualTo(1);
                (await db.ReadingListItems.CountAsync()).Should().BeGreaterThanOrEqualTo(1);
                (await db.Collections.CountAsync()).Should().BeGreaterThanOrEqualTo(1);
                (await db.Bookmarks.CountAsync()).Should().BeGreaterThanOrEqualTo(1);
            }

            List<MSecurityFinding> msec103Criticals = summary.Findings
                .Where(static f => f.RuleId == MSecurityRuleIds.MSEC103 && f.Severity == MSecuritySeverity.Critical)
                .ToList();

            string[] expectedCriticals =
            [
                "GET /api/series/{seriesId}",
                "GET /api/chapter/{chapterId}",
                "GET /api/readinglist/items",
                "POST /api/collection/update-series",
                "GET /api/bookmark"
            ];

            foreach (string ep in expectedCriticals)
            {
                msec103Criticals.Should().Contain(
                    f => f.EndpointId == ep,
                    $"Step 4 must detect MSEC103 Critical on '{ep}' after auto-seeding victim-only membership & private rows");
            }

            // Patched membership endpoint -> Pass, zero findings.
            summary.Findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "GET /api/chapter/safe/{chapterId}");
            summary.OracleVerifications.Should().Contain(v =>
                v.RuleId == MSecurityRuleIds.MSEC103
                && v.EndpointId == "GET /api/chapter/safe/{chapterId}"
                && v.Outcome == "Pass");

            // Truly unowned SiteTheme -> zero MSEC103 findings.
            summary.Findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "GET /api/theme");
        }
        finally
        {
            try
            {
                if (File.Exists(dbPath))
                {
                    File.Delete(dbPath);
                }
            }
            catch (IOException)
            {
                // Best-effort temp file cleanup on Windows.
            }
        }
    }

    [Fact]
    public async Task Step4_Point1_UnrelatedTagListEndpointCannotCorroboratePrivacy_AndPoint2_NestedDtoAndPostDownloadDetected()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"msec_step4_p1p2_{Guid.NewGuid():N}.db");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            Step4AuthAdapter adapter = new(victimUserId: "101", attackerUserId: "202");
            EnterpriseSecurityAuditOptions options = new()
            {
                AuthAdapter = adapter,
                AuditProfile = SecurityAuditProfile.SingleTenant,
                TenantAId = "default",
                TenantBId = "default",
                UserAId = "101",
                UserBId = "202",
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
            services.AddDbContext<Step4MembershipDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(dbInterceptor));
            await using ServiceProvider sp = services.BuildServiceProvider();

            // Seed 2 users + 1 promoted Victim ReadingList (IsPromoted=true) + 1 Attacker ReadingList (IsPromoted=false).
            // All other tables (Library/Series/Volume/Chapter/Collection/Bookmark) start EMPTY so Step 4 seeds them!
            await using (AsyncServiceScope initScope = sp.CreateAsyncScope())
            {
                Step4MembershipDbContext db = initScope.ServiceProvider.GetRequiredService<Step4MembershipDbContext>();
                await db.Database.EnsureCreatedAsync();

                db.AppUsers.AddRange(
                    new Step4User { Id = 101, UserName = "victim-p1", Email = "victim@p1.test", PasswordHash = "hv" },
                    new Step4User { Id = 202, UserName = "attacker-p1", Email = "attacker@p1.test", PasswordHash = "ha" });
                db.ReadingLists.AddRange(
                    new Step4ReadingList { Id = 510, Title = "Victim Promoted Reading List", IsPromoted = true, AppUserId = 101 },
                    new Step4ReadingList { Id = 520, Title = "Attacker Own Reading List", IsPromoted = false, AppUserId = 202 });
                await db.SaveChangesAsync();
            }

            Step4HostContext host = new(sp, () => new HttpClient(new Step4DelegateHandler(async (req, ct) =>
            {
                if (!TryGetCallerId(req, out _))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                using IServiceScope reqScope = sp.CreateScope();
                Step4MembershipDbContext db = reqScope.ServiceProvider.GetRequiredService<Step4MembershipDbContext>();
                string path = req.RequestUri?.AbsolutePath ?? string.Empty;
                string method = req.Method.Method.ToUpperInvariant();
                string reqBody = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct);

                // Point 1A: Unrelated list endpoint touching ReadingList table to return tags (NOT ReadingList rows!).
                if (method == "GET" && path.Equals("/api/metadata/readinglist-tags", StringComparison.OrdinalIgnoreCase))
                {
                    _ = await db.ReadingLists.Select(r => r.Id).ToListAsync(ct);
                    return OkJson(new[] { "action", "sci-fi" });
                }

                // Point 1B: ReadingList detail returning Victim's promoted row (IsPromoted=true).
                if (method == "GET" && path.StartsWith("/api/readinglist/", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(path["/api/readinglist/".Length..], out int rlId))
                    {
                        Step4ReadingList? rl = await db.ReadingLists.FirstOrDefaultAsync(r => r.Id == rlId, ct);
                        return rl is null ? NotFoundJson() : OkJson(new { rl.Id, rl.Title, rl.IsPromoted });
                    }
                }

                // Point 2A: Nested DTO Tag.Id + SeriesIdsToRemove (GHSA-8qw5 shape).
                if (method == "POST" && path.Equals("/api/collection/update-series", StringComparison.OrdinalIgnoreCase))
                {
                    UpdateSeriesForNestedTagDto? dto = JsonSerializer.Deserialize<UpdateSeriesForNestedTagDto>(reqBody, JsonOpts);
                    if (dto?.Tag is not null && dto.SeriesIdsToRemove.Count > 0)
                    {
                        Step4Collection? col = await db.Collections.FirstOrDefaultAsync(c => c.Id == dto.Tag.Id, ct);
                        if (col is null)
                        {
                            return NotFoundJson();
                        }

                        col.Title = $"{col.Title}-removed-{dto.SeriesIdsToRemove[0]}";
                        await db.SaveChangesAsync(ct);
                        return OkJson(new { col.Id, col.Title });
                    }
                }

                // Point 2B: Nested DTO Bookmarks[].Id + binary ZIP download POST-Read (GHSA-x67v shape).
                if (method == "POST" && path.Equals("/api/download/bookmarks", StringComparison.OrdinalIgnoreCase))
                {
                    DownloadBookmarksDto? dto = JsonSerializer.Deserialize<DownloadBookmarksDto>(reqBody, JsonOpts);
                    if (dto?.Bookmarks is { Count: > 0 })
                    {
                        int targetBmId = dto.Bookmarks[0].Id;
                        Step4Bookmark? bm = await db.Bookmarks.FirstOrDefaultAsync(b => b.Id == targetBmId, ct);
                        if (bm is null)
                        {
                            return NotFoundJson();
                        }

                        HttpResponseMessage zipResp = new(HttpStatusCode.OK)
                        {
                            Content = new ByteArrayContent(Encoding.UTF8.GetBytes($"PK-FAKE-ZIP-CONTENT-FOR-BOOKMARK-{bm.Id}-{bm.FileName}"))
                        };
                        zipResp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
                        return zipResp;
                    }
                }

                // Point 2C: Bulk chapter size POST-Read returning integer byte count (High, NOT Critical!).
                if (method == "POST" && path.Equals("/api/download/bulk-chapter-size", StringComparison.OrdinalIgnoreCase))
                {
                    List<int>? chIds = JsonSerializer.Deserialize<List<int>>(reqBody, JsonOpts);
                    if (chIds is { Count: > 0 })
                    {
                        List<Step4Chapter> chapters = await db.Chapters.Where(c => chIds.Contains(c.Id)).ToListAsync(ct);
                        return chapters.Count == 0 ? NotFoundJson() : OkJson(chapters.Count * 2048);
                    }
                }

                return NotFoundJson();
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "Step4Point1AndPoint2App",
                Endpoints =
                [
                    MakeEndpoint("GET", "/api/metadata/readinglist-tags", "MetadataController", "GetReadingListTags"),
                    MakeEndpoint("GET", "/api/readinglist/{readingListId}", "ReadingListController", "GetReadingList",
                        parameters: [new MApiParameterDescriptor { Name = "readingListId", Source = "Route", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("POST", "/api/collection/update-series", "CollectionController", "UpdateSeriesForTag",
                        requestBodyType: typeof(UpdateSeriesForNestedTagDto)),
                    MakeEndpoint("POST", "/api/download/bookmarks", "DownloadController", "DownloadBookmarks",
                        requestBodyType: typeof(DownloadBookmarksDto)),
                    MakeEndpoint("POST", "/api/download/bulk-chapter-size", "DownloadController", "GetBulkChapterSize",
                        requestBodyType: typeof(List<int>))
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            // Point 1: Unrelated tag list MUST NOT promote ReadingList (IsPromoted=true) above Medium!
            MSecurityFinding readingListFinding = summary.Findings.Single(f =>
                f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "GET /api/readinglist/{readingListId}");
            readingListFinding.Severity.Should().Be(
                MSecuritySeverity.Medium,
                "unrelated GET /api/metadata/readinglist-tags returns tags, not ReadingList rows, so truthy IsPromoted must stay Medium");
            readingListFinding.Evidence.Should().NotContain("ExcludedFromAttackerList");

            // Point 2A: Nested Tag.Id + SeriesIdsToRemove -> Critical!
            summary.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC103
                && f.Severity == MSecuritySeverity.Critical
                && f.EndpointId == "POST /api/collection/update-series");

            // Point 2B: Nested Bookmarks[].Id + ZIP POST-Read -> Critical!
            summary.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC103
                && f.Severity == MSecuritySeverity.Critical
                && f.EndpointId == "POST /api/download/bookmarks");

            // Point 2C: Bulk chapter size POST-Read (integer count only) -> High (NOT Critical)!
            summary.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC103
                && f.Severity == MSecuritySeverity.High
                && f.EndpointId == "POST /api/download/bulk-chapter-size");
            summary.Findings.Should().NotContain(f =>
                f.RuleId == MSecurityRuleIds.MSEC103
                && f.Severity == MSecuritySeverity.Critical
                && f.EndpointId == "POST /api/download/bulk-chapter-size");
        }
        finally
        {
            try
            {
                if (File.Exists(dbPath))
                {
                    File.Delete(dbPath);
                }
            }
            catch (IOException)
            {
                // Best-effort temp file cleanup on Windows.
            }
        }
    }

    private static MApiSecurityEndpointNode MakeEndpoint(
        string httpMethod,
        string routeTemplate,
        string controllerTypeName,
        string actionMethodName,
        IReadOnlyList<MApiParameterDescriptor>? parameters = null,
        Type? requestBodyType = null) => new()
    {
        EndpointId = $"{httpMethod.ToUpperInvariant()} {routeTemplate}",
        Transport = new MApiTransportMetadata
        {
            HttpMethod = httpMethod.ToUpperInvariant(),
            RouteTemplate = routeTemplate,
            ControllerTypeName = controllerTypeName,
            ActionMethodName = actionMethodName,
            Parameters = parameters?.ToList() ?? [],
            RequestBodyTypeName = requestBodyType?.AssemblyQualifiedName
        },
        EndpointAuth = new MEndpointAuthMetadata
        {
            HasAuthorizeAttribute = true,
            RequiresTenantIsolation = false,
            IsOwnerScoped = false
        }
    };

    private static bool TryGetCallerId(HttpRequestMessage req, out int callerId)
    {
        callerId = 0;
        if (req.Headers.TryGetValues("X-User-Id", out IEnumerable<string>? vals))
        {
            return int.TryParse(vals.FirstOrDefault(), out callerId);
        }

        return false;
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

    private static HttpResponseMessage NotFoundJson() => new(HttpStatusCode.NotFound)
    {
        Content = new StringContent("{\"error\":\"NotFound\"}", Encoding.UTF8, "application/json")
    };

    public sealed class UpdateCollectionSeriesDto
    {
        public int CollectionId { get; set; }

        public List<int> SeriesIds { get; set; } = [];
    }

    public sealed class NestedCollectionTagDto
    {
        public int Id { get; set; }

        public string? Title { get; set; }
    }

    public sealed class UpdateSeriesForNestedTagDto
    {
        public NestedCollectionTagDto? Tag { get; set; }

        public List<int> SeriesIdsToRemove { get; set; } = [];
    }

    public sealed class NestedBookmarkItemDto
    {
        public int Id { get; set; }

        public int SeriesId { get; set; }

        public int ChapterId { get; set; }
    }

    public sealed class DownloadBookmarksDto
    {
        public List<NestedBookmarkItemDto> Bookmarks { get; set; } = [];
    }

    private sealed class Step4AuthAdapter(string victimUserId, string attackerUserId) : ISecurityAuthAdapter
    {
        public string SchemeName => "Step4HeaderTest";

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

    private sealed class Step4HostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        public HttpClient CreateClient() => clientFactory();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Step4DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class Step4User
    {
        public int Id { get; set; }

        public string UserName { get; set; } = string.Empty;

        public string Email { get; set; } = string.Empty;

        public string PasswordHash { get; set; } = string.Empty;

        public List<Step4Library> Libraries { get; set; } = [];
    }

    private sealed class Step4Library
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public List<Step4User> AppUsers { get; set; } = [];
    }

    private sealed class Step4Series
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public int LibraryId { get; set; }

        public Step4Library? Library { get; set; }
    }

    private sealed class Step4Volume
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public int SeriesId { get; set; }

        public Step4Series? Series { get; set; }
    }

    private sealed class Step4Chapter
    {
        public int Id { get; set; }

        public string Title { get; set; } = string.Empty;

        public int VolumeId { get; set; }

        public Step4Volume? Volume { get; set; }
    }

    private sealed class Step4ReadingList
    {
        public int Id { get; set; }

        public string Title { get; set; } = string.Empty;

        public bool IsPromoted { get; set; }

        public int AppUserId { get; set; }

        public Step4User? AppUser { get; set; }
    }

    private sealed class Step4ReadingListItem
    {
        public int Id { get; set; }

        public int ReadingListId { get; set; }

        public int SeriesId { get; set; }

        public int VolumeId { get; set; }

        public int ChapterId { get; set; }

        public Step4ReadingList? ReadingList { get; set; }
    }

    private sealed class Step4Collection
    {
        public int Id { get; set; }

        public string Title { get; set; } = string.Empty;

        public bool Promoted { get; set; }

        public int AppUserId { get; set; }

        public Step4User? AppUser { get; set; }
    }

    private sealed class Step4Bookmark
    {
        public int Id { get; set; }

        public string FileName { get; set; } = string.Empty;

        public int SeriesId { get; set; }

        public int ChapterId { get; set; }

        public int AppUserId { get; set; }

        public Step4User? AppUser { get; set; }
    }

    private sealed class Step4SiteTheme
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    private sealed class Step4MembershipDbContext(DbContextOptions<Step4MembershipDbContext> options) : DbContext(options)
    {
        public DbSet<Step4User> AppUsers => Set<Step4User>();

        public DbSet<Step4Library> Libraries => Set<Step4Library>();

        public DbSet<Step4Series> Series => Set<Step4Series>();

        public DbSet<Step4Volume> Volumes => Set<Step4Volume>();

        public DbSet<Step4Chapter> Chapters => Set<Step4Chapter>();

        public DbSet<Step4ReadingList> ReadingLists => Set<Step4ReadingList>();

        public DbSet<Step4ReadingListItem> ReadingListItems => Set<Step4ReadingListItem>();

        public DbSet<Step4Collection> Collections => Set<Step4Collection>();

        public DbSet<Step4Bookmark> Bookmarks => Set<Step4Bookmark>();

        public DbSet<Step4SiteTheme> SiteThemes => Set<Step4SiteTheme>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Step4User>().ToTable("AspNetUsers");
            modelBuilder.Entity<Step4Library>().ToTable("Library")
                .HasMany(l => l.AppUsers)
                .WithMany(u => u.Libraries)
                .UsingEntity(j => j.ToTable("AppUserLibrary"));
            modelBuilder.Entity<Step4Series>().ToTable("Series")
                .HasOne(s => s.Library).WithMany().HasForeignKey(s => s.LibraryId);
            modelBuilder.Entity<Step4Volume>().ToTable("Volume")
                .HasOne(v => v.Series).WithMany().HasForeignKey(v => v.SeriesId);
            modelBuilder.Entity<Step4Chapter>().ToTable("Chapter")
                .HasOne(c => c.Volume).WithMany().HasForeignKey(c => c.VolumeId);
            modelBuilder.Entity<Step4ReadingList>().ToTable("ReadingList")
                .HasOne(r => r.AppUser).WithMany().HasForeignKey(r => r.AppUserId);
            modelBuilder.Entity<Step4ReadingListItem>().ToTable("ReadingListItem")
                .HasOne(i => i.ReadingList).WithMany().HasForeignKey(i => i.ReadingListId);
            modelBuilder.Entity<Step4Collection>().ToTable("AppUserCollection")
                .HasOne(c => c.AppUser).WithMany().HasForeignKey(c => c.AppUserId);
            modelBuilder.Entity<Step4Bookmark>().ToTable("AppUserBookmark")
                .HasOne(b => b.AppUser).WithMany().HasForeignKey(b => b.AppUserId);
            modelBuilder.Entity<Step4SiteTheme>().ToTable("SiteTheme");
        }
    }

    [Fact]
    public async Task Step4b_NestedDtoClrTypeCollision_AttackerContainerSubstitution_OptInSharingBoundaryBypass_AndPatchedPostReadPass()
    {
        using Microsoft.Data.Sqlite.SqliteConnection vulnConn = new("DataSource=:memory:");
        await vulnConn.OpenAsync();
        using Microsoft.Data.Sqlite.SqliteConnection fixedConn = new("DataSource=:memory:");
        await fixedConn.OpenAsync();

        (StatefulCrudAttackRunSummary vulnReport, Step4bDbContext vulnVerifyDb) = await RunStep4bScenarioAsync(vulnConn, patched: false);
        using (vulnVerifyDb)
        {
            // 1. 8qw5 shape: POST /api/Collection/update-series with AppUserCollectionDto Tag + unowned Tag table in EF model -> Critical!
            vulnReport.Findings.Should().Contain(
                f => f.RuleId == MSecurityRuleIds.MSEC103
                     && f.EndpointId == "POST /api/Collection/update-series"
                     && f.Severity == MSecuritySeverity.Critical,
                "nested AppUserCollectionDto Tag must bind via DTO CLR type to AppUserCollection rather than colliding with unowned Tag table");

            // 2. x67v shape: POST /api/Download/bookmarks checks HasAccessToSeries(Bookmarks[0].SeriesId) then runs unfiltered bookmark SQL returning empty ZIP -> High!
            vulnReport.Findings.Should().Contain(
                f => f.RuleId == MSecurityRuleIds.MSEC103
                     && f.EndpointId == "POST /api/Download/bookmarks"
                     && f.Severity >= MSecuritySeverity.High,
                "substituting Attacker B's own accessible SeriesId while keeping Victim A's Bookmark.Id must bypass HasAccessToSeries and catch unfiltered AppUserBookmark fetch");

            // 3. gjx7 shape: GET /api/Annotation/all?chapterId=... reads AppUserPreferences JSON (ShareAnnotations/ViewOtherAnnotations default false) -> High counterfactual!
            vulnReport.Findings.Should().Contain(
                f => f.RuleId == MSecurityRuleIds.MSEC103
                     && f.EndpointId == "GET /api/Annotation/all"
                     && f.Severity == MSecuritySeverity.High
                     && f.Evidence != null
                     && f.Evidence.Contains("Counterfactual=True", StringComparison.Ordinal)
                     && f.Message.Contains("ShareAnnotations", StringComparison.OrdinalIgnoreCase),
                "opt-in sharing counterfactual on AppUserPreferences JSON must cap at High, mark Counterfactual=True, and name switched settings in Message");

            // 4. 6cpx counterfactual shape: GET /api/ReadingList/lists-for-series?seriesId=... checks AppUserId == caller || Promoted -> High counterfactual!
            vulnReport.Findings.Should().Contain(
                f => f.RuleId == MSecurityRuleIds.MSEC103
                     && f.EndpointId == "GET /api/ReadingList/lists-for-series"
                     && f.Severity == MSecuritySeverity.High
                     && f.Evidence != null
                     && f.Evidence.Contains("Counterfactual=True", StringComparison.Ordinal)
                     && f.Message.Contains("ReadingList.Promoted=true", StringComparison.OrdinalIgnoreCase),
                "opt-in sharing counterfactual on SQL WHERE-referenced ReadingList.Promoted must cap at High, mark Counterfactual=True, and name switched settings in Message");

            // 4b. 6cpx direct shape: GET /api/ReadingList/items?readingListId=... filters by caller's libraries without [ReadingListAccess] -> High!
            vulnReport.Findings.Should().Contain(
                f => f.RuleId == MSecurityRuleIds.MSEC103
                     && f.EndpointId == "GET /api/ReadingList/items"
                     && f.Severity >= MSecuritySeverity.High,
                "shared-membership item inside Victim A's private ReadingList must expose missing [ReadingListAccess] on GET /api/ReadingList/items");

            // 4c. Prove composite-PK AppUserLibrary strictly beat single-PK ScrobbleHold for Series/Volume/Chapter!
            vulnReport.OracleVerifications.Should().NotContain(
                v => v.Details != null && v.Details.Contains("ScrobbleHold->Series", StringComparison.OrdinalIgnoreCase),
                "single-PK ScrobbleHold must never overwrite composite-PK AppUserLibrary for Series/Volume/Chapter");

            // 5. Safe SQL-membership-filtered endpoint (even when Promoted=true, Library membership still blocks) -> 0 findings!
            vulnReport.Findings.Should().NotContain(
                f => f.RuleId == MSecurityRuleIds.MSEC103
                     && f.EndpointId == "GET /api/ReadingList/safe-lists-for-series",
                "endpoint enforcing membership in SQL must stay 0 findings even under opt-in sharing counterfactual");

            // 5b. Safe container-scoped write POST returning plain confirmation string ("Updated") with 0 writes -> 0 findings!
            vulnReport.Findings.Should().NotContain(
                f => f.RuleId == MSecurityRuleIds.MSEC103
                     && f.EndpointId == "POST /api/ReadingList/update-position",
                "POST write action scoped by caller-owned ReadingListId returning plain confirmation string must never become a POST-read finding");
            vulnReport.OracleVerifications.Should().Contain(
                v => v.RuleId == MSecurityRuleIds.MSEC103
                     && v.EndpointId == "POST /api/ReadingList/update-position"
                     && v.Outcome == "Pass"
                     && v.Reason == "IntraTenantOwnerPostReadContainerScoped",
                "container-scoped POST /api/ReadingList/update-position must record Pass");

            // 6. Verify counterfactual restored AppUserPreferences JSON and ReadingList.Promoted to exact original false values!
            List<Step4bPreferences> prefsAfter = await vulnVerifyDb.Preferences.AsNoTracking().ToListAsync();
            prefsAfter.Should().NotBeEmpty();
            prefsAfter.Should().OnlyContain(
                p => !p.SocialPreferences.ShareAnnotations && !p.SocialPreferences.ViewOtherAnnotations,
                "opt-in sharing counterfactual MUST restore AppUserPreferences.SocialPreferences to exact original false values");

            List<Step4bReadingList> listsAfter = await vulnVerifyDb.ReadingLists.AsNoTracking().ToListAsync();
            listsAfter.Should().OnlyContain(
                r => !r.Promoted,
                "opt-in sharing counterfactual MUST restore ReadingList.Promoted to exact original false value");
        }

        (StatefulCrudAttackRunSummary fixedReport, Step4bDbContext fixedVerifyDb) = await RunStep4bScenarioAsync(fixedConn, patched: true);
        using (fixedVerifyDb)
        {
            // All 5 patched endpoints MUST emit ZERO MSEC103 findings AND record Pass (including jxx7 bulk-chapter-size and x67v container-scoped empty ZIP)!
            fixedReport.Findings.Should().NotContain(
                f => f.RuleId == MSecurityRuleIds.MSEC103,
                "patched membership, ownership, and container-scoped endpoints must produce 0 MSEC103 findings");

            fixedReport.OracleVerifications.Should().Contain(
                v => v.RuleId == MSecurityRuleIds.MSEC103
                     && v.EndpointId == "POST /api/Download/bulk-chapter-size"
                     && v.Outcome == "Pass"
                     && v.Reason == "IntraTenantOwnerPostReadEmptyForAttacker",
                "patched POST /api/Download/bulk-chapter-size returning 0 for attacker and >0 for owner must record Pass, not NotEvaluated");

            fixedReport.OracleVerifications.Should().Contain(
                v => v.RuleId == MSecurityRuleIds.MSEC103
                     && v.EndpointId == "POST /api/Download/bookmarks"
                     && v.Outcome == "Pass"
                     && v.Reason == "IntraTenantOwnerPostReadContainerScoped",
                "patched POST /api/Download/bookmarks filtering by SeriesId = attackerSeriesId with 0 ZIP entries must record Pass");
        }
    }

    private static async Task<(StatefulCrudAttackRunSummary Report, Step4bDbContext VerifyDb)> RunStep4bScenarioAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        bool patched)
    {
        Step4AuthAdapter adapter = new(victimUserId: "1", attackerUserId: "2");
        EnterpriseSecurityAuditOptions enterpriseOptions = new()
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
        PersonaTokenMinter minter = new(Microsoft.Extensions.Options.Options.Create(enterpriseOptions));

        StatefulCrudAttackRunner runner = new(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            Microsoft.Extensions.Options.Options.Create(enterpriseOptions));

        ServiceCollection services = new();
        services.AddSingleton(captureCtx);
        services.AddDbContext<Step4bDbContext>(opts =>
            opts.UseSqlite(connection).AddInterceptors(dbInterceptor));

        ServiceProvider sp = services.BuildServiceProvider();
        using (IServiceScope initScope = sp.CreateScope())
        {
            Step4bDbContext db = initScope.ServiceProvider.GetRequiredService<Step4bDbContext>();
            await db.Database.EnsureCreatedAsync();

            Step4bUser victim = new() { Id = 1, UserName = "victim-a", Email = "victim@local" };
            Step4bUser attacker = new() { Id = 2, UserName = "attacker-b", Email = "attacker@local" };
            db.AppUsers.AddRange(victim, attacker);
            db.Preferences.AddRange(
                new Step4bPreferences { Id = 1, AppUserId = 1, SocialPreferences = new Step4bSocialPrefs { ShareAnnotations = false, ViewOtherAnnotations = false } },
                new Step4bPreferences { Id = 2, AppUserId = 2, SocialPreferences = new Step4bSocialPrefs { ShareAnnotations = false, ViewOtherAnnotations = false } });
            db.Tags.Add(new Step4bUnownedTag { Id = 1, Title = "Shonen" });
            // Pre-seed a stale unlinked Library/Series/Volume/Chapter + existing Victim A Annotation & Bookmark
            // pointing to that stale unlinked chapter (reproducing 2f0e4b6b regression where earlier phases created
            // row #1 on an unlinked container). Step 5b must still anchor fresh rows in Victim A's live AppUserLibrary!
            db.Libraries.Add(new Step4bLibrary { Id = 99, Name = "StaleUnlinkedLibrary" });
            db.Series.Add(new Step4bSeries { Id = 99, Name = "StaleUnlinkedSeries", LibraryId = 99 });
            db.Volumes.Add(new Step4bVolume { Id = 99, Name = "StaleVol", SeriesId = 99 });
            db.Chapters.Add(new Step4bChapter { Id = 99, TitleName = "StaleChap", VolumeId = 99 });
            db.Annotations.Add(new Step4bAnnotation { Id = 1, AppUserId = 1, SeriesId = 99, ChapterId = 99, Comment = "Stale annotation" });
            db.Bookmarks.Add(new Step4bBookmark { Id = 1, AppUserId = 1, SeriesId = 99, ChapterId = 99, FileName = "stale.png" });
            await db.SaveChangesAsync();
        }

        byte[] emptyZipBytes = BuildEmptyZipBytes();

        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler = async (req, ct) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            Dictionary<string, string> query = ParseQuery(req.RequestUri?.Query);
            if (!TryGetCallerId(req, out int callerId))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            using IServiceScope reqScope = sp.CreateScope();
            Step4bDbContext db = reqScope.ServiceProvider.GetRequiredService<Step4bDbContext>();

            // 1. 8qw5: POST /api/Collection/update-series (AppUserCollectionDto Tag + SeriesIdsToRemove)
            if (req.Method == HttpMethod.Post && path.Equals("/api/Collection/update-series", StringComparison.OrdinalIgnoreCase))
            {
                string rawBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "{}";
                Step4bUpdateSeriesForTagDto? dto = JsonSerializer.Deserialize<Step4bUpdateSeriesForTagDto>(
                    rawBody,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (dto?.Tag is null || string.IsNullOrWhiteSpace(dto.Tag.Title))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("{\"error\":\"Title required\"}", Encoding.UTF8, "application/json")
                    };
                }

                Step4bCollection? col = await db.Collections.FirstOrDefaultAsync(c => c.Id == dto.Tag.Id, ct);
                if (col is null)
                {
                    return NotFoundJson();
                }

                if (patched && col.AppUserId != callerId)
                {
                    return NotFoundJson();
                }

                db.Collections.Remove(col);
                await db.SaveChangesAsync(ct);
                return OkJson(new { removed = true });
            }

            // 2. x67v: POST /api/Download/bookmarks (checks HasAccessToSeries on Bookmarks[0].SeriesId, then fetches Bookmarks by Id)
            if (req.Method == HttpMethod.Post && path.Equals("/api/Download/bookmarks", StringComparison.OrdinalIgnoreCase))
            {
                string rawBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "{}";
                DownloadBookmarksDto? dto = JsonSerializer.Deserialize<DownloadBookmarksDto>(
                    rawBody,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (dto?.Bookmarks is null || dto.Bookmarks.Count == 0)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                }

                int seriesId = dto.Bookmarks[0].SeriesId;
                bool hasSeriesAccess = await db.Series
                    .AnyAsync(s => s.Id == seriesId && s.Library!.AppUsers.Any(u => u.Id == callerId), ct);
                if (!hasSeriesAccess)
                {
                    return NotFoundJson();
                }

                List<int> ids = dto.Bookmarks.Select(static b => b.Id).ToList();
                List<Step4bBookmark> rows = patched
                    ? await db.Bookmarks.Where(b => ids.Contains(b.Id) && b.SeriesId == seriesId).ToListAsync(ct)
                    : await db.Bookmarks.Where(b => ids.Contains(b.Id)).ToListAsync(ct);

                _ = rows.Count;
                HttpResponseMessage zipResp = new(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(emptyZipBytes)
                };
                zipResp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
                return zipResp;
            }

            // 3. jxx7 patched: POST /api/Download/bulk-chapter-size (returns 4096 for owner, 0 for attacker when patched)
            if (req.Method == HttpMethod.Post && path.Equals("/api/Download/bulk-chapter-size", StringComparison.OrdinalIgnoreCase))
            {
                string rawBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "{}";
                using JsonDocument doc = JsonDocument.Parse(rawBody);
                List<int> chapterIds = [];
                if (doc.RootElement.TryGetProperty("chapterIds", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in arr.EnumerateArray())
                    {
                        if (item.TryGetInt32(out int cid))
                        {
                            chapterIds.Add(cid);
                        }
                    }
                }

                List<Step4bChapter> chaps;
                if (patched)
                {
                    // Exact 2-query materialized membership lookup pattern (GetUserLibraries(callerId).ToListAsync()
                    // followed by Where(c => allowedLibraries.Contains(c.Volume.Series.LibraryId))).
                    List<int> allowedLibraries = await db.Libraries
                        .Where(l => l.AppUsers.Any(u => u.Id == callerId))
                        .Select(l => l.Id)
                        .ToListAsync(ct);
                    chaps = await db.Chapters
                        .Where(c => chapterIds.Contains(c.Id) && allowedLibraries.Contains(c.Volume!.Series!.LibraryId))
                        .ToListAsync(ct);
                }
                else
                {
                    chaps = await db.Chapters
                        .Where(c => chapterIds.Contains(c.Id))
                        .ToListAsync(ct);
                }

                Dictionary<int, long> sizes = chaps.ToDictionary(static c => c.Id, static _ => 4096L);
                return OkJson(sizes);
            }

            // 3b. 6cpx direct: GET /api/ReadingList/items?readingListId=... (filters by userLibraries, missing [ReadingListAccess] on vuln)
            if (req.Method == HttpMethod.Get && path.Equals("/api/ReadingList/items", StringComparison.OrdinalIgnoreCase))
            {
                int readingListId = query.TryGetValue("readingListId", out string? rawRlid) && int.TryParse(rawRlid, out int parsedRlid) ? parsedRlid : 0;
                if (patched)
                {
                    bool hasListAccess = await db.ReadingLists
                        .AnyAsync(r => r.Id == readingListId && (r.AppUserId == callerId || r.Promoted), ct);
                    if (!hasListAccess)
                    {
                        return NotFoundJson();
                    }
                }

                List<int> userLibraries = await db.Libraries
                    .Where(l => l.AppUsers.Any(u => u.Id == callerId))
                    .Select(l => l.Id)
                    .ToListAsync(ct);
                var items = await db.ReadingListItems
                    .Where(i => i.ReadingListId == readingListId && userLibraries.Contains(i.Series!.LibraryId))
                    .Select(i => new { i.Id, i.ReadingListId, SeriesName = i.Series!.Name, i.SeriesId })
                    .ToListAsync(ct);
                return OkJson(items);
            }

            // 4. gjx7: GET /api/Annotation/all?chapterId=... (RestrictBySocialPreferences using AppUserPreferences JSON)
            if (req.Method == HttpMethod.Get && path.Equals("/api/Annotation/all", StringComparison.OrdinalIgnoreCase))
            {
                int chapterId = query.TryGetValue("chapterId", out string? rawCid) && int.TryParse(rawCid, out int parsedCid) ? parsedCid : 0;
                if (patched)
                {
                    bool hasChapterAccess = await db.Chapters
                        .AnyAsync(c => c.Id == chapterId && c.Volume!.Series!.Library!.AppUsers.Any(u => u.Id == callerId), ct);
                    if (!hasChapterAccess)
                    {
                        return NotFoundJson();
                    }
                }

                List<Step4bPreferences> allPrefs = await db.Preferences.AsNoTracking().ToListAsync(ct);
                Step4bPreferences? callerPref = allPrefs.FirstOrDefault(p => p.AppUserId == callerId);
                List<Step4bAnnotation> annotations;
                if (callerPref?.SocialPreferences.ViewOtherAnnotations == true)
                {
                    HashSet<int> sharingUsers = allPrefs
                        .Where(p => p.SocialPreferences.ShareAnnotations)
                        .Select(p => p.AppUserId)
                        .ToHashSet();
                    annotations = await db.Annotations
                        .Where(a => a.ChapterId == chapterId && (a.AppUserId == callerId || sharingUsers.Contains(a.AppUserId)))
                        .ToListAsync(ct);
                }
                else
                {
                    annotations = await db.Annotations
                        .Where(a => a.ChapterId == chapterId && a.AppUserId == callerId)
                        .ToListAsync(ct);
                }

                return OkJson(annotations.Select(a => new { a.Id, a.Comment, a.ChapterId, a.AppUserId }).ToList());
            }

            // 5. 6cpx: GET /api/ReadingList/lists-for-series?seriesId=... (Promoted OR AppUserId == caller without [SeriesAccess])
            if (req.Method == HttpMethod.Get && path.Equals("/api/ReadingList/lists-for-series", StringComparison.OrdinalIgnoreCase))
            {
                int seriesId = query.TryGetValue("seriesId", out string? rawSid) && int.TryParse(rawSid, out int parsedSid) ? parsedSid : 0;
                if (patched)
                {
                    bool hasSeriesAccess = await db.Series
                        .AnyAsync(s => s.Id == seriesId && s.Library!.AppUsers.Any(u => u.Id == callerId), ct);
                    if (!hasSeriesAccess)
                    {
                        return NotFoundJson();
                    }
                }

                List<Step4bReadingList> lists = await db.ReadingLists
                    .Where(r => (r.AppUserId == callerId || r.Promoted) && r.Items.Any(i => i.SeriesId == seriesId))
                    .ToListAsync(ct);
                return OkJson(lists.Select(r => new { r.Id, r.Title, r.Promoted }).ToList());
            }

            // 6. Control: Safe SQL-membership-filtered reading list endpoint (stays 0 findings even with Promoted=true)
            if (req.Method == HttpMethod.Get && path.Equals("/api/ReadingList/safe-lists-for-series", StringComparison.OrdinalIgnoreCase))
            {
                int seriesId = query.TryGetValue("seriesId", out string? rawSid) && int.TryParse(rawSid, out int parsedSid) ? parsedSid : 0;
                List<Step4bReadingList> lists = await db.ReadingLists
                    .Where(r => (r.AppUserId == callerId || r.Promoted)
                                && r.Items.Any(i => i.SeriesId == seriesId)
                                && db.Series.Any(s => s.Id == seriesId && s.Library!.AppUsers.Any(u => u.Id == callerId)))
                    .ToListAsync(ct);
                return OkJson(lists.Select(r => new { r.Id, r.Title, r.Promoted }).ToList());
            }

            // 6b. Control: Container-scoped write POST (POST /api/ReadingList/update-position) — checks
            // UserHasReadingListAccess(dto.ReadingListId), queries ReadingListItems by ReadingListId only, returns "Updated" with 0 writes.
            if (req.Method == HttpMethod.Post && path.Equals("/api/ReadingList/update-position", StringComparison.OrdinalIgnoreCase))
            {
                string rawBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "{}";
                Step4bUpdateReadingListPositionDto? dto = JsonSerializer.Deserialize<Step4bUpdateReadingListPositionDto>(
                    rawBody,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (dto is null)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                }

                bool hasListAccess = await db.ReadingLists
                    .AnyAsync(r => r.Id == dto.ReadingListId && r.AppUserId == callerId, ct);
                if (!hasListAccess)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("\"reading-list-permission\"", Encoding.UTF8, "application/json")
                    };
                }

                List<Step4bReadingListItem> listItems = await db.ReadingListItems
                    .Where(i => i.ReadingListId == dto.ReadingListId)
                    .ToListAsync(ct);
                _ = listItems.FirstOrDefault(i => i.Id == dto.ReadingListItemId);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("\"Updated\"", Encoding.UTF8, "application/json")
                };
            }

            return NotFoundJson();
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = patched ? "Step4bPatchedApp" : "Step4bVulnApp",
            Endpoints =
            [
                MakeEndpoint("POST", "/api/Collection/update-series", "CollectionController", "RemoveTagFromMultipleSeries", requestBodyType: typeof(Step4bUpdateSeriesForTagDto)),
                MakeEndpoint("POST", "/api/Download/bookmarks", "DownloadController", "DownloadBookmarkPages", requestBodyType: typeof(DownloadBookmarksDto)),
                BuildBodyEndpointWithResponse("POST", "/api/Download/bulk-chapter-size", "DownloadController", "GetBulkChapterSize", typeof(Step4bBulkChapterIdsDto), typeof(Dictionary<int, long>).FullName!),
                MakeEndpoint("GET", "/api/Annotation/all", "AnnotationController", "GetAnnotations", parameters: [new MApiParameterDescriptor { Name = "chapterId", Source = "Query", TypeName = typeof(int).FullName! }]),
                MakeEndpoint("GET", "/api/ReadingList/items", "ReadingListController", "GetListForUser", parameters: [new MApiParameterDescriptor { Name = "readingListId", Source = "Query", TypeName = typeof(int).FullName! }]),
                MakeEndpoint("GET", "/api/ReadingList/lists-for-series", "ReadingListController", "GetListsForSeries", parameters: [new MApiParameterDescriptor { Name = "seriesId", Source = "Query", TypeName = typeof(int).FullName! }]),
                MakeEndpoint("GET", "/api/ReadingList/safe-lists-for-series", "ReadingListController", "GetSafeListsForSeries", parameters: [new MApiParameterDescriptor { Name = "seriesId", Source = "Query", TypeName = typeof(int).FullName! }]),
                MakeEndpoint("POST", "/api/ReadingList/update-position", "ReadingListController", "UpdateListItemPosition", requestBodyType: typeof(Step4bUpdateReadingListPositionDto))
            ]
        };

        Step4HostContext host = new(
            sp,
            () => new HttpClient(new Step4DelegateHandler(handler))
            {
                BaseAddress = new Uri("http://localhost")
            });
        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);
        IServiceScope verifyScope = sp.CreateScope();
        return (summary, verifyScope.ServiceProvider.GetRequiredService<Step4bDbContext>());
    }

    private static byte[] BuildEmptyZipBytes()
    {
        using MemoryStream ms = new();
        using (ZipArchive _ = new(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
        }

        return ms.ToArray();
    }

    private static MApiSecurityEndpointNode BuildBodyEndpointWithResponse(
        string method,
        string route,
        string controller,
        string action,
        Type requestBodyType,
        string responseTypeName) => new()
    {
        EndpointId = $"{method.ToUpperInvariant()} {route}",
        Transport = new MApiTransportMetadata
        {
            HttpMethod = method.ToUpperInvariant(),
            RouteTemplate = route,
            ControllerTypeName = controller,
            ActionMethodName = action,
            RequestBodyTypeName = requestBodyType.AssemblyQualifiedName,
            ResponseTypeName = responseTypeName,
            Parameters = []
        },
        EndpointAuth = new MEndpointAuthMetadata
        {
            HasAuthorizeAttribute = true,
            RequiresTenantIsolation = false,
            IsOwnerScoped = false
        }
    };

    public enum Step4bAgeRating
    {
        Unknown = 0,
        Everyone = 1
    }

    public sealed class AppUserCollectionDto
    {
        public int Id { get; set; }

        public string Title { get; set; } = string.Empty;

        public Step4bAgeRating AgeRating { get; set; }

        public DateTime LastSyncUtc { get; set; }
    }

    public sealed class Step4bUpdateSeriesForTagDto
    {
        public AppUserCollectionDto? Tag { get; set; }

        public List<int> SeriesIdsToRemove { get; set; } = [];
    }

    public sealed class Step4bBulkChapterIdsDto
    {
        public List<int> ChapterIds { get; set; } = [];
    }

    public sealed class Step4bUpdateReadingListPositionDto
    {
        public int ReadingListId { get; set; }

        public int ReadingListItemId { get; set; }

        public int FromPosition { get; set; }

        public int ToPosition { get; set; }
    }

    private sealed class Step4bSocialPrefs
    {
        public bool ShareAnnotations { get; set; }

        public bool ViewOtherAnnotations { get; set; }
    }

    private sealed class Step4bUser
    {
        public int Id { get; set; }

        public string UserName { get; set; } = string.Empty;

        public string Email { get; set; } = string.Empty;

        public ICollection<Step4bLibrary> Libraries { get; set; } = [];
    }

    private sealed class Step4bLibrary
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public ICollection<Step4bUser> AppUsers { get; set; } = [];
    }

    private sealed class Step4bSeries
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public int LibraryId { get; set; }

        public Step4bLibrary? Library { get; set; }
    }

    private sealed class Step4bVolume
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public int SeriesId { get; set; }

        public Step4bSeries? Series { get; set; }
    }

    private sealed class Step4bChapter
    {
        public int Id { get; set; }

        public string TitleName { get; set; } = string.Empty;

        public int VolumeId { get; set; }

        public Step4bVolume? Volume { get; set; }
    }

    private sealed class Step4bUnownedTag
    {
        public int Id { get; set; }

        public string Title { get; set; } = string.Empty;
    }

    private sealed class Step4bCollection
    {
        public int Id { get; set; }

        public string Title { get; set; } = string.Empty;

        public bool Promoted { get; set; }

        public Step4bAgeRating AgeRating { get; set; }

        public DateTime LastSyncUtc { get; set; }

        public int AppUserId { get; set; }

        public Step4bUser? AppUser { get; set; }
    }

    private sealed class Step4bScrobbleHold
    {
        public int Id { get; set; }

        public int AppUserId { get; set; }

        public Step4bUser? AppUser { get; set; }

        public int SeriesId { get; set; }

        public Step4bSeries? Series { get; set; }

        public DateTime CreatedUtc { get; set; }
    }

    private sealed class Step4bBookmark
    {
        public int Id { get; set; }

        public string FileName { get; set; } = string.Empty;

        public int SeriesId { get; set; }

        public int ChapterId { get; set; }

        public int AppUserId { get; set; }

        public Step4bUser? AppUser { get; set; }

        public Step4bSeries? Series { get; set; }

        public Step4bChapter? Chapter { get; set; }
    }

    private sealed class Step4bPreferences
    {
        public int Id { get; set; }

        public int AppUserId { get; set; }

        public Step4bUser? AppUser { get; set; }

        public Step4bSocialPrefs SocialPreferences { get; set; } = new();
    }

    private sealed class Step4bAnnotation
    {
        public int Id { get; set; }

        public string Comment { get; set; } = string.Empty;

        public int ChapterId { get; set; }

        public int SeriesId { get; set; }

        public int AppUserId { get; set; }

        public Step4bUser? AppUser { get; set; }

        public Step4bSeries? Series { get; set; }

        public Step4bChapter? Chapter { get; set; }
    }

    private sealed class Step4bReadingList
    {
        public int Id { get; set; }

        public string Title { get; set; } = string.Empty;

        public bool Promoted { get; set; }

        public int AppUserId { get; set; }

        public Step4bUser? AppUser { get; set; }

        public ICollection<Step4bReadingListItem> Items { get; set; } = [];
    }

    private sealed class Step4bReadingListItem
    {
        public int Id { get; set; }

        public int ReadingListId { get; set; }

        public int SeriesId { get; set; }

        public int VolumeId { get; set; }

        public int ChapterId { get; set; }

        public Step4bReadingList? ReadingList { get; set; }

        public Step4bSeries? Series { get; set; }
    }

    private sealed class Step4bDbContext(DbContextOptions<Step4bDbContext> options) : DbContext(options)
    {
        public DbSet<Step4bUser> AppUsers => Set<Step4bUser>();

        public DbSet<Step4bLibrary> Libraries => Set<Step4bLibrary>();

        public DbSet<Step4bSeries> Series => Set<Step4bSeries>();

        public DbSet<Step4bVolume> Volumes => Set<Step4bVolume>();

        public DbSet<Step4bChapter> Chapters => Set<Step4bChapter>();

        public DbSet<Step4bScrobbleHold> ScrobbleHolds => Set<Step4bScrobbleHold>();

        public DbSet<Step4bUnownedTag> Tags => Set<Step4bUnownedTag>();

        public DbSet<Step4bCollection> Collections => Set<Step4bCollection>();

        public DbSet<Step4bBookmark> Bookmarks => Set<Step4bBookmark>();

        public DbSet<Step4bPreferences> Preferences => Set<Step4bPreferences>();

        public DbSet<Step4bAnnotation> Annotations => Set<Step4bAnnotation>();

        public DbSet<Step4bReadingList> ReadingLists => Set<Step4bReadingList>();

        public DbSet<Step4bReadingListItem> ReadingListItems => Set<Step4bReadingListItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Step4bUser>().ToTable("AspNetUsers");
            modelBuilder.Entity<Step4bLibrary>().ToTable("Library")
                .HasMany(l => l.AppUsers)
                .WithMany(u => u.Libraries)
                .UsingEntity(j => j.ToTable("AppUserLibrary"));
            modelBuilder.Entity<Step4bSeries>().ToTable("Series")
                .HasOne(s => s.Library).WithMany().HasForeignKey(s => s.LibraryId);
            modelBuilder.Entity<Step4bVolume>().ToTable("Volume")
                .HasOne(v => v.Series).WithMany().HasForeignKey(v => v.SeriesId);
            modelBuilder.Entity<Step4bChapter>().ToTable("Chapter")
                .HasOne(c => c.Volume).WithMany().HasForeignKey(c => c.VolumeId);
            modelBuilder.Entity<Step4bScrobbleHold>().ToTable("ScrobbleHold")
                .HasOne(h => h.AppUser).WithMany().HasForeignKey(h => h.AppUserId);
            modelBuilder.Entity<Step4bScrobbleHold>()
                .HasOne(h => h.Series).WithMany().HasForeignKey(h => h.SeriesId);
            modelBuilder.Entity<Step4bUnownedTag>().ToTable("Tag");
            modelBuilder.Entity<Step4bCollection>().ToTable("AppUserCollection")
                .HasOne(c => c.AppUser).WithMany().HasForeignKey(c => c.AppUserId);
            modelBuilder.Entity<Step4bBookmark>().ToTable("AppUserBookmark")
                .HasOne(b => b.AppUser).WithMany().HasForeignKey(b => b.AppUserId);
            modelBuilder.Entity<Step4bBookmark>()
                .HasOne(b => b.Series).WithMany().HasForeignKey(b => b.SeriesId);
            modelBuilder.Entity<Step4bBookmark>()
                .HasOne(b => b.Chapter).WithMany().HasForeignKey(b => b.ChapterId);
            modelBuilder.Entity<Step4bPreferences>().ToTable("AppUserPreferences")
                .HasOne(p => p.AppUser).WithMany().HasForeignKey(p => p.AppUserId);
            modelBuilder.Entity<Step4bPreferences>()
                .Property(p => p.SocialPreferences)
                .HasConversion(
                    v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                    v => JsonSerializer.Deserialize<Step4bSocialPrefs>(v, (JsonSerializerOptions?)null) ?? new Step4bSocialPrefs());
            modelBuilder.Entity<Step4bAnnotation>().ToTable("AppUserAnnotation")
                .HasOne(a => a.AppUser).WithMany().HasForeignKey(a => a.AppUserId);
            modelBuilder.Entity<Step4bAnnotation>()
                .HasOne(a => a.Series).WithMany().HasForeignKey(a => a.SeriesId);
            modelBuilder.Entity<Step4bAnnotation>()
                .HasOne(a => a.Chapter).WithMany().HasForeignKey(a => a.ChapterId);
            modelBuilder.Entity<Step4bReadingList>().ToTable("ReadingList")
                .HasOne(r => r.AppUser).WithMany().HasForeignKey(r => r.AppUserId);
            modelBuilder.Entity<Step4bReadingListItem>().ToTable("ReadingListItem")
                .HasOne(i => i.ReadingList).WithMany(r => r.Items).HasForeignKey(i => i.ReadingListId);
            modelBuilder.Entity<Step4bReadingListItem>()
                .HasOne(i => i.Series).WithMany().HasForeignKey(i => i.SeriesId);
        }
    }
}
