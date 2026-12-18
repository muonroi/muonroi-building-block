namespace Muonroi.Mediator.Tests.Behaviours;

/// <summary>
/// Verifies notification emission behavior for <see cref="MRuleEngineBehavior{TRequest,TResponse}"/>.
/// </summary>
public class MRuleEngineBehaviorEmitTests
{
    /// <summary>
    /// Ensures a passing rule publishes its declared notification.
    /// </summary>
    [Fact]
    public async Task Handle_WhenRulePasses_PublishesNotification()
    {
        RuleBehaviorFixture<TestRuleContext> fixture = new();
        fixture.AddRule(new EmittingRule());
        MRuleEngineBehavior<TestRuleRequest, string> behavior = new(fixture.ServiceFactory, fixture.Logger, executionContextAccessor: fixture.ExecutionContextAccessor);

        string response = await behavior.Handle(new TestRuleRequest("ORD-1"), () => Task.FromResult("ok"), CancellationToken.None);

        response.Should().Be("ok");
        fixture.Mediator.Published.Should().ContainSingle().Which.Should().BeOfType<TestNotification>();
    }

    /// <summary>
    /// Ensures failed rules do not emit notifications.
    /// </summary>
    [Fact]
    public async Task Handle_WhenRuleFails_DoesNotPublishNotification()
    {
        RuleBehaviorFixture<TestRuleContext> fixture = new();
        fixture.AddRule(new FailingRule());
        MRuleEngineBehavior<TestRuleRequest, string> behavior = new(fixture.ServiceFactory, fixture.Logger, executionContextAccessor: fixture.ExecutionContextAccessor);

        await Assert.ThrowsAsync<MRuleViolationException>(() => behavior.Handle(new TestRuleRequest(string.Empty), () => Task.FromResult("ok"), CancellationToken.None));

        fixture.Mediator.Published.Should().BeEmpty();
    }

    /// <summary>
    /// Ensures factory-backed notifications are built from the rule context.
    /// </summary>
    [Fact]
    public async Task Handle_WhenRuleImplementsFactory_PublishesFactoryNotification()
    {
        RuleBehaviorFixture<TestRuleContext> fixture = new();
        fixture.AddRule(new FactoryRule());
        MRuleEngineBehavior<TestRuleRequest, string> behavior = new(fixture.ServiceFactory, fixture.Logger, executionContextAccessor: fixture.ExecutionContextAccessor);

        await behavior.Handle(new TestRuleRequest("ORD-22"), () => Task.FromResult("ok"), CancellationToken.None);

        fixture.Mediator.Published.Should().ContainSingle();
        TestNotification notification = fixture.Mediator.Published.Single().Should().BeOfType<TestNotification>().Subject;
        notification.Payload.Should().Be("ORD-22");
    }

    /// <summary>
    /// Ensures all declared notifications are published when a rule passes.
    /// </summary>
    [Fact]
    public async Task Handle_WhenMultipleEmitAttributesExist_PublishesAllNotifications()
    {
        RuleBehaviorFixture<TestRuleContext> fixture = new();
        fixture.AddRule(new MultiEmitRule());
        MRuleEngineBehavior<TestRuleRequest, string> behavior = new(fixture.ServiceFactory, fixture.Logger, executionContextAccessor: fixture.ExecutionContextAccessor);

        await behavior.Handle(new TestRuleRequest("ORD-33"), () => Task.FromResult("ok"), CancellationToken.None);

        fixture.Mediator.Published.Should().HaveCount(2);
        fixture.Mediator.Published.Should().Contain(x => x is TestNotification);
        fixture.Mediator.Published.Should().Contain(x => x is SecondaryNotification);
    }

    /// <summary>
    /// Ensures rules without emit metadata do not publish notifications.
    /// </summary>
    [Fact]
    public async Task Handle_WhenRuleHasNoEmitAttribute_DoesNotPublishNotification()
    {
        RuleBehaviorFixture<TestRuleContext> fixture = new();
        fixture.AddRule(new PassiveRule());
        MRuleEngineBehavior<TestRuleRequest, string> behavior = new(fixture.ServiceFactory, fixture.Logger, executionContextAccessor: fixture.ExecutionContextAccessor);

        await behavior.Handle(new TestRuleRequest("ORD-44"), () => Task.FromResult("ok"), CancellationToken.None);

        fixture.Mediator.Published.Should().BeEmpty();
    }

    /// <summary>
    /// Ensures notification publish failures are non-blocking for handler success.
    /// </summary>
    [Fact]
    public async Task Handle_WhenPublishFails_DoesNotAbortHandlerResponse()
    {
        RuleBehaviorFixture<TestRuleContext> fixture = new();
        fixture.Mediator.ThrowOnPublish = true;
        fixture.AddRule(new EmittingRule());
        MRuleEngineBehavior<TestRuleRequest, string> behavior = new(fixture.ServiceFactory, fixture.Logger, executionContextAccessor: fixture.ExecutionContextAccessor);

        string response = await behavior.Handle(new TestRuleRequest("ORD-55"), () => Task.FromResult("ok"), CancellationToken.None);

        response.Should().Be("ok");
        fixture.Logger.Entries.Should().Contain(x => x.Level == LogLevel.Error && x.MessageTemplate.Contains("notification emit failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Handle_WhenRulesNullOrEmpty_SkipsRuleExecutionAndCallsNext()
    {
        // 1. serviceFactory returns null for IEnumerable<IRule<...>>
        MRuleEngineBehavior<TestRuleRequest, string> nullRulesBehavior = new(_ => null);
        string r1 = await nullRulesBehavior.Handle(new TestRuleRequest("ORD-NULL"), () => Task.FromResult("ok-null"), CancellationToken.None);
        r1.Should().Be("ok-null");

        // 2. serviceFactory returns empty collection
        RuleBehaviorFixture<TestRuleContext> emptyFixture = new();
        MRuleEngineBehavior<TestRuleRequest, string> emptyRulesBehavior = new(emptyFixture.ServiceFactory, emptyFixture.Logger);
        string r2 = await emptyRulesBehavior.Handle(new TestRuleRequest("ORD-EMPTY"), () => Task.FromResult("ok-empty"), CancellationToken.None);
        r2.Should().Be("ok-empty");
    }

    [Fact]
    public async Task Handle_WithTraceContext_RecordsNodesAndFactSnapshots_AndHandlesNullCurrentSession()
    {
        // 1. Active trace session
        RuleBehaviorFixture<TestRuleContext> fixture = new();
        fixture.AddRule(new PassiveRule());
        StubTraceSession session = new();
        StubTraceContext activeTrace = new(session);

        MRuleEngineBehavior<TestRuleRequest, string> behavior = new(
            fixture.ServiceFactory,
            fixture.Logger,
            traceContext: activeTrace,
            executionContextAccessor: null);

        string res = await behavior.Handle(new TestRuleRequest("ORD-TRACE"), () => Task.FromResult("traced"), CancellationToken.None);

        res.Should().Be("traced");
        session.Nodes.Should().Contain("RuleEngine");
        session.Nodes.Should().Contain("PASSIVE");
        session.FactPhases.Should().Contain("before").And.Contain("after");

        // 2. TraceContext present but Current == null
        StubTraceContext inactiveTrace = new(current: null);
        MRuleEngineBehavior<TestRuleRequest, string> behaviorNoCurrent = new(
            fixture.ServiceFactory,
            logger: null,
            traceContext: inactiveTrace,
            executionContextAccessor: null);

        string res2 = await behaviorNoCurrent.Handle(new TestRuleRequest("ORD-TRACE-2"), () => Task.FromResult("ok2"), CancellationToken.None);
        res2.Should().Be("ok2");
    }

    [Fact]
    public async Task Handle_WhenAfterRuleFails_LogsWarningAndDoesNotThrow()
    {
        RuleBehaviorFixture<TestRuleContext> fixture = new();
        fixture.AddRule(new FailingAfterRule());
        MRuleEngineBehavior<TestRuleRequest, string> behavior = new(
            fixture.ServiceFactory,
            fixture.Logger,
            executionContextAccessor: fixture.ExecutionContextAccessor);

        string response = await behavior.Handle(new TestRuleRequest("ORD-AFTER"), () => Task.FromResult("after-ok"), CancellationToken.None);

        response.Should().Be("after-ok");
        fixture.Logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.MessageTemplate.Contains("FAIL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Handle_WhenRuleThrowsDirectlyOrSynchronously_LogsUnwrappedExceptionAndRethrows()
    {
        // 1. Async exception (faulted Task -> caught directly, not TargetInvocationException)
        RuleBehaviorFixture<TestRuleContext> asyncFixture = new();
        asyncFixture.AddRule(new AsyncThrowingRule());
        MRuleEngineBehavior<TestRuleRequest, string> asyncBehavior = new(
            asyncFixture.ServiceFactory,
            asyncFixture.Logger,
            executionContextAccessor: asyncFixture.ExecutionContextAccessor);

        Func<Task> asyncAct = () => asyncBehavior.Handle(new TestRuleRequest("ORD-EX1"), () => Task.FromResult("ok"), CancellationToken.None);
        await asyncAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("async-rule-boom");
        asyncFixture.Logger.Entries.Should().Contain(e => e.Level == LogLevel.Error);

        // 2. Synchronous throw inside EvaluateAsync -> wrapped in TargetInvocationException by reflection -> unwrapped for logging
        RuleBehaviorFixture<TestRuleContext> syncFixture = new();
        syncFixture.AddRule(new SyncThrowingRule());
        MRuleEngineBehavior<TestRuleRequest, string> syncBehavior = new(
            syncFixture.ServiceFactory,
            syncFixture.Logger,
            executionContextAccessor: syncFixture.ExecutionContextAccessor);

        Func<Task> syncAct = () => syncBehavior.Handle(new TestRuleRequest("ORD-EX2"), () => Task.FromResult("ok"), CancellationToken.None);
        await syncAct.Should().ThrowAsync<System.Reflection.TargetInvocationException>();
        syncFixture.Logger.Entries.Should().Contain(e =>
            e.Level == LogLevel.Error &&
            e.Exception is InvalidOperationException &&
            e.Exception.Message == "sync-rule-boom");

        // 3. Same with null logger
        MRuleEngineBehavior<TestRuleRequest, string> nullLoggerBehavior = new(syncFixture.ServiceFactory, logger: null);
        Func<Task> syncNullLogAct = () => nullLoggerBehavior.Handle(new TestRuleRequest("ORD-EX3"), () => Task.FromResult("ok"), CancellationToken.None);
        await syncNullLogAct.Should().ThrowAsync<System.Reflection.TargetInvocationException>();
    }

    [Fact]
    public async Task Handle_EmitEdgeCases_CoversNullMediatorInvalidFactoryInvalidAttributeNullCodeAndNullLogger()
    {
        // 1. Mediator == null -> EmitNotificationsAsync returns early
        ServiceFactory noMediatorFactory = serviceType =>
        {
            if (serviceType == typeof(IEnumerable<IRule<TestRuleContext>>))
            {
                return new IRule<TestRuleContext>[] { new EmittingRule() };
            }

            return null;
        };
        MRuleEngineBehavior<TestRuleRequest, string> noMediatorBehavior = new(noMediatorFactory);
        (await noMediatorBehavior.Handle(new TestRuleRequest("ORD-NOMED"), () => Task.FromResult("ok"), CancellationToken.None))
            .Should().Be("ok");

        // 2. Factory returns null notification -> MGuard.Fail caught and logged
        RuleBehaviorFixture<TestRuleContext> nullFactoryFixture = new();
        nullFactoryFixture.AddRule(new NullFactoryRule());
        MRuleEngineBehavior<TestRuleRequest, string> nullFactoryBehavior = new(
            nullFactoryFixture.ServiceFactory,
            nullFactoryFixture.Logger);
        (await nullFactoryBehavior.Handle(new TestRuleRequest("ORD-NF"), () => Task.FromResult("ok"), CancellationToken.None))
            .Should().Be("ok");
        nullFactoryFixture.Logger.Entries.Should().Contain(e =>
            e.Level == LogLevel.Error &&
            e.MessageTemplate.Contains("notification emit failed", StringComparison.Ordinal));

        // 3. Attribute type does not implement INotification + null Code fallback + null logger
        RuleBehaviorFixture<TestRuleContext> invalidTypeFixture = new();
        invalidTypeFixture.AddRule(new NonNotificationEmitRule());
        MRuleEngineBehavior<TestRuleRequest, string> invalidTypeBehavior = new(
            invalidTypeFixture.ServiceFactory,
            invalidTypeFixture.Logger);
        (await invalidTypeBehavior.Handle(new TestRuleRequest("ORD-BAD"), () => Task.FromResult("ok"), CancellationToken.None))
            .Should().Be("ok");
        invalidTypeFixture.Logger.Entries.Should().Contain(e =>
            e.Level == LogLevel.Error &&
            e.Args.Count > 0 &&
            Equals(e.Args[0], nameof(NonNotificationEmitRule)));

        // 4. Emit failure with logger == null
        MRuleEngineBehavior<TestRuleRequest, string> nullLoggerEmitBehavior = new(invalidTypeFixture.ServiceFactory, logger: null);
        (await nullLoggerEmitBehavior.Handle(new TestRuleRequest("ORD-BAD2"), () => Task.FromResult("ok"), CancellationToken.None))
            .Should().Be("ok");
    }

    [Fact]
    public async Task Handle_WhenRequestImplementsNonGenericInterface_SkipsRulePipeline()
    {
        MRuleEngineBehavior<NonGenericInterfaceRequest, Unit> behavior = new(_ => null);

        Unit result = await behavior.Handle(new NonGenericInterfaceRequest(), () => Task.FromResult(Unit.Value), CancellationToken.None);

        result.Should().Be(Unit.Value);
    }

    private sealed class NonGenericInterfaceRequest : IDisposable, IRequest
    {
        public void Dispose() { }
    }

    private sealed class StubTraceContext(ITraceSession? current) : IMTraceContext
    {
        public ITraceSession? Current { get; } = current;
        public IDisposable Begin(string sessionId, string? tenantId, string? userId, bool lineTraceEnabled = false) => new NoOpDisposable();
    }

    private sealed class StubTraceSession : ITraceSession
    {
        public string SessionId => "s-1";
        public string? TenantId => "t-1";
        public string? UserId => "u-1";
        public bool IsActive => true;
        public bool IsLineTraceEnabled => false;
        public List<string> Nodes { get; } = [];
        public List<string> FactPhases { get; } = [];

        public IDisposable BeginNode(string name, MTraceNodeType type)
        {
            Nodes.Add(name);
            return new NoOpDisposable();
        }

        public void Record(string message, object? payload = null) { }
        public void RecordFactSnapshot(string phase, IReadOnlyDictionary<string, object?> facts) => FactPhases.Add(phase);
        public void RecordLineTrace(int line, string variable, object? value, string? sourceMember = null) { }
        public void RecordBranchTrace(int line, string condition, bool taken) { }
        public void MarkFailed(string reason, Exception? ex = null) { }
        public MTraceSessionRecord Export() => new() { SessionId = SessionId };
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class FailingAfterRule : IRule<TestRuleContext>
    {
        public string Code => "AFTER_FAIL";
        public HookPoint HookPoint => HookPoint.AfterRule;
        public int Order => 0;
        public Task<RuleResult> EvaluateAsync(TestRuleContext ctx, FactBag facts, CancellationToken ct) => Task.FromResult(RuleResult.Failure("after-err"));
        public Task ExecuteAsync(TestRuleContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class AsyncThrowingRule : IRule<TestRuleContext>
    {
        public string Code => "ASYNC_THROW";
        public HookPoint HookPoint => HookPoint.BeforeRule;
        public int Order => 0;
        public async Task<RuleResult> EvaluateAsync(TestRuleContext ctx, FactBag facts, CancellationToken ct)
        {
            await Task.Yield();
            throw new InvalidOperationException("async-rule-boom");
        }

        public Task ExecuteAsync(TestRuleContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class SyncThrowingRule : IRule<TestRuleContext>
    {
        public string Code => "SYNC_THROW";
        public HookPoint HookPoint => HookPoint.BeforeRule;
        public int Order => 0;
        public Task<RuleResult> EvaluateAsync(TestRuleContext ctx, FactBag facts, CancellationToken ct)
            => throw new InvalidOperationException("sync-rule-boom");

        public Task ExecuteAsync(TestRuleContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [MEmitOnPass(typeof(TestNotification))]
    private sealed class NullFactoryRule : IRule<TestRuleContext>, IRuleNotificationFactory<TestRuleContext>
    {
        public string Code => "NULL_FACTORY";
        public HookPoint HookPoint => HookPoint.BeforeRule;
        public int Order => 0;
        public Task<RuleResult> EvaluateAsync(TestRuleContext ctx, FactBag facts, CancellationToken ct) => Task.FromResult(RuleResult.Passed());
        public Task ExecuteAsync(TestRuleContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public INotification BuildNotification(TestRuleContext context) => null!;
    }

    private sealed class NotANotification;

    [MEmitOnPass(typeof(NotANotification))]
    private sealed class NonNotificationEmitRule : IRule<TestRuleContext>
    {
        public string Code => null!;
        public HookPoint HookPoint => HookPoint.BeforeRule;
        public int Order => 0;
        public Task<RuleResult> EvaluateAsync(TestRuleContext ctx, FactBag facts, CancellationToken ct) => Task.FromResult(RuleResult.Passed());
        public Task ExecuteAsync(TestRuleContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>
    /// Passing rule that emits a parameterless notification.
    /// </summary>
    [MEmitOnPass(typeof(TestNotification))]
    private sealed class EmittingRule : IRule<TestRuleContext>
    {
        /// <inheritdoc/>
        public string Code => "EMIT";

        /// <inheritdoc/>
        public HookPoint HookPoint => HookPoint.BeforeRule;

        /// <inheritdoc/>
        public int Order => 0;

        /// <inheritdoc/>
        public Task<RuleResult> EvaluateAsync(TestRuleContext ctx, FactBag facts, CancellationToken ct) => Task.FromResult(RuleResult.Passed());

        /// <inheritdoc/>
        public Task ExecuteAsync(TestRuleContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>
    /// Failing rule used to verify notifications are not emitted.
    /// </summary>
    private sealed class FailingRule : IRule<TestRuleContext>
    {
        /// <inheritdoc/>
        public string Code => "FAIL";

        /// <inheritdoc/>
        public HookPoint HookPoint => HookPoint.BeforeRule;

        /// <inheritdoc/>
        public int Order => 0;

        /// <inheritdoc/>
        public Task<RuleResult> EvaluateAsync(TestRuleContext ctx, FactBag facts, CancellationToken ct) => Task.FromResult(RuleResult.Failure("boom"));

        /// <inheritdoc/>
        public Task ExecuteAsync(TestRuleContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>
    /// Passing rule that builds its notification payload from the rule context.
    /// </summary>
    [MEmitOnPass(typeof(TestNotification))]
    private sealed class FactoryRule : IRule<TestRuleContext>, IRuleNotificationFactory<TestRuleContext>
    {
        /// <inheritdoc/>
        public string Code => "FACTORY";

        /// <inheritdoc/>
        public HookPoint HookPoint => HookPoint.BeforeRule;

        /// <inheritdoc/>
        public int Order => 0;

        /// <inheritdoc/>
        public Task<RuleResult> EvaluateAsync(TestRuleContext ctx, FactBag facts, CancellationToken ct) => Task.FromResult(RuleResult.Passed());

        /// <inheritdoc/>
        public Task ExecuteAsync(TestRuleContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;

        /// <inheritdoc/>
        public INotification BuildNotification(TestRuleContext context)
        {
            return new TestNotification { Payload = context.OrderId };
        }
    }

    /// <summary>
    /// Passing rule with multiple emit declarations.
    /// </summary>
    [MEmitOnPass(typeof(TestNotification))]
    [MEmitOnPass(typeof(SecondaryNotification))]
    private sealed class MultiEmitRule : IRule<TestRuleContext>
    {
        /// <inheritdoc/>
        public string Code => "MULTI";

        /// <inheritdoc/>
        public HookPoint HookPoint => HookPoint.BeforeRule;

        /// <inheritdoc/>
        public int Order => 0;

        /// <inheritdoc/>
        public Task<RuleResult> EvaluateAsync(TestRuleContext ctx, FactBag facts, CancellationToken ct) => Task.FromResult(RuleResult.Passed());

        /// <inheritdoc/>
        public Task ExecuteAsync(TestRuleContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>
    /// Passing rule with no emit metadata.
    /// </summary>
    private sealed class PassiveRule : IRule<TestRuleContext>
    {
        /// <inheritdoc/>
        public string Code => "PASSIVE";

        /// <inheritdoc/>
        public HookPoint HookPoint => HookPoint.BeforeRule;

        /// <inheritdoc/>
        public int Order => 0;

        /// <inheritdoc/>
        public Task<RuleResult> EvaluateAsync(TestRuleContext ctx, FactBag facts, CancellationToken ct) => Task.FromResult(RuleResult.Passed());

        /// <inheritdoc/>
        public Task ExecuteAsync(TestRuleContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
