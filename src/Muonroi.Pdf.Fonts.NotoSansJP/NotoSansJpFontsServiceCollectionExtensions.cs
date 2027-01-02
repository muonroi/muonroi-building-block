using Microsoft.Extensions.DependencyInjection;
using Muonroi.Pdf.Abstractions;

namespace Muonroi.Pdf.Fonts.NotoSansJP;

/// <summary>
/// Dependency injection registration extensions for the optional
/// <c>Muonroi.Pdf.Fonts.NotoSansJP</c> font pack.
/// </summary>
public static class NotoSansJpFontsServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="NotoSansJpFontFallbackProvider"/> as an
    /// <see cref="IFontFallbackProvider"/> so codepoints not covered by a document's
    /// <c>font-family</c> stack fall back to embedded Noto Sans JP. This only adds a
    /// fallback provider: it does not replace the <see cref="IFontResolver"/> or any other
    /// registered fallback provider, and providers merge in registration order.
    /// </summary>
    /// <param name="services">The target <see cref="IServiceCollection"/>.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for fluent chaining.</returns>
    public static IServiceCollection AddNotoSansJpFonts(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IFontFallbackProvider, NotoSansJpFontFallbackProvider>();
        return services;
    }
}
