using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave30dGenericOwnerReachTests
{
    public sealed class TopicCreateDto
    {
        public string TopicName { get; set; } = string.Empty;
        public int NumPartitions { get; set; } = 3;
        public short ReplicationFactor { get; set; } = 1;
        public Dictionary<string, string>? Configs { get; set; }
    }

    public sealed class TenantConfigItemDto
    {
        public string TenantId { get; set; } = string.Empty;
        public string Key { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }

    public sealed class UpsertTenantConfigsDto
    {
        public List<TenantConfigItemDto> Configs { get; set; } = [];
    }

    public sealed class RoleFeaturesDto
    {
        public string RoleId { get; set; } = string.Empty;
        public List<string> FeatureIds { get; set; } = [];
        public bool IsManagement { get; set; } = true;
    }

    public sealed class FormArticleDto
    {
        public string Title { get; set; } = string.Empty;
        public IFormFile? Thumbnail { get; set; }
    }

    [Fact]
    public void Synthesizer_StripsRelationalPrefix_IsolatesQualifiedFamilies_AndMergesDiscoveredIdsAfterExplicitSeeds()
    {
        EnterpriseSecurityAuditOptions options = new();
        options.SeededResourceIds["admin-module"] = ["11111111-1111-4111-8111-000000000001"];
        options.SeededResourceIds["eport-module"] = ["22222222-2222-4222-8222-000000000002"];

        Dictionary<string, IReadOnlyList<string>> discovered = new(StringComparer.OrdinalIgnoreCase)
        {
            ["eport-module"] =
            [
                "22222222-2222-4222-8222-000000000002",
                "33333333-3333-4333-8333-000000000003"
            ]
        };

        IReadOnlyList<string> candidates = EndpointPayloadSynthesizer.ResolveResourceFamilyCandidates(
            "TargetModuleId",
            "/api/v1/administrator/eport-feature/{featureId}/move-module");

        candidates.Should().ContainInOrder("eport-module", "module");

        bool resolved = EndpointPayloadSynthesizer.TryResolveTypedResourceIds(
            "TargetModuleId",
            "/api/v1/administrator/eport-feature/{featureId}/move-module",
            options,
            disposableTargetEntityIds: null,
            protectedPersonaIds: null,
            out IReadOnlyList<string> ids,
            discovered);

        resolved.Should().BeTrue();
        // Explicit eport-module ID stays first; DB-discovered eport-module ID is appended; admin-module is NEVER stolen.
        ids.Should().Equal(
            "22222222-2222-4222-8222-000000000002",
            "33333333-3333-4333-8333-000000000003");
    }

    [Fact]
    public async Task Synthesizer_HandlesDictionaryAsJsonObject_PreservesDtoDefaults_UsesEffectiveTenantId_AndBuildsPngMultipart()
    {
        EnterpriseSecurityAuditOptions options = new();
        SensitiveLeakLogSpy leakSpy = new();

        MApiSecurityEndpointNode topicEp = new()
        {
            EndpointId = "POST /api/v1/topics",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/topics",
                RequestBodyTypeName = typeof(TopicCreateDto).AssemblyQualifiedName
            }
        };

        JsonObject? topicPayload = EndpointPayloadSynthesizer.BuildJsonPayload(
            topicEp,
            options,
            leakSpy,
            effectiveTenantAId: "11111111-1111-4111-8111-111111111111");

        topicPayload.Should().NotBeNull();
        topicPayload!["numPartitions"]!.GetValue<long>().Should().Be(3);
        topicPayload["replicationFactor"]!.GetValue<long>().Should().Be(1);
        topicPayload["configs"].Should().BeOfType<JsonObject>();

        MApiSecurityEndpointNode configEp = new()
        {
            EndpointId = "POST /api/v1/tenant-configs/create-or-update",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/tenant-configs/create-or-update",
                RequestBodyTypeName = typeof(UpsertTenantConfigsDto).AssemblyQualifiedName
            }
        };

        const string liveTenantGuid = "11111111-1111-4111-8111-111111111111";
        JsonObject? configPayload = EndpointPayloadSynthesizer.BuildJsonPayload(
            configEp,
            options,
            leakSpy,
            effectiveTenantAId: liveTenantGuid);

        configPayload.Should().NotBeNull();
        JsonArray configsArr = configPayload!["configs"].Should().BeOfType<JsonArray>().Subject;
        configsArr.Count.Should().Be(1);
        configsArr[0]!["tenantId"]!.GetValue<string>().Should().Be(liveTenantGuid);

        MApiSecurityEndpointNode formEp = new()
        {
            EndpointId = "POST /api/v1/articles",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/articles",
                RequestBodyTypeName = typeof(FormArticleDto).AssemblyQualifiedName,
                Parameters =
                [
                    new MApiParameterDescriptor { Name = "form", Source = "Form", TypeName = typeof(FormArticleDto).FullName ?? "FormArticleDto" }
                ]
            }
        };

        EndpointPayloadSynthesizer.IsFormEndpoint(formEp).Should().BeTrue();
        using MultipartFormDataContent formContent = EndpointPayloadSynthesizer.BuildMultipartFormContent(
            formEp,
            JsonNode.Parse("""{"title":"Wave30d Probe"}""") as JsonObject);
        string multipartBody = await formContent.ReadAsStringAsync();
        multipartBody.Should().Contain("name=title");
        multipartBody.Should().Contain("Wave30d Probe");
        multipartBody.Should().Contain("name=thumbnail");
        multipartBody.Should().Contain("image/png");
    }

    [Fact]
    public async Task StatefulCrudAttackRunner_SelfHealsNestedDuplicateConfig_BooleanScopeToggle_RouteIdRotation_AndDataArrayQueryValidation()
    {
        const string liveTenantGuid = "11111111-1111-4111-8111-111111111111";
        const string publishedVersionId = "aaaa0000-0000-4000-8000-000000000001";
        const string draftVersionId = "aaaa0000-0000-4000-8000-000000000002";
        const string roleId = "bbbb0000-0000-4000-8000-000000000001";
        const string featureId = "cccc0000-0000-4000-8000-000000000001";

        ServiceCollection services = new();
        await using ServiceProvider sp = services.BuildServiceProvider();

        // Custom adapter that provides a GUID TenantId via TenantHeaderValue while options.TenantAId remains default "tenant-a".
        DelegateAuthAdapter authAdapter = new("Wave30dCustomJwt", (req, _) =>
        {
            if (req.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            string tenant = req.Persona == SecurityPersonaDescriptor.CrossTenantAttacker
                ? "22222222-2222-4222-8222-222222222222"
                : liveTenantGuid;

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = req.Persona,
                BearerToken = $"token-{req.Persona}",
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = tenant,
                SubjectUserId = req.Persona.ToString()
            });
        });

        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = authAdapter,
            EnableBusinessLogicScenarioPacks = false,
            EnableExtendedIastSinkProbes = false,
            ExportComplianceEvidencePack = false
        };
        options.SeededResourceIds["article-version"] = [publishedVersionId, draftVersionId];
        options.SeededResourceIds["role"] = [roleId];
        options.SeededResourceIds["feature"] = [featureId];

        MApiSecurityEndpointNode upsertConfigEp = new()
        {
            EndpointId = "POST /api/v1/tenant-configs/create-or-update",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/tenant-configs/create-or-update",
                RequestBodyTypeName = typeof(UpsertTenantConfigsDto).AssemblyQualifiedName
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
        };

        MApiSecurityEndpointNode roleFeaturesEp = new()
        {
            EndpointId = "POST /api/v1/administrator/role/{roleId}/features",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/administrator/role/{roleId}/features",
                RequestBodyTypeName = typeof(RoleFeaturesDto).AssemblyQualifiedName,
                Parameters = [new MApiParameterDescriptor { Name = "roleId", Source = "Route", TypeName = "System.String" }]
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
        };

        MApiSecurityEndpointNode publishEp = new()
        {
            EndpointId = "PUT /api/v1/articles/versions/{versionId}/publish",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "PUT",
                RouteTemplate = "/api/v1/articles/versions/{versionId}/publish",
                Parameters = [new MApiParameterDescriptor { Name = "versionId", Source = "Route", TypeName = "System.String" }]
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
        };

        MApiSecurityEndpointNode queryListEp = new()
        {
            EndpointId = "GET /api/v1/items/search",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "GET",
                RouteTemplate = "/api/v1/items/search",
                Parameters =
                [
                    new MApiParameterDescriptor { Name = "keyword", Source = "Query", TypeName = "System.String", IsOptional = true }
                ]
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
        };

        bool sawDuplicateConfigAttempt = false;
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (req.Headers.Authorization is null)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string path = req.RequestUri!.AbsolutePath;
            string query = req.RequestUri.Query;

            if (req.Method == HttpMethod.Post && path == "/api/v1/tenant-configs/create-or-update")
            {
                string raw = await req.Content!.ReadAsStringAsync(ct);
                JsonObject? body = JsonNode.Parse(raw) as JsonObject;
                JsonObject? item = (body?["configs"] as JsonArray)?[0] as JsonObject;
                string? tid = item?["tenantId"]?.GetValue<string>();
                string? key = item?["key"]?.GetValue<string>();

                if (!string.Equals(tid, liveTenantGuid, StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"code":"VALIDATION_ERROR","isSuccess":false,"data":[{"field":"tenantId","message":"must be a valid GUID"}]}""", Encoding.UTF8, "application/json")
                    };
                }

                if (!sawDuplicateConfigAttempt || string.IsNullOrWhiteSpace(key) || !key.StartsWith("probe_key_", StringComparison.OrdinalIgnoreCase))
                {
                    sawDuplicateConfigAttempt = true;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"isSuccess":false,"code":"DUPLICATE_CONFIG","message":"DUPLICATE_CONFIG"}""", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":{"id":"dddd0000-0000-4000-8000-000000000001"}}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Post && path.EndsWith("/features", StringComparison.OrdinalIgnoreCase))
            {
                string raw = await req.Content!.ReadAsStringAsync(ct);
                JsonObject? body = JsonNode.Parse(raw) as JsonObject;
                bool isMgmt = body?["isManagement"]?.GetValue<bool>() ?? true;
                if (isMgmt)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"isSuccess":false,"message":"Management role with ID not found."}""", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Put && path.EndsWith("/publish", StringComparison.OrdinalIgnoreCase))
            {
                if (path.Contains(publishedVersionId, StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"isSuccess":false,"message":"This version of the article has already been published"}""", Encoding.UTF8, "application/json")
                    };
                }

                if (path.Contains(draftVersionId, StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (req.Method == HttpMethod.Get && path == "/api/v1/items/search")
            {
                if (!query.Contains("keyword=", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"code":"VALIDATION_ERROR","isSuccess":false,"data":[{"field":"keyword","message":"keyword is required"}]}""", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":[{"id":"eeee0000-0000-4000-8000-000000000001"}]}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave30dSelfHealApp",
            Endpoints = [upsertConfigEp, roleFeaturesEp, publishEp, queryListEp]
        };

        Microsoft.Extensions.Options.IOptions<EnterpriseSecurityAuditOptions> wrapped =
            Microsoft.Extensions.Options.Options.Create(options);
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(wrapped);

        StatefulCrudAttackRunner runner = new(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            wrapped);

        await runner.RunAsync(hostCtx, graph, CancellationToken.None);

        SecurityOwnerBaselineTelemetry? telemetry = hostCtx.Properties.TryGetValue(
            SecurityOwnerBaselineTelemetry.PropertyKey,
            out object? rawTelemetry)
            ? rawTelemetry as SecurityOwnerBaselineTelemetry
            : null;

        telemetry.Should().NotBeNull();
        telemetry!.AuthenticatedOwnerEndpointsTotal.Should().Be(4);
        telemetry.AuthenticatedOwnerEndpointsReachedWithoutOverrides.Should().Be(
            4,
            because: JsonSerializer.Serialize(telemetry.OwnerBaselineNon2xxReasons));
        telemetry.AuthenticatedOwnerEndpointsUsingOverrides.Should().Be(0);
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
}
