using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Muonroi.Quota.Abstractions;
using Muonroi.Tenancy.SiteProfile.Web.Behaviors;

namespace Muonroi.Tenancy.SiteProfile.Web.Tests.Behaviors;

public class SiteProfileBehaviorsTests
{
    // -----------------------------------------------------------------------
    // SiteAuditBehavior
    // -----------------------------------------------------------------------

    [Fact]
    public async Task SiteAuditBehavior_Apply_RegistersHostedServiceThatLogsSiteRegistration()
    {
        var services = new ServiceCollection();
        var logMock = new Mock<IMLog<SiteAuditBehavior>>();
        services.AddSingleton(logMock.Object);

        var config = new ConfigurationBuilder().Build();
        var behavior = new SiteAuditBehavior();

        behavior.Apply(services, config, "TCI");

        using var sp = services.BuildServiceProvider();
        var hostedServices = sp.GetServices<IHostedService>().ToList();
        hostedServices.Should().ContainSingle();

        await hostedServices[0].StartAsync(CancellationToken.None);
        await hostedServices[0].StopAsync(CancellationToken.None);

        logMock.Verify(
            l => l.Info("SiteId: {SiteId} registered", "TCI"),
            Times.Once);
    }

    // -----------------------------------------------------------------------
    // SiteCachingBehavior
    // -----------------------------------------------------------------------

    [Fact]
    public void SiteCachingBehavior_Apply_RegistersKeyedCacheKeyPrefix()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        var behavior = new SiteCachingBehavior();

        behavior.Apply(services, config, "TCI");

        using var sp = services.BuildServiceProvider();
        var prefix = sp.GetRequiredKeyedService<ISiteCacheKeyPrefix>("TCI");
        prefix.Prefix.Should().Be("site:TCI:");
    }

    [Fact]
    public void SiteCachingBehavior_Apply_WithEmptySiteId_ThrowsMArgumentException()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        var behavior = new SiteCachingBehavior();

        var act = () => behavior.Apply(services, config, "");

        act.Should().Throw<MArgumentException>();
    }

    // -----------------------------------------------------------------------
    // SiteObservabilityBehavior
    // -----------------------------------------------------------------------

    [Fact]
    public void SiteObservabilityBehavior_Apply_EnrichesCurrentActivity_WhenActive()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        var behavior = new SiteObservabilityBehavior();

        behavior.Apply(services, config, "SG01");

        using var sp = services.BuildServiceProvider();
        var enricher = sp.GetRequiredKeyedService<ISiteActivityEnricher>("SG01");

        using var activity = new Activity("test-op").Start();
        enricher.EnrichCurrentActivity();

        activity.GetTagItem("site.id").Should().Be("SG01");
    }

    [Fact]
    public void SiteObservabilityBehavior_Apply_EnrichCurrentActivity_WhenNoActivity_IsNoOp()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        var behavior = new SiteObservabilityBehavior();

        behavior.Apply(services, config, "SG01");

        using var sp = services.BuildServiceProvider();
        var enricher = sp.GetRequiredKeyedService<ISiteActivityEnricher>("SG01");

        var prev = Activity.Current;
        try
        {
            Activity.Current = null;
            var act = () => enricher.EnrichCurrentActivity();
            act.Should().NotThrow();
        }
        finally
        {
            Activity.Current = prev;
        }
    }

    [Fact]
    public void SiteObservabilityBehavior_Apply_WithEmptySiteId_ThrowsMArgumentException()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        var behavior = new SiteObservabilityBehavior();

        var act = () => behavior.Apply(services, config, "   ");

        act.Should().Throw<MArgumentException>();
    }

    // -----------------------------------------------------------------------
    // SiteQuotaBehavior & SiteQuotaExceededException
    // -----------------------------------------------------------------------

    [Fact]
    public async Task SiteQuotaBehavior_EnforceAsync_WhenAllowed_IncrementsUsage()
    {
        var trackerMock = new Mock<ITenantQuotaTracker>();
        trackerMock
            .Setup(t => t.CheckQuotaAsync("TCI", QuotaType.ApiRequestsPerMinute, 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        trackerMock
            .Setup(t => t.IncrementUsageAsync("TCI", QuotaType.ApiRequestsPerMinute, 3, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var services = new ServiceCollection();
        services.AddSingleton(trackerMock.Object);
        new SiteQuotaBehavior().Apply(services, new ConfigurationBuilder().Build(), "TCI");

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var enforcer = scope.ServiceProvider.GetRequiredKeyedService<ISiteQuotaEnforcer>("TCI");

        await enforcer.EnforceAsync(QuotaType.ApiRequestsPerMinute, 3, CancellationToken.None);

        trackerMock.Verify(
            t => t.IncrementUsageAsync("TCI", QuotaType.ApiRequestsPerMinute, 3, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task SiteQuotaBehavior_EnforceAsync_WhenExceeded_ThrowsSiteQuotaExceededException()
    {
        var trackerMock = new Mock<ITenantQuotaTracker>();
        trackerMock
            .Setup(t => t.CheckQuotaAsync("TCI", QuotaType.StorageUsageMB, 5, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var services = new ServiceCollection();
        services.AddSingleton(trackerMock.Object);
        new SiteQuotaBehavior().Apply(services, new ConfigurationBuilder().Build(), "TCI");

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var enforcer = scope.ServiceProvider.GetRequiredKeyedService<ISiteQuotaEnforcer>("TCI");

        Func<Task> act = () => enforcer.EnforceAsync(QuotaType.StorageUsageMB, 5, CancellationToken.None);

        var ex = (await act.Should().ThrowAsync<SiteQuotaExceededException>()).Which;
        ex.SiteId.Should().Be("TCI");
        ex.QuotaType.Should().Be(QuotaType.StorageUsageMB);
        ex.RequestedAmount.Should().Be(5);
        ex.ErrorCode.Should().Be("SITE_QUOTA_EXCEEDED");
        ex.HttpStatusCode.Should().Be(429);
        ex.Details["SiteId"].Should().Be("TCI");
        ex.Details["QuotaType"].Should().Be(QuotaType.StorageUsageMB);
        ex.Details["RequestedAmount"].Should().Be(5);

        trackerMock.Verify(
            t => t.IncrementUsageAsync(It.IsAny<string>(), It.IsAny<QuotaType>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
