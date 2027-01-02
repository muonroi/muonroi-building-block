using Microsoft.Extensions.DependencyInjection;
using Muonroi.Pdf.Abstractions;

namespace Muonroi.Pdf.Fonts.NotoCjk;

/// <summary>
/// Dependency injection registration extensions for the optional
/// <c>Muonroi.Pdf.Fonts.NotoCjk</c> font pack.
/// </summary>
public static class NotoCjkFontsServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="NotoCjkFontFallbackProvider"/> as an
    /// <see cref="IFontFallbackProvider"/> so CJK codepoints not covered by a document's
    /// <c>font-family</c> stack fall back to embedded Noto Sans SC. This only adds a
    /// fallback provider: it does not replace the <see cref="IFontResolver"/> or any other
    /// registered fallback provider, and providers merge in registration order.
    /// </summary>
    /// <param name="services">The target <see cref="IServiceCollection"/>.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for fluent chaining.</returns>
    public static IServiceCollection AddNotoCjkFonts(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IFontFallbackProvider, NotoCjkFontFallbackProvider>();
        return services;
    }
}
