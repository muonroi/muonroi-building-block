using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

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
