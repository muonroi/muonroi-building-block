namespace Muonroi.Logging.Tests.Support;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Logging.Abstractions;

/// <summary>Builds a real <c>AddMuonroiLogging</c> container with a capturing provider and a fixed execution context.</summary>
public static class TestLogging
{
    public static (IServiceProvider Services, CapturingLoggerProvider Capture) Build(
        bool async,
        string tenant = "TENANT-1",
        Action<IServiceCollection>? configure = null,
        Action<IServiceCollection>? after = null)
    {
        var capture = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        configure?.Invoke(services);
        services.AddLogging(b =>
        {
            b.ClearProviders();
            b.AddProvider(capture);
            b.SetMinimumLevel(LogLevel.Trace);
            b.AddMuonroiLogging(useAsyncQueue: async);
        });
        services.AddSingleton(Accessor(tenant, "USER-1", "CORR-1"));
        after?.Invoke(services);
        return (services.BuildServiceProvider(), capture);
    }

    public static ISystemExecutionContextAccessor Accessor(string tenant, string user, string correlation)
    {
        var context = new Mock<ISystemExecutionContext>();
        context.SetupGet(c => c.TenantId).Returns(tenant);
        context.SetupGet(c => c.UserId).Returns(user);
        context.SetupGet(c => c.CorrelationId).Returns(correlation);
        var accessor = new Mock<ISystemExecutionContextAccessor>();
        accessor.Setup(a => a.Get()).Returns(context.Object);
        return accessor.Object;
    }

    /// <summary>Starts hosted services, runs <paramref name="act"/>, stops them (stop drains the queue) and returns records of category <typeparamref name="T"/>.</summary>
    public static async Task<List<CapturedLog>> RunAsync<T>(IServiceProvider services, CapturingLoggerProvider capture, Action<IMLog<T>> act)
    {
        List<IHostedService> hosted = services.GetServices<IHostedService>().ToList();
        foreach (IHostedService h in hosted)
        {
            await h.StartAsync(default);
        }

        act(services.GetRequiredService<IMLog<T>>());

        foreach (IHostedService h in hosted)
        {
            await h.StopAsync(default);
        }

        string category = typeof(T).FullName!;
        return capture.Records.Where(r => r.Category == category).ToList();
    }
}
