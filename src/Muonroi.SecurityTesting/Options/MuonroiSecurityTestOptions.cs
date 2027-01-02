using System.Security.Cryptography;

namespace Muonroi.SecurityTesting.Options;

/// <summary>
/// Specifies how the security test host provisions relational database storage for EF Core contexts.
/// </summary>
public enum SecurityDatabaseProvider
{
    /// <summary>
    /// Replaces registered EF Core database providers with a shared, open relational SQLite <c>DataSource=:memory:</c> connection.
    /// </summary>
    SqliteInMemory = 0,

    /// <summary>
    /// Provisions an ephemeral PostgreSQL Testcontainer for the lifetime of the test host.
    /// </summary>
    PostgreSqlTestcontainer = 1,

    /// <summary>
    /// Provisions an ephemeral Microsoft SQL Server Testcontainer for the lifetime of the test host.
    /// </summary>
    MsSqlTestcontainer = 2,

    /// <summary>
    /// Retains the target application's existing database provider registrations unchanged.
    /// </summary>
    UseApplicationDefault = 3,

    /// <summary>
    /// Automatically detects the target application's configured EF Core or ADO.NET relational database provider
    /// (<c>Npgsql</c>/<c>PostgreSql</c>, <c>SqlServer</c>, or <c>MySql</c>/<c>Pomelo</c>) and provisions the matching
    /// ephemeral Docker container via <see cref="ISecurityDatabaseContainerProvider"/>.
    /// </summary>
    AutoDetectContainer = 4
}

/// <summary>
/// Configures runtime API security scanning, static policy evaluation, 1-at-a-time boundary mutation execution,
/// baseline suppression, and SARIF v2.1.0 report generation.
/// </summary>
public sealed class MuonroiSecurityTestOptions
{
    /// <summary>
    /// Gets or sets the relational database provider strategy used by <c>MuonroiSecurityWebAppFactory&lt;TEntryPoint&gt;</c>.
    /// Defaults to <see cref="SecurityDatabaseProvider.SqliteInMemory"/>.
    /// </summary>
    public SecurityDatabaseProvider DatabaseProvider { get; set; } = SecurityDatabaseProvider.SqliteInMemory;

    /// <summary>
    /// Gets or sets an optional host environment name override (for example <c>Production</c> or <c>Staging</c>)
    /// applied to the web host before startup. When <see langword="null"/>, the host's default environment is preserved.
    /// </summary>
    public string? EnvironmentName { get; set; }

    /// <summary>
    /// Gets or sets host-level configuration overrides applied via <c>IWebHostBuilder.UseSetting(key, value)</c>
    /// before the target application's startup and service registration execute, ensuring startup feature flags
    /// (such as <c>EventBus:Enabled = "false"</c>) are visible during DI registration.
    /// </summary>
    public IDictionary<string, string?> HostConfigurationOverrides { get; set; } =
        new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets the optional file path to <c>security-baseline.json</c> for suppressing eligible static findings.
    /// </summary>
    public string? BaselineFilePath { get; set; }

    /// <summary>
    /// Gets or sets the optional file path where the consolidated SARIF v2.1.0 JSON report will be written.
    /// </summary>
    public string? SarifOutputPath { get; set; }

    /// <summary>
    /// Gets or sets the optional file path where the self-contained HTML executive security report will be written.
    /// </summary>
    public string? HtmlReportOutputPath { get; set; }

    /// <summary>
    /// Gets or sets the optional file path where the canonical developer-ready <c>summary.json</c> report will be written
    /// (including <c>category</c>, <c>isDevViewIncluded</c>, <c>devViewExclusionReason</c>, <c>affectedEndpoints</c>,
    /// <c>coverage.disclosure</c>, and <c>devViewFindings</c>). When omitted but <see cref="SarifOutputPath"/> or
    /// <see cref="HtmlReportOutputPath"/> is configured, a sibling <c>*.summary.json</c> file is automatically exported.
    /// </summary>
    public string? SummaryOutputPath { get; set; }

    /// <summary>
    /// Gets or sets the optional directory path where auto-generated finding reproducer artifacts
    /// (<c>reproduce.http</c>, <c>reproduce.sh</c>, and <c>SecurityRegressionReproducerTests.cs</c>)
    /// will be written when blocking failures exist.
    /// </summary>
    public string? ReproducerOutputDirectory { get; set; }

    /// <summary>
    /// Gets or sets the base URL used in generated <c>.http</c> and <c>curl</c> reproducer artifacts.
    /// Defaults to <c>http://localhost:5000</c>.
    /// </summary>
    public string ReproducerBaseUrl { get; set; } = "http://localhost:5000";

    /// <summary>
    /// Gets or sets a value indicating whether the 1-at-a-time validation boundary HTTP mutation runner executes.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableBoundaryValidationRunner { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether an optional <see cref="ISecuritySuiteEnterprisePlugin"/> registered
    /// in DI (or discovered via <c>Muonroi.SecurityTesting.Enterprise</c>) is automatically invoked.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableEnterprisePluginIfRegistered { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum number of 1-at-a-time boundary mutations executed per endpoint.
    /// Defaults to <c>30</c>.
    /// </summary>
    public int MaxBoundaryMutationsPerEndpoint { get; set; } = 30;

    /// <summary>
    /// Gets or sets default HTTP request headers attached to clients created by the security test host.
    /// </summary>
    public IReadOnlyDictionary<string, string> DefaultHeaders { get; set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets the Docker image used when <see cref="DatabaseProvider"/> is <see cref="SecurityDatabaseProvider.PostgreSqlTestcontainer"/>.
    /// Defaults to <c>postgres:16-alpine</c>.
    /// </summary>
    public string PostgreSqlContainerImage { get; set; } = "postgres:16-alpine";

    /// <summary>
    /// Gets or sets the Docker image used when <see cref="DatabaseProvider"/> is <see cref="SecurityDatabaseProvider.MsSqlTestcontainer"/>.
    /// Defaults to <c>mcr.microsoft.com/mssql/server:2022-latest</c>.
    /// </summary>
    public string MsSqlContainerImage { get; set; } = "mcr.microsoft.com/mssql/server:2022-latest";

    /// <summary>
    /// Gets or sets an optional explicit <see cref="ISecurityDatabaseContainerProvider"/> used when
    /// <see cref="DatabaseProvider"/> is <see cref="SecurityDatabaseProvider.PostgreSqlTestcontainer"/> or
    /// <see cref="SecurityDatabaseProvider.MsSqlTestcontainer"/>. When <see langword="null"/>, the host attempts
    /// to auto-discover a provider from <c>Muonroi.SecurityTesting.Testcontainers</c>.
    /// </summary>
    public ISecurityDatabaseContainerProvider? DatabaseContainerProvider { get; set; }

    /// <summary>
    /// Gets the list of explicit <see cref="ISecurityHostCustomizer"/> instances applied to the in-process
    /// test host during <c>ConfigureTestServices</c>.
    /// </summary>
    public IList<ISecurityHostCustomizer> HostCustomizers { get; } = [];

    /// <summary>
    /// Gets or sets the security audit profile controlling which posture rules and multi-tenant probes are enforced.
    /// Defaults to <see cref="SecurityAuditProfile.MuonroiEnterprise"/>.
    /// </summary>
    public SecurityAuditProfile Profile { get; set; } = SecurityAuditProfile.MuonroiEnterprise;

    /// <summary>
    /// Gets or sets an optional pluggable <see cref="ISecurityAuthAdapter"/> used to authenticate personas
    /// across JWT Bearer, Cookie/Session, API Key, or custom authentication architectures.
    /// </summary>
    public ISecurityAuthAdapter? AuthAdapter { get; set; }

    /// <summary>
    /// Gets the set of custom authentication attribute names (full name, short name, or short name without
    /// the <c>Attribute</c> suffix, matched case-insensitively) recognized as valid endpoint auth gates
    /// so <c>MSEC001</c> is not emitted for non-<c>[Authorize]</c> custom attributes.
    /// </summary>
    public ISet<string> RecognizedAuthAttributeNames { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the set of custom MVC authentication/authorization filter type names (full name or short name,
    /// matched case-insensitively) recognized as valid endpoint auth gates.
    /// </summary>
    public ISet<string> RecognizedAuthFilterTypeNames { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets a value indicating whether static <c>MSEC001</c> missing-auth findings (excluding
    /// <c>[AllowAnonymous]</c> endpoints) are verified behaviorally via an anonymous HTTP probe and downgraded
    /// to <see cref="MSecuritySeverity.Info"/> when the runtime rejects anonymous access with HTTP <c>401</c> or <c>403</c>.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableBehavioralAuthVerification { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether global authentication middleware protects all endpoints
    /// that do not explicitly apply <c>[AllowAnonymous]</c> or <see cref="MPublicEndpointAttribute"/>.
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool GlobalAuthMiddlewareEnabled { get; set; }

    /// <summary>
    /// Gets the list of custom <see cref="ISecurityAttackScenario"/> probes (for example domain race conditions,
    /// privilege escalation, or workflow checks) executed during Phase 6 of the audit.
    /// </summary>
    public IList<ISecurityAttackScenario> CustomScenarios { get; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether built-in OSS business-logic attack packs
    /// (<c>WebhookForgeryAndReplayScenario</c> / <c>MSEC203</c> and <c>BulkAmplificationAndRateLimitScenario</c> / <c>MSEC205</c>)
    /// execute automatically against matching endpoints.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableBuiltInBusinessLogicPacks { get; set; } = true;

    /// <summary>
    /// Gets or sets the default simultaneous concurrency burst size used by race-condition attack probes (<c>MSEC201</c>).
    /// Defaults to <c>8</c>.
    /// </summary>
    public int RaceConditionBurstSize { get; set; } = 8;

    /// <summary>
    /// Gets or sets the number of items sent in a single bulk/batch amplification probe (<c>MSEC205</c>).
    /// Defaults to <c>250</c>.
    /// </summary>
    public int BulkAmplificationItemCount { get; set; } = 250;

    /// <summary>
    /// Gets the list of custom <see cref="ISecurityIastProbe"/> sink probes executed during Phase 7 of the audit.
    /// </summary>
    public IList<ISecurityIastProbe> CustomIastProbes { get; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether built-in OSS IAST sink probes
    /// (<c>DeserializationAndNestingProbe</c> / <c>MSEC111</c>,
    /// <c>SignalRHubAuthorizationProbe</c> / <c>MSEC112</c>, and
    /// <c>OpenRedirectAndHeadersProbe</c> / <c>MSEC113</c>) execute automatically.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableBuiltInSinkProbes { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether <c>OpenRedirectAndHeadersProbe</c> (<c>MSEC113</c>)
    /// enforces strict security response headers (<c>X-Content-Type-Options: nosniff</c> and
    /// <c>X-Frame-Options</c> / <c>Content-Security-Policy</c> <c>frame-ancestors</c>).
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool EnforceStrictSecurityHeaders { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether deep runtime simulation modules
    /// (<c>MSEC301</c>–<c>MSEC308</c>) and pipeline lifecycle instrumentation are enabled.
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool EnableDeepRuntimeSimulation { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="SecurityDatabaseProvider.AutoDetectContainer"/>
    /// (and container providers) must fail fast with <see cref="InvalidOperationException"/> when no matching
    /// <see cref="ISecurityDatabaseContainerProvider"/> is available or Docker cannot start, rather than falling back to SQLite.
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool RequireRealDatabaseContainer { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether deep runtime simulation is permitted to run against a non-local
    /// database connection string when <see cref="DatabaseProvider"/> is <see cref="SecurityDatabaseProvider.UseApplicationDefault"/>.
    /// Defaults to <see langword="false"/> (fail-closed sandbox guard).
    /// </summary>
    public bool AllowNonLocalDatabase { get; set; }

    /// <summary>
    /// Gets or sets the 64-bit PRNG seed governing combinatorial deep simulation and coverage-guided fuzz flows.
    /// Defaults to <c>0UL</c>, which auto-generates a fresh cryptographic non-zero 64-bit seed per run
    /// (unless overridden by the <c>MUONROI_SECURITY_SEED</c> environment variable). Set any non-zero value
    /// to pin deterministic replay.
    /// </summary>
    public ulong SimulationSeed { get; set; }

    /// <summary>
    /// Resolves a non-zero 64-bit simulation seed: returns <paramref name="configuredSeed"/> when non-zero,
    /// otherwise checks the <c>MUONROI_SECURITY_SEED</c> environment variable (hex <c>0x...</c> or decimal),
    /// and otherwise generates a fresh cryptographic non-zero 64-bit seed via <see cref="RandomNumberGenerator"/>.
    /// </summary>
    /// <param name="configuredSeed">Configured seed from <see cref="SimulationSeed"/> (<c>0UL</c> for auto-generation).</param>
    /// <returns>A guaranteed non-zero 64-bit simulation seed.</returns>
    public static ulong ResolveOrGenerateSimulationSeed(ulong configuredSeed)
        => SimulationSeedResolver.ResolveOrGenerate(configuredSeed);

    /// <summary>
    /// Gets or sets the wall-clock execution budget for deep runtime simulation.
    /// Defaults to 15 minutes.
    /// </summary>
    public TimeSpan SimulationTimeBudget { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Gets or sets the maximum number of HTTP requests executed during deep runtime simulation.
    /// Defaults to <c>2000</c>.
    /// </summary>
    public int MaxSimulationRequests { get; set; } = 2000;

    /// <summary>
    /// Gets or sets the maximum multi-step chain depth explored by combinatorial API flow simulation.
    /// Defaults to <c>4</c>.
    /// </summary>
    public int MaxFlowDepth { get; set; } = 4;

    /// <summary>
    /// Gets or sets a value indicating whether <c>InsideOutDifferentialOracle</c> (<c>MSEC304</c>)
    /// flags <c>4xx</c>/<c>5xx</c> responses missing a JSON or ProblemDetails <c>Content-Type</c>.
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool EnableStrictRestContractChecks { get; set; }

    /// <summary>
    /// Gets or sets an optional file path where the deep simulation resource/flow graph artifact will be written.
    /// </summary>
    public string? GraphOutputPath { get; set; }

    /// <summary>
    /// Gets the list of explicit <see cref="SecurityResourceFlowLink"/> hints connecting producer response fields
    /// to consumer parameters when FK-less schemas cannot be linked by naming convention.
    /// </summary>
    public IList<SecurityResourceFlowLink> ResourceFlowLinks { get; } = [];

    /// <summary>
    /// Gets the list of custom <see cref="ISecurityDeepSimulationModule"/> modules executed when
    /// <see cref="EnableDeepRuntimeSimulation"/> is enabled.
    /// </summary>
    public IList<ISecurityDeepSimulationModule> CustomSimulationModules { get; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether IL constant and branch-seed extraction (<c>MSEC307</c>) executes
    /// during deep runtime simulation to drive inputs into internal <c>if</c>/<c>switch</c> branches.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableIlBranchSeedFuzzing { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum number of IL branch-seeded probes executed per endpoint during deep runtime simulation.
    /// Defaults to <c>12</c>.
    /// </summary>
    public int MaxBranchSeedProbesPerEndpoint { get; set; } = 12;

    /// <summary>
    /// Gets or sets a value indicating whether Tier A deterministic time-budgeted adaptive random walk executes
    /// after canonical C1–C6 flow templates during deep runtime simulation.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableAdaptiveRandomWalk { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum number of Tier A adaptive random-walk multi-step chains executed during deep runtime simulation.
    /// Defaults to <c>24</c> for fast CI runs; increase alongside <see cref="SimulationTimeBudget"/> for extended nightly fuzzing.
    /// </summary>
    public int MaxAdaptiveWalkChains { get; set; } = 24;

    /// <summary>
    /// Gets or sets the Docker image used when auto-detected or configured for a MySQL database container.
    /// Defaults to <c>mysql:8.4</c>.
    /// </summary>
    public string MySqlContainerImage { get; set; } = "mysql:8.4";

    /// <summary>
    /// Gets or sets a value indicating whether deep runtime simulation resets mutable relational database tables
    /// between Tier A adaptive random-walk chains to prevent state pollution during long-running nightly fuzzing.
    /// Defaults to <see langword="false"/> for fast CI runs.
    /// </summary>
    public bool EnablePerFlowDatabaseReset { get; set; }

    /// <summary>
    /// Gets or sets an optional working-set memory watchdog limit in megabytes for long-running nightly deep simulations.
    /// When greater than <c>0</c>, the simulator triggers GC + transcript trimming and halts gracefully with a checkpoint
    /// if memory usage remains above this threshold. Defaults to <c>0</c> (disabled).
    /// </summary>
    public long MaxSimulationWorkingSetMb { get; set; }

    /// <summary>
    /// Gets or sets an optional JSON file path where periodic deep simulation checkpoints (seed, executed chains,
    /// findings, and shrunk transcripts) are atomically persisted during long-running fuzz sessions.
    /// </summary>
    public string? SimulationCheckpointOutputPath { get; set; }

    /// <summary>
    /// Gets or sets the number of executed flow chains between automatic checkpoint flushes when
    /// <see cref="SimulationCheckpointOutputPath"/> is configured. Defaults to <c>50</c>.
    /// </summary>
    public int SimulationCheckpointIntervalChains { get; set; } = 50;

    /// <summary>
    /// Gets or sets a value indicating whether the continuous coverage-guided fuzz engine
    /// (<c>CoverageGuidedFuzzEngine</c>, <c>MSEC307</c>) runs after static IL branch-seed extraction,
    /// evolving a corpus of inputs that discover new execution/branch signatures until the iteration or time budget expires.
    /// Defaults to <see langword="true"/> when deep runtime simulation is enabled.
    /// </summary>
    public bool EnableCoverageGuidedFuzzing { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum number of continuous coverage-guided fuzz iterations executed across endpoints.
    /// Defaults to <c>64</c> for fast CI runs; raise to <c>50_000+</c> with a multi-hour <see cref="SimulationTimeBudget"/>
    /// for extended nightly fuzz campaigns.
    /// </summary>
    public int MaxCoverageFuzzIterations { get; set; } = 64;

    /// <summary>
    /// Gets or sets an optional latency anomaly threshold in milliseconds during coverage-guided fuzzing
    /// to flag algorithmic complexity / CPU or delay DoS vectors (<c>CWE-400</c>). Defaults to <c>0</c> (disabled).
    /// </summary>
    public int MaxLatencyAnomalyMilliseconds { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether single-API boundary mutation extraction also synthesizes
    /// 2-way pairwise multi-field combinations (e.g., inverted date/numeric ranges) and non-pagination query/route fuzzing.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnablePairwiseMultiFieldMutations { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether <c>SecurityAuditOrchestrator</c> automatically runs
    /// <c>VirtualGrpcDownstreamVerifier</c> (<c>MSEC305</c>/<c>MSEC306</c>) during deep runtime simulation whenever
    /// a <c>VirtualGrpcDownstreamHandler</c> is registered in DI. Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableAutoGrpcDownstreamVerification { get; set; } = true;

    /// <summary>
    /// Gets the list of table names (case-insensitive) preserved when <see cref="EnablePerFlowDatabaseReset"/> clears
    /// mutable database tables between flows (for example startup-seeded master tables such as <c>"SigningKeys"</c>).
    /// </summary>
    public IList<string> PreservedTablesOnReset { get; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether PostgreSQL per-flow database reset uses a snapshot template database
    /// (<c>CREATE DATABASE ... TEMPLATE</c>) captured after startup seeding instead of <c>TRUNCATE TABLE</c>.
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool UsePostgreSqlTemplateReset { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether <c>MuonroiSecurityWebAppFactory</c> automatically neutralizes
    /// external network-bound hosted services and virtualizes external infrastructure interfaces
    /// (Redis, Kafka, RabbitMQ, MinIO, S3, Dapper cache providers, session/runtime-config providers, backplanes)
    /// using pure-BCL <c>DispatchProxy</c> doubles so enterprise apps boot with zero manual test stubs.
    /// Defaults to <see langword="false"/> for standard <c>RunAsync</c> and <see langword="true"/> for
    /// <c>AspNetSecurityAudit.RunDeepSimulationAsync</c>.
    /// </summary>
    public bool AutoVirtualizeExternalDependencies { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether <c>MuonroiSecurityWebAppFactory</c> automatically attaches a
    /// <c>VirtualGrpcDownstreamHandler</c> when none is explicitly registered, intercepting outbound HTTP/2
    /// <c>Grpc.Net.ClientFactory</c> calls in-process and enabling automatic <c>MSEC305</c>/<c>MSEC306</c> auditing.
    /// Defaults to <see langword="false"/> for standard <c>RunAsync</c> and <see langword="true"/> for
    /// <c>AspNetSecurityAudit.RunDeepSimulationAsync</c>.
    /// </summary>
    public bool AutoVirtualizeGrpcDownstreams { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether inbound gRPC server security auditing
    /// (<c>GrpcServerSecuritySimulationModule</c>, <c>MSEC309</c>–<c>MSEC310</c>) executes during deep runtime simulation.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableGrpcServerSimulation { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether inbound event/queue consumer security auditing
    /// (<c>EventConsumerSecuritySimulationModule</c>, <c>MSEC311</c>–<c>MSEC312</c>) executes during deep runtime simulation.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableEventConsumerSimulation { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether background job execution security auditing
    /// (<c>BackgroundJobSecuritySimulationModule</c>, <c>MSEC313</c>) executes during deep runtime simulation.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableBackgroundJobSimulation { get; set; } = true;

    /// <summary>
    /// Gets or sets the minimum severity required for an unsuppressed finding to fail <see cref="MSecurityAuditReport.HasBlockingFailures"/>.
    /// Defaults to <see cref="MSecuritySeverity.Low"/> so <see cref="MSecuritySeverity.Info"/> advisories never block releases.
    /// </summary>
    public MSecuritySeverity MinimumBlockingSeverity { get; set; } = MSecuritySeverity.Low;

    /// <summary>
    /// Gets the list of additional table-name patterns (case-insensitive substrings, separators
    /// ignored) whose writes are passive log/audit/telemetry journaling rather than substantive
    /// mutations, on top of the built-in Wave 15 patterns (<c>SystemLogs</c>, <c>AuditLogs</c>,
    /// <c>RequestLog*</c>, <c>Journal*</c>, telemetry/observability/inbox/outbox infrastructure,
    /// ...). Use this when the application journals requests into a table with a bespoke name so
    /// correctly rejected probes are not reported as DbWrites mutation leaks.
    /// </summary>
    public IList<string> AdditionalPassiveWriteTablePatterns { get; } = [];

    /// <summary>
    /// Gets the list of exact table names (case-insensitive, schema/quotes ignored) that must
    /// always count as substantive domain state even when they match a built-in passive pattern
    /// (for example an accounting <c>JournalEntries</c> table). These names win over both the
    /// built-in patterns and <see cref="AdditionalPassiveWriteTablePatterns"/>.
    /// </summary>
    public IList<string> SubstantiveWriteTableNames { get; } = [];

    /// <summary>
    /// Gets or sets explicitly declared immutable column names keyed by resource family (case-insensitive)
    /// used by Law 4 protected-state mutation evaluation to distinguish forbidden mutations of locked columns
    /// from allowed edits to non-locked metadata columns.
    /// </summary>
    public IDictionary<string, IReadOnlySet<string>> DeclaredImmutableFieldsByResource { get; set; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets explicitly declared mutable user-reference or tenant-reference column/property names keyed by
    /// resource family (case-insensitive) that are legitimately reassignable (for example an assignee or reviewer field)
    /// and must be evaluated as <c>Pass: DeclaredMutableUserReferenceField</c> during C8b ownership hijack checks.
    /// </summary>
    public IDictionary<string, IReadOnlySet<string>> DeclaredMutableUserReferenceFieldsByResource { get; set; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets resource family names (case-insensitive) that are intentionally shared across tenants
    /// (for example global lookup tables or cross-tenant reference data).
    /// </summary>
    public ISet<string> SharedTenantResources { get; set; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the set of explicitly declared child-to-parent tenant ownership paths (case-insensitive) confirming
    /// that a required foreign key represents genuine tenant ownership rather than a non-ownership business reference
    /// (for example <c>"TableName.FkColumn-&gt;ParentTable"</c>, <c>"TableName.FkColumn"</c>, or <c>"EntityType.FkProperty"</c>).
    /// Matching paths are promoted from <c>ParentFkUnconfirmed</c> (<see cref="MSecuritySeverity.High"/>) to
    /// <c>ParentFkConfirmedByAppOrUser</c> (<see cref="MSecuritySeverity.Critical"/>).
    /// </summary>
    public ISet<string> DeclaredParentTenantOwnershipPaths { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets explicit role identifiers associated with each <see cref="SecurityPersonaDescriptor"/>
    /// so privilege-escalation and RBAC probes can verify concrete role assignments without guessing.
    /// </summary>
    public IDictionary<SecurityPersonaDescriptor, IReadOnlyList<string>> PersonaRoleIds { get; set; } =
        new Dictionary<SecurityPersonaDescriptor, IReadOnlyList<string>>();

    /// <summary>
    /// Gets or sets explicit mappings from normalized resource family names (case-insensitive) to database table names
    /// used by <c>FlowDataStateOracle</c> when resolving entity row snapshots deterministically.
    /// </summary>
    public IDictionary<string, string> ResourceTableMappings { get; set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets an optional explicitly declared token revocation or logout endpoint identifier
    /// (for example <c>POST /api/v1/auth/end-session</c> or route template <c>/api/v1/auth/end-session</c>)
    /// probed with highest priority (<c>DeclaredRequirement</c>) during C5 live token revocation verification.
    /// </summary>
    public string? TokenRevocationEndpointId { get; set; }

    /// <summary>
    /// Gets or sets optional explicit authenticated endpoint identifiers (for example <c>GET /api/v1/profile</c>
    /// or route template <c>/api/v1/profile</c>) keyed by <see cref="SecurityPersonaDescriptor"/> used first
    /// during operational persona preflight verification.
    /// </summary>
    public IDictionary<SecurityPersonaDescriptor, string> PersonaOperationalCheckEndpoints { get; set; } =
        new Dictionary<SecurityPersonaDescriptor, string>();

    /// <summary>
    /// Gets or sets a value indicating whether the scanner installs a process-wide loopback HTTP/CONNECT block proxy
    /// on <see cref="HttpClient.DefaultProxy"/> and <see cref="System.Net.WebRequest.DefaultWebProxy"/> for the
    /// duration of the audit so external outbound calls that bypass <c>IHttpClientFactory</c> (such as raw
    /// <see cref="HttpClient"/>, raw <see cref="SocketsHttpHandler"/>, or third-party HTTP libraries) never leave
    /// the machine and are recorded with a named reason. Loopback addresses (<c>localhost</c>, <c>127.0.0.1</c>,
    /// <c>[::1]</c>) are bypassed so local test hosts, mesh peers, and Testcontainers continue functioning normally.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool BlockProcessOutboundHttp { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum duration allowed for a single security probe HTTP request before it is aborted.
    /// Once an endpoint accumulates <see cref="MaxTimeoutsPerEndpoint"/> timeouts in total across the audit, it is
    /// recorded as <c>NotEvaluated</c> with reason <c>RequestTimedOut</c> and skipped across all subsequent rules,
    /// packs, and simulation modules. Set to <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/>
    /// to disable per-request timeouts. Defaults to 15 seconds.
    /// </summary>
    public TimeSpan PerRequestTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Gets or sets the maximum total number of per-request timeouts tolerated on a single endpoint across the
    /// entire audit before that endpoint is permanently skipped across all remaining rules, packs, and simulation
    /// modules. Timeout counts are never cleared by intermediate successful responses; earlier findings and verdicts
    /// remain valid. Defaults to <c>2</c> (allowing one cold-start retry).
    /// </summary>
    public int MaxTimeoutsPerEndpoint { get; set; } = 2;

    /// <summary>
    /// Gets or sets an optional absolute path to the target repository or project source tree root.
    /// When specified, <c>MSEC004</c> checked-in config secret scanning only inspects files inside this tree.
    /// When omitted, <c>ApiAnatomyScanner</c> restricts scanning to files inside a verified source tree
    /// (excluding <c>bin</c>/<c>obj</c>, temp/harness directories without a project/git anchor, and git-untracked files).
    /// </summary>
    public string? TargetSourceRootPath { get; set; }
}

/// <summary>
/// Resolves or cryptographically generates a non-zero 64-bit simulation seed for reproducible randomized deep simulation.
/// </summary>
internal static class SimulationSeedResolver
{
    private const string EnvironmentVariableName = "MUONROI_SECURITY_SEED";
    private const ulong NonZeroFallbackSeed = 0x9E3779B97F4A7C15UL;

    /// <summary>
    /// Resolves a pinned non-zero seed from <paramref name="configuredSeed"/>, then from
    /// <c>MUONROI_SECURITY_SEED</c>, or generates a fresh cryptographic non-zero 64-bit seed.
    /// </summary>
    public static ulong ResolveOrGenerate(ulong configuredSeed)
    {
        if (configuredSeed != 0UL)
        {
            return configuredSeed;
        }

        string? envSeed = Environment.GetEnvironmentVariable(EnvironmentVariableName);
        if (TryParseNonZeroSeed(envSeed, out ulong parsedEnvSeed))
        {
            return parsedEnvSeed;
        }

        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        RandomNumberGenerator.Fill(bytes);
        ulong generated = BitConverter.ToUInt64(bytes);
        return generated == 0UL ? NonZeroFallbackSeed : generated;
    }

    /// <summary>
    /// Reads the orchestrator-resolved seed from <see cref="ISecurityTestHostContext.Properties"/> when present,
    /// falling back to <see cref="ResolveOrGenerate(ulong)"/> for standalone module invocations.
    /// </summary>
    public static ulong ResolveForModule(ISecurityTestHostContext hostContext, MuonroiSecurityTestOptions options)
    {
        ArgumentNullException.ThrowIfNull(hostContext);
        ArgumentNullException.ThrowIfNull(options);

        if (hostContext.Properties.TryGetValue(SimulationPropertyKeys.EffectiveSimulationSeed, out object? raw)
            && raw is ulong existingSeed
            && existingSeed != 0UL)
        {
            return existingSeed;
        }

        return ResolveOrGenerate(options.SimulationSeed);
    }

    internal static bool TryParseNonZeroSeed(string? rawSeed, out ulong seed)
    {
        seed = 0UL;
        if (string.IsNullOrWhiteSpace(rawSeed))
        {
            return false;
        }

        string trimmed = rawSeed.Trim();
        if (trimmed.EndsWith("UL", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^2];
        }
        else if (trimmed.EndsWith("U", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("L", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^1];
        }

        bool parsed;
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            parsed = ulong.TryParse(
                trimmed[2..],
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out seed);
        }
        else
        {
            parsed = ulong.TryParse(
                trimmed,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out seed);
        }

        return parsed && seed != 0UL;
    }
}
