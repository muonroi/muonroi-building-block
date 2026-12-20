namespace Muonroi.Caching.Redis.Tests;

[Collection("NonParallel")]
public class DistributedCacheRuntimeTelemetryTests
{
    [Fact]
    public async Task MultiLevelCacheService_GetOrSet_EmitsActivity_WithTenantTag()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        TenantContext.CurrentTenantId = "tenant-cache";

        try
        {
            List<Activity> stopped = [];
            using ActivityListener listener = new();
            listener.ShouldListenTo = source => source.Name == DistributedCacheRuntimeTelemetry.ActivitySourceName;
            listener.Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded;
            listener.ActivityStopped = activity => stopped.Add(activity);
            ActivitySource.AddActivityListener(listener);

            MultiLevelCacheService service = new(
                new MemoryCache(new MemoryCacheOptions()),
                new InMemoryDistributedCache());

            string? value = await service.GetOrSetAsync("k", () => Task.FromResult<string?>("v"), 1);

            Assert.Equal("v", value);
            Activity? activity = stopped.LastOrDefault(x =>
                string.Equals(x.OperationName, "distributed-cache.get_or_set", StringComparison.Ordinal));

            Assert.NotNull(activity);
            Assert.Equal("get_or_set", activity!.GetTagItem("cache.operation"));
            Assert.Equal("tenant-cache", activity.GetTagItem("tenant.id"));
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }

    [Fact]
    public async Task RedisExtensions_SetAndGet_EmitsActivity()
    {
        List<Activity> stopped = [];
        using ActivityListener listener = new();
        listener.ShouldListenTo = source => source.Name == DistributedCacheRuntimeTelemetry.ActivitySourceName;
        listener.Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded;
        listener.ActivityStopped = activity => stopped.Add(activity);
        ActivitySource.AddActivityListener(listener);

        InMemoryDistributedCache cache = new();
        await cache.SetCacheAsync("activity-key", "value", 1);
        string? value = await cache.GetCacheAsync<string>("activity-key");

        Assert.Equal("value", value);
        Assert.Contains(stopped, activity =>
            string.Equals(activity.OperationName, "distributed-cache.set", StringComparison.Ordinal));
        Assert.Contains(stopped, activity =>
            string.Equals(activity.OperationName, "distributed-cache.get", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RedisExtensions_RemoveAndRefresh_EmitActivity()
    {
        List<Activity> stopped = [];
        using ActivityListener listener = new();
        listener.ShouldListenTo = source => source.Name == DistributedCacheRuntimeTelemetry.ActivitySourceName;
        listener.Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded;
        listener.ActivityStopped = activity => stopped.Add(activity);
        ActivitySource.AddActivityListener(listener);

        InMemoryDistributedCache cache = new();
        await cache.SetCacheAsync("activity-key", "value", 1);
        await RedisExtensions.RefreshAsync(cache, "activity-key");
        await RedisExtensions.RemoveAsync(cache, "activity-key");

        Assert.Contains(stopped, activity =>
            string.Equals(activity.OperationName, "distributed-cache.refresh", StringComparison.Ordinal));
        Assert.Contains(stopped, activity =>
            string.Equals(activity.OperationName, "distributed-cache.remove", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RedisExtensions_GetOrSet_EmitsActivity()
    {
        List<Activity> stopped = [];
        using ActivityListener listener = new();
        listener.ShouldListenTo = source => source.Name == DistributedCacheRuntimeTelemetry.ActivitySourceName;
        listener.Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded;
        listener.ActivityStopped = activity => stopped.Add(activity);
        ActivitySource.AddActivityListener(listener);

        InMemoryDistributedCache cache = new();
        string? value = await cache.GetOrSetAsync("activity-key", () => Task.FromResult<string?>("value"), 1);

        Assert.Equal("value", value);
        Activity? activity = stopped.LastOrDefault(x =>
            string.Equals(x.OperationName, "distributed-cache.get_or_set", StringComparison.Ordinal));
        Assert.NotNull(activity);
        Assert.Equal("get_or_set", activity!.GetTagItem("cache.operation"));
    }

    [Fact]
    public async Task RedisExtensions_NonGenericGet_AndErrorPaths_EmitActivityWithStatusAndTenant()
    {
        string? originalTenant = TenantContext.CurrentTenantId;
        TenantContext.CurrentTenantId = "tenant-telemetry";
        LicenseState licensed = new()
        {
            IsValid = true,
            Tier = LicenseTier.Licensed,
            Features = [FreeTierFeatures.Premium.DistributedCache]
        };

        try
        {
            List<Activity> stopped = [];
            using ActivityListener listener = new();
            listener.ShouldListenTo = source => source.Name == DistributedCacheRuntimeTelemetry.ActivitySourceName;
            listener.Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded;
            listener.ActivityStopped = activity => stopped.Add(activity);
            ActivitySource.AddActivityListener(listener);

            InMemoryDistributedCache okCache = new();
            await okCache.SetCacheAsync("plain-act", "v");
            string? plain = await okCache.GetCacheAsync("plain-act");
            Assert.Equal("\"v\"", plain);

            IDistributedCache failing = Substitute.For<IDistributedCache>();
            failing.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns<Task<byte[]?>>(_ => throw new InvalidOperationException("get-boom"));
            failing.SetAsync(Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<DistributedCacheEntryOptions>(), Arg.Any<CancellationToken>())
                .Returns<Task>(_ => throw new InvalidOperationException("set-boom"));
            failing.RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns<Task>(_ => throw new InvalidOperationException("remove-boom"));
            failing.RefreshAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns<Task>(_ => throw new InvalidOperationException("refresh-boom"));

            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.GetCacheAsync("k", licenseState: licensed));
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.GetCacheAsync<string>("k", licenseState: licensed));
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.SetCacheAsync("k", "v", 1, licenseState: licensed));
            await Assert.ThrowsAsync<InvalidOperationException>(() => RedisExtensions.RemoveAsync(failing, "k", licenseState: licensed));
            await Assert.ThrowsAsync<InvalidOperationException>(() => RedisExtensions.RefreshAsync(failing, "k", licenseState: licensed));
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.GetOrSetAsync("k", () => Task.FromResult<string?>("v"), licenseState: licensed));

            Assert.Contains(stopped, a => a.OperationName == "distributed-cache.get" && a.Status == ActivityStatusCode.Error);
            Assert.Contains(stopped, a => a.OperationName == "distributed-cache.set" && a.Status == ActivityStatusCode.Error);
            Assert.Contains(stopped, a => a.OperationName == "distributed-cache.remove" && a.Status == ActivityStatusCode.Error);
            Assert.Contains(stopped, a => a.OperationName == "distributed-cache.refresh" && a.Status == ActivityStatusCode.Error);
            Assert.Contains(stopped, a => a.OperationName == "distributed-cache.get_or_set" && a.Status == ActivityStatusCode.Error);
        }
        finally
        {
            TenantContext.CurrentTenantId = originalTenant;
        }
    }
}
