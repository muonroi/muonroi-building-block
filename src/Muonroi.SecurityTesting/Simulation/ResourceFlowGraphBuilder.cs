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
/// <param name="TargetBindingSource">Where the reference binds on the consumer (<c>Body</c>, <c>Query</c>, <c>Route</c>, or <c>SqlTable</c>).</param>
/// <param name="IsExplicit">Whether this link came from an explicit <see cref="SecurityResourceFlowLink"/> option entry.</param>
/// <param name="EdgeSource">Origin of the dependency edge (<c>Explicit</c>, <c>Name</c>, <c>Sql</c>, or <c>Runtime</c>).</param>
public sealed record InferredResourceLink(
    ClassifiedEndpointNode Producer,
    string ProducerJsonProperty,
    ClassifiedEndpointNode Consumer,
    string ConsumerParameterOrProperty,
    string TargetBindingSource,
    bool IsExplicit,
    string EdgeSource = "Name");

/// <summary>
/// FK-less API resource dependency graph constructed by <see cref="ResourceFlowGraphBuilder"/>.
/// </summary>
public sealed class ResourceFlowGraph
{
    private readonly object _runtimeEdgeSync = new();
    private readonly List<InferredResourceLink> _runtimeLinks = [];
    private readonly HashSet<string> _runtimeLinkKeys = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, int> _edgesBySource = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Explicit"] = 0,
        ["Name"] = 0,
        ["Sql"] = 0,
        ["Runtime"] = 0
    };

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

    /// <summary>Gets all endpoints classified as privilege/role/permission grant or assignment endpoints.</summary>
    public IReadOnlyList<ClassifiedEndpointNode> PrivilegeGrants { get; init; } = [];

    /// <summary>Gets the count of resource-flow edges grouped by source (<c>Explicit</c>, <c>Name</c>, <c>Sql</c>, <c>Runtime</c>).</summary>
    public IReadOnlyDictionary<string, int> EdgesBySource
    {
        get
        {
            lock (_runtimeEdgeSync)
            {
                return new Dictionary<string, int>(_edgesBySource, StringComparer.OrdinalIgnoreCase);
            }
        }
        init
        {
            lock (_runtimeEdgeSync)
            {
                _edgesBySource = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Explicit"] = 0,
                    ["Name"] = 0,
                    ["Sql"] = 0,
                    ["Runtime"] = 0
                };

                if (value is not null)
                {
                    foreach ((string k, int v) in value)
                    {
                        _edgesBySource[k] = v;
                    }
                }
            }
        }
    }

    /// <summary>Gets dynamically discovered runtime edges recorded during simulation execution.</summary>
    public IReadOnlyList<InferredResourceLink> RuntimeLinks
    {
        get
        {
            lock (_runtimeEdgeSync)
            {
                return [.. _runtimeLinks];
            }
        }
    }

    /// <summary>
    /// Records a dynamically discovered <c>Runtime</c> resource dependency edge observed during live simulation.
    /// </summary>
    /// <returns><see langword="true"/> when a new unique runtime edge was added; otherwise <see langword="false"/>.</returns>
    public bool RecordRuntimeEdge(
        ClassifiedEndpointNode producer,
        string producerJsonProperty,
        ClassifiedEndpointNode consumer,
        string consumerParameterOrProperty,
        string targetBindingSource = "Route")
    {
        ArgumentNullException.ThrowIfNull(producer);
        ArgumentNullException.ThrowIfNull(consumer);
        if (string.IsNullOrWhiteSpace(consumerParameterOrProperty))
        {
            return false;
        }

        string prop = string.IsNullOrWhiteSpace(producerJsonProperty) ? "id" : producerJsonProperty.Trim();
        string key = string.Create(
            CultureInfo.InvariantCulture,
            $"{producer.Endpoint.EndpointId}|{prop}|{consumer.Endpoint.EndpointId}|{consumerParameterOrProperty.Trim()}|Runtime");

        lock (_runtimeEdgeSync)
        {
            if (!_runtimeLinkKeys.Add(key))
            {
                return false;
            }

            _runtimeLinks.Add(new InferredResourceLink(
                producer,
                prop,
                consumer,
                consumerParameterOrProperty.Trim(),
                targetBindingSource,
                IsExplicit: false,
                EdgeSource: "Runtime"));
            _edgesBySource["Runtime"] = _edgesBySource.GetValueOrDefault("Runtime") + 1;
            return true;
        }
    }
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
    private readonly object _sync = new();
    private readonly Dictionary<(string ResourceFamily, SecurityPersonaDescriptor Persona), List<PooledResourceValue>> _byFamilyAndPersona = [];
    private readonly Dictionary<string, List<PooledResourceValue>> _byFamily = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Records a captured resource identifier into the pool for <paramref name="resourceFamily"/> and <paramref name="ownerPersona"/>.
    /// </summary>
    /// <param name="resourceFamily">Normalized resource family name (for example <c>orders</c>).</param>
    /// <param name="ownerPersona">Security persona that created or observed the resource.</param>
    /// <param name="propertyName">JSON property name where the identifier originated (for example <c>id</c>).</param>
    /// <param name="value">Captured identifier string.</param>
    /// <param name="isCreatedOrSeeded">
    /// <see langword="true"/> when the identifier was created by <paramref name="ownerPersona"/> via a create endpoint
    /// or explicitly declared as a seeded owner resource; <see langword="false"/> for identifiers merely observed in read responses.
    /// </param>
    public void RecordValue(
        string resourceFamily,
        SecurityPersonaDescriptor ownerPersona,
        string propertyName,
        string value,
        bool isCreatedOrSeeded = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceFamily);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        string normalizedFamily = resourceFamily.Trim().ToLowerInvariant();
        string normalizedValue = value.Trim();
        PooledResourceValue entry = new(propertyName.Trim(), normalizedValue, ownerPersona, isCreatedOrSeeded);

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
    /// <param name="isCreatedOrSeeded">
    /// <see langword="true"/> when extracted from a create response owned by <paramref name="ownerPersona"/>;
    /// <see langword="false"/> for read responses (default).
    /// </param>
    /// <returns>
    /// The primary extracted identifier if found, or <see langword="null"/> when no identifier could be harvested.
    /// </returns>
    public string? ExtractAndRecordFromJson(
        string resourceFamily,
        SecurityPersonaDescriptor ownerPersona,
        string? responseBody,
        string? preferredProperty = null,
        bool isCreatedOrSeeded = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceFamily);
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        string trimmed = responseBody.Trim();
        if (!trimmed.StartsWith('{')
            && !trimmed.StartsWith('[')
            && !trimmed.StartsWith('"')
            && !char.IsDigit(trimmed[0]))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            string singular = ResourceFlowGraphBuilder.SingularizeResourceName(resourceFamily);
            IReadOnlyList<(string PropertyName, string Value, int Priority)> candidates =
                Runtime.ResponseEnvelopeInspector.ExtractEntityIdentifierCandidates(
                    doc.RootElement,
                    singular,
                    preferredProperty);

            if (candidates.Count == 0)
            {
                return null;
            }

            // Record candidates from lowest to highest priority so the primary entity identifier
            // (candidates[0], e.g. "id") is always the most recent entry returned by GetLatestOwnedId / GetLatestId,
            // while secondary keys (e.g. "orgKey", "tenantCode") remain queryable by explicit propertyName.
            HashSet<string> recordedPairs = new(StringComparer.OrdinalIgnoreCase);
            for (int i = candidates.Count - 1; i >= 0; i--)
            {
                (string propName, string val, int _) = candidates[i];
                string pairKey = $"{propName}={val}";
                if (recordedPairs.Add(pairKey))
                {
                    RecordValue(resourceFamily, ownerPersona, propName, val, isCreatedOrSeeded);
                }
            }

            return candidates[0].Value;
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
    /// Returns the most recently recorded identifier for <paramref name="resourceFamily"/>
    /// that was explicitly created by <paramref name="ownerPersona"/> or declared as seeded,
    /// never returning identifiers observed solely in read responses.
    /// </summary>
    /// <param name="resourceFamily">Normalized resource family name.</param>
    /// <param name="ownerPersona">Security persona that created or owns the resource.</param>
    /// <param name="propertyName">Optional JSON property name filter.</param>
    /// <returns>The latest matching created/seeded identifier, or <see langword="null"/> if none exists.</returns>
    public string? GetLatestOwnedId(
        string resourceFamily,
        SecurityPersonaDescriptor ownerPersona,
        string? propertyName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceFamily);
        string normalizedFamily = resourceFamily.Trim().ToLowerInvariant();

        lock (_sync)
        {
            if (!_byFamilyAndPersona.TryGetValue((normalizedFamily, ownerPersona), out List<PooledResourceValue>? source)
                || source.Count == 0)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(propertyName))
            {
                for (int i = source.Count - 1; i >= 0; i--)
                {
                    if (source[i].IsCreatedOrSeeded
                        && string.Equals(source[i].PropertyName, propertyName, StringComparison.OrdinalIgnoreCase))
                    {
                        return source[i].Value;
                    }
                }
            }

            for (int i = source.Count - 1; i >= 0; i--)
            {
                if (source[i].IsCreatedOrSeeded)
                {
                    return source[i].Value;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Returns all distinct identifiers for <paramref name="resourceFamily"/> that were explicitly created
    /// by <paramref name="ownerPersona"/> or declared as seeded, excluding read-only observations.
    /// </summary>
    /// <param name="resourceFamily">Normalized resource family name.</param>
    /// <param name="ownerPersona">Security persona that created or owns the resource.</param>
    /// <returns>Ordered distinct created/seeded identifier values.</returns>
    public IReadOnlyList<string> GetAllOwnedIds(
        string resourceFamily,
        SecurityPersonaDescriptor ownerPersona)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceFamily);
        string normalizedFamily = resourceFamily.Trim().ToLowerInvariant();

        lock (_sync)
        {
            if (!_byFamilyAndPersona.TryGetValue((normalizedFamily, ownerPersona), out List<PooledResourceValue>? source)
                || source.Count == 0)
            {
                return [];
            }

            return source
                .Where(static item => item.IsCreatedOrSeeded)
                .Select(static item => item.Value)
                .Distinct(StringComparer.Ordinal)
                .ToList();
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

    private sealed record PooledResourceValue(
        string PropertyName,
        string Value,
        SecurityPersonaDescriptor OwnerPersona,
        bool IsCreatedOrSeeded = false);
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
        "unlock",
        "pay",
        "close",
        "publish",
        "unpublish",
        "submit",
        "settle",
        "assign",
        "unassign",
        "activate",
        "deactivate",
        "restore",
        "confirm",
        "move",
        "pin",
        "unpin",
        "revoke",
        "grant",
        "suspend",
        "resume",
        "stage",
        "lock-user",
        "move-module",
        "assign-user-to-tenant"
    };

    private static readonly HashSet<string> PrivilegeGrantTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "role",
        "roles",
        "permission",
        "permissions",
        "feature",
        "features",
        "privilege",
        "privileges",
        "grant",
        "assign",
        "impersonate"
    };

    private static readonly HashSet<string> NonGrantAuthTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "login",
        "logout",
        "signin",
        "signout",
        "refresh",
        "password",
        "turnstile",
        "pow",
        "otp",
        "2fa",
        "twofactor"
    };

    private static readonly HashSet<string> NoisySqlEdgeTables = new(StringComparer.OrdinalIgnoreCase)
    {
        "audit",
        "audits",
        "auditlog",
        "auditlogs",
        "log",
        "logs",
        "systemlog",
        "systemlogs",
        "user",
        "users",
        "session",
        "sessions",
        "outbox",
        "inbox",
        "cap",
        "tcis_bus",
        "migrations",
        "__efmigrationshistory",
        "hangfire",
        "quartz",
        "event",
        "events",
        "eventlog",
        "eventlogs",
        "notificationdelivery",
        "refreshtoken",
        "refreshtokens",
        "usertoken",
        "usertokens",
        "usersession",
        "usersessions",
        "dataprotectionkeys"
    };

    private static readonly HashSet<string> StatusOnlySqlColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "status",
        "state",
        "stage",
        "phase",
        "isactive",
        "ispublished",
        "islocked",
        "isapproved",
        "isenabled",
        "ispinned",
        "isarchived",
        "isverified",
        "isconfirmed",
        "issuspended",
        "lockoutenabled",
        "lockoutend",
        "publishedat",
        "publisheddate",
        "approvedat",
        "approveddate",
        "lockedat",
        "closedat",
        "cancelledat",
        "completedat",
        "revokedat",
        "activatedat",
        "deactivatedat"
    };

    private static readonly HashSet<string> AuditOnlySqlColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "lastmodificationtime",
        "lastmodificationtimets",
        "lastmodificationuserid",
        "lastmodifieruserid",
        "updatedat",
        "updatedby",
        "updateddate",
        "modifiedat",
        "modifiedby",
        "modifieddate",
        "concurrencystamp",
        "rowversion"
    };

    private static readonly Regex SqlUpdateSetClauseRegex = new(
        @"^\s*UPDATE\s+[^\s]+\s+SET\s+(?<setClause>.+?)(?:\s+WHERE\b|\s+RETURNING\b|\s+OUTPUT\b|;|$)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex SqlAssignmentColumnRegex = new(
        @"(?:^|,)\s*(?:(?:\[[^\]]+\]|""[^""]+""|`[^`]+`|[A-Za-z_][A-Za-z0-9_]*)\.)?(?:\[(?<col1>[^\]]+)\]|""(?<col2>[^""]+)""|`(?<col3>[^`]+)`|(?<col4>[A-Za-z_][A-Za-z0-9_]*))\s*=",
        RegexOptions.Compiled);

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
    /// Extracts the normalized lowercase resource family name from a single endpoint route template
    /// using static literal segments appearing before the first non-version route placeholder.
    /// For multi-endpoint API graphs, <see cref="Build"/> uses <see cref="ResolveResourceFamilies"/>
    /// to infer namespace prefixes strictly from graph topology without hardcoded area lists.
    /// </summary>
    /// <param name="routeTemplate">The endpoint route template.</param>
    /// <returns>The normalized lowercase root resource family name.</returns>
    public string ExtractResourceFamily(string? routeTemplate)
    {
        (IReadOnlyList<string> prefixSegments, _) = ParseRoutePrefixBeforeFirstParam(routeTemplate);
        return prefixSegments.Count == 0 ? "root" : prefixSegments[0];
    }

    /// <summary>
    /// Resolves granular resource family names across all endpoints in <paramref name="endpoints"/>
    /// purely from graph structure (with zero hardcoded namespace/module prefix lists).
    /// </summary>
    /// <param name="endpoints">The API endpoints discovered in the security graph.</param>
    /// <returns>A dictionary mapping each <c>EndpointId</c> to its resolved lowercase resource family name.</returns>
    public static IReadOnlyDictionary<string, string> ResolveResourceFamilies(
        IReadOnlyList<MApiSecurityEndpointNode> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        List<(MApiSecurityEndpointNode Endpoint, IReadOnlyList<string> PrefixBeforeFirstParam, string? FirstParamName, bool IsMutating)> parsed = new(endpoints.Count);
        HashSet<string> rootsWithSingleSegment = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, HashSet<string>> distinctS1ByS0 = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, HashSet<string>> distinctActiveS1ByS0 = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> rootsWithAnySecondLevelParam = new(StringComparer.OrdinalIgnoreCase);

        foreach (MApiSecurityEndpointNode endpoint in endpoints)
        {
            (IReadOnlyList<string> prefixSegments, string? firstParamName) =
                ParseRoutePrefixBeforeFirstParam(endpoint.Transport.RouteTemplate);
            string verb = (endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();
            bool isMutating = verb is "POST" or "PUT" or "PATCH" or "DELETE";

            parsed.Add((endpoint, prefixSegments, firstParamName, isMutating));

            if (prefixSegments.Count == 1)
            {
                rootsWithSingleSegment.Add(prefixSegments[0]);
            }
            else if (prefixSegments.Count >= 2)
            {
                string s0 = prefixSegments[0];
                string s1 = prefixSegments[1];

                if (!distinctS1ByS0.TryGetValue(s0, out HashSet<string>? allS1))
                {
                    allS1 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    distinctS1ByS0[s0] = allS1;
                }

                allS1.Add(s1);

                if (!string.IsNullOrWhiteSpace(firstParamName))
                {
                    rootsWithAnySecondLevelParam.Add(s0);
                }

                if (!string.IsNullOrWhiteSpace(firstParamName) || isMutating)
                {
                    if (!distinctActiveS1ByS0.TryGetValue(s0, out HashSet<string>? activeS1))
                    {
                        activeS1 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        distinctActiveS1ByS0[s0] = activeS1;
                    }

                    activeS1.Add(s1);
                }
            }
        }

        // A first segment s0 is a namespace prefix strictly from graph topology iff:
        // (a) No endpoint sits directly at s0 (prefixBeforeFirstParam.Count == 1) AND s0 either groups >= 2 distinct
        //     sub-segments or hosts a parameterized sub-resource (e.g. exports/sessions/{id}); OR
        // (b) s0 hosts >= 2 distinct 2nd-level segments that each have a route placeholder or mutating HTTP verb.
        HashSet<string> namespacePrefixes = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string s0, HashSet<string> allS1) in distinctS1ByS0)
        {
            bool noSingleSegmentEndpoint = !rootsWithSingleSegment.Contains(s0);
            bool hasMultipleSubSegments = allS1.Count >= 2;
            bool hasParameterizedSubSegment = rootsWithAnySecondLevelParam.Contains(s0);
            int activeSubSegmentCount = distinctActiveS1ByS0.TryGetValue(s0, out HashSet<string>? activeSet)
                ? activeSet.Count
                : 0;

            if ((noSingleSegmentEndpoint && (hasMultipleSubSegments || hasParameterizedSubSegment))
                || activeSubSegmentCount >= 2)
            {
                namespacePrefixes.Add(s0);
            }
        }

        Dictionary<string, string> resolved = new(StringComparer.OrdinalIgnoreCase);
        foreach ((MApiSecurityEndpointNode endpoint, IReadOnlyList<string> prefixSegments, _, _) in parsed)
        {
            string family;
            if (prefixSegments.Count == 0)
            {
                family = "root";
            }
            else if (prefixSegments.Count >= 2 && namespacePrefixes.Contains(prefixSegments[0]))
            {
                family = $"{prefixSegments[0]}/{prefixSegments[1]}";
            }
            else
            {
                family = prefixSegments[0];
            }

            resolved[endpoint.EndpointId] = family;
        }

        return resolved;
    }

    internal static (IReadOnlyList<string> PrefixBeforeFirstParam, string? FirstParamName) ParseRoutePrefixBeforeFirstParam(
        string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return ([], null);
        }

        string pathOnly = routeTemplate.Split('?', '#')[0];
        string[] rawSegments = pathOnly.Split('/', StringSplitOptions.RemoveEmptyEntries);
        List<string> prefixSegments = [];
        string? firstParamName = null;

        foreach (string raw in rawSegments)
        {
            string segment = raw.Trim();
            if (segment.Length == 0)
            {
                continue;
            }

            if (segment.Contains('{', StringComparison.Ordinal))
            {
                if (IsApiVersionPlaceholderSegment(segment))
                {
                    continue;
                }

                firstParamName = ExtractNormalizedPlaceholderName(segment);
                break;
            }

            if (SkippedPrefixSegments.Contains(segment) || VersionSegmentRegex.IsMatch(segment))
            {
                continue;
            }

            prefixSegments.Add(segment.ToLowerInvariant());
        }

        return (prefixSegments, firstParamName);
    }

    private static bool IsApiVersionPlaceholderSegment(string segment)
    {
        string? normalized = ExtractNormalizedPlaceholderName(segment);
        return string.Equals(normalized, "version", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "apiversion", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractNormalizedPlaceholderName(string segment)
    {
        int openIdx = segment.IndexOf('{');
        int closeIdx = segment.IndexOf('}', openIdx + 1);
        if (openIdx < 0 || closeIdx <= openIdx + 1)
        {
            return null;
        }

        string inner = segment[(openIdx + 1)..closeIdx];
        int sepIdx = inner.IndexOfAny([':', '?', '=']);
        string rawName = (sepIdx >= 0 ? inner[..sepIdx] : inner).Trim().TrimStart('*');
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return null;
        }

        return rawName.ToLowerInvariant();
    }

    /// <summary>
    /// Singularizes a normalized plural resource family name for FK-less cross-resource identifier matching
    /// (for example <c>orders</c> -&gt; <c>order</c>, <c>companies</c> -&gt; <c>company</c>, <c>mdm/ports</c> -&gt; <c>port</c>).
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
        int slashIdx = lower.LastIndexOf('/');
        if (slashIdx >= 0 && slashIdx + 1 < lower.Length)
        {
            lower = lower[(slashIdx + 1)..];
        }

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
    /// Determines whether a SQL <c>UPDATE</c> command modifies exclusively status/state/lifecycle columns
    /// (plus optional audit timestamp/modifier columns), qualifying the endpoint for <see cref="SecurityEndpointArchetype.Transition"/> reclassification.
    /// </summary>
    /// <param name="sqlCommandText">Raw SQL command text observed during execution.</param>
    /// <returns><see langword="true"/> when the SQL <c>UPDATE</c> mutates only status/state columns; otherwise <see langword="false"/>.</returns>
    public static bool IsStatusOnlySqlUpdate(string? sqlCommandText)
    {
        if (string.IsNullOrWhiteSpace(sqlCommandText))
        {
            return false;
        }

        Match match = SqlUpdateSetClauseRegex.Match(sqlCommandText);
        if (!match.Success)
        {
            return false;
        }

        string setClause = match.Groups["setClause"].Value;
        MatchCollection colMatches = SqlAssignmentColumnRegex.Matches(setClause);
        if (colMatches.Count == 0)
        {
            return false;
        }

        bool sawStatusColumn = false;
        foreach (Match colMatch in colMatches)
        {
            string rawCol = colMatch.Groups["col1"].Success ? colMatch.Groups["col1"].Value
                : colMatch.Groups["col2"].Success ? colMatch.Groups["col2"].Value
                : colMatch.Groups["col3"].Success ? colMatch.Groups["col3"].Value
                : colMatch.Groups["col4"].Value;
            string normalized = rawCol.Replace("_", string.Empty, StringComparison.Ordinal).Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(normalized))
            {
                return false;
            }

            if (StatusOnlySqlColumns.Contains(normalized)
                || normalized.EndsWith("status", StringComparison.Ordinal)
                || normalized.EndsWith("state", StringComparison.Ordinal))
            {
                sawStatusColumn = true;
                continue;
            }

            if (AuditOnlySqlColumns.Contains(normalized))
            {
                continue;
            }

            return false;
        }

        return sawStatusColumn;
    }

    /// <summary>
    /// Produces a deterministic list of <see cref="EndpointArchetypeSummaryRecord"/> entries describing
    /// every classified endpoint in <paramref name="graph"/>.
    /// </summary>
    public static IReadOnlyList<EndpointArchetypeSummaryRecord> BuildArchetypeSummary(
        ResourceFlowGraph graph,
        IReadOnlyDictionary<string, string>? classificationSourcesByEndpoint = null)
    {
        ArgumentNullException.ThrowIfNull(graph);

        List<EndpointArchetypeSummaryRecord> summary = new(graph.Nodes.Count);
        foreach (ClassifiedEndpointNode node in graph.Nodes)
        {
            string source = classificationSourcesByEndpoint is not null
                && classificationSourcesByEndpoint.TryGetValue(node.Endpoint.EndpointId, out string? customSource)
                && !string.IsNullOrWhiteSpace(customSource)
                    ? customSource
                    : "StaticRouteAndVerb";

            summary.Add(new EndpointArchetypeSummaryRecord(
                EndpointId: node.Endpoint.EndpointId,
                HttpMethod: node.Endpoint.Transport.HttpMethod,
                RouteTemplate: node.Endpoint.Transport.RouteTemplate,
                Archetype: node.Archetype.ToString(),
                ResourceFamily: node.ResourceFamily,
                ClassificationSource: source));
        }

        return summary;
    }

    /// <summary>
    /// Builds the complete FK-less <see cref="ResourceFlowGraph"/> from <paramref name="graph"/>,
    /// optional explicit <see cref="SecurityResourceFlowLink"/> hints, and optional observed SQL table access maps.
    /// </summary>
    /// <param name="graph">The scanned five-layer API security graph.</param>
    /// <param name="explicitLinks">Optional explicit producer-to-consumer resource links.</param>
    /// <param name="observedSqlTablesByEndpoint">Optional runtime-observed SQL tables keyed by <c>EndpointId</c>.</param>
    /// <returns>The constructed <see cref="ResourceFlowGraph"/>.</returns>
    public ResourceFlowGraph Build(
        MApiSecurityGraph graph,
        IEnumerable<SecurityResourceFlowLink>? explicitLinks = null,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>>? observedSqlTablesByEndpoint = null)
    {
        ArgumentNullException.ThrowIfNull(graph);

        IReadOnlyDictionary<string, string> resolvedFamilies = ResolveResourceFamilies(graph.Endpoints);
        List<ClassifiedEndpointNode> classifiedNodes = [];
        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            SecurityEndpointArchetype archetype = ClassifyArchetype(endpoint);
            string family = resolvedFamilies.TryGetValue(endpoint.EndpointId, out string? resolvedFamily)
                ? resolvedFamily
                : ExtractResourceFamily(endpoint.Transport.RouteTemplate);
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
                Producers = members.Where(static m => m.Archetype == SecurityEndpointArchetype.Producer || IsUpsertEndpoint(m.Endpoint)).ToList(),
                Readers = members.Where(static m => m.Archetype == SecurityEndpointArchetype.Reader).ToList(),
                Mutators = members.Where(static m => m.Archetype == SecurityEndpointArchetype.Mutator || IsUpsertEndpoint(m.Endpoint)).ToList(),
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
                    IsExplicit: true,
                    EdgeSource: "Explicit"));
            }
        }

        // 2. FK-less Name-based inference (both same-family lifecycle edges and cross-resource edges,
        // including PrivilegeSession consumers so role/permission/feature grant flows are connected).
        List<ClassifiedEndpointNode> producers = classifiedNodes
            .Where(static n => n.Archetype == SecurityEndpointArchetype.Producer || IsUpsertEndpoint(n.Endpoint))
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
                if (ReferenceEquals(consumer, producer))
                {
                    continue;
                }

                bool sameFamily = string.Equals(consumer.ResourceFamily, producer.ResourceFamily, StringComparison.OrdinalIgnoreCase);
                if (sameFamily)
                {
                    if (consumer.Archetype is not (SecurityEndpointArchetype.Mutator or SecurityEndpointArchetype.Deleter or SecurityEndpointArchetype.Transition))
                    {
                        continue;
                    }

                    foreach ((string fieldName, string bindingSource) in FindSameFamilyIdReferences(consumer.Endpoint, candidateFkNames))
                    {
                        AddLinkIfUnique(new InferredResourceLink(
                            producer,
                            "id",
                            consumer,
                            fieldName,
                            bindingSource,
                            IsExplicit: false,
                            EdgeSource: "Name"));
                    }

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
                        IsExplicit: false,
                        EdgeSource: "Name"));
                }
            }
        }

        // 2b. Same-family Reader -> Mutator/Deleter/Transition edges when Reader supplies IDs for mutation/deletion/transition.
        foreach (ResourceFamilyGroup family in families.Values)
        {
            if (string.Equals(family.ResourceFamily, "root", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            HashSet<string> familyIdNames = BuildForeignReferenceNames(family.SingularName);
            List<ClassifiedEndpointNode> targets = [.. family.Mutators, .. family.Deleters, .. family.Transitions];

            foreach (ClassifiedEndpointNode reader in family.Readers)
            {
                foreach (ClassifiedEndpointNode target in targets)
                {
                    if (ReferenceEquals(reader, target))
                    {
                        continue;
                    }

                    foreach ((string fieldName, string bindingSource) in FindSameFamilyIdReferences(target.Endpoint, familyIdNames))
                    {
                        AddLinkIfUnique(new InferredResourceLink(
                            reader,
                            "id",
                            target,
                            fieldName,
                            bindingSource,
                            IsExplicit: false,
                            EdgeSource: "Name"));
                    }
                }
            }
        }

        // 3. SQL-table edge inference (EdgeSource = "Sql"): connect any writing endpoint to any other endpoint
        // reading or writing the SAME non-noisy database table.
        Dictionary<ClassifiedEndpointNode, HashSet<string>> tablesByNode = [];
        foreach (ClassifiedEndpointNode node in classifiedNodes)
        {
            HashSet<string> tables = ExtractNonNoisySqlTables(node.Endpoint, observedSqlTablesByEndpoint);
            if (tables.Count > 0)
            {
                tablesByNode[node] = tables;
            }
        }

        foreach ((ClassifiedEndpointNode writer, HashSet<string> writerTables) in tablesByNode)
        {
            if (!IsSqlWriterNode(writer))
            {
                continue;
            }

            foreach ((ClassifiedEndpointNode consumer, HashSet<string> consumerTables) in tablesByNode)
            {
                if (ReferenceEquals(writer, consumer))
                {
                    continue;
                }

                foreach (string sharedTable in writerTables)
                {
                    if (!consumerTables.Contains(sharedTable))
                    {
                        continue;
                    }

                    AddLinkIfUnique(new InferredResourceLink(
                        writer,
                        "id",
                        consumer,
                        $"sql:{sharedTable}",
                        TargetBindingSource: "SqlTable",
                        IsExplicit: false,
                        EdgeSource: "Sql"));
                }
            }
        }

        Dictionary<string, int> edgesBySource = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Explicit"] = 0,
            ["Name"] = 0,
            ["Sql"] = 0,
            ["Runtime"] = 0
        };

        foreach (InferredResourceLink link in links)
        {
            string source = string.IsNullOrWhiteSpace(link.EdgeSource) ? "Name" : link.EdgeSource;
            edgesBySource[source] = edgesBySource.GetValueOrDefault(source) + 1;
        }

        List<ClassifiedEndpointNode> privilegeGrants = classifiedNodes
            .Where(IsPrivilegeGrantNode)
            .ToList();

        return new ResourceFlowGraph
        {
            Nodes = classifiedNodes,
            Families = families,
            CrossResourceLinks = links,
            Producers = producers,
            Mutators = classifiedNodes.Where(static n => n.Archetype == SecurityEndpointArchetype.Mutator || IsUpsertEndpoint(n.Endpoint)).ToList(),
            ConsumerExporters = classifiedNodes.Where(static n => n.Archetype == SecurityEndpointArchetype.ConsumerExporter).ToList(),
            PrivilegeGrants = privilegeGrants,
            EdgesBySource = edgesBySource
        };
    }

    private static bool IsUpsertEndpoint(MApiSecurityEndpointNode endpoint)
    {
        string verb = (endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();
        if (verb is not ("POST" or "PUT" or "PATCH"))
        {
            return false;
        }

        string route = endpoint.Transport.RouteTemplate ?? string.Empty;
        string action = endpoint.Transport.ActionMethodName ?? string.Empty;
        string bodyType = ExtractShortTypeName(endpoint.Transport.RequestBodyTypeName);

        return route.Contains("upsert", StringComparison.OrdinalIgnoreCase)
            || route.Contains("create-or-update", StringComparison.OrdinalIgnoreCase)
            || route.Contains("create_or_update", StringComparison.OrdinalIgnoreCase)
            || action.Contains("Upsert", StringComparison.OrdinalIgnoreCase)
            || action.Contains("CreateOrUpdate", StringComparison.OrdinalIgnoreCase)
            || bodyType.Contains("Upsert", StringComparison.OrdinalIgnoreCase)
            || bodyType.Contains("CreateOrUpdate", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPrivilegeGrantNode(ClassifiedEndpointNode node)
    {
        string verb = (node.Endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();
        if (verb is not ("POST" or "PUT" or "PATCH"))
        {
            return false;
        }

        IReadOnlyList<string> literalSegments = ExtractLiteralSegments(node.Endpoint.Transport.RouteTemplate);
        IReadOnlyList<string> routeTokens = ExpandCompoundTokens(literalSegments);
        if (routeTokens.Any(NonGrantAuthTokens.Contains))
        {
            return false;
        }

        string actionName = node.Endpoint.Transport.ActionMethodName ?? string.Empty;
        return node.Archetype == SecurityEndpointArchetype.PrivilegeSession
            || routeTokens.Any(PrivilegeGrantTokens.Contains)
            || StartsWithAnyToken(actionName, PrivilegeGrantTokens);
    }

    private static bool IsSqlWriterNode(ClassifiedEndpointNode node)
    {
        if (node.Archetype is SecurityEndpointArchetype.Producer
            or SecurityEndpointArchetype.Mutator
            or SecurityEndpointArchetype.Transition
            or SecurityEndpointArchetype.Deleter)
        {
            return true;
        }

        string verb = (node.Endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();
        return verb is "POST" or "PUT" or "PATCH" or "DELETE";
    }

    private static HashSet<string> ExtractNonNoisySqlTables(
        MApiSecurityEndpointNode endpoint,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>>? observedSqlTablesByEndpoint)
    {
        HashSet<string> tables = new(StringComparer.OrdinalIgnoreCase);

        void TryAddTable(string? rawTable)
        {
            string? normalized = NormalizeSqlTableName(rawTable);
            if (!string.IsNullOrWhiteSpace(normalized) && !IsNoisySqlTable(rawTable, normalized))
            {
                tables.Add(normalized);
            }
        }

        foreach (string touched in endpoint.ValidationAndStorage.TouchedTables)
        {
            TryAddTable(touched);
        }

        if (!string.IsNullOrWhiteSpace(endpoint.ValidationAndStorage.MappedEntityTypeName))
        {
            TryAddTable(ExtractShortTypeName(endpoint.ValidationAndStorage.MappedEntityTypeName));
        }

        if (endpoint.RuleEngineAndSinks?.ExternalSinks is not null)
        {
            foreach (MExternalSinkDescriptor sink in endpoint.RuleEngineAndSinks.ExternalSinks)
            {
                if (string.Equals(sink.SinkKind, "Sql", StringComparison.OrdinalIgnoreCase))
                {
                    TryAddTable(sink.TargetName);
                }
            }
        }

        if (observedSqlTablesByEndpoint is not null
            && observedSqlTablesByEndpoint.TryGetValue(endpoint.EndpointId, out IReadOnlyCollection<string>? observed))
        {
            foreach (string table in observed)
            {
                TryAddTable(table);
            }
        }

        return tables;
    }

    private static string? NormalizeSqlTableName(string? rawTable)
    {
        if (string.IsNullOrWhiteSpace(rawTable))
        {
            return null;
        }

        string cleaned = rawTable
            .Trim()
            .Replace("[", string.Empty, StringComparison.Ordinal)
            .Replace("]", string.Empty, StringComparison.Ordinal)
            .Replace("\"", string.Empty, StringComparison.Ordinal)
            .Replace("`", string.Empty, StringComparison.Ordinal);

        int dotIdx = cleaned.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx + 1 < cleaned.Length)
        {
            cleaned = cleaned[(dotIdx + 1)..];
        }

        cleaned = cleaned.Trim().ToLowerInvariant();
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private static bool IsNoisySqlTable(string? rawTable, string normalizedTable)
    {
        if (!string.IsNullOrWhiteSpace(rawTable))
        {
            string lowerRaw = rawTable.Trim().ToLowerInvariant();
            if (lowerRaw.StartsWith("tcis_bus.", StringComparison.Ordinal)
                || lowerRaw.StartsWith("cap.", StringComparison.Ordinal)
                || lowerRaw.StartsWith("hangfire.", StringComparison.Ordinal)
                || lowerRaw.StartsWith("quartz.", StringComparison.Ordinal))
            {
                return true;
            }
        }

        string compact = normalizedTable.Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
        return NoisySqlEdgeTables.Contains(normalizedTable)
            || NoisySqlEdgeTables.Contains(compact)
            || normalizedTable.StartsWith("tcis_bus", StringComparison.Ordinal)
            || normalizedTable.StartsWith("cap_", StringComparison.Ordinal)
            || normalizedTable.StartsWith("hangfire", StringComparison.Ordinal)
            || normalizedTable.StartsWith("quartz", StringComparison.Ordinal);
    }

    private static IReadOnlyList<(string FieldName, string BindingSource)> FindSameFamilyIdReferences(
        MApiSecurityEndpointNode consumer,
        HashSet<string> candidateFkNames)
    {
        HashSet<string> sameFamilyIdNames = new(candidateFkNames, StringComparer.OrdinalIgnoreCase)
        {
            "id",
            "entityId",
            "entity_id"
        };

        List<(string FieldName, string BindingSource)> matches = [.. FindMatchingConsumerReferences(consumer, sameFamilyIdNames)];
        HashSet<string> seen = new(matches.Select(static m => m.FieldName), StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(consumer.Transport.RouteTemplate))
        {
            foreach (string rawSeg in consumer.Transport.RouteTemplate.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!rawSeg.StartsWith('{') || !rawSeg.EndsWith('}'))
                {
                    continue;
                }

                string inner = rawSeg[1..^1];
                int sepIdx = inner.IndexOfAny([':', '?', '=']);
                string paramName = (sepIdx >= 0 ? inner[..sepIdx] : inner).TrimStart('*');
                if (string.IsNullOrWhiteSpace(paramName)
                    || string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(paramName, "apiVersion", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if ((sameFamilyIdNames.Contains(paramName)
                        || paramName.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                        || paramName.EndsWith("Guid", StringComparison.OrdinalIgnoreCase)
                        || paramName.EndsWith("Identifier", StringComparison.OrdinalIgnoreCase))
                    && seen.Add(paramName))
                {
                    matches.Add((paramName, "Route"));
                }
            }
        }

        return matches;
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
