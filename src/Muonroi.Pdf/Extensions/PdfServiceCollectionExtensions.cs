namespace Muonroi.Pdf.Extensions;

/// <summary>
/// Standalone composition-root entry point for the pure-managed Muonroi PDF engine.
/// Zero third-party dependencies and zero Muonroi ecosystem dependencies — works in any .NET 8+
/// application with standard <c>Microsoft.Extensions.*</c> DI/logging.
/// For Muonroi Building Block hosts requiring <c>Muonroi.Logging</c>, <c>ITenantContext</c>, and
/// <c>OtelSetup</c> discovery, call <c>AddMuonroiPdf(configuration)</c> from
/// <c>Muonroi.Pdf.Extensions.Muonroi</c>.
/// </summary>
public static class PdfServiceCollectionExtensions
{
    /// <summary>
    /// Registers the standalone HTML/CSS → PDF pipeline bound to the <c>"PdfConfigs"</c> section
    /// of <paramref name="configuration"/> with startup validation. Idempotent via <c>TryAdd*</c>.
    /// </summary>
    [RequiresUnreferencedCode("Binding configuration to strongly typed options may require dynamic code.")]
    [RequiresDynamicCode("Binding configuration to strongly typed options may require dynamic code at runtime.")]
    public static IServiceCollection AddPdf(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services
            .AddOptions<PdfConfigs>()
            .BindConfiguration(PdfConfigs.SectionName)
            .Validate(ValidateLimits, "PdfConfigs: all limits must be positive integers")
            .ValidateOnStart();

        RegisterPipelineServices(services);
        return services;
    }

    /// <summary>
    /// Registers the standalone HTML/CSS → PDF pipeline without requiring <see cref="IConfiguration"/>.
    /// Ideal for minimal APIs, background workers, CLI tools, and NativeAOT apps.
    /// </summary>
    public static IServiceCollection AddPdf(this IServiceCollection services, Action<PdfConfigs>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        OptionsBuilder<PdfConfigs> builder = services
            .AddOptions<PdfConfigs>()
            .Validate(ValidateLimits, "PdfConfigs: all limits must be positive integers")
            .ValidateOnStart();

        if (configure is not null)
            builder.Configure(configure);

        RegisterPipelineServices(services);
        return services;
    }

    /// <summary>
    /// Registers a font fallback provider (CJK/Arabic/… faces consulted after the CSS
    /// <c>font-family</c> stack). Call repeatedly to merge several providers; they are
    /// consulted in registration order, after any per-call
    /// <see cref="PdfRenderOptions.FontFallbackProvider"/>.
    /// </summary>
    public static IServiceCollection AddPdfFontFallbackProvider<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>(
        this IServiceCollection services)
        where TProvider : class, IFontFallbackProvider
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IFontFallbackProvider, TProvider>();
        return services;
    }

    /// <inheritdoc cref="AddPdfFontFallbackProvider{TProvider}(IServiceCollection)"/>
    public static IServiceCollection AddPdfFontFallbackProvider(
        this IServiceCollection services, IFontFallbackProvider provider)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(provider);
        services.AddSingleton(provider);
        return services;
    }

    private static void RegisterPipelineServices(IServiceCollection services)
    {
        services.AddLogging();

        services.TryAddSingleton<IPdfTenantResolver>(NullPdfTenantResolver.Instance);
        services.TryAddSingleton<IFontResolver, DefaultFontResolver>();
        services.TryAddSingleton<IHtmlParser, OwnedHtmlParser>();
        services.TryAddSingleton<ICssCascadeEngine, OwnedCssCascadeEngine>();
        services.TryAddSingleton<IPdfCssPolicy, LegacyPrintPolicy>();
        services.TryAddSingleton<IImageDecoder, PureImageDecoder>();
        services.TryAddSingleton<IResourceResolver, ThrowingResourceResolver>();
        services.TryAddSingleton<IPdfWriter, OwnedPdfWriter>();
        services.TryAddSingleton<IMPdfService, MPdfService>();
        services.TryAddSingleton<Export.IDocumentExporter>(
            _ => new Internal.Export.HtmlDocumentExporter());
    }

    private static bool ValidateLimits(PdfConfigs cfg) =>
        cfg.Limits.MaxHtmlBytes > 0 &&
        cfg.Limits.MaxDomDepth > 0 &&
        cfg.Limits.MaxElementCount > 0 &&
        cfg.Limits.MaxImagePixels > 0 &&
        cfg.Limits.MaxPages > 0 &&
        cfg.Limits.MaxRenderDurationMs > 0 &&
        cfg.Limits.MaxFontFiles > 0;
}
