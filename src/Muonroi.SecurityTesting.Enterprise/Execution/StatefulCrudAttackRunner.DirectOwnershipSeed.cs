using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Execution;

public sealed partial class StatefulCrudAttackRunner
{
    /// <summary>
    /// Step 4 (Seed With a Difference): Model-driven EF Core seeder that ensures:
    /// (1) Every discovered user-resource membership join table (e.g. <c>AppUserLibrary</c>, <c>ProjectMember</c>)
    ///     has at least one root resource row linked ONLY to Victim A (and NOT to Attacker B), plus live descendant
    ///     rows along its FK chain (depth 1..3, e.g. <c>Series -&gt; Volume -&gt; Chapter</c>); and
    /// (2) Every empty user-owned domain table (hops 1..4, e.g. <c>ReadingListItem</c>, <c>AppUserCollection</c>,
    ///     <c>AppUserBookmark</c>) gets a private row owned by Victim A (all non-FK boolean flags set to <c>false</c>)
    ///     hydrated with Victim A's live parent and membership-scoped foreign keys.
    /// Executes strictly inside <see cref="ScopedEfSqlAuditListener.BeginSuppression"/> and ONLY when both Victim A
    /// and Attacker B resolve to real persisted user primary keys in a discovered user table.
    /// </summary>
    private async Task EnsureDirectAndMembershipSeedDataAsync(
        IServiceProvider hostServices,
        SecurityEntityOwnershipResolver ownershipResolver,
        string primaryVictimUserId,
        string primaryAttackerUserId,
        HashSet<string> distinctVictimTokens,
        HashSet<string> distinctAttackerTokens,
        string tenantAId,
        CancellationToken cancellationToken)
    {
        IServiceScopeFactory? scopeFactory = hostServices.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return;
        }

        // Verify both personas exist as actual rows in a discovered user table before touching the DB,
        // guaranteeing zero unintended writes on multi-tenant synthetic clusters.
        bool victimExistsInUserTable = await DoesAnyUserTableContainPrimaryKeyAsync(
            scopeFactory,
            ownershipResolver,
            primaryVictimUserId,
            cancellationToken);
        bool attackerExistsInUserTable = await DoesAnyUserTableContainPrimaryKeyAsync(
            scopeFactory,
            ownershipResolver,
            primaryAttackerUserId,
            cancellationToken);

        if (!victimExistsInUserTable || !attackerExistsInUserTable)
        {
            return;
        }

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();

        // Track known Victim A primary keys across both membership-scoped and direct user-owned tables
        // so child entities (e.g. ReadingListItem, AppUserBookmark) link cleanly to Victim A's live rows.
        Dictionary<string, object> victimPkByTable = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, object> attackerPkByTable = new(StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<UserOwnedTargetRowSample> existingVictimDirectRows = await ownershipResolver.ReadUserOwnedVictimRowsAsync(
            hostServices,
            distinctVictimTokens,
            distinctAttackerTokens,
            maxRowsPerTable: 2,
            cancellationToken: cancellationToken);
        foreach (UserOwnedTargetRowSample row in existingVictimDirectRows)
        {
            victimPkByTable.TryAdd(row.TableInfo.NormalizedTableName, row.PrimaryKeyValue);
        }

        IReadOnlyList<UserOwnedTargetRowSample> existingAttackerDirectRows = await ownershipResolver.ReadUserOwnedVictimRowsAsync(
            hostServices,
            distinctAttackerTokens,
            distinctVictimTokens,
            maxRowsPerTable: 2,
            cancellationToken: cancellationToken);
        foreach (UserOwnedTargetRowSample row in existingAttackerDirectRows)
        {
            attackerPkByTable.TryAdd(row.TableInfo.NormalizedTableName, row.PrimaryKeyValue);
        }

        IReadOnlyList<MembershipTargetRowSample> existingVictimMembershipRows = await ownershipResolver.ReadVictimOnlyMembershipRowsAsync(
            hostServices,
            distinctVictimTokens,
            distinctAttackerTokens,
            maxRowsPerTable: 2,
            cancellationToken: cancellationToken);
        foreach (MembershipTargetRowSample mRow in existingVictimMembershipRows)
        {
            victimPkByTable.TryAdd(mRow.MembershipTable.TableInfo.NormalizedTableName, mRow.PrimaryKeyValue);
        }

        IReadOnlyList<MembershipTargetRowSample> existingAttackerMembershipRows = await ownershipResolver.ReadVictimOnlyMembershipRowsAsync(
            hostServices,
            distinctAttackerTokens,
            distinctVictimTokens,
            maxRowsPerTable: 2,
            cancellationToken: cancellationToken);
        foreach (MembershipTargetRowSample mRow in existingAttackerMembershipRows)
        {
            attackerPkByTable.TryAdd(mRow.MembershipTable.TableInfo.NormalizedTableName, mRow.PrimaryKeyValue);
        }

        // Part 1: Membership-scoped tables (root linked ONLY to Victim A in join table + depth 1..3 descendants).
        IReadOnlyList<MembershipJoinInfo> membershipJoins = ownershipResolver.GetAllMembershipJoins();
        IReadOnlyList<MembershipTableOwnershipInfo> membershipTables = ownershipResolver.GetAllMembershipScopedTables();

        foreach (IGrouping<Type, MembershipJoinInfo> ctxGroup in membershipJoins.GroupBy(static j => j.DbContextType))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(ctxGroup.Key) is not DbContext db)
                {
                    continue;
                }

                foreach (MembershipJoinInfo join in ctxGroup)
                {
                    List<MembershipTableOwnershipInfo> tablesForJoin = membershipTables
                        .Where(m => string.Equals(m.MembershipJoin.NormalizedJoinTableName, join.NormalizedJoinTableName, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(static m => m.DepthFromMembershipRoot)
                        .ThenBy(static m => m.TableInfo.TableName, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (tablesForJoin.Count == 0)
                    {
                        continue;
                    }

                    // Ensure at least one root resource row exists linked ONLY to Victim A (and NOT Attacker B).
                    if (!victimPkByTable.ContainsKey(join.NormalizedResourceTableName))
                    {
                        IEntityType? rootEntityType = FindEntityTypeByNormalizedTableName(db.Model, join.NormalizedResourceTableName);
                        if (rootEntityType is not null)
                        {
                            object? seededRootPk = await TrySeedPrivateModelEntityAsync(
                                db,
                                rootEntityType,
                                tenantAId,
                                ownerUserPk: null,
                                explicitFkColumnValues: null,
                                knownVictimPksByTable: victimPkByTable,
                                cancellationToken: cancellationToken);

                            if (seededRootPk is not null)
                            {
                                bool linked = await TryInsertMembershipJoinRowAsync(
                                    db,
                                    join,
                                    primaryVictimUserId,
                                    seededRootPk,
                                    cancellationToken);
                                if (linked)
                                {
                                    victimPkByTable[join.NormalizedResourceTableName] = seededRootPk;
                                    _logger?.Info(
                                        "[StatefulCrudAttackRunner] Step 4 SeedWithDifference created victim-only membership root '{Table}' (Pk={Pk}) linked in '{JoinTable}' to Victim={Victim}.",
                                        join.ResourceTableName,
                                        seededRootPk,
                                        join.JoinTableName,
                                        primaryVictimUserId);
                                }
                            }
                        }
                    }

                    if (!victimPkByTable.ContainsKey(join.NormalizedResourceTableName))
                    {
                        continue;
                    }

                    // Also ensure Attacker B has an attacker-only root row when Attacker B has 0 membership roots,
                    // enabling positive restricted-list corroboration (Attacker B sees own root, NOT Victim A's root).
                    if (!attackerPkByTable.ContainsKey(join.NormalizedResourceTableName))
                    {
                        IEntityType? rootEntityType = FindEntityTypeByNormalizedTableName(db.Model, join.NormalizedResourceTableName);
                        if (rootEntityType is not null)
                        {
                            object? seededAtkRootPk = await TrySeedPrivateModelEntityAsync(
                                db,
                                rootEntityType,
                                tenantAId,
                                ownerUserPk: null,
                                explicitFkColumnValues: null,
                                knownVictimPksByTable: attackerPkByTable,
                                cancellationToken: cancellationToken);
                            if (seededAtkRootPk is not null
                                && await TryInsertMembershipJoinRowAsync(db, join, primaryAttackerUserId, seededAtkRootPk, cancellationToken))
                            {
                                attackerPkByTable[join.NormalizedResourceTableName] = seededAtkRootPk;
                            }
                        }
                    }

                    // Walk topologically down membership descendants (depth 1..3, e.g. Series -> Volume -> Chapter).
                    foreach (MembershipTableOwnershipInfo desc in tablesForJoin.Where(static m => m.DepthFromMembershipRoot is >= 1 and <= 3))
                    {
                        if (victimPkByTable.ContainsKey(desc.TableInfo.NormalizedTableName))
                        {
                            continue;
                        }

                        if (desc.ChainToMembershipRoot.Count == 0)
                        {
                            continue;
                        }

                        EntityOwnershipFkHop parentHop = desc.ChainToMembershipRoot[0];
                        string normParent = SecurityEntityOwnershipResolver.NormalizeIdentifier(parentHop.PrincipalTableName);
                        if (!victimPkByTable.TryGetValue(normParent, out object? parentPk))
                        {
                            continue;
                        }

                        IEntityType? descEntityType = FindEntityTypeByNormalizedTableName(db.Model, desc.TableInfo.NormalizedTableName);
                        if (descEntityType is null)
                        {
                            continue;
                        }

                        Dictionary<string, object> explicitFks = new(StringComparer.OrdinalIgnoreCase)
                        {
                            [parentHop.ForeignKeyColumn] = parentPk
                        };

                        object? seededChildPk = await TrySeedPrivateModelEntityAsync(
                            db,
                            descEntityType,
                            tenantAId,
                            ownerUserPk: null,
                            explicitFkColumnValues: explicitFks,
                            knownVictimPksByTable: victimPkByTable,
                            cancellationToken: cancellationToken);

                        if (seededChildPk is not null)
                        {
                            victimPkByTable[desc.TableInfo.NormalizedTableName] = seededChildPk;
                        }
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
                    "[StatefulCrudAttackRunner] Step 4 membership seeding skipped for DbContext '{DbContext}': {Message}",
                    ctxGroup.Key.Name,
                    ex.Message);
            }
        }

        // Part 2: Empty direct user-owned domain tables (hops 1..4) — seed 1 private row for Victim A
        // (and 1 private row for Attacker B when Attacker B has 0 rows), ordered hop 1 -> hop 2 -> ...
        IReadOnlyList<TableUserOwnershipInfo> userOwnedTables = ownershipResolver.GetAllUserOwnedTables();
        foreach (IGrouping<Type, TableUserOwnershipInfo> ctxGroup in userOwnedTables.GroupBy(static t => t.DbContextType))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(ctxGroup.Key) is not DbContext db)
                {
                    continue;
                }

                foreach (TableUserOwnershipInfo table in ctxGroup
                    .OrderBy(static t => t.UserOwnershipHopCount)
                    .ThenBy(static t => t.TableName, StringComparer.OrdinalIgnoreCase))
                {
                    if (victimPkByTable.ContainsKey(table.NormalizedTableName))
                    {
                        continue;
                    }

                    IEntityType? entityType = FindEntityTypeByNormalizedTableName(db.Model, table.NormalizedTableName);
                    if (entityType is null)
                    {
                        continue;
                    }

                    Dictionary<string, object> explicitFks = new(StringComparer.OrdinalIgnoreCase);
                    if (table.UserOwnershipHopCount == 1 && table.DirectUserFkColumns.Count > 0)
                    {
                        explicitFks[table.DirectUserFkColumns[0]] = primaryVictimUserId;
                    }
                    else if (table.UserOwnershipHopCount >= 2 && table.OwnershipChainToUser.Count > 0)
                    {
                        EntityOwnershipFkHop firstHop = table.OwnershipChainToUser[0];
                        string normParent = SecurityEntityOwnershipResolver.NormalizeIdentifier(firstHop.PrincipalTableName);
                        if (!victimPkByTable.TryGetValue(normParent, out object? parentPk))
                        {
                            continue;
                        }

                        explicitFks[firstHop.ForeignKeyColumn] = parentPk;
                    }
                    else
                    {
                        continue;
                    }

                    object? seededPk = await TrySeedPrivateModelEntityAsync(
                        db,
                        entityType,
                        tenantAId,
                        ownerUserPk: primaryVictimUserId,
                        explicitFkColumnValues: explicitFks,
                        knownVictimPksByTable: victimPkByTable,
                        cancellationToken: cancellationToken);

                    if (seededPk is not null)
                    {
                        victimPkByTable[table.NormalizedTableName] = seededPk;
                        _logger?.Info(
                            "[StatefulCrudAttackRunner] Step 4 SeedWithDifference created private victim row in '{Table}' (Pk={Pk}, Owner={Victim}).",
                            table.TableName,
                            seededPk,
                            primaryVictimUserId);
                    }

                    // Also seed 1 private row for Attacker B on hop-1 user-owned tables when Attacker B has 0 rows
                    // so restricted list endpoints return Attacker B's own row (proving table-matching list semantics).
                    if (table.UserOwnershipHopCount == 1
                        && table.DirectUserFkColumns.Count > 0
                        && !attackerPkByTable.ContainsKey(table.NormalizedTableName))
                    {
                        Dictionary<string, object> atkFks = new(StringComparer.OrdinalIgnoreCase)
                        {
                            [table.DirectUserFkColumns[0]] = primaryAttackerUserId
                        };
                        object? seededAtkPk = await TrySeedPrivateModelEntityAsync(
                            db,
                            entityType,
                            tenantAId,
                            ownerUserPk: primaryAttackerUserId,
                            explicitFkColumnValues: atkFks,
                            knownVictimPksByTable: attackerPkByTable,
                            cancellationToken: cancellationToken);
                        if (seededAtkPk is not null)
                        {
                            attackerPkByTable[table.NormalizedTableName] = seededAtkPk;
                        }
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
                    "[StatefulCrudAttackRunner] Step 4 direct user-owned seeding skipped for DbContext '{DbContext}': {Message}",
                    ctxGroup.Key.Name,
                    ex.Message);
            }
        }
    }

    private async Task<bool> DoesAnyUserTableContainPrimaryKeyAsync(
        IServiceScopeFactory scopeFactory,
        SecurityEntityOwnershipResolver ownershipResolver,
        string userPkValue,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userPkValue))
        {
            return false;
        }

        IReadOnlyList<TableUserOwnershipInfo> userTables = ownershipResolver.GetAllMappedTables()
            .Where(static t => t.IsUserTable && t.PrimaryKeyColumns.Count == 1)
            .ToList();

        using IServiceScope scope = scopeFactory.CreateScope();
        foreach (TableUserOwnershipInfo userTable in userTables)
        {
            FlowEntityRowSnapshot snap = await ownershipResolver.CaptureLiveRowSnapshotAsync(
                scope.ServiceProvider,
                userTable,
                userPkValue,
                cancellationToken);
            if (snap.Found)
            {
                return true;
            }
        }

        return false;
    }

    private static IEntityType? FindEntityTypeByNormalizedTableName(IModel model, string normalizedTableName)
    {
        foreach (IEntityType entity in model.GetEntityTypes())
        {
            if (entity.IsOwned() || entity.HasSharedClrType || entity.ClrType.IsAbstract)
            {
                continue;
            }

            string? tName = entity.GetTableName();
            if (!string.IsNullOrWhiteSpace(tName)
                && string.Equals(SecurityEntityOwnershipResolver.NormalizeIdentifier(tName), normalizedTableName, StringComparison.OrdinalIgnoreCase))
            {
                return entity;
            }
        }

        return null;
    }

    private async Task<object?> TrySeedPrivateModelEntityAsync(
        DbContext db,
        IEntityType entityType,
        string tenantAId,
        string? ownerUserPk,
        Dictionary<string, object>? explicitFkColumnValues,
        Dictionary<string, object> knownVictimPksByTable,
        CancellationToken cancellationToken)
    {
        Type clr = entityType.ClrType;
        if (clr.IsAbstract || clr.IsValueType || entityType.IsOwned() || entityType.HasSharedClrType)
        {
            return null;
        }

        IKey? pk = entityType.FindPrimaryKey();
        if (pk is null || pk.Properties.Count != 1)
        {
            return null;
        }

        string? tableName = entityType.GetTableName();
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return null;
        }

        StoreObjectIdentifier storeId = StoreObjectIdentifier.Table(tableName, entityType.GetSchema());

        object? instance;
        try
        {
            ConstructorInfo? ctor = clr.GetConstructor(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                Type.EmptyTypes);
            instance = ctor is not null
                ? ctor.Invoke(null)
                : RuntimeHelpers.GetUninitializedObject(clr);
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Could not instantiate entity '{EntityType}' for Step 4 seed: {Message}",
                clr.Name,
                ex.Message);
            return null;
        }

        if (instance is null)
        {
            return null;
        }

        // Resolve all FK values: explicit overrides -> knownVictimPksByTable -> existing DB row.
        Dictionary<string, object> resolvedFkByPropName = new(StringComparer.OrdinalIgnoreCase);
        foreach (IForeignKey fk in entityType.GetForeignKeys())
        {
            if (fk.Properties.Count != 1 || fk.PrincipalEntityType == entityType)
            {
                continue;
            }

            IProperty fkProp = fk.Properties[0];
            string fkCol = fkProp.GetColumnName(storeId) ?? fkProp.Name;

            if (explicitFkColumnValues is not null
                && (explicitFkColumnValues.TryGetValue(fkCol, out object? explicitVal)
                    || explicitFkColumnValues.TryGetValue(fkProp.Name, out explicitVal)))
            {
                resolvedFkByPropName[fkProp.Name] = explicitVal;
                continue;
            }

            string? principalTable = fk.PrincipalEntityType.GetTableName();
            if (!string.IsNullOrWhiteSpace(principalTable))
            {
                string normPrincipal = SecurityEntityOwnershipResolver.NormalizeIdentifier(principalTable);
                if (knownVictimPksByTable.TryGetValue(normPrincipal, out object? victimPrincipalPk))
                {
                    resolvedFkByPropName[fkProp.Name] = victimPrincipalPk;
                    continue;
                }

                if (fk.IsRequired)
                {
                    object? anyPrincipalPk = await TryReadFirstPrimaryKeyValueSqlAsync(db, fk.PrincipalEntityType, cancellationToken);
                    if (anyPrincipalPk is not null)
                    {
                        resolvedFkByPropName[fkProp.Name] = anyPrincipalPk;
                        continue;
                    }

                    return null;
                }
            }
            else if (fk.IsRequired)
            {
                return null;
            }
        }

        string pkPropName = pk.Properties[0].Name;
        string uniqueTag = Guid.NewGuid().ToString("N")[..8];

        foreach (IProperty prop in entityType.GetProperties())
        {
            PropertyInfo? clrProp = prop.PropertyInfo;
            if (clrProp is null || !clrProp.CanWrite || clrProp.GetIndexParameters().Length > 0)
            {
                continue;
            }

            string colName = prop.GetColumnName(storeId) ?? prop.Name;
            Type targetType = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;

            // Leave DB-generated numeric identity PKs untouched so the DB assigns a real auto-increment key.
            if (string.Equals(prop.Name, pkPropName, StringComparison.OrdinalIgnoreCase)
                && prop.ValueGenerated == ValueGenerated.OnAdd
                && (targetType == typeof(int) || targetType == typeof(long)))
            {
                continue;
            }

            if (resolvedFkByPropName.TryGetValue(prop.Name, out object? fkVal))
            {
                TryAssignConvertedPropertyValue(clrProp, instance, fkVal);
                continue;
            }

            if (explicitFkColumnValues is not null
                && (explicitFkColumnValues.TryGetValue(colName, out object? explicitColVal)
                    || explicitFkColumnValues.TryGetValue(prop.Name, out explicitColVal)))
            {
                TryAssignConvertedPropertyValue(clrProp, instance, explicitColVal);
                continue;
            }

            // Hydrate non-FK scalar <Table>Id properties (e.g. ReadingListItem.ChapterId / SeriesId / VolumeId)
            // when a live Victim A row exists for that mapped table.
            if ((targetType == typeof(int) || targetType == typeof(long) || targetType == typeof(Guid))
                && prop.Name.Length > 2
                && prop.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
            {
                string stem = prop.Name[..^2];
                if (knownVictimPksByTable.TryGetValue(stem, out object? relatedVictimPk)
                    || knownVictimPksByTable.TryGetValue(stem + "s", out relatedVictimPk))
                {
                    TryAssignConvertedPropertyValue(clrProp, instance, relatedVictimPk);
                    continue;
                }
            }

            if (string.Equals(prop.Name, "TenantId", StringComparison.OrdinalIgnoreCase))
            {
                TryAssignConvertedPropertyValue(clrProp, instance, tenantAId);
                continue;
            }

            // CRITICAL: All non-FK boolean properties default to FALSE so seeded rows start PRIVATE
            // (never IsPromoted=true, IsGlobal=true, IsPublic=true, or IsDeleted=true)!
            if (targetType == typeof(bool))
            {
                TryAssignConvertedPropertyValue(clrProp, instance, false);
                continue;
            }

            if (string.Equals(prop.Name, "OwnerId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "OwnerUserId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "CreatorUserId", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(ownerUserPk))
                {
                    TryAssignConvertedPropertyValue(clrProp, instance, ownerUserPk);
                    continue;
                }
            }

            bool isPk = string.Equals(prop.Name, pkPropName, StringComparison.OrdinalIgnoreCase);
            bool shouldPopulate = !prop.IsNullable || isPk || prop.IsIndex() || prop.IsUniqueIndex();
            if (!shouldPopulate)
            {
                continue;
            }

            object? sampleVal = BuildStep4SafePropertyValue(prop, targetType, clr.Name, uniqueTag);
            if (sampleVal is not null)
            {
                TryAssignConvertedPropertyValue(clrProp, instance, sampleVal);
            }
        }

        try
        {
            db.Add(instance);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            object? generatedPk = pk.Properties[0].PropertyInfo?.GetValue(instance);
            db.ChangeTracker.Clear();
            return generatedPk;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            db.ChangeTracker.Clear();
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Step 4 could not persist synthetic row for '{EntityType}': {Message}",
                clr.Name,
                ex.Message);
            return null;
        }
    }

    private async Task<bool> TryInsertMembershipJoinRowAsync(
        DbContext db,
        MembershipJoinInfo join,
        string victimUserPk,
        object rootResourcePk,
        CancellationToken cancellationToken)
    {
        try
        {
            DbConnection conn = db.Database.GetDbConnection();
            bool openedHere = conn.State != ConnectionState.Open;
            if (openedHere)
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                string connType = conn.GetType().Name;
                bool isSqlServer = connType.Contains("SqlConnection", StringComparison.OrdinalIgnoreCase)
                    && !connType.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)
                    && !connType.Contains("MySql", StringComparison.OrdinalIgnoreCase);
                bool isMySql = connType.Contains("MySql", StringComparison.OrdinalIgnoreCase);

                string Quote(string ident) => isSqlServer
                    ? $"[{ident.Replace("]", "]]", StringComparison.Ordinal)}]"
                    : isMySql
                        ? $"`{ident.Replace("`", "``", StringComparison.Ordinal)}`"
                        : $"\"{ident.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

                string qualifiedJoin = string.IsNullOrWhiteSpace(join.JoinSchemaName)
                    ? Quote(join.JoinTableName)
                    : $"{Quote(join.JoinSchemaName)}.{Quote(join.JoinTableName)}";

                object coercedUserPk = CoerceRawScalarParameter(victimUserPk);
                object coercedResourcePk = rootResourcePk is string rs ? CoerceRawScalarParameter(rs) : rootResourcePk;

                using DbCommand cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"INSERT INTO {qualifiedJoin} ({Quote(join.UserFkColumn)}, {Quote(join.ResourceFkColumn)}) VALUES (@u, @r)";

                DbParameter pUser = cmd.CreateParameter();
                pUser.ParameterName = "@u";
                pUser.Value = coercedUserPk;
                cmd.Parameters.Add(pUser);

                DbParameter pRes = cmd.CreateParameter();
                pRes.ParameterName = "@r";
                pRes.Value = coercedResourcePk;
                cmd.Parameters.Add(pRes);

                int inserted = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return inserted > 0;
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
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Step 4 could not insert membership join row into '{JoinTable}': {Message}",
                join.JoinTableName,
                ex.Message);
            return false;
        }
    }

    private async Task<object?> TryReadFirstPrimaryKeyValueSqlAsync(
        DbContext db,
        IEntityType entityType,
        CancellationToken cancellationToken)
    {
        string? tableName = entityType.GetTableName();
        IKey? pk = entityType.FindPrimaryKey();
        if (string.IsNullOrWhiteSpace(tableName) || pk is null || pk.Properties.Count != 1)
        {
            return null;
        }

        string? schemaName = entityType.GetSchema();
        StoreObjectIdentifier storeId = StoreObjectIdentifier.Table(tableName, schemaName);
        string pkCol = pk.Properties[0].GetColumnName(storeId) ?? pk.Properties[0].Name;

        try
        {
            DbConnection conn = db.Database.GetDbConnection();
            bool openedHere = conn.State != ConnectionState.Open;
            if (openedHere)
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                string connType = conn.GetType().Name;
                bool isSqlServer = connType.Contains("SqlConnection", StringComparison.OrdinalIgnoreCase)
                    && !connType.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)
                    && !connType.Contains("MySql", StringComparison.OrdinalIgnoreCase);
                bool isMySql = connType.Contains("MySql", StringComparison.OrdinalIgnoreCase);

                string Quote(string ident) => isSqlServer
                    ? $"[{ident.Replace("]", "]]", StringComparison.Ordinal)}]"
                    : isMySql
                        ? $"`{ident.Replace("`", "``", StringComparison.Ordinal)}`"
                        : $"\"{ident.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

                string qualified = string.IsNullOrWhiteSpace(schemaName)
                    ? Quote(tableName)
                    : $"{Quote(schemaName)}.{Quote(tableName)}";

                using DbCommand cmd = conn.CreateCommand();
                cmd.CommandText = isSqlServer
                    ? $"SELECT TOP 1 {Quote(pkCol)} FROM {qualified}"
                    : $"SELECT {Quote(pkCol)} FROM {qualified} LIMIT 1";
                object? scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return scalar is null || scalar == DBNull.Value ? null : scalar;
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
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Could not read existing PK from '{Table}': {Message}",
                tableName,
                ex.Message);
            return null;
        }
    }

    private static object CoerceRawScalarParameter(string raw)
    {
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i32))
        {
            return i32;
        }

        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i64))
        {
            return i64;
        }

        if (Guid.TryParse(raw, out Guid g))
        {
            return g;
        }

        return raw;
    }

    private static object? BuildStep4SafePropertyValue(IProperty prop, Type targetType, string entityName, string uniqueTag)
    {
        if (targetType == typeof(string))
        {
            int maxLen = prop.GetMaxLength() ?? 48;
            string name = prop.Name;
            string raw = name.Contains("Email", StringComparison.OrdinalIgnoreCase)
                ? $"victim-{uniqueTag}@seed.local"
                : name.Contains("Path", StringComparison.OrdinalIgnoreCase)
                    ? $"/seed/{entityName.ToLowerInvariant()}/{uniqueTag}"
                    : $"victim-{entityName.ToLowerInvariant()}-{uniqueTag}";
            return raw.Length > maxLen ? raw[..Math.Max(1, maxLen)] : raw;
        }

        if (targetType == typeof(Guid))
        {
            return Guid.NewGuid();
        }

        if (targetType == typeof(DateTime))
        {
            return DateTime.UtcNow;
        }

        if (targetType == typeof(DateTimeOffset))
        {
            return DateTimeOffset.UtcNow;
        }

        if (targetType == typeof(int))
        {
            return 1;
        }

        if (targetType == typeof(long))
        {
            return 1L;
        }

        if (targetType == typeof(short))
        {
            return (short)1;
        }

        if (targetType == typeof(float))
        {
            return 1.0f;
        }

        if (targetType == typeof(double))
        {
            return 1.0d;
        }

        if (targetType == typeof(decimal))
        {
            return 1.0m;
        }

        if (targetType.IsEnum)
        {
            Array values = Enum.GetValues(targetType);
            return values.Length > 0 ? values.GetValue(0) : null;
        }

        return null;
    }

    private void TryAssignConvertedPropertyValue(PropertyInfo prop, object target, object value)
    {
        try
        {
            Type dest = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            if (dest.IsInstanceOfType(value))
            {
                prop.SetValue(target, value);
                return;
            }

            if (dest == typeof(string))
            {
                prop.SetValue(target, value.ToString());
                return;
            }

            if (dest == typeof(Guid) && value is string str && Guid.TryParse(str, out Guid g))
            {
                prop.SetValue(target, g);
                return;
            }

            object converted = Convert.ChangeType(value, dest, CultureInfo.InvariantCulture);
            prop.SetValue(target, converted);
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Could not assign Step 4 seed property '{PropName}' on '{TargetType}': {Message}",
                prop.Name,
                target.GetType().Name,
                ex.Message);
        }
    }
}
