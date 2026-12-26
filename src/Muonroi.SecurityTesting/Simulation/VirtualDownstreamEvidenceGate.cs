namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Outcome produced by <see cref="VirtualDownstreamEvidenceGate"/> when evaluating whether an oracle
/// verdict may rely on HTTP response status/body after a request hit a virtualized downstream stub.
/// </summary>
public enum VirtualDownstreamEvidenceOutcome
{
    /// <summary>
    /// No virtualized HTTP or gRPC downstream stub was hit during the request(s).
    /// Standard oracle evaluation applies.
    /// </summary>
    NotApplicable = 0,

    /// <summary>
    /// A virtualized downstream stub was hit, but concrete target-data database evidence
    /// directly proves a security failure.
    /// </summary>
    AllowFailFromDbProof = 1,

    /// <summary>
    /// A virtualized downstream stub was hit, but substantive owner-tenant domain database writes
    /// directly prove the safe owner path.
    /// </summary>
    AllowPassFromDbProof = 2,

    /// <summary>
    /// A virtualized downstream stub was hit and no concrete target-data database evidence proves
    /// either <c>Fail</c> or <c>Pass</c>. The oracle MUST emit <c>NotEvaluated</c> with
    /// <see cref="VirtualDownstreamEvidenceGate.NotEvaluatedReason"/>.
    /// </summary>
    RequireNotEvaluated = 3
}

/// <summary>
/// Decision returned by <see cref="VirtualDownstreamEvidenceGate.Evaluate(bool, bool, bool, bool)"/>.
/// </summary>
/// <param name="Outcome">The gating outcome.</param>
/// <param name="Reason">Canonical reason code when <see cref="MustDegradeToNotEvaluated"/> is <see langword="true"/>.</param>
/// <param name="Evidence">Structured evidence key-value pairs describing the virtualized downstream gate decision.</param>
public sealed record VirtualDownstreamEvidenceDecision(
    VirtualDownstreamEvidenceOutcome Outcome,
    string Reason,
    string Evidence)
{
    /// <summary>
    /// Gets a value indicating whether the caller MUST emit <c>NotEvaluated</c> with
    /// <see cref="VirtualDownstreamEvidenceGate.NotEvaluatedReason"/> and suppress any
    /// <c>Pass</c> or <c>Fail</c> verdict derived solely from HTTP status or response body.
    /// </summary>
    public bool MustDegradeToNotEvaluated => Outcome == VirtualDownstreamEvidenceOutcome.RequireNotEvaluated;
}

/// <summary>
/// Unified V1 oracle law governing virtualized HTTP and gRPC downstream stubs across all security oracles
/// (<c>MSEC101</c>, <c>MSEC103</c>, <c>MSEC204</c>, and combinatorial flow chains <c>C1</c>–<c>C9</c>/<c>TierA</c>).
/// <para>
/// Law: Once a request hits a virtualized downstream stub (HTTP or gRPC), its HTTP status code and response
/// body MUST NEVER be used as <c>Pass</c> or <c>Fail</c> proof — even when SQL queries (such as permission
/// or user-profile <c>SELECT</c> lookups) executed during the same request. Only concrete database evidence
/// directly tied to the target data can establish <c>Fail</c> or <c>Pass</c>; otherwise the oracle MUST
/// record <c>NotEvaluated</c> (<see cref="NotEvaluatedReason"/>).
/// </para>
/// </summary>
public static class VirtualDownstreamEvidenceGate
{
    /// <summary>
    /// Canonical <c>NotEvaluated</c> reason emitted whenever a verdict would otherwise rely on a
    /// response sourced from a virtualized HTTP or gRPC downstream stub without concrete target DB proof.
    /// </summary>
    public const string NotEvaluatedReason = "ResponseSourcedFromVirtualDownstreamStub";

    /// <summary>
    /// Evaluates the unified virtualized-downstream evidence law for separate HTTP and gRPC stub flags.
    /// </summary>
    /// <param name="hitVirtualHttp">Whether any evaluated request hit a virtualized outbound HTTP stub.</param>
    /// <param name="hitVirtualGrpc">Whether any evaluated request hit a virtualized outbound gRPC stub.</param>
    /// <param name="hasTargetDbFailProof">
    /// Whether concrete database evidence tied directly to the target data proves a violation
    /// (for example: victim row mutated/deleted in DB, real DB-read victim-exclusive value disclosed,
    /// substantive target-table SQL writes executed on an unauthorized or duplicate transition, or SQL write
    /// targeting a spoofed/foreign tenant database).
    /// </param>
    /// <param name="hasOwnerTenantDomainWritePassProof">
    /// Whether concrete substantive domain SQL writes scoped to the owner's tenant directly prove the safe
    /// owner-tenant path without relying on virtualized HTTP status/body.
    /// </param>
    /// <returns>The gating decision.</returns>
    public static VirtualDownstreamEvidenceDecision Evaluate(
        bool hitVirtualHttp,
        bool hitVirtualGrpc,
        bool hasTargetDbFailProof,
        bool hasOwnerTenantDomainWritePassProof = false)
    {
        if (!hitVirtualHttp && !hitVirtualGrpc)
        {
            return new VirtualDownstreamEvidenceDecision(
                VirtualDownstreamEvidenceOutcome.NotApplicable,
                Reason: string.Empty,
                Evidence: "VirtualHttpStub=False; VirtualGrpcStub=False");
        }

        string stubSegment = $"VirtualHttpStub={hitVirtualHttp}; VirtualGrpcStub={hitVirtualGrpc}";

        if (hasTargetDbFailProof)
        {
            return new VirtualDownstreamEvidenceDecision(
                VirtualDownstreamEvidenceOutcome.AllowFailFromDbProof,
                Reason: string.Empty,
                Evidence: $"{stubSegment}; TargetDbFailProof=True");
        }

        if (hasOwnerTenantDomainWritePassProof)
        {
            return new VirtualDownstreamEvidenceDecision(
                VirtualDownstreamEvidenceOutcome.AllowPassFromDbProof,
                Reason: string.Empty,
                Evidence: $"{stubSegment}; OwnerTenantDomainWriteProof=True");
        }

        return new VirtualDownstreamEvidenceDecision(
            VirtualDownstreamEvidenceOutcome.RequireNotEvaluated,
            Reason: NotEvaluatedReason,
            Evidence: $"{stubSegment}; TargetDbFailProof=False; OwnerTenantDomainWriteProof=False");
    }

    /// <summary>
    /// Evaluates the unified virtualized-downstream evidence law when HTTP and gRPC stub flags are combined.
    /// </summary>
    /// <param name="hitVirtualDownstream">Whether any evaluated request hit a virtualized HTTP or gRPC stub.</param>
    /// <param name="hasTargetDbFailProof">Whether concrete target-data database evidence proves a failure.</param>
    /// <param name="hasOwnerTenantDomainWritePassProof">Whether substantive owner-tenant domain SQL writes prove a pass.</param>
    /// <returns>The gating decision.</returns>
    public static VirtualDownstreamEvidenceDecision Evaluate(
        bool hitVirtualDownstream,
        bool hasTargetDbFailProof,
        bool hasOwnerTenantDomainWritePassProof = false)
    {
        if (!hitVirtualDownstream)
        {
            return new VirtualDownstreamEvidenceDecision(
                VirtualDownstreamEvidenceOutcome.NotApplicable,
                Reason: string.Empty,
                Evidence: "VirtualDownstreamStub=False");
        }

        if (hasTargetDbFailProof)
        {
            return new VirtualDownstreamEvidenceDecision(
                VirtualDownstreamEvidenceOutcome.AllowFailFromDbProof,
                Reason: string.Empty,
                Evidence: "VirtualDownstreamStub=True; TargetDbFailProof=True");
        }

        if (hasOwnerTenantDomainWritePassProof)
        {
            return new VirtualDownstreamEvidenceDecision(
                VirtualDownstreamEvidenceOutcome.AllowPassFromDbProof,
                Reason: string.Empty,
                Evidence: "VirtualDownstreamStub=True; OwnerTenantDomainWriteProof=True");
        }

        return new VirtualDownstreamEvidenceDecision(
            VirtualDownstreamEvidenceOutcome.RequireNotEvaluated,
            Reason: NotEvaluatedReason,
            Evidence: "VirtualDownstreamStub=True; TargetDbFailProof=False; OwnerTenantDomainWriteProof=False");
    }
}
