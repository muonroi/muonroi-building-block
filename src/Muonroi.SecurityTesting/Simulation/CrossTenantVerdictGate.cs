namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Kind of cross-tenant operation evaluated by <see cref="CrossTenantVerdictGate"/>.
/// </summary>
public enum CrossTenantOperationKind
{
    /// <summary>
    /// Cross-tenant read/disclosure check (Law 2).
    /// </summary>
    Read,

    /// <summary>
    /// Cross-tenant mutation or deletion check (Law 1, Law 4, TierA write, C8a/C8b/C8d).
    /// </summary>
    WriteOrDelete
}

/// <summary>
/// Authoritative gate decision produced by <see cref="CrossTenantVerdictGate"/> for every cross-tenant finding candidate.
/// </summary>
/// <param name="AllowCritical">Whether ownership was strongly proven (<c>DirectColumn</c>, <c>VerifiedLinkTable</c>, or <c>ParentFkConfirmedByAppOrUser</c>) AND operation proof passed, permitting a <see cref="MSecuritySeverity.Critical"/> <c>ConfirmedFail</c>.</param>
/// <param name="Verdict">Recommended verdict (<c>ConfirmedFail</c> when approved, or <c>NotEvaluated</c> when blocked).</param>
/// <param name="MaxAllowedSeverity">Maximum severity permitted by the gate (<see cref="MSecuritySeverity.Critical"/> when strongly proven, <see cref="MSecuritySeverity.High"/> when inferred via an unconfirmed parent FK, or <see cref="MSecuritySeverity.Info"/> when blocked).</param>
/// <param name="Reason">Machine-readable verdict reason code.</param>
/// <param name="Ownership">Underlying row ownership resolution from <see cref="CrossTenantOwnershipResolver"/>.</param>
/// <param name="GateEvidence">Structured diagnostic evidence string suitable for audit findings and verification records.</param>
public sealed record CrossTenantGateDecision(
    bool AllowCritical,
    string Verdict,
    MSecuritySeverity MaxAllowedSeverity,
    string Reason,
    RowOwnershipResolution Ownership,
    string GateEvidence)
{
    /// <summary>
    /// Returns <see langword="true"/> when the gate approves emitting a finding at either
    /// <see cref="MSecuritySeverity.Critical"/> or <see cref="MSecuritySeverity.High"/> (for example unconfirmed parent FK).
    /// </summary>
    public bool AllowFinding =>
        AllowCritical
        || (string.Equals(Verdict, "ConfirmedFail", StringComparison.OrdinalIgnoreCase)
            && MaxAllowedSeverity >= MSecuritySeverity.High);
}

/// <summary>
/// Authoritative gate decision produced by <see cref="CrossTenantVerdictGate.EvaluateSameTenant"/>
/// for same-tenant persona checks (<c>IntraTenantNonOwner</c> and <c>InsufficientPermissionOrRole</c>)
/// across reads, mutations, and deletions.
/// </summary>
/// <param name="HasOwnershipOrAuthProof">Whether at least one of the 3 proofs (declared endpoint auth/ownership scope, non-audit direct owner-user DB column matching victim user, or observed application SQL user filter on the target table) held.</param>
/// <param name="Verdict">Gate verdict (<c>Approved</c> when evaluation may proceed, or <c>NotEvaluated</c> when blocked).</param>
/// <param name="RecommendedSeverity">Maximum recommended severity (<see cref="MSecuritySeverity.Critical"/> when approved, or <see cref="MSecuritySeverity.Info"/> when blocked).</param>
/// <param name="Reason">Machine-readable reason code (<c>NoUserOwnershipEvidence</c> when blocked).</param>
/// <param name="ProofSource">Proof source (<c>DeclaredEndpointScope</c>, <c>DirectOwnerUserColumn</c>, <c>ObservedSqlUserFilter</c>, or <c>None</c>).</param>
/// <param name="GateEvidence">Structured diagnostic evidence string suitable for audit findings and verification records.</param>
public sealed record SameTenantGateDecision(
    bool HasOwnershipOrAuthProof,
    string Verdict,
    MSecuritySeverity RecommendedSeverity,
    string Reason,
    string ProofSource,
    string GateEvidence);

/// <summary>
/// Single authoritative gate controlling every cross-tenant <see cref="MSecuritySeverity.Critical"/> and
/// <see cref="MSecuritySeverity.High"/> verdict across Law 1, Law 2, Law 4, Tier A, C3, C8a/C8b/C8d, and Enterprise simulation runners.
/// A cross-tenant finding requires BOTH:
/// (1) <see cref="CrossTenantOwnershipResolver"/> resolving the target row to <see cref="RowOwnershipKind.Tenant"/> matching the victim tenant, AND
/// (2) exact row identity/canary disclosure proof (for reads) or verified target-row database mutation (for writes/deletes).
/// Unconfirmed parent-FK inferences are capped at <see cref="MSecuritySeverity.High"/> with explicit confirmation labels.
/// Missing either requirement forces <c>NotEvaluated</c> with an explicit reason and never emits Critical or false Pass.
/// </summary>
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0001",
    Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0003",
    Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public static class CrossTenantVerdictGate
{
    /// <summary>
    /// Evaluates whether a cross-tenant read/disclosure check may emit a <c>ConfirmedFail</c> finding.
    /// </summary>
    public static CrossTenantGateDecision EvaluateRead(
        FlowEntityRowSnapshot? ownerSnapshot,
        bool hasExactRowIdentityOrCanaryProof,
        string? victimTenantId = null,
        string? ownerCreatedStoredTenant = null,
        string? attackerTenantId = null,
        bool isSingleTenantProfile = false,
        bool isDeclaredSharedTenantResource = false,
        FlowEntityRowSnapshot? ownerCreatedBaselineSnapshot = null,
        FlowEntityRowSnapshot? attackerBaselineSnapshot = null,
        string? victimUserId = null,
        string? targetEntityId = null,
        string approvedReason = "UnauthorizedDisclosureConfirmedBySnapshot",
        IReadOnlySet<string>? scannerWrittenColumns = null,
        IReadOnlyList<ObservedParentTenantFilterProof>? appProvenParentTenantFilters = null,
        IReadOnlySet<string>? declaredParentTenantOwnershipPaths = null,
        string? attackerUserId = null,
        string? attackerBaselineEntityId = null)
        => Evaluate(
            CrossTenantOperationKind.Read,
            ownerSnapshot,
            hasOperationProof: hasExactRowIdentityOrCanaryProof,
            victimTenantId: victimTenantId,
            ownerCreatedStoredTenant: ownerCreatedStoredTenant,
            attackerTenantId: attackerTenantId,
            isSingleTenantProfile: isSingleTenantProfile,
            isDeclaredSharedTenantResource: isDeclaredSharedTenantResource,
            ownerCreatedBaselineSnapshot: ownerCreatedBaselineSnapshot,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            victimUserId: victimUserId,
            targetEntityId: targetEntityId,
            approvedReason: approvedReason,
            scannerWrittenColumns: scannerWrittenColumns,
            appProvenParentTenantFilters: appProvenParentTenantFilters,
            declaredParentTenantOwnershipPaths: declaredParentTenantOwnershipPaths,
            attackerUserId: attackerUserId,
            attackerBaselineEntityId: attackerBaselineEntityId);

    /// <summary>
    /// Evaluates whether a cross-tenant write or delete check may emit a <c>ConfirmedFail</c> finding.
    /// </summary>
    public static CrossTenantGateDecision EvaluateWrite(
        FlowEntityRowSnapshot? ownerSnapshot,
        bool hasVerifiedTargetRowMutation,
        string? victimTenantId = null,
        string? ownerCreatedStoredTenant = null,
        string? attackerTenantId = null,
        bool isSingleTenantProfile = false,
        bool isDeclaredSharedTenantResource = false,
        FlowEntityRowSnapshot? ownerCreatedBaselineSnapshot = null,
        FlowEntityRowSnapshot? attackerBaselineSnapshot = null,
        string? victimUserId = null,
        string? targetEntityId = null,
        string approvedReason = "UnauthorizedDbMutationConfirmed",
        IReadOnlySet<string>? scannerWrittenColumns = null,
        IReadOnlyList<ObservedParentTenantFilterProof>? appProvenParentTenantFilters = null,
        IReadOnlySet<string>? declaredParentTenantOwnershipPaths = null,
        string? attackerUserId = null,
        string? attackerBaselineEntityId = null)
        => Evaluate(
            CrossTenantOperationKind.WriteOrDelete,
            ownerSnapshot,
            hasOperationProof: hasVerifiedTargetRowMutation,
            victimTenantId: victimTenantId,
            ownerCreatedStoredTenant: ownerCreatedStoredTenant,
            attackerTenantId: attackerTenantId,
            isSingleTenantProfile: isSingleTenantProfile,
            isDeclaredSharedTenantResource: isDeclaredSharedTenantResource,
            ownerCreatedBaselineSnapshot: ownerCreatedBaselineSnapshot,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            victimUserId: victimUserId,
            targetEntityId: targetEntityId,
            approvedReason: approvedReason,
            scannerWrittenColumns: scannerWrittenColumns,
            appProvenParentTenantFilters: appProvenParentTenantFilters,
            declaredParentTenantOwnershipPaths: declaredParentTenantOwnershipPaths,
            attackerUserId: attackerUserId,
            attackerBaselineEntityId: attackerBaselineEntityId);

    /// <summary>
    /// Evaluates the single cross-tenant verdict gate for the specified <paramref name="operationKind"/>.
    /// </summary>
    public static CrossTenantGateDecision Evaluate(
        CrossTenantOperationKind operationKind,
        FlowEntityRowSnapshot? ownerSnapshot,
        bool hasOperationProof,
        string? victimTenantId = null,
        string? ownerCreatedStoredTenant = null,
        string? attackerTenantId = null,
        bool isSingleTenantProfile = false,
        bool isDeclaredSharedTenantResource = false,
        FlowEntityRowSnapshot? ownerCreatedBaselineSnapshot = null,
        FlowEntityRowSnapshot? attackerBaselineSnapshot = null,
        string? victimUserId = null,
        string? targetEntityId = null,
        string? approvedReason = null,
        IReadOnlySet<string>? scannerWrittenColumns = null,
        IReadOnlyList<ObservedParentTenantFilterProof>? appProvenParentTenantFilters = null,
        IReadOnlySet<string>? declaredParentTenantOwnershipPaths = null,
        string? attackerUserId = null,
        string? attackerBaselineEntityId = null)
    {
        RowOwnershipResolution ownership = CrossTenantOwnershipResolver.ResolveRowOwnership(
            ownerSnapshot: ownerSnapshot,
            victimTenantId: victimTenantId,
            ownerCreatedStoredTenant: ownerCreatedStoredTenant,
            attackerTenantId: attackerTenantId,
            isSingleTenantProfile: isSingleTenantProfile,
            isDeclaredSharedTenantResource: isDeclaredSharedTenantResource,
            ownerCreatedBaselineSnapshot: ownerCreatedBaselineSnapshot,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            victimUserId: victimUserId,
            targetEntityId: targetEntityId,
            scannerWrittenColumns: scannerWrittenColumns,
            appProvenParentTenantFilters: appProvenParentTenantFilters,
            declaredParentTenantOwnershipPaths: declaredParentTenantOwnershipPaths,
            attackerUserId: attackerUserId,
            attackerBaselineEntityId: attackerBaselineEntityId);

        // K2 Req 2: Enforce victim tenant match directly in CrossTenantVerdictGate.Evaluate.
        string? expectedVictim = ResolveExpectedVictimTenantForGate(
            ownership,
            ownerSnapshot,
            victimTenantId,
            ownerCreatedStoredTenant,
            attackerTenantId,
            ownerCreatedBaselineSnapshot,
            attackerBaselineSnapshot,
            victimUserId,
            scannerWrittenColumns);

        if (ownership.Kind != RowOwnershipKind.Tenant || !ownership.IsOwnedByVictimTenant(expectedVictim))
        {
            string blockReason = ownership.Kind != RowOwnershipKind.Tenant
                ? ownership.Reason
                : "VictimRowNotTenantOwned";
            return new CrossTenantGateDecision(
                AllowCritical: false,
                Verdict: "NotEvaluated",
                MaxAllowedSeverity: MSecuritySeverity.Info,
                Reason: blockReason,
                Ownership: ownership,
                GateEvidence:
                    $"CrossTenantGate=Blocked; Operation={operationKind}; Ownership={ownership.Kind}; OwnershipTenant={ownership.TenantId ?? "null"}; ExpectedVictimTenant={expectedVictim ?? "none"}; OwnershipReason={blockReason}; OwnershipPath={ownership.ResolutionPath}");
        }

        if (!hasOperationProof)
        {
            string proofReason = operationKind == CrossTenantOperationKind.Read
                ? "InsufficientRowIdentityProof"
                : "AttackSucceededNoDbStateChange";
            return new CrossTenantGateDecision(
                AllowCritical: false,
                Verdict: "NotEvaluated",
                MaxAllowedSeverity: MSecuritySeverity.Info,
                Reason: proofReason,
                Ownership: ownership,
                GateEvidence:
                    $"CrossTenantGate=Blocked; Operation={operationKind}; Ownership=Tenant({ownership.TenantId}); ProofSource={ownership.ProofSource}; OwnershipPath={ownership.ResolutionPath}; Proof=False; Reason={proofReason}");
        }

        string effectiveApprovedReason = !string.IsNullOrWhiteSpace(approvedReason)
            ? approvedReason.Trim()
            : operationKind == CrossTenantOperationKind.Read
                ? "UnauthorizedDisclosureConfirmedBySnapshot"
                : "UnauthorizedDbMutationConfirmed";

        // K1: Unconfirmed parent FK inference is capped at High and explicitly labeled for confirmation.
        if (ownership.ProofSource == RowOwnershipProofSource.ParentFkUnconfirmed)
        {
            return new CrossTenantGateDecision(
                AllowCritical: false,
                Verdict: "ConfirmedFail",
                MaxAllowedSeverity: MSecuritySeverity.High,
                Reason: effectiveApprovedReason,
                Ownership: ownership,
                GateEvidence:
                    $"CrossTenantGate=ApprovedHighUnconfirmedParentFk; Operation={operationKind}; Ownership=Tenant({ownership.TenantId}); ProofSource=ParentFkUnconfirmed; {CrossTenantOwnershipResolver.UnconfirmedParentFkEvidence}; Path={ownership.ResolutionPath}");
        }

        // L2: Unconfirmed multi-column incoming link/history table inference is capped at High and explicitly labeled.
        if (ownership.ProofSource == RowOwnershipProofSource.IncomingLinkTableUnconfirmed)
        {
            return new CrossTenantGateDecision(
                AllowCritical: false,
                Verdict: "ConfirmedFail",
                MaxAllowedSeverity: MSecuritySeverity.High,
                Reason: effectiveApprovedReason,
                Ownership: ownership,
                GateEvidence:
                    $"CrossTenantGate=ApprovedHighUnconfirmedIncomingLink; Operation={operationKind}; Ownership=Tenant({ownership.TenantId}); ProofSource=IncomingLinkTableUnconfirmed; {CrossTenantOwnershipResolver.UnconfirmedIncomingLinkEvidence}; Path={ownership.ResolutionPath}");
        }

        string confirmationSuffix = string.IsNullOrWhiteSpace(ownership.ConfirmationEvidence)
            ? string.Empty
            : $"; {ownership.ConfirmationEvidence}";

        return new CrossTenantGateDecision(
            AllowCritical: true,
            Verdict: "ConfirmedFail",
            MaxAllowedSeverity: MSecuritySeverity.Critical,
            Reason: effectiveApprovedReason,
            Ownership: ownership,
            GateEvidence:
                $"CrossTenantGate=Approved; Operation={operationKind}; Ownership=Tenant({ownership.TenantId}); ProofSource={ownership.ProofSource}; Path={ownership.ResolutionPath}{confirmationSuffix}");
    }

    /// <summary>
    /// Evaluates the single authoritative same-tenant user-ownership gate for <c>IntraTenantNonOwner</c>
    /// and <c>InsufficientPermissionOrRole</c> checks across reads (Law 2) and writes/deletes (Law 1, Law 4).
    /// A same-tenant check may proceed to emit a finding or Pass ONLY when at least one of 3 proofs holds:
    /// (a) the endpoint declares authorization/ownership scope (<c>IsOwnerScoped</c>, or <c>Roles</c>/<c>Permissions</c> for <c>InsufficientPermissionOrRole</c>);
    /// (b) the target DB row carries a non-audit user-ownership column whose value equals <paramref name="victimUserId"/> (distinct from <paramref name="attackerUserId"/>, with multi-row corroboration for renamed columns when an attacker baseline is available); or
    /// (c) observed application SQL filters the target table by the current user on a non-audit column.
    /// When all three proofs are absent, returns <c>NotEvaluated</c> (<c>NoUserOwnershipEvidence</c>) at <see cref="MSecuritySeverity.Info"/>.
    /// </summary>
    public static SameTenantGateDecision EvaluateSameTenant(
        CrossTenantOperationKind operationKind,
        FlowEntityRowSnapshot? ownerSnapshot,
        bool endpointDeclaresAuthOrOwnershipScope = false,
        string? victimUserId = null,
        string? attackerUserId = null,
        string? victimTenantId = null,
        FlowEntityRowSnapshot? attackerBaselineSnapshot = null,
        IReadOnlySet<string>? scannerWrittenColumns = null,
        IReadOnlyList<ObservedUserOwnershipFilterProof>? appProvenUserFilters = null,
        string? targetEntityId = null,
        SecurityEntityOwnershipResolver? entityOwnershipResolver = null,
        IReadOnlyList<SqlStatementEvidenceRecord>? attackerSqlStatements = null,
        IReadOnlyList<FlowEntityRowSnapshot>? additionalLeakedRowSnapshots = null,
        EntityRowOwnerResolution? preResolvedModelOwner = null)
    {
        string? normalizedVictimUser = string.IsNullOrWhiteSpace(victimUserId) ? null : victimUserId.Trim();
        string? normalizedAttackerUser = string.IsNullOrWhiteSpace(attackerUserId) ? null : attackerUserId.Trim();
        string? normalizedVictimTenant = string.IsNullOrWhiteSpace(victimTenantId) ? null : victimTenantId.Trim();
        string tableLabel = ownerSnapshot?.TableName ?? ownerSnapshot?.EntityTypeName ?? "unknown";
        EntityRowOwnerResolution? resolvedModelOwner = null;

        // Aspect 2 Step 2/3 (Model-First Owner Resolver):
        // Check EF Core IModel ownership BEFORE Proof (b) or Proof (c) can approve:
        // 1. If the table is mapped in EF IModel with NO FK path to User (unowned shared catalog, e.g. SiteTheme),
        //    and the endpoint does not explicitly declare auth/ownership scope, reject as NotEvaluated (TableHasNoUserOwner).
        // 2. If the target row's resolved owner IS the attacker himself (e.g. AppUserAuthKey id=4 belongs to user 2),
        //    reject as NotEvaluated (TargetRowOwnedByAttacker) so attacker reading their own row is never Critical.
        // 3. If the target row's resolved owner is neither the victim nor null, reject as TargetRowNotOwnedByVictim.
        // 4. For reads where the app's SQL positively filters by caller owner FK combined with an OR shared-visibility
        //    branch (e.g. WHERE AppUserId = @userId OR IsGlobal = 1), return NotEvaluated (belongs to A, explicitly shared).
        if (ownerSnapshot is { Found: true } && entityOwnershipResolver is { HasDiscoveredUserTables: true })
        {
            EntityRowOwnerResolution modelOwner = preResolvedModelOwner
                ?? entityOwnershipResolver.ResolveRowOwnerFromSnapshot(
                    ownerSnapshot.TableName ?? ownerSnapshot.EntityTypeName,
                    ownerSnapshot.ColumnValues,
                    targetEntityId ?? ownerSnapshot.KeyValue);
            resolvedModelOwner = modelOwner;

            if (modelOwner.Kind == EntityRowOwnerKind.UnownedOrShared
                && (operationKind == CrossTenantOperationKind.Read || !endpointDeclaresAuthOrOwnershipScope))
            {
                string unownedReason = operationKind == CrossTenantOperationKind.Read && endpointDeclaresAuthOrOwnershipScope
                    ? "SharedOrUnscopedRow"
                    : "TableHasNoUserOwner";
                return new SameTenantGateDecision(
                    HasOwnershipOrAuthProof: false,
                    Verdict: "NotEvaluated",
                    RecommendedSeverity: MSecuritySeverity.Info,
                    Reason: unownedReason,
                    ProofSource: "EfModelNoUserFk",
                    GateEvidence:
                        $"SameTenantGate=Blocked; Operation={operationKind}; Reason={unownedReason}; RowScopeColumns=[none]; OwnershipPath={modelOwner.ResolutionPath}; Table={tableLabel}");
            }

            if (modelOwner.Kind == EntityRowOwnerKind.UserOwned && !string.IsNullOrWhiteSpace(modelOwner.OwnerUserId))
            {
                bool ownedByAttacker = !string.IsNullOrWhiteSpace(normalizedAttackerUser)
                    && string.Equals(modelOwner.OwnerUserId, normalizedAttackerUser, StringComparison.OrdinalIgnoreCase);
                bool ownedByVictim = !string.IsNullOrWhiteSpace(normalizedVictimUser)
                    && string.Equals(modelOwner.OwnerUserId, normalizedVictimUser, StringComparison.OrdinalIgnoreCase);

                if (ownedByAttacker && !ownedByVictim)
                {
                    return new SameTenantGateDecision(
                        HasOwnershipOrAuthProof: false,
                        Verdict: "NotEvaluated",
                        RecommendedSeverity: MSecuritySeverity.Info,
                        Reason: "TargetRowOwnedByAttacker",
                        ProofSource: "EfModelOwnerMismatch",
                        GateEvidence:
                            $"SameTenantGate=Blocked; Operation={operationKind}; Reason=TargetRowOwnedByAttacker; RowOwner={modelOwner.OwnerUserId}; AttackerUser={normalizedAttackerUser}; VictimUser={normalizedVictimUser ?? "none"}; OwnershipPath={modelOwner.ResolutionPath}");
                }

                if (!string.IsNullOrWhiteSpace(normalizedVictimUser) && !ownedByVictim)
                {
                    return new SameTenantGateDecision(
                        HasOwnershipOrAuthProof: false,
                        Verdict: "NotEvaluated",
                        RecommendedSeverity: MSecuritySeverity.Info,
                        Reason: "TargetRowNotOwnedByVictim",
                        ProofSource: "EfModelOwnerMismatch",
                        GateEvidence:
                            $"SameTenantGate=Blocked; Operation={operationKind}; Reason=TargetRowNotOwnedByVictim; RowOwner={modelOwner.OwnerUserId}; VictimUser={normalizedVictimUser}; OwnershipPath={modelOwner.ResolutionPath}");
                }

                if (operationKind == CrossTenantOperationKind.Read
                    && !string.IsNullOrWhiteSpace(normalizedAttackerUser)
                    && entityOwnershipResolver.HasCallerOwnershipFilterWithSharedVisibilityBranch(
                        ownerSnapshot.TableName ?? ownerSnapshot.EntityTypeName,
                        attackerSqlStatements,
                        normalizedAttackerUser,
                        leakedRowSnapshot: ownerSnapshot,
                        additionalLeakedRowSnapshots: additionalLeakedRowSnapshots))
                {
                    return new SameTenantGateDecision(
                        HasOwnershipOrAuthProof: false,
                        Verdict: "NotEvaluated",
                        RecommendedSeverity: MSecuritySeverity.Info,
                        Reason: "CallerOwnershipFilterWithSharedVisibilityBranch",
                        ProofSource: "EfModelAndSqlSharedVisibility",
                        GateEvidence:
                            $"SameTenantGate=Blocked; Operation={operationKind}; Reason=CallerOwnershipFilterWithSharedVisibilityBranch; Table={tableLabel}; RowOwner={modelOwner.OwnerUserId}; AttackerUser={normalizedAttackerUser}");
                }
            }
        }

        // Proof (a): Endpoint explicitly declares authorization (Roles/Permissions for InsufficientPermissionOrRole) or ownership scope (IsOwnerScoped).
        // For Law2 reads (5a proof gate), require the target row itself to carry a concrete owner or tenant scope column
        // placing the reader outside the row's audience — NEVER approve a shared/unscoped configuration row read as Critical.
        if (endpointDeclaresAuthOrOwnershipScope)
        {
            if (operationKind == CrossTenantOperationKind.Read && ownerSnapshot is { Found: true } && ownerSnapshot.ColumnValues.Count > 0)
            {
                string? pkCol = ResolvePkColumnNameForSameTenant(ownerSnapshot, targetEntityId);
                string? rowTenantCol = CrossTenantOwnershipResolver.ResolveDirectTenantColumnName(
                    ownerSnapshot,
                    pkCol,
                    expectedTenantValue: normalizedVictimTenant,
                    excludedUserValue: normalizedVictimUser,
                    scannerWrittenColumns: scannerWrittenColumns);
                string? rowOwnerCol = CrossTenantOwnershipResolver.ResolveDirectOwnerUserColumnName(
                    ownerSnapshot,
                    pkCol,
                    tenantColumnName: rowTenantCol,
                    expectedUserValue: normalizedVictimUser,
                    excludedTenantValue: normalizedVictimTenant,
                    scannerWrittenColumns: scannerWrittenColumns,
                    entityOwnershipResolver: entityOwnershipResolver);
                bool hasModelOwner = entityOwnershipResolver is not null
                    && entityOwnershipResolver.IsValidNonPkScopeFkResolution(
                        ownerSnapshot.TableName ?? ownerSnapshot.EntityTypeName,
                        resolvedModelOwner);
                bool hasRowTenantScope = !string.IsNullOrWhiteSpace(rowTenantCol)
                    && ownerSnapshot.ColumnValues.TryGetValue(rowTenantCol, out string? rawTenantVal)
                    && !string.IsNullOrWhiteSpace(rawTenantVal);
                bool hasRowOwnerScope = !string.IsNullOrWhiteSpace(rowOwnerCol)
                    && !CrossTenantOwnershipResolver.IsAuditActorColumnName(rowOwnerCol)
                    && ownerSnapshot.ColumnValues.TryGetValue(rowOwnerCol, out string? rawOwnerVal)
                    && !string.IsNullOrWhiteSpace(rawOwnerVal);

                if (!hasModelOwner && !hasRowOwnerScope && !hasRowTenantScope)
                {
                    return new SameTenantGateDecision(
                        HasOwnershipOrAuthProof: false,
                        Verdict: "NotEvaluated",
                        RecommendedSeverity: MSecuritySeverity.Info,
                        Reason: "SharedOrUnscopedRow",
                        ProofSource: "NoRowOwnerOrTenantScopeColumn",
                        GateEvidence:
                            $"SameTenantGate=Blocked; Operation={operationKind}; Reason=SharedOrUnscopedRow; RowScopeColumns=[none]; ReaderUserId={normalizedAttackerUser ?? "unknown"}; Table={tableLabel}");
                }
            }

            return new SameTenantGateDecision(
                HasOwnershipOrAuthProof: true,
                Verdict: "Approved",
                RecommendedSeverity: MSecuritySeverity.Critical,
                Reason: "DeclaredAuthOrOwnershipScope",
                ProofSource: "DeclaredEndpointScope",
                GateEvidence: $"SameTenantGate=Approved; Operation={operationKind}; ProofSource=DeclaredEndpointScope");
        }

        // Proof (a2): EF Core IModel FK chain (hops 1..4) starting at a non-PK column positively resolved row ownership
        // to victimUserId != attackerUserId (and passed all shared-visibility & attacker-mismatch guards above).
        if (entityOwnershipResolver is not null
            && ownerSnapshot is not null
            && entityOwnershipResolver.IsValidNonPkScopeFkResolution(
                ownerSnapshot.TableName ?? ownerSnapshot.EntityTypeName,
                resolvedModelOwner)
            && resolvedModelOwner is { Kind: EntityRowOwnerKind.UserOwned, HopCount: >= 1 and <= 4 }
            && !string.IsNullOrWhiteSpace(resolvedModelOwner.OwnerUserId)
            && !string.IsNullOrWhiteSpace(normalizedVictimUser)
            && string.Equals(resolvedModelOwner.OwnerUserId, normalizedVictimUser, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(normalizedAttackerUser)
                || !string.Equals(resolvedModelOwner.OwnerUserId, normalizedAttackerUser, StringComparison.OrdinalIgnoreCase)))
        {
            return new SameTenantGateDecision(
                HasOwnershipOrAuthProof: true,
                Verdict: "Approved",
                RecommendedSeverity: MSecuritySeverity.Critical,
                Reason: "EfModelFkOwnershipMatched",
                ProofSource: "EfModelOwnershipChain",
                GateEvidence:
                    $"SameTenantGate=Approved; Operation={operationKind}; ProofSource=EfModelOwnershipChain; Path={resolvedModelOwner.ResolutionPath}; Hops={resolvedModelOwner.HopCount}; VictimUser={normalizedVictimUser}");
        }

        // Proof (b): Target DB row carries a non-audit user-ownership column whose value equals victimUserId (and != attackerUserId).
        if (ownerSnapshot is { Found: true }
            && ownerSnapshot.ColumnValues.Count > 0
            && !string.IsNullOrWhiteSpace(normalizedVictimUser))
        {
            string? snapshotPkColumnName = ResolvePkColumnNameForSameTenant(ownerSnapshot, targetEntityId);
            string? directTenantCol = CrossTenantOwnershipResolver.ResolveDirectTenantColumnName(
                ownerSnapshot,
                snapshotPkColumnName,
                expectedTenantValue: normalizedVictimTenant,
                excludedUserValue: normalizedVictimUser,
                scannerWrittenColumns: scannerWrittenColumns);

            string? ownerCol = CrossTenantOwnershipResolver.ResolveDirectOwnerUserColumnName(
                ownerSnapshot,
                snapshotPkColumnName,
                tenantColumnName: directTenantCol,
                expectedUserValue: normalizedVictimUser,
                excludedTenantValue: normalizedVictimTenant,
                scannerWrittenColumns: scannerWrittenColumns,
                entityOwnershipResolver: entityOwnershipResolver);

            if (!string.IsNullOrWhiteSpace(ownerCol)
                && !CrossTenantOwnershipResolver.IsAuditActorColumnName(ownerCol)
                && ownerSnapshot.ColumnValues.TryGetValue(ownerCol, out string? rawOwnerVal)
                && !string.IsNullOrWhiteSpace(rawOwnerVal))
            {
                string trimmedOwnerVal = rawOwnerVal.Trim();
                bool matchesVictim = string.Equals(trimmedOwnerVal, normalizedVictimUser, StringComparison.OrdinalIgnoreCase);
                bool distinctFromAttacker = string.IsNullOrWhiteSpace(normalizedAttackerUser)
                    || string.Equals(normalizedAttackerUser, normalizedVictimUser, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(trimmedOwnerVal, normalizedAttackerUser, StringComparison.OrdinalIgnoreCase);

                if (matchesVictim && distinctFromAttacker)
                {
                    bool isHintColumn = CrossTenantOwnershipResolver.IsOwnerUserColumnNameHint(ownerCol)
                        || (entityOwnershipResolver?.GetTableOwnership(ownerSnapshot.TableName ?? ownerSnapshot.EntityTypeName) is { UserOwnershipHopCount: 1 } info
                            && info.DirectUserFkColumns.Any(c => string.Equals(c, ownerCol, StringComparison.OrdinalIgnoreCase)));
                    bool corroborated = true;
                    if (!isHintColumn
                        && attackerBaselineSnapshot is { Found: true }
                        && !string.IsNullOrWhiteSpace(normalizedAttackerUser)
                        && !string.Equals(normalizedAttackerUser, normalizedVictimUser, StringComparison.OrdinalIgnoreCase))
                    {
                        corroborated = attackerBaselineSnapshot.ColumnValues.TryGetValue(ownerCol, out string? atkVal)
                            && !string.IsNullOrWhiteSpace(atkVal)
                            && string.Equals(atkVal.Trim(), normalizedAttackerUser, StringComparison.OrdinalIgnoreCase);
                    }

                    if (corroborated)
                    {
                        return new SameTenantGateDecision(
                            HasOwnershipOrAuthProof: true,
                            Verdict: "Approved",
                            RecommendedSeverity: MSecuritySeverity.Critical,
                            Reason: "DirectOwnerUserColumnMatched",
                            ProofSource: "DirectOwnerUserColumn",
                            GateEvidence:
                                $"SameTenantGate=Approved; Operation={operationKind}; ProofSource=DirectOwnerUserColumn; Column={tableLabel}.{ownerCol}; VictimUser={normalizedVictimUser}");
                    }
                }
            }
        }

        // Proof (c): Observed application SQL filters the target table by a non-audit caller user column.
        // Require that the target row itself (when column value is present) actually belongs to the victim
        // and NOT to the attacker (prevents approving when targetEntityId belongs to attackerUserId).
        if (appProvenUserFilters is { Count: > 0 } && ownerSnapshot is not null)
        {
            string normSnapTable = CrossTenantOwnershipResolver.NormalizeTableOrEntityName(ownerSnapshot.TableName);
            string normSnapEntity = CrossTenantOwnershipResolver.NormalizeTableOrEntityName(ownerSnapshot.EntityTypeName);

            foreach (ObservedUserOwnershipFilterProof proof in appProvenUserFilters)
            {
                if (string.IsNullOrWhiteSpace(proof.TableName)
                    || string.IsNullOrWhiteSpace(proof.UserColumnName)
                    || CrossTenantOwnershipResolver.IsAuditActorColumnName(proof.UserColumnName))
                {
                    continue;
                }

                string normProofTable = CrossTenantOwnershipResolver.NormalizeTableOrEntityName(proof.TableName);
                if (string.IsNullOrEmpty(normProofTable))
                {
                    continue;
                }

                bool tableMatches = (!string.IsNullOrEmpty(normSnapTable)
                        && string.Equals(normProofTable, normSnapTable, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(normSnapEntity)
                        && string.Equals(normProofTable, normSnapEntity, StringComparison.OrdinalIgnoreCase));

                if (tableMatches)
                {
                    if (ownerSnapshot.ColumnValues.TryGetValue(proof.UserColumnName, out string? storedFilterColVal)
                        && !string.IsNullOrWhiteSpace(storedFilterColVal))
                    {
                        string trimmedStored = storedFilterColVal.Trim();
                        bool storedMatchesAttacker = !string.IsNullOrWhiteSpace(normalizedAttackerUser)
                            && string.Equals(trimmedStored, normalizedAttackerUser, StringComparison.OrdinalIgnoreCase);
                        bool storedMatchesVictim = !string.IsNullOrWhiteSpace(normalizedVictimUser)
                            && string.Equals(trimmedStored, normalizedVictimUser, StringComparison.OrdinalIgnoreCase);

                        if (storedMatchesAttacker && !storedMatchesVictim)
                        {
                            return new SameTenantGateDecision(
                                HasOwnershipOrAuthProof: false,
                                Verdict: "NotEvaluated",
                                RecommendedSeverity: MSecuritySeverity.Info,
                                Reason: "TargetRowOwnedByAttacker",
                                ProofSource: "ObservedSqlUserFilterRowMismatch",
                                GateEvidence:
                                    $"SameTenantGate=Blocked; Operation={operationKind}; Reason=TargetRowOwnedByAttacker; Column={proof.TableName}.{proof.UserColumnName}={trimmedStored}; AttackerUser={normalizedAttackerUser}; VictimUser={normalizedVictimUser ?? "none"}");
                        }

                        if (!string.IsNullOrWhiteSpace(normalizedVictimUser) && !storedMatchesVictim)
                        {
                            return new SameTenantGateDecision(
                                HasOwnershipOrAuthProof: false,
                                Verdict: "NotEvaluated",
                                RecommendedSeverity: MSecuritySeverity.Info,
                                Reason: "TargetRowNotOwnedByVictim",
                                ProofSource: "ObservedSqlUserFilterRowMismatch",
                                GateEvidence:
                                    $"SameTenantGate=Blocked; Operation={operationKind}; Reason=TargetRowNotOwnedByVictim; Column={proof.TableName}.{proof.UserColumnName}={trimmedStored}; VictimUser={normalizedVictimUser}");
                        }
                    }

                    return new SameTenantGateDecision(
                        HasOwnershipOrAuthProof: true,
                        Verdict: "Approved",
                        RecommendedSeverity: MSecuritySeverity.Critical,
                        Reason: "ObservedSqlUserOwnershipFilter",
                        ProofSource: "ObservedSqlUserFilter",
                        GateEvidence:
                            $"SameTenantGate=Approved; Operation={operationKind}; ProofSource=ObservedSqlUserFilter; Filter={proof.TableName}.{proof.UserColumnName}; SqlExcerpt={proof.SqlExcerpt}");
                }
            }
        }

        return new SameTenantGateDecision(
            HasOwnershipOrAuthProof: false,
            Verdict: "NotEvaluated",
            RecommendedSeverity: MSecuritySeverity.Info,
            Reason: "NoUserOwnershipEvidence",
            ProofSource: "None",
            GateEvidence:
                $"SameTenantGate=Blocked; Operation={operationKind}; Reason=NoUserOwnershipEvidence; EndpointDeclaresScope=False; VictimUser={normalizedVictimUser ?? "none"}; AttackerUser={normalizedAttackerUser ?? "none"}; Table={tableLabel}");
    }

    private static string? ResolvePkColumnNameForSameTenant(FlowEntityRowSnapshot snapshot, string? targetEntityId)
    {
        string? effectiveKey = !string.IsNullOrWhiteSpace(targetEntityId)
            ? targetEntityId.Trim()
            : (string.IsNullOrWhiteSpace(snapshot.KeyValue) ? null : snapshot.KeyValue.Trim());
        if (string.IsNullOrWhiteSpace(effectiveKey))
        {
            return null;
        }

        foreach ((string colName, string? colVal) in snapshot.ColumnValues)
        {
            if (string.IsNullOrWhiteSpace(colVal))
            {
                continue;
            }

            if (string.Equals(colVal.Trim(), effectiveKey, StringComparison.OrdinalIgnoreCase))
            {
                string norm = CrossTenantOwnershipResolver.NormalizeColumnIdentifier(colName);
                if (CrossTenantOwnershipResolver.PrimaryIdColumnNameHints.Contains(norm)
                    || norm.EndsWith("id", StringComparison.OrdinalIgnoreCase))
                {
                    return norm;
                }
            }
        }

        return null;
    }

    private static string? ResolveExpectedVictimTenantForGate(
        RowOwnershipResolution ownership,
        FlowEntityRowSnapshot? ownerSnapshot,
        string? victimTenantId,
        string? ownerCreatedStoredTenant,
        string? attackerTenantId,
        FlowEntityRowSnapshot? ownerCreatedBaselineSnapshot,
        FlowEntityRowSnapshot? attackerBaselineSnapshot,
        string? victimUserId,
        IReadOnlySet<string>? scannerWrittenColumns)
    {
        string? preferredFkKey = CrossTenantOwnershipResolver.TryExtractResolvedParentFkKey(ownership, ownerSnapshot);
        string? preferredLinkTable = CrossTenantOwnershipResolver.TryExtractResolvedLinkTableName(ownership);
        string? preferredDirectCol = null;
        if (ownership.ProofSource == RowOwnershipProofSource.DirectColumn
            && !string.IsNullOrWhiteSpace(ownership.ResolutionPath))
        {
            int lastDot = ownership.ResolutionPath.LastIndexOf('.');
            if (lastDot >= 0 && lastDot + 1 < ownership.ResolutionPath.Length)
            {
                preferredDirectCol = ownership.ResolutionPath[(lastDot + 1)..].Trim();
            }
        }

        string? attackerBaselineStored = null;
        if (attackerBaselineSnapshot is { Found: true }
            && CrossTenantOwnershipResolver.TryReadEffectiveRowTenant(
                attackerBaselineSnapshot,
                preferredDirectTenantColumn: preferredDirectCol,
                expectedTenantValue: attackerTenantId,
                excludedUserValue: null,
                out string? rawAtkStored,
                preferredParentFkKey: preferredFkKey,
                preferredLinkTableName: preferredLinkTable,
                scannerWrittenColumns: scannerWrittenColumns)
            && !string.IsNullOrWhiteSpace(rawAtkStored))
        {
            attackerBaselineStored = rawAtkStored.Trim();
        }

        if (!string.IsNullOrWhiteSpace(ownerCreatedStoredTenant))
        {
            string trimmed = ownerCreatedStoredTenant.Trim();
            if (string.IsNullOrWhiteSpace(attackerBaselineStored)
                || !string.Equals(trimmed, attackerBaselineStored, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
        }

        if (ownerCreatedBaselineSnapshot is { Found: true }
            && CrossTenantOwnershipResolver.TryReadEffectiveRowTenant(
                ownerCreatedBaselineSnapshot,
                preferredDirectTenantColumn: preferredDirectCol,
                expectedTenantValue: victimTenantId,
                excludedUserValue: victimUserId,
                out string? rawOwnStored,
                preferredParentFkKey: preferredFkKey,
                preferredLinkTableName: preferredLinkTable,
                scannerWrittenColumns: scannerWrittenColumns)
            && !string.IsNullOrWhiteSpace(rawOwnStored))
        {
            string trimmedOwn = rawOwnStored.Trim();
            if (string.IsNullOrWhiteSpace(attackerBaselineStored)
                || !string.Equals(trimmedOwn, attackerBaselineStored, StringComparison.OrdinalIgnoreCase))
            {
                return trimmedOwn;
            }
        }

        // Mapped internal tenant key space proven by attacker baseline (e.g. "T-1111" vs "T-2222" while JWTs carry GUIDs).
        if (ownership.Kind == RowOwnershipKind.Tenant
            && !string.IsNullOrWhiteSpace(ownership.TenantId)
            && !string.IsNullOrWhiteSpace(attackerBaselineStored)
            && !string.IsNullOrWhiteSpace(attackerTenantId)
            && !string.Equals(attackerBaselineStored, attackerTenantId.Trim(), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(attackerBaselineStored, ownership.TenantId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return ownership.TenantId.Trim();
        }

        return string.IsNullOrWhiteSpace(victimTenantId) ? null : victimTenantId.Trim();
    }
}
