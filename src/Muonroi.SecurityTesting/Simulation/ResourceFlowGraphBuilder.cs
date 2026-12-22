namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Associates an extracted <see cref="MApiSecurityEndpointNode"/> with its inferred functional
/// <see cref="SecurityEndpointArchetype"/> and normalized resource family metadata.
/// </summary>
/// <param name="Endpoint">The scanned API endpoint node.</param>
/// <param name="Archetype">The functional archetype inferred from verb and route segments.</param>
/// <param name="ResourceFamily">The normalized lowercase root resource family (for example <c>orders</c>).</param>
/// <param name="SingularResourceName">The singularized lowercase resource name (for example <c>order</c>).</param>
public sealed record ClassifiedEndpointNode(
    MApiSecurityEndpointNode Endpoint,
    SecurityEndpointArchetype Archetype,
    string ResourceFamily,
    string SingularResourceName);

/// <summary>
/// Groups all endpoints sharing the same normalized root resource family (for example <c>orders</c>).
/// </summary>
public sealed class ResourceFamilyGroup
{
    /// <summary>Gets the normalized lowercase root resource family name.</summary>
    public required string ResourceFamily { get; init; }

    /// <summary>Gets the singularized lowercase resource name used for FK-less cross-resource matching.</summary>
    public required string SingularName { get; init; }

    /// <summary>Gets all classified endpoints belonging to this resource family.</summary>
    public IReadOnlyList<ClassifiedEndpointNode> Endpoints { get; init; } = [];

    /// <summary>Gets <see cref="SecurityEndpointArchetype.Producer"/> endpoints in this family.</summary>
    public IReadOnlyList<ClassifiedEndpointNode> Producers { get; init; } = [];

    /// <summary>Gets <see cref="SecurityEndpointArchetype.Reader"/> endpoints in this family.</summary>
    public IReadOnlyList<ClassifiedEndpointNode> Readers { get; init; } = [];

    /// <summary>Gets <see cref="SecurityEndpointArchetype.Mutator"/> endpoints in this family.</summary>
    public IReadOnlyList<ClassifiedEndpointNode> Mutators { get; init; } = [];

    /// <summary>Gets <see cref="SecurityEndpointArchetype.Transition"/> endpoints in this family.</summary>
    public IReadOnlyList<ClassifiedEndpointNode> Transitions { get; init; } = [];

    /// <summary>Gets <see cref="SecurityEndpointArchetype.Deleter"/> endpoints in this family.</summary>
    public IReadOnlyList<ClassifiedEndpointNode> Deleters { get; init; } = [];

    /// <summary>Gets <see cref="SecurityEndpointArchetype.ConsumerExporter"/> endpoints in this family.</summary>
    public IReadOnlyList<ClassifiedEndpointNode> ConsumerExporters { get; init; } = [];

    /// <summary>Gets <see cref="SecurityEndpointArchetype.PrivilegeSession"/> endpoints in this family.</summary>
    public IReadOnlyList<ClassifiedEndpointNode> PrivilegeSessions { get; init; } = [];
}

/// <summary>
/// Directed dependency edge from a producer endpoint's response identifier to a downstream consumer endpoint's
/// route, query, or JSON body reference field (inferred without relational foreign keys or configured explicitly).
/// </summary>
/// <param name="Producer">The upstream endpoint producing a resource identifier.</param>
/// <param name="ProducerJsonProperty">JSON property name extracted from the producer's 2xx response (for example <c>id</c>).</param>
/// <param name="Consumer">The downstream endpoint referencing the produced resource identifier.</param>
/// <param name="ConsumerParameterOrProperty">The target parameter or JSON property name on the consumer (for example <c>orderId</c>).</param>
/// <param name="TargetBindingSource">Where the reference binds on the consumer (<c>Body</c>, <c>Query</c>, or <c>Route</c>).</param>
/// <param name="IsExplicit">Whether this link came from an explicit <see cref="SecurityResourceFlowLink"/> option entry.</param>
public sealed record InferredResourceLink(
    ClassifiedEndpointNode Producer,
    string ProducerJsonProperty,
    ClassifiedEndpointNode Consumer,
    string ConsumerParameterOrProperty,
    string TargetBindingSource,
    bool IsExplicit);

/// <summary>
/// FK-less API resource dependency graph constructed by <see cref="ResourceFlowGraphBuilder"/>.
/// </summary>
public sealed class ResourceFlowGraph
{
    /// <summary>Gets all classified endpoint nodes in deterministic order.</summary>
    public IReadOnlyList<ClassifiedEndpointNode> Nodes { get; init; } = [];

    /// <summary>Gets all resource families indexed case-insensitively by normalized family name.</summary>
    public IReadOnlyDictionary<string, ResourceFamilyGroup> Families { get; init; } =
        new Dictionary<string, ResourceFamilyGroup>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets inferred and explicit cross-resource producer-to-consumer links.</summary>
    public IReadOnlyList<InferredResourceLink> CrossResourceLinks { get; init; } = [];

    /// <summary>Gets all endpoints classified as <see cref="SecurityEndpointArchetype.Producer"/>.</summary>
    public IReadOnlyList<ClassifiedEndpointNode> Producers { get; init; } = [];

    /// <summary>Gets all endpoints classified as <see cref="SecurityEndpointArchetype.Mutator"/>.</summary>
    public IReadOnlyList<ClassifiedEndpointNode> Mutators { get; init; } = [];

    /// <summary>Gets all endpoints classified as <see cref="SecurityEndpointArchetype.ConsumerExporter"/>.</summary>
    public IReadOnlyList<ClassifiedEndpointNode> ConsumerExporters { get; init; } = [];
}

/// <summary>
/// Thread-safe value pool storing resource identifiers (<c>id</c>, <c>entityId</c>, <c>*Id</c>, <c>code</c>)
/// harvested from HTTP <c>2xx</c> JSON responses, indexed by resource family and owner persona.
/// </summary>
/// <param name="logger">Optional structured logger used for debug diagnostics.</param>
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0001",
    Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0003",
    Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class ResourceValuePool(ILogger? logger = null)
{
    private static readonly HashSet<string> AmbientIdentifierProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "tenantId",
        "creatorUserId",
        "lastModifierUserId",
        "deleterUserId",
        "ownerId",
        "correlationId",
        "traceId",
        "requestId"
    };

    private static readonly string[] EnvelopeWrapperProperties =
    [
        "data",
        "result",
        "value",
        "item",
        "payload",
        "entity"
    ];

    private readonly object _sync = new();
    private readonly Dictionary<(string ResourceFamily, SecurityPersonaDescriptor Persona), List<PooledResourceValue>> _byFamilyAndPersona = [];
    private readonly Dictionary<string, List<PooledResourceValue>> _byFamily = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Records a captured resource identifier into the pool for <paramref name="resourceFamily"/> and <paramref name="ownerPersona"/>.
    /// </summary>
    /// <param name="resourceFamily">Normalized resource family name (for example <c>orders</c>).</param>
    /// <param name="ownerPersona">Security persona that created or owns the resource.</param>
    /// <param name="propertyName">JSON property name where the identifier originated (for example <c>id</c>).</param>
    /// <param name="value">Captured identifier string.</param>
    public void RecordValue(
        string resourceFamily,
        SecurityPersonaDescriptor ownerPersona,
        string propertyName,
        string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceFamily);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        string normalizedFamily = resourceFamily.Trim().ToLowerInvariant();
        string normalizedValue = value.Trim();
        PooledResourceValue entry = new(propertyName.Trim(), normalizedValue, ownerPersona);

        lock (_sync)
        {
            (string, SecurityPersonaDescriptor) compositeKey = (normalizedFamily, ownerPersona);
            if (!_byFamilyAndPersona.TryGetValue(compositeKey, out List<PooledResourceValue>? personaList))
            {
                personaList = [];
                _byFamilyAndPersona[compositeKey] = personaList;
            }

            personaList.Add(entry);

            if (!_byFamily.TryGetValue(normalizedFamily, out List<PooledResourceValue>? familyList))
            {
                familyList = [];
                _byFamily[normalizedFamily] = familyList;
            }

            familyList.Add(entry);
        }
    }

    /// <summary>
    /// Extracts resource identifier candidates (<c>id</c>, <c>entityId</c>, <c>*Id</c>, <c>code</c>) from a JSON
    /// <c>2xx</c> response body and records them into the pool.
    /// </summary>
    /// <param name="resourceFamily">Normalized resource family name.</param>
    /// <param name="ownerPersona">Security persona that issued the request.</param>
    /// <param name="responseBody">Raw response text returned by the endpoint.</param>
    /// <param name="preferredProperty">Optional explicit property name prioritized ahead of default <c>id</c> heuristics.</param>
    /// <returns>
    /// The primary extracted identifier if found, or <see langword="null"/> when no identifier could be harvested.
    /// </returns>
    public string? ExtractAndRecordFromJson(
        string resourceFamily,
        SecurityPersonaDescriptor ownerPersona,
        string? responseBody,
        string? preferredProperty = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceFamily);
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        string trimmed = responseBody.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('"') && !char.IsDigit(trimmed[0]))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement root = doc.RootElement;

            if (root.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            {
                string? scalar = ConvertScalarToString(root);
                if (!string.IsNullOrWhiteSpace(scalar))
                {
                    RecordValue(resourceFamily, ownerPersona, preferredProperty ?? "id", scalar);
                    return scalar;
                }

                return null;
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            List<(string PropertyName, string Value, int Priority)> candidates = [];
            string singular = ResourceFlowGraphBuilder.SingularizeResourceName(resourceFamily);
            CollectIdentifierCandidates(root, singular, preferredProperty, depth: 0, candidates);

            if (candidates.Count == 0)
            {
                return null;
            }

            List<(string PropertyName, string Value, int Priority)> ordered = candidates
                .OrderBy(static c => c.Priority)
                .ToList();

            HashSet<string> recordedPairs = new(StringComparer.OrdinalIgnoreCase);
            foreach ((string propName, string val, int _) in ordered)
            {
                string pairKey = $"{propName}={val}";
                if (recordedPairs.Add(pairKey))
                {
                    RecordValue(resourceFamily, ownerPersona, propName, val);
                }
            }

            return ordered[0].Value;
        }
        catch (JsonException ex)
        {
            // Expected when an endpoint returns non-JSON text; log at Debug level and skip ID extraction.
            (logger ?? NullLogger.Instance).LogDebug(
                ex,
                "[ResourceValuePool] Skipping non-JSON response while extracting identifier for resource family '{ResourceFamily}' ({Persona}): {Message}",
                resourceFamily,
                ownerPersona,
                ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Returns the most recently recorded identifier for <paramref name="resourceFamily"/>,
    /// optionally scoped to <paramref name="ownerPersona"/> and/or a specific <paramref name="propertyName"/>.
    /// </summary>
    /// <param name="resourceFamily">Normalized resource family name.</param>
    /// <param name="ownerPersona">Optional owner persona filter.</param>
    /// <param name="propertyName">Optional JSON property name filter.</param>
    /// <returns>The latest matching identifier, or <see langword="null"/> if none exists.</returns>
    public string? GetLatestId(
        string resourceFamily,
        SecurityPersonaDescriptor? ownerPersona = null,
        string? propertyName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceFamily);
        string normalizedFamily = resourceFamily.Trim().ToLowerInvariant();

        lock (_sync)
        {
            List<PooledResourceValue>? source;
            if (ownerPersona.HasValue)
            {
                _byFamilyAndPersona.TryGetValue((normalizedFamily, ownerPersona.Value), out source);
            }
            else
            {
                _byFamily.TryGetValue(normalizedFamily, out source);
            }

            if (source is null || source.Count == 0)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(propertyName))
            {
                for (int i = source.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(source[i].PropertyName, propertyName, StringComparison.OrdinalIgnoreCase))
                    {
                        return source[i].Value;
                    }
                }
            }

            return source[^1].Value;
        }
    }

    /// <summary>
    /// Returns all distinct recorded identifiers for <paramref name="resourceFamily"/>,
    /// optionally scoped to <paramref name="ownerPersona"/>.
    /// </summary>
    /// <param name="resourceFamily">Normalized resource family name.</param>
    /// <param name="ownerPersona">Optional owner persona filter.</param>
    /// <returns>Ordered distinct identifier values.</returns>
    public IReadOnlyList<string> GetAllIds(
        string resourceFamily,
        SecurityPersonaDescriptor? ownerPersona = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceFamily);
        string normalizedFamily = resourceFamily.Trim().ToLowerInvariant();

        lock (_sync)
        {
            List<PooledResourceValue>? source;
            if (ownerPersona.HasValue)
            {
                _byFamilyAndPersona.TryGetValue((normalizedFamily, ownerPersona.Value), out source);
            }
            else
            {
                _byFamily.TryGetValue(normalizedFamily, out source);
            }

            if (source is null || source.Count == 0)
            {
                return [];
            }

            return source
                .Select(static item => item.Value)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
    }

    /// <summary>
    /// Returns a point-in-time snapshot of all pooled identifiers grouped by resource family.
    /// </summary>
    /// <returns>Dictionary mapping each resource family to its distinct captured identifiers.</returns>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> SnapshotByResourceFamily()
    {
        lock (_sync)
        {
            Dictionary<string, IReadOnlyList<string>> snapshot = new(StringComparer.OrdinalIgnoreCase);
            foreach ((string family, List<PooledResourceValue> entries) in _byFamily)
            {
                snapshot[family] = entries
                    .Select(static e => e.Value)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }

            return snapshot;
        }
    }

    private static void CollectIdentifierCandidates(
        JsonElement obj,
        string singularResourceName,
        string? preferredProperty,
        int depth,
        List<(string PropertyName, string Value, int Priority)> candidates)
    {
        if (depth > 2 || obj.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        string ownResourceIdName = $"{singularResourceName}Id";
        string ownResourceSnakeIdName = $"{singularResourceName}_id";
        int depthOffset = depth * 10;

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            {
                string? scalar = ConvertScalarToString(prop.Value);
                if (string.IsNullOrWhiteSpace(scalar))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(preferredProperty)
                    && string.Equals(prop.Name, preferredProperty, StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((prop.Name, scalar, 0 + depthOffset));
                    continue;
                }

                if (string.Equals(prop.Name, "id", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((prop.Name, scalar, 1 + depthOffset));
                }
                else if (string.Equals(prop.Name, ownResourceIdName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, ownResourceSnakeIdName, StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((prop.Name, scalar, 2 + depthOffset));
                }
                else if (string.Equals(prop.Name, "entityId", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((prop.Name, scalar, 3 + depthOffset));
                }
                else if ((prop.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.EndsWith("_id", StringComparison.OrdinalIgnoreCase))
                    && !AmbientIdentifierProperties.Contains(prop.Name))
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
            else if (prop.Value.ValueKind == JsonValueKind.Object
                && EnvelopeWrapperProperties.Contains(prop.Name, StringComparer.OrdinalIgnoreCase))
            {
                CollectIdentifierCandidates(prop.Value, singularResourceName, preferredProperty, depth + 1, candidates);
            }
        }
    }

    private static string? ConvertScalarToString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            _ => null
        };
    }

    private sealed record PooledResourceValue(
        string PropertyName,
        string Value,
        SecurityPersonaDescriptor OwnerPersona);
}

/// <summary>
/// Classifies scanned <see cref="MApiSecurityEndpointNode"/> instances into functional
/// <see cref="SecurityEndpointArchetype"/> categories and constructs an FK-less
/// <see cref="ResourceFlowGraph"/> connecting producers, transitions, mutators, deleters,
/// and cross-resource consumers.
/// </summary>
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0001",
    Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public sealed class ResourceFlowGraphBuilder
{
    private static readonly Regex VersionSegmentRegex = new(
        @"^v\d+(?:\.\d+)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> SkippedPrefixSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "api",
        "odata",
        "rest"
    };

    private static readonly HashSet<string> TransitionSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "approve",
        "reject",
        "cancel",
        "refund",
        "finalize",
        "complete",
        "lock",
        "pay",
        "close",
        "publish",
        "submit",
        "settle"
    };

    private static readonly HashSet<string> ConsumerExporterSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "report",
        "reports",
        "pdf",
        "export",
        "exports",
        "render",
        "summary",
        "summaries",
        "audit",
        "audits",
        "print",
        "preview",
        "search",
        "document",
        "documents",
        "digest",
        "digests"
    };

    private static readonly HashSet<string> PrivilegeSessionSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "login",
        "logout",
        "token",
        "tokens",
        "revoke",
        "role",
        "roles",
        "permission",
        "permissions",
        "impersonate",
        "session",
        "sessions",
        "auth"
    };

    private static readonly HashSet<string> DeleterSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "archive",
        "delete",
        "remove"
    };

    private static readonly HashSet<string> RpcPasswordSessionTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "password",
        "turnstile",
        "pow",
        "sso",
        "otp",
        "twofactor",
        "2fa"
    };

    /// <summary>
    /// Classifies an API endpoint into its <see cref="SecurityEndpointArchetype"/> using HTTP verb,
    /// normalized route segments (including hyphenated/underscored RPC tokens), controller action name,
    /// and request DTO naming conventions.
    /// </summary>
    /// <param name="endpoint">The endpoint node to classify.</param>
    /// <returns>The inferred <see cref="SecurityEndpointArchetype"/>.</returns>
    public SecurityEndpointArchetype ClassifyArchetype(MApiSecurityEndpointNode endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        string verb = (endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();
        IReadOnlyList<string> literalSegments = ExtractLiteralSegments(endpoint.Transport.RouteTemplate);
        IReadOnlyList<string> routeTokens = ExpandCompoundTokens(literalSegments);
        string actionName = endpoint.Transport.ActionMethodName ?? string.Empty;
        string bodyTypeShortName = ExtractShortTypeName(endpoint.Transport.RequestBodyTypeName);

        bool isWriteVerb = verb is "POST" or "PUT" or "PATCH";

        if (literalSegments.Any(static s => PrivilegeSessionSegments.Contains(s))
            || routeTokens.Any(static t => PrivilegeSessionSegments.Contains(t) || RpcPasswordSessionTokens.Contains(t)))
        {
            return SecurityEndpointArchetype.PrivilegeSession;
        }

        if (verb == "DELETE"
            || (isWriteVerb && (literalSegments.Any(static s => DeleterSegments.Contains(s))
                || routeTokens.Any(static t => DeleterSegments.Contains(t))
                || StartsWithToken(actionName, "Delete")
                || StartsWithToken(actionName, "Remove")
                || StartsWithToken(bodyTypeShortName, "Delete")
                || StartsWithToken(bodyTypeShortName, "Remove"))))
        {
            return SecurityEndpointArchetype.Deleter;
        }

        if (isWriteVerb && (literalSegments.Any(static s => TransitionSegments.Contains(s))
            || routeTokens.Any(static t => TransitionSegments.Contains(t))
            || StartsWithAnyToken(actionName, TransitionSegments)
            || StartsWithAnyToken(bodyTypeShortName, TransitionSegments)))
        {
            return SecurityEndpointArchetype.Transition;
        }

        if (literalSegments.Any(static s => ConsumerExporterSegments.Contains(s))
            || routeTokens.Any(static t => ConsumerExporterSegments.Contains(t) || string.Equals(t, "download", StringComparison.OrdinalIgnoreCase))
            || StartsWithToken(actionName, "Export")
            || StartsWithToken(actionName, "Download")
            || StartsWithToken(actionName, "Render"))
        {
            return SecurityEndpointArchetype.ConsumerExporter;
        }

        if (verb is "PUT" or "PATCH")
        {
            return SecurityEndpointArchetype.Mutator;
        }

        if (verb == "POST")
        {
            return SecurityEndpointArchetype.Producer;
        }

        return SecurityEndpointArchetype.Reader;
    }

    private static IReadOnlyList<string> ExpandCompoundTokens(IReadOnlyList<string> segments)
    {
        List<string> tokens = [];
        foreach (string seg in segments)
        {
            foreach (string part in seg.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries))
            {
                tokens.Add(part);
            }
        }

        return tokens;
    }

    private static string ExtractShortTypeName(string? fullTypeName)
    {
        if (string.IsNullOrWhiteSpace(fullTypeName))
        {
            return string.Empty;
        }

        int dot = fullTypeName.LastIndexOf('.');
        return dot >= 0 && dot + 1 < fullTypeName.Length ? fullTypeName[(dot + 1)..] : fullTypeName;
    }

    private static bool StartsWithToken(string identifier, string prefix)
        => !string.IsNullOrEmpty(identifier)
            && identifier.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && (identifier.Length == prefix.Length || !char.IsLower(identifier[prefix.Length]));

    private static bool StartsWithAnyToken(string identifier, HashSet<string> prefixes)
    {
        if (string.IsNullOrEmpty(identifier))
        {
            return false;
        }

        foreach (string prefix in prefixes)
        {
            if (StartsWithToken(identifier, prefix))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Extracts the normalized lowercase root resource family name from a route template
    /// (for example <c>/api/v1/orders/{id}/approve</c> resolves to <c>orders</c>).
    /// </summary>
    private static readonly HashSet<string> ModuleAreaPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "crm",
        "llm",
        "admin",
        "internal",
        "public",
        "external",
        "management",
        "portal",
        "system",
        "v1",
        "v2",
        "v3"
    };

    /// <summary>
    /// Extracts the normalized lowercase resource family name from an endpoint route template.
    /// Skips API-version tokens (including <c>v{version:apiVersion}</c>) and combines area prefixes
    /// (such as <c>crm</c>/<c>llm</c>) with their domain resource noun so distinct entities never
    /// collide inside the same <see cref="ResourceFamilyGroup"/>.
    /// </summary>
    /// <param name="routeTemplate">The endpoint route template.</param>
    /// <returns>The normalized lowercase root resource family name.</returns>
    public string ExtractResourceFamily(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return "root";
        }

        string[] rawSegments = routeTemplate.Split('/', StringSplitOptions.RemoveEmptyEntries);
        List<string> staticSegments = [];
        foreach (string raw in rawSegments)
        {
            string segment = raw.Trim();
            if (segment.Length == 0
                || segment.StartsWith('{')
                || segment.Contains('{', StringComparison.Ordinal))
            {
                continue;
            }

            if (SkippedPrefixSegments.Contains(segment) || VersionSegmentRegex.IsMatch(segment))
            {
                continue;
            }

            staticSegments.Add(segment.ToLowerInvariant());
        }

        if (staticSegments.Count == 0)
        {
            return "root";
        }

        if (staticSegments.Count >= 2 && ModuleAreaPrefixes.Contains(staticSegments[0]))
        {
            return $"{staticSegments[0]}/{staticSegments[1]}";
        }

        return staticSegments[0];
    }

    /// <summary>
    /// Singularizes a normalized plural resource family name for FK-less cross-resource identifier matching
    /// (for example <c>orders</c> -&gt; <c>order</c>, <c>companies</c> -&gt; <c>company</c>).
    /// </summary>
    /// <param name="resourceFamily">Normalized resource family name.</param>
    /// <returns>The singularized lowercase resource name.</returns>
    public static string SingularizeResourceName(string? resourceFamily)
    {
        if (string.IsNullOrWhiteSpace(resourceFamily))
        {
            return "resource";
        }

        string lower = resourceFamily.Trim().ToLowerInvariant();
        if (lower.Length <= 2)
        {
            return lower;
        }

        if (lower.EndsWith("ies", StringComparison.Ordinal) && lower.Length > 3)
        {
            return string.Concat(lower.AsSpan(0, lower.Length - 3), "y");
        }

        if (lower.EndsWith("sses", StringComparison.Ordinal)
            || lower.EndsWith("shes", StringComparison.Ordinal)
            || lower.EndsWith("ches", StringComparison.Ordinal)
            || lower.EndsWith("xes", StringComparison.Ordinal)
            || lower.EndsWith("zes", StringComparison.Ordinal))
        {
            return lower[..^2];
        }

        if (lower.EndsWith("statuses", StringComparison.Ordinal))
        {
            return lower[..^2];
        }

        if (lower.EndsWith('s')
            && !lower.EndsWith("ss", StringComparison.Ordinal)
            && !lower.EndsWith("us", StringComparison.Ordinal)
            && !lower.EndsWith("is", StringComparison.Ordinal))
        {
            return lower[..^1];
        }

        return lower;
    }

    /// <summary>
    /// Builds the complete FK-less <see cref="ResourceFlowGraph"/> from <paramref name="graph"/>
    /// and any optional explicit <see cref="SecurityResourceFlowLink"/> hints.
    /// </summary>
    /// <param name="graph">The scanned five-layer API security graph.</param>
    /// <param name="explicitLinks">Optional explicit producer-to-consumer resource links.</param>
    /// <returns>The constructed <see cref="ResourceFlowGraph"/>.</returns>
    public ResourceFlowGraph Build(
        MApiSecurityGraph graph,
        IEnumerable<SecurityResourceFlowLink>? explicitLinks = null)
    {
        ArgumentNullException.ThrowIfNull(graph);

        List<ClassifiedEndpointNode> classifiedNodes = [];
        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            SecurityEndpointArchetype archetype = ClassifyArchetype(endpoint);
            string family = ExtractResourceFamily(endpoint.Transport.RouteTemplate);
            string singular = SingularizeResourceName(family);
            classifiedNodes.Add(new ClassifiedEndpointNode(endpoint, archetype, family, singular));
        }

        Dictionary<string, ResourceFamilyGroup> families = new(StringComparer.OrdinalIgnoreCase);
        foreach (IGrouping<string, ClassifiedEndpointNode> group in classifiedNodes.GroupBy(static n => n.ResourceFamily, StringComparer.OrdinalIgnoreCase))
        {
            List<ClassifiedEndpointNode> members = [.. group];
            string familyKey = group.Key.ToLowerInvariant();
            families[familyKey] = new ResourceFamilyGroup
            {
                ResourceFamily = familyKey,
                SingularName = SingularizeResourceName(familyKey),
                Endpoints = members,
                Producers = members.Where(static m => m.Archetype == SecurityEndpointArchetype.Producer).ToList(),
                Readers = members.Where(static m => m.Archetype == SecurityEndpointArchetype.Reader).ToList(),
                Mutators = members.Where(static m => m.Archetype == SecurityEndpointArchetype.Mutator).ToList(),
                Transitions = members.Where(static m => m.Archetype == SecurityEndpointArchetype.Transition).ToList(),
                Deleters = members.Where(static m => m.Archetype == SecurityEndpointArchetype.Deleter).ToList(),
                ConsumerExporters = members.Where(static m => m.Archetype == SecurityEndpointArchetype.ConsumerExporter).ToList(),
                PrivilegeSessions = members.Where(static m => m.Archetype == SecurityEndpointArchetype.PrivilegeSession).ToList()
            };
        }

        List<InferredResourceLink> links = [];
        HashSet<string> dedupKeys = new(StringComparer.OrdinalIgnoreCase);

        void AddLinkIfUnique(InferredResourceLink link)
        {
            string key = string.Create(
                CultureInfo.InvariantCulture,
                $"{link.Producer.Endpoint.EndpointId}|{link.ProducerJsonProperty}|{link.Consumer.Endpoint.EndpointId}|{link.ConsumerParameterOrProperty}");
            if (dedupKeys.Add(key))
            {
                links.Add(link);
            }
        }

        // 1. Explicit resource links take highest priority.
        if (explicitLinks is not null)
        {
            Dictionary<string, ClassifiedEndpointNode> nodesByEndpointId = classifiedNodes
                .GroupBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (SecurityResourceFlowLink explicitLink in explicitLinks)
            {
                if (explicitLink is null
                    || string.IsNullOrWhiteSpace(explicitLink.ProducerEndpointId)
                    || string.IsNullOrWhiteSpace(explicitLink.ConsumerEndpointId)
                    || string.IsNullOrWhiteSpace(explicitLink.ConsumerParameterOrProperty))
                {
                    continue;
                }

                if (!nodesByEndpointId.TryGetValue(explicitLink.ProducerEndpointId, out ClassifiedEndpointNode? producerNode)
                    || !nodesByEndpointId.TryGetValue(explicitLink.ConsumerEndpointId, out ClassifiedEndpointNode? consumerNode))
                {
                    continue;
                }

                string bindingSource = ResolveBindingSource(consumerNode.Endpoint, explicitLink.ConsumerParameterOrProperty);
                string producerProp = string.IsNullOrWhiteSpace(explicitLink.ProducerJsonProperty)
                    ? "id"
                    : explicitLink.ProducerJsonProperty;

                AddLinkIfUnique(new InferredResourceLink(
                    producerNode,
                    producerProp,
                    consumerNode,
                    explicitLink.ConsumerParameterOrProperty,
                    bindingSource,
                    IsExplicit: true));
            }
        }

        // 2. FK-less heuristic inference: match producer singular resource name (e.g. order -> orderId)
        // against cross-resource consumer route/query/body parameters and DTO field constraints.
        List<ClassifiedEndpointNode> producers = classifiedNodes
            .Where(static n => n.Archetype == SecurityEndpointArchetype.Producer)
            .ToList();

        foreach (ClassifiedEndpointNode producer in producers)
        {
            if (string.Equals(producer.ResourceFamily, "root", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            HashSet<string> candidateFkNames = BuildForeignReferenceNames(producer.SingularResourceName);

            foreach (ClassifiedEndpointNode consumer in classifiedNodes)
            {
                if (string.Equals(consumer.ResourceFamily, producer.ResourceFamily, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (consumer.Archetype == SecurityEndpointArchetype.PrivilegeSession)
                {
                    continue;
                }

                foreach ((string fieldName, string bindingSource) in FindMatchingConsumerReferences(consumer.Endpoint, candidateFkNames))
                {
                    AddLinkIfUnique(new InferredResourceLink(
                        producer,
                        "id",
                        consumer,
                        fieldName,
                        bindingSource,
                        IsExplicit: false));
                }
            }
        }

        return new ResourceFlowGraph
        {
            Nodes = classifiedNodes,
            Families = families,
            CrossResourceLinks = links,
            Producers = producers,
            Mutators = classifiedNodes.Where(static n => n.Archetype == SecurityEndpointArchetype.Mutator).ToList(),
            ConsumerExporters = classifiedNodes.Where(static n => n.Archetype == SecurityEndpointArchetype.ConsumerExporter).ToList()
        };
    }

    private static IReadOnlyList<string> ExtractLiteralSegments(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return [];
        }

        List<string> result = [];
        foreach (string raw in routeTemplate.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            string segment = raw.Trim();
            if (segment.Length == 0 || segment.StartsWith('{'))
            {
                continue;
            }

            result.Add(segment.ToLowerInvariant());
        }

        return result;
    }

    private static HashSet<string> BuildForeignReferenceNames(string singularResourceName)
    {
        return new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"{singularResourceName}Id",
            $"{singularResourceName}_id",
            $"{singularResourceName}Guid",
            $"{singularResourceName}Uuid"
        };
    }

    private static IReadOnlyList<(string FieldName, string BindingSource)> FindMatchingConsumerReferences(
        MApiSecurityEndpointNode consumer,
        HashSet<string> candidateFkNames)
    {
        List<(string FieldName, string BindingSource)> matches = [];
        HashSet<string> seenNames = new(StringComparer.OrdinalIgnoreCase);

        foreach (MApiParameterDescriptor parameter in consumer.Transport.Parameters)
        {
            if (string.Equals(parameter.Source, "Services", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parameter.Source, "Header", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (candidateFkNames.Contains(parameter.Name) && seenNames.Add(parameter.Name))
            {
                string source = NormalizeBindingSource(parameter.Source);
                matches.Add((parameter.Name, source));
            }
        }

        foreach (MFieldConstraintDescriptor field in consumer.ValidationAndStorage.FieldConstraints)
        {
            string leaf = ExtractLeafName(field.FieldPath);
            if (candidateFkNames.Contains(leaf) && seenNames.Add(field.FieldPath))
            {
                string source = ResolveBindingSource(consumer, field.FieldPath);
                matches.Add((field.FieldPath, source));
            }
        }

        foreach (MDbColumnConstraintDescriptor col in consumer.ValidationAndStorage.DbColumnConstraints)
        {
            if ((candidateFkNames.Contains(col.PropertyName) || candidateFkNames.Contains(col.ColumnName))
                && seenNames.Add(col.PropertyName))
            {
                matches.Add((col.PropertyName, "Body"));
            }
        }

        return matches;
    }

    private static string ResolveBindingSource(MApiSecurityEndpointNode endpoint, string parameterOrProperty)
    {
        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            if (string.Equals(param.Name, parameterOrProperty, StringComparison.OrdinalIgnoreCase))
            {
                return NormalizeBindingSource(param.Source);
            }
        }

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate)
            && endpoint.Transport.RouteTemplate.Contains("{" + parameterOrProperty, StringComparison.OrdinalIgnoreCase))
        {
            return "Route";
        }

        return string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName) ? "Query" : "Body";
    }

    private static string NormalizeBindingSource(string? source)
    {
        if (string.Equals(source, "Route", StringComparison.OrdinalIgnoreCase))
        {
            return "Route";
        }

        if (string.Equals(source, "Query", StringComparison.OrdinalIgnoreCase))
        {
            return "Query";
        }

        return "Body";
    }

    private static string ExtractLeafName(string fieldPath)
    {
        int dotIndex = fieldPath.LastIndexOf('.');
        return dotIndex >= 0 && dotIndex + 1 < fieldPath.Length
            ? fieldPath[(dotIndex + 1)..]
            : fieldPath;
    }
}
