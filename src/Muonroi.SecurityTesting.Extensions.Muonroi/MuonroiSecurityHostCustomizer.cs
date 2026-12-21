using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Muonroi.BackgroundJobs.Abstractions;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Guards;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Logging;
using Muonroi.Logging.Abstractions;
using Muonroi.Messaging.Abstractions.Contracts;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Extensions.Muonroi;

/// <summary>
/// Muonroi ecosystem <see cref="ISecurityHostCustomizer"/> automatically discovered by
/// <c>MuonroiSecurityWebAppFactory&lt;TEntryPoint&gt;</c> to enforce synchronous <see cref="IMLog{T}"/>
/// logging and replace <see cref="IMessageRouter{TMessage}"/> and <see cref="IBackgroundJobScheduler"/>
/// with deterministic in-memory sandbox spies.
/// </summary>
public sealed class MuonroiSecurityHostCustomizer : ISecurityHostCustomizer
{
    private const string MessageRouterSpyPropertyKey = "__Muonroi.SecurityTesting.MessageRouterSpy";
    private const string BackgroundJobSpyPropertyKey = "__Muonroi.SecurityTesting.BackgroundJobSpy";

    /// <summary>
    /// Initializes a new instance of the <see cref="MuonroiSecurityHostCustomizer"/> class.
    /// </summary>
    public MuonroiSecurityHostCustomizer()
    {
    }

    /// <inheritdoc />
    public void ConfigureTestServices(IServiceCollection services, IDictionary<string, object?> hostProperties)
    {
        MGuard.NotNull(services);
        MGuard.NotNull(hostProperties);

        EnforceSynchronousMuonroiLogging(services);
        WireMessageRouterSpy(services, hostProperties);
        WireBackgroundJobSpy(services, hostProperties);
    }

    private static void EnforceSynchronousMuonroiLogging(IServiceCollection services)
    {
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor d = services[i];
            string? implFullName = d.ImplementationType?.FullName;
            string? serviceFullName = d.ServiceType.FullName;

            bool isMuonroiLogBackgroundProcessor =
                implFullName is not null
                && implFullName.StartsWith("Muonroi.", StringComparison.Ordinal)
                && string.Equals(d.ImplementationType?.Name, "LogBackgroundProcessor", StringComparison.Ordinal);

            bool isMuonroiLogQueueOrBuffer =
                serviceFullName is not null
                && serviceFullName.StartsWith("Muonroi.", StringComparison.Ordinal)
                && (string.Equals(d.ServiceType.Name, "IMuonroiLogQueue", StringComparison.Ordinal)
                    || string.Equals(d.ServiceType.Name, "DiskBufferStore", StringComparison.Ordinal));

            if (isMuonroiLogBackgroundProcessor || isMuonroiLogQueueOrBuffer)
            {
                services.RemoveAt(i);
            }
        }

        services.TryAddSingleton<ISystemExecutionContextAccessor, SystemExecutionContextAccessor>();

        bool hasMuonroiLogging = services.Any(static d => d.ServiceType == typeof(IMLog<>));
        if (!hasMuonroiLogging)
        {
            services.AddLogging(static logging => logging.AddMuonroiLogging(useAsyncQueue: false));
        }
    }

    private static void WireMessageRouterSpy(IServiceCollection services, IDictionary<string, object?> hostProperties)
    {
        SandboxMessageRouterSpy messageSpy;
        if (hostProperties.TryGetValue(MessageRouterSpyPropertyKey, out object? rawMessageSpy)
            && rawMessageSpy is SandboxMessageRouterSpy existingMessageSpy)
        {
            messageSpy = existingMessageSpy;
        }
        else
        {
            messageSpy = new SandboxMessageRouterSpy();
            hostProperties[MessageRouterSpyPropertyKey] = messageSpy;
            hostProperties[SandboxPropertyKeys.RoutedMessages] = messageSpy.RoutedMessages;
        }

        for (int i = services.Count - 1; i >= 0; i--)
        {
            Type st = services[i].ServiceType;
            if ((st.IsGenericTypeDefinition && st == typeof(IMessageRouter<>))
                || (st.IsGenericType && st.GetGenericTypeDefinition() == typeof(IMessageRouter<>)))
            {
                services.RemoveAt(i);
            }
        }

        services.RemoveAll<SandboxMessageRouterSpy>();
        services.AddSingleton(messageSpy);
        services.AddSingleton(typeof(IMessageRouter<>), typeof(SandboxMessageRouterSpy<>));
    }

    private static void WireBackgroundJobSpy(IServiceCollection services, IDictionary<string, object?> hostProperties)
    {
        SandboxBackgroundJobSpy jobSpy;
        if (hostProperties.TryGetValue(BackgroundJobSpyPropertyKey, out object? rawJobSpy)
            && rawJobSpy is SandboxBackgroundJobSpy existingJobSpy)
        {
            jobSpy = existingJobSpy;
        }
        else
        {
            jobSpy = new SandboxBackgroundJobSpy();
            hostProperties[BackgroundJobSpyPropertyKey] = jobSpy;
            hostProperties[SandboxPropertyKeys.ScheduledJobs] = jobSpy.ScheduledJobs;
        }

        services.RemoveAll<IBackgroundJobScheduler>();
        services.RemoveAll<SandboxBackgroundJobSpy>();
        services.AddSingleton(jobSpy);
        services.AddSingleton<IBackgroundJobScheduler>(new MuonroiSandboxBackgroundJobScheduler(jobSpy));
    }
}
