using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Enterprise.Options;
using NSubstitute;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave17BolaAndEvidencePackTests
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
    public async Task P0_EvidencePack_SupportsV1Legacy_Wave16V2_Wave17V2_RejectsTamperingAndUnsupportedVersions()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-w17-pack-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            SecurityComplianceEvidenceExporter exporter = new(
                Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions
                {
                    EvidenceOutputDirectory = tempDir
                }));

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "CompatAuditApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode { EndpointId = "GET /api/v1/orders/{id}" }
                ]
            };

            List<MSecurityFinding> findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC103,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API1:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-639",
                    EndpointId = "GET /api/v1/orders/{id}",
                    Message = "Cross-tenant BOLA detected.",
                    Evidence = "TenantB accessed TenantA entity.",
                    IsRuntimeFinding = true
                }
            ];

            // 1. Wave 17 pack (schemaVersion: 2, v2 digest)
            SecurityComplianceExportResult exported = await exporter.ExportAsync(
                graph,
                findings,
                personaProbesExecuted: 12,
                iastProbesExecuted: 4,
                businessLogicProbesExecuted: 3,
                boundaryMutationsExecuted: 5);

            Assert.Equal(2, exported.Pack.SchemaVersion);
            string wave17Json = await File.ReadAllTextAsync(exported.EvidencePackFilePath, Encoding.UTF8);
            Assert.Contains("\"schemaVersion\": 2", wave17Json, StringComparison.Ordinal);
            Assert.True(SecurityComplianceEvidenceExporter.VerifyEvidencePack(exported.EvidencePackFilePath, out string? w17Err), w17Err);
            Assert.True(SecurityComplianceEvidenceExporter.VerifyPack(exported.Pack, out string? w17MemErr), w17MemErr);

            // 2. Wave 16 pack (no schemaVersion property in JSON, v2 digest)
            JsonObject wave16Obj = JsonNode.Parse(wave17Json)!.AsObject();
            Assert.True(wave16Obj.Remove("schemaVersion"));
            string wave16Path = Path.Combine(tempDir, "wave16-no-version.json");
            await File.WriteAllTextAsync(wave16Path, wave16Obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
            Assert.True(SecurityComplianceEvidenceExporter.VerifyEvidencePack(wave16Path, out string? w16Err), w16Err);

            // 3. Synthetic pre-Wave-16 legacy v1 pack (no schemaVersion, no businessLogic/boundary fields, v1 digest)
            SecurityComplianceEvidencePack v1Pack = JsonSerializer.Deserialize<SecurityComplianceEvidencePack>(
                wave17Json,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
            v1Pack.SchemaVersion = 1;
            v1Pack.BusinessLogicProbesExecuted = 0;
            v1Pack.BoundaryMutationsExecuted = 0;
            v1Pack.PackSha256 = SecurityComplianceEvidenceExporter.ComputePackSha256V1(v1Pack);

            Assert.True(SecurityComplianceEvidenceExporter.VerifyPack(v1Pack, out string? v1MemErr), v1MemErr);

            JsonObject v1JsonObj = JsonNode.Parse(JsonSerializer.Serialize(
                v1Pack,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }))!.AsObject();
            v1JsonObj.Remove("schemaVersion");
            v1JsonObj.Remove("businessLogicProbesExecuted");
            v1JsonObj.Remove("boundaryMutationsExecuted");
            string legacyV1Path = Path.Combine(tempDir, "legacy-v1-no-version.json");
            await File.WriteAllTextAsync(legacyV1Path, v1JsonObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
            Assert.True(SecurityComplianceEvidenceExporter.VerifyEvidencePack(legacyV1Path, out string? v1FileErr), v1FileErr);

            // 4. Tampered Wave 16 pack (count modified) must fail both v1 and v2 digests
            JsonObject tamperedWave16Obj = JsonNode.Parse(await File.ReadAllTextAsync(wave16Path, Encoding.UTF8))!.AsObject();
            tamperedWave16Obj["businessLogicProbesExecuted"] = 999;
            string tamperedW16Path = Path.Combine(tempDir, "tampered-w16.json");
            await File.WriteAllTextAsync(tamperedW16Path, tamperedWave16Obj.ToJsonString(), Encoding.UTF8);
            Assert.False(SecurityComplianceEvidenceExporter.VerifyEvidencePack(tamperedW16Path, out string? tamperedW16Err));
            Assert.Contains("PackSha256", tamperedW16Err, StringComparison.OrdinalIgnoreCase);

            // 5. Tampered finding message in legacy v1 pack must fail
            string tamperedV1Path = Path.Combine(tempDir, "tampered-v1.json");
            string tamperedV1Json = (await File.ReadAllTextAsync(legacyV1Path, Encoding.UTF8))
                .Replace("Cross-tenant BOLA detected.", "Tampered finding!", StringComparison.Ordinal);
            await File.WriteAllTextAsync(tamperedV1Path, tamperedV1Json, Encoding.UTF8);
            Assert.False(SecurityComplianceEvidenceExporter.VerifyEvidencePack(tamperedV1Path, out string? tamperedV1Err));
            Assert.NotNull(tamperedV1Err);

            // 6. Unsupported schemaVersion: 99 must fail with clear error message
            JsonObject unsupportedObj = JsonNode.Parse(wave17Json)!.AsObject();
            unsupportedObj["schemaVersion"] = 99;
            string unsupportedPath = Path.Combine(tempDir, "unsupported-v99.json");
            await File.WriteAllTextAsync(unsupportedPath, unsupportedObj.ToJsonString(), Encoding.UTF8);
            Assert.False(SecurityComplianceEvidenceExporter.VerifyEvidencePack(unsupportedPath, out string? unsupportedErr));
            Assert.Equal("Unsupported evidence pack schemaVersion '99' (supported: 1..2).", unsupportedErr);

            SecurityComplianceEvidencePack unsupportedMem = JsonSerializer.Deserialize<SecurityComplianceEvidencePack>(
                unsupportedObj.ToJsonString(),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
            Assert.False(SecurityComplianceEvidenceExporter.VerifyPack(unsupportedMem, out string? unsupportedMemErr));
            Assert.Equal("Unsupported evidence pack schemaVersion '99' (supported: 1..2).", unsupportedMemErr);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task A8_EvidenceExporterAndPlugin_NeverDefaultToContentRootPath_UsesAuditOutputDirectoryOrTempFallback()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"muonroi-w17-a8-{Guid.NewGuid():N}");
        string fakeContentRoot = Path.Combine(tempRoot, "target-app-content-root");
        string customAuditOutputDir = Path.Combine(tempRoot, "custom-audit-output");
        string rootedComplianceDir = Path.Combine(tempRoot, "explicit-rooted-compliance");
        Directory.CreateDirectory(fakeContentRoot);
        List<string> createdFilesToClean = [];

        try
        {
            IHostEnvironment hostEnv = Substitute.For<IHostEnvironment>();
            hostEnv.ContentRootPath.Returns(fakeContentRoot);

            // 1. Default LicenseConfigs (ExportRootPath = "logs/compliance") + unset EvidenceOutputDirectory -> NEVER writes to ContentRootPath
            SecurityComplianceEvidenceExporter defaultExporter = new(
                options: Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions
                {
                    EvidenceOutputDirectory = null
                }),
                licenseConfigs: new LicenseConfigs(),
                complianceExportService: null,
                hostEnvironment: hostEnv);

            MApiSecurityGraph graph = new() { ApplicationName = "TargetApp" };
            SecurityComplianceExportResult defaultExport = await defaultExporter.ExportAsync(graph, [], 1, 1);
            createdFilesToClean.Add(defaultExport.EvidencePackFilePath);

            Assert.True(File.Exists(defaultExport.EvidencePackFilePath));
            Assert.False(
                defaultExport.EvidencePackFilePath.StartsWith(fakeContentRoot, StringComparison.OrdinalIgnoreCase),
                $"Evidence pack must never be written under ContentRootPath: {defaultExport.EvidencePackFilePath}");
            Assert.StartsWith(
                Path.Combine(Path.GetTempPath(), "muonroi-security-testing", "evidence-packs"),
                defaultExport.EvidencePackFilePath,
                StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.GetFileSystemEntries(fakeContentRoot));

            // 2. EnterpriseSecuritySuitePlugin honors hostContext.Properties["Muonroi.SecurityTesting.AuditOutputDirectory"]
            EnterpriseSecurityAuditOptions pluginOpts = new()
            {
                EvidenceOutputDirectory = null,
                ExportComplianceEvidencePack = true,
                EnableBusinessLogicScenarioPacks = false,
                EnableExtendedIastSinkProbes = false
            };

            ISecurityEnterpriseLicenseGate licenseGate = Substitute.For<ISecurityEnterpriseLicenseGate>();
            SecurityProbeCaptureContext captureCtx = new();
            DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
            StatefulCrudAttackRunner runner = CreateRunner(pluginOpts);
            SecurityComplianceEvidenceExporter pluginExporter = new(
                Microsoft.Extensions.Options.Options.Create(pluginOpts),
                licenseConfigs: new LicenseConfigs(),
                hostEnvironment: hostEnv);

            EnterpriseSecuritySuitePlugin plugin = new(
                licenseGate,
                runner,
                pluginExporter,
                dbInterceptor,
                Microsoft.Extensions.Options.Options.Create(pluginOpts));

            await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
            StubHostContext hostCtxWithAuditDir = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))))
            {
                BaseAddress = new Uri("http://localhost")
            });
            hostCtxWithAuditDir.Properties["Muonroi.SecurityTesting.AuditOutputDirectory"] = customAuditOutputDir;

            MSecurityEnterpriseRunResult pluginResult = await plugin.ExecuteEnterpriseAuditAsync(hostCtxWithAuditDir, graph);
            Assert.NotNull(pluginResult.EvidencePackFilePath);
            createdFilesToClean.Add(pluginResult.EvidencePackFilePath);
            Assert.StartsWith(customAuditOutputDir, pluginResult.EvidencePackFilePath, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.GetFileSystemEntries(fakeContentRoot));

            // 3. Explicit rooted Compliance.ExportRootPath is still honored
            SecurityComplianceEvidenceExporter rootedComplianceExporter = new(
                options: Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions { EvidenceOutputDirectory = null }),
                licenseConfigs: new LicenseConfigs
                {
                    Compliance = new MComplianceConfigs
                    {
                        ExportRootPath = rootedComplianceDir,
                        EvidencePackFolderName = "evidence-packs"
                    }
                },
                hostEnvironment: hostEnv);

            SecurityComplianceExportResult rootedRes = await rootedComplianceExporter.ExportAsync(graph, [], 1, 1);
            Assert.StartsWith(Path.Combine(rootedComplianceDir, "evidence-packs"), rootedRes.EvidencePackFilePath, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            foreach (string file in createdFilesToClean)
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }

            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void A1_EndpointPayloadSynthesizer_ChecksParameterOverridesCaseInsensitivelyBeforeTargetEntityId()
    {
        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "GET /api/v1/workspaces/{id}/versions/{versionId}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "GET",
                RouteTemplate = "/api/v1/workspaces/{id}/versions/{versionId}"
            }
        };

        // Intentionally use a case-sensitive dictionary with mismatched casing to prove case-insensitive lookup.
        Dictionary<string, string> overrides = new(StringComparer.Ordinal)
        {
            ["ID"] = "ws-parent-101",
            ["VersionId"] = "ver-child-202"
        };

        string uri = EndpointPayloadSynthesizer.BuildRequestUri(
            endpoint,
            new EnterpriseSecurityAuditOptions(),
            targetEntityId: "should-not-overwrite",
            parameterOverrides: overrides);

        Assert.Equal("/api/v1/workspaces/ws-parent-101/versions/ver-child-202", uri);
    }

    [Fact]
    public async Task A1_StatefulCrudAttackRunner_TwoPassSeedingAndMultiIdRouteResolution_SeparatesParentAndChildIds()
    {
        const string workspaceId = "11111111-1111-4111-8111-111111111111";
        const string versionId = "22222222-2222-4222-8222-222222222222";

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

        ConcurrentBag<string> observedChildGetPaths = [];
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
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($"{{\"id\":\"{workspaceId}\"}}", Encoding.UTF8, "application/json")
                });
            }

            if (req.Method == HttpMethod.Post &&
                string.Equals(path, $"/api/v1/workspaces/{workspaceId}/versions", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($"{{\"id\":\"{versionId}\",\"workspaceId\":\"{workspaceId}\"}}", Encoding.UTF8, "application/json")
                });
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/api/v1/workspaces/", StringComparison.OrdinalIgnoreCase))
            {
                observedChildGetPaths.Add(path);
                if (string.Equals(path, $"/api/v1/workspaces/{workspaceId}/versions/{versionId}", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal))
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(
                                $"{{\"data\":{{\"id\":\"{versionId}\",\"workspaceId\":\"{workspaceId}\",\"status\":\"Active\"}}}}",
                                Encoding.UTF8,
                                "application/json")
                        });
                    }

                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }

                // Wrong IDs (for example workspaces/X/versions/X) strictly return 404.
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "MultiIdRouteApp",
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
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/workspaces",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/workspaces"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces/{id}/versions/{versionId}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/workspaces/{id}/versions/{versionId}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.True(hostCtx.Properties.TryGetValue("Muonroi.SecurityTesting.SeededEntityIds", out object? propObj));
        IReadOnlyDictionary<string, string> propSeeded = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(propObj);
        Assert.Equal(workspaceId, propSeeded["workspaces"]);
        Assert.Equal(versionId, propSeeded["versions"]);
        Assert.Equal(versionId, propSeeded["/api/v1/workspaces/{id}/versions/{versionId}"]);

        Assert.Contains($"/api/v1/workspaces/{workspaceId}/versions/{versionId}", observedChildGetPaths);
        Assert.DoesNotContain($"/api/v1/workspaces/{workspaceId}/versions/{workspaceId}", observedChildGetPaths);
        Assert.DoesNotContain($"/api/v1/workspaces/{versionId}/versions/{versionId}", observedChildGetPaths);

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord bola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/workspaces/{id}/versions/{versionId}");
        Assert.Equal("Pass", bola.Outcome);
        Assert.Equal(404, bola.StatusCode);
        Assert.Equal(200, bola.OwnerStatusCode);
        Assert.Equal("ResourceNotFound", bola.Reason);
        Assert.Equal("NonEmptyData", bola.OwnerDataState);
        Assert.Contains("OwnerDataState=NonEmptyData", bola.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A1_StatefulCrudAttackRunner_EfCoreDbContextFallbackHarvester_DiscoversUnseededEntityByTenant()
    {
        Guid tenantBNotifId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        Guid tenantANotifId = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
        string dbName = $"wave17-notif-db-{Guid.NewGuid():N}";

        ServiceCollection services = new();
        services.AddDbContext<Wave17NotificationDbContext>(opts => opts.UseInMemoryDatabase(dbName));
        RegisteredDbContextRegistry registry = new();
        registry.Register(typeof(Wave17NotificationDbContext));
        services.AddSingleton(registry);

        await using ServiceProvider sp = services.BuildServiceProvider();
        await using (AsyncServiceScope seedScope = sp.CreateAsyncScope())
        {
            Wave17NotificationDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave17NotificationDbContext>();
            // Insert Tenant-B row FIRST to prove the EF fallback filters by TenantAId.
            db.Notifications.Add(new Wave17Notification
            {
                Id = tenantBNotifId,
                TenantId = "TENANT-B",
                Message = "Foreign tenant alert"
            });
            db.Notifications.Add(new Wave17Notification
            {
                Id = tenantANotifId,
                TenantId = "TENANT-A",
                Message = "Owner tenant alert"
            });
            await db.SaveChangesAsync();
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
                string.Equals(path, $"/api/v1/notifications/{tenantANotifId}", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $"{{\"id\":\"{tenantANotifId}\",\"message\":\"Owner tenant alert\"}}",
                            Encoding.UTF8,
                            "application/json")
                    })
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        // No POST producer and no GET collection endpoint for notifications — only parameterized item GET.
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "ConsumerSeededNotificationApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/notifications/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/notifications/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.SeededEntityIds);
        Assert.Equal(tenantANotifId.ToString(), summary.SeededEntityIds["notifications"]);

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord bola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/notifications/{id}");
        Assert.Equal("Pass", bola.Outcome);
        Assert.Equal(404, bola.StatusCode);
        Assert.Equal(200, bola.OwnerStatusCode);
        Assert.Equal("NonEmptyData", bola.OwnerDataState);
    }

    [Fact]
    public async Task A2_PutAndPatch_EchoesOwnerGetDomainValues_AndRetries400ValidationErrors()
    {
        const string ruleVersionId = "33333333-3333-4333-8333-333333333333";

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

        ConcurrentBag<string> putBodiesReceived = [];
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string claimTenant = claimVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (req.Method == HttpMethod.Post && string.Equals(path, "/api/v1/rule-versions", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($"{{\"id\":\"{ruleVersionId}\"}}", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get &&
                string.Equals(path, $"/api/v1/rule-versions/{ruleVersionId}", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                // Envelope with real domain enum/scope/ruleType values that generic synthesizer cannot guess.
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"data\":{{\"id\":\"{ruleVersionId}\",\"name\":\"OrderValidation\",\"scope\":\"Global\",\"ruleType\":\"Validation\",\"status\":\"Draft\"}}}}",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (req.Method == HttpMethod.Put &&
                string.Equals(path, $"/api/v1/rule-versions/{ruleVersionId}", StringComparison.OrdinalIgnoreCase))
            {
                string rawBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "{}";
                putBodiesReceived.Add($"{claimTenant}|{rawBody}");

                using JsonDocument doc = JsonDocument.Parse(rawBody);
                JsonElement root = doc.RootElement;
                string? scopeVal = root.TryGetProperty("scope", out JsonElement sEl) ? sEl.GetString() : null;
                string? ruleTypeVal = root.TryGetProperty("ruleType", out JsonElement rtEl) ? rtEl.GetString() : null;
                string? statusVal = root.TryGetProperty("status", out JsonElement stEl) ? stEl.GetString() : null;
                string? shortCodeVal = root.TryGetProperty("shortCode", out JsonElement scEl) ? scEl.GetString() : null;

                // Strict DTO validation runs before tenant check.
                if (!string.Equals(scopeVal, "Global", StringComparison.Ordinal) ||
                    !string.Equals(ruleTypeVal, "Validation", StringComparison.Ordinal) ||
                    !string.Equals(statusVal, "Draft", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"errors":{"Scope":["Invalid scope enum"]}}""", Encoding.UTF8, "application/json")
                    };
                }

                // ShortCode is not in GET response so initial PUT triggers validation retry -> "AA".
                if (string.IsNullOrWhiteSpace(shortCodeVal) || shortCodeVal.Length > 2)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent(
                            """{"errors":{"ShortCode":["The length of 'ShortCode' must be 2 characters or fewer."]}}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                if (!string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"data\":{{\"id\":\"{ruleVersionId}\",\"scope\":\"Global\",\"ruleType\":\"Validation\",\"status\":\"Draft\",\"shortCode\":\"{shortCodeVal}\"}}}}",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "EchoMutationApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/rule-versions",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/rule-versions" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/rule-versions/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/rule-versions/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/rule-versions/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/rule-versions/{id}",
                        RequestBodyTypeName = typeof(UpdateRuleVersionRequestDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.Contains(putBodiesReceived, entry =>
            entry.StartsWith("TENANT-B|", StringComparison.Ordinal) &&
            entry.Contains("\"scope\":\"Global\"", StringComparison.Ordinal) &&
            entry.Contains("\"ruleType\":\"Validation\"", StringComparison.Ordinal) &&
            entry.Contains("\"status\":\"Draft\"", StringComparison.Ordinal) &&
            entry.Contains("\"shortCode\":\"AA\"", StringComparison.Ordinal));

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord putBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "PUT /api/v1/rule-versions/{id}");
        Assert.Equal("Pass", putBola.Outcome);
        Assert.Equal(404, putBola.StatusCode);
        Assert.Equal(200, putBola.OwnerStatusCode);
        Assert.Equal("ResourceNotFound", putBola.Reason);
    }

    [Fact]
    public async Task A3_CrossTenantBola_BusinessLayer4xxRejection_PassesOnlyWhenOwnerBaselineSucceeded2xx()
    {
        const string contractId = "44444444-4444-4444-8444-444444444444";
        const string brokenId = "55555555-5555-4555-8555-555555555555";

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
            ["/api/v1/contracts"] = contractId,
            ["/api/v1/broken-contracts"] = brokenId
        }));
        await using ServiceProvider sp = services.BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (req.Method == HttpMethod.Put &&
                string.Equals(path, $"/api/v1/contracts/{contractId}", StringComparison.OrdinalIgnoreCase))
            {
                // Owner succeeds 200 OK; foreign tenant rejected by domain rule with 422 Unprocessable Entity (0 writes).
                return string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"id\":\"{contractId}\",\"updated\":true}}", Encoding.UTF8, "application/json")
                    })
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                    {
                        Content = new StringContent("""{"error":"Contract does not belong to current tenant"}""", Encoding.UTF8, "application/json")
                    });
            }

            if (req.Method == HttpMethod.Patch &&
                string.Equals(path, $"/api/v1/broken-contracts/{brokenId}", StringComparison.OrdinalIgnoreCase))
            {
                // Both owner and attacker fail pre-business validation with 400 -> must stay NotEvaluated.
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":"Unresolvable required field"}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Business4xxApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/contracts/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/contracts/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/broken-contracts/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PATCH", RouteTemplate = "/api/v1/broken-contracts/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);
        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord businessRejected = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "PUT /api/v1/contracts/{id}");
        Assert.Equal("Pass", businessRejected.Outcome);
        Assert.Equal(422, businessRejected.StatusCode);
        Assert.Equal(200, businessRejected.OwnerStatusCode);
        Assert.Equal("BusinessRejectedForForeignTenant", businessRejected.Reason);
        Assert.Equal("NonEmptyData", businessRejected.OwnerDataState);
        Assert.Contains("OwnerDataState=NonEmptyData", businessRejected.Details ?? string.Empty, StringComparison.Ordinal);

        SecurityOracleVerificationRecord preValidation = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "PATCH /api/v1/broken-contracts/{id}");
        Assert.Equal("NotEvaluated", preValidation.Outcome);
        Assert.Equal(400, preValidation.StatusCode);
        Assert.Equal(400, preValidation.OwnerStatusCode);
        Assert.Equal("RejectedBeforeAuthOrBusinessLayer", preValidation.Reason);
        Assert.Equal("NotCaptured", preValidation.OwnerDataState);
        Assert.Contains("OwnerDataState=NotCaptured", preValidation.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OracleTransparency_OwnerDataState_PopulatedOnEveryVerificationRecord_DistinguishesEmptyVsNonEmpty()
    {
        const string workspaceId = "66666666-6666-4666-8666-666666666666";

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
            ["/api/v1/workspaces"] = workspaceId
        }));
        await using ServiceProvider sp = services.BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (req.Method == HttpMethod.Get &&
                string.Equals(path, $"/api/v1/workspaces/{workspaceId}/pending", StringComparison.OrdinalIgnoreCase))
            {
                // Empty collection even for owner -> OwnerDataState=EmptyOrNull -> NotEvaluated
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json")
                });
            }

            if (req.Method == HttpMethod.Get &&
                string.Equals(path, $"/api/v1/workspaces/{workspaceId}/versions", StringComparison.OrdinalIgnoreCase))
            {
                // Owner gets non-empty data; attacker gets empty envelope -> OwnerDataState=NonEmptyData -> Pass
                string body = string.Equals(claimTenant, "TENANT-A", StringComparison.Ordinal)
                    ? """{"data":[{"id":"ver-1","name":"v1"}]}"""
                    : """{"data":[]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "OwnerDataStateApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces/{id}/pending",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/workspaces/{id}/pending" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces/{id}/versions",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/workspaces/{id}/versions" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/orphans/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/orphans/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);
        Assert.NotEmpty(summary.OracleVerifications);

        // Every single verification record MUST carry OwnerDataState both as property and in Details.
        foreach (SecurityOracleVerificationRecord rec in summary.OracleVerifications)
        {
            Assert.False(string.IsNullOrWhiteSpace(rec.OwnerDataState), $"Missing OwnerDataState on {rec.RuleId} {rec.EndpointId} ({rec.Reason}).");
            Assert.Contains($"OwnerDataState={rec.OwnerDataState}", rec.Details ?? string.Empty, StringComparison.Ordinal);
        }

        SecurityOracleVerificationRecord pendingBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "GET /api/v1/workspaces/{id}/pending");
        Assert.Equal("NotEvaluated", pendingBola.Outcome);
        Assert.Equal("EmptyOrNull", pendingBola.OwnerDataState);

        SecurityOracleVerificationRecord versionsBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "GET /api/v1/workspaces/{id}/versions");
        Assert.Equal("Pass", versionsBola.Outcome);
        Assert.Equal("EmptyOrNullDataEnvelope", versionsBola.Reason);
        Assert.Equal("NonEmptyData", versionsBola.OwnerDataState);

        SecurityOracleVerificationRecord orphanBola = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "GET /api/v1/orphans/{id}");
        Assert.Equal("NotEvaluated", orphanBola.Outcome);
        Assert.Equal("NoSeededEntityForResourceFamily", orphanBola.Reason);
        Assert.Equal("NotCaptured", orphanBola.OwnerDataState);
    }

    private sealed class UpdateRuleVersionRequestDto
    {
        public string Name { get; set; } = string.Empty;
        public string Scope { get; set; } = string.Empty;
        public string RuleType { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string ShortCode { get; set; } = string.Empty;
    }

    private sealed class Wave17Notification
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class Wave17NotificationDbContext(DbContextOptions<Wave17NotificationDbContext> options)
        : DbContext(options)
    {
        public DbSet<Wave17Notification> Notifications => Set<Wave17Notification>();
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
