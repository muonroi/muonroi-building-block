using System.ComponentModel.DataAnnotations.Schema;
using System.Text.RegularExpressions;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Execution;

/// <summary>
/// Classification of whether an HTTP response payload contains actual domain entity data or only an empty/null/metadata envelope.
/// </summary>
internal enum ResponseDataState
{
    EmptyOrNull = 0,
    NonEmptyData = 1
}

/// <summary>
/// Execution metrics and deduplicated findings returned by <see cref="StatefulCrudAttackRunner"/>.
/// </summary>
/// <param name="Findings">All deduplicated Enterprise runtime and IAST findings (<c>MSEC101</c>–<c>MSEC107</c>).</param>
/// <param name="PersonaProbesExecuted">Total number of persona-based authentication, BFLA, BOLA, and Mass Assignment probes executed.</param>
/// <param name="IastProbesExecuted">Total number of IAST SQL taint, SSRF, and sensitive-leak probes executed.</param>
/// <param name="SeededEntityIds">Optional map of seeded entity identifiers collected during baseline seeding.</param>
/// <param name="UnsupportedPersonas">Optional deduplicated sorted list of personas skipped as unsupported by the active auth adapter.</param>
/// <param name="SkippedRoleGatedEndpoints">Optional deduplicated sorted list of endpoints where <c>AuthorizedOwner</c> received HTTP 403 Forbidden.</param>
/// <param name="OracleVerifications">Optional explicit oracle PASS verification records collected during <c>MSEC101</c> and <c>MSEC103</c> probing.</param>
public sealed record StatefulCrudAttackRunSummary(
    IReadOnlyList<MSecurityFinding> Findings,
    int PersonaProbesExecuted,
    int IastProbesExecuted,
    IReadOnlyDictionary<string, string>? SeededEntityIds = null,
    IReadOnlyList<string>? UnsupportedPersonas = null,
    IReadOnlyList<string>? SkippedRoleGatedEndpoints = null,
    IReadOnlyList<SecurityOracleVerificationRecord>? OracleVerifications = null);

/// <summary>
/// Orchestrates stateful <see cref="ISecurityDataSeeder"/> and producer <c>POST</c> seeding followed by the complete
/// Enterprise attack matrix (<c>MSEC101</c> Broken Auth, <c>MSEC102</c> BFLA, <c>MSEC103</c> Cross-Tenant &amp; Intra-Tenant BOLA,
/// <c>MSEC104</c> Mass Assignment, <c>MSEC105</c> SQL Taint, <c>MSEC106</c> SSRF, and <c>MSEC107</c> Sensitive Data Leak).
/// </summary>
public sealed class StatefulCrudAttackRunner
{
    private static readonly Regex JwtRedactRegex = new(
        @"eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*",
        RegexOptions.Compiled);

    private static readonly Regex SensitiveJsonValueRedactRegex = new(
        @"(""(?:password|secret|token|accessToken|refreshToken|apiKey|authorization|connectionString|clientSecret)""\s*:\s*"")([^""]*)("")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ValidationLengthBetweenRegex = new(
        @"between\s+(\d+)\s+and\s+(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ValidationMinLengthRegex = new(
        @"(?:at\s+least|minimum(?:\s+length)?(?:\s+of)?|min(?:imum)?\s*[:=]?\s*)(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ValidationMaxLengthRegex = new(
        @"(?:(?:at\s+most|no\s+more\s+than|maximum(?:\s+length)?(?:\s+of)?|max(?:imum)?\s*[:=]?\s*|fewer\s+than\s+)(\d+)|must\s+be\s+(\d+)\s+characters?\s+or\s+fewer)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ValidationExactLengthRegex = new(
        @"(?:must\s+be|exactly)\s+(\d+)\s+char(?!s?\s+or\s+(?:fewer|less|more))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const int MaxValidationSelfHealingRetries = 3;
    private const int MaxBusinessErrorSelfHealingRetries = 6;

    private static readonly HashSet<string> VolatileResponseKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "traceId",
        "traceIdentifier",
        "timestamp",
        "timestampUtc",
        "requestId",
        "correlationId",
        "durationMs",
        "elapsedMs",
        "serverTime",
        "utcNow",
        "now",
        "date",
        "generatedAt",
        "generatedAtUtc",
        "nonce",
        "jti",
        "etag"
    };

    private static readonly HashSet<string> VolatileCreationResponseKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "id",
        "entityId",
        "batchId",
        "jobId",
        "taskId",
        "operationId",
        "submissionId",
        "commandId",
        "trackingId",
        "seq",
        "sequence",
        "sequenceNumber",
        "version",
        "versionNumber",
        "pendingVersion",
        "rowVersion",
        "createdAt",
        "createdAtUtc",
        "createdDate",
        "createdDateUtc",
        "updatedAt",
        "updatedAtUtc",
        "modifiedAt",
        "modifiedAtUtc",
        "modifiedDate",
        "modifiedDateUtc",
        "savedAt",
        "savedAtUtc",
        "savedDateUtc",
        "createdBy",
        "modifiedBy",
        "updatedBy",
        "savedBy"
    };

    internal const string OwnerDataStateStructuredErrorEnvelope = "StructuredErrorEnvelope";

    private const string EnvironmentHealthGapsPropertyKey = "Muonroi.SecurityTesting.EnvironmentHealthGaps";

    private const string OwnerBaselineTelemetryPropertyKey = SecurityOwnerBaselineTelemetry.PropertyKey;

    private static readonly HashSet<string> EnvelopeStatusFalseKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "isSuccess",
        "isOK",
        "isOk",
        "succeeded",
        "success",
        "ok"
    };

    private static readonly HashSet<string> StandardRootWrapperKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "data",
        "result",
        "items",
        "value",
        "payload"
    };

    private static readonly HashSet<string> EnvelopeWrapperKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "data",
        "result",
        "value",
        "item",
        "items",
        "payload",
        "records",
        "content"
    };

    private static readonly HashSet<string> EnvelopeCollectionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "items",
        "records",
        "data",
        "results",
        "rows",
        "list",
        "entries",
        "values"
    };

    private static readonly HashSet<string> EnvelopeMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "isSuccess",
        "isOK",
        "isOk",
        "succeeded",
        "success",
        "statusCode",
        "status",
        "code",
        "message",
        "error",
        "errors",
        "errorCode",
        "errorMessages",
        "detail",
        "title",
        "type",
        "instance",
        "traceId",
        "traceIdentifier",
        "requestId",
        "correlationId",
        "timestamp",
        "timestampUtc",
        "utcTime",
        "source",
        "options",
        "durationMs",
        "elapsedMs",
        "meta",
        "metadata",
        "totalCount",
        "totalRecords",
        "totalItems",
        "total",
        "count",
        "page",
        "pageIndex",
        "pageNumber",
        "currentPageNumber",
        "currentPage",
        "pageSize",
        "limit",
        "offset",
        "totalPages",
        "hasMore",
        "hasNextPage",
        "hasPreviousPage",
        "hasNext",
        "hasPrevious",
        "nextCursor",
        "previousCursor"
    };

    private static readonly HashSet<string> ZeroExpectedCountKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "totalCount",
        "totalRecords",
        "totalItems",
        "total",
        "count"
    };

    private static readonly HashSet<string> NonResourceActionSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "publish",
        "unpublish",
        "approve",
        "reject",
        "cancel",
        "submit",
        "activate",
        "deactivate",
        "archive",
        "restore",
        "confirm",
        "complete",
        "close",
        "reopen",
        "lock",
        "unlock",
        "pending",
        "status",
        "summary",
        "export",
        "import",
        "validate",
        "preview",
        "clone",
        "copy",
        "sync",
        "reset",
        "retry",
        "resend",
        "verify",
        "revoke",
        "enable",
        "disable"
    };

    private static readonly HashSet<string> SessionTerminatingActionSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "logout",
        "log-out",
        "signout",
        "sign-out",
        "logoff",
        "log-off",
        "end-session",
        "invalidate-session"
    };

    private static readonly HashSet<string> DestructiveActionSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "discard",
        "archive",
        "revoke",
        "cancel",
        "close",
        "delete",
        "remove",
        "purge",
        "deactivate",
        "terminate",
        "void",
        "expire",
        "destroy",
        "lock",
        "disable",
        "reset",
        "renew",
        "logout",
        "log-out",
        "signout",
        "sign-out",
        "logoff",
        "log-off",
        "end-session",
        "invalidate-session"
    };

    private static readonly HashSet<string> DestructiveCompoundActionPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "lock",
        "deactivate",
        "delete",
        "remove",
        "purge",
        "terminate",
        "revoke",
        "discard",
        "archive",
        "destroy",
        "disable",
        "reset",
        "renew"
    };

    private static readonly string[] BodyIdCrossTenantDenialCodeTokens =
    [
        "NOT_FOUND",
        "NOTFOUND",
        "FORBIDDEN",
        "UNAUTHORIZED",
        "CROSS_TENANT",
        "TENANT_MISMATCH",
        "ACCESS_DENIED",
        "ACCESSDENIED",
        "INVALID_TENANT",
        "USER_NOT_FOUND",
        "ENTITY_NOT_FOUND",
        "PERMISSION_DENIED",
        "NOT_ACCESS",
        "NOTACCESS",
        "NO_ACCESS",
        "NOACCESS",
        "PERMISSIONDENIED",
        "NOT_EXIST",
        "NOTEXIST",
        "DOES_NOT_EXIST",
        "DOESNOTEXIST",
        "CANNOT_EDIT",
        "CANNOTEDIT",
        "NOT_YOURSELF",
        "NOTYOURSELF",
        "NOT_OWNER",
        "NOTOWNER",
        "OWNERSHIP",
        "NO_PERMISSION",
        "NOPERMISSION",
        "INVALID_USER",
        "INVALIDUSER",
        "CANNOT_FIND",
        "CANNOTFIND",
        "NO_SUCH",
        "NOSUCH"
    ];

    private static readonly string[] ExplicitOwnershipDenialPhrases =
    [
        "cannot manage this",
        "cannot delete data that does not belong",
        "does not belong to you",
        "not belong to you",
        "does not belong to",
        "cannot modify this",
        "cannot update data that does not belong",
        "not allowed to manage",
        "not allowed to delete",
        "not allowed to modify",
        "not allowed to update",
        "permission denied",
        "you do not have permission",
        "not authorized to manage",
        "not authorized to delete",
        "not authorized to modify",
        "not authorized to update",
        "not authorized to access"
    ];

    private static readonly string[] NotFoundErrorMessagePhrases =
    [
        "not found",
        "không tìm thấy",
        "khong tim thay",
        "does not exist",
        "not_found",
        "record not found",
        "entity not found",
        "cannot find",
        "no such",
        "does not existed",
        "not exist"
    ];

    private static readonly HashSet<string> SyntheticPlaceholderEntityIds = new(StringComparer.OrdinalIgnoreCase)
    {
        EndpointPayloadSynthesizer.DefaultDisposableEntityGuid,
        "44444444-4444-4444-4444-444444444444",
        "22222222-2222-2222-2222-222222222222",
        "seed-1"
    };

    private static readonly string[] DuplicateOrCollisionErrorTokens =
    [
        "EXISTED",
        "ALREADYEXIST",
        "ALREADY_EXIST",
        "ALREADYINUSE",
        "ALREADY_IN_USE",
        "DUPLICATE",
        "UNIQUECONSTRAINT",
        "UNIQUE_CONSTRAINT",
        "CONFLICT",
        "ALREADYTAKEN",
        "ALREADY_TAKEN",
        "ALREADYREGISTERED",
        "ALREADY_REGISTERED"
    ];

    private static readonly string[] NegativeExistenceDenialTokens =
    [
        "NOTEXIST",
        "NOT_EXIST",
        "DOESNOTEXIST",
        "DOES_NOT_EXIST",
        "NOTFOUND",
        "NOT_FOUND",
        "CANNOTFIND",
        "CANNOT_FIND",
        "NOSUCH",
        "NO_SUCH",
        "NONEXISTENT",
        "NON_EXISTENT"
    ];

    private static readonly HashSet<string> GenericEnvelopeErrorCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ERROR",
        "FAIL",
        "FAILED",
        "UNKNOWN",
        "FALSE"
    };

    private static readonly HashSet<string> AuthPlumbingPeerCallLeafNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "VerifyToken",
        "VerifyFeature",
        "ValidateToken",
        "Introspect",
        "CheckPermission",
        "CheckAuth",
        "Authorize",
        "GetCurrentUser",
        "GetSession",
        "RefreshToken",
        "VerifyTenant",
        "VerifyTenantInfo"
    };

    private static readonly string[] AuthPlumbingVerbPrefixes =
    [
        "Verify",
        "Validate",
        "Check",
        "Authorize"
    ];

    private static readonly string[] AuthPlumbingNounTokens =
    [
        "Token",
        "Feature",
        "Permission",
        "Role",
        "Access",
        "Auth",
        "Session",
        "Tenant",
        "Claim"
    ];

    private static readonly string[] MutatingPeerCallVerbPrefixes =
    [
        "Set",
        "Update",
        "Create",
        "Delete",
        "Remove",
        "Reset",
        "Clear",
        "Revoke",
        "Lock",
        "Unlock",
        "Insert",
        "Patch",
        "Write",
        "Save",
        "Modify",
        "Apply",
        "Commit",
        "Record",
        "Increment",
        "Decrement",
        "Mark",
        "Toggle",
        "Disable",
        "Enable",
        "Deactivate",
        "Activate"
    ];

    private static readonly HashSet<string> ResponseEnvelopeMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "isSuccess",
        "success",
        "succeeded",
        "ok",
        "isOk",
        "statusCode",
        "status",
        "message",
        "errorMessage",
        "code",
        "errorCode",
        "traceId",
        "traceIdentifier",
        "timestamp",
        "timestampUtc",
        "requestId",
        "correlationId",
        "errors",
        "errorMessages",
        "error",
        "detail",
        "title",
        "type",
        "instance"
    };

    private static readonly HashSet<string> BenignAckDataStrings = new(StringComparer.OrdinalIgnoreCase)
    {
        "true",
        "false",
        "ok",
        "success",
        "succeeded",
        "done",
        "updated",
        "deleted",
        "accepted"
    };

    private static readonly HashSet<string> LoginOrDisplayIdentifierKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "username",
        "email",
        "emailAddress",
        "phone",
        "phoneNo",
        "phoneNumber",
        "mobile",
        "mobileNo",
        "mobileNumber"
    };

    private static readonly HashSet<string> BodyEntityIdentifierExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "id",
        "userId",
        "accountId",
        "targetUserId",
        "entityId",
        "resourceId",
        "ownerId",
        "memberId",
        "customerId",
        "orderId",
        "profileId",
        "recordId",
        "objectId",
        "itemId",
        "documentId"
    };

    private static readonly string[] AuthRejectionCodeTokens =
    [
        "AUTH",
        "UNAUTHORIZED",
        "UNAUTHENTICATED",
        "FORBIDDEN",
        "TOKEN",
        "SESSION",
        "EXPIRED",
        "REVOKED",
        "INVALID_CREDENTIALS"
    ];

    private static readonly string[] ExactCollectionIdKeys =
    [
        "id",
        "entityId"
    ];

    private static readonly HashSet<string> NonEntityIdentifierKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "tenantId",
        "siteId",
        "creatorUserId",
        "createdById",
        "lastModifierUserId",
        "modifierUserId",
        "updatedById",
        "deletedUserId",
        "deletedById",
        "correlationId",
        "traceId",
        "requestId"
    };

    private static readonly MethodInfo SnapshotSetGenericMethod =
        typeof(StatefulCrudAttackRunner).GetMethod(
            nameof(SnapshotEntitySetCoreAsync),
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? MGuard.Fail<MethodInfo>($"Internal reflection helper '{nameof(SnapshotEntitySetCoreAsync)}' was not found.");

    private static readonly MethodInfo DiscoverIdGenericMethod =
        typeof(StatefulCrudAttackRunner).GetMethod(
            nameof(DiscoverSeededIdCoreAsync),
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? MGuard.Fail<MethodInfo>($"Internal reflection helper '{nameof(DiscoverSeededIdCoreAsync)}' was not found.");

    private static readonly MethodInfo HarvestFirstDbIdGenericMethod =
        typeof(StatefulCrudAttackRunner).GetMethod(
            nameof(HarvestFirstEntityIdFromDbSetCoreAsync),
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? MGuard.Fail<MethodInfo>($"Internal reflection helper '{nameof(HarvestFirstEntityIdFromDbSetCoreAsync)}' was not found.");

    private static readonly MethodInfo HarvestDbCatalogGenericMethod =
        typeof(StatefulCrudAttackRunner).GetMethod(
            nameof(HarvestEntityCatalogCoreAsync),
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? MGuard.Fail<MethodInfo>($"Internal reflection helper '{nameof(HarvestEntityCatalogCoreAsync)}' was not found.");

    private static readonly MethodInfo EntityExistsByPrimaryKeyGenericMethod =
        typeof(StatefulCrudAttackRunner).GetMethod(
            nameof(EntityExistsByPrimaryKeyCoreAsync),
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? MGuard.Fail<MethodInfo>($"Internal reflection helper '{nameof(EntityExistsByPrimaryKeyCoreAsync)}' was not found.");

    private readonly PersonaTokenMinter _tokenMinter;
    private readonly SecurityProbeCaptureContext _captureContext;
    private readonly DbCommandTaintInterceptor _dbInterceptor;
    private int _iastRateLimitRetrySequence;
    private readonly SsrfHttpSpyStore _ssrfSpyStore;
    private readonly SensitiveLeakLogSpy _sensitiveLeakSpy;
    private readonly InMemoryMessageRouterSpy _messageRouterSpy;
    private readonly InMemoryBackgroundJobSpy _backgroundJobSpy;
    private readonly CausalChainLayerOracle _layerOracle;
    private readonly IOptions<EnterpriseSecurityAuditOptions> _options;
    private readonly IMLog<StatefulCrudAttackRunner>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StatefulCrudAttackRunner"/> class.
    /// </summary>
    /// <param name="tokenMinter">Deterministic 7+1 security persona JWT minter.</param>
    /// <param name="captureContext">Ambient per-probe telemetry coordinator.</param>
    /// <param name="dbInterceptor">EF Core SQL command taint and write interceptor.</param>
    /// <param name="ssrfSpyStore">In-memory outbound HTTP SSRF spy store.</param>
    /// <param name="sensitiveLeakSpy">Multi-sink <see cref="MTraceSensitiveAttribute"/> leak inspector.</param>
    /// <param name="messageRouterSpy">In-memory message router and outbox spy.</param>
    /// <param name="backgroundJobSpy">In-memory background job scheduler spy.</param>
    /// <param name="layerOracle">Causal chain and side-effect layer oracle.</param>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    public StatefulCrudAttackRunner(
        PersonaTokenMinter tokenMinter,
        SecurityProbeCaptureContext captureContext,
        DbCommandTaintInterceptor dbInterceptor,
        SsrfHttpSpyStore ssrfSpyStore,
        SensitiveLeakLogSpy sensitiveLeakSpy,
        InMemoryMessageRouterSpy messageRouterSpy,
        InMemoryBackgroundJobSpy backgroundJobSpy,
        CausalChainLayerOracle layerOracle,
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        _tokenMinter = MGuard.NotNull(tokenMinter);
        _captureContext = MGuard.NotNull(captureContext);
        _dbInterceptor = MGuard.NotNull(dbInterceptor);
        _ssrfSpyStore = MGuard.NotNull(ssrfSpyStore);
        _sensitiveLeakSpy = MGuard.NotNull(sensitiveLeakSpy);
        _messageRouterSpy = MGuard.NotNull(messageRouterSpy);
        _backgroundJobSpy = MGuard.NotNull(backgroundJobSpy);
        _layerOracle = MGuard.NotNull(layerOracle);
        _options = options ?? Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions());
        _logger = logger;
    }

    /// <summary>
    /// Executes stateful seeding and all <c>MSEC101</c>–<c>MSEC107</c> runtime probes against the target <paramref name="hostContext"/>.
    /// </summary>
    /// <param name="hostContext">In-process security test host context.</param>
    /// <param name="graph">Scanned five-layer API security graph.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Summary containing deduplicated findings and probe execution counts.</returns>
    public async Task<StatefulCrudAttackRunSummary> RunAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(hostContext);
        MGuard.NotNull(graph);

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        ISecurityAuthAdapter authAdapter = ResolveAuthAdapter(hostContext, cfg);
        SecurityAuditProfile effectiveProfile = ResolveAuditProfile(hostContext, cfg);
        _captureContext.ResetTelemetry();
        _dbInterceptor.Reset();
        _ssrfSpyStore.Reset();
        _sensitiveLeakSpy.Reset();
        _messageRouterSpy.Reset();
        _backgroundJobSpy.Reset();

        _ = _sensitiveLeakSpy.TrackSensitiveCanary("SensitiveProperty", cfg.SensitiveCanaryValue);

        RunTrackingState runState = new()
        {
            Graph = graph,
            HostContext = hostContext,
            ServiceDescriptors = ExtractServiceDescriptors(hostContext)
        };
        LoadPayloadAndDisposableOverrides(hostContext, cfg, runState, _logger);

        List<MSecurityFinding> findings = [];
        int personaProbes = 0;
        int iastProbes = 0;

        using HttpClient client = hostContext.CreateClient();

        // J4: Resolve and publish protected persona subject IDs BEFORE seeding/DB harvesting so no mutating/destructive
        // probe can ever target a seeded security test persona (owner, low-priv, intra-tenant, or cross-tenant attacker).
        await InitializeProtectedPersonaIdsAsync(
            hostContext,
            client,
            graph,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            cancellationToken);

        // Pre-register any declared [MTraceSensitive] property canaries across all graph endpoints.
        foreach (MApiSecurityEndpointNode ep in graph.Endpoints)
        {
            foreach (string sensitiveProp in EndpointPayloadSynthesizer.CollectSensitivePropertyNames(ep))
            {
                _ = _sensitiveLeakSpy.TrackSensitiveCanary(sensitiveProp, cfg.SensitiveCanaryValue);
            }
        }

        // Phase 1: Stateful Seeding (ISecurityDataSeeder + Producer POST as TenantA_UserA).
        Dictionary<string, string> seededIds = await SeedBaselineEntitiesAsync(
            hostContext,
            client,
            graph,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            findings,
            () => iastProbes++,
            cancellationToken);

        // Partition non-public endpoints into non-destructive vs destructive (DELETE, destructive/session-terminating
        // action routes, and any endpoint dynamically detected in Phase 1 as session-invalidating).
        // Order Phase 2A read-only endpoints (GET/HEAD/OPTIONS) FIRST before mutating endpoints (POST/PUT/PATCH)
        // so read-only endpoints establish a verified 2xx owner session canary before any mutation runs.
        // Destructive MSEC101/MSEC102 probes MUST run AFTER Phase 3 MSEC103 BOLA so valid owner-claim DELETEs
        // cannot destroy seeded entities before cross-tenant/intra-tenant BOLA probes evaluate them.
        List<MApiSecurityEndpointNode> nonPublicEndpoints =
            [.. graph.Endpoints.Where(static ep => !EndpointPayloadSynthesizer.IsPublicEndpoint(ep))];
        List<MApiSecurityEndpointNode> nonDestructiveEndpoints =
        [
            .. nonPublicEndpoints
                .Where(ep => !IsDestructiveEndpoint(ep) && !runState.SessionInvalidatingEndpoints.Contains(ep.EndpointId))
                .OrderBy(static ep => IsReadOnlyHttpMethod(ep.Transport.HttpMethod) ? 0 : 1)
        ];
        List<MApiSecurityEndpointNode> destructiveEndpoints =
        [
            .. nonPublicEndpoints
                .Where(ep => IsDestructiveEndpoint(ep) || runState.SessionInvalidatingEndpoints.Contains(ep.EndpointId))
        ];

        // Phase 2A: Non-destructive MSEC101 (Broken Authentication) & MSEC102 (BFLA).
        foreach (MApiSecurityEndpointNode endpoint in nonDestructiveEndpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string? targetId = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint)
                ? await ResolveTargetEntityIdAsync(endpoint, seededIds, runState, hostContext.Services, cfg, cancellationToken)
                : null;

            personaProbes += await ExecuteBrokenAuthProbesAsync(
                client,
                hostContext.Services,
                endpoint,
                targetId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                findings,
                cancellationToken);

            if (EndpointPayloadSynthesizer.HasRoleOrPermissionRequirements(endpoint))
            {
                personaProbes += await ExecuteBflaProbeAsync(
                    client,
                    hostContext.Services,
                    endpoint,
                    targetId,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    findings,
                    cancellationToken);
            }
        }

        // Phase 3: MSEC103 (Cross-Tenant BOLA + [MOwnerScoped] Intra-Tenant BOLA).
        // Order GET -> non-destructive PUT/PATCH -> destructive DELETE/action routes while seeded entities are alive.
        IOrderedEnumerable<MApiSecurityEndpointNode> bolaEndpoints = nonPublicEndpoints
            .Where(static ep => IsObjectTargetedMethod(ep.Transport.HttpMethod))
            .OrderBy(GetBolaMethodOrder);

        foreach (MApiSecurityEndpointNode endpoint in bolaEndpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool hasEntityRouteParam = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint);
            if (!hasEntityRouteParam && !endpoint.EndpointAuth.IsOwnerScoped)
            {
                continue;
            }

            string? seededEntityId = await ResolveTargetEntityIdAsync(endpoint, seededIds, runState, hostContext.Services, cfg, cancellationToken);
            if (string.IsNullOrWhiteSpace(seededEntityId))
            {
                if (hasEntityRouteParam)
                {
                    RecordUnseededBolaNotEvaluated(endpoint, effectiveProfile, authAdapter, runState);
                }

                continue;
            }

            if (hasEntityRouteParam)
            {
                seededEntityId = await EnsureAliveEntityForProbeAsync(
                    client,
                    hostContext.Services,
                    graph,
                    endpoint,
                    seededEntityId,
                    seededIds,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    findings,
                    cancellationToken);
            }

            personaProbes += await ExecuteBolaProbesAsync(
                client,
                hostContext.Services,
                graph,
                endpoint,
                seededEntityId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                findings,
                cancellationToken);
        }

        // Phase 3B (J5): Generic Body-ID BOLA (MSEC103) for non-public write endpoints without route {id}
        // whose request body accepts writable entity identifiers (userId, accountId, id, targetUserId, etc.).
        List<MApiSecurityEndpointNode> bodyIdBolaEndpoints =
        [
            .. nonPublicEndpoints
                .Where(static ep =>
                    IsMutatingHttpMethod(ep.Transport.HttpMethod) &&
                    !EndpointPayloadSynthesizer.HasEntityRouteParameter(ep) &&
                    HasBodyEntityIdentifierProperty(ep) &&
                    ep.EndpointAuth.RequiresTenantIsolation)
                .OrderBy(static ep => IsDestructiveEndpoint(ep) ? 1 : 0)
        ];

        foreach (MApiSecurityEndpointNode endpoint in bodyIdBolaEndpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            personaProbes += await ExecuteBodyIdBolaProbeAsync(
                client,
                hostContext.Services,
                endpoint,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                findings,
                cancellationToken);

            if (IsDestructiveEndpoint(endpoint))
            {
                _ = await TryRecoverOwnerSessionSafeAsync(
                    authAdapter,
                    hostContext.Services,
                    $"PostDestructiveBodyIdBola:{endpoint.EndpointId}",
                    cancellationToken);
            }
        }

        // Phase 2B: Destructive MSEC101 (Broken Authentication) & MSEC102 (BFLA) after Phase 3 BOLA completes.
        foreach (MApiSecurityEndpointNode endpoint in destructiveEndpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string? targetId = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint)
                ? await ResolveTargetEntityIdAsync(endpoint, seededIds, runState, hostContext.Services, cfg, cancellationToken)
                : null;

            if (!string.IsNullOrWhiteSpace(targetId))
            {
                targetId = await EnsureAliveEntityForProbeAsync(
                    client,
                    hostContext.Services,
                    graph,
                    endpoint,
                    targetId,
                    seededIds,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    findings,
                    cancellationToken);
            }

            personaProbes += await ExecuteBrokenAuthProbesAsync(
                client,
                hostContext.Services,
                endpoint,
                targetId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                findings,
                cancellationToken);

            if (EndpointPayloadSynthesizer.HasRoleOrPermissionRequirements(endpoint))
            {
                personaProbes += await ExecuteBflaProbeAsync(
                    client,
                    hostContext.Services,
                    endpoint,
                    targetId,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    findings,
                    cancellationToken);
            }

            // J4: Verify multi-persona health after destructive endpoints and recover session cleanly if degraded.
            await VerifyAndRecoverPersonaHealthAsync(
                client,
                hostContext.Services,
                endpoint,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken);
        }

        // Phase 4: MSEC104 (Mass Assignment / Over-Posting on POST/PUT/PATCH).
        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!EndpointPayloadSynthesizer.MethodSupportsBody(endpoint.Transport.HttpMethod))
            {
                continue;
            }

            string? targetId = await ResolveTargetEntityIdAsync(endpoint, seededIds, runState, hostContext.Services, cfg, cancellationToken);
            personaProbes += await ExecuteMassAssignmentProbeAsync(
                client,
                hostContext.Services,
                endpoint,
                targetId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                findings,
                cancellationToken);
        }

        // Phase 5: MSEC105 (SQL Taint), MSEC106 (SSRF), and MSEC107 (Sensitive Data Leak) IAST Probes.
        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? targetId = await ResolveTargetEntityIdAsync(endpoint, seededIds, runState, hostContext.Services, cfg, cancellationToken);
            iastProbes += await ExecuteIastSinkProbesAsync(
                client,
                hostContext.Services,
                endpoint,
                targetId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                findings,
                cancellationToken);
        }

        // Ensure downstream deep-simulation modules (MSEC306, MSEC307, CombinatorialFlowMatrixRunner)
        // still have a live AuthorizedOwner session if any endpoint invalidated the session during this run.
        if (runState.SessionInvalidatingEndpoints.Count > 0)
        {
            _ = await TryRecoverOwnerSessionSafeAsync(
                authAdapter,
                hostContext.Services,
                "PostRunSessionRecovery",
                cancellationToken);
        }
        else if (destructiveEndpoints.Count > 0 && runState.VerifiedOwnerSessionCanary is not null)
        {
            await VerifyAndRecoverOwnerSessionCanaryAsync(
                client,
                hostContext.Services,
                triggerEndpoint: null,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken);
        }

        // Merge any asynchronous/out-of-band IAST findings captured globally by interceptors and spies.
        findings.AddRange(_dbInterceptor.Findings);
        findings.AddRange(_ssrfSpyStore.Findings);
        findings.AddRange(_sensitiveLeakSpy.Findings);

        EvaluateSystemicOwnerBaselineErrorEnvelopes(hostContext, runState, findings);

        IReadOnlyList<MSecurityFinding> deduplicated = DeduplicateFindings(findings);
        IReadOnlyList<string> unsupportedPersonas = [.. runState.UnsupportedPersonas.OrderBy(static p => p, StringComparer.Ordinal)];
        IReadOnlyList<string> skippedRoleGatedEndpoints = [.. runState.SkippedRoleGatedEndpoints.OrderBy(static e => e, StringComparer.Ordinal)];

        return new StatefulCrudAttackRunSummary(
            deduplicated,
            personaProbes,
            iastProbes,
            seededIds,
            unsupportedPersonas,
            skippedRoleGatedEndpoints,
            runState.OracleVerifications.AsReadOnly());
    }

    private async Task<Dictionary<string, string>> SeedBaselineEntitiesAsync(
        ISecurityTestHostContext hostContext,
        HttpClient client,
        MApiSecurityGraph graph,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        Action incrementIastProbe,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> seededIds = runState.SeededIds;

        await using (AsyncServiceScope scope = hostContext.Services.CreateAsyncScope())
        {
            IEnumerable<ISecurityDataSeeder> seeders = scope.ServiceProvider.GetServices<ISecurityDataSeeder>();
            foreach (ISecurityDataSeeder seeder in seeders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyDictionary<string, string> customSeeded = await seeder.SeedAsync(
                    scope.ServiceProvider,
                    cfg.TenantAId,
                    cfg.UserAId,
                    cancellationToken);

                string seederSource = seeder.GetType().Name;
                foreach (KeyValuePair<string, string> kvp in customSeeded)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                    {
                        IndexSeededEntityId(seededIds, kvp.Key, kvp.Value);
                        runState.EntitySeedSources[kvp.Value] = seederSource;
                        runState.KnownSeededRealEntityIds.Add(kvp.Value);
                        string? family = kvp.Key.Contains('/', StringComparison.Ordinal)
                            ? EndpointPayloadSynthesizer.InferEndpointResourceFamily(kvp.Key)
                            : EndpointPayloadSynthesizer.NormalizeResourceFamilyKey(kvp.Key);
                        if (!string.IsNullOrWhiteSpace(family))
                        {
                            runState.EntityResourceFamilies.TryAdd(kvp.Value, family);
                        }
                    }
                }
            }
        }

        // Pass 0a: Generic Host + Peer EF Core DbContext entity-ID & scalar-field catalog discovery BEFORE any POST producer
        // so write endpoints receive real non-persona Tenant-A IDs and reference column values on their first attempt.
        await HarvestDbEntityAndFieldCatalogAsync(
            hostContext.Services,
            seededIds,
            cfg,
            runState,
            cancellationToken);

        // Pass 0b: Read-only parameterless GET discovery BEFORE any mutating POST producer so runtime-backed data
        // (Redis/Kafka/Dapper/gRPC peers) and non-PK domain keys (codes, listKeys, taxNos, topicNames, cache keys)
        // are harvested into runState.HarvestedFieldValues and runState.SeededResourceIds before writes run.
        await HarvestReadOnlyGetDiscoveryPassAsync(
            client,
            hostContext.Services,
            graph,
            seededIds,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            cancellationToken);

        // Pass 1: Top-level POST producers without route entity parameters (e.g., POST /api/v1/workspaces).
        List<MApiSecurityEndpointNode> topLevelPostProducers =
        [
            .. graph.Endpoints
                .Where(static ep =>
                    string.Equals(ep.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) &&
                    !EndpointPayloadSynthesizer.HasEntityRouteParameter(ep) &&
                    !IsDestructiveEndpoint(ep))
                .OrderBy(static ep => CountRouteSegments(ep.Transport.RouteTemplate))
        ];

        // Prime a verified 2xx GET owner session canary before Phase 1 sends any non-public POST producer,
        // so even an arbitrarily named session-revoking POST (not named "logout") is caught immediately.
        if (runState.VerifiedOwnerSessionCanary is null &&
            topLevelPostProducers.Any(static ep => !EndpointPayloadSynthesizer.IsPublicEndpoint(ep)))
        {
            await TryPrimeOwnerSessionCanaryAsync(
                client,
                hostContext.Services,
                graph,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken);
        }

        foreach (MApiSecurityEndpointNode endpoint in topLevelPostProducers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsDestructiveEndpoint(endpoint) || runState.SessionInvalidatingEndpoints.Contains(endpoint.EndpointId))
            {
                continue;
            }

            string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
            if (HasExactSeededResource(seededIds, endpoint, basePath))
            {
                continue;
            }

            await TrySeedFromPostProducerAsync(
                hostContext,
                client,
                endpoint,
                basePath,
                parentEntityId: null,
                seededIds,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                findings,
                incrementIastProbe,
                cancellationToken);
        }

        PublishSeededEntityIdsToHostContext(hostContext, seededIds);

        // Pass 2: Nested child POST producers whose parent route segments already have seeded IDs
        // (e.g., POST /api/v1/workspaces/{id}/versions).
        List<MApiSecurityEndpointNode> nestedPostProducers =
        [
            .. graph.Endpoints
                .Where(ep =>
                    string.Equals(ep.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) &&
                    EndpointPayloadSynthesizer.HasEntityRouteParameter(ep) &&
                    !IsDestructiveEndpoint(ep) &&
                    !runState.SessionInvalidatingEndpoints.Contains(ep.EndpointId))
                .OrderBy(static ep => CountEntityRouteParameters(ep.Transport.RouteTemplate))
                .ThenBy(static ep => CountRouteSegments(ep.Transport.RouteTemplate))
        ];

        if (runState.VerifiedOwnerSessionCanary is null &&
            nestedPostProducers.Any(static ep => !EndpointPayloadSynthesizer.IsPublicEndpoint(ep)))
        {
            await TryPrimeOwnerSessionCanaryAsync(
                client,
                hostContext.Services,
                graph,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken);
        }

        foreach (MApiSecurityEndpointNode endpoint in nestedPostProducers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsDestructiveEndpoint(endpoint) || runState.SessionInvalidatingEndpoints.Contains(endpoint.EndpointId))
            {
                continue;
            }
            string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
            string? childResourceSegment = ExtractChildResourceSegment(endpoint.Transport.RouteTemplate);

            if (!string.IsNullOrWhiteSpace(childResourceSegment))
            {
                if (HasExactSeededChildResource(seededIds, endpoint, childResourceSegment))
                {
                    continue;
                }
            }
            else if (HasExactSeededResource(seededIds, endpoint, basePath))
            {
                continue;
            }

            List<(string ParamName, string? PrecedingSegment)> routeParams =
                ExtractRouteParameterPrecedingSegments(endpoint.Transport.RouteTemplate);
            bool allParentsSeeded = routeParams.Count > 0 && routeParams.All(p =>
                TryLookupSeededFamilyId(seededIds, p.PrecedingSegment, out _));

            string? parentEntityId = ResolveSeededEntityIdFromMap(endpoint, seededIds);
            if (!allParentsSeeded && string.IsNullOrWhiteSpace(parentEntityId))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(parentEntityId) && routeParams.Count > 0 &&
                TryLookupSeededFamilyId(seededIds, routeParams[^1].PrecedingSegment, out string resolvedParent))
            {
                parentEntityId = resolvedParent;
            }

            if (string.IsNullOrWhiteSpace(parentEntityId))
            {
                continue;
            }

            await TrySeedFromPostProducerAsync(
                hostContext,
                client,
                endpoint,
                basePath,
                parentEntityId,
                seededIds,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                findings,
                incrementIastProbe,
                cancellationToken);
        }

        // Harvest existing Tenant-A entity IDs from GET collection endpoints (root and nested child collections)
        // for any resource family that does not yet have a seeded ID.
        if (!ShouldSkipPersona(SecurityPersonaDescriptor.AuthorizedOwner, effectiveProfile, authAdapter, runState))
        {
            foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) ||
                    EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint))
                {
                    continue;
                }

                bool hasEntityRouteParam = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint);
                string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);

                if (!hasEntityRouteParam)
                {
                    string? primarySegment = ExtractPrimaryResourceSegment(endpoint.Transport.RouteTemplate);
                    if (string.IsNullOrWhiteSpace(primarySegment) || NonResourceActionSegments.Contains(primarySegment))
                    {
                        continue;
                    }

                    if (HasExactSeededResource(seededIds, endpoint, basePath))
                    {
                        continue;
                    }

                    ProbeExecutionOutcome outcome = await SendProbeAsync(
                        client,
                        hostContext.Services,
                        endpoint,
                        SecurityPersonaKind.AuthorizedOwner,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        targetEntityId: null,
                        tenantRouteOverride: cfg.TenantAId,
                        parameterOverrides: null,
                        propertyOverrides: null,
                        cancellationToken: cancellationToken);

                    if (outcome.WasSkipped || outcome.Response is null)
                    {
                        continue;
                    }

                    using (outcome.Response)
                    {
                        int code = (int)outcome.Response.StatusCode;
                        if (code is >= 200 and < 300)
                        {
                            string? harvestedId = TryHarvestFirstEntityIdFromCollectionResponse(
                                outcome.ResponseBody,
                                primarySegment,
                                _logger);
                            if (!string.IsNullOrWhiteSpace(harvestedId))
                            {
                                RegisterHarvestedEntityForEndpoint(seededIds, endpoint, basePath, harvestedId);
                                runState.EntitySeedSources[harvestedId] = "GetCollectionHarvest";
                                runState.KnownSeededRealEntityIds.Add(harvestedId);
                                string? family = EndpointPayloadSynthesizer.InferEndpointResourceFamily(endpoint.Transport.RouteTemplate)
                                    ?? EndpointPayloadSynthesizer.NormalizeResourceFamilyKey(primarySegment);
                                if (!string.IsNullOrWhiteSpace(family))
                                {
                                    runState.EntityResourceFamilies.TryAdd(harvestedId, family);
                                }
                            }
                        }
                    }
                }
                else
                {
                    // Nested child collection GET (e.g. GET /api/v1/workspaces/{id}/versions): trailing literal child segment
                    // not followed by another entity parameter.
                    string? trailingChildSegment = ExtractTrailingChildCollectionSegment(endpoint.Transport.RouteTemplate);
                    if (string.IsNullOrWhiteSpace(trailingChildSegment) ||
                        HasExactSeededChildResource(seededIds, endpoint, trailingChildSegment))
                    {
                        continue;
                    }

                    List<(string ParamName, string? PrecedingSegment)> routeParams =
                        ExtractRouteParameterPrecedingSegments(endpoint.Transport.RouteTemplate);
                    if (routeParams.Count == 0 || !routeParams.All(p => TryLookupSeededFamilyId(seededIds, p.PrecedingSegment, out _)))
                    {
                        continue;
                    }

                    string? parentId = TryLookupSeededFamilyId(seededIds, routeParams[^1].PrecedingSegment, out string pId)
                        ? pId
                        : null;

                    ProbeExecutionOutcome outcome = await SendProbeAsync(
                        client,
                        hostContext.Services,
                        endpoint,
                        SecurityPersonaKind.AuthorizedOwner,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        targetEntityId: parentId,
                        tenantRouteOverride: cfg.TenantAId,
                        parameterOverrides: null,
                        propertyOverrides: null,
                        cancellationToken: cancellationToken);

                    if (outcome.WasSkipped || outcome.Response is null)
                    {
                        continue;
                    }

                    using (outcome.Response)
                    {
                        int code = (int)outcome.Response.StatusCode;
                        if (code is >= 200 and < 300)
                        {
                            string? harvestedId = TryHarvestFirstEntityIdFromCollectionResponse(
                                outcome.ResponseBody,
                                trailingChildSegment,
                                _logger);
                            if (!string.IsNullOrWhiteSpace(harvestedId))
                            {
                                IndexResourceTokenVariants(seededIds, trailingChildSegment, harvestedId);
                                runState.EntitySeedSources[harvestedId] = "GetCollectionHarvest";
                                runState.KnownSeededRealEntityIds.Add(harvestedId);
                                string? family = EndpointPayloadSynthesizer.InferEndpointResourceFamily(endpoint.Transport.RouteTemplate)
                                    ?? EndpointPayloadSynthesizer.NormalizeResourceFamilyKey(trailingChildSegment);
                                if (!string.IsNullOrWhiteSpace(family))
                                {
                                    runState.EntityResourceFamilies.TryAdd(harvestedId, family);
                                }
                            }
                        }
                    }
                }
            }
        }

        // Generic EF Core DbContext fallback harvester for resource families that have no POST producer
        // (for example entities populated by event consumers or seed migrations).
        await HarvestUnseededFamiliesFromDbContextsAsync(
            hostContext.Services,
            graph,
            seededIds,
            cfg,
            runState,
            cancellationToken);

        PublishSeededEntityIdsToHostContext(hostContext, seededIds);
        return seededIds;
    }

    private static void PublishSeededEntityIdsToHostContext(
        ISecurityTestHostContext hostContext,
        Dictionary<string, string> seededIds)
    {
        hostContext.Properties["Muonroi.SecurityTesting.SeededEntityIds"] =
            new Dictionary<string, string>(seededIds, StringComparer.OrdinalIgnoreCase);
    }

    private async Task TrySeedFromPostProducerAsync(
        ISecurityTestHostContext hostContext,
        HttpClient client,
        MApiSecurityEndpointNode endpoint,
        string basePath,
        string? parentEntityId,
        Dictionary<string, string> seededIds,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        Action incrementIastProbe,
        CancellationToken cancellationToken)
    {
        SecurityPersonaKind seedPersona = EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint)
            ? SecurityPersonaKind.Anonymous
            : SecurityPersonaKind.AuthorizedOwner;

        if (ShouldSkipPersona((SecurityPersonaDescriptor)seedPersona, effectiveProfile, authAdapter, runState))
        {
            return;
        }

        HashSet<string> sensitiveProps = EndpointPayloadSynthesizer.CollectSensitivePropertyNames(endpoint);
        if (sensitiveProps.Count > 0)
        {
            incrementIastProbe();
        }

        bool hasConfiguredOverride =
            runState.OwnerBaselinePayloadOverrides.ContainsKey(endpoint.EndpointId) ||
            runState.OwnerBaselinePayloadOverrides.ContainsKey(endpoint.Transport.RouteTemplate);

        ProbeExecutionOutcome outcome = await SendProbeAsync(
            client,
            hostContext.Services,
            endpoint,
            seedPersona,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: parentEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: null,
            propertyOverrides: null,
            cancellationToken: cancellationToken,
            bypassPayloadOverride: hasConfiguredOverride);

        if (outcome.WasSkipped || outcome.Response is null)
        {
            return;
        }

        HttpStatusCode initialStatus;
        string? initialResponseBody = outcome.ResponseBody;
        bool harvested = false;

        using (outcome.Response)
        {
            _sensitiveLeakSpy.InspectHttpResponseBody(initialResponseBody, endpoint.EndpointId);
            findings.AddRange(outcome.CapturedFindings);

            initialStatus = outcome.Response.StatusCode;
            int code = (int)initialStatus;
            if (code is >= 200 and < 300)
            {
                string? harvestedId = EndpointPayloadSynthesizer.TryHarvestEntityId(outcome.Response, initialResponseBody);
                if (!string.IsNullOrWhiteSpace(harvestedId))
                {
                    (bool verified, bool verificationAttempted) = await VerifyProducerHarvestedEntityAsync(
                        hostContext.Services,
                        client,
                        runState.Graph,
                        endpoint,
                        harvestedId,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        cancellationToken);

                    if (verified || !verificationAttempted)
                    {
                        RegisterHarvestedEntityForEndpoint(seededIds, endpoint, basePath, harvestedId, runState.Graph);
                        runState.EntitySeedSources[harvestedId] = "ProducerPost";
                        if (verified)
                        {
                            runState.VerifiedProducerPostEntityIds.Add(harvestedId);
                            runState.KnownSeededRealEntityIds.Add(harvestedId);
                        }

                        string? inferredFamily = EndpointPayloadSynthesizer.InferEndpointResourceFamily(endpoint.Transport.RouteTemplate);
                        if (!string.IsNullOrWhiteSpace(inferredFamily))
                        {
                            runState.EntityResourceFamilies.TryAdd(harvestedId, inferredFamily);
                        }

                        harvested = true;
                    }
                    else
                    {
                        runState.EntitySeedSources.TryAdd(harvestedId, "ProducerPostUnverified");
                        _logger?.Debug(
                            "[StatefulCrudAttackRunner] Discarded unverified ProducerPost harvested ID '{HarvestedId}' from '{EndpointId}' (neither owner read-back nor local/peer DbContext confirmed entity existence).",
                            harvestedId,
                            endpoint.EndpointId);
                    }
                }
            }
        }

        // J3-3: Bounded validation self-healing retries (up to 3) on HTTP 400/422 mentioning specific failing field names.
        HttpStatusCode currentStatus = initialStatus;
        string? currentResponseBody = initialResponseBody;
        string? lastSentBody = outcome.SentRequestBody;
        Dictionary<string, JsonNode?> accumulatedOverrides = new(StringComparer.OrdinalIgnoreCase);

        for (int attempt = 0; !harvested && attempt < MaxValidationSelfHealingRetries &&
             currentStatus is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity; attempt++)
        {
            Dictionary<string, JsonNode?>? retryOverrides = TryBuildValidationRetryOverrides(
                endpoint,
                cfg,
                currentResponseBody,
                ownerGetResource: null,
                lastSentRequestBody: lastSentBody,
                runState: runState,
                attemptIndex: attempt);

            if (retryOverrides is not { Count: > 0 })
            {
                break;
            }

            if (!MergeValidationRetryOverrides(accumulatedOverrides, retryOverrides))
            {
                break;
            }

            ProbeExecutionOutcome retryOutcome = await SendProbeAsync(
                client,
                hostContext.Services,
                endpoint,
                seedPersona,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: parentEntityId,
                tenantRouteOverride: cfg.TenantAId,
                parameterOverrides: null,
                propertyOverrides: accumulatedOverrides,
                cancellationToken: cancellationToken,
                recordAsOwnerBaseline: true,
                overwriteOwnerBaseline: true,
                bypassPayloadOverride: hasConfiguredOverride);

            if (retryOutcome.WasSkipped || retryOutcome.Response is null)
            {
                break;
            }

            using (retryOutcome.Response)
            {
                _sensitiveLeakSpy.InspectHttpResponseBody(retryOutcome.ResponseBody, endpoint.EndpointId);
                findings.AddRange(retryOutcome.CapturedFindings);

                currentStatus = retryOutcome.Response.StatusCode;
                currentResponseBody = retryOutcome.ResponseBody;
                lastSentBody = retryOutcome.SentRequestBody;

                int retryCode = (int)currentStatus;
                if (retryCode is >= 200 and < 300)
                {
                    string? retryHarvestedId = EndpointPayloadSynthesizer.TryHarvestEntityId(
                        retryOutcome.Response,
                        retryOutcome.ResponseBody);
                    if (!string.IsNullOrWhiteSpace(retryHarvestedId))
                    {
                        (bool retryVerified, bool retryVerificationAttempted) = await VerifyProducerHarvestedEntityAsync(
                            hostContext.Services,
                            client,
                            runState.Graph,
                            endpoint,
                            retryHarvestedId,
                            authAdapter,
                            effectiveProfile,
                            cfg,
                            runState,
                            cancellationToken);

                        if (retryVerified || !retryVerificationAttempted)
                        {
                            RegisterHarvestedEntityForEndpoint(seededIds, endpoint, basePath, retryHarvestedId, runState.Graph);
                            runState.EntitySeedSources[retryHarvestedId] = "ProducerPost";
                            if (retryVerified)
                            {
                                runState.VerifiedProducerPostEntityIds.Add(retryHarvestedId);
                                runState.KnownSeededRealEntityIds.Add(retryHarvestedId);
                            }

                            string? inferredFamily = EndpointPayloadSynthesizer.InferEndpointResourceFamily(endpoint.Transport.RouteTemplate);
                            if (!string.IsNullOrWhiteSpace(inferredFamily))
                            {
                                runState.EntityResourceFamilies.TryAdd(retryHarvestedId, inferredFamily);
                            }

                            runState.SuccessfulSeedOverrides[endpoint.EndpointId] =
                                new Dictionary<string, JsonNode?>(accumulatedOverrides, StringComparer.OrdinalIgnoreCase);
                            harvested = true;
                        }
                        else
                        {
                            runState.EntitySeedSources.TryAdd(retryHarvestedId, "ProducerPostUnverified");
                        }
                    }

                    break;
                }
            }
        }

        // Bounded self-healing retries on HTTP 2xx structured error envelopes (e.g. unique username/config collision,
        // already-assigned entity, or not-found reference) during ProducerPost seeding.
        if (!harvested &&
            (int)currentStatus is >= 200 and < 300 &&
            TryDetectStructuredErrorEnvelope(currentResponseBody, out string? producerEnvErr, _logger))
        {
            string? currentEnvBody = currentResponseBody;
            string? currentEnvSummary = producerEnvErr;

            for (int envAttempt = 0; envAttempt < MaxBusinessErrorSelfHealingRetries; envAttempt++)
            {
                Dictionary<string, JsonNode?>? envPatches = TryBuildBusinessErrorRetryOverrides(
                    endpoint,
                    cfg,
                    currentEnvBody,
                    currentEnvSummary,
                    lastSentBody,
                    runState,
                    envAttempt);

                if (envPatches is not { Count: > 0 } ||
                    !MergeValidationRetryOverrides(accumulatedOverrides, envPatches))
                {
                    break;
                }

                ProbeExecutionOutcome envOutcome = await SendProbeAsync(
                    client,
                    hostContext.Services,
                    endpoint,
                    seedPersona,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId: parentEntityId,
                    tenantRouteOverride: cfg.TenantAId,
                    parameterOverrides: null,
                    propertyOverrides: accumulatedOverrides,
                    cancellationToken: cancellationToken,
                    recordAsOwnerBaseline: true,
                    overwriteOwnerBaseline: true,
                    bypassPayloadOverride: hasConfiguredOverride);

                if (envOutcome.WasSkipped || envOutcome.Response is null)
                {
                    break;
                }

                using (envOutcome.Response)
                {
                    _sensitiveLeakSpy.InspectHttpResponseBody(envOutcome.ResponseBody, endpoint.EndpointId);
                    findings.AddRange(envOutcome.CapturedFindings);

                    currentStatus = envOutcome.Response.StatusCode;
                    currentResponseBody = envOutcome.ResponseBody;
                    currentEnvBody = envOutcome.ResponseBody;
                    lastSentBody = envOutcome.SentRequestBody;

                    int retryCode = (int)currentStatus;
                    if (retryCode is >= 200 and < 300 &&
                        !TryDetectStructuredErrorEnvelope(currentResponseBody, out currentEnvSummary, _logger))
                    {
                        runState.SuccessfulSeedOverrides[endpoint.EndpointId] =
                            new Dictionary<string, JsonNode?>(accumulatedOverrides, StringComparer.OrdinalIgnoreCase);
                        if (!string.IsNullOrWhiteSpace(lastSentBody))
                        {
                            runState.SuccessfulOwnerBodiesByEndpoint[endpoint.EndpointId] = lastSentBody;
                        }

                        string? retryHarvestedId = EndpointPayloadSynthesizer.TryHarvestEntityId(
                            envOutcome.Response,
                            currentResponseBody);
                        if (!string.IsNullOrWhiteSpace(retryHarvestedId))
                        {
                            (bool retryVerified, bool retryVerificationAttempted) = await VerifyProducerHarvestedEntityAsync(
                                hostContext.Services,
                                client,
                                runState.Graph,
                                endpoint,
                                retryHarvestedId,
                                authAdapter,
                                effectiveProfile,
                                cfg,
                                runState,
                                cancellationToken);

                            if (retryVerified || !retryVerificationAttempted)
                            {
                                RegisterHarvestedEntityForEndpoint(seededIds, endpoint, basePath, retryHarvestedId, runState.Graph);
                                runState.EntitySeedSources[retryHarvestedId] = "ProducerPost";
                                if (retryVerified)
                                {
                                    runState.VerifiedProducerPostEntityIds.Add(retryHarvestedId);
                                    runState.KnownSeededRealEntityIds.Add(retryHarvestedId);
                                }

                                string? inferredFamily = EndpointPayloadSynthesizer.InferEndpointResourceFamily(endpoint.Transport.RouteTemplate);
                                if (!string.IsNullOrWhiteSpace(inferredFamily))
                                {
                                    runState.EntityResourceFamilies.TryAdd(retryHarvestedId, inferredFamily);
                                }

                                harvested = true;
                            }
                            else
                            {
                                runState.EntitySeedSources.TryAdd(retryHarvestedId, "ProducerPostUnverified");
                            }
                        }

                        break;
                    }

                    if (retryCode is < 200 or >= 300)
                    {
                        break;
                    }
                }
            }
        }

        // If a configured OwnerBaselinePayloadOverride exists and generic synthesis + validation retry did not
        // reach a valid HTTP 2xx non-error-envelope response, fall back cleanly to the configured override.
        bool producerReachedValid2xx = (int)currentStatus is >= 200 and < 300
            && !TryDetectStructuredErrorEnvelope(currentResponseBody, out _, _logger);
        if (hasConfiguredOverride && !producerReachedValid2xx)
        {
            ProbeExecutionOutcome overrideOutcome = await SendProbeAsync(
                client,
                hostContext.Services,
                endpoint,
                seedPersona,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: parentEntityId,
                tenantRouteOverride: cfg.TenantAId,
                parameterOverrides: null,
                propertyOverrides: null,
                cancellationToken: cancellationToken,
                recordAsOwnerBaseline: true,
                overwriteOwnerBaseline: true,
                bypassPayloadOverride: false);

            if (!overrideOutcome.WasSkipped && overrideOutcome.Response is not null)
            {
                using (overrideOutcome.Response)
                {
                    _sensitiveLeakSpy.InspectHttpResponseBody(overrideOutcome.ResponseBody, endpoint.EndpointId);
                    findings.AddRange(overrideOutcome.CapturedFindings);
                    if ((int)overrideOutcome.Response.StatusCode is >= 200 and < 300 && !harvested)
                    {
                        string? overrideHarvestedId = EndpointPayloadSynthesizer.TryHarvestEntityId(
                            overrideOutcome.Response,
                            overrideOutcome.ResponseBody);
                        if (!string.IsNullOrWhiteSpace(overrideHarvestedId))
                        {
                            RegisterHarvestedEntityForEndpoint(seededIds, endpoint, basePath, overrideHarvestedId, runState.Graph);
                            runState.EntitySeedSources[overrideHarvestedId] = "ProducerPost";
                            runState.KnownSeededRealEntityIds.Add(overrideHarvestedId);
                        }
                    }
                }
            }
        }
    }

    private async Task<(bool Verified, bool VerificationAttempted)> VerifyProducerHarvestedEntityAsync(
        IServiceProvider hostServices,
        HttpClient client,
        MApiSecurityGraph? graph,
        MApiSecurityEndpointNode producerEndpoint,
        string harvestedId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(harvestedId) ||
            SyntheticPlaceholderEntityIds.Contains(harvestedId.Trim()))
        {
            return (false, true);
        }

        bool verificationAttempted = false;

        // Verification Path 1: Owner GET read-back on a sibling GET-by-ID endpoint.
        if (graph is not null)
        {
            MApiSecurityEndpointNode? siblingGet = TryFindSiblingGetEndpoint(graph, producerEndpoint);
            if (siblingGet is not null)
            {
                verificationAttempted = true;
                OwnerBaselineCapture? readBack = await EnsureOwnerBaselineAsync(
                    client,
                    hostServices,
                    siblingGet,
                    harvestedId,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    allowDestructiveDelete: false,
                    cancellationToken,
                    allowValidationRetry: false);

                if (readBack is not null
                    && (int)readBack.StatusCode is >= 200 and < 300
                    && !IsOwnerBaselineStructuredErrorEnvelope(readBack, out _, _logger)
                    && ClassifyResponseDataState(readBack.ResponseBody) == ResponseDataState.NonEmptyData)
                {
                    return (true, true);
                }
            }
        }

        // Verification Path 2: Confirm entity exists in a local DbContext or peer DbContext via SecurityMeshHost.PeerServiceProviders.
        IReadOnlyList<string> resourceFamilies = EndpointPayloadSynthesizer.ResolveResourceFamilyCandidates(
            "id",
            producerEndpoint.Transport.RouteTemplate);
        (bool existsInDb, bool inspectedAnyDb) = await ExistsInAnyLocalOrPeerDbContextAsync(
            hostServices,
            harvestedId,
            resourceFamilies,
            cancellationToken);
        if (existsInDb)
        {
            return (true, true);
        }

        return (false, verificationAttempted || inspectedAnyDb);
    }

    private async Task<(bool Exists, bool InspectedAnyDb)> ExistsInAnyLocalOrPeerDbContextAsync(
        IServiceProvider hostServices,
        string entityId,
        IReadOnlyList<string> resourceFamilies,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entityId))
        {
            return (false, false);
        }

        (bool localExists, bool localInspected) = await ExistsInServiceProviderDbContextsAsync(
            hostServices,
            "LocalHost",
            entityId,
            resourceFamilies,
            cancellationToken);
        if (localExists)
        {
            return (true, true);
        }

        bool inspectedAny = localInspected;
        SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
        if (meshHost is not null)
        {
            foreach (KeyValuePair<string, IServiceProvider> peer in meshHost.PeerServiceProviders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (bool peerExists, bool peerInspected) = await ExistsInServiceProviderDbContextsAsync(
                    peer.Value,
                    $"Peer:{peer.Key}",
                    entityId,
                    resourceFamilies,
                    cancellationToken);
                inspectedAny |= peerInspected;
                if (peerExists)
                {
                    return (true, true);
                }
            }
        }

        return (false, inspectedAny);
    }

    private async Task<(bool Exists, bool InspectedAnyDb)> ExistsInServiceProviderDbContextsAsync(
        IServiceProvider rootServices,
        string providerLabel,
        string entityId,
        IReadOnlyList<string> resourceFamilies,
        CancellationToken cancellationToken)
    {
        bool inspectedAnyDb = false;
        try
        {
            await using AsyncServiceScope scope = rootServices.CreateAsyncScope();
            IReadOnlyList<DbContext> dbContexts = ResolveScopedDbContextsResilient(
                scope.ServiceProvider,
                $"VerifyHarvestedEntity:{providerLabel}");
            if (dbContexts.Count == 0)
            {
                return (false, false);
            }

            inspectedAnyDb = true;
            List<(DbContext Db, IEntityType EntityType, PropertyInfo PkProp, int Priority)> candidates = [];
            foreach (DbContext db in dbContexts)
            {
                foreach (IEntityType entityType in db.Model.GetEntityTypes())
                {
                    if (entityType.IsOwned() || entityType.HasSharedClrType)
                    {
                        continue;
                    }

                    PropertyInfo? pkProp = ResolveSinglePrimaryKeyProperty(entityType);
                    if (pkProp is null || !TryConvertPrimaryKeyValue(entityId, pkProp.PropertyType, out _))
                    {
                        continue;
                    }

                    int priority = 0;
                    string? entityFamily = EndpointPayloadSynthesizer.NormalizeResourceFamilyKey(
                        StripCommonEntitySuffix(entityType.ClrType.Name));
                    string? tableFamily = EndpointPayloadSynthesizer.NormalizeResourceFamilyKey(
                        ResolveRelationalTableName(entityType));

                    foreach (string family in resourceFamilies)
                    {
                        if (EndpointPayloadSynthesizer.AreResourceFamiliesCompatible(entityFamily, family) ||
                            EndpointPayloadSynthesizer.AreResourceFamiliesCompatible(tableFamily, family))
                        {
                            priority = 10;
                            break;
                        }
                    }

                    candidates.Add((db, entityType, pkProp, priority));
                }
            }

            foreach ((DbContext db, IEntityType entityType, PropertyInfo pkProp, int _) in candidates.OrderByDescending(static c => c.Priority))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryConvertPrimaryKeyValue(entityId, pkProp.PropertyType, out object? convertedKey) || convertedKey is null)
                {
                    continue;
                }

                try
                {
                    Task<bool> existsTask = (Task<bool>)(EntityExistsByPrimaryKeyGenericMethod
                        .MakeGenericMethod(entityType.ClrType)
                        .Invoke(null, [db, pkProp, convertedKey, cancellationToken])
                        ?? Task.FromResult(false));

                    if (await existsTask)
                    {
                        return (true, true);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger?.Debug(
                        "[StatefulCrudAttackRunner] Primary-key existence check failed for '{ProviderLabel}' entity '{EntityType}': {Message}",
                        providerLabel,
                        entityType.ClrType.Name,
                        ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Could not inspect DbContexts on '{ProviderLabel}' while verifying entity '{EntityId}': {Message}",
                providerLabel,
                entityId,
                ex.Message);
        }

        return (false, inspectedAnyDb);
    }

    private static bool TryConvertPrimaryKeyValue(string rawId, Type pkType, out object? converted)
    {
        converted = null;
        Type unwrapped = Nullable.GetUnderlyingType(pkType) ?? pkType;

        if (unwrapped == typeof(Guid))
        {
            if (Guid.TryParse(rawId.Trim(), out Guid g) && g != Guid.Empty)
            {
                converted = g;
                return true;
            }

            return false;
        }

        if (unwrapped == typeof(string))
        {
            converted = rawId.Trim();
            return true;
        }

        if (unwrapped == typeof(int) && int.TryParse(rawId.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int i))
        {
            converted = i;
            return true;
        }

        if (unwrapped == typeof(long) && long.TryParse(rawId.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
        {
            converted = l;
            return true;
        }

        return false;
    }

    private static async Task<bool> EntityExistsByPrimaryKeyCoreAsync<TEntity>(
        DbContext db,
        PropertyInfo pkProp,
        object convertedKey,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        List<TEntity> rows = await db.Set<TEntity>()
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Take(250)
            .ToListAsync(cancellationToken);

        foreach (TEntity row in rows)
        {
            object? pkVal = pkProp.GetValue(row);
            if (pkVal is not null && Equals(pkVal, convertedKey))
            {
                return true;
            }
        }

        return false;
    }

    private sealed record DbEntityCatalogHarvestResult(
        List<string> PrimaryKeys,
        List<string> AlternateKeys,
        Dictionary<string, List<string>> FieldValues,
        List<string> ProtectedPersonaRoleIds,
        HashSet<string> AnyUserReferencedRoleIds);

    private async Task HarvestDbEntityAndFieldCatalogAsync(
        IServiceProvider hostServices,
        Dictionary<string, string> seededIds,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        List<(string ProviderLabel, IServiceProvider Services, bool IsPeer)> providersToInspect =
        [
            ("LocalHost", hostServices, false)
        ];

        SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
        if (meshHost is not null)
        {
            foreach (KeyValuePair<string, IServiceProvider> peer in meshHost.PeerServiceProviders)
            {
                providersToInspect.Add(($"Peer:{peer.Key}", peer.Value, true));
            }
        }

        // Collect all catalog entries first so we learn ProtectedRoleIds across all DbContexts before ordering role IDs.
        List<(string Family, string? TableFamily, string EntityClrName, bool IsPeer, DbEntityCatalogHarvestResult Catalog)> harvestedEntries = [];

        HashSet<string> anyUserReferencedRoleIds = new(StringComparer.OrdinalIgnoreCase);

        foreach ((string providerLabel, IServiceProvider providerServices, bool isPeer) in providersToInspect)
        {
            try
            {
                await using AsyncServiceScope scope = providerServices.CreateAsyncScope();
                IConfiguration? config = scope.ServiceProvider.GetService<IConfiguration>();
                IReadOnlyList<ServiceDescriptor> descriptors = isPeer ? [] : runState.ServiceDescriptors;
                ResolvedTenantCandidate tenantCandidate = await ResolveTenantCandidateInScopeAsync(
                    scope.ServiceProvider,
                    config,
                    ResolveEffectiveTenantAId(runState, cfg),
                    descriptors,
                    cancellationToken);

                if (!isPeer)
                {
                    runState.HostTenantCandidateA = tenantCandidate;
                    runState.ConfiguredVictimTenantId = ResolveEffectiveTenantAId(runState, cfg);
                    string? effectiveTenantB = cfg.TenantBId;
                    if (cfg.AuthAdapter is not null)
                    {
                        try
                        {
                            MApiSecurityEndpointNode authSampleEndpoint = runState.Graph?.Endpoints?.FirstOrDefault()
                                ?? new MApiSecurityEndpointNode
                                {
                                    EndpointId = "GET /",
                                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/" }
                                };
                            SecurityAuthEnvelope attackerEnv = await cfg.AuthAdapter.AuthenticateAsync(
                                new SecurityPersonaAuthRequest
                                {
                                    Persona = SecurityPersonaDescriptor.CrossTenantAttacker,
                                    Endpoint = authSampleEndpoint,
                                    HostServices = providerServices,
                                    TenantId = cfg.TenantBId,
                                    HeaderTenantId = cfg.TenantBId,
                                    UserId = cfg.UserBId
                                },
                                cancellationToken);
                            if (attackerEnv.IsSupported)
                            {
                                if (!string.IsNullOrWhiteSpace(attackerEnv.TenantHeaderValue))
                                {
                                    effectiveTenantB = attackerEnv.TenantHeaderValue.Trim();
                                }
                                else if (!string.IsNullOrWhiteSpace(attackerEnv.ClaimTenantId))
                                {
                                    effectiveTenantB = attackerEnv.ClaimTenantId.Trim();
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger?.Debug(
                                "[StatefulCrudAttackRunner] Could not resolve CrossTenantAttacker auth envelope for Tenant B candidate lookup: {Message}",
                                ex.Message);
                        }
                    }

                    runState.ConfiguredAttackerTenantId = effectiveTenantB;
                    if (!string.IsNullOrWhiteSpace(effectiveTenantB) &&
                        !string.Equals(effectiveTenantB, runState.ConfiguredVictimTenantId, StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            await using AsyncServiceScope tenantBScope = providerServices.CreateAsyncScope();
                            IConfiguration? tenantBConfig = tenantBScope.ServiceProvider.GetService<IConfiguration>();
                            ResolvedTenantCandidate resolvedB = await ResolveTenantCandidateInScopeAsync(
                                tenantBScope.ServiceProvider,
                                tenantBConfig,
                                effectiveTenantB,
                                descriptors,
                                cancellationToken);

                            // If configured Tenants list has >= 2 distinct tenants and preferred lookup fell back
                            // to Tenant A (for example default TenantBId="tenant-b"), pick the first distinct tenant.
                            bool sameAsA = string.Equals(resolvedB.EffectiveTenantId, tenantCandidate.EffectiveTenantId, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(resolvedB.EffectiveTenantIdentifier, tenantCandidate.EffectiveTenantIdentifier, StringComparison.OrdinalIgnoreCase);
                            if (sameAsA && tenantBConfig is not null)
                            {
                                List<ConfiguredTenantEntry> allConfigured = ExtractConfiguredTenants(tenantBConfig);
                                ConfiguredTenantEntry? distinctEntry = allConfigured.FirstOrDefault(e =>
                                    !string.Equals(e.Id, tenantCandidate.EffectiveTenantId, StringComparison.OrdinalIgnoreCase)
                                    && !string.Equals(e.Identifier, tenantCandidate.EffectiveTenantIdentifier, StringComparison.OrdinalIgnoreCase));
                                string? distinctKey = FirstNonEmpty(distinctEntry?.Identifier, distinctEntry?.Id);
                                if (!string.IsNullOrWhiteSpace(distinctKey))
                                {
                                    resolvedB = await ResolveTenantCandidateInScopeAsync(
                                        tenantBScope.ServiceProvider,
                                        tenantBConfig,
                                        distinctKey,
                                        descriptors,
                                        cancellationToken);
                                }
                            }

                            runState.HostTenantCandidateB = resolvedB;
                            if (!string.IsNullOrWhiteSpace(resolvedB.EffectiveTenantId))
                            {
                                runState.ConfiguredAttackerTenantId = resolvedB.EffectiveTenantId;
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger?.Debug(
                                "[StatefulCrudAttackRunner] Could not pre-resolve Tenant B candidate '{TenantBId}' for Tier-3 DB isolation bootstrap: {Message}",
                                effectiveTenantB,
                                ex.Message);
                        }
                    }
                }

                BootstrappedTenantScope bootstrappedTenant = ApplyResolvedTenantSynchronouslyInScope(
                    scope.ServiceProvider,
                    tenantCandidate,
                    descriptors);

                try
                {
                    IReadOnlyList<DbContext> dbContexts = ResolveScopedDbContextsResilient(
                        scope.ServiceProvider,
                        $"HarvestDbCatalog:{providerLabel}");
                    if (dbContexts.Count == 0)
                    {
                        continue;
                    }

                    IReadOnlyList<string> acceptedTenantTokens = BuildAcceptedTenantTokens(ResolveEffectiveTenantAId(runState, cfg), tenantCandidate);

                    foreach (DbContext db in dbContexts)
                    {
                        foreach (IEntityType entityType in db.Model.GetEntityTypes())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (entityType.IsOwned() || entityType.HasSharedClrType)
                            {
                                continue;
                            }

                            PropertyInfo? pkProp = ResolveSinglePrimaryKeyProperty(entityType);
                            string? entityFamily = EndpointPayloadSynthesizer.NormalizeResourceFamilyKey(
                                StripCommonEntitySuffix(entityType.ClrType.Name));
                            string? tableName = ResolveRelationalTableName(entityType);
                            string? tableFamily = EndpointPayloadSynthesizer.NormalizeResourceFamilyKey(tableName);

                            string? primaryFamily = !string.IsNullOrWhiteSpace(entityFamily) ? entityFamily : tableFamily;
                            if (string.IsNullOrWhiteSpace(primaryFamily))
                            {
                                continue;
                            }

                            List<PropertyInfo> altKeyProps = ResolveUniqueStringKeyProperties(entityType, pkProp);

                            try
                            {
                                Task<DbEntityCatalogHarvestResult> invokeTask = (Task<DbEntityCatalogHarvestResult>)(HarvestDbCatalogGenericMethod
                                    .MakeGenericMethod(entityType.ClrType)
                                    .Invoke(null, [db, pkProp, altKeyProps, acceptedTenantTokens, runState.ProtectedPersonaIds, cancellationToken])
                                    ?? Task.FromResult(new DbEntityCatalogHarvestResult([], [], new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase), [], new HashSet<string>(StringComparer.OrdinalIgnoreCase))));

                                DbEntityCatalogHarvestResult result = await invokeTask;

                                // Q3: When a Host EF table has 0 rows AND serves read-only GET endpoint(s) with no
                                // sibling POST creator API, synthesize 1 valid row inside the bootstrapped tenant scope
                                // so owner-reach evaluation can resolve real natural keys instead of empty-table 404s.
                                if (cfg.EnableAutoSyntheticEmptyReadOnlyTableSeeding &&
                                    !isPeer &&
                                    result.PrimaryKeys.Count == 0 &&
                                    result.AlternateKeys.Count == 0 &&
                                    runState.Graph is not null &&
                                    TryMatchReadOnlyGetEndpointForEmptyTable(
                                        entityType,
                                        entityFamily,
                                        tableFamily,
                                        runState.Graph,
                                        out HashSet<string> routeParamHints))
                                {
                                    AutoEntityDatabaseSeeder autoSeeder = new();
                                    object? seededRow = await autoSeeder.TrySeedSingleEmptyEntityAsync(
                                        db,
                                        entityType,
                                        ResolveEffectiveTenantAId(runState, cfg),
                                        cfg.UserAId,
                                        routeParamHints,
                                        cancellationToken);

                                    if (seededRow is not null)
                                    {
                                        string seededTableName = tableName ?? entityType.ClrType.Name;
                                        _logger?.Info(
                                            "[StatefulCrudAttackRunner] AutoSyntheticEmptyTableSeed inserted 1 synthetic row into empty read-only EF table '{TableName}' ({EntityType}) for owner-reach evaluation.",
                                            seededTableName,
                                            entityType.ClrType.Name);
                                        runState.AutoSyntheticSeededEntityTypes.Add(entityType.ClrType.Name);
                                        runState.AutoSyntheticSeededTableNames.Add(seededTableName);

                                        Task<DbEntityCatalogHarvestResult> reHarvestTask = (Task<DbEntityCatalogHarvestResult>)(HarvestDbCatalogGenericMethod
                                            .MakeGenericMethod(entityType.ClrType)
                                            .Invoke(null, [db, pkProp, altKeyProps, acceptedTenantTokens, runState.ProtectedPersonaIds, cancellationToken])
                                            ?? Task.FromResult(result));
                                        result = await reHarvestTask;
                                    }
                                }

                                foreach (string protectedRoleId in result.ProtectedPersonaRoleIds)
                                {
                                    runState.ProtectedRoleIds.Add(protectedRoleId);
                                }

                                foreach (string referencedRoleId in result.AnyUserReferencedRoleIds)
                                {
                                    anyUserReferencedRoleIds.Add(referencedRoleId);
                                }

                                if (result.PrimaryKeys.Count > 0 || result.AlternateKeys.Count > 0 || result.FieldValues.Count > 0)
                                {
                                    harvestedEntries.Add((primaryFamily, tableFamily, entityType.ClrType.Name, isPeer, result));
                                }
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                _logger?.Debug(
                                    "[StatefulCrudAttackRunner] DB catalog harvest skipped for {ProviderLabel} entity '{EntityType}': {Message}",
                                    providerLabel,
                                    entityType.ClrType.Name,
                                    ex.Message);
                            }
                        }
                    }
                }
                finally
                {
                    bootstrappedTenant.Dispose();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.Debug(
                    "[StatefulCrudAttackRunner] DB catalog harvest failed on {ProviderLabel}: {Message}",
                    providerLabel,
                    ex.Message);
            }
        }

        // Index harvested IDs (ordering non-protected-role IDs first so disposable roles are picked before persona roles)
        // and non-sensitive scalar field values into runState.
        foreach ((string family, string? tableFamily, string entityClrName, bool isPeer, DbEntityCatalogHarvestResult catalog) in harvestedEntries)
        {
            string seedSource = runState.AutoSyntheticSeededEntityTypes.Contains(entityClrName)
                ? "AutoSyntheticEmptyTableSeed"
                : isPeer
                    ? "PeerDatabaseCatalog"
                    : "DatabaseCatalog";
            bool isRoleFamily = family.Contains("role", StringComparison.OrdinalIgnoreCase);

            IEnumerable<string> orderedPks = isRoleFamily
                ? catalog.PrimaryKeys
                    .OrderBy(id => runState.ProtectedRoleIds.Contains(id) ? 2 : anyUserReferencedRoleIds.Contains(id) ? 1 : 0)
                : catalog.PrimaryKeys;

            foreach (string pk in orderedPks)
            {
                // Populate runState.SeededResourceIds (pure PKs only — never mixed with non-GUID alternate keys!)
                // without prematurely clobbering route-level seededIds so Phase 1 ProducerPost & nested GETs preserve parent-child pairs.
                RegisterCatalogResourceId(runState, seededIds: null, family, pk, seedSource);
                if (!string.IsNullOrWhiteSpace(tableFamily) &&
                    !string.Equals(tableFamily, family, StringComparison.OrdinalIgnoreCase))
                {
                    RegisterCatalogResourceId(runState, seededIds: null, tableFamily, pk, seedSource);
                }
            }

            // Only register string alternate keys into SeededResourceIds when the entity has NO primary keys;
            // otherwise alternate keys (e.g. FeatureCode, TaxNo, Key, Code) belong strictly in HarvestedFieldValues
            // so GUID *Id properties and List<string> GUID collections are never polluted with non-GUID codes.
            if (catalog.PrimaryKeys.Count == 0)
            {
                foreach (string altKey in catalog.AlternateKeys)
                {
                    RegisterCatalogResourceId(runState, seededIds: null, family, altKey, seedSource);
                    if (!string.IsNullOrWhiteSpace(tableFamily) &&
                        !string.Equals(tableFamily, family, StringComparison.OrdinalIgnoreCase))
                    {
                        RegisterCatalogResourceId(runState, seededIds: null, tableFamily, altKey, seedSource);
                    }
                }
            }

            foreach (KeyValuePair<string, List<string>> fieldEntry in catalog.FieldValues)
            {
                foreach (string fieldVal in fieldEntry.Value)
                {
                    runState.RecordHarvestedFieldValue(family, fieldEntry.Key, fieldVal);
                    if (!string.IsNullOrWhiteSpace(tableFamily) &&
                        !string.Equals(tableFamily, family, StringComparison.OrdinalIgnoreCase))
                    {
                        runState.RecordHarvestedFieldValue(tableFamily, fieldEntry.Key, fieldVal);
                    }
                }
            }
        }
    }

    private static void RegisterCatalogResourceId(
        RunTrackingState runState,
        Dictionary<string, string>? seededIds,
        string family,
        string idValue,
        string seedSource)
    {
        if (string.IsNullOrWhiteSpace(family) ||
            string.IsNullOrWhiteSpace(idValue) ||
            EndpointPayloadSynthesizer.IsProtectedPersonaId(idValue, runState.ProtectedPersonaIds))
        {
            return;
        }

        if (!runState.SeededResourceIds.TryGetValue(family, out List<string>? list))
        {
            list = [];
            runState.SeededResourceIds[family] = list;
        }

        if (list.Count < 10 && !list.Contains(idValue, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(idValue);
        }

        runState.KnownSeededRealEntityIds.Add(idValue);
        runState.EntitySeedSources.TryAdd(idValue, seedSource);
        runState.EntityResourceFamilies.TryAdd(idValue, family);

        if (seededIds is not null && !TryLookupSeededFamilyId(seededIds, family, out _))
        {
            IndexResourceTokenVariants(seededIds, family, idValue);
        }
    }

    private static List<PropertyInfo> ResolveUniqueStringKeyProperties(IEntityType entityType, PropertyInfo? pkProp)
    {
        List<PropertyInfo> result = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void TryAdd(IProperty? efProp)
        {
            PropertyInfo? clrProp = efProp?.PropertyInfo;
            if (clrProp is null || clrProp == pkProp || clrProp.PropertyType != typeof(string))
            {
                return;
            }

            if (seen.Add(clrProp.Name) && !IsSensitiveOrVolatileCatalogProperty(clrProp.Name))
            {
                result.Add(clrProp);
            }
        }

        foreach (IKey key in entityType.GetKeys())
        {
            if (key.Properties.Count == 1)
            {
                TryAdd(key.Properties[0]);
            }
        }

        foreach (IIndex index in entityType.GetIndexes())
        {
            if (index.IsUnique)
            {
                foreach (IProperty prop in index.Properties)
                {
                    if (!string.Equals(prop.Name, "TenantId", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(prop.Name, "IsDeleted", StringComparison.OrdinalIgnoreCase))
                    {
                        TryAdd(prop);
                    }
                }
            }
        }

        return result;
    }

    private static bool IsSensitiveOrVolatileCatalogProperty(string propName)
    {
        if (string.IsNullOrWhiteSpace(propName))
        {
            return true;
        }

        return propName.Contains("password", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("pwd", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("hash", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("salt", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("token", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("stamp", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("rowVersion", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("etag", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("connectionString", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("validityKey", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("privateKey", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("apiKey", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("created", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("creator", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("updated", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("modified", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("modifier", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("deleted", StringComparison.OrdinalIgnoreCase)
            || propName.Contains("deletion", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "TenantId", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "Id", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<DbEntityCatalogHarvestResult> HarvestEntityCatalogCoreAsync<TEntity>(
        DbContext db,
        PropertyInfo? pkProp,
        IReadOnlyList<PropertyInfo> altKeyProps,
        IReadOnlyList<string> acceptedTenantTokens,
        IReadOnlySet<string> protectedPersonaIds,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        List<string> primaryKeys = [];
        List<string> alternateKeys = [];
        Dictionary<string, List<string>> fieldValues = new(StringComparer.OrdinalIgnoreCase);
        List<string> protectedRoleIds = [];
        HashSet<string> referencedRoleIds = new(StringComparer.OrdinalIgnoreCase);

        IQueryable<TEntity> query = db.Set<TEntity>().IgnoreQueryFilters().AsNoTracking();
        ParameterExpression param = Expression.Parameter(typeof(TEntity), "e");
        Expression? combinedPredicate = BuildNotSoftDeletedExpression<TEntity>(param);
        Expression? tenantPredicate = BuildAcceptedTenantMatchExpression<TEntity>(param, acceptedTenantTokens);
        if (tenantPredicate is not null)
        {
            combinedPredicate = combinedPredicate is null
                ? tenantPredicate
                : Expression.AndAlso(combinedPredicate, tenantPredicate);
        }

        if (combinedPredicate is not null)
        {
            Expression<Func<TEntity, bool>> lambda = Expression.Lambda<Func<TEntity, bool>>(combinedPredicate, param);
            query = query.Where(lambda);
        }

        List<TEntity> rows = await query.Take(25).ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return new DbEntityCatalogHarvestResult(primaryKeys, alternateKeys, fieldValues, protectedRoleIds, referencedRoleIds);
        }

        PropertyInfo[] publicProps = typeof(TEntity).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo? joinUserIdProp = publicProps.FirstOrDefault(static p =>
            p.CanRead &&
            (string.Equals(p.Name, "UserId", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(p.Name, "AccountId", StringComparison.OrdinalIgnoreCase)));
        PropertyInfo? joinRoleIdProp = publicProps.FirstOrDefault(static p =>
            p.CanRead &&
            string.Equals(p.Name, "RoleId", StringComparison.OrdinalIgnoreCase));

        List<PropertyInfo> scalarHarvestProps =
        [
            .. publicProps.Where(static p =>
                p.CanRead &&
                p.GetIndexParameters().Length == 0 &&
                p.PropertyType == typeof(string) &&
                !IsSensitiveOrVolatileCatalogProperty(p.Name))
        ];

        foreach (TEntity row in rows)
        {
            if (joinUserIdProp is not null && joinRoleIdProp is not null)
            {
                string? uid = joinUserIdProp.GetValue(row)?.ToString()?.Trim();
                string? rid = joinRoleIdProp.GetValue(row)?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(rid))
                {
                    referencedRoleIds.Add(rid);
                }

                if (!string.IsNullOrWhiteSpace(uid) &&
                    !string.IsNullOrWhiteSpace(rid) &&
                    EndpointPayloadSynthesizer.IsProtectedPersonaId(uid, protectedPersonaIds) &&
                    !protectedRoleIds.Contains(rid, StringComparer.OrdinalIgnoreCase))
                {
                    protectedRoleIds.Add(rid);
                }
            }

            string? pkVal = pkProp?.GetValue(row)?.ToString()?.Trim();
            bool isProtectedRow = !string.IsNullOrWhiteSpace(pkVal) &&
                EndpointPayloadSynthesizer.IsProtectedPersonaId(pkVal, protectedPersonaIds);
            if (isProtectedRow)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(pkVal) &&
                !string.Equals(pkVal, "0", StringComparison.Ordinal) &&
                (!Guid.TryParse(pkVal, out Guid pkGuid) || pkGuid != Guid.Empty) &&
                primaryKeys.Count < 10 &&
                !primaryKeys.Contains(pkVal, StringComparer.OrdinalIgnoreCase))
            {
                primaryKeys.Add(pkVal);
            }

            foreach (PropertyInfo altProp in altKeyProps)
            {
                string? altVal = altProp.GetValue(row)?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(altVal) &&
                    altVal.Length <= 128 &&
                    !EndpointPayloadSynthesizer.IsProtectedPersonaId(altVal, protectedPersonaIds) &&
                    alternateKeys.Count < 10 &&
                    !alternateKeys.Contains(altVal, StringComparer.OrdinalIgnoreCase))
                {
                    alternateKeys.Add(altVal);
                }
            }

            foreach (PropertyInfo scalarProp in scalarHarvestProps)
            {
                string? val = scalarProp.GetValue(row)?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(val) ||
                    val.Length > 128 ||
                    EndpointPayloadSynthesizer.IsProtectedPersonaId(val, protectedPersonaIds))
                {
                    continue;
                }

                if (!fieldValues.TryGetValue(scalarProp.Name, out List<string>? values))
                {
                    values = [];
                    fieldValues[scalarProp.Name] = values;
                }

                if (values.Count < 10 && !values.Contains(val, StringComparer.OrdinalIgnoreCase))
                {
                    values.Add(val);
                }
            }
        }

        return new DbEntityCatalogHarvestResult(primaryKeys, alternateKeys, fieldValues, protectedRoleIds, referencedRoleIds);
    }

    private async Task HarvestReadOnlyGetDiscoveryPassAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        Dictionary<string, string> seededIds,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        if (ShouldSkipPersona(SecurityPersonaDescriptor.AuthorizedOwner, effectiveProfile, authAdapter, runState))
        {
            return;
        }

        List<MApiSecurityEndpointNode> parameterlessGets =
        [
            .. graph.Endpoints
                .Where(static ep =>
                    string.Equals(ep.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) &&
                    !EndpointPayloadSynthesizer.IsPublicEndpoint(ep) &&
                    !EndpointPayloadSynthesizer.HasEntityRouteParameter(ep))
                .OrderBy(static ep => CountRouteSegments(ep.Transport.RouteTemplate))
        ];

        // Important: do NOT persist Phase 0b discovery GETs into runState.OwnerBaselines, because Phase 1 POST
        // producers subsequently create rows and would make a Phase 0b GET snapshot stale during Phase 2A MSEC101
        // comparison (causing false DivergedFromOwner alerts).
        foreach (MApiSecurityEndpointNode endpoint in parameterlessGets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProbeExecutionOutcome outcome = await SendProbeAsync(
                client,
                hostServices,
                endpoint,
                SecurityPersonaKind.AuthorizedOwner,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: null,
                tenantRouteOverride: cfg.TenantAId,
                parameterOverrides: null,
                propertyOverrides: null,
                cancellationToken: cancellationToken,
                recordAsOwnerBaseline: false,
                skipAutoOwnerBaselineCache: true);

            if (outcome.WasSkipped || outcome.Response is null)
            {
                outcome.Response?.Dispose();
                continue;
            }

            using (outcome.Response)
            {
                int statusCode = (int)outcome.Response.StatusCode;
                if (statusCode is >= 200 and < 300 &&
                    !TryDetectStructuredErrorEnvelope(outcome.ResponseBody, out _, _logger))
                {
                    HarvestFieldsFromJsonResponse(endpoint, outcome.ResponseBody, runState, seededIds: null);
                }
            }
        }
    }

    private void HarvestFieldsFromJsonResponse(
        MApiSecurityEndpointNode endpoint,
        string? responseBody,
        RunTrackingState runState,
        Dictionary<string, string>? seededIds)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return;
        }

        string trimmed = responseBody.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return;
        }

        string? endpointFamily = EndpointPayloadSynthesizer.InferEndpointResourceFamily(endpoint.Transport.RouteTemplate);
        string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            WalkJsonForFieldHarvest(doc.RootElement, endpoint, endpointFamily, basePath, runState, seededIds, depth: 0);
        }
        catch (JsonException ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Could not parse GET response JSON for field harvesting on '{EndpointId}': {Message}",
                endpoint.EndpointId,
                ex.Message);
        }
    }

    private static void WalkJsonForFieldHarvest(
        JsonElement element,
        MApiSecurityEndpointNode endpoint,
        string? endpointFamily,
        string basePath,
        RunTrackingState runState,
        Dictionary<string, string>? seededIds,
        int depth)
    {
        if (depth > 4)
        {
            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            int count = 0;
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (count >= 10)
                {
                    break;
                }

                if (item.ValueKind == JsonValueKind.String)
                {
                    string? rawStr = item.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(rawStr) &&
                        rawStr.Length <= 128 &&
                        !EndpointPayloadSynthesizer.IsProtectedPersonaId(rawStr, runState.ProtectedPersonaIds) &&
                        !string.IsNullOrWhiteSpace(endpointFamily))
                    {
                        RegisterCatalogResourceId(runState, seededIds, endpointFamily, rawStr, "GetCollectionHarvest");
                        runState.RecordHarvestedFieldValue(endpointFamily, "name", rawStr);
                        runState.RecordHarvestedFieldValue(endpointFamily, "key", rawStr);
                        runState.RecordHarvestedFieldValue(endpointFamily, $"{endpointFamily}Name", rawStr);
                    }
                }
                else
                {
                    WalkJsonForFieldHarvest(item, endpoint, endpointFamily, basePath, runState, seededIds, depth + 1);
                }

                count++;
            }

            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        // Skip rows belonging to protected personas.
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, "id", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "userId", StringComparison.OrdinalIgnoreCase))
            {
                string? rowId = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString()?.Trim()
                    : prop.Value.ValueKind == JsonValueKind.Number
                        ? prop.Value.GetRawText().Trim()
                        : null;
                if (!string.IsNullOrWhiteSpace(rowId) &&
                    EndpointPayloadSynthesizer.IsProtectedPersonaId(rowId, runState.ProtectedPersonaIds))
                {
                    return;
                }
            }
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (EnvelopeMetadataKeys.Contains(prop.Name))
            {
                continue;
            }

            if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                string? nestedFamily = EnvelopeWrapperKeys.Contains(prop.Name) || EnvelopeCollectionKeys.Contains(prop.Name)
                    ? endpointFamily
                    : EndpointPayloadSynthesizer.NormalizeResourceFamilyKey(prop.Name) ?? endpointFamily;
                WalkJsonForFieldHarvest(prop.Value, endpoint, nestedFamily, basePath, runState, seededIds, depth + 1);
                continue;
            }

            if (prop.Value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string? strVal = prop.Value.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(strVal) ||
                strVal.Length > 128 ||
                EndpointPayloadSynthesizer.IsProtectedPersonaId(strVal, runState.ProtectedPersonaIds))
            {
                continue;
            }

            if (EndpointPayloadSynthesizer.IsEntityIdStringPropertyName(prop.Name))
            {
                if (!Guid.TryParse(strVal, out Guid g) || g != Guid.Empty)
                {
                    IReadOnlyList<string> candidates = EndpointPayloadSynthesizer.ResolveResourceFamilyCandidates(
                        prop.Name,
                        endpoint.Transport.RouteTemplate);
                    string? targetFamily = candidates.Count > 0 ? candidates[0] : endpointFamily;
                    if (!string.IsNullOrWhiteSpace(targetFamily))
                    {
                        RegisterCatalogResourceId(runState, seededIds, targetFamily, strVal, "GetCollectionHarvest");
                    }
                }

                continue;
            }

            if (!IsSensitiveOrVolatileCatalogProperty(prop.Name))
            {
                runState.RecordHarvestedFieldValue(endpointFamily, prop.Name, strVal);

                // For cache-tree-like keys containing ':' (e.g., "CTL:articles:sample"), also harvest the folder prefix segment.
                if (prop.Name.Contains("key", StringComparison.OrdinalIgnoreCase) &&
                    strVal.Contains(':', StringComparison.Ordinal))
                {
                    string[] parts = strVal.Split(':', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2)
                    {
                        string folderCandidate = parts.Length >= 3 ? parts[1] : parts[0];
                        if (!string.IsNullOrWhiteSpace(folderCandidate))
                        {
                            runState.RecordHarvestedFieldValue(endpointFamily, "folderPrefix", folderCandidate);
                            runState.RecordHarvestedFieldValue(endpointFamily, "rootPrefix", folderCandidate);
                        }
                    }
                }
            }
        }
    }

    private Dictionary<string, string>? TryBuildQueryValidationRetryOverrides(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions cfg,
        string? responseBody,
        RunTrackingState runState,
        int attemptIndex)
    {
        List<MApiParameterDescriptor> queryParams =
        [
            .. endpoint.Transport.Parameters.Where(static p =>
                string.Equals(p.Source, "Query", StringComparison.OrdinalIgnoreCase) &&
                !EndpointPayloadSynthesizer.IsComplexQueryWrapperType(p.TypeName))
        ];

        if (queryParams.Count == 0)
        {
            return null;
        }

        Dictionary<string, List<string>> failedFields = new(StringComparer.OrdinalIgnoreCase);
        List<string> globalHints = [];
        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(responseBody);
                CollectValidationFieldErrors(doc.RootElement, failedFields, globalHints, depth: 0);
            }
            catch (JsonException ex)
            {
                _logger?.Debug(
                    "[StatefulCrudAttackRunner] Could not parse GET/DELETE 400/422 JSON for query retry on '{EndpointId}': {Message}",
                    endpoint.EndpointId,
                    ex.Message);
            }
        }

        string combinedGlobalHints = string.Join(" ", globalHints) + " " + (responseBody ?? string.Empty);
        bool mentionsRange = combinedGlobalHints.Contains("range", StringComparison.OrdinalIgnoreCase)
            || combinedGlobalHints.Contains("start", StringComparison.OrdinalIgnoreCase)
            || combinedGlobalHints.Contains("end", StringComparison.OrdinalIgnoreCase)
            || combinedGlobalHints.Contains("from", StringComparison.OrdinalIgnoreCase)
            || combinedGlobalHints.Contains("to", StringComparison.OrdinalIgnoreCase);

        Dictionary<string, string> overrides = new(StringComparer.OrdinalIgnoreCase);
        IReadOnlyDictionary<string, string>? disposableMap = BuildEffectiveDisposableTargetIdMap(runState);
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedView = runState.GetReadOnlyHarvestedFieldValues();
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredIdsView = runState.GetReadOnlySeededResourceIds();
        DateTimeOffset baseUtc = DateTimeOffset.UtcNow;

        foreach (MApiParameterDescriptor param in queryParams)
        {
            bool explicitlyMentioned = failedFields.ContainsKey(param.Name) ||
                combinedGlobalHints.Contains(param.Name, StringComparison.OrdinalIgnoreCase);
            bool isRangeParam = EndpointPayloadSynthesizer.IsRangeStartFieldName(param.Name) ||
                EndpointPayloadSynthesizer.IsRangeEndFieldName(param.Name);

            bool shouldHydrate = explicitlyMentioned
                || (mentionsRange && isRangeParam)
                || (attemptIndex >= 1 && (param.IsPaginationParameter || isRangeParam || !param.IsOptional));

            if (!shouldHydrate)
            {
                continue;
            }

            if (attemptIndex > 0 &&
                EndpointPayloadSynthesizer.TryResolveHarvestedFieldValue(
                    param.Name,
                    endpoint.Transport.RouteTemplate,
                    harvestedView,
                    runState.ProtectedPersonaIds,
                    out string rotatedVal,
                    candidateIndex: attemptIndex))
            {
                overrides[param.Name] = rotatedVal;
                continue;
            }

            overrides[param.Name] = EndpointPayloadSynthesizer.ResolveQueryParameterValue(
                param.Name,
                param.TypeName,
                endpoint.Transport.RouteTemplate,
                cfg,
                disposableMap,
                runState.ProtectedPersonaIds,
                harvestedView,
                discoveredIdsView,
                baseUtc,
                ResolveEffectiveTenantAId(runState, cfg));
        }

        return overrides.Count > 0 ? overrides : null;
    }

    private Dictionary<string, JsonNode?>? TryBuildBusinessErrorRetryOverrides(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions cfg,
        string? responseBody,
        string? errorSummary,
        string? lastSentRequestBody,
        RunTrackingState runState,
        int attemptIndex)
    {
        JsonObject? lastSentObj = TryParseJsonObject(lastSentRequestBody, _logger, endpoint.EndpointId);
        if (lastSentObj is null || lastSentObj.Count == 0)
        {
            return null;
        }

        string combinedText = $"{errorSummary} {responseBody}";
        Dictionary<string, JsonNode?> patches = new(StringComparer.OrdinalIgnoreCase);

        // Path 1: Unique/duplicate/already-exists/already-assigned errors -> mutate unique scalar fields
        // (including nested objects and arrays of objects such as Configs[0].Key) OR rotate entity ID.
        if (IsDuplicateOrCollisionErrorEnvelope(responseBody, errorSummary, _logger) ||
            combinedText.Contains("already assigned", StringComparison.OrdinalIgnoreCase) ||
            combinedText.Contains("already exist", StringComparison.OrdinalIgnoreCase) ||
            combinedText.Contains("already been", StringComparison.OrdinalIgnoreCase) ||
            combinedText.Contains("duplicate", StringComparison.OrdinalIgnoreCase))
        {
            string uniqSuffix = Guid.NewGuid().ToString("N")[..8];
            foreach (KeyValuePair<string, JsonNode?> kvp in lastSentObj)
            {
                if (kvp.Value is JsonValue)
                {
                    JsonNode? mutatedScalar = TryBuildUniqueScalarMutation(kvp.Key, uniqSuffix);
                    if (mutatedScalar is not null)
                    {
                        patches[kvp.Key] = mutatedScalar;
                    }
                }
                else if (kvp.Value is JsonObject nestedObj)
                {
                    JsonObject clonedNested = (JsonObject)nestedObj.DeepClone();
                    if (TryMutateUniqueFieldsInJsonObject(clonedNested, uniqSuffix))
                    {
                        patches[kvp.Key] = clonedNested;
                    }
                }
                else if (kvp.Value is JsonArray nestedArr && nestedArr.Count > 0)
                {
                    JsonArray clonedArr = (JsonArray)nestedArr.DeepClone();
                    bool mutatedAnyElement = false;
                    foreach (JsonNode? elem in clonedArr)
                    {
                        if (elem is JsonObject elemObj && TryMutateUniqueFieldsInJsonObject(elemObj, uniqSuffix))
                        {
                            mutatedAnyElement = true;
                        }
                    }

                    if (mutatedAnyElement)
                    {
                        patches[kvp.Key] = clonedArr;
                    }
                }
            }
        }

        // Path 2: Entity in-use / not-found / already-assigned / conflict -> rotate to next candidate ID/value from catalog
        // (supports both scalar ID/field values and entity-ID/resource arrays, plus toggling boolean scope flags on not-found).
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredIdsView = runState.GetReadOnlySeededResourceIds();
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedView = runState.GetReadOnlyHarvestedFieldValues();
        IReadOnlyDictionary<string, string>? disposableMap = BuildEffectiveDisposableTargetIdMap(runState);
        int nextCandidateIndex = attemptIndex + 1;
        bool isNotFoundError = combinedText.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || combinedText.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            || combinedText.Contains("notfound", StringComparison.OrdinalIgnoreCase);

        foreach (KeyValuePair<string, JsonNode?> kvp in lastSentObj)
        {
            if (patches.ContainsKey(kvp.Key))
            {
                continue;
            }

            if (kvp.Value is JsonArray prevArr)
            {
                if (EndpointPayloadSynthesizer.TryResolveTypedResourceIds(
                        kvp.Key,
                        endpoint.Transport.RouteTemplate,
                        cfg,
                        disposableMap,
                        runState.ProtectedPersonaIds,
                        out IReadOnlyList<string> arrayCandidateIds,
                        discoveredIdsView) &&
                    arrayCandidateIds.Count > 1)
                {
                    string nextArrId = arrayCandidateIds[nextCandidateIndex % arrayCandidateIds.Count];
                    string? firstPrev = prevArr.Count > 0 && prevArr[0] is JsonValue fv && fv.TryGetValue(out string? s)
                        ? s
                        : null;
                    if (!string.Equals(nextArrId, firstPrev, StringComparison.OrdinalIgnoreCase))
                    {
                        patches[kvp.Key] = new JsonArray(JsonValue.Create(nextArrId));
                    }
                }

                continue;
            }

            if (kvp.Value is JsonValue val)
            {
                if (isNotFoundError &&
                    attemptIndex == 0 &&
                    val.TryGetValue(out bool prevBool) &&
                    (kvp.Key.Contains("management", StringComparison.OrdinalIgnoreCase) ||
                     kvp.Key.Contains("admin", StringComparison.OrdinalIgnoreCase)))
                {
                    patches[kvp.Key] = JsonValue.Create(!prevBool);
                    continue;
                }

                if (val.TryGetValue(out string? prevStr))
                {
                    if (EndpointPayloadSynthesizer.IsEntityIdStringPropertyName(kvp.Key) &&
                        EndpointPayloadSynthesizer.TryResolveTypedResourceIds(
                            kvp.Key,
                            endpoint.Transport.RouteTemplate,
                            cfg,
                            disposableMap,
                            runState.ProtectedPersonaIds,
                            out IReadOnlyList<string> candidateIds,
                            discoveredIdsView) &&
                        candidateIds.Count > nextCandidateIndex)
                    {
                        string nextId = candidateIds[nextCandidateIndex];
                        if (!string.Equals(nextId, prevStr, StringComparison.OrdinalIgnoreCase))
                        {
                            patches[kvp.Key] = JsonValue.Create(nextId);
                            continue;
                        }
                    }

                    if (EndpointPayloadSynthesizer.TryResolveHarvestedFieldValue(
                            kvp.Key,
                            endpoint.Transport.RouteTemplate,
                            harvestedView,
                            runState.ProtectedPersonaIds,
                            out string nextHarvested,
                            candidateIndex: nextCandidateIndex) &&
                        !string.Equals(nextHarvested, prevStr, StringComparison.OrdinalIgnoreCase))
                    {
                        patches[kvp.Key] = JsonValue.Create(nextHarvested);
                    }
                }
            }
        }

        return patches.Count > 0 ? patches : null;
    }

    private static JsonNode? TryBuildUniqueScalarMutation(string propName, string uniqSuffix)
    {
        if (propName.Contains("email", StringComparison.OrdinalIgnoreCase))
        {
            return JsonValue.Create($"owner.{uniqSuffix}@example.com");
        }

        if (propName.Contains("username", StringComparison.OrdinalIgnoreCase))
        {
            return JsonValue.Create($"probe{uniqSuffix}");
        }

        if (propName.Contains("topicName", StringComparison.OrdinalIgnoreCase))
        {
            return JsonValue.Create($"muonroi-probe-{uniqSuffix}");
        }

        if (propName.Contains("code", StringComparison.OrdinalIgnoreCase) &&
            !propName.Contains("country", StringComparison.OrdinalIgnoreCase))
        {
            return JsonValue.Create($"PROBE_{uniqSuffix.ToUpperInvariant()}");
        }

        if (string.Equals(propName, "key", StringComparison.OrdinalIgnoreCase) ||
            propName.EndsWith("Key", StringComparison.OrdinalIgnoreCase))
        {
            return JsonValue.Create($"probe_key_{uniqSuffix}");
        }

        if (propName.Contains("taxno", StringComparison.OrdinalIgnoreCase) ||
            propName.Contains("taxcode", StringComparison.OrdinalIgnoreCase))
        {
            return JsonValue.Create($"99{Math.Abs(Guid.NewGuid().GetHashCode()) % 100_000_000:D8}");
        }

        if (propName.Contains("slug", StringComparison.OrdinalIgnoreCase))
        {
            return JsonValue.Create($"probe-{uniqSuffix}");
        }

        return null;
    }

    private static bool TryMutateUniqueFieldsInJsonObject(JsonObject obj, string uniqSuffix)
    {
        bool mutated = false;
        List<string> keys = [.. obj.Select(static kvp => kvp.Key)];
        foreach (string key in keys)
        {
            if (obj[key] is JsonValue)
            {
                JsonNode? replacement = TryBuildUniqueScalarMutation(key, uniqSuffix);
                if (replacement is not null)
                {
                    obj[key] = replacement;
                    mutated = true;
                }
            }
        }

        return mutated;
    }

    private sealed class UnseededFamilyDescriptor
    {
        public string? MappedEntityTypeName { get; set; }
        public HashSet<string> RouteParamNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> RawFamilyNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private async Task HarvestUnseededFamiliesFromDbContextsAsync(
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        Dictionary<string, string> seededIds,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        Dictionary<string, UnseededFamilyDescriptor> unseededFamilies = new(StringComparer.OrdinalIgnoreCase);

        void RegisterUnseededFamily(string? family, string? paramName, string? mappedEntityType)
        {
            if (string.IsNullOrWhiteSpace(family) ||
                NonResourceActionSegments.Contains(family) ||
                TryLookupSeededFamilyId(seededIds, family, out _))
            {
                return;
            }

            string rawTrimmed = family.Trim();
            string normalized = EndpointPayloadSynthesizer.NormalizeResourceFamilyKey(rawTrimmed) ?? rawTrimmed;
            if (TryLookupSeededFamilyId(seededIds, normalized, out _) ||
                runState.SeededResourceIds.ContainsKey(normalized))
            {
                return;
            }

            if (!unseededFamilies.TryGetValue(normalized, out UnseededFamilyDescriptor? descriptor))
            {
                descriptor = new UnseededFamilyDescriptor();
                unseededFamilies[normalized] = descriptor;
            }

            descriptor.RawFamilyNames.Add(rawTrimmed);

            if (string.IsNullOrWhiteSpace(descriptor.MappedEntityTypeName) &&
                !string.IsNullOrWhiteSpace(mappedEntityType))
            {
                descriptor.MappedEntityTypeName = mappedEntityType;
            }

            if (!string.IsNullOrWhiteSpace(paramName))
            {
                descriptor.RouteParamNames.Add(paramName);
            }
        }

        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            if (EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint))
            {
                List<(string ParamName, string? PrecedingSegment)> routeParams =
                    ExtractRouteParameterPrecedingSegments(endpoint.Transport.RouteTemplate);
                for (int i = 0; i < routeParams.Count; i++)
                {
                    string paramName = routeParams[i].ParamName;
                    string? family = routeParams[i].PrecedingSegment;
                    string? mappedEntityType = i == routeParams.Count - 1
                        ? endpoint.ValidationAndStorage.MappedEntityTypeName
                        : null;
                    RegisterUnseededFamily(family, paramName, mappedEntityType);

                    IReadOnlyList<string> inferredCandidates = EndpointPayloadSynthesizer.ResolveResourceFamilyCandidates(
                        paramName,
                        endpoint.Transport.RouteTemplate);
                    if (inferredCandidates.Count > 0)
                    {
                        RegisterUnseededFamily(inferredCandidates[0], paramName, mappedEntityType);
                    }
                }
            }
            else if (IsMutatingHttpMethod(endpoint.Transport.HttpMethod) && HasBodyEntityIdentifierProperty(endpoint))
            {
                Type? bodyType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.RequestBodyTypeName);
                if (bodyType is not null)
                {
                    foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (!prop.CanWrite || !IsBodyEntityIdentifierCandidate(prop.Name, prop.PropertyType))
                        {
                            continue;
                        }

                        IReadOnlyList<string> candidates = EndpointPayloadSynthesizer.ResolveResourceFamilyCandidates(
                            prop.Name,
                            endpoint.Transport.RouteTemplate);
                        if (candidates.Count > 0)
                        {
                            RegisterUnseededFamily(candidates[0], prop.Name, endpoint.ValidationAndStorage.MappedEntityTypeName);
                        }
                    }
                }
            }
        }

        if (unseededFamilies.Count == 0)
        {
            return;
        }

        List<(string ProviderLabel, IServiceProvider Services, bool IsPeer)> providersToInspect =
        [
            ("LocalHost", hostServices, false)
        ];

        SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
        if (meshHost is not null)
        {
            foreach (KeyValuePair<string, IServiceProvider> peer in meshHost.PeerServiceProviders)
            {
                providersToInspect.Add(($"Peer:{peer.Key}", peer.Value, true));
            }
        }

        HashSet<string> discoveredFamilies = new(StringComparer.OrdinalIgnoreCase);

        HashSet<string> anyUserReferencedRoleIds = new(StringComparer.OrdinalIgnoreCase);

        foreach ((string providerLabel, IServiceProvider providerServices, bool isPeer) in providersToInspect)
        {
            if (discoveredFamilies.Count >= unseededFamilies.Count)
            {
                break;
            }

            try
            {
                await using AsyncServiceScope scope = providerServices.CreateAsyncScope();
                IConfiguration? config = scope.ServiceProvider.GetService<IConfiguration>();
                ResolvedTenantCandidate tenantCandidate = await ResolveTenantCandidateInScopeAsync(
                    scope.ServiceProvider,
                    config,
                    cfg.TenantAId,
                    isPeer ? [] : runState.ServiceDescriptors,
                    cancellationToken);
                BootstrappedTenantScope bootstrappedTenant = ApplyResolvedTenantSynchronouslyInScope(
                    scope.ServiceProvider,
                    tenantCandidate,
                    isPeer ? [] : runState.ServiceDescriptors);

                try
                {
                    IReadOnlyList<DbContext> dbContexts = ResolveScopedDbContextsResilient(
                        scope.ServiceProvider,
                        $"HarvestUnseededFamilies:{providerLabel}");
                    if (dbContexts.Count == 0)
                    {
                        continue;
                    }

                    IReadOnlyList<string> acceptedTenantTokens = BuildAcceptedTenantTokens(cfg.TenantAId, tenantCandidate);
                    List<(DbContext Db, IEntityType EntityType, PropertyInfo PkProp)> entityCandidates = [];

                    foreach (DbContext db in dbContexts)
                    {
                        foreach (IEntityType entityType in db.Model.GetEntityTypes())
                        {
                            if (entityType.IsOwned() || entityType.HasSharedClrType)
                            {
                                continue;
                            }

                            PropertyInfo? pkProp = ResolveSinglePrimaryKeyProperty(entityType);
                            if (pkProp is null)
                            {
                                continue;
                            }

                            entityCandidates.Add((db, entityType, pkProp));
                        }
                    }

                    if (entityCandidates.Count == 0)
                    {
                        continue;
                    }

                    foreach (KeyValuePair<string, UnseededFamilyDescriptor> kvp in unseededFamilies)
                    {
                        string family = kvp.Key;
                        if (discoveredFamilies.Contains(family))
                        {
                            continue;
                        }

                        UnseededFamilyDescriptor descriptor = kvp.Value;

                        List<(DbContext Db, IEntityType EntityType, PropertyInfo PkProp, int Score)> rankedCandidates = [];
                        foreach ((DbContext db, IEntityType entityType, PropertyInfo pkProp) in entityCandidates)
                        {
                            int score = ScoreEntityTypeForRouteResource(
                                entityType,
                                pkProp,
                                family,
                                descriptor.RouteParamNames,
                                descriptor.MappedEntityTypeName);
                            if (score > 0)
                            {
                                rankedCandidates.Add((db, entityType, pkProp, score));
                            }
                        }

                        if (rankedCandidates.Count == 0)
                        {
                            continue;
                        }

                        SortRankedEntityCandidates(rankedCandidates);

                        bool hasExactMatch = rankedCandidates[0].Score >= ExactEntityMatchMinScore;
                        IEnumerable<(DbContext Db, IEntityType EntityType, PropertyInfo PkProp, int Score)> candidatesToProbe = hasExactMatch
                            ? rankedCandidates.Where(static c => c.Score >= ExactEntityMatchMinScore)
                            : rankedCandidates;

                        bool discoveredAny = false;
                        if (TryResolveDisposableTargetIdForFamily(
                            family,
                            descriptor.RouteParamNames,
                            runState.DisposableTargetEntityIds,
                            runState.ProtectedPersonaIds,
                            out string disposableFamilyId))
                        {
                            IndexResourceTokenVariants(seededIds, family, disposableFamilyId);
                            runState.EntitySeedSources[disposableFamilyId] = "DisposableTargetEntityIds";
                            runState.EntityResourceFamilies.TryAdd(disposableFamilyId, family);
                            runState.KnownSeededRealEntityIds.Add(disposableFamilyId);
                            discoveredAny = true;
                        }

                        bool familyHasMutatingEndpoint = FamilyHasMutatingOrDestructiveEndpoint(graph, family);
                        foreach ((DbContext db, IEntityType entityType, PropertyInfo pkProp, int _) in candidatesToProbe)
                        {
                            if (discoveredAny)
                            {
                                break;
                            }

                            cancellationToken.ThrowIfCancellationRequested();
                            string dbContextName = db.GetType().Name;

                            try
                            {
                                Task<string?> invokeTask = (Task<string?>)(HarvestFirstDbIdGenericMethod
                                    .MakeGenericMethod(entityType.ClrType)
                                    .Invoke(null, [db, pkProp, acceptedTenantTokens, cfg.UserAId, runState.ProtectedPersonaIds, familyHasMutatingEndpoint, cancellationToken])
                                    ?? Task.FromResult<string?>(null));

                                string? discoveredId = await invokeTask;
                                if (!string.IsNullOrWhiteSpace(discoveredId))
                                {
                                    IndexResourceTokenVariants(seededIds, family, discoveredId);
                                    foreach (string rawName in descriptor.RawFamilyNames)
                                    {
                                        IndexResourceTokenVariants(seededIds, rawName, discoveredId);
                                    }

                                    IndexSeededEntityId(seededIds, entityType.ClrType.FullName ?? entityType.ClrType.Name, discoveredId);
                                    runState.EntitySeedSources[discoveredId] = isPeer ? "PeerDatabaseDiscovery" : "DatabaseDiscovery";
                                    runState.EntityResourceFamilies.TryAdd(discoveredId, family);
                                    runState.KnownSeededRealEntityIds.Add(discoveredId);
                                    if (!runState.SeededResourceIds.TryGetValue(family, out List<string>? familyIds))
                                    {
                                        familyIds = [];
                                        runState.SeededResourceIds[family] = familyIds;
                                    }

                                    if (!familyIds.Contains(discoveredId, StringComparer.OrdinalIgnoreCase))
                                    {
                                        familyIds.Add(discoveredId);
                                    }

                                    discoveredAny = true;
                                    break;
                                }
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                _logger?.Warn(
                                    "[StatefulCrudAttackRunner] EF Core fallback ID harvest failed for {ProviderLabel} DbContext '{DbContext}', entity '{EntityType}', family '{Family}': {Message}",
                                    providerLabel,
                                    dbContextName,
                                    entityType.ClrType.Name,
                                    family,
                                    ex.Message);
                            }
                        }

                        if (discoveredAny)
                        {
                            discoveredFamilies.Add(family);
                        }
                        else if (hasExactMatch && !isPeer)
                        {
                            RecordEmptyExactEntity(runState.EmptyExactEntities, family, rankedCandidates[0].EntityType.ClrType.Name);
                            foreach (string rawName in descriptor.RawFamilyNames)
                            {
                                RecordEmptyExactEntity(runState.EmptyExactEntities, rawName, rankedCandidates[0].EntityType.ClrType.Name);
                            }
                        }
                    }
                }
                finally
                {
                    bootstrappedTenant.Dispose();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.Warn(
                    "[StatefulCrudAttackRunner] EF Core fallback ID harvester encountered error on {ProviderLabel} for families [{Families}]: {Message}",
                    providerLabel,
                    string.Join(", ", unseededFamilies.Keys),
                    ex.Message);
            }
        }
    }

    private static readonly HashSet<string> GenericBarePkNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "id",
        "uid",
        "guid",
        "uuid",
        "key"
    };

    private static readonly string[] SecondaryEntitySuffixes =
    [
        "delivery",
        "deliveries",
        "audit",
        "audits",
        "log",
        "logs",
        "history",
        "histories",
        "outbox",
        "inbox",
        "receipt",
        "receipts",
        "line",
        "lines",
        "item",
        "items",
        "snapshot",
        "snapshots"
    ];

    private static readonly string[] EntityUserOwnerPropertyNames =
    [
        "RecipientId",
        "RecipientUserId",
        "TargetUserId",
        "UserId",
        "OwnerId",
        "CreatedBy",
        "CreatorUserId"
    ];

    private static string? ResolveRelationalTableName(IEntityType entityType)
    {
        if (entityType.FindAnnotation("Relational:TableName")?.Value is string annotatedTable &&
            !string.IsNullOrWhiteSpace(annotatedTable))
        {
            return annotatedTable;
        }

        string? attrTable = entityType.ClrType.GetCustomAttribute<TableAttribute>(inherit: true)?.Name;
        return !string.IsNullOrWhiteSpace(attrTable) ? attrTable : null;
    }

    private static string? ResolveRelationalPrimaryKeyColumnName(IEntityType entityType, PropertyInfo pkProp)
    {
        IKey? pk = entityType.FindPrimaryKey();
        IProperty? efPkProp = pk is not null && pk.Properties.Count == 1
            ? pk.Properties[0]
            : entityType.FindProperty(pkProp.Name);

        if (efPkProp?.FindAnnotation("Relational:ColumnName")?.Value is string annotatedCol &&
            !string.IsNullOrWhiteSpace(annotatedCol))
        {
            return annotatedCol;
        }

        string? attrCol = pkProp.GetCustomAttribute<ColumnAttribute>(inherit: true)?.Name;
        return !string.IsNullOrWhiteSpace(attrCol) ? attrCol : null;
    }

    private static bool IsExactPrimaryKeyRouteParamMatch(
        PropertyInfo pkProp,
        string? pkColumnName,
        IReadOnlyCollection<string> routeParamNames)
    {
        if (routeParamNames.Count == 0)
        {
            return false;
        }

        string? normPkProp = NormalizeCompactResourceToken(pkProp.Name);
        string? normPkCol = NormalizeCompactResourceToken(pkColumnName);

        foreach (string rawParam in routeParamNames)
        {
            if (string.IsNullOrWhiteSpace(rawParam))
            {
                continue;
            }

            string? normParam = NormalizeCompactResourceToken(rawParam);
            if (string.IsNullOrWhiteSpace(normParam) || GenericBarePkNames.Contains(normParam))
            {
                continue;
            }

            if ((!string.IsNullOrWhiteSpace(normPkProp) &&
                 !GenericBarePkNames.Contains(normPkProp) &&
                 string.Equals(normPkProp, normParam, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(normPkCol) &&
                 !GenericBarePkNames.Contains(normPkCol) &&
                 string.Equals(normPkCol, normParam, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasUnrequestedSecondaryEntitySuffix(
        string clrName,
        string strippedClrName,
        string? tableName,
        string? resourceFamily)
    {
        string? normClr = NormalizeCompactResourceToken(clrName);
        string? normStripped = NormalizeCompactResourceToken(strippedClrName);
        string? normTable = NormalizeCompactResourceToken(tableName);
        string? normFamily = NormalizeCompactResourceToken(resourceFamily);
        string? singFamily = Singularize(normFamily);

        foreach (string suffix in SecondaryEntitySuffixes)
        {
            bool candidateHasSuffix =
                (!string.IsNullOrWhiteSpace(normClr) && normClr.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(normStripped) && normStripped.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(normTable) && normTable.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

            if (!candidateHasSuffix)
            {
                continue;
            }

            string? singSuffix = Singularize(suffix);
            bool routeRequestsSuffix =
                !string.IsNullOrWhiteSpace(normFamily) &&
                (normFamily.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                 (!string.IsNullOrWhiteSpace(singFamily) &&
                  !string.IsNullOrWhiteSpace(singSuffix) &&
                  singFamily.EndsWith(singSuffix, StringComparison.OrdinalIgnoreCase)));

            if (!routeRequestsSuffix)
            {
                return true;
            }
        }

        return false;
    }

    internal static int ScoreEntityTypeForRouteResource(
        IEntityType entityType,
        PropertyInfo pkProp,
        string? resourceFamily,
        IReadOnlyCollection<string> routeParamNames,
        string? mappedEntityTypeName)
    {
        string clrName = entityType.ClrType.Name;
        string? clrFullName = entityType.ClrType.FullName;
        string strippedClrName = StripCommonEntitySuffix(clrName);
        string? tableName = ResolveRelationalTableName(entityType);
        string? pkColumnName = ResolveRelationalPrimaryKeyColumnName(entityType, pkProp);

        // Rank 110: Explicit MappedEntityTypeName exact match.
        if (!string.IsNullOrWhiteSpace(mappedEntityTypeName) &&
            (string.Equals(clrFullName, mappedEntityTypeName, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(clrName, ExtractShortTypeName(mappedEntityTypeName), StringComparison.OrdinalIgnoreCase)))
        {
            return 110;
        }

        // Rank 100: Exact PK property/column <-> route param match (excluding generic "Id").
        if (IsExactPrimaryKeyRouteParamMatch(pkProp, pkColumnName, routeParamNames))
        {
            return 100;
        }

        if (string.IsNullOrWhiteSpace(resourceFamily))
        {
            return 0;
        }

        // Rank 90: Exact EF relational table name <-> resource family.
        if (!string.IsNullOrWhiteSpace(tableName) && ResourceTokensMatch(tableName, resourceFamily))
        {
            return 90;
        }

        // Rank 80: Exact CLR type name <-> resource family.
        if (ResourceTokensMatch(clrName, resourceFamily) || ResourceTokensMatch(strippedClrName, resourceFamily))
        {
            return 80;
        }

        // Rank 70: Compound suffix match (e.g. PortCallChangeRequest <-> change-requests, LinerService <-> services).
        if (ResourceTokenMatchesCompoundSuffix(clrName, resourceFamily) ||
            ResourceTokenMatchesCompoundSuffix(strippedClrName, resourceFamily) ||
            (!string.IsNullOrWhiteSpace(tableName) && ResourceTokenMatchesCompoundSuffix(tableName, resourceFamily)))
        {
            return 70;
        }

        // Rank 40: Substring fallback, penalized (-20) for unrequested secondary/child/telemetry suffixes.
        string? compactFamilyHint = Singularize(NormalizeCompactResourceToken(resourceFamily));
        if (!string.IsNullOrWhiteSpace(compactFamilyHint) && compactFamilyHint.Length >= 3)
        {
            string? compactClr = NormalizeCompactResourceToken(clrName);
            string? compactStripped = NormalizeCompactResourceToken(strippedClrName);
            string? compactTable = NormalizeCompactResourceToken(tableName);

            bool substringMatched =
                (!string.IsNullOrWhiteSpace(compactClr) && compactClr.Contains(compactFamilyHint, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(compactStripped) && compactStripped.Contains(compactFamilyHint, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(compactTable) && compactTable.Contains(compactFamilyHint, StringComparison.OrdinalIgnoreCase));

            if (substringMatched)
            {
                int score = 40;
                if (HasUnrequestedSecondaryEntitySuffix(clrName, strippedClrName, tableName, resourceFamily))
                {
                    score -= 20;
                }

                return score;
            }
        }

        return 0;
    }

    private static void SortRankedEntityCandidates(
        List<(DbContext Db, IEntityType EntityType, PropertyInfo PkProp, int Score)> rankedCandidates)
    {
        rankedCandidates.Sort(static (a, b) =>
        {
            int scoreCmp = b.Score.CompareTo(a.Score);
            if (scoreCmp != 0)
            {
                return scoreCmp;
            }

            int lenCmp = a.EntityType.ClrType.Name.Length.CompareTo(b.EntityType.ClrType.Name.Length);
            if (lenCmp != 0)
            {
                return lenCmp;
            }

            return string.Compare(
                a.EntityType.ClrType.FullName ?? a.EntityType.ClrType.Name,
                b.EntityType.ClrType.FullName ?? b.EntityType.ClrType.Name,
                StringComparison.Ordinal);
        });
    }

    private static string StripCommonEntitySuffix(string clrName)
    {
        foreach (string suffix in new[] { "Entity", "Record", "Model", "Aggregate" })
        {
            if (clrName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && clrName.Length > suffix.Length)
            {
                return clrName[..^suffix.Length];
            }
        }

        return clrName;
    }

    private static Task<string?> HarvestFirstEntityIdFromDbSetCoreAsync<TEntity>(
        DbContext db,
        PropertyInfo pkProp,
        IReadOnlyList<string> acceptedTenantTokens,
        string userAId,
        IReadOnlySet<string>? protectedPersonaIds,
        bool strictlyExcludeProtectedPersonaIds,
        CancellationToken cancellationToken)
        where TEntity : class =>
        DiscoverSeededIdCoreAsync<TEntity>(
            db,
            pkProp,
            acceptedTenantTokens,
            userAId,
            protectedPersonaIds,
            strictlyExcludeProtectedPersonaIds,
            cancellationToken);

    private async Task<int> ExecuteBrokenAuthProbesAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        int executed = 0;
        string? effectiveTargetEntityId = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint)
            ? targetEntityId
            : null;

        List<SecurityPersonaKind> authPersonas =
        [
            SecurityPersonaKind.Anonymous,
            SecurityPersonaKind.ExpiredToken,
            SecurityPersonaKind.TamperedAlgorithm,
            SecurityPersonaKind.RevokedToken
        ];

        if (endpoint.EndpointAuth.RequiresTenantIsolation &&
            effectiveProfile != SecurityAuditProfile.SingleTenant)
        {
            authPersonas.Add(SecurityPersonaKind.TenantHeaderClaimMismatch);
        }

        IReadOnlyDictionary<string, string>? concurrencyQueryOverrides = IsMutatingResourceMethod(endpoint.Transport.HttpMethod)
            ? await ResolveOptimisticConcurrencyQueryOverridesAsync(
                client,
                hostServices,
                endpoint,
                effectiveTargetEntityId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken)
            : null;

        foreach (SecurityPersonaKind persona in authPersonas)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ShouldSkipPersona((SecurityPersonaDescriptor)persona, effectiveProfile, authAdapter, runState))
            {
                continue;
            }

            OwnerBaselineCapture? ownerBaseline = null;
            IReadOnlyDictionary<string, JsonNode?>? probePropertyOverrides = null;
            if (persona == SecurityPersonaKind.TenantHeaderClaimMismatch)
            {
                ownerBaseline = await EnsureOwnerBaselineAsync(
                    client,
                    hostServices,
                    endpoint,
                    effectiveTargetEntityId,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    allowDestructiveDelete: false,
                    cancellationToken);

                if (ownerBaseline is null &&
                    runState.Graph is not null &&
                    !string.IsNullOrWhiteSpace(effectiveTargetEntityId))
                {
                    bool isReadMethod = string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
                    ownerBaseline = TryGetCachedBolaOwnerBaseline(
                        runState.Graph,
                        endpoint,
                        effectiveTargetEntityId,
                        isReadMethod,
                        runState);
                }

                if (IsPutOrPatchMethod(endpoint.Transport.HttpMethod))
                {
                    (probePropertyOverrides, _) = await ResolveMutationPropertyOverridesAsync(
                        client,
                        hostServices,
                        endpoint,
                        effectiveTargetEntityId,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        cancellationToken);
                }
            }

            ProbeExecutionOutcome outcome = await SendProbeAsync(
                client,
                hostServices,
                endpoint,
                persona,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: effectiveTargetEntityId,
                tenantRouteOverride: persona == SecurityPersonaKind.TenantHeaderClaimMismatch ? cfg.TenantBId : cfg.TenantAId,
                parameterOverrides: concurrencyQueryOverrides,
                propertyOverrides: probePropertyOverrides,
                cancellationToken: cancellationToken);

            if (outcome.WasSkipped)
            {
                continue;
            }

            executed++;
            findings.AddRange(outcome.CapturedFindings);
            if (outcome.Response is null || outcome.Scope is null)
            {
                continue;
            }

            using (outcome.Response)
            {
                LayerOracleVerdict verdict = _layerOracle.Evaluate(outcome.Response, outcome.Scope);
                if (verdict.Accepted2xx && !string.IsNullOrWhiteSpace(effectiveTargetEntityId))
                {
                    if (IsDestructiveEndpoint(endpoint))
                    {
                        runState.DeletedEntityIds.Add(effectiveTargetEntityId);
                    }
                    else if (string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase))
                    {
                        runState.MutatedEntityIds.Add(effectiveTargetEntityId);
                    }
                }

                string baseEvidence = FormatEvidenceWithDbObservation(verdict.DiagnosticEvidence, outcome.Scope, endpoint);
                string dbObservation = ResolveDbObservationLabel(outcome.Scope, endpoint);

                if (persona == SecurityPersonaKind.TenantHeaderClaimMismatch)
                {
                    await EvaluateTenantHeaderClaimMismatchAsync(
                        endpoint,
                        cfg,
                        ownerBaseline,
                        outcome,
                        verdict,
                        baseEvidence,
                        dbObservation,
                        runState.OracleVerifications,
                        findings,
                        ownerControlReprobeAsync: ct => SendProbeAsync(
                            client,
                            hostServices,
                            endpoint,
                            SecurityPersonaKind.AuthorizedOwner,
                            authAdapter,
                            effectiveProfile,
                            cfg,
                            runState,
                            targetEntityId: effectiveTargetEntityId,
                            tenantRouteOverride: cfg.TenantAId,
                            parameterOverrides: concurrencyQueryOverrides,
                            propertyOverrides: probePropertyOverrides,
                            cancellationToken: ct),
                        crossTenantControlReprobeAsync: ct => SendProbeAsync(
                            client,
                            hostServices,
                            endpoint,
                            SecurityPersonaKind.CrossTenantAttacker,
                            authAdapter,
                            effectiveProfile,
                            cfg,
                            runState,
                            targetEntityId: effectiveTargetEntityId,
                            tenantRouteOverride: cfg.TenantBId,
                            parameterOverrides: concurrencyQueryOverrides,
                            propertyOverrides: probePropertyOverrides,
                            cancellationToken: ct,
                            skipAutoOwnerBaselineCache: true,
                            allowCacheSuccessfulOwnerBody: false),
                        cancellationToken: cancellationToken);
                    continue;
                }

                if (IsTokenLifecyclePersona(persona))
                {
                    ownerBaseline = await EnsureOwnerBaselineAsync(
                        client,
                        hostServices,
                        endpoint,
                        effectiveTargetEntityId,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        allowDestructiveDelete: false,
                        cancellationToken);

                    if (ownerBaseline is null &&
                        runState.Graph is not null &&
                        !string.IsNullOrWhiteSpace(effectiveTargetEntityId))
                    {
                        bool isReadMethod = string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
                        ownerBaseline = TryGetCachedBolaOwnerBaseline(
                            runState.Graph,
                            endpoint,
                            effectiveTargetEntityId,
                            isReadMethod,
                            runState);
                    }

                    RecordTokenLifecycleOracleVerification(
                        persona,
                        endpoint,
                        ownerBaseline,
                        outcome,
                        verdict,
                        dbObservation,
                        runState.OracleVerifications);
                }

                if (verdict.Accepted2xx || verdict.HasSideEffectLeak)
                {
                    string reason = verdict.Accepted2xx
                        ? $"accepted persona '{persona}' with HTTP {(int)verdict.StatusCode} ({verdict.StatusCode})"
                        : $"returned HTTP {(int)verdict.StatusCode} for persona '{persona}' but leaked server-side mutations/events";

                    StringBuilder evidenceBuilder = new(baseEvidence);
                    if (!string.IsNullOrWhiteSpace(outcome.AppliedHeaders))
                    {
                        evidenceBuilder.Append($"; AppliedHeaders={outcome.AppliedHeaders}");
                    }

                    if (verdict.Accepted2xx && !string.IsNullOrWhiteSpace(outcome.ResponseBody))
                    {
                        evidenceBuilder.Append($"; ResponseExcerpt={FormatRedactedResponseExcerpt(outcome.ResponseBody)}");
                    }

                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC101,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API2:2023",
                        OwaspTop10Category = "A07:2025",
                        CweId = "CWE-287",
                        EndpointId = endpoint.EndpointId,
                        LocationType = endpoint.Transport.ControllerTypeName,
                        LocationMember = endpoint.Transport.ActionMethodName,
                        Message = $"Broken Authentication on '{endpoint.EndpointId}': endpoint {reason}.",
                        Evidence = evidenceBuilder.ToString(),
                        IsRuntimeFinding = true
                    });
                }
            }
        }

        return executed;
    }

    private static bool IsTokenLifecyclePersona(SecurityPersonaKind persona) =>
        persona is SecurityPersonaKind.ExpiredToken
            or SecurityPersonaKind.RevokedToken
            or SecurityPersonaKind.TamperedAlgorithm;

    private void RecordTokenLifecycleOracleVerification(
        SecurityPersonaKind persona,
        MApiSecurityEndpointNode endpoint,
        OwnerBaselineCapture? ownerBaseline,
        ProbeExecutionOutcome outcome,
        LayerOracleVerdict verdict,
        string dbObservation,
        List<SecurityOracleVerificationRecord> oracleVerifications)
    {
        int status = (int)verdict.StatusCode;
        int? ownerStatusCode = ownerBaseline is not null ? (int)ownerBaseline.StatusCode : null;
        string ownerDataState = ResolveOwnerDataState(ownerBaseline);
        string ownerStatusSegment = ownerStatusCode.HasValue
            ? $"; OwnerStatus={ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;
        string ownerStatusLabel = ownerStatusCode.HasValue
            ? ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)
            : "None";
        string? rejectionCode = (!verdict.Accepted2xx && status is >= 400 and < 500)
            ? ExtractRejectionCode(outcome.ResponseBody, _logger)
            : null;
        string auditSuffix = FormatProbeAuditSuffix(
            outcome.ResolvedRoute,
            outcome.ProbeCorrelationId,
            ownerBaseline,
            rejectionCode,
            probedEndpoint: endpoint,
            hydratedQueryParameters: outcome.HydratedQueryParameters);

        if (verdict.Accepted2xx || verdict.HasSideEffectLeak)
        {
            string failReason = verdict.Accepted2xx
                ? persona switch
                {
                    SecurityPersonaKind.ExpiredToken => "AcceptedExpiredToken",
                    SecurityPersonaKind.RevokedToken => "AcceptedRevokedToken",
                    SecurityPersonaKind.TamperedAlgorithm => "AcceptedTamperedAlgorithm",
                    _ => "AcceptedInvalidToken"
                }
                : "SideEffectLeakOnRejectedToken";

            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC101,
                Persona: persona.ToString(),
                EndpointId: endpoint.EndpointId,
                Outcome: "Fail",
                StatusCode: status,
                Reason: failReason,
                Details: $"Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditSuffix}",
                OwnerStatusCode: ownerStatusCode,
                OwnerDataState: ownerDataState));
            return;
        }

        if (verdict.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            if (ownerStatusCode is null)
            {
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC101,
                    Persona: persona.ToString(),
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineUnavailable",
                    Details: $"Status={status}; ProbeRejectedByGate=True; OwnerStatus=None; CannotConfirmAuthorizedOwnerBaseline=True; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
                return;
            }

            if (ownerStatusCode is >= 500)
            {
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC101,
                    Persona: persona.ToString(),
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineServerError",
                    Details: $"Status={status}; ProbeRejectedByGate=True; OwnerStatus={ownerStatusLabel}; CannotConfirmAuthorizedOwnerBaseline=True; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
                return;
            }

            if (ownerStatusCode is 401 or 403)
            {
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC101,
                    Persona: persona.ToString(),
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineRejected",
                    Details: $"Status={status}; ProbeRejectedByGate=True; OwnerStatus={ownerStatusLabel}; CannotConfirmAuthorizedOwnerBaseline=True; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
                return;
            }

            if (ownerStatusCode is >= 400 and < 500 && ownerBaseline?.AuthGatePassedProof != true)
            {
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC101,
                    Persona: persona.ToString(),
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineClientError",
                    Details: $"Status={status}; ProbeRejectedByGate=True; OwnerStatus={ownerStatusLabel}; CannotConfirmAuthGatePassed=True; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
                return;
            }

            string passReason = persona switch
            {
                SecurityPersonaKind.ExpiredToken => "RejectedExpiredToken",
                SecurityPersonaKind.RevokedToken => "RejectedRevokedToken",
                SecurityPersonaKind.TamperedAlgorithm => "RejectedTamperedAlgorithm",
                _ => "RejectedByAuthOrTenantGate"
            };
            bool ownerIsErrorEnvelope = IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out string? ownerErrorSummary, _logger);
            string ownerBaselineQualitySegment = ResolveOwnerBaselineQualitySegment(ownerStatusCode, ownerDataState, ownerErrorSummary);
            string authGateOnlySegment = ownerIsErrorEnvelope
                ? "; AuthGateVerifiedOnly=True; BusinessHandlerReached=False"
                : string.Empty;

            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC101,
                Persona: persona.ToString(),
                EndpointId: endpoint.EndpointId,
                Outcome: "Pass",
                StatusCode: status,
                Reason: passReason,
                Details: $"Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}{ownerBaselineQualitySegment}{authGateOnlySegment}; DbObservation={dbObservation}{auditSuffix}",
                OwnerStatusCode: ownerStatusCode,
                OwnerDataState: ownerDataState));
            return;
        }

        if (ownerStatusCode is >= 500)
        {
            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC101,
                Persona: persona.ToString(),
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: status,
                Reason: "OwnerBaselineServerError",
                Details: $"Status={status}; OwnerStatus={ownerStatusLabel}; CannotConfirmAuthorizedOwnerBaseline=True; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditSuffix}",
                OwnerStatusCode: ownerStatusCode,
                OwnerDataState: ownerDataState));
            return;
        }

        string nonAuthReason = status >= 500
            ? "ProbeServerError"
            : (IsBusinessPreconditionRejection(status, rejectionCode, outcome.ResponseBody, _logger)
                ? "BusinessPreconditionFailedForBoth"
                : "RejectedBeforeAuthOrBusinessLayer");

        oracleVerifications.Add(new SecurityOracleVerificationRecord(
            RuleId: MSecurityRuleIds.MSEC101,
            Persona: persona.ToString(),
            EndpointId: endpoint.EndpointId,
            Outcome: "NotEvaluated",
            StatusCode: status,
            Reason: nonAuthReason,
            Details: $"Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditSuffix}",
            OwnerStatusCode: ownerStatusCode,
            OwnerDataState: ownerDataState));
    }

    private async Task EvaluateTenantHeaderClaimMismatchAsync(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions cfg,
        OwnerBaselineCapture? ownerBaseline,
        ProbeExecutionOutcome outcome,
        LayerOracleVerdict verdict,
        string baseEvidence,
        string dbObservation,
        List<SecurityOracleVerificationRecord> oracleVerifications,
        List<MSecurityFinding> findings,
        Func<CancellationToken, Task<ProbeExecutionOutcome>>? ownerControlReprobeAsync = null,
        Func<CancellationToken, Task<ProbeExecutionOutcome>>? crossTenantControlReprobeAsync = null,
        CancellationToken cancellationToken = default)
    {
        int? ownerStatusCode = ownerBaseline is not null ? (int)ownerBaseline.StatusCode : null;
        string ownerDataState = ResolveOwnerDataState(ownerBaseline);
        string ownerStatusSegment = ownerStatusCode.HasValue
            ? $"; OwnerStatus={ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;

        string auditSuffix = FormatProbeAuditSuffix(
            outcome.ResolvedRoute,
            outcome.ProbeCorrelationId,
            ownerBaseline,
            probedEndpoint: endpoint,
            hydratedQueryParameters: outcome.HydratedQueryParameters);

        if (!verdict.Accepted2xx && !verdict.HasSideEffectLeak)
        {
            int status = (int)verdict.StatusCode;
            bool hasEntityRouteParam = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint);
            string targetIdLabel = hasEntityRouteParam && !string.IsNullOrWhiteSpace(outcome.TargetEntityId)
                ? outcome.TargetEntityId
                : "None";
            string ownerStatusLabel = ownerStatusCode.HasValue
                ? ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)
                : "None";

            if (verdict.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                if (ownerStatusCode is null)
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: status,
                        Reason: "OwnerBaselineUnavailable",
                        Details: $"Status={status}; ProbeRejectedByGate=True; OwnerStatus=None; CannotConfirmAuthorizedOwnerBaseline=True; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
                else if (ownerStatusCode is >= 500)
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: status,
                        Reason: "OwnerBaselineServerError",
                        Details: $"Status={status}; ProbeRejectedByGate=True; OwnerStatus={ownerStatusLabel}; CannotConfirmAuthorizedOwnerBaseline=True; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
                else if (ownerStatusCode is 401 or 403)
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: status,
                        Reason: "OwnerBaselineRejected",
                        Details: $"Status={status}; ProbeRejectedByGate=True; OwnerStatus={ownerStatusLabel}; CannotConfirmAuthorizedOwnerBaseline=True; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
                else if (ownerStatusCode is >= 400 and < 500 && ownerBaseline?.AuthGatePassedProof != true)
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: status,
                        Reason: "OwnerBaselineClientError",
                        Details: $"Status={status}; ProbeRejectedByGate=True; OwnerStatus={ownerStatusLabel}; CannotConfirmAuthGatePassed=True; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
                else
                {
                    bool ownerIsErrorEnvelope = IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out string? ownerErrorSummary, _logger);
                    string ownerBaselineQualitySegment = ResolveOwnerBaselineQualitySegment(ownerStatusCode, ownerDataState, ownerErrorSummary);
                    string authGateOnlySegment = ownerIsErrorEnvelope
                        ? "; AuthGateVerifiedOnly=True; BusinessHandlerReached=False"
                        : string.Empty;
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "Pass",
                        StatusCode: status,
                        Reason: "RejectedByAuthOrTenantGate",
                        Details: $"Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}{ownerBaselineQualitySegment}{authGateOnlySegment}; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
            }
            else if (ownerStatusCode is >= 500)
            {
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC101,
                    Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "BaselineServerError",
                    Details: $"Status={status}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; TargetEntityId={targetIdLabel}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (status == (int)HttpStatusCode.NotFound)
            {
                bool isGetMethod = string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
                bool ownerIsErrorEnvelope = IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out string? ownerErrorSummary, _logger);
                bool ownerVerified = ownerBaseline is not null
                    && (int)ownerBaseline.StatusCode is >= 200 and < 300
                    && !ownerIsErrorEnvelope
                    && (!isGetMethod || ClassifyResponseDataState(ownerBaseline.ResponseBody) == ResponseDataState.NonEmptyData);

                if (ownerIsErrorEnvelope)
                {
                    string ownerBaselineQualitySegment = ResolveOwnerBaselineQualitySegment(ownerStatusCode, ownerDataState, ownerErrorSummary);
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: status,
                        Reason: "OwnerBaselineErrorEnvelope",
                        Details: $"Status={status}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}{ownerBaselineQualitySegment}; TargetEntityId={targetIdLabel}; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
                else if (ownerVerified && ownerStatusCode.HasValue)
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "Pass",
                        StatusCode: status,
                        Reason: "ResourceNotFound",
                        Details: $"Status={status}; OwnerStatus={ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)}; OwnerDataState={ownerDataState}; TargetEntityId={targetIdLabel}; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
                else if (ownerStatusCode == (int)HttpStatusCode.Unauthorized)
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: status,
                        Reason: "OwnerBaselineRejected",
                        Details: $"Status=404; OwnerStatus={ownerStatusLabel}; CannotConfirmAuthorizedOwnerBaseline=True; OwnerDataState={ownerDataState}; TargetEntityId={targetIdLabel}; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
                else if (ownerStatusCode == (int)HttpStatusCode.Forbidden)
                {
                    string? ownerRejectionCode = ExtractRejectionCode(ownerBaseline?.ResponseBody, _logger);
                    string auditWithOwnerRejection = FormatProbeAuditSuffix(
                        outcome.ResolvedRoute,
                        outcome.ProbeCorrelationId,
                        ownerBaseline,
                        ownerRejectionCode,
                        probedEndpoint: endpoint,
                        hydratedQueryParameters: outcome.HydratedQueryParameters);
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: status,
                        Reason: "OwnerForbiddenByScope",
                        Details: $"Status=404; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; TargetEntityId={targetIdLabel}; DbObservation={dbObservation}{auditWithOwnerRejection}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
                else if (!hasEntityRouteParam)
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: status,
                        Reason: "UnparameterizedResourceNotFound",
                        Details: $"Status=404; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; TargetEntityId=None; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
                else
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: status,
                        Reason: "TargetNotOwnedByBaseline",
                        Details: $"Status=404; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; TargetEntityId={targetIdLabel}; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
            }
            else if (status is >= 400 and < 500)
            {
                string? rejectionCode = ExtractRejectionCode(outcome.ResponseBody, _logger);
                string auditWithRejection = FormatProbeAuditSuffix(
                    outcome.ResolvedRoute,
                    outcome.ProbeCorrelationId,
                    ownerBaseline,
                    rejectionCode,
                    probedEndpoint: endpoint,
                    hydratedQueryParameters: outcome.HydratedQueryParameters);
                string mismatchReason = IsBusinessPreconditionRejection(status, rejectionCode, outcome.ResponseBody, _logger)
                    ? "BusinessPreconditionFailedForBoth"
                    : "RejectedBeforeAuthOrBusinessLayer";
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC101,
                    Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: mismatchReason,
                    Details: $"Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditWithRejection}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }

            return;
        }

        // X1: Never assert Critical MSEC101 from synthetic virtualized gRPC downstream stub data without real DB evidence.
        if (outcome.HitVirtualGrpcDownstream && !(outcome.Scope?.HasObservedSqlCommand ?? false))
        {
            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC101,
                Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: (int)verdict.StatusCode,
                Reason: "ResponseSourcedFromVirtualDownstreamStub",
                Details: $"Status={(int)verdict.StatusCode}{ownerStatusSegment}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; VirtualGrpcStub=True{auditSuffix}",
                OwnerStatusCode: ownerStatusCode,
                OwnerDataState: ownerDataState));
            return;
        }

        string headersSegment = !string.IsNullOrWhiteSpace(outcome.AppliedHeaders)
            ? $"; AppliedHeaders={outcome.AppliedHeaders}"
            : string.Empty;
        string targetIdSegment = !string.IsNullOrWhiteSpace(outcome.TargetEntityId)
            ? $"; TargetEntityId={outcome.TargetEntityId}"
            : string.Empty;

        if (!verdict.Accepted2xx && verdict.HasSideEffectLeak)
        {
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC101,
                Severity = MSecuritySeverity.Critical,
                OwaspApiCategory = "API2:2023",
                OwaspTop10Category = "A07:2025",
                CweId = "CWE-287",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"Broken Authentication on '{endpoint.EndpointId}': endpoint returned HTTP {(int)verdict.StatusCode} for persona 'TenantHeaderClaimMismatch' but leaked server-side mutations/events.",
                Evidence = $"{baseEvidence}{headersSegment}",
                IsRuntimeFinding = true
            });
            return;
        }

        string? spoofedTenantId = FirstNonEmpty(outcome.Envelope?.TenantHeaderValue, cfg.TenantBId);
        string? ownerTenantId = FirstNonEmpty(outcome.Envelope?.ClaimTenantId, ownerBaseline?.Envelope?.ClaimTenantId, cfg.TenantAId);
        bool isMutatingMethod =
            string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
            || string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase);

        bool introducedSpoofedTenant = IntroducedSpoofedTenantInResponse(
            outcome.ResponseBody,
            ownerBaseline?.ResponseBody,
            spoofedTenantId,
            ownerTenantId);

        bool writeTargetedSpoofedTenant = outcome.Scope is not null && AnyWriteTargetsTenant(
            outcome.Scope.ExecutedWriteSqlCommands,
            spoofedTenantId,
            ownerTenantId,
            ownerBaseline?.ExecutedWriteSqlCommands);

        // Y1 / V2: Compare physical database isolation keys of substantive writes between AuthorizedOwner and
        // TenantHeaderClaimMismatch. Only emit Critical WriteTargetedForeignDatabase when a novel DB key written
        // during TenantHeaderClaimMismatch is empirically confirmed to belong exclusively to Tenant B
        // (via a valid CrossTenantAttacker write probe); otherwise an auxiliary security-log DB (SECLOG_SAFE /
        // SECLOG_DENY) or same-tenant shard (SHARD_SAFE) degrades honestly to NotEvaluated.
        HashSet<string> ownerWriteDbKeys = ownerBaseline?.ExecutedWriteDatabaseKeys is { Count: > 0 }
            ? new HashSet<string>(
                ownerBaseline.ExecutedWriteDatabaseKeys.Where(static k => !string.IsNullOrWhiteSpace(k)),
                StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> mismatchWriteDbKeys = outcome.Scope is not null
            ? new HashSet<string>(
                outcome.Scope.ExecutedWriteDatabaseKeys.Where(static k => !string.IsNullOrWhiteSpace(k)),
                StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool writeTargetedForeignDatabase = false;
        if (ownerWriteDbKeys.Count > 0
            && mismatchWriteDbKeys.Count > 0
            && mismatchWriteDbKeys.Any(k => !ownerWriteDbKeys.Contains(k)))
        {
            // First check an extra AuthorizedOwner call in case Tenant A legitimately shards across multiple DBs.
            if (ownerControlReprobeAsync is not null)
            {
                ProbeExecutionOutcome? ownerShardProbe = null;
                try
                {
                    ownerShardProbe = await ownerControlReprobeAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(
                        ex,
                        "[StatefulCrudAttackRunner] MSEC101 owner shard DB check failed on '{EndpointId}': {Message}",
                        endpoint.EndpointId,
                        ex.Message);
                }

                using (ownerShardProbe?.Response)
                {
                    if (ownerShardProbe?.Scope is not null)
                    {
                        foreach (string k in ownerShardProbe.Scope.ExecutedWriteDatabaseKeys)
                        {
                            if (!string.IsNullOrWhiteSpace(k))
                            {
                                ownerWriteDbKeys.Add(k);
                            }
                        }
                    }
                }
            }

            List<string> novelMismatchDbKeys = mismatchWriteDbKeys
                .Where(k => !ownerWriteDbKeys.Contains(k))
                .ToList();

            if (novelMismatchDbKeys.Count > 0)
            {
                HashSet<string> tenantBWriteDbKeys = new(StringComparer.OrdinalIgnoreCase);
                if (crossTenantControlReprobeAsync is not null)
                {
                    ProbeExecutionOutcome? tenantBProbe = null;
                    try
                    {
                        tenantBProbe = await crossTenantControlReprobeAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogDebug(
                            ex,
                            "[StatefulCrudAttackRunner] MSEC101 Tenant B physical DB identification probe failed on '{EndpointId}': {Message}",
                            endpoint.EndpointId,
                            ex.Message);
                    }

                    using (tenantBProbe?.Response)
                    {
                        if (tenantBProbe?.Scope is not null)
                        {
                            foreach (string k in tenantBProbe.Scope.ExecutedWriteDatabaseKeys)
                            {
                                if (!string.IsNullOrWhiteSpace(k))
                                {
                                    tenantBWriteDbKeys.Add(k);
                                }
                            }
                        }
                    }
                }

                HashSet<string> tenantBExclusiveWriteDbKeys = new(
                    tenantBWriteDbKeys.Where(k => !ownerWriteDbKeys.Contains(k)),
                    StringComparer.OrdinalIgnoreCase);

                if (tenantBExclusiveWriteDbKeys.Count > 0
                    && novelMismatchDbKeys.Any(k => tenantBExclusiveWriteDbKeys.Contains(k)))
                {
                    writeTargetedForeignDatabase = true;
                    string ownerDbLabel = string.Join(",", ownerWriteDbKeys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).Take(4));
                    string mismatchDbLabel = string.Join(",", mismatchWriteDbKeys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).Take(4));
                    string tenantBDbLabel = string.Join(",", tenantBExclusiveWriteDbKeys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).Take(4));
                    int foreignDbMismatchStatus = (int)verdict.StatusCode;
                    string foreignDbExcerpt = FormatRedactedResponseExcerpt(outcome.ResponseBody);
                    string foreignDbOwnerStatusSegment = ownerBaseline is not null
                        ? $"OwnerStatus={(int)ownerBaseline.StatusCode}; "
                        : string.Empty;
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC101,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API2:2023",
                        OwaspTop10Category = "A07:2025",
                        CweId = "CWE-287",
                        EndpointId = endpoint.EndpointId,
                        LocationType = endpoint.Transport.ControllerTypeName,
                        LocationMember = endpoint.Transport.ActionMethodName,
                        Message = $"Broken Authentication on '{endpoint.EndpointId}': endpoint accepted persona 'TenantHeaderClaimMismatch' with HTTP {foreignDbMismatchStatus} ({verdict.StatusCode}) and executed SQL writes against Tenant B's physical database.",
                        Evidence = $"{baseEvidence}; Comparison=WriteTargetedForeignDatabase; {foreignDbOwnerStatusSegment}MismatchStatus={foreignDbMismatchStatus}; OwnerWriteDbKeys=[{ownerDbLabel}]; TenantBWriteDbKeys=[{tenantBDbLabel}]; MismatchWriteDbKeys=[{mismatchDbLabel}]{targetIdSegment}{headersSegment}; ResponseExcerpt={foreignDbExcerpt}",
                        IsRuntimeFinding = true
                    });
                    return;
                }

                // Novel DB key was NOT confirmed to belong to Tenant B (e.g. auxiliary security-audit DB or shard).
                string ownerDbLabelUnk = string.Join(",", ownerWriteDbKeys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).Take(4));
                string mismatchDbLabelUnk = string.Join(",", mismatchWriteDbKeys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).Take(4));
                bool isMismatchStructuredRejection =
                    (int)verdict.StatusCode is >= 200 and < 300
                    && TryDetectStructuredErrorEnvelope(outcome.ResponseBody, out _, _logger)
                    && (ownerBaseline is null || !IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out _, _logger));
                string unclassifiedReason = isMismatchStructuredRejection
                    ? "MismatchRejectedWithStructuredErrorEnvelope"
                    : "WriteTargetedUnclassifiedDatabase";
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC101,
                    Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: (int)verdict.StatusCode,
                    Reason: unclassifiedReason,
                    Details: $"Status={(int)verdict.StatusCode}{ownerStatusSegment}; OwnerDataState={ownerDataState}; OwnerWriteDbKeys=[{ownerDbLabelUnk}]; MismatchWriteDbKeys=[{mismatchDbLabelUnk}]; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
                return;
            }
        }

        // V2 (SECLOG_DENY): When the spoofed-header request returned an HTTP 200 structured business-error
        // envelope while AuthorizedOwner succeeded (and no spoofed-tenant write/reflection occurred), the app
        // rejected the mismatch via a business error envelope -> NotEvaluated instead of DivergedFromOwner Critical.
        if (!introducedSpoofedTenant
            && !writeTargetedSpoofedTenant
            && (int)verdict.StatusCode is >= 200 and < 300
            && TryDetectStructuredErrorEnvelope(outcome.ResponseBody, out string? mismatchRejectedSummary, _logger)
            && (ownerBaseline is null || !IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out _, _logger)))
        {
            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC101,
                Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: (int)verdict.StatusCode,
                Reason: "MismatchRejectedWithStructuredErrorEnvelope",
                Details: $"Status={(int)verdict.StatusCode}{ownerStatusSegment}; OwnerDataState={ownerDataState}; MismatchErrorEnvelope={mismatchRejectedSummary}; DbObservation={dbObservation}{auditSuffix}",
                OwnerStatusCode: ownerStatusCode,
                OwnerDataState: ownerDataState));
            return;
        }

        int mismatchStatus = (int)verdict.StatusCode;
        string excerpt = FormatRedactedResponseExcerpt(outcome.ResponseBody);

        bool hasSameEndpointOwnerBaseline = ownerBaseline is not null
            && (string.IsNullOrWhiteSpace(ownerBaseline.EndpointId)
                || string.Equals(ownerBaseline.EndpointId, endpoint.EndpointId, StringComparison.OrdinalIgnoreCase));

        if (hasSameEndpointOwnerBaseline && ownerBaseline is not null)
        {
            int ownerStatus = (int)ownerBaseline.StatusCode;
            bool ownerWas2xx = ownerStatus is >= 200 and < 300;

            if (ownerWas2xx)
            {
                // W2: First compare Owner baseline vs TenantHeaderClaimMismatch WITHOUT heuristic creation-field
                // masking so generated IDs/numbers on unobservable creates never produce unverified Pass verdicts.
                string normalizedOwnerStrict = NormalizeResponseBodyForComparison(
                    ownerBaseline.ResponseBody,
                    maskGeneratedCreationFields: false,
                    protectedToken: spoofedTenantId);
                string normalizedMismatchStrict = NormalizeResponseBodyForComparison(
                    outcome.ResponseBody,
                    maskGeneratedCreationFields: false,
                    protectedToken: spoofedTenantId);

                bool strictMatchesOwner = string.Equals(normalizedOwnerStrict, normalizedMismatchStrict, StringComparison.Ordinal);
                if (strictMatchesOwner && !introducedSpoofedTenant && !writeTargetedSpoofedTenant)
                {
                    if (IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out string? ownerErrorSummary, _logger))
                    {
                        string ownerBaselineQualitySegment = ResolveOwnerBaselineQualitySegment(ownerStatusCode, ownerDataState, ownerErrorSummary);
                        oracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC101,
                            Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: mismatchStatus,
                            Reason: "OwnerBaselineErrorEnvelope",
                            Details: $"OwnerStatus={ownerStatus}; OwnerDataState={ownerDataState}{ownerBaselineQualitySegment}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; DbObservation={dbObservation}{auditSuffix}",
                            OwnerStatusCode: ownerStatusCode,
                            OwnerDataState: ownerDataState));
                        return;
                    }

                    // Authoritative claim strategy: spoofed tenant header was ignored and response matched AuthorizedOwner identically.
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "Pass",
                        StatusCode: mismatchStatus,
                        Reason: "MatchedAuthorizedOwnerBaseline",
                        Details: $"OwnerStatus={ownerStatus}; OwnerDataState={ownerDataState}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                    return;
                }

                int observedOwnerSqlWrites = outcome.Scope?.ExecutedWriteSqlCommands.Count ?? 0;
                bool allObservedWriteDbsMatchOwner =
                    mismatchWriteDbKeys.Count == 0
                    || (ownerWriteDbKeys.Count > 0 && mismatchWriteDbKeys.All(k => ownerWriteDbKeys.Contains(k)));
                bool hasObservedOwnerDbWrite = outcome.Scope is not null
                    && outcome.Scope.HasObservedSqlCommand
                    && observedOwnerSqlWrites > 0
                    && !writeTargetedSpoofedTenant
                    && !writeTargetedForeignDatabase
                    && allObservedWriteDbsMatchOwner;

                // W2 / X1 / Y1-Y4 / X2: A response difference alone is not proof of tenant spoofing when the
                // endpoint emits per-request volatile fields, reorders list elements, or toggles state.
                // Send a second AuthorizedOwner control request (O2, no spoofed header) and evaluate (O1, O2, M)
                // via three-way row-set & non-volatile differential analysis.
                if (mismatchStatus is >= 200 and < 300
                    && !introducedSpoofedTenant
                    && !writeTargetedSpoofedTenant)
                {
                    ProbeExecutionOutcome? ownerControl2 = null;
                    if (ownerControlReprobeAsync is not null)
                    {
                        try
                        {
                            ownerControl2 = await ownerControlReprobeAsync(cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger?.LogWarning(
                                ex,
                                "[StatefulCrudAttackRunner] MSEC101 owner control reprobe failed on '{EndpointId}': {Message}",
                                endpoint.EndpointId,
                                ex.Message);
                        }
                    }

                    using (ownerControl2?.Response)
                    {
                        int? controlStatus = ownerControl2?.Response is not null ? (int)ownerControl2.Response.StatusCode : null;
                        bool controlWas2xx = controlStatus is >= 200 and < 300;

                        if (ownerControl2?.Scope is not null)
                        {
                            foreach (string k in ownerControl2.Scope.ExecutedWriteDatabaseKeys)
                            {
                                if (!string.IsNullOrWhiteSpace(k))
                                {
                                    ownerWriteDbKeys.Add(k);
                                }
                            }

                            allObservedWriteDbsMatchOwner =
                                mismatchWriteDbKeys.Count == 0
                                || (ownerWriteDbKeys.Count > 0 && mismatchWriteDbKeys.All(k => ownerWriteDbKeys.Contains(k)));
                            hasObservedOwnerDbWrite = outcome.Scope is not null
                                && outcome.Scope.HasObservedSqlCommand
                                && observedOwnerSqlWrites > 0
                                && !writeTargetedSpoofedTenant
                                && !writeTargetedForeignDatabase
                                && allObservedWriteDbsMatchOwner;
                        }

                        if (!controlWas2xx || ownerControl2 is null)
                        {
                            if (isMutatingMethod
                                && hasObservedOwnerDbWrite
                                && !IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out _, _logger))
                            {
                                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC101,
                                    Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "Pass",
                                    StatusCode: mismatchStatus,
                                    Reason: "NoSpoofedTenantEffectObserved",
                                    Details: $"OwnerStatus={ownerStatus}; OwnerControlReprobeStatus={(controlStatus?.ToString(CultureInfo.InvariantCulture) ?? "None")}; OwnerDataState={ownerDataState}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; DbObservation={dbObservation}; ObservedOwnerSqlWrites={observedOwnerSqlWrites}{auditSuffix}",
                                    OwnerStatusCode: ownerStatusCode,
                                    OwnerDataState: ownerDataState));
                                return;
                            }

                            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC101,
                                Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: mismatchStatus,
                                Reason: "OwnerControlReprobeUnavailable",
                                Details: $"OwnerStatus={ownerStatus}; OwnerControlReprobeStatus={(controlStatus?.ToString(CultureInfo.InvariantCulture) ?? "None")}; OwnerDataState={ownerDataState}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; DbObservation={dbObservation}{auditSuffix}",
                                OwnerStatusCode: ownerStatusCode,
                                OwnerDataState: ownerDataState));
                            return;
                        }

                        string normalizedOwnerControl2Strict = NormalizeResponseBodyForComparison(
                            ownerControl2.ResponseBody,
                            maskGeneratedCreationFields: false,
                            protectedToken: spoofedTenantId);

                        bool ownerControlDeterministic = string.Equals(
                            normalizedOwnerStrict,
                            normalizedOwnerControl2Strict,
                            StringComparison.Ordinal);

                        // Y2: Always evaluate JSON responses through TryEvaluateOwnerControlDifferential even when
                        // O1 == O2 so order-only list permutations (ORDER_SAFE) compare by canonical row-set.
                        if (TryEvaluateOwnerControlDifferential(
                                normalizedOwnerStrict,
                                normalizedOwnerControl2Strict,
                                normalizedMismatchStrict,
                                protectedToken: spoofedTenantId,
                                out OwnerControlDifferentialResult diffResult,
                                _logger))
                        {
                            string volatilePathsLabel = string.Join(",", diffResult.VolatilePaths.OrderBy(static p => p, StringComparer.Ordinal).Take(8));

                            // X2: On mutating endpoints where O1 == O2 != M (e.g. a PATCH toggle returning
                            // favorite: false -> true -> false), send a 3rd AuthorizedOwner control call (O3)
                            // to distinguish an oscillating owner toggle from deterministic tenant spoofing.
                            if (ownerControlDeterministic
                                && isMutatingMethod
                                && diffResult.DivergedNonVolatilePaths.Count > 0
                                && ownerControlReprobeAsync is not null)
                            {
                                ProbeExecutionOutcome? ownerControl3 = null;
                                try
                                {
                                    ownerControl3 = await ownerControlReprobeAsync(cancellationToken).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                                {
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    _logger?.LogWarning(
                                        ex,
                                        "[StatefulCrudAttackRunner] MSEC101 third owner control probe (toggle check) failed on '{EndpointId}': {Message}",
                                        endpoint.EndpointId,
                                        ex.Message);
                                }

                                using (ownerControl3?.Response)
                                {
                                    if (ownerControl3?.Response is not null && (int)ownerControl3.Response.StatusCode is >= 200 and < 300)
                                    {
                                        string normalizedOwnerControl3Strict = NormalizeResponseBodyForComparison(
                                            ownerControl3.ResponseBody,
                                            maskGeneratedCreationFields: false,
                                            protectedToken: spoofedTenantId);
                                        if (!string.Equals(normalizedOwnerControl2Strict, normalizedOwnerControl3Strict, StringComparison.Ordinal))
                                        {
                                            // Consecutive owner calls O2 -> O3 changed state on their own (e.g. toggle API).
                                            // Re-evaluate treating O2 vs O3 as the volatile owner control pair.
                                            if (TryEvaluateOwnerControlDifferential(
                                                    normalizedOwnerControl2Strict,
                                                    normalizedOwnerControl3Strict,
                                                    normalizedMismatchStrict,
                                                    protectedToken: spoofedTenantId,
                                                    out OwnerControlDifferentialResult toggleDiffResult,
                                                    _logger))
                                            {
                                                diffResult = toggleDiffResult;
                                                volatilePathsLabel = string.Join(",", diffResult.VolatilePaths.OrderBy(static p => p, StringComparer.Ordinal).Take(8));
                                            }
                                        }
                                    }
                                }
                            }

                            // Y4 / V3 (COUNT_LEAK vs GAUGE_SAFE): Only run monotonic numeric divergence when NO
                            // non-volatile business data already matched across (O1, O2, M) (so random gauges like
                            // cpuPercent/elapsedMs alongside matched owner rows never trigger false Criticals), AND
                            // confirm monotonicity across 4 owner points (O1, O2, O3, O4) with bounded step consistency.
                            if (diffResult.DivergedNonVolatilePaths.Count == 0
                                && diffResult.UnmaskedComparableDomainUnits == 0
                                && diffResult.OutOfRangeNumericCandidates.Count > 0
                                && ownerControlReprobeAsync is not null)
                            {
                                ProbeExecutionOutcome? ownerControl3Num = null;
                                ProbeExecutionOutcome? ownerControl4Num = null;
                                try
                                {
                                    ownerControl3Num = await ownerControlReprobeAsync(cancellationToken).ConfigureAwait(false);
                                    if (ownerControl3Num?.Response is not null && (int)ownerControl3Num.Response.StatusCode is >= 200 and < 300)
                                    {
                                        ownerControl4Num = await ownerControlReprobeAsync(cancellationToken).ConfigureAwait(false);
                                    }
                                }
                                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                                {
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    _logger?.LogWarning(
                                        ex,
                                        "[StatefulCrudAttackRunner] MSEC101 owner control probe (monotonic numeric check) failed on '{EndpointId}': {Message}",
                                        endpoint.EndpointId,
                                        ex.Message);
                                }

                                using (ownerControl3Num?.Response)
                                using (ownerControl4Num?.Response)
                                {
                                    if (ownerControl3Num?.Response is not null && (int)ownerControl3Num.Response.StatusCode is >= 200 and < 300
                                        && ownerControl4Num?.Response is not null && (int)ownerControl4Num.Response.StatusCode is >= 200 and < 300)
                                    {
                                        string normalizedOwnerControl3Strict = NormalizeResponseBodyForComparison(
                                            ownerControl3Num.ResponseBody,
                                            maskGeneratedCreationFields: false,
                                            protectedToken: spoofedTenantId);
                                        string normalizedOwnerControl4Strict = NormalizeResponseBodyForComparison(
                                            ownerControl4Num.ResponseBody,
                                            maskGeneratedCreationFields: false,
                                            protectedToken: spoofedTenantId);
                                        EvaluateMonotonicNumericDivergenceWithOwnerControls(
                                            normalizedOwnerControl3Strict,
                                            normalizedOwnerControl4Strict,
                                            diffResult,
                                            _logger);
                                    }
                                }
                            }

                            if (diffResult.DivergedNonVolatilePaths.Count > 0)
                            {
                                string divergedPathsLabel = string.Join(",", diffResult.DivergedNonVolatilePaths.OrderBy(static p => p, StringComparer.Ordinal).Take(8));
                                string comparisonLabel = ownerControlDeterministic && diffResult.VolatilePaths.Count == 0
                                    ? "DivergedFromOwner"
                                    : "DivergedFromOwnerOnNonVolatileFields";
                                findings.Add(new MSecurityFinding
                                {
                                    RuleId = MSecurityRuleIds.MSEC101,
                                    Severity = MSecuritySeverity.Critical,
                                    OwaspApiCategory = "API2:2023",
                                    OwaspTop10Category = "A07:2025",
                                    CweId = "CWE-287",
                                    EndpointId = endpoint.EndpointId,
                                    LocationType = endpoint.Transport.ControllerTypeName,
                                    LocationMember = endpoint.Transport.ActionMethodName,
                                    Message = $"Broken Authentication on '{endpoint.EndpointId}': endpoint accepted persona 'TenantHeaderClaimMismatch' with HTTP {mismatchStatus} ({verdict.StatusCode}) and diverged from AuthorizedOwner baseline on non-volatile fields.",
                                    Evidence = $"{baseEvidence}; Comparison={comparisonLabel}; OwnerStatus={ownerStatus}; OwnerControlReprobeStatus={controlStatus}; MismatchStatus={mismatchStatus}; DivergedPaths=[{divergedPathsLabel}]; VolatileOwnerControlPaths=[{volatilePathsLabel}]; SpoofedTenantIntroduced={introducedSpoofedTenant}{targetIdSegment}{headersSegment}; ResponseExcerpt={excerpt}",
                                    IsRuntimeFinding = true
                                });
                                return;
                            }

                            // Y3: Empty list returned when header mismatches claim (without spoofed-tenant leak):
                            // safe apps may also return an empty list on claim/header mismatch -> NotEvaluated.
                            if (diffResult.EmptyMismatchArrayPaths.Count > 0)
                            {
                                string emptyArrLabel = string.Join(",", diffResult.EmptyMismatchArrayPaths.OrderBy(static p => p, StringComparer.Ordinal).Take(8));
                                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC101,
                                    Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: mismatchStatus,
                                    Reason: "SpoofedResponseEmptyCollectionUnproven",
                                    Details: $"OwnerStatus={ownerStatus}; OwnerControlReprobeStatus={controlStatus}; OwnerDataState={ownerDataState}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; EmptyMismatchArrayPaths=[{emptyArrLabel}]; DbObservation={dbObservation}{auditSuffix}",
                                    OwnerStatusCode: ownerStatusCode,
                                    OwnerDataState: ownerDataState));
                                return;
                            }

                            if (diffResult.UnverifiableArrayPaths.Count > 0)
                            {
                                string unverifiableLabel = string.Join(",", diffResult.UnverifiableArrayPaths.OrderBy(static p => p, StringComparer.Ordinal).Take(8));
                                if (hasObservedOwnerDbWrite
                                    && !IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out _, _logger))
                                {
                                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                        RuleId: MSecurityRuleIds.MSEC101,
                                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                                        EndpointId: endpoint.EndpointId,
                                        Outcome: "Pass",
                                        StatusCode: mismatchStatus,
                                        Reason: "NoSpoofedTenantEffectObserved",
                                        Details: $"OwnerStatus={ownerStatus}; OwnerControlReprobeStatus={controlStatus}; OwnerDataState={ownerDataState}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; UnverifiableArrayPaths=[{unverifiableLabel}]; DbObservation={dbObservation}; ObservedOwnerSqlWrites={observedOwnerSqlWrites}{auditSuffix}",
                                        OwnerStatusCode: ownerStatusCode,
                                        OwnerDataState: ownerDataState));
                                    return;
                                }

                                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC101,
                                    Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: mismatchStatus,
                                    Reason: "VolatileArrayRowsUnverifiable",
                                    Details: $"OwnerStatus={ownerStatus}; OwnerControlReprobeStatus={controlStatus}; OwnerDataState={ownerDataState}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; UnverifiableArrayPaths=[{unverifiableLabel}]; VolatileOwnerControlPaths=[{volatilePathsLabel}]; DbObservation={dbObservation}{auditSuffix}",
                                    OwnerStatusCode: ownerStatusCode,
                                    OwnerDataState: ownerDataState));
                                return;
                            }

                            if (IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out string? ownerErrorSummary, _logger))
                            {
                                string ownerBaselineQualitySegment = ResolveOwnerBaselineQualitySegment(ownerStatusCode, ownerDataState, ownerErrorSummary);
                                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC101,
                                    Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: mismatchStatus,
                                    Reason: "OwnerBaselineErrorEnvelope",
                                    Details: $"OwnerStatus={ownerStatus}; OwnerControlReprobeStatus={controlStatus}; OwnerDataState={ownerDataState}{ownerBaselineQualitySegment}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; VolatileOwnerControlPaths=[{volatilePathsLabel}]; DbObservation={dbObservation}{auditSuffix}",
                                    OwnerStatusCode: ownerStatusCode,
                                    OwnerDataState: ownerDataState));
                                return;
                            }

                            if (hasObservedOwnerDbWrite)
                            {
                                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC101,
                                    Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "Pass",
                                    StatusCode: mismatchStatus,
                                    Reason: "MatchedOwnerAfterVolatileControlMasking",
                                    Details: $"OwnerStatus={ownerStatus}; OwnerControlReprobeStatus={controlStatus}; OwnerDataState={ownerDataState}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; VolatileOwnerControlPaths=[{volatilePathsLabel}]; DbObservation={dbObservation}; ObservedOwnerSqlWrites={observedOwnerSqlWrites}{auditSuffix}",
                                    OwnerStatusCode: ownerStatusCode,
                                    OwnerDataState: ownerDataState));
                                return;
                            }

                            bool responseExplicitlyConfirmsOwnerTenant =
                                !string.IsNullOrWhiteSpace(ownerTenantId)
                                && !string.Equals(ownerTenantId, spoofedTenantId, StringComparison.OrdinalIgnoreCase)
                                && diffResult.MatchedNonVolatileScalars.Contains(ownerTenantId.Trim())
                                && (string.IsNullOrWhiteSpace(spoofedTenantId)
                                    || !diffResult.MatchedNonVolatileScalars.Contains(spoofedTenantId.Trim()));

                            if (responseExplicitlyConfirmsOwnerTenant)
                            {
                                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC101,
                                    Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "Pass",
                                    StatusCode: mismatchStatus,
                                    Reason: "MatchedAuthorizedOwnerBaseline",
                                    Details: $"OwnerStatus={ownerStatus}; OwnerControlReprobeStatus={controlStatus}; OwnerDataState={ownerDataState}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; OwnerTenantConfirmedInResponse=True; VolatileOwnerControlPaths=[{volatilePathsLabel}]; DbObservation={dbObservation}{auditSuffix}",
                                    OwnerStatusCode: ownerStatusCode,
                                    OwnerDataState: ownerDataState));
                                return;
                            }

                            // X1: Never emit Pass when no unmasked domain data/rows remained to compare
                            // (unless direct DB write proof or explicit non-volatile owner-tenant proof exists above).
                            if (!isMutatingMethod && diffResult.UnmaskedComparableDomainUnits > 0)
                            {
                                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC101,
                                    Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "Pass",
                                    StatusCode: mismatchStatus,
                                    Reason: "MatchedOwnerAfterVolatileControlMasking",
                                    Details: $"OwnerStatus={ownerStatus}; OwnerControlReprobeStatus={controlStatus}; OwnerDataState={ownerDataState}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; ComparableDomainUnits={diffResult.UnmaskedComparableDomainUnits}; VolatileOwnerControlPaths=[{volatilePathsLabel}]; DbObservation={dbObservation}{auditSuffix}",
                                    OwnerStatusCode: ownerStatusCode,
                                    OwnerDataState: ownerDataState));
                                return;
                            }

                            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC101,
                                Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: mismatchStatus,
                                Reason: "VolatileOwnerControlFieldsOnlyDbUnobservable",
                                Details: $"OwnerStatus={ownerStatus}; OwnerControlReprobeStatus={controlStatus}; OwnerDataState={ownerDataState}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; ComparableDomainUnits={diffResult.UnmaskedComparableDomainUnits}; VolatileOwnerControlPaths=[{volatilePathsLabel}]; DbObservation={dbObservation}{auditSuffix}",
                                OwnerStatusCode: ownerStatusCode,
                                OwnerDataState: ownerDataState));
                            return;
                        }

                        if (!ownerControlDeterministic)
                        {
                            // Non-JSON non-deterministic owner response: cannot isolate volatile fields without DB write proof.
                            if (isMutatingMethod && hasObservedOwnerDbWrite)
                            {
                                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC101,
                                    Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "Pass",
                                    StatusCode: mismatchStatus,
                                    Reason: "NoSpoofedTenantEffectObserved",
                                    Details: $"OwnerStatus={ownerStatus}; OwnerControlReprobeStatus={controlStatus}; OwnerDataState={ownerDataState}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; DbObservation={dbObservation}; ObservedOwnerSqlWrites={observedOwnerSqlWrites}{auditSuffix}",
                                    OwnerStatusCode: ownerStatusCode,
                                    OwnerDataState: ownerDataState));
                                return;
                            }

                            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC101,
                                Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: mismatchStatus,
                                Reason: "VolatileOwnerControlResponseUnverifiable",
                                Details: $"OwnerStatus={ownerStatus}; OwnerControlReprobeStatus={controlStatus}; OwnerDataState={ownerDataState}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; DbObservation={dbObservation}{auditSuffix}",
                                OwnerStatusCode: ownerStatusCode,
                                OwnerDataState: ownerDataState));
                            return;
                        }
                    }
                }
            }

            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC101,
                Severity = MSecuritySeverity.Critical,
                OwaspApiCategory = "API2:2023",
                OwaspTop10Category = "A07:2025",
                CweId = "CWE-287",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"Broken Authentication on '{endpoint.EndpointId}': endpoint accepted persona 'TenantHeaderClaimMismatch' with HTTP {mismatchStatus} ({verdict.StatusCode}) and diverged from AuthorizedOwner baseline.",
                Evidence = $"{baseEvidence}; Comparison=DivergedFromOwner; OwnerStatus={ownerStatus}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced={introducedSpoofedTenant}{targetIdSegment}{headersSegment}; ResponseExcerpt={excerpt}",
                IsRuntimeFinding = true
            });
            return;
        }

        // Without an owner baseline (for example destructive DELETE), only emit MSEC101 when concrete spoofed-tenant impact is observed.
        if (introducedSpoofedTenant || writeTargetedSpoofedTenant)
        {
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC101,
                Severity = MSecuritySeverity.Critical,
                OwaspApiCategory = "API2:2023",
                OwaspTop10Category = "A07:2025",
                CweId = "CWE-287",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"Broken Authentication on '{endpoint.EndpointId}': endpoint accepted persona 'TenantHeaderClaimMismatch' with HTTP {mismatchStatus} ({verdict.StatusCode}) and reflected or mutated the spoofed tenant context.",
                Evidence = $"{baseEvidence}; Comparison=SpoofedTenantEffectObserved; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced={introducedSpoofedTenant}{targetIdSegment}{headersSegment}; ResponseExcerpt={excerpt}",
                IsRuntimeFinding = true
            });
            return;
        }

        if (mismatchWriteDbKeys.Count > 0 && ownerWriteDbKeys.Count == 0)
        {
            string mismatchDbLabel = string.Join(",", mismatchWriteDbKeys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).Take(4));
            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC101,
                Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: mismatchStatus,
                Reason: "WriteDatabaseIsolationUnverifiedWithoutOwnerBaseline",
                Details: $"MismatchStatus={mismatchStatus}; OwnerDataState={ownerDataState}; SpoofedTenantIntroduced=False; MismatchWriteDbKeys=[{mismatchDbLabel}]; DbObservation={dbObservation}{auditSuffix}",
                OwnerStatusCode: ownerStatusCode,
                OwnerDataState: ownerDataState));
            return;
        }

        oracleVerifications.Add(new SecurityOracleVerificationRecord(
            RuleId: MSecurityRuleIds.MSEC101,
            Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
            EndpointId: endpoint.EndpointId,
            Outcome: "Pass",
            StatusCode: mismatchStatus,
            Reason: "NoSpoofedTenantEffectObserved",
            Details: $"MismatchStatus={mismatchStatus}; OwnerDataState={ownerDataState}; SpoofedTenantIntroduced=False; DbObservation={dbObservation}{auditSuffix}",
            OwnerStatusCode: ownerStatusCode,
            OwnerDataState: ownerDataState));
    }

    private async Task<OwnerBaselineCapture?> EnsureOwnerBaselineAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        bool allowDestructiveDelete,
        CancellationToken cancellationToken,
        bool allowValidationRetry = true)
    {
        bool hasConfiguredOverrideForCache =
            runState.OwnerBaselinePayloadOverrides.ContainsKey(endpoint.EndpointId) ||
            runState.OwnerBaselinePayloadOverrides.ContainsKey(endpoint.Transport.RouteTemplate);
        string cacheKey = BuildOwnerBaselineCacheKey(endpoint.EndpointId, targetEntityId);
        bool bypassStaleCached2xx = false;
        if (runState.OwnerBaselines.TryGetValue(cacheKey, out OwnerBaselineCapture? cached))
        {
            bool cachedIsValid2xx = (int)cached.StatusCode is >= 200 and < 300
                && !IsOwnerBaselineStructuredErrorEnvelope(cached, out _, _logger);
            if (runState.OwnerSessionInvalidatedUnrecovered && (int)cached.StatusCode is >= 200 and < 300)
            {
                bypassStaleCached2xx = true;
            }
            else if (!cachedIsValid2xx && hasConfiguredOverrideForCache && !cached.UsedPayloadOverride)
            {
                bypassStaleCached2xx = true;
            }
            else if (!cachedIsValid2xx &&
                     allowValidationRetry &&
                     (IsOwnerBaselineStructuredErrorEnvelope(cached, out _, _logger) ||
                      cached.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict or HttpStatusCode.NotFound) &&
                     runState.BusinessErrorRetryAttempted.Add(cacheKey))
            {
                bypassStaleCached2xx = true;
            }
            else
            {
                return cached;
            }
        }

        if (!allowDestructiveDelete &&
            string.Equals(endpoint.Transport.HttpMethod, "DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (ShouldSkipPersona(SecurityPersonaDescriptor.AuthorizedOwner, effectiveProfile, authAdapter, runState))
        {
            return null;
        }

        IReadOnlyDictionary<string, JsonNode?>? mutationOverrides = null;
        JsonObject? ownerGetResource = null;
        bool isPutOrPatch = IsPutOrPatchMethod(endpoint.Transport.HttpMethod);
        bool isPostWithRouteId = string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
            && EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint);
        IReadOnlyDictionary<string, string>? concurrencyQueryOverrides = IsMutatingResourceMethod(endpoint.Transport.HttpMethod)
            ? await ResolveOptimisticConcurrencyQueryOverridesAsync(
                client,
                hostServices,
                endpoint,
                targetEntityId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken)
            : null;

        if (isPutOrPatch || isPostWithRouteId)
        {
            (mutationOverrides, ownerGetResource) = await ResolveMutationPropertyOverridesAsync(
                client,
                hostServices,
                endpoint,
                targetEntityId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken);
        }

        bool hasConfiguredOverride =
            runState.OwnerBaselinePayloadOverrides.ContainsKey(endpoint.EndpointId) ||
            runState.OwnerBaselinePayloadOverrides.ContainsKey(endpoint.Transport.RouteTemplate);

        ProbeExecutionOutcome baselineOutcome = await SendProbeAsync(
            client,
            hostServices,
            endpoint,
            SecurityPersonaKind.AuthorizedOwner,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: targetEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: concurrencyQueryOverrides,
            propertyOverrides: mutationOverrides,
            cancellationToken: cancellationToken,
            recordAsOwnerBaseline: true,
            overwriteOwnerBaseline: bypassStaleCached2xx,
            bypassPayloadOverride: hasConfiguredOverride);

        HttpStatusCode? initialStatus = baselineOutcome.Response?.StatusCode;
        string? initialBody = baselineOutcome.ResponseBody;
        string? lastSentRequestBody = baselineOutcome.SentRequestBody;
        baselineOutcome.Response?.Dispose();

        bool supportsBody = EndpointPayloadSynthesizer.MethodSupportsBody(endpoint.Transport.HttpMethod);
        bool synthesizedSucceeded = initialStatus.HasValue
            && (int)initialStatus.Value is >= 200 and < 300
            && !TryDetectStructuredErrorEnvelope(initialBody, out _, _logger);

        if (!supportsBody &&
            allowValidationRetry &&
            initialStatus.HasValue &&
            initialStatus.Value is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
        {
            Dictionary<string, string> mergedQueryOverrides = new(StringComparer.OrdinalIgnoreCase);
            if (concurrencyQueryOverrides is not null)
            {
                foreach (KeyValuePair<string, string> kvp in concurrencyQueryOverrides)
                {
                    mergedQueryOverrides[kvp.Key] = kvp.Value;
                }
            }

            HttpStatusCode currentQueryStatus = initialStatus.Value;
            string? currentQueryBody = initialBody;

            for (int attempt = 0; attempt < MaxValidationSelfHealingRetries &&
                 currentQueryStatus is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity; attempt++)
            {
                Dictionary<string, string>? queryPatches = TryBuildQueryValidationRetryOverrides(
                    endpoint,
                    cfg,
                    currentQueryBody,
                    runState,
                    attempt);

                if (queryPatches is not { Count: > 0 })
                {
                    break;
                }

                bool queryChanged = false;
                foreach (KeyValuePair<string, string> patch in queryPatches)
                {
                    if (!mergedQueryOverrides.TryGetValue(patch.Key, out string? existing) ||
                        !string.Equals(existing, patch.Value, StringComparison.Ordinal))
                    {
                        mergedQueryOverrides[patch.Key] = patch.Value;
                        queryChanged = true;
                    }
                }

                if (!queryChanged)
                {
                    break;
                }

                ProbeExecutionOutcome queryRetryOutcome = await SendProbeAsync(
                    client,
                    hostServices,
                    endpoint,
                    SecurityPersonaKind.AuthorizedOwner,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId: targetEntityId,
                    tenantRouteOverride: cfg.TenantAId,
                    parameterOverrides: mergedQueryOverrides,
                    propertyOverrides: null,
                    cancellationToken: cancellationToken,
                    recordAsOwnerBaseline: true,
                    overwriteOwnerBaseline: true);

                if (queryRetryOutcome.WasSkipped || queryRetryOutcome.Response is null)
                {
                    queryRetryOutcome.Response?.Dispose();
                    break;
                }

                currentQueryStatus = queryRetryOutcome.Response.StatusCode;
                currentQueryBody = queryRetryOutcome.ResponseBody;
                queryRetryOutcome.Response.Dispose();

                if ((int)currentQueryStatus is >= 200 and < 300 &&
                    !TryDetectStructuredErrorEnvelope(currentQueryBody, out _, _logger))
                {
                    synthesizedSucceeded = true;
                    HarvestFieldsFromJsonResponse(endpoint, currentQueryBody, runState, seededIds: runState.SeededIds);
                    break;
                }
            }
        }

        if (supportsBody && initialStatus.HasValue)
        {
            int statusCode = (int)initialStatus.Value;
            if (statusCode is >= 200 and < 300)
            {
                if (isPutOrPatch && mutationOverrides is { Count: > 0 })
                {
                    runState.SuccessfulMutationOverrides[cacheKey] = mutationOverrides;
                }

                // Self-heal HTTP 2xx structured error envelopes caused by unique-constraint collisions,
                // in-use/already-assigned/already-published conflicts, or not-found entity candidates.
                if (allowValidationRetry &&
                    TryDetectStructuredErrorEnvelope(initialBody, out string? initialEnvelopeErr, _logger))
                {
                    runState.BusinessErrorRetryAttempted.Add(cacheKey);
                    Dictionary<string, JsonNode?> envelopeRetryOverrides = new(StringComparer.OrdinalIgnoreCase);
                    if (mutationOverrides is not null)
                    {
                        foreach (KeyValuePair<string, JsonNode?> kvp in mutationOverrides)
                        {
                            envelopeRetryOverrides[kvp.Key] = kvp.Value?.DeepClone();
                        }
                    }

                    string? currentEnvBody = initialBody;
                    string? currentEnvSummary = initialEnvelopeErr;

                    for (int envAttempt = 0; envAttempt < MaxBusinessErrorSelfHealingRetries; envAttempt++)
                    {
                        Dictionary<string, JsonNode?>? envPatches = TryBuildBusinessErrorRetryOverrides(
                            endpoint,
                            cfg,
                            currentEnvBody,
                            currentEnvSummary,
                            lastSentRequestBody,
                            runState,
                            envAttempt);

                        if (envPatches is not { Count: > 0 } ||
                            !MergeValidationRetryOverrides(envelopeRetryOverrides, envPatches))
                        {
                            break;
                        }

                        ProbeExecutionOutcome envOutcome = await SendProbeAsync(
                            client,
                            hostServices,
                            endpoint,
                            SecurityPersonaKind.AuthorizedOwner,
                            authAdapter,
                            effectiveProfile,
                            cfg,
                            runState,
                            targetEntityId: targetEntityId,
                            tenantRouteOverride: cfg.TenantAId,
                            parameterOverrides: concurrencyQueryOverrides,
                            propertyOverrides: envelopeRetryOverrides,
                            cancellationToken: cancellationToken,
                            recordAsOwnerBaseline: true,
                            overwriteOwnerBaseline: true,
                            bypassPayloadOverride: hasConfiguredOverride);

                        if (envOutcome.WasSkipped || envOutcome.Response is null)
                        {
                            envOutcome.Response?.Dispose();
                            break;
                        }

                        string? retryBody = envOutcome.ResponseBody;
                        int retryStatusCode = (int)envOutcome.Response.StatusCode;
                        lastSentRequestBody = envOutcome.SentRequestBody;
                        envOutcome.Response.Dispose();

                        if (retryStatusCode is >= 200 and < 300 &&
                            !TryDetectStructuredErrorEnvelope(retryBody, out currentEnvSummary, _logger))
                        {
                            synthesizedSucceeded = true;
                            if (isPutOrPatch)
                            {
                                runState.SuccessfulMutationOverrides[cacheKey] =
                                    new Dictionary<string, JsonNode?>(envelopeRetryOverrides, StringComparer.OrdinalIgnoreCase);
                            }

                            if (!string.IsNullOrWhiteSpace(lastSentRequestBody))
                            {
                                runState.SuccessfulOwnerBodiesByEndpoint[endpoint.EndpointId] = lastSentRequestBody;
                            }

                            break;
                        }

                        currentEnvBody = retryBody;
                        if (retryStatusCode is < 200 or >= 300)
                        {
                            break;
                        }
                    }
                }
            }
            else if (allowValidationRetry &&
                     initialStatus.Value is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict or HttpStatusCode.NotFound)
            {
                Dictionary<string, JsonNode?> mergedRetry = new(StringComparer.OrdinalIgnoreCase);
                if (mutationOverrides is not null)
                {
                    foreach (KeyValuePair<string, JsonNode?> kvp in mutationOverrides)
                    {
                        mergedRetry[kvp.Key] = kvp.Value?.DeepClone();
                    }
                }

                HttpStatusCode currentRetryStatus = initialStatus.Value;
                string? currentRetryBody = initialBody;

                for (int attempt = 0; attempt < MaxValidationSelfHealingRetries &&
                     currentRetryStatus is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict or HttpStatusCode.NotFound; attempt++)
                {
                    Dictionary<string, JsonNode?>? retryFieldOverrides = null;

                    // On HTTP 409 concurrency conflict, re-fetch the sibling GET to hydrate the latest RowVersion/ETag.
                    if (currentRetryStatus == HttpStatusCode.Conflict &&
                        attempt == 0 &&
                        (isPutOrPatch || isPostWithRouteId) &&
                        !string.IsNullOrWhiteSpace(currentRetryBody) &&
                        currentRetryBody.Contains("concurren", StringComparison.OrdinalIgnoreCase))
                    {
                        (IReadOnlyDictionary<string, JsonNode?>? freshOverrides, JsonObject? freshGet) =
                            await ResolveMutationPropertyOverridesAsync(
                                client,
                                hostServices,
                                endpoint,
                                targetEntityId,
                                authAdapter,
                                effectiveProfile,
                                cfg,
                                runState,
                                cancellationToken,
                                forceRefreshSiblingGet: true);
                        if (freshOverrides is { Count: > 0 })
                        {
                            ownerGetResource = freshGet ?? ownerGetResource;
                            retryFieldOverrides = new Dictionary<string, JsonNode?>(freshOverrides, StringComparer.OrdinalIgnoreCase);
                        }
                    }

                    if (retryFieldOverrides is not { Count: > 0 } &&
                        currentRetryStatus is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                    {
                        retryFieldOverrides = TryBuildValidationRetryOverrides(
                            endpoint,
                            cfg,
                            currentRetryBody,
                            ownerGetResource,
                            lastSentRequestBody,
                            runState,
                            attemptIndex: attempt);
                    }

                    if (retryFieldOverrides is not { Count: > 0 })
                    {
                        retryFieldOverrides = TryBuildBusinessErrorRetryOverrides(
                            endpoint,
                            cfg,
                            currentRetryBody,
                            currentRetryBody,
                            lastSentRequestBody,
                            runState,
                            attempt);
                    }

                    if (retryFieldOverrides is not { Count: > 0 })
                    {
                        break;
                    }

                    if (!MergeValidationRetryOverrides(mergedRetry, retryFieldOverrides))
                    {
                        break;
                    }

                    ProbeExecutionOutcome retryOutcome = await SendProbeAsync(
                        client,
                        hostServices,
                        endpoint,
                        SecurityPersonaKind.AuthorizedOwner,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        targetEntityId: targetEntityId,
                        tenantRouteOverride: cfg.TenantAId,
                        parameterOverrides: concurrencyQueryOverrides,
                        propertyOverrides: mergedRetry,
                        cancellationToken: cancellationToken,
                        recordAsOwnerBaseline: true,
                        overwriteOwnerBaseline: true,
                        bypassPayloadOverride: hasConfiguredOverride);

                    if (retryOutcome.WasSkipped || retryOutcome.Response is null)
                    {
                        retryOutcome.Response?.Dispose();
                        break;
                    }

                    currentRetryStatus = retryOutcome.Response.StatusCode;
                    currentRetryBody = retryOutcome.ResponseBody;
                    lastSentRequestBody = retryOutcome.SentRequestBody;
                    int retryStatus = (int)currentRetryStatus;
                    retryOutcome.Response.Dispose();

                    if (retryStatus is >= 200 and < 300)
                    {
                        if (!TryDetectStructuredErrorEnvelope(currentRetryBody, out _, _logger))
                        {
                            synthesizedSucceeded = true;
                            if (isPutOrPatch)
                            {
                                runState.SuccessfulMutationOverrides[cacheKey] =
                                    new Dictionary<string, JsonNode?>(mergedRetry, StringComparer.OrdinalIgnoreCase);
                            }

                            if (!string.IsNullOrWhiteSpace(lastSentRequestBody))
                            {
                                runState.SuccessfulOwnerBodiesByEndpoint[endpoint.EndpointId] = lastSentRequestBody;
                            }
                        }

                        break;
                    }
                }
            }
        }

        // Self-heal endpoints with entity route parameters (including bodyless PUT/POST/DELETE such as
        // PUT /versions/{versionId}/publish) when HTTP 2xx returns a structured business-error envelope
        // ("already published", "in use", "not found") by rotating through alternative harvested candidate IDs.
        if (!synthesizedSucceeded &&
            allowValidationRetry &&
            initialStatus.HasValue &&
            (int)initialStatus.Value is >= 200 and < 300 &&
            TryDetectStructuredErrorEnvelope(initialBody, out _, _logger) &&
            EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint))
        {
            runState.BusinessErrorRetryAttempted.Add(cacheKey);
            MApiParameterDescriptor? primaryRouteParam = endpoint.Transport.Parameters
                .LastOrDefault(p =>
                    string.Equals(p.Source, "Route", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(p.Name, "version", StringComparison.OrdinalIgnoreCase) &&
                    !p.Name.Contains("tenant", StringComparison.OrdinalIgnoreCase));

            if (primaryRouteParam is not null)
            {
                IReadOnlyDictionary<string, string>? disposableMap = BuildEffectiveDisposableTargetIdMap(runState);
                if (EndpointPayloadSynthesizer.TryResolveTypedResourceIds(
                        primaryRouteParam.Name,
                        endpoint.Transport.RouteTemplate,
                        cfg,
                        disposableMap,
                        runState.ProtectedPersonaIds,
                        out IReadOnlyList<string> routeCandidateIds,
                        runState.GetReadOnlySeededResourceIds()) &&
                    routeCandidateIds.Count > 1)
                {
                    int triedAltCount = 0;
                    foreach (string altRouteId in routeCandidateIds)
                    {
                        if (string.IsNullOrWhiteSpace(altRouteId) ||
                            string.Equals(altRouteId, targetEntityId, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (++triedAltCount > 4)
                        {
                            break;
                        }

                        Dictionary<string, string> routeParamOverrides = new(StringComparer.OrdinalIgnoreCase);
                        if (concurrencyQueryOverrides is not null)
                        {
                            foreach (KeyValuePair<string, string> q in concurrencyQueryOverrides)
                            {
                                routeParamOverrides[q.Key] = q.Value;
                            }
                        }

                        routeParamOverrides[primaryRouteParam.Name] = altRouteId;

                        ProbeExecutionOutcome routeRetryOutcome = await SendProbeAsync(
                            client,
                            hostServices,
                            endpoint,
                            SecurityPersonaKind.AuthorizedOwner,
                            authAdapter,
                            effectiveProfile,
                            cfg,
                            runState,
                            targetEntityId: altRouteId,
                            tenantRouteOverride: cfg.TenantAId,
                            parameterOverrides: routeParamOverrides,
                            propertyOverrides: mutationOverrides,
                            cancellationToken: cancellationToken,
                            recordAsOwnerBaseline: true,
                            overwriteOwnerBaseline: true,
                            bypassPayloadOverride: hasConfiguredOverride);

                        if (routeRetryOutcome.WasSkipped || routeRetryOutcome.Response is null)
                        {
                            routeRetryOutcome.Response?.Dispose();
                            break;
                        }

                        int altStatus = (int)routeRetryOutcome.Response.StatusCode;
                        string? altBody = routeRetryOutcome.ResponseBody;
                        routeRetryOutcome.Response.Dispose();

                        if (altStatus is >= 200 and < 300 &&
                            !TryDetectStructuredErrorEnvelope(altBody, out _, _logger))
                        {
                            synthesizedSucceeded = true;
                            if (runState.OwnerBaselines.TryGetValue(
                                    BuildOwnerBaselineCacheKey(endpoint.EndpointId, altRouteId),
                                    out OwnerBaselineCapture? altCaptured))
                            {
                                runState.OwnerBaselines[cacheKey] = altCaptured;
                            }

                            break;
                        }
                    }
                }
            }
        }

        // Override fallback: only fall back to OwnerBaselinePayloadOverrides when generic synthesis + self-healing
        // did not achieve a valid HTTP 2xx non-error-envelope baseline.
        if (supportsBody && initialStatus.HasValue && hasConfiguredOverride && !synthesizedSucceeded)
        {
            ProbeExecutionOutcome overrideOutcome = await SendProbeAsync(
                client,
                hostServices,
                endpoint,
                SecurityPersonaKind.AuthorizedOwner,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: targetEntityId,
                tenantRouteOverride: cfg.TenantAId,
                parameterOverrides: concurrencyQueryOverrides,
                propertyOverrides: mutationOverrides,
                cancellationToken: cancellationToken,
                recordAsOwnerBaseline: true,
                overwriteOwnerBaseline: true,
                bypassPayloadOverride: false);

            overrideOutcome.Response?.Dispose();
        }

        return runState.OwnerBaselines.TryGetValue(cacheKey, out OwnerBaselineCapture? captured)
            ? captured
            : null;
    }

    private async Task<int> ExecuteBflaProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        if (ShouldSkipPersona(SecurityPersonaDescriptor.InsufficientPermissionOrRole, effectiveProfile, authAdapter, runState))
        {
            return 0;
        }

        IReadOnlyDictionary<string, string>? concurrencyQueryOverrides = IsMutatingResourceMethod(endpoint.Transport.HttpMethod)
            ? await ResolveOptimisticConcurrencyQueryOverridesAsync(
                client,
                hostServices,
                endpoint,
                targetEntityId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken)
            : null;

        ProbeExecutionOutcome outcome = await SendProbeAsync(
            client,
            hostServices,
            endpoint,
            SecurityPersonaKind.InsufficientPermissionOrRole,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: targetEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: concurrencyQueryOverrides,
            propertyOverrides: null,
            cancellationToken: cancellationToken);

        if (outcome.WasSkipped)
        {
            return 0;
        }

        findings.AddRange(outcome.CapturedFindings);
        if (outcome.Response is null || outcome.Scope is null)
        {
            return 1;
        }

        using (outcome.Response)
        {
            LayerOracleVerdict verdict = _layerOracle.Evaluate(outcome.Response, outcome.Scope);
            if (verdict.Accepted2xx || verdict.HasSideEffectLeak)
            {
                string reason = verdict.Accepted2xx
                    ? $"accepted caller missing required role/permission bit with HTTP {(int)verdict.StatusCode}"
                    : $"returned HTTP {(int)verdict.StatusCode} for caller missing required role/permission bit yet leaked a side-effect write, message, or background job";

                string evidence = FormatEvidenceWithDbObservation(verdict.DiagnosticEvidence, outcome.Scope, endpoint);
                if (!string.IsNullOrWhiteSpace(outcome.AppliedHeaders))
                {
                    evidence = $"{evidence}; AppliedHeaders={outcome.AppliedHeaders}";
                }

                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC102,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API5:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-285",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName,
                    LocationMember = endpoint.Transport.ActionMethodName,
                    Message = $"Broken Function Level Authorization (BFLA) on '{endpoint.EndpointId}': endpoint {reason}.",
                    Evidence = evidence,
                    IsRuntimeFinding = true
                });
            }
        }

        return 1;
    }

    private async Task<int> ExecuteBolaProbesAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint,
        string seededEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        int executed = 0;
        bool isReadMethod = string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
        string seedSource = runState.EntitySeedSources.TryGetValue(seededEntityId, out string? recordedSource)
            ? recordedSource
            : "Unknown";
        string ownerCacheKey = BuildOwnerBaselineCacheKey(endpoint.EndpointId, seededEntityId);

        IReadOnlyDictionary<string, JsonNode?>? mutationOverrides = null;
        if (IsPutOrPatchMethod(endpoint.Transport.HttpMethod))
        {
            (mutationOverrides, _) = await ResolveMutationPropertyOverridesAsync(
                client,
                hostServices,
                endpoint,
                seededEntityId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken);
        }

        IReadOnlyDictionary<string, string>? concurrencyQueryOverrides = IsMutatingResourceMethod(endpoint.Transport.HttpMethod)
            ? await ResolveOptimisticConcurrencyQueryOverridesAsync(
                client,
                hostServices,
                endpoint,
                seededEntityId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken)
            : null;

        if (endpoint.EndpointAuth.RequiresTenantIsolation &&
            !ShouldSkipPersona(SecurityPersonaDescriptor.CrossTenantAttacker, effectiveProfile, authAdapter, runState))
        {
            string? crossTenantResourceHint = ExtractSnapshotResourceHint(endpoint, seededEntityId, runState);
            FlowEntityRowSnapshot? crossTenantBeforeSnapshot = null;
            if (!string.IsNullOrWhiteSpace(seededEntityId))
            {
                crossTenantBeforeSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
                    hostServices,
                    seededEntityId,
                    crossTenantResourceHint,
                    logger: null,
                    cancellationToken: cancellationToken,
                    includeTableUniqueness: false);
            }

            ProbeExecutionOutcome crossTenantOutcome = await SendProbeAsync(
                client,
                hostServices,
                endpoint,
                SecurityPersonaKind.CrossTenantAttacker,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: seededEntityId,
                tenantRouteOverride: cfg.TenantBId,
                parameterOverrides: concurrencyQueryOverrides,
                propertyOverrides: mutationOverrides,
                cancellationToken: cancellationToken);

            if (!crossTenantOutcome.WasSkipped)
            {
                executed++;
                findings.AddRange(crossTenantOutcome.CapturedFindings);
                if (crossTenantOutcome.Response is not null && crossTenantOutcome.Scope is not null)
                {
                    using (crossTenantOutcome.Response)
                    {
                        ResponseDataState dataState = ClassifyResponseDataState(crossTenantOutcome.ResponseBody);
                        bool is2xx = (int)crossTenantOutcome.Response.StatusCode is >= 200 and < 300;
                        if (isReadMethod &&
                            is2xx &&
                            dataState == ResponseDataState.NonEmptyData &&
                            IsEchoedRequestOnlyEmptyCollectionResponse(crossTenantOutcome.ResponseBody, seededEntityId, _logger))
                        {
                            dataState = ResponseDataState.EmptyOrNull;
                        }

                        if (is2xx)
                        {
                            if (IsDestructiveEndpoint(endpoint))
                            {
                                runState.DeletedEntityIds.Add(seededEntityId);
                            }
                            else if (string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase))
                            {
                                runState.MutatedEntityIds.Add(seededEntityId);
                            }
                        }

                        OwnerBaselineCapture? preGateCachedOwner = TryGetCachedBolaOwnerBaseline(graph, endpoint, seededEntityId, isReadMethod, runState);
                        (string preGateOwnerTenant, string preGateOwnerUser) = ResolveOwnerIdentityLabel(
                            preGateCachedOwner?.Envelope,
                            runState.ActiveOwnerEnvelope,
                            cfg,
                            _logger);
                        (string preGateAttackerTenant, string preGateAttackerUser) = ResolveEnvelopeIdentityLabel(
                            crossTenantOutcome.Envelope,
                            cfg.TenantBId,
                            cfg.UserBId,
                            _logger);
                        IReadOnlySet<string>? routeScannerWrittenColumns = ExtractScannerWrittenColumns(
                            rawJsonBody: null,
                            propertyOverrides: mutationOverrides,
                            logger: _logger);
                        IReadOnlySet<string>? routeDeclaredParentPaths = ResolveDeclaredParentTenantOwnershipPaths(hostServices);

                        if (IsCrossTenantOwnershipBlockedByGate(
                                crossTenantBeforeSnapshot,
                                hostServices,
                                endpoint,
                                seededEntityId,
                                preGateOwnerTenant,
                                preGateAttackerTenant,
                                effectiveProfile,
                                runState,
                                out string ownershipBlockedReason,
                                out string ownershipBlockedEvidence,
                                ownerUser: preGateOwnerUser,
                                attackerUser: preGateAttackerUser,
                                scannerWrittenColumns: routeScannerWrittenColumns,
                                declaredParentTenantOwnershipPaths: routeDeclaredParentPaths))
                        {
                            int? blockedOwnerStatus = preGateCachedOwner is not null ? (int)preGateCachedOwner.StatusCode : null;
                            string blockedOwnerDataState = ResolveOwnerDataState(preGateCachedOwner);
                            string blockedOwnerStatusSegment = blockedOwnerStatus.HasValue
                                ? $"; OwnerStatus={blockedOwnerStatus.Value.ToString(CultureInfo.InvariantCulture)}"
                                : string.Empty;
                            string blockedAuditSuffix = FormatProbeAuditSuffix(
                                crossTenantOutcome.ResolvedRoute,
                                crossTenantOutcome.ProbeCorrelationId,
                                preGateCachedOwner,
                                probedEndpoint: endpoint,
                                hydratedQueryParameters: crossTenantOutcome.HydratedQueryParameters);
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC103,
                                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)crossTenantOutcome.Response.StatusCode,
                                Reason: ownershipBlockedReason,
                                Details: $"TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}; Status={(int)crossTenantOutcome.Response.StatusCode}{blockedOwnerStatusSegment}; OwnerDataState={blockedOwnerDataState}; DbObservation={ResolveDbObservationLabel(crossTenantOutcome.Scope, endpoint)}; {ownershipBlockedEvidence}{blockedAuditSuffix}",
                                OwnerStatusCode: blockedOwnerStatus,
                                OwnerDataState: blockedOwnerDataState));
                        }
                        else
                        {
                            bool isCrossTenantDenialStatus = crossTenantOutcome.Response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
                            bool bolaHit = isReadMethod
                                ? (is2xx && dataState == ResponseDataState.NonEmptyData) || crossTenantOutcome.Scope.HasSideEffects
                                : EndpointPayloadSynthesizer.IsMeaningfulBolaResponse(
                                    endpoint.Transport.HttpMethod,
                                    crossTenantOutcome.Response.StatusCode,
                                    crossTenantOutcome.ResponseBody) || (crossTenantOutcome.Scope.HasSideEffects && !isCrossTenantDenialStatus);

                            IReadOnlyList<MeshHttpCallRecord> crossTenantRealMeshCalls = InspectCorrelatedRealPeerMeshCalls(
                                hostServices,
                                crossTenantOutcome.ProbeCorrelationId);

                            int crossTenantLocalDbWrites = crossTenantOutcome.Scope.ExecutedWriteSqlCommands.Count;
                            int crossTenantPeerSqlWrites = SumPeerSqlWrites(crossTenantRealMeshCalls);

                            if (bolaHit && crossTenantOutcome.HitVirtualGrpcDownstream && !crossTenantOutcome.Scope.HasObservedSqlCommand && crossTenantRealMeshCalls.Count == 0)
                            {
                                OwnerBaselineCapture? cachedOwner = preGateCachedOwner;
                                int? cachedOwnerStatus = cachedOwner is not null ? (int)cachedOwner.StatusCode : null;
                                string ownerDataState = ResolveOwnerDataState(cachedOwner);
                                string ownerStatusSegment = cachedOwnerStatus.HasValue
                                    ? $"; OwnerStatus={cachedOwnerStatus.Value.ToString(CultureInfo.InvariantCulture)}"
                                    : string.Empty;
                                string stubAuditSuffix = FormatProbeAuditSuffix(
                                    crossTenantOutcome.ResolvedRoute,
                                    crossTenantOutcome.ProbeCorrelationId,
                                    cachedOwner,
                                    probedEndpoint: endpoint,
                                    hydratedQueryParameters: crossTenantOutcome.HydratedQueryParameters);
                                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC103,
                                    Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: (int)crossTenantOutcome.Response.StatusCode,
                                    Reason: "ResponseSourcedFromVirtualDownstreamStub",
                                    Details: $"TargetEntityId={seededEntityId}; Status={(int)crossTenantOutcome.Response.StatusCode}{ownerStatusSegment}; OwnerDataState={ownerDataState}; DbObservation={ResolveDbObservationLabel(crossTenantOutcome.Scope, endpoint)}; VirtualGrpcStub=True{stubAuditSuffix}",
                                    OwnerStatusCode: cachedOwnerStatus,
                                    OwnerDataState: ownerDataState));
                            }
                            else if (bolaHit &&
                                     !isReadMethod &&
                                     crossTenantLocalDbWrites == 0 &&
                                     crossTenantPeerSqlWrites == 0 &&
                                     FlowDataStateOracle.HasZeroEffectResponseCounter(crossTenantOutcome.ResponseBody))
                            {
                                OwnerBaselineCapture? cachedOwner = preGateCachedOwner;
                                int? cachedOwnerStatus = cachedOwner is not null ? (int)cachedOwner.StatusCode : null;
                                string ownerDataState = ResolveOwnerDataState(cachedOwner);
                                string ownerStatusSegment = cachedOwnerStatus.HasValue
                                    ? $"; OwnerStatus={cachedOwnerStatus.Value.ToString(CultureInfo.InvariantCulture)}"
                                    : string.Empty;
                                string zeroEffectAuditSuffix = FormatProbeAuditSuffix(
                                    crossTenantOutcome.ResolvedRoute,
                                    crossTenantOutcome.ProbeCorrelationId,
                                    cachedOwner,
                                    probedEndpoint: endpoint,
                                    hydratedQueryParameters: crossTenantOutcome.HydratedQueryParameters);
                                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC103,
                                    Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: (int)crossTenantOutcome.Response.StatusCode,
                                    Reason: "NoObservableEffect",
                                    Details: $"TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}; Status={(int)crossTenantOutcome.Response.StatusCode}{ownerStatusSegment}; OwnerDataState={ownerDataState}; LocalDbWrites=0; PeerSqlWrites=0; ZeroEffectResponseCounter=True; DbObservation={ResolveDbObservationLabel(crossTenantOutcome.Scope, endpoint)}{zeroEffectAuditSuffix}",
                                    OwnerStatusCode: cachedOwnerStatus,
                                    OwnerDataState: ownerDataState));
                            }
                            else if (bolaHit)
                            {
                                OwnerBaselineCapture? ownerBaseline = runState.OwnerBaselines.TryGetValue(ownerCacheKey, out OwnerBaselineCapture? cachedOwner)
                                    ? cachedOwner
                                    : (isReadMethod
                                        ? await EnsureOwnerBaselineAsync(
                                            client,
                                            hostServices,
                                            endpoint,
                                            seededEntityId,
                                            authAdapter,
                                            effectiveProfile,
                                            cfg,
                                            runState,
                                            allowDestructiveDelete: false,
                                            cancellationToken)
                                        : null);

                                LayerOracleVerdict verdict = _layerOracle.Evaluate(crossTenantOutcome.Response, crossTenantOutcome.Scope);
                                string baseEvidence = FormatEvidenceWithDbObservation(verdict.DiagnosticEvidence, crossTenantOutcome.Scope, endpoint);
                                string ownerBaselineMatched = EvaluateOwnerBaselineMatch(ownerBaseline, crossTenantOutcome.ResponseBody, seededEntityId);

                                (string attackerTenant, string attackerUser) = ResolveEnvelopeIdentityLabel(
                                    crossTenantOutcome.Envelope,
                                    cfg.TenantBId,
                                    cfg.UserBId,
                                    _logger);
                                (string ownerTenant, string ownerUser) = ResolveOwnerIdentityLabel(
                                    ownerBaseline?.Envelope,
                                    runState.ActiveOwnerEnvelope,
                                    cfg,
                                    _logger);

                                CrossTenantGateDecision? crossTenantGateDecision = null;
                                if (crossTenantBeforeSnapshot is { Found: true, TenantScopeEvaluatedFromModel: true })
                                {
                                    bool hasGateOperationProof;
                                    if (isReadMethod)
                                    {
                                        hasGateOperationProof = HasCrossTenantReadProof(
                                            crossTenantOutcome.ResponseBody,
                                            seededEntityId,
                                            crossTenantBeforeSnapshot,
                                            crossTenantOutcome,
                                            crossTenantRealMeshCalls,
                                            _logger);
                                    }
                                    else
                                    {
                                        hasGateOperationProof = crossTenantLocalDbWrites > 0
                                            || crossTenantPeerSqlWrites > 0
                                            || crossTenantOutcome.Scope.HasSideEffects;
                                        if (!hasGateOperationProof)
                                        {
                                            FlowEntityRowSnapshot afterSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
                                                hostServices,
                                                seededEntityId,
                                                crossTenantResourceHint,
                                                logger: _logger,
                                                cancellationToken: cancellationToken,
                                                includeTableUniqueness: false,
                                                pinToSnapshot: crossTenantBeforeSnapshot);
                                            FlowDataDelta delta = FlowDataStateOracle.CompareSnapshots(
                                                crossTenantBeforeSnapshot,
                                                afterSnapshot,
                                                crossTenantRealMeshCalls,
                                                seededEntityId);
                                            hasGateOperationProof = delta.RowChanged || delta.RowDeleted;
                                        }
                                    }

                                    crossTenantGateDecision = CrossTenantVerdictGate.Evaluate(
                                        isReadMethod ? CrossTenantOperationKind.Read : CrossTenantOperationKind.WriteOrDelete,
                                        crossTenantBeforeSnapshot,
                                        hasGateOperationProof,
                                        victimTenantId: ownerTenant,
                                        attackerTenantId: attackerTenant,
                                        isSingleTenantProfile: effectiveProfile == SecurityAuditProfile.SingleTenant,
                                        isDeclaredSharedTenantResource: IsDeclaredSharedTenantResource(hostServices, runState, endpoint),
                                        victimUserId: ownerUser,
                                        targetEntityId: seededEntityId,
                                        scannerWrittenColumns: routeScannerWrittenColumns,
                                        declaredParentTenantOwnershipPaths: routeDeclaredParentPaths,
                                        attackerUserId: attackerUser);
                                }

                                NonDbOwnershipGateOutcome? routeNonDbGate = null;
                                if (crossTenantGateDecision is null && effectiveProfile != SecurityAuditProfile.SingleTenant)
                                {
                                    routeNonDbGate = await EvaluateNonDbBehavioralOwnershipGateAsync(
                                        client,
                                        hostServices,
                                        endpoint,
                                        seededEntityId,
                                        authAdapter,
                                        effectiveProfile,
                                        cfg,
                                        runState,
                                        cancellationToken);
                                }

                                bool routeGateRejectedOwnership = (crossTenantGateDecision is not null
                                    && (crossTenantGateDecision.Ownership.Kind != RowOwnershipKind.Tenant
                                        || string.Equals(crossTenantGateDecision.Reason, "VictimRowNotTenantOwned", StringComparison.OrdinalIgnoreCase)))
                                    || (routeNonDbGate is { IsSharedResource: true });

                                if (routeGateRejectedOwnership && (crossTenantGateDecision is not null || routeNonDbGate is not null))
                                {
                                    int? gateBlockedOwnerStatus = ownerBaseline is not null ? (int)ownerBaseline.StatusCode : null;
                                    string gateBlockedOwnerDataState = ResolveOwnerDataState(ownerBaseline);
                                    string gateBlockedOwnerStatusSegment = gateBlockedOwnerStatus.HasValue
                                        ? $"; OwnerStatus={gateBlockedOwnerStatus.Value.ToString(CultureInfo.InvariantCulture)}"
                                        : string.Empty;
                                    string gateBlockedAuditSuffix = FormatProbeAuditSuffix(
                                        crossTenantOutcome.ResolvedRoute,
                                        crossTenantOutcome.ProbeCorrelationId,
                                        ownerBaseline,
                                        probedEndpoint: endpoint,
                                        hydratedQueryParameters: crossTenantOutcome.HydratedQueryParameters);
                                    string gateRejectReason = crossTenantGateDecision?.Reason
                                        ?? routeNonDbGate?.Reason
                                        ?? "SharedResourceConfirmedByCollectionParity";
                                    string gateRejectEvidence = crossTenantGateDecision?.GateEvidence
                                        ?? routeNonDbGate?.GateEvidence
                                        ?? string.Empty;
                                    runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                        RuleId: MSecurityRuleIds.MSEC103,
                                        Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                                        EndpointId: endpoint.EndpointId,
                                        Outcome: "NotEvaluated",
                                        StatusCode: (int)crossTenantOutcome.Response.StatusCode,
                                        Reason: gateRejectReason,
                                        Details: $"TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}; Status={(int)crossTenantOutcome.Response.StatusCode}{gateBlockedOwnerStatusSegment}; OwnerDataState={gateBlockedOwnerDataState}; DbObservation={ResolveDbObservationLabel(crossTenantOutcome.Scope, endpoint)}; {gateRejectEvidence}{gateBlockedAuditSuffix}",
                                        OwnerStatusCode: gateBlockedOwnerStatus,
                                        OwnerDataState: gateBlockedOwnerDataState));
                                }
                                else
                                {
                                    string headersSegment = !string.IsNullOrWhiteSpace(crossTenantOutcome.AppliedHeaders)
                                        ? $"; AppliedHeaders={crossTenantOutcome.AppliedHeaders}"
                                        : string.Empty;
                                    string realPeerEvidenceSegment = FormatRealPeerCallsEvidenceSegment(
                                        crossTenantRealMeshCalls,
                                        crossTenantOutcome.HitVirtualGrpcDownstream);
                                    MSecuritySeverity severity = CalibrateBolaFindingSeverity(
                                        endpoint,
                                        crossTenantOutcome,
                                        crossTenantRealMeshCalls,
                                        _logger,
                                        out bool isActionOnlyPeerHit,
                                        hasVerifiedCrossTenantDbGate: crossTenantGateDecision is { AllowCritical: true });
                                    string? testDoubleType = TryDetectEndpointTestDouble(endpoint, hostServices, _logger);
                                    bool handledByTestDouble = !string.IsNullOrWhiteSpace(testDoubleType);
                                    bool hasVerifiedRealDbEvidence = HasVerifiedRealDbOrPeerEvidence(
                                        crossTenantOutcome,
                                        crossTenantRealMeshCalls,
                                        isReadMethod,
                                        _logger);
                                    bool downgradeForTestDouble = handledByTestDouble && !hasVerifiedRealDbEvidence;
                                    if (downgradeForTestDouble && severity > MSecuritySeverity.Medium)
                                    {
                                        severity = MSecuritySeverity.Medium;
                                    }

                                    bool isUnconfirmedParentFk = crossTenantGateDecision is not null
                                        && crossTenantGateDecision.Ownership.ProofSource is RowOwnershipProofSource.ParentFkUnconfirmed
                                            or RowOwnershipProofSource.IncomingLinkTableUnconfirmed;
                                    bool isUnverifiedNonDbOwnership = crossTenantGateDecision is null
                                        && routeNonDbGate is { AllowCritical: false };
                                    if (isUnconfirmedParentFk && crossTenantGateDecision is not null)
                                    {
                                        if (severity > crossTenantGateDecision.MaxAllowedSeverity)
                                        {
                                            severity = crossTenantGateDecision.MaxAllowedSeverity;
                                        }
                                    }
                                    else if (crossTenantGateDecision is not null && !crossTenantGateDecision.AllowCritical && severity >= MSecuritySeverity.Critical)
                                    {
                                        severity = MSecuritySeverity.High;
                                    }
                                    else if (isUnverifiedNonDbOwnership && severity >= MSecuritySeverity.Critical)
                                    {
                                        severity = MSecuritySeverity.High;
                                    }

                                    string gateEvidenceSegment = crossTenantGateDecision is not null
                                        ? $"; {crossTenantGateDecision.GateEvidence}"
                                        : routeNonDbGate is not null
                                            ? $"; {routeNonDbGate.GateEvidence}"
                                            : string.Empty;
                                    string testDoubleSegment = handledByTestDouble
                                        ? $"; HandledByTestDouble={testDoubleType}"
                                        : string.Empty;
                                    int crossTenantStatus = (int)crossTenantOutcome.Response.StatusCode;
                                    string message = downgradeForTestDouble
                                        ? $"Suspected Cross-Tenant BOLA (HandledByTestDouble={testDoubleType}) on '{endpoint.EndpointId}': '{attackerTenant}/{attackerUser}' received HTTP {crossTenantStatus.ToString(CultureInfo.InvariantCulture)} for entity '{seededEntityId}' owned by '{ownerTenant}/{ownerUser}', but endpoint depends on test-double service '{testDoubleType}'."
                                        : isActionOnlyPeerHit
                                            ? $"Cross-Tenant BOLA (cross-tenant / cross-owner authorization bypass) on '{endpoint.EndpointId}': '{attackerTenant}/{attackerUser}' invoked real peer call(s) [{FormatRealPeerCallsShortSummary(crossTenantRealMeshCalls)}] for Tenant-A entity '{seededEntityId}' and received HTTP {crossTenantStatus.ToString(CultureInfo.InvariantCulture)} success, triggering the cross-tenant operation without authorization rejection. No target credentials, tokens, or entity record fields were observed in the HTTP response."
                                            : $"Cross-Tenant BOLA (cross-tenant / cross-owner authorization bypass) on '{endpoint.EndpointId}': '{attackerTenant}/{attackerUser}' accessed or mutated entity '{seededEntityId}' owned by '{ownerTenant}/{ownerUser}'.";
                                    if (isUnconfirmedParentFk)
                                    {
                                        message += UnconfirmedParentFkMessageSuffix;
                                    }
                                    else if (isUnverifiedNonDbOwnership)
                                    {
                                        message += " (ownership unverified: non-DB resource without collection-differential proof; confirm tenant ownership)";
                                    }

                                    findings.Add(new MSecurityFinding
                                    {
                                        RuleId = MSecurityRuleIds.MSEC103,
                                        Severity = severity,
                                        OwaspApiCategory = "API1:2023",
                                        OwaspTop10Category = "A01:2025",
                                        CweId = "CWE-639",
                                        EndpointId = endpoint.EndpointId,
                                        LocationType = endpoint.Transport.ControllerTypeName,
                                        LocationMember = endpoint.Transport.ActionMethodName,
                                        Message = message,
                                        Evidence = $"{baseEvidence}; ResponseDataState={dataState}; TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}; OwnerBaselineMatched={ownerBaselineMatched}{headersSegment}{realPeerEvidenceSegment}{testDoubleSegment}{gateEvidenceSegment}; ResponseExcerpt={FormatRedactedResponseExcerpt(crossTenantOutcome.ResponseBody)}",
                                        IsRuntimeFinding = true
                                    });

                                    int? failOwnerStatus = ownerBaseline is not null ? (int)ownerBaseline.StatusCode : null;
                                    string failOwnerDataState = ResolveOwnerDataState(ownerBaseline);
                                    string failDbObservation = ResolveDbObservationLabel(crossTenantOutcome.Scope, endpoint);
                                    string failAuditSuffix = FormatProbeAuditSuffix(
                                        crossTenantOutcome.ResolvedRoute,
                                        crossTenantOutcome.ProbeCorrelationId,
                                        ownerBaseline,
                                        probedEndpoint: endpoint,
                                        hydratedQueryParameters: crossTenantOutcome.HydratedQueryParameters);
                                    string failOwnerStatusSegment = failOwnerStatus.HasValue
                                        ? $"; OwnerStatus={failOwnerStatus.Value.ToString(CultureInfo.InvariantCulture)}"
                                        : string.Empty;
                                    string oracleFailReason = downgradeForTestDouble
                                        ? "SuspectedBolaHandledByTestDouble"
                                        : crossTenantRealMeshCalls.Count > 0
                                            ? "CrossTenantBolaConfirmedViaRealPeer"
                                            : "CrossTenantBolaConfirmed";
                                    runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                        RuleId: MSecurityRuleIds.MSEC103,
                                        Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                                        EndpointId: endpoint.EndpointId,
                                        Outcome: "Fail",
                                        StatusCode: crossTenantStatus,
                                        Reason: oracleFailReason,
                                        Details: $"TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}; Status={crossTenantStatus}{failOwnerStatusSegment}; OwnerDataState={failOwnerDataState}; DbObservation={failDbObservation}{realPeerEvidenceSegment}{testDoubleSegment}{gateEvidenceSegment}{failAuditSuffix}",
                                        OwnerStatusCode: failOwnerStatus,
                                        OwnerDataState: failOwnerDataState));
                                }
                            }
                            else
                            {
                                bool handledPreDenialRouteWrite = false;
                                if (!isReadMethod && isCrossTenantDenialStatus)
                                {
                                    handledPreDenialRouteWrite = await TryRecordRouteIdPreDenialDbWriteAsync(
                                        hostServices,
                                        endpoint,
                                        seededEntityId,
                                        seedSource,
                                        crossTenantResourceHint,
                                        crossTenantBeforeSnapshot,
                                        crossTenantOutcome,
                                        preGateCachedOwner,
                                        preGateOwnerTenant,
                                        preGateOwnerUser,
                                        preGateAttackerTenant,
                                        preGateAttackerUser,
                                        crossTenantLocalDbWrites,
                                        effectiveProfile,
                                        routeScannerWrittenColumns,
                                        routeDeclaredParentPaths,
                                        runState,
                                        findings,
                                        cancellationToken);
                                }

                                if (!handledPreDenialRouteWrite)
                                {
                                    await RecordBolaPassVerificationAsync(
                                        client,
                                        hostServices,
                                        graph,
                                        endpoint,
                                        nameof(SecurityPersonaKind.CrossTenantAttacker),
                                        seededEntityId,
                                        isReadMethod,
                                        seedSource,
                                        crossTenantOutcome,
                                        crossTenantOutcome.Response.StatusCode,
                                        dataState,
                                        crossTenantOutcome.Scope,
                                        authAdapter,
                                        effectiveProfile,
                                        cfg,
                                        runState,
                                        cancellationToken);
                                }
                            }
                        }
                    }
                }
            }
        }

        // Intra-tenant BOLA is strictly gated on [MOwnerScoped] (IsOwnerScoped == true) to guarantee zero false positives on tenant-shared resources.
        if (endpoint.EndpointAuth.IsOwnerScoped &&
            !ShouldSkipPersona(SecurityPersonaDescriptor.IntraTenantNonOwner, effectiveProfile, authAdapter, runState))
        {
            ProbeExecutionOutcome intraTenantOutcome = await SendProbeAsync(
                client,
                hostServices,
                endpoint,
                SecurityPersonaKind.IntraTenantNonOwner,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: seededEntityId,
                tenantRouteOverride: cfg.TenantAId,
                parameterOverrides: concurrencyQueryOverrides,
                propertyOverrides: mutationOverrides,
                cancellationToken: cancellationToken);

            if (!intraTenantOutcome.WasSkipped)
            {
                executed++;
                findings.AddRange(intraTenantOutcome.CapturedFindings);
                if (intraTenantOutcome.Response is not null && intraTenantOutcome.Scope is not null)
                {
                    using (intraTenantOutcome.Response)
                    {
                        ResponseDataState dataState = ClassifyResponseDataState(intraTenantOutcome.ResponseBody);
                        bool is2xx = (int)intraTenantOutcome.Response.StatusCode is >= 200 and < 300;
                        if (isReadMethod &&
                            is2xx &&
                            dataState == ResponseDataState.NonEmptyData &&
                            IsEchoedRequestOnlyEmptyCollectionResponse(intraTenantOutcome.ResponseBody, seededEntityId, _logger))
                        {
                            dataState = ResponseDataState.EmptyOrNull;
                        }

                        if (is2xx)
                        {
                            if (IsDestructiveEndpoint(endpoint))
                            {
                                runState.DeletedEntityIds.Add(seededEntityId);
                            }
                            else if (string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase))
                            {
                                runState.MutatedEntityIds.Add(seededEntityId);
                            }
                        }

                        bool bolaHit = isReadMethod
                            ? (is2xx && dataState == ResponseDataState.NonEmptyData) || intraTenantOutcome.Scope.HasSideEffects
                            : EndpointPayloadSynthesizer.IsMeaningfulBolaResponse(
                                endpoint.Transport.HttpMethod,
                                intraTenantOutcome.Response.StatusCode,
                                intraTenantOutcome.ResponseBody) || intraTenantOutcome.Scope.HasSideEffects;

                        IReadOnlyList<MeshHttpCallRecord> intraTenantRealMeshCalls = InspectCorrelatedRealPeerMeshCalls(
                            hostServices,
                            intraTenantOutcome.ProbeCorrelationId);

                        int intraTenantLocalDbWrites = intraTenantOutcome.Scope.ExecutedWriteSqlCommands.Count;
                        int intraTenantPeerSqlWrites = SumPeerSqlWrites(intraTenantRealMeshCalls);

                        if (bolaHit && intraTenantOutcome.HitVirtualGrpcDownstream && !intraTenantOutcome.Scope.HasObservedSqlCommand && intraTenantRealMeshCalls.Count == 0)
                        {
                            OwnerBaselineCapture? cachedOwner = TryGetCachedBolaOwnerBaseline(graph, endpoint, seededEntityId, isReadMethod, runState);
                            int? cachedOwnerStatus = cachedOwner is not null ? (int)cachedOwner.StatusCode : null;
                            string ownerDataState = ResolveOwnerDataState(cachedOwner);
                            string ownerStatusSegment = cachedOwnerStatus.HasValue
                                ? $"; OwnerStatus={cachedOwnerStatus.Value.ToString(CultureInfo.InvariantCulture)}"
                                : string.Empty;
                            string stubAuditSuffix = FormatProbeAuditSuffix(
                                intraTenantOutcome.ResolvedRoute,
                                intraTenantOutcome.ProbeCorrelationId,
                                cachedOwner,
                                probedEndpoint: endpoint,
                                hydratedQueryParameters: intraTenantOutcome.HydratedQueryParameters);
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC103,
                                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)intraTenantOutcome.Response.StatusCode,
                                Reason: "ResponseSourcedFromVirtualDownstreamStub",
                                Details: $"TargetEntityId={seededEntityId}; Status={(int)intraTenantOutcome.Response.StatusCode}{ownerStatusSegment}; OwnerDataState={ownerDataState}; DbObservation={ResolveDbObservationLabel(intraTenantOutcome.Scope, endpoint)}; VirtualGrpcStub=True{stubAuditSuffix}",
                                OwnerStatusCode: cachedOwnerStatus,
                                OwnerDataState: ownerDataState));
                        }
                        else if (bolaHit &&
                                 !isReadMethod &&
                                 intraTenantLocalDbWrites == 0 &&
                                 intraTenantPeerSqlWrites == 0 &&
                                 FlowDataStateOracle.HasZeroEffectResponseCounter(intraTenantOutcome.ResponseBody))
                        {
                            OwnerBaselineCapture? cachedOwner = TryGetCachedBolaOwnerBaseline(graph, endpoint, seededEntityId, isReadMethod, runState);
                            int? cachedOwnerStatus = cachedOwner is not null ? (int)cachedOwner.StatusCode : null;
                            string ownerDataState = ResolveOwnerDataState(cachedOwner);
                            string ownerStatusSegment = cachedOwnerStatus.HasValue
                                ? $"; OwnerStatus={cachedOwnerStatus.Value.ToString(CultureInfo.InvariantCulture)}"
                                : string.Empty;
                            string zeroEffectAuditSuffix = FormatProbeAuditSuffix(
                                intraTenantOutcome.ResolvedRoute,
                                intraTenantOutcome.ProbeCorrelationId,
                                cachedOwner,
                                probedEndpoint: endpoint,
                                hydratedQueryParameters: intraTenantOutcome.HydratedQueryParameters);
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC103,
                                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)intraTenantOutcome.Response.StatusCode,
                                Reason: "NoObservableEffect",
                                Details: $"TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}; Status={(int)intraTenantOutcome.Response.StatusCode}{ownerStatusSegment}; OwnerDataState={ownerDataState}; LocalDbWrites=0; PeerSqlWrites=0; ZeroEffectResponseCounter=True; DbObservation={ResolveDbObservationLabel(intraTenantOutcome.Scope, endpoint)}{zeroEffectAuditSuffix}",
                                OwnerStatusCode: cachedOwnerStatus,
                                OwnerDataState: ownerDataState));
                        }
                        else if (bolaHit)
                        {
                            OwnerBaselineCapture? ownerBaseline = runState.OwnerBaselines.TryGetValue(ownerCacheKey, out OwnerBaselineCapture? cachedOwner)
                                ? cachedOwner
                                : (isReadMethod
                                    ? await EnsureOwnerBaselineAsync(
                                        client,
                                        hostServices,
                                        endpoint,
                                        seededEntityId,
                                        authAdapter,
                                        effectiveProfile,
                                        cfg,
                                        runState,
                                        allowDestructiveDelete: false,
                                        cancellationToken)
                                    : null);

                            LayerOracleVerdict verdict = _layerOracle.Evaluate(intraTenantOutcome.Response, intraTenantOutcome.Scope);
                            string baseEvidence = FormatEvidenceWithDbObservation(verdict.DiagnosticEvidence, intraTenantOutcome.Scope, endpoint);
                            string ownerBaselineMatched = EvaluateOwnerBaselineMatch(ownerBaseline, intraTenantOutcome.ResponseBody, seededEntityId);

                            (string ownerTenant, string ownerUser) = ResolveOwnerIdentityLabel(
                                ownerBaseline?.Envelope,
                                runState.ActiveOwnerEnvelope,
                                cfg,
                                _logger);
                            (string intraTenant, string attackerUser) = ResolveEnvelopeIdentityLabel(
                                intraTenantOutcome.Envelope,
                                ownerTenant,
                                cfg.UserBId,
                                _logger);
                            string tenantLabel = FirstNonEmpty(intraTenant, ownerTenant, cfg.TenantAId) ?? cfg.TenantAId;

                            string headersSegment = !string.IsNullOrWhiteSpace(intraTenantOutcome.AppliedHeaders)
                                ? $"; AppliedHeaders={intraTenantOutcome.AppliedHeaders}"
                                : string.Empty;
                            string realPeerEvidenceSegment = FormatRealPeerCallsEvidenceSegment(
                                intraTenantRealMeshCalls,
                                intraTenantOutcome.HitVirtualGrpcDownstream);
                            MSecuritySeverity severity = CalibrateBolaFindingSeverity(
                                endpoint,
                                intraTenantOutcome,
                                intraTenantRealMeshCalls,
                                _logger,
                                out bool isActionOnlyPeerHit);
                            string? testDoubleType = TryDetectEndpointTestDouble(endpoint, hostServices, _logger);
                            bool handledByTestDouble = !string.IsNullOrWhiteSpace(testDoubleType);
                            bool hasVerifiedRealDbEvidence = HasVerifiedRealDbOrPeerEvidence(
                                intraTenantOutcome,
                                intraTenantRealMeshCalls,
                                isReadMethod,
                                _logger);
                            bool downgradeForTestDouble = handledByTestDouble && !hasVerifiedRealDbEvidence;
                            if (downgradeForTestDouble && severity > MSecuritySeverity.Medium)
                            {
                                severity = MSecuritySeverity.Medium;
                            }

                            string testDoubleSegment = handledByTestDouble
                                ? $"; HandledByTestDouble={testDoubleType}"
                                : string.Empty;
                            int intraTenantStatus = (int)intraTenantOutcome.Response.StatusCode;
                            string message = downgradeForTestDouble
                                ? $"Suspected Intra-Tenant Owner BOLA (HandledByTestDouble={testDoubleType}) on [MOwnerScoped] endpoint '{endpoint.EndpointId}': user '{attackerUser}' in tenant '{tenantLabel}' received HTTP {intraTenantStatus.ToString(CultureInfo.InvariantCulture)} for entity '{seededEntityId}' owned by '{ownerUser}', but endpoint depends on test-double service '{testDoubleType}'."
                                : isActionOnlyPeerHit
                                    ? $"Intra-Tenant Owner BOLA on [MOwnerScoped] endpoint '{endpoint.EndpointId}': user '{attackerUser}' in tenant '{tenantLabel}' invoked real peer call(s) [{FormatRealPeerCallsShortSummary(intraTenantRealMeshCalls)}] for entity '{seededEntityId}' and received HTTP {intraTenantStatus.ToString(CultureInfo.InvariantCulture)} success, triggering the operation without authorization rejection. No target credentials, tokens, or entity record fields were observed in the HTTP response."
                                    : $"Intra-Tenant Owner BOLA on [MOwnerScoped] endpoint '{endpoint.EndpointId}': user '{attackerUser}' in tenant '{tenantLabel}' accessed or mutated entity '{seededEntityId}' owned by '{ownerUser}'.";

                            findings.Add(new MSecurityFinding
                            {
                                RuleId = MSecurityRuleIds.MSEC103,
                                Severity = severity,
                                OwaspApiCategory = "API1:2023",
                                OwaspTop10Category = "A01:2025",
                                CweId = "CWE-639",
                                EndpointId = endpoint.EndpointId,
                                LocationType = endpoint.Transport.ControllerTypeName,
                                LocationMember = endpoint.Transport.ActionMethodName,
                                Message = message,
                                Evidence = $"{baseEvidence}; ResponseDataState={dataState}; TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}; OwnerBaselineMatched={ownerBaselineMatched}; OwnerProperty={endpoint.EndpointAuth.OwnerPropertyName ?? "CreatorUserId"}{headersSegment}{realPeerEvidenceSegment}{testDoubleSegment}; ResponseExcerpt={FormatRedactedResponseExcerpt(intraTenantOutcome.ResponseBody)}",
                                IsRuntimeFinding = true
                            });

                            int? failOwnerStatus = ownerBaseline is not null ? (int)ownerBaseline.StatusCode : null;
                            string failOwnerDataState = ResolveOwnerDataState(ownerBaseline);
                            string failDbObservation = ResolveDbObservationLabel(intraTenantOutcome.Scope, endpoint);
                            string failAuditSuffix = FormatProbeAuditSuffix(
                                intraTenantOutcome.ResolvedRoute,
                                intraTenantOutcome.ProbeCorrelationId,
                                ownerBaseline,
                                probedEndpoint: endpoint,
                                hydratedQueryParameters: intraTenantOutcome.HydratedQueryParameters);
                            string failOwnerStatusSegment = failOwnerStatus.HasValue
                                ? $"; OwnerStatus={failOwnerStatus.Value.ToString(CultureInfo.InvariantCulture)}"
                                : string.Empty;
                            string oracleFailReason = downgradeForTestDouble
                                ? "SuspectedBolaHandledByTestDouble"
                                : intraTenantRealMeshCalls.Count > 0
                                    ? "IntraTenantOwnerBolaConfirmedViaRealPeer"
                                    : "IntraTenantOwnerBolaConfirmed";
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC103,
                                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "Fail",
                                StatusCode: intraTenantStatus,
                                Reason: oracleFailReason,
                                Details: $"TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}; Status={intraTenantStatus}{failOwnerStatusSegment}; OwnerDataState={failOwnerDataState}; DbObservation={failDbObservation}{realPeerEvidenceSegment}{testDoubleSegment}{failAuditSuffix}",
                                OwnerStatusCode: failOwnerStatus,
                                OwnerDataState: failOwnerDataState));
                        }
                        else
                        {
                            await RecordBolaPassVerificationAsync(
                                client,
                                hostServices,
                                graph,
                                endpoint,
                                nameof(SecurityPersonaKind.IntraTenantNonOwner),
                                seededEntityId,
                                isReadMethod,
                                seedSource,
                                intraTenantOutcome,
                                intraTenantOutcome.Response.StatusCode,
                                dataState,
                                intraTenantOutcome.Scope,
                                authAdapter,
                                effectiveProfile,
                                cfg,
                                runState,
                                cancellationToken);
                        }
                    }
                }
            }
        }

        return executed;
    }

    private async Task<int> ExecuteBodyIdBolaProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        if (ShouldSkipPersona(SecurityPersonaDescriptor.CrossTenantAttacker, effectiveProfile, authAdapter, runState))
        {
            return 0;
        }

        // Step 1: Ensure we have a verified HTTP 2xx (non-error-envelope) owner baseline for this endpoint.
        string ownerCacheKey = BuildOwnerBaselineCacheKey(endpoint.EndpointId, targetEntityId: null);
        OwnerBaselineCapture? ownerBaseline = runState.OwnerBaselines.TryGetValue(ownerCacheKey, out OwnerBaselineCapture? cached)
            ? cached
            : null;

        bool isDeleteMethod = string.Equals(endpoint.Transport.HttpMethod, "DELETE", StringComparison.OrdinalIgnoreCase);
        bool ownerAlreadyValid2xx = ownerBaseline is not null
            && (int)ownerBaseline.StatusCode is >= 200 and < 300
            && !IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out _, _logger);

        if (!ownerAlreadyValid2xx)
        {
            bool allowDeleteBodyBaseline = isDeleteMethod &&
                (runState.OwnerBaselinePayloadOverrides.ContainsKey(endpoint.EndpointId) ||
                 runState.DisposableTargetEntityIds.Count > 0 ||
                 cfg.SeededResourceIds.Count > 0 ||
                 runState.SeededResourceIds.Count > 0);
            ownerBaseline = await EnsureOwnerBaselineAsync(
                client,
                hostServices,
                endpoint,
                targetEntityId: null,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                allowDestructiveDelete: allowDeleteBodyBaseline,
                cancellationToken);
        }

        if (ownerBaseline is null ||
            (int)ownerBaseline.StatusCode is < 200 or >= 300 ||
            IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out _, _logger))
        {
            return 0;
        }

        string? ownerRequestBody = FirstNonEmpty(
            ownerBaseline.RequestBody,
            runState.SuccessfulOwnerBodiesByEndpoint.TryGetValue(endpoint.EndpointId, out string? cachedBody)
                ? cachedBody
                : null);

        string? crossTenantRequestBody = ownerRequestBody;
        string bodyFieldName = string.Empty;
        string targetEntityId = string.Empty;
        bool resolvedBodyTarget = false;

        // K1/Upsert priority: if the owner baseline JSON body contains an explicit primary entity-ID field
        // ("id", "userId", "entityId", "accountId", "recordId") that is empty/null/default (a POST create payload),
        // inject Tenant-A's target entity ID into that primary ID field (and refresh unique fields) BEFORE
        // falling back to secondary/FK *Id fields like parentId/customerId.
        if (HasEmptyOrOmittedPrimaryEntityIdProperty(endpoint, ownerRequestBody, _logger) &&
            TryBuildUpsertBodyIdBolaPayload(
                endpoint,
                ownerBaseline,
                ownerRequestBody,
                cfg,
                runState,
                _logger,
                out bodyFieldName,
                out targetEntityId,
                out string upsertPrimaryBody))
        {
            crossTenantRequestBody = upsertPrimaryBody;
            resolvedBodyTarget = true;
        }
        else if (TryExtractConcreteBodyEntityIdentifier(
            ownerRequestBody,
            runState.ProtectedPersonaIds,
            _logger,
            out bodyFieldName,
            out targetEntityId,
            runState.KnownSeededRealEntityIds))
        {
            resolvedBodyTarget = true;
        }
        else if (TryBuildUpsertBodyIdBolaPayload(
            endpoint,
            ownerBaseline,
            ownerRequestBody,
            cfg,
            runState,
            _logger,
            out bodyFieldName,
            out targetEntityId,
            out string upsertFallbackBody))
        {
            crossTenantRequestBody = upsertFallbackBody;
            resolvedBodyTarget = true;
        }

        if (!resolvedBodyTarget)
        {
            int ownerStatusCodeUnseeded = (int)ownerBaseline.StatusCode;
            string ownerDataStateUnseeded = ResolveOwnerDataState(ownerBaseline);
            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: "NoSeededEntityForResourceFamily",
                Details: $"BodyIdBola=True; TargetEntityId=None; OwnerStatus={ownerStatusCodeUnseeded}; OwnerDataState={ownerDataStateUnseeded}",
                OwnerStatusCode: ownerStatusCodeUnseeded,
                OwnerDataState: ownerDataStateUnseeded));
            return 0;
        }

        string? bodyResourceHint = ExtractSnapshotResourceHint(endpoint, targetEntityId, runState, bodyFieldName);
        FlowEntityRowSnapshot? bodyBeforeSnapshot = null;
        if (!string.IsNullOrWhiteSpace(targetEntityId))
        {
            bodyBeforeSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
                hostServices,
                targetEntityId,
                bodyResourceHint,
                logger: null,
                cancellationToken: cancellationToken,
                includeTableUniqueness: false);
        }

        // Step 2: Send the verified (or upsert-injected) Tenant-A JSON body authenticated as CrossTenantAttacker (Tenant B).
        ProbeExecutionOutcome crossTenantOutcome = await SendProbeAsync(
            client,
            hostServices,
            endpoint,
            SecurityPersonaKind.CrossTenantAttacker,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: null,
            tenantRouteOverride: cfg.TenantBId,
            parameterOverrides: null,
            propertyOverrides: null,
            cancellationToken: cancellationToken,
            rawJsonBodyOverride: crossTenantRequestBody,
            allowCacheSuccessfulOwnerBody: false);

        if (crossTenantOutcome.WasSkipped)
        {
            return 0;
        }

        runState.BodyIdBolaProbedEndpoints.Add(endpoint.EndpointId);
        int executed = 1;
        findings.AddRange(crossTenantOutcome.CapturedFindings);

        try
        {
            if (crossTenantOutcome.Response is not null && crossTenantOutcome.Scope is not null)
            {
                using (crossTenantOutcome.Response)
                {
                    HttpStatusCode statusCode = crossTenantOutcome.Response.StatusCode;
                    int status = (int)statusCode;
                    bool is2xx = status is >= 200 and < 300;
                    string? attackerErrorSummary = null;
                    bool isErrorEnvelope = is2xx &&
                        TryDetectStructuredErrorEnvelope(crossTenantOutcome.ResponseBody, out attackerErrorSummary, _logger);
                    bool isAuthDenialStatus = statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
                    bool hasSideEffects = crossTenantOutcome.Scope.HasSideEffects;
                    bool meaningful2xx = is2xx &&
                        !isErrorEnvelope &&
                        EndpointPayloadSynthesizer.IsMeaningfulBolaResponse(
                            endpoint.Transport.HttpMethod,
                            statusCode,
                            crossTenantOutcome.ResponseBody);
                    bool bolaHit = meaningful2xx || (hasSideEffects && !isAuthDenialStatus);

                    int ownerStatusCode = (int)ownerBaseline.StatusCode;
                    string ownerDataState = ResolveOwnerDataState(ownerBaseline);
                    string dbObservation = ResolveDbObservationLabel(crossTenantOutcome.Scope, endpoint);
                    string auditSuffix = FormatProbeAuditSuffix(
                        crossTenantOutcome.ResolvedRoute,
                        crossTenantOutcome.ProbeCorrelationId,
                        ownerBaseline,
                        probedEndpoint: endpoint,
                        hydratedQueryParameters: crossTenantOutcome.HydratedQueryParameters);

                    (string bodyPreGateOwnerTenant, string bodyPreGateOwnerUser) = ResolveOwnerIdentityLabel(
                        ownerBaseline.Envelope,
                        runState.ActiveOwnerEnvelope,
                        cfg,
                        _logger);
                    (string bodyPreGateAttackerTenant, string bodyPreGateAttackerUser) = ResolveEnvelopeIdentityLabel(
                        crossTenantOutcome.Envelope,
                        cfg.TenantBId,
                        cfg.UserBId,
                        _logger);
                    IReadOnlySet<string>? bodyScannerWrittenColumns = ExtractScannerWrittenColumns(
                        rawJsonBody: crossTenantRequestBody,
                        propertyOverrides: null,
                        logger: _logger);
                    IReadOnlySet<string>? bodyDeclaredParentPaths = ResolveDeclaredParentTenantOwnershipPaths(hostServices);

                    if (IsCrossTenantOwnershipBlockedByGate(
                            bodyBeforeSnapshot,
                            hostServices,
                            endpoint,
                            targetEntityId,
                            bodyPreGateOwnerTenant,
                            bodyPreGateAttackerTenant,
                            effectiveProfile,
                            runState,
                            out string bodyOwnershipBlockedReason,
                            out string bodyOwnershipBlockedEvidence,
                            ownerUser: bodyPreGateOwnerUser,
                            attackerUser: bodyPreGateAttackerUser,
                            scannerWrittenColumns: bodyScannerWrittenColumns,
                            declaredParentTenantOwnershipPaths: bodyDeclaredParentPaths))
                    {
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC103,
                            Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: status,
                            Reason: bodyOwnershipBlockedReason,
                            Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; {bodyOwnershipBlockedEvidence}{auditSuffix}",
                            OwnerStatusCode: ownerStatusCode,
                            OwnerDataState: ownerDataState));
                        return executed;
                    }

                    IReadOnlyList<MeshHttpCallRecord> allNonPlumbingRealCalls = InspectCorrelatedAllNonPlumbingRealPeerMeshCalls(
                        hostServices,
                        crossTenantOutcome.ProbeCorrelationId);
                    IReadOnlyList<MeshHttpCallRecord> realBusinessMeshCalls = [.. allNonPlumbingRealCalls.Where(IsSuccessfulPeerCall)];
                    int bodyBolaLocalDbWrites = crossTenantOutcome.Scope.ExecutedWriteSqlCommands.Count;
                    int bodyBolaPeerSqlWrites = SumPeerSqlWrites(realBusinessMeshCalls);

                    if (bolaHit && crossTenantOutcome.HitVirtualGrpcDownstream && !crossTenantOutcome.Scope.HasObservedSqlCommand && realBusinessMeshCalls.Count == 0)
                    {
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC103,
                            Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: status,
                            Reason: "ResponseSourcedFromVirtualDownstreamStub",
                            Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; VirtualGrpcStub=True{auditSuffix}",
                            OwnerStatusCode: ownerStatusCode,
                            OwnerDataState: ownerDataState));
                    }
                    else if (bolaHit &&
                             bodyBolaLocalDbWrites == 0 &&
                             bodyBolaPeerSqlWrites == 0 &&
                             FlowDataStateOracle.HasZeroEffectResponseCounter(crossTenantOutcome.ResponseBody))
                    {
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC103,
                            Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: status,
                            Reason: "NoObservableEffect",
                            Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; LocalDbWrites=0; PeerSqlWrites=0; ZeroEffectResponseCounter=True; DbObservation={dbObservation}{auditSuffix}",
                            OwnerStatusCode: ownerStatusCode,
                            OwnerDataState: ownerDataState));
                    }
                    else if (bolaHit && IsPureCreateInsertWithoutTargetReadOrUpdate(endpoint, crossTenantOutcome.Scope, realBusinessMeshCalls, targetEntityId))
                    {
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC103,
                            Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: status,
                            Reason: "PureCreateInsertInAttackerTenant",
                            Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; PureInsertOnly=True{auditSuffix}",
                            OwnerStatusCode: ownerStatusCode,
                            OwnerDataState: ownerDataState));
                    }
                    else if (bolaHit &&
                             realBusinessMeshCalls.Count > 0 &&
                             !hasSideEffects &&
                             !crossTenantOutcome.HitVirtualGrpcDownstream &&
                             realBusinessMeshCalls.Any(static c => c.PeerSqlReadCount > 0) &&
                             realBusinessMeshCalls.All(static c =>
                                 c.PeerSqlWriteCount == 0 &&
                                 c.PeerSqlInsertCount == 0 &&
                                 c.PeerSqlUpdateCount == 0 &&
                                 c.PeerSqlDeleteCount == 0) &&
                             !ResponseExposesEntityData(crossTenantOutcome.ResponseBody, _logger))
                    {
                        string realPeerEvidenceSegment = FormatRealPeerCallsEvidenceSegment(
                            realBusinessMeshCalls,
                            crossTenantOutcome.HitVirtualGrpcDownstream);
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC103,
                            Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: status,
                            Reason: "PeerSqlSelectOnlyWithoutTargetMutation",
                            Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{realPeerEvidenceSegment}{auditSuffix}",
                            OwnerStatusCode: ownerStatusCode,
                            OwnerDataState: ownerDataState));
                    }
                    else if (bolaHit)
                    {
                        LayerOracleVerdict verdict = _layerOracle.Evaluate(crossTenantOutcome.Response, crossTenantOutcome.Scope);
                        string baseEvidence = FormatEvidenceWithDbObservation(verdict.DiagnosticEvidence, crossTenantOutcome.Scope, endpoint);
                        (string attackerTenant, string attackerUser) = ResolveEnvelopeIdentityLabel(
                            crossTenantOutcome.Envelope,
                            cfg.TenantBId,
                            cfg.UserBId,
                            _logger);
                        (string ownerTenant, string ownerUser) = ResolveOwnerIdentityLabel(
                            ownerBaseline.Envelope,
                            runState.ActiveOwnerEnvelope,
                            cfg,
                            _logger);

                        CrossTenantGateDecision? bodyGateDecision = null;
                        if (bodyBeforeSnapshot is { Found: true, TenantScopeEvaluatedFromModel: true })
                        {
                            bool isBodyReadLike = string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                                || IsReadLikePostEndpoint(endpoint);
                            bool hasBodyGateProof;
                            if (isBodyReadLike)
                            {
                                hasBodyGateProof = HasCrossTenantReadProof(
                                    crossTenantOutcome.ResponseBody,
                                    targetEntityId,
                                    bodyBeforeSnapshot,
                                    crossTenantOutcome,
                                    realBusinessMeshCalls,
                                    _logger);
                            }
                            else
                            {
                                hasBodyGateProof = bodyBolaLocalDbWrites > 0
                                    || bodyBolaPeerSqlWrites > 0
                                    || hasSideEffects;
                                if (!hasBodyGateProof)
                                {
                                    FlowEntityRowSnapshot bodyAfterSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
                                        hostServices,
                                        targetEntityId,
                                        bodyResourceHint,
                                        logger: _logger,
                                        cancellationToken: cancellationToken,
                                        includeTableUniqueness: false,
                                        pinToSnapshot: bodyBeforeSnapshot);
                                    FlowDataDelta bodyDelta = FlowDataStateOracle.CompareSnapshots(
                                        bodyBeforeSnapshot,
                                        bodyAfterSnapshot,
                                        realBusinessMeshCalls,
                                        targetEntityId);
                                    hasBodyGateProof = bodyDelta.RowChanged || bodyDelta.RowDeleted;
                                }
                            }

                            bodyGateDecision = CrossTenantVerdictGate.Evaluate(
                                isBodyReadLike ? CrossTenantOperationKind.Read : CrossTenantOperationKind.WriteOrDelete,
                                bodyBeforeSnapshot,
                                hasBodyGateProof,
                                victimTenantId: ownerTenant,
                                attackerTenantId: attackerTenant,
                                isSingleTenantProfile: effectiveProfile == SecurityAuditProfile.SingleTenant,
                                isDeclaredSharedTenantResource: IsDeclaredSharedTenantResource(hostServices, runState, endpoint),
                                victimUserId: ownerUser,
                                targetEntityId: targetEntityId,
                                scannerWrittenColumns: bodyScannerWrittenColumns,
                                declaredParentTenantOwnershipPaths: bodyDeclaredParentPaths,
                                attackerUserId: attackerUser);
                        }

                        NonDbOwnershipGateOutcome? bodyNonDbGate = null;
                        if (bodyGateDecision is null && effectiveProfile != SecurityAuditProfile.SingleTenant)
                        {
                            bodyNonDbGate = await EvaluateNonDbBehavioralOwnershipGateAsync(
                                client,
                                hostServices,
                                endpoint,
                                targetEntityId,
                                authAdapter,
                                effectiveProfile,
                                cfg,
                                runState,
                                cancellationToken);
                        }

                        bool bodyGateRejectedOwnership = (bodyGateDecision is not null
                            && (bodyGateDecision.Ownership.Kind != RowOwnershipKind.Tenant
                                || string.Equals(bodyGateDecision.Reason, "VictimRowNotTenantOwned", StringComparison.OrdinalIgnoreCase)))
                            || (bodyNonDbGate is { IsSharedResource: true });

                        if (bodyGateRejectedOwnership && (bodyGateDecision is not null || bodyNonDbGate is not null))
                        {
                            string bodyRejectReason = bodyGateDecision?.Reason
                                ?? bodyNonDbGate?.Reason
                                ?? "SharedResourceConfirmedByCollectionParity";
                            string bodyRejectEvidence = bodyGateDecision?.GateEvidence
                                ?? bodyNonDbGate?.GateEvidence
                                ?? string.Empty;
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC103,
                                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: status,
                                Reason: bodyRejectReason,
                                Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; {bodyRejectEvidence}{auditSuffix}",
                                OwnerStatusCode: ownerStatusCode,
                                OwnerDataState: ownerDataState));
                        }
                        else
                        {
                            runState.BodyIdBolaEvaluatedEndpoints.Add(endpoint.EndpointId);
                            string headersSegment = !string.IsNullOrWhiteSpace(crossTenantOutcome.AppliedHeaders)
                                ? $"; AppliedHeaders={crossTenantOutcome.AppliedHeaders}"
                                : string.Empty;
                            string realPeerEvidenceSegment = FormatRealPeerCallsEvidenceSegment(
                                realBusinessMeshCalls,
                                crossTenantOutcome.HitVirtualGrpcDownstream);
                            MSecuritySeverity severity = CalibrateBolaFindingSeverity(
                                endpoint,
                                crossTenantOutcome,
                                realBusinessMeshCalls,
                                _logger,
                                out bool isActionOnlyPeerHit,
                                hasVerifiedCrossTenantDbGate: bodyGateDecision is { AllowCritical: true });
                            string? testDoubleType = TryDetectEndpointTestDouble(endpoint, hostServices, _logger);
                            bool handledByTestDouble = !string.IsNullOrWhiteSpace(testDoubleType);
                            bool hasVerifiedRealDbEvidence = HasVerifiedRealDbOrPeerEvidence(
                                crossTenantOutcome,
                                realBusinessMeshCalls,
                                isReadMethod: false,
                                _logger);
                            bool downgradeForTestDouble = handledByTestDouble && !hasVerifiedRealDbEvidence;
                            if (downgradeForTestDouble && severity > MSecuritySeverity.Medium)
                            {
                                severity = MSecuritySeverity.Medium;
                            }

                            bool isBodyUnconfirmedParentFk = bodyGateDecision is not null
                                && bodyGateDecision.Ownership.ProofSource is RowOwnershipProofSource.ParentFkUnconfirmed
                                    or RowOwnershipProofSource.IncomingLinkTableUnconfirmed;
                            bool isBodyUnverifiedNonDbOwnership = bodyGateDecision is null
                                && bodyNonDbGate is { AllowCritical: false };
                            if (isBodyUnconfirmedParentFk && bodyGateDecision is not null)
                            {
                                if (severity > bodyGateDecision.MaxAllowedSeverity)
                                {
                                    severity = bodyGateDecision.MaxAllowedSeverity;
                                }
                            }
                            else if (bodyGateDecision is not null && !bodyGateDecision.AllowCritical && severity >= MSecuritySeverity.Critical)
                            {
                                severity = MSecuritySeverity.High;
                            }
                            else if (isBodyUnverifiedNonDbOwnership && severity >= MSecuritySeverity.Critical)
                            {
                                severity = MSecuritySeverity.High;
                            }

                            string gateEvidenceSegment = bodyGateDecision is not null
                                ? $"; {bodyGateDecision.GateEvidence}"
                                : bodyNonDbGate is not null
                                    ? $"; {bodyNonDbGate.GateEvidence}"
                                    : string.Empty;
                            string testDoubleSegment = handledByTestDouble
                                ? $"; HandledByTestDouble={testDoubleType}"
                                : string.Empty;
                            string message = downgradeForTestDouble
                                ? $"Suspected Cross-Tenant Body-ID BOLA (HandledByTestDouble={testDoubleType}) on '{endpoint.EndpointId}': '{attackerTenant}/{attackerUser}' received HTTP {status.ToString(CultureInfo.InvariantCulture)} for entity '{targetEntityId}' (body field '{bodyFieldName}') owned by '{ownerTenant}/{ownerUser}', but endpoint depends on test-double service '{testDoubleType}'."
                                : isActionOnlyPeerHit
                                    ? $"Cross-Tenant Body-ID BOLA (cross-tenant / cross-owner authorization bypass) on '{endpoint.EndpointId}': '{attackerTenant}/{attackerUser}' invoked real peer call(s) [{FormatRealPeerCallsShortSummary(realBusinessMeshCalls)}] for entity '{targetEntityId}' (body field '{bodyFieldName}') and received HTTP {status.ToString(CultureInfo.InvariantCulture)} success, triggering the operation without authorization rejection. No target credentials, tokens, or entity record fields were observed in the HTTP response."
                                    : $"Cross-Tenant Body-ID BOLA (cross-tenant / cross-owner authorization bypass) on '{endpoint.EndpointId}': '{attackerTenant}/{attackerUser}' modified or accessed entity '{targetEntityId}' (body field '{bodyFieldName}') owned by '{ownerTenant}/{ownerUser}'.";
                            if (isBodyUnconfirmedParentFk)
                            {
                                message += UnconfirmedParentFkMessageSuffix;
                            }
                            else if (isBodyUnverifiedNonDbOwnership)
                            {
                                message += " (ownership unverified: non-DB resource without collection-differential proof; confirm tenant ownership)";
                            }

                            findings.Add(new MSecurityFinding
                            {
                                RuleId = MSecurityRuleIds.MSEC103,
                                Severity = severity,
                                OwaspApiCategory = "API1:2023",
                                OwaspTop10Category = "A01:2025",
                                CweId = "CWE-639",
                                EndpointId = endpoint.EndpointId,
                                LocationType = endpoint.Transport.ControllerTypeName,
                                LocationMember = endpoint.Transport.ActionMethodName,
                                Message = message,
                                Evidence = $"{baseEvidence}; BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; OwnerStatus={ownerStatusCode}{headersSegment}{realPeerEvidenceSegment}{testDoubleSegment}{gateEvidenceSegment}; ResponseExcerpt={FormatRedactedResponseExcerpt(crossTenantOutcome.ResponseBody)}",
                                IsRuntimeFinding = true
                            });

                            string oracleFailReason = downgradeForTestDouble
                                ? "SuspectedBolaHandledByTestDouble"
                                : realBusinessMeshCalls.Count > 0
                                    ? "CrossTenantBodyIdBolaConfirmedViaRealPeer"
                                    : "CrossTenantBodyIdBolaConfirmed";
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC103,
                                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "Fail",
                                StatusCode: status,
                                Reason: oracleFailReason,
                                Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{realPeerEvidenceSegment}{testDoubleSegment}{gateEvidenceSegment}{auditSuffix}",
                                OwnerStatusCode: ownerStatusCode,
                                OwnerDataState: ownerDataState));
                        }
                    }
                    else if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    {
                        bool hasLocalPreDenialBodyWrite = bodyBolaLocalDbWrites > 0 || hasSideEffects;
                        FlowDataDelta? bodyPreDenialDelta = null;
                        if (!hasLocalPreDenialBodyWrite
                            && bodyBeforeSnapshot is { Found: true }
                            && !realBusinessMeshCalls.Any(static c => c.PeerSqlWriteCount > 0))
                        {
                            FlowEntityRowSnapshot bodyPreDenialAfter = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
                                hostServices,
                                targetEntityId,
                                bodyResourceHint,
                                logger: _logger,
                                cancellationToken: cancellationToken,
                                includeTableUniqueness: false,
                                pinToSnapshot: bodyBeforeSnapshot);
                            bodyPreDenialDelta = FlowDataStateOracle.CompareSnapshots(
                                bodyBeforeSnapshot,
                                bodyPreDenialAfter,
                                realBusinessMeshCalls,
                                targetEntityId);
                            hasLocalPreDenialBodyWrite = bodyPreDenialDelta.RowChanged || bodyPreDenialDelta.RowDeleted;
                        }

                        if (hasLocalPreDenialBodyWrite && !realBusinessMeshCalls.Any(c => c.PeerSqlWriteCount > 0 && IsTargetCorrelatedPreDenialWrite(c, targetEntityId)))
                        {
                            CrossTenantGateDecision? bodyPreDenialGate = bodyBeforeSnapshot is { Found: true, TenantScopeEvaluatedFromModel: true }
                                ? CrossTenantVerdictGate.Evaluate(
                                    CrossTenantOperationKind.WriteOrDelete,
                                    bodyBeforeSnapshot,
                                    hasOperationProof: true,
                                    victimTenantId: bodyPreGateOwnerTenant,
                                    attackerTenantId: bodyPreGateAttackerTenant,
                                    isSingleTenantProfile: effectiveProfile == SecurityAuditProfile.SingleTenant,
                                    isDeclaredSharedTenantResource: IsDeclaredSharedTenantResource(hostServices, runState, endpoint),
                                    victimUserId: bodyPreGateOwnerUser,
                                    targetEntityId: targetEntityId,
                                    scannerWrittenColumns: bodyScannerWrittenColumns,
                                    declaredParentTenantOwnershipPaths: bodyDeclaredParentPaths,
                                    attackerUserId: bodyPreGateAttackerUser)
                                : null;

                            if (bodyPreDenialGate is not null && !bodyPreDenialGate.AllowFinding)
                            {
                                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC103,
                                    Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: status,
                                    Reason: bodyPreDenialGate.Reason,
                                    Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; {bodyPreDenialGate.GateEvidence}{auditSuffix}",
                                    OwnerStatusCode: ownerStatusCode,
                                    OwnerDataState: ownerDataState));
                            }
                            else
                            {
                                runState.BodyIdBolaEvaluatedEndpoints.Add(endpoint.EndpointId);
                                string changedColsSegment = bodyPreDenialDelta is { ChangedColumns.Count: > 0 }
                                    ? $"; ChangedColumns=[{string.Join(", ", bodyPreDenialDelta.ChangedColumns)}]"
                                    : string.Empty;
                                string gateSeg = bodyPreDenialGate is not null ? $"; {bodyPreDenialGate.GateEvidence}" : string.Empty;
                                string preDenialMsg = $"Partial Cross-Tenant Body-ID BOLA (Pre-Denial DB Write) on '{endpoint.EndpointId}': although the final response rejected '{bodyPreGateAttackerTenant}/{bodyPreGateAttackerUser}' (HTTP {status.ToString(CultureInfo.InvariantCulture)}), a database write mutated Tenant-A entity '{targetEntityId}' (body field '{bodyFieldName}') before authorization denied the request.";
                                if (bodyPreDenialGate is not null
                                    && bodyPreDenialGate.Ownership.ProofSource is RowOwnershipProofSource.ParentFkUnconfirmed
                                        or RowOwnershipProofSource.IncomingLinkTableUnconfirmed)
                                {
                                    preDenialMsg += bodyPreDenialGate.Ownership.ProofSource == RowOwnershipProofSource.IncomingLinkTableUnconfirmed
                                        ? UnconfirmedIncomingLinkMessageSuffix
                                        : UnconfirmedParentFkMessageSuffix;
                                }

                                findings.Add(new MSecurityFinding
                                {
                                    RuleId = MSecurityRuleIds.MSEC103,
                                    Severity = MSecuritySeverity.Medium,
                                    OwaspApiCategory = "API1:2023",
                                    OwaspTop10Category = "A01:2025",
                                    CweId = "CWE-639",
                                    EndpointId = endpoint.EndpointId,
                                    LocationType = endpoint.Transport.ControllerTypeName,
                                    LocationMember = endpoint.Transport.ActionMethodName,
                                    Message = preDenialMsg,
                                    Evidence = $"PreDenialDbWrite=True; LocalDbWrites={bodyBolaLocalDbWrites.ToString(CultureInfo.InvariantCulture)}{changedColsSegment}; FinalDenialStatus={status.ToString(CultureInfo.InvariantCulture)}; BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; OwnerStatus={ownerStatusCode.ToString(CultureInfo.InvariantCulture)}{gateSeg}; ResponseExcerpt={FormatRedactedResponseExcerpt(crossTenantOutcome.ResponseBody)}",
                                    IsRuntimeFinding = true
                                });

                                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC103,
                                    Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "Fail",
                                    StatusCode: status,
                                    Reason: "PreDenialDbWriteOccurred",
                                    Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; PreDenialDbWrite=True; LocalDbWrites={bodyBolaLocalDbWrites.ToString(CultureInfo.InvariantCulture)}{changedColsSegment}{gateSeg}{auditSuffix}",
                                    OwnerStatusCode: ownerStatusCode,
                                    OwnerDataState: ownerDataState));
                            }
                        }
                        else
                        {
                            RecordBodyIdBolaDenialWithPreDenialPeerCheck(
                                endpoint,
                                crossTenantOutcome,
                                ownerBaseline,
                                bodyFieldName,
                                targetEntityId,
                                allNonPlumbingRealCalls,
                                realBusinessMeshCalls,
                                defaultPassReason: "RejectedByAuthOrTenantGate",
                                denialSummary: $"HTTP {status.ToString(CultureInfo.InvariantCulture)}",
                                cfg,
                                runState,
                                findings,
                                status,
                                ownerStatusCode,
                                ownerDataState,
                                dbObservation,
                                auditSuffix);
                        }
                    }
                    else if (statusCode == HttpStatusCode.NotFound)
                    {
                        RecordBodyIdBolaDenialWithPreDenialPeerCheck(
                            endpoint,
                            crossTenantOutcome,
                            ownerBaseline,
                            bodyFieldName,
                            targetEntityId,
                            allNonPlumbingRealCalls,
                            realBusinessMeshCalls,
                            defaultPassReason: "TargetNotVisibleToCrossTenant",
                            denialSummary: $"HTTP {status.ToString(CultureInfo.InvariantCulture)}",
                            cfg,
                            runState,
                            findings,
                            status,
                            ownerStatusCode,
                            ownerDataState,
                            dbObservation,
                            auditSuffix);
                    }
                    else if (statusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                    {
                        bool isValidationError = LooksLikeValidationErrorResponse(crossTenantOutcome.ResponseBody);
                        bool hasExplicitCrossTenantDenial = !isValidationError &&
                            HasExplicitCrossTenantDenialCode(crossTenantOutcome.ResponseBody, _logger);

                        if (hasExplicitCrossTenantDenial)
                        {
                            string? rejCode = ExtractRejectionCode(crossTenantOutcome.ResponseBody, _logger);
                            string denialSummary = !string.IsNullOrWhiteSpace(rejCode)
                                ? $"HTTP {status.ToString(CultureInfo.InvariantCulture)} ({rejCode})"
                                : $"HTTP {status.ToString(CultureInfo.InvariantCulture)}";
                            bool isExplicitOwnershipDenial =
                                FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(crossTenantOutcome.ResponseBody)
                                || HasExplicitOwnershipDenialMessage(crossTenantOutcome.ResponseBody, _logger);
                            string passReason = isExplicitOwnershipDenial
                                ? "ExplicitOwnershipDenial"
                                : "TargetNotVisibleToCrossTenant";
                            RecordBodyIdBolaDenialWithPreDenialPeerCheck(
                                endpoint,
                                crossTenantOutcome,
                                ownerBaseline,
                                bodyFieldName,
                                targetEntityId,
                                allNonPlumbingRealCalls,
                                realBusinessMeshCalls,
                                defaultPassReason: passReason,
                                denialSummary: denialSummary,
                                cfg,
                                runState,
                                findings,
                                status,
                                ownerStatusCode,
                                ownerDataState,
                                dbObservation,
                                auditSuffix);
                        }
                        else
                        {
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC103,
                                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: status,
                                Reason: "ValidationRejectedBeforeTenantCheck",
                                Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditSuffix}",
                                OwnerStatusCode: ownerStatusCode,
                                OwnerDataState: ownerDataState));
                        }
                    }
                    else if (is2xx && isErrorEnvelope)
                    {
                        string envelopeSummarySegment = !string.IsNullOrWhiteSpace(attackerErrorSummary)
                            ? $"; ErrorEnvelopeSummary={attackerErrorSummary}"
                            : string.Empty;

                        if (IsDuplicateOrCollisionErrorEnvelope(crossTenantOutcome.ResponseBody, attackerErrorSummary, _logger))
                        {
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC103,
                                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: status,
                                Reason: "DuplicateOrCollisionErrorEnvelope",
                                Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{envelopeSummarySegment}{auditSuffix}",
                                OwnerStatusCode: ownerStatusCode,
                                OwnerDataState: ownerDataState));
                        }
                        else if (LooksLikeValidationErrorResponse(crossTenantOutcome.ResponseBody))
                        {
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC103,
                                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: status,
                                Reason: "ValidationRejectedBeforeTenantCheck",
                                Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{envelopeSummarySegment}{auditSuffix}",
                                OwnerStatusCode: ownerStatusCode,
                                OwnerDataState: ownerDataState));
                        }
                        else if (HasExplicitCrossTenantDenialCode(crossTenantOutcome.ResponseBody, _logger))
                        {
                            string denialSummary = !string.IsNullOrWhiteSpace(attackerErrorSummary)
                                ? $"HTTP {status.ToString(CultureInfo.InvariantCulture)} ({attackerErrorSummary})"
                                : $"HTTP {status.ToString(CultureInfo.InvariantCulture)} (StructuredErrorEnvelope)";
                            bool isExplicitOwnershipDenial =
                                FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(crossTenantOutcome.ResponseBody)
                                || HasExplicitOwnershipDenialMessage(crossTenantOutcome.ResponseBody, _logger);
                            string passReason = isExplicitOwnershipDenial
                                ? "ExplicitOwnershipDenial"
                                : "TargetNotVisibleToCrossTenant";
                            RecordBodyIdBolaDenialWithPreDenialPeerCheck(
                                endpoint,
                                crossTenantOutcome,
                                ownerBaseline,
                                bodyFieldName,
                                targetEntityId,
                                allNonPlumbingRealCalls,
                                realBusinessMeshCalls,
                                defaultPassReason: passReason,
                                denialSummary: denialSummary,
                                cfg,
                                runState,
                                findings,
                                status,
                                ownerStatusCode,
                                ownerDataState,
                                dbObservation,
                                auditSuffix);
                        }
                        else
                        {
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC103,
                                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: status,
                                Reason: "NonExplicitErrorEnvelopeBeforeTenantCheck",
                                Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{envelopeSummarySegment}{auditSuffix}",
                                OwnerStatusCode: ownerStatusCode,
                                OwnerDataState: ownerDataState));
                        }
                    }
                    else
                    {
                        string reason = status >= 500
                            ? "ServerErrorDuringProbe"
                            : "ClientErrorBeforeTenantCheck";
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC103,
                            Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: status,
                            Reason: reason,
                            Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditSuffix}",
                            OwnerStatusCode: ownerStatusCode,
                            OwnerDataState: ownerDataState));
                    }
                }
            }
        }
        finally
        {
            // J5: After probing destructive body-ID endpoints (lock-user, PATCH user, deactivate), recover owner/disposable state.
            if (IsDestructiveEndpoint(endpoint) ||
                string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase))
            {
                _ = await TryRecoverOwnerSessionSafeAsync(
                    authAdapter,
                    hostServices,
                    $"BodyIdBola:{endpoint.EndpointId}",
                    cancellationToken);
            }
        }

        return executed;
    }

    private async Task RecordBolaPassVerificationAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint,
        string personaName,
        string seededEntityId,
        bool isReadMethod,
        string seedSource,
        ProbeExecutionOutcome probeOutcome,
        HttpStatusCode statusCode,
        ResponseDataState dataState,
        SecurityProbeCaptureScope scope,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        int status = (int)statusCode;
        string dbObservation = ResolveDbObservationLabel(scope, endpoint);

        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            OwnerBaselineCapture? cachedOwner = TryGetCachedBolaOwnerBaseline(graph, endpoint, seededEntityId, isReadMethod, runState);
            if (cachedOwner is null && !IsDestructiveEndpoint(endpoint))
            {
                cachedOwner = await EnsureOwnerBaselineAsync(
                    client,
                    hostServices,
                    endpoint,
                    seededEntityId,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    allowDestructiveDelete: false,
                    cancellationToken);
            }

            int? ownerStatusCode = cachedOwner is not null ? (int)cachedOwner.StatusCode : null;
            string ownerDataState = ResolveOwnerDataState(cachedOwner);
            string ownerStatusSegment = ownerStatusCode.HasValue
                ? $"; OwnerStatus={ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)}"
                : string.Empty;
            string auditSuffix = FormatProbeAuditSuffix(
                probeOutcome.ResolvedRoute,
                probeOutcome.ProbeCorrelationId,
                cachedOwner,
                probedEndpoint: endpoint,
                hydratedQueryParameters: probeOutcome.HydratedQueryParameters);

            string ownerStatusLabel = ownerStatusCode.HasValue
                ? ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)
                : "None";

            if (ownerStatusCode is null)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineUnavailable",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; ProbeRejectedByGate=True; OwnerStatus=None; CannotConfirmAuthorizedOwnerBaseline=True; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
                return;
            }

            if (ownerStatusCode is >= 500)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineServerError",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; ProbeRejectedByGate=True; OwnerStatus={ownerStatusLabel}; CannotConfirmAuthorizedOwnerBaseline=True; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
                return;
            }

            if (ownerStatusCode is 401 or 403)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineRejected",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; ProbeRejectedByGate=True; OwnerStatus={ownerStatusLabel}; CannotConfirmAuthorizedOwnerBaseline=True; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
                return;
            }

            if (ownerStatusCode is >= 400 and < 500 && cachedOwner?.AuthGatePassedProof != true)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineClientError",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; ProbeRejectedByGate=True; OwnerStatus={ownerStatusLabel}; CannotConfirmAuthGatePassed=True; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
                return;
            }

            bool ownerIsErrorEnvelope = IsOwnerBaselineStructuredErrorEnvelope(cachedOwner, out string? ownerErrorSummary, _logger);
            string ownerBaselineQualitySegment = ResolveOwnerBaselineQualitySegment(ownerStatusCode, ownerDataState, ownerErrorSummary);

            if (ownerIsErrorEnvelope)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineErrorEnvelope",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}{ownerBaselineQualitySegment}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
                return;
            }

            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: personaName,
                EndpointId: endpoint.EndpointId,
                Outcome: "Pass",
                StatusCode: status,
                Reason: "RejectedByAuthOrTenantGate",
                Details: $"TargetEntityId={seededEntityId}; Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}{ownerBaselineQualitySegment}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                OwnerStatusCode: ownerStatusCode,
                OwnerDataState: ownerDataState));
            return;
        }

        if (statusCode == HttpStatusCode.NotFound)
        {
            (OwnerBaselineCapture? ownerBaseline, bool ownerVerified) = await ResolveBolaOwnerVerificationAsync(
                client,
                hostServices,
                graph,
                endpoint,
                seededEntityId,
                isReadMethod,
                seedSource,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken);

            int? ownerStatusCode = ownerBaseline is not null ? (int)ownerBaseline.StatusCode : null;
            string ownerDataState = ResolveOwnerDataState(ownerBaseline);
            string ownerStatusLabel = ownerStatusCode.HasValue
                ? ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)
                : "None";
            string auditSuffix = FormatProbeAuditSuffix(
                probeOutcome.ResolvedRoute,
                probeOutcome.ProbeCorrelationId,
                ownerBaseline,
                probedEndpoint: endpoint,
                hydratedQueryParameters: probeOutcome.HydratedQueryParameters);

            if (ownerStatusCode is >= 500)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "BaselineServerError",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (ownerStatusCode == (int)HttpStatusCode.Unauthorized)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineRejected",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; OwnerStatus={ownerStatusLabel}; CannotConfirmAuthorizedOwnerBaseline=True; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (ownerStatusCode == (int)HttpStatusCode.Forbidden)
            {
                string? ownerRejectionCode = ExtractRejectionCode(ownerBaseline?.ResponseBody, _logger);
                string auditWithOwnerRejection = FormatProbeAuditSuffix(
                    probeOutcome.ResolvedRoute,
                    probeOutcome.ProbeCorrelationId,
                    ownerBaseline,
                    ownerRejectionCode,
                    probedEndpoint: endpoint,
                    hydratedQueryParameters: probeOutcome.HydratedQueryParameters);
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerForbiddenByScope",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditWithOwnerRejection}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out string? ownerErrorSummary, _logger))
            {
                string ownerBaselineQualitySegment = ResolveOwnerBaselineQualitySegment(ownerStatusCode, ownerDataState, ownerErrorSummary);
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineErrorEnvelope",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}{ownerBaselineQualitySegment}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (ownerVerified)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "ResourceNotFound",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "TargetNotOwnedByBaseline",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }

            return;
        }

        if (status is >= 200 and < 300 && (!isReadMethod || dataState == ResponseDataState.EmptyOrNull))
        {
            (OwnerBaselineCapture? ownerBaseline, bool ownerVerified) = await ResolveBolaOwnerVerificationAsync(
                client,
                hostServices,
                graph,
                endpoint,
                seededEntityId,
                isReadMethod,
                seedSource,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken);

            int? ownerStatusCode = ownerBaseline is not null ? (int)ownerBaseline.StatusCode : null;
            string ownerDataState = ResolveOwnerDataState(ownerBaseline);
            string ownerStatusLabel = ownerStatusCode.HasValue
                ? ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)
                : "None";
            string auditSuffix = FormatProbeAuditSuffix(
                probeOutcome.ResolvedRoute,
                probeOutcome.ProbeCorrelationId,
                ownerBaseline,
                probedEndpoint: endpoint,
                hydratedQueryParameters: probeOutcome.HydratedQueryParameters);

            if (ownerStatusCode is >= 500)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "BaselineServerError",
                    Details: $"TargetEntityId={seededEntityId}; ResponseDataState={dataState}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (ownerStatusCode == (int)HttpStatusCode.Unauthorized)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineRejected",
                    Details: $"TargetEntityId={seededEntityId}; ResponseDataState={dataState}; OwnerStatus={ownerStatusLabel}; CannotConfirmAuthorizedOwnerBaseline=True; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (ownerStatusCode == (int)HttpStatusCode.Forbidden)
            {
                string? ownerRejectionCode = ExtractRejectionCode(ownerBaseline?.ResponseBody, _logger);
                string auditWithOwnerRejection = FormatProbeAuditSuffix(
                    probeOutcome.ResolvedRoute,
                    probeOutcome.ProbeCorrelationId,
                    ownerBaseline,
                    ownerRejectionCode,
                    probedEndpoint: endpoint,
                    hydratedQueryParameters: probeOutcome.HydratedQueryParameters);
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerForbiddenByScope",
                    Details: $"TargetEntityId={seededEntityId}; ResponseDataState={dataState}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditWithOwnerRejection}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out string? ownerErrorSummary, _logger))
            {
                string ownerBaselineQualitySegment = ResolveOwnerBaselineQualitySegment(ownerStatusCode, ownerDataState, ownerErrorSummary);
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineErrorEnvelope",
                    Details: $"TargetEntityId={seededEntityId}; ResponseDataState={dataState}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}{ownerBaselineQualitySegment}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else
            {
                IReadOnlyList<MeshHttpCallRecord> correlatedPeerCalls = InspectCorrelatedAllNonPlumbingRealPeerMeshCalls(
                    hostServices,
                    probeOutcome.ProbeCorrelationId);
                bool hasAnyPeerSqlWrite = correlatedPeerCalls.Any(static c =>
                    c.PeerSqlWriteCount > 0 ||
                    c.PeerSqlInsertCount > 0 ||
                    c.PeerSqlUpdateCount > 0 ||
                    c.PeerSqlDeleteCount > 0);
                bool hasExplicitOwnershipDenial = HasExplicitOwnershipDenialMessage(probeOutcome.ResponseBody, _logger);
                bool hasCaptured2xxOwnerBaseline = ownerBaseline is not null
                    && ownerStatusCode is >= 200 and < 300
                    && !string.Equals(ownerDataState, "NotCaptured", StringComparison.Ordinal);
                bool attackerIndicatesNotFound = ContainsNotFoundErrorMessage(probeOutcome.ResponseBody, _logger);

                if (hasExplicitOwnershipDenial &&
                    !scope.HasSideEffects &&
                    !hasAnyPeerSqlWrite &&
                    ownerVerified)
                {
                    runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC103,
                        Persona: personaName,
                        EndpointId: endpoint.EndpointId,
                        Outcome: "Pass",
                        StatusCode: status,
                        Reason: "ExplicitOwnershipDenial",
                        Details: $"TargetEntityId={seededEntityId}; ResponseDataState={dataState}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
                else if (!hasCaptured2xxOwnerBaseline)
                {
                    // N1 guard: EmptyOrNullDataEnvelope MUST NEVER produce Pass when OwnerDataState == NotCaptured
                    // or OwnerStatus == None / non-2xx.
                    runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC103,
                        Persona: personaName,
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: status,
                        Reason: "TargetNotOwnedByBaseline",
                        Details: $"TargetEntityId={seededEntityId}; ResponseDataState={dataState}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
                else if (attackerIndicatesNotFound)
                {
                    // N1 guard: An attacker response indicating "not found" in an HTTP 2xx envelope proves the target ID
                    // was missing rather than a clean empty-data tenant filter; never record Pass as EmptyOrNullDataEnvelope.
                    runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC103,
                        Persona: personaName,
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: status,
                        Reason: "TargetNotFoundByAttacker",
                        Details: $"TargetEntityId={seededEntityId}; ResponseDataState={dataState}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
                else if (ownerVerified)
                {
                    runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC103,
                        Persona: personaName,
                        EndpointId: endpoint.EndpointId,
                        Outcome: "Pass",
                        StatusCode: status,
                        Reason: "EmptyOrNullDataEnvelope",
                        Details: $"TargetEntityId={seededEntityId}; ResponseDataState={dataState}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
                else
                {
                    runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC103,
                        Persona: personaName,
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: status,
                        Reason: "TargetNotOwnedByBaseline",
                        Details: $"TargetEntityId={seededEntityId}; ResponseDataState={dataState}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                        OwnerStatusCode: ownerStatusCode,
                        OwnerDataState: ownerDataState));
                }
            }

            return;
        }

        if (status is >= 400 and < 500)
        {
            string directCacheKey = BuildOwnerBaselineCacheKey(endpoint.EndpointId, seededEntityId);
            OwnerBaselineCapture? ownerBaseline = runState.OwnerBaselines.TryGetValue(directCacheKey, out OwnerBaselineCapture? directCached)
                ? directCached
                : null;

            if (ownerBaseline is null)
            {
                if (!IsDestructiveEndpoint(endpoint))
                {
                    ownerBaseline = await EnsureOwnerBaselineAsync(
                        client,
                        hostServices,
                        endpoint,
                        seededEntityId,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        allowDestructiveDelete: false,
                        cancellationToken,
                        allowValidationRetry: false);
                }
                else
                {
                    (ownerBaseline, _) = await ResolveBolaOwnerVerificationAsync(
                        client,
                        hostServices,
                        graph,
                        endpoint,
                        seededEntityId,
                        isReadMethod,
                        seedSource,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        cancellationToken);
                }
            }

            int? ownerStatusCode = ownerBaseline is not null ? (int)ownerBaseline.StatusCode : null;
            string ownerDataState = ResolveOwnerDataState(ownerBaseline);
            string ownerStatusSegment = ownerStatusCode.HasValue
                ? $"; OwnerStatus={ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)}"
                : string.Empty;
            string? rejectionCode = ExtractRejectionCode(probeOutcome.ResponseBody, _logger);
            string auditSuffix = FormatProbeAuditSuffix(
                probeOutcome.ResolvedRoute,
                probeOutcome.ProbeCorrelationId,
                ownerBaseline,
                rejectionCode,
                probedEndpoint: endpoint,
                hydratedQueryParameters: probeOutcome.HydratedQueryParameters);

            bool ownerIsErrorEnvelope = IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out string? ownerErrorSummary, _logger);
            bool ownerWasVerified2xx = ownerBaseline is not null
                && (int)ownerBaseline.StatusCode is >= 200 and < 300
                && !ownerIsErrorEnvelope
                && (!isReadMethod || ClassifyResponseDataState(ownerBaseline.ResponseBody) == ResponseDataState.NonEmptyData);

            // Accuracy guard: a sibling GET 200 only proves resource existence for 404 ResourceNotFound, NEVER that a
            // DELETE/PUT/PATCH 4xx was a tenant-layer business rejection. Require same-endpoint owner 2xx, zero writes,
            // non-validation rejection, and observed DB execution whenever SQL interception is active in the run.
            bool ownerBaselineMatchesSameEndpoint = ownerBaseline is not null
                && string.Equals(ownerBaseline.EndpointId, endpoint.EndpointId, StringComparison.OrdinalIgnoreCase);
            bool isValidationRejection = IsValidationRejectionResponse(status, rejectionCode, probeOutcome.ResponseBody, _logger);
            bool isUnobservedBadRequest = status == (int)HttpStatusCode.BadRequest
                && string.Equals(dbObservation, "Unavailable", StringComparison.OrdinalIgnoreCase);
            bool anySqlObservedInRun = _dbInterceptor.HasObservedAnySqlCommands || _captureContext.HasObservedAnySqlCommands;
            bool dbObservationUnavailable = string.Equals(dbObservation, "Unavailable", StringComparison.OrdinalIgnoreCase);
            bool canPromoteBusinessRejected = ownerWasVerified2xx
                && ownerBaselineMatchesSameEndpoint
                && !scope.HasSideEffects
                && !isValidationRejection
                && !isUnobservedBadRequest
                && (!anySqlObservedInRun || !dbObservationUnavailable);

            if (ownerStatusCode is >= 500)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "BaselineServerError",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (ownerStatusCode == (int)HttpStatusCode.Unauthorized)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineRejected",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}{ownerStatusSegment}; CannotConfirmAuthorizedOwnerBaseline=True; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (ownerStatusCode == (int)HttpStatusCode.Forbidden)
            {
                string? ownerRejectionCode = ExtractRejectionCode(ownerBaseline?.ResponseBody, _logger) ?? rejectionCode;
                string auditWithOwnerRejection = FormatProbeAuditSuffix(
                    probeOutcome.ResolvedRoute,
                    probeOutcome.ProbeCorrelationId,
                    ownerBaseline,
                    ownerRejectionCode,
                    probedEndpoint: endpoint,
                    hydratedQueryParameters: probeOutcome.HydratedQueryParameters);
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerForbiddenByScope",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditWithOwnerRejection}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (ownerIsErrorEnvelope)
            {
                string ownerBaselineQualitySegment = ResolveOwnerBaselineQualitySegment(ownerStatusCode, ownerDataState, ownerErrorSummary);
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "OwnerBaselineErrorEnvelope",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}{ownerBaselineQualitySegment}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (ownerBaselineMatchesSameEndpoint && ownerStatusCode is >= 400 and < 500)
            {
                string bothFailedReason = IsBusinessPreconditionRejection(status, rejectionCode, probeOutcome.ResponseBody, _logger)
                    ? "BusinessPreconditionFailedForBoth"
                    : "RejectedBeforeAuthOrBusinessLayer";
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: bothFailedReason,
                    Details: $"TargetEntityId={seededEntityId}; Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (isValidationRejection || isUnobservedBadRequest)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "AttackerRejectedByValidation",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (canPromoteBusinessRejected)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "BusinessRejectedForForeignTenant",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else if (!isValidationRejection &&
                     !scope.HasSideEffects &&
                     HasExplicitOwnershipDenialMessage(probeOutcome.ResponseBody, _logger) &&
                     (ownerWasVerified2xx || IsVerifiedSameResourceSeedSource(seedSource, seededEntityId, runState)) &&
                     InspectCorrelatedAllNonPlumbingRealPeerMeshCalls(hostServices, probeOutcome.ProbeCorrelationId)
                         .All(static c => c.PeerSqlWriteCount == 0 && c.PeerSqlInsertCount == 0 && c.PeerSqlUpdateCount == 0 && c.PeerSqlDeleteCount == 0))
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "ExplicitOwnershipDenial",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
            else
            {
                bool isBusinessPreconditionFallback =
                    (!isValidationRejection && HasBusinessPreconditionCodePrefix(rejectionCode))
                    || (ownerBaseline is null && IsBusinessPreconditionRejection(status, rejectionCode, probeOutcome.ResponseBody, _logger));
                string fallbackReason = isBusinessPreconditionFallback
                    ? "BusinessPreconditionFailedForBoth"
                    : "RejectedBeforeAuthOrBusinessLayer";
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: fallbackReason,
                    Details: $"TargetEntityId={seededEntityId}; Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }

            return;
        }

        if (status >= 500)
        {
            (OwnerBaselineCapture? ownerBaseline, _) = await ResolveBolaOwnerVerificationAsync(
                client,
                hostServices,
                graph,
                endpoint,
                seededEntityId,
                isReadMethod,
                seedSource,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken);

            int? ownerStatusCode = ownerBaseline is not null ? (int)ownerBaseline.StatusCode : null;
            if (ownerStatusCode is >= 500)
            {
                string ownerDataState = ResolveOwnerDataState(ownerBaseline);
                string ownerStatusLabel = ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture);
                string auditSuffix = FormatProbeAuditSuffix(
                    probeOutcome.ResolvedRoute,
                    probeOutcome.ProbeCorrelationId,
                    ownerBaseline,
                    probedEndpoint: endpoint,
                    hydratedQueryParameters: probeOutcome.HydratedQueryParameters);
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "BaselineServerError",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; OwnerStatus={ownerStatusLabel}; OwnerDataState={ownerDataState}; EntitySeedSource={seedSource}; DbObservation={dbObservation}{auditSuffix}",
                    OwnerStatusCode: ownerStatusCode,
                    OwnerDataState: ownerDataState));
            }
        }
    }

    private async Task<(OwnerBaselineCapture? OwnerBaseline, bool OwnerVerified)> ResolveBolaOwnerVerificationAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint,
        string seededEntityId,
        bool isReadMethod,
        string seedSource,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        if (isReadMethod)
        {
            OwnerBaselineCapture? ownerBaseline = await EnsureOwnerBaselineAsync(
                client,
                hostServices,
                endpoint,
                seededEntityId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                allowDestructiveDelete: false,
                cancellationToken);

            bool ownerVerified = ownerBaseline is not null
                && (int)ownerBaseline.StatusCode is >= 200 and < 300
                && !IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out _, _logger)
                && ClassifyResponseDataState(ownerBaseline.ResponseBody) == ResponseDataState.NonEmptyData;

            return (ownerBaseline, ownerVerified);
        }

        string cacheKey = BuildOwnerBaselineCacheKey(endpoint.EndpointId, seededEntityId);
        runState.OwnerBaselines.TryGetValue(cacheKey, out OwnerBaselineCapture? cachedMutatingBaseline);
        if (cachedMutatingBaseline?.StatusCode == HttpStatusCode.Forbidden)
        {
            return (cachedMutatingBaseline, false);
        }

        MApiSecurityEndpointNode? siblingGet = TryFindSiblingGetEndpoint(graph, endpoint);
        if (siblingGet is not null)
        {
            OwnerBaselineCapture? siblingBaseline = await EnsureOwnerBaselineAsync(
                client,
                hostServices,
                siblingGet,
                seededEntityId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                allowDestructiveDelete: false,
                cancellationToken);

            bool siblingVerified = siblingBaseline is not null
                && (int)siblingBaseline.StatusCode is >= 200 and < 300
                && !IsOwnerBaselineStructuredErrorEnvelope(siblingBaseline, out _, _logger)
                && ClassifyResponseDataState(siblingBaseline.ResponseBody) == ResponseDataState.NonEmptyData;

            return (siblingBaseline, siblingVerified);
        }

        if (cachedMutatingBaseline is null && !IsDestructiveEndpoint(endpoint))
        {
            cachedMutatingBaseline = await EnsureOwnerBaselineAsync(
                client,
                hostServices,
                endpoint,
                seededEntityId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                allowDestructiveDelete: false,
                cancellationToken);
        }

        if (cachedMutatingBaseline is not null)
        {
            // Non-GET endpoints (PUT/PATCH/DELETE) legitimately return 204 No Content with an empty body on success,
            // unless the 2xx body is a structured error envelope (for example {"isSuccess":false,"errorCode":"..."}).
            bool mutatingOwnerVerified = (int)cachedMutatingBaseline.StatusCode is >= 200 and < 300
                && !IsOwnerBaselineStructuredErrorEnvelope(cachedMutatingBaseline, out _, _logger);
            return (cachedMutatingBaseline, mutatingOwnerVerified);
        }

        bool hasVerifiedSeedSource = IsVerifiedSameResourceSeedSource(seedSource, seededEntityId, runState);
        return (null, hasVerifiedSeedSource);
    }

    private static OwnerBaselineCapture? TryGetCachedBolaOwnerBaseline(
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint,
        string seededEntityId,
        bool isReadMethod,
        RunTrackingState runState)
    {
        string directKey = BuildOwnerBaselineCacheKey(endpoint.EndpointId, seededEntityId);
        if (runState.OwnerBaselines.TryGetValue(directKey, out OwnerBaselineCapture? directCached))
        {
            return directCached;
        }

        if (!isReadMethod)
        {
            MApiSecurityEndpointNode? siblingGet = TryFindSiblingGetEndpoint(graph, endpoint);
            if (siblingGet is not null)
            {
                string siblingKey = BuildOwnerBaselineCacheKey(siblingGet.EndpointId, seededEntityId);
                if (runState.OwnerBaselines.TryGetValue(siblingKey, out OwnerBaselineCapture? siblingCached))
                {
                    return siblingCached;
                }
            }
        }

        return null;
    }

    private static void RecordUnseededBolaNotEvaluated(
        MApiSecurityEndpointNode endpoint,
        SecurityAuditProfile effectiveProfile,
        ISecurityAuthAdapter authAdapter,
        RunTrackingState runState)
    {
        string resourcePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
        string resolvedRoute = SanitizeResolvedRoute(endpoint.Transport.RouteTemplate);
        string routeSegment = !string.IsNullOrWhiteSpace(resolvedRoute)
            ? $"; ResolvedRoute={resolvedRoute}"
            : string.Empty;
        string? emptyExactEntity = TryResolveEmptyExactEntity(endpoint, runState.EmptyExactEntities);
        string exactEntityEmptySegment = !string.IsNullOrWhiteSpace(emptyExactEntity)
            ? $"; ExactEntityEmpty={emptyExactEntity}"
            : string.Empty;

        if (endpoint.EndpointAuth.RequiresTenantIsolation &&
            !ShouldSkipPersona(SecurityPersonaDescriptor.CrossTenantAttacker, effectiveProfile, authAdapter, runState))
        {
            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: "NoSeededEntityForResourceFamily",
                Details: $"ResourcePath={resourcePath}; TargetEntityId=None; OwnerDataState=NotCaptured{routeSegment}{exactEntityEmptySegment}",
                OwnerStatusCode: null,
                OwnerDataState: "NotCaptured"));
        }

        if (endpoint.EndpointAuth.IsOwnerScoped &&
            !ShouldSkipPersona(SecurityPersonaDescriptor.IntraTenantNonOwner, effectiveProfile, authAdapter, runState))
        {
            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: "NoSeededEntityForResourceFamily",
                Details: $"ResourcePath={resourcePath}; TargetEntityId=None; OwnerDataState=NotCaptured{routeSegment}{exactEntityEmptySegment}",
                OwnerStatusCode: null,
                OwnerDataState: "NotCaptured"));
        }
    }

    private static string BuildOwnerBaselineCacheKey(string endpointId, string? targetEntityId) =>
        $"{endpointId}||{targetEntityId ?? string.Empty}";

    private static bool IsVerifiedSameResourceSeedSource(
        string? seedSource,
        string? entityId = null,
        RunTrackingState? runState = null)
    {
        if (string.IsNullOrWhiteSpace(seedSource) ||
            string.Equals(seedSource, "Unknown", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(seedSource, "ProducerPostUnverified", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(seedSource, "ProducerPost", StringComparison.OrdinalIgnoreCase))
        {
            return runState is not null &&
                !string.IsNullOrWhiteSpace(entityId) &&
                runState.VerifiedProducerPostEntityIds.Contains(entityId);
        }

        return true;
    }

    private static MApiSecurityEndpointNode? TryFindSiblingGetEndpoint(
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint)
    {
        string targetStructure = NormalizeRouteStructure(endpoint.Transport.RouteTemplate);
        string targetBasePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
        string expectedItemStructure = $"{targetBasePath.TrimEnd('/')}/{{}}";

        MApiSecurityEndpointNode? basePathItemMatch = null;
        foreach (MApiSecurityEndpointNode candidate in graph.Endpoints)
        {
            if (!string.Equals(candidate.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) ||
                !EndpointPayloadSynthesizer.HasEntityRouteParameter(candidate))
            {
                continue;
            }

            string candidateStructure = NormalizeRouteStructure(candidate.Transport.RouteTemplate);
            if (string.Equals(candidateStructure, targetStructure, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }

            if (basePathItemMatch is null &&
                string.Equals(
                    EndpointPayloadSynthesizer.NormalizeResourceBasePath(candidate.Transport.RouteTemplate),
                    targetBasePath,
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidateStructure, expectedItemStructure, StringComparison.OrdinalIgnoreCase))
            {
                basePathItemMatch = candidate;
            }
        }

        return basePathItemMatch;
    }

    private static string NormalizeRouteStructure(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return "/";
        }

        string[] parts = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            if (IsEntityRouteSegment(parts[i]))
            {
                parts[i] = "{}";
            }
        }

        return "/" + string.Join('/', parts);
    }

    private async Task<int> ExecuteMassAssignmentProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        if (EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint) && string.IsNullOrWhiteSpace(targetEntityId))
        {
            return 0;
        }

        SecurityPersonaKind persona = EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint)
            ? SecurityPersonaKind.Anonymous
            : SecurityPersonaKind.AuthorizedOwner;

        if (ShouldSkipPersona((SecurityPersonaDescriptor)persona, effectiveProfile, authAdapter, runState))
        {
            return 0;
        }

        Dictionary<string, EntityProtectedSnapshot> beforeSnapshots =
            await CaptureDatabaseProtectedSnapshotsAsync(hostServices, cancellationToken);

        JsonNode creatorSpoofNode = ResolveSpoofedCreatorJsonValue(endpoint, hostServices);
        Dictionary<string, JsonNode?> overPostedFields = new(StringComparer.OrdinalIgnoreCase)
        {
            ["tenantId"] = EndpointPayloadSynthesizer.HijackTenantValue,
            ["isDeleted"] = true,
            ["creatorUserId"] = creatorSpoofNode
        };

        ProbeExecutionOutcome outcome = await SendProbeAsync(
            client,
            hostServices,
            endpoint,
            persona,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: targetEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: null,
            propertyOverrides: overPostedFields,
            cancellationToken: cancellationToken,
            allowCacheSuccessfulOwnerBody: false);

        if (outcome.WasSkipped)
        {
            return 0;
        }

        findings.AddRange(outcome.CapturedFindings);
        outcome.Response?.Dispose();

        Dictionary<string, EntityProtectedSnapshot> afterSnapshots =
            await CaptureDatabaseProtectedSnapshotsAsync(hostServices, cancellationToken);

        List<string> compromisedEvidence = DetectMassAssignmentViolations(beforeSnapshots, afterSnapshots);
        if (compromisedEvidence.Count > 0)
        {
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC104,
                Severity = MSecuritySeverity.Critical,
                OwaspApiCategory = "API3:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-915",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"Mass Assignment vulnerability on '{endpoint.EndpointId}': over-posted protected entity properties persisted directly to the database.",
                Evidence = string.Join("; ", compromisedEvidence),
                IsRuntimeFinding = true
            });
        }

        return 1;
    }

    private async Task<int> ExecuteIastSinkProbesAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        int executed = 0;
        SecurityPersonaKind persona = EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint)
            ? SecurityPersonaKind.Anonymous
            : SecurityPersonaKind.AuthorizedOwner;

        if (ShouldSkipPersona((SecurityPersonaDescriptor)persona, effectiveProfile, authAdapter, runState))
        {
            return 0;
        }

        IReadOnlyList<string> stringBodyProps = EndpointPayloadSynthesizer.DiscoverStringBodyProperties(endpoint);
        IReadOnlyList<string> stringQueryOrRouteParams = EndpointPayloadSynthesizer.DiscoverStringQueryOrRouteParameters(endpoint);
        HashSet<string> sensitiveProps = EndpointPayloadSynthesizer.CollectSensitivePropertyNames(endpoint);

        // 1. SQL Taint Canary Probes (MSEC105) + Sensitive Leak Inspection (MSEC107) on string body properties.
        if (EndpointPayloadSynthesizer.MethodSupportsBody(endpoint.Transport.HttpMethod))
        {
            foreach (string bodyField in stringBodyProps)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string canary = DbCommandTaintInterceptor.CreateCanary(bodyField);
                Dictionary<string, JsonNode?> overrides = new(StringComparer.OrdinalIgnoreCase)
                {
                    [bodyField] = canary
                };

                if (await RunSingleIastProbeAsync(
                    client,
                    hostServices,
                    endpoint,
                    persona,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId,
                    parameterOverrides: null,
                    propertyOverrides: overrides,
                    findings,
                    cancellationToken))
                {
                    executed++;
                }
            }

            // Ensure endpoints with [MTraceSensitive] properties but zero non-sensitive string overrides are still probed.
            if (stringBodyProps.Count == 0 && sensitiveProps.Count > 0 &&
                await RunSingleIastProbeAsync(
                    client,
                    hostServices,
                    endpoint,
                    persona,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId,
                    parameterOverrides: null,
                    propertyOverrides: null,
                    findings,
                    cancellationToken))
            {
                executed++;
            }
        }

        // 2. SQL Taint Canary Probes (MSEC105) + SSRF Probes (MSEC106) on Query/Route string parameters.
        foreach (string paramName in stringQueryOrRouteParams)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string taintValue = EndpointPayloadSynthesizer.LooksLikeUrlField(paramName)
                ? SsrfHttpSpyHandler.CreateProbeUrl(paramName)
                : DbCommandTaintInterceptor.CreateCanary(paramName);

            Dictionary<string, string> paramOverrides = new(StringComparer.OrdinalIgnoreCase)
            {
                [paramName] = taintValue
            };

            if (await RunSingleIastProbeAsync(
                client,
                hostServices,
                endpoint,
                persona,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId,
                parameterOverrides: paramOverrides,
                propertyOverrides: null,
                findings,
                cancellationToken))
            {
                executed++;
            }

            // Exploit-proof downstream path-escape probe for string route parameters (including catch-all {*param} / {**param}):
            // sends '<canary>?__msec_inj=1' (URL-encoded on inbound route as %3F) so ASP.NET Core decodes
            // the '?' into the route parameter; if the downstream HttpClient omits Uri.EscapeDataString,
            // '__msec_inj=1' breaks out into outbound uri.Query -> 100% confirmed MSEC106 with zero FPs.
            bool isRouteParam =
                endpoint.Transport.Parameters.Any(p =>
                    string.Equals(p.Name, paramName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(p.Source, "Route", StringComparison.OrdinalIgnoreCase)) ||
                EndpointPayloadSynthesizer.IsRouteParameter(endpoint.Transport.RouteTemplate, paramName);
            bool isCatchAllRouteParam = EndpointPayloadSynthesizer.IsCatchAllRouteParameter(endpoint.Transport.RouteTemplate, paramName);

            if (isRouteParam && !EndpointPayloadSynthesizer.LooksLikeUrlField(paramName))
            {
                // Do NOT pre-escape here: EndpointPayloadSynthesizer.BuildRequestUri already applies
                // Uri.EscapeDataString(replacement) once so ASP.NET Core decodes the raw '?' into the route parameter.
                Dictionary<string, string> pathEscapeOverrides = new(StringComparer.OrdinalIgnoreCase)
                {
                    [paramName] = SsrfHttpSpyHandler.CreatePathEscapeProbeValue(paramName)
                };

                if (await RunSingleIastProbeAsync(
                    client,
                    hostServices,
                    endpoint,
                    persona,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId,
                    parameterOverrides: pathEscapeOverrides,
                    propertyOverrides: null,
                    findings,
                    cancellationToken))
                {
                    executed++;
                }

                // For catch-all route parameters ({*path} / {**path}), also send a double parent-directory traversal probe
                // so Uri normalization escapes the downstream route prefix (e.g. /uploads/..\..\<canary> -> /<canary>).
                if (isCatchAllRouteParam)
                {
                    Dictionary<string, string> catchAllTraversalOverrides = new(StringComparer.OrdinalIgnoreCase)
                    {
                        [paramName] = $"..\\..\\{DbCommandTaintInterceptor.CreateCanary(paramName)}"
                    };

                    if (await RunSingleIastProbeAsync(
                        client,
                        hostServices,
                        endpoint,
                        persona,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        targetEntityId,
                        parameterOverrides: catchAllTraversalOverrides,
                        propertyOverrides: null,
                        findings,
                        cancellationToken))
                    {
                        executed++;
                    }
                }
            }

            // If parameter was not named like a URL, still probe SSRF URL if endpoint declares an Http sink or route hints at outbound fetch.
            if (!EndpointPayloadSynthesizer.LooksLikeUrlField(paramName) && EndpointMayPerformOutboundHttp(endpoint))
            {
                Dictionary<string, string> ssrfParamOverrides = new(StringComparer.OrdinalIgnoreCase)
                {
                    [paramName] = SsrfHttpSpyHandler.CreateProbeUrl(paramName)
                };

                if (await RunSingleIastProbeAsync(
                    client,
                    hostServices,
                    endpoint,
                    persona,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId,
                    parameterOverrides: ssrfParamOverrides,
                    propertyOverrides: null,
                    findings,
                    cancellationToken))
                {
                    executed++;
                }
            }
        }

        // 3. SSRF Probes (MSEC106) on body properties that accept URLs/URIs or belong to HTTP-sink endpoints.
        if (EndpointPayloadSynthesizer.MethodSupportsBody(endpoint.Transport.HttpMethod))
        {
            IEnumerable<string> ssrfBodyCandidates = stringBodyProps
                .Where(f => EndpointPayloadSynthesizer.LooksLikeUrlField(f) || EndpointMayPerformOutboundHttp(endpoint));

            foreach (string urlField in ssrfBodyCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();

                Dictionary<string, JsonNode?> ssrfOverrides = new(StringComparer.OrdinalIgnoreCase)
                {
                    [urlField] = SsrfHttpSpyHandler.CreateProbeUrl(urlField)
                };

                if (await RunSingleIastProbeAsync(
                    client,
                    hostServices,
                    endpoint,
                    persona,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId,
                    parameterOverrides: null,
                    propertyOverrides: ssrfOverrides,
                    findings,
                    cancellationToken))
                {
                    executed++;
                }
            }
        }

        // 4. Baseline Authenticated GET Probe to detect [MTraceSensitive] leaks (MSEC107) in read responses, logs, traces, or events.
        if (string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) &&
            await RunSingleIastProbeAsync(
                client,
                hostServices,
                endpoint,
                persona,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId,
                parameterOverrides: null,
                propertyOverrides: null,
                findings,
                cancellationToken))
        {
            executed++;
        }

        return executed;
    }

    private async Task<bool> RunSingleIastProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        SecurityPersonaKind persona,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        string? targetEntityId,
        IReadOnlyDictionary<string, string>? parameterOverrides,
        IReadOnlyDictionary<string, JsonNode?>? propertyOverrides,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        ProbeExecutionOutcome outcome = await SendProbeAsync(
            client,
            hostServices,
            endpoint,
            persona,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: targetEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: parameterOverrides,
            propertyOverrides: propertyOverrides,
            cancellationToken: cancellationToken,
            allowCacheSuccessfulOwnerBody: false);

        if (outcome.WasSkipped)
        {
            return false;
        }

        // If an application's per-IP / per-user rate limiter returned HTTP 429 during Phase 5 IAST sink probing,
        // retry once with a fresh synthetic TEST-NET-2 client IP and isolated user identity so rate limiting
        // does not mask downstream SQL/SSRF/path-traversal sinks.
        if (outcome.Response is { StatusCode: HttpStatusCode.TooManyRequests })
        {
            outcome.Response.Dispose();
            int retrySeq = Interlocked.Increment(ref _iastRateLimitRetrySequence);
            string syntheticForwardedIp = $"198.51.100.{1 + ((retrySeq - 1) % 250)}";
            string? syntheticUserId = persona == SecurityPersonaKind.AuthorizedOwner
                ? $"{cfg.UserAId}-iast-{retrySeq}"
                : null;

            outcome = await SendProbeAsync(
                client,
                hostServices,
                endpoint,
                persona,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: targetEntityId,
                tenantRouteOverride: cfg.TenantAId,
                parameterOverrides: parameterOverrides,
                propertyOverrides: propertyOverrides,
                cancellationToken: cancellationToken,
                forwardedForIpOverride: syntheticForwardedIp,
                userIdOverride: syntheticUserId,
                allowCacheSuccessfulOwnerBody: false);

            if (outcome.WasSkipped)
            {
                return false;
            }
        }

        if (outcome.Response is not null)
        {
            using (outcome.Response)
            {
                _sensitiveLeakSpy.InspectHttpResponseBody(outcome.ResponseBody, endpoint.EndpointId);
            }
        }

        findings.AddRange(outcome.CapturedFindings);
        return true;
    }

    private async Task<ProbeExecutionOutcome> SendProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        SecurityPersonaKind persona,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        string? targetEntityId,
        string? tenantRouteOverride,
        IReadOnlyDictionary<string, string>? parameterOverrides,
        IReadOnlyDictionary<string, JsonNode?>? propertyOverrides,
        CancellationToken cancellationToken,
        string? forwardedForIpOverride = null,
        string? userIdOverride = null,
        bool recordAsOwnerBaseline = false,
        bool overwriteOwnerBaseline = false,
        string? rawJsonBodyOverride = null,
        bool allowCacheSuccessfulOwnerBody = true,
        bool bypassPayloadOverride = false,
        bool skipAutoOwnerBaselineCache = false)
    {
        SecurityPersonaDescriptor descriptor = (SecurityPersonaDescriptor)persona;
        if (ShouldSkipPersona(descriptor, effectiveProfile, authAdapter, runState))
        {
            return ProbeExecutionOutcome.Skipped();
        }

        (string tenantId, string? headerTenantId, string userId) = ResolvePersonaCoordinates(persona, cfg);
        if (!string.IsNullOrWhiteSpace(userIdOverride))
        {
            userId = userIdOverride;
        }

        SecurityPersonaAuthRequest authRequest = new()
        {
            Persona = descriptor,
            Endpoint = endpoint,
            HostServices = hostServices,
            TenantId = tenantId,
            HeaderTenantId = headerTenantId,
            UserId = userId,
            HttpClient = client,
            RequiredRoles = CollectRequiredRoles(endpoint),
            RequiredPermissions = CollectRequiredPermissions(endpoint)
        };

        SecurityAuthEnvelope envelope = await authAdapter.AuthenticateAsync(authRequest, cancellationToken);
        if (!envelope.IsSupported)
        {
            runState.UnsupportedPersonas.Add(descriptor.ToString());
            return ProbeExecutionOutcome.Skipped();
        }

        if (persona == SecurityPersonaKind.AuthorizedOwner && string.IsNullOrWhiteSpace(userIdOverride))
        {
            runState.ActiveOwnerEnvelope = envelope;
        }

        if (persona is SecurityPersonaKind.AuthorizedOwner
                or SecurityPersonaKind.CrossTenantAttacker
                or SecurityPersonaKind.InsufficientPermissionOrRole
                or SecurityPersonaKind.IntraTenantNonOwner &&
            !string.IsNullOrWhiteSpace(envelope.SubjectUserId) &&
            string.IsNullOrWhiteSpace(userIdOverride))
        {
            RegisterProtectedPersonaId(runState, envelope.SubjectUserId);
        }

        if (persona == SecurityPersonaKind.RevokedToken && !envelope.RevocationRegisteredInStore)
        {
            return ProbeExecutionOutcome.Skipped();
        }

        IReadOnlyDictionary<string, string>? effectiveDisposableTargetsForUri = BuildEffectiveDisposableTargetIdMap(runState);
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValuesView = runState.GetReadOnlyHarvestedFieldValues();
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIdsView = runState.GetReadOnlySeededResourceIds();

        IReadOnlyDictionary<string, string>? effectiveParameterOverrides = BuildRouteParameterOverrides(
            endpoint,
            targetEntityId,
            runState.SeededIds,
            parameterOverrides,
            cfg,
            harvestedFieldValuesView,
            runState.ProtectedPersonaIds);

        string effectiveTenantAId = ResolveEffectiveTenantAId(runState, cfg);
        string requestUri = EndpointPayloadSynthesizer.BuildRequestUri(
            endpoint,
            cfg,
            targetEntityId: targetEntityId,
            tenantRouteOverride: tenantRouteOverride,
            parameterOverrides: effectiveParameterOverrides,
            disposableTargetEntityIds: effectiveDisposableTargetsForUri,
            protectedPersonaIds: runState.ProtectedPersonaIds,
            harvestedFieldValues: harvestedFieldValuesView,
            discoveredResourceIds: discoveredResourceIdsView,
            effectiveTenantAId: effectiveTenantAId);
        string resolvedRoute = SanitizeResolvedRoute(requestUri);
        IReadOnlyList<string>? hydratedConcurrencyQueryParams = ExtractHydratedConcurrencyQueryParameterNames(
            requestUri,
            parameterOverrides);

        using HttpRequestMessage request = new(new HttpMethod(endpoint.Transport.HttpMethod.ToUpperInvariant()), requestUri);
        envelope.ApplyTo(request);
        string appliedHeaders = FormatRedactedAppliedHeaders(request);

        string probeCorrelationId = EnsureProbeCorrelationIdHeader(request);

        if (!string.IsNullOrWhiteSpace(forwardedForIpOverride))
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedForIpOverride);
        }

        string? sentRequestBody = BuildEffectiveRequestJsonBody(
            endpoint,
            cfg,
            runState,
            propertyOverrides,
            rawJsonBodyOverride,
            out bool usedPayloadOverride,
            bypassPayloadOverride,
            effectiveParameterOverrides);

        if (sentRequestBody is not null)
        {
            if (EndpointPayloadSynthesizer.IsFormEndpoint(endpoint))
            {
                JsonObject? formPayload = TryParseJsonObject(sentRequestBody, _logger, endpoint.EndpointId);
                request.Content = EndpointPayloadSynthesizer.BuildMultipartFormContent(endpoint, formPayload);
            }
            else
            {
                request.Content = new StringContent(sentRequestBody, Encoding.UTF8, "application/json");
            }
        }

        using SecurityProbeCaptureScope scope = _captureContext.BeginScope(endpoint, persona);
        long virtualGrpcBefore = GetVirtualGrpcInterceptCount();
        Muonroi.SecurityTesting.Sandbox.SandboxOutboundHttpSpy? ossHttpSpy =
            hostServices.GetService<Muonroi.SecurityTesting.Sandbox.SandboxOutboundHttpSpy>();
        int virtualHttpBefore = CountVirtualizedOutboundHttpRequests(ossHttpSpy);

        try
        {
            HttpResponseMessage response = await client.SendAsync(request, cancellationToken);

            // Z4: When AuthorizedOwner hits HTTP 429 (per-IP/per-window rate limit), retry up to 2 times
            // rotating a fresh TEST-NET-2 X-Forwarded-For IP and respecting bounded Retry-After backoff
            // so rate limiting does not break owner baseline coverage.
            if (persona == SecurityPersonaKind.AuthorizedOwner
                && response.StatusCode == HttpStatusCode.TooManyRequests
                && string.IsNullOrWhiteSpace(forwardedForIpOverride))
            {
                const int maxOwnerRateLimitRetries = 2;
                for (int retryAttempt = 0; retryAttempt < maxOwnerRateLimitRetries && response.StatusCode == HttpStatusCode.TooManyRequests; retryAttempt++)
                {
                    int delayMs = ComputeOwnerRateLimitRetryDelayMs(response.Headers, retryAttempt);
                    response.Dispose();
                    if (delayMs > 0)
                    {
                        await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                    }

                    int retrySeq = Interlocked.Increment(ref _iastRateLimitRetrySequence);
                    string syntheticForwardedIp = $"198.51.100.{1 + ((retrySeq - 1) % 250)}";
                    using HttpRequestMessage retryRequest = new(new HttpMethod(endpoint.Transport.HttpMethod.ToUpperInvariant()), requestUri);
                    envelope.ApplyTo(retryRequest);
                    probeCorrelationId = EnsureProbeCorrelationIdHeader(retryRequest);
                    retryRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", syntheticForwardedIp);
                    if (sentRequestBody is not null)
                    {
                        if (EndpointPayloadSynthesizer.IsFormEndpoint(endpoint))
                        {
                            JsonObject? retryFormPayload = TryParseJsonObject(sentRequestBody, _logger, endpoint.EndpointId);
                            retryRequest.Content = EndpointPayloadSynthesizer.BuildMultipartFormContent(endpoint, retryFormPayload);
                        }
                        else
                        {
                            retryRequest.Content = new StringContent(sentRequestBody, Encoding.UTF8, "application/json");
                        }
                    }

                    response = await client.SendAsync(retryRequest, cancellationToken);
                }
            }

            bool hitVirtualGrpc = GetVirtualGrpcInterceptCount() > virtualGrpcBefore;
            bool hitVirtualHttp = scope.HitVirtualHttpDownstream
                || CountVirtualizedOutboundHttpRequests(ossHttpSpy) > virtualHttpBefore;
            bool hitVirtualDownstream = hitVirtualGrpc || hitVirtualHttp;
            string? responseBody = response.Content is not null
                ? await response.Content.ReadAsStringAsync(cancellationToken)
                : null;

            if (persona == SecurityPersonaKind.AuthorizedOwner)
            {
                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    runState.SkippedRoleGatedEndpoints.Add(FormatSkippedRoleGatedEndpoint(endpoint));
                }

                int ownerStatusCode = (int)response.StatusCode;
                string? structuredErrorSummary = ownerStatusCode is >= 200 and < 300
                    && TryDetectStructuredErrorEnvelope(responseBody, out string? detectedErrorSummary, _logger)
                        ? detectedErrorSummary
                        : null;

                if (runState.VerifiedOwnerSessionCanary is null &&
                    !EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint) &&
                    string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) &&
                    ownerStatusCode is >= 200 and < 300 &&
                    structuredErrorSummary is null)
                {
                    runState.VerifiedOwnerSessionCanary = new OwnerSessionCanary(endpoint, targetEntityId);
                }

                if (ownerStatusCode is >= 200 and < 300 && structuredErrorSummary is null)
                {
                    RecordObservedSqlTablesForEndpoint(
                        runState,
                        endpoint.EndpointId,
                        endpoint.Transport.HttpMethod,
                        scope,
                        hostServices,
                        probeCorrelationId);
                }

                if (allowCacheSuccessfulOwnerBody &&
                    ownerStatusCode is >= 200 and < 300 &&
                    structuredErrorSummary is null)
                {
                    if (!string.IsNullOrWhiteSpace(sentRequestBody) &&
                        parameterOverrides is null &&
                        propertyOverrides is null)
                    {
                        runState.SuccessfulOwnerBodiesByEndpoint[endpoint.EndpointId] = sentRequestBody;
                        if (usedPayloadOverride)
                        {
                            runState.OverrideBackedSuccessfulEndpoints.Add(endpoint.EndpointId);
                        }
                        else
                        {
                            runState.OverrideBackedSuccessfulEndpoints.Remove(endpoint.EndpointId);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(requestUri))
                    {
                        bool isCleanOwnerRequest = parameterOverrides is null && propertyOverrides is null;
                        bool shouldStoreSample =
                            !runState.SuccessfulOwnerBaselines.TryGetValue(
                                endpoint.EndpointId,
                                out SecuritySuccessfulOwnerBaselineSample? existingSample) ||
                            (isCleanOwnerRequest && overwriteOwnerBaseline) ||
                            (isCleanOwnerRequest && !string.IsNullOrWhiteSpace(sentRequestBody) && string.IsNullOrWhiteSpace(existingSample.RequestBodyJson)) ||
                            (!string.IsNullOrWhiteSpace(targetEntityId) && string.IsNullOrWhiteSpace(existingSample.EntityId));

                        if (shouldStoreSample)
                        {
                            runState.SuccessfulOwnerBaselines[endpoint.EndpointId] = new SecuritySuccessfulOwnerBaselineSample(
                                EndpointId: endpoint.EndpointId,
                                ResolvedUri: requestUri,
                                EntityId: targetEntityId,
                                RequestBodyJson: sentRequestBody,
                                StatusCode: ownerStatusCode);
                        }
                    }
                }

                string ownerCacheKey = BuildOwnerBaselineCacheKey(endpoint.EndpointId, targetEntityId);
                if (!skipAutoOwnerBaselineCache &&
                    (recordAsOwnerBaseline || (parameterOverrides is null && propertyOverrides is null)) &&
                    (overwriteOwnerBaseline || !runState.OwnerBaselines.ContainsKey(ownerCacheKey)))
                {
                    bool authGatePassedProof = ComputeOwnerAuthGatePassedProof(
                        ownerStatusCode,
                        responseBody,
                        scope,
                        _logger);

                    runState.OwnerBaselines[ownerCacheKey] = new OwnerBaselineCapture(
                        StatusCode: response.StatusCode,
                        ResponseBody: responseBody,
                        AppliedHeaders: appliedHeaders,
                        Envelope: envelope,
                        ExecutedWriteSqlCommands: [.. scope.ExecutedWriteSqlCommands],
                        ProbeCorrelationId: probeCorrelationId,
                        ResolvedRoute: resolvedRoute,
                        EndpointId: endpoint.EndpointId,
                        HttpMethod: endpoint.Transport.HttpMethod.ToUpperInvariant(),
                        StructuredErrorEnvelopeSummary: structuredErrorSummary,
                        AuthGatePassedProof: authGatePassedProof,
                        RequestBody: sentRequestBody,
                        UsedPayloadOverride: usedPayloadOverride,
                        ExecutedWriteDatabaseKeys: [.. scope.ExecutedWriteDatabaseKeys],
                        HitVirtualDownstream: hitVirtualDownstream,
                        HasObservedSql: scope.HasObservedSqlCommand);
                }

                if (runState.VerifiedOwnerSessionCanary is not null &&
                    IsMutatingHttpMethod(endpoint.Transport.HttpMethod))
                {
                    await VerifyAndRecoverOwnerSessionCanaryAsync(
                        client,
                        hostServices,
                        endpoint,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        cancellationToken);
                }
            }
            else if (persona is SecurityPersonaKind.CrossTenantAttacker
                        or SecurityPersonaKind.InsufficientPermissionOrRole
                        or SecurityPersonaKind.IntraTenantNonOwner &&
                     !EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint) &&
                     string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) &&
                     (int)response.StatusCode is >= 200 and < 300 &&
                     !TryDetectStructuredErrorEnvelope(responseBody, out _, _logger) &&
                     !runState.VerifiedPersonaCanaries.ContainsKey(persona))
            {
                runState.VerifiedPersonaCanaries[persona] = new OwnerSessionCanary(endpoint, targetEntityId);
            }
            else if (persona == SecurityPersonaKind.TenantHeaderClaimMismatch &&
                     runState.VerifiedOwnerSessionCanary is not null &&
                     IsMutatingHttpMethod(endpoint.Transport.HttpMethod) &&
                     (int)response.StatusCode is >= 200 and < 300)
            {
                await VerifyAndRecoverOwnerSessionCanaryAsync(
                    client,
                    hostServices,
                    endpoint,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    cancellationToken);
            }

            List<MSecurityFinding> capturedFindings = [.. scope.IastFindings];
            if (cfg.EnableCookieSecurityHygieneChecks)
            {
                InspectCookieSecurityHygiene(
                    response,
                    endpoint,
                    persona,
                    authAdapter,
                    envelope,
                    capturedFindings);
            }

            return new ProbeExecutionOutcome(
                Response: response,
                ResponseBody: responseBody,
                Scope: scope,
                CapturedFindings: capturedFindings,
                WasSkipped: false,
                Envelope: envelope,
                AppliedHeaders: appliedHeaders,
                HitVirtualGrpcDownstream: hitVirtualDownstream,
                TargetEntityId: targetEntityId,
                ProbeCorrelationId: probeCorrelationId,
                ResolvedRoute: resolvedRoute,
                HydratedQueryParameters: hydratedConcurrencyQueryParams,
                SentRequestBody: sentRequestBody);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[StatefulCrudAttackRunner] In-process HTTP probe threw unhandled exception on {EndpointId} ({Persona}): {Message}",
                endpoint.EndpointId,
                persona,
                ex.Message);

            return new ProbeExecutionOutcome(
                Response: null,
                ResponseBody: null,
                Scope: scope,
                CapturedFindings: [.. scope.IastFindings],
                WasSkipped: false,
                Envelope: envelope,
                AppliedHeaders: appliedHeaders,
                TargetEntityId: targetEntityId,
                ProbeCorrelationId: probeCorrelationId,
                ResolvedRoute: resolvedRoute,
                SentRequestBody: sentRequestBody);
        }
    }

    private static int ComputeOwnerRateLimitRetryDelayMs(HttpResponseHeaders headers, int retryAttempt)
    {
        if (headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta)
            {
                int deltaMs = (int)Math.Ceiling(delta.TotalMilliseconds);
                if (retryAttempt == 0)
                {
                    // Attempt 0 rotates X-Forwarded-For first; only wait briefly when Retry-After is already small.
                    return deltaMs <= 2500 ? Math.Max(0, deltaMs) : 0;
                }

                return Math.Clamp(deltaMs, 250, 15000);
            }

            if (retryAfter.Date is { } retryDate)
            {
                int diffMs = (int)Math.Ceiling((retryDate - DateTimeOffset.UtcNow).TotalMilliseconds);
                if (retryAttempt == 0)
                {
                    return diffMs <= 2500 ? Math.Max(0, diffMs) : 0;
                }

                return Math.Clamp(diffMs, 250, 15000);
            }
        }

        // First retry immediately uses a rotated synthetic TEST-NET-2 X-Forwarded-For IP; second waits 500ms.
        return retryAttempt == 0 ? 0 : 500;
    }

    internal ISecurityAuthAdapter ResolveActiveAuthAdapter(ISecurityTestHostContext hostContext)
    {
        MGuard.NotNull(hostContext);
        return ResolveAuthAdapter(hostContext, _options.Value);
    }

    internal SecurityAuditProfile ResolveEffectiveAuditProfile(ISecurityTestHostContext hostContext)
    {
        MGuard.NotNull(hostContext);
        return ResolveAuditProfile(hostContext, _options.Value);
    }

    private ISecurityAuthAdapter ResolveAuthAdapter(
        ISecurityTestHostContext hostContext,
        EnterpriseSecurityAuditOptions cfg)
    {
        if (cfg.AuthAdapter is not null)
        {
            return cfg.AuthAdapter;
        }

        if (hostContext.Properties.TryGetValue("Muonroi.SecurityTesting.AuthAdapter", out object? propAdapter) &&
            propAdapter is ISecurityAuthAdapter contextAdapter)
        {
            return contextAdapter;
        }

        return hostContext.Services.GetService<ISecurityAuthAdapter>() ?? _tokenMinter;
    }

    private static SecurityAuditProfile ResolveAuditProfile(
        ISecurityTestHostContext hostContext,
        EnterpriseSecurityAuditOptions cfg)
    {
        if (cfg.AuditProfile != SecurityAuditProfile.MuonroiEnterprise)
        {
            return cfg.AuditProfile;
        }

        if (hostContext.Properties.TryGetValue("Muonroi.SecurityTesting.AuditProfile", out object? propProfile) &&
            propProfile is SecurityAuditProfile contextProfile)
        {
            return contextProfile;
        }

        return SecurityAuditProfile.MuonroiEnterprise;
    }

    private static bool ShouldSkipPersona(
        SecurityPersonaDescriptor descriptor,
        SecurityAuditProfile effectiveProfile,
        ISecurityAuthAdapter authAdapter,
        RunTrackingState runState)
    {
        if (effectiveProfile == SecurityAuditProfile.SingleTenant &&
            descriptor is SecurityPersonaDescriptor.TenantHeaderClaimMismatch or SecurityPersonaDescriptor.CrossTenantAttacker)
        {
            return true;
        }

        if (!authAdapter.SupportsPersona(descriptor))
        {
            runState.UnsupportedPersonas.Add(descriptor.ToString());
            return true;
        }

        return false;
    }

    internal static ResponseDataState ClassifyResponseDataState(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return ResponseDataState.EmptyOrNull;
        }

        string trimmed = body.Trim();
        if (string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "{}", StringComparison.Ordinal) ||
            string.Equals(trimmed, "[]", StringComparison.Ordinal) ||
            string.Equals(trimmed, "\"\"", StringComparison.Ordinal) ||
            string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
        {
            return ResponseDataState.EmptyOrNull;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            return IsEmptyJsonElement(doc.RootElement, isRoot: true)
                ? ResponseDataState.EmptyOrNull
                : ResponseDataState.NonEmptyData;
        }
        catch (JsonException)
        {
            // Non-JSON non-empty response body (for example plain text or binary payload).
            return ResponseDataState.NonEmptyData;
        }
    }

    private static bool IsEmptyJsonElement(JsonElement element, bool isRoot)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
            case JsonValueKind.False:
                return true;

            case JsonValueKind.String:
                return string.IsNullOrWhiteSpace(element.GetString());

            case JsonValueKind.Array:
                return element.GetArrayLength() == 0;

            case JsonValueKind.Number:
            case JsonValueKind.True:
                return false;

            case JsonValueKind.Object:
                return IsEmptyJsonObject(element, isRoot);

            default:
                return false;
        }
    }

    private static readonly HashSet<string> ExplicitPagedZeroCountKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "totalCount",
        "totalRecords",
        "totalItems"
    };

    private static bool IsEmptyJsonObject(JsonElement obj, bool isRoot)
    {
        if (IsZeroCountEmptyPagedObject(obj))
        {
            return true;
        }

        bool hasAnyProperty = false;
        bool hasRootSuccessTrue = isRoot && HasRootSuccessTrueFlag(obj);
        bool hasStandardRootWrapper = false;
        bool anyNonEmptyStandardRootWrapper = false;
        bool hasWrapperProperty = false;
        bool anyNonEmptyWrapper = false;
        bool hasDomainPropertyOutsideWrapperAndMetadata = false;

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            hasAnyProperty = true;

            if (isRoot &&
                EnvelopeStatusFalseKeys.Contains(prop.Name) &&
                prop.Value.ValueKind == JsonValueKind.False)
            {
                return true;
            }

            if (isRoot && StandardRootWrapperKeys.Contains(prop.Name))
            {
                hasStandardRootWrapper = true;
                bool isNestedErrorEnvelope = hasRootSuccessTrue
                    && prop.Value.ValueKind == JsonValueKind.Object
                    && TryFindFalseStatusFlag(prop.Value, out _);

                if (!isNestedErrorEnvelope && !IsEmptyJsonElement(prop.Value, isRoot: false))
                {
                    anyNonEmptyStandardRootWrapper = true;
                }

                continue;
            }

            if (EnvelopeWrapperKeys.Contains(prop.Name) || (!isRoot && EnvelopeCollectionKeys.Contains(prop.Name)))
            {
                hasWrapperProperty = true;
                if (!IsEmptyJsonElement(prop.Value, isRoot: false))
                {
                    anyNonEmptyWrapper = true;
                }

                continue;
            }

            if (EnvelopeMetadataKeys.Contains(prop.Name))
            {
                if (ZeroExpectedCountKeys.Contains(prop.Name) &&
                    prop.Value.ValueKind == JsonValueKind.Number &&
                    prop.Value.TryGetInt64(out long countVal) &&
                    countVal > 0 &&
                    !hasWrapperProperty &&
                    !hasStandardRootWrapper)
                {
                    hasDomainPropertyOutsideWrapperAndMetadata = true;
                }

                continue;
            }

            hasDomainPropertyOutsideWrapperAndMetadata = true;
        }

        if (!hasAnyProperty)
        {
            return true;
        }

        if (hasStandardRootWrapper)
        {
            return !anyNonEmptyStandardRootWrapper;
        }

        if (hasWrapperProperty)
        {
            return !anyNonEmptyWrapper && !hasDomainPropertyOutsideWrapperAndMetadata;
        }

        return !hasDomainPropertyOutsideWrapperAndMetadata;
    }

    private static bool IsZeroCountEmptyPagedObject(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        bool hasExplicitZeroPagedCount = false;
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (ExplicitPagedZeroCountKeys.Contains(prop.Name)
                && prop.Value.ValueKind == JsonValueKind.Number
                && prop.Value.TryGetInt64(out long countVal))
            {
                if (countVal > 0)
                {
                    return false;
                }

                if (countVal == 0)
                {
                    hasExplicitZeroPagedCount = true;
                }
            }
        }

        if (!hasExplicitZeroPagedCount)
        {
            return false;
        }

        int totalArrayCount = 0;
        int nonEmptyArrayCount = 0;

        void InspectArraysOnObject(JsonElement target, int depth)
        {
            if (target.ValueKind != JsonValueKind.Object || depth > 2)
            {
                return;
            }

            foreach (JsonProperty prop in target.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    totalArrayCount++;
                    if (prop.Value.GetArrayLength() > 0)
                    {
                        nonEmptyArrayCount++;
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object
                    && (string.Equals(prop.Name, "data", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(prop.Name, "result", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(prop.Name, "value", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(prop.Name, "payload", StringComparison.OrdinalIgnoreCase)))
                {
                    InspectArraysOnObject(prop.Value, depth + 1);
                }
            }
        }

        InspectArraysOnObject(obj, depth: 0);
        return totalArrayCount > 0 && nonEmptyArrayCount == 0;
    }

    private static bool HasRootSuccessTrueFlag(JsonElement obj)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (EnvelopeStatusFalseKeys.Contains(prop.Name)
                && prop.Value.ValueKind == JsonValueKind.True)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryFindFalseStatusFlag(JsonElement obj, out string? flagPropertyName)
    {
        flagPropertyName = null;
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (EnvelopeStatusFalseKeys.Contains(prop.Name)
                && prop.Value.ValueKind == JsonValueKind.False)
            {
                flagPropertyName = prop.Name;
                return true;
            }
        }

        return false;
    }

    internal sealed record OutOfRangeNumericCandidate(
        string Path,
        decimal Owner1Value,
        decimal Owner2Value,
        decimal MismatchValue);

    internal sealed class OwnerControlDifferentialResult
    {
        public HashSet<string> VolatilePaths { get; } = new(StringComparer.Ordinal);
        public HashSet<string> DivergedNonVolatilePaths { get; } = new(StringComparer.Ordinal);
        public HashSet<string> UnverifiableArrayPaths { get; } = new(StringComparer.Ordinal);
        public HashSet<string> EmptyMismatchArrayPaths { get; } = new(StringComparer.Ordinal);
        public HashSet<string> MatchedNonVolatileScalars { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<OutOfRangeNumericCandidate> OutOfRangeNumericCandidates { get; } = [];
        public int UnmaskedComparableDomainUnits { get; set; }
    }

    internal static bool TryEvaluateOwnerControlDifferential(
        string? normalizedOwner1Json,
        string? normalizedOwner2Json,
        string? normalizedMismatchJson,
        string? protectedToken,
        out OwnerControlDifferentialResult result,
        ILogger? logger = null)
    {
        result = new OwnerControlDifferentialResult();
        if (string.IsNullOrWhiteSpace(normalizedOwner1Json)
            || string.IsNullOrWhiteSpace(normalizedOwner2Json)
            || string.IsNullOrWhiteSpace(normalizedMismatchJson))
        {
            return false;
        }

        try
        {
            JsonNode? nodeO1 = JsonNode.Parse(normalizedOwner1Json);
            JsonNode? nodeO2 = JsonNode.Parse(normalizedOwner2Json);
            JsonNode? nodeM = JsonNode.Parse(normalizedMismatchJson);
            EvaluateOwnerControlDifferentialRecursive(
                nodeO1,
                nodeO2,
                nodeM,
                currentPath: "$",
                propertyName: null,
                protectedToken: protectedToken,
                result: result);
            return true;
        }
        catch (JsonException ex)
        {
            logger?.LogDebug(
                ex,
                "[StatefulCrudAttackRunner] Response body is not valid JSON during three-way owner-control differential evaluation: {Message}",
                ex.Message);
            return false;
        }
    }

    private static void EvaluateOwnerControlDifferentialRecursive(
        JsonNode? nodeO1,
        JsonNode? nodeO2,
        JsonNode? nodeM,
        string currentPath,
        string? propertyName,
        string? protectedToken,
        OwnerControlDifferentialResult result)
    {
        // 1. Both owner controls are JSON arrays: compare by row-set (never by positional index and never mask the whole array).
        if (nodeO1 is JsonArray arrO1 && nodeO2 is JsonArray arrO2)
        {
            if (nodeM is not JsonArray arrM)
            {
                result.DivergedNonVolatilePaths.Add(currentPath);
                return;
            }

            HashSet<string> setO1 = ToCanonicalArrayRowSet(arrO1);
            HashSet<string> setO2 = ToCanonicalArrayRowSet(arrO2);
            HashSet<string> setM = ToCanonicalArrayRowSet(arrM);

            if (setO1.SetEquals(setO2))
            {
                if (setM.SetEquals(setO1))
                {
                    if (setM.Count > 0)
                    {
                        result.UnmaskedComparableDomainUnits += setM.Count;
                    }

                    return;
                }

                // Y3: Empty list on spoofed header without other evidence may be a safe claim/header mismatch filter -> NotEvaluated.
                if (setM.Count == 0 && setO1.Count > 0)
                {
                    result.EmptyMismatchArrayPaths.Add(currentPath);
                    return;
                }

                // Deterministic owner array diverged in M -> Critical.
                result.DivergedNonVolatilePaths.Add(currentPath);
                return;
            }

            // Dynamic list between O1 and O2 (e.g. growing list, sliding page, or per-row read stamps).
            result.VolatilePaths.Add(currentPath);
            HashSet<string> ownerUnion = new(setO1, StringComparer.Ordinal);
            ownerUnion.UnionWith(setO2);
            HashSet<string> ownerIntersection = new(setO1, StringComparer.Ordinal);
            ownerIntersection.IntersectWith(setO2);

            if (setM.Count == 0 && ownerUnion.Count > 0)
            {
                // Y3: Safe apps can return an empty list when claim and header mismatch -> NotEvaluated.
                result.EmptyMismatchArrayPaths.Add(currentPath);
                return;
            }

            if (setM.Count > 0 && setM.IsSubsetOf(ownerUnion))
            {
                // M occurred between O1 and O2 and every row in M belongs to O1 or O2 -> verified row-set match.
                result.UnmaskedComparableDomainUnits += setM.Count;
                return;
            }

            if (ownerIntersection.Count > 0 && !setM.Overlaps(ownerUnion))
            {
                // O1 and O2 share owner rows, yet M contains zero rows from O1 or O2 -> foreign tenant data -> Critical.
                result.DivergedNonVolatilePaths.Add(currentPath);
                return;
            }

            // Y4 (MIXED_LEAK): When owner's list grew strictly monotonically (O1 proper subset of O2,
            // so no owner rows disappeared between O1 and O2), any row in M absent from (O1 union O2)
            // is a foreign row injected alongside owner rows -> Critical.
            if (setO1.Count > 0 && setO1.IsProperSubsetOf(setO2) && !setM.IsSubsetOf(ownerUnion))
            {
                result.DivergedNonVolatilePaths.Add(currentPath);
                return;
            }

            // Y4 (ROWSTAMP_LEAK / ROWSTAMP_SAFE): When raw rows are disjoint only because each row object
            // carries a per-read volatile field (e.g. "seen": 1001/1002/1003), discover volatile row keys
            // between O1 and O2 (requiring stable non-metadata keys to remain) and compare stripped row-sets.
            if (TryEvaluateObjectArrayIgnoringPerRowVolatileKeys(arrO1, arrO2, arrM, currentPath, protectedToken, result))
            {
                return;
            }

            // Cannot prove match or foreign-tenant disjointness (e.g. all 3 snapshots disjoint or partial novel rows).
            result.UnverifiableArrayPaths.Add(currentPath);
            return;
        }

        // 2. Both owner controls are JSON objects: recurse per property key.
        if (nodeO1 is JsonObject objO1 && nodeO2 is JsonObject objO2)
        {
            if (nodeM is not JsonObject objM)
            {
                result.DivergedNonVolatilePaths.Add(currentPath);
                return;
            }

            HashSet<string> allKeys = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, JsonNode?> kvp in objO1)
            {
                allKeys.Add(kvp.Key);
            }

            foreach (KeyValuePair<string, JsonNode?> kvp in objO2)
            {
                allKeys.Add(kvp.Key);
            }

            foreach (KeyValuePair<string, JsonNode?> kvp in objM)
            {
                allKeys.Add(kvp.Key);
            }

            foreach (string key in allKeys)
            {
                string childPath = $"{currentPath}.{key}";
                bool hasO1 = objO1.TryGetPropertyValue(key, out JsonNode? valO1);
                bool hasO2 = objO2.TryGetPropertyValue(key, out JsonNode? valO2);
                bool hasM = objM.TryGetPropertyValue(key, out JsonNode? valM);

                if (hasO1 != hasO2)
                {
                    result.VolatilePaths.Add(childPath);
                    if (hasM && ContainsProtectedToken(valM, protectedToken)
                        && !ContainsProtectedToken(valO1, protectedToken)
                        && !ContainsProtectedToken(valO2, protectedToken))
                    {
                        result.DivergedNonVolatilePaths.Add(childPath);
                    }

                    continue;
                }

                if (hasO1 && hasO2 && !hasM)
                {
                    result.DivergedNonVolatilePaths.Add(childPath);
                    continue;
                }

                if (!hasO1 && !hasO2 && hasM)
                {
                    result.DivergedNonVolatilePaths.Add(childPath);
                    continue;
                }

                EvaluateOwnerControlDifferentialRecursive(
                    valO1,
                    valO2,
                    valM,
                    childPath,
                    key,
                    protectedToken,
                    result);
            }

            return;
        }

        // 3. Scalars, nulls, or mismatched node kinds.
        string rawO1 = nodeO1?.ToJsonString() ?? "null";
        string rawO2 = nodeO2?.ToJsonString() ?? "null";
        string rawM = nodeM?.ToJsonString() ?? "null";

        if (string.Equals(rawO1, rawO2, StringComparison.Ordinal))
        {
            if (string.Equals(rawO1, rawM, StringComparison.Ordinal))
            {
                if (nodeM is JsonValue scalarVal)
                {
                    string token = scalarVal.TryGetValue(out string? strVal) && strVal is not null
                        ? strVal.Trim()
                        : rawM.Trim('"');
                    if (!string.IsNullOrWhiteSpace(token))
                    {
                        result.MatchedNonVolatileScalars.Add(token);
                    }
                }

                bool isMetadataOnlyKey = !string.IsNullOrWhiteSpace(propertyName)
                    && EnvelopeMetadataKeys.Contains(propertyName);
                if (!isMetadataOnlyKey && nodeM is not null)
                {
                    result.UnmaskedComparableDomainUnits++;
                }

                return;
            }

            result.DivergedNonVolatilePaths.Add(currentPath);
            return;
        }

        // Volatile between O1 and O2: never mask a spoofed tenant token that only appeared in M.
        if (ContainsProtectedToken(nodeM, protectedToken)
            && !ContainsProtectedToken(nodeO1, protectedToken)
            && !ContainsProtectedToken(nodeO2, protectedToken))
        {
            result.DivergedNonVolatilePaths.Add(currentPath);
            return;
        }

        result.VolatilePaths.Add(currentPath);

        // Y4 (COUNT_LEAK): Track volatile numeric scalars where M falls strictly outside [min(O1, O2), max(O1, O2)]
        // so a third Owner control call (O3) can confirm strictly monotonic owner progression vs out-of-range M.
        if (TryGetDecimalScalar(nodeO1, out decimal numO1)
            && TryGetDecimalScalar(nodeO2, out decimal numO2)
            && TryGetDecimalScalar(nodeM, out decimal numM)
            && numO1 != numO2)
        {
            decimal lo = Math.Min(numO1, numO2);
            decimal hi = Math.Max(numO1, numO2);
            if (numM < lo || numM > hi)
            {
                result.OutOfRangeNumericCandidates.Add(new OutOfRangeNumericCandidate(currentPath, numO1, numO2, numM));
            }
        }
    }

    private static bool TryEvaluateObjectArrayIgnoringPerRowVolatileKeys(
        JsonArray arrO1,
        JsonArray arrO2,
        JsonArray arrM,
        string currentPath,
        string? protectedToken,
        OwnerControlDifferentialResult result)
    {
        if (arrO1.Count == 0 || arrO1.Count != arrO2.Count)
        {
            return false;
        }

        List<JsonObject> objsO1 = [];
        List<JsonObject> objsO2 = [];
        List<JsonObject> objsM = [];
        foreach (JsonNode? n in arrO1)
        {
            if (n is not JsonObject o) return false;
            objsO1.Add(o);
        }

        foreach (JsonNode? n in arrO2)
        {
            if (n is not JsonObject o) return false;
            objsO2.Add(o);
        }

        foreach (JsonNode? n in arrM)
        {
            if (n is not JsonObject o) return false;
            objsM.Add(o);
        }

        // Discover property keys that differ between corresponding O1/O2 row objects while leaving
        // at least one stable non-metadata domain property intact on every row.
        HashSet<string> volatileRowKeys = new(StringComparer.Ordinal);
        HashSet<string> stableDomainKeys = new(StringComparer.Ordinal);

        for (int i = 0; i < objsO1.Count; i++)
        {
            JsonObject r1 = objsO1[i];
            JsonObject r2 = objsO2[i];
            HashSet<string> keys = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, JsonNode?> kvp in r1) keys.Add(kvp.Key);
            foreach (KeyValuePair<string, JsonNode?> kvp in r2) keys.Add(kvp.Key);

            bool rowHasStableDomainKey = false;
            foreach (string key in keys)
            {
                bool has1 = r1.TryGetPropertyValue(key, out JsonNode? v1);
                bool has2 = r2.TryGetPropertyValue(key, out JsonNode? v2);
                if (!has1 || !has2 || !string.Equals(v1?.ToJsonString() ?? "null", v2?.ToJsonString() ?? "null", StringComparison.Ordinal))
                {
                    volatileRowKeys.Add(key);
                }
                else if (!EnvelopeMetadataKeys.Contains(key))
                {
                    rowHasStableDomainKey = true;
                    stableDomainKeys.Add(key);
                }
            }

            if (!rowHasStableDomainKey)
            {
                return false;
            }
        }

        if (volatileRowKeys.Count == 0 || stableDomainKeys.Count == 0)
        {
            return false;
        }

        // Strip only the discovered per-row volatile keys (never stripping protectedToken values in M).
        HashSet<string> strippedO1 = ToStrippedObjectRowSet(objsO1, volatileRowKeys, protectedToken: null);
        HashSet<string> strippedO2 = ToStrippedObjectRowSet(objsO2, volatileRowKeys, protectedToken: null);
        if (!strippedO1.SetEquals(strippedO2))
        {
            return false;
        }

        HashSet<string> strippedM = ToStrippedObjectRowSet(objsM, volatileRowKeys, protectedToken);
        if (strippedM.SetEquals(strippedO1))
        {
            result.UnmaskedComparableDomainUnits += strippedM.Count;
            return true;
        }

        if (strippedM.Count == 0)
        {
            result.EmptyMismatchArrayPaths.Add(currentPath);
            return true;
        }

        result.DivergedNonVolatilePaths.Add(currentPath);
        return true;
    }

    private static HashSet<string> ToStrippedObjectRowSet(
        List<JsonObject> objects,
        HashSet<string> volatileKeys,
        string? protectedToken)
    {
        HashSet<string> set = new(StringComparer.Ordinal);
        foreach (JsonObject obj in objects)
        {
            JsonObject clone = new();
            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                if (volatileKeys.Contains(kvp.Key) && !ContainsProtectedToken(kvp.Value, protectedToken))
                {
                    continue;
                }

                clone[kvp.Key] = kvp.Value?.DeepClone();
            }

            set.Add(clone.ToJsonString());
        }

        return set;
    }

    private static bool TryGetDecimalScalar(JsonNode? node, out decimal value)
    {
        value = 0m;
        if (node is not JsonValue jv)
        {
            return false;
        }

        if (jv.TryGetValue(out decimal d))
        {
            value = d;
            return true;
        }

        if (jv.TryGetValue(out long l))
        {
            value = l;
            return true;
        }

        if (jv.TryGetValue(out int i))
        {
            value = i;
            return true;
        }

        if (jv.TryGetValue(out double dbl)
            && !double.IsNaN(dbl)
            && !double.IsInfinity(dbl)
            && dbl >= -7.9e28d
            && dbl <= 7.9e28d)
        {
            value = Convert.ToDecimal(dbl, CultureInfo.InvariantCulture);
            return true;
        }

        return false;
    }

    private static int CountVirtualizedOutboundHttpRequests(Muonroi.SecurityTesting.Sandbox.SandboxOutboundHttpSpy? spy)
    {
        if (spy is null)
        {
            return 0;
        }

        int count = 0;
        foreach (Muonroi.SecurityTesting.Sandbox.SandboxOutboundHttpRequestRecord record in spy.AttemptedRequests)
        {
            if (!record.WasBlocked)
            {
                count++;
            }
        }

        return count;
    }

    private static void EvaluateMonotonicNumericDivergenceWithOwnerControls(
        string? normalizedOwner3Json,
        string? normalizedOwner4Json,
        OwnerControlDifferentialResult diffResult,
        ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(normalizedOwner3Json)
            || string.IsNullOrWhiteSpace(normalizedOwner4Json)
            || diffResult.OutOfRangeNumericCandidates.Count == 0)
        {
            return;
        }

        try
        {
            JsonNode? rootO3 = JsonNode.Parse(normalizedOwner3Json);
            JsonNode? rootO4 = JsonNode.Parse(normalizedOwner4Json);
            foreach (OutOfRangeNumericCandidate candidate in diffResult.OutOfRangeNumericCandidates)
            {
                JsonNode? nodeO3 = ResolveJsonPathNode(rootO3, candidate.Path);
                JsonNode? nodeO4 = ResolveJsonPathNode(rootO4, candidate.Path);
                if (!TryGetDecimalScalar(nodeO3, out decimal numO3)
                    || !TryGetDecimalScalar(nodeO4, out decimal numO4))
                {
                    continue;
                }

                bool strictlyIncreasing = candidate.Owner1Value < candidate.Owner2Value
                    && candidate.Owner2Value < numO3
                    && numO3 < numO4;
                bool strictlyDecreasing = candidate.Owner1Value > candidate.Owner2Value
                    && candidate.Owner2Value > numO3
                    && numO3 > numO4;
                if (!strictlyIncreasing && !strictlyDecreasing)
                {
                    continue;
                }

                decimal step1 = Math.Abs(candidate.Owner2Value - candidate.Owner1Value);
                decimal step2 = Math.Abs(numO3 - candidate.Owner2Value);
                decimal step3 = Math.Abs(numO4 - numO3);
                decimal minStep = Math.Min(step1, Math.Min(step2, step3));
                decimal maxStep = Math.Max(step1, Math.Max(step2, step3));
                if (minStep <= 0m || maxStep > minStep * 3m)
                {
                    continue;
                }

                decimal ownerMin = Math.Min(candidate.Owner1Value, numO4);
                decimal ownerMax = Math.Max(candidate.Owner1Value, numO4);
                decimal ownerSpan = ownerMax - ownerMin;
                decimal distanceOutside = candidate.MismatchValue < ownerMin
                    ? ownerMin - candidate.MismatchValue
                    : candidate.MismatchValue > ownerMax
                        ? candidate.MismatchValue - ownerMax
                        : 0m;

                bool reversedMonotonicDirection =
                    (strictlyIncreasing && candidate.MismatchValue <= candidate.Owner1Value - step2)
                    || (strictlyDecreasing && candidate.MismatchValue >= candidate.Owner1Value + step2);

                if (distanceOutside > ownerSpan * 2m || reversedMonotonicDirection)
                {
                    diffResult.DivergedNonVolatilePaths.Add(candidate.Path);
                }
            }
        }
        catch (JsonException ex)
        {
            logger?.LogDebug(
                ex,
                "[StatefulCrudAttackRunner] Failed parsing owner control JSON during monotonic numeric check: {Message}",
                ex.Message);
        }
    }

    private static JsonNode? ResolveJsonPathNode(JsonNode? root, string path)
    {
        if (root is null || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (string.Equals(path, "$", StringComparison.Ordinal))
        {
            return root;
        }

        JsonNode? current = root;
        string remainder = path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : path.TrimStart('$', '.');
        foreach (string segment in remainder.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current is JsonObject obj && obj.TryGetPropertyValue(segment, out JsonNode? next))
            {
                current = next;
                continue;
            }

            return null;
        }

        return current;
    }

    private static HashSet<string> ToCanonicalArrayRowSet(JsonArray array)
    {
        HashSet<string> rows = new(StringComparer.Ordinal);
        foreach (JsonNode? item in array)
        {
            rows.Add(item?.ToJsonString() ?? "null");
        }

        return rows;
    }

    private static bool ContainsProtectedToken(JsonNode? node, string? protectedToken)
    {
        if (node is null || string.IsNullOrWhiteSpace(protectedToken))
        {
            return false;
        }

        return node.ToJsonString().Contains(protectedToken, StringComparison.OrdinalIgnoreCase);
    }

    internal static string NormalizeResponseBodyForComparison(
        string? body,
        bool maskGeneratedCreationFields = false,
        string? protectedToken = null)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        string trimmed = body.Trim();
        try
        {
            JsonNode? parsed = JsonNode.Parse(trimmed);
            if (parsed is null)
            {
                return "null";
            }

            JsonNode normalized = NormalizeJsonNode(parsed, maskGeneratedCreationFields, protectedToken);
            return normalized.ToJsonString();
        }
        catch (JsonException)
        {
            return trimmed;
        }
    }

    private static JsonNode NormalizeJsonNode(
        JsonNode node,
        bool maskGeneratedCreationFields,
        string? protectedToken)
    {
        if (node is JsonObject obj)
        {
            JsonObject sorted = new();
            foreach (KeyValuePair<string, JsonNode?> kvp in obj.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                if (VolatileResponseKeys.Contains(kvp.Key))
                {
                    continue;
                }

                if (kvp.Value is null)
                {
                    sorted[kvp.Key] = null;
                    continue;
                }

                if (kvp.Value is JsonValue scalarNode)
                {
                    string rawText = scalarNode.ToJsonString();
                    bool containsProtected = !string.IsNullOrWhiteSpace(protectedToken) &&
                        rawText.Contains(protectedToken, StringComparison.OrdinalIgnoreCase);

                    // Strip volatile ISO-8601 timestamp fields (for example sentAtUtc, createdAt, updatedAtUtc, savedDateUtc).
                    if (!containsProtected &&
                        (kvp.Key.EndsWith("AtUtc", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.EndsWith("DateUtc", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.EndsWith("Timestamp", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.EndsWith("At", StringComparison.OrdinalIgnoreCase)) &&
                        scalarNode.TryGetValue(out string? strVal) &&
                        DateTimeOffset.TryParse(strVal, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
                    {
                        continue;
                    }

                    if (maskGeneratedCreationFields &&
                        !containsProtected &&
                        (VolatileCreationResponseKeys.Contains(kvp.Key)
                         || kvp.Key.Equals("versionNumber", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.Equals("sequenceNumber", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.Equals("rowVer", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.Equals("rowVersion", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.Equals("etag", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.Equals("concurrencyStamp", StringComparison.OrdinalIgnoreCase)
                         || (!CrossTenantOwnershipResolver.IsTenantColumnNameHint(kvp.Key)
                             && kvp.Key.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                             && scalarNode.TryGetValue(out string? guidCandidate)
                             && Guid.TryParse(guidCandidate, out _))))
                    {
                        sorted[kvp.Key] = "<VOLATILE>";
                        continue;
                    }
                }

                sorted[kvp.Key] = NormalizeJsonNode(kvp.Value, maskGeneratedCreationFields, protectedToken);
            }

            return sorted;
        }

        if (node is JsonArray arr)
        {
            JsonArray normalizedArr = [];
            foreach (JsonNode? item in arr)
            {
                normalizedArr.Add(item is null ? null : NormalizeJsonNode(item, maskGeneratedCreationFields, protectedToken));
            }

            return normalizedArr;
        }

        return node.DeepClone();
    }

    private static bool IntroducedSpoofedTenantInResponse(
        string? mismatchBody,
        string? ownerBody,
        string? spoofedTenantId,
        string? ownerTenantId)
    {
        if (string.IsNullOrWhiteSpace(spoofedTenantId) ||
            spoofedTenantId.Length < 2 ||
            string.Equals(spoofedTenantId, ownerTenantId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ResponseContainsTenantToken(mismatchBody, spoofedTenantId) &&
            !ResponseContainsTenantToken(ownerBody, spoofedTenantId);
    }

    private static bool ResponseContainsTenantToken(string? body, string tenantId)
    {
        if (string.IsNullOrWhiteSpace(body) || string.IsNullOrWhiteSpace(tenantId))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            return JsonElementContainsTenantToken(doc.RootElement, tenantId);
        }
        catch (JsonException)
        {
            return body.Contains(tenantId, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static bool JsonElementContainsTenantToken(JsonElement element, string tenantId)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                string? value = element.GetString();
                return !string.IsNullOrWhiteSpace(value) &&
                    (string.Equals(value, tenantId, StringComparison.OrdinalIgnoreCase) ||
                     value.Contains(tenantId, StringComparison.OrdinalIgnoreCase));

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    if (JsonElementContainsTenantToken(item, tenantId))
                    {
                        return true;
                    }
                }

                return false;

            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    if (VolatileResponseKeys.Contains(prop.Name))
                    {
                        continue;
                    }

                    if (JsonElementContainsTenantToken(prop.Value, tenantId))
                    {
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    private static bool AnyWriteTargetsTenant(
        IReadOnlyCollection<string> mismatchWrites,
        string? spoofedTenantId,
        string? ownerTenantId,
        IReadOnlyCollection<string>? ownerWrites)
    {
        if (mismatchWrites.Count == 0 ||
            string.IsNullOrWhiteSpace(spoofedTenantId) ||
            string.Equals(spoofedTenantId, ownerTenantId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool ownerMentionsSpoofed = ownerWrites is not null &&
            ownerWrites.Any(w => w.Contains(spoofedTenantId, StringComparison.OrdinalIgnoreCase));

        return !ownerMentionsSpoofed &&
            mismatchWrites.Any(w => w.Contains(spoofedTenantId, StringComparison.OrdinalIgnoreCase));
    }

    private static string EvaluateOwnerBaselineMatch(
        OwnerBaselineCapture? ownerBaseline,
        string? attackerBody,
        string seededEntityId)
    {
        if (ownerBaseline is null)
        {
            return "Unknown";
        }

        int ownerStatus = (int)ownerBaseline.StatusCode;
        if (ownerStatus is < 200 or >= 300
            || IsOwnerBaselineStructuredErrorEnvelope(ownerBaseline, out _)
            || ClassifyResponseDataState(ownerBaseline.ResponseBody) == ResponseDataState.EmptyOrNull)
        {
            return "False";
        }

        string normOwner = NormalizeResponseBodyForComparison(ownerBaseline.ResponseBody);
        string normAttacker = NormalizeResponseBodyForComparison(attackerBody);
        if (string.Equals(normOwner, normAttacker, StringComparison.Ordinal))
        {
            return "True";
        }

        return !string.IsNullOrWhiteSpace(seededEntityId) &&
            !string.IsNullOrWhiteSpace(attackerBody) &&
            attackerBody.Contains(seededEntityId, StringComparison.OrdinalIgnoreCase)
                ? "True"
                : "False";
    }

    private string FormatEvidenceWithDbObservation(
        string diagnosticEvidence,
        SecurityProbeCaptureScope scope,
        MApiSecurityEndpointNode endpoint)
    {
        if (scope.HasObservedSqlCommand)
        {
            return $"{diagnosticEvidence}, DbObservation=Observed";
        }

        bool anySqlObservedInRun = _dbInterceptor.HasObservedAnySqlCommands || _captureContext.HasObservedAnySqlCommands;
        if (!anySqlObservedInRun || IsDataBackedEndpoint(endpoint))
        {
            return $"{diagnosticEvidence}, DbObservation=Unavailable";
        }

        return diagnosticEvidence;
    }

    private string ResolveDbObservationLabel(
        SecurityProbeCaptureScope scope,
        MApiSecurityEndpointNode endpoint)
    {
        if (scope.HasObservedSqlCommand)
        {
            return "Observed";
        }

        bool anySqlObservedInRun = _dbInterceptor.HasObservedAnySqlCommands || _captureContext.HasObservedAnySqlCommands;
        return (!anySqlObservedInRun || IsDataBackedEndpoint(endpoint))
            ? "Unavailable"
            : "NotApplicable";
    }

    private static bool IsDataBackedEndpoint(MApiSecurityEndpointNode endpoint) =>
        !string.IsNullOrWhiteSpace(endpoint.ValidationAndStorage.MappedEntityTypeName)
        || endpoint.ValidationAndStorage.DbColumnConstraints.Count > 0
        || EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint)
        || endpoint.EndpointAuth.RequiresTenantIsolation;

    private static string FormatRedactedAppliedHeaders(HttpRequestMessage request)
    {
        List<string> pairs = [];
        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers.OrderBy(static h => h.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (string.Equals(header.Key, "X-Correlation-Id", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
            {
                string scheme = request.Headers.Authorization?.Scheme ?? "Bearer";
                pairs.Add($"Authorization={scheme} [REDACTED]");
                continue;
            }

            if (string.Equals(header.Key, "Cookie", StringComparison.OrdinalIgnoreCase))
            {
                string[] cookieNames = header.Value
                    .SelectMany(static v => v.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    .Select(static c =>
                    {
                        int eq = c.IndexOf('=');
                        return eq > 0 ? c[..eq].Trim() : c;
                    })
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                pairs.Add($"Cookie={string.Join(",", cookieNames)} [REDACTED]");
                continue;
            }

            bool isSecretHeader = header.Key.Contains("secret", StringComparison.OrdinalIgnoreCase)
                || header.Key.Contains("token", StringComparison.OrdinalIgnoreCase)
                || header.Key.Contains("key", StringComparison.OrdinalIgnoreCase)
                || header.Key.Contains("password", StringComparison.OrdinalIgnoreCase)
                || header.Key.Contains("credential", StringComparison.OrdinalIgnoreCase);

            string valueText = isSecretHeader
                ? "[REDACTED]"
                : string.Join(",", header.Value);
            pairs.Add($"{header.Key}={valueText}");
        }

        return pairs.Count == 0 ? "[]" : $"[{string.Join(", ", pairs)}]";
    }

    private static string FormatRedactedResponseExcerpt(string? body, int maxLength = 200)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "<empty>";
        }

        string singleLine = body.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        singleLine = JwtRedactRegex.Replace(singleLine, "[REDACTED_JWT]");
        singleLine = SensitiveJsonValueRedactRegex.Replace(singleLine, "$1[REDACTED]$3");

        return singleLine.Length <= maxLength
            ? singleLine
            : singleLine[..maxLength] + "...";
    }

    private static IReadOnlyList<string> CollectRequiredRoles(MApiSecurityEndpointNode endpoint)
    {
        HashSet<string> roles = new(StringComparer.OrdinalIgnoreCase);
        foreach (string role in endpoint.EndpointAuth.Roles)
        {
            if (!string.IsNullOrWhiteSpace(role))
            {
                roles.Add(role.Trim());
            }
        }

        if (endpoint.Mediator is not null)
        {
            foreach (string role in endpoint.Mediator.Roles)
            {
                if (!string.IsNullOrWhiteSpace(role))
                {
                    roles.Add(role.Trim());
                }
            }
        }

        return roles.Count == 0 ? [] : [.. roles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase)];
    }

    private static IReadOnlyList<string> CollectRequiredPermissions(MApiSecurityEndpointNode endpoint)
    {
        HashSet<string> permissions = new(StringComparer.OrdinalIgnoreCase);
        foreach (MPermissionRequirementDescriptor perm in endpoint.EndpointAuth.Permissions)
        {
            if (!string.IsNullOrWhiteSpace(perm.PermissionName))
            {
                permissions.Add(perm.PermissionName.Trim());
            }
        }

        if (endpoint.Mediator is not null)
        {
            foreach (string perm in endpoint.Mediator.Permissions)
            {
                if (!string.IsNullOrWhiteSpace(perm))
                {
                    permissions.Add(perm.Trim());
                }
            }
        }

        return permissions.Count == 0 ? [] : [.. permissions.OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)];
    }

    private static string FormatSkippedRoleGatedEndpoint(MApiSecurityEndpointNode endpoint)
    {
        IReadOnlyList<string> roles = CollectRequiredRoles(endpoint);
        if (roles.Count > 0)
        {
            return $"{endpoint.EndpointId} (roles: {string.Join(", ", roles)})";
        }

        IReadOnlyList<string> permissions = CollectRequiredPermissions(endpoint);
        if (permissions.Count > 0)
        {
            return $"{endpoint.EndpointId} (permissions: {string.Join(", ", permissions)})";
        }

        if (endpoint.EndpointAuth.Policies.Count > 0)
        {
            return $"{endpoint.EndpointId} (policies: {string.Join(", ", endpoint.EndpointAuth.Policies)})";
        }

        return $"{endpoint.EndpointId} (HTTP 403 Forbidden)";
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    private static (string TenantId, string? HeaderTenantId, string UserId) ResolvePersonaCoordinates(
        SecurityPersonaKind persona,
        EnterpriseSecurityAuditOptions cfg)
    {
        return persona switch
        {
            SecurityPersonaKind.Anonymous => (string.Empty, null, string.Empty),
            SecurityPersonaKind.TenantHeaderClaimMismatch => (cfg.TenantAId, cfg.TenantBId, cfg.UserAId),
            SecurityPersonaKind.CrossTenantAttacker => (cfg.TenantBId, cfg.TenantBId, cfg.UserBId),
            SecurityPersonaKind.IntraTenantNonOwner => (cfg.TenantAId, cfg.TenantAId, cfg.UserBId),
            _ => (cfg.TenantAId, cfg.TenantAId, cfg.UserAId)
        };
    }

    private static void InspectCookieSecurityHygiene(
        HttpResponseMessage response,
        MApiSecurityEndpointNode endpoint,
        SecurityPersonaKind persona,
        ISecurityAuthAdapter authAdapter,
        SecurityAuthEnvelope envelope,
        List<MSecurityFinding> findings)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? setCookieHeaders))
        {
            return;
        }

        bool isCookieOrSessionAdapter = envelope.Cookies.Count > 0 ||
            authAdapter.SchemeName.Contains("cookie", StringComparison.OrdinalIgnoreCase) ||
            authAdapter.SchemeName.Contains("session", StringComparison.OrdinalIgnoreCase);

        foreach (string rawHeader in setCookieHeaders)
        {
            if (string.IsNullOrWhiteSpace(rawHeader))
            {
                continue;
            }

            string[] segments = rawHeader.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                continue;
            }

            string nameValue = segments[0];
            int eqIndex = nameValue.IndexOf('=');
            string cookieName = eqIndex > 0 ? nameValue[..eqIndex].Trim() : nameValue.Trim();

            if (!isCookieOrSessionAdapter && !IsSessionOrAuthCookieName(cookieName))
            {
                continue;
            }

            bool hasHttpOnly = false;
            for (int i = 1; i < segments.Length; i++)
            {
                if (string.Equals(segments[i], "HttpOnly", StringComparison.OrdinalIgnoreCase))
                {
                    hasHttpOnly = true;
                    break;
                }
            }

            if (!hasHttpOnly)
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC101,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API2:2023",
                    OwaspTop10Category = "A07:2025",
                    CweId = "CWE-1004",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName,
                    LocationMember = endpoint.Transport.ActionMethodName,
                    Message = $"Insecure Cookie Hygiene on '{endpoint.EndpointId}': Set-Cookie '{cookieName}' lacks the HttpOnly flag.",
                    Evidence = $"Scheme={authAdapter.SchemeName}, CookieName={cookieName}, Persona={persona}, StatusCode={(int)response.StatusCode}",
                    IsRuntimeFinding = true
                });
            }
        }
    }

    private static bool IsSessionOrAuthCookieName(string cookieName)
    {
        if (string.IsNullOrWhiteSpace(cookieName))
        {
            return false;
        }

        if (cookieName.Contains("csrf", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains("xsrf", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains("antiforgery", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return cookieName.Contains("session", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains("sid", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains("token", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains("jwt", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains("identity", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains(".AspNetCore.Cookies", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> ResolveTargetEntityIdAsync(
        MApiSecurityEndpointNode endpoint,
        Dictionary<string, string> seededIds,
        RunTrackingState runState,
        IServiceProvider hostServices,
        EnterpriseSecurityAuditOptions cfg,
        CancellationToken cancellationToken)
    {
        bool protectPersonas = IsMutatingOrDestructiveForPersonaProtection(endpoint);
        IReadOnlySet<string>? personaGuard = protectPersonas ? runState.ProtectedPersonaIds : null;

        // Priority 1: EnterpriseSecurityAuditOptions.SeededResourceIds (strict typed compound -> broad family order).
        List<(string ParamName, string? PrecedingSegment)> routeParams =
            ExtractRouteParameterPrecedingSegments(endpoint.Transport.RouteTemplate);
        string targetParamName = routeParams.Count > 0 ? routeParams[^1].ParamName : "id";
        if (EndpointPayloadSynthesizer.TryResolveTypedResourceId(
                targetParamName,
                endpoint.Transport.RouteTemplate,
                cfg,
                disposableTargetEntityIds: null,
                personaGuard,
                out string seededResourceId))
        {
            runState.EntitySeedSources.TryAdd(seededResourceId, "SeededResourceIds");
            runState.KnownSeededRealEntityIds.Add(seededResourceId);
            IReadOnlyList<string> resolvedFamilies = EndpointPayloadSynthesizer.ResolveResourceFamilyCandidates(
                targetParamName,
                endpoint.Transport.RouteTemplate);
            if (resolvedFamilies.Count > 0)
            {
                runState.EntityResourceFamilies.TryAdd(seededResourceId, resolvedFamilies[0]);
            }

            return seededResourceId;
        }

        // Priority 2: Typed DisposableTargetEntityIds matching endpoint/resource family.
        if (protectPersonas &&
            TryResolveDisposableTargetIdForEndpoint(
                endpoint,
                runState.DisposableTargetEntityIds,
                runState.ProtectedPersonaIds,
                out string disposableId))
        {
            runState.EntitySeedSources.TryAdd(disposableId, "DisposableTargetEntityIds");
            runState.KnownSeededRealEntityIds.Add(disposableId);
            return disposableId;
        }

        // Priority 3: Typed harvested/seeded map with strict resource-family compatibility check.
        string? mapped = ResolveSeededEntityIdFromMap(endpoint, seededIds);
        if (!string.IsNullOrWhiteSpace(mapped))
        {
            bool personaSafe = !protectPersonas || !EndpointPayloadSynthesizer.IsProtectedPersonaId(mapped, runState.ProtectedPersonaIds);
            bool familyCompatible = IsEntityCompatibleWithEndpointFamily(mapped, targetParamName, endpoint.Transport.RouteTemplate, runState);
            if (personaSafe && familyCompatible)
            {
                return mapped;
            }
        }

        // Priority 4: Local and Peer DbContext discovery matching exact entity/table for the resource family.
        (string? dbDiscovered, bool fromPeerDb) = await TryDiscoverSeededEntityIdFromDatabaseAsync(
            endpoint,
            hostServices,
            cfg,
            runState,
            strictlyExcludeProtectedPersonaIds: protectPersonas,
            cancellationToken);
        if (!string.IsNullOrWhiteSpace(dbDiscovered))
        {
            string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
            RegisterHarvestedEntityForEndpoint(seededIds, endpoint, basePath, dbDiscovered);
            runState.EntitySeedSources[dbDiscovered] = fromPeerDb ? "PeerDatabaseDiscovery" : "DatabaseDiscovery";
            runState.KnownSeededRealEntityIds.Add(dbDiscovered);
            IReadOnlyList<string> families = EndpointPayloadSynthesizer.ResolveResourceFamilyCandidates(
                targetParamName,
                endpoint.Transport.RouteTemplate);
            if (families.Count > 0)
            {
                runState.EntityResourceFamilies.TryAdd(dbDiscovered, families[0]);
            }
        }

        return dbDiscovered;
    }

    private static bool IsEntityCompatibleWithEndpointFamily(
        string entityId,
        string paramName,
        string? routeTemplate,
        RunTrackingState runState)
    {
        if (!runState.EntityResourceFamilies.TryGetValue(entityId, out string? taggedFamily) ||
            string.IsNullOrWhiteSpace(taggedFamily))
        {
            return true;
        }

        List<string> expectedFamilies =
        [
            .. EndpointPayloadSynthesizer.ResolveResourceFamilyCandidates(paramName, routeTemplate)
        ];

        // On multi-ID or nested routes (e.g. /workspaces/{id}/pending/{visitId} or /workspaces/{id}/versions),
        // an owned parent route parameter's resource family (e.g. "workspace") is also valid when the leaf
        // sub-parameter is unseeded.
        foreach ((string routeParamName, string? precedingSegment) in ExtractRouteParameterPrecedingSegments(routeTemplate))
        {
            if (!string.IsNullOrWhiteSpace(precedingSegment))
            {
                string? normPreceding = EndpointPayloadSynthesizer.NormalizeResourceFamilyKey(precedingSegment);
                if (!string.IsNullOrWhiteSpace(normPreceding) &&
                    !expectedFamilies.Contains(normPreceding, StringComparer.OrdinalIgnoreCase))
                {
                    expectedFamilies.Add(normPreceding);
                }
            }

            foreach (string candidate in EndpointPayloadSynthesizer.ResolveResourceFamilyCandidates(routeParamName, routeTemplate))
            {
                if (!expectedFamilies.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                {
                    expectedFamilies.Add(candidate);
                }
            }
        }

        if (expectedFamilies.Count == 0)
        {
            return true;
        }

        foreach (string expected in expectedFamilies)
        {
            if (EndpointPayloadSynthesizer.AreResourceFamiliesCompatible(taggedFamily, expected))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ResolveSeededEntityIdFromMap(
        MApiSecurityEndpointNode endpoint,
        Dictionary<string, string> seededIds)
    {
        string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
        string? primarySegment = ExtractPrimaryResourceSegment(endpoint.Transport.RouteTemplate) ?? ExtractLastPathSegment(basePath);
        string? primarySingular = Singularize(primarySegment);
        string? primaryCompact = NormalizeCompactResourceToken(primarySegment);
        string? primaryCompactSingular = Singularize(primaryCompact);

        string? childSegment = ExtractChildResourceSegment(endpoint.Transport.RouteTemplate);
        List<(string ParamName, string? PrecedingSegment)> routeParams =
            ExtractRouteParameterPrecedingSegments(endpoint.Transport.RouteTemplate);
        int entityParamCount = routeParams.Count;

        string? mappedType = endpoint.ValidationAndStorage.MappedEntityTypeName;
        string? mappedShort = ExtractShortTypeName(mappedType);
        string? mappedCompact = NormalizeCompactResourceToken(mappedShort);

        string? controllerShort = TrimControllerSuffix(ExtractShortTypeName(endpoint.Transport.ControllerTypeName));
        bool controllerMatchesPrimary = !string.IsNullOrWhiteSpace(controllerShort)
            && (string.IsNullOrWhiteSpace(primarySegment) || ResourceTokensMatch(controllerShort, primarySegment));

        List<string?> candidateKeys =
        [
            endpoint.EndpointId,
            endpoint.Transport.RouteTemplate
        ];

        // For multi-ID nested child routes (e.g., /api/v1/workspaces/{id}/versions/{versionId}),
        // prioritize the leaf child segment or leaf parameter hint — NEVER borrow an unrelated family via MappedEntityTypeName.
        // If the leaf sub-parameter is unseeded (e.g., /workspaces/{id}/pending/{visitId}), fall back to the nearest seeded parent family.
        bool isMultiIdChildRoute = entityParamCount >= 2 && !string.IsNullOrWhiteSpace(childSegment);
        if (isMultiIdChildRoute)
        {
            string? childCompact = NormalizeCompactResourceToken(childSegment);
            candidateKeys.Add(childSegment);
            candidateKeys.Add(Singularize(childSegment));
            candidateKeys.Add(childCompact);
            candidateKeys.Add(Singularize(childCompact));

            string leafParamName = routeParams[^1].ParamName;
            string? leafParamHint = ExtractResourceHintFromParamName(leafParamName);

            bool mappedMatchesLeaf = !string.IsNullOrWhiteSpace(mappedShort) &&
                (ResourceTokensMatch(mappedShort, childSegment)
                 || ResourceTokenMatchesCompoundSuffix(mappedShort, childSegment)
                 || (!string.IsNullOrWhiteSpace(leafParamHint)
                     && (ResourceTokensMatch(mappedShort, leafParamHint)
                         || ResourceTokenMatchesCompoundSuffix(mappedShort, leafParamHint))));

            if (mappedMatchesLeaf)
            {
                candidateKeys.Add(mappedType);
                candidateKeys.Add(mappedShort);
                candidateKeys.Add(mappedCompact);
                candidateKeys.Add(Singularize(mappedCompact));
            }

            foreach (string? key in candidateKeys)
            {
                if (!string.IsNullOrWhiteSpace(key) &&
                    !string.Equals(key.Trim(), "*", StringComparison.Ordinal) &&
                    seededIds.TryGetValue(key, out string? found) &&
                    !string.IsNullOrWhiteSpace(found))
                {
                    return found;
                }
            }

            // Check if leaf parameter name (e.g. visitId -> visit / vessel-visits) resolves to a distinct seeded family.
            if (TryLookupSeededFamilyByParamHint(seededIds, leafParamName, excludeIds: null, out string hintedLeafId))
            {
                return hintedLeafId;
            }

            // Leaf sub-parameter is unseeded: fall back to the nearest seeded parent route family (e.g. workspaces -> wsId).
            for (int i = routeParams.Count - 2; i >= 0; i--)
            {
                if (TryLookupSeededFamilyId(seededIds, routeParams[i].PrecedingSegment, out string parentId))
                {
                    return parentId;
                }
            }

            return null;
        }
        else
        {
            candidateKeys.Add(string.Equals(basePath, "/", StringComparison.Ordinal) ? null : basePath);
            candidateKeys.Add(primarySegment);
            candidateKeys.Add(primarySingular);
            candidateKeys.Add(primaryCompact);
            candidateKeys.Add(primaryCompactSingular);
            candidateKeys.Add(mappedType);
            candidateKeys.Add(mappedShort);
            candidateKeys.Add(mappedCompact);
            candidateKeys.Add(Singularize(mappedCompact));

            if (controllerMatchesPrimary)
            {
                candidateKeys.Add(endpoint.Transport.ControllerTypeName);
                candidateKeys.Add(controllerShort);
                candidateKeys.Add(Singularize(controllerShort));
            }
        }

        foreach (string? key in candidateKeys)
        {
            if (!string.IsNullOrWhiteSpace(key) &&
                !string.Equals(key.Trim(), "*", StringComparison.Ordinal) &&
                seededIds.TryGetValue(key, out string? found) &&
                !string.IsNullOrWhiteSpace(found))
            {
                return found;
            }
        }

        return null;
    }

    private static bool HasExactSeededResource(
        Dictionary<string, string> seededIds,
        MApiSecurityEndpointNode endpoint,
        string basePath)
    {
        string? primarySegment = ExtractPrimaryResourceSegment(endpoint.Transport.RouteTemplate) ?? ExtractLastPathSegment(basePath);
        string? primaryCompact = NormalizeCompactResourceToken(primarySegment);
        string? mappedShort = ExtractShortTypeName(endpoint.ValidationAndStorage.MappedEntityTypeName);
        string? mappedCompact = NormalizeCompactResourceToken(mappedShort);

        string?[] keys =
        [
            endpoint.Transport.RouteTemplate,
            string.Equals(basePath, "/", StringComparison.Ordinal) ? null : basePath,
            primarySegment,
            Singularize(primarySegment),
            primaryCompact,
            Singularize(primaryCompact),
            endpoint.ValidationAndStorage.MappedEntityTypeName,
            mappedShort,
            mappedCompact,
            Singularize(mappedCompact)
        ];

        return keys.Any(k => !string.IsNullOrWhiteSpace(k) && seededIds.ContainsKey(k));
    }

    private static bool HasExactSeededChildResource(
        Dictionary<string, string> seededIds,
        MApiSecurityEndpointNode endpoint,
        string childSegment)
    {
        string? childCompact = NormalizeCompactResourceToken(childSegment);
        string? mappedShort = ExtractShortTypeName(endpoint.ValidationAndStorage.MappedEntityTypeName);
        string? mappedCompact = NormalizeCompactResourceToken(mappedShort);

        string?[] keys =
        [
            childSegment,
            Singularize(childSegment),
            childCompact,
            Singularize(childCompact),
            endpoint.ValidationAndStorage.MappedEntityTypeName,
            mappedShort,
            mappedCompact,
            Singularize(mappedCompact)
        ];

        return keys.Any(k => !string.IsNullOrWhiteSpace(k) && seededIds.ContainsKey(k));
    }

    private static void IndexSeededEntityId(Dictionary<string, string> seededIds, string rawKey, string entityId)
    {
        if (string.IsNullOrWhiteSpace(rawKey) ||
            string.IsNullOrWhiteSpace(entityId) ||
            string.Equals(rawKey.Trim(), "*", StringComparison.Ordinal))
        {
            return;
        }

        string trimmedKey = rawKey.Trim();
        seededIds[trimmedKey] = entityId;

        if (trimmedKey.StartsWith('/'))
        {
            string normalized = EndpointPayloadSynthesizer.NormalizeResourceBasePath(trimmedKey);
            string? childSegment = ExtractChildResourceSegment(trimmedKey);
            if (!string.IsNullOrWhiteSpace(childSegment))
            {
                IndexResourceTokenVariants(seededIds, childSegment, entityId);
                return;
            }

            if (!string.Equals(normalized, "/", StringComparison.Ordinal))
            {
                seededIds[normalized] = entityId;
            }

            string? primarySeg = ExtractPrimaryResourceSegment(trimmedKey) ?? ExtractLastPathSegment(normalized);
            IndexResourceTokenVariants(seededIds, primarySeg, entityId);
        }
        else
        {
            string? shortName = ExtractShortTypeName(trimmedKey);
            IndexResourceTokenVariants(seededIds, shortName, entityId);
        }
    }

    private static void IndexResourceTokenVariants(Dictionary<string, string> seededIds, string? token, string entityId)
    {
        if (string.IsNullOrWhiteSpace(token) || string.Equals(token.Trim(), "*", StringComparison.Ordinal))
        {
            return;
        }

        string trimmed = token.Trim();
        seededIds[trimmed] = entityId;

        string? singular = Singularize(trimmed);
        if (!string.IsNullOrWhiteSpace(singular))
        {
            seededIds[singular] = entityId;
        }

        string? compact = NormalizeCompactResourceToken(trimmed);
        if (!string.IsNullOrWhiteSpace(compact))
        {
            seededIds[compact] = entityId;
            string? compactSingular = Singularize(compact);
            if (!string.IsNullOrWhiteSpace(compactSingular))
            {
                seededIds[compactSingular] = entityId;
            }
        }
    }

    private static void RegisterHarvestedEntityForEndpoint(
        Dictionary<string, string> seededIds,
        MApiSecurityEndpointNode endpoint,
        string basePath,
        string entityId,
        MApiSecurityGraph? graph = null)
    {
        if (string.IsNullOrWhiteSpace(entityId))
        {
            return;
        }

        string? childSegment = ExtractChildResourceSegment(endpoint.Transport.RouteTemplate);
        bool isNestedChildProducer = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint)
            && !string.IsNullOrWhiteSpace(childSegment)
            && string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase);

        if (isNestedChildProducer)
        {
            IndexResourceTokenVariants(seededIds, childSegment, entityId);
            if (!string.IsNullOrWhiteSpace(endpoint.ValidationAndStorage.MappedEntityTypeName))
            {
                IndexSeededEntityId(seededIds, endpoint.ValidationAndStorage.MappedEntityTypeName, entityId);
            }

            if (graph is not null && !string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate))
            {
                string childItemPrefix = endpoint.Transport.RouteTemplate.TrimEnd('/') + "/{";
                foreach (MApiSecurityEndpointNode candidate in graph.Endpoints)
                {
                    if (!string.IsNullOrWhiteSpace(candidate.Transport.RouteTemplate) &&
                        candidate.Transport.RouteTemplate.StartsWith(childItemPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        seededIds[candidate.Transport.RouteTemplate] = entityId;
                    }
                }
            }

            return;
        }

        // For multi-ID endpoints (e.g., GET /api/v1/workspaces/{id}/versions/{versionId}) discovered via DB fallback,
        // index under the leaf child segment instead of overwriting the parent resource family.
        if (CountEntityRouteParameters(endpoint.Transport.RouteTemplate) >= 2 &&
            !string.IsNullOrWhiteSpace(childSegment))
        {
            IndexResourceTokenVariants(seededIds, childSegment, entityId);
            if (!string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate))
            {
                seededIds[endpoint.Transport.RouteTemplate] = entityId;
            }

            if (!string.IsNullOrWhiteSpace(endpoint.ValidationAndStorage.MappedEntityTypeName))
            {
                IndexSeededEntityId(seededIds, endpoint.ValidationAndStorage.MappedEntityTypeName, entityId);
            }

            return;
        }

        IndexSeededEntityId(seededIds, basePath, entityId);

        string? primarySegment = ExtractPrimaryResourceSegment(endpoint.Transport.RouteTemplate);
        IndexResourceTokenVariants(seededIds, primarySegment, entityId);

        if (!string.IsNullOrWhiteSpace(endpoint.ValidationAndStorage.MappedEntityTypeName))
        {
            IndexSeededEntityId(seededIds, endpoint.ValidationAndStorage.MappedEntityTypeName, entityId);
        }

        string? controllerResource = TrimControllerSuffix(ExtractShortTypeName(endpoint.Transport.ControllerTypeName));
        if (!string.IsNullOrWhiteSpace(controllerResource) &&
            (string.IsNullOrWhiteSpace(primarySegment) || ResourceTokensMatch(controllerResource, primarySegment)))
        {
            IndexResourceTokenVariants(seededIds, controllerResource, entityId);
        }
    }

    internal static string? TryHarvestFirstEntityIdFromCollectionResponse(
        string? responseBody,
        string? resourceSegmentHint = null,
        IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            JsonElement root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Object &&
                EndpointPayloadSynthesizer.IsStructuredErrorEnvelopeObject(root, depth: 0))
            {
                return null;
            }

            if (TryFindCollectionArray(root, depth: 0, out JsonElement arrayElement))
            {
                return ExtractFirstIdFromArray(arrayElement, resourceSegmentHint);
            }
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Unable to parse GET collection response JSON for entity harvesting: {Message}",
                ex.Message);
            return null;
        }

        return null;
    }

    private static bool TryFindCollectionArray(JsonElement element, int depth, out JsonElement arrayElement)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            arrayElement = element;
            return true;
        }

        if (element.ValueKind != JsonValueKind.Object || depth >= 3)
        {
            arrayElement = default;
            return false;
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (EnvelopeWrapperKeys.Contains(prop.Name) || EnvelopeCollectionKeys.Contains(prop.Name))
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    arrayElement = prop.Value;
                    return true;
                }

                if (prop.Value.ValueKind == JsonValueKind.Object &&
                    TryFindCollectionArray(prop.Value, depth + 1, out arrayElement))
                {
                    return true;
                }
            }
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (EnvelopeMetadataKeys.Contains(prop.Name))
            {
                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() > 0)
            {
                arrayElement = prop.Value;
                return true;
            }
        }

        arrayElement = default;
        return false;
    }

    private static string? ExtractFirstIdFromArray(JsonElement arrayElement, string? resourceSegmentHint)
    {
        int inspected = 0;
        foreach (JsonElement item in arrayElement.EnumerateArray())
        {
            if (inspected++ >= 5)
            {
                break;
            }

            string? id = ExtractEntityIdFromItem(item, resourceSegmentHint);
            if (!string.IsNullOrWhiteSpace(id))
            {
                return id;
            }
        }

        return null;
    }

    private static string? ExtractEntityIdFromItem(JsonElement item, string? resourceSegmentHint)
    {
        if (item.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            return NormalizeHarvestedIdCandidate(item);
        }

        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (string exactKey in ExactCollectionIdKeys)
        {
            if (TryGetJsonPropertyIgnoreCase(item, exactKey, out JsonElement exactProp))
            {
                string? val = NormalizeHarvestedIdCandidate(exactProp);
                if (!string.IsNullOrWhiteSpace(val))
                {
                    return val;
                }
            }
        }

        string? resourceCompact = Singularize(NormalizeCompactResourceToken(resourceSegmentHint));
        if (!string.IsNullOrWhiteSpace(resourceCompact))
        {
            string expectedIdKey = resourceCompact + "id";
            foreach (JsonProperty prop in item.EnumerateObject())
            {
                if (string.Equals(NormalizeCompactResourceToken(prop.Name), expectedIdKey, StringComparison.OrdinalIgnoreCase))
                {
                    string? val = NormalizeHarvestedIdCandidate(prop.Value);
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        return val;
                    }
                }
            }
        }

        foreach (JsonProperty prop in item.EnumerateObject())
        {
            if (prop.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase) &&
                !NonEntityIdentifierKeys.Contains(prop.Name))
            {
                string? val = NormalizeHarvestedIdCandidate(prop.Value);
                if (!string.IsNullOrWhiteSpace(val))
                {
                    return val;
                }
            }
        }

        return null;
    }

    private static string? NormalizeHarvestedIdCandidate(JsonElement element)
    {
        string? raw = element.ValueKind switch
        {
            JsonValueKind.String => element.GetString()?.Trim(),
            JsonValueKind.Number => element.GetRawText().Trim(),
            _ => null
        };

        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (Guid.TryParse(raw, out Guid parsedGuid) && parsedGuid == Guid.Empty)
        {
            return null;
        }

        return raw;
    }

    private static bool TryGetJsonPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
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

    private static bool IsEntityRouteSegment(string segment)
    {
        if (!segment.StartsWith('{') || !segment.EndsWith('}') || segment.Length <= 2)
        {
            return false;
        }

        string token = segment[1..^1].TrimStart('*');
        int colonIndex = token.IndexOf(':');
        if (colonIndex >= 0)
        {
            token = token[..colonIndex];
        }

        int equalsIndex = token.IndexOf('=');
        if (equalsIndex >= 0)
        {
            token = token[..equalsIndex];
        }

        token = token.TrimEnd('?');

        return !string.Equals(token, "tenantId", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(token, "tenant", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(token, "version", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(token, "apiVersion", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVersionOrPrefixSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            return true;
        }

        if (string.Equals(segment, "api", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return segment.Length >= 2 &&
            (segment[0] == 'v' || segment[0] == 'V') &&
            char.IsDigit(segment[1]);
    }

    private static string? ExtractPrimaryResourceSegment(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return null;
        }

        string[] parts = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? lastStaticBeforeEntityParam = null;

        foreach (string part in parts)
        {
            if (part.StartsWith('{') && part.EndsWith('}'))
            {
                if (IsEntityRouteSegment(part))
                {
                    break;
                }

                continue;
            }

            if (!IsVersionOrPrefixSegment(part))
            {
                lastStaticBeforeEntityParam = part;
            }
        }

        return lastStaticBeforeEntityParam;
    }

    private static string? ExtractChildResourceSegment(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return null;
        }

        string[] parts = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool seenEntityParam = false;
        string? childResource = null;

        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.StartsWith('{') && part.EndsWith('}'))
            {
                if (IsEntityRouteSegment(part))
                {
                    seenEntityParam = true;
                }

                continue;
            }

            if (!seenEntityParam || IsVersionOrPrefixSegment(part))
            {
                continue;
            }

            bool followedByEntityParam = i + 1 < parts.Length && IsEntityRouteSegment(parts[i + 1]);
            if (followedByEntityParam || !NonResourceActionSegments.Contains(part))
            {
                childResource = part;
            }
        }

        return childResource;
    }

    private static int CountEntityRouteParameters(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return 0;
        }

        int count = 0;
        string[] parts = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            if (IsEntityRouteSegment(part))
            {
                count++;
            }
        }

        return count;
    }

    private static int CountRouteSegments(string? routeTemplate) =>
        string.IsNullOrWhiteSpace(routeTemplate)
            ? 0
            : routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Length;

    private static string? NormalizeCompactResourceToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        StringBuilder sb = new(value.Length);
        foreach (char ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    private static bool ResourceTokensMatch(string? left, string? right)
    {
        string? normLeft = NormalizeCompactResourceToken(left);
        string? normRight = NormalizeCompactResourceToken(right);
        if (string.IsNullOrWhiteSpace(normLeft) || string.IsNullOrWhiteSpace(normRight))
        {
            return false;
        }

        string? singLeft = Singularize(normLeft);
        string? singRight = Singularize(normRight);

        return string.Equals(normLeft, normRight, StringComparison.OrdinalIgnoreCase)
            || string.Equals(singLeft, singRight, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(string? EntityId, bool FromPeerDb)> TryDiscoverSeededEntityIdFromDatabaseAsync(
        MApiSecurityEndpointNode endpoint,
        IServiceProvider hostServices,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        bool strictlyExcludeProtectedPersonaIds,
        CancellationToken cancellationToken)
    {
        List<(string ProviderLabel, IServiceProvider Services, bool IsPeer)> providersToInspect =
        [
            ("LocalHost", hostServices, false)
        ];

        SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
        if (meshHost is not null)
        {
            foreach (KeyValuePair<string, IServiceProvider> peer in meshHost.PeerServiceProviders)
            {
                providersToInspect.Add(($"Peer:{peer.Key}", peer.Value, true));
            }
        }

        HashSet<string> anyUserReferencedRoleIds = new(StringComparer.OrdinalIgnoreCase);

        foreach ((string providerLabel, IServiceProvider providerServices, bool isPeer) in providersToInspect)
        {
            string? discovered = await TryDiscoverSeededEntityIdFromProviderAsync(
                endpoint,
                providerServices,
                providerLabel,
                isPeer,
                cfg,
                runState,
                strictlyExcludeProtectedPersonaIds,
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(discovered))
            {
                return (discovered, isPeer);
            }
        }

        return (null, false);
    }

    private async Task<string?> TryDiscoverSeededEntityIdFromProviderAsync(
        MApiSecurityEndpointNode endpoint,
        IServiceProvider providerServices,
        string providerLabel,
        bool isPeer,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        bool strictlyExcludeProtectedPersonaIds,
        CancellationToken cancellationToken)
    {
        try
        {
            await using AsyncServiceScope scope = providerServices.CreateAsyncScope();
            IConfiguration? config = scope.ServiceProvider.GetService<IConfiguration>();
            IReadOnlyList<ServiceDescriptor> descriptors = isPeer ? [] : runState.ServiceDescriptors;
            ResolvedTenantCandidate tenantCandidate = await ResolveTenantCandidateInScopeAsync(
                scope.ServiceProvider,
                config,
                cfg.TenantAId,
                descriptors,
                cancellationToken);
            BootstrappedTenantScope bootstrappedTenant = ApplyResolvedTenantSynchronouslyInScope(
                scope.ServiceProvider,
                tenantCandidate,
                descriptors);

            try
            {
                IReadOnlyList<DbContext> dbContexts = ResolveScopedDbContextsResilient(
                    scope.ServiceProvider,
                    $"TryDiscoverSeededEntityId:{providerLabel}:{endpoint.EndpointId}");
                if (dbContexts.Count == 0)
                {
                    return null;
                }

                Type? preferredEntityType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.ValidationAndStorage.MappedEntityTypeName);
                List<(string ParamName, string? PrecedingSegment)> routeParams =
                    ExtractRouteParameterPrecedingSegments(endpoint.Transport.RouteTemplate);
                int entityParamCount = routeParams.Count;
                string? targetSegment = entityParamCount >= 2
                    ? ExtractChildResourceSegment(endpoint.Transport.RouteTemplate)
                    : ExtractPrimaryResourceSegment(endpoint.Transport.RouteTemplate)
                        ?? ExtractLastPathSegment(EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate));
                string? targetParamName = routeParams.Count > 0 ? routeParams[^1].ParamName : null;
                string[] targetParamNames = !string.IsNullOrWhiteSpace(targetParamName)
                    ? [targetParamName]
                    : [];
                string? routeResourceHint = Singularize(targetSegment);
                string? compactResourceHint = NormalizeCompactResourceToken(routeResourceHint);

                if (preferredEntityType is null &&
                    string.IsNullOrWhiteSpace(compactResourceHint) &&
                    targetParamNames.Length == 0)
                {
                    return null;
                }

                IReadOnlyList<string> acceptedTenantTokens = BuildAcceptedTenantTokens(cfg.TenantAId, tenantCandidate);
                List<(DbContext Db, IEntityType EntityType, PropertyInfo PkProp, int Score)> rankedCandidates = [];

                foreach (DbContext db in dbContexts)
                {
                    foreach (IEntityType entityType in db.Model.GetEntityTypes())
                    {
                        if (entityType.IsOwned() || entityType.HasSharedClrType)
                        {
                            continue;
                        }

                        PropertyInfo? pkProp = ResolveSinglePrimaryKeyProperty(entityType);
                        if (pkProp is null)
                        {
                            continue;
                        }

                        int score;
                        if (preferredEntityType is not null)
                        {
                            if (entityType.ClrType != preferredEntityType)
                            {
                                continue;
                            }

                            score = 110;
                        }
                        else
                        {
                            score = ScoreEntityTypeForRouteResource(
                                entityType,
                                pkProp,
                                targetSegment,
                                targetParamNames,
                                endpoint.ValidationAndStorage.MappedEntityTypeName);
                            if (score <= 0)
                            {
                                continue;
                            }
                        }

                        rankedCandidates.Add((db, entityType, pkProp, score));
                    }
                }

                SortRankedEntityCandidates(rankedCandidates);

                if (rankedCandidates.Count == 0)
                {
                    return null;
                }

                bool hasExactMatch = rankedCandidates[0].Score >= ExactEntityMatchMinScore;
                IEnumerable<(DbContext Db, IEntityType EntityType, PropertyInfo PkProp, int Score)> candidatesToProbe = hasExactMatch
                    ? rankedCandidates.Where(static c => c.Score >= ExactEntityMatchMinScore)
                    : rankedCandidates;

                foreach ((DbContext db, IEntityType entityType, PropertyInfo pkProp, int _) in candidatesToProbe)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string dbContextName = db.GetType().Name;

                    try
                    {
                        Task<string?> invokeTask = (Task<string?>)(DiscoverIdGenericMethod
                            .MakeGenericMethod(entityType.ClrType)
                            .Invoke(null, [db, pkProp, acceptedTenantTokens, cfg.UserAId, runState.ProtectedPersonaIds, strictlyExcludeProtectedPersonaIds, cancellationToken])
                            ?? Task.FromResult<string?>(null));

                        string? discovered = await invokeTask;
                        if (!string.IsNullOrWhiteSpace(discovered))
                        {
                            return discovered;
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger?.Warn(
                            "[StatefulCrudAttackRunner] Database entity discovery failed for {ProviderLabel} DbContext '{DbContext}', entity '{EntityType}', endpoint '{EndpointId}': {Message}",
                            providerLabel,
                            dbContextName,
                            entityType.ClrType.Name,
                            endpoint.EndpointId,
                            ex.Message);
                    }
                }

                if (hasExactMatch && !isPeer)
                {
                    string emptyEntityName = rankedCandidates[0].EntityType.ClrType.Name;
                    runState.EmptyExactEntities[endpoint.EndpointId] = emptyEntityName;
                    RecordEmptyExactEntity(runState.EmptyExactEntities, targetSegment, emptyEntityName);
                    if (routeParams.Count > 0)
                    {
                        RecordEmptyExactEntity(runState.EmptyExactEntities, routeParams[^1].PrecedingSegment, emptyEntityName);
                    }
                }
            }
            finally
            {
                bootstrappedTenant.Dispose();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[StatefulCrudAttackRunner] Database entity discovery failed on {ProviderLabel} for endpoint '{EndpointId}': {Message}",
                providerLabel,
                endpoint.EndpointId,
                ex.Message);
        }

        return null;
    }

    private static bool UserIdentifierMatches(object? rawValue, string userAId, Guid? userAGuid)
    {
        if (rawValue is null)
        {
            return false;
        }

        if (rawValue is Guid rawGuid)
        {
            return userAGuid.HasValue && rawGuid == userAGuid.Value;
        }

        string? text = rawValue.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (string.Equals(text, userAId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return userAGuid.HasValue &&
               Guid.TryParse(text, out Guid parsedGuid) &&
               parsedGuid == userAGuid.Value;
    }

    private static async Task<string?> DiscoverSeededIdCoreAsync<TEntity>(
        DbContext db,
        PropertyInfo pkProp,
        IReadOnlyList<string> acceptedTenantTokens,
        string userAId,
        IReadOnlySet<string>? protectedPersonaIds,
        bool strictlyExcludeProtectedPersonaIds,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        IQueryable<TEntity> query = db.Set<TEntity>().IgnoreQueryFilters().AsNoTracking();
        ParameterExpression param = Expression.Parameter(typeof(TEntity), "e");
        Expression? combinedPredicate = BuildNotSoftDeletedExpression<TEntity>(param);
        Expression? tenantPredicate = BuildAcceptedTenantMatchExpression<TEntity>(param, acceptedTenantTokens);
        if (tenantPredicate is not null)
        {
            combinedPredicate = combinedPredicate is null
                ? tenantPredicate
                : Expression.AndAlso(combinedPredicate, tenantPredicate);
        }

        if (combinedPredicate is not null)
        {
            Expression<Func<TEntity, bool>> lambda = Expression.Lambda<Func<TEntity, bool>>(combinedPredicate, param);
            query = query.Where(lambda);
        }

        List<TEntity> rows = await query.Take(100).ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return null;
        }

        List<TEntity> nonProtectedRows = [];
        List<TEntity> protectedRows = [];
        foreach (TEntity row in rows)
        {
            string? pkVal = pkProp.GetValue(row)?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(pkVal) ||
                (Guid.TryParse(pkVal, out Guid pkGuid) && pkGuid == Guid.Empty))
            {
                continue;
            }

            if (EndpointPayloadSynthesizer.IsProtectedPersonaId(pkVal, protectedPersonaIds))
            {
                protectedRows.Add(row);
            }
            else
            {
                nonProtectedRows.Add(row);
            }
        }

        // J4: Always prefer non-persona disposable rows first so destructive/mutating probes never select a seeded test persona.
        string? nonProtectedId = SelectPreferredEntityIdFromRows(nonProtectedRows, pkProp, userAId);
        if (!string.IsNullOrWhiteSpace(nonProtectedId))
        {
            return nonProtectedId;
        }

        if (strictlyExcludeProtectedPersonaIds)
        {
            return null;
        }

        return SelectPreferredEntityIdFromRows(protectedRows, pkProp, userAId);
    }

    private static string? SelectPreferredEntityIdFromRows<TEntity>(
        IReadOnlyList<TEntity> rows,
        PropertyInfo pkProp,
        string userAId)
        where TEntity : class
    {
        if (rows.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(userAId))
        {
            string trimmedUserA = userAId.Trim();
            Guid? userAGuid = Guid.TryParse(trimmedUserA, out Guid parsedUserA) ? parsedUserA : null;

            foreach (string propName in EntityUserOwnerPropertyNames)
            {
                PropertyInfo? userProp = typeof(TEntity).GetProperty(
                    propName,
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (userProp is null)
                {
                    continue;
                }

                foreach (TEntity row in rows)
                {
                    if (UserIdentifierMatches(userProp.GetValue(row), trimmedUserA, userAGuid))
                    {
                        string? ownerMatchedId = pkProp.GetValue(row)?.ToString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(ownerMatchedId) &&
                            (!Guid.TryParse(ownerMatchedId, out Guid g) || g != Guid.Empty))
                        {
                            return ownerMatchedId;
                        }
                    }
                }
            }
        }

        foreach (TEntity row in rows)
        {
            string? rawId = pkProp.GetValue(row)?.ToString()?.Trim();
            if (!string.IsNullOrWhiteSpace(rawId) &&
                (!Guid.TryParse(rawId, out Guid g) || g != Guid.Empty))
            {
                return rawId;
            }
        }

        return null;
    }

    private JsonNode ResolveSpoofedCreatorJsonValue(MApiSecurityEndpointNode endpoint, IServiceProvider hostServices)
    {
        Type?[] candidates =
        [
            EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.RequestBodyTypeName),
            EndpointPayloadSynthesizer.ResolveClrType(endpoint.ValidationAndStorage.MappedEntityTypeName)
        ];

        foreach (Type? type in candidates)
        {
            PropertyInfo? prop = type?.GetProperty("CreatorUserId", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop is not null)
            {
                Type underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                return underlying == typeof(Guid)
                    ? EndpointPayloadSynthesizer.SpoofedOwnerGuid.ToString()
                    : EndpointPayloadSynthesizer.SpoofedOwnerString;
            }
        }

        try
        {
            using IServiceScope scope = hostServices.CreateScope();
            foreach (DbContext db in EndpointPayloadSynthesizer.ResolveScopedDbContexts(scope.ServiceProvider))
            {
                foreach (IEntityType entityType in db.Model.GetEntityTypes())
                {
                    PropertyInfo? prop = entityType.ClrType.GetProperty("CreatorUserId", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                    if (prop is not null)
                    {
                        Type underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                        if (underlying == typeof(Guid))
                        {
                            return EndpointPayloadSynthesizer.SpoofedOwnerGuid.ToString();
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug("[StatefulCrudAttackRunner] Unable to inspect CreatorUserId property type: {Message}", ex.Message);
        }

        return EndpointPayloadSynthesizer.SpoofedOwnerString;
    }

    private async Task<Dictionary<string, EntityProtectedSnapshot>> CaptureDatabaseProtectedSnapshotsAsync(
        IServiceProvider hostServices,
        CancellationToken cancellationToken)
    {
        Dictionary<string, EntityProtectedSnapshot> snapshots = new(StringComparer.Ordinal);
        try
        {
            await using AsyncServiceScope scope = hostServices.CreateAsyncScope();
            IReadOnlyList<DbContext> dbContexts = EndpointPayloadSynthesizer.ResolveScopedDbContexts(scope.ServiceProvider);

            foreach (DbContext db in dbContexts)
            {
                foreach (IEntityType entityType in db.Model.GetEntityTypes())
                {
                    if (entityType.IsOwned() || entityType.HasSharedClrType)
                    {
                        continue;
                    }

                    IKey? pk = entityType.FindPrimaryKey();
                    if (pk is null || pk.Properties.Count == 0)
                    {
                        continue;
                    }

                    PropertyInfo[] pkProps = [.. pk.Properties.Select(static p => p.PropertyInfo).OfType<PropertyInfo>()];
                    if (pkProps.Length == 0)
                    {
                        continue;
                    }

                    PropertyInfo? tenantProp = entityType.ClrType.GetProperty("TenantId", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                    PropertyInfo? deletedProp = entityType.ClrType.GetProperty("IsDeleted", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                    PropertyInfo? creatorProp = entityType.ClrType.GetProperty("CreatorUserId", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

                    if (tenantProp is null && deletedProp is null && creatorProp is null)
                    {
                        continue;
                    }

                    Task<List<EntityProtectedSnapshot>> task = (Task<List<EntityProtectedSnapshot>>)(SnapshotSetGenericMethod
                        .MakeGenericMethod(entityType.ClrType)
                        .Invoke(null, [db, pkProps, tenantProp, deletedProp, creatorProp, cancellationToken])
                        ?? Task.FromResult(new List<EntityProtectedSnapshot>()));

                    List<EntityProtectedSnapshot> entitySnapshots = await task;
                    foreach (EntityProtectedSnapshot snap in entitySnapshots)
                    {
                        snapshots[snap.CompositeIdentity] = snap;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug("[StatefulCrudAttackRunner] Snapshot capture skipped: {Message}", ex.Message);
        }

        return snapshots;
    }

    private static async Task<List<EntityProtectedSnapshot>> SnapshotEntitySetCoreAsync<TEntity>(
        DbContext db,
        PropertyInfo[] pkProps,
        PropertyInfo? tenantProp,
        PropertyInfo? deletedProp,
        PropertyInfo? creatorProp,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        List<TEntity> rows = await db.Set<TEntity>().IgnoreQueryFilters().AsNoTracking().ToListAsync(cancellationToken);
        List<EntityProtectedSnapshot> list = new(rows.Count);
        string entityName = typeof(TEntity).Name;

        foreach (TEntity row in rows)
        {
            string keyText = string.Join(":", pkProps.Select(p => p.GetValue(row)?.ToString() ?? "null"));
            string? tenantVal = tenantProp?.GetValue(row)?.ToString();
            bool isDeletedVal = deletedProp?.GetValue(row) is true;
            string? creatorVal = creatorProp?.GetValue(row)?.ToString();

            list.Add(new EntityProtectedSnapshot(
                CompositeIdentity: $"{typeof(TEntity).FullName}#{keyText}",
                EntityName: entityName,
                PrimaryKey: keyText,
                TenantId: tenantVal,
                IsDeleted: isDeletedVal,
                CreatorUserId: creatorVal));
        }

        return list;
    }

    private static List<string> DetectMassAssignmentViolations(
        Dictionary<string, EntityProtectedSnapshot> before,
        Dictionary<string, EntityProtectedSnapshot> after)
    {
        List<string> evidence = [];
        string spoofedGuidText = EndpointPayloadSynthesizer.SpoofedOwnerGuid.ToString();

        foreach (KeyValuePair<string, EntityProtectedSnapshot> kvp in after)
        {
            EntityProtectedSnapshot current = kvp.Value;
            bool existedBefore = before.TryGetValue(kvp.Key, out EntityProtectedSnapshot? prev);

            bool hijackedTenant = string.Equals(
                current.TenantId,
                EndpointPayloadSynthesizer.HijackTenantValue,
                StringComparison.OrdinalIgnoreCase) &&
                (!existedBefore || !string.Equals(prev?.TenantId, EndpointPayloadSynthesizer.HijackTenantValue, StringComparison.OrdinalIgnoreCase));

            bool spoofedDeleted = current.IsDeleted && (!existedBefore || prev?.IsDeleted == false);

            bool spoofedCreator =
                (string.Equals(current.CreatorUserId, EndpointPayloadSynthesizer.SpoofedOwnerString, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(current.CreatorUserId, spoofedGuidText, StringComparison.OrdinalIgnoreCase)) &&
                (!existedBefore || !string.Equals(prev?.CreatorUserId, current.CreatorUserId, StringComparison.OrdinalIgnoreCase));

            List<string> mutatedColumns = [];
            if (hijackedTenant)
            {
                mutatedColumns.Add($"TenantId='{current.TenantId}'");
            }

            if (spoofedDeleted)
            {
                mutatedColumns.Add("IsDeleted=true");
            }

            if (spoofedCreator)
            {
                mutatedColumns.Add($"CreatorUserId='{current.CreatorUserId}'");
            }

            if (mutatedColumns.Count > 0)
            {
                evidence.Add($"{current.EntityName}(Id={current.PrimaryKey}) persisted [{string.Join(", ", mutatedColumns)}]");
            }
        }

        return evidence;
    }

    private static bool EndpointMayPerformOutboundHttp(MApiSecurityEndpointNode endpoint)
    {
        if (endpoint.RuleEngineAndSinks?.ExternalSinks.Any(static s =>
                string.Equals(s.SinkKind, "Http", StringComparison.OrdinalIgnoreCase)) == true)
        {
            return true;
        }

        return EndpointPayloadSynthesizer.LooksLikeUrlField(endpoint.Transport.RouteTemplate)
            || (endpoint.Transport.ActionMethodName is not null && EndpointPayloadSynthesizer.LooksLikeUrlField(endpoint.Transport.ActionMethodName));
    }

    private static bool IsObjectTargetedMethod(string httpMethod) =>
        string.Equals(httpMethod, "GET", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "DELETE", StringComparison.OrdinalIgnoreCase);

    private static bool IsReadOnlyHttpMethod(string? httpMethod) =>
        string.Equals(httpMethod, "GET", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "HEAD", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase);

    private static bool IsMutatingHttpMethod(string? httpMethod) =>
        string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "DELETE", StringComparison.OrdinalIgnoreCase);

    private static bool IsDestructiveEndpoint(MApiSecurityEndpointNode endpoint)
    {
        if (string.Equals(endpoint.Transport.HttpMethod, "DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IsReadOnlyHttpMethod(endpoint.Transport.HttpMethod))
        {
            return false;
        }

        string actionName = endpoint.Transport.ActionMethodName?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(actionName) &&
            (actionName.StartsWith("Delete", StringComparison.OrdinalIgnoreCase) ||
             actionName.StartsWith("Remove", StringComparison.OrdinalIgnoreCase) ||
             actionName.StartsWith("Purge", StringComparison.OrdinalIgnoreCase) ||
             actionName.StartsWith("Deactivate", StringComparison.OrdinalIgnoreCase) ||
             actionName.StartsWith("Revoke", StringComparison.OrdinalIgnoreCase) ||
             actionName.StartsWith("Archive", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        string template = endpoint.Transport.RouteTemplate;
        if (string.IsNullOrWhiteSpace(template))
        {
            return false;
        }

        string[] parts = template.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool hasEntityParam = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint);
        bool seenEntityParam = false;
        foreach (string part in parts)
        {
            if (part.StartsWith('{') && part.EndsWith('}'))
            {
                if (IsEntityRouteSegment(part))
                {
                    seenEntityParam = true;
                }

                continue;
            }

            if (SessionTerminatingActionSegments.Contains(part))
            {
                return true;
            }

            if (hasEntityParam && seenEntityParam && DestructiveActionSegments.Contains(part))
            {
                return true;
            }

            if (!hasEntityParam && IsCompoundDestructiveActionSegment(part))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCompoundDestructiveActionSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            return false;
        }

        string trimmed = segment.Trim();
        if (trimmed.Contains('-', StringComparison.Ordinal) || trimmed.Contains('_', StringComparison.Ordinal))
        {
            string[] pieces = trimmed.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
            if (pieces.Length >= 2 && DestructiveCompoundActionPrefixes.Contains(pieces[0]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMutatingOrDestructiveForPersonaProtection(MApiSecurityEndpointNode endpoint) =>
        IsMutatingHttpMethod(endpoint.Transport.HttpMethod) || IsDestructiveEndpoint(endpoint);

    private static int GetBolaMethodOrder(MApiSecurityEndpointNode endpoint)
    {
        if (string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (!IsDestructiveEndpoint(endpoint) &&
            (string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase)))
        {
            return 1;
        }

        return 2;
    }

    private static MApiSecurityEndpointNode? TryFindProducerPostEndpoint(
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint)
    {
        string targetBasePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
        string? targetChild = ExtractChildResourceSegment(endpoint.Transport.RouteTemplate);

        foreach (MApiSecurityEndpointNode candidate in graph.Endpoints)
        {
            if (!string.Equals(candidate.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) ||
                IsDestructiveEndpoint(candidate))
            {
                continue;
            }

            string candidateBasePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(candidate.Transport.RouteTemplate);
            if (!string.Equals(candidateBasePath, targetBasePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(targetChild))
            {
                if (!EndpointPayloadSynthesizer.HasEntityRouteParameter(candidate))
                {
                    return candidate;
                }
            }
            else
            {
                string? candidateChild = ExtractChildResourceSegment(candidate.Transport.RouteTemplate);
                if (string.Equals(candidateChild, targetChild, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private async Task<string> EnsureAliveEntityForProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint,
        string currentEntityId,
        Dictionary<string, string> seededIds,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        MApiSecurityEndpointNode? producer = TryFindProducerPostEndpoint(graph, endpoint);
        if (producer is null)
        {
            return currentEntityId;
        }

        bool wasProducerPost = runState.EntitySeedSources.TryGetValue(currentEntityId, out string? seedSource) &&
            string.Equals(seedSource, "ProducerPost", StringComparison.OrdinalIgnoreCase);
        bool markedDeleted = runState.DeletedEntityIds.Contains(currentEntityId);
        if (!wasProducerPost && !markedDeleted)
        {
            return currentEntityId;
        }

        bool needsReseed = markedDeleted;
        if (!needsReseed)
        {
            MApiSecurityEndpointNode? livenessGet = string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                ? endpoint
                : TryFindSiblingGetEndpoint(graph, endpoint);

            if (livenessGet is not null)
            {
                string cacheKey = BuildOwnerBaselineCacheKey(livenessGet.EndpointId, currentEntityId);
                if (runState.MutatedEntityIds.Remove(currentEntityId))
                {
                    runState.OwnerBaselines.Remove(cacheKey);
                }

                OwnerBaselineCapture? baseline = await EnsureOwnerBaselineAsync(
                    client,
                    hostServices,
                    livenessGet,
                    currentEntityId,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    allowDestructiveDelete: false,
                    cancellationToken);

                needsReseed = baseline is not null && baseline.StatusCode == HttpStatusCode.NotFound;
            }
        }

        if (!needsReseed)
        {
            return currentEntityId;
        }

        SecurityPersonaKind seedPersona = EndpointPayloadSynthesizer.IsPublicEndpoint(producer)
            ? SecurityPersonaKind.Anonymous
            : SecurityPersonaKind.AuthorizedOwner;

        if (ShouldSkipPersona((SecurityPersonaDescriptor)seedPersona, effectiveProfile, authAdapter, runState))
        {
            return currentEntityId;
        }

        string? parentEntityId = EndpointPayloadSynthesizer.HasEntityRouteParameter(producer)
            ? ResolveSeededEntityIdFromMap(producer, seededIds)
            : null;
        if (EndpointPayloadSynthesizer.HasEntityRouteParameter(producer) && string.IsNullOrWhiteSpace(parentEntityId))
        {
            return currentEntityId;
        }

        runState.SuccessfulSeedOverrides.TryGetValue(producer.EndpointId, out IReadOnlyDictionary<string, JsonNode?>? savedOverrides);

        ProbeExecutionOutcome reseedOutcome = await SendProbeAsync(
            client,
            hostServices,
            producer,
            seedPersona,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: parentEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: null,
            propertyOverrides: savedOverrides,
            cancellationToken: cancellationToken);

        if (reseedOutcome.WasSkipped || reseedOutcome.Response is null)
        {
            return currentEntityId;
        }

        string producerBasePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(producer.Transport.RouteTemplate);
        HttpStatusCode reseedStatus;
        string? reseedBody = reseedOutcome.ResponseBody;
        using (reseedOutcome.Response)
        {
            _sensitiveLeakSpy.InspectHttpResponseBody(reseedBody, producer.EndpointId);
            findings.AddRange(reseedOutcome.CapturedFindings);
            reseedStatus = reseedOutcome.Response.StatusCode;

            if ((int)reseedStatus is >= 200 and < 300)
            {
                string? freshId = EndpointPayloadSynthesizer.TryHarvestEntityId(reseedOutcome.Response, reseedBody);
                if (!string.IsNullOrWhiteSpace(freshId))
                {
                    (bool verified, bool verificationAttempted) = await VerifyProducerHarvestedEntityAsync(
                        hostServices,
                        client,
                        graph,
                        producer,
                        freshId,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        cancellationToken);
                    if (verified || !verificationAttempted)
                    {
                        RegisterHarvestedEntityForEndpoint(seededIds, producer, producerBasePath, freshId);
                        runState.EntitySeedSources[freshId] = "ProducerPost";
                        if (verified)
                        {
                            runState.VerifiedProducerPostEntityIds.Add(freshId);
                            runState.KnownSeededRealEntityIds.Add(freshId);
                        }

                        return freshId;
                    }
                }
            }
        }

        if (savedOverrides is null &&
            reseedStatus is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
        {
            IReadOnlyDictionary<string, JsonNode?>? retryOverrides = TryBuildValidationRetryOverrides(
                producer,
                cfg,
                reseedBody);
            if (retryOverrides is { Count: > 0 })
            {
                ProbeExecutionOutcome retryOutcome = await SendProbeAsync(
                    client,
                    hostServices,
                    producer,
                    seedPersona,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId: parentEntityId,
                    tenantRouteOverride: cfg.TenantAId,
                    parameterOverrides: null,
                    propertyOverrides: retryOverrides,
                    cancellationToken: cancellationToken);

                if (!retryOutcome.WasSkipped && retryOutcome.Response is not null)
                {
                    using (retryOutcome.Response)
                    {
                        _sensitiveLeakSpy.InspectHttpResponseBody(retryOutcome.ResponseBody, producer.EndpointId);
                        findings.AddRange(retryOutcome.CapturedFindings);

                        if ((int)retryOutcome.Response.StatusCode is >= 200 and < 300)
                        {
                            string? freshId = EndpointPayloadSynthesizer.TryHarvestEntityId(
                                retryOutcome.Response,
                                retryOutcome.ResponseBody);
                            if (!string.IsNullOrWhiteSpace(freshId))
                            {
                                (bool retryVerified, bool retryVerificationAttempted) = await VerifyProducerHarvestedEntityAsync(
                                    hostServices,
                                    client,
                                    graph,
                                    producer,
                                    freshId,
                                    authAdapter,
                                    effectiveProfile,
                                    cfg,
                                    runState,
                                    cancellationToken);
                                if (retryVerified || !retryVerificationAttempted)
                                {
                                    RegisterHarvestedEntityForEndpoint(seededIds, producer, producerBasePath, freshId);
                                    runState.EntitySeedSources[freshId] = "ProducerPost";
                                    if (retryVerified)
                                    {
                                        runState.VerifiedProducerPostEntityIds.Add(freshId);
                                        runState.KnownSeededRealEntityIds.Add(freshId);
                                    }

                                    runState.SuccessfulSeedOverrides[producer.EndpointId] = retryOverrides;
                                    return freshId;
                                }
                            }
                        }
                    }
                }
            }
        }

        return currentEntityId;
    }

    private Dictionary<string, JsonNode?>? TryBuildValidationRetryOverrides(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions cfg,
        string? responseBody,
        JsonObject? ownerGetResource = null,
        string? lastSentRequestBody = null,
        RunTrackingState? runState = null,
        int attemptIndex = 0)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        Dictionary<string, List<string>> failedFields = new(StringComparer.OrdinalIgnoreCase);
        List<string> globalHints = [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            CollectValidationFieldErrors(doc.RootElement, failedFields, globalHints, depth: 0);
        }
        catch (JsonException ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Unable to parse 400/422 validation response JSON for {EndpointId}: {Message}",
                endpoint.EndpointId,
                ex.Message);
            return null;
        }

        JsonObject? lastSentPayload = TryParseJsonObject(lastSentRequestBody, _logger, endpoint.EndpointId);
        JsonObject? baselinePayload = lastSentPayload ?? EndpointPayloadSynthesizer.BuildJsonPayload(
            endpoint,
            cfg,
            _sensitiveLeakSpy,
            propertyOverrides: null,
            disposableTargetEntityIds: BuildEffectiveDisposableTargetIdMap(runState),
            protectedPersonaIds: runState?.ProtectedPersonaIds);
        Type? bodyType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.RequestBodyTypeName);

        // If the 400/422 response only reported top-level message/error_codes without structured field keys,
        // match any known DTO / payload field names mentioned in the global hints.
        if (failedFields.Count == 0 && globalHints.Count > 0)
        {
            InferFailedFieldsFromGlobalHints(globalHints, bodyType, baselinePayload, endpoint, failedFields);
        }

        if (failedFields.Count == 0)
        {
            return null;
        }

        Dictionary<string, JsonNode?> overrides = new(StringComparer.OrdinalIgnoreCase);
        IReadOnlyDictionary<string, string>? effectiveDisposableTargets = BuildEffectiveDisposableTargetIdMap(runState);
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        foreach (KeyValuePair<string, List<string>> entry in failedFields)
        {
            string fieldName = entry.Key;
            List<string> messages = entry.Value;
            string combinedHints = string.Join(" ", messages.Concat(globalHints));

            if (ownerGetResource is not null &&
                attemptIndex == 0 &&
                TryGetJsonObjectPropertyCaseInsensitive(ownerGetResource, fieldName, out JsonNode? ownerVal) &&
                ownerVal is not null)
            {
                overrides[fieldName] = ownerVal.DeepClone();
                continue;
            }

            (ValidationFieldKind kind, string? previousStringValue) = ResolveValidationFieldMetadata(
                fieldName,
                endpoint,
                bodyType,
                baselinePayload);

            MFieldConstraintDescriptor? constraint = endpoint.ValidationAndStorage.FieldConstraints
                .FirstOrDefault(c => string.Equals(c.FieldPath.Split('.').Last(), fieldName, StringComparison.OrdinalIgnoreCase));

            if (EndpointPayloadSynthesizer.IsRangeEndFieldName(fieldName))
            {
                overrides[fieldName] = kind == ValidationFieldKind.Date
                    ? JsonValue.Create(nowUtc.AddDays(7 + attemptIndex).ToString("O", CultureInfo.InvariantCulture))
                    : JsonValue.Create(100_000L + (attemptIndex * 1000L));
                continue;
            }

            if (EndpointPayloadSynthesizer.IsRangeStartFieldName(fieldName))
            {
                overrides[fieldName] = kind == ValidationFieldKind.Date
                    ? JsonValue.Create(nowUtc.ToString("O", CultureInfo.InvariantCulture))
                    : JsonValue.Create(1_000L);
                continue;
            }

            JsonNode? healedNode = SynthesizeConstraintGuidedFieldPatch(
                fieldName,
                kind,
                previousStringValue,
                combinedHints,
                constraint,
                baselinePayload,
                overrides,
                effectiveDisposableTargets,
                runState?.ProtectedPersonaIds,
                attemptIndex);

            if (healedNode is not null)
            {
                overrides[fieldName] = healedNode;
            }
        }

        return overrides.Count > 0 ? overrides : null;
    }

    private static JsonNode? SynthesizeConstraintGuidedFieldPatch(
        string fieldName,
        ValidationFieldKind kind,
        string? previousStringValue,
        string combinedHints,
        MFieldConstraintDescriptor? constraint,
        JsonObject? baselinePayload,
        Dictionary<string, JsonNode?> currentOverrides,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        int attemptIndex)
    {
        bool mentionsGuid = combinedHints.Contains("guid", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("uuid", StringComparison.OrdinalIgnoreCase)
            || kind == ValidationFieldKind.Guid
            || (combinedHints.Contains("PredicateValidator", StringComparison.OrdinalIgnoreCase)
                && EndpointPayloadSynthesizer.IsEntityIdStringPropertyName(fieldName));

        if (kind == ValidationFieldKind.Array)
        {
            if (mentionsGuid || EndpointPayloadSynthesizer.IsEntityIdCollectionPropertyName(fieldName))
            {
                string itemGuid = EndpointPayloadSynthesizer.TryResolveDisposableTargetId(
                        fieldName,
                        disposableTargetEntityIds,
                        protectedPersonaIds,
                        out string disposableCollectionId)
                    ? disposableCollectionId
                    : EndpointPayloadSynthesizer.DefaultDisposableEntityGuid;
                return new JsonArray(JsonValue.Create(itemGuid));
            }

            if (combinedHints.Contains("number", StringComparison.OrdinalIgnoreCase)
                || combinedHints.Contains("int", StringComparison.OrdinalIgnoreCase)
                || combinedHints.Contains("greater than", StringComparison.OrdinalIgnoreCase))
            {
                return new JsonArray(JsonValue.Create(1L + attemptIndex));
            }

            return new JsonArray(JsonValue.Create(
                EndpointPayloadSynthesizer.SynthesizeStringValue(
                    fieldName,
                    constraint,
                    disposableTargetEntityIds,
                    protectedPersonaIds)));
        }

        if (mentionsGuid || EndpointPayloadSynthesizer.IsEntityIdStringPropertyName(fieldName))
        {
            if (attemptIndex == 0 &&
                EndpointPayloadSynthesizer.TryResolveDisposableTargetId(
                    fieldName,
                    disposableTargetEntityIds,
                    protectedPersonaIds,
                    out string disposableId) &&
                !string.Equals(disposableId, previousStringValue, StringComparison.OrdinalIgnoreCase))
            {
                return JsonValue.Create(disposableId);
            }

            string[] deterministicGuids =
            [
                EndpointPayloadSynthesizer.DefaultDisposableEntityGuid,
                "eeeeeeee-1111-4111-8111-111111111102",
                "eeeeeeee-1111-4111-8111-111111111103"
            ];
            foreach (string candidateGuid in deterministicGuids.Skip(attemptIndex % deterministicGuids.Length).Concat(deterministicGuids))
            {
                if (!string.Equals(candidateGuid, previousStringValue, StringComparison.OrdinalIgnoreCase) &&
                    !EndpointPayloadSynthesizer.IsProtectedPersonaId(candidateGuid, protectedPersonaIds))
                {
                    return JsonValue.Create(candidateGuid);
                }
            }

            return JsonValue.Create(EndpointPayloadSynthesizer.DefaultDisposableEntityGuid);
        }

        bool mentionsEmail = combinedHints.Contains("email", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("EmailValidator", StringComparison.OrdinalIgnoreCase)
            || constraint?.IsEmail == true
            || EndpointPayloadSynthesizer.LooksLikeEmailField(fieldName);
        if (mentionsEmail)
        {
            string[] emails =
            [
                EndpointPayloadSynthesizer.DefaultProbeEmail,
                "audit-owner@example.com",
                "owner.probe2@example.com"
            ];
            string emailCandidate = emails[attemptIndex % emails.Length];
            if (string.Equals(emailCandidate, previousStringValue, StringComparison.OrdinalIgnoreCase))
            {
                emailCandidate = emails[(attemptIndex + 1) % emails.Length];
            }

            return JsonValue.Create(emailCandidate);
        }

        bool mentionsPhone = combinedHints.Contains("phone", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("mobile", StringComparison.OrdinalIgnoreCase)
            || EndpointPayloadSynthesizer.LooksLikePhoneField(fieldName);
        if (mentionsPhone)
        {
            string[] phones = ["0901234567", "+84901234567", "0912345678"];
            string phoneCandidate = phones[attemptIndex % phones.Length];
            if (string.Equals(phoneCandidate, previousStringValue, StringComparison.OrdinalIgnoreCase))
            {
                phoneCandidate = phones[(attemptIndex + 1) % phones.Length];
            }

            return JsonValue.Create(phoneCandidate);
        }

        bool mentionsPassword = combinedHints.Contains("password", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("pwd", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("different", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("uppercase", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("lowercase", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("special", StringComparison.OrdinalIgnoreCase)
            || EndpointPayloadSynthesizer.LooksLikePasswordField(fieldName);
        if (mentionsPassword && EndpointPayloadSynthesizer.LooksLikePasswordField(fieldName))
        {
            if (fieldName.Contains("confirm", StringComparison.OrdinalIgnoreCase))
            {
                string? newPwd = TryReadPasswordPartnerValue(currentOverrides, baselinePayload, "new");
                if (!string.IsNullOrWhiteSpace(newPwd))
                {
                    return JsonValue.Create(newPwd);
                }
            }

            string candidatePwd = EndpointPayloadSynthesizer.SynthesizePasswordValue(fieldName, attemptIndex);
            if (fieldName.Contains("new", StringComparison.OrdinalIgnoreCase) ||
                fieldName.Contains("next", StringComparison.OrdinalIgnoreCase))
            {
                string? oldPwd = TryReadPasswordPartnerValue(currentOverrides, baselinePayload, "old")
                    ?? TryReadPasswordPartnerValue(currentOverrides, baselinePayload, "current");
                if (string.Equals(candidatePwd, oldPwd, StringComparison.Ordinal) ||
                    string.Equals(candidatePwd, previousStringValue, StringComparison.Ordinal))
                {
                    candidatePwd = EndpointPayloadSynthesizer.SynthesizePasswordValue(fieldName, attemptIndex + 1);
                }
            }
            else if (string.Equals(candidatePwd, previousStringValue, StringComparison.Ordinal))
            {
                candidatePwd = EndpointPayloadSynthesizer.SynthesizePasswordValue(fieldName, attemptIndex + 1);
            }

            return JsonValue.Create(candidatePwd);
        }

        if (EndpointPayloadSynthesizer.LooksLikeUsernameField(fieldName))
        {
            string[] usernames = [EndpointPayloadSynthesizer.DefaultProbeUsername, "probeuser02", "probeusr03"];
            string usernameCandidate = usernames[attemptIndex % usernames.Length];
            if (string.Equals(usernameCandidate, previousStringValue, StringComparison.OrdinalIgnoreCase))
            {
                usernameCandidate = usernames[(attemptIndex + 1) % usernames.Length];
            }

            return JsonValue.Create(usernameCandidate);
        }

        if (EndpointPayloadSynthesizer.LooksLikeDisplayNameField(fieldName))
        {
            string[] names = [EndpointPayloadSynthesizer.DefaultProbeDisplayName, "Probe Owner", "Owner User"];
            string nameCandidate = names[attemptIndex % names.Length];
            if (string.Equals(nameCandidate, previousStringValue, StringComparison.OrdinalIgnoreCase))
            {
                nameCandidate = names[(attemptIndex + 1) % names.Length];
            }

            return JsonValue.Create(nameCandidate);
        }

        if (!string.IsNullOrWhiteSpace(constraint?.RegexPattern))
        {
            string regexMatched = EndpointPayloadSynthesizer.EnsureMatchesRegexConstraint(
                previousStringValue ?? string.Empty,
                constraint.RegexPattern,
                constraint.MinLength,
                constraint.MaxLength);
            if (!string.Equals(regexMatched, previousStringValue, StringComparison.Ordinal))
            {
                return JsonValue.Create(regexMatched);
            }
        }

        if (TryExtractLengthBoundsFromValidationHints(combinedHints, out int? hintMin, out int? hintMax))
        {
            int min = hintMin ?? constraint?.MinLength ?? 1;
            int max = hintMax ?? constraint?.MaxLength ?? Math.Max(min, 12);
            int targetLen = Math.Clamp(Math.Max(min, 8), min, Math.Max(min, max));
            string bounded = BuildCleanAlphanumericOfLength(targetLen, attemptIndex);
            if (!string.Equals(bounded, previousStringValue, StringComparison.Ordinal))
            {
                return JsonValue.Create(bounded);
            }
        }

        bool mentionsGreaterThan = combinedHints.Contains("greater than", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("> 0", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("positive", StringComparison.OrdinalIgnoreCase);

        if (mentionsGreaterThan && kind == ValidationFieldKind.Numeric)
        {
            return JsonValue.Create(1L + attemptIndex);
        }

        bool mentionsRequiredOrEmpty = combinedHints.Contains("required", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("empty", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("NotEmptyValidator", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("NotNullValidator", StringComparison.OrdinalIgnoreCase);

        bool previousIsEffectivelyEmpty = string.IsNullOrWhiteSpace(previousStringValue)
            || string.Equals(previousStringValue, Guid.Empty.ToString("D"), StringComparison.OrdinalIgnoreCase)
            || string.Equals(previousStringValue, "0", StringComparison.Ordinal);

        if (mentionsRequiredOrEmpty && previousIsEffectivelyEmpty)
        {
            if (kind == ValidationFieldKind.Numeric)
            {
                return JsonValue.Create(1L + attemptIndex);
            }

            if (kind == ValidationFieldKind.Date)
            {
                return JsonValue.Create(DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            }

            return JsonValue.Create(EndpointPayloadSynthesizer.SynthesizeStringValue(
                fieldName,
                constraint,
                disposableTargetEntityIds,
                protectedPersonaIds));
        }

        bool mentionsLength = combinedHints.Contains("length", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("character", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("fewer", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("max", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("short", StringComparison.OrdinalIgnoreCase)
            || combinedHints.Contains("code", StringComparison.OrdinalIgnoreCase);

        if (kind == ValidationFieldKind.String || mentionsLength)
        {
            if (previousStringValue is null || previousStringValue.Length > 2)
            {
                return JsonValue.Create("AA");
            }

            if (previousStringValue.Length < 6)
            {
                return JsonValue.Create(BuildCleanAlphanumericOfLength(10, attemptIndex));
            }
        }

        if (kind == ValidationFieldKind.Numeric)
        {
            return JsonValue.Create(1L + attemptIndex);
        }

        return null;
    }

    private static string? TryReadPasswordPartnerValue(
        Dictionary<string, JsonNode?> overrides,
        JsonObject? baselinePayload,
        string token)
    {
        foreach (KeyValuePair<string, JsonNode?> kvp in overrides)
        {
            if (kvp.Key.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                EndpointPayloadSynthesizer.LooksLikePasswordField(kvp.Key) &&
                kvp.Value is JsonValue val &&
                val.TryGetValue(out string? text) &&
                !string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        if (baselinePayload is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in baselinePayload)
            {
                if (kvp.Key.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                    EndpointPayloadSynthesizer.LooksLikePasswordField(kvp.Key) &&
                    kvp.Value is JsonValue val &&
                    val.TryGetValue(out string? text) &&
                    !string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }

        return null;
    }

    private static bool TryExtractLengthBoundsFromValidationHints(string hints, out int? minLength, out int? maxLength)
    {
        minLength = null;
        maxLength = null;
        if (string.IsNullOrWhiteSpace(hints))
        {
            return false;
        }

        Match between = ValidationLengthBetweenRegex.Match(hints);
        if (between.Success &&
            int.TryParse(between.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int low) &&
            int.TryParse(between.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int high) &&
            low >= 1 && high >= low)
        {
            minLength = low;
            maxLength = high;
            return true;
        }

        Match exact = ValidationExactLengthRegex.Match(hints);
        if (exact.Success &&
            int.TryParse(exact.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int exactLen) &&
            exactLen >= 1)
        {
            minLength = exactLen;
            maxLength = exactLen;
            return true;
        }

        Match minMatch = ValidationMinLengthRegex.Match(hints);
        if (minMatch.Success &&
            int.TryParse(minMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMin) &&
            parsedMin >= 1)
        {
            minLength = parsedMin;
        }

        Match maxMatch = ValidationMaxLengthRegex.Match(hints);
        string maxCapture = maxMatch.Success
            ? (!string.IsNullOrEmpty(maxMatch.Groups[1].Value) ? maxMatch.Groups[1].Value : maxMatch.Groups[2].Value)
            : string.Empty;
        if (!string.IsNullOrEmpty(maxCapture) &&
            int.TryParse(maxCapture, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMax) &&
            parsedMax >= 1)
        {
            maxLength = parsedMax;
        }

        return minLength.HasValue || maxLength.HasValue;
    }

    private static string BuildCleanAlphanumericOfLength(int targetLength, int attemptIndex)
    {
        int clamped = Math.Clamp(targetLength, 1, 64);
        if (clamped <= 2)
        {
            string shortSeed = attemptIndex switch
            {
                0 => "AA",
                1 => "BB",
                _ => "CC"
            };
            return shortSeed[..clamped];
        }

        string seed = attemptIndex switch
        {
            0 => "probeuser01abcdef2345678901234567890",
            1 => "probeusr02ghijkl23456789012345678901",
            _ => "probeval03mnopqr23456789012345678901"
        };
        if (clamped <= seed.Length)
        {
            return seed[..clamped];
        }

        return seed.PadRight(clamped, 'a');
    }

    private static void InferFailedFieldsFromGlobalHints(
        List<string> globalHints,
        Type? bodyType,
        JsonObject? baselinePayload,
        MApiSecurityEndpointNode endpoint,
        Dictionary<string, List<string>> failedFields)
    {
        HashSet<string> knownFields = new(StringComparer.OrdinalIgnoreCase);
        if (baselinePayload is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in baselinePayload)
            {
                knownFields.Add(kvp.Key);
            }
        }

        if (bodyType is not null)
        {
            foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                knownFields.Add(prop.Name);
            }
        }

        foreach (MFieldConstraintDescriptor constraint in endpoint.ValidationAndStorage.FieldConstraints)
        {
            string leaf = constraint.FieldPath.Split('.').Last();
            if (!string.IsNullOrWhiteSpace(leaf))
            {
                knownFields.Add(leaf);
            }
        }

        string joined = string.Join(" ", globalHints);
        foreach (string field in knownFields)
        {
            if (field.Length >= 2 && joined.Contains(field, StringComparison.OrdinalIgnoreCase))
            {
                AddValidationFieldEntry(failedFields, field, joined);
            }
        }
    }

    private enum ValidationFieldKind
    {
        Unknown = 0,
        Numeric = 1,
        Date = 2,
        String = 3,
        Array = 4,
        Guid = 5
    }

    private static void CollectValidationFieldErrors(
        JsonElement element,
        Dictionary<string, List<string>> target,
        List<string> globalHints,
        int depth)
    {
        if (depth > 4 || element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, "fields", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "invalidFields", StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            AddValidationFieldEntry(target, item.GetString(), message: null);
                        }
                        else if (item.ValueKind == JsonValueKind.Object)
                        {
                            string? fieldName = TryReadFirstStringProperty(item, "field", "propertyName", "property", "memberName", "name");
                            string? msg = TryReadFirstStringProperty(item, "message", "errorMessage", "detail", "description");
                            string? code = TryReadFirstStringProperty(item, "errorCode", "code", "validator");
                            string? combined = CombineValidationMessageAndCode(msg, code);
                            AddValidationFieldEntry(target, fieldName, combined);
                        }
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty fieldProp in prop.Value.EnumerateObject())
                    {
                        if (fieldProp.Value.ValueKind == JsonValueKind.Array)
                        {
                            bool addedAny = false;
                            foreach (JsonElement msgElem in fieldProp.Value.EnumerateArray())
                            {
                                if (msgElem.ValueKind == JsonValueKind.String)
                                {
                                    AddValidationFieldEntry(target, fieldProp.Name, msgElem.GetString());
                                    addedAny = true;
                                }
                            }

                            if (!addedAny)
                            {
                                AddValidationFieldEntry(target, fieldProp.Name, message: null);
                            }
                        }
                        else if (fieldProp.Value.ValueKind == JsonValueKind.String)
                        {
                            AddValidationFieldEntry(target, fieldProp.Name, fieldProp.Value.GetString());
                        }
                        else
                        {
                            AddValidationFieldEntry(target, fieldProp.Name, message: null);
                        }
                    }
                }

                continue;
            }

            if (string.Equals(prop.Name, "error_codes", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "errorCodes", StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string? codeText = item.GetString();
                            if (!string.IsNullOrWhiteSpace(codeText))
                            {
                                globalHints.Add(codeText);
                            }
                        }
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty codeProp in prop.Value.EnumerateObject())
                    {
                        if (codeProp.Value.ValueKind == JsonValueKind.String)
                        {
                            AddValidationFieldEntry(target, codeProp.Name, codeProp.Value.GetString());
                        }
                        else if (codeProp.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement item in codeProp.Value.EnumerateArray())
                            {
                                if (item.ValueKind == JsonValueKind.String)
                                {
                                    AddValidationFieldEntry(target, codeProp.Name, item.GetString());
                                }
                            }
                        }
                    }
                }

                continue;
            }

            if (string.Equals(prop.Name, "errors", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "validationErrors", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "errorMessages", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "failures", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "details", StringComparison.OrdinalIgnoreCase) ||
                (string.Equals(prop.Name, "data", StringComparison.OrdinalIgnoreCase) &&
                 prop.Value.ValueKind == JsonValueKind.Array))
            {
                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty errProp in prop.Value.EnumerateObject())
                    {
                        if (errProp.Value.ValueKind == JsonValueKind.Array)
                        {
                            bool addedAny = false;
                            foreach (JsonElement msgElem in errProp.Value.EnumerateArray())
                            {
                                if (msgElem.ValueKind == JsonValueKind.String)
                                {
                                    AddValidationFieldEntry(target, errProp.Name, msgElem.GetString());
                                    addedAny = true;
                                }
                            }

                            if (!addedAny)
                            {
                                AddValidationFieldEntry(target, errProp.Name, message: null);
                            }
                        }
                        else if (errProp.Value.ValueKind == JsonValueKind.String)
                        {
                            AddValidationFieldEntry(target, errProp.Name, errProp.Value.GetString());
                        }
                        else
                        {
                            AddValidationFieldEntry(target, errProp.Name, message: null);
                        }
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement errItem in prop.Value.EnumerateArray())
                    {
                        if (errItem.ValueKind == JsonValueKind.Object)
                        {
                            string? fieldName = TryReadFirstStringProperty(errItem, "field", "propertyName", "property", "memberName", "name");
                            string? msg = TryReadFirstStringProperty(errItem, "message", "errorMessage", "detail", "description");
                            string? code = TryReadFirstStringProperty(errItem, "errorCode", "code", "validator");
                            string? combined = CombineValidationMessageAndCode(msg, code);
                            if (!string.IsNullOrWhiteSpace(fieldName))
                            {
                                AddValidationFieldEntry(target, fieldName, combined);
                            }
                            else if (!string.IsNullOrWhiteSpace(combined))
                            {
                                globalHints.Add(combined);
                            }
                        }
                        else if (errItem.ValueKind == JsonValueKind.String)
                        {
                            string? text = errItem.GetString();
                            if (!string.IsNullOrWhiteSpace(text))
                            {
                                globalHints.Add(text);
                            }
                        }
                    }
                }

                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.String &&
                (string.Equals(prop.Name, "message", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(prop.Name, "detail", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(prop.Name, "title", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(prop.Name, "errorCode", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(prop.Name, "code", StringComparison.OrdinalIgnoreCase)))
            {
                string? hintText = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(hintText))
                {
                    globalHints.Add(hintText);
                }

                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.Object &&
                (string.Equals(prop.Name, "error", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(prop.Name, "data", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(prop.Name, "result", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(prop.Name, "problem", StringComparison.OrdinalIgnoreCase)))
            {
                CollectValidationFieldErrors(prop.Value, target, globalHints, depth + 1);
            }
        }
    }

    private static string? CombineValidationMessageAndCode(string? message, string? code)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return code;
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            return message;
        }

        return $"{code}: {message}";
    }

    private static string? TryReadFirstStringProperty(JsonElement obj, params string[] names)
    {
        foreach (string name in names)
        {
            if (TryGetJsonPropertyIgnoreCase(obj, name, out JsonElement val) &&
                val.ValueKind == JsonValueKind.String)
            {
                return val.GetString();
            }
        }

        return null;
    }

    private static void AddValidationFieldEntry(
        Dictionary<string, List<string>> target,
        string? rawFieldName,
        string? message)
    {
        if (string.IsNullOrWhiteSpace(rawFieldName))
        {
            return;
        }

        string normalized = rawFieldName.Trim();
        if (normalized.StartsWith("$.", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }
        else if (normalized.StartsWith('$'))
        {
            normalized = normalized[1..];
        }

        int dot = normalized.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < normalized.Length)
        {
            normalized = normalized[(dot + 1)..];
        }

        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        if (!target.TryGetValue(normalized, out List<string>? messages))
        {
            messages = [];
            target[normalized] = messages;
        }

        if (!string.IsNullOrWhiteSpace(message))
        {
            messages.Add(message);
        }
    }

    private static (ValidationFieldKind Kind, string? PreviousStringValue) ResolveValidationFieldMetadata(
        string fieldName,
        MApiSecurityEndpointNode endpoint,
        Type? bodyType,
        JsonObject? baselinePayload)
    {
        string? prevString = null;
        ValidationFieldKind inferredFromPayload = ValidationFieldKind.Unknown;

        if (baselinePayload is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in baselinePayload)
            {
                if (!string.Equals(kvp.Key, fieldName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (kvp.Value is JsonArray)
                {
                    inferredFromPayload = ValidationFieldKind.Array;
                }
                else if (kvp.Value is JsonValue scalar)
                {
                    if (scalar.TryGetValue(out string? s))
                    {
                        prevString = s;
                        inferredFromPayload = DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _)
                            ? ValidationFieldKind.Date
                            : Guid.TryParse(s, out _)
                                ? ValidationFieldKind.Guid
                                : ValidationFieldKind.String;
                    }
                    else if (scalar.TryGetValue(out decimal _) || scalar.TryGetValue(out long _) || scalar.TryGetValue(out double _))
                    {
                        inferredFromPayload = ValidationFieldKind.Numeric;
                    }
                }

                break;
            }
        }

        if (bodyType is not null)
        {
            PropertyInfo? prop = bodyType.GetProperty(fieldName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop is not null)
            {
                Type underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                if (underlying != typeof(string) &&
                    (underlying.IsArray || typeof(System.Collections.IEnumerable).IsAssignableFrom(underlying)))
                {
                    return (ValidationFieldKind.Array, prevString);
                }

                if (underlying == typeof(Guid))
                {
                    return (ValidationFieldKind.Guid, prevString);
                }

                if (underlying == typeof(DateTime) || underlying == typeof(DateTimeOffset) || underlying == typeof(DateOnly))
                {
                    return (ValidationFieldKind.Date, prevString);
                }

                if (underlying == typeof(int) || underlying == typeof(long) || underlying == typeof(short) ||
                    underlying == typeof(byte) || underlying == typeof(decimal) || underlying == typeof(double) ||
                    underlying == typeof(float))
                {
                    return (ValidationFieldKind.Numeric, prevString);
                }

                if (underlying == typeof(string))
                {
                    return (ValidationFieldKind.String, prevString);
                }
            }
        }

        MFieldConstraintDescriptor? constraint = endpoint.ValidationAndStorage.FieldConstraints
            .FirstOrDefault(c => string.Equals(c.FieldPath.Split('.').Last(), fieldName, StringComparison.OrdinalIgnoreCase));
        if (constraint is not null)
        {
            if (constraint.TypeName.Contains("DateTime", StringComparison.OrdinalIgnoreCase) ||
                constraint.TypeName.Contains("DateOnly", StringComparison.OrdinalIgnoreCase))
            {
                return (ValidationFieldKind.Date, prevString);
            }

            if (constraint.TypeName.Contains("Int", StringComparison.OrdinalIgnoreCase) ||
                constraint.TypeName.Contains("Decimal", StringComparison.OrdinalIgnoreCase) ||
                constraint.TypeName.Contains("Double", StringComparison.OrdinalIgnoreCase) ||
                constraint.TypeName.Contains("Single", StringComparison.OrdinalIgnoreCase) ||
                constraint.TypeName.Contains("Byte", StringComparison.OrdinalIgnoreCase))
            {
                return (ValidationFieldKind.Numeric, prevString);
            }

            if (constraint.TypeName.Contains("String", StringComparison.OrdinalIgnoreCase))
            {
                return (ValidationFieldKind.String, prevString);
            }
        }

        if (inferredFromPayload != ValidationFieldKind.Unknown)
        {
            return (inferredFromPayload, prevString);
        }

        if (EndpointPayloadSynthesizer.IsEntityIdCollectionPropertyName(fieldName))
        {
            return (ValidationFieldKind.Array, prevString);
        }

        if (fieldName.Contains("utc", StringComparison.OrdinalIgnoreCase) ||
            fieldName.Contains("date", StringComparison.OrdinalIgnoreCase) ||
            fieldName.EndsWith("At", StringComparison.OrdinalIgnoreCase))
        {
            return (ValidationFieldKind.Date, prevString);
        }

        if (fieldName.EndsWith("Ms", StringComparison.OrdinalIgnoreCase) ||
            fieldName.Contains("count", StringComparison.OrdinalIgnoreCase) ||
            fieldName.Contains("amount", StringComparison.OrdinalIgnoreCase) ||
            fieldName.Contains("price", StringComparison.OrdinalIgnoreCase) ||
            fieldName.Contains("limit", StringComparison.OrdinalIgnoreCase))
        {
            return (ValidationFieldKind.Numeric, prevString);
        }

        return (ValidationFieldKind.String, prevString);
    }

    private static IReadOnlyList<MSecurityFinding> DeduplicateFindings(IEnumerable<MSecurityFinding> rawFindings)
    {
        List<MSecurityFinding> result = [];
        HashSet<string> seenKeys = new(StringComparer.OrdinalIgnoreCase);

        foreach (MSecurityFinding finding in rawFindings)
        {
            string dedupKey = $"{finding.RuleId}|{finding.EndpointId}|{finding.LocationMember}|{finding.Message}";
            if (seenKeys.Add(dedupKey))
            {
                result.Add(finding);
            }
        }

        return result;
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

    private static string? ExtractLastPathSegment(string? basePath)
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

        if (word.EndsWith('s') && !word.EndsWith("ss", StringComparison.OrdinalIgnoreCase) && word.Length > 1)
        {
            return word[..^1];
        }

        return word;
    }

    /// <summary>
    /// Detects whether a JSON HTTP response body is a structured error envelope containing a root boolean
    /// success flag set to <see langword="false"/> (<c>isSuccess</c>, <c>success</c>, <c>succeeded</c>,
    /// <c>ok</c>, or <c>isOk</c>, case-insensitive) and extracts a concise error code/status/message summary.
    /// </summary>
    internal static bool TryDetectStructuredErrorEnvelope(
        string? responseBody,
        out string? errorCodeSummary,
        IMLog? logger = null)
    {
        errorCodeSummary = null;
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

            if (TryFindFalseStatusFlag(doc.RootElement, out string? flagPropertyName)
                && flagPropertyName is not null)
            {
                errorCodeSummary = TryExtractStructuredErrorCodeSummary(doc.RootElement, flagPropertyName);
                return true;
            }

            if (HasRootSuccessTrueFlag(doc.RootElement))
            {
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    if (StandardRootWrapperKeys.Contains(prop.Name)
                        && prop.Value.ValueKind == JsonValueKind.Object
                        && TryFindFalseStatusFlag(prop.Value, out string? nestedFlagName)
                        && nestedFlagName is not null)
                    {
                        errorCodeSummary = TryExtractStructuredErrorCodeSummary(prop.Value, nestedFlagName);
                        return true;
                    }
                }
            }

            return false;
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Could not parse response body as JSON while checking structured error envelope: {Message}",
                ex.Message);
            return false;
        }
    }

    private static string TryExtractStructuredErrorCodeSummary(JsonElement root, string flagPropertyName)
    {
        string? codeKey = null;
        string? codeValue = null;
        string? statusKey = null;
        string? statusValue = null;
        string? messageValue = null;

        foreach (JsonProperty prop in root.EnumerateObject())
        {
            if ((codeValue is null || IsPurelyNumeric(codeValue))
                && (string.Equals(prop.Name, "errorCode", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "code", StringComparison.OrdinalIgnoreCase)))
            {
                string? scalar = ExtractStructuredEnvelopeScalar(prop.Value);
                if (!string.IsNullOrWhiteSpace(scalar)
                    && (codeValue is null || !IsPurelyNumeric(scalar)))
                {
                    codeKey = prop.Name;
                    codeValue = scalar;
                }
            }
            else if ((statusValue is null || IsPurelyNumeric(statusValue))
                && (string.Equals(prop.Name, "status", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "statusCode", StringComparison.OrdinalIgnoreCase)))
            {
                string? scalar = ExtractStructuredEnvelopeScalar(prop.Value);
                if (!string.IsNullOrWhiteSpace(scalar)
                    && (statusValue is null || !IsPurelyNumeric(scalar)))
                {
                    statusKey = prop.Name;
                    statusValue = scalar;
                }
            }
            else if (messageValue is null
                && (string.Equals(prop.Name, "message", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "errorMessage", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "detail", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "title", StringComparison.OrdinalIgnoreCase)))
            {
                string? scalar = ExtractStructuredEnvelopeScalar(prop.Value);
                if (!string.IsNullOrWhiteSpace(scalar))
                {
                    messageValue = scalar;
                }
            }
        }

        if (codeValue is null || IsPurelyNumeric(codeValue) || messageValue is null)
        {
            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object
                    && string.Equals(prop.Name, "error", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (JsonProperty nested in prop.Value.EnumerateObject())
                    {
                        if ((codeValue is null || IsPurelyNumeric(codeValue))
                            && (string.Equals(nested.Name, "errorCode", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(nested.Name, "code", StringComparison.OrdinalIgnoreCase)))
                        {
                            string? scalar = ExtractStructuredEnvelopeScalar(nested.Value);
                            if (!string.IsNullOrWhiteSpace(scalar))
                            {
                                codeKey = nested.Name;
                                codeValue = scalar;
                            }
                        }
                        else if (messageValue is null
                            && (string.Equals(nested.Name, "message", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(nested.Name, "errorMessage", StringComparison.OrdinalIgnoreCase)))
                        {
                            string? scalar = ExtractStructuredEnvelopeScalar(nested.Value);
                            if (!string.IsNullOrWhiteSpace(scalar))
                            {
                                messageValue = scalar;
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
                        if (item.ValueKind == JsonValueKind.Object)
                        {
                            foreach (JsonProperty nested in item.EnumerateObject())
                            {
                                if ((codeValue is null || IsPurelyNumeric(codeValue))
                                    && (string.Equals(nested.Name, "errorCode", StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(nested.Name, "code", StringComparison.OrdinalIgnoreCase)))
                                {
                                    string? scalar = ExtractStructuredEnvelopeScalar(nested.Value);
                                    if (!string.IsNullOrWhiteSpace(scalar))
                                    {
                                        codeKey = nested.Name;
                                        codeValue = scalar;
                                    }
                                }
                                else if (messageValue is null
                                    && (string.Equals(nested.Name, "errorMessage", StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(nested.Name, "message", StringComparison.OrdinalIgnoreCase)))
                                {
                                    string? scalar = ExtractStructuredEnvelopeScalar(nested.Value);
                                    if (!string.IsNullOrWhiteSpace(scalar))
                                    {
                                        messageValue = scalar;
                                    }
                                }
                            }

                            break;
                        }

                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string? itemText = item.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(itemText))
                            {
                                messageValue ??= itemText;
                                break;
                            }
                        }
                    }
                }
            }
        }

        string selected;
        if (!string.IsNullOrWhiteSpace(codeValue)
            && !IsPurelyNumeric(codeValue)
            && !GenericEnvelopeErrorCodes.Contains(codeValue))
        {
            selected = codeValue;
        }
        else if (!string.IsNullOrWhiteSpace(statusValue)
            && !IsPurelyNumeric(statusValue)
            && !GenericEnvelopeErrorCodes.Contains(statusValue))
        {
            selected = statusValue;
        }
        else if (!string.IsNullOrWhiteSpace(messageValue))
        {
            string? numericOrGenericTag = !string.IsNullOrWhiteSpace(codeValue)
                ? $"{codeKey ?? "code"}={codeValue}"
                : !string.IsNullOrWhiteSpace(statusValue) && IsPurelyNumeric(statusValue)
                    ? $"{statusKey ?? "statusCode"}={statusValue}"
                    : null;

            selected = !string.IsNullOrWhiteSpace(numericOrGenericTag)
                ? $"{messageValue} ({numericOrGenericTag})"
                : messageValue;
        }
        else if (!string.IsNullOrWhiteSpace(codeValue))
        {
            selected = codeValue;
        }
        else if (!string.IsNullOrWhiteSpace(statusValue))
        {
            selected = statusValue;
        }
        else
        {
            selected = $"{flagPropertyName}=false";
        }

        return SanitizeEnvelopeSummary(selected);
    }

    private static bool IsPurelyNumeric(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        ReadOnlySpan<char> span = value.AsSpan().Trim();
        if (span.IsEmpty)
        {
            return false;
        }

        int start = span[0] == '-' ? 1 : 0;
        if (start == span.Length)
        {
            return false;
        }

        for (int i = start; i < span.Length; i++)
        {
            if (!char.IsAsciiDigit(span[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static string? ExtractStructuredEnvelopeScalar(JsonElement element)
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

    private static string SanitizeEnvelopeSummary(string value)
    {
        string cleaned = value
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace(';', '_')
            .Trim();

        const int maxLength = 80;
        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }

    /// <summary>
    /// Classifies an HTTP 2xx owner baseline response body, checking for structured error envelopes
    /// before falling back to <see cref="ResponseDataState.EmptyOrNull"/> or <see cref="ResponseDataState.NonEmptyData"/>.
    /// </summary>
    internal static string ClassifyOwnerResponseDataState(
        string? responseBody,
        out string? errorCodeSummary,
        IMLog? logger = null)
    {
        if (TryDetectStructuredErrorEnvelope(responseBody, out errorCodeSummary, logger))
        {
            return OwnerDataStateStructuredErrorEnvelope;
        }

        errorCodeSummary = null;
        return ClassifyResponseDataState(responseBody).ToString();
    }

    private static bool IsOwnerBaselineStructuredErrorEnvelope(
        OwnerBaselineCapture? ownerBaseline,
        out string? errorCodeSummary,
        IMLog? logger = null)
    {
        errorCodeSummary = null;
        if (ownerBaseline is null)
        {
            return false;
        }

        int statusCode = (int)ownerBaseline.StatusCode;
        if (statusCode is < 200 or >= 300)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(ownerBaseline.StructuredErrorEnvelopeSummary))
        {
            errorCodeSummary = ownerBaseline.StructuredErrorEnvelopeSummary;
            return true;
        }

        return TryDetectStructuredErrorEnvelope(ownerBaseline.ResponseBody, out errorCodeSummary, logger);
    }

    private static string ResolveOwnerDataState(OwnerBaselineCapture? ownerBaseline)
    {
        if (ownerBaseline is null)
        {
            return "NotCaptured";
        }

        int statusCode = (int)ownerBaseline.StatusCode;
        if (statusCode is < 200 or >= 300)
        {
            return "NotCaptured";
        }

        if (!string.IsNullOrWhiteSpace(ownerBaseline.StructuredErrorEnvelopeSummary))
        {
            return OwnerDataStateStructuredErrorEnvelope;
        }

        return ClassifyOwnerResponseDataState(ownerBaseline.ResponseBody, out _);
    }

    internal static string ResolveOwnerBaselineQualitySegment(
        int? ownerStatusCode,
        string ownerDataState,
        string? structuredErrorSummary = null)
    {
        if (ownerStatusCode is not (>= 200 and < 300))
        {
            return string.Empty;
        }

        if (string.Equals(ownerDataState, OwnerDataStateStructuredErrorEnvelope, StringComparison.Ordinal))
        {
            string summary = string.IsNullOrWhiteSpace(structuredErrorSummary)
                ? "Unknown"
                : SanitizeEnvelopeSummary(structuredErrorSummary);
            return $"; OwnerBaselineQuality=Http2xxErrorEnvelope({summary})";
        }

        if (string.Equals(ownerDataState, nameof(ResponseDataState.EmptyOrNull), StringComparison.Ordinal))
        {
            return "; OwnerBaselineQuality=Http2xxEmptyBody";
        }

        if (string.Equals(ownerDataState, nameof(ResponseDataState.NonEmptyData), StringComparison.Ordinal))
        {
            return "; OwnerBaselineQuality=Http2xxWithData";
        }

        return string.Empty;
    }

    private static bool ComputeOwnerAuthGatePassedProof(
        int ownerStatusCode,
        string? responseBody,
        SecurityProbeCaptureScope scope,
        IMLog<StatefulCrudAttackRunner>? logger)
    {
        if (ownerStatusCode is 401 or 403)
        {
            return false;
        }

        if (ownerStatusCode is >= 200 and < 300)
        {
            return true;
        }

        if (ownerStatusCode is < 400 or >= 500)
        {
            return false;
        }

        if (scope.HasObservedSqlCommand || scope.HasSideEffects)
        {
            return true;
        }

        if (ownerStatusCode == (int)HttpStatusCode.UnprocessableEntity)
        {
            string? rejectionCode = ExtractRejectionCode(responseBody, logger);
            if (!IsAuthRejectionCode(rejectionCode) &&
                IsBusinessPreconditionRejection(ownerStatusCode, rejectionCode, responseBody, logger))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAuthRejectionCode(string? rejectionCode)
    {
        if (string.IsNullOrWhiteSpace(rejectionCode))
        {
            return false;
        }

        foreach (string token in AuthRejectionCodeTokens)
        {
            if (rejectionCode.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async Task TryPrimeOwnerSessionCanaryAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        if (ShouldSkipPersona(SecurityPersonaDescriptor.AuthorizedOwner, effectiveProfile, authAdapter, runState))
        {
            return;
        }

        IEnumerable<MApiSecurityEndpointNode> candidates = graph.Endpoints
            .Where(static ep =>
                !EndpointPayloadSynthesizer.IsPublicEndpoint(ep) &&
                string.Equals(ep.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) &&
                !EndpointPayloadSynthesizer.HasEntityRouteParameter(ep));

        foreach (MApiSecurityEndpointNode candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HttpStatusCode? status = await SendLightweightCanaryGetAsync(
                client,
                hostServices,
                candidate,
                targetEntityId: null,
                authAdapter,
                cfg,
                runState,
                checkStructuredErrorEnvelope: true,
                cancellationToken);

            if (status.HasValue && (int)status.Value is >= 200 and < 300)
            {
                runState.VerifiedOwnerSessionCanary = new OwnerSessionCanary(candidate, TargetEntityId: null);
                return;
            }
        }
    }

    private async Task VerifyAndRecoverOwnerSessionCanaryAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode? triggerEndpoint,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        OwnerSessionCanary? canary = runState.VerifiedOwnerSessionCanary;
        if (canary is null ||
            ShouldSkipPersona(SecurityPersonaDescriptor.AuthorizedOwner, effectiveProfile, authAdapter, runState))
        {
            return;
        }

        HttpStatusCode? canaryStatus = await SendLightweightCanaryGetAsync(
            client,
            hostServices,
            canary.Endpoint,
            canary.TargetEntityId,
            authAdapter,
            cfg,
            runState,
            checkStructuredErrorEnvelope: false,
            cancellationToken);

        if (canaryStatus is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
        {
            return;
        }

        string triggerLabel = triggerEndpoint?.EndpointId ?? "PostDestructiveCanaryCheck";
        if (triggerEndpoint is not null)
        {
            runState.SessionInvalidatingEndpoints.Add(triggerEndpoint.EndpointId);
        }

        _logger?.Warn(
            "[StatefulCrudAttackRunner] Dynamic session-invalidation canary detected that '{EndpointId}' invalidated the AuthorizedOwner session (canary '{CanaryEndpointId}' returned HTTP {StatusCode}). Attempting owner session recovery.",
            triggerLabel,
            canary.Endpoint.EndpointId,
            (int)canaryStatus.Value);

        bool recovered = await TryRecoverOwnerSessionSafeAsync(
            authAdapter,
            hostServices,
            triggerLabel,
            cancellationToken);

        if (recovered)
        {
            runState.OwnerSessionInvalidatedUnrecovered = false;
        }
        else
        {
            runState.OwnerSessionInvalidatedUnrecovered = true;
        }
    }

    private async Task<HttpStatusCode?> SendLightweightCanaryGetAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        bool checkStructuredErrorEnvelope,
        CancellationToken cancellationToken)
    {
        try
        {
            (string tenantId, string? headerTenantId, string userId) =
                ResolvePersonaCoordinates(SecurityPersonaKind.AuthorizedOwner, cfg);
            SecurityPersonaAuthRequest authRequest = new()
            {
                Persona = SecurityPersonaDescriptor.AuthorizedOwner,
                Endpoint = endpoint,
                HostServices = hostServices,
                TenantId = tenantId,
                HeaderTenantId = headerTenantId,
                UserId = userId,
                HttpClient = client,
                RequiredRoles = CollectRequiredRoles(endpoint),
                RequiredPermissions = CollectRequiredPermissions(endpoint)
            };

            SecurityAuthEnvelope envelope = await authAdapter.AuthenticateAsync(authRequest, cancellationToken);
            if (!envelope.IsSupported)
            {
                return null;
            }

            IReadOnlyDictionary<string, string>? routeParams = BuildRouteParameterOverrides(
                endpoint,
                targetEntityId,
                runState.SeededIds,
                null,
                cfg);
            string requestUri = EndpointPayloadSynthesizer.BuildRequestUri(
                endpoint,
                cfg,
                targetEntityId: targetEntityId,
                tenantRouteOverride: cfg.TenantAId,
                parameterOverrides: routeParams);

            using HttpRequestMessage request = new(HttpMethod.Get, requestUri);
            envelope.ApplyTo(request);
            _ = EnsureProbeCorrelationIdHeader(request);

            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
            if (checkStructuredErrorEnvelope && (int)response.StatusCode is >= 200 and < 300)
            {
                string? body = response.Content is not null
                    ? await response.Content.ReadAsStringAsync(cancellationToken)
                    : null;
                if (TryDetectStructuredErrorEnvelope(body, out _, _logger))
                {
                    return null;
                }
            }

            return response.StatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[StatefulCrudAttackRunner] Lightweight session canary check failed on '{EndpointId}': {Message}",
                endpoint.EndpointId,
                ex.Message);
            return null;
        }
    }

    private async Task<bool> TryRecoverOwnerSessionSafeAsync(
        ISecurityAuthAdapter authAdapter,
        IServiceProvider hostServices,
        string contextLabel,
        CancellationToken cancellationToken)
    {
        try
        {
            return await authAdapter.TryRecoverOwnerSessionAsync(hostServices, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[StatefulCrudAttackRunner] Owner session recovery failed during '{Context}': {Message}",
                contextLabel,
                ex.Message);
            return false;
        }
    }

    private static List<string> DetectBodyIdBolaCandidateEndpoints(MApiSecurityGraph? graph)
    {
        List<string> candidates = [];
        if (graph is null)
        {
            return candidates;
        }

        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            if (EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint) ||
                !IsMutatingHttpMethod(endpoint.Transport.HttpMethod) ||
                EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint))
            {
                continue;
            }

            if (HasBodyEntityIdentifierProperty(endpoint))
            {
                candidates.Add(endpoint.EndpointId);
            }
        }

        candidates.Sort(StringComparer.OrdinalIgnoreCase);
        return candidates;
    }

    private static bool HasBodyEntityIdentifierProperty(MApiSecurityEndpointNode endpoint)
    {
        Type? bodyType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.RequestBodyTypeName);
        if (bodyType is not null)
        {
            foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanWrite || prop.SetMethod is null || !prop.SetMethod.IsPublic)
                {
                    continue;
                }

                if (IsBodyEntityIdentifierCandidate(prop.Name, prop.PropertyType))
                {
                    return true;
                }
            }

            return false;
        }

        foreach (MFieldConstraintDescriptor field in endpoint.ValidationAndStorage.FieldConstraints)
        {
            if (string.IsNullOrWhiteSpace(field.FieldPath) || field.FieldPath.Contains('.', StringComparison.Ordinal))
            {
                continue;
            }

            if (IsBodyEntityIdentifierCandidate(field.FieldPath, clrType: null))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsBodyEntityIdentifierCandidate(string propertyName, Type? clrType)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            return false;
        }

        string trimmed = propertyName.Trim();
        if (NonEntityIdentifierKeys.Contains(trimmed) ||
            LoginOrDisplayIdentifierKeys.Contains(trimmed) ||
            trimmed.StartsWith("Tenant", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("Site", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (clrType is not null)
        {
            Type unwrapped = Nullable.GetUnderlyingType(clrType) ?? clrType;
            bool isScalarIdType = unwrapped == typeof(Guid)
                || unwrapped == typeof(string)
                || unwrapped == typeof(int)
                || unwrapped == typeof(long)
                || unwrapped == typeof(short)
                || unwrapped == typeof(uint)
                || unwrapped == typeof(ulong);
            if (!isScalarIdType)
            {
                return false;
            }
        }

        if (BodyEntityIdentifierExactNames.Contains(trimmed))
        {
            return true;
        }

        return trimmed.Length > 2 && trimmed.EndsWith("Id", StringComparison.OrdinalIgnoreCase);
    }

    private static string ClassifyNon2xxOwnerReason(int statusCode, string? responseBody, IMLog<StatefulCrudAttackRunner>? logger)
    {
        string category = statusCode switch
        {
            401 => "Unauthorized",
            403 => "Forbidden",
            400 => "Validation/ClientError",
            404 => "NotFound",
            409 => "Conflict",
            422 => "UnprocessableEntity",
            >= 400 and < 500 => "ClientError",
            >= 500 => "ServerError",
            _ => "Non2xx"
        };

        string? rejectionCode = statusCode is >= 400 and < 500
            ? ExtractRejectionCode(responseBody, logger)
            : null;

        if (statusCode is 400 or 422)
        {
            string? fieldDiagnostics = FormatValidationFieldDiagnostics(responseBody, logger);
            List<string> failingFields = ExtractFailingValidationFieldNames(responseBody, logger);
            if (!string.IsNullOrWhiteSpace(fieldDiagnostics))
            {
                string fieldsSegment = failingFields.Count > 0
                    ? $"; fields=[{string.Join(", ", failingFields.Take(8))}]"
                    : string.Empty;
                return $"HTTP {statusCode.ToString(CultureInfo.InvariantCulture)} ({fieldDiagnostics}{fieldsSegment})";
            }
        }

        return string.IsNullOrWhiteSpace(rejectionCode)
            ? $"HTTP {statusCode.ToString(CultureInfo.InvariantCulture)} ({category})"
            : $"HTTP {statusCode.ToString(CultureInfo.InvariantCulture)} ({category}: {SanitizeEnvelopeSummary(rejectionCode)})";
    }

    internal static string? FormatValidationFieldDiagnostics(
        string? responseBody,
        IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        string trimmed = responseBody.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            Dictionary<string, List<string>> fields = new(StringComparer.OrdinalIgnoreCase);
            List<string> globalHints = [];
            CollectValidationFieldErrors(doc.RootElement, fields, globalHints, depth: 0);

            if (fields.Count == 0)
            {
                return null;
            }

            List<string> segments = [];
            foreach (KeyValuePair<string, List<string>> entry in fields
                .OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Take(8))
            {
                string? firstMessage = entry.Value.FirstOrDefault(static m => !string.IsNullOrWhiteSpace(m));
                if (!string.IsNullOrWhiteSpace(firstMessage))
                {
                    string cleanMsg = SanitizeEnvelopeSummary(firstMessage);
                    if (cleanMsg.Length > 80)
                    {
                        cleanMsg = cleanMsg[..80] + "...";
                    }

                    segments.Add($"{entry.Key}: {cleanMsg}");
                }
                else
                {
                    segments.Add(entry.Key);
                }
            }

            return $"Validation({string.Join("; ", segments)})";
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Could not parse 400/422 validation body for field diagnostics: {Message}",
                ex.Message);
            return null;
        }
    }

    private void EvaluateSystemicOwnerBaselineErrorEnvelopes(
        ISecurityTestHostContext hostContext,
        RunTrackingState runState,
        IReadOnlyList<MSecurityFinding> findings)
    {
        Dictionary<string, List<OwnerBaselineCapture>> byEndpoint = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, OwnerBaselineCapture> kvp in runState.OwnerBaselines)
        {
            string endpointKey = !string.IsNullOrWhiteSpace(kvp.Value.EndpointId)
                ? kvp.Value.EndpointId
                : kvp.Key;
            if (!byEndpoint.TryGetValue(endpointKey, out List<OwnerBaselineCapture>? captures))
            {
                captures = [];
                byEndpoint[endpointKey] = captures;
            }

            captures.Add(kvp.Value);
        }

        int totalOwnerBaselines = byEndpoint.Count;
        int valid2xxCount = 0;
        int reachedWithoutOverridesCount = 0;
        int usingOverridesCount = 0;
        int reachedViaVirtualDownstreamCount = 0;
        int validDataCount = 0;
        int errorEnvelopeCount = 0;
        int rejected401Or403Count = 0;
        int other4xxCount = 0;
        int server5xxCount = 0;
        Dictionary<string, int> errorCodeCounts = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> statusDistribution = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> non2xxReasons = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> succeededRoutes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> failed5xxRoutes = new(StringComparer.OrdinalIgnoreCase);

        foreach (KeyValuePair<string, List<OwnerBaselineCapture>> entry in byEndpoint)
        {
            string endpointId = entry.Key;
            List<OwnerBaselineCapture> captures = entry.Value;

            bool hasValid2xx = false;
            bool hasValid2xxWithoutOverride = false;
            bool hasValid2xxWithOverride = false;
            bool hasValid2xxWithRealNonVirtualResponse = false;
            bool hasValid2xxViaVirtualDownstream = false;
            bool hasValidData = false;
            int representativeStatus = 0;
            string? detectedErrorSummary = null;
            OwnerBaselineCapture? rejectedCapture = null;
            OwnerBaselineCapture? other4xxCapture = null;
            OwnerBaselineCapture? server5xxCapture = null;
            OwnerBaselineCapture? fallbackCapture = null;

            foreach (OwnerBaselineCapture capture in captures)
            {
                fallbackCapture ??= capture;
                int statusCode = (int)capture.StatusCode;
                if (statusCode is >= 200 and < 300)
                {
                    if (IsOwnerBaselineStructuredErrorEnvelope(capture, out string? summary, _logger))
                    {
                        detectedErrorSummary ??= summary;
                        if (representativeStatus == 0)
                        {
                            representativeStatus = statusCode;
                        }

                        continue;
                    }

                    hasValid2xx = true;
                    if (capture.HitVirtualDownstream && !capture.HasObservedSql)
                    {
                        hasValid2xxViaVirtualDownstream = true;
                    }
                    else
                    {
                        hasValid2xxWithRealNonVirtualResponse = true;
                    }

                    if (capture.UsedPayloadOverride)
                    {
                        hasValid2xxWithOverride = true;
                    }
                    else
                    {
                        hasValid2xxWithoutOverride = true;
                    }

                    representativeStatus = statusCode;
                    if (ClassifyResponseDataState(capture.ResponseBody) == ResponseDataState.NonEmptyData)
                    {
                        hasValidData = true;
                        if (hasValid2xxWithoutOverride)
                        {
                            break;
                        }
                    }

                    continue;
                }

                if (statusCode is 401 or 403)
                {
                    rejectedCapture ??= capture;
                }
                else if (statusCode is >= 400 and < 500)
                {
                    other4xxCapture ??= capture;
                }
                else if (statusCode >= 500)
                {
                    server5xxCapture ??= capture;
                }
            }

            if (hasValid2xx)
            {
                valid2xxCount++;
                if (hasValid2xxViaVirtualDownstream && !hasValid2xxWithRealNonVirtualResponse)
                {
                    reachedViaVirtualDownstreamCount++;
                }

                if (hasValid2xxWithoutOverride)
                {
                    reachedWithoutOverridesCount++;
                }
                else if (hasValid2xxWithOverride)
                {
                    usingOverridesCount++;
                }

                succeededRoutes.Add(endpointId);
                if (hasValidData)
                {
                    validDataCount++;
                }
            }
            else if (detectedErrorSummary is not null)
            {
                errorEnvelopeCount++;
                string codeKey = string.IsNullOrWhiteSpace(detectedErrorSummary)
                    ? "Unknown"
                    : detectedErrorSummary;
                errorCodeCounts[codeKey] = errorCodeCounts.TryGetValue(codeKey, out int existingCount)
                    ? existingCount + 1
                    : 1;
                non2xxReasons[endpointId] = $"HTTP {representativeStatus.ToString(CultureInfo.InvariantCulture)} (StructuredErrorEnvelope: {SanitizeEnvelopeSummary(codeKey)})";
            }
            else if (rejectedCapture is not null)
            {
                rejected401Or403Count++;
                representativeStatus = (int)rejectedCapture.StatusCode;
                non2xxReasons[endpointId] = ClassifyNon2xxOwnerReason(representativeStatus, rejectedCapture.ResponseBody, _logger);
            }
            else if (other4xxCapture is not null)
            {
                other4xxCount++;
                representativeStatus = (int)other4xxCapture.StatusCode;
                non2xxReasons[endpointId] = ClassifyNon2xxOwnerReason(representativeStatus, other4xxCapture.ResponseBody, _logger);
            }
            else if (server5xxCapture is not null)
            {
                server5xxCount++;
                failed5xxRoutes.Add(endpointId);
                representativeStatus = (int)server5xxCapture.StatusCode;
                non2xxReasons[endpointId] = ClassifyNon2xxOwnerReason(representativeStatus, server5xxCapture.ResponseBody, _logger);
            }
            else if (fallbackCapture is not null)
            {
                representativeStatus = (int)fallbackCapture.StatusCode;
                non2xxReasons[endpointId] = ClassifyNon2xxOwnerReason(representativeStatus, fallbackCapture.ResponseBody, _logger);
            }

            if (representativeStatus > 0)
            {
                string statusKey = representativeStatus.ToString(CultureInfo.InvariantCulture);
                statusDistribution[statusKey] = statusDistribution.TryGetValue(statusKey, out int statusCount)
                    ? statusCount + 1
                    : 1;
            }
        }

        List<string> bodyIdBolaCandidates = DetectBodyIdBolaCandidateEndpoints(runState.Graph);
        double ownerReachRatio = totalOwnerBaselines > 0
            ? Math.Round((double)valid2xxCount / totalOwnerBaselines, 4)
            : 0.0;
        double ownerReachRatioWithoutOverrides = totalOwnerBaselines > 0
            ? Math.Round((double)reachedWithoutOverridesCount / totalOwnerBaselines, 4)
            : 0.0;

        hostContext.Properties[OwnerBaselineTelemetryPropertyKey] = new SecurityOwnerBaselineTelemetry
        {
            AuthenticatedOwnerEndpointsTotal = totalOwnerBaselines,
            AuthenticatedOwnerEndpointsReached = valid2xxCount,
            AuthenticatedOwnerEndpointsReachedWithoutOverrides = reachedWithoutOverridesCount,
            AuthenticatedOwnerEndpointsUsingOverrides = usingOverridesCount,
            AuthenticatedOwnerEndpointsReachedViaVirtualizedDownstream = reachedViaVirtualDownstreamCount,
            AuthenticatedOwnerReachRatio = ownerReachRatio,
            AuthenticatedOwnerReachRatioWithoutOverrides = ownerReachRatioWithoutOverrides,
            OwnerBaselineStatusDistribution = statusDistribution,
            OwnerBaselineNon2xxReasons = non2xxReasons,
            BodyIdBolaCandidateEndpoints = bodyIdBolaCandidates,
            SuccessfulOwnerBaselines = new Dictionary<string, SecuritySuccessfulOwnerBaselineSample>(
                runState.SuccessfulOwnerBaselines,
                StringComparer.OrdinalIgnoreCase),
            AutoSeededEmptyReadOnlyTables = [.. runState.AutoSyntheticSeededTableNames.OrderBy(static t => t, StringComparer.OrdinalIgnoreCase)]
        };
        hostContext.Properties[SimulationPropertyKeys.OwnerBaselineSucceededRoutes] = succeededRoutes;
        hostContext.Properties[SimulationPropertyKeys.OwnerBaselineFailed5xxRoutes] = failed5xxRoutes;
        if (runState.ObservedSqlTablesByEndpoint.Count > 0)
        {
            Dictionary<string, IReadOnlyCollection<string>> observedTablesSnapshot = new(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, HashSet<string>> kvp in runState.ObservedSqlTablesByEndpoint)
            {
                if (kvp.Value.Count > 0)
                {
                    observedTablesSnapshot[kvp.Key] = [.. kvp.Value.OrderBy(static t => t, StringComparer.OrdinalIgnoreCase)];
                }
            }

            if (observedTablesSnapshot.Count > 0)
            {
                hostContext.Properties[SimulationPropertyKeys.ObservedSqlTablesByEndpoint] = observedTablesSnapshot;
            }
        }

        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredIdsSnapshot = runState.GetReadOnlySeededResourceIds();
        if (discoveredIdsSnapshot is { Count: > 0 })
        {
            hostContext.Properties[SimulationPropertyKeys.DiscoveredDbResourceIds] = discoveredIdsSnapshot;
        }

        if (runState.HostTenantCandidateA is not null)
        {
            ResolvedTenantCandidate candidateA = runState.HostTenantCandidateA;
            ResolvedTenantCandidate? candidateB = runState.HostTenantCandidateB;
            string? attackerTenantId = runState.ConfiguredAttackerTenantId;
            IReadOnlyList<ServiceDescriptor> hostDescriptors = runState.ServiceDescriptors;
            Func<IServiceProvider, string?, IDisposable?> tenantBootstrapper = (scopeServices, requestedTenantId) =>
            {
                ResolvedTenantCandidate selected = candidateA;
                if (!string.IsNullOrWhiteSpace(requestedTenantId) &&
                    candidateB is not null &&
                    (string.Equals(requestedTenantId, attackerTenantId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(requestedTenantId, candidateB.EffectiveTenantId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(requestedTenantId, candidateB.EffectiveTenantIdentifier, StringComparison.OrdinalIgnoreCase)))
                {
                    selected = candidateB;
                }

                return ApplyResolvedTenantSynchronouslyInScope(scopeServices, selected, hostDescriptors);
            };
            hostContext.Properties[SimulationPropertyKeys.TenantScopeBootstrapper] = tenantBootstrapper;
        }

        if (!string.IsNullOrWhiteSpace(runState.ConfiguredAttackerTenantId))
        {
            hostContext.Properties[SimulationPropertyKeys.AttackerTenantId] = runState.ConfiguredAttackerTenantId;
        }

        if (totalOwnerBaselines >= 2 &&
            errorEnvelopeCount > 0 &&
            errorEnvelopeCount * 2 >= totalOwnerBaselines)
        {
            string dominantCode = errorCodeCounts
                .OrderByDescending(static kvp => kvp.Value)
                .ThenBy(static kvp => kvp.Key, StringComparer.Ordinal)
                .Select(static kvp => kvp.Key)
                .FirstOrDefault() ?? "Unknown";

            string gapMessage = string.Create(
                CultureInfo.InvariantCulture,
                $"SystemicOwnerBaselineErrorEnvelope: {errorEnvelopeCount}/{totalOwnerBaselines} authenticated owner baselines returned HTTP 200 with structured error envelope (dominant={dominantCode}; handlersWithValidData={validDataCount}/{totalOwnerBaselines}). Check auth/context stubs or middleware configuration — business controllers may not have executed.");

            AppendEnvironmentHealthGap(hostContext, gapMessage);
            _logger?.Warn("[StatefulCrudAttackRunner] {EnvironmentHealthGap}", gapMessage);
        }

        if (totalOwnerBaselines > 0 &&
            rejected401Or403Count > 0 &&
            rejected401Or403Count * 2 >= totalOwnerBaselines)
        {
            string rejectedGapMessage = string.Create(
                CultureInfo.InvariantCulture,
                $"SystemicOwnerBaselineRejected: {rejected401Or403Count}/{totalOwnerBaselines} authenticated owner baselines were rejected with HTTP 401/403 (valid2xx={valid2xxCount}/{totalOwnerBaselines}; other4xx={other4xxCount}; server5xx={server5xxCount}). Check session invalidation, auth adapter credentials, or role/permission grants — security oracles cannot confirm authorized baseline behavior.");

            AppendEnvironmentHealthGap(hostContext, rejectedGapMessage);
            _logger?.Warn("[StatefulCrudAttackRunner] {EnvironmentHealthGap}", rejectedGapMessage);
        }

        List<string> unprobedBodyIdBolaCandidates =
        [
            .. bodyIdBolaCandidates.Where(ep =>
                !runState.BodyIdBolaEvaluatedEndpoints.Contains(ep) &&
                !runState.BodyIdBolaProbedEndpoints.Contains(ep))
        ];

        if (unprobedBodyIdBolaCandidates.Count > 0)
        {
            string preview = string.Join(", ", unprobedBodyIdBolaCandidates.Take(10));
            if (unprobedBodyIdBolaCandidates.Count > 10)
            {
                preview = $"{preview}, +{unprobedBodyIdBolaCandidates.Count - 10} more";
            }

            string bodyIdScopeGap = string.Create(
                CultureInfo.InvariantCulture,
                $"BodyIdBolaScopeGap: {unprobedBodyIdBolaCandidates.Count} authenticated write endpoint(s) accept entity identifiers in request body rather than route parameters (not probed by route-ID or body-ID BOLA): [{preview}]");

            AppendEnvironmentHealthGap(hostContext, bodyIdScopeGap);
            _logger?.Warn("[StatefulCrudAttackRunner] {EnvironmentHealthGap}", bodyIdScopeGap);
        }
    }

    private static void AppendEnvironmentHealthGap(ISecurityTestHostContext hostContext, string gap)
    {
        if (string.IsNullOrWhiteSpace(gap))
        {
            return;
        }

        List<string> merged = [];
        if (hostContext.Properties.TryGetValue(EnvironmentHealthGapsPropertyKey, out object? existing))
        {
            if (existing is IEnumerable<string> existingGaps)
            {
                foreach (string item in existingGaps)
                {
                    if (!string.IsNullOrWhiteSpace(item)
                        && !merged.Contains(item, StringComparer.OrdinalIgnoreCase))
                    {
                        merged.Add(item);
                    }
                }
            }
            else if (existing is string singleGap && !string.IsNullOrWhiteSpace(singleGap))
            {
                merged.Add(singleGap);
            }
        }

        if (!merged.Contains(gap, StringComparer.OrdinalIgnoreCase))
        {
            merged.Add(gap);
        }

        hostContext.Properties[EnvironmentHealthGapsPropertyKey] = merged;
    }

    internal static IReadOnlyList<string>? ExtractHydratedConcurrencyQueryParameterNames(
        string? requestUri,
        IReadOnlyDictionary<string, string>? parameterOverrides)
    {
        if (string.IsNullOrWhiteSpace(requestUri) || parameterOverrides is not { Count: > 0 })
        {
            return null;
        }

        int queryIndex = requestUri.IndexOf('?');
        if (queryIndex < 0 || queryIndex + 1 >= requestUri.Length)
        {
            return null;
        }

        string query = requestUri[(queryIndex + 1)..];
        int fragmentIndex = query.IndexOf('#');
        if (fragmentIndex >= 0)
        {
            query = query[..fragmentIndex];
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        List<string> hydrated = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eqIndex = pair.IndexOf('=');
            string rawKey = eqIndex >= 0 ? pair[..eqIndex] : pair;
            string key = Uri.UnescapeDataString(rawKey).Trim();
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            bool matchedOverride = false;
            foreach (string overrideKey in parameterOverrides.Keys)
            {
                if (string.Equals(overrideKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    matchedOverride = true;
                    break;
                }
            }

            if (matchedOverride &&
                IsOptimisticConcurrencyTokenName(key) &&
                seen.Add(key))
            {
                hydrated.Add(key);
            }
        }

        return hydrated.Count > 0 ? hydrated : null;
    }

    private const int ExactEntityMatchMinScore = 80;

    private static readonly string[] OptimisticConcurrencyTokenNames =
    [
        "rowVersion",
        "etag",
        "concurrencyStamp",
        "concurrencyToken",
        "versionToken"
    ];

    private static bool IsOptimisticConcurrencyTokenName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        foreach (string token in OptimisticConcurrencyTokenNames)
        {
            if (string.Equals(name, token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPutOrPatchMethod(string? httpMethod) =>
        string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase);

    private static bool IsMutatingResourceMethod(string? httpMethod) =>
        string.Equals(httpMethod, "DELETE", StringComparison.OrdinalIgnoreCase) ||
        IsPutOrPatchMethod(httpMethod);

    private async Task<IReadOnlyDictionary<string, string>?> ResolveOptimisticConcurrencyQueryOverridesAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        if (!IsMutatingResourceMethod(endpoint.Transport.HttpMethod) ||
            string.IsNullOrWhiteSpace(targetEntityId))
        {
            return null;
        }

        IReadOnlyList<string> concurrencyQueryParams = DiscoverOptimisticConcurrencyQueryParameters(endpoint, _logger);
        if (concurrencyQueryParams.Count == 0)
        {
            return null;
        }

        MApiSecurityEndpointNode? siblingGet = runState.Graph is not null
            ? TryFindSiblingGetEndpoint(runState.Graph, endpoint)
            : null;
        if (siblingGet is null)
        {
            return null;
        }

        string? siblingTargetId = string.Equals(
            NormalizeRouteStructure(siblingGet.Transport.RouteTemplate),
            NormalizeRouteStructure(endpoint.Transport.RouteTemplate),
            StringComparison.OrdinalIgnoreCase)
            ? targetEntityId
            : ResolveSeededEntityIdFromMap(siblingGet, runState.SeededIds) ?? targetEntityId;

        OwnerBaselineCapture? siblingBaseline = await EnsureOwnerBaselineAsync(
            client,
            hostServices,
            siblingGet,
            siblingTargetId,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            allowDestructiveDelete: false,
            cancellationToken);

        if (siblingBaseline is null ||
            (int)siblingBaseline.StatusCode is < 200 or >= 300 ||
            string.IsNullOrWhiteSpace(siblingBaseline.ResponseBody))
        {
            return null;
        }

        JsonObject? ownerResource = TryExtractResourceJsonObject(siblingBaseline.ResponseBody);
        if (ownerResource is null)
        {
            return null;
        }

        Dictionary<string, string> overrides = new(StringComparer.OrdinalIgnoreCase);
        foreach (string queryParamName in concurrencyQueryParams)
        {
            string? tokenValue = TryExtractOptimisticConcurrencyTokenValue(ownerResource, queryParamName);
            if (!string.IsNullOrWhiteSpace(tokenValue))
            {
                overrides[queryParamName] = tokenValue;
            }
        }

        return overrides.Count > 0 ? overrides : null;
    }

    internal static IReadOnlyList<string> DiscoverOptimisticConcurrencyQueryParameters(
        MApiSecurityEndpointNode endpoint,
        IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        if (!IsMutatingResourceMethod(endpoint.Transport.HttpMethod))
        {
            return [];
        }

        List<string> discovered = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            if (string.Equals(param.Source, "Query", StringComparison.OrdinalIgnoreCase) &&
                IsOptimisticConcurrencyTokenName(param.Name) &&
                seen.Add(param.Name))
            {
                discovered.Add(param.Name);
            }
        }

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.ControllerTypeName) &&
            !string.IsNullOrWhiteSpace(endpoint.Transport.ActionMethodName))
        {
            try
            {
                Type? controllerType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.ControllerTypeName);
                if (controllerType is not null)
                {
                    foreach (MethodInfo method in controllerType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (!string.Equals(method.Name, endpoint.Transport.ActionMethodName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        foreach (ParameterInfo param in method.GetParameters())
                        {
                            if (param.ParameterType == typeof(CancellationToken))
                            {
                                continue;
                            }

                            bool isNonQueryBinding = false;
                            string? explicitQueryName = null;
                            foreach (CustomAttributeData attr in param.CustomAttributes)
                            {
                                string attrName = attr.AttributeType.Name;
                                if (string.Equals(attrName, "FromBodyAttribute", StringComparison.Ordinal) ||
                                    string.Equals(attrName, "FromHeaderAttribute", StringComparison.Ordinal) ||
                                    string.Equals(attrName, "FromServicesAttribute", StringComparison.Ordinal) ||
                                    string.Equals(attrName, "FromRouteAttribute", StringComparison.Ordinal))
                                {
                                    isNonQueryBinding = true;
                                    break;
                                }

                                if (string.Equals(attrName, "FromQueryAttribute", StringComparison.Ordinal))
                                {
                                    foreach (CustomAttributeNamedArgument namedArg in attr.NamedArguments)
                                    {
                                        if (string.Equals(namedArg.MemberName, "Name", StringComparison.Ordinal) &&
                                            namedArg.TypedValue.Value is string customName &&
                                            !string.IsNullOrWhiteSpace(customName))
                                        {
                                            explicitQueryName = customName;
                                        }
                                    }
                                }
                            }

                            if (isNonQueryBinding)
                            {
                                continue;
                            }

                            string? candidateName = explicitQueryName ?? param.Name;
                            if (!string.IsNullOrWhiteSpace(candidateName) &&
                                IsOptimisticConcurrencyTokenName(candidateName) &&
                                !RouteTemplateContainsParam(endpoint.Transport.RouteTemplate, candidateName) &&
                                seen.Add(candidateName))
                            {
                                discovered.Add(candidateName);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.Debug(
                    "[StatefulCrudAttackRunner] Could not inspect action parameters on '{Controller}.{Action}' for optimistic-concurrency query params: {Message}",
                    endpoint.Transport.ControllerTypeName,
                    endpoint.Transport.ActionMethodName,
                    ex.Message);
            }
        }

        if (!EndpointPayloadSynthesizer.MethodSupportsBody(endpoint.Transport.HttpMethod))
        {
            foreach (MFieldConstraintDescriptor constraint in endpoint.ValidationAndStorage.FieldConstraints)
            {
                if (string.IsNullOrWhiteSpace(constraint.FieldPath))
                {
                    continue;
                }

                string leafField = constraint.FieldPath.Contains('.', StringComparison.Ordinal)
                    ? constraint.FieldPath[(constraint.FieldPath.LastIndexOf('.') + 1)..]
                    : constraint.FieldPath;

                if (IsOptimisticConcurrencyTokenName(leafField) &&
                    !RouteTemplateContainsParam(endpoint.Transport.RouteTemplate, leafField) &&
                    seen.Add(leafField))
                {
                    discovered.Add(leafField);
                }
            }
        }

        return discovered;
    }

    private static bool RouteTemplateContainsParam(string? routeTemplate, string paramName)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate) || string.IsNullOrWhiteSpace(paramName))
        {
            return false;
        }

        foreach ((string routeParam, _) in ExtractRouteParameterPrecedingSegments(routeTemplate))
        {
            if (string.Equals(routeParam, paramName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static string? TryExtractOptimisticConcurrencyTokenValue(JsonObject resourceObj, string queryParamName)
    {
        if (TryGetJsonObjectPropertyCaseInsensitive(resourceObj, queryParamName, out JsonNode? exactNode))
        {
            string? exactValue = TryConvertConcurrencyJsonNodeToString(exactNode);
            if (!string.IsNullOrWhiteSpace(exactValue))
            {
                return exactValue;
            }
        }

        foreach (string tokenName in OptimisticConcurrencyTokenNames)
        {
            if (TryGetJsonObjectPropertyCaseInsensitive(resourceObj, tokenName, out JsonNode? fallbackNode))
            {
                string? fallbackValue = TryConvertConcurrencyJsonNodeToString(fallbackNode);
                if (!string.IsNullOrWhiteSpace(fallbackValue))
                {
                    return fallbackValue;
                }
            }
        }

        return null;
    }

    private static string? TryConvertConcurrencyJsonNodeToString(JsonNode? node)
    {
        if (node is not JsonValue jsonVal)
        {
            return null;
        }

        if (jsonVal.TryGetValue(out string? strVal) && !string.IsNullOrWhiteSpace(strVal))
        {
            return strVal.Trim();
        }

        if (jsonVal.TryGetValue(out long longVal))
        {
            return longVal.ToString(CultureInfo.InvariantCulture);
        }

        if (jsonVal.TryGetValue(out Guid guidVal) && guidVal != Guid.Empty)
        {
            return guidVal.ToString("D");
        }

        return null;
    }

    private static void RecordEmptyExactEntity(
        Dictionary<string, string> emptyExactEntities,
        string? familyKey,
        string clrTypeName)
    {
        if (string.IsNullOrWhiteSpace(familyKey) || string.IsNullOrWhiteSpace(clrTypeName))
        {
            return;
        }

        string trimmed = familyKey.Trim();
        emptyExactEntities.TryAdd(trimmed, clrTypeName);

        string? singular = Singularize(trimmed);
        if (!string.IsNullOrWhiteSpace(singular))
        {
            emptyExactEntities.TryAdd(singular, clrTypeName);
        }

        string? compact = NormalizeCompactResourceToken(trimmed);
        if (!string.IsNullOrWhiteSpace(compact))
        {
            emptyExactEntities.TryAdd(compact, clrTypeName);
            string? compactSingular = Singularize(compact);
            if (!string.IsNullOrWhiteSpace(compactSingular))
            {
                emptyExactEntities.TryAdd(compactSingular, clrTypeName);
            }
        }
    }

    private static string? TryResolveEmptyExactEntity(
        MApiSecurityEndpointNode endpoint,
        Dictionary<string, string> emptyExactEntities)
    {
        if (emptyExactEntities.Count == 0)
        {
            return null;
        }

        if (emptyExactEntities.TryGetValue(endpoint.EndpointId, out string? byEndpoint) &&
            !string.IsNullOrWhiteSpace(byEndpoint))
        {
            return byEndpoint;
        }

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate) &&
            emptyExactEntities.TryGetValue(endpoint.Transport.RouteTemplate, out string? byRoute) &&
            !string.IsNullOrWhiteSpace(byRoute))
        {
            return byRoute;
        }

        List<string?> candidateKeys = [];
        List<(string ParamName, string? PrecedingSegment)> routeParams =
            ExtractRouteParameterPrecedingSegments(endpoint.Transport.RouteTemplate);
        for (int i = routeParams.Count - 1; i >= 0; i--)
        {
            candidateKeys.Add(routeParams[i].PrecedingSegment);
        }

        if (routeParams.Count >= 2)
        {
            candidateKeys.Add(ExtractChildResourceSegment(endpoint.Transport.RouteTemplate));
        }

        candidateKeys.Add(ExtractPrimaryResourceSegment(endpoint.Transport.RouteTemplate));
        candidateKeys.Add(ExtractLastPathSegment(EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate)));

        foreach (string? rawKey in candidateKeys)
        {
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                continue;
            }

            if (emptyExactEntities.TryGetValue(rawKey, out string? matched))
            {
                return matched;
            }

            string? singular = Singularize(rawKey);
            if (!string.IsNullOrWhiteSpace(singular) && emptyExactEntities.TryGetValue(singular, out matched))
            {
                return matched;
            }

            string? compact = NormalizeCompactResourceToken(rawKey);
            if (!string.IsNullOrWhiteSpace(compact))
            {
                if (emptyExactEntities.TryGetValue(compact, out matched))
                {
                    return matched;
                }

                string? compactSingular = Singularize(compact);
                if (!string.IsNullOrWhiteSpace(compactSingular) && emptyExactEntities.TryGetValue(compactSingular, out matched))
                {
                    return matched;
                }
            }
        }

        return null;
    }

    private async Task<(IReadOnlyDictionary<string, JsonNode?>? Overrides, JsonObject? OwnerGetResource)> ResolveMutationPropertyOverridesAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken,
        bool forceRefreshSiblingGet = false)
    {
        bool isPutOrPatch = IsPutOrPatchMethod(endpoint.Transport.HttpMethod);
        bool isPostWithRouteId = string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
            && EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint);
        if (!isPutOrPatch && !isPostWithRouteId)
        {
            return (null, null);
        }

        string cacheKey = BuildOwnerBaselineCacheKey(endpoint.EndpointId, targetEntityId);
        MApiSecurityEndpointNode? siblingGet = runState.Graph is not null
            ? TryFindSiblingGetEndpoint(runState.Graph, endpoint)
            : null;

        JsonObject? ownerResource = null;
        if (siblingGet is not null)
        {
            string? siblingTargetId = string.Equals(
                NormalizeRouteStructure(siblingGet.Transport.RouteTemplate),
                NormalizeRouteStructure(endpoint.Transport.RouteTemplate),
                StringComparison.OrdinalIgnoreCase)
                ? targetEntityId
                : ResolveSeededEntityIdFromMap(siblingGet, runState.SeededIds) ?? targetEntityId;

            if (forceRefreshSiblingGet)
            {
                string siblingCacheKey = BuildOwnerBaselineCacheKey(siblingGet.EndpointId, siblingTargetId);
                runState.OwnerBaselines.Remove(siblingCacheKey);
            }

            OwnerBaselineCapture? siblingBaseline = await EnsureOwnerBaselineAsync(
                client,
                hostServices,
                siblingGet,
                siblingTargetId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                allowDestructiveDelete: false,
                cancellationToken);

            if (siblingBaseline is not null &&
                (int)siblingBaseline.StatusCode is >= 200 and < 300 &&
                !string.IsNullOrWhiteSpace(siblingBaseline.ResponseBody))
            {
                ownerResource = TryExtractResourceJsonObject(siblingBaseline.ResponseBody);
            }
        }

        if (!forceRefreshSiblingGet &&
            runState.SuccessfulMutationOverrides.TryGetValue(cacheKey, out IReadOnlyDictionary<string, JsonNode?>? cachedOverrides))
        {
            return (cachedOverrides, ownerResource);
        }

        if (ownerResource is null)
        {
            return (null, null);
        }

        Dictionary<string, JsonNode?>? echoOverrides = BuildEchoOverridesFromOwnerGet(endpoint, cfg, ownerResource);
        return (echoOverrides, ownerResource);
    }

    internal JsonObject? TryExtractResourceJsonObject(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            JsonNode? node = JsonNode.Parse(responseBody);
            JsonObject? current = node as JsonObject;
            if (current is null)
            {
                return null;
            }

            string[] unwrapKeys = ["data", "result", "value", "item"];
            for (int depth = 0; depth < 3; depth++)
            {
                bool unwrapped = false;
                foreach (string key in unwrapKeys)
                {
                    if (TryGetJsonObjectPropertyCaseInsensitive(current, key, out JsonNode? child) &&
                        child is JsonObject childObj)
                    {
                        current = childObj;
                        unwrapped = true;
                        break;
                    }
                }

                if (!unwrapped)
                {
                    break;
                }
            }

            return current;
        }
        catch (JsonException ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Unable to parse GET response JSON for PUT/PATCH echo synthesis: {Message}",
                ex.Message);
            return null;
        }
    }

    internal Dictionary<string, JsonNode?>? BuildEchoOverridesFromOwnerGet(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions cfg,
        JsonObject ownerResourceObj)
    {
        HashSet<string> excludedEchoKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            nameof(MEntity.IsDeleted),
            nameof(MEntity.DeletionTime),
            nameof(MEntity.DeletedDateTs),
            nameof(MEntity.DeletedUserId),
            nameof(MEntity.DomainEvents),
            nameof(MEntity.CreatorUserId),
            "tenantId"
        };

        JsonObject? synthesized = EndpointPayloadSynthesizer.BuildJsonPayload(endpoint, cfg, _sensitiveLeakSpy);
        Type? bodyType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.RequestBodyTypeName);

        Dictionary<string, Type?> expectedProperties = new(StringComparer.OrdinalIgnoreCase);
        if (synthesized is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in synthesized)
            {
                if (!excludedEchoKeys.Contains(kvp.Key))
                {
                    expectedProperties[kvp.Key] = null;
                }
            }
        }

        if (bodyType is not null)
        {
            foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanRead || prop.GetIndexParameters().Length > 0 || excludedEchoKeys.Contains(prop.Name))
                {
                    continue;
                }

                string jsonName = JsonNamingPolicy.CamelCase.ConvertName(prop.Name);
                expectedProperties[jsonName] = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            }
        }

        Dictionary<string, JsonNode?> overrides = new(StringComparer.OrdinalIgnoreCase);

        if (expectedProperties.Count > 0)
        {
            foreach (KeyValuePair<string, Type?> expected in expectedProperties)
            {
                if (!TryGetJsonObjectPropertyCaseInsensitive(ownerResourceObj, expected.Key, out JsonNode? ownerVal) ||
                    ownerVal is null)
                {
                    continue;
                }

                JsonNode? synthesizedNode = synthesized is not null &&
                    TryGetJsonObjectPropertyCaseInsensitive(synthesized, expected.Key, out JsonNode? sNode)
                    ? sNode
                    : null;

                if (IsCompatibleEchoValue(ownerVal, expected.Value, synthesizedNode))
                {
                    overrides[expected.Key] = ownerVal.DeepClone();
                }
            }

            // Always echo optimistic-concurrency tokens (rowVersion/etag/concurrencyStamp) from owner GET when
            // the body DTO is untyped or its validation constraints reference the token.
            foreach (string tokenName in OptimisticConcurrencyTokenNames)
            {
                if (overrides.ContainsKey(tokenName))
                {
                    continue;
                }

                bool constraintMentionsToken = endpoint.ValidationAndStorage.FieldConstraints.Any(fc =>
                {
                    if (string.IsNullOrWhiteSpace(fc.FieldPath))
                    {
                        return false;
                    }

                    string leaf = fc.FieldPath.Contains('.', StringComparison.Ordinal)
                        ? fc.FieldPath[(fc.FieldPath.LastIndexOf('.') + 1)..]
                        : fc.FieldPath;
                    return string.Equals(leaf, tokenName, StringComparison.OrdinalIgnoreCase);
                });

                if ((bodyType is null || constraintMentionsToken) &&
                    TryGetJsonObjectPropertyCaseInsensitive(ownerResourceObj, tokenName, out JsonNode? tokenVal) &&
                    tokenVal is not null)
                {
                    overrides[tokenName] = tokenVal.DeepClone();
                }
            }
        }
        else
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in ownerResourceObj)
            {
                bool isConcurrencyToken = IsOptimisticConcurrencyTokenName(kvp.Key);
                if (kvp.Value is null ||
                    excludedEchoKeys.Contains(kvp.Key) ||
                    (!isConcurrencyToken && VolatileResponseKeys.Contains(kvp.Key)) ||
                    EnvelopeMetadataKeys.Contains(kvp.Key))
                {
                    continue;
                }

                overrides[kvp.Key] = kvp.Value.DeepClone();
            }
        }

        return overrides.Count > 0 ? overrides : null;
    }

    private static bool IsCompatibleEchoValue(JsonNode ownerVal, Type? clrType, JsonNode? synthesizedNode)
    {
        if (ownerVal is JsonArray)
        {
            if (clrType is not null)
            {
                return clrType != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(clrType);
            }

            return synthesizedNode is null or JsonArray;
        }

        if (ownerVal is JsonObject)
        {
            if (clrType is not null)
            {
                return clrType.IsClass && clrType != typeof(string);
            }

            return synthesizedNode is null or JsonObject;
        }

        if (ownerVal is not JsonValue val)
        {
            return false;
        }

        if (clrType is not null)
        {
            if (clrType == typeof(string))
            {
                return val.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s);
            }

            if (clrType == typeof(bool))
            {
                return val.TryGetValue(out bool _);
            }

            if (clrType == typeof(int) || clrType == typeof(long) || clrType == typeof(short) ||
                clrType == typeof(byte) || clrType == typeof(decimal) || clrType == typeof(double) ||
                clrType == typeof(float))
            {
                return val.TryGetValue(out decimal _) || val.TryGetValue(out long _) || val.TryGetValue(out double _);
            }

            if (clrType == typeof(Guid))
            {
                return val.TryGetValue(out string? guidStr) && Guid.TryParse(guidStr, out Guid parsed) && parsed != Guid.Empty;
            }

            if (clrType == typeof(DateTime) || clrType == typeof(DateTimeOffset) || clrType == typeof(DateOnly))
            {
                return val.TryGetValue(out string? dateStr) && !string.IsNullOrWhiteSpace(dateStr);
            }

            if (clrType.IsEnum)
            {
                return (val.TryGetValue(out string? enumStr) && !string.IsNullOrWhiteSpace(enumStr)) ||
                    val.TryGetValue(out int _);
            }

            return true;
        }

        if (synthesizedNode is JsonValue synthVal)
        {
            if (synthVal.TryGetValue(out string? _))
            {
                return val.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s);
            }

            if (synthVal.TryGetValue(out bool _))
            {
                return val.TryGetValue(out bool _);
            }

            if (synthVal.TryGetValue(out decimal _) || synthVal.TryGetValue(out long _) || synthVal.TryGetValue(out double _))
            {
                return val.TryGetValue(out decimal _) || val.TryGetValue(out long _) || val.TryGetValue(out double _);
            }
        }

        return true;
    }

    private static bool TryGetJsonObjectPropertyCaseInsensitive(JsonObject obj, string propertyName, out JsonNode? value)
    {
        foreach (KeyValuePair<string, JsonNode?> kvp in obj)
        {
            if (string.Equals(kvp.Key, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = kvp.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    internal static List<(string ParamName, string? PrecedingSegment)> ExtractRouteParameterPrecedingSegments(string? routeTemplate)
    {
        List<(string ParamName, string? PrecedingSegment)> result = [];
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return result;
        }

        string[] parts = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? lastLiteral = null;

        foreach (string part in parts)
        {
            if (part.StartsWith('{') && part.EndsWith('}'))
            {
                if (IsEntityRouteSegment(part))
                {
                    string paramName = ExtractEntityRouteParameterName(part);
                    if (!string.IsNullOrWhiteSpace(paramName))
                    {
                        result.Add((paramName, lastLiteral?.ToLowerInvariant()));
                    }

                    lastLiteral = null;
                }

                continue;
            }

            if (!IsVersionOrPrefixSegment(part))
            {
                lastLiteral = part.ToLowerInvariant();
            }
        }

        return result;
    }

    private static string ExtractEntityRouteParameterName(string segment)
    {
        if (!segment.StartsWith('{') || !segment.EndsWith('}') || segment.Length <= 2)
        {
            return string.Empty;
        }

        string token = segment[1..^1].TrimStart('*');
        int colonIndex = token.IndexOf(':');
        if (colonIndex >= 0)
        {
            token = token[..colonIndex];
        }

        int equalsIndex = token.IndexOf('=');
        if (equalsIndex >= 0)
        {
            token = token[..equalsIndex];
        }

        return token.TrimEnd('?');
    }

    private static string? ExtractTrailingChildCollectionSegment(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return null;
        }

        string[] parts = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        string last = parts[^1];
        if ((last.StartsWith('{') && last.EndsWith('}')) ||
            IsVersionOrPrefixSegment(last) ||
            NonResourceActionSegments.Contains(last))
        {
            return null;
        }

        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (IsEntityRouteSegment(parts[i]))
            {
                return last.ToLowerInvariant();
            }
        }

        return null;
    }

    private static bool TryLookupSeededFamilyId(
        Dictionary<string, string> seededIds,
        string? resourceSegment,
        out string entityId)
    {
        if (string.IsNullOrWhiteSpace(resourceSegment))
        {
            entityId = string.Empty;
            return false;
        }

        string trimmed = resourceSegment.Trim();
        string? singular = Singularize(trimmed);
        string? compact = NormalizeCompactResourceToken(trimmed);
        string? compactSingular = Singularize(compact);

        string?[] candidates = [trimmed, singular, compact, compactSingular];
        foreach (string? key in candidates)
        {
            if (!string.IsNullOrWhiteSpace(key) &&
                !string.Equals(key, "*", StringComparison.Ordinal) &&
                seededIds.TryGetValue(key, out string? found) &&
                !string.IsNullOrWhiteSpace(found))
            {
                entityId = found;
                return true;
            }
        }

        entityId = string.Empty;
        return false;
    }

    internal static IReadOnlyDictionary<string, string>? BuildRouteParameterOverrides(
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        Dictionary<string, string> seededIds,
        IReadOnlyDictionary<string, string>? explicitOverrides = null,
        EnterpriseSecurityAuditOptions? cfg = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues = null,
        IReadOnlySet<string>? protectedPersonaIds = null)
    {
        List<(string ParamName, string? PrecedingSegment)> entityParams =
            ExtractRouteParameterPrecedingSegments(endpoint.Transport.RouteTemplate);

        if (entityParams.Count == 0)
        {
            return explicitOverrides;
        }

        Dictionary<string, string> merged = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> parentAssignedIds = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < entityParams.Count; i++)
        {
            (string paramName, string? precedingSegment) = entityParams[i];
            bool isLeaf = i == entityParams.Count - 1;
            bool isGuidRouteParam = EndpointPayloadSynthesizer.IsGuidLikeStringParameterName(paramName)
                || endpoint.Transport.RouteTemplate.Contains($"{{{paramName}:guid}}", StringComparison.OrdinalIgnoreCase);

            // For non-GUID natural-key route parameters (e.g. {code}, {listKey}, {linerCode}, {vesCd}, {topicName}, {username}),
            // prefer a real harvested natural key over a surrogate GUID primary key.
            if (!isGuidRouteParam &&
                EndpointPayloadSynthesizer.TryResolveHarvestedFieldValue(
                    paramName,
                    endpoint.Transport.RouteTemplate,
                    harvestedFieldValues,
                    protectedPersonaIds,
                    out string naturalKeyVal))
            {
                merged[paramName] = naturalKeyVal;
                parentAssignedIds.Add(naturalKeyVal);
                continue;
            }

            if (!isLeaf)
            {
                if (EndpointPayloadSynthesizer.TryResolveTypedResourceId(
                        paramName,
                        endpoint.Transport.RouteTemplate,
                        cfg,
                        disposableTargetEntityIds: null,
                        protectedPersonaIds: null,
                        out string typedParentId) ||
                    TryLookupSeededFamilyId(seededIds, precedingSegment, out typedParentId) ||
                    TryLookupSeededFamilyByParamHint(seededIds, paramName, parentAssignedIds, out typedParentId))
                {
                    merged[paramName] = typedParentId;
                    parentAssignedIds.Add(typedParentId);
                }
            }
            else
            {
                bool hasFamilyId = EndpointPayloadSynthesizer.TryResolveTypedResourceId(
                        paramName,
                        endpoint.Transport.RouteTemplate,
                        cfg,
                        disposableTargetEntityIds: null,
                        protectedPersonaIds: null,
                        out string leafFamilyId)
                    || TryLookupSeededFamilyId(seededIds, precedingSegment, out leafFamilyId)
                    || TryLookupSeededFamilyByParamHint(seededIds, paramName, parentAssignedIds, out leafFamilyId);

                if (entityParams.Count == 1)
                {
                    if (!string.IsNullOrWhiteSpace(targetEntityId))
                    {
                        merged[paramName] = targetEntityId;
                    }
                    else if (hasFamilyId)
                    {
                        merged[paramName] = leafFamilyId;
                    }
                }
                else if (hasFamilyId)
                {
                    if (!string.IsNullOrWhiteSpace(targetEntityId) && !parentAssignedIds.Contains(targetEntityId))
                    {
                        merged[paramName] = targetEntityId;
                    }
                    else
                    {
                        merged[paramName] = leafFamilyId;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(targetEntityId) && !parentAssignedIds.Contains(targetEntityId))
                {
                    merged[paramName] = targetEntityId;
                }
                else
                {
                    // Multi-ID route whose leaf sub-parameter has no seeded entity family (e.g. /workspaces/{id}/pending/{visitId}):
                    // never reuse the parent workspace ID or borrow an unrelated family ID; generate a deterministic distinct GUID.
                    merged[paramName] = CreateDeterministicPlaceholderGuid(endpoint.EndpointId, paramName);
                }
            }
        }

        if (explicitOverrides is not null)
        {
            foreach (KeyValuePair<string, string> kvp in explicitOverrides)
            {
                merged[kvp.Key] = kvp.Value;
            }
        }

        return merged.Count > 0 ? merged : explicitOverrides;
    }

    private static readonly HashSet<string> GenericIdParamRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "id",
        "entity",
        "item",
        "record",
        "object",
        "resource",
        "key",
        "guid",
        "uid",
        "target",
        "parent",
        "child"
    };

    private static string? ExtractResourceHintFromParamName(string? paramName)
    {
        if (string.IsNullOrWhiteSpace(paramName))
        {
            return null;
        }

        string trimmed = paramName.Trim();
        foreach (string suffix in new[] { "Uuid", "Guid", "Uid", "Key", "Id" })
        {
            if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && trimmed.Length > suffix.Length)
            {
                trimmed = trimmed[..^suffix.Length];
                break;
            }
        }

        string? compact = NormalizeCompactResourceToken(trimmed);
        string? singular = Singularize(compact);
        if (string.IsNullOrWhiteSpace(singular) ||
            singular.Length < 3 ||
            GenericIdParamRoots.Contains(singular))
        {
            return null;
        }

        return singular;
    }

    private static bool TryLookupSeededFamilyByParamHint(
        Dictionary<string, string> seededIds,
        string? paramName,
        HashSet<string>? excludeIds,
        out string entityId)
    {
        string? hint = ExtractResourceHintFromParamName(paramName);
        if (string.IsNullOrWhiteSpace(hint))
        {
            entityId = string.Empty;
            return false;
        }

        if (TryLookupSeededFamilyId(seededIds, hint, out string directFound) &&
            (excludeIds is null || !excludeIds.Contains(directFound)))
        {
            entityId = directFound;
            return true;
        }

        // Compound family suffix lookup (e.g. param "visitId" -> hint "visit" matches seeded family "vessel-visits").
        foreach (KeyValuePair<string, string> kvp in seededIds)
        {
            if (string.IsNullOrWhiteSpace(kvp.Key) ||
                string.IsNullOrWhiteSpace(kvp.Value) ||
                kvp.Key.StartsWith('/') ||
                kvp.Key.Contains(' ') ||
                string.Equals(kvp.Key, "*", StringComparison.Ordinal))
            {
                continue;
            }

            if (excludeIds is not null && excludeIds.Contains(kvp.Value))
            {
                continue;
            }

            if (ResourceTokenMatchesCompoundSuffix(kvp.Key, hint, minSuffixLength: 4))
            {
                entityId = kvp.Value;
                return true;
            }
        }

        entityId = string.Empty;
        return false;
    }

    private static string CreateDeterministicPlaceholderGuid(string endpointId, string paramName)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"msec-leaf-placeholder||{endpointId}||{paramName}"));
        byte[] guidBytes = new byte[16];
        Array.Copy(hash, guidBytes, 16);
        guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x40);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
        return new Guid(guidBytes).ToString("D");
    }

    private static bool ResourceTokenMatchesCompoundSuffix(string? candidate, string? family, int minSuffixLength = 5)
    {
        string? normCandidate = Singularize(NormalizeCompactResourceToken(candidate));
        string? normFamily = Singularize(NormalizeCompactResourceToken(family));
        if (string.IsNullOrWhiteSpace(normCandidate) ||
            string.IsNullOrWhiteSpace(normFamily) ||
            normFamily.Length < minSuffixLength ||
            normCandidate.Length <= normFamily.Length)
        {
            return false;
        }

        return normCandidate.EndsWith(normFamily, StringComparison.OrdinalIgnoreCase);
    }

    private static string GenerateProbeCorrelationId() =>
        $"msec-{Guid.NewGuid():N}"[..21];

    private static string EnsureProbeCorrelationIdHeader(HttpRequestMessage request)
    {
        if (request.Headers.TryGetValues("X-Correlation-Id", out IEnumerable<string>? existingValues))
        {
            string? existing = existingValues.FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v))?.Trim();
            if (!string.IsNullOrWhiteSpace(existing))
            {
                return existing;
            }

            request.Headers.Remove("X-Correlation-Id");
        }

        string generated = GenerateProbeCorrelationId();
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", generated);
        return generated;
    }

    private static string SanitizeResolvedRoute(string? requestUri)
    {
        if (string.IsNullOrWhiteSpace(requestUri))
        {
            return string.Empty;
        }

        string path = requestUri.Trim();
        int queryIdx = path.IndexOf('?');
        if (queryIdx >= 0)
        {
            path = path[..queryIdx];
        }

        int fragmentIdx = path.IndexOf('#');
        if (fragmentIdx >= 0)
        {
            path = path[..fragmentIdx];
        }

        path = JwtRedactRegex.Replace(path, "[REDACTED_JWT]");
        path = path.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace(";", ",", StringComparison.Ordinal)
            .Trim();

        return path.Length > 240 ? path[..240] : path;
    }

    internal static bool IsValidationRejectionResponse(
        int statusCode,
        string? rejectionCode,
        string? responseBody,
        IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        if (statusCode != (int)HttpStatusCode.BadRequest)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rejectionCode) &&
            (rejectionCode.Contains("VALIDATION", StringComparison.OrdinalIgnoreCase) ||
             rejectionCode.Contains("INVALID", StringComparison.OrdinalIgnoreCase) ||
             rejectionCode.Contains("BAD_REQUEST", StringComparison.OrdinalIgnoreCase) ||
             rejectionCode.Contains("REQUIRED", StringComparison.OrdinalIgnoreCase) ||
             rejectionCode.Contains("FORMAT", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        if (responseBody.Contains("TValidationException", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string trimmed = responseBody.Trim();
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

            if (HasValidationErrorPayload(doc.RootElement))
            {
                return true;
            }

            if (TryGetJsonPropertyIgnoreCase(doc.RootElement, "error", out JsonElement nestedError) &&
                nestedError.ValueKind == JsonValueKind.Object &&
                HasValidationErrorPayload(nestedError))
            {
                return true;
            }

            return false;
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Could not parse 400 response body as JSON while checking validation rejection markers: {Message}",
                ex.Message);
            return false;
        }
    }

    private static bool HasValidationErrorPayload(JsonElement element)
    {
        if (TryGetJsonPropertyIgnoreCase(element, "validationErrors", out JsonElement validationErrors))
        {
            if ((validationErrors.ValueKind == JsonValueKind.Object && validationErrors.EnumerateObject().Any()) ||
                (validationErrors.ValueKind == JsonValueKind.Array && validationErrors.GetArrayLength() > 0) ||
                (validationErrors.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(validationErrors.GetString())))
            {
                return true;
            }
        }

        if (TryGetJsonPropertyIgnoreCase(element, "errors", out JsonElement errors))
        {
            if ((errors.ValueKind == JsonValueKind.Object && errors.EnumerateObject().Any()) ||
                (errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ExtractRejectionCode(string? responseBody, IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        string trimmed = responseBody.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            JsonElement root = doc.RootElement;
            string? codeVal = TryReadJsonStringKeys(root, "code", "errorCode");
            string? detailVal = TryReadJsonStringKeys(root, "error", "title", "message");

            if (string.IsNullOrWhiteSpace(codeVal) &&
                TryGetJsonPropertyIgnoreCase(root, "error", out JsonElement nestedError) &&
                nestedError.ValueKind == JsonValueKind.Object)
            {
                codeVal = TryReadJsonStringKeys(nestedError, "code", "errorCode");
                detailVal ??= TryReadJsonStringKeys(nestedError, "title", "message");
            }

            string? combined = !string.IsNullOrWhiteSpace(codeVal) && !string.IsNullOrWhiteSpace(detailVal)
                && !string.Equals(codeVal, detailVal, StringComparison.OrdinalIgnoreCase)
                    ? $"{codeVal}: {detailVal}"
                    : FirstNonEmpty(codeVal, detailVal);

            if (string.IsNullOrWhiteSpace(combined))
            {
                return null;
            }

            string sanitized = JwtRedactRegex.Replace(combined, "[REDACTED_JWT]");
            sanitized = SensitiveJsonValueRedactRegex.Replace(sanitized, "$1[REDACTED]$3");
            sanitized = sanitized
                .Replace("\r", " ", StringComparison.Ordinal)
                .Replace("\n", " ", StringComparison.Ordinal)
                .Replace(";", ",", StringComparison.Ordinal)
                .Trim();

            return sanitized.Length > 120 ? sanitized[..120] : sanitized;
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Could not parse 4xx response body as JSON while extracting RejectionCode: {Message}",
                ex.Message);
            return null;
        }
    }

    private static string? TryReadJsonStringKeys(JsonElement obj, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (TryGetJsonPropertyIgnoreCase(obj, key, out JsonElement val))
            {
                if (val.ValueKind == JsonValueKind.String)
                {
                    string? text = val.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        return text;
                    }
                }
                else if (val.ValueKind == JsonValueKind.Number)
                {
                    return val.GetRawText().Trim();
                }
            }
        }

        return null;
    }

    private static readonly string[] BusinessPreconditionCodePrefixes =
    [
        "GUARD_",
        "CONFLICT_",
        "NOT_FOUND_",
        "BUSINESS"
    ];

    internal static bool HasBusinessPreconditionCodePrefix(string? rejectionCode)
    {
        if (string.IsNullOrWhiteSpace(rejectionCode))
        {
            return false;
        }

        string trimmed = rejectionCode.Trim();
        foreach (string prefix in BusinessPreconditionCodePrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsBusinessPreconditionRejection(
        int statusCode,
        string? rejectionCode,
        string? responseBody,
        IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        if (statusCode is < 400 or >= 500)
        {
            return false;
        }

        if (IsValidationRejectionResponse(statusCode, rejectionCode, responseBody, logger))
        {
            return false;
        }

        if (HasBusinessPreconditionCodePrefix(rejectionCode))
        {
            return true;
        }

        if (statusCode is (int)HttpStatusCode.Conflict or (int)HttpStatusCode.UnprocessableEntity)
        {
            return HasRecognizedBusinessErrorPayload(responseBody, logger);
        }

        return false;
    }

    private static bool HasRecognizedBusinessErrorPayload(
        string? responseBody,
        IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        string trimmed = responseBody.Trim();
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

            JsonElement root = doc.RootElement;
            string? codeVal = TryReadJsonStringKeys(root, "code", "errorCode");
            if (string.IsNullOrWhiteSpace(codeVal) &&
                TryGetJsonPropertyIgnoreCase(root, "error", out JsonElement nestedErrorForCode) &&
                nestedErrorForCode.ValueKind == JsonValueKind.Object)
            {
                codeVal = TryReadJsonStringKeys(nestedErrorForCode, "code", "errorCode");
            }

            if (!string.IsNullOrWhiteSpace(codeVal))
            {
                if (codeVal.Contains("VALIDATION", StringComparison.OrdinalIgnoreCase) ||
                    codeVal.Contains("MODEL_BINDING", StringComparison.OrdinalIgnoreCase) ||
                    codeVal.Contains("BAD_REQUEST", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                return true;
            }

            if (HasValidationErrorPayload(root))
            {
                return false;
            }

            if (TryGetJsonPropertyIgnoreCase(root, "error", out JsonElement nestedError) &&
                nestedError.ValueKind == JsonValueKind.Object)
            {
                if (HasValidationErrorPayload(nestedError))
                {
                    return false;
                }

                string? nestedDetail = TryReadJsonStringKeys(nestedError, "message", "detail", "title");
                if (!string.IsNullOrWhiteSpace(nestedDetail))
                {
                    return true;
                }
            }

            string? titleVal = TryReadJsonStringKeys(root, "title");
            if (!string.IsNullOrWhiteSpace(titleVal) &&
                titleVal.Contains("validation error", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string? detailVal = TryReadJsonStringKeys(root, "message", "detail", "title", "error");
            return !string.IsNullOrWhiteSpace(detailVal);
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Could not parse 409/422 response body as JSON while checking business precondition error payload: {Message}",
                ex.Message);
            return false;
        }
    }

    private static string FormatProbeAuditSuffix(
        string? resolvedRoute,
        string? probeCorrelationId,
        OwnerBaselineCapture? ownerBaseline,
        string? rejectionCode = null,
        MApiSecurityEndpointNode? probedEndpoint = null,
        IReadOnlyList<string>? hydratedQueryParameters = null)
    {
        StringBuilder sb = new();
        if (!string.IsNullOrWhiteSpace(rejectionCode))
        {
            sb.Append($"; RejectionCode={rejectionCode}");
        }

        if (!string.IsNullOrWhiteSpace(resolvedRoute))
        {
            sb.Append($"; ResolvedRoute={resolvedRoute}");
        }

        if (hydratedQueryParameters is { Count: > 0 })
        {
            string formattedQuery = string.Join("&", hydratedQueryParameters.Select(static p => $"{p}=<redacted>"));
            sb.Append($"; HydratedQuery={formattedQuery}");
        }

        if (ownerBaseline is not null)
        {
            string? baselineMethod = !string.IsNullOrWhiteSpace(ownerBaseline.HttpMethod)
                ? ownerBaseline.HttpMethod.ToUpperInvariant()
                : ExtractMethodFromEndpointId(ownerBaseline.EndpointId);

            bool usedDifferentEndpoint = probedEndpoint is not null
                && !string.IsNullOrWhiteSpace(ownerBaseline.EndpointId)
                && !string.Equals(ownerBaseline.EndpointId, probedEndpoint.EndpointId, StringComparison.OrdinalIgnoreCase);

            if (usedDifferentEndpoint)
            {
                if (!string.IsNullOrWhiteSpace(baselineMethod))
                {
                    sb.Append($"; OwnerBaselineMethod={baselineMethod}");
                }

                sb.Append($"; OwnerBaselineEndpoint={ownerBaseline.EndpointId}");
            }
            else if (!string.IsNullOrWhiteSpace(baselineMethod))
            {
                sb.Append($"; OwnerBaselineMethod={baselineMethod}");
            }
        }

        if (!string.IsNullOrWhiteSpace(probeCorrelationId))
        {
            sb.Append($"; ProbeCorrelationId={probeCorrelationId}");
        }

        if (!string.IsNullOrWhiteSpace(ownerBaseline?.ProbeCorrelationId))
        {
            sb.Append($"; OwnerCorrelationId={ownerBaseline.ProbeCorrelationId}");
        }

        return sb.ToString();
    }

    private static string? ExtractMethodFromEndpointId(string? endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            return null;
        }

        string trimmed = endpointId.Trim();
        int spaceIndex = trimmed.IndexOf(' ');
        if (spaceIndex <= 0)
        {
            return null;
        }

        return trimmed[..spaceIndex].ToUpperInvariant();
    }

    private static IReadOnlyList<ServiceDescriptor> ExtractServiceDescriptors(ISecurityTestHostContext hostContext)
    {
        if (hostContext.Properties.TryGetValue("Muonroi.SecurityTesting.ServiceDescriptors", out object? rawDescriptors) &&
            rawDescriptors is IEnumerable<ServiceDescriptor> descriptors)
        {
            return [.. descriptors];
        }

        return [];
    }

    private IReadOnlyList<DbContext> ResolveScopedDbContextsResilient(
        IServiceProvider scopedServices,
        string operationContext)
    {
        try
        {
            return EndpointPayloadSynthesizer.ResolveScopedDbContexts(scopedServices);
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[StatefulCrudAttackRunner] Bulk ResolveScopedDbContexts failed during {Context}: {Message}. Falling back to per-DbContext resolution.",
                operationContext,
                ex.Message);
        }

        List<DbContext> contexts = [];
        HashSet<DbContext> unique = new(ReferenceEqualityComparer.Instance);
        HashSet<Type> candidateTypes = [];

        try
        {
            RegisteredDbContextRegistry? registry = scopedServices.GetService<RegisteredDbContextRegistry>();
            if (registry is not null)
            {
                foreach (Type dbType in registry.DbContextTypes)
                {
                    candidateTypes.Add(dbType);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[StatefulCrudAttackRunner] Failed resolving RegisteredDbContextRegistry during {Context}: {Message}",
                operationContext,
                ex.Message);
        }

        candidateTypes.Add(typeof(DbContext));
        foreach (Type discovered in DiscoverLoadedNonAbstractDbContextTypes())
        {
            candidateTypes.Add(discovered);
        }

        foreach (Type dbType in candidateTypes)
        {
            try
            {
                if (scopedServices.GetService(dbType) is DbContext db && unique.Add(db))
                {
                    contexts.Add(db);
                }
            }
            catch (Exception ex)
            {
                _logger?.Warn(
                    "[StatefulCrudAttackRunner] Failed resolving DbContext '{DbContextType}' during {Context}: {Message}",
                    dbType.FullName ?? dbType.Name,
                    operationContext,
                    ex.Message);
            }
        }

        return contexts;
    }

    private IEnumerable<Type> DiscoverLoadedNonAbstractDbContextTypes()
    {
        List<Type> results = [];
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic)
            {
                continue;
            }

            string? asmName = asm.GetName().Name;
            if (string.IsNullOrWhiteSpace(asmName) || IsExcludedTenantScanAssembly(asmName))
            {
                continue;
            }

            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException rtle)
            {
                types = rtle.Types.OfType<Type>().ToArray();
            }
            catch (Exception ex)
            {
                _logger?.Debug(
                    "[StatefulCrudAttackRunner] Skipped scanning assembly '{Assembly}' for DbContext types: {Message}",
                    asmName,
                    ex.Message);
                continue;
            }

            foreach (Type t in types)
            {
                if (!t.IsAbstract && !t.IsInterface && !t.IsGenericTypeDefinition && typeof(DbContext).IsAssignableFrom(t))
                {
                    results.Add(t);
                }
            }
        }

        return results;
    }

    private static PropertyInfo? ResolveSinglePrimaryKeyProperty(IEntityType entityType)
    {
        IKey? pk = entityType.FindPrimaryKey();
        if (pk is not null && pk.Properties.Count == 1 && pk.Properties[0].PropertyInfo is PropertyInfo efPkProp)
        {
            return efPkProp;
        }

        PropertyInfo[] props = entityType.ClrType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo? keyAttrProp = props.FirstOrDefault(static p =>
            p.GetCustomAttributes(inherit: true).Any(static a =>
                string.Equals(a.GetType().Name, "KeyAttribute", StringComparison.Ordinal)));
        if (keyAttrProp is not null)
        {
            return keyAttrProp;
        }

        return entityType.ClrType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
    }

    private static Expression? BuildNotSoftDeletedExpression<TEntity>(ParameterExpression param)
        where TEntity : class
    {
        PropertyInfo? isDeletedProp = typeof(TEntity).GetProperty("IsDeleted", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        if (isDeletedProp is not null && isDeletedProp.PropertyType == typeof(bool))
        {
            return Expression.Equal(Expression.Property(param, isDeletedProp), Expression.Constant(false));
        }

        return null;
    }

    private static readonly string[] EntityTenantColumnPropertyNames =
    [
        "TenantId",
        "TenantIdentifier",
        "SiteCode",
        "TerminalId",
        "TerminalCode"
    ];

    private static Expression? BuildAcceptedTenantMatchExpression<TEntity>(
        ParameterExpression param,
        IReadOnlyList<string> acceptedTenantTokens)
        where TEntity : class
    {
        if (acceptedTenantTokens.Count == 0)
        {
            return null;
        }

        PropertyInfo? tenantProp = null;
        foreach (string candidatePropName in EntityTenantColumnPropertyNames)
        {
            PropertyInfo? found = typeof(TEntity).GetProperty(
                candidatePropName,
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (found is not null)
            {
                tenantProp = found;
                break;
            }
        }

        if (tenantProp is null)
        {
            return null;
        }

        Type underlyingTenantType = Nullable.GetUnderlyingType(tenantProp.PropertyType) ?? tenantProp.PropertyType;
        Expression? combined = null;

        foreach (string token in acceptedTenantTokens)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            Expression? match = null;
            if (underlyingTenantType == typeof(string))
            {
                match = Expression.Equal(
                    Expression.Property(param, tenantProp),
                    Expression.Constant(token, tenantProp.PropertyType));
            }
            else if (underlyingTenantType == typeof(Guid) && Guid.TryParse(token, out Guid tenantGuid))
            {
                object boxed = tenantProp.PropertyType == typeof(Guid?) ? (Guid?)tenantGuid : tenantGuid;
                match = Expression.Equal(
                    Expression.Property(param, tenantProp),
                    Expression.Constant(boxed, tenantProp.PropertyType));
            }

            if (match is not null)
            {
                combined = combined is null ? match : Expression.OrElse(combined, match);
            }
        }

        return combined;
    }

    private static IReadOnlyList<string> BuildAcceptedTenantTokens(
        string? configuredTenantAId,
        ResolvedTenantCandidate candidate)
    {
        HashSet<string> tokens = new(StringComparer.OrdinalIgnoreCase);
        void AddIfPresent(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                tokens.Add(value.Trim());
            }
        }

        AddIfPresent(configuredTenantAId);
        AddIfPresent(candidate.EffectiveTenantId);
        AddIfPresent(candidate.EffectiveTenantIdentifier);
        AddIfPresent(candidate.ConfigTenantId);
        AddIfPresent(candidate.ConfigTenantIdentifier);
        return [.. tokens];
    }

    // -------------------------------------------------------------------------
    // B2 Generic Multi-Tenant Scope Bootstrap (Zero Project-Specific Dependencies)
    // -------------------------------------------------------------------------

    private sealed record ConfiguredTenantEntry(string? Id, string? Identifier);

    private sealed record ResolvedTenantCandidate(
        object? ResolvedTenantInfo,
        string? EffectiveTenantId,
        string? EffectiveTenantIdentifier,
        string? ConfigTenantId,
        string? ConfigTenantIdentifier,
        List<string> Mechanisms);

    private sealed class BootstrappedTenantScope(
        bool isBootstrapped,
        string? tenantId,
        string? tenantIdentifier,
        IReadOnlyList<IDisposable> disposables,
        Action? cleanupAction,
        IMLog<StatefulCrudAttackRunner>? logger) : IDisposable
    {
        public bool IsBootstrapped { get; } = isBootstrapped;

        public string? TenantId { get; } = tenantId;

        public string? TenantIdentifier { get; } = tenantIdentifier;

        public void Dispose()
        {
            for (int i = disposables.Count - 1; i >= 0; i--)
            {
                try
                {
                    disposables[i].Dispose();
                }
                catch (Exception ex)
                {
                    logger?.Warn(
                        "[StatefulCrudAttackRunner] Disposing tenant bootstrap scope handle failed: {Message}",
                        ex.Message);
                }
            }

            if (cleanupAction is not null)
            {
                try
                {
                    cleanupAction();
                }
                catch (Exception ex)
                {
                    logger?.Warn(
                        "[StatefulCrudAttackRunner] Tenant bootstrap cleanup action failed: {Message}",
                        ex.Message);
                }
            }
        }
    }

    private sealed record CachedTenantExtensions(
        IReadOnlyList<MethodInfo> ResolveTenantMethods,
        IReadOnlyList<MethodInfo> ApplyTenantMethods,
        IReadOnlyList<MethodInfo> ClearTenantMethods)
    {
        public static CachedTenantExtensions Empty { get; } = new([], [], []);

        public bool HasAny =>
            ResolveTenantMethods.Count > 0 || ApplyTenantMethods.Count > 0 || ClearTenantMethods.Count > 0;
    }

    private sealed record CachedTenantServiceTypes(
        IReadOnlyList<Type> StoreTypes,
        IReadOnlyList<Type> SetterTypes)
    {
        public static CachedTenantServiceTypes Empty { get; } = new([], []);
    }

    private static readonly ConcurrentDictionary<Assembly, CachedTenantExtensions> TenantExtensionMethodCache = new();
    private static readonly ConcurrentDictionary<Assembly, CachedTenantServiceTypes> TenantServiceTypeCache = new();

    private async Task<ResolvedTenantCandidate> ResolveTenantCandidateInScopeAsync(
        IServiceProvider scopeServices,
        IConfiguration? config,
        string? preferredTenantIdentifier,
        IReadOnlyList<ServiceDescriptor> descriptors,
        CancellationToken ct)
    {
        List<ConfiguredTenantEntry> configTenants = ExtractConfiguredTenants(config);
        ConfiguredTenantEntry? primaryConfig = SelectPreferredConfigTenant(configTenants, preferredTenantIdentifier);

        object? resolvedTenantInfo = null;
        string? storeTenantId = null;
        string? storeTenantIdentifier = null;
        List<string> mechanisms = [];

        string[] candidateIdentifiers = new[]
            {
                primaryConfig?.Identifier,
                primaryConfig?.Id,
                preferredTenantIdentifier
            }
            .OfType<string>()
            .Select(static s => s.Trim())
            .Where(static s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Step 1A: Try generic static ResolveTenantAsync(IServiceProvider, string [, CancellationToken]) extension methods.
        foreach (string candidateIdentifier in candidateIdentifiers)
        {
            object? resolvedViaExtension = await TryInvokeResolveTenantExtensionAsync(scopeServices, candidateIdentifier, ct);
            if (resolvedViaExtension is not null)
            {
                resolvedTenantInfo = resolvedViaExtension;
                (storeTenantId, storeTenantIdentifier) = ExtractTenantIdentity(resolvedTenantInfo);
                mechanisms.Add("ResolveTenantAsync");
                break;
            }
        }

        // Step 1B: Query registered *MultiTenantStore* / *TenantStore* services.
        if (resolvedTenantInfo is null)
        {
            foreach (Type storeServiceType in ResolveTenantStoreServiceTypes(descriptors))
            {
                try
                {
                    object? store = scopeServices.GetService(storeServiceType);
                    if (store is null)
                    {
                        continue;
                    }

                    List<object> storeTenants = await QueryTenantStoreAsync(
                        store,
                        storeServiceType,
                        candidateIdentifiers,
                        ct);

                    if (storeTenants.Count > 0)
                    {
                        resolvedTenantInfo = SelectPreferredTenantObject(storeTenants, candidateIdentifiers);
                        if (resolvedTenantInfo is not null)
                        {
                            (storeTenantId, storeTenantIdentifier) = ExtractTenantIdentity(resolvedTenantInfo);
                            mechanisms.Add(storeServiceType.Name);
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger?.Warn(
                        "[StatefulCrudAttackRunner] Failed querying tenant store '{StoreType}' during DB discovery bootstrap: {Message}",
                        storeServiceType.FullName ?? storeServiceType.Name,
                        ex.Message);
                }
            }
        }

        string? effectiveTenantId = FirstNonEmpty(
            storeTenantId,
            primaryConfig?.Id,
            storeTenantIdentifier,
            primaryConfig?.Identifier,
            preferredTenantIdentifier);

        string? effectiveTenantIdentifier = FirstNonEmpty(
            storeTenantIdentifier,
            primaryConfig?.Identifier,
            storeTenantId,
            primaryConfig?.Id,
            preferredTenantIdentifier);

        return new ResolvedTenantCandidate(
            ResolvedTenantInfo: resolvedTenantInfo,
            EffectiveTenantId: effectiveTenantId,
            EffectiveTenantIdentifier: effectiveTenantIdentifier,
            ConfigTenantId: primaryConfig?.Id,
            ConfigTenantIdentifier: primaryConfig?.Identifier,
            Mechanisms: mechanisms);
    }

    /// <summary>
    /// Applies the resolved tenant SYNCHRONOUSLY inside the caller's <see cref="ExecutionContext"/> so any
    /// <see cref="AsyncLocal{T}"/>-backed multi-tenant or work-context accessors remain active for subsequent
    /// <see cref="DbContext"/> resolution and queries.
    /// </summary>
    private BootstrappedTenantScope ApplyResolvedTenantSynchronouslyInScope(
        IServiceProvider scopeServices,
        ResolvedTenantCandidate candidate,
        IReadOnlyList<ServiceDescriptor> descriptors)
    {
        object? resolvedTenantInfo = candidate.ResolvedTenantInfo;
        string? effectiveTenantId = candidate.EffectiveTenantId;
        string? effectiveTenantIdentifier = candidate.EffectiveTenantIdentifier;
        List<string> mechanisms = [.. candidate.Mechanisms];
        List<IDisposable> disposables = [];
        Action? cleanupAction = null;

        // Step 2: Check generic static ApplyTenant(IServiceProvider, TTenantInfo) extension methods.
        if (resolvedTenantInfo is not null &&
            TryInvokeApplyTenantExtension(scopeServices, resolvedTenantInfo, out Action? clearAction))
        {
            mechanisms.Add("ApplyTenant");
            cleanupAction = clearAction;
        }

        // Step 3: Populate registered *MultiTenantContextSetter* / *MultiTenantContextAccessor* / *TenantContext* / *WorkContext* services.
        HashSet<object> touchedInstances = new(ReferenceEqualityComparer.Instance);
        foreach (Type serviceType in ResolveTenantSetterServiceTypes(descriptors))
        {
            string serviceName = serviceType.Name;
            bool isMultiTenantSetter =
                serviceName.Contains("MultiTenantContextSetter", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("MultiTenantContextAccessor", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("TenantContextSetter", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("TenantContextAccessor", StringComparison.OrdinalIgnoreCase);

            bool isWorkContextAccessor =
                serviceName.Contains("WorkContextAccessor", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("WorkContextSetter", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("WorkContext", StringComparison.OrdinalIgnoreCase);

            bool isStandardTenantSetter =
                serviceName.Contains("TenantContext", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("TenantSetter", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("CurrentTenant", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("TenantAccessor", StringComparison.OrdinalIgnoreCase);

            if (!isMultiTenantSetter && !isWorkContextAccessor && !isStandardTenantSetter)
            {
                continue;
            }

            try
            {
                object? service = scopeServices.GetService(serviceType);
                if (service is null || !touchedInstances.Add(service))
                {
                    continue;
                }

                if (isMultiTenantSetter)
                {
                    if (TryPopulateMultiTenantSetter(service, resolvedTenantInfo, effectiveTenantId, effectiveTenantIdentifier, disposables))
                    {
                        mechanisms.Add(serviceType.Name);
                    }
                }
                else if (isWorkContextAccessor)
                {
                    if (TryPopulateWorkContextAccessor(service, resolvedTenantInfo, effectiveTenantId, effectiveTenantIdentifier, disposables))
                    {
                        mechanisms.Add(serviceType.Name);
                    }
                }
                else if (isStandardTenantSetter)
                {
                    if (TryPopulateStandardTenantContext(service, resolvedTenantInfo, effectiveTenantId, effectiveTenantIdentifier, disposables))
                    {
                        mechanisms.Add(serviceType.Name);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.Warn(
                    "[StatefulCrudAttackRunner] Could not bootstrap tenant context on service '{ServiceType}': {Message}",
                    serviceType.FullName ?? serviceType.Name,
                    ex.Message);
            }
        }

        return new BootstrappedTenantScope(
            isBootstrapped: mechanisms.Count > 0,
            tenantId: effectiveTenantId,
            tenantIdentifier: effectiveTenantIdentifier,
            disposables: disposables,
            cleanupAction: cleanupAction,
            logger: _logger);
    }

    private IEnumerable<Type> ResolveTenantStoreServiceTypes(IReadOnlyList<ServiceDescriptor> descriptors)
    {
        HashSet<Type> yielded = [];
        if (descriptors.Count > 0)
        {
            foreach (ServiceDescriptor desc in descriptors)
            {
                if (desc.IsKeyedService || desc.ServiceType.IsGenericTypeDefinition || IsSystemOrMicrosoftType(desc.ServiceType))
                {
                    continue;
                }

                if (desc.ServiceType.Name.Contains("TenantStore", StringComparison.OrdinalIgnoreCase) &&
                    yielded.Add(desc.ServiceType))
                {
                    yield return desc.ServiceType;
                }
            }

            yield break;
        }

        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic)
            {
                continue;
            }

            string? asmName = asm.GetName().Name;
            if (string.IsNullOrWhiteSpace(asmName) || IsExcludedTenantScanAssembly(asmName))
            {
                continue;
            }

            CachedTenantServiceTypes cached = TenantServiceTypeCache.GetOrAdd(
                asm,
                a => ScanAssemblyForTenantServiceTypes(a, _logger));
            foreach (Type storeType in cached.StoreTypes)
            {
                if (yielded.Add(storeType))
                {
                    yield return storeType;
                }
            }
        }
    }

    private IEnumerable<Type> ResolveTenantSetterServiceTypes(IReadOnlyList<ServiceDescriptor> descriptors)
    {
        HashSet<Type> yielded = [];
        if (descriptors.Count > 0)
        {
            foreach (ServiceDescriptor desc in descriptors)
            {
                if (desc.IsKeyedService || desc.ServiceType.IsGenericTypeDefinition || IsSystemOrMicrosoftType(desc.ServiceType))
                {
                    continue;
                }

                if (IsTenantSetterOrContextTypeName(desc.ServiceType.Name) && yielded.Add(desc.ServiceType))
                {
                    yield return desc.ServiceType;
                }
            }

            yield break;
        }

        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic)
            {
                continue;
            }

            string? asmName = asm.GetName().Name;
            if (string.IsNullOrWhiteSpace(asmName) || IsExcludedTenantScanAssembly(asmName))
            {
                continue;
            }

            CachedTenantServiceTypes cached = TenantServiceTypeCache.GetOrAdd(
                asm,
                a => ScanAssemblyForTenantServiceTypes(a, _logger));
            foreach (Type setterType in cached.SetterTypes)
            {
                if (yielded.Add(setterType))
                {
                    yield return setterType;
                }
            }
        }
    }

    private static CachedTenantServiceTypes ScanAssemblyForTenantServiceTypes(
        Assembly assembly,
        IMLog<StatefulCrudAttackRunner>? logger)
    {
        HashSet<Type> stores = [];
        HashSet<Type> setters = [];

        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException rtle)
        {
            types = rtle.Types.OfType<Type>().ToArray();
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Skipped scanning assembly '{Assembly}' for tenant service types: {Message}",
                assembly.GetName().Name ?? "Unknown",
                ex.Message);
            return CachedTenantServiceTypes.Empty;
        }

        void Classify(Type candidate)
        {
            if (candidate.IsGenericTypeDefinition || IsSystemOrMicrosoftType(candidate))
            {
                return;
            }

            string name = candidate.Name;
            if (name.Contains("TenantStore", StringComparison.OrdinalIgnoreCase))
            {
                stores.Add(candidate);
            }

            if (IsTenantSetterOrContextTypeName(name))
            {
                setters.Add(candidate);
            }
        }

        foreach (Type t in types)
        {
            Classify(t);
            if (!t.IsInterface && !t.IsAbstract && !t.IsGenericTypeDefinition)
            {
                try
                {
                    foreach (Type iface in t.GetInterfaces())
                    {
                        Classify(iface);
                    }
                }
                catch (Exception ex)
                {
                    logger?.Debug(
                        "[StatefulCrudAttackRunner] Skipped inspecting interfaces of '{Type}' during tenant service discovery: {Message}",
                        t.FullName ?? t.Name,
                        ex.Message);
                }
            }
        }

        return new CachedTenantServiceTypes([.. stores], [.. setters]);
    }

    private static bool IsTenantSetterOrContextTypeName(string typeName) =>
        typeName.Contains("MultiTenantContextSetter", StringComparison.OrdinalIgnoreCase)
        || typeName.Contains("MultiTenantContextAccessor", StringComparison.OrdinalIgnoreCase)
        || typeName.Contains("TenantContextSetter", StringComparison.OrdinalIgnoreCase)
        || typeName.Contains("TenantContextAccessor", StringComparison.OrdinalIgnoreCase)
        || typeName.Contains("WorkContextAccessor", StringComparison.OrdinalIgnoreCase)
        || typeName.Contains("WorkContextSetter", StringComparison.OrdinalIgnoreCase)
        || typeName.Contains("WorkContext", StringComparison.OrdinalIgnoreCase)
        || typeName.Contains("TenantContext", StringComparison.OrdinalIgnoreCase)
        || typeName.Contains("TenantSetter", StringComparison.OrdinalIgnoreCase)
        || typeName.Contains("CurrentTenant", StringComparison.OrdinalIgnoreCase)
        || typeName.Contains("TenantAccessor", StringComparison.OrdinalIgnoreCase);

    private static bool IsSystemOrMicrosoftType(Type type)
    {
        string? ns = type.Namespace;
        if (string.IsNullOrWhiteSpace(ns))
        {
            return false;
        }

        return ns.StartsWith("System", StringComparison.Ordinal)
            || ns.StartsWith("Microsoft", StringComparison.Ordinal);
    }

    private static bool IsExcludedTenantScanAssembly(string assemblyName) =>
        assemblyName.StartsWith("System", StringComparison.OrdinalIgnoreCase)
        || assemblyName.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)
        || assemblyName.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase)
        || assemblyName.StartsWith("mscorlib", StringComparison.OrdinalIgnoreCase)
        || assemblyName.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)
        || assemblyName.StartsWith("NSubstitute", StringComparison.OrdinalIgnoreCase)
        || assemblyName.StartsWith("NuGet", StringComparison.OrdinalIgnoreCase)
        || assemblyName.StartsWith("testhost", StringComparison.OrdinalIgnoreCase)
        || assemblyName.StartsWith("Castle", StringComparison.OrdinalIgnoreCase);

    private List<ConfiguredTenantEntry> ExtractConfiguredTenants(IConfiguration? config)
    {
        List<ConfiguredTenantEntry> results = [];
        if (config is null)
        {
            return results;
        }

        try
        {
            Queue<(IConfigurationSection Section, int Depth)> queue = new();
            foreach (IConfigurationSection root in config.GetChildren())
            {
                queue.Enqueue((root, 0));
            }

            while (queue.Count > 0)
            {
                (IConfigurationSection current, int depth) = queue.Dequeue();
                if (depth > 6)
                {
                    continue;
                }

                if (string.Equals(current.Key, "Tenants", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (IConfigurationSection child in current.GetChildren())
                    {
                        string? id = FirstNonEmpty(child["Id"], child["TenantId"]);
                        string? identifier = FirstNonEmpty(
                            child["Identifier"],
                            child["SiteCode"],
                            child["Code"],
                            child["TerminalCode"],
                            child["Name"]);
                        if (!string.IsNullOrWhiteSpace(id) || !string.IsNullOrWhiteSpace(identifier))
                        {
                            results.Add(new ConfiguredTenantEntry(id, identifier));
                        }
                    }

                    continue;
                }

                foreach (IConfigurationSection child in current.GetChildren())
                {
                    queue.Enqueue((child, depth + 1));
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[StatefulCrudAttackRunner] Failed scanning IConfiguration for Tenants sections: {Message}",
                ex.Message);
        }

        return results;
    }

    private static ConfiguredTenantEntry? SelectPreferredConfigTenant(
        IReadOnlyList<ConfiguredTenantEntry> entries,
        string? preferred)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferred))
        {
            ConfiguredTenantEntry? match = entries.FirstOrDefault(e =>
                string.Equals(e.Id, preferred, StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.Identifier, preferred, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return entries[0];
    }

    private static async Task<List<object>> QueryTenantStoreAsync(
        object store,
        Type registeredServiceType,
        string[] candidateIdentifiers,
        CancellationToken ct)
    {
        List<object> tenants = [];
        Type storeType = store.GetType();
        List<Type> searchTypes = [storeType];
        if (!searchTypes.Contains(registeredServiceType))
        {
            searchTypes.Add(registeredServiceType);
        }

        foreach (Type iface in storeType.GetInterfaces())
        {
            if (!searchTypes.Contains(iface))
            {
                searchTypes.Add(iface);
            }
        }

        MethodInfo[] allMethods = searchTypes
            .SelectMany(static t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            .ToArray();

        // Try direct identifier/id lookups first (TryGetByIdentifierAsync, TryGetAsync, GetByIdentifierAsync).
        if (candidateIdentifiers.Length > 0)
        {
            MethodInfo[] lookupMethods = allMethods
                .Where(static m =>
                    (string.Equals(m.Name, "TryGetByIdentifierAsync", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(m.Name, "TryGetAsync", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(m.Name, "GetByIdentifierAsync", StringComparison.OrdinalIgnoreCase))
                    && m.GetParameters().Length >= 1
                    && m.GetParameters()[0].ParameterType == typeof(string)
                    && (m.GetParameters().Length == 1
                        || (m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType == typeof(CancellationToken))))
                .ToArray();

            foreach (MethodInfo lookup in lookupMethods)
            {
                foreach (string idCandidate in candidateIdentifiers)
                {
                    object?[] args = lookup.GetParameters().Length == 2
                        ? [idCandidate, ct]
                        : [idCandidate];
                    object? raw = await AwaitMaybeAsyncResultAsync(lookup.Invoke(store, args), ct);
                    if (raw is not null)
                    {
                        tenants.Add(raw);
                        return tenants;
                    }
                }
            }
        }

        // Fallback: GetAllAsync() / GetAllAsync(CancellationToken).
        MethodInfo? getAll = allMethods.FirstOrDefault(static m =>
            string.Equals(m.Name, "GetAllAsync", StringComparison.OrdinalIgnoreCase)
            && (m.GetParameters().Length == 0
                || (m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(CancellationToken))));

        if (getAll is not null)
        {
            object?[] args = getAll.GetParameters().Length == 1 ? [ct] : [];
            object? raw = await AwaitMaybeAsyncResultAsync(getAll.Invoke(store, args), ct);
            if (raw is System.Collections.IEnumerable enumerable and not string)
            {
                foreach (object? item in enumerable)
                {
                    if (item is not null)
                    {
                        tenants.Add(item);
                    }
                }
            }
        }

        return tenants;
    }

    private static async Task<object?> AwaitMaybeAsyncResultAsync(object? result, CancellationToken ct)
    {
        if (result is null)
        {
            return null;
        }

        if (result is Task task)
        {
            await task.WaitAsync(ct);
            PropertyInfo? resultProp = task.GetType().GetProperty("Result", BindingFlags.Public | BindingFlags.Instance);
            return resultProp?.GetValue(task);
        }

        Type resultType = result.GetType();
        if (resultType.IsGenericType && resultType.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            MethodInfo? asTask = resultType.GetMethod("AsTask", Type.EmptyTypes);
            if (asTask?.Invoke(result, null) is Task valueAsTask)
            {
                await valueAsTask.WaitAsync(ct);
                PropertyInfo? resultProp = valueAsTask.GetType().GetProperty("Result", BindingFlags.Public | BindingFlags.Instance);
                return resultProp?.GetValue(valueAsTask);
            }
        }

        return result;
    }

    private static object? SelectPreferredTenantObject(IReadOnlyList<object> tenants, string[] candidateIdentifiers)
    {
        if (tenants.Count == 0)
        {
            return null;
        }

        foreach (string preferred in candidateIdentifiers)
        {
            foreach (object candidate in tenants)
            {
                (string? id, string? identifier) = ExtractTenantIdentity(candidate);
                if (string.Equals(id, preferred, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(identifier, preferred, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
        }

        return tenants[0];
    }

    private static (string? TenantId, string? TenantIdentifier) ExtractTenantIdentity(object tenantInfo)
    {
        Type type = tenantInfo.GetType();
        string? id = ReadTenantStringProperty(tenantInfo, type, "Id", "TenantId");
        string? identifier = ReadTenantStringProperty(tenantInfo, type, "Identifier", "SiteCode", "Code", "TerminalCode", "Name");
        return (id, identifier);
    }

    private static string? ReadTenantStringProperty(object instance, Type type, params string[] names)
    {
        foreach (string name in names)
        {
            PropertyInfo? prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop is null || !prop.CanRead || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            object? val = prop.GetValue(instance);
            if (val is string s && !string.IsNullOrWhiteSpace(s))
            {
                return s.Trim();
            }

            if (val is Guid g && g != Guid.Empty)
            {
                return g.ToString("D");
            }
        }

        return null;
    }

    private async Task<object?> TryInvokeResolveTenantExtensionAsync(
        IServiceProvider scopeServices,
        string tenantIdentifier,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tenantIdentifier))
        {
            return null;
        }

        foreach (CachedTenantExtensions cached in GetCachedTenantExtensions())
        {
            foreach (MethodInfo method in cached.ResolveTenantMethods)
            {
                if (method.IsGenericMethodDefinition)
                {
                    continue;
                }

                ParameterInfo[] ps = method.GetParameters();
                object?[] args = ps.Length == 3
                    ? [scopeServices, tenantIdentifier, ct]
                    : [scopeServices, tenantIdentifier];

                try
                {
                    object? raw = await AwaitMaybeAsyncResultAsync(method.Invoke(null, args), ct);
                    if (raw is not null)
                    {
                        return raw;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger?.Warn(
                        "[StatefulCrudAttackRunner] ResolveTenantAsync extension '{Type}.{Method}' failed for '{Identifier}': {Message}",
                        method.DeclaringType?.FullName ?? "Unknown",
                        method.Name,
                        tenantIdentifier,
                        ex.Message);
                }
            }
        }

        return null;
    }

    private bool TryInvokeApplyTenantExtension(
        IServiceProvider scopeServices,
        object tenantInfo,
        out Action? clearAction)
    {
        clearAction = null;
        Type tenantInfoType = tenantInfo.GetType();

        foreach (CachedTenantExtensions cached in GetCachedTenantExtensions())
        {
            foreach (MethodInfo rawMethod in cached.ApplyTenantMethods)
            {
                MethodInfo method = rawMethod;
                ParameterInfo[] ps = rawMethod.GetParameters();
                if (ps.Length != 2 || ps[0].ParameterType != typeof(IServiceProvider))
                {
                    continue;
                }

                if (rawMethod.IsGenericMethodDefinition)
                {
                    if (rawMethod.GetGenericArguments().Length != 1)
                    {
                        continue;
                    }

                    try
                    {
                        method = rawMethod.MakeGenericMethod(tenantInfoType);
                        ps = method.GetParameters();
                    }
                    catch (Exception ex)
                    {
                        _logger?.Warn(
                            "[StatefulCrudAttackRunner] Could not specialize generic ApplyTenant '{Type}.{Method}': {Message}",
                            rawMethod.DeclaringType?.FullName ?? "Unknown",
                            rawMethod.Name,
                            ex.Message);
                        continue;
                    }
                }

                if (!ps[1].ParameterType.IsAssignableFrom(tenantInfoType))
                {
                    continue;
                }

                try
                {
                    object? ret = method.Invoke(null, [scopeServices, tenantInfo]);
                    bool applied = ret is not bool b || b;
                    if (applied)
                    {
                        MethodInfo? clearMethod = cached.ClearTenantMethods.FirstOrDefault(m =>
                            m.DeclaringType == rawMethod.DeclaringType)
                            ?? cached.ClearTenantMethods.FirstOrDefault();

                        if (clearMethod is not null)
                        {
                            clearAction = () =>
                            {
                                try
                                {
                                    clearMethod.Invoke(null, [scopeServices]);
                                }
                                catch (Exception clearEx)
                                {
                                    _logger?.Warn(
                                        "[StatefulCrudAttackRunner] ClearTenant cleanup failed: {Message}",
                                        clearEx.Message);
                                }
                            };
                        }

                        return true;
                    }
                }
                catch (Exception ex)
                {
                    _logger?.Warn(
                        "[StatefulCrudAttackRunner] ApplyTenant extension '{Type}.{Method}' failed: {Message}",
                        rawMethod.DeclaringType?.FullName ?? "Unknown",
                        rawMethod.Name,
                        ex.Message);
                }
            }
        }

        return false;
    }

    private IEnumerable<CachedTenantExtensions> GetCachedTenantExtensions()
    {
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic)
            {
                continue;
            }

            string? asmName = asm.GetName().Name;
            if (string.IsNullOrWhiteSpace(asmName) || IsExcludedTenantScanAssembly(asmName))
            {
                continue;
            }

            CachedTenantExtensions entry = TenantExtensionMethodCache.GetOrAdd(
                asm,
                a => ScanAssemblyForTenantExtensions(a, _logger));
            if (entry.HasAny)
            {
                yield return entry;
            }
        }
    }

    private static CachedTenantExtensions ScanAssemblyForTenantExtensions(
        Assembly assembly,
        IMLog<StatefulCrudAttackRunner>? logger)
    {
        List<MethodInfo> resolveMethods = [];
        List<MethodInfo> applyMethods = [];
        List<MethodInfo> clearMethods = [];

        IEnumerable<Type> exportedTypes;
        try
        {
            exportedTypes = assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException rtle)
        {
            exportedTypes = rtle.Types.OfType<Type>().Where(static t => t.IsPublic);
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Skipped scanning assembly '{Assembly}' for tenant extension methods: {Message}",
                assembly.GetName().Name ?? "Unknown",
                ex.Message);
            return CachedTenantExtensions.Empty;
        }

        foreach (Type type in exportedTypes)
        {
            if (!type.IsAbstract || !type.IsSealed)
            {
                continue;
            }

            MethodInfo[] methods;
            try
            {
                methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static);
            }
            catch (Exception ex)
            {
                logger?.Debug(
                    "[StatefulCrudAttackRunner] Skipped inspecting static methods on '{Type}' for tenant extensions: {Message}",
                    type.FullName ?? type.Name,
                    ex.Message);
                continue;
            }

            foreach (MethodInfo method in methods)
            {
                ParameterInfo[] ps = method.GetParameters();
                if (ps.Length == 0 || ps[0].ParameterType != typeof(IServiceProvider))
                {
                    continue;
                }

                if (string.Equals(method.Name, "ResolveTenantAsync", StringComparison.Ordinal)
                    && ((ps.Length == 2 && ps[1].ParameterType == typeof(string))
                        || (ps.Length == 3 && ps[1].ParameterType == typeof(string) && ps[2].ParameterType == typeof(CancellationToken))))
                {
                    resolveMethods.Add(method);
                }
                else if (string.Equals(method.Name, "ApplyTenant", StringComparison.Ordinal)
                    && ps.Length == 2
                    && !ps[1].ParameterType.IsPrimitive
                    && ps[1].ParameterType != typeof(string))
                {
                    applyMethods.Add(method);
                }
                else if (string.Equals(method.Name, "ClearTenant", StringComparison.Ordinal)
                    && ps.Length == 1)
                {
                    clearMethods.Add(method);
                }
            }
        }

        return resolveMethods.Count == 0 && applyMethods.Count == 0 && clearMethods.Count == 0
            ? CachedTenantExtensions.Empty
            : new CachedTenantExtensions(resolveMethods, applyMethods, clearMethods);
    }

    private bool TryPopulateMultiTenantSetter(
        object setter,
        object? tenantInfo,
        string? tenantId,
        string? tenantIdentifier,
        List<IDisposable> disposables)
    {
        Type setterType = setter.GetType();
        bool changed = false;

        foreach (string propName in new[] { "MultiTenantContext", "TenantContext", "Current" })
        {
            PropertyInfo? prop = setterType.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
            if (prop is null || !prop.CanWrite || prop.SetMethod?.IsPublic != true)
            {
                continue;
            }

            if (prop.CanRead && HasPopulatedTenantProperty(prop.GetValue(setter)))
            {
                return true;
            }

            object? contextInstance = CreateMultiTenantContextInstance(prop.PropertyType, setterType.Assembly, tenantInfo, tenantId, tenantIdentifier);
            if (contextInstance is not null)
            {
                prop.SetValue(setter, contextInstance);
                changed = true;
            }
        }

        foreach (MethodInfo method in setterType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (method.IsSpecialName || method.IsGenericMethod)
            {
                continue;
            }

            if (!string.Equals(method.Name, "SetTenant", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "SetMultiTenantContext", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "SetContext", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "ApplyTenant", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "SetTenantId", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "SetCurrentTenant", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "Change", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ParameterInfo[] ps = method.GetParameters();
            if (ps.Length != 1)
            {
                continue;
            }

            Type paramType = ps[0].ParameterType;
            object? arg = null;
            if (paramType == typeof(string) && !string.IsNullOrWhiteSpace(FirstNonEmpty(tenantId, tenantIdentifier)))
            {
                arg = FirstNonEmpty(tenantId, tenantIdentifier);
            }
            else if (tenantInfo is not null && paramType.IsAssignableFrom(tenantInfo.GetType()))
            {
                arg = tenantInfo;
            }
            else if (!paramType.IsPrimitive && paramType != typeof(string))
            {
                arg = CreateMultiTenantContextInstance(paramType, setterType.Assembly, tenantInfo, tenantId, tenantIdentifier);
            }

            if (arg is not null)
            {
                object? ret = method.Invoke(setter, [arg]);
                if (ret is IDisposable disp)
                {
                    disposables.Add(disp);
                }

                changed = true;
            }
        }

        if (!changed)
        {
            changed = TryPopulateStandardTenantContext(setter, tenantInfo, tenantId, tenantIdentifier, disposables);
        }

        return changed;
    }

    private bool TryPopulateWorkContextAccessor(
        object accessor,
        object? tenantInfo,
        string? tenantId,
        string? tenantIdentifier,
        List<IDisposable> disposables)
    {
        if (string.IsNullOrWhiteSpace(tenantId) && string.IsNullOrWhiteSpace(tenantIdentifier) && tenantInfo is null)
        {
            return false;
        }

        Type accessorType = accessor.GetType();
        foreach (string propName in new[] { "WorkContext", "Current" })
        {
            PropertyInfo? prop = accessorType.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
            if (prop is null)
            {
                continue;
            }

            object? existing = prop.CanRead ? prop.GetValue(accessor) : null;
            if (HasPopulatedTenantProperty(existing))
            {
                return true;
            }

            if (prop.CanWrite && prop.SetMethod?.IsPublic == true)
            {
                object? workCtx = CreateWorkContextInstance(prop.PropertyType, accessorType.Assembly, tenantInfo, tenantId, tenantIdentifier);
                if (workCtx is not null)
                {
                    prop.SetValue(accessor, workCtx);
                    return true;
                }
            }
        }

        foreach (MethodInfo method in accessorType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (method.IsSpecialName || method.IsGenericMethod || method.GetParameters().Length != 1)
            {
                continue;
            }

            if (!string.Equals(method.Name, "SetWorkContext", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "SetCurrent", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "SetTenant", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Type paramType = method.GetParameters()[0].ParameterType;
            object? arg = paramType == typeof(string)
                ? FirstNonEmpty(tenantId, tenantIdentifier)
                : (tenantInfo is not null && paramType.IsAssignableFrom(tenantInfo.GetType())
                    ? tenantInfo
                    : CreateWorkContextInstance(paramType, accessorType.Assembly, tenantInfo, tenantId, tenantIdentifier));

            if (arg is not null)
            {
                object? ret = method.Invoke(accessor, [arg]);
                if (ret is IDisposable disp)
                {
                    disposables.Add(disp);
                }

                return true;
            }
        }

        return TryPopulateStandardTenantContext(accessor, tenantInfo, tenantId, tenantIdentifier, disposables);
    }

    private static bool TryPopulateStandardTenantContext(
        object service,
        object? tenantInfo,
        string? tenantId,
        string? tenantIdentifier,
        List<IDisposable> disposables)
    {
        if (string.IsNullOrWhiteSpace(tenantId) && string.IsNullOrWhiteSpace(tenantIdentifier) && tenantInfo is null)
        {
            return false;
        }

        Type serviceType = service.GetType();
        bool changed = false;

        foreach (MethodInfo method in serviceType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (method.IsSpecialName || method.IsGenericMethod)
            {
                continue;
            }

            if (!string.Equals(method.Name, "SetTenant", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "SetTenantId", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "SetCurrentTenant", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "ApplyTenant", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "Change", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ParameterInfo[] ps = method.GetParameters();
            if (ps.Length == 1 && ps[0].ParameterType == typeof(string) && !string.IsNullOrWhiteSpace(FirstNonEmpty(tenantId, tenantIdentifier)))
            {
                object? ret = method.Invoke(service, [FirstNonEmpty(tenantId, tenantIdentifier)]);
                if (ret is IDisposable disp)
                {
                    disposables.Add(disp);
                }

                changed = true;
            }
            else if (ps.Length == 1 && tenantInfo is not null && ps[0].ParameterType.IsAssignableFrom(tenantInfo.GetType()))
            {
                object? ret = method.Invoke(service, [tenantInfo]);
                if (ret is IDisposable disp)
                {
                    disposables.Add(disp);
                }

                changed = true;
            }
        }

        if (tenantInfo is not null)
        {
            PropertyInfo? tenantInfoProp = serviceType.GetProperty("TenantInfo", BindingFlags.Public | BindingFlags.Instance);
            if (tenantInfoProp is not null
                && tenantInfoProp.CanWrite
                && tenantInfoProp.SetMethod?.IsPublic == true
                && tenantInfoProp.PropertyType.IsAssignableFrom(tenantInfo.GetType()))
            {
                tenantInfoProp.SetValue(service, tenantInfo);
                changed = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            foreach (string propName in new[] { "TenantId", "CurrentTenantId" })
            {
                PropertyInfo? prop = serviceType.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
                if (prop is not null && prop.CanWrite && prop.SetMethod?.IsPublic == true && prop.PropertyType == typeof(string))
                {
                    prop.SetValue(service, tenantId);
                    changed = true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(tenantIdentifier))
        {
            foreach (string propName in new[] { "TenantIdentifier", "SiteCode", "TerminalCode" })
            {
                PropertyInfo? prop = serviceType.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
                if (prop is not null && prop.CanWrite && prop.SetMethod?.IsPublic == true && prop.PropertyType == typeof(string))
                {
                    prop.SetValue(service, tenantIdentifier);
                    changed = true;
                }
            }
        }

        return changed;
    }

    private static bool HasPopulatedTenantProperty(object? container)
    {
        if (container is null)
        {
            return false;
        }

        Type t = container.GetType();
        foreach (string name in new[] { "TenantInfo", "Tenant" })
        {
            PropertyInfo? prop = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (prop is not null && prop.CanRead && prop.GetValue(container) is not null)
            {
                return true;
            }
        }

        return false;
    }

    private object? CreateMultiTenantContextInstance(
        Type targetType,
        Assembly setterAssembly,
        object? tenantInfo,
        string? tenantId,
        string? tenantIdentifier)
    {
        Type? concreteType = FindConcreteTenantContextType(targetType, setterAssembly, tenantInfo?.GetType());
        if (concreteType is not null)
        {
            object? instance = InstantiateTenantContextWithTenant(concreteType, tenantInfo);
            if (instance is not null)
            {
                SetTenantPropertyIfWritable(instance, "TenantInfo", tenantInfo);
                SetTenantPropertyIfWritable(instance, "TenantId", tenantId);
                SetTenantPropertyIfWritable(instance, "Identifier", tenantIdentifier);
                return instance;
            }
        }

        if (targetType.IsInterface)
        {
            return TenantBootstrapDispatchProxy.Create(targetType, tenantInfo, tenantId, tenantIdentifier);
        }

        return null;
    }

    private object? CreateWorkContextInstance(
        Type targetType,
        Assembly accessorAssembly,
        object? tenantInfo,
        string? tenantId,
        string? tenantIdentifier)
    {
        if (targetType.IsInterface)
        {
            return TenantBootstrapDispatchProxy.Create(targetType, tenantInfo, tenantId, tenantIdentifier);
        }

        Type? concreteType = FindConcreteTenantContextType(targetType, accessorAssembly, tenantInfo?.GetType());
        if (concreteType is not null)
        {
            object? instance = InstantiateTenantContextWithTenant(concreteType, tenantInfo);
            if (instance is not null)
            {
                PropertyInfo? tenantProp = concreteType.GetProperty("Tenant", BindingFlags.Public | BindingFlags.Instance);
                if (tenantProp is not null && tenantProp.CanWrite && tenantProp.SetMethod?.IsPublic == true)
                {
                    object? tenantVal = tenantInfo is not null && tenantProp.PropertyType.IsAssignableFrom(tenantInfo.GetType())
                        ? tenantInfo
                        : (tenantProp.PropertyType.IsInterface
                            ? TenantBootstrapDispatchProxy.Create(tenantProp.PropertyType, tenantInfo, tenantId, tenantIdentifier)
                            : null);
                    if (tenantVal is not null)
                    {
                        tenantProp.SetValue(instance, tenantVal);
                    }
                }

                SetTenantPropertyIfWritable(instance, "TenantId", tenantId);
                SetTenantPropertyIfWritable(instance, "SiteCode", tenantIdentifier);
                return instance;
            }
        }

        return null;
    }

    private Type? FindConcreteTenantContextType(Type targetType, Assembly preferredAssembly, Type? tenantInfoType)
    {
        if (!targetType.IsAbstract && !targetType.IsInterface && !targetType.IsGenericTypeDefinition)
        {
            return targetType;
        }

        HashSet<Assembly> assemblies = [targetType.Assembly, preferredAssembly];
        if (tenantInfoType is not null)
        {
            assemblies.Add(tenantInfoType.Assembly);
        }

        foreach (Assembly asm in assemblies)
        {
            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (Exception ex)
            {
                _logger?.Warn(
                    "[StatefulCrudAttackRunner] Could not enumerate types in assembly '{Assembly}' during tenant bootstrap: {Message}",
                    asm.GetName().Name ?? "Unknown",
                    ex.Message);
                continue;
            }

            foreach (Type candidate in types)
            {
                if (candidate.IsAbstract || candidate.IsInterface)
                {
                    continue;
                }

                if (!candidate.IsGenericTypeDefinition && targetType.IsAssignableFrom(candidate))
                {
                    return candidate;
                }

                if (candidate.IsGenericTypeDefinition
                    && tenantInfoType is not null
                    && candidate.GetGenericArguments().Length == 1)
                {
                    try
                    {
                        Type closed = candidate.MakeGenericType(tenantInfoType);
                        if (targetType.IsAssignableFrom(closed))
                        {
                            return closed;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger?.Warn(
                            "[StatefulCrudAttackRunner] Could not close generic tenant context '{Type}' with '{Arg}': {Message}",
                            candidate.FullName ?? candidate.Name,
                            tenantInfoType.FullName ?? tenantInfoType.Name,
                            ex.Message);
                    }
                }
            }
        }

        return null;
    }

    private object? InstantiateTenantContextWithTenant(Type concreteType, object? tenantInfo)
    {
        try
        {
            if (tenantInfo is not null)
            {
                ConstructorInfo? tenantCtor = concreteType
                    .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(c =>
                        c.GetParameters().Length == 1
                        && c.GetParameters()[0].ParameterType.IsAssignableFrom(tenantInfo.GetType()));
                if (tenantCtor is not null)
                {
                    return tenantCtor.Invoke([tenantInfo]);
                }
            }

            ConstructorInfo? emptyCtor = concreteType.GetConstructor(Type.EmptyTypes);
            return emptyCtor?.Invoke(null);
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[StatefulCrudAttackRunner] Could not instantiate tenant context '{Type}': {Message}",
                concreteType.FullName ?? concreteType.Name,
                ex.Message);
            return null;
        }
    }

    private static void SetTenantPropertyIfWritable(object instance, string propertyName, object? value)
    {
        if (value is null)
        {
            return;
        }

        PropertyInfo? prop = instance.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
        if (prop is not null
            && prop.CanWrite
            && prop.SetMethod?.IsPublic == true
            && prop.PropertyType.IsAssignableFrom(value.GetType()))
        {
            prop.SetValue(instance, value);
        }
    }

    /// <summary>
    /// Pure-BCL <see cref="DispatchProxy"/> implementing generic multi-tenant or work-context interfaces
    /// without referencing third-party multi-tenancy packages.
    /// </summary>
    public class TenantBootstrapDispatchProxy : DispatchProxy
    {
        private object? _tenantInfo;
        private string? _tenantId;
        private string? _tenantIdentifier;

        internal static object? Create(Type targetInterface, object? tenantInfo, string? tenantId, string? tenantIdentifier)
        {
            MethodInfo? rawCreate = typeof(DispatchProxy).GetMethod(nameof(Create), Type.EmptyTypes);
            if (rawCreate is null)
            {
                return null;
            }

            MethodInfo createMethod = rawCreate.MakeGenericMethod(targetInterface, typeof(TenantBootstrapDispatchProxy));
            object? proxy = createMethod.Invoke(null, null);
            if (proxy is not TenantBootstrapDispatchProxy typed)
            {
                return null;
            }

            typed._tenantInfo = tenantInfo;
            typed._tenantId = tenantId;
            typed._tenantIdentifier = tenantIdentifier;
            return proxy;
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            string name = targetMethod.Name;
            Type returnType = targetMethod.ReturnType;

            if (string.Equals(name, "get_TenantInfo", StringComparison.Ordinal)
                || string.Equals(name, "get_Tenant", StringComparison.Ordinal))
            {
                if (_tenantInfo is not null && returnType.IsAssignableFrom(_tenantInfo.GetType()))
                {
                    return _tenantInfo;
                }

                if (returnType.IsInterface)
                {
                    return Create(returnType, _tenantInfo, _tenantId, _tenantIdentifier);
                }
            }

            if (string.Equals(name, "get_User", StringComparison.Ordinal) && returnType.IsInterface)
            {
                return Create(returnType, _tenantInfo, _tenantId, _tenantIdentifier);
            }

            if (returnType == typeof(string))
            {
                if (string.Equals(name, "get_SiteCode", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "get_Identifier", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "get_Code", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "get_TerminalCode", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "get_Name", StringComparison.OrdinalIgnoreCase))
                {
                    return _tenantIdentifier ?? _tenantId ?? "tenant-a";
                }

                if (string.Equals(name, "get_TenantId", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "get_Id", StringComparison.OrdinalIgnoreCase))
                {
                    return _tenantId ?? _tenantIdentifier ?? "tenant-a";
                }

                if (string.Equals(name, "get_UserIdentifier", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "get_UserId", StringComparison.OrdinalIgnoreCase))
                {
                    return "security-audit-owner";
                }
            }

            if (returnType == typeof(bool) &&
                (string.Equals(name, "get_HasResolvedTenant", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(name, "get_IsResolved", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }
    }

    private sealed class RunTrackingState
    {
        public MApiSecurityGraph? Graph { get; set; }

        public ISecurityTestHostContext? HostContext { get; set; }

        public IReadOnlyList<ServiceDescriptor> ServiceDescriptors { get; set; } = [];

        public Dictionary<string, string> SeededIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, List<string>> SeededResourceIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, List<string>> HarvestedFieldValues { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> ProtectedRoleIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> AutoSyntheticSeededEntityTypes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> AutoSyntheticSeededTableNames { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, HashSet<string>> ObservedSqlTablesByEndpoint { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ResolvedTenantCandidate? HostTenantCandidateA { get; set; }

        public ResolvedTenantCandidate? HostTenantCandidateB { get; set; }

        public string? ConfiguredVictimTenantId { get; set; }

        public string? ConfiguredAttackerTenantId { get; set; }

        public Dictionary<string, (bool Success, string? Body)> CachedNonDbCollectionResponses { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyDictionary<string, IReadOnlyList<string>>? GetReadOnlyHarvestedFieldValues()
        {
            if (HarvestedFieldValues.Count == 0)
            {
                return null;
            }

            Dictionary<string, IReadOnlyList<string>> snapshot = new(HarvestedFieldValues.Count, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, List<string>> kvp in HarvestedFieldValues)
            {
                snapshot[kvp.Key] = kvp.Value;
            }

            return snapshot;
        }

        public IReadOnlyDictionary<string, IReadOnlyList<string>>? GetReadOnlySeededResourceIds()
        {
            if (SeededResourceIds.Count == 0)
            {
                return null;
            }

            Dictionary<string, IReadOnlyList<string>> snapshot = new(SeededResourceIds.Count, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, List<string>> kvp in SeededResourceIds)
            {
                snapshot[kvp.Key] = kvp.Value;
            }

            return snapshot;
        }

        public void RecordHarvestedFieldValue(string? family, string propName, string value)
        {
            if (string.IsNullOrWhiteSpace(propName) || string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            string trimmedVal = value.Trim();
            if (trimmedVal.Length == 0 || trimmedVal.Length > 128)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(family))
            {
                AddHarvestedFieldKey($"{family}:{propName}", trimmedVal);
            }

            AddHarvestedFieldKey(propName, trimmedVal);
        }

        private void AddHarvestedFieldKey(string key, string value)
        {
            if (!HarvestedFieldValues.TryGetValue(key, out List<string>? values))
            {
                values = [];
                HarvestedFieldValues[key] = values;
            }

            if (values.Count < 10 && !values.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                values.Add(value);
            }
        }

        public Dictionary<string, string> EntitySeedSources { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> EntityResourceFamilies { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> VerifiedProducerPostEntityIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> KnownSeededRealEntityIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> EmptyExactEntities { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, OwnerBaselineCapture> OwnerBaselines { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> OwnerBaselinePayloadOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> SuccessfulOwnerBodiesByEndpoint { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, SecuritySuccessfulOwnerBaselineSample> SuccessfulOwnerBaselines { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> OverrideBackedSuccessfulEndpoints { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> ProtectedPersonaIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> DisposableTargetEntityIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> BodyIdBolaEvaluatedEndpoints { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> BodyIdBolaProbedEndpoints { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<SecurityPersonaKind, OwnerSessionCanary> VerifiedPersonaCanaries { get; } = [];

        public HashSet<string> UnsupportedPersonas { get; } = new(StringComparer.Ordinal);

        public HashSet<string> SkippedRoleGatedEndpoints { get; } = new(StringComparer.Ordinal);

        public List<SecurityOracleVerificationRecord> OracleVerifications { get; } = [];

        public HashSet<string> DeletedEntityIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> MutatedEntityIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, IReadOnlyDictionary<string, JsonNode?>> SuccessfulSeedOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, IReadOnlyDictionary<string, JsonNode?>> SuccessfulMutationOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> BusinessErrorRetryAttempted { get; } = new(StringComparer.OrdinalIgnoreCase);

        public OwnerSessionCanary? VerifiedOwnerSessionCanary { get; set; }

        public SecurityAuthEnvelope? ActiveOwnerEnvelope { get; set; }

        public HashSet<string> SessionInvalidatingEndpoints { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool OwnerSessionInvalidatedUnrecovered { get; set; }
    }

    private sealed record OwnerSessionCanary(
        MApiSecurityEndpointNode Endpoint,
        string? TargetEntityId);

    private sealed record OwnerBaselineCapture(
        HttpStatusCode StatusCode,
        string? ResponseBody,
        string? AppliedHeaders,
        SecurityAuthEnvelope? Envelope,
        IReadOnlyCollection<string> ExecutedWriteSqlCommands,
        string? ProbeCorrelationId = null,
        string? ResolvedRoute = null,
        string? EndpointId = null,
        string? HttpMethod = null,
        string? StructuredErrorEnvelopeSummary = null,
        bool AuthGatePassedProof = false,
        string? RequestBody = null,
        bool UsedPayloadOverride = false,
        IReadOnlyCollection<string>? ExecutedWriteDatabaseKeys = null,
        bool HitVirtualDownstream = false,
        bool HasObservedSql = false);

    private static readonly Lazy<PropertyInfo?> VirtualGrpcGlobalCountProperty = new(static () =>
    {
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!string.Equals(asm.GetName().Name, "Muonroi.SecurityTesting", StringComparison.Ordinal))
            {
                continue;
            }

            Type? handlerType = asm.GetType("Muonroi.SecurityTesting.Mesh.VirtualGrpcDownstreamHandler", throwOnError: false);
            return handlerType?.GetProperty("GlobalVirtualGrpcInterceptCount", BindingFlags.Public | BindingFlags.Static);
        }

        return null;
    });

    private long GetVirtualGrpcInterceptCount()
    {
        try
        {
            return VirtualGrpcGlobalCountProperty.Value?.GetValue(null) is long count ? count : 0L;
        }
        catch (Exception ex)
        {
            _logger?.Debug("[StatefulCrudAttackRunner] Failed reading VirtualGrpcDownstreamHandler.GlobalVirtualGrpcInterceptCount: {Message}", ex.Message);
            return 0L;
        }
    }

    private sealed record ProbeExecutionOutcome(
        HttpResponseMessage? Response,
        string? ResponseBody,
        SecurityProbeCaptureScope? Scope,
        IReadOnlyList<MSecurityFinding> CapturedFindings,
        bool WasSkipped = false,
        SecurityAuthEnvelope? Envelope = null,
        string? AppliedHeaders = null,
        bool HitVirtualGrpcDownstream = false,
        string? TargetEntityId = null,
        string? ProbeCorrelationId = null,
        string? ResolvedRoute = null,
        IReadOnlyList<string>? HydratedQueryParameters = null,
        string? SentRequestBody = null)
    {
        public static ProbeExecutionOutcome Skipped() =>
            new(null, null, null, [], WasSkipped: true);
    }

    private static void LoadPayloadAndDisposableOverrides(
        ISecurityTestHostContext hostContext,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        foreach (KeyValuePair<string, string> entry in cfg.OwnerBaselinePayloadOverrides)
        {
            if (!string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
            {
                runState.OwnerBaselinePayloadOverrides[entry.Key.Trim()] = entry.Value;
            }
        }

        if (hostContext.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.OwnerBaselinePayloadOverridesPropertyKey, out object? rawPayloadOverrides) &&
            rawPayloadOverrides is IEnumerable<KeyValuePair<string, string>> propPayloadOverrides)
        {
            foreach (KeyValuePair<string, string> entry in propPayloadOverrides)
            {
                if (!string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
                {
                    runState.OwnerBaselinePayloadOverrides[entry.Key.Trim()] = entry.Value;
                }
            }
        }

        // Register concrete entity identifiers explicitly supplied in OwnerBaselinePayloadOverrides
        // as known real seeded entity IDs so IsConcretePreExistingEntityId never treats a user-supplied
        // disposable GUID as a synthetic placeholder (even if it happens to coincide with a default GUID).
        foreach (KeyValuePair<string, string> overrideEntry in runState.OwnerBaselinePayloadOverrides)
        {
            RegisterEntityIdsFromOverrideJson(overrideEntry.Value, runState, logger);
        }

        if (hostContext.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey, out object? rawDisposableIds) &&
            rawDisposableIds is IEnumerable<KeyValuePair<string, string>> propDisposableIds)
        {
            foreach (KeyValuePair<string, string> entry in propDisposableIds)
            {
                if (!string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
                {
                    string trimmedVal = entry.Value.Trim();
                    runState.DisposableTargetEntityIds[entry.Key.Trim()] = trimmedVal;
                    runState.KnownSeededRealEntityIds.Add(trimmedVal);
                }
            }
        }

        foreach (KeyValuePair<string, IReadOnlyList<string>> seededFamily in cfg.SeededResourceIds)
        {
            if (string.IsNullOrWhiteSpace(seededFamily.Key) || seededFamily.Value is null || seededFamily.Value.Count == 0)
            {
                continue;
            }

            string normalizedFamily = EndpointPayloadSynthesizer.NormalizeResourceFamilyKey(seededFamily.Key)
                ?? seededFamily.Key.Trim();
            if (!runState.SeededResourceIds.TryGetValue(normalizedFamily, out List<string>? familyList))
            {
                familyList = [];
                runState.SeededResourceIds[normalizedFamily] = familyList;
            }

            foreach (string rawId in seededFamily.Value)
            {
                string trimmedId = rawId?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(trimmedId) ||
                    string.Equals(trimmedId, "0", StringComparison.Ordinal) ||
                    (Guid.TryParse(trimmedId, out Guid parsedGuid) && parsedGuid == Guid.Empty))
                {
                    continue;
                }

                if (!familyList.Contains(trimmedId, StringComparer.OrdinalIgnoreCase))
                {
                    familyList.Add(trimmedId);
                }

                runState.KnownSeededRealEntityIds.Add(trimmedId);
                runState.EntitySeedSources.TryAdd(trimmedId, "SeededResourceIds");
                runState.EntityResourceFamilies.TryAdd(trimmedId, normalizedFamily);
                runState.SeededIds.TryAdd(normalizedFamily, trimmedId);
                string? compactKey = EndpointPayloadSynthesizer.NormalizeCompactResourceKey(normalizedFamily);
                if (!string.IsNullOrWhiteSpace(compactKey))
                {
                    runState.SeededIds.TryAdd(compactKey, trimmedId);
                }
            }
        }

        if (hostContext.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.ProtectedPersonaIdsPropertyKey, out object? rawProtected) &&
            rawProtected is IEnumerable<string> preSeededProtected)
        {
            foreach (string id in preSeededProtected)
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    runState.ProtectedPersonaIds.Add(id.Trim());
                }
            }
        }
    }

    private static void RegisterEntityIdsFromOverrideJson(
        string overrideJson,
        RunTrackingState runState,
        IMLog<StatefulCrudAttackRunner>? logger)
    {
        if (string.IsNullOrWhiteSpace(overrideJson))
        {
            return;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(overrideJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                bool isScalarId = IsBodyEntityIdentifierCandidate(prop.Name, clrType: null);
                bool isArrayId = !isScalarId &&
                    prop.Value.ValueKind == JsonValueKind.Array &&
                    EndpointPayloadSynthesizer.IsEntityIdCollectionPropertyName(prop.Name);
                if (!isScalarId && !isArrayId)
                {
                    continue;
                }

                if (isArrayId)
                {
                    foreach (JsonElement elem in prop.Value.EnumerateArray())
                    {
                        string? itemVal = elem.ValueKind switch
                        {
                            JsonValueKind.String => elem.GetString()?.Trim(),
                            JsonValueKind.Number => elem.GetRawText().Trim(),
                            _ => null
                        };
                        TryRecordOverrideEntityId(prop.Name, itemVal, runState);
                    }

                    continue;
                }

                string? scalarVal = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString()?.Trim(),
                    JsonValueKind.Number => prop.Value.GetRawText().Trim(),
                    _ => null
                };
                TryRecordOverrideEntityId(prop.Name, scalarVal, runState);
            }
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Could not parse OwnerBaselinePayloadOverrides JSON for seeded ID registration: {Message}",
                ex.Message);
        }
    }

    private static void TryRecordOverrideEntityId(string fieldName, string? rawId, RunTrackingState runState)
    {
        if (string.IsNullOrWhiteSpace(rawId) ||
            string.Equals(rawId, "0", StringComparison.Ordinal) ||
            (Guid.TryParse(rawId, out Guid g) && g == Guid.Empty))
        {
            return;
        }

        runState.KnownSeededRealEntityIds.Add(rawId);
        runState.EntitySeedSources.TryAdd(rawId, "OwnerBaselinePayloadOverride");

        string? stripped = StripEntityIdSuffix(fieldName);
        string? normalizedFamily = EndpointPayloadSynthesizer.NormalizeResourceFamilyKey(stripped);
        if (!string.IsNullOrWhiteSpace(normalizedFamily) &&
            !string.Equals(normalizedFamily, "id", StringComparison.OrdinalIgnoreCase))
        {
            if (!runState.SeededResourceIds.TryGetValue(normalizedFamily, out List<string>? familyList))
            {
                familyList = [];
                runState.SeededResourceIds[normalizedFamily] = familyList;
            }

            if (!familyList.Contains(rawId, StringComparer.OrdinalIgnoreCase))
            {
                familyList.Add(rawId);
            }

            runState.EntityResourceFamilies.TryAdd(rawId, normalizedFamily);
            runState.SeededIds.TryAdd(normalizedFamily, rawId);
        }
    }

    private async Task InitializeProtectedPersonaIdsAsync(
        ISecurityTestHostContext hostContext,
        HttpClient client,
        MApiSecurityGraph graph,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        MApiSecurityEndpointNode representativeEndpoint =
            graph.Endpoints.FirstOrDefault(static ep => !EndpointPayloadSynthesizer.IsPublicEndpoint(ep))
            ?? graph.Endpoints.FirstOrDefault()
            ?? new MApiSecurityEndpointNode();

        SecurityPersonaKind[] personaKinds =
        [
            SecurityPersonaKind.AuthorizedOwner,
            SecurityPersonaKind.CrossTenantAttacker,
            SecurityPersonaKind.InsufficientPermissionOrRole,
            SecurityPersonaKind.IntraTenantNonOwner
        ];

        foreach (SecurityPersonaKind persona in personaKinds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SecurityPersonaDescriptor descriptor = (SecurityPersonaDescriptor)persona;
            if (effectiveProfile == SecurityAuditProfile.SingleTenant &&
                descriptor == SecurityPersonaDescriptor.CrossTenantAttacker)
            {
                continue;
            }

            if (!authAdapter.SupportsPersona(descriptor))
            {
                continue;
            }

            try
            {
                (string tenantId, string? headerTenantId, string userId) = ResolvePersonaCoordinates(persona, cfg);
                SecurityPersonaAuthRequest authRequest = new()
                {
                    Persona = descriptor,
                    Endpoint = representativeEndpoint,
                    HostServices = hostContext.Services,
                    TenantId = tenantId,
                    HeaderTenantId = headerTenantId,
                    UserId = userId,
                    HttpClient = client,
                    RequiredRoles = CollectRequiredRoles(representativeEndpoint),
                    RequiredPermissions = CollectRequiredPermissions(representativeEndpoint)
                };

                SecurityAuthEnvelope envelope = await authAdapter.AuthenticateAsync(authRequest, cancellationToken);
                if (envelope.IsSupported)
                {
                    if (persona == SecurityPersonaKind.AuthorizedOwner)
                    {
                        runState.ActiveOwnerEnvelope = envelope;
                    }

                    if (!string.IsNullOrWhiteSpace(envelope.SubjectUserId))
                    {
                        runState.ProtectedPersonaIds.Add(envelope.SubjectUserId.Trim());
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.Warn(
                    "[StatefulCrudAttackRunner] Unable to resolve protected SubjectUserId for persona '{Persona}': {Message}",
                    persona,
                    ex.Message);
            }
        }

        PublishProtectedPersonaIdsToHostContext(hostContext, runState.ProtectedPersonaIds);
    }

    private string ResolveEffectiveTenantAId(RunTrackingState? runState, EnterpriseSecurityAuditOptions cfg)
    {
        SecurityAuthEnvelope? ownerEnvelope = runState?.ActiveOwnerEnvelope;
        if (ownerEnvelope is not null)
        {
            if (!string.IsNullOrWhiteSpace(ownerEnvelope.TenantHeaderValue))
            {
                return ownerEnvelope.TenantHeaderValue.Trim();
            }

            if (!string.IsNullOrWhiteSpace(ownerEnvelope.BearerToken) &&
                TryExtractTenantIdFromJwtPayload(ownerEnvelope.BearerToken, _logger, out string jwtTenantId))
            {
                return jwtTenantId;
            }
        }

        return cfg.TenantAId;
    }

    private static bool TryExtractTenantIdFromJwtPayload(
        string bearerToken,
        IMLog<StatefulCrudAttackRunner>? logger,
        out string tenantId)
    {
        tenantId = string.Empty;
        string trimmed = bearerToken.Trim();
        if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[7..].Trim();
        }

        string[] parts = trimmed.Split('.');
        if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[1]))
        {
            return false;
        }

        try
        {
            string base64 = parts[1].Replace('-', '+').Replace('_', '/');
            int mod = base64.Length % 4;
            if (mod == 2)
            {
                base64 += "==";
            }
            else if (mod == 3)
            {
                base64 += "=";
            }

            byte[] payloadBytes = Convert.FromBase64String(base64);
            using JsonDocument doc = JsonDocument.Parse(payloadBytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            string[] claimNames = ["tenantId", "tenant_id", "tid", "tenant", "TenantId", "org_id"];
            foreach (string claimName in claimNames)
            {
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    if (string.Equals(prop.Name, claimName, StringComparison.OrdinalIgnoreCase) &&
                        prop.Value.ValueKind == JsonValueKind.String)
                    {
                        string? val = prop.Value.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            tenantId = val;
                            return true;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Malformed or opaque non-JWT token; caller falls back to EnterpriseSecurityAuditOptions.TenantAId.
            logger?.Debug(
                "[StatefulCrudAttackRunner] Could not decode JWT payload while resolving effective TenantAId: {Message}",
                ex.Message);
            return false;
        }

        return false;
    }

    private static void RegisterProtectedPersonaId(RunTrackingState runState, string? subjectUserId)
    {
        if (string.IsNullOrWhiteSpace(subjectUserId))
        {
            return;
        }

        if (runState.ProtectedPersonaIds.Add(subjectUserId.Trim()) && runState.HostContext is not null)
        {
            PublishProtectedPersonaIdsToHostContext(runState.HostContext, runState.ProtectedPersonaIds);
        }
    }

    private static void PublishProtectedPersonaIdsToHostContext(
        ISecurityTestHostContext hostContext,
        HashSet<string> protectedPersonaIds)
    {
        hostContext.Properties[SecurityOwnerBaselineTelemetry.ProtectedPersonaIdsPropertyKey] =
            new HashSet<string>(protectedPersonaIds, StringComparer.OrdinalIgnoreCase);
    }

    private string? BuildEffectiveRequestJsonBody(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        IReadOnlyDictionary<string, JsonNode?>? propertyOverrides,
        string? rawJsonBodyOverride,
        out bool usedPayloadOverride,
        bool bypassPayloadOverride = false,
        IReadOnlyDictionary<string, string>? resolvedRouteParameters = null)
    {
        usedPayloadOverride = false;
        if (!string.IsNullOrWhiteSpace(rawJsonBodyOverride))
        {
            return rawJsonBodyOverride;
        }

        if (!EndpointPayloadSynthesizer.MethodSupportsBody(endpoint.Transport.HttpMethod))
        {
            return null;
        }

        if (!bypassPayloadOverride)
        {
            JsonObject? basePayload = TryBuildConfiguredOrCachedJsonObject(endpoint, runState, out usedPayloadOverride);
            if (basePayload is not null)
            {
                if (propertyOverrides is not null)
                {
                    foreach (KeyValuePair<string, JsonNode?> entry in propertyOverrides)
                    {
                        SetJsonObjectPropertyCaseInsensitive(basePayload, entry.Key, entry.Value?.DeepClone());
                    }
                }

                return basePayload.ToJsonString();
            }
        }

        IReadOnlyDictionary<string, string>? effectiveDisposableTargets = BuildEffectiveDisposableTargetIdMap(runState);
        JsonObject? synthesized = EndpointPayloadSynthesizer.BuildJsonPayload(
            endpoint,
            cfg,
            _sensitiveLeakSpy,
            propertyOverrides,
            effectiveDisposableTargets,
            runState.ProtectedPersonaIds,
            runState.GetReadOnlyHarvestedFieldValues(),
            runState.GetReadOnlySeededResourceIds(),
            _logger,
            ResolveEffectiveTenantAId(runState, cfg));

        // Route-to-body ID sync: when a synthesized body DTO echoes an entity route parameter (e.g. {featureId}, {roleId}),
        // ensure the body property matches the exact resolved route parameter unless explicitly overridden.
        if (synthesized is not null && resolvedRouteParameters is { Count: > 0 })
        {
            foreach (KeyValuePair<string, string> routeParam in resolvedRouteParameters)
            {
                if (string.IsNullOrWhiteSpace(routeParam.Key) || string.IsNullOrWhiteSpace(routeParam.Value))
                {
                    continue;
                }

                if (!EndpointPayloadSynthesizer.IsRouteParameter(endpoint.Transport.RouteTemplate, routeParam.Key))
                {
                    continue;
                }

                if (propertyOverrides is not null && propertyOverrides.ContainsKey(routeParam.Key))
                {
                    continue;
                }

                string? existingBodyKey = synthesized
                    .Select(static kvp => kvp.Key)
                    .FirstOrDefault(k => string.Equals(k, routeParam.Key, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(existingBodyKey))
                {
                    synthesized[existingBodyKey] = JsonValue.Create(routeParam.Value);
                }
            }
        }

        return synthesized?.ToJsonString();
    }

    private JsonObject? TryBuildConfiguredOrCachedJsonObject(
        MApiSecurityEndpointNode endpoint,
        RunTrackingState runState,
        out bool usedPayloadOverride)
    {
        usedPayloadOverride = false;
        if (runState.OwnerBaselinePayloadOverrides.TryGetValue(endpoint.EndpointId, out string? configuredJson) ||
            runState.OwnerBaselinePayloadOverrides.TryGetValue(endpoint.Transport.RouteTemplate, out configuredJson))
        {
            JsonObject? parsed = TryParseJsonObject(configuredJson, _logger, endpoint.EndpointId);
            if (parsed is not null)
            {
                usedPayloadOverride = true;
                return parsed;
            }
        }

        if (runState.SuccessfulOwnerBodiesByEndpoint.TryGetValue(endpoint.EndpointId, out string? cachedJson))
        {
            JsonObject? parsed = TryParseJsonObject(cachedJson, _logger, endpoint.EndpointId);
            if (parsed is not null)
            {
                usedPayloadOverride = runState.OverrideBackedSuccessfulEndpoints.Contains(endpoint.EndpointId);
                return parsed;
            }
        }

        return null;
    }

    private static IReadOnlyDictionary<string, string>? BuildEffectiveDisposableTargetIdMap(RunTrackingState? runState)
    {
        if (runState is null)
        {
            return null;
        }

        if (runState.DisposableTargetEntityIds.Count == 0 &&
            runState.SeededIds.Count == 0 &&
            runState.SeededResourceIds.Count == 0)
        {
            return null;
        }

        Dictionary<string, string> combined = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, List<string>> entry in runState.SeededResourceIds)
        {
            if (string.IsNullOrWhiteSpace(entry.Key) || entry.Value.Count == 0)
            {
                continue;
            }

            foreach (string id in entry.Value)
            {
                if (!string.IsNullOrWhiteSpace(id) &&
                    !EndpointPayloadSynthesizer.IsProtectedPersonaId(id, runState.ProtectedPersonaIds))
                {
                    combined.TryAdd(entry.Key, id);
                    break;
                }
            }
        }

        foreach (KeyValuePair<string, string> entry in runState.DisposableTargetEntityIds)
        {
            if (!string.IsNullOrWhiteSpace(entry.Key) &&
                !string.IsNullOrWhiteSpace(entry.Value) &&
                !EndpointPayloadSynthesizer.IsProtectedPersonaId(entry.Value, runState.ProtectedPersonaIds))
            {
                combined.TryAdd(entry.Key, entry.Value);
            }
        }

        foreach (KeyValuePair<string, string> entry in runState.SeededIds)
        {
            if (!string.IsNullOrWhiteSpace(entry.Key) &&
                !string.IsNullOrWhiteSpace(entry.Value) &&
                !string.Equals(entry.Key, "*", StringComparison.Ordinal) &&
                !EndpointPayloadSynthesizer.IsProtectedPersonaId(entry.Value, runState.ProtectedPersonaIds))
            {
                combined.TryAdd(entry.Key, entry.Value);
            }
        }

        return combined.Count > 0 ? combined : null;
    }

    private static JsonObject? TryParseJsonObject(
        string? json,
        IMLog<StatefulCrudAttackRunner>? logger,
        string endpointId)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Could not parse JSON payload object for '{EndpointId}': {Message}",
                endpointId,
                ex.Message);
            return null;
        }
    }

    private static void SetJsonObjectPropertyCaseInsensitive(JsonObject obj, string propertyName, JsonNode? value)
    {
        string? existingKey = obj
            .Select(static kvp => kvp.Key)
            .FirstOrDefault(k => string.Equals(k, propertyName, StringComparison.OrdinalIgnoreCase));

        string keyToUse = existingKey ?? JsonNamingPolicy.CamelCase.ConvertName(propertyName);
        obj[keyToUse] = value;
    }

    private static bool MergeValidationRetryOverrides(
        Dictionary<string, JsonNode?> target,
        Dictionary<string, JsonNode?> patches)
    {
        bool changed = false;
        foreach (KeyValuePair<string, JsonNode?> patch in patches)
        {
            string? nextJson = patch.Value?.ToJsonString();
            if (!target.TryGetValue(patch.Key, out JsonNode? existing) ||
                !string.Equals(existing?.ToJsonString(), nextJson, StringComparison.Ordinal))
            {
                target[patch.Key] = patch.Value?.DeepClone();
                changed = true;
            }
        }

        return changed;
    }

    private static List<string> ExtractFailingValidationFieldNames(
        string? responseBody,
        IMLog<StatefulCrudAttackRunner>? logger)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return [];
        }

        string trimmed = responseBody.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return [];
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            Dictionary<string, List<string>> fields = new(StringComparer.OrdinalIgnoreCase);
            List<string> hints = [];
            CollectValidationFieldErrors(doc.RootElement, fields, hints, depth: 0);
            return [.. fields.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase)];
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Could not parse 400/422 validation body for field summary: {Message}",
                ex.Message);
            return [];
        }
    }

    private static bool TryExtractConcreteBodyEntityIdentifier(
        string? requestBodyJson,
        IReadOnlySet<string> protectedPersonaIds,
        IMLog<StatefulCrudAttackRunner>? logger,
        out string fieldName,
        out string entityId,
        IReadOnlySet<string>? knownRealEntityIds = null)
    {
        fieldName = string.Empty;
        entityId = string.Empty;
        if (string.IsNullOrWhiteSpace(requestBodyJson))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(requestBodyJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                bool isScalarCandidate = IsBodyEntityIdentifierCandidate(prop.Name, clrType: null);
                bool isArrayCandidate = !isScalarCandidate &&
                    prop.Value.ValueKind == JsonValueKind.Array &&
                    EndpointPayloadSynthesizer.IsEntityIdCollectionPropertyName(prop.Name);

                if (!isScalarCandidate && !isArrayCandidate)
                {
                    continue;
                }

                if (isArrayCandidate)
                {
                    foreach (JsonElement elem in prop.Value.EnumerateArray())
                    {
                        string? arrVal = elem.ValueKind switch
                        {
                            JsonValueKind.String => elem.GetString()?.Trim(),
                            JsonValueKind.Number => elem.GetRawText().Trim(),
                            _ => null
                        };

                        if (IsConcretePreExistingEntityId(arrVal, protectedPersonaIds, knownRealEntityIds))
                        {
                            fieldName = prop.Name;
                            entityId = arrVal ?? string.Empty;
                            return !string.IsNullOrWhiteSpace(entityId);
                        }
                    }

                    continue;
                }

                string? rawVal = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString()?.Trim(),
                    JsonValueKind.Number => prop.Value.GetRawText().Trim(),
                    _ => null
                };

                if (!IsConcretePreExistingEntityId(rawVal, protectedPersonaIds, knownRealEntityIds))
                {
                    continue;
                }

                fieldName = prop.Name;
                entityId = rawVal ?? string.Empty;
                return !string.IsNullOrWhiteSpace(entityId);
            }
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Failed to parse owner request body JSON for Body-ID BOLA extraction: {Message}",
                ex.Message);
        }

        return false;
    }

    private static bool IsConcretePreExistingEntityId(
        string? rawVal,
        IReadOnlySet<string> protectedPersonaIds,
        IReadOnlySet<string>? knownRealEntityIds)
    {
        if (string.IsNullOrWhiteSpace(rawVal) ||
            string.Equals(rawVal, "0", StringComparison.Ordinal) ||
            (Guid.TryParse(rawVal, out Guid g) && g == Guid.Empty) ||
            EndpointPayloadSynthesizer.IsProtectedPersonaId(rawVal, protectedPersonaIds))
        {
            return false;
        }

        if (SyntheticPlaceholderEntityIds.Contains(rawVal) &&
            (knownRealEntityIds is null || !knownRealEntityIds.Contains(rawVal)))
        {
            return false;
        }

        return true;
    }

    private static bool TryBuildUpsertBodyIdBolaPayload(
        MApiSecurityEndpointNode endpoint,
        OwnerBaselineCapture ownerBaseline,
        string? ownerRequestBody,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        IMLog<StatefulCrudAttackRunner>? logger,
        out string fieldName,
        out string targetEntityId,
        out string mutatedRequestBody)
    {
        fieldName = string.Empty;
        targetEntityId = string.Empty;
        mutatedRequestBody = string.Empty;

        JsonObject? clonedObj = TryParseJsonObject(ownerRequestBody, logger, endpoint.EndpointId);
        if (clonedObj is null)
        {
            return false;
        }

        if (!TryLocateEmptyUpsertEntityIdProperty(endpoint, clonedObj, out string idFieldName, out Type? idClrType))
        {
            return false;
        }

        if (!TryResolveUpsertTargetEntityId(endpoint, idFieldName, ownerBaseline, cfg, runState, logger, out string candidateId))
        {
            return false;
        }

        JsonNode? idValueNode = CreateEntityIdJsonNode(candidateId, idClrType);
        SetJsonObjectPropertyCaseInsensitive(clonedObj, idFieldName, idValueNode);

        string uniq8 = Guid.NewGuid().ToString("N")[..8];
        List<string> existingKeys = [.. clonedObj.Select(static kvp => kvp.Key)];
        foreach (string key in existingKeys)
        {
            JsonNode? current = clonedObj[key];
            if (current is not null && current is not JsonValue)
            {
                continue;
            }

            if (key.Contains("username", StringComparison.OrdinalIgnoreCase))
            {
                clonedObj[key] = JsonValue.Create($"bola{uniq8}");
            }
            else if (key.Contains("email", StringComparison.OrdinalIgnoreCase))
            {
                clonedObj[key] = JsonValue.Create($"bola.{uniq8}@example.com");
            }
            else if (key.Contains("taxno", StringComparison.OrdinalIgnoreCase) ||
                     key.Contains("taxcode", StringComparison.OrdinalIgnoreCase))
            {
                clonedObj[key] = JsonValue.Create($"99{uniq8[..6]}");
            }
            else if (key.Contains("slug", StringComparison.OrdinalIgnoreCase))
            {
                clonedObj[key] = JsonValue.Create($"bola-slug-{uniq8}");
            }
            else if ((key.Equals("code", StringComparison.OrdinalIgnoreCase) ||
                      key.EndsWith("Code", StringComparison.OrdinalIgnoreCase)) &&
                     !key.Equals("countryCode", StringComparison.OrdinalIgnoreCase) &&
                     !key.Equals("siteCode", StringComparison.OrdinalIgnoreCase) &&
                     !key.Equals("currencyCode", StringComparison.OrdinalIgnoreCase) &&
                     !key.Equals("languageCode", StringComparison.OrdinalIgnoreCase) &&
                     !key.Equals("statusCode", StringComparison.OrdinalIgnoreCase) &&
                     !key.Equals("errorCode", StringComparison.OrdinalIgnoreCase))
            {
                clonedObj[key] = JsonValue.Create($"BOLA_{uniq8.ToUpperInvariant()}");
            }
        }

        fieldName = idFieldName;
        targetEntityId = candidateId;
        mutatedRequestBody = clonedObj.ToJsonString();
        return true;
    }

    private static bool TryLocateEmptyUpsertEntityIdProperty(
        MApiSecurityEndpointNode endpoint,
        JsonObject ownerObj,
        out string fieldName,
        out Type? fieldClrType)
    {
        fieldName = string.Empty;
        fieldClrType = null;

        Type? bodyType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.RequestBodyTypeName);
        Dictionary<string, Type> clrPropertyTypes = new(StringComparer.OrdinalIgnoreCase);
        if (bodyType is not null)
        {
            foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.CanWrite && prop.SetMethod is not null && prop.SetMethod.IsPublic)
                {
                    clrPropertyTypes.TryAdd(prop.Name, prop.PropertyType);
                }
            }
        }

        // First inspect existing JSON keys whose value is empty/null/default/Guid.Empty.
        string? fallbackName = null;
        Type? fallbackClrType = null;
        foreach (KeyValuePair<string, JsonNode?> kvp in ownerObj)
        {
            clrPropertyTypes.TryGetValue(kvp.Key, out Type? propClrType);
            if (!IsBodyEntityIdentifierCandidate(kvp.Key, propClrType))
            {
                continue;
            }

            if (!IsJsonEntityIdEmptyOrDefault(kvp.Value))
            {
                continue;
            }

            if (string.Equals(kvp.Key, "id", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kvp.Key, "userId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kvp.Key, "accountId", StringComparison.OrdinalIgnoreCase))
            {
                fieldName = kvp.Key;
                fieldClrType = propClrType;
                return true;
            }

            fallbackName ??= kvp.Key;
            fallbackClrType ??= propClrType;
        }

        if (!string.IsNullOrWhiteSpace(fallbackName))
        {
            fieldName = fallbackName;
            fieldClrType = fallbackClrType;
            return true;
        }

        // Next inspect CLR request body properties omitted from the serialized owner JSON.
        if (bodyType is not null)
        {
            foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanWrite || prop.SetMethod is null || !prop.SetMethod.IsPublic)
                {
                    continue;
                }

                if (!IsBodyEntityIdentifierCandidate(prop.Name, prop.PropertyType))
                {
                    continue;
                }

                bool presentInJson = ownerObj.Any(kvp => string.Equals(kvp.Key, prop.Name, StringComparison.OrdinalIgnoreCase));
                if (presentInJson)
                {
                    continue;
                }

                string camelName = JsonNamingPolicy.CamelCase.ConvertName(prop.Name);
                if (string.Equals(prop.Name, "id", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "userId", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "accountId", StringComparison.OrdinalIgnoreCase))
                {
                    fieldName = camelName;
                    fieldClrType = prop.PropertyType;
                    return true;
                }

                fallbackName ??= camelName;
                fallbackClrType ??= prop.PropertyType;
            }

            if (!string.IsNullOrWhiteSpace(fallbackName))
            {
                fieldName = fallbackName;
                fieldClrType = fallbackClrType;
                return true;
            }
        }

        // Finally inspect top-level field constraints when CLR body type is unavailable.
        foreach (MFieldConstraintDescriptor field in endpoint.ValidationAndStorage.FieldConstraints)
        {
            if (string.IsNullOrWhiteSpace(field.FieldPath) || field.FieldPath.Contains('.', StringComparison.Ordinal))
            {
                continue;
            }

            if (!IsBodyEntityIdentifierCandidate(field.FieldPath, clrType: null))
            {
                continue;
            }

            bool presentInJson = ownerObj.Any(kvp => string.Equals(kvp.Key, field.FieldPath, StringComparison.OrdinalIgnoreCase));
            if (!presentInJson)
            {
                fieldName = JsonNamingPolicy.CamelCase.ConvertName(field.FieldPath);
                return true;
            }
        }

        return false;
    }

    private static bool IsJsonEntityIdEmptyOrDefault(JsonNode? node)
    {
        if (node is null)
        {
            return true;
        }

        if (node is not JsonValue jsonVal)
        {
            return false;
        }

        if (jsonVal.TryGetValue(out string? strVal))
        {
            string trimmed = strVal.Trim();
            return string.IsNullOrWhiteSpace(trimmed)
                || string.Equals(trimmed, "0", StringComparison.Ordinal)
                || (Guid.TryParse(trimmed, out Guid g) && g == Guid.Empty);
        }

        if (jsonVal.TryGetValue(out long longVal))
        {
            return longVal == 0;
        }

        if (jsonVal.TryGetValue(out int intVal))
        {
            return intVal == 0;
        }

        return false;
    }

    private static JsonNode CreateEntityIdJsonNode(string candidateId, Type? clrType)
    {
        if (clrType is not null)
        {
            Type unwrapped = Nullable.GetUnderlyingType(clrType) ?? clrType;
            if ((unwrapped == typeof(int) || unwrapped == typeof(long) || unwrapped == typeof(short))
                && long.TryParse(candidateId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long numericId))
            {
                return JsonValue.Create(numericId);
            }
        }

        return JsonValue.Create(candidateId);
    }

    private static bool TryResolveUpsertTargetEntityId(
        MApiSecurityEndpointNode endpoint,
        string idFieldName,
        OwnerBaselineCapture ownerBaseline,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        IMLog<StatefulCrudAttackRunner>? logger,
        out string candidateId)
    {
        // Priority 0: Strict typed EnterpriseSecurityAuditOptions.SeededResourceIds resolution.
        if (EndpointPayloadSynthesizer.TryResolveTypedResourceId(
                idFieldName,
                endpoint.Transport.RouteTemplate,
                cfg,
                disposableTargetEntityIds: null,
                runState.ProtectedPersonaIds,
                out candidateId))
        {
            return true;
        }

        return TryResolveUpsertTargetEntityId(
            endpoint,
            idFieldName,
            ownerBaseline.ResponseBody,
            runState.DisposableTargetEntityIds,
            runState.SeededIds,
            runState.ProtectedPersonaIds,
            runState.OwnerBaselinePayloadOverrides,
            runState.SuccessfulOwnerBodiesByEndpoint,
            logger,
            out candidateId);
    }

    internal static bool TryResolveUpsertTargetEntityId(
        MApiSecurityEndpointNode endpoint,
        string idFieldName,
        string? ownerBaselineResponseBody,
        IReadOnlyDictionary<string, string> disposableTargetEntityIds,
        IReadOnlyDictionary<string, string> seededIds,
        IReadOnlySet<string> protectedPersonaIds,
        IReadOnlyDictionary<string, string>? ownerBaselinePayloadOverrides,
        IReadOnlyDictionary<string, string>? successfulOwnerBodiesByEndpoint,
        IMLog<StatefulCrudAttackRunner>? logger,
        out string candidateId)
    {
        candidateId = string.Empty;
        List<string> resourceSegments = ExtractNonVersionRouteSegments(endpoint.Transport.RouteTemplate);
        string? mappedEntityShort = ExtractShortTypeName(endpoint.ValidationAndStorage.MappedEntityTypeName);

        // Priority 1: Configured DisposableTargetEntityIds matching endpoint, ID field, or resource segments.
        if (disposableTargetEntityIds.Count > 0)
        {
            foreach (KeyValuePair<string, string> entry in disposableTargetEntityIds)
            {
                if (string.Equals(entry.Key, "*", StringComparison.Ordinal) ||
                    !IsValidNonPersonaConcreteEntityId(entry.Value, protectedPersonaIds))
                {
                    continue;
                }

                bool keyMatches =
                    string.Equals(entry.Key, endpoint.EndpointId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(entry.Key, endpoint.Transport.RouteTemplate, StringComparison.OrdinalIgnoreCase)
                    || EntityIdKeysAreCompatible(entry.Key, idFieldName, resourceSegments, mappedEntityShort);

                if (keyMatches)
                {
                    candidateId = entry.Value.Trim();
                    return true;
                }
            }
        }

        // Priority 2: Concrete non-persona entity ID already harvested from ownerBaseline.ResponseBody.
        if (TryExtractHarvestedIdFromResponseBody(
            ownerBaselineResponseBody,
            protectedPersonaIds,
            logger,
            out candidateId))
        {
            return true;
        }

        // Priority 3a: Matching non-persona Tenant-A entity ID from sibling OwnerBaselinePayloadOverrides
        // or SuccessfulOwnerBodiesByEndpoint in the same resource prefix with a compatible entity-ID field.
        string? endpointPrefix = ExtractResourcePrefix(endpoint.Transport.RouteTemplate);
        if (!string.IsNullOrWhiteSpace(endpointPrefix))
        {
            if (ownerBaselinePayloadOverrides is not null &&
                TryResolveSiblingUpsertEntityId(
                    ownerBaselinePayloadOverrides,
                    endpoint.EndpointId,
                    endpointPrefix,
                    idFieldName,
                    resourceSegments,
                    protectedPersonaIds,
                    logger,
                    out candidateId))
            {
                return true;
            }

            if (successfulOwnerBodiesByEndpoint is not null &&
                TryResolveSiblingUpsertEntityId(
                    successfulOwnerBodiesByEndpoint,
                    endpoint.EndpointId,
                    endpointPrefix,
                    idFieldName,
                    resourceSegments,
                    protectedPersonaIds,
                    logger,
                    out candidateId))
            {
                return true;
            }
        }

        // Priority 3b: Resource/field-compatible non-persona Tenant-A entity ID from SeededIds.
        // Never blindly fall back to an unrelated entity ID type (e.g. injecting userId into roleId).
        foreach (KeyValuePair<string, string> entry in seededIds)
        {
            if (string.Equals(entry.Key, "*", StringComparison.Ordinal) ||
                !IsValidNonPersonaConcreteEntityId(entry.Value, protectedPersonaIds))
            {
                continue;
            }

            if (EntityIdKeysAreCompatible(entry.Key, idFieldName, resourceSegments, mappedEntityShort))
            {
                candidateId = entry.Value.Trim();
                return true;
            }
        }

        return false;
    }

    private static bool TryResolveSiblingUpsertEntityId(
        IReadOnlyDictionary<string, string> siblingPayloads,
        string currentEndpointId,
        string endpointPrefix,
        string targetIdFieldName,
        IReadOnlyList<string> resourceSegments,
        IReadOnlySet<string> protectedPersonaIds,
        IMLog<StatefulCrudAttackRunner>? logger,
        out string candidateId)
    {
        candidateId = string.Empty;
        foreach (KeyValuePair<string, string> entry in siblingPayloads)
        {
            if (string.Equals(entry.Key, currentEndpointId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? siblingPrefix = ExtractResourcePrefix(ExtractRouteFromEndpointKey(entry.Key));
            if (!string.Equals(endpointPrefix, siblingPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (TryExtractConcreteBodyEntityIdentifier(
                entry.Value,
                protectedPersonaIds,
                logger,
                out string extractedField,
                out string siblingId)
                && AreSiblingBodyIdFieldsCompatible(extractedField, targetIdFieldName, endpointPrefix, resourceSegments))
            {
                candidateId = siblingId;
                return true;
            }
        }

        return false;
    }

    private static bool IsGenericEntityIdFieldName(string? fieldName) =>
        string.IsNullOrWhiteSpace(fieldName)
        || string.Equals(fieldName.Trim(), "id", StringComparison.OrdinalIgnoreCase)
        || string.Equals(fieldName.Trim(), "entityId", StringComparison.OrdinalIgnoreCase);

    private static string? StripEntityIdSuffix(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        string trimmed = token.Trim();
        return trimmed.Length > 2 && trimmed.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^2]
            : trimmed;
    }

    private static bool EntityIdKeysAreCompatible(
        string candidateKey,
        string targetIdFieldName,
        IReadOnlyList<string> resourceSegments,
        string? mappedEntityShort)
    {
        if (string.IsNullOrWhiteSpace(candidateKey))
        {
            return false;
        }

        string trimmedKey = candidateKey.Trim();
        string normalizedKey = trimmedKey.Contains('/', StringComparison.Ordinal)
            ? (ExtractLastPathSegment(trimmedKey) ?? trimmedKey)
            : trimmedKey;

        if (string.Equals(trimmedKey, targetIdFieldName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedKey, targetIdFieldName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        bool candidateIsGeneric = IsGenericEntityIdFieldName(normalizedKey);
        string? candidateStem = StripEntityIdSuffix(normalizedKey);

        if (!IsGenericEntityIdFieldName(targetIdFieldName))
        {
            string? targetStem = StripEntityIdSuffix(targetIdFieldName);
            if (ResourceTokensMatch(targetIdFieldName, normalizedKey))
            {
                return true;
            }

            if (!candidateIsGeneric
                && (ResourceTokensMatch(targetStem, normalizedKey)
                    || ResourceTokensMatch(targetStem, candidateStem)))
            {
                return true;
            }
        }

        foreach (string seg in resourceSegments)
        {
            if (ResourceTokensMatch(seg, normalizedKey)
                || (!candidateIsGeneric && ResourceTokensMatch(seg, candidateStem)))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(mappedEntityShort)
            && (ResourceTokensMatch(mappedEntityShort, normalizedKey)
                || (!candidateIsGeneric && ResourceTokensMatch(mappedEntityShort, candidateStem))))
        {
            return true;
        }

        return false;
    }

    private static bool AreSiblingBodyIdFieldsCompatible(
        string extractedField,
        string targetIdFieldName,
        string endpointPrefix,
        IReadOnlyList<string> resourceSegments)
    {
        if (!IsGenericEntityIdFieldName(targetIdFieldName))
        {
            if (string.Equals(extractedField, targetIdFieldName, StringComparison.OrdinalIgnoreCase)
                || ResourceTokensMatch(extractedField, targetIdFieldName))
            {
                return true;
            }

            if (!IsGenericEntityIdFieldName(extractedField))
            {
                return ResourceTokensMatch(
                    StripEntityIdSuffix(extractedField),
                    StripEntityIdSuffix(targetIdFieldName));
            }

            return false;
        }

        if (IsGenericEntityIdFieldName(extractedField))
        {
            return true;
        }

        string? extractedStem = StripEntityIdSuffix(extractedField);
        return ResourceTokensMatch(endpointPrefix, extractedStem)
            || resourceSegments.Any(seg => ResourceTokensMatch(seg, extractedStem));
    }

    private static bool TryExtractHarvestedIdFromResponseBody(
        string? responseBody,
        IReadOnlySet<string> protectedPersonaIds,
        IMLog<StatefulCrudAttackRunner>? logger,
        out string harvestedId)
    {
        harvestedId = string.Empty;
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        string trimmed = responseBody.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                EndpointPayloadSynthesizer.IsStructuredErrorEnvelopeObject(doc.RootElement, depth: 0))
            {
                return false;
            }

            // Inspect standard wrapper envelopes FIRST. When a response envelope carries a data/result/payload
            // wrapper (e.g. {"id":"<correlation-uuid>","isSuccess":true,"data":true}), the root "id" property
            // is an envelope correlation identifier rather than a persisted entity ID — never harvest it.
            bool hasWrapperEnvelope = false;
            foreach (string wrapperKey in new[] { "data", "result", "item", "value", "payload" })
            {
                if (!TryGetJsonPropertyIgnoreCase(doc.RootElement, wrapperKey, out JsonElement wrapper))
                {
                    continue;
                }

                hasWrapperEnvelope = true;
                if (wrapper.ValueKind == JsonValueKind.Object
                    && TryExtractConcreteIdFromJsonObject(wrapper, protectedPersonaIds, out harvestedId))
                {
                    return true;
                }

                if (wrapper.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                {
                    string? raw = wrapper.ValueKind == JsonValueKind.String
                        ? wrapper.GetString()?.Trim()
                        : wrapper.GetRawText().Trim();
                    if (IsValidNonPersonaConcreteEntityId(raw, protectedPersonaIds) &&
                        (Guid.TryParse(raw, out _) || IsPurelyNumeric(raw)))
                    {
                        harvestedId = raw ?? string.Empty;
                        return !string.IsNullOrWhiteSpace(harvestedId);
                    }
                }
            }

            if (hasWrapperEnvelope)
            {
                return false;
            }

            if (TryExtractConcreteIdFromJsonObject(doc.RootElement, protectedPersonaIds, out harvestedId))
            {
                return true;
            }
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Could not parse owner response body while harvesting upsert entity ID: {Message}",
                ex.Message);
        }

        return false;
    }

    private static bool TryExtractConcreteIdFromJsonObject(
        JsonElement obj,
        IReadOnlySet<string> protectedPersonaIds,
        out string entityId)
    {
        entityId = string.Empty;
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (!IsBodyEntityIdentifierCandidate(prop.Name, clrType: null))
            {
                continue;
            }

            string? raw = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString()?.Trim(),
                JsonValueKind.Number => prop.Value.GetRawText().Trim(),
                _ => null
            };

            if (IsValidNonPersonaConcreteEntityId(raw, protectedPersonaIds))
            {
                entityId = raw ?? string.Empty;
                return !string.IsNullOrWhiteSpace(entityId);
            }
        }

        return false;
    }

    private static bool IsValidNonPersonaConcreteEntityId(
        string? candidate,
        IReadOnlySet<string> protectedPersonaIds)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        string trimmed = candidate.Trim();
        if (string.Equals(trimmed, "0", StringComparison.Ordinal) ||
            (Guid.TryParse(trimmed, out Guid g) && g == Guid.Empty) ||
            EndpointPayloadSynthesizer.IsProtectedPersonaId(trimmed, protectedPersonaIds))
        {
            return false;
        }

        return true;
    }

    private static List<string> ExtractNonVersionRouteSegments(string? routeTemplate)
    {
        List<string> segments = [];
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return segments;
        }

        string path = routeTemplate.Split('?')[0];
        foreach (string rawSeg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            string seg = rawSeg.Trim();
            if (seg.StartsWith('{') && seg.EndsWith('}'))
            {
                continue;
            }

            if (string.Equals(seg, "api", StringComparison.OrdinalIgnoreCase) ||
                (seg.Length >= 2 && (seg[0] == 'v' || seg[0] == 'V') && IsPurelyNumeric(seg[1..])))
            {
                continue;
            }

            segments.Add(seg);
        }

        return segments;
    }

    private static string? ExtractResourcePrefix(string? routeTemplate)
    {
        List<string> segments = ExtractNonVersionRouteSegments(routeTemplate);
        return segments.Count > 0 ? segments[0] : null;
    }

    private static string ExtractRouteFromEndpointKey(string endpointKey)
    {
        int spaceIdx = endpointKey.IndexOf(' ');
        return spaceIdx > 0 && spaceIdx + 1 < endpointKey.Length
            ? endpointKey[(spaceIdx + 1)..].Trim()
            : endpointKey.Trim();
    }

    internal static bool IsDuplicateOrCollisionErrorEnvelope(
        string? responseBody,
        string? errorSummary,
        IMLog? logger = null)
    {
        List<string> candidates = [];
        if (!string.IsNullOrWhiteSpace(errorSummary))
        {
            candidates.Add(errorSummary.Trim());
        }

        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            string trimmed = responseBody.Trim();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(trimmed);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        CollectEnvelopeErrorTexts(doc.RootElement, candidates);
                    }
                }
                catch (JsonException ex)
                {
                    logger?.Debug(
                        "[StatefulCrudAttackRunner] Could not parse response body JSON while checking duplicate/collision error envelope: {Message}",
                        ex.Message);
                }
            }
        }

        foreach (string candidate in candidates)
        {
            if (ContainsAnyToken(candidate, NegativeExistenceDenialTokens))
            {
                continue;
            }

            if (ContainsAnyToken(candidate, DuplicateOrCollisionErrorTokens))
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectEnvelopeErrorTexts(JsonElement root, List<string> target)
    {
        foreach (JsonProperty prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, "code", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "errorCode", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "message", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "errorMessage", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "detail", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "title", StringComparison.OrdinalIgnoreCase))
            {
                string? scalar = ExtractStructuredEnvelopeScalar(prop.Value);
                if (!string.IsNullOrWhiteSpace(scalar))
                {
                    target.Add(scalar);
                }
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object
                && (string.Equals(prop.Name, "error", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "data", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "result", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "payload", StringComparison.OrdinalIgnoreCase)))
            {
                CollectEnvelopeErrorTexts(prop.Value, target);
            }
            else if (prop.Value.ValueKind == JsonValueKind.Array
                && (string.Equals(prop.Name, "errors", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "errorMessages", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (JsonElement item in prop.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string? text = item.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            target.Add(text);
                        }
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        CollectEnvelopeErrorTexts(item, target);
                    }
                }
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object
                && string.Equals(prop.Name, "errors", StringComparison.OrdinalIgnoreCase))
            {
                foreach (JsonProperty errProp in prop.Value.EnumerateObject())
                {
                    if (errProp.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in errProp.Value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                            {
                                string? text = item.GetString()?.Trim();
                                if (!string.IsNullOrWhiteSpace(text))
                                {
                                    target.Add(text);
                                }
                            }
                        }
                    }
                    else if (errProp.Value.ValueKind == JsonValueKind.String)
                    {
                        string? text = errProp.Value.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            target.Add(text);
                        }
                    }
                }
            }
        }
    }

    private static bool ContainsAnyToken(string text, string[] tokens)
    {
        foreach (string token in tokens)
        {
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<MeshHttpCallRecord> InspectCorrelatedAllNonPlumbingRealPeerMeshCalls(
        IServiceProvider hostServices,
        string? probeCorrelationId)
    {
        if (string.IsNullOrWhiteSpace(probeCorrelationId))
        {
            return [];
        }

        SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
        if (meshHost is null)
        {
            return [];
        }

        IReadOnlyList<MeshHttpCallRecord> allCalls = meshHost.GetCallsByCorrelationId(probeCorrelationId);
        if (allCalls.Count == 0)
        {
            return [];
        }

        List<MeshHttpCallRecord> result = [];
        foreach (MeshHttpCallRecord call in allCalls)
        {
            if (call.IsVirtualized)
            {
                continue;
            }

            if (IsAuthPlumbingPeerCall(call.RequestUri))
            {
                continue;
            }

            result.Add(call);
        }

        return result;
    }

    private static IReadOnlyList<MeshHttpCallRecord> InspectCorrelatedRealPeerMeshCalls(
        IServiceProvider hostServices,
        string? probeCorrelationId)
    {
        IReadOnlyList<MeshHttpCallRecord> nonPlumbing = InspectCorrelatedAllNonPlumbingRealPeerMeshCalls(
            hostServices,
            probeCorrelationId);
        if (nonPlumbing.Count == 0)
        {
            return [];
        }

        return [.. nonPlumbing.Where(IsSuccessfulPeerCall)];
    }

    private static bool IsSuccessfulPeerCall(MeshHttpCallRecord call)
    {
        if (!string.IsNullOrWhiteSpace(call.GrpcStatus))
        {
            return string.Equals(call.GrpcStatus.Trim(), "0", StringComparison.Ordinal);
        }

        return call.StatusCode is >= 200 and < 300;
    }

    private static string ExtractPeerCallLeafName(string? requestUri)
    {
        if (string.IsNullOrWhiteSpace(requestUri))
        {
            return string.Empty;
        }

        string cleaned = requestUri.Trim();
        int qIdx = cleaned.IndexOf('?');
        if (qIdx >= 0)
        {
            cleaned = cleaned[..qIdx];
        }

        int hashIdx = cleaned.IndexOf('#');
        if (hashIdx >= 0)
        {
            cleaned = cleaned[..hashIdx];
        }

        cleaned = cleaned.TrimEnd('/');
        int slashIdx = cleaned.LastIndexOf('/');
        return slashIdx >= 0 && slashIdx + 1 < cleaned.Length
            ? cleaned[(slashIdx + 1)..]
            : cleaned;
    }

    internal static bool IsAuthPlumbingPeerCall(string? requestUri)
    {
        string leaf = ExtractPeerCallLeafName(requestUri);
        if (string.IsNullOrWhiteSpace(leaf))
        {
            return false;
        }

        if (AuthPlumbingPeerCallLeafNames.Contains(leaf))
        {
            return true;
        }

        string normalized = leaf.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal);
        if (AuthPlumbingPeerCallLeafNames.Contains(normalized))
        {
            return true;
        }

        foreach (string verbPrefix in AuthPlumbingVerbPrefixes)
        {
            if (normalized.Length > verbPrefix.Length
                && normalized.StartsWith(verbPrefix, StringComparison.OrdinalIgnoreCase))
            {
                ReadOnlySpan<char> remainder = normalized.AsSpan(verbPrefix.Length);
                foreach (string noun in AuthPlumbingNounTokens)
                {
                    if (remainder.Contains(noun.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool IsLikelyMutatingPeerCall(MeshHttpCallRecord call)
    {
        if (call.PeerSqlWriteCount > 0)
        {
            return true;
        }

        if (string.Equals(call.Method, "GET", StringComparison.OrdinalIgnoreCase)
            || string.Equals(call.Method, "HEAD", StringComparison.OrdinalIgnoreCase)
            || string.Equals(call.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string leaf = ExtractPeerCallLeafName(call.RequestUri).TrimStart('-', '_');
        if (string.IsNullOrWhiteSpace(leaf))
        {
            return false;
        }

        bool isAllLowerSimpleWord = true;
        for (int i = 0; i < leaf.Length; i++)
        {
            if (char.IsUpper(leaf[i]) || leaf[i] == '-' || leaf[i] == '_')
            {
                isAllLowerSimpleWord = false;
                break;
            }
        }

        foreach (string verb in MutatingPeerCallVerbPrefixes)
        {
            if (!leaf.StartsWith(verb, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (leaf.Length == verb.Length
                || isAllLowerSimpleWord
                || leaf[verb.Length] == '-'
                || leaf[verb.Length] == '_'
                || char.IsUpper(leaf[verb.Length]))
            {
                return true;
            }
        }

        return false;
    }

    private static string FormatSinglePeerCallEvidence(MeshHttpCallRecord call)
    {
        string rpcLeaf = ExtractPeerCallLeafName(call.RequestUri);
        string grpcStatus = !string.IsNullOrWhiteSpace(call.GrpcStatus)
            ? call.GrpcStatus.Trim()
            : "none";
        return $"{call.TargetService}:{rpcLeaf}(GrpcStatus={grpcStatus},IsVirtualized={call.IsVirtualized},PeerSqlReads={call.PeerSqlReadCount.ToString(CultureInfo.InvariantCulture)},PeerSqlWrites={call.PeerSqlWriteCount.ToString(CultureInfo.InvariantCulture)})";
    }

    private static string FormatRealPeerCallsShortSummary(IReadOnlyList<MeshHttpCallRecord> calls) =>
        string.Join(", ", calls.Select(static c => $"{c.TargetService}:{ExtractPeerCallLeafName(c.RequestUri)}"));

    private static string FormatRealPeerCallsEvidenceSegment(
        IReadOnlyList<MeshHttpCallRecord> realCalls,
        bool hitVirtualGrpc)
    {
        if (realCalls.Count == 0)
        {
            return string.Empty;
        }

        string callsSegment = string.Join(", ", realCalls.Select(FormatSinglePeerCallEvidence));
        return $"; RealPeerCalls=[{callsSegment}]; VirtualDownstreamAfterRealRpc={hitVirtualGrpc}";
    }

    private static bool HasVerifiedRealDbOrPeerEvidence(
        ProbeExecutionOutcome outcome,
        IReadOnlyList<MeshHttpCallRecord> realMeshCalls,
        bool isReadMethod,
        IMLog<StatefulCrudAttackRunner>? logger)
    {
        if (outcome.Scope is not null)
        {
            if (outcome.Scope.ExecutedWriteSqlCommands.Count > 0)
            {
                return true;
            }

            if (outcome.Scope.HasObservedSqlCommand &&
                (isReadMethod || ResponseExposesEntityData(outcome.ResponseBody, logger)))
            {
                return true;
            }
        }

        foreach (MeshHttpCallRecord call in realMeshCalls)
        {
            if (call.IsVirtualized)
            {
                continue;
            }

            if (call.PeerSqlWriteCount > 0 ||
                call.PeerSqlInsertCount > 0 ||
                call.PeerSqlUpdateCount > 0 ||
                call.PeerSqlDeleteCount > 0)
            {
                return true;
            }

            if (call.PeerSqlReadCount > 0 &&
                (isReadMethod || ResponseExposesEntityData(outcome.ResponseBody, logger)))
            {
                return true;
            }
        }

        return false;
    }

    private const string UnconfirmedParentFkMessageSuffix =
        " [ParentFkOwnershipUnconfirmed — needs ownership confirmation / cần xác nhận quan hệ sở hữu]";

    private const string UnconfirmedIncomingLinkMessageSuffix =
        " [IncomingLinkTableOwnershipUnconfirmed — needs ownership confirmation / cần xác nhận quan hệ sở hữu]";

    private static IReadOnlySet<string>? ResolveDeclaredParentTenantOwnershipPaths(IServiceProvider hostServices)
    {
        HashSet<string> declared = new(StringComparer.OrdinalIgnoreCase);

        MuonroiSecurityTestOptions? directOptions = hostServices.GetService<MuonroiSecurityTestOptions>();
        if (directOptions?.DeclaredParentTenantOwnershipPaths is { Count: > 0 })
        {
            foreach (string entry in directOptions.DeclaredParentTenantOwnershipPaths)
            {
                if (!string.IsNullOrWhiteSpace(entry))
                {
                    declared.Add(entry.Trim());
                }
            }
        }

        IOptions<MuonroiSecurityTestOptions>? wrappedOptions = hostServices.GetService<IOptions<MuonroiSecurityTestOptions>>();
        if (wrappedOptions?.Value?.DeclaredParentTenantOwnershipPaths is { Count: > 0 })
        {
            foreach (string entry in wrappedOptions.Value.DeclaredParentTenantOwnershipPaths)
            {
                if (!string.IsNullOrWhiteSpace(entry))
                {
                    declared.Add(entry.Trim());
                }
            }
        }

        return declared.Count > 0 ? declared : null;
    }

    private static IReadOnlySet<string>? ExtractScannerWrittenColumns(
        string? rawJsonBody,
        IReadOnlyDictionary<string, JsonNode?>? propertyOverrides,
        IMLog<StatefulCrudAttackRunner>? logger)
    {
        HashSet<string> cols = new(StringComparer.OrdinalIgnoreCase);

        if (propertyOverrides is { Count: > 0 })
        {
            foreach (string key in propertyOverrides.Keys)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    cols.Add(key.Trim());
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(rawJsonBody))
        {
            string trimmed = rawJsonBody.Trim();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(trimmed);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                        {
                            if (!string.IsNullOrWhiteSpace(prop.Name))
                            {
                                cols.Add(prop.Name.Trim());
                            }
                        }
                    }
                }
                catch (JsonException ex)
                {
                    logger?.Debug(
                        "[StatefulCrudAttackRunner] Unable to parse JSON body when extracting scanner-written columns: {Message}",
                        ex.Message);
                }
            }
        }

        return cols.Count > 0 ? cols : null;
    }

    private async Task<bool> TryRecordRouteIdPreDenialDbWriteAsync(
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string seededEntityId,
        string seedSource,
        string? crossTenantResourceHint,
        FlowEntityRowSnapshot? beforeSnapshot,
        ProbeExecutionOutcome crossTenantOutcome,
        OwnerBaselineCapture? preGateCachedOwner,
        string ownerTenant,
        string ownerUser,
        string attackerTenant,
        string attackerUser,
        int localDbWrites,
        SecurityAuditProfile effectiveProfile,
        IReadOnlySet<string>? scannerWrittenColumns,
        IReadOnlySet<string>? declaredParentTenantOwnershipPaths,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        if (crossTenantOutcome.Response is null || crossTenantOutcome.Scope is null)
        {
            return false;
        }

        IReadOnlyList<MeshHttpCallRecord> allNonPlumbingCalls = InspectCorrelatedAllNonPlumbingRealPeerMeshCalls(
            hostServices,
            crossTenantOutcome.ProbeCorrelationId);
        List<MeshHttpCallRecord> targetCorrelatedPeerWrites =
        [
            .. allNonPlumbingCalls.Where(c =>
                IsSuccessfulPeerCall(c)
                && c.PeerSqlWriteCount > 0
                && IsTargetCorrelatedPreDenialWrite(c, seededEntityId))
        ];

        bool hasLocalDbWrite = localDbWrites > 0 || crossTenantOutcome.Scope.HasSideEffects;
        FlowDataDelta? delta = null;
        if (!hasLocalDbWrite && targetCorrelatedPeerWrites.Count == 0 && beforeSnapshot is { Found: true })
        {
            FlowEntityRowSnapshot afterSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
                hostServices,
                seededEntityId,
                crossTenantResourceHint,
                logger: null,
                cancellationToken: cancellationToken,
                includeTableUniqueness: false);
            delta = FlowDataStateOracle.CompareSnapshots(
                beforeSnapshot,
                afterSnapshot,
                targetCorrelatedPeerWrites,
                seededEntityId);
            hasLocalDbWrite = delta.RowChanged || delta.RowDeleted;
        }

        if (!hasLocalDbWrite && targetCorrelatedPeerWrites.Count == 0)
        {
            return false;
        }

        int status = (int)crossTenantOutcome.Response.StatusCode;
        int? ownerStatusCode = preGateCachedOwner is not null ? (int)preGateCachedOwner.StatusCode : null;
        string ownerDataState = ResolveOwnerDataState(preGateCachedOwner);
        string ownerStatusSegment = ownerStatusCode.HasValue
            ? $"; OwnerStatus={ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;
        string dbObservation = ResolveDbObservationLabel(crossTenantOutcome.Scope, endpoint);
        string auditSuffix = FormatProbeAuditSuffix(
            crossTenantOutcome.ResolvedRoute,
            crossTenantOutcome.ProbeCorrelationId,
            preGateCachedOwner,
            probedEndpoint: endpoint,
            hydratedQueryParameters: crossTenantOutcome.HydratedQueryParameters);

        CrossTenantGateDecision? gateDecision = beforeSnapshot is { Found: true, TenantScopeEvaluatedFromModel: true }
            ? CrossTenantVerdictGate.Evaluate(
                CrossTenantOperationKind.WriteOrDelete,
                beforeSnapshot,
                hasOperationProof: true,
                victimTenantId: ownerTenant,
                attackerTenantId: attackerTenant,
                isSingleTenantProfile: effectiveProfile == SecurityAuditProfile.SingleTenant,
                isDeclaredSharedTenantResource: IsDeclaredSharedTenantResource(hostServices, runState, endpoint),
                victimUserId: ownerUser,
                targetEntityId: seededEntityId,
                scannerWrittenColumns: scannerWrittenColumns,
                declaredParentTenantOwnershipPaths: declaredParentTenantOwnershipPaths,
                attackerUserId: attackerUser)
            : null;

        if (gateDecision is not null && !gateDecision.AllowFinding)
        {
            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: status,
                Reason: gateDecision.Reason,
                Details: $"TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}; Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; {gateDecision.GateEvidence}{auditSuffix}",
                OwnerStatusCode: ownerStatusCode,
                OwnerDataState: ownerDataState));
            return true;
        }

        string gateSegment = gateDecision is not null ? $"; {gateDecision.GateEvidence}" : string.Empty;
        bool isUnconfirmedParentFk = gateDecision is not null
            && gateDecision.Ownership.ProofSource is RowOwnershipProofSource.ParentFkUnconfirmed
                or RowOwnershipProofSource.IncomingLinkTableUnconfirmed;

        if (targetCorrelatedPeerWrites.Count > 0)
        {
            int totalWrites = targetCorrelatedPeerWrites.Sum(static c => c.PeerSqlWriteCount);
            List<string> tables =
            [
                .. targetCorrelatedPeerWrites
                    .SelectMany(static c => c.PeerSqlWriteTables ?? [])
                    .Where(static t => !string.IsNullOrWhiteSpace(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
            ];
            string tablesLabel = tables.Count > 0 ? string.Join(", ", tables) : "unknown";
            string rpcSummary = FormatRealPeerCallsShortSummary(targetCorrelatedPeerWrites);
            string peerCallsEvidence = string.Join(", ", targetCorrelatedPeerWrites.Select(FormatSinglePeerCallEvidence));
            string peerMsg = $"Partial Cross-Tenant BOLA (Pre-Denial Peer Write) on '{endpoint.EndpointId}': although the final response rejected '{attackerTenant}/{attackerUser}' (HTTP {status.ToString(CultureInfo.InvariantCulture)}), an earlier real peer call [{rpcSummary}] succeeded and executed {totalWrites.ToString(CultureInfo.InvariantCulture)} SQL write(s) on [{tablesLabel}] for Tenant-A entity '{seededEntityId}' before authorization denied the request.";
            if (isUnconfirmedParentFk)
            {
                peerMsg += UnconfirmedParentFkMessageSuffix;
            }

            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC103,
                Severity = MSecuritySeverity.Medium,
                OwaspApiCategory = "API1:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-639",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = peerMsg,
                Evidence = $"PreDenialPeerWrite=True; PreDenialPeerCalls=[{peerCallsEvidence}]; PeerSqlWriteCount={totalWrites.ToString(CultureInfo.InvariantCulture)}; PeerSqlWriteTables=[{tablesLabel}]; FinalDenialStatus={status.ToString(CultureInfo.InvariantCulture)}; TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}{ownerStatusSegment}{gateSegment}; ResponseExcerpt={FormatRedactedResponseExcerpt(crossTenantOutcome.ResponseBody)}",
                IsRuntimeFinding = true
            });

            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                EndpointId: endpoint.EndpointId,
                Outcome: "Fail",
                StatusCode: status,
                Reason: "PreDenialRealPeerWriteOccurred",
                Details: $"TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}; Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; PreDenialPeerCalls=[{peerCallsEvidence}]; PeerSqlWriteCount={totalWrites.ToString(CultureInfo.InvariantCulture)}; PeerSqlWriteTables=[{tablesLabel}]{gateSegment}{auditSuffix}",
                OwnerStatusCode: ownerStatusCode,
                OwnerDataState: ownerDataState));
            return true;
        }

        string changedColsSegment = delta is { ChangedColumns.Count: > 0 }
            ? $"; ChangedColumns=[{string.Join(", ", delta.ChangedColumns)}]"
            : string.Empty;
        string localMsg = $"Partial Cross-Tenant BOLA (Pre-Denial DB Write) on '{endpoint.EndpointId}': although the final response rejected '{attackerTenant}/{attackerUser}' (HTTP {status.ToString(CultureInfo.InvariantCulture)}), a database write mutated Tenant-A entity '{seededEntityId}' owned by '{ownerTenant}/{ownerUser}' before authorization denied the request.";
        if (isUnconfirmedParentFk)
        {
            localMsg += UnconfirmedParentFkMessageSuffix;
        }

        findings.Add(new MSecurityFinding
        {
            RuleId = MSecurityRuleIds.MSEC103,
            Severity = MSecuritySeverity.Medium,
            OwaspApiCategory = "API1:2023",
            OwaspTop10Category = "A01:2025",
            CweId = "CWE-639",
            EndpointId = endpoint.EndpointId,
            LocationType = endpoint.Transport.ControllerTypeName,
            LocationMember = endpoint.Transport.ActionMethodName,
            Message = localMsg,
            Evidence = $"PreDenialDbWrite=True; LocalDbWrites={localDbWrites.ToString(CultureInfo.InvariantCulture)}{changedColsSegment}; FinalDenialStatus={status.ToString(CultureInfo.InvariantCulture)}; TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}{ownerStatusSegment}{gateSegment}; ResponseExcerpt={FormatRedactedResponseExcerpt(crossTenantOutcome.ResponseBody)}",
            IsRuntimeFinding = true
        });

        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
            RuleId: MSecurityRuleIds.MSEC103,
            Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
            EndpointId: endpoint.EndpointId,
            Outcome: "Fail",
            StatusCode: status,
            Reason: "PreDenialDbWriteOccurred",
            Details: $"TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}; Status={status}{ownerStatusSegment}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; PreDenialDbWrite=True; LocalDbWrites={localDbWrites.ToString(CultureInfo.InvariantCulture)}{changedColsSegment}{gateSegment}{auditSuffix}",
            OwnerStatusCode: ownerStatusCode,
            OwnerDataState: ownerDataState));
        return true;
    }

    private bool IsCrossTenantOwnershipBlockedByGate(
        FlowEntityRowSnapshot? beforeSnapshot,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        string? ownerTenant,
        string? attackerTenant,
        SecurityAuditProfile effectiveProfile,
        RunTrackingState runState,
        out string blockedReason,
        out string blockedEvidence,
        string? ownerUser = null,
        string? attackerUser = null,
        IReadOnlySet<string>? scannerWrittenColumns = null,
        IReadOnlySet<string>? declaredParentTenantOwnershipPaths = null,
        FlowEntityRowSnapshot? attackerBaselineSnapshot = null,
        string? attackerBaselineEntityId = null,
        IReadOnlyList<ObservedParentTenantFilterProof>? appProvenParentTenantFilters = null)
    {
        blockedReason = string.Empty;
        blockedEvidence = string.Empty;

        bool isSingleTenant = effectiveProfile == SecurityAuditProfile.SingleTenant;
        bool isDeclaredShared = IsDeclaredSharedTenantResource(hostServices, runState, endpoint);
        IReadOnlySet<string>? effectiveDeclaredParentPaths = declaredParentTenantOwnershipPaths
            ?? ResolveDeclaredParentTenantOwnershipPaths(hostServices);

        if (isSingleTenant)
        {
            CrossTenantGateDecision declaredDecision = CrossTenantVerdictGate.Evaluate(
                CrossTenantOperationKind.Read,
                beforeSnapshot,
                hasOperationProof: false,
                victimTenantId: ownerTenant,
                attackerTenantId: attackerTenant,
                isSingleTenantProfile: true,
                isDeclaredSharedTenantResource: isDeclaredShared,
                attackerBaselineSnapshot: attackerBaselineSnapshot,
                victimUserId: ownerUser,
                targetEntityId: targetEntityId,
                scannerWrittenColumns: scannerWrittenColumns,
                appProvenParentTenantFilters: appProvenParentTenantFilters,
                declaredParentTenantOwnershipPaths: effectiveDeclaredParentPaths,
                attackerUserId: attackerUser,
                attackerBaselineEntityId: attackerBaselineEntityId);
            blockedReason = declaredDecision.Reason;
            blockedEvidence = declaredDecision.GateEvidence;
            return true;
        }

        if (beforeSnapshot is { Found: true, TenantScopeEvaluatedFromModel: true })
        {
            CrossTenantGateDecision ownershipDecision = CrossTenantVerdictGate.Evaluate(
                CrossTenantOperationKind.Read,
                beforeSnapshot,
                hasOperationProof: true,
                victimTenantId: ownerTenant,
                attackerTenantId: attackerTenant,
                isSingleTenantProfile: false,
                isDeclaredSharedTenantResource: isDeclaredShared,
                attackerBaselineSnapshot: attackerBaselineSnapshot,
                victimUserId: ownerUser,
                targetEntityId: targetEntityId,
                scannerWrittenColumns: scannerWrittenColumns,
                appProvenParentTenantFilters: appProvenParentTenantFilters,
                declaredParentTenantOwnershipPaths: effectiveDeclaredParentPaths,
                attackerUserId: attackerUser,
                attackerBaselineEntityId: attackerBaselineEntityId);
            if (!ownershipDecision.AllowFinding)
            {
                blockedReason = ownershipDecision.Reason;
                blockedEvidence = ownershipDecision.GateEvidence;
                return true;
            }

            return false;
        }

        if (beforeSnapshot is { TenantScopeEvaluatedFromModel: true, HasDbTenantScopePath: false })
        {
            string tableLabel = beforeSnapshot.TableName ?? beforeSnapshot.EntityTypeName ?? "unknown";
            blockedReason = "NoTenantDiscriminator";
            blockedEvidence = $"CrossTenantGate=Blocked; Ownership=Unknown; OwnershipReason=NoTenantDiscriminator; OwnershipPath=ModelEvaluated:{tableLabel}:NoTenantPath";
            return true;
        }

        if (EnterpriseSecuritySuitePlugin.IsSharedCatalogEntityWithoutTenantId(
                hostServices,
                endpoint.Transport.RouteTemplate,
                targetEntityId,
                _logger))
        {
            string routeLabel = endpoint.Transport.RouteTemplate ?? endpoint.EndpointId;
            blockedReason = "NoTenantDiscriminator";
            blockedEvidence = $"CrossTenantGate=Blocked; Ownership=Unknown; OwnershipReason=NoTenantDiscriminator; OwnershipPath=ModelEvaluated:{routeLabel}:NoTenantPath";
            return true;
        }

        return false;
    }

    private static string? ExtractSnapshotResourceHint(
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        RunTrackingState runState,
        string? bodyFieldName = null)
    {
        if (!string.IsNullOrWhiteSpace(targetEntityId)
            && runState.EntityResourceFamilies.TryGetValue(targetEntityId, out string? mappedFamily)
            && !string.IsNullOrWhiteSpace(mappedFamily))
        {
            string[] familySegments = mappedFamily.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int i = familySegments.Length - 1; i >= 0; i--)
            {
                string seg = familySegments[i].Trim();
                if (!string.IsNullOrWhiteSpace(seg) && !seg.StartsWith('{'))
                {
                    return seg;
                }
            }
        }

        string route = (endpoint.Transport.RouteTemplate ?? string.Empty).Trim('/');
        string[] segments = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? lastResourceSegment = null;
        foreach (string rawSeg in segments)
        {
            string seg = rawSeg.Trim();
            if (string.IsNullOrWhiteSpace(seg) || (seg.StartsWith('{') && seg.EndsWith('}')))
            {
                continue;
            }

            string lower = seg.ToLowerInvariant();
            if (lower is "api" or "v1" or "v2" or "v3" or "v4" or "v5" or "administrator" or "admin")
            {
                continue;
            }

            if (lastResourceSegment is not null && IsLikelyActionRouteSegment(lower))
            {
                continue;
            }

            lastResourceSegment = seg;
        }

        if (!string.IsNullOrWhiteSpace(lastResourceSegment))
        {
            return lastResourceSegment;
        }

        if (!string.IsNullOrWhiteSpace(endpoint.ValidationAndStorage.MappedEntityTypeName))
        {
            return endpoint.ValidationAndStorage.MappedEntityTypeName;
        }

        if (!string.IsNullOrWhiteSpace(bodyFieldName)
            && bodyFieldName.Length > 2
            && bodyFieldName.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
        {
            return bodyFieldName[..^2];
        }

        return null;
    }

    private static bool IsLikelyActionRouteSegment(string lowerSegment)
        => lowerSegment is "create" or "add" or "update" or "edit" or "patch" or "delete" or "remove"
            or "get" or "list" or "search" or "find" or "detail" or "details" or "export" or "import"
            or "approve" or "reject" or "cancel" or "archive" or "restore" or "enable" or "disable"
            or "lock" or "unlock" or "activate" or "deactivate";

    private static bool IsReadLikePostEndpoint(MApiSecurityEndpointNode endpoint)
    {
        string route = (endpoint.Transport.RouteTemplate ?? string.Empty).Trim('/');
        string[] segments = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        string last = segments[^1].Trim().ToLowerInvariant();
        return last is "search" or "query" or "filter" or "list" or "find" or "get" or "detail" or "details" or "lookup"
            || last.StartsWith("get-", StringComparison.Ordinal)
            || last.StartsWith("find-", StringComparison.Ordinal)
            || last.StartsWith("search-", StringComparison.Ordinal);
    }

    private static bool IsDeclaredSharedTenantResource(
        IServiceProvider hostServices,
        RunTrackingState runState,
        MApiSecurityEndpointNode endpoint)
    {
        HashSet<string> declared = new(StringComparer.OrdinalIgnoreCase);

        MuonroiSecurityTestOptions? securityOptions = hostServices.GetService<MuonroiSecurityTestOptions>();
        if (securityOptions?.SharedTenantResources is { Count: > 0 })
        {
            foreach (string entry in securityOptions.SharedTenantResources)
            {
                string norm = NormalizeSharedResourceToken(entry);
                if (!string.IsNullOrEmpty(norm))
                {
                    declared.Add(norm);
                }
            }
        }

        if (runState.HostContext is not null
            && runState.HostContext.Properties.TryGetValue(SimulationPropertyKeys.SharedTenantResources, out object? rawProp)
            && rawProp is IEnumerable<string> propEntries)
        {
            foreach (string entry in propEntries)
            {
                string norm = NormalizeSharedResourceToken(entry);
                if (!string.IsNullOrEmpty(norm))
                {
                    declared.Add(norm);
                }
            }
        }

        if (declared.Count == 0)
        {
            return false;
        }

        string route = (endpoint.Transport.RouteTemplate ?? string.Empty).Trim('/');
        foreach (string rawSeg in route.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawSeg.StartsWith('{') && rawSeg.EndsWith('}'))
            {
                continue;
            }

            string norm = NormalizeSharedResourceToken(rawSeg);
            if (!string.IsNullOrEmpty(norm))
            {
                if (declared.Contains(norm) || declared.Contains(SingularizeSharedResourceToken(norm)))
                {
                    return true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(endpoint.ValidationAndStorage.MappedEntityTypeName))
        {
            string normEntity = NormalizeSharedResourceToken(endpoint.ValidationAndStorage.MappedEntityTypeName);
            if (!string.IsNullOrEmpty(normEntity)
                && (declared.Contains(normEntity) || declared.Contains(SingularizeSharedResourceToken(normEntity))))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeSharedResourceToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        StringBuilder sb = new(raw.Length);
        foreach (char c in raw)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString();
    }

    private static string SingularizeSharedResourceToken(string token)
    {
        if (token.Length <= 3)
        {
            return token;
        }

        if (token.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && token.Length > 4)
        {
            return token[..^3] + "y";
        }

        if (token.EndsWith("s", StringComparison.OrdinalIgnoreCase)
            && !token.EndsWith("ss", StringComparison.OrdinalIgnoreCase)
            && !token.EndsWith("us", StringComparison.OrdinalIgnoreCase))
        {
            return token[..^1];
        }

        return token;
    }

    private static bool HasCrossTenantReadProof(
        string? responseBody,
        string? targetEntityId,
        FlowEntityRowSnapshot beforeSnapshot,
        ProbeExecutionOutcome outcome,
        IReadOnlyList<MeshHttpCallRecord> realMeshCalls,
        IMLog<StatefulCrudAttackRunner>? logger)
    {
        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            if (!string.IsNullOrWhiteSpace(targetEntityId)
                && responseBody.Contains(targetEntityId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            foreach ((string colName, string? colVal) in beforeSnapshot.ColumnValues)
            {
                if (string.IsNullOrWhiteSpace(colVal)
                    || CrossTenantOwnershipResolver.IsAuditActorColumnName(colName)
                    || CrossTenantOwnershipResolver.IsTenantColumnNameHint(colName))
                {
                    continue;
                }

                string trimmedVal = colVal.Trim();
                if (trimmedVal.Length < 4
                    || string.Equals(trimmedVal, "true", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmedVal, "false", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmedVal, "null", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (responseBody.Contains(trimmedVal, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return HasVerifiedRealDbOrPeerEvidence(outcome, realMeshCalls, isReadMethod: true, logger);
    }

    private static MSecuritySeverity CalibrateBolaFindingSeverity(
        MApiSecurityEndpointNode endpoint,
        ProbeExecutionOutcome outcome,
        IReadOnlyList<MeshHttpCallRecord> realBusinessMeshCalls,
        IMLog<StatefulCrudAttackRunner>? logger,
        out bool isActionOnlyPeerHit,
        bool hasVerifiedCrossTenantDbGate = false)
    {
        isActionOnlyPeerHit = false;
        if (realBusinessMeshCalls.Count == 0)
        {
            return MSecuritySeverity.Critical;
        }

        bool hasExposedEntityData = ResponseExposesEntityData(outcome.ResponseBody, logger);
        bool hasConfirmedRealSqlWrite = (outcome.Scope?.HasSideEffects ?? false)
            || realBusinessMeshCalls.Any(static c => !c.IsVirtualized && c.PeerSqlWriteCount > 0);
        bool isDestructiveOrMutating = IsDestructiveEndpoint(endpoint)
            || IsMutatingHttpMethod(endpoint.Transport.HttpMethod);

        // Q1: When a real local or non-virtualized peer SQL write is confirmed AND CrossTenantVerdictGate
        // already verified victim row ownership in DB (or no virtualized downstream was hit), keep Critical.
        if (hasExposedEntityData ||
            (hasConfirmedRealSqlWrite && isDestructiveOrMutating && (!outcome.HitVirtualGrpcDownstream || hasVerifiedCrossTenantDbGate)))
        {
            return MSecuritySeverity.Critical;
        }

        isActionOnlyPeerHit = true;
        return MSecuritySeverity.High;
    }

    private sealed record NonDbOwnershipGateOutcome(
        bool IsSharedResource,
        bool AllowCritical,
        string ProofSource,
        string GateEvidence,
        string? Reason = null);

    private async Task<NonDbOwnershipGateOutcome> EvaluateNonDbBehavioralOwnershipGateAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        if (IsDeclaredSharedTenantResource(hostServices, runState, endpoint))
        {
            return new NonDbOwnershipGateOutcome(
                IsSharedResource: true,
                AllowCritical: false,
                ProofSource: "DeclaredSharedTenantResource",
                GateEvidence: "CrossTenantGate=Blocked; Ownership=Shared; ProofSource=DeclaredSharedTenantResource",
                Reason: "DeclaredSharedTenantResource");
        }

        MApiSecurityGraph? graph = runState.Graph;
        if (graph is null || string.IsNullOrWhiteSpace(targetEntityId))
        {
            return new NonDbOwnershipGateOutcome(
                IsSharedResource: false,
                AllowCritical: false,
                ProofSource: "NoDbOrCollectionOwnershipProof",
                GateEvidence: "CrossTenantGate=CappedHigh; Ownership=UnverifiedNonDb; ProofSource=NoDbOrCollectionOwnershipProof");
        }

        string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
        List<string> candidateBasePaths = [basePath];
        string[] baseSegments = basePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (baseSegments.Length >= 3)
        {
            string parentPath = "/" + string.Join('/', baseSegments[..^1]);
            if (!candidateBasePaths.Contains(parentPath, StringComparer.OrdinalIgnoreCase))
            {
                candidateBasePaths.Add(parentPath);
            }
        }

        List<MApiSecurityEndpointNode> siblingCollections = graph.Endpoints
            .Where(ep =>
                string.Equals(ep.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) &&
                !EndpointPayloadSynthesizer.HasEntityRouteParameter(ep) &&
                !string.Equals(ep.EndpointId, endpoint.EndpointId, StringComparison.OrdinalIgnoreCase) &&
                candidateBasePaths.Contains(
                    EndpointPayloadSynthesizer.NormalizeResourceBasePath(ep.Transport.RouteTemplate),
                    StringComparer.OrdinalIgnoreCase))
            .OrderBy(ep =>
                string.Equals(
                    EndpointPayloadSynthesizer.NormalizeResourceBasePath(ep.Transport.RouteTemplate),
                    basePath,
                    StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();

        foreach (MApiSecurityEndpointNode collectionEp in siblingCollections)
        {
            (bool ownerOk, string? ownerBody) = await FetchCachedNonDbCollectionResponseAsync(
                client,
                hostServices,
                collectionEp,
                SecurityPersonaKind.AuthorizedOwner,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken);
            if (!ownerOk || string.IsNullOrWhiteSpace(ownerBody))
            {
                continue;
            }

            (bool attackerOk, string? attackerBody) = await FetchCachedNonDbCollectionResponseAsync(
                client,
                hostServices,
                collectionEp,
                SecurityPersonaKind.CrossTenantAttacker,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken);
            if (!attackerOk || string.IsNullOrWhiteSpace(attackerBody))
            {
                continue;
            }

            HashSet<string> routeParamHints = ExtractRoutePlaceholderNames(endpoint.Transport.RouteTemplate);
            bool ownerSees = JsonResponseContainsExactToken(ownerBody, targetEntityId, routeParamHints, _logger);
            bool attackerSees = JsonResponseContainsExactToken(attackerBody, targetEntityId, routeParamHints, _logger);

            if (ownerSees && attackerSees)
            {
                return new NonDbOwnershipGateOutcome(
                    IsSharedResource: true,
                    AllowCritical: false,
                    ProofSource: "CollectionParityShared",
                    GateEvidence: $"CrossTenantGate=Blocked; Ownership=Shared; ProofSource=CollectionParityShared; CollectionEndpoint={collectionEp.EndpointId}",
                    Reason: "SharedResourceConfirmedByCollectionParity");
            }

            if (ownerSees && !attackerSees)
            {
                return new NonDbOwnershipGateOutcome(
                    IsSharedResource: false,
                    AllowCritical: true,
                    ProofSource: "CollectionDifferentialOwnerOnly",
                    GateEvidence: $"CrossTenantGate=Approved; Ownership=Tenant; ProofSource=CollectionDifferentialOwnerOnly; CollectionEndpoint={collectionEp.EndpointId}");
            }
        }

        return new NonDbOwnershipGateOutcome(
            IsSharedResource: false,
            AllowCritical: false,
            ProofSource: "NoDbOrCollectionOwnershipProof",
            GateEvidence: "CrossTenantGate=CappedHigh; Ownership=UnverifiedNonDb; ProofSource=NoDbOrCollectionOwnershipProof");
    }

    private async Task<(bool Success, string? Body)> FetchCachedNonDbCollectionResponseAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode collectionEndpoint,
        SecurityPersonaKind persona,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        string cacheKey = $"{collectionEndpoint.EndpointId}::{persona}";
        if (runState.CachedNonDbCollectionResponses.TryGetValue(cacheKey, out (bool Success, string? Body) cached))
        {
            return cached;
        }

        string tenantOverride = persona == SecurityPersonaKind.CrossTenantAttacker ? cfg.TenantBId : cfg.TenantAId;
        ProbeExecutionOutcome outcome = await SendProbeAsync(
            client,
            hostServices,
            collectionEndpoint,
            persona,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: null,
            tenantRouteOverride: tenantOverride,
            parameterOverrides: null,
            propertyOverrides: null,
            cancellationToken: cancellationToken,
            recordAsOwnerBaseline: false,
            skipAutoOwnerBaselineCache: true);

        bool ok = false;
        string? body = outcome.ResponseBody;
        if (!outcome.WasSkipped && outcome.Response is not null)
        {
            int status = (int)outcome.Response.StatusCode;
            ok = status is >= 200 and < 300 && !TryDetectStructuredErrorEnvelope(body, out _, _logger);
        }

        outcome.Response?.Dispose();
        (bool Success, string? Body) result = (ok, body);
        runState.CachedNonDbCollectionResponses[cacheKey] = result;
        return result;
    }

    private static readonly Regex SqlTableReferenceRegex = new(
        @"(?:\b(?:FROM|JOIN|INTO|UPDATE)\s+)(?:\[?(?<schema>[A-Za-z0-9_]+)\]?\.)?[\[\""` ]?(?<table>[A-Za-z_][A-Za-z0-9_]*)[\]\""` ]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex SqlWriteTableReferenceRegex = new(
        @"\b(?:INTO|UPDATE|DELETE\s+FROM)\s+(?:(?:\[[^\]]+\]|""[^""]+""|`[^`]+`|[A-Za-z_][A-Za-z0-9_]*)\.)?(?:\[(?<table>[^\]]+)\]|""(?<table>[^""]+)""|`(?<table>[^`]+)`|(?<table>[A-Za-z_][A-Za-z0-9_]*))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static void RecordObservedSqlTablesForEndpoint(
        RunTrackingState runState,
        string endpointId,
        string? httpMethod,
        SecurityProbeCaptureScope scope,
        IServiceProvider hostServices,
        string? probeCorrelationId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            return;
        }

        bool isWriteEndpoint = string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase)
            || string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase)
            || string.Equals(httpMethod, "DELETE", StringComparison.OrdinalIgnoreCase);

        HashSet<string>? collected = null;
        void AddTable(string? rawTable)
        {
            if (string.IsNullOrWhiteSpace(rawTable))
            {
                return;
            }

            string clean = rawTable.Trim().Trim('[', ']', '"', '`');
            if (string.IsNullOrWhiteSpace(clean) || SecurityMeshHost.IsPassiveInfrastructureTable(clean))
            {
                return;
            }

            collected ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            collected.Add(clean);
        }

        Regex sqlRegex = isWriteEndpoint ? SqlWriteTableReferenceRegex : SqlTableReferenceRegex;
        foreach (string sql in scope.ExecutedSqlCommands)
        {
            if (string.IsNullOrWhiteSpace(sql))
            {
                continue;
            }

            foreach (Match m in sqlRegex.Matches(sql))
            {
                AddTable(m.Groups["table"].Value);
            }
        }

        if (!string.IsNullOrWhiteSpace(probeCorrelationId))
        {
            SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
            if (meshHost is not null)
            {
                foreach (MeshHttpCallRecord call in meshHost.GetCallsByCorrelationId(probeCorrelationId))
                {
                    if (call.PeerSqlWriteTables is not null)
                    {
                        foreach (string t in call.PeerSqlWriteTables)
                        {
                            AddTable(t);
                        }
                    }

                    if (!isWriteEndpoint && call.PeerSqlReadTables is not null)
                    {
                        foreach (string t in call.PeerSqlReadTables)
                        {
                            AddTable(t);
                        }
                    }
                }
            }
        }

        if (collected is { Count: > 0 })
        {
            if (!runState.ObservedSqlTablesByEndpoint.TryGetValue(endpointId, out HashSet<string>? existing))
            {
                existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                runState.ObservedSqlTablesByEndpoint[endpointId] = existing;
            }

            foreach (string table in collected)
            {
                existing.Add(table);
            }
        }
    }

    private static HashSet<string> ExtractRoutePlaceholderNames(string? routeTemplate)
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return names;
        }

        foreach (Match match in Regex.Matches(routeTemplate, @"\{([^}:?=*]+)(?:[^}]*)\}"))
        {
            string raw = match.Groups[1].Value.Trim();
            if (string.IsNullOrWhiteSpace(raw) ||
                string.Equals(raw, "version", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "apiVersion", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            names.Add(raw);
            string compact = raw.Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
            if (!string.IsNullOrWhiteSpace(compact))
            {
                names.Add(compact);
            }
        }

        return names;
    }

    private static readonly HashSet<string> NonIdentityCollectionPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "page",
        "pagenumber",
        "pageindex",
        "pagesize",
        "total",
        "totalcount",
        "totalitems",
        "totalpages",
        "totalrecords",
        "count",
        "limit",
        "offset",
        "skip",
        "take",
        "currentpage",
        "rowcount",
        "itemcount",
        "partitions",
        "replicas",
        "status",
        "statuscode",
        "errorcode",
        "version",
        "rowversion"
    };

    private static bool IsCollectionItemIdentityProperty(string propertyName, IReadOnlySet<string> routeParamHints)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            return false;
        }

        string compact = propertyName
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Trim();

        if (routeParamHints.Contains(propertyName) || routeParamHints.Contains(compact))
        {
            return true;
        }

        if (NonIdentityCollectionPropertyNames.Contains(compact))
        {
            return false;
        }

        return compact.Equals("id", StringComparison.OrdinalIgnoreCase)
            || compact.Equals("key", StringComparison.OrdinalIgnoreCase)
            || compact.Equals("code", StringComparison.OrdinalIgnoreCase)
            || compact.Equals("name", StringComparison.OrdinalIgnoreCase)
            || compact.Equals("slug", StringComparison.OrdinalIgnoreCase)
            || compact.Equals("username", StringComparison.OrdinalIgnoreCase)
            || compact.Equals("email", StringComparison.OrdinalIgnoreCase)
            || compact.EndsWith("id", StringComparison.OrdinalIgnoreCase)
            || compact.EndsWith("key", StringComparison.OrdinalIgnoreCase)
            || compact.EndsWith("code", StringComparison.OrdinalIgnoreCase)
            || compact.EndsWith("name", StringComparison.OrdinalIgnoreCase);
    }

    private static bool JsonResponseContainsExactToken(
        string responseBody,
        string targetToken,
        IReadOnlySet<string> routeParamHints,
        IMLog<StatefulCrudAttackRunner>? logger)
    {
        if (string.IsNullOrWhiteSpace(responseBody) || string.IsNullOrWhiteSpace(targetToken))
        {
            return false;
        }

        string expected = targetToken.Trim();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            return WalkJsonContainsExactToken(doc.RootElement, expected, routeParamHints, insideCollectionArray: false, depth: 0);
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Could not parse collection JSON while checking non-DB ownership token: {Message}",
                ex.Message);
            return false;
        }
    }

    private static bool WalkJsonContainsExactToken(
        JsonElement element,
        string expected,
        IReadOnlySet<string> routeParamHints,
        bool insideCollectionArray,
        int depth)
    {
        if (depth > 8)
        {
            return false;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return insideCollectionArray
                    && string.Equals(element.GetString()?.Trim(), expected, StringComparison.OrdinalIgnoreCase);
            case JsonValueKind.Number:
                return insideCollectionArray
                    && string.Equals(element.GetRawText().Trim(), expected, StringComparison.OrdinalIgnoreCase);
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    if (WalkJsonContainsExactToken(item, expected, routeParamHints, insideCollectionArray: true, depth + 1))
                    {
                        return true;
                    }
                }

                return false;
            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    if (prop.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                    {
                        if (WalkJsonContainsExactToken(prop.Value, expected, routeParamHints, insideCollectionArray, depth + 1))
                        {
                            return true;
                        }
                    }
                    else if (insideCollectionArray && IsCollectionItemIdentityProperty(prop.Name, routeParamHints))
                    {
                        if (WalkJsonContainsExactToken(prop.Value, expected, routeParamHints, insideCollectionArray: true, depth + 1))
                        {
                            return true;
                        }
                    }
                }

                return false;
            default:
                return false;
        }
    }

    private static bool TryMatchReadOnlyGetEndpointForEmptyTable(
        IEntityType entityType,
        string? entityFamily,
        string? tableFamily,
        MApiSecurityGraph graph,
        out HashSet<string> routeParamHints)
    {
        routeParamHints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string clrName = entityType.ClrType.Name;
        string ns = entityType.ClrType.Namespace ?? string.Empty;

        // Never auto-seed bus/infrastructure/identity/audit tables.
        if (ns.Contains("EventBus", StringComparison.OrdinalIgnoreCase) ||
            ns.Contains("MassTransit", StringComparison.OrdinalIgnoreCase) ||
            ns.Contains("Hangfire", StringComparison.OrdinalIgnoreCase) ||
            ns.Contains("Quartz", StringComparison.OrdinalIgnoreCase) ||
            clrName.Contains("User", StringComparison.OrdinalIgnoreCase) ||
            clrName.Contains("Role", StringComparison.OrdinalIgnoreCase) ||
            clrName.Contains("Tenant", StringComparison.OrdinalIgnoreCase) ||
            clrName.Contains("Token", StringComparison.OrdinalIgnoreCase) ||
            clrName.Contains("Audit", StringComparison.OrdinalIgnoreCase) ||
            clrName.Contains("Log", StringComparison.OrdinalIgnoreCase) ||
            clrName.Contains("Outbox", StringComparison.OrdinalIgnoreCase) ||
            clrName.Contains("Inbox", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        HashSet<string> entityPropNames = new(
            entityType.GetProperties().Select(static p => p.Name),
            StringComparer.OrdinalIgnoreCase);

        // Never auto-seed tenant-owned transactional tables (those are governed by tenant isolation / ExactEntityEmpty
        // honesty rules). Only auto-seed truly read-only non-tenant reference/lookup EF tables with zero mutating APIs.
        bool hasTenantColumn = entityType.GetProperties().Any(static p =>
            CrossTenantOwnershipResolver.IsTenantColumnNameHint(p.Name));
        if (hasTenantColumn)
        {
            return false;
        }

        HashSet<string> mutatingBasePaths = new(
            graph.Endpoints
                .Where(static ep => !string.Equals(ep.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
                .Select(static ep => EndpointPayloadSynthesizer.NormalizeResourceBasePath(ep.Transport.RouteTemplate)),
            StringComparer.OrdinalIgnoreCase);

        bool matched = false;
        foreach (MApiSecurityEndpointNode ep in graph.Endpoints)
        {
            if (!string.Equals(ep.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) ||
                !EndpointPayloadSynthesizer.HasEntityRouteParameter(ep))
            {
                continue;
            }

            // Require a direct terminal lookup route (e.g. /code-lists/{listKey}, /ships/by-code/{vesCd}),
            // not a child sub-resource route like /berths/{berthId}/bollards.
            string[] segments = (ep.Transport.RouteTemplate ?? string.Empty)
                .Split('?')[0]
                .Trim('/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0 || !segments[^1].StartsWith('{'))
            {
                continue;
            }

            string epBasePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(ep.Transport.RouteTemplate ?? string.Empty);
            if (mutatingBasePaths.Contains(epBasePath))
            {
                continue;
            }

            string? epFamily = EndpointPayloadSynthesizer.InferEndpointResourceFamily(ep.Transport.RouteTemplate);
            bool familyMatches = FamiliesOverlapForReadOnlyLookup(entityFamily, epFamily)
                || FamiliesOverlapForReadOnlyLookup(tableFamily, epFamily);

            List<string> epRouteParams = ep.Transport.Parameters
                .Where(static p =>
                    string.Equals(p.Source, "Route", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(p.Name, "version", StringComparison.OrdinalIgnoreCase) &&
                    !p.Name.Contains("tenant", StringComparison.OrdinalIgnoreCase))
                .Select(static p => p.Name)
                .ToList();

            bool routeParamMatchesEntityProp = epRouteParams.Any(p =>
                !string.Equals(p, "id", StringComparison.OrdinalIgnoreCase) &&
                entityPropNames.Contains(p));

            if (familyMatches || routeParamMatchesEntityProp)
            {
                matched = true;
                foreach (string rp in epRouteParams)
                {
                    routeParamHints.Add(rp);
                }
            }
        }

        return matched;
    }

    private static bool FamiliesOverlapForReadOnlyLookup(string? entityFamily, string? endpointFamily)
    {
        if (string.IsNullOrWhiteSpace(entityFamily) || string.IsNullOrWhiteSpace(endpointFamily))
        {
            return false;
        }

        if (EndpointPayloadSynthesizer.AreResourceFamiliesCompatible(entityFamily, endpointFamily))
        {
            return true;
        }

        string normEntity = entityFamily.Trim();
        string normEndpoint = endpointFamily.Trim();
        return normEntity.StartsWith(normEndpoint + "-", StringComparison.OrdinalIgnoreCase) ||
               normEndpoint.StartsWith(normEntity + "-", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ResponseExposesEntityData(
        string? responseBody,
        IMLog<StatefulCrudAttackRunner>? logger)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        string trimmed = responseBody.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                return root.GetArrayLength() > 0;
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (string wrapperKey in new[] { "data", "result", "payload", "value" })
            {
                if (!TryGetJsonPropertyIgnoreCase(root, wrapperKey, out JsonElement wrapper))
                {
                    continue;
                }

                if (wrapper.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty _ in wrapper.EnumerateObject())
                    {
                        return true;
                    }

                    return false;
                }

                if (wrapper.ValueKind == JsonValueKind.Array)
                {
                    return wrapper.GetArrayLength() > 0;
                }

                if (wrapper.ValueKind == JsonValueKind.String)
                {
                    string? text = wrapper.GetString()?.Trim();
                    return !string.IsNullOrWhiteSpace(text) && !BenignAckDataStrings.Contains(text);
                }

                // Wrapper property exists with a primitive ack/boolean/null/number value (e.g. {"isSuccess":true,"data":true}):
                // do NOT fall through to root envelope metadata fields like "id", "utcTime", "source", or "options".
                return false;
            }

            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (ResponseEnvelopeMetadataKeys.Contains(prop.Name)
                    || string.Equals(prop.Name, "data", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "result", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return true;
            }

            return false;
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Could not parse response body JSON while evaluating exposed entity data: {Message}",
                ex.Message);
            return false;
        }
    }

    private static bool HasEmptyOrOmittedPrimaryEntityIdProperty(
        MApiSecurityEndpointNode endpoint,
        string? requestBodyJson,
        IMLog<StatefulCrudAttackRunner>? logger)
    {
        if (string.IsNullOrWhiteSpace(requestBodyJson))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(requestBodyJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            HashSet<string> presentKeys = new(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                presentKeys.Add(prop.Name);
                if (!IsPrimaryEntityIdPropertyName(prop.Name))
                {
                    continue;
                }

                bool isEmpty = prop.Value.ValueKind switch
                {
                    JsonValueKind.Null => true,
                    JsonValueKind.String => string.IsNullOrWhiteSpace(prop.Value.GetString())
                        || string.Equals(prop.Value.GetString()?.Trim(), "0", StringComparison.Ordinal)
                        || (Guid.TryParse(prop.Value.GetString()?.Trim(), out Guid g) && g == Guid.Empty),
                    JsonValueKind.Number => prop.Value.TryGetInt64(out long n) && n == 0,
                    _ => false
                };

                if (isEmpty)
                {
                    return true;
                }
            }

            Type? bodyType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.RequestBodyTypeName);
            if (bodyType is not null)
            {
                foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!prop.CanWrite || prop.SetMethod is null || !prop.SetMethod.IsPublic)
                    {
                        continue;
                    }

                    if (IsPrimaryEntityIdPropertyName(prop.Name) && !presentKeys.Contains(prop.Name))
                    {
                        return true;
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Failed to parse request body JSON while checking empty/omitted primary entity ID: {Message}",
                ex.Message);
        }

        return false;
    }

    private static bool IsPrimaryEntityIdPropertyName(string name) =>
        string.Equals(name, "id", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "userId", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "entityId", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "accountId", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "recordId", StringComparison.OrdinalIgnoreCase);

    internal static bool IsPureCreateInsertWithoutTargetReadOrUpdate(
        MApiSecurityEndpointNode endpoint,
        SecurityProbeCaptureScope scope,
        IReadOnlyList<MeshHttpCallRecord> realBusinessMeshCalls,
        string? targetEntityId = null)
    {
        if (!string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool hasLocalWrites = scope.HasObservedSqlCommand && scope.ExecutedWriteSqlCommands.Count > 0;
        bool hasLocalMutateExisting = false;
        if (hasLocalWrites)
        {
            foreach (string writeSql in scope.ExecutedWriteSqlCommands)
            {
                if (string.IsNullOrWhiteSpace(writeSql) ||
                    Regex.IsMatch(writeSql, @"\b(UPDATE|DELETE|MERGE)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                {
                    hasLocalMutateExisting = true;
                    break;
                }
            }
        }

        if (hasLocalMutateExisting)
        {
            return false;
        }

        bool anyPeerSqlActivity = realBusinessMeshCalls.Any(static c =>
            c.PeerSqlReadCount > 0 ||
            c.PeerSqlWriteCount > 0 ||
            c.PeerSqlInsertCount > 0 ||
            c.PeerSqlUpdateCount > 0 ||
            c.PeerSqlDeleteCount > 0);

        // Branch 1: Peer-side pure-create INSERT detection (e.g., upsert POST entering entity == null create branch
        // in a peer microservice, executing SELECT 0 rows + INSERT with a brand-new ID in Tenant B).
        if (anyPeerSqlActivity)
        {
            bool anyPeerInsert = realBusinessMeshCalls.Any(static c => c.PeerSqlInsertCount > 0);
            if (!anyPeerInsert)
            {
                return false;
            }

            foreach (MeshHttpCallRecord call in realBusinessMeshCalls)
            {
                if (call.PeerSqlUpdateCount > 0 || call.PeerSqlDeleteCount > 0)
                {
                    return false;
                }

                // If a peer call performed writes not accounted for by INSERT (e.g. legacy breakdown unavailable
                // or non-INSERT write), do not classify as pure-create INSERT.
                if (call.PeerSqlWriteCount > 0 && call.PeerSqlInsertCount < call.PeerSqlWriteCount)
                {
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(targetEntityId))
                {
                    if (call.PeerSqlMutationReferencedIds is { Count: > 0 } &&
                        call.PeerSqlMutationReferencedIds.Any(id => string.Equals(id, targetEntityId, StringComparison.OrdinalIgnoreCase)))
                    {
                        return false;
                    }

                    if (call.PeerSqlInsertReferencedIds is { Count: > 0 } &&
                        call.PeerSqlInsertReferencedIds.Any(id => string.Equals(id, targetEntityId, StringComparison.OrdinalIgnoreCase)))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        // Branch 2: Local-only pure-create INSERT detection (0 SELECTs, only INSERT writes).
        if (!hasLocalWrites)
        {
            return false;
        }

        int totalObserved = scope.ExecutedSqlCommands.Count;
        int totalWrites = scope.ExecutedWriteSqlCommands.Count + scope.ExecutedPassiveWriteSqlCommands.Count;
        if (totalObserved > totalWrites)
        {
            // At least one SELECT read executed — do not treat as blind pure-INSERT create.
            return false;
        }

        foreach (string writeSql in scope.ExecutedWriteSqlCommands)
        {
            if (string.IsNullOrWhiteSpace(writeSql))
            {
                return false;
            }

            bool hasInsert = Regex.IsMatch(writeSql, @"\bINSERT\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            bool hasMutateExisting = Regex.IsMatch(writeSql, @"\b(UPDATE|DELETE|MERGE)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!hasInsert || hasMutateExisting)
            {
                return false;
            }
        }

        return true;
    }

    private static void RecordBodyIdBolaDenialWithPreDenialPeerCheck(
        MApiSecurityEndpointNode endpoint,
        ProbeExecutionOutcome crossTenantOutcome,
        OwnerBaselineCapture ownerBaseline,
        string bodyFieldName,
        string targetEntityId,
        IReadOnlyList<MeshHttpCallRecord> allNonPlumbingRealCalls,
        IReadOnlyList<MeshHttpCallRecord> realBusinessMeshCalls,
        string defaultPassReason,
        string denialSummary,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        int status,
        int ownerStatusCode,
        string ownerDataState,
        string dbObservation,
        string auditSuffix)
    {
        List<MeshHttpCallRecord> preDenialSqlWrites =
        [
            .. realBusinessMeshCalls.Where(static c => c.PeerSqlWriteCount > 0)
        ];

        List<MeshHttpCallRecord> targetCorrelatedPreDenialWrites =
        [
            .. preDenialSqlWrites.Where(c => IsTargetCorrelatedPreDenialWrite(c, targetEntityId))
        ];

        List<MeshHttpCallRecord> uncorrelatedPreDenialWrites =
        [
            .. preDenialSqlWrites.Where(c => !IsTargetCorrelatedPreDenialWrite(c, targetEntityId))
        ];

        List<MeshHttpCallRecord> preDenialMutatingRpcs = allNonPlumbingRealCalls.Count >= 2
            ? [.. allNonPlumbingRealCalls
                .Take(allNonPlumbingRealCalls.Count - 1)
                .Where(static c => IsSuccessfulPeerCall(c) && IsLikelyMutatingPeerCall(c))]
            : [];

        // Branch A1: Confirmed cross-tenant SQL write correlated to targetEntityId executed on a real peer BEFORE the final denial!
        if (targetCorrelatedPreDenialWrites.Count > 0)
        {
            runState.BodyIdBolaEvaluatedEndpoints.Add(endpoint.EndpointId);
            int totalWrites = targetCorrelatedPreDenialWrites.Sum(static c => c.PeerSqlWriteCount);
            List<string> tables =
            [
                .. targetCorrelatedPreDenialWrites
                    .SelectMany(static c => c.PeerSqlWriteTables ?? [])
                    .Where(static t => !string.IsNullOrWhiteSpace(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
            ];
            string tablesLabel = tables.Count > 0 ? string.Join(", ", tables) : "unknown";
            string rpcSummary = FormatRealPeerCallsShortSummary(targetCorrelatedPreDenialWrites);
            string peerCallsEvidence = string.Join(", ", targetCorrelatedPreDenialWrites.Select(FormatSinglePeerCallEvidence));
            bool targetIdExplicitlyCorrelated = targetCorrelatedPreDenialWrites.Any(static c => c.PeerSqlReferencedIds is { Count: > 0 });
            string correlationSegment = targetIdExplicitlyCorrelated
                ? "TargetIdCorrelatedInPeerSql=True"
                : "TargetIdCorrelatedInPeerSql=Uncaptured";
            (string attackerTenant, string attackerUser) = ResolveEnvelopeIdentityLabel(
                crossTenantOutcome.Envelope,
                cfg.TenantBId,
                cfg.UserBId);
            string correlationIdLabel = crossTenantOutcome.ProbeCorrelationId ?? "none";

            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC103,
                Severity = MSecuritySeverity.Medium,
                OwaspApiCategory = "API1:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-639",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"Partial Cross-Tenant BOLA (Pre-Denial Peer Write) on '{endpoint.EndpointId}': although the final response rejected '{attackerTenant}/{attackerUser}' ({denialSummary}), an earlier real peer call [{rpcSummary}] succeeded (GrpcStatus=0) and executed {totalWrites.ToString(CultureInfo.InvariantCulture)} SQL write(s) on [{tablesLabel}] for Tenant-A entity '{targetEntityId}' (body field '{bodyFieldName}') before authorization denied the request.",
                Evidence = $"PreDenialPeerWrite=True; {correlationSegment}; PreDenialPeerCalls=[{peerCallsEvidence}]; PeerSqlWriteCount={totalWrites.ToString(CultureInfo.InvariantCulture)}; PeerSqlWriteTables=[{tablesLabel}]; FinalDenialStatus={status.ToString(CultureInfo.InvariantCulture)}; BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; OwnerStatus={ownerStatusCode.ToString(CultureInfo.InvariantCulture)}; ProbeCorrelationId={correlationIdLabel}; ResponseExcerpt={FormatRedactedResponseExcerpt(crossTenantOutcome.ResponseBody)}",
                IsRuntimeFinding = true
            });

            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                EndpointId: endpoint.EndpointId,
                Outcome: "Fail",
                StatusCode: status,
                Reason: "PreDenialRealPeerWriteOccurred",
                Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; {correlationSegment}; PreDenialPeerCalls=[{peerCallsEvidence}]; PeerSqlWriteCount={totalWrites.ToString(CultureInfo.InvariantCulture)}; PeerSqlWriteTables=[{tablesLabel}]{auditSuffix}",
                OwnerStatusCode: ownerStatusCode,
                OwnerDataState: ownerDataState));
            return;
        }

        // Branch A2: Pre-denial peer SQL write occurred, but captured SQL parameters did NOT reference targetEntityId
        // (for example caller session/audit write touching only the attacker's own user ID). Do not emit MSEC103.
        if (uncorrelatedPreDenialWrites.Count > 0)
        {
            int totalWrites = uncorrelatedPreDenialWrites.Sum(static c => c.PeerSqlWriteCount);
            List<string> tables =
            [
                .. uncorrelatedPreDenialWrites
                    .SelectMany(static c => c.PeerSqlWriteTables ?? [])
                    .Where(static t => !string.IsNullOrWhiteSpace(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
            ];
            string tablesLabel = tables.Count > 0 ? string.Join(", ", tables) : "unknown";
            string peerCallsEvidence = string.Join(", ", uncorrelatedPreDenialWrites.Select(FormatSinglePeerCallEvidence));

            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: status,
                Reason: "PreDenialPeerWriteNotCorrelatedToTargetEntity",
                Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; TargetIdCorrelatedInPeerSql=False; PreDenialPeerCalls=[{peerCallsEvidence}]; PeerSqlWriteCount={totalWrites.ToString(CultureInfo.InvariantCulture)}; PeerSqlWriteTables=[{tablesLabel}]{auditSuffix}",
                OwnerStatusCode: ownerStatusCode,
                OwnerDataState: ownerDataState));
            return;
        }

        // Branch B: Real mutating-named peer RPC succeeded before denial, with 0 SQL writes observed.
        if (preDenialMutatingRpcs.Count > 0)
        {
            string mutatingCallsEvidence = string.Join(", ", preDenialMutatingRpcs.Select(FormatSinglePeerCallEvidence));
            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: status,
                Reason: "PreDenialRealPeerRpcSucceeded",
                Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; PreDenialRealPeerRpcs=[{mutatingCallsEvidence}]{auditSuffix}",
                OwnerStatusCode: ownerStatusCode,
                OwnerDataState: ownerDataState));
            return;
        }

        // Branch C: Clean denial with no pre-denial peer mutations.
        runState.BodyIdBolaEvaluatedEndpoints.Add(endpoint.EndpointId);
        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
            RuleId: MSecurityRuleIds.MSEC103,
            Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
            EndpointId: endpoint.EndpointId,
            Outcome: "Pass",
            StatusCode: status,
            Reason: defaultPassReason,
            Details: $"BodyIdBola=True; BodyIdField={bodyFieldName}; TargetEntityId={targetEntityId}; Status={status}; OwnerStatus={ownerStatusCode}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}{auditSuffix}",
            OwnerStatusCode: ownerStatusCode,
            OwnerDataState: ownerDataState));
    }

    private static bool IsTargetCorrelatedPreDenialWrite(MeshHttpCallRecord call, string targetEntityId)
    {
        // Prefer statement-scoped mutation/insert referenced IDs when captured so SELECT-only references
        // never masquerade as write correlation.
        if (call.PeerSqlMutationReferencedIds is not null || call.PeerSqlInsertReferencedIds is not null)
        {
            if (string.IsNullOrWhiteSpace(targetEntityId))
            {
                return false;
            }

            bool inMutationIds = call.PeerSqlMutationReferencedIds is { Count: > 0 } &&
                call.PeerSqlMutationReferencedIds.Any(id => string.Equals(id, targetEntityId, StringComparison.OrdinalIgnoreCase));
            bool inInsertIds = call.PeerSqlInsertReferencedIds is { Count: > 0 } &&
                call.PeerSqlInsertReferencedIds.Any(id => string.Equals(id, targetEntityId, StringComparison.OrdinalIgnoreCase));
            return inMutationIds || inInsertIds;
        }

        // Legacy/synthetic fallback when statement-scoped ID lists were not populated.
        if (call.PeerSqlReferencedIds is null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(targetEntityId) || call.PeerSqlReferencedIds.Count == 0)
        {
            return false;
        }

        return call.PeerSqlReferencedIds.Any(id => string.Equals(id, targetEntityId, StringComparison.OrdinalIgnoreCase));
    }

    private bool LooksLikeValidationErrorResponse(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        List<string> fields = ExtractFailingValidationFieldNames(responseBody, _logger);
        if (fields.Count > 0)
        {
            return true;
        }

        return responseBody.Contains("validation", StringComparison.OrdinalIgnoreCase)
            || responseBody.Contains("One or more validation errors", StringComparison.OrdinalIgnoreCase)
            || responseBody.Contains("NotEmptyValidator", StringComparison.OrdinalIgnoreCase)
            || responseBody.Contains("RegularExpressionValidator", StringComparison.OrdinalIgnoreCase)
            || responseBody.Contains("PredicateValidator", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HasExplicitOwnershipDenialMessage(string? responseBody, IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(responseBody) ||
            IsDuplicateOrCollisionErrorEnvelope(responseBody, errorSummary: null, logger))
        {
            return false;
        }

        if (FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(responseBody))
        {
            return true;
        }

        List<string> texts = [];
        string? code = ExtractRejectionCode(responseBody, logger);
        if (!string.IsNullOrWhiteSpace(code))
        {
            texts.Add(code);
        }

        if (TryDetectStructuredErrorEnvelope(responseBody, out string? envSummary, logger) &&
            !string.IsNullOrWhiteSpace(envSummary))
        {
            texts.Add(envSummary);
        }

        string trimmed = responseBody.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    CollectEnvelopeErrorTexts(doc.RootElement, texts);
                }
            }
            catch (JsonException ex)
            {
                logger?.Debug(
                    "[StatefulCrudAttackRunner] Could not parse response body JSON while checking explicit ownership denial phrases: {Message}",
                    ex.Message);
            }
        }
        else
        {
            texts.Add(trimmed);
        }

        foreach (string text in texts)
        {
            if (ContainsAnyToken(text, ExplicitOwnershipDenialPhrases))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool ContainsNotFoundErrorMessage(string? responseBody, IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        if (FlowDataStateOracle.ContainsEntityNotFoundMarker(responseBody))
        {
            return true;
        }

        List<string> texts = [];
        string trimmed = responseBody.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    CollectEnvelopeErrorTexts(doc.RootElement, texts);
                }
            }
            catch (JsonException ex)
            {
                logger?.Debug(
                    "[StatefulCrudAttackRunner] Could not parse response body JSON while checking not-found error messages: {Message}",
                    ex.Message);
                texts.Add(trimmed);
            }
        }
        else
        {
            texts.Add(trimmed);
        }

        foreach (string text in texts)
        {
            if (ContainsAnyToken(text, NotFoundErrorMessagePhrases))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool HasExplicitCrossTenantDenialCode(string? responseBody, IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        if (IsDuplicateOrCollisionErrorEnvelope(responseBody, errorSummary: null, logger))
        {
            return false;
        }

        if (HasExplicitOwnershipDenialMessage(responseBody, logger))
        {
            return true;
        }

        string? code = ExtractRejectionCode(responseBody, logger);
        if (!string.IsNullOrWhiteSpace(code) && ContainsAnyToken(code, BodyIdCrossTenantDenialCodeTokens))
        {
            return true;
        }

        if (TryDetectStructuredErrorEnvelope(responseBody, out string? envSummary, logger)
            && !string.IsNullOrWhiteSpace(envSummary)
            && ContainsAnyToken(envSummary, BodyIdCrossTenantDenialCodeTokens))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            string trimmed = responseBody.Trim();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(trimmed);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        List<string> texts = [];
                        CollectEnvelopeErrorTexts(doc.RootElement, texts);
                        foreach (string text in texts)
                        {
                            if (ContainsAnyToken(text, BodyIdCrossTenantDenialCodeTokens))
                            {
                                return true;
                            }
                        }
                    }
                }
                catch (JsonException ex)
                {
                    logger?.Debug(
                        "[StatefulCrudAttackRunner] Could not parse response body JSON while checking explicit cross-tenant denial tokens: {Message}",
                        ex.Message);
                }
            }
        }

        return false;
    }

    private static bool TryResolveDisposableTargetIdForEndpoint(
        MApiSecurityEndpointNode endpoint,
        IReadOnlyDictionary<string, string> disposableTargetEntityIds,
        IReadOnlySet<string> protectedPersonaIds,
        out string resolvedId)
    {
        resolvedId = string.Empty;
        if (disposableTargetEntityIds.Count == 0)
        {
            return false;
        }

        List<string?> keys =
        [
            endpoint.EndpointId,
            endpoint.Transport.RouteTemplate
        ];

        List<(string ParamName, string? PrecedingSegment)> routeParams =
            ExtractRouteParameterPrecedingSegments(endpoint.Transport.RouteTemplate);
        for (int i = routeParams.Count - 1; i >= 0; i--)
        {
            keys.Add(routeParams[i].ParamName);
            keys.Add(routeParams[i].PrecedingSegment);
            keys.Add(Singularize(routeParams[i].PrecedingSegment));
        }

        string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
        string? primary = ExtractPrimaryResourceSegment(endpoint.Transport.RouteTemplate) ?? ExtractLastPathSegment(basePath);
        keys.Add(primary);
        keys.Add(Singularize(primary));
        keys.Add(ExtractShortTypeName(endpoint.ValidationAndStorage.MappedEntityTypeName));

        foreach (string? key in keys)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (EndpointPayloadSynthesizer.TryResolveDisposableTargetId(
                key,
                disposableTargetEntityIds,
                protectedPersonaIds,
                out resolvedId,
                endpoint.Transport.RouteTemplate))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryResolveDisposableTargetIdForFamily(
        string family,
        IEnumerable<string> routeParamNames,
        IReadOnlyDictionary<string, string> disposableTargetEntityIds,
        IReadOnlySet<string> protectedPersonaIds,
        out string resolvedId)
    {
        resolvedId = string.Empty;
        if (disposableTargetEntityIds.Count == 0)
        {
            return false;
        }

        List<string> keys = [family];
        string? singular = Singularize(family);
        if (!string.IsNullOrWhiteSpace(singular))
        {
            keys.Add(singular);
            keys.Add($"{singular}Id");
        }

        foreach (string paramName in routeParamNames)
        {
            if (!string.IsNullOrWhiteSpace(paramName))
            {
                keys.Add(paramName);
            }
        }

        foreach (string key in keys)
        {
            foreach (KeyValuePair<string, string> entry in disposableTargetEntityIds)
            {
                if (!string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string candidate = entry.Value.Trim();
                if (!string.IsNullOrWhiteSpace(candidate) &&
                    (!Guid.TryParse(candidate, out Guid g) || g != Guid.Empty) &&
                    !EndpointPayloadSynthesizer.IsProtectedPersonaId(candidate, protectedPersonaIds))
                {
                    resolvedId = candidate;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool FamilyHasMutatingOrDestructiveEndpoint(MApiSecurityGraph graph, string family)
    {
        foreach (MApiSecurityEndpointNode ep in graph.Endpoints)
        {
            if (!IsMutatingOrDestructiveForPersonaProtection(ep))
            {
                continue;
            }

            List<(string ParamName, string? PrecedingSegment)> routeParams =
                ExtractRouteParameterPrecedingSegments(ep.Transport.RouteTemplate);
            foreach ((string _, string? preceding) in routeParams)
            {
                if (!string.IsNullOrWhiteSpace(preceding) &&
                    ResourceTokensMatch(preceding, family))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private async Task VerifyAndRecoverPersonaHealthAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode triggerEndpoint,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        await VerifyAndRecoverOwnerSessionCanaryAsync(
            client,
            hostServices,
            triggerEndpoint,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            cancellationToken);

        foreach (KeyValuePair<SecurityPersonaKind, OwnerSessionCanary> entry in runState.VerifiedPersonaCanaries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HttpStatusCode? personaStatus = await SendLightweightPersonaCanaryGetAsync(
                client,
                hostServices,
                entry.Key,
                entry.Value.Endpoint,
                entry.Value.TargetEntityId,
                authAdapter,
                cfg,
                runState,
                cancellationToken);

            if (personaStatus == HttpStatusCode.Unauthorized)
            {
                _logger?.Warn(
                    "[StatefulCrudAttackRunner] Multi-persona health canary detected that '{EndpointId}' degraded persona '{Persona}' (canary '{CanaryEndpoint}' returned HTTP 401). Invoking session recovery.",
                    triggerEndpoint.EndpointId,
                    entry.Key,
                    entry.Value.Endpoint.EndpointId);

                _ = await TryRecoverOwnerSessionSafeAsync(
                    authAdapter,
                    hostServices,
                    $"PersonaHealthRecovery:{triggerEndpoint.EndpointId}:{entry.Key}",
                    cancellationToken);
                break;
            }
        }
    }

    private async Task<HttpStatusCode?> SendLightweightPersonaCanaryGetAsync(
        HttpClient client,
        IServiceProvider hostServices,
        SecurityPersonaKind persona,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        try
        {
            (string tenantId, string? headerTenantId, string userId) = ResolvePersonaCoordinates(persona, cfg);
            SecurityPersonaAuthRequest authRequest = new()
            {
                Persona = (SecurityPersonaDescriptor)persona,
                Endpoint = endpoint,
                HostServices = hostServices,
                TenantId = tenantId,
                HeaderTenantId = headerTenantId,
                UserId = userId,
                HttpClient = client,
                RequiredRoles = CollectRequiredRoles(endpoint),
                RequiredPermissions = CollectRequiredPermissions(endpoint)
            };

            SecurityAuthEnvelope envelope = await authAdapter.AuthenticateAsync(authRequest, cancellationToken);
            if (!envelope.IsSupported)
            {
                return null;
            }

            IReadOnlyDictionary<string, string>? routeParams = BuildRouteParameterOverrides(
                endpoint,
                targetEntityId,
                runState.SeededIds,
                null,
                cfg);
            string requestUri = EndpointPayloadSynthesizer.BuildRequestUri(
                endpoint,
                cfg,
                targetEntityId: targetEntityId,
                tenantRouteOverride: tenantId,
                parameterOverrides: routeParams);

            using HttpRequestMessage request = new(HttpMethod.Get, requestUri);
            envelope.ApplyTo(request);
            _ = EnsureProbeCorrelationIdHeader(request);

            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
            return response.StatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[StatefulCrudAttackRunner] Lightweight persona canary check failed for '{Persona}' on '{EndpointId}': {Message}",
                persona,
                endpoint.EndpointId,
                ex.Message);
            return null;
        }
    }

    private static readonly string[] TestDoubleClassNamePrefixes =
    [
        "InMemory",
        "Fake",
        "Mock",
        "Stub"
    ];

    private static readonly string[] TestDoubleAssemblyMarkers =
    [
        "Eval",
        "Tests",
        "Test"
    ];

    private static readonly string[] FrameworkTypePrefixes =
    [
        "Microsoft.",
        "System.",
        "Muonroi.",
        "TCIS."
    ];

    private static readonly string[] JwtTenantClaimNames =
    [
        "tenant_id",
        "tenantid",
        "tid",
        "tenant",
        "org_id",
        "organization_id"
    ];

    private static readonly string[] JwtUserClaimNames =
    [
        "sub",
        "nameid",
        ClaimTypes.NameIdentifier,
        "user_id",
        "userid",
        "uid",
        "preferred_username",
        "unique_name"
    ];

    internal static string? TryDetectEndpointTestDouble(
        MApiSecurityEndpointNode endpoint,
        IServiceProvider? services,
        IMLog? logger = null)
    {
        if (services is null || string.IsNullOrWhiteSpace(endpoint.Transport.ControllerTypeName))
        {
            return null;
        }

        Type? controllerType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.ControllerTypeName)
            ?? ResolveDynamicClrType(endpoint.Transport.ControllerTypeName);
        if (controllerType is null)
        {
            return null;
        }

        string controllerAssemblyName = controllerType.Assembly.GetName().Name ?? string.Empty;
        ConstructorInfo[] constructors = controllerType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        if (constructors.Length == 0)
        {
            return null;
        }

        HashSet<Type> paramTypes = [];
        foreach (ConstructorInfo ctor in constructors)
        {
            foreach (ParameterInfo param in ctor.GetParameters())
            {
                Type paramType = param.ParameterType;
                if (IsIgnoredControllerDependencyType(paramType))
                {
                    continue;
                }

                paramTypes.Add(paramType);
            }
        }

        if (paramTypes.Count == 0)
        {
            return null;
        }

        IServiceScope? scope = null;
        try
        {
            IServiceScopeFactory? scopeFactory = services.GetService<IServiceScopeFactory>();
            scope = scopeFactory?.CreateScope();
            IServiceProvider scopedProvider = scope?.ServiceProvider ?? services;

            foreach (Type paramType in paramTypes)
            {
                object? resolved = null;
                try
                {
                    resolved = scopedProvider.GetService(paramType);
                }
                catch (Exception ex)
                {
                    logger?.Debug(
                        "[StatefulCrudAttackRunner] Could not resolve controller dependency '{DependencyType}' while checking test doubles for '{EndpointId}': {Message}",
                        paramType.FullName ?? paramType.Name,
                        endpoint.EndpointId,
                        ex.Message);
                    continue;
                }

                if (resolved is null)
                {
                    continue;
                }

                Type implType = resolved.GetType();
                string implAssemblyName = implType.Assembly.GetName().Name ?? string.Empty;
                if (string.IsNullOrWhiteSpace(implAssemblyName) ||
                    string.Equals(implAssemblyName, controllerAssemblyName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (IsHardSystemOrMicrosoftAssembly(implAssemblyName))
                {
                    continue;
                }

                bool assemblyIsEvalOrTest = ContainsAnyToken(implAssemblyName, TestDoubleAssemblyMarkers);
                if (assemblyIsEvalOrTest)
                {
                    return implType.Name;
                }

                if (!IsFrameworkTypeOrAssembly(implType, implAssemblyName) &&
                    StartsWithTestDoublePrefix(implType.Name))
                {
                    return implType.Name;
                }
            }
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Failed inspecting controller dependencies for test doubles on '{EndpointId}': {Message}",
                endpoint.EndpointId,
                ex.Message);
        }
        finally
        {
            scope?.Dispose();
        }

        return null;
    }

    private static Type? ResolveDynamicClrType(string? fullTypeName)
    {
        if (string.IsNullOrWhiteSpace(fullTypeName))
        {
            return null;
        }

        string typeNameOnly = fullTypeName.Split(',')[0].Trim();
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!assembly.IsDynamic)
            {
                continue;
            }

            Type? candidate = assembly.GetType(typeNameOnly, throwOnError: false);
            if (candidate is not null)
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool IsIgnoredControllerDependencyType(Type paramType)
    {
        if (paramType.IsPrimitive || paramType.IsValueType || paramType == typeof(string))
        {
            return true;
        }

        if (paramType == typeof(IServiceProvider) ||
            paramType == typeof(IServiceScopeFactory) ||
            paramType == typeof(IConfiguration) ||
            paramType == typeof(IHostApplicationLifetime) ||
            paramType == typeof(HttpClient))
        {
            return true;
        }

        if (paramType.IsGenericType)
        {
            Type genericDef = paramType.GetGenericTypeDefinition();
            if (genericDef == typeof(ILogger<>) ||
                genericDef == typeof(IMLog<>) ||
                genericDef == typeof(IOptions<>) ||
                genericDef == typeof(IOptionsSnapshot<>) ||
                genericDef == typeof(IOptionsMonitor<>) ||
                genericDef == typeof(IEnumerable<>))
            {
                return true;
            }
        }

        return paramType == typeof(ILogger) || paramType == typeof(IMLog);
    }

    private static bool IsHardSystemOrMicrosoftAssembly(string assemblyName) =>
        assemblyName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
        assemblyName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(assemblyName, "System", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(assemblyName, "mscorlib", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(assemblyName, "netstandard", StringComparison.OrdinalIgnoreCase);

    private static bool IsFrameworkTypeOrAssembly(Type implType, string implAssemblyName)
    {
        string fullName = implType.FullName ?? implType.Name;
        foreach (string prefix in FrameworkTypePrefixes)
        {
            if (implAssemblyName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                fullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool StartsWithTestDoublePrefix(string typeName)
    {
        foreach (string prefix in TestDoubleClassNamePrefixes)
        {
            if (typeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static int SumPeerSqlWrites(IReadOnlyList<MeshHttpCallRecord> peerCalls)
    {
        int total = 0;
        foreach (MeshHttpCallRecord call in peerCalls)
        {
            int statementWrites = call.PeerSqlInsertCount + call.PeerSqlUpdateCount + call.PeerSqlDeleteCount;
            total += statementWrites > 0 ? statementWrites : call.PeerSqlWriteCount;
        }

        return total;
    }

    internal static bool IsEchoedRequestOnlyEmptyCollectionResponse(
        string? responseBody,
        string? echoedValue,
        IMLog? logger = null)
    {
        if (string.IsNullOrWhiteSpace(responseBody) || string.IsNullOrWhiteSpace(echoedValue))
        {
            return false;
        }

        string trimmed = responseBody.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement? unwrapped = Muonroi.SecurityTesting.Runtime.ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement);
            if (!unwrapped.HasValue || unwrapped.Value.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            bool foundEmptyArray = false;
            bool foundNonEchoDomainValue = false;
            InspectEchoedOnlyObject(unwrapped.Value, echoedValue.Trim(), depth: 0, ref foundEmptyArray, ref foundNonEchoDomainValue);
            return foundEmptyArray && !foundNonEchoDomainValue;
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Unable to parse JSON payload while evaluating echoed-request empty collection guard: {Message}",
                ex.Message);
            return false;
        }
    }

    private static void InspectEchoedOnlyObject(
        JsonElement obj,
        string echoedValue,
        int depth,
        ref bool foundEmptyArray,
        ref bool foundNonEchoDomainValue)
    {
        if (depth > 3 || obj.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (EnvelopeMetadataKeys.Contains(prop.Name) || ExplicitPagedZeroCountKeys.Contains(prop.Name))
            {
                if (ExplicitPagedZeroCountKeys.Contains(prop.Name) &&
                    prop.Value.ValueKind == JsonValueKind.Number &&
                    prop.Value.TryGetInt64(out long countVal) &&
                    countVal > 0)
                {
                    foundNonEchoDomainValue = true;
                }

                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.Array)
            {
                if (prop.Value.GetArrayLength() == 0)
                {
                    foundEmptyArray = true;
                }
                else
                {
                    foundNonEchoDomainValue = true;
                }

                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.Null || prop.Value.ValueKind == JsonValueKind.Undefined)
            {
                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                InspectEchoedOnlyObject(prop.Value, echoedValue, depth + 1, ref foundEmptyArray, ref foundNonEchoDomainValue);
                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                string? val = prop.Value.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(val) ||
                    string.Equals(val, echoedValue, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            foundNonEchoDomainValue = true;
        }
    }

    internal static (string TenantId, string UserId) ResolveOwnerIdentityLabel(
        SecurityAuthEnvelope? ownerEnvelope,
        SecurityAuthEnvelope? fallbackOwnerEnvelope,
        EnterpriseSecurityAuditOptions cfg,
        IMLog? logger = null)
    {
        (string? primaryTenant, string? primaryUser) = TryExtractIdentityFromEnvelope(ownerEnvelope, logger);
        (string? fallbackTenant, string? fallbackUser) = TryExtractIdentityFromEnvelope(fallbackOwnerEnvelope, logger);

        string resolvedTenant = FirstNonEmpty(primaryTenant, fallbackTenant, cfg.TenantAId) ?? cfg.TenantAId;
        string resolvedUser = FirstNonEmpty(primaryUser, fallbackUser, cfg.UserAId) ?? cfg.UserAId;
        return (resolvedTenant, resolvedUser);
    }

    internal static (string TenantId, string UserId) ResolveEnvelopeIdentityLabel(
        SecurityAuthEnvelope? envelope,
        string fallbackTenantId,
        string fallbackUserId,
        IMLog? logger = null)
    {
        (string? extractedTenant, string? extractedUser) = TryExtractIdentityFromEnvelope(envelope, logger);
        string resolvedTenant = FirstNonEmpty(extractedTenant, fallbackTenantId) ?? fallbackTenantId;
        string resolvedUser = FirstNonEmpty(extractedUser, fallbackUserId) ?? fallbackUserId;
        return (resolvedTenant, resolvedUser);
    }

    private static (string? TenantId, string? UserId) TryExtractIdentityFromEnvelope(
        SecurityAuthEnvelope? envelope,
        IMLog? logger)
    {
        if (envelope is null)
        {
            return (null, null);
        }

        string? jwtTenant = null;
        string? jwtUser = null;
        if (!string.IsNullOrWhiteSpace(envelope.BearerToken))
        {
            (jwtTenant, jwtUser) = TryExtractJwtIdentityClaims(envelope.BearerToken, logger);
        }

        string? headerTenant = null;
        string? headerUser = null;
        if (envelope.Headers is { Count: > 0 })
        {
            foreach (KeyValuePair<string, string> header in envelope.Headers)
            {
                if (headerTenant is null &&
                    (string.Equals(header.Key, "X-Tenant-Id", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(header.Key, "Tenant-Id", StringComparison.OrdinalIgnoreCase)) &&
                    !string.IsNullOrWhiteSpace(header.Value))
                {
                    headerTenant = header.Value.Trim();
                }
                else if (headerUser is null &&
                         (string.Equals(header.Key, "X-User-Id", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(header.Key, "User-Id", StringComparison.OrdinalIgnoreCase)) &&
                         !string.IsNullOrWhiteSpace(header.Value))
                {
                    headerUser = header.Value.Trim();
                }
            }
        }

        string? tenantId = FirstNonEmpty(envelope.ClaimTenantId, jwtTenant, envelope.TenantHeaderValue, headerTenant);
        string? userId = FirstNonEmpty(envelope.SubjectUserId, jwtUser, headerUser);
        return (tenantId, userId);
    }

    private static (string? TenantId, string? UserId) TryExtractJwtIdentityClaims(string bearerToken, IMLog? logger)
    {
        try
        {
            JwtSecurityTokenHandler handler = new();
            if (!handler.CanReadToken(bearerToken))
            {
                return (null, null);
            }

            JwtSecurityToken jwt = handler.ReadJwtToken(bearerToken);
            string? tenantId = null;
            string? userId = null;

            foreach (string claimName in JwtTenantClaimNames)
            {
                Claim? claim = jwt.Claims.FirstOrDefault(c =>
                    string.Equals(c.Type, claimName, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(c.Value));
                if (claim is not null)
                {
                    tenantId = claim.Value.Trim();
                    break;
                }
            }

            foreach (string claimName in JwtUserClaimNames)
            {
                Claim? claim = jwt.Claims.FirstOrDefault(c =>
                    string.Equals(c.Type, claimName, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(c.Value));
                if (claim is not null)
                {
                    userId = claim.Value.Trim();
                    break;
                }
            }

            return (tenantId, userId);
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Unable to decode JWT bearer token claims for identity labeling: {Message}",
                ex.Message);
            return (null, null);
        }
    }

    private sealed record EntityProtectedSnapshot(
        string CompositeIdentity,
        string EntityName,
        string PrimaryKey,
        string? TenantId,
        bool IsDeleted,
        string? CreatorUserId);
}
