using System.Net;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Muonroi.Core.Abstractions.Diagnostics;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class EndpointPayloadSynthesizerTests
{
    private static EnterpriseSecurityAuditOptions DefaultOptions => new();

    [Fact]
    public void RegisteredDbContextRegistry_RegistersOnlyConcreteDbContexts()
    {
        RegisteredDbContextRegistry registry = new();

        registry.Register(typeof(string));
        registry.Register(typeof(AbstractSampleDbContext));
        registry.Register(typeof(ConcreteSampleDbContext));
        registry.Register(typeof(ConcreteSampleDbContext));

        Assert.Single(registry.DbContextTypes);
        Assert.Contains(typeof(ConcreteSampleDbContext), registry.DbContextTypes);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void IsPublicEndpoint_EvaluatesBothAttributes(bool allowAnon, bool publicAttr, bool expected)
    {
        MApiSecurityEndpointNode ep = new()
        {
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAllowAnonymous = allowAnon,
                HasPublicEndpointAttribute = publicAttr
            }
        };

        Assert.Equal(expected, EndpointPayloadSynthesizer.IsPublicEndpoint(ep));
    }

    [Fact]
    public void HasRoleOrPermissionRequirements_EvaluatesEndpointAndMediator()
    {
        MApiSecurityEndpointNode none = new();
        Assert.False(EndpointPayloadSynthesizer.HasRoleOrPermissionRequirements(none));

        MApiSecurityEndpointNode epRole = new()
        {
            EndpointAuth = new MEndpointAuthMetadata { Roles = ["Admin"] }
        };
        Assert.True(EndpointPayloadSynthesizer.HasRoleOrPermissionRequirements(epRole));

        MApiSecurityEndpointNode epPerm = new()
        {
            EndpointAuth = new MEndpointAuthMetadata
            {
                Permissions = [new MPermissionRequirementDescriptor { PermissionName = "Read", BitmaskValue = 1 }]
            }
        };
        Assert.True(EndpointPayloadSynthesizer.HasRoleOrPermissionRequirements(epPerm));

        MApiSecurityEndpointNode medRole = new()
        {
            Mediator = new MMediatorAuthMetadata { Roles = ["Operator"] }
        };
        Assert.True(EndpointPayloadSynthesizer.HasRoleOrPermissionRequirements(medRole));

        MApiSecurityEndpointNode medPerm = new()
        {
            Mediator = new MMediatorAuthMetadata { Permissions = ["Orders.Approve"] }
        };
        Assert.True(EndpointPayloadSynthesizer.HasRoleOrPermissionRequirements(medPerm));

        MApiSecurityEndpointNode medEmpty = new()
        {
            Mediator = new MMediatorAuthMetadata()
        };
        Assert.False(EndpointPayloadSynthesizer.HasRoleOrPermissionRequirements(medEmpty));
    }

    [Theory]
    [InlineData("/api/orders", false)]
    [InlineData("/api/v{version}/tenants/{tenantId}/items", false)]
    [InlineData("/api/{tenant}/items", false)]
    [InlineData("/api/{tenantId}/orders/{orderId}", true)]
    [InlineData("/api/orders/{id:guid}", true)]
    [InlineData("/api/orders/{unclosed", false)]
    public void HasEntityRouteParameter_DetectsNonMetaRouteParameters(string route, bool expected)
    {
        MApiSecurityEndpointNode ep = new()
        {
            Transport = new MApiTransportMetadata { RouteTemplate = route }
        };

        Assert.Equal(expected, EndpointPayloadSynthesizer.HasEntityRouteParameter(ep));
    }

    [Theory]
    [InlineData("", "/")]
    [InlineData("   ", "/")]
    [InlineData("/api/v{version}/orders", "/api/v{version}/orders")]
    [InlineData("/api/{version}/{tenantId}/{tenant}/orders/{id}", "/api/{version}/{tenantId}/{tenant}/orders")]
    [InlineData("api/orders/{id}/lines", "/api/orders")]
    public void NormalizeResourceBasePath_KeepsMetaTokensAndStopsAtEntityParam(string route, string expected)
    {
        Assert.Equal(expected, EndpointPayloadSynthesizer.NormalizeResourceBasePath(route));
    }

    [Fact]
    public void BuildRequestUri_HandlesTemplatesOverridesConstraintsAndQueryParameters()
    {
        EnterpriseSecurityAuditOptions options = DefaultOptions;

        // Blank route template defaults to "/"
        MApiSecurityEndpointNode blankRoute = new()
        {
            Transport = new MApiTransportMetadata { RouteTemplate = "   " }
        };
        Assert.Equal("/", EndpointPayloadSynthesizer.BuildRequestUri(blankRoute, options));

        // Relative route without leading slash + unclosed brace
        MApiSecurityEndpointNode unclosedRoute = new()
        {
            Transport = new MApiTransportMetadata { RouteTemplate = "api/{tenant}/items/{unclosed" }
        };
        Assert.Equal(
            "/api/tenant-a/items/{unclosed",
            EndpointPayloadSynthesizer.BuildRequestUri(unclosedRoute, options));

        // Route with tenant override, constraints, default values, catch-all, optional, and query params
        MApiSecurityEndpointNode complex = new()
        {
            Transport = new MApiTransportMetadata
            {
                RouteTemplate = "api/{tenantId}/orders/{orderId:guid=abc}/{pageNum:int}/{*slug:alpha=def?}/{refCode}",
                Parameters =
                [
                    new MApiParameterDescriptor { Name = "refCode", Source = "Route", TypeName = "System.Int64" },
                    new MApiParameterDescriptor { Name = "page", Source = "Query", TypeName = "System.String", IsOptional = false },
                    new MApiParameterDescriptor { Name = "q", Source = "Query", TypeName = "System.String", IsOptional = false },
                    new MApiParameterDescriptor { Name = "opt", Source = "Query", TypeName = "System.String", IsOptional = true },
                    new MApiParameterDescriptor { Name = "headerOnly", Source = "Header", TypeName = "System.String", IsOptional = false }
                ]
            },
            EndpointAuth = new MEndpointAuthMetadata { OwnerRouteParameterName = "orderId" }
        };

        string uriWithTarget = EndpointPayloadSynthesizer.BuildRequestUri(
            complex,
            options,
            targetEntityId: "entity-42",
            tenantRouteOverride: "tenant-x",
            parameterOverrides: new Dictionary<string, string>
            {
                ["pageNum"] = "99",
                ["q"] = "hello world",
                ["extraQuery"] = "val1"
            });

        Assert.Equal(
            "/api/tenant-x/orders/entity-42/99/seed-1/1?page=1&q=hello%20world&extraQuery=val1",
            uriWithTarget);

        // Route with non-matching entity param name falls through to scalar synthesis (guid/int/long/default)
        MApiSecurityEndpointNode fallbackRoute = new()
        {
            Transport = new MApiTransportMetadata
            {
                RouteTemplate = "/api/items/{guidParam:guid}/{longParam:long}/{slug}",
                Parameters =
                [
                    new MApiParameterDescriptor { Name = "slug", Source = "Route", TypeName = "System.String" }
                ]
            }
        };

        string fallbackUri = EndpointPayloadSynthesizer.BuildRequestUri(
            fallbackRoute,
            options,
            targetEntityId: "target-1");

        Assert.Equal(
            "/api/items/44444444-4444-4444-4444-444444444444/1/seed-1",
            fallbackUri);

        // Match by "id" and "*Id" when OwnerRouteParameterName differs
        MApiSecurityEndpointNode idRoute = new()
        {
            Transport = new MApiTransportMetadata { RouteTemplate = "/api/orders/{id}/{customerId}" },
            EndpointAuth = new MEndpointAuthMetadata { OwnerRouteParameterName = "other" }
        };
        Assert.Equal(
            "/api/orders/ent-9/ent-9",
            EndpointPayloadSynthesizer.BuildRequestUri(idRoute, options, targetEntityId: "ent-9"));
    }

    [Fact]
    public void BuildJsonPayload_GetReturnsNull_AndEmptyPostReturnsEmptyObject()
    {
        SensitiveLeakLogSpy leakSpy = new();
        MApiSecurityEndpointNode getEp = new()
        {
            Transport = new MApiTransportMetadata { HttpMethod = "GET" }
        };
        Assert.Null(EndpointPayloadSynthesizer.BuildJsonPayload(getEp, DefaultOptions, leakSpy));

        MApiSecurityEndpointNode emptyPost = new()
        {
            Transport = new MApiTransportMetadata { HttpMethod = "POST" }
        };
        JsonObject? emptyObj = EndpointPayloadSynthesizer.BuildJsonPayload(emptyPost, DefaultOptions, leakSpy);
        Assert.NotNull(emptyObj);
        Assert.Empty(emptyObj);
    }

    [Fact]
    public void BuildJsonPayload_FromClrType_CoversAllScalarComplexSensitiveAndConstraintBranches()
    {
        SensitiveLeakLogSpy leakSpy = new();
        EnterpriseSecurityAuditOptions options = new()
        {
            UserAId = "11111111-1111-1111-1111-111111111111",
            TenantAId = "tenant-a"
        };

        MApiSecurityEndpointNode postEp = new()
        {
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RequestBodyTypeName = typeof(RichPayloadDto).AssemblyQualifiedName,
                ResponseTypeName = typeof(ClassLevelSensitiveDto).AssemblyQualifiedName,
                Parameters =
                [
                    new MApiParameterDescriptor { Name = "SecretParam", Source = "Query", IsSensitive = true }
                ]
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                MappedEntityTypeName = typeof(ClassLevelSensitiveDto).FullName,
                SensitivePropertyNames = ["ExplicitSecret", "  "],
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "ShortCode", TypeName = "System.String", MinLength = 35 },
                    new MFieldConstraintDescriptor { FieldPath = "TruncatedCode", TypeName = "System.String", MaxLength = 5 },
                    new MFieldConstraintDescriptor { FieldPath = "CountGt", TypeName = "System.Int32", GreaterThan = 20m },
                    new MFieldConstraintDescriptor { FieldPath = "CountGte", TypeName = "System.Int64", GreaterThanOrEqual = 25m },
                    new MFieldConstraintDescriptor { FieldPath = "CountLt", TypeName = "System.Int16", LessThan = 5m },
                    new MFieldConstraintDescriptor { FieldPath = "AmountLte", TypeName = "System.Decimal", LessThanOrEqual = 3m },
                    new MFieldConstraintDescriptor { FieldPath = "EmailConstraint", TypeName = "System.String", IsEmail = true },
                    new MFieldConstraintDescriptor { FieldPath = "Nested.SensitiveField", TypeName = "System.String", IsSensitive = true }
                ]
            }
        };

        JsonObject? payload = EndpointPayloadSynthesizer.BuildJsonPayload(
            postEp,
            options,
            leakSpy,
            propertyOverrides: new Dictionary<string, JsonNode?>
            {
                ["SHORTCODE"] = "override-existing",
                ["NewDynamicField"] = "added-val",
                ["NullableOverride"] = null
            });

        Assert.NotNull(payload);
        // Skipped on POST: Id, EntityId, IsDeleted, DeletionTime, DeletedDateTs, DeletedUserId, DomainEvents, WriteOnly, Indexer
        Assert.False(payload.ContainsKey("id"));
        Assert.False(payload.ContainsKey("entityId"));
        Assert.False(payload.ContainsKey("isDeleted"));
        Assert.False(payload.ContainsKey("deletionTime"));
        Assert.False(payload.ContainsKey("deletedDateTs"));
        Assert.False(payload.ContainsKey("deletedUserId"));
        Assert.False(payload.ContainsKey("domainEvents"));
        Assert.False(payload.ContainsKey("writeOnly"));
        Assert.False(payload.ContainsKey("rawObject")); // typeof(object) returns null

        // Populated values
        Assert.Equal("override-existing", payload["shortCode"]?.GetValue<string>());
        Assert.Equal("added-val", payload["newDynamicField"]?.GetValue<string>());
        Assert.True(payload.ContainsKey("nullableOverride"));
        Assert.Null(payload["nullableOverride"]);
        Assert.Equal("tenant-a", payload["tenantId"]?.GetValue<string>());
        Assert.Equal("security.audit@muonroi.test", payload["contactEmail"]?.GetValue<string>());
        Assert.Equal("security.audit@muonroi.test", payload["emailConstraint"]?.GetValue<string>());
        Assert.Equal("https://example.invalid/webhook", payload["callbackUrl"]?.GetValue<string>());
        Assert.Equal("https://example.invalid/callback", payload["endpointUri"]?.GetValue<string>());
        Assert.Equal(5, payload["truncatedCode"]!.GetValue<string>().Length);
        Assert.Equal(21L, payload["countGt"]!.GetValue<long>());
        Assert.Equal(25L, payload["countGte"]!.GetValue<long>());
        Assert.Equal(4L, payload["countLt"]!.GetValue<long>());
        Assert.Equal(3m, payload["amountLte"]!.GetValue<decimal>());
        Assert.Equal(10L, payload["unconstrainedByte"]!.GetValue<long>());
        Assert.Equal(10m, payload["doubleVal"]!.GetValue<decimal>());
        Assert.Equal(10m, payload["floatVal"]!.GetValue<decimal>());
        Assert.False(payload["flag"]!.GetValue<bool>());
        Assert.Equal("11111111-1111-1111-1111-111111111111", payload["creatorUserId"]!.GetValue<string>());
        Assert.Equal("22222222-2222-2222-2222-222222222222", payload["correlationGuid"]!.GetValue<string>());
        Assert.Equal(1, payload["status"]!.GetValue<int>());
        Assert.Equal(0, payload["emptyEnum"]!.GetValue<int>());
        Assert.IsType<JsonArray>(payload["tags"]);
        Assert.NotNull(payload["createdAt"]);
        Assert.NotNull(payload["updatedAt"]);
        Assert.Contains("__MUONROI_SENSITIVE_", payload["secretString"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("__MUONROI_SENSITIVE_", payload["secretObject"]!.GetValue<string>(), StringComparison.Ordinal);

        // Nested depth > 2 stops recursion cleanly (level 0 -> level 1 -> level 2 -> level 3 empty object)
        JsonObject level1 = Assert.IsType<JsonObject>(payload["nested"]);
        JsonObject level2 = Assert.IsType<JsonObject>(level1["child"]);
        JsonObject level3 = Assert.IsType<JsonObject>(level2["child"]);
        Assert.Empty(level3);

        // On PUT, Id and EntityId ARE included; non-guid UserAId falls back to default Guid
        MApiSecurityEndpointNode putEp = new()
        {
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "PUT",
                RequestBodyTypeName = typeof(RichPayloadDto).FullName
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "ShortCode", TypeName = "System.String", MinLength = 35 }
                ]
            }
        };
        EnterpriseSecurityAuditOptions nonGuidUserOpts = new() { UserAId = "user-a" };
        JsonObject? putPayload = EndpointPayloadSynthesizer.BuildJsonPayload(putEp, nonGuidUserOpts, leakSpy);
        Assert.NotNull(putPayload);
        Assert.True(putPayload.ContainsKey("id"));
        Assert.True(putPayload.ContainsKey("entityId"));
        Assert.Equal("22222222-2222-2222-2222-222222222222", putPayload["creatorUserId"]!.GetValue<string>());
        Assert.True(putPayload["shortCode"]!.GetValue<string>().Length >= 35);
    }

    [Fact]
    public void BuildJsonPayload_FromMetadataOnly_CoversAllConstraintTypes()
    {
        SensitiveLeakLogSpy leakSpy = new();
        MApiSecurityEndpointNode ep = new()
        {
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "PATCH",
                RequestBodyTypeName = "NonExistent.Namespace.MissingDto"
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "   ", TypeName = "System.String" },
                    new MFieldConstraintDescriptor { FieldPath = "User.SecretToken", TypeName = "System.String", IsSensitive = true },
                    new MFieldConstraintDescriptor { FieldPath = "Count", TypeName = "System.Int32", GreaterThan = 50m },
                    new MFieldConstraintDescriptor { FieldPath = "Price", TypeName = "System.Decimal" },
                    new MFieldConstraintDescriptor { FieldPath = "Ratio", TypeName = "System.Double" },
                    new MFieldConstraintDescriptor { FieldPath = "IsActive", TypeName = "System.Boolean" },
                    new MFieldConstraintDescriptor { FieldPath = "TenantId", TypeName = "System.String" },
                    new MFieldConstraintDescriptor { FieldPath = "Description", TypeName = "System.String" }
                ]
            }
        };

        JsonObject? payload = EndpointPayloadSynthesizer.BuildJsonPayload(ep, DefaultOptions, leakSpy);
        Assert.NotNull(payload);
        Assert.Contains("__MUONROI_SENSITIVE_", payload["secretToken"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(51m, payload["count"]!.GetValue<decimal>());
        Assert.Equal(10m, payload["price"]!.GetValue<decimal>());
        Assert.Equal(10m, payload["ratio"]!.GetValue<decimal>());
        Assert.False(payload["isActive"]!.GetValue<bool>());
        Assert.Equal("tenant-a", payload["tenantId"]!.GetValue<string>());
        Assert.StartsWith("muonroi-description", payload["description"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void DiscoverStringPropertiesAndParameters_CoversBodyConstraintsRouteAndQuery()
    {
        MApiSecurityEndpointNode ep = new()
        {
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/items/{id:guid}/{slug:alpha}/{rawCode}",
                RequestBodyTypeName = typeof(RichPayloadDto).FullName,
                Parameters =
                [
                    new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = "System.String" },
                    new MApiParameterDescriptor { Name = "slug", Source = "Route", TypeName = "System.String" },
                    new MApiParameterDescriptor { Name = "rawCode", Source = "Route", TypeName = "" },
                    new MApiParameterDescriptor { Name = "callbackUri", Source = "Query", TypeName = "System.Uri" },
                    new MApiParameterDescriptor { Name = "limit", Source = "Query", TypeName = "System.Int32" },
                    new MApiParameterDescriptor { Name = "payload", Source = "Body", TypeName = "System.String" }
                ]
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "Extra.MetaUri", TypeName = "System.Uri" },
                    new MFieldConstraintDescriptor { FieldPath = "Extra.MetaStr", TypeName = "System.String" },
                    new MFieldConstraintDescriptor { FieldPath = "Extra. ", TypeName = "System.String" },
                    new MFieldConstraintDescriptor { FieldPath = "Extra.Num", TypeName = "System.Int32" }
                ]
            }
        };

        IReadOnlyList<string> bodyProps = EndpointPayloadSynthesizer.DiscoverStringBodyProperties(ep);
        Assert.Contains("shortCode", bodyProps);
        Assert.Contains("endpointUri", bodyProps);
        Assert.Contains("metaUri", bodyProps);
        Assert.Contains("metaStr", bodyProps);
        Assert.DoesNotContain("num", bodyProps);

        IReadOnlyList<string> queryOrRoute = EndpointPayloadSynthesizer.DiscoverStringQueryOrRouteParameters(ep);
        Assert.DoesNotContain("id", queryOrRoute); // constrained :guid
        Assert.Contains("slug", queryOrRoute);     // constrained :alpha
        Assert.Contains("rawCode", queryOrRoute);  // empty typeName, unconstrained
        Assert.Contains("callbackUri", queryOrRoute);
        Assert.DoesNotContain("limit", queryOrRoute);
        Assert.DoesNotContain("payload", queryOrRoute);
    }

    [Fact]
    public void TryHarvestEntityId_CoversJsonScalarsObjectsEnvelopesAndLocationHeader()
    {
        using HttpResponseMessage emptyResp = new(HttpStatusCode.Created);

        Assert.Equal("abc-123", EndpointPayloadSynthesizer.TryHarvestEntityId(emptyResp, "\"abc-123\""));
        Assert.Equal("456", EndpointPayloadSynthesizer.TryHarvestEntityId(emptyResp, "456"));
        Assert.Null(EndpointPayloadSynthesizer.TryHarvestEntityId(emptyResp, "[1,2,3]"));
        Assert.Equal("789", EndpointPayloadSynthesizer.TryHarvestEntityId(emptyResp, "{\"id\": 789}"));
        Assert.Equal("ent-1", EndpointPayloadSynthesizer.TryHarvestEntityId(emptyResp, "{\"id\": true, \"entityId\": \"ent-1\"}"));
        Assert.Equal("nested-2", EndpointPayloadSynthesizer.TryHarvestEntityId(emptyResp, "{\"data\": {\"result\": {\"value\": {\"item\": {\"id\": \"nested-2\"}}}}}"));
        Assert.Null(EndpointPayloadSynthesizer.TryHarvestEntityId(emptyResp, "{\"data\": {}}"));

        // Plain-text body (JsonException) + Location header with query & URL encoding
        using HttpResponseMessage locResp = new(HttpStatusCode.Created);
        locResp.Headers.Location = new Uri("https://api.example.test/v1/orders/ord%2042?version=1", UriKind.Absolute);
        Assert.Equal("ord 42", EndpointPayloadSynthesizer.TryHarvestEntityId(locResp, "not-json-plain-text"));

        // Location header with trailing slash and no tail after trimming
        using HttpResponseMessage locTrailing = new(HttpStatusCode.Created);
        locTrailing.Headers.Location = new Uri("https://api.example.test/v1/orders/99/", UriKind.Absolute);
        Assert.Equal("99", EndpointPayloadSynthesizer.TryHarvestEntityId(locTrailing, null));

        // Relative location without slash
        using HttpResponseMessage locNoSlash = new(HttpStatusCode.Created);
        locNoSlash.Headers.Location = new Uri("noslash", UriKind.Relative);
        Assert.Null(EndpointPayloadSynthesizer.TryHarvestEntityId(locNoSlash, null));

        // Location with empty segment before query
        using HttpResponseMessage locEmptyTail = new(HttpStatusCode.Created);
        locEmptyTail.Headers.Location = new Uri("/orders/?x=1", UriKind.Relative);
        Assert.Null(EndpointPayloadSynthesizer.TryHarvestEntityId(locEmptyTail, null));
    }

    [Theory]
    [InlineData("GET", HttpStatusCode.Forbidden, "{\"id\":1}", false)]
    [InlineData("GET", HttpStatusCode.OK, "", false)]
    [InlineData("GET", HttpStatusCode.OK, "   ", false)]
    [InlineData("GET", HttpStatusCode.OK, "null", false)]
    [InlineData("GET", HttpStatusCode.OK, "[]", false)]
    [InlineData("GET", HttpStatusCode.OK, "{}", false)]
    [InlineData("GET", HttpStatusCode.OK, "false", false)]
    [InlineData("GET", HttpStatusCode.OK, "  [ ] ", false)]
    [InlineData("GET", HttpStatusCode.OK, "{\"data\": null}", false)]
    [InlineData("GET", HttpStatusCode.OK, "{\"result\": []}", false)]
    [InlineData("GET", HttpStatusCode.OK, "{\"item\": null}", false)]
    [InlineData("GET", HttpStatusCode.OK, "{\"items\": []}", false)]
    [InlineData("GET", HttpStatusCode.OK, "{\"data\": {\"id\": 1}}", true)]
    [InlineData("GET", HttpStatusCode.OK, "plain-text-body", true)]
    [InlineData("DELETE", HttpStatusCode.NoContent, "", true)]
    [InlineData("PUT", HttpStatusCode.OK, "{\"result\": null}", false)]
    [InlineData("PUT", HttpStatusCode.OK, "{\"updated\": true}", true)]
    public void IsMeaningfulBolaResponse_EvaluatesStatusMethodAndEnvelope(
        string method,
        HttpStatusCode status,
        string body,
        bool expected)
    {
        Assert.Equal(expected, EndpointPayloadSynthesizer.IsMeaningfulBolaResponse(method, status, body));
    }

    [Fact]
    public void ResolveClrType_ResolvesNullDirectAssemblyAndUnknown()
    {
        Assert.Null(EndpointPayloadSynthesizer.ResolveClrType(null));
        Assert.Null(EndpointPayloadSynthesizer.ResolveClrType("   "));
        Assert.Equal(typeof(string), EndpointPayloadSynthesizer.ResolveClrType(typeof(string).AssemblyQualifiedName));
        Assert.Equal(typeof(RichPayloadDto), EndpointPayloadSynthesizer.ResolveClrType(typeof(RichPayloadDto).FullName));
        Assert.Null(EndpointPayloadSynthesizer.ResolveClrType("Does.Not.Exist.TypeName"));
    }

    private abstract class AbstractSampleDbContext(DbContextOptions options) : DbContext(options);

    private sealed class ConcreteSampleDbContext(DbContextOptions<ConcreteSampleDbContext> options) : DbContext(options);

    private enum SampleStatus
    {
        Active = 1,
        Inactive = 2
    }

    private enum EmptyEnum
    {
    }

    private sealed class RecursiveNode
    {
        public string Label { get; set; } = string.Empty;
        public RecursiveNode? Child { get; set; }
    }

    [MTraceSensitive]
    private sealed class ClassLevelSensitiveDto
    {
        public string ClassSensitiveProp { get; set; } = string.Empty;
    }

    private sealed class RichPayloadDto
    {
        public Guid Id { get; set; }
        public Guid EntityId { get; set; }
        public bool IsDeleted { get; set; }
        public DateTime? DeletionTime { get; set; }
        public long? DeletedDateTs { get; set; }
        public Guid? DeletedUserId { get; set; }
        public List<object> DomainEvents { get; set; } = [];
        public string WriteOnly { set => _ = value; }
        public string this[int idx] => idx.ToString();

        public string ShortCode { get; set; } = string.Empty;
        public string TruncatedCode { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        public string ContactEmail { get; set; } = string.Empty;
        public string EmailConstraint { get; set; } = string.Empty;
        public string CallbackUrl { get; set; } = string.Empty;
        public Uri? EndpointUri { get; set; }
        public bool Flag { get; set; }
        public int CountGt { get; set; }
        public long CountGte { get; set; }
        public short CountLt { get; set; }
        public byte UnconstrainedByte { get; set; }
        public decimal AmountLte { get; set; }
        public double DoubleVal { get; set; }
        public float FloatVal { get; set; }
        public Guid CreatorUserId { get; set; }
        public Guid CorrelationGuid { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public SampleStatus Status { get; set; }
        public EmptyEnum EmptyEnum { get; set; }
        public List<string> Tags { get; set; } = [];
        public RecursiveNode? Nested { get; set; }
        public object? RawObject { get; set; }

        [MTraceSensitive]
        public string SecretString { get; set; } = string.Empty;

        [MTraceSensitive]
        public object? SecretObject { get; set; }
    }
}
