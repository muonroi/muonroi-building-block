using System.Diagnostics;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Diagnostics;
using Muonroi.Core.Abstractions.Interfaces;
using Muonroi.Quota.Abstractions;
using Muonroi.RuleEngine.Abstractions.Telemetry;
using Muonroi.RuleEngine.Core.Tracing;

namespace Muonroi.RuleEngine.Core.Tests;

public sealed class RuleOrchestratorExtendedTests
{
    public sealed class TenantContext
    {
        public string? TenantId { get; init; }
        public List<string> Log { get; } = [];
    }

    private sealed class DelegateRule<TContext>(
        string code,
        string name,
        int order = 0,
        HookPoint hookPoint = HookPoint.BeforeRule,
        IReadOnlyList<string>? dependsOn = null,
        IEnumerable<Type>? dependencies = null,
        Func<TContext, FactBag, CancellationToken, Task<RuleResult>>? evaluate = null,
        Func<TContext, CancellationToken, Task>? execute = null) : IRule<TContext>
    {
        public string Code { get; } = code;
        public int Order { get; } = order;
        public IReadOnlyList<string> DependsOn { get; } = dependsOn ?? [];
        public HookPoint HookPoint { get; } = hookPoint;
        public RuleType Type => RuleType.Business;
        public string Name { get; } = name;
        public IEnumerable<Type> Dependencies { get; } = dependencies ?? [];

        public Task<RuleResult> EvaluateAsync(TContext context, FactBag facts, CancellationToken cancellationToken = default)
            => evaluate is not null ? evaluate(context, facts, cancellationToken) : Task.FromResult(RuleResult.Passed());

        public Task ExecuteAsync(TContext context, CancellationToken cancellationToken = default)
            => execute is not null ? execute(context, cancellationToken) : Task.CompletedTask;
    }

    private sealed class CompensatableDelegateRule(
        string code,
        string name,
        int order,
        Func<TenantContext, FactBag, CancellationToken, Task<RuleResult>>? evaluate = null,
        Func<TenantContext, CancellationToken, Task>? execute = null,
        Func<TenantContext, FactBag, CancellationToken, Task>? compensate = null) : ICompensatableRule<TenantContext>
    {
        public string Code { get; } = code;
        public int Order { get; } = order;
        public IReadOnlyList<string> DependsOn => [];
        public HookPoint HookPoint => HookPoint.BeforeRule;
        public RuleType Type => RuleType.Business;
        public string Name { get; } = name;
        public IEnumerable<Type> Dependencies => [];

        public Task<RuleResult> EvaluateAsync(TenantContext context, FactBag facts, CancellationToken cancellationToken = default)
            => evaluate is not null ? evaluate(context, facts, cancellationToken) : Task.FromResult(RuleResult.Passed());

        public Task ExecuteAsync(TenantContext context, CancellationToken cancellationToken = default)
            => execute is not null ? execute(context, cancellationToken) : Task.CompletedTask;

        public Task CompensateAsync(TenantContext context, FactBag facts, CancellationToken cancellationToken = default)
            => compensate is not null ? compensate(context, facts, cancellationToken) : Task.CompletedTask;
    }

    private sealed class MissingTypeDepRule : IRule<TenantContext>
    {
        public string Code => "MISSING_DEP";
        public int Order => 0;
        public IReadOnlyList<string> DependsOn => [];
        public HookPoint HookPoint => HookPoint.BeforeRule;
        public RuleType Type => RuleType.Business;
        public string Name => "MissingTypeDepRule";
        public IEnumerable<Type> Dependencies => [typeof(DelegateRule<TenantContext>)];

        public Task<RuleResult> EvaluateAsync(TenantContext context, FactBag facts, CancellationToken cancellationToken = default)
            => Task.FromResult(RuleResult.Passed());

        public Task ExecuteAsync(TenantContext context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class ThrowingHook : IHookHandler<TenantContext>
    {
        public Task HandleAsync(HookPoint point, IRule<TenantContext> rule, RuleResult result, FactBag facts, TenantContext context, TimeSpan? duration = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("hook failure");
    }

    private sealed class ThrowingListener : IRuleEventListener<TenantContext>
    {
        public Task OnRuleMatchedAsync(IRule<TenantContext> rule, TenantContext context, FactBag facts, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("matched listener failure");

        public Task OnRuleFiredAsync(IRule<TenantContext> rule, RuleResult result, FactBag facts, IReadOnlyDictionary<string, (object? OldValue, object? NewValue)> changes, TenantContext context, TimeSpan duration, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("fired listener failure");
    }

    private static ActivityListener CreateRuleEngineActivityListener()
    {
        ActivityListener listener = new()
        {
            ShouldListenTo = s => s.Name == RuleEngineTelemetry.ActivitySource.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    // ------------------------------------------------------------------ ExecuteAsync: Quotas, Telemetry, Tracing, Errors, Hooks/Listeners

    [Fact]
    public async Task ExecuteAsync_WithQuotasTracingTelemetryHooksAndListeners_FullHappyPathAndFactRemoval()
    {
        using ActivityListener activityListener = CreateRuleEngineActivityListener();
        using Activity parentActivity = new Activity("parent").Start();
        parentActivity.SetTag("tenant.id", "tenant-from-activity");

        ITenantQuotaTracker quota = Substitute.For<ITenantQuotaTracker>();
        quota.CheckQuotaAsync("t-1", QuotaType.ConcurrentExecutions, 1, Arg.Any<CancellationToken>()).Returns(true);
        quota.CheckQuotaAsync("t-1", QuotaType.RuleEvaluationsPerSecond, 1, Arg.Any<CancellationToken>()).Returns(true);

        List<RuleTraceEntry> traces = [];
        IRuleExecutionTracer tracer = Substitute.For<IRuleExecutionTracer>();
        tracer.IsEnabled("t-1").Returns(true);
        tracer.TraceAsync(Arg.Do<RuleTraceEntry>(e => traces.Add(e)), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);

        ISystemExecutionContext execCtx = Substitute.For<ISystemExecutionContext>();
        execCtx.CorrelationId.Returns("corr-123");
        execCtx.UserId.Returns("user-99");
        execCtx.SourceType.Returns("API");
        ISystemExecutionContextAccessor ctxAccessor = Substitute.For<ISystemExecutionContextAccessor>();
        ctxAccessor.Get().Returns(execCtx);

        ITraceSession traceSession = Substitute.For<ITraceSession>();
        traceSession.SessionId.Returns("sess-1");
        traceSession.BeginNode(Arg.Any<string>(), MTraceNodeType.Rule).Returns(Substitute.For<IDisposable>());
        IMTraceContext traceContext = Substitute.For<IMTraceContext>();
        traceContext.Current.Returns(traceSession);

        IMLog<RuleOrchestrator<TenantContext>> logger = Substitute.For<IMLog<RuleOrchestrator<TenantContext>>>();

        DelegateRule<TenantContext> r1 = new("R1", "Rule1", 0, evaluate: (_, facts, _) =>
        {
            facts["a"] = 1;
            facts["temp"] = "remove-me";
            return Task.FromResult(RuleResult.Passed());
        });
        DelegateRule<TenantContext> r2 = new("R2", "Rule2", 1, evaluate: (_, facts, _) =>
        {
            facts["a"] = 2; // modified
            facts.Remove("temp"); // removed -> hits DetectChanges !after.ContainsKey(key)
            return Task.FromResult(RuleResult.Passed());
        });

        // Use the secondary constructor overload to cover it too
        RuleOrchestrator<TenantContext> orchestrator = new(
            [r1, r2],
            [new ThrowingHook()],
            logger,
            [new ThrowingListener()],
            quota,
            tracer,
            ctxAccessor,
            traceContext);

        FactBag facts = await orchestrator.ExecuteAsync(new TenantContext { TenantId = "t-1" });

        Assert.Equal(2, facts.Get<int>("a"));
        Assert.False(facts.AsReadOnly().ContainsKey("temp"));
        Assert.True(traces.Count >= 6); // 3 phases x 2 rules
        Assert.All(traces, t => Assert.Equal("corr-123", t.CorrelationId));
        Assert.All(traces, t => Assert.Equal("sess-1", t.TraceSessionId));

        await quota.Received(1).IncrementUsageAsync("t-1", QuotaType.ConcurrentExecutions, 1, Arg.Any<CancellationToken>());
        await quota.Received(2).IncrementUsageAsync("t-1", QuotaType.RuleEvaluationsPerSecond, 1, Arg.Any<CancellationToken>());
        await quota.Received(1).IncrementUsageAsync("t-1", QuotaType.RuleExecutionsPerDay, 2, Arg.Any<CancellationToken>());
        await quota.Received(1).IncrementUsageAsync("t-1", QuotaType.ConcurrentExecutions, -1, Arg.Any<CancellationToken>());
        logger.Received().Error(Arg.Any<Exception>(), Arg.Is<string>(s => s.Contains("Hook execution failed")), Arg.Any<object?[]>());
        logger.Received().Error(Arg.Any<Exception>(), Arg.Is<string>(s => s.Contains("Event listener failed")), Arg.Any<object?[]>());
    }

    [Fact]
    public async Task ExecuteAsync_QuotaExceeded_ConcurrentAndPerSecond_ThrowsAndReleasesReservation()
    {
        DelegateRule<TenantContext> rule = new("R1", "Rule1");

        // 1. Concurrent quota denied
        ITenantQuotaTracker quotaConcurrentDenied = Substitute.For<ITenantQuotaTracker>();
        quotaConcurrentDenied.CheckQuotaAsync("t-1", QuotaType.ConcurrentExecutions, 1, Arg.Any<CancellationToken>()).Returns(false);
        RuleOrchestrator<TenantContext> orch1 = new([rule], [], quotaTracker: quotaConcurrentDenied);

        await Assert.ThrowsAsync<QuotaExceededException>(() => orch1.ExecuteAsync(new TenantContext { TenantId = "t-1" }));
        await quotaConcurrentDenied.DidNotReceive().IncrementUsageAsync("t-1", QuotaType.ConcurrentExecutions, -1, Arg.Any<CancellationToken>());

        // 2. Concurrent allowed, PerSecond denied -> throws and releases concurrent reservation (-1)
        ITenantQuotaTracker quotaRateDenied = Substitute.For<ITenantQuotaTracker>();
        quotaRateDenied.CheckQuotaAsync("t-1", QuotaType.ConcurrentExecutions, 1, Arg.Any<CancellationToken>()).Returns(true);
        quotaRateDenied.CheckQuotaAsync("t-1", QuotaType.RuleEvaluationsPerSecond, 1, Arg.Any<CancellationToken>()).Returns(false);
        RuleOrchestrator<TenantContext> orch2 = new([rule], [], quotaTracker: quotaRateDenied);

        await Assert.ThrowsAsync<QuotaExceededException>(() => orch2.ExecuteAsync(new TenantContext { TenantId = "t-1" }));
        await quotaRateDenied.Received(1).IncrementUsageAsync("t-1", QuotaType.ConcurrentExecutions, 1, Arg.Any<CancellationToken>());
        await quotaRateDenied.Received(1).IncrementUsageAsync("t-1", QuotaType.ConcurrentExecutions, -1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_RuleFailureEmptyErrorsAndExceptionAndFilterPointZeroExecuted()
    {
        IMLog<RuleOrchestrator<TenantContext>> logger = Substitute.For<IMLog<RuleOrchestrator<TenantContext>>>();

        // 1. FilterPoint skips all rules -> executedRuleCount == 0 -> no RuleExecutionsPerDay increment
        ITenantQuotaTracker quota = Substitute.For<ITenantQuotaTracker>();
        quota.CheckQuotaAsync("t-1", QuotaType.ConcurrentExecutions, 1, Arg.Any<CancellationToken>()).Returns(true);
        DelegateRule<TenantContext> persistRule = new("P1", "Persist", hookPoint: HookPoint.BeforePersist);
        RuleOrchestrator<TenantContext> orchFiltered = new([persistRule], [], logger: logger, quotaTracker: quota);
        await orchFiltered.ExecuteAsync(new TenantContext { TenantId = "t-1" }, filterPoint: HookPoint.AfterPersist);
        await quota.DidNotReceive().IncrementUsageAsync("t-1", QuotaType.RuleExecutionsPerDay, Arg.Any<int>(), Arg.Any<CancellationToken>());

        // 2. Rule returns RuleResult.Failure() with EMPTY errors -> fallback $"Rule {rule.Name} failed."
        DelegateRule<TenantContext> emptyFailRule = new("F0", "EmptyFail", evaluate: (_, _, _) => Task.FromResult(RuleResult.Failure()));
        RuleOrchestrator<TenantContext> orchEmptyFail = new([emptyFailRule], [], logger: logger);
        MInternalException ex1 = await Assert.ThrowsAsync<MInternalException>(() => orchEmptyFail.ExecuteAsync(new TenantContext()));
        Assert.Contains("EmptyFail", ex1.Message);

        // 3. Rule returns RuleResult.Failure("err1", "err2") with null logger
        DelegateRule<TenantContext> msgFailRule = new("F1", "MsgFail", evaluate: (_, _, _) => Task.FromResult(RuleResult.Failure("err1", "err2")));
        RuleOrchestrator<TenantContext> orchMsgFail = new([msgFailRule], []);
        MInternalException ex2 = await Assert.ThrowsAsync<MInternalException>(() => orchMsgFail.ExecuteAsync(new TenantContext()));
        Assert.Contains("err1; err2", ex2.Message);

        // 4. Rule throws exception directly during EvaluateAsync -> catch block runs hooks, traces, logs, rethrows
        IRuleExecutionTracer tracer = Substitute.For<IRuleExecutionTracer>();
        tracer.IsEnabled(Arg.Any<string?>()).Returns(true);
        tracer.TraceAsync(Arg.Any<RuleTraceEntry>(), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);

        DelegateRule<TenantContext> throwRule = new("THROW", "ThrowRule", evaluate: (_, _, _) => throw new InvalidOperationException("boom"));
        RuleOrchestrator<TenantContext> orchThrow = new([throwRule], [new ThrowingHook()], logger: logger, jsonSerializeService: null, listeners: [new ThrowingListener()], tracer: tracer);
        await Assert.ThrowsAsync<InvalidOperationException>(() => orchThrow.ExecuteAsync(new TenantContext { TenantId = "t-2" }));
        await tracer.Received().TraceAsync(Arg.Is<RuleTraceEntry>(e => e.Phase == RuleTracePhase.Error && e.ExceptionMessage == "boom"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_TracingEdgeCases_DisabledTracerThrowingTracerThrowingSerializerAndTenantResolution()
    {
        DelegateRule<TenantContext?> rule = new("R1", "Rule1", evaluate: (_, facts, _) =>
        {
            facts["x"] = 1;
            return Task.FromResult(RuleResult.Passed());
        });

        // 1. Tracer disabled -> returns early without calling TraceAsync
        IRuleExecutionTracer disabledTracer = Substitute.For<IRuleExecutionTracer>();
        disabledTracer.IsEnabled(Arg.Any<string?>()).Returns(false);
        RuleOrchestrator<TenantContext?> orchDisabled = new([rule], [], tracer: disabledTracer);
        await orchDisabled.ExecuteAsync(null); // null context -> ResolveTenantId hits context is null branch
        await disabledTracer.DidNotReceive().TraceAsync(Arg.Any<RuleTraceEntry>(), Arg.Any<CancellationToken>());

        // 2. Tracer enabled + serializer throws + tracer.TraceAsync throws (swallowed) + null contextAccessor + no Activity.Current (Guid fallback for CorrelationId)
        IRuleExecutionTracer throwingTracer = Substitute.For<IRuleExecutionTracer>();
        throwingTracer.IsEnabled(Arg.Any<string?>()).Returns(true);
        throwingTracer.TraceAsync(Arg.Any<RuleTraceEntry>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(new InvalidOperationException("trace store down")));

        IMJsonSerializeService badSerializer = Substitute.For<IMJsonSerializeService>();
        badSerializer.Serialize(Arg.Any<object>()).Throws(new InvalidOperationException("serialize failed"));

        RuleOrchestrator<TenantContext?> orchBadTrace = new(
            [rule],
            [],
            jsonSerializeService: badSerializer,
            tracer: throwingTracer);

        // TenantContext with blank TenantId + Activity.Current with tenant.id -> resolves from Activity
        using (Activity act = new Activity("a").Start())
        {
            act.SetTag("tenant.id", "act-tenant");
            FactBag res = await orchBadTrace.ExecuteAsync(new TenantContext { TenantId = "  " });
            Assert.Equal(1, res.Get<int>("x"));
        }

        // Without Activity.Current -> ResolveCorrelationId falls back to Guid.NewGuid()
        FactBag resNoAct = await orchBadTrace.ExecuteAsync(new TenantContext { TenantId = null });
        Assert.Equal(1, resNoAct.Get<int>("x"));

        // 3. ContextAccessor returns empty CorrelationId with active Activity -> uses Activity.Current.TraceId
        IRuleExecutionTracer capturingTracer = Substitute.For<IRuleExecutionTracer>();
        List<RuleTraceEntry> captured = [];
        capturingTracer.IsEnabled(Arg.Any<string?>()).Returns(true);
        capturingTracer.TraceAsync(Arg.Do<RuleTraceEntry>(e => captured.Add(e)), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);

        ISystemExecutionContext emptyCorrCtx = Substitute.For<ISystemExecutionContext>();
        emptyCorrCtx.CorrelationId.Returns(string.Empty);
        emptyCorrCtx.UserId.Returns((string?)null);
        emptyCorrCtx.SourceType.Returns("BG");
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        accessor.Get().Returns(emptyCorrCtx);

        RuleOrchestrator<TenantContext?> orchActCorr = new([rule], [], tracer: capturingTracer, contextAccessor: accessor);
        using (Activity act = new Activity("b").Start())
        {
            await orchActCorr.ExecuteAsync(new TenantContext { TenantId = "t-act" });
            Assert.NotEmpty(captured);
            Assert.Equal(act.TraceId.ToString(), captured[0].CorrelationId);
        }
    }

    [Fact]
    public void Order_MissingTypeDependency_ThrowsMInternalException()
    {
        Assert.Throws<MInternalException>(() => new RuleOrchestrator<TenantContext>([new MissingTypeDepRule()], []));
    }

    // ------------------------------------------------------------------ ExecuteWithResultAsync: All ExecutionModes, Compensation, Quotas, Telemetry, Errors

    [Fact]
    public async Task ExecuteWithResultAsync_AllOrNothing_SuccessWithInitialFactsFilterQuotaTelemetryAndTrace()
    {
        using ActivityListener activityListener = CreateRuleEngineActivityListener();
        using Activity parentActivity = new Activity("parent").Start();
        parentActivity.SetTag("tenant.id", "act-t1");

        ITenantQuotaTracker quota = Substitute.For<ITenantQuotaTracker>();
        quota.CheckQuotaAsync("t-1", QuotaType.ConcurrentExecutions, 1, Arg.Any<CancellationToken>()).Returns(true);
        quota.CheckQuotaAsync("t-1", QuotaType.RuleEvaluationsPerSecond, 1, Arg.Any<CancellationToken>()).Returns(true);

        List<RuleTraceEntry> traces = [];
        IRuleExecutionTracer tracer = Substitute.For<IRuleExecutionTracer>();
        tracer.IsEnabled("t-1").Returns(true);
        tracer.TraceAsync(Arg.Do<RuleTraceEntry>(e => traces.Add(e)), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);

        ITraceSession traceSession = Substitute.For<ITraceSession>();
        traceSession.SessionId.Returns("sess-2");
        traceSession.BeginNode(Arg.Any<string>(), MTraceNodeType.Rule).Returns(Substitute.For<IDisposable>());
        IMTraceContext traceContext = Substitute.For<IMTraceContext>();
        traceContext.Current.Returns(traceSession);

        IMLog<RuleOrchestrator<TenantContext>> logger = Substitute.For<IMLog<RuleOrchestrator<TenantContext>>>();
        ILicenseGuard licenseGuard = Substitute.For<ILicenseGuard>();

        DelegateRule<TenantContext> skipped = new("SKIP", "SkipRule", 0, hookPoint: HookPoint.AfterPersist);
        DelegateRule<TenantContext> ran = new("RUN", "RunRule", 1, hookPoint: HookPoint.BeforePersist, evaluate: (_, facts, _) =>
        {
            facts["added"] = "yes";
            facts.Remove("seed");
            return Task.FromResult(RuleResult.Passed());
        });

        RuleOrchestrator<TenantContext> orchestrator = new(
            [skipped, ran],
            [],
            logger: logger,
            quotaTracker: quota,
            tracer: tracer,
            traceContext: traceContext,
            licenseGuard: licenseGuard);

        Dictionary<string, object?> initialFacts = new() { ["seed"] = 99 };
        OrchestratorResult res = await orchestrator.ExecuteWithResultAsync(
            new TenantContext { TenantId = "t-1" },
            ExecutionMode.AllOrNothing,
            HookPoint.BeforePersist,
            initialFacts);

        Assert.True(res.IsSuccess);
        Assert.Equal("yes", res.Facts.Get<string>("added"));
        Assert.False(res.Facts.AsReadOnly().ContainsKey("seed"));
        Assert.True(res.RuleResults.ContainsKey("RUN"));
        Assert.False(res.RuleResults.ContainsKey("SKIP"));
        Assert.Equal(3, traces.Count);
        licenseGuard.Received(1).EnsureFeature(FreeTierFeatures.Premium.RuleEngine);
        await quota.Received(1).IncrementUsageAsync("t-1", QuotaType.RuleExecutionsPerDay, 1, Arg.Any<CancellationToken>());
        await quota.Received(1).IncrementUsageAsync("t-1", QuotaType.ConcurrentExecutions, -1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteWithResultAsync_QuotasDenied_CoversConcurrentAllOrNothingBestEffortAndCompensateOnFailure()
    {
        // 1. Concurrent quota denied -> returns Failure result without throwing
        ITenantQuotaTracker concurrentDenied = Substitute.For<ITenantQuotaTracker>();
        concurrentDenied.CheckQuotaAsync("t-1", QuotaType.ConcurrentExecutions, 1, Arg.Any<CancellationToken>()).Returns(false);
        RuleOrchestrator<TenantContext> orch1 = new([new DelegateRule<TenantContext>("R1", "R1")], [], quotaTracker: concurrentDenied);
        OrchestratorResult r1 = await orch1.ExecuteWithResultAsync(new TenantContext { TenantId = "t-1" });
        Assert.False(r1.IsSuccess);
        Assert.Contains(r1.Errors, e => e.Contains("Concurrent execution quota exceeded"));

        // 2. PerSecond quota denied on 2nd rule in CompensateOnFailure -> compensates 1st rule and breaks
        int evalChecks = 0;
        ITenantQuotaTracker secondDenied = Substitute.For<ITenantQuotaTracker>();
        secondDenied.CheckQuotaAsync("t-1", QuotaType.ConcurrentExecutions, 1, Arg.Any<CancellationToken>()).Returns(true);
        secondDenied.CheckQuotaAsync("t-1", QuotaType.RuleEvaluationsPerSecond, 1, Arg.Any<CancellationToken>())
            .Returns(_ => ++evalChecks == 1);

        TenantContext ctxComp = new() { TenantId = "t-1" };
        CompensatableDelegateRule comp1 = new("C1", "Comp1", 0,
            execute: (c, _) => { c.Log.Add("exec-C1"); return Task.CompletedTask; },
            compensate: (c, _, _) => { c.Log.Add("comp-C1"); return Task.CompletedTask; });
        DelegateRule<TenantContext> rule2 = new("R2", "Rule2", 1);

        RuleOrchestrator<TenantContext> orchComp = new([comp1, rule2], [], quotaTracker: secondDenied);
        OrchestratorResult resComp = await orchComp.ExecuteWithResultAsync(ctxComp, ExecutionMode.CompensateOnFailure);
        Assert.False(resComp.IsSuccess);
        Assert.Equal(["exec-C1", "comp-C1"], ctxComp.Log);
        Assert.Contains(resComp.Errors, e => e.Contains("Rule evaluation quota exceeded"));

        // 3. PerSecond quota denied on 1st rule in BestEffort -> continues to 2nd rule
        int beChecks = 0;
        ITenantQuotaTracker beQuota = Substitute.For<ITenantQuotaTracker>();
        beQuota.CheckQuotaAsync("t-1", QuotaType.ConcurrentExecutions, 1, Arg.Any<CancellationToken>()).Returns(true);
        beQuota.CheckQuotaAsync("t-1", QuotaType.RuleEvaluationsPerSecond, 1, Arg.Any<CancellationToken>())
            .Returns(_ => ++beChecks != 1); // 1st denied, 2nd allowed

        TenantContext ctxBe = new() { TenantId = "t-1" };
        DelegateRule<TenantContext> beRule1 = new("BE1", "BE1", 0, execute: (c, _) => { c.Log.Add("BE1"); return Task.CompletedTask; });
        DelegateRule<TenantContext> beRule2 = new("BE2", "BE2", 1, execute: (c, _) => { c.Log.Add("BE2"); return Task.CompletedTask; });

        RuleOrchestrator<TenantContext> orchBe = new([beRule1, beRule2], [], quotaTracker: beQuota);
        OrchestratorResult resBe = await orchBe.ExecuteWithResultAsync(ctxBe, ExecutionMode.BestEffort);
        Assert.False(resBe.IsSuccess);
        Assert.Equal(["BE2"], ctxBe.Log);
        Assert.True(resBe.RuleResults["BE2"].IsSuccess);
        Assert.False(resBe.RuleResults["BE1"].IsSuccess);
    }

    [Fact]
    public async Task ExecuteWithResultAsync_FailuresExceptionsAndBestEffortVsAllOrNothing()
    {
        IMLog<RuleOrchestrator<TenantContext>> logger = Substitute.For<IMLog<RuleOrchestrator<TenantContext>>>();
        IRuleExecutionTracer tracer = Substitute.For<IRuleExecutionTracer>();
        tracer.IsEnabled(Arg.Any<string?>()).Returns(true);
        tracer.TraceAsync(Arg.Any<RuleTraceEntry>(), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);

        // Rule1 fails (empty errors), Rule2 throws InvalidOperationException, Rule3 passes
        DelegateRule<TenantContext> r1 = new("R1", "Rule1", 0, evaluate: (_, _, _) => Task.FromResult(RuleResult.Failure()));
        DelegateRule<TenantContext> r2 = new("R2", "Rule2", 1, evaluate: (_, _, _) => throw new InvalidOperationException("r2-crash"));
        DelegateRule<TenantContext> r3 = new("R3", "Rule3", 2, execute: (c, _) => { c.Log.Add("R3"); return Task.CompletedTask; });

        RuleOrchestrator<TenantContext> orchestrator = new([r1, r2, r3], [], logger: logger, tracer: tracer);

        // AllOrNothing stops after R1
        TenantContext ctxAll = new() { TenantId = "t1" };
        OrchestratorResult allRes = await orchestrator.ExecuteWithResultAsync(ctxAll, ExecutionMode.AllOrNothing);
        Assert.False(allRes.IsSuccess);
        Assert.Single(allRes.RuleResults);
        Assert.Empty(ctxAll.Log);
        Assert.Contains("Rule Rule1 failed.", allRes.Errors);

        // BestEffort runs all 3 rules and aggregates errors from R1 and R2
        TenantContext ctxBest = new() { TenantId = "t1" };
        OrchestratorResult bestRes = await orchestrator.ExecuteWithResultAsync(ctxBest, ExecutionMode.BestEffort);
        Assert.False(bestRes.IsSuccess);
        Assert.Equal(3, bestRes.RuleResults.Count);
        Assert.Equal(["R3"], ctxBest.Log);
        Assert.Contains("Rule Rule1 failed.", bestRes.Errors);
        Assert.Contains("r2-crash", bestRes.Errors);

        // OperationCanceledException in EvaluateAsync is rethrown
        DelegateRule<TenantContext> cancelRule = new("CANCEL", "CancelRule", 0, evaluate: (_, _, _) => throw new OperationCanceledException());
        RuleOrchestrator<TenantContext> orchCancel = new([cancelRule], []);
        await Assert.ThrowsAsync<OperationCanceledException>(() => orchCancel.ExecuteWithResultAsync(new TenantContext()));
    }

    [Fact]
    public async Task ExecuteWithResultAsync_CompensateOnFailure_CompensatesInReverseHandlesErrorsAndRethrowsCancellation()
    {
        IMLog<RuleOrchestrator<TenantContext>> logger = Substitute.For<IMLog<RuleOrchestrator<TenantContext>>>();
        List<RuleTraceEntry> traces = [];
        IRuleExecutionTracer tracer = Substitute.For<IRuleExecutionTracer>();
        tracer.IsEnabled(Arg.Any<string?>()).Returns(true);
        tracer.TraceAsync(Arg.Do<RuleTraceEntry>(e => traces.Add(e)), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);

        TenantContext ctx = new() { TenantId = "t-saga" };

        // C1 succeeds and compensates cleanly; C2 succeeds and its compensation throws; R3 throws to trigger saga rollback
        CompensatableDelegateRule c1 = new("C1", "Comp1", 0,
            execute: (c, _) => { c.Log.Add("exec-C1"); return Task.CompletedTask; },
            compensate: (c, _, _) => { c.Log.Add("comp-C1"); return Task.CompletedTask; });
        CompensatableDelegateRule c2 = new("C2", "Comp2", 1,
            execute: (c, _) => { c.Log.Add("exec-C2"); return Task.CompletedTask; },
            compensate: (c, _, _) => { c.Log.Add("comp-C2-throw"); throw new InvalidOperationException("comp2-failed"); });
        DelegateRule<TenantContext> r3 = new("R3", "FailRule", 2,
            evaluate: (_, _, _) => Task.FromResult(RuleResult.Failure("r3-failed")));

        RuleOrchestrator<TenantContext> orchestrator = new([c1, c2, r3], [], logger: logger, tracer: tracer);
        OrchestratorResult res = await orchestrator.ExecuteWithResultAsync(ctx, ExecutionMode.CompensateOnFailure);

        Assert.False(res.IsSuccess);
        Assert.Equal(["exec-C1", "exec-C2", "comp-C2-throw", "comp-C1"], ctx.Log);
        Assert.Single(res.CompensationErrors);
        Assert.Contains("comp2-failed", res.CompensationErrors[0]);
        Assert.Contains(traces, t => t.Phase == RuleTracePhase.Compensate && !t.IsSuccess);

        // Compensation throwing OperationCanceledException must be rethrown
        CompensatableDelegateRule cCancel = new("CC", "CompCancel", 0,
            compensate: (_, _, _) => throw new OperationCanceledException());
        RuleOrchestrator<TenantContext> orchCompCancel = new([cCancel, r3], []);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            orchCompCancel.ExecuteWithResultAsync(new TenantContext(), ExecutionMode.CompensateOnFailure));
    }
}
