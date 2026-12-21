using Muonroi.Core.Abstractions.Interfaces;
using Muonroi.Pdf.Abstractions.Telemetry;

namespace Muonroi.Pdf.Internal.Telemetry;

/// <summary>
/// Telemetry discovery token for the PDF render pipeline. <c>OtelSetup</c> auto-discovers
/// every <see cref="ITelemetryDescriptor"/> via reflection and registers its activity-source and
/// meter names with the OpenTelemetry pipeline. Hosted in <c>Muonroi.Pdf.Extensions.Muonroi</c>
/// so the standalone <c>Muonroi.Pdf</c> core stays free of <c>Muonroi.Core.Abstractions</c>.
/// </summary>
public sealed class PdfTelemetryDescriptor : ITelemetryDescriptor
{
    /// <inheritdoc />
    public IEnumerable<string> ActivitySourceNames => [PdfTelemetryNames.ActivitySourceName];

    /// <inheritdoc />
    public IEnumerable<string> MeterNames => [PdfTelemetryNames.ActivitySourceName];
}
