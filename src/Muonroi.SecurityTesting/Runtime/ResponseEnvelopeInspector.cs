namespace Muonroi.SecurityTesting.Runtime;

/// <summary>
/// Canonical response-envelope and entity-identifier inspector shared across OSS simulation modules
/// (<c>MiddlewareLifecycleProbe</c>, <c>ResourceValuePool</c>, <c>CombinatorialFlowMatrixRunner</c>,
/// <c>SecurityScenarioBuilder</c>) and Enterprise runtime attack runners
/// (<c>EndpointPayloadSynthesizer</c>, <c>StatefulCrudAttackRunner</c>).
/// </summary>
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0001",
    Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0003",
    Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public static class ResponseEnvelopeInspector
{
    private const int MaxRecursionDepth = 5;
    private const int MaxArrayElementsToInspect = 3;

    private static readonly HashSet<string> EnvelopeFalseStatusKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "isSuccess",
        "isOK",
        "isOk",
        "succeeded",
        "success",
        "ok"
    };

    private static readonly HashSet<string> EnvelopeSignatureKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "isSuccess",
        "isOK",
        "isOk",
        "succeeded",
        "success",
        "ok",
        "utcTime"
    };

    private static readonly string[] EnvelopeWrapperKeys =
    [
        "data",
        "result",
        "value",
        "payload",
        "item",
        "entity"
    ];

    private static readonly string[] PaginatedCollectionKeys =
    [
        "items",
        "records",
        "list",
        "results",
        "rows",
        "data"
    ];

    private static readonly HashSet<string> EnvelopeMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "isSuccess",
        "isOK",
        "isOk",
        "succeeded",
        "success",
        "ok",
        "utcTime",
        "statusCode",
        "status",
        "message",
        "errorCode",
        "error",
        "errors",
        "errorMessages",
        "source",
        "traceId",
        "traceIdentifier",
        "correlationId",
        "requestId",
        "timestamp",
        "timestampUtc",
        "options",
        "meta",
        "metadata",
        "detail",
        "title"
    };

    private static readonly HashSet<string> AmbientIdentifierProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "tenantId",
        "siteId",
        "creatorUserId",
        "lastModifierUserId",
        "deleterUserId",
        "ownerId",
        "correlationId",
        "traceId",
        "traceIdentifier",
        "requestId"
    };

    private static readonly HashSet<string> BenignNonEntityAckStrings = new(StringComparer.OrdinalIgnoreCase)
    {
        "true",
        "false",
        "ok",
        "success",
        "succeeded",
        "failed",
        "error",
        "done",
        "null",
        "undefined",
        "none"
    };

    private static readonly Regex TruncatedEnvelopeFlagRegex = new(
        @"""(?<name>isSuccess|isOK|isOk|success|succeeded|ok)""\s*:\s*false\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TruncatedEnvelopeCodeRegex = new(
        @"""(?<name>errorCode|code|statusCode|status)""\s*:\s*(?:""(?<str>[^""]+)""|(?<num>-?\d+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Determines whether a parsed JSON object represents a structured error envelope at the root
    /// or inside a nested wrapper (<c>data</c>/<c>result</c>/<c>value</c>/<c>payload</c>/<c>item</c>/<c>entity</c>),
    /// indicated by a false success flag (<c>isSuccess</c>/<c>isOK</c>/<c>success</c>/<c>succeeded</c>/<c>ok</c>),
    /// a non-zero/non-OK <c>errorCode</c>, or non-empty <c>errors</c>/<c>errorMessages</c>/<c>error</c>.
    /// </summary>
    /// <param name="element">Parsed JSON element to inspect.</param>
    /// <param name="depth">Current wrapper recursion depth.</param>
    /// <returns><see langword="true"/> when a structured error envelope is detected; otherwise <see langword="false"/>.</returns>
    public static bool IsStructuredErrorEnvelopeObject(JsonElement element, int depth = 0)
    {
        if (element.ValueKind != JsonValueKind.Object || depth > MaxRecursionDepth)
        {
            return false;
        }

        foreach (string statusKey in EnvelopeFalseStatusKeys)
        {
            if (TryGetPropertyIgnoreCase(element, statusKey, out JsonElement statusVal)
                && statusVal.ValueKind == JsonValueKind.False)
            {
                return true;
            }
        }

        if (TryGetPropertyIgnoreCase(element, "errorCode", out JsonElement errorCodeVal)
            && IsNonZeroNonOkErrorCode(errorCodeVal, out _))
        {
            return true;
        }

        foreach (string errorsKey in new[] { "errors", "errorMessages" })
        {
            if (TryGetPropertyIgnoreCase(element, errorsKey, out JsonElement errorsVal))
            {
                if (errorsVal.ValueKind == JsonValueKind.Array && errorsVal.GetArrayLength() > 0)
                {
                    return true;
                }

                if (errorsVal.ValueKind == JsonValueKind.Object && errorsVal.EnumerateObject().Any())
                {
                    return true;
                }
            }
        }

        if (TryGetPropertyIgnoreCase(element, "error", out JsonElement errorVal))
        {
            if (errorVal.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(errorVal.GetString()))
            {
                return true;
            }

            if (errorVal.ValueKind == JsonValueKind.Object && errorVal.EnumerateObject().Any())
            {
                return true;
            }
        }

        foreach (string wrapperKey in EnvelopeWrapperKeys)
        {
            if (TryGetPropertyIgnoreCase(element, wrapperKey, out JsonElement child)
                && child.ValueKind == JsonValueKind.Object
                && IsStructuredErrorEnvelopeObject(child, depth + 1))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Inspects a JSON HTTP response body (including truncated JSON prefixes) to determine whether
    /// the payload represents a deliberate structured error envelope at the root or inside a nested wrapper
    /// (for example <c>{"isSuccess":false,"errorCode":"..."}</c> or <c>{"isSuccess":true,"data":{"isSuccess":false}}</c>).
    /// </summary>
    /// <param name="responseBody">Captured response body or truncated JSON snippet.</param>
    /// <param name="summary">When this method returns <see langword="true"/>, receives a concise summary of the detected error envelope fields.</param>
    /// <returns><see langword="true"/> when a structured error envelope is detected; otherwise <see langword="false"/>.</returns>
    public static bool TryDetectStructuredErrorEnvelope(string? responseBody, out string? summary)
    {
        summary = null;
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        string trimmed = responseBody.TrimStart();
        if (!trimmed.StartsWith('{'))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            return TryBuildStructuredErrorSummary(doc.RootElement, prefix: string.Empty, depth: 0, out summary);
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ResponseEnvelopeInspector] Response body snippet was not complete JSON; evaluating truncated-prefix error envelope markers: {Message}",
                ex.Message);

            Match flagMatch = TruncatedEnvelopeFlagRegex.Match(trimmed);
            if (!flagMatch.Success)
            {
                return false;
            }

            List<string> parts = [$"{flagMatch.Groups["name"].Value}=false"];
            Match codeMatch = TruncatedEnvelopeCodeRegex.Match(trimmed);
            if (codeMatch.Success)
            {
                string val = codeMatch.Groups["str"].Success
                    ? codeMatch.Groups["str"].Value
                    : codeMatch.Groups["num"].Value;
                if (!string.IsNullOrWhiteSpace(val))
                {
                    parts.Add($"{codeMatch.Groups["name"].Value}={val}");
                }
            }

            summary = string.Join(", ", parts);
            return true;
        }
    }

    /// <summary>
    /// Determines whether a parsed JSON object is an API response wrapper envelope (such as
    /// <c>{"id":"&lt;correlation-guid&gt;","isSuccess":true,"utcTime":"...","data":...}</c>) whose root
    /// <c>id</c> and metadata fields belong to the transport envelope rather than a domain entity.
    /// </summary>
    /// <param name="element">Parsed JSON element to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="element"/> is a wrapper envelope; otherwise <see langword="false"/>.</returns>
    public static bool IsWrapperEnvelopeObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        bool hasWrapper = false;
        bool hasMetadata = false;
        bool hasRootId = false;
        bool hasSignatureKey = false;

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (IsWrapperKey(prop.Name))
            {
                hasWrapper = true;
            }
            else if (EnvelopeMetadataKeys.Contains(prop.Name))
            {
                hasMetadata = true;
            }

            if (string.Equals(prop.Name, "id", StringComparison.OrdinalIgnoreCase))
            {
                hasRootId = true;
            }

            if (EnvelopeSignatureKeys.Contains(prop.Name))
            {
                hasSignatureKey = true;
            }

            if ((hasWrapper && hasMetadata) || (hasRootId && hasSignatureKey))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Unwraps nested wrapper envelopes (<c>data</c>/<c>result</c>/<c>value</c>/<c>payload</c>/<c>item</c>/<c>entity</c>)
    /// and returns the inner payload <see cref="JsonElement"/> (or <paramref name="root"/> if it is not a wrapper).
    /// Returns <see langword="null"/> when <paramref name="root"/> is a structured error envelope or a wrapper envelope
    /// with no inner payload (<c>null</c> or omitted).
    /// </summary>
    /// <param name="root">Parsed root JSON element (the owning <see cref="JsonDocument"/> must remain alive).</param>
    /// <returns>The unwrapped payload element, or <see langword="null"/> for error or empty-wrapper envelopes.</returns>
    public static JsonElement? UnwrapEnvelopePayload(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && IsStructuredErrorEnvelopeObject(root, depth: 0))
        {
            return null;
        }

        JsonElement current = root;
        for (int depth = 0; depth < MaxRecursionDepth; depth++)
        {
            if (current.ValueKind != JsonValueKind.Object || !IsWrapperEnvelopeObject(current))
            {
                return current;
            }

            bool unwrapped = false;
            foreach (string wrapperKey in EnvelopeWrapperKeys)
            {
                if (TryGetPropertyIgnoreCase(current, wrapperKey, out JsonElement child))
                {
                    if (child.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    {
                        return null;
                    }

                    current = child;
                    unwrapped = true;
                    break;
                }
            }

            if (!unwrapped)
            {
                // Wrapper envelope with metadata/id signature but no wrapper child (e.g. {"id":"corr","isSuccess":true}).
                return null;
            }
        }

        return current;
    }

    /// <summary>
    /// Extracts ordered entity identifier candidates (<c>preferredProperty</c>, <c>id</c>, <c>{singular}Id</c>,
    /// <c>entityId</c>, non-ambient <c>*Id</c>, <c>code</c>/<c>*Key</c>) from a parsed JSON response while
    /// never harvesting envelope root <c>id</c>, ambient metadata IDs, or values from structured error envelopes.
    /// </summary>
    /// <param name="root">Parsed JSON root element.</param>
    /// <param name="singularResourceName">Optional singularized resource name (for example <c>order</c>) used to prioritize <c>{singular}Id</c>.</param>
    /// <param name="preferredProperty">Optional explicit property name given highest priority.</param>
    /// <returns>Ordered, deduplicated list of <c>(PropertyName, Value, Priority)</c> identifier candidates.</returns>
    public static IReadOnlyList<(string PropertyName, string Value, int Priority)> ExtractEntityIdentifierCandidates(
        JsonElement root,
        string? singularResourceName = null,
        string? preferredProperty = null)
    {
        if (root.ValueKind == JsonValueKind.String)
        {
            string? scalar = root.GetString()?.Trim();
            return IsUsableHarvestedEntityId(scalar, allowPlainSlug: true)
                ? [(preferredProperty ?? "id", scalar ?? string.Empty, 0)]
                : [];
        }

        if (root.ValueKind == JsonValueKind.Number)
        {
            string? numeric = TryExtractUsableNumericId(root);
            return numeric is not null
                ? [(preferredProperty ?? "id", numeric, 0)]
                : [];
        }

        if (root.ValueKind == JsonValueKind.Object && IsStructuredErrorEnvelopeObject(root, depth: 0))
        {
            return [];
        }

        List<(string PropertyName, string Value, int Priority)> candidates = [];

        if (root.ValueKind == JsonValueKind.Array)
        {
            CollectArrayObjectCandidates(root, singularResourceName, preferredProperty, depth: 0, candidates);
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            CollectIdentifierCandidates(root, singularResourceName, preferredProperty, depth: 0, candidates);
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        List<(string PropertyName, string Value, int Priority)> ordered = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach ((string propName, string val, int priority) in candidates.OrderBy(static c => c.Priority))
        {
            string key = $"{propName}={val}";
            if (seen.Add(key))
            {
                ordered.Add((propName, val, priority));
            }
        }

        return ordered;
    }

    /// <summary>
    /// Extracts the highest-priority entity identifier string from a parsed <see cref="JsonElement"/>,
    /// returning <see langword="null"/> when none is present or when <paramref name="element"/> is an error/ack envelope.
    /// </summary>
    /// <param name="element">Parsed JSON element.</param>
    /// <param name="singularResourceName">Optional singularized resource name.</param>
    /// <param name="preferredProperty">Optional preferred identifier property name.</param>
    /// <returns>The primary entity identifier string, or <see langword="null"/>.</returns>
    public static string? ExtractIdFromJsonElement(
        JsonElement element,
        string? singularResourceName = null,
        string? preferredProperty = null)
    {
        IReadOnlyList<(string PropertyName, string Value, int Priority)> candidates =
            ExtractEntityIdentifierCandidates(element, singularResourceName, preferredProperty);

        return candidates.Count > 0 ? candidates[0].Value : null;
    }

    /// <summary>
    /// Attempts to harvest a created or returned entity identifier from an HTTP response body (JSON)
    /// and falls back to the trailing segment of the <c>Location</c> response header.
    /// </summary>
    /// <param name="response">Optional HTTP response message (used for <c>Location</c> header fallback).</param>
    /// <param name="responseBody">Optional response body text.</param>
    /// <param name="singularResourceName">Optional singularized resource name.</param>
    /// <param name="preferredProperty">Optional preferred identifier property name.</param>
    /// <returns>The harvested entity identifier, or <see langword="null"/>.</returns>
    public static string? TryHarvestEntityId(
        HttpResponseMessage? response,
        string? responseBody,
        string? singularResourceName = null,
        string? preferredProperty = null)
    {
        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(responseBody);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && IsStructuredErrorEnvelopeObject(doc.RootElement, depth: 0))
                {
                    return null;
                }

                string? extracted = ExtractIdFromJsonElement(
                    doc.RootElement,
                    singularResourceName,
                    preferredProperty);
                if (!string.IsNullOrWhiteSpace(extracted))
                {
                    return extracted;
                }
            }
            catch (JsonException ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[ResponseEnvelopeInspector] Response body is not valid JSON; falling back to Location header inspection: {Message}",
                    ex.Message);
            }
        }

        Uri? location = response?.Headers.Location;
        if (location is not null)
        {
            string rawLocation = location.OriginalString.TrimEnd('/');
            int slash = rawLocation.LastIndexOf('/');
            if (slash >= 0 && slash + 1 < rawLocation.Length)
            {
                string tail = rawLocation[(slash + 1)..];
                int qIndex = tail.IndexOf('?');
                if (qIndex >= 0)
                {
                    tail = tail[..qIndex];
                }

                if (!string.IsNullOrWhiteSpace(tail))
                {
                    return Uri.UnescapeDataString(tail);
                }
            }
        }

        // Some frameworks (e.g. Umbraco Management API 201 Created with empty body) return the created
        // resource identifier in a dedicated response header such as Umb-Generated-Resource or X-Resource-Id.
        if (response is not null)
        {
            foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers)
            {
                if (!header.Key.EndsWith("-Resource", StringComparison.OrdinalIgnoreCase)
                    && !header.Key.EndsWith("-Resource-Id", StringComparison.OrdinalIgnoreCase)
                    && !header.Key.EndsWith("-Entity-Id", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(header.Key, "Resource-Id", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? val = header.Value.FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v))?.Trim();
                if (!string.IsNullOrWhiteSpace(val) && val.Length <= 128)
                {
                    return val;
                }
            }
        }

        return null;
    }

    private static bool TryBuildStructuredErrorSummary(
        JsonElement obj,
        string prefix,
        int depth,
        out string? summary)
    {
        summary = null;
        if (obj.ValueKind != JsonValueKind.Object || depth > MaxRecursionDepth)
        {
            return false;
        }

        string? flagPart = null;
        string? explicitErrorCodePart = null;
        string? fallbackCodePart = null;
        string? statusPart = null;
        string? errorDetailPart = null;

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (flagPart is null
                && EnvelopeFalseStatusKeys.Contains(prop.Name)
                && prop.Value.ValueKind == JsonValueKind.False)
            {
                flagPart = $"{prefix}{prop.Name}=false";
            }
            else if (explicitErrorCodePart is null
                && string.Equals(prop.Name, "errorCode", StringComparison.OrdinalIgnoreCase)
                && IsNonZeroNonOkErrorCode(prop.Value, out string? parsedErrorCode))
            {
                explicitErrorCodePart = $"{prefix}{prop.Name}={parsedErrorCode}";
            }
            else if (fallbackCodePart is null
                && string.Equals(prop.Name, "code", StringComparison.OrdinalIgnoreCase))
            {
                string? extracted = ExtractScalarValue(prop.Value);
                if (!string.IsNullOrWhiteSpace(extracted))
                {
                    fallbackCodePart = $"{prefix}{prop.Name}={extracted}";
                }
            }
            else if (statusPart is null
                && (string.Equals(prop.Name, "statusCode", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "status", StringComparison.OrdinalIgnoreCase)))
            {
                string? extracted = ExtractScalarValue(prop.Value);
                if (!string.IsNullOrWhiteSpace(extracted))
                {
                    statusPart = $"{prefix}{prop.Name}={extracted}";
                }
            }
            else if (errorDetailPart is null
                && (string.Equals(prop.Name, "errors", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "errorMessages", StringComparison.OrdinalIgnoreCase)))
            {
                if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() > 0)
                {
                    errorDetailPart = $"{prefix}{prop.Name}[{prop.Value.GetArrayLength()}]";
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object && prop.Value.EnumerateObject().Any())
                {
                    errorDetailPart = $"{prefix}{prop.Name}={{...}}";
                }
            }
            else if (errorDetailPart is null
                && string.Equals(prop.Name, "error", StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                {
                    errorDetailPart = $"{prefix}error={prop.Value.GetString()?.Trim()}";
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object && prop.Value.EnumerateObject().Any())
                {
                    errorDetailPart = $"{prefix}error={{...}}";
                }
            }
        }

        bool hasErrorAtThisLevel = flagPart is not null
            || explicitErrorCodePart is not null
            || errorDetailPart is not null;

        if (hasErrorAtThisLevel)
        {
            string? codePart = explicitErrorCodePart ?? (flagPart is not null ? fallbackCodePart : null);
            codePart ??= TryExtractNestedErrorCode(obj, prefix);

            List<string> parts = [];
            if (!string.IsNullOrWhiteSpace(flagPart))
            {
                parts.Add(flagPart);
            }

            if (!string.IsNullOrWhiteSpace(codePart))
            {
                parts.Add(codePart);
            }
            else if (!string.IsNullOrWhiteSpace(errorDetailPart) && flagPart is null)
            {
                parts.Add(errorDetailPart);
            }

            if (!string.IsNullOrWhiteSpace(statusPart))
            {
                parts.Add(statusPart);
            }

            if (parts.Count == 0 && !string.IsNullOrWhiteSpace(errorDetailPart))
            {
                parts.Add(errorDetailPart);
            }

            summary = string.Join(", ", parts);
            return true;
        }

        foreach (string wrapperKey in EnvelopeWrapperKeys)
        {
            if (TryGetPropertyIgnoreCase(obj, wrapperKey, out JsonElement child)
                && child.ValueKind == JsonValueKind.Object
                && TryBuildStructuredErrorSummary(child, $"{prefix}{wrapperKey}.", depth + 1, out summary))
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectIdentifierCandidates(
        JsonElement obj,
        string? singularResourceName,
        string? preferredProperty,
        int depth,
        List<(string PropertyName, string Value, int Priority)> candidates)
    {
        if (depth > MaxRecursionDepth || obj.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (IsStructuredErrorEnvelopeObject(obj, depth: 0))
        {
            return;
        }

        int depthOffset = depth * 10;

        // Guard: On wrapper envelopes (e.g. {"id":"<correlation-guid>","isSuccess":true,"data":...}),
        // NEVER inspect root "id" or metadata — ONLY recurse into wrapper keys.
        if (IsWrapperEnvelopeObject(obj))
        {
            foreach (string wrapperKey in EnvelopeWrapperKeys)
            {
                if (!TryGetPropertyIgnoreCase(obj, wrapperKey, out JsonElement child))
                {
                    continue;
                }

                if (child.ValueKind == JsonValueKind.Object)
                {
                    CollectIdentifierCandidates(child, singularResourceName, preferredProperty, depth + 1, candidates);
                }
                else if (child.ValueKind == JsonValueKind.Array)
                {
                    CollectArrayObjectCandidates(child, singularResourceName, preferredProperty, depth + 1, candidates);
                }
                else if (child.ValueKind == JsonValueKind.String)
                {
                    string? raw = child.GetString()?.Trim();
                    if (IsUsableHarvestedEntityId(raw, allowPlainSlug: false))
                    {
                        candidates.Add((preferredProperty ?? "id", raw ?? string.Empty, 1 + depthOffset));
                    }
                }
                else if (child.ValueKind == JsonValueKind.Number)
                {
                    string? numeric = TryExtractUsableNumericId(child);
                    if (numeric is not null)
                    {
                        candidates.Add((preferredProperty ?? "id", numeric, 1 + depthOffset));
                    }
                }
            }

            return;
        }

        string? normalizedSingular = string.IsNullOrWhiteSpace(singularResourceName)
            ? null
            : singularResourceName.Trim().ToLowerInvariant();
        string? ownResourceIdName = normalizedSingular is not null ? $"{normalizedSingular}Id" : null;
        string? ownResourceSnakeIdName = normalizedSingular is not null ? $"{normalizedSingular}_id" : null;

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            {
                string? scalar = prop.Value.ValueKind == JsonValueKind.Number
                    ? TryExtractUsableNumericId(prop.Value)
                    : prop.Value.GetString()?.Trim();

                if (string.IsNullOrWhiteSpace(scalar))
                {
                    continue;
                }

                bool isExplicitPreferred = !string.IsNullOrWhiteSpace(preferredProperty)
                    && string.Equals(prop.Name, preferredProperty, StringComparison.OrdinalIgnoreCase);

                if (!isExplicitPreferred && AmbientIdentifierProperties.Contains(prop.Name))
                {
                    continue;
                }

                if (prop.Value.ValueKind == JsonValueKind.String
                    && !IsUsableHarvestedEntityId(scalar, allowPlainSlug: true))
                {
                    continue;
                }

                if (isExplicitPreferred)
                {
                    candidates.Add((prop.Name, scalar, 0 + depthOffset));
                }
                else if (string.Equals(prop.Name, "id", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((prop.Name, scalar, 1 + depthOffset));
                }
                else if (ownResourceIdName is not null
                    && (string.Equals(prop.Name, ownResourceIdName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(prop.Name, ownResourceSnakeIdName, StringComparison.OrdinalIgnoreCase)))
                {
                    candidates.Add((prop.Name, scalar, 2 + depthOffset));
                }
                else if (string.Equals(prop.Name, "entityId", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((prop.Name, scalar, 3 + depthOffset));
                }
                else if (prop.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                    || prop.Name.EndsWith("_id", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((prop.Name, scalar, 4 + depthOffset));
                }
                else if (string.Equals(prop.Name, "code", StringComparison.OrdinalIgnoreCase)
                    || (prop.Name.EndsWith("Key", StringComparison.OrdinalIgnoreCase)
                        && !prop.Name.Contains("signing", StringComparison.OrdinalIgnoreCase)
                        && !prop.Name.Contains("public", StringComparison.OrdinalIgnoreCase)
                        && !prop.Name.Contains("secret", StringComparison.OrdinalIgnoreCase)))
                {
                    candidates.Add((prop.Name, scalar, 5 + depthOffset));
                }
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object && IsWrapperKey(prop.Name))
            {
                CollectIdentifierCandidates(prop.Value, singularResourceName, preferredProperty, depth + 1, candidates);
            }
            else if (prop.Value.ValueKind == JsonValueKind.Array && IsPaginatedCollectionKey(prop.Name))
            {
                CollectArrayObjectCandidates(prop.Value, singularResourceName, preferredProperty, depth + 1, candidates);
            }
        }
    }

    private static void CollectArrayObjectCandidates(
        JsonElement arrayElement,
        string? singularResourceName,
        string? preferredProperty,
        int depth,
        List<(string PropertyName, string Value, int Priority)> candidates)
    {
        if (depth > MaxRecursionDepth || arrayElement.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        int inspected = 0;
        foreach (JsonElement item in arrayElement.EnumerateArray())
        {
            if (inspected >= MaxArrayElementsToInspect)
            {
                break;
            }

            if (item.ValueKind == JsonValueKind.Object)
            {
                int beforeCount = candidates.Count;
                CollectIdentifierCandidates(item, singularResourceName, preferredProperty, depth, candidates);
                if (inspected > 0 && candidates.Count > beforeCount)
                {
                    for (int i = beforeCount; i < candidates.Count; i++)
                    {
                        (string propName, string val, int priority) = candidates[i];
                        candidates[i] = (propName, val, priority + inspected);
                    }
                }
            }

            inspected++;
        }
    }

    private static bool IsNonZeroNonOkErrorCode(JsonElement errorCodeVal, out string? parsedValue)
    {
        parsedValue = null;
        if (errorCodeVal.ValueKind == JsonValueKind.String)
        {
            string? trimmedCode = errorCodeVal.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmedCode)
                && !string.Equals(trimmedCode, "0", StringComparison.Ordinal)
                && !string.Equals(trimmedCode, "OK", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(trimmedCode, "NONE", StringComparison.OrdinalIgnoreCase))
            {
                parsedValue = trimmedCode;
                return true;
            }
        }
        else if (errorCodeVal.ValueKind == JsonValueKind.Number)
        {
            string rawNum = errorCodeVal.GetRawText().Trim();
            if (!string.IsNullOrWhiteSpace(rawNum)
                && !string.Equals(rawNum, "0", StringComparison.Ordinal)
                && !string.Equals(rawNum, "200", StringComparison.Ordinal))
            {
                parsedValue = rawNum;
                return true;
            }
        }

        return false;
    }

    private static string? TryExtractNestedErrorCode(JsonElement obj, string prefix)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Object
                && string.Equals(prop.Name, "error", StringComparison.OrdinalIgnoreCase))
            {
                foreach (JsonProperty nested in prop.Value.EnumerateObject())
                {
                    if (string.Equals(nested.Name, "errorCode", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(nested.Name, "code", StringComparison.OrdinalIgnoreCase))
                    {
                        string? val = ExtractScalarValue(nested.Value);
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            return $"{prefix}{prop.Name}.{nested.Name}={val}";
                        }
                    }
                }
            }
            else if (prop.Value.ValueKind == JsonValueKind.Array
                && (string.Equals(prop.Name, "errorMessages", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "errors", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (JsonElement item in prop.Value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    foreach (JsonProperty nested in item.EnumerateObject())
                    {
                        if (string.Equals(nested.Name, "errorCode", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(nested.Name, "code", StringComparison.OrdinalIgnoreCase))
                        {
                            string? val = ExtractScalarValue(nested.Value);
                            if (!string.IsNullOrWhiteSpace(val))
                            {
                                return $"{prefix}{nested.Name}={val}";
                            }
                        }
                    }

                    break;
                }
            }
        }

        return null;
    }

    private static bool IsUsableHarvestedEntityId(string? value, bool allowPlainSlug)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string trimmed = value.Trim();
        if (string.Equals(trimmed, "0", StringComparison.Ordinal)
            || BenignNonEntityAckStrings.Contains(trimmed))
        {
            return false;
        }

        if (Guid.TryParse(trimmed, out Guid parsedGuid))
        {
            return parsedGuid != Guid.Empty;
        }

        if (trimmed.Length > 128)
        {
            return false;
        }

        if (allowPlainSlug)
        {
            // Reject multi-sentence prose even on plain objects (allow compact slugs or IDs).
            return !ContainsSentenceProse(trimmed);
        }

        // Inside a wrapper envelope's primitive data string, reject any whitespace-separated prose (e.g. "Module not found.").
        foreach (char ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsSentenceProse(string value)
    {
        int spaceCount = 0;
        foreach (char ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                spaceCount++;
                if (spaceCount >= 2)
                {
                    return true;
                }
            }
        }

        return spaceCount > 0 && (value.EndsWith('.') || value.EndsWith('!'));
    }

    private static string? TryExtractUsableNumericId(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        if (element.TryGetInt64(out long longVal))
        {
            return longVal > 0 ? longVal.ToString(CultureInfo.InvariantCulture) : null;
        }

        if (element.TryGetDecimal(out decimal decVal))
        {
            return decVal > 0 ? element.GetRawText().Trim() : null;
        }

        return null;
    }

    private static string? ExtractScalarValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString()?.Trim(),
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static bool IsWrapperKey(string propertyName)
    {
        foreach (string key in EnvelopeWrapperKeys)
        {
            if (string.Equals(key, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPaginatedCollectionKey(string propertyName)
    {
        foreach (string key in PaginatedCollectionKeys)
        {
            if (string.Equals(key, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
