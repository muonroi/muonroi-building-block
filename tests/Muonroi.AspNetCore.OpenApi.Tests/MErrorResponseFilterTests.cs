using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.OpenApi.Models;
using Muonroi.AspNetCore.OpenApi.OpenApi;
using Muonroi.Core.Abstractions.Response;
using NSubstitute;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Muonroi.AspNetCore.OpenApi.Tests;

public class MErrorResponseFilterTests
{
    private static OperationFilterContext CreateContext(
        ISchemaGenerator? schemaGenerator = null,
        SchemaRepository? schemaRepository = null)
    {
        MethodInfo methodInfo = typeof(object).GetMethod(nameof(ToString), Type.EmptyTypes)!;
        return new OperationFilterContext(
            new ApiDescription(),
            schemaGenerator ?? Substitute.For<ISchemaGenerator>(),
            schemaRepository ?? new SchemaRepository(),
            methodInfo);
    }

    [Fact]
    public void Apply_WhenNoErrorResponsesExist_Adds400And500ResponsesWithMErrorResponseSchema()
    {
        // Arrange
        OpenApiSchema expectedSchema = new()
        {
            Reference = new OpenApiReference { Type = ReferenceType.Schema, Id = nameof(MErrorResponse) }
        };
        ISchemaGenerator schemaGenerator = Substitute.For<ISchemaGenerator>();
        SchemaRepository schemaRepository = new();
        schemaGenerator.GenerateSchema(typeof(MErrorResponse), schemaRepository).Returns(expectedSchema);

        OpenApiOperation operation = new()
        {
            Responses = new OpenApiResponses
            {
                ["200"] = new OpenApiResponse { Description = "OK" }
            }
        };
        OperationFilterContext context = CreateContext(schemaGenerator, schemaRepository);
        MErrorResponseFilter filter = new();

        // Act
        filter.Apply(operation, context);

        // Assert
        operation.Responses.Should().ContainKeys("200", "400", "500");
        operation.Responses["200"].Description.Should().Be("OK");

        OpenApiResponse badRequest = operation.Responses["400"];
        badRequest.Description.Should().Be("Bad Request - Validation or Domain logic error");
        badRequest.Content.Should().ContainSingle().Which.Key.Should().Be("application/json");
        badRequest.Content["application/json"].Schema.Should().BeSameAs(expectedSchema);

        OpenApiResponse internalError = operation.Responses["500"];
        internalError.Description.Should().Be("Internal Server Error - Unhandled exception");
        internalError.Content.Should().ContainSingle().Which.Key.Should().Be("application/json");
        internalError.Content["application/json"].Schema.Should().BeSameAs(expectedSchema);

        schemaGenerator.Received(2).GenerateSchema(typeof(MErrorResponse), schemaRepository);
    }

    [Fact]
    public void Apply_When400AlreadyExists_PreservesExisting400AndAdds500()
    {
        // Arrange
        OpenApiSchema expectedSchema = new() { Type = "object" };
        ISchemaGenerator schemaGenerator = Substitute.For<ISchemaGenerator>();
        SchemaRepository schemaRepository = new();
        schemaGenerator.GenerateSchema(typeof(MErrorResponse), schemaRepository).Returns(expectedSchema);

        OpenApiResponse existing400 = new() { Description = "Custom 400" };
        OpenApiOperation operation = new()
        {
            Responses = new OpenApiResponses
            {
                ["400"] = existing400
            }
        };
        OperationFilterContext context = CreateContext(schemaGenerator, schemaRepository);
        MErrorResponseFilter filter = new();

        // Act
        filter.Apply(operation, context);

        // Assert
        operation.Responses["400"].Should().BeSameAs(existing400);
        operation.Responses["400"].Description.Should().Be("Custom 400");

        operation.Responses.Should().ContainKey("500");
        operation.Responses["500"].Description.Should().Be("Internal Server Error - Unhandled exception");
        operation.Responses["500"].Content["application/json"].Schema.Should().BeSameAs(expectedSchema);

        schemaGenerator.Received(1).GenerateSchema(typeof(MErrorResponse), schemaRepository);
    }

    [Fact]
    public void Apply_When500AlreadyExists_Adds400AndPreservesExisting500()
    {
        // Arrange
        OpenApiSchema expectedSchema = new() { Type = "object" };
        ISchemaGenerator schemaGenerator = Substitute.For<ISchemaGenerator>();
        SchemaRepository schemaRepository = new();
        schemaGenerator.GenerateSchema(typeof(MErrorResponse), schemaRepository).Returns(expectedSchema);

        OpenApiResponse existing500 = new() { Description = "Custom 500" };
        OpenApiOperation operation = new()
        {
            Responses = new OpenApiResponses
            {
                ["500"] = existing500
            }
        };
        OperationFilterContext context = CreateContext(schemaGenerator, schemaRepository);
        MErrorResponseFilter filter = new();

        // Act
        filter.Apply(operation, context);

        // Assert
        operation.Responses["500"].Should().BeSameAs(existing500);
        operation.Responses["500"].Description.Should().Be("Custom 500");

        operation.Responses.Should().ContainKey("400");
        operation.Responses["400"].Description.Should().Be("Bad Request - Validation or Domain logic error");
        operation.Responses["400"].Content["application/json"].Schema.Should().BeSameAs(expectedSchema);

        schemaGenerator.Received(1).GenerateSchema(typeof(MErrorResponse), schemaRepository);
    }

    [Fact]
    public void Apply_WhenBoth400And500AlreadyExist_DoesNotOverwriteOrGenerateSchema()
    {
        // Arrange
        ISchemaGenerator schemaGenerator = Substitute.For<ISchemaGenerator>();
        SchemaRepository schemaRepository = new();
        OpenApiResponse existing400 = new() { Description = "Custom 400" };
        OpenApiResponse existing500 = new() { Description = "Custom 500" };
        OpenApiOperation operation = new()
        {
            Responses = new OpenApiResponses
            {
                ["400"] = existing400,
                ["500"] = existing500
            }
        };
        OperationFilterContext context = CreateContext(schemaGenerator, schemaRepository);
        MErrorResponseFilter filter = new();

        // Act
        filter.Apply(operation, context);

        // Assert
        operation.Responses["400"].Should().BeSameAs(existing400);
        operation.Responses["500"].Should().BeSameAs(existing500);
        schemaGenerator.DidNotReceiveWithAnyArgs().GenerateSchema(default!, default!);
    }

    [Fact]
    public void Apply_WithRealSchemaGenerator_RegistersMErrorResponseSchema()
    {
        // Arrange
        SchemaGenerator schemaGenerator = new(
            new SchemaGeneratorOptions(),
            new JsonSerializerDataContractResolver(new JsonSerializerOptions()));
        SchemaRepository schemaRepository = new();
        OpenApiOperation operation = new();
        OperationFilterContext context = CreateContext(schemaGenerator, schemaRepository);
        MErrorResponseFilter filter = new();

        // Act
        filter.Apply(operation, context);

        // Assert
        schemaRepository.Schemas.Should().ContainKey(nameof(MErrorResponse));
        operation.Responses["400"].Content["application/json"].Schema.Reference.Id.Should().Be(nameof(MErrorResponse));
        operation.Responses["500"].Content["application/json"].Schema.Reference.Id.Should().Be(nameof(MErrorResponse));
    }
}
