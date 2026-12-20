using System.Reflection;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Muonroi.AspNetCore.OpenApi.OpenApi;
using Muonroi.Core.Abstractions.Interfaces;
using NSubstitute;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Muonroi.AspNetCore.OpenApi.Tests;

public class SwaggerDefaultValuesTests
{
    private static OperationFilterContext CreateContext(ApiDescription apiDescription)
    {
        MethodInfo methodInfo = typeof(object).GetMethod(nameof(ToString), Type.EmptyTypes)!;
        return new OperationFilterContext(
            apiDescription,
            Substitute.For<ISchemaGenerator>(),
            new SchemaRepository(),
            methodInfo);
    }

    private static ModelMetadata CreateMetadata(Type type, string? description = null)
    {
        ModelMetadata metadata = Substitute.For<ModelMetadata>(ModelMetadataIdentity.ForType(type));
        metadata.Description.Returns(description);
        return metadata;
    }

    [Fact]
    public void Apply_WhenOperationIsNull_ReturnsWithoutThrowing()
    {
        // Arrange
        IMJsonSerializeService jsonSerializeService = Substitute.For<IMJsonSerializeService>();
        SwaggerDefaultValues filter = new(jsonSerializeService);
        OperationFilterContext context = CreateContext(new ApiDescription());

        // Act
        Action act = () => filter.Apply(null, context);

        // Assert
        act.Should().NotThrow();
        jsonSerializeService.DidNotReceiveWithAnyArgs().Serialize<object>(default!);
    }

    [Fact]
    public void Apply_WhenContextIsNull_ThrowsNullReferenceException()
    {
        // Arrange
        IMJsonSerializeService jsonSerializeService = Substitute.For<IMJsonSerializeService>();
        SwaggerDefaultValues filter = new(jsonSerializeService);

        // Act
        Action act = () => filter.Apply(new OpenApiOperation(), null!);

        // Assert
        act.Should().Throw<NullReferenceException>();
    }

    [Fact]
    public void Apply_RemovesUnsupportedResponseContentTypes_ForStatusCodeResponse()
    {
        // Arrange
        OpenApiOperation operation = new()
        {
            Responses = new OpenApiResponses
            {
                ["200"] = new OpenApiResponse
                {
                    Content =
                    {
                        ["application/json"] = new OpenApiMediaType(),
                        ["text/plain"] = new OpenApiMediaType(),
                        ["application/xml"] = new OpenApiMediaType()
                    }
                }
            }
        };

        ApiDescription apiDescription = new();
        ApiResponseType responseType = new() { StatusCode = 200, IsDefaultResponse = false };
        responseType.ApiResponseFormats.Add(new ApiResponseFormat { MediaType = "application/json" });
        responseType.ApiResponseFormats.Add(new ApiResponseFormat { MediaType = "application/xml" });
        apiDescription.SupportedResponseTypes.Add(responseType);

        SwaggerDefaultValues filter = new(Substitute.For<IMJsonSerializeService>());

        // Act
        filter.Apply(operation, CreateContext(apiDescription));

        // Assert
        operation.Responses["200"].Content.Keys.Should().BeEquivalentTo(["application/json", "application/xml"]);
    }

    [Fact]
    public void Apply_WhenAllResponseContentTypesAreSupported_KeepsAllContentTypes()
    {
        // Arrange
        OpenApiOperation operation = new()
        {
            Responses = new OpenApiResponses
            {
                ["200"] = new OpenApiResponse
                {
                    Content =
                    {
                        ["application/json"] = new OpenApiMediaType()
                    }
                }
            }
        };

        ApiDescription apiDescription = new();
        ApiResponseType responseType = new() { StatusCode = 200 };
        responseType.ApiResponseFormats.Add(new ApiResponseFormat { MediaType = "application/json" });
        apiDescription.SupportedResponseTypes.Add(responseType);

        SwaggerDefaultValues filter = new(Substitute.For<IMJsonSerializeService>());

        // Act
        filter.Apply(operation, CreateContext(apiDescription));

        // Assert
        operation.Responses["200"].Content.Keys.Should().ContainSingle().Which.Should().Be("application/json");
    }

    [Fact]
    public void Apply_RemovesUnsupportedResponseContentTypes_ForDefaultResponse()
    {
        // Arrange
        OpenApiOperation operation = new()
        {
            Responses = new OpenApiResponses
            {
                ["default"] = new OpenApiResponse
                {
                    Content =
                    {
                        ["application/problem+json"] = new OpenApiMediaType(),
                        ["text/plain"] = new OpenApiMediaType()
                    }
                }
            }
        };

        ApiDescription apiDescription = new();
        ApiResponseType responseType = new() { IsDefaultResponse = true };
        responseType.ApiResponseFormats.Add(new ApiResponseFormat { MediaType = "application/problem+json" });
        apiDescription.SupportedResponseTypes.Add(responseType);

        SwaggerDefaultValues filter = new(Substitute.For<IMJsonSerializeService>());

        // Act
        filter.Apply(operation, CreateContext(apiDescription));

        // Assert
        operation.Responses["default"].Content.Keys.Should().ContainSingle().Which.Should().Be("application/problem+json");
    }

    [Fact]
    public void Apply_WhenOperationParametersIsNull_ReturnsAfterProcessingResponses()
    {
        // Arrange
        OpenApiOperation operation = new()
        {
            Parameters = null,
            Responses = new OpenApiResponses
            {
                ["200"] = new OpenApiResponse
                {
                    Content =
                    {
                        ["application/json"] = new OpenApiMediaType(),
                        ["text/html"] = new OpenApiMediaType()
                    }
                }
            }
        };

        ApiDescription apiDescription = new();
        ApiResponseType responseType = new() { StatusCode = 200 };
        responseType.ApiResponseFormats.Add(new ApiResponseFormat { MediaType = "application/json" });
        apiDescription.SupportedResponseTypes.Add(responseType);

        IMJsonSerializeService jsonSerializeService = Substitute.For<IMJsonSerializeService>();
        SwaggerDefaultValues filter = new(jsonSerializeService);

        // Act
        Action act = () => filter.Apply(operation, CreateContext(apiDescription));

        // Assert
        act.Should().NotThrow();
        operation.Responses["200"].Content.Keys.Should().ContainSingle().Which.Should().Be("application/json");
        jsonSerializeService.DidNotReceiveWithAnyArgs().Serialize<object>(default!);
    }

    [Fact]
    public void Apply_WhenOperationParametersIsEmpty_DoesNotThrow()
    {
        // Arrange
        OpenApiOperation operation = new()
        {
            Parameters = []
        };
        IMJsonSerializeService jsonSerializeService = Substitute.For<IMJsonSerializeService>();
        SwaggerDefaultValues filter = new(jsonSerializeService);

        // Act
        Action act = () => filter.Apply(operation, CreateContext(new ApiDescription()));

        // Assert
        act.Should().NotThrow();
        jsonSerializeService.DidNotReceiveWithAnyArgs().Serialize<object>(default!);
    }

    [Fact]
    public void Apply_SetsParameterDescriptionFromModelMetadata_WhenDescriptionIsNull()
    {
        // Arrange
        OpenApiParameter parameter = new()
        {
            Name = "userId",
            Description = null,
            Schema = new OpenApiSchema()
        };
        OpenApiOperation operation = new() { Parameters = [parameter] };

        ApiDescription apiDescription = new();
        apiDescription.ParameterDescriptions.Add(new ApiParameterDescription
        {
            Name = "userId",
            ModelMetadata = CreateMetadata(typeof(string), "Unique user identifier")
        });

        SwaggerDefaultValues filter = new(Substitute.For<IMJsonSerializeService>());

        // Act
        filter.Apply(operation, CreateContext(apiDescription));

        // Assert
        parameter.Description.Should().Be("Unique user identifier");
    }

    [Fact]
    public void Apply_PreservesExistingParameterDescription_WhenAlreadySet()
    {
        // Arrange
        OpenApiParameter parameter = new()
        {
            Name = "userId",
            Description = "Explicit description",
            Schema = new OpenApiSchema()
        };
        OpenApiOperation operation = new() { Parameters = [parameter] };

        ApiDescription apiDescription = new();
        apiDescription.ParameterDescriptions.Add(new ApiParameterDescription
        {
            Name = "userId",
            ModelMetadata = CreateMetadata(typeof(string), "Metadata description")
        });

        SwaggerDefaultValues filter = new(Substitute.For<IMJsonSerializeService>());

        // Act
        filter.Apply(operation, CreateContext(apiDescription));

        // Assert
        parameter.Description.Should().Be("Explicit description");
    }

    [Fact]
    public void Apply_WhenModelMetadataIsNull_LeavesDescriptionAndDefaultUnset()
    {
        // Arrange
        OpenApiParameter parameter = new()
        {
            Name = "filter",
            Description = null,
            Schema = new OpenApiSchema()
        };
        OpenApiOperation operation = new() { Parameters = [parameter] };

        ApiDescription apiDescription = new();
        apiDescription.ParameterDescriptions.Add(new ApiParameterDescription
        {
            Name = "filter",
            ModelMetadata = null!,
            DefaultValue = "active"
        });

        IMJsonSerializeService jsonSerializeService = Substitute.For<IMJsonSerializeService>();
        SwaggerDefaultValues filter = new(jsonSerializeService);

        // Act
        filter.Apply(operation, CreateContext(apiDescription));

        // Assert
        parameter.Description.Should().BeNull();
        parameter.Schema.Default.Should().BeNull();
        jsonSerializeService.DidNotReceiveWithAnyArgs().Serialize<object>(default!);
    }

    [Fact]
    public void Apply_SetsSchemaDefaultFromSerializedDefaultValue_ForMultipleParameters()
    {
        // Arrange
        OpenApiParameter stringParam = new() { Name = "name", Schema = new OpenApiSchema() };
        OpenApiParameter intParam = new() { Name = "pageSize", Schema = new OpenApiSchema() };
        OpenApiOperation operation = new() { Parameters = [stringParam, intParam] };

        ApiDescription apiDescription = new();
        apiDescription.ParameterDescriptions.Add(new ApiParameterDescription
        {
            Name = "name",
            ModelMetadata = CreateMetadata(typeof(string)),
            DefaultValue = "guest"
        });
        apiDescription.ParameterDescriptions.Add(new ApiParameterDescription
        {
            Name = "pageSize",
            ModelMetadata = CreateMetadata(typeof(int)),
            DefaultValue = 25
        });

        IMJsonSerializeService jsonSerializeService = Substitute.For<IMJsonSerializeService>();
        jsonSerializeService.Serialize<object>("guest").Returns("\"guest\"");
        jsonSerializeService.Serialize<object>(25).Returns("25");

        SwaggerDefaultValues filter = new(jsonSerializeService);

        // Act
        filter.Apply(operation, CreateContext(apiDescription));

        // Assert
        stringParam.Schema.Default.Should().BeOfType<OpenApiString>().Which.Value.Should().Be("guest");
        intParam.Schema.Default.Should().BeOfType<OpenApiInteger>().Which.Value.Should().Be(25);
        jsonSerializeService.Received(1).Serialize<object>("guest");
        jsonSerializeService.Received(1).Serialize<object>(25);
    }

    [Fact]
    public void Apply_DoesNotOverwriteExistingSchemaDefault()
    {
        // Arrange
        OpenApiString existingDefault = new("existing");
        OpenApiParameter parameter = new()
        {
            Name = "mode",
            Schema = new OpenApiSchema { Default = existingDefault }
        };
        OpenApiOperation operation = new() { Parameters = [parameter] };

        ApiDescription apiDescription = new();
        apiDescription.ParameterDescriptions.Add(new ApiParameterDescription
        {
            Name = "mode",
            ModelMetadata = CreateMetadata(typeof(string)),
            DefaultValue = "override"
        });

        IMJsonSerializeService jsonSerializeService = Substitute.For<IMJsonSerializeService>();
        SwaggerDefaultValues filter = new(jsonSerializeService);

        // Act
        filter.Apply(operation, CreateContext(apiDescription));

        // Assert
        parameter.Schema.Default.Should().BeSameAs(existingDefault);
        jsonSerializeService.DidNotReceiveWithAnyArgs().Serialize<object>(default!);
    }

    [Fact]
    public void Apply_DoesNotSetSchemaDefault_WhenDefaultValueIsNull()
    {
        // Arrange
        OpenApiParameter parameter = new() { Name = "tag", Schema = new OpenApiSchema() };
        OpenApiOperation operation = new() { Parameters = [parameter] };

        ApiDescription apiDescription = new();
        apiDescription.ParameterDescriptions.Add(new ApiParameterDescription
        {
            Name = "tag",
            ModelMetadata = CreateMetadata(typeof(string)),
            DefaultValue = null
        });

        IMJsonSerializeService jsonSerializeService = Substitute.For<IMJsonSerializeService>();
        SwaggerDefaultValues filter = new(jsonSerializeService);

        // Act
        filter.Apply(operation, CreateContext(apiDescription));

        // Assert
        parameter.Schema.Default.Should().BeNull();
        jsonSerializeService.DidNotReceiveWithAnyArgs().Serialize<object>(default!);
    }

    [Fact]
    public void Apply_DoesNotSetSchemaDefault_WhenDefaultValueIsDBNull()
    {
        // Arrange
        OpenApiParameter parameter = new() { Name = "optional", Schema = new OpenApiSchema() };
        OpenApiOperation operation = new() { Parameters = [parameter] };

        ApiDescription apiDescription = new();
        apiDescription.ParameterDescriptions.Add(new ApiParameterDescription
        {
            Name = "optional",
            ModelMetadata = CreateMetadata(typeof(string)),
            DefaultValue = DBNull.Value
        });

        IMJsonSerializeService jsonSerializeService = Substitute.For<IMJsonSerializeService>();
        SwaggerDefaultValues filter = new(jsonSerializeService);

        // Act
        filter.Apply(operation, CreateContext(apiDescription));

        // Assert
        parameter.Schema.Default.Should().BeNull();
        jsonSerializeService.DidNotReceiveWithAnyArgs().Serialize<object>(default!);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void Apply_UpdatesRequiredFlagUsingLogicalOr(
        bool initialRequired,
        bool descriptionRequired,
        bool expectedRequired)
    {
        // Arrange
        OpenApiParameter parameter = new()
        {
            Name = "id",
            Required = initialRequired,
            Schema = new OpenApiSchema()
        };
        OpenApiOperation operation = new() { Parameters = [parameter] };

        ApiDescription apiDescription = new();
        apiDescription.ParameterDescriptions.Add(new ApiParameterDescription
        {
            Name = "id",
            ModelMetadata = CreateMetadata(typeof(string)),
            IsRequired = descriptionRequired
        });

        SwaggerDefaultValues filter = new(Substitute.For<IMJsonSerializeService>());

        // Act
        filter.Apply(operation, CreateContext(apiDescription));

        // Assert
        parameter.Required.Should().Be(expectedRequired);
    }
}
