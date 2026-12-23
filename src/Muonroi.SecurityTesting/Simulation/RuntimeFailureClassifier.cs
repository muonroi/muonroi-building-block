using Muonroi.SecurityTesting.Mesh;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Shared, framework-agnostic classifier distinguishing graceful downstream unavailability (HTTP 503 / <c>INFRA_*</c>),
/// database schema provisioning gaps (<c>Invalid object name</c>, <c>42P01</c>, <c>no such table</c>),
/// virtual gRPC stub contract artifacts, and DI service registration gaps (<c>DependencyResolutionException</c>,
/// <c>Unable to resolve service for type</c>) from genuine unhandled application 500 errors.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public static class RuntimeFailureClassifier
{
    private static readonly Regex SqlServerMissingObjectRegex = new(
        @"Invalid\s+(?:object|column)\s+name\s+'([^']+)'",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PostgresMissingObjectRegex = new(
        @"(?:relation|column)\s+""([^""]+)""\s+does\s+not\s+exist",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SqliteMissingObjectRegex = new(
        @"no\s+such\s+(?:table|column):\s*([^\s;,'""\)]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MySqlMissingTableRegex = new(
        @"Table\s+'([^']+)'\s+doesn't\s+exist",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MySqlUnknownColumnRegex = new(
        @"Unknown\s+column\s+'([^']+)'",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AutofacCannotResolveParameterRegex = new(
        @"Cannot\s+resolve\s+parameter\s+'([^']+)'",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AutofacServiceNotRegisteredRegex = new(
        @"The\s+requested\s+service\s+'([^']+)'\s+has\s+not\s+been\s+registered",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MsDiUnableToResolveRegex = new(
        @"Unable\s+to\s+resolve\s+service\s+for\s+type\s+'([^']+)'",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MsDiNoServiceRegisteredRegex = new(
        @"No\s+service\s+for\s+type\s+'([^']+)'\s+has\s+been\s+registered",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AutofacNoConstructorsRegex = new(
        @"None\s+of\s+the\s+constructors\s+found(?:\s+with\s+'[^']+')?\s+on\s+type\s+'([^']+)'",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SimpleIdentifierRegex = new(
        @"^[A-Za-z_@][A-Za-z0-9_]*$",
        RegexOptions.Compiled);

    private static readonly Regex PascalSubwordRegex = new(
        @"[A-Z]+(?=[A-Z][a-z]|\d|\b)|[A-Z]?[a-z]+|\d+",
        RegexOptions.Compiled);

    private static readonly HashSet<string> GenericStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "App",
        "Application",
        "Async",
        "Builder",
        "Client",
        "Common",
        "Config",
        "Configuration",
        "Consumer",
        "Context",
        "Controller",
        "Core",
        "Default",
        "Dispatcher",
        "Enabled",
        "Factory",
        "Feature",
        "Features",
        "Generic",
        "Handler",
        "Infrastructure",
        "Integration",
        "Integrations",
        "Manager",
        "Middleware",
        "Module",
        "Modules",
        "Options",
        "Processor",
        "Provider",
        "Publisher",
        "Repository",
        "Resolver",
        "Service",
        "Services",
        "Setting",
        "Settings",
        "Store",
        "System"
    };

    private static readonly string[] DownstreamUnavailableMarkers =
    [
        "INFRA_",
        "UNAVAILABLE",
        "Error connecting to subchannel",
        "subchannel",
        "ServiceUnavailable"
    ];

    private static readonly string[] VirtualDownstreamContractArtifactMarkers =
    [
        "FormatException",
        "Unrecognized Guid format",
        "ArgumentException",
        "ArgumentNullException",
        "ArgumentOutOfRangeException",
        "InvalidProtocolBufferException",
        "NullReferenceException"
    ];

    private static readonly string[] LocalInputDecodeMarkers =
    [
        "not a valid Base-64 string",
        "FromBase64String",
        "FromBase64CharArray",
        "Convert.FromBase64"
    ];

    private static readonly string[] AuthMiddlewareGrpcMethodTokens =
    [
        "VerifyToken",
        "ValidateToken",
        "Introspect",
        "Authenticate",
        "CheckPermission",
        "Authorize"
    ];

    internal static long GetVirtualGrpcInterceptCount(ISecurityTestHostContext hostContext)
    {
        VirtualGrpcDownstreamHandler? handler = hostContext.Services.GetService<VirtualGrpcDownstreamHandler>();
        return handler is not null ? handler.TotalInterceptedCalls : 0L;
    }

    internal static IReadOnlyList<CapturedGrpcCallRecord> GetVirtualGrpcCallsSince(
        ISecurityTestHostContext hostContext,
        long interceptCountBefore)
    {
        VirtualGrpcDownstreamHandler? handler = hostContext.Services.GetService<VirtualGrpcDownstreamHandler>();
        if (handler is null)
        {
            return [];
        }

        long countAfter = handler.TotalInterceptedCalls;
        if (countAfter <= interceptCountBefore)
        {
            return [];
        }

        IReadOnlyList<CapturedGrpcCallRecord> captured = handler.CapturedCalls;
        if (captured.Count == 0)
        {
            return [];
        }

        long rawDelta = countAfter - interceptCountBefore;
        int takeCount = (int)Math.Min(rawDelta, captured.Count);
        int startIndex = captured.Count - takeCount;
        List<CapturedGrpcCallRecord> slice = new(takeCount);
        for (int i = startIndex; i < captured.Count; i++)
        {
            slice.Add(captured[i]);
        }

        return slice;
    }

    internal static bool IsVirtualDownstreamContractArtifact(
        bool hitVirtualGrpcDownstream,
        int statusCode,
        string? responseBody,
        string? diagnostics)
        => IsVirtualDownstreamContractArtifact(
            hitVirtualGrpcDownstream,
            statusCode,
            responseBody,
            diagnostics,
            interceptedCalls: null);

    internal static bool IsVirtualDownstreamContractArtifact(
        bool hitVirtualGrpcDownstream,
        int statusCode,
        string? responseBody,
        string? diagnostics,
        IReadOnlyList<CapturedGrpcCallRecord>? interceptedCalls)
    {
        // Strict invariant: without a virtualized downstream gRPC call during this specific request trace,
        // a 5xx/FormatException can NEVER be attributed to a VirtualDownstreamContractArtifact.
        if (!hitVirtualGrpcDownstream || statusCode < 500)
        {
            return false;
        }

        if (interceptedCalls is { Count: 0 })
        {
            return false;
        }

        // If the failure is unmistakably a local input Base64 decode error and the only virtualized gRPC
        // calls observed during this request were auth/token-verification middleware hops (not business
        // downstream calls), keep it as an unhandled application error rather than a stub artifact.
        if (IsLocalInputDecodeFailure(responseBody, diagnostics)
            && interceptedCalls is { Count: > 0 }
            && AreAllAuthMiddlewareGrpcCalls(interceptedCalls))
        {
            return false;
        }

        foreach (string marker in VirtualDownstreamContractArtifactMarkers)
        {
            if ((!string.IsNullOrWhiteSpace(diagnostics) && diagnostics.Contains(marker, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(responseBody) && responseBody.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLocalInputDecodeFailure(string? responseBody, string? diagnostics)
    {
        foreach (string marker in LocalInputDecodeMarkers)
        {
            if ((!string.IsNullOrWhiteSpace(diagnostics) && diagnostics.Contains(marker, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(responseBody) && responseBody.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AreAllAuthMiddlewareGrpcCalls(IReadOnlyList<CapturedGrpcCallRecord> interceptedCalls)
    {
        foreach (CapturedGrpcCallRecord call in interceptedCalls)
        {
            string path = call.GrpcPath ?? string.Empty;
            bool isAuthHop = false;
            foreach (string token in AuthMiddlewareGrpcMethodTokens)
            {
                if (path.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    isAuthHop = true;
                    break;
                }
            }

            if (!isAuthHop)
            {
                return false;
            }
        }

        return interceptedCalls.Count > 0;
    }

    internal static bool IsDownstreamUnavailable(
        int statusCode,
        string? responseBody,
        string? diagnostics)
    {
        if (statusCode == StatusCodes.Status503ServiceUnavailable)
        {
            return true;
        }

        if (statusCode < 500)
        {
            return false;
        }

        return ContainsDownstreamMarker(responseBody) || ContainsDownstreamMarker(diagnostics);
    }

    internal static bool TryDetectSchemaProvisioningGap(
        string? responseBody,
        string? diagnostics,
        out string? missingObject)
    {
        if (TryMatchSchemaGap(diagnostics, out missingObject)
            || TryMatchSchemaGap(responseBody, out missingObject))
        {
            return true;
        }

        missingObject = null;
        return false;
    }

    /// <summary>
    /// Detects dependency injection (DI) container service registration gaps from HTTP response bodies or exception text
    /// (covering Autofac and <c>Microsoft.Extensions.DependencyInjection</c>), extracting the full untruncated missing
    /// service CLR type and any correlated disabled configuration flags (for example <c>EventBus:Enabled=false</c>).
    /// </summary>
    /// <param name="responseBody">Optional HTTP response body text.</param>
    /// <param name="exceptionText">Optional exception or probe diagnostic text.</param>
    /// <param name="configuration">Optional host configuration scanned for matching <c>*:Enabled=false</c> flags.</param>
    /// <param name="missingService">When detected, receives the full untruncated missing service CLR type name.</param>
    /// <param name="disabledConfigFlags">When correlated disabled feature flags exist in <paramref name="configuration"/>, receives a sorted comma-separated list of <c>Key=false</c> entries.</param>
    /// <returns><see langword="true"/> when a DI service registration gap was detected; otherwise <see langword="false"/>.</returns>
    public static bool TryDetectServiceRegistrationGap(
        string? responseBody,
        string? exceptionText,
        IConfiguration? configuration,
        out string? missingService,
        out string? disabledConfigFlags)
    {
        missingService = null;
        disabledConfigFlags = null;

        if (TryExtractPrimaryMissingService(exceptionText, out string? primaryFromEx))
        {
            missingService = primaryFromEx;
        }
        else if (TryExtractPrimaryMissingService(responseBody, out string? primaryFromBody))
        {
            missingService = primaryFromBody;
        }
        else if (TryExtractConstructorMissingService(exceptionText, out string? ctorFromEx))
        {
            missingService = ctorFromEx;
        }
        else if (TryExtractConstructorMissingService(responseBody, out string? ctorFromBody))
        {
            missingService = ctorFromBody;
        }
        else if (ContainsGenericDiFailureMarker(exceptionText) || ContainsGenericDiFailureMarker(responseBody))
        {
            missingService = "unknown";
        }
        else
        {
            return false;
        }

        disabledConfigFlags = FindDisabledConfigFlags(configuration, missingService);
        return true;
    }

    /// <summary>
    /// Walks the full exception chain (including nested <see cref="Exception.InnerException"/> and
    /// <see cref="AggregateException.InnerExceptions"/>) and formats a concise summary that places
    /// <c>ServiceRegistrationGap(MissingService=&lt;FullTypeName&gt;...)</c> at the very beginning before any
    /// truncation so the missing DI interface name is never lost.
    /// </summary>
    /// <param name="ex">The exception to summarize.</param>
    /// <param name="configuration">Optional host configuration used to correlate disabled <c>*:Enabled=false</c> flags.</param>
    /// <returns>An untruncated DI summary when <paramref name="ex"/> is a DI registration failure; otherwise the formatted root exception summary.</returns>
    public static string FormatUntruncatedDiSummary(Exception ex, IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(ex);

        string fullChainText = CollectExceptionChainText(ex);
        Exception root = GetRootException(ex);
        string rootDetail = ReferenceEquals(root, ex)
            ? $"{ex.GetType().Name}: {Truncate(ex.Message, 220)}"
            : $"{ex.GetType().Name} -> {root.GetType().Name}: {Truncate(root.Message, 200)}";

        if (TryDetectServiceRegistrationGap(
            responseBody: null,
            exceptionText: fullChainText,
            configuration: configuration,
            out string? missingService,
            out string? disabledConfigFlags))
        {
            string missingLabel = string.IsNullOrWhiteSpace(missingService) ? "unknown" : missingService;
            string flagsSegment = string.IsNullOrWhiteSpace(disabledConfigFlags)
                ? string.Empty
                : $"; DisabledConfigFlags={disabledConfigFlags}";
            return $"ServiceRegistrationGap(MissingService={missingLabel}{flagsSegment}) — {rootDetail}";
        }

        return rootDetail;
    }

    internal static string CollectExceptionChainText(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);

        StringBuilder sb = new(512);
        Queue<Exception> queue = new();
        HashSet<Exception> visited = new(ReferenceEqualityComparer.Instance);
        queue.Enqueue(ex);
        int inspected = 0;

        while (queue.Count > 0 && inspected++ < 24)
        {
            Exception current = queue.Dequeue();
            if (!visited.Add(current))
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append(" --> ");
            }

            sb.Append(current.GetType().FullName ?? current.GetType().Name);
            if (!string.IsNullOrWhiteSpace(current.Message))
            {
                sb.Append(": ").Append(current.Message);
            }

            if (current is AggregateException agg)
            {
                foreach (Exception inner in agg.InnerExceptions)
                {
                    queue.Enqueue(inner);
                }
            }
            else if (current.InnerException is not null)
            {
                queue.Enqueue(current.InnerException);
            }
        }

        return sb.ToString();
    }

    private static bool TryExtractPrimaryMissingService(string? text, out string? missingService)
    {
        missingService = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        Match m = AutofacCannotResolveParameterRegex.Match(text);
        if (m.Success)
        {
            missingService = NormalizeMissingServiceType(m.Groups[1].Value);
            return !string.IsNullOrWhiteSpace(missingService);
        }

        m = AutofacServiceNotRegisteredRegex.Match(text);
        if (m.Success)
        {
            missingService = NormalizeMissingServiceType(m.Groups[1].Value);
            return !string.IsNullOrWhiteSpace(missingService);
        }

        m = MsDiUnableToResolveRegex.Match(text);
        if (m.Success)
        {
            missingService = NormalizeMissingServiceType(m.Groups[1].Value);
            return !string.IsNullOrWhiteSpace(missingService);
        }

        m = MsDiNoServiceRegisteredRegex.Match(text);
        if (m.Success)
        {
            missingService = NormalizeMissingServiceType(m.Groups[1].Value);
            return !string.IsNullOrWhiteSpace(missingService);
        }

        return false;
    }

    private static bool TryExtractConstructorMissingService(string? text, out string? missingService)
    {
        missingService = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        Match m = AutofacNoConstructorsRegex.Match(text);
        if (m.Success)
        {
            missingService = NormalizeMissingServiceType(m.Groups[1].Value);
            return !string.IsNullOrWhiteSpace(missingService);
        }

        return false;
    }

    private static bool ContainsGenericDiFailureMarker(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        // Only match explicit unregistered-component markers; bare DependencyResolutionException also wraps
        // runtime exceptions thrown inside constructor bodies (e.g., InvalidOperationException) which are not
        // missing DI service registrations.
        return text.Contains("ComponentNotRegisteredException", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeMissingServiceType(string rawCaptured)
    {
        string trimmed = rawCaptured.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        int bracketDepth = 0;
        int lastDepthZeroSpace = -1;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c is '<' or '[')
            {
                bracketDepth++;
            }
            else if (c is '>' or ']')
            {
                if (bracketDepth > 0)
                {
                    bracketDepth--;
                }
            }
            else if (char.IsWhiteSpace(c) && bracketDepth == 0)
            {
                lastDepthZeroSpace = i;
            }
        }

        if (lastDepthZeroSpace > 0 && lastDepthZeroSpace + 1 < trimmed.Length)
        {
            string trailing = trimmed[(lastDepthZeroSpace + 1)..].Trim();
            if (SimpleIdentifierRegex.IsMatch(trailing))
            {
                return trimmed[..lastDepthZeroSpace].Trim();
            }
        }

        return trimmed;
    }

    private static string? FindDisabledConfigFlags(IConfiguration? configuration, string? missingService)
    {
        if (configuration is null
            || string.IsNullOrWhiteSpace(missingService)
            || string.Equals(missingService, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        HashSet<string> serviceTokens = ExtractServiceMatchTokens(missingService);
        if (serviceTokens.Count == 0)
        {
            return null;
        }

        SortedSet<string> matchedFlags = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string?> kv in configuration.AsEnumerable())
        {
            if (string.IsNullOrWhiteSpace(kv.Key)
                || !string.Equals(kv.Value?.Trim(), "false", StringComparison.OrdinalIgnoreCase)
                || !kv.Key.EndsWith(":Enabled", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string sectionPath = kv.Key[..^":Enabled".Length];
            string[] segments = sectionPath.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length == 0)
            {
                continue;
            }

            bool matched = false;
            foreach (string segment in segments)
            {
                if (segment.Length < 2 || GenericStopWords.Contains(segment))
                {
                    continue;
                }

                if (serviceTokens.Contains(segment))
                {
                    matched = true;
                    break;
                }

                if (segment.Length >= 4)
                {
                    foreach (string token in serviceTokens)
                    {
                        if (token.Contains(segment, StringComparison.OrdinalIgnoreCase))
                        {
                            matched = true;
                            break;
                        }
                    }

                    if (matched)
                    {
                        break;
                    }
                }
            }

            if (matched)
            {
                matchedFlags.Add($"{kv.Key}=false");
            }
        }

        return matchedFlags.Count > 0 ? string.Join(", ", matchedFlags) : null;
    }

    private static HashSet<string> ExtractServiceMatchTokens(string missingService)
    {
        HashSet<string> tokens = new(StringComparer.OrdinalIgnoreCase);
        string[] rawParts = missingService.Split(
            ['.', '+', '`', '[', ']', '<', '>', ',', '_', '-', ' ', ':'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string part in rawParts)
        {
            if (part.Length < 2)
            {
                continue;
            }

            if (!GenericStopWords.Contains(part))
            {
                tokens.Add(part);
            }

            // Strip leading 'I' interface prefix (e.g. IEventBus -> EventBus, IOutboxPublisher -> OutboxPublisher)
            string normalized = part.Length >= 3 && part[0] == 'I' && char.IsUpper(part[1])
                ? part[1..]
                : part;

            if (normalized.Length >= 2 && !GenericStopWords.Contains(normalized))
            {
                tokens.Add(normalized);
            }

            foreach (Match subwordMatch in PascalSubwordRegex.Matches(normalized))
            {
                string subword = subwordMatch.Value;
                if (subword.Length >= 4 && !GenericStopWords.Contains(subword))
                {
                    tokens.Add(subword);
                }
            }
        }

        return tokens;
    }

    private static Exception GetRootException(Exception ex)
    {
        Exception current = ex;
        int depth = 0;
        while (depth++ < 24)
        {
            if (current is AggregateException agg && agg.InnerExceptions.Count > 0)
            {
                current = agg.InnerExceptions[0];
            }
            else if (current.InnerException is not null)
            {
                current = current.InnerException;
            }
            else
            {
                break;
            }
        }

        return current;
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLen ? value : value[..maxLen] + "...";
    }

    private static bool ContainsDownstreamMarker(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (string marker in DownstreamUnavailableMarkers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return text.Contains("downstream", StringComparison.OrdinalIgnoreCase)
            && (text.Contains("unreachable", StringComparison.OrdinalIgnoreCase)
                || text.Contains("refused", StringComparison.OrdinalIgnoreCase)
                || text.Contains("unavailable", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryMatchSchemaGap(string? text, out string? missingObject)
    {
        missingObject = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        Match m = SqlServerMissingObjectRegex.Match(text);
        if (m.Success)
        {
            missingObject = m.Groups[1].Value;
            return true;
        }

        m = PostgresMissingObjectRegex.Match(text);
        if (m.Success)
        {
            missingObject = m.Groups[1].Value;
            return true;
        }

        m = SqliteMissingObjectRegex.Match(text);
        if (m.Success)
        {
            missingObject = m.Groups[1].Value;
            return true;
        }

        m = MySqlMissingTableRegex.Match(text);
        if (m.Success)
        {
            missingObject = m.Groups[1].Value;
            return true;
        }

        m = MySqlUnknownColumnRegex.Match(text);
        if (m.Success)
        {
            missingObject = m.Groups[1].Value;
            return true;
        }

        if (text.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase)
            || text.Contains("42P01", StringComparison.OrdinalIgnoreCase)
            || text.Contains("no such table", StringComparison.OrdinalIgnoreCase)
            || (text.Contains("doesn't exist", StringComparison.OrdinalIgnoreCase)
                && text.Contains("table", StringComparison.OrdinalIgnoreCase)))
        {
            missingObject = "unknown";
            return true;
        }

        return false;
    }
}
