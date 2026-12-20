using Muonroi.Core.Abstractions.Enums;
using Muonroi.Core.Abstractions.Models;
using Muonroi.RuleEngine.Core.Contributors;
using Muonroi.RuleEngine.Core.Tracing;

namespace Muonroi.RuleEngine.Core.Tests;

public sealed class ContributorsAndTracingTests
{
    [Fact]
    public async Task RuleFlowManifestContributor_ContributeAsync_PopulatesManifestAndIsIdempotent()
    {
        RuleFlowManifestContributor contributor = new();
        Assert.Equal(140, contributor.Order);
        Assert.Equal("rule-flow", contributor.ModuleId);
        Assert.Equal("Enterprise", contributor.RequiredTier);

        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        MUiEngineManifest manifest = new();
        UiEngineManifestContext context = new()
        {
            Manifest = manifest,
            Services = services,
            TenantTier = "Enterprise",
            TenantId = "tenant-1"
        };

        // First call populates everything
        await contributor.ContributeAsync(context);

        Assert.True(manifest.ComponentRegistry.Components.ContainsKey("rule-flow-designer"));
        MUiEngineComponentDescriptor descriptor = manifest.ComponentRegistry.Components["rule-flow-designer"];
        Assert.Equal("rule-flow-designer", descriptor.ComponentType);
        Assert.Equal("/assets/muonroi-rule-components.iife.js", descriptor.BundleUrl);
        Assert.Equal("/assets/muonroi-rule-components.css", descriptor.CssUrl);
        Assert.Equal("mu-rule-flow-designer", descriptor.CustomElementTag);
        Assert.True(descriptor.IsLazyLoaded);
        Assert.Equal("Enterprise", descriptor.RequiredTier);

        Assert.Single(manifest.Screens);
        MUiEngineScreen screen = manifest.Screens[0];
        Assert.Equal("Rule Flow Designer", screen.Title);
        Assert.Equal("/rule-engine/flow", screen.Route);
        Assert.Equal("rule-flow", screen.RequiredCapability);
        Assert.Single(screen.Components);
        Assert.Equal("main", screen.Components[0].Slot);

        Assert.Single(manifest.Actions);
        MUiEngineAction action = manifest.Actions[0];
        Assert.Equal("RuleEngine.Flow.Save", action.PermissionName);
        Assert.Equal("Save Rule Flow", action.Label);
        Assert.Equal("/api/v1/rule-engine/flow", action.Route);
        Assert.Equal("submit", action.ActionType);

        Assert.Single(manifest.DataSources);
        MUiEngineDataSource ds = manifest.DataSources[0];
        Assert.Equal("/api/v1/rule-engine/flow", ds.EndpointPath);
        Assert.Equal("GET", ds.HttpMethod);
        Assert.Equal("RuleFlowGraphResponse", ds.ResponseModel);

        Assert.Single(manifest.NavigationGroups);
        MUiEngineNavigationGroup navGroup = manifest.NavigationGroups[0];
        Assert.Equal("rule-engine", navGroup.GroupName);
        Assert.Equal("Rule Engine", navGroup.GroupDisplayName);
        Assert.Single(navGroup.Items);
        Assert.Equal("Rule Flow", navGroup.Items[0].Title);
        Assert.Equal(PermissionType.Menu, navGroup.Items[0].Type);
        Assert.Equal(50, navGroup.Items[0].Order);

        // Second call must be idempotent (exercises all false branches of duplicate checks)
        await contributor.ContributeAsync(context);

        Assert.Single(manifest.Screens);
        Assert.Single(manifest.Actions);
        Assert.Single(manifest.DataSources);
        Assert.Single(manifest.NavigationGroups);
        Assert.Single(manifest.NavigationGroups[0].Items);
    }

    [Fact]
    public void RuleTraceEntry_DefaultsAndProperties_WorkCorrectly()
    {
        RuleTraceEntry defaults = new();
        Assert.False(string.IsNullOrWhiteSpace(defaults.TraceId));
        Assert.Null(defaults.TraceSessionId);
        Assert.Null(defaults.ParentNodeId);
        Assert.Equal(string.Empty, defaults.TenantId);
        Assert.Equal(string.Empty, defaults.CorrelationId);
        Assert.Equal(string.Empty, defaults.UserId);
        Assert.Equal(string.Empty, defaults.SourceType);
        Assert.Equal(string.Empty, defaults.RuleName);
        Assert.Equal(string.Empty, defaults.RuleSetVersion);
        Assert.Equal(RuleTracePhase.BeforeEval, defaults.Phase);
        Assert.True(defaults.ExecutedAt <= DateTimeOffset.UtcNow.AddSeconds(5));
        Assert.Equal(0, defaults.ElapsedMs);
        Assert.False(defaults.IsSuccess);
        Assert.Null(defaults.FailureReason);
        Assert.Null(defaults.ExceptionType);
        Assert.Null(defaults.ExceptionMessage);
        Assert.Null(defaults.InputFactsJson);
        Assert.Null(defaults.OutputFactsJson);
        Assert.Null(defaults.ChangedFactKeys);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        IReadOnlyList<string> changedKeys = ["k1", "k2"];
        RuleTraceEntry populated = new()
        {
            TraceId = "trace-1",
            TraceSessionId = "session-1",
            ParentNodeId = "parent-1",
            TenantId = "tenant-1",
            CorrelationId = "corr-1",
            UserId = "user-1",
            SourceType = "Http",
            RuleName = "RuleA",
            RuleSetVersion = "1.0.0",
            Phase = RuleTracePhase.Compensate,
            ExecutedAt = now,
            ElapsedMs = 42,
            IsSuccess = true,
            FailureReason = "none",
            ExceptionType = "System.Exception",
            ExceptionMessage = "boom",
            InputFactsJson = "{}",
            OutputFactsJson = "{\"a\":1}",
            ChangedFactKeys = changedKeys
        };

        Assert.Equal("trace-1", populated.TraceId);
        Assert.Equal("session-1", populated.TraceSessionId);
        Assert.Equal("parent-1", populated.ParentNodeId);
        Assert.Equal("tenant-1", populated.TenantId);
        Assert.Equal("corr-1", populated.CorrelationId);
        Assert.Equal("user-1", populated.UserId);
        Assert.Equal("Http", populated.SourceType);
        Assert.Equal("RuleA", populated.RuleName);
        Assert.Equal("1.0.0", populated.RuleSetVersion);
        Assert.Equal(RuleTracePhase.Compensate, populated.Phase);
        Assert.Equal(now, populated.ExecutedAt);
        Assert.Equal(42, populated.ElapsedMs);
        Assert.True(populated.IsSuccess);
        Assert.Equal("none", populated.FailureReason);
        Assert.Equal("System.Exception", populated.ExceptionType);
        Assert.Equal("boom", populated.ExceptionMessage);
        Assert.Equal("{}", populated.InputFactsJson);
        Assert.Equal("{\"a\":1}", populated.OutputFactsJson);
        Assert.Equal(changedKeys, populated.ChangedFactKeys);

        Assert.Equal(0, (int)RuleTracePhase.BeforeEval);
        Assert.Equal(1, (int)RuleTracePhase.AfterEval);
        Assert.Equal(2, (int)RuleTracePhase.AfterExec);
        Assert.Equal(3, (int)RuleTracePhase.Error);
        Assert.Equal(4, (int)RuleTracePhase.Compensate);
    }
}
