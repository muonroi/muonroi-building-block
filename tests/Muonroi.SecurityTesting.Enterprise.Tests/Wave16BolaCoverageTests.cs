using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave16BolaCoverageTests
{
    private static StatefulCrudAttackRunner CreateRunner(
        EnterpriseSecurityAuditOptions? options = null)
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
    public void Z2_EndpointPayloadSynthesizer_PairsNumericAndDateRangesAndRespectsMaxLength()
    {
        SensitiveLeakLogSpy leakSpy = new();
        EnterpriseSecurityAuditOptions options = new();

        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "POST /api/v1/windows",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/windows",
                RequestBodyTypeName = typeof(RangeWindowDto).AssemblyQualifiedName
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "RangeStartMs", TypeName = "System.Int64", GreaterThan = 5000m },
                    new MFieldConstraintDescriptor { FieldPath = "CountryCode", TypeName = "System.String", MaxLength = 2 },
                    new MFieldConstraintDescriptor { FieldPath = "ShortTag", TypeName = "System.String", MinLength = 3, MaxLength = 5 }
                ]
            }
        };

        JsonObject? payload = EndpointPayloadSynthesizer.BuildJsonPayload(endpoint, options, leakSpy);
        Assert.NotNull(payload);

        long rangeStartMs = payload["rangeStartMs"]!.GetValue<long>();
        long rangeEndMs = payload["rangeEndMs"]!.GetValue<long>();
        Assert.Equal(5001L, rangeStartMs);
        Assert.True(rangeEndMs > rangeStartMs, $"Expected rangeEndMs ({rangeEndMs}) > rangeStartMs ({rangeStartMs}).");

        long minLimit = payload["minLimit"]!.GetValue<long>();
        long maxLimit = payload["maxLimit"]!.GetValue<long>();
        Assert.Equal(1000L, minLimit);
        Assert.Equal(2000L, maxLimit);
        Assert.True(maxLimit > minLimit);

        DateTimeOffset fromUtc = DateTimeOffset.Parse(
            payload["fromUtc"]!.GetValue<string>(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);
        DateTimeOffset toUtc = DateTimeOffset.Parse(
            payload["toUtc"]!.GetValue<string>(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);
        Assert.True(toUtc > fromUtc, $"Expected toUtc ({toUtc:O}) > fromUtc ({fromUtc:O}).");
        Assert.Equal(TimeSpan.FromDays(1), toUtc - fromUtc);

        string countryCode = payload["countryCode"]!.GetValue<string>();
        string shortTag = payload["shortTag"]!.GetValue<string>();
        Assert.True(countryCode.Length is >= 1 and <= 2);
        Assert.Equal("AA", countryCode);
        Assert.True(shortTag.Length is >= 3 and <= 5);
        Assert.Equal("SMP01", shortTag);
    }

    [Fact]
    public async Task Z2_SeedBaselineEntities_Retries400ValidationErrorAndHarvestsProducerId()
    {
        const string createdScheduleId = "11111111-1111-4111-8111-111111111111";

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
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();

        int postAttempts = 0;
        ConcurrentDictionary<string, string> ownerSchedules = new(StringComparer.OrdinalIgnoreCase);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string claimTenant = claimVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (req.Method == HttpMethod.Post && string.Equals(path, "/api/v1/schedules", StringComparison.OrdinalIgnoreCase))
            {
                string rawBody = req.Content is not null
                    ? await req.Content.ReadAsStringAsync(ct)
                    : "{}";

                using JsonDocument doc = JsonDocument.Parse(rawBody);
                long rangeEndMs = doc.RootElement.TryGetProperty("rangeEndMs", out JsonElement endElem)
                    ? endElem.GetInt64()
                    : 0;
                string code = doc.RootElement.TryGetProperty("regionCode", out JsonElement codeElem)
                    ? codeElem.GetString() ?? string.Empty
                    : string.Empty;

                if (string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal))
                {
                    postAttempts++;
                }

                // First baseline POST sends default rangeEndMs=2000 & long regionCode; require retry values.
                if (rangeEndMs < 50_000 || code.Length > 2)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent(
                            """{"errors":{"RangeEndMs":["RangeEndMs must be at least 50000."],"RegionCode":["The length of 'RegionCode' must be 2 characters or fewer."]}}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                ownerSchedules[createdScheduleId] = claimTenant;
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        $"{{\"id\":\"{createdScheduleId}\",\"rangeEndMs\":{rangeEndMs},\"regionCode\":\"{code}\"}}",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (req.Method == HttpMethod.Get &&
                string.Equals(path, $"/api/v1/schedules/{createdScheduleId}", StringComparison.OrdinalIgnoreCase))
            {
                if (ownerSchedules.TryGetValue(createdScheduleId, out string? ownerTenant) &&
                    string.Equals(ownerTenant, claimTenant, StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $"{{\"id\":\"{createdScheduleId}\",\"regionCode\":\"AA\"}}",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "ValidationRetrySeedingApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/schedules",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/schedules",
                        RequestBodyTypeName = typeof(ValidationRetryScheduleDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/schedules/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/schedules/{id}"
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

        Assert.True(postAttempts >= 2, "Expected initial 400 POST plus validation retry POST.");
        Assert.NotNull(summary.SeededEntityIds);
        Assert.Contains(createdScheduleId, summary.SeededEntityIds.Values);

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord bola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/schedules/{id}");

        Assert.Equal("Pass", bola.Outcome);
        Assert.Equal(404, bola.StatusCode);
        Assert.Equal(200, bola.OwnerStatusCode);
        Assert.Equal("ResourceNotFound", bola.Reason);
        Assert.Contains("EntitySeedSource=ProducerPost", bola.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Z3_DestructiveDeleteEndpoint_DoesNotDestroySeededEntityBeforeMsec103BolaEvaluatesGet()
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

        StatefulCrudAttackRunner runner = CreateRunner(options);
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();

        int idCounter = 0;
        ConcurrentDictionary<string, string> liveItems = new(StringComparer.OrdinalIgnoreCase);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (req.Method == HttpMethod.Post && string.Equals(path, "/api/v1/items", StringComparison.OrdinalIgnoreCase))
            {
                int seq = Interlocked.Increment(ref idCounter);
                string newId = $"item-{seq}";
                liveItems[newId] = claimTenant;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($"{{\"id\":\"{newId}\",\"name\":\"Seed {seq}\"}}", Encoding.UTF8, "application/json")
                });
            }

            if (path.StartsWith("/api/v1/items/", StringComparison.OrdinalIgnoreCase))
            {
                string itemId = path["/api/v1/items/".Length..];

                if (req.Method == HttpMethod.Get)
                {
                    if (liveItems.TryGetValue(itemId, out string? ownerTenant) &&
                        string.Equals(ownerTenant, claimTenant, StringComparison.Ordinal))
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent($"{{\"id\":\"{itemId}\",\"name\":\"Owned Item\"}}", Encoding.UTF8, "application/json")
                        });
                    }

                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }

                if (req.Method == HttpMethod.Delete)
                {
                    // Legitimate owner DELETE (including TenantHeaderClaimMismatch whose claim is TENANT-A) removes the entity!
                    if (liveItems.TryGetValue(itemId, out string? ownerTenant) &&
                        string.Equals(ownerTenant, claimTenant, StringComparison.Ordinal))
                    {
                        liveItems.TryRemove(itemId, out string? _);
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
                    }

                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        // Deliberately list DELETE BEFORE GET in graph.Endpoints to prove phase ordering protects seeded entities.
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "DestructiveOrderingApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/items",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/items" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/items/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "DELETE", RouteTemplate = "/api/v1/items/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/items/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/items/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord getBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/items/{id}");
        Assert.Equal("Pass", getBola.Outcome);
        Assert.Equal(404, getBola.StatusCode);
        Assert.Equal(200, getBola.OwnerStatusCode);
        Assert.Equal("ResourceNotFound", getBola.Reason);

        SecurityOracleVerificationRecord deleteBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "DELETE /api/v1/items/{id}");
        Assert.Equal("Pass", deleteBola.Outcome);
        Assert.Equal(404, deleteBola.StatusCode);
        Assert.Equal(200, deleteBola.OwnerStatusCode);
        Assert.Equal("ResourceNotFound", deleteBola.Reason);
    }

    [Fact]
    public async Task Z3_UnparameterizedRoute404AndOwner503_RecordDistinctDiagnosticReasons()
    {
        const string seededItemId = "22222222-2222-4222-8222-222222222222";
        const string unstableItemId = "33333333-3333-4333-8333-333333333333";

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
        ServiceCollection sc = new();
        sc.AddSingleton<ISecurityDataSeeder>(new MultiEntitySeeder(new Dictionary<string, string>
        {
            ["/api/v1/items"] = seededItemId,
            ["/api/v1/unstable"] = unstableItemId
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

            // Unparameterized singleton route returning 404/404 for both owner and mismatch.
            if (string.Equals(path, "/api/v1/items/current", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            // Endpoint whose owner baseline returns 503 ServiceUnavailable while attacker receives 404.
            if (string.Equals(path, $"/api/v1/unstable/{unstableItemId}", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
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
            ApplicationName = "Z3LabelsApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/items/current",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/items/current" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/unstable/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/unstable/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord unparamRecord = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "GET /api/v1/items/current");
        Assert.Equal("NotEvaluated", unparamRecord.Outcome);
        Assert.Equal(404, unparamRecord.StatusCode);
        Assert.Equal(404, unparamRecord.OwnerStatusCode);
        Assert.Equal("UnparameterizedResourceNotFound", unparamRecord.Reason);
        Assert.Contains("TargetEntityId=None", unparamRecord.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(seededItemId, unparamRecord.Details ?? string.Empty, StringComparison.Ordinal);

        SecurityOracleVerificationRecord mismatch503 = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "GET /api/v1/unstable/{id}");
        Assert.Equal("NotEvaluated", mismatch503.Outcome);
        Assert.Equal(503, mismatch503.OwnerStatusCode);
        Assert.Equal("BaselineServerError", mismatch503.Reason);

        SecurityOracleVerificationRecord bola503 = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/unstable/{id}");
        Assert.Equal("NotEvaluated", bola503.Outcome);
        Assert.Equal(404, bola503.StatusCode);
        Assert.Equal(503, bola503.OwnerStatusCode);
        Assert.Equal("BaselineServerError", bola503.Reason);
    }

    [Fact]
    public async Task Z5_FinalizeEvidencePackAsync_SealsConsolidatedFindingsAndExactProbesAndVerifies()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-wave16-z5-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            EnterpriseSecurityAuditOptions auditOptions = new()
            {
                EvidenceOutputDirectory = tempDir,
                ExportComplianceEvidencePack = true
            };
            Microsoft.Extensions.Options.IOptions<EnterpriseSecurityAuditOptions> wrappedOptions =
                Microsoft.Extensions.Options.Options.Create(auditOptions);

            SecurityProbeCaptureContext captureCtx = new();
            DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
            SsrfHttpSpyStore ssrfStore = new(captureCtx);
            SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
            InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
            InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
            CausalChainLayerOracle oracle = new();
            PersonaTokenMinter minter = new(wrappedOptions);

            StatefulCrudAttackRunner runner = new(
                minter, captureCtx, dbInterceptor, ssrfStore, leakSpy, msgSpy, jobSpy, oracle, wrappedOptions);
            SecurityComplianceEvidenceExporter exporter = new(wrappedOptions);
            EnterpriseSecuritySuitePlugin plugin = new(
                new AllowAllLicenseGate(),
                runner,
                exporter,
                dbInterceptor,
                wrappedOptions);

            string existingPackPath = Path.Combine(tempDir, "evidence-pack-security-initial.json");
            await File.WriteAllTextAsync(existingPackPath, """{"stale":true}""", Encoding.UTF8);

            const string finalizedGraphSha = "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789";

            MSecurityAuditReport report = new()
            {
                Graph = new MApiSecurityGraph
                {
                    ApplicationName = "ConsolidatedAuditApp",
                    Endpoints =
                    [
                        new MApiSecurityEndpointNode { EndpointId = "GET /api/v1/orders/{id}" },
                        new MApiSecurityEndpointNode { EndpointId = "POST /api/v1/orders" }
                    ]
                },
                FinalGraphSha256 = finalizedGraphSha,
                EvidencePackFilePath = existingPackPath,
                Coverage = new MSecurityCoverageAxisReport
                {
                    TotalEndpoints = 2,
                    PersonaProbesExecuted = 42,
                    IastProbesExecuted = 19,
                    BusinessLogicProbesExecuted = 7,
                    BoundaryMutationsExecuted = 33
                },
                Findings =
                [
                    new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC001,
                        Severity = MSecuritySeverity.High,
                        OwaspApiCategory = "API2:2023",
                        OwaspTop10Category = "A01:2025",
                        CweId = "CWE-862",
                        EndpointId = "GET /api/v1/orders/{id}",
                        Message = "OSS static finding.",
                        IsRuntimeFinding = false
                    },
                    new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC103,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API1:2023",
                        OwaspTop10Category = "A01:2025",
                        CweId = "CWE-639",
                        EndpointId = "GET /api/v1/orders/{id}",
                        Message = "Enterprise BOLA finding.",
                        IsRuntimeFinding = true
                    },
                    new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC301,
                        Severity = MSecuritySeverity.Medium,
                        OwaspApiCategory = "API4:2023",
                        OwaspTop10Category = "A04:2025",
                        CweId = "CWE-840",
                        EndpointId = "POST /api/v1/orders",
                        Message = "Deep simulation finding.",
                        IsRuntimeFinding = true
                    },
                    new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC004,
                        Severity = MSecuritySeverity.Low,
                        EndpointId = "POST /api/v1/orders",
                        Message = "Baseline-suppressed finding.",
                        IsSuppressedByBaseline = true
                    }
                ]
            };

            ISecuritySuiteEnterprisePlugin pluginInterface = plugin;
            (string? updatedPath, string? updatedSha256) = await pluginInterface.FinalizeEvidencePackAsync(report);

            Assert.Equal(Path.GetFullPath(existingPackPath), updatedPath);
            Assert.NotNull(updatedSha256);
            Assert.Equal(64, updatedSha256.Length);
            Assert.True(File.Exists(updatedPath));

            bool isValid = SecurityComplianceEvidenceExporter.VerifyEvidencePack(updatedPath, out string? verifyError);
            Assert.True(isValid, verifyError);
            Assert.Null(verifyError);

            string rawJson = await File.ReadAllTextAsync(updatedPath, Encoding.UTF8);
            SecurityComplianceEvidencePack? pack = JsonSerializer.Deserialize<SecurityComplianceEvidencePack>(
                rawJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            Assert.NotNull(pack);
            Assert.Equal(updatedSha256, pack.PackSha256);
            Assert.Equal(finalizedGraphSha, pack.ApiGraphSha256);
            Assert.Equal(42, pack.PersonaProbesExecuted);
            Assert.Equal(19, pack.IastProbesExecuted);
            Assert.Equal(7, pack.BusinessLogicProbesExecuted);
            Assert.Equal(33, pack.BoundaryMutationsExecuted);
            Assert.Equal(3, pack.Records.Count);
            Assert.Contains(pack.Records, r => r.RuleId == MSecurityRuleIds.MSEC001);
            Assert.Contains(pack.Records, r => r.RuleId == MSecurityRuleIds.MSEC103);
            Assert.Contains(pack.Records, r => r.RuleId == MSecurityRuleIds.MSEC301);
            Assert.DoesNotContain(pack.Records, r => r.RuleId == MSecurityRuleIds.MSEC004);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class RangeWindowDto
    {
        public long RangeStartMs { get; set; }
        public long RangeEndMs { get; set; }
        public int MinLimit { get; set; }
        public int MaxLimit { get; set; }
        public DateTimeOffset FromUtc { get; set; }
        public DateTimeOffset ToUtc { get; set; }
        public string CountryCode { get; set; } = string.Empty;
        public string ShortTag { get; set; } = string.Empty;
    }

    private sealed class ValidationRetryScheduleDto
    {
        public long RangeStartMs { get; set; }
        public long RangeEndMs { get; set; }
        public string RegionCode { get; set; } = string.Empty;
    }

    private sealed class AllowAllLicenseGate : ISecurityEnterpriseLicenseGate
    {
        public bool IsLicensed(ILicenseGuard? overrideGuard = null) => true;

        public void EnsureLicensed(ILicenseGuard? overrideGuard = null)
        {
        }
    }

    [Fact]
    public async Task Wave16c_TenantHeaderClaimMismatch_IgnoresMonotonicSeqAndVersionOnMutatingEndpoints_WhileDetectingSpoofedTenant()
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

        StatefulCrudAttackRunner runner = CreateRunner(options);
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();

        long seqCounter = 1000;
        int versionCounter = 0;

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string headerTenant = req.Headers.TryGetValues("X-Tenant-Code", out IEnumerable<string>? headerVals)
                ? headerVals.First()
                : claimTenant;
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (req.Method == HttpMethod.Patch && path.StartsWith("/api/v1/plans/", StringComparison.OrdinalIgnoreCase))
            {
                long nextSeq = Interlocked.Increment(ref seqCounter);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"isSuccess\":true,\"data\":{{\"isAccepted\":true,\"seq\":{nextSeq},\"tenant\":\"{claimTenant}\"}}}}",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            if (req.Method == HttpMethod.Post && path.EndsWith("/versions", StringComparison.OrdinalIgnoreCase))
            {
                int nextVersion = Interlocked.Increment(ref versionCounter);
                string savedDateUtc = DateTime.UtcNow.AddSeconds(nextVersion).ToString("O", CultureInfo.InvariantCulture);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"isSuccess\":true,\"data\":{{\"id\":\"{Guid.NewGuid():D}\",\"version\":{nextVersion},\"savedDateUtc\":\"{savedDateUtc}\",\"tenant\":\"{claimTenant}\"}}}}",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            if (req.Method == HttpMethod.Patch && path.StartsWith("/api/v1/vulnerable/", StringComparison.OrdinalIgnoreCase))
            {
                // Vulnerable endpoint trusts the spoofed header tenant instead of claim tenant
                long nextSeq = Interlocked.Increment(ref seqCounter);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"isSuccess\":true,\"data\":{{\"isAccepted\":true,\"seq\":{nextSeq},\"tenant\":\"{headerTenant}\"}}}}",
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
            ApplicationName = "MonotonicMutationOracleApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/plans/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PATCH", RouteTemplate = "/api/v1/plans/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/plans/{id}/versions",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/plans/{id}/versions" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/vulnerable/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PATCH", RouteTemplate = "/api/v1/vulnerable/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.DoesNotContain(summary.Findings, f => f.RuleId == MSecurityRuleIds.MSEC101 && f.EndpointId == "PATCH /api/v1/plans/{id}");
        Assert.DoesNotContain(summary.Findings, f => f.RuleId == MSecurityRuleIds.MSEC101 && f.EndpointId == "POST /api/v1/plans/{id}/versions");
        Assert.Contains(summary.Findings, f => f.RuleId == MSecurityRuleIds.MSEC101 && f.EndpointId == "PATCH /api/v1/vulnerable/{id}");

        Assert.NotNull(summary.OracleVerifications);
        Assert.Contains(summary.OracleVerifications, r =>
            r.RuleId == MSecurityRuleIds.MSEC101
            && r.EndpointId == "PATCH /api/v1/plans/{id}"
            && r.Outcome == "Pass"
            && r.Reason == "MatchedAuthorizedOwnerBaseline");
        Assert.Contains(summary.OracleVerifications, r =>
            r.RuleId == MSecurityRuleIds.MSEC101
            && r.EndpointId == "POST /api/v1/plans/{id}/versions"
            && r.Outcome == "Pass"
            && r.Reason == "MatchedAuthorizedOwnerBaseline");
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
