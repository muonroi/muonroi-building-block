using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave20OracleHonestyAndRowVersionTests
{
    private static StatefulCrudAttackRunner CreateRunner(
        EnterpriseSecurityAuditOptions? options = null,
        SecurityProbeCaptureContext? captureCtx = null,
        DbCommandTaintInterceptor? dbInterceptor = null)
    {
        SecurityProbeCaptureContext effectiveCaptureCtx = captureCtx ?? new SecurityProbeCaptureContext();
        DbCommandTaintInterceptor effectiveDbInterceptor = dbInterceptor ?? new DbCommandTaintInterceptor(effectiveCaptureCtx);
        SsrfHttpSpyStore ssrfStore = new(effectiveCaptureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, effectiveCaptureCtx);
        InMemoryMessageRouterSpy msgSpy = new(effectiveCaptureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(effectiveCaptureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);

        return new StatefulCrudAttackRunner(
            minter,
            effectiveCaptureCtx,
            effectiveDbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);
    }

    [Fact]
    public async Task D1_DeleteValidationError400WithSiblingGet200_RecordsAttackerRejectedByValidation_WhileObservedPatch422StillPasses()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        const string itemId = "11111111-1111-4111-8111-111111111111";
        const string workspaceId = "22222222-2222-4222-8222-222222222222";

        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        using EfDiagnosticTaintBridge bridge = new(dbInterceptor);
        using DiagnosticListener sqlClientListener = new("SqlClientDiagnosticListener");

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

        ServiceCollection services = new();
        services.AddSingleton<ISecurityDataSeeder>(new StaticMapSeeder(new Dictionary<string, string>
        {
            ["items"] = itemId,
            ["workspaces"] = workspaceId
        }));
        await using ServiceProvider sp = services.BuildServiceProvider();

        StatefulCrudAttackRunner runner = CreateRunner(options, captureCtx, dbInterceptor);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            // Sibling GET /api/v1/items/{id}: hits DB and returns 200 for Owner, 404 for Tenant B.
            if (req.Method == HttpMethod.Get &&
                string.Equals(path, $"/api/v1/items/{itemId}", StringComparison.OrdinalIgnoreCase))
            {
                using SqliteCommand cmd = new("SELECT Id FROM Items WHERE Id = @id");
                sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = Guid.NewGuid(), Command = cmd });

                return string.Equals(claimTenant, tenantA, StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"data\":{{\"id\":\"{itemId}\",\"name\":\"Demo\"}}}}", Encoding.UTF8, "application/json")
                    })
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            // DELETE /api/v1/items/{id}: rejected in pre-handler validation (NO SQL executed -> DbObservation=Unavailable)
            // for BOTH Owner and Attacker with 400 VALIDATION_ERROR.
            if (req.Method == HttpMethod.Delete &&
                string.Equals(path, $"/api/v1/items/{itemId}", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        """{"code":"VALIDATION_ERROR","message":"rowVersion query parameter is required.","errors":{"rowVersion":["The rowVersion field is required."]}}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            // PATCH /api/v1/workspaces/{id}/pending/{visitId}: hits DB (DbObservation=Observed);
            // Owner returns 200 OK; Tenant B rejected by domain rule with 422 non-validation business code.
            if (req.Method == HttpMethod.Patch &&
                path.StartsWith($"/api/v1/workspaces/{workspaceId}/pending/", StringComparison.OrdinalIgnoreCase))
            {
                using SqliteCommand cmd = new("SELECT Id FROM Workspaces WHERE Id = @id AND TenantId = @tenantId");
                sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = Guid.NewGuid(), Command = cmd });

                if (string.Equals(claimTenant, tenantA, StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"workspaceId\":\"{workspaceId}\",\"updated\":true}}", Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                {
                    Content = new StringContent(
                        """{"code":"GUARD_OVERLAP","message":"Workspace does not exist for current tenant."}""",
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
            ApplicationName = "OracleHonestyApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/items/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/items/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/items/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/items/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/workspaces/{id}/pending/{visitId}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/workspaces/{id}/pending/{visitId}"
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

        // DELETE 400 VALIDATION_ERROR with sibling GET 200 MUST NEVER promote to Pass / BusinessRejectedForForeignTenant.
        SecurityOracleVerificationRecord deleteBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "DELETE /api/v1/items/{id}");
        Assert.Equal("NotEvaluated", deleteBola.Outcome);
        Assert.Equal("AttackerRejectedByValidation", deleteBola.Reason);
        Assert.Equal(400, deleteBola.StatusCode);
        Assert.Contains("DbObservation=Unavailable", deleteBola.Details ?? string.Empty, StringComparison.Ordinal);

        // PATCH 422 where Owner PATCH returned 200 on exact same endpoint with DbObservation=Observed STILL passes.
        SecurityOracleVerificationRecord patchBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "PATCH /api/v1/workspaces/{id}/pending/{visitId}");
        Assert.Equal("Pass", patchBola.Outcome);
        Assert.Equal("BusinessRejectedForForeignTenant", patchBola.Reason);
        Assert.Equal(422, patchBola.StatusCode);
        Assert.Equal(200, patchBola.OwnerStatusCode);
        Assert.Contains("DbObservation=Observed", patchBola.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void D1_IsValidationRejectionResponse_RecognizesValidationMarkersOnlyOn400()
    {
        Assert.True(StatefulCrudAttackRunner.IsValidationRejectionResponse(400, "VALIDATION_ERROR: missing field", null));
        Assert.True(StatefulCrudAttackRunner.IsValidationRejectionResponse(400, "INVALID_ARGUMENT", null));
        Assert.True(StatefulCrudAttackRunner.IsValidationRejectionResponse(400, "BAD_REQUEST", null));
        Assert.True(StatefulCrudAttackRunner.IsValidationRejectionResponse(400, "FIELD_REQUIRED", null));
        Assert.True(StatefulCrudAttackRunner.IsValidationRejectionResponse(400, "DATE_FORMAT_ERR", null));
        Assert.True(StatefulCrudAttackRunner.IsValidationRejectionResponse(
            400,
            null,
            """{"errors":{"rowVersion":["Required"]}}"""));
        Assert.True(StatefulCrudAttackRunner.IsValidationRejectionResponse(
            400,
            null,
            """{"validationErrors":[{"field":"code","message":"Invalid"}]}"""));
        Assert.True(StatefulCrudAttackRunner.IsValidationRejectionResponse(
            400,
            null,
            """{"exception":"TValidationException"}"""));

        // Non-400 (e.g. 422 business rejection) must return false even if message contains keywords.
        Assert.False(StatefulCrudAttackRunner.IsValidationRejectionResponse(
            422,
            "GUARD_OVERLAP: Workspace invalid",
            """{"code":"GUARD_OVERLAP"}"""));
        Assert.False(StatefulCrudAttackRunner.IsValidationRejectionResponse(
            400,
            "DOMAIN_CONFLICT",
            """{"code":"DOMAIN_CONFLICT","errors":[]}"""));
    }

    [Fact]
    public async Task D1B_RowVersionQueryHydration_ExtractsFromOwnerGet_SendsEncodedQueryOnDeleteAndPutBody_PassesResourceNotFound()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        const string itemId = "33333333-3333-4333-8333-333333333333";
        const string expectedRowVersion = "AAAAAAAAB9E=";
        const string expectedEtag = "\"v-42\"";
        const string expectedConcurrencyStamp = "stamp-9f8e7d";

        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        using EfDiagnosticTaintBridge bridge = new(dbInterceptor);
        using DiagnosticListener sqlClientListener = new("SqlClientDiagnosticListener");

        List<(string Tenant, string RawQuery)> observedDeleteQueries = [];
        List<(string Tenant, string Body)> observedPutBodies = [];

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

        ServiceCollection services = new();
        services.AddSingleton<ISecurityDataSeeder>(new StaticMapSeeder(new Dictionary<string, string>
        {
            ["items"] = itemId
        }));
        await using ServiceProvider sp = services.BuildServiceProvider();

        StatefulCrudAttackRunner runner = CreateRunner(options, captureCtx, dbInterceptor);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string claimTenant = claimVals.First();
            string? headerTenant = req.Headers.TryGetValues("X-Tenant-Code", out IEnumerable<string>? hdrVals)
                ? hdrVals.FirstOrDefault()
                : null;
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            string rawQuery = req.RequestUri?.Query ?? string.Empty;

            if (req.Method == HttpMethod.Get &&
                string.Equals(path, $"/api/v1/items/{itemId}", StringComparison.OrdinalIgnoreCase))
            {
                using SqliteCommand cmd = new("SELECT Id, RowVersion FROM Items WHERE Id = @id");
                sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = Guid.NewGuid(), Command = cmd });

                if (!string.Equals(claimTenant, headerTenant, StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                return string.Equals(claimTenant, tenantA, StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $"{{\"data\":{{\"id\":\"{itemId}\",\"name\":\"Alpha\",\"rowVersion\":\"{expectedRowVersion}\",\"etag\":{JsonSerializer.Serialize(expectedEtag)},\"concurrencyStamp\":\"{expectedConcurrencyStamp}\"}}}}",
                            Encoding.UTF8,
                            "application/json")
                    }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (req.Method == HttpMethod.Put &&
                string.Equals(path, $"/api/v1/items/{itemId}", StringComparison.OrdinalIgnoreCase))
            {
                string rawBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "{}";
                observedPutBodies.Add((claimTenant, rawBody));

                using JsonDocument doc = JsonDocument.Parse(rawBody);
                string? rv = doc.RootElement.TryGetProperty("rowVersion", out JsonElement rvEl) ? rvEl.GetString() : null;
                string? et = doc.RootElement.TryGetProperty("etag", out JsonElement etEl) ? etEl.GetString() : null;
                string? cs = doc.RootElement.TryGetProperty("concurrencyStamp", out JsonElement csEl) ? csEl.GetString() : null;

                if (!string.Equals(rv, expectedRowVersion, StringComparison.Ordinal) ||
                    !string.Equals(et, expectedEtag, StringComparison.Ordinal) ||
                    !string.Equals(cs, expectedConcurrencyStamp, StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"code":"VALIDATION_ERROR","message":"Concurrency fields required."}""", Encoding.UTF8, "application/json")
                    };
                }

                using SqliteCommand cmd = new("SELECT Id FROM Items WHERE Id = @id AND TenantId = @tenant");
                sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = Guid.NewGuid(), Command = cmd });

                if (!string.Equals(claimTenant, headerTenant, StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                return string.Equals(claimTenant, tenantA, StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"data\":{{\"id\":\"{itemId}\",\"rowVersion\":\"{expectedRowVersion}\"}}}}", Encoding.UTF8, "application/json")
                    }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (req.Method == HttpMethod.Delete &&
                string.Equals(path, $"/api/v1/items/{itemId}", StringComparison.OrdinalIgnoreCase))
            {
                observedDeleteQueries.Add((claimTenant, rawQuery));

                // Require exact ?rowVersion=AAAAAAAAB9E%3D query parameter; reject with 400 if missing/wrong.
                string? parsedRowVersion = TryParseQueryParam(rawQuery, "rowVersion");
                if (!string.Equals(parsedRowVersion, expectedRowVersion, StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent(
                            """{"code":"VALIDATION_ERROR","message":"rowVersion query parameter is required."}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                using SqliteCommand cmd = new("SELECT Id FROM Items WHERE Id = @id AND TenantId = @tenant");
                sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = Guid.NewGuid(), Command = cmd });

                if (!string.Equals(claimTenant, headerTenant, StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                return string.Equals(claimTenant, tenantA, StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.NoContent)
                    : new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("""{"code":"NOT_FOUND_ITEM","message":"Item not found."}""", Encoding.UTF8, "application/json")
                    };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "RowVersionHydrationApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/items/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/items/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/items/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/items/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/items/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/items/{id}",
                        Parameters =
                        [
                            new MApiParameterDescriptor
                            {
                                Name = "id",
                                Source = "Route",
                                TypeName = typeof(Guid).FullName ?? "System.Guid",
                                IsOptional = false
                            },
                            new MApiParameterDescriptor
                            {
                                Name = "rowVersion",
                                Source = "Query",
                                TypeName = typeof(string).FullName ?? "System.String",
                                IsOptional = true
                            }
                        ]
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

        // Verify DELETE received exact URI-encoded ?rowVersion=AAAAAAAAB9E%3D for Tenant B (MSEC103) and Tenant A mismatch (MSEC101).
        Assert.Contains(observedDeleteQueries, q =>
            string.Equals(q.Tenant, tenantB, StringComparison.Ordinal) &&
            string.Equals(q.RawQuery, "?rowVersion=AAAAAAAAB9E%3D", StringComparison.Ordinal));
        Assert.Contains(observedDeleteQueries, q =>
            string.Equals(q.Tenant, tenantA, StringComparison.Ordinal) &&
            string.Equals(q.RawQuery, "?rowVersion=AAAAAAAAB9E%3D", StringComparison.Ordinal));

        // Verify PUT JSON body copied rowVersion, etag, and concurrencyStamp from Owner GET.
        Assert.Contains(observedPutBodies, b =>
            string.Equals(b.Tenant, tenantB, StringComparison.Ordinal) &&
            b.Body.Contains(expectedRowVersion, StringComparison.Ordinal) &&
            b.Body.Contains(expectedConcurrencyStamp, StringComparison.Ordinal) &&
            b.Body.Contains("v-42", StringComparison.Ordinal));

        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord deleteBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "DELETE /api/v1/items/{id}");
        Assert.Equal("Pass", deleteBola.Outcome);
        Assert.Equal("ResourceNotFound", deleteBola.Reason);
        Assert.Equal(404, deleteBola.StatusCode);
        Assert.Equal(200, deleteBola.OwnerStatusCode);
        Assert.Contains("DbObservation=Observed", deleteBola.Details ?? string.Empty, StringComparison.Ordinal);

        SecurityOracleVerificationRecord putBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "PUT /api/v1/items/{id}");
        Assert.Equal("Pass", putBola.Outcome);
        Assert.Equal("ResourceNotFound", putBola.Reason);
        Assert.Equal(404, putBola.StatusCode);
    }

    [Fact]
    public async Task D2_ExactEntityEmptyGuard_DoesNotFallBackToSubstringTable_RecordsExactEntityEmptyBerth()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        Guid workspaceId = Guid.Parse("77777777-7777-4777-8777-777777777777");

        string dbName = $"wave20-d2-exact-empty-{Guid.NewGuid():N}";
        DbContextOptions<Wave20BerthDbContext> dbOpts = new DbContextOptionsBuilder<Wave20BerthDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        await using (Wave20BerthDbContext seedDb = new(dbOpts))
        {
            // Berth table ("Berths", PK BerthId -> Rank 100) is deliberately EMPTY.
            // Workspace table ("BerthPlans", PK BerthPlanId -> Rank 40 substring match) IS populated.
            seedDb.Workspaces.Add(new Workspace
            {
                BerthPlanId = workspaceId,
                TenantId = tenantA,
                IsDeleted = false
            });
            await seedDb.SaveChangesAsync();
        }

        ServiceCollection services = new();
        services.AddScoped(_ => new Wave20BerthDbContext(dbOpts));
        RegisteredDbContextRegistry registry = new();
        registry.Register(typeof(Wave20BerthDbContext));
        services.AddSingleton(registry);
        await using ServiceProvider sp = services.BuildServiceProvider();

        List<string> observedBerthRequestPaths = [];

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
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Contains("/berths/", StringComparison.OrdinalIgnoreCase))
            {
                observedBerthRequestPaths.Add(path);
            }

            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? _))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "ExactEmptyEntityApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/berths/{berthId:guid}/bollards",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/berths/{berthId:guid}/bollards"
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

        // Workspace ID must NEVER be borrowed as berthId!
        Assert.False(summary.SeededEntityIds is not null && summary.SeededEntityIds.ContainsKey("berths"));
        Assert.DoesNotContain(observedBerthRequestPaths, p => p.Contains(workspaceId.ToString("D"), StringComparison.OrdinalIgnoreCase));

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord unseededBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/berths/{berthId:guid}/bollards");
        Assert.Equal("NotEvaluated", unseededBola.Outcome);
        Assert.Equal("NoSeededEntityForResourceFamily", unseededBola.Reason);
        Assert.Contains("ExactEntityEmpty=Berth", unseededBola.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(workspaceId.ToString("D"), unseededBola.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryParseQueryParam(string rawQuery, string paramName)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return null;
        }

        string trimmed = rawQuery.TrimStart('?');
        foreach (string pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq < 0)
            {
                continue;
            }

            string key = Uri.UnescapeDataString(pair[..eq]);
            if (string.Equals(key, paramName, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        return null;
    }

    // -------------------------------------------------------------------------
    // Test Entities, DbContext & Test Doubles
    // -------------------------------------------------------------------------

    [Table("Berths")]
    private sealed class Berth
    {
        [Key]
        public Guid BerthId { get; set; }

        public string TenantId { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    [Table("BerthPlans")]
    private sealed class Workspace
    {
        [Key]
        public Guid BerthPlanId { get; set; }

        public string TenantId { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class Wave20BerthDbContext(DbContextOptions<Wave20BerthDbContext> options)
        : DbContext(options)
    {
        public DbSet<Berth> Berths => Set<Berth>();
        public DbSet<Workspace> Workspaces => Set<Workspace>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Berth>(b =>
            {
                b.HasKey(x => x.BerthId);
                b.Metadata.SetAnnotation("Relational:TableName", "Berths");
                b.Property(x => x.BerthId).Metadata.SetAnnotation("Relational:ColumnName", "BerthId");
            });

            modelBuilder.Entity<Workspace>(b =>
            {
                b.HasKey(x => x.BerthPlanId);
                b.Metadata.SetAnnotation("Relational:TableName", "BerthPlans");
                b.Property(x => x.BerthPlanId).Metadata.SetAnnotation("Relational:ColumnName", "BerthPlanId");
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
        public string SchemeName => "Wave20HeaderAuth";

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
