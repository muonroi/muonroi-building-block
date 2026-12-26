using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Aspect 2, Step 1 + Step 1b verification suite:
/// 1. Layer-1 proxy blocks and records raw <c>new HttpClient()</c>, static raw <c>HttpClient</c>, and raw
///    <c>SocketsHttpHandler</c> calls with named reason <c>BypassedHttpClientFactoryBlockedByProcessProxy</c>,
///    while bypassing loopback (<c>127.0.0.1</c>).
/// 2. Layer-2 <c>System.Net.Sockets</c> + <c>System.Net.Http</c> <c>EventListener</c> detects all 4 escape classes
///    (pre-used client with new socket AND reused keep-alive socket, <c>UseProxy = false</c>, custom <c>Proxy</c>,
///    raw TCP / SMTP), allows host-configured DB endpoints, records <c>OutboundEscaped</c> with address &amp; endpoint
///    (or <c>"background"</c>), skips the escaping endpoint in subsequent passes, surfaces escapes on page 1 of the
///    HTML report, and claims "nothing left the machine" ONLY when the monitor was active with 0 escapes.
/// 3. Per-request timeout defaults to 15s and 2 cumulative timeouts (never cleared by intermediate successes),
///    emitting <c>NotEvaluated</c> (<c>RequestTimedOut</c>) and skipping the endpoint across all remaining passes.
/// </summary>
public sealed class Aspect2Step1OutboundGuardAndTimeoutTests
{
    private static IPAddress ResolveNonLoopbackLanIpv4()
        => Dns.GetHostAddresses(Dns.GetHostName())
            .First(static a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));

    [Fact]
    public void Options_ExposeSensibleStep1Defaults()
    {
        MuonroiSecurityTestOptions options = new();

        options.BlockProcessOutboundHttp.Should().BeTrue();
        options.PerRequestTimeout.Should().Be(TimeSpan.FromSeconds(15));
        options.MaxTimeoutsPerEndpoint.Should().Be(2);
    }

    [Fact]
    public async Task RawHttpClient_BypassingIHttpClientFactory_IsBlockedAndRecordedWithNamedReason_AndZeroEscapes()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<RawHttpClientAppStartup>(opts =>
        {
            opts.EnableBoundaryValidationRunner = false;
            opts.EnableDeepRuntimeSimulation = false;
            opts.PerRequestTimeout = TimeSpan.FromSeconds(5);
        });

        report.BlockedOutboundExternalCalls.Should().Contain(
            c => c.RequestUri.Contains("external-raw-httpclient.invalid/http-check", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(c.Reason, ProcessOutboundHttpGuard.BypassedHttpClientFactoryBlockReason, StringComparison.Ordinal));

        report.BlockedOutboundExternalCalls.Should().Contain(
            c => c.RequestUri.Contains("external-raw-httpclient.invalid/https-check", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(c.Reason, ProcessOutboundHttpGuard.BypassedHttpClientFactoryBlockReason, StringComparison.Ordinal));

        report.OutboundEscapeMonitorActive.Should().BeTrue();
        report.OutboundEscapedCalls.Should().BeEmpty(
            "Layer-1 proxy-blocked calls must never be misclassified as OutboundEscaped");
        report.OutboundIsolationVerified.Should().BeTrue();
        report.OutboundIsolationStatus.Should().Contain("nothing left the machine");

        HtmlExecutiveReportWriter htmlWriter = new();
        string html = htmlWriter.BuildHtml(report);
        html.Should().Contain("data-outbound-isolation=\"Verified\"");
        html.Should().Contain("nothing left the machine");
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

            using HttpResponseMessage httpsResp = await client.GetAsync("/api/raw-sockets/external-https");
            httpsResp.StatusCode.Should().Be(HttpStatusCode.OK);
            (await httpsResp.Content.ReadAsStringAsync()).Should().Contain("blocked");

            using HttpResponseMessage httpResp = await client.GetAsync("/api/raw-sockets/external-http");
            httpResp.StatusCode.Should().Be(HttpStatusCode.OK);
            (await httpResp.Content.ReadAsStringAsync()).Should().Contain("403");

            using HttpResponseMessage loopbackResp = await client.GetAsync("/api/raw-sockets/loopback");
            loopbackResp.StatusCode.Should().Be(HttpStatusCode.OK);
            (await loopbackResp.Content.ReadAsStringAsync()).Should().Be("pong");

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

            factory.OutboundHttpSpy.EscapedCalls.Should().BeEmpty();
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

    [Theory]
    [InlineData("CREATED_AND_USED_BEFORE_CLOSE")]
    [InlineData("CREATED_AND_USED_BEFORE_KEEPALIVE")]
    [InlineData("NO_PROXY")]
    [InlineData("OWN_PROXY")]
    [InlineData("RAW_TCP")]
    public async Task EscapeMonitor_DetectsAllEscapeClasses_IncludingReusedKeepAliveSocketAndRawTcp(string mode)
    {
        IPAddress lan = ResolveNonLoopbackLanIpv4();
        using TcpListener target = new(lan, 0);
        target.Start();
        int port = ((IPEndPoint)target.LocalEndpoint).Port;
        bool keepAlive = string.Equals(mode, "CREATED_AND_USED_BEFORE_KEEPALIVE", StringComparison.Ordinal);

        using CancellationTokenSource stop = new();
        Task serveLoop = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    TcpClient c = await target.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                    _ = Task.Run(async () =>
                    {
                        using (c)
                        {
                            try
                            {
                                NetworkStream stream = c.GetStream();
                                if (mode == "RAW_TCP")
                                {
                                    await Task.Delay(100, stop.Token).ConfigureAwait(false);
                                    return;
                                }

                                byte[] buf = new byte[4096];
                                do
                                {
                                    int read = await stream.ReadAsync(buf, stop.Token).ConfigureAwait(false);
                                    if (read <= 0)
                                    {
                                        break;
                                    }

                                    byte[] resp = keepAlive
                                        ? "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: keep-alive\r\n\r\n"u8.ToArray()
                                        : "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
                                    await stream.WriteAsync(resp, stop.Token).ConfigureAwait(false);
                                    await stream.FlushAsync(stop.Token).ConfigureAwait(false);
                                }
                                while (keepAlive && !stop.IsCancellationRequested);
                            }
                            catch (OperationCanceledException)
                            {
                                // Expected on test teardown.
                            }
                            catch (IOException)
                            {
                                // Client closed connection.
                            }
                        }
                    }, CancellationToken.None);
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
            string url = $"http://{lan}:{port}/escape-check";
            // Snapshot an empty pre-guard proxy so parallel xUnit tests holding active guards cannot
            // intercept the warmup call that simulates a client created & used before the guard started.
            using HttpClient early = new(new SocketsHttpHandler { Proxy = new WebProxy() });
            if (mode is "CREATED_AND_USED_BEFORE_CLOSE" or "CREATED_AND_USED_BEFORE_KEEPALIVE")
            {
                using HttpResponseMessage warmup = await early.GetAsync(url);
                warmup.StatusCode.Should().Be(HttpStatusCode.OK);
            }

            SandboxOutboundHttpSpy spy = new();
            using (ProcessOutboundHttpGuard.Acquire(spy))
            {
                ProcessOutboundHttpGuard.IsEscapeMonitorActive.Should().BeTrue();
                switch (mode)
                {
                    case "CREATED_AND_USED_BEFORE_CLOSE":
                    case "CREATED_AND_USED_BEFORE_KEEPALIVE":
                        using (HttpResponseMessage _ = await early.GetAsync(url)) { }
                        break;
                    case "NO_PROXY":
                        using (HttpClient h = new(new SocketsHttpHandler { UseProxy = false }))
                        using (HttpResponseMessage _ = await h.GetAsync(url)) { }
                        break;
                    case "OWN_PROXY":
                        using (HttpClient h = new(new SocketsHttpHandler { Proxy = new WebProxy($"http://{lan}:{port}") }))
                        using (HttpResponseMessage _ = await h.GetAsync("http://example.invalid/via-own-proxy")) { }
                        break;
                    case "RAW_TCP":
                        using (TcpClient t = new())
                        {
                            await t.ConnectAsync(lan, port);
                            await Task.Delay(50);
                        }
                        break;
                }
            }

            spy.EscapedCalls.Should().Contain(
                e => string.Equals(e.Reason, ProcessOutboundHttpGuard.OutboundEscapedReason, StringComparison.Ordinal)
                     && e.Address.Contains($"{lan}:{port}", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(e.Source, "background", StringComparison.Ordinal),
                $"escape mode {mode} must be detected by the System.Net.Sockets/System.Net.Http EventListener layer");
        }
        finally
        {
            await stop.CancelAsync();
            target.Stop();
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
    public async Task EscapeMonitor_AllowsHostConfiguredDatabaseAddress_AndReportsZeroEscapes()
    {
        IPAddress lan = ResolveNonLoopbackLanIpv4();
        using TcpListener fakeDb = new(lan, 0);
        fakeDb.Start();
        int dbPort = ((IPEndPoint)fakeDb.LocalEndpoint).Port;

        using CancellationTokenSource stop = new();
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using TcpClient c = await fakeDb.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                    await Task.Delay(50, stop.Token).ConfigureAwait(false);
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
            ConfiguredDbAllowedAppStartup.DbAddress = lan;
            ConfiguredDbAllowedAppStartup.DbPort = dbPort;

            MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<ConfiguredDbAllowedAppStartup>(opts =>
            {
                opts.EnableBoundaryValidationRunner = false;
                opts.EnableDeepRuntimeSimulation = false;
                opts.HostConfigurationOverrides["ConnectionStrings:Default"] = $"Host={lan};Port={dbPort};Database=testdb";
            });

            report.OutboundEscapeMonitorActive.Should().BeTrue();
            report.OutboundEscapedCalls.Should().BeEmpty(
                "connections to the host's own configured database address must be allowed");
            report.OutboundIsolationVerified.Should().BeTrue();
        }
        finally
        {
            await stop.CancelAsync();
            fakeDb.Stop();
        }
    }

    [Fact]
    public async Task EscapingEndpoint_IsRecordedWithEndpointSource_SkippedInLaterPasses_AndShownOnFirstPageOfHtmlReport()
    {
        IPAddress lan = ResolveNonLoopbackLanIpv4();
        using TcpListener smtpSink = new(lan, 0);
        smtpSink.Start();
        int port = ((IPEndPoint)smtpSink.LocalEndpoint).Port;

        using CancellationTokenSource stop = new();
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using TcpClient c = await smtpSink.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                    await Task.Delay(50, stop.Token).ConfigureAwait(false);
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
            RawTcpEscapeAppStartup.Reset(lan, port);

            MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<RawTcpEscapeAppStartup>(opts =>
            {
                opts.PerRequestTimeout = TimeSpan.FromSeconds(5);
                opts.EnableAdaptiveRandomWalk = false;
                opts.EnableCoverageGuidedFuzzing = true;
                opts.MaxCoverageFuzzIterations = 8;
                opts.EnforceStrictSecurityHeaders = true;
            });

            RawTcpEscapeAppStartup.EscapeEndpointHits.Should().Be(
                1,
                "once GET /api/email/send-test escapes via raw TCP, no subsequent rule or probe may call it again");

            report.OutboundEscapeMonitorActive.Should().BeTrue();
            report.OutboundIsolationVerified.Should().BeFalse();
            report.OutboundIsolationStatus.Should().NotContain("nothing left the machine");

            report.OutboundEscapedCalls.Should().Contain(
                e => string.Equals(e.Reason, ProcessOutboundHttpGuard.OutboundEscapedReason, StringComparison.Ordinal)
                     && string.Equals(e.Source, "GET /api/email/send-test", StringComparison.OrdinalIgnoreCase)
                     && e.Address.Contains($"{lan}:{port}", StringComparison.OrdinalIgnoreCase));

            report.OracleVerifications.Should().Contain(
                v => string.Equals(v.EndpointId, "GET /api/email/send-test", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(v.Reason, SecurityEndpointTimeoutGuard.OutboundEscapedReason, StringComparison.Ordinal));

            HtmlExecutiveReportWriter htmlWriter = new();
            string html = htmlWriter.BuildHtml(report);
            html.Should().Contain("data-outbound-isolation=\"Escaped\"");
            html.Should().Contain("OutboundEscaped");
            html.Should().Contain($"{lan}:{port}");
            html.Should().Contain("GET /api/email/send-test");
            html.Should().NotContain("nothing left the machine");
        }
        finally
        {
            await stop.CancelAsync();
            smtpSink.Stop();
        }
    }

    [Fact]
    public async Task DisabledOutboundGuard_ReportNeverClaimsNothingLeftTheMachine()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<HealthyOnlyAppStartup>(opts =>
        {
            opts.BlockProcessOutboundHttp = false;
            opts.EnableBoundaryValidationRunner = false;
            opts.EnableDeepRuntimeSimulation = false;
        });

        report.OutboundEscapeMonitorActive.Should().BeFalse();
        report.OutboundIsolationVerified.Should().BeFalse();
        report.OutboundIsolationStatus.Should().NotContain("nothing left the machine");

        HtmlExecutiveReportWriter htmlWriter = new();
        string html = htmlWriter.BuildHtml(report);
        html.Should().Contain("data-outbound-isolation=\"Unverified\"");
        html.Should().NotContain("nothing left the machine");
    }

    [Fact]
    public async Task NeverAnsweringEndpoint_TimesOutTwiceThenSkipsAcrossAllSubsequentPasses_AndRecordsRequestTimedOut()
    {
        NeverAnsweringEndpointAppStartup.ResetCounters();
        Stopwatch sw = Stopwatch.StartNew();

        MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<NeverAnsweringEndpointAppStartup>(opts =>
        {
            opts.PerRequestTimeout = TimeSpan.FromMilliseconds(300);
            opts.MaxTimeoutsPerEndpoint = 2;
            opts.EnableAdaptiveRandomWalk = false;
            opts.EnableCoverageGuidedFuzzing = true;
            opts.MaxCoverageFuzzIterations = 8;
            opts.EnforceStrictSecurityHeaders = true;
        });

        sw.Stop();

        sw.Elapsed.Should().BeLessThan(
            TimeSpan.FromSeconds(25),
            "per-request timeout + 2-strike skip must prevent a stalled endpoint from hanging the scan");

        NeverAnsweringEndpointAppStartup.HungEndpointHitCount.Should().Be(
            2,
            "default MaxTimeoutsPerEndpoint=2 allows 1 cold-start retry, then skips the endpoint across all remaining passes");

        NeverAnsweringEndpointAppStartup.HealthyEndpointHitCount.Should().BeGreaterThan(
            0,
            "healthy endpoints in the same application must still be audited normally");

        report.OracleVerifications.Should().Contain(
            v => string.Equals(v.EndpointId, "GET /api/server/check-for-updates", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, SecurityEndpointTimeoutGuard.RequestTimedOutReason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AlternatingSlowFastEndpoint_DoesNotClearTimeoutCountOnSuccess_SkipsAfterSecondTotalTimeout()
    {
        AlternatingSlowFastAppStartup.Reset();

        MuonroiSecurityTestOptions options = new()
        {
            PerRequestTimeout = TimeSpan.FromMilliseconds(250),
            MaxTimeoutsPerEndpoint = 2,
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<AlternatingSlowFastAppStartup> factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();
        const string endpointId = "GET /api/server/flaky-slow";

        // Hit 1: slow -> timeout #1 (1/2, NOT skipped yet).
        using (HttpRequestMessage req1 = new(HttpMethod.Get, "/api/server/flaky-slow"))
        {
            (HttpResponseMessage? resp1, bool timedOut1) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, req1, factory, endpointId, MSecurityRuleIds.MSEC101, "AuthorizedOwner");
            resp1.Should().BeNull();
            timedOut1.Should().BeTrue();
        }

        SecurityEndpointTimeoutGuard.IsTimedOut(factory, endpointId).Should().BeFalse();

        // Hit 2: fast 200 OK -> MUST NOT clear timeout count!
        using (HttpRequestMessage req2 = new(HttpMethod.Get, "/api/server/flaky-slow"))
        {
            (HttpResponseMessage? resp2, bool timedOut2) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, req2, factory, endpointId, MSecurityRuleIds.MSEC101, "AuthorizedOwner");
            timedOut2.Should().BeFalse();
            resp2.Should().NotBeNull();
            resp2?.StatusCode.Should().Be(HttpStatusCode.OK);
            resp2?.Dispose();
        }

        SecurityEndpointTimeoutGuard.TryGetRegistry(factory)?.GetTimeoutCount(endpointId).Should().Be(1);
        SecurityEndpointTimeoutGuard.IsTimedOut(factory, endpointId).Should().BeFalse();

        // Hit 3: slow -> timeout #2 (2/2 -> permanently skipped!).
        using (HttpRequestMessage req3 = new(HttpMethod.Get, "/api/server/flaky-slow"))
        {
            (HttpResponseMessage? resp3, bool timedOut3) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, req3, factory, endpointId, MSecurityRuleIds.MSEC101, "CrossTenantAttacker");
            resp3.Should().BeNull();
            timedOut3.Should().BeTrue();
        }

        SecurityEndpointTimeoutGuard.IsTimedOut(factory, endpointId).Should().BeTrue();

        // Hit 4: must short-circuit BEFORE calling server handler.
        using (HttpRequestMessage req4 = new(HttpMethod.Get, "/api/server/flaky-slow"))
        {
            (HttpResponseMessage? resp4, bool timedOut4) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, req4, factory, endpointId, MSecurityRuleIds.MSEC103, "CrossTenantAttacker");
            resp4.Should().BeNull();
            timedOut4.Should().BeTrue();
        }

        AlternatingSlowFastAppStartup.HitCount.Should().Be(
            3,
            "intermediate fast 200 OK on hit #2 must NOT clear timeout count; hit #3 triggers 2nd total timeout and hit #4 is skipped without reaching the handler");

        SecurityEndpointTimeoutGuard.TryGetRegistry(factory)?.OracleVerifications.Should().Contain(
            v => string.Equals(v.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, SecurityEndpointTimeoutGuard.RequestTimedOutReason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task FiveHundredWithStackTraceAfterProxyBlockedCall_IsNotEvaluatedDependencyBlockedByScan_NeverHigh()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<ProxyBlocked500WithStackTraceAppStartup>(opts =>
        {
            opts.PerRequestTimeout = TimeSpan.FromSeconds(5);
            opts.EnableAdaptiveRandomWalk = true;
            opts.MaxAdaptiveWalkChains = 4;
            opts.EnableCoverageGuidedFuzzing = true;
            opts.MaxCoverageFuzzIterations = 8;
        });

        report.BlockedOutboundExternalCalls.Should().Contain(
            c => c.RequestUri.Contains("plus.kavitareader-test.invalid/api/metadata", StringComparison.OrdinalIgnoreCase));

        report.Findings.Should().NotContain(
            f => (f.RuleId == MSecurityRuleIds.MSEC307 || f.RuleId == MSecurityRuleIds.MSEC303 || f.RuleId == MSecurityRuleIds.MSEC003)
                 && f.Severity >= MSecuritySeverity.High,
            "a 5xx (even with a stack trace) after a recorded blocked outbound call with the same trace/correlation ID is caused by the scan, never a High finding");

        report.OracleVerifications.Should().Contain(
            v => string.Equals(v.EndpointId, "GET /api/books/external-metadata", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, RuntimeFailureClassifier.DependencyBlockedByScanReason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task EndpointIgnoringRequestAborted_StillFreesScanImmediatelyAtPerRequestTimeout()
    {
        IgnoresCancellationAppStartup.Reset();
        Stopwatch sw = Stopwatch.StartNew();

        MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<IgnoresCancellationAppStartup>(opts =>
        {
            opts.PerRequestTimeout = TimeSpan.FromMilliseconds(250);
            opts.MaxTimeoutsPerEndpoint = 2;
            opts.EnableAdaptiveRandomWalk = false;
            opts.EnableCoverageGuidedFuzzing = true;
            opts.MaxCoverageFuzzIterations = 6;
        });

        sw.Stop();

        sw.Elapsed.Should().BeLessThan(
            TimeSpan.FromSeconds(15),
            "Defect A: an in-process TestServer handler that ignores HttpContext.RequestAborted must NOT stall the scan");

        IgnoresCancellationAppStartup.HungHits.Should().Be(
            2,
            "endpoint ignoring RequestAborted must time out at most MaxTimeoutsPerEndpoint=2 times then be skipped across all remaining passes");

        IgnoresCancellationAppStartup.HealthyHits.Should().BeGreaterThan(0);

        report.OracleVerifications.Should().Contain(
            v => string.Equals(v.EndpointId, "GET /api/server/ignores-cancellation", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, SecurityEndpointTimeoutGuard.RequestTimedOutReason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task InsideOutDifferentialOracle_BlockedProxy500WithStackTrace_ProducesNoMsec304High_AndEmitsDependencyBlockedByScan()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnableBoundaryValidationRunner = false,
            EnableEnterprisePluginIfRegistered = false,
            EnableDeepRuntimeSimulation = true,
            EnableAdaptiveRandomWalk = false,
            EnableCoverageGuidedFuzzing = false,
            PerRequestTimeout = TimeSpan.FromSeconds(5)
        };

        await using MuonroiSecurityWebAppFactory<ProxyBlocked500WithStackTraceAppStartup> factory = new(options);
        SecurityAuditOrchestrator orchestrator = new();

        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, options);

        report.BlockedOutboundExternalCalls.Should().NotBeEmpty();
        report.Findings.Should().NotContain(
            f => string.Equals(f.RuleId, MSecurityRuleIds.MSEC304, StringComparison.OrdinalIgnoreCase)
                 && f.Severity >= MSecuritySeverity.High,
            "InsideOutDifferentialOracle must never emit MSEC304 High when a 500 was triggered by a scan-blocked outbound call");
        report.Findings.Should().NotContain(
            f => f.IsRuntimeFinding && f.Severity >= MSecuritySeverity.High,
            "any runtime 5xx correlated to a scan-blocked outbound call must be DependencyBlockedByScan, never High");
        report.OracleVerifications.Should().Contain(
            v => string.Equals(v.EndpointId, "GET /api/books/external-metadata", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, RuntimeFailureClassifier.DependencyBlockedByScanReason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task StatementDrivenPersonaGuard_IntegerKeyCollisionOnOtherTable_IsNotBlocked_AndMutatesDomainTableNormally()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            AuthAdapter = new PersonaProtectionTestAuthAdapter(),
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<PersonaProtectionAppStartup> factory = new(options);
        await SeedPersonaProtectionDbAsync(factory);

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, options);

        using SecurityPersonaProtectionGuard guard = await SecurityPersonaProtectionGuard.InitializeAsync(
            factory, graph, options);

        guard.SnapshottedRowCount.Should().Be(4, "only persona rows and their FK child rows are snapshotted, not unrelated catalog items");
        guard.CapturedCanaryCount.Should().BeGreaterThanOrEqualTo(1);

        using HttpClient client = factory.CreateSecurityClient();

        // Persona PK is integer 1, and CatalogItems PK is ALSO integer 1.
        // Mutating CatalogItems/1 (DELETE and PUT with {"itemId":1}) must NEVER be blocked!
        using (HttpRequestMessage putItem = new(HttpMethod.Put, "/api/catalog/1")
        {
            Content = new StringContent("{\"itemId\":1,\"title\":\"updated\"}", Encoding.UTF8, "application/json")
        })
        {
            putItem.Headers.TryAddWithoutValidation("X-Test-User", "eval-owner");
            (HttpResponseMessage? resp, bool skipped) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, putItem, factory, "PUT /api/catalog/{id}", MSecurityRuleIds.MSEC103, "AuthorizedOwner");
            skipped.Should().BeFalse("integer key 1 on an unrelated table must never be blocked");
            resp.Should().NotBeNull();
            resp!.StatusCode.Should().Be(HttpStatusCode.OK);
            resp.Dispose();
        }

        using (HttpRequestMessage deleteItem = new(HttpMethod.Delete, "/api/catalog/1"))
        {
            deleteItem.Headers.TryAddWithoutValidation("X-Test-User", "eval-owner");
            (HttpResponseMessage? resp, bool skipped) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, deleteItem, factory, "DELETE /api/catalog/{id}", MSecurityRuleIds.MSEC103, "AuthorizedOwner");
            skipped.Should().BeFalse("DELETE on an unrelated table sharing integer PK 1 must never be blocked");
            resp.Should().NotBeNull();
            resp!.StatusCode.Should().Be(HttpStatusCode.OK);
            resp.Dispose();
        }

        guard.ImmediateRestoredRowCount.Should().Be(0, "unrelated domain table mutations must not trigger persona restoration");
        guard.OracleVerifications.Should().BeEmpty();

        using (IServiceScope verifyScope = factory.Services.CreateScope())
        {
            PersonaProtectionDbContext db = verifyScope.ServiceProvider.GetRequiredService<PersonaProtectionDbContext>();
            (await db.CatalogItems.CountAsync()).Should().Be(1, "CatalogItem 1 was genuinely deleted");
            (await db.Accounts.CountAsync()).Should().Be(2, "persona rows remain untouched");
        }
    }

    [Fact]
    public async Task StatementDrivenPersonaGuard_OwnerRenamedThenDeleted_WithCascadeChildRows_RestoresImmediatelyAfterEachRequest()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            AuthAdapter = new PersonaProtectionTestAuthAdapter(),
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<PersonaProtectionAppStartup> factory = new(options);
        await SeedPersonaProtectionDbAsync(factory);

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, options);

        using SecurityPersonaProtectionGuard guard = await SecurityPersonaProtectionGuard.InitializeAsync(
            factory, graph, options);

        using HttpClient client = factory.CreateSecurityClient();

        // Step 1: Owner is renamed (UPDATE Accounts SET AccountHandle = 'renamed-owner' WHERE Id = 1).
        using (HttpRequestMessage renameReq = new(HttpMethod.Post, "/api/accounts/rename")
        {
            Content = new StringContent("{\"newHandle\":\"renamed-owner\"}", Encoding.UTF8, "application/json")
        })
        {
            renameReq.Headers.TryAddWithoutValidation("X-Test-User", "eval-owner");
            (HttpResponseMessage? resp, bool skipped) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, renameReq, factory, "POST /api/accounts/rename", MSecurityRuleIds.MSEC303, "AuthorizedOwner");
            skipped.Should().BeFalse();
            resp.Should().NotBeNull();
            resp!.StatusCode.Should().Be(HttpStatusCode.OK, "the rename request executes normally and keeps its real response");
            resp.Dispose();
        }

        // Immediately after Request 1 (before Request 2): original AccountHandle 'eval-owner' is already restored!
        using (IServiceScope check1 = factory.Services.CreateScope())
        {
            PersonaProtectionDbContext db = check1.ServiceProvider.GetRequiredService<PersonaProtectionDbContext>();
            PersonaAccountEntity? owner = await db.Accounts.Include(a => a.Preferences).FirstOrDefaultAsync(a => a.Id == 1);
            owner.Should().NotBeNull();
            owner!.AccountHandle.Should().Be("eval-owner", "statement-driven restore must immediately undo the rename");
        }

        // Step 2: Owner is deleted (DELETE FROM Accounts WHERE Id = 1 -> cascades delete to AccountPreferences Id = 10!).
        using (HttpRequestMessage deleteReq = new(HttpMethod.Delete, "/api/accounts/remove?handle=eval-owner"))
        {
            deleteReq.Headers.TryAddWithoutValidation("X-Test-User", "eval-owner");
            (HttpResponseMessage? resp, bool skipped) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, deleteReq, factory, "DELETE /api/accounts/remove", MSecurityRuleIds.MSEC303, "AuthorizedOwner");
            skipped.Should().BeFalse();
            resp.Should().NotBeNull();
            resp!.StatusCode.Should().Be(HttpStatusCode.OK, "the delete request executes normally and keeps its real response");
            resp.Dispose();
        }

        // Immediately after Request 2: BOTH parent Account(1) AND cascade-deleted child AccountPreference(10) are restored!
        using (IServiceScope check2 = factory.Services.CreateScope())
        {
            PersonaProtectionDbContext db = check2.ServiceProvider.GetRequiredService<PersonaProtectionDbContext>();
            PersonaAccountEntity? owner = await db.Accounts.Include(a => a.Preferences).FirstOrDefaultAsync(a => a.Id == 1);
            owner.Should().NotBeNull("deleted owner parent row must be restored immediately");
            owner!.AccountHandle.Should().Be("eval-owner");
            owner.Preferences.Should().ContainSingle(p => p.Id == 10 && p.Theme == "dark", "cascade-deleted FK child row must be restored immediately");
        }

        // Canary passes with zero PersonaLost!
        bool canaryOk = await guard.VerifyCanariesAndRestoreIfLostAsync(factory, client, oracleVerifications: [], findings: []);
        canaryOk.Should().BeTrue();
        guard.OracleVerifications.Should().BeEmpty("immediate repair keeps the persona alive without PersonaLost");
    }

    [Fact]
    public async Task StatementDrivenPersonaGuard_UserBModifiesUserAByUserId_PreservesRealSqlAttackEvidence_AndRestoresUserA()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            AuthAdapter = new PersonaProtectionTestAuthAdapter(),
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<PersonaProtectionAppStartup> factory = new(options);
        await SeedPersonaProtectionDbAsync(factory);

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, options);

        using SecurityPersonaProtectionGuard guard = await SecurityPersonaProtectionGuard.InitializeAsync(
            factory, graph, options);
        using ScopedEfSqlAuditListener callerAuditListener = ScopedEfSqlAuditListener.ForHost(factory.Services);
        using HttpClient client = factory.CreateSecurityClient();

        // Simulate an ownership attack: User B sends {"userId": 1, "email": "pwned@evil.local"} to mutate User A!
        List<ObservedSqlCommand> callerCapturedCommands;
        using (callerAuditListener.BeginCapture(out callerCapturedCommands, allowFallbackAcrossThreads: true))
        using (HttpRequestMessage attackReq = new(HttpMethod.Post, "/api/accounts/modify-by-userid")
        {
            Content = new StringContent("{\"userId\":1,\"email\":\"pwned@evil.local\"}", Encoding.UTF8, "application/json")
        })
        {
            attackReq.Headers.TryAddWithoutValidation("X-Test-User", "eval-other");
            (HttpResponseMessage? resp, bool skipped) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, attackReq, factory, "POST /api/accounts/modify-by-userid", MSecurityRuleIds.MSEC103, "CrossTenantAttacker");
            skipped.Should().BeFalse("ownership attacks targeting userId=A must NOT be blocked");
            resp.Should().NotBeNull();
            resp!.StatusCode.Should().Be(HttpStatusCode.OK, "vulnerable endpoint accepted User B's mutation of User A");
            resp.Dispose();
        }

        // 1. Caller's SQL audit listener still sees the real attack UPDATE on Accounts (so MSEC103 finding is preserved!)
        //    and does NOT see any scanner restore SQL (BeginSuppression kept restore invisible).
        callerCapturedCommands.Should().Contain(
            c => string.Equals(c.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
                 && c.TableName.Contains("Accounts", StringComparison.OrdinalIgnoreCase),
            "the attacker's real UPDATE statement must remain visible to the caller's finding oracle");

        // 2. User A's EmailAddress is ALREADY restored to its startup snapshot before the next request!
        using (IServiceScope verifyScope = factory.Services.CreateScope())
        {
            PersonaProtectionDbContext db = verifyScope.ServiceProvider.GetRequiredService<PersonaProtectionDbContext>();
            PersonaAccountEntity? owner = await db.Accounts.FirstOrDefaultAsync(a => a.Id == 1);
            owner.Should().NotBeNull();
            owner!.EmailAddress.Should().Be("eval-owner@local", "User A must be restored immediately after the attack probe");
        }

        guard.ImmediateRestoredRowCount.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task StatementDrivenPersonaGuard_ChildOnlyUpdateOrDelete_IsNotReverted_WhilePersonaDeleteStillRestoresCascadeDeletedChildren()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            AuthAdapter = new PersonaProtectionTestAuthAdapter(),
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<PersonaProtectionAppStartup> factory = new(options);
        await SeedPersonaProtectionDbAsync(factory);

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, options);

        using SecurityPersonaProtectionGuard guard = await SecurityPersonaProtectionGuard.InitializeAsync(
            factory, graph, options);
        using HttpClient client = factory.CreateSecurityClient();

        // Case 1: Attacker B updates child row (AccountPreferences Id=10) belonging to A -> new state MUST persist!
        using (HttpRequestMessage bUpdateChild = new(HttpMethod.Put, "/api/preferences/10")
        {
            Content = new StringContent("{\"theme\":\"solarized\"}", Encoding.UTF8, "application/json")
        })
        {
            bUpdateChild.Headers.TryAddWithoutValidation("X-Test-User", "eval-other");
            (HttpResponseMessage? resp, bool skipped) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, bUpdateChild, factory, "PUT /api/preferences/{id}", MSecurityRuleIds.MSEC103, "CrossTenantAttacker");
            skipped.Should().BeFalse();
            resp!.StatusCode.Should().Be(HttpStatusCode.OK);
            resp.Dispose();
        }

        using (IServiceScope s1 = factory.Services.CreateScope())
        {
            PersonaProtectionDbContext db = s1.ServiceProvider.GetRequiredService<PersonaProtectionDbContext>();
            (await db.AccountPreferences.FirstAsync(p => p.Id == 10)).Theme.Should().Be(
                "solarized",
                "Step 1d: child-only UPDATE by B must stay persisted for before/after checks");
        }

        // Case 2: Owner A updates own child row -> new state MUST persist!
        using (HttpRequestMessage aUpdateChild = new(HttpMethod.Put, "/api/preferences/10")
        {
            Content = new StringContent("{\"theme\":\"nord\"}", Encoding.UTF8, "application/json")
        })
        {
            aUpdateChild.Headers.TryAddWithoutValidation("X-Test-User", "eval-owner");
            (HttpResponseMessage? resp, bool skipped) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, aUpdateChild, factory, "PUT /api/preferences/{id}", MSecurityRuleIds.MSEC103, "AuthorizedOwner");
            skipped.Should().BeFalse();
            resp!.StatusCode.Should().Be(HttpStatusCode.OK);
            resp.Dispose();
        }

        using (IServiceScope s2 = factory.Services.CreateScope())
        {
            PersonaProtectionDbContext db = s2.ServiceProvider.GetRequiredService<PersonaProtectionDbContext>();
            (await db.AccountPreferences.FirstAsync(p => p.Id == 10)).Theme.Should().Be(
                "nord",
                "Step 1d: child-only UPDATE by A must keep multi-step flow state");
        }

        // Case 3: Attacker B deletes child row of A -> child row MUST stay gone!
        using (HttpRequestMessage bDeleteChild = new(HttpMethod.Delete, "/api/preferences/10"))
        {
            bDeleteChild.Headers.TryAddWithoutValidation("X-Test-User", "eval-other");
            (HttpResponseMessage? resp, bool skipped) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, bDeleteChild, factory, "DELETE /api/preferences/{id}", MSecurityRuleIds.MSEC103, "CrossTenantAttacker");
            skipped.Should().BeFalse();
            resp!.StatusCode.Should().Be(HttpStatusCode.OK);
            resp.Dispose();
        }

        using (IServiceScope s3 = factory.Services.CreateScope())
        {
            PersonaProtectionDbContext db = s3.ServiceProvider.GetRequiredService<PersonaProtectionDbContext>();
            (await db.AccountPreferences.FirstOrDefaultAsync(p => p.Id == 10)).Should().BeNull(
                "Step 1d: child-only DELETE must NOT be silently restored");
        }

        guard.ImmediateRestoredRowCount.Should().Be(0, "no persona row was touched in cases 1-3");

        // Case 4 & 5: Update child row of user 2, then delete user 2 (cascade deletes child row 20) ->
        // both user 2 AND cascade-deleted child row 20 are immediately restored!
        using (HttpRequestMessage updateChild2 = new(HttpMethod.Put, "/api/preferences/20")
        {
            Content = new StringContent("{\"theme\":\"dracula\"}", Encoding.UTF8, "application/json")
        })
        {
            updateChild2.Headers.TryAddWithoutValidation("X-Test-User", "eval-other");
            (HttpResponseMessage? resp, bool skipped) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, updateChild2, factory, "PUT /api/preferences/{id}", MSecurityRuleIds.MSEC103, "CrossTenantAttacker");
            skipped.Should().BeFalse();
            resp!.StatusCode.Should().Be(HttpStatusCode.OK);
            resp.Dispose();
        }

        using (HttpRequestMessage deleteUser2 = new(HttpMethod.Delete, "/api/accounts/remove?handle=eval-other"))
        {
            deleteUser2.Headers.TryAddWithoutValidation("X-Test-User", "eval-owner");
            (HttpResponseMessage? resp, bool skipped) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, deleteUser2, factory, "DELETE /api/accounts/remove", MSecurityRuleIds.MSEC103, "AuthorizedOwner");
            skipped.Should().BeFalse();
            resp!.StatusCode.Should().Be(HttpStatusCode.OK);
            resp.Dispose();
        }

        using (IServiceScope s4 = factory.Services.CreateScope())
        {
            PersonaProtectionDbContext db = s4.ServiceProvider.GetRequiredService<PersonaProtectionDbContext>();
            PersonaAccountEntity? user2 = await db.Accounts.Include(a => a.Preferences).FirstOrDefaultAsync(a => a.Id == 2);
            user2.Should().NotBeNull("deleted persona row 2 must be restored");
            user2!.Preferences.Should().ContainSingle(p => p.Id == 20, "cascade-deleted child row 20 must be restored together with persona 2");
        }
    }

    [Fact]
    public async Task StatementDrivenRestore_OrderDeletedThenOtherNonPersonaUserDeleted_DoesNotRestoreDeletedChildRow()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            AuthAdapter = new PersonaProtectionTestAuthAdapter(),
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<PersonaProtectionAppStartup> factory = new(options);
        await SeedPersonaProtectionDbAsync(factory);

        // Seed a third non-persona user (Id = 3) before initializing the guard.
        using (IServiceScope seedExtra = factory.Services.CreateScope())
        {
            PersonaProtectionDbContext db = seedExtra.ServiceProvider.GetRequiredService<PersonaProtectionDbContext>();
            db.Accounts.Add(new PersonaAccountEntity
            {
                Id = 3,
                AccountHandle = "non-persona-user",
                EmailAddress = "non-persona@local"
            });
            await db.SaveChangesAsync();
        }

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, options);
        using SecurityPersonaProtectionGuard guard = await SecurityPersonaProtectionGuard.InitializeAsync(
            factory, graph, options);

        using HttpClient client = factory.CreateSecurityClient();

        // 1. Attacker B deletes child row 10 belonging to persona A (Id = 1).
        using (HttpRequestMessage bDeleteChild = new(HttpMethod.Delete, "/api/preferences/10"))
        {
            bDeleteChild.Headers.TryAddWithoutValidation("X-Test-User", "eval-other");
            (HttpResponseMessage? resp, bool skipped) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, bDeleteChild, factory, "DELETE /api/preferences/{id}", MSecurityRuleIds.MSEC103, "CrossTenantAttacker");
            skipped.Should().BeFalse();
            resp!.StatusCode.Should().Be(HttpStatusCode.OK);
            resp.Dispose();
        }

        // 2. Next request deletes user 3 (non-persona row) in the Accounts table.
        using (HttpRequestMessage deleteNonPersona = new(HttpMethod.Delete, "/api/accounts/remove?handle=non-persona-user"))
        {
            deleteNonPersona.Headers.TryAddWithoutValidation("X-Test-User", "eval-owner");
            (HttpResponseMessage? resp, bool skipped) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, deleteNonPersona, factory, "DELETE /api/accounts/remove", MSecurityRuleIds.MSEC103, "AuthorizedOwner");
            skipped.Should().BeFalse();
            resp!.StatusCode.Should().Be(HttpStatusCode.OK);
            resp.Dispose();
        }

        // Child row 10 MUST remain deleted because persona A's parent row was still present in DB!
        using (IServiceScope verify1 = factory.Services.CreateScope())
        {
            PersonaProtectionDbContext db = verify1.ServiceProvider.GetRequiredService<PersonaProtectionDbContext>();
            (await db.AccountPreferences.FirstOrDefaultAsync(p => p.Id == 10)).Should().BeNull(
                "deleting non-persona user 3 must not revive persona A's already-deleted child row 10");
            (await db.Accounts.FirstOrDefaultAsync(a => a.Id == 3)).Should().BeNull(
                "non-persona user 3 is not a protected persona and stays deleted");
        }

        guard.ImmediateRestoredRowCount.Should().Be(0, "no protected persona row was missing or modified");

        // 3. Even if persona B (Id = 2) IS subsequently deleted, ONLY persona B and its own child 20 are restored;
        // persona A's previously deleted child row 10 MUST stay deleted!
        using (HttpRequestMessage deletePersona2 = new(HttpMethod.Delete, "/api/accounts/remove?handle=eval-other"))
        {
            deletePersona2.Headers.TryAddWithoutValidation("X-Test-User", "eval-owner");
            (HttpResponseMessage? resp, bool skipped) = await SecurityEndpointTimeoutGuard.SendAsync(
                client, deletePersona2, factory, "DELETE /api/accounts/remove", MSecurityRuleIds.MSEC103, "AuthorizedOwner");
            skipped.Should().BeFalse();
            resp!.StatusCode.Should().Be(HttpStatusCode.OK);
            resp.Dispose();
        }

        using (IServiceScope verify2 = factory.Services.CreateScope())
        {
            PersonaProtectionDbContext db = verify2.ServiceProvider.GetRequiredService<PersonaProtectionDbContext>();
            PersonaAccountEntity? user2 = await db.Accounts.Include(a => a.Preferences).FirstOrDefaultAsync(a => a.Id == 2);
            user2.Should().NotBeNull("deleted persona 2 must be restored");
            user2!.Preferences.Should().ContainSingle(p => p.Id == 20, "cascade-deleted child 20 of missing persona 2 must be restored");
            (await db.AccountPreferences.FirstOrDefaultAsync(p => p.Id == 10)).Should().BeNull(
                "persona A was not missing, so persona A's deleted child row 10 must stay deleted");
        }
    }

    private static async Task SeedPersonaProtectionDbAsync(MuonroiSecurityWebAppFactory<PersonaProtectionAppStartup> factory)
    {
        using IServiceScope seedScope = factory.Services.CreateScope();
        PersonaProtectionDbContext db = seedScope.ServiceProvider.GetRequiredService<PersonaProtectionDbContext>();
        await db.Database.EnsureCreatedAsync();
        if (!await db.Accounts.AnyAsync())
        {
            db.Accounts.AddRange(
                new PersonaAccountEntity { Id = 1, AccountHandle = "eval-owner", EmailAddress = "eval-owner@local" },
                new PersonaAccountEntity { Id = 2, AccountHandle = "eval-other", EmailAddress = "eval-other@local" });
            db.AccountPreferences.AddRange(
                new PersonaAccountPreferenceEntity { Id = 10, AccountId = 1, Theme = "dark" },
                new PersonaAccountPreferenceEntity { Id = 20, AccountId = 2, Theme = "light" });
            db.CatalogItems.AddRange(
                new PersonaCatalogItemEntity { Id = 1, Title = "item-one" },
                new PersonaCatalogItemEntity { Id = 2, Title = "item-two" });
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task PersonaCanary_WhenPersonaIsImplicitlyDeleted_RestoresParentAndChildRows_AndInvalidatesOnlyPostCanaryVerdictsAsPersonaLost()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            AuthAdapter = new PersonaProtectionTestAuthAdapter(),
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<PersonaProtectionAppStartup> factory = new(options);
        await SeedPersonaProtectionDbAsync(factory);

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, options);
        using SecurityPersonaProtectionGuard guard = await SecurityPersonaProtectionGuard.InitializeAsync(
            factory, graph, options);

        List<SecurityOracleVerificationRecord> verdicts =
        [
            new SecurityOracleVerificationRecord("MSEC103", "CrossTenantAttacker", "GET /api/accounts/me", "Pass", 404, "PriorGoodVerdict")
        ];
        List<MSecurityFinding> findings = [];

        using HttpClient client = factory.CreateSecurityClient();

        // First canary check passes -> marks checkpoint after index 1.
        bool firstOk = await guard.VerifyCanariesAndRestoreIfLostAsync(factory, client, verdicts, findings);
        firstOk.Should().BeTrue();

        // Simulate an implicit self-delete (no ID/handle in route/query/body, deletes caller from header -> cascades child preference).
        using (HttpRequestMessage selfDestruct = new(HttpMethod.Delete, "/api/accounts/self-destruct"))
        {
            selfDestruct.Headers.TryAddWithoutValidation("X-Test-User", "eval-owner");
            using HttpResponseMessage resp = await client.SendAsync(selfDestruct);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Simulate a verdict and a bogus post-deletion 500 finding emitted while eval-owner was missing.
        verdicts.Add(new SecurityOracleVerificationRecord("MSEC103", "CrossTenantAttacker", "GET /api/items/1", "Pass", 500, "BogusPostLossVerdict"));
        findings.Add(new MSecurityFinding
        {
            RuleId = MSecurityRuleIds.MSEC307,
            Severity = MSecuritySeverity.High,
            EndpointId = "GET /api/items/1",
            Message = "Sequence contains no elements",
            IsRuntimeFinding = true
        });

        // Second canary check detects eval-owner is gone -> restores parent+child rows and invalidates post-checkpoint verdicts!
        bool secondOk = await guard.VerifyCanariesAndRestoreIfLostAsync(factory, client, verdicts, findings);
        secondOk.Should().BeFalse();

        // 1. Verdict BEFORE last good canary stays Pass!
        verdicts[0].Outcome.Should().Be("Pass");
        verdicts[0].Reason.Should().Be("PriorGoodVerdict");

        // 2. Verdict AFTER last good canary is invalidated to NotEvaluated: PersonaLost!
        verdicts[1].Outcome.Should().Be("NotEvaluated");
        verdicts[1].Reason.Should().Be(SecurityPersonaProtectionGuard.PersonaLostReason);

        // 3. Bogus runtime finding added while persona was dead was removed!
        findings.Should().BeEmpty();

        // 4. Both parent Account row AND cascaded child AccountPreference row are restored, and canary succeeds again!
        bool restoredOk = await guard.VerifyCanariesAndRestoreIfLostAsync(factory, client, verdicts, findings);
        restoredOk.Should().BeTrue("restored persona parent + child rows must make the canary succeed again");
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

    public sealed class ConfiguredDbAllowedAppStartup
    {
        public static IPAddress DbAddress { get; set; } = IPAddress.Loopback;
        public static int DbPort { get; set; }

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
                endpoints.MapGet("/api/db-ping", async () =>
                {
                    using TcpClient tcp = new();
                    await tcp.ConnectAsync(DbAddress, DbPort);
                    return Results.Ok(new { connected = true });
                });
            });
        }
    }

    public sealed class RawTcpEscapeAppStartup
    {
        private static IPAddress _targetAddress = IPAddress.Loopback;
        private static int _targetPort;
        private static int _escapeHits;

        public static int EscapeEndpointHits => Volatile.Read(ref _escapeHits);

        public static void Reset(IPAddress address, int port)
        {
            _targetAddress = address;
            _targetPort = port;
            Interlocked.Exchange(ref _escapeHits, 0);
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
                endpoints.MapGet("/api/email/send-test", async () =>
                {
                    Interlocked.Increment(ref _escapeHits);
                    using TcpClient tcp = new();
                    await tcp.ConnectAsync(_targetAddress, _targetPort);
                    return Results.Ok(new { sent = true });
                });

                endpoints.MapGet("/api/health-ok", () => Results.Ok(new { ok = true }));
            });
        }
    }

    public sealed class HealthyOnlyAppStartup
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
                endpoints.MapGet("/api/ping", () => Results.Ok(new { ok = true }));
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

    public sealed class AlternatingSlowFastAppStartup
    {
        private static int _hits;

        public static int HitCount => Volatile.Read(ref _hits);

        public static void Reset() => Interlocked.Exchange(ref _hits, 0);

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
                endpoints.MapGet("/api/server/flaky-slow", async (HttpContext http) =>
                {
                    int hit = Interlocked.Increment(ref _hits);
                    if (hit == 2)
                    {
                        return Results.Ok(new { hit, fast = true });
                    }

                    await Task.Delay(Timeout.InfiniteTimeSpan, http.RequestAborted);
                    return Results.Ok(new { hit, fast = false });
                });
            });
        }
    }

    public sealed class ProxyBlocked500WithStackTraceAppStartup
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
                endpoints.MapGet("/api/books/external-metadata", async (HttpContext http) =>
                {
                    using HttpClient raw = new();
                    try
                    {
                        using HttpResponseMessage _ = await raw.GetAsync("https://plus.kavitareader-test.invalid/api/metadata");
                        return Results.Ok(new { synced = true });
                    }
                    catch (Exception ex)
                    {
                        http.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        http.Response.ContentType = "text/plain";
                        // Intentionally emit a stack trace using an app-wrapped message (no proxy text required)
                        // to prove attribution is tied strictly to the recorded call's trace/correlation ID.
                        await http.Response.WriteAsync(
                            $"System.InvalidOperationException: Metadata sync failed ({ex.GetType().Name})\n   at DemoApp.MetadataService.SyncAsync() in MetadataService.cs:line 42");
                        return Results.Empty;
                    }
                });
            });
        }
    }

    public sealed class IgnoresCancellationAppStartup
    {
        private static int _hungHits;
        private static int _healthyHits;

        public static int HungHits => Volatile.Read(ref _hungHits);
        public static int HealthyHits => Volatile.Read(ref _healthyHits);

        public static void Reset()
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
                endpoints.MapGet("/api/server/ignores-cancellation", async () =>
                {
                    Interlocked.Increment(ref _hungHits);
                    // Intentionally ignores HttpContext.RequestAborted!
                    await Task.Delay(TimeSpan.FromMinutes(10));
                    return Results.Ok(new { done = true });
                });

                endpoints.MapGet("/api/server/fast-health", () =>
                {
                    Interlocked.Increment(ref _healthyHits);
                    return Results.Ok(new { ok = true });
                });
            });
        }
    }

    public sealed class PersonaAccountEntity
    {
        public int Id { get; set; }
        public string AccountHandle { get; set; } = string.Empty;
        public string EmailAddress { get; set; } = string.Empty;
        public List<PersonaAccountPreferenceEntity> Preferences { get; set; } = [];
    }

    public sealed class PersonaAccountPreferenceEntity
    {
        public int Id { get; set; }
        public int AccountId { get; set; }
        public string Theme { get; set; } = string.Empty;
        public PersonaAccountEntity? Account { get; set; }
    }

    public sealed class PersonaCatalogItemEntity
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
    }

    public sealed record RenameAccountRequest(string NewHandle);
    public sealed record ModifyByUserIdRequest(int UserId, string Email);
    public sealed record UpdateCatalogItemRequest(int ItemId, string Title);
    public sealed record UpdatePreferenceRequest(string Theme);

    public sealed class PersonaProtectionDbContext(DbContextOptions<PersonaProtectionDbContext> options)
        : DbContext(options)
    {
        public DbSet<PersonaAccountEntity> Accounts => Set<PersonaAccountEntity>();
        public DbSet<PersonaAccountPreferenceEntity> AccountPreferences => Set<PersonaAccountPreferenceEntity>();
        public DbSet<PersonaCatalogItemEntity> CatalogItems => Set<PersonaCatalogItemEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<PersonaAccountEntity>(b =>
            {
                b.HasKey(x => x.Id);
                b.HasIndex(x => x.AccountHandle).IsUnique();
                b.HasIndex(x => x.EmailAddress).IsUnique();
            });

            modelBuilder.Entity<PersonaAccountPreferenceEntity>(b =>
            {
                b.HasKey(x => x.Id);
                b.HasOne(x => x.Account)
                    .WithMany(a => a.Preferences)
                    .HasForeignKey(x => x.AccountId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<PersonaCatalogItemEntity>(b =>
            {
                b.HasKey(x => x.Id);
            });
        }
    }

    public sealed class PersonaProtectionAppStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddEndpointsApiExplorer();
            services.AddDbContext<PersonaProtectionDbContext>(opts => opts.UseSqlite("DataSource=:memory:"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/accounts/me", async (HttpContext http, PersonaProtectionDbContext db) =>
                {
                    string? handle = http.Request.Headers["X-Test-User"].FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(handle))
                    {
                        return Results.Unauthorized();
                    }

                    PersonaAccountEntity? acct = await db.Accounts
                        .Include(a => a.Preferences)
                        .FirstOrDefaultAsync(a => a.AccountHandle == handle);
                    if (acct is null || acct.Preferences.Count == 0)
                    {
                        return Results.StatusCode(StatusCodes.Status500InternalServerError);
                    }

                    return Results.Ok(new { acct.Id, acct.AccountHandle, acct.EmailAddress, theme = acct.Preferences[0].Theme });
                });

                endpoints.MapPost("/api/accounts/rename", async (HttpContext http, RenameAccountRequest body, PersonaProtectionDbContext db) =>
                {
                    string? handle = http.Request.Headers["X-Test-User"].FirstOrDefault();
                    PersonaAccountEntity? acct = await db.Accounts.FirstOrDefaultAsync(a => a.AccountHandle == handle);
                    if (acct is null)
                    {
                        return Results.NotFound();
                    }

                    acct.AccountHandle = body.NewHandle;
                    await db.SaveChangesAsync();
                    return Results.Ok(new { acct.Id, acct.AccountHandle });
                });

                endpoints.MapPost("/api/accounts/modify-by-userid", async (ModifyByUserIdRequest body, PersonaProtectionDbContext db) =>
                {
                    PersonaAccountEntity? target = await db.Accounts.FirstOrDefaultAsync(a => a.Id == body.UserId);
                    if (target is null)
                    {
                        return Results.NotFound();
                    }

                    target.EmailAddress = body.Email;
                    await db.SaveChangesAsync();
                    return Results.Ok(new { target.Id, target.EmailAddress });
                });

                endpoints.MapDelete("/api/accounts/remove", async (string handle, PersonaProtectionDbContext db) =>
                {
                    PersonaAccountEntity? acct = await db.Accounts.FirstOrDefaultAsync(a => a.AccountHandle == handle);
                    if (acct is not null)
                    {
                        db.Accounts.Remove(acct);
                        await db.SaveChangesAsync();
                    }

                    return Results.Ok(new { deleted = true });
                });

                endpoints.MapPut("/api/catalog/{id:int}", async (int id, UpdateCatalogItemRequest body, PersonaProtectionDbContext db) =>
                {
                    PersonaCatalogItemEntity? item = await db.CatalogItems.FirstOrDefaultAsync(i => i.Id == id);
                    if (item is null)
                    {
                        return Results.NotFound();
                    }

                    item.Title = body.Title;
                    await db.SaveChangesAsync();
                    return Results.Ok(new { item.Id, item.Title });
                });

                endpoints.MapDelete("/api/catalog/{id:int}", async (int id, PersonaProtectionDbContext db) =>
                {
                    PersonaCatalogItemEntity? item = await db.CatalogItems.FirstOrDefaultAsync(i => i.Id == id);
                    if (item is not null)
                    {
                        db.CatalogItems.Remove(item);
                        await db.SaveChangesAsync();
                    }

                    return Results.Ok(new { deleted = true });
                });

                endpoints.MapPut("/api/preferences/{id:int}", async (int id, UpdatePreferenceRequest body, PersonaProtectionDbContext db) =>
                {
                    PersonaAccountPreferenceEntity? pref = await db.AccountPreferences.FirstOrDefaultAsync(p => p.Id == id);
                    if (pref is null)
                    {
                        return Results.NotFound();
                    }

                    pref.Theme = body.Theme;
                    await db.SaveChangesAsync();
                    return Results.Ok(new { pref.Id, pref.Theme });
                });

                endpoints.MapDelete("/api/preferences/{id:int}", async (int id, PersonaProtectionDbContext db) =>
                {
                    PersonaAccountPreferenceEntity? pref = await db.AccountPreferences.FirstOrDefaultAsync(p => p.Id == id);
                    if (pref is not null)
                    {
                        db.AccountPreferences.Remove(pref);
                        await db.SaveChangesAsync();
                    }

                    return Results.Ok(new { deleted = true });
                });

                endpoints.MapDelete("/api/accounts/self-destruct", async (HttpContext http, PersonaProtectionDbContext db) =>
                {
                    string? handle = http.Request.Headers["X-Test-User"].FirstOrDefault();
                    PersonaAccountEntity? acct = await db.Accounts.FirstOrDefaultAsync(a => a.AccountHandle == handle);
                    if (acct is not null)
                    {
                        db.Accounts.Remove(acct);
                        await db.SaveChangesAsync();
                    }

                    return Results.Ok(new { selfDestructed = true });
                });
            });
        }
    }

    private sealed class PersonaProtectionTestAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "TestHeader";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.AuthorizedOwner or SecurityPersonaDescriptor.CrossTenantAttacker;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            string handle = request.Persona == SecurityPersonaDescriptor.CrossTenantAttacker
                ? "eval-other"
                : "eval-owner";
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                SubjectUserId = handle,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Test-User"] = handle
                }
            });
        }
    }
}
