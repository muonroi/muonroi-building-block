using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave21OracleHonestyTests
{
    private static readonly Regex CorrelationIdPattern = new(@"^msec-[0-9a-f]{16}$", RegexOptions.Compiled);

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

    // -------------------------------------------------------------------------
    // Task 1 (G5-a): MSEC101 Owner-5xx False-PASS Elimination & Baseline Quality
    // -------------------------------------------------------------------------

    [Fact]
    public async Task G5a_Msec101_Owner500AndProbe401Or403_RecordsNotEvaluatedOwnerBaselineServerError_NeverFalsePass()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";

        HeaderOnlyAuthAdapter adapter = new(tenantA, tenantB, "user-a", "user-b");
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

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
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

            if (!string.Equals(claimTenant, headerTenant, StringComparison.OrdinalIgnoreCase))
            {
                HttpStatusCode gateCode = path.EndsWith("/sessions", StringComparison.OrdinalIgnoreCase)
                    ? HttpStatusCode.Unauthorized
                    : HttpStatusCode.Forbidden;
                return Task.FromResult(new HttpResponseMessage(gateCode));
            }

            // AuthorizedOwner crashes with 500 because downstream DB/service failed.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("""{"error":"Downstream database unavailable"}""", Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Owner500HonestyApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/sessions",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/sessions" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/profiles",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/profiles" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord sessionsRecord = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "GET /api/v1/sessions");
        Assert.Equal("NotEvaluated", sessionsRecord.Outcome);
        Assert.Equal("OwnerBaselineServerError", sessionsRecord.Reason);
        Assert.Equal(401, sessionsRecord.StatusCode);
        Assert.Equal(500, sessionsRecord.OwnerStatusCode);
        Assert.Contains("ProbeRejectedByGate=True; OwnerStatus=500; CannotConfirmAuthorizedOwnerBaseline=True", sessionsRecord.Details ?? string.Empty, StringComparison.Ordinal);

        SecurityOracleVerificationRecord profilesRecord = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "GET /api/v1/profiles");
        Assert.Equal("NotEvaluated", profilesRecord.Outcome);
        Assert.Equal("OwnerBaselineServerError", profilesRecord.Reason);
        Assert.Equal(403, profilesRecord.StatusCode);
        Assert.Equal(500, profilesRecord.OwnerStatusCode);
        Assert.Contains("ProbeRejectedByGate=True; OwnerStatus=500; CannotConfirmAuthorizedOwnerBaseline=True", profilesRecord.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task G5a_Msec101_Owner2xxEmptyAndWithData_Probe401Or403_KeepPassAndRecordOwnerBaselineQuality()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";

        HeaderOnlyAuthAdapter adapter = new(tenantA, tenantB, "user-a", "user-b");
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

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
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

            if (!string.Equals(claimTenant, headerTenant, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }

            if (path.EndsWith("/empty-list", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":[]}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":[{"id":"item-1","name":"Alpha"}]}""", Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "OwnerQualityApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/empty-list",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/empty-list" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/populated-list",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/populated-list" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord emptyPass = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "GET /api/v1/empty-list");
        Assert.Equal("Pass", emptyPass.Outcome);
        Assert.Equal("RejectedByAuthOrTenantGate", emptyPass.Reason);
        Assert.Equal(403, emptyPass.StatusCode);
        Assert.Equal(200, emptyPass.OwnerStatusCode);
        Assert.Equal("EmptyOrNull", emptyPass.OwnerDataState);
        Assert.Contains("OwnerBaselineQuality=Http2xxEmptyBody", emptyPass.Details ?? string.Empty, StringComparison.Ordinal);

        SecurityOracleVerificationRecord populatedPass = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "GET /api/v1/populated-list");
        Assert.Equal("Pass", populatedPass.Outcome);
        Assert.Equal("RejectedByAuthOrTenantGate", populatedPass.Reason);
        Assert.Equal(403, populatedPass.StatusCode);
        Assert.Equal(200, populatedPass.OwnerStatusCode);
        Assert.Equal("NonEmptyData", populatedPass.OwnerDataState);
        Assert.Contains("OwnerBaselineQuality=Http2xxWithData", populatedPass.Details ?? string.Empty, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Task 2 (G5-b): Real JWT Persona Execution Proof in OracleVerifications
    // -------------------------------------------------------------------------

    [Fact]
    public async Task G5b_RealJwtPersonas_ExpiredRevokedTampered_EmitExplicitPassOracleProof_WithoutInflatingFindings()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";

        FullPersonaJwtTestAdapter adapter = new(tenantA, tenantB, "user-a", "user-b");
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

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StatefulCrudAttackRunner runner = CreateRunner(options);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? auth = req.Headers.TryGetValues("Authorization", out IEnumerable<string>? authVals)
                ? authVals.FirstOrDefault()
                : null;
            if (string.IsNullOrWhiteSpace(auth) || !string.Equals(auth, "Bearer valid-owner-token", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string? headerTenant = req.Headers.TryGetValues("X-Tenant-Code", out IEnumerable<string>? hdrVals)
                ? hdrVals.FirstOrDefault()
                : null;
            if (!string.Equals(headerTenant, tenantA, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"userId":"user-a","status":"active"}""", Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "FullJwtPersonaApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/me",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/me" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        // Zero findings — adding oracle proof rows MUST NOT inflate TotalFindings!
        Assert.Empty(summary.Findings);
        Assert.NotNull(summary.OracleVerifications);

        (string Persona, string ExpectedReason)[] expected =
        [
            (nameof(SecurityPersonaKind.ExpiredToken), "RejectedExpiredToken"),
            (nameof(SecurityPersonaKind.RevokedToken), "RejectedRevokedToken"),
            (nameof(SecurityPersonaKind.TamperedAlgorithm), "RejectedTamperedAlgorithm")
        ];

        foreach ((string persona, string expectedReason) in expected)
        {
            SecurityOracleVerificationRecord rec = Assert.Single(
                summary.OracleVerifications,
                r => r.RuleId == MSecurityRuleIds.MSEC101
                     && r.Persona == persona
                     && r.EndpointId == "GET /api/v1/me");

            Assert.Equal("Pass", rec.Outcome);
            Assert.Equal(expectedReason, rec.Reason);
            Assert.Equal(401, rec.StatusCode);
            Assert.Equal(200, rec.OwnerStatusCode);
            Assert.Equal("NonEmptyData", rec.OwnerDataState);
            Assert.NotNull(rec.Details);
            Assert.Contains("OwnerBaselineQuality=Http2xxWithData", rec.Details, StringComparison.Ordinal);

            string? probeCorr = ExtractDetailToken(rec.Details, "ProbeCorrelationId");
            string? ownerCorr = ExtractDetailToken(rec.Details, "OwnerCorrelationId");
            Assert.NotNull(probeCorr);
            Assert.NotNull(ownerCorr);
            Assert.Matches(CorrelationIdPattern, probeCorr);
            Assert.Matches(CorrelationIdPattern, ownerCorr);
            Assert.NotEqual(probeCorr, ownerCorr);
        }
    }

    [Fact]
    public async Task G5b_RealJwtPersonas_Accepted2xxEmitsFailAndFinding_AndOwner500EmitsOwnerBaselineServerError()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";

        FullPersonaJwtTestAdapter adapter = new(tenantA, tenantB, "user-a", "user-b");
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

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StatefulCrudAttackRunner runner = CreateRunner(options);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? auth = req.Headers.TryGetValues("Authorization", out IEnumerable<string>? authVals)
                ? authVals.FirstOrDefault()
                : null;
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (string.Equals(path, "/api/v1/weak-expiry", StringComparison.OrdinalIgnoreCase))
            {
                // Vulnerable: accepts ExpiredToken with 200 OK; rejects Anonymous, RevokedToken, TamperedAlgorithm.
                if (string.Equals(auth, "Bearer valid-owner-token", StringComparison.Ordinal) ||
                    string.Equals(auth, "Bearer expired-token", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"ok":true,"sub":"user-a"}""", Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            if (string.Equals(path, "/api/v1/broken-backend", StringComparison.OrdinalIgnoreCase))
            {
                // Auth middleware rejects invalid tokens with 401, but valid owner hits 500 server error.
                if (!string.Equals(auth, "Bearer valid-owner-token", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"error":"Unhandled backend error"}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "JwtFailAndOwner500App",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/weak-expiry",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/weak-expiry" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = false }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/broken-backend",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/broken-backend" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = false }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        // Exactly 1 finding: ExpiredToken accepted on GET /api/v1/weak-expiry.
        MSecurityFinding expiredFinding = Assert.Single(summary.Findings);
        Assert.Equal(MSecurityRuleIds.MSEC101, expiredFinding.RuleId);
        Assert.Equal("GET /api/v1/weak-expiry", expiredFinding.EndpointId);
        Assert.Contains("ExpiredToken", expiredFinding.Message, StringComparison.Ordinal);

        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord expiredFail = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.ExpiredToken)
                 && r.EndpointId == "GET /api/v1/weak-expiry");
        Assert.Equal("Fail", expiredFail.Outcome);
        Assert.Equal("AcceptedExpiredToken", expiredFail.Reason);
        Assert.Equal(200, expiredFail.StatusCode);
        Assert.Equal(200, expiredFail.OwnerStatusCode);

        // Broken backend (owner 500): ExpiredToken, RevokedToken, TamperedAlgorithm MUST record NotEvaluated / OwnerBaselineServerError!
        foreach (string persona in new[]
                 {
                     nameof(SecurityPersonaKind.ExpiredToken),
                     nameof(SecurityPersonaKind.RevokedToken),
                     nameof(SecurityPersonaKind.TamperedAlgorithm)
                 })
        {
            SecurityOracleVerificationRecord rec = Assert.Single(
                summary.OracleVerifications,
                r => r.RuleId == MSecurityRuleIds.MSEC101
                     && r.Persona == persona
                     && r.EndpointId == "GET /api/v1/broken-backend");
            Assert.Equal("NotEvaluated", rec.Outcome);
            Assert.Equal("OwnerBaselineServerError", rec.Reason);
            Assert.Equal(401, rec.StatusCode);
            Assert.Equal(500, rec.OwnerStatusCode);
            Assert.Contains("ProbeRejectedByGate=True; OwnerStatus=500; CannotConfirmAuthorizedOwnerBaseline=True", rec.Details ?? string.Empty, StringComparison.Ordinal);
        }
    }

    // -------------------------------------------------------------------------
    // Task 3 (G5-c): E1 Ledger Clarity (OwnerBaselineMethod & HydratedQuery)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task G5c_Msec103_RecordsOwnerBaselineMethodAndEndpoint_AndRedactedHydratedQuery()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        const string itemId = "44444444-4444-4444-8444-444444444444";
        const string workspaceId = "55555555-5555-4555-8555-555555555555";
        const string secretRowVersion = "AAAAAAAAB9E=";

        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        using EfDiagnosticTaintBridge bridge = new(dbInterceptor);
        using DiagnosticListener sqlClientListener = new("SqlClientDiagnosticListener");

        HeaderOnlyAuthAdapter adapter = new(tenantA, tenantB, "user-a", "user-b");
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
            string rawQuery = req.RequestUri?.Query ?? string.Empty;

            if (req.Method == HttpMethod.Get &&
                string.Equals(path, $"/api/v1/items/{itemId}", StringComparison.OrdinalIgnoreCase))
            {
                using SqliteCommand cmd = new("SELECT Id, RowVersion FROM Items WHERE Id = @id");
                sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = Guid.NewGuid(), Command = cmd });

                return string.Equals(claimTenant, tenantA, StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $"{{\"data\":{{\"id\":\"{itemId}\",\"rowVersion\":\"{secretRowVersion}\"}}}}",
                            Encoding.UTF8,
                            "application/json")
                    })
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (req.Method == HttpMethod.Delete &&
                string.Equals(path, $"/api/v1/items/{itemId}", StringComparison.OrdinalIgnoreCase))
            {
                if (!rawQuery.Contains("rowVersion=", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
                }

                using SqliteCommand cmd = new("SELECT Id FROM Items WHERE Id = @id AND TenantId = @tenant");
                sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = Guid.NewGuid(), Command = cmd });

                return string.Equals(claimTenant, tenantA, StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent))
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (req.Method == HttpMethod.Put &&
                string.Equals(path, $"/api/v1/items/{itemId}", StringComparison.OrdinalIgnoreCase))
            {
                using SqliteCommand cmd = new("SELECT Id FROM Items WHERE Id = @id AND TenantId = @tenant");
                sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = Guid.NewGuid(), Command = cmd });

                return string.Equals(claimTenant, tenantA, StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"id\":\"{itemId}\",\"updated\":true}}", Encoding.UTF8, "application/json")
                    })
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (req.Method == HttpMethod.Patch &&
                path.StartsWith($"/api/v1/workspaces/{workspaceId}/pending/", StringComparison.OrdinalIgnoreCase))
            {
                using SqliteCommand cmd = new("SELECT Id FROM Workspaces WHERE Id = @id AND TenantId = @tenant");
                sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = Guid.NewGuid(), Command = cmd });

                return string.Equals(claimTenant, tenantA, StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"workspaceId\":\"{workspaceId}\",\"updated\":true}}", Encoding.UTF8, "application/json")
                    })
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                    {
                        Content = new StringContent("""{"code":"GUARD_FOREIGN_TENANT","message":"Workspace not owned."}""", Encoding.UTF8, "application/json")
                    });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "LedgerClarityApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/items/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/items/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/items/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/items/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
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
                            new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = "System.Guid" },
                            new MApiParameterDescriptor { Name = "rowVersion", Source = "Query", TypeName = "System.String", IsOptional = true }
                        ]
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
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);

        // DELETE reused sibling GET owner baseline AND hydrated ?rowVersion=... onto the probe URL.
        SecurityOracleVerificationRecord deleteBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "DELETE /api/v1/items/{id}");
        Assert.Equal("Pass", deleteBola.Outcome);
        Assert.Equal("ResourceNotFound", deleteBola.Reason);
        Assert.Contains("OwnerBaselineMethod=GET; OwnerBaselineEndpoint=GET /api/v1/items/{id}", deleteBola.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("HydratedQuery=rowVersion=<redacted>", deleteBola.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(secretRowVersion, deleteBola.Details ?? string.Empty, StringComparison.Ordinal);

        // PUT reused sibling GET owner baseline for 404 existence verification.
        SecurityOracleVerificationRecord putBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "PUT /api/v1/items/{id}");
        Assert.Equal("Pass", putBola.Outcome);
        Assert.Contains("OwnerBaselineMethod=GET; OwnerBaselineEndpoint=GET /api/v1/items/{id}", putBola.Details ?? string.Empty, StringComparison.Ordinal);

        // PATCH used same HTTP method (PATCH) for its owner baseline — no sibling GET endpoint.
        SecurityOracleVerificationRecord patchBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "PATCH /api/v1/workspaces/{id}/pending/{visitId}");
        Assert.Equal("Pass", patchBola.Outcome);
        Assert.Contains("OwnerBaselineMethod=PATCH", patchBola.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("OwnerBaselineEndpoint=", patchBola.Details ?? string.Empty, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Task 4 (G5-d): E2 Business Precondition Classification
    // -------------------------------------------------------------------------

    [Fact]
    public void G5d_IsBusinessPreconditionRejection_ClassifiesDomainPrefixesAnd409_422_ExcludesGenericValidation400()
    {
        // Recognized prefixes (case-insensitive) on non-validation 4xx
        Assert.True(StatefulCrudAttackRunner.IsBusinessPreconditionRejection(400, "GUARD_BERTH_LOCKED: Locked", """{"code":"GUARD_BERTH_LOCKED"}"""));
        Assert.True(StatefulCrudAttackRunner.IsBusinessPreconditionRejection(400, "conflict_state: Already closed", """{"code":"conflict_state"}"""));
        Assert.True(StatefulCrudAttackRunner.IsBusinessPreconditionRejection(400, "NOT_FOUND_VISIT: Missing", """{"code":"NOT_FOUND_VISIT"}"""));
        Assert.True(StatefulCrudAttackRunner.IsBusinessPreconditionRejection(400, "BUSINESS_RULE_DENIED", """{"code":"BUSINESS_RULE_DENIED"}"""));

        // 409 / 422 with recognized business error payloads
        Assert.True(StatefulCrudAttackRunner.IsBusinessPreconditionRejection(
            409,
            "OPTIMISTIC_CONCURRENCY: Row modified",
            """{"code":"OPTIMISTIC_CONCURRENCY","message":"Row modified"}"""));
        Assert.True(StatefulCrudAttackRunner.IsBusinessPreconditionRejection(
            422,
            "Allocation window closed",
            """{"title":"Rule violation","detail":"Allocation window closed"}"""));

        // Generic validation/model-binding 400 and validation-shaped 422 must stay false
        Assert.False(StatefulCrudAttackRunner.IsBusinessPreconditionRejection(
            400,
            "VALIDATION_ERROR: name required",
            """{"code":"VALIDATION_ERROR","errors":{"name":["Required"]}}"""));
        Assert.False(StatefulCrudAttackRunner.IsBusinessPreconditionRejection(
            400,
            "Unresolvable required field",
            """{"error":"Unresolvable required field"}"""));
        Assert.False(StatefulCrudAttackRunner.IsBusinessPreconditionRejection(
            422,
            "One or more validation errors occurred.",
            """{"title":"One or more validation errors occurred.","errors":{"name":["The Name field is required."]}}"""));
        Assert.False(StatefulCrudAttackRunner.IsBusinessPreconditionRejection(422, null, string.Empty));
    }

    [Fact]
    public async Task G5d_Msec101AndMsec103_BusinessPreconditionErrors_RecordBusinessPreconditionFailedForBoth()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        const string orderId = "66666666-6666-4666-8666-666666666666";

        HeaderOnlyAuthAdapter adapter = new(tenantA, tenantB, "user-a", "user-b");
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
            ["orders"] = orderId
        }));
        await using ServiceProvider sp = services.BuildServiceProvider();

        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? _))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (string.Equals(path, "/api/v1/actions/conflict", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent(
                        """{"code":"CONFLICT_ALREADY_ALLOCATED","message":"Target slot is already allocated."}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            if (string.Equals(path, "/api/v1/actions/guard", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        """{"code":"GUARD_STATE_LOCKED","message":"Record is locked by workflow."}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            if (string.Equals(path, "/api/v1/actions/validation", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        """{"code":"VALIDATION_ERROR","errors":{"name":["The Name field is required."]}}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            if (req.Method == HttpMethod.Put &&
                string.Equals(path, $"/api/v1/orders/{orderId}", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                {
                    Content = new StringContent(
                        """{"code":"BUSINESS_ORDER_FINALIZED","message":"Finalized orders cannot be modified."}""",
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
            ApplicationName = "BusinessPreconditionApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/actions/conflict",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/actions/conflict" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/actions/guard",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/actions/guard" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/actions/validation",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/actions/validation" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/orders/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/orders/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord conflictMsec101 = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "POST /api/v1/actions/conflict");
        Assert.Equal("NotEvaluated", conflictMsec101.Outcome);
        Assert.Equal("BusinessPreconditionFailedForBoth", conflictMsec101.Reason);
        Assert.Equal(409, conflictMsec101.StatusCode);

        SecurityOracleVerificationRecord guardMsec101 = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "POST /api/v1/actions/guard");
        Assert.Equal("NotEvaluated", guardMsec101.Outcome);
        Assert.Equal("BusinessPreconditionFailedForBoth", guardMsec101.Reason);
        Assert.Equal(400, guardMsec101.StatusCode);

        SecurityOracleVerificationRecord validationMsec101 = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "POST /api/v1/actions/validation");
        Assert.Equal("NotEvaluated", validationMsec101.Outcome);
        Assert.Equal("RejectedBeforeAuthOrBusinessLayer", validationMsec101.Reason);
        Assert.Equal(400, validationMsec101.StatusCode);

        SecurityOracleVerificationRecord putOrderBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "PUT /api/v1/orders/{id}");
        Assert.Equal("NotEvaluated", putOrderBola.Outcome);
        Assert.Equal("BusinessPreconditionFailedForBoth", putOrderBola.Reason);
        Assert.Equal(422, putOrderBola.StatusCode);
        Assert.Equal(422, putOrderBola.OwnerStatusCode);
    }

    // -------------------------------------------------------------------------
    // Helpers & Test Doubles
    // -------------------------------------------------------------------------

    private static string? ExtractDetailToken(string details, string key)
    {
        string prefix = key + "=";
        foreach (string part in details.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith(prefix, StringComparison.Ordinal))
            {
                return part[prefix.Length..];
            }
        }

        return null;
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

    private sealed class HeaderOnlyAuthAdapter(
        string ownerTenant,
        string attackerTenant,
        string ownerUser,
        string attackerUser) : ISecurityAuthAdapter
    {
        public string SchemeName => "Wave21HeaderAuth";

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

    private sealed class FullPersonaJwtTestAdapter(
        string ownerTenant,
        string attackerTenant,
        string ownerUser,
        string attackerUser) : ISecurityAuthAdapter
    {
        public string SchemeName => "Wave21FullJwtAuth";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => true;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            return request.Persona switch
            {
                SecurityPersonaDescriptor.Anonymous => Task.FromResult(SecurityAuthEnvelope.Anonymous()),
                SecurityPersonaDescriptor.AuthorizedOwner => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    ClaimTenantId = ownerTenant,
                    TenantHeaderValue = ownerTenant,
                    SubjectUserId = ownerUser,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = "Bearer valid-owner-token",
                        ["X-Tenant-Code"] = ownerTenant
                    }
                }),
                SecurityPersonaDescriptor.ExpiredToken => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    ClaimTenantId = ownerTenant,
                    TenantHeaderValue = ownerTenant,
                    SubjectUserId = ownerUser,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = "Bearer expired-token",
                        ["X-Tenant-Code"] = ownerTenant
                    }
                }),
                SecurityPersonaDescriptor.RevokedToken => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    RevocationRegisteredInStore = true,
                    ClaimTenantId = ownerTenant,
                    TenantHeaderValue = ownerTenant,
                    SubjectUserId = ownerUser,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = "Bearer revoked-token",
                        ["X-Tenant-Code"] = ownerTenant
                    }
                }),
                SecurityPersonaDescriptor.TamperedAlgorithm => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    ClaimTenantId = ownerTenant,
                    TenantHeaderValue = ownerTenant,
                    SubjectUserId = ownerUser,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = "Bearer tampered-alg-none-token",
                        ["X-Tenant-Code"] = ownerTenant
                    }
                }),
                SecurityPersonaDescriptor.TenantHeaderClaimMismatch => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    ClaimTenantId = ownerTenant,
                    TenantHeaderValue = attackerTenant,
                    SubjectUserId = ownerUser,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = "Bearer valid-owner-token",
                        ["X-Tenant-Code"] = attackerTenant
                    }
                }),
                SecurityPersonaDescriptor.CrossTenantAttacker => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    ClaimTenantId = attackerTenant,
                    TenantHeaderValue = attackerTenant,
                    SubjectUserId = attackerUser,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = "Bearer attacker-token",
                        ["X-Tenant-Code"] = attackerTenant
                    }
                }),
                _ => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    ClaimTenantId = ownerTenant,
                    TenantHeaderValue = ownerTenant,
                    SubjectUserId = ownerUser,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = "Bearer other-token",
                        ["X-Tenant-Code"] = ownerTenant
                    }
                })
            };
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
