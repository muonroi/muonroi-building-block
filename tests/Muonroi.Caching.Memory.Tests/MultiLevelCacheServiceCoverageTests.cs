using System.Collections.Concurrent;
using System.Diagnostics;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Governance.License;
using NSubstitute;

namespace Muonroi.Caching.Memory.Tests;

public class MultiLevelCacheServiceCoverageTests
{
    private static ActivityListener CreateTelemetryListener(ConcurrentBag<Activity> captured)
    {
        ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == DistributedCacheRuntimeTelemetry.ActivitySource.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => captured.Add(activity)
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    #region Constructor & Configuration Branches

    [Fact]
    public async Task Constructor_NullKeyNamespace_And_NonPositiveDefaultExpiration_UseFallbacks()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            RecordingInMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            CacheConfigs configs = new()
            {
                KeyNamespace = null!,
                DefaultAbsoluteExpirationInMinutes = 0,
                EnableStampedeProtection = false
            };

            MultiLevelCacheService service = new(memory, distributed, cacheConfigs: configs);

            string? value = await service.GetOrSetAsync("fallback-key", () => Task.FromResult<string?>("ok"), absoluteExpirationInMinutes: null);

            value.Should().Be("ok");
            memory.TryGetValue("fallback-key", out string? cached).Should().BeTrue();
            cached.Should().Be("ok");
            distributed.LastOptions.Should().NotBeNull();
            distributed.LastOptions!.AbsoluteExpirationRelativeToNow.Should().Be(TimeSpan.FromMinutes(1440));
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task SetAsync_WithTtlJitter_AppliesBoundedRandomizedExpiration()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            RecordingInMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            CacheConfigs configs = new()
            {
                TtlJitterPercent = 25,
                DefaultAbsoluteExpirationInMinutes = 60
            };

            MultiLevelCacheService service = new(memory, distributed, cacheConfigs: configs);

            await service.SetAsync("jitter-key", "val", absoluteExpirationInMinutes: 100);

            distributed.LastOptions.Should().NotBeNull();
            TimeSpan? ttl = distributed.LastOptions!.AbsoluteExpirationRelativeToNow;
            ttl.Should().NotBeNull();
            ttl!.Value.TotalMinutes.Should().BeInRange(75, 125);
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task SetAsync_WithExcessiveTtlJitter_ClampsToFiftyPercentAndMinimumOneMinute()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            RecordingInMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            CacheConfigs configs = new()
            {
                TtlJitterPercent = 90
            };

            MultiLevelCacheService service = new(memory, distributed, cacheConfigs: configs);

            await service.SetAsync("min-jitter-key", "val", absoluteExpirationInMinutes: 1);

            distributed.LastOptions.Should().NotBeNull();
            TimeSpan? ttl = distributed.LastOptions!.AbsoluteExpirationRelativeToNow;
            ttl.Should().NotBeNull();
            ttl!.Value.TotalMinutes.Should().BeGreaterThanOrEqualTo(1);
            ttl.Value.TotalMinutes.Should().BeLessThanOrEqualTo(2);
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    #endregion

    #region GetAsync & TryDeserialize Branches

    [Fact]
    public async Task GetAsync_WhenNotInMemory_ReadsFromDistributedAndPopulatesMemory()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            InMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);

            await distributed.SetAsync("dist-only", Encoding.UTF8.GetBytes("\"hello-dist\""), new DistributedCacheEntryOptions());

            string? result = await service.GetAsync<string>("dist-only");

            result.Should().Be("hello-dist");
            memory.TryGetValue("dist-only", out string? memValue).Should().BeTrue();
            memValue.Should().Be("hello-dist");
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task GetAsync_WhenMissingInBothLayers_ReturnsDefault()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            InMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);

            string? result = await service.GetAsync<string>("missing-key");

            result.Should().BeNull();
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task GetAsync_WhenDistributedHasWhitespacePayload_ReturnsDefault()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            InMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);

            await distributed.SetAsync("ws-key", Encoding.UTF8.GetBytes("   \t\r\n "), new DistributedCacheEntryOptions());

            string? result = await service.GetAsync<string>("ws-key");

            result.Should().BeNull();
            memory.TryGetValue("ws-key", out _).Should().BeFalse();
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task GetAsync_WhenDistributedHasJsonNullPayload_ReturnsDefault()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            InMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);

            await distributed.SetAsync("json-null-key", Encoding.UTF8.GetBytes("null"), new DistributedCacheEntryOptions());

            string? result = await service.GetAsync<string>("json-null-key");

            result.Should().BeNull();
            memory.TryGetValue("json-null-key", out _).Should().BeFalse();
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task GetAsync_WhenDistributedHasEmptyByteArray_ReturnsDefault()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            InMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);

            await distributed.SetAsync("empty-bytes", [], new DistributedCacheEntryOptions());

            string? result = await service.GetAsync<string>("empty-bytes");

            result.Should().BeNull();
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    #endregion

    #region RemoveAsync

    [Fact]
    public async Task RemoveAsync_RemovesValueFromMemoryAndDistributedCaches()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = "tenant-rm";
            InMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);

            await service.SetAsync("rm-key", "to-delete", 5);
            memory.TryGetValue("tenant-rm:rm-key", out _).Should().BeTrue();
            distributed.Get("tenant-rm:rm-key").Should().NotBeNull();

            await service.RemoveAsync("rm-key");

            memory.TryGetValue("tenant-rm:rm-key", out _).Should().BeFalse();
            distributed.Get("tenant-rm:rm-key").Should().BeNull();
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task RemoveAsync_NoTenant_RemovesUnprefixedKey()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            InMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);

            await service.SetAsync("plain-rm", "value", 5);
            await service.RemoveAsync("plain-rm");

            memory.TryGetValue("plain-rm", out _).Should().BeFalse();
            distributed.Get("plain-rm").Should().BeNull();
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    #endregion

    #region GetOrSetAsync Double-Check Locking Branches

    [Fact]
    public async Task GetOrSetAsync_SecondMemoryCheckInsideLock_ReturnsMemoryValueWithoutCallingFactory()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            InMemoryDistributedCache distributed = new();
            using MemoryCache innerMemory = new(new MemoryCacheOptions());
            int tryGetCalls = 0;
            SequenceMemoryCache memory = new(innerMemory, (object key, out object? value) =>
            {
                tryGetCalls++;
                if (tryGetCalls == 2)
                {
                    value = "from-second-memory-check";
                    return true;
                }

                value = null;
                return false;
            });

            MultiLevelCacheService service = new(memory, distributed);
            int factoryCalls = 0;

            string? result = await service.GetOrSetAsync("dbl-mem", () =>
            {
                factoryCalls++;
                return Task.FromResult<string?>("from-factory");
            }, 5);

            result.Should().Be("from-second-memory-check");
            factoryCalls.Should().Be(0);
            tryGetCalls.Should().Be(2);
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task GetOrSetAsync_SecondDistributedCheckInsideLock_ReturnsDistributedValueAndPopulatesMemory()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            int getAsyncCalls = 0;
            SequenceInMemoryDistributedCache distributed = new(_ =>
            {
                getAsyncCalls++;
                return getAsyncCalls == 2
                    ? Encoding.UTF8.GetBytes("\"from-second-dist-check\"")
                    : null;
            });

            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);
            int factoryCalls = 0;

            string? result = await service.GetOrSetAsync("dbl-dist", () =>
            {
                factoryCalls++;
                return Task.FromResult<string?>("from-factory");
            }, 5);

            result.Should().Be("from-second-dist-check");
            factoryCalls.Should().Be(0);
            getAsyncCalls.Should().Be(2);
            memory.TryGetValue("dbl-dist", out string? memValue).Should().BeTrue();
            memValue.Should().Be("from-second-dist-check");
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    #endregion

    #region Error Paths (Without ActivityListener)

    [Fact]
    public async Task GetOrSetAsync_WhenFactoryThrows_WithoutListener_Rethrows()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            InMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);

            Func<Task> act = () => service.GetOrSetAsync<string>("err-getorset", () => throw new InvalidOperationException("factory-fail"));

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("factory-fail");
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task SetAsync_WhenDistributedThrows_WithoutListener_Rethrows()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            ThrowingInMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);

            Func<Task> act = () => service.SetAsync("err-set", "val");

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("set-failed");
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task GetAsync_WhenDistributedThrows_WithoutListener_Rethrows()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            ThrowingInMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);

            Func<Task> act = () => service.GetAsync<string>("err-get");

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("get-failed");
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task RemoveAsync_WhenDistributedThrows_WithoutListener_Rethrows()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            ThrowingInMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);

            Func<Task> act = () => service.RemoveAsync("err-remove");

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("remove-failed");
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    #endregion

    #region Activity Telemetry & Error Paths (With ActivityListener)

    [Fact]
    public async Task AllOperations_WithActivityListener_AndTenant_RecordTagsAndKeyHash()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        ConcurrentBag<Activity> activities = [];
        using ActivityListener listener = CreateTelemetryListener(activities);
        try
        {
            TenantContext.CurrentTenantId = "tenant-otel";
            InMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);

            await service.SetAsync("otel-key", "v1", 5);
            string? got = await service.GetAsync<string>("otel-key");
            string? gotOrSet = await service.GetOrSetAsync("otel-key-2", () => Task.FromResult<string?>("v2"), 5);
            await service.RemoveAsync("otel-key");

            got.Should().Be("v1");
            gotOrSet.Should().Be("v2");
            activities.Should().HaveCountGreaterThanOrEqualTo(4);
            activities.Should().Contain(a => a.OperationName == "distributed-cache.set" && Equals(a.GetTagItem("tenant.id"), "tenant-otel"));
            activities.Should().Contain(a => a.OperationName == "distributed-cache.get" && ((a.GetTagItem("cache.key_hash") as string) ?? string.Empty).Length == 16);
            activities.Should().Contain(a => a.OperationName == "distributed-cache.get_or_set");
            activities.Should().Contain(a => a.OperationName == "distributed-cache.remove");
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task AllOperations_WithActivityListener_AndNoTenant_RecordEmptyTenantTag()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        ConcurrentBag<Activity> activities = [];
        using ActivityListener listener = CreateTelemetryListener(activities);
        try
        {
            TenantContext.CurrentTenantId = null;
            InMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);

            await service.SetAsync("otel-notenant", "v1", 5);
            _ = await service.GetAsync<string>("otel-notenant");
            _ = await service.GetOrSetAsync("otel-notenant-2", () => Task.FromResult<string?>("v2"), 5);
            await service.RemoveAsync("otel-notenant");

            activities.Should().Contain(a => a.OperationName == "distributed-cache.set" && Equals(a.GetTagItem("tenant.id"), string.Empty));
            activities.Should().Contain(a => a.OperationName == "distributed-cache.get" && Equals(a.GetTagItem("tenant.id"), string.Empty));
            activities.Should().Contain(a => a.OperationName == "distributed-cache.get_or_set" && Equals(a.GetTagItem("tenant.id"), string.Empty));
            activities.Should().Contain(a => a.OperationName == "distributed-cache.remove" && Equals(a.GetTagItem("tenant.id"), string.Empty));
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task AllOperations_WithActivityListener_OnException_SetErrorActivityStatus()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        ConcurrentBag<Activity> activities = [];
        using ActivityListener listener = CreateTelemetryListener(activities);
        try
        {
            TenantContext.CurrentTenantId = null;
            ThrowingInMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed);

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetOrSetAsync<string>("e1", () => Task.FromResult<string?>("x")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetAsync("e2", "x"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetAsync<string>("e3"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveAsync("e4"));

            activities.Where(a => a.Status == ActivityStatusCode.Error).Should().HaveCountGreaterThanOrEqualTo(4);
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    #endregion

    #region ExecutionContextAccessor Tenant Resolution

    [Fact]
    public async Task ResolveTenantId_PrefersExecutionContextAccessorTenantOverAmbientTenant()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = "ambient-tenant";
            ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
            ISystemExecutionContext ctx = Substitute.For<ISystemExecutionContext>();
            ctx.TenantId.Returns("ctx-tenant");
            accessor.Get().Returns(ctx);

            InMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed, executionContextAccessor: accessor);

            await service.SetAsync("ctx-key", "val", 5);

            memory.TryGetValue("ctx-tenant:ctx-key", out string? cached).Should().BeTrue();
            cached.Should().Be("val");
            memory.TryGetValue("ambient-tenant:ctx-key", out _).Should().BeFalse();
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task ResolveTenantId_FallsBackToAmbientTenantWhenExecutionContextTenantIsBlank()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = "ambient-fallback";
            ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
            ISystemExecutionContext ctx = Substitute.For<ISystemExecutionContext>();
            ctx.TenantId.Returns("   ");
            accessor.Get().Returns(ctx);

            InMemoryDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed, executionContextAccessor: accessor);

            await service.SetAsync("fb-key", "val", 5);

            memory.TryGetValue("ambient-fallback:fb-key", out string? cached).Should().BeTrue();
            cached.Should().Be("val");
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    #endregion

    #region External Distributed Cache License Enforcement

    [Fact]
    public async Task ExternalDistributedCache_FreeLicenseWithoutScopeFactory_ThrowsMInternalException()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            FakeRedisDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            MultiLevelCacheService service = new(memory, distributed, licenseState: LicenseState.CreateFree());

            Func<Task> actGetOrSet = () => service.GetOrSetAsync("k", () => Task.FromResult<string?>("v"));
            Func<Task> actSet = () => service.SetAsync("k", "v");
            Func<Task> actGet = () => service.GetAsync<string>("k");
            Func<Task> actRemove = () => service.RemoveAsync("k");

            await actGetOrSet.Should().ThrowAsync<MInternalException>().WithMessage("*distributed-cache*");
            await actSet.Should().ThrowAsync<MInternalException>().WithMessage("*distributed-cache*");
            await actGet.Should().ThrowAsync<MInternalException>().WithMessage("*distributed-cache*");
            await actRemove.Should().ThrowAsync<MInternalException>().WithMessage("*distributed-cache*");
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task ExternalDistributedCache_EnterpriseLicenseWithoutScopeFactory_Succeeds()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            FakeRedisDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());
            LicenseState licensed = new()
            {
                IsValid = true,
                Tier = LicenseTier.Enterprise
            };
            MultiLevelCacheService service = new(memory, distributed, licenseState: licensed);

            await service.SetAsync("lic-key", "allowed", 5);
            string? value = await service.GetAsync<string>("lic-key");

            value.Should().Be("allowed");
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task ExternalDistributedCache_WithScopeFactoryAndLicenseGuard_DelegatesToLicenseGuard()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            FakeRedisDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());

            ILicenseGuard licenseGuard = Substitute.For<ILicenseGuard>();
            ServiceCollection services = new();
            services.AddSingleton(licenseGuard);
            using ServiceProvider provider = services.BuildServiceProvider();
            IServiceScopeFactory scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

            MultiLevelCacheService service = new(
                memory,
                distributed,
                licenseState: LicenseState.CreateFree(),
                scopeFactory: scopeFactory);

            await service.SetAsync("guard-key", "guarded", 5);

            licenseGuard.Received(1).EnsureFeature(FreeTierFeatures.Premium.DistributedCache);
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task ExternalDistributedCache_WithScopeFactoryWithoutLicenseGuard_FallsBackToLicenseState()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            FakeRedisDistributedCache distributed = new();
            using MemoryCache memory = new(new MemoryCacheOptions());

            ServiceCollection services = new();
            using ServiceProvider provider = services.BuildServiceProvider();
            IServiceScopeFactory scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

            MultiLevelCacheService freeService = new(
                memory,
                distributed,
                licenseState: LicenseState.CreateFree(),
                scopeFactory: scopeFactory);

            Func<Task> act = () => freeService.SetAsync("no-guard-key", "blocked", 5);
            await act.Should().ThrowAsync<MInternalException>().WithMessage("*distributed-cache*");

            LicenseState licensed = new()
            {
                IsValid = true,
                Tier = LicenseTier.Licensed,
                Features = [FreeTierFeatures.Premium.DistributedCache]
            };
            MultiLevelCacheService licensedService = new(
                memory,
                distributed,
                licenseState: licensed,
                scopeFactory: scopeFactory);

            await licensedService.SetAsync("no-guard-key", "ok", 5);
            (await licensedService.GetAsync<string>("no-guard-key")).Should().Be("ok");
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    #endregion

    #region Test Doubles

    private sealed class RecordingInMemoryDistributedCache : IDistributedCache
    {
        private readonly Dictionary<string, byte[]> _store = [];
        public DistributedCacheEntryOptions? LastOptions { get; private set; }

        public byte[]? Get(string key) => _store.TryGetValue(key, out byte[]? value) ? value : null;
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));
        public void Refresh(string key) { }
        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;
        public void Remove(string key) => _store.Remove(key);
        public Task RemoveAsync(string key, CancellationToken token = default)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
        {
            LastOptions = options;
            _store[key] = value;
        }
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            Set(key, value, options);
            return Task.CompletedTask;
        }
    }

    private sealed class SequenceInMemoryDistributedCache(Func<string, byte[]?> onGet) : IDistributedCache
    {
        private readonly Dictionary<string, byte[]> _store = [];

        public byte[]? Get(string key) => onGet(key);
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(onGet(key));
        public void Refresh(string key) { }
        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;
        public void Remove(string key) => _store.Remove(key);
        public Task RemoveAsync(string key, CancellationToken token = default)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => _store[key] = value;
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            _store[key] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingInMemoryDistributedCache : IDistributedCache
    {
        public byte[]? Get(string key) => throw new InvalidOperationException("get-failed");
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => throw new InvalidOperationException("get-failed");
        public void Refresh(string key) => throw new InvalidOperationException("refresh-failed");
        public Task RefreshAsync(string key, CancellationToken token = default) => throw new InvalidOperationException("refresh-failed");
        public void Remove(string key) => throw new InvalidOperationException("remove-failed");
        public Task RemoveAsync(string key, CancellationToken token = default) => throw new InvalidOperationException("remove-failed");
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => throw new InvalidOperationException("set-failed");
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) => throw new InvalidOperationException("set-failed");
    }

    private sealed class FakeRedisDistributedCache : IDistributedCache
    {
        private readonly Dictionary<string, byte[]> _store = [];

        public byte[]? Get(string key) => _store.TryGetValue(key, out byte[]? value) ? value : null;
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));
        public void Refresh(string key) { }
        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;
        public void Remove(string key) => _store.Remove(key);
        public Task RemoveAsync(string key, CancellationToken token = default)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => _store[key] = value;
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            _store[key] = value;
            return Task.CompletedTask;
        }
    }

    private delegate bool TryGetHandler(object key, out object? value);

    private sealed class SequenceMemoryCache(IMemoryCache inner, TryGetHandler tryGet) : IMemoryCache
    {
        public ICacheEntry CreateEntry(object key) => inner.CreateEntry(key);
        public void Dispose() => inner.Dispose();
        public void Remove(object key) => inner.Remove(key);
        public bool TryGetValue(object key, out object? value) => tryGet(key, out value);
    }

    #endregion
}
