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
