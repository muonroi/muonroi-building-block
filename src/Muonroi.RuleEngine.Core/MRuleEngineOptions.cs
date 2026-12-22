using Muonroi.RuleEngine.Abstractions.Execution;

namespace Muonroi.RuleEngine.Core;

/// <summary>
/// Runtime options for routing execution between traditional code and rule orchestration.
/// </summary>
public sealed class MRuleEngineOptions
{
    /// <summary>
    /// Gets or sets the execution mode.
    /// </summary>
    public RuleExecutionMode ExecutionMode { get; set; } = RuleExecutionMode.Rules;

    /// <summary>
    /// Gets or sets the weight for traditional execution in A/B testing.
    /// </summary>
    public double TraditionalWeight { get; set; } = 0.5d;

    /// <summary>
    /// Gets or sets the weight for rule engine execution in A/B testing.
    /// </summary>
    public double RulesWeight { get; set; } = 0.5d;

    /// <summary>
    /// Gets or sets a value indicating whether to log differences between traditional and rule engine execution.
    /// </summary>
    public bool LogDifferences { get; set; } = true;

    /// <summary>
    /// Resource limits applied to every orchestrator execution unless a call
    /// overrides them via <see cref="RuleExecutionRequest.Limits"/>.
    /// <c>null</c> applies <see cref="RuleExecutionLimits.Default"/>
    /// (60s timeout, 100,000 steps, 10,000 facts). Set individual values to
    /// <c>null</c> inside the limits to disable a guard, or use
    /// <see cref="RuleExecutionLimits.Unlimited"/> to disable all of them.
    /// </summary>
    public RuleExecutionLimits? ExecutionLimits { get; set; }

    internal double NormalizedTraditionalWeight
    {
        get
        {
            double total = TraditionalWeight + RulesWeight;
            if (total <= 0d)
            {
                return 0.5d;
            }

            return TraditionalWeight / total;
        }
    }
}
