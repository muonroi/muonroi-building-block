using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave19DbEntityMatchingTests
{
    private static StatefulCrudAttackRunner CreateRunner(EnterpriseSecurityAuditOptions? options = null)
    {
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);

        return new StatefulCrudAttackRunner(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);
    }

    [Fact]
    public async Task C1_RankedPkTableClrMatching_PicksNoticeOverNotificationDelivery_PutOwner204Attacker404_PassesResourceNotFound()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        Guid userAGuid = Guid.Parse("11111111-aaaa-4111-8111-111111111111");
        Guid userBGuid = Guid.Parse("22222222-bbbb-4222-8222-222222222222");
        Guid noticeId = Guid.Parse("aaaaaaaa-0001-4001-8001-000000000001");
        Guid deliveryId = Guid.Parse("bbbbbbbb-0002-4002-8002-000000000002");

        string dbName = $"wave19-c1-ranked-{Guid.NewGuid():N}";
        DbContextOptions<Wave19NotificationDbContext> dbOpts = new DbContextOptionsBuilder<Wave19NotificationDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        await using (Wave19NotificationDbContext seedDb = new(dbOpts))
        {
            // Seed NotificationDelivery FIRST so naive substring iteration would hit it before Notice.
            seedDb.NotificationDeliveries.Add(new NotificationDelivery
            {
                DeliveryId = deliveryId,
                TenantId = tenantA,
                RecipientUserId = userAGuid,
                IsDeleted = false
            });
            seedDb.Notices.Add(new Notice
            {
                Id = noticeId,
                TenantId = tenantA,
                RecipientUserId = userAGuid,
                CreatorUserId = "system",
                IsDeleted = false
            });
            await seedDb.SaveChangesAsync();
        }

        ServiceCollection services = new();
        services.AddScoped(_ => new Wave19NotificationDbContext(dbOpts));
        RegisteredDbContextRegistry registry = new();
        registry.Register(typeof(Wave19NotificationDbContext));
        services.AddSingleton(registry);
        await using ServiceProvider sp = services.BuildServiceProvider();

        HeaderAuthAdapter adapter = new(tenantA, tenantB, userAGuid.ToString("D"), userBGuid.ToString("D"));
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = tenantA,
            TenantBId = tenantB,
            UserAId = userAGuid.ToString("D"),
            UserBId = userBGuid.ToString("D"),
            TenantHeaderName = "X-Tenant-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string? headerTenant = req.Headers.TryGetValues("X-Tenant-Code", out IEnumerable<string>? hdrVals)
                ? hdrVals.FirstOrDefault()
                : null;
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (req.Method == HttpMethod.Put &&
                string.Equals(path, $"/api/v1/notifications/{noticeId}/receipt", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(claimTenant, headerTenant, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
                }

                // Owner returns 204 No Content (empty body); Cross-Tenant B returns 404 Not Found.
                return string.Equals(claimTenant, tenantA, StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent))
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            // NotificationDelivery ID (or any unknown ID) returns 404 for both tenants.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "NotificationReceiptApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/notifications/{notificationId:guid}/receipt",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/notifications/{notificationId:guid}/receipt"
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        MappedEntityTypeName = null
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.SeededEntityIds);
        Assert.Equal(noticeId.ToString("D"), summary.SeededEntityIds["notifications"]);
        Assert.DoesNotContain(summary.Findings, f => f.RuleId == MSecurityRuleIds.MSEC103);

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord bolaRecord = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "PUT /api/v1/notifications/{notificationId:guid}/receipt");

        Assert.Equal("Pass", bolaRecord.Outcome);
        Assert.Equal("ResourceNotFound", bolaRecord.Reason);
        Assert.Equal(404, bolaRecord.StatusCode);
        Assert.Equal(204, bolaRecord.OwnerStatusCode);
        Assert.Equal("EmptyOrNull", bolaRecord.OwnerDataState);
        Assert.Contains($"TargetEntityId={noticeId:D}", bolaRecord.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("OwnerStatus=204", bolaRecord.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task C1_UserARecipientPreference_SelectsTenantARowMatchingUserA_OverEarlierRowForAnotherUser()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        Guid otherUserGuid = Guid.Parse("99999999-0000-4000-8000-000000000009");
        Guid userAGuid = Guid.Parse("11111111-aaaa-4111-8111-111111111111");
        Guid userBGuid = Guid.Parse("22222222-bbbb-4222-8222-222222222222");
        Guid otherUserNoticeId = Guid.Parse("aaaaaaaa-0010-4010-8010-000000000010");
        Guid userANoticeId = Guid.Parse("aaaaaaaa-0011-4011-8011-000000000011");

        string dbName = $"wave19-c1-recipient-{Guid.NewGuid():N}";
        DbContextOptions<Wave19NotificationDbContext> dbOpts = new DbContextOptionsBuilder<Wave19NotificationDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        await using (Wave19NotificationDbContext seedDb = new(dbOpts))
        {
            // Insert another user's row FIRST, then User A's row SECOND (both created by "system" in Tenant A).
            seedDb.Notices.Add(new Notice
            {
                Id = otherUserNoticeId,
                TenantId = tenantA,
                RecipientUserId = otherUserGuid,
                CreatorUserId = "system",
                IsDeleted = false
            });
            seedDb.Notices.Add(new Notice
            {
                Id = userANoticeId,
                TenantId = tenantA,
                RecipientUserId = userAGuid,
                CreatorUserId = "system",
                IsDeleted = false
            });
            await seedDb.SaveChangesAsync();
        }

        ServiceCollection services = new();
        services.AddScoped(_ => new Wave19NotificationDbContext(dbOpts));
        RegisteredDbContextRegistry registry = new();
        registry.Register(typeof(Wave19NotificationDbContext));
        services.AddSingleton(registry);
        await using ServiceProvider sp = services.BuildServiceProvider();

        // Pass uppercase UserAId to also verify case-insensitive Guid/string matching.
        string userAUpper = userAGuid.ToString("D").ToUpperInvariant();
        HeaderAuthAdapter adapter = new(tenantA, tenantB, userAUpper, userBGuid.ToString("D"));
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = tenantA,
            TenantBId = tenantB,
            UserAId = userAUpper,
            UserBId = userBGuid.ToString("D"),
            TenantHeaderName = "X-Tenant-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            // Only User A's notice accepts PUT receipt for Owner (204); other user's notice returns 404.
            if (req.Method == HttpMethod.Put &&
                string.Equals(path, $"/api/v1/notifications/{userANoticeId}/receipt", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(claimTenant, tenantA, StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent))
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "RecipientPreferenceApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/notifications/{notificationId:guid}/receipt",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/notifications/{notificationId:guid}/receipt"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.SeededEntityIds);
        Assert.Equal(userANoticeId.ToString("D"), summary.SeededEntityIds["notifications"]);

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord bolaRecord = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "PUT /api/v1/notifications/{notificationId:guid}/receipt");

        Assert.Equal("Pass", bolaRecord.Outcome);
        Assert.Equal("ResourceNotFound", bolaRecord.Reason);
        Assert.Equal(204, bolaRecord.OwnerStatusCode);
    }

    [Fact]
    public async Task C1_RankedFallback_WhenTopRankedTableHasZeroTenantARows_FallsThroughToNextHighestRankedCandidate()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        Guid tenantBNoticeId = Guid.Parse("aaaaaaaa-0020-4020-8020-000000000020");
        Guid tableMappedNoticeId = Guid.Parse("dddddddd-0023-4023-8023-000000000023");
        Guid templateId = Guid.Parse("cccccccc-0021-4021-8021-000000000021");
        Guid deliveryId = Guid.Parse("bbbbbbbb-0022-4022-8022-000000000022");

        string dbName = $"wave19-c1-fallback-{Guid.NewGuid():N}";
        DbContextOptions<Wave19RankedFallbackDbContext> dbOpts = new DbContextOptionsBuilder<Wave19RankedFallbackDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        await using (Wave19RankedFallbackDbContext seedDb = new(dbOpts))
        {
            // Top-ranked Notice (Rank 100) has 0 Tenant A rows (only a Tenant B row).
            seedDb.Notices.Add(new Notice
            {
                Id = tenantBNoticeId,
                TenantId = tenantB,
                IsDeleted = false
            });
            // Next highest exact-match candidate: TableMappedNotice (Rank 90, exact table match >= 80) has a Tenant A row.
            seedDb.TableMappedNotices.Add(new TableMappedNotice
            {
                Id = tableMappedNoticeId,
                TenantId = tenantA,
                IsDeleted = false
            });
            // Lower substring candidates: Secondary-suffix NotificationDelivery (Rank 40 - 20 = 20) vs NotificationTemplate (Rank 40).
            seedDb.NotificationDeliveries.Add(new NotificationDelivery
            {
                DeliveryId = deliveryId,
                TenantId = tenantA,
                IsDeleted = false
            });
            seedDb.NotificationTemplates.Add(new NotificationTemplate
            {
                Id = templateId,
                TenantId = tenantA,
                IsDeleted = false
            });
            await seedDb.SaveChangesAsync();

            // Verify scoring hierarchy directly on EF Core metadata.
            IEntityType noticeMeta = seedDb.Model.FindEntityType(typeof(Notice))!;
            IEntityType tableOnlyMeta = seedDb.Model.FindEntityType(typeof(TableMappedNotice))!;
            IEntityType templateMeta = seedDb.Model.FindEntityType(typeof(NotificationTemplate))!;
            IEntityType deliveryMeta = seedDb.Model.FindEntityType(typeof(NotificationDelivery))!;

            int noticeScore = StatefulCrudAttackRunner.ScoreEntityTypeForRouteResource(
                noticeMeta,
                typeof(Notice).GetProperty(nameof(Notice.Id))!,
                "notifications",
                ["notificationId"],
                mappedEntityTypeName: null);
            int tableOnlyScore = StatefulCrudAttackRunner.ScoreEntityTypeForRouteResource(
                tableOnlyMeta,
                typeof(TableMappedNotice).GetProperty(nameof(TableMappedNotice.Id))!,
                "notifications",
                ["id"],
                mappedEntityTypeName: null);
            int templateScore = StatefulCrudAttackRunner.ScoreEntityTypeForRouteResource(
                templateMeta,
                typeof(NotificationTemplate).GetProperty(nameof(NotificationTemplate.Id))!,
                "notifications",
                ["notificationId"],
                mappedEntityTypeName: null);
            int deliveryPenalizedScore = StatefulCrudAttackRunner.ScoreEntityTypeForRouteResource(
                deliveryMeta,
                typeof(NotificationDelivery).GetProperty(nameof(NotificationDelivery.DeliveryId))!,
                "notifications",
                ["notificationId"],
                mappedEntityTypeName: null);
            int deliveryExplicitRouteScore = StatefulCrudAttackRunner.ScoreEntityTypeForRouteResource(
                deliveryMeta,
                typeof(NotificationDelivery).GetProperty(nameof(NotificationDelivery.DeliveryId))!,
                "notification-deliveries",
                ["id"],
                mappedEntityTypeName: null);

            Assert.Equal(100, noticeScore);
            Assert.Equal(90, tableOnlyScore);
            Assert.Equal(40, templateScore);
            Assert.Equal(20, deliveryPenalizedScore);
            Assert.True(deliveryExplicitRouteScore >= 80);
        }

        ServiceCollection services = new();
        services.AddScoped(_ => new Wave19RankedFallbackDbContext(dbOpts));
        RegisteredDbContextRegistry registry = new();
        registry.Register(typeof(Wave19RankedFallbackDbContext));
        services.AddSingleton(registry);
        await using ServiceProvider sp = services.BuildServiceProvider();

        HeaderAuthAdapter adapter = new(tenantA, tenantB, "user-a", "user-b");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = tenantA,
            TenantBId = tenantB,
            UserAId = "user-a",
            UserBId = "user-b",
            TenantHeaderName = "X-Tenant-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (req.Method == HttpMethod.Get &&
                string.Equals(path, $"/api/v1/notifications/{tableMappedNoticeId}", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(claimTenant, tenantA, StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"id\":\"{tableMappedNoticeId}\",\"name\":\"Welcome\"}}", Encoding.UTF8, "application/json")
                    })
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "RankedFallbackApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/notifications/{notificationId:guid}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/notifications/{notificationId:guid}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.SeededEntityIds);
        // Notice (Rank 100) had 0 Tenant A rows -> fell through to exact-table TableMappedNotice (Rank 90) ahead of substring candidates (Rank 40 / 20).
        Assert.Equal(tableMappedNoticeId.ToString("D"), summary.SeededEntityIds["notifications"]);
    }

    [Fact]
    public async Task OwnerForbiddenByScope_WhenAuthorizedOwnerReceives403_Msec103RecordsNotEvaluatedOwnerForbiddenByScope()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        const string recordId = "dddddddd-1111-4111-8111-111111111111";
        const string actionId = "eeeeeeee-2222-4222-8222-222222222222";

        ServiceCollection services = new();
        services.AddSingleton<ISecurityDataSeeder>(new StaticMapSeeder(new Dictionary<string, string>
        {
            ["secured-records"] = recordId,
            ["secured-actions"] = actionId
        }));
        await using ServiceProvider sp = services.BuildServiceProvider();

        HeaderAuthAdapter adapter = new(tenantA, tenantB, "user-a", "user-b");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = tenantA,
            TenantBId = tenantB,
            UserAId = "user-a",
            UserBId = "user-b",
            TenantHeaderName = "X-Tenant-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string? headerTenant = req.Headers.TryGetValues("X-Tenant-Code", out IEnumerable<string>? hdrVals)
                ? hdrVals.FirstOrDefault()
                : null;

            // AuthorizedOwner lacks domain scope/role -> 403 Forbidden with error code.
            if (string.Equals(claimTenant, tenantA, StringComparison.Ordinal) &&
                string.Equals(headerTenant, tenantA, StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent(
                        """{"code":"SCOPE_ROLE_REQUIRED","message":"Caller lacks required domain scope."}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            // CrossTenantAttacker and TenantHeaderClaimMismatch receive 404 from tenant filter.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "OwnerScopeForbiddenApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/secured-records/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/secured-records/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/secured-actions/{actionId:guid}/approve",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/secured-actions/{actionId:guid}/approve"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);

        // GET endpoint: MSEC103 must emit NotEvaluated / OwnerForbiddenByScope (NOT TargetNotOwnedByBaseline).
        SecurityOracleVerificationRecord getBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/secured-records/{id}");
        Assert.Equal("NotEvaluated", getBola.Outcome);
        Assert.Equal("OwnerForbiddenByScope", getBola.Reason);
        Assert.Equal(404, getBola.StatusCode);
        Assert.Equal(403, getBola.OwnerStatusCode);
        Assert.Contains("OwnerStatus=403", getBola.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("RejectionCode=SCOPE_ROLE_REQUIRED", getBola.Details ?? string.Empty, StringComparison.Ordinal);

        // GET endpoint: MSEC101 TenantHeaderClaimMismatch when attacker gets 404 and owner got 403 -> OwnerForbiddenByScope.
        SecurityOracleVerificationRecord getMismatch = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "GET /api/v1/secured-records/{id}");
        Assert.Equal("NotEvaluated", getMismatch.Outcome);
        Assert.Equal("OwnerForbiddenByScope", getMismatch.Reason);
        Assert.Equal(403, getMismatch.OwnerStatusCode);
        Assert.Contains("RejectionCode=SCOPE_ROLE_REQUIRED", getMismatch.Details ?? string.Empty, StringComparison.Ordinal);

        // PUT endpoint (no sibling GET): owner 403 must NEVER be promoted to Pass; must emit OwnerForbiddenByScope.
        SecurityOracleVerificationRecord putBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "PUT /api/v1/secured-actions/{actionId:guid}/approve");
        Assert.Equal("NotEvaluated", putBola.Outcome);
        Assert.Equal("OwnerForbiddenByScope", putBola.Reason);
        Assert.Equal(404, putBola.StatusCode);
        Assert.Equal(403, putBola.OwnerStatusCode);
        Assert.Contains("OwnerStatus=403", putBola.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("RejectionCode=SCOPE_ROLE_REQUIRED", putBola.Details ?? string.Empty, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Test Entities, DbContexts & Test Doubles
    // -------------------------------------------------------------------------

    [Table("Notification")]
    private sealed class Notice
    {
        [Key]
        [Column("NotificationId")]
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;
        public Guid RecipientUserId { get; set; }
        public string CreatorUserId { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    [Table("Notification")]
    private sealed class TableMappedNotice
    {
        [Key]
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    [Table("NotificationDelivery")]
    private sealed class NotificationDelivery
    {
        [Key]
        public Guid DeliveryId { get; set; }

        public string TenantId { get; set; } = string.Empty;
        public Guid RecipientUserId { get; set; }
        public bool IsDeleted { get; set; }
    }

    [Table("NotificationTemplate")]
    private sealed class NotificationTemplate
    {
        [Key]
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class Wave19NotificationDbContext(DbContextOptions<Wave19NotificationDbContext> options)
        : DbContext(options)
    {
        public DbSet<NotificationDelivery> NotificationDeliveries => Set<NotificationDelivery>();
        public DbSet<Notice> Notices => Set<Notice>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<NotificationDelivery>(b =>
            {
                b.HasKey(x => x.DeliveryId);
                b.Metadata.SetAnnotation("Relational:TableName", "NotificationDelivery");
                b.Property(x => x.DeliveryId).Metadata.SetAnnotation("Relational:ColumnName", "DeliveryId");
            });

            modelBuilder.Entity<Notice>(b =>
            {
                b.HasKey(x => x.Id);
                b.Metadata.SetAnnotation("Relational:TableName", "Notification");
                b.Property(x => x.Id).Metadata.SetAnnotation("Relational:ColumnName", "NotificationId");
            });
        }
    }

    private sealed class Wave19RankedFallbackDbContext(DbContextOptions<Wave19RankedFallbackDbContext> options)
        : DbContext(options)
    {
        public DbSet<NotificationDelivery> NotificationDeliveries => Set<NotificationDelivery>();
        public DbSet<NotificationTemplate> NotificationTemplates => Set<NotificationTemplate>();
        public DbSet<TableMappedNotice> TableMappedNotices => Set<TableMappedNotice>();
        public DbSet<Notice> Notices => Set<Notice>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<NotificationDelivery>(b =>
            {
                b.HasKey(x => x.DeliveryId);
                b.Metadata.SetAnnotation("Relational:TableName", "NotificationDelivery");
                b.Property(x => x.DeliveryId).Metadata.SetAnnotation("Relational:ColumnName", "DeliveryId");
            });

            modelBuilder.Entity<NotificationTemplate>(b =>
            {
                b.HasKey(x => x.Id);
                b.Metadata.SetAnnotation("Relational:TableName", "NotificationTemplate");
            });

            modelBuilder.Entity<TableMappedNotice>(b =>
            {
                b.HasKey(x => x.Id);
                b.Metadata.SetAnnotation("Relational:TableName", "Notification");
            });

            modelBuilder.Entity<Notice>(b =>
            {
                b.HasKey(x => x.Id);
                b.Metadata.SetAnnotation("Relational:TableName", "Notification");
                b.Property(x => x.Id).Metadata.SetAnnotation("Relational:ColumnName", "NotificationId");
            });
        }
    }

    private sealed class StaticMapSeeder(IReadOnlyDictionary<string, string> ids) : ISecurityDataSeeder
    {
        public Task<IReadOnlyDictionary<string, string>> SeedAsync(
            IServiceProvider scopedServices,
            string tenantAId,
            string userAId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ids);
    }

    private sealed class HeaderAuthAdapter(
        string ownerTenant,
        string attackerTenant,
        string ownerUser,
        string attackerUser) : ISecurityAuthAdapter
    {
        public string SchemeName => "Wave19HeaderAuth";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.Anonymous
                or SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.CrossTenantAttacker
                or SecurityPersonaDescriptor.TenantHeaderClaimMismatch;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            if (request.Persona == SecurityPersonaDescriptor.AuthorizedOwner)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    ClaimTenantId = ownerTenant,
                    TenantHeaderValue = ownerTenant,
                    SubjectUserId = ownerUser,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-Auth-Tenant"] = ownerTenant,
                        ["X-Tenant-Code"] = ownerTenant
                    }
                });
            }

            if (request.Persona == SecurityPersonaDescriptor.TenantHeaderClaimMismatch)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    ClaimTenantId = ownerTenant,
                    TenantHeaderValue = attackerTenant,
                    SubjectUserId = ownerUser,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-Auth-Tenant"] = ownerTenant,
                        ["X-Tenant-Code"] = attackerTenant
                    }
                });
            }

            if (request.Persona == SecurityPersonaDescriptor.CrossTenantAttacker)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    ClaimTenantId = attackerTenant,
                    TenantHeaderValue = attackerTenant,
                    SubjectUserId = attackerUser,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-Auth-Tenant"] = attackerTenant,
                        ["X-Tenant-Code"] = attackerTenant
                    }
                });
            }

            return Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, $"Unsupported persona {request.Persona}."));
        }
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.Ordinal);
        public HttpClient CreateClient() => clientFactory();
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
