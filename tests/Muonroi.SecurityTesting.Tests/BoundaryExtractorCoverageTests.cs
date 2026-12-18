using System.Text.Json.Nodes;
using FluentAssertions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Runtime;

namespace Muonroi.SecurityTesting.Tests;

public sealed class BoundaryExtractorCoverageTests
{
    [Fact]
    public void BuildBaselinePayload_Handles_NullBody_QuerySkip_AllClrTypes_And_NestedPaths()
    {
        FluentValidationBoundaryExtractor extractor = new();

        // 1. Bodyless endpoint returns null
        MApiSecurityEndpointNode bodyless = new()
        {
            EndpointId = "GET /api/ping",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "GET",
                RouteTemplate = "/api/ping",
                RequestBodyTypeName = null
            }
        };
        extractor.BuildBaselinePayload(bodyless).Should().BeNull();

        // 2. All supported CLR types + nested paths + empty path + already-camelCase field + query-only skip
        MApiSecurityEndpointNode rich = new()
        {
            EndpointId = "POST /api/rich",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/rich",
                RequestBodyTypeName = "RichDto",
                Parameters =
                [
                    new MApiParameterDescriptor { Name = "QueryFilter", Source = "Query", TypeName = typeof(string).FullName! }
                ]
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    // Query-only param skipped in JSON body
                    new MFieldConstraintDescriptor { FieldPath = "QueryFilter", TypeName = typeof(string).FullName! },
                    // Empty field path ignored safely
                    new MFieldConstraintDescriptor { FieldPath = "", TypeName = typeof(string).FullName! },
                    // Already camelCase name
                    new MFieldConstraintDescriptor { FieldPath = "alreadyLower", TypeName = typeof(string).FullName! },
                    // Long string (targetLen > seed.Length)
                    new MFieldConstraintDescriptor { FieldPath = "LongText", TypeName = typeof(string).FullName!, MinLength = 25 },
                    // Conflicting min/max (effectiveMax < minLen)
                    new MFieldConstraintDescriptor { FieldPath = "ConflictingLen", TypeName = typeof(string).FullName!, MinLength = 15, MaxLength = 5 },
                    // Email normal, email tight (effectiveMax = 10 -> pad + "@a.co"), email ultra-tight (effectiveMax = 4 -> fallback)
                    new MFieldConstraintDescriptor { FieldPath = "EmailNormal", TypeName = typeof(string).FullName!, IsEmail = true },
                    new MFieldConstraintDescriptor { FieldPath = "EmailShort", TypeName = typeof(string).FullName!, IsEmail = true, MaxLength = 10 },
                    new MFieldConstraintDescriptor { FieldPath = "EmailTiny", TypeName = typeof(string).FullName!, IsEmail = true, MaxLength = 4 },
                    // Regex patterns: digits, uppercase, and unmatched
                    new MFieldConstraintDescriptor { FieldPath = "DigitsOnly", TypeName = typeof(string).FullName!, RegexPattern = @"^\d+$" },
                    new MFieldConstraintDescriptor { FieldPath = "UpperOnly", TypeName = typeof(string).FullName!, RegexPattern = @"^[A-Z]+$" },
                    new MFieldConstraintDescriptor { FieldPath = "OtherRegex", TypeName = typeof(string).FullName!, RegexPattern = @"^[a-z0-9]+$" },
                    // Integral numerics including clamping above long.MaxValue and below long.MinValue
                    new MFieldConstraintDescriptor { FieldPath = "IntVal", TypeName = typeof(int).FullName!, GreaterThanOrEqual = 5m, LessThanOrEqual = 10m },
                    new MFieldConstraintDescriptor { FieldPath = "LongVal", TypeName = typeof(long).FullName!, LessThan = 0m },
                    new MFieldConstraintDescriptor { FieldPath = "ShortVal", TypeName = typeof(short).FullName!, LessThanOrEqual = -5m },
                    new MFieldConstraintDescriptor { FieldPath = "HugeIntegral", TypeName = typeof(long).FullName!, GreaterThanOrEqual = decimal.MaxValue },
                    new MFieldConstraintDescriptor { FieldPath = "TinyIntegral", TypeName = typeof(long).FullName!, LessThanOrEqual = decimal.MinValue },
                    new MFieldConstraintDescriptor { FieldPath = "DoubleVal", TypeName = typeof(double).FullName!, GreaterThan = 1.5m },
                    new MFieldConstraintDescriptor { FieldPath = "FloatVal", TypeName = typeof(float).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "ByteVal", TypeName = typeof(byte).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "UIntVal", TypeName = typeof(uint).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "ULongVal", TypeName = typeof(ulong).FullName! },
                    // Other CLR types
                    new MFieldConstraintDescriptor { FieldPath = "Flag", TypeName = typeof(bool).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "CreatedAt", TypeName = typeof(DateTime).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "UpdatedAt", TypeName = typeof(DateTimeOffset).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "BirthDate", TypeName = typeof(DateOnly).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "StartTime", TypeName = typeof(TimeOnly).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "Website", TypeName = typeof(Uri).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "Tags", TypeName = "System.String[]" },
                    new MFieldConstraintDescriptor { FieldPath = "Items", TypeName = "System.Collections.Generic.List`1[[System.String]]" },
                    new MFieldConstraintDescriptor { FieldPath = "CustomObj", TypeName = "MyApp.CustomPayload" },
                    // Nested dot paths
                    new MFieldConstraintDescriptor { FieldPath = "Address.City", TypeName = typeof(string).FullName!, IsNotNull = true, IsNotEmpty = true },
                    new MFieldConstraintDescriptor { FieldPath = "Address.Zip.Code", TypeName = typeof(string).FullName!, IsNotNull = true }
                ]
            }
        };

        JsonObject? baseline = extractor.BuildBaselinePayload(rich);
        baseline.Should().NotBeNull();
        baseline!.ContainsKey("queryFilter").Should().BeFalse();
        baseline["alreadyLower"]!.GetValue<string>().Should().NotBeEmpty();
        baseline["longText"]!.GetValue<string>().Length.Should().Be(25);
        baseline["conflictingLen"]!.GetValue<string>().Length.Should().Be(15);
        baseline["emailNormal"]!.GetValue<string>().Should().Be("user@example.com");
        baseline["emailShort"]!.GetValue<string>().Should().EndWith("@a.co");
        baseline["emailTiny"]!.GetValue<string>().Length.Should().Be(4);
        baseline["digitsOnly"]!.GetValue<string>().Should().MatchRegex(@"^\d+$");
        baseline["upperOnly"]!.GetValue<string>().Should().MatchRegex(@"^[A-Z]+$");
        baseline["intVal"]!.GetValue<long>().Should().Be(5);
        baseline["longVal"]!.GetValue<long>().Should().Be(-1);
        baseline["shortVal"]!.GetValue<long>().Should().Be(-5);
        baseline["hugeIntegral"]!.GetValue<long>().Should().Be(long.MaxValue);
        baseline["tinyIntegral"]!.GetValue<long>().Should().Be(long.MinValue);
        baseline["flag"]!.GetValue<bool>().Should().BeTrue();
        baseline["createdAt"]!.GetValue<string>().Should().Be("2026-01-15T10:30:00Z");
        baseline["updatedAt"]!.GetValue<string>().Should().Be("2026-01-15T10:30:00Z");
        baseline["birthDate"]!.GetValue<string>().Should().Be("2026-01-15");
        baseline["startTime"]!.GetValue<string>().Should().Be("10:30:00");
        baseline["website"]!.GetValue<string>().Should().Be("https://example.invalid/resource");
        baseline["tags"].Should().BeOfType<JsonArray>();
        baseline["items"].Should().BeOfType<JsonArray>();
        baseline["customObj"].Should().BeOfType<JsonObject>();
        baseline["address"]!["city"]!.GetValue<string>().Should().NotBeEmpty();
        baseline["address"]!["zip"]!["code"]!.GetValue<string>().Should().NotBeEmpty();
    }

    [Fact]
    public void ExtractMutations_Covers_RouteTemplates_QueryScalars_InclusiveBounds_NestedRemoval_And_PaginationCap()
    {
        FluentValidationBoundaryExtractor extractor = new();

        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "POST /api/v{version:apiVersion}/tenants/{tenantId:int}/orders/{code}/extra?existing=1",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v{version:apiVersion}/tenants/{tenantId:int}/orders/{code}/extra?existing=1",
                RequestBodyTypeName = "OrderMutationDto",
                Parameters =
                [
                    new MApiParameterDescriptor { Name = "tenantId", Source = "Route", TypeName = typeof(int).FullName! },
                    new MApiParameterDescriptor { Name = "code", Source = "Route", TypeName = typeof(string).FullName! },
                    new MApiParameterDescriptor { Name = "pageIndex", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true },
                    new MApiParameterDescriptor { Name = "limit", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true },
                    new MApiParameterDescriptor { Name = "reqGuid", Source = "Query", TypeName = typeof(Guid).FullName!, IsOptional = false },
                    new MApiParameterDescriptor { Name = "reqInt", Source = "Query", TypeName = typeof(int).FullName!, IsOptional = false },
                    new MApiParameterDescriptor { Name = "reqBool", Source = "Query", TypeName = typeof(bool).FullName!, IsOptional = false },
                    new MApiParameterDescriptor { Name = "reqStr", Source = "Query", TypeName = typeof(string).FullName!, IsOptional = false },
                    new MApiParameterDescriptor { Name = "optStr", Source = "Query", TypeName = typeof(string).FullName!, IsOptional = true }
                ]
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    // Query-only parameter present in FieldConstraints -> skipped in body mutations
                    new MFieldConstraintDescriptor { FieldPath = "pageIndex", TypeName = typeof(int).FullName!, GreaterThanOrEqual = 1m },
                    // Empty path with IsNotNull -> exercises empty parts in SetNestedJsonValue & RemoveNestedJsonProperty
                    new MFieldConstraintDescriptor { FieldPath = "", TypeName = typeof(string).FullName!, IsNotNull = true },
                    // Nested required field -> exercises nested removal and mutation + ExtractLeafName
                    new MFieldConstraintDescriptor
                    {
                        FieldPath = "Shipping.PostalCode",
                        TypeName = typeof(string).FullName!,
                        IsNotNull = true,
                        IsNotEmpty = true,
                        MaxLength = 20
                    },
                    // Inclusive lower & upper bounds on numeric field
                    new MFieldConstraintDescriptor
                    {
                        FieldPath = "Quantity",
                        TypeName = typeof(int).FullName!,
                        GreaterThanOrEqual = 1m,
                        LessThanOrEqual = 100m
                    },
                    // Non-existent nested parent when omitted (e.g. Shipping.City already mutated cleanly)
                    new MFieldConstraintDescriptor
                    {
                        FieldPath = "Billing.TaxId",
                        TypeName = typeof(string).FullName!,
                        MaxLength = 10
                    }
                ],
                DbColumnConstraints =
                [
                    // Same MaxLength as DTO (20) -> does NOT emit duplicate AboveDbColumnMaxLength
                    new MDbColumnConstraintDescriptor
                    {
                        PropertyName = "PostalCode",
                        ColumnName = "PostalCode",
                        IsNullable = false,
                        MaxLength = 20
                    },
                    // DB requires non-null on Billing.TaxId even though DTO didn't specify IsNotNull
                    new MDbColumnConstraintDescriptor
                    {
                        PropertyName = "TaxId",
                        ColumnName = "TaxId",
                        IsNullable = false,
                        IsPrimaryKey = false,
                        MaxLength = 15
                    }
                ]
            }
        };

        // 1. Pagination cap reached inside pagination loop (maxMutationsPerEndpoint = 2)
        IReadOnlyList<BoundaryMutationCase> cappedPagination = extractor.ExtractMutations(endpoint, maxMutationsPerEndpoint: 2);
        cappedPagination.Should().HaveCount(2);
        cappedPagination.Should().AllSatisfy(m => m.TargetSource.Should().Be("Query"));

        // 2. Full extraction
        IReadOnlyList<BoundaryMutationCase> all = extractor.ExtractMutations(endpoint, maxMutationsPerEndpoint: 200);

        // Route materialization verified: {version:apiVersion}->1, {tenantId:int}->1, {code}->sample-id, preserves ?existing=1&...
        all.Should().AllSatisfy(m =>
        {
            m.RequestPathAndQuery.Should().StartWith("/api/v1/tenants/1/orders/sample-id/extra?existing=1&");
            m.RequestPathAndQuery.Should().Contain("reqGuid=11111111-1111-1111-1111-111111111111");
            m.RequestPathAndQuery.Should().Contain("reqInt=1");
            m.RequestPathAndQuery.Should().Contain("reqBool=true");
            m.RequestPathAndQuery.Should().Contain("reqStr=sample");
            m.RequestPathAndQuery.Should().NotContain("optStr=");
        });

        // Inclusive bounds mutations emitted
        all.Should().Contain(m => m.MutationKind == "BelowInclusiveLowerBound" && m.TargetField == "Quantity");
        all.Should().Contain(m => m.MutationKind == "AboveInclusiveUpperBound" && m.TargetField == "Quantity");
        all.Should().Contain(m => m.MutationKind == "NegativeNumber" && m.TargetField == "Quantity");

        // Nested property omitted properly
        BoundaryMutationCase omittedNested = all.Single(m =>
            m.MutationKind == "OmittedRequiredField" && m.TargetField == "Shipping.PostalCode");
        JsonObject omittedObj = JsonNode.Parse(omittedNested.JsonPayload!)!.AsObject();
        omittedObj["shipping"]!.AsObject().ContainsKey("postalCode").Should().BeFalse();

        // DB non-null triggers required mutations on Billing.TaxId and AboveDbColumnMaxLength (15 != 10)
        all.Should().Contain(m => m.MutationKind == "NullRequiredField" && m.TargetField == "Billing.TaxId");
        all.Should().Contain(m => m.MutationKind == "AboveDbColumnMaxLength" && m.TargetField == "Billing.TaxId");

        // Same MaxLength (20) does NOT emit AboveDbColumnMaxLength for Shipping.PostalCode
        all.Should().NotContain(m => m.MutationKind == "AboveDbColumnMaxLength" && m.TargetField == "Shipping.PostalCode");
    }

    [Fact]
    public void ExtractMutations_Covers_VersionParamWithoutConstraint_And_BodylessWithPagination()
    {
        FluentValidationBoundaryExtractor extractor = new();

        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "GET /api/{version}/items/{itemId:long}/{unknown}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "GET",
                RouteTemplate = "/api/{version}/items/{itemId:long}/{unknown}",
                RequestBodyTypeName = null,
                Parameters =
                [
                    new MApiParameterDescriptor { Name = "take", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true }
                ]
            }
        };

        IReadOnlyList<BoundaryMutationCase> mutations = extractor.ExtractMutations(endpoint, maxMutationsPerEndpoint: 10);
        mutations.Should().HaveCount(5);
        mutations[0].RequestPathAndQuery.Should().StartWith("/api/1/items/1/sample-id?take=");
        mutations[0].JsonPayload.Should().BeNull();
    }
}
