using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.Enums;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Core.Abstractions.Interfaces;
using Muonroi.Governance.License;
using Muonroi.RuleEngine.DecisionTable.Stores;
using Muonroi.RuleEngine.DecisionTable.Validators;
using Muonroi.RuleEngine.DecisionTable.Web.Controllers;

namespace Muonroi.RuleEngine.DecisionTable.Web.Tests;

public sealed class DecisionTableWebExtensionsAndAuthHandlerTests
{
    [Fact]
    public void AddDecisionTableWeb_NullServices_ShouldThrowMArgumentException()
    {
        IServiceCollection services = null!;

        Action actTwoArg = () => services.AddDecisionTableWeb();
        Action actThreeArg = () => services.AddDecisionTableWeb(null, null);

        actTwoArg.Should().Throw<MArgumentException>();
        actThreeArg.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void AddDecisionTableWeb_TwoArgOverload_ShouldRegisterServicesWithDefaultWebOptions()
    {
        ServiceCollection services = new();
        AddLicensedGovernance(services);

        bool configureCalled = false;
        services.AddDecisionTableWeb(_ => configureCalled = true);

        using ServiceProvider provider = services.BuildServiceProvider();
        DecisionTableWebOptions webOptions = provider.GetRequiredService<IOptions<DecisionTableWebOptions>>().Value;
        webOptions.AllowAnonymousRuleStudioInDevelopment.Should().BeFalse();

        provider.GetServices<IAuthorizationHandler>().Should().NotBeEmpty();
        provider.GetServices<IUiEngineManifestContributor>().Should().NotBeEmpty();
        _ = provider.GetRequiredService<IOptions<DecisionTableEngineOptions>>().Value;
        configureCalled.Should().BeTrue();
    }

    [Fact]
    public async Task DevelopmentAuthHandler_NullContext_ShouldThrowMArgumentException()
    {
        IAuthorizationHandler handler = CreateDevAuthHandler(hostEnvironment: null, allowAnonymous: true);

        Func<Task> act = () => handler.HandleAsync(null!);

        await act.Should().ThrowAsync<MArgumentException>();
    }

    [Fact]
    public async Task DevelopmentAuthHandler_WhenHostEnvironmentIsNull_ShouldNotSucceed()
    {
        IAuthorizationHandler handler = CreateDevAuthHandler(hostEnvironment: null, allowAnonymous: true);
        DenyAnonymousAuthorizationRequirement requirement = new();
        Endpoint endpoint = CreateControllerEndpoint(typeof(DecisionTableController));
        AuthorizationHandlerContext context = new([requirement], new ClaimsPrincipal(), endpoint);

        await handler.HandleAsync(context);

        context.HasSucceeded.Should().BeFalse();
    }

    [Fact]
    public async Task DevelopmentAuthHandler_WhenResourceIsUnrecognizedOrNull_ShouldNotSucceed()
    {
        IAuthorizationHandler handler = CreateDevAuthHandler(new StubHostEnvironment(Environments.Development), allowAnonymous: true);

        DenyAnonymousAuthorizationRequirement reqNull = new();
        AuthorizationHandlerContext ctxNull = new([reqNull], new ClaimsPrincipal(), resource: null);
        await handler.HandleAsync(ctxNull);
        ctxNull.HasSucceeded.Should().BeFalse();

        DenyAnonymousAuthorizationRequirement reqOther = new();
        AuthorizationHandlerContext ctxOther = new([reqOther], new ClaimsPrincipal(), resource: "not-an-endpoint");
        await handler.HandleAsync(ctxOther);
        ctxOther.HasSucceeded.Should().BeFalse();
    }

    [Fact]
    public async Task DevelopmentAuthHandler_WhenEndpointHasNoControllerDescriptor_ShouldNotSucceed()
    {
        IAuthorizationHandler handler = CreateDevAuthHandler(new StubHostEnvironment(Environments.Development), allowAnonymous: true);
        DenyAnonymousAuthorizationRequirement requirement = new();
        Endpoint endpointWithoutDescriptor = new(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, "plain");
        AuthorizationHandlerContext context = new([requirement], new ClaimsPrincipal(), endpointWithoutDescriptor);

        await handler.HandleAsync(context);

        context.HasSucceeded.Should().BeFalse();
    }

    [Fact]
    public async Task DevelopmentAuthHandler_WhenEndpointIsDirectEndpointForDecisionTableOrCompatController_ShouldSucceed()
    {
        IAuthorizationHandler handler = CreateDevAuthHandler(new StubHostEnvironment(Environments.Development), allowAnonymous: true);

        // Built-in DecisionTableController via direct Endpoint resource
        DenyAnonymousAuthorizationRequirement req1 = new();
        Endpoint dtEndpoint = CreateControllerEndpoint(typeof(DecisionTableController));
        AuthorizationHandlerContext ctx1 = new([req1], new ClaimsPrincipal(), dtEndpoint);
        await handler.HandleAsync(ctx1);
        ctx1.HasSucceeded.Should().BeTrue();

        // Subclass of DecisionTableCompatControllerBase in external assembly
        DenyAnonymousAuthorizationRequirement req2 = new();
        Endpoint compatEndpoint = CreateControllerEndpoint(typeof(ExternalCompatController));
        AuthorizationHandlerContext ctx2 = new([req2], new ClaimsPrincipal(), compatEndpoint);
        await handler.HandleAsync(ctx2);
        ctx2.HasSucceeded.Should().BeTrue();

        // Unrelated controller in external assembly should NOT succeed
        DenyAnonymousAuthorizationRequirement req3 = new();
        Endpoint unrelatedEndpoint = CreateControllerEndpoint(typeof(UnrelatedDecisionTableHostController));
        AuthorizationHandlerContext ctx3 = new([req3], new ClaimsPrincipal(), unrelatedEndpoint);
        await handler.HandleAsync(ctx3);
        ctx3.HasSucceeded.Should().BeFalse();
    }

    [Fact]
    public async Task DevelopmentAuthHandler_WhenResourceIsAuthorizationFilterContextOrHttpContext_ShouldResolveEndpoint()
    {
        IAuthorizationHandler handler = CreateDevAuthHandler(new StubHostEnvironment(Environments.Development), allowAnonymous: true);
        Endpoint dtEndpoint = CreateControllerEndpoint(typeof(DecisionTableController));

        // AuthorizationFilterContext resource
        DefaultHttpContext filterHttpContext = new();
        filterHttpContext.SetEndpoint(dtEndpoint);
        ActionContext actionContext = new(filterHttpContext, new RouteData(), new ActionDescriptor());
        AuthorizationFilterContext filterContext = new(actionContext, []);

        DenyAnonymousAuthorizationRequirement reqFilter = new();
        AuthorizationHandlerContext ctxFilter = new([reqFilter], new ClaimsPrincipal(), filterContext);
        await handler.HandleAsync(ctxFilter);
        ctxFilter.HasSucceeded.Should().BeTrue();

        // HttpContext resource with null endpoint
        DefaultHttpContext noEndpointHttpContext = new();
        DenyAnonymousAuthorizationRequirement reqNoEp = new();
        AuthorizationHandlerContext ctxNoEp = new([reqNoEp], new ClaimsPrincipal(), noEndpointHttpContext);
        await handler.HandleAsync(ctxNoEp);
        ctxNoEp.HasSucceeded.Should().BeFalse();
    }

    private static IAuthorizationHandler CreateDevAuthHandler(IHostEnvironment? hostEnvironment, bool allowAnonymous)
    {
        ServiceCollection services = new();
        AddLicensedGovernance(services);
        if (hostEnvironment is not null)
        {
            services.AddSingleton(hostEnvironment);
        }

        services.AddDecisionTableWeb(null, opts => opts.AllowAnonymousRuleStudioInDevelopment = allowAnonymous);
        ServiceProvider provider = services.BuildServiceProvider();
        return provider.GetServices<IAuthorizationHandler>()
            .First(x => x.GetType().Name == "DecisionTableWebDevelopmentAuthHandler");
    }

    private static Endpoint CreateControllerEndpoint(Type controllerType)
    {
        ControllerActionDescriptor descriptor = new()
        {
            ControllerTypeInfo = controllerType.GetTypeInfo()
        };
        return new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(descriptor), controllerType.Name);
    }

    private static void AddLicensedGovernance(IServiceCollection services)
    {
        services.AddSingleton(new LicenseState { IsValid = true, Tier = LicenseTier.Licensed });
        services.AddSingleton(new LicenseRuntimeStatus());
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "TestApp";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class ExternalCompatController(IDecisionTableStore store, DecisionTableValidator validator)
        : DecisionTableCompatControllerBase(store, validator);
}
