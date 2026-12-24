using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Logging.Abstractions;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave22EnvelopeOracleTests
{
    private const string EnvironmentHealthGapsPropertyKey = "Muonroi.SecurityTesting.EnvironmentHealthGaps";
    private const string BadFormatEnvelopeJson = """{"isSuccess":false,"errorCode":"BUSINESS:BadFormat","data":null}""";

    private static StatefulCrudAttackRunner CreateRunner(
        EnterpriseSecurityAuditOptions? options = null,
        IMLog<StatefulCrudAttackRunner>? logger = null)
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
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null,
            logger);
    }

    // -------------------------------------------------------------------------
    // Task 1 (H1-a): Structured Error-Envelope Detection & Classification
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"isSuccess":false,"errorCode":"BUSINESS:BadFormat","data":null}""", "BUSINESS:BadFormat")]
    [InlineData("""{"success":false,"code":"ERR_CTX_INVALID"}""", "ERR_CTX_INVALID")]
    [InlineData("""{"succeeded":false,"status":"MalformedContext","data":[]}""", "MalformedContext")]
    [InlineData("""{"ok":false,"message":"CompanyAccount format invalid"}""", "CompanyAccount format invalid")]
    [InlineData("""{"isSuccess":false,"error":{"errorCode":"NESTED_ERR_01","message":"Ignored"}}""", "NESTED_ERR_01")]
    [InlineData("""{"isSuccess":false,"errorMessages":[{"errorCode":"MSG_ERR_02","errorMessage":"Bad"}]}""", "MSG_ERR_02")]
    [InlineData("""{"isSuccess":false}""", "isSuccess=false")]
    public void H1a_TryDetectStructuredErrorEnvelope_DetectsFalseSuccessEnvelopesAndExtractsSummary(
        string body,
        string expectedSummary)
    {
        bool detected = StatefulCrudAttackRunner.TryDetectStructuredErrorEnvelope(body, out string? summary);

        Assert.True(detected);
        Assert.Equal(expectedSummary, summary);

        string ownerDataState = StatefulCrudAttackRunner.ClassifyOwnerResponseDataState(body, out string? classifiedSummary);
        Assert.Equal(StatefulCrudAttackRunner.OwnerDataStateStructuredErrorEnvelope, ownerDataState);
        Assert.Equal(expectedSummary, classifiedSummary);

        string quality = StatefulCrudAttackRunner.ResolveOwnerBaselineQualitySegment(200, ownerDataState, classifiedSummary);
        Assert.Equal($"; OwnerBaselineQuality=Http2xxErrorEnvelope({expectedSummary})", quality);
        Assert.DoesNotContain("Http2xxEmptyBody", quality, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "EmptyOrNull", "; OwnerBaselineQuality=Http2xxEmptyBody")]
    [InlineData("", "EmptyOrNull", "; OwnerBaselineQuality=Http2xxEmptyBody")]
    [InlineData("""{"isSuccess":true,"data":null}""", "EmptyOrNull", "; OwnerBaselineQuality=Http2xxEmptyBody")]
    [InlineData("""{"isSuccess":true,"data":[]}""", "EmptyOrNull", "; OwnerBaselineQuality=Http2xxEmptyBody")]
    [InlineData("""{"isSuccess":true,"data":[{"id":"1","name":"Alpha"}]}""", "NonEmptyData", "; OwnerBaselineQuality=Http2xxWithData")]
    [InlineData("""{"id":"1","name":"Alpha"}""", "NonEmptyData", "; OwnerBaselineQuality=Http2xxWithData")]
    [InlineData("not-json-body", "NonEmptyData", "; OwnerBaselineQuality=Http2xxWithData")]
    public void H1a_NonErrorEnvelopes_PreserveEmptyOrNullAndNonEmptyDataClassification(
        string? body,
        string expectedOwnerDataState,
        string expectedQualitySegment)
    {
        bool detected = StatefulCrudAttackRunner.TryDetectStructuredErrorEnvelope(body, out string? summary);
        Assert.False(detected);
        Assert.Null(summary);

        string actualState = StatefulCrudAttackRunner.ClassifyOwnerResponseDataState(body, out string? classifiedSummary);
        Assert.Equal(expectedOwnerDataState, actualState);
        Assert.Null(classifiedSummary);

        string quality = StatefulCrudAttackRunner.ResolveOwnerBaselineQualitySegment(200, actualState, classifiedSummary);
        Assert.Equal(expectedQualitySegment, quality);
    }

    // -------------------------------------------------------------------------
    // Task 1 (H1-a): MSEC103 BOLA Oracle Honesty on StructuredErrorEnvelope
    // -------------------------------------------------------------------------

    [Fact]
    public async Task H1a_Msec103_RefusesPassOnStructuredErrorEnvelopeOwnerBaseline_Across403_404_200_422()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        const string accountId = "11111111-1111-4111-8111-111111111111";
        const string orderId = "22222222-2222-4222-8222-222222222222";
        const string invoiceId = "33333333-3333-4333-8333-333333333333";
        const string profileId = "44444444-4444-4444-8444-444444444444";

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
            ["accounts"] = accountId,
            ["orders"] = orderId,
            ["invoices"] = invoiceId,
            ["profiles"] = profileId
        }));
        await using ServiceProvider sp = services.BuildServiceProvider();

        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? auth = req.Headers.TryGetValues("Authorization", out IEnumerable<string>? authVals)
                ? authVals.FirstOrDefault()
                : null;
            if (string.IsNullOrWhiteSpace(auth))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            // Owner always hits broken middleware returning HTTP 200 structured error envelope.
            if (string.Equals(auth, "Bearer valid-owner-token", StringComparison.Ordinal))
            {
                string? headerTenant = req.Headers.TryGetValues("X-Tenant-Code", out IEnumerable<string>? hdrVals)
                    ? hdrVals.FirstOrDefault()
                    : null;
                if (!string.Equals(headerTenant, tenantA, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(BadFormatEnvelopeJson, Encoding.UTF8, "application/json")
                });
            }

            // CrossTenantAttacker gets different rejection/response shapes per endpoint.
            if (string.Equals(auth, "Bearer attacker-token", StringComparison.Ordinal))
            {
                if (path.Contains("/accounts/", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
                }

                if (path.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }

                if (path.Contains("/invoices/", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(BadFormatEnvelopeJson, Encoding.UTF8, "application/json")
                    });
                }

                if (path.Contains("/profiles/", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                    {
                        Content = new StringContent("""{"code":"GUARD_FOREIGN_TENANT"}""", Encoding.UTF8, "application/json")
                    });
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "ErrorEnvelopeBolaHonestyApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/accounts/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/accounts/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/orders/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/orders/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/invoices/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/invoices/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/profiles/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/profiles/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);

        string[] bolaEndpointIds =
        [
            "GET /api/v1/accounts/{id}",
            "PUT /api/v1/orders/{id}",
            "PUT /api/v1/invoices/{id}",
            "PUT /api/v1/profiles/{id}"
        ];

        foreach (string endpointId in bolaEndpointIds)
        {
            SecurityOracleVerificationRecord bolaRec = Assert.Single(
                summary.OracleVerifications,
                r => r.RuleId == MSecurityRuleIds.MSEC103
                     && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                     && r.EndpointId == endpointId);

            Assert.Equal("NotEvaluated", bolaRec.Outcome);
            Assert.Equal("OwnerBaselineErrorEnvelope", bolaRec.Reason);
            Assert.Equal(200, bolaRec.OwnerStatusCode);
            Assert.Equal("StructuredErrorEnvelope", bolaRec.OwnerDataState);
            Assert.Contains("OwnerDataState=StructuredErrorEnvelope", bolaRec.Details ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("OwnerBaselineQuality=Http2xxErrorEnvelope(BUSINESS:BadFormat)", bolaRec.Details ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("Http2xxEmptyBody", bolaRec.Details ?? string.Empty, StringComparison.Ordinal);
        }
    }

    // -------------------------------------------------------------------------
    // Task 1 (H1-a): MSEC101 Auth-Gate Transparency on StructuredErrorEnvelope
    // -------------------------------------------------------------------------

    [Fact]
    public async Task H1a_Msec101_AuthGateRejectionWithErrorEnvelopeOwnerBaseline_AnnotatesAuthGateVerifiedOnly()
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

            // Owner passes auth gate, then middleware fails and returns HTTP 200 error envelope.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BadFormatEnvelopeJson, Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "AuthGateOnlyApp",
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

        Assert.Empty(summary.Findings);
        Assert.NotNull(summary.OracleVerifications);

        (string Persona, string ExpectedReason, int ExpectedStatus)[] expectedChecks =
        [
            (nameof(SecurityPersonaKind.ExpiredToken), "RejectedExpiredToken", 401),
            (nameof(SecurityPersonaKind.RevokedToken), "RejectedRevokedToken", 401),
            (nameof(SecurityPersonaKind.TamperedAlgorithm), "RejectedTamperedAlgorithm", 401),
            (nameof(SecurityPersonaKind.TenantHeaderClaimMismatch), "RejectedByAuthOrTenantGate", 403)
        ];

        foreach ((string persona, string expectedReason, int expectedStatus) in expectedChecks)
        {
            SecurityOracleVerificationRecord rec = Assert.Single(
                summary.OracleVerifications,
                r => r.RuleId == MSecurityRuleIds.MSEC101
                     && r.Persona == persona
                     && r.EndpointId == "GET /api/v1/me");

            Assert.Equal("Pass", rec.Outcome);
            Assert.Equal(expectedReason, rec.Reason);
            Assert.Equal(expectedStatus, rec.StatusCode);
            Assert.Equal(200, rec.OwnerStatusCode);
            Assert.Equal("StructuredErrorEnvelope", rec.OwnerDataState);
            Assert.NotNull(rec.Details);
            Assert.Contains(
                "OwnerBaselineQuality=Http2xxErrorEnvelope(BUSINESS:BadFormat); AuthGateVerifiedOnly=True; BusinessHandlerReached=False",
                rec.Details,
                StringComparison.Ordinal);
            Assert.DoesNotContain("Http2xxEmptyBody", rec.Details, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task H1a_Msec101_TenantMismatchReturningSameErrorEnvelopeAsOwner_RecordsNotEvaluatedOwnerBaselineErrorEnvelope()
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

            // Both owner and tenant-mismatch hit the broken middleware and return identical HTTP 200 error envelope.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BadFormatEnvelopeJson, Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "SameErrorEnvelopeMismatchApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/sessions",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/sessions" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.Empty(summary.Findings);
        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord mismatchRec = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "GET /api/v1/sessions");

        Assert.Equal("NotEvaluated", mismatchRec.Outcome);
        Assert.Equal("OwnerBaselineErrorEnvelope", mismatchRec.Reason);
        Assert.Equal(200, mismatchRec.StatusCode);
        Assert.Equal(200, mismatchRec.OwnerStatusCode);
        Assert.Equal("StructuredErrorEnvelope", mismatchRec.OwnerDataState);
        Assert.Contains("OwnerBaselineQuality=Http2xxErrorEnvelope(BUSINESS:BadFormat)", mismatchRec.Details ?? string.Empty, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Task 2 (H1-b): Systemic Owner-Baseline Error-Envelope EnvironmentHealthGap
    // -------------------------------------------------------------------------

    [Fact]
    public async Task H1b_SystemicErrorEnvelopesAtOrAbove50Percent_PopulatesEnvironmentHealthGap_PreservesExistingAndLogsWarning()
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
        StatefulCrudAttackRunner runner = CreateRunner(options, logger);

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
            if (path.EndsWith("/healthy", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":[{"id":"h-1","name":"Healthy"}]}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BadFormatEnvelopeJson, Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        // Pre-seed an immutable IReadOnlyList<string> gap to verify safe merging without mutation crashes.
        hostCtx.Properties[EnvironmentHealthGapsPropertyKey] = Array.AsReadOnly(["ExistingStartupReadinessGap"]);

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "SystemicErrorEnvelopeApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/alpha",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/alpha" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/beta",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/beta" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/healthy",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/healthy" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        _ = await runner.RunAsync(hostCtx, graph);

        Assert.True(hostCtx.Properties.TryGetValue(EnvironmentHealthGapsPropertyKey, out object? rawGaps));
        IReadOnlyList<string> gaps = Assert.IsAssignableFrom<IReadOnlyList<string>>(rawGaps);

        Assert.Contains("ExistingStartupReadinessGap", gaps);

        string expectedGap =
            "SystemicOwnerBaselineErrorEnvelope: 2/3 authenticated owner baselines returned HTTP 200 with structured error envelope (dominant=BUSINESS:BadFormat; handlersWithValidData=1/3). Check auth/context stubs or middleware configuration — business controllers may not have executed.";
        Assert.Contains(expectedGap, gaps);

        Assert.Contains(logger.Warnings, w => w.Contains("SystemicOwnerBaselineErrorEnvelope", StringComparison.Ordinal));
    }

    [Fact]
    public async Task H1b_Below50PercentOrSingleEndpoint_DoesNotEmitSystemicEnvironmentHealthGap()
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
        StatefulCrudAttackRunner runner = CreateRunner(options, logger);

        // Case 1: 1/3 endpoints (33% < 50%) returns error envelope, 2/3 return valid data -> NO systemic gap.
        StubHostContext belowHalfHost = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? auth = req.Headers.TryGetValues("Authorization", out IEnumerable<string>? authVals)
                ? authVals.FirstOrDefault()
                : null;
            if (!string.Equals(auth, "Bearer valid-owner-token", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/broken", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(BadFormatEnvelopeJson, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":[{"id":"ok-1"}]}""", Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph belowHalfGraph = new()
        {
            ApplicationName = "BelowThresholdApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/broken",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/broken" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/ok1",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/ok1" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/ok2",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/ok2" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        _ = await runner.RunAsync(belowHalfHost, belowHalfGraph);
        Assert.False(belowHalfHost.Properties.ContainsKey(EnvironmentHealthGapsPropertyKey));

        // Case 2: Single endpoint (totalOwnerBaselines == 1 < 2) -> NO systemic gap.
        StubHostContext singleEndpointHost = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? auth = req.Headers.TryGetValues("Authorization", out IEnumerable<string>? authVals)
                ? authVals.FirstOrDefault()
                : null;
            if (!string.Equals(auth, "Bearer valid-owner-token", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BadFormatEnvelopeJson, Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph singleGraph = new()
        {
            ApplicationName = "SingleEndpointApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/only",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/only" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        _ = await runner.RunAsync(singleEndpointHost, singleGraph);
        Assert.False(singleEndpointHost.Properties.ContainsKey(EnvironmentHealthGapsPropertyKey));
        Assert.DoesNotContain(logger.Warnings, w => w.Contains("SystemicOwnerBaselineErrorEnvelope", StringComparison.Ordinal));
    }

    // -------------------------------------------------------------------------
    // Test Doubles
    // -------------------------------------------------------------------------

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
        public string SchemeName => "Wave22FullAuth";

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
