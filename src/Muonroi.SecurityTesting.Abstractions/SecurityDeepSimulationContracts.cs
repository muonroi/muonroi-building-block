namespace Muonroi.Core.Abstractions.SecurityTesting;

/// <summary>
/// Functional endpoint archetype inferred by the Combinatorial API Flow Matrix engine.
/// </summary>
public enum SecurityEndpointArchetype
{
    /// <summary>Creates a new resource (<c>POST</c> collection endpoint).</summary>
    Producer = 0,

    /// <summary>Reads or lists resources (<c>GET</c>/<c>HEAD</c>).</summary>
    Reader = 1,

    /// <summary>Updates or mutates an existing resource (<c>PUT</c>/<c>PATCH</c>).</summary>
    Mutator = 2,

    /// <summary>Executes a workflow state transition (approve, cancel, refund, finalize, lock, pay, close, publish).</summary>
    Transition = 3,

    /// <summary>Deletes or archives a resource (<c>DELETE</c> or archive action).</summary>
    Deleter = 4,

    /// <summary>Consumes stored data to render, export, search, email, or generate PDF/reports (second-order sink candidate).</summary>
    ConsumerExporter = 5,

    /// <summary>Manages authentication, sessions, roles, permissions, or impersonation.</summary>
    PrivilegeSession = 6
}

/// <summary>
/// Optional explicit resource dependency hint connecting a producer response field to a consumer request field
/// when naming conventions do not match (for FK-less microservice schemas).
/// </summary>
/// <param name="ProducerEndpointId">Producer endpoint identifier (for example <c>POST /api/customers</c>).</param>
/// <param name="ProducerJsonProperty">JSON property name extracted from the producer's 2xx response (for example <c>id</c>).</param>
/// <param name="ConsumerEndpointId">Consumer endpoint identifier (for example <c>POST /api/orders</c>).</param>
/// <param name="ConsumerParameterOrProperty">Route parameter, query parameter, or JSON body property name on the consumer (for example <c>buyerRef</c>).</param>
public sealed record SecurityResourceFlowLink(
    string ProducerEndpointId,
    string ProducerJsonProperty,
    string ConsumerEndpointId,
    string ConsumerParameterOrProperty);

/// <summary>
/// Immutable execution trace of a single HTTP step within a multi-step API flow chain.
/// </summary>
/// <param name="StepIndex">Zero-based step position in the flow.</param>
/// <param name="Method">HTTP method executed.</param>
/// <param name="RequestUri">Resolved relative request URI.</param>
/// <param name="Persona">Security persona used for this step.</param>
/// <param name="RequestBody">Serialized JSON request body, if any.</param>
/// <param name="StatusCode">Observed HTTP status code.</param>
/// <param name="ResponseExcerpt">Truncated response body excerpt for diagnostics.</param>
/// <param name="ChainLabel">Optional semantic label (for example <c>Create</c>, <c>Approve</c>, <c>PostTransitionMutate</c>).</param>
public sealed record SecurityFlowStepRecord(
    int StepIndex,
    string Method,
    string RequestUri,
    SecurityPersonaDescriptor Persona,
    string? RequestBody,
    int StatusCode,
    string? ResponseExcerpt,
    string? ChainLabel = null);

/// <summary>
/// Deterministic transcript of a multi-step flow chain that triggered a finding, including both the original
/// sequence and the minimal delta-debugged shrunk reproducer sequence.
/// </summary>
public sealed class SecurityFlowTranscript
{
    /// <summary>Gets or sets the deterministic RNG seed that produced this flow run.</summary>
    public ulong Seed { get; init; }

    /// <summary>Gets or sets the chain identifier (for example <c>C1:PostTransitionMutate:/api/orders</c>).</summary>
    public string ChainName { get; init; } = string.Empty;

    /// <summary>Gets or sets the canonical rule ID triggered by this chain (for example <c>MSEC303</c> or <c>MSEC308</c>).</summary>
    public string RuleId { get; init; } = MSecurityRuleIds.MSEC303;

    /// <summary>Gets or sets the primary target endpoint identifier associated with the failing finding, if any.</summary>
    public string? EndpointId { get; init; }

    /// <summary>Gets or sets all steps executed in the original failing flow.</summary>
    public IReadOnlyList<SecurityFlowStepRecord> OriginalSteps { get; init; } = [];

    /// <summary>Gets or sets the minimal subset of steps preserved by the delta-debugging shrinker.</summary>
    public IReadOnlyList<SecurityFlowStepRecord> MinimalShrunkSteps { get; init; } = [];
}

/// <summary>
/// Tracks a stored second-order canary token injected in an earlier API step so downstream consumers/sinks
/// can attribute second-order explosions back to the exact origin endpoint and field.
/// </summary>
/// <param name="CanaryToken">The deterministic canary string injected.</param>
/// <param name="Kind">Sink class (<c>Ssti</c>, <c>Sql</c>, <c>PdfSsrf</c>, <c>Xss</c>).</param>
/// <param name="InjectedEndpointId">Endpoint that accepted and stored the canary.</param>
/// <param name="InjectedField">JSON property or parameter name carrying the canary.</param>
/// <param name="ResourceId">Optional resource identifier created or updated during injection.</param>
public sealed record SecondOrderCanaryEntry(
    string CanaryToken,
    string Kind,
    string InjectedEndpointId,
    string InjectedField,
    string? ResourceId = null);

/// <summary>
/// Per-chain-type execution and oracle verdict breakdown for multi-step flow simulation.
/// </summary>
/// <param name="ChainType">Canonical chain type identifier (for example <c>C1</c>, <c>C2</c>, <c>C3</c>, <c>C4</c>, <c>C5</c>, <c>C6</c>, or <c>C7</c>).</param>
/// <param name="Attempted">Number of chains of this type attempted.</param>
/// <param name="Completed">Number of chains that completed their planned step sequence.</param>
/// <param name="Evaluated">Number of chains that reached an actionable security oracle verdict.</param>
/// <param name="Pass">Number of evaluated chains that passed the security invariant.</param>
/// <param name="Fail">Number of evaluated chains that violated the security invariant.</param>
/// <param name="NotEvaluated">Number of chains whose oracle verdict was inconclusive / not evaluated.</param>
/// <param name="BudgetExhausted">Number of chains skipped or truncated because the request or time budget was exhausted.</param>
/// <param name="SkipReason">Optional diagnostic reason when the chain type was skipped.</param>
public sealed record FlowChainTypeStats(
    string ChainType,
    int Attempted,
    int Completed,
    int Evaluated,
    int Pass,
    int Fail,
    int NotEvaluated,
    int BudgetExhausted,
    string? SkipReason = null);

/// <summary>
/// Summary of an endpoint's inferred functional archetype and resource family classification.
/// </summary>
/// <param name="EndpointId">Canonical endpoint identifier (for example <c>POST /api/v1/orders</c>).</param>
/// <param name="HttpMethod">HTTP verb.</param>
/// <param name="RouteTemplate">Normalized route template.</param>
/// <param name="Archetype">Assigned <see cref="SecurityEndpointArchetype"/> name.</param>
/// <param name="ResourceFamily">Normalized resource family name.</param>
/// <param name="ClassificationSource">Origin of classification (for example <c>StaticRouteAndVerb</c> or <c>SqlStatusReclassified</c>).</param>
public sealed record EndpointArchetypeSummaryRecord(
    string EndpointId,
    string HttpMethod,
    string RouteTemplate,
    string Archetype,
    string ResourceFamily,
    string ClassificationSource);

/// <summary>
/// Well-known <c>ISecurityTestHostContext.Properties</c> keys shared between Enterprise options/plugins
/// and OSS deep-simulation modules without introducing a commercial reference in OSS packages.
/// </summary>
public static class SimulationPropertyKeys
{
    /// <summary>
    /// Host context property key publishing typed seeded resource identifiers
    /// (<c>IReadOnlyDictionary&lt;string, IReadOnlyList&lt;string&gt;&gt;</c> mapping resource family to IDs).
    /// </summary>
    public const string SeededResourceIds = "Muonroi.SecurityTesting.SeededResourceIds";

    /// <summary>
    /// Host context property key publishing per-endpoint owner-baseline JSON payload overrides
    /// (<c>IReadOnlyDictionary&lt;string, string&gt;</c> mapping <c>EndpointId -&gt; JSON body</c>).
    /// </summary>
    public const string OwnerBaselinePayloadOverrides = "Muonroi.SecurityTesting.OwnerBaselinePayloadOverrides";

    /// <summary>
    /// Host context property key publishing endpoint identifiers that already succeeded at valid owner baseline.
    /// </summary>
    public const string OwnerBaselineSucceededRoutes = "Muonroi.SecurityTesting.OwnerBaselineSucceededRoutes";

    /// <summary>
    /// Host context property key publishing endpoint identifiers that already failed with HTTP 5xx at valid owner baseline.
    /// </summary>
    public const string OwnerBaselineFailed5xxRoutes = "Muonroi.SecurityTesting.OwnerBaselineFailed5xxRoutes";

    /// <summary>
    /// Host context property key publishing explicitly declared immutable column names per resource family
    /// (<c>IReadOnlyDictionary&lt;string, IReadOnlySet&lt;string&gt;&gt;</c>) for Law 4 protected-state mutation checks.
    /// </summary>
    public const string DeclaredImmutableFieldsByResource = "Muonroi.SecurityTesting.DeclaredImmutableFieldsByResource";

    /// <summary>
    /// Host context property key publishing explicitly declared mutable user-reference or tenant-reference field names
    /// per resource family (<c>IReadOnlyDictionary&lt;string, IReadOnlySet&lt;string&gt;&gt;</c>) that are legitimately
    /// reassignable and exempt from C8b ownership hijack findings.
    /// </summary>
    public const string DeclaredMutableUserReferenceFieldsByResource = "Muonroi.SecurityTesting.DeclaredMutableUserReferenceFieldsByResource";

    /// <summary>
    /// Host context property key publishing resource family names intentionally shared across tenants
    /// (<c>IReadOnlySet&lt;string&gt;</c> or <c>ISet&lt;string&gt;</c>).
    /// </summary>
    public const string SharedTenantResources = "Muonroi.SecurityTesting.SharedTenantResources";

    /// <summary>
    /// Host context property key publishing explicit role identifiers per security persona
    /// (<c>IReadOnlyDictionary&lt;SecurityPersonaDescriptor, IReadOnlyList&lt;string&gt;&gt;</c>).
    /// </summary>
    public const string PersonaRoleIds = "Muonroi.SecurityTesting.PersonaRoleIds";

    /// <summary>
    /// Host context property key publishing explicit resource-family-to-database-table mappings
    /// (<c>IReadOnlyDictionary&lt;string, string&gt;</c>) for deterministic database row snapshot resolution.
    /// </summary>
    public const string ResourceTableMappings = "Muonroi.SecurityTesting.ResourceTableMappings";

    /// <summary>
    /// Host context property key storing the resolved effective non-zero 64-bit simulation seed
    /// (<see cref="ulong"/>) shared across deep simulation modules in a single audit run.
    /// </summary>
    public const string EffectiveSimulationSeed = "Muonroi.SecurityTesting.EffectiveSimulationSeed";

    /// <summary>
    /// Host context property key publishing an explicitly declared token revocation or logout endpoint identifier
    /// (for example <c>POST /api/v1/auth/end-session</c>) for C5 live token revocation verification (<c>DeclaredRequirement</c>).
    /// </summary>
    public const string TokenRevocationEndpointId = "Muonroi.SecurityTesting.TokenRevocationEndpointId";

    /// <summary>
    /// Host context property key publishing explicit authenticated endpoint identifiers per security persona
    /// (<c>IReadOnlyDictionary&lt;SecurityPersonaDescriptor, string&gt;</c>) used during operational preflight verification.
    /// </summary>
    public const string PersonaOperationalCheckEndpoints = "Muonroi.SecurityTesting.PersonaOperationalCheckEndpoints";

    /// <summary>
    /// Host context property key publishing runtime-observed SQL table names (both host and peer services) per endpoint
    /// (<c>IReadOnlyDictionary&lt;string, IReadOnlyCollection&lt;string&gt;&gt;</c>) for SQL-table flow graph edge inference.
    /// </summary>
    public const string ObservedSqlTablesByEndpoint = "Muonroi.SecurityTesting.ObservedSqlTablesByEndpoint";

    /// <summary>
    /// Host context property key publishing DB-harvested and seeded entity identifiers per resource family
    /// (<c>IReadOnlyDictionary&lt;string, IReadOnlyList&lt;string&gt;&gt;</c>) shared between Enterprise BOLA and Flow Matrix engines.
    /// </summary>
    public const string DiscoveredDbResourceIds = "Muonroi.SecurityTesting.DiscoveredDbResourceIds";

    /// <summary>
    /// Host context property key publishing a synchronous tenant-scope bootstrapper callback
    /// (<c>Func&lt;IServiceProvider, string?, IDisposable?&gt;</c>) that applies multi-tenant context
    /// inside an <c>IServiceScope</c> so Tier-3 database-per-tenant <c>DbContext</c> instances resolve cleanly.
    /// </summary>
    public const string TenantScopeBootstrapper = "Muonroi.SecurityTesting.TenantScopeBootstrapper";

    /// <summary>
    /// Host context property key publishing the secondary (attacker) tenant identifier (<see cref="string"/>)
    /// used to verify Tier-3 isolated database-per-tenant row ownership.
    /// </summary>
    public const string AttackerTenantId = "Muonroi.SecurityTesting.AttackerTenantId";

    /// <summary>
    /// Host context property key publishing the configured per-request HTTP timeout (<see cref="TimeSpan"/>)
    /// shared across OSS and Enterprise security runners, scenario packs, and IAST probes.
    /// </summary>
    public const string PerRequestTimeout = "Muonroi.SecurityTesting.PerRequestTimeout";

    /// <summary>
    /// Host context property key storing the shared per-audit timed-out endpoint registry so an endpoint that exceeds
    /// <see cref="PerRequestTimeout"/> is recorded once as <c>NotEvaluated</c> (<c>RequestTimedOut</c>) and skipped
    /// across all subsequent rules, packs, and simulation modules.
    /// </summary>
    public const string TimedOutEndpointRegistry = "Muonroi.SecurityTesting.TimedOutEndpointRegistry";

    /// <summary>
    /// Host context property key publishing the maximum total per-request timeouts permitted on an endpoint before
    /// it is permanently skipped across all remaining rules, packs, and simulation modules (<see cref="int"/>, default <c>2</c>).
    /// </summary>
    public const string MaxTimeoutsPerEndpoint = "Muonroi.SecurityTesting.MaxTimeoutsPerEndpoint";

    /// <summary>
    /// Host context property key indicating whether the lower <c>System.Net.Sockets</c>/<c>System.Net.Http</c>
    /// outbound escape monitor was active during this audit (<see cref="bool"/>).
    /// </summary>
    public const string OutboundEscapeMonitorActive = "Muonroi.SecurityTesting.OutboundEscapeMonitorActive";

    /// <summary>
    /// Host context property key exposing the live append-only list of <see cref="SecurityOutboundEscapeRecord"/>
    /// instances observed during this audit.
    /// </summary>
    public const string OutboundEscapedCalls = "Muonroi.SecurityTesting.OutboundEscapedCalls";

    /// <summary>
    /// Host context property key storing the active per-audit persona protection guard (persona row snapshot,
    /// <c>WouldDestroyPersona</c> mutating-request filter, and persona canary / <c>PersonaLost</c> restoration).
    /// </summary>
    public const string PersonaProtectionGuard = "Muonroi.SecurityTesting.PersonaProtectionGuard";
}

/// <summary>
/// Operational preflight and runtime health status verified for a security persona during deep simulation.
/// </summary>
/// <param name="Persona">Security persona name (for example <c>CrossTenantAttacker</c>).</param>
/// <param name="IsOperational">Whether the persona passed authenticated operational preflight and remained operational throughout the run.</param>
/// <param name="ProbeEndpointId">Authenticated endpoint identifier used to verify operational health, if any.</param>
/// <param name="ObservedStatusCode">HTTP status code observed on the operational probe, or <c>0</c> when unavailable.</param>
/// <param name="Reason">Machine-readable operational verification reason code.</param>
/// <param name="OnlyReceived401AcrossRun">Whether every observed HTTP response for this persona across the entire run was HTTP <c>401</c>.</param>
/// <param name="FailedMidRun">Whether the persona passed preflight initially but failed re-verification mid-run (session expired or revoked).</param>
/// <param name="Warning">Optional operational warning (for example when an unprivileged persona was not privilege-restricted).</param>
public sealed record SecurityPersonaOperationalStatusRecord(
    string Persona,
    bool IsOperational,
    string? ProbeEndpointId,
    int ObservedStatusCode,
    string Reason,
    bool OnlyReceived401AcrossRun = false,
    bool FailedMidRun = false,
    string? Warning = null);

/// <summary>
/// Scoped runtime capability verification record for a <c>(Persona, EndpointId)</c> pair,
/// proving whether an attacker persona can execute a legitimate operation on the exact same endpoint
/// targeting its own record (or pass the tenant layer with SQL tenant-filter proof for C7 policy checks)
/// before any 401/403 denial is accepted as <c>Pass</c>.
/// </summary>
/// <param name="Persona">Security persona name (for example <c>CrossTenantAttacker</c>).</param>
/// <param name="ResourceFamily">Normalized resource family name or <c>TenantScopedBusinessPolicy</c> for policy-scoped checks.</param>
/// <param name="IsCapable">Whether the persona proved legitimate capability within this scope.</param>
/// <param name="Scope">Capability scope classification (<c>SameEndpointOwnRecord</c>, <c>TenantScopedBusinessPolicy</c>, or <c>Unproven</c>).</param>
/// <param name="ProbeEndpoint">Authenticated endpoint identifier probed to verify capability, if any.</param>
/// <param name="ObservedStatusCode">HTTP status code observed on the capability probe, or <c>0</c> when unavailable.</param>
/// <param name="TenantScopeProof">Observed proof (<c>SameEndpointOwnRecord</c>, <c>SqlTenantPredicate</c>, <c>SqlTenantInsert</c>, <c>BehavioralTenantCheck</c>, or <c>None</c>).</param>
/// <param name="Reason">Machine-readable capability verification reason code.</param>
/// <param name="EndpointId">Target endpoint identifier (<c>METHOD /route</c>) evaluated for this persona, when scoped to a specific endpoint.</param>
/// <param name="SelfControlRejection">Sanitized rejection reason observed on the own-record self-control probe when it failed, if any.</param>
public sealed record SecurityPersonaResourceCapabilityRecord(
    string Persona,
    string ResourceFamily,
    bool IsCapable,
    string Scope,
    string? ProbeEndpoint,
    int ObservedStatusCode,
    string TenantScopeProof,
    string Reason,
    string EndpointId = "",
    string? SelfControlRejection = null);

/// <summary>
/// Canonical provenance labels recording the highest-priority evidence source used to infer a security
/// invariant, role identity, auth rejection, or protected-state rule during flow simulation.
/// Priority order: <see cref="DeclaredRequirement"/> &gt; <see cref="EfModelAndSql"/> &gt;
/// <see cref="ObservedRuntime"/> &gt; <see cref="Keyword"/>.
/// </summary>
public static class SecurityFlowInferenceSources
{
    /// <summary>Explicitly declared by the test harness or application contract (highest priority).</summary>
    public const string DeclaredRequirement = "DeclaredRequirement";

    /// <summary>Derived directly from EF Core metadata, database row snapshots, or observed SQL telemetry.</summary>
    public const string EfModelAndSql = "EfModelAndSql";

    /// <summary>Derived directly from live HTTP status codes, response payloads, or runtime sink observations.</summary>
    public const string ObservedRuntime = "ObservedRuntime";

    /// <summary>Inferred solely from heuristic keyword/phrase matching (last resort; never produces ConfirmedFail Critical on its own).</summary>
    public const string Keyword = "Keyword";
}

/// <summary>
/// Ordered substantive SQL write event captured during an in-process or mesh-routed request,
/// providing a global monotonic sequence number, UTC timestamp ticks, table name, operation,
/// updated columns, and referenced entity identifiers for concurrent write-order verification.
/// </summary>
/// <param name="SequenceNumber">Global monotonically increasing write sequence assigned atomically across threads.</param>
/// <param name="TimestampTicks">UTC timestamp in ticks (<see cref="DateTimeOffset.UtcTicks"/>) when the command was observed.</param>
/// <param name="TableName">Normalized substantive database table name mutated by the command.</param>
/// <param name="Operation">SQL write operation (<c>INSERT</c>, <c>UPDATE</c>, <c>DELETE</c>, <c>MERGE</c>, or <c>REPLACE</c>).</param>
/// <param name="UpdatedColumns">Column names modified in an <c>UPDATE ... SET</c> clause (empty for non-<c>UPDATE</c> writes).</param>
/// <param name="ReferencedIds">Sanitized entity identifiers referenced by the write statement.</param>
public sealed record PeerSqlWriteEventRecord(
    long SequenceNumber,
    long TimestampTicks,
    string TableName,
    string Operation,
    IReadOnlyList<string> UpdatedColumns,
    IReadOnlyList<string> ReferencedIds);

/// <summary>
/// Execution summary returned by an <see cref="ISecurityDeepSimulationModule"/>.
/// </summary>
public sealed class SecurityDeepSimulationModuleResult
{
    /// <summary>Gets or sets findings discovered by the simulation module.</summary>
    public IReadOnlyList<MSecurityFinding> Findings { get; init; } = [];

    /// <summary>Gets or sets the number of multi-step flow chains executed.</summary>
    public int FlowChainsExecuted { get; init; }

    /// <summary>Gets or sets the number of multi-step flow chains attempted (including chains skipped or blocked at setup).</summary>
    public int FlowChainsAttempted { get; init; }

    /// <summary>Gets or sets the number of multi-step flow chains that completed their full planned step sequence.</summary>
    public int FlowChainsCompleted { get; init; }

    /// <summary>Gets or sets the number of multi-step flow chains that reached an actionable security oracle evaluation.</summary>
    public int FlowChainsEvaluated { get; init; }

    /// <summary>Gets or sets the number of individual HTTP/runtime probes executed.</summary>
    public int ProbesExecuted { get; init; }

    /// <summary>Gets or sets captured transcripts (original + delta-debugged shrunk steps) for failing flows.</summary>
    public IReadOnlyList<SecurityFlowTranscript> Transcripts { get; init; } = [];

    /// <summary>Gets or sets structured execution records for gRPC, event consumer, background job, and SignalR surfaces.</summary>
    public IReadOnlyList<SecurityAsyncSurfaceRecord> SurfaceRecords { get; init; } = [];

    /// <summary>Gets or sets structured oracle verification records emitted by the simulation module.</summary>
    public IReadOnlyList<SecurityOracleVerificationRecord> OracleVerifications { get; init; } = [];

    /// <summary>Gets or sets per-chain-type execution and verdict statistics for multi-step flow chains.</summary>
    public IReadOnlyDictionary<string, FlowChainTypeStats> FlowChainsByType { get; init; } =
        new Dictionary<string, FlowChainTypeStats>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets the count of resource-flow graph edges grouped by inference source (<c>Explicit</c>, <c>Name</c>, <c>Sql</c>, <c>Runtime</c>).</summary>
    public IReadOnlyDictionary<string, int> FlowGraphEdgesBySource { get; init; } =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets the endpoint archetype classification summary produced for the audited API graph.</summary>
    public IReadOnlyList<EndpointArchetypeSummaryRecord> EndpointArchetypeSummary { get; init; } = [];

    /// <summary>Gets or sets the resolved effective 64-bit simulation seed used by this simulation module run.</summary>
    public ulong SimulationSeed { get; init; }

    /// <summary>Gets or sets per-persona operational preflight and runtime health verification records.</summary>
    public IReadOnlyList<SecurityPersonaOperationalStatusRecord> PersonaOperationalStatuses { get; init; } = [];

    /// <summary>Gets or sets scoped per-(Persona, EndpointId) capability verification records (retained under the historical property name for backward compatibility).</summary>
    public IReadOnlyList<SecurityPersonaResourceCapabilityRecord>? PersonaResourceCapabilities { get; init; }

    /// <summary>Gets or sets scoped per-(Persona, EndpointId) own-record self-control capability verification records.</summary>
    public IReadOnlyList<SecurityPersonaResourceCapabilityRecord>? PersonaEndpointCapabilities { get; init; }

    /// <summary>Gets or sets endpoints evaluated by ownership chains where zero attacker personas achieved a confirmed Fail or self-control-proven Pass.</summary>
    public IReadOnlyList<string>? OwnershipUnverifiedEndpoints { get; init; }

    /// <summary>Gets or sets a value indicating whether an explicit <c>TokenRevocationEndpointId</c> was declared for C5 live token revocation.</summary>
    public bool TokenRevocationEndpointDeclared { get; init; }

    /// <summary>Gets or sets a top-of-report coverage warning when C5 token revocation could not be evaluated because <c>TokenRevocationEndpointId</c> was not declared on a token-authenticated application.</summary>
    public string? TokenRevocationCoverageWarning { get; init; }

    /// <summary>Gets or sets the configured maximum HTTP simulation request budget for this module run.</summary>
    public int MaxSimulationRequests { get; init; }

    /// <summary>Gets or sets the total number of chains skipped or truncated due to request or time budget exhaustion.</summary>
    public int BudgetExhaustedChainsCount { get; init; }

    /// <summary>Gets or sets the breakdown of budget-exhausted chain counts grouped by chain type (only non-zero entries).</summary>
    public IReadOnlyDictionary<string, int>? BudgetExhaustedChainsByType { get; init; }
}

/// <summary>
/// Pluggable deep runtime simulation module executed when deep runtime simulation mode is enabled.
/// </summary>
public interface ISecurityDeepSimulationModule
{
    /// <summary>Gets the module diagnostic name.</summary>
    string Name { get; }

    /// <summary>
    /// Executes deep runtime simulation checks against the target in-process host.
    /// </summary>
    /// <param name="context">Active scenario execution context.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Pluggable second-order taint sink monitor allowing Enterprise IAST spies (for example <c>DbCommandTaintInterceptor</c>
/// for SQL injection and <c>SensitiveLeakLogSpy</c> for log/trace injection) to feed stored-taint trigger evidence into
/// <c>CombinatorialFlowMatrixRunner</c> (<c>MSEC308</c>) without introducing a commercial reference into OSS packages.
/// </summary>
public interface ISecondOrderTaintSinkMonitor
{
    /// <summary>Gets the logical second-order sink class handled by this monitor (for example <c>"Sql"</c> or <c>"Log"</c>).</summary>
    string SinkKind { get; }

    /// <summary>
    /// Registers a deterministic second-order canary token with the underlying spy before injection.
    /// </summary>
    /// <param name="canaryToken">Deterministic benign canary string.</param>
    void RegisterCanary(string canaryToken);

    /// <summary>
    /// Captures a baseline observation count immediately before invoking a downstream consumer endpoint.
    /// </summary>
    /// <returns>Monotonically increasing observation count.</returns>
    int CaptureSnapshotCount();

    /// <summary>
    /// Inspects observations recorded after <paramref name="snapshotCount"/> and returns diagnostic evidence
    /// if <paramref name="canaryToken"/> triggered the sink; otherwise returns <see langword="null"/>.
    /// </summary>
    /// <param name="snapshotCount">Baseline snapshot count captured before the consumer call.</param>
    /// <param name="canaryToken">Canary token previously stored by a producer/mutator endpoint.</param>
    /// <returns>Trigger evidence string or <see langword="null"/>.</returns>
    string? FindTriggeredEvidenceSince(int snapshotCount, string canaryToken);
}
