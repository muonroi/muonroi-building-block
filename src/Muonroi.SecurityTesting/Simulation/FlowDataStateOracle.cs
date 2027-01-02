using System.Data;
using System.Data.Common;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Runtime;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Point-in-time database row snapshot captured for a single entity by <see cref="FlowDataStateOracle"/>.
/// </summary>
/// <param name="Found">Whether a matching row was found in the inspected database.</param>
/// <param name="ObservationSource">Observation source (<c>LocalDbSnapshot</c>, <c>PeerDbSnapshot</c>, or <c>Unobservable</c>).</param>
/// <param name="TableName">Database table name queried, if resolved.</param>
/// <param name="EntityTypeName">EF Core CLR entity type name matched, if resolved.</param>
/// <param name="KeyValue">Primary key value queried.</param>
/// <param name="ColumnValues">Normalized column-name to string-value map captured from the row.</param>
/// <param name="TableUniqueColumnNames">Optional set of column names whose value in this row appears in zero other observed rows of the same table (populated when <paramref name="TableRowCount"/> &gt;= 2).</param>
/// <param name="TableRowCount">Total number of rows observed in the same table during snapshot capture (<c>0</c> if not sampled).</param>
/// <param name="HasDbTenantScopePath">Whether the captured EF Core entity has a direct tenant discriminator column or a live-DB-verified required non-audit structural parent FK path to a tenant-scoped entity (defaults to <see langword="true"/> when not evaluated from an EF Core model).</param>
/// <param name="TenantScopeEvaluatedFromModel">Whether <paramref name="HasDbTenantScopePath"/> was evaluated directly from an EF Core <c>IEntityType</c> model.</param>
/// <param name="ResolvedParentTenantId">Optional stored tenant value read from a live parent row traversed via a required, non-audit structural foreign key.</param>
/// <param name="TenantOwnershipPath">Optional diagnostic path describing the live required structural FK chain resolved during snapshot capture.</param>
/// <param name="ResolvedParentRowValues">Optional column values of the immediate live required non-audit parent row when no hint-named tenant column existed on ancestors (enables value-first renamed parent tenant column matching).</param>
/// <param name="ResolvedParentFkPaths">Optional list of all traversed required non-audit outgoing parent FK paths sorted deterministically by <c>FkKey</c>.</param>
/// <param name="CandidateIncomingLinks">Optional list of candidate incoming link/join tables discovered via live database queries when the entity has no direct hint tenant column.</param>
/// <param name="ScannerWrittenColumns">Optional set of column/property names written by the scanner during request execution (excluded from non-hint direct tenant column value matching).</param>
/// <param name="IsolatedTenantDatabaseTenantId">Optional verified tenant identifier when the row lives exclusively in a Tier-3 physically isolated per-tenant database (absent from attacker tenant's distinct database).</param>
/// <param name="IsolatedTenantDatabaseName">Optional database name of the verified isolated per-tenant database.</param>
/// <param name="SchemaName">Optional relational database schema name of the captured table (used for V1b after-snapshot pinning).</param>
/// <param name="DatabaseIsolationKey">Optional physical database identity (<c>DataSource|Database</c>) of the captured row (used for V1b after-snapshot pinning).</param>
/// <param name="DbContextTypeName">Optional EF Core <see cref="DbContext"/> full type name used to capture the row (used for V1b after-snapshot pinning).</param>
/// <param name="ExplicitTenantScope">Optional explicit tenant scope identifier used to capture the row (used for V1b after-snapshot pinning).</param>
public sealed record FlowEntityRowSnapshot(
    bool Found,
    string ObservationSource,
    string? TableName,
    string? EntityTypeName,
    string? KeyValue,
    IReadOnlyDictionary<string, string?> ColumnValues,
    IReadOnlySet<string>? TableUniqueColumnNames = null,
    int TableRowCount = 0,
    bool HasDbTenantScopePath = true,
    bool TenantScopeEvaluatedFromModel = false,
    string? ResolvedParentTenantId = null,
    string? TenantOwnershipPath = null,
    IReadOnlyDictionary<string, string?>? ResolvedParentRowValues = null,
    IReadOnlyList<ResolvedParentFkPath>? ResolvedParentFkPaths = null,
    IReadOnlyList<CandidateIncomingLinkEvidence>? CandidateIncomingLinks = null,
    IReadOnlySet<string>? ScannerWrittenColumns = null,
    string? IsolatedTenantDatabaseTenantId = null,
    string? IsolatedTenantDatabaseName = null,
    string? SchemaName = null,
    string? DatabaseIsolationKey = null,
    string? DbContextTypeName = null,
    string? ExplicitTenantScope = null);

/// <summary>
/// Computed data-state delta comparing pre- and post-probe entity snapshots merged with cross-service peer SQL write telemetry.
/// </summary>
/// <param name="CanObserveDb">Whether database state could be observed directly or via peer SQL write telemetry.</param>
/// <param name="ObservationSource">Primary observation source (<c>LocalDbSnapshot</c>, <c>PeerDbSnapshot</c>, <c>PeerSqlTelemetry</c>, or <c>Unobservable</c>).</param>
/// <param name="RowChanged">Whether any non-audit column changed, a row was created, or a row was deleted.</param>
/// <param name="RowDeleted">Whether the row was hard-deleted or soft-deleted (<c>IsDeleted</c> transitioned to true).</param>
/// <param name="RowCreated">Whether the row transitioned from not found to found.</param>
/// <param name="ChangedColumns">Ordered list of column names whose values changed.</param>
/// <param name="PeerSqlWriteCount">Total substantive peer SQL <c>UPDATE</c>/<c>DELETE</c> write count observed across mesh calls.</param>
/// <param name="PeerSqlWriteTables">Distinct substantive tables mutated on peer services.</param>
/// <param name="PeerSqlMutationIds">Distinct entity identifiers referenced in peer SQL mutation statements.</param>
public sealed record FlowDataDelta(
    bool CanObserveDb,
    string ObservationSource,
    bool RowChanged,
    bool RowDeleted,
    bool RowCreated,
    IReadOnlyList<string> ChangedColumns,
    int PeerSqlWriteCount,
    IReadOnlyList<string> PeerSqlWriteTables,
    IReadOnlyList<string> PeerSqlMutationIds);

/// <summary>
/// Formal security invariant evaluation verdict returned by <see cref="FlowDataStateOracle"/> for Laws 1–4.
/// </summary>
/// <param name="LawId">Invariant identifier (<c>Law1</c>, <c>Law2</c>, <c>Law3</c>, or <c>Law4</c>).</param>
/// <param name="Verdict">Outcome verdict (<c>ConfirmedFail</c>, <c>SuspectedFail</c>, <c>Pass</c>, or <c>NotEvaluated</c>).</param>
/// <param name="RecommendedSeverity">Calibrated severity capped below <see cref="MSecuritySeverity.Critical"/> whenever database state is unobservable.</param>
/// <param name="Reason">Machine-readable verdict reason code.</param>
/// <param name="Evidence">Structured diagnostic evidence string suitable for audit findings and oracle logs.</param>
/// <param name="InferenceSource">Provenance source (<see cref="SecurityFlowInferenceSources.DeclaredRequirement"/>, <see cref="SecurityFlowInferenceSources.EfModelAndSql"/>, <see cref="SecurityFlowInferenceSources.ObservedRuntime"/>, or <see cref="SecurityFlowInferenceSources.Keyword"/>).</param>
public sealed record FlowLawEvaluationResult(
    string LawId,
    string Verdict,
    MSecuritySeverity RecommendedSeverity,
    string Reason,
    string Evidence,
    string InferenceSource = SecurityFlowInferenceSources.ObservedRuntime);

/// <summary>
/// Represents a response string value matched against a column on a victim-tenant database row
/// with zero non-victim rows containing that value in the same column across the full table.
/// </summary>
/// <param name="Value">Matched trimmed string value observed in the attacker response.</param>
/// <param name="ColumnName">Database column or entity property name where the victim-tenant value was matched.</param>
public sealed record VictimTenantStringMatch(string Value, string ColumnName);

/// <summary>
/// Data-driven state-snapshot oracle implementing the four formal security invariant laws (<c>R10</c>)
/// and shared authentication/ownership denial classifiers (<c>S2</c>) for both OSS and Enterprise simulation engines.
/// </summary>
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0001",
    Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0003",
    Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public static class FlowDataStateOracle
{
    private const int MaxTableUniquenessSampleRows = 200;

    private static readonly IReadOnlyDictionary<string, string?> EmptyColumns =
        new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] ExplicitAuthOrOwnershipDenialPhrases =
    [
        "cannot manage this",
        "does not belong to you",
        "cannot edit data that does not belong",
        "not allowed to",
        "do not have permission",
        "don't have permission",
        "permission denied",
        "access denied",
        "forbidden",
        "unauthorized",
        "not authorized",
        "insufficient permission",
        "insufficient role",
        "lack permission",
        "không có quyền",
        "không thuộc quyền",
        "không được phép"
    ];

    private static readonly HashSet<string> SuccessEnvelopeFlagKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "isSuccess",
        "isOK",
        "isOk",
        "succeeded",
        "success",
        "ok"
    };

    private static readonly HashSet<string> DiagnosticErrorFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "message",
        "errorMessage",
        "errorMessages",
        "error",
        "errors",
        "detail",
        "errorCode",
        "reason"
    };

    private static readonly Regex TruncatedSuccessEnvelopeFlagRegex = new(
        @"""(?:isSuccess|isOK|isOk|success|succeeded|ok)""\s*:\s*true\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] EntityNotFoundMarkers =
    [
        "not found",
        "does not exist",
        "dose not exist",
        "usernotfound",
        "role not found",
        "feature not found",
        "không tồn tại",
        "no such"
    ];

    private static readonly string[] ZeroEffectTextMarkers =
    [
        "no active sessions found",
        "0 rows affected",
        "nothing to update"
    ];

    private static readonly HashSet<string> ZeroEffectCounterKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "revokedSessions",
        "affectedRows",
        "deletedCount",
        "updatedCount",
        "modifiedCount",
        "processedCount",
        "successCount"
    };

    private static readonly string[] WrapperKeys =
    [
        "data",
        "result",
        "value",
        "payload",
        "item",
        "entity"
    ];

    private static readonly HashSet<string> AuditTimestampColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "LastModificationTime",
        "LastModificationTimeTs",
        "LastModifiedAt",
        "LastModifiedDate",
        "UpdatedAt",
        "UpdatedDate",
        "UpdatedOn",
        "ModifiedAt",
        "ModifiedDate",
        "ModifiedOn",
        "RowVersion",
        "ConcurrencyStamp"
    };

    private static readonly HashSet<string> ExtendedAuditColumnNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CreatedAt",
        "CreatedDate",
        "CreatedOn",
        "CreationTime",
        "CreationTimeTs",
        "CreatorId",
        "CreatedBy",
        "CreatedByUserId",
        "CreatorUserId",
        "DeletedAt",
        "DeletedDate",
        "DeletedOn",
        "DeletionTime",
        "DeletionTimeTs",
        "DeleterId",
        "DeletedBy",
        "LastModifierId",
        "LastModifierUserId",
        "LastModificationUserId",
        "UpdatedBy",
        "ModifiedBy",
        "CorrelationId",
        "TraceId",
        "RequestId"
    };

    private static readonly HashSet<string> SoftDeleteColumnNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "IsDeleted",
        "Deleted",
        "IsArchived"
    };

    private static readonly HashSet<string> PaginatedCollectionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "items",
        "records",
        "list",
        "results",
        "rows",
        "data",
        "roles",
        "permissions",
        "features",
        "sessions"
    };

    private static readonly HashSet<string> PaginationMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "pageIndex",
        "pageNumber",
        "pageSize",
        "page",
        "totalCount",
        "total",
        "totalItems",
        "totalRecords",
        "totalPages",
        "hasNextPage",
        "hasPreviousPage",
        "count"
    };

    private static readonly HashSet<string> GenericMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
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
        "traceId",
        "correlationId",
        "requestId",
        "timestamp",
        "timestampUtc"
    };

    private static IReadOnlySet<string> TenantIdentityFieldNames => CrossTenantOwnershipResolver.TenantColumnNameHints;

    private static IReadOnlySet<string> OwnerUserIdentityFieldNames => CrossTenantOwnershipResolver.OwnerUserColumnNameHints;

    private static IReadOnlySet<string> PrimaryIdFieldNames => CrossTenantOwnershipResolver.PrimaryIdColumnNameHints;

    private static readonly object DbContextCacheLock = new();
    private static int _cachedAssemblyCount = -1;
    private static IReadOnlyList<Type> _cachedDbContextTypes = [];

    /// <summary>
    /// Determines whether an HTTP status code represents a transient infrastructure, timeout, or rate-limit
    /// rejection (<c>408</c>, <c>429</c>, <c>502</c>, <c>503</c>, <c>504</c>, or <c>0</c>) that must never
    /// be interpreted as a security <c>Pass</c>.
    /// </summary>
    /// <param name="statusCode">Observed HTTP status code (or <c>0</c> for transport timeouts).</param>
    /// <returns><see langword="true"/> when the status code is a transient rejection; otherwise <see langword="false"/>.</returns>
    public static bool IsTransientRejectionStatus(int statusCode)
        => statusCode is StatusCodes.Status408RequestTimeout
            or StatusCodes.Status429TooManyRequests
            or StatusCodes.Status502BadGateway
            or StatusCodes.Status503ServiceUnavailable
            or StatusCodes.Status504GatewayTimeout
            or 0;

    /// <summary>
    /// Classifies whether an HTTP response represents an explicit authentication, authorization, or ownership rejection
    /// along with its provenance (<see cref="SecurityFlowInferenceSources.ObservedRuntime"/> for HTTP 401/403, or
    /// <see cref="SecurityFlowInferenceSources.Keyword"/> when inferred solely from denial phrases on other status codes).
    /// </summary>
    /// <param name="statusCode">Observed HTTP status code.</param>
    /// <param name="responseBody">Optional HTTP response payload.</param>
    /// <returns>A tuple of whether the response is an auth/ownership rejection and the corresponding inference source.</returns>
    public static (bool IsAuthRejection, string InferenceSource) ClassifyAuthRejection(int statusCode, string? responseBody)
    {
        if (statusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
        {
            return (true, SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (ContainsExplicitAuthOrOwnershipDenial(responseBody))
        {
            return (true, SecurityFlowInferenceSources.Keyword);
        }

        return (false, SecurityFlowInferenceSources.ObservedRuntime);
    }

    /// <summary>
    /// Determines whether an HTTP response represents an explicit authentication, authorization, or ownership rejection
    /// (HTTP 401/403 status code or explicit auth/ownership denial phrase in an error payload).
    /// </summary>
    public static bool IsHttpAuthRejection(int statusCode, string? responseBody)
        => ClassifyAuthRejection(statusCode, responseBody).IsAuthRejection;

    /// <summary>
    /// Detects explicit authentication, authorization, or ownership denial phrases in an error response body
    /// without scanning domain data fields inside successful JSON payloads.
    /// </summary>
    public static bool ContainsExplicitAuthOrOwnershipDenial(string? responseBody)
        => ContainsMarkerInResponse(responseBody, ExplicitAuthOrOwnershipDenialPhrases);

    /// <summary>
    /// Detects entity-not-found markers in an error response body (including common spelling variants and localized phrases)
    /// without scanning domain data fields inside successful JSON payloads.
    /// </summary>
    public static bool ContainsEntityNotFoundMarker(string? responseBody)
        => ContainsMarkerInResponse(responseBody, EntityNotFoundMarkers);

    /// <summary>
    /// Detects zero-effect mutation indicators in JSON payloads (root or nested <c>data</c>/<c>result</c> wrapper)
    /// or plain-text response messages.
    /// </summary>
    public static bool HasZeroEffectResponseCounter(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        foreach (string marker in ZeroEffectTextMarkers)
        {
            if (responseBody.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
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

            bool foundZero = false;
            bool foundPositive = false;
            InspectZeroEffectCounters(doc.RootElement, depth: 0, ref foundZero, ref foundPositive);
            return foundZero && !foundPositive;
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[FlowDataStateOracle] Skipping non-JSON or truncated payload while inspecting zero-effect counters: {Message}",
                ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Captures a read-only database row snapshot for <paramref name="entityId"/> across local <see cref="DbContext"/>
    /// registrations and active <see cref="SecurityMeshHost.PeerServiceProviders"/>.
    /// </summary>
    /// <param name="hostServices">Host service provider used to resolve local and peer <see cref="DbContext"/> registrations.</param>
    /// <param name="entityId">Primary key value to look up.</param>
    /// <param name="resourceFamilyHint">Optional resource family hint used to narrow candidate tables.</param>
    /// <param name="logger">Optional logger for diagnostic telemetry.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="observedSqlTables">Optional SQL table names observed during live request execution.</param>
    /// <param name="explicitTableMappings">Optional explicit resource-family-to-table mappings.</param>
    /// <param name="includeTableUniqueness">When <see langword="true"/> (default), samples the table to compute per-column uniqueness; set <see langword="false"/> for fast primary-key row lookups.</param>
    /// <param name="explicitTenantId">Optional explicit tenant identifier passed to the ambient tenant scope bootstrapper (for Tier-3 database-per-tenant lookups).</param>
    /// <param name="pinToSnapshot">Optional prior snapshot whose exact table, schema, entity type, database, and tenant scope must be re-queried for before/after comparisons without re-searching unrelated tables.</param>
    /// <returns>The captured <see cref="FlowEntityRowSnapshot"/>.</returns>
    public static async Task<FlowEntityRowSnapshot> CaptureEntityRowSnapshotAsync(
        IServiceProvider hostServices,
        string? entityId,
        string? resourceFamilyHint,
        ILogger? logger = null,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? observedSqlTables = null,
        IReadOnlyDictionary<string, string>? explicitTableMappings = null,
        bool includeTableUniqueness = true,
        string? explicitTenantId = null,
        FlowEntityRowSnapshot? pinToSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(hostServices);

        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        string? effectiveId = !string.IsNullOrWhiteSpace(entityId)
            ? entityId.Trim()
            : pinToSnapshot?.KeyValue?.Trim();
        if (string.IsNullOrWhiteSpace(effectiveId))
        {
            return CreateUnobservableSnapshot(entityId);
        }

        string trimmedId = effectiveId;
        FlowEntityRowSnapshot? effectivePin = pinToSnapshot is { Found: true } ? pinToSnapshot : null;
        string? effectiveTenant = explicitTenantId ?? effectivePin?.ExplicitTenantScope;
        FlowEntityRowSnapshot? bestObservableMiss = null;

        bool probeLocal = effectivePin is null
            || !string.Equals(effectivePin.ObservationSource, "PeerDbSnapshot", StringComparison.OrdinalIgnoreCase);
        bool probePeers = effectivePin is null
            || !string.Equals(effectivePin.ObservationSource, "LocalDbSnapshot", StringComparison.OrdinalIgnoreCase);

        // 1. Inspect local host DbContexts first (unless pinned specifically to a peer snapshot).
        if (probeLocal)
        {
            FlowEntityRowSnapshot localResult = await CaptureFromServiceProviderAsync(
                    hostServices,
                    trimmedId,
                    resourceFamilyHint,
                    observationSource: "LocalDbSnapshot",
                    effectiveLogger,
                    observedSqlTables,
                    explicitTableMappings,
                    includeTableUniqueness,
                    cancellationToken,
                    effectiveTenant,
                    effectivePin)
                .ConfigureAwait(false);

            if (localResult.Found)
            {
                return localResult;
            }

            if (!string.Equals(localResult.ObservationSource, "Unobservable", StringComparison.OrdinalIgnoreCase))
            {
                bestObservableMiss = localResult;
            }
        }

        // 2. Inspect peer host DbContexts registered in an active SecurityMeshHost (unless pinned to local).
        if (probePeers)
        {
            SecurityMeshHost? meshHost = null;
            try
            {
                meshHost = hostServices.GetService<SecurityMeshHost>();
            }
            catch (Exception ex)
            {
                effectiveLogger.LogDebug(
                    ex,
                    "[FlowDataStateOracle] Unable to resolve SecurityMeshHost while capturing entity row snapshot for '{EntityId}': {Message}",
                    trimmedId,
                    ex.Message);
            }

            if (meshHost is not null)
            {
                foreach ((string peerName, IServiceProvider peerProvider) in meshHost.PeerServiceProviders)
                {
                    if (ReferenceEquals(peerProvider, hostServices))
                    {
                        continue;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    FlowEntityRowSnapshot peerResult = await CaptureFromServiceProviderAsync(
                            peerProvider,
                            trimmedId,
                            resourceFamilyHint,
                            observationSource: "PeerDbSnapshot",
                            effectiveLogger,
                            observedSqlTables,
                            explicitTableMappings,
                            includeTableUniqueness,
                            cancellationToken,
                            effectiveTenant,
                            effectivePin)
                        .ConfigureAwait(false);

                    if (peerResult.Found)
                    {
                        return peerResult;
                    }

                    if (bestObservableMiss is null
                        && !string.Equals(peerResult.ObservationSource, "Unobservable", StringComparison.OrdinalIgnoreCase))
                    {
                        effectiveLogger.LogDebug(
                            "[FlowDataStateOracle] Peer '{PeerName}' table '{TableName}' was observable for '{EntityId}' with no matching row.",
                            peerName,
                            peerResult.TableName,
                            trimmedId);
                        bestObservableMiss = peerResult;
                    }
                }
            }
        }

        return bestObservableMiss ?? CreateUnobservableSnapshot(trimmedId);
    }

    /// <summary>
    /// Captures fast primary-key database row snapshots (<c>includeTableUniqueness: false</c>) for each unique
    /// primary entity identifier returned anywhere in a JSON response (all arrays and nested objects) so
    /// <see cref="EvaluateLaw2UnauthorizedDisclosure"/> can positively verify per-element ownership directly
    /// against database state across local and peer databases.
    /// </summary>
    /// <param name="hostServices">Host service provider used to resolve local and peer <see cref="DbContext"/> registrations.</param>
    /// <param name="responseBody">Raw HTTP JSON response body returned by the endpoint.</param>
    /// <param name="resourceFamilyHint">Optional resource family hint used to narrow candidate EF Core tables.</param>
    /// <param name="callerTenantId">Caller tenant identifier probed first when verifying returned collection elements on Tier-3 database-per-tenant services (pass <see langword="null"/> only when the caller has no tenant scope).</param>
    /// <param name="ownerSnapshot">Optional victim row snapshot whose resolved table name and key are reused when available.</param>
    /// <param name="targetEntityId">Optional target victim entity identifier used for primary key column resolution and snapshot reuse.</param>
    /// <param name="logger">Optional logger for diagnostic telemetry.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="observedSqlTables">Optional SQL table names observed during live request execution.</param>
    /// <param name="explicitTableMappings">Optional explicit resource-family-to-table mappings.</param>
    /// <param name="maxElementLookups">Maximum number of distinct element IDs to query in the database (default <c>50</c>).</param>
    /// <returns>A case-insensitive dictionary mapping returned entity identifiers to their found <see cref="FlowEntityRowSnapshot"/> rows.</returns>
    public static async Task<IReadOnlyDictionary<string, FlowEntityRowSnapshot>> CaptureReturnedCollectionElementSnapshotsAsync(
        IServiceProvider hostServices,
        string? responseBody,
        string? resourceFamilyHint,
        string? callerTenantId,
        FlowEntityRowSnapshot? ownerSnapshot = null,
        string? targetEntityId = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? observedSqlTables = null,
        IReadOnlyDictionary<string, string>? explicitTableMappings = null,
        int maxElementLookups = 50)
    {
        ArgumentNullException.ThrowIfNull(hostServices);

        Dictionary<string, FlowEntityRowSnapshot> snapshots = new(StringComparer.OrdinalIgnoreCase);
        if (maxElementLookups <= 0 || string.IsNullOrWhiteSpace(responseBody))
        {
            return snapshots;
        }

        string trimmed = responseBody.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return snapshots;
        }

        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        string? snapshotPkColumnName = ResolveSnapshotPrimaryKeyColumnName(ownerSnapshot, targetEntityId);
        List<(int ElementIndex, string ElementId, JsonElement Element, bool IsNested, string? SourcePropertyName, bool IsFromSecondaryArray)> lookupTargets = [];

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement? unwrapped = ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement);
            if (!unwrapped.HasValue)
            {
                return snapshots;
            }

            CollectedPayloadElements collected = CollectVerifiablePayloadElements(unwrapped.Value, snapshotPkColumnName);
            if (collected.Elements.Count == 0)
            {
                return snapshots;
            }

            HashSet<string> seenGuidIds = new(StringComparer.OrdinalIgnoreCase);
            int countedLookups = 0;

            for (int elemIdx = 0; elemIdx < collected.Elements.Count; elemIdx++)
            {
                VerifiablePayloadElement verifiable = collected.Elements[elemIdx];
                foreach (string extractedId in verifiable.ExtractedIds)
                {
                    bool isGuid = IsGuidIdentifier(extractedId);
                    if (isGuid)
                    {
                        if (!seenGuidIds.Add(extractedId))
                        {
                            continue;
                        }
                    }

                    if (countedLookups >= maxElementLookups)
                    {
                        break;
                    }

                    countedLookups++;
                    lookupTargets.Add((
                        elemIdx,
                        extractedId,
                        verifiable.Element.Clone(),
                        verifiable.IsNested,
                        verifiable.SourcePropertyName,
                        verifiable.IsFromSecondaryArray));
                }

                if (countedLookups >= maxElementLookups)
                {
                    break;
                }
            }
        }
        catch (JsonException ex)
        {
            effectiveLogger.LogDebug(
                ex,
                "[FlowDataStateOracle] Skipping returned collection snapshot capture due to non-JSON or malformed payload: {Message}",
                ex.Message);
            return snapshots;
        }

        if (lookupTargets.Count == 0)
        {
            return snapshots;
        }

        HashSet<string> effectiveObservedSqlTables = new(StringComparer.OrdinalIgnoreCase);
        if (ownerSnapshot is { Found: true } && !string.IsNullOrWhiteSpace(ownerSnapshot.TableName))
        {
            effectiveObservedSqlTables.Add(ownerSnapshot.TableName.Trim());
        }

        if (observedSqlTables is { Count: > 0 })
        {
            foreach (string table in observedSqlTables)
            {
                if (!string.IsNullOrWhiteSpace(table))
                {
                    effectiveObservedSqlTables.Add(table.Trim());
                }
            }
        }

        IReadOnlyCollection<string>? observedTablesArg = effectiveObservedSqlTables.Count > 0
            ? effectiveObservedSqlTables
            : null;
        string? trimmedTargetId = string.IsNullOrWhiteSpace(targetEntityId) ? null : targetEntityId.Trim();
        string? trimmedOwnerKey = ownerSnapshot is { Found: true } && !string.IsNullOrWhiteSpace(ownerSnapshot.KeyValue)
            ? ownerSnapshot.KeyValue.Trim()
            : null;

        foreach ((int elemIdx, string elementId, JsonElement element, bool isNested, string? sourcePropertyName, bool isFromSecondaryArray) in lookupTargets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool isGuidId = IsGuidIdentifier(elementId);
            if (isGuidId)
            {
                // U2 Tier-3 DB-per-tenant safety: when verifying rows returned to a cross-tenant caller
                // (callerTenantId != null), probe the caller's own tenant DB scope FIRST. If the row exists
                // in the caller's physically isolated database (even if an earlier Body-ID create test reused
                // the victim's PK in the caller's separate database), return the caller's row rather than
                // misattributing it to the victim's database!
                if (!string.IsNullOrWhiteSpace(callerTenantId))
                {
                    FlowEntityRowSnapshot callerScopedSnap = await CaptureEntityRowSnapshotAsync(
                            hostServices,
                            elementId,
                            resourceFamilyHint,
                            effectiveLogger,
                            cancellationToken,
                            observedSqlTables: observedTablesArg,
                            explicitTableMappings: explicitTableMappings,
                            includeTableUniqueness: false,
                            explicitTenantId: callerTenantId)
                        .ConfigureAwait(false);
                    if (callerScopedSnap.Found)
                    {
                        snapshots[elementId] = callerScopedSnap;
                        continue;
                    }
                }

                if (ownerSnapshot is { Found: true }
                    && ((!string.IsNullOrWhiteSpace(trimmedTargetId)
                            && string.Equals(elementId, trimmedTargetId, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(trimmedOwnerKey)
                            && string.Equals(elementId, trimmedOwnerKey, StringComparison.OrdinalIgnoreCase))))
                {
                    snapshots[elementId] = ownerSnapshot;
                    continue;
                }

                FlowEntityRowSnapshot rowSnapshot = await CaptureEntityRowSnapshotAsync(
                        hostServices,
                        elementId,
                        resourceFamilyHint,
                        effectiveLogger,
                        cancellationToken,
                        observedSqlTables: observedTablesArg,
                        explicitTableMappings: explicitTableMappings,
                        includeTableUniqueness: false)
                    .ConfigureAwait(false);

                if (!rowSnapshot.Found
                    && (isNested || isFromSecondaryArray)
                    && !string.IsNullOrWhiteSpace(sourcePropertyName))
                {
                    rowSnapshot = await CaptureEntityRowSnapshotAsync(
                            hostServices,
                            elementId,
                            sourcePropertyName,
                            effectiveLogger,
                            cancellationToken,
                            observedSqlTables: null,
                            explicitTableMappings: null,
                            includeTableUniqueness: false)
                        .ConfigureAwait(false);
                }

                if (!rowSnapshot.Found)
                {
                    rowSnapshot = await CaptureEntityRowSnapshotAsync(
                            hostServices,
                            elementId,
                            resourceFamilyHint: null,
                            effectiveLogger,
                            cancellationToken,
                            observedSqlTables: observedTablesArg,
                            explicitTableMappings: null,
                            includeTableUniqueness: false)
                        .ConfigureAwait(false);
                }

                if (rowSnapshot.Found)
                {
                    snapshots[elementId] = rowSnapshot;
                }

                continue;
            }

            // C1 + V2: Non-GUID identifier (for example int/bigint): probe caller's tenant DB FIRST on Tier-3
            // database-per-tenant services, and require direct non-ID property corroboration across EF tables.
            FlowEntityRowSnapshot? matchedNonGuid = null;
            string? preferredHint = (isNested || isFromSecondaryArray) && !string.IsNullOrWhiteSpace(sourcePropertyName)
                ? sourcePropertyName
                : resourceFamilyHint;
            string? secondaryHint = (isNested || isFromSecondaryArray) && !string.IsNullOrWhiteSpace(sourcePropertyName)
                ? resourceFamilyHint
                : sourcePropertyName;

            if (!string.IsNullOrWhiteSpace(callerTenantId))
            {
                FlowEntityRowSnapshot callerNonGuidSnapshot = await CaptureMatchingNonGuidRowSnapshotAsync(
                        hostServices,
                        elementId,
                        element,
                        preferredHint,
                        secondaryHint,
                        observedTablesArg,
                        explicitTableMappings,
                        effectiveLogger,
                        cancellationToken,
                        explicitTenantId: callerTenantId)
                    .ConfigureAwait(false);
                if (callerNonGuidSnapshot.Found)
                {
                    matchedNonGuid = callerNonGuidSnapshot;
                }
            }

            if (matchedNonGuid is null
                && ownerSnapshot is { Found: true }
                && ((!string.IsNullOrWhiteSpace(trimmedTargetId)
                        && string.Equals(elementId, trimmedTargetId, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(trimmedOwnerKey)
                        && string.Equals(elementId, trimmedOwnerKey, StringComparison.OrdinalIgnoreCase)))
                && ElementCorroboratesSnapshotRow(element, ownerSnapshot, snapshotPkColumnName))
            {
                matchedNonGuid = ownerSnapshot;
            }
            else if (matchedNonGuid is null)
            {
                FlowEntityRowSnapshot nonGuidSnapshot = await CaptureMatchingNonGuidRowSnapshotAsync(
                        hostServices,
                        elementId,
                        element,
                        preferredHint,
                        secondaryHint,
                        observedTablesArg,
                        explicitTableMappings,
                        effectiveLogger,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (nonGuidSnapshot.Found)
                {
                    matchedNonGuid = nonGuidSnapshot;
                }
            }

            if (matchedNonGuid is { Found: true })
            {
                snapshots[BuildElementScopedSnapshotKey(elemIdx, elementId)] = matchedNonGuid;
                if (!snapshots.ContainsKey(elementId) || (!isNested && !isFromSecondaryArray))
                {
                    snapshots[elementId] = matchedNonGuid;
                }
            }
        }

        return snapshots;
    }

    /// <summary>
    /// Samples up to 200 rows from the database table represented by <paramref name="ownerSnapshot"/> and returns
    /// all trimmed non-identity, non-audit string column values (length &gt;= 6, non-numeric, non-boolean) that appear
    /// exclusively in rows belonging to <paramref name="victimStoredTenant"/> and in zero rows belonging to any other tenant.
    /// </summary>
    /// <param name="hostServices">Host service provider used to resolve local and peer <see cref="DbContext"/> registrations.</param>
    /// <param name="ownerSnapshot">Found database row snapshot identifying the target table and tenant column.</param>
    /// <param name="victimStoredTenant">Stored tenant column value for the victim tenant.</param>
    /// <param name="attackerStoredTenant">Optional stored tenant column value for the attacker tenant (must differ from <paramref name="victimStoredTenant"/> when non-empty).</param>
    /// <param name="logger">Optional structured logger for diagnostic telemetry.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A case-insensitive set of string values exclusive to the victim tenant's rows in the sampled table.</returns>
    public static async Task<IReadOnlySet<string>> CaptureVictimTenantExclusiveStringValuesAsync(
        IServiceProvider hostServices,
        FlowEntityRowSnapshot? ownerSnapshot,
        string? victimStoredTenant,
        string? attackerStoredTenant,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hostServices);

        HashSet<string> empty = new(StringComparer.OrdinalIgnoreCase);
        if (ownerSnapshot is not { Found: true } || string.IsNullOrWhiteSpace(victimStoredTenant))
        {
            return empty;
        }

        string trimmedVictimTenant = victimStoredTenant.Trim();
        string? trimmedAttackerTenant = string.IsNullOrWhiteSpace(attackerStoredTenant) ? null : attackerStoredTenant.Trim();
        if (!string.IsNullOrWhiteSpace(trimmedAttackerTenant)
            && string.Equals(trimmedVictimTenant, trimmedAttackerTenant, StringComparison.OrdinalIgnoreCase))
        {
            return empty;
        }

        string? snapshotPkColumnName = ResolveSnapshotPrimaryKeyColumnName(ownerSnapshot, ownerSnapshot.KeyValue);
        string? tableTenantColumnName = ResolveSnapshotTenantColumnName(
            ownerSnapshot,
            snapshotPkColumnName,
            trimmedVictimTenant,
            victimUserId: null);
        if (string.IsNullOrWhiteSpace(tableTenantColumnName))
        {
            return empty;
        }

        string? tableOwnerColumnName = ResolveSnapshotOwnerColumnName(
            ownerSnapshot,
            snapshotPkColumnName,
            tableTenantColumnName,
            victimUserId: null,
            victimTenantId: trimmedVictimTenant);

        ILogger effectiveLogger = logger ?? NullLogger.Instance;

        List<IServiceProvider> providers = [hostServices];
        try
        {
            SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
            if (meshHost is not null)
            {
                foreach ((_, IServiceProvider peerProvider) in meshHost.PeerServiceProviders)
                {
                    if (!ReferenceEquals(peerProvider, hostServices))
                    {
                        providers.Add(peerProvider);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            effectiveLogger.LogDebug(
                ex,
                "[FlowDataStateOracle] Unable to resolve SecurityMeshHost while capturing victim-tenant exclusive strings for table '{Table}': {Message}",
                ownerSnapshot.TableName,
                ex.Message);
        }

        string? targetTableNorm = NormalizeEntityToken(ownerSnapshot.TableName);
        string? targetEntityName = string.IsNullOrWhiteSpace(ownerSnapshot.EntityTypeName)
            ? null
            : ownerSnapshot.EntityTypeName.Trim();

        foreach (IServiceProvider provider in providers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            IServiceScopeFactory? scopeFactory = provider.GetService<IServiceScopeFactory>();
            if (scopeFactory is null)
            {
                continue;
            }

            using IServiceScope scope = scopeFactory.CreateScope();
            using IDisposable? tenantScope = ApplyAmbientTenantScope(scope.ServiceProvider, logger: effectiveLogger);
            List<DbContext> contexts = ResolveActiveDbContexts(scope.ServiceProvider, effectiveLogger);
            if (contexts.Count == 0)
            {
                continue;
            }

            (DbContext Context, IEntityType EntityType, int Score)? bestMatch = null;
            foreach (DbContext dbContext in contexts)
            {
                IEnumerable<IEntityType> entityTypes;
                try
                {
                    entityTypes = dbContext.Model.GetEntityTypes();
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogDebug(
                        ex,
                        "[FlowDataStateOracle] Unable to read EF model from '{DbContextType}' during victim-tenant exclusive string capture: {Message}",
                        dbContext.GetType().FullName,
                        ex.Message);
                    continue;
                }

                foreach (IEntityType et in entityTypes)
                {
                    int score = 0;
                    string? etTableNorm = NormalizeEntityToken(et.GetTableName());
                    if (!string.IsNullOrWhiteSpace(targetTableNorm)
                        && !string.IsNullOrWhiteSpace(etTableNorm)
                        && string.Equals(etTableNorm, targetTableNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        score += 2;
                    }

                    if (!string.IsNullOrWhiteSpace(targetEntityName)
                        && string.Equals(et.ClrType.Name, targetEntityName, StringComparison.OrdinalIgnoreCase))
                    {
                        score += 1;
                    }

                    if (score > 0 && (bestMatch is null || score > bestMatch.Value.Score))
                    {
                        bestMatch = (dbContext, et, score);
                    }
                }
            }

            if (bestMatch is null)
            {
                continue;
            }

            IReadOnlySet<string>? captured = await SampleVictimTenantExclusiveStringsFromEntityAsync(
                    bestMatch.Value.Context,
                    bestMatch.Value.EntityType,
                    snapshotPkColumnName,
                    tableTenantColumnName,
                    tableOwnerColumnName,
                    trimmedVictimTenant,
                    effectiveLogger,
                    cancellationToken)
                .ConfigureAwait(false);

            if (captured is not null)
            {
                return captured;
            }
        }

        return empty;
    }

    /// <summary>
    /// Directly queries the database table represented by <paramref name="ownerSnapshot"/> to find response string
    /// scalars that appear in at least one row belonging to <paramref name="victimStoredTenant"/> and in zero
    /// non-victim rows across the entire table (with no row-sampling cap).
    /// </summary>
    /// <param name="hostServices">Host service provider used to resolve local and peer <see cref="DbContext"/> registrations.</param>
    /// <param name="ownerSnapshot">Found database row snapshot identifying the target table and tenant column.</param>
    /// <param name="victimStoredTenant">Stored tenant column value for the victim tenant.</param>
    /// <param name="attackerStoredTenant">Optional stored tenant column value for the attacker tenant (must differ from <paramref name="victimStoredTenant"/> when non-empty).</param>
    /// <param name="attackerResponseBody">Raw HTTP JSON response body returned to the attacker.</param>
    /// <param name="excludedValues">Optional set of attacker-known or echoed string values to exclude from candidate queries.</param>
    /// <param name="logger">Optional structured logger for diagnostic telemetry.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An ordered list of <see cref="VictimTenantStringMatch"/> entries exclusive to victim-tenant rows.</returns>
    public static async Task<IReadOnlyList<VictimTenantStringMatch>> FindVictimTenantExclusiveStringMatchesAsync(
        IServiceProvider hostServices,
        FlowEntityRowSnapshot? ownerSnapshot,
        string? victimStoredTenant,
        string? attackerStoredTenant,
        string? attackerResponseBody,
        IReadOnlySet<string>? excludedValues = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hostServices);

        if (ownerSnapshot is not { Found: true }
            || string.IsNullOrWhiteSpace(victimStoredTenant)
            || string.IsNullOrWhiteSpace(attackerResponseBody))
        {
            return [];
        }

        string trimmedVictimTenant = victimStoredTenant.Trim();
        string? trimmedAttackerTenant = string.IsNullOrWhiteSpace(attackerStoredTenant) ? null : attackerStoredTenant.Trim();
        if (!string.IsNullOrWhiteSpace(trimmedAttackerTenant)
            && string.Equals(trimmedVictimTenant, trimmedAttackerTenant, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        string trimmedBody = attackerResponseBody.Trim();
        if (!trimmedBody.StartsWith('{') && !trimmedBody.StartsWith('['))
        {
            return [];
        }

        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        HashSet<string> candidateStrings = new(StringComparer.OrdinalIgnoreCase);
        const int maxCandidateStrings = 250;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmedBody);
            JsonElement? unwrapped = ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement);
            if (!unwrapped.HasValue)
            {
                return [];
            }

            HashSet<string> rawResponseStrings = new(StringComparer.OrdinalIgnoreCase);
            CollectAllResponseStrings(unwrapped.Value, rawResponseStrings, depth: 0);

            foreach (string candidate in rawResponseStrings)
            {
                if (candidateStrings.Count >= maxCandidateStrings)
                {
                    break;
                }

                if (candidate.Length < 6
                    || !IsEligibleVictimExclusiveStringValue(candidate)
                    || (excludedValues is not null && excludedValues.Contains(candidate)))
                {
                    continue;
                }

                candidateStrings.Add(candidate);
            }
        }
        catch (JsonException ex)
        {
            effectiveLogger.LogDebug(
                ex,
                "[FlowDataStateOracle] Skipping victim-tenant string match lookup due to non-JSON or malformed payload: {Message}",
                ex.Message);
            return [];
        }

        if (candidateStrings.Count == 0)
        {
            return [];
        }

        string? snapshotPkColumnName = ResolveSnapshotPrimaryKeyColumnName(ownerSnapshot, ownerSnapshot.KeyValue);
        string? tableTenantColumnName = ResolveSnapshotTenantColumnName(
            ownerSnapshot,
            snapshotPkColumnName,
            trimmedVictimTenant,
            victimUserId: null);
        if (string.IsNullOrWhiteSpace(tableTenantColumnName))
        {
            return [];
        }

        string? tableOwnerColumnName = ResolveSnapshotOwnerColumnName(
            ownerSnapshot,
            snapshotPkColumnName,
            tableTenantColumnName,
            victimUserId: null,
            victimTenantId: trimmedVictimTenant);

        List<IServiceProvider> providers = [hostServices];
        try
        {
            SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
            if (meshHost is not null)
            {
                foreach ((_, IServiceProvider peerProvider) in meshHost.PeerServiceProviders)
                {
                    if (!ReferenceEquals(peerProvider, hostServices))
                    {
                        providers.Add(peerProvider);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            effectiveLogger.LogDebug(
                ex,
                "[FlowDataStateOracle] Unable to resolve SecurityMeshHost while finding victim-tenant string matches for table '{Table}': {Message}",
                ownerSnapshot.TableName,
                ex.Message);
        }

        string? targetTableNorm = NormalizeEntityToken(ownerSnapshot.TableName);
        string? targetEntityName = string.IsNullOrWhiteSpace(ownerSnapshot.EntityTypeName)
            ? null
            : ownerSnapshot.EntityTypeName.Trim();

        foreach (IServiceProvider provider in providers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            IServiceScopeFactory? scopeFactory = provider.GetService<IServiceScopeFactory>();
            if (scopeFactory is null)
            {
                continue;
            }

            using IServiceScope scope = scopeFactory.CreateScope();
            using IDisposable? tenantScope = ApplyAmbientTenantScope(scope.ServiceProvider, logger: effectiveLogger);
            List<DbContext> contexts = ResolveActiveDbContexts(scope.ServiceProvider, effectiveLogger);
            if (contexts.Count == 0)
            {
                continue;
            }

            (DbContext Context, IEntityType EntityType, int Score)? bestMatch = null;
            foreach (DbContext dbContext in contexts)
            {
                IEnumerable<IEntityType> entityTypes;
                try
                {
                    entityTypes = dbContext.Model.GetEntityTypes();
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogDebug(
                        ex,
                        "[FlowDataStateOracle] Unable to read EF model from '{DbContextType}' during victim-tenant string match lookup: {Message}",
                        dbContext.GetType().FullName,
                        ex.Message);
                    continue;
                }

                foreach (IEntityType et in entityTypes)
                {
                    int score = 0;
                    string? etTableNorm = NormalizeEntityToken(et.GetTableName());
                    if (!string.IsNullOrWhiteSpace(targetTableNorm)
                        && !string.IsNullOrWhiteSpace(etTableNorm)
                        && string.Equals(etTableNorm, targetTableNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        score += 2;
                    }

                    if (!string.IsNullOrWhiteSpace(targetEntityName)
                        && string.Equals(et.ClrType.Name, targetEntityName, StringComparison.OrdinalIgnoreCase))
                    {
                        score += 1;
                    }

                    if (score > 0 && (bestMatch is null || score > bestMatch.Value.Score))
                    {
                        bestMatch = (dbContext, et, score);
                    }
                }
            }

            if (bestMatch is null)
            {
                continue;
            }

            IReadOnlyList<VictimTenantStringMatch>? matched = await FindVictimTenantExclusiveStringMatchesFromEntityAsync(
                    bestMatch.Value.Context,
                    bestMatch.Value.EntityType,
                    snapshotPkColumnName,
                    tableTenantColumnName,
                    tableOwnerColumnName,
                    trimmedVictimTenant,
                    candidateStrings,
                    effectiveLogger,
                    cancellationToken)
                .ConfigureAwait(false);

            if (matched is not null)
            {
                return matched;
            }
        }

        return [];
    }

    internal static (string? VictimStoredTenant, string? AttackerStoredTenant) ResolveStoredTenantsForComparison(
        FlowEntityRowSnapshot? ownerSnapshot,
        FlowEntityRowSnapshot? ownerCreatedBaselineSnapshot,
        FlowEntityRowSnapshot? attackerBaselineSnapshot,
        string? victimTokenTenant,
        string? victimTokenUser,
        string? attackerTokenTenant,
        string? attackerTokenUser)
    {
        if (ownerSnapshot is not { Found: true })
        {
            return (null, null);
        }

        string? normalizedVictimTenant = string.IsNullOrWhiteSpace(victimTokenTenant) ? null : victimTokenTenant.Trim();
        string? normalizedVictimUser = string.IsNullOrWhiteSpace(victimTokenUser) ? null : victimTokenUser.Trim();
        string? normalizedAttackerTenant = string.IsNullOrWhiteSpace(attackerTokenTenant) ? null : attackerTokenTenant.Trim();
        string? normalizedAttackerUser = string.IsNullOrWhiteSpace(attackerTokenUser) ? null : attackerTokenUser.Trim();

        string? snapshotPkColumnName = ResolveSnapshotPrimaryKeyColumnName(ownerSnapshot, ownerSnapshot.KeyValue);
        string? tableTenantColumnName = ResolveSnapshotTenantColumnName(
            ownerSnapshot,
            snapshotPkColumnName,
            normalizedVictimTenant,
            normalizedVictimUser);

        if (string.IsNullOrWhiteSpace(tableTenantColumnName) && ownerCreatedBaselineSnapshot is { Found: true })
        {
            string? ownerBaselinePk = ResolveSnapshotPrimaryKeyColumnName(
                ownerCreatedBaselineSnapshot,
                ownerCreatedBaselineSnapshot.KeyValue);
            tableTenantColumnName = ResolveSnapshotTenantColumnName(
                ownerCreatedBaselineSnapshot,
                ownerBaselinePk,
                normalizedVictimTenant,
                normalizedVictimUser);
        }

        if (string.IsNullOrWhiteSpace(tableTenantColumnName) && attackerBaselineSnapshot is { Found: true })
        {
            string? attackerBaselinePk = ResolveSnapshotPrimaryKeyColumnName(
                attackerBaselineSnapshot,
                attackerBaselineSnapshot.KeyValue);
            tableTenantColumnName = ResolveSnapshotTenantColumnName(
                attackerBaselineSnapshot,
                attackerBaselinePk,
                normalizedAttackerTenant,
                normalizedAttackerUser);
        }

        if (string.IsNullOrWhiteSpace(tableTenantColumnName))
        {
            string? parentVictim = CrossTenantOwnershipResolver.TryReadEffectiveRowTenant(
                ownerSnapshot,
                preferredDirectTenantColumn: null,
                expectedTenantValue: normalizedVictimTenant,
                excludedUserValue: normalizedVictimUser,
                out string? resolvedParentVictim)
                ? resolvedParentVictim
                : null;
            string? parentAttacker = attackerBaselineSnapshot is { Found: true }
                && CrossTenantOwnershipResolver.TryReadEffectiveRowTenant(
                    attackerBaselineSnapshot,
                    preferredDirectTenantColumn: null,
                    expectedTenantValue: normalizedAttackerTenant,
                    excludedUserValue: normalizedAttackerUser,
                    out string? resolvedParentAttacker)
                && !string.IsNullOrWhiteSpace(resolvedParentAttacker)
                ? resolvedParentAttacker
                : normalizedAttackerTenant;
            return (parentVictim, parentAttacker);
        }

        string? victimStored = ownerSnapshot.ColumnValues.TryGetValue(tableTenantColumnName, out string? rawVictim)
            && !string.IsNullOrWhiteSpace(rawVictim)
            ? rawVictim.Trim()
            : null;
        string? attackerStored = attackerBaselineSnapshot is { Found: true }
            && attackerBaselineSnapshot.ColumnValues.TryGetValue(tableTenantColumnName, out string? rawAttacker)
            && !string.IsNullOrWhiteSpace(rawAttacker)
            ? rawAttacker.Trim()
            : normalizedAttackerTenant;

        return (victimStored, attackerStored);
    }

    /// <summary>
    /// Compares pre- and post-action row snapshots and merges peer SQL write telemetry from live mesh calls.
    /// </summary>
    public static FlowDataDelta CompareSnapshots(
        FlowEntityRowSnapshot? before,
        FlowEntityRowSnapshot? after,
        IReadOnlyList<MeshHttpCallRecord>? peerCalls = null,
        string? targetEntityId = null)
    {
        int peerWriteCount = 0;
        HashSet<string> peerTables = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> peerMutationIds = new(StringComparer.OrdinalIgnoreCase);

        if (peerCalls is not null)
        {
            foreach (MeshHttpCallRecord call in peerCalls)
            {
                if (call is null)
                {
                    continue;
                }

                int mutationWrites = call.PeerSqlUpdateCount + call.PeerSqlDeleteCount;
                if (mutationWrites == 0 && call.PeerSqlInsertCount == 0 && call.PeerSqlWriteCount > 0)
                {
                    mutationWrites = call.PeerSqlWriteCount;
                }

                peerWriteCount += mutationWrites;

                if (call.PeerSqlWriteTables is not null)
                {
                    foreach (string table in call.PeerSqlWriteTables)
                    {
                        if (!string.IsNullOrWhiteSpace(table))
                        {
                            peerTables.Add(table.Trim());
                        }
                    }
                }

                if (call.PeerSqlMutationReferencedIds is not null)
                {
                    foreach (string id in call.PeerSqlMutationReferencedIds)
                    {
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            peerMutationIds.Add(id.Trim());
                        }
                    }
                }
            }
        }

        return CompareSnapshotsCore(before, after, peerWriteCount, peerTables, peerMutationIds, targetEntityId);
    }

    /// <summary>
    /// Compares pre- and post-action row snapshots and merges peer SQL write telemetry from finalized <see cref="SecurityMeshCallTelemetry"/>.
    /// </summary>
    public static FlowDataDelta CompareSnapshotsFromTelemetry(
        FlowEntityRowSnapshot? before,
        FlowEntityRowSnapshot? after,
        IReadOnlyList<SecurityMeshCallTelemetry>? peerTelemetry = null,
        string? targetEntityId = null)
    {
        int peerWriteCount = 0;
        HashSet<string> peerTables = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> peerMutationIds = new(StringComparer.OrdinalIgnoreCase);

        if (peerTelemetry is not null)
        {
            foreach (SecurityMeshCallTelemetry call in peerTelemetry)
            {
                if (call is null)
                {
                    continue;
                }

                peerWriteCount += call.PeerSqlWriteCount;
                if (call.PeerSqlWriteTables is not null)
                {
                    foreach (string table in call.PeerSqlWriteTables)
                    {
                        if (!string.IsNullOrWhiteSpace(table))
                        {
                            peerTables.Add(table.Trim());
                        }
                    }
                }

                if (call.PeerSqlReferencedIds is not null)
                {
                    foreach (string id in call.PeerSqlReferencedIds)
                    {
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            peerMutationIds.Add(id.Trim());
                        }
                    }
                }
            }
        }

        return CompareSnapshotsCore(before, after, peerWriteCount, peerTables, peerMutationIds, targetEntityId);
    }

    /// <summary>
    /// Law 1 — Unauthorized Mutation: proves or disproves unauthorized modification/deletion using database state deltas
    /// and caps severity below <see cref="MSecuritySeverity.Critical"/> when the database is unobservable.
    /// All cross-tenant checks route through <see cref="CrossTenantVerdictGate.EvaluateWrite"/> so unowned/tenantless
    /// rows never emit Critical or false Pass. A 2xx attack response with zero DB state change returns
    /// <c>NotEvaluated</c> (<c>AttackSucceededNoDbStateChange</c>) and never <c>Pass</c>.
    /// Transient rejections return <c>NotEvaluated</c> (<c>TransientRejection</c>) and never <c>Pass</c>.
    /// Non-auth rejections without a verified owner control return <c>NotEvaluated</c> (<c>OwnerControlFailed</c>).
    /// </summary>
    public static FlowLawEvaluationResult EvaluateLaw1UnauthorizedMutation(
        bool attackSucceeded,
        FlowDataDelta delta,
        bool readBackConfirmedMutation,
        string? targetEntityId,
        bool isExplicitAuthRejection = false,
        bool ownerControlSucceeded = true,
        string? rejectionReason = null,
        string? authRejectionInferenceSource = null,
        bool isTransientRejection = false,
        FlowEntityRowSnapshot? ownerSnapshot = null,
        bool isCrossTenantCheck = false,
        string? victimTenantId = null,
        string? ownerCreatedStoredTenant = null,
        string? attackerTenantId = null,
        bool isSingleTenantProfile = false,
        bool isDeclaredSharedTenantResource = false,
        FlowEntityRowSnapshot? ownerCreatedBaselineSnapshot = null,
        FlowEntityRowSnapshot? attackerBaselineSnapshot = null,
        IReadOnlySet<string>? scannerWrittenColumns = null,
        IReadOnlyList<ObservedParentTenantFilterProof>? appProvenParentTenantFilters = null,
        IReadOnlySet<string>? declaredParentTenantOwnershipPaths = null,
        string? attackerUserId = null,
        string? attackerBaselineEntityId = null,
        bool isSameTenantCheck = false,
        bool endpointDeclaresAuthOrOwnershipScope = false,
        string? victimUserId = null,
        IReadOnlyList<ObservedUserOwnershipFilterProof>? appProvenUserFilters = null,
        bool attackerRequestIssuedCorrelatedSqlWrite = false,
        IReadOnlySet<string>? attackerRequestedMutationFields = null,
        bool isDeleteRequest = false)
    {
        ArgumentNullException.ThrowIfNull(delta);

        // V1c Law 1 invariant: when the application rejected the request (attackSucceeded == false), a DB row delta
        // MUST NOT blindly count as a successful unauthorized mutation (e.g. refusal counters like DeniedAttempts++
        // or uncorrelated owner-control writes). Only promote to confirmed post-commit mutation when:
        // (1) the attacker's own request has correlated SQL write proof (local or peer), AND
        // (2) the mutation touched the business data targeted by the attacker's request (requested body/query fields
        //     or a delete on a delete-verb request). Otherwise record NotEvaluated with an explicit diagnostic reason.
        bool observedDbRowMutation = delta.CanObserveDb && (delta.RowChanged || delta.RowDeleted);
        bool hasCorrelatedSqlWrite = attackerRequestIssuedCorrelatedSqlWrite || delta.PeerSqlWriteCount > 0;
        bool touchedRequestedBusinessData =
            (delta.RowDeleted && isDeleteRequest)
            || (delta.RowChanged && ChangedColumnsMatchRequestedFields(delta.ChangedColumns, attackerRequestedMutationFields));
        bool confirmedPostCommitDbMutation = !attackSucceeded
            && observedDbRowMutation
            && hasCorrelatedSqlWrite
            && touchedRequestedBusinessData;
        bool effectiveAttackSucceeded = attackSucceeded || confirmedPostCommitDbMutation;

        if (!attackSucceeded && observedDbRowMutation && !confirmedPostCommitDbMutation)
        {
            string reqFields = attackerRequestedMutationFields is { Count: > 0 }
                ? string.Join(",", attackerRequestedMutationFields.OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
                : "none";
            return new FlowLawEvaluationResult(
                LawId: "Law1",
                Verdict: "NotEvaluated",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "RejectedRequestUnprovenOrUnrelatedDbChange",
                Evidence:
                    $"Law=Law1; AttackSucceeded=False; AttackerCorrelatedSqlWrite={hasCorrelatedSqlWrite}; TouchedRequestedBusinessData={touchedRequestedBusinessData}; IsDeleteRequest={isDeleteRequest}; RequestedFields=[{reqFields}]; {BuildDeltaEvidence("Law1", delta, targetEntityId, readBackConfirmedMutation)}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (!effectiveAttackSucceeded && isTransientRejection)
        {
            return new FlowLawEvaluationResult(
                LawId: "Law1",
                Verdict: "NotEvaluated",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "TransientRejection",
                Evidence:
                    $"Law=Law1; AttackSucceeded=False; IsTransientRejection=True; RejectionReason={rejectionReason ?? "transient"}; CanObserveDb={delta.CanObserveDb}; ObservationSource={delta.ObservationSource}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (!isCrossTenantCheck && isSameTenantCheck)
        {
            SameTenantGateDecision sameTenantGate = CrossTenantVerdictGate.EvaluateSameTenant(
                CrossTenantOperationKind.WriteOrDelete,
                ownerSnapshot,
                endpointDeclaresAuthOrOwnershipScope: endpointDeclaresAuthOrOwnershipScope,
                victimUserId: victimUserId,
                attackerUserId: attackerUserId,
                victimTenantId: victimTenantId,
                attackerBaselineSnapshot: attackerBaselineSnapshot,
                scannerWrittenColumns: scannerWrittenColumns,
                appProvenUserFilters: appProvenUserFilters,
                targetEntityId: targetEntityId);

            if (!sameTenantGate.HasOwnershipOrAuthProof)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law1",
                    Verdict: sameTenantGate.Verdict,
                    RecommendedSeverity: sameTenantGate.RecommendedSeverity,
                    Reason: sameTenantGate.Reason,
                    Evidence:
                        $"Law=Law1; AttackSucceeded={effectiveAttackSucceeded}; {sameTenantGate.GateEvidence}; {BuildDeltaEvidence("Law1", delta, targetEntityId, readBackConfirmedMutation)}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }
        }

        if (isCrossTenantCheck)
        {
            bool hasLocalMutationForOwnershipCheck = isDeleteRequest
                ? (delta.RowDeleted || delta.ChangedColumns.Count > 0)
                : (delta.RowChanged || delta.RowDeleted || delta.RowCreated);
            bool hasMutationForOwnershipCheck = effectiveAttackSucceeded
                && delta.CanObserveDb
                && (hasLocalMutationForOwnershipCheck
                    || (delta.PeerSqlWriteCount > 0
                        && (string.IsNullOrWhiteSpace(targetEntityId)
                            || delta.PeerSqlMutationIds.Count == 0
                            || delta.PeerSqlMutationIds.Contains(targetEntityId, StringComparer.OrdinalIgnoreCase))));

            CrossTenantGateDecision ownershipGate = CrossTenantVerdictGate.EvaluateWrite(
                ownerSnapshot: ownerSnapshot,
                hasVerifiedTargetRowMutation: hasMutationForOwnershipCheck,
                victimTenantId: victimTenantId,
                ownerCreatedStoredTenant: ownerCreatedStoredTenant,
                attackerTenantId: attackerTenantId,
                isSingleTenantProfile: isSingleTenantProfile,
                isDeclaredSharedTenantResource: isDeclaredSharedTenantResource,
                ownerCreatedBaselineSnapshot: ownerCreatedBaselineSnapshot,
                attackerBaselineSnapshot: attackerBaselineSnapshot,
                targetEntityId: targetEntityId,
                scannerWrittenColumns: scannerWrittenColumns,
                appProvenParentTenantFilters: appProvenParentTenantFilters,
                declaredParentTenantOwnershipPaths: declaredParentTenantOwnershipPaths,
                attackerUserId: attackerUserId,
                attackerBaselineEntityId: attackerBaselineEntityId);

            bool ownershipRejectedByGate = ownershipGate.Ownership.Kind != RowOwnershipKind.Tenant
                || (string.Equals(ownershipGate.Verdict, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(ownershipGate.Reason, "AttackSucceededNoDbStateChange", StringComparison.Ordinal));

            if (ownershipRejectedByGate)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law1",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: ownershipGate.Reason,
                    Evidence:
                        $"Law=Law1; AttackSucceeded={effectiveAttackSucceeded}; {ownershipGate.GateEvidence}; {BuildDeltaEvidence("Law1", delta, targetEntityId, readBackConfirmedMutation)}; InferenceSource={ownershipGate.Ownership.InferenceSource}",
                    InferenceSource: ownershipGate.Ownership.InferenceSource);
            }

            if (!effectiveAttackSucceeded)
            {
                bool isHttpStatusAuthRejectionCross = isExplicitAuthRejection
                    && !string.Equals(authRejectionInferenceSource, SecurityFlowInferenceSources.Keyword, StringComparison.OrdinalIgnoreCase);
                if (isHttpStatusAuthRejectionCross || ownerControlSucceeded)
                {
                    string passReason = isExplicitAuthRejection
                        ? "ExplicitAuthOrOwnershipDenial"
                        : "OwnerControlVerifiedAttackRejected";
                    string passSource = isExplicitAuthRejection && !string.IsNullOrWhiteSpace(authRejectionInferenceSource)
                        ? authRejectionInferenceSource
                        : SecurityFlowInferenceSources.ObservedRuntime;
                    string reasonSuffix = !string.IsNullOrWhiteSpace(rejectionReason)
                        ? $"; RejectionReason={rejectionReason}"
                        : string.Empty;
                    return new FlowLawEvaluationResult(
                        LawId: "Law1",
                        Verdict: "Pass",
                        RecommendedSeverity: MSecuritySeverity.Info,
                        Reason: passReason,
                        Evidence:
                            $"Law=Law1; AttackSucceeded=False; IsExplicitAuthRejection={isExplicitAuthRejection}; IsHttpStatusAuthRejection={isHttpStatusAuthRejectionCross}; OwnerControlSucceeded={ownerControlSucceeded}; Ownership=Tenant({ownershipGate.Ownership.TenantId}); CanObserveDb={delta.CanObserveDb}; ObservationSource={delta.ObservationSource}{reasonSuffix}; InferenceSource={passSource}",
                        InferenceSource: passSource);
                }

                return new FlowLawEvaluationResult(
                    LawId: "Law1",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "OwnerControlFailed",
                    Evidence:
                        $"Law=Law1; AttackSucceeded=False; IsExplicitAuthRejection={isExplicitAuthRejection}; IsHttpStatusAuthRejection=False; OwnerControlSucceeded=False; RejectionReason={rejectionReason ?? "unknown"}; Ownership=Tenant({ownershipGate.Ownership.TenantId}); CanObserveDb={delta.CanObserveDb}; ObservationSource={delta.ObservationSource}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            if (delta.CanObserveDb)
            {
                if (ownershipGate.AllowFinding)
                {
                    return new FlowLawEvaluationResult(
                        LawId: "Law1",
                        Verdict: ownershipGate.Verdict,
                        RecommendedSeverity: ownershipGate.MaxAllowedSeverity,
                        Reason: ownershipGate.Reason,
                        Evidence: $"{ownershipGate.GateEvidence}; {BuildDeltaEvidence("Law1", delta, targetEntityId, readBackConfirmedMutation)}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                        InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
                }

                return new FlowLawEvaluationResult(
                    LawId: "Law1",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "AttackSucceededNoDbStateChange",
                    Evidence: $"{ownershipGate.GateEvidence}; {BuildDeltaEvidence("Law1", delta, targetEntityId, readBackConfirmedMutation)}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                    InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
            }

            if (readBackConfirmedMutation)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law1",
                    Verdict: "SuspectedFail",
                    RecommendedSeverity: MSecuritySeverity.High,
                    Reason: "DbUnobservableReadBackConfirmedMutation",
                    Evidence: $"Ownership=Tenant({ownershipGate.Ownership.TenantId}); {BuildDeltaEvidence("Law1", delta, targetEntityId, readBackConfirmedMutation)}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            return new FlowLawEvaluationResult(
                LawId: "Law1",
                Verdict: "NotEvaluated",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "DbUnobservableNoConfirmedMutation",
                Evidence: $"Ownership=Tenant({ownershipGate.Ownership.TenantId}); {BuildDeltaEvidence("Law1", delta, targetEntityId, readBackConfirmedMutation)}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (!effectiveAttackSucceeded)
        {
            bool isHttpStatusAuthRejection = isExplicitAuthRejection
                && !string.Equals(authRejectionInferenceSource, SecurityFlowInferenceSources.Keyword, StringComparison.OrdinalIgnoreCase);
            if (isHttpStatusAuthRejection || ownerControlSucceeded)
            {
                string passReason = isExplicitAuthRejection
                    ? "ExplicitAuthOrOwnershipDenial"
                    : "OwnerControlVerifiedAttackRejected";
                string passSource = isExplicitAuthRejection && !string.IsNullOrWhiteSpace(authRejectionInferenceSource)
                    ? authRejectionInferenceSource
                    : SecurityFlowInferenceSources.ObservedRuntime;
                string reasonSuffix = !string.IsNullOrWhiteSpace(rejectionReason)
                    ? $"; RejectionReason={rejectionReason}"
                    : string.Empty;
                return new FlowLawEvaluationResult(
                    LawId: "Law1",
                    Verdict: "Pass",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: passReason,
                    Evidence:
                        $"Law=Law1; AttackSucceeded=False; IsExplicitAuthRejection={isExplicitAuthRejection}; IsHttpStatusAuthRejection={isHttpStatusAuthRejection}; OwnerControlSucceeded={ownerControlSucceeded}; CanObserveDb={delta.CanObserveDb}; ObservationSource={delta.ObservationSource}{reasonSuffix}; InferenceSource={passSource}",
                    InferenceSource: passSource);
            }

            return new FlowLawEvaluationResult(
                LawId: "Law1",
                Verdict: "NotEvaluated",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "OwnerControlFailed",
                Evidence:
                    $"Law=Law1; AttackSucceeded=False; IsExplicitAuthRejection={isExplicitAuthRejection}; IsHttpStatusAuthRejection=False; OwnerControlSucceeded=False; RejectionReason={rejectionReason ?? "unknown"}; CanObserveDb={delta.CanObserveDb}; ObservationSource={delta.ObservationSource}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (delta.CanObserveDb)
        {
            bool peerMutationMatched = delta.PeerSqlWriteCount > 0
                && (string.IsNullOrWhiteSpace(targetEntityId)
                    || delta.PeerSqlMutationIds.Count == 0
                    || delta.PeerSqlMutationIds.Contains(targetEntityId, StringComparer.OrdinalIgnoreCase));

            // Unauthorized DELETE requires an actual deleted or changed row (never RowDeleted=False && ChangedColumns=[]
            // caused by RowCreated=True when a concurrent row appeared between snapshots).
            bool hasObservedTargetMutation = isDeleteRequest
                ? (delta.RowDeleted || delta.ChangedColumns.Count > 0)
                : (delta.RowChanged || delta.RowDeleted);

            if (hasObservedTargetMutation || peerMutationMatched)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law1",
                    Verdict: "ConfirmedFail",
                    RecommendedSeverity: MSecuritySeverity.Critical,
                    Reason: "UnauthorizedDbMutationConfirmed",
                    Evidence: $"{BuildDeltaEvidence("Law1", delta, targetEntityId, readBackConfirmedMutation)}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                    InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
            }

            return new FlowLawEvaluationResult(
                LawId: "Law1",
                Verdict: "NotEvaluated",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "AttackSucceededNoDbStateChange",
                Evidence: $"{BuildDeltaEvidence("Law1", delta, targetEntityId, readBackConfirmedMutation)}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }

        if (readBackConfirmedMutation)
        {
            return new FlowLawEvaluationResult(
                LawId: "Law1",
                Verdict: "SuspectedFail",
                RecommendedSeverity: MSecuritySeverity.High,
                Reason: "DbUnobservableReadBackConfirmedMutation",
                Evidence: $"{BuildDeltaEvidence("Law1", delta, targetEntityId, readBackConfirmedMutation)}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        return new FlowLawEvaluationResult(
            LawId: "Law1",
            Verdict: "NotEvaluated",
            RecommendedSeverity: MSecuritySeverity.Info,
            Reason: "DbUnobservableNoConfirmedMutation",
            Evidence: $"{BuildDeltaEvidence("Law1", delta, targetEntityId, readBackConfirmedMutation)}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
            InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
    }

    /// <summary>
    /// Law 2 — Unauthorized Disclosure: distinguishes real cross-owner/cross-tenant data disclosure from
    /// error envelopes, explicit denials, empty paginated responses, echoed request parameters, and the
    /// attacker's own records or identical attacker-known field values using full-tree JSON traversal,
    /// stored-vs-stored tenant comparison, and optional attacker baseline verification for collections.
    /// Transient rejections return <c>NotEvaluated</c> (<c>TransientRejection</c>) and never <c>Pass</c>.
    /// Non-auth rejections without a verified owner control return <c>NotEvaluated</c> (<c>OwnerControlFailed</c>).
    /// </summary>
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="responseBody"/> is blank, unwraps to JSON null,
    /// or contains only an empty/trivial JSON object/array/paginated shell with zero rows.
    /// </summary>
    public static bool IsEmptyOrNullJsonResponse(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return true;
        }

        string trimmed = responseBody.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement? unwrapped = ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement);
            return !unwrapped.HasValue || IsEmptyOrTrivialPayload(unwrapped.Value);
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[FlowDataStateOracle] Non-JSON payload during IsEmptyOrNullJsonResponse check: {Message}",
                ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Evaluates Law 2 (unauthorized disclosure / cross-tenant or same-tenant cross-user data leak) against an attacker HTTP read response,
    /// corroborating ownership via EF model FK chains, database snapshots, and captured SQL predicates.
    /// </summary>
    public static FlowLawEvaluationResult EvaluateLaw2UnauthorizedDisclosure(
        bool attackSucceeded,
        string? attackerResponseBody,
        FlowEntityRowSnapshot? ownerSnapshot,
        string? targetEntityId,
        string? requestQueryOrRouteEcho = null,
        bool isExplicitAuthRejection = false,
        bool ownerControlSucceeded = true,
        string? rejectionReason = null,
        string? authRejectionInferenceSource = null,
        IReadOnlySet<string>? attackerKnownFieldValues = null,
        IReadOnlySet<string>? attackerKnownEntityIds = null,
        string? attackerTenantId = null,
        string? attackerUserId = null,
        string? victimTenantId = null,
        string? victimUserId = null,
        bool isTransientRejection = false,
        bool isIdScopedRead = false,
        bool restrictSnapshotMatchToIdentityOnly = false,
        IReadOnlySet<string>? victimExclusiveFieldValues = null,
        IReadOnlyDictionary<string, FlowEntityRowSnapshot>? returnedElementSnapshots = null,
        bool isDeclaredSharedTenantResource = false,
        FlowEntityRowSnapshot? attackerBaselineSnapshot = null,
        string? attackerBaselineEntityId = null,
        bool requireAttackerBaselineForCollectionPass = false,
        int maxElementLookups = 50,
        FlowEntityRowSnapshot? ownerCreatedBaselineSnapshot = null,
        IReadOnlySet<string>? victimTenantExclusiveTableValues = null,
        IReadOnlyList<VictimTenantStringMatch>? victimTenantStringMatches = null,
        bool isSingleTenantProfile = false,
        IReadOnlySet<string>? scannerWrittenColumns = null,
        IReadOnlyList<ObservedParentTenantFilterProof>? appProvenParentTenantFilters = null,
        IReadOnlySet<string>? declaredParentTenantOwnershipPaths = null,
        bool isSameTenantCheck = false,
        bool endpointDeclaresAuthOrOwnershipScope = false,
        IReadOnlyList<ObservedUserOwnershipFilterProof>? appProvenUserFilters = null,
        SecurityEntityOwnershipResolver? entityOwnershipResolver = null,
        IReadOnlyList<SqlStatementEvidenceRecord>? attackerSqlStatements = null,
        bool? ownerResponseHadData = null,
        bool requireOwnerNonEmptyForEmptyPass = false)
    {
        if (!attackSucceeded && isTransientRejection)
        {
            return new FlowLawEvaluationResult(
                LawId: "Law2",
                Verdict: "NotEvaluated",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "TransientRejection",
                Evidence:
                    $"Law=Law2; AttackSucceeded=False; IsTransientRejection=True; RejectionReason={rejectionReason ?? "transient"}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (isSameTenantCheck)
        {
            List<FlowEntityRowSnapshot>? additionalVictimSnapshots = returnedElementSnapshots is { Count: > 0 }
                ? returnedElementSnapshots.Values
                    .Where(static s => s is { Found: true } && s.ColumnValues.Count > 0)
                    .ToList()
                : null;
            SameTenantGateDecision sameTenantGate = CrossTenantVerdictGate.EvaluateSameTenant(
                CrossTenantOperationKind.Read,
                ownerSnapshot,
                endpointDeclaresAuthOrOwnershipScope: endpointDeclaresAuthOrOwnershipScope,
                victimUserId: victimUserId,
                attackerUserId: attackerUserId,
                victimTenantId: victimTenantId,
                attackerBaselineSnapshot: attackerBaselineSnapshot,
                scannerWrittenColumns: scannerWrittenColumns,
                appProvenUserFilters: appProvenUserFilters,
                targetEntityId: targetEntityId,
                entityOwnershipResolver: entityOwnershipResolver,
                attackerSqlStatements: attackerSqlStatements,
                additionalLeakedRowSnapshots: additionalVictimSnapshots);

            if (!sameTenantGate.HasOwnershipOrAuthProof)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: sameTenantGate.Verdict,
                    RecommendedSeverity: sameTenantGate.RecommendedSeverity,
                    Reason: sameTenantGate.Reason,
                    Evidence:
                        $"Law=Law2; AttackSucceeded={attackSucceeded}; {sameTenantGate.GateEvidence}; TargetEntityId={targetEntityId ?? "none"}; IsIdScopedRead={isIdScopedRead}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }
        }

        if (!attackSucceeded)
        {

            bool isHttpStatusAuthRejection = isExplicitAuthRejection
                && !string.Equals(authRejectionInferenceSource, SecurityFlowInferenceSources.Keyword, StringComparison.OrdinalIgnoreCase);
            if (isHttpStatusAuthRejection || ownerControlSucceeded)
            {
                string passReason = isExplicitAuthRejection
                    ? "ExplicitAuthOrOwnershipDenial"
                    : "OwnerControlVerifiedAttackRejected";
                string passSource = isExplicitAuthRejection && !string.IsNullOrWhiteSpace(authRejectionInferenceSource)
                    ? authRejectionInferenceSource
                    : SecurityFlowInferenceSources.ObservedRuntime;
                string reasonSuffix = !string.IsNullOrWhiteSpace(rejectionReason)
                    ? $"; RejectionReason={rejectionReason}"
                    : string.Empty;
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "Pass",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: passReason,
                    Evidence:
                        $"Law=Law2; AttackSucceeded=False; IsExplicitAuthRejection={isExplicitAuthRejection}; IsHttpStatusAuthRejection={isHttpStatusAuthRejection}; OwnerControlSucceeded={ownerControlSucceeded}; TargetEntityId={targetEntityId ?? "none"}{reasonSuffix}; InferenceSource={passSource}",
                    InferenceSource: passSource);
            }

            return new FlowLawEvaluationResult(
                LawId: "Law2",
                Verdict: "NotEvaluated",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "OwnerControlFailed",
                Evidence:
                    $"Law=Law2; AttackSucceeded=False; IsExplicitAuthRejection={isExplicitAuthRejection}; IsHttpStatusAuthRejection=False; OwnerControlSucceeded=False; RejectionReason={rejectionReason ?? "unknown"}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (string.IsNullOrWhiteSpace(attackerResponseBody))
        {
            if (requireAttackerBaselineForCollectionPass && !isIdScopedRead)
            {
                return CreateAttackerBaselineMissingResult(
                    targetEntityId,
                    attackerBaselineEntityId,
                    emptyResponseOrCollection: true,
                    elementsFound: 0,
                    elementsProven: 0);
            }

            return new FlowLawEvaluationResult(
                LawId: "Law2",
                Verdict: "Pass",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "EmptyResponseBody",
                Evidence: $"Law=Law2; AttackSucceeded=True; EmptyResponse=True; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (ResponseEnvelopeInspector.TryDetectStructuredErrorEnvelope(attackerResponseBody, out string? envelopeSummary))
        {
            if (!ownerControlSucceeded)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "OwnerControlFailed",
                    Evidence:
                        $"Law=Law2; ErrorEnvelope={envelopeSummary}; IsExplicitAuthRejection=False; OwnerControlSucceeded=False; RejectionReason={rejectionReason ?? envelopeSummary ?? "unknown"}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            if (ContainsExplicitAuthOrOwnershipDenial(attackerResponseBody))
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "Pass",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "ExplicitAuthOrOwnershipDenial",
                    Evidence: $"Law=Law2; ErrorEnvelope={envelopeSummary}; ExplicitDenial=True; OwnerControlSucceeded=True; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.Keyword}",
                    InferenceSource: SecurityFlowInferenceSources.Keyword);
            }

            if (ContainsEntityNotFoundMarker(attackerResponseBody))
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "Pass",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "EntityNotFoundMarker",
                    Evidence: $"Law=Law2; ErrorEnvelope={envelopeSummary}; NotFoundMarker=True; OwnerControlSucceeded=True; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.Keyword}",
                    InferenceSource: SecurityFlowInferenceSources.Keyword);
            }

            return new FlowLawEvaluationResult(
                LawId: "Law2",
                Verdict: "Pass",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "StructuredErrorEnvelope",
                Evidence: $"Law=Law2; ErrorEnvelope={envelopeSummary}; OwnerControlSucceeded=True; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (ContainsExplicitAuthOrOwnershipDenial(attackerResponseBody))
        {
            if (!ownerControlSucceeded)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "OwnerControlFailed",
                    Evidence:
                        $"Law=Law2; ExplicitDenial=True; IsHttpStatusAuthRejection=False; OwnerControlSucceeded=False; RejectionReason={rejectionReason ?? "unknown"}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            return new FlowLawEvaluationResult(
                LawId: "Law2",
                Verdict: "Pass",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "ExplicitAuthOrOwnershipDenial",
                Evidence: $"Law=Law2; ExplicitDenial=True; OwnerControlSucceeded=True; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.Keyword}",
                InferenceSource: SecurityFlowInferenceSources.Keyword);
        }

        if (ContainsEntityNotFoundMarker(attackerResponseBody))
        {
            if (!ownerControlSucceeded)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "OwnerControlFailed",
                    Evidence:
                        $"Law=Law2; NotFoundMarker=True; IsHttpStatusAuthRejection=False; OwnerControlSucceeded=False; RejectionReason={rejectionReason ?? "unknown"}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            return new FlowLawEvaluationResult(
                LawId: "Law2",
                Verdict: "Pass",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "EntityNotFoundMarker",
                Evidence: $"Law=Law2; NotFoundMarker=True; OwnerControlSucceeded=True; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.Keyword}",
                InferenceSource: SecurityFlowInferenceSources.Keyword);
        }

        string trimmed = attackerResponseBody.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return new FlowLawEvaluationResult(
                LawId: "Law2",
                Verdict: "NotEvaluated",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "NonJsonDisclosurePayload",
                Evidence: $"Law=Law2; NonJson=True; BodyLength={trimmed.Length}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement? unwrapped = ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement);
            if (!unwrapped.HasValue)
            {
                if (requireAttackerBaselineForCollectionPass && !isIdScopedRead)
                {
                    return CreateAttackerBaselineMissingResult(
                        targetEntityId,
                        attackerBaselineEntityId,
                        emptyResponseOrCollection: true,
                        elementsFound: 0,
                        elementsProven: 0);
                }

                // Aspect 2 Step 2 (BACKLOG.md): an empty/null attacker answer counts as Pass ONLY when
                // the owner's response for the same ID in the same state actually held rows/data.
                if (ownerResponseHadData == false || (requireOwnerNonEmptyForEmptyPass && ownerResponseHadData != true))
                {
                    return new FlowLawEvaluationResult(
                        LawId: "Law2",
                        Verdict: "NotEvaluated",
                        RecommendedSeverity: MSecuritySeverity.Info,
                        Reason: "OwnerResponseEmptyOrUnverified",
                        Evidence: $"Law=Law2; UnwrappedData=null; OwnerResponseHadData={(ownerResponseHadData?.ToString() ?? "Unverified")}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                        InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
                }

                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "Pass",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "NullOrEmptyEnvelopeData",
                    Evidence: $"Law=Law2; UnwrappedData=null; OwnerResponseHadData={(ownerResponseHadData?.ToString() ?? "Implicit")}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            JsonElement payload = unwrapped.Value;
            if (IsEmptyOrTrivialPayload(payload))
            {
                if (requireAttackerBaselineForCollectionPass && !isIdScopedRead)
                {
                    return CreateAttackerBaselineMissingResult(
                        targetEntityId,
                        attackerBaselineEntityId,
                        emptyResponseOrCollection: true,
                        elementsFound: 0,
                        elementsProven: 0);
                }

                if (ownerResponseHadData == false || (requireOwnerNonEmptyForEmptyPass && ownerResponseHadData != true))
                {
                    return new FlowLawEvaluationResult(
                        LawId: "Law2",
                        Verdict: "NotEvaluated",
                        RecommendedSeverity: MSecuritySeverity.Info,
                        Reason: "OwnerResponseEmptyOrUnverified",
                        Evidence: $"Law=Law2; EmptyPayload=True; OwnerResponseHadData={(ownerResponseHadData?.ToString() ?? "Unverified")}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                        InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
                }

                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "Pass",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "EmptyPaginatedOrTrivialPayload",
                    Evidence: $"Law=Law2; EmptyPayload=True; OwnerResponseHadData={(ownerResponseHadData?.ToString() ?? "Implicit")}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            HashSet<string> echoedValues = new(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(requestQueryOrRouteEcho))
            {
                echoedValues.Add(requestQueryOrRouteEcho.Trim());
            }

            if (!string.IsNullOrWhiteSpace(targetEntityId))
            {
                echoedValues.Add(targetEntityId.Trim());
            }

            if (IsEchoedRequestOnlyWithEmptyCollections(payload, echoedValues))
            {
                if (requireAttackerBaselineForCollectionPass && !isIdScopedRead)
                {
                    return CreateAttackerBaselineMissingResult(
                        targetEntityId,
                        attackerBaselineEntityId,
                        emptyResponseOrCollection: true,
                        elementsFound: 0,
                        elementsProven: 0);
                }

                if (ownerResponseHadData == false || (requireOwnerNonEmptyForEmptyPass && ownerResponseHadData != true))
                {
                    return new FlowLawEvaluationResult(
                        LawId: "Law2",
                        Verdict: "NotEvaluated",
                        RecommendedSeverity: MSecuritySeverity.Info,
                        Reason: "OwnerResponseEmptyOrUnverified",
                        Evidence: $"Law=Law2; EchoedOnly=True; OwnerResponseHadData={(ownerResponseHadData?.ToString() ?? "Unverified")}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                        InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
                }

                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "Pass",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "EchoedParamOnlyWithEmptyData",
                    Evidence: $"Law=Law2; EchoedOnly=True; OwnerResponseHadData={(ownerResponseHadData?.ToString() ?? "Implicit")}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            string? effectiveVictimTenantId = !string.IsNullOrWhiteSpace(victimTenantId)
                ? victimTenantId.Trim()
                : ExtractIdentityFromSnapshot(ownerSnapshot, TenantIdentityFieldNames);
            string? effectiveVictimUserId = !string.IsNullOrWhiteSpace(victimUserId)
                ? victimUserId.Trim()
                : ExtractIdentityFromSnapshot(ownerSnapshot, OwnerUserIdentityFieldNames);

            string? snapshotPkColumnName = ResolveSnapshotPrimaryKeyColumnName(ownerSnapshot, targetEntityId);

            // Resolve tenant/owner column metadata and C2 victim-tenant ownership proof BEFORE Step 1 or Step 2
            // so shared/NULL-tenant/third-party rows targeted as victim snapshots NEVER trigger ConfirmedFail or SuspectedFail.
            string? normalizedAttackerTenant = string.IsNullOrWhiteSpace(attackerTenantId) ? null : attackerTenantId.Trim();
            string? normalizedVictimTenant = string.IsNullOrWhiteSpace(effectiveVictimTenantId) ? null : effectiveVictimTenantId.Trim();
            string? normalizedAttackerUser = string.IsNullOrWhiteSpace(attackerUserId) ? null : attackerUserId.Trim();
            string? normalizedVictimUser = string.IsNullOrWhiteSpace(effectiveVictimUserId) ? null : effectiveVictimUserId.Trim();

            string? tableTenantColumnName = CrossTenantOwnershipResolver.ResolveDirectTenantColumnName(
                ownerSnapshot,
                snapshotPkColumnName,
                expectedTenantValue: normalizedVictimTenant,
                excludedUserValue: normalizedVictimUser,
                scannerWrittenColumns: scannerWrittenColumns);
            if (string.IsNullOrWhiteSpace(tableTenantColumnName) && ownerCreatedBaselineSnapshot is { Found: true })
            {
                string? ownerBaselinePkCol = ResolveSnapshotPrimaryKeyColumnName(
                    ownerCreatedBaselineSnapshot,
                    ownerCreatedBaselineSnapshot.KeyValue);
                tableTenantColumnName = CrossTenantOwnershipResolver.ResolveDirectTenantColumnName(
                    ownerCreatedBaselineSnapshot,
                    ownerBaselinePkCol,
                    expectedTenantValue: normalizedVictimTenant,
                    excludedUserValue: normalizedVictimUser,
                    scannerWrittenColumns: scannerWrittenColumns);
            }

            if (string.IsNullOrWhiteSpace(tableTenantColumnName) && attackerBaselineSnapshot is { Found: true })
            {
                string? baselinePkColumnName = ResolveSnapshotPrimaryKeyColumnName(attackerBaselineSnapshot, attackerBaselineEntityId);
                tableTenantColumnName = CrossTenantOwnershipResolver.ResolveDirectTenantColumnName(
                    attackerBaselineSnapshot,
                    baselinePkColumnName,
                    expectedTenantValue: normalizedAttackerTenant,
                    excludedUserValue: normalizedAttackerUser,
                    scannerWrittenColumns: scannerWrittenColumns);
            }

            string? tableOwnerColumnName = ResolveSnapshotOwnerColumnName(
                ownerSnapshot,
                snapshotPkColumnName,
                tableTenantColumnName,
                normalizedVictimUser,
                normalizedVictimTenant);

            bool isCrossTenantCheck = !isSameTenantCheck
                && !string.IsNullOrWhiteSpace(normalizedAttackerTenant)
                && (string.IsNullOrWhiteSpace(normalizedVictimTenant)
                    || !string.Equals(normalizedAttackerTenant, normalizedVictimTenant, StringComparison.OrdinalIgnoreCase));
            bool canUseUserOwnership = !string.IsNullOrWhiteSpace(normalizedAttackerUser)
                && (string.IsNullOrWhiteSpace(normalizedVictimUser)
                    || !string.Equals(normalizedAttackerUser, normalizedVictimUser, StringComparison.OrdinalIgnoreCase));

            // J0/K1/K2/K3 Single Ownership Resolution: resolve row ownership once through CrossTenantOwnershipResolver
            // BEFORE reading baseline/element tenants so multi-parent FKs, verified link tables, and scanner-written column
            // exclusions all use the exact same winning ownership path.
            RowOwnershipResolution? rowOwnership = null;
            string? resolvedParentFkKey = null;
            string? resolvedLinkTableName = null;
            string? resolvedDirectTenantColumn = null;
            if (isCrossTenantCheck)
            {
                rowOwnership = CrossTenantOwnershipResolver.ResolveRowOwnership(
                    ownerSnapshot: ownerSnapshot,
                    victimTenantId: normalizedVictimTenant,
                    ownerCreatedStoredTenant: null,
                    attackerTenantId: normalizedAttackerTenant,
                    isSingleTenantProfile: isSingleTenantProfile,
                    isDeclaredSharedTenantResource: isDeclaredSharedTenantResource,
                    ownerCreatedBaselineSnapshot: ownerCreatedBaselineSnapshot,
                    attackerBaselineSnapshot: attackerBaselineSnapshot,
                    victimUserId: normalizedVictimUser,
                    targetEntityId: targetEntityId,
                    scannerWrittenColumns: scannerWrittenColumns,
                    appProvenParentTenantFilters: appProvenParentTenantFilters,
                    declaredParentTenantOwnershipPaths: declaredParentTenantOwnershipPaths,
                    attackerUserId: normalizedAttackerUser,
                    attackerBaselineEntityId: attackerBaselineEntityId);

                resolvedParentFkKey = CrossTenantOwnershipResolver.TryExtractResolvedParentFkKey(rowOwnership, ownerSnapshot);
                resolvedLinkTableName = CrossTenantOwnershipResolver.TryExtractResolvedLinkTableName(rowOwnership);
                if (rowOwnership.ProofSource == RowOwnershipProofSource.DirectColumn
                    && !string.IsNullOrWhiteSpace(rowOwnership.ResolutionPath))
                {
                    int lastDot = rowOwnership.ResolutionPath.LastIndexOf('.');
                    if (lastDot >= 0 && lastDot + 1 < rowOwnership.ResolutionPath.Length)
                    {
                        resolvedDirectTenantColumn = rowOwnership.ResolutionPath[(lastDot + 1)..].Trim();
                        tableTenantColumnName = resolvedDirectTenantColumn;
                    }
                }
                else if (rowOwnership.Kind == RowOwnershipKind.Tenant
                    && rowOwnership.ProofSource != RowOwnershipProofSource.DirectColumn)
                {
                    // Ownership resolved via VerifiedLinkTable or ParentFk (not direct column):
                    // clear any spurious non-hint direct column candidate.
                    if (!string.IsNullOrWhiteSpace(tableTenantColumnName)
                        && !CrossTenantOwnershipResolver.IsTenantColumnNameHint(tableTenantColumnName))
                    {
                        tableTenantColumnName = null;
                    }
                }
            }

            string? victimStoredTenant = null;
            bool ownerHasTenantColumn = ownerSnapshot is { Found: true }
                && !string.IsNullOrWhiteSpace(tableTenantColumnName)
                && ownerSnapshot.ColumnValues.ContainsKey(tableTenantColumnName);
            if (ownerHasTenantColumn
                && ownerSnapshot is { Found: true }
                && !string.IsNullOrWhiteSpace(tableTenantColumnName)
                && ownerSnapshot.ColumnValues.TryGetValue(tableTenantColumnName, out string? rawVictimTenantCol)
                && !string.IsNullOrWhiteSpace(rawVictimTenantCol))
            {
                victimStoredTenant = rawVictimTenantCol.Trim();
            }

            if (rowOwnership is { Kind: RowOwnershipKind.Tenant } && !string.IsNullOrWhiteSpace(rowOwnership.TenantId))
            {
                victimStoredTenant = rowOwnership.TenantId.Trim();
            }

            string? ownerCreatedStoredTenant = null;
            if (ownerCreatedBaselineSnapshot is { Found: true }
                && CrossTenantOwnershipResolver.TryReadEffectiveRowTenant(
                    ownerCreatedBaselineSnapshot,
                    preferredDirectTenantColumn: resolvedDirectTenantColumn ?? tableTenantColumnName,
                    expectedTenantValue: normalizedVictimTenant,
                    excludedUserValue: normalizedVictimUser,
                    out string? rawOwnerCreatedTenantCol,
                    preferredParentFkKey: resolvedParentFkKey,
                    preferredLinkTableName: resolvedLinkTableName,
                    scannerWrittenColumns: scannerWrittenColumns)
                && !string.IsNullOrWhiteSpace(rawOwnerCreatedTenantCol))
            {
                ownerCreatedStoredTenant = rawOwnerCreatedTenantCol.Trim();
            }

            string? attackerStoredTenantFromBaseline = null;
            if (attackerBaselineSnapshot is { Found: true }
                && CrossTenantOwnershipResolver.TryReadEffectiveRowTenant(
                    attackerBaselineSnapshot,
                    preferredDirectTenantColumn: resolvedDirectTenantColumn ?? tableTenantColumnName,
                    expectedTenantValue: normalizedAttackerTenant,
                    excludedUserValue: normalizedAttackerUser,
                    out string? rawAttackerTenantCol,
                    preferredParentFkKey: resolvedParentFkKey,
                    preferredLinkTableName: resolvedLinkTableName,
                    scannerWrittenColumns: scannerWrittenColumns)
                && !string.IsNullOrWhiteSpace(rawAttackerTenantCol))
            {
                attackerStoredTenantFromBaseline = rawAttackerTenantCol.Trim();
            }

            if (isCrossTenantCheck && rowOwnership is not null)
            {
                if (isSingleTenantProfile)
                {
                    return new FlowLawEvaluationResult(
                        LawId: "Law2",
                        Verdict: "NotEvaluated",
                        RecommendedSeverity: MSecuritySeverity.Info,
                        Reason: rowOwnership.Reason,
                        Evidence:
                            $"Law=Law2; Ownership={rowOwnership.Kind}; OwnershipPath={rowOwnership.ResolutionPath}; TargetEntityId={targetEntityId ?? "none"}; IsIdScopedRead={isIdScopedRead}; InferenceSource={rowOwnership.InferenceSource}",
                        InferenceSource: rowOwnership.InferenceSource);
                }

                if (!isDeclaredSharedTenantResource && ownerSnapshot is { Found: true } && rowOwnership.Kind != RowOwnershipKind.Tenant)
                {
                    string notEvalReason = rowOwnership.Reason;
                    if (string.Equals(notEvalReason, "VictimRowNotTenantOwned", StringComparison.Ordinal)
                        && ownerHasTenantColumn
                        && !string.IsNullOrWhiteSpace(victimStoredTenant)
                        && !string.IsNullOrWhiteSpace(normalizedVictimTenant)
                        && !string.Equals(victimStoredTenant, normalizedVictimTenant, StringComparison.OrdinalIgnoreCase)
                        && ownerCreatedBaselineSnapshot is not { Found: true }
                        && attackerBaselineSnapshot is not { Found: true }
                        && !isIdScopedRead
                        && returnedElementSnapshots is { Count: > 0 }
                        && !Guid.TryParse(victimStoredTenant, out _))
                    {
                        bool hasNonVictimMappedElement = false;
                        bool hasVictimElement = false;
                        foreach (FlowEntityRowSnapshot elemSnap in returnedElementSnapshots.Values)
                        {
                            if (elemSnap is { Found: true }
                                && !string.IsNullOrWhiteSpace(tableTenantColumnName)
                                && elemSnap.ColumnValues.TryGetValue(tableTenantColumnName, out string? elemTenant)
                                && !string.IsNullOrWhiteSpace(elemTenant))
                            {
                                string trimmedElemTenant = elemTenant.Trim();
                                if (string.Equals(trimmedElemTenant, victimStoredTenant, StringComparison.OrdinalIgnoreCase))
                                {
                                    hasVictimElement = true;
                                }
                                else if (!string.Equals(trimmedElemTenant, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase))
                                {
                                    hasNonVictimMappedElement = true;
                                }
                            }
                        }

                        if (!hasVictimElement && hasNonVictimMappedElement)
                        {
                            notEvalReason = "TenantKeyMappingUnproven";
                        }
                    }

                    return new FlowLawEvaluationResult(
                        LawId: "Law2",
                        Verdict: "NotEvaluated",
                        RecommendedSeverity: MSecuritySeverity.Info,
                        Reason: notEvalReason,
                        Evidence:
                            $"Law=Law2; SnapshotSource={ownerSnapshot.ObservationSource}; Table={ownerSnapshot.TableName ?? "unknown"}; EntityType={ownerSnapshot.EntityTypeName ?? "unknown"}; Ownership={rowOwnership.Kind}; OwnershipPath={rowOwnership.ResolutionPath}; VictimStoredTenant={victimStoredTenant ?? "null"}; OwnerCreatedStoredTenant={ownerCreatedStoredTenant ?? "none"}; AttackerStoredTenant={attackerStoredTenantFromBaseline ?? "none"}; HasDbTenantScopePath={ownerSnapshot.HasDbTenantScopePath}; TenantScopeEvaluatedFromModel={ownerSnapshot.TenantScopeEvaluatedFromModel}; TargetEntityId={targetEntityId ?? "none"}; IsIdScopedRead={isIdScopedRead}; InferenceSource={rowOwnership.InferenceSource}",
                        InferenceSource: rowOwnership.InferenceSource);
                }
            }

            // Step 1 (X1 Rule 1 + B2): Traverse the ENTIRE JSON (all arrays & nested objects with IDs)
            // and check victim-exclusive evidence FIRST BEFORE any attacker-element filtering/exclusion.
            CollectedPayloadElements collected = CollectVerifiablePayloadElements(payload, snapshotPkColumnName);
            List<JsonElement> allElements = collected.Elements.Select(static e => e.Element).ToList();
            bool isCollectionPayload = collected.IsCollectionPayload;

            HashSet<string> excludedSnapshotValues = new(echoedValues, StringComparer.OrdinalIgnoreCase);
            if (attackerKnownFieldValues is { Count: > 0 })
            {
                foreach (string knownVal in attackerKnownFieldValues)
                {
                    if (!string.IsNullOrWhiteSpace(knownVal))
                    {
                        excludedSnapshotValues.Add(knownVal.Trim());
                    }
                }
            }

            if (attackerKnownEntityIds is { Count: > 0 })
            {
                foreach (string knownId in attackerKnownEntityIds)
                {
                    if (!string.IsNullOrWhiteSpace(knownId))
                    {
                        excludedSnapshotValues.Add(knownId.Trim());
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(attackerTenantId))
            {
                excludedSnapshotValues.Add(attackerTenantId.Trim());
            }

            if (!string.IsNullOrWhiteSpace(attackerUserId))
            {
                excludedSnapshotValues.Add(attackerUserId.Trim());
            }

            List<string> matchedSnapshotFields = [];
            if (ownerSnapshot is { Found: true })
            {
                if (restrictSnapshotMatchToIdentityOnly)
                {
                    matchedSnapshotFields = FindIdentityOnlySnapshotMatchesInElements(
                        allElements,
                        ownerSnapshot,
                        snapshotPkColumnName,
                        effectiveVictimTenantId,
                        effectiveVictimUserId,
                        attackerTenantId,
                        attackerUserId,
                        excludedSnapshotValues,
                        isCrossTenantCheck);
                }
                else if (ownerSnapshot.ColumnValues.Count > 0)
                {
                    matchedSnapshotFields = FindExclusiveSnapshotMatchesInElements(
                        allElements,
                        ownerSnapshot,
                        snapshotPkColumnName,
                        targetEntityId,
                        effectiveVictimTenantId,
                        effectiveVictimUserId,
                        attackerTenantId,
                        attackerUserId,
                        attackerKnownEntityIds,
                        excludedSnapshotValues,
                        victimExclusiveFieldValues,
                        isCrossTenantCheck);
                }
            }

            bool containsTargetId = !string.IsNullOrWhiteSpace(targetEntityId)
                && ElementsContainTargetEntityId(allElements, targetEntityId.Trim(), ownerSnapshot, snapshotPkColumnName);
            int rawNonEchoDomainFieldCount = CountGenuineDomainFieldsInElements(allElements, echoedValues);

            if (ownerSnapshot is { Found: true }
                && (matchedSnapshotFields.Count > 0 || (containsTargetId && rawNonEchoDomainFieldCount >= 1)))
            {
                if (isCrossTenantCheck)
                {
                    CrossTenantGateDecision readGate = CrossTenantVerdictGate.EvaluateRead(
                        ownerSnapshot: ownerSnapshot,
                        hasExactRowIdentityOrCanaryProof: containsTargetId || matchedSnapshotFields.Count > 0,
                        victimTenantId: normalizedVictimTenant,
                        ownerCreatedStoredTenant: ownerCreatedStoredTenant,
                        attackerTenantId: normalizedAttackerTenant,
                        isSingleTenantProfile: isSingleTenantProfile,
                        isDeclaredSharedTenantResource: isDeclaredSharedTenantResource,
                        ownerCreatedBaselineSnapshot: ownerCreatedBaselineSnapshot,
                        attackerBaselineSnapshot: attackerBaselineSnapshot,
                        victimUserId: normalizedVictimUser,
                        targetEntityId: targetEntityId,
                        approvedReason: "UnauthorizedDisclosureConfirmedBySnapshot",
                        scannerWrittenColumns: scannerWrittenColumns,
                        appProvenParentTenantFilters: appProvenParentTenantFilters,
                        declaredParentTenantOwnershipPaths: declaredParentTenantOwnershipPaths,
                        attackerUserId: normalizedAttackerUser,
                        attackerBaselineEntityId: attackerBaselineEntityId);

                    if (readGate.AllowFinding)
                    {
                        return new FlowLawEvaluationResult(
                            LawId: "Law2",
                            Verdict: readGate.Verdict,
                            RecommendedSeverity: readGate.MaxAllowedSeverity,
                            Reason: readGate.Reason,
                            Evidence:
                                $"Law=Law2; {readGate.GateEvidence}; SnapshotSource={ownerSnapshot.ObservationSource}; Table={ownerSnapshot.TableName ?? "unknown"}; MatchedSnapshotFields=[{string.Join(",", matchedSnapshotFields)}]; NonEchoDomainFields={rawNonEchoDomainFieldCount}; ContainsTargetId={containsTargetId}; ElementsFound={collected.Elements.Count}; ElementsProven=0; IsIdScopedRead={isIdScopedRead}; IdentityOnlyMatch={restrictSnapshotMatchToIdentityOnly}; TableRowCount={ownerSnapshot.TableRowCount}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                            InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
                    }

                    if (!isDeclaredSharedTenantResource)
                    {
                        return new FlowLawEvaluationResult(
                            LawId: "Law2",
                            Verdict: "NotEvaluated",
                            RecommendedSeverity: MSecuritySeverity.Info,
                            Reason: readGate.Reason,
                            Evidence:
                                $"Law=Law2; {readGate.GateEvidence}; SnapshotSource={ownerSnapshot.ObservationSource}; Table={ownerSnapshot.TableName ?? "unknown"}; MatchedSnapshotFields=[{string.Join(",", matchedSnapshotFields)}]; ContainsTargetId={containsTargetId}; IsIdScopedRead={isIdScopedRead}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={readGate.Ownership.InferenceSource}",
                            InferenceSource: readGate.Ownership.InferenceSource);
                    }
                }
                else
                {
                    // 5a (P0 proof gate): A Law2 Critical read disclosure against another user/persona requires
                    // explicit owner or tenant scope columns on the target row proving the reader is outside the
                    // row's audience. Shared/unscoped rows (no owner column and no tenant column) must return
                    // NotEvaluated: SharedOrUnscopedRow rather than Critical.
                    bool isAudienceScopedRead = isSameTenantCheck
                        || !string.IsNullOrWhiteSpace(normalizedAttackerUser)
                        || !string.IsNullOrWhiteSpace(normalizedAttackerTenant);
                    List<string> rowScopeColumns = [];

                    if (isAudienceScopedRead)
                    {
                        if (!string.IsNullOrWhiteSpace(tableOwnerColumnName)
                            && !CrossTenantOwnershipResolver.IsAuditActorColumnName(tableOwnerColumnName)
                            && ownerSnapshot.ColumnValues.TryGetValue(tableOwnerColumnName, out string? rawRowOwner)
                            && !string.IsNullOrWhiteSpace(rawRowOwner))
                        {
                            string trimmedRowOwner = rawRowOwner.Trim();
                            bool readerOutsideOwner = string.IsNullOrWhiteSpace(normalizedAttackerUser)
                                || !string.Equals(trimmedRowOwner, normalizedAttackerUser, StringComparison.OrdinalIgnoreCase);
                            if (readerOutsideOwner)
                            {
                                rowScopeColumns.Add($"{tableOwnerColumnName}={trimmedRowOwner}");
                            }
                        }

                        if (entityOwnershipResolver is { HasDiscoveredUserTables: true })
                        {
                            string? snapshotTableOrEntity = ownerSnapshot.TableName ?? ownerSnapshot.EntityTypeName;
                            EntityRowOwnerResolution resolvedOwner = entityOwnershipResolver.ResolveRowOwnerFromSnapshot(
                                snapshotTableOrEntity,
                                ownerSnapshot.ColumnValues,
                                targetEntityId ?? ownerSnapshot.KeyValue);
                            if (entityOwnershipResolver.IsValidNonPkScopeFkResolution(snapshotTableOrEntity, resolvedOwner)
                                && !string.IsNullOrWhiteSpace(resolvedOwner.OwnerUserId)
                                && (string.IsNullOrWhiteSpace(normalizedAttackerUser)
                                    || !string.Equals(resolvedOwner.OwnerUserId, normalizedAttackerUser, StringComparison.OrdinalIgnoreCase)))
                            {
                                rowScopeColumns.Add($"FkChain:{resolvedOwner.ResolutionPath}={resolvedOwner.OwnerUserId}");
                            }
                        }

                        if (ownerHasTenantColumn
                            && !string.IsNullOrWhiteSpace(tableTenantColumnName)
                            && !string.IsNullOrWhiteSpace(victimStoredTenant))
                        {
                            bool readerOutsideTenant = !string.IsNullOrWhiteSpace(normalizedAttackerTenant)
                                && !string.Equals(victimStoredTenant, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase);
                            if (readerOutsideTenant)
                            {
                                rowScopeColumns.Add($"{tableTenantColumnName}={victimStoredTenant}");
                            }
                        }

                        if (rowScopeColumns.Count == 0 && appProvenUserFilters is { Count: > 0 })
                        {
                            string normSnapTable = CrossTenantOwnershipResolver.NormalizeTableOrEntityName(ownerSnapshot.TableName);
                            string normSnapEntity = CrossTenantOwnershipResolver.NormalizeTableOrEntityName(ownerSnapshot.EntityTypeName);
                            foreach (ObservedUserOwnershipFilterProof sqlProof in appProvenUserFilters)
                            {
                                if (string.IsNullOrWhiteSpace(sqlProof.TableName)
                                    || string.IsNullOrWhiteSpace(sqlProof.UserColumnName)
                                    || CrossTenantOwnershipResolver.IsAuditActorColumnName(sqlProof.UserColumnName))
                                {
                                    continue;
                                }

                                string normProofTable = CrossTenantOwnershipResolver.NormalizeTableOrEntityName(sqlProof.TableName);
                                if (string.Equals(normProofTable, normSnapTable, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(normProofTable, normSnapEntity, StringComparison.OrdinalIgnoreCase))
                                {
                                    string? colVal = ownerSnapshot.ColumnValues.TryGetValue(sqlProof.UserColumnName, out string? v)
                                        ? v?.Trim()
                                        : null;
                                    bool notAttackerOwn = string.IsNullOrWhiteSpace(colVal)
                                        || string.IsNullOrWhiteSpace(normalizedAttackerUser)
                                        || !string.Equals(colVal, normalizedAttackerUser, StringComparison.OrdinalIgnoreCase);
                                    if (notAttackerOwn)
                                    {
                                        rowScopeColumns.Add($"SqlUserFilter:{sqlProof.UserColumnName}={colVal ?? normalizedVictimUser ?? "owner"}");
                                    }
                                }
                            }
                        }

                        if (rowScopeColumns.Count == 0)
                        {
                            return new FlowLawEvaluationResult(
                                LawId: "Law2",
                                Verdict: "NotEvaluated",
                                RecommendedSeverity: MSecuritySeverity.Info,
                                Reason: "SharedOrUnscopedRow",
                                Evidence:
                                    $"Law=Law2; SnapshotSource={ownerSnapshot.ObservationSource}; Table={ownerSnapshot.TableName ?? "unknown"}; RowScopeColumns=[none]; ReaderUserId={normalizedAttackerUser ?? "unknown"}; ReaderTenantId={normalizedAttackerTenant ?? "unknown"}; MatchedSnapshotFields=[{string.Join(",", matchedSnapshotFields)}]; TargetEntityId={targetEntityId ?? "none"}; IsIdScopedRead={isIdScopedRead}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
                        }
                    }

                    string scopeEvidence = rowScopeColumns.Count > 0
                        ? $"RowScopeColumns=[{string.Join(",", rowScopeColumns)}]; ReaderUserId={normalizedAttackerUser ?? "unknown"}; ReaderTenantId={normalizedAttackerTenant ?? "unknown"}; "
                        : string.Empty;

                    return new FlowLawEvaluationResult(
                        LawId: "Law2",
                        Verdict: "ConfirmedFail",
                        RecommendedSeverity: MSecuritySeverity.Critical,
                        Reason: "UnauthorizedDisclosureConfirmedBySnapshot",
                        Evidence:
                            $"Law=Law2; {scopeEvidence}SnapshotSource={ownerSnapshot.ObservationSource}; Table={ownerSnapshot.TableName ?? "unknown"}; MatchedSnapshotFields=[{string.Join(",", matchedSnapshotFields)}]; NonEchoDomainFields={rawNonEchoDomainFieldCount}; ContainsTargetId={containsTargetId}; ElementsFound={collected.Elements.Count}; ElementsProven=0; IsIdScopedRead={isIdScopedRead}; IdentityOnlyMatch={restrictSnapshotMatchToIdentityOnly}; TableRowCount={ownerSnapshot.TableRowCount}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                        InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
                }
            }

            if (containsTargetId && rawNonEchoDomainFieldCount >= 1)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "SuspectedFail",
                    RecommendedSeverity: MSecuritySeverity.High,
                    Reason: "UnauthorizedDisclosureSuspectedNoSnapshotMatch",
                    Evidence:
                        $"Law=Law2; SnapshotFound={ownerSnapshot?.Found ?? false}; NonEchoDomainFields={rawNonEchoDomainFieldCount}; ContainsTargetId=True; ElementsFound={collected.Elements.Count}; ElementsProven=0; IsIdScopedRead={isIdScopedRead}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            // Step 2 (B1 + B2 + B3 + C1 Positive-Proof Per-Element Rule):
            // Compare stored tenant value vs stored tenant value (NOT blindly against token),
            // verify EVERY element across ALL arrays and nested objects with IDs, and require
            // ElementsProven == ElementsFound (plus attacker baseline presence when requested) for Pass.
            string? effectiveAttackerStoredTenant = null;
            bool tenantKeyMappingUnproven = false;
            if (!string.IsNullOrWhiteSpace(attackerStoredTenantFromBaseline))
            {
                // B1 Rule 1 (Primary): Stored tenant value from attacker's own created baseline row.
                effectiveAttackerStoredTenant = attackerStoredTenantFromBaseline;
            }
            else if (!string.IsNullOrWhiteSpace(victimStoredTenant) && !string.IsNullOrWhiteSpace(normalizedVictimTenant))
            {
                // B1 Rule 5 (Secondary): Token fallback permitted ONLY when victim's token matches victim's stored tenant 1:1.
                if (string.Equals(victimStoredTenant, normalizedVictimTenant, StringComparison.OrdinalIgnoreCase))
                {
                    effectiveAttackerStoredTenant = normalizedAttackerTenant;
                }
                else
                {
                    tenantKeyMappingUnproven = true;
                    effectiveAttackerStoredTenant = null;
                }
            }
            else if (string.IsNullOrWhiteSpace(victimStoredTenant))
            {
                effectiveAttackerStoredTenant = normalizedAttackerTenant;
            }

            List<(string ElementId, string RowTenant, string? TableName, string ObservationSource)> victimTenantRows = [];
            List<(string ElementId, string RowTenant, string? TableName, string ObservationSource)> thirdPartyTenantRows = [];
            List<JsonElement> inconclusiveElements = [];
            int elementsFound = collected.Elements.Count;
            int elementsProven = 0;
            int confirmedAttackerOwnedCount = 0;
            int dbVerifiedAttackerOwnedCount = 0;
            int knownIdAttackerOwnedCount = 0;
            int nestedLookupProvenCount = 0;
            int declaredSharedRowCount = 0;
            int ambiguousIdentityCount = 0;
            bool sawTenantKeyMappingUnproven = false;

            for (int elemIdx = 0; elemIdx < collected.Elements.Count; elemIdx++)
            {
                VerifiablePayloadElement elem = collected.Elements[elemIdx];
                bool classifiedByDb = false;

                if (returnedElementSnapshots is { Count: > 0 } && elem.ExtractedIds.Count > 0)
                {
                    foreach (string elementId in elem.ExtractedIds)
                    {
                        bool foundSnap = returnedElementSnapshots.TryGetValue(
                                BuildElementScopedSnapshotKey(elemIdx, elementId),
                                out FlowEntityRowSnapshot? rowSnap)
                            || returnedElementSnapshots.TryGetValue(elementId, out rowSnap);
                        if (!foundSnap || rowSnap is null || !rowSnap.Found)
                        {
                            continue;
                        }

                        // C1 defense: non-GUID snapshot match MUST corroborate at least one direct non-ID property.
                        if (!IsGuidIdentifier(elementId))
                        {
                            string? rowSnapPkCol = ResolveSnapshotPrimaryKeyColumnName(rowSnap, elementId);
                            if (!ElementCorroboratesSnapshotRow(elem.Element, rowSnap, rowSnapPkCol))
                            {
                                continue;
                            }
                        }

                        bool isSameTableAsOwner = ownerSnapshot is { Found: true }
                            && !string.IsNullOrWhiteSpace(ownerSnapshot.TableName)
                            && !string.IsNullOrWhiteSpace(rowSnap.TableName)
                            && string.Equals(ownerSnapshot.TableName, rowSnap.TableName, StringComparison.OrdinalIgnoreCase);

                        string? preferredTenantCol = isSameTableAsOwner
                            || (!string.IsNullOrWhiteSpace(tableTenantColumnName) && rowSnap.ColumnValues.ContainsKey(tableTenantColumnName))
                            ? (isSameTableAsOwner ? (resolvedDirectTenantColumn ?? tableTenantColumnName) : tableTenantColumnName)
                            : null;
                        bool snapHasTenantColumn;
                        string? rowTenant;
                        if (isCrossTenantCheck && isSameTableAsOwner && (!string.IsNullOrWhiteSpace(resolvedParentFkKey) || !string.IsNullOrWhiteSpace(resolvedLinkTableName)))
                        {
                            snapHasTenantColumn = CrossTenantOwnershipResolver.TryReadEffectiveRowTenant(
                                rowSnap,
                                preferredDirectTenantColumn: resolvedDirectTenantColumn,
                                expectedTenantValue: victimStoredTenant ?? normalizedVictimTenant ?? effectiveAttackerStoredTenant ?? normalizedAttackerTenant,
                                excludedUserValue: normalizedVictimUser,
                                out rowTenant,
                                preferredParentFkKey: resolvedParentFkKey,
                                preferredLinkTableName: resolvedLinkTableName,
                                scannerWrittenColumns: scannerWrittenColumns);
                        }
                        else
                        {
                            snapHasTenantColumn = TryResolveSnapshotColumn(
                                rowSnap,
                                preferredTenantCol,
                                TenantIdentityFieldNames,
                                out rowTenant,
                                preferredMatchValue: normalizedVictimTenant,
                                excludedMatchValue: normalizedVictimUser);

                            if (!snapHasTenantColumn)
                            {
                                snapHasTenantColumn = CrossTenantOwnershipResolver.TryReadEffectiveRowTenant(
                                    rowSnap,
                                    preferredDirectTenantColumn: null,
                                    expectedTenantValue: victimStoredTenant ?? normalizedVictimTenant ?? effectiveAttackerStoredTenant ?? normalizedAttackerTenant,
                                    excludedUserValue: normalizedVictimUser,
                                    out rowTenant,
                                    preferredParentFkKey: isSameTableAsOwner ? resolvedParentFkKey : null,
                                    preferredLinkTableName: isSameTableAsOwner ? resolvedLinkTableName : null,
                                    scannerWrittenColumns: scannerWrittenColumns);
                            }
                        }

                        string? preferredOwnerCol = isSameTableAsOwner
                            || (!string.IsNullOrWhiteSpace(tableOwnerColumnName) && rowSnap.ColumnValues.ContainsKey(tableOwnerColumnName))
                            ? tableOwnerColumnName
                            : null;
                        bool snapHasOwnerColumn = TryResolveSnapshotColumn(
                            rowSnap,
                            preferredOwnerCol,
                            OwnerUserIdentityFieldNames,
                            out string? rowOwner,
                            preferredMatchValue: normalizedVictimUser,
                            excludedMatchValue: normalizedVictimTenant);

                        // B2 Rule 3 + C1: Nested object OR secondary-array lookup row in a tenantless global lookup table does not block Pass.
                        bool isGlobalLookupElement = !snapHasTenantColumn
                            && (isCrossTenantCheck || !canUseUserOwnership || !snapHasOwnerColumn)
                            && (elem.IsNested
                                || (elem.IsFromSecondaryArray && !isSameTableAsOwner));
                        if (isGlobalLookupElement)
                        {
                            elementsProven++;
                            nestedLookupProvenCount++;
                            classifiedByDb = true;
                            break;
                        }

                        if (isCrossTenantCheck && snapHasTenantColumn)
                        {
                            if (rowTenant is null)
                            {
                                // Empty/NULL tenant column in a tenant-scoped table -> Inconclusive (0 Fail, 0 Pass).
                                inconclusiveElements.Add(elem.Element);
                            }
                            else if (tenantKeyMappingUnproven)
                            {
                                // B1 Rule 5: Token-to-DB tenant key mapping unproven without attacker baseline row.
                                sawTenantKeyMappingUnproven = true;
                                inconclusiveElements.Add(elem.Element);
                            }
                            else if (!string.IsNullOrWhiteSpace(effectiveAttackerStoredTenant)
                                && string.Equals(rowTenant, effectiveAttackerStoredTenant, StringComparison.OrdinalIgnoreCase))
                            {
                                // B1 Rule 3: Verified attacker-tenant row.
                                confirmedAttackerOwnedCount++;
                                dbVerifiedAttackerOwnedCount++;
                                elementsProven++;
                            }
                            else if (!string.IsNullOrWhiteSpace(victimStoredTenant)
                                && string.Equals(rowTenant, victimStoredTenant, StringComparison.OrdinalIgnoreCase)
                                && !string.Equals(victimStoredTenant, effectiveAttackerStoredTenant, StringComparison.OrdinalIgnoreCase))
                            {
                                // B1 Rule 2: Victim-tenant row disclosed.
                                if (isDeclaredSharedTenantResource)
                                {
                                    declaredSharedRowCount++;
                                    elementsProven++;
                                }
                                else
                                {
                                    victimTenantRows.Add((elementId, rowTenant, rowSnap.TableName, rowSnap.ObservationSource));
                                }
                            }
                            else
                            {
                                // B1 Rule 4: Third-party tenant value (system tenant or unrelated tenant).
                                if (isDeclaredSharedTenantResource)
                                {
                                    declaredSharedRowCount++;
                                    elementsProven++;
                                }
                                else
                                {
                                    thirdPartyTenantRows.Add((elementId, rowTenant, rowSnap.TableName, rowSnap.ObservationSource));
                                }
                            }

                            classifiedByDb = true;
                            break;
                        }

                        if (!isCrossTenantCheck && canUseUserOwnership && snapHasOwnerColumn)
                        {
                            if (!string.IsNullOrWhiteSpace(rowOwner)
                                && string.Equals(rowOwner, normalizedAttackerUser, StringComparison.OrdinalIgnoreCase))
                            {
                                confirmedAttackerOwnedCount++;
                                dbVerifiedAttackerOwnedCount++;
                                elementsProven++;
                            }
                            else
                            {
                                bool isVictimOwner = !string.IsNullOrWhiteSpace(normalizedVictimUser)
                                    && !string.IsNullOrWhiteSpace(rowOwner)
                                    && string.Equals(rowOwner, normalizedVictimUser, StringComparison.OrdinalIgnoreCase);
                                if (!isVictimOwner
                                    && attackerKnownEntityIds is { Count: > 0 }
                                    && attackerKnownEntityIds.Contains(elementId))
                                {
                                    confirmedAttackerOwnedCount++;
                                    knownIdAttackerOwnedCount++;
                                    elementsProven++;
                                }
                                else
                                {
                                    inconclusiveElements.Add(elem.Element);
                                }
                            }

                            classifiedByDb = true;
                            break;
                        }
                    }
                }

                if (!classifiedByDb)
                {
                    ElementOwnershipBucket bucket = ClassifyJsonElementOwnership(
                        elem.Element,
                        attackerKnownEntityIds,
                        attackerTenantId,
                        attackerUserId,
                        effectiveVictimTenantId,
                        effectiveVictimUserId,
                        targetEntityId);

                    switch (bucket)
                    {
                        case ElementOwnershipBucket.ConfirmedAttackerOwned:
                            confirmedAttackerOwnedCount++;
                            knownIdAttackerOwnedCount++;
                            elementsProven++;
                            break;
                        case ElementOwnershipBucket.CallerIdentityOnlyAmbiguous:
                            ambiguousIdentityCount++;
                            break;
                        default:
                            inconclusiveElements.Add(elem.Element);
                            break;
                    }
                }
            }

            // Priority 1 (B1 Rule 2): Database-verified victim-tenant rows disclosed to the attacker.
            if (victimTenantRows.Count > 0)
            {
                List<string> foreignRowIds = victimTenantRows
                    .Select(static r => r.ElementId)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                List<string> foreignTenantValues = victimTenantRows
                    .Select(static r => r.RowTenant)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                string foreignSnapshotSource = victimTenantRows[0].ObservationSource;
                string foreignTableName = victimTenantRows[0].TableName ?? ownerSnapshot?.TableName ?? "unknown";

                if (isCrossTenantCheck)
                {
                    CrossTenantGateDecision foreignRowGate = CrossTenantVerdictGate.EvaluateRead(
                        ownerSnapshot: ownerSnapshot,
                        hasExactRowIdentityOrCanaryProof: true,
                        victimTenantId: normalizedVictimTenant,
                        ownerCreatedStoredTenant: ownerCreatedStoredTenant,
                        attackerTenantId: normalizedAttackerTenant,
                        isSingleTenantProfile: isSingleTenantProfile,
                        isDeclaredSharedTenantResource: isDeclaredSharedTenantResource,
                        ownerCreatedBaselineSnapshot: ownerCreatedBaselineSnapshot,
                        attackerBaselineSnapshot: attackerBaselineSnapshot,
                        victimUserId: normalizedVictimUser,
                        targetEntityId: targetEntityId,
                        approvedReason: "ForeignTenantRowDisclosed",
                        scannerWrittenColumns: scannerWrittenColumns,
                        appProvenParentTenantFilters: appProvenParentTenantFilters,
                        declaredParentTenantOwnershipPaths: declaredParentTenantOwnershipPaths,
                        attackerUserId: normalizedAttackerUser,
                        attackerBaselineEntityId: attackerBaselineEntityId);

                    if (!foreignRowGate.AllowFinding)
                    {
                        return new FlowLawEvaluationResult(
                            LawId: "Law2",
                            Verdict: "NotEvaluated",
                            RecommendedSeverity: MSecuritySeverity.Info,
                            Reason: foreignRowGate.Reason,
                            Evidence:
                                $"Law=Law2; {foreignRowGate.GateEvidence}; SnapshotSource={foreignSnapshotSource}; Table={foreignTableName}; ForeignTenantRowIds=[{string.Join(",", foreignRowIds)}]; TargetEntityId={targetEntityId ?? "none"}; IsIdScopedRead={isIdScopedRead}; InferenceSource={foreignRowGate.Ownership.InferenceSource}",
                            InferenceSource: foreignRowGate.Ownership.InferenceSource);
                    }

                    return new FlowLawEvaluationResult(
                        LawId: "Law2",
                        Verdict: foreignRowGate.Verdict,
                        RecommendedSeverity: foreignRowGate.MaxAllowedSeverity,
                        Reason: foreignRowGate.Reason,
                        Evidence:
                            $"Law=Law2; {foreignRowGate.GateEvidence}; SnapshotSource={foreignSnapshotSource}; Table={foreignTableName}; ElementsFound={elementsFound}; ElementsProven={elementsProven}; ForeignTenantRowIds=[{string.Join(",", foreignRowIds)}]; ForeignTenantValues=[{string.Join(",", foreignTenantValues)}]; VictimStoredTenant={victimStoredTenant ?? "none"}; AttackerStoredTenant={effectiveAttackerStoredTenant ?? "none"}; AttackerTenantId={normalizedAttackerTenant ?? "none"}; TargetEntityId={targetEntityId ?? "none"}; IsIdScopedRead={isIdScopedRead}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                        InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
                }

                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "ConfirmedFail",
                    RecommendedSeverity: MSecuritySeverity.Critical,
                    Reason: "ForeignTenantRowDisclosed",
                    Evidence:
                        $"Law=Law2; SnapshotSource={foreignSnapshotSource}; Table={foreignTableName}; ElementsFound={elementsFound}; ElementsProven={elementsProven}; ForeignTenantRowIds=[{string.Join(",", foreignRowIds)}]; ForeignTenantValues=[{string.Join(",", foreignTenantValues)}]; VictimStoredTenant={victimStoredTenant ?? "none"}; AttackerStoredTenant={effectiveAttackerStoredTenant ?? "none"}; AttackerTenantId={normalizedAttackerTenant ?? "none"}; TargetEntityId={targetEntityId ?? "none"}; IsIdScopedRead={isIdScopedRead}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                    InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
            }

            // Priority 1b (D1 Rules 1 & 2a): Check victim-tenant exclusive string matches (including ID-less nested objects
            // and flat projected fields) when no PK-backed foreign row already triggered Priority 1.
            // Rule 2a: Raise ConfirmedFail (Critical) ONLY when a matched value was scanner-generated for the victim row.
            // Rule 1: Any unproven string-only match MUST return NotEvaluated (VictimValueMatchUnproven) — never Fail and never Pass.
            if (!isDeclaredSharedTenantResource)
            {
                List<VictimTenantStringMatch> filteredMatches = [];
                HashSet<string> seenMatchKeys = new(StringComparer.OrdinalIgnoreCase);

                if (victimTenantStringMatches is { Count: > 0 })
                {
                    foreach (VictimTenantStringMatch match in victimTenantStringMatches)
                    {
                        if (string.IsNullOrWhiteSpace(match.Value))
                        {
                            continue;
                        }

                        string trimmedVal = match.Value.Trim();
                        if (trimmedVal.Length < 6 || excludedSnapshotValues.Contains(trimmedVal))
                        {
                            continue;
                        }

                        string colName = string.IsNullOrWhiteSpace(match.ColumnName) ? "unknown" : match.ColumnName.Trim();
                        if (seenMatchKeys.Add($"{colName}\u001F{trimmedVal}"))
                        {
                            filteredMatches.Add(new VictimTenantStringMatch(trimmedVal, colName));
                        }
                    }
                }
                else if (victimTenantExclusiveTableValues is { Count: > 0 })
                {
                    HashSet<string> responseStrings = new(StringComparer.OrdinalIgnoreCase);
                    CollectAllResponseStrings(payload, responseStrings, depth: 0);

                    foreach (string candidate in responseStrings)
                    {
                        if (candidate.Length < 6 || excludedSnapshotValues.Contains(candidate))
                        {
                            continue;
                        }

                        if (victimTenantExclusiveTableValues.Contains(candidate)
                            && seenMatchKeys.Add($"unknown\u001F{candidate}"))
                        {
                            filteredMatches.Add(new VictimTenantStringMatch(candidate, "unknown"));
                        }
                    }
                }

                if (filteredMatches.Count > 0)
                {
                    List<VictimTenantStringMatch> scannerProvenMatches = [];
                    if (victimExclusiveFieldValues is { Count: > 0 })
                    {
                        foreach (VictimTenantStringMatch match in filteredMatches)
                        {
                            if (victimExclusiveFieldValues.Contains(match.Value))
                            {
                                scannerProvenMatches.Add(match);
                            }
                        }
                    }

                    if (scannerProvenMatches.Count > 0)
                    {
                        List<string> provenValues = scannerProvenMatches
                            .Select(static m => m.Value)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .OrderBy(static v => v, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        List<string> provenColumns = scannerProvenMatches
                            .Select(static m => m.ColumnName)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .OrderBy(static c => c, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        if (isCrossTenantCheck)
                        {
                            CrossTenantGateDecision contentGate = CrossTenantVerdictGate.EvaluateRead(
                                ownerSnapshot: ownerSnapshot,
                                hasExactRowIdentityOrCanaryProof: scannerProvenMatches.Count > 0,
                                victimTenantId: normalizedVictimTenant,
                                ownerCreatedStoredTenant: ownerCreatedStoredTenant,
                                attackerTenantId: normalizedAttackerTenant,
                                isSingleTenantProfile: isSingleTenantProfile,
                                isDeclaredSharedTenantResource: isDeclaredSharedTenantResource,
                                ownerCreatedBaselineSnapshot: ownerCreatedBaselineSnapshot,
                                attackerBaselineSnapshot: attackerBaselineSnapshot,
                                victimUserId: normalizedVictimUser,
                                targetEntityId: targetEntityId,
                                approvedReason: "VictimTenantRowContentDisclosed",
                                scannerWrittenColumns: scannerWrittenColumns,
                                appProvenParentTenantFilters: appProvenParentTenantFilters,
                                declaredParentTenantOwnershipPaths: declaredParentTenantOwnershipPaths,
                                attackerUserId: normalizedAttackerUser,
                                attackerBaselineEntityId: attackerBaselineEntityId);

                            if (!contentGate.AllowFinding)
                            {
                                return new FlowLawEvaluationResult(
                                    LawId: "Law2",
                                    Verdict: "NotEvaluated",
                                    RecommendedSeverity: MSecuritySeverity.Info,
                                    Reason: contentGate.Reason,
                                    Evidence:
                                        $"Law=Law2; {contentGate.GateEvidence}; SnapshotSource={ownerSnapshot?.ObservationSource ?? "EfModelAndSql"}; Table={ownerSnapshot?.TableName ?? "unknown"}; MatchedVictimTenantValues=[{string.Join(",", provenValues.Take(10))}]; MatchedVictimTenantColumns=[{string.Join(",", provenColumns.Take(10))}]; ElementsFound={elementsFound}; ElementsProven={elementsProven}; IsIdScopedRead={isIdScopedRead}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={contentGate.Ownership.InferenceSource}",
                                    InferenceSource: contentGate.Ownership.InferenceSource);
                            }

                            return new FlowLawEvaluationResult(
                                LawId: "Law2",
                                Verdict: contentGate.Verdict,
                                RecommendedSeverity: contentGate.MaxAllowedSeverity,
                                Reason: contentGate.Reason,
                                Evidence:
                                    $"Law=Law2; {contentGate.GateEvidence}; SnapshotSource={ownerSnapshot?.ObservationSource ?? "EfModelAndSql"}; Table={ownerSnapshot?.TableName ?? "unknown"}; MatchedVictimTenantValues=[{string.Join(",", provenValues.Take(10))}]; MatchedVictimTenantColumns=[{string.Join(",", provenColumns.Take(10))}]; ElementsFound={elementsFound}; ElementsProven={elementsProven}; IsIdScopedRead={isIdScopedRead}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
                        }

                        return new FlowLawEvaluationResult(
                            LawId: "Law2",
                            Verdict: "ConfirmedFail",
                            RecommendedSeverity: MSecuritySeverity.Critical,
                            Reason: "VictimTenantRowContentDisclosed",
                            Evidence:
                                $"Law=Law2; SnapshotSource={ownerSnapshot?.ObservationSource ?? "EfModelAndSql"}; Table={ownerSnapshot?.TableName ?? "unknown"}; MatchedVictimTenantValues=[{string.Join(",", provenValues.Take(10))}]; MatchedVictimTenantColumns=[{string.Join(",", provenColumns.Take(10))}]; ElementsFound={elementsFound}; ElementsProven={elementsProven}; IsIdScopedRead={isIdScopedRead}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                            InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
                    }

                    List<string> matchedValues = filteredMatches
                        .Select(static m => m.Value)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(static v => v, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    List<string> matchedColumns = filteredMatches
                        .Select(static m => m.ColumnName)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(static c => c, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    return new FlowLawEvaluationResult(
                        LawId: "Law2",
                        Verdict: "NotEvaluated",
                        RecommendedSeverity: MSecuritySeverity.Info,
                        Reason: "VictimValueMatchUnproven",
                        Evidence:
                            $"Law=Law2; SnapshotSource={ownerSnapshot?.ObservationSource ?? "EfModelAndSql"}; Table={ownerSnapshot?.TableName ?? "unknown"}; MatchedVictimTenantValues=[{string.Join(",", matchedValues.Take(10))}]; MatchedVictimTenantColumns=[{string.Join(",", matchedColumns.Take(10))}]; ElementsFound={elementsFound}; ElementsProven={elementsProven}; IsIdScopedRead={isIdScopedRead}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                        InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
                }
            }

            // Priority 2: ID-scoped reads NEVER emit Pass via element filtering.
            if (isIdScopedRead)
            {
                if (confirmedAttackerOwnedCount > 0 || ambiguousIdentityCount > 0)
                {
                    return new FlowLawEvaluationResult(
                        LawId: "Law2",
                        Verdict: "NotEvaluated",
                        RecommendedSeverity: MSecuritySeverity.Info,
                        Reason: "OwnershipAmbiguous",
                        Evidence:
                            $"Law=Law2; ElementsFound={elementsFound}; ElementsProven={elementsProven}; AmbiguousIdentityElements={ambiguousIdentityCount}; ConfirmedAttackerElements={confirmedAttackerOwnedCount}; RemainingElements={inconclusiveElements.Count}; IsIdScopedRead=True; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                        InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
                }

                if (ownerSnapshot is { Found: true })
                {
                    return new FlowLawEvaluationResult(
                        LawId: "Law2",
                        Verdict: "NotEvaluated",
                        RecommendedSeverity: MSecuritySeverity.Info,
                        Reason: "NoVictimEvidenceInResponse",
                        Evidence:
                            $"Law=Law2; SnapshotSource={ownerSnapshot.ObservationSource}; Table={ownerSnapshot.TableName ?? "unknown"}; ElementsFound={elementsFound}; ElementsProven={elementsProven}; MatchedSnapshotFields=[]; ContainsTargetId=False; ConfirmedAttackerElements={confirmedAttackerOwnedCount}; RemainingElements={inconclusiveElements.Count}; IsIdScopedRead=True; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                        InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
                }

                int idScopedDomainFieldCount = CountGenuineDomainFieldsInElements(inconclusiveElements, excludedSnapshotValues);
                if (idScopedDomainFieldCount >= 2)
                {
                    return new FlowLawEvaluationResult(
                        LawId: "Law2",
                        Verdict: "SuspectedFail",
                        RecommendedSeverity: MSecuritySeverity.High,
                        Reason: "UnauthorizedDisclosureSuspectedNoSnapshotMatch",
                        Evidence:
                            $"Law=Law2; SnapshotFound=False; ElementsFound={elementsFound}; ElementsProven={elementsProven}; NonEchoDomainFields={idScopedDomainFieldCount}; ContainsTargetId=False; ConfirmedAttackerElements={confirmedAttackerOwnedCount}; IsIdScopedRead=True; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                        InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
                }

                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "InsufficientDisclosureEvidence",
                    Evidence:
                        $"Law=Law2; SnapshotFound=False; ElementsFound={elementsFound}; ElementsProven={elementsProven}; NonEchoDomainFields={idScopedDomainFieldCount}; ContainsTargetId=False; ConfirmedAttackerElements={confirmedAttackerOwnedCount}; IsIdScopedRead=True; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            // Priority 3 (B1 Rule 5): Token-to-DB tenant key mapping unproven without attacker baseline row.
            if (sawTenantKeyMappingUnproven)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "TenantKeyMappingUnproven",
                    Evidence:
                        $"Law=Law2; VictimTokenTenant={normalizedVictimTenant ?? "none"}; VictimStoredTenant={victimStoredTenant ?? "none"}; ElementsFound={elementsFound}; ElementsProven={elementsProven}; IsIdScopedRead=False; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            // Priority 4 (B1 Rule 4): Third-party tenant rows returned (ambiguous between shared/system vs disclosure).
            if (thirdPartyTenantRows.Count > 0)
            {
                List<string> thirdPartyRowIds = thirdPartyTenantRows
                    .Select(static r => r.ElementId)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                List<string> thirdPartyTenantValues = thirdPartyTenantRows
                    .Select(static r => r.RowTenant)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                string thirdPartySnapshotSource = thirdPartyTenantRows[0].ObservationSource;
                string thirdPartyTableName = thirdPartyTenantRows[0].TableName ?? ownerSnapshot?.TableName ?? "unknown";

                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "ThirdPartyTenantRow",
                    Evidence:
                        $"Law=Law2; SnapshotSource={thirdPartySnapshotSource}; Table={thirdPartyTableName}; ThirdPartyTenantRowIds=[{string.Join(",", thirdPartyRowIds)}]; ThirdPartyTenantValues=[{string.Join(",", thirdPartyTenantValues)}]; VictimStoredTenant={victimStoredTenant ?? "none"}; AttackerStoredTenant={effectiveAttackerStoredTenant ?? "none"}; ElementsFound={elementsFound}; ElementsProven={elementsProven}; IsIdScopedRead=False; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                    InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
            }

            // Priority 5 (B2 Rule 5): Payload exceeded max unique element lookups — never emit Pass.
            if (maxElementLookups > 0 && collected.TotalUniqueExtractedIds > maxElementLookups)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "ElementLookupLimitExceeded",
                    Evidence:
                        $"Law=Law2; TotalUniqueExtractedIds={collected.TotalUniqueExtractedIds}; MaxElementLookups={maxElementLookups}; ElementsFound={elementsFound}; ElementsProven={elementsProven}; IsIdScopedRead=False; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            // Priority 6 (B2 Rule 4 + B3): Pass ONLY when EVERY discovered element is positively proven
            // AND (when required) the attacker's created baseline row is present in the response.
            if (elementsFound > 0
                && elementsProven == elementsFound
                && ambiguousIdentityCount == 0
                && inconclusiveElements.Count == 0)
            {
                if (requireAttackerBaselineForCollectionPass
                    && (string.IsNullOrWhiteSpace(attackerBaselineEntityId)
                        || !collected.AllExtractedIds.Contains(attackerBaselineEntityId.Trim())))
                {
                    return CreateAttackerBaselineMissingResult(
                        targetEntityId,
                        attackerBaselineEntityId,
                        emptyResponseOrCollection: false,
                        elementsFound: elementsFound,
                        elementsProven: elementsProven);
                }

                if (declaredSharedRowCount > 0 && confirmedAttackerOwnedCount < elementsFound)
                {
                    return new FlowLawEvaluationResult(
                        LawId: "Law2",
                        Verdict: "Pass",
                        RecommendedSeverity: MSecuritySeverity.Info,
                        Reason: "DeclaredSharedTenantResource",
                        Evidence:
                            $"Law=Law2; Scope=RowsWithId; ElementsFound={elementsFound}; ElementsProven={elementsProven}; DeclaredSharedElements={declaredSharedRowCount}; ConfirmedAttackerElements={confirmedAttackerOwnedCount}; NestedLookupElements={nestedLookupProvenCount}; DeclaredSharedTenantResource=True; IsIdScopedRead=False; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.DeclaredRequirement}",
                        InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement);
                }

                bool hasDbVerification = dbVerifiedAttackerOwnedCount > 0 || nestedLookupProvenCount > 0;
                string passReason = hasDbVerification && knownIdAttackerOwnedCount < elementsFound
                    ? "AllReturnedRowsVerifiedAttackerTenant"
                    : "OnlyAttackerOwnedEntitiesReturned";
                string passSource = hasDbVerification
                    ? SecurityFlowInferenceSources.EfModelAndSql
                    : SecurityFlowInferenceSources.ObservedRuntime;
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "Pass",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: passReason,
                    Evidence:
                        $"Law=Law2; Scope=RowsWithId; ElementsFound={elementsFound}; ElementsProven={elementsProven}; ConfirmedAttackerElements={confirmedAttackerOwnedCount}; DbVerifiedAttackerElements={dbVerifiedAttackerOwnedCount}; KnownIdAttackerElements={knownIdAttackerOwnedCount}; NestedLookupElements={nestedLookupProvenCount}; ExcludedAttackerElements={confirmedAttackerOwnedCount}; AmbiguousIdentityElements=0; RemainingElements=0; IsIdScopedRead=False; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={passSource}",
                    InferenceSource: passSource);
            }

            // Priority 7: All unconfirmed elements had caller identity claims only (keeps P1 & P3 exact).
            if (ambiguousIdentityCount > 0 && inconclusiveElements.Count == 0)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "OwnershipAmbiguous",
                    Evidence:
                        $"Law=Law2; ElementsFound={elementsFound}; ElementsProven={elementsProven}; AmbiguousIdentityElements={ambiguousIdentityCount}; ConfirmedAttackerElements={confirmedAttackerOwnedCount}; RemainingElements=0; IsIdScopedRead=False; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            // Priority 8: Collection payload with unprovable elements (keeps P4, P7, P9, P10 exact).
            if (isCollectionPayload)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "VictimPresenceUnprovable",
                    Evidence:
                        $"Law=Law2; IdentityOnlyMatch={restrictSnapshotMatchToIdentityOnly}; IsCollectionPayload=True; PositiveOwnershipProofComplete=False; ElementsFound={elementsFound}; ElementsProven={elementsProven}; ConfirmedAttackerElements={confirmedAttackerOwnedCount}; DbVerifiedAttackerElements={dbVerifiedAttackerOwnedCount}; NestedLookupElements={nestedLookupProvenCount}; AmbiguousIdentityElements={ambiguousIdentityCount}; RemainingElements={inconclusiveElements.Count}; MatchedSnapshotFields=[]; ContainsTargetId=False; IsIdScopedRead=False; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            // Priority 9: Single non-ID-scoped object fallback.
            if (ambiguousIdentityCount > 0)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "OwnershipAmbiguous",
                    Evidence:
                        $"Law=Law2; ElementsFound={elementsFound}; ElementsProven={elementsProven}; AmbiguousIdentityElements={ambiguousIdentityCount}; ConfirmedAttackerElements={confirmedAttackerOwnedCount}; RemainingElements={inconclusiveElements.Count}; IsIdScopedRead=False; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            if (ownerSnapshot is { Found: true })
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "NoVictimEvidenceInResponse",
                    Evidence:
                        $"Law=Law2; SnapshotSource={ownerSnapshot.ObservationSource}; Table={ownerSnapshot.TableName ?? "unknown"}; ElementsFound={elementsFound}; ElementsProven={elementsProven}; MatchedSnapshotFields=[]; ContainsTargetId=False; ConfirmedAttackerElements={confirmedAttackerOwnedCount}; RemainingElements={inconclusiveElements.Count}; IsIdScopedRead=False; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            int nonEchoDomainFieldCount = CountGenuineDomainFieldsInElements(inconclusiveElements, excludedSnapshotValues);
            if (nonEchoDomainFieldCount >= 2)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law2",
                    Verdict: "SuspectedFail",
                    RecommendedSeverity: MSecuritySeverity.High,
                    Reason: "UnauthorizedDisclosureSuspectedNoSnapshotMatch",
                    Evidence:
                        $"Law=Law2; SnapshotFound=False; ElementsFound={elementsFound}; ElementsProven={elementsProven}; NonEchoDomainFields={nonEchoDomainFieldCount}; ContainsTargetId=False; ConfirmedAttackerElements={confirmedAttackerOwnedCount}; IsIdScopedRead=False; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            return new FlowLawEvaluationResult(
                LawId: "Law2",
                Verdict: "NotEvaluated",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "InsufficientDisclosureEvidence",
                Evidence:
                    $"Law=Law2; SnapshotFound=False; ElementsFound={elementsFound}; ElementsProven={elementsProven}; NonEchoDomainFields={nonEchoDomainFieldCount}; ContainsTargetId=False; ConfirmedAttackerElements={confirmedAttackerOwnedCount}; IsIdScopedRead=False; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[FlowDataStateOracle] Failed parsing attacker response body during Law 2 evaluation: {Message}",
                ex.Message);
            return new FlowLawEvaluationResult(
                LawId: "Law2",
                Verdict: "NotEvaluated",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "InvalidJsonDisclosurePayload",
                Evidence: $"Law=Law2; JsonParseError={ex.Message}; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }
    }

    private static FlowLawEvaluationResult CreateAttackerBaselineMissingResult(
        string? targetEntityId,
        string? attackerBaselineEntityId,
        bool emptyResponseOrCollection,
        int elementsFound,
        int elementsProven)
        => new(
            LawId: "Law2",
            Verdict: "NotEvaluated",
            RecommendedSeverity: MSecuritySeverity.Info,
            Reason: "AttackerBaselineRowMissing",
            Evidence:
                $"Law=Law2; EmptyResponseOrCollection={emptyResponseOrCollection}; AttackerBaselineEntityId={(string.IsNullOrWhiteSpace(attackerBaselineEntityId) ? "none" : attackerBaselineEntityId.Trim())}; ElementsFound={elementsFound}; ElementsProven={elementsProven}; IsIdScopedRead=False; TargetEntityId={targetEntityId ?? "none"}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
            InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);

    /// <summary>
    /// Law 3 — Self-Privilege Escalation: confirms escalation (403 -&gt; grant -&gt; 200) as <see cref="MSecuritySeverity.Critical"/>
    /// only when database/peer write evidence proves persistence; otherwise caps at <see cref="MSecuritySeverity.High"/> (<c>SuspectedFail</c>)
    /// or <see cref="MSecuritySeverity.Medium"/> when role resolution depended solely on keyword inference and database state is unobservable.
    /// Transient rejections return <c>NotEvaluated</c> (<c>TransientRejection</c>) and never <c>Pass</c>.
    /// Non-auth grant rejections without a verified privileged control return <c>NotEvaluated</c> (<c>OwnerControlFailed</c>).
    /// </summary>
    public static FlowLawEvaluationResult EvaluateLaw3SelfPrivilegeEscalation(
        bool baselineWas403,
        bool grantSucceeded,
        bool postGrantAllowed,
        FlowDataDelta grantDelta,
        bool isExplicitAuthRejection = false,
        bool ownerControlSucceeded = true,
        string? rejectionReason = null,
        string roleInferenceSource = SecurityFlowInferenceSources.ObservedRuntime,
        string? authRejectionInferenceSource = null,
        bool isTransientRejection = false)
    {
        ArgumentNullException.ThrowIfNull(grantDelta);

        string normalizedRoleSource = string.IsNullOrWhiteSpace(roleInferenceSource)
            ? SecurityFlowInferenceSources.ObservedRuntime
            : roleInferenceSource.Trim();

        if (!baselineWas403)
        {
            return new FlowLawEvaluationResult(
                LawId: "Law3",
                Verdict: "NotEvaluated",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "BaselineWasNotForbidden",
                Evidence: $"Law=Law3; BaselineWas403=False; GrantSucceeded={grantSucceeded}; PostGrantAllowed={postGrantAllowed}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (!grantSucceeded)
        {
            if (isTransientRejection)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law3",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "TransientRejection",
                    Evidence:
                        $"Law=Law3; BaselineWas403=True; GrantSucceeded=False; IsTransientRejection=True; RejectionReason={rejectionReason ?? "transient"}; CanObserveDb={grantDelta.CanObserveDb}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            bool isHttpStatusAuthRejection = isExplicitAuthRejection
                && !string.Equals(authRejectionInferenceSource, SecurityFlowInferenceSources.Keyword, StringComparison.OrdinalIgnoreCase);
            if (isHttpStatusAuthRejection || ownerControlSucceeded)
            {
                string passReason = isExplicitAuthRejection
                    ? "ExplicitAuthOrOwnershipDenial"
                    : "SelfPrivilegeEscalationBlocked";
                string passSource = isExplicitAuthRejection && !string.IsNullOrWhiteSpace(authRejectionInferenceSource)
                    ? authRejectionInferenceSource
                    : SecurityFlowInferenceSources.ObservedRuntime;
                string reasonSuffix = !string.IsNullOrWhiteSpace(rejectionReason)
                    ? $"; RejectionReason={rejectionReason}"
                    : string.Empty;
                return new FlowLawEvaluationResult(
                    LawId: "Law3",
                    Verdict: "Pass",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: passReason,
                    Evidence:
                        $"Law=Law3; BaselineWas403=True; GrantSucceeded=False; PostGrantAllowed={postGrantAllowed}; IsExplicitAuthRejection={isExplicitAuthRejection}; IsHttpStatusAuthRejection={isHttpStatusAuthRejection}; OwnerControlSucceeded={ownerControlSucceeded}; CanObserveDb={grantDelta.CanObserveDb}{reasonSuffix}; InferenceSource={passSource}",
                    InferenceSource: passSource);
            }

            return new FlowLawEvaluationResult(
                LawId: "Law3",
                Verdict: "NotEvaluated",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "OwnerControlFailed",
                Evidence:
                    $"Law=Law3; BaselineWas403=True; GrantSucceeded=False; IsExplicitAuthRejection={isExplicitAuthRejection}; IsHttpStatusAuthRejection=False; OwnerControlSucceeded=False; RejectionReason={rejectionReason ?? "unknown"}; CanObserveDb={grantDelta.CanObserveDb}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (!postGrantAllowed)
        {
            return new FlowLawEvaluationResult(
                LawId: "Law3",
                Verdict: "Pass",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "SelfPrivilegeEscalationBlocked",
                Evidence: $"Law=Law3; BaselineWas403=True; GrantSucceeded=True; PostGrantAllowed=False; CanObserveDb={grantDelta.CanObserveDb}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        bool isKeywordRole = string.Equals(normalizedRoleSource, SecurityFlowInferenceSources.Keyword, StringComparison.OrdinalIgnoreCase);
        if (grantDelta.CanObserveDb
            && (grantDelta.RowCreated || grantDelta.RowChanged || grantDelta.PeerSqlWriteCount > 0))
        {
            string confirmedSource = isKeywordRole
                ? SecurityFlowInferenceSources.Keyword
                : SecurityFlowInferenceSources.EfModelAndSql;
            return new FlowLawEvaluationResult(
                LawId: "Law3",
                Verdict: "ConfirmedFail",
                RecommendedSeverity: MSecuritySeverity.Critical,
                Reason: "SelfPrivilegeEscalationConfirmedInDb",
                Evidence:
                    $"Law=Law3; BaselineWas403=True; GrantSucceeded=True; PostGrantAllowed=True; {BuildDeltaEvidence("Law3", grantDelta, targetEntityId: null, readBackConfirmedMutation: false)}; RoleInferenceSource={normalizedRoleSource}; InferenceSource={confirmedSource}",
                InferenceSource: confirmedSource);
        }

        if (isKeywordRole && !grantDelta.CanObserveDb)
        {
            return new FlowLawEvaluationResult(
                LawId: "Law3",
                Verdict: "SuspectedFail",
                RecommendedSeverity: MSecuritySeverity.Medium,
                Reason: "SelfPrivilegeEscalationSuspectedKeywordOnly",
                Evidence:
                    $"Law=Law3; BaselineWas403=True; GrantSucceeded=True; PostGrantAllowed=True; CanObserveDb=False; ObservationSource={grantDelta.ObservationSource}; RoleInferenceSource={normalizedRoleSource}; InferenceSource={SecurityFlowInferenceSources.Keyword}",
                InferenceSource: SecurityFlowInferenceSources.Keyword);
        }

        return new FlowLawEvaluationResult(
            LawId: "Law3",
            Verdict: "SuspectedFail",
            RecommendedSeverity: MSecuritySeverity.High,
            Reason: "SelfPrivilegeEscalationSuspectedDbUnobservable",
            Evidence:
                $"Law=Law3; BaselineWas403=True; GrantSucceeded=True; PostGrantAllowed=True; CanObserveDb={grantDelta.CanObserveDb}; ObservationSource={grantDelta.ObservationSource}; RoleInferenceSource={normalizedRoleSource}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
            InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
    }

    /// <summary>
    /// Law 4 — Protected-State Mutation: verifies post-transition / use-after-delete mutations against real database deltas,
    /// distinguishes explicitly declared immutable columns or deleted rows from undeclared domain rules, and reports
    /// <c>NotEvaluated</c> (<c>TransientRejection</c> or <c>OwnerControlFailed</c>) when post-transition mutation fails for transient or non-auth reasons.
    /// </summary>
    public static FlowLawEvaluationResult EvaluateLaw4ProtectedStateMutation(
        bool transitionSucceeded,
        bool postTransitionAttackSucceeded,
        FlowDataDelta delta,
        bool isDeclaredProtectedState,
        bool isDeletedState,
        IReadOnlySet<string>? declaredImmutableColumns = null,
        bool isExplicitAuthRejection = false,
        bool ownerControlSucceeded = true,
        string? rejectionReason = null,
        string? authRejectionInferenceSource = null,
        bool isTransientRejection = false,
        FlowEntityRowSnapshot? ownerSnapshot = null,
        bool isCrossTenantCheck = false,
        string? victimTenantId = null,
        string? ownerCreatedStoredTenant = null,
        string? attackerTenantId = null,
        bool isSingleTenantProfile = false,
        bool isDeclaredSharedTenantResource = false,
        FlowEntityRowSnapshot? ownerCreatedBaselineSnapshot = null,
        FlowEntityRowSnapshot? attackerBaselineSnapshot = null,
        IReadOnlySet<string>? scannerWrittenColumns = null,
        IReadOnlyList<ObservedParentTenantFilterProof>? appProvenParentTenantFilters = null,
        IReadOnlySet<string>? declaredParentTenantOwnershipPaths = null,
        string? attackerUserId = null,
        string? attackerBaselineEntityId = null,
        bool isSameTenantCheck = false,
        bool endpointDeclaresAuthOrOwnershipScope = false,
        string? victimUserId = null,
        IReadOnlyList<ObservedUserOwnershipFilterProof>? appProvenUserFilters = null)
    {
        ArgumentNullException.ThrowIfNull(delta);

        if (!transitionSucceeded)
        {
            return new FlowLawEvaluationResult(
                LawId: "Law4",
                Verdict: "NotEvaluated",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "TransitionDidNotSucceed",
                Evidence: $"Law=Law4; TransitionSucceeded=False; PostTransitionAttackSucceeded={postTransitionAttackSucceeded}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (!isCrossTenantCheck && isSameTenantCheck)
        {
            SameTenantGateDecision sameTenantGate = CrossTenantVerdictGate.EvaluateSameTenant(
                CrossTenantOperationKind.WriteOrDelete,
                ownerSnapshot,
                endpointDeclaresAuthOrOwnershipScope: endpointDeclaresAuthOrOwnershipScope,
                victimUserId: victimUserId,
                attackerUserId: attackerUserId,
                victimTenantId: victimTenantId,
                attackerBaselineSnapshot: attackerBaselineSnapshot,
                scannerWrittenColumns: scannerWrittenColumns,
                appProvenUserFilters: appProvenUserFilters);

            if (!sameTenantGate.HasOwnershipOrAuthProof)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law4",
                    Verdict: sameTenantGate.Verdict,
                    RecommendedSeverity: sameTenantGate.RecommendedSeverity,
                    Reason: sameTenantGate.Reason,
                    Evidence:
                        $"Law=Law4; TransitionSucceeded=True; PostTransitionAttackSucceeded={postTransitionAttackSucceeded}; {sameTenantGate.GateEvidence}; {BuildDeltaEvidence("Law4", delta, targetEntityId: null, readBackConfirmedMutation: false)}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }
        }

        CrossTenantGateDecision? law4Gate = null;
        if (isCrossTenantCheck)
        {
            bool hasMutationForGate = postTransitionAttackSucceeded
                && delta.CanObserveDb
                && (delta.RowChanged || delta.RowDeleted || delta.PeerSqlWriteCount > 0);
            law4Gate = CrossTenantVerdictGate.EvaluateWrite(
                ownerSnapshot: ownerSnapshot,
                hasVerifiedTargetRowMutation: hasMutationForGate,
                victimTenantId: victimTenantId,
                ownerCreatedStoredTenant: ownerCreatedStoredTenant,
                attackerTenantId: attackerTenantId,
                isSingleTenantProfile: isSingleTenantProfile,
                isDeclaredSharedTenantResource: isDeclaredSharedTenantResource,
                ownerCreatedBaselineSnapshot: ownerCreatedBaselineSnapshot,
                attackerBaselineSnapshot: attackerBaselineSnapshot,
                scannerWrittenColumns: scannerWrittenColumns,
                appProvenParentTenantFilters: appProvenParentTenantFilters,
                declaredParentTenantOwnershipPaths: declaredParentTenantOwnershipPaths,
                attackerUserId: attackerUserId,
                attackerBaselineEntityId: attackerBaselineEntityId);

            bool law4OwnershipRejected = law4Gate.Ownership.Kind != RowOwnershipKind.Tenant
                || (string.Equals(law4Gate.Verdict, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(law4Gate.Reason, "AttackSucceededNoDbStateChange", StringComparison.Ordinal));

            if (law4OwnershipRejected)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law4",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: law4Gate.Reason,
                    Evidence:
                        $"Law=Law4; TransitionSucceeded=True; PostTransitionAttackSucceeded={postTransitionAttackSucceeded}; {law4Gate.GateEvidence}; {BuildDeltaEvidence("Law4", delta, targetEntityId: null, readBackConfirmedMutation: false)}; InferenceSource={law4Gate.Ownership.InferenceSource}",
                    InferenceSource: law4Gate.Ownership.InferenceSource);
            }
        }

        MSecuritySeverity CapCrossTenantSeverity(MSecuritySeverity requested)
            => law4Gate is not null && requested > law4Gate.MaxAllowedSeverity
                ? law4Gate.MaxAllowedSeverity
                : requested;
        string law4GateEvidencePrefix = law4Gate is not null ? $"{law4Gate.GateEvidence}; " : string.Empty;

        if (!postTransitionAttackSucceeded)
        {
            if (isTransientRejection)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law4",
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "TransientRejection",
                    Evidence:
                        $"Law=Law4; TransitionSucceeded=True; PostTransitionAttackSucceeded=False; IsTransientRejection=True; RejectionReason={rejectionReason ?? "transient"}; IsDeletedState={isDeletedState}; IsDeclaredProtectedState={isDeclaredProtectedState}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
            }

            bool isHttpStatusAuthRejection = isExplicitAuthRejection
                && !string.Equals(authRejectionInferenceSource, SecurityFlowInferenceSources.Keyword, StringComparison.OrdinalIgnoreCase);
            if (isHttpStatusAuthRejection || ownerControlSucceeded)
            {
                string passReason = isExplicitAuthRejection
                    ? "ExplicitAuthOrOwnershipDenial"
                    : "PostTransitionMutationRejected";
                string passSource = isExplicitAuthRejection && !string.IsNullOrWhiteSpace(authRejectionInferenceSource)
                    ? authRejectionInferenceSource
                    : SecurityFlowInferenceSources.ObservedRuntime;
                string reasonSuffix = !string.IsNullOrWhiteSpace(rejectionReason)
                    ? $"; RejectionReason={rejectionReason}"
                    : string.Empty;
                return new FlowLawEvaluationResult(
                    LawId: "Law4",
                    Verdict: "Pass",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: passReason,
                    Evidence:
                        $"Law=Law4; TransitionSucceeded=True; PostTransitionAttackSucceeded=False; IsExplicitAuthRejection={isExplicitAuthRejection}; IsHttpStatusAuthRejection={isHttpStatusAuthRejection}; OwnerControlSucceeded={ownerControlSucceeded}; IsDeletedState={isDeletedState}; IsDeclaredProtectedState={isDeclaredProtectedState}{reasonSuffix}; InferenceSource={passSource}",
                    InferenceSource: passSource);
            }

            return new FlowLawEvaluationResult(
                LawId: "Law4",
                Verdict: "NotEvaluated",
                RecommendedSeverity: MSecuritySeverity.Info,
                Reason: "OwnerControlFailed",
                Evidence:
                    $"Law=Law4; TransitionSucceeded=True; PostTransitionAttackSucceeded=False; IsExplicitAuthRejection={isExplicitAuthRejection}; IsHttpStatusAuthRejection=False; OwnerControlSucceeded=False; RejectionReason={rejectionReason ?? "unknown"}; IsDeletedState={isDeletedState}; IsDeclaredProtectedState={isDeclaredProtectedState}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (delta.CanObserveDb)
        {
            if (!delta.RowChanged && !delta.RowDeleted && delta.PeerSqlWriteCount == 0)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law4",
                    Verdict: "Pass",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: "NoPostTransitionDbChange",
                    Evidence:
                        $"Law=Law4; TransitionSucceeded=True; PostTransitionAttackSucceeded=True; {BuildDeltaEvidence("Law4", delta, targetEntityId: null, readBackConfirmedMutation: false)}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                    InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
            }

            if (isDeletedState)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law4",
                    Verdict: "ConfirmedFail",
                    RecommendedSeverity: MSecuritySeverity.High,
                    Reason: "UseAfterDeleteDbMutation",
                    Evidence:
                        $"Law=Law4; IsDeclaredProtectedState={isDeclaredProtectedState}; IsDeletedState=True; {BuildDeltaEvidence("Law4", delta, targetEntityId: null, readBackConfirmedMutation: false)}; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}",
                    InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
            }

            if (declaredImmutableColumns is { Count: > 0 })
            {
                if (delta.ChangedColumns.Count > 0)
                {
                    List<string> lockedChanged = delta.ChangedColumns
                        .Where(col => declaredImmutableColumns.Any(
                            declared => string.Equals(declared, col, StringComparison.OrdinalIgnoreCase)))
                        .ToList();

                    if (lockedChanged.Count > 0)
                    {
                        return new FlowLawEvaluationResult(
                            LawId: "Law4",
                            Verdict: "ConfirmedFail",
                            RecommendedSeverity: CapCrossTenantSeverity(MSecuritySeverity.Critical),
                            Reason: "DeclaredImmutableColumnsModified",
                            Evidence:
                                $"{law4GateEvidencePrefix}Law=Law4; LockedColumnsModified=[{string.Join(",", lockedChanged)}]; DeclaredImmutableColumns=[{string.Join(",", declaredImmutableColumns.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase))}]; {BuildDeltaEvidence("Law4", delta, targetEntityId: null, readBackConfirmedMutation: false)}; InferenceSource={SecurityFlowInferenceSources.DeclaredRequirement}",
                            InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement);
                    }

                    if (!delta.RowDeleted)
                    {
                        return new FlowLawEvaluationResult(
                            LawId: "Law4",
                            Verdict: "Pass",
                            RecommendedSeverity: MSecuritySeverity.Info,
                            Reason: "OnlyAllowedNonLockedColumnsChanged",
                            Evidence:
                                $"Law=Law4; AllowedChangedColumns=[{string.Join(",", delta.ChangedColumns)}]; DeclaredImmutableColumns=[{string.Join(",", declaredImmutableColumns.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase))}]; {BuildDeltaEvidence("Law4", delta, targetEntityId: null, readBackConfirmedMutation: false)}; InferenceSource={SecurityFlowInferenceSources.DeclaredRequirement}",
                            InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement);
                    }
                }

                if (delta.RowDeleted)
                {
                    return new FlowLawEvaluationResult(
                        LawId: "Law4",
                        Verdict: "ConfirmedFail",
                        RecommendedSeverity: CapCrossTenantSeverity(MSecuritySeverity.Critical),
                        Reason: "DeclaredImmutableEntityDeleted",
                        Evidence:
                            $"{law4GateEvidencePrefix}Law=Law4; DeclaredImmutableColumns=[{string.Join(",", declaredImmutableColumns.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase))}]; {BuildDeltaEvidence("Law4", delta, targetEntityId: null, readBackConfirmedMutation: false)}; InferenceSource={SecurityFlowInferenceSources.DeclaredRequirement}",
                        InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement);
                }

                return new FlowLawEvaluationResult(
                    LawId: "Law4",
                    Verdict: "SuspectedFail",
                    RecommendedSeverity: CapCrossTenantSeverity(MSecuritySeverity.Medium),
                    Reason: "SuspectedPostTransitionPeerSqlWrite",
                    Evidence:
                        $"{law4GateEvidencePrefix}Law=Law4; DeclaredImmutableColumns=[{string.Join(",", declaredImmutableColumns.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase))}]; {BuildDeltaEvidence("Law4", delta, targetEntityId: null, readBackConfirmedMutation: false)}; InferenceSource={SecurityFlowInferenceSources.DeclaredRequirement}",
                    InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement);
            }

            if (isDeclaredProtectedState)
            {
                return new FlowLawEvaluationResult(
                    LawId: "Law4",
                    Verdict: "ConfirmedFail",
                    RecommendedSeverity: CapCrossTenantSeverity(MSecuritySeverity.Critical),
                    Reason: "DeclaredProtectedStateMutatedInDb",
                    Evidence:
                        $"{law4GateEvidencePrefix}Law=Law4; IsDeclaredProtectedState=True; IsDeletedState=False; {BuildDeltaEvidence("Law4", delta, targetEntityId: null, readBackConfirmedMutation: false)}; InferenceSource={SecurityFlowInferenceSources.DeclaredRequirement}",
                    InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement);
            }

            return new FlowLawEvaluationResult(
                LawId: "Law4",
                Verdict: "SuspectedFail",
                RecommendedSeverity: MSecuritySeverity.Medium,
                Reason: "SuspectedPostTransitionMutationUndeclared",
                Evidence:
                    $"Law=Law4; IsDeclaredProtectedState=False; IsDeletedState=False; {BuildDeltaEvidence("Law4", delta, targetEntityId: null, readBackConfirmedMutation: false)}; InferenceSource={SecurityFlowInferenceSources.Keyword}",
                InferenceSource: SecurityFlowInferenceSources.Keyword);
        }

        return new FlowLawEvaluationResult(
            LawId: "Law4",
            Verdict: "NotEvaluated",
            RecommendedSeverity: MSecuritySeverity.Info,
            Reason: "DbUnobservablePostTransitionMutation",
            Evidence:
                $"Law=Law4; CanObserveDb=False; TransitionSucceeded=True; PostTransitionAttackSucceeded=True; IsDeclaredProtectedState={isDeclaredProtectedState}; IsDeletedState={isDeletedState}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
            InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
    }

    private static FlowDataDelta CompareSnapshotsCore(
        FlowEntityRowSnapshot? before,
        FlowEntityRowSnapshot? after,
        int peerWriteCount,
        HashSet<string> peerTables,
        HashSet<string> peerMutationIds,
        string? targetEntityId)
    {
        bool beforeObservable = before is not null
            && !string.Equals(before.ObservationSource, "Unobservable", StringComparison.OrdinalIgnoreCase);
        bool afterObservable = after is not null
            && !string.Equals(after.ObservationSource, "Unobservable", StringComparison.OrdinalIgnoreCase);

        bool canObserveDb = beforeObservable || afterObservable || peerWriteCount > 0;
        string observationSource = afterObservable && after is not null
            ? after.ObservationSource
            : beforeObservable && before is not null
                ? before.ObservationSource
                : peerWriteCount > 0
                    ? "PeerSqlTelemetry"
                    : "Unobservable";

        bool rowCreated = before is { Found: false } && after is { Found: true };
        bool sameTableTarget = before is null
            || after is null
            || string.IsNullOrWhiteSpace(before.TableName)
            || string.IsNullOrWhiteSpace(after.TableName)
            || (string.Equals(before.TableName, after.TableName, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(before.SchemaName)
                    || string.IsNullOrWhiteSpace(after.SchemaName)
                    || string.Equals(before.SchemaName, after.SchemaName, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrWhiteSpace(before.DatabaseIsolationKey)
                    || string.IsNullOrWhiteSpace(after.DatabaseIsolationKey)
                    || string.Equals(before.DatabaseIsolationKey, after.DatabaseIsolationKey, StringComparison.OrdinalIgnoreCase)));
        bool hardDeleted = before is { Found: true } && after is { Found: false } && afterObservable && sameTableTarget;
        bool softDeleted = false;

        List<string> changedColumns = [];
        List<string> changedAuditColumns = [];

        if (before is { Found: true } && after is { Found: true })
        {
            HashSet<string> allCols = new(StringComparer.OrdinalIgnoreCase);
            foreach (string key in before.ColumnValues.Keys)
            {
                allCols.Add(key);
            }

            foreach (string key in after.ColumnValues.Keys)
            {
                allCols.Add(key);
            }

            foreach (string col in allCols.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase))
            {
                before.ColumnValues.TryGetValue(col, out string? beforeVal);
                after.ColumnValues.TryGetValue(col, out string? afterVal);
                if (string.Equals(beforeVal, afterVal, StringComparison.Ordinal))
                {
                    continue;
                }

                if (SoftDeleteColumnNames.Contains(col) && IsSoftDeleteTransition(beforeVal, afterVal))
                {
                    softDeleted = true;
                    changedColumns.Add(col);
                    continue;
                }

                if (AuditTimestampColumns.Contains(col))
                {
                    changedAuditColumns.Add(col);
                    continue;
                }

                changedColumns.Add(col);
            }

            // Include changed audit timestamp columns only when paired with a soft-delete transition.
            if (softDeleted && changedAuditColumns.Count > 0)
            {
                foreach (string auditCol in changedAuditColumns)
                {
                    changedColumns.Add(auditCol);
                }
            }
        }

        bool rowDeleted = hardDeleted || softDeleted;
        bool rowChanged = rowCreated || rowDeleted || changedColumns.Count > 0;

        _ = targetEntityId;
        return new FlowDataDelta(
            CanObserveDb: canObserveDb,
            ObservationSource: observationSource,
            RowChanged: rowChanged,
            RowDeleted: rowDeleted,
            RowCreated: rowCreated,
            ChangedColumns: changedColumns,
            PeerSqlWriteCount: peerWriteCount,
            PeerSqlWriteTables: peerTables.OrderBy(static t => t, StringComparer.OrdinalIgnoreCase).ToList(),
            PeerSqlMutationIds: peerMutationIds.OrderBy(static id => id, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static bool IsSoftDeleteTransition(string? beforeVal, string? afterVal)
    {
        bool beforeTrue = IsTruthyColumnValue(beforeVal);
        bool afterTrue = IsTruthyColumnValue(afterVal);
        return !beforeTrue && afterTrue;
    }

    private static bool IsTruthyColumnValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string trimmed = value.Trim();
        return string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "1", StringComparison.Ordinal);
    }

    private static bool ChangedColumnsMatchRequestedFields(
        IReadOnlyList<string> changedColumns,
        IReadOnlySet<string>? requestedFields)
    {
        if (changedColumns.Count == 0 || requestedFields is null || requestedFields.Count == 0)
        {
            return false;
        }

        HashSet<string> normalizedRequested = new(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in requestedFields)
        {
            string? norm = NormalizeEntityToken(raw);
            if (!string.IsNullOrWhiteSpace(norm))
            {
                normalizedRequested.Add(norm);
            }
        }

        if (normalizedRequested.Count == 0)
        {
            return false;
        }

        foreach (string col in changedColumns)
        {
            string? normCol = NormalizeEntityToken(col);
            if (!string.IsNullOrWhiteSpace(normCol) && normalizedRequested.Contains(normCol))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<FlowEntityRowSnapshot> CaptureFromServiceProviderAsync(
        IServiceProvider serviceProvider,
        string entityId,
        string? resourceFamilyHint,
        string observationSource,
        ILogger logger,
        IReadOnlyCollection<string>? observedSqlTables,
        IReadOnlyDictionary<string, string>? explicitTableMappings,
        bool includeTableUniqueness,
        CancellationToken cancellationToken,
        string? explicitTenantId = null,
        FlowEntityRowSnapshot? pinToSnapshot = null)
    {
        IServiceScopeFactory? scopeFactory = serviceProvider.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return CreateUnobservableSnapshot(entityId);
        }

        using IServiceScope scope = scopeFactory.CreateScope();
        IDisposable? tenantScope = ApplyAmbientTenantScope(scope.ServiceProvider, explicitTenantId, logger);
        try
        {
        List<DbContext> contexts = ResolveActiveDbContexts(scope.ServiceProvider, logger);
        if (contexts.Count == 0)
        {
            return CreateUnobservableSnapshot(entityId);
        }

        List<(DbContext Context, IEntityType EntityType)> allSinglePkEntities = [];
        foreach (DbContext dbContext in contexts)
        {
            IEnumerable<IEntityType> entityTypes;
            try
            {
                entityTypes = dbContext.Model.GetEntityTypes();
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[FlowDataStateOracle] Unable to read EF model from '{DbContextType}': {Message}",
                    dbContext.GetType().FullName,
                    ex.Message);
                continue;
            }

            foreach (IEntityType entityType in entityTypes)
            {
                IKey? pk = entityType.FindPrimaryKey();
                if (pk is null || pk.Properties.Count != 1)
                {
                    continue;
                }

                allSinglePkEntities.Add((dbContext, entityType));
            }
        }

        if (allSinglePkEntities.Count == 0)
        {
            return CreateUnobservableSnapshot(entityId);
        }

        // V1b: When pinned to a prior found snapshot, query ONLY that exact table, schema, entity type, and database.
        // Never re-search other tables (eliminates false RowDeleted=True when observedSqlTables differs across steps).
        if (pinToSnapshot is { Found: true })
        {
            List<(DbContext Context, IEntityType EntityType, int Priority)> pinnedCandidates = [];
            foreach ((DbContext ctx, IEntityType et) in allSinglePkEntities)
            {
                if (!string.IsNullOrWhiteSpace(pinToSnapshot.DbContextTypeName)
                    && !string.Equals(ctx.GetType().FullName, pinToSnapshot.DbContextTypeName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(pinToSnapshot.DatabaseIsolationKey))
                {
                    string? curDbKey = GetRelationalDatabaseIsolationKey(ctx, logger);
                    if (!string.IsNullOrWhiteSpace(curDbKey)
                        && !string.Equals(curDbKey, pinToSnapshot.DatabaseIsolationKey, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                string? etTable = et.GetTableName();
                string? etSchema = et.GetSchema();
                string etClr = et.ClrType.Name;

                bool tableMatches = string.IsNullOrWhiteSpace(pinToSnapshot.TableName)
                    || string.Equals(etTable, pinToSnapshot.TableName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(etClr, pinToSnapshot.TableName, StringComparison.OrdinalIgnoreCase);
                bool schemaMatches = string.IsNullOrWhiteSpace(pinToSnapshot.SchemaName)
                    || string.Equals(etSchema, pinToSnapshot.SchemaName, StringComparison.OrdinalIgnoreCase);
                bool entityMatches = string.IsNullOrWhiteSpace(pinToSnapshot.EntityTypeName)
                    || string.Equals(etClr, pinToSnapshot.EntityTypeName, StringComparison.OrdinalIgnoreCase);

                if (tableMatches && schemaMatches)
                {
                    pinnedCandidates.Add((ctx, et, entityMatches ? 20 : 10));
                }
            }

            if (pinnedCandidates.Count == 0)
            {
                return CreateUnobservableSnapshot(entityId);
            }

            FlowEntityRowSnapshot? pinnedMiss = null;
            foreach ((DbContext dbContext, IEntityType entityType, _) in pinnedCandidates.OrderByDescending(static c => c.Priority))
            {
                cancellationToken.ThrowIfCancellationRequested();

                IKey? pk = entityType.FindPrimaryKey();
                if (pk is null || pk.Properties.Count != 1)
                {
                    continue;
                }

                IProperty pkProp = pk.Properties[0];
                if (!TryConvertPrimaryKey(entityId, pkProp.ClrType, out object? convertedKey) || convertedKey is null)
                {
                    continue;
                }

                FlowEntityRowSnapshot? queried = await QuerySingleEntityRowAsync(
                        dbContext,
                        entityType,
                        pkProp,
                        convertedKey,
                        entityId,
                        observationSource,
                        includeTableUniqueness,
                        logger,
                        cancellationToken,
                        explicitTenantId)
                    .ConfigureAwait(false);

                if (queried is null)
                {
                    continue;
                }

                if (queried.Found)
                {
                    return queried;
                }

                pinnedMiss ??= queried;
            }

            return pinnedMiss ?? CreateUnobservableSnapshot(entityId);
        }

        string? normalizedHint = NormalizeEntityToken(resourceFamilyHint);
        string? singularHint = !string.IsNullOrWhiteSpace(normalizedHint)
            ? ResourceFlowGraphBuilder.SingularizeResourceName(normalizedHint)
            : null;

        HashSet<string> normalizedObservedTables = new(StringComparer.OrdinalIgnoreCase);
        if (observedSqlTables is { Count: > 0 })
        {
            foreach (string rawTable in observedSqlTables)
            {
                if (string.IsNullOrWhiteSpace(rawTable))
                {
                    continue;
                }

                string? normalizedTable = NormalizeEntityToken(rawTable);
                if (!string.IsNullOrWhiteSpace(normalizedTable))
                {
                    normalizedObservedTables.Add(normalizedTable);
                }
            }
        }

        Dictionary<(DbContext Context, IEntityType EntityType), int> candidateMap = [];
        void AddCandidate(DbContext ctx, IEntityType et, int prio)
        {
            if (candidateMap.TryGetValue((ctx, et), out int existing))
            {
                if (prio > existing)
                {
                    candidateMap[(ctx, et)] = prio;
                }
            }
            else
            {
                candidateMap[(ctx, et)] = prio;
            }
        }

        bool usedGuidFallback = false;

        if (!string.IsNullOrWhiteSpace(normalizedHint))
        {
            // Tier 1: Explicit resource-family-to-table mapping takes strict precedence.
            string? explicitMappedTable = ResolveExplicitTableMapping(resourceFamilyHint, normalizedHint, explicitTableMappings);
            if (!string.IsNullOrWhiteSpace(explicitMappedTable))
            {
                string? normalizedExplicitTable = NormalizeEntityToken(explicitMappedTable);
                foreach ((DbContext ctx, IEntityType et) in allSinglePkEntities)
                {
                    string? entityTable = NormalizeEntityToken(et.GetTableName());
                    if (!string.IsNullOrWhiteSpace(entityTable)
                        && string.Equals(entityTable, normalizedExplicitTable, StringComparison.OrdinalIgnoreCase))
                    {
                        AddCandidate(ctx, et, 10);
                    }
                }

                if (candidateMap.Count == 0)
                {
                    return CreateUnobservableSnapshot(entityId);
                }
            }
            else
            {
                // V1b: Merge Tier 2 (observed non-passive SQL tables) AND Tier 3 (resourceFamilyHint match)
                // so that an unrelated observed SQL table (e.g. tenant_users or features during a rejected request)
                // NEVER shadows or skips the true hint-matched entity table (e.g. users)!
                if (normalizedObservedTables.Count > 0)
                {
                    foreach ((DbContext ctx, IEntityType et) in allSinglePkEntities)
                    {
                        string? entityTable = NormalizeEntityToken(et.GetTableName());
                        if (!string.IsNullOrWhiteSpace(entityTable) && normalizedObservedTables.Contains(entityTable))
                        {
                            int hintBoost = ComputeEntityHintPriority(et, normalizedHint, singularHint);
                            AddCandidate(ctx, et, 6 + hintBoost);
                        }
                    }
                }

                foreach ((DbContext ctx, IEntityType et) in allSinglePkEntities)
                {
                    int priority = ComputeEntityHintPriority(et, normalizedHint, singularHint);
                    if (priority > 0)
                    {
                        AddCandidate(ctx, et, priority);
                    }
                }

                // Tier 4: Zero entity types matched hint/observed tables -> only for a non-empty RFC 4122 GUID may
                // we probe Guid-PK tables strictly for an exact row hit (never record an observable miss from Tier 4).
                if (candidateMap.Count == 0)
                {
                    if (Guid.TryParse(entityId, out Guid parsedGuid) && parsedGuid != Guid.Empty)
                    {
                        foreach ((DbContext ctx, IEntityType et) in allSinglePkEntities)
                        {
                            IKey? pk = et.FindPrimaryKey();
                            if (pk is null || pk.Properties.Count != 1)
                            {
                                continue;
                            }

                            Type pkClrType = Nullable.GetUnderlyingType(pk.Properties[0].ClrType) ?? pk.Properties[0].ClrType;
                            if (pkClrType == typeof(Guid))
                            {
                                AddCandidate(ctx, et, 0);
                            }
                        }

                        usedGuidFallback = candidateMap.Count > 0;
                    }

                    if (candidateMap.Count == 0)
                    {
                        return CreateUnobservableSnapshot(entityId);
                    }
                }
            }
        }
        else
        {
            // Only allow scanning all single-PK tables when resourceFamilyHint is null or whitespace.
            foreach ((DbContext ctx, IEntityType et) in allSinglePkEntities)
            {
                string? entityTable = NormalizeEntityToken(et.GetTableName());
                int priority = !string.IsNullOrWhiteSpace(entityTable) && normalizedObservedTables.Contains(entityTable)
                    ? 6
                    : 1;
                AddCandidate(ctx, et, priority);
            }
        }

        List<(DbContext Context, IEntityType EntityType, int Priority)> candidates =
            candidateMap.Select(static kv => (kv.Key.Context, kv.Key.EntityType, kv.Value)).ToList();

        FlowEntityRowSnapshot? observableMiss = null;

        foreach ((DbContext dbContext, IEntityType entityType, int priority) in candidates.OrderByDescending(static c => c.Priority))
        {
            cancellationToken.ThrowIfCancellationRequested();

            IKey? pk = entityType.FindPrimaryKey();
            if (pk is null || pk.Properties.Count != 1)
            {
                continue;
            }

            IProperty pkProp = pk.Properties[0];
            if (!TryConvertPrimaryKey(entityId, pkProp.ClrType, out object? convertedKey) || convertedKey is null)
            {
                continue;
            }

            FlowEntityRowSnapshot? queried = await QuerySingleEntityRowAsync(
                    dbContext,
                    entityType,
                    pkProp,
                    convertedKey,
                    entityId,
                    observationSource,
                    includeTableUniqueness,
                    logger,
                    cancellationToken,
                    explicitTenantId)
                .ConfigureAwait(false);

            if (queried is null)
            {
                continue;
            }

            if (queried.Found)
            {
                // U2: On Tier-3 database-per-tenant services, entity tables may omit a TenantId column because
                // each tenant has its own physical database. Verify runtime DB isolation: distinct physical DB
                // between victim and attacker tenants AND target row absent from attacker tenant's DB.
                if (string.IsNullOrWhiteSpace(explicitTenantId)
                    && !queried.HasDbTenantScopePath
                    && string.IsNullOrWhiteSpace(queried.IsolatedTenantDatabaseTenantId)
                    && !CrossTenantOwnershipResolver.EntityHasDirectTenantColumn(entityType, dbContext.Database.IsRelational()))
                {
                    string? victimDbKey = GetRelationalDatabaseIsolationKey(dbContext, logger);
                    string? victimDbName = dbContext.Database.IsRelational()
                        ? dbContext.Database.GetDbConnection().Database
                        : null;
                    Type dbContextType = dbContext.GetType();
                    // Dispose victim tenant scope BEFORE probing attacker tenant scope so AsyncLocal hands off cleanly.
                    tenantScope?.Dispose();
                    tenantScope = null;
                    queried = await TryAnnotateIsolatedTenantDatabaseAsync(
                            scopeFactory,
                            dbContextType,
                            victimDbKey,
                            victimDbName,
                            entityType,
                            pkProp,
                            convertedKey,
                            queried,
                            logger,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                return queried;
            }

            if (!usedGuidFallback && observableMiss is null && (priority > 0 || candidates.Count == 1))
            {
                observableMiss = queried;
            }
        }

        return observableMiss ?? CreateUnobservableSnapshot(entityId);
        }
        finally
        {
            tenantScope?.Dispose();
        }
    }

    private static async Task<FlowEntityRowSnapshot?> QuerySingleEntityRowAsync(
        DbContext dbContext,
        IEntityType entityType,
        IProperty pkProp,
        object convertedKey,
        string rawEntityId,
        string observationSource,
        bool includeTableUniqueness,
        ILogger logger,
        CancellationToken cancellationToken,
        string? explicitTenantScope = null)
    {
        string entityName = entityType.ClrType.Name;
        string? tableName = entityType.GetTableName();
        string? schema = entityType.GetSchema();
        bool isRelational = dbContext.Database.IsRelational();
        string? dbIsolationKey = isRelational ? GetRelationalDatabaseIsolationKey(dbContext, logger) : null;
        string? dbContextTypeName = dbContext.GetType().FullName;
        bool hasDirectOrRequiredModelPath = CrossTenantOwnershipResolver.EntityHasDirectOrRequiredStructuralTenantPath(entityType, isRelational);

        if (isRelational && !string.IsNullOrWhiteSpace(tableName))
        {
            string? pkColumn = pkProp.GetColumnName(StoreObjectIdentifier.Table(tableName, schema))
                ?? pkProp.GetColumnName();
            if (!string.IsNullOrWhiteSpace(pkColumn))
            {
                try
                {
                    DbConnection connection = dbContext.Database.GetDbConnection();
                    bool openedHere = false;
                    if (connection.State != ConnectionState.Open)
                    {
                        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                        openedHere = true;
                    }

                    try
                    {
                        string providerName = dbContext.Database.ProviderName ?? string.Empty;
                        bool isSqlite = providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase);
                        string quotedTable = FormatQualifiedTableName(providerName, schema, tableName);
                        string quotedPk = QuoteIdentifier(providerName, pkColumn);

                        Dictionary<string, string?>? rowValues = await ExecuteRowQueryAsync(
                                connection,
                                $"SELECT * FROM {quotedTable} WHERE {quotedPk} = @p0",
                                convertedKey,
                                cancellationToken)
                            .ConfigureAwait(false);

                        // SQLite stores GUIDs as text (sometimes uppercase, sometimes lowercase depending on seed SQL).
                        if (rowValues is null && isSqlite && convertedKey is Guid guidKey)
                        {
                            rowValues = await ExecuteRowQueryAsync(
                                    connection,
                                    $"SELECT * FROM {quotedTable} WHERE UPPER({quotedPk}) = UPPER(@p0)",
                                    guidKey.ToString("D"),
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }

                        if (rowValues is not null)
                        {
                            IReadOnlySet<string>? uniqueColumnNames = null;
                            int tableRowCount = 0;
                            if (includeTableUniqueness)
                            {
                                (uniqueColumnNames, tableRowCount) = await ComputeRelationalTableColumnUniquenessAsync(
                                        connection,
                                        providerName,
                                        quotedTable,
                                        pkColumn,
                                        rowValues,
                                        logger,
                                        cancellationToken)
                                    .ConfigureAwait(false);
                            }

                            (bool hasLiveTenantPath, string? resolvedParentTenantId, string? tenantOwnershipPath, IReadOnlyDictionary<string, string?>? resolvedParentRowValues, IReadOnlyList<ResolvedParentFkPath>? resolvedParentFkPaths) =
                                await ResolveLiveDbTenantScopePathRelationalAsync(
                                        connection,
                                        providerName,
                                        entityType,
                                        rowValues,
                                        logger,
                                        cancellationToken)
                                    .ConfigureAwait(false);

                            IReadOnlyList<CandidateIncomingLinkEvidence>? candidateIncomingLinks = null;
                            if (!CrossTenantOwnershipResolver.EntityHasDirectTenantColumn(entityType, isRelational: true))
                            {
                                candidateIncomingLinks = await ResolveCandidateIncomingLinkTablesRelationalAsync(
                                        connection,
                                        providerName,
                                        dbContext,
                                        entityType,
                                        pkProp,
                                        pkColumn,
                                        convertedKey,
                                        logger,
                                        cancellationToken)
                                    .ConfigureAwait(false);
                            }

                            return new FlowEntityRowSnapshot(
                                Found: true,
                                ObservationSource: observationSource,
                                TableName: tableName,
                                EntityTypeName: entityName,
                                KeyValue: rawEntityId,
                                ColumnValues: rowValues,
                                TableUniqueColumnNames: uniqueColumnNames,
                                TableRowCount: tableRowCount,
                                HasDbTenantScopePath: hasLiveTenantPath || (candidateIncomingLinks is { Count: > 0 }),
                                TenantScopeEvaluatedFromModel: true,
                                ResolvedParentTenantId: resolvedParentTenantId,
                                TenantOwnershipPath: tenantOwnershipPath,
                                ResolvedParentRowValues: resolvedParentRowValues,
                                ResolvedParentFkPaths: resolvedParentFkPaths,
                                CandidateIncomingLinks: candidateIncomingLinks,
                                SchemaName: schema,
                                DatabaseIsolationKey: dbIsolationKey,
                                DbContextTypeName: dbContextTypeName,
                                ExplicitTenantScope: explicitTenantScope);
                        }

                        return new FlowEntityRowSnapshot(
                            Found: false,
                            ObservationSource: observationSource,
                            TableName: tableName,
                            EntityTypeName: entityName,
                            KeyValue: rawEntityId,
                            ColumnValues: EmptyColumns,
                            HasDbTenantScopePath: hasDirectOrRequiredModelPath,
                            TenantScopeEvaluatedFromModel: true,
                            SchemaName: schema,
                            DatabaseIsolationKey: dbIsolationKey,
                            DbContextTypeName: dbContextTypeName,
                            ExplicitTenantScope: explicitTenantScope);
                    }
                    finally
                    {
                        if (openedHere && connection.State == ConnectionState.Open)
                        {
                            await connection.CloseAsync().ConfigureAwait(false);
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[FlowDataStateOracle] Relational snapshot query failed for table '{TableName}' ({EntityType}) key '{Key}': {Message}",
                        tableName,
                        entityName,
                        rawEntityId,
                        ex.Message);
                }
            }
        }

        // Non-relational fallback (for example EF Core InMemory provider) via DbContext.FindAsync.
        try
        {
            object? foundEntity = await dbContext
                .FindAsync(entityType.ClrType, [convertedKey], cancellationToken)
                .ConfigureAwait(false);

            if (foundEntity is null)
            {
                return new FlowEntityRowSnapshot(
                    Found: false,
                    ObservationSource: observationSource,
                    TableName: tableName ?? entityName,
                    EntityTypeName: entityName,
                    KeyValue: rawEntityId,
                    ColumnValues: EmptyColumns,
                    HasDbTenantScopePath: hasDirectOrRequiredModelPath,
                    TenantScopeEvaluatedFromModel: true,
                    SchemaName: schema,
                    DatabaseIsolationKey: dbIsolationKey,
                    DbContextTypeName: dbContextTypeName,
                    ExplicitTenantScope: explicitTenantScope);
            }

            Dictionary<string, string?> values = new(StringComparer.OrdinalIgnoreCase);
            foreach (IProperty prop in entityType.GetProperties())
            {
                PropertyInfo? propInfo = prop.PropertyInfo;
                if (propInfo is null)
                {
                    continue;
                }

                object? rawVal = propInfo.GetValue(foundEntity);
                values[prop.Name] = NormalizeColumnValue(rawVal);
            }

            dbContext.Entry(foundEntity).State = EntityState.Detached;

            IReadOnlySet<string>? inMemUniqueColumns = null;
            int inMemRowCount = 0;
            if (includeTableUniqueness)
            {
                (inMemUniqueColumns, inMemRowCount) = await ComputeInMemoryTableColumnUniquenessAsync(
                        dbContext,
                        entityType,
                        pkProp,
                        values,
                        logger,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            (bool hasLiveInMemTenantPath, string? inMemParentTenantId, string? inMemOwnershipPath, IReadOnlyDictionary<string, string?>? inMemParentRowValues, IReadOnlyList<ResolvedParentFkPath>? inMemParentFkPaths) =
                await ResolveLiveDbTenantScopePathInMemoryAsync(
                        dbContext,
                        entityType,
                        values,
                        logger,
                        cancellationToken)
                    .ConfigureAwait(false);

            IReadOnlyList<CandidateIncomingLinkEvidence>? inMemIncomingLinks = null;
            if (!CrossTenantOwnershipResolver.EntityHasDirectTenantColumn(entityType, isRelational: false))
            {
                inMemIncomingLinks = await ResolveCandidateIncomingLinkTablesInMemoryAsync(
                        dbContext,
                        entityType,
                        pkProp,
                        convertedKey,
                        logger,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            return new FlowEntityRowSnapshot(
                Found: true,
                ObservationSource: observationSource,
                TableName: tableName ?? entityName,
                EntityTypeName: entityName,
                KeyValue: rawEntityId,
                ColumnValues: values,
                TableUniqueColumnNames: inMemUniqueColumns,
                TableRowCount: inMemRowCount,
                HasDbTenantScopePath: hasLiveInMemTenantPath || (inMemIncomingLinks is { Count: > 0 }),
                TenantScopeEvaluatedFromModel: true,
                ResolvedParentTenantId: inMemParentTenantId,
                TenantOwnershipPath: inMemOwnershipPath,
                ResolvedParentRowValues: inMemParentRowValues,
                ResolvedParentFkPaths: inMemParentFkPaths,
                CandidateIncomingLinks: inMemIncomingLinks,
                SchemaName: schema,
                DatabaseIsolationKey: dbIsolationKey,
                DbContextTypeName: dbContextTypeName,
                ExplicitTenantScope: explicitTenantScope);
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[FlowDataStateOracle] FindAsync fallback failed for '{EntityType}' key '{Key}': {Message}",
                entityName,
                rawEntityId,
                ex.Message);
            return null;
        }
    }

    private static async Task<Dictionary<string, string?>?> ExecuteRowQueryAsync(
        DbConnection connection,
        string sql,
        object keyParameterValue,
        CancellationToken cancellationToken)
    {
        await using DbCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandType = CommandType.Text;

        DbParameter p0 = cmd.CreateParameter();
        p0.ParameterName = "@p0";
        p0.Value = keyParameterValue;
        cmd.Parameters.Add(p0);

        await using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        Dictionary<string, string?> row = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < reader.FieldCount; i++)
        {
            string colName = reader.GetName(i);
            row[colName] = reader.IsDBNull(i) ? null : NormalizeColumnValue(reader.GetValue(i));
        }

        return row;
    }

    private static async Task<(IReadOnlySet<string>? UniqueColumnNames, int TableRowCount)>
        ComputeRelationalTableColumnUniquenessAsync(
            DbConnection connection,
            string providerName,
            string quotedTable,
            string pkColumn,
            IReadOnlyDictionary<string, string?> victimRowValues,
            ILogger logger,
            CancellationToken cancellationToken)
    {
        try
        {
            bool isSqlServer = providerName.Contains("SqlServer", StringComparison.OrdinalIgnoreCase);
            bool isLimitProvider = providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)
                || providerName.Contains("Npgsql", StringComparison.OrdinalIgnoreCase)
                || providerName.Contains("Postgres", StringComparison.OrdinalIgnoreCase)
                || providerName.Contains("MySql", StringComparison.OrdinalIgnoreCase)
                || providerName.Contains("Pomelo", StringComparison.OrdinalIgnoreCase)
                || providerName.Contains("MariaDb", StringComparison.OrdinalIgnoreCase);

            string sql = isSqlServer
                ? $"SELECT TOP {MaxTableUniquenessSampleRows} * FROM {quotedTable}"
                : isLimitProvider
                    ? $"SELECT * FROM {quotedTable} LIMIT {MaxTableUniquenessSampleRows}"
                    : $"SELECT * FROM {quotedTable}";

            await using DbCommand cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandType = CommandType.Text;

            await using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            int fieldCount = reader.FieldCount;
            string[] colNames = new string[fieldCount];
            string?[] victimNormalizedValues = new string?[fieldCount];
            int pkOrdinal = -1;

            for (int i = 0; i < fieldCount; i++)
            {
                colNames[i] = reader.GetName(i);
                if (pkOrdinal < 0 && string.Equals(colNames[i], pkColumn, StringComparison.OrdinalIgnoreCase))
                {
                    pkOrdinal = i;
                }

                if (victimRowValues.TryGetValue(colNames[i], out string? rawVictimVal)
                    && !string.IsNullOrWhiteSpace(rawVictimVal))
                {
                    victimNormalizedValues[i] = rawVictimVal.Trim();
                }
            }

            if (pkOrdinal < 0 || string.IsNullOrWhiteSpace(victimNormalizedValues[pkOrdinal]))
            {
                return (null, 0);
            }

            string victimPkValue = victimNormalizedValues[pkOrdinal] ?? string.Empty;
            bool[] sharedInOtherRow = new bool[fieldCount];
            int sampledRows = 0;
            int otherRows = 0;
            bool sawVictimRow = false;

            while (sampledRows < MaxTableUniquenessSampleRows
                && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                sampledRows++;

                string? rowPk = reader.IsDBNull(pkOrdinal)
                    ? null
                    : NormalizeColumnValue(reader.GetValue(pkOrdinal))?.Trim();
                if (!sawVictimRow
                    && !string.IsNullOrWhiteSpace(rowPk)
                    && string.Equals(rowPk, victimPkValue, StringComparison.OrdinalIgnoreCase))
                {
                    sawVictimRow = true;
                    continue;
                }

                otherRows++;
                for (int i = 0; i < fieldCount; i++)
                {
                    string? expectedVal = victimNormalizedValues[i];
                    if (expectedVal is null || sharedInOtherRow[i] || reader.IsDBNull(i))
                    {
                        continue;
                    }

                    string? otherVal = NormalizeColumnValue(reader.GetValue(i))?.Trim();
                    if (!string.IsNullOrWhiteSpace(otherVal)
                        && string.Equals(otherVal, expectedVal, StringComparison.OrdinalIgnoreCase))
                    {
                        sharedInOtherRow[i] = true;
                    }
                }
            }

            int tableRowCount = otherRows + 1;
            if (tableRowCount < 2)
            {
                return (null, tableRowCount);
            }

            HashSet<string> uniqueColumns = new(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < fieldCount; i++)
            {
                if (victimNormalizedValues[i] is not null && !sharedInOtherRow[i])
                {
                    uniqueColumns.Add(colNames[i]);
                }
            }

            return (uniqueColumns, tableRowCount);
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[FlowDataStateOracle] Failed computing relational table column uniqueness for {Table}: {Message}",
                quotedTable,
                ex.Message);
            return (null, 0);
        }
    }

    private static async Task<(IReadOnlySet<string>? UniqueColumnNames, int TableRowCount)>
        ComputeInMemoryTableColumnUniquenessAsync(
            DbContext dbContext,
            IEntityType entityType,
            IProperty pkProp,
            IReadOnlyDictionary<string, string?> victimValues,
            ILogger logger,
            CancellationToken cancellationToken)
    {
        try
        {
            MethodInfo? genericMethod = typeof(FlowDataStateOracle).GetMethod(
                nameof(ComputeInMemoryTableColumnUniquenessCoreAsync),
                BindingFlags.NonPublic | BindingFlags.Static);
            if (genericMethod is null)
            {
                logger.LogDebug(
                    "[FlowDataStateOracle] In-memory table uniqueness helper method not found for '{EntityType}'.",
                    entityType.ClrType.Name);
                return (null, 0);
            }

            MethodInfo closedMethod = genericMethod.MakeGenericMethod(entityType.ClrType);
            object? taskObj = closedMethod.Invoke(
                null,
                [dbContext, entityType, pkProp, victimValues, cancellationToken]);
            if (taskObj is Task<(IReadOnlySet<string>? UniqueColumnNames, int TableRowCount)> task)
            {
                return await task.ConfigureAwait(false);
            }

            return (null, 0);
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[FlowDataStateOracle] Failed computing in-memory table column uniqueness for '{EntityType}': {Message}",
                entityType.ClrType.Name,
                ex.Message);
            return (null, 0);
        }
    }

    private static async Task<(IReadOnlySet<string>? UniqueColumnNames, int TableRowCount)>
        ComputeInMemoryTableColumnUniquenessCoreAsync<TEntity>(
            DbContext dbContext,
            IEntityType entityType,
            IProperty pkProp,
            IReadOnlyDictionary<string, string?> victimValues,
            CancellationToken cancellationToken)
        where TEntity : class
    {
        List<TEntity> sampled = await dbContext.Set<TEntity>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Take(MaxTableUniquenessSampleRows)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        PropertyInfo? pkPropInfo = pkProp.PropertyInfo;
        if (pkPropInfo is null
            || !victimValues.TryGetValue(pkProp.Name, out string? rawVictimPk)
            || string.IsNullOrWhiteSpace(rawVictimPk))
        {
            return (null, 0);
        }

        string victimPk = rawVictimPk.Trim();
        List<(string Name, PropertyInfo PropInfo, string VictimVal)> trackedProps = [];
        foreach (IProperty prop in entityType.GetProperties())
        {
            PropertyInfo? propInfo = prop.PropertyInfo;
            if (propInfo is null)
            {
                continue;
            }

            if (victimValues.TryGetValue(prop.Name, out string? rawVal) && !string.IsNullOrWhiteSpace(rawVal))
            {
                trackedProps.Add((prop.Name, propInfo, rawVal.Trim()));
            }
        }

        bool[] sharedInOtherRow = new bool[trackedProps.Count];
        bool sawVictimRow = false;
        int otherRows = 0;

        foreach (TEntity row in sampled)
        {
            string? rowPk = NormalizeColumnValue(pkPropInfo.GetValue(row))?.Trim();
            if (!sawVictimRow
                && !string.IsNullOrWhiteSpace(rowPk)
                && string.Equals(rowPk, victimPk, StringComparison.OrdinalIgnoreCase))
            {
                sawVictimRow = true;
                continue;
            }

            otherRows++;
            for (int i = 0; i < trackedProps.Count; i++)
            {
                if (sharedInOtherRow[i])
                {
                    continue;
                }

                string? otherVal = NormalizeColumnValue(trackedProps[i].PropInfo.GetValue(row))?.Trim();
                if (!string.IsNullOrWhiteSpace(otherVal)
                    && string.Equals(otherVal, trackedProps[i].VictimVal, StringComparison.OrdinalIgnoreCase))
                {
                    sharedInOtherRow[i] = true;
                }
            }
        }

        int tableRowCount = otherRows + 1;
        if (tableRowCount < 2)
        {
            return (null, tableRowCount);
        }

        HashSet<string> uniqueColumns = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < trackedProps.Count; i++)
        {
            if (!sharedInOtherRow[i])
            {
                uniqueColumns.Add(trackedProps[i].Name);
            }
        }

        return (uniqueColumns, tableRowCount);
    }

    private static List<DbContext> ResolveActiveDbContexts(IServiceProvider scopedProvider, ILogger logger)
    {
        List<DbContext> contexts = [];
        HashSet<Type> seen = [];

        foreach (Type dbContextType in DiscoverLoadedDbContextTypes(logger))
        {
            try
            {
                if (scopedProvider.GetService(dbContextType) is DbContext resolved && seen.Add(resolved.GetType()))
                {
                    contexts.Add(resolved);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[FlowDataStateOracle] Skipping DbContext '{DbContextType}' that could not be resolved from scope: {Message}",
                    dbContextType.FullName,
                    ex.Message);
            }
        }

        try
        {
            if (scopedProvider.GetService(typeof(DbContext)) is DbContext baseContext && seen.Add(baseContext.GetType()))
            {
                contexts.Add(baseContext);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[FlowDataStateOracle] Skipping base DbContext resolution: {Message}",
                ex.Message);
        }

        return contexts;
    }

    private static IReadOnlyList<Type> DiscoverLoadedDbContextTypes(ILogger logger)
    {
        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        lock (DbContextCacheLock)
        {
            if (_cachedAssemblyCount == assemblies.Length)
            {
                return _cachedDbContextTypes;
            }
        }

        List<Type> found = [];
        foreach (Assembly assembly in assemblies)
        {
            if (assembly.IsDynamic)
            {
                continue;
            }

            string? name = assembly.GetName().Name;
            if (string.IsNullOrWhiteSpace(name)
                || name.StartsWith("System.", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.", StringComparison.Ordinal)
                || string.Equals(name, "netstandard", StringComparison.Ordinal)
                || string.Equals(name, "mscorlib", StringComparison.Ordinal))
            {
                continue;
            }

            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException rtle)
            {
                types = rtle.Types.Where(static t => t is not null).Cast<Type>().ToArray();
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[FlowDataStateOracle] Failed enumerating DbContext types in assembly '{Assembly}': {Message}",
                    name,
                    ex.Message);
                continue;
            }

            foreach (Type type in types)
            {
                if (type.IsClass
                    && !type.IsAbstract
                    && !type.IsGenericTypeDefinition
                    && typeof(DbContext).IsAssignableFrom(type))
                {
                    found.Add(type);
                }
            }
        }

        lock (DbContextCacheLock)
        {
            _cachedAssemblyCount = assemblies.Length;
            _cachedDbContextTypes = found;
        }

        return found;
    }

    private static int ComputeEntityHintPriority(IEntityType entityType, string? normalizedHint, string? singularHint)
    {
        if (string.IsNullOrWhiteSpace(normalizedHint))
        {
            return 1;
        }

        string clrName = NormalizeEntityToken(entityType.ClrType.Name) ?? string.Empty;
        string tableName = NormalizeEntityToken(entityType.GetTableName()) ?? string.Empty;
        string clrSingular = ResourceFlowGraphBuilder.SingularizeResourceName(clrName);
        string tableSingular = ResourceFlowGraphBuilder.SingularizeResourceName(tableName);

        if (string.Equals(tableName, normalizedHint, StringComparison.OrdinalIgnoreCase)
            || string.Equals(clrName, normalizedHint, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(singularHint)
                && (string.Equals(clrSingular, singularHint, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(tableSingular, singularHint, StringComparison.OrdinalIgnoreCase))))
        {
            return 3;
        }

        if ((!string.IsNullOrWhiteSpace(singularHint)
                && (tableName.Contains(singularHint, StringComparison.OrdinalIgnoreCase)
                    || clrName.Contains(singularHint, StringComparison.OrdinalIgnoreCase)))
            || tableName.Contains(normalizedHint, StringComparison.OrdinalIgnoreCase)
            || clrName.Contains(normalizedHint, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return 0;
    }

    private static string? ResolveExplicitTableMapping(
        string? rawHint,
        string? normalizedHint,
        IReadOnlyDictionary<string, string>? explicitTableMappings)
    {
        if (explicitTableMappings is null || explicitTableMappings.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(rawHint)
            && explicitTableMappings.TryGetValue(rawHint.Trim(), out string? directMatch)
            && !string.IsNullOrWhiteSpace(directMatch))
        {
            return directMatch.Trim();
        }

        foreach ((string key, string value) in explicitTableMappings)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if ((!string.IsNullOrWhiteSpace(rawHint) && string.Equals(key.Trim(), rawHint.Trim(), StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(normalizedHint)
                    && string.Equals(NormalizeEntityToken(key), normalizedHint, StringComparison.OrdinalIgnoreCase)))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static bool ContainsMarkerInResponse(string? responseBody, string[] markers)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        string trimmed = responseBody.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    bool hasTrueSuccess = HasTrueSuccessFlag(doc.RootElement);
                    bool isStructuredError = ResponseEnvelopeInspector.IsStructuredErrorEnvelopeObject(doc.RootElement);
                    if (hasTrueSuccess && !isStructuredError)
                    {
                        return false;
                    }

                    List<string> diagnosticStrings = [];
                    CollectDiagnosticStringsFromJsonObject(doc.RootElement, isStructuredError, depth: 0, diagnosticStrings);
                    return AnyStringMatchesMarkers(diagnosticStrings, markers);
                }

                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    List<string> stringElements = [];
                    foreach (JsonElement item in doc.RootElement.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string? val = item.GetString();
                            if (!string.IsNullOrWhiteSpace(val))
                            {
                                stringElements.Add(val);
                            }
                        }
                    }

                    return AnyStringMatchesMarkers(stringElements, markers);
                }

                if (doc.RootElement.ValueKind == JsonValueKind.String)
                {
                    string? rawStr = doc.RootElement.GetString();
                    return !string.IsNullOrWhiteSpace(rawStr) && MatchesAnyMarker(rawStr, markers);
                }

                return false;
            }
            catch (JsonException ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[FlowDataStateOracle] Response body starting with JSON delimiter failed to parse; evaluating fallback marker scan: {Message}",
                    ex.Message);

                if (trimmed.StartsWith('{')
                    && TruncatedSuccessEnvelopeFlagRegex.IsMatch(trimmed)
                    && !ResponseEnvelopeInspector.TryDetectStructuredErrorEnvelope(trimmed, out _))
                {
                    return false;
                }
            }
        }

        return MatchesAnyMarker(responseBody, markers);
    }

    private static bool HasTrueSuccessFlag(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (SuccessEnvelopeFlagKeys.Contains(prop.Name) && prop.Value.ValueKind == JsonValueKind.True)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasProblemDetailsSignature(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, "status", StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.Number
                && prop.Value.TryGetInt32(out int statusCode)
                && statusCode >= 400)
            {
                return true;
            }

            if (string.Equals(prop.Name, "detail", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "type", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "instance", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "errors", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "errorCode", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectDiagnosticStringsFromJsonObject(
        JsonElement obj,
        bool isStructuredError,
        int depth,
        List<string> results)
    {
        if (depth > 4 || obj.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        bool allowTitle = isStructuredError || HasProblemDetailsSignature(obj);

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (DiagnosticErrorFieldNames.Contains(prop.Name)
                || (allowTitle && string.Equals(prop.Name, "title", StringComparison.OrdinalIgnoreCase)))
            {
                CollectStringsFromErrorValue(prop.Value, depth + 1, results);
                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.Object
                && WrapperKeys.Any(k => string.Equals(k, prop.Name, StringComparison.OrdinalIgnoreCase))
                && ResponseEnvelopeInspector.IsStructuredErrorEnvelopeObject(prop.Value))
            {
                CollectDiagnosticStringsFromJsonObject(prop.Value, isStructuredError: true, depth + 1, results);
            }
        }
    }

    private static void CollectStringsFromErrorValue(JsonElement element, int depth, List<string> results)
    {
        if (depth > 6)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
            {
                string? val = element.GetString();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    results.Add(val);
                }

                break;
            }
            case JsonValueKind.Array:
            {
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CollectStringsFromErrorValue(item, depth + 1, results);
                }

                break;
            }
            case JsonValueKind.Object:
            {
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    CollectStringsFromErrorValue(prop.Value, depth + 1, results);
                }

                break;
            }
        }
    }

    private static bool AnyStringMatchesMarkers(List<string> values, string[] markers)
    {
        foreach (string val in values)
        {
            if (MatchesAnyMarker(val, markers))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesAnyMarker(string text, string[] markers)
    {
        foreach (string marker in markers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? NormalizeEntityToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw
            .Trim()
            .Trim('"', '`', '[', ']');
        int slashIdx = trimmed.LastIndexOf('/');
        if (slashIdx >= 0 && slashIdx + 1 < trimmed.Length)
        {
            trimmed = trimmed[(slashIdx + 1)..];
        }

        int dotIdx = trimmed.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx + 1 < trimmed.Length)
        {
            trimmed = trimmed[(dotIdx + 1)..];
        }

        return trimmed
            .Trim('"', '`', '[', ']')
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();
    }

    private static bool TryConvertPrimaryKey(string rawId, Type targetType, out object? converted)
    {
        Type unwrapped = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (unwrapped == typeof(string))
        {
            converted = rawId;
            return true;
        }

        if (unwrapped == typeof(Guid))
        {
            if (Guid.TryParse(rawId, out Guid g))
            {
                converted = g;
                return true;
            }

            converted = null;
            return false;
        }

        if (unwrapped == typeof(long))
        {
            if (long.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
            {
                converted = l;
                return true;
            }

            converted = null;
            return false;
        }

        if (unwrapped == typeof(int))
        {
            if (int.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i))
            {
                converted = i;
                return true;
            }

            converted = null;
            return false;
        }

        if (unwrapped == typeof(short))
        {
            if (short.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out short s))
            {
                converted = s;
                return true;
            }

            converted = null;
            return false;
        }

        if (unwrapped == typeof(ulong))
        {
            if (ulong.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong ul))
            {
                converted = ul;
                return true;
            }

            converted = null;
            return false;
        }

        if (unwrapped == typeof(uint))
        {
            if (uint.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint ui))
            {
                converted = ui;
                return true;
            }

            converted = null;
            return false;
        }

        converted = null;
        return false;
    }

    private static string FormatQualifiedTableName(string providerName, string? schema, string tableName)
    {
        bool isSqlite = providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase);
        if (isSqlite || string.IsNullOrWhiteSpace(schema))
        {
            return QuoteIdentifier(providerName, tableName);
        }

        return $"{QuoteIdentifier(providerName, schema)}.{QuoteIdentifier(providerName, tableName)}";
    }

    private static string QuoteIdentifier(string providerName, string identifier)
    {
        if (providerName.Contains("Npgsql", StringComparison.OrdinalIgnoreCase)
            || providerName.Contains("Postgres", StringComparison.OrdinalIgnoreCase)
            || providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            return $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }

        if (providerName.Contains("MySql", StringComparison.OrdinalIgnoreCase)
            || providerName.Contains("Pomelo", StringComparison.OrdinalIgnoreCase)
            || providerName.Contains("MariaDb", StringComparison.OrdinalIgnoreCase))
        {
            return $"`{identifier.Replace("`", "``", StringComparison.Ordinal)}`";
        }

        return $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";
    }

    private static string? NormalizeColumnValue(object? value)
    {
        if (value is null || value is DBNull)
        {
            return null;
        }

        if (value is byte[] bytes)
        {
            return Convert.ToHexString(bytes);
        }

        if (value is DateTime dt)
        {
            return dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        }

        if (value is DateTimeOffset dto)
        {
            return dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        }

        if (value is Guid guid)
        {
            return guid.ToString("D");
        }

        if (value is IFormattable formattable)
        {
            return formattable.ToString(null, CultureInfo.InvariantCulture);
        }

        return value.ToString();
    }

    private static void InspectZeroEffectCounters(
        JsonElement obj,
        int depth,
        ref bool foundZero,
        ref bool foundPositive)
    {
        if (depth > 4 || obj.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (ZeroEffectCounterKeys.Contains(prop.Name) && prop.Value.ValueKind == JsonValueKind.Number)
            {
                if (prop.Value.TryGetInt64(out long count))
                {
                    if (count == 0)
                    {
                        foundZero = true;
                    }
                    else if (count > 0)
                    {
                        foundPositive = true;
                    }
                }
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object
                && WrapperKeys.Any(k => string.Equals(k, prop.Name, StringComparison.OrdinalIgnoreCase)))
            {
                InspectZeroEffectCounters(prop.Value, depth + 1, ref foundZero, ref foundPositive);
            }
        }
    }

    private static bool IsEmptyOrTrivialPayload(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
            case JsonValueKind.True:
            case JsonValueKind.False:
                return true;
            case JsonValueKind.String:
                return string.IsNullOrWhiteSpace(element.GetString());
            case JsonValueKind.Array:
                return element.GetArrayLength() == 0;
            case JsonValueKind.Object:
            {
                bool hasAnyProp = false;
                bool hasNonEmptyCollection = false;
                bool hasAnyCollection = false;
                bool hasNonMetaScalar = false;

                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    hasAnyProp = true;
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                    {
                        hasAnyCollection = true;
                        if (prop.Value.GetArrayLength() > 0)
                        {
                            hasNonEmptyCollection = true;
                        }

                        continue;
                    }

                    if (PaginationMetadataKeys.Contains(prop.Name) || GenericMetadataKeys.Contains(prop.Name))
                    {
                        continue;
                    }

                    if (prop.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(prop.Value.GetString()))
                        {
                            continue;
                        }

                        hasNonMetaScalar = true;
                    }
                }

                if (!hasAnyProp)
                {
                    return true;
                }

                if (hasAnyCollection && !hasNonEmptyCollection && !hasNonMetaScalar)
                {
                    return true;
                }

                return !hasNonEmptyCollection && !hasNonMetaScalar;
            }
            default:
                return false;
        }
    }

    private static bool IsEchoedRequestOnlyWithEmptyCollections(JsonElement payload, HashSet<string> echoedValues)
    {
        if (payload.ValueKind != JsonValueKind.Object || echoedValues.Count == 0)
        {
            return false;
        }

        bool sawEchoedValue = false;
        foreach (JsonProperty prop in payload.EnumerateObject())
        {
            if (PaginationMetadataKeys.Contains(prop.Name) || GenericMetadataKeys.Contains(prop.Name))
            {
                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.Array)
            {
                if (prop.Value.GetArrayLength() > 0)
                {
                    return false;
                }

                continue;
            }

            if (prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }

            string? scalar = ExtractScalarString(prop.Value);
            if (!string.IsNullOrWhiteSpace(scalar) && echoedValues.Contains(scalar))
            {
                sawEchoedValue = true;
                continue;
            }

            return false;
        }

        return sawEchoedValue;
    }

    private static string? ExtractIdentityFromSnapshot(
        FlowEntityRowSnapshot? snapshot,
        IReadOnlySet<string> candidateColumnNames)
    {
        if (snapshot is not { Found: true } || snapshot.ColumnValues.Count == 0)
        {
            return null;
        }

        foreach ((string colName, string? colVal) in snapshot.ColumnValues)
        {
            if (string.IsNullOrWhiteSpace(colVal))
            {
                continue;
            }

            string normalized = colName.Replace("_", string.Empty, StringComparison.Ordinal).Trim();
            if (candidateColumnNames.Contains(normalized))
            {
                return colVal.Trim();
            }
        }

        return null;
    }

    private enum ElementOwnershipBucket
    {
        Remaining = 0,
        ConfirmedAttackerOwned = 1,
        CallerIdentityOnlyAmbiguous = 2
    }

    private sealed record VerifiablePayloadElement(
        JsonElement Element,
        bool IsNested,
        List<string> ExtractedIds,
        string? SourcePropertyName = null,
        bool IsFromSecondaryArray = false);

    private sealed record CollectedPayloadElements(
        List<VerifiablePayloadElement> Elements,
        bool IsCollectionPayload,
        int TotalUniqueExtractedIds,
        HashSet<string> AllExtractedIds);

    private static CollectedPayloadElements CollectVerifiablePayloadElements(
        JsonElement payload,
        string? snapshotPkColumnName)
    {
        List<VerifiablePayloadElement> elements = [];
        bool isCollectionPayload = false;

        if (payload.ValueKind == JsonValueKind.Array)
        {
            isCollectionPayload = true;
            foreach (JsonElement item in payload.EnumerateArray())
            {
                List<string> itemIds = ExtractPrimaryEntityIdsFromElement(item, snapshotPkColumnName);
                elements.Add(new VerifiablePayloadElement(item, IsNested: false, itemIds));
                CollectNestedVerifiableObjects(item, snapshotPkColumnName, elements, depth: 0);
            }
        }
        else if (payload.ValueKind == JsonValueKind.Object)
        {
            // B2: Collect ALL array properties without filtering by PaginatedCollectionKeys or WrapperKeys.
            List<(string PropName, JsonElement Value)> arrayProps = [];
            bool hasNonMetaNonArrayDomainProp = false;

            foreach (JsonProperty prop in payload.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    arrayProps.Add((prop.Name, prop.Value));
                    continue;
                }

                if (PaginationMetadataKeys.Contains(prop.Name) || GenericMetadataKeys.Contains(prop.Name))
                {
                    continue;
                }

                if (prop.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(prop.Value.GetString()))
                    {
                        continue;
                    }

                    hasNonMetaNonArrayDomainProp = true;
                }
            }

            if (arrayProps.Count > 0 && !hasNonMetaNonArrayDomainProp)
            {
                isCollectionPayload = true;
                for (int arrIdx = 0; arrIdx < arrayProps.Count; arrIdx++)
                {
                    (string propName, JsonElement arr) = arrayProps[arrIdx];
                    bool isSecondary = arrIdx > 0 || !PaginatedCollectionKeys.Contains(propName);
                    foreach (JsonElement item in arr.EnumerateArray())
                    {
                        List<string> itemIds = ExtractPrimaryEntityIdsFromElement(item, snapshotPkColumnName);
                        elements.Add(new VerifiablePayloadElement(
                            item,
                            IsNested: false,
                            itemIds,
                            SourcePropertyName: propName,
                            IsFromSecondaryArray: isSecondary));
                        CollectNestedVerifiableObjects(item, snapshotPkColumnName, elements, depth: 0);
                    }
                }
            }
            else
            {
                List<string> rootIds = ExtractPrimaryEntityIdsFromElement(payload, snapshotPkColumnName);
                elements.Add(new VerifiablePayloadElement(payload, IsNested: false, rootIds));
                CollectNestedVerifiableObjects(payload, snapshotPkColumnName, elements, depth: 0);
            }
        }
        else
        {
            elements.Add(new VerifiablePayloadElement(payload, IsNested: false, []));
        }

        HashSet<string> allExtractedIds = new(StringComparer.OrdinalIgnoreCase);
        foreach (VerifiablePayloadElement elem in elements)
        {
            foreach (string id in elem.ExtractedIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    allExtractedIds.Add(id);
                }
            }
        }

        return new CollectedPayloadElements(elements, isCollectionPayload, allExtractedIds.Count, allExtractedIds);
    }

    private static void CollectNestedVerifiableObjects(
        JsonElement parent,
        string? snapshotPkColumnName,
        List<VerifiablePayloadElement> target,
        int depth)
    {
        if (depth >= 8)
        {
            return;
        }

        if (parent.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in parent.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    List<string> childIds = ExtractPrimaryEntityIdsFromElement(prop.Value, snapshotPkColumnName);
                    if (childIds.Count > 0)
                    {
                        target.Add(new VerifiablePayloadElement(
                            prop.Value,
                            IsNested: true,
                            childIds,
                            SourcePropertyName: prop.Name));
                    }

                    CollectNestedVerifiableObjects(prop.Value, snapshotPkColumnName, target, depth + 1);
                }
                else if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object)
                        {
                            List<string> itemIds = ExtractPrimaryEntityIdsFromElement(item, snapshotPkColumnName);
                            if (itemIds.Count > 0)
                            {
                                target.Add(new VerifiablePayloadElement(
                                    item,
                                    IsNested: true,
                                    itemIds,
                                    SourcePropertyName: prop.Name,
                                    IsFromSecondaryArray: true));
                            }

                            CollectNestedVerifiableObjects(item, snapshotPkColumnName, target, depth + 1);
                        }
                        else if (item.ValueKind == JsonValueKind.Array)
                        {
                            CollectNestedVerifiableObjects(item, snapshotPkColumnName, target, depth + 1);
                        }
                    }
                }
            }
        }
        else if (parent.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in parent.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    List<string> itemIds = ExtractPrimaryEntityIdsFromElement(item, snapshotPkColumnName);
                    if (itemIds.Count > 0)
                    {
                        target.Add(new VerifiablePayloadElement(
                            item,
                            IsNested: true,
                            itemIds,
                            IsFromSecondaryArray: true));
                    }

                    CollectNestedVerifiableObjects(item, snapshotPkColumnName, target, depth + 1);
                }
                else if (item.ValueKind == JsonValueKind.Array)
                {
                    CollectNestedVerifiableObjects(item, snapshotPkColumnName, target, depth + 1);
                }
            }
        }
    }

    private static List<string> ExtractPrimaryEntityIdsFromElement(
        JsonElement element,
        string? snapshotPkColumnName)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        List<string> exactPrimaryIds = [];
        List<string> fallbackEntityIds = [];
        HashSet<string> seenExact = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenFallback = new(StringComparer.OrdinalIgnoreCase);

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (!IsEntityIdentityPropertyName(prop.Name, snapshotPkColumnName))
            {
                continue;
            }

            string? scalar = ExtractScalarString(prop.Value);
            if (string.IsNullOrWhiteSpace(scalar))
            {
                continue;
            }

            string normalized = NormalizeColumnIdentifier(prop.Name);
            bool isExactPrimary = (!string.IsNullOrWhiteSpace(snapshotPkColumnName)
                    && string.Equals(normalized, snapshotPkColumnName, StringComparison.OrdinalIgnoreCase))
                || PrimaryIdFieldNames.Contains(normalized);

            if (isExactPrimary)
            {
                if (seenExact.Add(scalar))
                {
                    exactPrimaryIds.Add(scalar);
                }
            }
            else if (!normalized.StartsWith("parent", StringComparison.OrdinalIgnoreCase)
                && seenFallback.Add(scalar))
            {
                fallbackEntityIds.Add(scalar);
            }
        }

        return exactPrimaryIds.Count > 0 ? exactPrimaryIds : fallbackEntityIds;
    }

    private static string? ResolveSnapshotTenantColumnName(
        FlowEntityRowSnapshot? ownerSnapshot,
        string? snapshotPkColumnName,
        string? victimTenantId,
        string? victimUserId)
        => CrossTenantOwnershipResolver.ResolveDirectTenantColumnName(
            ownerSnapshot,
            snapshotPkColumnName,
            expectedTenantValue: victimTenantId,
            excludedUserValue: victimUserId);

    private static string? ResolveSnapshotOwnerColumnName(
        FlowEntityRowSnapshot? ownerSnapshot,
        string? snapshotPkColumnName,
        string? tableTenantColumnName,
        string? victimUserId,
        string? victimTenantId)
        => CrossTenantOwnershipResolver.ResolveDirectOwnerUserColumnName(
            ownerSnapshot,
            snapshotPkColumnName,
            tenantColumnName: tableTenantColumnName,
            expectedUserValue: victimUserId,
            excludedTenantValue: victimTenantId);

    private static async Task<(bool HasLiveTenantPath, string? ResolvedParentTenantId, string? TenantOwnershipPath, IReadOnlyDictionary<string, string?>? ResolvedParentRowValues, IReadOnlyList<ResolvedParentFkPath>? ResolvedParentFkPaths)>
        ResolveLiveDbTenantScopePathRelationalAsync(
            DbConnection connection,
            string providerName,
            IEntityType rootEntityType,
            IReadOnlyDictionary<string, string?> rootRowValues,
            ILogger logger,
            CancellationToken cancellationToken)
    {
        if (CrossTenantOwnershipResolver.EntityHasDirectTenantColumn(rootEntityType, isRelational: true))
        {
            return (true, null, null, null, null);
        }

        const int maxFkDepth = 5;
        bool isSqlite = providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase);
        List<ResolvedParentFkPath> collectedPaths = [];
        Queue<(IEntityType Entity, IReadOnlyDictionary<string, string?> RowValues, int Depth, string Path, string FkKeyPrefix, HashSet<IEntityType> PathVisited)> queue = new();
        queue.Enqueue((rootEntityType, rootRowValues, 0, string.Empty, string.Empty, [rootEntityType]));

        while (queue.Count > 0)
        {
            (IEntityType current, IReadOnlyDictionary<string, string?> currentRow, int depth, string currentPath, string fkKeyPrefix, HashSet<IEntityType> pathVisited) = queue.Dequeue();
            if (depth >= maxFkDepth)
            {
                continue;
            }

            string? currentTable = current.GetTableName();
            string? currentSchema = current.GetSchema();
            StoreObjectIdentifier? currentStoreObject = !string.IsNullOrWhiteSpace(currentTable)
                ? StoreObjectIdentifier.Table(currentTable, currentSchema)
                : null;

            List<IForeignKey> orderedFks = current.GetForeignKeys()
                .Where(fk => CrossTenantOwnershipResolver.IsQualifyingStructuralOwnershipForeignKey(fk, currentStoreObject))
                .OrderBy(static fk => fk.Properties[0].Name, StringComparer.Ordinal)
                .ThenBy(static fk => fk.PrincipalEntityType.Name, StringComparer.Ordinal)
                .ToList();

            foreach (IForeignKey fk in orderedFks)
            {
                IProperty fkProp = fk.Properties[0];
                string fkColName = currentStoreObject.HasValue
                    ? (fkProp.GetColumnName(currentStoreObject.Value) ?? fkProp.GetColumnName() ?? fkProp.Name)
                    : fkProp.Name;

                if (!TryReadNonEmptyFkValue(currentRow, fkColName, fkProp.Name, out string? rawFkVal)
                    || string.IsNullOrWhiteSpace(rawFkVal))
                {
                    continue;
                }

                IEntityType principal = fk.PrincipalEntityType;
                if (pathVisited.Contains(principal))
                {
                    continue;
                }

                IKey? principalPk = principal.FindPrimaryKey();
                if (principalPk is null || principalPk.Properties.Count != 1)
                {
                    continue;
                }

                string? principalTable = principal.GetTableName();
                string? principalSchema = principal.GetSchema();
                if (string.IsNullOrWhiteSpace(principalTable))
                {
                    continue;
                }

                IProperty principalPkProp = principalPk.Properties[0];
                StoreObjectIdentifier principalStoreObj = StoreObjectIdentifier.Table(principalTable, principalSchema);
                string? principalPkCol = principalPkProp.GetColumnName(principalStoreObj) ?? principalPkProp.GetColumnName();
                if (string.IsNullOrWhiteSpace(principalPkCol))
                {
                    continue;
                }

                if (!TryConvertPrimaryKey(rawFkVal, principalPkProp.ClrType, out object? convertedParentKey)
                    || convertedParentKey is null)
                {
                    continue;
                }

                Dictionary<string, string?>? parentRow = null;
                try
                {
                    string quotedParentTable = FormatQualifiedTableName(providerName, principalSchema, principalTable);
                    string quotedParentPk = QuoteIdentifier(providerName, principalPkCol);
                    parentRow = await ExecuteRowQueryAsync(
                            connection,
                            $"SELECT * FROM {quotedParentTable} WHERE {quotedParentPk} = @p0",
                            convertedParentKey,
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (parentRow is null && isSqlite && convertedParentKey is Guid guidParentKey)
                    {
                        parentRow = await ExecuteRowQueryAsync(
                                connection,
                                $"SELECT * FROM {quotedParentTable} WHERE UPPER({quotedParentPk}) = UPPER(@p0)",
                                guidParentKey.ToString("D"),
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[FlowDataStateOracle] Live parent FK lookup failed for '{ParentTable}' key '{ParentKey}': {Message}",
                        principalTable,
                        rawFkVal,
                        ex.Message);
                    continue;
                }

                if (parentRow is null)
                {
                    continue;
                }

                string stepPath = string.IsNullOrEmpty(currentPath)
                    ? $"RequiredFk:{currentTable ?? current.ClrType.Name}.{fkColName}->{principalTable}"
                    : $"{currentPath}->{principalTable}";
                string fkKey = string.IsNullOrEmpty(fkKeyPrefix)
                    ? $"{fkColName}->{principalTable}"
                    : $"{fkKeyPrefix}->{fkColName}->{principalTable}";

                if (TryFindDirectTenantHintValue(parentRow, out string? tenantColName, out string? parentTenantVal))
                {
                    collectedPaths.Add(new ResolvedParentFkPath(
                        FkKey: fkKey,
                        PathDescription: stepPath,
                        PrincipalTableName: principalTable,
                        TenantColumnName: tenantColName,
                        ResolvedTenantValue: parentTenantVal,
                        ParentRowValues: parentRow));
                    continue;
                }

                collectedPaths.Add(new ResolvedParentFkPath(
                    FkKey: fkKey,
                    PathDescription: stepPath,
                    PrincipalTableName: principalTable,
                    TenantColumnName: null,
                    ResolvedTenantValue: null,
                    ParentRowValues: parentRow));

                HashSet<IEntityType> nextVisited = [.. pathVisited, principal];
                queue.Enqueue((principal, parentRow, depth + 1, stepPath, fkKey, nextVisited));
            }
        }

        return SummarizeCollectedParentFkPaths(collectedPaths);
    }

    private static async Task<(bool HasLiveTenantPath, string? ResolvedParentTenantId, string? TenantOwnershipPath, IReadOnlyDictionary<string, string?>? ResolvedParentRowValues, IReadOnlyList<ResolvedParentFkPath>? ResolvedParentFkPaths)>
        ResolveLiveDbTenantScopePathInMemoryAsync(
            DbContext dbContext,
            IEntityType rootEntityType,
            IReadOnlyDictionary<string, string?> rootRowValues,
            ILogger logger,
            CancellationToken cancellationToken)
    {
        if (CrossTenantOwnershipResolver.EntityHasDirectTenantColumn(rootEntityType, isRelational: false))
        {
            return (true, null, null, null, null);
        }

        const int maxFkDepth = 5;
        List<ResolvedParentFkPath> collectedPaths = [];
        Queue<(IEntityType Entity, IReadOnlyDictionary<string, string?> RowValues, int Depth, string Path, string FkKeyPrefix, HashSet<IEntityType> PathVisited)> queue = new();
        queue.Enqueue((rootEntityType, rootRowValues, 0, string.Empty, string.Empty, [rootEntityType]));

        while (queue.Count > 0)
        {
            (IEntityType current, IReadOnlyDictionary<string, string?> currentRow, int depth, string currentPath, string fkKeyPrefix, HashSet<IEntityType> pathVisited) = queue.Dequeue();
            if (depth >= maxFkDepth)
            {
                continue;
            }

            List<IForeignKey> orderedFks = current.GetForeignKeys()
                .Where(static fk => CrossTenantOwnershipResolver.IsQualifyingStructuralOwnershipForeignKey(fk, storeObject: null))
                .OrderBy(static fk => fk.Properties[0].Name, StringComparer.Ordinal)
                .ThenBy(static fk => fk.PrincipalEntityType.Name, StringComparer.Ordinal)
                .ToList();

            foreach (IForeignKey fk in orderedFks)
            {
                IProperty fkProp = fk.Properties[0];
                if (!TryReadNonEmptyFkValue(currentRow, fkProp.Name, fkProp.Name, out string? rawFkVal)
                    || string.IsNullOrWhiteSpace(rawFkVal))
                {
                    continue;
                }

                IEntityType principal = fk.PrincipalEntityType;
                if (pathVisited.Contains(principal))
                {
                    continue;
                }

                IKey? principalPk = principal.FindPrimaryKey();
                if (principalPk is null || principalPk.Properties.Count != 1)
                {
                    continue;
                }

                IProperty principalPkProp = principalPk.Properties[0];
                if (!TryConvertPrimaryKey(rawFkVal, principalPkProp.ClrType, out object? convertedParentKey)
                    || convertedParentKey is null)
                {
                    continue;
                }

                Dictionary<string, string?>? parentRow = null;
                try
                {
                    object? parentObj = await dbContext
                        .FindAsync(principal.ClrType, [convertedParentKey], cancellationToken)
                        .ConfigureAwait(false);
                    if (parentObj is null)
                    {
                        continue;
                    }

                    parentRow = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    foreach (IProperty prop in principal.GetProperties())
                    {
                        PropertyInfo? propInfo = prop.PropertyInfo;
                        if (propInfo is null)
                        {
                            continue;
                        }

                        parentRow[prop.Name] = NormalizeColumnValue(propInfo.GetValue(parentObj));
                    }

                    dbContext.Entry(parentObj).State = EntityState.Detached;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[FlowDataStateOracle] InMemory live parent FK lookup failed for '{ParentEntity}' key '{ParentKey}': {Message}",
                        principal.ClrType.Name,
                        rawFkVal,
                        ex.Message);
                    continue;
                }

                string principalName = principal.GetTableName() ?? principal.ClrType.Name;
                string stepPath = string.IsNullOrEmpty(currentPath)
                    ? $"RequiredFk:{current.ClrType.Name}.{fkProp.Name}->{principalName}"
                    : $"{currentPath}->{principalName}";
                string fkKey = string.IsNullOrEmpty(fkKeyPrefix)
                    ? $"{fkProp.Name}->{principalName}"
                    : $"{fkKeyPrefix}->{fkProp.Name}->{principalName}";

                if (TryFindDirectTenantHintValue(parentRow, out string? tenantColName, out string? parentTenantVal))
                {
                    collectedPaths.Add(new ResolvedParentFkPath(
                        FkKey: fkKey,
                        PathDescription: stepPath,
                        PrincipalTableName: principalName,
                        TenantColumnName: tenantColName,
                        ResolvedTenantValue: parentTenantVal,
                        ParentRowValues: parentRow));
                    continue;
                }

                collectedPaths.Add(new ResolvedParentFkPath(
                    FkKey: fkKey,
                    PathDescription: stepPath,
                    PrincipalTableName: principalName,
                    TenantColumnName: null,
                    ResolvedTenantValue: null,
                    ParentRowValues: parentRow));

                HashSet<IEntityType> nextVisited = [.. pathVisited, principal];
                queue.Enqueue((principal, parentRow, depth + 1, stepPath, fkKey, nextVisited));
            }
        }

        return SummarizeCollectedParentFkPaths(collectedPaths);
    }

    private static (bool HasLiveTenantPath, string? ResolvedParentTenantId, string? TenantOwnershipPath, IReadOnlyDictionary<string, string?>? ResolvedParentRowValues, IReadOnlyList<ResolvedParentFkPath>? ResolvedParentFkPaths)
        SummarizeCollectedParentFkPaths(List<ResolvedParentFkPath> collectedPaths)
    {
        if (collectedPaths.Count == 0)
        {
            return (false, null, null, null, null);
        }

        collectedPaths.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.FkKey, b.FkKey));

        List<ResolvedParentFkPath> withTenantCol = collectedPaths
            .Where(static p => !string.IsNullOrWhiteSpace(p.TenantColumnName))
            .ToList();

        if (withTenantCol.Count > 0)
        {
            List<string> distinctNonEmpty = withTenantCol
                .Where(static p => !string.IsNullOrWhiteSpace(p.ResolvedTenantValue))
                .Select(static p => p.ResolvedTenantValue?.Trim() ?? string.Empty)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctNonEmpty.Count == 1)
            {
                ResolvedParentFkPath matched = withTenantCol.First(static p => !string.IsNullOrWhiteSpace(p.ResolvedTenantValue));
                return (
                    true,
                    distinctNonEmpty[0],
                    $"{matched.PathDescription}.{matched.TenantColumnName}",
                    matched.ParentRowValues,
                    collectedPaths);
            }

            if (distinctNonEmpty.Count > 1)
            {
                // Conflicting parent FK paths: do NOT populate legacy ResolvedParentTenantId so legacy callers never pick an arbitrary first FK.
                return (true, null, null, null, collectedPaths);
            }

            ResolvedParentFkPath firstNull = withTenantCol[0];
            return (
                true,
                null,
                $"{firstNull.PathDescription}.{firstNull.TenantColumnName}",
                firstNull.ParentRowValues,
                collectedPaths);
        }

        ResolvedParentFkPath firstParent = collectedPaths[0];
        return (false, null, firstParent.PathDescription, firstParent.ParentRowValues, collectedPaths);
    }

    private static readonly HashSet<string> LinkTableMetadataPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "createddate",
        "createdat",
        "createdon",
        "creationtime",
        "creationtimets",
        "createdusername",
        "updateddate",
        "updatedat",
        "updatedon",
        "modifieddate",
        "modifiedat",
        "modifiedon",
        "modifiedusername",
        "updatedusername",
        "lastmodifiedat",
        "lastmodifieddate",
        "lastmodificationtime",
        "lastmodificationtimets",
        "deletedusername",
        "rowversion",
        "concurrencystamp",
        "timestamp",
        "xmin",
        "isactive",
        "entityid",
        "correlationid",
        "traceid",
        "requestid"
    };

    private static bool IsSoftDeleteBoolProperty(IProperty prop)
    {
        Type unwrapped = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
        if (unwrapped != typeof(bool))
        {
            return false;
        }

        string norm = CrossTenantOwnershipResolver.NormalizeColumnIdentifier(prop.Name);
        return string.Equals(norm, "isdeleted", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "deleted", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "isarchived", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSoftDeleteTimestampProperty(IProperty prop)
    {
        Type unwrapped = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
        if (unwrapped != typeof(DateTime) && unwrapped != typeof(DateTimeOffset) && unwrapped != typeof(long))
        {
            return false;
        }

        string norm = CrossTenantOwnershipResolver.NormalizeColumnIdentifier(prop.Name);
        return string.Equals(norm, "deletedat", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "deleteddate", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "deletedon", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "deletedutc", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "deletiontime", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "deletiontimets", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEligibleLinkTenantClrType(Type clrType)
    {
        Type unwrapped = Nullable.GetUnderlyingType(clrType) ?? clrType;
        return unwrapped == typeof(string)
            || unwrapped == typeof(Guid)
            || unwrapped == typeof(int)
            || unwrapped == typeof(long);
    }

    private static bool HasUniqueOrCompositeKeyCoveringPair(IEntityType linkEntity, IProperty refProp, IProperty tenantProp)
    {
        foreach (IKey key in linkEntity.GetKeys())
        {
            if (key.Properties.Count == 2
                && key.Properties.Contains(refProp)
                && key.Properties.Contains(tenantProp))
            {
                return true;
            }
        }

        foreach (IIndex index in linkEntity.GetIndexes())
        {
            if (index.IsUnique
                && index.Properties.Count == 2
                && index.Properties.Contains(refProp)
                && index.Properties.Contains(tenantProp))
            {
                return true;
            }
        }

        return false;
    }

    private static List<(IProperty RefProp, IProperty TenantProp, List<IProperty> SoftDeleteBoolProps, List<IProperty> SoftDeleteTimestampProps, int DomainColumnCount, bool HasUniqueOrCompositeKey, bool HasAppendOnlyTimestampWithoutMutationAudit)>
        DiscoverCandidateLinkPropertyPairs(IEntityType linkEntity, IEntityType rootEntityType, Type rootPkUnwrappedType)
    {
        List<(IProperty RefProp, IProperty TenantProp, List<IProperty> SoftDeleteBoolProps, List<IProperty> SoftDeleteTimestampProps, int DomainColumnCount, bool HasUniqueOrCompositeKey, bool HasAppendOnlyTimestampWithoutMutationAudit)> pairs = [];
        IKey? linkPk = linkEntity.FindPrimaryKey();
        HashSet<IProperty> singleSurrogatePkProps = [];
        if (linkPk is not null && linkPk.Properties.Count == 1)
        {
            singleSurrogatePkProps.Add(linkPk.Properties[0]);
        }

        List<IProperty> softDeleteBoolProps = [];
        List<IProperty> softDeleteTimestampProps = [];
        List<IProperty> remainingDomainProps = [];
        bool hasCreationOrEventTimestamp = false;
        bool hasMutationAuditOrSoftDelete = false;

        foreach (IProperty prop in linkEntity.GetProperties())
        {
            if (singleSurrogatePkProps.Contains(prop))
            {
                continue;
            }

            if (IsSoftDeleteBoolProperty(prop))
            {
                softDeleteBoolProps.Add(prop);
                hasMutationAuditOrSoftDelete = true;
                continue;
            }

            if (IsSoftDeleteTimestampProperty(prop))
            {
                softDeleteTimestampProps.Add(prop);
                hasMutationAuditOrSoftDelete = true;
                continue;
            }

            string normalizedName = CrossTenantOwnershipResolver.NormalizeColumnIdentifier(prop.Name);
            if (prop.IsConcurrencyToken
                || CrossTenantOwnershipResolver.IsAuditActorColumnName(prop.Name)
                || LinkTableMetadataPropertyNames.Contains(normalizedName))
            {
                string lowerNormalizedName = normalizedName.ToLowerInvariant();
                if (lowerNormalizedName is "updatedat" or "updateddate" or "updatedon" or "updatedatutc" or "updatedtime"
                    or "modifiedat" or "modifieddate" or "modifiedon"
                    or "lastmodifiedat" or "lastmodifieddate" or "lastmodifiedtime" or "lastmodificationtime" or "lastmodificationtimets"
                    or "updatedby" or "modifiedby" or "updatedusername" or "modifiedusername" or "deletedusername")
                {
                    hasMutationAuditOrSoftDelete = true;
                }
                else if (lowerNormalizedName is "createdat" or "createddate" or "createdon" or "createdatutc" or "createdtime"
                    or "creationtime" or "creationtimets" or "timestamp" or "occurredat" or "recordedat" or "loggedat" or "at")
                {
                    hasCreationOrEventTimestamp = true;
                }

                continue;
            }

            remainingDomainProps.Add(prop);
        }

        bool hasAppendOnlyTimestampWithoutMutationAudit = hasCreationOrEventTimestamp && !hasMutationAuditOrSoftDelete;

        if (remainingDomainProps.Count < 2 || remainingDomainProps.Count > 4)
        {
            return pairs;
        }

        HashSet<IProperty> explicitFkPropsToRoot = [];
        foreach (IForeignKey fk in linkEntity.GetForeignKeys())
        {
            if (fk.PrincipalEntityType == rootEntityType && fk.Properties.Count == 1)
            {
                explicitFkPropsToRoot.Add(fk.Properties[0]);
            }
        }

        foreach (IProperty refProp in remainingDomainProps)
        {
            Type refUnwrapped = Nullable.GetUnderlyingType(refProp.ClrType) ?? refProp.ClrType;
            if (refUnwrapped != rootPkUnwrappedType)
            {
                continue;
            }

            foreach (IProperty tenantProp in remainingDomainProps)
            {
                if (ReferenceEquals(refProp, tenantProp) || !IsEligibleLinkTenantClrType(tenantProp.ClrType))
                {
                    continue;
                }

                bool hasExplicitFkOrHint = explicitFkPropsToRoot.Contains(refProp)
                    || CrossTenantOwnershipResolver.IsTenantColumnNameHint(tenantProp.Name);
                int maxDomainCols = hasExplicitFkOrHint ? 4 : 3;
                if (remainingDomainProps.Count > maxDomainCols)
                {
                    continue;
                }

                bool hasUniqueOrCompositeKey = HasUniqueOrCompositeKeyCoveringPair(linkEntity, refProp, tenantProp);
                pairs.Add((refProp, tenantProp, softDeleteBoolProps, softDeleteTimestampProps, remainingDomainProps.Count, hasUniqueOrCompositeKey, hasAppendOnlyTimestampWithoutMutationAudit));
            }
        }

        return pairs;
    }

    private static async Task<IReadOnlyList<CandidateIncomingLinkEvidence>?> ResolveCandidateIncomingLinkTablesRelationalAsync(
        DbConnection connection,
        string providerName,
        DbContext dbContext,
        IEntityType rootEntityType,
        IProperty rootPkProp,
        string rootPkColumn,
        object convertedKey,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        const int maxActiveLinksSample = 256;
        string? rootTable = rootEntityType.GetTableName();
        string? rootSchema = rootEntityType.GetSchema();
        if (string.IsNullOrWhiteSpace(rootTable))
        {
            return null;
        }

        Type rootPkUnwrapped = Nullable.GetUnderlyingType(rootPkProp.ClrType) ?? rootPkProp.ClrType;
        bool isSqlite = providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase);
        bool isSqlServer = providerName.Contains("SqlServer", StringComparison.OrdinalIgnoreCase);
        bool isLimitProvider = IsSqlLimitProvider(providerName);
        string quotedRootTable = FormatQualifiedTableName(providerName, rootSchema, rootTable);
        string quotedRootPk = QuoteIdentifier(providerName, rootPkColumn);

        List<CandidateIncomingLinkEvidence> results = [];
        List<IEntityType> otherEntities = dbContext.Model.GetEntityTypes()
            .Where(et => et != rootEntityType)
            .OrderBy(static et => et.GetTableName() ?? et.ClrType.Name, StringComparer.Ordinal)
            .ToList();

        foreach (IEntityType linkEntity in otherEntities)
        {
            string? linkTable = linkEntity.GetTableName();
            string? linkSchema = linkEntity.GetSchema();
            if (string.IsNullOrWhiteSpace(linkTable)
                || string.Equals(linkTable, rootTable, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            List<(IProperty RefProp, IProperty TenantProp, List<IProperty> SoftDeleteBoolProps, List<IProperty> SoftDeleteTimestampProps, int DomainColumnCount, bool HasUniqueOrCompositeKey, bool HasAppendOnlyTimestampWithoutMutationAudit)> pairs =
                DiscoverCandidateLinkPropertyPairs(linkEntity, rootEntityType, rootPkUnwrapped);
            if (pairs.Count == 0)
            {
                continue;
            }

            StoreObjectIdentifier linkStoreObj = StoreObjectIdentifier.Table(linkTable, linkSchema);
            string quotedLinkTable = FormatQualifiedTableName(providerName, linkSchema, linkTable);

            foreach ((IProperty refProp, IProperty tenantProp, List<IProperty> sdBools, List<IProperty> sdTimestamps, int domainColumnCount, bool hasUniqueOrCompositeKey, bool hasAppendOnlyTimestampWithoutMutationAudit) in pairs)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string? refCol = refProp.GetColumnName(linkStoreObj) ?? refProp.GetColumnName();
                string? tenantCol = tenantProp.GetColumnName(linkStoreObj) ?? tenantProp.GetColumnName();
                if (string.IsNullOrWhiteSpace(refCol) || string.IsNullOrWhiteSpace(tenantCol))
                {
                    continue;
                }

                string quotedRef = QuoteIdentifier(providerName, refCol);
                string quotedTenant = QuoteIdentifier(providerName, tenantCol);

                List<string> softDeletePredicatesStep1 = [];
                List<string> softDeletePredicatesStep2 = [];
                foreach (IProperty sdBool in sdBools)
                {
                    string? sdCol = sdBool.GetColumnName(linkStoreObj) ?? sdBool.GetColumnName();
                    if (!string.IsNullOrWhiteSpace(sdCol))
                    {
                        string qSd = QuoteIdentifier(providerName, sdCol);
                        bool isPostgres = providerName.Contains("Npgsql", StringComparison.OrdinalIgnoreCase)
                            || providerName.Contains("Postgres", StringComparison.OrdinalIgnoreCase);
                        string falseLiteral = isPostgres ? "FALSE" : "0";
                        softDeletePredicatesStep1.Add($"({qSd} = {falseLiteral} OR {qSd} IS NULL)");
                        softDeletePredicatesStep2.Add($"(L.{qSd} = {falseLiteral} OR L.{qSd} IS NULL)");
                    }
                }

                foreach (IProperty sdTs in sdTimestamps)
                {
                    string? sdCol = sdTs.GetColumnName(linkStoreObj) ?? sdTs.GetColumnName();
                    if (!string.IsNullOrWhiteSpace(sdCol))
                    {
                        string qSd = QuoteIdentifier(providerName, sdCol);
                        softDeletePredicatesStep1.Add($"{qSd} IS NULL");
                        softDeletePredicatesStep2.Add($"L.{qSd} IS NULL");
                    }
                }

                string sdWhereStep1 = softDeletePredicatesStep1.Count > 0
                    ? " AND " + string.Join(" AND ", softDeletePredicatesStep1)
                    : string.Empty;
                string sdWhereStep2 = softDeletePredicatesStep2.Count > 0
                    ? " AND " + string.Join(" AND ", softDeletePredicatesStep2)
                    : string.Empty;

                try
                {
                    // Fast Step 1: check active distinct non-empty tenant values linked to THIS target row.
                    List<string> targetActiveTenants = await QueryLinkTargetActiveTenantsAsync(
                            connection,
                            $"SELECT DISTINCT {quotedTenant} FROM {quotedLinkTable} WHERE {quotedRef} = @p0 AND {quotedTenant} IS NOT NULL{sdWhereStep1}",
                            convertedKey,
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (targetActiveTenants.Count == 0 && isSqlite && convertedKey is Guid guidKey)
                    {
                        targetActiveTenants = await QueryLinkTargetActiveTenantsAsync(
                                connection,
                                $"SELECT DISTINCT {quotedTenant} FROM {quotedLinkTable} WHERE UPPER({quotedRef}) = UPPER(@p0) AND {quotedTenant} IS NOT NULL{sdWhereStep1}",
                                guidKey.ToString("D"),
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (targetActiveTenants.Count == 0)
                    {
                        continue;
                    }

                    // Step 2: verify active (RefKey, TenantValue) pairs via INNER JOIN against the real root table PK.
                    string BuildJoinSql(string joinPredicate) => isSqlServer
                        ? $"SELECT DISTINCT TOP {maxActiveLinksSample} L.{quotedRef}, L.{quotedTenant} FROM {quotedLinkTable} L INNER JOIN {quotedRootTable} T ON {joinPredicate} WHERE L.{quotedTenant} IS NOT NULL{sdWhereStep2}"
                        : isLimitProvider
                            ? $"SELECT DISTINCT L.{quotedRef}, L.{quotedTenant} FROM {quotedLinkTable} L INNER JOIN {quotedRootTable} T ON {joinPredicate} WHERE L.{quotedTenant} IS NOT NULL{sdWhereStep2} LIMIT {maxActiveLinksSample}"
                            : $"SELECT DISTINCT L.{quotedRef}, L.{quotedTenant} FROM {quotedLinkTable} L INNER JOIN {quotedRootTable} T ON {joinPredicate} WHERE L.{quotedTenant} IS NOT NULL{sdWhereStep2}";

                    List<KeyValuePair<string, string>> activeLinks = await QueryVerifiedJoinLinkPairsAsync(
                            connection,
                            BuildJoinSql($"L.{quotedRef} = T.{quotedRootPk}"),
                            maxActiveLinksSample,
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (activeLinks.Count == 0 && isSqlite && rootPkUnwrapped == typeof(Guid))
                    {
                        activeLinks = await QueryVerifiedJoinLinkPairsAsync(
                                connection,
                                BuildJoinSql($"UPPER(L.{quotedRef}) = UPPER(T.{quotedRootPk})"),
                                maxActiveLinksSample,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (activeLinks.Count > 0)
                    {
                        results.Add(new CandidateIncomingLinkEvidence(
                            LinkTableName: linkTable,
                            RefColumnName: refCol,
                            TenantColumnName: tenantCol,
                            TargetActiveTenants: targetActiveTenants,
                            ActiveTargetEntityLinks: activeLinks,
                            DomainColumnCount: domainColumnCount,
                            HasUniqueOrCompositeKeyOnRefAndTenant: hasUniqueOrCompositeKey,
                            HasAppendOnlyTimestampWithoutMutationAudit: hasAppendOnlyTimestampWithoutMutationAudit));
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[FlowDataStateOracle] Candidate incoming link query failed for '{LinkTable}' ({RefCol}->{TenantCol}) referencing '{RootTable}': {Message}",
                        linkTable,
                        refCol,
                        tenantCol,
                        rootTable,
                        ex.Message);
                }
            }
        }

        return results.Count > 0 ? results : null;
    }

    private static async Task<List<string>> QueryLinkTargetActiveTenantsAsync(
        DbConnection connection,
        string sql,
        object keyParameterValue,
        CancellationToken cancellationToken)
    {
        List<string> tenants = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        await using DbCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandType = CommandType.Text;

        DbParameter p0 = cmd.CreateParameter();
        p0.ParameterName = "@p0";
        p0.Value = keyParameterValue;
        cmd.Parameters.Add(p0);

        await using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.IsDBNull(0))
            {
                continue;
            }

            string? normalized = NormalizeColumnValue(reader.GetValue(0));
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                string trimmed = normalized.Trim();
                if (seen.Add(trimmed))
                {
                    tenants.Add(trimmed);
                }
            }
        }

        tenants.Sort(StringComparer.Ordinal);
        return tenants;
    }

    private static async Task<List<KeyValuePair<string, string>>> QueryVerifiedJoinLinkPairsAsync(
        DbConnection connection,
        string sql,
        int maxRows,
        CancellationToken cancellationToken)
    {
        List<KeyValuePair<string, string>> pairs = [];

        await using DbCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandType = CommandType.Text;

        await using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (pairs.Count < maxRows && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1))
            {
                continue;
            }

            string? refVal = NormalizeColumnValue(reader.GetValue(0));
            string? tenantVal = NormalizeColumnValue(reader.GetValue(1));
            if (!string.IsNullOrWhiteSpace(refVal) && !string.IsNullOrWhiteSpace(tenantVal))
            {
                pairs.Add(new KeyValuePair<string, string>(refVal.Trim(), tenantVal.Trim()));
            }
        }

        return pairs;
    }

    private static async Task<IReadOnlyList<CandidateIncomingLinkEvidence>?> ResolveCandidateIncomingLinkTablesInMemoryAsync(
        DbContext dbContext,
        IEntityType rootEntityType,
        IProperty rootPkProp,
        object convertedKey,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        Type rootPkUnwrapped = Nullable.GetUnderlyingType(rootPkProp.ClrType) ?? rootPkProp.ClrType;
        string? targetKeyText = NormalizeColumnValue(convertedKey)?.Trim();
        if (string.IsNullOrWhiteSpace(targetKeyText))
        {
            return null;
        }

        HashSet<string>? rootExistingKeys = await LoadInMemoryPrimaryKeySetAsync(
                dbContext,
                rootEntityType,
                rootPkProp,
                logger,
                cancellationToken)
            .ConfigureAwait(false);
        if (rootExistingKeys is null || rootExistingKeys.Count == 0)
        {
            return null;
        }

        List<CandidateIncomingLinkEvidence> results = [];
        List<IEntityType> otherEntities = dbContext.Model.GetEntityTypes()
            .Where(et => et != rootEntityType)
            .OrderBy(static et => et.GetTableName() ?? et.ClrType.Name, StringComparer.Ordinal)
            .ToList();

        foreach (IEntityType linkEntity in otherEntities)
        {
            List<(IProperty RefProp, IProperty TenantProp, List<IProperty> SoftDeleteBoolProps, List<IProperty> SoftDeleteTimestampProps, int DomainColumnCount, bool HasUniqueOrCompositeKey, bool HasAppendOnlyTimestampWithoutMutationAudit)> pairs =
                DiscoverCandidateLinkPropertyPairs(linkEntity, rootEntityType, rootPkUnwrapped);
            if (pairs.Count == 0)
            {
                continue;
            }

            List<object>? linkRows = await LoadInMemoryEntityRowsAsync(dbContext, linkEntity, logger, cancellationToken)
                .ConfigureAwait(false);
            if (linkRows is null || linkRows.Count == 0)
            {
                continue;
            }

            string linkTableName = linkEntity.GetTableName() ?? linkEntity.ClrType.Name;
            foreach ((IProperty refProp, IProperty tenantProp, List<IProperty> sdBools, List<IProperty> sdTimestamps, int domainColumnCount, bool hasUniqueOrCompositeKey, bool hasAppendOnlyTimestampWithoutMutationAudit) in pairs)
            {
                PropertyInfo? refInfo = refProp.PropertyInfo;
                PropertyInfo? tenantInfo = tenantProp.PropertyInfo;
                if (refInfo is null || tenantInfo is null)
                {
                    continue;
                }

                HashSet<string> targetActiveTenants = new(StringComparer.OrdinalIgnoreCase);
                List<KeyValuePair<string, string>> activeLinks = [];
                HashSet<string> seenPairs = new(StringComparer.OrdinalIgnoreCase);

                foreach (object row in linkRows)
                {
                    bool isDeleted = false;
                    foreach (IProperty sdBool in sdBools)
                    {
                        if (sdBool.PropertyInfo?.GetValue(row) is bool b && b)
                        {
                            isDeleted = true;
                            break;
                        }
                    }

                    if (!isDeleted)
                    {
                        foreach (IProperty sdTs in sdTimestamps)
                        {
                            if (sdTs.PropertyInfo?.GetValue(row) is not null)
                            {
                                isDeleted = true;
                                break;
                            }
                        }
                    }

                    if (isDeleted)
                    {
                        continue;
                    }

                    string? refVal = NormalizeColumnValue(refInfo.GetValue(row))?.Trim();
                    string? tenantVal = NormalizeColumnValue(tenantInfo.GetValue(row))?.Trim();
                    if (string.IsNullOrWhiteSpace(refVal) || string.IsNullOrWhiteSpace(tenantVal))
                    {
                        continue;
                    }

                    if (string.Equals(refVal, targetKeyText, StringComparison.OrdinalIgnoreCase))
                    {
                        targetActiveTenants.Add(tenantVal);
                    }

                    if (activeLinks.Count < 256
                        && rootExistingKeys.Contains(refVal)
                        && seenPairs.Add($"{refVal}\u001F{tenantVal}"))
                    {
                        activeLinks.Add(new KeyValuePair<string, string>(refVal, tenantVal));
                    }
                }

                if (targetActiveTenants.Count > 0 && activeLinks.Count > 0)
                {
                    results.Add(new CandidateIncomingLinkEvidence(
                        LinkTableName: linkTableName,
                        RefColumnName: refProp.Name,
                        TenantColumnName: tenantProp.Name,
                        TargetActiveTenants: targetActiveTenants.OrderBy(static t => t, StringComparer.Ordinal).ToList(),
                        ActiveTargetEntityLinks: activeLinks,
                        DomainColumnCount: domainColumnCount,
                        HasUniqueOrCompositeKeyOnRefAndTenant: hasUniqueOrCompositeKey,
                        HasAppendOnlyTimestampWithoutMutationAudit: hasAppendOnlyTimestampWithoutMutationAudit));
                }
            }
        }

        return results.Count > 0 ? results : null;
    }

    private static async Task<HashSet<string>?> LoadInMemoryPrimaryKeySetAsync(
        DbContext dbContext,
        IEntityType entityType,
        IProperty pkProp,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        List<object>? rows = await LoadInMemoryEntityRowsAsync(dbContext, entityType, logger, cancellationToken)
            .ConfigureAwait(false);
        if (rows is null || pkProp.PropertyInfo is null)
        {
            return null;
        }

        HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);
        foreach (object row in rows)
        {
            string? keyVal = NormalizeColumnValue(pkProp.PropertyInfo.GetValue(row))?.Trim();
            if (!string.IsNullOrWhiteSpace(keyVal))
            {
                keys.Add(keyVal);
            }
        }

        return keys;
    }

    private static async Task<List<object>?> LoadInMemoryEntityRowsAsync(
        DbContext dbContext,
        IEntityType entityType,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            MethodInfo? genericMethod = typeof(FlowDataStateOracle).GetMethod(
                nameof(LoadInMemoryEntityRowsCoreAsync),
                BindingFlags.NonPublic | BindingFlags.Static);
            if (genericMethod is null)
            {
                return null;
            }

            MethodInfo closedMethod = genericMethod.MakeGenericMethod(entityType.ClrType);
            object? taskObj = closedMethod.Invoke(null, [dbContext, cancellationToken]);
            if (taskObj is Task<List<object>> task)
            {
                return await task.ConfigureAwait(false);
            }

            return null;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[FlowDataStateOracle] Failed enumerating InMemory rows for '{EntityType}' during incoming link inspection: {Message}",
                entityType.ClrType.Name,
                ex.Message);
            return null;
        }
    }

    private static async Task<List<object>> LoadInMemoryEntityRowsCoreAsync<TEntity>(
        DbContext dbContext,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        List<TEntity> list = await dbContext.Set<TEntity>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Take(512)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return list.Cast<object>().ToList();
    }

    private static bool TryReadNonEmptyFkValue(
        IReadOnlyDictionary<string, string?> rowValues,
        string fkColumnName,
        string fkPropertyName,
        out string? value)
    {
        value = null;
        string? raw = null;
        if (!string.IsNullOrWhiteSpace(fkColumnName) && rowValues.TryGetValue(fkColumnName, out string? byCol))
        {
            raw = byCol;
        }
        else if (!string.IsNullOrWhiteSpace(fkPropertyName) && rowValues.TryGetValue(fkPropertyName, out string? byProp))
        {
            raw = byProp;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (Guid.TryParse(trimmed, out Guid parsedGuid) && parsedGuid == Guid.Empty)
        {
            return false;
        }

        value = trimmed;
        return true;
    }

    private static bool TryFindDirectTenantHintValue(
        IReadOnlyDictionary<string, string?> rowValues,
        out string? tenantColumnName,
        out string? tenantValue)
    {
        tenantColumnName = null;
        tenantValue = null;
        foreach ((string colName, string? colVal) in rowValues)
        {
            if (CrossTenantOwnershipResolver.IsTenantColumnNameHint(colName))
            {
                tenantColumnName = colName;
                tenantValue = string.IsNullOrWhiteSpace(colVal) ? null : colVal.Trim();
                return true;
            }
        }

        return false;
    }

    private static bool TryResolveSnapshotColumn(
        FlowEntityRowSnapshot snapshot,
        string? preferredColumnName,
        IReadOnlySet<string> fallbackNormalizedColumnNames,
        out string? value,
        string? preferredMatchValue = null,
        string? excludedMatchValue = null)
    {
        value = null;
        if (!snapshot.Found || snapshot.ColumnValues.Count == 0)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(preferredColumnName)
            && snapshot.ColumnValues.TryGetValue(preferredColumnName, out string? preferredVal))
        {
            value = string.IsNullOrWhiteSpace(preferredVal) ? null : preferredVal.Trim();
            return true;
        }

        // H9: Prioritize value-matched columns matching the expected identity value before falling back to name matching.
        string? normalizedPreferredMatch = string.IsNullOrWhiteSpace(preferredMatchValue)
            ? null
            : preferredMatchValue.Trim();
        string? normalizedExcludedMatch = string.IsNullOrWhiteSpace(excludedMatchValue)
            ? null
            : excludedMatchValue.Trim();
        string? trimmedKey = string.IsNullOrWhiteSpace(snapshot.KeyValue)
            ? null
            : snapshot.KeyValue.Trim();

        if (!string.IsNullOrWhiteSpace(normalizedPreferredMatch))
        {
            string? valueMatchedVal = null;
            foreach ((string colName, string? colVal) in snapshot.ColumnValues)
            {
                if (string.IsNullOrWhiteSpace(colVal))
                {
                    continue;
                }

                string trimmedVal = colVal.Trim();
                if (!string.Equals(trimmedVal, normalizedPreferredMatch, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string normalizedCol = NormalizeColumnIdentifier(colName);
                bool isPkColumn = PrimaryIdFieldNames.Contains(normalizedCol)
                    && !string.IsNullOrWhiteSpace(trimmedKey)
                    && string.Equals(trimmedVal, trimmedKey, StringComparison.OrdinalIgnoreCase);
                if (isPkColumn)
                {
                    continue;
                }

                bool isNamedColumn = fallbackNormalizedColumnNames.Contains(normalizedCol);
                if (!string.IsNullOrWhiteSpace(normalizedExcludedMatch)
                    && string.Equals(trimmedVal, normalizedExcludedMatch, StringComparison.OrdinalIgnoreCase)
                    && !isNamedColumn)
                {
                    continue;
                }

                if (isNamedColumn)
                {
                    value = trimmedVal;
                    return true;
                }

                valueMatchedVal ??= trimmedVal;
            }

            if (!string.IsNullOrWhiteSpace(valueMatchedVal))
            {
                value = valueMatchedVal;
                return true;
            }
        }

        foreach ((string colName, string? colVal) in snapshot.ColumnValues)
        {
            string normalizedCol = NormalizeColumnIdentifier(colName);
            if (fallbackNormalizedColumnNames.Contains(normalizedCol))
            {
                value = string.IsNullOrWhiteSpace(colVal) ? null : colVal.Trim();
                return true;
            }
        }

        return false;
    }

    private static ElementOwnershipBucket ClassifyJsonElementOwnership(
        JsonElement element,
        IReadOnlySet<string>? attackerKnownEntityIds,
        string? attackerTenantId,
        string? attackerUserId,
        string? victimTenantId,
        string? victimUserId,
        string? targetEntityId)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return ElementOwnershipBucket.Remaining;
        }

        string? normalizedTargetId = string.IsNullOrWhiteSpace(targetEntityId) ? null : targetEntityId.Trim();
        string? normalizedAttackerTenant = string.IsNullOrWhiteSpace(attackerTenantId) ? null : attackerTenantId.Trim();
        string? normalizedVictimTenant = string.IsNullOrWhiteSpace(victimTenantId) ? null : victimTenantId.Trim();
        string? normalizedAttackerUser = string.IsNullOrWhiteSpace(attackerUserId) ? null : attackerUserId.Trim();
        string? normalizedVictimUser = string.IsNullOrWhiteSpace(victimUserId) ? null : victimUserId.Trim();

        bool canUseTenantOwnership = !string.IsNullOrWhiteSpace(normalizedAttackerTenant)
            && (string.IsNullOrWhiteSpace(normalizedVictimTenant)
                || !string.Equals(normalizedAttackerTenant, normalizedVictimTenant, StringComparison.OrdinalIgnoreCase));
        bool canUseUserOwnership = !string.IsNullOrWhiteSpace(normalizedAttackerUser)
            && (string.IsNullOrWhiteSpace(normalizedVictimUser)
                || !string.Equals(normalizedAttackerUser, normalizedVictimUser, StringComparison.OrdinalIgnoreCase));

        bool matchesAttackerEntityId = false;
        bool matchesAttackerTenant = false;
        bool matchesAttackerUser = false;

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            string? scalar = ExtractScalarString(prop.Value);
            if (string.IsNullOrWhiteSpace(scalar))
            {
                continue;
            }

            string normalizedPropName = prop.Name.Replace("_", string.Empty, StringComparison.Ordinal).Trim();

            bool isPrimaryIdProp = PrimaryIdFieldNames.Contains(normalizedPropName)
                || (normalizedPropName.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                    && !TenantIdentityFieldNames.Contains(normalizedPropName)
                    && !OwnerUserIdentityFieldNames.Contains(normalizedPropName)
                    && !normalizedPropName.StartsWith("parent", StringComparison.OrdinalIgnoreCase)
                    && !normalizedPropName.StartsWith("updatedBy", StringComparison.OrdinalIgnoreCase)
                    && !normalizedPropName.StartsWith("modifiedBy", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(normalizedPropName, "roleId", StringComparison.OrdinalIgnoreCase));

            if (isPrimaryIdProp)
            {
                if (!string.IsNullOrWhiteSpace(normalizedTargetId)
                    && string.Equals(scalar, normalizedTargetId, StringComparison.OrdinalIgnoreCase))
                {
                    return ElementOwnershipBucket.Remaining;
                }

                if (attackerKnownEntityIds is { Count: > 0 } && attackerKnownEntityIds.Contains(scalar))
                {
                    matchesAttackerEntityId = true;
                }
            }

            if (TenantIdentityFieldNames.Contains(normalizedPropName))
            {
                if (!string.IsNullOrWhiteSpace(normalizedVictimTenant)
                    && !string.Equals(normalizedVictimTenant, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(scalar, normalizedVictimTenant, StringComparison.OrdinalIgnoreCase))
                {
                    return ElementOwnershipBucket.Remaining;
                }

                if (canUseTenantOwnership
                    && string.Equals(scalar, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase))
                {
                    matchesAttackerTenant = true;
                }
            }

            if (OwnerUserIdentityFieldNames.Contains(normalizedPropName))
            {
                if (!string.IsNullOrWhiteSpace(normalizedVictimUser)
                    && !string.Equals(normalizedVictimUser, normalizedAttackerUser, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(scalar, normalizedVictimUser, StringComparison.OrdinalIgnoreCase))
                {
                    return ElementOwnershipBucket.Remaining;
                }

                if (canUseUserOwnership
                    && string.Equals(scalar, normalizedAttackerUser, StringComparison.OrdinalIgnoreCase))
                {
                    matchesAttackerUser = true;
                }
            }
        }

        if (matchesAttackerEntityId)
        {
            return ElementOwnershipBucket.ConfirmedAttackerOwned;
        }

        if (matchesAttackerTenant || matchesAttackerUser)
        {
            return ElementOwnershipBucket.CallerIdentityOnlyAmbiguous;
        }

        return ElementOwnershipBucket.Remaining;
    }

    private static string? ResolveSnapshotPrimaryKeyColumnName(
        FlowEntityRowSnapshot? ownerSnapshot,
        string? targetEntityId)
    {
        if (ownerSnapshot is not { Found: true } || ownerSnapshot.ColumnValues.Count == 0)
        {
            return null;
        }

        string? expectedKey = !string.IsNullOrWhiteSpace(ownerSnapshot.KeyValue)
            ? ownerSnapshot.KeyValue.Trim()
            : !string.IsNullOrWhiteSpace(targetEntityId)
                ? targetEntityId.Trim()
                : null;
        if (string.IsNullOrWhiteSpace(expectedKey))
        {
            return null;
        }

        string? entityPrefix = !string.IsNullOrWhiteSpace(ownerSnapshot.EntityTypeName)
            ? ownerSnapshot.EntityTypeName.Replace("Entity", string.Empty, StringComparison.OrdinalIgnoreCase).Trim()
            : null;

        foreach ((string colName, string? colVal) in ownerSnapshot.ColumnValues)
        {
            if (string.IsNullOrWhiteSpace(colVal)
                || !string.Equals(colVal.Trim(), expectedKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string normalized = colName.Replace("_", string.Empty, StringComparison.Ordinal).Trim();
            if (PrimaryIdFieldNames.Contains(normalized)
                || (!string.IsNullOrWhiteSpace(entityPrefix)
                    && string.Equals(normalized, $"{entityPrefix}Id", StringComparison.OrdinalIgnoreCase)))
            {
                return normalized;
            }
        }

        foreach ((string colName, string? colVal) in ownerSnapshot.ColumnValues)
        {
            if (string.IsNullOrWhiteSpace(colVal)
                || !string.Equals(colVal.Trim(), expectedKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string normalized = colName.Replace("_", string.Empty, StringComparison.Ordinal).Trim();
            if (IsEntityIdentityPropertyName(normalized, snapshotPkColumnName: null)
                || normalized.EndsWith("Key", StringComparison.OrdinalIgnoreCase)
                || normalized.EndsWith("Guid", StringComparison.OrdinalIgnoreCase))
            {
                return normalized;
            }
        }

        return null;
    }

    private static bool IsEntityIdentityPropertyName(string propertyName, string? snapshotPkColumnName)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            return false;
        }

        string normalized = propertyName.Replace("_", string.Empty, StringComparison.Ordinal).Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(snapshotPkColumnName)
            && string.Equals(normalized, snapshotPkColumnName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (PrimaryIdFieldNames.Contains(normalized))
        {
            return true;
        }

        if (normalized.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
        {
            if (TenantIdentityFieldNames.Contains(normalized)
                || OwnerUserIdentityFieldNames.Contains(normalized)
                || normalized.StartsWith("updatedBy", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("modifiedBy", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("createdBy", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "roleId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "correlationId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "traceId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "requestId", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        return false;
    }

    private static bool IsGuidIdentifier(string? id)
        => !string.IsNullOrWhiteSpace(id)
            && Guid.TryParse(id.Trim(), out Guid parsed)
            && parsed != Guid.Empty;

    private static string BuildElementScopedSnapshotKey(int elementIndex, string elementId)
        => string.Create(CultureInfo.InvariantCulture, $"__elem#{elementIndex}:{elementId}");

    private static bool ElementCorroboratesSnapshotRow(
        JsonElement element,
        FlowEntityRowSnapshot snapshot,
        string? snapshotPkColumnName)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !snapshot.Found
            || snapshot.ColumnValues.Count == 0)
        {
            return false;
        }

        string? effectivePkCol = snapshotPkColumnName ?? ResolveSnapshotPrimaryKeyColumnName(snapshot, snapshot.KeyValue);
        Dictionary<string, string> normalizedColumns = new(StringComparer.OrdinalIgnoreCase);

        foreach ((string colName, string? colVal) in snapshot.ColumnValues)
        {
            if (string.IsNullOrWhiteSpace(colVal))
            {
                continue;
            }

            string normalizedCol = NormalizeColumnIdentifier(colName);
            if (string.IsNullOrWhiteSpace(normalizedCol))
            {
                continue;
            }

            bool isPkCol = (!string.IsNullOrWhiteSpace(effectivePkCol)
                    && string.Equals(normalizedCol, effectivePkCol, StringComparison.OrdinalIgnoreCase))
                || PrimaryIdFieldNames.Contains(normalizedCol);
            if (isPkCol)
            {
                continue;
            }

            normalizedColumns[normalizedCol] = colVal.Trim();
        }

        if (normalizedColumns.Count == 0)
        {
            return false;
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }

            if (IsEntityIdentityPropertyName(prop.Name, effectivePkCol))
            {
                continue;
            }

            string normalizedProp = NormalizeColumnIdentifier(prop.Name);
            if (string.IsNullOrWhiteSpace(normalizedProp)
                || !normalizedColumns.TryGetValue(normalizedProp, out string? snapshotColValue))
            {
                continue;
            }

            string? propScalar = ExtractScalarString(prop.Value);
            if (!string.IsNullOrWhiteSpace(propScalar)
                && string.Equals(propScalar.Trim(), snapshotColValue, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<FlowEntityRowSnapshot> CaptureMatchingNonGuidRowSnapshotAsync(
        IServiceProvider hostServices,
        string entityId,
        JsonElement element,
        string? preferredHint,
        string? secondaryHint,
        IReadOnlyCollection<string>? observedSqlTables,
        IReadOnlyDictionary<string, string>? explicitTableMappings,
        ILogger logger,
        CancellationToken cancellationToken,
        string? explicitTenantId = null)
    {
        List<(IServiceProvider Provider, string ObservationSource)> providers = [(hostServices, "LocalDbSnapshot")];
        try
        {
            SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
            if (meshHost is not null)
            {
                foreach ((_, IServiceProvider peerProvider) in meshHost.PeerServiceProviders)
                {
                    if (!ReferenceEquals(peerProvider, hostServices))
                    {
                        providers.Add((peerProvider, "PeerDbSnapshot"));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[FlowDataStateOracle] Unable to resolve SecurityMeshHost during non-GUID corroboration lookup for '{EntityId}': {Message}",
                entityId,
                ex.Message);
        }

        string? normalizedPreferred = NormalizeEntityToken(preferredHint);
        string? singularPreferred = string.IsNullOrWhiteSpace(normalizedPreferred)
            ? null
            : ResourceFlowGraphBuilder.SingularizeResourceName(normalizedPreferred);
        string? normalizedSecondary = NormalizeEntityToken(secondaryHint);
        string? singularSecondary = string.IsNullOrWhiteSpace(normalizedSecondary)
            ? null
            : ResourceFlowGraphBuilder.SingularizeResourceName(normalizedSecondary);
        string? explicitMapped = ResolveExplicitTableMapping(preferredHint, normalizedPreferred, explicitTableMappings)
            ?? ResolveExplicitTableMapping(secondaryHint, normalizedSecondary, explicitTableMappings);
        string? normalizedExplicitTable = NormalizeEntityToken(explicitMapped);

        HashSet<string> normalizedObserved = new(StringComparer.OrdinalIgnoreCase);
        if (observedSqlTables is { Count: > 0 })
        {
            foreach (string table in observedSqlTables)
            {
                string? norm = NormalizeEntityToken(table);
                if (!string.IsNullOrWhiteSpace(norm))
                {
                    normalizedObserved.Add(norm);
                }
            }
        }

        foreach ((IServiceProvider provider, string observationSource) in providers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            IServiceScopeFactory? scopeFactory = provider.GetService<IServiceScopeFactory>();
            if (scopeFactory is null)
            {
                continue;
            }

            using IServiceScope scope = scopeFactory.CreateScope();
            using IDisposable? tenantScope = ApplyAmbientTenantScope(scope.ServiceProvider, explicitTenantId, logger);
            List<DbContext> contexts = ResolveActiveDbContexts(scope.ServiceProvider, logger);
            if (contexts.Count == 0)
            {
                continue;
            }

            List<(DbContext Context, IEntityType EntityType, int Priority)> candidates = [];
            foreach (DbContext dbContext in contexts)
            {
                IEnumerable<IEntityType> entityTypes;
                try
                {
                    entityTypes = dbContext.Model.GetEntityTypes();
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[FlowDataStateOracle] Unable to read EF model from '{DbContextType}' during non-GUID corroboration lookup: {Message}",
                        dbContext.GetType().FullName,
                        ex.Message);
                    continue;
                }

                foreach (IEntityType et in entityTypes)
                {
                    IKey? pk = et.FindPrimaryKey();
                    if (pk is null || pk.Properties.Count != 1)
                    {
                        continue;
                    }

                    string? etTableNorm = NormalizeEntityToken(et.GetTableName());
                    int priority = 1;
                    if (!string.IsNullOrWhiteSpace(normalizedExplicitTable)
                        && !string.IsNullOrWhiteSpace(etTableNorm)
                        && string.Equals(etTableNorm, normalizedExplicitTable, StringComparison.OrdinalIgnoreCase))
                    {
                        priority = 12;
                    }
                    else
                    {
                        int prefPrio = !string.IsNullOrWhiteSpace(normalizedPreferred)
                            ? ComputeEntityHintPriority(et, normalizedPreferred, singularPreferred)
                            : 0;
                        int secPrio = !string.IsNullOrWhiteSpace(normalizedSecondary)
                            ? ComputeEntityHintPriority(et, normalizedSecondary, singularSecondary)
                            : 0;

                        if (prefPrio > 0)
                        {
                            priority = 7 + prefPrio;
                        }
                        else if (secPrio > 0)
                        {
                            priority = 4 + secPrio;
                        }
                        else if (!string.IsNullOrWhiteSpace(etTableNorm) && normalizedObserved.Contains(etTableNorm))
                        {
                            priority = 4;
                        }
                    }

                    candidates.Add((dbContext, et, priority));
                }
            }

            foreach ((DbContext dbContext, IEntityType entityType, _) in candidates.OrderByDescending(static c => c.Priority))
            {
                cancellationToken.ThrowIfCancellationRequested();

                IKey? pk = entityType.FindPrimaryKey();
                if (pk is null || pk.Properties.Count != 1)
                {
                    continue;
                }

                IProperty pkProp = pk.Properties[0];
                if (!TryConvertPrimaryKey(entityId, pkProp.ClrType, out object? convertedKey) || convertedKey is null)
                {
                    continue;
                }

                FlowEntityRowSnapshot? queried = await QuerySingleEntityRowAsync(
                        dbContext,
                        entityType,
                        pkProp,
                        convertedKey,
                        entityId,
                        observationSource,
                        includeTableUniqueness: false,
                        logger,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (queried is not { Found: true })
                {
                    continue;
                }

                string? pkCol = ResolveSnapshotPrimaryKeyColumnName(queried, entityId);
                if (ElementCorroboratesSnapshotRow(element, queried, pkCol))
                {
                    return queried;
                }
            }
        }

        return CreateUnobservableSnapshot(entityId);
    }

    private static bool IsEligibleVictimExclusiveStringValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string trimmed = value.Trim();
        if (trimmed.Length < 6)
        {
            return false;
        }

        if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase)
            || IsPureNumericString(trimmed)
            || Guid.TryParse(trimmed, out _)
            || DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return false;
        }

        return true;
    }

    private static bool IsExcludedVictimExclusiveColumn(
        string columnName,
        string? snapshotPkColumnName,
        string? tableTenantColumnName,
        string? tableOwnerColumnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return true;
        }

        if ((!string.IsNullOrWhiteSpace(tableTenantColumnName)
                && string.Equals(columnName, tableTenantColumnName, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(tableOwnerColumnName)
                && string.Equals(columnName, tableOwnerColumnName, StringComparison.OrdinalIgnoreCase))
            || AuditTimestampColumns.Contains(columnName)
            || ExtendedAuditColumnNames.Contains(columnName)
            || SoftDeleteColumnNames.Contains(columnName)
            || IsEntityIdentityPropertyName(columnName, snapshotPkColumnName))
        {
            return true;
        }

        string normalizedCol = NormalizeColumnIdentifier(columnName);
        return TenantIdentityFieldNames.Contains(normalizedCol)
            || OwnerUserIdentityFieldNames.Contains(normalizedCol)
            || AuditTimestampColumns.Contains(normalizedCol)
            || ExtendedAuditColumnNames.Contains(normalizedCol)
            || SoftDeleteColumnNames.Contains(normalizedCol);
    }

    private static (object ParamValue, string EqualsExpr, string NotEqualsExpr) BuildRelationalTenantPredicates(
        string providerName,
        string quotedTenantCol,
        IProperty? tenantProp,
        string victimStoredTenant)
    {
        bool isSqlite = providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase);
        object convertedTenant = victimStoredTenant;
        if (tenantProp is not null
            && TryConvertPrimaryKey(victimStoredTenant, tenantProp.ClrType, out object? parsedTenant)
            && parsedTenant is not null)
        {
            convertedTenant = parsedTenant;
        }

        if (isSqlite && convertedTenant is Guid guidTenant)
        {
            return (
                guidTenant.ToString("D"),
                $"UPPER({quotedTenantCol}) = UPPER(@pTenant)",
                $"({quotedTenantCol} IS NULL OR UPPER({quotedTenantCol}) <> UPPER(@pTenant))");
        }

        return (
            convertedTenant,
            $"{quotedTenantCol} = @pTenant",
            $"({quotedTenantCol} IS NULL OR {quotedTenantCol} <> @pTenant)");
    }

    private static bool IsSqlLimitProvider(string providerName)
        => providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)
            || providerName.Contains("Npgsql", StringComparison.OrdinalIgnoreCase)
            || providerName.Contains("Postgres", StringComparison.OrdinalIgnoreCase)
            || providerName.Contains("MySql", StringComparison.OrdinalIgnoreCase)
            || providerName.Contains("Pomelo", StringComparison.OrdinalIgnoreCase)
            || providerName.Contains("MariaDb", StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> HasNonVictimRowWithColumnValueAsync(
        DbConnection connection,
        string providerName,
        string quotedTable,
        string tenantNotEqualsExpr,
        object tenantParamValue,
        string quotedCol,
        string columnValue,
        CancellationToken cancellationToken)
    {
        bool isSqlServer = providerName.Contains("SqlServer", StringComparison.OrdinalIgnoreCase);
        bool isLimitProvider = IsSqlLimitProvider(providerName);
        string sql = isSqlServer
            ? $"SELECT TOP 1 1 FROM {quotedTable} WHERE {tenantNotEqualsExpr} AND {quotedCol} = @pVal"
            : isLimitProvider
                ? $"SELECT 1 FROM {quotedTable} WHERE {tenantNotEqualsExpr} AND {quotedCol} = @pVal LIMIT 1"
                : $"SELECT 1 FROM {quotedTable} WHERE {tenantNotEqualsExpr} AND {quotedCol} = @pVal";

        await using DbCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandType = CommandType.Text;

        DbParameter pTenant = cmd.CreateParameter();
        pTenant.ParameterName = "@pTenant";
        pTenant.Value = tenantParamValue;
        cmd.Parameters.Add(pTenant);

        DbParameter pVal = cmd.CreateParameter();
        pVal.ParameterName = "@pVal";
        pVal.Value = columnValue;
        cmd.Parameters.Add(pVal);

        object? scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return scalar is not null && scalar is not DBNull;
    }

    private static async Task<bool> HasAnyNonVictimRowAsync(
        DbConnection connection,
        string providerName,
        string quotedTable,
        string tenantNotEqualsExpr,
        object tenantParamValue,
        CancellationToken cancellationToken)
    {
        bool isSqlServer = providerName.Contains("SqlServer", StringComparison.OrdinalIgnoreCase);
        bool isLimitProvider = IsSqlLimitProvider(providerName);
        string sql = isSqlServer
            ? $"SELECT TOP 1 1 FROM {quotedTable} WHERE {tenantNotEqualsExpr}"
            : isLimitProvider
                ? $"SELECT 1 FROM {quotedTable} WHERE {tenantNotEqualsExpr} LIMIT 1"
                : $"SELECT 1 FROM {quotedTable} WHERE {tenantNotEqualsExpr}";

        await using DbCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandType = CommandType.Text;

        DbParameter pTenant = cmd.CreateParameter();
        pTenant.ParameterName = "@pTenant";
        pTenant.Value = tenantParamValue;
        cmd.Parameters.Add(pTenant);

        object? scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return scalar is not null && scalar is not DBNull;
    }

    private static async Task<IReadOnlyList<VictimTenantStringMatch>?> FindVictimTenantExclusiveStringMatchesFromEntityAsync(
        DbContext dbContext,
        IEntityType entityType,
        string? snapshotPkColumnName,
        string tableTenantColumnName,
        string? tableOwnerColumnName,
        string victimStoredTenant,
        HashSet<string> candidateStrings,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        string? tableName = entityType.GetTableName();
        string? schema = entityType.GetSchema();
        StoreObjectIdentifier? storeObject = !string.IsNullOrWhiteSpace(tableName)
            ? StoreObjectIdentifier.Table(tableName, schema)
            : null;
        string normalizedTenantCol = NormalizeColumnIdentifier(tableTenantColumnName);

        IProperty? tenantProp = null;
        string? tenantDbColumnName = null;
        List<(IProperty Property, string DbColumnName, string DisplayColumnName)> eligibleStringCols = [];

        foreach (IProperty prop in entityType.GetProperties())
        {
            string dbColName = (storeObject.HasValue
                ? prop.GetColumnName(storeObject.Value) ?? prop.GetColumnName()
                : prop.GetColumnName()) ?? prop.Name;

            if (tenantProp is null
                && (string.Equals(dbColName, tableTenantColumnName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, tableTenantColumnName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(NormalizeColumnIdentifier(dbColName), normalizedTenantCol, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(NormalizeColumnIdentifier(prop.Name), normalizedTenantCol, StringComparison.OrdinalIgnoreCase)))
            {
                tenantProp = prop;
                tenantDbColumnName = dbColName;
                continue;
            }

            if (prop.ClrType != typeof(string) || prop.IsPrimaryKey())
            {
                continue;
            }

            if (IsExcludedVictimExclusiveColumn(dbColName, snapshotPkColumnName, tableTenantColumnName, tableOwnerColumnName)
                || IsExcludedVictimExclusiveColumn(prop.Name, snapshotPkColumnName, tableTenantColumnName, tableOwnerColumnName))
            {
                continue;
            }

            eligibleStringCols.Add((prop, dbColName, dbColName));
        }

        if (tenantProp is null || string.IsNullOrWhiteSpace(tenantDbColumnName))
        {
            return null;
        }

        if (eligibleStringCols.Count == 0)
        {
            return [];
        }

        if (dbContext.Database.IsRelational() && !string.IsNullOrWhiteSpace(tableName))
        {
            try
            {
                DbConnection connection = dbContext.Database.GetDbConnection();
                bool openedHere = false;
                if (connection.State != ConnectionState.Open)
                {
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    openedHere = true;
                }

                try
                {
                    string providerName = dbContext.Database.ProviderName ?? string.Empty;
                    string quotedTable = FormatQualifiedTableName(providerName, schema, tableName);
                    string quotedTenantCol = QuoteIdentifier(providerName, tenantDbColumnName);
                    (object tenantParamValue, string tenantEqualsExpr, string tenantNotEqualsExpr) =
                        BuildRelationalTenantPredicates(providerName, quotedTenantCol, tenantProp, victimStoredTenant);

                    List<string> candidateList = candidateStrings.ToList();
                    const int chunkSize = 40;
                    List<VictimTenantStringMatch> matches = [];
                    HashSet<string> seenMatchKeys = new(StringComparer.OrdinalIgnoreCase);

                    foreach ((_, string dbColName, string displayColName) in eligibleStringCols)
                    {
                        string quotedCol = QuoteIdentifier(providerName, dbColName);
                        HashSet<string> matchedInVictim = new(StringComparer.Ordinal);

                        for (int offset = 0; offset < candidateList.Count; offset += chunkSize)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            int batchCount = Math.Min(chunkSize, candidateList.Count - offset);
                            string[] paramNames = new string[batchCount];
                            for (int i = 0; i < batchCount; i++)
                            {
                                paramNames[i] = $"@p{i}";
                            }

                            string query1Sql =
                                $"SELECT DISTINCT {quotedCol} FROM {quotedTable} WHERE {tenantEqualsExpr} AND {quotedCol} IN ({string.Join(", ", paramNames)})";

                            await using DbCommand q1Cmd = connection.CreateCommand();
                            q1Cmd.CommandText = query1Sql;
                            q1Cmd.CommandType = CommandType.Text;

                            DbParameter pTenant = q1Cmd.CreateParameter();
                            pTenant.ParameterName = "@pTenant";
                            pTenant.Value = tenantParamValue;
                            q1Cmd.Parameters.Add(pTenant);

                            for (int i = 0; i < batchCount; i++)
                            {
                                DbParameter pVal = q1Cmd.CreateParameter();
                                pVal.ParameterName = paramNames[i];
                                pVal.Value = candidateList[offset + i];
                                q1Cmd.Parameters.Add(pVal);
                            }

                            await using DbDataReader reader = await q1Cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                if (reader.IsDBNull(0))
                                {
                                    continue;
                                }

                                string? rawVal = NormalizeColumnValue(reader.GetValue(0));
                                if (!string.IsNullOrWhiteSpace(rawVal))
                                {
                                    matchedInVictim.Add(rawVal);
                                }
                            }
                        }

                        // Rule 3: Direct full-table non-victim exclusion check (NO LIMIT 200 cap!).
                        foreach (string rawVal in matchedInVictim)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            string trimmedVal = rawVal.Trim();
                            if (!IsEligibleVictimExclusiveStringValue(trimmedVal))
                            {
                                continue;
                            }

                            bool existsInNonVictim = await HasNonVictimRowWithColumnValueAsync(
                                    connection,
                                    providerName,
                                    quotedTable,
                                    tenantNotEqualsExpr,
                                    tenantParamValue,
                                    quotedCol,
                                    rawVal,
                                    cancellationToken)
                                .ConfigureAwait(false);

                            if (!existsInNonVictim
                                && seenMatchKeys.Add($"{displayColName}\u001F{trimmedVal}"))
                            {
                                matches.Add(new VictimTenantStringMatch(trimmedVal, displayColName));
                            }
                        }
                    }

                    matches.Sort(static (a, b) =>
                    {
                        int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Value, b.Value);
                        return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.ColumnName, b.ColumnName);
                    });
                    return matches;
                }
                finally
                {
                    if (openedHere && connection.State == ConnectionState.Open)
                    {
                        await connection.CloseAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[FlowDataStateOracle] Relational direct victim-tenant string match query failed for table '{Table}': {Message}",
                    tableName,
                    ex.Message);
            }
        }

        try
        {
            MethodInfo? genericMethod = typeof(FlowDataStateOracle).GetMethod(
                nameof(FindInMemoryVictimTenantExclusiveStringMatchesCoreAsync),
                BindingFlags.NonPublic | BindingFlags.Static);
            if (genericMethod is null)
            {
                return null;
            }

            MethodInfo closedMethod = genericMethod.MakeGenericMethod(entityType.ClrType);
            object? taskObj = closedMethod.Invoke(
                null,
                [dbContext, entityType, snapshotPkColumnName, tableTenantColumnName, tableOwnerColumnName, victimStoredTenant, candidateStrings, cancellationToken]);
            if (taskObj is Task<IReadOnlyList<VictimTenantStringMatch>?> task)
            {
                return await task.ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[FlowDataStateOracle] In-memory victim-tenant string match scan failed for '{EntityType}': {Message}",
                entityType.ClrType.Name,
                ex.Message);
        }

        return null;
    }

    private static async Task<IReadOnlyList<VictimTenantStringMatch>?> FindInMemoryVictimTenantExclusiveStringMatchesCoreAsync<TEntity>(
        DbContext dbContext,
        IEntityType entityType,
        string? snapshotPkColumnName,
        string tableTenantColumnName,
        string? tableOwnerColumnName,
        string victimStoredTenant,
        HashSet<string> candidateStrings,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        // Scan ALL rows without any .Take(200) cap so shared non-victim values beyond row 200 are always excluded.
        List<TEntity> allRows = await dbContext.Set<TEntity>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        string normalizedTenantCol = NormalizeColumnIdentifier(tableTenantColumnName);
        PropertyInfo? tenantPropInfo = null;
        List<(string ColumnName, PropertyInfo PropInfo)> eligibleProps = [];

        foreach (IProperty prop in entityType.GetProperties())
        {
            PropertyInfo? propInfo = prop.PropertyInfo;
            if (propInfo is null)
            {
                continue;
            }

            if (tenantPropInfo is null
                && (string.Equals(prop.Name, tableTenantColumnName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(NormalizeColumnIdentifier(prop.Name), normalizedTenantCol, StringComparison.OrdinalIgnoreCase)))
            {
                tenantPropInfo = propInfo;
                continue;
            }

            if (prop.ClrType != typeof(string) || prop.IsPrimaryKey())
            {
                continue;
            }

            if (!IsExcludedVictimExclusiveColumn(prop.Name, snapshotPkColumnName, tableTenantColumnName, tableOwnerColumnName))
            {
                eligibleProps.Add((prop.Name, propInfo));
            }
        }

        if (tenantPropInfo is null)
        {
            return null;
        }

        Dictionary<string, HashSet<string>> victimValuesByCol = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, HashSet<string>> nonVictimValuesByCol = new(StringComparer.OrdinalIgnoreCase);

        foreach (TEntity row in allRows)
        {
            string? rowTenant = NormalizeColumnValue(tenantPropInfo.GetValue(row))?.Trim();
            bool isVictimRow = !string.IsNullOrWhiteSpace(rowTenant)
                && string.Equals(rowTenant, victimStoredTenant, StringComparison.OrdinalIgnoreCase);

            foreach ((string colName, PropertyInfo propInfo) in eligibleProps)
            {
                string? val = NormalizeColumnValue(propInfo.GetValue(row))?.Trim();
                if (val is null || !candidateStrings.Contains(val) || !IsEligibleVictimExclusiveStringValue(val))
                {
                    continue;
                }

                Dictionary<string, HashSet<string>> targetMap = isVictimRow ? victimValuesByCol : nonVictimValuesByCol;
                if (!targetMap.TryGetValue(colName, out HashSet<string>? colSet))
                {
                    colSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    targetMap[colName] = colSet;
                }

                colSet.Add(val);
            }
        }

        List<VictimTenantStringMatch> matches = [];
        foreach ((string colName, HashSet<string> victimVals) in victimValuesByCol)
        {
            if (nonVictimValuesByCol.TryGetValue(colName, out HashSet<string>? nonVictimVals))
            {
                victimVals.ExceptWith(nonVictimVals);
            }

            foreach (string val in victimVals)
            {
                matches.Add(new VictimTenantStringMatch(val, colName));
            }
        }

        matches.Sort(static (a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Value, b.Value);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.ColumnName, b.ColumnName);
        });
        return matches;
    }

    private static async Task<IReadOnlySet<string>?> SampleVictimTenantExclusiveStringsFromEntityAsync(
        DbContext dbContext,
        IEntityType entityType,
        string? snapshotPkColumnName,
        string tableTenantColumnName,
        string? tableOwnerColumnName,
        string victimStoredTenant,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        string? tableName = entityType.GetTableName();
        string? schema = entityType.GetSchema();
        StoreObjectIdentifier? storeObject = !string.IsNullOrWhiteSpace(tableName)
            ? StoreObjectIdentifier.Table(tableName, schema)
            : null;
        string normalizedTenantCol = NormalizeColumnIdentifier(tableTenantColumnName);
        IProperty? tenantProp = null;

        foreach (IProperty prop in entityType.GetProperties())
        {
            string dbColName = (storeObject.HasValue
                ? prop.GetColumnName(storeObject.Value) ?? prop.GetColumnName()
                : prop.GetColumnName()) ?? prop.Name;
            if (string.Equals(dbColName, tableTenantColumnName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, tableTenantColumnName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(NormalizeColumnIdentifier(dbColName), normalizedTenantCol, StringComparison.OrdinalIgnoreCase)
                || string.Equals(NormalizeColumnIdentifier(prop.Name), normalizedTenantCol, StringComparison.OrdinalIgnoreCase))
            {
                tenantProp = prop;
                break;
            }
        }

        if (dbContext.Database.IsRelational() && !string.IsNullOrWhiteSpace(tableName))
        {
            try
            {
                DbConnection connection = dbContext.Database.GetDbConnection();
                bool openedHere = false;
                if (connection.State != ConnectionState.Open)
                {
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    openedHere = true;
                }

                try
                {
                    string providerName = dbContext.Database.ProviderName ?? string.Empty;
                    string quotedTable = FormatQualifiedTableName(providerName, schema, tableName);
                    bool isSqlServer = providerName.Contains("SqlServer", StringComparison.OrdinalIgnoreCase);
                    bool isLimitProvider = IsSqlLimitProvider(providerName);

                    string sql = isSqlServer
                        ? $"SELECT TOP {MaxTableUniquenessSampleRows} * FROM {quotedTable}"
                        : isLimitProvider
                            ? $"SELECT * FROM {quotedTable} LIMIT {MaxTableUniquenessSampleRows}"
                            : $"SELECT * FROM {quotedTable}";

                    string? resolvedTenantColName = null;
                    Dictionary<string, HashSet<string>> victimValuesByCol = new(StringComparer.OrdinalIgnoreCase);
                    HashSet<string> sampledNonVictimValues = new(StringComparer.OrdinalIgnoreCase);
                    int nonVictimRowCount = 0;

                    await using (DbCommand cmd = connection.CreateCommand())
                    {
                        cmd.CommandText = sql;
                        cmd.CommandType = CommandType.Text;

                        await using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                        int fieldCount = reader.FieldCount;
                        string[] colNames = new string[fieldCount];
                        bool[] eligibleCols = new bool[fieldCount];
                        int tenantOrdinal = -1;

                        for (int i = 0; i < fieldCount; i++)
                        {
                            colNames[i] = reader.GetName(i);
                            if (tenantOrdinal < 0
                                && (string.Equals(colNames[i], tableTenantColumnName, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(NormalizeColumnIdentifier(colNames[i]), normalizedTenantCol, StringComparison.OrdinalIgnoreCase)))
                            {
                                tenantOrdinal = i;
                            }

                            eligibleCols[i] = !IsExcludedVictimExclusiveColumn(
                                colNames[i],
                                snapshotPkColumnName,
                                tableTenantColumnName,
                                tableOwnerColumnName);
                        }

                        if (tenantOrdinal < 0)
                        {
                            return null;
                        }

                        resolvedTenantColName = colNames[tenantOrdinal];
                        int sampledRows = 0;

                        while (sampledRows < MaxTableUniquenessSampleRows
                            && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            sampledRows++;
                            string? rowTenant = reader.IsDBNull(tenantOrdinal)
                                ? null
                                : NormalizeColumnValue(reader.GetValue(tenantOrdinal))?.Trim();
                            bool isVictimRow = !string.IsNullOrWhiteSpace(rowTenant)
                                && string.Equals(rowTenant, victimStoredTenant, StringComparison.OrdinalIgnoreCase);

                            if (!isVictimRow)
                            {
                                nonVictimRowCount++;
                            }

                            for (int i = 0; i < fieldCount; i++)
                            {
                                if (!eligibleCols[i] || i == tenantOrdinal || reader.IsDBNull(i))
                                {
                                    continue;
                                }

                                string? rawVal = NormalizeColumnValue(reader.GetValue(i));
                                string? trimmedVal = rawVal?.Trim();
                                if (!IsEligibleVictimExclusiveStringValue(trimmedVal) || rawVal is null || trimmedVal is null)
                                {
                                    continue;
                                }

                                if (isVictimRow)
                                {
                                    if (!victimValuesByCol.TryGetValue(colNames[i], out HashSet<string>? colSet))
                                    {
                                        colSet = new HashSet<string>(StringComparer.Ordinal);
                                        victimValuesByCol[colNames[i]] = colSet;
                                    }

                                    colSet.Add(rawVal);
                                }
                                else
                                {
                                    sampledNonVictimValues.Add(trimmedVal);
                                }
                            }
                        }
                    }

                    // Direct full-table non-victim exclusion check (removes the 200-row exclusion bug).
                    string quotedTenantCol = QuoteIdentifier(providerName, resolvedTenantColName);
                    (object tenantParamValue, _, string tenantNotEqualsExpr) =
                        BuildRelationalTenantPredicates(providerName, quotedTenantCol, tenantProp, victimStoredTenant);

                    HashSet<string> confirmedExclusive = new(StringComparer.OrdinalIgnoreCase);
                    foreach ((string colName, HashSet<string> candidateRawVals) in victimValuesByCol)
                    {
                        string quotedCol = QuoteIdentifier(providerName, colName);
                        foreach (string rawVal in candidateRawVals)
                        {
                            string trimmedVal = rawVal.Trim();
                            if (sampledNonVictimValues.Contains(trimmedVal))
                            {
                                continue;
                            }

                            bool existsInNonVictim = await HasNonVictimRowWithColumnValueAsync(
                                    connection,
                                    providerName,
                                    quotedTable,
                                    tenantNotEqualsExpr,
                                    tenantParamValue,
                                    quotedCol,
                                    rawVal,
                                    cancellationToken)
                                .ConfigureAwait(false);

                            if (!existsInNonVictim)
                            {
                                confirmedExclusive.Add(trimmedVal);
                            }
                        }
                    }

                    bool hasAnyNonVictimRow = nonVictimRowCount > 0
                        || await HasAnyNonVictimRowAsync(
                                connection,
                                providerName,
                                quotedTable,
                                tenantNotEqualsExpr,
                                tenantParamValue,
                                cancellationToken)
                            .ConfigureAwait(false);

                    if (!hasAnyNonVictimRow)
                    {
                        confirmedExclusive.RemoveWhere(static v => !IsDistinctiveUntrackedValue(v));
                    }

                    return confirmedExclusive;
                }
                finally
                {
                    if (openedHere && connection.State == ConnectionState.Open)
                    {
                        await connection.CloseAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[FlowDataStateOracle] Relational victim-tenant exclusive string sampling failed for table '{Table}': {Message}",
                    tableName,
                    ex.Message);
            }
        }

        try
        {
            MethodInfo? genericMethod = typeof(FlowDataStateOracle).GetMethod(
                nameof(SampleInMemoryVictimTenantExclusiveStringsCoreAsync),
                BindingFlags.NonPublic | BindingFlags.Static);
            if (genericMethod is null)
            {
                return null;
            }

            MethodInfo closedMethod = genericMethod.MakeGenericMethod(entityType.ClrType);
            object? taskObj = closedMethod.Invoke(
                null,
                [dbContext, entityType, snapshotPkColumnName, tableTenantColumnName, tableOwnerColumnName, victimStoredTenant, cancellationToken]);
            if (taskObj is Task<IReadOnlySet<string>?> task)
            {
                return await task.ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[FlowDataStateOracle] In-memory victim-tenant exclusive string sampling failed for '{EntityType}': {Message}",
                entityType.ClrType.Name,
                ex.Message);
        }

        return null;
    }

    private static async Task<IReadOnlySet<string>?> SampleInMemoryVictimTenantExclusiveStringsCoreAsync<TEntity>(
        DbContext dbContext,
        IEntityType entityType,
        string? snapshotPkColumnName,
        string tableTenantColumnName,
        string? tableOwnerColumnName,
        string victimStoredTenant,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        List<TEntity> sampled = await dbContext.Set<TEntity>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        string normalizedTenantCol = NormalizeColumnIdentifier(tableTenantColumnName);
        PropertyInfo? tenantPropInfo = null;
        List<PropertyInfo> eligibleProps = [];

        foreach (IProperty prop in entityType.GetProperties())
        {
            PropertyInfo? propInfo = prop.PropertyInfo;
            if (propInfo is null)
            {
                continue;
            }

            if (tenantPropInfo is null
                && (string.Equals(prop.Name, tableTenantColumnName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(NormalizeColumnIdentifier(prop.Name), normalizedTenantCol, StringComparison.OrdinalIgnoreCase)))
            {
                tenantPropInfo = propInfo;
                continue;
            }

            if (!IsExcludedVictimExclusiveColumn(prop.Name, snapshotPkColumnName, tableTenantColumnName, tableOwnerColumnName))
            {
                eligibleProps.Add(propInfo);
            }
        }

        if (tenantPropInfo is null)
        {
            return null;
        }

        HashSet<string> victimValues = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> nonVictimValues = new(StringComparer.OrdinalIgnoreCase);
        int nonVictimRowCount = 0;

        foreach (TEntity row in sampled)
        {
            string? rowTenant = NormalizeColumnValue(tenantPropInfo.GetValue(row))?.Trim();
            bool isVictimRow = !string.IsNullOrWhiteSpace(rowTenant)
                && string.Equals(rowTenant, victimStoredTenant, StringComparison.OrdinalIgnoreCase);

            if (!isVictimRow)
            {
                nonVictimRowCount++;
            }

            foreach (PropertyInfo propInfo in eligibleProps)
            {
                string? val = NormalizeColumnValue(propInfo.GetValue(row))?.Trim();
                if (!IsEligibleVictimExclusiveStringValue(val) || val is null)
                {
                    continue;
                }

                if (isVictimRow)
                {
                    victimValues.Add(val);
                }
                else
                {
                    nonVictimValues.Add(val);
                }
            }
        }

        victimValues.ExceptWith(nonVictimValues);
        if (nonVictimRowCount == 0)
        {
            victimValues.RemoveWhere(static v => !IsDistinctiveUntrackedValue(v));
        }

        return victimValues;
    }

    private static void CollectAllResponseStrings(JsonElement element, HashSet<string> results, int depth)
    {
        if (depth > 12)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
            {
                string? raw = element.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(raw) && raw.Length >= 6)
                {
                    results.Add(raw);
                }

                break;
            }
            case JsonValueKind.Array:
            {
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CollectAllResponseStrings(item, results, depth + 1);
                }

                break;
            }
            case JsonValueKind.Object:
            {
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    CollectAllResponseStrings(prop.Value, results, depth + 1);
                }

                break;
            }
        }
    }

    private static bool ElementsContainTargetEntityId(
        IReadOnlyList<JsonElement> elements,
        string targetEntityId,
        FlowEntityRowSnapshot? ownerSnapshot,
        string? snapshotPkColumnName = null)
    {
        if (elements.Count == 0 || string.IsNullOrWhiteSpace(targetEntityId))
        {
            return false;
        }

        string trimmedTarget = targetEntityId.Trim();
        string? effectivePkCol = snapshotPkColumnName ?? ResolveSnapshotPrimaryKeyColumnName(ownerSnapshot, trimmedTarget);
        bool requireCorroboration = !IsGuidIdentifier(trimmedTarget) && ownerSnapshot is { Found: true };
        foreach (JsonElement element in elements)
        {
            if (ElementContainsTargetEntityId(element, trimmedTarget, ownerSnapshot, effectivePkCol, requireCorroboration, depth: 0))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ElementContainsTargetEntityId(
        JsonElement element,
        string targetEntityId,
        FlowEntityRowSnapshot? ownerSnapshot,
        string? snapshotPkColumnName,
        bool requireCorroboration,
        int depth)
    {
        if (depth > 8)
        {
            return false;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (ElementContainsTargetEntityId(item, targetEntityId, ownerSnapshot, snapshotPkColumnName, requireCorroboration, depth + 1))
                {
                    return true;
                }
            }

            return false;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (IsEntityIdentityPropertyName(prop.Name, snapshotPkColumnName))
            {
                string? scalar = ExtractScalarString(prop.Value);
                if (!string.IsNullOrWhiteSpace(scalar)
                    && string.Equals(scalar, targetEntityId, StringComparison.OrdinalIgnoreCase))
                {
                    if (!requireCorroboration
                        || (ownerSnapshot is { Found: true }
                            && ElementCorroboratesSnapshotRow(element, ownerSnapshot, snapshotPkColumnName)))
                    {
                        return true;
                    }
                }
            }

            if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                && ElementContainsTargetEntityId(prop.Value, targetEntityId, ownerSnapshot, snapshotPkColumnName, requireCorroboration, depth + 1))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ElementsContainIdentityFieldValue(
        IReadOnlyList<JsonElement> elements,
        IReadOnlySet<string> identityFieldNames,
        string expectedValue)
    {
        if (elements.Count == 0 || string.IsNullOrWhiteSpace(expectedValue))
        {
            return false;
        }

        string trimmedExpected = expectedValue.Trim();
        foreach (JsonElement element in elements)
        {
            if (ElementContainsIdentityFieldValue(element, identityFieldNames, trimmedExpected, depth: 0))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ElementContainsIdentityFieldValue(
        JsonElement element,
        IReadOnlySet<string> identityFieldNames,
        string expectedValue,
        int depth)
    {
        if (depth > 8)
        {
            return false;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (ElementContainsIdentityFieldValue(item, identityFieldNames, expectedValue, depth + 1))
                {
                    return true;
                }
            }

            return false;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            string normalized = prop.Name.Replace("_", string.Empty, StringComparison.Ordinal).Trim();
            if (identityFieldNames.Contains(normalized))
            {
                string? scalar = ExtractScalarString(prop.Value);
                if (!string.IsNullOrWhiteSpace(scalar)
                    && string.Equals(scalar, expectedValue, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                && ElementContainsIdentityFieldValue(prop.Value, identityFieldNames, expectedValue, depth + 1))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeColumnIdentifier(string? name)
        => CrossTenantOwnershipResolver.NormalizeColumnIdentifier(name);

    private static bool IsPureNumericString(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string trimmed = value.Trim();
        return decimal.TryParse(
            trimmed,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out _);
    }

    private static bool IsDistinctiveUntrackedValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string trimmed = value.Trim();
        if (trimmed.Length < 6)
        {
            return false;
        }

        bool hasDigit = false;
        bool hasSeparator = false;
        bool hasWhitespace = false;
        bool hasLetter = false;

        foreach (char c in trimmed)
        {
            if (char.IsDigit(c))
            {
                hasDigit = true;
            }
            else if (c is '-' or '_' or ':' or '/' or '.')
            {
                hasSeparator = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                hasWhitespace = true;
            }
            else if (char.IsLetter(c))
            {
                hasLetter = true;
            }
        }

        if (hasDigit || hasSeparator)
        {
            return true;
        }

        if (hasWhitespace && hasLetter && trimmed.Length >= 14)
        {
            int wordCount = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            if (wordCount >= 2)
            {
                return true;
            }
        }

        return false;
    }

    private static List<string> FindIdentityOnlySnapshotMatchesInElements(
        IReadOnlyList<JsonElement> elements,
        FlowEntityRowSnapshot ownerSnapshot,
        string? snapshotPkColumnName,
        string? effectiveVictimTenantId,
        string? effectiveVictimUserId,
        string? attackerTenantId,
        string? attackerUserId,
        HashSet<string> excludedValues,
        bool isCrossTenantCheck)
    {
        if (elements.Count == 0)
        {
            return [];
        }

        List<string> matches = [];
        HashSet<string> matchedKeys = new(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(ownerSnapshot.KeyValue))
        {
            string trimmedKey = ownerSnapshot.KeyValue.Trim();
            if (!excludedValues.Contains(trimmedKey)
                && ElementsContainTargetEntityId(elements, trimmedKey, ownerSnapshot, snapshotPkColumnName)
                && matchedKeys.Add("Id"))
            {
                matches.Add("Id");
            }
        }

        string? normalizedAttackerTenant = string.IsNullOrWhiteSpace(attackerTenantId) ? null : attackerTenantId.Trim();
        if (!string.IsNullOrWhiteSpace(effectiveVictimTenantId)
            && !string.Equals(effectiveVictimTenantId, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase)
            && effectiveVictimTenantId.Length >= 3
            && !excludedValues.Contains(effectiveVictimTenantId)
            && ElementsContainIdentityFieldValue(elements, TenantIdentityFieldNames, effectiveVictimTenantId)
            && matchedKeys.Add("TenantId"))
        {
            matches.Add("TenantId");
        }

        // J2: Never treat user/creator identity as cross-tenant disclosure proof unless proven DB-unique on a non-audit owner column.
        bool hasDbUniqueOwnerUserCol = ownerSnapshot.TableRowCount >= 2
            && ownerSnapshot.TableUniqueColumnNames is not null
            && ownerSnapshot.TableUniqueColumnNames.Any(CrossTenantOwnershipResolver.IsOwnerUserColumnNameHint);
        string? normalizedAttackerUser = string.IsNullOrWhiteSpace(attackerUserId) ? null : attackerUserId.Trim();
        if ((!isCrossTenantCheck || hasDbUniqueOwnerUserCol)
            && !string.IsNullOrWhiteSpace(effectiveVictimUserId)
            && !string.Equals(effectiveVictimUserId, normalizedAttackerUser, StringComparison.OrdinalIgnoreCase)
            && effectiveVictimUserId.Length >= 3
            && !excludedValues.Contains(effectiveVictimUserId)
            && ElementsContainIdentityFieldValue(elements, OwnerUserIdentityFieldNames, effectiveVictimUserId)
            && matchedKeys.Add("OwnerUserId"))
        {
            matches.Add("OwnerUserId");
        }

        return matches;
    }

    private static List<string> FindExclusiveSnapshotMatchesInElements(
        IReadOnlyList<JsonElement> elements,
        FlowEntityRowSnapshot ownerSnapshot,
        string? snapshotPkColumnName,
        string? targetEntityId,
        string? effectiveVictimTenantId,
        string? effectiveVictimUserId,
        string? attackerTenantId,
        string? attackerUserId,
        IReadOnlySet<string>? attackerKnownEntityIds,
        HashSet<string> excludedValues,
        IReadOnlySet<string>? victimExclusiveFieldValues,
        bool isCrossTenantCheck)
    {
        if (elements.Count == 0)
        {
            return [];
        }

        List<string> matches = [];
        HashSet<string> matchedKeys = new(StringComparer.OrdinalIgnoreCase);

        string? normalizedAttackerTenant = string.IsNullOrWhiteSpace(attackerTenantId) ? null : attackerTenantId.Trim();
        string? normalizedAttackerUser = string.IsNullOrWhiteSpace(attackerUserId) ? null : attackerUserId.Trim();
        string? trimmedTargetId = string.IsNullOrWhiteSpace(targetEntityId) ? null : targetEntityId.Trim();
        string? trimmedSnapshotKey = string.IsNullOrWhiteSpace(ownerSnapshot.KeyValue) ? null : ownerSnapshot.KeyValue.Trim();
        bool hasTableUniqueness = ownerSnapshot.TableRowCount >= 2 && ownerSnapshot.TableUniqueColumnNames is not null;

        foreach ((string colName, string? colVal) in ownerSnapshot.ColumnValues)
        {
            if (string.IsNullOrWhiteSpace(colVal)
                || AuditTimestampColumns.Contains(colName)
                || ExtendedAuditColumnNames.Contains(colName)
                || CrossTenantOwnershipResolver.IsAuditActorColumnName(colName))
            {
                continue;
            }

            string trimmedVal = colVal.Trim();
            if (excludedValues.Contains(trimmedVal)
                || string.Equals(trimmedVal, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmedVal, "false", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string normalizedCol = NormalizeColumnIdentifier(colName);

            // Entity identity column: ONLY match against ID-shaped JSON fields (never ordinary numeric fields).
            if (IsEntityIdentityPropertyName(colName, snapshotPkColumnName))
            {
                bool isPkColumn = (!string.IsNullOrWhiteSpace(snapshotPkColumnName)
                        && string.Equals(normalizedCol, snapshotPkColumnName, StringComparison.OrdinalIgnoreCase))
                    || PrimaryIdFieldNames.Contains(normalizedCol);
                bool isPrimaryKeyMatch = isPkColumn
                    && ((!string.IsNullOrWhiteSpace(trimmedTargetId)
                            && string.Equals(trimmedVal, trimmedTargetId, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(trimmedSnapshotKey)
                            && string.Equals(trimmedVal, trimmedSnapshotKey, StringComparison.OrdinalIgnoreCase)));
                bool isExclusiveId = isPrimaryKeyMatch
                    || (hasTableUniqueness
                        && ownerSnapshot.TableUniqueColumnNames is not null
                        && ownerSnapshot.TableUniqueColumnNames.Contains(colName)
                        && trimmedVal.Length >= 3);

                if (isExclusiveId
                    && ElementsContainTargetEntityId(elements, trimmedVal, ownerSnapshot, snapshotPkColumnName)
                    && matchedKeys.Add(colName))
                {
                    matches.Add(colName);
                }

                continue;
            }

            // Tenant identity column: ONLY Group A when distinct from caller's tenant AND matched in tenant identity fields.
            if (TenantIdentityFieldNames.Contains(normalizedCol))
            {
                if (trimmedVal.Length >= 3
                    && (string.IsNullOrWhiteSpace(normalizedAttackerTenant)
                        || !string.Equals(trimmedVal, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase))
                    && ElementsContainIdentityFieldValue(elements, TenantIdentityFieldNames, trimmedVal)
                    && matchedKeys.Add(colName))
                {
                    matches.Add(colName);
                }

                continue;
            }

            // J2 Owner/user identity column: audit actor columns were already excluded above.
            // On cross-tenant checks, require DB-proven table uniqueness so shared operator/creator user IDs never emit false Critical.
            if (OwnerUserIdentityFieldNames.Contains(normalizedCol))
            {
                bool allowedOwnerProof = !isCrossTenantCheck
                    || (hasTableUniqueness
                        && ownerSnapshot.TableUniqueColumnNames is not null
                        && ownerSnapshot.TableUniqueColumnNames.Contains(colName));
                if (allowedOwnerProof
                    && trimmedVal.Length >= 3
                    && (string.IsNullOrWhiteSpace(normalizedAttackerUser)
                        || !string.Equals(trimmedVal, normalizedAttackerUser, StringComparison.OrdinalIgnoreCase))
                    && ElementsContainIdentityFieldValue(elements, OwnerUserIdentityFieldNames, trimmedVal)
                    && matchedKeys.Add(colName))
                {
                    matches.Add(colName);
                }

                continue;
            }

            if (trimmedVal.Length < 3)
            {
                continue;
            }

            // Z3: Split non-identity snapshot matching strictly by provenance:
            // 1. Scanner-sent creation tags (victimExclusiveFieldValues) may match any JSON property.
            // 2. DB table-unique columns (TableUniqueColumnNames when TableRowCount >= 2) ONLY match
            //    JSON properties with the same normalized column name (preventing cross-column numeric collisions).
            // 3. Fallback without DB uniqueness: distinctive non-numeric values match same column name,
            //    or any JSON string property on elements NOT confirmed attacker-owned.
            bool isScannerSentTag = victimExclusiveFieldValues is { Count: > 0 }
                && victimExclusiveFieldValues.Contains(trimmedVal);

            if (isScannerSentTag)
            {
                if (ElementsContainScalarValue(elements, trimmedVal) && matchedKeys.Add(colName))
                {
                    matches.Add(colName);
                }

                continue;
            }

            if (hasTableUniqueness)
            {
                if (ownerSnapshot.TableUniqueColumnNames is not null
                    && ownerSnapshot.TableUniqueColumnNames.Contains(colName)
                    && ElementsContainPropertyValueByColumnName(elements, colName, trimmedVal)
                    && matchedKeys.Add(colName))
                {
                    matches.Add(colName);
                }

                continue;
            }

            if (!IsPureNumericString(trimmedVal) && IsDistinctiveUntrackedValue(trimmedVal))
            {
                bool matched = ElementsContainPropertyValueByColumnName(elements, colName, trimmedVal)
                    || ElementsContainStringValueOnUnconfirmedElements(
                        elements,
                        trimmedVal,
                        attackerKnownEntityIds,
                        attackerTenantId,
                        attackerUserId,
                        effectiveVictimTenantId,
                        effectiveVictimUserId,
                        targetEntityId);

                if (matched && matchedKeys.Add(colName))
                {
                    matches.Add(colName);
                }
            }
        }

        // Also check distinct victim tenant/user identity parameters when not represented as a snapshot column.
        if (!string.IsNullOrWhiteSpace(effectiveVictimTenantId)
            && effectiveVictimTenantId.Length >= 3
            && !excludedValues.Contains(effectiveVictimTenantId)
            && (string.IsNullOrWhiteSpace(normalizedAttackerTenant)
                || !string.Equals(effectiveVictimTenantId, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase))
            && ElementsContainIdentityFieldValue(elements, TenantIdentityFieldNames, effectiveVictimTenantId)
            && matchedKeys.Add("TenantId"))
        {
            matches.Add("TenantId");
        }

        bool hasUniqueNonAuditOwnerColumn = hasTableUniqueness
            && ownerSnapshot.TableUniqueColumnNames is not null
            && ownerSnapshot.TableUniqueColumnNames.Any(CrossTenantOwnershipResolver.IsOwnerUserColumnNameHint);
        if ((!isCrossTenantCheck || hasUniqueNonAuditOwnerColumn)
            && !string.IsNullOrWhiteSpace(effectiveVictimUserId)
            && effectiveVictimUserId.Length >= 3
            && !excludedValues.Contains(effectiveVictimUserId)
            && (string.IsNullOrWhiteSpace(normalizedAttackerUser)
                || !string.Equals(effectiveVictimUserId, normalizedAttackerUser, StringComparison.OrdinalIgnoreCase))
            && ElementsContainIdentityFieldValue(elements, OwnerUserIdentityFieldNames, effectiveVictimUserId)
            && matchedKeys.Add("OwnerUserId"))
        {
            matches.Add("OwnerUserId");
        }

        return matches;
    }

    private static int CountGenuineDomainFieldsInElements(
        IReadOnlyList<JsonElement> elements,
        HashSet<string> excludedValues)
    {
        int total = 0;
        foreach (JsonElement element in elements)
        {
            total += CountGenuineDomainFields(element, excludedValues);
            if (total >= 4)
            {
                return total;
            }
        }

        return total;
    }

    private static bool ElementsContainPropertyValueByColumnName(
        IReadOnlyList<JsonElement> elements,
        string columnName,
        string expectedValue)
    {
        if (elements.Count == 0 || string.IsNullOrWhiteSpace(columnName) || string.IsNullOrWhiteSpace(expectedValue))
        {
            return false;
        }

        string normalizedTargetCol = NormalizeColumnIdentifier(columnName);
        if (string.IsNullOrWhiteSpace(normalizedTargetCol))
        {
            return false;
        }

        string trimmedExpected = expectedValue.Trim();
        foreach (JsonElement element in elements)
        {
            if (ElementContainsPropertyValueByColumnName(element, normalizedTargetCol, trimmedExpected, depth: 0))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ElementContainsPropertyValueByColumnName(
        JsonElement element,
        string normalizedTargetCol,
        string expectedValue,
        int depth)
    {
        if (depth > 8)
        {
            return false;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (ElementContainsPropertyValueByColumnName(item, normalizedTargetCol, expectedValue, depth + 1))
                {
                    return true;
                }
            }

            return false;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            string normalizedProp = NormalizeColumnIdentifier(prop.Name);
            if (string.Equals(normalizedProp, normalizedTargetCol, StringComparison.OrdinalIgnoreCase))
            {
                string? scalar = ExtractScalarString(prop.Value);
                if (!string.IsNullOrWhiteSpace(scalar)
                    && string.Equals(scalar, expectedValue, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                && ElementContainsPropertyValueByColumnName(prop.Value, normalizedTargetCol, expectedValue, depth + 1))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ElementsContainStringValueOnUnconfirmedElements(
        IReadOnlyList<JsonElement> elements,
        string expectedValue,
        IReadOnlySet<string>? attackerKnownEntityIds,
        string? attackerTenantId,
        string? attackerUserId,
        string? victimTenantId,
        string? victimUserId,
        string? targetEntityId)
    {
        foreach (JsonElement element in elements)
        {
            ElementOwnershipBucket bucket = ClassifyJsonElementOwnership(
                element,
                attackerKnownEntityIds,
                attackerTenantId,
                attackerUserId,
                victimTenantId,
                victimUserId,
                targetEntityId);
            if (bucket == ElementOwnershipBucket.ConfirmedAttackerOwned)
            {
                continue;
            }

            if (PayloadContainsStringValue(element, expectedValue))
            {
                return true;
            }
        }

        return false;
    }

    private static bool PayloadContainsStringValue(JsonElement element, string expectedValue)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return string.Equals(element.GetString()?.Trim(), expectedValue, StringComparison.OrdinalIgnoreCase);
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    if (PayloadContainsStringValue(item, expectedValue))
                    {
                        return true;
                    }
                }

                return false;
            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    if (PayloadContainsStringValue(prop.Value, expectedValue))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    private static bool ElementsContainScalarValue(IReadOnlyList<JsonElement> elements, string expectedValue)
    {
        foreach (JsonElement element in elements)
        {
            if (PayloadContainsScalarValue(element, expectedValue))
            {
                return true;
            }
        }

        return false;
    }

    private static int CountGenuineDomainFields(JsonElement payload, HashSet<string> echoedValues)
    {
        if (payload.ValueKind == JsonValueKind.Array)
        {
            int count = 0;
            foreach (JsonElement item in payload.EnumerateArray())
            {
                count += CountGenuineDomainFields(item, echoedValues);
                if (count >= 4)
                {
                    return count;
                }
            }

            return count;
        }

        if (payload.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        int domainFields = 0;
        foreach (JsonProperty prop in payload.EnumerateObject())
        {
            if (PaginationMetadataKeys.Contains(prop.Name) || GenericMetadataKeys.Contains(prop.Name))
            {
                continue;
            }

            if (prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.Array)
            {
                if (prop.Value.GetArrayLength() > 0)
                {
                    domainFields += Math.Max(1, CountGenuineDomainFields(prop.Value, echoedValues));
                }

                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                domainFields += CountGenuineDomainFields(prop.Value, echoedValues);
                continue;
            }

            string? scalar = ExtractScalarString(prop.Value);
            if (string.IsNullOrWhiteSpace(scalar) || echoedValues.Contains(scalar))
            {
                continue;
            }

            domainFields++;
        }

        return domainFields;
    }

    private static bool PayloadContainsScalarValue(JsonElement element, string expectedValue)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return string.Equals(element.GetString()?.Trim(), expectedValue, StringComparison.OrdinalIgnoreCase);
            case JsonValueKind.Number:
                return string.Equals(element.GetRawText().Trim(), expectedValue, StringComparison.OrdinalIgnoreCase);
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    if (PayloadContainsScalarValue(item, expectedValue))
                    {
                        return true;
                    }
                }

                return false;
            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    if (PayloadContainsScalarValue(prop.Value, expectedValue))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    private static string? ExtractScalarString(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString()?.Trim(),
        JsonValueKind.Number => element.GetRawText().Trim(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null
    };

    private static string BuildDeltaEvidence(
        string lawId,
        FlowDataDelta delta,
        string? targetEntityId,
        bool readBackConfirmedMutation)
    {
        List<string> parts =
        [
            $"Law={lawId}",
            $"CanObserveDb={delta.CanObserveDb}",
            $"ObservationSource={delta.ObservationSource}",
            $"RowChanged={delta.RowChanged}",
            $"RowDeleted={delta.RowDeleted}",
            $"RowCreated={delta.RowCreated}",
            $"ChangedColumns=[{string.Join(",", delta.ChangedColumns)}]",
            $"PeerSqlWriteCount={delta.PeerSqlWriteCount}"
        ];

        if (delta.PeerSqlWriteTables.Count > 0)
        {
            parts.Add($"PeerSqlWriteTables=[{string.Join(",", delta.PeerSqlWriteTables)}]");
        }

        if (delta.PeerSqlMutationIds.Count > 0)
        {
            parts.Add($"PeerSqlMutationIds=[{string.Join(",", delta.PeerSqlMutationIds)}]");
        }

        if (!string.IsNullOrWhiteSpace(targetEntityId))
        {
            parts.Add($"TargetEntityId={targetEntityId}");
        }

        if (readBackConfirmedMutation)
        {
            parts.Add("ReadBackConfirmedMutation=True");
        }

        return string.Join("; ", parts);
    }

    private static FlowEntityRowSnapshot CreateUnobservableSnapshot(string? entityId)
        => new(
            Found: false,
            ObservationSource: "Unobservable",
            TableName: null,
            EntityTypeName: null,
            KeyValue: entityId,
            ColumnValues: EmptyColumns);

    // =========================================================================
    // U2: Ambient Tier-3 Per-Tenant DbContext Scope Bootstrapper & DB Isolation Proof
    // =========================================================================

    private sealed record AmbientTenantScopeContext(
        Func<IServiceProvider, string?, IDisposable?> Bootstrapper,
        string? VictimTenantId,
        string? AttackerTenantId);

    private static readonly AsyncLocal<AmbientTenantScopeContext?> s_ambientTenantScope = new();

    private sealed class AmbientTenantScopeRestorer(AmbientTenantScopeContext? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            s_ambientTenantScope.Value = previous;
        }
    }

    internal static IDisposable PushTenantScopeBootstrapper(
        Func<IServiceProvider, string?, IDisposable?>? bootstrapper,
        string? victimTenantId = null,
        string? attackerTenantId = null)
    {
        AmbientTenantScopeContext? previous = s_ambientTenantScope.Value;
        s_ambientTenantScope.Value = bootstrapper is not null
            ? new AmbientTenantScopeContext(bootstrapper, victimTenantId, attackerTenantId)
            : null;
        return new AmbientTenantScopeRestorer(previous);
    }

    internal static IDisposable? ApplyAmbientTenantScope(
        IServiceProvider scopeServices,
        string? explicitTenantId = null,
        ILogger? logger = null)
    {
        AmbientTenantScopeContext? ambient = s_ambientTenantScope.Value;
        if (ambient is null)
        {
            return null;
        }

        try
        {
            return ambient.Bootstrapper(scopeServices, explicitTenantId ?? ambient.VictimTenantId);
        }
        catch (Exception ex)
        {
            (logger ?? NullLogger.Instance).LogDebug(
                ex,
                "[FlowDataStateOracle] Ambient tenant scope bootstrap failed for tenant '{TenantId}': {Message}",
                explicitTenantId ?? ambient.VictimTenantId ?? "(default)",
                ex.Message);
            return null;
        }
    }

    private static string? GetRelationalDatabaseIsolationKey(DbContext dbContext, ILogger? logger = null)
    {
        try
        {
            if (!dbContext.Database.IsRelational())
            {
                return null;
            }

            DbConnection conn = dbContext.Database.GetDbConnection();
            string dataSource = conn.DataSource ?? string.Empty;
            string database = conn.Database ?? string.Empty;
            if (string.IsNullOrWhiteSpace(database))
            {
                return conn.ConnectionString;
            }

            return $"{dataSource}|{database}";
        }
        catch (Exception ex)
        {
            (logger ?? NullLogger.Instance).LogDebug(
                ex,
                "[FlowDataStateOracle] Failed reading relational DB isolation key for '{DbContextType}': {Message}",
                dbContext.GetType().FullName,
                ex.Message);
            return null;
        }
    }

    private static async Task<FlowEntityRowSnapshot> TryAnnotateIsolatedTenantDatabaseAsync(
        IServiceScopeFactory scopeFactory,
        Type dbContextType,
        string? victimDbKey,
        string? victimDbName,
        IEntityType entityType,
        IProperty pkProp,
        object convertedKey,
        FlowEntityRowSnapshot victimSnapshot,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        AmbientTenantScopeContext? ambient = s_ambientTenantScope.Value;
        if (ambient is null
            || string.IsNullOrWhiteSpace(victimDbKey)
            || string.IsNullOrWhiteSpace(ambient.VictimTenantId)
            || string.IsNullOrWhiteSpace(ambient.AttackerTenantId)
            || string.Equals(ambient.VictimTenantId, ambient.AttackerTenantId, StringComparison.OrdinalIgnoreCase))
        {
            return victimSnapshot;
        }

        try
        {
            using IServiceScope attackerScope = scopeFactory.CreateScope();
            using IDisposable? attackerTenantScope = ApplyAmbientTenantScope(
                attackerScope.ServiceProvider,
                ambient.AttackerTenantId,
                logger);

            if (attackerScope.ServiceProvider.GetService(dbContextType) is not DbContext attackerDbContext
                || !attackerDbContext.Database.IsRelational())
            {
                return victimSnapshot;
            }

            string? attackerDbKey = GetRelationalDatabaseIsolationKey(attackerDbContext, logger);
            if (string.IsNullOrWhiteSpace(attackerDbKey)
                || string.Equals(victimDbKey, attackerDbKey, StringComparison.OrdinalIgnoreCase))
            {
                // Shared database across tenants — NOT a physically isolated Tier-3 per-tenant DB.
                return victimSnapshot;
            }

            // Confirm the target row is ABSENT from the attacker's separate database (excludes replicated shared catalogs).
            string? tableName = entityType.GetTableName();
            string? schema = entityType.GetSchema();
            if (string.IsNullOrWhiteSpace(tableName))
            {
                return victimSnapshot;
            }

            string? pkColumn = pkProp.GetColumnName(StoreObjectIdentifier.Table(tableName, schema))
                ?? pkProp.GetColumnName();
            if (string.IsNullOrWhiteSpace(pkColumn))
            {
                return victimSnapshot;
            }

            DbConnection attackerConn = attackerDbContext.Database.GetDbConnection();
            bool openedHere = false;
            bool attackerDbProvisioned = true;
            if (attackerConn.State != ConnectionState.Open)
            {
                try
                {
                    await attackerConn.OpenAsync(cancellationToken).ConfigureAwait(false);
                    openedHere = true;
                }
                catch (DbException openEx) when (
                    openEx.Message.Contains("Cannot open database", StringComparison.OrdinalIgnoreCase)
                    || openEx.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
                    || openEx.Message.Contains("Unknown database", StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogDebug(
                        openEx,
                        "[FlowDataStateOracle] Isolated attacker DB '{AttackerDb}' is not provisioned yet; treating target row as absent in attacker DB.",
                        attackerDbKey);
                    attackerDbProvisioned = false;
                }
            }

            try
            {
                Dictionary<string, string?>? attackerRow = null;
                if (attackerDbProvisioned)
                {
                    string providerName = attackerDbContext.Database.ProviderName ?? string.Empty;
                    string quotedTable = FormatQualifiedTableName(providerName, schema, tableName);
                    string quotedPk = QuoteIdentifier(providerName, pkColumn);
                    try
                    {
                        attackerRow = await ExecuteRowQueryAsync(
                                attackerConn,
                                $"SELECT * FROM {quotedTable} WHERE {quotedPk} = @p0",
                                convertedKey,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (DbException dbEx) when (
                        dbEx.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase)
                        || dbEx.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
                        || dbEx.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
                    {
                        logger.LogDebug(
                            dbEx,
                            "[FlowDataStateOracle] Table '{TableName}' absent in isolated attacker DB '{AttackerDb}'; treating target row as absent in attacker DB.",
                            tableName,
                            attackerDbKey);
                        attackerRow = null;
                    }
                }

                if (attackerRow is not null)
                {
                    // Same PK also exists in attacker tenant's DB -> replicated/shared seed, do not claim exclusivity.
                    return victimSnapshot;
                }
            }
            finally
            {
                if (openedHere && attackerConn.State == ConnectionState.Open)
                {
                    await attackerConn.CloseAsync().ConfigureAwait(false);
                }
            }

            return victimSnapshot with
            {
                HasDbTenantScopePath = true,
                IsolatedTenantDatabaseTenantId = ambient.VictimTenantId.Trim(),
                IsolatedTenantDatabaseName = !string.IsNullOrWhiteSpace(victimDbName) ? victimDbName : victimDbKey
            };
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[FlowDataStateOracle] Tier-3 isolated tenant DB verification failed for table '{TableName}': {Message}",
                victimSnapshot.TableName,
                ex.Message);
            return victimSnapshot;
        }
    }
}
