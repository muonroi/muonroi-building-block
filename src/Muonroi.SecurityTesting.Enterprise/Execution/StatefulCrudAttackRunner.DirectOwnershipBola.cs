using System.Data;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Execution;

public sealed partial class StatefulCrudAttackRunner
{
    private const int DirectOwnershipMinTableMatchScore = 50;
    private const int DirectOwnershipMaxVictimRowsPerTable = 6;
    private const int DirectOwnershipMaxCandidateBindingsPerEndpoint = 2;

    private enum DirectOwnershipParameterTransport
    {
        Route = 0,
        Query = 1,
        BodyProperty = 2,
        BodyArrayProperty = 3,
        BodyRootArray = 4,
        BodyNestedProperty = 5,
        BodyNestedObjectArray = 6
    }

    private enum DirectOwnershipTargetValueKind
    {
        EntityPrimaryKey = 0,
        VictimUserPrimaryKey = 1,
        MembershipEntityPrimaryKey = 2
    }

    private sealed record DirectOwnershipParameterBinding(
        DirectOwnershipParameterTransport Transport,
        string ParameterName,
        Type? ScalarClrType,
        bool IsCollection,
        string? NestedParentPropertyName = null,
        string? NestedLeafPropertyName = null,
        Type? NestedElementClrType = null);

    private sealed record DirectOwnershipProbeTarget(
        MApiSecurityEndpointNode Endpoint,
        DirectOwnershipParameterBinding Binding,
        TableUserOwnershipInfo? TableInfo,
        DirectOwnershipTargetValueKind TargetValueKind,
        int MatchScore,
        bool IsReadMethod,
        bool IsDestructiveAction,
        MembershipTableOwnershipInfo? MembershipTableInfo = null);

    private sealed record CachedListEndpointProbe(
        string ListEndpointId,
        bool Succeeded2xx,
        string ResponseBody,
        IReadOnlyList<SqlStatementEvidenceRecord> ExecutedSqlStatements,
        RequestEchoContext? RequestEcho = null);

    private sealed record PendingReadVisibilityFinding(
        MSecurityFinding Finding,
        SecurityOracleVerificationRecord OracleRecord,
        string NormalizedTableName,
        string TargetEntityId,
        bool HasVictimValueDisclosure);

    private static readonly HashSet<string> DirectOwnershipIgnoredRouteTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "api",
        "v1",
        "v2",
        "v3",
        "get",
        "set",
        "post",
        "put",
        "patch",
        "delete",
        "remove",
        "create",
        "add",
        "update",
        "edit",
        "list",
        "all",
        "single",
        "by",
        "id",
        "ids",
        "multiple",
        "bulk",
        "batch",
        "controller"
    };

    private static readonly HashSet<string> DirectOwnershipGenericUserPrefixTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "app",
        "user",
        "appuser",
        "account",
        "member"
    };

    private static readonly HashSet<string> DirectOwnershipNonEntityIdParameterNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "tenantId",
        "organizationId",
        "orgId",
        "correlationId",
        "traceId",
        "requestId",
        "sessionId",
        "clientId",
        "connectionId",
        "deviceToken"
    };

    private static readonly HashSet<string> DirectOwnershipAuditOrVolatileColumnNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Created",
        "CreatedUtc",
        "CreatedAt",
        "CreatedAtUtc",
        "CreatedDate",
        "UtcCreated",
        "DateCreated",
        "LastModified",
        "LastModifiedUtc",
        "UtcLastModified",
        "ModifiedAt",
        "ModifiedAtUtc",
        "DateModified",
        "UpdatedAt",
        "UpdatedAtUtc",
        "RowVersion",
        "ConcurrencyStamp",
        "Version",
        "LastActive",
        "LastActiveUtc"
    };

    /// <summary>
    /// Phase 3C (Aspect 2 — Steps 3 &amp; 3b): EF Core model-driven direct-ownership intra-tenant BOLA (<c>MSEC103</c>,
    /// <see cref="SecurityPersonaKind.IntraTenantNonOwner"/>) across Route, Query, and Body entity-ID parameters
    /// without requiring <c>[MOwnerScoped]</c> or <c>RequiresTenantIsolation</c>.
    /// </summary>
    private async Task<int> ExecuteDirectOwnershipBolaPhaseAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        IReadOnlyList<MApiSecurityEndpointNode> nonPublicEndpoints,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        if (ShouldSkipPersona(SecurityPersonaDescriptor.IntraTenantNonOwner, effectiveProfile, authAdapter, runState))
        {
            return 0;
        }

        SecurityEntityOwnershipResolver ownershipResolver = SecurityEntityOwnershipResolver.GetOrBuild(hostServices);
        bool hasDirectDbConnection = hostServices.GetService<DbConnection>() is not null;
        if (!ownershipResolver.HasDiscoveredUserTables && !hasDirectDbConnection)
        {
            return 0;
        }

        IReadOnlyList<TableUserOwnershipInfo> allMappedTables = ownershipResolver.GetAllMappedTables();
        IReadOnlyList<TableUserOwnershipInfo> userOwnedTables = ownershipResolver.GetAllUserOwnedTables();
        IReadOnlyList<MembershipTableOwnershipInfo> membershipTables = ownershipResolver.GetAllMembershipScopedTables();
        if (userOwnedTables.Count == 0
            && membershipTables.Count == 0
            && !ownershipResolver.HasTreeScopedMemberships
            && !ownershipResolver.HasModelMetadata
            && !hasDirectDbConnection)
        {
            return 0;
        }

        MApiSecurityEndpointNode? authAnchorEndpoint = nonPublicEndpoints.FirstOrDefault();
        if (authAnchorEndpoint is null)
        {
            return 0;
        }

        (
            HashSet<string> distinctVictimTokens,
            HashSet<string> distinctAttackerTokens,
            string? primaryVictimUserId,
            string? primaryAttackerUserId) =
            await ResolveDistinctVictimAndAttackerTokensAsync(
                client,
                hostServices,
                authAnchorEndpoint,
                authAdapter,
                cfg,
                runState,
                ownershipResolver,
                cancellationToken);

        if (distinctVictimTokens.Count == 0
            || distinctAttackerTokens.Count == 0
            || string.IsNullOrWhiteSpace(primaryVictimUserId)
            || string.IsNullOrWhiteSpace(primaryAttackerUserId))
        {
            return 0;
        }

        // Step 4: Model-driven "seed with a difference" (only when both Victim A and Attacker B exist as real rows
        // in a discovered user table): ensures victim-only membership chains and private rows in empty user-owned tables.
        DirectOwnershipSeedContext seedContext = await EnsureDirectAndMembershipSeedDataAsync(
            hostServices,
            ownershipResolver,
            primaryVictimUserId,
            primaryAttackerUserId,
            distinctVictimTokens,
            distinctAttackerTokens,
            cfg.TenantAId,
            cancellationToken);

        if (seedContext.SharedPkByTable.Count > 0 && runState.HostContext is not null)
        {
            runState.HostContext.Properties[PrivilegeEscalationAndImpersonationPack.SharedMembershipPksPropertyKey] =
                seedContext.SharedPkByTable;
        }

        IReadOnlyList<UserOwnedTargetRowSample> discoveredVictimRows = await ownershipResolver.ReadUserOwnedVictimRowsAsync(
            hostServices,
            distinctVictimTokens,
            distinctAttackerTokens,
            maxRowsPerTable: DirectOwnershipMaxVictimRowsPerTable,
            cancellationToken: cancellationToken);

        IReadOnlyList<MembershipTargetRowSample> discoveredVictimMembershipRows = await ownershipResolver.ReadVictimOnlyMembershipRowsAsync(
            hostServices,
            distinctVictimTokens,
            distinctAttackerTokens,
            maxRowsPerTable: DirectOwnershipMaxVictimRowsPerTable,
            cancellationToken: cancellationToken);

        // Zero overhead on multi-tenant synthetic clusters where synthetic persona IDs own 0 DB rows.
        if (discoveredVictimRows.Count == 0
            && discoveredVictimMembershipRows.Count == 0
            && effectiveProfile != SecurityAuditProfile.SingleTenant)
        {
            return 0;
        }

        // Also harvest Attacker B's own row values so read disclosure checks never mistake Attacker B's own
        // values (or shared strings present in both users' rows) for leaked Victim A data.
        IReadOnlyList<UserOwnedTargetRowSample> discoveredAttackerRows = discoveredVictimRows.Count > 0
            ? await ownershipResolver.ReadUserOwnedVictimRowsAsync(
                hostServices,
                distinctAttackerTokens,
                distinctVictimTokens,
                maxRowsPerTable: DirectOwnershipMaxVictimRowsPerTable,
                cancellationToken: cancellationToken)
            : [];

        IReadOnlyList<MembershipTargetRowSample> discoveredAttackerMembershipRows = discoveredVictimMembershipRows.Count > 0
            ? await ownershipResolver.ReadVictimOnlyMembershipRowsAsync(
                hostServices,
                distinctAttackerTokens,
                distinctVictimTokens,
                maxRowsPerTable: DirectOwnershipMaxVictimRowsPerTable,
                cancellationToken: cancellationToken)
            : [];

        HashSet<string> attackerOwnDistinctiveValues = CollectDistinctiveRowValues(discoveredAttackerRows);
        Dictionary<string, List<UserOwnedTargetRowSample>> attackerRowsByTable = new(StringComparer.OrdinalIgnoreCase);
        foreach (UserOwnedTargetRowSample atkDirect in discoveredAttackerRows)
        {
            if (!attackerRowsByTable.TryGetValue(atkDirect.TableInfo.NormalizedTableName, out List<UserOwnedTargetRowSample>? list))
            {
                list = [];
                attackerRowsByTable[atkDirect.TableInfo.NormalizedTableName] = list;
            }

            list.Add(atkDirect);
        }

        foreach (MembershipTargetRowSample atkMem in discoveredAttackerMembershipRows)
        {
            if (!attackerRowsByTable.TryGetValue(atkMem.MembershipTable.TableInfo.NormalizedTableName, out List<UserOwnedTargetRowSample>? list))
            {
                list = [];
                attackerRowsByTable[atkMem.MembershipTable.TableInfo.NormalizedTableName] = list;
            }

            list.Add(new UserOwnedTargetRowSample(
                atkMem.MembershipTable.TableInfo,
                atkMem.PrimaryKeyColumn,
                atkMem.PrimaryKeyValue,
                atkMem.VictimUserId,
                atkMem.Snapshot));

            foreach (KeyValuePair<string, string?> kvp in atkMem.Snapshot.ColumnValues)
            {
                if (kvp.Value is not null && IsDistinctiveDisclosureColumnValue(kvp.Key, kvp.Value, atkMem.PrimaryKeyColumn))
                {
                    attackerOwnDistinctiveValues.Add(kvp.Value.Trim());
                }
            }
        }

        Dictionary<string, List<UserOwnedTargetRowSample>> victimRowsByTable = new(StringComparer.OrdinalIgnoreCase);
        foreach (IGrouping<string, UserOwnedTargetRowSample> grp in discoveredVictimRows.GroupBy(
            static r => r.TableInfo.NormalizedTableName,
            StringComparer.OrdinalIgnoreCase))
        {
            // Order rows with fewer truthy EF boolean flags first so private rows are tested before promoted/global ones.
            victimRowsByTable[grp.Key] = grp
                .OrderBy(CountTruthyEfBooleanFlagColumns)
                .ThenBy(static r => r.PrimaryKeyValue, StringComparer.Ordinal)
                .ToList();
        }

        Dictionary<string, List<MembershipTargetRowSample>> victimMembershipRowsByTable = new(StringComparer.OrdinalIgnoreCase);
        foreach (IGrouping<string, MembershipTargetRowSample> grp in discoveredVictimMembershipRows.GroupBy(
            static r => r.MembershipTable.TableInfo.NormalizedTableName,
            StringComparer.OrdinalIgnoreCase))
        {
            victimMembershipRowsByTable[grp.Key] = grp
                .OrderBy(static r => GetTruthyEfBooleanColumns(r.Snapshot, r.MembershipTable.TableInfo).Count)
                .ThenBy(static r => r.PrimaryKeyValue, StringComparer.Ordinal)
                .ToList();
        }

        // Lookup of live Victim A PKs across both direct user-owned and membership-scoped tables for hydrating
        // secondary array/FK properties on association write DTOs (e.g. seriesIds on Collection/update-series).
        Dictionary<string, string> allLiveVictimPksByTable = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, List<UserOwnedTargetRowSample>> kvp in victimRowsByTable)
        {
            if (kvp.Value.Count > 0)
            {
                allLiveVictimPksByTable.TryAdd(kvp.Key, kvp.Value[0].PrimaryKeyValue);
            }
        }

        foreach (KeyValuePair<string, List<MembershipTargetRowSample>> kvp in victimMembershipRowsByTable)
        {
            if (kvp.Value.Count > 0)
            {
                allLiveVictimPksByTable.TryAdd(kvp.Key, kvp.Value[0].PrimaryKeyValue);
            }
        }

        // Skip endpoints already evaluated for IntraTenantNonOwner via [MOwnerScoped] in Phase 3.
        HashSet<string> alreadyProbedIntraTenantEndpoints = new(
            runState.OracleVerifications
                .Where(static v =>
                    string.Equals(v.RuleId, MSecurityRuleIds.MSEC103, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(v.Persona, nameof(SecurityPersonaKind.IntraTenantNonOwner), StringComparison.OrdinalIgnoreCase))
                .Select(static v => v.EndpointId),
            StringComparer.OrdinalIgnoreCase);

        List<DirectOwnershipProbeTarget> probePlan = BuildDirectOwnershipProbePlan(
            nonPublicEndpoints,
            allMappedTables,
            userOwnedTables,
            membershipTables,
            alreadyProbedIntraTenantEndpoints,
            runState);

        Dictionary<string, CachedListEndpointProbe> listEndpointCache = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> consumedDeletedRows = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> emittedFindingEndpoints = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> siblingRejectedTableRows = new(StringComparer.OrdinalIgnoreCase);
        List<PendingReadVisibilityFinding> pendingVisibilityReads = [];
        int executed = 0;

        foreach (DirectOwnershipProbeTarget target in probePlan)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (emittedFindingEndpoints.Contains(target.Endpoint.EndpointId))
            {
                continue;
            }

            if (SecurityEndpointTimeoutGuard.IsTimedOut(runState.HostContext, target.Endpoint.EndpointId))
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: 408,
                    Reason: SecurityEndpointTimeoutGuard.RequestTimedOutReason,
                    Details: $"DirectOwnershipBola=True; Transport={target.Binding.Transport}; Parameter={target.Binding.ParameterName}; Table={target.TableInfo?.TableName ?? "UserPrincipal"}"));
                continue;
            }

            // Branch A: Explicit User-ID parameter (e.g. ?userId=101) — always pass Victim A's actual User PK!
            if (target.TargetValueKind == DirectOwnershipTargetValueKind.VictimUserPrimaryKey)
            {
                if (!target.IsReadMethod)
                {
                    runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC103,
                        Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                        EndpointId: target.Endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: 0,
                        Reason: "UserPrincipalMutationDeferredToPrivilegePack",
                        Details: $"DirectOwnershipBola=True; Transport={target.Binding.Transport}; Parameter={target.Binding.ParameterName}; TargetUserId={primaryVictimUserId}"));
                    continue;
                }

                if (!IsValueCompatibleWithParameterClrType(primaryVictimUserId, target.Binding.ScalarClrType))
                {
                    runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC103,
                        Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                        EndpointId: target.Endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: 0,
                        Reason: "UserPrimaryKeyTypeIncompatible",
                        Details: $"DirectOwnershipBola=True; Transport={target.Binding.Transport}; Parameter={target.Binding.ParameterName}; VictimUserId={primaryVictimUserId}"));
                    continue;
                }

                (int userReadProbes, bool userEmitted) = await ExecuteDirectOwnershipUserIdReadProbeAsync(
                    client,
                    hostServices,
                    target,
                    primaryVictimUserId,
                    primaryAttackerUserId,
                    distinctVictimTokens,
                    distinctAttackerTokens,
                    discoveredVictimRows,
                    attackerOwnDistinctiveValues,
                    seedContext,
                    ownershipResolver,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    findings,
                    cancellationToken);

                executed += userReadProbes;
                if (userEmitted)
                {
                    emittedFindingEndpoints.Add(target.Endpoint.EndpointId);
                }

                continue;
            }

            // Branch B: Domain user-owned entity table (hops 1..4) OR membership-scoped table (depth 0..4).
            if (target.TableInfo is null)
            {
                continue;
            }

            List<UserOwnedTargetRowSample> tableRows;
            if (target.TargetValueKind == DirectOwnershipTargetValueKind.MembershipEntityPrimaryKey)
            {
                if (!victimMembershipRowsByTable.TryGetValue(target.TableInfo.NormalizedTableName, out List<MembershipTargetRowSample>? mRows)
                    || mRows.Count == 0)
                {
                    runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC103,
                        Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                        EndpointId: target.Endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: 0,
                        Reason: "NoVictimOnlyMembershipRowsForTable",
                        Details: $"DirectOwnershipBola=True; MembershipScoped=True; Transport={target.Binding.Transport}; Parameter={target.Binding.ParameterName}; Table={target.TableInfo.TableName}"));
                    continue;
                }

                tableRows = mRows.Select(static m => new UserOwnedTargetRowSample(
                    TableInfo: m.MembershipTable.TableInfo,
                    PrimaryKeyColumn: m.PrimaryKeyColumn,
                    PrimaryKeyValue: m.PrimaryKeyValue,
                    OwnerUserId: m.VictimUserId,
                    Snapshot: m.Snapshot)).ToList();
            }
            else if (!victimRowsByTable.TryGetValue(target.TableInfo.NormalizedTableName, out List<UserOwnedTargetRowSample>? directRows)
                     || directRows.Count == 0)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: 0,
                    Reason: "NoVictimRowsSeededForTable",
                    Details: $"DirectOwnershipBola=True; Transport={target.Binding.Transport}; Parameter={target.Binding.ParameterName}; Table={target.TableInfo.TableName}"));
                continue;
            }
            else
            {
                tableRows = directRows;
            }

            int maxAttemptsForTarget = target.IsReadMethod ? Math.Min(2, tableRows.Count) : 1;
            int attempts = 0;

            foreach (UserOwnedTargetRowSample victimRow in tableRows)
            {
                if (attempts >= maxAttemptsForTarget)
                {
                    break;
                }

                string rowCacheKey = $"{victimRow.TableInfo.NormalizedTableName}:{victimRow.PrimaryKeyValue}";
                if (consumedDeletedRows.Contains(rowCacheKey))
                {
                    continue;
                }

                if (!IsValueCompatibleWithParameterClrType(victimRow.PrimaryKeyValue, target.Binding.ScalarClrType))
                {
                    continue;
                }

                FlowEntityRowSnapshot liveBeforeRow = await ownershipResolver.CaptureLiveRowSnapshotAsync(
                    hostServices,
                    victimRow.TableInfo,
                    victimRow.PrimaryKeyValue,
                    cancellationToken);
                if (!liveBeforeRow.Found)
                {
                    consumedDeletedRows.Add(rowCacheKey);
                    continue;
                }

                attempts++;

                if (target.IsReadMethod)
                {
                    (int readProbes, bool emitted, bool tryNextRow, bool rejectedByApp, PendingReadVisibilityFinding? pendingVis) =
                        await ExecuteDirectOwnershipReadProbeAsync(
                            client,
                            hostServices,
                            nonPublicEndpoints,
                            target,
                            victimRow,
                            liveBeforeRow,
                            distinctAttackerTokens,
                            primaryAttackerUserId,
                            attackerOwnDistinctiveValues,
                            attackerRowsByTable,
                            allLiveVictimPksByTable,
                            listEndpointCache,
                            siblingRejectedTableRows,
                            ownershipResolver,
                            authAdapter,
                            effectiveProfile,
                            cfg,
                            runState,
                            findings,
                            cancellationToken);

                    executed += readProbes;
                    if (rejectedByApp)
                    {
                        siblingRejectedTableRows.Add(rowCacheKey);
                    }

                    if (pendingVis is not null)
                    {
                        pendingVisibilityReads.Add(pendingVis);
                    }

                    if (emitted)
                    {
                        emittedFindingEndpoints.Add(target.Endpoint.EndpointId);
                        break;
                    }

                    if (!tryNextRow)
                    {
                        break;
                    }
                }
                else
                {
                    (int writeProbes, bool emitted, bool rowWasDeleted, bool rejectedByApp, PendingReadVisibilityFinding? pendingPostReadVis) =
                        await ExecuteDirectOwnershipWriteProbeAsync(
                            client,
                            hostServices,
                            nonPublicEndpoints,
                            target,
                            victimRow,
                            liveBeforeRow,
                            distinctVictimTokens,
                            distinctAttackerTokens,
                            primaryAttackerUserId,
                            attackerOwnDistinctiveValues,
                            attackerRowsByTable,
                            allLiveVictimPksByTable,
                            listEndpointCache,
                            siblingRejectedTableRows,
                            ownershipResolver,
                            authAdapter,
                            effectiveProfile,
                            cfg,
                            runState,
                            findings,
                            cancellationToken);

                    executed += writeProbes;
                    if (pendingPostReadVis is not null)
                    {
                        pendingVisibilityReads.Add(pendingPostReadVis);
                    }
                    if (rejectedByApp)
                    {
                        siblingRejectedTableRows.Add(rowCacheKey);
                    }

                    if (rowWasDeleted)
                    {
                        consumedDeletedRows.Add(rowCacheKey);
                    }

                    if (emitted)
                    {
                        emittedFindingEndpoints.Add(target.Endpoint.EndpointId);
                    }

                    if (target.IsDestructiveAction)
                    {
                        _ = await TryRecoverOwnerSessionSafeAsync(
                            authAdapter,
                            hostServices,
                            $"PostDirectOwnershipBola:{target.Endpoint.EndpointId}",
                            cancellationToken);
                    }

                    break;
                }
            }

            if (attempts == 0)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: 0,
                    Reason: "NoLiveVictimRowForTable",
                    Details: $"DirectOwnershipBola=True; Transport={target.Binding.Transport}; Parameter={target.Binding.ParameterName}; Table={target.TableInfo.TableName}"));
            }
        }

        // Post-pass corroboration: if a read on a truthy-boolean-flag row was capped at Medium during the read pass,
        // and a sibling write/delete endpoint later rejected Attacker B (403/404) for the EXACT same (table, pk),
        // promote that finding using the positive sibling-rejection fact.
        foreach (PendingReadVisibilityFinding pending in pendingVisibilityReads)
        {
            string rowKey = $"{pending.NormalizedTableName}:{pending.TargetEntityId}";
            if (siblingRejectedTableRows.Contains(rowKey))
            {
                pending.Finding.Severity = pending.HasVictimValueDisclosure
                    ? MSecuritySeverity.Critical
                    : MSecuritySeverity.High;
                pending.Finding.Evidence = $"{pending.Finding.Evidence}; PrivacyCorroboration=RejectedOnSiblingEndpoint";
            }
        }

        // Aspect 2 Step 7: Parameterless cross-user GET BOLA pass (with SQL-driven empty-table seeding).
        // Detects unguarded admin/list GETs (zero ID params, even on controllers with zero protected siblings)
        // that disclose Victim A's distinctive user-owned row values to Attacker B without a caller-owner SQL filter.
        HashSet<string> parameterizedTargetIds = new(
            probePlan.Select(static t => t.Endpoint.EndpointId),
            StringComparer.OrdinalIgnoreCase);
        parameterizedTargetIds.UnionWith(alreadyProbedIntraTenantEndpoints);
        parameterizedTargetIds.UnionWith(emittedFindingEndpoints);

        executed += await ExecuteParameterlessCrossUserReadBolaAsync(
            client,
            hostServices,
            nonPublicEndpoints,
            parameterizedTargetIds,
            siblingRejectedTableRows,
            primaryVictimUserId,
            primaryAttackerUserId,
            distinctVictimTokens,
            distinctAttackerTokens,
            discoveredVictimRows,
            attackerOwnDistinctiveValues,
            seedContext,
            ownershipResolver,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            findings,
            cancellationToken);

        return executed;
    }

    private sealed record PendingParameterlessCrossUserLeak(
        MApiSecurityEndpointNode Endpoint,
        TableUserOwnershipInfo LeakedTable,
        UserOwnedTargetRowSample LeakedSample,
        FlowEntityRowSnapshot LiveSampleSnapshot,
        string DisclosureProof,
        int StatusCode,
        int OwnerStatusCode,
        string OwnerDataState,
        string AuditDetails,
        string? ResponseBody);

    private async Task<int> ExecuteParameterlessCrossUserReadBolaAsync(
        HttpClient client,
        IServiceProvider hostServices,
        IReadOnlyList<MApiSecurityEndpointNode> nonPublicEndpoints,
        HashSet<string> alreadyHandledEndpointIds,
        HashSet<string> siblingRejectedTableRows,
        string primaryVictimUserId,
        string primaryAttackerUserId,
        HashSet<string> distinctVictimTokens,
        HashSet<string> distinctAttackerTokens,
        IReadOnlyList<UserOwnedTargetRowSample> initialVictimRows,
        HashSet<string> attackerOwnDistinctiveValues,
        DirectOwnershipSeedContext seedContext,
        SecurityEntityOwnershipResolver ownershipResolver,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        List<MApiSecurityEndpointNode> candidates =
        [
            .. nonPublicEndpoints.Where(ep =>
                string.Equals(ep.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                && !alreadyHandledEndpointIds.Contains(ep.EndpointId)
                && !ep.EndpointAuth.HasAllowAnonymous
                && !ep.EndpointAuth.HasPublicEndpointAttribute
                && !(ep.Transport.RouteTemplate ?? string.Empty).Contains('{', StringComparison.Ordinal)
                && !ep.Transport.Parameters.Any(static p =>
                    !p.IsOptional
                    && !EndpointPayloadSynthesizer.IsComplexQueryWrapperType(p.TypeName)))
        ];

        if (candidates.Count == 0)
        {
            return 0;
        }

        // Seed privacy-corroborated table set from any table whose rows were rejected on a sibling endpoint
        // or passed CallerOwnDataOnly during the earlier parameterized DirectOwnershipBola pass.
        HashSet<string> privacyCorroboratedNormTables = new(StringComparer.OrdinalIgnoreCase);
        foreach (string rejectedRowKey in siblingRejectedTableRows)
        {
            int colon = rejectedRowKey.IndexOf(':');
            if (colon > 0)
            {
                privacyCorroboratedNormTables.Add(rejectedRowKey[..colon]);
            }
        }

        // Collect ALL string column values across Attacker B's rows (with high per-table cap) so shared defaults
        // such as "Default Profile" can never be mistaken for a leaked Victim A canary value.
        HashSet<string> attackerAllRowStringValues = await CollectAllAttackerRowStringValuesAsync(
            hostServices,
            ownershipResolver,
            distinctAttackerTokens,
            distinctVictimTokens,
            attackerOwnDistinctiveValues,
            cancellationToken).ConfigureAwait(false);
        Dictionary<string, HashSet<string>> nonVictimTableStringCache = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, HashSet<string>> eligibleStringColumnsCache = new(StringComparer.OrdinalIgnoreCase);

        List<PendingParameterlessCrossUserLeak> pendingLeaks = [];
        IReadOnlyList<UserOwnedTargetRowSample> currentVictimRows = initialVictimRows;
        int executed = 0;

        foreach (MApiSecurityEndpointNode endpoint in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SecurityEndpointTimeoutGuard.IsTimedOut(runState.HostContext, endpoint.EndpointId))
            {
                continue;
            }

            ProbeExecutionOutcome ownerOutcome = await SendProbeAsync(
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
                allowCacheSuccessfulOwnerBody: false,
                skipAutoOwnerBaselineCache: true);

            if (ownerOutcome.WasSkipped || ownerOutcome.Response is null)
            {
                continue;
            }

            executed++;
            int ownerStatus;
            string? ownerBody;
            using (ownerOutcome.Response)
            {
                ownerStatus = (int)ownerOutcome.Response.StatusCode;
                ownerBody = ownerOutcome.ResponseBody;
            }

            bool ownerIs2xx = ownerStatus is >= 200 and < 300;
            bool ownerErrorEnvelope = ownerIs2xx && TryDetectStructuredErrorEnvelope(ownerBody, out _, _logger);
            ResponseDataState ownerDataState = ClassifyResponseDataState(ownerBody);

            // If Owner returned 2xx EmptyOrNull on a parameterless GET whose SQL touched empty mapped tables,
            // seed 1 Victim A row in each empty table and retry Owner baseline once.
            if (ownerIs2xx && !ownerErrorEnvelope && ownerDataState == ResponseDataState.EmptyOrNull)
            {
                bool seededFromSql = await TrySeedTablesFromOwnerBaselineSqlAsync(
                    hostServices,
                    ownershipResolver,
                    seedContext,
                    ownerOutcome.Scope?.ExecutedSqlStatements,
                    primaryVictimUserId,
                    cfg.TenantAId,
                    cancellationToken).ConfigureAwait(false);

                if (seededFromSql)
                {
                    currentVictimRows = await ownershipResolver.ReadUserOwnedVictimRowsAsync(
                        hostServices,
                        distinctVictimTokens,
                        distinctAttackerTokens,
                        maxRowsPerTable: DirectOwnershipMaxVictimRowsPerTable,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    attackerAllRowStringValues = await CollectAllAttackerRowStringValuesAsync(
                        hostServices,
                        ownershipResolver,
                        distinctAttackerTokens,
                        distinctVictimTokens,
                        attackerOwnDistinctiveValues,
                        cancellationToken).ConfigureAwait(false);
                    nonVictimTableStringCache.Clear();

                    ProbeExecutionOutcome retryOwner = await SendProbeAsync(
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
                        allowCacheSuccessfulOwnerBody: false,
                        skipAutoOwnerBaselineCache: true);

                    if (!retryOwner.WasSkipped && retryOwner.Response is not null)
                    {
                        executed++;
                        using (retryOwner.Response)
                        {
                            ownerStatus = (int)retryOwner.Response.StatusCode;
                            ownerBody = retryOwner.ResponseBody;
                        }

                        ownerOutcome = retryOwner;
                        ownerIs2xx = ownerStatus is >= 200 and < 300;
                        ownerErrorEnvelope = ownerIs2xx && TryDetectStructuredErrorEnvelope(ownerBody, out _, _logger);
                        ownerDataState = ClassifyResponseDataState(ownerBody);
                    }
                }
            }

            if (!ownerIs2xx || ownerErrorEnvelope || ownerDataState != ResponseDataState.NonEmptyData)
            {
                continue;
            }

            // Proceed ONLY when Owner's SQL actually queried at least one domain user-owned table (hop >= 1).
            List<TableUserOwnershipInfo> ownerQueriedUserTables = FindQueriedDomainUserOwnedTables(
                ownerOutcome.Scope?.ExecutedSqlStatements,
                ownershipResolver);
            if (ownerQueriedUserTables.Count == 0)
            {
                continue;
            }

            ProbeExecutionOutcome attackerOutcome = await SendProbeAsync(
                client,
                hostServices,
                endpoint,
                SecurityPersonaKind.IntraTenantNonOwner,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: null,
                tenantRouteOverride: cfg.TenantAId,
                parameterOverrides: null,
                propertyOverrides: null,
                cancellationToken: cancellationToken,
                allowCacheSuccessfulOwnerBody: false,
                skipAutoOwnerBaselineCache: true);

            if (attackerOutcome.WasSkipped || attackerOutcome.Response is null || attackerOutcome.Scope is null)
            {
                continue;
            }

            executed++;
            findings.AddRange(attackerOutcome.CapturedFindings);

            using (attackerOutcome.Response)
            {
                HttpStatusCode statusCode = attackerOutcome.Response.StatusCode;
                int status = (int)statusCode;
                bool is2xx = status is >= 200 and < 300;
                bool isErrorEnvelope = is2xx && TryDetectStructuredErrorEnvelope(attackerOutcome.ResponseBody, out _, _logger);
                ResponseDataState attackerDataState = ClassifyResponseDataState(attackerOutcome.ResponseBody);

                string dbObservation = ResolveDbObservationLabel(attackerOutcome.Scope, endpoint);
                string auditDetails =
                    $"DirectOwnershipBola=True; ParameterlessCrossUserRead=True; VictimUserId={primaryVictimUserId}; AttackerUserId={primaryAttackerUserId}; Status={status}; OwnerStatus={ownerStatus}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; ResolvedRoute={attackerOutcome.ResolvedRoute}; ProbeCorrelationId={attackerOutcome.ProbeCorrelationId}";

                if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                {
                    runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC103,
                        Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "Pass",
                        StatusCode: status,
                        Reason: "IntraTenantParameterlessReadRejected",
                        Details: auditDetails,
                        OwnerStatusCode: ownerStatus,
                        OwnerDataState: ownerDataState.ToString()));
                    continue;
                }

                if (!is2xx || isErrorEnvelope || attackerDataState == ResponseDataState.EmptyOrNull)
                {
                    if (is2xx && !isErrorEnvelope && attackerDataState == ResponseDataState.EmptyOrNull)
                    {
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC103,
                            Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "Pass",
                            StatusCode: status,
                            Reason: "IntraTenantParameterlessReadEmptyForAttacker",
                            Details: auditDetails,
                            OwnerStatusCode: ownerStatus,
                            OwnerDataState: ownerDataState.ToString()));
                    }

                    continue;
                }

                // Rule 1: If the SQL of the read filters the returned table by the caller's ID (including EF Core
                // AsSplitQuery() derived-table drivers and AspNetUsers current-user queries), the cross-user leak
                // pass MUST NOT run at all. Also never attribute a leak to a table that the query only joins.
                List<TableUserOwnershipInfo> unfilteredPrimaryTables = FindUnfilteredPrimaryReturnedUserOwnedTables(
                    attackerOutcome.Scope.ExecutedSqlStatements,
                    ownershipResolver,
                    primaryAttackerUserId,
                    distinctAttackerTokens,
                    out List<TableUserOwnershipInfo> callerScopedPrimaryTables,
                    out bool sawAnyCallerScopedSelect);

                if (unfilteredPrimaryTables.Count == 0)
                {
                    if (callerScopedPrimaryTables.Count > 0 || sawAnyCallerScopedSelect)
                    {
                        foreach (TableUserOwnershipInfo u in callerScopedPrimaryTables)
                        {
                            privacyCorroboratedNormTables.Add(u.NormalizedTableName);
                        }

                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC103,
                            Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "Pass",
                            StatusCode: status,
                            Reason: "CallerOwnDataOnly",
                            Details: auditDetails,
                            OwnerStatusCode: ownerStatus,
                            OwnerDataState: ownerDataState.ToString()));
                    }

                    continue;
                }

                if (IsSingleBooleanResponse(attackerOutcome.ResponseBody)
                    || IsEnumOrLookupOptionListResponse(attackerOutcome.ResponseBody)
                    || IsMetadataOrAggregateOnlyResponse(attackerOutcome.ResponseBody))
                {
                    continue;
                }

                // Rule 2: A parameterless read is a cross-user leak ONLY when BOTH hold:
                // (a) Attacker's response contains an exact parsed JSON string leaf value matching a distinctive
                //     victim canary string (strictly a non-PK, non-FK string column — NEVER an id, boolean, date,
                //     enum, or value also occurring in any attacker/non-victim row); AND
                // (b) Owner's baseline response ALSO contains that exact string leaf value, proving ownership.
                HashSet<string> ownerLeafStrings = ExtractExactJsonLeafStringValues(ownerBody);
                HashSet<string> attackerLeafStrings = ExtractExactJsonLeafStringValues(attackerOutcome.ResponseBody);
                if (ownerLeafStrings.Count == 0 || attackerLeafStrings.Count == 0)
                {
                    continue;
                }

                TableUserOwnershipInfo? leakedTable = null;
                UserOwnedTargetRowSample? leakedSample = null;
                FlowEntityRowSnapshot? liveLeakedSnapshot = null;
                string disclosureProof = string.Empty;
                bool suppressedBySharedVisibilityBranch = false;

                foreach (TableUserOwnershipInfo uTable in unfilteredPrimaryTables)
                {
                    if (!eligibleStringColumnsCache.TryGetValue(uTable.NormalizedTableName, out HashSet<string>? eligibleCols))
                    {
                        eligibleCols = GetEligibleStringCanaryColumns(hostServices, uTable);
                        eligibleStringColumnsCache[uTable.NormalizedTableName] = eligibleCols;
                    }

                    if (eligibleCols.Count == 0)
                    {
                        continue;
                    }

                    if (!nonVictimTableStringCache.TryGetValue(uTable.NormalizedTableName, out HashSet<string>? nonVictimStrings))
                    {
                        nonVictimStrings = await ReadNonVictimStringValuesInTableAsync(
                            hostServices,
                            uTable,
                            distinctVictimTokens,
                            cancellationToken).ConfigureAwait(false);
                        nonVictimTableStringCache[uTable.NormalizedTableName] = nonVictimStrings;
                    }

                    RequestEchoContext parameterlessEchoContext = CreateRequestEchoContext(attackerOutcome);
                    foreach (UserOwnedTargetRowSample sample in currentVictimRows.Where(r =>
                        string.Equals(r.TableInfo.NormalizedTableName, uTable.NormalizedTableName, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (TryProveParameterlessVictimCanaryDisclosure(
                            ownerLeafStrings,
                            attackerLeafStrings,
                            sample,
                            eligibleCols,
                            seedContext.VictimSeededCanaryValues,
                            attackerAllRowStringValues,
                            nonVictimStrings,
                            distinctVictimTokens,
                            distinctAttackerTokens,
                            parameterlessEchoContext,
                            out string matchedProof))
                        {
                            // Re-capture the live row snapshot before accepting the leak: if an earlier probe
                            // (e.g. an admin promote action) flipped a global/public flag like IsGlobal = 1 on
                            // this row AND the query explicitly uses `WHERE AppUserId = @caller OR IsGlobal = 1`,
                            // the row is visible by design (CallerOwnershipFilterWithSharedVisibilityBranch).
                            FlowEntityRowSnapshot liveSnapshot = await ownershipResolver.CaptureLiveRowSnapshotAsync(
                                hostServices,
                                uTable,
                                sample.PrimaryKeyValue,
                                cancellationToken).ConfigureAwait(false);
                            FlowEntityRowSnapshot effectiveSnapshot = liveSnapshot.Found ? liveSnapshot : sample.Snapshot;

                            if (ownershipResolver.HasCallerOwnershipFilterWithSharedVisibilityBranch(
                                uTable.TableName,
                                attackerOutcome.Scope.ExecutedSqlStatements,
                                primaryAttackerUserId,
                                leakedRowSnapshot: effectiveSnapshot))
                            {
                                suppressedBySharedVisibilityBranch = true;
                                continue;
                            }

                            leakedTable = uTable;
                            leakedSample = sample;
                            liveLeakedSnapshot = effectiveSnapshot;
                            disclosureProof = matchedProof;
                            break;
                        }
                    }

                    if (leakedTable is not null)
                    {
                        break;
                    }
                }

                if (leakedTable is null || leakedSample is null || liveLeakedSnapshot is null)
                {
                    if (suppressedBySharedVisibilityBranch)
                    {
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC103,
                            Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: status,
                            Reason: "CallerOwnershipFilterWithSharedVisibilityBranch",
                            Details: auditDetails,
                            OwnerStatusCode: ownerStatus,
                            OwnerDataState: ownerDataState.ToString()));
                    }

                    continue;
                }

                pendingLeaks.Add(new PendingParameterlessCrossUserLeak(
                    Endpoint: endpoint,
                    LeakedTable: leakedTable,
                    LeakedSample: leakedSample,
                    LiveSampleSnapshot: liveLeakedSnapshot,
                    DisclosureProof: disclosureProof,
                    StatusCode: status,
                    OwnerStatusCode: ownerStatus,
                    OwnerDataState: ownerDataState.ToString(),
                    AuditDetails: auditDetails,
                    ResponseBody: attackerOutcome.ResponseBody));
            }
        }

        // Emit parameterless cross-user BOLA ONLY when we have positive privacy corroboration for the leaked table
        // (e.g. a sibling caller-scoped GET such as GET /my-client-devices or a sibling rejection on that table),
        // so intentionally public/shared list endpoints (PUBLIC_LIST counter-fact) stay silent.
        foreach (PendingParameterlessCrossUserLeak leak in pendingLeaks)
        {
            if (!privacyCorroboratedNormTables.Contains(leak.LeakedTable.NormalizedTableName))
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: leak.Endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: leak.StatusCode,
                    Reason: "ParameterlessCrossUserReadUnconfirmedPrivacy",
                    Details: $"{leak.AuditDetails}; QueriedTable={leak.LeakedTable.TableName}; TargetEntityId={leak.LeakedSample.PrimaryKeyValue}",
                    OwnerStatusCode: leak.OwnerStatusCode,
                    OwnerDataState: leak.OwnerDataState));
                continue;
            }

            List<string> truthyBoolCols = GetTruthyEfBooleanColumns(leak.LiveSampleSnapshot, leak.LeakedTable);
            MSecuritySeverity severity = truthyBoolCols.Count > 0
                ? MSecuritySeverity.Medium
                : MSecuritySeverity.High;

            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC103,
                Severity = severity,
                OwaspApiCategory = "API1:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-639",
                EndpointId = leak.Endpoint.EndpointId,
                LocationType = leak.Endpoint.Transport.ControllerTypeName,
                LocationMember = leak.Endpoint.Transport.ActionMethodName,
                Message =
                    $"Direct-Ownership Intra-Tenant BOLA (Unfiltered Cross-User Read) on '{leak.Endpoint.EndpointId}': user '{primaryAttackerUserId}' read user-owned '{leak.LeakedTable.TableName}' row belonging to user '{primaryVictimUserId}' without a caller-ownership SQL filter (HTTP {leak.StatusCode.ToString(CultureInfo.InvariantCulture)}).",
                Evidence =
                    $"{leak.AuditDetails}; QueriedTable={leak.LeakedTable.TableName}; TargetEntityId={leak.LeakedSample.PrimaryKeyValue}; DisclosureProof={leak.DisclosureProof}; PrivacyCorroboration=CallerScopedSiblingOrRejection; ResponseExcerpt={FormatRedactedResponseExcerpt(leak.ResponseBody)}",
                IsRuntimeFinding = true
            });

            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                EndpointId: leak.Endpoint.EndpointId,
                Outcome: "Fail",
                StatusCode: leak.StatusCode,
                Reason: "DirectOwnershipParameterlessCrossUserBolaConfirmed",
                Details: $"{leak.AuditDetails}; QueriedTable={leak.LeakedTable.TableName}; TargetEntityId={leak.LeakedSample.PrimaryKeyValue}; DisclosureProof={leak.DisclosureProof}; PrivacyCorroboration=CallerScopedSiblingOrRejection",
                OwnerStatusCode: leak.OwnerStatusCode,
                OwnerDataState: leak.OwnerDataState));
        }

        return executed;
    }

    private static List<TableUserOwnershipInfo> FindQueriedDomainUserOwnedTables(
        IReadOnlyList<SqlStatementEvidenceRecord>? statements,
        SecurityEntityOwnershipResolver ownershipResolver)
    {
        List<TableUserOwnershipInfo> result = [];
        if (statements is null || statements.Count == 0)
        {
            return result;
        }

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (SqlStatementEvidenceRecord stmt in statements)
        {
            string? cmdText = stmt.CommandText;
            if (!string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(cmdText))
            {
                continue;
            }

            foreach (TableUserOwnershipInfo uTable in ownershipResolver.GetAllUserOwnedTables())
            {
                if (uTable.IsUserTable || uTable.IsRbacTable || uTable.UserOwnershipHopCount < 1)
                {
                    continue;
                }

                bool matches = string.Equals(
                        SecurityEntityOwnershipResolver.NormalizeIdentifier(stmt.TableName),
                        uTable.NormalizedTableName,
                        StringComparison.OrdinalIgnoreCase)
                    || stmt.TablesReferenced.Any(t => string.Equals(
                        SecurityEntityOwnershipResolver.NormalizeIdentifier(t),
                        uTable.NormalizedTableName,
                        StringComparison.OrdinalIgnoreCase))
                    || cmdText.Contains(uTable.TableName, StringComparison.OrdinalIgnoreCase);

                if (matches && seen.Add(uTable.NormalizedTableName))
                {
                    result.Add(uTable);
                }
            }
        }

        return result;
    }

    private static List<TableUserOwnershipInfo> FindUnfilteredPrimaryReturnedUserOwnedTables(
        IReadOnlyList<SqlStatementEvidenceRecord>? statements,
        SecurityEntityOwnershipResolver ownershipResolver,
        string callerUserId,
        HashSet<string> callerIdentityTokens,
        out List<TableUserOwnershipInfo> callerScopedPrimaryTables,
        out bool sawAnyCallerScopedSelect)
    {
        List<TableUserOwnershipInfo> unfiltered = [];
        callerScopedPrimaryTables = [];
        sawAnyCallerScopedSelect = false;

        if (statements is null || statements.Count == 0)
        {
            return unfiltered;
        }

        HashSet<string> seenUnfiltered = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenCallerScoped = new(StringComparer.OrdinalIgnoreCase);

        foreach (SqlStatementEvidenceRecord stmt in statements)
        {
            if (!stmt.IsProbeAttributed
                || !string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(stmt.CommandText))
            {
                continue;
            }

            TableUserOwnershipInfo? primaryTable = !string.IsNullOrWhiteSpace(stmt.TableName)
                ? ownershipResolver.GetTableOwnership(stmt.TableName)
                : null;
            bool primaryIsDomainUserOwned = primaryTable is not null
                && !primaryTable.IsUserTable
                && !primaryTable.IsRbacTable
                && primaryTable.UserOwnershipHopCount >= 1;

            if (ownershipResolver.IsSelectStatementCallerScoped(stmt, callerUserId, callerIdentityTokens))
            {
                sawAnyCallerScopedSelect = true;
                if (primaryIsDomainUserOwned && primaryTable is not null && seenCallerScoped.Add(primaryTable.NormalizedTableName))
                {
                    callerScopedPrimaryTables.Add(primaryTable);
                }

                continue;
            }

            // Never attribute a leak to a table that a query only joins; evaluate only primary FROM tables
            // of unfiltered SELECT statements.
            if (!primaryIsDomainUserOwned || primaryTable is null)
            {
                continue;
            }

            if (ownershipResolver.HasExclusiveCallerOwnerFilterWithoutOr(
                primaryTable.TableName,
                statements,
                callerUserId,
                callerIdentityTokens))
            {
                sawAnyCallerScopedSelect = true;
                if (seenCallerScoped.Add(primaryTable.NormalizedTableName))
                {
                    callerScopedPrimaryTables.Add(primaryTable);
                }

                continue;
            }

            if (seenUnfiltered.Add(primaryTable.NormalizedTableName))
            {
                unfiltered.Add(primaryTable);
            }
        }

        return unfiltered;
    }

    private async Task<HashSet<string>> CollectAllAttackerRowStringValuesAsync(
        IServiceProvider hostServices,
        SecurityEntityOwnershipResolver ownershipResolver,
        HashSet<string> distinctAttackerTokens,
        HashSet<string> distinctVictimTokens,
        HashSet<string> baseAttackerValues,
        CancellationToken cancellationToken)
    {
        HashSet<string> values = new(baseAttackerValues, StringComparer.OrdinalIgnoreCase);
        foreach (string token in distinctAttackerTokens)
        {
            if (!string.IsNullOrWhiteSpace(token))
            {
                values.Add(token.Trim());
            }
        }

        foreach (string token in distinctVictimTokens)
        {
            if (!string.IsNullOrWhiteSpace(token))
            {
                values.Add(token.Trim());
            }
        }

        IReadOnlyList<UserOwnedTargetRowSample> attackerRows = await ownershipResolver.ReadUserOwnedVictimRowsAsync(
            hostServices,
            distinctAttackerTokens,
            distinctVictimTokens,
            maxRowsPerTable: 64,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        foreach (UserOwnedTargetRowSample row in attackerRows)
        {
            foreach (KeyValuePair<string, string?> kvp in row.Snapshot.ColumnValues)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Value))
                {
                    values.Add(kvp.Value.Trim());
                }
            }
        }

        return values;
    }

    private HashSet<string> GetEligibleStringCanaryColumns(
        IServiceProvider hostServices,
        TableUserOwnershipInfo tableInfo)
    {
        HashSet<string> eligible = new(StringComparer.OrdinalIgnoreCase);
        IServiceScopeFactory? scopeFactory = hostServices.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return eligible;
        }

        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            if (scope.ServiceProvider.GetService(tableInfo.DbContextType) is not DbContext db)
            {
                return eligible;
            }

            foreach (IEntityType entityType in db.Model.GetEntityTypes())
            {
                if (entityType.IsOwned() || entityType.HasSharedClrType)
                {
                    continue;
                }

                string? rawTable = entityType.GetTableName();
                if (string.IsNullOrWhiteSpace(rawTable)
                    || !string.Equals(
                        SecurityEntityOwnershipResolver.NormalizeIdentifier(rawTable),
                        tableInfo.NormalizedTableName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                StoreObjectIdentifier storeId = StoreObjectIdentifier.Table(rawTable, entityType.GetSchema());
                foreach (IProperty prop in entityType.GetProperties())
                {
                    if (prop.IsPrimaryKey() || prop.IsForeignKey())
                    {
                        continue;
                    }

                    Type coreType = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
                    if (coreType != typeof(string))
                    {
                        continue;
                    }

                    string colName = prop.GetColumnName(storeId) ?? prop.Name;
                    if (DirectOwnershipAuditOrVolatileColumnNames.Contains(colName)
                        || DirectOwnershipAuditOrVolatileColumnNames.Contains(prop.Name))
                    {
                        continue;
                    }

                    eligible.Add(colName);
                    eligible.Add(prop.Name);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Could not inspect EF string canary columns for '{Table}': {Message}",
                tableInfo.TableName,
                ex.Message);
        }

        return eligible;
    }

    private async Task<HashSet<string>> ReadNonVictimStringValuesInTableAsync(
        IServiceProvider hostServices,
        TableUserOwnershipInfo tableInfo,
        HashSet<string> distinctVictimTokens,
        CancellationToken cancellationToken)
    {
        HashSet<string> nonVictimValues = new(StringComparer.OrdinalIgnoreCase);
        if (tableInfo.UserOwnershipHopCount != 1 || tableInfo.DirectUserFkColumns.Count == 0)
        {
            return nonVictimValues;
        }

        IServiceScopeFactory? scopeFactory = hostServices.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return nonVictimValues;
        }

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            if (scope.ServiceProvider.GetService(tableInfo.DbContextType) is not DbContext db)
            {
                return nonVictimValues;
            }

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

                string qualifiedTable = string.IsNullOrWhiteSpace(tableInfo.SchemaName)
                    ? Quote(tableInfo.TableName)
                    : $"{Quote(tableInfo.SchemaName)}.{Quote(tableInfo.TableName)}";

                using DbCommand cmd = conn.CreateCommand();
                cmd.CommandText = isSqlServer
                    ? $"SELECT TOP 256 * FROM {qualifiedTable}"
                    : $"SELECT * FROM {qualifiedTable} LIMIT 256";

                using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                int fieldCount = reader.FieldCount;
                string[] colNames = new string[fieldCount];
                HashSet<int> ownerFkOrdinals = [];
                for (int i = 0; i < fieldCount; i++)
                {
                    colNames[i] = reader.GetName(i);
                    if (tableInfo.DirectUserFkColumns.Any(fk => string.Equals(fk, colNames[i], StringComparison.OrdinalIgnoreCase)))
                    {
                        ownerFkOrdinals.Add(i);
                    }
                }

                if (ownerFkOrdinals.Count == 0)
                {
                    return nonVictimValues;
                }

                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    bool ownedByVictim = false;
                    foreach (int fkOrd in ownerFkOrdinals)
                    {
                        if (reader.IsDBNull(fkOrd))
                        {
                            continue;
                        }

                        string? ownerVal = Convert.ToString(reader.GetValue(fkOrd), CultureInfo.InvariantCulture)?.Trim();
                        if (!string.IsNullOrWhiteSpace(ownerVal) && distinctVictimTokens.Contains(ownerVal))
                        {
                            ownedByVictim = true;
                            break;
                        }
                    }

                    if (ownedByVictim)
                    {
                        continue;
                    }

                    for (int i = 0; i < fieldCount; i++)
                    {
                        if (reader.IsDBNull(i))
                        {
                            continue;
                        }

                        if (reader.GetValue(i) is string strVal && !string.IsNullOrWhiteSpace(strVal))
                        {
                            nonVictimValues.Add(strVal.Trim());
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
                "[StatefulCrudAttackRunner] Could not read non-victim string values from '{Table}': {Message}",
                tableInfo.TableName,
                ex.Message);
        }

        return nonVictimValues;
    }

    private HashSet<string> ExtractExactJsonLeafStringValues(string? responseBody)
    {
        HashSet<string> values = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return values;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            CollectJsonLeafStrings(doc.RootElement, values);
        }
        catch (JsonException ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Non-JSON body in ExtractExactJsonLeafStringValues: {Message}",
                ex.Message);
        }

        return values;
    }

    private static void CollectJsonLeafStrings(JsonElement element, HashSet<string> target)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
            {
                string? s = element.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    target.Add(s);
                }

                break;
            }

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CollectJsonLeafStrings(item, target);
                }

                break;

            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    CollectJsonLeafStrings(prop.Value, target);
                }

                break;
        }
    }

    private static bool TryProveParameterlessVictimCanaryDisclosure(
        HashSet<string> ownerLeafStrings,
        HashSet<string> attackerLeafStrings,
        UserOwnedTargetRowSample victimSample,
        HashSet<string> eligibleStringColumns,
        HashSet<string> victimSeededCanaryValues,
        HashSet<string> attackerAllRowStringValues,
        HashSet<string> nonVictimTableStrings,
        HashSet<string> distinctVictimTokens,
        HashSet<string> distinctAttackerTokens,
        RequestEchoContext? requestEchoContext,
        out string disclosureProof)
    {
        disclosureProof = string.Empty;

        foreach (KeyValuePair<string, string?> kvp in victimSample.Snapshot.ColumnValues)
        {
            if (string.IsNullOrWhiteSpace(kvp.Value)
                || !eligibleStringColumns.Contains(kvp.Key))
            {
                continue;
            }

            string trimmed = kvp.Value.Trim();
            if (!IsDistinctiveParameterlessVictimCanary(
                trimmed,
                victimSeededCanaryValues,
                attackerAllRowStringValues,
                nonVictimTableStrings,
                distinctVictimTokens,
                distinctAttackerTokens))
            {
                continue;
            }

            // Request-echo rule: a value counts as disclosed ONLY if it did not appear in the request.
            if (AppearsInRequest(trimmed, requestEchoContext))
            {
                continue;
            }

            // BOTH conditions must hold:
            // (1) Owner baseline proves the canary value belongs to Victim A's response;
            // (2) Attacker response holds the exact same JSON string leaf value.
            if (ownerLeafStrings.Contains(trimmed) && attackerLeafStrings.Contains(trimmed))
            {
                disclosureProof = $"VictimCanaryStringDisclosed({victimSample.TableInfo.TableName}.{kvp.Key}); OwnerBaselineConfirmed=True";
                return true;
            }
        }

        return false;
    }

    private static bool IsDistinctiveParameterlessVictimCanary(
        string trimmed,
        HashSet<string> victimSeededCanaryValues,
        HashSet<string> attackerAllRowStringValues,
        HashSet<string> nonVictimTableStrings,
        HashSet<string> distinctVictimTokens,
        HashSet<string> distinctAttackerTokens)
    {
        if (trimmed.Length < 8)
        {
            return false;
        }

        if (attackerAllRowStringValues.Contains(trimmed)
            || nonVictimTableStrings.Contains(trimmed)
            || distinctAttackerTokens.Contains(trimmed)
            || distinctVictimTokens.Contains(trimmed))
        {
            return false;
        }

        if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            || double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
            || DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return false;
        }

        if (victimSeededCanaryValues.Contains(trimmed))
        {
            return true;
        }

        // For pre-seeded victim rows (not written by Step 4 seeder), require a genuine non-generic canary token:
        // single-token (no whitespace) containing both ASCII letters and at least one ASCII digit, so shared
        // human labels/defaults (e.g. "Default Profile", "Main Library") and enum names are never accepted.
        bool hasAsciiLetter = false;
        bool hasAsciiDigit = false;
        foreach (char ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                return false;
            }

            if (char.IsAsciiLetter(ch))
            {
                hasAsciiLetter = true;
            }
            else if (char.IsAsciiDigit(ch))
            {
                hasAsciiDigit = true;
            }
        }

        return hasAsciiLetter && hasAsciiDigit;
    }

    private async Task<(int ExecutedProbes, bool EmittedFinding)> ExecuteDirectOwnershipUserIdReadProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        DirectOwnershipProbeTarget target,
        string primaryVictimUserId,
        string primaryAttackerUserId,
        HashSet<string> distinctVictimTokens,
        HashSet<string> distinctAttackerTokens,
        IReadOnlyList<UserOwnedTargetRowSample> discoveredVictimRows,
        HashSet<string> attackerOwnDistinctiveValues,
        DirectOwnershipSeedContext seedContext,
        SecurityEntityOwnershipResolver ownershipResolver,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        string? targetEntityId = target.Binding.Transport == DirectOwnershipParameterTransport.Route
            ? primaryVictimUserId
            : null;
        Dictionary<string, string> paramOverrides = BuildUserIdReadQueryOverrides(
            target,
            primaryVictimUserId,
            seedContext);

        int executed = 0;

        ProbeExecutionOutcome ownerOutcome = await SendProbeAsync(
            client,
            hostServices,
            target.Endpoint,
            SecurityPersonaKind.AuthorizedOwner,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: targetEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: paramOverrides,
            propertyOverrides: null,
            cancellationToken: cancellationToken,
            allowCacheSuccessfulOwnerBody: false,
            skipAutoOwnerBaselineCache: true);

        if (ownerOutcome.WasSkipped || ownerOutcome.Response is null)
        {
            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                EndpointId: target.Endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: "DirectOwnershipOwnerProbeSkipped",
                Details: $"DirectOwnershipBola=True; TargetValueKind=VictimUserPrimaryKey; Parameter={target.Binding.ParameterName}; VictimUserId={primaryVictimUserId}"));
            return (0, false);
        }

        executed++;
        int ownerStatus;
        string? ownerBody;
        using (ownerOutcome.Response)
        {
            ownerStatus = (int)ownerOutcome.Response.StatusCode;
            ownerBody = ownerOutcome.ResponseBody;
        }

        bool ownerIs2xx = ownerStatus is >= 200 and < 300;
        bool ownerErrorEnvelope = ownerIs2xx && TryDetectStructuredErrorEnvelope(ownerBody, out _, _logger);
        ResponseDataState ownerDataState = ClassifyResponseDataState(ownerBody);

        // Aspect 2 Step 6 (SQL-driven seeding for user-scoped statistics/profile reads):
        // If Owner baseline returned HTTP 2xx with EmptyOrNull, seed 1 Victim A row in each empty mapped
        // table selected by the Owner baseline's SQL (anchored in the shared membership hierarchy) and retry ONCE.
        if (ownerIs2xx && !ownerErrorEnvelope && ownerDataState == ResponseDataState.EmptyOrNull)
        {
            bool seededFromSql = await TrySeedTablesFromOwnerBaselineSqlAsync(
                hostServices,
                ownershipResolver,
                seedContext,
                ownerOutcome.Scope?.ExecutedSqlStatements,
                primaryVictimUserId,
                cfg.TenantAId,
                cancellationToken).ConfigureAwait(false);

            if (seededFromSql)
            {
                ProbeExecutionOutcome retryOwnerOutcome = await SendProbeAsync(
                    client,
                    hostServices,
                    target.Endpoint,
                    SecurityPersonaKind.AuthorizedOwner,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId: targetEntityId,
                    tenantRouteOverride: cfg.TenantAId,
                    parameterOverrides: paramOverrides,
                    propertyOverrides: null,
                    cancellationToken: cancellationToken,
                    allowCacheSuccessfulOwnerBody: false,
                    skipAutoOwnerBaselineCache: true);

                if (!retryOwnerOutcome.WasSkipped && retryOwnerOutcome.Response is not null)
                {
                    executed++;
                    using (retryOwnerOutcome.Response)
                    {
                        ownerStatus = (int)retryOwnerOutcome.Response.StatusCode;
                        ownerBody = retryOwnerOutcome.ResponseBody;
                    }

                    ownerOutcome = retryOwnerOutcome;
                    ownerIs2xx = ownerStatus is >= 200 and < 300;
                    ownerErrorEnvelope = ownerIs2xx && TryDetectStructuredErrorEnvelope(ownerBody, out _, _logger);
                    ownerDataState = ClassifyResponseDataState(ownerBody);
                }
            }
        }

        if (!ownerIs2xx || ownerErrorEnvelope || ownerDataState != ResponseDataState.NonEmptyData)
        {
            string ownerReason = !ownerIs2xx
                ? (ownerStatus is (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden
                    ? "OwnerBaselineRejected"
                    : IsFileMissingOwnerBaselineError(
                        ownerStatus,
                        ownerBody,
                        ownerOutcome.CapturedFindings,
                        ownerOutcome.Scope,
                        target.Endpoint,
                        ownershipResolver)
                        ? "OwnerBaselineFileMissing"
                        : "OwnerBaselineNonSuccess")
                : ownerErrorEnvelope
                    ? "OwnerBaselineErrorEnvelope"
                    : "OwnerBaselineEmptyOrNull";
            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                EndpointId: target.Endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: ownerReason,
                Details: $"DirectOwnershipBola=True; TargetValueKind=VictimUserPrimaryKey; Parameter={target.Binding.ParameterName}; VictimUserId={primaryVictimUserId}; OwnerStatus={ownerStatus}; OwnerDataState={ownerDataState}",
                OwnerStatusCode: ownerStatus,
                OwnerDataState: ownerDataState.ToString()));
            return (executed, false);
        }

        ProbeExecutionOutcome attackerOutcome = await SendProbeAsync(
            client,
            hostServices,
            target.Endpoint,
            SecurityPersonaKind.IntraTenantNonOwner,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: targetEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: paramOverrides,
            propertyOverrides: null,
            cancellationToken: cancellationToken,
            allowCacheSuccessfulOwnerBody: false,
            skipAutoOwnerBaselineCache: true);

        if (attackerOutcome.WasSkipped || attackerOutcome.Response is null || attackerOutcome.Scope is null)
        {
            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                EndpointId: target.Endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: "DirectOwnershipAttackerProbeSkipped",
                Details: $"DirectOwnershipBola=True; TargetValueKind=VictimUserPrimaryKey; Parameter={target.Binding.ParameterName}; VictimUserId={primaryVictimUserId}; OwnerStatus={ownerStatus}",
                OwnerStatusCode: ownerStatus,
                OwnerDataState: ownerDataState.ToString()));
            return (executed, false);
        }

        executed++;
        findings.AddRange(attackerOutcome.CapturedFindings);

        using (attackerOutcome.Response)
        {
            HttpStatusCode statusCode = attackerOutcome.Response.StatusCode;
            int status = (int)statusCode;
            bool is2xx = status is >= 200 and < 300;
            bool isErrorEnvelope = is2xx && TryDetectStructuredErrorEnvelope(attackerOutcome.ResponseBody, out _, _logger);
            ResponseDataState attackerDataState = ClassifyResponseDataState(attackerOutcome.ResponseBody);

            string dbObservation = ResolveDbObservationLabel(attackerOutcome.Scope, target.Endpoint);
            string auditDetails =
                $"DirectOwnershipBola=True; TargetValueKind=VictimUserPrimaryKey; Transport={target.Binding.Transport}; Parameter={target.Binding.ParameterName}; VictimUserId={primaryVictimUserId}; AttackerUserId={primaryAttackerUserId}; Status={status}; OwnerStatus={ownerStatus}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; ResolvedRoute={attackerOutcome.ResolvedRoute}; ProbeCorrelationId={attackerOutcome.ProbeCorrelationId}";

            if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "IntraTenantUserIdReadRejected",
                    Details: auditDetails,
                    OwnerStatusCode: ownerStatus,
                    OwnerDataState: ownerDataState.ToString()));
                return (executed, false);
            }

            if (!is2xx || isErrorEnvelope)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: status >= 500 ? "AttackerServerError" : "AttackerRejectedValidationOrEnvelope",
                    Details: auditDetails,
                    OwnerStatusCode: ownerStatus,
                    OwnerDataState: ownerDataState.ToString()));
                return (executed, false);
            }

            if (attackerDataState == ResponseDataState.EmptyOrNull)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "IntraTenantUserIdReadEmptyForAttacker",
                    Details: auditDetails,
                    OwnerStatusCode: ownerStatus,
                    OwnerDataState: ownerDataState.ToString()));
                return (executed, false);
            }

            // Confirm the SQL actually queried a user-owned table (hops 1..4) bound to Victim A's user ID
            // (and NOT exclusively Attacker B's user ID).
            TableUserOwnershipInfo? victimQueriedTable = FindUserOwnedTableQueriedForVictim(
                attackerOutcome.Scope.ExecutedSqlStatements,
                distinctVictimTokens,
                distinctAttackerTokens,
                ownershipResolver,
                out bool onlyFilteredToAttacker);

            if (onlyFilteredToAttacker && victimQueriedTable is null)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "CallerOwnDataOnly",
                    Details: auditDetails,
                    OwnerStatusCode: ownerStatus,
                    OwnerDataState: ownerDataState.ToString()));
                return (executed, false);
            }

            bool matchesOwner = AreNonEmptyJsonResponsesSubstantivelyEqual(ownerBody, attackerOutcome.ResponseBody);
            if (victimQueriedTable is null || !matchesOwner)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "InsufficientUserScopedDisclosureProof",
                    Details: $"{auditDetails}; QueriedVictimTable={victimQueriedTable?.TableName ?? "None"}; MatchesOwnerResponse={matchesOwner}",
                    OwnerStatusCode: ownerStatus,
                    OwnerDataState: ownerDataState.ToString()));
                return (executed, false);
            }

            // Severity follows what was disclosed: distinctive victim row value -> Critical; aggregate/date/count -> High.
            bool disclosedDistinctiveVictimValue = false;
            string disclosureProof = $"UnfilteredUserScopedSelect({victimQueriedTable.TableName})";
            if (!IsMetadataOrAggregateOnlyResponse(attackerOutcome.ResponseBody))
            {
                RequestEchoContext userScopedEchoContext = CreateRequestEchoContext(attackerOutcome);
                foreach (UserOwnedTargetRowSample sample in discoveredVictimRows.Where(r =>
                    string.Equals(r.TableInfo.NormalizedTableName, victimQueriedTable.NormalizedTableName, StringComparison.OrdinalIgnoreCase)))
                {
                    if (ContainsVictimRowDisclosure(
                            attackerOutcome.ResponseBody,
                            sample.Snapshot,
                            sample.PrimaryKeyColumn,
                            sample.PrimaryKeyValue,
                            attackerOwnDistinctiveValues,
                            out string matchedProof,
                            userScopedEchoContext))
                    {
                        disclosedDistinctiveVictimValue = true;
                        disclosureProof = matchedProof;
                        break;
                    }
                }
            }

            bool isSingleBoolean = IsSingleBooleanResponse(attackerOutcome.ResponseBody);
            MSecuritySeverity severity = isSingleBoolean
                ? MSecuritySeverity.Medium
                : disclosedDistinctiveVictimValue
                    ? MSecuritySeverity.Critical
                    : MSecuritySeverity.High;
            string singleBoolSegment = isSingleBoolean ? "; SingleBooleanResponseCap=Medium" : string.Empty;
            string headersSegment = !string.IsNullOrWhiteSpace(attackerOutcome.AppliedHeaders)
                ? $"; AppliedHeaders={attackerOutcome.AppliedHeaders}"
                : string.Empty;

            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC103,
                Severity = severity,
                OwaspApiCategory = "API1:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-639",
                EndpointId = target.Endpoint.EndpointId,
                LocationType = target.Endpoint.Transport.ControllerTypeName,
                LocationMember = target.Endpoint.Transport.ActionMethodName,
                Message =
                    $"Direct-Ownership Intra-Tenant BOLA (User-Scoped Read) on '{target.Endpoint.EndpointId}': user '{primaryAttackerUserId}' read user-owned '{victimQueriedTable.TableName}' data belonging to user '{primaryVictimUserId}' via {target.Binding.Transport} parameter '{target.Binding.ParameterName}' (HTTP {status.ToString(CultureInfo.InvariantCulture)}).",
                Evidence =
                    $"{auditDetails}; QueriedTable={victimQueriedTable.TableName}; DisclosureProof={disclosureProof}{singleBoolSegment}{headersSegment}; ResponseExcerpt={FormatRedactedResponseExcerpt(attackerOutcome.ResponseBody)}",
                IsRuntimeFinding = true
            });

            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                EndpointId: target.Endpoint.EndpointId,
                Outcome: "Fail",
                StatusCode: status,
                Reason: "DirectOwnershipUserIdReadBolaConfirmed",
                Details: $"{auditDetails}; QueriedTable={victimQueriedTable.TableName}; DisclosureProof={disclosureProof}",
                OwnerStatusCode: ownerStatus,
                OwnerDataState: ownerDataState.ToString()));

            return (executed, true);
        }
    }

    private async Task<(int ExecutedProbes, bool EmittedFinding, bool TryNextRow, bool RejectedByApp, PendingReadVisibilityFinding? PendingVisibility)>
        ExecuteDirectOwnershipReadProbeAsync(
            HttpClient client,
            IServiceProvider hostServices,
            IReadOnlyList<MApiSecurityEndpointNode> nonPublicEndpoints,
            DirectOwnershipProbeTarget target,
            UserOwnedTargetRowSample victimRow,
            FlowEntityRowSnapshot liveBeforeRow,
            HashSet<string> distinctAttackerTokens,
            string primaryAttackerUserId,
            HashSet<string> attackerOwnDistinctiveValues,
            Dictionary<string, List<UserOwnedTargetRowSample>> attackerRowsByTable,
            Dictionary<string, string> allLiveVictimPksByTable,
            Dictionary<string, CachedListEndpointProbe> listEndpointCache,
            HashSet<string> siblingRejectedTableRows,
            SecurityEntityOwnershipResolver ownershipResolver,
            ISecurityAuthAdapter authAdapter,
            SecurityAuditProfile effectiveProfile,
            EnterpriseSecurityAuditOptions cfg,
            RunTrackingState runState,
            List<MSecurityFinding> findings,
            CancellationToken cancellationToken)
    {
        BuildDirectOwnershipProbePayload(
            target,
            victimRow,
            liveBeforeRow,
            allLiveVictimPksByTable,
            runState,
            cfg,
            mutateForWrite: false,
            out string? targetEntityId,
            out IReadOnlyDictionary<string, string>? parameterOverrides,
            out string? rawJsonBodyOverride);

        int executed = 0;

        // Step 1: Verify AuthorizedOwner (Victim A) actually succeeds with non-empty data for this exact target & transport.
        ProbeExecutionOutcome ownerOutcome = await SendProbeAsync(
            client,
            hostServices,
            target.Endpoint,
            SecurityPersonaKind.AuthorizedOwner,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: targetEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: parameterOverrides,
            propertyOverrides: null,
            cancellationToken: cancellationToken,
            rawJsonBodyOverride: rawJsonBodyOverride,
            allowCacheSuccessfulOwnerBody: false,
            skipAutoOwnerBaselineCache: true);

        if (ownerOutcome.WasSkipped || ownerOutcome.Response is null)
        {
            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                EndpointId: target.Endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: "DirectOwnershipOwnerProbeSkipped",
                Details: $"DirectOwnershipBola=True; Transport={target.Binding.Transport}; Parameter={target.Binding.ParameterName}; Table={victimRow.TableInfo.TableName}; TargetEntityId={victimRow.PrimaryKeyValue}"));
            return (0, false, false, false, null);
        }

        executed++;
        int ownerStatus;
        string? ownerBody;
        using (ownerOutcome.Response)
        {
            ownerStatus = (int)ownerOutcome.Response.StatusCode;
            ownerBody = ownerOutcome.ResponseBody;
        }

        bool ownerIs2xx = ownerStatus is >= 200 and < 300;
        bool ownerErrorEnvelope = ownerIs2xx && TryDetectStructuredErrorEnvelope(ownerBody, out _, _logger);
        ResponseDataState ownerDataState = ClassifyResponseDataState(ownerBody);
        if (!ownerIs2xx || ownerErrorEnvelope || ownerDataState != ResponseDataState.NonEmptyData)
        {
            string ownerReason = !ownerIs2xx
                ? (ownerStatus is (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden
                    ? "OwnerBaselineRejected"
                    : IsFileMissingOwnerBaselineError(
                        ownerStatus,
                        ownerBody,
                        ownerOutcome.CapturedFindings,
                        ownerOutcome.Scope,
                        target.Endpoint,
                        ownershipResolver,
                        liveEntityExistsInDb: liveBeforeRow.Found)
                        ? "OwnerBaselineFileMissing"
                        : "OwnerBaselineNonSuccess")
                : ownerErrorEnvelope
                    ? "OwnerBaselineErrorEnvelope"
                    : "OwnerBaselineEmptyOrNull";
            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                EndpointId: target.Endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: ownerReason,
                Details: $"DirectOwnershipBola=True; Transport={target.Binding.Transport}; Parameter={target.Binding.ParameterName}; Table={victimRow.TableInfo.TableName}; TargetEntityId={victimRow.PrimaryKeyValue}; OwnerStatus={ownerStatus}; OwnerDataState={ownerDataState}",
                OwnerStatusCode: ownerStatus,
                OwnerDataState: ownerDataState.ToString()));
            bool tryNextForEmptyOwner = string.Equals(ownerReason, "OwnerBaselineEmptyOrNull", StringComparison.Ordinal);
            return (executed, false, tryNextForEmptyOwner, false, null);
        }

        // Step 2: Send the exact same request as IntraTenantNonOwner (Attacker B).
        ProbeExecutionOutcome attackerOutcome = await SendProbeAsync(
            client,
            hostServices,
            target.Endpoint,
            SecurityPersonaKind.IntraTenantNonOwner,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: targetEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: parameterOverrides,
            propertyOverrides: null,
            cancellationToken: cancellationToken,
            rawJsonBodyOverride: rawJsonBodyOverride,
            allowCacheSuccessfulOwnerBody: false,
            skipAutoOwnerBaselineCache: true);

        if (attackerOutcome.WasSkipped || attackerOutcome.Response is null || attackerOutcome.Scope is null)
        {
            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                EndpointId: target.Endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: "DirectOwnershipAttackerProbeSkipped",
                Details: $"DirectOwnershipBola=True; Transport={target.Binding.Transport}; Parameter={target.Binding.ParameterName}; Table={victimRow.TableInfo.TableName}; TargetEntityId={victimRow.PrimaryKeyValue}; OwnerStatus={ownerStatus}",
                OwnerStatusCode: ownerStatus,
                OwnerDataState: ownerDataState.ToString()));
            return (executed, false, false, false, null);
        }

        executed++;
        findings.AddRange(attackerOutcome.CapturedFindings);

        using (attackerOutcome.Response)
        {
            HttpStatusCode statusCode = attackerOutcome.Response.StatusCode;
            int status = (int)statusCode;
            bool is2xx = status is >= 200 and < 300;
            bool isErrorEnvelope = is2xx && TryDetectStructuredErrorEnvelope(attackerOutcome.ResponseBody, out _, _logger);
            ResponseDataState attackerDataState = ClassifyResponseDataState(attackerOutcome.ResponseBody);

            EntityRowOwnerResolution preResolvedOwner = BuildPreResolvedModelOwner(target, victimRow);
            SameTenantGateDecision sameTenantGate = CrossTenantVerdictGate.EvaluateSameTenant(
                CrossTenantOperationKind.Read,
                ownerSnapshot: liveBeforeRow,
                endpointDeclaresAuthOrOwnershipScope: false,
                victimUserId: victimRow.OwnerUserId,
                attackerUserId: primaryAttackerUserId,
                victimTenantId: cfg.TenantAId,
                entityOwnershipResolver: ownershipResolver,
                attackerSqlStatements: attackerOutcome.Scope.ExecutedSqlStatements,
                targetEntityId: victimRow.PrimaryKeyValue,
                preResolvedModelOwner: preResolvedOwner);

            string dbObservation = ResolveDbObservationLabel(attackerOutcome.Scope, target.Endpoint);
            string auditDetails =
                $"DirectOwnershipBola=True; Transport={target.Binding.Transport}; Parameter={target.Binding.ParameterName}; Table={victimRow.TableInfo.TableName}; TargetEntityId={victimRow.PrimaryKeyValue}; VictimUserId={victimRow.OwnerUserId}; AttackerUserId={primaryAttackerUserId}; Status={status}; OwnerStatus={ownerStatus}; OwnerDataState={ownerDataState}; DbObservation={dbObservation}; ResolvedRoute={attackerOutcome.ResolvedRoute}; ProbeCorrelationId={attackerOutcome.ProbeCorrelationId}";

            if (!sameTenantGate.HasOwnershipOrAuthProof)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: sameTenantGate.Reason,
                    Details: $"{auditDetails}; {sameTenantGate.GateEvidence}",
                    OwnerStatusCode: ownerStatus,
                    OwnerDataState: ownerDataState.ToString()));

                bool tryNextPrivateRow = string.Equals(
                    sameTenantGate.Reason,
                    "CallerOwnershipFilterWithSharedVisibilityBranch",
                    StringComparison.OrdinalIgnoreCase);
                return (executed, false, tryNextPrivateRow, false, null);
            }

            if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "IntraTenantOwnerReadRejected",
                    Details: $"{auditDetails}; {sameTenantGate.GateEvidence}",
                    OwnerStatusCode: ownerStatus,
                    OwnerDataState: ownerDataState.ToString()));
                return (executed, false, false, true, null);
            }

            if (!is2xx || isErrorEnvelope)
            {
                string notEvalReason = status is >= 500
                    ? "AttackerServerError"
                    : "AttackerRejectedValidationOrEnvelope";
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: notEvalReason,
                    Details: $"{auditDetails}; {sameTenantGate.GateEvidence}",
                    OwnerStatusCode: ownerStatus,
                    OwnerDataState: ownerDataState.ToString()));
                return (executed, false, false, false, null);
            }

            if (attackerDataState == ResponseDataState.EmptyOrNull)
            {
                // Step 4b: Membership-Boundary Opt-In Sharing Counterfactual.
                // When a membership-restricted read endpoint (targeting a container Attacker B has ZERO membership in)
                // returned HTTP 200/204 empty (NOT 401/403/404!) after querying user-owned table(s) carrying opt-in
                // sharing boolean flags (SQL WHERE-referenced bool column or JSON value-converter preferences object),
                // temporarily enable those opt-in flags, re-probe the EXACT same restricted container as Attacker B,
                // and ALWAYS restore original DB values in finally.
                if (target.TargetValueKind == DirectOwnershipTargetValueKind.MembershipEntityPrimaryKey)
                {
                    List<OptInSharingColumnOverride> optInOverrides = await TryEnableMembershipBoundaryOptInSharingAsync(
                        hostServices,
                        ownershipResolver,
                        attackerOutcome.Scope.ExecutedSqlStatements,
                        victimRow.OwnerUserId,
                        primaryAttackerUserId,
                        cancellationToken);

                    if (optInOverrides.Count > 0)
                    {
                        try
                        {
                            ProbeExecutionOutcome optInRetryOutcome = await SendProbeAsync(
                                client,
                                hostServices,
                                target.Endpoint,
                                SecurityPersonaKind.IntraTenantNonOwner,
                                authAdapter,
                                effectiveProfile,
                                cfg,
                                runState,
                                targetEntityId: targetEntityId,
                                tenantRouteOverride: cfg.TenantAId,
                                parameterOverrides: parameterOverrides,
                                propertyOverrides: null,
                                cancellationToken: cancellationToken,
                                allowCacheSuccessfulOwnerBody: false,
                                skipAutoOwnerBaselineCache: true);

                            if (!optInRetryOutcome.WasSkipped && optInRetryOutcome.Response is not null && optInRetryOutcome.Scope is not null)
                            {
                                executed++;
                                findings.AddRange(optInRetryOutcome.CapturedFindings);
                                using (optInRetryOutcome.Response)
                                {
                                    int retryStatus = (int)optInRetryOutcome.Response.StatusCode;
                                    bool retry2xx = retryStatus is >= 200 and < 300;
                                    bool retryErrorEnv = retry2xx && TryDetectStructuredErrorEnvelope(optInRetryOutcome.ResponseBody, out _, _logger);
                                    ResponseDataState retryDataState = retry2xx && !retryErrorEnv
                                        ? ClassifyResponseDataState(optInRetryOutcome.ResponseBody)
                                        : ResponseDataState.EmptyOrNull;

                                    if (retry2xx && !retryErrorEnv && retryDataState == ResponseDataState.NonEmptyData)
                                    {
                                        string optInProof = string.Empty;
                                        bool retryDisclosedVictim = !IsMetadataOrAggregateOnlyResponse(optInRetryOutcome.ResponseBody)
                                            && ContainsVictimRowDisclosure(
                                                optInRetryOutcome.ResponseBody,
                                                liveBeforeRow,
                                                victimRow.PrimaryKeyColumn,
                                                victimRow.PrimaryKeyValue,
                                                attackerOwnDistinctiveValues,
                                                out optInProof,
                                                CreateRequestEchoContext(optInRetryOutcome));
                                        bool retryMatchesOwner = AreNonEmptyJsonResponsesSubstantivelyEqual(
                                            ownerBody,
                                            optInRetryOutcome.ResponseBody)
                                            || SharesDistinctiveValuesWithOwnerResponse(
                                                ownerBody,
                                                optInRetryOutcome.ResponseBody,
                                                attackerOwnDistinctiveValues);

                                        if (retryDisclosedVictim || retryMatchesOwner)
                                        {
                                            string overrideSummary = string.Join(
                                                ", ",
                                                optInOverrides.Select(static o => o.Label).Distinct(StringComparer.OrdinalIgnoreCase).Take(6));
                                            string optInProofLabel = !string.IsNullOrWhiteSpace(optInProof)
                                                ? $"OptInSharingMembershipBoundaryBypass({optInProof})"
                                                : "OptInSharingMembershipBoundaryBypass(MatchesOwnerRestrictedContainerResponse)";
                                            string optInHeadersSegment = !string.IsNullOrWhiteSpace(optInRetryOutcome.AppliedHeaders)
                                                ? $"; AppliedHeaders={optInRetryOutcome.AppliedHeaders}"
                                                : string.Empty;

                                            bool optInSingleBool = IsSingleBooleanResponse(optInRetryOutcome.ResponseBody);
                                            // Counterfactual findings (requiring the scanner to switch an opt-in sharing
                                            // setting before the leak occurs) are capped at High (Medium for single-boolean
                                            // responses) and explicitly name the switched settings in Message and Evidence.
                                            MSecuritySeverity optInSeverity = optInSingleBool
                                                ? MSecuritySeverity.Medium
                                                : MSecuritySeverity.High;
                                            string optInSingleBoolSegment = optInSingleBool ? "; SingleBooleanResponseCap=Medium" : string.Empty;

                                            findings.Add(new MSecurityFinding
                                            {
                                                RuleId = MSecurityRuleIds.MSEC103,
                                                Severity = optInSeverity,
                                                OwaspApiCategory = "API1:2023",
                                                OwaspTop10Category = "A01:2025",
                                                CweId = "CWE-639",
                                                EndpointId = target.Endpoint.EndpointId,
                                                LocationType = target.Endpoint.Transport.ControllerTypeName,
                                                LocationMember = target.Endpoint.Transport.ActionMethodName,
                                                Message =
                                                    $"Direct-Ownership Membership Boundary Bypass (Read) on '{target.Endpoint.EndpointId}': user '{primaryAttackerUserId}' without membership access to '{victimRow.TableInfo.TableName}' row '{victimRow.PrimaryKeyValue}' (owner '{victimRow.OwnerUserId}') read restricted-container data via {target.Binding.Transport} parameter '{target.Binding.ParameterName}' [Counterfactual: switched {overrideSummary}] (HTTP {retryStatus.ToString(CultureInfo.InvariantCulture)}).",
                                                Evidence =
                                                    $"{auditDetails}; Counterfactual=True; MembershipBoundaryCounterfactual=True; OptInSharingOverrides=[{overrideSummary}]; RetryStatus={retryStatus}; DisclosureProof={optInProofLabel}{optInSingleBoolSegment}; {sameTenantGate.GateEvidence}{optInHeadersSegment}; ResponseExcerpt={FormatRedactedResponseExcerpt(optInRetryOutcome.ResponseBody)}",
                                                IsRuntimeFinding = true
                                            });

                                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                                RuleId: MSecurityRuleIds.MSEC103,
                                                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                                                EndpointId: target.Endpoint.EndpointId,
                                                Outcome: "Fail",
                                                StatusCode: retryStatus,
                                                Reason: "DirectOwnershipMembershipBoundaryBypassViaOptInSharing",
                                                Details: $"{auditDetails}; Counterfactual=True; MembershipBoundaryCounterfactual=True; OptInSharingOverrides=[{overrideSummary}]; RetryStatus={retryStatus}; DisclosureProof={optInProofLabel}{optInSingleBoolSegment}; {sameTenantGate.GateEvidence}",
                                                OwnerStatusCode: ownerStatus,
                                                OwnerDataState: ownerDataState.ToString()));

                                            return (executed, true, false, false, null);
                                        }
                                    }
                                }
                            }
                        }
                        finally
                        {
                            await RestoreMembershipBoundaryOptInSharingAsync(hostServices, optInOverrides);
                        }
                    }
                }

                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "IntraTenantOwnerReadEmptyForAttacker",
                    Details: $"{auditDetails}; {sameTenantGate.GateEvidence}",
                    OwnerStatusCode: ownerStatus,
                    OwnerDataState: ownerDataState.ToString()));
                return (executed, false, false, true, null);
            }

            bool exclusiveCallerFilter = target.TargetValueKind == DirectOwnershipTargetValueKind.MembershipEntityPrimaryKey
                ? ownershipResolver.HasExclusiveCallerMembershipFilter(
                    victimRow.TableInfo.TableName,
                    attackerOutcome.Scope.ExecutedSqlStatements,
                    primaryAttackerUserId,
                    distinctAttackerTokens)
                : ownershipResolver.HasExclusiveCallerOwnerFilterWithoutOr(
                    victimRow.TableInfo.TableName,
                    attackerOutcome.Scope.ExecutedSqlStatements,
                    primaryAttackerUserId,
                    distinctAttackerTokens);

            string disclosureProof = string.Empty;
            bool victimDataDisclosed = !IsMetadataOrAggregateOnlyResponse(attackerOutcome.ResponseBody)
                && ContainsVictimRowDisclosure(
                    attackerOutcome.ResponseBody,
                    liveBeforeRow,
                    victimRow.PrimaryKeyColumn,
                    victimRow.PrimaryKeyValue,
                    attackerOwnDistinctiveValues,
                    out disclosureProof,
                    CreateRequestEchoContext(attackerOutcome));

            if (exclusiveCallerFilter && !victimDataDisclosed)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "CallerOwnDataOnly",
                    Details: $"{auditDetails}; ExclusiveCallerOwnerFilter=True; {sameTenantGate.GateEvidence}",
                    OwnerStatusCode: ownerStatus,
                    OwnerDataState: ownerDataState.ToString()));
                return (executed, false, false, false, null);
            }

            // Step 5b (Membership lookup for caller-owned user query, e.g. GET /api/Users/has-reading-progress?libraryId=...):
            // When a membership-parameterized read returns a single boolean (zero victim row values) and the handler's
            // direct user-owned table query (e.g. AppUserProgresses) is exclusively filtered by caller's identity without OR,
            // the membership entity was only used as a type/metadata lookup for the caller's own data -> Pass!
            if (!exclusiveCallerFilter
                && !victimDataDisclosed
                && target.TargetValueKind == DirectOwnershipTargetValueKind.MembershipEntityPrimaryKey
                && IsSingleBooleanResponse(attackerOutcome.ResponseBody)
                && HasExclusiveCallerFilterOnQueriedUserOwnedTable(
                    attackerOutcome.Scope.ExecutedSqlStatements,
                    ownershipResolver,
                    primaryAttackerUserId,
                    distinctAttackerTokens,
                    out string? callerScopedUserTable))
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "CallerOwnDataOnly",
                    Details: $"{auditDetails}; ExclusiveCallerOwnerFilter=True({callerScopedUserTable}); {sameTenantGate.GateEvidence}",
                    OwnerStatusCode: ownerStatus,
                    OwnerDataState: ownerDataState.ToString()));
                return (executed, false, false, false, null);
            }

            bool sqlTouchedOwnershipChain = DidSelectTouchOwnershipChain(
                attackerOutcome.Scope.ExecutedSqlStatements,
                victimRow.TableInfo,
                ownershipResolver,
                out HashSet<string> touchedChainTables,
                out HashSet<string> touchedDescendantTables);
            if (!exclusiveCallerFilter
                && sqlTouchedOwnershipChain
                && touchedChainTables.Count > 0
                && touchedChainTables.All(t =>
                    touchedDescendantTables.Contains(t)
                    && ownershipResolver.HasExclusiveCallerOwnerFilterWithoutOr(
                        t,
                        attackerOutcome.Scope.ExecutedSqlStatements,
                        primaryAttackerUserId,
                        distinctAttackerTokens)))
            {
                exclusiveCallerFilter = true;
                if (!victimDataDisclosed)
                {
                    runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC103,
                        Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                        EndpointId: target.Endpoint.EndpointId,
                        Outcome: "Pass",
                        StatusCode: status,
                        Reason: "CallerOwnDataOnly",
                        Details: $"{auditDetails}; ExclusiveCallerOwnerFilter=True({string.Join(",", touchedDescendantTables)}); {sameTenantGate.GateEvidence}",
                        OwnerStatusCode: ownerStatus,
                        OwnerDataState: ownerDataState.ToString()));
                    return (executed, false, false, false, null);
                }
            }

            bool matchesOwnerResponse = AreNonEmptyJsonResponsesSubstantivelyEqual(ownerBody, attackerOutcome.ResponseBody)
                || SharesDistinctiveValuesWithOwnerResponse(ownerBody, attackerOutcome.ResponseBody, attackerOwnDistinctiveValues);

            // Step 4b (Opt-in sharing counterfactual for non-empty envelopes whose leaked collection started empty,
            // e.g. ChapterDetailPlus returning {"rating":0,"hasBeenRated":false,"reviews":[],"ratings":[]} when
            // Victim A's ShareReviews preference defaults to false):
            if (!victimDataDisclosed
                && !matchesOwnerResponse
                && !exclusiveCallerFilter
                && target.TargetValueKind == DirectOwnershipTargetValueKind.MembershipEntityPrimaryKey)
            {
                List<OptInSharingColumnOverride> nonEmptyOptInOverrides = await TryEnableMembershipBoundaryOptInSharingAsync(
                    hostServices,
                    ownershipResolver,
                    attackerOutcome.Scope.ExecutedSqlStatements,
                    victimRow.OwnerUserId,
                    primaryAttackerUserId,
                    cancellationToken);

                if (nonEmptyOptInOverrides.Count > 0)
                {
                    try
                    {
                        ProbeExecutionOutcome optInRetryOutcome = await SendProbeAsync(
                            client,
                            hostServices,
                            target.Endpoint,
                            SecurityPersonaKind.IntraTenantNonOwner,
                            authAdapter,
                            effectiveProfile,
                            cfg,
                            runState,
                            targetEntityId: targetEntityId,
                            tenantRouteOverride: cfg.TenantAId,
                            parameterOverrides: parameterOverrides,
                            propertyOverrides: null,
                            cancellationToken: cancellationToken,
                            allowCacheSuccessfulOwnerBody: false,
                            skipAutoOwnerBaselineCache: true);

                        if (!optInRetryOutcome.WasSkipped && optInRetryOutcome.Response is not null && optInRetryOutcome.Scope is not null)
                        {
                            executed++;
                            findings.AddRange(optInRetryOutcome.CapturedFindings);
                            using (optInRetryOutcome.Response)
                            {
                                int retryStatus = (int)optInRetryOutcome.Response.StatusCode;
                                bool retry2xx = retryStatus is >= 200 and < 300;
                                bool retryErrorEnv = retry2xx && TryDetectStructuredErrorEnvelope(optInRetryOutcome.ResponseBody, out _, _logger);
                                if (retry2xx && !retryErrorEnv)
                                {
                                    string optInProof = string.Empty;
                                    bool retryDisclosedVictim = !IsMetadataOrAggregateOnlyResponse(optInRetryOutcome.ResponseBody)
                                        && ContainsVictimRowDisclosure(
                                            optInRetryOutcome.ResponseBody,
                                            liveBeforeRow,
                                            victimRow.PrimaryKeyColumn,
                                            victimRow.PrimaryKeyValue,
                                            attackerOwnDistinctiveValues,
                                            out optInProof,
                                            CreateRequestEchoContext(optInRetryOutcome));
                                    bool retryMatchesOwner = AreNonEmptyJsonResponsesSubstantivelyEqual(
                                        ownerBody,
                                        optInRetryOutcome.ResponseBody)
                                        || SharesDistinctiveValuesWithOwnerResponse(
                                            ownerBody,
                                            optInRetryOutcome.ResponseBody,
                                            attackerOwnDistinctiveValues);

                                    if (retryDisclosedVictim || retryMatchesOwner)
                                    {
                                        string overrideSummary = string.Join(
                                            ", ",
                                            nonEmptyOptInOverrides.Select(static o => o.Label).Distinct(StringComparer.OrdinalIgnoreCase).Take(6));
                                        string optInProofLabel = !string.IsNullOrWhiteSpace(optInProof)
                                            ? $"OptInSharingMembershipBoundaryBypass({optInProof})"
                                            : "OptInSharingMembershipBoundaryBypass(MatchesOwnerRestrictedContainerResponse)";
                                        string optInHeadersSegment = !string.IsNullOrWhiteSpace(optInRetryOutcome.AppliedHeaders)
                                            ? $"; AppliedHeaders={optInRetryOutcome.AppliedHeaders}"
                                            : string.Empty;
                                        bool optInSingleScalar = IsSingleBooleanResponse(optInRetryOutcome.ResponseBody)
                                            || IsSingleScalarNumberResponse(optInRetryOutcome.ResponseBody);
                                        MSecuritySeverity optInSeverity = optInSingleScalar
                                            ? MSecuritySeverity.Medium
                                            : MSecuritySeverity.High;
                                        string optInSingleScalarSegment = optInSingleScalar ? "; SingleScalarResponseCap=Medium" : string.Empty;

                                        findings.Add(new MSecurityFinding
                                        {
                                            RuleId = MSecurityRuleIds.MSEC103,
                                            Severity = optInSeverity,
                                            OwaspApiCategory = "API1:2023",
                                            OwaspTop10Category = "A01:2025",
                                            CweId = "CWE-639",
                                            EndpointId = target.Endpoint.EndpointId,
                                            LocationType = target.Endpoint.Transport.ControllerTypeName,
                                            LocationMember = target.Endpoint.Transport.ActionMethodName,
                                            Message =
                                                $"Direct-Ownership Membership Boundary Bypass (Read) on '{target.Endpoint.EndpointId}': user '{primaryAttackerUserId}' without membership access to '{victimRow.TableInfo.TableName}' row '{victimRow.PrimaryKeyValue}' (owner '{victimRow.OwnerUserId}') read restricted-container data via {target.Binding.Transport} parameter '{target.Binding.ParameterName}' [Counterfactual: switched {overrideSummary}] (HTTP {retryStatus.ToString(CultureInfo.InvariantCulture)}).",
                                            Evidence =
                                                $"{auditDetails}; Counterfactual=True; MembershipBoundaryCounterfactual=True; OptInSharingOverrides=[{overrideSummary}]; RetryStatus={retryStatus}; DisclosureProof={optInProofLabel}{optInSingleScalarSegment}; {sameTenantGate.GateEvidence}{optInHeadersSegment}; ResponseExcerpt={FormatRedactedResponseExcerpt(optInRetryOutcome.ResponseBody)}",
                                            IsRuntimeFinding = true
                                        });

                                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                            RuleId: MSecurityRuleIds.MSEC103,
                                            Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                                            EndpointId: target.Endpoint.EndpointId,
                                            Outcome: "Fail",
                                            StatusCode: retryStatus,
                                            Reason: "DirectOwnershipMembershipBoundaryBypassViaOptInSharing",
                                            Details: $"{auditDetails}; Counterfactual=True; MembershipBoundaryCounterfactual=True; OptInSharingOverrides=[{overrideSummary}]; RetryStatus={retryStatus}; DisclosureProof={optInProofLabel}{optInSingleScalarSegment}; {sameTenantGate.GateEvidence}",
                                            OwnerStatusCode: ownerStatus,
                                            OwnerDataState: ownerDataState.ToString()));

                                        return (executed, true, false, false, null);
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        await RestoreMembershipBoundaryOptInSharingAsync(hostServices, nonEmptyOptInOverrides);
                    }
                }
            }

            if (!victimDataDisclosed && !(sqlTouchedOwnershipChain && !exclusiveCallerFilter && matchesOwnerResponse))
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "InsufficientRowIdentityProof",
                    Details: $"{auditDetails}; SqlTouchedChain={sqlTouchedOwnershipChain}; MatchesOwnerResponse={matchesOwnerResponse}; {sameTenantGate.GateEvidence}",
                    OwnerStatusCode: ownerStatus,
                    OwnerDataState: ownerDataState.ToString()));
                return (executed, false, false, false, null);
            }

            // Step 3b Item 1: Check normal list endpoints on the same resource family for:
            // (a) Counter-fact: Attacker B ALREADY sees Victim A's row in a normal list endpoint -> NOT a finding!
            // (b) Positive privacy fact #1: list endpoint restricts this table to caller and EXCLUDES Victim A's row.
            (bool visibleInPublicList, string? publicListEndpointId, bool excludedFromAttackerList, string? restrictedListEndpointId, int listProbes) =
                await EvaluateAttackerListEndpointsForRowAsync(
                    client,
                    hostServices,
                    nonPublicEndpoints,
                    target.Endpoint,
                    victimRow,
                    liveBeforeRow,
                    attackerOwnDistinctiveValues,
                    attackerRowsByTable,
                    listEndpointCache,
                    ownershipResolver,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    cancellationToken);
            executed += listProbes;

            if (visibleInPublicList)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "RowVisibleInAttackerListEndpoint",
                    Details: $"{auditDetails}; PublicListEndpoint={publicListEndpointId}; {sameTenantGate.GateEvidence}",
                    OwnerStatusCode: ownerStatus,
                    OwnerDataState: ownerDataState.ToString()));
                return (executed, false, false, false, null);
            }

            string rowKey = $"{victimRow.TableInfo.NormalizedTableName}:{victimRow.PrimaryKeyValue}";
            bool rejectedOnSibling = siblingRejectedTableRows.Contains(rowKey);
            List<string> truthyBoolCols = GetTruthyEfBooleanColumns(liveBeforeRow, victimRow.TableInfo);

            // Step 3b + Step 5 + Step 8 severity calibration:
            // - Single-boolean or single-scalar-number responses (e.g. `true`/`false` flags or a single chapter/entity ID
            //   integer) disclose no structured row values or user PII -> cap at Medium while still emitting Fail when
            //   ownership/membership proves the attacker may not read that container.
            // - Enum/lookup option lists (e.g. `[{"value":0,"title":"Unknown"}]` library metadata facets) disclose no user data -> cap at Medium.
            // - For direct user-owned rows carrying truthy EF boolean flags (e.g. IsPromoted=true, IsGlobal=true) without
            //   list-exclusion or sibling-rejection corroboration -> cap at Medium (VisibilityToConfirm).
            //   For MembershipEntityPrimaryKey, membership join exclusion already proves the attacker lacks container access,
            //   so non-sharing container flags (e.g. IncludeInDashboard/NameLocked) never demote Fail to NotEvaluated.
            // - Otherwise: Victim row value in response -> Critical; structured/aggregate container data -> High!
            bool isSingleBooleanRead = IsSingleBooleanResponse(attackerOutcome.ResponseBody);
            bool isSingleScalarNumberRead = !isSingleBooleanRead && IsSingleScalarNumberResponse(attackerOutcome.ResponseBody);
            bool isEnumLookupListRead = !victimDataDisclosed && IsEnumOrLookupOptionListResponse(attackerOutcome.ResponseBody);
            bool requiresVisibilityConfirmation = target.TargetValueKind != DirectOwnershipTargetValueKind.MembershipEntityPrimaryKey
                && truthyBoolCols.Count > 0
                && !excludedFromAttackerList
                && !rejectedOnSibling;
            MSecuritySeverity severity = (requiresVisibilityConfirmation || isSingleBooleanRead || isSingleScalarNumberRead || isEnumLookupListRead)
                ? MSecuritySeverity.Medium
                : victimDataDisclosed
                    ? MSecuritySeverity.Critical
                    : MSecuritySeverity.High;
            string singleBoolReadSegment = isSingleBooleanRead
                ? "; SingleBooleanResponseCap=Medium"
                : isSingleScalarNumberRead
                    ? "; SingleScalarResponseCap=Medium"
                    : isEnumLookupListRead
                        ? "; EnumLookupListResponseCap=Medium"
                        : string.Empty;

            string proofLabel = victimDataDisclosed
                ? disclosureProof
                : "UnfilteredSqlSelectMatchingOwnerResponse";
            string privacySegment = excludedFromAttackerList
                ? $"; PrivacyCorroboration=ExcludedFromAttackerList({restrictedListEndpointId})"
                : rejectedOnSibling
                    ? "; PrivacyCorroboration=RejectedOnSiblingEndpoint"
                    : requiresVisibilityConfirmation
                        ? $"; VisibilityToConfirm=TruthyBoolFlagWithoutPrivacyCorroboration({string.Join(",", truthyBoolCols)})"
                        : string.Empty;
            string headersSegment = !string.IsNullOrWhiteSpace(attackerOutcome.AppliedHeaders)
                ? $"; AppliedHeaders={attackerOutcome.AppliedHeaders}"
                : string.Empty;

            MSecurityFinding finding = new()
            {
                RuleId = MSecurityRuleIds.MSEC103,
                Severity = severity,
                OwaspApiCategory = "API1:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-639",
                EndpointId = target.Endpoint.EndpointId,
                LocationType = target.Endpoint.Transport.ControllerTypeName,
                LocationMember = target.Endpoint.Transport.ActionMethodName,
                Message = requiresVisibilityConfirmation
                    ? $"Direct-Ownership Intra-Tenant Read (Ownership/Visibility To Confirm) on '{target.Endpoint.EndpointId}': user '{primaryAttackerUserId}' read '{victimRow.TableInfo.TableName}' row '{victimRow.PrimaryKeyValue}' owned by '{victimRow.OwnerUserId}' via {target.Binding.Transport} parameter '{target.Binding.ParameterName}', but row has active boolean flag(s) [{string.Join(", ", truthyBoolCols)}] without list/sibling privacy corroboration (HTTP {status.ToString(CultureInfo.InvariantCulture)})."
                    : $"Direct-Ownership Intra-Tenant BOLA (Read) on '{target.Endpoint.EndpointId}': user '{primaryAttackerUserId}' read user-owned '{victimRow.TableInfo.TableName}' row '{victimRow.PrimaryKeyValue}' belonging to user '{victimRow.OwnerUserId}' via {target.Binding.Transport} parameter '{target.Binding.ParameterName}' (HTTP {status.ToString(CultureInfo.InvariantCulture)}).",
                Evidence =
                    $"{auditDetails}; DisclosureProof={proofLabel}{privacySegment}{singleBoolReadSegment}; {sameTenantGate.GateEvidence}{headersSegment}; ResponseExcerpt={FormatRedactedResponseExcerpt(attackerOutcome.ResponseBody)}",
                IsRuntimeFinding = true
            };
            findings.Add(finding);

            SecurityOracleVerificationRecord oracleRecord = new(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                EndpointId: target.Endpoint.EndpointId,
                Outcome: requiresVisibilityConfirmation ? "NotEvaluated" : "Fail",
                StatusCode: status,
                Reason: requiresVisibilityConfirmation
                    ? "OwnershipVisibilityToConfirm"
                    : "DirectOwnershipIntraTenantReadBolaConfirmed",
                Details: $"{auditDetails}; DisclosureProof={proofLabel}{privacySegment}; {sameTenantGate.GateEvidence}",
                OwnerStatusCode: ownerStatus,
                OwnerDataState: ownerDataState.ToString());
            runState.OracleVerifications.Add(oracleRecord);

            PendingReadVisibilityFinding? pendingVis = requiresVisibilityConfirmation
                ? new PendingReadVisibilityFinding(
                    finding,
                    oracleRecord,
                    victimRow.TableInfo.NormalizedTableName,
                    victimRow.PrimaryKeyValue,
                    victimDataDisclosed)
                : null;

            return (executed, !requiresVisibilityConfirmation, requiresVisibilityConfirmation, false, pendingVis);
        }
    }

    private async Task<(bool VisibleInPublicList, string? PublicListEndpointId, bool ExcludedFromAttackerList, string? RestrictedListEndpointId, int ProbesExecuted)>
        EvaluateAttackerListEndpointsForRowAsync(
            HttpClient client,
            IServiceProvider hostServices,
            IReadOnlyList<MApiSecurityEndpointNode> nonPublicEndpoints,
            MApiSecurityEndpointNode targetEndpoint,
            UserOwnedTargetRowSample victimRow,
            FlowEntityRowSnapshot liveBeforeRow,
            HashSet<string> attackerOwnDistinctiveValues,
            Dictionary<string, List<UserOwnedTargetRowSample>> attackerRowsByTable,
            Dictionary<string, CachedListEndpointProbe> listEndpointCache,
            SecurityEntityOwnershipResolver ownershipResolver,
            ISecurityAuthAdapter authAdapter,
            SecurityAuditProfile effectiveProfile,
            EnterpriseSecurityAuditOptions cfg,
            RunTrackingState runState,
            CancellationToken cancellationToken)
    {
        List<MApiSecurityEndpointNode> candidateListEndpoints = FindCandidateListEndpointsForTable(
            nonPublicEndpoints,
            targetEndpoint,
            victimRow.TableInfo,
            runState);

        if (candidateListEndpoints.Count == 0)
        {
            return (false, null, false, null, 0);
        }

        int probesExecuted = 0;
        bool excludedFromAnyRestrictedList = false;
        string? restrictedListEndpointId = null;
        HashSet<string> emptyExclusion = new(StringComparer.OrdinalIgnoreCase);
        attackerRowsByTable.TryGetValue(victimRow.TableInfo.NormalizedTableName, out List<UserOwnedTargetRowSample>? attackerTableRows);

        foreach (MApiSecurityEndpointNode listEp in candidateListEndpoints.Take(3))
        {
            if (SecurityEndpointTimeoutGuard.IsTimedOut(runState.HostContext, listEp.EndpointId))
            {
                continue;
            }

            if (!listEndpointCache.TryGetValue(listEp.EndpointId, out CachedListEndpointProbe? cached))
            {
                ProbeExecutionOutcome listOutcome = await SendProbeAsync(
                    client,
                    hostServices,
                    listEp,
                    SecurityPersonaKind.IntraTenantNonOwner,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId: null,
                    tenantRouteOverride: cfg.TenantAId,
                    parameterOverrides: null,
                    propertyOverrides: null,
                    cancellationToken: cancellationToken,
                    allowCacheSuccessfulOwnerBody: false,
                    skipAutoOwnerBaselineCache: true);

                if (listOutcome.WasSkipped || listOutcome.Response is null || listOutcome.Scope is null)
                {
                    cached = new CachedListEndpointProbe(listEp.EndpointId, false, string.Empty, []);
                }
                else
                {
                    probesExecuted++;
                    using (listOutcome.Response)
                    {
                        int st = (int)listOutcome.Response.StatusCode;
                        bool ok = st is >= 200 and < 300
                            && !TryDetectStructuredErrorEnvelope(listOutcome.ResponseBody, out _, _logger);
                        cached = new CachedListEndpointProbe(
                            listEp.EndpointId,
                            ok,
                            listOutcome.ResponseBody ?? string.Empty,
                            [.. listOutcome.Scope.ExecutedSqlStatements],
                            CreateRequestEchoContext(listOutcome));
                    }
                }

                listEndpointCache[listEp.EndpointId] = cached;
            }

            if (!cached.Succeeded2xx)
            {
                continue;
            }

            bool touchesTable = DidSelectTouchTableOrChainAllowingZeroRows(
                cached.ExecutedSqlStatements,
                victimRow.TableInfo,
                ownershipResolver);

            bool victimVisibleInList = touchesTable
                && ContainsVictimRowDisclosure(
                    cached.ResponseBody,
                    liveBeforeRow,
                    victimRow.PrimaryKeyColumn,
                    victimRow.PrimaryKeyValue,
                    attackerOwnDistinctiveValues,
                    out _,
                    cached.RequestEcho);

            if (victimVisibleInList)
            {
                return (true, listEp.EndpointId, false, null, probesExecuted);
            }

            // Step 4 Point 1: A list endpoint counts as positive privacy corroboration ONLY when it actually
            // returns rows of THIS table (e.g. Attacker B's own row appears in the answer). Unrelated endpoints
            // like GET /api/Metadata/readinglist-tags return tags, not ReadingList rows, so they never corroborate!
            bool listContainsAttackerOwnTableRow = attackerTableRows is { Count: > 0 }
                && attackerTableRows.Any(atkRow =>
                    ContainsVictimRowDisclosure(
                        cached.ResponseBody,
                        atkRow.Snapshot,
                        atkRow.PrimaryKeyColumn,
                        atkRow.PrimaryKeyValue,
                        emptyExclusion,
                        out _,
                        cached.RequestEcho));

            if (touchesTable && listContainsAttackerOwnTableRow)
            {
                excludedFromAnyRestrictedList = true;
                restrictedListEndpointId ??= listEp.EndpointId;
            }
        }

        return (false, null, excludedFromAnyRestrictedList, restrictedListEndpointId, probesExecuted);
    }

    private List<MApiSecurityEndpointNode> FindCandidateListEndpointsForTable(
        IReadOnlyList<MApiSecurityEndpointNode> nonPublicEndpoints,
        MApiSecurityEndpointNode targetEndpoint,
        TableUserOwnershipInfo tableInfo,
        RunTrackingState runState)
    {
        List<(MApiSecurityEndpointNode Endpoint, int Score)> scored = [];
        HashSet<string> tableTokens = StripGenericUserPrefixTokens(
            TokenizeAtomicIdentifier(SecurityEntityOwnershipResolver.NormalizeIdentifier(tableInfo.TableName)));
        string rawTableStem = NormalizeJoinedStem(tableInfo.TableName);
        string strippedTableStem = StripGenericUserPrefixStem(rawTableStem);

        foreach (MApiSecurityEndpointNode ep in nonPublicEndpoints)
        {
            if (string.Equals(ep.EndpointId, targetEndpoint.EndpointId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!IsReadOnlyHttpMethod(ep.Transport.HttpMethod))
            {
                continue;
            }

            // A normal list endpoint takes no route entity ID and no required query entity ID.
            bool hasRouteEntityParam = ep.Transport.Parameters.Any(static p =>
                (string.Equals(p.Source, "Route", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(p.Source, "Path", StringComparison.OrdinalIgnoreCase))
                && !DirectOwnershipNonEntityIdParameterNames.Contains(p.Name));
            if (hasRouteEntityParam)
            {
                continue;
            }

            bool hasRequiredQueryId = ep.Transport.Parameters.Any(static p =>
                string.Equals(p.Source, "Query", StringComparison.OrdinalIgnoreCase)
                && !p.IsOptional
                && IsEntityIdParameterName(p.Name)
                && !DirectOwnershipNonEntityIdParameterNames.Contains(p.Name));
            if (hasRequiredQueryId)
            {
                continue;
            }

            int score = 0;
            if (!string.IsNullOrWhiteSpace(targetEndpoint.Transport.ControllerTypeName)
                && string.Equals(ep.Transport.ControllerTypeName, targetEndpoint.Transport.ControllerTypeName, StringComparison.OrdinalIgnoreCase))
            {
                score += 60;
            }

            HashSet<string> epRouteTokens = TokenizeEndpointRouteAndController(ep);
            int overlap = tableTokens.Count(st =>
                epRouteTokens.Contains(st)
                || (st.Length >= 4 && epRouteTokens.Any(rt =>
                    rt.StartsWith(st, StringComparison.OrdinalIgnoreCase) || rt.EndsWith(st, StringComparison.OrdinalIgnoreCase))));
            if (overlap > 0 && tableTokens.Count > 0)
            {
                score += (int)Math.Round(60.0 * overlap / tableTokens.Count, MidpointRounding.AwayFromZero);
            }
            else if (epRouteTokens.Any(rt =>
                string.Equals(rt, rawTableStem, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(strippedTableStem)
                    && string.Equals(rt, strippedTableStem, StringComparison.OrdinalIgnoreCase))))
            {
                score += 60;
            }

            if (runState.ObservedSqlTablesByEndpoint.TryGetValue(ep.EndpointId, out HashSet<string>? obsTables)
                && obsTables.Any(t => string.Equals(SecurityEntityOwnershipResolver.NormalizeIdentifier(t), tableInfo.NormalizedTableName, StringComparison.OrdinalIgnoreCase)))
            {
                score += 50;
            }

            if (score >= 60)
            {
                scored.Add((ep, score));
            }
        }

        return scored
            .OrderByDescending(static s => s.Score)
            .ThenBy(static s => s.Endpoint.Transport.RouteTemplate.Length)
            .Select(static s => s.Endpoint)
            .ToList();
    }

    private async Task<(int ExecutedProbes, bool EmittedFinding, bool RowWasDeleted, bool RejectedByApp, PendingReadVisibilityFinding? PendingPostReadVisibility)>
        ExecuteDirectOwnershipWriteProbeAsync(
            HttpClient client,
            IServiceProvider hostServices,
            IReadOnlyList<MApiSecurityEndpointNode> nonPublicEndpoints,
            DirectOwnershipProbeTarget target,
            UserOwnedTargetRowSample victimRow,
            FlowEntityRowSnapshot liveBeforeRow,
            HashSet<string> distinctVictimTokens,
            HashSet<string> distinctAttackerTokens,
            string primaryAttackerUserId,
            HashSet<string> attackerOwnDistinctiveValues,
            Dictionary<string, List<UserOwnedTargetRowSample>> attackerRowsByTable,
            Dictionary<string, string> allLiveVictimPksByTable,
            Dictionary<string, CachedListEndpointProbe> listEndpointCache,
            HashSet<string> siblingRejectedTableRows,
            SecurityEntityOwnershipResolver ownershipResolver,
            ISecurityAuthAdapter authAdapter,
            SecurityAuditProfile effectiveProfile,
            EnterpriseSecurityAuditOptions cfg,
            RunTrackingState runState,
            List<MSecurityFinding> findings,
            CancellationToken cancellationToken)
    {
        BuildDirectOwnershipProbePayload(
            target,
            victimRow,
            liveBeforeRow,
            allLiveVictimPksByTable,
            runState,
            cfg,
            mutateForWrite: !target.IsDestructiveAction,
            out string? targetEntityId,
            out IReadOnlyDictionary<string, string>? parameterOverrides,
            out string? rawJsonBodyOverride);

        PreProbeOwnershipSnapshot preSnapshot = await ownershipResolver.CapturePreProbeSnapshotAsync(
            hostServices,
            cancellationToken);

        int executedWriteProbes = 0;
        Dictionary<string, string>? substitutedContainerIds = null;

        ProbeExecutionOutcome attackerOutcome = await SendProbeAsync(
            client,
            hostServices,
            target.Endpoint,
            SecurityPersonaKind.IntraTenantNonOwner,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: targetEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: parameterOverrides,
            propertyOverrides: null,
            cancellationToken: cancellationToken,
            rawJsonBodyOverride: rawJsonBodyOverride,
            allowCacheSuccessfulOwnerBody: false,
            skipAutoOwnerBaselineCache: true);

        if (attackerOutcome.WasSkipped || attackerOutcome.Response is null || attackerOutcome.Scope is null)
        {
            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                EndpointId: target.Endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: "DirectOwnershipAttackerProbeSkipped",
                Details: $"DirectOwnershipBola=True; Transport={target.Binding.Transport}; Parameter={target.Binding.ParameterName}; Table={victimRow.TableInfo.TableName}; TargetEntityId={victimRow.PrimaryKeyValue}"));
            return (0, false, false, false, null);
        }

        executedWriteProbes++;

        // Step 4b (Parent/Child Context Substitution IDOR):
        // If a body probe targeting a victim child entity (e.g. Bookmarks[].Id = victimBookmarkId) was blocked with
        // 400/403/404 and 0 DB writes while carrying sibling container/membership IDs (e.g. SeriesId = victimSeriesId),
        // retry ONCE substituting ONLY those sibling container IDs with Attacker B's own accessible container IDs while
        // keeping the target child ID pointing to Victim A's row!
        if (target.TargetValueKind == DirectOwnershipTargetValueKind.EntityPrimaryKey
            && target.Binding.Transport is DirectOwnershipParameterTransport.BodyProperty
                or DirectOwnershipParameterTransport.BodyNestedProperty
                or DirectOwnershipParameterTransport.BodyNestedObjectArray
            && !string.IsNullOrWhiteSpace(rawJsonBodyOverride)
            && attackerOutcome.Response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
            && attackerOutcome.Scope.ExecutedWriteSqlCommands.Count == 0
            && attackerRowsByTable.Count > 0)
        {
            Dictionary<string, string> attackerContainerPksByTable = new(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, List<UserOwnedTargetRowSample>> kv in attackerRowsByTable)
            {
                if (string.Equals(kv.Key, victimRow.TableInfo.NormalizedTableName, StringComparison.OrdinalIgnoreCase)
                    || kv.Value.Count == 0)
                {
                    continue;
                }

                attackerContainerPksByTable[kv.Key] = kv.Value[0].PrimaryKeyValue;
            }

            if (attackerContainerPksByTable.Count > 0
                && TryBuildAttackerContainerSubstitutedWriteBody(
                    target,
                    victimRow,
                    liveBeforeRow,
                    allLiveVictimPksByTable,
                    attackerContainerPksByTable,
                    runState,
                    cfg,
                    mutateForWrite: !target.IsDestructiveAction,
                    out string? substitutedJsonBody,
                    out Dictionary<string, string> appliedSubstitutions)
                && !string.IsNullOrWhiteSpace(substitutedJsonBody)
                && appliedSubstitutions.Count > 0)
            {
                PreProbeOwnershipSnapshot retryPreSnapshot = await ownershipResolver.CapturePreProbeSnapshotAsync(
                    hostServices,
                    cancellationToken);

                ProbeExecutionOutcome substitutedOutcome = await SendProbeAsync(
                    client,
                    hostServices,
                    target.Endpoint,
                    SecurityPersonaKind.IntraTenantNonOwner,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId: targetEntityId,
                    tenantRouteOverride: cfg.TenantAId,
                    parameterOverrides: parameterOverrides,
                    propertyOverrides: null,
                    cancellationToken: cancellationToken,
                    rawJsonBodyOverride: substitutedJsonBody,
                    allowCacheSuccessfulOwnerBody: false,
                    skipAutoOwnerBaselineCache: true);

                if (!substitutedOutcome.WasSkipped && substitutedOutcome.Response is not null && substitutedOutcome.Scope is not null)
                {
                    executedWriteProbes++;
                    attackerOutcome.Response.Dispose();
                    attackerOutcome = substitutedOutcome;
                    preSnapshot = retryPreSnapshot;
                    rawJsonBodyOverride = substitutedJsonBody;
                    substitutedContainerIds = appliedSubstitutions;
                }
            }
        }

        findings.AddRange(attackerOutcome.CapturedFindings);

        FlowEntityRowSnapshot liveAfterRow = await ownershipResolver.CaptureLiveRowSnapshotAsync(
            hostServices,
            victimRow.TableInfo,
            victimRow.PrimaryKeyValue,
            cancellationToken);

        WriteStatementsOwnershipSummary writeSummary = await ownershipResolver.ClassifyWriteStatementsForCallerAsync(
            hostServices,
            attackerOutcome.Scope.ExecutedSqlStatements,
            distinctAttackerTokens,
            preSnapshot,
            cancellationToken);

        using (attackerOutcome.Response)
        {
            HttpStatusCode statusCode = attackerOutcome.Response.StatusCode;
            int status = (int)statusCode;
            bool is2xx = status is >= 200 and < 300;
            bool isErrorEnvelope = is2xx && TryDetectStructuredErrorEnvelope(attackerOutcome.ResponseBody, out _, _logger);
            string responseMediaType = attackerOutcome.Response.Content.Headers.ContentType?.MediaType ?? string.Empty;

            EntityRowOwnerResolution preResolvedOwner = BuildPreResolvedModelOwner(target, victimRow);
            SameTenantGateDecision sameTenantGate = CrossTenantVerdictGate.EvaluateSameTenant(
                CrossTenantOperationKind.WriteOrDelete,
                ownerSnapshot: liveBeforeRow,
                endpointDeclaresAuthOrOwnershipScope: false,
                victimUserId: victimRow.OwnerUserId,
                attackerUserId: primaryAttackerUserId,
                victimTenantId: cfg.TenantAId,
                entityOwnershipResolver: ownershipResolver,
                targetEntityId: victimRow.PrimaryKeyValue,
                preResolvedModelOwner: preResolvedOwner);

            string dbObservation = ResolveDbObservationLabel(attackerOutcome.Scope, target.Endpoint);
            string containerSubSegment = substitutedContainerIds is { Count: > 0 }
                ? $"; ContainerSubstitution=[{string.Join(",", substitutedContainerIds.Select(static kv => $"{kv.Key}={kv.Value}"))}]"
                : string.Empty;
            string auditDetails =
                $"DirectOwnershipBola=True; Transport={target.Binding.Transport}; Parameter={target.Binding.ParameterName}; Table={victimRow.TableInfo.TableName}; TargetEntityId={victimRow.PrimaryKeyValue}; VictimUserId={victimRow.OwnerUserId}; AttackerUserId={primaryAttackerUserId}; Status={status}; AttributedWrites={writeSummary.TotalAttributedWriteStatements}; CallerOwnWrites={writeSummary.CallerOwnSelfServiceWrites}; NonSelfServiceWrites={writeSummary.NonSelfServiceWrites}; DbObservation={dbObservation}; ResolvedRoute={attackerOutcome.ResolvedRoute}; ProbeCorrelationId={attackerOutcome.ProbeCorrelationId}{containerSubSegment}";

            if (!sameTenantGate.HasOwnershipOrAuthProof)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: sameTenantGate.Reason,
                    Details: $"{auditDetails}; {sameTenantGate.GateEvidence}"));
                return (1, false, !liveAfterRow.Found, false, null);
            }

            bool rowDeleted = liveBeforeRow.Found && !liveAfterRow.Found;
            List<string> mutatedColumns = liveBeforeRow.Found && liveAfterRow.Found
                ? ComputeMutatedNonVolatileColumns(liveBeforeRow, liveAfterRow)
                : [];
            bool rowMutated = mutatedColumns.Count > 0;

            List<ClassifiedWriteStatementOwnership> victimSqlWrites = writeSummary.Statements
                .Where(s =>
                    s.Classification == WriteStatementOwnershipClassification.OtherUserOwnedRow &&
                    s.Statement.IsProbeAttributed &&
                    (!s.Statement.RowsAffected.HasValue || s.Statement.RowsAffected.Value > 0) &&
                    !string.IsNullOrWhiteSpace(s.ResolvedOwnerUserId) &&
                    distinctVictimTokens.Contains(s.ResolvedOwnerUserId))
                .ToList();

            bool hasDbVerifiedVictimMutation = rowDeleted
                || rowMutated
                || (is2xx && !isErrorEnvelope && victimSqlWrites.Count > 0);

            if (hasDbVerifiedVictimMutation)
            {
                string mutationKind = rowDeleted
                    ? "RowDeleted"
                    : rowMutated
                        ? $"RowMutated({string.Join(",", mutatedColumns.Take(6))})"
                        : $"CommittedOtherUserSqlWrite({string.Join(",", victimSqlWrites.Select(static s => $"{s.Statement.Operation}:{s.Statement.TableName}").Distinct(StringComparer.OrdinalIgnoreCase).Take(4))})";

                string headersSegment = !string.IsNullOrWhiteSpace(attackerOutcome.AppliedHeaders)
                    ? $"; AppliedHeaders={attackerOutcome.AppliedHeaders}"
                    : string.Empty;

                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC103,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API1:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-639",
                    EndpointId = target.Endpoint.EndpointId,
                    LocationType = target.Endpoint.Transport.ControllerTypeName,
                    LocationMember = target.Endpoint.Transport.ActionMethodName,
                    Message =
                        $"Direct-Ownership Intra-Tenant BOLA (Write/Delete) on '{target.Endpoint.EndpointId}': user '{primaryAttackerUserId}' mutated/deleted user-owned '{victimRow.TableInfo.TableName}' row '{victimRow.PrimaryKeyValue}' belonging to user '{victimRow.OwnerUserId}' via {target.Binding.Transport} parameter '{target.Binding.ParameterName}' ({mutationKind}, HTTP {status.ToString(CultureInfo.InvariantCulture)}).",
                    Evidence =
                        $"{auditDetails}; MutationProof={mutationKind}; {sameTenantGate.GateEvidence}{headersSegment}; ResponseExcerpt={FormatRedactedResponseExcerpt(attackerOutcome.ResponseBody)}",
                    IsRuntimeFinding = true
                });

                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "Fail",
                    StatusCode: status,
                    Reason: rowDeleted
                        ? "DirectOwnershipIntraTenantDeleteBolaConfirmed"
                        : "DirectOwnershipIntraTenantWriteBolaConfirmed",
                    Details: $"{auditDetails}; MutationProof={mutationKind}; {sameTenantGate.GateEvidence}"));

                return (1, true, rowDeleted, false, null);
            }

            if (writeSummary.AllWritesAreCallerOwnSelfService)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "CallerOwnRowSelfServiceWrite",
                    Details: $"{auditDetails}; {sameTenantGate.GateEvidence}"));
                return (1, false, false, false, null);
            }

            // Step 4 Point 2 + Step 4b: Read-only POST / Download / Query endpoints (e.g. POST /api/Download/bookmarks,
            // POST /api/Download/bulk-chapter-size, POST /api/Annotation/all) return 2xx with 0 DB writes while
            // reading victim's rows or binary files. Evaluate via the strict Read Oracle!
            if (is2xx
                && !isErrorEnvelope
                && string.Equals(target.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                && writeSummary.TotalAttributedWriteStatements == 0)
            {
                bool exclusiveCallerFilter = target.TargetValueKind == DirectOwnershipTargetValueKind.MembershipEntityPrimaryKey
                    ? ownershipResolver.HasExclusiveCallerMembershipFilter(
                        victimRow.TableInfo.TableName,
                        attackerOutcome.Scope.ExecutedSqlStatements,
                        primaryAttackerUserId,
                        distinctAttackerTokens)
                    : ownershipResolver.HasExclusiveCallerOwnerFilterWithoutOr(
                        victimRow.TableInfo.TableName,
                        attackerOutcome.Scope.ExecutedSqlStatements,
                        primaryAttackerUserId,
                        distinctAttackerTokens);

                bool hasSubstitutedContainerFilter = HasSubstitutedContainerSqlFilter(
                    victimRow.TableInfo,
                    attackerOutcome.Scope.ExecutedSqlStatements,
                    substitutedContainerIds);

                bool isBinaryDownload = IsBinaryOrFileMediaType(responseMediaType);
                bool isZipArchive = isBinaryDownload && IsZipResponse(responseMediaType, attackerOutcome.ResponseBytes);
                int zipEntryCount = isZipArchive ? CountZipArchiveEntries(attackerOutcome.ResponseBytes) : -1;
                bool isEmptyZipArchive = isZipArchive && zipEntryCount == 0;
                bool attackerHasBinaryBytes = isBinaryDownload && (attackerOutcome.ResponseBytes?.Length ?? 0) > 0;
                bool attackerHasNonEmptyPostBody = attackerHasBinaryBytes
                    || (!string.IsNullOrWhiteSpace(attackerOutcome.ResponseBody)
                        && (isBinaryDownload || ClassifyResponseDataState(attackerOutcome.ResponseBody) == ResponseDataState.NonEmptyData));

                // Step 4b: An empty ZIP archive (0 entries) where SQL filtered by caller OR by the substituted
                // attacker container ID (e.g. WHERE Id IN (...) AND SeriesId = @attackerSeriesId) proves container scoping -> Pass!
                if (isEmptyZipArchive && (exclusiveCallerFilter || hasSubstitutedContainerFilter))
                {
                    runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC103,
                        Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                        EndpointId: target.Endpoint.EndpointId,
                        Outcome: "Pass",
                        StatusCode: status,
                        Reason: hasSubstitutedContainerFilter
                            ? "IntraTenantOwnerPostReadContainerScoped"
                            : "CallerOwnDataOnly",
                        Details: $"{auditDetails}; PostRead=True; EmptyZipEntries=0; ExclusiveCallerFilter={exclusiveCallerFilter}; ContainerScopedSql={hasSubstitutedContainerFilter}; {sameTenantGate.GateEvidence}"));
                    return (executedWriteProbes, false, false, true, null);
                }

                // Step 4b (jxx7 patched): Empty/zero POST-read response (e.g. "0" / []) with exclusive caller SQL filter
                // on a read-like POST endpoint -> verify Owner gets non-empty data with 0 writes and record Pass!
                if (!attackerHasNonEmptyPostBody
                    && !isBinaryDownload
                    && exclusiveCallerFilter
                    && IsNonVoidReadLikePostEndpoint(target.Endpoint))
                {
                    ProbeExecutionOutcome ownerEmptyCheckOutcome = await SendProbeAsync(
                        client,
                        hostServices,
                        target.Endpoint,
                        SecurityPersonaKind.AuthorizedOwner,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        targetEntityId: targetEntityId,
                        tenantRouteOverride: cfg.TenantAId,
                        parameterOverrides: parameterOverrides,
                        propertyOverrides: null,
                        cancellationToken: cancellationToken,
                        rawJsonBodyOverride: rawJsonBodyOverride,
                        allowCacheSuccessfulOwnerBody: false,
                        skipAutoOwnerBaselineCache: true);

                    int totalEmptyCheckProbes = executedWriteProbes;
                    if (!ownerEmptyCheckOutcome.WasSkipped && ownerEmptyCheckOutcome.Response is not null)
                    {
                        totalEmptyCheckProbes++;
                        using (ownerEmptyCheckOutcome.Response)
                        {
                            int ownerSt = (int)ownerEmptyCheckOutcome.Response.StatusCode;
                            bool ownerNonEmpty = ownerSt is >= 200 and < 300
                                && !TryDetectStructuredErrorEnvelope(ownerEmptyCheckOutcome.ResponseBody, out _, _logger)
                                && ClassifyResponseDataState(ownerEmptyCheckOutcome.ResponseBody) == ResponseDataState.NonEmptyData;
                            if (ownerNonEmpty)
                            {
                                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC103,
                                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                                    EndpointId: target.Endpoint.EndpointId,
                                    Outcome: "Pass",
                                    StatusCode: status,
                                    Reason: "IntraTenantOwnerPostReadEmptyForAttacker",
                                    Details: $"{auditDetails}; PostRead=True; OwnerStatus={ownerSt}; ExclusiveCallerFilter=True; {sameTenantGate.GateEvidence}",
                                    OwnerStatusCode: ownerSt,
                                    OwnerDataState: nameof(ResponseDataState.NonEmptyData)));
                                return (totalEmptyCheckProbes, false, false, true, null);
                            }
                        }
                    }
                }

                if (attackerHasNonEmptyPostBody)
                {
                    string disclosureProof = string.Empty;
                    bool victimDataDisclosed = (isBinaryDownload && !isEmptyZipArchive)
                        || (!isBinaryDownload
                            && !IsMetadataOrAggregateOnlyResponse(attackerOutcome.ResponseBody)
                            && ContainsVictimRowDisclosure(
                                attackerOutcome.ResponseBody,
                                liveBeforeRow,
                                victimRow.PrimaryKeyColumn,
                                victimRow.PrimaryKeyValue,
                                attackerOwnDistinctiveValues,
                                out disclosureProof,
                                CreateRequestEchoContext(attackerOutcome)));

                    if (isBinaryDownload && !isEmptyZipArchive)
                    {
                        disclosureProof = isZipArchive
                            ? $"BinaryZipDownload(Entries={zipEntryCount},Bytes={attackerOutcome.ResponseBytes?.Length ?? attackerOutcome.ResponseBody?.Length ?? 0})"
                            : $"BinaryFileDownload({responseMediaType},Bytes={attackerOutcome.ResponseBytes?.Length ?? attackerOutcome.ResponseBody?.Length ?? 0})";
                    }

                    bool sqlTouchedChain = DidSelectTouchOwnershipChain(
                        attackerOutcome.Scope.ExecutedSqlStatements,
                        victimRow.TableInfo,
                        ownershipResolver,
                        out _,
                        out _);

                    bool unfilteredSubstitutedEmptyZipFetch = isEmptyZipArchive
                        && substitutedContainerIds is { Count: > 0 }
                        && sqlTouchedChain
                        && !exclusiveCallerFilter
                        && !hasSubstitutedContainerFilter;

                    if ((exclusiveCallerFilter || hasSubstitutedContainerFilter) && !victimDataDisclosed)
                    {
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC103,
                            Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                            EndpointId: target.Endpoint.EndpointId,
                            Outcome: "Pass",
                            StatusCode: status,
                            Reason: hasSubstitutedContainerFilter
                                ? "IntraTenantOwnerPostReadContainerScoped"
                                : "CallerOwnDataOnly",
                            Details: $"{auditDetails}; PostRead=True; ExclusiveCallerOwnerFilter={exclusiveCallerFilter}; ContainerScopedSql={hasSubstitutedContainerFilter}; {sameTenantGate.GateEvidence}"));
                        return (executedWriteProbes, false, false, hasSubstitutedContainerFilter, null);
                    }

                    // A non-binary POST with 0 DB writes and 0 victim row values in the response (e.g. write/delete
                    // action returning plain confirmation string "Updated") MUST NOT become a POST-read finding unless
                    // the response is structured data/number (not a plain confirmation string) AND the endpoint is
                    // read-like (or has no declared return type metadata).
                    bool isPlainStringPostResponse = !isBinaryDownload && IsPlainStringJsonOrTextResponse(attackerOutcome.ResponseBody);
                    bool eligibleUnfilteredPostReadMatch = !isEmptyZipArchive
                        && sqlTouchedChain
                        && !exclusiveCallerFilter
                        && !hasSubstitutedContainerFilter
                        && !isPlainStringPostResponse
                        && (isBinaryDownload
                            || IsNonVoidReadLikePostEndpoint(target.Endpoint)
                            || string.IsNullOrWhiteSpace(target.Endpoint.Transport.ResponseTypeName));

                    if (victimDataDisclosed || unfilteredSubstitutedEmptyZipFetch || eligibleUnfilteredPostReadMatch)
                    {
                        // Safe to verify Owner A baseline since Attacker B's POST executed 0 DB writes.
                        // If container IDs were substituted for Attacker B, build Owner A's payload using Victim A's
                        // live accessible membership containers so stale container FKs on legacy rows never cause 404.
                        string? ownerJsonOverride = substitutedContainerIds is { Count: > 0 }
                            ? BuildHydratedWriteJsonBody(
                                target,
                                victimRow.TableInfo,
                                liveBeforeRow,
                                allLiveVictimPksByTable,
                                idPropertyName: target.Binding.Transport is DirectOwnershipParameterTransport.BodyProperty or DirectOwnershipParameterTransport.BodyArrayProperty
                                    ? target.Binding.ParameterName
                                    : null,
                                victimPkValue: victimRow.PrimaryKeyValue,
                                idScalarType: target.Binding.ScalarClrType,
                                idIsArray: target.Binding.Transport == DirectOwnershipParameterTransport.BodyArrayProperty,
                                mutateForWrite: false,
                                runState: runState,
                                cfg: cfg,
                                nestedBinding: target.Binding.Transport is DirectOwnershipParameterTransport.BodyNestedProperty or DirectOwnershipParameterTransport.BodyNestedObjectArray
                                    ? target.Binding
                                    : null,
                                containerPkOverridesByTable: allLiveVictimPksByTable)
                            : rawJsonBodyOverride;

                        ProbeExecutionOutcome ownerPostOutcome = await SendProbeAsync(
                            client,
                            hostServices,
                            target.Endpoint,
                            SecurityPersonaKind.AuthorizedOwner,
                            authAdapter,
                            effectiveProfile,
                            cfg,
                            runState,
                            targetEntityId: targetEntityId,
                            tenantRouteOverride: cfg.TenantAId,
                            parameterOverrides: parameterOverrides,
                            propertyOverrides: null,
                            cancellationToken: cancellationToken,
                            rawJsonBodyOverride: ownerJsonOverride,
                            allowCacheSuccessfulOwnerBody: false,
                            skipAutoOwnerBaselineCache: true);

                        int totalProbes = executedWriteProbes;
                        int ownerStatus = 0;
                        string? ownerPostBody = null;
                        int ownerPostByteLength = 0;
                        if (!ownerPostOutcome.WasSkipped && ownerPostOutcome.Response is not null)
                        {
                            totalProbes++;
                            using (ownerPostOutcome.Response)
                            {
                                ownerStatus = (int)ownerPostOutcome.Response.StatusCode;
                                ownerPostBody = ownerPostOutcome.ResponseBody;
                                ownerPostByteLength = ownerPostOutcome.ResponseBytes?.Length ?? 0;
                            }
                        }

                        bool ownerOk = ownerStatus is >= 200 and < 300
                            && (ownerPostByteLength > 0 || !string.IsNullOrWhiteSpace(ownerPostBody))
                            && (isBinaryDownload || !TryDetectStructuredErrorEnvelope(ownerPostBody, out _, _logger));

                        bool matchesOwnerPost = ownerOk
                            && (AreNonEmptyJsonResponsesSubstantivelyEqual(ownerPostBody, attackerOutcome.ResponseBody)
                                || (isBinaryDownload && !isEmptyZipArchive && (attackerOutcome.ResponseBytes?.Length ?? attackerOutcome.ResponseBody?.Length ?? 0) >= 16)
                                || unfilteredSubstitutedEmptyZipFetch);

                        if (ownerOk && (victimDataDisclosed || matchesOwnerPost))
                        {
                            SameTenantGateDecision readGate = CrossTenantVerdictGate.EvaluateSameTenant(
                                CrossTenantOperationKind.Read,
                                ownerSnapshot: liveBeforeRow,
                                endpointDeclaresAuthOrOwnershipScope: false,
                                victimUserId: victimRow.OwnerUserId,
                                attackerUserId: primaryAttackerUserId,
                                victimTenantId: cfg.TenantAId,
                                entityOwnershipResolver: ownershipResolver,
                                attackerSqlStatements: attackerOutcome.Scope.ExecutedSqlStatements,
                                targetEntityId: victimRow.PrimaryKeyValue,
                                preResolvedModelOwner: preResolvedOwner);

                            if (!readGate.HasOwnershipOrAuthProof)
                            {
                                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC103,
                                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                                    EndpointId: target.Endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: status,
                                    Reason: readGate.Reason,
                                    Details: $"{auditDetails}; PostRead=True; OwnerStatus={ownerStatus}; {readGate.GateEvidence}",
                                    OwnerStatusCode: ownerStatus));
                                return (totalProbes, false, false, false, null);
                            }

                            (bool visibleInList, string? publicListEp, bool excludedFromList, string? restrictedListEp, int listProbes) =
                                await EvaluateAttackerListEndpointsForRowAsync(
                                    client,
                                    hostServices,
                                    nonPublicEndpoints,
                                    target.Endpoint,
                                    victimRow,
                                    liveBeforeRow,
                                    attackerOwnDistinctiveValues,
                                    attackerRowsByTable,
                                    listEndpointCache,
                                    ownershipResolver,
                                    authAdapter,
                                    effectiveProfile,
                                    cfg,
                                    runState,
                                    cancellationToken);
                            totalProbes += listProbes;

                            if (visibleInList)
                            {
                                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC103,
                                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                                    EndpointId: target.Endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: status,
                                    Reason: "RowVisibleInAttackerListEndpoint",
                                    Details: $"{auditDetails}; PostRead=True; PublicListEndpoint={publicListEp}; {readGate.GateEvidence}",
                                    OwnerStatusCode: ownerStatus));
                                return (totalProbes, false, false, false, null);
                            }

                            string rowKey = $"{victimRow.TableInfo.NormalizedTableName}:{victimRow.PrimaryKeyValue}";
                            bool rejectedOnSibling = siblingRejectedTableRows.Contains(rowKey);
                            List<string> truthyBoolCols = GetTruthyEfBooleanColumns(liveBeforeRow, victimRow.TableInfo);
                            bool isSingleBoolPostRead = !isBinaryDownload && IsSingleBooleanResponse(attackerOutcome.ResponseBody);
                            bool requiresVisConfirm = truthyBoolCols.Count > 0 && !excludedFromList && !rejectedOnSibling;
                            MSecuritySeverity postReadSeverity = (requiresVisConfirm || isSingleBoolPostRead)
                                ? MSecuritySeverity.Medium
                                : victimDataDisclosed
                                    ? MSecuritySeverity.Critical
                                    : MSecuritySeverity.High;
                            string proofLabel = !string.IsNullOrWhiteSpace(disclosureProof)
                                ? disclosureProof
                                : unfilteredSubstitutedEmptyZipFetch
                                    ? $"UnfilteredVictimRowFetchedInPostDownload(ContainerContextSubstituted=[{string.Join(",", (substitutedContainerIds ?? []).Select(static kv => $"{kv.Key}={kv.Value}"))}])"
                                    : "UnfilteredSqlSelectMatchingOwnerResponse";
                            string privacySegment = excludedFromList
                                ? $"; PrivacyCorroboration=ExcludedFromAttackerList({restrictedListEp})"
                                : rejectedOnSibling
                                    ? "; PrivacyCorroboration=RejectedOnSiblingEndpoint"
                                    : requiresVisConfirm
                                        ? $"; VisibilityToConfirm=TruthyBoolFlagWithoutPrivacyCorroboration({string.Join(",", truthyBoolCols)})"
                                        : string.Empty;
                            string substitutionSegment = substitutedContainerIds is { Count: > 0 }
                                ? $"; AttackerContainerContextSubstituted=[{string.Join(",", substitutedContainerIds.Select(static kv => $"{kv.Key}={kv.Value}"))}]"
                                : string.Empty;
                            string headersSegment = !string.IsNullOrWhiteSpace(attackerOutcome.AppliedHeaders)
                                ? $"; AppliedHeaders={attackerOutcome.AppliedHeaders}"
                                : string.Empty;

                            MSecurityFinding postReadFinding = new()
                            {
                                RuleId = MSecurityRuleIds.MSEC103,
                                Severity = postReadSeverity,
                                OwaspApiCategory = "API1:2023",
                                OwaspTop10Category = "A01:2025",
                                CweId = "CWE-639",
                                EndpointId = target.Endpoint.EndpointId,
                                LocationType = target.Endpoint.Transport.ControllerTypeName,
                                LocationMember = target.Endpoint.Transport.ActionMethodName,
                                Message =
                                    $"Direct-Ownership Intra-Tenant BOLA (POST Read/Download) on '{target.Endpoint.EndpointId}': user '{primaryAttackerUserId}' read/downloaded user-owned '{victimRow.TableInfo.TableName}' row '{victimRow.PrimaryKeyValue}' belonging to user '{victimRow.OwnerUserId}' via {target.Binding.Transport} parameter '{target.Binding.ParameterName}' (HTTP {status.ToString(CultureInfo.InvariantCulture)}).",
                                Evidence =
                                    $"{auditDetails}; PostRead=True; OwnerStatus={ownerStatus}; DisclosureProof={proofLabel}{privacySegment}{substitutionSegment}; {readGate.GateEvidence}{headersSegment}; ResponseExcerpt={FormatRedactedResponseExcerpt(attackerOutcome.ResponseBody)}",
                                IsRuntimeFinding = true
                            };
                            findings.Add(postReadFinding);

                            SecurityOracleVerificationRecord postReadOracle = new(
                                RuleId: MSecurityRuleIds.MSEC103,
                                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                                EndpointId: target.Endpoint.EndpointId,
                                Outcome: requiresVisConfirm ? "NotEvaluated" : "Fail",
                                StatusCode: status,
                                Reason: requiresVisConfirm
                                    ? "OwnershipVisibilityToConfirm"
                                    : unfilteredSubstitutedEmptyZipFetch
                                        ? "DirectOwnershipIntraTenantPostReadUnfilteredSqlFetch"
                                        : "DirectOwnershipIntraTenantPostReadBolaConfirmed",
                                Details: $"{auditDetails}; PostRead=True; OwnerStatus={ownerStatus}; DisclosureProof={proofLabel}{privacySegment}{substitutionSegment}; {readGate.GateEvidence}",
                                OwnerStatusCode: ownerStatus);
                            runState.OracleVerifications.Add(postReadOracle);

                            PendingReadVisibilityFinding? pendingVis = requiresVisConfirm
                                ? new PendingReadVisibilityFinding(postReadFinding, postReadOracle, victimRow.TableInfo.NormalizedTableName, victimRow.PrimaryKeyValue, victimDataDisclosed)
                                : null;
                            return (totalProbes, !requiresVisConfirm, false, false, pendingVis);
                        }
                    }
                }
            }

            if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "IntraTenantOwnerWriteRejected",
                    Details: $"{auditDetails}; {sameTenantGate.GateEvidence}"));
                return (executedWriteProbes, false, false, true, null);
            }

            if (statusCode == HttpStatusCode.NotFound &&
                attackerOutcome.Scope.ExecutedSqlStatements.Any(static s => s.IsProbeAttributed))
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                    EndpointId: target.Endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "IntraTenantOwnerWriteNotFoundAfterDbLookup",
                    Details: $"{auditDetails}; {sameTenantGate.GateEvidence}"));
                return (executedWriteProbes, false, false, true, null);
            }

            string nonMutationReason = status is >= 500
                ? "AttackerServerError"
                : status is 400 or 422
                    ? "AttackerValidationRejected"
                    : "NoVictimRowMutationObserved";

            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                EndpointId: target.Endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: status,
                Reason: nonMutationReason,
                Details: $"{auditDetails}; {sameTenantGate.GateEvidence}"));

            return (executedWriteProbes, false, false, false, null);
        }
    }

    private bool SharesDistinctiveValuesWithOwnerResponse(
        string? ownerBody,
        string? attackerRetryBody,
        HashSet<string> attackerOwnDistinctiveValues)
    {
        if (string.IsNullOrWhiteSpace(ownerBody) || string.IsNullOrWhiteSpace(attackerRetryBody))
        {
            return false;
        }

        try
        {
            HashSet<string> ownerStrings = new(StringComparer.Ordinal);
            HashSet<string> ownerIds = new(StringComparer.Ordinal);
            using (JsonDocument ownerDoc = JsonDocument.Parse(ownerBody))
            {
                CollectDistinctiveJsonTokens(ownerDoc.RootElement, ownerStrings, ownerIds);
            }

            if (ownerStrings.Count == 0 && ownerIds.Count == 0)
            {
                return false;
            }

            HashSet<string> retryStrings = new(StringComparer.Ordinal);
            HashSet<string> retryIds = new(StringComparer.Ordinal);
            using (JsonDocument retryDoc = JsonDocument.Parse(attackerRetryBody))
            {
                CollectDistinctiveJsonTokens(retryDoc.RootElement, retryStrings, retryIds);
            }

            foreach (string s in ownerStrings)
            {
                if (!attackerOwnDistinctiveValues.Contains(s) && retryStrings.Contains(s))
                {
                    return true;
                }
            }

            return ownerIds.Count > 0 && ownerIds.Any(id => retryIds.Contains(id));
        }
        catch (JsonException ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Could not parse JSON while comparing owner and opt-in sharing retry responses: {Message}",
                ex.Message);
            return false;
        }
    }

    private static void CollectDistinctiveJsonTokens(
        JsonElement element,
        HashSet<string> stringTokens,
        HashSet<string> idTokens)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    if (prop.Name.Equals("id", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
                    {
                        if (prop.Value.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                        {
                            string raw = prop.Value.ValueKind == JsonValueKind.String
                                ? prop.Value.GetString()?.Trim() ?? string.Empty
                                : prop.Value.GetRawText().Trim();
                            if (!string.IsNullOrWhiteSpace(raw) && raw != "0")
                            {
                                idTokens.Add($"{prop.Name.ToLowerInvariant()}={raw}");
                            }
                        }
                    }
                    else
                    {
                        CollectDistinctiveJsonTokens(prop.Value, stringTokens, idTokens);
                    }
                }

                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CollectDistinctiveJsonTokens(item, stringTokens, idTokens);
                }

                break;

            case JsonValueKind.String:
                string? val = element.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val) && val.Length >= 4)
                {
                    stringTokens.Add(val);
                }

                break;
        }
    }

    private static bool IsBinaryOrFileMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return false;
        }

        return mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/zip", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/epub+zip", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/x-cbz", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsZipResponse(string? mediaType, byte[]? responseBytes)
    {
        if (!string.IsNullOrWhiteSpace(mediaType)
            && (mediaType.Equals("application/zip", StringComparison.OrdinalIgnoreCase)
                || mediaType.Equals("application/epub+zip", StringComparison.OrdinalIgnoreCase)
                || mediaType.Equals("application/x-cbz", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return responseBytes is { Length: >= 4 }
            && responseBytes[0] == (byte)'P'
            && responseBytes[1] == (byte)'K';
    }

    private int CountZipArchiveEntries(byte[]? responseBytes)
    {
        if (responseBytes is null || responseBytes.Length < 22)
        {
            return 0;
        }

        try
        {
            using MemoryStream ms = new(responseBytes, writable: false);
            using ZipArchive archive = new(ms, ZipArchiveMode.Read, leaveOpen: false);
            return archive.Entries.Count;
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Could not parse ZIP archive response ({Bytes} bytes): {Message}",
                responseBytes.Length,
                ex.Message);
            return -1;
        }
    }

    private static bool HasSubstitutedContainerSqlFilter(
        TableUserOwnershipInfo victimTable,
        IReadOnlyList<SqlStatementEvidenceRecord> sqlStatements,
        Dictionary<string, string>? substitutedContainerIds)
    {
        if (substitutedContainerIds is null || substitutedContainerIds.Count == 0 || sqlStatements.Count == 0)
        {
            return false;
        }

        foreach (SqlStatementEvidenceRecord stmt in sqlStatements)
        {
            if (!stmt.IsProbeAttributed || !string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool touchesVictimTable =
                string.Equals(SecurityEntityOwnershipResolver.NormalizeIdentifier(stmt.TableName), victimTable.NormalizedTableName, StringComparison.OrdinalIgnoreCase)
                || stmt.TablesReferenced.Any(t =>
                    string.Equals(SecurityEntityOwnershipResolver.NormalizeIdentifier(t), victimTable.NormalizedTableName, StringComparison.OrdinalIgnoreCase));
            if (!touchesVictimTable)
            {
                continue;
            }

            foreach (KeyValuePair<string, string> sub in substitutedContainerIds)
            {
                string normSubCol = SecurityEntityOwnershipResolver.NormalizeIdentifier(sub.Key);
                string subVal = sub.Value;
                if (string.IsNullOrWhiteSpace(normSubCol) || string.IsNullOrWhiteSpace(subVal))
                {
                    continue;
                }

                bool matchedPredicate = stmt.WherePredicates.Any(p =>
                    !p.IsEmptyOrNull
                    && string.Equals(SecurityEntityOwnershipResolver.NormalizeIdentifier(p.ColumnName), normSubCol, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.Value?.Trim(), subVal, StringComparison.OrdinalIgnoreCase));

                if (matchedPredicate)
                {
                    return true;
                }

                // Fallback when EF parameter binding is captured in WhereParameterValues + CommandText WHERE clause.
                if (!string.IsNullOrWhiteSpace(stmt.CommandText)
                    && stmt.WhereParameterValues is not null
                    && stmt.WhereParameterValues.Any(v => string.Equals(v.Trim(), subVal, StringComparison.OrdinalIgnoreCase)))
                {
                    int whereIdx = stmt.CommandText.IndexOf("WHERE", StringComparison.OrdinalIgnoreCase);
                    if (whereIdx >= 0 && stmt.CommandText[whereIdx..].Contains(sub.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool IsNonVoidReadLikePostEndpoint(MApiSecurityEndpointNode endpoint)
    {
        if (IsDestructiveDirectOwnershipEndpoint(endpoint))
        {
            return false;
        }

        string responseType = endpoint.Transport.ResponseTypeName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(responseType))
        {
            return false;
        }

        if (responseType.Equals("System.Void", StringComparison.OrdinalIgnoreCase)
            || responseType.Equals("Microsoft.AspNetCore.Mvc.IActionResult", StringComparison.OrdinalIgnoreCase)
            || responseType.Equals("Microsoft.AspNetCore.Mvc.ActionResult", StringComparison.OrdinalIgnoreCase)
            || responseType.Equals("System.Boolean", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return responseType.Contains("Int64", StringComparison.OrdinalIgnoreCase)
            || responseType.Contains("Int32", StringComparison.OrdinalIgnoreCase)
            || responseType.Contains("Decimal", StringComparison.OrdinalIgnoreCase)
            || responseType.Contains("Double", StringComparison.OrdinalIgnoreCase)
            || responseType.Contains("Dictionary", StringComparison.OrdinalIgnoreCase)
            || responseType.Contains("IEnumerable", StringComparison.OrdinalIgnoreCase)
            || responseType.Contains("IList", StringComparison.OrdinalIgnoreCase)
            || responseType.Contains("List`", StringComparison.OrdinalIgnoreCase)
            || responseType.Contains("PagedList", StringComparison.OrdinalIgnoreCase)
            || responseType.Contains("Dto", StringComparison.OrdinalIgnoreCase);
    }

    private bool TryBuildAttackerContainerSubstitutedWriteBody(
        DirectOwnershipProbeTarget target,
        UserOwnedTargetRowSample victimRow,
        FlowEntityRowSnapshot liveBeforeRow,
        Dictionary<string, string> allLiveVictimPksByTable,
        Dictionary<string, string> attackerContainerPksByTable,
        RunTrackingState runState,
        EnterpriseSecurityAuditOptions cfg,
        bool mutateForWrite,
        out string? substitutedJsonBody,
        out Dictionary<string, string> appliedSubstitutions)
    {
        appliedSubstitutions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        substitutedJsonBody = BuildHydratedWriteJsonBody(
            target,
            victimRow.TableInfo,
            liveBeforeRow,
            allLiveVictimPksByTable,
            idPropertyName: target.Binding.Transport is DirectOwnershipParameterTransport.BodyProperty or DirectOwnershipParameterTransport.BodyArrayProperty
                ? target.Binding.ParameterName
                : null,
            victimPkValue: victimRow.PrimaryKeyValue,
            idScalarType: target.Binding.ScalarClrType,
            idIsArray: target.Binding.Transport == DirectOwnershipParameterTransport.BodyArrayProperty,
            mutateForWrite: mutateForWrite,
            runState: runState,
            cfg: cfg,
            nestedBinding: target.Binding.Transport is DirectOwnershipParameterTransport.BodyNestedProperty or DirectOwnershipParameterTransport.BodyNestedObjectArray
                ? target.Binding
                : null,
            containerPkOverridesByTable: attackerContainerPksByTable,
            appliedContainerSubstitutions: appliedSubstitutions);

        return appliedSubstitutions.Count > 0 && !string.IsNullOrWhiteSpace(substitutedJsonBody);
    }

    private static string ExtractEntityStemFromDtoClrType(Type dtoClrType)
    {
        string raw = dtoClrType.Name;
        int tick = raw.IndexOf('`');
        if (tick > 0)
        {
            raw = raw[..tick];
        }

        string[] suffixes = ["ViewModel", "Response", "Request", "Summary", "Detail", "Model", "Input", "Dto"];
        foreach (string suffix in suffixes)
        {
            if (raw.Length > suffix.Length + 2 && raw.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                raw = raw[..^suffix.Length];
                break;
            }
        }

        return NormalizeJoinedStem(raw);
    }

    private async Task<(HashSet<string> VictimTokens, HashSet<string> AttackerTokens, string? PrimaryVictimUserId, string? PrimaryAttackerUserId)>
        ResolveDistinctVictimAndAttackerTokensAsync(
            HttpClient client,
            IServiceProvider hostServices,
            MApiSecurityEndpointNode anchorEndpoint,
            ISecurityAuthAdapter authAdapter,
            EnterpriseSecurityAuditOptions cfg,
            RunTrackingState runState,
            SecurityEntityOwnershipResolver ownershipResolver,
            CancellationToken cancellationToken)
    {
        SecurityAuthEnvelope? ownerEnvelope = runState.ActiveOwnerEnvelope;
        if (ownerEnvelope is null || !ownerEnvelope.IsSupported)
        {
            (string ownerTenant, string? ownerHeaderTenant, string ownerUserId) = ResolvePersonaCoordinates(SecurityPersonaKind.AuthorizedOwner, cfg);
            ownerEnvelope = await authAdapter.AuthenticateAsync(
                new SecurityPersonaAuthRequest
                {
                    Persona = SecurityPersonaDescriptor.AuthorizedOwner,
                    Endpoint = anchorEndpoint,
                    HostServices = hostServices,
                    TenantId = ownerTenant,
                    HeaderTenantId = ownerHeaderTenant,
                    UserId = ownerUserId,
                    HttpClient = client,
                    RequiredRoles = [],
                    RequiredPermissions = []
                },
                cancellationToken);
        }

        (string intraTenant, string? intraHeaderTenant, string intraUserId) = ResolvePersonaCoordinates(SecurityPersonaKind.IntraTenantNonOwner, cfg);
        SecurityAuthEnvelope attackerEnvelope = await authAdapter.AuthenticateAsync(
            new SecurityPersonaAuthRequest
            {
                Persona = SecurityPersonaDescriptor.IntraTenantNonOwner,
                Endpoint = anchorEndpoint,
                HostServices = hostServices,
                TenantId = intraTenant,
                HeaderTenantId = intraHeaderTenant,
                UserId = intraUserId,
                HttpClient = client,
                RequiredRoles = [],
                RequiredPermissions = []
            },
            cancellationToken);

        if (ownerEnvelope is null || !ownerEnvelope.IsSupported || !attackerEnvelope.IsSupported)
        {
            return ([], [], null, null);
        }

        HashSet<string> rawVictimHints = ExtractDirectOwnershipIdentityHints(ownerEnvelope);
        HashSet<string> rawAttackerHints = ExtractDirectOwnershipIdentityHints(attackerEnvelope);

        IReadOnlySet<string> resolvedVictim = await ownershipResolver.ResolveUserPrimaryKeyTokensAsync(
            hostServices,
            rawVictimHints,
            cancellationToken);
        IReadOnlySet<string> resolvedAttacker = await ownershipResolver.ResolveUserPrimaryKeyTokensAsync(
            hostServices,
            rawAttackerHints,
            cancellationToken);

        HashSet<string> distinctVictim = new(resolvedVictim, StringComparer.OrdinalIgnoreCase);
        HashSet<string> distinctAttacker = new(resolvedAttacker, StringComparer.OrdinalIgnoreCase);
        distinctVictim.ExceptWith(resolvedAttacker);
        distinctAttacker.ExceptWith(resolvedVictim);

        string? primaryVictim = FirstNumericOrGuidToken(distinctVictim)
            ?? (string.IsNullOrWhiteSpace(ownerEnvelope.SubjectUserId) ? null : ownerEnvelope.SubjectUserId.Trim())
            ?? distinctVictim.FirstOrDefault();

        string? primaryAttacker = FirstNumericOrGuidToken(distinctAttacker)
            ?? (string.IsNullOrWhiteSpace(attackerEnvelope.SubjectUserId) ? null : attackerEnvelope.SubjectUserId.Trim())
            ?? distinctAttacker.FirstOrDefault();

        return (distinctVictim, distinctAttacker, primaryVictim, primaryAttacker);
    }

    private HashSet<string> ExtractDirectOwnershipIdentityHints(SecurityAuthEnvelope envelope)
    {
        HashSet<string> hints = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(envelope.SubjectUserId))
        {
            hints.Add(envelope.SubjectUserId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(envelope.BearerToken))
        {
            ExtractJwtIdentityHints(envelope.BearerToken, hints);
        }

        foreach (KeyValuePair<string, string> header in envelope.Headers)
        {
            if (string.IsNullOrWhiteSpace(header.Value))
            {
                continue;
            }

            if (string.Equals(header.Key, "X-User-Id", StringComparison.OrdinalIgnoreCase)
                || string.Equals(header.Key, "X-Debug-User-Id", StringComparison.OrdinalIgnoreCase)
                || string.Equals(header.Key, "X-Subject-Id", StringComparison.OrdinalIgnoreCase))
            {
                hints.Add(header.Value.Trim());
            }
            else if (string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase)
                     && header.Value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                ExtractJwtIdentityHints(header.Value[7..].Trim(), hints);
            }
        }

        return hints;
    }

    private void ExtractJwtIdentityHints(string bearerToken, HashSet<string> hints)
    {
        string[] parts = bearerToken.Split('.');
        if (parts.Length < 2)
        {
            return;
        }

        try
        {
            string payloadSegment = parts[1].Replace('-', '+').Replace('_', '/');
            int padding = (4 - (payloadSegment.Length % 4)) % 4;
            if (padding > 0)
            {
                payloadSegment = payloadSegment + new string('=', padding);
            }

            byte[] bytes = Convert.FromBase64String(payloadSegment);
            using JsonDocument doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (!IsJwtIdentityClaimKey(prop.Name))
                {
                    continue;
                }

                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    string? val = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        hints.Add(val.Trim());
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Number)
                {
                    hints.Add(prop.Value.GetRawText().Trim());
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Could not decode JWT claims for direct-ownership identity hints: {Message}",
                ex.Message);
        }
    }

    private static bool IsJwtIdentityClaimKey(string key)
        => string.Equals(key, "sub", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "nameid", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "uid", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "user_id", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "userId", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "unique_name", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "email", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress", StringComparison.OrdinalIgnoreCase);

    private static string? FirstNumericOrGuidToken(IEnumerable<string> tokens)
    {
        foreach (string token in tokens)
        {
            if (long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                || Guid.TryParse(token, out _))
            {
                return token;
            }
        }

        return null;
    }

    private List<DirectOwnershipProbeTarget> BuildDirectOwnershipProbePlan(
        IReadOnlyList<MApiSecurityEndpointNode> nonPublicEndpoints,
        IReadOnlyList<TableUserOwnershipInfo> allMappedTables,
        IReadOnlyList<TableUserOwnershipInfo> userOwnedTables,
        IReadOnlyList<MembershipTableOwnershipInfo> membershipTables,
        HashSet<string> alreadyProbedIntraTenantEndpoints,
        RunTrackingState runState)
    {
        Dictionary<string, MembershipTableOwnershipInfo> membershipByNormTable = new(StringComparer.OrdinalIgnoreCase);
        foreach (MembershipTableOwnershipInfo m in membershipTables)
        {
            membershipByNormTable.TryAdd(m.TableInfo.NormalizedTableName, m);
        }

        List<DirectOwnershipProbeTarget> targets = [];

        foreach (MApiSecurityEndpointNode endpoint in nonPublicEndpoints)
        {
            if (alreadyProbedIntraTenantEndpoints.Contains(endpoint.EndpointId)
                || runState.SessionInvalidatingEndpoints.Contains(endpoint.EndpointId))
            {
                continue;
            }

            string method = endpoint.Transport.HttpMethod;
            bool isReadMethod = IsReadOnlyHttpMethod(method);
            bool isMutatingMethod = IsMutatingHttpMethod(method);
            if (!isReadMethod && !isMutatingMethod)
            {
                continue;
            }

            IReadOnlyList<DirectOwnershipParameterBinding> bindings = DiscoverDirectOwnershipParameterBindings(endpoint, isMutatingMethod);
            if (bindings.Count == 0)
            {
                continue;
            }

            HashSet<string> routeTokens = TokenizeEndpointRouteAndController(endpoint);
            runState.ObservedSqlTablesByEndpoint.TryGetValue(endpoint.EndpointId, out HashSet<string>? observedTables);
            bool isDestructiveAction = IsDestructiveDirectOwnershipEndpoint(endpoint);

            List<DirectOwnershipProbeTarget> endpointMatches = [];
            foreach (DirectOwnershipParameterBinding binding in bindings)
            {
                // Step 4b (Nested DTO CLR-Type Priority):
                // When a nested DTO property carries a generic `Id` leaf (e.g. `UpdateSeriesForTagDto.Tag` whose CLR type
                // is `AppUserCollectionDto`, or `DownloadBookmarkDto.Bookmarks[]` whose element type is `BookmarkDto`),
                // resolve via the nested DTO's CLR type stem FIRST so an alias property name like `Tag` does not
                // collide with an unrelated unowned table (`Tag`) in the EF Core model!
                if (binding.Transport is DirectOwnershipParameterTransport.BodyNestedProperty or DirectOwnershipParameterTransport.BodyNestedObjectArray
                    && string.Equals(binding.NestedLeafPropertyName, "id", StringComparison.OrdinalIgnoreCase)
                    && binding.NestedElementClrType is not null)
                {
                    string dtoTypeStem = ExtractEntityStemFromDtoClrType(binding.NestedElementClrType);
                    if (!string.IsNullOrEmpty(dtoTypeStem))
                    {
                        TableUserOwnershipInfo? exactDtoTable = FindExactMappedTableByStem(dtoTypeStem, allMappedTables);
                        if (exactDtoTable is not null)
                        {
                            if (!exactDtoTable.IsUserTable && !exactDtoTable.IsRbacTable && exactDtoTable.UserOwnershipHopCount is >= 1 and <= 4)
                            {
                                int routeBonus = ScoreRouteAndObservedBonus(exactDtoTable, routeTokens, observedTables);
                                endpointMatches.Add(new DirectOwnershipProbeTarget(
                                    Endpoint: endpoint,
                                    Binding: binding,
                                    TableInfo: exactDtoTable,
                                    TargetValueKind: DirectOwnershipTargetValueKind.EntityPrimaryKey,
                                    MatchScore: 155 + routeBonus,
                                    IsReadMethod: isReadMethod,
                                    IsDestructiveAction: isDestructiveAction));
                                continue;
                            }

                            if (membershipByNormTable.TryGetValue(exactDtoTable.NormalizedTableName, out MembershipTableOwnershipInfo? dtoMembership))
                            {
                                int routeBonus = ScoreRouteAndObservedBonus(exactDtoTable, routeTokens, observedTables);
                                endpointMatches.Add(new DirectOwnershipProbeTarget(
                                    Endpoint: endpoint,
                                    Binding: binding,
                                    TableInfo: exactDtoTable,
                                    TargetValueKind: DirectOwnershipTargetValueKind.MembershipEntityPrimaryKey,
                                    MatchScore: 155 + routeBonus,
                                    IsReadMethod: isReadMethod,
                                    IsDestructiveAction: isDestructiveAction,
                                    MembershipTableInfo: dtoMembership));
                                continue;
                            }
                        }

                        TableUserOwnershipInfo? bestDtoHeadTable = null;
                        MembershipTableOwnershipInfo? bestDtoHeadMembership = null;
                        int bestDtoHeadScore = 0;

                        foreach (TableUserOwnershipInfo table in userOwnedTables)
                        {
                            if (!MatchesTableHeadNoun(dtoTypeStem, table))
                            {
                                continue;
                            }

                            int routeBonus = ScoreRouteAndObservedBonus(table, routeTokens, observedTables);
                            int score = 95 + routeBonus - ((table.UserOwnershipHopCount - 1) * 3);
                            if (score > bestDtoHeadScore)
                            {
                                bestDtoHeadScore = score;
                                bestDtoHeadTable = table;
                                bestDtoHeadMembership = null;
                            }
                        }

                        foreach (MembershipTableOwnershipInfo mTable in membershipTables)
                        {
                            if (!MatchesTableHeadNoun(dtoTypeStem, mTable.TableInfo))
                            {
                                continue;
                            }

                            int routeBonus = ScoreRouteAndObservedBonus(mTable.TableInfo, routeTokens, observedTables);
                            int score = 92 + routeBonus - (mTable.DepthFromMembershipRoot * 3);
                            if (score > bestDtoHeadScore)
                            {
                                bestDtoHeadScore = score;
                                bestDtoHeadTable = mTable.TableInfo;
                                bestDtoHeadMembership = mTable;
                            }
                        }

                        if (bestDtoHeadTable is not null && bestDtoHeadScore >= DirectOwnershipMinTableMatchScore)
                        {
                            endpointMatches.Add(new DirectOwnershipProbeTarget(
                                Endpoint: endpoint,
                                Binding: binding,
                                TableInfo: bestDtoHeadTable,
                                TargetValueKind: bestDtoHeadMembership is not null
                                    ? DirectOwnershipTargetValueKind.MembershipEntityPrimaryKey
                                    : DirectOwnershipTargetValueKind.EntityPrimaryKey,
                                MatchScore: bestDtoHeadScore,
                                IsReadMethod: isReadMethod,
                                IsDestructiveAction: isDestructiveAction,
                                MembershipTableInfo: bestDtoHeadMembership));
                            continue;
                        }
                    }
                }

                string effectiveNameForStem = binding.Transport is DirectOwnershipParameterTransport.BodyNestedProperty
                    or DirectOwnershipParameterTransport.BodyNestedObjectArray
                    ? ResolveEffectiveStemNameForNestedBinding(binding)
                    : binding.ParameterName;
                string paramStem = ExtractEntityStemFromParameterName(effectiveNameForStem);

                // Rule 3b-3A: Explicit user-ID parameter (e.g. userId, appUserId) binds ONLY to Victim A's hop-0 User PK.
                if (!string.IsNullOrEmpty(paramStem) && IsUserIdentityParameterStem(paramStem, allMappedTables))
                {
                    if (isReadMethod && binding.Transport is DirectOwnershipParameterTransport.Route or DirectOwnershipParameterTransport.Query)
                    {
                        endpointMatches.Add(new DirectOwnershipProbeTarget(
                            Endpoint: endpoint,
                            Binding: binding,
                            TableInfo: null,
                            TargetValueKind: DirectOwnershipTargetValueKind.VictimUserPrimaryKey,
                            MatchScore: 140,
                            IsReadMethod: true,
                            IsDestructiveAction: false));
                    }

                    continue;
                }

                // Rule 3b-3B + Step 4 Membership: Named entity-ID parameter xId (e.g. readingListId, chapterId, libraryId, filterId).
                if (!string.IsNullOrEmpty(paramStem))
                {
                    TableUserOwnershipInfo? exactMapped = FindExactMappedTableByStem(paramStem, allMappedTables);
                    if (exactMapped is not null)
                    {
                        if (!exactMapped.IsUserTable && !exactMapped.IsRbacTable && exactMapped.UserOwnershipHopCount is >= 1 and <= 4)
                        {
                            int routeBonus = ScoreRouteAndObservedBonus(exactMapped, routeTokens, observedTables);
                            endpointMatches.Add(new DirectOwnershipProbeTarget(
                                Endpoint: endpoint,
                                Binding: binding,
                                TableInfo: exactMapped,
                                TargetValueKind: DirectOwnershipTargetValueKind.EntityPrimaryKey,
                                MatchScore: 150 + routeBonus,
                                IsReadMethod: isReadMethod,
                                IsDestructiveAction: isDestructiveAction));
                        }
                        else if (membershipByNormTable.TryGetValue(exactMapped.NormalizedTableName, out MembershipTableOwnershipInfo? membershipMatch))
                        {
                            int routeBonus = ScoreRouteAndObservedBonus(exactMapped, routeTokens, observedTables);
                            endpointMatches.Add(new DirectOwnershipProbeTarget(
                                Endpoint: endpoint,
                                Binding: binding,
                                TableInfo: exactMapped,
                                TargetValueKind: DirectOwnershipTargetValueKind.MembershipEntityPrimaryKey,
                                MatchScore: 150 + routeBonus,
                                IsReadMethod: isReadMethod,
                                IsDestructiveAction: isDestructiveAction,
                                MembershipTableInfo: membershipMatch));
                        }

                        // Truly unowned/shared tables (e.g. SiteTheme, Tag) or RBAC tables are strictly skipped here!
                        continue;
                    }

                    // Named xId matched NO exact table in EF IModel (e.g. filterId -> AppUserSmartFilter,
                    // ruleId -> CblRemapRule, itemId -> ReadingListItem, or non-entity TimeZoneId).
                    TableUserOwnershipInfo? bestHeadNounTable = null;
                    MembershipTableOwnershipInfo? bestHeadNounMembership = null;
                    int bestHeadNounScore = 0;

                    foreach (TableUserOwnershipInfo table in userOwnedTables)
                    {
                        if (!MatchesTableHeadNoun(paramStem, table))
                        {
                            continue;
                        }

                        int routeBonus = ScoreRouteAndObservedBonus(table, routeTokens, observedTables);
                        if (routeBonus <= 0)
                        {
                            continue;
                        }

                        int score = 90 + routeBonus - ((table.UserOwnershipHopCount - 1) * 3);
                        if (score > bestHeadNounScore)
                        {
                            bestHeadNounScore = score;
                            bestHeadNounTable = table;
                            bestHeadNounMembership = null;
                        }
                    }

                    foreach (MembershipTableOwnershipInfo mTable in membershipTables)
                    {
                        if (!MatchesTableHeadNoun(paramStem, mTable.TableInfo))
                        {
                            continue;
                        }

                        int routeBonus = ScoreRouteAndObservedBonus(mTable.TableInfo, routeTokens, observedTables);
                        if (routeBonus <= 0)
                        {
                            continue;
                        }

                        int score = 88 + routeBonus - (mTable.DepthFromMembershipRoot * 3);
                        if (score > bestHeadNounScore)
                        {
                            bestHeadNounScore = score;
                            bestHeadNounTable = mTable.TableInfo;
                            bestHeadNounMembership = mTable;
                        }
                    }

                    if (bestHeadNounTable is not null && bestHeadNounScore >= DirectOwnershipMinTableMatchScore)
                    {
                        endpointMatches.Add(new DirectOwnershipProbeTarget(
                            Endpoint: endpoint,
                            Binding: binding,
                            TableInfo: bestHeadNounTable,
                            TargetValueKind: bestHeadNounMembership is not null
                                ? DirectOwnershipTargetValueKind.MembershipEntityPrimaryKey
                                : DirectOwnershipTargetValueKind.EntityPrimaryKey,
                            MatchScore: bestHeadNounScore,
                            IsReadMethod: isReadMethod,
                            IsDestructiveAction: isDestructiveAction,
                            MembershipTableInfo: bestHeadNounMembership));
                        continue;
                    }

                    // For nested DTO generic leaf `id` (e.g. `Tag.Id` on `POST /api/Collection/update-series`),
                    // when the wrapper property name (`Tag`) does not match a table directly, fall through to
                    // route/controller matching (`Collection` -> `AppUserCollection`) just like a top-level `id`.
                    if (!(binding.Transport is DirectOwnershipParameterTransport.BodyNestedProperty or DirectOwnershipParameterTransport.BodyNestedObjectArray
                          && string.Equals(binding.NestedLeafPropertyName, "id", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                }

                // Rule 3b-3C: Generic ID parameter (id, ids, $root) — match via route/controller tokens + observed SQL.
                TableUserOwnershipInfo? bestGenericTable = null;
                MembershipTableOwnershipInfo? bestGenericMembership = null;
                int bestGenericScore = 0;

                foreach (TableUserOwnershipInfo table in userOwnedTables)
                {
                    int score = ScoreRouteAndObservedBonus(table, routeTokens, observedTables)
                        - ((table.UserOwnershipHopCount - 1) * 3);
                    if (score > bestGenericScore)
                    {
                        bestGenericScore = score;
                        bestGenericTable = table;
                        bestGenericMembership = null;
                    }
                }

                foreach (MembershipTableOwnershipInfo mTable in membershipTables)
                {
                    int score = ScoreRouteAndObservedBonus(mTable.TableInfo, routeTokens, observedTables)
                        - (mTable.DepthFromMembershipRoot * 3)
                        - 2;
                    if (score > bestGenericScore)
                    {
                        bestGenericScore = score;
                        bestGenericTable = mTable.TableInfo;
                        bestGenericMembership = mTable;
                    }
                }

                if (bestGenericTable is not null && bestGenericScore >= DirectOwnershipMinTableMatchScore)
                {
                    endpointMatches.Add(new DirectOwnershipProbeTarget(
                        Endpoint: endpoint,
                        Binding: binding,
                        TableInfo: bestGenericTable,
                        TargetValueKind: bestGenericMembership is not null
                            ? DirectOwnershipTargetValueKind.MembershipEntityPrimaryKey
                            : DirectOwnershipTargetValueKind.EntityPrimaryKey,
                        MatchScore: bestGenericScore,
                        IsReadMethod: isReadMethod,
                        IsDestructiveAction: isDestructiveAction,
                        MembershipTableInfo: bestGenericMembership));
                }
            }

            foreach (DirectOwnershipProbeTarget selected in endpointMatches
                .OrderByDescending(static m => m.MatchScore)
                .ThenBy(static m => (int)m.Binding.Transport)
                .Take(DirectOwnershipMaxCandidateBindingsPerEndpoint))
            {
                targets.Add(selected);
            }
        }

        // Order strictly: Reads (0) -> Non-destructive writes (1) -> Destructive deletes/removes (2).
        return targets
            .OrderBy(static t => t.IsReadMethod ? 0 : t.IsDestructiveAction ? 2 : 1)
            .ThenByDescending(static t => t.MatchScore)
            .ThenBy(static t => t.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsUserIdentityParameterStem(string paramStem, IReadOnlyList<TableUserOwnershipInfo> allMappedTables)
    {
        if (string.Equals(paramStem, "user", StringComparison.OrdinalIgnoreCase)
            || string.Equals(paramStem, "appuser", StringComparison.OrdinalIgnoreCase)
            || string.Equals(paramStem, "owner", StringComparison.OrdinalIgnoreCase)
            || string.Equals(paramStem, "account", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (TableUserOwnershipInfo table in allMappedTables)
        {
            if (!table.IsUserTable)
            {
                continue;
            }

            string rawTableStem = NormalizeJoinedStem(table.TableName);
            string rawEntityStem = NormalizeJoinedStem(ExtractSimpleTypeName(table.EntityClrTypeName));
            if (string.Equals(paramStem, rawTableStem, StringComparison.OrdinalIgnoreCase)
                || string.Equals(paramStem, rawEntityStem, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static TableUserOwnershipInfo? FindExactMappedTableByStem(
        string paramStem,
        IReadOnlyList<TableUserOwnershipInfo> allMappedTables)
    {
        TableUserOwnershipInfo? strippedFallback = null;

        foreach (TableUserOwnershipInfo table in allMappedTables)
        {
            string rawTableStem = NormalizeJoinedStem(table.TableName);
            string rawEntityStem = NormalizeJoinedStem(ExtractSimpleTypeName(table.EntityClrTypeName));

            if (string.Equals(paramStem, rawTableStem, StringComparison.OrdinalIgnoreCase)
                || string.Equals(paramStem, rawEntityStem, StringComparison.OrdinalIgnoreCase))
            {
                return table;
            }

            string strippedTableStem = StripGenericUserPrefixStem(rawTableStem);
            string strippedEntityStem = StripGenericUserPrefixStem(rawEntityStem);
            if ((!string.IsNullOrEmpty(strippedTableStem)
                 && string.Equals(paramStem, strippedTableStem, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(strippedEntityStem)
                    && string.Equals(paramStem, strippedEntityStem, StringComparison.OrdinalIgnoreCase)))
            {
                strippedFallback ??= table;
            }
        }

        return strippedFallback;
    }

    private static bool MatchesTableHeadNoun(string paramStem, TableUserOwnershipInfo table)
    {
        List<string> tableWords = TokenizeOrderedAtomicWords(SecurityEntityOwnershipResolver.NormalizeIdentifier(table.TableName));
        if (tableWords.Count > 0 && string.Equals(tableWords[^1], paramStem, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        List<string> entityWords = TokenizeOrderedAtomicWords(ExtractSimpleTypeName(table.EntityClrTypeName));
        if (entityWords.Count > 0 && string.Equals(entityWords[^1], paramStem, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Also allow matching the last 2 atomic words concatenated (e.g. remapRuleId -> CblRemapRule, sideNavStreamId -> AppUserSideNavStream).
        if (tableWords.Count >= 2 && string.Equals(tableWords[^2] + tableWords[^1], paramStem, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (entityWords.Count >= 2 && string.Equals(entityWords[^2] + entityWords[^1], paramStem, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static int ScoreRouteAndObservedBonus(
        TableUserOwnershipInfo table,
        HashSet<string> routeTokens,
        HashSet<string>? observedSqlTables)
    {
        HashSet<string> tableOnlyTokens = StripGenericUserPrefixTokens(
            TokenizeAtomicIdentifier(SecurityEntityOwnershipResolver.NormalizeIdentifier(table.TableName)));
        HashSet<string> entityOnlyTokens = StripGenericUserPrefixTokens(
            TokenizeAtomicIdentifier(ExtractSimpleTypeName(table.EntityClrTypeName)));

        string rawTableStem = NormalizeJoinedStem(table.TableName);
        string strippedTableStem = StripGenericUserPrefixStem(rawTableStem);
        string rawEntityStem = NormalizeJoinedStem(ExtractSimpleTypeName(table.EntityClrTypeName));
        string strippedEntityStem = StripGenericUserPrefixStem(rawEntityStem);

        int tableRouteScore = ScoreRouteTokensAgainstCandidate(tableOnlyTokens, rawTableStem, strippedTableStem, routeTokens);
        int entityRouteScore = ScoreRouteTokensAgainstCandidate(entityOnlyTokens, rawEntityStem, strippedEntityStem, routeTokens);
        int score = Math.Max(tableRouteScore, entityRouteScore);

        if (observedSqlTables is not null
            && observedSqlTables.Any(t =>
                string.Equals(SecurityEntityOwnershipResolver.NormalizeIdentifier(t), table.NormalizedTableName, StringComparison.OrdinalIgnoreCase)))
        {
            score += 40;
        }

        return score;
    }

    private static int ScoreRouteTokensAgainstCandidate(
        HashSet<string> candidateTokens,
        string rawStem,
        string strippedStem,
        HashSet<string> routeTokens)
    {
        if (routeTokens.Count == 0 || candidateTokens.Count == 0)
        {
            return 0;
        }

        int routeOverlap = candidateTokens.Count(st =>
            routeTokens.Contains(st)
            || (st.Length >= 4 && routeTokens.Any(rt =>
                rt.StartsWith(st, StringComparison.OrdinalIgnoreCase) || rt.EndsWith(st, StringComparison.OrdinalIgnoreCase))));
        if (routeOverlap > 0)
        {
            double coverage = (double)routeOverlap / candidateTokens.Count;
            int unmatchedTableTokens = candidateTokens.Count - routeOverlap;
            int computed = (int)Math.Round(80.0 * coverage, MidpointRounding.AwayFromZero)
                + (routeOverlap * 5)
                - (unmatchedTableTokens * 15);
            return Math.Max(0, computed);
        }

        if (routeTokens.Any(rt =>
            string.Equals(rt, rawStem, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(strippedStem)
                && string.Equals(rt, strippedStem, StringComparison.OrdinalIgnoreCase))))
        {
            return 85;
        }

        return 0;
    }

    private List<DirectOwnershipParameterBinding> DiscoverDirectOwnershipParameterBindings(
        MApiSecurityEndpointNode endpoint,
        bool isMutatingMethod)
    {
        List<DirectOwnershipParameterBinding> bindings = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        // 1. Route and Query parameters declared on the endpoint transport metadata.
        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            if (string.IsNullOrWhiteSpace(param.Name) || DirectOwnershipNonEntityIdParameterNames.Contains(param.Name))
            {
                continue;
            }

            bool isRoute = string.Equals(param.Source, "Route", StringComparison.OrdinalIgnoreCase)
                || string.Equals(param.Source, "Path", StringComparison.OrdinalIgnoreCase);
            bool isQuery = string.Equals(param.Source, "Query", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(param.Source, "ModelBinding", StringComparison.OrdinalIgnoreCase)
                    && !RouteTemplateContainsParam(endpoint.Transport.RouteTemplate, param.Name));
            if (!isRoute && !isQuery)
            {
                continue;
            }

            if (isQuery && !IsEntityIdParameterName(param.Name))
            {
                continue;
            }

            if (!TryInspectParameterIdType(param.TypeName, out Type? scalarType, out bool isCollection))
            {
                continue;
            }

            if (isRoute && isCollection)
            {
                continue;
            }

            string key = $"{(isRoute ? "R" : "Q")}:{param.Name}";
            if (seen.Add(key))
            {
                bindings.Add(new DirectOwnershipParameterBinding(
                    isRoute ? DirectOwnershipParameterTransport.Route : DirectOwnershipParameterTransport.Query,
                    param.Name,
                    scalarType,
                    isCollection));
            }
        }

        // 2. JSON request body scalar ID, array ID, root array of IDs, nested DTO ID (e.g. Tag.Id),
        // or nested DTO collection ID (e.g. Bookmarks[].Id) for mutating/POST endpoints.
        if (isMutatingMethod && !string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName))
        {
            Type? bodyType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.RequestBodyTypeName);
            if (bodyType is not null)
            {
                if (TryGetCollectionElementType(bodyType, out Type? rootElemType)
                    && rootElemType is not null
                    && IsScalarIdClrType(rootElemType))
                {
                    if (seen.Add("B:$root"))
                    {
                        bindings.Add(new DirectOwnershipParameterBinding(
                            DirectOwnershipParameterTransport.BodyRootArray,
                            "$root",
                            rootElemType,
                            IsCollection: true));
                    }
                }
                else if (bodyType.IsClass && bodyType != typeof(string))
                {
                    foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (!prop.CanWrite || prop.SetMethod is null || !prop.SetMethod.IsPublic)
                        {
                            continue;
                        }

                        if (DirectOwnershipNonEntityIdParameterNames.Contains(prop.Name))
                        {
                            continue;
                        }

                        if (IsEntityIdParameterName(prop.Name))
                        {
                            if (IsScalarIdClrType(prop.PropertyType))
                            {
                                if (seen.Add($"B:{prop.Name}"))
                                {
                                    bindings.Add(new DirectOwnershipParameterBinding(
                                        DirectOwnershipParameterTransport.BodyProperty,
                                        prop.Name,
                                        Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType,
                                        IsCollection: false));
                                }

                                continue;
                            }

                            if (TryGetCollectionElementType(prop.PropertyType, out Type? elemType)
                                && elemType is not null
                                && IsScalarIdClrType(elemType))
                            {
                                if (seen.Add($"BA:{prop.Name}"))
                                {
                                    bindings.Add(new DirectOwnershipParameterBinding(
                                        DirectOwnershipParameterTransport.BodyArrayProperty,
                                        prop.Name,
                                        Nullable.GetUnderlyingType(elemType) ?? elemType,
                                        IsCollection: true));
                                }

                                continue;
                            }
                        }

                        // Depth-1 nested DTO collection (e.g. DownloadBookmarkDto.Bookmarks -> List<PageBookmarkDto> with Id/SeriesId/ChapterId).
                        if (TryGetCollectionElementType(prop.PropertyType, out Type? nestedElemType)
                            && nestedElemType is not null
                            && nestedElemType.IsClass
                            && nestedElemType != typeof(string)
                            && !nestedElemType.IsAbstract)
                        {
                            foreach (PropertyInfo nestedProp in nestedElemType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                            {
                                if (!nestedProp.CanWrite || nestedProp.SetMethod is null || !nestedProp.SetMethod.IsPublic)
                                {
                                    continue;
                                }

                                if (DirectOwnershipNonEntityIdParameterNames.Contains(nestedProp.Name)
                                    || !IsEntityIdParameterName(nestedProp.Name)
                                    || !IsScalarIdClrType(nestedProp.PropertyType))
                                {
                                    continue;
                                }

                                string nestedPath = $"{prop.Name}[].{nestedProp.Name}";
                                if (seen.Add($"BNA:{nestedPath}"))
                                {
                                    bindings.Add(new DirectOwnershipParameterBinding(
                                        DirectOwnershipParameterTransport.BodyNestedObjectArray,
                                        nestedPath,
                                        Nullable.GetUnderlyingType(nestedProp.PropertyType) ?? nestedProp.PropertyType,
                                        IsCollection: true,
                                        NestedParentPropertyName: prop.Name,
                                        NestedLeafPropertyName: nestedProp.Name,
                                        NestedElementClrType: nestedElemType));
                                }
                            }

                            continue;
                        }

                        // Depth-1 nested DTO object (e.g. UpdateSeriesForTagDto.Tag -> AppUserCollectionDto with Id).
                        if (prop.PropertyType.IsClass
                            && prop.PropertyType != typeof(string)
                            && !prop.PropertyType.IsAbstract
                            && !prop.PropertyType.IsArray)
                        {
                            foreach (PropertyInfo nestedProp in prop.PropertyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                            {
                                if (!nestedProp.CanWrite || nestedProp.SetMethod is null || !nestedProp.SetMethod.IsPublic)
                                {
                                    continue;
                                }

                                if (DirectOwnershipNonEntityIdParameterNames.Contains(nestedProp.Name)
                                    || !IsEntityIdParameterName(nestedProp.Name)
                                    || !IsScalarIdClrType(nestedProp.PropertyType))
                                {
                                    continue;
                                }

                                string nestedPath = $"{prop.Name}.{nestedProp.Name}";
                                if (seen.Add($"BN:{nestedPath}"))
                                {
                                    bindings.Add(new DirectOwnershipParameterBinding(
                                        DirectOwnershipParameterTransport.BodyNestedProperty,
                                        nestedPath,
                                        Nullable.GetUnderlyingType(nestedProp.PropertyType) ?? nestedProp.PropertyType,
                                        IsCollection: false,
                                        NestedParentPropertyName: prop.Name,
                                        NestedLeafPropertyName: nestedProp.Name,
                                        NestedElementClrType: prop.PropertyType));
                                }
                            }
                        }
                    }
                }
            }
        }

        return bindings;
    }

    private static string ResolveEffectiveStemNameForNestedBinding(DirectOwnershipParameterBinding binding)
    {
        if (!string.IsNullOrWhiteSpace(binding.NestedLeafPropertyName)
            && !string.Equals(binding.NestedLeafPropertyName, "id", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(binding.NestedLeafPropertyName, "ids", StringComparison.OrdinalIgnoreCase))
        {
            return binding.NestedLeafPropertyName;
        }

        return binding.NestedParentPropertyName ?? binding.ParameterName;
    }

    private void BuildDirectOwnershipProbePayload(
        DirectOwnershipProbeTarget target,
        UserOwnedTargetRowSample victimRow,
        FlowEntityRowSnapshot liveBeforeRow,
        Dictionary<string, string> allLiveVictimPksByTable,
        RunTrackingState runState,
        EnterpriseSecurityAuditOptions cfg,
        bool mutateForWrite,
        out string? targetEntityId,
        out IReadOnlyDictionary<string, string>? parameterOverrides,
        out string? rawJsonBodyOverride)
    {
        targetEntityId = null;
        parameterOverrides = null;
        rawJsonBodyOverride = null;

        switch (target.Binding.Transport)
        {
            case DirectOwnershipParameterTransport.Route:
            {
                targetEntityId = victimRow.PrimaryKeyValue;
                Dictionary<string, string> routeAndQueryOverrides = new(StringComparer.OrdinalIgnoreCase)
                {
                    [target.Binding.ParameterName] = victimRow.PrimaryKeyValue
                };
                HydrateSiblingEntityIdQueryParameters(
                    target.Endpoint,
                    liveBeforeRow,
                    allLiveVictimPksByTable,
                    routeAndQueryOverrides);
                parameterOverrides = routeAndQueryOverrides;
                if (!target.IsReadMethod && !string.IsNullOrWhiteSpace(target.Endpoint.Transport.RequestBodyTypeName))
                {
                    rawJsonBodyOverride = BuildHydratedWriteJsonBody(
                        target,
                        victimRow.TableInfo,
                        liveBeforeRow,
                        allLiveVictimPksByTable,
                        idPropertyName: null,
                        victimPkValue: victimRow.PrimaryKeyValue,
                        idScalarType: null,
                        idIsArray: false,
                        mutateForWrite: mutateForWrite,
                        runState: runState,
                        cfg: cfg);
                }

                break;
            }

            case DirectOwnershipParameterTransport.Query:
            {
                Dictionary<string, string> queryOverrides = new(StringComparer.OrdinalIgnoreCase)
                {
                    [target.Binding.ParameterName] = victimRow.PrimaryKeyValue
                };
                HydrateSiblingEntityIdQueryParameters(
                    target.Endpoint,
                    liveBeforeRow,
                    allLiveVictimPksByTable,
                    queryOverrides);
                parameterOverrides = queryOverrides;
                if (!target.IsReadMethod && !string.IsNullOrWhiteSpace(target.Endpoint.Transport.RequestBodyTypeName))
                {
                    rawJsonBodyOverride = BuildHydratedWriteJsonBody(
                        target,
                        victimRow.TableInfo,
                        liveBeforeRow,
                        allLiveVictimPksByTable,
                        idPropertyName: null,
                        victimPkValue: victimRow.PrimaryKeyValue,
                        idScalarType: null,
                        idIsArray: false,
                        mutateForWrite: mutateForWrite,
                        runState: runState,
                        cfg: cfg);
                }

                break;
            }

            case DirectOwnershipParameterTransport.BodyRootArray:
            {
                JsonArray arr = new()
                {
                    CreateTypedJsonValue(victimRow.PrimaryKeyValue, target.Binding.ScalarClrType)
                };
                rawJsonBodyOverride = arr.ToJsonString();
                break;
            }

            case DirectOwnershipParameterTransport.BodyProperty:
            case DirectOwnershipParameterTransport.BodyArrayProperty:
                rawJsonBodyOverride = BuildHydratedWriteJsonBody(
                    target,
                    victimRow.TableInfo,
                    liveBeforeRow,
                    allLiveVictimPksByTable,
                    idPropertyName: target.Binding.ParameterName,
                    victimPkValue: victimRow.PrimaryKeyValue,
                    idScalarType: target.Binding.ScalarClrType,
                    idIsArray: target.Binding.Transport == DirectOwnershipParameterTransport.BodyArrayProperty,
                    mutateForWrite: mutateForWrite,
                    runState: runState,
                    cfg: cfg);
                break;

            case DirectOwnershipParameterTransport.BodyNestedProperty:
            case DirectOwnershipParameterTransport.BodyNestedObjectArray:
                rawJsonBodyOverride = BuildHydratedWriteJsonBody(
                    target,
                    victimRow.TableInfo,
                    liveBeforeRow,
                    allLiveVictimPksByTable,
                    idPropertyName: null,
                    victimPkValue: victimRow.PrimaryKeyValue,
                    idScalarType: target.Binding.ScalarClrType,
                    idIsArray: false,
                    mutateForWrite: mutateForWrite,
                    runState: runState,
                    cfg: cfg,
                    nestedBinding: target.Binding);
                break;
        }
    }

    private string BuildHydratedWriteJsonBody(
        DirectOwnershipProbeTarget target,
        TableUserOwnershipInfo tableInfo,
        FlowEntityRowSnapshot liveBeforeRow,
        Dictionary<string, string> allLiveVictimPksByTable,
        string? idPropertyName,
        string victimPkValue,
        Type? idScalarType,
        bool idIsArray,
        bool mutateForWrite,
        RunTrackingState runState,
        EnterpriseSecurityAuditOptions cfg,
        DirectOwnershipParameterBinding? nestedBinding = null,
        Dictionary<string, string>? containerPkOverridesByTable = null,
        Dictionary<string, string>? appliedContainerSubstitutions = null)
    {
        MApiSecurityEndpointNode endpoint = target.Endpoint;
        JsonObject? bodyObj = null;

        if (runState.SuccessfulOwnerBodiesByEndpoint.TryGetValue(endpoint.EndpointId, out string? cachedOwnerBody)
            && !string.IsNullOrWhiteSpace(cachedOwnerBody))
        {
            try
            {
                bodyObj = JsonNode.Parse(cachedOwnerBody) as JsonObject;
            }
            catch (Exception ex)
            {
                _logger?.Debug(
                    "[StatefulCrudAttackRunner] Could not parse cached owner body for '{Endpoint}': {Message}",
                    endpoint.EndpointId,
                    ex.Message);
            }
        }

        if (bodyObj is null)
        {
            bodyObj = EndpointPayloadSynthesizer.BuildJsonPayload(endpoint, cfg, _sensitiveLeakSpy) ?? new JsonObject();
        }

        Type? bodyType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.RequestBodyTypeName);
        if (bodyType is not null && bodyType.IsClass && bodyType != typeof(string))
        {
            bool mutatedOneField = false;

            foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanWrite || prop.SetMethod is null || !prop.SetMethod.IsPublic)
                {
                    continue;
                }

                string jsonKey = ResolveExistingJsonKeyOrCamelCase(bodyObj, prop.Name);

                // Hydrate secondary *Ids* collection properties (e.g. seriesIds, seriesIdsToRemove on Collection/update-series)
                // with live Victim A PKs so association write endpoints perform real DB work instead of no-oping on [].
                if (TryGetCollectionElementType(prop.PropertyType, out Type? elemType)
                    && elemType is not null
                    && IsScalarIdClrType(elemType)
                    && (IsEntityIdParameterName(prop.Name) || prop.Name.Contains("Ids", StringComparison.OrdinalIgnoreCase))
                    && (string.IsNullOrWhiteSpace(idPropertyName)
                        || !string.Equals(prop.Name, idPropertyName, StringComparison.OrdinalIgnoreCase)))
                {
                    string relatedStem = ExtractEntityStemFromIdOrIdsCollectionName(prop.Name);
                    if (!string.IsNullOrEmpty(relatedStem)
                        && TryFindLiveVictimPkByStem(relatedStem, allLiveVictimPksByTable, out string? relatedPk)
                        && !string.IsNullOrWhiteSpace(relatedPk))
                    {
                        bodyObj[jsonKey] = new JsonArray { CreateTypedJsonValue(relatedPk, elemType) };
                        continue;
                    }

                    if (bodyObj[jsonKey] is not JsonArray)
                    {
                        bodyObj[jsonKey] = new JsonArray();
                    }

                    continue;
                }

                if (TryFindColumnValueInSnapshot(liveBeforeRow, prop.Name, out string? dbVal))
                {
                    Type underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    bool isTargetIdProp = !string.IsNullOrWhiteSpace(idPropertyName)
                        && string.Equals(prop.Name, idPropertyName, StringComparison.OrdinalIgnoreCase);
                    bool isOwnerFkProp = tableInfo.DirectUserFkColumns.Any(fk =>
                        string.Equals(SecurityEntityOwnershipResolver.NormalizeIdentifier(fk), SecurityEntityOwnershipResolver.NormalizeIdentifier(prop.Name), StringComparison.OrdinalIgnoreCase));

                    if (!isTargetIdProp && !isOwnerFkProp)
                    {
                        if (containerPkOverridesByTable is not null
                            && IsEntityIdParameterName(prop.Name)
                            && IsScalarIdClrType(prop.PropertyType))
                        {
                            string siblingStem = ExtractEntityStemFromParameterName(prop.Name);
                            if (!string.IsNullOrEmpty(siblingStem)
                                && TryFindLiveVictimPkByStem(siblingStem, containerPkOverridesByTable, out string? attackerContainerPk)
                                && !string.IsNullOrWhiteSpace(attackerContainerPk)
                                && !string.Equals(attackerContainerPk, dbVal, StringComparison.OrdinalIgnoreCase))
                            {
                                bodyObj[jsonKey] = CreateTypedJsonValue(attackerContainerPk, underlying);
                                appliedContainerSubstitutions?[prop.Name] = attackerContainerPk;
                                continue;
                            }
                        }

                        if (!IsEntityIdParameterName(prop.Name) && mutateForWrite && !mutatedOneField && underlying == typeof(string) && !string.IsNullOrWhiteSpace(dbVal))
                        {
                            string mutatedStr = BuildDistinctMutatedString(dbVal);
                            bodyObj[jsonKey] = JsonValue.Create(mutatedStr);
                            mutatedOneField = true;
                        }
                        else if (!IsEntityIdParameterName(prop.Name) && mutateForWrite && !mutatedOneField && underlying == typeof(bool) && !string.IsNullOrWhiteSpace(dbVal))
                        {
                            bool currentBool = string.Equals(dbVal, "1", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(dbVal, "true", StringComparison.OrdinalIgnoreCase);
                            bodyObj[jsonKey] = JsonValue.Create(!currentBool);
                            mutatedOneField = true;
                        }
                        else if (dbVal is not null)
                        {
                            bodyObj[jsonKey] = CreateTypedJsonValue(dbVal, underlying);
                        }
                    }
                }
            }

            if (mutateForWrite && !mutatedOneField)
            {
                foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!prop.CanWrite || prop.SetMethod is null || !prop.SetMethod.IsPublic)
                    {
                        continue;
                    }

                    if (IsEntityIdParameterName(prop.Name) || prop.PropertyType != typeof(string))
                    {
                        continue;
                    }

                    string jsonKey = ResolveExistingJsonKeyOrCamelCase(bodyObj, prop.Name);
                    string existing = bodyObj[jsonKey]?.GetValue<string>() ?? "value";
                    bodyObj[jsonKey] = JsonValue.Create(BuildDistinctMutatedString(existing));
                    break;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(idPropertyName))
        {
            string targetJsonKey = ResolveExistingJsonKeyOrCamelCase(bodyObj, idPropertyName);
            if (idIsArray)
            {
                bodyObj[targetJsonKey] = new JsonArray
                {
                    CreateTypedJsonValue(victimPkValue, idScalarType)
                };
            }
            else
            {
                bodyObj[targetJsonKey] = CreateTypedJsonValue(victimPkValue, idScalarType);
            }
        }

        if (nestedBinding is not null
            && !string.IsNullOrWhiteSpace(nestedBinding.NestedParentPropertyName)
            && !string.IsNullOrWhiteSpace(nestedBinding.NestedLeafPropertyName))
        {
            string parentJsonKey = ResolveExistingJsonKeyOrCamelCase(bodyObj, nestedBinding.NestedParentPropertyName);
            JsonObject nestedItem = HydrateNestedDtoObjectFromSnapshot(
                nestedBinding.NestedElementClrType,
                tableInfo,
                liveBeforeRow,
                allLiveVictimPksByTable,
                nestedBinding.NestedLeafPropertyName,
                victimPkValue,
                idScalarType,
                mutateForWrite,
                containerPkOverridesByTable,
                appliedContainerSubstitutions);

            if (nestedBinding.Transport == DirectOwnershipParameterTransport.BodyNestedObjectArray)
            {
                bodyObj[parentJsonKey] = new JsonArray { nestedItem };
            }
            else
            {
                bodyObj[parentJsonKey] = nestedItem;
            }
        }

        return bodyObj.ToJsonString();
    }

    private static string ExtractEntityStemFromIdOrIdsCollectionName(string propName)
    {
        int idsIdx = propName.IndexOf("Ids", StringComparison.OrdinalIgnoreCase);
        if (idsIdx > 0)
        {
            return NormalizeJoinedStem(propName[..idsIdx]);
        }

        return ExtractEntityStemFromParameterName(propName);
    }

    private static JsonObject HydrateNestedDtoObjectFromSnapshot(
        Type? nestedClrType,
        TableUserOwnershipInfo tableInfo,
        FlowEntityRowSnapshot liveBeforeRow,
        Dictionary<string, string> allLiveVictimPksByTable,
        string leafPropertyName,
        string victimPkValue,
        Type? leafScalarType,
        bool mutateForWrite,
        Dictionary<string, string>? containerPkOverridesByTable = null,
        Dictionary<string, string>? appliedContainerSubstitutions = null)
    {
        JsonObject nestedObj = new();
        bool mutatedOne = false;

        if (nestedClrType is not null && nestedClrType.IsClass && nestedClrType != typeof(string))
        {
            foreach (PropertyInfo prop in nestedClrType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanWrite || prop.SetMethod is null || !prop.SetMethod.IsPublic)
                {
                    continue;
                }

                string jsonKey = ResolveExistingJsonKeyOrCamelCase(nestedObj, prop.Name);
                bool isLeaf = string.Equals(prop.Name, leafPropertyName, StringComparison.OrdinalIgnoreCase);
                bool isOwnerFk = tableInfo.DirectUserFkColumns.Any(fk =>
                    string.Equals(SecurityEntityOwnershipResolver.NormalizeIdentifier(fk), SecurityEntityOwnershipResolver.NormalizeIdentifier(prop.Name), StringComparison.OrdinalIgnoreCase));

                if (isLeaf || isOwnerFk)
                {
                    continue;
                }

                Type underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                bool hasDbVal = TryFindColumnValueInSnapshot(liveBeforeRow, prop.Name, out string? dbVal) && dbVal is not null;

                // Step 4b: When probing parent/child context substitution, substitute sibling container/membership IDs
                // (e.g. Bookmarks[].SeriesId) with Attacker B's own accessible container ID while keeping the leaf ID
                // pointing to Victim A's row!
                if (containerPkOverridesByTable is not null
                    && IsEntityIdParameterName(prop.Name)
                    && IsScalarIdClrType(prop.PropertyType))
                {
                    string siblingStem = ExtractEntityStemFromParameterName(prop.Name);
                    if (!string.IsNullOrEmpty(siblingStem)
                        && TryFindLiveVictimPkByStem(siblingStem, containerPkOverridesByTable, out string? attackerContainerPk)
                        && !string.IsNullOrWhiteSpace(attackerContainerPk)
                        && !string.Equals(attackerContainerPk, dbVal, StringComparison.OrdinalIgnoreCase))
                    {
                        nestedObj[jsonKey] = CreateTypedJsonValue(attackerContainerPk, underlying);
                        appliedContainerSubstitutions?[prop.Name] = attackerContainerPk;
                        continue;
                    }
                }

                if (hasDbVal && dbVal is not null)
                {
                    if (!IsEntityIdParameterName(prop.Name) && mutateForWrite && !mutatedOne && underlying == typeof(string) && !string.IsNullOrWhiteSpace(dbVal))
                    {
                        nestedObj[jsonKey] = JsonValue.Create(BuildDistinctMutatedString(dbVal));
                        mutatedOne = true;
                    }
                    else if (!IsEntityIdParameterName(prop.Name) && mutateForWrite && !mutatedOne && underlying == typeof(bool) && !string.IsNullOrWhiteSpace(dbVal))
                    {
                        bool currentBool = string.Equals(dbVal, "1", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(dbVal, "true", StringComparison.OrdinalIgnoreCase);
                        nestedObj[jsonKey] = JsonValue.Create(!currentBool);
                        mutatedOne = true;
                    }
                    else
                    {
                        nestedObj[jsonKey] = CreateTypedJsonValue(dbVal, underlying);
                    }
                }
                else if (IsEntityIdParameterName(prop.Name) && IsScalarIdClrType(prop.PropertyType))
                {
                    string relatedStem = ExtractEntityStemFromParameterName(prop.Name);
                    if (!string.IsNullOrEmpty(relatedStem)
                        && TryFindLiveVictimPkByStem(relatedStem, allLiveVictimPksByTable, out string? relatedPk)
                        && !string.IsNullOrWhiteSpace(relatedPk))
                    {
                        nestedObj[jsonKey] = CreateTypedJsonValue(relatedPk, underlying);
                    }
                }
                else if (prop.PropertyType == typeof(string) && !IsEntityIdParameterName(prop.Name))
                {
                    // Populate missing string properties on nested DTOs so ASP.NET Core #nullable-enable implicit
                    // [Required] validation (e.g. AppUserCollectionDto.Title) does not reject with HTTP 400.
                    nestedObj[jsonKey] = JsonValue.Create("probe");
                }
                else if (TryGetCollectionElementType(prop.PropertyType, out _))
                {
                    nestedObj[jsonKey] = new JsonArray();
                }
            }
        }

        string leafJsonKey = ResolveExistingJsonKeyOrCamelCase(nestedObj, leafPropertyName);
        nestedObj[leafJsonKey] = CreateTypedJsonValue(victimPkValue, leafScalarType);
        return nestedObj;
    }

    private static string ResolveExistingJsonKeyOrCamelCase(JsonObject obj, string clrPropName)
    {
        foreach (KeyValuePair<string, JsonNode?> kvp in obj)
        {
            if (string.Equals(kvp.Key, clrPropName, StringComparison.OrdinalIgnoreCase))
            {
                return kvp.Key;
            }
        }

        return char.ToLowerInvariant(clrPropName[0]) + clrPropName[1..];
    }

    private static JsonNode CreateTypedJsonValue(string rawValue, Type? clrType)
    {
        Type? underlying = clrType is null ? null : Nullable.GetUnderlyingType(clrType) ?? clrType;
        string trimmed = rawValue?.Trim() ?? string.Empty;

        if (underlying is not null && underlying.IsEnum)
        {
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long enumNum))
            {
                return JsonValue.Create(enumNum);
            }

            if (!string.IsNullOrEmpty(trimmed) && Enum.TryParse(underlying, trimmed, ignoreCase: true, out object? parsedEnum))
            {
                return JsonValue.Create(Convert.ToInt64(parsedEnum, CultureInfo.InvariantCulture));
            }

            return JsonValue.Create(0);
        }

        if (underlying == typeof(int))
        {
            return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i32)
                ? JsonValue.Create(i32)
                : JsonValue.Create(0);
        }

        if (underlying == typeof(long))
        {
            return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i64)
                ? JsonValue.Create(i64)
                : JsonValue.Create(0L);
        }

        if (underlying == typeof(short))
        {
            return short.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out short i16)
                ? JsonValue.Create(i16)
                : JsonValue.Create((short)0);
        }

        if (underlying == typeof(byte))
        {
            return byte.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte u8)
                ? JsonValue.Create(u8)
                : JsonValue.Create((byte)0);
        }

        if (underlying == typeof(uint))
        {
            return uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint u32)
                ? JsonValue.Create(u32)
                : JsonValue.Create(0U);
        }

        if (underlying == typeof(ulong))
        {
            return ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong u64)
                ? JsonValue.Create(u64)
                : JsonValue.Create(0UL);
        }

        if (underlying == typeof(decimal))
        {
            return decimal.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out decimal dec)
                ? JsonValue.Create(dec)
                : JsonValue.Create(0m);
        }

        if (underlying == typeof(double))
        {
            return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double dbl)
                ? JsonValue.Create(dbl)
                : JsonValue.Create(0d);
        }

        if (underlying == typeof(float))
        {
            return float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out float flt)
                ? JsonValue.Create(flt)
                : JsonValue.Create(0f);
        }

        if (underlying == typeof(bool))
        {
            bool b = string.Equals(trimmed, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase);
            return JsonValue.Create(b);
        }

        if (underlying == typeof(DateTime))
        {
            // SQLite stores DateTime as "YYYY-MM-DD HH:MM:SS" (space separator), which System.Text.Json
            // rejects with HTTP 400. Always normalize to strict ISO-8601 UTC.
            return DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime dt)
                ? JsonValue.Create(dt.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))
                : JsonValue.Create("2026-01-01T00:00:00Z");
        }

        if (underlying == typeof(DateTimeOffset))
        {
            return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto)
                ? JsonValue.Create(dto.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))
                : JsonValue.Create("2026-01-01T00:00:00Z");
        }

        if (underlying == typeof(DateOnly))
        {
            return DateOnly.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly dOnly)
                ? JsonValue.Create(dOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                : JsonValue.Create("2026-01-01");
        }

        if (underlying == typeof(Guid))
        {
            return Guid.TryParse(trimmed, out Guid g)
                ? JsonValue.Create(g.ToString("D"))
                : JsonValue.Create(Guid.Empty.ToString("D"));
        }

        if (underlying is null && long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long inferredInt))
        {
            return JsonValue.Create(inferredInt);
        }

        return JsonValue.Create(rawValue ?? string.Empty);
    }

    private static string BuildDistinctMutatedString(string original)
    {
        const string suffix = "-bola";
        if (original.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return original[..^suffix.Length] + "-mut";
        }

        return original.Length > 40 ? original[..40] + suffix : original + suffix;
    }

    private static bool TryFindColumnValueInSnapshot(FlowEntityRowSnapshot snapshot, string propName, out string? value)
    {
        value = null;
        if (snapshot.ColumnValues.TryGetValue(propName, out string? exact))
        {
            value = exact;
            return true;
        }

        string normProp = SecurityEntityOwnershipResolver.NormalizeIdentifier(propName);
        foreach (KeyValuePair<string, string?> kvp in snapshot.ColumnValues)
        {
            if (string.Equals(SecurityEntityOwnershipResolver.NormalizeIdentifier(kvp.Key), normProp, StringComparison.OrdinalIgnoreCase))
            {
                value = kvp.Value;
                return true;
            }
        }

        return false;
    }

    private static bool TryFindLiveVictimPkByStem(
        string stem,
        Dictionary<string, string> allLiveVictimPksByTable,
        out string? pkValue)
    {
        pkValue = null;
        if (allLiveVictimPksByTable.TryGetValue(stem, out string? exact))
        {
            pkValue = exact;
            return true;
        }

        foreach (KeyValuePair<string, string> kvp in allLiveVictimPksByTable)
        {
            string normTableStem = NormalizeJoinedStem(kvp.Key);
            string strippedTableStem = StripGenericUserPrefixStem(normTableStem);
            if (string.Equals(stem, normTableStem, StringComparison.OrdinalIgnoreCase)
                || string.Equals(stem, strippedTableStem, StringComparison.OrdinalIgnoreCase))
            {
                pkValue = kvp.Value;
                return true;
            }
        }

        return false;
    }

    private static EntityRowOwnerResolution BuildPreResolvedModelOwner(
        DirectOwnershipProbeTarget target,
        UserOwnedTargetRowSample victimRow)
    {
        if (target.TargetValueKind == DirectOwnershipTargetValueKind.MembershipEntityPrimaryKey
            && target.MembershipTableInfo is not null)
        {
            int effectiveHops = Math.Clamp(target.MembershipTableInfo.DepthFromMembershipRoot + 1, 1, 4);
            return new EntityRowOwnerResolution(
                Kind: EntityRowOwnerKind.UserOwned,
                OwnerUserId: victimRow.OwnerUserId,
                HopCount: effectiveHops,
                ResolutionPath: $"EfModelMembershipJoin:{target.MembershipTableInfo.MembershipJoin.JoinTableName}->{victimRow.TableInfo.TableName}(depth={target.MembershipTableInfo.DepthFromMembershipRoot})",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }

        string path = victimRow.TableInfo.UserOwnershipHopCount == 1 && victimRow.TableInfo.DirectUserFkColumns.Count > 0
            ? $"EfModelDirectFk:{victimRow.TableInfo.TableName}.{victimRow.TableInfo.DirectUserFkColumns[0]}"
            : $"EfModelFkChain:{victimRow.TableInfo.TableName}(hops={victimRow.TableInfo.UserOwnershipHopCount})";

        return new EntityRowOwnerResolution(
            Kind: EntityRowOwnerKind.UserOwned,
            OwnerUserId: victimRow.OwnerUserId,
            HopCount: victimRow.TableInfo.UserOwnershipHopCount,
            ResolutionPath: path,
            InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
    }

    private static List<string> GetTruthyEfBooleanColumns(FlowEntityRowSnapshot row, TableUserOwnershipInfo tableInfo)
    {
        List<string> truthy = [];
        IReadOnlyList<string>? boolCols = tableInfo.BooleanColumnNames;
        if (boolCols is null || boolCols.Count == 0)
        {
            return truthy;
        }

        foreach (string boolCol in boolCols)
        {
            if (TryFindColumnValueInSnapshot(row, boolCol, out string? val)
                && (string.Equals(val, "1", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase)))
            {
                truthy.Add(boolCol);
            }
        }

        return truthy;
    }

    private static int CountTruthyEfBooleanFlagColumns(UserOwnedTargetRowSample sample)
        => GetTruthyEfBooleanColumns(sample.Snapshot, sample.TableInfo).Count;

    private static HashSet<string> CollectDistinctiveRowValues(IReadOnlyList<UserOwnedTargetRowSample> rows)
    {
        HashSet<string> values = new(StringComparer.OrdinalIgnoreCase);
        foreach (UserOwnedTargetRowSample row in rows)
        {
            foreach (KeyValuePair<string, string?> kvp in row.Snapshot.ColumnValues)
            {
                if (kvp.Value is not null && IsDistinctiveDisclosureColumnValue(kvp.Key, kvp.Value, row.PrimaryKeyColumn))
                {
                    values.Add(kvp.Value.Trim());
                }
            }
        }

        return values;
    }

    private static bool IsDistinctiveDisclosureColumnValue(string columnName, string? value, string pkColumn)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (string.Equals(columnName, pkColumn, StringComparison.OrdinalIgnoreCase)
            || DirectOwnershipAuditOrVolatileColumnNames.Contains(columnName))
        {
            return false;
        }

        string trimmed = value.Trim();
        if (trimmed.Length < 4)
        {
            return false;
        }

        if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num)
            && Math.Abs(num) < 100000)
        {
            return false;
        }

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="responseBody"/> is solely a single boolean value
    /// (bare <c>true</c>/<c>false</c> or wrapped in a single-level standard result envelope such as
    /// <c>{"result": true}</c> with no other substantive fields). Single-boolean flags disclose no victim row values
    /// or user PII and are therefore capped at <see cref="MSecuritySeverity.Medium"/> (while user counts/dates remain <see cref="MSecuritySeverity.High"/>).
    /// </summary>
    private bool IsSingleBooleanResponse(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        string trimmed = responseBody.Trim();
        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement current = doc.RootElement;
            if (current.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return true;
            }

            if (current.ValueKind == JsonValueKind.Object)
            {
                foreach (string key in new[] { "result", "data", "value", "payload" })
                {
                    foreach (JsonProperty prop in current.EnumerateObject())
                    {
                        if (prop.Name.Equals(key, StringComparison.OrdinalIgnoreCase)
                            && prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }
        catch (JsonException ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Non-JSON body in IsSingleBooleanResponse: {Message}",
                ex.Message);
            return false;
        }
    }

    private bool IsSingleScalarNumberResponse(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        string trimmed = responseBody.Trim();
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            || double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            return true;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement current = doc.RootElement;
            if (current.ValueKind == JsonValueKind.Number)
            {
                return true;
            }

            if (current.ValueKind == JsonValueKind.Object)
            {
                foreach (string key in new[] { "result", "data", "value", "payload" })
                {
                    foreach (JsonProperty prop in current.EnumerateObject())
                    {
                        if (prop.Name.Equals(key, StringComparison.OrdinalIgnoreCase)
                            && prop.Value.ValueKind == JsonValueKind.Number)
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }
        catch (JsonException ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Non-JSON body in IsSingleScalarNumberResponse: {Message}",
                ex.Message);
            return false;
        }
    }

    private static void HydrateSiblingEntityIdQueryParameters(
        MApiSecurityEndpointNode endpoint,
        FlowEntityRowSnapshot liveBeforeRow,
        Dictionary<string, string> allLiveVictimPksByTable,
        Dictionary<string, string> overrides)
    {
        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            if (overrides.ContainsKey(param.Name)
                || !IsEntityIdParameterName(param.Name)
                || DirectOwnershipNonEntityIdParameterNames.Contains(param.Name))
            {
                continue;
            }

            bool isQueryOrImplicit = string.Equals(param.Source, "Query", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(param.Source);
            if (!isQueryOrImplicit)
            {
                continue;
            }

            if (TryFindColumnValueInSnapshot(liveBeforeRow, param.Name, out string? rowVal)
                && !string.IsNullOrWhiteSpace(rowVal))
            {
                overrides[param.Name] = rowVal.Trim();
                continue;
            }

            string stem = ExtractEntityStemFromParameterName(param.Name);
            if (string.IsNullOrWhiteSpace(stem))
            {
                continue;
            }

            if (allLiveVictimPksByTable.TryGetValue(stem, out string? directPk)
                || allLiveVictimPksByTable.TryGetValue(stem + "s", out directPk))
            {
                overrides[param.Name] = directPk;
                continue;
            }

            // Suffix match for prefixed entity ID parameters such as currentChapterId -> chapter, targetSeriesId -> series.
            foreach (KeyValuePair<string, string> kvp in allLiveVictimPksByTable)
            {
                string tableNorm = SecurityEntityOwnershipResolver.NormalizeIdentifier(kvp.Key);
                if (tableNorm.Length >= 4
                    && (stem.EndsWith(tableNorm, StringComparison.OrdinalIgnoreCase)
                        || (tableNorm.EndsWith('s') && tableNorm.Length >= 5
                            && stem.EndsWith(tableNorm[..^1], StringComparison.OrdinalIgnoreCase))))
                {
                    overrides[param.Name] = kvp.Value;
                    break;
                }
            }
        }
    }

    private static bool HasExclusiveCallerFilterOnQueriedUserOwnedTable(
        IReadOnlyList<SqlStatementEvidenceRecord> sqlStatements,
        SecurityEntityOwnershipResolver ownershipResolver,
        string callerUserId,
        HashSet<string> callerIdentityTokens,
        out string? matchedTableName)
    {
        matchedTableName = null;
        if (sqlStatements.Count == 0)
        {
            return false;
        }

        HashSet<string> checkedTables = new(StringComparer.OrdinalIgnoreCase);
        foreach (SqlStatementEvidenceRecord stmt in sqlStatements)
        {
            if (!stmt.IsProbeAttributed || !string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            IEnumerable<string> tables = stmt.TablesReferenced.Count > 0
                ? stmt.TablesReferenced
                : string.IsNullOrWhiteSpace(stmt.TableName) ? [] : [stmt.TableName];
            foreach (string rawTable in tables)
            {
                if (!checkedTables.Add(rawTable))
                {
                    continue;
                }

                TableUserOwnershipInfo? info = ownershipResolver.GetTableOwnership(rawTable);
                if (info is null || info.IsUserTable || info.IsRbacTable || !info.HasUserOwnershipPath)
                {
                    continue;
                }

                if (ownershipResolver.HasExclusiveCallerOwnerFilterWithoutOr(
                    info.TableName,
                    sqlStatements,
                    callerUserId,
                    callerIdentityTokens))
                {
                    matchedTableName = info.TableName;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="responseBody"/> is a non-empty JSON array of small
    /// enum/lookup option descriptors (e.g. <c>[{"value":0,"title":"Unknown"}]</c>) carrying only a code/value and
    /// display label, with zero entity IDs, counts, dates, or user-specific fields.
    /// </summary>
    private bool IsPlainStringJsonOrTextResponse(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return true;
        }

        string trimmed = responseBody.Trim();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            return doc.RootElement.ValueKind == JsonValueKind.String;
        }
        catch (JsonException ex)
        {
            // Non-JSON plain text (e.g. "Updated", "OK") is a plain status string.
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Non-JSON plain text body in IsPlainStringJsonOrTextResponse: {Message}",
                ex.Message);
            return true;
        }
    }

    private bool IsEnumOrLookupOptionListResponse(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody.Trim());
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            {
                return false;
            }

            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                int propCount = 0;
                bool hasValue = false;
                bool hasLabel = false;
                foreach (JsonProperty prop in item.EnumerateObject())
                {
                    propCount++;
                    if (propCount > 3)
                    {
                        return false;
                    }

                    if (prop.Name.Equals("value", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.Equals("key", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.Equals("code", StringComparison.OrdinalIgnoreCase))
                    {
                        if (prop.Value.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                        {
                            hasValue = true;
                            continue;
                        }

                        return false;
                    }

                    if (prop.Name.Equals("title", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.Equals("name", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.Equals("label", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.Equals("description", StringComparison.OrdinalIgnoreCase))
                    {
                        if (prop.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null)
                        {
                            hasLabel = true;
                            continue;
                        }

                        return false;
                    }

                    return false;
                }

                if (!hasValue || !hasLabel)
                {
                    return false;
                }
            }

            return true;
        }
        catch (JsonException ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Non-JSON body in IsEnumOrLookupOptionListResponse: {Message}",
                ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when the response payload contains ONLY scalar primitives (numbers, booleans,
    /// dates/timestamps) or a JSON object/array whose leaf values are solely numbers/booleans/timestamps with zero
    /// non-timestamp domain text values (for example page/time counts or a single date). Such disclosures are capped
    /// at <see cref="MSecuritySeverity.High"/> rather than <see cref="MSecuritySeverity.Critical"/>.
    /// </summary>
    private static bool IsMetadataOrAggregateOnlyResponse(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return true;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            return !JsonElementContainsSubstantiveDomainString(doc.RootElement);
        }
        catch (JsonException)
        {
            string trimmed = responseBody.Trim().Trim('"');
            return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
                || DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
        }
    }

    private static bool JsonElementContainsSubstantiveDomainString(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
            {
                string? s = element.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(s) || s.Length < 2)
                {
                    return false;
                }

                if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    || double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                {
                    return false;
                }

                return true;
            }

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    if (JsonElementContainsSubstantiveDomainString(item))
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

                    if (JsonElementContainsSubstantiveDomainString(prop.Value))
                    {
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    /// <summary>
    /// Normalized view of everything sent in an HTTP probe request (route, query string, JSON/text body, and headers)
    /// used to enforce the request-echo exclusion rule: a value counts as disclosed ONLY if it did NOT appear in the
    /// request sent by the scanner.
    /// </summary>
    internal sealed class RequestEchoContext
    {
        public string? RequestUri { get; }
        public string? DecodedRequestUri { get; }
        public string? RequestBody { get; }
        public string? DecodedRequestBody { get; }
        public HashSet<string> RequestBodyScalarLeaves { get; }
        public IReadOnlyList<string> RequestHeaderValues { get; }
        public IReadOnlyList<string> DecodedRequestHeaderValues { get; }

        public RequestEchoContext(
            string? requestUri,
            string? requestBody,
            IReadOnlyList<string>? requestHeaderValues,
            ILogger<StatefulCrudAttackRunner>? logger = null)
        {
            RequestUri = string.IsNullOrWhiteSpace(requestUri) ? null : requestUri;
            DecodedRequestUri = RequestUri is not null ? SafeUrlDecode(RequestUri, logger) : null;
            RequestBody = string.IsNullOrWhiteSpace(requestBody) ? null : requestBody;
            DecodedRequestBody = RequestBody is not null && RequestBody.Contains('%', StringComparison.Ordinal)
                ? SafeUrlDecode(RequestBody, logger)
                : null;
            RequestBodyScalarLeaves = ExtractRequestBodyScalarLeaves(RequestBody, logger);

            if (requestHeaderValues is { Count: > 0 })
            {
                List<string> raw = [];
                List<string> decoded = [];
                foreach (string hv in requestHeaderValues)
                {
                    if (string.IsNullOrWhiteSpace(hv))
                    {
                        continue;
                    }

                    raw.Add(hv);
                    string dec = SafeUrlDecode(hv, logger);
                    if (!string.Equals(dec, hv, StringComparison.Ordinal))
                    {
                        decoded.Add(dec);
                    }
                }

                RequestHeaderValues = raw;
                DecodedRequestHeaderValues = decoded;
            }
            else
            {
                RequestHeaderValues = [];
                DecodedRequestHeaderValues = [];
            }
        }

        private static string SafeUrlDecode(string input, ILogger<StatefulCrudAttackRunner>? logger)
        {
            try
            {
                string unescaped = Uri.UnescapeDataString(input);
                if (unescaped.Contains('+', StringComparison.Ordinal))
                {
                    return System.Net.WebUtility.UrlDecode(input);
                }

                return unescaped;
            }
            catch (UriFormatException ex)
            {
                logger?.Debug(
                    "[StatefulCrudAttackRunner.RequestEchoContext] Uri.UnescapeDataString failed ({Message}); falling back to WebUtility.UrlDecode.",
                    ex.Message);
                return System.Net.WebUtility.UrlDecode(input);
            }
        }

        private static HashSet<string> ExtractRequestBodyScalarLeaves(string? body, ILogger<StatefulCrudAttackRunner>? logger)
        {
            HashSet<string> leaves = new(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(body))
            {
                return leaves;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                CollectJsonScalarLeaves(doc.RootElement, leaves);
            }
            catch (JsonException ex)
            {
                // Non-JSON body (e.g. form/plain text) is still checked via raw/decoded substring matching.
                logger?.Debug(
                    "[StatefulCrudAttackRunner.RequestEchoContext] Non-JSON request body skipped for leaf extraction: {Message}",
                    ex.Message);
            }

            return leaves;
        }

        private static void CollectJsonScalarLeaves(JsonElement element, HashSet<string> leaves)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                {
                    string? s = element.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s))
                    {
                        leaves.Add(s);
                    }

                    break;
                }

                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                {
                    string raw = element.GetRawText().Trim();
                    if (!string.IsNullOrEmpty(raw))
                    {
                        leaves.Add(raw);
                    }

                    break;
                }

                case JsonValueKind.Array:
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        CollectJsonScalarLeaves(item, leaves);
                    }

                    break;

                case JsonValueKind.Object:
                    foreach (JsonProperty prop in element.EnumerateObject())
                    {
                        CollectJsonScalarLeaves(prop.Value, leaves);
                    }

                    break;
            }
        }
    }

    private static RequestEchoContext CreateRequestEchoContext(
        ProbeExecutionOutcome outcome,
        ILogger<StatefulCrudAttackRunner>? logger = null)
    {
        string? uri = !string.IsNullOrWhiteSpace(outcome.SentRequestUri)
            ? outcome.SentRequestUri
            : outcome.ResolvedRoute;
        IReadOnlyList<string>? headers = outcome.SentRequestHeaderValues is { Count: > 0 }
            ? outcome.SentRequestHeaderValues
            : !string.IsNullOrWhiteSpace(outcome.AppliedHeaders)
                ? [outcome.AppliedHeaders]
                : null;
        return new RequestEchoContext(uri, outcome.SentRequestBody, headers, logger);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="candidateValue"/> appeared anywhere in the request
    /// (route, query string, body, or headers — raw, URL-encoded/decoded, or JSON-unescaped).
    /// Such values are request echoes, never proof of victim data disclosure.
    /// </summary>
    internal static bool AppearsInRequest(string? candidateValue, RequestEchoContext? requestContext)
    {
        if (requestContext is null || string.IsNullOrWhiteSpace(candidateValue))
        {
            return false;
        }

        string trimmed = candidateValue.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        // 1. JSON scalar leaves parsed from request body (handles JSON escapes and exact scalar matches of any length).
        if (requestContext.RequestBodyScalarLeaves.Contains(trimmed))
        {
            return true;
        }

        foreach (string leaf in requestContext.RequestBodyScalarLeaves)
        {
            if (trimmed.Length >= 3 && leaf.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // 2. Request URI (route + query string, raw / URL-decoded / URL-encoded candidate).
        if (!string.IsNullOrEmpty(requestContext.RequestUri))
        {
            if (requestContext.RequestUri.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(requestContext.DecodedRequestUri)
                && requestContext.DecodedRequestUri.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string escaped = Uri.EscapeDataString(trimmed);
            if (!string.Equals(escaped, trimmed, StringComparison.OrdinalIgnoreCase)
                && requestContext.RequestUri.Contains(escaped, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // 3. Raw / decoded request body.
        if (!string.IsNullOrEmpty(requestContext.RequestBody))
        {
            if (requestContext.RequestBody.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(requestContext.DecodedRequestBody)
                && requestContext.DecodedRequestBody.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // 4. Request headers (raw and URL-decoded).
        foreach (string headerVal in requestContext.RequestHeaderValues)
        {
            if (headerVal.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (string decodedHeaderVal in requestContext.DecodedRequestHeaderValues)
        {
            if (decodedHeaderVal.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool ContainsVictimRowDisclosure(
        string? responseBody,
        FlowEntityRowSnapshot victimSnapshot,
        string pkColumn,
        string pkValue,
        HashSet<string> attackerOwnValues,
        out string disclosureProof,
        RequestEchoContext? requestEchoContext = null)
    {
        disclosureProof = string.Empty;
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        // 1. Check distinctive victim column strings (title, name, notes, token, GUID, etc.) absent from attacker's own rows
        //    and absent from the request itself (request-echo exclusion rule).
        foreach (KeyValuePair<string, string?> kvp in victimSnapshot.ColumnValues)
        {
            if (kvp.Value is null || !IsDistinctiveDisclosureColumnValue(kvp.Key, kvp.Value, pkColumn))
            {
                continue;
            }

            string trimmed = kvp.Value.Trim();
            if (attackerOwnValues.Contains(trimmed))
            {
                continue;
            }

            if (AppearsInRequest(trimmed, requestEchoContext))
            {
                continue;
            }

            if (responseBody.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                disclosureProof = $"VictimColumnValueDisclosed({victimSnapshot.TableName}.{kvp.Key})";
                return true;
            }
        }

        // 2. Check structured JSON object matching BOTH victim's PK property AND at least one other victim column key/value
        //    that did NOT appear in the request.
        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            if (JsonElementContainsVictimRowObject(doc.RootElement, victimSnapshot, pkColumn, pkValue, requestEchoContext))
            {
                disclosureProof = $"VictimJsonObjectMatched({victimSnapshot.TableName}.{pkColumn}={pkValue})";
                return true;
            }
        }
        catch (JsonException)
        {
            // Non-JSON payload already checked by distinctive string match above.
        }

        return false;
    }

    private static bool JsonElementContainsVictimRowObject(
        JsonElement element,
        FlowEntityRowSnapshot victimSnapshot,
        string pkColumn,
        string pkValue,
        RequestEchoContext? requestEchoContext)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (JsonElementContainsVictimRowObject(item, victimSnapshot, pkColumn, pkValue, requestEchoContext))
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

        bool pkMatched = false;
        int secondaryMatches = 0;

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                if (JsonElementContainsVictimRowObject(prop.Value, victimSnapshot, pkColumn, pkValue, requestEchoContext))
                {
                    return true;
                }

                continue;
            }

            string? jsonScalar = prop.Value.ValueKind == JsonValueKind.String
                ? prop.Value.GetString()?.Trim()
                : prop.Value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False
                    ? prop.Value.GetRawText().Trim()
                    : null;

            if (string.IsNullOrWhiteSpace(jsonScalar))
            {
                continue;
            }

            if ((string.Equals(prop.Name, pkColumn, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(prop.Name, "id", StringComparison.OrdinalIgnoreCase))
                && string.Equals(jsonScalar, pkValue, StringComparison.OrdinalIgnoreCase))
            {
                pkMatched = true;
                continue;
            }

            if (TryFindColumnValueInSnapshot(victimSnapshot, prop.Name, out string? dbVal)
                && !string.IsNullOrWhiteSpace(dbVal)
                && string.Equals(jsonScalar, dbVal.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                string trimmedDbVal = dbVal.Trim();
                // Request-echo exclusion: values sent in the request (or trivial default scalars "0"/"false" when a
                // request body was sent, which model-binders materialize on echoed DTOs) do not prove disclosure.
                if (requestEchoContext is not null)
                {
                    if (AppearsInRequest(trimmedDbVal, requestEchoContext))
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(requestEchoContext.RequestBody)
                        && (string.Equals(trimmedDbVal, "0", StringComparison.Ordinal)
                            || string.Equals(trimmedDbVal, "false", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                }

                secondaryMatches++;
            }
        }

        return pkMatched && secondaryMatches >= 1;
    }

    private static TableUserOwnershipInfo? FindUserOwnedTableQueriedForVictim(
        IReadOnlyList<SqlStatementEvidenceRecord> statements,
        HashSet<string> distinctVictimTokens,
        HashSet<string> distinctAttackerTokens,
        SecurityEntityOwnershipResolver ownershipResolver,
        out bool onlyFilteredToAttacker)
    {
        onlyFilteredToAttacker = false;
        bool sawAnyAttackerFilteredSelect = false;

        foreach (SqlStatementEvidenceRecord stmt in statements)
        {
            if (!stmt.IsProbeAttributed
                || !string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase)
                || stmt.RowsReturned == 0)
            {
                continue;
            }

            TableUserOwnershipInfo? tableInfo = ResolveFirstUserOwnedTableInStatement(stmt, ownershipResolver);
            if (tableInfo is null)
            {
                continue;
            }

            bool boundVictimOwner = stmt.WherePredicates.Any(p =>
                !p.IsEmptyOrNull
                && !string.IsNullOrWhiteSpace(p.Value)
                && distinctVictimTokens.Contains(p.Value.Trim()));

            if (boundVictimOwner)
            {
                return tableInfo;
            }

            bool boundAttackerOwner = stmt.WherePredicates.Any(p =>
                !p.IsEmptyOrNull
                && !string.IsNullOrWhiteSpace(p.Value)
                && distinctAttackerTokens.Contains(p.Value.Trim()));

            if (boundAttackerOwner)
            {
                sawAnyAttackerFilteredSelect = true;
            }
        }

        onlyFilteredToAttacker = sawAnyAttackerFilteredSelect;
        return null;
    }

    private static TableUserOwnershipInfo? ResolveFirstUserOwnedTableInStatement(
        SqlStatementEvidenceRecord stmt,
        SecurityEntityOwnershipResolver ownershipResolver)
    {
        if (!string.IsNullOrWhiteSpace(stmt.TableName))
        {
            TableUserOwnershipInfo? info = ownershipResolver.GetTableOwnership(stmt.TableName);
            if (info is not null && !info.IsUserTable && !info.IsRbacTable && info.UserOwnershipHopCount is >= 1 and <= 4)
            {
                return info;
            }
        }

        foreach (string referenced in stmt.TablesReferenced)
        {
            TableUserOwnershipInfo? info = ownershipResolver.GetTableOwnership(referenced);
            if (info is not null && !info.IsUserTable && !info.IsRbacTable && info.UserOwnershipHopCount is >= 1 and <= 4)
            {
                return info;
            }
        }

        return null;
    }

    private static bool DidSelectTouchTableOrChainAllowingZeroRows(
        IReadOnlyList<SqlStatementEvidenceRecord> statements,
        TableUserOwnershipInfo tableInfo,
        SecurityEntityOwnershipResolver ownershipResolver)
    {
        HashSet<string> chainTables = CollectOwnershipChainAndDescendants(tableInfo, ownershipResolver, out _);
        foreach (SqlStatementEvidenceRecord stmt in statements)
        {
            if (!stmt.IsProbeAttributed
                || !string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(stmt.TableName)
                && chainTables.Contains(SecurityEntityOwnershipResolver.NormalizeIdentifier(stmt.TableName)))
            {
                return true;
            }

            if (stmt.TablesReferenced.Any(t => chainTables.Contains(SecurityEntityOwnershipResolver.NormalizeIdentifier(t))))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DidSelectTouchOwnershipChain(
        IReadOnlyList<SqlStatementEvidenceRecord> statements,
        TableUserOwnershipInfo tableInfo,
        SecurityEntityOwnershipResolver ownershipResolver,
        out HashSet<string> touchedChainTables,
        out HashSet<string> touchedDescendantTables)
    {
        touchedChainTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        touchedDescendantTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> chainTables = CollectOwnershipChainAndDescendants(tableInfo, ownershipResolver, out HashSet<string> descendantTables);

        foreach (SqlStatementEvidenceRecord stmt in statements)
        {
            if (!stmt.IsProbeAttributed
                || !string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase)
                || stmt.RowsReturned == 0)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(stmt.TableName))
            {
                string normMain = SecurityEntityOwnershipResolver.NormalizeIdentifier(stmt.TableName);
                if (chainTables.Contains(normMain))
                {
                    touchedChainTables.Add(normMain);
                    if (descendantTables.Contains(normMain))
                    {
                        touchedDescendantTables.Add(normMain);
                    }
                }
            }

            foreach (string referenced in stmt.TablesReferenced)
            {
                string normRef = SecurityEntityOwnershipResolver.NormalizeIdentifier(referenced);
                if (chainTables.Contains(normRef))
                {
                    touchedChainTables.Add(normRef);
                    if (descendantTables.Contains(normRef))
                    {
                        touchedDescendantTables.Add(normRef);
                    }
                }
            }
        }

        return touchedChainTables.Count > 0;
    }

    private static HashSet<string> CollectOwnershipChainAndDescendants(
        TableUserOwnershipInfo tableInfo,
        SecurityEntityOwnershipResolver ownershipResolver,
        out HashSet<string> descendantTables)
    {
        HashSet<string> chainTables = new(StringComparer.OrdinalIgnoreCase)
        {
            tableInfo.NormalizedTableName
        };

        foreach (EntityOwnershipFkHop hop in tableInfo.OwnershipChainToUser)
        {
            chainTables.Add(SecurityEntityOwnershipResolver.NormalizeIdentifier(hop.TableName));
            chainTables.Add(SecurityEntityOwnershipResolver.NormalizeIdentifier(hop.PrincipalTableName));
        }

        descendantTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (TableUserOwnershipInfo candidate in ownershipResolver.GetAllUserOwnedTables())
        {
            if (string.Equals(candidate.NormalizedTableName, tableInfo.NormalizedTableName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (candidate.OwnershipChainToUser.Any(h =>
                string.Equals(SecurityEntityOwnershipResolver.NormalizeIdentifier(h.PrincipalTableName), tableInfo.NormalizedTableName, StringComparison.OrdinalIgnoreCase)))
            {
                descendantTables.Add(candidate.NormalizedTableName);
                chainTables.Add(candidate.NormalizedTableName);
            }
        }

        foreach (MembershipTableOwnershipInfo mCand in ownershipResolver.GetAllMembershipScopedTables())
        {
            if (string.Equals(mCand.TableInfo.NormalizedTableName, tableInfo.NormalizedTableName, StringComparison.OrdinalIgnoreCase))
            {
                foreach (EntityOwnershipFkHop hop in mCand.ChainToMembershipRoot)
                {
                    chainTables.Add(SecurityEntityOwnershipResolver.NormalizeIdentifier(hop.TableName));
                    chainTables.Add(SecurityEntityOwnershipResolver.NormalizeIdentifier(hop.PrincipalTableName));
                }

                chainTables.Add(mCand.MembershipJoin.NormalizedJoinTableName);
                continue;
            }

            if (mCand.ChainToMembershipRoot.Any(h =>
                string.Equals(SecurityEntityOwnershipResolver.NormalizeIdentifier(h.PrincipalTableName), tableInfo.NormalizedTableName, StringComparison.OrdinalIgnoreCase)))
            {
                descendantTables.Add(mCand.TableInfo.NormalizedTableName);
                chainTables.Add(mCand.TableInfo.NormalizedTableName);
            }
        }

        // Also include direct EF Core FK dependent tables referencing this entity (for example AppUserChapterRating
        // referencing Chapter via ChapterId) so reads that return child rows of a restricted container are recognized.
        foreach (string dependentNormTable in ownershipResolver.GetDependentTablesWithForeignKeyTo(tableInfo.NormalizedTableName))
        {
            if (string.Equals(dependentNormTable, tableInfo.NormalizedTableName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            descendantTables.Add(dependentNormTable);
            chainTables.Add(dependentNormTable);
        }

        return chainTables;
    }

    private static bool AreNonEmptyJsonResponsesSubstantivelyEqual(string? ownerBody, string? attackerBody)
    {
        if (string.IsNullOrWhiteSpace(ownerBody) || string.IsNullOrWhiteSpace(attackerBody))
        {
            return false;
        }

        if (string.Equals(ownerBody.Trim(), attackerBody.Trim(), StringComparison.Ordinal))
        {
            return true;
        }

        try
        {
            JsonNode? ownerNode = JsonNode.Parse(ownerBody);
            JsonNode? attackerNode = JsonNode.Parse(attackerBody);
            if (ownerNode is null || attackerNode is null)
            {
                return false;
            }

            StripVolatileKeysRecursive(ownerNode);
            StripVolatileKeysRecursive(attackerNode);
            return string.Equals(ownerNode.ToJsonString(), attackerNode.ToJsonString(), StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void StripVolatileKeysRecursive(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            List<string> toRemove = [];
            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                if (VolatileResponseKeys.Contains(kvp.Key))
                {
                    toRemove.Add(kvp.Key);
                }
                else if (kvp.Value is not null)
                {
                    StripVolatileKeysRecursive(kvp.Value);
                }
            }

            foreach (string key in toRemove)
            {
                obj.Remove(key);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                if (item is not null)
                {
                    StripVolatileKeysRecursive(item);
                }
            }
        }
    }

    private static List<string> ComputeMutatedNonVolatileColumns(FlowEntityRowSnapshot beforeRow, FlowEntityRowSnapshot afterRow)
    {
        List<string> changed = [];
        foreach (KeyValuePair<string, string?> kvp in beforeRow.ColumnValues)
        {
            if (DirectOwnershipAuditOrVolatileColumnNames.Contains(kvp.Key))
            {
                continue;
            }

            afterRow.ColumnValues.TryGetValue(kvp.Key, out string? afterVal);
            if (!string.Equals(kvp.Value?.Trim(), afterVal?.Trim(), StringComparison.Ordinal))
            {
                changed.Add(kvp.Key);
            }
        }

        return changed;
    }

    private static bool IsDestructiveDirectOwnershipEndpoint(MApiSecurityEndpointNode endpoint)
    {
        if (IsDestructiveEndpoint(endpoint))
        {
            return true;
        }

        string routeAndAction = $"{endpoint.Transport.RouteTemplate} {endpoint.Transport.ActionMethodName}";
        return routeAndAction.Contains("delete", StringComparison.OrdinalIgnoreCase)
            || routeAndAction.Contains("remove", StringComparison.OrdinalIgnoreCase)
            || routeAndAction.Contains("purge", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEntityIdParameterName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        string trimmed = name.Trim();
        return string.Equals(trimmed, "id", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "ids", StringComparison.OrdinalIgnoreCase)
            || (trimmed.Length > 2 && trimmed.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
            || (trimmed.Length > 3 && trimmed.EndsWith("Ids", StringComparison.OrdinalIgnoreCase));
    }

    private static string ExtractEntityStemFromParameterName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || string.Equals(name, "$root", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        string trimmed = name.Trim();
        if (string.Equals(trimmed, "id", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "ids", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (trimmed.EndsWith("Ids", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 3)
        {
            return NormalizeJoinedStem(trimmed[..^3]);
        }

        if (trimmed.EndsWith("Id", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 2)
        {
            return NormalizeJoinedStem(trimmed[..^2]);
        }

        return NormalizeJoinedStem(trimmed);
    }

    private static bool TryInspectParameterIdType(string? typeName, out Type? scalarClrType, out bool isCollection)
    {
        scalarClrType = null;
        isCollection = false;

        if (string.IsNullOrWhiteSpace(typeName))
        {
            return true;
        }

        Type? resolved = EndpointPayloadSynthesizer.ResolveClrType(typeName);
        if (resolved is not null)
        {
            if (IsScalarIdClrType(resolved))
            {
                scalarClrType = Nullable.GetUnderlyingType(resolved) ?? resolved;
                return true;
            }

            if (TryGetCollectionElementType(resolved, out Type? elemType)
                && elemType is not null
                && IsScalarIdClrType(elemType))
            {
                scalarClrType = Nullable.GetUnderlyingType(elemType) ?? elemType;
                isCollection = true;
                return true;
            }

            return false;
        }

        string trimmed = typeName.Trim().TrimEnd('?');
        if (trimmed.Contains("Int32", StringComparison.OrdinalIgnoreCase) || string.Equals(trimmed, "int", StringComparison.OrdinalIgnoreCase))
        {
            scalarClrType = typeof(int);
            isCollection = trimmed.Contains("[]", StringComparison.Ordinal) || trimmed.Contains("List", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("Enumerable", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        if (trimmed.Contains("Int64", StringComparison.OrdinalIgnoreCase) || string.Equals(trimmed, "long", StringComparison.OrdinalIgnoreCase))
        {
            scalarClrType = typeof(long);
            isCollection = trimmed.Contains("[]", StringComparison.Ordinal) || trimmed.Contains("List", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("Enumerable", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        if (trimmed.Contains("Guid", StringComparison.OrdinalIgnoreCase))
        {
            scalarClrType = typeof(Guid);
            isCollection = trimmed.Contains("[]", StringComparison.Ordinal) || trimmed.Contains("List", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("Enumerable", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        if (trimmed.Contains("String", StringComparison.OrdinalIgnoreCase))
        {
            scalarClrType = typeof(string);
            isCollection = trimmed.Contains("[]", StringComparison.Ordinal) || trimmed.Contains("List", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("Enumerable", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        return false;
    }

    private static bool IsScalarIdClrType(Type type)
    {
        Type underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying == typeof(int)
            || underlying == typeof(long)
            || underlying == typeof(Guid)
            || underlying == typeof(string);
    }

    private static bool TryGetCollectionElementType(Type type, out Type? elementType)
    {
        elementType = null;
        if (type == typeof(string))
        {
            return false;
        }

        if (type.IsArray)
        {
            elementType = type.GetElementType();
            return elementType is not null;
        }

        if (type.IsGenericType)
        {
            Type genericDef = type.GetGenericTypeDefinition();
            if (genericDef == typeof(List<>)
                || genericDef == typeof(IList<>)
                || genericDef == typeof(ICollection<>)
                || genericDef == typeof(IEnumerable<>)
                || genericDef == typeof(IReadOnlyList<>)
                || genericDef == typeof(IReadOnlyCollection<>)
                || genericDef == typeof(HashSet<>))
            {
                elementType = type.GetGenericArguments()[0];
                return true;
            }
        }

        return false;
    }

    private static bool IsValueCompatibleWithParameterClrType(string pkValue, Type? scalarClrType)
    {
        if (scalarClrType is null || scalarClrType == typeof(string))
        {
            return !string.IsNullOrWhiteSpace(pkValue);
        }

        if (scalarClrType == typeof(int))
        {
            return int.TryParse(pkValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
        }

        if (scalarClrType == typeof(long))
        {
            return long.TryParse(pkValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
        }

        if (scalarClrType == typeof(Guid))
        {
            return Guid.TryParse(pkValue, out _);
        }

        return true;
    }

    private static HashSet<string> TokenizeEndpointRouteAndController(MApiSecurityEndpointNode endpoint)
    {
        HashSet<string> tokens = new(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate))
        {
            foreach (string rawSeg in endpoint.Transport.RouteTemplate.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (rawSeg.StartsWith('{') && rawSeg.EndsWith('}'))
                {
                    continue;
                }

                AddDomainTokens(rawSeg, tokens);
            }
        }

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.ControllerTypeName))
        {
            string controllerSimple = ExtractSimpleTypeName(endpoint.Transport.ControllerTypeName);
            if (controllerSimple.EndsWith("Controller", StringComparison.OrdinalIgnoreCase) && controllerSimple.Length > 10)
            {
                controllerSimple = controllerSimple[..^10];
            }

            AddDomainTokens(controllerSimple, tokens);
        }

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.ActionMethodName))
        {
            AddDomainTokens(endpoint.Transport.ActionMethodName, tokens);
        }

        tokens.ExceptWith(DirectOwnershipIgnoredRouteTokens);
        return tokens;
    }

    private static HashSet<string> StripGenericUserPrefixTokens(HashSet<string> tokens)
    {
        HashSet<string> stripped = new(
            tokens.Where(static t => !DirectOwnershipGenericUserPrefixTokens.Contains(t)),
            StringComparer.OrdinalIgnoreCase);
        return stripped.Count > 0 ? stripped : tokens;
    }

    private static HashSet<string> TokenizeAtomicIdentifier(string raw)
    {
        HashSet<string> tokens = new(StringComparer.OrdinalIgnoreCase);
        AddAtomicDomainTokens(raw, tokens);
        return tokens;
    }

    private static List<string> TokenizeOrderedAtomicWords(string raw)
    {
        List<string> words = [];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return words;
        }

        StringBuilder current = new();
        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            if (!char.IsLetterOrDigit(ch))
            {
                FlushOrderedWord(current, words);
                continue;
            }

            if (current.Length > 0 && char.IsUpper(ch) && char.IsLower(raw[i - 1]))
            {
                FlushOrderedWord(current, words);
            }

            current.Append(char.ToLowerInvariant(ch));
        }

        FlushOrderedWord(current, words);
        return words;
    }

    private static void FlushOrderedWord(StringBuilder sb, List<string> words)
    {
        if (sb.Length == 0)
        {
            return;
        }

        string token = SingularizeToken(sb.ToString());
        sb.Clear();
        if (token.Length >= 2)
        {
            words.Add(token);
        }
    }

    private static void AddAtomicDomainTokens(string raw, HashSet<string> target)
    {
        foreach (string word in TokenizeOrderedAtomicWords(raw))
        {
            target.Add(word);
        }
    }

    private static void AddDomainTokens(string raw, HashSet<string> target)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        AddAtomicDomainTokens(raw, target);

        string joined = NormalizeJoinedStem(raw);
        if (joined.Length >= 3)
        {
            target.Add(joined);
        }
    }

    private static string NormalizeJoinedStem(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        StringBuilder sb = new(raw.Length);
        foreach (char ch in raw)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return SingularizeToken(sb.ToString());
    }

    private static string StripGenericUserPrefixStem(string stem)
    {
        if (stem.StartsWith("appuser", StringComparison.OrdinalIgnoreCase) && stem.Length > 7)
        {
            return stem[7..];
        }

        if (stem.StartsWith("user", StringComparison.OrdinalIgnoreCase) && stem.Length > 4)
        {
            return stem[4..];
        }

        return stem;
    }

    private static string SingularizeToken(string token)
    {
        if (token.Length > 4 && token.EndsWith("ies", StringComparison.OrdinalIgnoreCase))
        {
            return token[..^3] + "y";
        }

        if (token.Length > 4 && token.EndsWith("es", StringComparison.OrdinalIgnoreCase)
            && (token.EndsWith("ses", StringComparison.OrdinalIgnoreCase)
                || token.EndsWith("ches", StringComparison.OrdinalIgnoreCase)
                || token.EndsWith("shes", StringComparison.OrdinalIgnoreCase)
                || token.EndsWith("xes", StringComparison.OrdinalIgnoreCase)))
        {
            return token[..^2];
        }

        if (token.Length > 3 && token.EndsWith('s') && !token.EndsWith("ss", StringComparison.OrdinalIgnoreCase))
        {
            return token[..^1];
        }

        return token;
    }

    private static string ExtractSimpleTypeName(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return string.Empty;
        }

        string cleaned = typeName.Trim();
        int comma = cleaned.IndexOf(',');
        if (comma > 0)
        {
            cleaned = cleaned[..comma];
        }

        int dot = cleaned.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < cleaned.Length)
        {
            cleaned = cleaned[(dot + 1)..];
        }

        int plus = cleaned.LastIndexOf('+');
        if (plus >= 0 && plus + 1 < cleaned.Length)
        {
            cleaned = cleaned[(plus + 1)..];
        }

        return cleaned;
    }

    private static readonly string[] FileMissingErrorIndicators =
    [
        "FileNotFoundException",
        "DirectoryNotFoundException",
        "Could not find file",
        "Could not find a part of the path",
        "File does not exist",
        "No such file or directory",
        "bad-copy-files",
        "EpubReader",
        "ZipArchive",
        "ArchiveService",
        "BookService",
        "ImageService",
        "System.IO.File",
        "IOException"
    ];

    private static readonly string[] SqlErrorIndicators =
    [
        "SqliteException",
        "SqlException",
        "PostgresException",
        "NpgsqlException",
        "MySqlException",
        "no such table",
        "no such column",
        "Invalid object name",
        "FOREIGN KEY constraint"
    ];

    internal static bool IsFileMissingOwnerBaselineError(
        int statusCode,
        string? responseBody,
        IReadOnlyList<MSecurityFinding>? capturedFindings,
        SecurityProbeCaptureScope? scope,
        MApiSecurityEndpointNode endpoint,
        SecurityEntityOwnershipResolver? ownershipResolver,
        bool liveEntityExistsInDb = false)
    {
        // Also classify HTTP 404 as OwnerBaselineFileMissing when the backing DB entity row IS confirmed present
        // (liveEntityExistsInDb == true) and the action is a file/image/cover/thumbnail endpoint (e.g. BaseApiController.PhysicalFile
        // returning 404 NotFound when File.Exists(path) is false).
        if (statusCode == (int)HttpStatusCode.NotFound && liveEntityExistsInDb)
        {
            string route = endpoint.Transport.RouteTemplate ?? string.Empty;
            string action = endpoint.Transport.ActionMethodName ?? string.Empty;
            string ctrl = endpoint.Transport.ControllerTypeName ?? string.Empty;
            bool looksLikeFileBackedRead = IsFileResultAction(endpoint)
                || route.Contains("cover", StringComparison.OrdinalIgnoreCase)
                || route.Contains("image", StringComparison.OrdinalIgnoreCase)
                || route.Contains("thumbnail", StringComparison.OrdinalIgnoreCase)
                || route.Contains("favicon", StringComparison.OrdinalIgnoreCase)
                || route.Contains("download", StringComparison.OrdinalIgnoreCase)
                || action.Contains("CoverImage", StringComparison.OrdinalIgnoreCase)
                || action.Contains("Thumbnail", StringComparison.OrdinalIgnoreCase)
                || ctrl.Contains("ImageController", StringComparison.OrdinalIgnoreCase);
            if (looksLikeFileBackedRead)
            {
                return true;
            }
        }

        if (statusCode < 500)
        {
            return false;
        }

        StringBuilder diagnosticText = new();
        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            diagnosticText.AppendLine(responseBody);
        }

        if (capturedFindings is not null)
        {
            foreach (MSecurityFinding f in capturedFindings)
            {
                if (!string.IsNullOrWhiteSpace(f.Message))
                {
                    diagnosticText.AppendLine(f.Message);
                }

                if (!string.IsNullOrWhiteSpace(f.Evidence))
                {
                    diagnosticText.AppendLine(f.Evidence);
                }
            }
        }

        string combined = diagnosticText.ToString();

        // Exclude database/SQL errors from being misclassified as missing backing files.
        foreach (string sqlIndicator in SqlErrorIndicators)
        {
            if (combined.Contains(sqlIndicator, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (string fileIndicator in FileMissingErrorIndicators)
        {
            if (combined.Contains(fileIndicator, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Secondary structural signal (for apps whose global exception middleware hides the stack trace,
        // or where an empty backing-file collection throws ArgumentOutOfRangeException on .Files[0]):
        // the endpoint returns a FileResult or its SQL queried a mapped entity table with a FilePath/StoragePath column.
        if (IsFileResultAction(endpoint))
        {
            return true;
        }

        if (scope is not null
            && ownershipResolver is not null
            && DidSqlQueryFilePathTable(scope.ExecutedSqlStatements, ownershipResolver))
        {
            return true;
        }

        return false;
    }

    private static bool IsFileResultAction(MApiSecurityEndpointNode endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint.Transport.ControllerTypeName)
            || string.IsNullOrWhiteSpace(endpoint.Transport.ActionMethodName))
        {
            return false;
        }

        Type? ctrlType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.ControllerTypeName);
        if (ctrlType is null)
        {
            return false;
        }

        foreach (MethodInfo method in ctrlType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!string.Equals(method.Name, endpoint.Transport.ActionMethodName, StringComparison.Ordinal))
            {
                continue;
            }

            Type ret = method.ReturnType;
            if (ret.IsGenericType && ret.GetGenericTypeDefinition() == typeof(Task<>))
            {
                ret = ret.GetGenericArguments()[0];
            }

            if (typeof(Microsoft.AspNetCore.Mvc.FileResult).IsAssignableFrom(ret))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DidSqlQueryFilePathTable(
        IReadOnlyList<SqlStatementEvidenceRecord>? statements,
        SecurityEntityOwnershipResolver ownershipResolver)
    {
        if (statements is null || statements.Count == 0)
        {
            return false;
        }

        List<string> filePathTables = [];
        foreach (TableUserOwnershipInfo mapped in ownershipResolver.GetAllMappedTables())
        {
            Type? clrType = EndpointPayloadSynthesizer.ResolveClrType(mapped.EntityClrTypeName);
            if (clrType is null)
            {
                continue;
            }

            bool hasFilePathProp = clrType.GetProperties(BindingFlags.Public | BindingFlags.Instance).Any(static prop =>
                string.Equals(prop.Name, "FilePath", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "StoragePath", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "BlobPath", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "DiskPath", StringComparison.OrdinalIgnoreCase));
            if (hasFilePathProp)
            {
                filePathTables.Add(mapped.TableName);
            }
        }

        if (filePathTables.Count == 0)
        {
            return false;
        }

        foreach (SqlStatementEvidenceRecord stmt in statements)
        {
            string? cmdText = stmt.CommandText;
            if (!string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(cmdText))
            {
                continue;
            }

            foreach (string tableName in filePathTables)
            {
                if (cmdText.Contains(tableName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
