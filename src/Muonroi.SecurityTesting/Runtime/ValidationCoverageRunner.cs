using System.Diagnostics;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Runtime;

/// <summary>
/// Captures the execution metrics and runtime findings produced by <see cref="ValidationCoverageRunner"/>.
/// </summary>
public sealed class ValidationCoverageRunResult
{
    /// <summary>Gets or sets the total number of 1-at-a-time boundary HTTP mutations sent.</summary>
    public int BoundaryMutationsExecuted { get; set; }

    /// <summary>Gets or sets the number of boundary mutations that passed authentication/authorization (HTTP status != 401 and != 403, or unhandled server exception).</summary>
    public int BoundaryMutationsPassedAuth { get; set; }

    /// <summary>Gets or sets the number of boundary mutations rejected at validation (HTTP status == 400 or 422).</summary>
    public int BoundaryMutationsReachedValidation { get; set; }

    /// <summary>Gets or sets the number of boundary mutations that reached handler execution (HTTP 2xx, 404, 409, >= 500, or unhandled server exception).</summary>
    public int BoundaryMutationsReachedHandler { get; set; }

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

    private static readonly Regex StackFrameLineRegex = new(
        @"^\s*at\s+(?<frame>[^\r\n]+)",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly string[] StackTraceMarkers =
    [
        "   at ",
        "System.NullReferenceException",
        "System.InvalidOperationException",
        "System.ArgumentException",
        "System.FormatException",
        "System.DivideByZeroException",
        "System.IndexOutOfRangeException",
        "StackTrace",
        "Microsoft.AspNetCore."
    ];

    private static readonly string[] SafeAblationStringCandidates =
    [
        "dGVzdA==",
        "11111111-1111-1111-1111-111111111111",
        "{}",
        "1",
        string.Empty
    ];

    private static readonly string[] StableJsonErrorKeys =
    [
        "errorCode",
        "code",
        "error_code",
        "type",
        "title",
        "error"
    ];

    private static readonly HashSet<string> SessionTerminatingRouteSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "logout",
        "log-out",
        "logout-all",
        "signout",
        "sign-out",
        "signout-all",
        "logoff",
        "log-off",
        "end-session",
        "endsession",
        "invalidate-session",
        "invalidatesession",
        "revoke-session",
        "revokesession"
    };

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

        string environmentName = hostContext.Services?.GetService<IHostEnvironment>()?.EnvironmentName
            ?? graph.Posture.EnvironmentName
            ?? "Production";
        bool isDevelopment = string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase);

        ISecurityAuthAdapter? authAdapter = effectiveOptions.AuthAdapter
            ?? hostContext.Services?.GetService<ISecurityAuthAdapter>();

        using HttpClient client = hostContext.CreateClient();
        ApplyDefaultHeaders(client, effectiveOptions.DefaultHeaders);

        int mutationsExecuted = 0;
        int mutationsPassedAuth = 0;
        int mutationsReachedValidation = 0;
        int mutationsReachedHandler = 0;
        int unhandledServerErrors = 0;
        bool anyMutatingAuthenticatedEndpointProbed = false;
        bool mutatingRequestRanSinceLastRecovery = false;
        bool attemptedRecoverySinceLastMutation = false;
        string? verifiedReadOnlyCanaryUrl = null;
        List<MSecurityFinding> runtimeFindings = [];
        HashSet<string> reportedCrashKeys = new(StringComparer.OrdinalIgnoreCase);

        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (IsSessionTerminatingEndpoint(endpoint))
            {
                _logger.LogInformation(
                    "[ValidationCoverageRunner] Skipping session-terminating endpoint '{EndpointId}' during boundary fuzzing to preserve active owner session.",
                    endpoint.EndpointId);
                continue;
            }

            IReadOnlyList<BoundaryMutationCase> cases = _extractor.ExtractMutations(
                endpoint,
                maxMutations,
                effectiveOptions.EnablePairwiseMultiFieldMutations);

            if (cases.Count == 0)
            {
                continue;
            }

            bool requiresAuth = !endpoint.EndpointAuth.HasAllowAnonymous
                && !endpoint.EndpointAuth.HasPublicEndpointAttribute;
            bool isMutatingEndpoint = IsMutatingHttpMethod(endpoint.Transport.HttpMethod);

            SecurityAuthEnvelope? ownerEnvelope = null;
            if (requiresAuth && authAdapter is not null && hostContext.Services is not null)
            {
                ownerEnvelope = await TryAuthenticateOwnerAsync(
                        authAdapter,
                        endpoint,
                        hostContext.Services,
                        client,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            List<ObservedBoundaryCrash> endpointCrashes = [];

            foreach (BoundaryMutationCase mutation in cases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                mutationsExecuted++;

                if (requiresAuth && isMutatingEndpoint && ownerEnvelope is not null)
                {
                    anyMutatingAuthenticatedEndpointProbed = true;
                }

                string probeId = MiddlewareLifecycleProbe.CreateProbeId();
                try
                {
                    MutationAttemptOutcome attempt = await SendBoundaryMutationAsync(
                            client,
                            mutation,
                            probeId,
                            ownerEnvelope,
                            cancellationToken)
                        .ConfigureAwait(false);

                    // If an authenticated endpoint flipped to 401 right after a mutating endpoint ran,
                    // attempt a single owner-session recovery and retry the request once.
                    if (attempt.StatusCode == StatusCodes.Status401Unauthorized
                        && requiresAuth
                        && ownerEnvelope is not null
                        && authAdapter is not null
                        && hostContext.Services is not null
                        && mutatingRequestRanSinceLastRecovery
                        && !attemptedRecoverySinceLastMutation)
                    {
                        attemptedRecoverySinceLastMutation = true;
                        bool recovered = await TryRecoverOwnerSessionSafeAsync(
                                authAdapter,
                                hostContext.Services,
                                $"HTTP 401 on {endpoint.EndpointId}",
                                cancellationToken)
                            .ConfigureAwait(false);

                        if (recovered)
                        {
                            mutatingRequestRanSinceLastRecovery = false;
                            attemptedRecoverySinceLastMutation = false;
                            SecurityAuthEnvelope? refreshedEnvelope = await TryAuthenticateOwnerAsync(
                                    authAdapter,
                                    endpoint,
                                    hostContext.Services,
                                    client,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            if (refreshedEnvelope is not null)
                            {
                                ownerEnvelope = refreshedEnvelope;
                            }

                            probeId = MiddlewareLifecycleProbe.CreateProbeId();
                            attempt = await SendBoundaryMutationAsync(
                                    client,
                                    mutation,
                                    probeId,
                                    ownerEnvelope,
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }

                    int statusCode = attempt.StatusCode;
                    RecordHttpStatusCounters(
                        statusCode,
                        ref mutationsPassedAuth,
                        ref mutationsReachedValidation,
                        ref mutationsReachedHandler);

                    if (requiresAuth && ownerEnvelope is not null)
                    {
                        if (!isMutatingEndpoint
                            && string.Equals(mutation.HttpMethod, HttpMethod.Get.Method, StringComparison.OrdinalIgnoreCase)
                            && statusCode is >= 200 and < 300
                            && verifiedReadOnlyCanaryUrl is null)
                        {
                            verifiedReadOnlyCanaryUrl = mutation.RequestPathAndQuery;
                        }

                        if (isMutatingEndpoint && statusCode != StatusCodes.Status401Unauthorized)
                        {
                            mutatingRequestRanSinceLastRecovery = true;
                            attemptedRecoverySinceLastMutation = false;
                        }
                        else if (statusCode != StatusCodes.Status401Unauthorized)
                        {
                            attemptedRecoverySinceLastMutation = false;
                        }
                    }

                    if (statusCode >= 500)
                    {
                        unhandledServerErrors++;
                        string rawBody = attempt.RawBody;
                        bool leaksTrace = !isDevelopment && ContainsStackTrace(rawBody);
                        string responseBody = Truncate(rawBody, 400);
                        string? probeDiagnostics = MiddlewareLifecycleProbe.TryFindProbeException(hostContext, probeId);
                        string? topAppFrame = leaksTrace ? TryExtractTopAppFrameFromBody(rawBody) : null;
                        string failureSignature = ComputeFailureSignature(
                            statusCode,
                            exceptionTypeName: null,
                            responseBody,
                            _logger);
                        endpointCrashes.Add(new ObservedBoundaryCrash(
                            mutation,
                            $"HTTP {statusCode} ({attempt.StatusCodeEnum})",
                            responseBody,
                            failureSignature,
                            probeId,
                            probeDiagnostics,
                            topAppFrame,
                            leaksTrace,
                            EscapedUnhandled: false));
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    mutationsPassedAuth++;
                    mutationsReachedHandler++;
                    unhandledServerErrors++;
                    if (requiresAuth && isMutatingEndpoint && ownerEnvelope is not null)
                    {
                        mutatingRequestRanSinceLastRecovery = true;
                        attemptedRecoverySinceLastMutation = false;
                    }

                    _logger.LogWarning(
                        ex,
                        "[ValidationCoverageRunner] Unhandled server exception on {EndpointId} field '{TargetField}' ({MutationKind}): {ExceptionType}: {Message}",
                        endpoint.EndpointId,
                        mutation.TargetField,
                        mutation.MutationKind,
                        ex.GetType().Name,
                        ex.Message);

                    string? probeDiagnostics = MiddlewareLifecycleProbe.TryFindProbeException(hostContext, probeId);
                    if (string.IsNullOrWhiteSpace(probeDiagnostics)
                        || !probeDiagnostics.Contains("ServerException=", StringComparison.OrdinalIgnoreCase))
                    {
                        string exSegment = $"ServerException={ex.GetType().Name}: {Truncate(ex.Message, 280)}";
                        probeDiagnostics = string.IsNullOrWhiteSpace(probeDiagnostics)
                            ? exSegment
                            : $"{probeDiagnostics}; {exSegment}";
                    }

                    string? topAppFrame = TryExtractTopAppFrame(ex);
                    string failureSignature = ComputeFailureSignature(
                        statusCode: 500,
                        exceptionTypeName: ex.GetType().Name,
                        ex.Message,
                        _logger);
                    endpointCrashes.Add(new ObservedBoundaryCrash(
                        mutation,
                        $"Unhandled {ex.GetType().Name} (HTTP 500 equivalent)",
                        ex.Message,
                        failureSignature,
                        probeId,
                        probeDiagnostics,
                        topAppFrame,
                        LeaksStackTrace: false,
                        EscapedUnhandled: true));
                }
            }

            if (endpointCrashes.Count > 1)
            {
                endpointCrashes = await ApplyBaselineAblationIfNeededAsync(
                        client,
                        hostContext,
                        endpoint,
                        endpointCrashes,
                        ownerEnvelope,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            EmitAttributedEndpointFindings(endpoint, endpointCrashes, reportedCrashKeys, runtimeFindings);

            // If we have a verified 2xx read-only owner canary and this mutating authenticated endpoint ran,
            // verify the owner session is still alive and proactively recover if it flipped to 401.
            if (requiresAuth
                && isMutatingEndpoint
                && ownerEnvelope is not null
                && authAdapter is not null
                && hostContext.Services is not null
                && verifiedReadOnlyCanaryUrl is not null)
            {
                bool canaryAlive = await IsReadOnlyOwnerCanaryAliveAsync(
                        client,
                        verifiedReadOnlyCanaryUrl,
                        ownerEnvelope,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!canaryAlive)
                {
                    bool recovered = await TryRecoverOwnerSessionSafeAsync(
                            authAdapter,
                            hostContext.Services,
                            $"canary 401 after {endpoint.EndpointId}",
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (recovered)
                    {
                        mutatingRequestRanSinceLastRecovery = false;
                        attemptedRecoverySinceLastMutation = false;
                    }
                }
            }
        }

        if (authAdapter is not null && hostContext.Services is not null && anyMutatingAuthenticatedEndpointProbed)
        {
            _ = await TryRecoverOwnerSessionSafeAsync(
                    authAdapter,
                    hostContext.Services,
                    "end-of-run handoff",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        _logger.LogInformation(
            "[ValidationCoverageRunner] Executed {MutationsExecuted} boundary mutations (PassedAuth={PassedAuth}, ReachedValidation={ReachedValidation}, ReachedHandler={ReachedHandler}); observed {ServerErrors} 5xx/unhandled errors and emitted {FindingCount} runtime findings.",
            mutationsExecuted,
            mutationsPassedAuth,
            mutationsReachedValidation,
            mutationsReachedHandler,
            unhandledServerErrors,
            runtimeFindings.Count);

        return new ValidationCoverageRunResult
        {
            BoundaryMutationsExecuted = mutationsExecuted,
            BoundaryMutationsPassedAuth = mutationsPassedAuth,
            BoundaryMutationsReachedValidation = mutationsReachedValidation,
            BoundaryMutationsReachedHandler = mutationsReachedHandler,
            UnhandledServerErrors = unhandledServerErrors,
            Findings = runtimeFindings
        };
    }

    internal static bool IsSessionTerminatingEndpoint(MApiSecurityEndpointNode endpoint)
    {
        string method = endpoint.Transport.HttpMethod;
        if (string.Equals(method, HttpMethod.Get.Method, StringComparison.OrdinalIgnoreCase)
            || string.Equals(method, HttpMethod.Head.Method, StringComparison.OrdinalIgnoreCase)
            || string.Equals(method, HttpMethod.Options.Method, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string route = endpoint.Transport.RouteTemplate ?? string.Empty;
        int queryIdx = route.IndexOf('?', StringComparison.Ordinal);
        if (queryIdx >= 0)
        {
            route = route[..queryIdx];
        }

        foreach (string rawSegment in route.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string segment = rawSegment.Trim('{', '}');
            if (SessionTerminatingRouteSegments.Contains(segment))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMutatingHttpMethod(string? httpMethod)
    {
        if (string.IsNullOrWhiteSpace(httpMethod))
        {
            return false;
        }

        return !string.Equals(httpMethod, HttpMethod.Get.Method, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(httpMethod, HttpMethod.Head.Method, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(httpMethod, HttpMethod.Options.Method, StringComparison.OrdinalIgnoreCase);
    }

    private static void RecordHttpStatusCounters(
        int statusCode,
        ref int passedAuth,
        ref int reachedValidation,
        ref int reachedHandler)
    {
        if (statusCode != StatusCodes.Status401Unauthorized && statusCode != StatusCodes.Status403Forbidden)
        {
            passedAuth++;
        }

        if (statusCode is StatusCodes.Status400BadRequest or StatusCodes.Status422UnprocessableEntity)
        {
            reachedValidation++;
        }

        if (statusCode is (>= 200 and < 300) or StatusCodes.Status404NotFound or StatusCodes.Status409Conflict or >= 500)
        {
            reachedHandler++;
        }
    }

    private async Task<SecurityAuthEnvelope?> TryAuthenticateOwnerAsync(
        ISecurityAuthAdapter authAdapter,
        MApiSecurityEndpointNode endpoint,
        IServiceProvider hostServices,
        HttpClient client,
        CancellationToken cancellationToken)
    {
        if (!authAdapter.SupportsPersona(SecurityPersonaDescriptor.AuthorizedOwner))
        {
            return null;
        }

        try
        {
            IReadOnlyList<string> requiredPermissions = endpoint.EndpointAuth.Permissions.Count > 0
                ? endpoint.EndpointAuth.Permissions
                    .Select(static p => p.PermissionName)
                    .Where(static n => !string.IsNullOrWhiteSpace(n))
                    .ToList()
                : [];

            SecurityAuthEnvelope envelope = await authAdapter
                .AuthenticateAsync(
                    new SecurityPersonaAuthRequest
                    {
                        Persona = SecurityPersonaDescriptor.AuthorizedOwner,
                        Endpoint = endpoint,
                        HostServices = hostServices,
                        TenantId = "tenant-a",
                        HeaderTenantId = "tenant-a",
                        UserId = "user-a",
                        HttpClient = client,
                        RequiredRoles = endpoint.EndpointAuth.Roles,
                        RequiredPermissions = requiredPermissions
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            return envelope.IsSupported ? envelope : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[ValidationCoverageRunner] Failed to authenticate AuthorizedOwner for '{EndpointId}' via '{Scheme}': {Message}",
                endpoint.EndpointId,
                authAdapter.SchemeName,
                ex.Message);
            return null;
        }
    }

    private async Task<bool> TryRecoverOwnerSessionSafeAsync(
        ISecurityAuthAdapter authAdapter,
        IServiceProvider hostServices,
        string reason,
        CancellationToken cancellationToken)
    {
        try
        {
            bool recovered = await authAdapter
                .TryRecoverOwnerSessionAsync(hostServices, cancellationToken)
                .ConfigureAwait(false);
            _logger.LogDebug(
                "[ValidationCoverageRunner] Owner session recovery ({Reason}) via '{Scheme}' returned {Recovered}.",
                reason,
                authAdapter.SchemeName,
                recovered);
            return recovered;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[ValidationCoverageRunner] Owner session recovery ({Reason}) via '{Scheme}' failed: {Message}",
                reason,
                authAdapter.SchemeName,
                ex.Message);
            return false;
        }
    }

    private async Task<bool> IsReadOnlyOwnerCanaryAliveAsync(
        HttpClient client,
        string canaryUrl,
        SecurityAuthEnvelope ownerEnvelope,
        CancellationToken cancellationToken)
    {
        try
        {
            using HttpRequestMessage canaryRequest = new(HttpMethod.Get, canaryUrl);
            ownerEnvelope.ApplyTo(canaryRequest);
            using HttpResponseMessage response = await client
                .SendAsync(canaryRequest, cancellationToken)
                .ConfigureAwait(false);
            return response.StatusCode != HttpStatusCode.Unauthorized;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[ValidationCoverageRunner] Read-only owner canary probe '{CanaryUrl}' failed: {Message}",
                canaryUrl,
                ex.Message);
            return true;
        }
    }

    private static async Task<MutationAttemptOutcome> SendBoundaryMutationAsync(
        HttpClient client,
        BoundaryMutationCase mutation,
        string probeId,
        SecurityAuthEnvelope? ownerEnvelope,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = BuildHttpRequest(mutation, probeId, ownerEnvelope);
        using HttpResponseMessage response = await client
            .SendAsync(request, cancellationToken)
            .ConfigureAwait(false);

        int statusCode = (int)response.StatusCode;
        string rawBody = statusCode >= 500
            ? await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
            : string.Empty;

        return new MutationAttemptOutcome(statusCode, response.StatusCode, rawBody);
    }

    private readonly record struct MutationAttemptOutcome(
        int StatusCode,
        HttpStatusCode StatusCodeEnum,
        string RawBody);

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
                MSecurityFinding finding = CreateRuntimeFinding(endpoint, crash);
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
                        MSecurityFinding rangeFinding = CreateRuntimeFinding(endpoint, pairwise);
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
                // redundant shadowed pairwise MSEC003 finding so the uninvolved second field is never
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
                runtimeFindings.Add(CreateRuntimeFinding(endpoint, pairwise));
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

    private async Task<List<ObservedBoundaryCrash>> ApplyBaselineAblationIfNeededAsync(
        HttpClient client,
        ISecurityTestHostContext hostContext,
        MApiSecurityEndpointNode endpoint,
        List<ObservedBoundaryCrash> endpointCrashes,
        SecurityAuthEnvelope? ownerEnvelope,
        CancellationToken cancellationToken)
    {
        List<ObservedBoundaryCrash> singleBodyCrashes = endpointCrashes
            .Where(static c => !IsPairwiseMutation(c.Mutation)
                && string.Equals(c.Mutation.TargetSource, "Body", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(c.Mutation.JsonPayload))
            .ToList();

        HashSet<string> distinctSingleBodyFields = singleBodyCrashes
            .Select(static c => c.Mutation.TargetField)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (distinctSingleBodyFields.Count < 2)
        {
            return endpointCrashes;
        }

        JsonObject? baselineObj = _extractor.BuildBaselinePayload(endpoint);
        if (baselineObj is null || baselineObj.Count == 0)
        {
            return endpointCrashes;
        }

        string requestUrl = singleBodyCrashes[0].Mutation.RequestPathAndQuery;
        string httpMethod = endpoint.Transport.HttpMethod;
        string baselineProbeId = MiddlewareLifecycleProbe.CreateProbeId();
        string baselinePayload = baselineObj.ToJsonString();

        string? baselineSignature = null;
        string? baselineDiagnostics = null;
        bool baselineCrashed = false;

        try
        {
            using HttpRequestMessage baseReq = new(new HttpMethod(httpMethod), requestUrl)
            {
                Content = new StringContent(baselinePayload, Encoding.UTF8, "application/json")
            };
            baseReq.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, baselineProbeId);
            ownerEnvelope?.ApplyTo(baseReq);
            using HttpResponseMessage baseResp = await client.SendAsync(baseReq, cancellationToken).ConfigureAwait(false);
            int baseStatus = (int)baseResp.StatusCode;
            if (baseStatus >= 500)
            {
                baselineCrashed = true;
                string baseBody = await ReadTruncatedBodyAsync(baseResp, cancellationToken).ConfigureAwait(false);
                baselineDiagnostics = MiddlewareLifecycleProbe.TryFindProbeException(hostContext, baselineProbeId);
                baselineSignature = ComputeFailureSignature(baseStatus, exceptionTypeName: null, baseBody, _logger);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[ValidationCoverageRunner] Baseline causal check crashed on {EndpointId}: {Message}",
                endpoint.EndpointId,
                ex.Message);
            baselineCrashed = true;
            baselineDiagnostics = $"ServerException={ex.GetType().Name}: {Truncate(ex.Message, 280)}";
            baselineSignature = ComputeFailureSignature(500, ex.GetType().Name, ex.Message, _logger);
        }

        if (!baselineCrashed || string.IsNullOrWhiteSpace(baselineSignature))
        {
            return endpointCrashes;
        }

        // Baseline itself crashed: isolate single causal string field via generic ablation.
        List<string> stringKeys = [];
        foreach (KeyValuePair<string, JsonNode?> kv in baselineObj)
        {
            if (kv.Value is JsonValue jv && jv.TryGetValue<string>(out _))
            {
                stringKeys.Add(kv.Key);
            }
        }

        string? isolatedField = null;
        foreach (string key in stringKeys)
        {
            string currentVal = baselineObj[key]?.ToString() ?? string.Empty;
            foreach (string candidate in SafeAblationStringCandidates)
            {
                if (string.Equals(currentVal, candidate, StringComparison.Ordinal))
                {
                    continue;
                }

                JsonObject? clone = JsonNode.Parse(baselinePayload)?.AsObject();
                if (clone is null)
                {
                    continue;
                }

                clone[key] = candidate;
                try
                {
                    using HttpRequestMessage ablationReq = new(new HttpMethod(httpMethod), requestUrl)
                    {
                        Content = new StringContent(clone.ToJsonString(), Encoding.UTF8, "application/json")
                    };
                    ownerEnvelope?.ApplyTo(ablationReq);
                    using HttpResponseMessage ablationResp = await client
                        .SendAsync(ablationReq, cancellationToken)
                        .ConfigureAwait(false);
                    if ((int)ablationResp.StatusCode < 500)
                    {
                        isolatedField = ResolveFieldDisplayName(endpoint, key);
                        break;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(
                        ex,
                        "[ValidationCoverageRunner] Ablation probe for field '{Field}' on {EndpointId} still threw {ExceptionType}: {Message}",
                        key,
                        endpoint.EndpointId,
                        ex.GetType().Name,
                        ex.Message);
                }
            }

            if (isolatedField is not null)
            {
                break;
            }
        }

        List<ObservedBoundaryCrash> filtered = [];
        bool addedFallbackBaseline = false;
        foreach (ObservedBoundaryCrash crash in endpointCrashes)
        {
            bool matchesBaseline = string.Equals(crash.FailureSignature, baselineSignature, StringComparison.OrdinalIgnoreCase);
            if (!matchesBaseline)
            {
                filtered.Add(crash);
                continue;
            }

            if (isolatedField is not null)
            {
                if (string.Equals(crash.Mutation.TargetField, isolatedField, StringComparison.OrdinalIgnoreCase))
                {
                    filtered.Add(crash with { CausalAttribution = "VerifiedByBaselineAblation" });
                }

                continue;
            }

            if (!addedFallbackBaseline)
            {
                addedFallbackBaseline = true;
                BoundaryMutationCase baselineMutation = new()
                {
                    EndpointId = crash.Mutation.EndpointId,
                    HttpMethod = crash.Mutation.HttpMethod,
                    RequestPathAndQuery = crash.Mutation.RequestPathAndQuery,
                    MutationKind = "BaselinePayload",
                    TargetField = "BaselinePayload",
                    TargetSource = "Body",
                    JsonPayload = baselinePayload,
                    Description = "Unmutated baseline payload triggered HTTP 5xx"
                };
                filtered.Add(crash with
                {
                    Mutation = baselineMutation,
                    ProbeDiagnostics = crash.ProbeDiagnostics ?? baselineDiagnostics,
                    CausalAttribution = "UnmutatedBaselineCrashed"
                });
            }
        }

        return filtered.Count > 0 ? filtered : endpointCrashes;
    }

    private static string ResolveFieldDisplayName(MApiSecurityEndpointNode endpoint, string jsonKey)
    {
        MFieldConstraintDescriptor? matched = endpoint.ValidationAndStorage.FieldConstraints
            .FirstOrDefault(f => string.Equals(f.FieldPath, jsonKey, StringComparison.OrdinalIgnoreCase));
        return matched?.FieldPath ?? (jsonKey.Length > 0 ? char.ToUpperInvariant(jsonKey[0]) + jsonKey[1..] : jsonKey);
    }

    private sealed record ObservedBoundaryCrash(
        BoundaryMutationCase Mutation,
        string StatusSummary,
        string ResponseSnippet,
        string FailureSignature,
        string ProbeId,
        string? ProbeDiagnostics,
        string? TopAppFrame,
        bool LeaksStackTrace,
        bool EscapedUnhandled,
        string? CausalAttribution = null);

    private static HttpRequestMessage BuildHttpRequest(
        BoundaryMutationCase mutation,
        string probeId,
        SecurityAuthEnvelope? ownerEnvelope = null)
    {
        HttpMethod method = new(mutation.HttpMethod);
        HttpRequestMessage request = new(method, mutation.RequestPathAndQuery);
        request.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, probeId);
        if (mutation.JsonPayload is not null)
        {
            string effectivePayload = RefreshPlaceholderCreateIdIfNeeded(mutation);
            request.Content = new StringContent(effectivePayload, Encoding.UTF8, "application/json");
        }

        ownerEnvelope?.ApplyTo(request);
        return request;
    }

    private static string RefreshPlaceholderCreateIdIfNeeded(BoundaryMutationCase mutation)
    {
        if (!string.Equals(mutation.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(mutation.JsonPayload)
            || string.Equals(mutation.TargetField, "Id", StringComparison.OrdinalIgnoreCase)
            || !mutation.JsonPayload.Contains("22222222-2222-2222-2222-222222222222", StringComparison.Ordinal))
        {
            return mutation.JsonPayload ?? string.Empty;
        }

        try
        {
            JsonNode? parsed = JsonNode.Parse(mutation.JsonPayload);
            if (parsed is JsonObject obj)
            {
                string? idKey = null;
                foreach (KeyValuePair<string, JsonNode?> kvp in obj)
                {
                    if (string.Equals(kvp.Key, "id", StringComparison.OrdinalIgnoreCase)
                        && kvp.Value is JsonValue val
                        && val.TryGetValue<string>(out string? strVal)
                        && string.Equals(strVal, "22222222-2222-2222-2222-222222222222", StringComparison.OrdinalIgnoreCase))
                    {
                        idKey = kvp.Key;
                        break;
                    }
                }

                if (idKey is not null)
                {
                    obj[idKey] = Guid.NewGuid().ToString("D");
                    return obj.ToJsonString();
                }
            }
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ValidationCoverageRunner] Could not refresh placeholder POST id on {EndpointId}: {Message}",
                mutation.EndpointId,
                ex.Message);
        }

        return mutation.JsonPayload;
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
        ObservedBoundaryCrash crash)
    {
        BoundaryMutationCase mutation = crash.Mutation;
        string payloadPreview = mutation.JsonPayload is not null
            ? Truncate(mutation.JsonPayload, 240)
            : "(none)";

        string combinedDiagnostics = string.IsNullOrWhiteSpace(crash.ProbeDiagnostics)
            ? crash.ResponseSnippet
            : $"{crash.ProbeDiagnostics} {crash.ResponseSnippet}";

        bool isDownstreamMethodUnimplemented = !crash.LeaksStackTrace
            && RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(combinedDiagnostics, crash.ResponseSnippet);
        string? missingObject = null;
        bool isSchemaGap = !crash.LeaksStackTrace
            && !isDownstreamMethodUnimplemented
            && RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(crash.ResponseSnippet, combinedDiagnostics, out missingObject);
        bool isDownstreamUnavailable = !crash.LeaksStackTrace
            && !isDownstreamMethodUnimplemented
            && !isSchemaGap
            && RuntimeFailureClassifier.IsDownstreamUnavailable(500, crash.ResponseSnippet, combinedDiagnostics);

        string cause = isDownstreamMethodUnimplemented
            ? "DownstreamMethodUnimplemented"
            : isSchemaGap
                ? "SchemaProvisioningGap"
                : isDownstreamUnavailable
                    ? "DownstreamUnavailable"
                    : "ApplicationUnhandledError";

        MSecuritySeverity severity = (isSchemaGap || isDownstreamUnavailable)
            ? MSecuritySeverity.Info
            : isDownstreamMethodUnimplemented
                ? MSecuritySeverity.Medium
                : (crash.LeaksStackTrace || crash.EscapedUnhandled)
                    ? MSecuritySeverity.High
                    : MSecuritySeverity.Medium;

        List<string> evidenceParts =
        [
            $"ProbeId={crash.ProbeId}",
            $"Cause={cause}"
        ];

        if (isSchemaGap)
        {
            evidenceParts.Add($"MissingObject={(string.IsNullOrWhiteSpace(missingObject) ? "unknown" : missingObject)}");
        }

        evidenceParts.Add($"Field={mutation.TargetField}");
        evidenceParts.Add($"Mutation={mutation.MutationKind}");
        evidenceParts.Add($"Url={mutation.RequestPathAndQuery}");
        evidenceParts.Add($"Payload={payloadPreview}");
        evidenceParts.Add($"Failure={crash.StatusSummary}");
        evidenceParts.Add($"Detail={crash.ResponseSnippet}");
        evidenceParts.Add($"LeakedStackTrace={crash.LeaksStackTrace}");

        if (!string.IsNullOrWhiteSpace(crash.CausalAttribution))
        {
            evidenceParts.Add($"CausalAttribution={crash.CausalAttribution}");
        }

        if (!string.IsNullOrWhiteSpace(crash.ProbeDiagnostics))
        {
            evidenceParts.Add(crash.ProbeDiagnostics);
        }

        if (!string.IsNullOrWhiteSpace(crash.TopAppFrame))
        {
            evidenceParts.Add($"TopAppFrame={crash.TopAppFrame}");
        }

        string message = isSchemaGap
            ? $"{endpoint.EndpointId}: database schema provisioning gap — missing object '{(string.IsNullOrWhiteSpace(missingObject) ? "unknown" : missingObject)}' caused {crash.StatusSummary} during boundary probe."
            : isDownstreamMethodUnimplemented
                ? $"{endpoint.EndpointId}: Downstream gRPC method is unimplemented (StatusCode=Unimplemented), causing {crash.StatusSummary}."
                : isDownstreamUnavailable
                    ? $"{endpoint.EndpointId}: downstream dependency unavailable ({crash.StatusSummary}) during boundary probe."
                    : $"Boundary mutation '{mutation.MutationKind}' on '{mutation.TargetField}' caused {crash.StatusSummary} at '{mutation.HttpMethod} {mutation.RequestPathAndQuery}'.";

        return new MSecurityFinding
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = severity,
            OwaspApiCategory = "API4:2023",
            OwaspTop10Category = "A10:2025",
            CweId = crash.LeaksStackTrace ? "CWE-209" : (isSchemaGap || isDownstreamMethodUnimplemented || isDownstreamUnavailable ? "CWE-755" : "CWE-20"),
            EndpointId = endpoint.EndpointId,
            LocationType = endpoint.Transport.ControllerTypeName,
            LocationMember = mutation.TargetField,
            Message = message,
            Evidence = string.Join("; ", evidenceParts),
            IsRuntimeFinding = true,
            IsSuppressedByBaseline = false
        };
    }

    private static bool ContainsStackTrace(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        foreach (string marker in StackTraceMarkers)
        {
            if (body.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string? TryExtractTopAppFrame(Exception ex)
    {
        StackTrace trace = new(ex, fNeedFileInfo: true);
        StackFrame[]? frames = trace.GetFrames();
        if (frames is null || frames.Length == 0)
        {
            return null;
        }

        foreach (StackFrame frame in frames)
        {
            MethodBase? method = frame.GetMethod();
            string? typeName = method?.DeclaringType?.FullName;
            if (string.IsNullOrWhiteSpace(typeName) || IsFrameworkNamespace(typeName))
            {
                continue;
            }

            string? fileName = frame.GetFileName();
            int line = frame.GetFileLineNumber();
            string methodLabel = $"{typeName}.{method?.Name}";
            return !string.IsNullOrWhiteSpace(fileName) && line > 0
                ? $"{methodLabel} ({Path.GetFileName(fileName)}:{line})"
                : methodLabel;
        }

        return null;
    }

    private static string? TryExtractTopAppFrameFromBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        foreach (Match match in StackFrameLineRegex.Matches(body))
        {
            string frame = match.Groups["frame"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(frame) && !IsFrameworkNamespace(frame))
            {
                return Truncate(frame, 180);
            }
        }

        return null;
    }

    private static bool IsFrameworkNamespace(string name)
        => name.StartsWith("System.", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.", StringComparison.Ordinal)
            || name.StartsWith("Muonroi.SecurityTesting.", StringComparison.Ordinal);

    private static string Truncate(string? input, int maxChars)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        return input.Length <= maxChars ? input : input[..maxChars] + "...";
    }
}
