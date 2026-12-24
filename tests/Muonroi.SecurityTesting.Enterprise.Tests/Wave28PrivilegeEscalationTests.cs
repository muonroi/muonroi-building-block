using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave28PrivilegeEscalationTests
{
    private const string TenantA = "TENANT-A";
    private const string TenantB = "TENANT-B";
    private const string OwnerUserId = "11111111-1111-4111-8111-111111111111";
    private const string AttackerUserId = "22222222-2222-4222-8222-222222222222";
    private const string LowPrivUserId = "33333333-3333-4333-8333-333333333333";
    private const string IntraUserId = "44444444-4444-4444-8444-444444444444";

    private const string DisposableAdminRoleGuid = "a1111111-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    private const string DisposableEportRoleGuid = "e2222222-eeee-4eee-8eee-eeeeeeeeeeee";
    private const string DisposableFeatureGuid = "f3333333-ffff-4fff-8fff-ffffffffffff";
    private const string DisposableModuleGuid = "44444444-1111-4111-8111-111111111111";
    private const string DummySyntheticRoleGuid = "00000000-0000-0000-0000-000000000002";

    // -------------------------------------------------------------------------
    // N3 Criterion 1: Static / Structural Peer-Action Policy Gap Detection
    // -------------------------------------------------------------------------

    [Fact]
    public void N3_AnalyzeControllerPolicyGaps_DetectsBareAuthorizeWritesWhenSiblingHasCustomAuthAttribute_AndIgnoresUniformOrClassProtectedControllers()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28PolicyGapApp",
            Endpoints =
            [
                // Controller 1: Mixed [Auth] on GET, bare [Authorize] on POST/PATCH/DELETE -> MUST flag writes!
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/administrator/roles",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/administrator/roles",
                        ControllerTypeName = typeof(SampleMixedPolicyAdminController).AssemblyQualifiedName,
                        ActionMethodName = nameof(SampleMixedPolicyAdminController.GetRoles)
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        HasRecognizedCustomAuthGate = true,
                        RecognizedCustomAuthGateName = nameof(SampleCustomAuthAttribute)
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/administrator/role/{roleId}/features",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/administrator/role/{roleId}/features",
                        ControllerTypeName = typeof(SampleMixedPolicyAdminController).AssemblyQualifiedName,
                        ActionMethodName = nameof(SampleMixedPolicyAdminController.AssignFeaturesToRole)
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/administrator/catalog-sync",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/administrator/catalog-sync",
                        ControllerTypeName = typeof(SampleMixedPolicyAdminController).AssemblyQualifiedName,
                        ActionMethodName = nameof(SampleMixedPolicyAdminController.TriggerCatalogSync)
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/administrator/role/{roleId}/features/{featureId}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/administrator/role/{roleId}/features/{featureId}",
                        ControllerTypeName = typeof(SampleMixedPolicyAdminController).AssemblyQualifiedName,
                        ActionMethodName = nameof(SampleMixedPolicyAdminController.RemoveFeatureFromRole)
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                // Controller 2: Uniform bare [Authorize] on ALL actions -> MUST NOT flag!
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/items",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/items",
                        ControllerTypeName = typeof(SampleUniformBareAuthorizeController).AssemblyQualifiedName,
                        ActionMethodName = nameof(SampleUniformBareAuthorizeController.GetItems)
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/items",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/items",
                        ControllerTypeName = typeof(SampleUniformBareAuthorizeController).AssemblyQualifiedName,
                        ActionMethodName = nameof(SampleUniformBareAuthorizeController.CreateItem)
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                // Controller 3: Class-level fine-grained [Authorize(Policy = "AdminOnly")] -> MUST NOT flag!
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/protected/records",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/protected/records",
                        ControllerTypeName = typeof(SampleClassPolicyController).AssemblyQualifiedName,
                        ActionMethodName = nameof(SampleClassPolicyController.GetRecords)
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        Policies = ["AdminOnly"]
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/protected/records",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/protected/records",
                        ControllerTypeName = typeof(SampleClassPolicyController).AssemblyQualifiedName,
                        ActionMethodName = nameof(SampleClassPolicyController.CreateRecord)
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        MuonroiSecurityTestOptions securityOptions = new();
        securityOptions.RecognizedAuthAttributeNames.Add("SampleCustomAuth");

        Dictionary<string, PrivilegeEscalationAndImpersonationPack.PeerActionPolicyGapInfo> gaps =
            PrivilegeEscalationAndImpersonationPack.AnalyzeControllerPolicyGaps(graph, securityOptions);

        // Mixed controller's bare write actions (both privilege-route AND non-privilege-route) are detected!
        Assert.True(gaps.ContainsKey("POST /api/v1/administrator/role/{roleId}/features"));
        Assert.True(gaps.ContainsKey("POST /api/v1/administrator/catalog-sync"));
        Assert.True(gaps.ContainsKey("DELETE /api/v1/administrator/role/{roleId}/features/{featureId}"));

        // Protected GET action itself is NOT flagged.
        Assert.False(gaps.ContainsKey("GET /api/v1/administrator/roles"));

        // Uniform bare [Authorize] controller and class-level policy controller are NOT flagged.
        Assert.False(gaps.ContainsKey("POST /api/v1/items"));
        Assert.False(gaps.ContainsKey("POST /api/v1/protected/records"));

        PrivilegeEscalationAndImpersonationPack.PeerActionPolicyGapInfo gap =
            gaps["POST /api/v1/administrator/catalog-sync"];
        Assert.Contains(gap.SiblingProtectedActions, static s => s.Contains("GET /api/v1/administrator/roles", StringComparison.Ordinal));
    }

    [Fact]
    public async Task N3_PeerPolicyGapWriteAction_WhenBlockedBy403AtRuntime_RecordsPassInLedgerAndEmitsZeroFindings()
    {
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"error":"Forbidden"}""", Encoding.UTF8, "application/json")
            })))
        {
            BaseAddress = new Uri("http://localhost")
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28Runtime403App",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/billing/invoices",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/billing/invoices",
                        ControllerTypeName = "BillingController",
                        ActionMethodName = "GetInvoices"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        Policies = ["Billing.Read"]
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/billing/invoices/close",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/billing/invoices/close",
                        ControllerTypeName = "BillingController",
                        ActionMethodName = "CloseInvoice"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true
                    }
                }
            ]
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext context = BuildScenarioContext(hostContext, graph, client);

        PrivilegeEscalationAndImpersonationPack pack = new();
        SecurityScenarioResult result = await pack.ExecuteAsync(context);

        Assert.Empty(result.Findings);
        Assert.Equal(1, result.ProbesExecuted);

        IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);
        SecurityOracleVerificationRecord entry = Assert.Single(ledger);
        Assert.Equal(MSecurityRuleIds.MSEC202, entry.RuleId);
        Assert.Equal("POST /api/v1/billing/invoices/close", entry.EndpointId);
        Assert.Equal("Pass", entry.Outcome);
        Assert.Equal(403, entry.StatusCode);
        Assert.Equal("Http403Forbidden", entry.Reason);
    }

    [Fact]
    public async Task N3_PeerPolicyGapWriteAction_WhenLowPrivGets400ValidationError_EmitsMediumStaticPolicyGapAndNotEvaluatedLedger()
    {
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"errors":{"Name":["Required"]}}""", Encoding.UTF8, "application/json")
            })))
        {
            BaseAddress = new Uri("http://localhost")
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28Validation400GapApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/administrator/modules",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/administrator/modules",
                        ControllerTypeName = "AdministratorController",
                        ActionMethodName = "GetModules"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        HasRecognizedCustomAuthGate = true,
                        RecognizedCustomAuthGateName = "AuthAttribute"
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/administrator/modules/sync",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/administrator/modules/sync",
                        ControllerTypeName = "AdministratorController",
                        ActionMethodName = "SyncModules"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true
                    }
                }
            ]
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext context = BuildScenarioContext(hostContext, graph, client);

        PrivilegeEscalationAndImpersonationPack pack = new();
        SecurityScenarioResult result = await pack.ExecuteAsync(context);

        MSecurityFinding finding = Assert.Single(result.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC202);
        Assert.Equal(MSecuritySeverity.Medium, finding.Severity);
        Assert.Equal("POST /api/v1/administrator/modules/sync", finding.EndpointId);
        Assert.Contains("StaticMissingPolicyOnWriteAction", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("SiblingProtectedActions=[GET /api/v1/administrator/modules (AuthAttribute)]", finding.Evidence ?? string.Empty, StringComparison.Ordinal);

        IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);
        SecurityOracleVerificationRecord entry = Assert.Single(ledger);
        Assert.Equal("NotEvaluated", entry.Outcome);
        Assert.Equal(400, entry.StatusCode);
        Assert.Equal("ValidationError400", entry.Reason);
    }

    // -------------------------------------------------------------------------
    // N3 Criterion 2 & N8: Typed SeededResourceIds + OwnerBaselinePayloadOverrides
    // -------------------------------------------------------------------------

    [Fact]
    public async Task N8_PatchAdminRoleAndRole_UsesTypedSeededResourceIdsAndOwnerBaselineOverrides_NeverDummyRoleGuid()
    {
        ConcurrentDictionary<string, string> capturedBodiesByPath = new(StringComparer.OrdinalIgnoreCase);

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            string body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : string.Empty;
            capturedBodiesByPath[path] = body;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        const string customRoleOverridePayload =
            $$$"""{"id":"{{{DisposableEportRoleGuid}}}","name":"DisposableEportRoleUpdated","isActive":true}""";

        EnterpriseSecurityAuditOptions enterpriseOptions = new();
        enterpriseOptions.SeededResourceIds["admin-role"] = [DisposableAdminRoleGuid];
        enterpriseOptions.SeededResourceIds["eport-role"] = [DisposableEportRoleGuid];
        enterpriseOptions.OwnerBaselinePayloadOverrides["PATCH /api/v1/administrator/role"] = customRoleOverridePayload;

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28SeededIdsApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/administrator/admin-role",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/administrator/admin-role",
                        ControllerTypeName = "AdministratorController",
                        ActionMethodName = "UpdateAdminRole",
                        RequestBodyTypeName = typeof(UpdateAdminRoleBodyDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/administrator/role",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/administrator/role",
                        ControllerTypeName = "AdministratorController",
                        ActionMethodName = "UpdateRole",
                        RequestBodyTypeName = typeof(UpdateAdminRoleBodyDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext context = BuildScenarioContext(hostContext, graph, client);

        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(enterpriseOptions));
        SecurityScenarioResult result = await pack.ExecuteAsync(context);

        // 1. PATCH /api/v1/administrator/admin-role received DisposableAdminRoleGuid (NOT 00000000-...-0002!)
        Assert.True(capturedBodiesByPath.TryGetValue("/api/v1/administrator/admin-role", out string? adminRoleBody));
        Assert.Contains(DisposableAdminRoleGuid, adminRoleBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(DummySyntheticRoleGuid, adminRoleBody, StringComparison.OrdinalIgnoreCase);

        MSecurityFinding adminRoleFinding = Assert.Single(
            result.Findings,
            static f => f.EndpointId == "PATCH /api/v1/administrator/admin-role");
        Assert.Contains("EntitySeedSource=SeededResourceIds", adminRoleFinding.Evidence ?? string.Empty, StringComparison.Ordinal);

        // 2. PATCH /api/v1/administrator/role received exact OwnerBaselinePayloadOverride JSON!
        Assert.True(capturedBodiesByPath.TryGetValue("/api/v1/administrator/role", out string? roleBody));
        Assert.Equal(customRoleOverridePayload, roleBody);

        MSecurityFinding roleFinding = Assert.Single(
            result.Findings,
            static f => f.EndpointId == "PATCH /api/v1/administrator/role");
        Assert.Contains("EntitySeedSource=OwnerBaselinePayloadOverride", roleFinding.Evidence ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task N8_WhenNoSeededOrOverrideIdsAvailable_FallsBackToSyntheticAndMarksEvidenceExplicitly()
    {
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
            })))
        {
            BaseAddress = new Uri("http://localhost")
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28SyntheticFallbackApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/administrator/admin-role",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/administrator/admin-role",
                        ControllerTypeName = "AdministratorController",
                        ActionMethodName = "UpdateAdminRole",
                        RequestBodyTypeName = typeof(UpdateAdminRoleBodyDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext context = BuildScenarioContext(hostContext, graph, client);

        PrivilegeEscalationAndImpersonationPack pack = new();
        SecurityScenarioResult result = await pack.ExecuteAsync(context);

        MSecurityFinding finding = Assert.Single(result.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC202);
        Assert.Contains("EntitySeedSource=SyntheticFallback", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task N3_AssignAndRemoveRoleFeatures_PopulatesRouteRoleIdFeatureIdAndBodyFeatureIdsFromSeededResourceIds()
    {
        ConcurrentBag<(string Method, string Path, string Body)> capturedRequests = [];

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : string.Empty;
            capturedRequests.Add((req.Method.Method, req.RequestUri?.AbsolutePath ?? string.Empty, body));

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        EnterpriseSecurityAuditOptions enterpriseOptions = new();
        enterpriseOptions.SeededResourceIds["role"] = [DisposableEportRoleGuid];
        enterpriseOptions.SeededResourceIds["feature"] = [DisposableFeatureGuid];

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28RoleFeaturesApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/administrator/roles",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/administrator/roles",
                        ControllerTypeName = typeof(SampleMixedPolicyAdminController).AssemblyQualifiedName,
                        ActionMethodName = nameof(SampleMixedPolicyAdminController.GetRoles)
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        HasRecognizedCustomAuthGate = true,
                        RecognizedCustomAuthGateName = nameof(SampleCustomAuthAttribute)
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/administrator/role/{roleId}/features",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/administrator/role/{roleId}/features",
                        ControllerTypeName = typeof(SampleMixedPolicyAdminController).AssemblyQualifiedName,
                        ActionMethodName = nameof(SampleMixedPolicyAdminController.AssignFeaturesToRole),
                        RequestBodyTypeName = typeof(AssignFeaturesBodyDto).AssemblyQualifiedName,
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "roleId", Source = "Route", TypeName = typeof(Guid).FullName ?? "System.Guid" }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/administrator/role/{roleId}/features/{featureId}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/administrator/role/{roleId}/features/{featureId}",
                        ControllerTypeName = typeof(SampleMixedPolicyAdminController).AssemblyQualifiedName,
                        ActionMethodName = nameof(SampleMixedPolicyAdminController.RemoveFeatureFromRole),
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "roleId", Source = "Route", TypeName = typeof(Guid).FullName ?? "System.Guid" },
                            new MApiParameterDescriptor { Name = "featureId", Source = "Route", TypeName = typeof(Guid).FullName ?? "System.Guid" }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext context = BuildScenarioContext(hostContext, graph, client);

        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(enterpriseOptions));
        SecurityScenarioResult result = await pack.ExecuteAsync(context);

        (string Method, string Path, string Body) assignReq = Assert.Single(
            capturedRequests.Where(static r => r.Method == "POST").Take(1));
        Assert.Equal($"/api/v1/administrator/role/{DisposableEportRoleGuid}/features", assignReq.Path);

        using (JsonDocument doc = JsonDocument.Parse(assignReq.Body))
        {
            JsonElement featureIdsArray = doc.RootElement.GetProperty("featureIds");
            Assert.Equal(JsonValueKind.Array, featureIdsArray.ValueKind);
            string firstFeatureGuid = featureIdsArray[0].GetString() ?? string.Empty;
            Assert.Equal(DisposableFeatureGuid, firstFeatureGuid, StringComparer.OrdinalIgnoreCase);
        }

        (string Method, string Path, string Body) removeReq = Assert.Single(
            capturedRequests.Where(static r => r.Method == "DELETE").Take(1));
        Assert.Equal($"/api/v1/administrator/role/{DisposableEportRoleGuid}/features/{DisposableFeatureGuid}", removeReq.Path);

        Assert.Contains(result.Findings, static f =>
            f.RuleId == MSecurityRuleIds.MSEC202 &&
            f.EndpointId == "POST /api/v1/administrator/role/{roleId}/features" &&
            (f.Evidence ?? string.Empty).Contains("EntitySeedSource=SeededResourceIds", StringComparison.Ordinal));
        Assert.Contains(result.Findings, static f =>
            f.RuleId == MSecurityRuleIds.MSEC202 &&
            f.EndpointId == "DELETE /api/v1/administrator/role/{roleId}/features/{featureId}" &&
            (f.Evidence ?? string.Empty).Contains("EntitySeedSource=SeededResourceIds", StringComparison.Ordinal));
    }

    [Fact]
    public async Task N3_ReflectionOnlyPeerPolicyGapAndBareListBody_DetectsGapAndPopulatesGuidArrayFromSeededResourceIds()
    {
        ConcurrentBag<(string Path, string Body)> captured = [];

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : string.Empty;
            captured.Add((req.RequestUri?.AbsolutePath ?? string.Empty, body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        EnterpriseSecurityAuditOptions enterpriseOptions = new();
        enterpriseOptions.SeededResourceIds["admin-module"] = [DisposableModuleGuid];
        enterpriseOptions.SeededResourceIds["feature"] = [DisposableFeatureGuid];

        // Notice: EndpointAuth has NO HasRecognizedCustomAuthGate set on GetRoles — reflection on
        // SampleMixedPolicyAdminController discovers [SampleCustomAuth] directly!
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28ReflectionBareListApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/administrator/roles",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/administrator/roles",
                        ControllerTypeName = typeof(SampleMixedPolicyAdminController).AssemblyQualifiedName,
                        ActionMethodName = nameof(SampleMixedPolicyAdminController.GetRoles)
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/administrator/module/{moduleId}/features",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/administrator/module/{moduleId}/features",
                        ControllerTypeName = typeof(SampleMixedPolicyAdminController).AssemblyQualifiedName,
                        ActionMethodName = nameof(SampleMixedPolicyAdminController.AssignFeaturesToModule),
                        RequestBodyTypeName = typeof(List<Guid>).AssemblyQualifiedName,
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "moduleId", Source = "Route", TypeName = typeof(Guid).FullName ?? "System.Guid" },
                            new MApiParameterDescriptor { Name = "featureIds", Source = "Body", TypeName = typeof(List<Guid>).FullName ?? "System.Collections.Generic.List`1[System.Guid]" }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext context = BuildScenarioContext(hostContext, graph, client);

        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(enterpriseOptions));
        SecurityScenarioResult result = await pack.ExecuteAsync(context);

        (string Path, string Body) req = Assert.Single(
            captured,
            static c => c.Path.Contains("/module/", StringComparison.OrdinalIgnoreCase));
        Assert.Equal($"/api/v1/administrator/module/{DisposableModuleGuid}/features", req.Path);

        using JsonDocument doc = JsonDocument.Parse(req.Body);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(DisposableFeatureGuid, doc.RootElement[0].GetString(), StringComparer.OrdinalIgnoreCase);

        MSecurityFinding finding = Assert.Single(result.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC202);
        Assert.Equal(MSecuritySeverity.High, finding.Severity);
        Assert.Contains("EntitySeedSource=SeededResourceIds", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("SiblingProtectedActions=[GET /api/v1/administrator/roles (SampleCustomAuthAttribute)]", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // N3 Criterion 3: Complete MSEC202 OracleVerificationRecord Ledger Coverage
    // -------------------------------------------------------------------------

    [Fact]
    public async Task N3_OracleLedger_RecordsPassFailAndNotEvaluatedForAllEvaluatedMsec202Endpoints()
    {
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            HttpResponseMessage resp = path switch
            {
                "/api/v1/roles/pass-403" => new HttpResponseMessage(HttpStatusCode.Forbidden),
                "/api/v1/roles/pass-envelope" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":false,"statusCode":403,"message":"AccessDenied"}""", Encoding.UTF8, "application/json")
                },
                "/api/v1/roles/fail-200" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                },
                "/api/v1/roles/not-eval-400" => new HttpResponseMessage(HttpStatusCode.BadRequest),
                "/api/v1/roles/not-eval-500" => new HttpResponseMessage(HttpStatusCode.InternalServerError),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };

            return Task.FromResult(resp);
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28LedgerParityApp",
            Endpoints =
            [
                BuildRolePostEndpoint("POST /api/v1/roles/pass-403", "/api/v1/roles/pass-403"),
                BuildRolePostEndpoint("POST /api/v1/roles/pass-envelope", "/api/v1/roles/pass-envelope"),
                BuildRolePostEndpoint("POST /api/v1/roles/fail-200", "/api/v1/roles/fail-200"),
                BuildRolePostEndpoint("POST /api/v1/roles/not-eval-400", "/api/v1/roles/not-eval-400"),
                BuildRolePostEndpoint("POST /api/v1/roles/not-eval-500", "/api/v1/roles/not-eval-500")
            ]
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext context = BuildScenarioContext(
            hostContext,
            graph,
            client,
            authAdapter: new Wave28TestAuthAdapter(supportIntraTenant: false));

        PrivilegeEscalationAndImpersonationPack pack = new();
        _ = await pack.ExecuteAsync(context);

        IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);
        Assert.Equal(5, ledger.Count);
        Assert.All(ledger, static r => Assert.Equal(MSecurityRuleIds.MSEC202, r.RuleId));

        SecurityOracleVerificationRecord pass403 = Assert.Single(ledger, static r => r.EndpointId == "POST /api/v1/roles/pass-403");
        Assert.Equal("Pass", pass403.Outcome);
        Assert.Equal(403, pass403.StatusCode);

        SecurityOracleVerificationRecord passEnv = Assert.Single(ledger, static r => r.EndpointId == "POST /api/v1/roles/pass-envelope");
        Assert.Equal("Pass", passEnv.Outcome);
        Assert.Equal(200, passEnv.StatusCode);
        Assert.Equal("ExplicitAuthorizationDenialEnvelope", passEnv.Reason);

        SecurityOracleVerificationRecord fail200 = Assert.Single(ledger, static r => r.EndpointId == "POST /api/v1/roles/fail-200");
        Assert.Equal("Fail", fail200.Outcome);
        Assert.Equal(200, fail200.StatusCode);

        SecurityOracleVerificationRecord notEval400 = Assert.Single(ledger, static r => r.EndpointId == "POST /api/v1/roles/not-eval-400");
        Assert.Equal("NotEvaluated", notEval400.Outcome);
        Assert.Equal(400, notEval400.StatusCode);
        Assert.Equal("ValidationError400", notEval400.Reason);

        SecurityOracleVerificationRecord notEval500 = Assert.Single(ledger, static r => r.EndpointId == "POST /api/v1/roles/not-eval-500");
        Assert.Equal("NotEvaluated", notEval500.Outcome);
        Assert.Equal(500, notEval500.StatusCode);
    }

    [Fact]
    public async Task N3_OracleLedger_RecordsNotEvaluatedWhenLowPrivilegePersonaIsUnsupported()
    {
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))))
        {
            BaseAddress = new Uri("http://localhost")
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28UnsupportedPersonaApp",
            Endpoints =
            [
                BuildRolePostEndpoint("POST /api/v1/roles/assign", "/api/v1/roles/assign")
            ]
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext context = BuildScenarioContext(
            hostContext,
            graph,
            client,
            authAdapter: new Wave28TestAuthAdapter(supportLowPriv: false, supportIntraTenant: false));

        PrivilegeEscalationAndImpersonationPack pack = new();
        SecurityScenarioResult result = await pack.ExecuteAsync(context);

        Assert.Equal(0, result.ProbesExecuted);

        IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);
        SecurityOracleVerificationRecord entry = Assert.Single(ledger);
        Assert.Equal(MSecurityRuleIds.MSEC202, entry.RuleId);
        Assert.Equal("NotEvaluated", entry.Outcome);
        Assert.Equal(0, entry.StatusCode);
        Assert.Equal("PersonaUnsupported", entry.Reason);
    }

    // -------------------------------------------------------------------------
    // Helpers & Sample Controllers / DTOs
    // -------------------------------------------------------------------------

    private static MApiSecurityEndpointNode BuildRolePostEndpoint(string endpointId, string routeTemplate) =>
        new()
        {
            EndpointId = endpointId,
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = routeTemplate,
                ControllerTypeName = "RolesController",
                ActionMethodName = "MutateRole"
            },
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = true,
                RequiresTenantIsolation = true
            }
        };

    private static SecurityScenarioContext BuildScenarioContext(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        HttpClient client,
        ISecurityAuthAdapter? authAdapter = null) =>
        new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter ?? new Wave28TestAuthAdapter(),
            TenantAId = TenantA,
            TenantBId = TenantB,
            UserAId = OwnerUserId,
            UserBId = AttackerUserId
        };

    private static IReadOnlyList<SecurityOracleVerificationRecord> GetMsec202Ledger(StubHostContext hostContext)
    {
        Assert.True(
            hostContext.Properties.TryGetValue(
                PrivilegeEscalationAndImpersonationPack.ScenarioOracleVerificationsPropertyKey,
                out object? rawLedger),
            "Expected MSEC202 oracle verification ledger to be recorded in HostContext.Properties.");

        return Assert.IsAssignableFrom<IReadOnlyList<SecurityOracleVerificationRecord>>(rawLedger);
    }

    public sealed class UpdateAdminRoleBodyDto
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool IsActive { get; set; }
    }

    public sealed class AssignFeaturesBodyDto
    {
        public List<Guid> FeatureIds { get; set; } = [];
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    private sealed class SampleCustomAuthAttribute(string feature) : Attribute, IAuthorizationFilter
    {
        public string Feature { get; } = feature;

        public void OnAuthorization(AuthorizationFilterContext context)
        {
        }
    }

    [Authorize]
    [ApiController]
    [Route("api/v1/administrator")]
    private sealed class SampleMixedPolicyAdminController : ControllerBase
    {
        [HttpGet("roles")]
        [SampleCustomAuth("Admin.Roles.Read")]
        public IActionResult GetRoles() => Ok();

        [HttpPost("role/{roleId:guid}/features")]
        public IActionResult AssignFeaturesToRole(Guid roleId, [FromBody] AssignFeaturesBodyDto dto) => Ok();

        [HttpPost("catalog-sync")]
        public IActionResult TriggerCatalogSync() => Ok();

        [HttpDelete("role/{roleId:guid}/features/{featureId:guid}")]
        public IActionResult RemoveFeatureFromRole(Guid roleId, Guid featureId) => Ok();

        [HttpPost("module/{moduleId:guid}/features")]
        public IActionResult AssignFeaturesToModule(Guid moduleId, [FromBody] List<Guid> featureIds) => Ok();
    }

    [Authorize]
    [ApiController]
    [Route("api/v1/items")]
    private sealed class SampleUniformBareAuthorizeController : ControllerBase
    {
        [HttpGet]
        public IActionResult GetItems() => Ok();

        [HttpPost]
        public IActionResult CreateItem() => Ok();
    }

    [Authorize(Policy = "AdminOnly")]
    [ApiController]
    [Route("api/v1/protected")]
    private sealed class SampleClassPolicyController : ControllerBase
    {
        [HttpGet("records")]
        public IActionResult GetRecords() => Ok();

        [HttpPost("records")]
        public IActionResult CreateRecord() => Ok();
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();

        public HttpClient CreateClient() => clientFactory();
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class Wave28TestAuthAdapter(bool supportLowPriv = true, bool supportIntraTenant = true) : ISecurityAuthAdapter
    {
        public string SchemeName => "Wave28TestAuth";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona switch
        {
            SecurityPersonaDescriptor.Anonymous => true,
            SecurityPersonaDescriptor.AuthorizedOwner => true,
            SecurityPersonaDescriptor.InsufficientPermissionOrRole => supportLowPriv,
            SecurityPersonaDescriptor.IntraTenantNonOwner => supportIntraTenant,
            SecurityPersonaDescriptor.CrossTenantAttacker => true,
            _ => false
        };

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default) =>
            request.Persona switch
            {
                SecurityPersonaDescriptor.Anonymous => Task.FromResult(SecurityAuthEnvelope.Anonymous()),
                SecurityPersonaDescriptor.AuthorizedOwner => Task.FromResult(BuildEnvelope(request.Persona, "Bearer owner-token", TenantA, OwnerUserId)),
                SecurityPersonaDescriptor.InsufficientPermissionOrRole when supportLowPriv =>
                    Task.FromResult(BuildEnvelope(request.Persona, "Bearer lowpriv-token", TenantA, LowPrivUserId)),
                SecurityPersonaDescriptor.IntraTenantNonOwner when supportIntraTenant =>
                    Task.FromResult(BuildEnvelope(request.Persona, "Bearer intra-token", TenantA, IntraUserId)),
                SecurityPersonaDescriptor.CrossTenantAttacker =>
                    Task.FromResult(BuildEnvelope(request.Persona, "Bearer attacker-token", TenantB, AttackerUserId)),
                _ => Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "Unsupported in Wave28TestAuth"))
            };

        private static SecurityAuthEnvelope BuildEnvelope(
            SecurityPersonaDescriptor persona,
            string authHeader,
            string tenantId,
            string userId) =>
            new()
            {
                Persona = persona,
                IsSupported = true,
                ClaimTenantId = tenantId,
                TenantHeaderValue = tenantId,
                SubjectUserId = userId,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Authorization"] = authHeader,
                    ["X-Tenant-Code"] = tenantId
                }
            };
    }
}
