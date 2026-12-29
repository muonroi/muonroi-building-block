using Muonroi.Pdf.Abstractions.Policy;

namespace Muonroi.Pdf.Abstractions.Exceptions;

/// <summary>
/// Thrown when PDF policy validation rejects the document. Carries the full
/// <see cref="Violations"/> list. An empty/null list from a custom policy is
/// tolerated (reported as a generic rejection) instead of masking the
/// rejection with an indexing exception.
/// </summary>
public sealed class PdfPolicyException : PdfException
{
    /// <summary>Creates the exception from the policy violations.</summary>
    public PdfPolicyException(IReadOnlyList<PolicyViolation>? violations)
        : base(
            violations is { Count: > 0 } ? violations[0].RuleId : "policy.rejected",
            violations is { Count: > 0 }
                ? string.Join(", ", violations.Select(v => v.RuleId))
                : "policy.rejected",
            violations is { Count: > 0 }
                ? $"PDF policy validation failed with {violations.Count} violation(s): {violations[0].RuleId}"
                : "PDF policy validation failed (policy rejected without reporting violations).")
    {
        Violations = violations ?? [];
    }

    /// <summary>All policy violations detected during the policy gate check, in evaluation order.</summary>
    public IReadOnlyList<PolicyViolation> Violations { get; }
}
