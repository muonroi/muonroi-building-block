using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Metadata;
using Muonroi.SecurityTesting.Hosting;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Structural grant path connecting a user table to a self-referencing tree node table.
/// </summary>
public enum TreeScopedGrantKind
{
    /// <summary>Direct FK column on the user table pointing to a start node in the tree (<c>User.StartNodeId -&gt; Node.Id</c>).</summary>
    UserColumnToNode = 0,

    /// <summary>Join table connecting user directly to granted root nodes (<c>User &lt;-&gt; Node</c>).</summary>
    UserJoinToNode = 1,

    /// <summary>User belongs to a group (via join table or direct FK), and the group table has a FK column pointing to a start node (<c>User -&gt; Group.StartNodeId -&gt; Node.Id</c>).</summary>
    UserGroupColumnToNode = 2,

    /// <summary>User belongs to a group (via join table or direct FK), and a join table links the group to granted root nodes (<c>User -&gt; Group &lt;-&gt; Node</c>).</summary>
    UserGroupJoinToNode = 3
}

/// <summary>
/// Structural metadata describing a tree-scoped resource hierarchy (<c>user -&gt; [group -&gt;] granted root -&gt; descendants</c>)
/// discovered from EF Core <see cref="IModel"/> foreign keys or read-only database schema FK introspection
/// (<c>PRAGMA foreign_key_list</c>, <c>sys.foreign_keys</c>, <c>information_schema</c>).
/// </summary>
public sealed record TreeScopedMembershipInfo(
    Type? DbContextType,
    TreeScopedGrantKind GrantKind,
    string DiscoverySource,
    string UserTableName,
    string? UserSchemaName,
    string UserPkColumn,
    string TreeNodeTableName,
    string? TreeNodeSchemaName,
    string TreeNodePkColumn,
    string TreeNodeParentFkColumn,
    string GrantSourceTableName,
    string? GrantSourceSchemaName,
    string GrantTargetNodeFkColumn,
    string? UserToGroupJoinTableName = null,
    string? UserToGroupJoinSchemaName = null,
    string? UserToGroupUserFkColumn = null,
    string? UserToGroupGroupFkColumn = null,
    string? GroupTableName = null,
    string? GroupSchemaName = null,
    string? GroupPkColumn = null,
    string? GroupGrantGroupFkColumn = null,
    string? UserDirectGroupFkColumn = null,
    string? UserJoinUserFkColumn = null,
    IReadOnlyList<TreeScopedDescendantTableInfo>? DescendantTables = null);

/// <summary>
/// A non-tree table whose rows reference a tree-scoped node table via a 1..4 hop FK chain
/// (for example <c>Document -&gt; FolderNode</c> or <c>ContentVersion -&gt; ContentNode</c>).
/// </summary>
public sealed record TreeScopedDescendantTableInfo(
    string TableName,
    string? SchemaName,
    string PrimaryKeyColumn,
    int DepthFromTreeNode,
    IReadOnlyList<EntityOwnershipFkHop> ChainToTreeNode);

public sealed partial class SecurityEntityOwnershipResolver
{
    private const int MaxTreeClosureDepth = 16;
    private const int MaxTreeClosureNodes = 10_000;

    private readonly List<TreeScopedMembershipInfo> _treeScopedMemberships = [];

    /// <summary>Gets a value indicating whether at least one EF Core tree-scoped hierarchy was discovered.</summary>
    public bool HasTreeScopedMemberships
    {
        get
        {
            lock (_sync)
            {
                return _treeScopedMemberships.Count > 0;
            }
        }
    }

    /// <summary>Returns all tree-scoped membership chains discovered from EF Core <see cref="IModel"/>.</summary>
    public IReadOnlyList<TreeScopedMembershipInfo> GetAllTreeScopedMemberships()
    {
        lock (_sync)
        {
            return [.. _treeScopedMemberships];
        }
    }

    /// <summary>
    /// Reads live database rows from tree-scoped node tables and their FK child tables where the row's ancestor
    /// lies in <c>VictimSubtree \ AttackerSubtree</c> (bounded BFS: max depth 16, max 10,000 rows).
    /// Uses EF Core <see cref="IModel"/> tree chains first, and falls back to read-only database schema FK
    /// introspection (<c>PRAGMA foreign_key_list</c>, <c>sys.foreign_keys</c>, <c>information_schema</c>) when
    /// EF Core exposes no tree-scoped foreign keys. Suppressed from probe SQL attribution.
    /// </summary>
    public async Task<IReadOnlyList<MembershipTargetRowSample>> ReadVictimOnlyTreeScopedRowsAsync(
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

        IReadOnlyList<TreeScopedMembershipInfo> efChains = GetAllTreeScopedMemberships();
        List<MembershipTargetRowSample> samples = [];
        HashSet<string> seenSampleKeys = new(StringComparer.OrdinalIgnoreCase);

        IServiceScopeFactory? scopeFactory = services.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return samples;
        }

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();

        // Path 1: EF Core IModel discovered tree chains.
        if (efChains.Count > 0)
        {
            foreach (IGrouping<Type?, TreeScopedMembershipInfo> ctxGroup in efChains.GroupBy(static c => c.DbContextType))
            {
                if (ctxGroup.Key is null)
                {
                    continue;
                }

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
                        foreach (TreeScopedMembershipInfo chain in ctxGroup)
                        {
                            IReadOnlyList<MembershipTargetRowSample> chainSamples =
                                await CollectVictimOnlyRowsForTreeChainAsync(
                                        conn,
                                        dialect,
                                        chain,
                                        victimIdentityTokens,
                                        attackerIdentityTokens,
                                        maxRowsPerTable,
                                        cancellationToken)
                                    .ConfigureAwait(false);

                            AddUniqueMembershipSamples(samples, seenSampleKeys, chainSamples);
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
                        "[SecurityEntityOwnershipResolver] Could not read EF tree-scoped rows for DbContext '{DbContext}': {Message}",
                        ctxGroup.Key.Name,
                        ex.Message);
                }
            }

            if (samples.Count > 0)
            {
                return samples;
            }
        }

        // Path 2: Read-only DB-schema FK fallback when EF Core IModel exposed no tree chains (e.g. Dapper/NPoco/raw SQL).
        HashSet<string> userTableHints = new(UserTableNames, StringComparer.OrdinalIgnoreCase);
        List<Type> dbContextTypes = DiscoverDbContextTypes(services);
        if (dbContextTypes.Count == 0)
        {
            dbContextTypes = DiscoverLoadedDbContextTypes();
        }

        HashSet<string> inspectedConnectionKeys = new(StringComparer.OrdinalIgnoreCase);
        foreach (Type dbContextType in dbContextTypes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(dbContextType) is not DbContext dbContext)
                {
                    continue;
                }

                DbConnection conn = dbContext.Database.GetDbConnection();
                string connKey = $"{conn.GetType().FullName}|{conn.DataSource}|{conn.Database}";
                if (!inspectedConnectionKeys.Add(connKey))
                {
                    continue;
                }

                IReadOnlyList<MembershipTargetRowSample> fallbackSamples =
                    await ReadVictimOnlyTreeScopedRowsFromConnectionAsync(
                            conn,
                            victimIdentityTokens,
                            attackerIdentityTokens,
                            userTableHints,
                            maxRowsPerTable,
                            cancellationToken)
                        .ConfigureAwait(false);

                AddUniqueMembershipSamples(samples, seenSampleKeys, fallbackSamples);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[SecurityEntityOwnershipResolver] DB-schema FK fallback skipped DbContext '{DbContext}': {Message}",
                    dbContextType.Name,
                    ex.Message);
            }
        }

        // Also check direct DbConnection registrations when no DbContext exists in DI (e.g. pure Dapper/NPoco host).
        if (samples.Count == 0)
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService<DbConnection>() is DbConnection directConn)
                {
                    string connKey = $"{directConn.GetType().FullName}|{directConn.DataSource}|{directConn.Database}";
                    if (inspectedConnectionKeys.Add(connKey))
                    {
                        IReadOnlyList<MembershipTargetRowSample> directSamples =
                            await ReadVictimOnlyTreeScopedRowsFromConnectionAsync(
                                    directConn,
                                    victimIdentityTokens,
                                    attackerIdentityTokens,
                                    userTableHints,
                                    maxRowsPerTable,
                                    cancellationToken)
                                .ConfigureAwait(false);

                        AddUniqueMembershipSamples(samples, seenSampleKeys, directSamples);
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
                    "[SecurityEntityOwnershipResolver] DB-schema FK fallback skipped direct DbConnection: {Message}",
                    ex.Message);
            }
        }

        return samples;
    }

    /// <summary>
    /// Discovers tree-scoped hierarchies (<c>user -&gt; [group -&gt;] granted root -&gt; descendants</c>) directly from
    /// live read-only database schema foreign keys (<c>PRAGMA foreign_key_list</c> on SQLite, <c>sys.foreign_keys</c>
    /// on SQL Server, <c>information_schema</c> on PostgreSQL) and returns victim-only descendant rows
    /// (<c>VictimSubtree \ AttackerSubtree</c>, bounded BFS max depth 16, max 10,000 rows).
    /// </summary>
    public async Task<IReadOnlyList<MembershipTargetRowSample>> ReadVictimOnlyTreeScopedRowsFromConnectionAsync(
        DbConnection connection,
        IReadOnlySet<string> victimIdentityTokens,
        IReadOnlySet<string> attackerIdentityTokens,
        IReadOnlySet<string>? userTableHints = null,
        int maxRowsPerTable = 4,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (victimIdentityTokens is null
            || victimIdentityTokens.Count == 0
            || maxRowsPerTable <= 0)
        {
            return [];
        }

        List<MembershipTargetRowSample> samples = [];
        HashSet<string> seenSampleKeys = new(StringComparer.OrdinalIgnoreCase);

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();
        bool openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            SqlDialect dialect = DetectDialect(connection);
            IReadOnlyList<TreeScopedMembershipInfo> chains = await DiscoverTreeScopedMembershipsFromDatabaseSchemaAsync(
                    connection,
                    dialect,
                    victimIdentityTokens,
                    attackerIdentityTokens,
                    userTableHints,
                    cancellationToken)
                .ConfigureAwait(false);

            foreach (TreeScopedMembershipInfo chain in chains)
            {
                IReadOnlyList<MembershipTargetRowSample> chainSamples =
                    await CollectVictimOnlyRowsForTreeChainAsync(
                            connection,
                            dialect,
                            chain,
                            victimIdentityTokens,
                            attackerIdentityTokens,
                            maxRowsPerTable,
                            cancellationToken)
                        .ConfigureAwait(false);

                AddUniqueMembershipSamples(samples, seenSampleKeys, chainSamples);
            }
        }
        finally
        {
            if (openedHere && connection.State == ConnectionState.Open)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }

        return samples;
    }

    private sealed record SchemaTableMetadata(
        string TableName,
        string NormalizedTableName,
        string? SchemaName,
        IReadOnlyList<string> PrimaryKeyColumns,
        IReadOnlyList<string> AllColumns);

    private sealed record SchemaForeignKeyEdge(
        string DependentTableName,
        string NormalizedDependentTableName,
        string? DependentSchemaName,
        string DependentColumn,
        string PrincipalTableName,
        string NormalizedPrincipalTableName,
        string? PrincipalSchemaName,
        string PrincipalColumn);

    private void IndexTreeScopedMembershipsFromEfModel(
        Type dbContextType,
        List<IEntityType> mappedEntities,
        HashSet<IEntityType> userEntities,
        HashSet<IEntityType> rbacEntities)
    {
        List<SchemaTableMetadata> tables = [];
        List<SchemaForeignKeyEdge> edges = [];
        HashSet<string> userTableNorms = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> rbacTableNorms = new(StringComparer.OrdinalIgnoreCase);

        foreach (IEntityType entity in mappedEntities)
        {
            string? tableName = entity.GetTableName();
            if (string.IsNullOrWhiteSpace(tableName))
            {
                continue;
            }

            string normTable = NormalizeIdentifier(tableName);
            string? schema = entity.GetSchema();
            StoreObjectIdentifier store = StoreObjectIdentifier.Table(tableName, schema);

            List<string> pkCols = entity.FindPrimaryKey()?.Properties
                .Select(p => p.GetColumnName(store) ?? p.Name)
                .ToList() ?? [];
            List<string> allCols = entity.GetProperties()
                .Select(p => p.GetColumnName(store) ?? p.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            tables.Add(new SchemaTableMetadata(tableName, normTable, schema, pkCols, allCols));

            if (userEntities.Contains(entity))
            {
                userTableNorms.Add(normTable);
            }
            else if (rbacEntities.Contains(entity))
            {
                rbacTableNorms.Add(normTable);
            }

            foreach (IForeignKey fk in entity.GetForeignKeys())
            {
                if (fk.Properties.Count != 1 || fk.PrincipalKey.Properties.Count != 1)
                {
                    continue;
                }

                string? principalTable = fk.PrincipalEntityType.GetTableName();
                if (string.IsNullOrWhiteSpace(principalTable))
                {
                    continue;
                }

                string? principalSchema = fk.PrincipalEntityType.GetSchema();
                StoreObjectIdentifier principalStore = StoreObjectIdentifier.Table(principalTable, principalSchema);
                string depCol = fk.Properties[0].GetColumnName(store) ?? fk.Properties[0].Name;
                string prinCol = fk.PrincipalKey.Properties[0].GetColumnName(principalStore) ?? fk.PrincipalKey.Properties[0].Name;

                edges.Add(new SchemaForeignKeyEdge(
                    tableName,
                    normTable,
                    schema,
                    depCol,
                    principalTable,
                    NormalizeIdentifier(principalTable),
                    principalSchema,
                    prinCol));
            }
        }

        IReadOnlyList<TreeScopedMembershipInfo> discovered = BuildTreeScopedMembershipsFromGraph(
            dbContextType,
            discoverySource: "EfCoreModel",
            tables,
            edges,
            userTableNorms,
            rbacTableNorms);

        foreach (TreeScopedMembershipInfo chain in discovered)
        {
            if (!_treeScopedMemberships.Any(existing =>
                string.Equals(existing.TreeNodeTableName, chain.TreeNodeTableName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.GrantSourceTableName, chain.GrantSourceTableName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.GrantTargetNodeFkColumn, chain.GrantTargetNodeFkColumn, StringComparison.OrdinalIgnoreCase)
                && existing.GrantKind == chain.GrantKind))
            {
                _treeScopedMemberships.Add(chain);
            }
        }
    }

    private static IReadOnlyList<TreeScopedMembershipInfo> BuildTreeScopedMembershipsFromGraph(
        Type? dbContextType,
        string discoverySource,
        IReadOnlyList<SchemaTableMetadata> tables,
        IReadOnlyList<SchemaForeignKeyEdge> edges,
        IReadOnlySet<string> userTableNorms,
        IReadOnlySet<string> rbacTableNorms)
    {
        if (tables.Count == 0 || edges.Count == 0 || userTableNorms.Count == 0)
        {
            return [];
        }

        Dictionary<string, SchemaTableMetadata> tableByNorm = new(StringComparer.OrdinalIgnoreCase);
        foreach (SchemaTableMetadata t in tables)
        {
            tableByNorm.TryAdd(t.NormalizedTableName, t);
        }

        // Step 1: Identify self-referencing tree node tables (Node.ParentFk -> Node.Pk where ParentFk != Pk).
        List<(SchemaTableMetadata NodeTable, SchemaForeignKeyEdge SelfFk)> selfRefTables = [];
        foreach (SchemaForeignKeyEdge edge in edges)
        {
            if (!string.Equals(edge.NormalizedDependentTableName, edge.NormalizedPrincipalTableName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(edge.DependentColumn, edge.PrincipalColumn, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (userTableNorms.Contains(edge.NormalizedDependentTableName)
                || rbacTableNorms.Contains(edge.NormalizedDependentTableName))
            {
                continue;
            }

            if (tableByNorm.TryGetValue(edge.NormalizedDependentTableName, out SchemaTableMetadata? nodeTable)
                && nodeTable.PrimaryKeyColumns.Count == 1)
            {
                selfRefTables.Add((nodeTable, edge));
            }
        }

        if (selfRefTables.Count == 0)
        {
            return [];
        }

        Dictionary<string, List<SchemaForeignKeyEdge>> outgoingByDep = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<SchemaForeignKeyEdge>> incomingByPrin = new(StringComparer.OrdinalIgnoreCase);
        foreach (SchemaForeignKeyEdge edge in edges)
        {
            if (!outgoingByDep.TryGetValue(edge.NormalizedDependentTableName, out List<SchemaForeignKeyEdge>? outList))
            {
                outList = [];
                outgoingByDep[edge.NormalizedDependentTableName] = outList;
            }

            outList.Add(edge);

            if (!string.Equals(edge.NormalizedDependentTableName, edge.NormalizedPrincipalTableName, StringComparison.OrdinalIgnoreCase))
            {
                if (!incomingByPrin.TryGetValue(edge.NormalizedPrincipalTableName, out List<SchemaForeignKeyEdge>? inList))
                {
                    inList = [];
                    incomingByPrin[edge.NormalizedPrincipalTableName] = inList;
                }

                inList.Add(edge);
            }
        }

        List<TreeScopedMembershipInfo> results = [];

        foreach ((SchemaTableMetadata nodeTable, SchemaForeignKeyEdge selfFk) in selfRefTables)
        {
            string normNode = nodeTable.NormalizedTableName;
            string nodePk = nodeTable.PrimaryKeyColumns[0];

            // Discover all non-user/non-self descendant tables pointing into this tree node (1..4 hops).
            HashSet<string> grantTableNormsToExclude = new(StringComparer.OrdinalIgnoreCase);
            List<TreeScopedMembershipInfo> chainsForNode = [];

            foreach (string userNorm in userTableNorms)
            {
                if (!tableByNorm.TryGetValue(userNorm, out SchemaTableMetadata? userTable)
                    || userTable.PrimaryKeyColumns.Count != 1)
                {
                    continue;
                }

                string userPk = userTable.PrimaryKeyColumns[0];

                // Case A: User table has a direct FK column to Node (e.g. User.StartContentId -> Node.Id).
                if (outgoingByDep.TryGetValue(userNorm, out List<SchemaForeignKeyEdge>? userOutEdges))
                {
                    foreach (SchemaForeignKeyEdge edge in userOutEdges)
                    {
                        if (string.Equals(edge.NormalizedPrincipalTableName, normNode, StringComparison.OrdinalIgnoreCase))
                        {
                            chainsForNode.Add(new TreeScopedMembershipInfo(
                                DbContextType: dbContextType,
                                GrantKind: TreeScopedGrantKind.UserColumnToNode,
                                DiscoverySource: discoverySource,
                                UserTableName: userTable.TableName,
                                UserSchemaName: userTable.SchemaName,
                                UserPkColumn: userPk,
                                TreeNodeTableName: nodeTable.TableName,
                                TreeNodeSchemaName: nodeTable.SchemaName,
                                TreeNodePkColumn: nodePk,
                                TreeNodeParentFkColumn: selfFk.DependentColumn,
                                GrantSourceTableName: userTable.TableName,
                                GrantSourceSchemaName: userTable.SchemaName,
                                GrantTargetNodeFkColumn: edge.DependentColumn));
                        }
                    }
                }

                // Case B: Join table linking User <-> Node directly (e.g. UserStartNode).
                foreach (SchemaTableMetadata candidateJoin in tables)
                {
                    if (userTableNorms.Contains(candidateJoin.NormalizedTableName)
                        || string.Equals(candidateJoin.NormalizedTableName, normNode, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!outgoingByDep.TryGetValue(candidateJoin.NormalizedTableName, out List<SchemaForeignKeyEdge>? jEdges)
                        || jEdges.Count < 2)
                    {
                        continue;
                    }

                    SchemaForeignKeyEdge? uEdge = jEdges.FirstOrDefault(e =>
                        string.Equals(e.NormalizedPrincipalTableName, userNorm, StringComparison.OrdinalIgnoreCase));
                    SchemaForeignKeyEdge? nEdge = jEdges.FirstOrDefault(e =>
                        string.Equals(e.NormalizedPrincipalTableName, normNode, StringComparison.OrdinalIgnoreCase));
                    if (uEdge is not null && nEdge is not null)
                    {
                        grantTableNormsToExclude.Add(candidateJoin.NormalizedTableName);
                        chainsForNode.Add(new TreeScopedMembershipInfo(
                            DbContextType: dbContextType,
                            GrantKind: TreeScopedGrantKind.UserJoinToNode,
                            DiscoverySource: discoverySource,
                            UserTableName: userTable.TableName,
                            UserSchemaName: userTable.SchemaName,
                            UserPkColumn: userPk,
                            TreeNodeTableName: nodeTable.TableName,
                            TreeNodeSchemaName: nodeTable.SchemaName,
                            TreeNodePkColumn: nodePk,
                            TreeNodeParentFkColumn: selfFk.DependentColumn,
                            GrantSourceTableName: candidateJoin.TableName,
                            GrantSourceSchemaName: candidateJoin.SchemaName,
                            GrantTargetNodeFkColumn: nEdge.DependentColumn,
                            UserJoinUserFkColumn: uEdge.DependentColumn));
                    }
                }

                // Case C & D: User -> Group (via join table or direct FK) -> Node (via Group.StartNodeFk or Group <-> Node join).
                List<(SchemaTableMetadata GroupTable, string? JoinTable, string? JoinSchema, string? JoinUserFk, string? JoinGroupFk, string? UserDirectGroupFk)>
                    userGroupLinks = DiscoverUserGroupLinks(userTable, tables, tableByNorm, outgoingByDep, userTableNorms, normNode);

                foreach ((SchemaTableMetadata groupTable, string? ugJoinTable, string? ugJoinSchema, string? ugUserFk, string? ugGroupFk, string? userDirectGroupFk)
                    in userGroupLinks)
                {
                    if (groupTable.PrimaryKeyColumns.Count != 1)
                    {
                        continue;
                    }

                    string groupNorm = groupTable.NormalizedTableName;
                    string groupPk = groupTable.PrimaryKeyColumns[0];

                    // Case C: Group has a direct FK column pointing to Node (e.g. UserGroup.StartContentId -> Node.Id).
                    if (outgoingByDep.TryGetValue(groupNorm, out List<SchemaForeignKeyEdge>? groupOutEdges))
                    {
                        foreach (SchemaForeignKeyEdge gEdge in groupOutEdges)
                        {
                            if (!string.Equals(gEdge.NormalizedPrincipalTableName, normNode, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            grantTableNormsToExclude.Add(groupNorm);
                            if (!string.IsNullOrWhiteSpace(ugJoinTable))
                            {
                                grantTableNormsToExclude.Add(NormalizeIdentifier(ugJoinTable));
                            }

                            chainsForNode.Add(new TreeScopedMembershipInfo(
                                DbContextType: dbContextType,
                                GrantKind: TreeScopedGrantKind.UserGroupColumnToNode,
                                DiscoverySource: discoverySource,
                                UserTableName: userTable.TableName,
                                UserSchemaName: userTable.SchemaName,
                                UserPkColumn: userPk,
                                TreeNodeTableName: nodeTable.TableName,
                                TreeNodeSchemaName: nodeTable.SchemaName,
                                TreeNodePkColumn: nodePk,
                                TreeNodeParentFkColumn: selfFk.DependentColumn,
                                GrantSourceTableName: groupTable.TableName,
                                GrantSourceSchemaName: groupTable.SchemaName,
                                GrantTargetNodeFkColumn: gEdge.DependentColumn,
                                UserToGroupJoinTableName: ugJoinTable,
                                UserToGroupJoinSchemaName: ugJoinSchema,
                                UserToGroupUserFkColumn: ugUserFk,
                                UserToGroupGroupFkColumn: ugGroupFk,
                                GroupTableName: groupTable.TableName,
                                GroupSchemaName: groupTable.SchemaName,
                                GroupPkColumn: groupPk,
                                UserDirectGroupFkColumn: userDirectGroupFk));
                        }
                    }

                    // Case D: Join table linking Group <-> Node (e.g. UserGroup2NodePermission / GroupStartNodes).
                    foreach (SchemaTableMetadata gnJoin in tables)
                    {
                        string gnNorm = gnJoin.NormalizedTableName;
                        if (userTableNorms.Contains(gnNorm)
                            || string.Equals(gnNorm, normNode, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(gnNorm, groupNorm, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (!outgoingByDep.TryGetValue(gnNorm, out List<SchemaForeignKeyEdge>? gnEdges)
                            || gnEdges.Count < 2)
                        {
                            continue;
                        }

                        SchemaForeignKeyEdge? gFk = gnEdges.FirstOrDefault(e =>
                            string.Equals(e.NormalizedPrincipalTableName, groupNorm, StringComparison.OrdinalIgnoreCase));
                        SchemaForeignKeyEdge? nFk = gnEdges.FirstOrDefault(e =>
                            string.Equals(e.NormalizedPrincipalTableName, normNode, StringComparison.OrdinalIgnoreCase));
                        if (gFk is null || nFk is null)
                        {
                            continue;
                        }

                        grantTableNormsToExclude.Add(gnNorm);
                        grantTableNormsToExclude.Add(groupNorm);
                        if (!string.IsNullOrWhiteSpace(ugJoinTable))
                        {
                            grantTableNormsToExclude.Add(NormalizeIdentifier(ugJoinTable));
                        }

                        chainsForNode.Add(new TreeScopedMembershipInfo(
                            DbContextType: dbContextType,
                            GrantKind: TreeScopedGrantKind.UserGroupJoinToNode,
                            DiscoverySource: discoverySource,
                            UserTableName: userTable.TableName,
                            UserSchemaName: userTable.SchemaName,
                            UserPkColumn: userPk,
                            TreeNodeTableName: nodeTable.TableName,
                            TreeNodeSchemaName: nodeTable.SchemaName,
                            TreeNodePkColumn: nodePk,
                            TreeNodeParentFkColumn: selfFk.DependentColumn,
                            GrantSourceTableName: gnJoin.TableName,
                            GrantSourceSchemaName: gnJoin.SchemaName,
                            GrantTargetNodeFkColumn: nFk.DependentColumn,
                            UserToGroupJoinTableName: ugJoinTable,
                            UserToGroupJoinSchemaName: ugJoinSchema,
                            UserToGroupUserFkColumn: ugUserFk,
                            UserToGroupGroupFkColumn: ugGroupFk,
                            GroupTableName: groupTable.TableName,
                            GroupSchemaName: groupTable.SchemaName,
                            GroupPkColumn: groupPk,
                            GroupGrantGroupFkColumn: gFk.DependentColumn,
                            UserDirectGroupFkColumn: userDirectGroupFk));
                    }
                }
            }

            if (chainsForNode.Count == 0)
            {
                continue;
            }

            IReadOnlyList<TreeScopedDescendantTableInfo> descendants = DiscoverDescendantTablesForTreeNode(
                nodeTable,
                tableByNorm,
                incomingByPrin,
                userTableNorms,
                rbacTableNorms,
                grantTableNormsToExclude);

            foreach (TreeScopedMembershipInfo chain in chainsForNode)
            {
                results.Add(chain with { DescendantTables = descendants });
            }
        }

        return results;
    }

    private static List<(SchemaTableMetadata GroupTable, string? JoinTable, string? JoinSchema, string? JoinUserFk, string? JoinGroupFk, string? UserDirectGroupFk)>
        DiscoverUserGroupLinks(
            SchemaTableMetadata userTable,
            IReadOnlyList<SchemaTableMetadata> tables,
            Dictionary<string, SchemaTableMetadata> tableByNorm,
            Dictionary<string, List<SchemaForeignKeyEdge>> outgoingByDep,
            IReadOnlySet<string> userTableNorms,
            string normNodeTable)
    {
        List<(SchemaTableMetadata, string?, string?, string?, string?, string?)> links = [];
        string userNorm = userTable.NormalizedTableName;

        // Direct FK on User -> Group (e.g. User.GroupId -> Group.Id).
        if (outgoingByDep.TryGetValue(userNorm, out List<SchemaForeignKeyEdge>? userOuts))
        {
            foreach (SchemaForeignKeyEdge uOut in userOuts)
            {
                if (userTableNorms.Contains(uOut.NormalizedPrincipalTableName)
                    || string.Equals(uOut.NormalizedPrincipalTableName, normNodeTable, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (tableByNorm.TryGetValue(uOut.NormalizedPrincipalTableName, out SchemaTableMetadata? groupTable))
                {
                    links.Add((groupTable, null, null, null, null, uOut.DependentColumn));
                }
            }
        }

        // Join table linking User <-> Group (e.g. User2UserGroup).
        foreach (SchemaTableMetadata joinCandidate in tables)
        {
            string jNorm = joinCandidate.NormalizedTableName;
            if (userTableNorms.Contains(jNorm)
                || string.Equals(jNorm, normNodeTable, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!outgoingByDep.TryGetValue(jNorm, out List<SchemaForeignKeyEdge>? jEdges) || jEdges.Count < 2)
            {
                continue;
            }

            SchemaForeignKeyEdge? uFk = jEdges.FirstOrDefault(e =>
                string.Equals(e.NormalizedPrincipalTableName, userNorm, StringComparison.OrdinalIgnoreCase));
            if (uFk is null)
            {
                continue;
            }

            foreach (SchemaForeignKeyEdge otherFk in jEdges)
            {
                if (ReferenceEquals(otherFk, uFk)
                    || userTableNorms.Contains(otherFk.NormalizedPrincipalTableName)
                    || string.Equals(otherFk.NormalizedPrincipalTableName, normNodeTable, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (tableByNorm.TryGetValue(otherFk.NormalizedPrincipalTableName, out SchemaTableMetadata? groupTable))
                {
                    links.Add((
                        groupTable,
                        joinCandidate.TableName,
                        joinCandidate.SchemaName,
                        uFk.DependentColumn,
                        otherFk.DependentColumn,
                        null));
                }
            }
        }

        return links;
    }

    private static IReadOnlyList<TreeScopedDescendantTableInfo> DiscoverDescendantTablesForTreeNode(
        SchemaTableMetadata nodeTable,
        Dictionary<string, SchemaTableMetadata> tableByNorm,
        Dictionary<string, List<SchemaForeignKeyEdge>> incomingByPrin,
        IReadOnlySet<string> userTableNorms,
        IReadOnlySet<string> rbacTableNorms,
        IReadOnlySet<string> grantTableNormsToExclude)
    {
        List<TreeScopedDescendantTableInfo> descendants = [];
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase) { nodeTable.NormalizedTableName };
        Queue<(SchemaTableMetadata Current, List<EntityOwnershipFkHop> ChainToNode)> queue = new();
        queue.Enqueue((nodeTable, []));

        while (queue.Count > 0)
        {
            (SchemaTableMetadata current, List<EntityOwnershipFkHop> chainToNode) = queue.Dequeue();
            if (chainToNode.Count >= MaxOwnershipHops)
            {
                continue;
            }

            if (!incomingByPrin.TryGetValue(current.NormalizedTableName, out List<SchemaForeignKeyEdge>? incoming))
            {
                continue;
            }

            foreach (SchemaForeignKeyEdge edge in incoming)
            {
                string childNorm = edge.NormalizedDependentTableName;
                if (userTableNorms.Contains(childNorm)
                    || rbacTableNorms.Contains(childNorm)
                    || grantTableNormsToExclude.Contains(childNorm)
                    || !visited.Add(childNorm))
                {
                    continue;
                }

                if (!tableByNorm.TryGetValue(childNorm, out SchemaTableMetadata? childMeta)
                    || childMeta.PrimaryKeyColumns.Count != 1)
                {
                    continue;
                }

                EntityOwnershipFkHop hop = new(
                    childMeta.TableName,
                    childMeta.SchemaName,
                    edge.DependentColumn,
                    current.TableName,
                    current.SchemaName,
                    edge.PrincipalColumn,
                    childMeta.PrimaryKeyColumns);

                List<EntityOwnershipFkHop> childChain = [hop, .. chainToNode];
                descendants.Add(new TreeScopedDescendantTableInfo(
                    childMeta.TableName,
                    childMeta.SchemaName,
                    childMeta.PrimaryKeyColumns[0],
                    childChain.Count,
                    childChain));

                queue.Enqueue((childMeta, childChain));
            }
        }

        return descendants;
    }

    private async Task<IReadOnlyList<TreeScopedMembershipInfo>> DiscoverTreeScopedMembershipsFromDatabaseSchemaAsync(
        DbConnection conn,
        SqlDialect dialect,
        IReadOnlySet<string> victimIdentityTokens,
        IReadOnlySet<string> attackerIdentityTokens,
        IReadOnlySet<string>? userTableHints,
        CancellationToken cancellationToken)
    {
        (List<SchemaTableMetadata> tables, List<SchemaForeignKeyEdge> edges) =
            await ReadDatabaseSchemaGraphAsync(conn, dialect, cancellationToken).ConfigureAwait(false);
        if (tables.Count == 0 || edges.Count == 0)
        {
            return [];
        }

        HashSet<string> userTableNorms = new(StringComparer.OrdinalIgnoreCase);
        if (userTableHints is not null)
        {
            foreach (string hint in userTableHints)
            {
                string norm = NormalizeIdentifier(hint);
                if (!string.IsNullOrWhiteSpace(norm))
                {
                    userTableNorms.Add(norm);
                }
            }
        }

        // If no EF user table hints matched the schema, structurally detect user tables by:
        // (1) having at least one structural identity column (PasswordHash/SecurityStamp or Email+UserName/Login), OR
        // (2) being a principal table whose PK/identity rows actually contain the live victim/attacker tokens!
        if (!tables.Any(t => userTableNorms.Contains(t.NormalizedTableName)))
        {
            HashSet<string> referencedPrincipals = new(
                edges.Where(e => !string.Equals(e.NormalizedDependentTableName, e.NormalizedPrincipalTableName, StringComparison.OrdinalIgnoreCase))
                    .Select(static e => e.NormalizedPrincipalTableName),
                StringComparer.OrdinalIgnoreCase);

            foreach (SchemaTableMetadata table in tables)
            {
                if (table.PrimaryKeyColumns.Count != 1 || !referencedPrincipals.Contains(table.NormalizedTableName))
                {
                    continue;
                }

                if (HasStructuralSchemaUserColumns(table.AllColumns)
                    || await TableContainsIdentityTokensAsync(
                            conn,
                            dialect,
                            table,
                            victimIdentityTokens,
                            attackerIdentityTokens,
                            cancellationToken)
                        .ConfigureAwait(false))
                {
                    userTableNorms.Add(table.NormalizedTableName);
                }
            }
        }

        if (userTableNorms.Count == 0)
        {
            return [];
        }

        return BuildTreeScopedMembershipsFromGraph(
            dbContextType: null,
            discoverySource: "DbSchemaForeignKeyIntrospection",
            tables,
            edges,
            userTableNorms,
            rbacTableNorms: new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    private static bool HasStructuralSchemaUserColumns(IReadOnlyList<string> columns)
    {
        bool hasPassword = columns.Any(static c =>
            c.Contains("Password", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c, "SecurityStamp", StringComparison.OrdinalIgnoreCase));
        bool hasEmailOrLogin = columns.Any(static c =>
            c.Contains("Email", StringComparison.OrdinalIgnoreCase)
            || c.Contains("UserName", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c, "Login", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c, "UserLogin", StringComparison.OrdinalIgnoreCase));
        return hasPassword && hasEmailOrLogin;
    }

    private static async Task<bool> TableContainsIdentityTokensAsync(
        DbConnection conn,
        SqlDialect dialect,
        SchemaTableMetadata table,
        IReadOnlySet<string> victimIdentityTokens,
        IReadOnlySet<string> attackerIdentityTokens,
        CancellationToken cancellationToken)
    {
        try
        {
            List<Dictionary<string, object?>> rows = await ReadRowsLimitedAsync(
                    conn,
                    dialect,
                    table.SchemaName,
                    table.TableName,
                    maxRows: 128,
                    cancellationToken)
                .ConfigureAwait(false);
            if (rows.Count < 2)
            {
                return false;
            }

            bool foundVictim = false;
            bool foundAttacker = false;
            string pkCol = table.PrimaryKeyColumns[0];

            foreach (Dictionary<string, object?> row in rows)
            {
                foreach ((string col, object? rawVal) in row)
                {
                    string? strVal = ConvertToKeyString(rawVal);
                    if (string.IsNullOrWhiteSpace(strVal))
                    {
                        continue;
                    }

                    bool isPk = string.Equals(col, pkCol, StringComparison.OrdinalIgnoreCase);
                    bool isIdentityString = strVal.Contains('@', StringComparison.Ordinal) || (!isPk && strVal.Length >= 3 && !int.TryParse(strVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
                    if (!isPk && !isIdentityString)
                    {
                        continue;
                    }

                    if (victimIdentityTokens.Contains(strVal))
                    {
                        foundVictim = true;
                    }

                    if (attackerIdentityTokens is not null && attackerIdentityTokens.Contains(strVal))
                    {
                        foundAttacker = true;
                    }
                }
            }

            return foundVictim && foundAttacker;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[SecurityEntityOwnershipResolver] Could not probe identity tokens in table '{Table}': {Message}",
                table.TableName,
                ex.Message);
            return false;
        }
    }

    private static async Task<(List<SchemaTableMetadata> Tables, List<SchemaForeignKeyEdge> Edges)> ReadDatabaseSchemaGraphAsync(
        DbConnection conn,
        SqlDialect dialect,
        CancellationToken cancellationToken)
    {
        string connTypeName = conn.GetType().Name;
        if (connTypeName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            return await ReadSqliteSchemaGraphAsync(conn, cancellationToken).ConfigureAwait(false);
        }

        if (dialect == SqlDialect.SqlServer)
        {
            return await ReadSqlServerSchemaGraphAsync(conn, cancellationToken).ConfigureAwait(false);
        }

        if (connTypeName.Contains("Npgsql", StringComparison.OrdinalIgnoreCase)
            || connTypeName.Contains("Postgres", StringComparison.OrdinalIgnoreCase))
        {
            return await ReadPostgresSchemaGraphAsync(conn, cancellationToken).ConfigureAwait(false);
        }

        return ([], []);
    }

    private static async Task<(List<SchemaTableMetadata> Tables, List<SchemaForeignKeyEdge> Edges)> ReadSqliteSchemaGraphAsync(
        DbConnection conn,
        CancellationToken cancellationToken)
    {
        List<string> tableNames = [];
        using (DbCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'";
            using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string? name = reader.IsDBNull(0) ? null : reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    tableNames.Add(name);
                }
            }
        }

        List<SchemaTableMetadata> tables = [];
        List<SchemaForeignKeyEdge> edges = [];
        Dictionary<string, SchemaTableMetadata> byNorm = new(StringComparer.OrdinalIgnoreCase);

        foreach (string tableName in tableNames)
        {
            List<string> pkCols = [];
            List<string> allCols = [];
            string escaped = QuoteIdent(tableName, SqlDialect.AnsiQuoted);
            using (DbCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"PRAGMA table_info({escaped})";
                using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    string colName = reader.GetString(1);
                    int pkOrdinal = reader.IsDBNull(5) ? 0 : Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture);
                    allCols.Add(colName);
                    if (pkOrdinal > 0)
                    {
                        pkCols.Add(colName);
                    }
                }
            }

            SchemaTableMetadata meta = new(tableName, NormalizeIdentifier(tableName), null, pkCols, allCols);
            tables.Add(meta);
            byNorm[meta.NormalizedTableName] = meta;
        }

        foreach (SchemaTableMetadata table in tables)
        {
            string escaped = QuoteIdent(table.TableName, SqlDialect.AnsiQuoted);
            using DbCommand cmd = conn.CreateCommand();
            cmd.CommandText = $"PRAGMA foreign_key_list({escaped})";
            using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // SQLite PRAGMA foreign_key_list columns: id(0), seq(1), table(2), from(3), to(4)
                string? principalTable = reader.IsDBNull(2) ? null : reader.GetString(2);
                string? fromCol = reader.IsDBNull(3) ? null : reader.GetString(3);
                string? toCol = reader.IsDBNull(4) ? null : reader.GetString(4);
                if (string.IsNullOrWhiteSpace(principalTable) || string.IsNullOrWhiteSpace(fromCol))
                {
                    continue;
                }

                string normPrin = NormalizeIdentifier(principalTable);
                if (string.IsNullOrWhiteSpace(toCol) && byNorm.TryGetValue(normPrin, out SchemaTableMetadata? prinMeta))
                {
                    toCol = prinMeta.PrimaryKeyColumns.FirstOrDefault() ?? "Id";
                }

                if (string.IsNullOrWhiteSpace(toCol))
                {
                    continue;
                }

                edges.Add(new SchemaForeignKeyEdge(
                    table.TableName,
                    table.NormalizedTableName,
                    null,
                    fromCol,
                    principalTable,
                    normPrin,
                    null,
                    toCol));
            }
        }

        return (tables, edges);
    }

    private static async Task<(List<SchemaTableMetadata> Tables, List<SchemaForeignKeyEdge> Edges)> ReadSqlServerSchemaGraphAsync(
        DbConnection conn,
        CancellationToken cancellationToken)
    {
        Dictionary<string, (string TableName, string SchemaName, List<string> PkCols, List<string> AllCols)> tableMap =
            new(StringComparer.OrdinalIgnoreCase);

        using (DbCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                """
                SELECT s.name AS SchemaName, t.name AS TableName, c.name AS ColumnName,
                       CASE WHEN ic.column_id IS NOT NULL THEN 1 ELSE 0 END AS IsPk
                FROM sys.tables t
                INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
                INNER JOIN sys.columns c ON c.object_id = t.object_id
                LEFT JOIN sys.indexes i ON i.object_id = t.object_id AND i.is_primary_key = 1
                LEFT JOIN sys.index_columns ic ON ic.object_id = t.object_id AND ic.index_id = i.index_id AND ic.column_id = c.column_id
                WHERE t.is_ms_shipped = 0
                """;
            using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string schema = reader.GetString(0);
                string table = reader.GetString(1);
                string col = reader.GetString(2);
                bool isPk = Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture) != 0;
                string key = $"{schema}.{table}";
                if (!tableMap.TryGetValue(key, out (string TableName, string SchemaName, List<string> PkCols, List<string> AllCols) entry))
                {
                    entry = (table, schema, [], []);
                    tableMap[key] = entry;
                }

                entry.AllCols.Add(col);
                if (isPk && !entry.PkCols.Contains(col, StringComparer.OrdinalIgnoreCase))
                {
                    entry.PkCols.Add(col);
                }
            }
        }

        List<SchemaTableMetadata> tables = tableMap.Values
            .Select(static v => new SchemaTableMetadata(v.TableName, NormalizeIdentifier(v.TableName), v.SchemaName, v.PkCols, v.AllCols))
            .ToList();

        List<SchemaForeignKeyEdge> edges = [];
        using (DbCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                """
                SELECT ps.name AS DepSchema, pt.name AS DepTable, pc.name AS DepCol,
                       rs.name AS PrinSchema, rt.name AS PrinTable, rc.name AS PrinCol
                FROM sys.foreign_key_columns fkc
                INNER JOIN sys.tables pt ON fkc.parent_object_id = pt.object_id
                INNER JOIN sys.schemas ps ON pt.schema_id = ps.schema_id
                INNER JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
                INNER JOIN sys.tables rt ON fkc.referenced_object_id = rt.object_id
                INNER JOIN sys.schemas rs ON rt.schema_id = rs.schema_id
                INNER JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
                WHERE pt.is_ms_shipped = 0
                """;
            using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string depSchema = reader.GetString(0);
                string depTable = reader.GetString(1);
                string depCol = reader.GetString(2);
                string prinSchema = reader.GetString(3);
                string prinTable = reader.GetString(4);
                string prinCol = reader.GetString(5);

                edges.Add(new SchemaForeignKeyEdge(
                    depTable,
                    NormalizeIdentifier(depTable),
                    depSchema,
                    depCol,
                    prinTable,
                    NormalizeIdentifier(prinTable),
                    prinSchema,
                    prinCol));
            }
        }

        return (tables, edges);
    }

    private static async Task<(List<SchemaTableMetadata> Tables, List<SchemaForeignKeyEdge> Edges)> ReadPostgresSchemaGraphAsync(
        DbConnection conn,
        CancellationToken cancellationToken)
    {
        Dictionary<string, (string TableName, string SchemaName, List<string> PkCols, List<string> AllCols)> tableMap =
            new(StringComparer.OrdinalIgnoreCase);

        using (DbCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                """
                SELECT c.table_schema, c.table_name, c.column_name
                FROM information_schema.columns c
                INNER JOIN information_schema.tables t
                  ON t.table_schema = c.table_schema AND t.table_name = c.table_name
                WHERE t.table_type = 'BASE TABLE'
                  AND c.table_schema NOT IN ('pg_catalog', 'information_schema')
                """;
            using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string schema = reader.GetString(0);
                string table = reader.GetString(1);
                string col = reader.GetString(2);
                string key = $"{schema}.{table}";
                if (!tableMap.TryGetValue(key, out (string TableName, string SchemaName, List<string> PkCols, List<string> AllCols) entry))
                {
                    entry = (table, schema, [], []);
                    tableMap[key] = entry;
                }

                entry.AllCols.Add(col);
            }
        }

        using (DbCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                """
                SELECT tc.table_schema, tc.table_name, kcu.column_name
                FROM information_schema.table_constraints tc
                INNER JOIN information_schema.key_column_usage kcu
                  ON tc.constraint_name = kcu.constraint_name AND tc.table_schema = kcu.table_schema
                WHERE tc.constraint_type = 'PRIMARY KEY'
                  AND tc.table_schema NOT IN ('pg_catalog', 'information_schema')
                """;
            using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string key = $"{reader.GetString(0)}.{reader.GetString(1)}";
                string col = reader.GetString(2);
                if (tableMap.TryGetValue(key, out (string TableName, string SchemaName, List<string> PkCols, List<string> AllCols) entry)
                    && !entry.PkCols.Contains(col, StringComparer.OrdinalIgnoreCase))
                {
                    entry.PkCols.Add(col);
                }
            }
        }

        List<SchemaTableMetadata> tables = tableMap.Values
            .Select(static v => new SchemaTableMetadata(v.TableName, NormalizeIdentifier(v.TableName), v.SchemaName, v.PkCols, v.AllCols))
            .ToList();

        List<SchemaForeignKeyEdge> edges = [];
        using (DbCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                """
                SELECT kcu.table_schema, kcu.table_name, kcu.column_name,
                       ccu.table_schema, ccu.table_name, ccu.column_name
                FROM information_schema.table_constraints tc
                INNER JOIN information_schema.key_column_usage kcu
                  ON tc.constraint_name = kcu.constraint_name AND tc.table_schema = kcu.table_schema
                INNER JOIN information_schema.constraint_column_usage ccu
                  ON ccu.constraint_name = tc.constraint_name AND ccu.table_schema = tc.table_schema
                WHERE tc.constraint_type = 'FOREIGN KEY'
                  AND tc.table_schema NOT IN ('pg_catalog', 'information_schema')
                """;
            using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string depSchema = reader.GetString(0);
                string depTable = reader.GetString(1);
                string depCol = reader.GetString(2);
                string prinSchema = reader.GetString(3);
                string prinTable = reader.GetString(4);
                string prinCol = reader.GetString(5);

                edges.Add(new SchemaForeignKeyEdge(
                    depTable,
                    NormalizeIdentifier(depTable),
                    depSchema,
                    depCol,
                    prinTable,
                    NormalizeIdentifier(prinTable),
                    prinSchema,
                    prinCol));
            }
        }

        return (tables, edges);
    }

    private async Task<IReadOnlyList<MembershipTargetRowSample>> CollectVictimOnlyRowsForTreeChainAsync(
        DbConnection conn,
        SqlDialect dialect,
        TreeScopedMembershipInfo chain,
        IReadOnlySet<string> victimIdentityTokens,
        IReadOnlySet<string> attackerIdentityTokens,
        int maxRowsPerTable,
        CancellationToken cancellationToken)
    {
        // Step 1: Expand user identity tokens against the user table in this chain (e.g. email/username -> integer PK).
        HashSet<string> victimUserPks = await ResolveUserTablePrimaryKeysWithinConnectionAsync(
                conn,
                dialect,
                chain.UserSchemaName,
                chain.UserTableName,
                chain.UserPkColumn,
                victimIdentityTokens,
                cancellationToken)
            .ConfigureAwait(false);
        HashSet<string> attackerUserPks = await ResolveUserTablePrimaryKeysWithinConnectionAsync(
                conn,
                dialect,
                chain.UserSchemaName,
                chain.UserTableName,
                chain.UserPkColumn,
                attackerIdentityTokens,
                cancellationToken)
            .ConfigureAwait(false);

        if (victimUserPks.Count == 0)
        {
            return [];
        }

        // Step 2: Resolve granted root node IDs for victim vs attacker along the discovered grant path.
        (Dictionary<string, string> victimRootToUser, HashSet<string> attackerRoots) =
            await ResolveTreeGrantedRootsAsync(
                    conn,
                    dialect,
                    chain,
                    victimUserPks,
                    attackerUserPks,
                    cancellationToken)
                .ConfigureAwait(false);

        if (victimRootToUser.Count == 0)
        {
            return [];
        }

        // Step 3: Read bounded tree parent->child adjacency from the tree node table (max 10,000 rows).
        Dictionary<string, List<string>> childrenByParent = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Dictionary<string, object?>> nodeRowsByPk = new(StringComparer.OrdinalIgnoreCase);

        List<Dictionary<string, object?>> allNodeRows = await ReadRowsLimitedAsync(
                conn,
                dialect,
                chain.TreeNodeSchemaName,
                chain.TreeNodeTableName,
                MaxTreeClosureNodes,
                cancellationToken)
            .ConfigureAwait(false);

        foreach (Dictionary<string, object?> row in allNodeRows)
        {
            string? pkVal = row.TryGetValue(chain.TreeNodePkColumn, out object? pkObj) ? ConvertToKeyString(pkObj) : null;
            if (string.IsNullOrWhiteSpace(pkVal))
            {
                continue;
            }

            nodeRowsByPk[pkVal] = row;
            string? parentVal = row.TryGetValue(chain.TreeNodeParentFkColumn, out object? parentObj)
                ? ConvertToKeyString(parentObj)
                : null;
            if (!string.IsNullOrWhiteSpace(parentVal)
                && !string.Equals(parentVal, pkVal, StringComparison.OrdinalIgnoreCase))
            {
                if (!childrenByParent.TryGetValue(parentVal, out List<string>? kids))
                {
                    kids = [];
                    childrenByParent[parentVal] = kids;
                }

                kids.Add(pkVal);
            }
        }

        // Step 4: Bounded BFS descendant closure (max depth 16, max 10,000 nodes) -> VictimSubtree \ AttackerSubtree.
        Dictionary<string, (string RootPk, string VictimUserId)> victimSubtree = ExpandTreeSubtreeWithOwners(
            victimRootToUser,
            childrenByParent,
            MaxTreeClosureDepth,
            MaxTreeClosureNodes);

        HashSet<string> attackerSubtree = ExpandTreeSubtree(
            attackerRoots,
            childrenByParent,
            MaxTreeClosureDepth,
            MaxTreeClosureNodes);

        Dictionary<string, (string RootPk, string VictimUserId)> victimOnlyNodes = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string nodeId, (string rootPk, string victimUid) info) in victimSubtree)
        {
            if (!attackerSubtree.Contains(nodeId))
            {
                victimOnlyNodes[nodeId] = info;
            }
        }

        if (victimOnlyNodes.Count == 0)
        {
            return [];
        }

        List<MembershipTargetRowSample> samples = [];
        Type effectiveDbContextType = chain.DbContextType ?? typeof(DbContext);

        MembershipJoinInfo syntheticJoin = new(
            DbContextType: effectiveDbContextType,
            JoinTableName: chain.GrantSourceTableName,
            NormalizedJoinTableName: NormalizeIdentifier(chain.GrantSourceTableName),
            JoinSchemaName: chain.GrantSourceSchemaName,
            UserFkColumn: chain.UserJoinUserFkColumn ?? chain.UserToGroupUserFkColumn ?? chain.UserPkColumn,
            ResourceFkColumn: chain.GrantTargetNodeFkColumn,
            ResourceTableName: chain.TreeNodeTableName,
            NormalizedResourceTableName: NormalizeIdentifier(chain.TreeNodeTableName),
            ResourcePrimaryKeyColumn: chain.TreeNodePkColumn,
            IsCompositeJoinPk: false);

        TableUserOwnershipInfo nodeTableInfo = GetTableOwnership(chain.TreeNodeTableName)
            ?? new TableUserOwnershipInfo(
                DbContextType: effectiveDbContextType,
                TableName: chain.TreeNodeTableName,
                NormalizedTableName: NormalizeIdentifier(chain.TreeNodeTableName),
                SchemaName: chain.TreeNodeSchemaName,
                EntityClrTypeName: chain.TreeNodeTableName,
                PrimaryKeyColumns: [chain.TreeNodePkColumn],
                IsUserTable: false,
                IsRbacTable: false,
                UserOwnershipHopCount: -1,
                DirectUserFkColumns: [],
                OwnershipChainToUser: [],
                PrivilegeColumnNames: []);

        MembershipTableOwnershipInfo nodeMembershipInfo = new(
            TableInfo: nodeTableInfo,
            MembershipJoin: syntheticJoin,
            DepthFromMembershipRoot: 0,
            ChainToMembershipRoot: []);

        // Prefer deeper descendants first (after root) or deterministic ordering so descendant nodes are always covered.
        int collectedNodes = 0;
        foreach (string nodePk in victimOnlyNodes.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            if (collectedNodes >= maxRowsPerTable)
            {
                break;
            }

            if (!nodeRowsByPk.TryGetValue(nodePk, out Dictionary<string, object?>? rawRow))
            {
                continue;
            }

            (string rootPk, string victimUid) = victimOnlyNodes[nodePk];
            FlowEntityRowSnapshot snapshot = BuildRowSnapshot(nodeTableInfo, nodePk, rawRow);
            samples.Add(new MembershipTargetRowSample(
                MembershipTable: nodeMembershipInfo,
                PrimaryKeyColumn: chain.TreeNodePkColumn,
                PrimaryKeyValue: nodePk,
                MembershipRootPrimaryKeyValue: rootPk,
                VictimUserId: victimUid,
                Snapshot: snapshot));
            collectedNodes++;
        }

        // Step 5: Collect rows from FK descendant child tables (C -> ... -> TreeNode) whose resolved node is in VictimOnlyNodes.
        if (chain.DescendantTables is { Count: > 0 })
        {
            int scanLimit = Math.Max(maxRowsPerTable * 16, 64);
            foreach (TreeScopedDescendantTableInfo desc in chain.DescendantTables)
            {
                TableUserOwnershipInfo descTableInfo = GetTableOwnership(desc.TableName)
                    ?? new TableUserOwnershipInfo(
                        DbContextType: effectiveDbContextType,
                        TableName: desc.TableName,
                        NormalizedTableName: NormalizeIdentifier(desc.TableName),
                        SchemaName: desc.SchemaName,
                        EntityClrTypeName: desc.TableName,
                        PrimaryKeyColumns: [desc.PrimaryKeyColumn],
                        IsUserTable: false,
                        IsRbacTable: false,
                        UserOwnershipHopCount: -1,
                        DirectUserFkColumns: [],
                        OwnershipChainToUser: [],
                        PrivilegeColumnNames: []);

                MembershipTableOwnershipInfo descMembershipInfo = new(
                    TableInfo: descTableInfo,
                    MembershipJoin: syntheticJoin,
                    DepthFromMembershipRoot: desc.DepthFromTreeNode,
                    ChainToMembershipRoot: desc.ChainToTreeNode);

                List<Dictionary<string, object?>> rawDescRows;
                try
                {
                    rawDescRows = await ReadRowsLimitedAsync(
                            conn,
                            dialect,
                            desc.SchemaName,
                            desc.TableName,
                            scanLimit,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[SecurityEntityOwnershipResolver] Could not read tree descendant table '{Table}': {Message}",
                        desc.TableName,
                        ex.Message);
                    continue;
                }

                int collectedDesc = 0;
                foreach (Dictionary<string, object?> rawRow in rawDescRows)
                {
                    if (collectedDesc >= maxRowsPerTable)
                    {
                        break;
                    }

                    string? pkVal = rawRow.TryGetValue(desc.PrimaryKeyColumn, out object? pkObj)
                        ? ConvertToKeyString(pkObj)
                        : null;
                    if (string.IsNullOrWhiteSpace(pkVal))
                    {
                        continue;
                    }

                    string? resolvedNodePk = await ResolveMembershipRootKeyWithinOpenConnectionAsync(
                            conn,
                            dialect,
                            descMembershipInfo,
                            pkVal,
                            rawRow,
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (string.IsNullOrWhiteSpace(resolvedNodePk)
                        || !victimOnlyNodes.TryGetValue(resolvedNodePk, out (string RootPk, string VictimUserId) ownerInfo))
                    {
                        continue;
                    }

                    FlowEntityRowSnapshot snapshot = BuildRowSnapshot(descTableInfo, pkVal, rawRow);
                    samples.Add(new MembershipTargetRowSample(
                        MembershipTable: descMembershipInfo,
                        PrimaryKeyColumn: desc.PrimaryKeyColumn,
                        PrimaryKeyValue: pkVal,
                        MembershipRootPrimaryKeyValue: ownerInfo.RootPk,
                        VictimUserId: ownerInfo.VictimUserId,
                        Snapshot: snapshot));
                    collectedDesc++;
                }
            }
        }

        return samples;
    }

    private static async Task<HashSet<string>> ResolveUserTablePrimaryKeysWithinConnectionAsync(
        DbConnection conn,
        SqlDialect dialect,
        string? userSchema,
        string userTable,
        string userPkCol,
        IReadOnlySet<string>? identityTokens,
        CancellationToken cancellationToken)
    {
        HashSet<string> result = new(StringComparer.OrdinalIgnoreCase);
        if (identityTokens is null || identityTokens.Count == 0)
        {
            return result;
        }

        foreach (string token in identityTokens)
        {
            if (!string.IsNullOrWhiteSpace(token))
            {
                result.Add(token.Trim());
            }
        }

        try
        {
            List<Dictionary<string, object?>> userRows = await ReadRowsLimitedAsync(
                    conn,
                    dialect,
                    userSchema,
                    userTable,
                    maxRows: 512,
                    cancellationToken)
                .ConfigureAwait(false);

            foreach (Dictionary<string, object?> row in userRows)
            {
                string? pkVal = row.TryGetValue(userPkCol, out object? pkObj) ? ConvertToKeyString(pkObj) : null;
                if (string.IsNullOrWhiteSpace(pkVal))
                {
                    continue;
                }

                bool matched = result.Contains(pkVal);
                if (!matched)
                {
                    foreach ((string col, object? valObj) in row)
                    {
                        string? val = ConvertToKeyString(valObj);
                        if (!string.IsNullOrWhiteSpace(val)
                            && result.Contains(val)
                            && (val.Length >= 3 && !int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
                        {
                            matched = true;
                            break;
                        }
                    }
                }

                if (matched)
                {
                    result.Add(pkVal);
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
                "[SecurityEntityOwnershipResolver] Could not expand user PKs from '{UserTable}': {Message}",
                userTable,
                ex.Message);
        }

        return result;
    }

    private static async Task<(Dictionary<string, string> VictimRootToUser, HashSet<string> AttackerRoots)>
        ResolveTreeGrantedRootsAsync(
            DbConnection conn,
            SqlDialect dialect,
            TreeScopedMembershipInfo chain,
            IReadOnlySet<string> victimUserPks,
            IReadOnlySet<string> attackerUserPks,
            CancellationToken cancellationToken)
    {
        Dictionary<string, string> victimRootToUser = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> attackerRoots = new(StringComparer.OrdinalIgnoreCase);

        switch (chain.GrantKind)
        {
            case TreeScopedGrantKind.UserColumnToNode:
            {
                List<Dictionary<string, object?>> rows = await ReadRowsLimitedAsync(
                        conn, dialect, chain.UserSchemaName, chain.UserTableName, maxRows: 512, cancellationToken)
                    .ConfigureAwait(false);
                foreach (Dictionary<string, object?> row in rows)
                {
                    string? uid = row.TryGetValue(chain.UserPkColumn, out object? uObj) ? ConvertToKeyString(uObj) : null;
                    string? nodeId = row.TryGetValue(chain.GrantTargetNodeFkColumn, out object? nObj) ? ConvertToKeyString(nObj) : null;
                    if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(nodeId))
                    {
                        continue;
                    }

                    if (attackerUserPks.Contains(uid))
                    {
                        attackerRoots.Add(nodeId);
                    }
                    else if (victimUserPks.Contains(uid))
                    {
                        victimRootToUser.TryAdd(nodeId, uid);
                    }
                }

                break;
            }

            case TreeScopedGrantKind.UserJoinToNode:
            {
                string userFkCol = chain.UserJoinUserFkColumn ?? chain.UserPkColumn;
                List<Dictionary<string, object?>> rows = await ReadRowsLimitedAsync(
                        conn, dialect, chain.GrantSourceSchemaName, chain.GrantSourceTableName, maxRows: 1024, cancellationToken)
                    .ConfigureAwait(false);
                foreach (Dictionary<string, object?> row in rows)
                {
                    string? uid = row.TryGetValue(userFkCol, out object? uObj) ? ConvertToKeyString(uObj) : null;
                    string? nodeId = row.TryGetValue(chain.GrantTargetNodeFkColumn, out object? nObj) ? ConvertToKeyString(nObj) : null;
                    if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(nodeId))
                    {
                        continue;
                    }

                    if (attackerUserPks.Contains(uid))
                    {
                        attackerRoots.Add(nodeId);
                    }
                    else if (victimUserPks.Contains(uid))
                    {
                        victimRootToUser.TryAdd(nodeId, uid);
                    }
                }

                break;
            }

            case TreeScopedGrantKind.UserGroupColumnToNode:
            case TreeScopedGrantKind.UserGroupJoinToNode:
            {
                // Resolve victimGroups -> victimUserId and attackerGroups.
                Dictionary<string, string> victimGroupToUser = new(StringComparer.OrdinalIgnoreCase);
                HashSet<string> attackerGroups = new(StringComparer.OrdinalIgnoreCase);

                if (!string.IsNullOrWhiteSpace(chain.UserToGroupJoinTableName)
                    && !string.IsNullOrWhiteSpace(chain.UserToGroupUserFkColumn)
                    && !string.IsNullOrWhiteSpace(chain.UserToGroupGroupFkColumn))
                {
                    List<Dictionary<string, object?>> ugRows = await ReadRowsLimitedAsync(
                            conn, dialect, chain.UserToGroupJoinSchemaName, chain.UserToGroupJoinTableName, maxRows: 1024, cancellationToken)
                        .ConfigureAwait(false);
                    foreach (Dictionary<string, object?> row in ugRows)
                    {
                        string? uid = row.TryGetValue(chain.UserToGroupUserFkColumn, out object? uObj) ? ConvertToKeyString(uObj) : null;
                        string? gid = row.TryGetValue(chain.UserToGroupGroupFkColumn, out object? gObj) ? ConvertToKeyString(gObj) : null;
                        if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(gid))
                        {
                            continue;
                        }

                        if (attackerUserPks.Contains(uid))
                        {
                            attackerGroups.Add(gid);
                        }
                        else if (victimUserPks.Contains(uid))
                        {
                            victimGroupToUser.TryAdd(gid, uid);
                        }
                    }
                }
                else if (!string.IsNullOrWhiteSpace(chain.UserDirectGroupFkColumn))
                {
                    List<Dictionary<string, object?>> uRows = await ReadRowsLimitedAsync(
                            conn, dialect, chain.UserSchemaName, chain.UserTableName, maxRows: 512, cancellationToken)
                        .ConfigureAwait(false);
                    foreach (Dictionary<string, object?> row in uRows)
                    {
                        string? uid = row.TryGetValue(chain.UserPkColumn, out object? uObj) ? ConvertToKeyString(uObj) : null;
                        string? gid = row.TryGetValue(chain.UserDirectGroupFkColumn, out object? gObj) ? ConvertToKeyString(gObj) : null;
                        if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(gid))
                        {
                            continue;
                        }

                        if (attackerUserPks.Contains(uid))
                        {
                            attackerGroups.Add(gid);
                        }
                        else if (victimUserPks.Contains(uid))
                        {
                            victimGroupToUser.TryAdd(gid, uid);
                        }
                    }
                }

                if (victimGroupToUser.Count == 0)
                {
                    break;
                }

                string groupIdColInGrant = chain.GrantKind == TreeScopedGrantKind.UserGroupColumnToNode
                    ? (chain.GroupPkColumn ?? "Id")
                    : (chain.GroupGrantGroupFkColumn ?? "GroupId");

                List<Dictionary<string, object?>> grantRows = await ReadRowsLimitedAsync(
                        conn, dialect, chain.GrantSourceSchemaName, chain.GrantSourceTableName, maxRows: 1024, cancellationToken)
                    .ConfigureAwait(false);
                foreach (Dictionary<string, object?> row in grantRows)
                {
                    string? gid = row.TryGetValue(groupIdColInGrant, out object? gObj) ? ConvertToKeyString(gObj) : null;
                    string? nodeId = row.TryGetValue(chain.GrantTargetNodeFkColumn, out object? nObj) ? ConvertToKeyString(nObj) : null;
                    if (string.IsNullOrWhiteSpace(gid) || string.IsNullOrWhiteSpace(nodeId))
                    {
                        continue;
                    }

                    if (attackerGroups.Contains(gid))
                    {
                        attackerRoots.Add(nodeId);
                    }

                    if (victimGroupToUser.TryGetValue(gid, out string? victimUid))
                    {
                        victimRootToUser.TryAdd(nodeId, victimUid);
                    }
                }

                break;
            }
        }

        return (victimRootToUser, attackerRoots);
    }

    private static Dictionary<string, (string RootPk, string VictimUserId)> ExpandTreeSubtreeWithOwners(
        Dictionary<string, string> rootToUser,
        Dictionary<string, List<string>> childrenByParent,
        int maxDepth,
        int maxNodes)
    {
        Dictionary<string, (string RootPk, string VictimUserId)> visited = new(StringComparer.OrdinalIgnoreCase);
        Queue<(string NodeId, string RootPk, string VictimUserId, int Depth)> queue = new();

        foreach ((string rootId, string uid) in rootToUser)
        {
            if (visited.Count >= maxNodes)
            {
                break;
            }

            if (visited.TryAdd(rootId, (rootId, uid)))
            {
                queue.Enqueue((rootId, rootId, uid, 0));
            }
        }

        while (queue.Count > 0 && visited.Count < maxNodes)
        {
            (string current, string rootPk, string uid, int depth) = queue.Dequeue();
            if (depth >= maxDepth)
            {
                continue;
            }

            if (!childrenByParent.TryGetValue(current, out List<string>? kids))
            {
                continue;
            }

            foreach (string child in kids)
            {
                if (visited.Count >= maxNodes)
                {
                    break;
                }

                if (visited.TryAdd(child, (rootPk, uid)))
                {
                    queue.Enqueue((child, rootPk, uid, depth + 1));
                }
            }
        }

        return visited;
    }

    private static HashSet<string> ExpandTreeSubtree(
        HashSet<string> roots,
        Dictionary<string, List<string>> childrenByParent,
        int maxDepth,
        int maxNodes)
    {
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        Queue<(string NodeId, int Depth)> queue = new();

        foreach (string rootId in roots)
        {
            if (visited.Count >= maxNodes)
            {
                break;
            }

            if (visited.Add(rootId))
            {
                queue.Enqueue((rootId, 0));
            }
        }

        while (queue.Count > 0 && visited.Count < maxNodes)
        {
            (string current, int depth) = queue.Dequeue();
            if (depth >= maxDepth)
            {
                continue;
            }

            if (!childrenByParent.TryGetValue(current, out List<string>? kids))
            {
                continue;
            }

            foreach (string child in kids)
            {
                if (visited.Count >= maxNodes)
                {
                    break;
                }

                if (visited.Add(child))
                {
                    queue.Enqueue((child, depth + 1));
                }
            }
        }

        return visited;
    }

    private static void AddUniqueMembershipSamples(
        List<MembershipTargetRowSample> target,
        HashSet<string> seenKeys,
        IReadOnlyList<MembershipTargetRowSample> incoming)
    {
        foreach (MembershipTargetRowSample sample in incoming)
        {
            string key = $"{sample.MembershipTable.TableInfo.NormalizedTableName}|{sample.PrimaryKeyValue}";
            if (seenKeys.Add(key))
            {
                target.Add(sample);
            }
        }
    }
}
