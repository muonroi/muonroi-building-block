using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Scenarios;

internal sealed record OwnerBaselineReuseSnapshot(
    IReadOnlyDictionary<string, string> ResolvedRoutesByEndpoint,
    IReadOnlyDictionary<string, string> RequestBodiesByEndpoint,
    IReadOnlyDictionary<string, IReadOnlyList<string>> HarvestedFieldValues,
    IReadOnlyDictionary<string, IReadOnlyList<string>> DiscoveredResourceIds,
    string? EffectiveTenantAId);

/// <summary>
/// Shared segment-aware route matching, entity ID resolution, and JSON payload helpers
/// for Enterprise business-logic attack scenario packs (<c>MSEC201</c>, <c>MSEC202</c>, <c>MSEC204</c>)
/// and extended IAST probes (<c>MSEC108</c>, <c>MSEC109</c>, <c>MSEC110</c>).
/// </summary>
internal static class BusinessLogicScenarioHelper
{
    public const string OwnerBaselineReusePropertyKey = "Muonroi.EnterpriseSecurity.OwnerBaselineReuse";

    private static readonly char[] TokenDelimiters = ['-', '_'];

    public static bool IsMutatingMethod(string? httpMethod) =>
        string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase);

    public static HttpMethod ParseHttpMethod(string httpMethod)
    {
        if (string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethod.Put;
        }

        if (string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethod.Patch;
        }

        return HttpMethod.Post;
    }

    /// <summary>
    /// Evaluates whether any non-parameter literal path segment of <paramref name="routeTemplate"/>
    /// matches one of <paramref name="keywords"/> by exact segment, singularized segment, or
    /// hyphen/underscore-delimited segment token.
    /// </summary>
    public static bool RouteMatchesKeywords(string? routeTemplate, IReadOnlyCollection<string> keywords)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate) || keywords.Count == 0)
        {
            return false;
        }

        string[] segments = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawSegment in segments)
        {
            if (rawSegment.StartsWith('{') && rawSegment.EndsWith('}'))
            {
                continue;
            }

            string segment = rawSegment.Trim();
            if (segment.Length == 0)
            {
                continue;
            }

            if (MatchesAnyKeyword(segment, keywords))
            {
                return true;
            }

            string? singularSegment = Singularize(segment);
            if (!string.IsNullOrWhiteSpace(singularSegment) &&
                !string.Equals(singularSegment, segment, StringComparison.OrdinalIgnoreCase) &&
                MatchesAnyKeyword(singularSegment, keywords))
            {
                return true;
            }

            string[] tokens = segment.Split(TokenDelimiters, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length > 1)
            {
                foreach (string token in tokens)
                {
                    if (MatchesAnyKeyword(token, keywords))
                    {
                        return true;
                    }

                    string? singularToken = Singularize(token);
                    if (!string.IsNullOrWhiteSpace(singularToken) &&
                        !string.Equals(singularToken, token, StringComparison.OrdinalIgnoreCase) &&
                        MatchesAnyKeyword(singularToken, keywords))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    public static string? ResolveSeededEntityId(
        MApiSecurityEndpointNode endpoint,
        IReadOnlyDictionary<string, string>? seededEntityIds)
    {
        if (seededEntityIds is null || seededEntityIds.Count == 0)
        {
            return null;
        }

        string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
        string? lastSegment = ExtractLastStaticSegment(basePath);
        string? controllerShort = TrimControllerSuffix(ExtractShortTypeName(endpoint.Transport.ControllerTypeName));

        List<string?> candidateKeys =
        [
            endpoint.EndpointId,
            endpoint.Transport.RouteTemplate,
            basePath,
            endpoint.ValidationAndStorage.MappedEntityTypeName,
            ExtractShortTypeName(endpoint.ValidationAndStorage.MappedEntityTypeName),
            endpoint.Transport.ControllerTypeName,
            controllerShort,
            Singularize(controllerShort),
            lastSegment,
            Singularize(lastSegment)
        ];

        AppendRouteTemplateSeedCandidateKeys(endpoint.Transport.RouteTemplate, candidateKeys);

        foreach (string? key in candidateKeys)
        {
            if (!string.IsNullOrWhiteSpace(key) && seededEntityIds.TryGetValue(key, out string? found) &&
                !string.IsNullOrWhiteSpace(found))
            {
                return found;
            }
        }

        return seededEntityIds.TryGetValue("*", out string? wildcard) && !string.IsNullOrWhiteSpace(wildcard)
            ? wildcard
            : null;
    }

    public static OwnerBaselineReuseSnapshot? TryGetOwnerBaselineReuseSnapshot(SecurityScenarioContext context)
    {
        if (context?.HostContext?.Properties is not null
            && context.HostContext.Properties.TryGetValue(OwnerBaselineReusePropertyKey, out object? raw)
            && raw is OwnerBaselineReuseSnapshot snapshot)
        {
            return snapshot;
        }

        return null;
    }

    public static JsonObject? TryGetOwnerBaselineJsonObject(
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        ILogger? logger = null)
    {
        OwnerBaselineReuseSnapshot? snapshot = TryGetOwnerBaselineReuseSnapshot(context);
        if (snapshot is null
            || !snapshot.RequestBodiesByEndpoint.TryGetValue(endpoint.EndpointId, out string? bodyJson)
            || string.IsNullOrWhiteSpace(bodyJson))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(bodyJson) as JsonObject;
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[BusinessLogicScenarioHelper] Could not parse cached owner baseline body for '{EndpointId}': {Message}",
                endpoint.EndpointId,
                ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Builds a probe request URI reusing the cached successful owner-baseline resolved route when available
    /// (Aspect 4 / A4-6), overlaying any explicit <paramref name="parameterOverrides"/> onto matching route
    /// segments or query parameters, and falling back to harvested/seeded URI synthesis.
    /// </summary>
    public static string BuildReusedOrSynthesizedRequestUri(
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions options,
        IReadOnlyDictionary<string, string>? parameterOverrides = null,
        string fallbackEntityId = "1")
    {
        OwnerBaselineReuseSnapshot? snapshot = TryGetOwnerBaselineReuseSnapshot(context);
        if (snapshot is not null
            && snapshot.ResolvedRoutesByEndpoint.TryGetValue(endpoint.EndpointId, out string? baselineRoute)
            && !string.IsNullOrWhiteSpace(baselineRoute))
        {
            if (parameterOverrides is not { Count: > 0 })
            {
                return baselineRoute;
            }

            return ApplyParameterOverridesToResolvedUri(
                baselineRoute,
                endpoint.Transport.RouteTemplate,
                parameterOverrides);
        }

        string? seededId = ResolveSeededEntityId(endpoint, context.SeededEntityIds);
        string effectiveId = !string.IsNullOrWhiteSpace(seededId) ? seededId : fallbackEntityId;
        Dictionary<string, string> routeOverrides = BuildRouteParameterOverrides(
            endpoint,
            effectiveId,
            context.SeededEntityIds);

        if (parameterOverrides is not null)
        {
            foreach (KeyValuePair<string, string> kvp in parameterOverrides)
            {
                routeOverrides[kvp.Key] = kvp.Value;
            }
        }

        return EndpointPayloadSynthesizer.BuildRequestUri(
            endpoint,
            options,
            targetEntityId: effectiveId,
            tenantRouteOverride: context.TenantAId,
            parameterOverrides: routeOverrides.Count > 0 ? routeOverrides : null,
            harvestedFieldValues: snapshot?.HarvestedFieldValues,
            discoveredResourceIds: snapshot?.DiscoveredResourceIds,
            effectiveTenantAId: snapshot?.EffectiveTenantAId ?? context.TenantAId);
    }

    /// <summary>
    /// Builds a mutating JSON payload reusing the cached successful owner-baseline request body when available
    /// (Aspect 4 / A4-6), overlaying <paramref name="propertyOverrides"/> onto the cloned baseline object,
    /// and falling back to harvested/seeded DTO synthesis.
    /// </summary>
    public static string BuildReusedOrSynthesizedJsonBody(
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions options,
        IReadOnlyDictionary<string, JsonNode?>? propertyOverrides = null,
        string? fallbackJson = null)
    {
        JsonObject? baselineObj = TryGetOwnerBaselineJsonObject(endpoint, context);
        if (baselineObj is not null)
        {
            JsonObject cloned = (JsonObject)baselineObj.DeepClone();
            if (propertyOverrides is not null)
            {
                foreach (KeyValuePair<string, JsonNode?> kvp in propertyOverrides)
                {
                    SetCaseInsensitivePropertyOrPath(cloned, kvp.Key, kvp.Value?.DeepClone());
                }
            }

            return cloned.ToJsonString();
        }

        OwnerBaselineReuseSnapshot? snapshot = TryGetOwnerBaselineReuseSnapshot(context);
        bool hasDeclaredBody = !string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName) ||
            endpoint.ValidationAndStorage.FieldConstraints.Count > 0;

        if (!hasDeclaredBody && fallbackJson is not null)
        {
            return fallbackJson;
        }

        SensitiveLeakLogSpy scratchSpy = new(null, new SecurityProbeCaptureContext());
        JsonObject? payload = EndpointPayloadSynthesizer.BuildJsonPayload(
            endpoint,
            options,
            scratchSpy,
            propertyOverrides,
            harvestedFieldValues: snapshot?.HarvestedFieldValues,
            discoveredResourceIds: snapshot?.DiscoveredResourceIds,
            effectiveTenantAId: snapshot?.EffectiveTenantAId ?? context.TenantAId);

        return payload is not null
            ? payload.ToJsonString()
            : (fallbackJson ?? "{}");
    }

    private static string ApplyParameterOverridesToResolvedUri(
        string resolvedUri,
        string? routeTemplate,
        IReadOnlyDictionary<string, string> overrides)
    {
        int qIdx = resolvedUri.IndexOf('?', StringComparison.Ordinal);
        string pathPart = qIdx >= 0 ? resolvedUri[..qIdx] : resolvedUri;
        string queryPart = qIdx >= 0 ? resolvedUri[(qIdx + 1)..] : string.Empty;

        HashSet<string> appliedRouteParams = new(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(routeTemplate))
        {
            string[] templateSegs = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            string[] actualSegs = pathPart.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

            if (templateSegs.Length > 0 && actualSegs.Length > 0)
            {
                List<string> rebuilt = new(actualSegs);
                for (int i = 0; i < templateSegs.Length && i < rebuilt.Count; i++)
                {
                    string seg = templateSegs[i].Trim();
                    if (!seg.StartsWith('{') || !seg.EndsWith('}'))
                    {
                        continue;
                    }

                    string rawToken = seg[1..^1];
                    bool isCatchAll = rawToken.StartsWith('*');
                    string paramName = ExtractTokenName(rawToken);
                    if (overrides.TryGetValue(paramName, out string? replacement))
                    {
                        appliedRouteParams.Add(paramName);
                        if (isCatchAll)
                        {
                            rebuilt.RemoveRange(i, rebuilt.Count - i);
                            rebuilt.Add(replacement.TrimStart('/'));
                            break;
                        }

                        rebuilt[i] = Uri.EscapeDataString(replacement);
                    }
                }

                pathPart = "/" + string.Join("/", rebuilt);
            }
        }

        List<(string Key, string EncodedValue)> queryEntries = [];
        if (!string.IsNullOrWhiteSpace(queryPart))
        {
            foreach (string pair in queryPart.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=', StringComparison.Ordinal);
                string key = eq >= 0 ? Uri.UnescapeDataString(pair[..eq]) : Uri.UnescapeDataString(pair);
                string val = eq >= 0 ? pair[(eq + 1)..] : string.Empty;
                queryEntries.Add((key, val));
            }
        }

        foreach (KeyValuePair<string, string> kvp in overrides)
        {
            if (appliedRouteParams.Contains(kvp.Key))
            {
                continue;
            }

            string encoded = Uri.EscapeDataString(kvp.Value);
            int existingIdx = queryEntries.FindIndex(e => string.Equals(e.Key, kvp.Key, StringComparison.OrdinalIgnoreCase));
            if (existingIdx >= 0)
            {
                queryEntries[existingIdx] = (queryEntries[existingIdx].Key, encoded);
            }
            else
            {
                queryEntries.Add((kvp.Key, encoded));
            }
        }

        if (queryEntries.Count == 0)
        {
            return pathPart;
        }

        string rebuiltQuery = string.Join("&", queryEntries.Select(static e => $"{Uri.EscapeDataString(e.Key)}={e.EncodedValue}"));
        return $"{pathPart}?{rebuiltQuery}";
    }

    private static void SetCaseInsensitivePropertyOrPath(JsonObject root, string keyOrPath, JsonNode? value)
    {
        if (!keyOrPath.Contains('.', StringComparison.Ordinal))
        {
            string? existingKey = root
                .Select(static kvp => kvp.Key)
                .FirstOrDefault(k => string.Equals(k, keyOrPath, StringComparison.OrdinalIgnoreCase));
            root[existingKey ?? keyOrPath] = value;
            return;
        }

        string[] parts = keyOrPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
        JsonObject current = root;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            string part = parts[i];
            string? existingKey = current
                .Select(static kvp => kvp.Key)
                .FirstOrDefault(k => string.Equals(k, part, StringComparison.OrdinalIgnoreCase));
            if (existingKey is not null && current[existingKey] is JsonObject nextObj)
            {
                current = nextObj;
            }
            else
            {
                JsonObject created = new();
                current[existingKey ?? part] = created;
                current = created;
            }
        }

        string leaf = parts[^1];
        string? existingLeafKey = current
            .Select(static kvp => kvp.Key)
            .FirstOrDefault(k => string.Equals(k, leaf, StringComparison.OrdinalIgnoreCase));
        current[existingLeafKey ?? leaf] = value;
    }

    public static string BuildScenarioRequestUri(
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions options,
        string fallbackEntityId)
    {
        string? seededId = ResolveSeededEntityId(endpoint, context.SeededEntityIds);
        string effectiveId = !string.IsNullOrWhiteSpace(seededId) ? seededId : fallbackEntityId;
        Dictionary<string, string> routeOverrides = BuildRouteParameterOverrides(
            endpoint,
            effectiveId,
            context.SeededEntityIds);

        return EndpointPayloadSynthesizer.BuildRequestUri(
            endpoint,
            options,
            targetEntityId: effectiveId,
            tenantRouteOverride: context.TenantAId,
            parameterOverrides: routeOverrides.Count > 0 ? routeOverrides : null);
    }

    public static string BuildDefaultMutatingPayload(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        IReadOnlyDictionary<string, JsonNode?>? propertyOverrides = null,
        string? fallbackJson = null)
    {
        bool hasDeclaredBody = !string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName) ||
            endpoint.ValidationAndStorage.FieldConstraints.Count > 0;

        if (!hasDeclaredBody && fallbackJson is not null)
        {
            return fallbackJson;
        }

        SensitiveLeakLogSpy scratchSpy = new(null, new SecurityProbeCaptureContext());
        JsonObject? payload = EndpointPayloadSynthesizer.BuildJsonPayload(
            endpoint,
            options,
            scratchSpy,
            propertyOverrides);

        return payload is not null
            ? payload.ToJsonString()
            : (fallbackJson ?? "{}");
    }

    private static Dictionary<string, string> BuildRouteParameterOverrides(
        MApiSecurityEndpointNode endpoint,
        string effectiveId,
        IReadOnlyDictionary<string, string>? seededEntityIds)
    {
        Dictionary<string, string> overrides = new(StringComparer.OrdinalIgnoreCase);
        string template = endpoint.Transport.RouteTemplate;
        if (string.IsNullOrWhiteSpace(template) || !template.Contains('{', StringComparison.Ordinal))
        {
            return overrides;
        }

        int idx = 0;
        while (idx < template.Length)
        {
            int open = template.IndexOf('{', idx);
            if (open < 0)
            {
                break;
            }

            int close = template.IndexOf('}', open + 1);
            if (close < 0)
            {
                break;
            }

            string rawToken = template[(open + 1)..close];
            string paramName = ExtractTokenName(rawToken);
            string? constraint = ExtractTokenConstraint(rawToken);
            idx = close + 1;

            if (string.IsNullOrWhiteSpace(paramName) ||
                string.Equals(paramName, "tenantId", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(paramName, "tenant", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            MApiParameterDescriptor? descriptor = endpoint.Transport.Parameters
                .FirstOrDefault(p => string.Equals(p.Name, paramName, StringComparison.OrdinalIgnoreCase));
            string? typeHint = constraint ?? descriptor?.TypeName;

            string rawValue = TryResolveSeededIdForRouteParam(paramName, seededEntityIds) ?? effectiveId;
            overrides[paramName] = CoerceValueForTypeHint(rawValue, typeHint);
        }

        return overrides;
    }

    private static string? TryResolveSeededIdForRouteParam(
        string paramName,
        IReadOnlyDictionary<string, string>? seededEntityIds)
    {
        if (seededEntityIds is null || seededEntityIds.Count == 0 || string.IsNullOrWhiteSpace(paramName))
        {
            return null;
        }

        if (seededEntityIds.TryGetValue(paramName, out string? exact) && !string.IsNullOrWhiteSpace(exact))
        {
            return exact;
        }

        if (paramName.Length > 2 && paramName.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
        {
            string stem = paramName[..^2];
            if (seededEntityIds.TryGetValue(stem, out string? byStem) && !string.IsNullOrWhiteSpace(byStem))
            {
                return byStem;
            }

            if (seededEntityIds.TryGetValue(stem + "s", out string? byPlural) && !string.IsNullOrWhiteSpace(byPlural))
            {
                return byPlural;
            }
        }

        return null;
    }

    private static void AppendRouteTemplateSeedCandidateKeys(string? routeTemplate, List<string?> candidateKeys)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return;
        }

        string[] segments = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = segments.Length - 1; i >= 0; i--)
        {
            string seg = segments[i].Trim();
            if (seg.StartsWith('{') && seg.EndsWith('}'))
            {
                string paramName = ExtractTokenName(seg[1..^1]);
                if (string.IsNullOrWhiteSpace(paramName)
                    || string.Equals(paramName, "tenantId", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(paramName, "tenant", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                candidateKeys.Add(paramName);
                if (paramName.Length > 2 && paramName.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
                {
                    string stem = paramName[..^2];
                    candidateKeys.Add(stem);
                    candidateKeys.Add(stem + "s");
                }

                continue;
            }

            if (string.Equals(seg, "api", StringComparison.OrdinalIgnoreCase)
                || (seg.Length >= 2 && (seg[0] == 'v' || seg[0] == 'V') && char.IsDigit(seg[1])))
            {
                continue;
            }

            candidateKeys.Add(seg);
            candidateKeys.Add(Singularize(seg));
        }
    }

    private static string CoerceValueForTypeHint(string value, string? typeHint)
    {
        if (string.IsNullOrWhiteSpace(typeHint))
        {
            return value;
        }

        if (typeHint.Contains("guid", StringComparison.OrdinalIgnoreCase))
        {
            return Guid.TryParse(value, out Guid parsed)
                ? parsed.ToString("D")
                : Guid.NewGuid().ToString("D");
        }

        if (typeHint.Contains("int", StringComparison.OrdinalIgnoreCase) ||
            typeHint.Contains("long", StringComparison.OrdinalIgnoreCase))
        {
            return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num)
                ? num.ToString(CultureInfo.InvariantCulture)
                : "1";
        }

        return value;
    }

    private static bool MatchesAnyKeyword(string candidate, IReadOnlyCollection<string> keywords)
    {
        foreach (string keyword in keywords)
        {
            if (string.Equals(candidate, keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string ExtractTokenName(string rawToken)
    {
        int colon = rawToken.IndexOf(':');
        string core = colon >= 0 ? rawToken[..colon] : rawToken;
        return core.TrimStart('*').TrimEnd('?');
    }

    private static string? ExtractTokenConstraint(string rawToken)
    {
        int colon = rawToken.IndexOf(':');
        if (colon < 0 || colon + 1 >= rawToken.Length)
        {
            return null;
        }

        return rawToken[(colon + 1)..].TrimEnd('?');
    }

    private static string? ExtractShortTypeName(string? fullTypeName)
    {
        if (string.IsNullOrWhiteSpace(fullTypeName))
        {
            return null;
        }

        int lastDot = fullTypeName.LastIndexOf('.');
        return lastDot >= 0 && lastDot + 1 < fullTypeName.Length
            ? fullTypeName[(lastDot + 1)..]
            : fullTypeName;
    }

    private static string? TrimControllerSuffix(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return name.EndsWith("Controller", StringComparison.OrdinalIgnoreCase) && name.Length > "Controller".Length
            ? name[..^"Controller".Length]
            : name;
    }

    private static string? ExtractLastStaticSegment(string? basePath)
    {
        if (string.IsNullOrWhiteSpace(basePath))
        {
            return null;
        }

        string[] parts = basePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            if (!parts[i].StartsWith('{'))
            {
                return parts[i];
            }
        }

        return null;
    }

    private static string? Singularize(string? word)
    {
        if (string.IsNullOrWhiteSpace(word))
        {
            return null;
        }

        if (word.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && word.Length > 3)
        {
            return word[..^3] + "y";
        }

        if (word.EndsWith('s') && !word.EndsWith("ss", StringComparison.OrdinalIgnoreCase) && word.Length > 3)
        {
            return word[..^1];
        }

        return word;
    }
}
