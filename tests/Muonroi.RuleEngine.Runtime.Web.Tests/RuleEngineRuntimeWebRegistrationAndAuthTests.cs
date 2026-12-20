using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Muonroi.Core.Abstractions.Enums;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Governance.License;
using Muonroi.RuleEngine.Runtime.Web.Controllers;

namespace Muonroi.RuleEngine.Runtime.Web.Tests;

public sealed class RuleEngineRuntimeWebRegistrationAndAuthTests
{
    [Fact]
    public void MapRuleEngineRuntimeWeb_WhenEndpointsNull_ShouldThrowMArgumentException()
    {
        Action act = () => ((IEndpointRouteBuilder)null!).MapRuleEngineRuntimeWeb();
        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void AddRuleEngineRuntimeWeb_WhenArgsNull_ShouldThrowMArgumentException()
    {
        IConfiguration config = new ConfigurationBuilder().Build();

        Action nullServices = () => ((IServiceCollection)null!).AddRuleEngineRuntimeWeb(config);
        Action nullConfig = () => new ServiceCollection().AddRuleEngineRuntimeWeb(null!);

        nullServices.Should().Throw<MArgumentException>();
        nullConfig.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void AddRuleEngineRuntimeWeb_TwoArgOverload_ShouldRegisterServices()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RuleStore:EnableRuntimeCache"] = "false",
                ["RuleEngineRuntimeWeb:AllowAnonymousRuleStudioInDevelopment"] = "true"
            })
            .Build();

        ServiceCollection services = new();
        services.AddSingleton(new LicenseState { IsValid = true, Tier = LicenseTier.Licensed });
        services.AddSingleton(new LicenseRuntimeStatus());
        services.AddMemoryCache();

        IServiceCollection returned = services.AddRuleEngineRuntimeWeb(config);

        returned.Should().BeSameAs(services);
        services.Should().Contain(sd => sd.ServiceType == typeof(IAuthorizationHandler));
    }

    [Fact]
    public async Task DevelopmentAuthHandler_HandlesAllResourceTypesNullContextAndNullEnvironment()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RuleStore:EnableRuntimeCache"] = "false"
            })
            .Build();

        // 1. With Development environment
        Mock<IHostEnvironment> devEnv = new();
        devEnv.SetupGet(e => e.EnvironmentName).Returns(Environments.Development);

        ServiceCollection devServices = new();
        devServices.AddSingleton(new LicenseState { IsValid = true, Tier = LicenseTier.Licensed });
        devServices.AddSingleton(new LicenseRuntimeStatus());
        devServices.AddMemoryCache();
        devServices.AddSingleton(devEnv.Object);
        devServices.AddRuleEngineRuntimeWeb(config, opt => opt.AllowAnonymousRuleStudioInDevelopment = true);

        ServiceProvider devSp = devServices.BuildServiceProvider();
        IAuthorizationHandler handler = devSp.GetServices<IAuthorizationHandler>()
            .Single(h => h.GetType().Name == "RuleEngineRuntimeWebDevelopmentAuthHandler");

        // Null context -> throws MArgumentException
        Func<Task> nullCtx = () => handler.HandleAsync(null!);
        await nullCtx.Should().ThrowAsync<MArgumentException>();

        // Endpoint directly as Resource -> succeeds DenyAnonymousAuthorizationRequirement
        ControllerActionDescriptor descriptor = new()
        {
            ControllerTypeInfo = typeof(MRuleFlowContractController).GetTypeInfo()
        };
        Endpoint endpoint = new(_ => Task.CompletedTask, new EndpointMetadataCollection(descriptor), "test");

        DenyAnonymousAuthorizationRequirement req1 = new();
        AuthorizationHandlerContext ctxEndpoint = new([req1], new ClaimsPrincipal(), endpoint);
        await handler.HandleAsync(ctxEndpoint);
        ctxEndpoint.HasSucceeded.Should().BeTrue();

        // AuthorizationFilterContext as Resource -> succeeds
        DefaultHttpContext httpContext = new();
        httpContext.SetEndpoint(endpoint);
        AuthorizationFilterContext filterContext = new(
            new ActionContext(httpContext, new RouteData(), new ActionDescriptor()),
            []);
        DenyAnonymousAuthorizationRequirement req2 = new();
        AuthorizationHandlerContext ctxFilter = new([req2], new ClaimsPrincipal(), filterContext);
        await handler.HandleAsync(ctxFilter);
        ctxFilter.HasSucceeded.Should().BeTrue();

        // Unknown resource object -> does not succeed
        DenyAnonymousAuthorizationRequirement req3 = new();
        AuthorizationHandlerContext ctxUnknown = new([req3], new ClaimsPrincipal(), new object());
        await handler.HandleAsync(ctxUnknown);
        ctxUnknown.HasSucceeded.Should().BeFalse();

        // Endpoint without ControllerActionDescriptor -> does not succeed
        Endpoint bareEndpoint = new(_ => Task.CompletedTask, new EndpointMetadataCollection(), "bare");
        DenyAnonymousAuthorizationRequirement req4 = new();
        AuthorizationHandlerContext ctxBare = new([req4], new ClaimsPrincipal(), bareEndpoint);
        await handler.HandleAsync(ctxBare);
        ctxBare.HasSucceeded.Should().BeFalse();

        // 2. Without IHostEnvironment registered -> hostEnvironment is null -> does not succeed
        ServiceCollection noEnvServices = new();
        noEnvServices.AddSingleton(new LicenseState { IsValid = true, Tier = LicenseTier.Licensed });
        noEnvServices.AddSingleton(new LicenseRuntimeStatus());
        noEnvServices.AddMemoryCache();
        noEnvServices.AddRuleEngineRuntimeWeb(config, opt => opt.AllowAnonymousRuleStudioInDevelopment = true);

        ServiceProvider noEnvSp = noEnvServices.BuildServiceProvider();
        IAuthorizationHandler noEnvHandler = noEnvSp.GetServices<IAuthorizationHandler>()
            .Single(h => h.GetType().Name == "RuleEngineRuntimeWebDevelopmentAuthHandler");

        DenyAnonymousAuthorizationRequirement req5 = new();
        AuthorizationHandlerContext ctxNoEnv = new([req5], new ClaimsPrincipal(), endpoint);
        await noEnvHandler.HandleAsync(ctxNoEnv);
        ctxNoEnv.HasSucceeded.Should().BeFalse();
    }
}
