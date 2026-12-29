using Microsoft.Extensions.DependencyInjection;
using Muonroi.Pdf.Abstractions;

namespace Muonroi.Pdf.Fonts.NotoArabic;

/// <summary>
/// Dependency injection registration extensions for the optional
/// <c>Muonroi.Pdf.Fonts.NotoArabic</c> font pack.
/// </summary>
public static class NotoArabicFontsServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="NotoArabicFontFallbackProvider"/> as an
    /// <see cref="IFontFallbackProvider"/> so Arabic codepoints not covered by a document's
    /// <c>font-family</c> stack fall back to embedded Noto Naskh Arabic. This only adds a
    /// fallback provider: it does not replace the <see cref="IFontResolver"/> or any other
    /// registered fallback provider, and providers merge in registration order.
    /// </summary>
    /// <param name="services">The target <see cref="IServiceCollection"/>.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for fluent chaining.</returns>
    public static IServiceCollection AddNotoArabicFonts(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IFontFallbackProvider, NotoArabicFontFallbackProvider>();
        return services;
    }
}
