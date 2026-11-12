using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Muonroi.RuleEngine.CEP.Controllers;

namespace Muonroi.RuleEngine.CEP;

internal sealed class CepDevelopmentAuthHandler(
    IOptions<CepOptions> options,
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
        if (controllerType != typeof(CepController))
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
