using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.Guards;
using Muonroi.RuleEngine.DecisionTable.Web.Controllers;

namespace Muonroi.RuleEngine.DecisionTable.Web;

internal sealed class DecisionTableWebDevelopmentAuthHandler(
    IOptions<DecisionTableWebOptions> options,
    IHostEnvironment? hostEnvironment = null) : IAuthorizationHandler
{
    public Task HandleAsync(AuthorizationHandlerContext context)
    {
        MGuard.NotNull(context);

        if (hostEnvironment?.IsDevelopment() != true ||
            !options.Value.AllowAnonymousRuleStudioInDevelopment)
        {
            return Task.CompletedTask;
        }

        Endpoint? endpoint = ResolveEndpoint(context.Resource);
        ControllerActionDescriptor? descriptor = endpoint?.Metadata.GetMetadata<ControllerActionDescriptor>();
        Type? controllerType = descriptor?.ControllerTypeInfo.AsType();
        if (controllerType is null || !IsDecisionTableController(controllerType))
        {
            return Task.CompletedTask;
        }

        foreach (DenyAnonymousAuthorizationRequirement requirement in context.PendingRequirements
                     .OfType<DenyAnonymousAuthorizationRequirement>()
                     .ToList())
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }

    private static bool IsDecisionTableController(Type controllerType)
    {
        return controllerType.Assembly == typeof(DecisionTableWebExtensions).Assembly ||
               typeof(DecisionTableCompatControllerBase).IsAssignableFrom(controllerType);
    }

    private static Endpoint? ResolveEndpoint(object? resource)
    {
        return resource switch
        {
            HttpContext httpContext => httpContext.GetEndpoint(),
            Endpoint endpoint => endpoint,
            AuthorizationFilterContext filterContext => filterContext.HttpContext.GetEndpoint(),
            _ => null
        };
    }
}
