namespace Muonroi.Caching.Redis.Tests;

/// <summary>
/// Verifies Redis-backed routing table caching and invalidation behavior.
/// </summary>
public class RedisRoutingTableStoreTests
{
    /// <summary>
    /// Ensures that the first lookup loads active routes from Redis.
    /// </summary>
    [Fact]
    public async Task GetRoutesAsync_OnCacheMiss_LoadsEntriesFromRedis()
    {
        RedisRoutingStoreFixture fixture = new();
        RoutingTableEntry primary = fixture.AddEntry("payload-primary", "primary", 10);

        IReadOnlyList<RoutingTableEntry> result = await fixture.Store.GetRoutesAsync("OrderCreated", "tenant-a");

        result.Should().ContainSingle().Which.Should().BeEquivalentTo(primary);
        await fixture.Database.Received(1).HashValuesAsync("mrt:tenant-a:OrderCreated", Arg.Any<CommandFlags>());
    }

    /// <summary>
    /// Ensures that a cached lookup does not hit Redis again within the TTL window.
    /// </summary>
    [Fact]
    public async Task GetRoutesAsync_OnCacheHit_SkipsSecondRedisCall()
    {
        RedisRoutingStoreFixture fixture = new();
        fixture.AddEntry("payload-primary", "primary", 10);

        IReadOnlyList<RoutingTableEntry> first = await fixture.Store.GetRoutesAsync("OrderCreated", "tenant-a");
        IReadOnlyList<RoutingTableEntry> second = await fixture.Store.GetRoutesAsync("OrderCreated", "tenant-a");

        first.Should().HaveCount(1);
        second.Should().HaveCount(1);
        await fixture.Database.Received(1).HashValuesAsync("mrt:tenant-a:OrderCreated", Arg.Any<CommandFlags>());
    }

    /// <summary>
    /// Ensures that upsert writes the hash field and publishes an invalidation event.
    /// </summary>
    [Fact]
    public async Task UpsertRouteAsync_WritesHashField_AndPublishesInvalidation()
    {
        RedisRoutingStoreFixture fixture = new();
        RoutingTableEntry entry = new("OrderCreated", "tenant-a", "priority", 5, "rabbitmq://host/priority", "total > 10");
        fixture.Json.Serialize(Arg.Is<RoutingTableEntry>(x => x.RuleCode == "priority")).Returns("payload-priority");

        await fixture.Store.UpsertRouteAsync(entry);

        await fixture.Database.Received(1).HashSetAsync(
            "mrt:tenant-a:OrderCreated",
            "priority",
            "payload-priority",
            Arg.Any<When>(),
            Arg.Any<CommandFlags>());
        await fixture.Subscriber.Received(1).PublishAsync(
            Arg.Is<RedisChannel>(x => x.ToString() == "routing-table-changed:tenant-a:OrderCreated"),
            "tenant-a|OrderCreated",
            Arg.Any<CommandFlags>());
    }

    /// <summary>
    /// Ensures that pub/sub invalidation clears the local cache and forces a reload.
    /// </summary>
    [Fact]
    public async Task PubSub_Invalidation_EvictsLocalCache()
    {
        RedisRoutingStoreFixture fixture = new();
        fixture.AddEntry("payload-primary", "primary", 10);

        IReadOnlyList<RoutingTableEntry> initial = await fixture.Store.GetRoutesAsync("OrderCreated", "tenant-a");
        fixture.Values = [];

        fixture.PublishInvalidation("tenant-a|OrderCreated");

        IReadOnlyList<RoutingTableEntry> refreshed = await fixture.Store.GetRoutesAsync("OrderCreated", "tenant-a");

        initial.Should().HaveCount(1);
        refreshed.Should().BeEmpty();
        await fixture.Database.Received(2).HashValuesAsync("mrt:tenant-a:OrderCreated", Arg.Any<CommandFlags>());
    }

    /// <summary>
    /// Ensures that missing Redis entries return an empty list rather than null.
    /// </summary>
    [Fact]
    public async Task GetRoutesAsync_WhenRedisHasNoEntries_ReturnsEmptyList()
    {
        RedisRoutingStoreFixture fixture = new();

        IReadOnlyList<RoutingTableEntry> result = await fixture.Store.GetRoutesAsync("OrderCreated", "tenant-a");

        result.Should().NotBeNull();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetRoutesAsync_SkipsEmptyNullAndInactiveEntries_AndReloadsAfterTtlExpires()
    {
        RedisRoutingStoreFixture fixture = new();
        fixture.Values.Add(RedisValue.Null);
        fixture.Values.Add(RedisValue.EmptyString);
        fixture.Values.Add("payload-null");
        fixture.Json.Deserialize<RoutingTableEntry>("payload-null").Returns((RoutingTableEntry?)null);

        RoutingTableEntry inactive = new("OrderCreated", "tenant-a", "inactive", 1, "rabbitmq://host/inactive", null, IsActive: false);
        fixture.Json.Deserialize<RoutingTableEntry>("payload-inactive").Returns(inactive);
        fixture.Values.Add("payload-inactive");

        RoutingTableEntry active = fixture.AddEntry("payload-active", "active", 2);

        IReadOnlyList<RoutingTableEntry> first = await fixture.Store.GetRoutesAsync("OrderCreated", "tenant-a");
        first.Should().ContainSingle().Which.Should().BeEquivalentTo(active);

        // Advance time past default 60s TTL to trigger Redis reload
        fixture.DateTimeService.UtcNow().Returns(new DateTime(2026, 3, 12, 0, 2, 0, DateTimeKind.Utc));
        IReadOnlyList<RoutingTableEntry> second = await fixture.Store.GetRoutesAsync("OrderCreated", "tenant-a");
        second.Should().ContainSingle();
        await fixture.Database.Received(2).HashValuesAsync("mrt:tenant-a:OrderCreated", Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task UpsertRouteAsync_NormalizesWhitespaceFeelExpressionToNull()
    {
        RedisRoutingStoreFixture fixture = new();
        RoutingTableEntry entry = new(" OrderCreated ", " tenant-a ", " rule-1 ", 1, " rabbitmq://host/q ", "   ");
        RoutingTableEntry? serialized = null;
        fixture.Json.Serialize(Arg.Do<RoutingTableEntry>(x => serialized = x)).Returns("payload-1");

        await fixture.Store.UpsertRouteAsync(entry);

        serialized.Should().NotBeNull();
        serialized!.MessageType.Should().Be("OrderCreated");
        serialized.TenantId.Should().Be("tenant-a");
        serialized.RuleCode.Should().Be("rule-1");
        serialized.TargetAddress.Should().Be("rabbitmq://host/q");
        serialized.FeelExpression.Should().BeNull();
    }

    [Fact]
    public async Task RemoveRouteAsync_DeletesHashField_EvictsCache_AndPublishesInvalidation()
    {
        RedisRoutingStoreFixture fixture = new();
        fixture.AddEntry("payload-primary", "primary", 10);
        _ = await fixture.Store.GetRoutesAsync("OrderCreated", "tenant-a");

        await fixture.Store.RemoveRouteAsync("OrderCreated", "tenant-a", "primary");

        await fixture.Database.Received(1).HashDeleteAsync("mrt:tenant-a:OrderCreated", "primary", Arg.Any<CommandFlags>());
        await fixture.Subscriber.Received(1).PublishAsync(
            Arg.Is<RedisChannel>(x => x.ToString() == "routing-table-changed:tenant-a:OrderCreated"),
            "tenant-a|OrderCreated",
            Arg.Any<CommandFlags>());
    }

    [Fact]
    public void PubSub_Invalidation_WithWhitespacePayload_IsIgnored_AndDisposeUnsubscribesOnce()
    {
        RedisRoutingStoreFixture fixture = new();

        fixture.PublishInvalidation("   ");
        fixture.Store.Dispose();
        fixture.Store.Dispose();

        fixture.Subscriber.Received(1).Unsubscribe(
            Arg.Is<RedisChannel>(x => x.ToString() == "routing-table-changed:*"),
            Arg.Any<Action<RedisChannel, RedisValue>>(),
            Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task Ctor_WithNullOptionsOrNullOptionValue_UsesDefaults()
    {
        IConnectionMultiplexer mux = Substitute.For<IConnectionMultiplexer>();
        IDatabase db = Substitute.For<IDatabase>();
        ISubscriber sub = Substitute.For<ISubscriber>();
        IMJsonSerializeService json = Substitute.For<IMJsonSerializeService>();
        IMDateTimeService dt = Substitute.For<IMDateTimeService>();
        dt.UtcNow().Returns(new DateTime(2026, 3, 12, 0, 0, 0, DateTimeKind.Utc));
        db.HashValuesAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(Array.Empty<RedisValue>());
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        mux.GetSubscriber(Arg.Any<object?>()).Returns(sub);

        using RedisRoutingTableStore storeNullOptions = new(mux, json, dt, options: null);
        IOptions<RedisRoutingTableOptions> nullValueOptions = Substitute.For<IOptions<RedisRoutingTableOptions>>();
        nullValueOptions.Value.Returns((RedisRoutingTableOptions)null!);
        using RedisRoutingTableStore storeNullValue = new(mux, json, dt, options: nullValueOptions);

        IReadOnlyList<RoutingTableEntry> r1 = await storeNullOptions.GetRoutesAsync("M1", "t1");
        IReadOnlyList<RoutingTableEntry> r2 = await storeNullValue.GetRoutesAsync("M2", "t2");

        r1.Should().BeEmpty();
        r2.Should().BeEmpty();
    }

    /// <summary>
    /// Captures the Redis collaborators used by the routing table store.
    /// </summary>
    private sealed class RedisRoutingStoreFixture
    {
        private Action<RedisChannel, RedisValue>? _subscriptionHandler;

        /// <summary>
        /// Initializes a new fixture instance.
        /// </summary>
        public RedisRoutingStoreFixture()
        {
            ConnectionMultiplexer = Substitute.For<IConnectionMultiplexer>();
            Database = Substitute.For<IDatabase>();
            Subscriber = Substitute.For<ISubscriber>();
            Json = Substitute.For<IMJsonSerializeService>();
            DateTimeService = Substitute.For<IMDateTimeService>();
            DateTimeService.UtcNow().Returns(new DateTime(2026, 3, 12, 0, 0, 0, DateTimeKind.Utc));
            Values = [];

            Database.HashValuesAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
                .Returns(_ => [.. Values]);
            Subscriber.When(x => x.Subscribe(Arg.Any<RedisChannel>(), Arg.Any<Action<RedisChannel, RedisValue>>(), Arg.Any<CommandFlags>()))
                .Do(callInfo => _subscriptionHandler = callInfo.Arg<Action<RedisChannel, RedisValue>>());

            ConnectionMultiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(Database);
            ConnectionMultiplexer.GetSubscriber(Arg.Any<object?>()).Returns(Subscriber);

            Store = new RedisRoutingTableStore(
                ConnectionMultiplexer,
                Json,
                DateTimeService,
                Options.Create(new RedisRoutingTableOptions()));
        }

        /// <summary>
        /// Gets the Redis connection substitute.
        /// </summary>
        public IConnectionMultiplexer ConnectionMultiplexer { get; }

        /// <summary>
        /// Gets the Redis database substitute.
        /// </summary>
        public IDatabase Database { get; }

        /// <summary>
        /// Gets the Redis subscriber substitute.
        /// </summary>
        public ISubscriber Subscriber { get; }

        /// <summary>
        /// Gets the JSON serializer substitute.
        /// </summary>
        public IMJsonSerializeService Json { get; }

        /// <summary>
        /// Gets the time service substitute.
        /// </summary>
        public IMDateTimeService DateTimeService { get; }

        /// <summary>
        /// Gets the store under test.
        /// </summary>
        public RedisRoutingTableStore Store { get; }

        /// <summary>
        /// Gets or sets the raw Redis hash values returned by the database.
        /// </summary>
        public List<RedisValue> Values { get; set; }

        /// <summary>
        /// Adds a serialized routing entry to the Redis hash result set.
        /// </summary>
        /// <param name="payload">The payload returned by Redis.</param>
        /// <param name="ruleCode">The rule code.</param>
        /// <param name="order">The route order.</param>
        /// <returns>The registered routing entry.</returns>
        public RoutingTableEntry AddEntry(string payload, string ruleCode, int order)
        {
            RoutingTableEntry entry = new("OrderCreated", "tenant-a", ruleCode, order, $"rabbitmq://host/{ruleCode}", "total > 0");
            Json.Deserialize<RoutingTableEntry>(payload).Returns(entry);
            Values.Add(payload);
            return entry;
        }

        /// <summary>
        /// Pushes a pub/sub invalidation payload into the store subscription.
        /// </summary>
        /// <param name="payload">The invalidation cache key payload.</param>
        public void PublishInvalidation(string payload)
        {
            _subscriptionHandler.Should().NotBeNull();
            _subscriptionHandler!(RedisChannel.Pattern("routing-table-changed:*"), payload);
        }
    }
}
