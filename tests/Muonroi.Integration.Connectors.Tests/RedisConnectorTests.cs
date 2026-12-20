using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Integration.Connectors.Redis;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using StackExchange.Redis;

namespace Muonroi.Integration.Connectors.Tests;

public class RedisConnectorTests
{
    private static ConnectorContext CreateContext(string configJson)
    {
        return new ConnectorContext
        {
            Config = JsonDocument.Parse(configJson),
            InputFacts = new FactBag(),
            Credentials = new Dictionary<string, string>(),
            TenantId = "t1",
            CorrelationId = "c1"
        };
    }

    [Fact]
    public void Metadata_And_ConfigSchema_ArePopulated()
    {
        RedisConnector connector = new();

        ConnectorMetadata meta = connector.Metadata;
        meta.Type.Should().Be("redis");
        meta.DisplayName.Should().Be("Redis");
        meta.Category.Should().Be("Database");
        meta.IconSvg.Should().NotBeNullOrWhiteSpace();
        meta.Description.Should().NotBeNullOrWhiteSpace();
        meta.RequiresCredentials.Should().BeFalse();

        JsonElement schema = connector.GetConfigSchema();
        schema.GetProperty("type").GetString().Should().Be("object");
        schema.GetProperty("properties").TryGetProperty("operation", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("key", out _).Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_WhenMultiplexerIsNull_ReturnsFail()
    {
        RedisConnector connector = new(null);

        ConnectorResult result = await connector.ExecuteAsync(
            CreateContext("""{"operation":"GET","key":"k1"}"""),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("Redis IConnectionMultiplexer not available.");
    }

    [Fact]
    public async Task ExecuteAsync_NullOperationOrKey_ThrowsMArgumentException()
    {
        IConnectionMultiplexer mux = Substitute.For<IConnectionMultiplexer>();
        RedisConnector connector = new(mux);

        Func<Task> nullOp = () => connector.ExecuteAsync(
            CreateContext("""{"operation":null,"key":"k1"}"""),
            CancellationToken.None);
        await nullOp.Should().ThrowAsync<MArgumentException>();

        Func<Task> nullKey = () => connector.ExecuteAsync(
            CreateContext("""{"operation":"GET","key":null}"""),
            CancellationToken.None);
        await nullKey.Should().ThrowAsync<MArgumentException>();
    }

    [Fact]
    public async Task ExecuteAsync_Get_WhenKeyExists_ReturnsValueAndTrue()
    {
        IConnectionMultiplexer mux = Substitute.For<IConnectionMultiplexer>();
        IDatabase db = Substitute.For<IDatabase>();
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        db.StringGetAsync((RedisKey)"my-key", Arg.Any<CommandFlags>())
            .Returns(Task.FromResult((RedisValue)"my-value"));

        RedisConnector connector = new(mux);

        ConnectorResult result = await connector.ExecuteAsync(
            CreateContext("""{"operation":"get","key":"my-key"}"""),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.OutputFacts["redisValue"].Should().Be("my-value");
        result.OutputFacts["redisExists"].Should().Be(true);
    }

    [Fact]
    public async Task ExecuteAsync_Get_WhenKeyMissing_ReturnsNullAndFalse()
    {
        IConnectionMultiplexer mux = Substitute.For<IConnectionMultiplexer>();
        IDatabase db = Substitute.For<IDatabase>();
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        db.StringGetAsync((RedisKey)"missing", Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(RedisValue.Null));

        RedisConnector connector = new(mux);

        ConnectorResult result = await connector.ExecuteAsync(
            CreateContext("""{"operation":"GET","key":"missing"}"""),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.OutputFacts["redisValue"].Should().BeNull();
        result.OutputFacts["redisExists"].Should().Be(false);
    }

    [Fact]
    public async Task ExecuteAsync_Set_WithoutTtl_AndWithNullValue_CallsStringSetAsync()
    {
        IConnectionMultiplexer mux = Substitute.For<IConnectionMultiplexer>();
        IDatabase db = Substitute.For<IDatabase>();
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        db.StringSetAsync(
                Arg.Any<RedisKey>(),
                Arg.Any<RedisValue>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<bool>(),
                Arg.Any<When>(),
                Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(true));

        RedisConnector connector = new(mux);

        ConnectorResult r1 = await connector.ExecuteAsync(
            CreateContext("""{"operation":"SET","key":"k1","value":"v1"}"""),
            CancellationToken.None);
        r1.Success.Should().BeTrue();
        r1.OutputFacts["redisSet"].Should().Be(true);

        ConnectorResult r2 = await connector.ExecuteAsync(
            CreateContext("""{"operation":"SET","key":"k2","value":null}"""),
            CancellationToken.None);
        r2.Success.Should().BeTrue();
        r2.OutputFacts["redisSet"].Should().Be(true);
    }

    [Fact]
    public async Task ExecuteAsync_Set_WithTtl_PassesExpiration()
    {
        IConnectionMultiplexer mux = Substitute.For<IConnectionMultiplexer>();
        IDatabase db = Substitute.For<IDatabase>();
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        db.StringSetAsync(
                (RedisKey)"k-ttl",
                (RedisValue)"v-ttl",
                TimeSpan.FromSeconds(120),
                Arg.Any<bool>(),
                Arg.Any<When>(),
                Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(true));

        RedisConnector connector = new(mux);

        ConnectorResult result = await connector.ExecuteAsync(
            CreateContext("""{"operation":"SET","key":"k-ttl","value":"v-ttl","ttlSeconds":120}"""),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.OutputFacts["redisSet"].Should().Be(true);
    }

    [Theory]
    [InlineData("PUB", "\"hello\"")]
    [InlineData("PUBLISH", "null")]
    public async Task ExecuteAsync_Publish_PublishesMessageAndReturnsSubscriberCount(string op, string messageJson)
    {
        IConnectionMultiplexer mux = Substitute.For<IConnectionMultiplexer>();
        IDatabase db = Substitute.For<IDatabase>();
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        db.PublishAsync(Arg.Any<RedisChannel>(), Arg.Any<RedisValue>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(4L));

        RedisConnector connector = new(mux);

        ConnectorResult result = await connector.ExecuteAsync(
            CreateContext($$"""{"operation":"{{op}}","key":"events","message":{{messageJson}}}"""),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.OutputFacts["redisPublished"].Should().Be(true);
        result.OutputFacts["redisSubscribers"].Should().Be(4L);
    }

    [Fact]
    public async Task ExecuteAsync_UnsupportedOperation_ReturnsFail()
    {
        IConnectionMultiplexer mux = Substitute.For<IConnectionMultiplexer>();
        IDatabase db = Substitute.For<IDatabase>();
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);

        RedisConnector connector = new(mux);

        ConnectorResult result = await connector.ExecuteAsync(
            CreateContext("""{"operation":"DEL","key":"k1"}"""),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("Unsupported Redis operation: DEL");
    }

    [Fact]
    public async Task ExecuteAsync_WhenDatabaseThrows_ReturnsFailWithErrorMessage()
    {
        IConnectionMultiplexer mux = Substitute.For<IConnectionMultiplexer>();
        IDatabase db = Substitute.For<IDatabase>();
        mux.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        db.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .ThrowsAsync(new InvalidOperationException("redis timeout"));

        RedisConnector connector = new(mux);

        ConnectorResult result = await connector.ExecuteAsync(
            CreateContext("""{"operation":"GET","key":"k1"}"""),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Redis error: redis timeout");
    }

    [Fact]
    public async Task TestConnectionAsync_CoversNullSuccessAndFailure()
    {
        RedisConnector nullConnector = new(null);
        (await nullConnector.TestConnectionAsync(CreateContext("{}"), CancellationToken.None)).Should().BeFalse();

        IConnectionMultiplexer okMux = Substitute.For<IConnectionMultiplexer>();
        IDatabase okDb = Substitute.For<IDatabase>();
        okMux.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(okDb);
        okDb.PingAsync(Arg.Any<CommandFlags>()).Returns(Task.FromResult(TimeSpan.FromMilliseconds(2)));

        RedisConnector okConnector = new(okMux);
        (await okConnector.TestConnectionAsync(CreateContext("{}"), CancellationToken.None)).Should().BeTrue();

        IConnectionMultiplexer failMux = Substitute.For<IConnectionMultiplexer>();
        IDatabase failDb = Substitute.For<IDatabase>();
        failMux.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(failDb);
        failDb.PingAsync(Arg.Any<CommandFlags>()).ThrowsAsync(new InvalidOperationException("down"));

        RedisConnector failConnector = new(failMux);
        (await failConnector.TestConnectionAsync(CreateContext("{}"), CancellationToken.None)).Should().BeFalse();
    }
}
