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
                        string dedupKey = $"{endpoint.EndpointId}|{mutation.TargetField}";

                        if (reportedCrashKeys.Add(dedupKey))
                        {
                            runtimeFindings.Add(CreateRuntimeFinding(
                                endpoint,
                                mutation,
                                $"HTTP {statusCode} ({response.StatusCode})",
                                responseBody));
                        }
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

                    string dedupKey = $"{endpoint.EndpointId}|{mutation.TargetField}";
                    if (reportedCrashKeys.Add(dedupKey))
                    {
                        runtimeFindings.Add(CreateRuntimeFinding(
                            endpoint,
                            mutation,
                            $"Unhandled {ex.GetType().Name} (HTTP 500 equivalent)",
                            ex.Message));
                    }
                }
            }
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
