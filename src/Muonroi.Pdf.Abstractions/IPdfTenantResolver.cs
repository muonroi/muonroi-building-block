namespace Muonroi.Pdf.Abstractions;

/// <summary>
/// Optional ambient tenant identifier seam for telemetry tagging during PDF rendering.
/// Standalone consumers default to <see cref="NullPdfTenantResolver"/>; Muonroi ecosystem
/// hosts wire <c>Muonroi.Pdf.Extensions.Muonroi</c> to bridge <c>ITenantContext</c>.
/// </summary>
public interface IPdfTenantResolver
{
    /// <summary>Returns the active tenant identifier, or <see langword="null"/> when unscoped.</summary>
    string? GetTenantId();
}

/// <summary>Default no-op <see cref="IPdfTenantResolver"/> returning <see langword="null"/>.</summary>
public sealed class NullPdfTenantResolver : IPdfTenantResolver
{
    /// <summary>Shared singleton instance.</summary>
    public static readonly NullPdfTenantResolver Instance = new();

    /// <inheritdoc />
    public string? GetTenantId() => null;
}
