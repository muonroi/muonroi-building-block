namespace Muonroi.RuleEngine.Runtime.Rules;

/// <summary>
/// Binds one stored workflow of <see cref="RulesEngineService"/> to the common
/// <see cref="IDecisionExecutor{TContext}"/> contract, so a dynamic workflow can be
/// executed interchangeably with the Core orchestrator, the Runtime
/// <see cref="RuleEngine{T}"/>, and the decision-table executor, always returning
/// final facts plus the same <see cref="DecisionTrace"/> shape.
/// </summary>
/// <typeparam name="TContext">Type of the execution context.</typeparam>
/// <param name="service">Workflow execution service.</param>
/// <param name="workflowName">Stored workflow to execute.</param>
public sealed class RulesEngineDecisionExecutor<TContext>(
    RulesEngineService service,
    string workflowName) : IDecisionExecutor<TContext>
{
    /// <inheritdoc/>
    public string Source => "Muonroi.RuleEngine.Runtime.RulesEngineService";

    /// <inheritdoc/>
    public async Task<DecisionExecutionResult> ExecuteWithTraceAsync(
        TContext context,
        IReadOnlyDictionary<string, object?>? initialFacts = null,
        CancellationToken cancellationToken = default)
    {
        OrchestratorResult result = await service.ExecuteWithTraceAsync(
            workflowName, context, initialFacts, cancellationToken);
        return new DecisionExecutionResult(
            result.IsSuccess,
            result.Facts,
            MGuard.NotNull(result.Trace),
            result.Errors,
            result.RuleResults,
            result.CompensationErrors);
    }

    /// <inheritdoc/>
    public Task<DecisionExecutionResult> ExecuteAsync(
        TContext context,
        DecisionExecutionOptions options,
        IReadOnlyDictionary<string, object?>? initialFacts = null,
        CancellationToken cancellationToken = default)
        => service.ExecuteAsync(workflowName, context, options, initialFacts, cancellationToken);
}
