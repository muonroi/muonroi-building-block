using Muonroi.Caching.Redis.Diagnostics;
using Muonroi.Core.Abstractions.Diagnostics;

namespace Muonroi.Caching.Redis.Tests;

public sealed class RedisTraceSessionStoreTests
{
    [Fact]
    public async Task SaveAsync_WithTenantAndExplicitTtl_WritesBatchAndExecutes()
    {
        (RedisTraceSessionStore sut, IDatabase db, IMJsonSerializeService json) = CreateSut();
        IBatch batch = Substitute.For<IBatch>();
        db.CreateBatch(Arg.Any<object?>()).Returns(batch);

        DateTime startedAt = new(2026, 5, 10, 14, 30, 0, DateTimeKind.Utc);
        MTraceSessionRecord session = new()
        {
            SessionId = "sess-1",
            TenantId = "tenant-a",
            StartedAt = startedAt,
            DurationMs = 12.5
        };
        json.Serialize(session).Returns("{\"sessionId\":\"sess-1\"}");
        TimeSpan ttl = TimeSpan.FromHours(6);

        await sut.SaveAsync(session, ttl);

        batch.Received(1).Execute();
        bool stringSetMatched = batch.ReceivedCalls().Any(call =>
        {
            if (call.GetMethodInfo().Name != nameof(IBatch.StringSetAsync))
            {
                return false;
            }

            object?[] args = call.GetArguments();
            return args.Length >= 2
                && string.Equals(args[0]?.ToString(), "trace:session:tenant-a:sess-1", StringComparison.Ordinal)
                && string.Equals(args[1]?.ToString(), "{\"sessionId\":\"sess-1\"}", StringComparison.Ordinal);
        });
        stringSetMatched.Should().BeTrue();

        _ = batch.Received(1).SortedSetAddAsync(
            "trace:sessions:tenant-a:20260510",
            "sess-1",
            startedAt.Ticks,
            Arg.Any<SortedSetWhen>(),
            Arg.Any<CommandFlags>());
        _ = batch.Received(1).KeyExpireAsync(
            "trace:sessions:tenant-a:20260510",
            ttl,
            Arg.Any<ExpireWhen>(),
            Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task SaveAsync_WithNullTenantAndNullTtl_UsesGlobalAndDefaultTtl()
    {
        (RedisTraceSessionStore sut, IDatabase db, IMJsonSerializeService json) = CreateSut();
        IBatch batch = Substitute.For<IBatch>();
        db.CreateBatch(Arg.Any<object?>()).Returns(batch);

        DateTime startedAt = new(2026, 5, 11, 8, 0, 0, DateTimeKind.Utc);
        MTraceSessionRecord session = new()
        {
            SessionId = "sess-2",
            TenantId = null,
            StartedAt = startedAt
        };
        json.Serialize(session).Returns("{\"sessionId\":\"sess-2\"}");

        await sut.SaveAsync(session);

        batch.Received(1).Execute();
        bool stringSetMatched = batch.ReceivedCalls().Any(call =>
        {
            if (call.GetMethodInfo().Name != nameof(IBatch.StringSetAsync))
            {
                return false;
            }

            object?[] args = call.GetArguments();
            return args.Length >= 2
                && string.Equals(args[0]?.ToString(), "trace:session:global:sess-2", StringComparison.Ordinal);
        });
        stringSetMatched.Should().BeTrue();

        _ = batch.Received(1).SortedSetAddAsync(
            "trace:sessions:global:20260511",
            "sess-2",
            startedAt.Ticks,
            Arg.Any<SortedSetWhen>(),
            Arg.Any<CommandFlags>());
        _ = batch.Received(1).KeyExpireAsync(
            "trace:sessions:global:20260511",
            TimeSpan.FromHours(24),
            Arg.Any<ExpireWhen>(),
            Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task GetAsync_WhenFound_DeserializesRecord_AndFallsBackToGlobalTenant()
    {
        (RedisTraceSessionStore sut, IDatabase db, IMJsonSerializeService json) = CreateSut();
        MTraceSessionRecord expectedTenant = new() { SessionId = "s1", TenantId = "tenant-a" };
        MTraceSessionRecord expectedGlobal = new() { SessionId = "s2", TenantId = null };

        db.StringGetAsync("trace:session:tenant-a:s1", Arg.Any<CommandFlags>())
            .Returns(Task.FromResult<RedisValue>("payload-1"));
        db.StringGetAsync("trace:session:global:s2", Arg.Any<CommandFlags>())
            .Returns(Task.FromResult<RedisValue>("payload-2"));
        json.Deserialize<MTraceSessionRecord>("payload-1").Returns(expectedTenant);
        json.Deserialize<MTraceSessionRecord>("payload-2").Returns(expectedGlobal);

        MTraceSessionRecord? tenantResult = await sut.GetAsync("s1", "tenant-a");
        MTraceSessionRecord? globalResult = await sut.GetAsync("s2", null);

        tenantResult.Should().BeSameAs(expectedTenant);
        globalResult.Should().BeSameAs(expectedGlobal);
    }

    [Fact]
    public async Task GetAsync_WhenMissing_ReturnsNull()
    {
        (RedisTraceSessionStore sut, IDatabase db, _) = CreateSut();
        db.StringGetAsync("trace:session:tenant-a:missing", Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(RedisValue.Null));

        MTraceSessionRecord? result = await sut.GetAsync("missing", "tenant-a");

        result.Should().BeNull();
    }

    [Fact]
    public async Task QueryByTenantAsync_ReturnsNonNullRecordsForDateRange()
    {
        (RedisTraceSessionStore sut, IDatabase db, IMJsonSerializeService json) = CreateSut();
        DateTime from = new(2026, 5, 12, 0, 0, 0, DateTimeKind.Utc);
        DateTime to = new(2026, 5, 12, 23, 59, 59, DateTimeKind.Utc);

        db.SortedSetRangeByScoreAsync(
                "trace:sessions:tenant-a:20260512",
                from.Ticks,
                to.Ticks,
                Arg.Any<Exclude>(),
                Order.Descending,
                Arg.Any<long>(),
                50,
                Arg.Any<CommandFlags>())
            .Returns(Task.FromResult<RedisValue[]>(["s1", "s2"]));

        MTraceSessionRecord found = new() { SessionId = "s1", TenantId = "tenant-a" };
        db.StringGetAsync("trace:session:tenant-a:s1", Arg.Any<CommandFlags>())
            .Returns(Task.FromResult<RedisValue>("json-s1"));
        db.StringGetAsync("trace:session:tenant-a:s2", Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(RedisValue.Null));
        json.Deserialize<MTraceSessionRecord>("json-s1").Returns(found);

        IReadOnlyList<MTraceSessionRecord> results = await sut.QueryByTenantAsync("tenant-a", from, to, maxResults: 50);

        results.Should().ContainSingle().Which.Should().BeSameAs(found);
    }

    private static (RedisTraceSessionStore Sut, IDatabase Db, IMJsonSerializeService Json) CreateSut()
    {
        IConnectionMultiplexer connection = Substitute.For<IConnectionMultiplexer>();
        IDatabase db = Substitute.For<IDatabase>();
        IMJsonSerializeService json = Substitute.For<IMJsonSerializeService>();
        connection.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        return (new RedisTraceSessionStore(connection, json), db, json);
    }
}
