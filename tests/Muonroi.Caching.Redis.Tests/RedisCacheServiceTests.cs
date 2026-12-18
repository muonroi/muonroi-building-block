using Muonroi.Logging.Abstractions;
using Muonroi.Tenancy.Abstractions;

namespace Muonroi.Caching.Redis.Tests;

[Collection("NonParallel")]
public sealed class RedisCacheServiceTests
{
    [Fact]
    public async Task GetAsync_WhenMiss_ReturnsDefault_AndChecksLicense()
    {
        Fixture fx = new(tenantId: null);
        fx.DistributedCache.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<byte[]?>(null));

        string? result = await fx.Sut.GetAsync<string>("missing-key");

        result.Should().BeNull();
        fx.LicenseGuard.Received(1).EnsureFeature("distributed-cache");
    }

    [Fact]
    public async Task GetAsync_WhenHit_WithActivityListener_DeserializesAndEmitsTags()
    {
        using ActivityCapture capture = new();
        Fixture fx = new(tenantId: "tenant-1");
        string expectedKey = DistributedCacheKeyBuilder.Build("user-1", null, "tenant-1");
        byte[] bytes = Encoding.UTF8.GetBytes("\"alice\"");

        fx.DistributedCache.GetAsync(expectedKey, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<byte[]?>(bytes));
        fx.Json.Deserialize<string>("\"alice\"").Returns("alice");

        string? result = await fx.Sut.GetAsync<string>("user-1");

        result.Should().Be("alice");
        Activity? activity = capture.Last("distributed-cache.get");
        activity.Should().NotBeNull();
        activity!.GetTagItem("cache.operation").Should().Be("get");
        activity.GetTagItem("tenant.id").Should().Be("tenant-1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAsync_WhenBackendThrows_LogsErrorAndRethrows(bool listenActivity)
    {
        using ActivityCapture? capture = listenActivity ? new ActivityCapture() : null;
        Fixture fx = new(tenantId: listenActivity ? null : "tenant-err");
        InvalidOperationException boom = new("redis-get-fail");

        fx.DistributedCache.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<byte[]?>>(_ => throw boom);

        Func<Task> act = async () => _ = await fx.Sut.GetAsync<string>("k");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("redis-get-fail");
        fx.Logger.Received(1).Error(boom, "Failed to get cache for key {Key}", Arg.Any<object?[]>());
        if (listenActivity)
        {
            capture!.Last("distributed-cache.get")!.Status.Should().Be(ActivityStatusCode.Error);
        }
    }

    [Fact]
    public async Task SetAsync_WithDefaultOptions_SerializesAndSetsAbsoluteExpiration()
    {
        Fixture fx = new(tenantId: "tenant-a");
        fx.Json.Serialize("hello").Returns("\"hello\"");
        DistributedCacheEntryOptions? capturedOptions = null;
        string? capturedKey = null;

        fx.DistributedCache
            .When(x => x.SetAsync(Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<DistributedCacheEntryOptions>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                capturedKey = ci.ArgAt<string>(0);
                capturedOptions = ci.ArgAt<DistributedCacheEntryOptions>(2);
            });

        await fx.Sut.SetAsync("greeting", "hello");

        capturedKey.Should().Be(DistributedCacheKeyBuilder.Build("greeting", null, "tenant-a"));
        capturedOptions.Should().NotBeNull();
        capturedOptions!.AbsoluteExpirationRelativeToNow.Should().Be(TimeSpan.FromMinutes(1440));
        capturedOptions.SlidingExpiration.Should().BeNull();
    }

    [Fact]
    public async Task SetAsync_WithCustomOptions_AppliesSlidingOnlyAndUnscopedNamespace()
    {
        using ActivityCapture capture = new();
        Fixture fx = new(tenantId: "tenant-a");
        fx.Json.Serialize(42).Returns("42");
        DistributedCacheEntryOptions? capturedOptions = null;
        string? capturedKey = null;

        fx.DistributedCache
            .When(x => x.SetAsync(Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<DistributedCacheEntryOptions>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                capturedKey = ci.ArgAt<string>(0);
                capturedOptions = ci.ArgAt<DistributedCacheEntryOptions>(2);
            });

        CacheEntryOptions options = new()
        {
            AbsoluteExpirationRelativeToNow = null,
            SlidingExpiration = TimeSpan.FromMinutes(10),
            KeyNamespace = "global-ns",
            TenantScoped = false
        };

        await fx.Sut.SetAsync("counter", 42, options);

        capturedKey.Should().Be(DistributedCacheKeyBuilder.Build("counter", "global-ns", null));
        capturedOptions!.AbsoluteExpirationRelativeToNow.Should().BeNull();
        capturedOptions.SlidingExpiration.Should().Be(TimeSpan.FromMinutes(10));
        capture.Last("distributed-cache.set").Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetAsync_WhenBackendThrows_LogsErrorAndRethrows(bool listenActivity)
    {
        using ActivityCapture? capture = listenActivity ? new ActivityCapture() : null;
        Fixture fx = new(tenantId: "tenant-a");
        fx.Json.Serialize("v").Returns("\"v\"");
        InvalidOperationException boom = new("redis-set-fail");

        fx.DistributedCache.SetAsync(Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<DistributedCacheEntryOptions>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw boom);

        Func<Task> act = async () => await fx.Sut.SetAsync("k", "v");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("redis-set-fail");
        fx.Logger.Received(1).Error(boom, "Failed to set cache for key {Key}", Arg.Any<object?[]>());
        if (listenActivity)
        {
            capture!.Last("distributed-cache.set")!.Status.Should().Be(ActivityStatusCode.Error);
        }
    }

    [Fact]
    public async Task RemoveAsync_CallsDistributedCacheRemove()
    {
        using ActivityCapture capture = new();
        Fixture fx = new(tenantId: "tenant-r");
        string expectedKey = DistributedCacheKeyBuilder.Build("item-1", null, "tenant-r");

        await fx.Sut.RemoveAsync("item-1");

        await fx.DistributedCache.Received(1).RemoveAsync(expectedKey, Arg.Any<CancellationToken>());
        capture.Last("distributed-cache.remove").Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoveAsync_WhenBackendThrows_SetsActivityErrorAndRethrows(bool listenActivity)
    {
        using ActivityCapture? capture = listenActivity ? new ActivityCapture() : null;
        Fixture fx = new(tenantId: "tenant-r");
        fx.DistributedCache.RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("redis-remove-fail"));

        Func<Task> act = async () => await fx.Sut.RemoveAsync("k");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("redis-remove-fail");
        if (listenActivity)
        {
            capture!.Last("distributed-cache.remove")!.Status.Should().Be(ActivityStatusCode.Error);
        }
    }

    [Fact]
    public async Task RefreshAsync_CallsDistributedCacheRefresh()
    {
        using ActivityCapture capture = new();
        Fixture fx = new(tenantId: "tenant-f");
        string expectedKey = DistributedCacheKeyBuilder.Build("item-2", null, "tenant-f");

        await fx.Sut.RefreshAsync("item-2");

        await fx.DistributedCache.Received(1).RefreshAsync(expectedKey, Arg.Any<CancellationToken>());
        capture.Last("distributed-cache.refresh").Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshAsync_WhenBackendThrows_SetsActivityErrorAndRethrows(bool listenActivity)
    {
        using ActivityCapture? capture = listenActivity ? new ActivityCapture() : null;
        Fixture fx = new(tenantId: "tenant-f");
        fx.DistributedCache.RefreshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("redis-refresh-fail"));

        Func<Task> act = async () => await fx.Sut.RefreshAsync("k");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("redis-refresh-fail");
        if (listenActivity)
        {
            capture!.Last("distributed-cache.refresh")!.Status.Should().Be(ActivityStatusCode.Error);
        }
    }

    [Fact]
    public async Task GetOrSetAsync_WhenCachedValueExists_ReturnsCachedWithoutInvokingFactory()
    {
        using ActivityCapture capture = new();
        Fixture fx = new(tenantId: "tenant-g");
        string expectedKey = DistributedCacheKeyBuilder.Build("k1", null, "tenant-g");
        fx.DistributedCache.GetAsync(expectedKey, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<byte[]?>(Encoding.UTF8.GetBytes("\"cached\"")));
        fx.Json.Deserialize<string>("\"cached\"").Returns("cached");
        int factoryCalls = 0;

        string? result = await fx.Sut.GetOrSetAsync("k1", () =>
        {
            factoryCalls++;
            return Task.FromResult<string?>("fresh");
        });

        result.Should().Be("cached");
        factoryCalls.Should().Be(0);
        capture.Last("distributed-cache.get_or_set").Should().NotBeNull();
    }

    [Fact]
    public async Task GetOrSetAsync_WhenCachedBytesEmptyOrDeserializedNull_InvokesFactoryAndCachesResult()
    {
        Fixture fx = new(tenantId: "tenant-g");
        fx.DistributedCache.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<byte[]?>(Array.Empty<byte>()),
                Task.FromResult<byte[]?>(Encoding.UTF8.GetBytes("null")));
        fx.Json.Deserialize<string>("null").Returns((string?)null);
        fx.Json.Serialize("computed-1").Returns("\"computed-1\"");
        fx.Json.Serialize("computed-2").Returns("\"computed-2\"");

        string? r1 = await fx.Sut.GetOrSetAsync("k-empty", () => Task.FromResult<string?>("computed-1"));
        string? r2 = await fx.Sut.GetOrSetAsync("k-null-json", () => Task.FromResult<string?>("computed-2"),
            new CacheEntryOptions { KeyNamespace = "ns", TenantScoped = false });

        r1.Should().Be("computed-1");
        r2.Should().Be("computed-2");
        await fx.DistributedCache.Received(2).SetAsync(
            Arg.Any<string>(),
            Arg.Any<byte[]>(),
            Arg.Any<DistributedCacheEntryOptions>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetOrSetAsync_WhenFactoryReturnsNull_ReturnsNullWithoutCaching()
    {
        Fixture fx = new(tenantId: "tenant-g");
        fx.DistributedCache.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<byte[]?>(null));

        string? result = await fx.Sut.GetOrSetAsync("k-null", () => Task.FromResult<string?>(null));

        result.Should().BeNull();
        await fx.DistributedCache.DidNotReceive().SetAsync(
            Arg.Any<string>(),
            Arg.Any<byte[]>(),
            Arg.Any<DistributedCacheEntryOptions>(),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetOrSetAsync_WhenFactoryThrows_SetsActivityErrorAndRethrows(bool listenActivity)
    {
        using ActivityCapture? capture = listenActivity ? new ActivityCapture() : null;
        Fixture fx = new(tenantId: "tenant-g");
        fx.DistributedCache.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<byte[]?>(null));

        Func<Task> act = async () => _ = await fx.Sut.GetOrSetAsync<string>(
            "k-err",
            () => throw new InvalidOperationException("factory-fail"));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("factory-fail");
        if (listenActivity)
        {
            capture!.Last("distributed-cache.get_or_set")!.Status.Should().Be(ActivityStatusCode.Error);
        }
    }

    [Fact]
    public async Task EnsureLicensed_WhenGuardThrows_BlocksOperation()
    {
        Fixture fx = new(tenantId: "tenant-x");
        fx.LicenseGuard.When(x => x.EnsureFeature("distributed-cache"))
            .Do(_ => throw new InvalidOperationException("license-denied"));

        Func<Task> act = async () => _ = await fx.Sut.GetAsync<string>("k");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("license-denied");
        await fx.DistributedCache.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private sealed class Fixture
    {
        public Fixture(string? tenantId)
        {
            DistributedCache = Substitute.For<IDistributedCache>();
            Json = Substitute.For<IMJsonSerializeService>();
            TenantContext = Substitute.For<ITenantContext>();
            TenantContext.TenantId.Returns(tenantId);
            LicenseGuard = Substitute.For<ILicenseGuard>();
            Logger = Substitute.For<IMLog<RedisCacheService>>();
            Sut = new RedisCacheService(DistributedCache, Json, TenantContext, LicenseGuard, Logger);
        }

        public IDistributedCache DistributedCache { get; }
        public IMJsonSerializeService Json { get; }
        public ITenantContext TenantContext { get; }
        public ILicenseGuard LicenseGuard { get; }
        public IMLog<RedisCacheService> Logger { get; }
        public RedisCacheService Sut { get; }
    }

    private sealed class ActivityCapture : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly List<Activity> _stopped = [];

        public ActivityCapture()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == DistributedCacheRuntimeTelemetry.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => _stopped.Add(activity)
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public Activity? Last(string operationName)
            => _stopped.LastOrDefault(x => string.Equals(x.OperationName, operationName, StringComparison.Ordinal));

        public void Dispose() => _listener.Dispose();
    }
}
