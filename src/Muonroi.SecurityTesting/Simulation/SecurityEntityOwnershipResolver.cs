// Public only as cross-package internal contract ([EditorBrowsable(Never)]).
#pragma warning disable CS1591
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Metadata;
using Muonroi.SecurityTesting.Hosting;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Classification of a single database row's ownership resolved from EF Core <see cref="IModel"/> foreign keys
/// (hops 0..4), pre-attack row snapshots, or 2-pair empirical corroboration.
/// </summary>
public enum EntityRowOwnerKind
{
    /// <summary>Ownership could not be determined (e.g. unmapped table or missing key).</summary>
    Unknown = 0,

    /// <summary>Row is owned by a specific user (<see cref="EntityRowOwnerResolution.OwnerUserId"/>).</summary>
    UserOwned = 1,

    /// <summary>Table is mapped in the relational model with no FK path to any user entity (shared/global catalog or system table).</summary>
    UnownedOrShared = 2,

    /// <summary>Table is a discovered identity RBAC/role/claim table (<c>IdentityRole</c>, <c>IdentityUserRole</c>, <c>RoleManager</c>, etc.).</summary>
    RbacOrIdentityPrivilege = 3
}

/// <summary>
/// Single hop along a foreign-key ownership chain (<c>TableName.ForeignKeyColumn -> PrincipalTableName.PrincipalKeyColumn</c>).
/// </summary>
public sealed record EntityOwnershipFkHop(
    string TableName,
    string? SchemaName,
    string ForeignKeyColumn,
    string PrincipalTableName,
    string? PrincipalSchemaName,
    string PrincipalKeyColumn,
    IReadOnlyList<string> TablePrimaryKeyColumns);

/// <summary>
/// Structural ownership metadata discovered from EF Core <see cref="IModel"/> for a single mapped table.
/// </summary>
public sealed record TableUserOwnershipInfo(
    Type DbContextType,
    string TableName,
    string NormalizedTableName,
    string? SchemaName,
    string EntityClrTypeName,
    IReadOnlyList<string> PrimaryKeyColumns,
    bool IsUserTable,
    bool IsRbacTable,
    int UserOwnershipHopCount,
    IReadOnlyList<string> DirectUserFkColumns,
    IReadOnlyList<EntityOwnershipFkHop> OwnershipChainToUser,
    IReadOnlyList<string> PrivilegeColumnNames,
    IReadOnlyList<string>? BooleanColumnNames = null)
{
    /// <summary>Gets a value indicating whether this mapped table has a structural FK path (hops 0..4) to a discovered user entity.</summary>
    public bool HasUserOwnershipPath => IsUserTable || UserOwnershipHopCount >= 0;

    /// <summary>Gets a value indicating whether this mapped table has no FK path to a user entity and is not an RBAC table.</summary>
    public bool IsUnownedInModel => !IsUserTable && !IsRbacTable && UserOwnershipHopCount < 0;
}

/// <summary>
/// Result of resolving who owns a specific database row.
/// </summary>
public sealed record EntityRowOwnerResolution(
    EntityRowOwnerKind Kind,
    string? OwnerUserId,
    int HopCount,
    string ResolutionPath,
    string InferenceSource);

/// <summary>
/// Classification of a single committed SQL write statement executed by an unprivileged caller (<c>MSEC202</c>).
/// </summary>
public enum WriteStatementOwnershipClassification
{
    /// <summary>Write exclusively touched row(s) belonging to the caller themselves with no privilege/RBAC change.</summary>
    CallerOwnSelfService = 0,

    /// <summary>Write touched an RBAC/role/claim table, created/deleted a user, or changed a privilege column on a user row.</summary>
    RbacOrPrivilegeEscalation = 1,

    /// <summary>Write touched a user-owned row belonging to a different user.</summary>
    OtherUserOwnedRow = 2,

    /// <summary>Write touched an unowned/shared/system table not owned by the caller.</summary>
    UnownedOrSystemTable = 3,

    /// <summary>Ownership of the mutated row/table could not be positively resolved (fail-closed: treated as non-self-service).</summary>
    Unknown = 4
}

/// <summary>
/// Ownership classification for a single SQL write statement.
/// </summary>
public sealed record ClassifiedWriteStatementOwnership(
    SqlStatementEvidenceRecord Statement,
    WriteStatementOwnershipClassification Classification,
    string? ResolvedOwnerUserId,
    string Reason);

/// <summary>
/// Aggregate ownership analysis across all attributed write statements executed during a probe.
/// </summary>
public sealed record WriteStatementsOwnershipSummary(
    int TotalAttributedWriteStatements,
    int CallerOwnSelfServiceWrites,
    int NonSelfServiceWrites,
    IReadOnlyList<ClassifiedWriteStatementOwnership> Statements)
{
    /// <summary>
    /// True when at least one attributed write statement executed AND every single one exclusively wrote
    /// the caller's own self-service row(s) with zero RBAC, other-user, or unowned/system writes.
    /// </summary>
    public bool AllWritesAreCallerOwnSelfService =>
        TotalAttributedWriteStatements > 0
        && NonSelfServiceWrites == 0
        && CallerOwnSelfServiceWrites == TotalAttributedWriteStatements;
}

/// <summary>
/// Pre-probe in-memory snapshot of user-owned row ownership (<c>(Table, Pk) -> OwnerUserId</c>) and
/// caller user-row column values so <c>DELETE</c> and <c>UPDATE</c> statements can be resolved accurately
/// even after a row is deleted or updated in place.
/// </summary>
public sealed class PreProbeOwnershipSnapshot
{
    internal Dictionary<string, Dictionary<string, string>> RowOwnersByTable { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    internal Dictionary<string, Dictionary<string, Dictionary<string, object?>>> UserRowsByTableAndPk { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    internal bool TryGetRowOwner(string normalizedTable, string pkValue, out string ownerUserId)
    {
        ownerUserId = string.Empty;
        if (RowOwnersByTable.TryGetValue(normalizedTable, out Dictionary<string, string>? tableMap)
            && tableMap.TryGetValue(pkValue, out string? found)
            && !string.IsNullOrWhiteSpace(found))
        {
            ownerUserId = found;
            return true;
        }

        return false;
    }

    internal bool TryGetUserRowBefore(string normalizedTable, string pkValue, out Dictionary<string, object?>? row)
    {
        if (UserRowsByTableAndPk.TryGetValue(normalizedTable, out Dictionary<string, Dictionary<string, object?>>? tableMap)
            && tableMap.TryGetValue(pkValue, out Dictionary<string, object?>? found))
        {
            row = found;
            return true;
        }

        row = null;
        return false;
    }
}

/// <summary>
/// A live database row belonging to a victim user discovered from a mapped user-owned EF Core table (hops 1..4).
/// Used by direct-ownership intra-tenant BOLA probing (Aspect 2 — Step 3) to target concrete victim rows across
/// Route, Query, and Body parameters without hardcoded table or route lists.
/// </summary>
/// <param name="TableInfo">EF Core ownership metadata for the table containing this row.</param>
/// <param name="PrimaryKeyColumn">Primary key column name for the row.</param>
/// <param name="PrimaryKeyValue">Serialized primary key value of the victim row.</param>
/// <param name="OwnerUserId">Resolved owner user identifier (hop-0 principal) matching the victim persona.</param>
/// <param name="Snapshot">Full column snapshot of the row at discovery time.</param>
public sealed record UserOwnedTargetRowSample(
    TableUserOwnershipInfo TableInfo,
    string PrimaryKeyColumn,
    string PrimaryKeyValue,
    string OwnerUserId,
    FlowEntityRowSnapshot Snapshot);

/// <summary>
/// Structural metadata for a user-resource membership join table discovered from EF Core <see cref="IModel"/>
/// (both explicit join entities and implicit many-to-many <c>Dictionary&lt;string, object&gt;</c> join tables),
/// linking a discovered user table to a membership root resource table (e.g. <c>AppUserLibrary</c> linking
/// <c>AspNetUsers</c> and <c>Library</c>, or <c>ProjectMember</c> linking <c>Users</c> and <c>Projects</c>).
/// </summary>
public sealed record MembershipJoinInfo(
    Type DbContextType,
    string JoinTableName,
    string NormalizedJoinTableName,
    string? JoinSchemaName,
    string UserFkColumn,
    string ResourceFkColumn,
    string ResourceTableName,
    string NormalizedResourceTableName,
    string ResourcePrimaryKeyColumn,
    bool IsCompositeJoinPk = false);

/// <summary>
/// Structural metadata for a mapped table whose access scope is governed by a user-resource membership join table
/// either directly (depth 0 = membership root, e.g. <c>Library</c>) or through a descendant FK chain
/// (depth 1..4, e.g. <c>Series -&gt; Library</c>, <c>Volume -&gt; Series -&gt; Library</c>, <c>Chapter -&gt; Volume -&gt; Series -&gt; Library</c>).
/// </summary>
public sealed record MembershipTableOwnershipInfo(
    TableUserOwnershipInfo TableInfo,
    MembershipJoinInfo MembershipJoin,
    int DepthFromMembershipRoot,
    IReadOnlyList<EntityOwnershipFkHop> ChainToMembershipRoot);

/// <summary>
/// A live database row belonging to a membership-scoped resource (depth 0..4) where the victim user IS a member
/// of the root resource in <see cref="MembershipTableOwnershipInfo.MembershipJoin"/> and the attacker user is NOT.
/// </summary>
public sealed record MembershipTargetRowSample(
    MembershipTableOwnershipInfo MembershipTable,
    string PrimaryKeyColumn,
    string PrimaryKeyValue,
    string MembershipRootPrimaryKeyValue,
    string VictimUserId,
    FlowEntityRowSnapshot Snapshot);

/// <summary>
/// Structural EF Core <see cref="IModel"/> write-sink metadata for a mapped table, used by
/// statement-and-model passive write classification (Gate item 5: zero built-in table-name lists).
/// </summary>
public sealed record TableWriteSinkMetadata(
    string TableName,
    string NormalizedTableName,
    bool IsUserOrRbacOrTenantTable,
    bool HasIncomingNavigationOrFk,
    bool HasFkToUserOrTenantTable);

/// <summary>
/// Authoritative, zero-hardcoded-table-name owner resolver built from EF Core <see cref="IModel"/> foreign keys
/// (hops 0..4), pre-attack DB snapshots, and 2-pair empirical corroboration (Aspect 2 — Step 2).
/// Shared across OSS (<see cref="FlowDataStateOracle"/>, <see cref="CrossTenantVerdictGate"/>,
/// <see cref="CombinatorialFlowMatrixRunner"/>) and Enterprise (<c>PrivilegeEscalationAndImpersonationPack</c>,
/// <c>StatefulCrudAttackRunner</c>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed partial class SecurityEntityOwnershipResolver
{
    private const int MaxOwnershipHops = 4;
    private const int MaxPreSnapshotRowsPerTable = 512;

    private static readonly ConditionalWeakTable<IServiceProvider, SecurityEntityOwnershipResolver> Cache = new();

    private static readonly Regex InsertColumnListRegex = new(
        @"\bINSERT\s+(?:OR\s+\w+\s+)?INTO\s+(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\s*\((?<cols>[^)]+)\)\s*VALUES\s*\((?<vals>[^)]+)\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SqlParameterTokenRegex = new(
        @"(^|[\s(=,<>!])([@:$][A-Za-z_0-9]+|\?)(?=$|[\s),;<>!=])",
        RegexOptions.Compiled);

    private static readonly string[] UserPrivilegeColumnTokens =
    [
        "role",
        "admin",
        "superadmin",
        "permission",
        "privilege",
        "claim",
        "scope",
        "isactive",
        "isapproved",
        "isenabled",
        "islocked",
        "lockout",
        "emailconfirmed",
        "twofactorenabled",
        "securitylevel",
        "accesslevel"
    ];

    private readonly object _sync = new();
    private readonly Dictionary<string, TableUserOwnershipInfo> _tablesByNormalizedName =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TableUserOwnershipInfo> _tablesByEntityTypeName =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _userTableNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _rbacTableNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _dependentTablesByPrincipalTable =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TableWriteSinkMetadata> _writeSinkMetadataByNormalizedTable =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MembershipJoinInfo> _membershipJoinsByNormalizedJoinTable =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MembershipTableOwnershipInfo> _membershipTablesByNormalizedName =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MembershipTableOwnershipInfo> _membershipTablesByEntityTypeName =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _unavailableDbContexts = [];

    /// <summary>
    /// Gets diagnostic records (<c>DbContextUnavailable: &lt;type&gt;: &lt;reason&gt;</c>) for any registered
    /// <see cref="DbContext"/> types whose model or connection could not be initialized outside a request scope.
    /// </summary>
    public IReadOnlyList<string> UnavailableDbContexts
    {
        get
        {
            lock (_sync)
            {
                return [.. _unavailableDbContexts];
            }
        }
    }

    /// <summary>
    /// Ensures a minimal default <see cref="HttpContext"/> (bound to <paramref name="scopedServices"/> and
    /// <c>https://localhost/</c>) is active on <see cref="IHttpContextAccessor"/> when none is currently set,
    /// enabling per-request <see cref="DbContext"/> types that resolve their host/provider from request state
    /// to initialize cleanly outside an active ASP.NET Core request pipeline.
    /// </summary>
    public static IDisposable EnsureDefaultHttpContextIfMissing(IServiceProvider? scopedServices)
    {
        if (scopedServices is null)
        {
            return NoOpDisposable.Instance;
        }

        IHttpContextAccessor? accessor = scopedServices.GetService<IHttpContextAccessor>();
        if (accessor is null || accessor.HttpContext is not null)
        {
            return NoOpDisposable.Instance;
        }

        DefaultHttpContext synthetic = new()
        {
            RequestServices = scopedServices
        };
        synthetic.Request.Scheme = "https";
        synthetic.Request.Host = new HostString("localhost");
        synthetic.Request.Path = "/";
        accessor.HttpContext = synthetic;
        return new HttpContextAccessorRestorer(accessor);
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class HttpContextAccessorRestorer(IHttpContextAccessor accessor) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            accessor.HttpContext = null;
        }
    }

    private SecurityEntityOwnershipResolver()
    {
    }

    /// <summary>Gets a value indicating whether at least one EF Core mapped table was indexed.</summary>
    public bool HasModelMetadata
    {
        get
        {
            lock (_sync)
            {
                return _tablesByNormalizedName.Count > 0;
            }
        }
    }

    /// <summary>Gets a value indicating whether at least one user/principal table was discovered in the model.</summary>
    public bool HasDiscoveredUserTables
    {
        get
        {
            lock (_sync)
            {
                return _userTableNames.Count > 0;
            }
        }
    }

    /// <summary>Gets the discovered normalized user/principal table names.</summary>
    public IReadOnlyCollection<string> UserTableNames
    {
        get
        {
            lock (_sync)
            {
                return [.. _userTableNames];
            }
        }
    }

    /// <summary>Gets the discovered normalized RBAC/role/claim table names.</summary>
    public IReadOnlyCollection<string> RbacTableNames
    {
        get
        {
            lock (_sync)
            {
                return [.. _rbacTableNames];
            }
        }
    }

    /// <summary>
    /// Returns normalized table names of all non-user, non-RBAC mapped entities carrying an EF Core foreign key
    /// pointing directly to <paramref name="principalTableName"/> (for example <c>AppUserChapterRating</c>
    /// referencing <c>Chapter</c>).
    /// </summary>
    public IReadOnlyCollection<string> GetDependentTablesWithForeignKeyTo(string? principalTableName)
    {
        if (string.IsNullOrWhiteSpace(principalTableName))
        {
            return [];
        }

        string norm = NormalizeIdentifier(principalTableName);
        lock (_sync)
        {
            return _dependentTablesByPrincipalTable.TryGetValue(norm, out HashSet<string>? dependents)
                ? [.. dependents]
                : [];
        }
    }

    /// <summary>
    /// Gets or builds the cached <see cref="SecurityEntityOwnershipResolver"/> for <paramref name="services"/>.
    /// </summary>
    public static SecurityEntityOwnershipResolver GetOrBuild(
        IServiceProvider? services,
        IEnumerable<string>? additionalDiscoveredUserTables = null,
        ILogger? logger = null)
    {
        if (services is null)
        {
            return new SecurityEntityOwnershipResolver();
        }

        SecurityEntityOwnershipResolver resolver = Cache.GetValue(
            services,
            sp => BuildForServiceProvider(sp, logger ?? NullLogger.Instance));

        if (additionalDiscoveredUserTables is not null)
        {
            resolver.TryAugmentWithDiscoveredUserTables(services, additionalDiscoveredUserTables, logger ?? NullLogger.Instance);
        }

        return resolver;
    }

    /// <summary>
    /// Looks up structural EF Core <see cref="IModel"/> write-sink metadata for <paramref name="tableOrEntityName"/>.
    /// </summary>
    public bool TryGetTableWriteSinkMetadata(string? tableOrEntityName, out TableWriteSinkMetadata? metadata)
    {
        metadata = null;
        if (string.IsNullOrWhiteSpace(tableOrEntityName))
        {
            return false;
        }

        string norm = NormalizeIdentifier(tableOrEntityName);
        if (string.IsNullOrWhiteSpace(norm))
        {
            return false;
        }

        lock (_sync)
        {
            return _writeSinkMetadataByNormalizedTable.TryGetValue(norm, out metadata);
        }
    }

    /// <summary>
    /// Looks up structural ownership metadata for <paramref name="tableOrEntityName"/>.
    /// </summary>
    public TableUserOwnershipInfo? GetTableOwnership(string? tableOrEntityName)
    {
        if (string.IsNullOrWhiteSpace(tableOrEntityName))
        {
            return null;
        }

        string normalized = NormalizeIdentifier(tableOrEntityName);
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        lock (_sync)
        {
            if (_tablesByNormalizedName.TryGetValue(normalized, out TableUserOwnershipInfo? byTable))
            {
                return byTable;
            }

            if (_tablesByEntityTypeName.TryGetValue(normalized, out TableUserOwnershipInfo? byEntity))
            {
                return byEntity;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns <see langword="true"/> only when <paramref name="resolvedOwner"/> proves row ownership via an
    /// EF Core FK chain of at least 1 hop (<c>HopCount &gt;= 1</c>) starting at a non-primary-key column of
    /// <paramref name="tableOrEntityName"/>. A row's own primary key (<c>EfModelUserTable:&lt;Table&gt;.&lt;PK&gt;</c>
    /// or a shared-PK FK) is never accepted as row-scope evidence.
    /// </summary>
    public bool IsValidNonPkScopeFkResolution(
        string? tableOrEntityName,
        EntityRowOwnerResolution? resolvedOwner)
    {
        if (resolvedOwner is not { Kind: EntityRowOwnerKind.UserOwned, HopCount: >= 1 }
            || string.IsNullOrWhiteSpace(resolvedOwner.OwnerUserId)
            || resolvedOwner.ResolutionPath.StartsWith("EfModelUserTable:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        TableUserOwnershipInfo? info = GetTableOwnership(tableOrEntityName);
        if (info is null || info.IsUserTable)
        {
            return false;
        }

        if (resolvedOwner.ResolutionPath.StartsWith("EfModelMembershipJoin:", StringComparison.OrdinalIgnoreCase))
        {
            MembershipTableOwnershipInfo? membership = GetMembershipTableInfo(tableOrEntityName);
            if (membership is null)
            {
                return false;
            }

            if (membership.DepthFromMembershipRoot > 0 && membership.ChainToMembershipRoot.Count > 0)
            {
                string firstMembershipFk = membership.ChainToMembershipRoot[0].ForeignKeyColumn;
                return !string.IsNullOrWhiteSpace(firstMembershipFk)
                    && !info.PrimaryKeyColumns.Contains(firstMembershipFk, StringComparer.OrdinalIgnoreCase);
            }

            // Depth 0 membership root (e.g. Library governed by explicit/implicit AppUserLibrary join table).
            return true;
        }

        string? startFkCol = null;
        if (resolvedOwner.ResolutionPath.StartsWith("EfModelDirectFk:", StringComparison.OrdinalIgnoreCase))
        {
            int dotIdx = resolvedOwner.ResolutionPath.LastIndexOf('.');
            if (dotIdx >= 0 && dotIdx + 1 < resolvedOwner.ResolutionPath.Length)
            {
                startFkCol = resolvedOwner.ResolutionPath[(dotIdx + 1)..];
            }
        }
        else if (info.OwnershipChainToUser.Count > 0)
        {
            startFkCol = info.OwnershipChainToUser[0].ForeignKeyColumn;
        }

        if (string.IsNullOrWhiteSpace(startFkCol))
        {
            return false;
        }

        return !info.PrimaryKeyColumns.Contains(startFkCol, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="tableOrEntityName"/> is mapped in the host's EF Core
    /// <see cref="IModel"/> and has NO structural FK path (hops 0..4) to any discovered user entity.
    /// </summary>
    public bool IsMappedWithoutUserOwner(string? tableOrEntityName)
    {
        if (!HasDiscoveredUserTables)
        {
            return false;
        }

        TableUserOwnershipInfo? info = GetTableOwnership(tableOrEntityName);
        return info is { IsUnownedInModel: true };
    }

    /// <summary>
    /// Resolves who owns a row from its captured column values using EF Core <see cref="IModel"/> metadata first.
    /// Never guesses a short integer value (e.g. <c>Provider=1</c> or <c>IsDefault=1</c>) on an unowned catalog table.
    /// </summary>
    public EntityRowOwnerResolution ResolveRowOwnerFromSnapshot(
        string? tableOrEntityName,
        IReadOnlyDictionary<string, string?>? columnValues,
        string? rowKey = null)
    {
        TableUserOwnershipInfo? info = GetTableOwnership(tableOrEntityName);
        if (info is null)
        {
            return new EntityRowOwnerResolution(
                EntityRowOwnerKind.Unknown,
                OwnerUserId: null,
                HopCount: -1,
                ResolutionPath: "UnmappedTable",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (info.IsRbacTable)
        {
            return new EntityRowOwnerResolution(
                EntityRowOwnerKind.RbacOrIdentityPrivilege,
                OwnerUserId: null,
                HopCount: -1,
                ResolutionPath: $"EfModelRbacTable:{info.TableName}",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }

        if (info.IsUserTable)
        {
            string? pkVal = TryReadFirstColumnValue(columnValues, info.PrimaryKeyColumns) ?? TrimOrNull(rowKey);
            return new EntityRowOwnerResolution(
                EntityRowOwnerKind.UserOwned,
                OwnerUserId: pkVal,
                HopCount: 0,
                ResolutionPath: $"EfModelUserTable:{info.TableName}.{info.PrimaryKeyColumns.FirstOrDefault() ?? "Id"}",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }

        if (info.IsUnownedInModel)
        {
            return new EntityRowOwnerResolution(
                EntityRowOwnerKind.UnownedOrShared,
                OwnerUserId: null,
                HopCount: -1,
                ResolutionPath: $"EfModelNoUserFk:{info.TableName}",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }

        if (info.UserOwnershipHopCount == 1 && info.DirectUserFkColumns.Count > 0)
        {
            foreach (string fkCol in info.DirectUserFkColumns)
            {
                string? val = TryReadColumnValue(columnValues, fkCol);
                if (!string.IsNullOrWhiteSpace(val))
                {
                    return new EntityRowOwnerResolution(
                        EntityRowOwnerKind.UserOwned,
                        OwnerUserId: val,
                        HopCount: 1,
                        ResolutionPath: $"EfModelDirectFk:{info.TableName}.{fkCol}",
                        InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
                }
            }
        }

        return new EntityRowOwnerResolution(
            EntityRowOwnerKind.Unknown,
            OwnerUserId: null,
            HopCount: info.UserOwnershipHopCount,
            ResolutionPath: $"EfModelMultiHopUnresolved:{info.TableName}(hops={info.UserOwnershipHopCount})",
            InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
    }

    /// <summary>
    /// Walks the EF Core <see cref="IModel"/> foreign-key ownership chain (hops 0..4) against the live database
    /// to resolve the owning user ID for <paramref name="rowKey"/> in <paramref name="tableOrEntityName"/>.
    /// </summary>
    public async Task<EntityRowOwnerResolution> ResolveRowOwnerFromDatabaseAsync(
        IServiceProvider? services,
        string? tableOrEntityName,
        string? rowKey,
        CancellationToken cancellationToken = default)
    {
        TableUserOwnershipInfo? info = GetTableOwnership(tableOrEntityName);
        if (info is null || services is null || string.IsNullOrWhiteSpace(rowKey))
        {
            return new EntityRowOwnerResolution(
                EntityRowOwnerKind.Unknown,
                OwnerUserId: null,
                HopCount: -1,
                ResolutionPath: "UnresolvedDbLookup",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        if (info.IsRbacTable)
        {
            return new EntityRowOwnerResolution(
                EntityRowOwnerKind.RbacOrIdentityPrivilege,
                OwnerUserId: null,
                HopCount: -1,
                ResolutionPath: $"EfModelRbacTable:{info.TableName}",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }

        if (info.IsUserTable)
        {
            return new EntityRowOwnerResolution(
                EntityRowOwnerKind.UserOwned,
                OwnerUserId: rowKey.Trim(),
                HopCount: 0,
                ResolutionPath: $"EfModelUserTable:{info.TableName}.{info.PrimaryKeyColumns.FirstOrDefault() ?? "Id"}",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }

        if (info.IsUnownedInModel || info.OwnershipChainToUser.Count == 0)
        {
            return new EntityRowOwnerResolution(
                EntityRowOwnerKind.UnownedOrShared,
                OwnerUserId: null,
                HopCount: -1,
                ResolutionPath: $"EfModelNoUserFk:{info.TableName}",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }

        IServiceScopeFactory? scopeFactory = services.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return new EntityRowOwnerResolution(
                EntityRowOwnerKind.Unknown,
                OwnerUserId: null,
                HopCount: info.UserOwnershipHopCount,
                ResolutionPath: "NoScopeFactory",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            if (scope.ServiceProvider.GetService(info.DbContextType) is not DbContext dbContext)
            {
                return new EntityRowOwnerResolution(
                    EntityRowOwnerKind.Unknown,
                    OwnerUserId: null,
                    HopCount: info.UserOwnershipHopCount,
                    ResolutionPath: "DbContextUnavailable",
                    InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
            }

            DbConnection conn = dbContext.Database.GetDbConnection();
            bool openedHere = conn.State != ConnectionState.Open;
            if (openedHere)
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                SqlDialect dialect = DetectDialect(conn);
                string currentKey = rowKey.Trim();
                List<string> pathParts = [];

                for (int hopIdx = 0; hopIdx < info.OwnershipChainToUser.Count; hopIdx++)
                {
                    EntityOwnershipFkHop hop = info.OwnershipChainToUser[hopIdx];
                    string lookupCol = hopIdx == 0
                        ? (hop.TablePrimaryKeyColumns.FirstOrDefault() ?? "Id")
                        : info.OwnershipChainToUser[hopIdx - 1].PrincipalKeyColumn;

                    string? fkVal = await ReadSingleColumnValueAsync(
                            conn,
                            dialect,
                            hop.SchemaName,
                            hop.TableName,
                            hop.ForeignKeyColumn,
                            lookupCol,
                            currentKey,
                            cancellationToken)
                        .ConfigureAwait(false);

                    pathParts.Add($"{hop.TableName}.{hop.ForeignKeyColumn}->{hop.PrincipalTableName}");
                    if (string.IsNullOrWhiteSpace(fkVal))
                    {
                        return new EntityRowOwnerResolution(
                            EntityRowOwnerKind.Unknown,
                            OwnerUserId: null,
                            HopCount: hopIdx + 1,
                            ResolutionPath: $"EfModelFkWalkMissingRow:{string.Join("->", pathParts)}",
                            InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
                    }

                    currentKey = fkVal.Trim();
                }

                return new EntityRowOwnerResolution(
                    EntityRowOwnerKind.UserOwned,
                    OwnerUserId: currentKey,
                    HopCount: info.OwnershipChainToUser.Count,
                    ResolutionPath: $"EfModelFkWalk:{string.Join(";", pathParts)}",
                    InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
            }
            finally
            {
                if (openedHere && conn.State == ConnectionState.Open)
                {
                    await conn.CloseAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[SecurityEntityOwnershipResolver] Failed walking FK ownership chain for '{Table}' key '{Key}': {Message}",
                info.TableName,
                rowKey,
                ex.Message);
            return new EntityRowOwnerResolution(
                EntityRowOwnerKind.Unknown,
                OwnerUserId: null,
                HopCount: info.UserOwnershipHopCount,
                ResolutionPath: $"EfModelFkWalkError:{ex.GetType().Name}",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }
    }

    /// <summary>
    /// Captures a lightweight pre-probe snapshot of row owners for user-owned tables and current user rows
    /// so subsequent <c>DELETE</c> and <c>UPDATE</c> statements can be attributed accurately even after rows
    /// are deleted or mutated in place.
    /// </summary>
    public async Task<PreProbeOwnershipSnapshot> CapturePreProbeSnapshotAsync(
        IServiceProvider? services,
        CancellationToken cancellationToken = default)
    {
        PreProbeOwnershipSnapshot snapshot = new();
        if (services is null)
        {
            return snapshot;
        }

        List<TableUserOwnershipInfo> userOwnedTables;
        lock (_sync)
        {
            userOwnedTables = _tablesByNormalizedName.Values
                .Where(static t => t.IsUserTable || t.UserOwnershipHopCount == 1)
                .ToList();
        }

        if (userOwnedTables.Count == 0)
        {
            return snapshot;
        }

        IServiceScopeFactory? scopeFactory = services.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return snapshot;
        }

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();
        foreach (IGrouping<Type, TableUserOwnershipInfo> group in userOwnedTables.GroupBy(static t => t.DbContextType))
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(group.Key) is not DbContext dbContext)
                {
                    continue;
                }

                DbConnection conn = dbContext.Database.GetDbConnection();
                bool openedHere = conn.State != ConnectionState.Open;
                if (openedHere)
                {
                    await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    SqlDialect dialect = DetectDialect(conn);
                    foreach (TableUserOwnershipInfo table in group)
                    {
                        if (table.PrimaryKeyColumns.Count != 1)
                        {
                            continue;
                        }

                        string pkCol = table.PrimaryKeyColumns[0];
                        string qualified = FormatQualifiedTable(table.SchemaName, table.TableName, dialect);

                        if (table.IsUserTable)
                        {
                            Dictionary<string, Dictionary<string, object?>> userRows = new(StringComparer.OrdinalIgnoreCase);
                            using DbCommand cmd = conn.CreateCommand();
                            cmd.CommandText = $"SELECT * FROM {qualified}";
                            using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                            int count = 0;
                            while (count < MaxPreSnapshotRowsPerTable && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                Dictionary<string, object?> rowMap = new(StringComparer.OrdinalIgnoreCase);
                                for (int i = 0; i < reader.FieldCount; i++)
                                {
                                    rowMap[reader.GetName(i)] = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
                                        ? null
                                        : reader.GetValue(i);
                                }

                                if (rowMap.TryGetValue(pkCol, out object? rawPk))
                                {
                                    string? pkStr = ConvertToKeyString(rawPk);
                                    if (!string.IsNullOrWhiteSpace(pkStr))
                                    {
                                        userRows[pkStr] = rowMap;
                                    }
                                }

                                count++;
                            }

                            snapshot.UserRowsByTableAndPk[table.NormalizedTableName] = userRows;
                        }
                        else if (table.DirectUserFkColumns.Count > 0)
                        {
                            string fkCol = table.DirectUserFkColumns[0];
                            Dictionary<string, string> ownerMap = new(StringComparer.OrdinalIgnoreCase);
                            using DbCommand cmd = conn.CreateCommand();
                            cmd.CommandText = $"SELECT {QuoteIdent(pkCol, dialect)}, {QuoteIdent(fkCol, dialect)} FROM {qualified}";
                            using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                            int count = 0;
                            while (count < MaxPreSnapshotRowsPerTable && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                string? pkStr = await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false)
                                    ? null
                                    : ConvertToKeyString(reader.GetValue(0));
                                string? fkStr = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
                                    ? null
                                    : ConvertToKeyString(reader.GetValue(1));
                                if (!string.IsNullOrWhiteSpace(pkStr) && !string.IsNullOrWhiteSpace(fkStr))
                                {
                                    ownerMap[pkStr] = fkStr;
                                }

                                count++;
                            }

                            snapshot.RowOwnersByTable[table.NormalizedTableName] = ownerMap;
                        }
                    }
                }
                finally
                {
                    if (openedHere && conn.State == ConnectionState.Open)
                    {
                        await conn.CloseAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[SecurityEntityOwnershipResolver] Pre-probe snapshot skipped DbContext '{DbContext}': {Message}",
                    group.Key.Name,
                    ex.Message);
            }
        }

        return snapshot;
    }

    /// <summary>
    /// Resolves all unique identity tokens (database primary key, username, email, etc.) for a caller given
    /// an initial set of JWT/envelope tokens by matching against discovered user tables.
    /// </summary>
    public async Task<HashSet<string>> ExpandCallerIdentityTokensAsync(
        IServiceProvider? services,
        IEnumerable<string>? seedTokens,
        CancellationToken cancellationToken = default)
    {
        HashSet<string> expanded = new(StringComparer.OrdinalIgnoreCase);
        if (seedTokens is not null)
        {
            foreach (string token in seedTokens)
            {
                if (!string.IsNullOrWhiteSpace(token))
                {
                    expanded.Add(token.Trim());
                }
            }
        }

        if (services is null || expanded.Count == 0)
        {
            return expanded;
        }

        List<TableUserOwnershipInfo> userTables;
        lock (_sync)
        {
            userTables = _tablesByNormalizedName.Values
                .Where(static t => t.IsUserTable)
                .ToList();
        }

        if (userTables.Count == 0)
        {
            return expanded;
        }

        IServiceScopeFactory? scopeFactory = services.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return expanded;
        }

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();
        foreach (TableUserOwnershipInfo userTable in userTables)
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(userTable.DbContextType) is not DbContext dbContext)
                {
                    continue;
                }

                DbConnection conn = dbContext.Database.GetDbConnection();
                bool openedHere = conn.State != ConnectionState.Open;
                if (openedHere)
                {
                    await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    SqlDialect dialect = DetectDialect(conn);
                    string qualified = FormatQualifiedTable(userTable.SchemaName, userTable.TableName, dialect);
                    using DbCommand cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT * FROM {qualified}";
                    using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        Dictionary<string, string?> rowStrings = new(StringComparer.OrdinalIgnoreCase);
                        bool matched = false;
                        for (int i = 0; i < reader.FieldCount; i++)
                        {
                            string col = reader.GetName(i);
                            string? val = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
                                ? null
                                : ConvertToKeyString(reader.GetValue(i));
                            rowStrings[col] = val;
                            if (!string.IsNullOrWhiteSpace(val) && expanded.Contains(val))
                            {
                                // Only match on PK or string identity columns (skip tiny booleans/integers like 0/1 unless it's the PK).
                                bool isPk = userTable.PrimaryKeyColumns.Any(pk => string.Equals(pk, col, StringComparison.OrdinalIgnoreCase));
                                if (isPk || (val.Length >= 3 && !int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
                                {
                                    matched = true;
                                }
                            }
                        }

                        if (matched)
                        {
                            foreach (string pkCol in userTable.PrimaryKeyColumns)
                            {
                                if (rowStrings.TryGetValue(pkCol, out string? pkVal) && !string.IsNullOrWhiteSpace(pkVal))
                                {
                                    expanded.Add(pkVal);
                                }
                            }
                        }
                    }
                }
                finally
                {
                    if (openedHere && conn.State == ConnectionState.Open)
                    {
                        await conn.CloseAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[SecurityEntityOwnershipResolver] Could not expand caller identity tokens from '{Table}': {Message}",
                    userTable.TableName,
                    ex.Message);
            }
        }

        return expanded;
    }

    /// <summary>
    /// Classifies every attributed committed SQL write statement executed during a probe to determine whether
    /// an unprivileged caller only modified their own self-service rows or actually performed an RBAC/other-user/system write.
    /// </summary>
    public async Task<WriteStatementsOwnershipSummary> ClassifyWriteStatementsForCallerAsync(
        IServiceProvider? services,
        IReadOnlyList<SqlStatementEvidenceRecord>? statements,
        IReadOnlySet<string>? callerIdentityTokens,
        PreProbeOwnershipSnapshot? preSnapshot = null,
        CancellationToken cancellationToken = default)
    {
        if (statements is null || statements.Count == 0)
        {
            return new WriteStatementsOwnershipSummary(0, 0, 0, []);
        }

        List<ClassifiedWriteStatementOwnership> classified = [];
        int callerOwnCount = 0;
        int nonSelfServiceCount = 0;

        foreach (SqlStatementEvidenceRecord stmt in statements)
        {
            if (!stmt.IsProbeAttributed
                || !SqlStatementSqlParser.IsWriteOperation(stmt.Operation))
            {
                continue;
            }

            ClassifiedWriteStatementOwnership entry = await ClassifySingleWriteStatementAsync(
                    services,
                    stmt,
                    callerIdentityTokens,
                    preSnapshot,
                    cancellationToken)
                .ConfigureAwait(false);
            classified.Add(entry);

            if (entry.Classification == WriteStatementOwnershipClassification.CallerOwnSelfService)
            {
                callerOwnCount++;
            }
            else
            {
                nonSelfServiceCount++;
            }
        }

        return new WriteStatementsOwnershipSummary(
            TotalAttributedWriteStatements: classified.Count,
            CallerOwnSelfServiceWrites: callerOwnCount,
            NonSelfServiceWrites: nonSelfServiceCount,
            Statements: classified);
    }

    /// <summary>
    /// Evaluates whether the attacker's captured <c>SELECT</c> SQL statements on <paramref name="tableOrEntityName"/>
    /// strictly satisfy all four shared-visibility criteria (Aspect 2 Step 2b):
    /// (1) the <c>OR</c> stands at the top level next to the owner-FK condition (<c>ownerFk = @caller</c>, not inside an <c>AND</c> group or string literal),
    /// (2) every other <c>OR</c> branch compares a non-PK column with a SQL query constant (never a request/SQL parameter),
    /// (3) every leaked victim row snapshot actually fulfills one of those constant branches, and
    /// (4) every attributed non-scalar <c>SELECT</c> statement in the request that can return rows from this table has this form.
    /// Zero hardcoded column names; any ambiguity or unparseable SQL returns <see langword="false"/> so real leaks are never hidden.
    /// </summary>
    public bool HasCallerOwnershipFilterWithSharedVisibilityBranch(
        string? tableOrEntityName,
        IReadOnlyList<SqlStatementEvidenceRecord>? observedStatements,
        string? callerUserId,
        FlowEntityRowSnapshot? leakedRowSnapshot = null,
        IReadOnlyList<FlowEntityRowSnapshot>? additionalLeakedRowSnapshots = null)
    {
        if (string.IsNullOrWhiteSpace(tableOrEntityName)
            || observedStatements is not { Count: > 0 }
            || string.IsNullOrWhiteSpace(callerUserId))
        {
            return false;
        }

        TableUserOwnershipInfo? info = GetTableOwnership(tableOrEntityName);
        if (info is null || info.DirectUserFkColumns.Count == 0)
        {
            return false;
        }

        // Condition (3) requires concrete leaked row snapshot(s) to verify the row actually satisfies the constant branch.
        List<FlowEntityRowSnapshot> rowsToVerify = [];
        if (leakedRowSnapshot is { Found: true } && leakedRowSnapshot.ColumnValues.Count > 0)
        {
            rowsToVerify.Add(leakedRowSnapshot);
        }

        if (additionalLeakedRowSnapshots is { Count: > 0 })
        {
            foreach (FlowEntityRowSnapshot snap in additionalLeakedRowSnapshots)
            {
                if (snap is { Found: true } && snap.ColumnValues.Count > 0)
                {
                    rowsToVerify.Add(snap);
                }
            }
        }

        if (rowsToVerify.Count == 0)
        {
            return false;
        }

        string trimmedCaller = callerUserId.Trim();

        // Condition (4): collect EVERY attributed non-scalar SELECT statement in this request that can return
        // rows from this table (RowsReturned is null or > 0). EVERY one of them must have the strict shared form.
        List<SqlStatementEvidenceRecord> candidateSelects = [];
        foreach (SqlStatementEvidenceRecord stmt in observedStatements)
        {
            if (!stmt.IsProbeAttributed
                || !string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase)
                || stmt.IsScalarAggregateQuery
                || stmt.RowsReturned == 0)
            {
                continue;
            }

            bool referencesTable = string.Equals(NormalizeIdentifier(stmt.TableName), info.NormalizedTableName, StringComparison.OrdinalIgnoreCase)
                || stmt.TablesReferenced.Any(t => string.Equals(NormalizeIdentifier(t), info.NormalizedTableName, StringComparison.OrdinalIgnoreCase));
            if (referencesTable)
            {
                candidateSelects.Add(stmt);
            }
        }

        if (candidateSelects.Count == 0)
        {
            return false;
        }

        foreach (SqlStatementEvidenceRecord stmt in candidateSelects)
        {
            if (!StatementStrictlySatisfiesSharedVisibilityForm(stmt, info, trimmedCaller, rowsToVerify))
            {
                return false;
            }
        }

        return true;
    }

    private static bool StatementStrictlySatisfiesSharedVisibilityForm(
        SqlStatementEvidenceRecord stmt,
        TableUserOwnershipInfo info,
        string trimmedCaller,
        IReadOnlyList<FlowEntityRowSnapshot> leakedRows)
    {
        if (string.IsNullOrWhiteSpace(stmt.CommandText))
        {
            return false;
        }

        bool hasCallerFkEquality = stmt.WherePredicates.Any(p =>
            !p.IsEmptyOrNull
            && !string.IsNullOrWhiteSpace(p.Value)
            && string.Equals(p.Value.Trim(), trimmedCaller, StringComparison.OrdinalIgnoreCase)
            && info.DirectUserFkColumns.Any(fk => string.Equals(NormalizeIdentifier(fk), NormalizeIdentifier(p.ColumnName), StringComparison.OrdinalIgnoreCase)));
        if (!hasCallerFkEquality)
        {
            return false;
        }

        string? whereClause = ExtractTopLevelWhereClause(stmt.CommandText);
        if (string.IsNullOrWhiteSpace(whereClause))
        {
            return false;
        }

        // Split top-level AND conjuncts (after stripping redundant outer parentheses).
        // In `AppUserId = @u AND (a OR b)`, `AppUserId = @u` is its own AND conjunct with no sibling OR -> returns false.
        // In `(AppUserId = @u OR IsGlobal = 1) AND IsDeleted = 0`, the first conjunct splits by top-level OR!
        List<string> andConjuncts = SplitTopLevelBooleanOperator(StripOuterParentheses(whereClause), "AND");
        bool foundValidSharedConjunct = false;

        foreach (string rawConjunct in andConjuncts)
        {
            string conjunct = StripOuterParentheses(rawConjunct);
            List<string> orDisjuncts = SplitTopLevelBooleanOperator(conjunct, "OR");
            if (orDisjuncts.Count < 2)
            {
                continue;
            }

            int ownerBranchIndex = -1;
            for (int i = 0; i < orDisjuncts.Count; i++)
            {
                if (IsDirectOwnerFkEqualityBranch(orDisjuncts[i], info.DirectUserFkColumns))
                {
                    ownerBranchIndex = i;
                    break;
                }
            }

            if (ownerBranchIndex < 0)
            {
                continue;
            }

            // Every OTHER disjunct in this top-level OR must compare a non-PK, non-owner column with a
            // SQL query constant (never a parameter or request value).
            List<ConstantColumnPredicate> constantBranches = [];
            bool allOtherBranchesValid = true;
            for (int i = 0; i < orDisjuncts.Count; i++)
            {
                if (i == ownerBranchIndex)
                {
                    continue;
                }

                if (!TryParseConstantColumnPredicate(orDisjuncts[i], info, out ConstantColumnPredicate? parsed)
                    || parsed is null)
                {
                    allOtherBranchesValid = false;
                    break;
                }

                constantBranches.Add(parsed);
            }

            if (!allOtherBranchesValid || constantBranches.Count == 0)
            {
                return false;
            }

            // Condition (3): every leaked foreign row MUST satisfy at least one of these constant visibility branches
            // (rows owned by the caller themselves already satisfy the owner-FK branch and are not leaks).
            bool verifiedAnyForeignRow = false;
            foreach (FlowEntityRowSnapshot row in leakedRows)
            {
                bool rowOwnedByCaller = info.DirectUserFkColumns.Any(fk =>
                {
                    string normFk = NormalizeIdentifier(fk);
                    foreach (KeyValuePair<string, string?> kvp in row.ColumnValues)
                    {
                        if (string.Equals(NormalizeIdentifier(kvp.Key), normFk, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(kvp.Value)
                            && string.Equals(kvp.Value.Trim(), trimmedCaller, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }

                    return false;
                });

                if (rowOwnedByCaller)
                {
                    continue;
                }

                verifiedAnyForeignRow = true;
                bool rowSatisfiesAny = false;
                foreach (ConstantColumnPredicate branch in constantBranches)
                {
                    if (DoesRowSnapshotSatisfyConstantPredicate(row, branch))
                    {
                        rowSatisfiesAny = true;
                        break;
                    }
                }

                if (!rowSatisfiesAny)
                {
                    return false;
                }
            }

            if (!verifiedAnyForeignRow)
            {
                return false;
            }

            foundValidSharedConjunct = true;
            break;
        }

        return foundValidSharedConjunct;
    }

    /// <summary>
    /// Returns all mapped EF Core domain tables that have a structural ownership FK path (hops 1..4) to a discovered
    /// user entity (excluding the hop-0 user table itself and RBAC tables).
    /// </summary>
    public IReadOnlyList<TableUserOwnershipInfo> GetAllUserOwnedTables()
    {
        lock (_sync)
        {
            return _tablesByNormalizedName.Values
                .Where(static t => !t.IsUserTable && !t.IsRbacTable && t.UserOwnershipHopCount is >= 1 and <= 4)
                .OrderBy(static t => t.UserOwnershipHopCount)
                .ThenBy(static t => t.TableName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// Returns all mapped EF Core tables discovered across indexed <see cref="DbContext"/> models (user, RBAC,
    /// user-owned, and unowned/shared tables).
    /// </summary>
    public IReadOnlyList<TableUserOwnershipInfo> GetAllMappedTables()
    {
        lock (_sync)
        {
            return _tablesByNormalizedName.Values
                .OrderBy(static t => t.TableName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// Returns all discovered user-resource membership join tables from EF Core <see cref="IModel"/>.
    /// </summary>
    public IReadOnlyList<MembershipJoinInfo> GetAllMembershipJoins()
    {
        lock (_sync)
        {
            return _membershipJoinsByNormalizedJoinTable.Values
                .OrderBy(static j => j.ResourceTableName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// Returns all mapped EF Core tables governed by a discovered user-resource membership join table
    /// (depth 0 = root resource, depth 1..4 = descendant tables along FK chains).
    /// </summary>
    public IReadOnlyList<MembershipTableOwnershipInfo> GetAllMembershipScopedTables()
    {
        lock (_sync)
        {
            return _membershipTablesByNormalizedName.Values
                .OrderBy(static m => m.DepthFromMembershipRoot)
                .ThenBy(static m => m.TableInfo.TableName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// Looks up membership-scoped ownership metadata for <paramref name="tableOrEntityName"/>.
    /// </summary>
    public MembershipTableOwnershipInfo? GetMembershipTableInfo(string? tableOrEntityName)
    {
        if (string.IsNullOrWhiteSpace(tableOrEntityName))
        {
            return null;
        }

        string norm = NormalizeIdentifier(tableOrEntityName);
        lock (_sync)
        {
            if (_membershipTablesByNormalizedName.TryGetValue(norm, out MembershipTableOwnershipInfo? byTable))
            {
                return byTable;
            }

            if (_membershipTablesByEntityTypeName.TryGetValue(norm, out MembershipTableOwnershipInfo? byEntity))
            {
                return byEntity;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads live database rows from membership-scoped tables (root + descendants) where the root resource is
    /// linked in the membership join table to a victim user (<paramref name="victimIdentityTokens"/>) and NOT to
    /// an attacker user (<paramref name="attackerIdentityTokens"/>). Suppressed from probe SQL attribution.
    /// </summary>
    public async Task<IReadOnlyList<MembershipTargetRowSample>> ReadVictimOnlyMembershipRowsAsync(
        IServiceProvider? services,
        IReadOnlySet<string> victimIdentityTokens,
        IReadOnlySet<string> attackerIdentityTokens,
        int maxRowsPerTable = 4,
        CancellationToken cancellationToken = default)
    {
        if (services is null
            || victimIdentityTokens is null
            || victimIdentityTokens.Count == 0
            || maxRowsPerTable <= 0)
        {
            return [];
        }

        IServiceScopeFactory? scopeFactory = services.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return [];
        }

        IReadOnlyList<MembershipTableOwnershipInfo> membershipTables = GetAllMembershipScopedTables();

        List<MembershipTargetRowSample> samples = [];
        int scanLimit = Math.Max(maxRowsPerTable * 16, 64);

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();
        foreach (IGrouping<Type, MembershipTableOwnershipInfo> ctxGroup in membershipTables.GroupBy(static m => m.TableInfo.DbContextType))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(ctxGroup.Key) is not DbContext dbContext)
                {
                    continue;
                }

                DbConnection conn = dbContext.Database.GetDbConnection();
                bool openedHere = conn.State != ConnectionState.Open;
                if (openedHere)
                {
                    await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    SqlDialect dialect = DetectDialect(conn);
                    Dictionary<string, Dictionary<string, string>> victimOnlyRootsByJoin = new(StringComparer.OrdinalIgnoreCase);

                    foreach (MembershipJoinInfo join in ctxGroup.Select(static m => m.MembershipJoin).DistinctBy(static j => j.NormalizedJoinTableName, StringComparer.OrdinalIgnoreCase))
                    {
                        Dictionary<string, string> victimRootToUser = new(StringComparer.OrdinalIgnoreCase);
                        HashSet<string> attackerRoots = new(StringComparer.OrdinalIgnoreCase);

                        try
                        {
                            List<Dictionary<string, object?>> joinRows = await ReadRowsLimitedAsync(
                                    conn,
                                    dialect,
                                    join.JoinSchemaName,
                                    join.JoinTableName,
                                    maxRows: 512,
                                    cancellationToken)
                                .ConfigureAwait(false);

                            foreach (Dictionary<string, object?> jRow in joinRows)
                            {
                                string? uVal = jRow.TryGetValue(join.UserFkColumn, out object? uObj) ? ConvertToKeyString(uObj) : null;
                                string? rVal = jRow.TryGetValue(join.ResourceFkColumn, out object? rObj) ? ConvertToKeyString(rObj) : null;
                                if (string.IsNullOrWhiteSpace(uVal) || string.IsNullOrWhiteSpace(rVal))
                                {
                                    continue;
                                }

                                if (attackerIdentityTokens is not null && attackerIdentityTokens.Contains(uVal))
                                {
                                    attackerRoots.Add(rVal);
                                }
                                else if (victimIdentityTokens.Contains(uVal))
                                {
                                    victimRootToUser.TryAdd(rVal, uVal);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            NullLogger.Instance.LogDebug(
                                ex,
                                "[SecurityEntityOwnershipResolver] Could not read membership join table '{JoinTable}': {Message}",
                                join.JoinTableName,
                                ex.Message);
                        }

                        foreach (string atkRoot in attackerRoots)
                        {
                            victimRootToUser.Remove(atkRoot);
                        }

                        victimOnlyRootsByJoin[join.NormalizedJoinTableName] = victimRootToUser;
                    }

                    foreach (MembershipTableOwnershipInfo mTable in ctxGroup)
                    {
                        if (mTable.TableInfo.PrimaryKeyColumns.Count != 1)
                        {
                            continue;
                        }

                        if (!victimOnlyRootsByJoin.TryGetValue(mTable.MembershipJoin.NormalizedJoinTableName, out Dictionary<string, string>? victimOnlyRoots)
                            || victimOnlyRoots.Count == 0)
                        {
                            continue;
                        }

                        string pkCol = mTable.TableInfo.PrimaryKeyColumns[0];
                        List<Dictionary<string, object?>> rawRows;
                        try
                        {
                            rawRows = await ReadRowsLimitedAsync(
                                    conn,
                                    dialect,
                                    mTable.TableInfo.SchemaName,
                                    mTable.TableInfo.TableName,
                                    scanLimit,
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            NullLogger.Instance.LogDebug(
                                ex,
                                "[SecurityEntityOwnershipResolver] Could not read membership-scoped table '{Table}': {Message}",
                                mTable.TableInfo.TableName,
                                ex.Message);
                            continue;
                        }

                        int collectedForTable = 0;
                        foreach (Dictionary<string, object?> rawRow in rawRows)
                        {
                            if (collectedForTable >= maxRowsPerTable)
                            {
                                break;
                            }

                            if (!rawRow.TryGetValue(pkCol, out object? pkObj))
                            {
                                continue;
                            }

                            string? pkVal = ConvertToKeyString(pkObj);
                            if (string.IsNullOrWhiteSpace(pkVal))
                            {
                                continue;
                            }

                            string? resolvedRootPk = await ResolveMembershipRootKeyWithinOpenConnectionAsync(
                                    conn,
                                    dialect,
                                    mTable,
                                    pkVal,
                                    rawRow,
                                    cancellationToken)
                                .ConfigureAwait(false);

                            if (string.IsNullOrWhiteSpace(resolvedRootPk)
                                || !victimOnlyRoots.TryGetValue(resolvedRootPk, out string? victimUid))
                            {
                                continue;
                            }

                            FlowEntityRowSnapshot snapshot = BuildRowSnapshot(mTable.TableInfo, pkVal, rawRow);
                            samples.Add(new MembershipTargetRowSample(
                                MembershipTable: mTable,
                                PrimaryKeyColumn: pkCol,
                                PrimaryKeyValue: pkVal,
                                MembershipRootPrimaryKeyValue: resolvedRootPk,
                                VictimUserId: victimUid,
                                Snapshot: snapshot));
                            collectedForTable++;
                        }
                    }
                }
                finally
                {
                    if (openedHere && conn.State == ConnectionState.Open)
                    {
                        await conn.CloseAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[SecurityEntityOwnershipResolver] Could not inspect victim-only membership rows for DbContext '{DbContext}': {Message}",
                    ctxGroup.Key.Name,
                    ex.Message);
            }
        }

        // Aspect 2 — Step 3 (Tree-Scoped Access): merge victim-only rows discovered through
        // self-referencing hierarchy FKs (EF Core IModel or read-only DB-schema FK fallback).
        IReadOnlyList<MembershipTargetRowSample> treeSamples = await ReadVictimOnlyTreeScopedRowsAsync(
                services,
                victimIdentityTokens,
                attackerIdentityTokens,
                maxRowsPerTable,
                cancellationToken)
            .ConfigureAwait(false);
        if (treeSamples.Count > 0)
        {
            HashSet<string> existingKeys = new(StringComparer.OrdinalIgnoreCase);
            foreach (MembershipTargetRowSample existing in samples)
            {
                existingKeys.Add($"{existing.MembershipTable.TableInfo.NormalizedTableName}|{existing.PrimaryKeyValue}");
            }

            foreach (MembershipTargetRowSample treeSample in treeSamples)
            {
                string key = $"{treeSample.MembershipTable.TableInfo.NormalizedTableName}|{treeSample.PrimaryKeyValue}";
                if (existingKeys.Add(key))
                {
                    samples.Add(treeSample);
                }
            }
        }

        return samples;
    }

    /// <summary>
    /// Returns <see langword="true"/> when EVERY probe-attributed <c>SELECT</c> touching the membership-scoped table
    /// <paramref name="tableName"/> (at least one must exist) joins its membership join table or user table with a
    /// top-level conjunctive (<c>AND</c>-only, zero top-level <c>OR</c>) caller identity predicate.
    /// </summary>
    public bool HasExclusiveCallerMembershipFilter(
        string? tableName,
        IReadOnlyList<SqlStatementEvidenceRecord>? sqlStatements,
        string? callerUserId,
        IReadOnlySet<string>? callerIdentityTokens = null)
    {
        if (string.IsNullOrWhiteSpace(tableName)
            || sqlStatements is null
            || sqlStatements.Count == 0
            || string.IsNullOrWhiteSpace(callerUserId))
        {
            return false;
        }

        MembershipTableOwnershipInfo? mTable = GetMembershipTableInfo(tableName);
        if (mTable is null)
        {
            return false;
        }

        HashSet<string> effectiveCallerTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            callerUserId.Trim()
        };
        if (callerIdentityTokens is not null)
        {
            foreach (string token in callerIdentityTokens)
            {
                if (!string.IsNullOrWhiteSpace(token))
                {
                    effectiveCallerTokens.Add(token.Trim());
                }
            }
        }

        List<string> allowedFilterCols =
        [
            mTable.MembershipJoin.UserFkColumn,
            "Id",
            "UserName",
            "NormalizedUserName",
            "Email",
            "NormalizedEmail"
        ];

        int matchingSelectCount = 0;
        bool allTargetSelectsConjunctive = true;
        bool allTargetSelectsSingleQueryJoin = true;
        bool hasDedicatedCallerMembershipLookup = false;

        foreach (SqlStatementEvidenceRecord stmt in sqlStatements)
        {
            if (!stmt.IsProbeAttributed
                || !string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool referencesJoin = stmt.TablesReferenced.Any(t =>
                string.Equals(NormalizeIdentifier(t), mTable.MembershipJoin.NormalizedJoinTableName, StringComparison.OrdinalIgnoreCase));
            bool referencesJoinOrUser = referencesJoin
                || stmt.TablesReferenced.Any(t => _userTableNames.Contains(NormalizeIdentifier(t)));

            string? whereClause = string.IsNullOrWhiteSpace(stmt.CommandText)
                ? null
                : ExtractTopLevelWhereClause(stmt.CommandText);
            bool hasConjunctiveWhere = !string.IsNullOrWhiteSpace(whereClause)
                && SplitTopLevelBooleanOperator(whereClause, "OR").Count <= 1;

            bool hasCallerBoundPredicate = stmt.WherePredicates.Any(p =>
                !p.IsEmptyOrNull
                && !string.IsNullOrWhiteSpace(p.Value)
                && effectiveCallerTokens.Contains(p.Value.Trim())
                && allowedFilterCols.Any(c => string.Equals(NormalizeIdentifier(c), NormalizeIdentifier(p.ColumnName), StringComparison.OrdinalIgnoreCase)));

            // Pattern 2 (materialized membership lookup, e.g. `GetUserLibraries(userId).ToListAsync()` followed by
            // `Where(s => allowedLibraries.Contains(s.LibraryId))`): a dedicated SELECT against the membership join
            // table bound conjunctively to the caller's identity.
            if (referencesJoin && hasConjunctiveWhere && hasCallerBoundPredicate)
            {
                hasDedicatedCallerMembershipLookup = true;
            }

            bool referencesTable = string.Equals(NormalizeIdentifier(stmt.TableName), mTable.TableInfo.NormalizedTableName, StringComparison.OrdinalIgnoreCase)
                || stmt.TablesReferenced.Any(t => string.Equals(NormalizeIdentifier(t), mTable.TableInfo.NormalizedTableName, StringComparison.OrdinalIgnoreCase));
            if (!referencesTable)
            {
                continue;
            }

            matchingSelectCount++;

            if (!hasConjunctiveWhere)
            {
                allTargetSelectsConjunctive = false;
                allTargetSelectsSingleQueryJoin = false;
                continue;
            }

            if (!referencesJoinOrUser || !hasCallerBoundPredicate)
            {
                allTargetSelectsSingleQueryJoin = false;
            }
        }

        if (matchingSelectCount > 0 && allTargetSelectsSingleQueryJoin)
        {
            return true;
        }

        return hasDedicatedCallerMembershipLookup && allTargetSelectsConjunctive;
    }

    private static async Task<string?> ResolveMembershipRootKeyWithinOpenConnectionAsync(
        DbConnection conn,
        SqlDialect dialect,
        MembershipTableOwnershipInfo mTable,
        string rowPkVal,
        Dictionary<string, object?> rawRow,
        CancellationToken cancellationToken)
    {
        if (mTable.DepthFromMembershipRoot == 0 || mTable.ChainToMembershipRoot.Count == 0)
        {
            return rowPkVal;
        }

        EntityOwnershipFkHop firstHop = mTable.ChainToMembershipRoot[0];
        if (!rawRow.TryGetValue(firstHop.ForeignKeyColumn, out object? firstFkObj))
        {
            return null;
        }

        string? currentKey = ConvertToKeyString(firstFkObj);
        if (string.IsNullOrWhiteSpace(currentKey))
        {
            return null;
        }

        for (int hopIdx = 1; hopIdx < mTable.ChainToMembershipRoot.Count; hopIdx++)
        {
            EntityOwnershipFkHop hop = mTable.ChainToMembershipRoot[hopIdx];
            string? nextKey = await ReadSingleColumnValueAsync(
                    conn,
                    dialect,
                    hop.SchemaName,
                    hop.TableName,
                    hop.ForeignKeyColumn,
                    mTable.ChainToMembershipRoot[hopIdx - 1].PrincipalKeyColumn,
                    currentKey,
                    cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(nextKey))
            {
                return null;
            }

            currentKey = nextKey;
        }

        return currentKey;
    }

    /// <summary>
    /// Resolves any discovered user-table primary keys matching <paramref name="identityHints"/> (such as JWT
    /// <c>nameid</c>, <c>sub</c>, <c>unique_name</c>, username, or email) so callers whose auth envelope exposes a
    /// username or email still match integer/GUID foreign keys in user-owned tables.
    /// </summary>
    public async Task<IReadOnlySet<string>> ResolveUserPrimaryKeyTokensAsync(
        IServiceProvider? services,
        IReadOnlySet<string>? identityHints,
        CancellationToken cancellationToken = default)
    {
        HashSet<string> resolved = new(StringComparer.OrdinalIgnoreCase);
        if (identityHints is null || identityHints.Count == 0)
        {
            return resolved;
        }

        foreach (string hint in identityHints)
        {
            if (!string.IsNullOrWhiteSpace(hint))
            {
                resolved.Add(hint.Trim());
            }
        }

        if (services is null)
        {
            return resolved;
        }

        IServiceScopeFactory? scopeFactory = services.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return resolved;
        }

        List<TableUserOwnershipInfo> userTables;
        lock (_sync)
        {
            userTables = _tablesByNormalizedName.Values
                .Where(static t => t.IsUserTable && t.PrimaryKeyColumns.Count == 1)
                .ToList();
        }

        if (userTables.Count == 0)
        {
            return resolved;
        }

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();
        foreach (IGrouping<Type, TableUserOwnershipInfo> group in userTables.GroupBy(static t => t.DbContextType))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(group.Key) is not DbContext dbContext)
                {
                    continue;
                }

                DbConnection conn = dbContext.Database.GetDbConnection();
                bool openedHere = conn.State != ConnectionState.Open;
                if (openedHere)
                {
                    await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    SqlDialect dialect = DetectDialect(conn);
                    foreach (TableUserOwnershipInfo userTable in group)
                    {
                        string pkCol = userTable.PrimaryKeyColumns[0];
                        List<Dictionary<string, object?>> rows = await ReadRowsLimitedAsync(
                                conn,
                                dialect,
                                userTable.SchemaName,
                                userTable.TableName,
                                maxRows: 256,
                                cancellationToken)
                            .ConfigureAwait(false);

                        foreach (Dictionary<string, object?> row in rows)
                        {
                            if (!row.TryGetValue(pkCol, out object? pkObj))
                            {
                                continue;
                            }

                            string? pkVal = ConvertToKeyString(pkObj);
                            if (string.IsNullOrWhiteSpace(pkVal))
                            {
                                continue;
                            }

                            bool matchesRow = resolved.Contains(pkVal);
                            if (!matchesRow)
                            {
                                foreach (KeyValuePair<string, object?> kvp in row)
                                {
                                    if (!IsUserIdentityLookupColumn(kvp.Key))
                                    {
                                        continue;
                                    }

                                    string? cellVal = ConvertToKeyString(kvp.Value);
                                    if (!string.IsNullOrWhiteSpace(cellVal) && resolved.Contains(cellVal))
                                    {
                                        matchesRow = true;
                                        break;
                                    }
                                }
                            }

                            if (matchesRow)
                            {
                                resolved.Add(pkVal);
                                foreach (KeyValuePair<string, object?> kvp in row)
                                {
                                    if (!IsUserIdentityLookupColumn(kvp.Key))
                                    {
                                        continue;
                                    }

                                    string? cellVal = ConvertToKeyString(kvp.Value);
                                    if (!string.IsNullOrWhiteSpace(cellVal))
                                    {
                                        resolved.Add(cellVal);
                                    }
                                }
                            }
                        }
                    }
                }
                finally
                {
                    if (openedHere && conn.State == ConnectionState.Open)
                    {
                        await conn.CloseAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[SecurityEntityOwnershipResolver] Could not resolve user PK tokens from DbContext '{DbContext}': {Message}",
                    group.Key.Name,
                    ex.Message);
            }
        }

        return resolved;
    }

    private static bool IsUserIdentityLookupColumn(string columnName)
    {
        string norm = NormalizeIdentifier(columnName);
        return string.Equals(norm, "UserName", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "NormalizedUserName", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "Email", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "NormalizedEmail", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "EmailAddress", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "AccountHandle", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "UserGuid", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "LoginName", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <see langword="true"/> when EVERY probe-attributed <c>SELECT</c> statement touching
    /// <paramref name="tableName"/> (at least one such <c>SELECT</c> must exist) enforces a top-level conjunctive
    /// (<c>AND</c>-only, zero top-level <c>OR</c>) owner-FK equality predicate bound to <paramref name="callerUserId"/>
    /// (either directly on <paramref name="tableName"/> for hop-1 tables, or on an ownership-chain parent table joined
    /// in the same query for hop-2..4 tables).
    /// </summary>
    public bool HasExclusiveCallerOwnerFilterWithoutOr(
        string? tableName,
        IReadOnlyList<SqlStatementEvidenceRecord>? sqlStatements,
        string? callerUserId,
        IReadOnlySet<string>? callerIdentityTokens = null)
    {
        if (string.IsNullOrWhiteSpace(tableName)
            || sqlStatements is null
            || sqlStatements.Count == 0
            || string.IsNullOrWhiteSpace(callerUserId))
        {
            return false;
        }

        TableUserOwnershipInfo? tableInfo = GetTableOwnership(tableName);
        if (tableInfo is null || !tableInfo.HasUserOwnershipPath || tableInfo.IsUserTable)
        {
            return false;
        }

        // Collect all valid owner-FK columns on this table (hop 1) or on the final hop-1 ancestor in its ownership chain (hop 2..4).
        HashSet<string> candidateOwnerFkCols = new(StringComparer.OrdinalIgnoreCase);
        foreach (string col in tableInfo.DirectUserFkColumns)
        {
            candidateOwnerFkCols.Add(col);
        }

        string? requiredOwnerAncestorTable = null;
        if (candidateOwnerFkCols.Count == 0 && tableInfo.OwnershipChainToUser.Count > 0)
        {
            EntityOwnershipFkHop lastHop = tableInfo.OwnershipChainToUser[^1];
            if (!string.IsNullOrWhiteSpace(lastHop.ForeignKeyColumn))
            {
                candidateOwnerFkCols.Add(lastHop.ForeignKeyColumn);
            }

            if (!string.IsNullOrWhiteSpace(lastHop.TableName))
            {
                requiredOwnerAncestorTable = NormalizeIdentifier(lastHop.TableName);
            }
        }

        if (candidateOwnerFkCols.Count == 0)
        {
            return false;
        }

        HashSet<string> effectiveCallerTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            callerUserId.Trim()
        };
        if (callerIdentityTokens is not null)
        {
            foreach (string token in callerIdentityTokens)
            {
                if (!string.IsNullOrWhiteSpace(token))
                {
                    effectiveCallerTokens.Add(token.Trim());
                }
            }
        }

        HashSet<string> userTableLookupCols = new(StringComparer.OrdinalIgnoreCase)
        {
            "Id",
            "UserName",
            "NormalizedUserName",
            "Email",
            "NormalizedEmail",
            "EmailAddress",
            "AccountHandle",
            "UserGuid",
            "LoginName"
        };

        List<string> fkColumnList = [.. candidateOwnerFkCols];
        List<string> fkOrUserLookupCols = [.. candidateOwnerFkCols, .. userTableLookupCols];
        int matchingSelectCount = 0;

        foreach (SqlStatementEvidenceRecord stmt in sqlStatements)
        {
            if (!stmt.IsProbeAttributed
                || !string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool referencesTable = string.Equals(NormalizeIdentifier(stmt.TableName), tableInfo.NormalizedTableName, StringComparison.OrdinalIgnoreCase)
                || stmt.TablesReferenced.Any(t => string.Equals(NormalizeIdentifier(t), tableInfo.NormalizedTableName, StringComparison.OrdinalIgnoreCase));
            if (!referencesTable)
            {
                continue;
            }

            matchingSelectCount++;

            if (string.IsNullOrWhiteSpace(stmt.CommandText))
            {
                return false;
            }

            string? whereClause = ExtractEffectiveWhereClause(stmt.CommandText);
            if (string.IsNullOrWhiteSpace(whereClause))
            {
                return false;
            }

            // A top-level OR weakens caller exclusivity (e.g. WHERE AppUserId = @caller OR IsGlobal = 1).
            if (SplitTopLevelBooleanOperator(whereClause, "OR").Count > 1)
            {
                return false;
            }

            // For hop-2..4 tables (e.g. ReadingListItem -> ReadingList -> AppUser), an AppUserId predicate in
            // an unrelated joined/projected table (e.g. AppUserProgress) does NOT prove ownership filtering on
            // the actual hop-1 owner ancestor table (ReadingList) unless that ancestor table is referenced!
            if (!string.IsNullOrWhiteSpace(requiredOwnerAncestorTable)
                && !stmt.TablesReferenced.Any(t => string.Equals(NormalizeIdentifier(t), requiredOwnerAncestorTable, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            bool joinsUserTable = stmt.TablesReferenced.Any(t => _userTableNames.Contains(NormalizeIdentifier(t)));
            List<string> allowedCols = joinsUserTable ? fkOrUserLookupCols : fkColumnList;

            bool hasCallerBoundFkPredicate = false;
            foreach (SqlWherePredicateTerm pred in stmt.WherePredicates)
            {
                if (pred.IsEmptyOrNull || string.IsNullOrWhiteSpace(pred.Value))
                {
                    continue;
                }

                string normCol = NormalizeIdentifier(pred.ColumnName);
                if (allowedCols.Any(fk => string.Equals(NormalizeIdentifier(fk), normCol, StringComparison.OrdinalIgnoreCase))
                    && effectiveCallerTokens.Contains(pred.Value.Trim()))
                {
                    hasCallerBoundFkPredicate = true;
                    break;
                }
            }

            if (!hasCallerBoundFkPredicate)
            {
                return false;
            }

            List<string> conjuncts = SplitTopLevelBooleanOperator(whereClause, "AND");
            bool hasDirectTopLevelOwnerConjunct = conjuncts.Any(c => IsDirectOwnerFkEqualityBranch(c, allowedCols));
            if (!hasDirectTopLevelOwnerConjunct)
            {
                return false;
            }
        }

        return matchingSelectCount > 0;
    }

    /// <summary>
    /// Returns <see langword="true"/> when a single probe-attributed <c>SELECT</c> statement scopes its primary
    /// returned table (either a user table such as <c>AspNetUsers</c> filtered by caller identity, or a domain
    /// user-owned table filtered by its direct owner FK) exclusively to <paramref name="callerUserId"/> without
    /// a top-level <c>OR</c>, including EF Core <c>AsSplitQuery()</c> derived-table drivers.
    /// </summary>
    public bool IsSelectStatementCallerScoped(
        SqlStatementEvidenceRecord? stmt,
        string? callerUserId,
        IReadOnlySet<string>? callerIdentityTokens = null)
    {
        if (stmt is null
            || !stmt.IsProbeAttributed
            || !string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(stmt.CommandText)
            || string.IsNullOrWhiteSpace(callerUserId))
        {
            return false;
        }

        string? whereClause = ExtractEffectiveWhereClause(stmt.CommandText);
        if (string.IsNullOrWhiteSpace(whereClause))
        {
            return false;
        }

        if (SplitTopLevelBooleanOperator(whereClause, "OR").Count > 1)
        {
            return false;
        }

        HashSet<string> effectiveCallerTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            callerUserId.Trim()
        };
        if (callerIdentityTokens is not null)
        {
            foreach (string token in callerIdentityTokens)
            {
                if (!string.IsNullOrWhiteSpace(token))
                {
                    effectiveCallerTokens.Add(token.Trim());
                }
            }
        }

        HashSet<string> allowedCols = new(StringComparer.OrdinalIgnoreCase);
        bool primaryOrDerivedIsUserTable = false;

        if (!string.IsNullOrWhiteSpace(stmt.TableName))
        {
            string normPrimary = NormalizeIdentifier(stmt.TableName);
            if (_userTableNames.Contains(normPrimary))
            {
                primaryOrDerivedIsUserTable = true;
            }
            else
            {
                TableUserOwnershipInfo? primaryInfo = GetTableOwnership(stmt.TableName);
                if (primaryInfo is not null)
                {
                    foreach (string fk in primaryInfo.DirectUserFkColumns)
                    {
                        allowedCols.Add(fk);
                    }

                    if (primaryInfo.DirectUserFkColumns.Count == 0 && primaryInfo.OwnershipChainToUser.Count > 0)
                    {
                        EntityOwnershipFkHop lastHop = primaryInfo.OwnershipChainToUser[^1];
                        if (!string.IsNullOrWhiteSpace(lastHop.ForeignKeyColumn)
                            && !string.IsNullOrWhiteSpace(lastHop.TableName)
                            && stmt.TablesReferenced.Any(t => string.Equals(
                                NormalizeIdentifier(t),
                                NormalizeIdentifier(lastHop.TableName),
                                StringComparison.OrdinalIgnoreCase)))
                        {
                            allowedCols.Add(lastHop.ForeignKeyColumn);
                        }
                    }
                }
            }
        }

        if (primaryOrDerivedIsUserTable
            || stmt.TablesReferenced.Any(t => _userTableNames.Contains(NormalizeIdentifier(t))))
        {
            allowedCols.Add("Id");
            allowedCols.Add("UserName");
            allowedCols.Add("NormalizedUserName");
            allowedCols.Add("Email");
            allowedCols.Add("NormalizedEmail");
            allowedCols.Add("EmailAddress");
            allowedCols.Add("AccountHandle");
            allowedCols.Add("UserGuid");
            allowedCols.Add("LoginName");
        }

        if (allowedCols.Count == 0)
        {
            return false;
        }

        List<string> allowedColList = [.. allowedCols];
        bool hasCallerBoundPredicate = false;
        foreach (SqlWherePredicateTerm pred in stmt.WherePredicates)
        {
            if (pred.IsEmptyOrNull || string.IsNullOrWhiteSpace(pred.Value))
            {
                continue;
            }

            string normCol = NormalizeIdentifier(pred.ColumnName);
            if (allowedColList.Any(col => string.Equals(NormalizeIdentifier(col), normCol, StringComparison.OrdinalIgnoreCase))
                && effectiveCallerTokens.Contains(pred.Value.Trim()))
            {
                hasCallerBoundPredicate = true;
                break;
            }
        }

        if (!hasCallerBoundPredicate)
        {
            return false;
        }

        List<string> conjuncts = SplitTopLevelBooleanOperator(whereClause, "AND");
        return conjuncts.Any(c => IsDirectOwnerFkEqualityBranch(c, allowedColList));
    }

    /// <summary>
    /// Reads live database rows belonging strictly to the victim user (<paramref name="victimIdentityTokens"/>)
    /// and NOT to the attacker user (<paramref name="attackerIdentityTokens"/>) across all EF Core user-owned tables
    /// (hops 1..4). Suppressed from probe SQL attribution via <see cref="ScopedEfSqlAuditListener.BeginSuppression"/>.
    /// </summary>
    public async Task<IReadOnlyList<UserOwnedTargetRowSample>> ReadUserOwnedVictimRowsAsync(
        IServiceProvider? services,
        IReadOnlySet<string> victimIdentityTokens,
        IReadOnlySet<string> attackerIdentityTokens,
        int maxRowsPerTable = 4,
        CancellationToken cancellationToken = default)
    {
        if (services is null
            || victimIdentityTokens is null
            || victimIdentityTokens.Count == 0
            || maxRowsPerTable <= 0)
        {
            return [];
        }

        IServiceScopeFactory? scopeFactory = services.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return [];
        }

        IReadOnlyList<TableUserOwnershipInfo> userOwnedTables = GetAllUserOwnedTables();
        if (userOwnedTables.Count == 0)
        {
            return [];
        }

        List<UserOwnedTargetRowSample> samples = [];
        int scanLimit = Math.Max(maxRowsPerTable * 16, 64);

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();
        foreach (IGrouping<Type, TableUserOwnershipInfo> group in userOwnedTables.GroupBy(static t => t.DbContextType))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(group.Key) is not DbContext dbContext)
                {
                    continue;
                }

                DbConnection conn = dbContext.Database.GetDbConnection();
                bool openedHere = conn.State != ConnectionState.Open;
                if (openedHere)
                {
                    await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    SqlDialect dialect = DetectDialect(conn);
                    foreach (TableUserOwnershipInfo table in group)
                    {
                        if (table.PrimaryKeyColumns.Count != 1)
                        {
                            continue;
                        }

                        string pkCol = table.PrimaryKeyColumns[0];
                        List<Dictionary<string, object?>> rawRows;
                        try
                        {
                            rawRows = await ReadRowsLimitedAsync(conn, dialect, table.SchemaName, table.TableName, scanLimit, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            NullLogger.Instance.LogDebug(
                                ex,
                                "[SecurityEntityOwnershipResolver] Could not read rows from user-owned table '{Table}': {Message}",
                                table.TableName,
                                ex.Message);
                            continue;
                        }

                        int collectedForTable = 0;
                        foreach (Dictionary<string, object?> rawRow in rawRows)
                        {
                            if (collectedForTable >= maxRowsPerTable)
                            {
                                break;
                            }

                            if (!rawRow.TryGetValue(pkCol, out object? pkObj))
                            {
                                continue;
                            }

                            string? pkVal = ConvertToKeyString(pkObj);
                            if (string.IsNullOrWhiteSpace(pkVal))
                            {
                                continue;
                            }

                            string? ownerUserId = await ResolveRowOwnerWithinOpenConnectionAsync(
                                    conn,
                                    dialect,
                                    table,
                                    rawRow,
                                    cancellationToken)
                                .ConfigureAwait(false);

                            if (string.IsNullOrWhiteSpace(ownerUserId)
                                || !victimIdentityTokens.Contains(ownerUserId)
                                || (attackerIdentityTokens is not null && attackerIdentityTokens.Contains(ownerUserId)))
                            {
                                continue;
                            }

                            FlowEntityRowSnapshot snapshot = BuildRowSnapshot(table, pkVal, rawRow);
                            samples.Add(new UserOwnedTargetRowSample(
                                TableInfo: table,
                                PrimaryKeyColumn: pkCol,
                                PrimaryKeyValue: pkVal,
                                OwnerUserId: ownerUserId,
                                Snapshot: snapshot));
                            collectedForTable++;
                        }
                    }
                }
                finally
                {
                    if (openedHere && conn.State == ConnectionState.Open)
                    {
                        await conn.CloseAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[SecurityEntityOwnershipResolver] Could not inspect victim rows for DbContext '{DbContext}': {Message}",
                    group.Key.Name,
                    ex.Message);
            }
        }

        return samples;
    }

    /// <summary>
    /// Captures a live single-row <see cref="FlowEntityRowSnapshot"/> for <paramref name="primaryKeyValue"/> in
    /// <paramref name="tableInfo"/> inside <see cref="ScopedEfSqlAuditListener.BeginSuppression"/> so pre-probe and
    /// post-probe DB state can be compared without polluting probe SQL telemetry.
    /// </summary>
    public async Task<FlowEntityRowSnapshot> CaptureLiveRowSnapshotAsync(
        IServiceProvider? services,
        TableUserOwnershipInfo? tableInfo,
        string? primaryKeyValue,
        CancellationToken cancellationToken = default)
    {
        if (services is null
            || tableInfo is null
            || tableInfo.PrimaryKeyColumns.Count != 1
            || string.IsNullOrWhiteSpace(primaryKeyValue))
        {
            return new FlowEntityRowSnapshot(
                Found: false,
                ObservationSource: "DirectSnapshotSkipped",
                TableName: tableInfo?.TableName,
                EntityTypeName: tableInfo?.EntityClrTypeName,
                KeyValue: primaryKeyValue,
                ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
        }

        IServiceScopeFactory? scopeFactory = services.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return new FlowEntityRowSnapshot(
                Found: false,
                ObservationSource: "DirectSnapshotNoScopeFactory",
                TableName: tableInfo.TableName,
                EntityTypeName: tableInfo.EntityClrTypeName,
                KeyValue: primaryKeyValue,
                ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
        }

        string pkCol = tableInfo.PrimaryKeyColumns[0];
        string trimmedPk = primaryKeyValue.Trim();

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            if (scope.ServiceProvider.GetService(tableInfo.DbContextType) is not DbContext dbContext)
            {
                return new FlowEntityRowSnapshot(
                    Found: false,
                    ObservationSource: "DirectSnapshotNoDbContext",
                    TableName: tableInfo.TableName,
                    EntityTypeName: tableInfo.EntityClrTypeName,
                    KeyValue: trimmedPk,
                    ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
            }

            DbConnection conn = dbContext.Database.GetDbConnection();
            bool openedHere = conn.State != ConnectionState.Open;
            if (openedHere)
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                SqlDialect dialect = DetectDialect(conn);
                string qualified = FormatQualifiedTable(tableInfo.SchemaName, tableInfo.TableName, dialect);
                object typedPkValue = CoercePrimaryKeyParameterForModel(dbContext.Model, tableInfo, pkCol, trimmedPk);

                using DbCommand cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT * FROM {qualified} WHERE {QuoteIdent(pkCol, dialect)} = @pk";
                AddParameter(cmd, "@pk", typedPkValue);

                using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return new FlowEntityRowSnapshot(
                        Found: false,
                        ObservationSource: $"DirectSnapshotMissing:{tableInfo.TableName}.{pkCol}={trimmedPk}",
                        TableName: tableInfo.TableName,
                        EntityTypeName: tableInfo.EntityClrTypeName,
                        KeyValue: trimmedPk,
                        ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
                }

                Dictionary<string, object?> rawRow = new(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    rawRow[reader.GetName(i)] = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
                        ? null
                        : reader.GetValue(i);
                }

                return BuildRowSnapshot(tableInfo, trimmedPk, rawRow);
            }
            finally
            {
                if (openedHere && conn.State == ConnectionState.Open)
                {
                    await conn.CloseAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[SecurityEntityOwnershipResolver] Could not capture live row snapshot for '{Table}' ({Pk}={Val}): {Message}",
                tableInfo.TableName,
                pkCol,
                trimmedPk,
                ex.Message);
            return new FlowEntityRowSnapshot(
                Found: false,
                ObservationSource: $"DirectSnapshotError:{ex.GetType().Name}",
                TableName: tableInfo.TableName,
                EntityTypeName: tableInfo.EntityClrTypeName,
                KeyValue: trimmedPk,
                ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
        }
    }

    private static FlowEntityRowSnapshot BuildRowSnapshot(
        TableUserOwnershipInfo tableInfo,
        string pkVal,
        Dictionary<string, object?> rawRow)
    {
        Dictionary<string, string?> stringValues = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, object?> kvp in rawRow)
        {
            stringValues[kvp.Key] = ConvertToKeyString(kvp.Value);
        }

        return new FlowEntityRowSnapshot(
            Found: true,
            ObservationSource: $"EfModelDirectSnapshot:{tableInfo.TableName}({tableInfo.PrimaryKeyColumns[0]}={pkVal})",
            TableName: tableInfo.TableName,
            EntityTypeName: tableInfo.EntityClrTypeName,
            KeyValue: pkVal,
            ColumnValues: stringValues);
    }

    private static async Task<string?> ResolveRowOwnerWithinOpenConnectionAsync(
        DbConnection conn,
        SqlDialect dialect,
        TableUserOwnershipInfo tableInfo,
        Dictionary<string, object?> rawRow,
        CancellationToken cancellationToken)
    {
        if (tableInfo.UserOwnershipHopCount == 1 && tableInfo.DirectUserFkColumns.Count > 0)
        {
            foreach (string fkCol in tableInfo.DirectUserFkColumns)
            {
                if (rawRow.TryGetValue(fkCol, out object? val))
                {
                    string? ownerId = ConvertToKeyString(val);
                    if (!string.IsNullOrWhiteSpace(ownerId))
                    {
                        return ownerId;
                    }
                }
            }

            return null;
        }

        if (tableInfo.UserOwnershipHopCount >= 2 && tableInfo.OwnershipChainToUser.Count > 0)
        {
            EntityOwnershipFkHop firstHop = tableInfo.OwnershipChainToUser[0];
            if (!rawRow.TryGetValue(firstHop.ForeignKeyColumn, out object? firstFkObj))
            {
                return null;
            }

            string? currentKey = ConvertToKeyString(firstFkObj);
            if (string.IsNullOrWhiteSpace(currentKey))
            {
                return null;
            }

            for (int hopIdx = 1; hopIdx < tableInfo.OwnershipChainToUser.Count; hopIdx++)
            {
                EntityOwnershipFkHop hop = tableInfo.OwnershipChainToUser[hopIdx];
                string? nextKey = await ReadSingleColumnValueAsync(
                        conn,
                        dialect,
                        hop.SchemaName,
                        hop.TableName,
                        hop.ForeignKeyColumn,
                        tableInfo.OwnershipChainToUser[hopIdx - 1].PrincipalKeyColumn,
                        currentKey,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(nextKey))
                {
                    return null;
                }

                currentKey = nextKey;
            }

            return currentKey;
        }

        return null;
    }

    private static object CoercePrimaryKeyParameterForModel(
        IModel model,
        TableUserOwnershipInfo tableInfo,
        string pkCol,
        string rawValue)
    {
        foreach (IEntityType entity in model.GetEntityTypes())
        {
            string? entityTable = entity.GetTableName();
            if (string.IsNullOrWhiteSpace(entityTable)
                || !string.Equals(NormalizeIdentifier(entityTable), tableInfo.NormalizedTableName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            StoreObjectIdentifier storeId = StoreObjectIdentifier.Table(entityTable, entity.GetSchema());
            IKey? pk = entity.FindPrimaryKey();
            if (pk is null || pk.Properties.Count != 1)
            {
                continue;
            }

            IProperty prop = pk.Properties[0];
            string colName = prop.GetColumnName(storeId) ?? prop.Name;
            if (!string.Equals(NormalizeIdentifier(colName), NormalizeIdentifier(pkCol), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Type underlying = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
            if (underlying == typeof(int) && int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i32))
            {
                return i32;
            }

            if (underlying == typeof(long) && long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i64))
            {
                return i64;
            }

            if (underlying == typeof(Guid) && Guid.TryParse(rawValue, out Guid guid))
            {
                return guid;
            }

            break;
        }

        return rawValue;
    }

    private sealed record ConstantColumnPredicate(
        string ColumnName,
        ConstantPredicateKind Kind,
        IReadOnlyList<string> ConstantValues);

    private enum ConstantPredicateKind
    {
        Equals,
        NotEquals,
        IsNull,
        IsNotNull,
        BareTruthy,
        NegatedFalsy,
        InList
    }

    private static string? ExtractEffectiveWhereClause(string sql)
    {
        string? topLevel = ExtractTopLevelWhereClause(sql);
        if (!string.IsNullOrWhiteSpace(topLevel))
        {
            return topLevel;
        }

        // Handle EF Core AsSplitQuery() derived-table drivers such as:
        // SELECT a0.* FROM (SELECT a.Id FROM AspNetUsers AS a WHERE a.Id = @__userId_0 LIMIT 1) AS t
        // INNER JOIN AppUserAuthKey AS a0 ON t.Id = a0.AppUserId
        // Only unwrap when the outer query has no top-level UNION / RIGHT JOIN / FULL JOIN / CROSS JOIN.
        string current = UnwrapSelectExistsSubquery(sql);
        for (int unwrapDepth = 0; unwrapDepth < 3; unwrapDepth++)
        {
            if (HasUnsafeOuterJoinOrUnion(current))
            {
                return null;
            }

            string? innerDerived = TryExtractPrimaryDerivedFromSubquery(current);
            if (string.IsNullOrWhiteSpace(innerDerived))
            {
                return null;
            }

            string? innerWhere = ExtractTopLevelWhereClause(innerDerived);
            if (!string.IsNullOrWhiteSpace(innerWhere))
            {
                return innerWhere;
            }

            current = innerDerived;
        }

        return null;
    }

    private static bool HasUnsafeOuterJoinOrUnion(string sql)
    {
        int depth = 0;
        int i = 0;
        while (i < sql.Length)
        {
            if (TrySkipSqlLiteralOrComment(sql, ref i))
            {
                continue;
            }

            char ch = sql[i];
            if (ch == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (ch == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }

                i++;
                continue;
            }

            if (depth == 0
                && (IsSqlKeywordAt(sql, i, "UNION")
                    || IsSqlKeywordAt(sql, i, "RIGHT")
                    || IsSqlKeywordAt(sql, i, "FULL")
                    || IsSqlKeywordAt(sql, i, "CROSS")))
            {
                return true;
            }

            i++;
        }

        return false;
    }

    private static string? TryExtractPrimaryDerivedFromSubquery(string sql)
    {
        int len = sql.Length;
        int depth = 0;
        int i = 0;

        while (i < len)
        {
            if (TrySkipSqlLiteralOrComment(sql, ref i))
            {
                continue;
            }

            char ch = sql[i];
            if (ch == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (ch == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }

                i++;
                continue;
            }

            if (depth == 0 && IsSqlKeywordAt(sql, i, "FROM"))
            {
                int j = i + 4;
                while (j < len && char.IsWhiteSpace(sql[j]))
                {
                    j++;
                }

                if (j >= len || sql[j] != '(')
                {
                    return null;
                }

                int openParen = j;
                int subDepth = 1;
                int k = openParen + 1;
                while (k < len && subDepth > 0)
                {
                    if (TrySkipSqlLiteralOrComment(sql, ref k))
                    {
                        continue;
                    }

                    if (sql[k] == '(')
                    {
                        subDepth++;
                    }
                    else if (sql[k] == ')')
                    {
                        subDepth--;
                        if (subDepth == 0)
                        {
                            string inner = sql[(openParen + 1)..k].Trim();
                            return inner.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) ? inner : null;
                        }
                    }

                    k++;
                }

                return null;
            }

            i++;
        }

        return null;
    }

    private static string? ExtractTopLevelWhereClause(string sql)
    {
        sql = UnwrapSelectExistsSubquery(sql);
        int len = sql.Length;
        int depth = 0;
        int whereEndIndex = -1;
        int i = 0;

        while (i < len)
        {
            if (TrySkipSqlLiteralOrComment(sql, ref i))
            {
                continue;
            }

            char ch = sql[i];
            if (ch == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (ch == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }

                i++;
                continue;
            }

            if (depth == 0 && IsSqlKeywordAt(sql, i, "WHERE"))
            {
                whereEndIndex = i + 5;
                i = whereEndIndex;
                break;
            }

            i++;
        }

        if (whereEndIndex < 0)
        {
            return null;
        }

        int clauseEnd = len;
        while (i < len)
        {
            if (TrySkipSqlLiteralOrComment(sql, ref i))
            {
                continue;
            }

            char ch = sql[i];
            if (ch == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (ch == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }

                i++;
                continue;
            }

            if (depth == 0)
            {
                if (ch == ';'
                    || IsSqlKeywordAt(sql, i, "ORDER")
                    || IsSqlKeywordAt(sql, i, "GROUP")
                    || IsSqlKeywordAt(sql, i, "HAVING")
                    || IsSqlKeywordAt(sql, i, "LIMIT")
                    || IsSqlKeywordAt(sql, i, "OFFSET")
                    || IsSqlKeywordAt(sql, i, "FETCH")
                    || IsSqlKeywordAt(sql, i, "UNION")
                    || IsSqlKeywordAt(sql, i, "INTERSECT")
                    || IsSqlKeywordAt(sql, i, "EXCEPT"))
                {
                    clauseEnd = i;
                    break;
                }
            }

            i++;
        }

        return sql[whereEndIndex..clauseEnd].Trim();
    }

    private static string UnwrapSelectExistsSubquery(string sql)
    {
        // EF Core translates .AnyAsync(...) to `SELECT EXISTS (SELECT 1 FROM ... WHERE ...)` (SQLite/PostgreSQL)
        // or `SELECT CASE WHEN EXISTS (SELECT 1 FROM ... WHERE ...) THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END` (SQL Server).
        Match m = Regex.Match(sql, @"^\s*SELECT\s+(?:CASE\s+WHEN\s+)?EXISTS\s*\(", RegexOptions.IgnoreCase);
        if (!m.Success)
        {
            return sql;
        }

        int openParen = m.Index + m.Length - 1;
        int depth = 1;
        int i = openParen + 1;
        while (i < sql.Length && depth > 0)
        {
            if (TrySkipSqlLiteralOrComment(sql, ref i))
            {
                continue;
            }

            if (sql[i] == '(')
            {
                depth++;
            }
            else if (sql[i] == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return sql[(openParen + 1)..i];
                }
            }

            i++;
        }

        return sql;
    }

    private static string StripOuterParentheses(string expr)
    {
        string current = expr.Trim();
        while (current.Length >= 2 && current[0] == '(' && current[^1] == ')')
        {
            int depth = 0;
            bool wrapsWhole = true;
            int i = 0;
            while (i < current.Length)
            {
                if (TrySkipSqlLiteralOrComment(current, ref i))
                {
                    continue;
                }

                char ch = current[i];
                if (ch == '(')
                {
                    depth++;
                }
                else if (ch == ')')
                {
                    depth--;
                    if (depth == 0 && i < current.Length - 1)
                    {
                        wrapsWhole = false;
                        break;
                    }
                }

                i++;
            }

            if (!wrapsWhole || depth != 0)
            {
                break;
            }

            current = current[1..^1].Trim();
        }

        return current;
    }

    private static List<string> SplitTopLevelBooleanOperator(string expr, string opKeyword)
    {
        List<string> parts = [];
        int len = expr.Length;
        int depth = 0;
        int partStart = 0;
        int i = 0;

        while (i < len)
        {
            if (TrySkipSqlLiteralOrComment(expr, ref i))
            {
                continue;
            }

            char ch = expr[i];
            if (ch == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (ch == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }

                i++;
                continue;
            }

            if (depth == 0 && IsSqlKeywordAt(expr, i, opKeyword))
            {
                string slice = expr[partStart..i].Trim();
                if (!string.IsNullOrEmpty(slice))
                {
                    parts.Add(slice);
                }

                i += opKeyword.Length;
                partStart = i;
                continue;
            }

            i++;
        }

        string tail = expr[partStart..].Trim();
        if (!string.IsNullOrEmpty(tail))
        {
            parts.Add(tail);
        }

        return parts;
    }

    private static bool TrySkipSqlLiteralOrComment(string sql, ref int i)
    {
        int len = sql.Length;
        char ch = sql[i];

        if (ch == '\'')
        {
            i++;
            while (i < len)
            {
                if (sql[i] == '\'')
                {
                    if (i + 1 < len && sql[i + 1] == '\'')
                    {
                        i += 2;
                        continue;
                    }

                    i++;
                    break;
                }

                i++;
            }

            return true;
        }

        if (ch == '"')
        {
            i++;
            while (i < len)
            {
                if (sql[i] == '"')
                {
                    if (i + 1 < len && sql[i + 1] == '"')
                    {
                        i += 2;
                        continue;
                    }

                    i++;
                    break;
                }

                i++;
            }

            return true;
        }

        if (ch == '[')
        {
            i++;
            while (i < len && sql[i] != ']')
            {
                i++;
            }

            if (i < len)
            {
                i++;
            }

            return true;
        }

        if (ch == '`')
        {
            i++;
            while (i < len && sql[i] != '`')
            {
                i++;
            }

            if (i < len)
            {
                i++;
            }

            return true;
        }

        if (ch == '-' && i + 1 < len && sql[i + 1] == '-')
        {
            i += 2;
            while (i < len && sql[i] != '\n')
            {
                i++;
            }

            return true;
        }

        if (ch == '/' && i + 1 < len && sql[i + 1] == '*')
        {
            i += 2;
            while (i + 1 < len && !(sql[i] == '*' && sql[i + 1] == '/'))
            {
                i++;
            }

            i = Math.Min(len, i + 2);
            return true;
        }

        return false;
    }

    private static bool IsSqlKeywordAt(string sql, int index, string keyword)
    {
        int kwLen = keyword.Length;
        if (index + kwLen > sql.Length)
        {
            return false;
        }

        if (index > 0 && IsSqlIdentifierChar(sql[index - 1]))
        {
            return false;
        }

        if (index + kwLen < sql.Length && IsSqlIdentifierChar(sql[index + kwLen]))
        {
            return false;
        }

        return string.Compare(sql, index, keyword, 0, kwLen, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static bool IsSqlIdentifierChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';

    private static bool IsDirectOwnerFkEqualityBranch(string rawBranch, IReadOnlyList<string> directUserFkColumns)
    {
        string branch = StripOuterParentheses(rawBranch);
        // Must be a single comparison containing '=' without top-level AND/OR.
        if (SplitTopLevelBooleanOperator(branch, "AND").Count > 1
            || SplitTopLevelBooleanOperator(branch, "OR").Count > 1)
        {
            return false;
        }

        int eqIndex = FindTopLevelComparisonOperator(branch, out string op);
        if (eqIndex < 0 || op != "=")
        {
            return false;
        }

        string lhs = branch[..eqIndex].Trim();
        string rhs = branch[(eqIndex + op.Length)..].Trim();

        if (TryExtractSimpleColumnName(lhs, out string? leftCol)
            && directUserFkColumns.Any(fk => string.Equals(NormalizeIdentifier(fk), leftCol, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (TryExtractSimpleColumnName(rhs, out string? rightCol)
            && directUserFkColumns.Any(fk => string.Equals(NormalizeIdentifier(fk), rightCol, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static bool TryParseConstantColumnPredicate(
        string rawBranch,
        TableUserOwnershipInfo tableInfo,
        out ConstantColumnPredicate? predicate)
    {
        predicate = null;
        string branch = StripOuterParentheses(rawBranch);
        if (string.IsNullOrWhiteSpace(branch))
        {
            return false;
        }

        // Never allow subqueries, compound boolean expressions, or SQL parameters (@p, :p, $1, ?).
        if (SplitTopLevelBooleanOperator(branch, "AND").Count > 1
            || SplitTopLevelBooleanOperator(branch, "OR").Count > 1)
        {
            return false;
        }

        string withoutStringLiterals = StripSingleQuotedStringsForParamCheck(branch);
        if (SqlParameterTokenRegex.IsMatch(withoutStringLiterals))
        {
            return false;
        }

        // Form 1: <col> IS NOT NULL / <col> IS NULL
        Match isNullMatch = Regex.Match(
            branch,
            @"^(?<col>(?:(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[A-Za-z_][A-Za-z0-9_]*)\.)?(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[A-Za-z_][A-Za-z0-9_]*))\s+IS\s+(?<not>NOT\s+)?NULL$",
            RegexOptions.IgnoreCase);
        if (isNullMatch.Success)
        {
            string col = NormalizeIdentifier(isNullMatch.Groups["col"].Value);
            if (!IsEligibleSharedVisibilityColumn(col, tableInfo))
            {
                return false;
            }

            predicate = new ConstantColumnPredicate(
                col,
                isNullMatch.Groups["not"].Success ? ConstantPredicateKind.IsNotNull : ConstantPredicateKind.IsNull,
                []);
            return true;
        }

        // Form 2: <col> IN (<const>, ...)
        Match inMatch = Regex.Match(
            branch,
            @"^(?<col>(?:(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[A-Za-z_][A-Za-z0-9_]*)\.)?(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[A-Za-z_][A-Za-z0-9_]*))\s+IN\s*\((?<list>[^()]+)\)$",
            RegexOptions.IgnoreCase);
        if (inMatch.Success)
        {
            string col = NormalizeIdentifier(inMatch.Groups["col"].Value);
            if (!IsEligibleSharedVisibilityColumn(col, tableInfo))
            {
                return false;
            }

            List<string> constants = [];
            foreach (string rawItem in SplitTopLevelCsv(inMatch.Groups["list"].Value))
            {
                if (!TryParseSqlConstantLiteral(rawItem, out string? lit) || lit is null)
                {
                    return false;
                }

                constants.Add(lit);
            }

            if (constants.Count == 0)
            {
                return false;
            }

            predicate = new ConstantColumnPredicate(col, ConstantPredicateKind.InList, constants);
            return true;
        }

        // Form 3: <col> = <const>, <const> = <col>, <col> <> <const>, <col> != <const>
        int opIndex = FindTopLevelComparisonOperator(branch, out string op);
        if (opIndex >= 0 && (op == "=" || op == "<>" || op == "!="))
        {
            string lhs = StripOuterParentheses(branch[..opIndex]);
            string rhs = StripOuterParentheses(branch[(opIndex + op.Length)..]);
            ConstantPredicateKind kind = op == "=" ? ConstantPredicateKind.Equals : ConstantPredicateKind.NotEquals;

            if (TryExtractSimpleColumnName(lhs, out string? colL) && colL is not null
                && TryParseSqlConstantLiteral(rhs, out string? litR) && litR is not null)
            {
                if (!IsEligibleSharedVisibilityColumn(colL, tableInfo))
                {
                    return false;
                }

                predicate = new ConstantColumnPredicate(colL, kind, [litR]);
                return true;
            }

            if (TryParseSqlConstantLiteral(lhs, out string? litL) && litL is not null
                && TryExtractSimpleColumnName(rhs, out string? colR) && colR is not null)
            {
                if (!IsEligibleSharedVisibilityColumn(colR, tableInfo))
                {
                    return false;
                }

                predicate = new ConstantColumnPredicate(colR, kind, [litL]);
                return true;
            }

            return false;
        }

        // Form 4: NOT <col> (bare negated boolean column)
        if (branch.StartsWith("NOT", StringComparison.OrdinalIgnoreCase)
            && branch.Length > 3
            && (char.IsWhiteSpace(branch[3]) || branch[3] == '('))
        {
            string inner = StripOuterParentheses(branch[3..]);
            if (TryExtractSimpleColumnName(inner, out string? negatedCol) && negatedCol is not null
                && IsEligibleSharedVisibilityColumn(negatedCol, tableInfo))
            {
                predicate = new ConstantColumnPredicate(negatedCol, ConstantPredicateKind.NegatedFalsy, ["0"]);
                return true;
            }

            return false;
        }

        // Form 5: bare boolean column (e.g. EF Core SQLite/Postgres `OR "c"."IsGlobal"`)
        if (TryExtractSimpleColumnName(branch, out string? bareCol) && bareCol is not null
            && IsEligibleSharedVisibilityColumn(bareCol, tableInfo))
        {
            predicate = new ConstantColumnPredicate(bareCol, ConstantPredicateKind.BareTruthy, ["1"]);
            return true;
        }

        return false;
    }

    private static bool IsEligibleSharedVisibilityColumn(string normalizedCol, TableUserOwnershipInfo tableInfo)
    {
        if (string.IsNullOrWhiteSpace(normalizedCol))
        {
            return false;
        }

        if (tableInfo.PrimaryKeyColumns.Any(pk => string.Equals(NormalizeIdentifier(pk), normalizedCol, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (tableInfo.DirectUserFkColumns.Any(fk => string.Equals(NormalizeIdentifier(fk), normalizedCol, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return true;
    }

    private static bool DoesRowSnapshotSatisfyConstantPredicate(
        FlowEntityRowSnapshot row,
        ConstantColumnPredicate predicate)
    {
        bool foundCol = false;
        string? rawVal = null;
        foreach (KeyValuePair<string, string?> kvp in row.ColumnValues)
        {
            if (string.Equals(NormalizeIdentifier(kvp.Key), predicate.ColumnName, StringComparison.OrdinalIgnoreCase))
            {
                foundCol = true;
                rawVal = kvp.Value;
                break;
            }
        }

        if (!foundCol)
        {
            return false;
        }

        string? trimmed = rawVal?.Trim();
        return predicate.Kind switch
        {
            ConstantPredicateKind.IsNull => string.IsNullOrEmpty(trimmed),
            ConstantPredicateKind.IsNotNull => !string.IsNullOrEmpty(trimmed),
            ConstantPredicateKind.BareTruthy => IsTruthyColumnValue(trimmed),
            ConstantPredicateKind.NegatedFalsy => IsFalsyColumnValue(trimmed),
            ConstantPredicateKind.Equals => predicate.ConstantValues.Count > 0 && ConstantValueEquals(trimmed, predicate.ConstantValues[0]),
            ConstantPredicateKind.NotEquals => !string.IsNullOrEmpty(trimmed)
                && predicate.ConstantValues.Count > 0
                && !ConstantValueEquals(trimmed, predicate.ConstantValues[0]),
            ConstantPredicateKind.InList => predicate.ConstantValues.Any(c => ConstantValueEquals(trimmed, c)),
            _ => false
        };
    }

    private static bool IsTruthyColumnValue(string? val)
        => string.Equals(val, "1", StringComparison.OrdinalIgnoreCase)
           || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);

    private static bool IsFalsyColumnValue(string? val)
        => string.Equals(val, "0", StringComparison.OrdinalIgnoreCase)
           || string.Equals(val, "false", StringComparison.OrdinalIgnoreCase);

    private static bool ConstantValueEquals(string? rowVal, string constantLiteral)
    {
        if (string.IsNullOrEmpty(rowVal))
        {
            return false;
        }

        if (string.Equals(rowVal, constantLiteral, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if ((IsTruthyColumnValue(rowVal) && IsTruthyColumnValue(constantLiteral))
            || (IsFalsyColumnValue(rowVal) && IsFalsyColumnValue(constantLiteral)))
        {
            return true;
        }

        if (decimal.TryParse(rowVal, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal dRow)
            && decimal.TryParse(constantLiteral, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal dConst))
        {
            return dRow == dConst;
        }

        return false;
    }

    private static string StripSingleQuotedStringsForParamCheck(string sql)
    {
        StringBuilder sb = new(sql.Length);
        int i = 0;
        while (i < sql.Length)
        {
            if (sql[i] == '\'')
            {
                sb.Append("''");
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '\'')
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }
            }
            else
            {
                sb.Append(sql[i]);
                i++;
            }
        }

        return sb.ToString();
    }

    private static int FindTopLevelComparisonOperator(string expr, out string op)
    {
        op = string.Empty;
        int depth = 0;
        int i = 0;
        while (i < expr.Length)
        {
            if (TrySkipSqlLiteralOrComment(expr, ref i))
            {
                continue;
            }

            char ch = expr[i];
            if (ch == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (ch == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }

                i++;
                continue;
            }

            if (depth == 0)
            {
                if (i + 1 < expr.Length)
                {
                    string two = expr.Substring(i, 2);
                    if (two is "<>" or "!=" or "<=" or ">=")
                    {
                        op = two;
                        return i;
                    }
                }

                if (ch == '=')
                {
                    op = "=";
                    return i;
                }
            }

            i++;
        }

        return -1;
    }

    private static bool TryExtractSimpleColumnName(string expr, out string? normalizedCol)
    {
        normalizedCol = null;
        string trimmed = expr.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        // Reject SQL boolean keywords so TRUE/FALSE are never mistaken for column names.
        if (string.Equals(trimmed, "TRUE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "FALSE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "NULL", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Match m = Regex.Match(
            trimmed,
            @"^(?:(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[A-Za-z_][A-Za-z0-9_]*)\.)?(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[A-Za-z_][A-Za-z0-9_]*)$");
        if (!m.Success)
        {
            return false;
        }

        normalizedCol = NormalizeIdentifier(trimmed);
        return !string.IsNullOrWhiteSpace(normalizedCol);
    }

    private static bool TryParseSqlConstantLiteral(string expr, out string? literal)
    {
        literal = null;
        string trimmed = expr.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        if (string.Equals(trimmed, "TRUE", StringComparison.OrdinalIgnoreCase))
        {
            literal = "1";
            return true;
        }

        if (string.Equals(trimmed, "FALSE", StringComparison.OrdinalIgnoreCase))
        {
            literal = "0";
            return true;
        }

        if (decimal.TryParse(trimmed, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _))
        {
            literal = trimmed;
            return true;
        }

        // Single-quoted string literal (including N'...' for SQL Server)
        if ((trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\'')
            || (trimmed.Length >= 3 && (trimmed[0] == 'N' || trimmed[0] == 'n') && trimmed[1] == '\'' && trimmed[^1] == '\''))
        {
            int start = trimmed[0] == '\'' ? 1 : 2;
            string inner = trimmed[start..^1];
            // Verify there are no unescaped interior quotes (which would indicate multiple tokens)
            for (int i = 0; i < inner.Length; i++)
            {
                if (inner[i] == '\'')
                {
                    if (i + 1 < inner.Length && inner[i + 1] == '\'')
                    {
                        i++;
                        continue;
                    }

                    return false;
                }
            }

            literal = inner.Replace("''", "'", StringComparison.Ordinal);
            return true;
        }

        return false;
    }

    private static List<string> SplitTopLevelCsv(string listExpr)
    {
        List<string> items = [];
        int start = 0;
        int i = 0;
        while (i < listExpr.Length)
        {
            if (TrySkipSqlLiteralOrComment(listExpr, ref i))
            {
                continue;
            }

            if (listExpr[i] == ',')
            {
                items.Add(listExpr[start..i].Trim());
                start = i + 1;
            }

            i++;
        }

        items.Add(listExpr[start..].Trim());
        return items;
    }

    private async Task<ClassifiedWriteStatementOwnership> ClassifySingleWriteStatementAsync(
        IServiceProvider? services,
        SqlStatementEvidenceRecord stmt,
        IReadOnlySet<string>? callerIdentityTokens,
        PreProbeOwnershipSnapshot? preSnapshot,
        CancellationToken cancellationToken)
    {
        TableUserOwnershipInfo? tableInfo = GetTableOwnership(stmt.TableName);
        if (tableInfo is null)
        {
            return new ClassifiedWriteStatementOwnership(
                stmt,
                WriteStatementOwnershipClassification.Unknown,
                ResolvedOwnerUserId: null,
                Reason: $"UnmappedTable:{stmt.TableName}");
        }

        if (tableInfo.IsRbacTable)
        {
            return new ClassifiedWriteStatementOwnership(
                stmt,
                WriteStatementOwnershipClassification.RbacOrPrivilegeEscalation,
                ResolvedOwnerUserId: null,
                Reason: $"RbacTableWrite:{tableInfo.TableName}");
        }

        if (tableInfo.IsUnownedInModel)
        {
            return new ClassifiedWriteStatementOwnership(
                stmt,
                WriteStatementOwnershipClassification.UnownedOrSystemTable,
                ResolvedOwnerUserId: null,
                Reason: $"UnownedTableWrite:{tableInfo.TableName}");
        }

        bool hasCallerTokens = callerIdentityTokens is { Count: > 0 };
        if (!hasCallerTokens)
        {
            return new ClassifiedWriteStatementOwnership(
                stmt,
                WriteStatementOwnershipClassification.Unknown,
                ResolvedOwnerUserId: null,
                Reason: $"NoCallerIdentityTokens:{tableInfo.TableName}");
        }

        // Case 1: Hop 0 — User/principal table itself.
        if (tableInfo.IsUserTable)
        {
            // INSERT or DELETE on the user table by an unprivileged caller is never benign self-service.
            if (!string.Equals(stmt.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase))
            {
                return new ClassifiedWriteStatementOwnership(
                    stmt,
                    WriteStatementOwnershipClassification.RbacOrPrivilegeEscalation,
                    ResolvedOwnerUserId: null,
                    Reason: $"UserTable{stmt.Operation}:{tableInfo.TableName}");
            }

            string? targetUserPk = ExtractWhereColumnValue(stmt, tableInfo.PrimaryKeyColumns);
            if (string.IsNullOrWhiteSpace(targetUserPk))
            {
                return new ClassifiedWriteStatementOwnership(
                    stmt,
                    WriteStatementOwnershipClassification.Unknown,
                    ResolvedOwnerUserId: null,
                    Reason: $"UserTableUpdateWithoutPk:{tableInfo.TableName}");
            }

            if (callerIdentityTokens is null || !callerIdentityTokens.Contains(targetUserPk))
            {
                return new ClassifiedWriteStatementOwnership(
                    stmt,
                    WriteStatementOwnershipClassification.OtherUserOwnedRow,
                    ResolvedOwnerUserId: targetUserPk,
                    Reason: $"OtherUserTableUpdate:{tableInfo.TableName}(TargetPk={targetUserPk})");
            }

            // Caller updated their OWN user row: confirm no privilege/role/admin/lockout column actually changed!
            bool privilegeColumnChanged = await DidAnyUserPrivilegeColumnChangeAsync(
                    services,
                    tableInfo,
                    targetUserPk,
                    stmt,
                    preSnapshot,
                    cancellationToken)
                .ConfigureAwait(false);

            if (privilegeColumnChanged)
            {
                return new ClassifiedWriteStatementOwnership(
                    stmt,
                    WriteStatementOwnershipClassification.RbacOrPrivilegeEscalation,
                    ResolvedOwnerUserId: targetUserPk,
                    Reason: $"SelfPrivilegeColumnMutated:{tableInfo.TableName}(Pk={targetUserPk})");
            }

            return new ClassifiedWriteStatementOwnership(
                stmt,
                WriteStatementOwnershipClassification.CallerOwnSelfService,
                ResolvedOwnerUserId: targetUserPk,
                Reason: $"CallerOwnUserRowNonPrivilegeUpdate:{tableInfo.TableName}(Pk={targetUserPk})");
        }

        // Case 2: Hop 1..4 — User-owned domain table.
        if (string.Equals(stmt.Operation, "INSERT", StringComparison.OrdinalIgnoreCase))
        {
            if (tableInfo.UserOwnershipHopCount == 1 && tableInfo.DirectUserFkColumns.Count > 0)
            {
                string? insertedOwner = TryExtractInsertedColumnValue(stmt, tableInfo.DirectUserFkColumns);
                if (!string.IsNullOrWhiteSpace(insertedOwner))
                {
                    if (callerIdentityTokens is not null && callerIdentityTokens.Contains(insertedOwner))
                    {
                        return new ClassifiedWriteStatementOwnership(
                            stmt,
                            WriteStatementOwnershipClassification.CallerOwnSelfService,
                            ResolvedOwnerUserId: insertedOwner,
                            Reason: $"CallerOwnInsert:{tableInfo.TableName}.{tableInfo.DirectUserFkColumns[0]}={insertedOwner}");
                    }

                    return new ClassifiedWriteStatementOwnership(
                        stmt,
                        WriteStatementOwnershipClassification.OtherUserOwnedRow,
                        ResolvedOwnerUserId: insertedOwner,
                        Reason: $"OtherUserInsert:{tableInfo.TableName}.{tableInfo.DirectUserFkColumns[0]}={insertedOwner}");
                }
            }
            else if (tableInfo.UserOwnershipHopCount >= 2 && tableInfo.OwnershipChainToUser.Count > 0)
            {
                EntityOwnershipFkHop firstHop = tableInfo.OwnershipChainToUser[0];
                string? insertedParentFk = TryExtractInsertedColumnValue(stmt, [firstHop.ForeignKeyColumn]);
                if (!string.IsNullOrWhiteSpace(insertedParentFk))
                {
                    EntityRowOwnerResolution parentOwner = await ResolveRowOwnerFromDatabaseAsync(
                            services,
                            firstHop.PrincipalTableName,
                            insertedParentFk,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (parentOwner.Kind == EntityRowOwnerKind.UserOwned && !string.IsNullOrWhiteSpace(parentOwner.OwnerUserId))
                    {
                        if (callerIdentityTokens is not null && callerIdentityTokens.Contains(parentOwner.OwnerUserId))
                        {
                            return new ClassifiedWriteStatementOwnership(
                                stmt,
                                WriteStatementOwnershipClassification.CallerOwnSelfService,
                                ResolvedOwnerUserId: parentOwner.OwnerUserId,
                                Reason: $"CallerOwnMultiHopInsert:{tableInfo.TableName}->{parentOwner.ResolutionPath}");
                        }

                        return new ClassifiedWriteStatementOwnership(
                            stmt,
                            WriteStatementOwnershipClassification.OtherUserOwnedRow,
                            ResolvedOwnerUserId: parentOwner.OwnerUserId,
                            Reason: $"OtherUserMultiHopInsert:{tableInfo.TableName}->{parentOwner.ResolutionPath}");
                    }
                }
            }

            return new ClassifiedWriteStatementOwnership(
                stmt,
                WriteStatementOwnershipClassification.Unknown,
                ResolvedOwnerUserId: null,
                Reason: $"UnresolvedUserOwnedInsert:{tableInfo.TableName}");
        }

        // UPDATE / DELETE / MERGE on a hop 1..4 user-owned table:
        // (a) Check if WHERE directly binds the owner FK column.
        if (tableInfo.UserOwnershipHopCount == 1 && tableInfo.DirectUserFkColumns.Count > 0)
        {
            string? whereOwner = ExtractWhereColumnValue(stmt, tableInfo.DirectUserFkColumns);
            if (!string.IsNullOrWhiteSpace(whereOwner))
            {
                return callerIdentityTokens is not null && callerIdentityTokens.Contains(whereOwner)
                    ? new ClassifiedWriteStatementOwnership(
                        stmt,
                        WriteStatementOwnershipClassification.CallerOwnSelfService,
                        ResolvedOwnerUserId: whereOwner,
                        Reason: $"CallerOwnWhereFk:{tableInfo.TableName}={whereOwner}")
                    : new ClassifiedWriteStatementOwnership(
                        stmt,
                        WriteStatementOwnershipClassification.OtherUserOwnedRow,
                        ResolvedOwnerUserId: whereOwner,
                        Reason: $"OtherUserWhereFk:{tableInfo.TableName}={whereOwner}");
            }
        }

        // (b) Resolve via target PK from WHERE clause -> pre-probe snapshot (essential for DELETE!) -> live DB FK walk.
        string? targetPk = ExtractWhereColumnValue(stmt, tableInfo.PrimaryKeyColumns);
        if (!string.IsNullOrWhiteSpace(targetPk))
        {
            if (preSnapshot is not null
                && preSnapshot.TryGetRowOwner(tableInfo.NormalizedTableName, targetPk, out string preOwner))
            {
                return callerIdentityTokens is not null && callerIdentityTokens.Contains(preOwner)
                    ? new ClassifiedWriteStatementOwnership(
                        stmt,
                        WriteStatementOwnershipClassification.CallerOwnSelfService,
                        ResolvedOwnerUserId: preOwner,
                        Reason: $"CallerOwnPreSnapshot:{tableInfo.TableName}(Pk={targetPk},Owner={preOwner})")
                    : new ClassifiedWriteStatementOwnership(
                        stmt,
                        WriteStatementOwnershipClassification.OtherUserOwnedRow,
                        ResolvedOwnerUserId: preOwner,
                        Reason: $"OtherUserPreSnapshot:{tableInfo.TableName}(Pk={targetPk},Owner={preOwner})");
            }

            EntityRowOwnerResolution liveOwner = await ResolveRowOwnerFromDatabaseAsync(
                    services,
                    tableInfo.TableName,
                    targetPk,
                    cancellationToken)
                .ConfigureAwait(false);
            if (liveOwner.Kind == EntityRowOwnerKind.UserOwned && !string.IsNullOrWhiteSpace(liveOwner.OwnerUserId))
            {
                return callerIdentityTokens is not null && callerIdentityTokens.Contains(liveOwner.OwnerUserId)
                    ? new ClassifiedWriteStatementOwnership(
                        stmt,
                        WriteStatementOwnershipClassification.CallerOwnSelfService,
                        ResolvedOwnerUserId: liveOwner.OwnerUserId,
                        Reason: $"CallerOwnLiveDb:{tableInfo.TableName}(Pk={targetPk},Owner={liveOwner.OwnerUserId})")
                    : new ClassifiedWriteStatementOwnership(
                        stmt,
                        WriteStatementOwnershipClassification.OtherUserOwnedRow,
                        ResolvedOwnerUserId: liveOwner.OwnerUserId,
                        Reason: $"OtherUserLiveDb:{tableInfo.TableName}(Pk={targetPk},Owner={liveOwner.OwnerUserId})");
            }
        }

        return new ClassifiedWriteStatementOwnership(
            stmt,
            WriteStatementOwnershipClassification.Unknown,
            ResolvedOwnerUserId: null,
            Reason: $"UnresolvedUserOwned{stmt.Operation}:{tableInfo.TableName}");
    }

    private static async Task<bool> DidAnyUserPrivilegeColumnChangeAsync(
        IServiceProvider? services,
        TableUserOwnershipInfo userTable,
        string targetUserPk,
        SqlStatementEvidenceRecord stmt,
        PreProbeOwnershipSnapshot? preSnapshot,
        CancellationToken cancellationToken)
    {
        if (userTable.PrivilegeColumnNames.Count == 0)
        {
            return false;
        }

        // If the UPDATE statement didn't even include any privilege column in SET, nothing changed.
        if (stmt.MutatedColumns is { Count: > 0 })
        {
            bool anyPrivilegeColInSet = stmt.MutatedColumns.Any(mc =>
                userTable.PrivilegeColumnNames.Any(pc =>
                    string.Equals(NormalizeIdentifier(mc), NormalizeIdentifier(pc), StringComparison.OrdinalIgnoreCase)));
            if (!anyPrivilegeColInSet)
            {
                return false;
            }
        }

        // EF Core DbContext.Update(user) often emits all columns in SET even when only LastActive changed.
        // Compare actual live DB values against the pre-probe user row snapshot so unchanged columns do not false-positive!
        if (services is null
            || preSnapshot is null
            || !preSnapshot.TryGetUserRowBefore(userTable.NormalizedTableName, targetUserPk, out Dictionary<string, object?>? beforeRow)
            || beforeRow is null)
        {
            // Without a pre-probe row snapshot, fail closed if a privilege column was explicitly mutated.
            return stmt.MutatedColumns is { Count: > 0 }
                && stmt.MutatedColumns.Any(mc =>
                    userTable.PrivilegeColumnNames.Any(pc =>
                        string.Equals(NormalizeIdentifier(mc), NormalizeIdentifier(pc), StringComparison.OrdinalIgnoreCase)));
        }

        IServiceScopeFactory? scopeFactory = services.GetService<IServiceScopeFactory>();
        if (scopeFactory is null || userTable.PrimaryKeyColumns.Count != 1)
        {
            return false;
        }

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            if (scope.ServiceProvider.GetService(userTable.DbContextType) is not DbContext dbContext)
            {
                return false;
            }

            DbConnection conn = dbContext.Database.GetDbConnection();
            bool openedHere = conn.State != ConnectionState.Open;
            if (openedHere)
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                SqlDialect dialect = DetectDialect(conn);
                string qualified = FormatQualifiedTable(userTable.SchemaName, userTable.TableName, dialect);
                string pkCol = userTable.PrimaryKeyColumns[0];

                using DbCommand cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT * FROM {qualified} WHERE {QuoteIdent(pkCol, dialect)} = @pk";
                AddParameter(cmd, "@pk", targetUserPk);

                using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }

                foreach (string privCol in userTable.PrivilegeColumnNames)
                {
                    int ordinal = -1;
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        if (string.Equals(reader.GetName(i), privCol, StringComparison.OrdinalIgnoreCase))
                        {
                            ordinal = i;
                            break;
                        }
                    }

                    if (ordinal < 0)
                    {
                        continue;
                    }

                    object? afterVal = await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false)
                        ? null
                        : reader.GetValue(ordinal);
                    beforeRow.TryGetValue(privCol, out object? beforeVal);
                    if (!AreDbValuesEqual(beforeVal, afterVal))
                    {
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                if (openedHere && conn.State == ConnectionState.Open)
                {
                    await conn.CloseAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[SecurityEntityOwnershipResolver] Could not compare pre/post user privilege columns on '{Table}': {Message}",
                userTable.TableName,
                ex.Message);
            return true;
        }
    }

    private static string? ExtractWhereColumnValue(
        SqlStatementEvidenceRecord stmt,
        IReadOnlyList<string> targetColumns)
    {
        if (stmt.WherePredicates.Count == 0 || targetColumns.Count == 0)
        {
            return null;
        }

        foreach (SqlWherePredicateTerm term in stmt.WherePredicates)
        {
            if (term.IsEmptyOrNull || string.IsNullOrWhiteSpace(term.Value))
            {
                continue;
            }

            string normCol = NormalizeIdentifier(term.ColumnName);
            foreach (string target in targetColumns)
            {
                if (string.Equals(normCol, NormalizeIdentifier(target), StringComparison.OrdinalIgnoreCase))
                {
                    return term.Value.Trim();
                }
            }
        }

        return null;
    }

    private static string? TryExtractInsertedColumnValue(
        SqlStatementEvidenceRecord stmt,
        IReadOnlyList<string> targetColumns)
    {
        if (string.IsNullOrWhiteSpace(stmt.CommandText) || targetColumns.Count == 0)
        {
            return null;
        }

        Match match = InsertColumnListRegex.Match(stmt.CommandText);
        if (!match.Success)
        {
            return null;
        }

        string[] cols = match.Groups["cols"].Value.Split(',', StringSplitOptions.TrimEntries);
        string[] vals = match.Groups["vals"].Value.Split(',', StringSplitOptions.TrimEntries);
        if (cols.Length == 0 || cols.Length != vals.Length)
        {
            return null;
        }

        for (int i = 0; i < cols.Length; i++)
        {
            string normCol = NormalizeIdentifier(cols[i]);
            bool isTarget = targetColumns.Any(t => string.Equals(normCol, NormalizeIdentifier(t), StringComparison.OrdinalIgnoreCase));
            if (!isTarget)
            {
                continue;
            }

            string rawToken = vals[i].Trim();
            // Literal integer or single-quoted string
            if (rawToken.Length >= 2 && rawToken.StartsWith('\'') && rawToken.EndsWith('\''))
            {
                return rawToken[1..^1].Trim();
            }

            if (long.TryParse(rawToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                return rawToken;
            }

            // Parameter token (@p0, $p0, :p0): match positional index against InsertParameterValues if aligned.
            if (stmt.InsertParameterValues is { Count: > 0 })
            {
                // Count parameter placeholders before index i (skipping inline literals/NULL)
                int paramOrdinal = 0;
                for (int j = 0; j < i; j++)
                {
                    string prev = vals[j].Trim();
                    if (prev.StartsWith('@') || prev.StartsWith(':') || prev.StartsWith('$') || prev == "?")
                    {
                        paramOrdinal++;
                    }
                }

                if (paramOrdinal < stmt.InsertParameterValues.Count)
                {
                    string candidate = stmt.InsertParameterValues[paramOrdinal].Trim();
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        return candidate;
                    }
                }
            }
        }

        return null;
    }

    private static SecurityEntityOwnershipResolver BuildForServiceProvider(
        IServiceProvider services,
        ILogger logger)
    {
        SecurityEntityOwnershipResolver resolver = new();
        resolver.PopulateFromServiceProvider(services, extraUserTableNames: null, logger);
        return resolver;
    }

    private void TryAugmentWithDiscoveredUserTables(
        IServiceProvider services,
        IEnumerable<string> extraUserTables,
        ILogger logger)
    {
        HashSet<string> normalizedExtra = new(StringComparer.OrdinalIgnoreCase);
        lock (_sync)
        {
            foreach (string t in extraUserTables)
            {
                string norm = NormalizeIdentifier(t);
                if (!string.IsNullOrEmpty(norm) && !_userTableNames.Contains(norm))
                {
                    normalizedExtra.Add(norm);
                }
            }
        }

        if (normalizedExtra.Count == 0)
        {
            return;
        }

        PopulateFromServiceProvider(services, normalizedExtra, logger);
    }

    private void PopulateFromServiceProvider(
        IServiceProvider services,
        HashSet<string>? extraUserTableNames,
        ILogger logger)
    {
        Type? registeredUserClrType = DiscoverGenericServiceArgType(services, "UserManager`1", "Microsoft.AspNetCore.Identity");
        Type? registeredRoleClrType = DiscoverGenericServiceArgType(services, "RoleManager`1", "Microsoft.AspNetCore.Identity");
        IServiceScopeFactory? scopeFactory = services.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return;
        }

        List<Type> dbContextTypes = DiscoverDbContextTypes(services);
        HashSet<Type> indexed = [];

        foreach (Type dbContextType in dbContextTypes)
        {
            if (!indexed.Add(dbContextType))
            {
                continue;
            }

            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                using IDisposable httpScope = EnsureDefaultHttpContextIfMissing(scope.ServiceProvider);
                if (scope.ServiceProvider.GetService(dbContextType) is not DbContext dbContext)
                {
                    continue;
                }

                IndexDbContextModel(
                    dbContextType,
                    dbContext.Model,
                    registeredUserClrType,
                    registeredRoleClrType,
                    extraUserTableNames);
            }
            catch (Exception ex)
            {
                RecordUnavailableDbContext(dbContextType, ex);
                logger.LogDebug(
                    ex,
                    "[SecurityEntityOwnershipResolver] Could not inspect EF IModel for '{DbContextType}': {Message}",
                    dbContextType.Name,
                    ex.Message);
            }
        }

        // Fallback when neither SecurityHostServiceDescriptorSnapshot nor RegisteredHostServiceCatalog
        // was populated (for example custom WebApplication hosts calling AddMuonroiSecurityTestingEnterprise directly):
        // probe loaded non-framework DbContext types registered in DI.
        if (indexed.Count == 0)
        {
            foreach (Type candidateDbType in DiscoverLoadedDbContextTypes())
            {
                if (indexed.Contains(candidateDbType))
                {
                    continue;
                }

                try
                {
                    using IServiceScope fallbackScope = scopeFactory.CreateScope();
                    using IDisposable httpScope = EnsureDefaultHttpContextIfMissing(fallbackScope.ServiceProvider);
                    if (fallbackScope.ServiceProvider.GetService(candidateDbType) is DbContext dbContext)
                    {
                        indexed.Add(candidateDbType);
                        IndexDbContextModel(
                            candidateDbType,
                            dbContext.Model,
                            registeredUserClrType,
                            registeredRoleClrType,
                            extraUserTableNames);
                    }
                }
                catch (Exception ex)
                {
                    RecordUnavailableDbContext(candidateDbType, ex);
                    logger.LogDebug(
                        ex,
                        "[SecurityEntityOwnershipResolver] Could not inspect fallback loaded DbContext '{DbContextType}': {Message}",
                        candidateDbType.Name,
                        ex.Message);
                }
            }
        }
    }

    private void RecordUnavailableDbContext(Type dbContextType, Exception ex)
    {
        string entry = $"DbContextUnavailable: {dbContextType.Name}: {ex.Message}";
        lock (_sync)
        {
            if (!_unavailableDbContexts.Any(e => e.StartsWith($"DbContextUnavailable: {dbContextType.Name}:", StringComparison.OrdinalIgnoreCase)))
            {
                _unavailableDbContexts.Add(entry);
            }
        }
    }

    private void IndexDbContextModel(
        Type dbContextType,
        IModel model,
        Type? registeredUserClrType,
        Type? registeredRoleClrType,
        HashSet<string>? extraUserTableNames)
    {
        List<IEntityType> mappedEntities = model.GetEntityTypes()
            .Where(static e => !string.IsNullOrWhiteSpace(e.GetTableName()))
            .ToList();
        if (mappedEntities.Count == 0)
        {
            return;
        }

        HashSet<IEntityType> userEntities = [];
        HashSet<IEntityType> rbacEntities = [];

        // Pass 1: Authoritative user/principal discovery (explicit UserManager<TUser>, IdentityUser inheritance,
        // or caller-supplied user table names).
        foreach (IEntityType entity in mappedEntities)
        {
            Type clr = entity.ClrType;
            string normTable = NormalizeIdentifier(entity.GetTableName() ?? string.Empty);

            if ((registeredUserClrType is not null && clr == registeredUserClrType)
                || InheritsIdentityType(clr, "IdentityUser")
                || (extraUserTableNames is not null && extraUserTableNames.Contains(normTable)))
            {
                userEntities.Add(entity);
            }
        }

        // Pass 2: Structural fallback for custom non-Identity user tables and RBAC tables.
        // When an authoritative user table already exists in the model (e.g. AspNetUsers), require credential
        // columns (PasswordHash / SecurityStamp) before structurally tagging another table as a user table so
        // configuration tables that happen to store UserName + Email (e.g. SMTP settings) are never misclassified
        // as user tables.
        bool hasAuthoritativeUserEntity = userEntities.Count > 0;
        foreach (IEntityType entity in mappedEntities)
        {
            if (userEntities.Contains(entity))
            {
                continue;
            }

            Type clr = entity.ClrType;
            if (HasStructuralUserEntityProperties(entity, requireCredentialProperty: hasAuthoritativeUserEntity))
            {
                userEntities.Add(entity);
                continue;
            }

            if ((registeredRoleClrType is not null && clr == registeredRoleClrType)
                || InheritsIdentityType(clr, "IdentityRole")
                || InheritsIdentityType(clr, "IdentityUserRole")
                || InheritsIdentityType(clr, "IdentityUserClaim")
                || InheritsIdentityType(clr, "IdentityRoleClaim")
                || HasStructuralRbacEntityShape(entity))
            {
                rbacEntities.Add(entity);
            }
        }

        // Also detect any join entity connecting a User entity and a Role entity as an RBAC table.
        if (userEntities.Count > 0 && rbacEntities.Count > 0)
        {
            foreach (IEntityType entity in mappedEntities)
            {
                if (userEntities.Contains(entity) || rbacEntities.Contains(entity))
                {
                    continue;
                }

                bool refsUser = false;
                bool refsRbac = false;
                foreach (IForeignKey fk in entity.GetForeignKeys())
                {
                    if (userEntities.Contains(fk.PrincipalEntityType))
                    {
                        refsUser = true;
                    }
                    else if (rbacEntities.Contains(fk.PrincipalEntityType))
                    {
                        refsRbac = true;
                    }
                }

                if (refsUser && refsRbac)
                {
                    rbacEntities.Add(entity);
                }
            }
        }

        // Discover tenant entities purely structurally from EF Core IModel: any entity that is the principal
        // of a TenantId foreign key or exposes tenant-registry metadata (TenantId/Identifier + ConnectionString).
        HashSet<IEntityType> tenantEntities = [];
        HashSet<IEntityType> entitiesWithIncomingRef = [];
        foreach (IEntityType entity in mappedEntities)
        {
            foreach (IForeignKey fk in entity.GetForeignKeys())
            {
                if (fk.PrincipalEntityType != entity)
                {
                    entitiesWithIncomingRef.Add(fk.PrincipalEntityType);
                    if (fk.Properties.Any(static p =>
                        string.Equals(p.Name, "TenantId", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(p.Name, "MTenantId", StringComparison.OrdinalIgnoreCase)))
                    {
                        tenantEntities.Add(fk.PrincipalEntityType);
                    }
                }
            }

            foreach (INavigation nav in entity.GetNavigations())
            {
                if (nav.TargetEntityType != entity)
                {
                    entitiesWithIncomingRef.Add(nav.TargetEntityType);
                }
            }

            foreach (ISkipNavigation skipNav in entity.GetSkipNavigations())
            {
                if (skipNav.TargetEntityType != entity)
                {
                    entitiesWithIncomingRef.Add(skipNav.TargetEntityType);
                }
            }

            bool hasConnectionStringProp = entity.GetProperties().Any(static p =>
                string.Equals(p.Name, "ConnectionString", StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.Name, "WriteConnectionString", StringComparison.OrdinalIgnoreCase));
            bool hasTenantIdentifierProp = entity.GetProperties().Any(static p =>
                string.Equals(p.Name, "TenantId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.Name, "Identifier", StringComparison.OrdinalIgnoreCase));
            if (hasConnectionStringProp && hasTenantIdentifierProp)
            {
                tenantEntities.Add(entity);
            }
        }

        lock (_sync)
        {
            foreach (IEntityType entity in mappedEntities)
            {
                string? tableName = entity.GetTableName();
                if (string.IsNullOrWhiteSpace(tableName))
                {
                    continue;
                }

                string normalizedTable = NormalizeIdentifier(tableName);
                string? schemaName = entity.GetSchema();
                StoreObjectIdentifier storeId = StoreObjectIdentifier.Table(tableName, schemaName);

                List<string> pkCols = entity.FindPrimaryKey()?.Properties
                    .Select(p => p.GetColumnName(storeId) ?? p.Name)
                    .ToList() ?? [];

                bool isUser = userEntities.Contains(entity);
                bool isRbac = rbacEntities.Contains(entity);
                bool isTenant = tenantEntities.Contains(entity);
                bool hasIncomingNavOrFk = entitiesWithIncomingRef.Contains(entity);
                bool hasFkToUserOrTenant = entity.GetForeignKeys().Any(fk =>
                    fk.PrincipalEntityType != entity
                    && (userEntities.Contains(fk.PrincipalEntityType)
                        || tenantEntities.Contains(fk.PrincipalEntityType)));

                TableWriteSinkMetadata sinkMeta = new(
                    TableName: tableName,
                    NormalizedTableName: normalizedTable,
                    IsUserOrRbacOrTenantTable: isUser || isRbac || isTenant,
                    HasIncomingNavigationOrFk: hasIncomingNavOrFk,
                    HasFkToUserOrTenantTable: hasFkToUserOrTenant);
                if (_writeSinkMetadataByNormalizedTable.TryGetValue(normalizedTable, out TableWriteSinkMetadata? existingSink))
                {
                    _writeSinkMetadataByNormalizedTable[normalizedTable] = new TableWriteSinkMetadata(
                        TableName: existingSink.TableName,
                        NormalizedTableName: normalizedTable,
                        IsUserOrRbacOrTenantTable: existingSink.IsUserOrRbacOrTenantTable || sinkMeta.IsUserOrRbacOrTenantTable,
                        HasIncomingNavigationOrFk: existingSink.HasIncomingNavigationOrFk || sinkMeta.HasIncomingNavigationOrFk,
                        HasFkToUserOrTenantTable: existingSink.HasFkToUserOrTenantTable || sinkMeta.HasFkToUserOrTenantTable);
                }
                else
                {
                    _writeSinkMetadataByNormalizedTable[normalizedTable] = sinkMeta;
                }

                List<string> privilegeCols = [];
                List<string> booleanCols = [];
                HashSet<string> fkAndPkCols = new(pkCols, StringComparer.OrdinalIgnoreCase);
                foreach (IForeignKey anyFk in entity.GetForeignKeys())
                {
                    foreach (IProperty fkProp in anyFk.Properties)
                    {
                        fkAndPkCols.Add(fkProp.GetColumnName(storeId) ?? fkProp.Name);
                    }

                    if (!isUser && !isRbac && anyFk.PrincipalEntityType != entity)
                    {
                        string? principalRawTable = anyFk.PrincipalEntityType.GetTableName();
                        if (!string.IsNullOrWhiteSpace(principalRawTable))
                        {
                            string normPrincipal = NormalizeIdentifier(principalRawTable);
                            if (!_dependentTablesByPrincipalTable.TryGetValue(normPrincipal, out HashSet<string>? dependents))
                            {
                                dependents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                _dependentTablesByPrincipalTable[normPrincipal] = dependents;
                            }

                            dependents.Add(normalizedTable);
                        }
                    }
                }

                foreach (IProperty prop in entity.GetProperties())
                {
                    string colName = prop.GetColumnName(storeId) ?? prop.Name;
                    if (isUser && IsPrivilegeColumnName(colName))
                    {
                        privilegeCols.Add(colName);
                    }

                    Type underlyingPropType = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
                    if (underlyingPropType == typeof(bool)
                        && !fkAndPkCols.Contains(colName)
                        && !booleanCols.Contains(colName, StringComparer.OrdinalIgnoreCase))
                    {
                        booleanCols.Add(colName);
                    }
                }

                List<string> directFkCols = [];
                List<EntityOwnershipFkHop> shortestChain = [];
                int hopCount = isUser ? 0 : -1;

                if (!isUser && !isRbac && userEntities.Count > 0)
                {
                    // Collect direct (hop 1) FKs to user entities, prioritizing non-audit FKs first.
                    List<(string FkCol, bool IsAudit, EntityOwnershipFkHop Hop)> directCandidates = [];
                    foreach (IForeignKey fk in entity.GetForeignKeys())
                    {
                        if (fk.Properties.Count != 1 || fk.PrincipalKey.Properties.Count != 1)
                        {
                            continue;
                        }

                        if (!userEntities.Contains(fk.PrincipalEntityType))
                        {
                            continue;
                        }

                        string fkCol = fk.Properties[0].GetColumnName(storeId) ?? fk.Properties[0].Name;
                        if (pkCols.Contains(fkCol, StringComparer.OrdinalIgnoreCase))
                        {
                            // A row's own primary key is never scope evidence; an ownership FK chain must start at a non-PK column.
                            continue;
                        }

                        string principalTable = fk.PrincipalEntityType.GetTableName() ?? fk.PrincipalEntityType.Name;
                        string? principalSchema = fk.PrincipalEntityType.GetSchema();
                        StoreObjectIdentifier principalStore = StoreObjectIdentifier.Table(principalTable, principalSchema);
                        string principalPkCol = fk.PrincipalKey.Properties[0].GetColumnName(principalStore) ?? fk.PrincipalKey.Properties[0].Name;

                        bool isAudit = CrossTenantOwnershipResolver.IsAuditActorColumnName(fkCol);
                        directCandidates.Add((
                            fkCol,
                            isAudit,
                            new EntityOwnershipFkHop(tableName, schemaName, fkCol, principalTable, principalSchema, principalPkCol, pkCols)));
                    }

                    if (directCandidates.Count > 0)
                    {
                        List<(string FkCol, bool IsAudit, EntityOwnershipFkHop Hop)> nonAudit =
                            directCandidates.Where(static c => !c.IsAudit).ToList();
                        List<(string FkCol, bool IsAudit, EntityOwnershipFkHop Hop)> chosen =
                            nonAudit.Count > 0 ? nonAudit : directCandidates;

                        foreach ((string fkCol, _, _) in chosen)
                        {
                            if (!directFkCols.Contains(fkCol, StringComparer.OrdinalIgnoreCase))
                            {
                                directFkCols.Add(fkCol);
                            }
                        }

                        shortestChain.Add(chosen[0].Hop);
                        hopCount = 1;
                    }
                    else
                    {
                        // BFS up to MaxOwnershipHops (2..4) along outgoing foreign keys toward userEntities.
                        List<EntityOwnershipFkHop>? multiHop = FindShortestFkChainToUser(entity, userEntities, MaxOwnershipHops);
                        if (multiHop is { Count: > 0 })
                        {
                            shortestChain.AddRange(multiHop);
                            hopCount = multiHop.Count;
                        }
                    }
                }

                TableUserOwnershipInfo info = new(
                    dbContextType,
                    tableName,
                    normalizedTable,
                    schemaName,
                    entity.ClrType.Name,
                    pkCols,
                    isUser,
                    isRbac,
                    hopCount,
                    directFkCols,
                    shortestChain,
                    privilegeCols,
                    booleanCols);

                _tablesByNormalizedName[normalizedTable] = info;
                _tablesByEntityTypeName[NormalizeIdentifier(entity.ClrType.Name)] = info;

                if (isUser)
                {
                    _userTableNames.Add(normalizedTable);
                }

                if (isRbac)
                {
                    _rbacTableNames.Add(normalizedTable);
                }
            }

            // Aspect 2 — Step 4: Discover user-resource membership join tables (including EF Core implicit M:N
            // Dictionary<string, object> join tables such as AppUserLibrary) and their descendant tables (depth 0..4).
            if (userEntities.Count > 0)
            {
                IndexMembershipJoinsAndDescendants(dbContextType, mappedEntities, userEntities, rbacEntities);
                IndexTreeScopedMembershipsFromEfModel(dbContextType, mappedEntities, userEntities, rbacEntities);
            }
        }
    }

    private void IndexMembershipJoinsAndDescendants(
        Type dbContextType,
        List<IEntityType> mappedEntities,
        HashSet<IEntityType> userEntities,
        HashSet<IEntityType> rbacEntities)
    {
        List<(IEntityType RootEntity, MembershipJoinInfo JoinInfo)> discoveredRoots = [];

        foreach (IEntityType joinEntity in mappedEntities)
        {
            if (userEntities.Contains(joinEntity) || rbacEntities.Contains(joinEntity))
            {
                continue;
            }

            string? joinTable = joinEntity.GetTableName();
            if (string.IsNullOrWhiteSpace(joinTable))
            {
                continue;
            }

            string? joinSchema = joinEntity.GetSchema();
            StoreObjectIdentifier joinStore = StoreObjectIdentifier.Table(joinTable, joinSchema);
            List<IForeignKey> fks = joinEntity.GetForeignKeys()
                .Where(static fk => fk.Properties.Count == 1 && fk.PrincipalKey.Properties.Count == 1)
                .ToList();
            if (fks.Count < 2)
            {
                continue;
            }

            IForeignKey? userFk = fks.FirstOrDefault(fk => userEntities.Contains(fk.PrincipalEntityType));
            if (userFk is null)
            {
                continue;
            }

            // Structural membership join shape:
            // (1) Composite 2-column PK covering (UserFk, ResourceFk) — covers ALL EF Core implicit M:N join tables
            //     (e.g. AppUserLibrary) and explicit M:N join entities regardless of table naming; OR
            // (2) Single-PK pure link table whose non-PK, non-FK, non-timestamp columns are empty (or solely a
            //     Role/AccessLevel membership-role discriminator). Never misclassify domain entities with content
            //     or metric columns (e.g. AppUserChapterRating.Score, AppUserBookmark.FileName, AppUserProgress.PagesRead).
            IKey? joinPk = joinEntity.FindPrimaryKey();
            HashSet<string> pkPropNames = joinPk is not null
                ? new HashSet<string>(joinPk.Properties.Select(static p => p.Name), StringComparer.OrdinalIgnoreCase)
                : [];
            bool isCompositeJoinPk = joinPk is { Properties.Count: 2 }
                && pkPropNames.Contains(userFk.Properties[0].Name);

            foreach (IForeignKey resourceFk in fks)
            {
                if (ReferenceEquals(resourceFk, userFk))
                {
                    continue;
                }

                bool compositeCoversPair = isCompositeJoinPk && pkPropNames.Contains(resourceFk.Properties[0].Name);
                if (!compositeCoversPair && !IsPureOrRoleLinkMembershipEntity(joinEntity, pkPropNames, userFk.Properties[0].Name, resourceFk.Properties[0].Name))
                {
                    continue;
                }

                IEntityType resourceEntity = resourceFk.PrincipalEntityType;
                if (userEntities.Contains(resourceEntity)
                    || rbacEntities.Contains(resourceEntity)
                    || resourceEntity == joinEntity)
                {
                    continue;
                }

                string? resourceTable = resourceEntity.GetTableName();
                if (string.IsNullOrWhiteSpace(resourceTable))
                {
                    continue;
                }

                string normResourceTable = NormalizeIdentifier(resourceTable);
                if (!_tablesByNormalizedName.TryGetValue(normResourceTable, out TableUserOwnershipInfo? resourceInfo)
                    || resourceInfo.PrimaryKeyColumns.Count != 1
                    || resourceInfo.HasUserOwnershipPath)
                {
                    continue;
                }

                string userFkCol = userFk.Properties[0].GetColumnName(joinStore) ?? userFk.Properties[0].Name;
                string resourceFkCol = resourceFk.Properties[0].GetColumnName(joinStore) ?? resourceFk.Properties[0].Name;
                string normJoinTable = NormalizeIdentifier(joinTable);

                MembershipJoinInfo joinInfo = new(
                    DbContextType: dbContextType,
                    JoinTableName: joinTable,
                    NormalizedJoinTableName: normJoinTable,
                    JoinSchemaName: joinSchema,
                    UserFkColumn: userFkCol,
                    ResourceFkColumn: resourceFkCol,
                    ResourceTableName: resourceTable,
                    NormalizedResourceTableName: normResourceTable,
                    ResourcePrimaryKeyColumn: resourceInfo.PrimaryKeyColumns[0],
                    IsCompositeJoinPk: compositeCoversPair);

                _membershipJoinsByNormalizedJoinTable[normJoinTable] = joinInfo;
                discoveredRoots.Add((resourceEntity, joinInfo));
            }
        }

        if (discoveredRoots.Count == 0)
        {
            return;
        }

        // Build incoming-FK adjacency map: principalEntity -> list of (childEntity, fk) so we can BFS downward
        // from each membership root (e.g. Library -> Series -> Volume -> Chapter) up to MaxOwnershipHops (4).
        Dictionary<IEntityType, List<(IEntityType Child, IForeignKey Fk)>> incomingByPrincipal = [];
        foreach (IEntityType entity in mappedEntities)
        {
            if (userEntities.Contains(entity) || rbacEntities.Contains(entity))
            {
                continue;
            }

            foreach (IForeignKey fk in entity.GetForeignKeys())
            {
                if (fk.Properties.Count != 1 || fk.PrincipalKey.Properties.Count != 1 || fk.PrincipalEntityType == entity)
                {
                    continue;
                }

                if (!incomingByPrincipal.TryGetValue(fk.PrincipalEntityType, out List<(IEntityType, IForeignKey)>? children))
                {
                    children = [];
                    incomingByPrincipal[fk.PrincipalEntityType] = children;
                }

                children.Add((entity, fk));
            }
        }

        foreach ((IEntityType rootEntity, MembershipJoinInfo joinInfo) in discoveredRoots)
        {
            if (!_tablesByNormalizedName.TryGetValue(joinInfo.NormalizedResourceTableName, out TableUserOwnershipInfo? rootInfo))
            {
                continue;
            }

            RegisterMembershipTableIfBetter(new MembershipTableOwnershipInfo(
                TableInfo: rootInfo,
                MembershipJoin: joinInfo,
                DepthFromMembershipRoot: 0,
                ChainToMembershipRoot: []));

            HashSet<IEntityType> visited = [rootEntity];
            Queue<(IEntityType Current, List<EntityOwnershipFkHop> ChainToRoot)> queue = new();
            queue.Enqueue((rootEntity, []));

            while (queue.Count > 0)
            {
                (IEntityType current, List<EntityOwnershipFkHop> chainToRoot) = queue.Dequeue();
                if (chainToRoot.Count >= MaxOwnershipHops)
                {
                    continue;
                }

                if (!incomingByPrincipal.TryGetValue(current, out List<(IEntityType Child, IForeignKey Fk)>? children))
                {
                    continue;
                }

                foreach ((IEntityType child, IForeignKey fk) in children)
                {
                    if (!visited.Add(child))
                    {
                        continue;
                    }

                    string? childTable = child.GetTableName();
                    if (string.IsNullOrWhiteSpace(childTable))
                    {
                        continue;
                    }

                    string normChildTable = NormalizeIdentifier(childTable);
                    if (_membershipJoinsByNormalizedJoinTable.ContainsKey(normChildTable))
                    {
                        continue;
                    }

                    if (!_tablesByNormalizedName.TryGetValue(normChildTable, out TableUserOwnershipInfo? childInfo)
                        || childInfo.IsUserTable
                        || childInfo.IsRbacTable
                        || childInfo.HasUserOwnershipPath
                        || childInfo.PrimaryKeyColumns.Count != 1)
                    {
                        continue;
                    }

                    string? childSchema = child.GetSchema();
                    StoreObjectIdentifier childStore = StoreObjectIdentifier.Table(childTable, childSchema);
                    string fkCol = fk.Properties[0].GetColumnName(childStore) ?? fk.Properties[0].Name;

                    string? principalTable = current.GetTableName();
                    if (string.IsNullOrWhiteSpace(principalTable))
                    {
                        continue;
                    }

                    string? principalSchema = current.GetSchema();
                    StoreObjectIdentifier principalStore = StoreObjectIdentifier.Table(principalTable, principalSchema);
                    string principalPkCol = fk.PrincipalKey.Properties[0].GetColumnName(principalStore) ?? fk.PrincipalKey.Properties[0].Name;

                    EntityOwnershipFkHop hop = new(
                        childTable,
                        childSchema,
                        fkCol,
                        principalTable,
                        principalSchema,
                        principalPkCol,
                        childInfo.PrimaryKeyColumns);

                    List<EntityOwnershipFkHop> childChain = [hop, .. chainToRoot];
                    RegisterMembershipTableIfBetter(new MembershipTableOwnershipInfo(
                        TableInfo: childInfo,
                        MembershipJoin: joinInfo,
                        DepthFromMembershipRoot: childChain.Count,
                        ChainToMembershipRoot: childChain));

                    queue.Enqueue((child, childChain));
                }
            }
        }
    }

    private static bool IsPureOrRoleLinkMembershipEntity(
        IEntityType joinEntity,
        HashSet<string> pkPropNames,
        string userFkPropName,
        string resourceFkPropName)
    {
        int roleLikePayloadProps = 0;
        foreach (IProperty prop in joinEntity.GetProperties())
        {
            if (pkPropNames.Contains(prop.Name)
                || string.Equals(prop.Name, userFkPropName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, resourceFkPropName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Type underlying = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
            if (underlying == typeof(DateTime) || underlying == typeof(DateTimeOffset))
            {
                continue;
            }

            if (string.Equals(prop.Name, "IsDeleted", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "TenantId", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (prop.Name.Contains("Role", StringComparison.OrdinalIgnoreCase)
                || prop.Name.Contains("Access", StringComparison.OrdinalIgnoreCase)
                || prop.Name.Contains("Permission", StringComparison.OrdinalIgnoreCase))
            {
                roleLikePayloadProps++;
                if (roleLikePayloadProps <= 1)
                {
                    continue;
                }
            }

            // Any other domain content/metric column (Score, Rating, FileName, PagesRead, Comment, etc.)
            // indicates a direct user-owned entity, NOT a user-resource membership join table.
            return false;
        }

        return true;
    }

    private void RegisterMembershipTableIfBetter(MembershipTableOwnershipInfo candidate)
    {
        string normTable = candidate.TableInfo.NormalizedTableName;
        if (!_membershipTablesByNormalizedName.TryGetValue(normTable, out MembershipTableOwnershipInfo? existing))
        {
            _membershipTablesByNormalizedName[normTable] = candidate;
            _membershipTablesByEntityTypeName[NormalizeIdentifier(candidate.TableInfo.EntityClrTypeName)] = candidate;
            return;
        }

        // Structural priority: a true composite-PK (UserFk, ResourceFk) M:N membership join table
        // (e.g. AppUserLibrary -> Library -> Series -> Volume -> Chapter) strictly takes precedence over a
        // single-PK auxiliary link table (e.g. ScrobbleHold -> Series) regardless of depth.
        if (existing.MembershipJoin.IsCompositeJoinPk && !candidate.MembershipJoin.IsCompositeJoinPk)
        {
            return;
        }

        if ((candidate.MembershipJoin.IsCompositeJoinPk && !existing.MembershipJoin.IsCompositeJoinPk)
            || candidate.DepthFromMembershipRoot < existing.DepthFromMembershipRoot)
        {
            _membershipTablesByNormalizedName[normTable] = candidate;
            _membershipTablesByEntityTypeName[NormalizeIdentifier(candidate.TableInfo.EntityClrTypeName)] = candidate;
        }
    }

    private static List<EntityOwnershipFkHop>? FindShortestFkChainToUser(
        IEntityType startEntity,
        HashSet<IEntityType> userEntities,
        int maxHops)
    {
        HashSet<IEntityType> visited = [startEntity];
        Queue<(IEntityType Entity, List<EntityOwnershipFkHop> Chain)> queue = new();
        queue.Enqueue((startEntity, []));

        while (queue.Count > 0)
        {
            (IEntityType current, List<EntityOwnershipFkHop> chain) = queue.Dequeue();
            if (chain.Count >= maxHops)
            {
                continue;
            }

            string? curTable = current.GetTableName();
            if (string.IsNullOrWhiteSpace(curTable))
            {
                continue;
            }

            string? curSchema = current.GetSchema();
            StoreObjectIdentifier curStore = StoreObjectIdentifier.Table(curTable, curSchema);
            List<string> curPks = current.FindPrimaryKey()?.Properties
                .Select(p => p.GetColumnName(curStore) ?? p.Name)
                .ToList() ?? [];

            foreach (IForeignKey fk in current.GetForeignKeys())
            {
                if (fk.Properties.Count != 1 || fk.PrincipalKey.Properties.Count != 1)
                {
                    continue;
                }

                IEntityType principal = fk.PrincipalEntityType;
                string? principalTable = principal.GetTableName();
                if (string.IsNullOrWhiteSpace(principalTable))
                {
                    continue;
                }

                string fkCol = fk.Properties[0].GetColumnName(curStore) ?? fk.Properties[0].Name;
                if (CrossTenantOwnershipResolver.IsAuditActorColumnName(fkCol))
                {
                    continue;
                }

                if (chain.Count == 0 && curPks.Contains(fkCol, StringComparer.OrdinalIgnoreCase))
                {
                    // An ownership FK chain must start at a non-PK column of the target row.
                    continue;
                }

                string? principalSchema = principal.GetSchema();
                StoreObjectIdentifier principalStore = StoreObjectIdentifier.Table(principalTable, principalSchema);
                string principalPkCol = fk.PrincipalKey.Properties[0].GetColumnName(principalStore) ?? fk.PrincipalKey.Properties[0].Name;

                List<EntityOwnershipFkHop> nextChain =
                [
                    .. chain,
                    new EntityOwnershipFkHop(curTable, curSchema, fkCol, principalTable, principalSchema, principalPkCol, curPks)
                ];

                if (userEntities.Contains(principal))
                {
                    return nextChain;
                }

                if (visited.Add(principal))
                {
                    queue.Enqueue((principal, nextChain));
                }
            }
        }

        return null;
    }

    private static bool IsPrivilegeColumnName(string columnName)
    {
        string compact = new string(columnName.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        if (compact.Length == 0)
        {
            return false;
        }

        foreach (string token in UserPrivilegeColumnTokens)
        {
            if (compact.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasStructuralUserEntityProperties(IEntityType entity, bool requireCredentialProperty = false)
    {
        bool hasUserHandle = false;
        bool hasEmailOrCredential = false;
        bool hasCredentialProperty = false;
        foreach (IProperty prop in entity.GetProperties())
        {
            string name = prop.Name;
            if (name.Equals("UserName", StringComparison.OrdinalIgnoreCase)
                || name.Equals("NormalizedUserName", StringComparison.OrdinalIgnoreCase)
                || name.Equals("AccountHandle", StringComparison.OrdinalIgnoreCase)
                || name.Equals("LoginName", StringComparison.OrdinalIgnoreCase))
            {
                hasUserHandle = true;
            }

            if (name.Equals("PasswordHash", StringComparison.OrdinalIgnoreCase)
                || name.Equals("SecurityStamp", StringComparison.OrdinalIgnoreCase))
            {
                hasCredentialProperty = true;
                hasEmailOrCredential = true;
            }
            else if (name.Equals("Email", StringComparison.OrdinalIgnoreCase)
                || name.Equals("EmailAddress", StringComparison.OrdinalIgnoreCase)
                || name.Equals("NormalizedEmail", StringComparison.OrdinalIgnoreCase)
                || name.Equals("UserGuid", StringComparison.OrdinalIgnoreCase))
            {
                hasEmailOrCredential = true;
            }
        }

        return requireCredentialProperty
            ? hasUserHandle && hasCredentialProperty
            : hasUserHandle && hasEmailOrCredential;
    }

    private static bool HasStructuralRbacEntityShape(IEntityType entity)
    {
        string clrName = entity.ClrType.Name;
        bool hasRoleId = false;
        bool hasPermissionId = false;
        bool hasUserId = false;
        bool hasPermissionMetadata = false;
        bool hasRoleMetadata = false;

        foreach (IProperty prop in entity.GetProperties())
        {
            string name = prop.Name;
            if (name.Equals("RoleId", StringComparison.OrdinalIgnoreCase)
                || name.Equals("RoleEntityId", StringComparison.OrdinalIgnoreCase)
                || name.Equals("RoleGuid", StringComparison.OrdinalIgnoreCase))
            {
                hasRoleId = true;
            }
            else if (name.Equals("PermissionId", StringComparison.OrdinalIgnoreCase)
                || name.Equals("PermissionEntityId", StringComparison.OrdinalIgnoreCase)
                || name.Equals("PermissionGuid", StringComparison.OrdinalIgnoreCase))
            {
                hasPermissionId = true;
            }
            else if (name.Equals("UserId", StringComparison.OrdinalIgnoreCase)
                || name.Equals("UserGuid", StringComparison.OrdinalIgnoreCase)
                || name.Equals("AppUserId", StringComparison.OrdinalIgnoreCase))
            {
                hasUserId = true;
            }

            if (name.Equals("NormalizedName", StringComparison.OrdinalIgnoreCase)
                || name.Equals("IsStatic", StringComparison.OrdinalIgnoreCase)
                || name.Equals("DisplayName", StringComparison.OrdinalIgnoreCase))
            {
                hasRoleMetadata = true;
            }

            if (name.Equals("PermissionName", StringComparison.OrdinalIgnoreCase)
                || name.Equals("PermissionKey", StringComparison.OrdinalIgnoreCase)
                || name.Equals("UiKey", StringComparison.OrdinalIgnoreCase)
                || name.Equals("GroupName", StringComparison.OrdinalIgnoreCase))
            {
                hasPermissionMetadata = true;
            }
        }

        // Join tables linking Role + Permission or User + Role.
        if ((hasRoleId && hasPermissionId) || (hasRoleId && hasUserId))
        {
            return true;
        }

        // Non-ASP.NET-Identity Role / Permission entities (e.g., Muonroi MRole / MPermission),
        // strictly excluding domain entities like book-author Person.
        if (clrName.Equals("MRole", StringComparison.OrdinalIgnoreCase)
            || clrName.Equals("AppRole", StringComparison.OrdinalIgnoreCase)
            || clrName.Equals("ApplicationRole", StringComparison.OrdinalIgnoreCase)
            || (clrName.Equals("Role", StringComparison.OrdinalIgnoreCase) && hasRoleMetadata))
        {
            return true;
        }

        if (clrName.Equals("MPermission", StringComparison.OrdinalIgnoreCase)
            || clrName.Equals("AppPermission", StringComparison.OrdinalIgnoreCase)
            || clrName.Equals("Permission", StringComparison.OrdinalIgnoreCase)
            || hasPermissionMetadata)
        {
            return true;
        }

        return false;
    }

    internal async Task<(List<string> ForeignUserIds, HashSet<string> ForeignUserTokens, List<string> RbacEntityIds, Dictionary<string, string> RbacCandidateSources)>
        ReadForeignUserAndRbacSamplesAsync(
            IServiceProvider? services,
            IReadOnlySet<string> callerIdentityTokens,
            CancellationToken cancellationToken = default)
    {
        List<string> foreignUserIds = [];
        HashSet<string> foreignUserTokens = new(StringComparer.OrdinalIgnoreCase);
        List<string> rbacEntityIds = [];
        Dictionary<string, string> rbacCandidateSources = new(StringComparer.OrdinalIgnoreCase);

        if (services is null)
        {
            return (foreignUserIds, foreignUserTokens, rbacEntityIds, rbacCandidateSources);
        }

        IServiceScopeFactory? scopeFactory = services.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return (foreignUserIds, foreignUserTokens, rbacEntityIds, rbacCandidateSources);
        }

        List<TableUserOwnershipInfo> targetTables;
        lock (_sync)
        {
            targetTables = _tablesByNormalizedName.Values
                .Where(static t => t.IsUserTable || t.IsRbacTable)
                .ToList();
        }

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();
        Dictionary<string, int> userRoleJoinCounts = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> rbacReferenceCounts = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> userReferenceCounts = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> roleTableIds = new(StringComparer.OrdinalIgnoreCase);

        foreach (IGrouping<Type, TableUserOwnershipInfo> group in targetTables.GroupBy(static t => t.DbContextType))
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(group.Key) is not DbContext dbContext)
                {
                    continue;
                }

                DbConnection conn = dbContext.Database.GetDbConnection();
                bool openedHere = conn.State != ConnectionState.Open;
                if (openedHere)
                {
                    await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    SqlDialect dialect = DetectDialect(conn);
                    foreach (TableUserOwnershipInfo table in group)
                    {
                        List<Dictionary<string, object?>> rows = await ReadRowsLimitedAsync(
                                conn,
                                dialect,
                                table.SchemaName,
                                table.TableName,
                                maxRows: 50,
                                cancellationToken)
                            .ConfigureAwait(false);

                        bool tableLooksLikePermissionOnly =
                            table.NormalizedTableName.Contains("permission", StringComparison.OrdinalIgnoreCase)
                            && !table.NormalizedTableName.Contains("role", StringComparison.OrdinalIgnoreCase);
                        bool tableLooksLikeRoleEntity =
                            table.NormalizedTableName.Contains("role", StringComparison.OrdinalIgnoreCase)
                            && !table.NormalizedTableName.Contains("permission", StringComparison.OrdinalIgnoreCase)
                            && !table.NormalizedTableName.Contains("user", StringComparison.OrdinalIgnoreCase)
                            && !table.NormalizedTableName.Contains("claim", StringComparison.OrdinalIgnoreCase);

                        foreach (Dictionary<string, object?> row in rows)
                        {
                            // Skip soft-deleted identity/RBAC rows so deleted assignments are not selected as active targets.
                            bool isSoftDeleted = false;
                            foreach (KeyValuePair<string, object?> kvp in row)
                            {
                                string normCol = NormalizeIdentifier(kvp.Key);
                                if (string.Equals(normCol, "IsDeleted", StringComparison.OrdinalIgnoreCase))
                                {
                                    string? delVal = ConvertToKeyString(kvp.Value);
                                    if (string.Equals(delVal, "1", StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(delVal, "true", StringComparison.OrdinalIgnoreCase))
                                    {
                                        isSoftDeleted = true;
                                        break;
                                    }
                                }
                            }

                            if (isSoftDeleted)
                            {
                                continue;
                            }

                            if (table.IsUserTable)
                            {
                                List<string> rowTokens = [];
                                string? preferredId = null;
                                foreach (KeyValuePair<string, object?> kvp in row)
                                {
                                    string? val = ConvertToKeyString(kvp.Value);
                                    if (string.IsNullOrWhiteSpace(val))
                                    {
                                        continue;
                                    }

                                    string normCol = NormalizeIdentifier(kvp.Key);
                                    bool isIdCol = table.PrimaryKeyColumns.Any(pk => string.Equals(NormalizeIdentifier(pk), normCol, StringComparison.OrdinalIgnoreCase))
                                        || normCol.Equals("EntityId", StringComparison.OrdinalIgnoreCase)
                                        || normCol.Equals("UserGuid", StringComparison.OrdinalIgnoreCase);
                                    bool isIdentityCol = isIdCol
                                        || normCol.Equals("UserName", StringComparison.OrdinalIgnoreCase)
                                        || normCol.Equals("Email", StringComparison.OrdinalIgnoreCase)
                                        || normCol.Equals("EmailAddress", StringComparison.OrdinalIgnoreCase)
                                        || normCol.Equals("AccountHandle", StringComparison.OrdinalIgnoreCase);

                                    if (isIdCol && (preferredId is null || Guid.TryParse(val, out _)))
                                    {
                                        preferredId = val;
                                    }

                                    if (isIdentityCol)
                                    {
                                        rowTokens.Add(val);
                                    }
                                }

                                bool belongsToCaller = rowTokens.Any(t => callerIdentityTokens.Contains(t));
                                if (!belongsToCaller)
                                {
                                    if (!string.IsNullOrWhiteSpace(preferredId)
                                        && !foreignUserIds.Any(id => string.Equals(id, preferredId, StringComparison.OrdinalIgnoreCase)))
                                    {
                                        foreignUserIds.Add(preferredId);
                                    }

                                    foreach (string tok in rowTokens)
                                    {
                                        if (tok.Length >= 3 || Guid.TryParse(tok, out _))
                                        {
                                            foreignUserTokens.Add(tok);
                                        }
                                    }
                                }
                            }
                            else if (table.IsRbacTable)
                            {
                                string? preferredId = null;
                                string? rowRoleFkVal = null;
                                string? rowUserFkVal = null;

                                foreach (KeyValuePair<string, object?> kvp in row)
                                {
                                    string? val = ConvertToKeyString(kvp.Value);
                                    if (string.IsNullOrWhiteSpace(val))
                                    {
                                        continue;
                                    }

                                    string normCol = NormalizeIdentifier(kvp.Key);
                                    if (table.PrimaryKeyColumns.Any(pk => string.Equals(NormalizeIdentifier(pk), normCol, StringComparison.OrdinalIgnoreCase))
                                        || normCol.Equals("EntityId", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (preferredId is null || Guid.TryParse(val, out _))
                                        {
                                            preferredId = val;
                                        }
                                    }

                                    if (normCol.Contains("Role", StringComparison.OrdinalIgnoreCase)
                                        && (normCol.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                                            || normCol.EndsWith("Guid", StringComparison.OrdinalIgnoreCase)))
                                    {
                                        rowRoleFkVal ??= val;
                                        rbacReferenceCounts[val] = rbacReferenceCounts.TryGetValue(val, out int c) ? c + 1 : 1;
                                    }
                                    else if (normCol.Contains("User", StringComparison.OrdinalIgnoreCase)
                                             && (normCol.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                                                 || normCol.EndsWith("Guid", StringComparison.OrdinalIgnoreCase)))
                                    {
                                        rowUserFkVal ??= val;
                                        userReferenceCounts[val] = userReferenceCounts.TryGetValue(val, out int c) ? c + 1 : 1;
                                    }
                                }

                                // Structural user-role join table row (carries BOTH Role*Id and User*Id, e.g. MUserRole,
                                // AspNetUserRoles): directly add the referenced RoleId at highest priority so endpoints
                                // like GET role-users/{roleId} ALWAYS try roles that actually have active users first!
                                if (!string.IsNullOrWhiteSpace(rowRoleFkVal) && !string.IsNullOrWhiteSpace(rowUserFkVal))
                                {
                                    userRoleJoinCounts[rowRoleFkVal] = userRoleJoinCounts.TryGetValue(rowRoleFkVal, out int urc) ? urc + 1 : 1;
                                    rbacCandidateSources[rowRoleFkVal] = "UserRoleJoinTable";
                                    if (!rbacEntityIds.Any(id => string.Equals(id, rowRoleFkVal, StringComparison.OrdinalIgnoreCase)))
                                    {
                                        rbacEntityIds.Add(rowRoleFkVal);
                                    }
                                }
                                else if (!string.IsNullOrWhiteSpace(rowRoleFkVal))
                                {
                                    roleTableIds.Add(rowRoleFkVal);
                                    rbacCandidateSources.TryAdd(rowRoleFkVal, "RbacRoleJoinTable");
                                    if (!rbacEntityIds.Any(id => string.Equals(id, rowRoleFkVal, StringComparison.OrdinalIgnoreCase)))
                                    {
                                        rbacEntityIds.Add(rowRoleFkVal);
                                    }
                                }

                                // Only add table PK to rbacEntityIds when it is a role entity or non-permission RBAC entity
                                // (never flood roleId probes with pure permission-definition row PKs).
                                if (!tableLooksLikePermissionOnly
                                    && !string.IsNullOrWhiteSpace(preferredId)
                                    && !rbacEntityIds.Any(id => string.Equals(id, preferredId, StringComparison.OrdinalIgnoreCase)))
                                {
                                    rbacEntityIds.Add(preferredId);
                                    if (tableLooksLikeRoleEntity)
                                    {
                                        roleTableIds.Add(preferredId);
                                        rbacCandidateSources.TryAdd(preferredId, "RbacRoleTable");
                                    }
                                    else
                                    {
                                        rbacCandidateSources.TryAdd(preferredId, "RbacTable");
                                    }
                                }
                            }
                        }
                    }
                }
                finally
                {
                    if (openedHere && conn.State == ConnectionState.Open)
                    {
                        await conn.CloseAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[SecurityEntityOwnershipResolver] Could not read foreign user/RBAC samples from '{DbContextType}': {Message}",
                    group.Key.Name,
                    ex.Message);
            }
        }

        if (rbacEntityIds.Count > 1)
        {
            rbacEntityIds = rbacEntityIds
                .OrderByDescending(id => userRoleJoinCounts.TryGetValue(id, out int urCount) ? urCount : 0)
                .ThenByDescending(id => roleTableIds.Contains(id) ? 1 : 0)
                .ThenByDescending(id => rbacReferenceCounts.TryGetValue(id, out int count) ? count : 0)
                .ToList();
        }

        if (userReferenceCounts.Count > 0 && foreignUserIds.Count > 1)
        {
            foreignUserIds = foreignUserIds
                .OrderByDescending(id => userReferenceCounts.TryGetValue(id, out int count) ? count : 0)
                .ToList();
        }

        return (foreignUserIds, foreignUserTokens, rbacEntityIds, rbacCandidateSources);
    }

    private static bool InheritsIdentityType(Type clrType, string identityTypeName)
    {
        Type? cur = clrType;
        while (cur is not null && cur != typeof(object))
        {
            if (cur.Namespace?.StartsWith("Microsoft.AspNetCore.Identity", StringComparison.Ordinal) == true)
            {
                string rawName = cur.Name;
                int genericTick = rawName.IndexOf('`');
                string simpleName = genericTick >= 0 ? rawName[..genericTick] : rawName;
                if (string.Equals(simpleName, identityTypeName, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            cur = cur.BaseType;
        }

        return false;
    }

    private static List<Type> DiscoverDbContextTypes(IServiceProvider services)
    {
        List<Type> result = [];
        SecurityHostServiceDescriptorSnapshot? snapshot = services.GetService<SecurityHostServiceDescriptorSnapshot>();
        if (snapshot is not null)
        {
            foreach (ServiceDescriptor sd in snapshot.Descriptors)
            {
                Type? candidate = sd.ServiceType;
                if (candidate is null)
                {
                    continue;
                }

                if (typeof(DbContext).IsAssignableFrom(candidate)
                    && !candidate.IsAbstract
                    && !result.Contains(candidate))
                {
                    result.Add(candidate);
                }
                else if (candidate.IsGenericType
                    && candidate.GetGenericTypeDefinition() == typeof(DbContextOptions<>))
                {
                    Type ctxType = candidate.GetGenericArguments()[0];
                    if (typeof(DbContext).IsAssignableFrom(ctxType)
                        && !ctxType.IsAbstract
                        && !result.Contains(ctxType))
                    {
                        result.Add(ctxType);
                    }
                }
            }
        }

        Muonroi.SecurityTesting.Internal.RegisteredHostServiceCatalog? catalog =
            services.GetService<Muonroi.SecurityTesting.Internal.RegisteredHostServiceCatalog>();
        if (catalog is not null)
        {
            foreach (Type ctxType in catalog.DbContextTypes)
            {
                if (typeof(DbContext).IsAssignableFrom(ctxType)
                    && !ctxType.IsAbstract
                    && !result.Contains(ctxType))
                {
                    result.Add(ctxType);
                }
            }
        }

        return result;
    }

    private static List<Type> DiscoverLoadedDbContextTypes()
    {
        List<Type> result = [];
        foreach (System.Reflection.Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic)
            {
                continue;
            }

            string? asmName = assembly.GetName().Name;
            if (asmName is not null
                && (asmName.StartsWith("System.", StringComparison.Ordinal)
                    || asmName.StartsWith("Microsoft.", StringComparison.Ordinal)
                    || asmName.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (System.Reflection.ReflectionTypeLoadException ex)
            {
                types = [.. ex.Types.OfType<Type>()];
            }

            foreach (Type type in types)
            {
                if (!type.IsAbstract
                    && !type.ContainsGenericParameters
                    && typeof(DbContext).IsAssignableFrom(type))
                {
                    result.Add(type);
                }
            }
        }

        return result;
    }

    private static Type? DiscoverGenericServiceArgType(
        IServiceProvider services,
        string genericTypeName,
        string namespacePrefix)
    {
        SecurityHostServiceDescriptorSnapshot? snapshot = services.GetService<SecurityHostServiceDescriptorSnapshot>();
        if (snapshot is null)
        {
            return null;
        }

        foreach (ServiceDescriptor sd in snapshot.Descriptors)
        {
            Type? svc = sd.ServiceType;
            if (svc is not null
                && svc.IsGenericType
                && string.Equals(svc.Name, genericTypeName, StringComparison.Ordinal)
                && svc.Namespace?.StartsWith(namespacePrefix, StringComparison.Ordinal) == true)
            {
                return svc.GetGenericArguments()[0];
            }
        }

        return null;
    }

    private static async Task<List<Dictionary<string, object?>>> ReadRowsLimitedAsync(
        DbConnection conn,
        SqlDialect dialect,
        string? schemaName,
        string tableName,
        int maxRows,
        CancellationToken cancellationToken)
    {
        List<Dictionary<string, object?>> rows = [];
        string qualified = FormatQualifiedTable(schemaName, tableName, dialect);
        using DbCommand cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT * FROM {qualified}";
        using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (rows.Count < maxRows && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            Dictionary<string, object?> row = new(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
                    ? null
                    : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    private static async Task<string?> ReadSingleColumnValueAsync(
        DbConnection conn,
        SqlDialect dialect,
        string? schemaName,
        string tableName,
        string selectColumn,
        string whereColumn,
        string whereValue,
        CancellationToken cancellationToken)
    {
        string qualified = FormatQualifiedTable(schemaName, tableName, dialect);
        using DbCommand cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {QuoteIdent(selectColumn, dialect)} FROM {qualified} WHERE {QuoteIdent(whereColumn, dialect)} = @k";
        AddParameter(cmd, "@k", whereValue);
        object? scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return ConvertToKeyString(scalar);
    }

    private static string? TryReadFirstColumnValue(
        IReadOnlyDictionary<string, string?>? columnValues,
        IReadOnlyList<string> columnNames)
    {
        foreach (string col in columnNames)
        {
            string? val = TryReadColumnValue(columnValues, col);
            if (!string.IsNullOrWhiteSpace(val))
            {
                return val;
            }
        }

        return null;
    }

    private static string? TryReadColumnValue(
        IReadOnlyDictionary<string, string?>? columnValues,
        string columnName)
    {
        if (columnValues is null || columnValues.Count == 0 || string.IsNullOrWhiteSpace(columnName))
        {
            return null;
        }

        if (columnValues.TryGetValue(columnName, out string? exact) && !string.IsNullOrWhiteSpace(exact))
        {
            return exact.Trim();
        }

        string norm = NormalizeIdentifier(columnName);
        foreach ((string k, string? v) in columnValues)
        {
            if (!string.IsNullOrWhiteSpace(v)
                && string.Equals(NormalizeIdentifier(k), norm, StringComparison.OrdinalIgnoreCase))
            {
                return v.Trim();
            }
        }

        return null;
    }

    private static bool AreDbValuesEqual(object? left, object? right)
    {
        bool leftNull = left is null || left == DBNull.Value;
        bool rightNull = right is null || right == DBNull.Value;
        if (leftNull && rightNull)
        {
            return true;
        }

        if (leftNull || rightNull)
        {
            return false;
        }

        if (left is byte[] lb && right is byte[] rb)
        {
            return lb.AsSpan().SequenceEqual(rb);
        }

        return Equals(left, right)
               || string.Equals(ConvertToKeyString(left), ConvertToKeyString(right), StringComparison.Ordinal);
    }

    private static string? ConvertToKeyString(object? value)
    {
        if (value is null || value == DBNull.Value)
        {
            return null;
        }

        return value switch
        {
            string s => s.Trim(),
            Guid g => g.ToString(),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture)?.Trim(),
            _ => value.ToString()?.Trim()
        };
    }

    private static string? TrimOrNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static string NormalizeIdentifier(string identifier)
    {
        string trimmed = identifier.Trim().Trim('"', '[', ']', '`');
        int dot = trimmed.LastIndexOf('.');
        return dot >= 0 ? trimmed[(dot + 1)..].Trim('"', '[', ']', '`') : trimmed;
    }

    private enum SqlDialect
    {
        AnsiQuoted,
        SqlServer,
        MySql
    }

    private static SqlDialect DetectDialect(DbConnection conn)
    {
        string typeName = conn.GetType().Name;
        if (typeName.Contains("SqlConnection", StringComparison.OrdinalIgnoreCase)
            && !typeName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)
            && !typeName.Contains("MySql", StringComparison.OrdinalIgnoreCase))
        {
            return SqlDialect.SqlServer;
        }

        if (typeName.Contains("MySql", StringComparison.OrdinalIgnoreCase))
        {
            return SqlDialect.MySql;
        }

        return SqlDialect.AnsiQuoted;
    }

    private static string QuoteIdent(string ident, SqlDialect dialect)
        => dialect switch
        {
            SqlDialect.SqlServer => $"[{ident.Replace("]", "]]", StringComparison.Ordinal)}]",
            SqlDialect.MySql => $"`{ident.Replace("`", "``", StringComparison.Ordinal)}`",
            _ => $"\"{ident.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
        };

    private static string FormatQualifiedTable(string? schema, string table, SqlDialect dialect)
        => string.IsNullOrWhiteSpace(schema)
            ? QuoteIdent(table, dialect)
            : $"{QuoteIdent(schema, dialect)}.{QuoteIdent(table, dialect)}";

    private static void AddParameter(DbCommand cmd, string name, object? value)
    {
        DbParameter p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }
}
