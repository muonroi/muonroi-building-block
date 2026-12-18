using Muonroi.RuleEngine.Runtime.Telemetry;

namespace Muonroi.RuleEngine.Runtime.Tests;

public class RuntimeSmallComponentsTests
{
    private sealed class MinimalRuleSetStore : IRuleSetStore
    {
        public Task SaveAsync(string workflowName, string json, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> GetAsync(string workflowName, int? version = null, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task SetActiveVersionAsync(string workflowName, int version, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int[]> GetVersionsAsync(string workflowName, CancellationToken cancellationToken = default) => Task.FromResult(Array.Empty<int>());
    }

    [Fact]
    public async Task NullRuleTraceStore_SaveAndQuery_BehaveAsNoOp()
    {
        NullRuleTraceStore store = new();
        RuleTraceEntry entry = new()
        {
            TraceId = "t-1",
            TenantId = "tenant-1",
            CorrelationId = "corr-1"
        };

        await store.SaveAsync(entry, TimeSpan.FromMinutes(5));
        IReadOnlyList<RuleTraceEntry> results = await store.QueryAsync("tenant-1", "corr-1", DateTimeOffset.UtcNow);
        results.Should().BeEmpty();
    }

    [Fact]
    public async Task NullRuleDebuggerModeService_AllMethods_BehaveAsNoOp()
    {
        NullRuleDebuggerModeService service = new();

        await service.EnableAsync("tenant-1", TimeSpan.FromMinutes(5));
        (await service.IsDebugEnabledAsync("tenant-1")).Should().BeFalse();
        await service.SetDebugModeAsync("tenant-1", true, TimeSpan.FromMinutes(1));
        (await service.IsDebugEnabledAsync("tenant-1")).Should().BeFalse();
        await service.DisableAsync("tenant-1");
        (await service.IsDebugEnabledAsync("tenant-1")).Should().BeFalse();
    }

    [Fact]
    public async Task IRuleSetStore_DefaultInterfaceMethods_ReturnEmptyAndNull()
    {
        IRuleSetStore store = new MinimalRuleSetStore();

        IReadOnlyList<(int Version, string Status, bool IsActive, DateTimeOffset CreatedAt)> details =
            await store.GetVersionDetailsAsync("wf", limit: 5, offset: 1);
        details.Should().BeEmpty();

        int? active = await store.GetActiveVersionAsync("wf");
        active.Should().BeNull();

        IReadOnlyList<string> workflows = await store.GetWorkflowsAsync();
        workflows.Should().BeEmpty();
    }

    [Fact]
    public void RuntimeTelemetryDescriptor_ExposesExpectedNames()
    {
        RuntimeTelemetryDescriptor descriptor = new();

        descriptor.ActivitySourceNames.Should().Contain("Muonroi.Integration");
        descriptor.MeterNames.Should().Contain("Muonroi.Integration");
    }

    [Fact]
    public void RoutingExpressionEvaluator_Compile_EvaluatesFeelExpression()
    {
        RoutingExpressionEvaluator evaluator = new();
        Func<IDictionary<string, object>, bool> fn = evaluator.Compile("amount > 100");

        fn(new Dictionary<string, object> { ["amount"] = 150 }).Should().BeTrue();
        fn(new Dictionary<string, object> { ["amount"] = 50 }).Should().BeFalse();
    }
}
