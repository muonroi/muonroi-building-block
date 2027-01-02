using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Compliance;

/// <summary>
/// Represents a single hash-chained finding record inside a <see cref="SecurityComplianceEvidencePack"/>.
/// </summary>
public sealed class SecurityComplianceFindingRecord
{
    /// <summary>Gets or sets the 1-based monotonic sequence number inside the pack.</summary>
    public int Sequence { get; set; }

    /// <summary>Gets or sets the UTC timestamp when the record was sealed.</summary>
    public DateTimeOffset RecordedAtUtc { get; set; }

    /// <summary>Gets or sets the rule identifier (for example <c>MSEC103</c>).</summary>
    public string RuleId { get; set; } = string.Empty;

    /// <summary>Gets or sets the finding severity.</summary>
    public string Severity { get; set; } = string.Empty;

    /// <summary>Gets or sets the OWASP API Security Top 10:2023 category.</summary>
    public string OwaspApiCategory { get; set; } = string.Empty;

    /// <summary>Gets or sets the OWASP Top 10:2025 category.</summary>
    public string OwaspTop10Category { get; set; } = string.Empty;

    /// <summary>Gets or sets the CWE identifier.</summary>
    public string CweId { get; set; } = string.Empty;

    /// <summary>Gets or sets the audited endpoint identifier.</summary>
    public string EndpointId { get; set; } = string.Empty;

    /// <summary>Gets or sets the location type name, if known.</summary>
    public string? LocationType { get; set; }

    /// <summary>Gets or sets the location member name, if known.</summary>
    public string? LocationMember { get; set; }

    /// <summary>Gets or sets the finding diagnostic message.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Gets or sets the runtime or static evidence text.</summary>
    public string? Evidence { get; set; }

    /// <summary>Gets or sets a value indicating whether the finding was proven at runtime.</summary>
    public bool IsRuntimeFinding { get; set; }

    /// <summary>Gets or sets the SHA-256 hex digest of the canonical finding payload.</summary>
    public string PayloadSha256 { get; set; } = string.Empty;

    /// <summary>Gets or sets the previous record's <see cref="RecordHash"/>, or <c>GENESIS</c> for sequence 1.</summary>
    public string PreviousHash { get; set; } = SecurityComplianceEvidenceExporter.GenesisHash;

    /// <summary>Gets or sets the chained SHA-256 hex digest linking this record to <see cref="PreviousHash"/>.</summary>
    public string RecordHash { get; set; } = string.Empty;
}

/// <summary>
/// Tamper-evident SHA-256 hash-chained security compliance evidence pack written by <see cref="SecurityComplianceEvidenceExporter"/>.
/// </summary>
public sealed class SecurityComplianceEvidencePack
{
    /// <summary>Gets or sets the evidence pack schema version (<c>1</c> = pre-Wave 16 legacy digest, <c>2</c> = Wave 16+ full probe metrics digest).</summary>
    public int SchemaVersion { get; set; } = SecurityComplianceEvidenceExporter.CurrentSchemaVersion;

    /// <summary>Gets or sets the unique evidence pack identifier.</summary>
    public string PackId { get; set; } = string.Empty;

    /// <summary>Gets or sets the scanned application name.</summary>
    public string ApplicationName { get; set; } = string.Empty;

    /// <summary>Gets or sets the UTC timestamp when the evidence pack was generated.</summary>
    public DateTimeOffset GeneratedAtUtc { get; set; }

    /// <summary>Gets or sets the genesis anchor constant (<c>GENESIS</c>).</summary>
    public string GenesisHash { get; set; } = SecurityComplianceEvidenceExporter.GenesisHash;

    /// <summary>Gets or sets the number of discovered endpoints in the API security graph.</summary>
    public int TotalEndpoints { get; set; }

    /// <summary>Gets or sets the number of persona probes executed.</summary>
    public int PersonaProbesExecuted { get; set; }

    /// <summary>Gets or sets the number of IAST probes executed.</summary>
    public int IastProbesExecuted { get; set; }

    /// <summary>Gets or sets the number of business-logic attack scenario probes executed.</summary>
    public int BusinessLogicProbesExecuted { get; set; }

    /// <summary>Gets or sets the number of validation boundary HTTP mutations executed.</summary>
    public int BoundaryMutationsExecuted { get; set; }

    /// <summary>Gets or sets the SHA-256 digest of the scanned <see cref="MApiSecurityGraph"/>.</summary>
    public string ApiGraphSha256 { get; set; } = string.Empty;

    /// <summary>Gets or sets the final <see cref="SecurityComplianceFindingRecord.RecordHash"/> in the chain, or <c>GENESIS</c> when zero findings exist.</summary>
    public string ChainHeadHash { get; set; } = SecurityComplianceEvidenceExporter.GenesisHash;

    /// <summary>Gets or sets the root SHA-256 hex digest covering pack metadata, <see cref="ApiGraphSha256"/>, <see cref="ChainHeadHash"/>, and all record hashes.</summary>
    public string PackSha256 { get; set; } = string.Empty;

    /// <summary>Gets or sets the ordered hash-chained finding records.</summary>
    public List<SecurityComplianceFindingRecord> Records { get; set; } = [];
}

/// <summary>
/// Result returned after exporting a tamper-evident security compliance evidence pack.
/// </summary>
/// <param name="EvidencePackFilePath">Absolute path to the written JSON evidence pack.</param>
/// <param name="EvidencePackSha256">Root SHA-256 hex digest (<see cref="SecurityComplianceEvidencePack.PackSha256"/>).</param>
/// <param name="Pack">The in-memory evidence pack document.</param>
public sealed record SecurityComplianceExportResult(
    string EvidencePackFilePath,
    string EvidencePackSha256,
    SecurityComplianceEvidencePack Pack);

/// <summary>
/// Exports tamper-evident SHA-256 hash-chained security audit evidence packs (<c>evidence-pack-security-{timestamp}.json</c>)
/// compatible with <c>LicenseConfigs.Compliance</c> and <c>IMComplianceExportService</c>.
/// </summary>
public sealed class SecurityComplianceEvidenceExporter
{
    /// <summary>Canonical genesis hash anchor starting every security compliance chain.</summary>
    public const string GenesisHash = "GENESIS";

    /// <summary>Current evidence pack schema version written by <see cref="ExportAsync(MApiSecurityGraph, IReadOnlyList{MSecurityFinding}, int, int, CancellationToken)"/>.</summary>
    public const int CurrentSchemaVersion = 2;

    internal static string DefaultTempEvidenceDirectory =>
        Path.Combine(Path.GetTempPath(), "muonroi-security-testing", "evidence-packs");

    private static readonly JsonSerializerOptions CanonicalJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    private readonly IOptions<EnterpriseSecurityAuditOptions> _options;
    private readonly object? _licenseConfigs;
    private readonly object? _complianceExportService;
    private readonly IServiceProvider? _serviceProvider;
    private readonly IHostEnvironment? _hostEnvironment;
    private readonly ILogger<SecurityComplianceEvidenceExporter>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityComplianceEvidenceExporter"/> class.
    /// </summary>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="licenseConfigs">Optional license and compliance configuration (<c>SecurityLicenseConfigs</c> or host <c>LicenseConfigs</c>).</param>
    /// <param name="complianceExportService">Optional host compliance export service (<c>IMComplianceExportService</c>) invoked dynamically.</param>
    /// <param name="hostEnvironment">Optional host environment used to resolve relative compliance paths.</param>
    /// <param name="logger">Optional structured logger.</param>
    /// <param name="serviceProvider">Optional service provider used to resolve an optional host compliance export service dynamically when <paramref name="complianceExportService"/> is null.</param>
    public SecurityComplianceEvidenceExporter(
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        object? licenseConfigs = null,
        object? complianceExportService = null,
        IHostEnvironment? hostEnvironment = null,
        ILogger<SecurityComplianceEvidenceExporter>? logger = null,
        IServiceProvider? serviceProvider = null)
    {
        _options = options ?? Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions());
        _licenseConfigs = licenseConfigs;
        _complianceExportService = complianceExportService;
        _serviceProvider = serviceProvider;
        _hostEnvironment = hostEnvironment;
        _logger = logger;
    }

    /// <summary>
    /// Writes a SHA-256 hash-chained JSON security evidence pack to disk and returns its path and root SHA-256 digest.
    /// </summary>
    /// <param name="graph">The scanned API security graph.</param>
    /// <param name="findings">All findings produced during the audit run.</param>
    /// <param name="personaProbesExecuted">Count of persona probes executed.</param>
    /// <param name="iastProbesExecuted">Count of IAST sink probes executed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The <see cref="SecurityComplianceExportResult"/> containing file path and SHA-256 digest.</returns>
    public Task<SecurityComplianceExportResult> ExportAsync(
        MApiSecurityGraph graph,
        IReadOnlyList<MSecurityFinding> findings,
        int personaProbesExecuted,
        int iastProbesExecuted,
        CancellationToken cancellationToken = default) =>
        ExportAsync(
            graph,
            findings,
            personaProbesExecuted,
            iastProbesExecuted,
            businessLogicProbesExecuted: 0,
            boundaryMutationsExecuted: 0,
            graphSha256Override: null,
            targetFilePath: null,
            outputDirectoryOverride: null,
            cancellationToken: cancellationToken);

    /// <summary>
    /// Writes a SHA-256 hash-chained JSON security evidence pack to disk with full consolidated probe metrics,
    /// optional finalized graph digest, and optional target file path overwrite for post-consolidation finalization.
    /// </summary>
    /// <param name="graph">The finalized API security graph.</param>
    /// <param name="findings">All consolidated unsuppressed findings produced across OSS, Enterprise, and simulation stages.</param>
    /// <param name="personaProbesExecuted">Total count of persona probes executed.</param>
    /// <param name="iastProbesExecuted">Total count of IAST sink probes executed.</param>
    /// <param name="businessLogicProbesExecuted">Total count of business-logic attack scenario probes executed.</param>
    /// <param name="boundaryMutationsExecuted">Total count of validation boundary HTTP mutations executed.</param>
    /// <param name="graphSha256Override">Optional precomputed canonical SHA-256 digest of the finalized <paramref name="graph"/>.</param>
    /// <param name="targetFilePath">Optional existing evidence pack file path to overwrite in place; when null or blank a new timestamped file is created.</param>
    /// <param name="outputDirectoryOverride">Optional audit output directory used when <see cref="EnterpriseSecurityAuditOptions.EvidenceOutputDirectory"/> is not explicitly configured.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The <see cref="SecurityComplianceExportResult"/> containing file path and SHA-256 digest.</returns>
    public async Task<SecurityComplianceExportResult> ExportAsync(
        MApiSecurityGraph graph,
        IReadOnlyList<MSecurityFinding> findings,
        int personaProbesExecuted,
        int iastProbesExecuted,
        int businessLogicProbesExecuted,
        int boundaryMutationsExecuted,
        string? graphSha256Override = null,
        string? targetFilePath = null,
        string? outputDirectoryOverride = null,
        CancellationToken cancellationToken = default)
    {
        SecurityGuard.NotNull(graph);
        SecurityGuard.NotNull(findings);

        if (string.IsNullOrWhiteSpace(targetFilePath))
        {
            await Muonroi.SecurityTesting.Enterprise.Iast.EnterpriseDynamicSpyBridge
                .TryRunAuxiliaryGovernanceExportAsync(_complianceExportService, _serviceProvider, _logger, cancellationToken)
                .ConfigureAwait(false);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string packId = $"secpack_{Guid.NewGuid().ToString("N")[..12]}";
        string apiGraphSha256 = !string.IsNullOrWhiteSpace(graphSha256Override)
            ? graphSha256Override.Trim()
            : ComputeSha256Hex(JsonSerializer.Serialize(graph, CanonicalJsonOptions));

        List<SecurityComplianceFindingRecord> chainedRecords = [];
        string previousHash = GenesisHash;
        int sequence = 0;

        foreach (MSecurityFinding finding in findings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sequence++;

            // DR-6: Redact local user/machine identifiers BEFORE hashing so privacy holds and SHA-256 chain verifies.
            SecurityComplianceFindingRecord record = new()
            {
                Sequence = sequence,
                RecordedAtUtc = now,
                RuleId = finding.RuleId,
                Severity = finding.Severity.ToString(),
                OwaspApiCategory = finding.OwaspApiCategory,
                OwaspTop10Category = finding.OwaspTop10Category,
                CweId = finding.CweId,
                EndpointId = Muonroi.SecurityTesting.Reporting.ArtifactPrivacyRedactor.Redact(finding.EndpointId),
                LocationType = finding.LocationType is not null
                    ? Muonroi.SecurityTesting.Reporting.ArtifactPrivacyRedactor.Redact(finding.LocationType)
                    : null,
                LocationMember = finding.LocationMember is not null
                    ? Muonroi.SecurityTesting.Reporting.ArtifactPrivacyRedactor.Redact(finding.LocationMember)
                    : null,
                Message = Muonroi.SecurityTesting.Reporting.ArtifactPrivacyRedactor.Redact(finding.Message),
                Evidence = finding.Evidence is not null
                    ? Muonroi.SecurityTesting.Reporting.ArtifactPrivacyRedactor.Redact(finding.Evidence)
                    : null,
                IsRuntimeFinding = finding.IsRuntimeFinding,
                PreviousHash = previousHash
            };

            record.PayloadSha256 = ComputeFindingPayloadSha256(record);
            record.RecordHash = ComputeRecordHash(record);
            previousHash = record.RecordHash;
            chainedRecords.Add(record);
        }

        string safeAppName = string.IsNullOrWhiteSpace(graph.ApplicationName)
            ? "MuonroiApplication"
            : Muonroi.SecurityTesting.Reporting.ArtifactPrivacyRedactor.Redact(graph.ApplicationName);

        SecurityComplianceEvidencePack pack = new()
        {
            SchemaVersion = CurrentSchemaVersion,
            PackId = packId,
            ApplicationName = safeAppName,
            GeneratedAtUtc = now,
            GenesisHash = GenesisHash,
            TotalEndpoints = graph.Endpoints.Count,
            PersonaProbesExecuted = personaProbesExecuted,
            IastProbesExecuted = iastProbesExecuted,
            BusinessLogicProbesExecuted = businessLogicProbesExecuted,
            BoundaryMutationsExecuted = boundaryMutationsExecuted,
            ApiGraphSha256 = apiGraphSha256,
            ChainHeadHash = previousHash,
            Records = chainedRecords
        };

        pack.PackSha256 = ComputePackSha256V2(pack);

        string fullPath;
        if (!string.IsNullOrWhiteSpace(targetFilePath))
        {
            fullPath = Path.GetFullPath(targetFilePath);
            string? targetDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(targetDir))
            {
                Directory.CreateDirectory(targetDir);
            }
        }
        else
        {
            string directory = ResolveEvidenceDirectory(outputDirectoryOverride);
            Directory.CreateDirectory(directory);

            string fileName = $"evidence-pack-security-{now:yyyyMMdd-HHmmss}-{packId}.json";
            fullPath = Path.GetFullPath(Path.Combine(directory, fileName));
        }

        string formattedJson = JsonSerializer.Serialize(pack, IndentedJsonOptions);
        await File.WriteAllTextAsync(fullPath, formattedJson, Encoding.UTF8, cancellationToken);

        return new SecurityComplianceExportResult(fullPath, pack.PackSha256, pack);
    }

    /// <summary>
    /// Verifies the cryptographic SHA-256 hash chain and root <c>PackSha256</c> of a persisted security evidence pack file,
    /// supporting both schema v1 (pre-Wave 16 legacy packs) and schema v2 (Wave 16+ packs).
    /// </summary>
    /// <param name="evidencePackFilePath">Path to the persisted JSON evidence pack.</param>
    /// <param name="errorMessage">Populated with the first integrity error when verification fails; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when every link from <c>GENESIS</c> through <c>PackSha256</c> is intact; otherwise <see langword="false"/>.</returns>
    public static bool VerifyEvidencePack(string evidencePackFilePath, out string? errorMessage)
    {
        SecurityGuard.NotEmpty(evidencePackFilePath);
        if (!File.Exists(evidencePackFilePath))
        {
            errorMessage = $"Evidence pack file does not exist: {evidencePackFilePath}";
            return false;
        }

        string json = File.ReadAllText(evidencePackFilePath, Encoding.UTF8);
        bool hasExplicitSchemaVersion = false;
        SecurityComplianceEvidencePack? pack;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "schemaVersion", StringComparison.OrdinalIgnoreCase))
                    {
                        hasExplicitSchemaVersion = true;
                        break;
                    }
                }
            }

            pack = JsonSerializer.Deserialize<SecurityComplianceEvidencePack>(json, CanonicalJsonOptions);
        }
        catch (JsonException ex)
        {
            errorMessage = $"Evidence pack JSON is malformed: {ex.Message}";
            return false;
        }

        if (pack is null)
        {
            errorMessage = "Evidence pack deserialized to null.";
            return false;
        }

        return VerifyPackCore(pack, hasExplicitSchemaVersion, out errorMessage);
    }

    /// <summary>
    /// Verifies the cryptographic SHA-256 hash chain and root <c>PackSha256</c> of an in-memory <see cref="SecurityComplianceEvidencePack"/>,
    /// supporting schema versions <c>1</c> and <c>2</c>.
    /// </summary>
    /// <param name="pack">The evidence pack instance to verify.</param>
    /// <param name="errorMessage">Populated with the first integrity error when verification fails; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when every link from <c>GENESIS</c> through <c>PackSha256</c> is intact; otherwise <see langword="false"/>.</returns>
    public static bool VerifyPack(SecurityComplianceEvidencePack pack, out string? errorMessage)
    {
        if (pack is null)
        {
            errorMessage = "Evidence pack deserialized to null.";
            return false;
        }

        return VerifyPackCore(pack, hasExplicitSchemaVersion: true, out errorMessage);
    }

    private static bool VerifyPackCore(
        SecurityComplianceEvidencePack pack,
        bool hasExplicitSchemaVersion,
        out string? errorMessage)
    {
        if (hasExplicitSchemaVersion && (pack.SchemaVersion < 1 || pack.SchemaVersion > CurrentSchemaVersion))
        {
            errorMessage = $"Unsupported evidence pack schemaVersion '{pack.SchemaVersion}' (supported: 1..{CurrentSchemaVersion}).";
            return false;
        }

        string expectedPrevious = GenesisHash;
        int expectedSequence = 0;

        foreach (SecurityComplianceFindingRecord record in pack.Records)
        {
            expectedSequence++;
            if (record.Sequence != expectedSequence)
            {
                errorMessage = $"Sequence discontinuity at record {record.Sequence}; expected {expectedSequence}.";
                return false;
            }

            if (!string.Equals(record.PreviousHash, expectedPrevious, StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = $"Hash chain broken at sequence {record.Sequence}: PreviousHash mismatch.";
                return false;
            }

            string expectedPayloadSha = ComputeFindingPayloadSha256(record);
            if (!string.Equals(record.PayloadSha256, expectedPayloadSha, StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = $"Finding payload hash mismatch at sequence {record.Sequence}.";
                return false;
            }

            string expectedRecordHash = ComputeRecordHash(record);
            if (!string.Equals(record.RecordHash, expectedRecordHash, StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = $"RecordHash mismatch at sequence {record.Sequence}.";
                return false;
            }

            expectedPrevious = record.RecordHash;
        }

        if (!string.Equals(pack.ChainHeadHash, expectedPrevious, StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = "ChainHeadHash does not match the terminal record hash.";
            return false;
        }

        bool packDigestMatches;
        if (hasExplicitSchemaVersion)
        {
            string expectedPackSha = pack.SchemaVersion == 1
                ? ComputePackSha256V1(pack)
                : ComputePackSha256V2(pack);
            packDigestMatches = string.Equals(pack.PackSha256, expectedPackSha, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            // Legacy v1 packs (pre-Wave 16) and Wave 16 v2 packs omit schemaVersion; accept either canonical digest.
            packDigestMatches =
                string.Equals(pack.PackSha256, ComputePackSha256V2(pack), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pack.PackSha256, ComputePackSha256V1(pack), StringComparison.OrdinalIgnoreCase);
        }

        if (!packDigestMatches)
        {
            errorMessage = "Root PackSha256 digest mismatch.";
            return false;
        }

        errorMessage = null;
        return true;
    }

    private string ResolveEvidenceDirectory(string? outputDirectoryOverride = null)
    {
        EnterpriseSecurityAuditOptions auditOptions = _options.Value;
        if (!string.IsNullOrWhiteSpace(auditOptions.EvidenceOutputDirectory))
        {
            return Path.IsPathRooted(auditOptions.EvidenceOutputDirectory)
                ? auditOptions.EvidenceOutputDirectory
                : Path.GetFullPath(Path.Combine(ResolveBasePath(), auditOptions.EvidenceOutputDirectory));
        }

        object? complianceObj = _licenseConfigs?.GetType().GetProperty("Compliance", BindingFlags.Public | BindingFlags.Instance)?.GetValue(_licenseConfigs);
        string? configuredFolderName = complianceObj?.GetType().GetProperty("EvidencePackFolderName", BindingFlags.Public | BindingFlags.Instance)?.GetValue(complianceObj)?.ToString();
        string evidenceFolder = string.IsNullOrWhiteSpace(configuredFolderName)
            ? "evidence-packs"
            : configuredFolderName.Trim();

        string? configuredExportRoot = complianceObj?.GetType().GetProperty("ExportRootPath", BindingFlags.Public | BindingFlags.Instance)?.GetValue(complianceObj)?.ToString();
        if (!string.IsNullOrWhiteSpace(configuredExportRoot) && Path.IsPathRooted(configuredExportRoot))
        {
            return Path.Combine(configuredExportRoot, evidenceFolder);
        }

        if (!string.IsNullOrWhiteSpace(outputDirectoryOverride))
        {
            return Path.GetFullPath(outputDirectoryOverride);
        }

        if (!string.IsNullOrWhiteSpace(configuredExportRoot) && !IsDefaultComplianceExportRoot(configuredExportRoot))
        {
            string resolvedRoot = Path.GetFullPath(Path.Combine(ResolveBasePath(), configuredExportRoot));
            return Path.Combine(resolvedRoot, evidenceFolder);
        }

        return DefaultTempEvidenceDirectory;
    }

    private static bool IsDefaultComplianceExportRoot(string path)
    {
        string normalized = path.Trim().Replace('\\', '/').Trim('/');
        return string.Equals(normalized, "logs/compliance", StringComparison.OrdinalIgnoreCase);
    }

    private string ResolveBasePath()
    {
        return !string.IsNullOrWhiteSpace(_hostEnvironment?.ContentRootPath)
            ? _hostEnvironment.ContentRootPath
            : AppContext.BaseDirectory;
    }

    private static string ComputeFindingPayloadSha256(SecurityComplianceFindingRecord record)
    {
        string canonical = JsonSerializer.Serialize(new
        {
            record.RuleId,
            record.Severity,
            record.OwaspApiCategory,
            record.OwaspTop10Category,
            record.CweId,
            record.EndpointId,
            record.LocationType,
            record.LocationMember,
            record.Message,
            record.Evidence,
            record.IsRuntimeFinding
        }, CanonicalJsonOptions);

        return ComputeSha256Hex(canonical);
    }

    private static string ComputeRecordHash(SecurityComplianceFindingRecord record)
    {
        string material =
            $"{record.Sequence}|{record.RecordedAtUtc:O}|{record.RuleId}|{record.Severity}|{record.EndpointId}|{record.PayloadSha256}|{record.PreviousHash}";
        return ComputeSha256Hex(material);
    }

    internal static string ComputePackSha256V1(SecurityComplianceEvidencePack pack)
    {
        string[] recordHashes = [.. pack.Records.Select(static r => r.RecordHash)];
        string material = JsonSerializer.Serialize(new
        {
            pack.PackId,
            pack.ApplicationName,
            pack.GeneratedAtUtc,
            pack.GenesisHash,
            pack.TotalEndpoints,
            pack.PersonaProbesExecuted,
            pack.IastProbesExecuted,
            pack.ApiGraphSha256,
            pack.ChainHeadHash,
            RecordHashes = recordHashes
        }, CanonicalJsonOptions);

        return ComputeSha256Hex(material);
    }

    internal static string ComputePackSha256V2(SecurityComplianceEvidencePack pack)
    {
        string[] recordHashes = [.. pack.Records.Select(static r => r.RecordHash)];
        string material = JsonSerializer.Serialize(new
        {
            pack.PackId,
            pack.ApplicationName,
            pack.GeneratedAtUtc,
            pack.GenesisHash,
            pack.TotalEndpoints,
            pack.PersonaProbesExecuted,
            pack.IastProbesExecuted,
            pack.BusinessLogicProbesExecuted,
            pack.BoundaryMutationsExecuted,
            pack.ApiGraphSha256,
            pack.ChainHeadHash,
            RecordHashes = recordHashes
        }, CanonicalJsonOptions);

        return ComputeSha256Hex(material);
    }

    private static string ComputeSha256Hex(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}
