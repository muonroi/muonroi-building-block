using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Runtime;

/// <summary>
/// Captures the execution metrics and runtime findings produced by <see cref="ValidationCoverageRunner"/>.
/// </summary>
public sealed class ValidationCoverageRunResult
{
    /// <summary>Gets or sets the total number of 1-at-a-time boundary HTTP mutations sent.</summary>
    public int BoundaryMutationsExecuted { get; set; }

    /// <summary>Gets or sets the number of unhandled 5xx responses or unhandled server exceptions observed.</summary>
    public int UnhandledServerErrors { get; set; }

    /// <summary>Gets or sets the non-baselinable runtime <c>MSEC003</c> findings discovered.</summary>
    public IReadOnlyList<MSecurityFinding> Findings { get; set; } = [];
}

/// <summary>
/// Executes 1-at-a-time boundary and type-mismatch HTTP mutations against an <see cref="ISecurityTestHostContext"/>,
/// emitting high-severity non-baselinable runtime <c>MSEC003</c> findings whenever a mutation triggers an HTTP 5xx
/// response or an unhandled server exception.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class ValidationCoverageRunner
{
    private static readonly Regex DynamicTokenNormalizationRegex = new(
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[0-9a-fA-F]{16,}|\d{4}-\d{2}-\d{2}[T\s]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:?\d{2})?",
        RegexOptions.Compiled);

    private static readonly Regex WhitespaceCollapseRegex = new(@"\s+", RegexOptions.Compiled);

    private static readonly string[] StableJsonErrorKeys =
    [
        "errorCode",
        "code",
        "error_code",
        "type",
        "title",
        "error"
    ];

    private readonly FluentValidationBoundaryExtractor _extractor;
    private readonly ILogger<ValidationCoverageRunner> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ValidationCoverageRunner"/> class.
    /// </summary>
    /// <param name="extractor">Optional boundary mutation extractor.</param>
    /// <param name="logger">Optional structured logger.</param>
    public ValidationCoverageRunner(
        FluentValidationBoundaryExtractor? extractor = null,
        ILogger<ValidationCoverageRunner>? logger = null)
    {
        _extractor = extractor ?? new FluentValidationBoundaryExtractor();
        _logger = logger ?? NullLogger<ValidationCoverageRunner>.Instance;
    }

    /// <summary>
    /// Executes boundary validation mutations across all endpoints in <paramref name="graph"/>.
    /// </summary>
    /// <param name="hostContext">The in-process security test host context.</param>
    /// <param name="graph">The scanned API security graph.</param>
    /// <param name="options">Security test execution options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A <see cref="ValidationCoverageRunResult"/> with coverage counts and runtime findings.</returns>
    public async Task<ValidationCoverageRunResult> RunAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        MuonroiSecurityTestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hostContext);
        ArgumentNullException.ThrowIfNull(graph);

        MuonroiSecurityTestOptions effectiveOptions = options ?? new MuonroiSecurityTestOptions();
        int maxMutations = Math.Max(1, effectiveOptions.MaxBoundaryMutationsPerEndpoint);

        using HttpClient client = hostContext.CreateClient();
        ApplyDefaultHeaders(client, effectiveOptions.DefaultHeaders);

        int mutationsExecuted = 0;
        int unhandledServerErrors = 0;
        List<MSecurityFinding> runtimeFindings = [];
        HashSet<string> reportedCrashKeys = new(StringComparer.OrdinalIgnoreCase);

        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            IReadOnlyList<BoundaryMutationCase> cases = _extractor.ExtractMutations(
                endpoint,
                maxMutations,
                effectiveOptions.EnablePairwiseMultiFieldMutations);

            List<ObservedBoundaryCrash> endpointCrashes = [];

            foreach (BoundaryMutationCase mutation in cases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                mutationsExecuted++;

                using HttpRequestMessage request = BuildHttpRequest(mutation);
                try
                {
                    using HttpResponseMessage response = await client
                        .SendAsync(request, cancellationToken)
                        .ConfigureAwait(false);

                    int statusCode = (int)response.StatusCode;
                    if (statusCode >= 500)
                    {
                        unhandledServerErrors++;
                        string responseBody = await ReadTruncatedBodyAsync(response, cancellationToken).ConfigureAwait(false);
                        string failureSignature = ComputeFailureSignature(
                            statusCode,
                            exceptionTypeName: null,
                            responseBody,
                            _logger);
                        endpointCrashes.Add(new ObservedBoundaryCrash(
                            mutation,
                            $"HTTP {statusCode} ({response.StatusCode})",
                            responseBody,
                            failureSignature));
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    unhandledServerErrors++;
                    _logger.LogWarning(
                        ex,
                        "[ValidationCoverageRunner] Unhandled server exception on {EndpointId} field '{TargetField}' ({MutationKind}): {ExceptionType}: {Message}",
                        endpoint.EndpointId,
                        mutation.TargetField,
                        mutation.MutationKind,
                        ex.GetType().Name,
                        ex.Message);

                    string failureSignature = ComputeFailureSignature(
                        statusCode: 500,
                        exceptionTypeName: ex.GetType().Name,
                        ex.Message,
                        _logger);
                    endpointCrashes.Add(new ObservedBoundaryCrash(
                        mutation,
                        $"Unhandled {ex.GetType().Name} (HTTP 500 equivalent)",
                        ex.Message,
                        failureSignature));
                }
            }

            EmitAttributedEndpointFindings(endpoint, endpointCrashes, reportedCrashKeys, runtimeFindings);
        }

        _logger.LogInformation(
            "[ValidationCoverageRunner] Executed {MutationsExecuted} boundary mutations; observed {ServerErrors} 5xx/unhandled errors and emitted {FindingCount} runtime findings.",
            mutationsExecuted,
            unhandledServerErrors,
            runtimeFindings.Count);

        return new ValidationCoverageRunResult
        {
            BoundaryMutationsExecuted = mutationsExecuted,
            UnhandledServerErrors = unhandledServerErrors,
            Findings = runtimeFindings
        };
    }

    private void EmitAttributedEndpointFindings(
        MApiSecurityEndpointNode endpoint,
        List<ObservedBoundaryCrash> endpointCrashes,
        HashSet<string> reportedCrashKeys,
        List<MSecurityFinding> runtimeFindings)
    {
        if (endpointCrashes.Count == 0)
        {
            return;
        }

        // Index all single-field failure signatures on this endpoint BEFORE evaluating pairwise mutations
        // (because FluentValidationBoundaryExtractor emits pairwise cases ahead of single-field cases).
        Dictionary<string, HashSet<string>> singleFieldSignatures = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, MSecurityFinding> singleFieldFindings = new(StringComparer.OrdinalIgnoreCase);
        List<ObservedBoundaryCrash> pairwiseCrashes = [];

        foreach (ObservedBoundaryCrash crash in endpointCrashes)
        {
            if (IsPairwiseMutation(crash.Mutation))
            {
                pairwiseCrashes.Add(crash);
                continue;
            }

            if (!singleFieldSignatures.TryGetValue(crash.Mutation.TargetField, out HashSet<string>? sigs))
            {
                sigs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                singleFieldSignatures[crash.Mutation.TargetField] = sigs;
            }

            sigs.Add(crash.FailureSignature);

            string dedupKey = $"{endpoint.EndpointId}|{crash.Mutation.TargetField}";
            if (reportedCrashKeys.Add(dedupKey))
            {
                MSecurityFinding finding = CreateRuntimeFinding(
                    endpoint,
                    crash.Mutation,
                    crash.StatusSummary,
                    crash.ResponseSnippet);
                runtimeFindings.Add(finding);
                singleFieldFindings[crash.Mutation.TargetField] = finding;
            }
        }

        foreach (ObservedBoundaryCrash pairwise in pairwiseCrashes)
        {
            string[] constituentFields = pairwise.Mutation.TargetField.Split(
                '+',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            List<string> matchingSingleFields = [];
            foreach (string field in constituentFields)
            {
                if (singleFieldSignatures.TryGetValue(field, out HashSet<string>? sigs)
                    && sigs.Contains(pairwise.FailureSignature))
                {
                    matchingSingleFields.Add(field);
                }
            }

            if (matchingSingleFields.Count > 0)
            {
                bool singlePrimaryTrigger = matchingSingleFields.Count == 1 && constituentFields.Length > 1;
                string primaryField = matchingSingleFields[0];

                if (IsCoupledRangePairwise(pairwise.Mutation))
                {
                    // Coupled range mutations (e.g. Min > Max or FromDate > ToDate) test a cross-field range
                    // invariant that may also be triggered when a single-field extreme crosses the baseline sibling.
                    // Keep the pairwise finding but annotate primary single-field attribution explicitly.
                    string rangeDedupKey = $"{endpoint.EndpointId}|{pairwise.Mutation.TargetField}";
                    if (reportedCrashKeys.Add(rangeDedupKey))
                    {
                        MSecurityFinding rangeFinding = CreateRuntimeFinding(
                            endpoint,
                            pairwise.Mutation,
                            pairwise.StatusSummary,
                            pairwise.ResponseSnippet);
                        string attributionTag = singlePrimaryTrigger
                            ? $"PrimaryTriggerField={primaryField}; IndependentSecondFieldFailure=False"
                            : $"PrimaryTriggerField={string.Join(",", matchingSingleFields)}";
                        rangeFinding.Evidence = string.IsNullOrWhiteSpace(rangeFinding.Evidence)
                            ? attributionTag
                            : $"{rangeFinding.Evidence}; {attributionTag}";
                        runtimeFindings.Add(rangeFinding);
                    }

                    continue;
                }

                // Orthogonal pairwise combos (e.g. PairwiseStringAndNumericExtreme): a constituent single-field
                // mutation already reproduced this exact failure signature on the same endpoint; suppress the
                // redundant shadowed pairwise MSEC003 High finding so the uninvolved second field is never
                // misattributed as an independent crash cause.
                _logger.LogInformation(
                    "[ValidationCoverageRunner] Suppressed shadowed pairwise crash '{PairwiseField}' ({MutationKind}) on {EndpointId}: constituent single-field trigger '{PrimaryTrigger}' already reproduced failure signature '{FailureSignature}'.",
                    pairwise.Mutation.TargetField,
                    pairwise.Mutation.MutationKind,
                    endpoint.EndpointId,
                    string.Join(",", matchingSingleFields),
                    pairwise.FailureSignature);

                foreach (string matchedField in matchingSingleFields)
                {
                    if (!singleFieldFindings.TryGetValue(matchedField, out MSecurityFinding? primaryFinding))
                    {
                        continue;
                    }

                    string attributionTag = singlePrimaryTrigger
                        ? $"PrimaryTriggerField={primaryField}; IndependentSecondFieldFailure=False; ShadowedPairwise={pairwise.Mutation.TargetField}"
                        : $"ShadowedPairwise={pairwise.Mutation.TargetField}";

                    if (string.IsNullOrWhiteSpace(primaryFinding.Evidence))
                    {
                        primaryFinding.Evidence = attributionTag;
                    }
                    else if (!primaryFinding.Evidence.Contains($"ShadowedPairwise={pairwise.Mutation.TargetField}", StringComparison.OrdinalIgnoreCase))
                    {
                        primaryFinding.Evidence = $"{primaryFinding.Evidence}; {attributionTag}";
                    }
                }

                continue;
            }

            string dedupKey = $"{endpoint.EndpointId}|{pairwise.Mutation.TargetField}";
            if (reportedCrashKeys.Add(dedupKey))
            {
                runtimeFindings.Add(CreateRuntimeFinding(
                    endpoint,
                    pairwise.Mutation,
                    pairwise.StatusSummary,
                    pairwise.ResponseSnippet));
            }
        }
    }

    private static bool IsPairwiseMutation(BoundaryMutationCase mutation)
        => mutation.TargetField.Contains('+', StringComparison.Ordinal)
            || mutation.MutationKind.StartsWith("Pairwise", StringComparison.OrdinalIgnoreCase);

    private static bool IsCoupledRangePairwise(BoundaryMutationCase mutation)
        => mutation.MutationKind.StartsWith("PairwiseInverted", StringComparison.OrdinalIgnoreCase);

    internal static string ComputeFailureSignature(
        int statusCode,
        string? exceptionTypeName,
        string? responseSnippet,
        ILogger? logger = null)
    {
        if (!string.IsNullOrWhiteSpace(exceptionTypeName))
        {
            return $"{statusCode}|EX:{exceptionTypeName.Trim()}";
        }

        if (string.IsNullOrWhiteSpace(responseSnippet))
        {
            return $"{statusCode}|EMPTY";
        }

        string trimmed = responseSnippet.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    List<string> stableParts = [];
                    foreach (string key in StableJsonErrorKeys)
                    {
                        if (TryGetJsonStringPropertyIgnoreCase(doc.RootElement, key, out string? value)
                            && !string.IsNullOrWhiteSpace(value))
                        {
                            stableParts.Add($"{key}={NormalizeDynamicText(value)}");
                        }
                    }

                    if (stableParts.Count > 0)
                    {
                        return $"{statusCode}|JSON:{string.Join("|", stableParts)}";
                    }
                }
            }
            catch (JsonException ex)
            {
                // Response may be truncated mid-JSON or non-JSON text; fall back to normalized text signature.
                logger?.LogDebug(
                    ex,
                    "[ValidationCoverageRunner] Falling back to text failure signature for truncated/non-JSON 5xx body: {Message}",
                    ex.Message);
            }
        }

        string normalized = NormalizeDynamicText(trimmed);
        return $"{statusCode}|TEXT:{Truncate(normalized, 120)}";
    }

    private static bool TryGetJsonStringPropertyIgnoreCase(
        JsonElement obj,
        string propertyName,
        out string? value)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
            {
                value = prop.Value.GetString();
                return true;
            }
        }

        value = null;
        return false;
    }

    private static string NormalizeDynamicText(string text)
    {
        string scrubbed = DynamicTokenNormalizationRegex.Replace(text, "#");
        return WhitespaceCollapseRegex.Replace(scrubbed, " ").Trim();
    }

    private sealed record ObservedBoundaryCrash(
        BoundaryMutationCase Mutation,
        string StatusSummary,
        string ResponseSnippet,
        string FailureSignature);

    private static HttpRequestMessage BuildHttpRequest(BoundaryMutationCase mutation)
    {
        HttpMethod method = new(mutation.HttpMethod);
        HttpRequestMessage request = new(method, mutation.RequestPathAndQuery);
        if (mutation.JsonPayload is not null)
        {
            request.Content = new StringContent(mutation.JsonPayload, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static void ApplyDefaultHeaders(HttpClient client, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
        {
            return;
        }

        foreach ((string key, string value) in headers)
        {
            if (!client.DefaultRequestHeaders.Contains(key))
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation(key, value);
            }
        }
    }

    private static async Task<string> ReadTruncatedBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return Truncate(raw, 400);
    }

    private static MSecurityFinding CreateRuntimeFinding(
        MApiSecurityEndpointNode endpoint,
        BoundaryMutationCase mutation,
        string statusSummary,
        string responseSnippet)
    {
        string payloadPreview = mutation.JsonPayload is not null
            ? Truncate(mutation.JsonPayload, 240)
            : "(none)";

        return new MSecurityFinding
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.High,
            OwaspApiCategory = "API4:2023",
            OwaspTop10Category = "A10:2025",
            CweId = "CWE-20",
            EndpointId = endpoint.EndpointId,
            LocationType = endpoint.Transport.ControllerTypeName,
            LocationMember = mutation.TargetField,
            Message = $"Boundary mutation '{mutation.MutationKind}' on '{mutation.TargetField}' caused {statusSummary} at '{mutation.HttpMethod} {mutation.RequestPathAndQuery}'.",
            Evidence = $"Field={mutation.TargetField}; Mutation={mutation.MutationKind}; Url={mutation.RequestPathAndQuery}; Payload={payloadPreview}; Failure={statusSummary}; Detail={responseSnippet}",
            IsRuntimeFinding = true,
            IsSuppressedByBaseline = false
        };
    }

    private static string Truncate(string? input, int maxChars)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        return input.Length <= maxChars ? input : input[..maxChars] + "...";
    }
}
