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
/// Authoritative gate decision produced by <see cref="CrossTenantVerdictGate"/> for every cross-tenant Critical finding candidate.
/// </summary>
/// <param name="AllowCritical">Whether both ownership and exact operation proof passed, permitting a <see cref="MSecuritySeverity.Critical"/> <c>ConfirmedFail</c>.</param>
/// <param name="Verdict">Recommended verdict (<c>ConfirmedFail</c> when approved, or <c>NotEvaluated</c> when blocked).</param>
/// <param name="MaxAllowedSeverity">Maximum severity permitted by the gate (<see cref="MSecuritySeverity.Critical"/> when approved, <see cref="MSecuritySeverity.Info"/> when blocked).</param>
/// <param name="Reason">Machine-readable verdict reason code.</param>
/// <param name="Ownership">Underlying row ownership resolution from <see cref="CrossTenantOwnershipResolver"/>.</param>
/// <param name="GateEvidence">Structured diagnostic evidence string suitable for audit findings and verification records.</param>
public sealed record CrossTenantGateDecision(
    bool AllowCritical,
    string Verdict,
    MSecuritySeverity MaxAllowedSeverity,
    string Reason,
    RowOwnershipResolution Ownership,
    string GateEvidence);

/// <summary>
/// Single authoritative gate controlling every cross-tenant <see cref="MSecuritySeverity.Critical"/> verdict
/// across Law 1, Law 2, Law 4, Tier A, C3, C8a/C8b/C8d, and Enterprise simulation runners.
/// A cross-tenant Critical requires BOTH:
/// (1) <see cref="CrossTenantOwnershipResolver"/> resolving the target row to <see cref="RowOwnershipKind.Tenant"/> (victim tenant), AND
/// (2) exact row identity/canary disclosure proof (for reads) or verified target-row database mutation (for writes/deletes).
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
    /// Evaluates whether a cross-tenant read/disclosure check may emit a <see cref="MSecuritySeverity.Critical"/> <c>ConfirmedFail</c>.
    /// </summary>
    /// <param name="ownerSnapshot">Captured database snapshot of the victim target row.</param>
    /// <param name="hasExactRowIdentityOrCanaryProof">Whether the attacker response contains verified exact victim row identity, a PK-backed foreign-tenant row, a scanner-generated victim canary, or a DB-proven non-audit exclusive field match.</param>
    /// <param name="victimTenantId">Optional victim persona tenant identifier.</param>
    /// <param name="ownerCreatedStoredTenant">Optional stored tenant value captured from an owner-created baseline row.</param>
    /// <param name="attackerTenantId">Optional attacker persona tenant identifier.</param>
    /// <param name="isSingleTenantProfile">Whether the audit runs under <see cref="SecurityAuditProfile.SingleTenant"/>.</param>
    /// <param name="isDeclaredSharedTenantResource">Whether the resource family is explicitly declared shared across tenants.</param>
    /// <param name="ownerCreatedBaselineSnapshot">Optional snapshot of an owner-created baseline row in the same table.</param>
    /// <param name="attackerBaselineSnapshot">Optional snapshot of an attacker-created baseline row in the same table.</param>
    /// <param name="victimUserId">Optional victim user identifier.</param>
    /// <param name="targetEntityId">Optional target primary key value.</param>
    /// <param name="approvedReason">Reason code emitted when the gate approves Critical.</param>
    /// <returns>The <see cref="CrossTenantGateDecision"/>.</returns>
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
        string approvedReason = "UnauthorizedDisclosureConfirmedBySnapshot")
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
            approvedReason: approvedReason);

    /// <summary>
    /// Evaluates whether a cross-tenant write or delete check may emit a <see cref="MSecuritySeverity.Critical"/> <c>ConfirmedFail</c>.
    /// </summary>
    /// <param name="ownerSnapshot">Captured database snapshot of the victim target row before mutation.</param>
    /// <param name="hasVerifiedTargetRowMutation">Whether database observation proved the target row was changed, deleted, or mutated via peer SQL write.</param>
    /// <param name="victimTenantId">Optional victim persona tenant identifier.</param>
    /// <param name="ownerCreatedStoredTenant">Optional stored tenant value captured from an owner-created baseline row.</param>
    /// <param name="attackerTenantId">Optional attacker persona tenant identifier.</param>
    /// <param name="isSingleTenantProfile">Whether the audit runs under <see cref="SecurityAuditProfile.SingleTenant"/>.</param>
    /// <param name="isDeclaredSharedTenantResource">Whether the resource family is explicitly declared shared across tenants.</param>
    /// <param name="ownerCreatedBaselineSnapshot">Optional snapshot of an owner-created baseline row in the same table.</param>
    /// <param name="attackerBaselineSnapshot">Optional snapshot of an attacker-created baseline row in the same table.</param>
    /// <param name="victimUserId">Optional victim user identifier.</param>
    /// <param name="targetEntityId">Optional target primary key value.</param>
    /// <param name="approvedReason">Reason code emitted when the gate approves Critical.</param>
    /// <returns>The <see cref="CrossTenantGateDecision"/>.</returns>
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
        string approvedReason = "UnauthorizedDbMutationConfirmed")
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
            approvedReason: approvedReason);

    /// <summary>
    /// Evaluates the single cross-tenant Critical verdict gate for the specified <paramref name="operationKind"/>.
    /// </summary>
    /// <param name="operationKind">Whether the operation is a read or write/delete.</param>
    /// <param name="ownerSnapshot">Captured database snapshot of the victim target row.</param>
    /// <param name="hasOperationProof">Whether operation-specific proof (exact row/canary disclosure or verified target row mutation) holds.</param>
    /// <param name="victimTenantId">Optional victim persona tenant identifier.</param>
    /// <param name="ownerCreatedStoredTenant">Optional stored tenant value captured from an owner-created baseline row.</param>
    /// <param name="attackerTenantId">Optional attacker persona tenant identifier.</param>
    /// <param name="isSingleTenantProfile">Whether the audit runs under <see cref="SecurityAuditProfile.SingleTenant"/>.</param>
    /// <param name="isDeclaredSharedTenantResource">Whether the resource family is explicitly declared shared across tenants.</param>
    /// <param name="ownerCreatedBaselineSnapshot">Optional snapshot of an owner-created baseline row in the same table.</param>
    /// <param name="attackerBaselineSnapshot">Optional snapshot of an attacker-created baseline row in the same table.</param>
    /// <param name="victimUserId">Optional victim user identifier.</param>
    /// <param name="targetEntityId">Optional target primary key value.</param>
    /// <param name="approvedReason">Optional override reason code when approved.</param>
    /// <returns>The <see cref="CrossTenantGateDecision"/>.</returns>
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
        string? approvedReason = null)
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
            targetEntityId: targetEntityId);

        if (ownership.Kind != RowOwnershipKind.Tenant)
        {
            return new CrossTenantGateDecision(
                AllowCritical: false,
                Verdict: "NotEvaluated",
                MaxAllowedSeverity: MSecuritySeverity.Info,
                Reason: ownership.Reason,
                Ownership: ownership,
                GateEvidence:
                    $"CrossTenantGate=Blocked; Operation={operationKind}; Ownership={ownership.Kind}; OwnershipReason={ownership.Reason}; OwnershipPath={ownership.ResolutionPath}");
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
                    $"CrossTenantGate=Blocked; Operation={operationKind}; Ownership=Tenant({ownership.TenantId}); OwnershipPath={ownership.ResolutionPath}; Proof=False; Reason={proofReason}");
        }

        string effectiveApprovedReason = !string.IsNullOrWhiteSpace(approvedReason)
            ? approvedReason.Trim()
            : operationKind == CrossTenantOperationKind.Read
                ? "UnauthorizedDisclosureConfirmedBySnapshot"
                : "UnauthorizedDbMutationConfirmed";

        return new CrossTenantGateDecision(
            AllowCritical: true,
            Verdict: "ConfirmedFail",
            MaxAllowedSeverity: MSecuritySeverity.Critical,
            Reason: effectiveApprovedReason,
            Ownership: ownership,
            GateEvidence:
                $"CrossTenantGate=Approved; Operation={operationKind}; Ownership=Tenant({ownership.TenantId}); Path={ownership.ResolutionPath}");
    }
}
