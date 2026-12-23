using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Scenarios;

/// <summary>
/// Shared segment-aware route matching, entity ID resolution, and JSON payload helpers
/// for Enterprise business-logic attack scenario packs (<c>MSEC201</c>, <c>MSEC202</c>, <c>MSEC204</c>).
/// </summary>
internal static class BusinessLogicScenarioHelper
{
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
