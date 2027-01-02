using Microsoft.Extensions.DependencyInjection;
using Muonroi.Pdf.Abstractions;

namespace Muonroi.Pdf.Fonts.NotoEmoji;

/// <summary>
/// Dependency injection registration extensions for the optional
/// <c>Muonroi.Pdf.Fonts.NotoEmoji</c> font pack.
/// </summary>
public static class NotoEmojiFontsServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="NotoEmojiFontFallbackProvider"/> as an
    /// <see cref="IFontFallbackProvider"/> so emoji codepoints not covered by a document's
    /// <c>font-family</c> stack fall back to embedded monochrome Noto Emoji. This only adds a
    /// fallback provider: it does not replace the <see cref="IFontResolver"/> or any other
    /// registered fallback provider, and providers merge in registration order.
    /// </summary>
    /// <param name="services">The target <see cref="IServiceCollection"/>.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for fluent chaining.</returns>
    public static IServiceCollection AddNotoEmojiFonts(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IFontFallbackProvider, NotoEmojiFontFallbackProvider>();
        return services;
    }
}
