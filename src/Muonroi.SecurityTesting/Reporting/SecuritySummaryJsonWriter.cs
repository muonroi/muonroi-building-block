using System.Text.Json.Serialization;

namespace Muonroi.SecurityTesting.Reporting;

/// <summary>
/// Exports the canonical, privacy-redacted developer-ready JSON summary (<c>summary.json</c>) directly from an
/// <see cref="MSecurityAuditReport"/> so consumer harnesses never drop canonical fields such as
/// <c>Category</c>, <c>IsDevViewIncluded</c>, <c>DevViewExclusionReason</c>, <c>AffectedEndpoints</c>,
/// <c>AffectedPersonas</c>, or <c>Coverage.Disclosure</c>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class SecuritySummaryJsonWriter
{
    private const string SchemaVersionValue = "1.0";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ILogger<SecuritySummaryJsonWriter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecuritySummaryJsonWriter"/> class.
    /// </summary>
    /// <param name="logger">Optional structured logger.</param>
    public SecuritySummaryJsonWriter(ILogger<SecuritySummaryJsonWriter>? logger = null)
    {
        _logger = logger ?? NullLogger<SecuritySummaryJsonWriter>.Instance;
    }

    /// <summary>
    /// Serializes <paramref name="report"/> to canonical, privacy-redacted summary JSON.
    /// </summary>
    /// <param name="report">The consolidated security audit report.</param>
    /// <returns>Formatted canonical JSON text.</returns>
    public string Serialize(MSecurityAuditReport report) =>
        Serialize(report, userNameOverride: null, machineNameOverride: null, userProfileOverride: null);

    internal string Serialize(
        MSecurityAuditReport report,
        string? userNameOverride,
        string? machineNameOverride,
        string? userProfileOverride = null)
    {
        ArgumentNullException.ThrowIfNull(report);

        MApiSecurityGraph graph = report.Graph ?? new MApiSecurityGraph();
        MSecurityCoverageAxisReport coverage = report.Coverage ?? new MSecurityCoverageAxisReport();
        IReadOnlyList<MSecurityFinding> findings = report.Findings ?? [];

        if (coverage.Disclosure is null)
        {
            DevReadyReportReconciler.PopulateDisclosureAndCategoryCounts(coverage, graph, findings);
        }

        List<CanonicalSummaryFinding> allCanonical = findings.Select(MapFinding).ToList();
        List<CanonicalSummaryFinding> devView = allCanonical.Where(static f => f.IsDevViewIncluded).ToList();

        CanonicalSummaryDocument doc = new()
        {
            SchemaVersion = SchemaVersionValue,
            ApplicationName = graph.ApplicationName,
            GeneratedAtUtc = graph.GeneratedAtUtc,
            HasBlockingFailures = report.HasBlockingFailures,
            MinimumBlockingSeverity = report.MinimumBlockingSeverity.ToString(),
            EvidencePackSha256 = report.EvidencePackSha256,
            StartupReadinessStatus = report.StartupReadinessStatus,
            OutboundIsolationVerified = report.OutboundIsolationVerified,
            OutboundIsolationStatus = report.OutboundIsolationStatus,
            EnvironmentHealthGaps = report.EnvironmentHealthGaps ?? [],
            RuntimeProvenance = report.RuntimeProvenance ?? [],
            TotalFindingsCount = allCanonical.Count,
            DevViewFindingsCount = devView.Count,
            ExcludedFindingsCount = allCanonical.Count - devView.Count,
            Coverage = coverage,
            DevViewFindings = devView,
            Findings = allCanonical,
            OracleVerifications = report.OracleVerifications ?? []
        };

        string rawJson = JsonSerializer.Serialize(doc, JsonOptions);
        return ArtifactPrivacyRedactor.Redact(rawJson, userNameOverride, machineNameOverride, userProfileOverride, _logger);
    }

    /// <summary>
    /// Serializes <paramref name="report"/> and writes the canonical summary JSON to <paramref name="outputPath"/>.
    /// </summary>
    /// <param name="report">The consolidated security audit report.</param>
    /// <param name="outputPath">Target file path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task WriteToFileAsync(
        MSecurityAuditReport report,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        string fullPath = Path.GetFullPath(outputPath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = Serialize(report);
        await File.WriteAllTextAsync(fullPath, json, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "[SecuritySummaryJsonWriter] Exported canonical summary JSON ({DevViewCount} dev-view / {TotalCount} total findings) to {OutputPath}.",
            report.Findings.Count(static f => f.IsDevViewIncluded),
            report.Findings.Count,
            fullPath);
    }

    /// <summary>
    /// Derives a collision-free sibling <c>*.summary.json</c> path from a configured SARIF or HTML output path.
    /// </summary>
    internal static string? DeriveDefaultSummaryOutputPath(string? sarifOutputPath, string? htmlOutputPath)
    {
        string? anchor = !string.IsNullOrWhiteSpace(sarifOutputPath)
            ? sarifOutputPath
            : htmlOutputPath;
        if (string.IsNullOrWhiteSpace(anchor))
        {
            return null;
        }

        string fullAnchor = Path.GetFullPath(anchor);
        string? dir = Path.GetDirectoryName(fullAnchor);
        string fileName = Path.GetFileName(fullAnchor);
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        string stem = fileName;
        string[] knownSuffixes = [".sarif.json", ".sarif", ".report.html", ".html", ".htm", ".json"];
        foreach (string suffix in knownSuffixes)
        {
            if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && stem.Length > suffix.Length)
            {
                stem = stem[..^suffix.Length];
                break;
            }
        }

        return Path.Combine(dir, $"{stem}.summary.json");
    }

    private static CanonicalSummaryFinding MapFinding(MSecurityFinding finding) => new()
    {
        RuleId = finding.RuleId,
        Severity = finding.Severity.ToString(),
        Category = finding.Category.ToString(),
        IsDevViewIncluded = finding.IsDevViewIncluded,
        DevViewExclusionReason = finding.DevViewExclusionReason,
        EndpointId = finding.EndpointId,
        AffectedEndpoints = finding.AffectedEndpoints ?? [],
        AffectedPersonas = finding.AffectedPersonas ?? [],
        LocationType = finding.LocationType,
        LocationMember = finding.LocationMember,
        OwaspApiCategory = finding.OwaspApiCategory,
        OwaspTop10Category = finding.OwaspTop10Category,
        CweId = finding.CweId,
        IsRuntimeFinding = finding.IsRuntimeFinding,
        IsSuppressedByBaseline = finding.IsSuppressedByBaseline,
        IsBehavioralVerified = finding.IsBehavioralVerified,
        Message = finding.Message,
        Evidence = finding.Evidence
    };

    private sealed class CanonicalSummaryDocument
    {
        public string SchemaVersion { get; init; } = SchemaVersionValue;
        public string ApplicationName { get; init; } = string.Empty;
        public DateTimeOffset GeneratedAtUtc { get; init; }
        public bool HasBlockingFailures { get; init; }
        public string MinimumBlockingSeverity { get; init; } = string.Empty;
        public string? EvidencePackSha256 { get; init; }
        public string? StartupReadinessStatus { get; init; }
        public bool OutboundIsolationVerified { get; init; }
        public string OutboundIsolationStatus { get; init; } = string.Empty;
        public IReadOnlyList<string> EnvironmentHealthGaps { get; init; } = [];
        public IReadOnlyList<SecurityRuntimeAssemblyProvenance> RuntimeProvenance { get; init; } = [];
        public int TotalFindingsCount { get; init; }
        public int DevViewFindingsCount { get; init; }
        public int ExcludedFindingsCount { get; init; }
        public MSecurityCoverageAxisReport Coverage { get; init; } = new();
        public IReadOnlyList<CanonicalSummaryFinding> DevViewFindings { get; init; } = [];
        public IReadOnlyList<CanonicalSummaryFinding> Findings { get; init; } = [];
        public IReadOnlyList<SecurityOracleVerificationRecord> OracleVerifications { get; init; } = [];
    }

    private sealed class CanonicalSummaryFinding
    {
        public string RuleId { get; init; } = string.Empty;
        public string Severity { get; init; } = string.Empty;
        public string Category { get; init; } = string.Empty;
        public bool IsDevViewIncluded { get; init; }
        public string? DevViewExclusionReason { get; init; }
        public string EndpointId { get; init; } = string.Empty;
        public IReadOnlyList<string> AffectedEndpoints { get; init; } = [];
        public IReadOnlyList<string> AffectedPersonas { get; init; } = [];
        public string? LocationType { get; init; }
        public string? LocationMember { get; init; }
        public string OwaspApiCategory { get; init; } = string.Empty;
        public string OwaspTop10Category { get; init; } = string.Empty;
        public string CweId { get; init; } = string.Empty;
        public bool IsRuntimeFinding { get; init; }
        public bool IsSuppressedByBaseline { get; init; }
        public bool IsBehavioralVerified { get; init; }
        public string Message { get; init; } = string.Empty;
        public string? Evidence { get; init; }
    }
}
