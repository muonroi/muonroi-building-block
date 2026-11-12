using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Muonroi.RuleEngine.Runtime.Web.Controllers;

namespace Muonroi.RuleEngine.Runtime.Web;

internal sealed class RuleEngineRuntimeWebDevelopmentAuthHandler(
    IOptions<RuleEngineRuntimeWebOptions> options,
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
        if (controllerType is null || !IsRuleStudioRuntimeController(controllerType))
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

    private static bool IsRuleStudioRuntimeController(Type controllerType)
    {
        return controllerType.Assembly == typeof(RuleEngineRuntimeWebExtensions).Assembly ||
               typeof(MRuleFlowExecuteController).IsAssignableFrom(controllerType);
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
