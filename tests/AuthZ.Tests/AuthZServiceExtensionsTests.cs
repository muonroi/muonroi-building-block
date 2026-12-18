using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Muonroi.Caching.Abstractions.Distributed;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Ecosystem;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.RuleEngine.Abstractions;
using NSubstitute;

namespace Muonroi.AuthZ.Tests;

public class AuthZServiceExtensionsTests
{
    [Fact]
    public void AddMAuthorizationRuleEngine_WhenServicesNull_ThrowsMArgumentException()
    {
        IServiceCollection services = null!;

        Action act = () => services.AddMAuthorizationRuleEngine();

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void AddMAuthorizationRuleEngine_RegistersCoreServicesAndAuthCapability()
    {
        ServiceCollection services = [];
        services.AddSingleton(Substitute.For<IMCacheService>());
        services.AddSingleton(Substitute.For<ISystemExecutionContextAccessor>());

        services.AddMAuthorizationRuleEngine();

        services.GetOrCreateRegistry().Has(MCapability.Auth).Should().BeTrue();

        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<IMRuleOrchestrator<AuthorizationRuleContext>>().Should().NotBeNull();
        provider.GetRequiredService<IAuthorizationPolicyEvaluator>().Should().NotBeNull();
        provider.GetServices<IAuthorizationHandler>().Should().Contain(h => h.GetType().Name == "MuonroiAuthorizationHandler");
        provider.GetRequiredService<IAuthRuleChangeHandler>().Should().BeOfType<DefaultAuthRuleChangeHandler>();
    }

    [Fact]
    public void AddMAuthorizationRuleEngine_DoesNotOverridePreRegisteredChangeHandlerOrOrchestrator()
    {
        IAuthRuleChangeHandler customHandler = Substitute.For<IAuthRuleChangeHandler>();
        IMRuleOrchestrator<AuthorizationRuleContext> customOrchestrator = Substitute.For<IMRuleOrchestrator<AuthorizationRuleContext>>();

        ServiceCollection services = [];
        services.AddSingleton(Substitute.For<IMCacheService>());
        services.AddSingleton(customHandler);
        services.AddSingleton(customOrchestrator);

        services.AddMAuthorizationRuleEngine();

        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<IAuthRuleChangeHandler>().Should().BeSameAs(customHandler);
        provider.GetRequiredService<IMRuleOrchestrator<AuthorizationRuleContext>>().Should().BeSameAs(customOrchestrator);
    }

    [Fact]
    public void RequireRuleEngineAuthorization_AttachesMuonroiAuthorizationRequirementToEndpoint()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Services.AddAuthorization();
        using WebApplication app = builder.Build();

        app.MapGet("/orders", () => Results.Ok())
            .RequireRuleEngineAuthorization("orders", "read");

        IEndpointRouteBuilder routeBuilder = app;
        Endpoint endpoint = routeBuilder.DataSources
            .SelectMany(ds => ds.Endpoints)
            .Single();

        AuthorizationPolicy? policy = endpoint.Metadata.GetMetadata<AuthorizationPolicy>();
        policy.Should().NotBeNull();
        MuonroiAuthorizationRequirement requirement = policy!.Requirements
            .OfType<MuonroiAuthorizationRequirement>()
            .Should()
            .ContainSingle()
            .Subject;
        requirement.Resource.Should().Be("orders");
        requirement.Action.Should().Be("read");
    }

    [Fact]
    public void AddMAuthorizationHotReload_WhenServicesOrConfigureNull_ThrowsMArgumentException()
    {
        IServiceCollection nullServices = null!;
        ServiceCollection validServices = [];

        Action actNullServices = () => nullServices.AddMAuthorizationHotReload(_ => { });
        Action actNullConfigure = () => validServices.AddMAuthorizationHotReload(null!);

        actNullServices.Should().Throw<MArgumentException>();
        actNullConfigure.Should().Throw<MArgumentException>();
    }
}
