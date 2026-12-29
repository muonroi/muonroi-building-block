using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.Diagnostics;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Logging.Abstractions;
using Muonroi.Messaging.Abstractions.Contracts;
using Muonroi.Messaging.Abstractions.Events;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Sandbox;
using NSubstitute;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class IastSpiesExtendedTests
{
    [Fact]
    public void SensitiveLeakLogSpy_CoversAllWriteOverloadsObjectInspectionTraceAndReset()
    {
        SecurityProbeCaptureContext captureContext = new();
        IInterceptedLogWriter innerWriter = Substitute.For<IInterceptedLogWriter>();
        ILogger enabledLogger = Substitute.For<ILogger>();
        enabledLogger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        ILogger disabledLogger = Substitute.For<ILogger>();
        disabledLogger.IsEnabled(Arg.Any<LogLevel>()).Returns(false);

        SensitiveLeakLogSpy spyWithInner = new(innerWriter, captureContext);
        string customCanary = spyWithInner.TrackSensitiveCanary("  ", "  CUSTOM_CANARY_1  ");
        Assert.Equal("CUSTOM_CANARY_1", customCanary);

        string generatedCanary = spyWithInner.TrackSensitiveCanary("credit-card.number");
        Assert.Equal("__MUONROI_SENSITIVE_CREDIT_CARD_NUMBER_991__", generatedCanary);

        // Write with innerWriter (both overloads)
        spyWithInner.Write("Cat1", LogLevel.Information, enabledLogger, "msg {Val}", generatedCanary);
        innerWriter.Received(1).Write("Cat1", LogLevel.Information, enabledLogger, "msg {Val}", Arg.Any<object?[]>());

        InvalidOperationException boom = new($"Exception leaked {customCanary}");
        spyWithInner.Write("Cat2", LogLevel.Error, enabledLogger, boom, "failed {Obj}", new object?[] { null });
        innerWriter.Received(1).Write("Cat2", LogLevel.Error, enabledLogger, boom, "failed {Obj}", Arg.Any<object?[]>());

        Assert.NotEmpty(spyWithInner.Leaks);
        SensitiveDataLeakHit firstLeak = spyWithInner.Leaks.First();
        Assert.Equal("IInterceptedLogWriter", firstLeak.SinkKind);
        Assert.False(string.IsNullOrEmpty(firstLeak.PropertyName));
        Assert.False(string.IsNullOrEmpty(firstLeak.SinkTarget));
        Assert.NotEqual(default, firstLeak.ObservedAtUtc);

        // Reset drains both leaks and findings
        spyWithInner.Reset();
        Assert.Empty(spyWithInner.Leaks);
        Assert.Empty(spyWithInner.Findings);

        // Spy WITHOUT innerWriter: enabled logger, disabled logger, null logger
        SensitiveLeakLogSpy spyNoInner = new(innerWriter: null, captureContext: null);
        string c = spyNoInner.TrackSensitiveCanary("ApiKey");
        spyNoInner.Write("NoInner", LogLevel.Information, enabledLogger, "safe", (object?[])null!);
        spyNoInner.Write("NoInner", LogLevel.Information, disabledLogger, "safe");
        spyNoInner.Write("NoInner", LogLevel.Information, null!, "safe");

        spyNoInner.Write("NoInnerEx", LogLevel.Error, enabledLogger, new Exception("err"), "safe");
        spyNoInner.Write("NoInnerEx", LogLevel.Error, disabledLogger, new Exception("err"), "safe");
        spyNoInner.Write("NoInnerEx", LogLevel.Error, null!, new Exception("err"), "safe");

        // InspectObjectValue: primitives, enums, value types, >32 enumerable items, complex object with indexer & write-only & depth > 3
        List<object?> manyItems = [.. Enumerable.Range(0, 40).Select(i => (object?)(i == 5 ? c : i))];
        DeepInspectObject deepObj = new()
        {
            Text = c,
            Child = new DeepInspectObject
            {
                Child = new DeepInspectObject
                {
                    Child = new DeepInspectObject
                    {
                        Child = new DeepInspectObject { Text = c } // depth > 3 skipped
                    }
                }
            }
        };

        spyNoInner.Write(
            "Objects",
            LogLevel.Information,
            disabledLogger,
            "inspect",
            123,
            LogLevel.Warning,
            12.34m,
            Guid.NewGuid(),
            DateTime.UtcNow,
            DateTimeOffset.UtcNow,
            TimeSpan.FromSeconds(1),
            manyItems,
            deepObj);

        Assert.NotEmpty(spyNoInner.Findings);

        // InspectSinkPayload & InspectHttpResponseBody empty/null guard
        int beforeCount = spyNoInner.Leaks.Count;
        spyNoInner.InspectSinkPayload(null, "IMessageRouter", "target");
        spyNoInner.InspectSinkPayload(string.Empty, "IMessageRouter", "target");
        spyNoInner.InspectHttpResponseBody(null, "GET /x");
        spyNoInner.InspectHttpResponseBody(string.Empty, "GET /x");
        Assert.Equal(beforeCount, spyNoInner.Leaks.Count);

        // InspectTraceSession with LineTraces, Events, and recursive Children
        MTraceNodeRecord childNode = new()
        {
            Name = "ChildNode",
            ErrorReason = $"child error {c}"
        };
        MTraceNodeRecord rootNode = new()
        {
            Name = "RootNode",
            RequestJson = "ok",
            ResponseJson = "ok",
            InputFactsJson = "ok",
            OutputFactsJson = "ok"
        };
        rootNode.LineTraces.Add(new MLineTraceRecord { Line = 10, Variable = "v", ValueJson = c, Condition = c });
        rootNode.Events.Add(new MTraceEventRecord { Message = c, PayloadJson = c });
        rootNode.Children.Add(childNode);

        MTraceSessionRecord session = new()
        {
            SessionId = "sess-1",
            TenantId = "tenant-a",
            StartedAt = DateTime.UtcNow,
            Nodes = [rootNode]
        };

        int beforeTrace = spyNoInner.Leaks.Count;
        spyNoInner.InspectTraceSession(session);
        Assert.True(spyNoInner.Leaks.Count >= beforeTrace + 5);
    }

    [Fact]
    public async Task SensitiveLeakTraceStoreSpy_CoversInnerAndFallbackModes()
    {
        SensitiveLeakLogSpy leakSpy = new();
        string canary = leakSpy.TrackSensitiveCanary("Password");

        // Fallback mode (innerStore == null)
        SensitiveLeakTraceStoreSpy fallbackStore = new(leakSpy, innerStore: null);
        Assert.Null(fallbackStore.InnerStore);

        DateTime t0 = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        MTraceSessionRecord s1 = new()
        {
            SessionId = "s1",
            TenantId = null, // uses "global"
            StartedAt = t0,
            Nodes = [new MTraceNodeRecord { Name = "N1", RequestJson = canary }]
        };
        MTraceSessionRecord s2 = new()
        {
            SessionId = "s2",
            TenantId = "tenant-a",
            StartedAt = t0.AddMinutes(5),
            Nodes = []
        };
        MTraceSessionRecord s3 = new()
        {
            SessionId = "s3",
            TenantId = "tenant-a",
            StartedAt = t0.AddHours(2),
            Nodes = []
        };

        await fallbackStore.SaveAsync(s1);
        await fallbackStore.SaveAsync(s2);
        await fallbackStore.SaveAsync(s3);

        Assert.Single(leakSpy.Findings);
        MTraceSessionRecord? loadedGlobal = (MTraceSessionRecord?)await fallbackStore.GetAsync("s1", null);
        Assert.NotNull(loadedGlobal);
        Assert.Equal("s1", loadedGlobal.SessionId);
        Assert.Null(await fallbackStore.GetAsync("missing", "tenant-a"));

        IReadOnlyList<object> queried = await fallbackStore.QueryByTenantAsync(
            "tenant-a",
            t0,
            t0.AddHours(1),
            maxResults: 10);
        Assert.Single(queried);
        Assert.Equal("s2", ((MTraceSessionRecord)queried[0]).SessionId);

        // Inner store delegation mode
        ITraceSessionStore inner = Substitute.For<ITraceSessionStore>();
        inner.GetAsync("s2", "tenant-a", Arg.Any<CancellationToken>()).Returns(s2);
        inner.QueryByTenantAsync("tenant-a", t0, t0.AddHours(3), 50, Arg.Any<CancellationToken>()).Returns([s2, s3]);

        SensitiveLeakTraceStoreSpy wrappedStore = new(leakSpy, inner);
        Assert.Same(inner, wrappedStore.InnerStore);

        await wrappedStore.SaveAsync(s2, TimeSpan.FromMinutes(5));
        await inner.Received(1).SaveAsync(s2, TimeSpan.FromMinutes(5), Arg.Any<CancellationToken>());

        object? fromInner = await wrappedStore.GetAsync("s2", "tenant-a");
        Assert.Same(s2, fromInner);

        IReadOnlyList<object> listFromInner = await wrappedStore.QueryByTenantAsync("tenant-a", t0, t0.AddHours(3), 50);
        Assert.Equal(2, listFromInner.Count);
    }

    [Fact]
    public async Task SideEffectSpies_CoverMessageRouterOutboxJobsAndLayerOracle()
    {
        SecurityProbeCaptureContext captureContext = new();
        SensitiveLeakLogSpy leakSpy = new(null, captureContext);
        Microsoft.Extensions.Logging.ILogger<InMemoryMessageRouterSpy> msgLogger =
            Substitute.For<Microsoft.Extensions.Logging.ILogger<InMemoryMessageRouterSpy>>();
        SandboxMessageRouterSpy ossMsgSpy = new();

        InMemoryMessageRouterSpy messageSpy = new(captureContext, leakSpy, msgLogger, ossMsgSpy);
        IMessageRouter<UnserializableMessage> typedRouter = (IMessageRouter<UnserializableMessage>)
            EnterpriseDynamicSpyBridge.CreateMessageRouterProxy(typeof(IMessageRouter<UnserializableMessage>), messageSpy, msgLogger);
        Assert.Equal(int.MinValue, typedRouter.Order);
        Assert.Equal("muonroi.security.message-spy", typedRouter.Code);

        IRoutingContext routingCtx = Substitute.For<IRoutingContext>();
        routingCtx.TenantId.Returns("tenant-a");
        routingCtx.CorrelationId.Returns("corr-1");

        // Unserializable object triggers catch in SerializeSafe and falls back to ToString()
        await typedRouter.RouteAsync(new UnserializableMessage(), routingCtx);
        CapturedRoutedMessage captured = Assert.Single(messageSpy.PublishedMessages);
        Assert.Equal("tenant-a", captured.TenantId);
        Assert.Equal("corr-1", captured.CorrelationId);
        Assert.Equal("fallback-string", captured.PayloadJson);
        Assert.NotEqual(default, captured.ObservedAtUtc);
        Assert.Null(captured.EndpointId);
        Assert.False(string.IsNullOrEmpty(captured.MessageType));

        // Reset drains messages
        messageSpy.Reset();
        Assert.Empty(messageSpy.PublishedMessages);

        // Outbox fallback vs inner store
        IEventOutboxStore fallbackOutbox = (IEventOutboxStore)
            EnterpriseDynamicSpyBridge.CreateEventOutboxProxy(typeof(IEventOutboxStore), messageSpy, innerStore: null);
        await fallbackOutbox.AddAsync(new EventOutbox { EventName = "Ev1", EventContent = "{}" });
        Assert.Single(fallbackOutbox.EventOutboxes);
        Assert.Equal(1, await fallbackOutbox.SaveChangesAsync());

        IEventOutboxStore innerOutbox = Substitute.For<IEventOutboxStore>();
        innerOutbox.EventOutboxes.Returns(Array.Empty<EventOutbox>().AsQueryable());
        innerOutbox.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(7);
        IEventOutboxStore wrappedOutbox = (IEventOutboxStore)
            EnterpriseDynamicSpyBridge.CreateEventOutboxProxy(typeof(IEventOutboxStore), messageSpy, innerOutbox);
        Assert.Empty(wrappedOutbox.EventOutboxes);
        await wrappedOutbox.AddAsync(new EventOutbox { EventName = "Ev2", EventContent = "{}" });
        await innerOutbox.Received(1).AddAsync(Arg.Any<EventOutbox>(), Arg.Any<CancellationToken>());
        Assert.Equal(7, await wrappedOutbox.SaveChangesAsync());

        // Background job spy: Schedule, AddOrUpdateRecurring (with & without cron), RemoveRecurring, Reset, expression edge cases
        IMLog<InMemoryBackgroundJobSpy> jobLogger = Substitute.For<IMLog<InMemoryBackgroundJobSpy>>();
        SandboxBackgroundJobSpy ossJobSpy = new();
        InMemoryBackgroundJobSpy jobSpy = new(captureContext, leakSpy, jobLogger, ossJobSpy);

        string schedId = jobSpy.Schedule<ISampleJob>(j => j.NoArgsAsync(), DateTimeOffset.UtcNow.AddMinutes(10));
        Assert.StartsWith("schedule:", schedId, StringComparison.Ordinal);

        string localArg = "hello";
        jobSpy.AddOrUpdateRecurring<ISampleJob>("rec-1", j => j.WithArgAsync(localArg), "*/5 * * * *");
        jobSpy.AddOrUpdateRecurring<ISampleJob>("rec-2", j => j.WithArgAsync(ThrowingArgHelper.ThrowNow()), "   ");
        jobSpy.RemoveRecurring("rec-1");

        // Constant null arg
        jobSpy.Enqueue<ISampleJob>(j => j.WithNullableAsync(null));

        Assert.Equal(4, jobSpy.ScheduledJobs.Count);
        CapturedBackgroundJob firstJob = jobSpy.ScheduledJobs.First();
        Assert.False(string.IsNullOrEmpty(firstJob.JobId));
        Assert.False(string.IsNullOrEmpty(firstJob.JobTypeName));
        Assert.False(string.IsNullOrEmpty(firstJob.ExpressionSummary));
        Assert.Equal(string.Empty, firstJob.ExtractedArgumentsText);
        Assert.NotEqual(default, firstJob.ObservedAtUtc);

        jobSpy.Reset();
        Assert.Empty(jobSpy.ScheduledJobs);

        // CausalChainLayerOracle with valid header, malformed header, blank header, and side effects
        CausalChainLayerOracle oracle = new();
        MApiSecurityEndpointNode ep = new() { EndpointId = "POST /api/test" };
        using SecurityProbeCaptureScope scope = captureContext.BeginScope(ep, SecurityPersonaKind.Anonymous);
        scope.RecordSqlCommand("   ", isWriteCommand: true); // ignored whitespace
        scope.RecordSqlCommand("INSERT INTO T VALUES (1)", isWriteCommand: true);
        scope.RecordPublishedMessage("   "); // ignored
        scope.RecordPublishedMessage("MsgA");
        scope.RecordScheduledJob("   "); // ignored
        scope.RecordScheduledJob("JobA");

        MCausalChain chain = new()
        {
            OriginService = "Gateway",
            OriginErrorCode = "AUTH_DENIED",
            OriginLayer = MExceptionLayer.Presentation,
            Timestamp = DateTimeOffset.UtcNow
        };
        using HttpResponseMessage respWithChain = new(HttpStatusCode.Forbidden);
        respWithChain.Headers.TryAddWithoutValidation("muonroi-causal-chain", MCausalChain.Serialize(chain));

        LayerOracleVerdict verdict = oracle.Evaluate(respWithChain, scope);
        Assert.Equal(HttpStatusCode.Forbidden, verdict.StatusCode);
        Assert.False(verdict.StoppedCleanly);
        Assert.False(verdict.Accepted2xx);
        Assert.True(verdict.HasSideEffectLeak);
        Assert.Equal(SecurityCausalChainLayer.Presentation, verdict.CausalChainLayer);
        Assert.Equal("AUTH_DENIED", verdict.CausalErrorCode);
        Assert.Contains("LeakedMessages=[MsgA]", verdict.DiagnosticEvidence, StringComparison.Ordinal);
        Assert.Contains("LeakedJobs=[JobA]", verdict.DiagnosticEvidence, StringComparison.Ordinal);
        Assert.Contains("LeakedSqlWrites=[INSERT INTO T VALUES (1)]", verdict.DiagnosticEvidence, StringComparison.Ordinal);

        // Malformed causal chain header & blank header
        using HttpResponseMessage respMalformed = new(HttpStatusCode.Unauthorized);
        respMalformed.Headers.TryAddWithoutValidation("muonroi-causal-chain", "not-valid-base64!!!");
        LayerOracleVerdict malformedVerdict = oracle.Evaluate(respMalformed, scope);
        Assert.Null(malformedVerdict.CausalChainLayer);

        using HttpResponseMessage respBlankHeader = new(HttpStatusCode.OK);
        respBlankHeader.Headers.TryAddWithoutValidation("muonroi-causal-chain", "   ");
        LayerOracleVerdict okVerdict = oracle.Evaluate(respBlankHeader, scope);
        Assert.True(okVerdict.Accepted2xx);

        // Double dispose on scope is safe
        scope.Dispose();
        scope.Dispose();
    }

    [Fact]
    public async Task DbCommandTaintInterceptor_AndBridge_CoverAllOverloadsAndEdgeCases()
    {
        // Null capture context: ShouldProcessGlobalDiagnosticEvent == true
        DbCommandTaintInterceptor standaloneInterceptor = new(captureContext: null);
        Assert.True(standaloneInterceptor.ShouldProcessGlobalDiagnosticEvent);

        Assert.Equal("__MUONROI_TAINT_input__", DbCommandTaintInterceptor.CreateCanary("  "));
        Assert.Equal("__MUONROI_TAINT_user_name_1__", DbCommandTaintInterceptor.CreateCanary("user-name.1"));

        // Null command & empty SQL ignored
        standaloneInterceptor.InspectCommand(null, Guid.NewGuid());
        using SqliteCommand emptyCmd = new("   ");
        standaloneInterceptor.InspectCommand(emptyCmd, Guid.Empty);
        Assert.Empty(standaloneInterceptor.Observations);

        // Duplicate commandId deduplicated
        Guid dupId = Guid.NewGuid();
        using SqliteCommand selectCmd = new("SELECT 1");
        standaloneInterceptor.InspectCommand(selectCmd, dupId);
        standaloneInterceptor.InspectCommand(selectCmd, dupId);
        Assert.Single(standaloneInterceptor.Observations);

        // Raw taint with closing __ vs without closing __
        using SqliteCommand taintClosed = new("UPDATE Orders SET Note = '__MUONROI_TAINT_note__'");
        standaloneInterceptor.InspectCommand(taintClosed, Guid.Empty);

        using SqliteCommand taintUnclosed = new("DELETE FROM Orders WHERE Note = '__MUONROI_TAINT_unclosed_very_long_token_without_ending_underscores_1234567890'");
        standaloneInterceptor.InspectCommand(taintUnclosed, Guid.Empty);

        using SqliteCommand mergeCmd = new("MERGE INTO T USING S ON T.Id = S.Id");
        standaloneInterceptor.InspectCommand(mergeCmd, Guid.Empty);
        using SqliteCommand replaceCmd = new("REPLACE INTO T VALUES (1)");
        standaloneInterceptor.InspectCommand(replaceCmd, Guid.Empty);

        Assert.Equal(5, standaloneInterceptor.Observations.Count);
        SqlCommandObservation obs = standaloneInterceptor.Observations.Last();
        Assert.True(obs.IsWriteCommand);
        Assert.False(obs.ContainsRawTaint);
        Assert.Null(obs.EndpointId);
        Assert.NotEqual(default, obs.ObservedAtUtc);
        Assert.Equal(2, standaloneInterceptor.Findings.Count);
        Assert.All(standaloneInterceptor.Findings, f => Assert.Equal("db-command-sink", f.EndpointId));

        // Reset drains both observations and findings
        standaloneInterceptor.Reset();
        Assert.Empty(standaloneInterceptor.Observations);
        Assert.Empty(standaloneInterceptor.Findings);

        // > 8192 commandIds clears internal dedup dictionary
        for (int i = 0; i <= 8193; i++)
        {
            standaloneInterceptor.InspectCommand(selectCmd, Guid.NewGuid());
        }
        standaloneInterceptor.Reset();

        // Exercise all 6 DbCommandInterceptor overrides (Reader/NonQuery/Scalar Sync + Async) via real SQLite EF Core
        await using SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();
        DbContextOptions<SimpleSqliteDbContext> dbOpts = new DbContextOptionsBuilder<SimpleSqliteDbContext>()
            .UseSqlite(conn)
            .AddInterceptors(standaloneInterceptor)
            .Options;

        await using SimpleSqliteDbContext db = new(dbOpts);
        await db.Database.EnsureCreatedAsync();

        // Sync & Async NonQuery, Reader, Scalar
        _ = db.Database.ExecuteSqlRaw("INSERT INTO Items (Name) VALUES ('sync1')");
        _ = await db.Database.ExecuteSqlRawAsync("INSERT INTO Items (Name) VALUES ('async1')");
        _ = db.Items.ToList();
        _ = await db.Items.ToListAsync();

        // ScalarExecuting & ScalarExecutingAsync directly via DbCommandInterceptor with CommandEventData
        await using DbCommand scalarCmd = conn.CreateCommand();
        scalarCmd.CommandText = "SELECT COUNT(*) FROM Items";
        CommandEventData dummyEventData = CreateDummyCommandEventData(scalarCmd, Guid.NewGuid());
        _ = standaloneInterceptor.ScalarExecuting(scalarCmd, dummyEventData, default);
        _ = await standaloneInterceptor.ScalarExecutingAsync(scalarCmd, dummyEventData, default);
        _ = standaloneInterceptor.ReaderExecuting(scalarCmd, CreateDummyCommandEventData(scalarCmd, Guid.NewGuid()), default);
        _ = await standaloneInterceptor.ReaderExecutingAsync(scalarCmd, CreateDummyCommandEventData(scalarCmd, Guid.NewGuid()), default);
        _ = standaloneInterceptor.NonQueryExecuting(scalarCmd, CreateDummyCommandEventData(scalarCmd, Guid.NewGuid()), default);
        _ = await standaloneInterceptor.NonQueryExecutingAsync(scalarCmd, CreateDummyCommandEventData(scalarCmd, Guid.NewGuid()), default);

        // EfDiagnosticTaintBridge direct observer methods
        SecurityProbeCaptureContext ctx = new();
        DbCommandTaintInterceptor ctxInterceptor = new(ctx);
        Assert.False(ctxInterceptor.ShouldProcessGlobalDiagnosticEvent);

        using EfDiagnosticTaintBridge bridge = new(ctxInterceptor);
        bridge.OnCompleted();
        bridge.OnError(new InvalidOperationException("diagnostic error"));
        bridge.OnNext(new KeyValuePair<string, object?>("Other.Event", null));

        // While ambient scope is inactive, CommandExecuting is ignored
        bridge.OnNext(new KeyValuePair<string, object?>(
            "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting",
            CreateDummyCommandEventData(taintClosed, Guid.NewGuid())));
        Assert.Empty(ctxInterceptor.Observations);

        // While ambient scope is active, CommandExecuting IS forwarded
        using (ctx.BeginScope(new MApiSecurityEndpointNode { EndpointId = "POST /api/bridge" }, SecurityPersonaKind.AuthorizedOwner))
        {
            Assert.True(ctxInterceptor.ShouldProcessGlobalDiagnosticEvent);
            bridge.OnNext(new KeyValuePair<string, object?>(
                "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting",
                CreateDummyCommandEventData(taintClosed, Guid.NewGuid())));
        }

        Assert.Single(ctxInterceptor.Observations);
        bridge.Dispose();
        bridge.Dispose(); // second dispose covers null _rootSubscription
    }

    [Theory]
    [InlineData("http://metadata.google.internal/computeMetadata/v1/", true)]
    [InlineData("http://100.100.100.200/latest/meta-data/", true)]
    [InlineData("http://[fd00:ec2::254]/latest/meta-data/", true)]
    [InlineData("http://0.0.0.0/internal", true)]
    [InlineData("http://169.254.1.5/link-local", true)]
    [InlineData("http://127.0.0.2/loopback", true)]
    [InlineData("http://0.1.2.3/zero-net", true)]
    [InlineData("http://[::ffff:10.0.0.5]/mapped", true)]
    [InlineData("http://[fe80::1]/v6-link-local", true)]
    [InlineData("http://[fc00::1]/v6-ula", true)]
    [InlineData("http://[fd12:3456::1]/v6-ula", true)]
    [InlineData("http://[2001:4860:4860::8888]/v6-public", false)]
    [InlineData("http://8.8.8.8/public", false)]
    [InlineData("http://172.15.0.1/public-below-172-16", false)]
    [InlineData("http://172.32.0.1/public-above-172-31", false)]
    [InlineData("http://192.167.0.1/public", false)]
    [InlineData("file:///etc/passwd", false)]
    public async Task SsrfHttpSpyHandler_CoversAllIpAndUriClassificationBranches(string url, bool expectedSsrf)
    {
        SandboxOutboundHttpSpy ossSpy = new();
        SsrfHttpSpyStore store = new(captureContext: null, ossHttpSpy: ossSpy);
        using SsrfHttpSpyHandler handler = new(store);
        using HttpClient client = new(handler);

        using HttpResponseMessage response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        SsrfSinkHit hit = Assert.Single(handler.RecordedHits);
        Assert.Equal("GET", hit.Method);
        Assert.Equal(expectedSsrf, hit.TriggeredSsrfRule);
        Assert.Null(hit.EndpointId);
        Assert.NotEqual(default, hit.ObservedAtUtc);

        if (expectedSsrf)
        {
            MSecurityFinding finding = Assert.Single(handler.Findings);
            Assert.Equal("outbound-http-sink", finding.EndpointId);
            Assert.NotNull(hit.ViolationReason);
        }
        else
        {
            Assert.Empty(handler.Findings);
            Assert.Null(hit.ViolationReason);
        }

        store.Reset();
        Assert.Empty(store.RecordedHits);
        Assert.Empty(store.Findings);
    }

    [Fact]
    public void SsrfHttpSpyHandler_DefaultCtorAndRelativeOrNullUris()
    {
        using SsrfHttpSpyHandler defaultHandler = new();
        Assert.Empty(defaultHandler.RecordedHits);
        Assert.Empty(defaultHandler.Findings);

        SsrfHttpSpyStore store = new();
        using HttpRequestMessage nullUriReq = new(HttpMethod.Get, (Uri?)null);
        store.RecordOutboundRequest(nullUriReq);

        using HttpRequestMessage relUriReq = new(HttpMethod.Post, new Uri("/relative/path", UriKind.Relative));
        store.RecordOutboundRequest(relUriReq);

        Assert.Equal(2, store.RecordedHits.Count);
        Assert.Empty(store.Findings);
    }

    private static CommandEventData CreateDummyCommandEventData(DbCommand command, Guid commandId)
    {
        ILoggingOptions loggingOptions = Substitute.For<ILoggingOptions>();
        EventDefinitionBase eventDef = new EventDefinition<string>(
            loggingOptions,
            RelationalEventId.CommandExecuting,
            LogLevel.Debug,
            "CommandExecuting",
            _ => (_, _, _) => { });

        DbConnection connection = command.Connection ?? new SqliteConnection("DataSource=:memory:");
        return new CommandEventData(
            eventDefinition: eventDef,
            messageGenerator: (_, _) => string.Empty,
            connection: connection,
            command: command,
            context: null,
            executeMethod: DbCommandMethod.ExecuteScalar,
            commandId: commandId,
            connectionId: Guid.NewGuid(),
            async: false,
            logParameterValues: false,
            startTime: DateTimeOffset.UtcNow,
            commandSource: CommandSource.FromSqlQuery);
    }

    private sealed class DeepInspectObject
    {
        public string? Text { get; set; }
        public DeepInspectObject? Child { get; set; }
        public string WriteOnly { set => _ = value; }
        public string this[int i] => i.ToString();
        public override string ToString() => Text ?? "deep";
    }

    private sealed class UnserializableMessage
    {
        public string Explode => throw new InvalidOperationException("Cannot serialize");
        public override string ToString() => "fallback-string";
    }

    private interface ISampleJob
    {
        Task NoArgsAsync();
        Task WithArgAsync(string value);
        Task WithNullableAsync(string? value);
    }

    private static class ThrowingArgHelper
    {
        public static string ThrowNow() => throw new InvalidOperationException("Cannot evaluate closure");
    }

    private sealed class SimpleItem
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class SimpleSqliteDbContext(DbContextOptions<SimpleSqliteDbContext> options) : DbContext(options)
    {
        public DbSet<SimpleItem> Items => Set<SimpleItem>();
    }
}
