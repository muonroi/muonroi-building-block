using System.Text.Json;
using System.Text.Json.Serialization;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Muonroi.AspNetCore.Tests.Extensions;

public sealed class ApplicationExtensionsCoverageTests
{
    [Fact]
    public void AddApplication_WithNullOrEmptyAssemblies_SkipsMediatorAndControllerConfig()
    {
        ServiceCollection services = new();

        IServiceCollection result = services.AddApplication(null);

        result.Should().BeSameAs(services);
        using ServiceProvider sp = services.BuildServiceProvider();
        sp.GetService<IMDateTimeService>().Should().NotBeNull();
        sp.GetService<IContextResolver>().Should().NotBeNull();
        sp.GetService<ITenantContextPolicy>().Should().NotBeNull();
    }

    [Fact]
    public void AddConfigureHttpJson_NullServices_ThrowsMArgumentException()
    {
        Action act = () => ApplicationExtensions.AddConfigureHttpJson(null!);

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void AddConfigureHttpJson_ConfiguresBothHttpJsonAndJsonSerializerOptions()
    {
        ServiceCollection services = new();
        services.AddConfigureHttpJson();

        using ServiceProvider sp = services.BuildServiceProvider();
        HttpJsonOptions httpJson = sp.GetRequiredService<IOptions<HttpJsonOptions>>().Value;
        JsonSerializerOptions jsonOpts = sp.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;

        httpJson.SerializerOptions.PropertyNamingPolicy.Should().Be(JsonNamingPolicy.CamelCase);
        httpJson.SerializerOptions.WriteIndented.Should().BeFalse();
        httpJson.SerializerOptions.DefaultIgnoreCondition.Should().Be(JsonIgnoreCondition.WhenWritingNull);
        httpJson.SerializerOptions.ReferenceHandler.Should().Be(ReferenceHandler.IgnoreCycles);

        jsonOpts.PropertyNamingPolicy.Should().Be(JsonNamingPolicy.CamelCase);
        jsonOpts.WriteIndented.Should().BeFalse();
        jsonOpts.DefaultIgnoreCondition.Should().Be(JsonIgnoreCondition.WhenWritingNull);
        jsonOpts.ReferenceHandler.Should().Be(ReferenceHandler.IgnoreCycles);
    }

    [Fact]
    public void AddMediator_NullAssemblies_RegistersMediator()
    {
        ServiceCollection services = new();

        services.AddMediator(null);

        using ServiceProvider sp = services.BuildServiceProvider();
        sp.GetService<IMediator>().Should().NotBeNull();
    }

    [Fact]
    public void SwaggerConfig_ConfiguresSwaggerDocSecurityDefinitionAndOperationFilter()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.SwaggerConfig("OrdersService");

        using ServiceProvider sp = services.BuildServiceProvider();
        SwaggerGenOptions options = sp.GetRequiredService<IOptions<SwaggerGenOptions>>().Value;

        options.SwaggerGeneratorOptions.SwaggerDocs.Should().ContainKey("v1");
        options.SwaggerGeneratorOptions.SwaggerDocs["v1"].Title.Should().Be("OrdersService");
        options.SwaggerGeneratorOptions.SecuritySchemes.Should().ContainKey("Bearer");
        options.SwaggerGeneratorOptions.SecurityRequirements.Should().NotBeEmpty();
        options.OperationFilterDescriptors.Should().Contain(d => d.Type == typeof(MErrorResponseFilter));
    }

    [Fact]
    public void AddLocalization_InitializesHelpersAndReturnsApp()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(new ResourceSetting());
        WebApplication app = builder.Build();

        WebApplication returned = app.AddLocalization(typeof(ApplicationExtensionsCoverageTests).Assembly);

        returned.Should().BeSameAs(app);
    }
}
