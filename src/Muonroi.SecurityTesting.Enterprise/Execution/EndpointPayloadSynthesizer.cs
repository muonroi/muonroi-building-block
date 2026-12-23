using System.Text.RegularExpressions;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Execution;

/// <summary>
/// Tracks concrete <see cref="DbContext"/> types registered in the host <see cref="IServiceCollection"/>
/// so <c>MSEC104</c> Mass Assignment probes can inspect persisted entity state regardless of custom <see cref="DbContext"/> subclassing.
/// </summary>
internal sealed class RegisteredDbContextRegistry
{
    private readonly ConcurrentDictionary<Type, byte> _dbContextTypes = new();

    public IReadOnlyCollection<Type> DbContextTypes => [.. _dbContextTypes.Keys];

    public void Register(Type dbContextType)
    {
        if (typeof(DbContext).IsAssignableFrom(dbContextType) && !dbContextType.IsAbstract)
        {
            _dbContextTypes.TryAdd(dbContextType, 0);
        }
    }
}

/// <summary>
/// Synthesizes valid DTO JSON payloads, substitutes route/query templates, harvests entity identifiers from producer responses,
/// and inspects EF Core <see cref="DbContext"/> state for Mass Assignment (<c>MSEC104</c>).
/// </summary>
internal static class EndpointPayloadSynthesizer
{
    public const string HijackTenantValue = "tenant-hijack";
    public const string SpoofedOwnerString = "spoofed-owner";
    public static readonly Guid SpoofedOwnerGuid = Guid.Parse("99999999-9999-9999-9999-999999999999");
    public const string DefaultDisposableEntityGuid = "eeeeeeee-1111-4111-8111-111111111101";
    public const string DefaultProbeEmail = "owner.probe@example.com";
    public const string DefaultProbePhone = "0901234567";
    public const string DefaultOldPassword = "OldP@ssw0rd!2026";
    public const string DefaultNewPassword = "NewP@ssw0rd!2026";
    public const string DefaultPassword = "P@ssw0rd!2026";
    public const string DefaultProbeUsername = "probeuser01";
    public const string DefaultProbeDisplayName = "Security Probe Owner";

    private static readonly HashSet<string> ExcludedEntityIdStringPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "tenantId",
        "siteId",
        "correlationId",
        "traceId",
        "requestId",
        "creatorUserId",
        "createdById",
        "lastModifierUserId",
        "modifierUserId",
        "updatedById",
        "deletedUserId",
        "deletedById"
    };

    private static readonly HashSet<string> ExplicitEntityIdStringPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "id",
        "userId",
        "accountId",
        "memberId",
        "targetUserId",
        "entityId"
    };

    private static readonly string[] GenericRegexCandidatePool =
    [
        DefaultProbePhone,
        "+84901234567",
        DefaultProbeEmail,
        DefaultNewPassword,
        DefaultPassword,
        DefaultProbeUsername,
        DefaultDisposableEntityGuid,
        "SMP0123456",
        "1234567890",
        "123456",
        "ABC123",
        "AA",
        DefaultProbeDisplayName
    ];

    private static readonly string[] UrlFieldHints =
    [
        "url",
        "uri",
        "webhook",
        "callback",
        "endpoint",
        "target",
        "redirect",
        "destination"
    ];

    public static bool IsPublicEndpoint(MApiSecurityEndpointNode endpoint) =>
        endpoint.EndpointAuth.HasAllowAnonymous
        || endpoint.EndpointAuth.HasPublicEndpointAttribute
        || IsStandardInfrastructurePublicRoute(endpoint.EndpointId, endpoint.Transport.RouteTemplate);

    private static bool IsStandardInfrastructurePublicRoute(string? endpointId, string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return false;
        }

        string normalized = routeTemplate.Trim();
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        if (string.Equals(normalized, "/", StringComparison.Ordinal))
        {
            return string.Equals(endpointId?.Trim(), "GET /", StringComparison.OrdinalIgnoreCase);
        }

        return normalized.StartsWith("/.well-known/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/health", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("/health/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/grpc/live", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/grpc/ready", StringComparison.OrdinalIgnoreCase);
    }

    public static bool HasRoleOrPermissionRequirements(MApiSecurityEndpointNode endpoint) =>
        endpoint.EndpointAuth.Roles.Count > 0 ||
        endpoint.EndpointAuth.Permissions.Count > 0 ||
        (endpoint.Mediator is not null && (endpoint.Mediator.Roles.Count > 0 || endpoint.Mediator.Permissions.Count > 0));

    public static bool HasEntityRouteParameter(MApiSecurityEndpointNode endpoint)
    {
        string template = endpoint.Transport.RouteTemplate;
        if (!template.Contains('{', StringComparison.Ordinal))
        {
            return false;
        }

        foreach (string token in ExtractRouteTokens(template))
        {
            string paramName = ExtractTokenName(token);
            if (!string.Equals(paramName, "tenantId", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(paramName, "tenant", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string NormalizeResourceBasePath(string routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return "/";
        }

        string[] segments = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        List<string> staticPrefix = [];
        foreach (string seg in segments)
        {
            if (seg.StartsWith('{') && seg.EndsWith('}'))
            {
                string name = ExtractTokenName(seg[1..^1]);
                if (string.Equals(name, "tenantId", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "tenant", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "version", StringComparison.OrdinalIgnoreCase))
                {
                    staticPrefix.Add(seg);
                    continue;
                }

                break;
            }

            staticPrefix.Add(seg);
        }

        return "/" + string.Join("/", staticPrefix);
    }

    public static string BuildRequestUri(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        string? targetEntityId = null,
        string? tenantRouteOverride = null,
        IReadOnlyDictionary<string, string>? parameterOverrides = null)
    {
        string template = string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate)
            ? "/"
            : endpoint.Transport.RouteTemplate;

        if (!template.StartsWith('/'))
        {
            template = "/" + template;
        }

        StringBuilder pathBuilder = new();
        int index = 0;
        while (index < template.Length)
        {
            int openBrace = template.IndexOf('{', index);
            if (openBrace < 0)
            {
                pathBuilder.Append(template, index, template.Length - index);
                break;
            }

            pathBuilder.Append(template, index, openBrace - index);
            int closeBrace = template.IndexOf('}', openBrace + 1);
            if (closeBrace < 0)
            {
                pathBuilder.Append(template, openBrace, template.Length - openBrace);
                break;
            }

            string rawToken = template[(openBrace + 1)..closeBrace];
            bool isCatchAll = rawToken.StartsWith('*');
            string paramName = ExtractTokenName(rawToken);
            string? constraint = ExtractTokenConstraint(rawToken);

            string replacement = ResolveRouteSegmentValue(
                endpoint,
                paramName,
                constraint,
                options,
                targetEntityId,
                tenantRouteOverride,
                parameterOverrides);

            if (isCatchAll && replacement.Contains('/', StringComparison.Ordinal))
            {
                string[] segments = replacement.Split('/');
                for (int i = 0; i < segments.Length; i++)
                {
                    segments[i] = Uri.EscapeDataString(segments[i]);
                }

                pathBuilder.Append(string.Join('/', segments));
            }
            else
            {
                pathBuilder.Append(Uri.EscapeDataString(replacement));
            }

            index = closeBrace + 1;
        }

        List<string> queryPairs = [];
        HashSet<string> emittedQueryNames = new(StringComparer.OrdinalIgnoreCase);

        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            if (!string.Equals(param.Source, "Query", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (TryGetParameterOverrideCaseInsensitive(parameterOverrides, param.Name, out string overridden))
            {
                queryPairs.Add($"{Uri.EscapeDataString(param.Name)}={Uri.EscapeDataString(overridden)}");
                emittedQueryNames.Add(param.Name);
            }
            else if (!param.IsOptional)
            {
                string defaultVal = SynthesizeScalarString(param.Name, param.TypeName);
                queryPairs.Add($"{Uri.EscapeDataString(param.Name)}={Uri.EscapeDataString(defaultVal)}");
                emittedQueryNames.Add(param.Name);
            }
        }

        if (parameterOverrides is not null)
        {
            foreach (KeyValuePair<string, string> kvp in parameterOverrides)
            {
                if (!emittedQueryNames.Contains(kvp.Key) && !RouteContainsParameter(template, kvp.Key))
                {
                    queryPairs.Add($"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(kvp.Value)}");
                }
            }
        }

        string builtPath = pathBuilder.ToString();
        return queryPairs.Count == 0
            ? builtPath
            : $"{builtPath}?{string.Join("&", queryPairs)}";
    }

    public static bool MethodSupportsBody(string httpMethod) =>
        string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase);

    public static JsonObject? BuildJsonPayload(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        SensitiveLeakLogSpy leakSpy,
        IReadOnlyDictionary<string, JsonNode?>? propertyOverrides = null,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds = null,
        IReadOnlySet<string>? protectedPersonaIds = null)
    {
        if (!MethodSupportsBody(endpoint.Transport.HttpMethod))
        {
            return null;
        }

        Type? bodyType = ResolveClrType(endpoint.Transport.RequestBodyTypeName);
        if (bodyType is null &&
            endpoint.ValidationAndStorage.FieldConstraints.Count == 0 &&
            propertyOverrides is null &&
            !endpoint.Transport.Parameters.Any(static p => string.Equals(p.Source, "Body", StringComparison.OrdinalIgnoreCase)))
        {
            return new JsonObject();
        }

        HashSet<string> sensitiveNames = CollectSensitivePropertyNames(endpoint, bodyType);
        JsonObject root = bodyType is not null
            ? BuildJsonObjectForType(bodyType, endpoint, options, leakSpy, sensitiveNames, depth: 0, disposableTargetEntityIds, protectedPersonaIds)
            : BuildJsonObjectFromMetadata(endpoint, options, leakSpy, sensitiveNames, disposableTargetEntityIds, protectedPersonaIds);

        if (propertyOverrides is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> overrideEntry in propertyOverrides)
            {
                SetPropertyCaseInsensitive(root, overrideEntry.Key, overrideEntry.Value?.DeepClone());
            }
        }

        return root;
    }

    public static IReadOnlyList<string> DiscoverStringBodyProperties(MApiSecurityEndpointNode endpoint)
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        Type? bodyType = ResolveClrType(endpoint.Transport.RequestBodyTypeName);
        if (bodyType is not null)
        {
            foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.PropertyType == typeof(string) || prop.PropertyType == typeof(Uri))
                {
                    names.Add(JsonNamingPolicy.CamelCase.ConvertName(prop.Name));
                }
            }
        }

        foreach (MFieldConstraintDescriptor field in endpoint.ValidationAndStorage.FieldConstraints)
        {
            if (field.TypeName.Contains("String", StringComparison.OrdinalIgnoreCase) ||
                field.TypeName.Contains("Uri", StringComparison.OrdinalIgnoreCase))
            {
                string leaf = field.FieldPath.Split('.').Last();
                if (!string.IsNullOrWhiteSpace(leaf))
                {
                    names.Add(JsonNamingPolicy.CamelCase.ConvertName(leaf));
                }
            }
        }

        return [.. names];
    }

    public static IReadOnlyList<string> DiscoverStringQueryOrRouteParameters(MApiSecurityEndpointNode endpoint)
    {
        List<string> names = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            bool isQueryOrRoute =
                string.Equals(param.Source, "Query", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(param.Source, "Route", StringComparison.OrdinalIgnoreCase);

            if (!isQueryOrRoute)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(param.TypeName) ||
                param.TypeName.Contains("String", StringComparison.OrdinalIgnoreCase) ||
                param.TypeName.Contains("Uri", StringComparison.OrdinalIgnoreCase))
            {
                // Skip constrained route parameters like {id:guid} or {id:int}.
                if (string.Equals(param.Source, "Route", StringComparison.OrdinalIgnoreCase) &&
                    HasNonStringRouteConstraint(endpoint.Transport.RouteTemplate, param.Name))
                {
                    continue;
                }

                if (seen.Add(param.Name))
                {
                    names.Add(param.Name);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate))
        {
            foreach (string rawToken in ExtractRouteTokens(endpoint.Transport.RouteTemplate))
            {
                if (!rawToken.StartsWith('*'))
                {
                    continue;
                }

                string paramName = ExtractTokenName(rawToken);
                if (string.IsNullOrWhiteSpace(paramName) ||
                    string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(paramName, "apiVersion", StringComparison.OrdinalIgnoreCase) ||
                    HasNonStringRouteConstraint(endpoint.Transport.RouteTemplate, paramName))
                {
                    continue;
                }

                if (seen.Add(paramName))
                {
                    names.Add(paramName);
                }
            }
        }

        return names;
    }

    public static bool IsRouteParameter(string? routeTemplate, string paramName) =>
        !string.IsNullOrWhiteSpace(routeTemplate) &&
        !string.IsNullOrWhiteSpace(paramName) &&
        RouteContainsParameter(routeTemplate, paramName);

    public static bool IsCatchAllRouteParameter(string? routeTemplate, string paramName)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate) || string.IsNullOrWhiteSpace(paramName))
        {
            return false;
        }

        foreach (string rawToken in ExtractRouteTokens(routeTemplate))
        {
            if (rawToken.StartsWith('*') &&
                string.Equals(ExtractTokenName(rawToken), paramName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool LooksLikeUrlField(string fieldName) =>
        UrlFieldHints.Any(hint => fieldName.Contains(hint, StringComparison.OrdinalIgnoreCase));

    public static HashSet<string> CollectSensitivePropertyNames(MApiSecurityEndpointNode endpoint, Type? bodyType = null)
    {
        HashSet<string> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (string name in endpoint.ValidationAndStorage.SensitivePropertyNames)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                result.Add(name.Trim());
            }
        }

        foreach (MFieldConstraintDescriptor constraint in endpoint.ValidationAndStorage.FieldConstraints.Where(static c => c.IsSensitive))
        {
            string leaf = constraint.FieldPath.Split('.').Last();
            if (!string.IsNullOrWhiteSpace(leaf))
            {
                result.Add(leaf);
            }
        }

        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters.Where(static p => p.IsSensitive))
        {
            if (!string.IsNullOrWhiteSpace(param.Name))
            {
                result.Add(param.Name);
            }
        }

        Type? resolvedBody = bodyType ?? ResolveClrType(endpoint.Transport.RequestBodyTypeName);
        CollectSensitiveFromClrType(resolvedBody, result);
        CollectSensitiveFromClrType(ResolveClrType(endpoint.Transport.ResponseTypeName), result);
        CollectSensitiveFromClrType(ResolveClrType(endpoint.ValidationAndStorage.MappedEntityTypeName), result);

        return result;
    }

    public static string? TryHarvestEntityId(HttpResponseMessage response, string? responseBody)
    {
        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(responseBody);
                string? extracted = ExtractIdFromJsonElement(doc.RootElement);
                if (!string.IsNullOrWhiteSpace(extracted))
                {
                    return extracted;
                }
            }
            catch (JsonException)
            {
                // Response may be plain text rather than JSON; continue to Location header inspection.
            }
        }

        Uri? location = response.Headers.Location;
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

        return null;
    }

    public static bool IsMeaningfulBolaResponse(string httpMethod, HttpStatusCode statusCode, string? responseBody)
    {
        int code = (int)statusCode;
        if (code is < 200 or >= 300)
        {
            return false;
        }

        if (!string.Equals(httpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(responseBody))
            {
                return true;
            }

            return !IsExplicitNullOrEmptyEnvelope(responseBody);
        }

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        return !IsExplicitNullOrEmptyEnvelope(responseBody);
    }

    public static Type? ResolveClrType(string? fullTypeName)
    {
        if (string.IsNullOrWhiteSpace(fullTypeName))
        {
            return null;
        }

        Type? direct = Type.GetType(fullTypeName, throwOnError: false);
        if (direct is not null)
        {
            return direct;
        }

        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic)
            {
                continue;
            }

            Type? candidate = assembly.GetType(fullTypeName, throwOnError: false);
            if (candidate is not null)
            {
                return candidate;
            }
        }

        return null;
    }

    public static IReadOnlyList<DbContext> ResolveScopedDbContexts(IServiceProvider scopedServices)
    {
        List<DbContext> contexts = [];
        HashSet<DbContext> unique = new(ReferenceEqualityComparer.Instance);

        void TryAddContext(DbContext? ctx)
        {
            if (ctx is not null && unique.Add(ctx))
            {
                contexts.Add(ctx);
            }
        }

        RegisteredDbContextRegistry? registry = scopedServices.GetService<RegisteredDbContextRegistry>();
        if (registry is not null)
        {
            foreach (Type dbType in registry.DbContextTypes)
            {
                TryAddContext(scopedServices.GetService(dbType) as DbContext);
            }
        }

        TryAddContext(scopedServices.GetService<DbContext>());
        TryAddContext(scopedServices.GetService<Muonroi.Data.EntityFrameworkCore.Entity.MDbContext>());

        foreach (Type candidateDbType in DiscoverLoadedDbContextTypes())
        {
            TryAddContext(scopedServices.GetService(candidateDbType) as DbContext);
        }

        return contexts;
    }

    private static IReadOnlyList<Type> DiscoverLoadedDbContextTypes()
    {
        List<Type> result = [];
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic)
            {
                continue;
            }

            string? asmName = assembly.GetName().Name;
            if (asmName is not null &&
                (asmName.StartsWith("System.", StringComparison.Ordinal) ||
                 asmName.StartsWith("Microsoft.", StringComparison.Ordinal) ||
                 asmName.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = [.. ex.Types.OfType<Type>()];
            }

            foreach (Type type in types)
            {
                if (!type.IsAbstract &&
                    !type.ContainsGenericParameters &&
                    typeof(DbContext).IsAssignableFrom(type))
                {
                    result.Add(type);
                }
            }
        }

        return result;
    }

    private static bool IsExplicitNullOrEmptyEnvelope(string responseBody)
    {
        string trimmed = responseBody.Trim();
        if (string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "[]", StringComparison.Ordinal) ||
            string.Equals(trimmed, "{}", StringComparison.Ordinal) ||
            string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 0)
            {
                return true;
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (string statusKey in new[] { "isSuccess", "isOK", "isOk", "succeeded", "success" })
                {
                    if (TryGetPropertyIgnoreCase(root, statusKey, out JsonElement statusVal) &&
                        statusVal.ValueKind == JsonValueKind.False)
                    {
                        return true;
                    }
                }

                foreach (string wrapperKey in new[] { "data", "result", "value", "item", "items" })
                {
                    if (TryGetPropertyIgnoreCase(root, wrapperKey, out JsonElement child))
                    {
                        if (child.ValueKind == JsonValueKind.Null)
                        {
                            return true;
                        }

                        if (child.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(child.GetString()))
                        {
                            return true;
                        }

                        if (child.ValueKind == JsonValueKind.Array && child.GetArrayLength() == 0)
                        {
                            return true;
                        }

                        if (child.ValueKind == JsonValueKind.Object && !child.EnumerateObject().Any())
                        {
                            return true;
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static string? ExtractIdFromJsonElement(JsonElement element)
    {
        if (element.ValueKind is JsonValueKind.String)
        {
            return element.GetString();
        }

        if (element.ValueKind is JsonValueKind.Number)
        {
            return element.GetRawText();
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (string key in new[] { "id", "entityId" })
        {
            if (TryGetPropertyIgnoreCase(element, key, out JsonElement idProp))
            {
                string? val = ScalarJsonElementToString(idProp);
                if (!string.IsNullOrWhiteSpace(val))
                {
                    return val;
                }
            }
        }

        foreach (string envelope in new[] { "data", "result", "value", "item" })
        {
            if (TryGetPropertyIgnoreCase(element, envelope, out JsonElement child))
            {
                string? nested = ExtractIdFromJsonElement(child);
                if (!string.IsNullOrWhiteSpace(nested))
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private static string? ScalarJsonElementToString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            _ => null
        };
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

    private static void CollectSensitiveFromClrType(Type? type, HashSet<string> target)
    {
        if (type is null)
        {
            return;
        }

        bool classSensitive = type.GetCustomAttribute<MTraceSensitiveAttribute>(inherit: true) is not null;
        foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (classSensitive || prop.GetCustomAttribute<MTraceSensitiveAttribute>(inherit: true) is not null)
            {
                target.Add(prop.Name);
            }
        }
    }

    private enum RangeBoundKind
    {
        None = 0,
        Start = 1,
        End = 2
    }

    private static readonly HashSet<string> RangeStartTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "start",
        "from",
        "min",
        "begin",
        "lower",
        "since"
    };

    private static readonly HashSet<string> RangeEndTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "end",
        "to",
        "max",
        "finish",
        "upper",
        "until"
    };

    private static JsonObject BuildJsonObjectForType(
        Type type,
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        SensitiveLeakLogSpy leakSpy,
        HashSet<string> sensitiveNames,
        int depth,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds)
    {
        JsonObject obj = new();
        if (depth > 2)
        {
            return obj;
        }

        DateTimeOffset baseUtc = DateTimeOffset.UtcNow;
        Dictionary<string, MFieldConstraintDescriptor> constraintsByJsonName = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Type> propTypesByJsonName = new(StringComparer.OrdinalIgnoreCase);

        foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            // Skip auto-generated audit/soft-delete columns during normal valid baseline seeding.
            if (string.Equals(prop.Name, nameof(MEntity.IsDeleted), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, nameof(MEntity.DeletionTime), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, nameof(MEntity.DeletedDateTs), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, nameof(MEntity.DeletedUserId), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, nameof(MEntity.DomainEvents), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Skip Id/EntityId on POST so database identity / server generation runs cleanly.
            if (string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(prop.Name, "Id", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(prop.Name, "EntityId", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            string jsonName = JsonNamingPolicy.CamelCase.ConvertName(prop.Name);
            MFieldConstraintDescriptor? constraint = endpoint.ValidationAndStorage.FieldConstraints
                .FirstOrDefault(c => string.Equals(c.FieldPath.Split('.').Last(), prop.Name, StringComparison.OrdinalIgnoreCase));

            if (constraint is not null)
            {
                constraintsByJsonName[jsonName] = constraint;
            }

            propTypesByJsonName[jsonName] = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;

            if (sensitiveNames.Contains(prop.Name) && (prop.PropertyType == typeof(string) || prop.PropertyType == typeof(object)))
            {
                string canary = leakSpy.TrackSensitiveCanary(prop.Name, options.SensitiveCanaryValue);
                obj[jsonName] = canary;
                continue;
            }

            JsonNode? synthesized = SynthesizePropertyNode(
                prop.Name,
                prop.PropertyType,
                constraint,
                endpoint,
                options,
                leakSpy,
                sensitiveNames,
                depth,
                baseUtc,
                disposableTargetEntityIds,
                protectedPersonaIds);
            if (synthesized is not null)
            {
                obj[jsonName] = synthesized;
            }
        }

        ReconcileRangePairs(obj, constraintsByJsonName, propTypesByJsonName);
        return obj;
    }

    private static JsonObject BuildJsonObjectFromMetadata(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        SensitiveLeakLogSpy leakSpy,
        HashSet<string> sensitiveNames,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds)
    {
        JsonObject obj = new();
        DateTimeOffset baseUtc = DateTimeOffset.UtcNow;
        Dictionary<string, MFieldConstraintDescriptor> constraintsByJsonName = new(StringComparer.OrdinalIgnoreCase);

        foreach (MFieldConstraintDescriptor constraint in endpoint.ValidationAndStorage.FieldConstraints)
        {
            string propName = constraint.FieldPath.Split('.').Last();
            if (string.IsNullOrWhiteSpace(propName))
            {
                continue;
            }

            string jsonName = JsonNamingPolicy.CamelCase.ConvertName(propName);
            constraintsByJsonName[jsonName] = constraint;

            if (sensitiveNames.Contains(propName) || constraint.IsSensitive)
            {
                obj[jsonName] = leakSpy.TrackSensitiveCanary(propName, options.SensitiveCanaryValue);
                continue;
            }

            obj[jsonName] = SynthesizeConstrainedStringOrNumber(
                propName,
                constraint,
                options,
                baseUtc,
                disposableTargetEntityIds,
                protectedPersonaIds);
        }

        ReconcileRangePairs(obj, constraintsByJsonName, propTypesByJsonName: null);
        return obj;
    }

    private static JsonNode? SynthesizePropertyNode(
        string propName,
        Type rawType,
        MFieldConstraintDescriptor? constraint,
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        SensitiveLeakLogSpy leakSpy,
        HashSet<string> sensitiveNames,
        int depth,
        DateTimeOffset baseUtc,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds)
    {
        Type propType = Nullable.GetUnderlyingType(rawType) ?? rawType;

        if (propType == typeof(string))
        {
            if (string.Equals(propName, "TenantId", StringComparison.OrdinalIgnoreCase))
            {
                return options.TenantAId;
            }

            return SynthesizeStringValue(propName, constraint, disposableTargetEntityIds, protectedPersonaIds);
        }

        if (propType == typeof(bool))
        {
            return false;
        }

        if (propType == typeof(int) || propType == typeof(long) || propType == typeof(short) || propType == typeof(byte))
        {
            decimal defaultValue = ResolveDefaultNumericValue(propName, isByte: propType == typeof(byte));
            decimal computed = ClampToClrNumericRange(ComputeValidDecimal(constraint, defaultValue), propType);
            return (long)computed;
        }

        if (propType == typeof(decimal) || propType == typeof(double) || propType == typeof(float))
        {
            decimal defaultValue = ResolveDefaultNumericValue(propName, isByte: false);
            decimal dec = ComputeValidDecimal(constraint, defaultValue);
            return dec;
        }

        if (propType == typeof(Guid))
        {
            if (string.Equals(propName, nameof(MEntity.CreatorUserId), StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParse(options.UserAId, out Guid ownerGuid))
            {
                return ownerGuid.ToString();
            }

            if (IsEntityIdStringPropertyName(propName))
            {
                if (TryResolveDisposableTargetId(propName, disposableTargetEntityIds, protectedPersonaIds, out string disposableId) &&
                    Guid.TryParse(disposableId, out Guid disposableGuid) &&
                    disposableGuid != Guid.Empty)
                {
                    return disposableGuid.ToString();
                }

                return DefaultDisposableEntityGuid;
            }

            return "22222222-2222-2222-2222-222222222222";
        }

        if (propType == typeof(DateTime) || propType == typeof(DateTimeOffset))
        {
            DateTimeOffset value = ClassifyRangeBound(propName) == RangeBoundKind.End
                ? baseUtc.AddDays(1)
                : baseUtc;
            return value.ToString("O", CultureInfo.InvariantCulture);
        }

        if (propType == typeof(DateOnly))
        {
            DateTimeOffset value = ClassifyRangeBound(propName) == RangeBoundKind.End
                ? baseUtc.AddDays(1)
                : baseUtc;
            return DateOnly.FromDateTime(value.UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (propType == typeof(Uri))
        {
            return "https://example.invalid/callback";
        }

        if (propType.IsEnum)
        {
            Array values = Enum.GetValues(propType);
            return values.Length > 0 ? Convert.ToInt32(values.GetValue(0), CultureInfo.InvariantCulture) : 0;
        }

        if (typeof(System.Collections.IEnumerable).IsAssignableFrom(propType) && propType != typeof(string))
        {
            return new JsonArray();
        }

        if (propType.IsClass && propType != typeof(object))
        {
            return BuildJsonObjectForType(propType, endpoint, options, leakSpy, sensitiveNames, depth + 1, disposableTargetEntityIds, protectedPersonaIds);
        }

        return null;
    }

    private static JsonNode SynthesizeConstrainedStringOrNumber(
        string propName,
        MFieldConstraintDescriptor constraint,
        EnterpriseSecurityAuditOptions options,
        DateTimeOffset baseUtc,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds)
    {
        if (constraint.TypeName.Contains("Int", StringComparison.OrdinalIgnoreCase) ||
            constraint.TypeName.Contains("Decimal", StringComparison.OrdinalIgnoreCase) ||
            constraint.TypeName.Contains("Double", StringComparison.OrdinalIgnoreCase) ||
            constraint.TypeName.Contains("Single", StringComparison.OrdinalIgnoreCase) ||
            constraint.TypeName.Contains("Byte", StringComparison.OrdinalIgnoreCase))
        {
            bool isByte = constraint.TypeName.Contains("Byte", StringComparison.OrdinalIgnoreCase);
            decimal defaultValue = ResolveDefaultNumericValue(propName, isByte);
            return ComputeValidDecimal(constraint, defaultValue);
        }

        if (constraint.TypeName.Contains("DateTime", StringComparison.OrdinalIgnoreCase))
        {
            DateTimeOffset value = ClassifyRangeBound(propName) == RangeBoundKind.End
                ? baseUtc.AddDays(1)
                : baseUtc;
            return value.ToString("O", CultureInfo.InvariantCulture);
        }

        if (constraint.TypeName.Contains("DateOnly", StringComparison.OrdinalIgnoreCase))
        {
            DateTimeOffset value = ClassifyRangeBound(propName) == RangeBoundKind.End
                ? baseUtc.AddDays(1)
                : baseUtc;
            return DateOnly.FromDateTime(value.UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (constraint.TypeName.Contains("Boolean", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(propName, "TenantId", StringComparison.OrdinalIgnoreCase))
        {
            return options.TenantAId;
        }

        return SynthesizeStringValue(propName, constraint, disposableTargetEntityIds, protectedPersonaIds);
    }

    internal static bool IsProtectedPersonaId(string? candidateId, IReadOnlySet<string>? protectedPersonaIds)
    {
        if (string.IsNullOrWhiteSpace(candidateId) || protectedPersonaIds is null || protectedPersonaIds.Count == 0)
        {
            return false;
        }

        string trimmed = candidateId.Trim();
        if (protectedPersonaIds.Contains(trimmed))
        {
            return true;
        }

        if (Guid.TryParse(trimmed, out Guid parsedCandidate))
        {
            foreach (string protectedId in protectedPersonaIds)
            {
                if (Guid.TryParse(protectedId, out Guid parsedProtected) && parsedProtected == parsedCandidate)
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static bool IsEntityIdStringPropertyName(string? propName)
    {
        if (string.IsNullOrWhiteSpace(propName))
        {
            return false;
        }

        string trimmed = propName.Trim();
        if (ExcludedEntityIdStringPropertyNames.Contains(trimmed))
        {
            return false;
        }

        if (ExplicitEntityIdStringPropertyNames.Contains(trimmed))
        {
            return true;
        }

        if (trimmed.Length > 2 &&
            (trimmed.EndsWith("Id", StringComparison.Ordinal) ||
             trimmed.EndsWith("ID", StringComparison.Ordinal) ||
             trimmed.EndsWith("_id", StringComparison.OrdinalIgnoreCase) ||
             trimmed.EndsWith("-id", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    internal static bool TryResolveDisposableTargetId(
        string propName,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        out string resolvedId)
    {
        resolvedId = string.Empty;
        if (disposableTargetEntityIds is null || disposableTargetEntityIds.Count == 0)
        {
            return false;
        }

        string trimmed = propName.Trim();
        List<string> candidateKeys = [trimmed];
        if (trimmed.Length > 2 && trimmed.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
        {
            string stem = trimmed[..^2];
            if (!string.IsNullOrWhiteSpace(stem))
            {
                candidateKeys.Add(stem);
                candidateKeys.Add(stem + "s");
            }
        }

        if (trimmed.StartsWith("target", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 6)
        {
            string withoutTarget = trimmed[6..];
            candidateKeys.Add(withoutTarget);
            if (withoutTarget.Length > 2 && withoutTarget.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
            {
                string stem = withoutTarget[..^2];
                candidateKeys.Add(stem);
                candidateKeys.Add(stem + "s");
            }
        }

        candidateKeys.Add("id");
        candidateKeys.Add("*");

        foreach (string key in candidateKeys)
        {
            foreach (KeyValuePair<string, string> entry in disposableTargetEntityIds)
            {
                if (!string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string candidate = entry.Value?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(candidate) ||
                    (Guid.TryParse(candidate, out Guid g) && g == Guid.Empty) ||
                    IsProtectedPersonaId(candidate, protectedPersonaIds))
                {
                    continue;
                }

                resolvedId = candidate;
                return true;
            }
        }

        return false;
    }

    internal static bool LooksLikeEmailField(string propName) =>
        !string.IsNullOrWhiteSpace(propName) &&
        (propName.Contains("email", StringComparison.OrdinalIgnoreCase) ||
         propName.Contains("mail", StringComparison.OrdinalIgnoreCase));

    internal static bool LooksLikePhoneField(string propName)
    {
        if (string.IsNullOrWhiteSpace(propName))
        {
            return false;
        }

        if (propName.Contains("phone", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("mobile", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        List<string> tokens = SplitIdentifierTokens(propName);
        foreach (string token in tokens)
        {
            if (string.Equals(token, "tel", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "telno", StringComparison.OrdinalIgnoreCase) ||
                token.StartsWith("teleph", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool LooksLikePasswordField(string propName) =>
        !string.IsNullOrWhiteSpace(propName) &&
        (propName.Contains("password", StringComparison.OrdinalIgnoreCase) ||
         propName.Contains("pwd", StringComparison.OrdinalIgnoreCase) ||
         propName.Contains("secret", StringComparison.OrdinalIgnoreCase));

    internal static string SynthesizePasswordValue(string propName, int attempt = 0)
    {
        int slot = Math.Abs(attempt) % 3;
        if (propName.Contains("old", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("current", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("previous", StringComparison.OrdinalIgnoreCase))
        {
            return slot switch
            {
                0 => DefaultOldPassword,
                1 => "OldP@ssw0rd!2027",
                _ => "CurrP@ssw0rd!2026"
            };
        }

        if (propName.Contains("new", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("confirm", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("next", StringComparison.OrdinalIgnoreCase))
        {
            return slot switch
            {
                0 => DefaultNewPassword,
                1 => "NewP@ssw0rd!2027",
                _ => "NextP@ssw0rd!2026"
            };
        }

        return slot switch
        {
            0 => DefaultPassword,
            1 => "Str0ng#Pass2026!",
            _ => "ProbeP@ssw0rd!26"
        };
    }

    internal static bool LooksLikeUsernameField(string propName) =>
        !string.IsNullOrWhiteSpace(propName) &&
        (propName.Contains("username", StringComparison.OrdinalIgnoreCase) ||
         propName.Contains("login", StringComparison.OrdinalIgnoreCase));

    internal static bool LooksLikeDisplayNameField(string propName)
    {
        if (string.IsNullOrWhiteSpace(propName) ||
            LooksLikeUsernameField(propName) ||
            propName.Contains("filename", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("hostname", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return propName.Contains("fullname", StringComparison.OrdinalIgnoreCase) ||
               propName.Contains("displayname", StringComparison.OrdinalIgnoreCase) ||
               propName.Contains("customername", StringComparison.OrdinalIgnoreCase) ||
               propName.Contains("name", StringComparison.OrdinalIgnoreCase);
    }

    internal static string SynthesizeStringValue(
        string propName,
        MFieldConstraintDescriptor? constraint,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds = null,
        IReadOnlySet<string>? protectedPersonaIds = null)
    {
        string candidate;
        bool isSemanticValue = true;

        if (constraint?.IsEmail == true || LooksLikeEmailField(propName))
        {
            candidate = DefaultProbeEmail;
        }
        else if (LooksLikeUrlField(propName))
        {
            candidate = "https://example.invalid/webhook";
        }
        else if (LooksLikePhoneField(propName))
        {
            candidate = DefaultProbePhone;
        }
        else if (LooksLikePasswordField(propName))
        {
            candidate = SynthesizePasswordValue(propName);
        }
        else if (IsEntityIdStringPropertyName(propName))
        {
            candidate = TryResolveDisposableTargetId(propName, disposableTargetEntityIds, protectedPersonaIds, out string disposableId)
                ? disposableId
                : DefaultDisposableEntityGuid;
        }
        else if (LooksLikeUsernameField(propName))
        {
            candidate = DefaultProbeUsername;
        }
        else if (LooksLikeDisplayNameField(propName))
        {
            candidate = DefaultProbeDisplayName;
        }
        else
        {
            isSemanticValue = false;
            if (constraint?.MaxLength is int maxLen && maxLen > 0)
            {
                int minLen = constraint.MinLength is int ml && ml > 0 ? ml : 1;
                int targetLen = Math.Max(minLen, Math.Min(maxLen, maxLen <= 10 ? maxLen : 10));
                if (targetLen > maxLen)
                {
                    targetLen = maxLen;
                }

                if (maxLen <= 2)
                {
                    candidate = "AA"[..targetLen];
                }
                else if (maxLen <= 10)
                {
                    const string compactAlphanumericSeed = "SMP0123456";
                    candidate = compactAlphanumericSeed[..targetLen];
                }
                else
                {
                    candidate = $"muonroi-{propName.ToLowerInvariant()}-seed";
                }
            }
            else
            {
                candidate = $"muonroi-{propName.ToLowerInvariant()}-seed";
            }
        }

        if (!string.IsNullOrWhiteSpace(constraint?.RegexPattern))
        {
            candidate = EnsureMatchesRegexConstraint(candidate, constraint.RegexPattern, constraint.MinLength, constraint.MaxLength);
        }

        candidate = ApplyStringLengthBounds(candidate, constraint, preserveHyphenTrim: !isSemanticValue);
        return candidate;
    }

    internal static string EnsureMatchesRegexConstraint(
        string currentCandidate,
        string regexPattern,
        int? minLength,
        int? maxLength,
        IMLog? logger = null)
    {
        if (MatchesRegexSafe(currentCandidate, regexPattern, logger) && SatisfiesLengthBounds(currentCandidate, minLength, maxLength))
        {
            return currentCandidate;
        }

        foreach (string probe in GenericRegexCandidatePool)
        {
            if (SatisfiesLengthBounds(probe, minLength, maxLength) && MatchesRegexSafe(probe, regexPattern, logger))
            {
                return probe;
            }
        }

        int desiredLen = ResolveDesiredLength(minLength, maxLength, fallbackLength: 10);
        string[] generatedCandidates =
        [
            new string('0', Math.Max(1, desiredLen)),
            "0901234567890123456789"[..Math.Min(desiredLen, 22)],
            "PROBE0123456789ABCDEF"[..Math.Min(desiredLen, 21)],
            "probe0123456789abcdef"[..Math.Min(desiredLen, 21)],
            "Probe01!Aa23456789012"[..Math.Min(desiredLen, 21)]
        ];

        foreach (string generated in generatedCandidates)
        {
            if (SatisfiesLengthBounds(generated, minLength, maxLength) && MatchesRegexSafe(generated, regexPattern, logger))
            {
                return generated;
            }
        }

        return currentCandidate;
    }

    private static bool MatchesRegexSafe(string value, string pattern, IMLog? logger)
    {
        try
        {
            return Regex.IsMatch(value, pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100));
        }
        catch (ArgumentException ex)
        {
            // Invalid regex metadata on DTO/validator cannot match synthesized probes; log via IMLog when available.
            logger?.Debug("[EndpointPayloadSynthesizer] Invalid regex pattern '{Pattern}': {Message}", pattern, ex.Message);
            return false;
        }
        catch (RegexMatchTimeoutException ex)
        {
            // Regex evaluation exceeded bounded safety timeout; log via IMLog when available and skip this candidate.
            logger?.Debug("[EndpointPayloadSynthesizer] Regex evaluation timed out for pattern '{Pattern}': {Message}", pattern, ex.Message);
            return false;
        }
    }

    private static bool SatisfiesLengthBounds(string value, int? minLength, int? maxLength)
    {
        if (minLength is int min && min > 0 && value.Length < min)
        {
            return false;
        }

        if (maxLength is int max && max > 0 && value.Length > max)
        {
            return false;
        }

        return true;
    }

    private static int ResolveDesiredLength(int? minLength, int? maxLength, int fallbackLength)
    {
        int min = minLength is int mn && mn > 0 ? mn : 1;
        int max = maxLength is int mx && mx > 0 ? mx : Math.Max(min, fallbackLength);
        return Math.Clamp(fallbackLength, min, Math.Max(min, max));
    }

    private static string ApplyStringLengthBounds(
        string candidate,
        MFieldConstraintDescriptor? constraint,
        bool preserveHyphenTrim)
    {
        if (constraint is null)
        {
            return candidate;
        }

        if (constraint.MinLength is int minLength && candidate.Length < minLength)
        {
            candidate = candidate.PadRight(minLength, 'a');
        }

        if (constraint.MaxLength is int maxLength && maxLength > 0 && candidate.Length > maxLength)
        {
            candidate = candidate[..maxLength];
            if (preserveHyphenTrim && candidate.EndsWith('-'))
            {
                candidate = candidate[..^1] + "a";
            }
        }

        return candidate;
    }

    private static decimal ResolveDefaultNumericValue(string propName, bool isByte)
    {
        return ClassifyRangeBound(propName) switch
        {
            RangeBoundKind.Start => isByte ? 10m : 1000m,
            RangeBoundKind.End => isByte ? 20m : 2000m,
            _ => 10m
        };
    }

    private static decimal ClampToClrNumericRange(decimal value, Type clrType)
    {
        if (clrType == typeof(byte))
        {
            return Math.Clamp(value, byte.MinValue, byte.MaxValue);
        }

        if (clrType == typeof(short))
        {
            return Math.Clamp(value, short.MinValue, short.MaxValue);
        }

        if (clrType == typeof(int))
        {
            return Math.Clamp(value, int.MinValue, int.MaxValue);
        }

        return value;
    }

    private static void ReconcileRangePairs(
        JsonObject obj,
        IReadOnlyDictionary<string, MFieldConstraintDescriptor> constraintsByJsonName,
        IReadOnlyDictionary<string, Type>? propTypesByJsonName)
    {
        Dictionary<string, string> startKeysByCanonical = new(StringComparer.OrdinalIgnoreCase);
        List<(string EndKey, string CanonicalKey)> endKeys = [];

        foreach (KeyValuePair<string, JsonNode?> kvp in obj)
        {
            RangeBoundKind bound = ClassifyRangeBound(kvp.Key);
            if (bound == RangeBoundKind.None)
            {
                continue;
            }

            string? canonical = BuildRangePairCanonicalKey(kvp.Key, bound);
            if (string.IsNullOrWhiteSpace(canonical))
            {
                continue;
            }

            if (bound == RangeBoundKind.Start)
            {
                startKeysByCanonical.TryAdd(canonical, kvp.Key);
            }
            else if (bound == RangeBoundKind.End)
            {
                endKeys.Add((kvp.Key, canonical));
            }
        }

        foreach ((string endKey, string canonical) in endKeys)
        {
            if (!startKeysByCanonical.TryGetValue(canonical, out string? startKey))
            {
                continue;
            }

            JsonNode? startNode = obj[startKey];
            JsonNode? endNode = obj[endKey];
            if (startNode is not JsonValue startVal || endNode is not JsonValue endVal)
            {
                continue;
            }

            if (TryReadDecimal(startVal, out decimal startNum) && TryReadDecimal(endVal, out decimal endNum))
            {
                Type? endClrType = propTypesByJsonName is not null && propTypesByJsonName.TryGetValue(endKey, out Type? t)
                    ? t
                    : null;
                bool isByte = endClrType == typeof(byte);
                decimal step = isByte ? 10m : 1000m;
                decimal desiredEnd = startNum + step;

                constraintsByJsonName.TryGetValue(endKey, out MFieldConstraintDescriptor? endConstraint);
                if (endConstraint?.LessThan is decimal lt && desiredEnd >= lt)
                {
                    desiredEnd = lt - 1m;
                }

                if (endConstraint?.LessThanOrEqual is decimal lte && desiredEnd > lte)
                {
                    desiredEnd = lte;
                }

                if (endClrType is not null)
                {
                    desiredEnd = ClampToClrNumericRange(desiredEnd, endClrType);
                }

                if (desiredEnd > startNum && (endNum <= startNum || endNum != desiredEnd))
                {
                    bool isIntegral = endClrType == typeof(int) || endClrType == typeof(long) ||
                        endClrType == typeof(short) || endClrType == typeof(byte);
                    obj[endKey] = isIntegral
                        ? JsonValue.Create((long)desiredEnd)
                        : JsonValue.Create(desiredEnd);
                }

                continue;
            }

            if (startVal.TryGetValue(out string? startText) &&
                endVal.TryGetValue(out string? endText) &&
                DateTimeOffset.TryParse(startText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset startDate) &&
                DateTimeOffset.TryParse(endText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset endDate) &&
                endDate <= startDate)
            {
                bool isDateOnly = (propTypesByJsonName is not null &&
                    propTypesByJsonName.TryGetValue(endKey, out Type? dateType) &&
                    dateType == typeof(DateOnly)) ||
                    (endText.Length == 10 && endText[4] == '-' && endText[7] == '-');

                DateTimeOffset nextDay = startDate.AddDays(1);
                obj[endKey] = isDateOnly
                    ? DateOnly.FromDateTime(nextDay.UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : nextDay.ToString("O", CultureInfo.InvariantCulture);
            }
        }
    }

    private static bool TryReadDecimal(JsonValue node, out decimal value)
    {
        if (node.TryGetValue(out decimal dec))
        {
            value = dec;
            return true;
        }

        if (node.TryGetValue(out long lng))
        {
            value = lng;
            return true;
        }

        if (node.TryGetValue(out int i))
        {
            value = i;
            return true;
        }

        if (node.TryGetValue(out double dbl) && !double.IsNaN(dbl) && !double.IsInfinity(dbl))
        {
            value = (decimal)dbl;
            return true;
        }

        value = 0m;
        return false;
    }

    internal static bool IsRangeStartFieldName(string fieldName) =>
        ClassifyRangeBound(fieldName) == RangeBoundKind.Start;

    internal static bool IsRangeEndFieldName(string fieldName) =>
        ClassifyRangeBound(fieldName) == RangeBoundKind.End;

    private static RangeBoundKind ClassifyRangeBound(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return RangeBoundKind.None;
        }

        List<string> tokens = SplitIdentifierTokens(fieldName);
        foreach (string token in tokens)
        {
            if (RangeEndTokens.Contains(token))
            {
                return RangeBoundKind.End;
            }

            if (RangeStartTokens.Contains(token))
            {
                return RangeBoundKind.Start;
            }
        }

        return RangeBoundKind.None;
    }

    private static string? BuildRangePairCanonicalKey(string fieldName, RangeBoundKind bound)
    {
        List<string> tokens = SplitIdentifierTokens(fieldName);
        if (tokens.Count == 0)
        {
            return null;
        }

        HashSet<string> targetSet = bound == RangeBoundKind.Start ? RangeStartTokens : RangeEndTokens;
        bool replaced = false;
        StringBuilder sb = new();
        foreach (string token in tokens)
        {
            if (!replaced && targetSet.Contains(token))
            {
                sb.Append("<BOUND>");
                replaced = true;
            }
            else
            {
                sb.Append(token.ToLowerInvariant());
            }
        }

        return replaced ? sb.ToString() : null;
    }

    private static List<string> SplitIdentifierTokens(string name)
    {
        List<string> tokens = [];
        if (string.IsNullOrWhiteSpace(name))
        {
            return tokens;
        }

        int tokenStart = -1;
        for (int i = 0; i < name.Length; i++)
        {
            char ch = name[i];
            if (!char.IsLetterOrDigit(ch))
            {
                if (tokenStart >= 0)
                {
                    tokens.Add(name[tokenStart..i]);
                    tokenStart = -1;
                }

                continue;
            }

            if (tokenStart < 0)
            {
                tokenStart = i;
                continue;
            }

            char prev = name[i - 1];
            bool lowerToUpper = (char.IsLower(prev) || char.IsDigit(prev)) && char.IsUpper(ch);
            bool acronymEnd = char.IsUpper(prev) && char.IsUpper(ch) && i + 1 < name.Length && char.IsLower(name[i + 1]);
            if (lowerToUpper || acronymEnd)
            {
                tokens.Add(name[tokenStart..i]);
                tokenStart = i;
            }
        }

        if (tokenStart >= 0)
        {
            tokens.Add(name[tokenStart..]);
        }

        return tokens;
    }

    private static decimal ComputeValidDecimal(MFieldConstraintDescriptor? constraint, decimal defaultValue = 10m)
    {
        decimal value = defaultValue;
        if (constraint is null)
        {
            return value;
        }

        if (constraint.GreaterThan.HasValue && value <= constraint.GreaterThan.Value)
        {
            value = constraint.GreaterThan.Value + 1m;
        }

        if (constraint.GreaterThanOrEqual.HasValue && value < constraint.GreaterThanOrEqual.Value)
        {
            value = constraint.GreaterThanOrEqual.Value;
        }

        if (constraint.LessThan.HasValue && value >= constraint.LessThan.Value)
        {
            value = constraint.LessThan.Value - 1m;
        }

        if (constraint.LessThanOrEqual.HasValue && value > constraint.LessThanOrEqual.Value)
        {
            value = constraint.LessThanOrEqual.Value;
        }

        return value;
    }

    private static void SetPropertyCaseInsensitive(JsonObject obj, string propertyName, JsonNode? value)
    {
        string? existingKey = obj
            .Select(static kvp => kvp.Key)
            .FirstOrDefault(k => string.Equals(k, propertyName, StringComparison.OrdinalIgnoreCase));

        string keyToUse = existingKey ?? JsonNamingPolicy.CamelCase.ConvertName(propertyName);
        obj[keyToUse] = value;
    }

    private static string ResolveRouteSegmentValue(
        MApiSecurityEndpointNode endpoint,
        string paramName,
        string? constraint,
        EnterpriseSecurityAuditOptions options,
        string? targetEntityId,
        string? tenantRouteOverride,
        IReadOnlyDictionary<string, string>? parameterOverrides)
    {
        if (TryGetParameterOverrideCaseInsensitive(parameterOverrides, paramName, out string customVal))
        {
            return customVal;
        }

        if (string.Equals(paramName, "tenantId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(paramName, "tenant", StringComparison.OrdinalIgnoreCase))
        {
            return tenantRouteOverride ?? options.TenantAId;
        }

        if (!string.IsNullOrWhiteSpace(targetEntityId))
        {
            string ownerParam = endpoint.EndpointAuth.OwnerRouteParameterName ?? "id";
            if (string.Equals(paramName, ownerParam, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(paramName, "id", StringComparison.OrdinalIgnoreCase) ||
                paramName.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
            {
                return targetEntityId;
            }
        }

        MApiParameterDescriptor? descriptor = endpoint.Transport.Parameters
            .FirstOrDefault(p => string.Equals(p.Name, paramName, StringComparison.OrdinalIgnoreCase));

        return SynthesizeScalarString(paramName, constraint ?? descriptor?.TypeName);
    }

    private static bool TryGetParameterOverrideCaseInsensitive(
        IReadOnlyDictionary<string, string>? parameterOverrides,
        string paramName,
        out string value)
    {
        if (parameterOverrides is null || parameterOverrides.Count == 0)
        {
            value = string.Empty;
            return false;
        }

        if (parameterOverrides.TryGetValue(paramName, out string? direct))
        {
            value = direct;
            return true;
        }

        foreach (KeyValuePair<string, string> kvp in parameterOverrides)
        {
            if (string.Equals(kvp.Key, paramName, StringComparison.OrdinalIgnoreCase))
            {
                value = kvp.Value;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static string SynthesizeScalarString(string paramName, string? typeOrConstraint)
    {
        if (string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(paramName, "apiVersion", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(typeOrConstraint) &&
             typeOrConstraint.Contains("apiVersion", StringComparison.OrdinalIgnoreCase)))
        {
            return "1";
        }

        if (!string.IsNullOrWhiteSpace(typeOrConstraint))
        {
            if (typeOrConstraint.Contains("guid", StringComparison.OrdinalIgnoreCase))
            {
                return "44444444-4444-4444-4444-444444444444";
            }

            if (typeOrConstraint.Contains("int", StringComparison.OrdinalIgnoreCase) ||
                typeOrConstraint.Contains("long", StringComparison.OrdinalIgnoreCase))
            {
                return "1";
            }
        }

        if (paramName.Contains("page", StringComparison.OrdinalIgnoreCase))
        {
            return "1";
        }

        return "seed-1";
    }

    private static IEnumerable<string> ExtractRouteTokens(string routeTemplate)
    {
        int idx = 0;
        while (idx < routeTemplate.Length)
        {
            int open = routeTemplate.IndexOf('{', idx);
            if (open < 0)
            {
                yield break;
            }

            int close = routeTemplate.IndexOf('}', open + 1);
            if (close < 0)
            {
                yield break;
            }

            yield return routeTemplate[(open + 1)..close];
            idx = close + 1;
        }
    }

    private static bool RouteContainsParameter(string routeTemplate, string paramName)
    {
        foreach (string token in ExtractRouteTokens(routeTemplate))
        {
            if (string.Equals(ExtractTokenName(token), paramName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasNonStringRouteConstraint(string routeTemplate, string paramName)
    {
        foreach (string token in ExtractRouteTokens(routeTemplate))
        {
            if (string.Equals(ExtractTokenName(token), paramName, StringComparison.OrdinalIgnoreCase))
            {
                string? constraint = ExtractTokenConstraint(token);
                if (!string.IsNullOrWhiteSpace(constraint) &&
                    !string.Equals(constraint, "alpha", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string ExtractTokenName(string rawToken)
    {
        string trimmed = rawToken.TrimStart('*');
        int colon = trimmed.IndexOf(':');
        if (colon >= 0)
        {
            trimmed = trimmed[..colon];
        }

        int eq = trimmed.IndexOf('=');
        if (eq >= 0)
        {
            trimmed = trimmed[..eq];
        }

        return trimmed.TrimEnd('?');
    }

    private static string? ExtractTokenConstraint(string rawToken)
    {
        int colon = rawToken.IndexOf(':');
        if (colon < 0 || colon + 1 >= rawToken.Length)
        {
            return null;
        }

        string remainder = rawToken[(colon + 1)..];
        int eq = remainder.IndexOf('=');
        if (eq >= 0)
        {
            remainder = remainder[..eq];
        }

        return remainder.TrimEnd('?');
    }
}
