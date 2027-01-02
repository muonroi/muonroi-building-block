using System.Collections;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Execution;

public sealed partial class StatefulCrudAttackRunner
{
    private sealed record DirectOwnershipSeedContext(
        Dictionary<string, object> VictimPkByTable,
        Dictionary<string, object> VictimMembershipPkByTable,
        Dictionary<string, object> SharedPkByTable,
        HashSet<string> VictimSeededCanaryValues)
    {
        public static DirectOwnershipSeedContext Empty => new(
            new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    private static readonly Regex Step6SqlTableReferenceRegex = new(
        @"\b(?:FROM|JOIN)\s+(?:\[[^\]]+\]\.|""[^""]+""\.|`[^`]+`\.)?(?:\[([^\]]+)\]|""([^""]+)""|`([^`]+)`|([A-Za-z_][A-Za-z0-9_]*))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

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
    private async Task<DirectOwnershipSeedContext> EnsureDirectAndMembershipSeedDataAsync(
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
            return DirectOwnershipSeedContext.Empty;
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
            return DirectOwnershipSeedContext.Empty;
        }

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();

        // Track known Victim A, Attacker B, and shared (Victim A + Attacker B) primary keys across both
        // membership-scoped and direct user-owned tables so child entities (e.g. ReadingListItem, AppUserBookmark)
        // link cleanly to live rows in both exclusive and shared membership hierarchies.
        Dictionary<string, object> victimPkByTable = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, object> victimMembershipPkByTable = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, object> attackerPkByTable = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> victimSeededCanaryValues = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, object> sharedPkByTable = new(StringComparer.OrdinalIgnoreCase);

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
            victimMembershipPkByTable.TryAdd(mRow.MembershipTable.TableInfo.NormalizedTableName, mRow.PrimaryKeyValue);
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
                                cancellationToken: cancellationToken,
                                recordCanaryStrings: victimSeededCanaryValues);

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
                                    victimMembershipPkByTable[join.NormalizedResourceTableName] = seededRootPk;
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
                            cancellationToken: cancellationToken,
                            recordCanaryStrings: victimSeededCanaryValues);

                        if (seededChildPk is not null)
                        {
                            victimPkByTable[desc.TableInfo.NormalizedTableName] = seededChildPk;
                            victimMembershipPkByTable[desc.TableInfo.NormalizedTableName] = seededChildPk;
                        }
                    }

                    // Step 4b: Also walk topologically down membership descendants (depth 1..3) for Attacker B
                    // when Attacker B has a membership root but 0 rows in descendant tables (e.g. Series -> Volume -> Chapter),
                    // enabling Attacker-Owned Container + Victim Child ID substitution probes (e.g. Bookmarks[].SeriesId).
                    if (attackerPkByTable.ContainsKey(join.NormalizedResourceTableName))
                    {
                        foreach (MembershipTableOwnershipInfo desc in tablesForJoin.Where(static m => m.DepthFromMembershipRoot is >= 1 and <= 3))
                        {
                            if (attackerPkByTable.ContainsKey(desc.TableInfo.NormalizedTableName))
                            {
                                continue;
                            }

                            if (desc.ChainToMembershipRoot.Count == 0)
                            {
                                continue;
                            }

                            EntityOwnershipFkHop parentHop = desc.ChainToMembershipRoot[0];
                            string normParent = SecurityEntityOwnershipResolver.NormalizeIdentifier(parentHop.PrincipalTableName);
                            if (!attackerPkByTable.TryGetValue(normParent, out object? atkParentPk))
                            {
                                continue;
                            }

                            IEntityType? descEntityType = FindEntityTypeByNormalizedTableName(db.Model, desc.TableInfo.NormalizedTableName);
                            if (descEntityType is null)
                            {
                                continue;
                            }

                            Dictionary<string, object> atkExplicitFks = new(StringComparer.OrdinalIgnoreCase)
                            {
                                [parentHop.ForeignKeyColumn] = atkParentPk
                            };

                            object? seededAtkChildPk = await TrySeedPrivateModelEntityAsync(
                                db,
                                descEntityType,
                                tenantAId,
                                ownerUserPk: null,
                                explicitFkColumnValues: atkExplicitFks,
                                knownVictimPksByTable: attackerPkByTable,
                                cancellationToken: cancellationToken);

                            if (seededAtkChildPk is not null)
                            {
                                attackerPkByTable[desc.TableInfo.NormalizedTableName] = seededAtkChildPk;
                            }
                        }
                    }

                    // Step 5 (Shared membership hierarchy for private user-owned containers):
                    // Ensure ONE shared membership root (linked to BOTH Victim A and Attacker B in the join table)
                    // plus its depth 1..3 descendants exist. Because ReadVictimOnlyMembershipRowsAsync strictly
                    // computes (victimRoots - attackerRoots), this shared hierarchy NEVER becomes a victim-only
                    // membership target; instead, it lets hop-2+ private user-owned child tables (e.g. ReadingListItem)
                    // also carry an item inside a library/workspace both users can access, exposing missing access
                    // checks on private containers (e.g. GET /api/ReadingList/items).
                    object? sharedRootPk = await TryFindExistingSharedMembershipRootAsync(
                        db,
                        join,
                        primaryVictimUserId,
                        primaryAttackerUserId,
                        cancellationToken);
                    if (sharedRootPk is null)
                    {
                        IEntityType? sharedRootEntityType = FindEntityTypeByNormalizedTableName(db.Model, join.NormalizedResourceTableName);
                        if (sharedRootEntityType is not null)
                        {
                            object? seededSharedRoot = await TrySeedPrivateModelEntityAsync(
                                db,
                                sharedRootEntityType,
                                tenantAId,
                                ownerUserPk: null,
                                explicitFkColumnValues: null,
                                knownVictimPksByTable: sharedPkByTable,
                                cancellationToken: cancellationToken);
                            if (seededSharedRoot is not null)
                            {
                                bool linkedVictim = await TryInsertMembershipJoinRowAsync(db, join, primaryVictimUserId, seededSharedRoot, cancellationToken);
                                bool linkedAttacker = linkedVictim && await TryInsertMembershipJoinRowAsync(db, join, primaryAttackerUserId, seededSharedRoot, cancellationToken);
                                if (linkedVictim && linkedAttacker)
                                {
                                    sharedRootPk = seededSharedRoot;
                                }
                            }
                        }
                    }

                    if (sharedRootPk is not null)
                    {
                        sharedPkByTable[join.NormalizedResourceTableName] = sharedRootPk;
                        foreach (MembershipTableOwnershipInfo desc in tablesForJoin.Where(static m => m.DepthFromMembershipRoot is >= 1 and <= 3))
                        {
                            if (sharedPkByTable.ContainsKey(desc.TableInfo.NormalizedTableName) || desc.ChainToMembershipRoot.Count == 0)
                            {
                                continue;
                            }

                            EntityOwnershipFkHop parentHop = desc.ChainToMembershipRoot[0];
                            string normParent = SecurityEntityOwnershipResolver.NormalizeIdentifier(parentHop.PrincipalTableName);
                            if (!sharedPkByTable.TryGetValue(normParent, out object? sharedParentPk))
                            {
                                continue;
                            }

                            IEntityType? descEntityType = FindEntityTypeByNormalizedTableName(db.Model, desc.TableInfo.NormalizedTableName);
                            if (descEntityType is null)
                            {
                                continue;
                            }

                            object? existingSharedChildPk = await TryReadExistingChildPkByFkAsync(
                                db,
                                descEntityType,
                                parentHop.ForeignKeyColumn,
                                sharedParentPk,
                                cancellationToken);
                            if (existingSharedChildPk is not null)
                            {
                                sharedPkByTable[desc.TableInfo.NormalizedTableName] = existingSharedChildPk;
                                continue;
                            }

                            Dictionary<string, object> sharedExplicitFks = new(StringComparer.OrdinalIgnoreCase)
                            {
                                [parentHop.ForeignKeyColumn] = sharedParentPk
                            };
                            object? seededSharedChildPk = await TrySeedPrivateModelEntityAsync(
                                db,
                                descEntityType,
                                tenantAId,
                                ownerUserPk: null,
                                explicitFkColumnValues: sharedExplicitFks,
                                knownVictimPksByTable: sharedPkByTable,
                                cancellationToken: cancellationToken);
                            if (seededSharedChildPk is not null)
                            {
                                sharedPkByTable[desc.TableInfo.NormalizedTableName] = seededSharedChildPk;
                            }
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
                    IEntityType? entityType = FindEntityTypeByNormalizedTableName(db.Model, table.NormalizedTableName);
                    if (entityType is null)
                    {
                        continue;
                    }

                    if (!victimPkByTable.ContainsKey(table.NormalizedTableName))
                    {
                        Dictionary<string, object> explicitFks = new(StringComparer.OrdinalIgnoreCase);
                        bool hasRequiredOwnerLink = false;
                        if (table.UserOwnershipHopCount == 1 && table.DirectUserFkColumns.Count > 0)
                        {
                            explicitFks[table.DirectUserFkColumns[0]] = primaryVictimUserId;
                            hasRequiredOwnerLink = true;
                        }
                        else if (table.UserOwnershipHopCount >= 2 && table.OwnershipChainToUser.Count > 0)
                        {
                            EntityOwnershipFkHop firstHop = table.OwnershipChainToUser[0];
                            string normParent = SecurityEntityOwnershipResolver.NormalizeIdentifier(firstHop.PrincipalTableName);
                            if (victimPkByTable.TryGetValue(normParent, out object? parentPk))
                            {
                                explicitFks[firstHop.ForeignKeyColumn] = parentPk;
                                hasRequiredOwnerLink = true;
                            }
                        }

                        if (hasRequiredOwnerLink)
                        {
                            object? seededPk = await TrySeedPrivateModelEntityAsync(
                                db,
                                entityType,
                                tenantAId,
                                ownerUserPk: primaryVictimUserId,
                                explicitFkColumnValues: explicitFks,
                                knownVictimPksByTable: victimPkByTable,
                                cancellationToken: cancellationToken,
                                recordCanaryStrings: victimSeededCanaryValues);

                            if (seededPk is not null)
                            {
                                victimPkByTable[table.NormalizedTableName] = seededPk;
                                _logger?.Info(
                                    "[StatefulCrudAttackRunner] Step 4 SeedWithDifference created private victim row in '{Table}' (Pk={Pk}, Owner={Victim}).",
                                    table.TableName,
                                    seededPk,
                                    primaryVictimUserId);
                            }
                        }
                    }

                    // Step 5b (Ensure Victim A has a hop-1 direct user-owned row anchored in Victim A's LIVE
                    // victim-only membership hierarchy): if an earlier phase already created a row in a hop-1 table
                    // (e.g. AppUserAnnotation, AppUserBookmark) pointing to an older/unlinked container row, Victim A's
                    // newly selected victim-only membership target (e.g. Series #3 / Chapter #2) would have 0 rows
                    // and return OwnerBaselineEmptyOrNull. Ensure at least one private Victim A row references Victim A's
                    // live victim-only membership chain!
                    if (victimMembershipPkByTable.Count > 0
                        && table.UserOwnershipHopCount == 1
                        && table.DirectUserFkColumns.Count > 0
                        && TryFindDeepestMembershipFkForEntity(entityType, table.DirectUserFkColumns[0], victimMembershipPkByTable, ownershipResolver, out string? memberFkCol, out object? memberFkPk)
                        && !string.IsNullOrWhiteSpace(memberFkCol)
                        && memberFkPk is not null)
                    {
                        bool alreadyAnchoredInVictimMembership = await DoesParentHaveChildWithFkValueAsync(
                            db,
                            entityType,
                            table.DirectUserFkColumns[0],
                            primaryVictimUserId,
                            memberFkCol,
                            memberFkPk,
                            cancellationToken);
                        if (!alreadyAnchoredInVictimMembership)
                        {
                            Dictionary<string, object> anchoredVictimPks = new(victimPkByTable, StringComparer.OrdinalIgnoreCase);
                            foreach (KeyValuePair<string, object> kv in victimMembershipPkByTable)
                            {
                                anchoredVictimPks[kv.Key] = kv.Value;
                            }

                            Dictionary<string, object> anchoredFks = new(StringComparer.OrdinalIgnoreCase)
                            {
                                [table.DirectUserFkColumns[0]] = primaryVictimUserId
                            };
                            object? seededAnchoredPk = await TrySeedPrivateModelEntityAsync(
                                db,
                                entityType,
                                tenantAId,
                                ownerUserPk: primaryVictimUserId,
                                explicitFkColumnValues: anchoredFks,
                                knownVictimPksByTable: anchoredVictimPks,
                                cancellationToken: cancellationToken,
                                recordCanaryStrings: victimSeededCanaryValues);
                            if (seededAnchoredPk is not null)
                            {
                                victimPkByTable[table.NormalizedTableName] = seededAnchoredPk;
                                _logger?.Info(
                                    "[StatefulCrudAttackRunner] Step 5b anchored private victim row in '{Table}' (Pk={Pk}, {MemberFk}={MemberPk}) in Victim A's live membership hierarchy.",
                                    table.TableName,
                                    seededAnchoredPk,
                                    memberFkCol,
                                    memberFkPk);
                            }
                        }
                    }

                    // Step 5 (Shared-membership item inside Victim A's private hop-1 container):
                    // For any hop-2+ user-owned table (e.g. ReadingListItem) that links both to Victim A's private
                    // parent container (e.g. ReadingList) AND to one or more membership-scoped tables (e.g. Series,
                    // Volume, Chapter), ensure Victim A's primary private parent ALSO carries a child row pointing to
                    // the shared membership hierarchy so endpoints that filter by caller's library access still expose
                    // missing private-container authorization checks.
                    if (sharedPkByTable.Count > 0
                        && table.UserOwnershipHopCount >= 2
                        && table.OwnershipChainToUser.Count > 0)
                    {
                        EntityOwnershipFkHop parentHop = table.OwnershipChainToUser[0];
                        string normParent = SecurityEntityOwnershipResolver.NormalizeIdentifier(parentHop.PrincipalTableName);
                        if (victimPkByTable.TryGetValue(normParent, out object? victimParentPk)
                            && TryFindFirstSharedMembershipFkForEntity(entityType, parentHop.ForeignKeyColumn, sharedPkByTable, out string? sharedFkCol, out object? sharedFkPk)
                            && !string.IsNullOrWhiteSpace(sharedFkCol)
                            && sharedFkPk is not null)
                        {
                            bool alreadyHasSharedChild = await DoesParentHaveChildWithFkValueAsync(
                                db,
                                entityType,
                                parentHop.ForeignKeyColumn,
                                victimParentPk,
                                sharedFkCol,
                                sharedFkPk,
                                cancellationToken);
                            if (!alreadyHasSharedChild)
                            {
                                Dictionary<string, object> sharedMergedPks = new(victimPkByTable, StringComparer.OrdinalIgnoreCase);
                                foreach (KeyValuePair<string, object> kv in sharedPkByTable)
                                {
                                    sharedMergedPks[kv.Key] = kv.Value;
                                }

                                Dictionary<string, object> sharedChildFks = new(StringComparer.OrdinalIgnoreCase)
                                {
                                    [parentHop.ForeignKeyColumn] = victimParentPk
                                };
                                object? seededSharedItemPk = await TrySeedPrivateModelEntityAsync(
                                    db,
                                    entityType,
                                    tenantAId,
                                    ownerUserPk: primaryVictimUserId,
                                    explicitFkColumnValues: sharedChildFks,
                                    knownVictimPksByTable: sharedMergedPks,
                                    cancellationToken: cancellationToken);
                                if (seededSharedItemPk is not null)
                                {
                                    victimPkByTable.TryAdd(table.NormalizedTableName, seededSharedItemPk);
                                    _logger?.Info(
                                        "[StatefulCrudAttackRunner] Step 5 seeded shared-membership child row in '{Table}' (Pk={Pk}, ParentPk={ParentPk}) for private container probe.",
                                        table.TableName,
                                        seededSharedItemPk,
                                        victimParentPk);
                                }
                            }
                        }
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

        return new DirectOwnershipSeedContext(
            victimPkByTable,
            victimMembershipPkByTable,
            sharedPkByTable,
            victimSeededCanaryValues);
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
        CancellationToken cancellationToken,
        HashSet<string>? recordCanaryStrings = null)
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
        List<string>? pendingCanaryStrings = recordCanaryStrings is not null ? [] : null;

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
            bool isNullableCanaryString = targetType == typeof(string)
                && !prop.IsForeignKey()
                && !prop.IsConcurrencyToken
                && !IsStructuredParserStringColumn(prop.Name);
            bool shouldPopulate = !prop.IsNullable || isPk || prop.IsIndex() || prop.IsUniqueIndex() || isNullableCanaryString;
            if (!shouldPopulate)
            {
                continue;
            }

            object? sampleVal = BuildStep4SafePropertyValue(prop, targetType, clr.Name, uniqueTag);
            if (sampleVal is not null)
            {
                TryAssignConvertedPropertyValue(clrProp, instance, sampleVal);
                if (pendingCanaryStrings is not null
                    && !isPk
                    && targetType == typeof(string)
                    && sampleVal is string canaryStr
                    && canaryStr.Trim().Length >= 8)
                {
                    pendingCanaryStrings.Add(canaryStr.Trim());
                }
            }
        }

        try
        {
            db.Add(instance);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            object? generatedPk = pk.Properties[0].PropertyInfo?.GetValue(instance);
            db.ChangeTracker.Clear();
            if (recordCanaryStrings is not null && pendingCanaryStrings is not null)
            {
                foreach (string canary in pendingCanaryStrings)
                {
                    recordCanaryStrings.Add(canary);
                }
            }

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

    private async Task<object?> TryFindExistingSharedMembershipRootAsync(
        DbContext db,
        MembershipJoinInfo join,
        string victimUserPk,
        string attackerUserPk,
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
                string uCol = Quote(join.UserFkColumn);
                string rCol = Quote(join.ResourceFkColumn);

                using DbCommand cmd = conn.CreateCommand();
                cmd.CommandText = isSqlServer
                    ? $"SELECT TOP 1 a.{rCol} FROM {qualifiedJoin} a INNER JOIN {qualifiedJoin} b ON a.{rCol} = b.{rCol} WHERE a.{uCol} = @v AND b.{uCol} = @a"
                    : $"SELECT a.{rCol} FROM {qualifiedJoin} a INNER JOIN {qualifiedJoin} b ON a.{rCol} = b.{rCol} WHERE a.{uCol} = @v AND b.{uCol} = @a LIMIT 1";

                DbParameter pV = cmd.CreateParameter();
                pV.ParameterName = "@v";
                pV.Value = CoerceRawScalarParameter(victimUserPk);
                cmd.Parameters.Add(pV);

                DbParameter pA = cmd.CreateParameter();
                pA.ParameterName = "@a";
                pA.Value = CoerceRawScalarParameter(attackerUserPk);
                cmd.Parameters.Add(pA);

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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Step 5 could not query shared membership root in '{JoinTable}': {Message}",
                join.JoinTableName,
                ex.Message);
            return null;
        }
    }

    private async Task<object?> TryReadExistingChildPkByFkAsync(
        DbContext db,
        IEntityType entityType,
        string fkColumnName,
        object fkValue,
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
                    ? $"SELECT TOP 1 {Quote(pkCol)} FROM {qualified} WHERE {Quote(fkColumnName)} = @fk"
                    : $"SELECT {Quote(pkCol)} FROM {qualified} WHERE {Quote(fkColumnName)} = @fk LIMIT 1";
                DbParameter pFk = cmd.CreateParameter();
                pFk.ParameterName = "@fk";
                pFk.Value = fkValue is string s ? CoerceRawScalarParameter(s) : fkValue;
                cmd.Parameters.Add(pFk);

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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Step 5 could not query existing child PK in '{Table}' by '{FkCol}': {Message}",
                tableName,
                fkColumnName,
                ex.Message);
            return null;
        }
    }

    private static bool TryFindDeepestMembershipFkForEntity(
        IEntityType entityType,
        string ownerUserFkColumnName,
        Dictionary<string, object> victimMembershipPkByTable,
        SecurityEntityOwnershipResolver ownershipResolver,
        out string? membershipFkColumnName,
        out object? membershipFkValue)
    {
        membershipFkColumnName = null;
        membershipFkValue = null;
        int bestDepth = -1;

        string? tableName = entityType.GetTableName();
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return false;
        }

        StoreObjectIdentifier storeId = StoreObjectIdentifier.Table(tableName, entityType.GetSchema());
        foreach (IForeignKey fk in entityType.GetForeignKeys())
        {
            if (fk.Properties.Count != 1 || fk.PrincipalEntityType == entityType)
            {
                continue;
            }

            string fkCol = fk.Properties[0].GetColumnName(storeId) ?? fk.Properties[0].Name;
            if (string.Equals(fkCol, ownerUserFkColumnName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? principalTable = fk.PrincipalEntityType.GetTableName();
            if (string.IsNullOrWhiteSpace(principalTable))
            {
                continue;
            }

            string normPrincipal = SecurityEntityOwnershipResolver.NormalizeIdentifier(principalTable);
            if (!victimMembershipPkByTable.TryGetValue(normPrincipal, out object? pkVal))
            {
                continue;
            }

            int depth = ownershipResolver.GetMembershipTableInfo(principalTable)?.DepthFromMembershipRoot ?? 0;
            if (depth > bestDepth)
            {
                bestDepth = depth;
                membershipFkColumnName = fkCol;
                membershipFkValue = pkVal;
            }
        }

        return membershipFkColumnName is not null && membershipFkValue is not null;
    }

    private static bool TryFindFirstSharedMembershipFkForEntity(
        IEntityType entityType,
        string parentFkColumnName,
        Dictionary<string, object> sharedPkByTable,
        out string? sharedFkColumnName,
        out object? sharedFkValue)
    {
        sharedFkColumnName = null;
        sharedFkValue = null;

        string? tableName = entityType.GetTableName();
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return false;
        }

        StoreObjectIdentifier storeId = StoreObjectIdentifier.Table(tableName, entityType.GetSchema());
        foreach (IForeignKey fk in entityType.GetForeignKeys())
        {
            if (fk.Properties.Count != 1 || fk.PrincipalEntityType == entityType)
            {
                continue;
            }

            string fkCol = fk.Properties[0].GetColumnName(storeId) ?? fk.Properties[0].Name;
            if (string.Equals(fkCol, parentFkColumnName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? principalTable = fk.PrincipalEntityType.GetTableName();
            if (string.IsNullOrWhiteSpace(principalTable))
            {
                continue;
            }

            string normPrincipal = SecurityEntityOwnershipResolver.NormalizeIdentifier(principalTable);
            if (sharedPkByTable.TryGetValue(normPrincipal, out object? pkVal))
            {
                sharedFkColumnName = fkCol;
                sharedFkValue = pkVal;
                return true;
            }
        }

        return false;
    }

    private async Task<bool> DoesParentHaveChildWithFkValueAsync(
        DbContext db,
        IEntityType entityType,
        string parentFkColumnName,
        object parentFkValue,
        string secondaryFkColumnName,
        object secondaryFkValue,
        CancellationToken cancellationToken)
    {
        string? tableName = entityType.GetTableName();
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return false;
        }

        string? schemaName = entityType.GetSchema();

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
                    ? $"SELECT TOP 1 1 FROM {qualified} WHERE {Quote(parentFkColumnName)} = @p AND {Quote(secondaryFkColumnName)} = @s"
                    : $"SELECT 1 FROM {qualified} WHERE {Quote(parentFkColumnName)} = @p AND {Quote(secondaryFkColumnName)} = @s LIMIT 1";

                DbParameter pParent = cmd.CreateParameter();
                pParent.ParameterName = "@p";
                pParent.Value = parentFkValue is string ps ? CoerceRawScalarParameter(ps) : parentFkValue;
                cmd.Parameters.Add(pParent);

                DbParameter pSec = cmd.CreateParameter();
                pSec.ParameterName = "@s";
                pSec.Value = secondaryFkValue is string ss ? CoerceRawScalarParameter(ss) : secondaryFkValue;
                cmd.Parameters.Add(pSec);

                object? scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return scalar is not null && scalar != DBNull.Value;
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
                "[StatefulCrudAttackRunner] Step 5 could not check existing shared child row in '{Table}': {Message}",
                tableName,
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

    private static bool IsStructuredParserStringColumn(string propertyName)
    {
        return propertyName.Contains("Json", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Xml", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Filter", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Query", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Cron", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Regex", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Expression", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Config", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Setting", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Payload", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Stamp", StringComparison.OrdinalIgnoreCase);
    }

    private static object? BuildStep4SafePropertyValue(IProperty prop, Type targetType, string entityName, string uniqueTag)
    {
        if (targetType == typeof(string))
        {
            int maxLen = prop.GetMaxLength() ?? 48;
            string name = prop.Name;
            string raw = name.Contains("Email", StringComparison.OrdinalIgnoreCase)
                ? $"victim-{uniqueTag}@seed.local"
                : name.Contains("Host", StringComparison.OrdinalIgnoreCase)
                  || name.Contains("Url", StringComparison.OrdinalIgnoreCase)
                  || name.Contains("Uri", StringComparison.OrdinalIgnoreCase)
                    ? $"https://victim-{uniqueTag}.seed.local"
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

    private sealed record OptInSharingColumnOverride(
        Type DbContextType,
        string TableName,
        string? SchemaName,
        string PrimaryKeyColumn,
        object PrimaryKeyValue,
        string ColumnName,
        object OriginalValue,
        string Label);

    private static readonly string[] NegativeOrDestructiveBoolTokens =
    [
        "delete",
        "disable",
        "hide",
        "hidden",
        "lock",
        "archive",
        "block",
        "private",
        "restrict",
        "suspend",
        "ban",
        "revoke",
        "expire",
        "readonly",
        "spoiler",
        "collapse",
        "blur",
        "ignore",
        "suppress",
        "deny",
        "forbid",
        "mute",
        "optout"
    ];

    private static bool IsNegativeOrDestructiveBooleanName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        string lower = name.ToLowerInvariant();
        if (lower.StartsWith("no", StringComparison.Ordinal) && lower.Length > 2 && char.IsUpper(name[2]))
        {
            return true;
        }

        return NegativeOrDestructiveBoolTokens.Any(tok => lower.Contains(tok, StringComparison.Ordinal));
    }

    private static bool IsBooleanColumnReferencedInSelectWhere(
        string boolColumnName,
        IReadOnlyList<SqlStatementEvidenceRecord> tableSelectStatements)
    {
        if (string.IsNullOrWhiteSpace(boolColumnName) || tableSelectStatements.Count == 0)
        {
            return false;
        }

        string normCol = SecurityEntityOwnershipResolver.NormalizeIdentifier(boolColumnName);
        foreach (SqlStatementEvidenceRecord stmt in tableSelectStatements)
        {
            if (stmt.WherePredicates.Any(p =>
                string.Equals(SecurityEntityOwnershipResolver.NormalizeIdentifier(p.ColumnName), normCol, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(stmt.CommandText))
            {
                int whereIdx = stmt.CommandText.IndexOf("WHERE", StringComparison.OrdinalIgnoreCase);
                if (whereIdx >= 0)
                {
                    string wherePart = stmt.CommandText[whereIdx..];
                    if (Regex.IsMatch(wherePart, $@"(?<![A-Za-z0-9_]){Regex.Escape(boolColumnName)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Step 4b (Membership-Boundary Opt-In Sharing Counterfactual):
    /// When a membership-restricted GET probe (for a container Attacker B has ZERO membership in) returns
    /// HTTP 200/204 empty after executing SELECTs against hop-1 user-owned tables, temporarily flips:
    /// (A) SQL WHERE-referenced positive boolean columns on Victim A's rows (e.g. <c>ReadingList.Promoted</c>), and/or
    /// (B) Positive boolean properties inside EF value-converted JSON object columns on Victim A &amp; Attacker B
    ///     preferences rows (e.g. <c>AppUserPreferences.SocialPreferences</c>).
    /// Callers MUST always invoke <see cref="RestoreMembershipBoundaryOptInSharingAsync"/> inside a <c>finally</c> block.
    /// </summary>
    private async Task<List<OptInSharingColumnOverride>> TryEnableMembershipBoundaryOptInSharingAsync(
        IServiceProvider hostServices,
        SecurityEntityOwnershipResolver ownershipResolver,
        IReadOnlyList<SqlStatementEvidenceRecord> attackerSqlStatements,
        string primaryVictimUserId,
        string primaryAttackerUserId,
        CancellationToken cancellationToken)
    {
        List<OptInSharingColumnOverride> overrides = [];
        IServiceScopeFactory? scopeFactory = hostServices.GetService<IServiceScopeFactory>();
        if (scopeFactory is null || attackerSqlStatements.Count == 0)
        {
            return overrides;
        }

        Dictionary<string, List<SqlStatementEvidenceRecord>> selectsByNormTable = new(StringComparer.OrdinalIgnoreCase);
        foreach (SqlStatementEvidenceRecord stmt in attackerSqlStatements)
        {
            if (!stmt.IsProbeAttributed || !string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            HashSet<string> touched = new(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(stmt.TableName))
            {
                touched.Add(SecurityEntityOwnershipResolver.NormalizeIdentifier(stmt.TableName));
            }

            foreach (string t in stmt.TablesReferenced)
            {
                if (!string.IsNullOrWhiteSpace(t))
                {
                    touched.Add(SecurityEntityOwnershipResolver.NormalizeIdentifier(t));
                }
            }

            foreach (string norm in touched)
            {
                if (!selectsByNormTable.TryGetValue(norm, out List<SqlStatementEvidenceRecord>? list))
                {
                    list = [];
                    selectsByNormTable[norm] = list;
                }

                list.Add(stmt);
            }
        }

        List<(TableUserOwnershipInfo TableInfo, List<SqlStatementEvidenceRecord> Selects)> candidateTables = [];
        foreach (KeyValuePair<string, List<SqlStatementEvidenceRecord>> kv in selectsByNormTable)
        {
            TableUserOwnershipInfo? tableInfo = ownershipResolver.GetTableOwnership(kv.Key);
            if (tableInfo is null
                || tableInfo.IsUserTable
                || tableInfo.IsRbacTable
                || tableInfo.UserOwnershipHopCount != 1
                || tableInfo.DirectUserFkColumns.Count == 0)
            {
                continue;
            }

            candidateTables.Add((tableInfo, kv.Value));
        }

        if (candidateTables.Count == 0)
        {
            return overrides;
        }

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();

        foreach (IGrouping<Type, (TableUserOwnershipInfo TableInfo, List<SqlStatementEvidenceRecord> Selects)> ctxGroup
            in candidateTables.GroupBy(static c => c.TableInfo.DbContextType))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(ctxGroup.Key) is not DbContext db)
                {
                    continue;
                }

                DbConnection conn = db.Database.GetDbConnection();
                bool openedHere = conn.State != ConnectionState.Open;
                if (openedHere)
                {
                    await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    string provider = db.Database.ProviderName ?? string.Empty;
                    string Quote(string ident) =>
                        provider.Contains("SqlServer", StringComparison.OrdinalIgnoreCase)
                            ? $"[{ident.Replace("]", "]]", StringComparison.Ordinal)}]"
                            : provider.Contains("MySql", StringComparison.OrdinalIgnoreCase)
                                ? $"`{ident.Replace("`", "``", StringComparison.Ordinal)}`"
                                : $"\"{ident.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

                    foreach ((TableUserOwnershipInfo tableInfo, List<SqlStatementEvidenceRecord> selects) in ctxGroup)
                    {
                        IEntityType? entityType = FindEntityTypeByNormalizedTableName(db.Model, tableInfo.NormalizedTableName);
                        if (entityType is null)
                        {
                            continue;
                        }

                        IKey? pk = entityType.FindPrimaryKey();
                        string? rawTable = entityType.GetTableName();
                        if (pk is null || pk.Properties.Count != 1 || string.IsNullOrWhiteSpace(rawTable))
                        {
                            continue;
                        }

                        string? schemaName = entityType.GetSchema();
                        StoreObjectIdentifier storeId = StoreObjectIdentifier.Table(rawTable, schemaName);
                        string pkCol = pk.Properties[0].GetColumnName(storeId) ?? pk.Properties[0].Name;
                        string userFkCol = tableInfo.DirectUserFkColumns[0];
                        string qualifiedTable = string.IsNullOrWhiteSpace(schemaName)
                            ? Quote(rawTable)
                            : $"{Quote(schemaName)}.{Quote(rawTable)}";

                        // Mechanism A: Direct SQL WHERE-referenced positive boolean columns on Victim A's rows.
                        foreach (string boolCol in tableInfo.BooleanColumnNames ?? [])
                        {
                            if (IsNegativeOrDestructiveBooleanName(boolCol)
                                || !IsBooleanColumnReferencedInSelectWhere(boolCol, selects))
                            {
                                continue;
                            }

                            List<(object PkVal, object OrigVal)> victimRowsToFlip = [];
                            using (DbCommand readCmd = conn.CreateCommand())
                            {
                                readCmd.CommandText =
                                    $"SELECT {Quote(pkCol)}, {Quote(boolCol)} FROM {qualifiedTable} WHERE {Quote(userFkCol)} = @uid";
                                DbParameter pUid = readCmd.CreateParameter();
                                pUid.ParameterName = "@uid";
                                pUid.Value = CoerceRawScalarParameter(primaryVictimUserId);
                                readCmd.Parameters.Add(pUid);

                                using DbDataReader reader = await readCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                                {
                                    if (reader.IsDBNull(0) || reader.IsDBNull(1))
                                    {
                                        continue;
                                    }

                                    object pkVal = reader.GetValue(0);
                                    object origVal = reader.GetValue(1);
                                    string origStr = Convert.ToString(origVal, CultureInfo.InvariantCulture) ?? string.Empty;
                                    bool isFalse = origStr is "0" or "false" or "False" or "FALSE";
                                    if (isFalse)
                                    {
                                        victimRowsToFlip.Add((pkVal, origVal));
                                    }
                                }
                            }

                            foreach ((object pkVal, object origVal) in victimRowsToFlip.Take(4))
                            {
                                using DbCommand updCmd = conn.CreateCommand();
                                updCmd.CommandText =
                                    $"UPDATE {qualifiedTable} SET {Quote(boolCol)} = @newVal WHERE {Quote(pkCol)} = @pk";
                                DbParameter pNew = updCmd.CreateParameter();
                                pNew.ParameterName = "@newVal";
                                pNew.Value = origVal is bool ? true : 1;
                                updCmd.Parameters.Add(pNew);

                                DbParameter pPk = updCmd.CreateParameter();
                                pPk.ParameterName = "@pk";
                                pPk.Value = pkVal;
                                updCmd.Parameters.Add(pPk);

                                int updated = await updCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                                if (updated > 0)
                                {
                                    overrides.Add(new OptInSharingColumnOverride(
                                        ctxGroup.Key,
                                        rawTable,
                                        schemaName,
                                        pkCol,
                                        pkVal,
                                        boolCol,
                                        origVal,
                                        $"{rawTable}.{boolCol}=true"));
                                }
                            }
                        }

                        // Mechanism B: EF value-converted JSON object columns containing writable bool properties
                        // on read user-owned preferences tables (e.g. AppUserPreferences.SocialPreferences).
                        foreach (IProperty prop in entityType.GetProperties())
                        {
                            if (prop.GetValueConverter() is null)
                            {
                                continue;
                            }

                            Type clr = prop.ClrType;
                            if (!clr.IsClass
                                || clr == typeof(string)
                                || typeof(IEnumerable).IsAssignableFrom(clr))
                            {
                                continue;
                            }

                            bool hasPositiveBoolProp = clr
                                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                                .Any(p => p.CanWrite
                                    && p.PropertyType == typeof(bool)
                                    && !IsNegativeOrDestructiveBooleanName(p.Name));
                            if (!hasPositiveBoolProp)
                            {
                                continue;
                            }

                            string jsonCol = prop.GetColumnName(storeId) ?? prop.Name;
                            foreach (string targetUid in new[] { primaryVictimUserId, primaryAttackerUserId })
                            {
                                List<(object PkVal, string OrigJson, string MutatedJson, List<string> FlippedKeys)> jsonUpdates = [];
                                using (DbCommand readCmd = conn.CreateCommand())
                                {
                                    readCmd.CommandText =
                                        $"SELECT {Quote(pkCol)}, {Quote(jsonCol)} FROM {qualifiedTable} WHERE {Quote(userFkCol)} = @uid";
                                    DbParameter pUid = readCmd.CreateParameter();
                                    pUid.ParameterName = "@uid";
                                    pUid.Value = CoerceRawScalarParameter(targetUid);
                                    readCmd.Parameters.Add(pUid);

                                    using DbDataReader reader = await readCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                                    {
                                        if (reader.IsDBNull(0) || reader.IsDBNull(1))
                                        {
                                            continue;
                                        }

                                        object pkVal = reader.GetValue(0);
                                        string? origJson = reader.GetValue(1) as string;
                                        if (string.IsNullOrWhiteSpace(origJson) || !origJson.TrimStart().StartsWith('{'))
                                        {
                                            continue;
                                        }

                                        try
                                        {
                                            JsonNode? parsed = JsonNode.Parse(origJson);
                                            if (parsed is not JsonObject obj)
                                            {
                                                continue;
                                            }

                                            List<string> flippedKeys = [];
                                            foreach (KeyValuePair<string, JsonNode?> kv in obj.ToList())
                                            {
                                                if (kv.Value is JsonValue jv
                                                    && jv.TryGetValue(out bool bVal)
                                                    && !bVal
                                                    && !IsNegativeOrDestructiveBooleanName(kv.Key))
                                                {
                                                    obj[kv.Key] = JsonValue.Create(true);
                                                    flippedKeys.Add(kv.Key);
                                                }
                                            }

                                            if (flippedKeys.Count > 0)
                                            {
                                                jsonUpdates.Add((pkVal, origJson, obj.ToJsonString(), flippedKeys));
                                            }
                                        }
                                        catch (Exception ex)
                                        {
                                            _logger?.Debug(
                                                "[StatefulCrudAttackRunner] Could not parse JSON preference column '{Table}.{Col}': {Message}",
                                                rawTable,
                                                jsonCol,
                                                ex.Message);
                                        }
                                    }
                                }

                                foreach ((object pkVal, string origJson, string mutatedJson, List<string> flippedKeys) in jsonUpdates.Take(2))
                                {
                                    using DbCommand updCmd = conn.CreateCommand();
                                    updCmd.CommandText =
                                        $"UPDATE {qualifiedTable} SET {Quote(jsonCol)} = @newVal WHERE {Quote(pkCol)} = @pk";
                                    DbParameter pNew = updCmd.CreateParameter();
                                    pNew.ParameterName = "@newVal";
                                    pNew.Value = mutatedJson;
                                    updCmd.Parameters.Add(pNew);

                                    DbParameter pPk = updCmd.CreateParameter();
                                    pPk.ParameterName = "@pk";
                                    pPk.Value = pkVal;
                                    updCmd.Parameters.Add(pPk);

                                    int updated = await updCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                                    if (updated > 0)
                                    {
                                        overrides.Add(new OptInSharingColumnOverride(
                                            ctxGroup.Key,
                                            rawTable,
                                            schemaName,
                                            pkCol,
                                            pkVal,
                                            jsonCol,
                                            origJson,
                                            $"{rawTable}.{jsonCol}[{string.Join(",", flippedKeys.Take(4))}]=true"));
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
                _logger?.Debug(
                    "[StatefulCrudAttackRunner] Opt-in sharing counterfactual toggle skipped for DbContext '{DbContext}': {Message}",
                    ctxGroup.Key.Name,
                    ex.Message);
            }
        }

        return overrides;
    }

    private async Task RestoreMembershipBoundaryOptInSharingAsync(
        IServiceProvider hostServices,
        IReadOnlyList<OptInSharingColumnOverride> overrides)
    {
        if (overrides.Count == 0)
        {
            return;
        }

        IServiceScopeFactory? scopeFactory = hostServices.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return;
        }

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();

        foreach (IGrouping<Type, OptInSharingColumnOverride> ctxGroup in overrides.GroupBy(static o => o.DbContextType))
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(ctxGroup.Key) is not DbContext db)
                {
                    continue;
                }

                DbConnection conn = db.Database.GetDbConnection();
                bool openedHere = conn.State != ConnectionState.Open;
                if (openedHere)
                {
                    await conn.OpenAsync(CancellationToken.None).ConfigureAwait(false);
                }

                try
                {
                    string provider = db.Database.ProviderName ?? string.Empty;
                    string Quote(string ident) =>
                        provider.Contains("SqlServer", StringComparison.OrdinalIgnoreCase)
                            ? $"[{ident.Replace("]", "]]", StringComparison.Ordinal)}]"
                            : provider.Contains("MySql", StringComparison.OrdinalIgnoreCase)
                                ? $"`{ident.Replace("`", "``", StringComparison.Ordinal)}`"
                                : $"\"{ident.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

                    foreach (OptInSharingColumnOverride ov in ctxGroup)
                    {
                        string qualifiedTable = string.IsNullOrWhiteSpace(ov.SchemaName)
                            ? Quote(ov.TableName)
                            : $"{Quote(ov.SchemaName)}.{Quote(ov.TableName)}";

                        using DbCommand restoreCmd = conn.CreateCommand();
                        restoreCmd.CommandText =
                            $"UPDATE {qualifiedTable} SET {Quote(ov.ColumnName)} = @origVal WHERE {Quote(ov.PrimaryKeyColumn)} = @pk";
                        DbParameter pOrig = restoreCmd.CreateParameter();
                        pOrig.ParameterName = "@origVal";
                        pOrig.Value = ov.OriginalValue;
                        restoreCmd.Parameters.Add(pOrig);

                        DbParameter pPk = restoreCmd.CreateParameter();
                        pPk.ParameterName = "@pk";
                        pPk.Value = ov.PrimaryKeyValue;
                        restoreCmd.Parameters.Add(pPk);

                        await restoreCmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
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
                _logger?.Debug(
                    "[StatefulCrudAttackRunner] Could not restore opt-in sharing override for DbContext '{DbContext}': {Message}",
                    ctxGroup.Key.Name,
                    ex.Message);
            }
        }
    }

    /// <summary>
    /// Aspect 2 Step 6 (Proactive membership-filter &amp; year query population for user-scoped reads):
    /// Inspects the endpoint's query parameters (including expanded properties of <c>[FromQuery]</c> filter DTOs)
    /// and populates any collection/scalar membership filter parameter (e.g. <c>Libraries</c> matching the discovered
    /// <c>Library</c> membership table) with the shared-membership PK (so both Victim A and Attacker B pass
    /// membership-intersection filters, isolating the user-privacy check), and sets numeric <c>year</c> params
    /// to the current UTC year.
    /// </summary>
    private static Dictionary<string, string> BuildUserIdReadQueryOverrides(
        DirectOwnershipProbeTarget target,
        string primaryVictimUserId,
        DirectOwnershipSeedContext seedContext)
    {
        Dictionary<string, string> overrides = new(StringComparer.OrdinalIgnoreCase)
        {
            [target.Binding.ParameterName] = primaryVictimUserId
        };

        Dictionary<string, object> preferredMembershipPks = new(seedContext.VictimMembershipPkByTable, StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, object> kvp in seedContext.SharedPkByTable)
        {
            preferredMembershipPks[kvp.Key] = kvp.Value;
        }

        foreach (MApiParameterDescriptor param in target.Endpoint.Transport.Parameters)
        {
            if (!string.Equals(param.Source, "Query", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(param.Name)
                || string.Equals(param.Name, target.Binding.ParameterName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (EndpointPayloadSynthesizer.IsComplexQueryWrapperType(param.TypeName))
            {
                Type? wrapperType = EndpointPayloadSynthesizer.ResolveClrType(param.TypeName);
                if (wrapperType is null)
                {
                    continue;
                }

                foreach (PropertyInfo prop in wrapperType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!prop.CanWrite || prop.GetIndexParameters().Length > 0 || overrides.ContainsKey(prop.Name))
                    {
                        continue;
                    }

                    if (TryMatchMembershipFilterParameter(prop.Name, prop.PropertyType, preferredMembershipPks, out string matchedPk))
                    {
                        overrides[prop.Name] = matchedPk;
                    }
                }

                continue;
            }

            if (string.Equals(param.Name, "year", StringComparison.OrdinalIgnoreCase)
                && (param.TypeName?.Contains("Int", StringComparison.OrdinalIgnoreCase) == true
                    || param.TypeName?.Contains("long", StringComparison.OrdinalIgnoreCase) == true))
            {
                overrides[param.Name] = DateTime.UtcNow.Year.ToString(CultureInfo.InvariantCulture);
                continue;
            }

            if (!overrides.ContainsKey(param.Name))
            {
                Type? clrType = EndpointPayloadSynthesizer.ResolveClrType(param.TypeName);
                if (TryMatchMembershipFilterParameter(param.Name, clrType, preferredMembershipPks, out string matchedPk))
                {
                    overrides[param.Name] = matchedPk;
                }
            }
        }

        return overrides;
    }

    private static bool TryMatchMembershipFilterParameter(
        string paramName,
        Type? clrType,
        IReadOnlyDictionary<string, object> membershipPks,
        out string matchedPk)
    {
        matchedPk = string.Empty;
        if (membershipPks.Count == 0 || string.IsNullOrWhiteSpace(paramName))
        {
            return false;
        }

        if (clrType is not null)
        {
            Type unwrapped = Nullable.GetUnderlyingType(clrType) ?? clrType;
            bool isNumericOrGuid = unwrapped == typeof(int)
                || unwrapped == typeof(long)
                || unwrapped == typeof(Guid)
                || unwrapped == typeof(string);
            bool isCollectionOfNumericOrGuid = false;
            if (!isNumericOrGuid && unwrapped != typeof(string) && typeof(IEnumerable).IsAssignableFrom(unwrapped))
            {
                Type? elem = unwrapped.IsArray
                    ? unwrapped.GetElementType()
                    : unwrapped.GetInterfaces()
                        .FirstOrDefault(static i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                        ?.GetGenericArguments()[0];
                if (elem is not null)
                {
                    Type elemUnwrapped = Nullable.GetUnderlyingType(elem) ?? elem;
                    isCollectionOfNumericOrGuid = elemUnwrapped == typeof(int)
                        || elemUnwrapped == typeof(long)
                        || elemUnwrapped == typeof(Guid)
                        || elemUnwrapped == typeof(string);
                }
            }

            if (!isNumericOrGuid && !isCollectionOfNumericOrGuid)
            {
                return false;
            }
        }

        string stem = paramName.Length > 3 && paramName.EndsWith("Ids", StringComparison.OrdinalIgnoreCase)
            ? paramName[..^3]
            : paramName.Length > 2 && paramName.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                ? paramName[..^2]
                : paramName;
        string norm = SecurityEntityOwnershipResolver.NormalizeIdentifier(stem);
        if (string.IsNullOrWhiteSpace(norm))
        {
            return false;
        }

        string[] candidates =
        [
            norm,
            norm.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && norm.Length > 3 ? norm[..^3] + "y" : norm,
            norm.EndsWith("es", StringComparison.OrdinalIgnoreCase) && norm.Length > 3 ? norm[..^2] : norm,
            norm.EndsWith("s", StringComparison.OrdinalIgnoreCase) && norm.Length > 2 ? norm[..^1] : norm,
            norm + "s",
            norm.EndsWith("y", StringComparison.OrdinalIgnoreCase) && norm.Length > 2 ? norm[..^1] + "ies" : norm
        ];

        foreach (string candidate in candidates)
        {
            if (membershipPks.TryGetValue(candidate, out object? val) && val is not null)
            {
                string? s = val.ToString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    matchedPk = s;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Aspect 2 Step 6 (SQL-driven seeding for user-scoped statistics/profile reads):
    /// When an Owner baseline on a <c>userId</c>-parameterized read returns <c>OwnerBaselineEmptyOrNull</c>,
    /// parses the mapped EF Core tables referenced in the Owner baseline's <c>SELECT</c> SQL statements,
    /// topologically orders them by FK dependencies, and ensures 1 live Victim A row exists in each empty
    /// referenced table (including lookup entities, 1-to-1 metadata children, user-owned activity tables
    /// anchored in the shared membership hierarchy, and composite-PK / implicit many-to-many join tables)
    /// inside <see cref="ScopedEfSqlAuditListener.BeginSuppression"/>.
    /// </summary>
    private async Task<bool> TrySeedTablesFromOwnerBaselineSqlAsync(
        IServiceProvider hostServices,
        SecurityEntityOwnershipResolver ownershipResolver,
        DirectOwnershipSeedContext seedContext,
        IReadOnlyList<SqlStatementEvidenceRecord>? ownerSqlStatements,
        string primaryVictimUserId,
        string tenantAId,
        CancellationToken cancellationToken)
    {
        if (ownerSqlStatements is null || ownerSqlStatements.Count == 0)
        {
            return false;
        }

        IServiceScopeFactory? scopeFactory = hostServices.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return false;
        }

        HashSet<string> referencedTables = new(StringComparer.OrdinalIgnoreCase);
        StringBuilder combinedSql = new();
        foreach (SqlStatementEvidenceRecord stmt in ownerSqlStatements)
        {
            string? cmdText = stmt.CommandText;
            if (!string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(cmdText))
            {
                continue;
            }

            combinedSql.AppendLine(cmdText);
            foreach (Match m in Step6SqlTableReferenceRegex.Matches(cmdText))
            {
                string rawTable = m.Groups[1].Success ? m.Groups[1].Value
                    : m.Groups[2].Success ? m.Groups[2].Value
                    : m.Groups[3].Success ? m.Groups[3].Value
                    : m.Groups[4].Value;
                string norm = SecurityEntityOwnershipResolver.NormalizeIdentifier(rawTable);
                if (!string.IsNullOrWhiteSpace(norm))
                {
                    referencedTables.Add(norm);
                }
            }
        }

        if (referencedTables.Count == 0)
        {
            return false;
        }

        string fullOwnerSql = combinedSql.ToString();
        bool seededAnyRow = false;

        // Build anchor PK map: Victim A's direct rows overlaid with Shared membership hierarchy (so both
        // Victim A and Attacker B pass membership intersection filters on shared libraries/projects).
        Dictionary<string, object> anchorPks = new(seedContext.VictimPkByTable, StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, object> kvp in seedContext.SharedPkByTable)
        {
            anchorPks[kvp.Key] = kvp.Value;
        }

        HashSet<Type> dbContextTypes =
        [
            .. ownershipResolver.GetAllMappedTables().Select(static t => t.DbContextType)
        ];

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();

        foreach (Type dbContextType in dbContextTypes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(dbContextType) is not DbContext db)
                {
                    continue;
                }

                Dictionary<string, IEntityType> matchedEntities = new(StringComparer.OrdinalIgnoreCase);
                foreach (IEntityType entity in db.Model.GetEntityTypes())
                {
                    if (entity.IsOwned() || entity.ClrType.IsAbstract)
                    {
                        continue;
                    }

                    string? tName = entity.GetTableName();
                    if (string.IsNullOrWhiteSpace(tName))
                    {
                        continue;
                    }

                    string norm = SecurityEntityOwnershipResolver.NormalizeIdentifier(tName);
                    if (!referencedTables.Contains(norm))
                    {
                        continue;
                    }

                    TableUserOwnershipInfo? mappedInfo = ownershipResolver.GetTableOwnership(tName);
                    if (mappedInfo is { IsUserTable: true } or { IsRbacTable: true })
                    {
                        continue;
                    }

                    matchedEntities.TryAdd(norm, entity);
                }

                if (matchedEntities.Count == 0)
                {
                    continue;
                }

                List<IEntityType> orderedEntities = TopologicallyOrderEntitiesByFk(matchedEntities);

                foreach (IEntityType entityType in orderedEntities)
                {
                    string? rawTableName = entityType.GetTableName();
                    if (string.IsNullOrWhiteSpace(rawTableName))
                    {
                        continue;
                    }

                    string tableName = rawTableName;
                    string normTable = SecurityEntityOwnershipResolver.NormalizeIdentifier(tableName);
                    IKey? pk = entityType.FindPrimaryKey();
                    if (pk is null || pk.Properties.Count == 0)
                    {
                        continue;
                    }

                    // Case A: Composite-PK join table (including EF Core implicit many-to-many property-bag join tables
                    // such as GenreSeriesMetadata, SeriesMetadataTag, and explicit composite join entities like ChapterPeople).
                    if (pk.Properties.Count >= 2)
                    {
                        bool insertedJoin = await TrySeedCompositeJoinTableFromSqlAsync(
                            db,
                            entityType,
                            anchorPks,
                            fullOwnerSql,
                            cancellationToken).ConfigureAwait(false);
                        if (insertedJoin)
                        {
                            seededAnyRow = true;
                        }

                        continue;
                    }

                    if (entityType.HasSharedClrType)
                    {
                        continue;
                    }

                    TableUserOwnershipInfo? ownershipInfo = ownershipResolver.GetTableOwnership(tableName);

                    // Case B: User-owned table (hops 1..4) — ensure Victim A has a row anchored in the shared membership hierarchy.
                    if (ownershipInfo is { HasUserOwnershipPath: true })
                    {
                        Dictionary<string, object> explicitFks = new(StringComparer.OrdinalIgnoreCase);
                        string? ownerParentFkCol = null;
                        object? ownerParentPkVal = null;
                        if (ownershipInfo.UserOwnershipHopCount == 1 && ownershipInfo.DirectUserFkColumns.Count > 0)
                        {
                            ownerParentFkCol = ownershipInfo.DirectUserFkColumns[0];
                            ownerParentPkVal = primaryVictimUserId;
                            explicitFks[ownerParentFkCol] = primaryVictimUserId;
                        }
                        else if (ownershipInfo.UserOwnershipHopCount >= 2 && ownershipInfo.OwnershipChainToUser.Count > 0)
                        {
                            EntityOwnershipFkHop firstHop = ownershipInfo.OwnershipChainToUser[0];
                            string normParent = SecurityEntityOwnershipResolver.NormalizeIdentifier(firstHop.PrincipalTableName);
                            if (anchorPks.TryGetValue(normParent, out object? parentPk))
                            {
                                ownerParentFkCol = firstHop.ForeignKeyColumn;
                                ownerParentPkVal = parentPk;
                                explicitFks[ownerParentFkCol] = parentPk;
                            }
                        }

                        if (ownerParentFkCol is null || ownerParentPkVal is null)
                        {
                            continue;
                        }

                        // Check if Victim A already has a row linked to the shared membership root (if this entity references one).
                        bool alreadySeededForAnchor = false;
                        if (TryFindFirstSharedMembershipFkForEntity(entityType, ownerParentFkCol, seedContext.SharedPkByTable, out string? sharedFkCol, out object? sharedFkPk)
                            && !string.IsNullOrWhiteSpace(sharedFkCol)
                            && sharedFkPk is not null)
                        {
                            alreadySeededForAnchor = await DoesParentHaveChildWithFkValueAsync(
                                db,
                                entityType,
                                ownerParentFkCol,
                                ownerParentPkVal,
                                sharedFkCol,
                                sharedFkPk,
                                cancellationToken).ConfigureAwait(false);
                        }
                        else if (anchorPks.ContainsKey(normTable))
                        {
                            alreadySeededForAnchor = true;
                        }

                        if (!alreadySeededForAnchor)
                        {
                            object? seededPk = await TrySeedPrivateModelEntityAsync(
                                db,
                                entityType,
                                tenantAId,
                                ownerUserPk: primaryVictimUserId,
                                explicitFkColumnValues: explicitFks,
                                knownVictimPksByTable: anchorPks,
                                cancellationToken: cancellationToken,
                                recordCanaryStrings: seedContext.VictimSeededCanaryValues).ConfigureAwait(false);

                            if (seededPk is not null)
                            {
                                anchorPks[normTable] = seededPk;
                                seedContext.VictimPkByTable[normTable] = seededPk;
                                seededAnyRow = true;
                            }
                        }

                        continue;
                    }

                    // Case C: Non-user-owned child/metadata table with an FK to an already-anchored entity
                    // (e.g. SeriesMetadata -> Series_S) or standalone lookup table (e.g. Genre, Tag, Person).
                    StoreObjectIdentifier storeId = StoreObjectIdentifier.Table(tableName, entityType.GetSchema());
                    string? anchorFkCol = null;
                    object? anchorFkVal = null;
                    foreach (IForeignKey fk in entityType.GetForeignKeys())
                    {
                        if (fk.Properties.Count != 1 || fk.PrincipalEntityType == entityType)
                        {
                            continue;
                        }

                        string? principalTable = fk.PrincipalEntityType.GetTableName();
                        if (string.IsNullOrWhiteSpace(principalTable))
                        {
                            continue;
                        }

                        string normPrincipal = SecurityEntityOwnershipResolver.NormalizeIdentifier(principalTable);
                        if (anchorPks.TryGetValue(normPrincipal, out object? principalPk))
                        {
                            anchorFkCol = fk.Properties[0].GetColumnName(storeId) ?? fk.Properties[0].Name;
                            anchorFkVal = principalPk;
                            break;
                        }
                    }

                    if (anchorFkCol is not null && anchorFkVal is not null)
                    {
                        object? existingChildPk = await TryReadExistingChildPkByFkAsync(
                            db,
                            entityType,
                            anchorFkCol,
                            anchorFkVal,
                            cancellationToken).ConfigureAwait(false);
                        if (existingChildPk is not null)
                        {
                            anchorPks[normTable] = existingChildPk;
                            continue;
                        }

                        Dictionary<string, object> explicitFks = new(StringComparer.OrdinalIgnoreCase)
                        {
                            [anchorFkCol] = anchorFkVal
                        };
                        object? seededChildPk = await TrySeedPrivateModelEntityAsync(
                            db,
                            entityType,
                            tenantAId,
                            ownerUserPk: null,
                            explicitFkColumnValues: explicitFks,
                            knownVictimPksByTable: anchorPks,
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        if (seededChildPk is not null)
                        {
                            anchorPks[normTable] = seededChildPk;
                            seededAnyRow = true;
                        }
                    }
                    else
                    {
                        object? existingAnyPk = await TryReadFirstPrimaryKeyValueSqlAsync(db, entityType, cancellationToken).ConfigureAwait(false);
                        if (existingAnyPk is not null)
                        {
                            anchorPks.TryAdd(normTable, existingAnyPk);
                            continue;
                        }

                        object? seededLookupPk = await TrySeedPrivateModelEntityAsync(
                            db,
                            entityType,
                            tenantAId,
                            ownerUserPk: null,
                            explicitFkColumnValues: null,
                            knownVictimPksByTable: anchorPks,
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        if (seededLookupPk is not null)
                        {
                            anchorPks[normTable] = seededLookupPk;
                            seededAnyRow = true;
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
                    "[StatefulCrudAttackRunner] Step 6 SQL-driven user-stats seeding skipped for DbContext '{DbContext}': {Message}",
                    dbContextType.Name,
                    ex.Message);
            }
        }

        return seededAnyRow;
    }

    private static List<IEntityType> TopologicallyOrderEntitiesByFk(Dictionary<string, IEntityType> entitiesByNormTable)
    {
        List<IEntityType> ordered = [];
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> inStack = new(StringComparer.OrdinalIgnoreCase);

        void Visit(string normTable)
        {
            if (visited.Contains(normTable) || !inStack.Add(normTable))
            {
                return;
            }

            if (entitiesByNormTable.TryGetValue(normTable, out IEntityType? entity))
            {
                foreach (IForeignKey fk in entity.GetForeignKeys())
                {
                    string? pTable = fk.PrincipalEntityType.GetTableName();
                    if (!string.IsNullOrWhiteSpace(pTable))
                    {
                        string normP = SecurityEntityOwnershipResolver.NormalizeIdentifier(pTable);
                        if (!string.Equals(normP, normTable, StringComparison.OrdinalIgnoreCase)
                            && entitiesByNormTable.ContainsKey(normP))
                        {
                            Visit(normP);
                        }
                    }
                }

                ordered.Add(entity);
            }

            inStack.Remove(normTable);
            visited.Add(normTable);
        }

        foreach (string key in entitiesByNormTable.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase))
        {
            Visit(key);
        }

        return ordered;
    }

    private async Task<bool> TrySeedCompositeJoinTableFromSqlAsync(
        DbContext db,
        IEntityType entityType,
        IReadOnlyDictionary<string, object> anchorPks,
        string ownerSql,
        CancellationToken cancellationToken)
    {
        string? tableName = entityType.GetTableName();
        IKey? pk = entityType.FindPrimaryKey();
        if (string.IsNullOrWhiteSpace(tableName) || pk is null || pk.Properties.Count < 2)
        {
            return false;
        }

        StoreObjectIdentifier storeId = StoreObjectIdentifier.Table(tableName, entityType.GetSchema());
        Dictionary<string, object> columnValues = new(StringComparer.OrdinalIgnoreCase);

        foreach (IForeignKey fk in entityType.GetForeignKeys())
        {
            if (fk.Properties.Count != 1)
            {
                continue;
            }

            string? principalTable = fk.PrincipalEntityType.GetTableName();
            if (string.IsNullOrWhiteSpace(principalTable))
            {
                return false;
            }

            string normPrincipal = SecurityEntityOwnershipResolver.NormalizeIdentifier(principalTable);
            if (!anchorPks.TryGetValue(normPrincipal, out object? principalPk))
            {
                return false;
            }

            string colName = fk.Properties[0].GetColumnName(storeId) ?? fk.Properties[0].Name;
            columnValues[colName] = CoerceRawScalarParameter(principalPk.ToString() ?? string.Empty);
        }

        // Populate any remaining non-FK primary key or non-nullable properties (e.g. enum Role in ChapterPeople)
        // by extracting an exact integer equality predicate from the owner SQL if present (e.g. "Role" = 3).
        foreach (IProperty prop in entityType.GetProperties())
        {
            string colName = prop.GetColumnName(storeId) ?? prop.Name;
            if (columnValues.ContainsKey(colName))
            {
                continue;
            }

            bool isKey = pk.Properties.Contains(prop);
            if (!isKey && prop.IsNullable)
            {
                continue;
            }

            Type targetType = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
            if ((targetType.IsEnum || targetType == typeof(int) || targetType == typeof(long))
                && TryExtractIntegerPredicateForColumnFromSql(ownerSql, colName, out int sqlLiteralInt))
            {
                columnValues[colName] = sqlLiteralInt;
            }
            else if (targetType.IsEnum)
            {
                Array vals = Enum.GetValues(targetType);
                columnValues[colName] = vals.Length > 0 ? Convert.ToInt32(vals.GetValue(0), CultureInfo.InvariantCulture) : 0;
            }
            else if (targetType == typeof(int) || targetType == typeof(long))
            {
                columnValues[colName] = 1;
            }
            else if (targetType == typeof(bool))
            {
                columnValues[colName] = false;
            }
            else if (targetType == typeof(string))
            {
                columnValues[colName] = $"seed-{Guid.NewGuid():N}"[..16];
            }
            else if (targetType == typeof(DateTime))
            {
                columnValues[colName] = DateTime.UtcNow;
            }
            else if (targetType == typeof(DateTimeOffset))
            {
                columnValues[colName] = DateTimeOffset.UtcNow;
            }
            else if (targetType == typeof(Guid))
            {
                columnValues[colName] = Guid.NewGuid();
            }
        }

        if (columnValues.Count < pk.Properties.Count)
        {
            return false;
        }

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

                string? schemaName = entityType.GetSchema();
                string qualifiedTable = string.IsNullOrWhiteSpace(schemaName)
                    ? Quote(tableName)
                    : $"{Quote(schemaName)}.{Quote(tableName)}";

                List<KeyValuePair<string, object>> pairs = [.. columnValues];
                string colList = string.Join(", ", pairs.Select(p => Quote(p.Key)));
                string paramList = string.Join(", ", pairs.Select((_, idx) => $"@p{idx}"));

                using DbCommand cmd = conn.CreateCommand();
                cmd.CommandText = $"INSERT INTO {qualifiedTable} ({colList}) VALUES ({paramList})";
                for (int i = 0; i < pairs.Count; i++)
                {
                    DbParameter p = cmd.CreateParameter();
                    p.ParameterName = $"@p{i}";
                    p.Value = pairs[i].Value;
                    cmd.Parameters.Add(p);
                }

                int rows = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return rows > 0;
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
                "[StatefulCrudAttackRunner] Step 6 composite join insert skipped for '{Table}': {Message}",
                tableName,
                ex.Message);
            return false;
        }
    }

    internal static bool TryExtractIntegerPredicateForColumnFromSql(string sql, string columnName, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(sql) || string.IsNullOrWhiteSpace(columnName))
        {
            return false;
        }

        string escaped = Regex.Escape(columnName);
        Match m = Regex.Match(
            sql,
            $@"(?:""|\b|\[|`){escaped}(?:""|\b|\]|`)\s*=\s*(\d+)\b",
            RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
