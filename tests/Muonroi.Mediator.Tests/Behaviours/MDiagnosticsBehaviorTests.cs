using System.Collections;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Muonroi.Logging.Exceptions;

namespace Muonroi.Mediator.Tests.Behaviours;

public sealed class MDiagnosticsBehaviorTests
{
    [Fact]
    public async Task Handle_WhenTracingOff_ShouldOnlyInvokeNext()
    {
        TestTraceContext traceContext = new();
        TestTraceSessionStore store = new();
        MDiagnosticsBehavior<TestRequest, string> sut = new(
            new TestLog<MDiagnosticsBehavior<TestRequest, string>>(),
            traceContext,
            store,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() });

        string result = await sut.Handle(new TestRequest("hello"), () => Task.FromResult("ok"), CancellationToken.None);

        result.Should().Be("ok");
        traceContext.BeginCalls.Should().Be(0);
        store.Saved.Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_WhenTracingEnabled_ShouldCaptureAndPersistSession()
    {
        TestTraceContext traceContext = new();
        TestTraceSessionStore store = new();
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers["X-Muonroi-Trace"] = "deep";

        MDiagnosticsBehavior<TestRequest, string> sut = new(
            new TestLog<MDiagnosticsBehavior<TestRequest, string>>(),
            traceContext,
            store,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = httpContext });

        string result = await sut.Handle(new TestRequest("hello"), () => Task.FromResult("ok"), CancellationToken.None);

        result.Should().Be("ok");
        traceContext.BeginCalls.Should().Be(1);
        traceContext.Session.RecordedMessages.Should().Contain("Request body captured");
        traceContext.Session.RecordedMessages.Should().Contain("Response body captured");
        store.Saved.Should().ContainSingle();
    }

    [Fact]
    public async Task Handle_WhenNextThrows_ShouldMarkSessionFailed_AndPersist()
    {
        TestTraceContext traceContext = new();
        TestTraceSessionStore store = new();
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers["X-Muonroi-Trace"] = "true";

        MDiagnosticsBehavior<TestRequest, string> sut = new(
            new TestLog<MDiagnosticsBehavior<TestRequest, string>>(),
            traceContext,
            store,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = httpContext });

        Func<Task> action = async () => await sut.Handle(
            new TestRequest("hello"),
            () => throw new InvalidOperationException("boom"),
            CancellationToken.None);

        await action.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("boom");
        traceContext.Session.FailedReason.Should().Be("boom");
        store.Saved.Should().ContainSingle();
    }

    [Fact]
    public async Task Handle_WhenClassMarkedMTraceSensitive_ShouldRedactRequestAndResponseBodies()
    {
        TestTraceContext traceContext = new();
        TestTraceSessionStore store = new();
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers["X-Muonroi-Trace"] = "deep";

        MDiagnosticsBehavior<ClassSensitiveRequest, ClassSensitiveResponse> sut = new(
            new TestLog<MDiagnosticsBehavior<ClassSensitiveRequest, ClassSensitiveResponse>>(),
            traceContext,
            store,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = httpContext },
            new FakeHostEnvironment("Development"));

        ClassSensitiveResponse response = await sut.Handle(
            new ClassSensitiveRequest("top-secret-password"),
            () => Task.FromResult(new ClassSensitiveResponse("jwt-secret-token")),
            CancellationToken.None);

        response.Token.Should().Be("jwt-secret-token");
        traceContext.Session.RecordedMessages.Should().Contain("Request body redacted (Sensitive)");
        traceContext.Session.RecordedMessages.Should().Contain("Response body redacted (Sensitive)");
        traceContext.Session.RecordedEntries.Should().AllSatisfy(e => e.Payload.Should().BeNull());
    }

    [Fact]
    public async Task Handle_WhenPropertyMarkedMTraceSensitive_ShouldRedactSensitivePropertyAndPreserveNonSensitiveFields()
    {
        TestTraceContext traceContext = new();
        TestTraceSessionStore store = new();
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers["X-Muonroi-Trace"] = "deep";

        MDiagnosticsBehavior<PropertySensitiveRequest, PropertySensitiveResponse> sut = new(
            new TestLog<MDiagnosticsBehavior<PropertySensitiveRequest, PropertySensitiveResponse>>(),
            traceContext,
            store,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = httpContext },
            new FakeHostEnvironment("Development"));

        PropertySensitiveRequest request = new()
        {
            Username = "alice",
            Password = "super-secret-password",
            Nested = new NestedCredentialsDto
            {
                Label = "primary-key",
                ApiKey = "sk-live-9999"
            }
        };

        PropertySensitiveResponse response = await sut.Handle(
            request,
            () => Task.FromResult(new PropertySensitiveResponse("alice", "refresh-token-xyz")),
            CancellationToken.None);

        response.RefreshToken.Should().Be("refresh-token-xyz");

        object? capturedRequest = traceContext.Session.RecordedEntries
            .Single(e => e.Message == "Request body captured").Payload;
        IDictionary<string, object?> reqMap = capturedRequest.Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
        reqMap["Username"].Should().Be("alice");
        reqMap["Password"].Should().Be("[REDACTED]");
        IDictionary<string, object?> nestedMap = reqMap["Nested"].Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
        nestedMap["Label"].Should().Be("primary-key");
        nestedMap["ApiKey"].Should().Be("[REDACTED]");

        object? capturedResponse = traceContext.Session.RecordedEntries
            .Single(e => e.Message == "Response body captured").Payload;
        IDictionary<string, object?> respMap = capturedResponse.Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
        respMap["Username"].Should().Be("alice");
        respMap["RefreshToken"].Should().Be("[REDACTED]");
    }

    [Fact]
    public async Task Handle_ExternalTraceHeaderInProduction_ShouldIgnoreByDefault_AndHonorInDevelopmentOrExplicitOptIn()
    {
        DefaultHttpContext prodHttpContext = new();
        prodHttpContext.Request.Headers["X-Muonroi-Trace"] = "deep";

        // 1. Production + default options (AllowExternalTraceHeaderInNonDevelopment == false) -> ignored
        TestTraceContext prodTraceContext = new();
        TestTraceSessionStore prodStore = new();
        MDiagnosticsBehavior<TestRequest, string> prodSut = new(
            new TestLog<MDiagnosticsBehavior<TestRequest, string>>(),
            prodTraceContext,
            prodStore,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = prodHttpContext },
            new FakeHostEnvironment("Production"),
            new MDiagnosticsSecurityOptions { AllowExternalTraceHeaderInNonDevelopment = false });

        string prodResult = await prodSut.Handle(new TestRequest("hello"), () => Task.FromResult("ok"), CancellationToken.None);

        prodResult.Should().Be("ok");
        prodTraceContext.BeginCalls.Should().Be(0);
        prodStore.Saved.Should().BeEmpty();

        // 2. Development + default options -> honored
        TestTraceContext devTraceContext = new();
        TestTraceSessionStore devStore = new();
        MDiagnosticsBehavior<TestRequest, string> devSut = new(
            new TestLog<MDiagnosticsBehavior<TestRequest, string>>(),
            devTraceContext,
            devStore,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = prodHttpContext },
            new FakeHostEnvironment("Development"),
            new MDiagnosticsSecurityOptions());

        await devSut.Handle(new TestRequest("hello"), () => Task.FromResult("ok"), CancellationToken.None);

        devTraceContext.BeginCalls.Should().Be(1);
        devTraceContext.Session.IsLineTraceEnabled.Should().BeTrue();
        devStore.Saved.Should().ContainSingle();

        // 3. Production + explicit AllowExternalTraceHeaderInNonDevelopment = true -> honored
        TestTraceContext optInTraceContext = new();
        TestTraceSessionStore optInStore = new();
        MDiagnosticsBehavior<TestRequest, string> optInSut = new(
            new TestLog<MDiagnosticsBehavior<TestRequest, string>>(),
            optInTraceContext,
            optInStore,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = prodHttpContext },
            new FakeHostEnvironment("Production"),
            new MDiagnosticsSecurityOptions { AllowExternalTraceHeaderInNonDevelopment = true });

        await optInSut.Handle(new TestRequest("hello"), () => Task.FromResult("ok"), CancellationToken.None);

        optInTraceContext.BeginCalls.Should().Be(1);
        optInStore.Saved.Should().ContainSingle();
    }

    [Fact]
    public async Task Handle_WhenTracingOffOrUnknownOrMissingHttpContextOrProductionWithNullOptions_ShouldRunLevel0()
    {
        using MSlowCallMonitor slowCallMonitor = new(
            Microsoft.Extensions.Options.Options.Create(new MLogBoundaryOptions { SlowCallThreshold = null }));

        // 1. Header = "off"
        DefaultHttpContext offHttp = new();
        offHttp.Request.Headers["X-Muonroi-Trace"] = "off";
        TestTraceContext tc1 = new();
        TestTraceSessionStore store1 = new();
        MDiagnosticsBehavior<TestRequest, string> offSut = new(
            new TestLog<MDiagnosticsBehavior<TestRequest, string>>(),
            tc1,
            store1,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = offHttp },
            slowCalls: slowCallMonitor);

        (await offSut.Handle(new TestRequest("a"), () => Task.FromResult("ok"), CancellationToken.None)).Should().Be("ok");
        tc1.BeginCalls.Should().Be(0);

        // 2. Header = "unknown"
        DefaultHttpContext unknownHttp = new();
        unknownHttp.Request.Headers["X-Muonroi-Trace"] = "unknown";
        MDiagnosticsBehavior<TestRequest, string> unknownSut = new(
            new TestLog<MDiagnosticsBehavior<TestRequest, string>>(),
            tc1,
            store1,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = unknownHttp });

        (await unknownSut.Handle(new TestRequest("b"), () => Task.FromResult("ok"), CancellationToken.None)).Should().Be("ok");
        tc1.BeginCalls.Should().Be(0);

        // 3. Null HttpContextAccessor AND HttpContext == null
        MDiagnosticsBehavior<TestRequest, string> nullAccessorSut = new(
            new TestLog<MDiagnosticsBehavior<TestRequest, string>>(),
            tc1,
            store1,
            CreateAccessor(),
            httpContextAccessor: null);
        (await nullAccessorSut.Handle(new TestRequest("c"), () => Task.FromResult("ok"), CancellationToken.None)).Should().Be("ok");

        MDiagnosticsBehavior<TestRequest, string> nullHttpCtxSut = new(
            new TestLog<MDiagnosticsBehavior<TestRequest, string>>(),
            tc1,
            store1,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = null });
        (await nullHttpCtxSut.Handle(new TestRequest("d"), () => Task.FromResult("ok"), CancellationToken.None)).Should().Be("ok");

        // 4. Production + null options
        DefaultHttpContext deepHttp = new();
        deepHttp.Request.Headers["X-Muonroi-Trace"] = "deep";
        MDiagnosticsBehavior<TestRequest, string> prodNullOptsSut = new(
            new TestLog<MDiagnosticsBehavior<TestRequest, string>>(),
            tc1,
            store1,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = deepHttp },
            new FakeHostEnvironment("Production"),
            options: null);
        (await prodNullOptsSut.Handle(new TestRequest("e"), () => Task.FromResult("ok"), CancellationToken.None)).Should().Be("ok");
        tc1.BeginCalls.Should().Be(0);

        // 5. Level 0 when next throws
        Func<Task> throwing = () => offSut.Handle(
            new TestRequest("err"),
            () => throw new InvalidOperationException("level0-boom"),
            CancellationToken.None);
        await throwing.Should().ThrowAsync<InvalidOperationException>().WithMessage("level0-boom");
    }

    [Fact]
    public async Task Handle_WhenPolymorphicRequestOrResponseIsSensitiveOrNull_ShouldRedactOrSanitizeNull()
    {
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers["X-Muonroi-Trace"] = "deep";

        // 1. Polymorphic sensitive request & response (base type IRequest<object?> / object? not sensitive, runtime type IS sensitive)
        TestTraceContext tc1 = new();
        TestTraceSessionStore store1 = new();
        MDiagnosticsBehavior<IRequest<object?>, object?> polySut = new(
            new TestLog<MDiagnosticsBehavior<IRequest<object?>, object?>>(),
            tc1,
            store1,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = httpContext },
            new FakeHostEnvironment("Development"));

        object? polyResult = await polySut.Handle(
            new PolymorphicSensitiveRequest("s"),
            () => Task.FromResult<object?>(new ClassSensitiveResponse("t")),
            CancellationToken.None);

        polyResult.Should().BeOfType<ClassSensitiveResponse>();
        tc1.Session.RecordedMessages.Should().Contain("Request body redacted (Sensitive)");
        tc1.Session.RecordedMessages.Should().Contain("Response body redacted (Sensitive)");

        // 2. Null request and null response -> SanitizePayload(null) returns null
        TestTraceContext tc2 = new();
        TestTraceSessionStore store2 = new();
        MDiagnosticsBehavior<IRequest<object?>, object?> nullSut = new(
            new TestLog<MDiagnosticsBehavior<IRequest<object?>, object?>>(),
            tc2,
            store2,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = httpContext },
            new FakeHostEnvironment("Development"));

        object? nullResult = await nullSut.Handle(
            null!,
            () => Task.FromResult<object?>(null),
            CancellationToken.None);

        nullResult.Should().BeNull();
        tc2.Session.RecordedEntries.Single(e => e.Message == "Request body captured").Payload.Should().BeNull();
        tc2.Session.RecordedEntries.Single(e => e.Message == "Response body captured").Payload.Should().BeNull();
    }

    [Fact]
    public async Task Handle_SanitizePayload_CoversDictionariesEnumerablesCyclesDepthStructEmptyAndUnreadableProperties()
    {
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers["X-Muonroi-Trace"] = "deep";

        TestTraceContext traceContext = new();
        TestTraceSessionStore store = new();
        MDiagnosticsBehavior<ComplexPayloadRequest, object?> sut = new(
            new TestLog<MDiagnosticsBehavior<ComplexPayloadRequest, object?>>(),
            traceContext,
            store,
            CreateAccessor(),
            new HttpContextAccessor { HttpContext = httpContext },
            new FakeHostEnvironment("Development"));

        // Circular reference
        CycleNode cycle = new() { Name = "root" };
        cycle.Next = cycle;

        // Depth > MaxSanitizeDepth (7 levels deep with sensitive leaf at bottom)
        DepthNode deep = new()
        {
            Child = new DepthNode
            {
                Child = new DepthNode
                {
                    Child = new DepthNode
                    {
                        Child = new DepthNode
                        {
                            Child = new DepthNode
                            {
                                Child = new DepthNode { Secret = "too-deep" }
                            }
                        }
                    }
                }
            }
        };

        // Dictionary with sensitive entry, non-sensitive entry, null value, and a key whose ToString() returns null
        Hashtable sensitiveDict = new()
        {
            ["secret"] = new ClassSensitiveResponse("hidden"),
            ["plain"] = "visible",
            ["empty"] = null,
            [new NullToStringKey()] = "null-key-val"
        };

        Dictionary<string, object?> cleanDict = new()
        {
            ["a"] = "1",
            ["b"] = null
        };

        List<object?> sensitiveList = [new ClassSensitiveResponse("list-secret"), "plain-item", null];
        List<object?> cleanList = ["x", "y", null];

        ComplexPayloadRequest request = new()
        {
            DynamicSensitive = new ClassSensitiveResponse("dyn-secret"),
            SensitiveStruct = new SensitiveStructDto("alice", "struct-secret"),
            CleanStruct = new CleanStructDto("bob"),
            Cycle = cycle,
            Deep = deep,
            SensitiveDict = sensitiveDict,
            CleanDict = cleanDict,
            SensitiveList = sensitiveList,
            CleanList = cleanList,
            EmptyObject = new EmptyDto(),
            NullProp = null,
            WriteOnlyProp = "ignored"
        };

        await sut.Handle(
            request,
            () => Task.FromResult<object?>(new CleanListResponse { Items = ["a", "b"] }),
            CancellationToken.None);

        object? capturedRequest = traceContext.Session.RecordedEntries
            .Single(e => e.Message == "Request body captured").Payload;
        IDictionary<string, object?> map = capturedRequest.Should().BeAssignableTo<IDictionary<string, object?>>().Subject;

        map["DynamicSensitive"].Should().Be("[REDACTED]");
        map["SensitiveStruct"].Should().BeAssignableTo<IDictionary<string, object?>>()
            .Which["Secret"].Should().Be("[REDACTED]");
        map["CleanStruct"].Should().BeOfType<CleanStructDto>();
        map["Cycle"].Should().BeSameAs(cycle);
        // Depths 1..5 sanitize each DepthNode into a dictionary; depth 6 stops recursion and preserves the node
        IDictionary<string, object?> level1 = map["Deep"].Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
        level1["Secret"].Should().Be("[REDACTED]");
        IDictionary<string, object?> level5 = (IDictionary<string, object?>)((IDictionary<string, object?>)((IDictionary<string, object?>)((IDictionary<string, object?>)level1["Child"]!)["Child"]!)["Child"]!)["Child"]!;
        level5["Child"].Should().BeOfType<DepthNode>();
        map["CleanDict"].Should().BeSameAs(cleanDict);
        map["CleanList"].Should().BeSameAs(cleanList);
        map["EmptyObject"].Should().BeOfType<EmptyDto>();
        map["NullProp"].Should().BeNull();
        map.Should().NotContainKey("ThrowingProp");
        map.Should().NotContainKey("WriteOnlyProp");
        map.Should().NotContainKey("Item");

        IDictionary<string, object?> redactedDict = map["SensitiveDict"].Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
        redactedDict["secret"].Should().Be("[REDACTED]");
        redactedDict["plain"].Should().Be("visible");
        redactedDict["empty"].Should().BeNull();
        redactedDict[string.Empty].Should().Be("null-key-val");

        IList<object?> redactedList = map["SensitiveList"].Should().BeAssignableTo<IList<object?>>().Subject;
        redactedList[0].Should().Be("[REDACTED]");
        redactedList[1].Should().Be("plain-item");
        redactedList[2].Should().BeNull();
    }

    private static ISystemExecutionContextAccessor CreateAccessor()
    {
        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext("tenant-a", "user-a", "alice", "corr-1", null, null, true, [], "tests"));
        return accessor;
    }

    private sealed record TestRequest(string Value) : IRequest<string>;

    [MTraceSensitive]
    private sealed record ClassSensitiveRequest(string Secret) : IRequest<ClassSensitiveResponse>;

    [MTraceSensitive]
    private sealed record ClassSensitiveResponse(string Token);

    private sealed class PropertySensitiveRequest : IRequest<PropertySensitiveResponse>
    {
        public string Username { get; init; } = string.Empty;

        [MTraceSensitive]
        public string Password { get; init; } = string.Empty;

        public NestedCredentialsDto? Nested { get; init; }
    }

    private sealed class NestedCredentialsDto
    {
        public string Label { get; init; } = string.Empty;

        [MTraceSensitive]
        public string ApiKey { get; init; } = string.Empty;
    }

    private sealed record PropertySensitiveResponse(
        string Username,
        [MTraceSensitive] string RefreshToken);

    [MTraceSensitive]
    private sealed record PolymorphicSensitiveRequest(string Secret) : IRequest<object?>;

    private sealed class ComplexPayloadRequest : IRequest<object?>
    {
        public object? DynamicSensitive { get; init; }
        public SensitiveStructDto SensitiveStruct { get; init; }
        public CleanStructDto CleanStruct { get; init; }
        public CycleNode? Cycle { get; init; }
        public DepthNode? Deep { get; init; }
        public IDictionary? SensitiveDict { get; init; }
        public IDictionary? CleanDict { get; init; }
        public IList<object?>? SensitiveList { get; init; }
        public IList<object?>? CleanList { get; init; }
        public EmptyDto? EmptyObject { get; init; }
        public string? NullProp { get; init; }
        public string ThrowingProp => throw new InvalidOperationException("unreadable");
        public string WriteOnlyProp { set { _ = value; } }
        public string this[int index] => index.ToString();
    }

    private readonly record struct SensitiveStructDto(string Name, [MTraceSensitive] string Secret);
    private readonly record struct CleanStructDto(string Name);

    private sealed class CycleNode
    {
        public string Name { get; set; } = string.Empty;
        public CycleNode? Next { get; set; }
    }

    private sealed class DepthNode
    {
        public DepthNode? Child { get; set; }
        [MTraceSensitive]
        public string? Secret { get; set; }
    }

    private sealed class EmptyDto;

    private sealed class CleanListResponse
    {
        public List<string> Items { get; init; } = [];
    }

    private sealed class NullToStringKey
    {
        public override string? ToString() => null;
    }

    private sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Muonroi.Mediator.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class TestTraceContext : IMTraceContext
    {
        public int BeginCalls { get; private set; }
        public TestTraceSession Session { get; } = new();
        public ITraceSession? Current => Session;

        public IDisposable Begin(string sessionId, string? tenantId, string? userId, bool lineTraceEnabled = false)
        {
            BeginCalls++;
            Session.SessionIdValue = sessionId;
            Session.TenantIdValue = tenantId;
            Session.UserIdValue = userId;
            Session.LineTraceEnabledValue = lineTraceEnabled;
            return new DisposeAction(() => { });
        }
    }

    private sealed class TestTraceSessionStore : ITraceSessionStore
    {
        public List<MTraceSessionRecord> Saved { get; } = [];
        public Task SaveAsync(MTraceSessionRecord session, TimeSpan? ttl = null, CancellationToken ct = default)
        {
            Saved.Add(session);
            return Task.CompletedTask;
        }

        public Task<MTraceSessionRecord?> GetAsync(string sessionId, string? tenantId, CancellationToken ct = default)
        {
            return Task.FromResult<MTraceSessionRecord?>(null);
        }

        public Task<IReadOnlyList<MTraceSessionRecord>> QueryByTenantAsync(string tenantId, DateTime from, DateTime to, int maxResults = 100, CancellationToken ct = default)
        {
            return Task.FromResult<IReadOnlyList<MTraceSessionRecord>>([]);
        }
    }

    private sealed class TestTraceSession : ITraceSession
    {
        public string SessionId => SessionIdValue;
        public string? TenantId => TenantIdValue;
        public string? UserId => UserIdValue;
        public bool IsActive => true;
        public bool IsLineTraceEnabled => LineTraceEnabledValue;
        public string SessionIdValue { get; set; } = "corr-1";
        public string? TenantIdValue { get; set; }
        public string? UserIdValue { get; set; }
        public bool LineTraceEnabledValue { get; set; }
        public string? FailedReason { get; private set; }
        public List<string> RecordedMessages { get; } = [];
        public List<(string Message, object? Payload)> RecordedEntries { get; } = [];

        public IDisposable BeginNode(string name, MTraceNodeType type)
        {
            return new DisposeAction(() => { });
        }

        public void Record(string message, object? payload = null)
        {
            RecordedMessages.Add(message);
            RecordedEntries.Add((message, payload));
        }

        public void RecordFactSnapshot(string phase, IReadOnlyDictionary<string, object?> facts) { }
        public void RecordLineTrace(int line, string variable, object? value, string? sourceMember = null) { }
        public void RecordBranchTrace(int line, string condition, bool taken) { }
        public void MarkFailed(string reason, Exception? ex = null)
        {
            FailedReason = reason;
        }

        public MTraceSessionRecord Export()
        {
            return new() { SessionId = SessionIdValue, TenantId = TenantIdValue, UserId = UserIdValue };
        }
    }

    private sealed class TestLog<T> : IMLog<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
        public IMLogContextScope BeginProperty(string key, object? value)
        {
            return new DisposeAction(() => { });
        }

        public void Info(string messageTemplate, params object?[] args) { }
        public void Warn(string messageTemplate, params object?[] args) { }
        public void Error(Exception? ex, string messageTemplate, params object?[] args) { }
        public void Debug(string messageTemplate, params object?[] args) { }
        public void InfoTrace(string messageTemplate, params object?[] args) { }
        public void InfoContext(string messageTemplate, params object?[] args) { }
        public void InfoContext(string messageTemplate, object? arg0 = null, object? arg1 = null, string memberName = "", string sourceFilePath = "", int sourceLineNumber = 0) { }
        public void ErrorContext(Exception? ex, string messageTemplate, params object?[] args) { }
        public void ErrorContext(Exception? ex, string messageTemplate, object? arg0 = null, string memberName = "", string sourceFilePath = "", int sourceLineNumber = 0) { }
        public void Audit(string messageTemplate, params object?[] args) { }
        public void Audit(string messageTemplate, string? auditType = null, string? action = null, bool isSuccess = true, string? targetId = null, string? targetType = null, object? metadata = null, string memberName = "", string sourceFilePath = "", int sourceLineNumber = 0) { }
    }

    private sealed class DisposeAction(Action onDispose) : IDisposable, IMLogContextScope
    {
        public void Dispose()
        {
            onDispose();
        }
    }
}
