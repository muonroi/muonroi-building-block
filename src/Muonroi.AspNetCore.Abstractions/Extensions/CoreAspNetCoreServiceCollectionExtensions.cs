using Muonroi.Core.Abstractions.Ecosystem;

namespace Muonroi.AspNetCore.Abstractions.Extensions;

/// <summary>
/// ASP.NET Core wiring that <c>Muonroi.Core</c>'s <c>AddCoreServices()</c>
/// registered before the core-purity split. Web hosts that called only
/// <c>AddCoreServices()</c> should now also call
/// <see cref="AddMuonroiCoreAspNetCore"/> (hosts using
/// <c>Muonroi.AspNetCore</c>'s <c>AddInfrastructure()</c> / <c>AddApplication()</c>
/// already get this wiring).
/// </summary>
public static class CoreAspNetCoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers the HTTP context accessor, ProblemDetails services and the
    /// ecosystem startup-capability log.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>The same <see cref="IServiceCollection"/> instance.</returns>
    public static IServiceCollection AddMuonroiCoreAspNetCore(this IServiceCollection services)
    {
        MGuard.NotNull(services);
        _ = services.AddHttpContextAccessor();
        _ = services.AddProblemDetails();
        _ = services.AddEcosystemStartupLog();
        return services;
    }
}
