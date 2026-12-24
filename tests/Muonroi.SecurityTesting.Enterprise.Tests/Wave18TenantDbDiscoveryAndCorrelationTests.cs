using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave18TenantDbDiscoveryAndCorrelationTests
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
    public async Task B2_Tier3TenantBootstrappedDbDiscovery_BootstrapsTenantA_DiscoversEntitiesAndEvaluatesMsec103Pass()
    {
        const string tenantAGuid = "11111111-1111-4111-8111-111111111111";
        const string tenantBGuid = "22222222-2222-4222-8222-222222222222";
        Guid tenantAPortCallId = Guid.Parse("33333333-3333-4333-8333-333333333333");
        Guid deletedChangeReqId = Guid.Parse("44444444-4444-4444-8444-444444444444");
        Guid tenantBChangeReqId = Guid.Parse("55555555-5555-4555-8555-555555555555");
        Guid tenantAChangeReqId = Guid.Parse("66666666-6666-4666-8666-666666666666");

        string dbNameA = $"wave18-tier3-tenant-a-{Guid.NewGuid():N}";
        Wave18AsyncLocalMultiTenantContextAccessor tenantAccessor = new();
        Wave18MultiTenantStore store = new(
        [
            new Wave18TenantInfo(tenantBGuid, "TENANT-B"),
            new Wave18TenantInfo(tenantAGuid, "TENANT-A")
        ]);

        // Seed Tenant A's database directly with a mix of soft-deleted, foreign-tenant, and live Tenant-A rows.
        DbContextOptions<Wave18Tier3TenantDbContext> seedOpts = new DbContextOptionsBuilder<Wave18Tier3TenantDbContext>()
            .UseInMemoryDatabase(dbNameA)
            .Options;
        await using (Wave18Tier3TenantDbContext seedDb = new(seedOpts))
        {
            seedDb.PortCalls.Add(new Wave18PortCall
            {
                Id = tenantAPortCallId,
                TenantId = tenantAGuid,
                IsDeleted = false
            });
            seedDb.PortCallChangeRequests.Add(new Wave18PortCallChangeRequest
            {
                Id = deletedChangeReqId,
                SiteCode = "TENANT-A",
                IsDeleted = true
            });
            seedDb.PortCallChangeRequests.Add(new Wave18PortCallChangeRequest
            {
                Id = tenantBChangeReqId,
                SiteCode = "TENANT-B",
                IsDeleted = false
            });
            seedDb.PortCallChangeRequests.Add(new Wave18PortCallChangeRequest
            {
                Id = tenantAChangeReqId,
                SiteCode = "TENANT-A",
                IsDeleted = false
            });
            await seedDb.SaveChangesAsync();
        }

        ServiceCollection services = new();
        services.AddSingleton<IWave18MultiTenantStore>(store);
        services.AddSingleton<IWave18MultiTenantContextAccessor>(tenantAccessor);
        services.AddSingleton<IWave18MultiTenantContextSetter>(tenantAccessor);
        services.AddScoped<Wave18Tier3TenantDbContext>(sp =>
        {
            IWave18MultiTenantContextAccessor accessor = sp.GetRequiredService<IWave18MultiTenantContextAccessor>();
            string? activeIdentifier = accessor.Current?.Identifier;
            if (!string.Equals(activeIdentifier, "TENANT-A", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"SQL Server write connection string is missing for tenant '{activeIdentifier ?? "Unknown"}'.");
            }

            DbContextOptions<Wave18Tier3TenantDbContext> opts = new DbContextOptionsBuilder<Wave18Tier3TenantDbContext>()
                .UseInMemoryDatabase(dbNameA)
                .Options;
            return new Wave18Tier3TenantDbContext(opts);
        });
        RegisteredDbContextRegistry registry = new();
        registry.Register(typeof(Wave18Tier3TenantDbContext));
        services.AddSingleton(registry);

        await using ServiceProvider sp = services.BuildServiceProvider();

        // Prove the Tier-3 DbContext truly fails when resolved without tenant context.
        await using (AsyncServiceScope unbootstrappedScope = sp.CreateAsyncScope())
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                unbootstrappedScope.ServiceProvider.GetRequiredService<Wave18Tier3TenantDbContext>());
            Assert.Contains("missing for tenant 'Unknown'", ex.Message, StringComparison.Ordinal);
        }

        HeaderAuthAdapter adapter = new("TENANT-A", "TENANT-B", "user-a", "user-b");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = "TENANT-A",
            TenantBId = "TENANT-B",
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
                string.Equals(path, $"/api/v1/port-calls/{tenantAPortCallId}", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"id\":\"{tenantAPortCallId}\",\"code\":\"PC-01\"}}", Encoding.UTF8, "application/json")
                    })
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (req.Method == HttpMethod.Get &&
                string.Equals(path, $"/api/v1/port-calls/{tenantAPortCallId}/change-requests/{tenantAChangeReqId}", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"id\":\"{tenantAChangeReqId}\",\"status\":\"Open\"}}", Encoding.UTF8, "application/json")
                    })
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });
        hostCtx.Properties["Muonroi.SecurityTesting.ServiceDescriptors"] = services.ToList();

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Tier3MultiTenantApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/port-calls/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/port-calls/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/port-calls/{id}/change-requests/{requestId}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/port-calls/{id}/change-requests/{requestId}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.SeededEntityIds);
        Assert.Equal(tenantAPortCallId.ToString("D"), summary.SeededEntityIds["port-calls"]);
        Assert.Equal(tenantAChangeReqId.ToString("D"), summary.SeededEntityIds["change-requests"]);

        // Ensure disposable tenant scope handles were cleanly disposed and ambient tenant context restored.
        Assert.True(tenantAccessor.DisposeCount > 0, "Expected IDisposable returned by tenant setter to be disposed in finally.");
        Assert.Null(tenantAccessor.Current);

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord portCallBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/port-calls/{id}");
        Assert.Equal("Pass", portCallBola.Outcome);
        Assert.Equal(404, portCallBola.StatusCode);
        Assert.Equal(200, portCallBola.OwnerStatusCode);

        SecurityOracleVerificationRecord changeReqBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/port-calls/{id}/change-requests/{requestId}");
        Assert.Equal("Pass", changeReqBola.Outcome);
        Assert.Equal(404, changeReqBola.StatusCode);
        Assert.Equal(200, changeReqBola.OwnerStatusCode);
        Assert.Contains(
            $"ResolvedRoute=/api/v1/port-calls/{tenantAPortCallId}/change-requests/{tenantAChangeReqId}",
            changeReqBola.Details ?? string.Empty,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task B2_WorkContextAndConfigurationTenantBootstrap_WithoutServiceDescriptors_DiscoversEntityFromDb()
    {
        Guid tenantAAlertId = Guid.Parse("77777777-7777-4777-8777-777777777777");
        string dbName = $"wave18-workctx-db-{Guid.NewGuid():N}";

        DbContextOptions<Wave18WorkContextDbContext> seedOpts = new DbContextOptionsBuilder<Wave18WorkContextDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        await using (Wave18WorkContextDbContext seedDb = new(seedOpts))
        {
            seedDb.Alerts.Add(new Wave18Alert
            {
                Id = tenantAAlertId,
                TerminalCode = "SITE-A",
                IsDeleted = false
            });
            await seedDb.SaveChangesAsync();
        }

        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MultiTenancy:Tenants:0:Id"] = "TENANT-A",
                ["MultiTenancy:Tenants:0:Identifier"] = "SITE-A"
            })
            .Build();

        ServiceCollection services = new();
        services.AddSingleton(config);
        services.AddScoped<Wave18ScopedWorkContextAccessor>();
        services.AddScoped<IWave18WorkContextAccessor>(sp => sp.GetRequiredService<Wave18ScopedWorkContextAccessor>());
        services.AddScoped<Wave18WorkContextDbContext>(sp =>
        {
            IWave18WorkContextAccessor wc = sp.GetRequiredService<IWave18WorkContextAccessor>();
            if (!string.Equals(wc.SiteCode, "SITE-A", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Connection string is missing for tenant '{wc.SiteCode ?? "Unknown"}'.");
            }

            DbContextOptions<Wave18WorkContextDbContext> opts = new DbContextOptionsBuilder<Wave18WorkContextDbContext>()
                .UseInMemoryDatabase(dbName)
                .Options;
            return new Wave18WorkContextDbContext(opts);
        });
        RegisteredDbContextRegistry registry = new();
        registry.Register(typeof(Wave18WorkContextDbContext));
        services.AddSingleton(registry);

        await using ServiceProvider sp = services.BuildServiceProvider();

        HeaderAuthAdapter adapter = new("TENANT-A", "TENANT-B", "user-a", "user-b");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = "TENANT-A",
            TenantBId = "TENANT-B",
            UserAId = "user-a",
            UserBId = "user-b",
            TenantHeaderName = "X-Tenant-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options);
        // Intentionally do NOT set hostCtx.Properties["Muonroi.SecurityTesting.ServiceDescriptors"].
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (req.Method == HttpMethod.Get &&
                string.Equals(path, $"/api/v1/alerts/{tenantAAlertId}", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"id\":\"{tenantAAlertId}\",\"severity\":\"High\"}}", Encoding.UTF8, "application/json")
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
            ApplicationName = "WorkContextTier3App",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/alerts/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/alerts/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.SeededEntityIds);
        Assert.Equal(tenantAAlertId.ToString("D"), summary.SeededEntityIds["alerts"]);
        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord alertBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/alerts/{id}");
        Assert.Equal("Pass", alertBola.Outcome);
    }

    [Fact]
    public async Task MultiIdRoute_UnseededLeafParam_UsesOwnedParentTargetId_NeverReusesUnrelatedFamily_RecordsResolvedRouteAndRejectionCode()
    {
        const string workspaceId = "aaaaaaaa-1111-4111-8111-111111111111";
        const string versionId = "bbbbbbbb-2222-4222-8222-222222222222";

        HeaderAuthAdapter adapter = new("TENANT-A", "TENANT-B", "user-a", "user-b");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = "TENANT-A",
            TenantBId = "TENANT-B",
            UserAId = "user-a",
            UserBId = "user-b",
            TenantHeaderName = "X-Tenant-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options);
        ServiceCollection services = new();
        services.AddSingleton<ISecurityDataSeeder>(new StaticMapSeeder(new Dictionary<string, string>
        {
            ["/api/v1/workspaces"] = workspaceId,
            ["versions"] = versionId,
            ["FakeDomain.WorkspaceVersion"] = versionId
        }));
        await using ServiceProvider sp = services.BuildServiceProvider();

        ConcurrentBag<(string Method, string Tenant, string Path)> observedPendingCalls = [];
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (req.Method == HttpMethod.Get &&
                string.Equals(path, $"/api/v1/workspaces/{workspaceId}", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"id\":\"{workspaceId}\",\"name\":\"WS-A\"}}", Encoding.UTF8, "application/json")
                    })
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (path.Contains("/pending/", StringComparison.OrdinalIgnoreCase))
            {
                observedPendingCalls.Add((req.Method.Method, claimTenant, path));

                if (req.Method == HttpMethod.Patch)
                {
                    if (string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal))
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent($"{{\"workspaceId\":\"{workspaceId}\",\"updated\":true}}", Encoding.UTF8, "application/json")
                        });
                    }

                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                    {
                        Content = new StringContent(
                            """{"code":"WORKSPACE_FOREIGN_TENANT","message":"Workspace does not belong to current tenant"}""",
                            Encoding.UTF8,
                            "application/json")
                    });
                }

                if (req.Method == HttpMethod.Delete)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                    {
                        Content = new StringContent(
                            """{"errorCode":"VISIT_NOT_FOUND","title":"Pending visit does not exist"}""",
                            Encoding.UTF8,
                            "application/json")
                    });
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "WorkspacePendingApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/workspaces/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/workspaces/{id}/pending/{visitId}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/workspaces/{id}/pending/{visitId}"
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        // Deliberately set MappedEntityTypeName to an unrelated seeded family ("versions")
                        // to prove the runner NEVER borrows versionId for pending/{visitId}.
                        MappedEntityTypeName = "FakeDomain.WorkspaceVersion"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/workspaces/{id}/pending/{visitId}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/workspaces/{id}/pending/{visitId}"
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        MappedEntityTypeName = "FakeDomain.WorkspaceVersion"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        List<(string Method, string Tenant, string Path)> patchCalls = observedPendingCalls
            .Where(static c => string.Equals(c.Method, "PATCH", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.NotEmpty(patchCalls);

        string[] distinctPatchPaths = patchCalls.Select(static c => c.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string resolvedPatchPath = Assert.Single(distinctPatchPaths);
        Assert.StartsWith($"/api/v1/workspaces/{workspaceId}/pending/", resolvedPatchPath, StringComparison.OrdinalIgnoreCase);

        string leafVisitId = resolvedPatchPath.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
        Assert.True(Guid.TryParse(leafVisitId, out Guid parsedLeafGuid) && parsedLeafGuid != Guid.Empty);
        Assert.NotEqual(workspaceId, leafVisitId, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(versionId, leafVisitId, StringComparer.OrdinalIgnoreCase);

        Assert.NotNull(summary.OracleVerifications);

        // Non-destructive PATCH: Owner 200 on exact same ResolvedRoute + Attacker 422 -> Pass / BusinessRejectedForForeignTenant.
        SecurityOracleVerificationRecord patchBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "PATCH /api/v1/workspaces/{id}/pending/{visitId}");
        Assert.Equal("Pass", patchBola.Outcome);
        Assert.Equal("BusinessRejectedForForeignTenant", patchBola.Reason);
        Assert.Equal(422, patchBola.StatusCode);
        Assert.Equal(200, patchBola.OwnerStatusCode);
        Assert.Contains($"TargetEntityId={workspaceId}", patchBola.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(versionId, patchBola.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"ResolvedRoute={resolvedPatchPath}", patchBola.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(
            "RejectionCode=WORKSPACE_FOREIGN_TENANT: Workspace does not belong to current tenant",
            patchBola.Details ?? string.Empty,
            StringComparison.Ordinal);

        // Accuracy guard: destructive DELETE with unseeded leaf param whose owner baseline only verified sibling GET /workspaces/{id}
        // MUST NOT promote 422 to Pass / BusinessRejectedForForeignTenant.
        SecurityOracleVerificationRecord deleteBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "DELETE /api/v1/workspaces/{id}/pending/{visitId}");
        Assert.Equal("NotEvaluated", deleteBola.Outcome);
        Assert.Equal("RejectedBeforeAuthOrBusinessLayer", deleteBola.Reason);
        Assert.Contains($"TargetEntityId={workspaceId}", deleteBola.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("RejectionCode=VISIT_NOT_FOUND: Pending visit does not exist", deleteBola.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains($"ResolvedRoute=/api/v1/workspaces/{workspaceId}/pending/", deleteBola.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CorrelationLinkage_EveryProbeAttachesXCorrelationId_AndLinksProbeAndOwnerIdsInOracleDetails()
    {
        const string orderId = "88888888-8888-4888-8888-888888888888";
        Regex correlationPattern = new(@"^msec-[0-9a-f]{16}$", RegexOptions.Compiled);

        HeaderAuthAdapter adapter = new("TENANT-A", "TENANT-B", "user-a", "user-b");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = "TENANT-A",
            TenantBId = "TENANT-B",
            UserAId = "user-a",
            UserBId = "user-b",
            TenantHeaderName = "X-Tenant-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options);
        ServiceCollection services = new();
        services.AddSingleton<ISecurityDataSeeder>(new StaticMapSeeder(new Dictionary<string, string>
        {
            ["/api/v1/orders"] = orderId
        }));
        await using ServiceProvider sp = services.BuildServiceProvider();

        ConcurrentQueue<CapturedHttpProbe> capturedProbes = new();
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            Assert.True(req.Headers.TryGetValues("X-Correlation-Id", out IEnumerable<string>? corrVals));
            string[] corrArray = corrVals.ToArray();
            string corrId = Assert.Single(corrArray);
            Assert.Matches(correlationPattern, corrId);

            string? authTenant = req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? authVals)
                ? authVals.FirstOrDefault()
                : null;
            string? headerTenant = req.Headers.TryGetValues("X-Tenant-Code", out IEnumerable<string>? hdrVals)
                ? hdrVals.FirstOrDefault()
                : null;
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            capturedProbes.Enqueue(new CapturedHttpProbe(req.Method.Method, path, authTenant, headerTenant, corrId));

            if (string.IsNullOrWhiteSpace(authTenant))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            if (req.Method == HttpMethod.Get &&
                string.Equals(path, $"/api/v1/orders/{orderId}", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(authTenant, "TENANT-A", StringComparison.Ordinal) &&
                    !string.Equals(headerTenant, "TENANT-A", StringComparison.Ordinal))
                {
                    // TenantHeaderClaimMismatch rejected by tenant gate -> MSEC101 Pass.
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
                }

                if (string.Equals(authTenant, "TENANT-A", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"id\":\"{orderId}\",\"total\":42}}", Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "CorrelationLinkageApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/orders/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/orders/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotEmpty(capturedProbes);
        Assert.NotNull(summary.OracleVerifications);

        string ownerCorrId = capturedProbes
            .First(p => p.AuthTenant == "TENANT-A" && p.HeaderTenant == "TENANT-A" && p.Path == $"/api/v1/orders/{orderId}")
            .CorrelationId;
        string mismatchCorrId = capturedProbes
            .First(p => p.AuthTenant == "TENANT-A" && p.HeaderTenant == "TENANT-B" && p.Path == $"/api/v1/orders/{orderId}")
            .CorrelationId;
        string crossTenantCorrId = capturedProbes
            .First(p => p.AuthTenant == "TENANT-B" && p.HeaderTenant == "TENANT-B" && p.Path == $"/api/v1/orders/{orderId}")
            .CorrelationId;

        Assert.NotEqual(ownerCorrId, mismatchCorrId);
        Assert.NotEqual(ownerCorrId, crossTenantCorrId);
        Assert.NotEqual(mismatchCorrId, crossTenantCorrId);

        SecurityOracleVerificationRecord msec101 = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "GET /api/v1/orders/{id}");
        Assert.Contains($"ResolvedRoute=/api/v1/orders/{orderId}", msec101.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains($"ProbeCorrelationId={mismatchCorrId}", msec101.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains($"OwnerCorrelationId={ownerCorrId}", msec101.Details ?? string.Empty, StringComparison.Ordinal);

        SecurityOracleVerificationRecord msec103 = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/orders/{id}");
        Assert.Contains($"ResolvedRoute=/api/v1/orders/{orderId}", msec103.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains($"ProbeCorrelationId={crossTenantCorrId}", msec103.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains($"OwnerCorrelationId={ownerCorrId}", msec103.Details ?? string.Empty, StringComparison.Ordinal);
    }

    private sealed record CapturedHttpProbe(
        string Method,
        string Path,
        string? AuthTenant,
        string? HeaderTenant,
        string CorrelationId);

    private sealed record Wave18TenantInfo(string Id, string Identifier);

    private interface IWave18MultiTenantStore
    {
        Task<Wave18TenantInfo?> TryGetByIdentifierAsync(string identifier);
        Task<IEnumerable<Wave18TenantInfo>> GetAllAsync();
    }

    private sealed class Wave18MultiTenantStore(IReadOnlyList<Wave18TenantInfo> tenants) : IWave18MultiTenantStore
    {
        public Task<Wave18TenantInfo?> TryGetByIdentifierAsync(string identifier) =>
            Task.FromResult(tenants.FirstOrDefault(t =>
                string.Equals(t.Identifier, identifier, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.Id, identifier, StringComparison.OrdinalIgnoreCase)));

        public Task<IEnumerable<Wave18TenantInfo>> GetAllAsync() =>
            Task.FromResult<IEnumerable<Wave18TenantInfo>>(tenants);
    }

    private interface IWave18MultiTenantContextAccessor
    {
        Wave18TenantInfo? Current { get; }
    }

    private interface IWave18MultiTenantContextSetter
    {
        IDisposable SetTenant(Wave18TenantInfo tenant);
    }

    private sealed class Wave18AsyncLocalMultiTenantContextAccessor
        : IWave18MultiTenantContextAccessor, IWave18MultiTenantContextSetter
    {
        private readonly AsyncLocal<Wave18TenantInfo?> _current = new();
        private int _disposeCount;

        public Wave18TenantInfo? Current => _current.Value;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public IDisposable SetTenant(Wave18TenantInfo tenant)
        {
            Wave18TenantInfo? previous = _current.Value;
            _current.Value = tenant;
            return new RestoreHandle(this, previous);
        }

        private sealed class RestoreHandle(
            Wave18AsyncLocalMultiTenantContextAccessor owner,
            Wave18TenantInfo? previous) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    owner._current.Value = previous;
                    Interlocked.Increment(ref owner._disposeCount);
                }
            }
        }
    }

    private sealed class Wave18PortCall
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class Wave18PortCallChangeRequest
    {
        public Guid Id { get; set; }
        public string SiteCode { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class Wave18Tier3TenantDbContext(DbContextOptions<Wave18Tier3TenantDbContext> options)
        : DbContext(options)
    {
        public DbSet<Wave18PortCall> PortCalls => Set<Wave18PortCall>();
        public DbSet<Wave18PortCallChangeRequest> PortCallChangeRequests => Set<Wave18PortCallChangeRequest>();
    }

    private interface IWave18WorkContextAccessor
    {
        string? TenantId { get; set; }
        string? SiteCode { get; set; }
    }

    private sealed class Wave18ScopedWorkContextAccessor : IWave18WorkContextAccessor
    {
        public string? TenantId { get; set; }
        public string? SiteCode { get; set; }
    }

    private sealed class Wave18Alert
    {
        public Guid Id { get; set; }
        public string TerminalCode { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class Wave18WorkContextDbContext(DbContextOptions<Wave18WorkContextDbContext> options)
        : DbContext(options)
    {
        public DbSet<Wave18Alert> Alerts => Set<Wave18Alert>();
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
        public string SchemeName => "TestHeaderAuth";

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
