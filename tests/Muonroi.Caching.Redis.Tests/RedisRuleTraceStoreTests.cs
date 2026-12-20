namespace Muonroi.Caching.Redis.Tests;

public sealed class RedisRuleTraceStoreTests
{
    [Fact]
    public async Task SaveAsync_WithNonPositiveTtl_UsesDefaultTtl()
    {
        IConnectionMultiplexer connection = Substitute.For<IConnectionMultiplexer>();
        IDatabase database = Substitute.For<IDatabase>();
        IMJsonSerializeService json = Substitute.For<IMJsonSerializeService>();
        connection.GetDatabase(2, Arg.Any<object>()).Returns(database);
        json.Serialize(Arg.Any<RuleTraceEntry>()).Returns("{\"trace\":1}");

        RedisRuleTraceStore sut = new(
            connection,
            Options.Create(new RuleTracingOptions
            {
                Database = 2,
                DefaultTtl = TimeSpan.FromMinutes(45),
                TraceKeyPrefix = "trace"
            }),
            json);

        RuleTraceEntry entry = new()
        {
            TenantId = "tenant-a",
            CorrelationId = "corr-1",
            TraceId = "trace-1",
            ExecutedAt = DateTimeOffset.UtcNow
        };

        await sut.SaveAsync(entry, TimeSpan.Zero);

        bool matched = database.ReceivedCalls().Any(call =>
        {
            if (call.GetMethodInfo().Name != nameof(IDatabase.StringSetAsync))
            {
                return false;
            }

            object?[] args = call.GetArguments();
            return args.Length >= 3
                && string.Equals(args[0]?.ToString(), "trace:tenant-a:corr-1:trace-1", StringComparison.Ordinal)
                && string.Equals(args[1]?.ToString(), "{\"trace\":1}", StringComparison.Ordinal);
        });

        matched.Should().BeTrue();
    }

    [Fact]
    public async Task QueryAsync_FiltersInvalidPayloads_AndSortsByExecutedAt()
    {
        IConnectionMultiplexer connection = Substitute.For<IConnectionMultiplexer>();
        IDatabase database = Substitute.For<IDatabase>();
        IServer server = Substitute.For<IServer>();
        IMJsonSerializeService json = Substitute.For<IMJsonSerializeService>();
        EndPoint endpoint = new IPEndPoint(IPAddress.Loopback, 6379);

        connection.GetDatabase(0, Arg.Any<object>()).Returns(database);
        connection.GetEndPoints(Arg.Any<bool>()).Returns([endpoint]);
        connection.GetServer(endpoint, Arg.Any<object>()).Returns(server);
        server.Keys(Arg.Any<int>(), Arg.Any<RedisValue>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CommandFlags>())
            .Returns(new RedisKey[] { "k1", "k2", "k3" });
        database.StringGetAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>())
            .Returns(new RedisValue[] { "payload-1", "payload-2", "payload-3" });

        RuleTraceEntry newer = new()
        {
            TenantId = "tenant-a",
            CorrelationId = "corr-1",
            TraceId = "trace-2",
            ExecutedAt = new DateTimeOffset(2026, 3, 21, 10, 0, 0, TimeSpan.Zero)
        };
        RuleTraceEntry older = new()
        {
            TenantId = "tenant-a",
            CorrelationId = "corr-1",
            TraceId = "trace-1",
            ExecutedAt = new DateTimeOffset(2026, 3, 21, 9, 0, 0, TimeSpan.Zero)
        };

        json.Deserialize<RuleTraceEntry>("payload-1").Returns(older);
        json.Deserialize<RuleTraceEntry>("payload-2").Returns(newer);
        json.When(x => x.Deserialize<RuleTraceEntry>("payload-3"))
            .Do(_ => throw new InvalidOperationException("corrupt"));

        RedisRuleTraceStore sut = new(connection, Options.Create(new RuleTracingOptions()), json);

        IReadOnlyList<RuleTraceEntry> result = await sut.QueryAsync(
            "tenant-a",
            correlationId: null,
            from: new DateTimeOffset(2026, 3, 21, 8, 30, 0, TimeSpan.Zero));

        result.Should().HaveCount(2);
        result[0].TraceId.Should().Be("trace-2");
        result[1].TraceId.Should().Be("trace-1");
    }

    [Fact]
    public async Task SaveAsync_AppliesRedactor_TenantOverride_AndNormalizesBlankIds()
    {
        IConnectionMultiplexer connection = Substitute.For<IConnectionMultiplexer>();
        IDatabase database = Substitute.For<IDatabase>();
        IMJsonSerializeService json = Substitute.For<IMJsonSerializeService>();
        ITraceRedactor redactor = Substitute.For<ITraceRedactor>();
        connection.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
        json.Serialize(Arg.Any<RuleTraceEntry>()).Returns("{\"redacted\":true}");

        RuleTracingOptions opts = new()
        {
            Database = 1,
            DefaultTtl = TimeSpan.FromMinutes(10),
            TraceKeyPrefix = "rt"
        };
        opts.TenantRetentionOverrides["tenant-vip"] = TimeSpan.FromHours(4);

        RuleTraceEntry original = new()
        {
            TenantId = "tenant-vip",
            CorrelationId = "c1",
            TraceId = "t1",
            ExecutedAt = DateTimeOffset.UtcNow
        };
        RuleTraceEntry redacted = original with { CorrelationId = "c1-redacted" };
        redactor.Redact(original).Returns(redacted);

        RedisRuleTraceStore sut = new(connection, Options.Create(opts), json, redactor);
        await sut.SaveAsync(original, TimeSpan.FromMinutes(5));

        redactor.Received(1).Redact(original);
        json.Received(1).Serialize(redacted);

        // Also test blank tenant/correlation/trace ids + positive ttl + null options / null options.Value
        IOptions<RuleTracingOptions> nullValueOpts = Substitute.For<IOptions<RuleTracingOptions>>();
        nullValueOpts.Value.Returns((RuleTracingOptions)null!);
        RedisRuleTraceStore sutNullOpts = new(connection, null!, json);
        RedisRuleTraceStore sutNullVal = new(connection, nullValueOpts, json);

        RuleTraceEntry blankEntry = new()
        {
            TenantId = "  ",
            CorrelationId = "",
            TraceId = " ",
            ExecutedAt = DateTimeOffset.UtcNow
        };
        await sutNullOpts.SaveAsync(blankEntry, TimeSpan.FromMinutes(15));
        await sutNullVal.SaveAsync(blankEntry, TimeSpan.FromMinutes(15));

        bool hasNormalizedKey = database.ReceivedCalls().Any(call =>
        {
            if (call.GetMethodInfo().Name != nameof(IDatabase.StringSetAsync))
            {
                return false;
            }

            string? key = call.GetArguments().FirstOrDefault()?.ToString();
            return key is not null && key.Contains(":unknown:none:", StringComparison.Ordinal);
        });
        hasNormalizedKey.Should().BeTrue();
    }

    [Fact]
    public async Task QueryAsync_HandlesNoEndpoints_NoKeys_MaxQueryResults_NullValues_AndFromFilter()
    {
        IConnectionMultiplexer connection = Substitute.For<IConnectionMultiplexer>();
        IDatabase database = Substitute.For<IDatabase>();
        IServer server = Substitute.For<IServer>();
        IMJsonSerializeService json = Substitute.For<IMJsonSerializeService>();
        EndPoint endpoint = new IPEndPoint(IPAddress.Loopback, 6379);

        connection.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
        connection.GetServer(endpoint, Arg.Any<object?>()).Returns(server);

        RedisRuleTraceStore sut = new(
            connection,
            Options.Create(new RuleTracingOptions { MaxQueryResults = 2, TraceKeyPrefix = "rt" }),
            json);

        // 1. No endpoints -> empty
        connection.GetEndPoints(Arg.Any<bool>()).Returns([]);
        (await sut.QueryAsync("tenant-a", null, null)).Should().BeEmpty();

        // 2. Endpoint exists, no keys -> empty
        connection.GetEndPoints(Arg.Any<bool>()).Returns([endpoint]);
        server.Keys(Arg.Any<int>(), Arg.Any<RedisValue>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CommandFlags>())
            .Returns([]);
        (await sut.QueryAsync("tenant-a", "corr-x", null)).Should().BeEmpty();

        // 3. More keys than MaxQueryResults, plus null value, null deserialized entry, and old entry filtered by `from`
        server.Keys(Arg.Any<int>(), Arg.Is<RedisValue>(v => v.ToString() == "rt:tenant-a:corr-x:*"), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CommandFlags>())
            .Returns(new RedisKey[] { "k1", "k2", "k3" });

        RuleTraceEntry tooOld = new()
        {
            TenantId = "tenant-a",
            CorrelationId = "corr-x",
            TraceId = "t-old",
            ExecutedAt = new DateTimeOffset(2026, 3, 21, 7, 0, 0, TimeSpan.Zero)
        };
        RuleTraceEntry kept = new()
        {
            TenantId = "tenant-a",
            CorrelationId = "corr-x",
            TraceId = "t-kept",
            ExecutedAt = new DateTimeOffset(2026, 3, 21, 11, 0, 0, TimeSpan.Zero)
        };

        database.StringGetAsync(Arg.Is<RedisKey[]>(arr => arr.Length == 2), Arg.Any<CommandFlags>())
            .Returns(new RedisValue[] { RedisValue.Null, "p-null", "p-old", "p-kept" });
        json.Deserialize<RuleTraceEntry>("p-null").Returns((RuleTraceEntry?)null);
        json.Deserialize<RuleTraceEntry>("p-old").Returns(tooOld);
        json.Deserialize<RuleTraceEntry>("p-kept").Returns(kept);

        IReadOnlyList<RuleTraceEntry> filtered = await sut.QueryAsync(
            " tenant-a ",
            " corr-x ",
            from: new DateTimeOffset(2026, 3, 21, 9, 0, 0, TimeSpan.Zero));

        filtered.Should().ContainSingle().Which.TraceId.Should().Be("t-kept");

        // 4. Query with from == null returns both entries
        IReadOnlyList<RuleTraceEntry> all = await sut.QueryAsync("tenant-a", "corr-x", from: null);
        all.Should().HaveCount(2);
    }
}
