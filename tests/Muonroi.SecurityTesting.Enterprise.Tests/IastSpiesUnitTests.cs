using System.Net;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Messaging.Abstractions.Contracts;
using Muonroi.Messaging.Abstractions.Events;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Iast;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class IastSpiesUnitTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8080/internal", true)]
    [InlineData("http://localhost:5000/admin", true)]
    [InlineData("http://[::1]:9000/metrics", true)]
    [InlineData("http://169.254.169.254/latest/meta-data/", true)]
    [InlineData("http://10.12.0.5/internal-api", true)]
    [InlineData("http://172.20.4.1/cluster", true)]
    [InlineData("http://192.168.1.42/router", true)]
    [InlineData("https://example.invalid/public-webhook/__MUONROI_TAINT_url__", true)]
    [InlineData("https://api.example.invalid/safe-static-endpoint", false)]
    public async Task SsrfHttpSpyHandler_BlocksAllOutboundTrafficInMemory_AndClassifiesSsrfAccurately(
        string outboundUrl,
        bool expectedMsec106)
    {
        SecurityProbeCaptureContext captureContext = new();
        SsrfHttpSpyStore store = new(captureContext);
        using SsrfHttpSpyHandler handler = new(store);
        using HttpClient client = new(handler);

        MApiSecurityEndpointNode endpoint = new() { EndpointId = "POST /api/v1/fetch" };
        using SecurityProbeCaptureScope scope = captureContext.BeginScope(endpoint, SecurityPersonaKind.AuthorizedOwner);

        using HttpResponseMessage response = await client.GetAsync(outboundUrl);

        // Must ALWAYS block in-memory with 403 without opening any real socket.
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Single(store.RecordedHits);

        if (expectedMsec106)
        {
            MSecurityFinding finding = Assert.Single(store.Findings);
            Assert.Equal(MSecurityRuleIds.MSEC106, finding.RuleId);
            Assert.Equal("POST /api/v1/fetch", finding.EndpointId);
        }
        else
        {
            Assert.Empty(store.Findings);
        }
    }

    [Fact]
    public async Task MessageRouterOutboxAndBackgroundJobSpies_DetectSensitiveSecretLeaksAsMSEC107()
    {
        SecurityProbeCaptureContext captureContext = new();
        SensitiveLeakLogSpy leakSpy = new(innerWriter: null, captureContext: captureContext);
        string canary = leakSpy.TrackSensitiveCanary("SocialSecurityNumber");

        InMemoryMessageRouterSpy messageSpy = new(captureContext, leakSpy);
        IMessageRouter<CustomerExportMessage> typedRouter = (IMessageRouter<CustomerExportMessage>)
            EnterpriseDynamicSpyBridge.CreateMessageRouterProxy(typeof(IMessageRouter<CustomerExportMessage>), messageSpy);
        IEventOutboxStore outboxSpy = (IEventOutboxStore)
            EnterpriseDynamicSpyBridge.CreateEventOutboxProxy(typeof(IEventOutboxStore), messageSpy, innerStore: null);
        InMemoryBackgroundJobSpy jobSpy = new(captureContext, leakSpy);

        MApiSecurityEndpointNode endpoint = new() { EndpointId = "POST /api/v1/customers/export" };
        using SecurityProbeCaptureScope scope = captureContext.BeginScope(endpoint, SecurityPersonaKind.AuthorizedOwner);

        await typedRouter.RouteAsync(new CustomerExportMessage("cust-1", canary), context: null!);
        await outboxSpy.AddAsync(new EventOutbox { EventName = "CustomerExported", EventContent = $"{{\"ssn\":\"{canary}\"}}" });
        _ = jobSpy.Enqueue<ICustomerExportJob>(j => j.SendAsync("cust-1", canary));

        Assert.Equal(2, messageSpy.PublishedMessages.Count);
        Assert.Single(jobSpy.ScheduledJobs);
        Assert.True(scope.HasSideEffects);

        List<MSecurityFinding> msec107 = [.. leakSpy.Findings.Where(f => f.RuleId == MSecurityRuleIds.MSEC107)];
        Assert.Contains(msec107, f => f.Message.Contains("IMessageRouter", StringComparison.Ordinal));
        Assert.Contains(msec107, f => f.Message.Contains("IBackgroundJobScheduler", StringComparison.Ordinal));
    }

    [Fact]
    public void EnterpriseSecondOrderSinkMonitors_DetectSecondOrderSqlTaint_And_LogTaint()
    {
        // 1. SQL second-order monitor backed by DbCommandTaintInterceptor
        DbCommandTaintInterceptor dbInterceptor = new();
        EnterpriseSqlSecondOrderSinkMonitor sqlMonitor = new(dbInterceptor);
        const string sqlCanary = "__MUONROI_TAINT_SECOND_ORDER_SQL__";

        sqlMonitor.RegisterCanary(sqlCanary);
        int sqlBefore = sqlMonitor.CaptureSnapshotCount();

        using Microsoft.Data.Sqlite.SqliteConnection conn = new("DataSource=:memory:");
        using Microsoft.Data.Sqlite.SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT * FROM Users WHERE Bio = '{sqlCanary}'";
        dbInterceptor.InspectCommand(cmd, Guid.NewGuid());

        string? sqlEvidence = sqlMonitor.FindTriggeredEvidenceSince(sqlBefore, sqlCanary);
        Assert.NotNull(sqlEvidence);
        Assert.Contains("SecondOrderSqlTaintDetected", sqlEvidence, StringComparison.Ordinal);
        Assert.Contains(sqlCanary, sqlEvidence, StringComparison.Ordinal);

        // 2. Log second-order monitor backed by SensitiveLeakLogSpy
        SensitiveLeakLogSpy logSpy = new();
        EnterpriseLogSecondOrderSinkMonitor logMonitor = new(logSpy);
        const string logCanary = "__MUONROI_SENSITIVE_SECOND_ORDER_LOG_991__";

        logMonitor.RegisterCanary(logCanary);
        int logBefore = logMonitor.CaptureSnapshotCount();
        logSpy.Write("AuditExporter", Microsoft.Extensions.Logging.LogLevel.Information, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, "Exported note: {Note}", logCanary);

        string? logEvidence = logMonitor.FindTriggeredEvidenceSince(logBefore, logCanary);
        Assert.NotNull(logEvidence);
        Assert.Contains("SecondOrderLogLeakDetected", logEvidence, StringComparison.Ordinal);
        Assert.Contains(logCanary, logEvidence, StringComparison.Ordinal);
    }

    private sealed record CustomerExportMessage(string CustomerId, string Ssn);

    private interface ICustomerExportJob
    {
        Task SendAsync(string customerId, string ssn);
    }
}
