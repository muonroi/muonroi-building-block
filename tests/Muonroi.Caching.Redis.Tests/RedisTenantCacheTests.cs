using Muonroi.Caching.Redis.Tenancy;

namespace Muonroi.Caching.Redis.Tests;

public sealed class RedisTenantCacheTests
{
    [Fact]
    public void Ctor_WithNullConnection_ThrowsMArgumentException()
    {
        Action act = () => _ = new RedisTenantCache(null!, "tenant-a");

        act.Should().Throw<MArgumentException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Ctor_WithEmptyTenantId_ThrowsMArgumentException(string tenantId)
    {
        IConnectionMultiplexer connection = Substitute.For<IConnectionMultiplexer>();

        Action act = () => _ = new RedisTenantCache(connection, tenantId);

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public async Task SetAsync_StoresNamespacedKeyWithOptionalExpiry()
    {
        (RedisTenantCache sut, IDatabase db, _) = CreateSut("tenant-1");
        db.StringSetAsync(default, default, (TimeSpan?)null, default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(true));

        TimeSpan expiry = TimeSpan.FromMinutes(15);
        bool result = await sut.SetAsync("profile", "alice", expiry);

        result.Should().BeTrue();
        bool matched = db.ReceivedCalls().Any(call =>
        {
            if (call.GetMethodInfo().Name != nameof(IDatabase.StringSetAsync))
            {
                return false;
            }

            object?[] args = call.GetArguments();
            return args.Length >= 3
                && string.Equals(args[0]?.ToString(), "tenant:tenant-1:profile", StringComparison.Ordinal)
                && string.Equals(args[1]?.ToString(), "alice", StringComparison.Ordinal);
        });
        matched.Should().BeTrue();
    }

    [Fact]
    public async Task GetAsync_RetrievesNamespacedKey()
    {
        (RedisTenantCache sut, IDatabase db, _) = CreateSut("tenant-2");
        db.StringGetAsync("tenant:tenant-2:settings", Arg.Any<CommandFlags>())
            .Returns(Task.FromResult<RedisValue>("dark-mode"));

        RedisValue value = await sut.GetAsync("settings");

        value.ToString().Should().Be("dark-mode");
    }

    [Fact]
    public async Task RemoveAsync_DeletesNamespacedKey()
    {
        (RedisTenantCache sut, IDatabase db, _) = CreateSut("tenant-3");
        db.KeyDeleteAsync("tenant:tenant-3:session", Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(true));

        bool removed = await sut.RemoveAsync("session");

        removed.Should().BeTrue();
        await db.Received(1).KeyDeleteAsync("tenant:tenant-3:session", Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task ScanKeysAsync_EnumeratesNamespacedPatternFromServer()
    {
        (RedisTenantCache sut, IDatabase db, IServer server) = CreateSut("tenant-4");
        db.Database.Returns(5);
        server.KeysAsync(
                5,
                Arg.Is<RedisValue>(v => v.ToString() == "tenant:tenant-4:user:*"),
                Arg.Any<int>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<CommandFlags>())
            .Returns(YieldKeys("tenant:tenant-4:user:1", "tenant:tenant-4:user:2"));

        List<string> collected = [];
        await foreach (RedisKey key in sut.ScanKeysAsync("user:*"))
        {
            collected.Add(key.ToString());
        }

        collected.Should().Equal("tenant:tenant-4:user:1", "tenant:tenant-4:user:2");
    }

    private static (RedisTenantCache Sut, IDatabase Db, IServer Server) CreateSut(string tenantId)
    {
        IConnectionMultiplexer connection = Substitute.For<IConnectionMultiplexer>();
        IDatabase db = Substitute.For<IDatabase>();
        IServer server = Substitute.For<IServer>();
        EndPoint endpoint = new IPEndPoint(IPAddress.Loopback, 6379);

        connection.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        connection.GetEndPoints(Arg.Any<bool>()).Returns([endpoint]);
        connection.GetServer(endpoint, Arg.Any<object?>()).Returns(server);

        RedisTenantCache sut = new(connection, tenantId);
        return (sut, db, server);
    }

    private static async IAsyncEnumerable<RedisKey> YieldKeys(params string[] keys)
    {
        foreach (string key in keys)
        {
            await Task.Yield();
            yield return key;
        }
    }
}
