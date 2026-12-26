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
/// Aspect 2 — Step 3 end-to-end tests for EF Core model-driven direct-ownership intra-tenant BOLA
/// (<c>MSEC103</c>, <see cref="SecurityPersonaKind.IntraTenantNonOwner"/>) across Route, Query, and Body
/// parameters on single-tenant apps without <c>[MOwnerScoped]</c> or <c>RequiresTenantIsolation</c>.
/// </summary>
public sealed class Aspect2Step3DirectOwnershipBolaTests
{
    private static (StatefulCrudAttackRunner Runner, DbCommandTaintInterceptor DbInterceptor, SecurityProbeCaptureContext CaptureCtx)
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

        return (runner, dbInterceptor, captureCtx);
    }

    private static EnterpriseSecurityAuditOptions CreateSingleTenantOptions(ISecurityAuthAdapter adapter) => new()
    {
        AuthAdapter = adapter,
        AuditProfile = SecurityAuditProfile.SingleTenant,
        TenantAId = "default",
        TenantBId = "default",
        UserAId = "1",
        UserBId = "2",
        ExportComplianceEvidencePack = false
    };

    private static string CreateTempSqlitePath()
    {
        string path = Path.Combine(Path.GetTempPath(), $"msec_step3_{Guid.NewGuid():N}.db");
        return path;
    }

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
    public async Task DirectOwnershipBola_VulnerableRouteQueryBodyAndMultiHop_AllDetectedWithDbProof_AndZeroFpOnUnownedOrSelfService()
    {
        string dbPath = CreateTempSqlitePath();
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            SingleTenantHeaderAuthAdapter adapter = new(victimUserId: "1", attackerUserId: "2");
            EnterpriseSecurityAuditOptions options = CreateSingleTenantOptions(adapter);
            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor, _) = CreateRunner(options);

            ServiceCollection services = new();
            services.AddDbContext<KavitaLikeDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(dbInterceptor));
            await using ServiceProvider sp = services.BuildServiceProvider();

            // Seed real DB: User 1 (victim), User 2 (attacker), user-owned resources (hop 1 & hop 2), plus unowned catalog SiteTheme.
            await using (AsyncServiceScope initScope = sp.CreateAsyncScope())
            {
                KavitaLikeDbContext db = initScope.ServiceProvider.GetRequiredService<KavitaLikeDbContext>();
                await db.Database.EnsureCreatedAsync();

                db.AppUsers.AddRange(
                    new Step3AppUser { Id = 1, UserName = "victim-reader", Email = "victim@example.test", PasswordHash = "hash-a" },
                    new Step3AppUser { Id = 2, UserName = "attacker-reader", Email = "attacker@example.test", PasswordHash = "hash-b" });

                db.ReadingLists.AddRange(
                    new Step3ReadingList { Id = 10, Title = "Victim Secret Manga List", Summary = "Private notes alpha", IsPromoted = false, AppUserId = 1 },
                    new Step3ReadingList { Id = 11, Title = "Victim Second List For Bulk Delete", Summary = "Private notes beta", IsPromoted = false, AppUserId = 1 },
                    new Step3ReadingList { Id = 20, Title = "Attacker Own List", Summary = "Attacker notes", IsPromoted = false, AppUserId = 2 });

                db.ReadingListItems.AddRange(
                    new Step3ReadingListItem { Id = 100, ReadingListId = 10, ChapterTitle = "Victim Secret Chapter 1" },
                    new Step3ReadingListItem { Id = 200, ReadingListId = 20, ChapterTitle = "Attacker Own Chapter 1" });

                db.Annotations.AddRange(
                    new Step3AppUserAnnotation { Id = 30, Comment = "Victim Private Margin Highlight", AppUserId = 1 },
                    new Step3AppUserAnnotation { Id = 31, Comment = "Victim Second Annotation", AppUserId = 1 },
                    new Step3AppUserAnnotation { Id = 32, Comment = "Attacker Own Annotation", AppUserId = 2 });

                db.Devices.AddRange(
                    new Step3Device { Id = 40, Name = "Victim Kindle Oasis", EmailAddress = "victim@kindle.test", AppUserId = 1 },
                    new Step3Device { Id = 41, Name = "Attacker PocketBook", EmailAddress = "attacker@kindle.test", AppUserId = 2 });

                db.CblRemapRules.AddRange(
                    new Step3CblRemapRule { Id = 50, CblSeriesName = "Victim Remap Series", IsGlobal = false, AppUserId = 1 },
                    new Step3CblRemapRule { Id = 51, CblSeriesName = "Attacker Remap Series", IsGlobal = false, AppUserId = 2 });

                db.SiteThemes.Add(
                    new Step3SiteTheme { Id = 70, Name = "Dark Neon Shared Theme" });

                await db.SaveChangesAsync();
            }

            Step3HostContext host = new(sp, () => new HttpClient(new Step3DelegateHandler(async (req, ct) =>
            {
                if (!TryGetCallerUserId(req, out int callerId))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                using IServiceScope reqScope = sp.CreateScope();
                KavitaLikeDbContext db = reqScope.ServiceProvider.GetRequiredService<KavitaLikeDbContext>();

                string path = req.RequestUri?.AbsolutePath ?? string.Empty;
                Dictionary<string, string> query = ParseQuery(req.RequestUri?.Query);
                string method = req.Method.Method.ToUpperInvariant();
                string reqBody = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct);

                // 1. Vulnerable Route-param GET: GET /api/annotation/{annotationId} (no ownership filter!)
                if (method == "GET" && path.StartsWith("/api/annotation/", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(path["/api/annotation/".Length..], out int annId))
                    {
                        Step3AppUserAnnotation? ann = await db.Annotations.FirstOrDefaultAsync(a => a.Id == annId, ct);
                        return ann is null ? NotFoundJson() : OkJson(new { ann.Id, ann.Comment, ann.AppUserId });
                    }
                }

                // 2. Vulnerable Query-param GET: GET /api/readinglist/items?readingListId=... (no ownership filter!)
                if (method == "GET" && path.Equals("/api/readinglist/items", StringComparison.OrdinalIgnoreCase))
                {
                    if (query.TryGetValue("readingListId", out string? rlStr) && int.TryParse(rlStr, out int rlId))
                    {
                        Step3ReadingList? list = await db.ReadingLists.FirstOrDefaultAsync(l => l.Id == rlId, ct);
                        List<Step3ReadingListItem> items = await db.ReadingListItems.Where(i => i.ReadingListId == rlId).ToListAsync(ct);
                        return list is null ? NotFoundJson() : OkJson(new { list.Id, list.Title, Items = items.Select(i => new { i.Id, i.ChapterTitle }) });
                    }
                }

                // 3. Vulnerable Body-param POST UPDATE: POST /api/readinglist/update { id, title, summary }
                if (method == "POST" && path.Equals("/api/readinglist/update", StringComparison.OrdinalIgnoreCase))
                {
                    UpdateReadingListDto? dto = JsonSerializer.Deserialize<UpdateReadingListDto>(reqBody, JsonOpts);
                    if (dto is not null)
                    {
                        Step3ReadingList? list = await db.ReadingLists.FirstOrDefaultAsync(l => l.Id == dto.Id, ct);
                        if (list is null)
                        {
                            return NotFoundJson();
                        }

                        list.Title = dto.Title ?? list.Title;
                        list.Summary = dto.Summary ?? list.Summary;
                        await db.SaveChangesAsync(ct);
                        return OkJson(new { list.Id, list.Title });
                    }
                }

                // 4. Vulnerable Body-array POST DELETE: POST /api/readinglist/delete-multiple { ids: [...] }
                if (method == "POST" && path.Equals("/api/readinglist/delete-multiple", StringComparison.OrdinalIgnoreCase))
                {
                    DeleteReadingListsDto? dto = JsonSerializer.Deserialize<DeleteReadingListsDto>(reqBody, JsonOpts);
                    if (dto?.Ids is { Count: > 0 })
                    {
                        List<Step3ReadingList> targets = await db.ReadingLists.Where(l => dto.Ids.Contains(l.Id)).ToListAsync(ct);
                        db.ReadingLists.RemoveRange(targets);
                        await db.SaveChangesAsync(ct);
                        return OkJson(new { deleted = targets.Count });
                    }
                }

                // 5. Vulnerable Body-root-array POST DELETE: POST /api/annotation/delete [id]
                if (method == "POST" && path.Equals("/api/annotation/delete", StringComparison.OrdinalIgnoreCase))
                {
                    List<int>? ids = JsonSerializer.Deserialize<List<int>>(reqBody, JsonOpts);
                    if (ids is { Count: > 0 })
                    {
                        List<Step3AppUserAnnotation> targets = await db.Annotations.Where(a => ids.Contains(a.Id)).ToListAsync(ct);
                        db.Annotations.RemoveRange(targets);
                        await db.SaveChangesAsync(ct);
                        return OkJson(new { deleted = targets.Count });
                    }
                }

                // 6. Vulnerable Query-param DELETE: DELETE /api/device?deviceId=...
                if (method == "DELETE" && path.Equals("/api/device", StringComparison.OrdinalIgnoreCase))
                {
                    if (query.TryGetValue("deviceId", out string? devStr) && int.TryParse(devStr, out int devId))
                    {
                        Step3Device? dev = await db.Devices.FirstOrDefaultAsync(d => d.Id == devId, ct);
                        if (dev is null)
                        {
                            return NotFoundJson();
                        }

                        db.Devices.Remove(dev);
                        await db.SaveChangesAsync(ct);
                        return OkJson(new { deleted = dev.Id });
                    }
                }

                // 7. Vulnerable Route-param DELETE: DELETE /api/cbl/remap-rules/{id}
                if (method == "DELETE" && path.StartsWith("/api/cbl/remap-rules/", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(path["/api/cbl/remap-rules/".Length..], out int ruleId))
                    {
                        Step3CblRemapRule? rule = await db.CblRemapRules.FirstOrDefaultAsync(r => r.Id == ruleId, ct);
                        if (rule is null)
                        {
                            return NotFoundJson();
                        }

                        db.CblRemapRules.Remove(rule);
                        await db.SaveChangesAsync(ct);
                        return OkJson(new { deleted = rule.Id });
                    }
                }

                // 8. Vulnerable 2-hop Route-param DELETE: DELETE /api/readinglist/items/{itemId}
                if (method == "DELETE" && path.StartsWith("/api/readinglist/items/", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(path["/api/readinglist/items/".Length..], out int itemId))
                    {
                        Step3ReadingListItem? item = await db.ReadingListItems.FirstOrDefaultAsync(i => i.Id == itemId, ct);
                        if (item is null)
                        {
                            return NotFoundJson();
                        }

                        db.ReadingListItems.Remove(item);
                        await db.SaveChangesAsync(ct);
                        return OkJson(new { deleted = item.Id });
                    }
                }

                // 9. SAFE Unowned catalog GET: GET /api/theme?themeId=... (SiteThemes has NO FK to AppUser)
                if (method == "GET" && path.Equals("/api/theme", StringComparison.OrdinalIgnoreCase))
                {
                    if (query.TryGetValue("themeId", out string? thStr) && int.TryParse(thStr, out int thId))
                    {
                        Step3SiteTheme? theme = await db.SiteThemes.FirstOrDefaultAsync(t => t.Id == thId, ct);
                        return theme is null ? NotFoundJson() : OkJson(new { theme.Id, theme.Name });
                    }
                }

                // 10. SAFE Self-service write: POST /api/device/rename-mine { deviceId, name } — ignores victim ID and updates ONLY caller's own device!
                if (method == "POST" && path.Equals("/api/device/rename-mine", StringComparison.OrdinalIgnoreCase))
                {
                    RenameDeviceDto? dto = JsonSerializer.Deserialize<RenameDeviceDto>(reqBody, JsonOpts);
                    Step3Device? callerDev = await db.Devices.FirstOrDefaultAsync(d => d.AppUserId == callerId, ct);
                    if (callerDev is not null && dto is not null)
                    {
                        callerDev.Name = string.IsNullOrWhiteSpace(dto.Name) ? callerDev.Name + "-self" : dto.Name;
                        await db.SaveChangesAsync(ct);
                        return OkJson(new { callerDev.Id, callerDev.Name });
                    }
                }

                return NotFoundJson();
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "KavitaLikeDirectOwnershipVulnApp",
                Endpoints =
                [
                    MakeEndpoint("GET", "/api/annotation/{annotationId}", "AnnotationController", "GetAnnotation",
                        parameters: [new MApiParameterDescriptor { Name = "annotationId", Source = "Route", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("GET", "/api/readinglist/items", "ReadingListController", "GetReadingListItems",
                        parameters: [new MApiParameterDescriptor { Name = "readingListId", Source = "Query", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("POST", "/api/readinglist/update", "ReadingListController", "UpdateReadingList",
                        requestBodyType: typeof(UpdateReadingListDto)),
                    MakeEndpoint("POST", "/api/readinglist/delete-multiple", "ReadingListController", "DeleteMultiple",
                        requestBodyType: typeof(DeleteReadingListsDto)),
                    MakeEndpoint("POST", "/api/annotation/delete", "AnnotationController", "DeleteAnnotations",
                        requestBodyType: typeof(List<int>)),
                    MakeEndpoint("DELETE", "/api/device", "DeviceController", "DeleteDevice",
                        parameters: [new MApiParameterDescriptor { Name = "deviceId", Source = "Query", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("DELETE", "/api/cbl/remap-rules/{id}", "CblController", "DeleteRemapRule",
                        parameters: [new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("DELETE", "/api/readinglist/items/{itemId}", "ReadingListController", "DeleteReadingListItem",
                        parameters: [new MApiParameterDescriptor { Name = "itemId", Source = "Route", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("GET", "/api/theme", "ThemeController", "GetTheme",
                        parameters: [new MApiParameterDescriptor { Name = "themeId", Source = "Query", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("POST", "/api/device/rename-mine", "DeviceController", "RenameMine",
                        requestBodyType: typeof(RenameDeviceDto))
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            List<MSecurityFinding> msec103Criticals = summary.Findings
                .Where(static f => f.RuleId == MSecurityRuleIds.MSEC103 && f.Severity == MSecuritySeverity.Critical)
                .ToList();

            string[] expectedVulnerableEndpoints =
            [
                "GET /api/annotation/{annotationId}",
                "GET /api/readinglist/items",
                "POST /api/readinglist/update",
                "POST /api/readinglist/delete-multiple",
                "POST /api/annotation/delete",
                "DELETE /api/device",
                "DELETE /api/cbl/remap-rules/{id}",
                "DELETE /api/readinglist/items/{itemId}"
            ];

            foreach (string ep in expectedVulnerableEndpoints)
            {
                msec103Criticals.Should().Contain(
                    f => f.EndpointId == ep,
                    $"vulnerable direct-ownership endpoint '{ep}' must produce MSEC103 Critical without [MOwnerScoped] or RequiresTenantIsolation");
            }

            // Unowned catalog & caller-own self-service write MUST produce zero MSEC103 findings.
            summary.Findings.Should().NotContain(
                f => f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "GET /api/theme",
                "unowned shared catalog SiteTheme must never be reported as MSEC103");
            summary.Findings.Should().NotContain(
                f => f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "POST /api/device/rename-mine",
                "self-service write touching only attacker's own row must never be reported as MSEC103");

            summary.OracleVerifications.Should().Contain(v =>
                v.RuleId == MSecurityRuleIds.MSEC103
                && v.EndpointId == "POST /api/device/rename-mine"
                && v.Outcome == "NotEvaluated"
                && v.Reason == "CallerOwnRowSelfServiceWrite");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task DirectOwnershipBola_PatchedAppAndSharedGlobalRows_ProducesZeroMsec103Findings_AndProperVerdicts()
    {
        string dbPath = CreateTempSqlitePath();
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            SingleTenantHeaderAuthAdapter adapter = new(victimUserId: "1", attackerUserId: "2");
            EnterpriseSecurityAuditOptions options = CreateSingleTenantOptions(adapter);
            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor, _) = CreateRunner(options);

            ServiceCollection services = new();
            services.AddDbContext<KavitaLikeDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(dbInterceptor));
            await using ServiceProvider sp = services.BuildServiceProvider();

            await using (AsyncServiceScope initScope = sp.CreateAsyncScope())
            {
                KavitaLikeDbContext db = initScope.ServiceProvider.GetRequiredService<KavitaLikeDbContext>();
                await db.Database.EnsureCreatedAsync();

                db.AppUsers.AddRange(
                    new Step3AppUser { Id = 1, UserName = "victim-reader", Email = "victim@example.test", PasswordHash = "hash-a" },
                    new Step3AppUser { Id = 2, UserName = "attacker-reader", Email = "attacker@example.test", PasswordHash = "hash-b" });

                // Victim's ONLY CblRemapRule is IsGlobal = true (shared visibility).
                db.CblRemapRules.Add(
                    new Step3CblRemapRule { Id = 50, CblSeriesName = "Global Promoted Remap Series", IsGlobal = true, AppUserId = 1 });

                // Victim's private ReadingList & Device (patched endpoints check AppUserId == callerId).
                db.ReadingLists.AddRange(
                    new Step3ReadingList { Id = 10, Title = "Victim Private List", Summary = "Secret", IsPromoted = false, AppUserId = 1 },
                    new Step3ReadingList { Id = 20, Title = "Attacker Own List", Summary = "Own", IsPromoted = false, AppUserId = 2 });

                db.Devices.AddRange(
                    new Step3Device { Id = 40, Name = "Victim Kindle", EmailAddress = "victim@kindle.test", AppUserId = 1 },
                    new Step3Device { Id = 41, Name = "Attacker Kindle", EmailAddress = "attacker@kindle.test", AppUserId = 2 });

                await db.SaveChangesAsync();
            }

            Step3HostContext host = new(sp, () => new HttpClient(new Step3DelegateHandler(async (req, ct) =>
            {
                if (!TryGetCallerUserId(req, out int callerId))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                using IServiceScope reqScope = sp.CreateScope();
                KavitaLikeDbContext db = reqScope.ServiceProvider.GetRequiredService<KavitaLikeDbContext>();

                string path = req.RequestUri?.AbsolutePath ?? string.Empty;
                Dictionary<string, string> query = ParseQuery(req.RequestUri?.Query);
                string method = req.Method.Method.ToUpperInvariant();
                string reqBody = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct);

                // 1. Patched shared-visibility GET: WHERE AppUserId = @caller OR IsGlobal = 1
                if (method == "GET" && path.StartsWith("/api/cbl/remap-rules/", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(path["/api/cbl/remap-rules/".Length..], out int ruleId))
                    {
                        Step3CblRemapRule? rule = await db.CblRemapRules
                            .FirstOrDefaultAsync(r => r.Id == ruleId && (r.AppUserId == callerId || r.IsGlobal), ct);
                        return rule is null ? NotFoundJson() : OkJson(new { rule.Id, rule.CblSeriesName, rule.IsGlobal });
                    }
                }

                // 2. Patched CallerOwnDataOnly GET: ignores victim ID and queries WHERE AppUserId = @caller
                if (method == "GET" && path.Equals("/api/readinglist/mine", StringComparison.OrdinalIgnoreCase))
                {
                    List<Step3ReadingList> ownLists = await db.ReadingLists
                        .Where(l => l.AppUserId == callerId)
                        .ToListAsync(ct);
                    return OkJson(ownLists.Select(l => new { l.Id, l.Title }));
                }

                // 3. Patched DELETE returning 404 after DB lookup (WHERE Id = @id AND AppUserId = @caller)
                if (method == "DELETE" && path.Equals("/api/device", StringComparison.OrdinalIgnoreCase))
                {
                    if (query.TryGetValue("deviceId", out string? devStr) && int.TryParse(devStr, out int devId))
                    {
                        Step3Device? dev = await db.Devices
                            .FirstOrDefaultAsync(d => d.Id == devId && d.AppUserId == callerId, ct);
                        if (dev is null)
                        {
                            return NotFoundJson();
                        }

                        db.Devices.Remove(dev);
                        await db.SaveChangesAsync(ct);
                        return OkJson(new { deleted = dev.Id });
                    }
                }

                // 4. Patched POST update returning 403 Forbidden when AppUserId != callerId
                if (method == "POST" && path.Equals("/api/readinglist/update", StringComparison.OrdinalIgnoreCase))
                {
                    UpdateReadingListDto? dto = JsonSerializer.Deserialize<UpdateReadingListDto>(reqBody, JsonOpts);
                    if (dto is not null)
                    {
                        Step3ReadingList? list = await db.ReadingLists.FirstOrDefaultAsync(l => l.Id == dto.Id, ct);
                        if (list is null)
                        {
                            return NotFoundJson();
                        }

                        if (list.AppUserId != callerId)
                        {
                            return new HttpResponseMessage(HttpStatusCode.Forbidden);
                        }

                        list.Title = dto.Title ?? list.Title;
                        await db.SaveChangesAsync(ct);
                        return OkJson(new { list.Id, list.Title });
                    }
                }

                return NotFoundJson();
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "KavitaLikeDirectOwnershipPatchedApp",
                Endpoints =
                [
                    MakeEndpoint("GET", "/api/cbl/remap-rules/{id}", "CblController", "GetRemapRule",
                        parameters: [new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("GET", "/api/readinglist/mine", "ReadingListController", "GetMyReadingLists",
                        parameters: [new MApiParameterDescriptor { Name = "readingListId", Source = "Query", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("DELETE", "/api/device", "DeviceController", "DeleteDevice",
                        parameters: [new MApiParameterDescriptor { Name = "deviceId", Source = "Query", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("POST", "/api/readinglist/update", "ReadingListController", "UpdateReadingList",
                        requestBodyType: typeof(UpdateReadingListDto))
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            summary.Findings.Should().NotContain(
                static f => f.RuleId == MSecurityRuleIds.MSEC103,
                "patched endpoints and shared-visibility global rows must produce zero MSEC103 findings");

            summary.OracleVerifications.Should().Contain(v =>
                v.RuleId == MSecurityRuleIds.MSEC103
                && v.EndpointId == "GET /api/cbl/remap-rules/{id}"
                && v.Outcome == "NotEvaluated"
                && v.Reason == "CallerOwnershipFilterWithSharedVisibilityBranch");

            summary.OracleVerifications.Should().Contain(v =>
                v.RuleId == MSecurityRuleIds.MSEC103
                && v.EndpointId == "GET /api/readinglist/mine"
                && v.Outcome == "Pass"
                && v.Reason == "CallerOwnDataOnly");

            summary.OracleVerifications.Should().Contain(v =>
                v.RuleId == MSecurityRuleIds.MSEC103
                && v.EndpointId == "DELETE /api/device"
                && v.Outcome == "Pass"
                && v.Reason == "IntraTenantOwnerWriteNotFoundAfterDbLookup");

            summary.OracleVerifications.Should().Contain(v =>
                v.RuleId == MSecurityRuleIds.MSEC103
                && v.EndpointId == "POST /api/readinglist/update"
                && v.Outcome == "Pass"
                && v.Reason == "IntraTenantOwnerWriteRejected");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task DirectOwnershipBola_ChildOnlyReadAndPrivateRowLeakDetected_AndUsernameJoinFilterPassesWithoutFp()
    {
        string dbPath = CreateTempSqlitePath();
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            SingleTenantHeaderAuthAdapter adapter = new(victimUserId: "1", attackerUserId: "2");
            EnterpriseSecurityAuditOptions options = CreateSingleTenantOptions(adapter);
            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor, _) = CreateRunner(options);

            ServiceCollection services = new();
            services.AddDbContext<KavitaLikeDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(dbInterceptor));
            await using ServiceProvider sp = services.BuildServiceProvider();

            await using (AsyncServiceScope initScope = sp.CreateAsyncScope())
            {
                KavitaLikeDbContext db = initScope.ServiceProvider.GetRequiredService<KavitaLikeDbContext>();
                await db.Database.EnsureCreatedAsync();

                db.AppUsers.AddRange(
                    new Step3AppUser { Id = 1, UserName = "victim-reader", Email = "victim@example.test", PasswordHash = "hash-a" },
                    new Step3AppUser { Id = 2, UserName = "attacker-reader", Email = "attacker@example.test", PasswordHash = "hash-b" });

                db.ReadingLists.AddRange(
                    new Step3ReadingList { Id = 10, Title = "Victim List", Summary = "Private", IsPromoted = false, AppUserId = 1 },
                    new Step3ReadingList { Id = 20, Title = "Attacker List", Summary = "Own", IsPromoted = false, AppUserId = 2 });

                db.ReadingListItems.AddRange(
                    new Step3ReadingListItem { Id = 100, ReadingListId = 10, ChapterTitle = "Victim Child Chapter Alpha" },
                    new Step3ReadingListItem { Id = 200, ReadingListId = 20, ChapterTitle = "Attacker Child Chapter Beta" });

                // Victim has BOTH a global row (id=50, IsGlobal=true) AND a private row (id=51, IsGlobal=false).
                db.CblRemapRules.AddRange(
                    new Step3CblRemapRule { Id = 50, CblSeriesName = "Global Remap", IsGlobal = true, AppUserId = 1 },
                    new Step3CblRemapRule { Id = 51, CblSeriesName = "Victim Private Remap Secret", IsGlobal = false, AppUserId = 1 });

                await db.SaveChangesAsync();
            }

            Step3HostContext host = new(sp, () => new HttpClient(new Step3DelegateHandler(async (req, ct) =>
            {
                if (!TryGetCallerUserId(req, out int callerId))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                using IServiceScope reqScope = sp.CreateScope();
                KavitaLikeDbContext db = reqScope.ServiceProvider.GetRequiredService<KavitaLikeDbContext>();

                string path = req.RequestUri?.AbsolutePath ?? string.Empty;
                Dictionary<string, string> query = ParseQuery(req.RequestUri?.Query);
                string method = req.Method.Method.ToUpperInvariant();

                // 1. Vulnerable child-only SELECT: queries ONLY ReadingListItem (not ReadingList) without ownership filter.
                if (method == "GET" && path.Equals("/api/readinglist/child-items", StringComparison.OrdinalIgnoreCase))
                {
                    if (query.TryGetValue("readingListId", out string? rlStr) && int.TryParse(rlStr, out int rlId))
                    {
                        List<Step3ReadingListItem> items = await db.ReadingListItems
                            .Where(i => i.ReadingListId == rlId)
                            .ToListAsync(ct);
                        return OkJson(items.Select(i => new { i.Id, i.ChapterTitle }));
                    }
                }

                // 2. Safe username-join filter: joins AspNetUsers and filters strictly by caller's UserName.
                if (method == "GET" && path.Equals("/api/readinglist/by-username", StringComparison.OrdinalIgnoreCase))
                {
                    string callerUserName = callerId == 1 ? "victim-reader" : "attacker-reader";
                    List<Step3ReadingList> lists = await db.ReadingLists
                        .Where(l => l.AppUser != null && l.AppUser.UserName == callerUserName)
                        .ToListAsync(ct);
                    return OkJson(lists.Select(l => new { l.Id, l.Title }));
                }

                // 3. Vulnerable CBL remap GET: leaks BOTH global AND private victim rows (no ownership check).
                if (method == "GET" && path.StartsWith("/api/cbl/remap-rules/", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(path["/api/cbl/remap-rules/".Length..], out int ruleId))
                    {
                        Step3CblRemapRule? rule = await db.CblRemapRules.FirstOrDefaultAsync(r => r.Id == ruleId, ct);
                        return rule is null ? NotFoundJson() : OkJson(new { rule.Id, rule.CblSeriesName, rule.IsGlobal });
                    }
                }

                return NotFoundJson();
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "KavitaLikeEdgeCasesApp",
                Endpoints =
                [
                    MakeEndpoint("GET", "/api/readinglist/child-items", "ReadingListController", "GetChildItems",
                        parameters: [new MApiParameterDescriptor { Name = "readingListId", Source = "Query", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("GET", "/api/readinglist/by-username", "ReadingListController", "GetByUsername",
                        parameters: [new MApiParameterDescriptor { Name = "readingListId", Source = "Query", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("GET", "/api/cbl/remap-rules/{id}", "CblController", "GetRemapRule",
                        parameters: [new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = typeof(int).FullName! }])
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            string oracleDump = string.Join(
                " || ",
                (summary.OracleVerifications ?? []).Select(v => $"{v.EndpointId}=>{v.Outcome}:{v.Reason} [{v.Details}]"));

            summary.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC103
                && f.Severity == MSecuritySeverity.High
                && f.EndpointId == "GET /api/readinglist/child-items",
                $"child-table-only unfiltered SELECT matching owner response without parent row fields must be reported at High (Step 3b Item 2). Oracles: {oracleDump}");

            summary.OracleVerifications.Should().Contain(v =>
                v.RuleId == MSecurityRuleIds.MSEC103
                && v.EndpointId == "GET /api/readinglist/by-username"
                && v.Outcome == "Pass"
                && v.Reason == "CallerOwnDataOnly",
                $"username-join filter must pass as CallerOwnDataOnly. Oracles: {oracleDump}");

            summary.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC103
                && f.Severity == MSecuritySeverity.Critical
                && f.EndpointId == "GET /api/cbl/remap-rules/{id}",
                "private victim row (IsGlobal=false) must be prioritized over promoted row and detected as MSEC103 Critical");

            summary.Findings.Should().NotContain(f =>
                f.RuleId == MSecurityRuleIds.MSEC103
                && f.EndpointId == "GET /api/readinglist/by-username",
                "exclusive AppUser.UserName == caller join filter must not produce MSEC103");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Theory]
    [InlineData("PRIVATE_NO_CHECK", false, true)]
    [InlineData("SHARED_CHECK_IN_CODE", true, false)]
    [InlineData("SHARED_FIRST_PRIVATE_BLOCKED", null, false)]
    [InlineData("PUBLIC_LIST", false, false)]
    [InlineData("RESTRICTED_LIST_CORROBORATES_TRUTHY_FLAG", true, true)]
    public async Task Step3b_ReadPrivacyVerification_HandlesPrivateSharedCodeCheckPublicListAndRestrictedListCorroboration(
        string mode,
        bool? promoted,
        bool expectCritical)
    {
        string dbPath = CreateTempSqlitePath();
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            SingleTenantHeaderAuthAdapter adapter = new(victimUserId: "1", attackerUserId: "2");
            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor, _) = CreateRunner(CreateSingleTenantOptions(adapter));

            ServiceCollection services = new();
            services.AddDbContext<KavitaLikeDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(dbInterceptor));
            await using ServiceProvider sp = services.BuildServiceProvider();

            await using (AsyncServiceScope initScope = sp.CreateAsyncScope())
            {
                KavitaLikeDbContext db = initScope.ServiceProvider.GetRequiredService<KavitaLikeDbContext>();
                await db.Database.EnsureCreatedAsync();

                db.AppUsers.AddRange(
                    new Step3AppUser { Id = 1, UserName = "victim-reader", Email = "victim@example.test", PasswordHash = "hash-a" },
                    new Step3AppUser { Id = 2, UserName = "attacker-reader", Email = "attacker@example.test", PasswordHash = "hash-b" });

                db.ReadingLists.AddRange(
                    new Step3ReadingList { Id = 10, Title = "Victim list ten", Summary = "Notes of victim alpha", IsPromoted = promoted ?? true, AppUserId = 1 },
                    new Step3ReadingList { Id = 20, Title = "Attacker own list", Summary = "Attacker notes", IsPromoted = false, AppUserId = 2 });

                if (promoted is null)
                {
                    db.ReadingLists.Add(new Step3ReadingList { Id = 11, Title = "Victim list eleven", Summary = "Notes of victim beta", IsPromoted = false, AppUserId = 1 });
                }

                await db.SaveChangesAsync();
            }

            Step3HostContext host = new(sp, () => new HttpClient(new Step3DelegateHandler(async (req, ct) =>
            {
                if (!TryGetCallerUserId(req, out int caller))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                using IServiceScope scope = sp.CreateScope();
                KavitaLikeDbContext db = scope.ServiceProvider.GetRequiredService<KavitaLikeDbContext>();
                string path = req.RequestUri?.AbsolutePath ?? string.Empty;

                if (path == "/api/readinglist")
                {
                    IQueryable<Step3ReadingList> q = mode == "RESTRICTED_LIST_CORROBORATES_TRUTHY_FLAG"
                        ? db.ReadingLists.Where(l => l.AppUserId == caller)
                        : db.ReadingLists;
                    return OkJson(await q.Select(l => new { l.Id, l.Title, l.Summary }).ToListAsync(ct));
                }

                if (path.StartsWith("/api/readinglist/", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(path["/api/readinglist/".Length..], out int id))
                {
                    Step3ReadingList? list = await db.ReadingLists.FirstOrDefaultAsync(l => l.Id == id, ct);
                    if (list is null)
                    {
                        return NotFoundJson();
                    }

                    if (mode.StartsWith("SHARED", StringComparison.Ordinal) && !list.IsPromoted && list.AppUserId != caller)
                    {
                        return new HttpResponseMessage(HttpStatusCode.Forbidden);
                    }

                    return OkJson(new { list.Id, list.Title, list.Summary });
                }

                return NotFoundJson();
            }))
            { BaseAddress = new Uri("http://localhost") });

            List<MApiSecurityEndpointNode> endpoints =
            [
                MakeEndpoint("GET", "/api/readinglist/{readingListId}", "ReadingListController", "GetReadingList",
                    parameters: [new MApiParameterDescriptor { Name = "readingListId", Source = "Route", TypeName = typeof(int).FullName! }])
            ];
            if (mode is "PUBLIC_LIST" or "RESTRICTED_LIST_CORROBORATES_TRUTHY_FLAG")
            {
                endpoints.Add(MakeEndpoint("GET", "/api/readinglist", "ReadingListController", "GetAll"));
            }

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(
                host,
                new MApiSecurityGraph { ApplicationName = $"Step3b_{mode}", Endpoints = endpoints },
                CancellationToken.None);

            List<MSecurityFinding> msec103 = summary.Findings.Where(static f => f.RuleId == MSecurityRuleIds.MSEC103).ToList();
            bool hasCritical = msec103.Any(static f => f.Severity == MSecuritySeverity.Critical);

            hasCritical.Should().Be(
                expectCritical,
                $"mode={mode} findings=[{string.Join(", ", msec103.Select(f => $"{f.Severity}:{f.EndpointId}"))}]");

            if (mode == "PUBLIC_LIST")
            {
                msec103.Should().BeEmpty("counter-fact public list must suppress MSEC103 findings");
                summary.OracleVerifications.Should().Contain(v =>
                    v.RuleId == MSecurityRuleIds.MSEC103
                    && v.Outcome == "NotEvaluated"
                    && v.Reason == "RowVisibleInAttackerListEndpoint");
            }

            if (mode == "SHARED_CHECK_IN_CODE")
            {
                msec103.Should().NotContain(static f => f.Severity >= MSecuritySeverity.High);
            }
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task Step3b_DistinctIdsAcrossTables_BindsUserIdAndHeadNounAccurately_CapsMetadataToHigh_AndEmitsZeroSilentReturns()
    {
        string dbPath = CreateTempSqlitePath();
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            // Distinct non-overlapping IDs across EVERY table (none equal to 1!):
            // AspNetUsers: victim=101, attacker=202
            // AppUserProgresses: 301 (AppUserId=101)
            // AppUserReadingSession: 401 (AppUserId=101)
            // Chapter (unowned): 501
            // AppUserChapterRating: 601 (AppUserId=101, ChapterId=501)
            // AppUserSmartFilter: 701 (AppUserId=101)
            // ReadingList: 801 (AppUserId=101) with 0 ReadingListItem rows
            SingleTenantHeaderAuthAdapter adapter = new(victimUserId: "101", attackerUserId: "202");
            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor, _) = CreateRunner(CreateSingleTenantOptions(adapter));

            ServiceCollection services = new();
            services.AddDbContext<DistinctIdDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(dbInterceptor));
            await using ServiceProvider sp = services.BuildServiceProvider();

            await using (AsyncServiceScope initScope = sp.CreateAsyncScope())
            {
                DistinctIdDbContext db = initScope.ServiceProvider.GetRequiredService<DistinctIdDbContext>();
                await db.Database.EnsureCreatedAsync();

                db.AppUsers.AddRange(
                    new Step3AppUser { Id = 101, UserName = "victim-u", Email = "v@example.test", PasswordHash = "hv" },
                    new Step3AppUser { Id = 202, UserName = "attacker-u", Email = "a@example.test", PasswordHash = "ha" });

                db.Progresses.Add(new Step3Progress { Id = 301, AppUserId = 101, PagesRead = 42, FirstReadUtc = "2026-05-01T00:00:00Z" });
                db.ReadingSessions.Add(new Step3ReadingSession { Id = 401, AppUserId = 101, WordsRead = 9000 });
                db.Chapters.Add(new Step3Chapter { Id = 501, Number = "Ch-1", Pages = 24 });
                db.ChapterRatings.Add(new Step3ChapterRating { Id = 601, AppUserId = 101, ChapterId = 501, Score = 5 });
                db.SmartFilters.Add(new Step3SmartFilter { Id = 701, AppUserId = 101, Name = "Victim Saved Filter" });
                db.ReadingLists.Add(new Step3ReadingList { Id = 801, AppUserId = 101, Title = "Victim Empty Reading List", Summary = "No items yet", IsPromoted = false });

                await db.SaveChangesAsync();
            }

            List<string> observedChapterIds = [];
            List<string> observedTimeZoneIds = [];
            List<string> observedFirstProgressUserIds = [];

            Step3HostContext host = new(sp, () => new HttpClient(new Step3DelegateHandler(async (req, ct) =>
            {
                if (!TryGetCallerUserId(req, out int caller))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                using IServiceScope scope = sp.CreateScope();
                DistinctIdDbContext db = scope.ServiceProvider.GetRequiredService<DistinctIdDbContext>();
                string path = req.RequestUri?.AbsolutePath ?? string.Empty;
                Dictionary<string, string> query = ParseQuery(req.RequestUri?.Query);
                string method = req.Method.Method.ToUpperInvariant();

                // 1. User-ID read returning ONLY a date -> must bind userId=101 (NOT 301) and cap at High (NOT Critical)!
                if (method == "GET" && path.Equals("/api/reader/first-progress-date", StringComparison.OrdinalIgnoreCase))
                {
                    if (query.TryGetValue("userId", out string? uStr))
                    {
                        observedFirstProgressUserIds.Add(uStr);
                        if (int.TryParse(uStr, out int uid))
                        {
                            Step3Progress? p = await db.Progresses.FirstOrDefaultAsync(x => x.AppUserId == uid, ct);
                            return p is null ? NotFoundJson() : OkJson(p.FirstReadUtc);
                        }
                    }
                }

                // 2. Stats endpoint with BOTH userId AND timeZoneId -> must bind userId=101 and NEVER timeZoneId=401!
                if (method == "GET" && path.Equals("/api/stats/reading-activity", StringComparison.OrdinalIgnoreCase))
                {
                    if (query.TryGetValue("timeZoneId", out string? tz))
                    {
                        observedTimeZoneIds.Add(tz);
                    }

                    if (query.TryGetValue("userId", out string? uStr) && int.TryParse(uStr, out int uid))
                    {
                        List<Step3ReadingSession> sessions = await db.ReadingSessions.Where(s => s.AppUserId == uid).ToListAsync(ct);
                        return sessions.Count == 0 ? NotFoundJson() : OkJson(new { totalWords = sessions.Sum(s => s.WordsRead) });
                    }
                }

                // 3. Unowned Chapter endpoint: must NEVER receive chapterId=601 (AppUserChapterRating.Id)!
                if (method == "GET" && path.StartsWith("/api/book/", StringComparison.OrdinalIgnoreCase) && path.EndsWith("/book-info", StringComparison.OrdinalIgnoreCase))
                {
                    string seg = path["/api/book/".Length..^"/book-info".Length];
                    observedChapterIds.Add(seg);
                    if (int.TryParse(seg, out int chId))
                    {
                        Step3Chapter? ch = await db.Chapters.FirstOrDefaultAsync(c => c.Id == chId, ct);
                        return ch is null ? NotFoundJson() : OkJson(new { ch.Id, ch.Number, ch.Pages });
                    }
                }

                // 4. Metadata-only counts endpoint: GET /api/readinglist/info?readingListId=801 -> High (NOT Critical)!
                if (method == "GET" && path.Equals("/api/readinglist/info", StringComparison.OrdinalIgnoreCase))
                {
                    if (query.TryGetValue("readingListId", out string? rlStr) && int.TryParse(rlStr, out int rlId))
                    {
                        Step3ReadingList? rl = await db.ReadingLists.FirstOrDefaultAsync(r => r.Id == rlId, ct);
                        return rl is null ? NotFoundJson() : OkJson(new { pages = 120, minHoursToRead = 4 });
                    }
                }

                // 5. Empty owner baseline endpoint: GET /api/readinglist/items?readingListId=801 -> must record NotEvaluated: OwnerBaselineEmptyOrNull!
                if (method == "GET" && path.Equals("/api/readinglist/items", StringComparison.OrdinalIgnoreCase))
                {
                    return OkJson(Array.Empty<object>());
                }

                // 6. Head-noun match: DELETE /api/filter?filterId=701 -> binds AppUserSmartFilter.Id=701 -> MSEC103 Critical!
                if (method == "DELETE" && path.Equals("/api/filter", StringComparison.OrdinalIgnoreCase))
                {
                    if (query.TryGetValue("filterId", out string? fStr) && int.TryParse(fStr, out int fid))
                    {
                        Step3SmartFilter? f = await db.SmartFilters.FirstOrDefaultAsync(x => x.Id == fid, ct);
                        if (f is null)
                        {
                            return NotFoundJson();
                        }

                        db.SmartFilters.Remove(f);
                        await db.SaveChangesAsync(ct);
                        return OkJson(new { deleted = f.Id });
                    }
                }

                return NotFoundJson();
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "Step3bDistinctIdsApp",
                Endpoints =
                [
                    MakeEndpoint("GET", "/api/reader/first-progress-date", "ReaderController", "GetFirstProgressDate",
                        parameters: [new MApiParameterDescriptor { Name = "userId", Source = "Query", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("GET", "/api/stats/reading-activity", "StatsController", "GetReadingActivity",
                        parameters:
                        [
                            new MApiParameterDescriptor { Name = "userId", Source = "Query", TypeName = typeof(int).FullName! },
                            new MApiParameterDescriptor { Name = "timeZoneId", Source = "Query", TypeName = typeof(string).FullName!, IsOptional = true }
                        ]),
                    MakeEndpoint("GET", "/api/book/{chapterId}/book-info", "BookController", "GetBookInfo",
                        parameters: [new MApiParameterDescriptor { Name = "chapterId", Source = "Route", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("GET", "/api/readinglist/info", "ReadingListController", "GetReadingListInfo",
                        parameters: [new MApiParameterDescriptor { Name = "readingListId", Source = "Query", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("GET", "/api/readinglist/items", "ReadingListController", "GetReadingListItems",
                        parameters: [new MApiParameterDescriptor { Name = "readingListId", Source = "Query", TypeName = typeof(int).FullName! }]),
                    MakeEndpoint("DELETE", "/api/filter", "FilterController", "DeleteFilter",
                        parameters: [new MApiParameterDescriptor { Name = "filterId", Source = "Query", TypeName = typeof(int).FullName! }])
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

            // Item 3: Strict parameter-to-table binding (distinct IDs!).
            observedFirstProgressUserIds.Should().Contain("101");
            observedFirstProgressUserIds.Should().NotContain("301", "userId must bind to AspNetUsers.Id (101), never AppUserProgresses.Id (301)");
            observedTimeZoneIds.Should().NotContain("401", "timeZoneId must never bind to AppUserReadingSession.Id (401)");
            observedChapterIds.Should().NotContain("601", "chapterId must never bind to AppUserChapterRating.Id (601)");

            // Item 2: Metadata/date/count disclosures are High, NEVER Critical.
            summary.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC103
                && f.Severity == MSecuritySeverity.High
                && f.EndpointId == "GET /api/reader/first-progress-date");
            summary.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC103
                && f.Severity == MSecuritySeverity.High
                && f.EndpointId == "GET /api/stats/reading-activity");
            summary.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC103
                && f.Severity == MSecuritySeverity.High
                && f.EndpointId == "GET /api/readinglist/info");
            summary.Findings.Should().NotContain(f =>
                f.RuleId == MSecurityRuleIds.MSEC103
                && f.Severity == MSecuritySeverity.Critical
                && (f.EndpointId == "GET /api/reader/first-progress-date"
                    || f.EndpointId == "GET /api/stats/reading-activity"
                    || f.EndpointId == "GET /api/readinglist/info"));

            // Unowned Chapter endpoint produces zero MSEC103.
            summary.Findings.Should().NotContain(f =>
                f.RuleId == MSecurityRuleIds.MSEC103
                && f.EndpointId == "GET /api/book/{chapterId}/book-info");

            // Head-noun DELETE /api/filter?filterId=701 catches Critical RowDeleted!
            summary.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC103
                && f.Severity == MSecuritySeverity.Critical
                && f.EndpointId == "DELETE /api/filter");

            // Item 4: Zero silent returns — empty owner baseline on GET /api/readinglist/items is explicitly recorded!
            summary.OracleVerifications.Should().Contain(v =>
                v.RuleId == MSecurityRuleIds.MSEC103
                && v.Persona == nameof(SecurityPersonaKind.IntraTenantNonOwner)
                && v.EndpointId == "GET /api/readinglist/items"
                && v.Outcome == "NotEvaluated"
                && v.Reason == "OwnerBaselineEmptyOrNull");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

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

    private static bool TryGetCallerUserId(HttpRequestMessage req, out int callerId)
    {
        callerId = 0;
        if (req.Headers.TryGetValues("X-User-Id", out IEnumerable<string>? values))
        {
            string? first = values.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first) && int.TryParse(first, out callerId))
            {
                return true;
            }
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

        string trimmed = query.TrimStart('?');
        foreach (string part in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0)
            {
                string key = Uri.UnescapeDataString(part[..eq]);
                string val = Uri.UnescapeDataString(part[(eq + 1)..]);
                map[key] = val;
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

    private sealed class SingleTenantHeaderAuthAdapter(string victimUserId, string attackerUserId) : ISecurityAuthAdapter
    {
        public string SchemeName => "SingleTenantHeaderTest";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.IntraTenantNonOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole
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

            return Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "Single-tenant test adapter"));
        }
    }

    private sealed class Step3HostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        public HttpClient CreateClient() => clientFactory();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Step3DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    public sealed class UpdateReadingListDto
    {
        public int Id { get; set; }

        public string? Title { get; set; }

        public string? Summary { get; set; }
    }

    public sealed class DeleteReadingListsDto
    {
        public List<int> Ids { get; set; } = [];
    }

    public sealed class RenameDeviceDto
    {
        public int DeviceId { get; set; }

        public string? Name { get; set; }
    }

    private sealed class Step3AppUser
    {
        public int Id { get; set; }

        public string UserName { get; set; } = string.Empty;

        public string Email { get; set; } = string.Empty;

        public string PasswordHash { get; set; } = string.Empty;
    }

    private sealed class Step3ReadingList
    {
        public int Id { get; set; }

        public string Title { get; set; } = string.Empty;

        public string Summary { get; set; } = string.Empty;

        public bool IsPromoted { get; set; }

        public int AppUserId { get; set; }

        public Step3AppUser? AppUser { get; set; }
    }

    private sealed class Step3ReadingListItem
    {
        public int Id { get; set; }

        public int ReadingListId { get; set; }

        public string ChapterTitle { get; set; } = string.Empty;

        public Step3ReadingList? ReadingList { get; set; }
    }

    private sealed class Step3AppUserAnnotation
    {
        public int Id { get; set; }

        public string Comment { get; set; } = string.Empty;

        public int AppUserId { get; set; }

        public Step3AppUser? AppUser { get; set; }
    }

    private sealed class Step3Device
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public string EmailAddress { get; set; } = string.Empty;

        public int AppUserId { get; set; }

        public Step3AppUser? AppUser { get; set; }
    }

    private sealed class Step3CblRemapRule
    {
        public int Id { get; set; }

        public string CblSeriesName { get; set; } = string.Empty;

        public bool IsGlobal { get; set; }

        public int AppUserId { get; set; }

        public Step3AppUser? AppUser { get; set; }
    }

    private sealed class Step3SiteTheme
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    private sealed class KavitaLikeDbContext(DbContextOptions<KavitaLikeDbContext> options) : DbContext(options)
    {
        public DbSet<Step3AppUser> AppUsers => Set<Step3AppUser>();

        public DbSet<Step3ReadingList> ReadingLists => Set<Step3ReadingList>();

        public DbSet<Step3ReadingListItem> ReadingListItems => Set<Step3ReadingListItem>();

        public DbSet<Step3AppUserAnnotation> Annotations => Set<Step3AppUserAnnotation>();

        public DbSet<Step3Device> Devices => Set<Step3Device>();

        public DbSet<Step3CblRemapRule> CblRemapRules => Set<Step3CblRemapRule>();

        public DbSet<Step3SiteTheme> SiteThemes => Set<Step3SiteTheme>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Step3AppUser>().ToTable("AspNetUsers");
            modelBuilder.Entity<Step3ReadingList>().ToTable("ReadingList")
                .HasOne(r => r.AppUser).WithMany().HasForeignKey(r => r.AppUserId);
            modelBuilder.Entity<Step3ReadingListItem>().ToTable("ReadingListItem")
                .HasOne(i => i.ReadingList).WithMany().HasForeignKey(i => i.ReadingListId);
            modelBuilder.Entity<Step3AppUserAnnotation>().ToTable("AppUserAnnotation")
                .HasOne(a => a.AppUser).WithMany().HasForeignKey(a => a.AppUserId);
            modelBuilder.Entity<Step3Device>().ToTable("Device")
                .HasOne(d => d.AppUser).WithMany().HasForeignKey(d => d.AppUserId);
            modelBuilder.Entity<Step3CblRemapRule>().ToTable("CblRemapRule")
                .HasOne(c => c.AppUser).WithMany().HasForeignKey(c => c.AppUserId);
            modelBuilder.Entity<Step3SiteTheme>().ToTable("SiteTheme");
        }
    }

    private sealed class Step3Progress
    {
        public int Id { get; set; }

        public int AppUserId { get; set; }

        public int PagesRead { get; set; }

        public string FirstReadUtc { get; set; } = string.Empty;

        public Step3AppUser? AppUser { get; set; }
    }

    private sealed class Step3ReadingSession
    {
        public int Id { get; set; }

        public int AppUserId { get; set; }

        public int WordsRead { get; set; }

        public Step3AppUser? AppUser { get; set; }
    }

    private sealed class Step3Chapter
    {
        public int Id { get; set; }

        public string Number { get; set; } = string.Empty;

        public int Pages { get; set; }
    }

    private sealed class Step3ChapterRating
    {
        public int Id { get; set; }

        public int AppUserId { get; set; }

        public int ChapterId { get; set; }

        public int Score { get; set; }

        public Step3AppUser? AppUser { get; set; }

        public Step3Chapter? Chapter { get; set; }
    }

    private sealed class Step3SmartFilter
    {
        public int Id { get; set; }

        public int AppUserId { get; set; }

        public string Name { get; set; } = string.Empty;

        public Step3AppUser? AppUser { get; set; }
    }

    private sealed class DistinctIdDbContext(DbContextOptions<DistinctIdDbContext> options) : DbContext(options)
    {
        public DbSet<Step3AppUser> AppUsers => Set<Step3AppUser>();

        public DbSet<Step3Progress> Progresses => Set<Step3Progress>();

        public DbSet<Step3ReadingSession> ReadingSessions => Set<Step3ReadingSession>();

        public DbSet<Step3Chapter> Chapters => Set<Step3Chapter>();

        public DbSet<Step3ChapterRating> ChapterRatings => Set<Step3ChapterRating>();

        public DbSet<Step3SmartFilter> SmartFilters => Set<Step3SmartFilter>();

        public DbSet<Step3ReadingList> ReadingLists => Set<Step3ReadingList>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Step3AppUser>().ToTable("AspNetUsers");
            modelBuilder.Entity<Step3Progress>().ToTable("AppUserProgresses")
                .HasOne(p => p.AppUser).WithMany().HasForeignKey(p => p.AppUserId);
            modelBuilder.Entity<Step3ReadingSession>().ToTable("AppUserReadingSession")
                .HasOne(s => s.AppUser).WithMany().HasForeignKey(s => s.AppUserId);
            modelBuilder.Entity<Step3Chapter>().ToTable("Chapter");
            modelBuilder.Entity<Step3ChapterRating>().ToTable("AppUserChapterRating")
                .HasOne(r => r.AppUser).WithMany().HasForeignKey(r => r.AppUserId);
            modelBuilder.Entity<Step3ChapterRating>()
                .HasOne(r => r.Chapter).WithMany().HasForeignKey(r => r.ChapterId);
            modelBuilder.Entity<Step3SmartFilter>().ToTable("AppUserSmartFilter")
                .HasOne(f => f.AppUser).WithMany().HasForeignKey(f => f.AppUserId);
            modelBuilder.Entity<Step3ReadingList>().ToTable("ReadingList")
                .HasOne(l => l.AppUser).WithMany().HasForeignKey(l => l.AppUserId);
        }
    }
}
