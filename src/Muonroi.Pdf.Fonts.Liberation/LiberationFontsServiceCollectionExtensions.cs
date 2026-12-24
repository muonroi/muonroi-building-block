using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Muonroi.Pdf.Abstractions;

namespace Muonroi.Pdf.Fonts.Liberation;

/// <summary>
/// Dependency injection registration extensions for the optional <c>Muonroi.Pdf.Fonts.Liberation</c> font pack.
/// </summary>
public static class LiberationFontsServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="LiberationFontResolver"/> as the singleton <see cref="IFontResolver"/>
    /// so <c>Muonroi.Pdf</c> can resolve Liberation Sans, Serif, Mono, and standard CSS font aliases
    /// from the standalone <c>Muonroi.Pdf.Fonts.Liberation</c> package.
    /// </summary>
    /// <param name="services">The target <see cref="IServiceCollection"/>.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for fluent chaining.</returns>
    public static IServiceCollection AddLiberationFonts(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.Replace(ServiceDescriptor.Singleton<IFontResolver>(_ => new LiberationFontResolver()));
        return services;
    }
}
