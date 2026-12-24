using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Logging.Abstractions;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave23OracleAndSessionCanaryTests
{
    private const string EnvironmentHealthGapsPropertyKey = "Muonroi.SecurityTesting.EnvironmentHealthGaps";

    private static StatefulCrudAttackRunner CreateRunner(
        EnterpriseSecurityAuditOptions? options = null,
        SecurityProbeCaptureContext? captureCtx = null,
        DbCommandTaintInterceptor? dbInterceptor = null,
        IMLog<StatefulCrudAttackRunner>? logger = null)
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
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null,
            logger);
    }

    // -------------------------------------------------------------------------
    // I1 #5 Mandatory Regression Test (In-Process ASP.NET Core App)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task I1_5_StatefulSessionApp_EndNowWithoutRecovery_NeverEmitsFalsePass_RecordsOwnerBaselineRejected()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";

        await using StatefulSessionTestApp app = await StatefulSessionTestApp.StartAsync(tenantA);
        StatefulSessionAuthAdapter adapter = new(app.SessionStore, tenantA, tenantB, "user-a", "user-b", enableRecovery: false);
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

        CapturingMLog logger = new();
        StatefulCrudAttackRunner runner = CreateRunner(options, logger: logger);
        StubHostContext hostCtx = new(app.Services, app.CreateClient);

        MApiSecurityGraph graph = BuildStatefulSessionGraph();
        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);

        // Session was killed by POST /api/v1/session/end-now (NOT named logout) and NOT recovered.
        // Without recovery, GET /api/v1/items owner baseline returns 401 -> NEVER emit Pass!
        List<SecurityOracleVerificationRecord> itemsRecords =
        [
            .. summary.OracleVerifications.Where(static r => r.EndpointId == "GET /api/v1/items")
        ];
        Assert.NotEmpty(itemsRecords);
        Assert.DoesNotContain(itemsRecords, static r => string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase));

        SecurityOracleVerificationRecord mismatchRecord = Assert.Single(
            itemsRecords,
            static r => r.RuleId == MSecurityRuleIds.MSEC101 &&
                        r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch));
        Assert.Equal("NotEvaluated", mismatchRecord.Outcome);
        Assert.Equal("OwnerBaselineRejected", mismatchRecord.Reason);
        Assert.Equal(401, mismatchRecord.OwnerStatusCode);
        Assert.Contains("OwnerStatus=401; CannotConfirmAuthorizedOwnerBaseline=True", mismatchRecord.Details ?? string.Empty, StringComparison.Ordinal);

        foreach (string tokenPersona in new[]
        {
            nameof(SecurityPersonaKind.ExpiredToken),
            nameof(SecurityPersonaKind.RevokedToken),
            nameof(SecurityPersonaKind.TamperedAlgorithm)
        })
        {
            SecurityOracleVerificationRecord tokenRec = Assert.Single(
                itemsRecords,
                r => r.RuleId == MSecurityRuleIds.MSEC101 && r.Persona == tokenPersona);
            Assert.Equal("NotEvaluated", tokenRec.Outcome);
            Assert.Equal("OwnerBaselineRejected", tokenRec.Reason);
            Assert.Equal(401, tokenRec.OwnerStatusCode);
            Assert.Contains("OwnerStatus=401; CannotConfirmAuthorizedOwnerBaseline=True", tokenRec.Details ?? string.Empty, StringComparison.Ordinal);
        }

        // Dynamic canary MUST have logged the session-invalidation warning even for /api/v1/session/end-now.
        Assert.Contains(
            logger.Warnings,
            static w => w.Contains("POST /api/v1/session/end-now", StringComparison.Ordinal) &&
                        w.Contains("Dynamic session-invalidation canary", StringComparison.Ordinal));
    }

    [Fact]
    public async Task I1_5_StatefulSessionApp_EndNowWithDynamicCanaryAndRecovery_CatchesMissingTenantCheckAsMsec101()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";

        await using StatefulSessionTestApp app = await StatefulSessionTestApp.StartAsync(tenantA);
        StatefulSessionAuthAdapter adapter = new(app.SessionStore, tenantA, tenantB, "user-a", "user-b", enableRecovery: true);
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

        CapturingMLog logger = new();
        StatefulCrudAttackRunner runner = CreateRunner(options, logger: logger);
        StubHostContext hostCtx = new(app.Services, app.CreateClient);

        MApiSecurityGraph graph = BuildStatefulSessionGraph();
        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        // Dynamic canary detected /api/v1/session/end-now invalidating the session and triggered recovery!
        Assert.True(adapter.RecoveryCount >= 1, $"Expected dynamic session recovery to run at least once, got {adapter.RecoveryCount}.");

        // The missing tenant header/claim check on GET /api/v1/items MUST be caught as Critical MSEC101 (NEVER Pass!).
        MSecurityFinding tenantFinding = Assert.Single(
            summary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC101 &&
                        f.EndpointId == "GET /api/v1/items" &&
                        f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));
        Assert.Equal(MSecuritySeverity.Critical, tenantFinding.Severity);

        Assert.NotNull(summary.OracleVerifications);
        Assert.DoesNotContain(
            summary.OracleVerifications,
            static r => r.EndpointId == "GET /api/v1/items" &&
                        r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch) &&
                        string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase));

        // Token lifecycle probes on GET /api/v1/items ran against a live 200 owner baseline and passed honestly.
        foreach (string tokenPersona in new[]
        {
            nameof(SecurityPersonaKind.ExpiredToken),
            nameof(SecurityPersonaKind.RevokedToken),
            nameof(SecurityPersonaKind.TamperedAlgorithm)
        })
        {
            SecurityOracleVerificationRecord tokenRec = Assert.Single(
                summary.OracleVerifications,
                r => r.RuleId == MSecurityRuleIds.MSEC101 &&
                     r.EndpointId == "GET /api/v1/items" &&
                     r.Persona == tokenPersona);
            Assert.Equal("Pass", tokenRec.Outcome);
            Assert.Equal(200, tokenRec.OwnerStatusCode);
        }

        // Post-run recovery MUST leave the owner session alive for downstream simulation modules.
        Assert.True(app.SessionStore.IsActive(adapter.CurrentOwnerToken));
    }

    // -------------------------------------------------------------------------
    // I1-A: Owner 400 Without Auth-Passed Proof -> OwnerBaselineClientError
    // -------------------------------------------------------------------------

    [Fact]
    public async Task I1a_Owner400WithoutAuthGatePassedProof_RecordsNotEvaluatedOwnerBaselineClientError_NeverFalsePass()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        const string itemId = "11111111-1111-4111-8111-111111111111";
        const string provedId = "22222222-2222-4222-8222-222222222222";

        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        using EfDiagnosticTaintBridge bridge = new(dbInterceptor);
        using DiagnosticListener sqlClientListener = new("SqlClientDiagnosticListener");

        FullPersonaAuthAdapter adapter = new(tenantA, tenantB, "user-a", "user-b");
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
            ["unproved"] = itemId,
            ["proved"] = provedId
        }));
        await using ServiceProvider sp = services.BuildServiceProvider();

        StatefulCrudAttackRunner runner = CreateRunner(options, captureCtx, dbInterceptor);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? auth = req.Headers.TryGetValues("Authorization", out IEnumerable<string>? authVals)
                ? authVals.FirstOrDefault()
                : null;
            string? headerTenant = req.Headers.TryGetValues("X-Tenant-Code", out IEnumerable<string>? hdrVals)
                ? hdrVals.FirstOrDefault()
                : null;
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (!string.Equals(auth, "Bearer valid-owner-token", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            if (!string.Equals(headerTenant, tenantA, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }

            // /unproved/{id}: Owner gets generic 400 with ZERO SQL activity (cannot prove owner passed auth gate).
            if (path.Contains("/unproved/", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"message":"Bad request"}""", Encoding.UTF8, "application/json")
                });
            }

            // /proved/{id}: Owner executes a real SQL read BEFORE returning 400 -> concrete AuthGatePassedProof!
            using SqliteCommand cmd = new("SELECT Id FROM ProvedItems WHERE Id = @id");
            sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = Guid.NewGuid(), Command = cmd });

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"message":"Domain input invalid"}""", Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Owner400HonestyApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/unproved/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/unproved/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/proved/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/proved/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);

        // /unproved/{id}: MSEC101 (Expired, Revoked, Tampered, TenantHeaderClaimMismatch) AND MSEC103 (CrossTenantAttacker)
        // MUST ALL be NotEvaluated / OwnerBaselineClientError — ZERO false Pass!
        foreach ((string ruleId, string persona) in new[]
        {
            (MSecurityRuleIds.MSEC101, nameof(SecurityPersonaKind.ExpiredToken)),
            (MSecurityRuleIds.MSEC101, nameof(SecurityPersonaKind.RevokedToken)),
            (MSecurityRuleIds.MSEC101, nameof(SecurityPersonaKind.TamperedAlgorithm)),
            (MSecurityRuleIds.MSEC101, nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)),
            (MSecurityRuleIds.MSEC103, nameof(SecurityPersonaKind.CrossTenantAttacker))
        })
        {
            SecurityOracleVerificationRecord rec = Assert.Single(
                summary.OracleVerifications,
                r => r.RuleId == ruleId &&
                     r.Persona == persona &&
                     r.EndpointId == "GET /api/v1/unproved/{id}");
            Assert.Equal("NotEvaluated", rec.Outcome);
            Assert.Equal("OwnerBaselineClientError", rec.Reason);
            Assert.Equal(400, rec.OwnerStatusCode);
            Assert.Contains("OwnerStatus=400; CannotConfirmAuthGatePassed=True", rec.Details ?? string.Empty, StringComparison.Ordinal);
        }

        // /proved/{id}: Owner ran real SQL before returning 400 -> AuthGatePassedProof=True -> auth-gate 401/403 still Passes!
        SecurityOracleVerificationRecord provedMismatch = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC101 &&
                        r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch) &&
                        r.EndpointId == "GET /api/v1/proved/{id}");
        Assert.Equal("Pass", provedMismatch.Outcome);
        Assert.Equal("RejectedByAuthOrTenantGate", provedMismatch.Reason);
    }

    // -------------------------------------------------------------------------
    // I1-C: SystemicOwnerBaselineRejected + Structured Telemetry
    // -------------------------------------------------------------------------

    [Fact]
    public async Task I1c_SystemicOwnerBaselineRejected_AtOrAbove50Percent_EmitsHealthGapAndTelemetry()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";

        FullPersonaAuthAdapter adapter = new(tenantA, tenantB, "user-a", "user-b");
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
        CapturingMLog logger = new();
        StatefulCrudAttackRunner runner = CreateRunner(options, logger: logger);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? auth = req.Headers.TryGetValues("Authorization", out IEnumerable<string>? authVals)
                ? authVals.FirstOrDefault()
                : null;
            if (!string.Equals(auth, "Bearer valid-owner-token", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/ok", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"ok-1"}""", Encoding.UTF8, "application/json")
                });
            }

            if (path.EndsWith("/unauth", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "SystemicRejectedApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/ok",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/ok" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/unauth",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/unauth" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/forbid",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/forbid" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        _ = await runner.RunAsync(hostCtx, graph);

        Assert.True(hostCtx.Properties.TryGetValue(EnvironmentHealthGapsPropertyKey, out object? rawGaps));
        IReadOnlyList<string> gaps = Assert.IsAssignableFrom<IReadOnlyList<string>>(rawGaps);
        Assert.Contains(
            gaps,
            static g => g.StartsWith("SystemicOwnerBaselineRejected: 2/3 authenticated owner baselines were rejected with HTTP 401/403", StringComparison.Ordinal));
        Assert.Contains(logger.Warnings, static w => w.Contains("SystemicOwnerBaselineRejected", StringComparison.Ordinal));

        Assert.True(hostCtx.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTelemetry));
        SecurityOwnerBaselineTelemetry telemetry = Assert.IsType<SecurityOwnerBaselineTelemetry>(rawTelemetry);
        Assert.Equal(3, telemetry.AuthenticatedOwnerEndpointsTotal);
        Assert.Equal(1, telemetry.AuthenticatedOwnerEndpointsReached);
        Assert.Equal(1, telemetry.OwnerBaselineStatusDistribution["200"]);
        Assert.Equal(1, telemetry.OwnerBaselineStatusDistribution["401"]);
        Assert.Equal(1, telemetry.OwnerBaselineStatusDistribution["403"]);
        Assert.True(telemetry.OwnerBaselineNon2xxReasons.ContainsKey("GET /api/v1/unauth"));
        Assert.True(telemetry.OwnerBaselineNon2xxReasons.ContainsKey("GET /api/v1/forbid"));
    }

    // -------------------------------------------------------------------------
    // I4: Body-ID BOLA Candidate Detection & Scope Gap
    // -------------------------------------------------------------------------

    [Fact]
    public async Task I4_BodyIdBolaCandidates_PopulatesTelemetryAndEmitsScopeGapWhenNoRouteIdBolaProbes()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";

        FullPersonaAuthAdapter adapter = new(tenantA, tenantB, "user-a", "user-b");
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
            if (!string.Equals(auth, "Bearer valid-owner-token", StringComparison.Ordinal))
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

            // Simulate an unreached body-ID endpoint (owner baseline 400 validation) so Body-ID BOLA cannot evaluate it
            // and BodyIdBolaScopeGap must be reported for the unprobed candidate while excluding TenantId/SiteId-only DTOs.
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Contains("/update-profile", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"message":"Missing domain precondition"}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "BodyIdScopeApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/users/update-profile",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/users/update-profile",
                        RequestBodyTypeName = typeof(UpdateUserProfileBodyDto).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/tenants/theme",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/tenants/theme",
                        RequestBodyTypeName = typeof(TenantThemeOnlyDto).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        _ = await runner.RunAsync(hostCtx, graph);

        Assert.True(hostCtx.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTelemetry));
        SecurityOwnerBaselineTelemetry telemetry = Assert.IsType<SecurityOwnerBaselineTelemetry>(rawTelemetry);
        Assert.Single(telemetry.BodyIdBolaCandidateEndpoints);
        Assert.Equal("POST /api/v1/users/update-profile", telemetry.BodyIdBolaCandidateEndpoints[0]);

        Assert.True(hostCtx.Properties.TryGetValue(EnvironmentHealthGapsPropertyKey, out object? rawGaps));
        IReadOnlyList<string> gaps = Assert.IsAssignableFrom<IReadOnlyList<string>>(rawGaps);
        Assert.Contains(
            gaps,
            static g => g.StartsWith("BodyIdBolaScopeGap: 1 authenticated write endpoint(s)", StringComparison.Ordinal) &&
                        g.Contains("POST /api/v1/users/update-profile", StringComparison.Ordinal));
    }

    [Fact]
    public async Task I1a_OwnerNullBaseline_On401Or403Probe_RecordsOwnerBaselineUnavailable_NeverPass()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        const string itemId = "55555555-5555-4555-8555-555555555555";

        FullPersonaAuthAdapter adapter = new(tenantA, tenantB, "user-a", "user-b");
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
            ["orphans"] = itemId
        }));
        await using ServiceProvider sp = services.BuildServiceProvider();

        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            // Reject all non-owner probes with 401/403; DELETE has no sibling GET -> ownerBaseline is null.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "NullOwnerBaselineApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/orphans/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "DELETE", RouteTemplate = "/api/v1/orphans/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);
        Assert.DoesNotContain(summary.OracleVerifications, static r => string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase));

        foreach ((string ruleId, string persona) in new[]
        {
            (MSecurityRuleIds.MSEC101, nameof(SecurityPersonaKind.ExpiredToken)),
            (MSecurityRuleIds.MSEC101, nameof(SecurityPersonaKind.RevokedToken)),
            (MSecurityRuleIds.MSEC101, nameof(SecurityPersonaKind.TamperedAlgorithm)),
            (MSecurityRuleIds.MSEC101, nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)),
            (MSecurityRuleIds.MSEC103, nameof(SecurityPersonaKind.CrossTenantAttacker))
        })
        {
            SecurityOracleVerificationRecord rec = Assert.Single(
                summary.OracleVerifications,
                r => r.RuleId == ruleId &&
                     r.Persona == persona &&
                     r.EndpointId == "DELETE /api/v1/orphans/{id}");
            Assert.Equal("NotEvaluated", rec.Outcome);
            Assert.Equal("OwnerBaselineUnavailable", rec.Reason);
            Assert.Null(rec.OwnerStatusCode);
        }
    }

    [Fact]
    public async Task I1b_SessionTerminatingRouteSegments_AreSkippedInPhase1AndRunAfterReadOnlyEndpoints()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";

        FullPersonaAuthAdapter adapter = new(tenantA, tenantB, "user-a", "user-b");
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

        List<string> callOrder = [];
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StatefulCrudAttackRunner runner = CreateRunner(options);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? auth = req.Headers.TryGetValues("Authorization", out IEnumerable<string>? authVals)
                ? authVals.FirstOrDefault()
                : null;
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (string.Equals(auth, "Bearer valid-owner-token", StringComparison.Ordinal))
            {
                callOrder.Add($"{req.Method.Method} {path}");
            }

            if (!string.Equals(auth, "Bearer valid-owner-token", StringComparison.Ordinal))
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
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "LogoutIsolationApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/auth/logout",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/auth/logout" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/account/sign-out",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/account/sign-out" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/items",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/items" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        _ = await runner.RunAsync(hostCtx, graph);

        int firstGetIndex = callOrder.FindIndex(static c => string.Equals(c, "GET /api/v1/items", StringComparison.OrdinalIgnoreCase));
        int firstLogoutIndex = callOrder.FindIndex(static c => string.Equals(c, "POST /api/v1/auth/logout", StringComparison.OrdinalIgnoreCase));
        int firstSignOutIndex = callOrder.FindIndex(static c => string.Equals(c, "POST /api/v1/account/sign-out", StringComparison.OrdinalIgnoreCase));

        Assert.True(firstGetIndex >= 0, "Expected GET /api/v1/items to be called.");
        Assert.True(firstLogoutIndex > firstGetIndex, $"Expected POST /api/v1/auth/logout (idx {firstLogoutIndex}) to run AFTER GET /api/v1/items (idx {firstGetIndex}).");
        Assert.True(firstSignOutIndex > firstGetIndex, $"Expected POST /api/v1/account/sign-out (idx {firstSignOutIndex}) to run AFTER GET /api/v1/items (idx {firstGetIndex}).");
    }

    // -------------------------------------------------------------------------
    // Helpers & In-Process Stateful Session ASP.NET Core Test App
    // -------------------------------------------------------------------------

    private static MApiSecurityGraph BuildStatefulSessionGraph() => new()
    {
        ApplicationName = "StatefulSessionRegressionApp",
        Endpoints =
        [
            new MApiSecurityEndpointNode
            {
                EndpointId = "POST /api/v1/session/end-now",
                Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/session/end-now" },
                EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
            },
            new MApiSecurityEndpointNode
            {
                EndpointId = "GET /api/v1/items",
                Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/items" },
                EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
            }
        ]
    };

    private sealed class UpdateUserProfileBodyDto
    {
        public Guid UserId { get; set; }
        public string DisplayName { get; set; } = string.Empty;
    }

    private sealed class TenantThemeOnlyDto
    {
        public string TenantId { get; set; } = string.Empty;
        public string SiteId { get; set; } = string.Empty;
        public string Theme { get; set; } = string.Empty;
    }

    private sealed class InMemorySessionStore
    {
        private readonly ConcurrentDictionary<string, string> _activeTokens = new(StringComparer.Ordinal);

        public string Issue(string tenantId)
        {
            string token = $"sess-{Guid.NewGuid():N}";
            _activeTokens[token] = tenantId;
            return token;
        }

        public bool TryGetTenant(string token, out string tenantId)
        {
            if (_activeTokens.TryGetValue(token, out string? found))
            {
                tenantId = found;
                return true;
            }

            tenantId = string.Empty;
            return false;
        }

        public bool IsActive(string token) => _activeTokens.ContainsKey(token);

        public void Invalidate(string token) => _activeTokens.TryRemove(token, out _);
    }

    private sealed class StatefulSessionTestApp : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private StatefulSessionTestApp(WebApplication app, InMemorySessionStore sessionStore)
        {
            _app = app;
            SessionStore = sessionStore;
        }

        public InMemorySessionStore SessionStore { get; }

        public IServiceProvider Services => _app.Services;

        public HttpClient CreateClient() => _app.GetTestClient();

        public static async Task<StatefulSessionTestApp> StartAsync(string tenantA)
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            InMemorySessionStore store = new();
            builder.Services.AddSingleton(store);

            WebApplication app = builder.Build();

            // Deliberately NOT named "logout": invalidates the caller's active session token in the stateful store.
            app.MapPost("/api/v1/session/end-now", (HttpContext http, InMemorySessionStore sessions) =>
            {
                if (!TryExtractBearerToken(http, out string token) || !sessions.TryGetTenant(token, out _))
                {
                    return Results.Unauthorized();
                }

                sessions.Invalidate(token);
                return Results.Ok(new { ended = true });
            });

            // Protected endpoint that validates session token against the stateful store
            // AND deliberately OMITS tenant header/claim mismatch checking (honors X-Tenant-Code header!).
            app.MapGet("/api/v1/items", (HttpContext http, InMemorySessionStore sessions) =>
            {
                if (!TryExtractBearerToken(http, out string token) || !sessions.TryGetTenant(token, out string claimTenant))
                {
                    return Results.Unauthorized();
                }

                string effectiveTenant = http.Request.Headers.TryGetValue("X-Tenant-Code", out Microsoft.Extensions.Primitives.StringValues hdr)
                    && !string.IsNullOrWhiteSpace(hdr.ToString())
                        ? hdr.ToString()
                        : claimTenant;

                return Results.Ok(new
                {
                    tenant = effectiveTenant,
                    items = new[]
                    {
                        new { id = $"item-{effectiveTenant}-1", tenant = effectiveTenant }
                    }
                });
            });

            await app.StartAsync();
            return new StatefulSessionTestApp(app, store);
        }

        private static bool TryExtractBearerToken(HttpContext http, out string token)
        {
            string? auth = http.Request.Headers.Authorization.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                token = auth["Bearer ".Length..].Trim();
                return !string.IsNullOrWhiteSpace(token);
            }

            token = string.Empty;
            return false;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class StatefulSessionAuthAdapter : ISecurityAuthAdapter
    {
        private readonly InMemorySessionStore _store;
        private readonly string _ownerTenant;
        private readonly string _attackerTenant;
        private readonly string _ownerUser;
        private readonly string _attackerUser;
        private readonly bool _enableRecovery;
        private int _recoveryCount;
        private string _currentOwnerToken;

        public StatefulSessionAuthAdapter(
            InMemorySessionStore store,
            string ownerTenant,
            string attackerTenant,
            string ownerUser,
            string attackerUser,
            bool enableRecovery)
        {
            _store = store;
            _ownerTenant = ownerTenant;
            _attackerTenant = attackerTenant;
            _ownerUser = ownerUser;
            _attackerUser = attackerUser;
            _enableRecovery = enableRecovery;
            _currentOwnerToken = _store.Issue(ownerTenant);
        }

        public string SchemeName => "StatefulSessionCookieOrToken";

        public int RecoveryCount => Volatile.Read(ref _recoveryCount);

        public string CurrentOwnerToken => Volatile.Read(ref _currentOwnerToken);

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => true;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            string ownerToken = CurrentOwnerToken;
            return request.Persona switch
            {
                SecurityPersonaDescriptor.Anonymous => Task.FromResult(SecurityAuthEnvelope.Anonymous()),
                SecurityPersonaDescriptor.AuthorizedOwner => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    BearerToken = ownerToken,
                    TenantHeaderName = "X-Tenant-Code",
                    TenantHeaderValue = _ownerTenant,
                    ClaimTenantId = _ownerTenant,
                    SubjectUserId = _ownerUser
                }),
                SecurityPersonaDescriptor.TenantHeaderClaimMismatch => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    BearerToken = ownerToken,
                    TenantHeaderName = "X-Tenant-Code",
                    TenantHeaderValue = _attackerTenant,
                    ClaimTenantId = _ownerTenant,
                    SubjectUserId = _ownerUser
                }),
                SecurityPersonaDescriptor.ExpiredToken => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    BearerToken = "expired-session-token",
                    TenantHeaderName = "X-Tenant-Code",
                    TenantHeaderValue = _ownerTenant,
                    ClaimTenantId = _ownerTenant,
                    SubjectUserId = _ownerUser
                }),
                SecurityPersonaDescriptor.RevokedToken => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    RevocationRegisteredInStore = true,
                    BearerToken = "revoked-session-token",
                    TenantHeaderName = "X-Tenant-Code",
                    TenantHeaderValue = _ownerTenant,
                    ClaimTenantId = _ownerTenant,
                    SubjectUserId = _ownerUser
                }),
                SecurityPersonaDescriptor.TamperedAlgorithm => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    BearerToken = "tampered-session-token",
                    TenantHeaderName = "X-Tenant-Code",
                    TenantHeaderValue = _ownerTenant,
                    ClaimTenantId = _ownerTenant,
                    SubjectUserId = _ownerUser
                }),
                _ => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    BearerToken = "attacker-session-token",
                    TenantHeaderName = "X-Tenant-Code",
                    TenantHeaderValue = _attackerTenant,
                    ClaimTenantId = _attackerTenant,
                    SubjectUserId = _attackerUser
                })
            };
        }

        public Task<bool> TryRecoverOwnerSessionAsync(
            IServiceProvider hostServices,
            CancellationToken cancellationToken = default)
        {
            if (!_enableRecovery)
            {
                return Task.FromResult(false);
            }

            string newToken = _store.Issue(_ownerTenant);
            Volatile.Write(ref _currentOwnerToken, newToken);
            Interlocked.Increment(ref _recoveryCount);
            return Task.FromResult(true);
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

    private sealed class FullPersonaAuthAdapter(
        string ownerTenant,
        string attackerTenant,
        string ownerUser,
        string attackerUser) : ISecurityAuthAdapter
    {
        public string SchemeName => "Wave23FullAuth";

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
                        ["Authorization"] = "Bearer tampered-token",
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

    private sealed class CapturingMLog : IMLog<StatefulCrudAttackRunner>
    {
        public List<string> Warnings { get; } = [];

        public IMLogContextScope BeginProperty(string key, object? value) => NoOpScope.Instance;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NoOpScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }

        public void Info(string messageTemplate, params object?[] args) { }
        public void Warn(string messageTemplate, params object?[] args)
            => Warnings.Add(args.Length > 0 ? $"{messageTemplate} | {string.Join(", ", args)}" : messageTemplate);
        public void Error(Exception? ex, string messageTemplate, params object?[] args) { }
        public void Debug(string messageTemplate, params object?[] args) { }
        public void InfoTrace(string messageTemplate, params object?[] args) { }
        public void InfoContext(string message, object? request = null, object? result = null, [CallerMemberName] string memberName = "", [CallerFilePath] string filePath = "", [CallerLineNumber] int lineNumber = 0) { }
        public void ErrorContext(Exception ex, string message, object? request = null, [CallerMemberName] string memberName = "", [CallerFilePath] string filePath = "", [CallerLineNumber] int lineNumber = 0) { }
        public void Audit(string action, string objectType, string objectId, bool isSuccess = true, string? previousStatus = null, string? newStatus = null, object? extraData = null, [CallerMemberName] string memberName = "", [CallerFilePath] string filePath = "", [CallerLineNumber] int lineNumber = 0) { }

        private sealed class NoOpScope : IMLogContextScope
        {
            public static readonly NoOpScope Instance = new();
            public void Dispose() { }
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
