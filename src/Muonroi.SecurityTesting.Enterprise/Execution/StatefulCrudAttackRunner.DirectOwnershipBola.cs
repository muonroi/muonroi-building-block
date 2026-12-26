using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Options;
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
        BodyRootArray = 4
    }

    private sealed record DirectOwnershipParameterBinding(
        DirectOwnershipParameterTransport Transport,
        string ParameterName,
        Type? ScalarClrType,
        bool IsCollection);

    private sealed record DirectOwnershipProbeTarget(
        MApiSecurityEndpointNode Endpoint,
        DirectOwnershipParameterBinding Binding,
        TableUserOwnershipInfo TableInfo,
        int MatchScore,
        bool IsReadMethod,
        bool IsDestructiveAction);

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
        "LastModified",
        "LastModifiedUtc",
        "ModifiedAt",
        "ModifiedAtUtc",
        "UpdatedAt",
        "UpdatedAtUtc",
        "RowVersion",
        "ConcurrencyStamp",
        "Version",
        "LastActive",
        "LastActiveUtc"
    };

    /// <summary>
    /// Phase 3C (Aspect 2 — Step 3): EF Core model-driven direct-ownership intra-tenant BOLA (<c>MSEC103</c>,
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
        if (!ownershipResolver.HasDiscoveredUserTables)
        {
            return 0;
        }

        IReadOnlyList<TableUserOwnershipInfo> userOwnedTables = ownershipResolver.GetAllUserOwnedTables();
        if (userOwnedTables.Count == 0)
        {
            return 0;
        }

        MApiSecurityEndpointNode? authAnchorEndpoint = nonPublicEndpoints.FirstOrDefault();
        if (authAnchorEndpoint is null)
        {
            return 0;
        }

        (HashSet<string> distinctVictimTokens, HashSet<string> distinctAttackerTokens, string? primaryAttackerUserId) =
            await ResolveDistinctVictimAndAttackerTokensAsync(
                client,
                hostServices,
                authAnchorEndpoint,
                authAdapter,
                cfg,
                runState,
                ownershipResolver,
                cancellationToken);

        if (distinctVictimTokens.Count == 0 || distinctAttackerTokens.Count == 0 || string.IsNullOrWhiteSpace(primaryAttackerUserId))
        {
            return 0;
        }

        IReadOnlyList<UserOwnedTargetRowSample> discoveredVictimRows = await ownershipResolver.ReadUserOwnedVictimRowsAsync(
            hostServices,
            distinctVictimTokens,
            distinctAttackerTokens,
            maxRowsPerTable: DirectOwnershipMaxVictimRowsPerTable,
            cancellationToken: cancellationToken);

        if (discoveredVictimRows.Count == 0)
        {
            return 0;
        }

        // Also harvest Attacker B's own row values so read disclosure checks never mistake Attacker B's own
        // values (or shared strings present in both users' rows) for leaked Victim A data.
        IReadOnlyList<UserOwnedTargetRowSample> discoveredAttackerRows = await ownershipResolver.ReadUserOwnedVictimRowsAsync(
            hostServices,
            distinctAttackerTokens,
            distinctVictimTokens,
            maxRowsPerTable: DirectOwnershipMaxVictimRowsPerTable,
            cancellationToken: cancellationToken);

        HashSet<string> attackerOwnDistinctiveValues = CollectDistinctiveRowValues(discoveredAttackerRows);

        Dictionary<string, List<UserOwnedTargetRowSample>> victimRowsByTable = new(StringComparer.OrdinalIgnoreCase);
        foreach (IGrouping<string, UserOwnedTargetRowSample> grp in discoveredVictimRows.GroupBy(
            static r => r.TableInfo.NormalizedTableName,
            StringComparer.OrdinalIgnoreCase))
        {
            // Order rows with fewer truthy boolean/shared flags first so private rows are tested before promoted/global ones.
            victimRowsByTable[grp.Key] = grp
                .OrderBy(CountTruthyBooleanFlagColumns)
                .ThenBy(static r => r.PrimaryKeyValue, StringComparer.Ordinal)
                .ToList();
        }

        List<TableUserOwnershipInfo> populatedUserOwnedTables = userOwnedTables
            .Where(t => victimRowsByTable.ContainsKey(t.NormalizedTableName))
            .ToList();
        if (populatedUserOwnedTables.Count == 0)
        {
            return 0;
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
            populatedUserOwnedTables,
            victimRowsByTable,
            alreadyProbedIntraTenantEndpoints,
            runState);

        if (probePlan.Count == 0)
        {
            return 0;
        }

        HashSet<string> consumedDeletedRows = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> emittedFindingEndpoints = new(StringComparer.OrdinalIgnoreCase);
        int executed = 0;

        foreach (DirectOwnershipProbeTarget target in probePlan)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (SecurityEndpointTimeoutGuard.IsTimedOut(runState.HostContext, target.Endpoint.EndpointId))
            {
                continue;
            }

            if (emittedFindingEndpoints.Contains(target.Endpoint.EndpointId))
            {
                continue;
            }

            if (!victimRowsByTable.TryGetValue(target.TableInfo.NormalizedTableName, out List<UserOwnedTargetRowSample>? tableRows)
                || tableRows.Count == 0)
            {
                continue;
            }

            // Try up to 2 victim rows for read probes (e.g. if row #1 is promoted/shared, row #2 may be private)
            // and 1 live victim row for write/delete probes.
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
                    (int readProbes, bool emitted, bool tryNextRow) = await ExecuteDirectOwnershipReadProbeAsync(
                        client,
                        hostServices,
                        target,
                        victimRow,
                        liveBeforeRow,
                        distinctAttackerTokens,
                        primaryAttackerUserId,
                        attackerOwnDistinctiveValues,
                        ownershipResolver,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        findings,
                        cancellationToken);

                    executed += readProbes;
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
                    (int writeProbes, bool emitted, bool rowWasDeleted) = await ExecuteDirectOwnershipWriteProbeAsync(
                        client,
                        hostServices,
                        target,
                        victimRow,
                        liveBeforeRow,
                        distinctVictimTokens,
                        distinctAttackerTokens,
                        primaryAttackerUserId,
                        ownershipResolver,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        findings,
                        cancellationToken);

                    executed += writeProbes;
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
        }

        return executed;
    }

    private async Task<(int ExecutedProbes, bool EmittedFinding, bool TryNextRow)> ExecuteDirectOwnershipReadProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        DirectOwnershipProbeTarget target,
        UserOwnedTargetRowSample victimRow,
        FlowEntityRowSnapshot liveBeforeRow,
        HashSet<string> distinctAttackerTokens,
        string primaryAttackerUserId,
        HashSet<string> attackerOwnDistinctiveValues,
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
            return (0, false, false);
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
            return (executed, false, false);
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
            return (executed, false, false);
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

            EntityRowOwnerResolution preResolvedOwner = BuildPreResolvedModelOwner(victimRow);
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
                return (executed, false, tryNextPrivateRow);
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
                return (executed, false, false);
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
                return (executed, false, false);
            }

            if (attackerDataState == ResponseDataState.EmptyOrNull)
            {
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
                return (executed, false, false);
            }

            bool exclusiveCallerFilter = ownershipResolver.HasExclusiveCallerOwnerFilterWithoutOr(
                victimRow.TableInfo.TableName,
                attackerOutcome.Scope.ExecutedSqlStatements,
                primaryAttackerUserId,
                distinctAttackerTokens);

            bool victimDataDisclosed = ContainsVictimRowDisclosure(
                attackerOutcome.ResponseBody,
                liveBeforeRow,
                victimRow.PrimaryKeyColumn,
                victimRow.PrimaryKeyValue,
                attackerOwnDistinctiveValues,
                out string disclosureProof);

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
                return (executed, false, false);
            }

            bool sqlTouchedOwnershipChain = DidSelectTouchOwnershipChain(
                attackerOutcome.Scope.ExecutedSqlStatements,
                victimRow.TableInfo,
                ownershipResolver,
                out string? touchedDescendantTable);
            if (!exclusiveCallerFilter && !string.IsNullOrWhiteSpace(touchedDescendantTable))
            {
                exclusiveCallerFilter = ownershipResolver.HasExclusiveCallerOwnerFilterWithoutOr(
                    touchedDescendantTable,
                    attackerOutcome.Scope.ExecutedSqlStatements,
                    primaryAttackerUserId,
                    distinctAttackerTokens);
                if (exclusiveCallerFilter && !victimDataDisclosed)
                {
                    runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC103,
                        Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                        EndpointId: target.Endpoint.EndpointId,
                        Outcome: "Pass",
                        StatusCode: status,
                        Reason: "CallerOwnDataOnly",
                        Details: $"{auditDetails}; ExclusiveCallerOwnerFilter=True({touchedDescendantTable}); {sameTenantGate.GateEvidence}",
                        OwnerStatusCode: ownerStatus,
                        OwnerDataState: ownerDataState.ToString()));
                    return (executed, false, false);
                }
            }
            bool matchesOwnerResponse = AreNonEmptyJsonResponsesSubstantivelyEqual(ownerBody, attackerOutcome.ResponseBody);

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
                return (executed, false, false);
            }

            string proofLabel = victimDataDisclosed
                ? disclosureProof
                : "UnfilteredSqlSelectMatchingOwnerResponse";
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
                    $"Direct-Ownership Intra-Tenant BOLA (Read) on '{target.Endpoint.EndpointId}': user '{primaryAttackerUserId}' read user-owned '{victimRow.TableInfo.TableName}' row '{victimRow.PrimaryKeyValue}' belonging to user '{victimRow.OwnerUserId}' via {target.Binding.Transport} parameter '{target.Binding.ParameterName}' (HTTP {status.ToString(CultureInfo.InvariantCulture)}).",
                Evidence =
                    $"{auditDetails}; DisclosureProof={proofLabel}; {sameTenantGate.GateEvidence}{headersSegment}; ResponseExcerpt={FormatRedactedResponseExcerpt(attackerOutcome.ResponseBody)}",
                IsRuntimeFinding = true
            });

            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                EndpointId: target.Endpoint.EndpointId,
                Outcome: "Fail",
                StatusCode: status,
                Reason: "DirectOwnershipIntraTenantReadBolaConfirmed",
                Details: $"{auditDetails}; DisclosureProof={proofLabel}; {sameTenantGate.GateEvidence}",
                OwnerStatusCode: ownerStatus,
                OwnerDataState: ownerDataState.ToString()));

            return (executed, true, false);
        }
    }

    private async Task<(int ExecutedProbes, bool EmittedFinding, bool RowWasDeleted)> ExecuteDirectOwnershipWriteProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        DirectOwnershipProbeTarget target,
        UserOwnedTargetRowSample victimRow,
        FlowEntityRowSnapshot liveBeforeRow,
        HashSet<string> distinctVictimTokens,
        HashSet<string> distinctAttackerTokens,
        string primaryAttackerUserId,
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
            runState,
            cfg,
            mutateForWrite: !target.IsDestructiveAction,
            out string? targetEntityId,
            out IReadOnlyDictionary<string, string>? parameterOverrides,
            out string? rawJsonBodyOverride);

        PreProbeOwnershipSnapshot preSnapshot = await ownershipResolver.CapturePreProbeSnapshotAsync(
            hostServices,
            cancellationToken);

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
            return (0, false, false);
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

            EntityRowOwnerResolution preResolvedOwner = BuildPreResolvedModelOwner(victimRow);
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
            string auditDetails =
                $"DirectOwnershipBola=True; Transport={target.Binding.Transport}; Parameter={target.Binding.ParameterName}; Table={victimRow.TableInfo.TableName}; TargetEntityId={victimRow.PrimaryKeyValue}; VictimUserId={victimRow.OwnerUserId}; AttackerUserId={primaryAttackerUserId}; Status={status}; AttributedWrites={writeSummary.TotalAttributedWriteStatements}; CallerOwnWrites={writeSummary.CallerOwnSelfServiceWrites}; NonSelfServiceWrites={writeSummary.NonSelfServiceWrites}; DbObservation={dbObservation}; ResolvedRoute={attackerOutcome.ResolvedRoute}; ProbeCorrelationId={attackerOutcome.ProbeCorrelationId}";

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
                return (1, false, !liveAfterRow.Found);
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

                return (1, true, rowDeleted);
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
                return (1, false, false);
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
                return (1, false, false);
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
                return (1, false, false);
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

            return (1, false, false);
        }
    }

    private async Task<(HashSet<string> VictimTokens, HashSet<string> AttackerTokens, string? PrimaryAttackerUserId)>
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
            return ([], [], null);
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

        string? primaryAttacker = FirstNumericOrGuidToken(distinctAttacker)
            ?? (string.IsNullOrWhiteSpace(attackerEnvelope.SubjectUserId) ? null : attackerEnvelope.SubjectUserId.Trim())
            ?? distinctAttacker.FirstOrDefault();

        return (distinctVictim, distinctAttacker, primaryAttacker);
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
        IReadOnlyList<TableUserOwnershipInfo> populatedUserOwnedTables,
        Dictionary<string, List<UserOwnedTargetRowSample>> victimRowsByTable,
        HashSet<string> alreadyProbedIntraTenantEndpoints,
        RunTrackingState runState)
    {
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
                TableUserOwnershipInfo? bestTable = null;
                int bestScore = 0;

                foreach (TableUserOwnershipInfo table in populatedUserOwnedTables)
                {
                    if (!victimRowsByTable.TryGetValue(table.NormalizedTableName, out List<UserOwnedTargetRowSample>? rows)
                        || rows.Count == 0)
                    {
                        continue;
                    }

                    if (!rows.Any(r => IsValueCompatibleWithParameterClrType(r.PrimaryKeyValue, binding.ScalarClrType)))
                    {
                        continue;
                    }

                    int score = ScoreTableMatchForBinding(table, binding, routeTokens, observedTables);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestTable = table;
                    }
                }

                if (bestTable is not null && bestScore >= DirectOwnershipMinTableMatchScore)
                {
                    endpointMatches.Add(new DirectOwnershipProbeTarget(
                        Endpoint: endpoint,
                        Binding: binding,
                        TableInfo: bestTable,
                        MatchScore: bestScore,
                        IsReadMethod: isReadMethod,
                        IsDestructiveAction: isDestructiveAction));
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

        // 2. JSON request body scalar ID, array ID, or root array of IDs (for mutating methods).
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

                        if (DirectOwnershipNonEntityIdParameterNames.Contains(prop.Name)
                            || !IsEntityIdParameterName(prop.Name))
                        {
                            continue;
                        }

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
                        }
                        else if (TryGetCollectionElementType(prop.PropertyType, out Type? elemType)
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
                        }
                    }
                }
            }
        }

        return bindings;
    }

    private static int ScoreTableMatchForBinding(
        TableUserOwnershipInfo table,
        DirectOwnershipParameterBinding binding,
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

        int tableNameScore = ScoreNameCandidateForBinding(
            tableOnlyTokens,
            rawTableStem,
            strippedTableStem,
            binding,
            routeTokens);

        int entityNameScore = ScoreNameCandidateForBinding(
            entityOnlyTokens,
            rawEntityStem,
            strippedEntityStem,
            binding,
            routeTokens);

        int score = Math.Max(tableNameScore, entityNameScore);

        // 3. Previously observed runtime SQL table match from Phase 1/2.
        if (observedSqlTables is not null
            && observedSqlTables.Any(t =>
                string.Equals(SecurityEntityOwnershipResolver.NormalizeIdentifier(t), table.NormalizedTableName, StringComparison.OrdinalIgnoreCase)))
        {
            score += 40;
        }

        // Small preference for lower hop count (hop 1 direct owner table over hop 2 child) on exact ties.
        score -= (table.UserOwnershipHopCount - 1) * 3;

        return score;
    }

    private static int ScoreNameCandidateForBinding(
        HashSet<string> candidateTokens,
        string rawStem,
        string strippedStem,
        DirectOwnershipParameterBinding binding,
        HashSet<string> routeTokens)
    {
        int score = 0;

        // 1. Parameter-name stem matching (highest specificity when parameter names the entity, e.g. readingListId, deviceId, annotationId).
        string paramStem = ExtractEntityStemFromParameterName(binding.ParameterName);
        if (!string.IsNullOrEmpty(paramStem))
        {
            if (string.Equals(paramStem, rawStem, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(strippedStem)
                    && string.Equals(paramStem, strippedStem, StringComparison.OrdinalIgnoreCase)))
            {
                score += 150;
            }
            else
            {
                HashSet<string> paramTokens = TokenizeAtomicIdentifier(paramStem);
                if (paramTokens.Count > 0 && candidateTokens.Count > 0)
                {
                    int overlap = paramTokens.Count(pt =>
                        candidateTokens.Contains(pt)
                        || (pt.Length >= 4 && candidateTokens.Any(st =>
                            st.Length >= 4 && (pt.StartsWith(st, StringComparison.OrdinalIgnoreCase) || pt.EndsWith(st, StringComparison.OrdinalIgnoreCase)))));
                    if (overlap > 0)
                    {
                        bool allParamInTable = overlap == paramTokens.Count;
                        bool exactTokenMatch = allParamInTable && overlap == candidateTokens.Count;
                        if (exactTokenMatch)
                        {
                            score += 130;
                        }
                        else if (allParamInTable)
                        {
                            score += 50;
                        }
                        else
                        {
                            score += (int)(40.0 * overlap / Math.Max(paramTokens.Count, candidateTokens.Count));
                        }
                    }
                }
            }
        }

        // 2. Route + controller token overlap (essential when parameter is generic `id` / `ids` / `$root`).
        if (routeTokens.Count > 0 && candidateTokens.Count > 0)
        {
            int routeOverlap = candidateTokens.Count(st =>
                routeTokens.Contains(st)
                || (st.Length >= 4 && routeTokens.Any(rt =>
                    rt.StartsWith(st, StringComparison.OrdinalIgnoreCase) || rt.EndsWith(st, StringComparison.OrdinalIgnoreCase))));
            if (routeOverlap > 0)
            {
                double coverage = (double)routeOverlap / candidateTokens.Count;
                score += (int)Math.Round(80.0 * coverage, MidpointRounding.AwayFromZero) + (routeOverlap * 5);

                // Penalize extra unmatched suffix words in table name when route doesn't mention them
                // (e.g. route `/api/readinglist/update` matches `ReadingList` over `ReadingListItem`).
                int unmatchedTableTokens = candidateTokens.Count - routeOverlap;
                score -= unmatchedTableTokens * 15;
            }
            else if (routeTokens.Any(rt =>
                string.Equals(rt, rawStem, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(strippedStem)
                    && string.Equals(rt, strippedStem, StringComparison.OrdinalIgnoreCase))))
            {
                score += 85;
            }
        }

        return score;
    }

    private void BuildDirectOwnershipProbePayload(
        DirectOwnershipProbeTarget target,
        UserOwnedTargetRowSample victimRow,
        FlowEntityRowSnapshot liveBeforeRow,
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
                targetEntityId = victimRow.PrimaryKeyValue;
                parameterOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [target.Binding.ParameterName] = victimRow.PrimaryKeyValue
                };
                if (!target.IsReadMethod && !string.IsNullOrWhiteSpace(target.Endpoint.Transport.RequestBodyTypeName))
                {
                    rawJsonBodyOverride = BuildHydratedWriteJsonBody(
                        target,
                        liveBeforeRow,
                        idPropertyName: null,
                        victimPkValue: victimRow.PrimaryKeyValue,
                        idScalarType: null,
                        idIsArray: false,
                        mutateForWrite: mutateForWrite,
                        runState: runState,
                        cfg: cfg);
                }

                break;

            case DirectOwnershipParameterTransport.Query:
                parameterOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [target.Binding.ParameterName] = victimRow.PrimaryKeyValue
                };
                if (!target.IsReadMethod && !string.IsNullOrWhiteSpace(target.Endpoint.Transport.RequestBodyTypeName))
                {
                    rawJsonBodyOverride = BuildHydratedWriteJsonBody(
                        target,
                        liveBeforeRow,
                        idPropertyName: null,
                        victimPkValue: victimRow.PrimaryKeyValue,
                        idScalarType: null,
                        idIsArray: false,
                        mutateForWrite: mutateForWrite,
                        runState: runState,
                        cfg: cfg);
                }

                break;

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
                    liveBeforeRow,
                    idPropertyName: target.Binding.ParameterName,
                    victimPkValue: victimRow.PrimaryKeyValue,
                    idScalarType: target.Binding.ScalarClrType,
                    idIsArray: target.Binding.Transport == DirectOwnershipParameterTransport.BodyArrayProperty,
                    mutateForWrite: mutateForWrite,
                    runState: runState,
                    cfg: cfg);
                break;
        }
    }

    private string BuildHydratedWriteJsonBody(
        DirectOwnershipProbeTarget target,
        FlowEntityRowSnapshot liveBeforeRow,
        string? idPropertyName,
        string victimPkValue,
        Type? idScalarType,
        bool idIsArray,
        bool mutateForWrite,
        RunTrackingState runState,
        EnterpriseSecurityAuditOptions cfg)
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

                // Hydrate from victim's live DB row when column names match, keeping DTO valid.
                if (TryFindColumnValueInSnapshot(liveBeforeRow, prop.Name, out string? dbVal))
                {
                    Type underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    bool isTargetIdProp = !string.IsNullOrWhiteSpace(idPropertyName)
                        && string.Equals(prop.Name, idPropertyName, StringComparison.OrdinalIgnoreCase);
                    bool isOwnerFkProp = target.TableInfo.DirectUserFkColumns.Any(fk =>
                        string.Equals(SecurityEntityOwnershipResolver.NormalizeIdentifier(fk), SecurityEntityOwnershipResolver.NormalizeIdentifier(prop.Name), StringComparison.OrdinalIgnoreCase));

                    if (!isTargetIdProp && !isOwnerFkProp)
                    {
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

            // If no DB-matched string/bool field was mutated yet, mutate the first writable non-ID string property on the DTO.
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

        return bodyObj.ToJsonString();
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
        if (underlying == typeof(int) && int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i32))
        {
            return JsonValue.Create(i32);
        }

        if (underlying == typeof(long) && long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i64))
        {
            return JsonValue.Create(i64);
        }

        if (underlying == typeof(bool))
        {
            bool b = string.Equals(rawValue, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawValue, "true", StringComparison.OrdinalIgnoreCase);
            return JsonValue.Create(b);
        }

        if (underlying is null && long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long inferredInt))
        {
            return JsonValue.Create(inferredInt);
        }

        return JsonValue.Create(rawValue);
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

    private static EntityRowOwnerResolution BuildPreResolvedModelOwner(UserOwnedTargetRowSample victimRow)
    {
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

    private static int CountTruthyBooleanFlagColumns(UserOwnedTargetRowSample sample)
    {
        int truthyCount = 0;
        foreach (KeyValuePair<string, string?> kvp in sample.Snapshot.ColumnValues)
        {
            if (string.Equals(kvp.Key, sample.PrimaryKeyColumn, StringComparison.OrdinalIgnoreCase)
                || sample.TableInfo.DirectUserFkColumns.Any(fk => string.Equals(fk, kvp.Key, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (string.Equals(kvp.Value, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kvp.Value, "true", StringComparison.OrdinalIgnoreCase))
            {
                truthyCount++;
            }
        }

        return truthyCount;
    }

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

        // Ignore small bare integers (e.g. enums, counts, years) that easily collide across unrelated fields.
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num)
            && Math.Abs(num) < 100000)
        {
            return false;
        }

        return true;
    }

    private static bool ContainsVictimRowDisclosure(
        string? responseBody,
        FlowEntityRowSnapshot victimSnapshot,
        string pkColumn,
        string pkValue,
        HashSet<string> attackerOwnValues,
        out string disclosureProof)
    {
        disclosureProof = string.Empty;
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        // 1. Check distinctive victim column strings (title, name, notes, token, GUID, etc.) absent from attacker's own rows.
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

            if (responseBody.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                disclosureProof = $"VictimColumnValueDisclosed({victimSnapshot.TableName}.{kvp.Key})";
                return true;
            }
        }

        // 2. Check structured JSON object matching BOTH victim's PK property AND at least one other victim column key/value.
        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            if (JsonElementContainsVictimRowObject(doc.RootElement, victimSnapshot, pkColumn, pkValue))
            {
                disclosureProof = $"VictimJsonObjectMatched({victimSnapshot.TableName}.{pkColumn}={pkValue})";
                return true;
            }
        }
        catch (JsonException)
        {
            // Non-JSON payload (e.g. plain text/CSV/CBL export) already checked by distinctive string match above.
        }

        return false;
    }

    private static bool JsonElementContainsVictimRowObject(
        JsonElement element,
        FlowEntityRowSnapshot victimSnapshot,
        string pkColumn,
        string pkValue)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (JsonElementContainsVictimRowObject(item, victimSnapshot, pkColumn, pkValue))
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
                if (JsonElementContainsVictimRowObject(prop.Value, victimSnapshot, pkColumn, pkValue))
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
                secondaryMatches++;
            }
        }

        return pkMatched && secondaryMatches >= 1;
    }

    private static bool DidSelectTouchOwnershipChain(
        IReadOnlyList<SqlStatementEvidenceRecord> statements,
        TableUserOwnershipInfo tableInfo,
        SecurityEntityOwnershipResolver ownershipResolver,
        out string? touchedDescendantTable)
    {
        touchedDescendantTable = null;
        HashSet<string> chainTables = new(StringComparer.OrdinalIgnoreCase)
        {
            tableInfo.NormalizedTableName
        };

        foreach (EntityOwnershipFkHop hop in tableInfo.OwnershipChainToUser)
        {
            chainTables.Add(SecurityEntityOwnershipResolver.NormalizeIdentifier(hop.TableName));
            chainTables.Add(SecurityEntityOwnershipResolver.NormalizeIdentifier(hop.PrincipalTableName));
        }

        // Also include descendant tables in the EF model whose ownership chain passes through tableInfo
        // (e.g. GET /api/readinglist/items?readingListId=10 querying ONLY ReadingListItem).
        HashSet<string> descendantTables = new(StringComparer.OrdinalIgnoreCase);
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
                    if (descendantTables.Contains(normMain))
                    {
                        touchedDescendantTable = normMain;
                    }

                    return true;
                }
            }

            foreach (string referenced in stmt.TablesReferenced)
            {
                string normRef = SecurityEntityOwnershipResolver.NormalizeIdentifier(referenced);
                if (chainTables.Contains(normRef))
                {
                    if (descendantTables.Contains(normRef))
                    {
                        touchedDescendantTable = normRef;
                    }

                    return true;
                }
            }
        }

        return false;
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

    private static HashSet<string> ExtractAtomicDomainTokens(string tableName, string entityClrTypeName)
    {
        HashSet<string> tokens = new(StringComparer.OrdinalIgnoreCase);
        AddAtomicDomainTokens(SecurityEntityOwnershipResolver.NormalizeIdentifier(tableName), tokens);
        AddAtomicDomainTokens(ExtractSimpleTypeName(entityClrTypeName), tokens);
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

    private static void AddAtomicDomainTokens(string raw, HashSet<string> target)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        StringBuilder current = new();
        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            if (!char.IsLetterOrDigit(ch))
            {
                FlushToken(current, target);
                continue;
            }

            if (current.Length > 0 && char.IsUpper(ch) && char.IsLower(raw[i - 1]))
            {
                FlushToken(current, target);
            }

            current.Append(char.ToLowerInvariant(ch));
        }

        FlushToken(current, target);
    }

    private static void AddDomainTokens(string raw, HashSet<string> target)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        AddAtomicDomainTokens(raw, target);

        // Also add the full alphanumeric singularized stem for compound route segments like "readinglist" vs "reading-list".
        string joined = NormalizeJoinedStem(raw);
        if (joined.Length >= 3)
        {
            target.Add(joined);
        }
    }

    private static void FlushToken(StringBuilder sb, HashSet<string> target)
    {
        if (sb.Length == 0)
        {
            return;
        }

        string token = SingularizeToken(sb.ToString());
        sb.Clear();
        if (token.Length >= 2)
        {
            target.Add(token);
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
}
