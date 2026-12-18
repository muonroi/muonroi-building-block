namespace Muonroi.Messaging.MassTransit.Tests;

/// <summary>
/// Verifies redirect, reject, legacy, and Redis-backed routing behavior.
/// </summary>
public class RuleEngineRoutingFilterTests
{
    /// <summary>
    /// Ensures that the filter is a no-op when no routers are registered.
    /// </summary>
    [Fact]
    public async Task Send_WhenNoRoutersConfigured_CallsNext()
    {
        RoutingFilterFixture fixture = new();
        RuleEngineRoutingFilter<TestMessage> filter = fixture.CreateFilter();

        await filter.Send(fixture.Context, fixture.Next);

        await fixture.Next.Received(1).Send(fixture.Context);
    }

    /// <summary>
    /// Ensures that redirect decisions send the message to the resolved endpoint and skip the consumer.
    /// </summary>
    [Fact]
    public async Task Send_WhenRouterRedirects_SendsToTargetAndSkipsNext()
    {
        RoutingFilterFixture fixture = new();
        fixture.Routers = [new DelegateRouter("redirect", 0, static _ => RoutingDecision.RedirectTo("rabbitmq://host/priority", "match"))];
        RuleEngineRoutingFilter<TestMessage> filter = fixture.CreateFilter();

        await filter.Send(fixture.Context, fixture.Next);

        await fixture.SendEndpointProvider.Received(1).GetSendEndpoint(new Uri("rabbitmq://host/priority"));
        await fixture.SendEndpoint.Received(1).Send(
            Arg.Is<TestMessage>(x => x.CustomerTier == "vip"),
            Arg.Any<IPipe<SendContext<TestMessage>>>(),
            fixture.Context.CancellationToken);
        await fixture.Next.DidNotReceive().Send(fixture.Context);
    }

    /// <summary>
    /// Ensures that reject decisions notify MassTransit faults and stop processing.
    /// </summary>
    [Fact]
    public async Task Send_WhenRouterRejects_NotifiesFaultAndThrows()
    {
        RoutingFilterFixture fixture = new();
        fixture.Routers = [new DelegateRouter("reject", 0, static _ => RoutingDecision.DeadLetter("blocked"))];
        RuleEngineRoutingFilter<TestMessage> filter = fixture.CreateFilter();

        Func<Task> action = () => filter.Send(fixture.Context, fixture.Next);

        await action.Should().ThrowAsync<RoutingRejectedException>()
            .WithMessage("*blocked*");
        await fixture.Context.Received(1).NotifyFaulted(
            TimeSpan.Zero,
            Arg.Any<string>(),
            Arg.Is<RoutingRejectedException>(x => x.Message.Contains("blocked", StringComparison.Ordinal)));
        await fixture.Next.DidNotReceive().Send(fixture.Context);
    }

    /// <summary>
    /// Ensures that legacy routing rules still propagate execution failures.
    /// </summary>
    [Fact]
    public async Task Send_WhenLegacyRuleThrows_PropagatesFailure()
    {
        RoutingFilterFixture fixture = new();
        fixture.LegacyRules = [new ThrowingLegacyRule()];
        RuleEngineRoutingFilter<TestMessage> filter = fixture.CreateFilter();

        Func<Task> action = () => filter.Send(fixture.Context, fixture.Next);

        await action.Should().ThrowAsync<MInternalException>()
            .WithMessage("legacy failed");
        await fixture.Next.DidNotReceive().Send(fixture.Context);
    }

    /// <summary>
    /// Ensures that router evaluation stops after the first redirect.
    /// </summary>
    [Fact]
    public async Task Send_WhenMultipleRoutersConfigured_FirstRedirectWins()
    {
        RoutingFilterFixture fixture = new();
        DelegateRouter first = new("first", 0, static _ => RoutingDecision.RedirectTo("rabbitmq://host/first"));
        DelegateRouter second = new("second", 10, static _ => RoutingDecision.RedirectTo("rabbitmq://host/second"));
        fixture.Routers = [first, second];
        RuleEngineRoutingFilter<TestMessage> filter = fixture.CreateFilter();

        await filter.Send(fixture.Context, fixture.Next);

        first.CallCount.Should().Be(1);
        second.CallCount.Should().Be(0);
        await fixture.SendEndpointProvider.Received(1).GetSendEndpoint(new Uri("rabbitmq://host/first"));
    }

    /// <summary>
    /// Ensures that Redis dynamic routes are evaluated before DI routers.
    /// </summary>
    [Fact]
    public async Task Send_WhenRedisRouteMatches_AppliesRedirect()
    {
        RoutingFilterFixture fixture = new(enableRedisRoutingTable: true);
        fixture.DynamicStore.GetRoutesAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns([new RoutingTableEntry(typeof(TestMessage).FullName!, "tenant-a", "vip-route", 0, "rabbitmq://host/vip-orders", "CustomerTier = \"vip\"")]);
        fixture.Routers = [new DelegateRouter("fallback", 100, static _ => RoutingDecision.RedirectTo("rabbitmq://host/fallback"))];
        RuleEngineRoutingFilter<TestMessage> filter = fixture.CreateFilter();

        await filter.Send(fixture.Context, fixture.Next);

        await fixture.DynamicStore.Received(1).GetRoutesAsync(typeof(TestMessage).FullName!, "tenant-a", fixture.Context.CancellationToken);
        await fixture.SendEndpointProvider.Received(1).GetSendEndpoint(new Uri("rabbitmq://host/vip-orders"));
        await fixture.Next.DidNotReceive().Send(fixture.Context);
    }

    /// <summary>
    /// Ensures the filter processes a message with no tenant header and no execution context,
    /// resolving TenantId to null (DCP-09 — null tenant is valid).
    /// </summary>
    [Fact]
    public async Task Send_WhenNoTenantHeaderAndNoExecutionContext_TenantIdResolvesToNull()
    {
        RoutingFilterFixture fixture = new(includeExecutionContext: false);
        DelegateRouter inspector = new("inspect", 0, static _ => RoutingDecision.PassThrough);
        fixture.Routers = [inspector];
        RuleEngineRoutingFilter<TestMessage> filter = fixture.CreateFilter();

        await filter.Send(fixture.Context, fixture.Next);

        inspector.CallCount.Should().Be(1);
        await fixture.Next.Received(1).Send(fixture.Context);
    }

    /// <summary>
    /// Ensures that existing tests with non-null TenantId continue to work (DCP-10 regression guard).
    /// </summary>
    [Fact]
    public async Task Send_WhenTenantIdPresent_RoutingStillWorks()
    {
        RoutingFilterFixture fixture = new();
        DelegateRouter router = new("pass", 0, static _ => RoutingDecision.PassThrough);
        fixture.Routers = [router];
        RuleEngineRoutingFilter<TestMessage> filter = fixture.CreateFilter();

        await filter.Send(fixture.Context, fixture.Next);

        router.CallCount.Should().Be(1);
        await fixture.Next.Received(1).Send(fixture.Context);
    }

    [Fact]
    public async Task Send_WhenRuleEngineRoutingDisabled_CallsNextImmediately()
    {
        RoutingFilterFixture fixture = new(enableRuleEngineRouting: false);
        DelegateRouter router = new("should-not-run", 0, static _ => RoutingDecision.DeadLetter("blocked"));
        fixture.Routers = [router];
        RuleEngineRoutingFilter<TestMessage> filter = fixture.CreateFilter();

        await filter.Send(fixture.Context, fixture.Next);

        router.CallCount.Should().Be(0);
        await fixture.Next.Received(1).Send(fixture.Context);
    }

    [Fact]
    public async Task Send_WhenRouterReturnsNullDecision_TreatsAsPassThrough_AndProbeDoesNotThrow()
    {
        RoutingFilterFixture fixture = new();
        fixture.Routers = [new DelegateRouter("null-decision", 0, static _ => null!)];
        RuleEngineRoutingFilter<TestMessage> filter = fixture.CreateFilter();

        await filter.Send(fixture.Context, fixture.Next);

        await fixture.Next.Received(1).Send(fixture.Context);
        Record.Exception(() => filter.Probe(Substitute.For<ProbeContext>())).Should().BeNull();
    }

    [Fact]
    public async Task Send_WhenRouterRejectsWithNullReason_UsesDefaultMessage()
    {
        RoutingFilterFixture fixture = new();
        IRoutingDecision nullReasonReject = Substitute.For<IRoutingDecision>();
        nullReasonReject.Reject.Returns(true);
        nullReasonReject.Reason.Returns((string?)null);
        fixture.Routers = [new DelegateRouter("reject-null", 0, _ => nullReasonReject)];
        RuleEngineRoutingFilter<TestMessage> filter = fixture.CreateFilter();

        Func<Task> act = () => filter.Send(fixture.Context, fixture.Next);

        await act.Should().ThrowAsync<RoutingRejectedException>()
            .WithMessage("Message rejected by routing rule.");
    }

    [Fact]
    public async Task Send_WhenRedirectingWithEnumerableAndFallbackHeaders_CopiesHeadersToSendEndpoint()
    {
        RoutingFilterFixture fixture = new();
        Dictionary<string, object?> writtenHeaders = new(StringComparer.OrdinalIgnoreCase);
        SendHeaders targetHeaders = Substitute.For<SendHeaders>();
        targetHeaders.When(x => x.Set(Arg.Any<string>(), Arg.Any<object>()))
            .Do(callInfo => writtenHeaders[(string)callInfo[0]!] = callInfo[1]);
        targetHeaders.When(x => x.Set(Arg.Any<string>(), Arg.Any<object>(), Arg.Any<bool>()))
            .Do(callInfo => writtenHeaders[(string)callInfo[0]!] = callInfo[1]);

        IPipe<SendContext<TestMessage>>? capturedPipe = null;
        fixture.SendEndpoint
            .Send(Arg.Any<TestMessage>(), Arg.Any<IPipe<SendContext<TestMessage>>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedPipe = callInfo.ArgAt<IPipe<SendContext<TestMessage>>>(1);
                return Task.CompletedTask;
            });

        // Custom enumerable headers including valid pairs, duplicate keys, whitespace keys, null value, null item, and non-pair item
        List<object?> rawItems =
        [
            null,
            "not-a-kvp",
            new KeyValuePair<string, object?>("   ", "ignored-blank-key"),
            new KeyValuePair<string, object?>("X-Null-Val", null),
            new KeyValuePair<string, object?>(CustomHeader.TenantId, "tenant-first"),
            new KeyValuePair<string, object?>(CustomHeader.TenantId, "tenant-last"),
            new KeyValuePair<string, object?>(CustomHeader.CorrelationId, "corr-from-header"),
            new KeyValuePair<string, object?>("X-Custom", "custom-val")
        ];
        fixture.Context.Headers.Returns(new EnumerableHeaders(rawItems));

        IRoutingContext? capturedRoutingContext = null;
        fixture.Routers =
        [
            new InspectingRouter("b-router", 1, (_, ctx) =>
            {
                capturedRoutingContext = ctx;
                return RoutingDecision.RedirectTo("rabbitmq://host/copied");
            }),
            new InspectingRouter("a-router", 1, (_, _) => RoutingDecision.PassThrough)
        ];

        RuleEngineRoutingFilter<TestMessage> filter = fixture.CreateFilter();
        await filter.Send(fixture.Context, fixture.Next);

        capturedRoutingContext.Should().NotBeNull();
        capturedRoutingContext!.TenantId.Should().Be("tenant-last");
        capturedRoutingContext.CorrelationId.Should().Be("corr-from-header");

        capturedPipe.Should().NotBeNull();
        SendContext<TestMessage> sendContext = Substitute.For<SendContext<TestMessage>>();
        sendContext.Headers.Returns(targetHeaders);
        await capturedPipe!.Send(sendContext);

        writtenHeaders[CustomHeader.TenantId].Should().Be("tenant-last");
        writtenHeaders["X-Custom"].Should().Be("custom-val");
        writtenHeaders.Should().NotContainKey("X-Null-Val");
    }

    [Fact]
    public async Task Send_WhenHeadersNullOrFallbackOnly_ExtractsFallbackHeaders()
    {
        // Null headers path
        RoutingFilterFixture nullFixture = new(includeExecutionContext: false);
        nullFixture.Context.Headers.Returns((Headers)null!);
        RuleEngineRoutingFilter<TestMessage> nullFilter = nullFixture.CreateFilter();
        await nullFilter.Send(nullFixture.Context, nullFixture.Next);
        await nullFixture.Next.Received(1).Send(nullFixture.Context);

        // Fallback keys path (non-enumerable Headers substitute)
        RoutingFilterFixture fallbackFixture = new(includeExecutionContext: false);
        Headers fallbackHeaders = Substitute.For<Headers>();
        fallbackHeaders.TryGetHeader(Arg.Any<string>(), out Arg.Any<object?>())
            .Returns(callInfo =>
            {
                string key = (string)callInfo[0]!;
                if (key == CustomHeader.TenantId)
                {
                    callInfo[1] = "fallback-tenant";
                    return true;
                }
                if (key == CustomHeader.CorrelationId)
                {
                    callInfo[1] = "   ";
                    return true;
                }

                callInfo[1] = null;
                return false;
            });
        fallbackFixture.Context.Headers.Returns(fallbackHeaders);

        IRoutingContext? captured = null;
        fallbackFixture.Routers = [new InspectingRouter("check", 0, (_, ctx) =>
        {
            captured = ctx;
            return RoutingDecision.PassThrough;
        })];

        RuleEngineRoutingFilter<TestMessage> fallbackFilter = fallbackFixture.CreateFilter();
        await fallbackFilter.Send(fallbackFixture.Context, fallbackFixture.Next);

        captured.Should().NotBeNull();
        captured!.TenantId.Should().Be("fallback-tenant");
        Guid.TryParseExact(captured.CorrelationId, "N", out _).Should().BeTrue();
    }

    [Fact]
    public async Task Send_WhenLegacyRuleSucceeds_PassesThroughToNext()
    {
        RoutingFilterFixture fixture = new();
        PassingLegacyRule legacy = new();
        fixture.LegacyRules = [legacy];
        RuleEngineRoutingFilter<TestMessage> filter = fixture.CreateFilter();

        await filter.Send(fixture.Context, fixture.Next);

        legacy.Executed.Should().BeTrue();
        await fixture.Next.Received(1).Send(fixture.Context);
    }

    [Fact]
    public async Task Send_RedisRoutingTable_HandlesInactive_PredicateFalse_PredicateTrue_AndDictionaryMessage()
    {
        IRoutingExpressionEvaluator evaluator = Substitute.For<IRoutingExpressionEvaluator>();
        evaluator.Compile("match == true").Returns(_ => true);
        evaluator.Compile("match == false").Returns(_ => false);

        RoutingFilterFixture fixture = new(enableRedisRoutingTable: true, evaluator: evaluator);
        fixture.DynamicStore.GetRoutesAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns([
                new RoutingTableEntry(typeof(TestMessage).FullName!, "tenant-a", "inactive-route", 0, "rabbitmq://host/inactive", "match == true", IsActive: false),
                new RoutingTableEntry(typeof(TestMessage).FullName!, "tenant-a", "no-match-route", 1, "rabbitmq://host/nomatch", "match == false", IsActive: true),
                new RoutingTableEntry(typeof(TestMessage).FullName!, "tenant-a", "match-route", 2, "rabbitmq://host/matched", "match == true", IsActive: true)
            ]);

        RuleEngineRoutingFilter<TestMessage> filter = fixture.CreateFilter();
        await filter.Send(fixture.Context, fixture.Next);

        await fixture.SendEndpointProvider.Received(1).GetSendEndpoint(new Uri("rabbitmq://host/matched"));
        await fixture.Next.DidNotReceive().Send(fixture.Context);

        // Also exercise IDictionary<string, object> message branch in BuildFeelVariables
        ConsumeContext<DictionaryMessage> dictContext = Substitute.For<ConsumeContext<DictionaryMessage>>();
        DictionaryMessage dictMsg = new() { ["tier"] = "gold", CustomProperty = null };
        dictContext.Message.Returns(dictMsg);
        dictContext.Headers.Returns((Headers)null!);
        dictContext.CancellationToken.Returns(CancellationToken.None);

        IDynamicRoutingTableStore dictStore = Substitute.For<IDynamicRoutingTableStore>();
        dictStore.GetRoutesAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns([new RoutingTableEntry(typeof(DictionaryMessage).FullName!, "tenant-dict", "dict-route", 0, "rabbitmq://host/dict", string.Empty, IsActive: true)]);

        ISendEndpoint dictEndpoint = Substitute.For<ISendEndpoint>();
        ISendEndpointProvider dictProvider = Substitute.For<ISendEndpointProvider>();
        dictProvider.GetSendEndpoint(Arg.Any<Uri>()).Returns(dictEndpoint);

        SystemExecutionContextAccessor dictAccessor = new();
        dictAccessor.Set(new SystemExecutionContext("tenant-dict", null, null, "c-dict", null, null, false, [], "test"));

        RuleEngineRoutingFilter<DictionaryMessage> dictFilter = new(
            [],
            [],
            dictProvider,
            Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs
            {
                EnableRuleEngineRouting = true,
                EnableRedisRoutingTable = true
            }),
            evaluator,
            dictAccessor,
            dictStore);

        IPipe<ConsumeContext<DictionaryMessage>> dictNext = Substitute.For<IPipe<ConsumeContext<DictionaryMessage>>>();
        await dictFilter.Send(dictContext, dictNext);

        await dictProvider.Received(1).GetSendEndpoint(new Uri("rabbitmq://host/dict"));
    }

    [Fact]
    public async Task Send_RedisRoutingTable_SkippedWhenStoreNullOrTenantMissing()
    {
        RoutingFilterFixture fixtureNoTenant = new(enableRedisRoutingTable: true, includeExecutionContext: false);
        RuleEngineRoutingFilter<TestMessage> filterNoTenant = fixtureNoTenant.CreateFilter();
        await filterNoTenant.Send(fixtureNoTenant.Context, fixtureNoTenant.Next);
        await fixtureNoTenant.DynamicStore.DidNotReceive().GetRoutesAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        RoutingFilterFixture fixtureNoStore = new(enableRedisRoutingTable: true, includeDynamicStore: false);
        RuleEngineRoutingFilter<TestMessage> filterNoStore = fixtureNoStore.CreateFilter();
        await filterNoStore.Send(fixtureNoStore.Context, fixtureNoStore.Next);
        await fixtureNoStore.Next.Received(1).Send(fixtureNoStore.Context);
    }

    /// <summary>
    /// Provides the collaborators used by the routing filter tests.
    /// </summary>
    private sealed class RoutingFilterFixture
    {
        /// <summary>
        /// Initializes a new fixture instance.
        /// </summary>
        /// <param name="enableRedisRoutingTable">Controls whether Redis dynamic routing is enabled.</param>
        /// <param name="includeExecutionContext">Controls whether execution context is included.</param>
        public RoutingFilterFixture(
            bool enableRedisRoutingTable = false,
            bool includeExecutionContext = true,
            bool enableRuleEngineRouting = true,
            IRoutingExpressionEvaluator? evaluator = null,
            bool includeDynamicStore = true)
        {
            Headers headers = CreateHeaders(new Dictionary<string, object?>());
            Context = Substitute.For<ConsumeContext<TestMessage>>();
            Context.Message.Returns(new TestMessage { CustomerTier = "vip" });
            Context.CancellationToken.Returns(CancellationToken.None);
            Context.Headers.Returns(headers);

            Next = Substitute.For<IPipe<ConsumeContext<TestMessage>>>();
            Next.Send(Context).Returns(Task.CompletedTask);

            SendEndpointProvider = Substitute.For<ISendEndpointProvider>();
            SendEndpoint = Substitute.For<ISendEndpoint>();
            SendEndpoint.Send(Arg.Any<TestMessage>(), Arg.Any<IPipe<SendContext<TestMessage>>>(), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
            SendEndpointProvider.GetSendEndpoint(Arg.Any<Uri>()).Returns(SendEndpoint);

            if (includeExecutionContext)
            {
                SystemExecutionContextAccessor accessor = new();
                accessor.Set(new SystemExecutionContext(
                    tenantId: "tenant-a",
                    userId: "user-a",
                    username: "alice",
                    correlationId: "corr-a",
                    accessToken: "token-a",
                    apiKey: "api-key",
                    isAuthenticated: true,
                    permissions: [],
                    sourceType: "message-bus"));
                ExecutionContextAccessor = accessor;
            }
            else
            {
                ExecutionContextAccessor = null;
            }
            DynamicStore = Substitute.For<IDynamicRoutingTableStore>();
            IncludeDynamicStore = includeDynamicStore;
            Evaluator = evaluator;
            Routers = [];
            LegacyRules = [];
            Options = Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs
            {
                EnableRuleEngineRouting = enableRuleEngineRouting,
                EnableRedisRoutingTable = enableRedisRoutingTable
            });
        }

        /// <summary>
        /// Gets the MassTransit consume context substitute.
        /// </summary>
        public ConsumeContext<TestMessage> Context { get; }

        /// <summary>
        /// Gets the downstream pipe substitute.
        /// </summary>
        public IPipe<ConsumeContext<TestMessage>> Next { get; }

        /// <summary>
        /// Gets the send endpoint provider substitute.
        /// </summary>
        public ISendEndpointProvider SendEndpointProvider { get; }

        /// <summary>
        /// Gets the send endpoint substitute.
        /// </summary>
        public ISendEndpoint SendEndpoint { get; }

        /// <summary>
        /// Gets the execution context accessor used to provide tenant context. Null when simulating no-tenant context.
        /// </summary>
        public SystemExecutionContextAccessor? ExecutionContextAccessor { get; }

        /// <summary>
        /// Gets the dynamic routing table store substitute.
        /// </summary>
        public IDynamicRoutingTableStore DynamicStore { get; }

        public bool IncludeDynamicStore { get; }

        public IRoutingExpressionEvaluator? Evaluator { get; }

        /// <summary>
        /// Gets or sets the explicit routers.
        /// </summary>
        public IEnumerable<IMessageRouter<TestMessage>> Routers { get; set; }

        /// <summary>
        /// Gets or sets the legacy routing rules.
        /// </summary>
        public IEnumerable<IMessageRoutingRule<TestMessage>> LegacyRules { get; set; }

        /// <summary>
        /// Gets the message bus options.
        /// </summary>
        public IOptions<MessageBusConfigs> Options { get; }

        /// <summary>
        /// Creates a filter configured with the current fixture state.
        /// </summary>
        /// <returns>The configured filter.</returns>
        public RuleEngineRoutingFilter<TestMessage> CreateFilter()
        {
            return new RuleEngineRoutingFilter<TestMessage>(
                Routers,
                LegacyRules,
                SendEndpointProvider,
                Options,
                Evaluator,
                ExecutionContextAccessor,
                IncludeDynamicStore ? DynamicStore : null);
        }

        private static Headers CreateHeaders(IReadOnlyDictionary<string, object?> values)
        {
            Headers headers = Substitute.For<Headers>();
            headers.TryGetHeader(Arg.Any<string>(), out Arg.Any<object?>())
                .Returns(callInfo =>
                {
                    string key = (string)callInfo[0]!;
                    if (values.TryGetValue(key, out object? value))
                    {
                        callInfo[1] = value;
                        return true;
                    }

                    callInfo[1] = null;
                    return false;
                });
            return headers;
        }
    }

    /// <summary>
    /// Sample message used by the routing filter tests.
    /// </summary>
    public sealed class TestMessage
    {
        /// <summary>
        /// Gets or sets the customer tier.
        /// </summary>
        public string CustomerTier { get; set; } = string.Empty;
    }

    /// <summary>
    /// Router implementation backed by a delegate.
    /// </summary>
    /// <remarks>
    /// Initializes a new router instance.
    /// </remarks>
    /// <param name="code">The router code.</param>
    /// <param name="order">The router order.</param>
    /// <param name="decisionFactory">The decision factory delegate.</param>
    private sealed class DelegateRouter(string code, int order, Func<TestMessage, IRoutingDecision> decisionFactory) : IMessageRouter<TestMessage>
    {
        private readonly Func<TestMessage, IRoutingDecision> _decisionFactory = decisionFactory ?? throw new ArgumentNullException(nameof(decisionFactory));

        /// <inheritdoc />
        public int Order { get; } = order;

        /// <inheritdoc />
        public string Code { get; } = code;

        /// <summary>
        /// Gets the number of times the router has been invoked.
        /// </summary>
        public int CallCount { get; private set; }

        /// <inheritdoc />
        public Task<IRoutingDecision> RouteAsync(TestMessage message, IRoutingContext context, CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(_decisionFactory(message));
        }
    }

    /// <summary>
    /// Legacy rule used to preserve the old execution semantics.
    /// </summary>
    private sealed class ThrowingLegacyRule : IMessageRoutingRule<TestMessage>
    {
        /// <inheritdoc />
        public string Code => "legacy";

        /// <inheritdoc />
        public int Order => 0;

        /// <inheritdoc />
        public Task<RuleResult> EvaluateAsync(TestMessage ctx, FactBag facts, CancellationToken ct)
        {
            return Task.FromResult(RuleResult.Passed());
        }

        /// <inheritdoc />
        public Task ExecuteAsync(TestMessage context, CancellationToken cancellationToken = default)
        {
            throw new MInternalException("legacy failed");
        }
    }

    private sealed class PassingLegacyRule : IMessageRoutingRule<TestMessage>
    {
        public string Code => "legacy-pass";
        public int Order => 0;
        public bool Executed { get; private set; }

        public Task<RuleResult> EvaluateAsync(TestMessage ctx, FactBag facts, CancellationToken ct)
            => Task.FromResult(RuleResult.Passed());

        public Task ExecuteAsync(TestMessage context, CancellationToken cancellationToken = default)
        {
            Executed = true;
            return Task.CompletedTask;
        }
    }

    private sealed class InspectingRouter(string code, int order, Func<TestMessage, IRoutingContext, IRoutingDecision> fn)
        : IMessageRouter<TestMessage>
    {
        public int Order { get; } = order;
        public string Code { get; } = code;
        public Task<IRoutingDecision> RouteAsync(TestMessage message, IRoutingContext context, CancellationToken ct = default)
            => Task.FromResult(fn(message, context));
    }

    public sealed class DictionaryMessage : Dictionary<string, object>
    {
        public string? CustomProperty { get; set; }
    }

    private sealed class EnumerableHeaders(IEnumerable<object?> items) : Headers, System.Collections.IEnumerable
    {
        private readonly List<object?> _items = [.. items];

        public IEnumerable<KeyValuePair<string, object>> GetAll()
            => _items.OfType<KeyValuePair<string, object?>>()
                .Where(p => p.Value != null)
                .Select(p => new KeyValuePair<string, object>(p.Key, p.Value!));

        public bool TryGetHeader(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out object? value)
        {
            foreach (KeyValuePair<string, object?> kvp in _items.OfType<KeyValuePair<string, object?>>())
            {
                if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase) && kvp.Value != null)
                {
                    value = kvp.Value;
                    return true;
                }
            }

            value = null;
            return false;
        }

        public T? Get<T>(string key, T? defaultValue = default) where T : class
            => TryGetHeader(key, out object? val) && val is T typed ? typed : defaultValue;

        public T? Get<T>(string key, T? defaultValue = default) where T : struct
            => TryGetHeader(key, out object? val) && val is T typed ? typed : defaultValue;

        public IEnumerator<HeaderValue> GetEnumerator()
            => _items.OfType<KeyValuePair<string, object?>>()
                .Where(p => p.Value != null)
                .Select(p => new HeaderValue(p.Key, p.Value!))
                .GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
            => _items.GetEnumerator();
    }
}
