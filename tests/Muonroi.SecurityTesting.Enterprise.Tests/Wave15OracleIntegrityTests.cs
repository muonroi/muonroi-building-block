using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave15OracleIntegrityTests
{
    private static StatefulCrudAttackRunner CreateRunner(
        SecurityProbeCaptureContext? captureCtx = null,
        DbCommandTaintInterceptor? dbInterceptor = null,
        EnterpriseSecurityAuditOptions? options = null)
    {
        captureCtx ??= new SecurityProbeCaptureContext();
        dbInterceptor ??= new DbCommandTaintInterceptor(captureCtx);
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
    public async Task Y1_UnseededResourceFamily_DoesNotBorrowUnrelatedGuid_AndRecordsNoSeededEntityNotEvaluated()
    {
        const string seededWorkspaceId = "11111111-1111-4111-8111-111111111111";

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

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();

        ConcurrentBag<string> observedPaths = [];
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            observedPaths.Add($"{req.Method.Method} {path}");

            if (req.Method == HttpMethod.Post && string.Equals(path, "/api/v1/workspaces", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        $"{{\"id\":\"{seededWorkspaceId}\",\"name\":\"TenantA Workspace\"}}",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/api/v1/workspaces/", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal) &&
                    path.EndsWith(seededWorkspaceId, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $"{{\"id\":\"{seededWorkspaceId}\",\"name\":\"TenantA Workspace\"}}",
                            Encoding.UTF8,
                            "application/json")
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
            ApplicationName = "PerResourceSeedingApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/workspaces",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/workspaces"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/workspaces/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/rule-versions/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/rule-versions/{id}"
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
        Assert.False(summary.SeededEntityIds.ContainsKey("*"));
        Assert.DoesNotContain(observedPaths, p =>
            p.Contains("/api/v1/rule-versions/" + seededWorkspaceId, StringComparison.OrdinalIgnoreCase));

        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord unseededBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/rule-versions/{id}");
        Assert.Equal("NotEvaluated", unseededBola.Outcome);
        Assert.Equal(0, unseededBola.StatusCode);
        Assert.Equal("NoSeededEntityForResourceFamily", unseededBola.Reason);
        Assert.Null(unseededBola.OwnerStatusCode);

        SecurityOracleVerificationRecord workspaceBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/workspaces/{id}");
        Assert.Equal("Pass", workspaceBola.Outcome);
        Assert.Equal(404, workspaceBola.StatusCode);
        Assert.Equal(200, workspaceBola.OwnerStatusCode);
        Assert.Equal("ResourceNotFound", workspaceBola.Reason);
    }

    [Fact]
    public async Task Y1_Msec103_BothOwnerAndAttackerReturn404_RecordsNotEvaluatedTargetNotOwnedByBaseline()
    {
        const string staleId = "22222222-2222-4222-8222-222222222222";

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

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        ServiceCollection sc = new();
        sc.AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/allocations", staleId));
        await using ServiceProvider sp = sc.BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.Contains("X-Auth-Tenant"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            // Both AuthorizedOwner and CrossTenantAttacker receive 404 (entity does not exist for owner).
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "MissingTargetBolaApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/allocations/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/allocations/{id}"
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
        SecurityOracleVerificationRecord bolaRecord = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/allocations/{id}");

        Assert.Equal("NotEvaluated", bolaRecord.Outcome);
        Assert.Equal(404, bolaRecord.StatusCode);
        Assert.Equal(404, bolaRecord.OwnerStatusCode);
        Assert.Equal("TargetNotOwnedByBaseline", bolaRecord.Reason);
        Assert.NotNull(bolaRecord.Details);
        Assert.Contains("OwnerStatus=404", bolaRecord.Details, StringComparison.Ordinal);
        Assert.Contains($"TargetEntityId={staleId}", bolaRecord.Details, StringComparison.Ordinal);
        Assert.Contains("EntitySeedSource=StaticEntitySeeder", bolaRecord.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Y1_Msec103_OwnerReturns200WithDataAndAttackerReturns404_RecordsPassResourceNotFoundWithOwnerStatusCode200()
    {
        const string ownedOrderId = "33333333-3333-4333-8333-333333333333";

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

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        ServiceCollection sc = new();
        sc.AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/orders", ownedOrderId));
        await using ServiceProvider sp = sc.BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            if (string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"id\":\"{ownedOrderId}\",\"reference\":\"ORD-100\"}}",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "VerifiedOwnerBolaApp",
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
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.DoesNotContain(summary.Findings, f => f.RuleId == MSecurityRuleIds.MSEC103);
        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord bolaRecord = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/orders/{id}");

        Assert.Equal("Pass", bolaRecord.Outcome);
        Assert.Equal(404, bolaRecord.StatusCode);
        Assert.Equal(200, bolaRecord.OwnerStatusCode);
        Assert.Equal("ResourceNotFound", bolaRecord.Reason);
        Assert.NotNull(bolaRecord.Details);
        Assert.Contains("OwnerStatus=200", bolaRecord.Details, StringComparison.Ordinal);
        Assert.Contains($"TargetEntityId={ownedOrderId}", bolaRecord.Details, StringComparison.Ordinal);
        Assert.Contains("EntitySeedSource=StaticEntitySeeder", bolaRecord.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Y1_GetCollectionHarvesting_PopulatesPerResourceIdsWithoutPostProducer()
    {
        const string harvestedCatalogId = "44444444-4444-4444-8444-444444444444";
        const string harvestedRuleVersionId = "55555555-5555-4555-8555-555555555555";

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

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            // Collection GET endpoints (no POST producers exist in this graph)
            if (string.Equals(path, "/api/v1/catalog-items", StringComparison.OrdinalIgnoreCase))
            {
                string payload = string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal)
                    ? $"[{{\"id\":\"{harvestedCatalogId}\",\"code\":\"CAT-1\"}}]"
                    : "[]";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                });
            }

            if (string.Equals(path, "/api/v1/rule-versions", StringComparison.OrdinalIgnoreCase))
            {
                string payload = string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal)
                    ? $"{{\"isSuccess\":true,\"data\":{{\"items\":[{{\"ruleVersionId\":\"{harvestedRuleVersionId}\",\"version\":1}}]}}}}"
                    : "{\"isSuccess\":true,\"data\":{\"items\":[]}}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                });
            }

            // Item GET endpoints
            if (string.Equals(path, $"/api/v1/catalog-items/{harvestedCatalogId}", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $"{{\"id\":\"{harvestedCatalogId}\",\"code\":\"CAT-1\"}}",
                            Encoding.UTF8,
                            "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (string.Equals(path, $"/api/v1/rule-versions/{harvestedRuleVersionId}", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $"{{\"ruleVersionId\":\"{harvestedRuleVersionId}\",\"version\":1}}",
                            Encoding.UTF8,
                            "application/json")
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
            ApplicationName = "ReadOnlyHarvestApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/catalog-items",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/catalog-items"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/catalog-items/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/catalog-items/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/rule-versions",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/rule-versions"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/rule-versions/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/rule-versions/{id}"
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

        Assert.DoesNotContain(summary.Findings, f => f.RuleId == MSecurityRuleIds.MSEC103);
        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord catalogBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/catalog-items/{id}");
        Assert.Equal("Pass", catalogBola.Outcome);
        Assert.Equal(404, catalogBola.StatusCode);
        Assert.Equal(200, catalogBola.OwnerStatusCode);
        Assert.Equal("ResourceNotFound", catalogBola.Reason);
        Assert.Contains($"TargetEntityId={harvestedCatalogId}", catalogBola.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("EntitySeedSource=GetCollectionHarvest", catalogBola.Details ?? string.Empty, StringComparison.Ordinal);

        SecurityOracleVerificationRecord ruleVersionBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/rule-versions/{id}");
        Assert.Equal("Pass", ruleVersionBola.Outcome);
        Assert.Equal(404, ruleVersionBola.StatusCode);
        Assert.Equal(200, ruleVersionBola.OwnerStatusCode);
        Assert.Equal("ResourceNotFound", ruleVersionBola.Reason);
        Assert.Contains($"TargetEntityId={harvestedRuleVersionId}", ruleVersionBola.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("EntitySeedSource=GetCollectionHarvest", ruleVersionBola.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Y1_Msec101_TenantHeaderClaimMismatchReturns404WhenOwnerReturns404_RecordsNotEvaluatedTargetNotOwnedByBaseline()
    {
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

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.Contains("X-Auth-Tenant"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            // Both owner baseline and mismatch probe receive 404 because no entity exists for that ID.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "MissingTargetMsec101App",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/records/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/records/{id}"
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
        SecurityOracleVerificationRecord mismatchRecord = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "GET /api/v1/records/{id}");

        Assert.Equal("NotEvaluated", mismatchRecord.Outcome);
        Assert.Equal(404, mismatchRecord.StatusCode);
        Assert.Equal(404, mismatchRecord.OwnerStatusCode);
        Assert.Equal("TargetNotOwnedByBaseline", mismatchRecord.Reason);
        Assert.NotNull(mismatchRecord.Details);
        Assert.Contains("Status=404", mismatchRecord.Details, StringComparison.Ordinal);
        Assert.Contains("OwnerStatus=404", mismatchRecord.Details, StringComparison.Ordinal);
        Assert.Contains("TargetEntityId=None", mismatchRecord.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Y1_NestedPostOrderingAndChildRouteParentResolution_PreservesParentWorkspaceId()
    {
        const string workspaceId = "66666666-6666-4666-8666-666666666666";
        const string versionId = "77777777-7777-4777-8777-777777777777";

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

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();

        ConcurrentQueue<string> postSeedOrder = new();
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (req.Method == HttpMethod.Post && string.Equals(path, "/api/v1/workspaces", StringComparison.OrdinalIgnoreCase))
            {
                postSeedOrder.Enqueue(path);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($"{{\"id\":\"{workspaceId}\"}}", Encoding.UTF8, "application/json")
                });
            }

            if (req.Method == HttpMethod.Post && string.Equals(path, $"/api/v1/workspaces/{workspaceId}/versions", StringComparison.OrdinalIgnoreCase))
            {
                postSeedOrder.Enqueue(path);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($"{{\"id\":\"{versionId}\"}}", Encoding.UTF8, "application/json")
                });
            }

            if (req.Method == HttpMethod.Get && string.Equals(path, $"/api/v1/workspaces/{workspaceId}/versions", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"[{{\"id\":\"{versionId}\",\"workspaceId\":\"{workspaceId}\"}}]", Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        // Intentionally list nested POST BEFORE root POST in graph.Endpoints to verify root-first ordering.
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "NestedResourceOrderingApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/workspaces/{id}/versions",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/workspaces/{id}/versions"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/workspaces",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/workspaces"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces/{id}/versions",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/workspaces/{id}/versions"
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

        string[] posts = [.. postSeedOrder];
        Assert.True(posts.Length >= 2);
        Assert.Equal("/api/v1/workspaces", posts[0]);
        Assert.Equal($"/api/v1/workspaces/{workspaceId}/versions", posts[1]);

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord versionsGetBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/workspaces/{id}/versions");
        Assert.Equal("Pass", versionsGetBola.Outcome);
        Assert.Equal(404, versionsGetBola.StatusCode);
        Assert.Equal(200, versionsGetBola.OwnerStatusCode);
        Assert.Equal("ResourceNotFound", versionsGetBola.Reason);
        Assert.Contains($"TargetEntityId={workspaceId}", versionsGetBola.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Y1_MutatingDeleteBola_UsesSiblingGetOwnerBaseline_ToDistinguishPassFromNotEvaluated()
    {
        const string existingItemId = "88888888-8888-4888-8888-888888888888";
        const string missingItemId = "99999999-9999-4999-8999-999999999999";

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

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        ServiceCollection sc = new();
        sc.AddSingleton<ISecurityDataSeeder>(new MultiEntitySeeder(new Dictionary<string, string>
        {
            ["/api/v1/documents"] = existingItemId,
            ["/api/v1/ghosts"] = missingItemId
        }));
        await using ServiceProvider sp = sc.BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (req.Method == HttpMethod.Get &&
                string.Equals(path, $"/api/v1/documents/{existingItemId}", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"id\":\"{existingItemId}\",\"title\":\"Doc A\"}}", Encoding.UTF8, "application/json")
                });
            }

            // Both DELETEs return 404 to attacker, and GET /api/v1/ghosts/{id} returns 404 even to owner.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "SiblingGetDeleteBaselineApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/documents/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/documents/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/documents/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "DELETE", RouteTemplate = "/api/v1/documents/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/ghosts/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/ghosts/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/ghosts/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "DELETE", RouteTemplate = "/api/v1/ghosts/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord docDelete = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "DELETE /api/v1/documents/{id}");
        Assert.Equal("Pass", docDelete.Outcome);
        Assert.Equal(404, docDelete.StatusCode);
        Assert.Equal(200, docDelete.OwnerStatusCode);
        Assert.Equal("ResourceNotFound", docDelete.Reason);

        SecurityOracleVerificationRecord ghostDelete = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "DELETE /api/v1/ghosts/{id}");
        Assert.Equal("NotEvaluated", ghostDelete.Outcome);
        Assert.Equal(404, ghostDelete.StatusCode);
        Assert.Equal(404, ghostDelete.OwnerStatusCode);
        Assert.Equal("TargetNotOwnedByBaseline", ghostDelete.Reason);
    }

    private sealed class HeaderAuthAdapter(
        string ownerTenant,
        string attackerTenant,
        string ownerUser,
        string attackerUser) : ISecurityAuthAdapter
    {
        public string SchemeName => "HeaderAuth";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is not (SecurityPersonaDescriptor.ExpiredToken
                or SecurityPersonaDescriptor.RevokedToken
                or SecurityPersonaDescriptor.TamperedAlgorithm);

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (!SupportsPersona(request.Persona))
            {
                return Task.FromResult(SecurityAuthEnvelope.Unsupported(
                    request.Persona,
                    $"HeaderAuth does not support {request.Persona}."));
            }

            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            (string claimTenant, string headerTenant, string user) = request.Persona switch
            {
                SecurityPersonaDescriptor.TenantHeaderClaimMismatch => (ownerTenant, attackerTenant, ownerUser),
                SecurityPersonaDescriptor.CrossTenantAttacker => (attackerTenant, attackerTenant, attackerUser),
                SecurityPersonaDescriptor.IntraTenantNonOwner => (ownerTenant, ownerTenant, attackerUser),
                _ => (ownerTenant, ownerTenant, ownerUser)
            };

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                TenantHeaderName = "X-Tenant-Code",
                TenantHeaderValue = headerTenant,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Auth-Tenant"] = claimTenant,
                    ["X-Auth-User"] = user
                },
                ClaimTenantId = claimTenant,
                SubjectUserId = user
            });
        }
    }

    [Fact]
    public void ClassifyWriteSql_IgnoresTableVariableAndTempTableInserts_ButDetectsPersistentWrites()
    {
        const string tableVariableReadBatch = """
            DECLARE @Selected TABLE ([RowNo] INT IDENTITY(1, 1) PRIMARY KEY, [Id] UNIQUEIDENTIFIER);
            INSERT INTO @Selected ([Id]) SELECT [Id] FROM [dbo].[Items];
            SELECT * FROM @Selected;
            """;
        const string tempTableReadBatch = """
            INSERT INTO #TempItems ([Id]) SELECT [Id] FROM [dbo].[Items];
            SELECT * FROM #TempItems;
            """;
        const string mixedBatchWithRealWrite = """
            DECLARE @Selected TABLE ([Id] UNIQUEIDENTIFIER);
            INSERT INTO @Selected ([Id]) SELECT [Id] FROM [dbo].[Items];
            INSERT INTO [dbo].[AuditRows] ([Id]) SELECT [Id] FROM @Selected;
            """;

        Assert.False(DbCommandTaintInterceptor.ClassifyWriteSql(tableVariableReadBatch));
        Assert.False(DbCommandTaintInterceptor.ClassifyWriteSql(tempTableReadBatch));
        Assert.True(DbCommandTaintInterceptor.ClassifyWriteSql(mixedBatchWithRealWrite));
        Assert.True(DbCommandTaintInterceptor.ClassifyWriteSql("UPDATE [dbo].[Orders] SET Status = 'Closed'"));
    }

    private sealed class StaticEntitySeeder(string key, string entityId) : ISecurityDataSeeder
    {
        public Task<IReadOnlyDictionary<string, string>> SeedAsync(
            IServiceProvider serviceProvider,
            string tenantId,
            string userId,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyDictionary<string, string> seeded = new Dictionary<string, string> { [key] = entityId };
            return Task.FromResult(seeded);
        }
    }

    private sealed class MultiEntitySeeder(IReadOnlyDictionary<string, string> entries) : ISecurityDataSeeder
    {
        public Task<IReadOnlyDictionary<string, string>> SeedAsync(
            IServiceProvider serviceProvider,
            string tenantId,
            string userId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(entries);
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();
        public HttpClient CreateClient() => clientFactory();
    }
}
