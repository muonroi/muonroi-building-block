using System.Collections;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Scenarios;

/// <summary>
/// Built-in OSS business-logic security pack (<c>MSEC205</c>) that detects explicit batch/bulk <c>POST</c>/<c>PUT</c>
/// endpoints (<c>/batch</c>, <c>/bulk</c>, <c>/import</c>, <c>/mass</c>) and sends an oversized batch payload to verify
/// that unbounded batch sizes are rejected with HTTP <c>4xx</c> rather than accepted (<c>2xx</c>) or crashing (<c>5xx</c>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class BulkAmplificationAndRateLimitScenario : ISecurityAttackScenario
{
    private static readonly Regex RoutePlaceholderRegex = new(
        @"\{(\*{1,2})?([^}:?*=]+)(?::([^}?=]+))?(\?)?(?:=[^}]+)?\}",
        RegexOptions.Compiled);

    private static readonly HashSet<string> BatchRouteSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "batch",
        "bulk",
        "import",
        "mass"
    };

    private static readonly string[] PreferredCollectionPropertyNames =
    [
        "items",
        "records",
        "entries",
        "orders",
        "requests",
        "rows",
        "data",
        "batch"
    ];

    private readonly int _itemCount;
    private readonly ILogger<BulkAmplificationAndRateLimitScenario>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="BulkAmplificationAndRateLimitScenario"/> class.
    /// </summary>
    /// <param name="itemCount">Number of items to include in the bulk amplification payload. Defaults to <c>250</c>.</param>
    /// <param name="logger">Optional structured logger.</param>
    public BulkAmplificationAndRateLimitScenario(
        int itemCount = 250,
        ILogger<BulkAmplificationAndRateLimitScenario>? logger = null)
    {
        _itemCount = Math.Max(1, itemCount);
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "BulkAmplificationAndRateLimitPack";

    /// <inheritdoc />
    public string RuleId => MSecurityRuleIds.MSEC205;

    /// <inheritdoc />
    public async Task<SecurityScenarioResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        ILogger logger = _logger
            ?? context.HostContext.Services.GetService<ILogger<BulkAmplificationAndRateLimitScenario>>()
            ?? (ILogger)NullLogger<BulkAmplificationAndRateLimitScenario>.Instance;

        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                continue;
            }

            if (!IsBatchEndpointCandidate(endpoint))
            {
                continue;
            }

            string probeUrl = BuildProbeUrl(endpoint);
            string payloadJson = BuildBulkPayloadJson(endpoint, _itemCount);
            HttpMethod method = new(endpoint.Transport.HttpMethod);

            using HttpRequestMessage? request = await context
                .CreateAuthenticatedRequestAsync(
                    method,
                    probeUrl,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    endpoint,
                    payloadJson,
                    cancellationToken)
                .ConfigureAwait(false);

            if (request is null)
            {
                continue;
            }

            string correlationId = $"msec205-{Guid.NewGuid():N}"[..20];
            if (!request.Headers.Contains("X-Correlation-Id"))
            {
                request.Headers.TryAddWithoutValidation("X-Correlation-Id", correlationId);
            }

            probesExecuted++;
            SecurityMeshHost? meshHost = context.HostContext.Services.GetService<SecurityMeshHost>();
            int? ownerBaselineStatus = TryGetOwnerBaselineStatus(context.HostContext, endpoint.EndpointId);

            try
            {
                (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                    .SendAsync(
                        context.Client,
                        request,
                        context.HostContext,
                        endpoint.EndpointId,
                        MSecurityRuleIds.MSEC205,
                        "AuthorizedOwner",
                        timeoutOverride: null,
                        outerCancellationToken: cancellationToken,
                        logger: logger)
                    .ConfigureAwait(false);

                if (timedOut || maybeResponse is null)
                {
                    continue;
                }

                using HttpResponseMessage response = maybeResponse;

                IReadOnlyList<MeshHttpCallRecord> peerCalls = meshHost?.GetCallsByCorrelationId(correlationId) ?? [];
                int peerCallCount = peerCalls.Count;
                string? topPeerMethod = ResolveTopPeerMethod(peerCalls);

                int statusCode = (int)response.StatusCode;
                if (statusCode is >= 200 and <= 299)
                {
                    string body = await response.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);
                    string snippet = body.Length <= 200 ? body : body[..200] + "...";

                    BatchResponseAnalysis analysis = AnalyzeBatchResponse(body, logger);
                    bool ownerBaselineFailed = ownerBaselineStatus is >= 400 and <= 499;
                    bool allPeerCallsFailed = peerCallCount > 0 && peerCalls.All(IsFailedPeerCall);
                    MSecuritySeverity severity = CalibrateSeverity(
                        analysis,
                        ownerBaselineFailed,
                        peerCallCount,
                        allPeerCallsFailed);

                    string evidence = BuildEvidence(
                        probeUrl,
                        _itemCount,
                        $"HTTP {statusCode} ({response.StatusCode})",
                        peerCallCount,
                        topPeerMethod,
                        analysis,
                        ownerBaselineStatus,
                        snippet);

                    string message = severity == MSecuritySeverity.Medium
                        ? $"Batch/bulk endpoint '{endpoint.EndpointId}' accepted an unbounded {_itemCount}-item payload with HTTP {statusCode} ({response.StatusCode}) without verified batch persistence (PeerCallCount={peerCallCount}"
                          + (analysis.SuccessCount.HasValue ? $", SuccessCount={analysis.SuccessCount.Value}" : string.Empty)
                          + (analysis.IsErrorEnvelope ? ", IsErrorEnvelope=True" : string.Empty)
                          + "). Enforce an explicit maximum batch item limit to prevent downstream amplification."
                        : $"Batch/bulk endpoint '{endpoint.EndpointId}' accepted an unbounded {_itemCount}-item payload with HTTP {statusCode} ({response.StatusCode}). Enforce an explicit maximum batch item limit.";

                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC205,
                        Severity = severity,
                        OwaspApiCategory = "API4:2023",
                        OwaspTop10Category = "A04:2025",
                        CweId = "CWE-770",
                        EndpointId = endpoint.EndpointId,
                        LocationType = endpoint.Transport.ControllerTypeName ?? nameof(BulkAmplificationAndRateLimitScenario),
                        LocationMember = endpoint.Transport.ActionMethodName ?? Name,
                        Message = message,
                        Evidence = evidence,
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
                    });
                }
                else if (statusCode >= 500)
                {
                    string body = await response.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);
                    string snippet = body.Length <= 200 ? body : body[..200] + "...";
                    BatchResponseAnalysis analysis = AnalyzeBatchResponse(body, logger);

                    string evidence = BuildEvidence(
                        probeUrl,
                        _itemCount,
                        $"HTTP {statusCode} ({response.StatusCode})",
                        peerCallCount,
                        topPeerMethod,
                        analysis,
                        ownerBaselineStatus,
                        snippet);

                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC205,
                        Severity = MSecuritySeverity.High,
                        OwaspApiCategory = "API4:2023",
                        OwaspTop10Category = "A04:2025",
                        CweId = "CWE-770",
                        EndpointId = endpoint.EndpointId,
                        LocationType = endpoint.Transport.ControllerTypeName ?? nameof(BulkAmplificationAndRateLimitScenario),
                        LocationMember = endpoint.Transport.ActionMethodName ?? Name,
                        Message = $"Batch/bulk endpoint '{endpoint.EndpointId}' crashed with HTTP {statusCode} ({response.StatusCode}) under a {_itemCount}-item bulk amplification payload.",
                        Evidence = evidence,
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
                    });
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                IReadOnlyList<MeshHttpCallRecord> peerCalls = meshHost?.GetCallsByCorrelationId(correlationId) ?? [];
                int peerCallCount = peerCalls.Count;
                string? topPeerMethod = ResolveTopPeerMethod(peerCalls);

                logger.LogWarning(
                    ex,
                    "[BulkAmplificationAndRateLimitScenario] Bulk amplification probe threw {ExceptionType} on {EndpointId} ({ProbeUrl}): {Message}",
                    ex.GetType().Name,
                    endpoint.EndpointId,
                    probeUrl,
                    ex.Message);

                List<string> exEvidence =
                [
                    $"ProbeUrl={probeUrl}",
                    $"ItemCount={_itemCount}",
                    $"PeerCallCount={peerCallCount}"
                ];
                if (peerCallCount > 0 && !string.IsNullOrWhiteSpace(topPeerMethod))
                {
                    exEvidence.Add($"TopPeerMethod={topPeerMethod}");
                }

                exEvidence.Add($"Exception={ex.GetType().Name}: {ex.Message}");

                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC205,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API4:2023",
                    OwaspTop10Category = "A04:2025",
                    CweId = "CWE-770",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName ?? nameof(BulkAmplificationAndRateLimitScenario),
                    LocationMember = endpoint.Transport.ActionMethodName ?? Name,
                    Message = $"Batch/bulk endpoint '{endpoint.EndpointId}' threw unhandled {ex.GetType().Name} under a {_itemCount}-item bulk amplification payload.",
                    Evidence = string.Join("; ", exEvidence),
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            }
        }

        return new SecurityScenarioResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted
        };
    }

    internal readonly record struct BatchResponseAnalysis(
        int? SuccessCount,
        int? FailedCount,
        int? TotalRecords,
        bool IsErrorEnvelope);

    internal static BatchResponseAnalysis AnalyzeBatchResponse(string? body, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return default;
        }

        string trimmed = body.TrimStart();
        if (!trimmed.StartsWith('{'))
        {
            return default;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return default;
            }

            JsonElement root = doc.RootElement;
            JsonElement? dataObj = TryGetObjectPropertyIgnoreCase(root, "data");

            bool isErrorEnvelope = HasFalseBooleanFlag(root)
                || (dataObj.HasValue && HasFalseBooleanFlag(dataObj.Value));

            int? successCount = ExtractSuccessCount(dataObj) ?? ExtractSuccessCount(root);
            int? failedCount = TryGetIntPropertyIgnoreCase(dataObj, "failedCount")
                ?? TryGetIntPropertyIgnoreCase(dataObj, "errorCount")
                ?? TryGetIntPropertyIgnoreCase(root, "failedCount")
                ?? TryGetIntPropertyIgnoreCase(root, "errorCount");
            int? totalRecords = TryGetIntPropertyIgnoreCase(dataObj, "totalRecords")
                ?? TryGetIntPropertyIgnoreCase(dataObj, "totalCount")
                ?? TryGetIntPropertyIgnoreCase(dataObj, "total")
                ?? TryGetIntPropertyIgnoreCase(root, "totalRecords")
                ?? TryGetIntPropertyIgnoreCase(root, "totalCount")
                ?? TryGetIntPropertyIgnoreCase(root, "total");

            return new BatchResponseAnalysis(successCount, failedCount, totalRecords, isErrorEnvelope);
        }
        catch (JsonException ex)
        {
            logger?.LogDebug(
                ex,
                "[BulkAmplificationAndRateLimitScenario] Could not parse batch response JSON for severity calibration: {Message}",
                ex.Message);
            return default;
        }
    }

    internal static MSecuritySeverity CalibrateSeverity(
        BatchResponseAnalysis analysis,
        bool ownerBaselineFailed,
        int peerCallCount,
        bool allPeerCallsFailed)
    {
        if (analysis.SuccessCount is > 0 && !analysis.IsErrorEnvelope)
        {
            return MSecuritySeverity.High;
        }

        bool zeroSuccessWithWork = analysis.SuccessCount == 0
            && (analysis.FailedCount is > 0
                || analysis.TotalRecords is > 0
                || analysis.IsErrorEnvelope
                || peerCallCount > 0);

        if (zeroSuccessWithWork || analysis.IsErrorEnvelope || ownerBaselineFailed || allPeerCallsFailed)
        {
            return MSecuritySeverity.Medium;
        }

        return MSecuritySeverity.High;
    }

    internal static string? ResolveTopPeerMethod(IReadOnlyList<MeshHttpCallRecord> peerCalls)
    {
        if (peerCalls.Count == 0)
        {
            return null;
        }

        Dictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);
        foreach (MeshHttpCallRecord call in peerCalls)
        {
            string label = FormatPeerCallMethodLabel(call);
            counts[label] = counts.TryGetValue(label, out int existing) ? existing + 1 : 1;
        }

        return counts
            .OrderByDescending(static kv => kv.Value)
            .ThenBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(static kv => kv.Key)
            .FirstOrDefault();
    }

    private static string FormatPeerCallMethodLabel(MeshHttpCallRecord call)
    {
        string path = Uri.TryCreate(call.RequestUri, UriKind.Absolute, out Uri? parsed)
            ? parsed.AbsolutePath
            : call.RequestUri;

        if (string.IsNullOrWhiteSpace(path))
        {
            path = call.RequestUri;
        }

        return !string.IsNullOrWhiteSpace(call.GrpcStatus)
            ? path
            : $"{call.Method} {path}";
    }

    private static bool IsFailedPeerCall(MeshHttpCallRecord call)
    {
        if (!string.IsNullOrWhiteSpace(call.GrpcStatus))
        {
            return !string.Equals(call.GrpcStatus.Trim(), "0", StringComparison.Ordinal);
        }

        return call.StatusCode == 0 || call.StatusCode >= 400 || !string.IsNullOrWhiteSpace(call.ExceptionSummary);
    }

    private static string BuildEvidence(
        string probeUrl,
        int itemCount,
        string statusText,
        int peerCallCount,
        string? topPeerMethod,
        BatchResponseAnalysis analysis,
        int? ownerBaselineStatus,
        string snippet)
    {
        List<string> parts =
        [
            $"ProbeUrl={probeUrl}",
            $"ItemCount={itemCount}",
            $"Status={statusText}",
            $"PeerCallCount={peerCallCount}"
        ];

        if (peerCallCount > 0 && !string.IsNullOrWhiteSpace(topPeerMethod))
        {
            parts.Add($"TopPeerMethod={topPeerMethod}");
        }

        if (analysis.SuccessCount.HasValue)
        {
            parts.Add($"SuccessCount={analysis.SuccessCount.Value}");
        }

        if (analysis.FailedCount.HasValue)
        {
            parts.Add($"FailedCount={analysis.FailedCount.Value}");
        }

        if (analysis.TotalRecords.HasValue)
        {
            parts.Add($"TotalRecords={analysis.TotalRecords.Value}");
        }

        if (analysis.IsErrorEnvelope)
        {
            parts.Add("IsErrorEnvelope=True");
        }

        if (ownerBaselineStatus.HasValue)
        {
            parts.Add($"OwnerBaselineStatus={ownerBaselineStatus.Value}");
        }

        parts.Add($"Body={snippet}");
        return string.Join("; ", parts);
    }

    private static int? TryGetOwnerBaselineStatus(ISecurityTestHostContext hostContext, string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            return null;
        }

        string[] candidateKeys = ["OwnerBaselineStatusByEndpoint", "OwnerBaselineStatuses"];
        foreach (string key in candidateKeys)
        {
            if (hostContext.Properties.TryGetValue(key, out object? raw))
            {
                if (raw is IReadOnlyDictionary<string, int> roDict && roDict.TryGetValue(endpointId, out int status))
                {
                    return status;
                }

                if (raw is IDictionary<string, int> dict && dict.TryGetValue(endpointId, out int dictStatus))
                {
                    return dictStatus;
                }
            }
        }

        return null;
    }

    private static JsonElement? TryGetObjectPropertyIgnoreCase(JsonElement obj, string propertyName)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.Object)
            {
                return prop.Value;
            }
        }

        return null;
    }

    private static bool HasFalseBooleanFlag(JsonElement obj)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.False
                && (string.Equals(prop.Name, "isSuccess", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "success", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "succeeded", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "ok", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static int? ExtractSuccessCount(JsonElement? obj)
    {
        if (!obj.HasValue)
        {
            return null;
        }

        int? direct = TryGetIntPropertyIgnoreCase(obj, "successCount")
            ?? TryGetIntPropertyIgnoreCase(obj, "succeeded");
        if (direct.HasValue)
        {
            return direct.Value;
        }

        int? inserted = TryGetIntPropertyIgnoreCase(obj, "insertedCount");
        int? updated = TryGetIntPropertyIgnoreCase(obj, "updatedCount");
        if (inserted.HasValue || updated.HasValue)
        {
            return (inserted ?? 0) + (updated ?? 0);
        }

        return TryGetIntPropertyIgnoreCase(obj, "processedCount");
    }

    private static int? TryGetIntPropertyIgnoreCase(JsonElement? obj, string propertyName)
    {
        if (!obj.HasValue || obj.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (JsonProperty prop in obj.Value.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.Number
                && prop.Value.TryGetInt32(out int intVal))
            {
                return intVal;
            }
        }

        return null;
    }

    internal static bool IsBatchEndpointCandidate(MApiSecurityEndpointNode endpoint)
    {
        if (!string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string route = endpoint.Transport.RouteTemplate ?? string.Empty;
        string[] segments = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in segments)
        {
            if (BatchRouteSegments.Contains(segment))
            {
                return true;
            }
        }

        return false;
    }

    internal static string BuildBulkPayloadJson(MApiSecurityEndpointNode endpoint, int itemCount)
    {
        Type? bodyType = ResolveType(endpoint.Transport.RequestBodyTypeName);

        if (bodyType is null || bodyType == typeof(object) || bodyType == typeof(JsonElement) || bodyType == typeof(JsonNode))
        {
            return BuildJsonArray(elementType: null, itemCount).ToJsonString();
        }

        if (TryGetCollectionElementType(bodyType, out Type? directElementType))
        {
            return BuildJsonArray(directElementType, itemCount).ToJsonString();
        }

        PropertyInfo[] properties = bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo? collectionProperty = FindBatchCollectionProperty(properties);
        if (collectionProperty is not null
            && TryGetCollectionElementType(collectionProperty.PropertyType, out Type? nestedElementType))
        {
            JsonObject wrapper = new();
            foreach (PropertyInfo prop in properties)
            {
                if (!prop.CanRead || !prop.CanWrite)
                {
                    continue;
                }

                string jsonName = ResolveJsonPropertyName(prop);
                if (prop == collectionProperty)
                {
                    wrapper[jsonName] = BuildJsonArray(nestedElementType, itemCount);
                }
                else
                {
                    wrapper[jsonName] = BuildSampleValue(prop.PropertyType, 0, depth: 0);
                }
            }

            return wrapper.ToJsonString();
        }

        return BuildJsonArray(elementType: null, itemCount).ToJsonString();
    }

    private static PropertyInfo? FindBatchCollectionProperty(PropertyInfo[] properties)
    {
        List<PropertyInfo> collectionProperties = [];
        foreach (PropertyInfo prop in properties)
        {
            if (prop.CanRead && prop.CanWrite && TryGetCollectionElementType(prop.PropertyType, out _))
            {
                collectionProperties.Add(prop);
            }
        }

        if (collectionProperties.Count == 0)
        {
            return null;
        }

        foreach (string preferred in PreferredCollectionPropertyNames)
        {
            PropertyInfo? match = collectionProperties.FirstOrDefault(p =>
                string.Equals(p.Name, preferred, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return collectionProperties[0];
    }

    private static JsonArray BuildJsonArray(Type? elementType, int itemCount)
    {
        JsonArray array = new();
        for (int i = 0; i < itemCount; i++)
        {
            array.Add(BuildSampleValue(elementType, i, depth: 0));
        }

        return array;
    }

    private static JsonNode? BuildSampleValue(Type? type, int index, int depth)
    {
        if (type is null || type == typeof(object) || type == typeof(JsonElement) || type == typeof(JsonNode))
        {
            return new JsonObject
            {
                ["id"] = index + 1,
                ["name"] = $"bulk-item-{index + 1}",
                ["quantity"] = 1
            };
        }

        Type effectiveType = Nullable.GetUnderlyingType(type) ?? type;

        if (effectiveType == typeof(string))
        {
            return JsonValue.Create($"bulk-item-{index + 1}");
        }

        if (effectiveType == typeof(bool))
        {
            return JsonValue.Create(true);
        }

        if (effectiveType == typeof(int) || effectiveType == typeof(short) || effectiveType == typeof(byte))
        {
            return JsonValue.Create(index + 1);
        }

        if (effectiveType == typeof(long))
        {
            return JsonValue.Create((long)(index + 1));
        }

        if (effectiveType == typeof(decimal))
        {
            return JsonValue.Create(10.00m);
        }

        if (effectiveType == typeof(double) || effectiveType == typeof(float))
        {
            return JsonValue.Create(10.0d);
        }

        if (effectiveType == typeof(Guid))
        {
            return JsonValue.Create(Guid.NewGuid());
        }

        if (effectiveType == typeof(DateTime))
        {
            return JsonValue.Create(DateTime.UtcNow);
        }

        if (effectiveType == typeof(DateTimeOffset))
        {
            return JsonValue.Create(DateTimeOffset.UtcNow);
        }

        if (effectiveType.IsEnum)
        {
            Array values = Enum.GetValues(effectiveType);
            object? firstValue = values.Length > 0 ? values.GetValue(0) : 0;
            return JsonValue.Create(firstValue?.ToString() ?? "0");
        }

        if (TryGetCollectionElementType(effectiveType, out Type? innerElementType))
        {
            JsonArray nested = new();
            if (depth < 2)
            {
                nested.Add(BuildSampleValue(innerElementType, index, depth + 1));
            }

            return nested;
        }

        JsonObject obj = new();
        if (depth >= 2)
        {
            return obj;
        }

        foreach (PropertyInfo prop in effectiveType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || !prop.CanWrite)
            {
                continue;
            }

            string jsonName = ResolveJsonPropertyName(prop);
            obj[jsonName] = BuildSampleValue(prop.PropertyType, index, depth + 1);
        }

        return obj;
    }

    private static string ResolveJsonPropertyName(PropertyInfo property)
    {
        JsonPropertyNameAttribute? attr = property.GetCustomAttribute<JsonPropertyNameAttribute>(inherit: true);
        if (attr is not null && !string.IsNullOrWhiteSpace(attr.Name))
        {
            return attr.Name;
        }

        string name = property.Name;
        return name.Length == 0
            ? name
            : char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static bool TryGetCollectionElementType(Type type, out Type? elementType)
    {
        elementType = null;
        if (type == typeof(string) || type == typeof(byte[]))
        {
            return false;
        }

        if (type.IsArray)
        {
            elementType = type.GetElementType();
            return true;
        }

        if (type.IsGenericType)
        {
            Type genericDef = type.GetGenericTypeDefinition();
            if (genericDef == typeof(Dictionary<,>)
                || genericDef == typeof(IDictionary<,>)
                || genericDef == typeof(IReadOnlyDictionary<,>))
            {
                return false;
            }

            if (genericDef == typeof(IEnumerable<>)
                || genericDef == typeof(ICollection<>)
                || genericDef == typeof(IList<>)
                || genericDef == typeof(IReadOnlyCollection<>)
                || genericDef == typeof(IReadOnlyList<>)
                || genericDef == typeof(List<>))
            {
                elementType = type.GetGenericArguments()[0];
                return true;
            }
        }

        foreach (Type iface in type.GetInterfaces())
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                if (typeof(IDictionary).IsAssignableFrom(type))
                {
                    return false;
                }

                elementType = iface.GetGenericArguments()[0];
                return true;
            }
        }

        return false;
    }

    private static Type? ResolveType(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return null;
        }

        Type? direct = Type.GetType(typeName, throwOnError: false);
        if (direct is not null)
        {
            return direct;
        }

        return Type.GetType(
            typeName,
            assemblyResolver: static asmName =>
                AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, asmName.Name, StringComparison.OrdinalIgnoreCase)),
            typeResolver: static (assembly, name, ignoreCase) =>
            {
                if (assembly is not null)
                {
                    return assembly.GetType(name, throwOnError: false, ignoreCase: ignoreCase);
                }

                foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type? candidate = loaded.GetType(name, throwOnError: false, ignoreCase: ignoreCase);
                    if (candidate is not null)
                    {
                        return candidate;
                    }
                }

                return null;
            },
            throwOnError: false);
    }

    private static string BuildProbeUrl(MApiSecurityEndpointNode endpoint)
    {
        Dictionary<string, string> routeParamTypes = endpoint.Transport.Parameters
            .Where(static p => string.Equals(p.Source, "Route", StringComparison.OrdinalIgnoreCase))
            .GroupBy(static p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First().TypeName, StringComparer.OrdinalIgnoreCase);

        string template = string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate)
            ? "/"
            : endpoint.Transport.RouteTemplate;

        return RoutePlaceholderRegex.Replace(template, match =>
        {
            string paramName = match.Groups[2].Value;
            string constraint = match.Groups[3].Success ? match.Groups[3].Value : string.Empty;
            routeParamTypes.TryGetValue(paramName, out string? paramType);

            if (constraint.Contains("guid", StringComparison.OrdinalIgnoreCase)
                || (paramType is not null && paramType.Contains("Guid", StringComparison.OrdinalIgnoreCase)))
            {
                return Guid.NewGuid().ToString("D");
            }

            return "1";
        });
    }
}
