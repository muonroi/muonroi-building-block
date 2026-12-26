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
    IReadOnlyList<string> PrivilegeColumnNames)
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
/// Authoritative, zero-hardcoded-table-name owner resolver built from EF Core <see cref="IModel"/> foreign keys
/// (hops 0..4), pre-attack DB snapshots, and 2-pair empirical corroboration (Aspect 2 — Step 2).
/// Shared across OSS (<see cref="FlowDataStateOracle"/>, <see cref="CrossTenantVerdictGate"/>,
/// <see cref="CombinatorialFlowMatrixRunner"/>) and Enterprise (<c>PrivilegeEscalationAndImpersonationPack</c>,
/// <c>StatefulCrudAttackRunner</c>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class SecurityEntityOwnershipResolver
{
    private const int MaxOwnershipHops = 4;
    private const int MaxPreSnapshotRowsPerTable = 512;

    private static readonly ConditionalWeakTable<IServiceProvider, SecurityEntityOwnershipResolver> Cache = new();

    private static readonly Regex InsertColumnListRegex = new(
        @"\bINSERT\s+(?:OR\s+\w+\s+)?INTO\s+(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\s*\((?<cols>[^)]+)\)\s*VALUES\s*\((?<vals>[^)]+)\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SqlOrAfterWhereRegex = new(
        @"\bWHERE\b[\s\S]*?\bOR\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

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
    /// Detects whether an attacker's <c>SELECT</c> SQL statements on <paramref name="tableOrEntityName"/>
    /// positively filtered by the table's EF-model owner FK column equal to <paramref name="callerUserId"/>
    /// combined with an <c>OR</c> visibility branch (e.g. <c>WHERE AppUserId = @userId OR IsGlobal = 1</c>),
    /// proving the endpoint checks caller ownership and explicitly exposes shared rows.
    /// Zero hardcoded column names.
    /// </summary>
    public bool HasCallerOwnershipFilterWithSharedVisibilityBranch(
        string? tableOrEntityName,
        IReadOnlyList<SqlStatementEvidenceRecord>? observedStatements,
        string? callerUserId)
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

        string trimmedCaller = callerUserId.Trim();
        foreach (SqlStatementEvidenceRecord stmt in observedStatements)
        {
            if (!stmt.IsProbeAttributed
                || !string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(stmt.CommandText))
            {
                continue;
            }

            bool referencesTable = string.Equals(NormalizeIdentifier(stmt.TableName), info.NormalizedTableName, StringComparison.OrdinalIgnoreCase)
                || stmt.TablesReferenced.Any(t => string.Equals(NormalizeIdentifier(t), info.NormalizedTableName, StringComparison.OrdinalIgnoreCase));
            if (!referencesTable)
            {
                continue;
            }

            bool hasCallerFkEquality = stmt.WherePredicates.Any(p =>
                !p.IsEmptyOrNull
                && !string.IsNullOrWhiteSpace(p.Value)
                && string.Equals(p.Value.Trim(), trimmedCaller, StringComparison.OrdinalIgnoreCase)
                && info.DirectUserFkColumns.Any(fk => string.Equals(NormalizeIdentifier(fk), NormalizeIdentifier(p.ColumnName), StringComparison.OrdinalIgnoreCase)));

            if (hasCallerFkEquality && SqlOrAfterWhereRegex.IsMatch(stmt.CommandText))
            {
                return true;
            }
        }

        return false;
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
            try
            {
                using IServiceScope fallbackScope = scopeFactory.CreateScope();
                foreach (Type candidateDbType in DiscoverLoadedDbContextTypes())
                {
                    if (indexed.Contains(candidateDbType))
                    {
                        continue;
                    }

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
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[SecurityEntityOwnershipResolver] Could not inspect fallback loaded DbContexts: {Message}",
                    ex.Message);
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

        foreach (IEntityType entity in mappedEntities)
        {
            Type clr = entity.ClrType;
            string normTable = NormalizeIdentifier(entity.GetTableName() ?? string.Empty);

            if ((registeredUserClrType is not null && clr == registeredUserClrType)
                || InheritsIdentityType(clr, "IdentityUser")
                || (extraUserTableNames is not null && extraUserTableNames.Contains(normTable)))
            {
                userEntities.Add(entity);
                continue;
            }

            if ((registeredRoleClrType is not null && clr == registeredRoleClrType)
                || InheritsIdentityType(clr, "IdentityRole")
                || InheritsIdentityType(clr, "IdentityUserRole")
                || InheritsIdentityType(clr, "IdentityUserClaim")
                || InheritsIdentityType(clr, "IdentityRoleClaim"))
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

                List<string> privilegeCols = [];
                if (isUser)
                {
                    foreach (IProperty prop in entity.GetProperties())
                    {
                        string colName = prop.GetColumnName(storeId) ?? prop.Name;
                        if (IsPrivilegeColumnName(colName))
                        {
                            privilegeCols.Add(colName);
                        }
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
                    privilegeCols);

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

    internal static string NormalizeIdentifier(string identifier)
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
