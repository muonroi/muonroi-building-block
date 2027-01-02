using System.Diagnostics;
using System.Net.Mail;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Scenarios;
using Muonroi.SecurityTesting.Simulation;

namespace Confluent.Kafka
{
    internal interface IProducer<TKey, TValue> { }
}

namespace StackExchange.Redis
{
    internal interface IConnectionMultiplexer { }
}

namespace Muonroi.SecurityTesting.Tests
{
    /// <summary>
    /// Aspect 3 (Workstream C) regression tests for:
    /// 1. Transport-client-based <see cref="ExternalDependencyAutoVirtualizer"/> (no user name-token matching;
    ///    never collapses multi-registered interfaces like <c>IEnumerable&lt;T&gt;</c> into a single proxy).
    /// 2. Universal <see cref="SecurityEndpointTimeoutGuard"/> enforcement on <see cref="SecurityScenarioBuilder"/>.
    /// </summary>
    public sealed class Aspect3VirtualizerAndTimeoutTests
    {
        public interface IMultiImplCacheProvider
        {
            string Name { get; }
            bool Enabled { get; }
        }

        private sealed class DisabledInProcessProviderA : IMultiImplCacheProvider
        {
            public string Name => "A";
            public bool Enabled => false;
        }

        private sealed class DisabledInProcessProviderB : IMultiImplCacheProvider
        {
            public string Name => "B";
            public bool Enabled => false;
        }

        private sealed class EnabledInProcessProviderC : IMultiImplCacheProvider
        {
            public string Name => "C";
            public bool Enabled => true;
        }

        private sealed class DisabledInProcessProviderD : IMultiImplCacheProvider
        {
            public string Name => "D";
            public bool Enabled => false;
        }

        private sealed class NetworkBackedProviderE : IMultiImplCacheProvider
        {
            private readonly TcpClient? _client = null;
            public string Name => _client is null ? "NetworkE" : "NetworkE";
            public bool Enabled => true;
        }

        public interface IInProcessSessionManager
        {
            string GetMode();
        }

        private sealed class InProcessSessionManager : IInProcessSessionManager
        {
            public string GetMode() => "in-process";
        }

        public interface IInProcessRuntimeConfigProvider
        {
            string GetEnv();
        }

        private sealed class InProcessRuntimeConfigProvider : IInProcessRuntimeConfigProvider
        {
            public string GetEnv() => "local";
        }

        public interface ICustomMailRelay
        {
            Task SendAsync(string to);
        }

        private sealed class SmtpCustomMailRelay : ICustomMailRelay
        {
            private readonly SmtpClient? _smtp = null;
            public Task SendAsync(string to) => _smtp is null ? Task.CompletedTask : Task.CompletedTask;
        }

        public interface ITransitiveStore
        {
            string Read();
        }

        public interface IRedisConnHolder
        {
            string Info();
        }

        private sealed class RedisConnHolder : IRedisConnHolder
        {
            private readonly global::StackExchange.Redis.IConnectionMultiplexer? _mux = null;
            public string Info() => _mux is null ? "redis" : "redis";
        }

        private sealed class TransitiveRedisStore(IRedisConnHolder holder) : ITransitiveStore
        {
            public string Read() => holder.Info();
        }

        [Fact]
        public void ExternalDependencyAutoVirtualizer_NeverCollapsesMultiRegisteredInProcessInterfaces_EvenWhenNameContainsCacheProvider()
        {
            // Exact reproduction of channel message 075: 4 in-process implementations of one interface,
            // only 1 has Enabled == true. None opens a network connection.
            ServiceCollection services = new();
            services.AddSingleton<IMultiImplCacheProvider, DisabledInProcessProviderA>();
            services.AddSingleton<IMultiImplCacheProvider, DisabledInProcessProviderB>();
            services.AddSingleton<IMultiImplCacheProvider, EnabledInProcessProviderC>();
            services.AddSingleton<IMultiImplCacheProvider, DisabledInProcessProviderD>();

            int virtualized = ExternalDependencyAutoVirtualizer.VirtualizeExternalDependencies(
                services,
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase));

            virtualized.Should().Be(0, "none of the 4 in-process implementations depends on a network transport client");

            using ServiceProvider sp = services.BuildServiceProvider();
            IMultiImplCacheProvider[] all = sp.GetServices<IMultiImplCacheProvider>().ToArray();
            all.Should().HaveCount(4, "all 4 registrations must survive for IEnumerable<T> consumers");
            all.Should().ContainSingle(static p => p.Enabled)
                .Which.Name.Should().Be("C");
        }

        [Fact]
        public void ExternalDependencyAutoVirtualizer_WrapsOnlyNetworkBoundRegistrationInMultiRegisteredInterface()
        {
            ServiceCollection services = new();
            services.AddSingleton<IMultiImplCacheProvider, DisabledInProcessProviderA>();
            services.AddSingleton<IMultiImplCacheProvider, EnabledInProcessProviderC>();
            services.AddSingleton<IMultiImplCacheProvider, NetworkBackedProviderE>();

            int virtualized = ExternalDependencyAutoVirtualizer.VirtualizeExternalDependencies(
                services,
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase));

            virtualized.Should().Be(1, "only the 1 network-bound registration should be proxied in-place");

            using ServiceProvider sp = services.BuildServiceProvider();
            IMultiImplCacheProvider[] all = sp.GetServices<IMultiImplCacheProvider>().ToArray();
            all.Should().HaveCount(3, "multi-registered interface must keep all 3 slots instead of collapsing via RemoveAll");
            all[0].Should().BeOfType<DisabledInProcessProviderA>();
            all[1].Should().BeOfType<EnabledInProcessProviderC>();
            all[1].Enabled.Should().BeTrue();
            all[2].Should().BeAssignableTo<ExternalDependencyAutoProxy>();
        }

        [Fact]
        public void ExternalDependencyAutoVirtualizer_IgnoresUserNameTokens_AndDetectsDirectAndTransitiveTransportClients()
        {
            ServiceCollection services = new();
            // Name tokens that used to falsely match, with ZERO network client dependencies:
            services.AddSingleton<IInProcessSessionManager, InProcessSessionManager>();
            services.AddSingleton<IInProcessRuntimeConfigProvider, InProcessRuntimeConfigProvider>();
            // Services whose names do NOT contain any legacy token, but genuinely depend on transport clients:
            services.AddSingleton<ICustomMailRelay, SmtpCustomMailRelay>();
            services.AddSingleton<IRedisConnHolder, RedisConnHolder>();
            services.AddSingleton<ITransitiveStore, TransitiveRedisStore>();

            int virtualized = ExternalDependencyAutoVirtualizer.VirtualizeExternalDependencies(
                services,
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase));

            virtualized.Should().Be(3, "direct SmtpClient + direct Redis multiplexer + transitive Redis wrapper should be virtualized; name-only services must not");

            using ServiceProvider sp = services.BuildServiceProvider();
            sp.GetRequiredService<IInProcessSessionManager>().Should().BeOfType<InProcessSessionManager>();
            sp.GetRequiredService<IInProcessRuntimeConfigProvider>().Should().BeOfType<InProcessRuntimeConfigProvider>();
            sp.GetRequiredService<ICustomMailRelay>().Should().BeAssignableTo<ExternalDependencyAutoProxy>();
            sp.GetRequiredService<IRedisConnHolder>().Should().BeAssignableTo<ExternalDependencyAutoProxy>();
            sp.GetRequiredService<ITransitiveStore>().Should().BeAssignableTo<ExternalDependencyAutoProxy>();
        }

        [Fact]
        public async Task SecurityScenarioBuilder_EnforcesPerRequestTimeoutGuard_OnSlowEndpointIgnoringCancellation()
        {
            MuonroiSecurityTestOptions options = new()
            {
                EnvironmentName = "Production",
                PerRequestTimeout = TimeSpan.FromMilliseconds(150),
                MaxTimeoutsPerEndpoint = 1
            };

            await using MuonroiSecurityWebAppFactory<SlowUnresponsiveEndpointStartup> factory = new(options);
            using HttpClient client = factory.CreateSecurityClient();

            SecurityScenarioContext context = new()
            {
                HostContext = factory,
                Client = client,
                Graph = new MApiSecurityGraph(),
                Profile = SecurityAuditProfile.StandardAspNetCore
            };

            ISecurityAttackScenario scenario = SecurityScenarioBuilder
                .Create("SlowScenario", MSecurityRuleIds.MSEC306)
                .AddProbe(HttpMethod.Get, "/api/slow-ignore-cancel", SecurityPersonaDescriptor.Anonymous)
                .Build();

            Stopwatch sw = Stopwatch.StartNew();
            SecurityScenarioResult result = await scenario.ExecuteAsync(context);
            sw.Stop();

            sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3), "PerRequestTimeout must bound SecurityScenarioBuilder steps");
            result.Findings.Should().BeEmpty();
            SecurityEndpointTimeoutGuard.IsTimedOut(factory, "GET /api/slow-ignore-cancel").Should().BeTrue();
        }

        public sealed class SlowUnresponsiveEndpointStartup
        {
            public void ConfigureServices(IServiceCollection services) => services.AddRouting();

            public void Configure(IApplicationBuilder app)
            {
                app.UseRouting();
                app.UseEndpoints(static endpoints =>
                {
                    endpoints.MapGet("/api/slow-ignore-cancel", async () =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(8));
                        return Results.Ok(new { slow = true });
                    });
                });
            }
        }
    }
}
