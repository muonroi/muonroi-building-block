namespace Muonroi.Tenancy.Core.Tests;

public class TenantQuotaTrackerTests
{
    private sealed class TrackerFixture
    {
        public IDistributedCache Cache { get; }
        public ITenantQuotaStore QuotaStore { get; }
        public IMLog<TenantQuotaTracker> Logger { get; }
        public IMDateTimeService DateTimeService { get; }
        public TenantQuotaTracker Tracker { get; }

        public TrackerFixture()
        {
            Cache = Substitute.For<IDistributedCache>();
            QuotaStore = Substitute.For<ITenantQuotaStore>();
            Logger = Substitute.For<IMLog<TenantQuotaTracker>>();
            DateTimeService = Substitute.For<IMDateTimeService>();
            DateTimeService.UtcNow().Returns(new DateTime(2026, 3, 21, 12, 0, 0, DateTimeKind.Utc));

            Tracker = new TenantQuotaTracker(Cache, QuotaStore, Logger, DateTimeService);
        }

        public void SetupQuota(string tenantId, TenantQuota quota)
        {
            QuotaStore.GetQuotaAsync(tenantId, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<TenantQuota?>(quota));
        }

        public void SetupCacheValue(string tenantId, QuotaType type, string value)
        {
            // Build key matching the tracker's internal format
            string periodKey = type switch
            {
                QuotaType.RuleEvaluationsPerSecond => "20260321120000",
                QuotaType.ApiRequestsPerMinute => "202603211200",
                QuotaType.WorkflowExecutionsPerHour => "2026032112",
                _ => "20260321"
            };
            string key = $"quota:{tenantId}:{type}:{periodKey}";
            Cache.GetAsync(key, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<byte[]?>(System.Text.Encoding.UTF8.GetBytes(value)));
        }
    }

    [Fact]
    public async Task CheckQuotaAsync_Returns_True_When_Under_Limit()
    {
        TrackerFixture fixture = new();
        fixture.SetupQuota("tenant-1", new TenantQuota { MaxRuleExecutionsPerDay = 100 });
        fixture.SetupCacheValue("tenant-1", QuotaType.RuleExecutionsPerDay, "50");

        bool result = await fixture.Tracker.CheckQuotaAsync("tenant-1", QuotaType.RuleExecutionsPerDay);

        result.Should().BeTrue();
    }

    [Fact]
    public async Task CheckQuotaAsync_Returns_False_When_At_Limit()
    {
        TrackerFixture fixture = new();
        fixture.SetupQuota("tenant-1", new TenantQuota { MaxRuleExecutionsPerDay = 100 });
        fixture.SetupCacheValue("tenant-1", QuotaType.RuleExecutionsPerDay, "100");

        bool result = await fixture.Tracker.CheckQuotaAsync("tenant-1", QuotaType.RuleExecutionsPerDay);

        result.Should().BeFalse();
    }

    [Fact]
    public async Task CheckQuotaAsync_Returns_True_When_Limit_Is_MaxValue()
    {
        TrackerFixture fixture = new();
        fixture.SetupQuota("tenant-1", new TenantQuota { MaxRuleExecutionsPerDay = int.MaxValue });

        bool result = await fixture.Tracker.CheckQuotaAsync("tenant-1", QuotaType.RuleExecutionsPerDay);

        result.Should().BeTrue();
    }

    [Fact]
    public async Task CheckQuotaAsync_Defaults_To_Free_Tier_When_No_Quota()
    {
        TrackerFixture fixture = new();
        fixture.SetupCacheValue("unknown", QuotaType.RuleExecutionsPerDay, "1000");

        bool result = await fixture.Tracker.CheckQuotaAsync("unknown", QuotaType.RuleExecutionsPerDay);

        result.Should().BeFalse();
    }

    [Fact]
    public async Task IncrementUsageAsync_Writes_To_Cache_And_Records_Usage()
    {
        TrackerFixture fixture = new();

        await fixture.Tracker.IncrementUsageAsync("tenant-1", QuotaType.RuleExecutionsPerDay, 5);

        await fixture.Cache.Received(1).SetAsync(
            Arg.Any<string>(),
            Arg.Any<byte[]>(),
            Arg.Any<DistributedCacheEntryOptions>(),
            Arg.Any<CancellationToken>());
        await fixture.QuotaStore.Received(1).RecordUsageAsync("tenant-1", QuotaType.RuleExecutionsPerDay, 5, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetUsageAsync_Delegates_To_QuotaStore()
    {
        TrackerFixture fixture = new();
        QuotaUsage expected = new() { TenantId = "tenant-1" };
        fixture.QuotaStore.GetUsageAsync("tenant-1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(expected));

        QuotaUsage result = await fixture.Tracker.GetUsageAsync("tenant-1");

        result.Should().BeSameAs(expected);
    }

    [Fact]
    public async Task ResetDailyQuotasAsync_Delegates_To_QuotaStore()
    {
        TrackerFixture fixture = new();

        await fixture.Tracker.ResetDailyQuotasAsync();

        await fixture.QuotaStore.Received(1).ResetDailyCountersAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(QuotaType.RuleExecutionsPerDay)]
    [InlineData(QuotaType.ConcurrentExecutions)]
    [InlineData(QuotaType.ApiRequestsPerMinute)]
    [InlineData(QuotaType.RuleEvaluationsPerSecond)]
    [InlineData(QuotaType.WorkflowExecutionsPerHour)]
    [InlineData(QuotaType.StorageUsageMB)]
    [InlineData(QuotaType.TotalRules)]
    [InlineData(QuotaType.TotalDecisionTables)]
    [InlineData(QuotaType.TotalWorkflows)]
    [InlineData(QuotaType.TotalConnectors)]
    [InlineData(QuotaType.ConnectorExecutionsPerDay)]
    public async Task CheckQuotaAsync_Evaluates_All_QuotaTypes(QuotaType quotaType)
    {
        TrackerFixture fixture = new();
        fixture.SetupQuota("tenant-all", new TenantQuota
        {
            MaxRuleExecutionsPerDay = 10,
            MaxConcurrentExecutions = 10,
            MaxApiRequestsPerMinute = 10,
            MaxRuleEvaluationsPerSecond = 10,
            MaxWorkflowExecutionsPerHour = 10,
            MaxStorageMB = 10,
            MaxRulesPerTenant = 10,
            MaxDecisionTables = 10,
            MaxJsonWorkflows = 10,
            MaxTotalConnectors = 10,
            MaxConnectorExecutionsPerDay = 10
        });
        fixture.SetupCacheValue("tenant-all", quotaType, "9");

        (await fixture.Tracker.CheckQuotaAsync("tenant-all", quotaType, 1)).Should().BeTrue();
        (await fixture.Tracker.CheckQuotaAsync("tenant-all", quotaType, 2)).Should().BeFalse();
    }

    [Fact]
    public async Task CheckQuotaAsync_Returns_True_For_Unknown_QuotaType_And_Handles_Invalid_Cache_Value()
    {
        TrackerFixture fixture = new();
        fixture.SetupQuota("tenant-x", new TenantQuota { MaxRuleExecutionsPerDay = 5 });
        fixture.SetupCacheValue("tenant-x", QuotaType.RuleExecutionsPerDay, "not-a-number");

        (await fixture.Tracker.CheckQuotaAsync("tenant-x", (QuotaType)999, 100)).Should().BeTrue();
        (await fixture.Tracker.CheckQuotaAsync("tenant-x", QuotaType.RuleExecutionsPerDay, 5)).Should().BeTrue();
    }

    [Theory]
    [InlineData(QuotaType.RuleEvaluationsPerSecond, 2)]
    [InlineData(QuotaType.ApiRequestsPerMinute, 120)]
    [InlineData(QuotaType.WorkflowExecutionsPerHour, 7200)]
    [InlineData(QuotaType.RuleExecutionsPerDay, 172800)]
    public async Task IncrementUsageAsync_Sets_Expected_Expiration_And_Updates_Existing_Value(
        QuotaType quotaType,
        int expectedExpirationSeconds)
    {
        TrackerFixture fixture = new();
        fixture.SetupCacheValue("tenant-inc", quotaType, "7");

        string? capturedValue = null;
        TimeSpan? capturedExpiry = null;
        fixture.Cache.When(c => c.SetAsync(
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<DistributedCacheEntryOptions>(),
                Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                capturedValue = System.Text.Encoding.UTF8.GetString(ci.ArgAt<byte[]>(1));
                capturedExpiry = ci.ArgAt<DistributedCacheEntryOptions>(2).AbsoluteExpirationRelativeToNow;
            });

        await fixture.Tracker.IncrementUsageAsync("tenant-inc", quotaType, 3);

        capturedValue.Should().Be("10");
        capturedExpiry.Should().Be(TimeSpan.FromSeconds(expectedExpirationSeconds));
        await fixture.QuotaStore.Received(1).RecordUsageAsync("tenant-inc", quotaType, 3, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task IncrementUsageAsync_Clamps_Negative_Result_To_Zero()
    {
        TrackerFixture fixture = new();
        fixture.SetupCacheValue("tenant-neg", QuotaType.RuleExecutionsPerDay, "2");

        string? capturedValue = null;
        fixture.Cache.When(c => c.SetAsync(
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<DistributedCacheEntryOptions>(),
                Arg.Any<CancellationToken>()))
            .Do(ci => capturedValue = System.Text.Encoding.UTF8.GetString(ci.ArgAt<byte[]>(1)));

        await fixture.Tracker.IncrementUsageAsync("tenant-neg", QuotaType.RuleExecutionsPerDay, -10);

        capturedValue.Should().Be("0");
    }
}
