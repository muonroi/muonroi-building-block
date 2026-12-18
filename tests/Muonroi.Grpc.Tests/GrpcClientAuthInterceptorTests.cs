namespace Muonroi.Grpc.Tests;

using System.Text;

public class GrpcClientAuthInterceptorTests
{
    private static readonly Marshaller<string> StringMarshaller = new(
        static value => Encoding.UTF8.GetBytes(value),
        static data => Encoding.UTF8.GetString(data));

    private static readonly Method<string, string> UnaryMethod = new(
        MethodType.Unary,
        "muonroi.tests.Auth",
        "Echo",
        StringMarshaller,
        StringMarshaller);

    [Fact]
    public async Task AsyncUnaryCall_Adds_Authorization_And_Tenant_Headers_When_Enabled()
    {
        SystemExecutionContextAccessor accessor = CreateAccessor(accessToken: "token-123", tenantId: "tenant-a", correlationId: "corr-a");
        GrpcClientAuthInterceptor interceptor = new(accessor, new GrpcClientAuthForwardingOptions
        {
            ForwardAuthToken = true,
            ForwardTenantId = true
        });

        Metadata? capturedHeaders = null;

        AsyncUnaryCall<string> call = interceptor.AsyncUnaryCall(
            "request",
            CreateContext(),
            (request, context) =>
            {
                capturedHeaders = context.Options.Headers;
                return CreateUnaryCall("ok");
            });

        string response = await call.ResponseAsync;

        response.Should().Be("ok");
        capturedHeaders.Should().NotBeNull();
        capturedHeaders!.GetValue("authorization").Should().Be("Bearer token-123");
        capturedHeaders.GetValue(CustomHeader.TenantId).Should().Be("tenant-a");
        capturedHeaders.GetValue(CustomHeader.CorrelationId).Should().Be("corr-a");
    }

    [Fact]
    public async Task AsyncUnaryCall_Does_Not_Add_Authorization_Header_When_Disabled()
    {
        SystemExecutionContextAccessor accessor = CreateAccessor(accessToken: "token-123", tenantId: "tenant-a", correlationId: "corr-a");
        GrpcClientAuthInterceptor interceptor = new(accessor, new GrpcClientAuthForwardingOptions
        {
            ForwardAuthToken = false,
            ForwardTenantId = true
        });

        Metadata? capturedHeaders = null;

        AsyncUnaryCall<string> call = interceptor.AsyncUnaryCall(
            "request",
            CreateContext(),
            (request, context) =>
            {
                capturedHeaders = context.Options.Headers;
                return CreateUnaryCall("ok");
            });

        _ = await call.ResponseAsync;

        capturedHeaders.Should().NotBeNull();
        capturedHeaders!.GetValue("authorization").Should().BeNull();
        capturedHeaders.GetValue(CustomHeader.TenantId).Should().Be("tenant-a");
    }

    [Fact]
    public async Task AsyncUnaryCall_Does_Not_Add_Tenant_Header_When_Disabled()
    {
        SystemExecutionContextAccessor accessor = CreateAccessor(accessToken: "token-123", tenantId: "tenant-a", correlationId: "corr-a");
        GrpcClientAuthInterceptor interceptor = new(accessor, new GrpcClientAuthForwardingOptions
        {
            ForwardAuthToken = true,
            ForwardTenantId = false
        });

        Metadata? capturedHeaders = null;

        AsyncUnaryCall<string> call = interceptor.AsyncUnaryCall(
            "request",
            CreateContext(),
            (request, context) =>
            {
                capturedHeaders = context.Options.Headers;
                return CreateUnaryCall("ok");
            });

        _ = await call.ResponseAsync;

        capturedHeaders.Should().NotBeNull();
        capturedHeaders!.GetValue(CustomHeader.TenantId).Should().BeNull();
        capturedHeaders.GetValue(CustomHeader.CorrelationId).Should().Be("corr-a");
    }

    [Fact]
    public void BlockingUnaryCall_Always_Forwards_CorrelationId_When_Present()
    {
        SystemExecutionContextAccessor accessor = CreateAccessor(accessToken: null, tenantId: null, correlationId: "corr-blocking");
        GrpcClientAuthInterceptor interceptor = new(accessor, new GrpcClientAuthForwardingOptions());

        Metadata? capturedHeaders = null;

        string response = interceptor.BlockingUnaryCall(
            "request",
            CreateContext(),
            (request, context) =>
            {
                capturedHeaders = context.Options.Headers;
                return "ok";
            });

        response.Should().Be("ok");
        capturedHeaders.Should().NotBeNull();
        capturedHeaders!.GetValue(CustomHeader.CorrelationId).Should().Be("corr-blocking");
    }

    [Fact]
    public async Task AsyncUnaryCall_Does_Not_Crash_When_AccessToken_Is_Missing()
    {
        SystemExecutionContextAccessor accessor = CreateAccessor(accessToken: null, tenantId: "tenant-a", correlationId: "corr-a");
        GrpcClientAuthInterceptor interceptor = new(accessor, new GrpcClientAuthForwardingOptions
        {
            ForwardAuthToken = true,
            ForwardTenantId = true
        });

        Metadata? capturedHeaders = null;

        AsyncUnaryCall<string> call = interceptor.AsyncUnaryCall(
            "request",
            CreateContext(),
            (request, context) =>
            {
                capturedHeaders = context.Options.Headers;
                return CreateUnaryCall("ok");
            });

        string response = await call.ResponseAsync;

        response.Should().Be("ok");
        capturedHeaders.Should().NotBeNull();
        capturedHeaders!.GetValue("authorization").Should().BeNull();
        capturedHeaders.GetValue(CustomHeader.TenantId).Should().Be("tenant-a");
    }

    [Fact]
    public async Task AsyncUnaryCall_Does_Not_Duplicate_Bearer_Prefix()
    {
        SystemExecutionContextAccessor accessor = CreateAccessor(accessToken: "Bearer token-123", tenantId: "tenant-a", correlationId: "corr-a");
        GrpcClientAuthInterceptor interceptor = new(accessor, new GrpcClientAuthForwardingOptions
        {
            ForwardAuthToken = true,
            ForwardTenantId = true
        });

        Metadata? capturedHeaders = null;

        AsyncUnaryCall<string> call = interceptor.AsyncUnaryCall(
            "request",
            CreateContext(),
            (request, context) =>
            {
                capturedHeaders = context.Options.Headers;
                return CreateUnaryCall("ok");
            });

        _ = await call.ResponseAsync;

        capturedHeaders.Should().NotBeNull();
        capturedHeaders!.GetValue("authorization").Should().Be("Bearer token-123");
    }

    [Fact]
    public void Constructor_Throws_When_Dependencies_Are_Null()
    {
        SystemExecutionContextAccessor accessor = CreateAccessor("tok", "t1", "c1");
        GrpcClientAuthForwardingOptions options = new();

        Action nullAccessor = () => _ = new GrpcClientAuthInterceptor(null!, options);
        Action nullOptions = () => _ = new GrpcClientAuthInterceptor(accessor, null!);

        nullAccessor.Should().Throw<Muonroi.Core.Abstractions.Exceptions.MArgumentException>();
        nullOptions.Should().Throw<Muonroi.Core.Abstractions.Exceptions.MArgumentException>();
    }

    [Fact]
    public void StreamingCalls_Forward_Auth_Tenant_And_Correlation_Headers()
    {
        SystemExecutionContextAccessor accessor = CreateAccessor(accessToken: "  raw-token  ", tenantId: "tenant-s", correlationId: "corr-s");
        GrpcClientAuthInterceptor interceptor = new(accessor, new GrpcClientAuthForwardingOptions
        {
            ForwardAuthToken = true,
            ForwardTenantId = true
        });

        Metadata? clientStreamHeaders = null;
        AsyncClientStreamingCall<string, string> csCall = interceptor.AsyncClientStreamingCall(
            CreateContext(),
            context =>
            {
                clientStreamHeaders = context.Options.Headers;
                return new AsyncClientStreamingCall<string, string>(
                    NSubstitute.Substitute.For<IClientStreamWriter<string>>(),
                    Task.FromResult("ok"),
                    Task.FromResult(new Metadata()),
                    static () => new Status(StatusCode.OK, string.Empty),
                    static () => new Metadata(),
                    static () => { });
            });
        csCall.Should().NotBeNull();
        clientStreamHeaders!.GetValue("authorization").Should().Be("Bearer raw-token");
        clientStreamHeaders.GetValue(CustomHeader.TenantId).Should().Be("tenant-s");
        clientStreamHeaders.GetValue(CustomHeader.CorrelationId).Should().Be("corr-s");

        Metadata? serverStreamHeaders = null;
        AsyncServerStreamingCall<string> ssCall = interceptor.AsyncServerStreamingCall(
            "req",
            CreateContext(),
            (_, context) =>
            {
                serverStreamHeaders = context.Options.Headers;
                return new AsyncServerStreamingCall<string>(
                    NSubstitute.Substitute.For<IAsyncStreamReader<string>>(),
                    Task.FromResult(new Metadata()),
                    static () => new Status(StatusCode.OK, string.Empty),
                    static () => new Metadata(),
                    static () => { });
            });
        ssCall.Should().NotBeNull();
        serverStreamHeaders!.GetValue("authorization").Should().Be("Bearer raw-token");

        Metadata? duplexHeaders = null;
        AsyncDuplexStreamingCall<string, string> dsCall = interceptor.AsyncDuplexStreamingCall(
            CreateContext(),
            context =>
            {
                duplexHeaders = context.Options.Headers;
                return new AsyncDuplexStreamingCall<string, string>(
                    NSubstitute.Substitute.For<IClientStreamWriter<string>>(),
                    NSubstitute.Substitute.For<IAsyncStreamReader<string>>(),
                    Task.FromResult(new Metadata()),
                    static () => new Status(StatusCode.OK, string.Empty),
                    static () => new Metadata(),
                    static () => { });
            });
        dsCall.Should().NotBeNull();
        duplexHeaders!.GetValue(CustomHeader.TenantId).Should().Be("tenant-s");
    }

    [Fact]
    public void BlockingUnaryCall_Clones_Existing_String_And_Binary_Headers_Without_Overwriting()
    {
        SystemExecutionContextAccessor accessor = CreateAccessor(accessToken: "ctx-token", tenantId: "ctx-tenant", correlationId: "ctx-corr");
        GrpcClientAuthInterceptor interceptor = new(accessor, new GrpcClientAuthForwardingOptions
        {
            ForwardAuthToken = true,
            ForwardTenantId = true
        });

        Metadata existing =
        [
            new Metadata.Entry("x-extra", "value"),
            new Metadata.Entry("x-bytes-bin", new byte[] { 9, 8, 7 }),
            new Metadata.Entry(CustomHeader.CorrelationId, "existing-corr"),
            new Metadata.Entry(CustomHeader.TenantId, "existing-tenant"),
            new Metadata.Entry("authorization", "Bearer existing-token")
        ];

        Metadata? capturedHeaders = null;
        _ = interceptor.BlockingUnaryCall(
            "req",
            CreateContext(existing),
            (_, context) =>
            {
                capturedHeaders = context.Options.Headers;
                return "ok";
            });

        capturedHeaders.Should().NotBeNull();
        capturedHeaders!.GetValue("x-extra").Should().Be("value");
        capturedHeaders.First(e => e.Key == "x-bytes-bin").ValueBytes.Should().Equal(9, 8, 7);
        capturedHeaders.GetValue(CustomHeader.CorrelationId).Should().Be("existing-corr");
        capturedHeaders.GetValue(CustomHeader.TenantId).Should().Be("existing-tenant");
        capturedHeaders.GetValue("authorization").Should().Be("Bearer existing-token");
    }

    [Fact]
    public void BlockingUnaryCall_Skips_Blank_CorrelationId_And_TenantId()
    {
        ISystemExecutionContextAccessor accessor = NSubstitute.Substitute.For<ISystemExecutionContextAccessor>();
        ISystemExecutionContext ctx = NSubstitute.Substitute.For<ISystemExecutionContext>();
        NSubstitute.SubstituteExtensions.Returns(ctx.CorrelationId, "   ");
        NSubstitute.SubstituteExtensions.Returns(ctx.TenantId, "   ");
        NSubstitute.SubstituteExtensions.Returns(ctx.AccessToken, "   ");
        NSubstitute.SubstituteExtensions.Returns(accessor.Get(), ctx);

        GrpcClientAuthInterceptor interceptor = new(accessor, new GrpcClientAuthForwardingOptions
        {
            ForwardAuthToken = true,
            ForwardTenantId = true
        });

        Metadata? capturedHeaders = null;
        _ = interceptor.BlockingUnaryCall(
            "req",
            CreateContext(),
            (_, context) =>
            {
                capturedHeaders = context.Options.Headers;
                return "ok";
            });

        capturedHeaders.Should().NotBeNull();
        capturedHeaders!.Count.Should().Be(0);
    }

    private static SystemExecutionContextAccessor CreateAccessor(string? accessToken, string? tenantId, string correlationId)
    {
        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(
            tenantId: tenantId,
            userId: "user-1",
            username: "tester",
            correlationId: correlationId,
            accessToken: accessToken,
            apiKey: "api-key",
            isAuthenticated: true,
            permissions: [],
            sourceType: "test"));
        return accessor;
    }

    private static ClientInterceptorContext<string, string> CreateContext(Metadata? headers = null)
    {
        return new ClientInterceptorContext<string, string>(
            UnaryMethod,
            "localhost",
            new CallOptions(headers: headers));
    }

    private static AsyncUnaryCall<string> CreateUnaryCall(string response)
    {
        return new AsyncUnaryCall<string>(
            Task.FromResult(response),
            Task.FromResult(new Metadata()),
            static () => new Status(StatusCode.OK, string.Empty),
            static () => new Metadata(),
            static () => { });
    }
}
