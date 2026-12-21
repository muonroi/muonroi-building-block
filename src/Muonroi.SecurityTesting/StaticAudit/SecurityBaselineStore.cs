namespace Muonroi.SecurityTesting.StaticAudit;

/// <summary>
/// Represents a single suppression entry stored inside <c>security-baseline.json</c>,
/// uniquely keyed by <see cref="RuleId"/>, <see cref="EndpointId"/>, and <see cref="LocationMember"/>.
/// </summary>
public sealed class SecurityBaselineEntry
{
    /// <summary>Gets or sets the suppressed rule identifier (only <c>MSEC002</c>, static <c>MSEC003</c>, or <c>MSEC004</c> are allowed).</summary>
    [JsonPropertyName("ruleId")]
    public string RuleId { get; set; } = string.Empty;

    /// <summary>Gets or sets the target endpoint identifier (for example <c>POST /api/v1/orders</c> or <c>HOST</c>).</summary>
    [JsonPropertyName("endpointId")]
    public string EndpointId { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional controller action or DTO property member name.</summary>
    [JsonPropertyName("locationMember")]
    public string? LocationMember { get; set; }

    /// <summary>Gets or sets a value indicating whether the entry represents a runtime finding (always rejected by baseline validation).</summary>
    [JsonPropertyName("isRuntimeFinding")]
    public bool IsRuntimeFinding { get; set; }

    /// <summary>Gets or sets the documented remediation ticket or justification for temporary suppression.</summary>
    [JsonPropertyName("justification")]
    public string? Justification { get; set; }

    /// <summary>Gets or sets an optional UTC expiration timestamp after which suppression no longer applies.</summary>
    [JsonPropertyName("expiresAtUtc")]
    public DateTimeOffset? ExpiresAtUtc { get; set; }
}

/// <summary>
/// Root document model serialized to and from <c>security-baseline.json</c>.
/// </summary>
public sealed class SecurityBaselineDocument
{
    /// <summary>Gets or sets the baseline schema version.</summary>
    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0";

    /// <summary>Gets or sets the UTC timestamp when the baseline file was generated or updated.</summary>
    [JsonPropertyName("generatedAtUtc")]
    public DateTimeOffset GeneratedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Gets or sets the suppressed finding entries.</summary>
    [JsonPropertyName("entries")]
    public List<SecurityBaselineEntry> Entries { get; set; } = [];
}

/// <summary>
/// Reads, validates, writes, and applies <c>security-baseline.json</c> suppressions while strictly forbidding
/// suppression of critical authentication/authorization/BOLA/injection rules (<c>MSEC001</c>, <c>MSEC101</c>–<c>MSEC107</c>)
/// and live runtime crash findings.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class SecurityBaselineStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ILogger<SecurityBaselineStore> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityBaselineStore"/> class.
    /// </summary>
    /// <param name="logger">Optional structured logger.</param>
    public SecurityBaselineStore(ILogger<SecurityBaselineStore>? logger = null)
    {
        _logger = logger ?? NullLogger<SecurityBaselineStore>.Instance;
    }

    /// <summary>
    /// Loads and validates a <see cref="SecurityBaselineDocument"/> from <paramref name="filePath"/>.
    /// Throws <see cref="InvalidOperationException"/> if the file is missing or any entry attempts to suppress
    /// a non-baselinable rule or runtime finding.
    /// </summary>
    /// <param name="filePath">Path to <c>security-baseline.json</c>.</param>
    /// <returns>The validated <see cref="SecurityBaselineDocument"/>.</returns>
    public SecurityBaselineDocument Load(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
        {
            throw new InvalidOperationException($"Security baseline file '{filePath}' does not exist.");
        }

        string json = File.ReadAllText(filePath, Encoding.UTF8);
        return ParseAndValidate(json);
    }

    /// <summary>
    /// Asynchronously loads and validates a <see cref="SecurityBaselineDocument"/> from <paramref name="filePath"/>.
    /// </summary>
    /// <param name="filePath">Path to <c>security-baseline.json</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The validated <see cref="SecurityBaselineDocument"/>.</returns>
    public async Task<SecurityBaselineDocument> LoadAsync(string filePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
        {
            throw new InvalidOperationException($"Security baseline file '{filePath}' does not exist.");
        }

        string json = await File.ReadAllTextAsync(filePath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        return ParseAndValidate(json);
    }

    /// <summary>
    /// Parses raw <c>security-baseline.json</c> text and enforces <see cref="MSecurityRuleIds.CanBeBaselined"/> on every entry.
    /// </summary>
    /// <param name="json">JSON content of the baseline document.</param>
    /// <returns>The validated <see cref="SecurityBaselineDocument"/>.</returns>
    public SecurityBaselineDocument ParseAndValidate(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        SecurityBaselineDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<SecurityBaselineDocument>(json, SerializerOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "[SecurityBaselineStore] Malformed JSON in security-baseline.json: {Message}", ex.Message);
            throw new InvalidOperationException($"Malformed JSON in security-baseline.json: {ex.Message}", ex);
        }

        if (document is null)
        {
            throw new InvalidOperationException("Security baseline document 'security-baseline.json' deserialized to null.");
        }

        ValidateDocumentEntries(document);
        return document;
    }

    /// <summary>
    /// Builds a validated <see cref="SecurityBaselineDocument"/> from eligible static findings and writes it to disk.
    /// Throws <see cref="InvalidOperationException"/> if any supplied finding is non-baselinable.
    /// </summary>
    /// <param name="filePath">Target file path.</param>
    /// <param name="findings">Findings to record in the baseline.</param>
    /// <param name="justification">Mandatory justification recorded on each entry.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task SaveAsync(
        string filePath,
        IEnumerable<MSecurityFinding> findings,
        string justification,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(findings);
        ArgumentException.ThrowIfNullOrWhiteSpace(justification);

        SecurityBaselineDocument document = CreateDocument(findings, justification);
        string? directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = JsonSerializer.Serialize(document, SerializerOptions);
        await File.WriteAllTextAsync(filePath, json, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("[SecurityBaselineStore] Wrote {EntryCount} baseline entries to {FilePath}.", document.Entries.Count, filePath);
    }

    /// <summary>
    /// Creates an in-memory <see cref="SecurityBaselineDocument"/> from the supplied findings after validating eligibility.
    /// </summary>
    /// <param name="findings">Findings to include.</param>
    /// <param name="justification">Justification text.</param>
    /// <returns>A validated <see cref="SecurityBaselineDocument"/>.</returns>
    public SecurityBaselineDocument CreateDocument(IEnumerable<MSecurityFinding> findings, string justification)
    {
        ArgumentNullException.ThrowIfNull(findings);
        ArgumentException.ThrowIfNullOrWhiteSpace(justification);

        List<SecurityBaselineEntry> entries = [];
        HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);

        foreach (MSecurityFinding finding in findings)
        {
            EnsureCanBeBaselined(finding.RuleId, finding.IsRuntimeFinding, finding.EndpointId);

            string compositeKey = BuildKey(finding.RuleId, finding.EndpointId, finding.LocationMember);
            if (keys.Add(compositeKey))
            {
                entries.Add(new SecurityBaselineEntry
                {
                    RuleId = finding.RuleId,
                    EndpointId = finding.EndpointId,
                    LocationMember = finding.LocationMember,
                    IsRuntimeFinding = false,
                    Justification = justification
                });
            }
        }

        return new SecurityBaselineDocument
        {
            Version = "1.0",
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            Entries = entries
        };
    }

    /// <summary>
    /// Marks eligible findings in <paramref name="findings"/> with <see cref="MSecurityFinding.IsSuppressedByBaseline"/>
    /// when matched by a non-expired entry in <paramref name="baseline"/>.
    /// Runtime findings and critical rules are never suppressed.
    /// </summary>
    /// <param name="findings">Findings to evaluate against the baseline.</param>
    /// <param name="baseline">Validated baseline document, or <see langword="null"/> when no baseline is active.</param>
    public void ApplyBaseline(IReadOnlyList<MSecurityFinding> findings, SecurityBaselineDocument? baseline)
    {
        ArgumentNullException.ThrowIfNull(findings);
        if (baseline is null)
        {
            return;
        }

        ValidateDocumentEntries(baseline);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        HashSet<string> activeKeys = new(StringComparer.OrdinalIgnoreCase);

        foreach (SecurityBaselineEntry entry in baseline.Entries)
        {
            if (entry.ExpiresAtUtc.HasValue && entry.ExpiresAtUtc.Value <= now)
            {
                continue;
            }

            activeKeys.Add(BuildKey(entry.RuleId, entry.EndpointId, entry.LocationMember));
        }

        int suppressedCount = 0;
        foreach (MSecurityFinding finding in findings)
        {
            if (!MSecurityRuleIds.CanBeBaselined(finding.RuleId, finding.IsRuntimeFinding))
            {
                finding.IsSuppressedByBaseline = false;
                continue;
            }

            string findingKey = BuildKey(finding.RuleId, finding.EndpointId, finding.LocationMember);
            if (activeKeys.Contains(findingKey))
            {
                finding.IsSuppressedByBaseline = true;
                suppressedCount++;
            }
        }

        _logger.LogInformation("[SecurityBaselineStore] Applied baseline: {SuppressedCount} findings suppressed.", suppressedCount);
    }

    private static void ValidateDocumentEntries(SecurityBaselineDocument document)
    {
        foreach (SecurityBaselineEntry entry in document.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.RuleId))
            {
                throw new InvalidOperationException("Baseline entry in security-baseline.json is missing a non-empty 'ruleId'.");
            }

            if (string.IsNullOrWhiteSpace(entry.EndpointId))
            {
                throw new InvalidOperationException($"Baseline entry for rule '{entry.RuleId}' in security-baseline.json is missing 'endpointId'.");
            }

            EnsureCanBeBaselined(entry.RuleId, entry.IsRuntimeFinding, entry.EndpointId);
        }
    }

    private static void EnsureCanBeBaselined(string ruleId, bool isRuntimeFinding, string endpointId)
    {
        if (!MSecurityRuleIds.CanBeBaselined(ruleId, isRuntimeFinding))
        {
            throw new InvalidOperationException(
                $"Finding '{ruleId}' on '{endpointId}' (isRuntimeFinding={isRuntimeFinding}) cannot be suppressed in security-baseline.json. " +
                "Critical authentication, authorization, BOLA/BFLA, injection, and live runtime 5xx findings are non-baselinable.");
        }
    }

    private static string BuildKey(string ruleId, string endpointId, string? locationMember)
    {
        return $"{ruleId.Trim()}|{endpointId.Trim()}|{(locationMember ?? string.Empty).Trim()}";
    }
}
