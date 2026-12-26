using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Aspect 2, Step 1 verification suite:
/// 1. App using raw <c>new HttpClient()</c> (bypassing <c>IHttpClientFactory</c>) cannot send external HTTP or HTTPS
///    requests off the host; calls are blocked in-process and recorded with a named reason.
/// 2. App using raw <c>new HttpClient(new SocketsHttpHandler())</c> (same pattern as Flurl/RestSharp) is blocked and
///    recorded with a named reason while loopback calls (<c>127.0.0.1</c>) remain bypassed and succeed.
/// 3. App with a never-answering endpoint alongside healthy endpoints obeys <c>PerRequestTimeout</c> (default 15s),
///    records <c>NotEvaluated</c> with reason <c>RequestTimedOut</c>, and skips that endpoint across all subsequent passes.
/// </summary>
public sealed class Aspect2Step1OutboundGuardAndTimeoutTests
{
    [Fact]
    public void Options_ExposeSensibleStep1Defaults()
    {
        MuonroiSecurityTestOptions options = new();

        options.BlockProcessOutboundHttp.Should().BeTrue();
        options.PerRequestTimeout.Should().Be(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task RawHttpClient_BypassingIHttpClientFactory_IsBlockedAndRecordedWithNamedReason()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<RawHttpClientAppStartup>(opts =>
        {
            opts.EnableBoundaryValidationRunner = false;
            opts.EnableDeepRuntimeSimulation = false;
            opts.PerRequestTimeout = TimeSpan.FromSeconds(5);
        });

        report.BlockedOutboundExternalCalls.Should().NotBeEmpty(
            "raw new HttpClient() calls bypassing IHttpClientFactory must be blocked and recorded");

        report.BlockedOutboundExternalCalls.Should().Contain(
            c => c.RequestUri.Contains("external-raw-httpclient.invalid/http-check", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(c.Reason, ProcessOutboundHttpGuard.BypassedHttpClientFactoryBlockReason, StringComparison.Ordinal));

        report.BlockedOutboundExternalCalls.Should().Contain(
            c => c.RequestUri.Contains("external-raw-httpclient.invalid/https-check", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(c.Reason, ProcessOutboundHttpGuard.BypassedHttpClientFactoryBlockReason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task StaticRawHttpClient_AcrossConsecutiveAudits_RemainsBlockedAndRecordedInEachRun()
    {
        MSecurityAuditReport first = await AspNetSecurityAudit.RunAsync<StaticRawHttpClientAppStartup>(opts =>
        {
            opts.EnableBoundaryValidationRunner = false;
            opts.EnableDeepRuntimeSimulation = false;
            opts.PerRequestTimeout = TimeSpan.FromSeconds(5);
        });

        MSecurityAuditReport second = await AspNetSecurityAudit.RunAsync<StaticRawHttpClientAppStartup>(opts =>
        {
            opts.EnableBoundaryValidationRunner = false;
            opts.EnableDeepRuntimeSimulation = false;
            opts.PerRequestTimeout = TimeSpan.FromSeconds(5);
        });

        first.BlockedOutboundExternalCalls.Should().Contain(
            c => c.RequestUri.Contains("static-raw-client.invalid/ping", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(c.Reason, ProcessOutboundHttpGuard.BypassedHttpClientFactoryBlockReason, StringComparison.Ordinal));

        second.BlockedOutboundExternalCalls.Should().Contain(
            c => c.RequestUri.Contains("static-raw-client.invalid/ping", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(c.Reason, ProcessOutboundHttpGuard.BypassedHttpClientFactoryBlockReason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RawSocketsHttpHandler_BlocksExternalCallsWithNamedReason_WhileAllowingLoopback()
    {
        using TcpListener localServer = new(IPAddress.Loopback, 0);
        localServer.Start();
        int localPort = ((IPEndPoint)localServer.LocalEndpoint).Port;

        using CancellationTokenSource serverCts = new();
        Task serveLoop = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                try
                {
                    using TcpClient client = await localServer.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false);
                    using NetworkStream stream = client.GetStream();
                    byte[] buf = new byte[1024];
                    _ = await stream.ReadAsync(buf, serverCts.Token).ConfigureAwait(false);
                    byte[] resp = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 4\r\nConnection: close\r\n\r\npong");
                    await stream.WriteAsync(resp, serverCts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(serverCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        });

        try
        {
            RawSocketsHttpHandlerAppStartup.LoopbackPort = localPort;

            await using MuonroiSecurityWebAppFactory<RawSocketsHttpHandlerAppStartup> factory = new(new MuonroiSecurityTestOptions
            {
                EnableBoundaryValidationRunner = false,
                EnableDeepRuntimeSimulation = false
            });

            using HttpClient client = factory.CreateSecurityClient();

            // 1. External HTTPS via raw SocketsHttpHandler -> blocked immediately by loopback proxy (403 tunnel error, never hits DNS/internet).
            using HttpResponseMessage httpsResp = await client.GetAsync("/api/raw-sockets/external-https");
            httpsResp.StatusCode.Should().Be(HttpStatusCode.OK);
            string httpsBody = await httpsResp.Content.ReadAsStringAsync();
            httpsBody.Should().Contain("blocked");

            // 2. External HTTP via raw SocketsHttpHandler -> proxy returns HTTP 403 Forbidden directly.
            using HttpResponseMessage httpResp = await client.GetAsync("/api/raw-sockets/external-http");
            httpResp.StatusCode.Should().Be(HttpStatusCode.OK);
            string httpBody = await httpResp.Content.ReadAsStringAsync();
            httpBody.Should().Contain("403");

            // 3. Loopback call via raw SocketsHttpHandler -> bypassed cleanly and reaches local server.
            using HttpResponseMessage loopbackResp = await client.GetAsync("/api/raw-sockets/loopback");
            loopbackResp.StatusCode.Should().Be(HttpStatusCode.OK);
            string loopbackBody = await loopbackResp.Content.ReadAsStringAsync();
            loopbackBody.Should().Be("pong");

            factory.OutboundHttpSpy.AttemptedRequests.Should().Contain(
                r => r.WasBlocked
                     && r.RequestUri.OriginalString.Contains("external-raw-sockets.invalid/releases/latest", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(r.BlockReason, ProcessOutboundHttpGuard.BypassedHttpClientFactoryBlockReason, StringComparison.Ordinal));

            factory.OutboundHttpSpy.AttemptedRequests.Should().Contain(
                r => r.WasBlocked
                     && r.RequestUri.OriginalString.Contains("external-raw-sockets.invalid/telemetry", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(r.BlockReason, ProcessOutboundHttpGuard.BypassedHttpClientFactoryBlockReason, StringComparison.Ordinal));

            factory.OutboundHttpSpy.AttemptedRequests.Should().NotContain(
                r => r.RequestUri.IsLoopback,
                "loopback calls must remain bypassed so Testcontainers and local mesh peers work normally");
        }
        finally
        {
            await serverCts.CancelAsync();
            localServer.Stop();
            try
            {
                await serveLoop;
            }
            catch (OperationCanceledException)
            {
                // Expected on test teardown.
            }
        }
    }

    [Fact]
    public async Task NeverAnsweringEndpoint_TimesOutOnce_RecordsRequestTimedOut_AndIsSkippedAcrossAllSubsequentPasses()
    {
        NeverAnsweringEndpointAppStartup.ResetCounters();
        Stopwatch sw = Stopwatch.StartNew();

        MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<NeverAnsweringEndpointAppStartup>(opts =>
        {
            opts.PerRequestTimeout = TimeSpan.FromMilliseconds(300);
            opts.EnableAdaptiveRandomWalk = false;
            opts.EnableCoverageGuidedFuzzing = true;
            opts.MaxCoverageFuzzIterations = 8;
            opts.EnforceStrictSecurityHeaders = true;
        });

        sw.Stop();

        sw.Elapsed.Should().BeLessThan(
            TimeSpan.FromSeconds(25),
            "per-request timeout + skip-after-timeout must prevent a stalled endpoint from hanging the scan");

        NeverAnsweringEndpointAppStartup.HungEndpointHitCount.Should().Be(
            1,
            "once GET /api/server/check-for-updates times out, every subsequent rule, probe, and deep simulation module must skip it");

        NeverAnsweringEndpointAppStartup.HealthyEndpointHitCount.Should().BeGreaterThan(
            0,
            "healthy endpoints in the same application must still be audited normally");

        report.OracleVerifications.Should().Contain(
            v => string.Equals(v.EndpointId, "GET /api/server/check-for-updates", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, SecurityEndpointTimeoutGuard.RequestTimedOutReason, StringComparison.Ordinal));
    }

    public sealed class RawHttpClientAppStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddEndpointsApiExplorer();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/raw-client/check", async () =>
                {
                    using HttpClient rawClient = new();

                    HttpStatusCode httpStatus;
                    try
                    {
                        using HttpResponseMessage httpResp = await rawClient.GetAsync("http://external-raw-httpclient.invalid/http-check");
                        httpStatus = httpResp.StatusCode;
                    }
                    catch (HttpRequestException)
                    {
                        httpStatus = HttpStatusCode.Forbidden;
                    }

                    bool httpsBlocked = false;
                    try
                    {
                        using HttpResponseMessage _ = await rawClient.GetAsync("https://external-raw-httpclient.invalid/https-check");
                    }
                    catch (HttpRequestException)
                    {
                        httpsBlocked = true;
                    }

                    return Results.Ok(new { httpStatus = (int)httpStatus, httpsBlocked });
                });
            });
        }
    }

    public sealed class RawSocketsHttpHandlerAppStartup
    {
        public static int LoopbackPort { get; set; }

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddEndpointsApiExplorer();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/raw-sockets/external-https", async () =>
                {
                    using SocketsHttpHandler handler = new();
                    using HttpClient rawClient = new(handler);
                    try
                    {
                        using HttpResponseMessage _ = await rawClient.GetAsync("https://external-raw-sockets.invalid/releases/latest");
                        return Results.Ok("unexpected-success");
                    }
                    catch (HttpRequestException ex)
                    {
                        return Results.Ok($"blocked:{ex.Message}");
                    }
                });

                endpoints.MapGet("/api/raw-sockets/external-http", async () =>
                {
                    using SocketsHttpHandler handler = new();
                    using HttpClient rawClient = new(handler);
                    using HttpResponseMessage resp = await rawClient.GetAsync("http://external-raw-sockets.invalid/telemetry");
                    return Results.Ok($"status:{(int)resp.StatusCode}");
                });

                endpoints.MapGet("/api/raw-sockets/loopback", async () =>
                {
                    using SocketsHttpHandler handler = new();
                    using HttpClient rawClient = new(handler);
                    string body = await rawClient.GetStringAsync($"http://127.0.0.1:{LoopbackPort}/ping");
                    return Results.Text(body);
                });
            });
        }
    }

    public sealed class StaticRawHttpClientAppStartup
    {
        private static readonly HttpClient SharedRawClient = new();

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddEndpointsApiExplorer();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/static-client/check", async () =>
                {
                    try
                    {
                        using HttpResponseMessage resp = await SharedRawClient.GetAsync("https://static-raw-client.invalid/ping");
                        return Results.Ok(new { status = (int)resp.StatusCode });
                    }
                    catch (HttpRequestException)
                    {
                        return Results.Ok(new { blocked = true });
                    }
                });
            });
        }
    }

    public sealed class NeverAnsweringEndpointAppStartup
    {
        private static int _hungHits;
        private static int _healthyHits;

        public static int HungEndpointHitCount => Volatile.Read(ref _hungHits);
        public static int HealthyEndpointHitCount => Volatile.Read(ref _healthyHits);

        public static void ResetCounters()
        {
            Interlocked.Exchange(ref _hungHits, 0);
            Interlocked.Exchange(ref _healthyHits, 0);
        }

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddEndpointsApiExplorer();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/server/check-for-updates", async (HttpContext http) =>
                {
                    Interlocked.Increment(ref _hungHits);
                    await Task.Delay(Timeout.InfiniteTimeSpan, http.RequestAborted);
                    return Results.Ok(new { status = "unreachable" });
                });

                endpoints.MapGet("/api/items", () =>
                {
                    Interlocked.Increment(ref _healthyHits);
                    return Results.Ok(new[] { new { id = 1, name = "ok" } });
                });
            });
        }
    }
}
