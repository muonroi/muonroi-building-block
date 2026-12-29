namespace Muonroi.Pdf.Enterprise.Registry;

/// <summary>
/// Configuration for <see cref="HttpPdfTemplateRegistry"/> and the
/// <c>AddPdfEnterprise</c> registration.
/// </summary>
public sealed class PdfTemplateRegistryOptions
{
    /// <summary>The named <see cref="HttpClient"/> the registry resolves from the factory.</summary>
    public const string HttpClientName = "PdfTemplateRegistry";

    /// <summary>
    /// Base address of the template registry (control plane). When set,
    /// <c>AddPdfEnterprise</c> registers the named HttpClient with this address;
    /// when null, the host must register the named client itself.
    /// </summary>
    public Uri? BaseAddress { get; set; }

    /// <summary>Per-request timeout for the named HttpClient. Default 30s.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Optional bearer-token factory invoked per request when the registry endpoint
    /// requires auth. Returns <see langword="null"/> to send no Authorization header.
    /// </summary>
    public Func<CancellationToken, Task<string?>>? AccessTokenFactory { get; set; }

    /// <summary>Maximum accepted template content size in bytes. Default 10 MiB.</summary>
    public int MaxContentBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>
    /// How long a resolved template version is cached in memory. Versioned content
    /// is immutable, so this mainly bounds memory; "latest" lookups are not cached.
    /// Set to <see cref="TimeSpan.Zero"/> to disable caching. Default 10 minutes.
    /// </summary>
    public TimeSpan CacheTtl { get; set; } = TimeSpan.FromMinutes(10);
}

/// <summary>Options for <c>AddPdfEnterprise</c>.</summary>
public sealed class PdfEnterpriseOptions
{
    /// <summary>Template registry configuration.</summary>
    public PdfTemplateRegistryOptions Registry { get; set; } = new();

    /// <summary>
    /// When true, a host-registered <see cref="IFeatureGate"/> is kept instead of
    /// being replaced by the license-backed gate. Default false: the real gate wins,
    /// so a stray AlwaysAllow registration cannot silently disable licensing.
    /// </summary>
    public bool AllowGateOverride { get; set; }
}

/// <summary>
/// Thrown when the template registry returns an error or a malformed payload.
/// Distinct from "not found" (which returns null) and from
/// <see cref="FeatureNotLicensedException"/> (license gate).
/// </summary>
#pragma warning disable MSTD0001 // Public contract exception; callers catch without a Governance dependency.
public sealed class PdfTemplateRegistryException : Exception
{
    /// <summary>Creates the exception.</summary>
    public PdfTemplateRegistryException(string message, HttpStatusCode? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }

    /// <summary>HTTP status returned by the registry, when applicable.</summary>
    public HttpStatusCode? StatusCode { get; }
}
#pragma warning restore MSTD0001
