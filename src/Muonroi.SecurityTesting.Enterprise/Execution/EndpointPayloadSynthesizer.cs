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
        "correlationGuid",
        "traceId",
        "traceGuid",
        "requestId",
        "requestGuid",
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
        "userIdentifier",
        "accountId",
        "memberId",
        "targetUserId",
        "entityId"
    };

    private static readonly HashSet<string> ExcludedEntityIdCollectionPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "tenantIds",
        "siteIds",
        "correlationIds",
        "traceIds",
        "requestIds"
    };

    private static readonly string[] RouteActionVerbPrefixes =
    [
        "create-or-update-",
        "add-or-update-",
        "insert-or-update-",
        "bulk-delete-",
        "batch-delete-",
        "create-",
        "update-",
        "delete-",
        "remove-",
        "get-",
        "list-",
        "set-",
        "add-",
        "assign-",
        "edit-",
        "save-",
        "fetch-",
        "find-",
        "search-",
        "lock-",
        "unlock-",
        "renew-",
        "reset-",
        "change-",
        "toggle-",
        "approve-",
        "reject-",
        "cancel-",
        "publish-",
        "unpublish-",
        "activate-",
        "deactivate-",
        "send-",
        "notify-",
        "dispatch-",
        "trigger-",
        "setup-",
        "configure-"
    ];

    private static readonly HashSet<string> RouteStandaloneActionSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "create",
        "update",
        "delete",
        "remove",
        "get",
        "list",
        "search",
        "query",
        "filter",
        "export",
        "import",
        "save",
        "edit",
        "add",
        "set",
        "assign",
        "lock",
        "unlock",
        "renew",
        "reset",
        "change",
        "toggle",
        "approve",
        "reject",
        "cancel",
        "submit",
        "publish",
        "unpublish",
        "activate",
        "deactivate",
        "archive",
        "restore",
        "confirm",
        "complete",
        "close",
        "reopen",
        "pending",
        "status",
        "summary",
        "validate",
        "preview",
        "clone",
        "copy",
        "sync",
        "retry",
        "resend",
        "verify",
        "revoke",
        "enable",
        "disable",
        "setup",
        "send",
        "notify",
        "dispatch",
        "trigger",
        "configure",
        "create-or-update",
        "add-or-update",
        "bulk-delete",
        "batch-delete"
    };

    private static readonly HashSet<string> NonGuidScalarParamNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "taxNo",
        "taxCode",
        "code",
        "name",
        "title",
        "slug",
        "keyword",
        "search",
        "query",
        "sort",
        "orderBy",
        "filter",
        "status",
        "type",
        "lang",
        "locale",
        "version",
        "apiVersion",
        "tenantId",
        "tenant",
        "siteId"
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

    public const string SpoofedOverpostRole = "MuonroiOverpostAdmin";

    private static readonly string[] UrlFieldHints =
    [
        "url",
        "uri",
        "webhook",
        "callback",
        "endpoint",
        "target",
        "redirect",
        "destination",
        "proxy",
        "remotehost",
        "targethost",
        "baseaddress",
        "fetch"
    ];

    public static bool IsPublicEndpoint(MApiSecurityEndpointNode endpoint) =>
        endpoint.EndpointAuth.HasAllowAnonymous
        || endpoint.EndpointAuth.HasPublicEndpointAttribute
        || Muonroi.SecurityTesting.StaticAudit.PublicEndpointRouteClassifier.IsPublicByDesignForMissingAuth(endpoint);

    public static bool HasRoleOrPermissionRequirements(MApiSecurityEndpointNode endpoint) =>
        endpoint.EndpointAuth.Roles.Count > 0 ||
        endpoint.EndpointAuth.Permissions.Count > 0 ||
        endpoint.EndpointAuth.Policies.Count > 0 ||
        (endpoint.Mediator is not null && (endpoint.Mediator.Roles.Count > 0 || endpoint.Mediator.Permissions.Count > 0));

    public static bool HasExplicitRoleOrPermissionRequirements(MApiSecurityEndpointNode endpoint) =>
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
        IReadOnlyDictionary<string, string>? parameterOverrides = null,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds = null,
        IReadOnlySet<string>? protectedPersonaIds = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds = null,
        string? effectiveTenantAId = null)
    {
        string template = string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate)
            ? "/"
            : endpoint.Transport.RouteTemplate;

        if (!template.StartsWith('/'))
        {
            template = "/" + template;
        }

        int totalNonInfraRouteParams = CountNonInfrastructureRouteParams(template);
        int seenNonInfraRouteParams = 0;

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
            bool isInfraParam = IsInfrastructureRouteParam(paramName, constraint);
            if (!isInfraParam)
            {
                seenNonInfraRouteParams++;
            }

            bool isTerminalEntityParam = !isInfraParam && seenNonInfraRouteParams == totalNonInfraRouteParams;
            string routePrefixUpToParam = template[..(closeBrace + 1)];

            string replacement = ResolveRouteSegmentValue(
                endpoint,
                paramName,
                constraint,
                options,
                targetEntityId,
                tenantRouteOverride,
                parameterOverrides,
                disposableTargetEntityIds,
                protectedPersonaIds,
                harvestedFieldValues,
                discoveredResourceIds,
                isTerminalEntityParam,
                totalNonInfraRouteParams,
                routePrefixUpToParam);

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
        DateTimeOffset baseUtc = DateTimeOffset.UtcNow;

        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            if (!string.Equals(param.Source, "Query", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Skip complex [FromQuery] wrapper DTO parameters (their scalar properties are expanded individually).
            if (IsComplexQueryWrapperType(param.TypeName))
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
                string defaultVal = ResolveQueryParameterValue(
                    param.Name,
                    param.TypeName,
                    endpoint.Transport.RouteTemplate,
                    options,
                    disposableTargetEntityIds,
                    protectedPersonaIds,
                    harvestedFieldValues,
                    discoveredResourceIds,
                    baseUtc,
                    effectiveTenantAId);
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

    public static bool IsFormEndpoint(MApiSecurityEndpointNode endpoint) =>
        endpoint.Transport.Parameters.Any(static p => string.Equals(p.Source, "Form", StringComparison.OrdinalIgnoreCase));

    public static MultipartFormDataContent BuildMultipartFormContent(
        MApiSecurityEndpointNode endpoint,
        JsonObject? payload)
    {
        MultipartFormDataContent form = new();
        HashSet<string> addedFields = new(StringComparer.OrdinalIgnoreCase);

        if (payload is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in payload)
            {
                if (kvp.Value is null)
                {
                    continue;
                }

                if (kvp.Value is JsonArray arr)
                {
                    foreach (JsonNode? elem in arr)
                    {
                        if (elem is JsonValue elemVal)
                        {
                            string text = FormatJsonValueForForm(elemVal);
                            form.Add(new StringContent(text, Encoding.UTF8), kvp.Key);
                            addedFields.Add(kvp.Key);
                        }
                    }

                    continue;
                }

                if (kvp.Value is JsonValue scalarVal)
                {
                    string text = FormatJsonValueForForm(scalarVal);
                    form.Add(new StringContent(text, Encoding.UTF8), kvp.Key);
                    addedFields.Add(kvp.Key);
                }
            }
        }

        Type? bodyType = ResolveClrType(endpoint.Transport.RequestBodyTypeName);
        if (bodyType is not null)
        {
            foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!IsFormFilePropertyType(prop.PropertyType))
                {
                    continue;
                }

                string fieldName = JsonNamingPolicy.CamelCase.ConvertName(prop.Name);
                if (addedFields.Contains(fieldName) || addedFields.Contains(prop.Name))
                {
                    continue;
                }

                bool looksLikeImage = prop.Name.Contains("image", StringComparison.OrdinalIgnoreCase)
                    || prop.Name.Contains("thumb", StringComparison.OrdinalIgnoreCase)
                    || prop.Name.Contains("avatar", StringComparison.OrdinalIgnoreCase)
                    || prop.Name.Contains("photo", StringComparison.OrdinalIgnoreCase)
                    || prop.Name.Contains("logo", StringComparison.OrdinalIgnoreCase)
                    || prop.Name.Contains("banner", StringComparison.OrdinalIgnoreCase)
                    || prop.Name.Contains("icon", StringComparison.OrdinalIgnoreCase);

                byte[] bytes = looksLikeImage
                    ? MinimalValidPngBytes
                    : Encoding.UTF8.GetBytes("muonroi-security-probe-file");
                string fileName = looksLikeImage ? "probe.png" : "probe.txt";
                string contentType = looksLikeImage ? "image/png" : "text/plain";

                ByteArrayContent fileContent = new(bytes);
                fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
                form.Add(fileContent, fieldName, fileName);
                addedFields.Add(fieldName);
            }
        }

        return form;
    }

    private static readonly byte[] MinimalValidPngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82
    ];

    private static bool IsFormFilePropertyType(Type propType)
    {
        Type unwrapped = Nullable.GetUnderlyingType(propType) ?? propType;
        string? fullName = unwrapped.FullName;
        if (string.Equals(fullName, "Microsoft.AspNetCore.Http.IFormFile", StringComparison.Ordinal) ||
            string.Equals(fullName, "Microsoft.AspNetCore.Http.IFormFileCollection", StringComparison.Ordinal))
        {
            return true;
        }

        if (unwrapped.GetInterfaces().Any(static i =>
                string.Equals(i.FullName, "Microsoft.AspNetCore.Http.IFormFile", StringComparison.Ordinal) ||
                string.Equals(i.FullName, "Microsoft.AspNetCore.Http.IFormFileCollection", StringComparison.Ordinal)))
        {
            return true;
        }

        Type? elemType = ResolveEnumerableElementType(unwrapped);
        return elemType is not null && IsFormFilePropertyType(elemType);
    }

    private static string FormatJsonValueForForm(JsonValue val)
    {
        if (val.TryGetValue(out string? s))
        {
            return s;
        }

        if (val.TryGetValue(out bool b))
        {
            return b ? "true" : "false";
        }

        return val.ToJsonString().Trim('"');
    }

    internal static bool IsComplexQueryWrapperType(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return false;
        }

        Type? clrType = ResolveClrType(typeName);
        if (clrType is null)
        {
            return false;
        }

        Type unwrapped = Nullable.GetUnderlyingType(clrType) ?? clrType;
        if (unwrapped.IsPrimitive ||
            unwrapped.IsEnum ||
            unwrapped == typeof(string) ||
            unwrapped == typeof(decimal) ||
            unwrapped == typeof(Guid) ||
            unwrapped == typeof(DateTime) ||
            unwrapped == typeof(DateTimeOffset) ||
            unwrapped == typeof(DateOnly) ||
            unwrapped == typeof(TimeOnly) ||
            unwrapped == typeof(TimeSpan) ||
            unwrapped == typeof(Uri))
        {
            return false;
        }

        if (typeof(System.Collections.IEnumerable).IsAssignableFrom(unwrapped))
        {
            return false;
        }

        return unwrapped.IsClass;
    }

    internal static string ResolveQueryParameterValue(
        string paramName,
        string? typeName,
        string? routeTemplate,
        EnterpriseSecurityAuditOptions options,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds,
        DateTimeOffset baseUtc,
        string? effectiveTenantAId = null)
    {
        if (string.Equals(paramName, "tenantId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(paramName, "tenant", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(effectiveTenantAId) ? effectiveTenantAId : options.TenantAId;
        }

        if (paramName.Contains("pageSize", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(paramName, "limit", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(paramName, "take", StringComparison.OrdinalIgnoreCase))
        {
            return "20";
        }

        if (paramName.Contains("page", StringComparison.OrdinalIgnoreCase))
        {
            return "1";
        }

        if (TryResolveTypedResourceId(
                paramName,
                routeTemplate,
                options,
                disposableTargetEntityIds,
                protectedPersonaIds,
                out string seededQueryId,
                discoveredResourceIds))
        {
            return seededQueryId;
        }

        if (TryResolveHarvestedFieldValue(
                paramName,
                routeTemplate,
                harvestedFieldValues,
                protectedPersonaIds,
                out string harvestedVal))
        {
            return harvestedVal;
        }

        if (!string.IsNullOrWhiteSpace(typeName))
        {
            if (typeName.Contains("DateTime", StringComparison.OrdinalIgnoreCase))
            {
                DateTimeOffset value = ClassifyRangeBound(paramName) == RangeBoundKind.End
                    ? baseUtc.AddDays(7)
                    : baseUtc.AddDays(-7);
                return value.ToString("O", CultureInfo.InvariantCulture);
            }

            if (typeName.Contains("DateOnly", StringComparison.OrdinalIgnoreCase))
            {
                DateTimeOffset value = ClassifyRangeBound(paramName) == RangeBoundKind.End
                    ? baseUtc.AddDays(7)
                    : baseUtc.AddDays(-7);
                return DateOnly.FromDateTime(value.UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }

            if ((typeName.Contains("Int64", StringComparison.OrdinalIgnoreCase) ||
                 typeName.Contains("long", StringComparison.OrdinalIgnoreCase)) &&
                ClassifyRangeBound(paramName) != RangeBoundKind.None)
            {
                bool looksLikeEpochMs = paramName.EndsWith("Ms", StringComparison.OrdinalIgnoreCase)
                    || paramName.Contains("Epoch", StringComparison.OrdinalIgnoreCase)
                    || paramName.Contains("Timestamp", StringComparison.OrdinalIgnoreCase);
                if (looksLikeEpochMs)
                {
                    DateTimeOffset boundTime = ClassifyRangeBound(paramName) == RangeBoundKind.End
                        ? baseUtc.AddDays(365)
                        : baseUtc.AddDays(-365);
                    return boundTime.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
                }

                return ClassifyRangeBound(paramName) == RangeBoundKind.End ? "2000" : "1000";
            }
        }

        return SynthesizeScalarString(paramName, typeName);
    }

    public static bool MethodSupportsBody(string httpMethod) =>
        string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Synthesizes the effective JSON request body node for <paramref name="endpoint"/>, supporting
    /// top-level JSON objects, top-level JSON arrays (e.g. <c>[FromBody] IList&lt;int&gt; ids</c>),
    /// and top-level JSON primitives (e.g. <c>[FromBody] string value</c>, <c>[FromBody] int id</c>).
    /// </summary>
    public static JsonNode? BuildJsonPayloadNode(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        SensitiveLeakLogSpy leakSpy,
        IReadOnlyDictionary<string, JsonNode?>? propertyOverrides = null,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds = null,
        IReadOnlySet<string>? protectedPersonaIds = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds = null,
        ILogger? logger = null,
        string? effectiveTenantAId = null)
    {
        if (!MethodSupportsBody(endpoint.Transport.HttpMethod))
        {
            return null;
        }

        MApiParameterDescriptor? bodyParam = endpoint.Transport.Parameters
            .FirstOrDefault(static p => string.Equals(p.Source, "Body", StringComparison.OrdinalIgnoreCase));
        Type? bodyType = ResolveClrType(endpoint.Transport.RequestBodyTypeName)
            ?? ResolveClrType(bodyParam?.TypeName);

        if (bodyType is not null && propertyOverrides is not { Count: > 0 })
        {
            string bodyParamName = !string.IsNullOrWhiteSpace(bodyParam?.Name)
                ? bodyParam.Name
                : "ids";

            // B-1 (1): Top-level collection request body (e.g. IList<int> ids, List<int> deviceIds, Guid[] ids, List<Dto> items).
            if (typeof(System.Collections.IEnumerable).IsAssignableFrom(bodyType)
                && bodyType != typeof(string)
                && bodyType != typeof(byte[])
                && !IsDictionaryType(bodyType))
            {
                MFieldConstraintDescriptor requiredCollectionConstraint = new()
                {
                    FieldPath = bodyParamName,
                    TypeName = bodyType.FullName ?? bodyType.Name,
                    IsNotNull = true,
                    IsNotEmpty = true
                };
                HashSet<string> sensitiveNames = CollectSensitivePropertyNames(endpoint, bodyType);
                JsonArray arrayNode = SynthesizeCollectionNode(
                    bodyParamName,
                    bodyType,
                    requiredCollectionConstraint,
                    endpoint,
                    options,
                    leakSpy,
                    sensitiveNames,
                    depth: 0,
                    disposableTargetEntityIds,
                    protectedPersonaIds,
                    harvestedFieldValues,
                    discoveredResourceIds,
                    logger,
                    effectiveTenantAId);

                // If integer/long/Guid collection still only used fallback 1L or is empty, try any harvested scalar ID.
                if (arrayNode.Count == 0)
                {
                    Type? elemType = ResolveEnumerableElementType(bodyType);
                    Type? unwrappedElem = elemType is not null ? (Nullable.GetUnderlyingType(elemType) ?? elemType) : null;
                    if (unwrappedElem == typeof(int) || unwrappedElem == typeof(long))
                    {
                        arrayNode.Add(JsonValue.Create(ResolveFallbackPositiveIntegerId(disposableTargetEntityIds, discoveredResourceIds, harvestedFieldValues)));
                    }
                    else if (unwrappedElem == typeof(Guid))
                    {
                        arrayNode.Add(JsonValue.Create(DefaultDisposableEntityGuid));
                    }
                    else if (unwrappedElem == typeof(string))
                    {
                        arrayNode.Add(JsonValue.Create(SynthesizeStringValue(
                            SingularizeResourceWord(bodyParamName),
                            constraint: null,
                            disposableTargetEntityIds,
                            protectedPersonaIds,
                            endpoint.Transport.RouteTemplate,
                            options,
                            harvestedFieldValues,
                            discoveredResourceIds,
                            endpoint.Transport.HttpMethod,
                            depth: 0)));
                    }
                }

                return arrayNode;
            }

            // B-1 (2): Top-level primitive/scalar request body (e.g. [FromBody] string, int, long, Guid, bool, decimal, Enum).
            Type unwrappedBody = Nullable.GetUnderlyingType(bodyType) ?? bodyType;
            if (IsTopLevelScalarBodyType(unwrappedBody))
            {
                MFieldConstraintDescriptor? scalarConstraint = endpoint.ValidationAndStorage.FieldConstraints
                    .FirstOrDefault(c => string.Equals(c.FieldPath, bodyParamName, StringComparison.OrdinalIgnoreCase));
                return SynthesizeTopLevelScalarBodyValue(
                    bodyParamName,
                    unwrappedBody,
                    scalarConstraint,
                    endpoint,
                    options,
                    disposableTargetEntityIds,
                    protectedPersonaIds,
                    harvestedFieldValues,
                    discoveredResourceIds);
            }
        }

        return BuildJsonPayload(
            endpoint,
            options,
            leakSpy,
            propertyOverrides,
            disposableTargetEntityIds,
            protectedPersonaIds,
            harvestedFieldValues,
            discoveredResourceIds,
            logger,
            effectiveTenantAId);
    }

    private static bool IsTopLevelScalarBodyType(Type unwrappedType) =>
        unwrappedType == typeof(string)
        || unwrappedType == typeof(Guid)
        || unwrappedType == typeof(bool)
        || unwrappedType == typeof(decimal)
        || unwrappedType == typeof(DateTime)
        || unwrappedType == typeof(DateTimeOffset)
        || unwrappedType == typeof(DateOnly)
        || unwrappedType == typeof(TimeOnly)
        || unwrappedType == typeof(Uri)
        || unwrappedType.IsPrimitive
        || unwrappedType.IsEnum;

    private static JsonNode SynthesizeTopLevelScalarBodyValue(
        string paramName,
        Type unwrappedType,
        MFieldConstraintDescriptor? constraint,
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds)
    {
        if (unwrappedType == typeof(string) || unwrappedType == typeof(Uri))
        {
            return JsonValue.Create(SynthesizeStringValue(
                paramName,
                constraint,
                disposableTargetEntityIds,
                protectedPersonaIds,
                endpoint.Transport.RouteTemplate,
                options,
                harvestedFieldValues,
                discoveredResourceIds,
                endpoint.Transport.HttpMethod,
                depth: 0));
        }

        if (unwrappedType == typeof(bool))
        {
            return JsonValue.Create(true);
        }

        if (unwrappedType == typeof(Guid))
        {
            if (TryResolveTypedResourceId(
                    paramName,
                    endpoint.Transport.RouteTemplate,
                    options,
                    disposableTargetEntityIds,
                    protectedPersonaIds,
                    out string typedGuid,
                    discoveredResourceIds)
                && Guid.TryParse(typedGuid, out Guid parsedGuid)
                && parsedGuid != Guid.Empty)
            {
                return JsonValue.Create(parsedGuid.ToString());
            }

            return JsonValue.Create(DefaultDisposableEntityGuid);
        }

        if (unwrappedType == typeof(DateTime) || unwrappedType == typeof(DateTimeOffset))
        {
            return JsonValue.Create(DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        }

        if (unwrappedType == typeof(DateOnly))
        {
            return JsonValue.Create(DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        if (unwrappedType == typeof(TimeOnly))
        {
            return JsonValue.Create("09:00:00");
        }

        if (unwrappedType.IsEnum)
        {
            Array values = Enum.GetValues(unwrappedType);
            if (values.Length > 0)
            {
                object? chosen = values.Length > 1 ? values.GetValue(1) : values.GetValue(0);
                if (chosen is not null)
                {
                    return JsonValue.Create(Convert.ToInt32(chosen, CultureInfo.InvariantCulture));
                }
            }

            return JsonValue.Create(0);
        }

        if (unwrappedType == typeof(int) || unwrappedType == typeof(long) || unwrappedType == typeof(short) || unwrappedType == typeof(byte))
        {
            if (TryResolveTypedResourceId(
                    paramName,
                    endpoint.Transport.RouteTemplate,
                    options,
                    disposableTargetEntityIds,
                    protectedPersonaIds,
                    out string typedId,
                    discoveredResourceIds)
                && long.TryParse(typedId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedNum)
                && parsedNum > 0)
            {
                return JsonValue.Create(parsedNum);
            }

            return JsonValue.Create(ResolveFallbackPositiveIntegerId(disposableTargetEntityIds, discoveredResourceIds, harvestedFieldValues));
        }

        return JsonValue.Create(1);
    }

    private static long ResolveFallbackPositiveIntegerId(
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues)
    {
        if (disposableTargetEntityIds is not null)
        {
            foreach (string val in disposableTargetEntityIds.Values)
            {
                if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) && n > 0)
                {
                    return n;
                }
            }
        }

        if (discoveredResourceIds is not null)
        {
            foreach (IReadOnlyList<string> list in discoveredResourceIds.Values)
            {
                foreach (string val in list)
                {
                    if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) && n > 0)
                    {
                        return n;
                    }
                }
            }
        }

        if (harvestedFieldValues is not null)
        {
            foreach ((string key, IReadOnlyList<string> list) in harvestedFieldValues)
            {
                if (!key.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(key, "id", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (string val in list)
                {
                    if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) && n > 0)
                    {
                        return n;
                    }
                }
            }
        }

        return 1L;
    }

    internal static JsonObject BuildJsonObjectForSubtype(
        Type subtype,
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        SensitiveLeakLogSpy leakSpy,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds = null,
        IReadOnlySet<string>? protectedPersonaIds = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds = null,
        ILogger? logger = null,
        string? effectiveTenantAId = null)
    {
        HashSet<string> sensitiveNames = CollectSensitivePropertyNames(endpoint, subtype);
        return BuildJsonObjectForType(
            subtype,
            endpoint,
            options,
            leakSpy,
            sensitiveNames,
            depth: 1,
            disposableTargetEntityIds,
            protectedPersonaIds,
            harvestedFieldValues,
            discoveredResourceIds,
            logger,
            effectiveTenantAId);
    }

    public static JsonObject? BuildJsonPayload(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        SensitiveLeakLogSpy leakSpy,
        IReadOnlyDictionary<string, JsonNode?>? propertyOverrides = null,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds = null,
        IReadOnlySet<string>? protectedPersonaIds = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds = null,
        ILogger? logger = null,
        string? effectiveTenantAId = null)
    {
        if (!MethodSupportsBody(endpoint.Transport.HttpMethod))
        {
            return null;
        }

        Type? bodyType = ResolveClrType(endpoint.Transport.RequestBodyTypeName);
        if (bodyType is null &&
            endpoint.ValidationAndStorage.FieldConstraints.Count == 0 &&
            propertyOverrides is null &&
            !endpoint.Transport.Parameters.Any(static p =>
                string.Equals(p.Source, "Body", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Source, "Form", StringComparison.OrdinalIgnoreCase)))
        {
            return new JsonObject();
        }

        HashSet<string> sensitiveNames = CollectSensitivePropertyNames(endpoint, bodyType);
        JsonObject root = bodyType is not null
            ? BuildJsonObjectForType(
                bodyType,
                endpoint,
                options,
                leakSpy,
                sensitiveNames,
                depth: 0,
                disposableTargetEntityIds,
                protectedPersonaIds,
                harvestedFieldValues,
                discoveredResourceIds,
                logger,
                effectiveTenantAId)
            : BuildJsonObjectFromMetadata(
                endpoint,
                options,
                leakSpy,
                sensitiveNames,
                disposableTargetEntityIds,
                protectedPersonaIds,
                harvestedFieldValues,
                discoveredResourceIds,
                effectiveTenantAId);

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

    public static bool LooksLikeUrlField(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return false;
        }

        if (UrlFieldHints.Any(hint => fieldName.Contains(hint, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return fieldName.EndsWith("_api", StringComparison.OrdinalIgnoreCase)
            || (fieldName.EndsWith("Api", StringComparison.OrdinalIgnoreCase)
                && fieldName.Length > 3
                && !fieldName.Equals("openapi", StringComparison.OrdinalIgnoreCase));
    }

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
        => Muonroi.SecurityTesting.Runtime.ResponseEnvelopeInspector.TryHarvestEntityId(response, responseBody);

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

    public static IReadOnlyList<DbContext> ResolveScopedDbContexts(
        IServiceProvider scopedServices,
        Action<string>? onUnavailableDbContext = null)
    {
        List<DbContext> contexts = [];
        HashSet<DbContext> unique = new(ReferenceEqualityComparer.Instance);
        HashSet<Type> attemptedTypes = [];

        using IDisposable httpScope = Muonroi.SecurityTesting.Simulation.SecurityEntityOwnershipResolver
            .EnsureDefaultHttpContextIfMissing(scopedServices);

        void TryResolveType(Type dbType)
        {
            if (!attemptedTypes.Add(dbType))
            {
                return;
            }

            try
            {
                if (scopedServices.GetService(dbType) is not DbContext ctx)
                {
                    return;
                }

                if (!unique.Add(ctx))
                {
                    return;
                }

                // Probe EF model and relational connection eagerly inside per-context isolation so a per-request
                // DbContext without a configured provider outside a request never aborts downstream callers.
                _ = ctx.Model.GetEntityTypes();
                if (ctx.Database.IsRelational())
                {
                    _ = ctx.Database.GetDbConnection();
                }

                contexts.Add(ctx);
            }
            catch (Exception ex)
            {
                onUnavailableDbContext?.Invoke($"DbContextUnavailable: {dbType.Name}: {ex.Message}");
            }
        }

        RegisteredDbContextRegistry? registry = scopedServices.GetService<RegisteredDbContextRegistry>();
        if (registry is not null)
        {
            foreach (Type dbType in registry.DbContextTypes)
            {
                TryResolveType(dbType);
            }
        }

        TryResolveType(typeof(DbContext));
        Type? mDbContextType = ResolveClrType("Muonroi.Data.EntityFrameworkCore.Entity.MDbContext");
        if (mDbContextType is not null)
        {
            TryResolveType(mDbContextType);
        }

        foreach (Type candidateDbType in DiscoverLoadedDbContextTypes())
        {
            TryResolveType(candidateDbType);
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
                if (IsStructuredErrorEnvelopeObject(root, depth: 0))
                {
                    return true;
                }

                foreach (string wrapperKey in new[] { "data", "result", "value", "item", "items", "payload" })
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

    internal static bool IsStructuredErrorEnvelopeObject(JsonElement element, int depth = 0)
        => Muonroi.SecurityTesting.Runtime.ResponseEnvelopeInspector.IsStructuredErrorEnvelopeObject(element, depth);

    internal static bool IsWrapperEnvelopeObject(JsonElement element)
        => Muonroi.SecurityTesting.Runtime.ResponseEnvelopeInspector.IsWrapperEnvelopeObject(element);

    internal static string? ExtractIdFromJsonElement(JsonElement element)
        => Muonroi.SecurityTesting.Runtime.ResponseEnvelopeInspector.ExtractIdFromJsonElement(element);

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

        bool classSensitive = HasTraceSensitiveAttribute(type);
        foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (classSensitive || HasTraceSensitiveAttribute(prop))
            {
                target.Add(prop.Name);
            }
        }
    }

    private static bool HasTraceSensitiveAttribute(MemberInfo member)
    {
        foreach (object attr in member.GetCustomAttributes(inherit: true))
        {
            string attrName = attr.GetType().Name;
            if (string.Equals(attrName, "MTraceSensitiveAttribute", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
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
        IReadOnlySet<string>? protectedPersonaIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds = null,
        ILogger? logger = null,
        string? effectiveTenantAId = null)
    {
        JsonObject obj = new();
        if (depth > 2)
        {
            return obj;
        }

        object? defaultInstance = TryCreateDefaultDtoInstance(type, logger);
        DateTimeOffset baseUtc = DateTimeOffset.UtcNow;
        Dictionary<string, MFieldConstraintDescriptor> constraintsByJsonName = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Type> propTypesByJsonName = new(StringComparer.OrdinalIgnoreCase);

        foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            if (prop.GetCustomAttribute<System.Text.Json.Serialization.JsonIgnoreAttribute>(inherit: true) is not null)
            {
                continue;
            }

            if (IsFormFilePropertyType(prop.PropertyType))
            {
                continue;
            }

            // Skip auto-generated audit/soft-delete columns during normal valid baseline seeding.
            if (string.Equals(prop.Name, "IsDeleted", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "DeletionTime", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "DeletedDateTs", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "DeletedUserId", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "DomainEvents", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Skip top-level Id/EntityId on POST so database identity / server generation runs cleanly.
            if (depth == 0 &&
                string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) &&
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

            object? dtoDefaultVal = TryReadDefaultPropertyValue(defaultInstance, prop, logger);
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
                protectedPersonaIds,
                harvestedFieldValues,
                discoveredResourceIds,
                dtoDefaultVal,
                logger,
                effectiveTenantAId);
            if (synthesized is not null)
            {
                obj[jsonName] = synthesized;
            }
        }

        ReconcileRangePairs(obj, constraintsByJsonName, propTypesByJsonName);
        return obj;
    }

    private static object? TryCreateDefaultDtoInstance(Type type, ILogger? logger)
    {
        if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters)
        {
            return null;
        }

        if (type.GetConstructor(BindingFlags.Public | BindingFlags.Instance, binder: null, Type.EmptyTypes, modifiers: null) is null)
        {
            return null;
        }

        try
        {
            return Activator.CreateInstance(type);
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[EndpointPayloadSynthesizer] Could not instantiate default DTO '{DtoType}': {Message}",
                type.Name,
                ex.Message);
            return null;
        }
    }

    private static object? TryReadDefaultPropertyValue(object? defaultInstance, PropertyInfo prop, ILogger? logger)
    {
        if (defaultInstance is null || !prop.CanRead)
        {
            return null;
        }

        try
        {
            return prop.GetValue(defaultInstance);
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[EndpointPayloadSynthesizer] Could not read default value of '{TypeName}.{PropName}': {Message}",
                defaultInstance.GetType().Name,
                prop.Name,
                ex.Message);
            return null;
        }
    }

    private static JsonObject BuildJsonObjectFromMetadata(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        SensitiveLeakLogSpy leakSpy,
        HashSet<string> sensitiveNames,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds = null,
        string? effectiveTenantAId = null)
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
                endpoint,
                options,
                baseUtc,
                disposableTargetEntityIds,
                protectedPersonaIds,
                harvestedFieldValues,
                discoveredResourceIds,
                effectiveTenantAId);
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
        IReadOnlySet<string>? protectedPersonaIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds = null,
        object? dtoDefaultVal = null,
        ILogger? logger = null,
        string? effectiveTenantAId = null)
    {
        Type propType = Nullable.GetUnderlyingType(rawType) ?? rawType;

        if (propType == typeof(string))
        {
            if (string.Equals(propName, "TenantId", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(propName, "TargetTenantId", StringComparison.OrdinalIgnoreCase))
            {
                return !string.IsNullOrWhiteSpace(effectiveTenantAId) ? effectiveTenantAId : options.TenantAId;
            }

            if (dtoDefaultVal is string nonEmptyDefault &&
                !string.IsNullOrWhiteSpace(nonEmptyDefault) &&
                !IsEntityIdStringPropertyName(propName) &&
                !LooksLikePasswordField(propName))
            {
                return nonEmptyDefault;
            }

            return SynthesizeStringValue(
                propName,
                constraint,
                disposableTargetEntityIds,
                protectedPersonaIds,
                endpoint.Transport.RouteTemplate,
                options,
                harvestedFieldValues,
                discoveredResourceIds,
                endpoint.Transport.HttpMethod,
                depth);
        }

        if (propType == typeof(bool))
        {
            return dtoDefaultVal is bool defaultBool ? defaultBool : false;
        }

        if (propType == typeof(int) || propType == typeof(long) || propType == typeof(short) || propType == typeof(byte))
        {
            decimal defaultValue = TryReadNonZeroNumericDefault(dtoDefaultVal, out decimal dtoNum)
                ? dtoNum
                : ResolveDefaultNumericValue(propName, isByte: propType == typeof(byte));
            decimal computed = ClampToClrNumericRange(ComputeValidDecimal(constraint, defaultValue), propType);
            return (long)computed;
        }

        if (propType == typeof(decimal) || propType == typeof(double) || propType == typeof(float))
        {
            decimal defaultValue = TryReadNonZeroNumericDefault(dtoDefaultVal, out decimal dtoNum)
                ? dtoNum
                : ResolveDefaultNumericValue(propName, isByte: false);
            decimal dec = ComputeValidDecimal(constraint, defaultValue);
            return dec;
        }

        if (propType == typeof(Guid))
        {
            if (string.Equals(propName, "CreatorUserId", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParse(options.UserAId, out Guid ownerGuid))
            {
                return ownerGuid.ToString();
            }

            if (IsEntityIdStringPropertyName(propName))
            {
                bool isForeignParentIdOnMutating =
                    (string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase)) &&
                    !IsEndpointPrimaryResourceIdProperty(propName, endpoint.Transport.RouteTemplate);

                if (TryResolveTypedResourceId(
                        propName,
                        endpoint.Transport.RouteTemplate,
                        options,
                        disposableTargetEntityIds,
                        protectedPersonaIds,
                        out string typedId,
                        discoveredResourceIds,
                        preferNonDisposableParent: isForeignParentIdOnMutating) &&
                    Guid.TryParse(typedId, out Guid typedGuid) &&
                    typedGuid != Guid.Empty)
                {
                    return typedGuid.ToString();
                }

                // On POST create/upsert, leave nullable primary entity-ID fields omitted (null) when no seeded ID
                // exists for that resource family rather than synthesizing an unrelated or nonexistent ID.
                if (Nullable.GetUnderlyingType(rawType) is not null &&
                    string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) &&
                    IsEndpointPrimaryResourceIdProperty(propName, endpoint.Transport.RouteTemplate))
                {
                    return null;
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
            if (dtoDefaultVal is not null && Enum.IsDefined(propType, dtoDefaultVal))
            {
                int defInt = Convert.ToInt32(dtoDefaultVal, CultureInfo.InvariantCulture);
                bool mustBeNonDefault = constraint?.IsNotEmpty == true || constraint?.GreaterThan is >= 0m;
                if (!mustBeNonDefault || defInt != 0)
                {
                    return defInt;
                }
            }

            if (values.Length > 0)
            {
                if (constraint?.IsNotEmpty == true || constraint?.GreaterThan is >= 0m)
                {
                    foreach (object? val in values)
                    {
                        int candidateInt = Convert.ToInt32(val, CultureInfo.InvariantCulture);
                        if (candidateInt != 0)
                        {
                            return candidateInt;
                        }
                    }
                }

                return Convert.ToInt32(values.GetValue(0), CultureInfo.InvariantCulture);
            }

            return 0;
        }

        if (IsDictionaryType(propType))
        {
            return new JsonObject();
        }

        if (typeof(System.Collections.IEnumerable).IsAssignableFrom(propType) && propType != typeof(string))
        {
            return SynthesizeCollectionNode(
                propName,
                propType,
                constraint,
                endpoint,
                options,
                leakSpy,
                sensitiveNames,
                depth,
                disposableTargetEntityIds,
                protectedPersonaIds,
                harvestedFieldValues,
                discoveredResourceIds,
                logger,
                effectiveTenantAId);
        }

        if (propType.IsClass && propType != typeof(object))
        {
            return BuildJsonObjectForType(
                propType,
                endpoint,
                options,
                leakSpy,
                sensitiveNames,
                depth + 1,
                disposableTargetEntityIds,
                protectedPersonaIds,
                harvestedFieldValues,
                discoveredResourceIds,
                logger,
                effectiveTenantAId);
        }

        return null;
    }

    private static bool TryReadNonZeroNumericDefault(object? rawDefault, out decimal result)
    {
        result = 0m;
        if (rawDefault is null)
        {
            return false;
        }

        switch (rawDefault)
        {
            case byte b when b > 0:
                result = b;
                return true;
            case short s when s > 0:
                result = s;
                return true;
            case int i when i > 0:
                result = i;
                return true;
            case long l when l > 0:
                result = l;
                return true;
            case decimal d when d > 0m:
                result = d;
                return true;
            case double dbl when dbl > 0d && !double.IsNaN(dbl) && !double.IsInfinity(dbl):
                result = (decimal)dbl;
                return true;
            case float flt when flt > 0f && !float.IsNaN(flt) && !float.IsInfinity(flt):
                result = (decimal)flt;
                return true;
            default:
                return false;
        }
    }

    private static bool IsDictionaryType(Type type)
    {
        if (typeof(System.Collections.IDictionary).IsAssignableFrom(type))
        {
            return true;
        }

        if (type.IsGenericType)
        {
            Type def = type.GetGenericTypeDefinition();
            if (def == typeof(IDictionary<,>) || def == typeof(IReadOnlyDictionary<,>) || def == typeof(Dictionary<,>))
            {
                return true;
            }
        }

        return type.GetInterfaces().Any(static iface =>
            iface.IsGenericType &&
            (iface.GetGenericTypeDefinition() == typeof(IDictionary<,>) ||
             iface.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)));
    }

    private static JsonNode SynthesizeConstrainedStringOrNumber(
        string propName,
        MFieldConstraintDescriptor constraint,
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        DateTimeOffset baseUtc,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds = null,
        string? effectiveTenantAId = null)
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

        if (string.Equals(propName, "TenantId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "TargetTenantId", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(effectiveTenantAId) ? effectiveTenantAId : options.TenantAId;
        }

        return SynthesizeStringValue(
            propName,
            constraint,
            disposableTargetEntityIds,
            protectedPersonaIds,
            endpoint.Transport.RouteTemplate,
            options,
            harvestedFieldValues,
            discoveredResourceIds,
            endpoint.Transport.HttpMethod,
            depth: 0);
    }

    private static JsonArray SynthesizeCollectionNode(
        string propName,
        Type collectionType,
        MFieldConstraintDescriptor? constraint,
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        SensitiveLeakLogSpy leakSpy,
        HashSet<string> sensitiveNames,
        int depth,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds,
        ILogger? logger,
        string? effectiveTenantAId = null)
    {
        JsonArray arr = [];
        Type? elemType = ResolveEnumerableElementType(collectionType);
        Type? unwrappedElem = elemType is not null ? (Nullable.GetUnderlyingType(elemType) ?? elemType) : null;
        if (unwrappedElem is null)
        {
            return arr;
        }

        // Case 1: Complex DTO collection (e.g., List<ConfigItemDto> Configs, IReadOnlyList<ApprovalItem> Items)
        // — synthesize 1 hydrated element so NotEmpty collection validators pass generically.
        if (unwrappedElem.IsClass &&
            unwrappedElem != typeof(string) &&
            unwrappedElem != typeof(object) &&
            !IsFormFilePropertyType(unwrappedElem) &&
            !IsDictionaryType(unwrappedElem) &&
            !typeof(System.Collections.IEnumerable).IsAssignableFrom(unwrappedElem))
        {
            if (depth <= 2)
            {
                JsonObject childItem = BuildJsonObjectForType(
                    unwrappedElem,
                    endpoint,
                    options,
                    leakSpy,
                    sensitiveNames,
                    depth + 1,
                    disposableTargetEntityIds,
                    protectedPersonaIds,
                    harvestedFieldValues,
                    discoveredResourceIds,
                    logger,
                    effectiveTenantAId);
                if (childItem.Count > 0)
                {
                    arr.Add(childItem);
                }
            }

            return arr;
        }

        if (unwrappedElem != typeof(string) &&
            unwrappedElem != typeof(Guid) &&
            unwrappedElem != typeof(int) &&
            unwrappedElem != typeof(long))
        {
            return arr;
        }

        // Skip removal/exclusion ID lists during baseline synthesis so we don't accidentally detach roles/users.
        if (propName.StartsWith("remove", StringComparison.OrdinalIgnoreCase) ||
            propName.StartsWith("unassign", StringComparison.OrdinalIgnoreCase) ||
            propName.StartsWith("revoke", StringComparison.OrdinalIgnoreCase) ||
            propName.StartsWith("exclude", StringComparison.OrdinalIgnoreCase))
        {
            return arr;
        }

        // Case 2: Entity-ID or resource-reference collection (e.g., ids, featureIds, selectedVisitIds, assignRoles, features).
        bool looksLikeIdOrResourceCollection =
            IsEntityIdCollectionPropertyName(propName) ||
            unwrappedElem == typeof(Guid) ||
            unwrappedElem == typeof(int) ||
            unwrappedElem == typeof(long) ||
            LooksLikeResourceReferenceCollectionPropertyName(propName);

        if (looksLikeIdOrResourceCollection &&
            TryResolveTypedResourceIds(
                propName,
                endpoint.Transport.RouteTemplate,
                options,
                disposableTargetEntityIds,
                protectedPersonaIds,
                out IReadOnlyList<string> ids,
                discoveredResourceIds))
        {
            foreach (string id in ids.Take(2))
            {
                if (unwrappedElem == typeof(Guid))
                {
                    if (Guid.TryParse(id, out Guid parsedGuid) && parsedGuid != Guid.Empty)
                    {
                        arr.Add(JsonValue.Create(parsedGuid.ToString()));
                    }
                }
                else if (unwrappedElem == typeof(int) || unwrappedElem == typeof(long))
                {
                    if (long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedNum) && parsedNum > 0)
                    {
                        arr.Add(JsonValue.Create(parsedNum));
                    }
                }
                else
                {
                    arr.Add(JsonValue.Create(id));
                }
            }

            if (arr.Count > 0)
            {
                return arr;
            }
        }

        // Case 3: Scalar value collection (e.g., keys, codes, usernames) — hydrate from GET/DB harvested values.
        if (unwrappedElem == typeof(string) &&
            TryResolveHarvestedFieldValue(
                propName,
                endpoint.Transport.RouteTemplate,
                harvestedFieldValues,
                protectedPersonaIds,
                out string harvestedElem))
        {
            arr.Add(JsonValue.Create(harvestedElem));
            return arr;
        }

        // Case 4: Required non-empty scalar collection fallback.
        if (constraint is not null && (constraint.IsNotEmpty || constraint.IsNotNull))
        {
            if (unwrappedElem == typeof(Guid))
            {
                arr.Add(JsonValue.Create(DefaultDisposableEntityGuid));
            }
            else if (unwrappedElem == typeof(int) || unwrappedElem == typeof(long))
            {
                long harvestedId = ResolveFallbackPositiveIntegerId(
                    disposableTargetEntityIds,
                    discoveredResourceIds,
                    harvestedFieldValues);
                arr.Add(JsonValue.Create(harvestedId));
            }
            else
            {
                arr.Add(JsonValue.Create(SynthesizeStringValue(
                    SingularizeResourceWord(propName),
                    constraint: null,
                    disposableTargetEntityIds,
                    protectedPersonaIds,
                    endpoint.Transport.RouteTemplate,
                    options,
                    harvestedFieldValues,
                    discoveredResourceIds,
                    endpoint.Transport.HttpMethod,
                    depth + 1)));
            }
        }

        return arr;
    }

    private static bool LooksLikeResourceReferenceCollectionPropertyName(string propName)
    {
        if (string.IsNullOrWhiteSpace(propName))
        {
            return false;
        }

        string trimmed = propName.Trim();
        if (ExcludedEntityIdCollectionPropertyNames.Contains(trimmed) ||
            ExcludedEntityIdStringPropertyNames.Contains(trimmed))
        {
            return false;
        }

        List<string> tokens = SplitIdentifierTokens(trimmed);
        if (tokens.Count == 0)
        {
            return false;
        }

        string last = SingularizeResourceWord(tokens[^1]);
        return string.Equals(last, "role", StringComparison.OrdinalIgnoreCase)
            || string.Equals(last, "feature", StringComparison.OrdinalIgnoreCase)
            || string.Equals(last, "permission", StringComparison.OrdinalIgnoreCase)
            || string.Equals(last, "module", StringComparison.OrdinalIgnoreCase)
            || string.Equals(last, "user", StringComparison.OrdinalIgnoreCase)
            || string.Equals(last, "member", StringComparison.OrdinalIgnoreCase)
            || string.Equals(last, "customer", StringComparison.OrdinalIgnoreCase);
    }

    private static Type? ResolveEnumerableElementType(Type collectionType)
    {
        if (collectionType.IsArray)
        {
            return collectionType.GetElementType();
        }

        if (collectionType.IsGenericType && collectionType.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            return collectionType.GetGenericArguments()[0];
        }

        foreach (Type iface in collectionType.GetInterfaces())
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                return iface.GetGenericArguments()[0];
            }
        }

        return null;
    }

    internal static bool IsEntityIdCollectionPropertyName(string? propName)
    {
        if (string.IsNullOrWhiteSpace(propName))
        {
            return false;
        }

        string trimmed = propName.Trim();
        if (ExcludedEntityIdCollectionPropertyNames.Contains(trimmed) ||
            ExcludedEntityIdStringPropertyNames.Contains(trimmed))
        {
            return false;
        }

        if (string.Equals(trimmed, "ids", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "entityIds", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return trimmed.Length > 3 &&
            (trimmed.EndsWith("Ids", StringComparison.Ordinal) ||
             trimmed.EndsWith("IDs", StringComparison.Ordinal) ||
             trimmed.EndsWith("_ids", StringComparison.OrdinalIgnoreCase) ||
             trimmed.EndsWith("-ids", StringComparison.OrdinalIgnoreCase) ||
             trimmed.EndsWith("Guids", StringComparison.OrdinalIgnoreCase));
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
             trimmed.EndsWith("-id", StringComparison.OrdinalIgnoreCase) ||
             trimmed.EndsWith("Guid", StringComparison.Ordinal) ||
             trimmed.EndsWith("Uuid", StringComparison.Ordinal) ||
             trimmed.EndsWith("Identifier", StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    internal static string? NormalizeResourceFamilyKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        List<string> tokens = SplitIdentifierTokens(raw);
        if (tokens.Count == 0)
        {
            return null;
        }

        List<string> normalized = new(tokens.Count);
        for (int i = 0; i < tokens.Count; i++)
        {
            string lower = tokens[i].ToLowerInvariant();
            if (i == tokens.Count - 1)
            {
                lower = SingularizeResourceWord(lower);
            }

            if (!string.IsNullOrWhiteSpace(lower))
            {
                normalized.Add(lower);
            }
        }

        return normalized.Count > 0 ? string.Join('-', normalized) : null;
    }

    internal static string? NormalizeCompactResourceKey(string? raw)
    {
        string? kebab = NormalizeResourceFamilyKey(raw);
        return string.IsNullOrWhiteSpace(kebab)
            ? null
            : kebab.Replace("-", string.Empty, StringComparison.Ordinal);
    }

    internal static string SingularizeResourceWord(string word)
    {
        if (string.IsNullOrWhiteSpace(word) || word.Length <= 2)
        {
            return word;
        }

        string lower = word.ToLowerInvariant();
        if (lower.EndsWith("ies", StringComparison.Ordinal) && lower.Length > 4)
        {
            return lower[..^3] + "y";
        }

        if ((lower.EndsWith("ches", StringComparison.Ordinal) ||
             lower.EndsWith("shes", StringComparison.Ordinal) ||
             lower.EndsWith("xes", StringComparison.Ordinal) ||
             lower.EndsWith("zes", StringComparison.Ordinal) ||
             lower.EndsWith("sses", StringComparison.Ordinal)) &&
            lower.Length > 4)
        {
            return lower[..^2];
        }

        if (lower.EndsWith("ss", StringComparison.Ordinal) ||
            lower.EndsWith("us", StringComparison.Ordinal) ||
            lower.EndsWith("is", StringComparison.Ordinal))
        {
            return lower;
        }

        if (lower.EndsWith('s') && lower.Length > 3)
        {
            return lower[..^1];
        }

        return lower;
    }

    internal static string? InferEndpointResourceFamily(string? routeTemplate)
    {
        IReadOnlyList<string> candidates = ResolveResourceFamilyCandidates("id", routeTemplate);
        return candidates.Count > 0 ? candidates[0] : null;
    }

    internal static bool AreResourceFamiliesCompatible(string? familyA, string? familyB)
    {
        string? normA = NormalizeResourceFamilyKey(familyA);
        string? normB = NormalizeResourceFamilyKey(familyB);
        if (string.IsNullOrWhiteSpace(normA) || string.IsNullOrWhiteSpace(normB))
        {
            return false;
        }

        string compactA = normA.Replace("-", string.Empty, StringComparison.Ordinal);
        string compactB = normB.Replace("-", string.Empty, StringComparison.Ordinal);
        if (string.Equals(compactA, compactB, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // A broad single-token family (e.g. "role") is compatible with a qualified compound family ("admin-role"),
        // whereas two differently qualified families ("admin-role" vs "eport-role") are NEVER compatible.
        bool aHasQualifier = normA.Contains('-', StringComparison.Ordinal);
        bool bHasQualifier = normB.Contains('-', StringComparison.Ordinal);
        if (aHasQualifier && !bHasQualifier)
        {
            return normA.EndsWith("-" + normB, StringComparison.OrdinalIgnoreCase);
        }

        if (bHasQualifier && !aHasQualifier)
        {
            return normB.EndsWith("-" + normA, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static readonly HashSet<string> NonDomainRelationPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "target",
        "new",
        "dest",
        "destination",
        "source",
        "parent",
        "next",
        "prev",
        "previous",
        "current",
        "primary",
        "secondary",
        "assigned",
        "selected",
        "default",
        "original"
    };

    internal static IReadOnlyList<string> ResolveResourceFamilyCandidates(
        string? fieldOrParamName,
        string? routeTemplate)
    {
        List<string> results = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? raw)
        {
            string? norm = NormalizeResourceFamilyKey(raw);
            if (!string.IsNullOrWhiteSpace(norm) && seen.Add(norm))
            {
                results.Add(norm);
            }
        }

        string? effectiveRouteForParam = TruncateRouteAtRouteParameter(routeTemplate, fieldOrParamName);
        List<string> routeNouns = ExtractRouteResourceNouns(effectiveRouteForParam);
        string? fieldStem = ExtractNormalizedFieldResourceStem(fieldOrParamName);

        // Generic field ("id", "ids", "entityId", etc.) or omitted field: infer from route resource nouns.
        if (string.IsNullOrWhiteSpace(fieldStem))
        {
            if (routeNouns.Count >= 2)
            {
                string leaf = routeNouns[^1];
                string parent = routeNouns[^2];
                if (!leaf.Contains('-', StringComparison.Ordinal) &&
                    !parent.Contains('-', StringComparison.Ordinal) &&
                    !string.Equals(parent, leaf, StringComparison.OrdinalIgnoreCase))
                {
                    AddCandidate($"{parent}-{leaf}");
                }
            }

            if (routeNouns.Count > 0)
            {
                AddCandidate(routeNouns[^1]);
            }

            return results;
        }

        // Strip directional/relational modifier prefixes (e.g. "target-module" -> "module", "new-role" -> "role")
        // while keeping the literal compound name first so route-qualified families ("eport-module") can still resolve.
        int firstDashIdx = fieldStem.IndexOf('-');
        if (firstDashIdx > 0 && firstDashIdx + 1 < fieldStem.Length)
        {
            string leadingPrefix = fieldStem[..firstDashIdx];
            string remainder = fieldStem[(firstDashIdx + 1)..];
            if (NonDomainRelationPrefixes.Contains(leadingPrefix) && !string.IsNullOrWhiteSpace(remainder))
            {
                AddCandidate(fieldStem);
                fieldStem = remainder;
            }
        }

        // Compound field stem already specifies domain qualifier (e.g. "adminRoleId" -> "admin-role").
        if (fieldStem.Contains('-', StringComparison.Ordinal))
        {
            AddCandidate(fieldStem);
            int dashIdx = fieldStem.LastIndexOf('-');
            if (dashIdx > 0 && dashIdx + 1 < fieldStem.Length)
            {
                AddCandidate(fieldStem[(dashIdx + 1)..]);
            }

            return results;
        }

        // Step 1: Direct compound route noun ending with "-{fieldStem}" (e.g. "admin-role" for "roleId").
        for (int i = routeNouns.Count - 1; i >= 0; i--)
        {
            string noun = routeNouns[i];
            if (noun.EndsWith("-" + fieldStem, StringComparison.OrdinalIgnoreCase))
            {
                AddCandidate(noun);
            }
        }

        // Step 2: Qualifier-derived compound noun from a compound route segment (e.g. "admin-feature" + "module" -> "admin-module").
        for (int i = routeNouns.Count - 1; i >= 0; i--)
        {
            string noun = routeNouns[i];
            int dashIdx = noun.IndexOf('-');
            if (dashIdx > 0)
            {
                string qualifier = noun[..dashIdx];
                if (!string.Equals(qualifier, fieldStem, StringComparison.OrdinalIgnoreCase))
                {
                    AddCandidate($"{qualifier}-{fieldStem}");
                }
            }
        }

        // Step 3: Parent-child compound noun when a single-word parent noun precedes the field stem on the route
        // (e.g. "articles" + "versionId" -> "article-version").
        bool routeDirectlyHasSingleWordStem = routeNouns.Any(n => string.Equals(n, fieldStem, StringComparison.OrdinalIgnoreCase));
        int stemRouteIndex = routeNouns.FindLastIndex(n => string.Equals(n, fieldStem, StringComparison.OrdinalIgnoreCase));
        int upperBound = stemRouteIndex > 0 ? stemRouteIndex - 1 : routeNouns.Count - 1;
        if (!routeDirectlyHasSingleWordStem || stemRouteIndex > 0)
        {
            for (int i = upperBound; i >= 0; i--)
            {
                string noun = routeNouns[i];
                if (!noun.Contains('-', StringComparison.Ordinal) &&
                    !string.Equals(noun, fieldStem, StringComparison.OrdinalIgnoreCase))
                {
                    AddCandidate($"{noun}-{fieldStem}");
                }
            }
        }

        // Step 4: Broad field stem fallback (e.g. "role", "module", "feature", "version", "article", "customer", "user").
        AddCandidate(fieldStem);

        return results;
    }

    private static string? TruncateRouteAtRouteParameter(string? routeTemplate, string? fieldOrParamName)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate) || string.IsNullOrWhiteSpace(fieldOrParamName))
        {
            return routeTemplate;
        }

        string path = routeTemplate.Split('?')[0];
        string[] rawSegments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < rawSegments.Length; i++)
        {
            string seg = rawSegments[i].Trim();
            if (seg.StartsWith('{') && seg.EndsWith('}'))
            {
                string tokenName = ExtractTokenName(seg[1..^1]);
                if (string.Equals(tokenName, fieldOrParamName.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return "/" + string.Join('/', rawSegments.Take(i));
                }
            }
        }

        return routeTemplate;
    }

    private static List<string> ExtractRouteResourceNouns(string? routeTemplate)
    {
        List<string> nouns = [];
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return nouns;
        }

        string path = routeTemplate.Split('?')[0];
        foreach (string rawSegment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            string seg = rawSegment.Trim();
            if (seg.StartsWith('{') && seg.EndsWith('}'))
            {
                continue;
            }

            if (string.Equals(seg, "api", StringComparison.OrdinalIgnoreCase) ||
                (seg.Length >= 2 && (seg[0] == 'v' || seg[0] == 'V') && char.IsAsciiDigit(seg[1])))
            {
                continue;
            }

            string? kebabRaw = NormalizeKebabTokensWithoutSingularizing(seg);
            if (string.IsNullOrWhiteSpace(kebabRaw) || RouteStandaloneActionSegments.Contains(kebabRaw))
            {
                continue;
            }

            string stripped = kebabRaw;
            foreach (string prefix in RouteActionVerbPrefixes)
            {
                if (stripped.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && stripped.Length > prefix.Length)
                {
                    stripped = stripped[prefix.Length..];
                    break;
                }
            }

            string? normalized = NormalizeResourceFamilyKey(stripped);
            if (!string.IsNullOrWhiteSpace(normalized) && !RouteStandaloneActionSegments.Contains(normalized))
            {
                if (nouns.Count == 0 || !string.Equals(nouns[^1], normalized, StringComparison.OrdinalIgnoreCase))
                {
                    nouns.Add(normalized);
                }
            }
        }

        return nouns;
    }

    private static string? NormalizeKebabTokensWithoutSingularizing(string raw)
    {
        List<string> tokens = SplitIdentifierTokens(raw);
        if (tokens.Count == 0)
        {
            return null;
        }

        return string.Join('-', tokens.Select(static t => t.ToLowerInvariant()));
    }

    private static string? ExtractNormalizedFieldResourceStem(string? fieldOrParamName)
    {
        if (string.IsNullOrWhiteSpace(fieldOrParamName))
        {
            return null;
        }

        string trimmed = fieldOrParamName.Trim();
        if (trimmed.StartsWith("target", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 6)
        {
            string afterTarget = trimmed[6..];
            if (char.IsUpper(afterTarget[0]) || afterTarget[0] == '_' || afterTarget[0] == '-')
            {
                trimmed = afterTarget.TrimStart('_', '-');
            }
        }

        string[] suffixes =
        [
            "Identifiers",
            "Identifier",
            "Uuids",
            "Uuid",
            "Guids",
            "Guid",
            "_ids",
            "-ids",
            "_id",
            "-id",
            "Ids",
            "IDs",
            "Id",
            "ID"
        ];

        string stem = trimmed;
        foreach (string suffix in suffixes)
        {
            if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && stem.Length > suffix.Length)
            {
                stem = stem[..^suffix.Length];
                break;
            }
        }

        string? normalized = NormalizeResourceFamilyKey(stem);
        if (string.IsNullOrWhiteSpace(normalized) ||
            string.Equals(normalized, "id", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "ids", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "entity", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "item", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "record", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "object", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "resource", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return normalized;
    }

    private static bool IsEndpointPrimaryResourceIdProperty(string propName, string? routeTemplate)
    {
        if (string.Equals(propName, "id", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "entityId", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? endpointFamily = InferEndpointResourceFamily(routeTemplate);
        string? fieldStem = ExtractNormalizedFieldResourceStem(propName);
        if (string.IsNullOrWhiteSpace(endpointFamily) || string.IsNullOrWhiteSpace(fieldStem))
        {
            return false;
        }

        return AreResourceFamiliesCompatible(endpointFamily, fieldStem);
    }

    internal static bool TryResolveTypedResourceId(
        string propOrParamName,
        string? routeTemplate,
        EnterpriseSecurityAuditOptions? options,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        out string resolvedId,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds = null,
        bool preferNonDisposableParent = false)
    {
        if (TryResolveTypedResourceIds(
                propOrParamName,
                routeTemplate,
                options,
                disposableTargetEntityIds,
                protectedPersonaIds,
                out IReadOnlyList<string> ids,
                discoveredResourceIds,
                preferNonDisposableParent) &&
            ids.Count > 0)
        {
            resolvedId = ids[0];
            return true;
        }

        resolvedId = string.Empty;
        return false;
    }

    internal static bool TryResolveTypedResourceIds(
        string propOrParamName,
        string? routeTemplate,
        EnterpriseSecurityAuditOptions? options,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        out IReadOnlyList<string> resolvedIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds = null,
        bool preferNonDisposableParent = false)
    {
        IReadOnlyList<string> familyCandidates = ResolveResourceFamilyCandidates(propOrParamName, routeTemplate);

        // Priority 1a: Exact family match in EnterpriseSecurityAuditOptions.SeededResourceIds.
        // Append any additional non-duplicate exact-matched DB/GET discoveredResourceIds after the explicit seed IDs
        // so Attempt 0 preserves explicit precedence while retry rotation can traverse other live entities of the same family.
        // Q1: When synthesizing a foreign-key parent ID on a child endpoint (preferNonDisposableParent == true),
        // prefer non-disposable existing DB parents FIRST so child creation does not lock disposable deletion targets.
        if (options is not null && options.SeededResourceIds.Count > 0 &&
            TryMatchResourceIdDictionary(options.SeededResourceIds, familyCandidates, protectedPersonaIds, allowCompatibleFallback: false, out IReadOnlyList<string> explicitIds))
        {
            if (discoveredResourceIds is not null && discoveredResourceIds.Count > 0 &&
                TryMatchResourceIdDictionary(discoveredResourceIds, familyCandidates, protectedPersonaIds, allowCompatibleFallback: false, out IReadOnlyList<string> extraDiscovered))
            {
                List<string> merged = [];
                if (preferNonDisposableParent)
                {
                    HashSet<string> explicitSet = new(explicitIds, StringComparer.OrdinalIgnoreCase);
                    foreach (string discoveredId in extraDiscovered)
                    {
                        if (!explicitSet.Contains(discoveredId) &&
                            !merged.Contains(discoveredId, StringComparer.OrdinalIgnoreCase))
                        {
                            merged.Add(discoveredId);
                        }
                    }

                    foreach (string explicitId in explicitIds)
                    {
                        if (!merged.Contains(explicitId, StringComparer.OrdinalIgnoreCase))
                        {
                            merged.Add(explicitId);
                        }
                    }
                }
                else
                {
                    merged.AddRange(explicitIds);
                    foreach (string discoveredId in extraDiscovered)
                    {
                        if (!merged.Contains(discoveredId, StringComparer.OrdinalIgnoreCase))
                        {
                            merged.Add(discoveredId);
                        }
                    }
                }

                resolvedIds = merged;
                return true;
            }

            resolvedIds = explicitIds;
            return true;
        }

        // Priority 1b: Exact family match in runtime DB/GET discoveredResourceIds.
        if (discoveredResourceIds is not null && discoveredResourceIds.Count > 0 &&
            TryMatchResourceIdDictionary(discoveredResourceIds, familyCandidates, protectedPersonaIds, allowCompatibleFallback: false, out resolvedIds))
        {
            return true;
        }

        // Priority 2: Typed disposable/seeded target entity IDs (NEVER wildcards "*" or cross-family "id" fallback).
        if (TryResolveDisposableTargetId(
                propOrParamName,
                disposableTargetEntityIds,
                protectedPersonaIds,
                out string disposableId,
                routeTemplate))
        {
            resolvedIds = [disposableId];
            return true;
        }

        // Priority 3a: Compatible family match (e.g. broad stem "visit" -> "vessel-visit", "role" -> "eport-role", "feature" -> "admin-feature")
        // in SeededResourceIds, then discoveredResourceIds. Differently qualified families ("admin-role" vs "eport-role") NEVER match.
        if (options is not null && options.SeededResourceIds.Count > 0 &&
            TryMatchResourceIdDictionary(options.SeededResourceIds, familyCandidates, protectedPersonaIds, allowCompatibleFallback: true, out resolvedIds))
        {
            return true;
        }

        if (discoveredResourceIds is not null && discoveredResourceIds.Count > 0 &&
            TryMatchResourceIdDictionary(discoveredResourceIds, familyCandidates, protectedPersonaIds, allowCompatibleFallback: true, out resolvedIds))
        {
            return true;
        }

        resolvedIds = [];
        return false;
    }

    private static bool TryMatchResourceIdDictionary(
        IReadOnlyDictionary<string, IReadOnlyList<string>> source,
        IReadOnlyList<string> familyCandidates,
        IReadOnlySet<string>? protectedPersonaIds,
        bool allowCompatibleFallback,
        out IReadOnlyList<string> resolvedIds)
    {
        // When a candidate specifies a domain-qualified compound family (e.g. "eport-module"),
        // never let a compatible fallback steal a differently qualified family (e.g. "admin-module")
        // via the unqualified broad stem ("module"). Ignore purely relational prefixes like "target-module".
        string? primaryQualifiedFamily = null;
        foreach (string candidate in familyCandidates)
        {
            int dashIdx = candidate.IndexOf('-');
            if (dashIdx > 0 && !NonDomainRelationPrefixes.Contains(candidate[..dashIdx]))
            {
                primaryQualifiedFamily = candidate;
                break;
            }
        }

        foreach (string family in familyCandidates)
        {
            string? targetCompact = NormalizeCompactResourceKey(family);
            if (string.IsNullOrWhiteSpace(targetCompact))
            {
                continue;
            }

            List<string> matched = [];
            foreach (KeyValuePair<string, IReadOnlyList<string>> entry in source)
            {
                if (entry.Value is null || entry.Value.Count == 0)
                {
                    continue;
                }

                string? entryCompact = NormalizeSeededDictionaryKeyToCompactFamily(entry.Key);
                if (string.IsNullOrWhiteSpace(entryCompact))
                {
                    continue;
                }

                bool isMatch = string.Equals(entryCompact, targetCompact, StringComparison.OrdinalIgnoreCase);
                if (!isMatch && allowCompatibleFallback)
                {
                    string? entryFamily = NormalizeResourceFamilyKey(entry.Key);
                    string compatibilityTarget = primaryQualifiedFamily ?? family;
                    isMatch = AreResourceFamiliesCompatible(entryFamily, compatibilityTarget);
                }

                if (!isMatch)
                {
                    continue;
                }

                foreach (string rawVal in entry.Value)
                {
                    string candidate = rawVal?.Trim() ?? string.Empty;
                    if (IsValidResolvedResourceId(candidate, protectedPersonaIds) &&
                        !matched.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                    {
                        matched.Add(candidate);
                    }
                }
            }

            if (matched.Count > 0)
            {
                resolvedIds = matched;
                return true;
            }
        }

        resolvedIds = [];
        return false;
    }

    internal static bool TryResolveHarvestedFieldValue(
        string propOrParamName,
        string? routeTemplate,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues,
        IReadOnlySet<string>? protectedPersonaIds,
        out string resolvedValue,
        int candidateIndex = 0)
    {
        resolvedValue = string.Empty;
        if (harvestedFieldValues is null || harvestedFieldValues.Count == 0 || string.IsNullOrWhiteSpace(propOrParamName))
        {
            return false;
        }

        string trimmed = propOrParamName.Trim();
        string singular = SingularizeResourceWord(trimmed);
        string? endpointFamily = InferEndpointResourceFamily(routeTemplate);

        List<string> lookupKeys = [];
        if (!string.IsNullOrWhiteSpace(endpointFamily))
        {
            lookupKeys.Add($"{endpointFamily}:{trimmed}");
            if (!string.Equals(singular, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                lookupKeys.Add($"{endpointFamily}:{singular}");
            }
        }

        // Handle target-prefixed fields like targetType -> type, targetKey -> key.
        if (trimmed.StartsWith("target", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 6)
        {
            string afterTarget = trimmed[6..].TrimStart('_', '-');
            if (!string.IsNullOrWhiteSpace(afterTarget))
            {
                if (!string.IsNullOrWhiteSpace(endpointFamily))
                {
                    lookupKeys.Add($"{endpointFamily}:{afterTarget}");
                }

                lookupKeys.Add(afterTarget);
            }
        }

        lookupKeys.Add(trimmed);
        if (!string.Equals(singular, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            lookupKeys.Add(singular);
        }

        // For single-word route-key params like {code}/{listKey}/{linerCode}/{vesCd}, also try "{family}:code" or stripping family prefix.
        if (!string.IsNullOrWhiteSpace(endpointFamily))
        {
            string compactFamily = endpointFamily.Replace("-", string.Empty, StringComparison.Ordinal);
            if (trimmed.StartsWith(compactFamily, StringComparison.OrdinalIgnoreCase) && trimmed.Length > compactFamily.Length)
            {
                string stripped = trimmed[compactFamily.Length..].TrimStart('_', '-');
                if (!string.IsNullOrWhiteSpace(stripped))
                {
                    lookupKeys.Add($"{endpointFamily}:{stripped}");
                    lookupKeys.Add(stripped);
                }
            }
        }

        foreach (string key in lookupKeys)
        {
            if (!harvestedFieldValues.TryGetValue(key, out IReadOnlyList<string>? values) || values is null || values.Count == 0)
            {
                continue;
            }

            List<string> validValues = [];
            foreach (string raw in values)
            {
                string trimmedVal = raw?.Trim() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(trimmedVal) && !IsProtectedPersonaId(trimmedVal, protectedPersonaIds))
                {
                    validValues.Add(trimmedVal);
                }
            }

            if (validValues.Count > 0)
            {
                int slot = Math.Abs(candidateIndex) % validValues.Count;
                resolvedValue = validValues[slot];
                return true;
            }
        }

        return false;
    }

    private static string? NormalizeSeededDictionaryKeyToCompactFamily(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        string trimmed = key.Trim();
        if (string.Equals(trimmed, "*", StringComparison.Ordinal))
        {
            return null;
        }

        // Skip HTTP-verb endpoint keys or path keys containing '/' when matching pure family names,
        // unless extracting their terminal resource noun.
        if (trimmed.Contains('/', StringComparison.Ordinal))
        {
            string? inferred = InferEndpointResourceFamily(trimmed);
            return NormalizeCompactResourceKey(inferred);
        }

        string? stem = ExtractNormalizedFieldResourceStem(trimmed);
        return !string.IsNullOrWhiteSpace(stem)
            ? NormalizeCompactResourceKey(stem)
            : NormalizeCompactResourceKey(trimmed);
    }

    private static bool IsValidResolvedResourceId(string candidate, IReadOnlySet<string>? protectedPersonaIds)
    {
        if (string.IsNullOrWhiteSpace(candidate) ||
            string.Equals(candidate, "0", StringComparison.Ordinal))
        {
            return false;
        }

        if (Guid.TryParse(candidate, out Guid g) && g == Guid.Empty)
        {
            return false;
        }

        return !IsProtectedPersonaId(candidate, protectedPersonaIds);
    }

    internal static bool TryResolveDisposableTargetId(
        string propName,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        out string resolvedId,
        string? routeTemplate = null)
    {
        resolvedId = string.Empty;
        if (disposableTargetEntityIds is null || disposableTargetEntityIds.Count == 0 || string.IsNullOrWhiteSpace(propName))
        {
            return false;
        }

        string trimmed = propName.Trim();
        bool isGenericProp = string.Equals(trimmed, "id", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "ids", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "entityId", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "entityIds", StringComparison.OrdinalIgnoreCase);

        // Step 1: Exact key match for explicit non-generic property/key names (e.g. "userId", "accountId", endpoint ID).
        if (!isGenericProp || string.IsNullOrWhiteSpace(routeTemplate))
        {
            foreach (KeyValuePair<string, string> entry in disposableTargetEntityIds)
            {
                if (string.Equals(entry.Key, "*", StringComparison.Ordinal))
                {
                    continue;
                }

                if (string.Equals(entry.Key, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    string candidate = entry.Value?.Trim() ?? string.Empty;
                    if (IsValidResolvedResourceId(candidate, protectedPersonaIds))
                    {
                        resolvedId = candidate;
                        return true;
                    }
                }
            }
        }

        // Step 2: Strict typed resource-family match (compound before broad, NEVER falling back to "*" or unrelated families).
        IReadOnlyList<string> familyCandidates = ResolveResourceFamilyCandidates(trimmed, routeTemplate);
        foreach (string family in familyCandidates)
        {
            string? targetCompact = NormalizeCompactResourceKey(family);
            if (string.IsNullOrWhiteSpace(targetCompact))
            {
                continue;
            }

            foreach (KeyValuePair<string, string> entry in disposableTargetEntityIds)
            {
                if (string.Equals(entry.Key, "*", StringComparison.Ordinal) ||
                    string.Equals(entry.Key, "id", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? entryCompact = NormalizeSeededDictionaryKeyToCompactFamily(entry.Key);
                if (!string.Equals(entryCompact, targetCompact, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string candidate = entry.Value?.Trim() ?? string.Empty;
                if (IsValidResolvedResourceId(candidate, protectedPersonaIds))
                {
                    resolvedId = candidate;
                    return true;
                }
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
        IReadOnlySet<string>? protectedPersonaIds = null,
        string? routeTemplate = null,
        EnterpriseSecurityAuditOptions? options = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds = null,
        string? httpMethod = null,
        int depth = 0,
        ILogger? logger = null)
    {
        string candidate;
        bool isSemanticValue = true;
        bool isCreateLikeRoute = string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(routeTemplate) &&
            (routeTemplate.Contains("create", StringComparison.OrdinalIgnoreCase) ||
             routeTemplate.Contains("register", StringComparison.OrdinalIgnoreCase) ||
             !HasRouteActionSegment(routeTemplate));

        if (constraint?.AllowedValues is { Count: > 0 })
        {
            string? preferredAllowed = constraint.AllowedValues.FirstOrDefault(static v =>
                !string.IsNullOrWhiteSpace(v)
                && !string.Equals(v, "None", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(v, "Unknown", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(v, "Unspecified", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(v, "Default", StringComparison.OrdinalIgnoreCase))
                ?? constraint.AllowedValues[0];
            if (!string.IsNullOrWhiteSpace(preferredAllowed))
            {
                return preferredAllowed;
            }
        }

        // B-4: Honor whitebox-extracted exact DateFormat (e.g. "dd/MM/yyyy") before generic heuristics.
        if (!string.IsNullOrWhiteSpace(constraint?.DateFormat))
        {
            try
            {
                return DateTimeOffset.UtcNow.ToString(constraint.DateFormat, CultureInfo.InvariantCulture);
            }
            catch (FormatException ex)
            {
                logger?.Debug(
                    "[EndpointPayloadSynthesizer] Ignoring invalid extracted DateFormat '{DateFormat}' for '{PropName}': {Message}",
                    constraint.DateFormat,
                    propName,
                    ex.Message);
            }
        }

        // B-8: Honor whitebox/FluentValidation numeric TryParse constraints on string properties
        // (e.g. DurationDays: int.TryParse(x, out var v) && v >= 0; TaxRate: double.TryParse(x, out var v) && v >= 0).
        if (!string.IsNullOrWhiteSpace(constraint?.ParsedNumericKind))
        {
            return SynthesizeNumericStringValue(constraint, attemptIndex: 0);
        }

        // B-4: Honor whitebox-extracted DigitsOnly / LettersOnly predicates with length bounds.
        if (constraint?.DigitsOnly == true)
        {
            int digitLen = ResolveDesiredLength(constraint.MinLength, constraint.MaxLength, fallbackLength: 10);
            StringBuilder digits = new(digitLen);
            for (int i = 0; i < digitLen; i++)
            {
                digits.Append((char)('0' + ((i + 1) % 10)));
            }

            return ApplyPositionalCharConstraints(digits.ToString(), constraint);
        }

        if (constraint?.LettersOnly == true)
        {
            int letterLen = ResolveDesiredLength(constraint.MinLength, constraint.MaxLength, fallbackLength: 8);
            StringBuilder letters = new(letterLen);
            for (int i = 0; i < letterLen; i++)
            {
                letters.Append((char)('a' + (i % 26)));
            }

            return ApplyPositionalCharConstraints(letters.ToString(), constraint);
        }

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
            bool isForeignParentIdOnMutating =
                (string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase)) &&
                !IsEndpointPrimaryResourceIdProperty(propName, routeTemplate);

            candidate = TryResolveTypedResourceId(
                    propName,
                    routeTemplate,
                    options,
                    disposableTargetEntityIds,
                    protectedPersonaIds,
                    out string typedId,
                    discoveredResourceIds,
                    preferNonDisposableParent: isForeignParentIdOnMutating)
                ? typedId
                : DefaultDisposableEntityGuid;
        }
        else if (LooksLikeUsernameField(propName))
        {
            // On non-create action endpoints (e.g. send-notification, two-factor/setup, lookup), prefer a real non-persona harvested username.
            if (!isCreateLikeRoute &&
                TryResolveHarvestedFieldValue(propName, routeTemplate, harvestedFieldValues, protectedPersonaIds, out string harvestedUsername))
            {
                candidate = harvestedUsername;
            }
            else
            {
                candidate = DefaultProbeUsername;
            }
        }
        else if (LooksLikeDisplayNameField(propName))
        {
            // Keep clean lowercase-hyphenated names for topic/queue/slug-like *Name fields (e.g. topicName).
            if (propName.Contains("topic", StringComparison.OrdinalIgnoreCase) ||
                propName.Contains("queue", StringComparison.OrdinalIgnoreCase) ||
                propName.Contains("channel", StringComparison.OrdinalIgnoreCase))
            {
                candidate = "muonroi-probe-topic";
            }
            else
            {
                candidate = DefaultProbeDisplayName;
            }
        }
        else if (ShouldPreferHarvestedFieldValue(propName, isCreateLikeRoute, depth) &&
                 TryResolveHarvestedFieldValue(propName, routeTemplate, harvestedFieldValues, protectedPersonaIds, out string harvestedVal))
        {
            candidate = harvestedVal;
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
        candidate = ApplyPositionalCharConstraints(candidate, constraint);
        return candidate;
    }

    private static string ApplyPositionalCharConstraints(string value, MFieldConstraintDescriptor? constraint)
    {
        if (constraint?.PositionalCharConstraints is not { Count: > 0 })
        {
            return value;
        }

        int requiredLen = Math.Max(value.Length, constraint.PositionalCharConstraints.Keys.Max() + 1);
        if (constraint.MinLength is int minLen && minLen > requiredLen)
        {
            requiredLen = minLen;
        }

        char[] chars = new char[requiredLen];
        for (int i = 0; i < requiredLen; i++)
        {
            chars[i] = i < value.Length ? value[i] : (constraint.DigitsOnly ? (char)('0' + ((i + 1) % 10)) : 'a');
        }

        foreach ((int idx, string spec) in constraint.PositionalCharConstraints)
        {
            if (idx < 0 || idx >= chars.Length || string.IsNullOrEmpty(spec))
            {
                continue;
            }

            if (spec.Length == 1)
            {
                chars[idx] = spec[0];
            }
            else if (spec.Length == 3 && spec[1] == '-' && spec[2] >= spec[0])
            {
                char lo = spec[0];
                char hi = spec[2];
                if (chars[idx] < lo || chars[idx] > hi)
                {
                    chars[idx] = lo;
                }
            }
        }

        return new string(chars);
    }

    internal static string SynthesizeNumericStringValue(MFieldConstraintDescriptor constraint, int attemptIndex = 0)
    {
        bool isInteger = string.Equals(constraint.ParsedNumericKind, "int", StringComparison.OrdinalIgnoreCase)
            || string.Equals(constraint.ParsedNumericKind, "long", StringComparison.OrdinalIgnoreCase);

        decimal minInclusive = isInteger ? 1m : 1m;
        if (constraint.GreaterThanOrEqual.HasValue)
        {
            minInclusive = constraint.GreaterThanOrEqual.Value;
        }

        if (constraint.GreaterThan.HasValue)
        {
            decimal exclusiveStep = isInteger ? 1m : 0.1m;
            minInclusive = Math.Max(minInclusive, constraint.GreaterThan.Value + exclusiveStep);
        }

        decimal? maxInclusive = constraint.LessThanOrEqual;
        if (constraint.LessThan.HasValue)
        {
            decimal exclusiveStep = isInteger ? 1m : 0.1m;
            decimal upper = constraint.LessThan.Value - exclusiveStep;
            maxInclusive = maxInclusive.HasValue ? Math.Min(maxInclusive.Value, upper) : upper;
        }

        decimal chosen;
        if (maxInclusive.HasValue)
        {
            if (maxInclusive.Value < minInclusive)
            {
                chosen = maxInclusive.Value;
            }
            else if (attemptIndex == 0)
            {
                chosen = isInteger
                    ? Math.Floor((minInclusive + maxInclusive.Value) / 2m)
                    : Math.Round((minInclusive + maxInclusive.Value) / 2m, 2);
                if (chosen < minInclusive)
                {
                    chosen = minInclusive;
                }
            }
            else
            {
                decimal step = isInteger ? 1m : 0.5m;
                decimal span = Math.Max(0m, maxInclusive.Value - minInclusive);
                chosen = span > 0m
                    ? Math.Min(maxInclusive.Value, minInclusive + ((attemptIndex * step) % (span + step)))
                    : minInclusive;
            }
        }
        else
        {
            decimal baseVal = minInclusive <= 0m ? 1m : minInclusive;
            chosen = isInteger
                ? Math.Truncate(baseVal) + attemptIndex
                : Math.Round(baseVal + (attemptIndex * 0.5m), 2);
        }

        return isInteger
            ? ((long)Math.Truncate(chosen)).ToString(CultureInfo.InvariantCulture)
            : chosen.ToString(CultureInfo.InvariantCulture);
    }

    private static bool HasRouteActionSegment(string routeTemplate)
    {
        string path = routeTemplate.Split('?')[0];
        foreach (string seg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            string? kebab = NormalizeKebabTokensWithoutSingularizing(seg);
            if (!string.IsNullOrWhiteSpace(kebab) &&
                (RouteStandaloneActionSegments.Contains(kebab) ||
                 RouteActionVerbPrefixes.Any(p => kebab.StartsWith(p, StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ShouldPreferHarvestedFieldValue(string propName, bool isCreateLikeRoute, int depth)
    {
        // Never overwrite free-form text/description/title/content/note fields with arbitrary harvested strings.
        if (propName.Contains("description", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("title", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("content", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("summary", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("note", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("remark", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("reason", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("message", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Inside nested collection/wrapper DTOs (e.g. TenantConfigItemDto.Type/Key, ServiceRotationDto.PortCode/LinerCode),
        // or on non-create endpoints (GET/PUT/PATCH/action POSTs), harvested domain keys/codes/types are ideal!
        if (depth > 0 || !isCreateLikeRoute)
        {
            return true;
        }

        // On top-level POST create, only hydrate generic foreign-key/reference metadata types/keys/prefixes
        // (never primary unique identifiers like taxNo/code/slug and zero domain-specific keywords).
        return propName.Contains("type", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("key", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("prefix", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("operator", StringComparison.OrdinalIgnoreCase);
    }

    internal static string EnsureMatchesRegexConstraint(
        string currentCandidate,
        string regexPattern,
        int? minLength,
        int? maxLength,
        ILogger? logger = null)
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

        if (TryGenerateSampleFromRegex(regexPattern, minLength, maxLength, out string synthesizedFromRegex)
            && SatisfiesLengthBounds(synthesizedFromRegex, minLength, maxLength)
            && MatchesRegexSafe(synthesizedFromRegex, regexPattern, logger))
        {
            return synthesizedFromRegex;
        }

        return currentCandidate;
    }

    internal static bool TryGenerateSampleFromRegex(
        string regexPattern,
        int? minLength,
        int? maxLength,
        out string sample)
    {
        sample = string.Empty;
        if (string.IsNullOrWhiteSpace(regexPattern) || regexPattern.Length > 256)
        {
            return false;
        }

        string pattern = regexPattern.Trim();
        if (pattern.StartsWith(@"\A", StringComparison.Ordinal))
        {
            pattern = pattern[2..];
        }

        if (pattern.StartsWith('^'))
        {
            pattern = pattern[1..];
        }

        if (pattern.EndsWith(@"\z", StringComparison.Ordinal) || pattern.EndsWith(@"\Z", StringComparison.Ordinal))
        {
            pattern = pattern[..^2];
        }

        if (pattern.EndsWith('$') && !pattern.EndsWith(@"\$", StringComparison.Ordinal))
        {
            pattern = pattern[..^1];
        }

        StringBuilder sb = new(64);
        int pos = 0;
        if (!GenerateRegexSequence(pattern, ref pos, stopAtCloseParen: false, sb, maxOutputLength: 64))
        {
            return false;
        }

        string raw = sb.ToString();
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        // Convert synthetic digit-only calendar shapes (e.g. "01/23/4567" or "0123-45-67") into real valid dates.
        raw = NormalizeSyntheticDateShape(raw);

        if (minLength is int min && min > 0 && raw.Length < min)
        {
            return false;
        }

        if (maxLength is int max && max > 0 && raw.Length > max)
        {
            return false;
        }

        sample = raw;
        return true;
    }

    private static string NormalizeSyntheticDateShape(string raw)
    {
        if (raw.Length == 10 && raw[2] == '/' && raw[5] == '/' && raw.Where(static c => c != '/').All(char.IsDigit))
        {
            return "15/06/2026";
        }

        if (raw.Length == 10 && raw[4] == '-' && raw[7] == '-' && raw.Where(static c => c != '-').All(char.IsDigit))
        {
            return "2026-06-15";
        }

        if (raw.Length == 10 && raw[4] == '/' && raw[7] == '/' && raw.Where(static c => c != '/').All(char.IsDigit))
        {
            return "2026/06/15";
        }

        if (raw.Length == 10 && raw[2] == '-' && raw[5] == '-' && raw.Where(static c => c != '-').All(char.IsDigit))
        {
            return "15-06-2026";
        }

        return raw;
    }

    private static bool GenerateRegexSequence(
        string pattern,
        ref int pos,
        bool stopAtCloseParen,
        StringBuilder output,
        int maxOutputLength)
    {
        int startLength = output.Length;
        while (pos < pattern.Length)
        {
            char ch = pattern[pos];
            if (stopAtCloseParen && ch == ')')
            {
                pos++;
                return true;
            }

            if (ch == '|')
            {
                // First alternation branch already generated; skip remaining branches in current group.
                SkipRemainingAlternation(pattern, ref pos, stopAtCloseParen);
                return true;
            }

            string atom;
            if (ch == '(')
            {
                pos++;
                if (pos + 1 < pattern.Length && pattern[pos] == '?' && pattern[pos + 1] == ':')
                {
                    pos += 2;
                }
                else if (pos < pattern.Length && pattern[pos] == '?')
                {
                    // Skip lookahead / inline flags cleanly
                    int depth = 1;
                    while (pos < pattern.Length && depth > 0)
                    {
                        if (pattern[pos] == '\\')
                        {
                            pos += 2;
                            continue;
                        }

                        if (pattern[pos] == '(')
                        {
                            depth++;
                        }
                        else if (pattern[pos] == ')')
                        {
                            depth--;
                        }

                        pos++;
                    }

                    continue;
                }

                StringBuilder groupSb = new();
                if (!GenerateRegexSequence(pattern, ref pos, stopAtCloseParen: true, groupSb, maxOutputLength))
                {
                    return false;
                }

                atom = groupSb.ToString();
            }
            else if (ch == '[')
            {
                atom = ParseCharClassSample(pattern, ref pos);
            }
            else if (ch == '\\' && pos + 1 < pattern.Length)
            {
                pos++;
                char esc = pattern[pos++];
                atom = esc switch
                {
                    'd' => "5",
                    'w' => "A",
                    's' => " ",
                    'D' => "A",
                    'W' => "-",
                    'S' => "A",
                    'b' or 'B' => string.Empty,
                    _ => esc.ToString()
                };
            }
            else if (ch == '.')
            {
                pos++;
                atom = "a";
            }
            else if (ch is '^' or '$')
            {
                pos++;
                continue;
            }
            else
            {
                pos++;
                atom = ch.ToString();
            }

            int repeatCount = ParseQuantifierCount(pattern, ref pos);
            if (repeatCount == 0 || atom.Length == 0)
            {
                continue;
            }

            for (int r = 0; r < repeatCount && output.Length < maxOutputLength; r++)
            {
                if (atom == "5" && repeatCount >= 4)
                {
                    // Use varied non-zero-led digits (e.g. 012345678901 for \d{12}) rather than "555555555555".
                    output.Append((char)('0' + ((r + 1) % 10)));
                }
                else
                {
                    output.Append(atom);
                }
            }
        }

        return output.Length >= startLength;
    }

    private static void SkipRemainingAlternation(string pattern, ref int pos, bool stopAtCloseParen)
    {
        int depth = 0;
        while (pos < pattern.Length)
        {
            char c = pattern[pos];
            if (c == '\\')
            {
                pos += 2;
                continue;
            }

            if (c == '[')
            {
                pos++;
                while (pos < pattern.Length && pattern[pos] != ']')
                {
                    pos += pattern[pos] == '\\' ? 2 : 1;
                }

                if (pos < pattern.Length)
                {
                    pos++;
                }

                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                if (depth == 0 && stopAtCloseParen)
                {
                    pos++;
                    return;
                }

                depth = Math.Max(0, depth - 1);
            }

            pos++;
        }
    }

    private static string ParseCharClassSample(string pattern, ref int pos)
    {
        pos++; // consume '['
        bool negated = pos < pattern.Length && pattern[pos] == '^';
        if (negated)
        {
            pos++;
        }

        List<char> candidates = [];
        while (pos < pattern.Length && pattern[pos] != ']')
        {
            char c = pattern[pos++];
            if (c == '\\' && pos < pattern.Length)
            {
                char esc = pattern[pos++];
                if (esc == 'd')
                {
                    candidates.Add('5');
                }
                else if (esc == 'w')
                {
                    candidates.Add('A');
                }
                else
                {
                    candidates.Add(esc);
                }

                continue;
            }

            if (pos + 1 < pattern.Length && pattern[pos] == '-' && pattern[pos + 1] != ']')
            {
                pos++; // consume '-'
                char end = pattern[pos++];
                if (c <= end)
                {
                    char mid = c == '0' && end == '9'
                        ? '5'
                        : c == '1' && end == '9'
                            ? '5'
                            : c;
                    candidates.Add(mid);
                }

                continue;
            }

            candidates.Add(c);
        }

        if (pos < pattern.Length && pattern[pos] == ']')
        {
            pos++;
        }

        if (negated)
        {
            HashSet<char> excluded = [.. candidates];
            foreach (char fallback in "Aa50_-")
            {
                if (!excluded.Contains(fallback))
                {
                    return fallback.ToString();
                }
            }

            return "a";
        }

        return candidates.Count > 0 ? candidates[0].ToString() : "A";
    }

    private static int ParseQuantifierCount(string pattern, ref int pos)
    {
        if (pos >= pattern.Length)
        {
            return 1;
        }

        char q = pattern[pos];
        if (q == '?')
        {
            pos++;
            if (pos < pattern.Length && pattern[pos] == '?')
            {
                pos++;
            }

            return 1;
        }

        if (q == '+')
        {
            pos++;
            if (pos < pattern.Length && pattern[pos] == '?')
            {
                pos++;
            }

            return 3;
        }

        if (q == '*')
        {
            pos++;
            if (pos < pattern.Length && pattern[pos] == '?')
            {
                pos++;
            }

            return 2;
        }

        if (q == '{')
        {
            int close = pattern.IndexOf('}', pos + 1);
            if (close > pos + 1)
            {
                string body = pattern[(pos + 1)..close];
                string[] parts = body.Split(',');
                if (parts.Length == 1 && int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int exact))
                {
                    pos = close + 1;
                    if (pos < pattern.Length && pattern[pos] == '?')
                    {
                        pos++;
                    }

                    return Math.Clamp(exact, 0, 64);
                }

                if (parts.Length == 2
                    && int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int min))
                {
                    pos = close + 1;
                    if (pos < pattern.Length && pattern[pos] == '?')
                    {
                        pos++;
                    }

                    int max = int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMax)
                        ? parsedMax
                        : Math.Max(min, Math.Min(min + 2, 16));
                    int chosen = Math.Clamp(min > 0 ? min : Math.Min(max, 3), 0, Math.Min(max, 64));
                    return chosen;
                }
            }
        }

        return 1;
    }

    private static bool MatchesRegexSafe(string value, string pattern, ILogger? logger)
    {
        try
        {
            return Regex.IsMatch(value, pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100));
        }
        catch (ArgumentException ex)
        {
            // Invalid regex metadata on DTO/validator cannot match synthesized probes; log via ILogger when available.
            logger?.Debug("[EndpointPayloadSynthesizer] Invalid regex pattern '{Pattern}': {Message}", pattern, ex.Message);
            return false;
        }
        catch (RegexMatchTimeoutException ex)
        {
            // Regex evaluation exceeded bounded safety timeout; log via ILogger when available and skip this candidate.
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
        IReadOnlyDictionary<string, string>? parameterOverrides,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds = null,
        IReadOnlySet<string>? protectedPersonaIds = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds = null,
        bool isTerminalEntityParam = true,
        int totalNonInfraRouteParams = 1,
        string? routePrefixUpToParam = null)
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

        if (string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(paramName, "apiVersion", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(constraint) &&
             constraint.Contains("apiVersion", StringComparison.OrdinalIgnoreCase)))
        {
            return "1";
        }

        MApiParameterDescriptor? descriptor = endpoint.Transport.Parameters
            .FirstOrDefault(p => string.Equals(p.Name, paramName, StringComparison.OrdinalIgnoreCase));
        string? effectiveTypeHint = !string.IsNullOrWhiteSpace(constraint) ? constraint : descriptor?.TypeName;

        bool explicitGuidType = !string.IsNullOrWhiteSpace(effectiveTypeHint)
            && effectiveTypeHint.Contains("guid", StringComparison.OrdinalIgnoreCase);
        bool explicitIntegerType = !string.IsNullOrWhiteSpace(effectiveTypeHint)
            && (effectiveTypeHint.Contains("int", StringComparison.OrdinalIgnoreCase)
                || effectiveTypeHint.Contains("long", StringComparison.OrdinalIgnoreCase)
                || effectiveTypeHint.Contains("short", StringComparison.OrdinalIgnoreCase)
                || effectiveTypeHint.Contains("byte", StringComparison.OrdinalIgnoreCase));
        bool paramExpectsGuid = explicitGuidType
            || (!explicitIntegerType && IsGuidLikeStringParameterName(paramName));

        string effectiveRouteContext = !string.IsNullOrWhiteSpace(routePrefixUpToParam)
            ? routePrefixUpToParam
            : endpoint.Transport.RouteTemplate;

        bool MatchesExpectedFormat(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return false;
            }

            if (explicitGuidType)
            {
                return Guid.TryParse(candidate, out Guid g) && g != Guid.Empty;
            }

            if (explicitIntegerType)
            {
                return long.TryParse(candidate, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) && n > 0;
            }

            return true;
        }

        bool isExplicitOwnerParam = !string.IsNullOrWhiteSpace(endpoint.EndpointAuth.OwnerRouteParameterName)
            && string.Equals(paramName, endpoint.EndpointAuth.OwnerRouteParameterName, StringComparison.OrdinalIgnoreCase);

        // Workstream A (parent-child multi-segment binding): for a non-terminal parent route parameter
        // (e.g. {workspaceId} in /workspaces/{workspaceId}/versions/{versionId}), resolve against the parent
        // segment's own typed resource ID / harvested field FIRST so child targetEntityId never overwrites parentId.
        if (totalNonInfraRouteParams > 1 && !isTerminalEntityParam && !isExplicitOwnerParam)
        {
            if (TryResolveTypedResourceId(
                    paramName,
                    effectiveRouteContext,
                    options,
                    disposableTargetEntityIds,
                    protectedPersonaIds,
                    out string parentSeededId,
                    discoveredResourceIds)
                && MatchesExpectedFormat(parentSeededId))
            {
                return parentSeededId;
            }

            if (TryResolveHarvestedFieldValue(
                    paramName,
                    effectiveRouteContext,
                    harvestedFieldValues,
                    protectedPersonaIds,
                    out string parentHarvestedVal)
                && MatchesExpectedFormat(parentHarvestedVal))
            {
                return parentHarvestedVal;
            }
        }

        // For non-GUID natural-key route parameters (e.g. {code}, {listKey}, {linerCode}, {vesCd}, {topicName}, {username}),
        // prefer a real harvested natural key matching the parameter name before falling back to a surrogate GUID targetEntityId.
        if (!paramExpectsGuid &&
            TryResolveHarvestedFieldValue(
                paramName,
                effectiveRouteContext,
                harvestedFieldValues,
                protectedPersonaIds,
                out string harvestedNaturalKey) &&
            MatchesExpectedFormat(harvestedNaturalKey))
        {
            return harvestedNaturalKey;
        }

        if (!string.IsNullOrWhiteSpace(targetEntityId))
        {
            if (isExplicitOwnerParam && (!explicitIntegerType || MatchesExpectedFormat(targetEntityId)))
            {
                return targetEntityId;
            }

            if (MatchesExpectedFormat(targetEntityId))
            {
                string ownerParam = endpoint.EndpointAuth.OwnerRouteParameterName ?? "id";
                bool isSingleNonInfraRouteParam = totalNonInfraRouteParams == 1;
                bool targetMatchesParamFormat = paramExpectsGuid || !Guid.TryParse(targetEntityId, out _);
                if (string.Equals(paramName, ownerParam, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(paramName, "id", StringComparison.OrdinalIgnoreCase) ||
                    paramName.EndsWith("Id", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(paramName, "userIdentifier", StringComparison.OrdinalIgnoreCase) ||
                    (isSingleNonInfraRouteParam && targetMatchesParamFormat))
                {
                    return targetEntityId;
                }
            }
        }

        if (TryResolveTypedResourceId(
                paramName,
                effectiveRouteContext,
                options,
                disposableTargetEntityIds,
                protectedPersonaIds,
                out string seededRouteId,
                discoveredResourceIds) &&
            MatchesExpectedFormat(seededRouteId))
        {
            return seededRouteId;
        }

        if (TryResolveHarvestedFieldValue(
                paramName,
                effectiveRouteContext,
                harvestedFieldValues,
                protectedPersonaIds,
                out string harvestedRouteVal) &&
            MatchesExpectedFormat(harvestedRouteVal))
        {
            return harvestedRouteVal;
        }

        // B-5: Honor whitebox/validator constraints extracted for scalar route parameters
        // (e.g. GET /drivers/{customerNo} with 12-digit length, GET /entry-exit-histories/{key} with MaxLength=20)
        // instead of blindly falling back to a 36-char GUID that violates those constraints.
        MFieldConstraintDescriptor? routeFieldConstraint = endpoint.ValidationAndStorage.FieldConstraints
            .FirstOrDefault(c => string.Equals(c.FieldPath, paramName, StringComparison.OrdinalIgnoreCase));
        if (routeFieldConstraint is not null
            && (routeFieldConstraint.DigitsOnly
                || routeFieldConstraint.LettersOnly
                || !string.IsNullOrWhiteSpace(routeFieldConstraint.DateFormat)
                || !string.IsNullOrWhiteSpace(routeFieldConstraint.RegexPattern)
                || routeFieldConstraint.AllowedValues.Count > 0
                || routeFieldConstraint.PositionalCharConstraints is { Count: > 0 }
                || routeFieldConstraint.MaxLength.HasValue
                || routeFieldConstraint.MinLength.HasValue))
        {
            return SynthesizeStringValue(
                paramName,
                routeFieldConstraint,
                disposableTargetEntityIds,
                protectedPersonaIds,
                effectiveRouteContext,
                options,
                harvestedFieldValues,
                discoveredResourceIds,
                endpoint.Transport.HttpMethod,
                depth: 0);
        }

        return SynthesizeScalarString(paramName, constraint ?? descriptor?.TypeName);
    }

    private static bool IsInfrastructureRouteParam(string paramName, string? constraint)
        => string.Equals(paramName, "tenantId", StringComparison.OrdinalIgnoreCase)
            || string.Equals(paramName, "tenant", StringComparison.OrdinalIgnoreCase)
            || string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase)
            || string.Equals(paramName, "apiVersion", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(constraint)
                && constraint.Contains("apiVersion", StringComparison.OrdinalIgnoreCase));

    private static int CountNonInfrastructureRouteParams(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return 0;
        }

        int count = 0;
        foreach (string rawToken in ExtractRouteTokens(routeTemplate))
        {
            string name = ExtractTokenName(rawToken);
            if (!string.Equals(name, "tenantId", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, "tenant", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, "version", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, "apiVersion", StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
        }

        return count;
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
            if (typeOrConstraint.Contains("bool", StringComparison.OrdinalIgnoreCase))
            {
                return "false";
            }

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

        if (IsGuidLikeStringParameterName(paramName))
        {
            return "44444444-4444-4444-4444-444444444444";
        }

        return "seed-1";
    }

    internal static bool IsGuidLikeStringParameterName(string? paramName)
    {
        if (string.IsNullOrWhiteSpace(paramName))
        {
            return false;
        }

        string trimmed = paramName.Trim();
        if (NonGuidScalarParamNames.Contains(trimmed) ||
            ExcludedEntityIdStringPropertyNames.Contains(trimmed))
        {
            return false;
        }

        if (string.Equals(trimmed, "id", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "userIdentifier", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return trimmed.Length > 2 &&
            (trimmed.EndsWith("Id", StringComparison.OrdinalIgnoreCase) ||
             trimmed.EndsWith("_id", StringComparison.OrdinalIgnoreCase) ||
             trimmed.EndsWith("-id", StringComparison.OrdinalIgnoreCase) ||
             trimmed.EndsWith("Guid", StringComparison.OrdinalIgnoreCase) ||
             trimmed.EndsWith("Uuid", StringComparison.OrdinalIgnoreCase) ||
             trimmed.EndsWith("Identifier", StringComparison.OrdinalIgnoreCase));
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
