using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Http;
using Muonroi.Tenancy.SiteProfile.Web.Telemetry;

namespace Muonroi.Tenancy.SiteProfile.Web.Tests;

public class MiddlewareAndStateTests
{
    private static ISiteProfileResolver MockResolver(string siteId, bool isEnabled = true)
    {
        var profile = new Mock<ISiteProfile>();
        profile.Setup(p => p.SiteId).Returns(siteId);
        profile.Setup(p => p.IsEnabled).Returns(isEnabled);
        var resolver = new Mock<ISiteProfileResolver>();
        resolver.Setup(r => r.Current).Returns(profile.Object);
        return resolver.Object;
    }

    // -----------------------------------------------------------------------
    // SiteProfileStateRegistry
    // -----------------------------------------------------------------------

    [Fact]
    public void SiteProfileStateRegistry_UnknownSite_ReturnsNull()
    {
        var registry = new SiteProfileStateRegistry();
        registry.IsSiteEnabled("UNKNOWN").Should().BeNull();
    }

    [Fact]
    public void SiteProfileStateRegistry_SetAndGet_IsCaseInsensitiveAndMutable()
    {
        var registry = new SiteProfileStateRegistry();

        registry.SetSiteEnabled("TCI", false);
        registry.IsSiteEnabled("tci").Should().BeFalse();
        registry.IsSiteEnabled("TCI").Should().BeFalse();

        registry.SetSiteEnabled("tci", true);
        registry.IsSiteEnabled("TCI").Should().BeTrue();
    }

    // -----------------------------------------------------------------------
    // SiteProfileStateMiddleware
    // -----------------------------------------------------------------------

    [Fact]
    public async Task SiteProfileStateMiddleware_NoResolverRegistered_PassesThrough()
    {
        bool nextCalled = false;
        var middleware = new SiteProfileStateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().BuildServiceProvider()
        };

        await middleware.InvokeAsync(context);

        nextCalled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task SiteProfileStateMiddleware_EnabledProfile_NoRegistry_PassesThrough()
    {
        bool nextCalled = false;
        var middleware = new SiteProfileStateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        var services = new ServiceCollection();
        services.AddSingleton(MockResolver("TCI", isEnabled: true));
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };

        await middleware.InvokeAsync(context);

        nextCalled.Should().BeTrue();
    }

    [Fact]
    public async Task SiteProfileStateMiddleware_DisabledProfile_NoRegistry_Returns503()
    {
        bool nextCalled = false;
        var middleware = new SiteProfileStateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        var services = new ServiceCollection();
        services.AddSingleton(MockResolver("TCI", isEnabled: false));
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.ContentType.Should().Be("application/json");
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        string body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        body.Should().Contain("TCI").And.Contain("disabled");
    }

    [Fact]
    public async Task SiteProfileStateMiddleware_RegistryOverridesProfileDefault()
    {
        bool nextCalled = false;
        var middleware = new SiteProfileStateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        var registry = new SiteProfileStateRegistry();
        registry.SetSiteEnabled("TCI", false);

        var services = new ServiceCollection();
        services.AddSingleton(MockResolver("TCI", isEnabled: true));
        services.AddSingleton<ISiteProfileStateRegistry>(registry);

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);
        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);

        // Now enable in registry even though profile default is false
        registry.SetSiteEnabled("TCI", true);
        var services2 = new ServiceCollection();
        services2.AddSingleton(MockResolver("TCI", isEnabled: false));
        services2.AddSingleton<ISiteProfileStateRegistry>(registry);
        var context2 = new DefaultHttpContext { RequestServices = services2.BuildServiceProvider() };

        await middleware.InvokeAsync(context2);
        nextCalled.Should().BeTrue();
    }

    [Fact]
    public async Task SiteProfileStateMiddleware_RegistryReturnsNull_FallsBackToProfileDefault()
    {
        bool nextCalled = false;
        var middleware = new SiteProfileStateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        var registry = new SiteProfileStateRegistry(); // empty -> returns null
        var services = new ServiceCollection();
        services.AddSingleton(MockResolver("TCI", isEnabled: true));
        services.AddSingleton<ISiteProfileStateRegistry>(registry);

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        await middleware.InvokeAsync(context);

        nextCalled.Should().BeTrue();
    }

    // -----------------------------------------------------------------------
    // SiteProfileTelemetryMiddleware & SiteProfileTelemetryMetrics
    // -----------------------------------------------------------------------

    [Fact]
    public async Task SiteProfileTelemetryMiddleware_NoResolver_PassesThroughWithoutScope()
    {
        bool nextCalled = false;
        var logMock = new Mock<IMLog<SiteProfileTelemetryMiddleware>>();
        var middleware = new SiteProfileTelemetryMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }, logMock.Object);

        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().BuildServiceProvider()
        };

        await middleware.InvokeAsync(context);

        nextCalled.Should().BeTrue();
        logMock.Verify(l => l.BeginScope(It.IsAny<object>()), Times.Never);
    }

    [Fact]
    public async Task SiteProfileTelemetryMiddleware_WithResolver_EnrichesActivityScopeAndCounter()
    {
        SiteProfileTelemetryMetrics.MeterName.Should().Be("Muonroi.Tenancy.SiteProfile");

        long observedCount = 0;
        string? observedSiteTag = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == SiteProfileTelemetryMetrics.MeterName &&
                instrument.Name == "site_profile_requests_total")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "site_id" && Equals(tag.Value, "TELE_SITE"))
                {
                    observedCount += measurement;
                    observedSiteTag = tag.Value?.ToString();
                }
            }
        });
        listener.Start();

        var scopeDisposable = new Mock<IDisposable>();
        var logMock = new Mock<IMLog<SiteProfileTelemetryMiddleware>>();
        logMock.Setup(l => l.BeginScope(It.IsAny<object>())).Returns(scopeDisposable.Object);

        bool nextCalled = false;
        var middleware = new SiteProfileTelemetryMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }, logMock.Object);

        var services = new ServiceCollection();
        services.AddSingleton(MockResolver("TELE_SITE"));
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };

        // 1. With active Activity
        using (var activity = new Activity("http-req").Start())
        {
            await middleware.InvokeAsync(context);
            activity.GetTagItem("site.id").Should().Be("TELE_SITE");
        }

        // 2. Without active Activity (Activity.Current == null)
        var prev = Activity.Current;
        try
        {
            Activity.Current = null;
            await middleware.InvokeAsync(context);
        }
        finally
        {
            Activity.Current = prev;
        }

        nextCalled.Should().BeTrue();
        observedSiteTag.Should().Be("TELE_SITE");
        observedCount.Should().Be(2);
        scopeDisposable.Verify(d => d.Dispose(), Times.Exactly(2));
    }
}
