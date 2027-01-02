// Public only as cross-package internal contract ([EditorBrowsable(Never)]).
#pragma warning disable CS1591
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

    private static readonly Regex RpcContextTokenRegex = new(
        @"\b(?:g?rpc|RpcException)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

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

    private static readonly string[] DownstreamMethodUnimplementedMarkers =
    [
        "StatusCode=\"Unimplemented\"",
        "StatusCode=Unimplemented",
        "Status(StatusCode=\"Unimplemented\"",
        "gRPC status 12",
        "grpc-status: 12",
        "grpc-status=12"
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

    private static readonly string[] LocalBase64DecodeMarkers =
    [
        "not a valid Base-64 string",
        "FromBase64String",
        "FromBase64CharArray",
        "Convert.FromBase64"
    ];

    private static readonly string[] LocalInputParseMarkers =
    [
        "not a valid Base-64 string",
        "FromBase64String",
        "FromBase64CharArray",
        "Convert.FromBase64",
        "Unrecognized Guid format",
        "Guid should contain 32 digits"
    ];

    private static readonly string[] DownstreamDeserializationFrameMarkers =
    [
        "Google.Protobuf",
        "Grpc.Net.Client",
        "System.Net.Http"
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

    private static readonly string[] PreAuthTenantScopeGrpcTokens =
    [
        "tenant",
        "site",
        "organization"
    ];

    private static readonly string[] PreAuthLookupActionGrpcTokens =
    [
        "verify",
        "validate",
        "check",
        "lookup",
        "resolve",
        "info"
    ];

    public static long GetVirtualGrpcInterceptCount(IServiceProvider? services)
    {
        VirtualGrpcDownstreamHandler? handler = services?.GetService<VirtualGrpcDownstreamHandler>();
        return handler is not null ? handler.TotalInterceptedCalls : 0L;
    }

    public static long GetVirtualGrpcInterceptCount(ISecurityTestHostContext hostContext) =>
        GetVirtualGrpcInterceptCount(hostContext.Services);

    public static IReadOnlyList<CapturedGrpcCallRecord> GetVirtualGrpcCallsForProbe(
        IServiceProvider? services,
        long interceptCountBefore,
        string? probeCorrelationId = null,
        string? probeTraceId = null)
    {
        VirtualGrpcDownstreamHandler? handler = services?.GetService<VirtualGrpcDownstreamHandler>();
        return handler is not null
            ? handler.GetCallsForProbe(interceptCountBefore, probeCorrelationId, probeTraceId)
            : [];
    }

    internal static IReadOnlyList<CapturedGrpcCallRecord> GetVirtualGrpcCallsSince(
        ISecurityTestHostContext hostContext,
        long interceptCountBefore,
        string? probeCorrelationId = null,
        string? probeTraceId = null) =>
        GetVirtualGrpcCallsForProbe(hostContext.Services, interceptCountBefore, probeCorrelationId, probeTraceId);

    /// <summary>
    /// Canonical oracle reason code emitted when an HTTP 5xx occurred on a request whose trace or correlation ID
    /// matches a recorded blocked or escaped outbound call caused by the scan's own network isolation guard.
    /// </summary>
    public const string DependencyBlockedByScanReason = "DependencyBlockedByScan";

    internal static IReadOnlyList<Sandbox.SandboxOutboundHttpRequestRecord>? GetOutboundHttpRequests(
        ISecurityTestHostContext? hostContext)
    {
        if (hostContext is null)
        {
            return null;
        }

        Sandbox.SandboxOutboundHttpSpy? spy = hostContext.Services?.GetService<Sandbox.SandboxOutboundHttpSpy>();
        if (spy is not null)
        {
            return spy.AttemptedRequests;
        }

        if (hostContext.Properties.TryGetValue(Sandbox.SandboxPropertyKeys.OutboundHttpRequests, out object? raw)
            && raw is IReadOnlyList<Sandbox.SandboxOutboundHttpRequestRecord> propList)
        {
            return propList;
        }

        return null;
    }

    public static int GetOutboundHttpRequestSnapshotCount(ISecurityTestHostContext? hostContext)
        => GetOutboundHttpRequests(hostContext)?.Count ?? 0;

    public static int GetOutboundHttpRequestSnapshotCount(IServiceProvider? services)
    {
        Sandbox.SandboxOutboundHttpSpy? spy = services?.GetService<Sandbox.SandboxOutboundHttpSpy>();
        return spy?.AttemptedRequests.Count ?? 0;
    }

    public static bool HasVirtualizedOutboundHttpForProbe(
        ISecurityTestHostContext? hostContext,
        int requestCountBefore,
        string? probeCorrelationId,
        string? probeTraceId)
    {
        IReadOnlyList<Sandbox.SandboxOutboundHttpRequestRecord>? requests = GetOutboundHttpRequests(hostContext);
        return HasVirtualizedOutboundHttpForProbe(requests, requestCountBefore, probeCorrelationId, probeTraceId);
    }

    public static bool HasVirtualizedOutboundHttpForProbe(
        IServiceProvider? services,
        int requestCountBefore,
        string? probeCorrelationId,
        string? probeTraceId)
    {
        Sandbox.SandboxOutboundHttpSpy? spy = services?.GetService<Sandbox.SandboxOutboundHttpSpy>();
        return HasVirtualizedOutboundHttpForProbe(spy?.AttemptedRequests, requestCountBefore, probeCorrelationId, probeTraceId);
    }

    /// <summary>
    /// Returns <see langword="true"/> when a recorded blocked outbound HTTP call (<c>WasBlocked == true</c>) or
    /// recorded outbound escape (<see cref="SecurityOutboundEscapeRecord"/>) matches <paramref name="probeCorrelationId"/>
    /// or <paramref name="probeTraceId"/>. Strictly tied to recorded calls by trace or correlation ID, never exception text.
    /// </summary>
    public static bool HasBlockedOrEscapedOutboundForProbe(
        ISecurityTestHostContext? hostContext,
        string? probeCorrelationId,
        string? probeTraceId)
    {
        if (hostContext is null)
        {
            return false;
        }

        string? expectedCorr = string.IsNullOrWhiteSpace(probeCorrelationId) ? null : probeCorrelationId.Trim();
        string? expectedTrace = string.IsNullOrWhiteSpace(probeTraceId) ? null : probeTraceId.Trim();
        if (expectedCorr is null && expectedTrace is null)
        {
            return false;
        }

        IReadOnlyList<Sandbox.SandboxOutboundHttpRequestRecord>? requests = GetOutboundHttpRequests(hostContext);
        if (requests is not null)
        {
            for (int i = requests.Count - 1; i >= 0; i--)
            {
                Sandbox.SandboxOutboundHttpRequestRecord rec = requests[i];
                if (!rec.WasBlocked)
                {
                    continue;
                }

                if (MatchesProbeId(rec.CorrelationId, rec.TraceId, expectedCorr, expectedTrace))
                {
                    return true;
                }
            }
        }

        if (hostContext.Properties.TryGetValue(SimulationPropertyKeys.OutboundEscapedCalls, out object? rawEscapes)
            && rawEscapes is IEnumerable<SecurityOutboundEscapeRecord> propEscapes)
        {
            foreach (SecurityOutboundEscapeRecord esc in propEscapes)
            {
                if (MatchesProbeId(esc.CorrelationId, esc.TraceId, expectedCorr, expectedTrace))
                {
                    return true;
                }
            }
        }

        Sandbox.SandboxOutboundHttpSpy? spy = hostContext.Services?.GetService<Sandbox.SandboxOutboundHttpSpy>();
        if (spy is not null)
        {
            IReadOnlyList<SecurityOutboundEscapeRecord> spyEscapes = spy.EscapedCalls;
            for (int i = spyEscapes.Count - 1; i >= 0; i--)
            {
                SecurityOutboundEscapeRecord esc = spyEscapes[i];
                if (MatchesProbeId(esc.CorrelationId, esc.TraceId, expectedCorr, expectedTrace))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MatchesProbeId(
        string? recordCorrelationId,
        string? recordTraceId,
        string? expectedCorr,
        string? expectedTrace)
    {
        if (expectedCorr is not null
            && !string.IsNullOrWhiteSpace(recordCorrelationId)
            && string.Equals(recordCorrelationId.Trim(), expectedCorr, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (expectedTrace is not null
            && !string.IsNullOrWhiteSpace(recordTraceId)
            && string.Equals(recordTraceId.Trim(), expectedTrace, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool HasVirtualizedOutboundHttpForProbe(
        IReadOnlyList<Sandbox.SandboxOutboundHttpRequestRecord>? requests,
        int requestCountBefore,
        string? probeCorrelationId,
        string? probeTraceId)
    {
        if (requests is null || requests.Count <= requestCountBefore)
        {
            return false;
        }

        string? expectedCorr = string.IsNullOrWhiteSpace(probeCorrelationId) ? null : probeCorrelationId.Trim();
        string? expectedTrace = string.IsNullOrWhiteSpace(probeTraceId) ? null : probeTraceId.Trim();

        for (int i = Math.Max(0, requestCountBefore); i < requests.Count; i++)
        {
            Sandbox.SandboxOutboundHttpRequestRecord rec = requests[i];
            if (rec.WasBlocked)
            {
                continue;
            }

            if (OutboundHttpBelongsToProbe(rec, expectedCorr, expectedTrace))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool OutboundHttpBelongsToProbe(
        Sandbox.SandboxOutboundHttpRequestRecord rec,
        string? expectedCorrelationId,
        string? expectedTraceId)
    {
        if (expectedCorrelationId is null && expectedTraceId is null)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(rec.CorrelationId))
        {
            return expectedCorrelationId is not null
                && string.Equals(rec.CorrelationId.Trim(), expectedCorrelationId, StringComparison.OrdinalIgnoreCase);
        }

        if (expectedTraceId is not null && !string.IsNullOrWhiteSpace(rec.TraceId))
        {
            return string.Equals(rec.TraceId.Trim(), expectedTraceId, StringComparison.OrdinalIgnoreCase);
        }

        return false;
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

        bool hasDownstreamDeserializationFrame = ContainsAnyMarker(
            responseBody,
            diagnostics,
            DownstreamDeserializationFrameMarkers);

        // If the failure is a local client-input parsing error (Base64 / Guid format) with no downstream
        // protobuf/HTTP deserialization frame and the only virtualized gRPC calls observed during this
        // request were middleware pre-auth / tenant-lookup hops (not business downstream calls), keep it
        // as an unhandled application error rather than a stub artifact.
        if (!hasDownstreamDeserializationFrame
            && interceptedCalls is { Count: > 0 }
            && ContainsOnlyMiddlewarePreAuthCalls(interceptedCalls)
            && ContainsAnyMarker(responseBody, diagnostics, LocalInputParseMarkers))
        {
            return false;
        }

        // Unmistakable local Base64 decode errors without a downstream protobuf/HTTP deserialization
        // frame are client-input parsing defects rather than virtual gRPC stub contract artifacts.
        if (!hasDownstreamDeserializationFrame
            && ContainsAnyMarker(responseBody, diagnostics, LocalBase64DecodeMarkers))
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

    /// <summary>
    /// Detects whether a runtime 5xx failure was caused by an unimplemented downstream gRPC/RPC method
    /// (for example <c>StatusCode="Unimplemented"</c>, <c>gRPC status 12</c>, or <see cref="NotImplementedException"/>
    /// inside a downstream gRPC/RPC invocation).
    /// </summary>
    /// <param name="diagnostics">Optional probe diagnostic or exception text.</param>
    /// <param name="responseBody">Optional HTTP response body text.</param>
    /// <returns><see langword="true"/> when the failure represents an unimplemented downstream RPC contract; otherwise <see langword="false"/>.</returns>
    public static bool IsDownstreamMethodUnimplemented(
        string? diagnostics,
        string? responseBody)
    {
        if (ContainsAnyMarker(responseBody, diagnostics, DownstreamMethodUnimplementedMarkers))
        {
            return true;
        }

        bool hasNotImplemented =
            (!string.IsNullOrWhiteSpace(diagnostics)
                && diagnostics.Contains("NotImplementedException", StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(responseBody)
                && responseBody.Contains("NotImplementedException", StringComparison.OrdinalIgnoreCase));

        if (!hasNotImplemented)
        {
            return false;
        }

        return ContainsRpcContext(diagnostics) || ContainsRpcContext(responseBody);
    }

    private static bool ContainsAnyMarker(string? responseBody, string? diagnostics, string[] markers)
    {
        foreach (string marker in markers)
        {
            if ((!string.IsNullOrWhiteSpace(diagnostics) && diagnostics.Contains(marker, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(responseBody) && responseBody.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsRpcContext(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return text.Contains("grpc", StringComparison.OrdinalIgnoreCase)
            || text.Contains("RpcException", StringComparison.OrdinalIgnoreCase)
            || RpcContextTokenRegex.IsMatch(text);
    }

    private static bool ContainsOnlyMiddlewarePreAuthCalls(IReadOnlyList<CapturedGrpcCallRecord> interceptedCalls)
    {
        foreach (CapturedGrpcCallRecord call in interceptedCalls)
        {
            string path = call.GrpcPath ?? string.Empty;
            if (!IsMiddlewarePreAuthGrpcPath(path))
            {
                return false;
            }
        }

        return interceptedCalls.Count > 0;
    }

    private static bool IsMiddlewarePreAuthGrpcPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        foreach (string token in AuthMiddlewareGrpcMethodTokens)
        {
            if (path.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        bool hasTenantScope = false;
        foreach (string scopeToken in PreAuthTenantScopeGrpcTokens)
        {
            if (path.Contains(scopeToken, StringComparison.OrdinalIgnoreCase))
            {
                hasTenantScope = true;
                break;
            }
        }

        if (!hasTenantScope)
        {
            return false;
        }

        foreach (string actionToken in PreAuthLookupActionGrpcTokens)
        {
            if (path.Contains(actionToken, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly Regex DeliberateErrorCodeRegex = new(
        @"^[a-z][a-z0-9]*(?:[._-][a-z0-9]+)+$",
        RegexOptions.Compiled);

    /// <summary>
    /// Deliberate service-unavailable contract: HTTP 503 whose JSON body
    /// carries a typed machine-readable <c>errorCode</c> (or <c>code</c>)
    /// such as <c>pdf.enterprise_designer_unavailable</c>. This is a
    /// handled feature/config gate, not an unhandled crash, so boundary
    /// runners must not count it as Unhandled5xx. A bare 503, a 503 with
    /// a stack trace, or any other 5xx still counts — the gate is not
    /// weakened for real server errors.
    /// </summary>
    internal static bool IsDeliberateServiceUnavailable(
        int statusCode, string? responseBody, out string? errorCode)
    {
        errorCode = null;
        if (statusCode != StatusCodes.Status503ServiceUnavailable
            || string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            foreach (string key in new[] { "errorCode", "code" })
            {
                if (doc.RootElement.TryGetProperty(key, out JsonElement el)
                    && el.ValueKind == JsonValueKind.String
                    && el.GetString() is { } code
                    && DeliberateErrorCodeRegex.IsMatch(code))
                {
                    errorCode = code;
                    return true;
                }
            }
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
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

    private static readonly string[] SandboxBlockedDownstreamMarkers =
    [
        "Blocked by Muonroi SecurityTesting Outbound Sandbox",
        "Blocked in-memory by Muonroi SsrfHttpSpyHandler",
        "Muonroi.SsrfHttpSpyHandler",
        "\"blockedBy\"",
        "\"sandboxBlocked\":true",
        "DownstreamHttpBlockedInSandbox"
    ];

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="responseBody"/> or <paramref name="diagnostics"/>
    /// carries evidence that an outbound HTTP call was blocked in-memory by either the OSS sandbox handler
    /// or the Enterprise <c>SsrfHttpSpyHandler</c>.
    /// </summary>
    public static bool ContainsSandboxBlockedDownstreamMarker(string? responseBody, string? diagnostics)
    {
        foreach (string marker in SandboxBlockedDownstreamMarkers)
        {
            if ((!string.IsNullOrWhiteSpace(responseBody)
                 && responseBody.Contains(marker, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(diagnostics)
                    && diagnostics.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the number of blocked (non-virtualized 403/502) outbound HTTP calls recorded on
    /// <paramref name="hostContext"/> so callers can distinguish sandbox-blocked downstream faults
    /// from genuine application 500 crashes and from virtualized 200 OK downstream calls.
    /// </summary>
    public static int GetBlockedOutboundHttpCount(ISecurityTestHostContext hostContext)
    {
        ArgumentNullException.ThrowIfNull(hostContext);

        if (hostContext.Properties.TryGetValue(Sandbox.SandboxPropertyKeys.OutboundHttpRequests, out object? raw)
            && raw is IReadOnlyCollection<Sandbox.SandboxOutboundHttpRequestRecord> records)
        {
            int count = 0;
            foreach (Sandbox.SandboxOutboundHttpRequestRecord record in records)
            {
                if (record.WasBlocked)
                {
                    count++;
                }
            }

            return count;
        }

        return 0;
    }

    /// <summary>
    /// Returns the number of virtualized (non-blocked 200 OK) outbound HTTP calls recorded on
    /// <paramref name="hostContext"/> so oracles never treat synthetic downstream stub responses
    /// as proof of a Pass or Fail verdict when no real database evidence exists (Wave 36 V1).
    /// </summary>
    public static int GetVirtualizedOutboundHttpCount(ISecurityTestHostContext hostContext)
    {
        ArgumentNullException.ThrowIfNull(hostContext);

        if (hostContext.Properties.TryGetValue(Sandbox.SandboxPropertyKeys.OutboundHttpRequests, out object? raw)
            && raw is IReadOnlyCollection<Sandbox.SandboxOutboundHttpRequestRecord> records)
        {
            int count = 0;
            foreach (Sandbox.SandboxOutboundHttpRequestRecord record in records)
            {
                if (!record.WasBlocked)
                {
                    count++;
                }
            }

            return count;
        }

        return 0;
    }
}
