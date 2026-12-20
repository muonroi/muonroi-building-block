using System.Diagnostics;
using System.Text;
using Muonroi.Core.Abstractions.Exceptions;
using NSubstitute;

namespace Muonroi.Grpc.Tests;

public class GrpcClientTelemetryInterceptorTests
{
    private static readonly Marshaller<string> StringMarshaller = new(
        static value => Encoding.UTF8.GetBytes(value),
        static data => Encoding.UTF8.GetString(data));

    private static readonly Method<string, string> UnaryMethod = new(
        MethodType.Unary,
        "muonroi.tests.Telemetry",
        "Ping",
        StringMarshaller,
        StringMarshaller);

    [Fact]
    public void Constructor_Throws_When_ContextAccessor_Is_Null()
    {
        Action act = () => _ = new GrpcClientTelemetryInterceptor(null!);

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void AsyncUnaryCall_Throws_PermissionDenied_When_Unlicensed()
    {
        SystemExecutionContextAccessor accessor = CreateAccessor("corr-1", "api-1", "tenant-1");
        GrpcClientTelemetryInterceptor interceptor = new(accessor);

        Action act = () => interceptor.AsyncUnaryCall(
            "req",
            CreateContext(),
            (_, _) => CreateUnaryCall(Task.FromResult("ok")));

        act.Should().Throw<RpcException>()
            .Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
    }

    [Fact]
    public async Task AsyncUnaryCall_Uses_LicenseGuard_When_Provided()
    {
        SystemExecutionContextAccessor accessor = CreateAccessor("corr-1", "api-1", "tenant-1");
        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        GrpcClientTelemetryInterceptor interceptor = new(accessor, licenseGuard: guard);

        AsyncUnaryCall<string> call = interceptor.AsyncUnaryCall(
            "req",
            CreateContext(),
            (_, _) => CreateUnaryCall(Task.FromResult("guarded")));

        string response = await call.ResponseAsync;

        response.Should().Be("guarded");
        guard.Received(1).EnsureFeature(FreeTierFeatures.Premium.Grpc);
    }

    [Fact]
    public async Task AsyncUnaryCall_Forwards_Metadata_Preserves_Existing_And_Binary_Headers_Without_Activity()
    {
        SystemExecutionContextAccessor accessor = CreateAccessor("corr-from-ctx", "api-from-ctx", null);
        GrpcClientTelemetryInterceptor interceptor = new(accessor, GrpcTestHelpers.CreateGrpcLicense());

        Metadata existing =
        [
            new Metadata.Entry("x-custom", "val"),
            new Metadata.Entry("x-payload-bin", new byte[] { 1, 2, 3 }),
            new Metadata.Entry(CustomHeader.CorrelationId, "existing-corr")
        ];

        Metadata? capturedHeaders = null;
        bool disposed = false;

        AsyncUnaryCall<string> call = interceptor.AsyncUnaryCall(
            "req",
            CreateContext(existing),
            (_, ctx) =>
            {
                capturedHeaders = ctx.Options.Headers;
                return CreateUnaryCall(Task.FromResult("ok"), () => disposed = true);
            });

        string result = await call.ResponseAsync;
        Metadata respHeaders = await call.ResponseHeadersAsync;
        Status status = call.GetStatus();
        Metadata trailers = call.GetTrailers();
        call.Dispose();

        result.Should().Be("ok");
        respHeaders.Should().NotBeNull();
        status.StatusCode.Should().Be(StatusCode.OK);
        trailers.Should().NotBeNull();
        disposed.Should().BeTrue();

        capturedHeaders.Should().NotBeNull();
        capturedHeaders!.GetValue("x-custom").Should().Be("val");
        capturedHeaders.First(e => e.Key == "x-payload-bin").ValueBytes.Should().Equal(1, 2, 3);
        capturedHeaders.GetValue(CustomHeader.CorrelationId).Should().Be("existing-corr");
        capturedHeaders.GetValue(CustomHeader.ApiKey).Should().Be("api-from-ctx");
    }

    [Fact]
    public async Task AsyncUnaryCall_Skips_Existing_ApiKey_And_Blank_Context_Values()
    {
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        ISystemExecutionContext mockCtx = Substitute.For<ISystemExecutionContext>();
        mockCtx.CorrelationId.Returns("   ");
        mockCtx.ApiKey.Returns("   ");
        mockCtx.TenantId.Returns("tenant-x");
        accessor.Get().Returns(mockCtx);

        GrpcClientTelemetryInterceptor interceptor = new(accessor, GrpcTestHelpers.CreateGrpcLicense());
        Metadata? capturedHeaders = null;

        AsyncUnaryCall<string> call = interceptor.AsyncUnaryCall(
            "req",
            CreateContext(),
            (_, ctx) =>
            {
                capturedHeaders = ctx.Options.Headers;
                return CreateUnaryCall(Task.FromResult("ok"));
            });

        _ = await call.ResponseAsync;

        capturedHeaders.Should().NotBeNull();
        capturedHeaders!.Count.Should().Be(0);

        // Now verify existing ApiKey is not overwritten when context has an ApiKey.
        SystemExecutionContextAccessor realAccessor = CreateAccessor("corr-new", "api-new", "tenant-x");
        GrpcClientTelemetryInterceptor interceptor2 = new(realAccessor, GrpcTestHelpers.CreateGrpcLicense());
        Metadata existing = [new Metadata.Entry(CustomHeader.ApiKey, "existing-key")];
        Metadata? capturedHeaders2 = null;

        AsyncUnaryCall<string> call2 = interceptor2.AsyncUnaryCall(
            "req",
            CreateContext(existing),
            (_, ctx) =>
            {
                capturedHeaders2 = ctx.Options.Headers;
                return CreateUnaryCall(Task.FromResult("ok"));
            });

        _ = await call2.ResponseAsync;

        capturedHeaders2!.GetValue(CustomHeader.CorrelationId).Should().Be("corr-new");
        capturedHeaders2.GetValue(CustomHeader.ApiKey).Should().Be("existing-key");
    }

    [Fact]
    public async Task AsyncUnaryCall_Records_Activity_Tags_And_Handles_RpcException_And_GenericException()
    {
        SystemExecutionContextAccessor accessor = CreateAccessor("corr-act", "api-act", "tenant-act");
        GrpcClientTelemetryInterceptor interceptor = new(accessor, GrpcTestHelpers.CreateGrpcLicense());

        // Without ActivityListener -> hits activity == null branches for RpcException & Exception
        AsyncUnaryCall<string> rpcFailNoActivity = interceptor.AsyncUnaryCall(
            "req",
            CreateContext(),
            (_, _) => CreateUnaryCall(Task.FromException<string>(new RpcException(new Status(StatusCode.Unavailable, "down")))));

        Func<Task> rpcNoAct = async () => await rpcFailNoActivity.ResponseAsync;
        await rpcNoAct.Should().ThrowAsync<RpcException>();

        AsyncUnaryCall<string> exFailNoActivity = interceptor.AsyncUnaryCall(
            "req",
            CreateContext(),
            (_, _) => CreateUnaryCall(Task.FromException<string>(new InvalidOperationException("boom"))));

        Func<Task> exNoAct = async () => await exFailNoActivity.ResponseAsync;
        await exNoAct.Should().ThrowAsync<InvalidOperationException>();

        // With ActivityListener -> hits activity != null branches for success, RpcException, and Exception
        List<Activity> activities = [];
        using ActivityListener listener = GrpcTestHelpers.CreateGrpcActivityListener(activities);

        AsyncUnaryCall<string> okCall = interceptor.AsyncUnaryCall(
            "req",
            CreateContext(),
            (_, _) => CreateUnaryCall(Task.FromResult("ok")));
        (await okCall.ResponseAsync).Should().Be("ok");

        AsyncUnaryCall<string> rpcFailCall = interceptor.AsyncUnaryCall(
            "req",
            CreateContext(),
            (_, _) => CreateUnaryCall(Task.FromException<string>(new RpcException(new Status(StatusCode.NotFound, "missing")))));
        Func<Task> rpcAct = async () => await rpcFailCall.ResponseAsync;
        await rpcAct.Should().ThrowAsync<RpcException>();

        AsyncUnaryCall<string> genericFailCall = interceptor.AsyncUnaryCall(
            "req",
            CreateContext(),
            (_, _) => CreateUnaryCall(Task.FromException<string>(new InvalidOperationException("unexpected"))));
        Func<Task> genAct = async () => await genericFailCall.ResponseAsync;
        await genAct.Should().ThrowAsync<InvalidOperationException>();

        activities.Should().HaveCount(3);
        activities[0].GetTagItem("grpc.method").Should().Be(UnaryMethod.FullName);
        activities[0].GetTagItem("tenant.id").Should().Be("tenant-act");
        activities[1].Status.Should().Be(ActivityStatusCode.Error);
        activities[1].StatusDescription.Should().Be("missing");
        activities[2].Status.Should().Be(ActivityStatusCode.Error);
        activities[2].StatusDescription.Should().Be("unexpected");
    }

    private static SystemExecutionContextAccessor CreateAccessor(string correlationId, string? apiKey, string? tenantId)
    {
        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(
            tenantId: tenantId,
            userId: "u1",
            username: "user",
            correlationId: correlationId,
            accessToken: null,
            apiKey: apiKey,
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

    private static AsyncUnaryCall<string> CreateUnaryCall(Task<string> responseTask, Action? onDispose = null)
    {
        return new AsyncUnaryCall<string>(
            responseTask,
            Task.FromResult(new Metadata()),
            static () => new Status(StatusCode.OK, string.Empty),
            static () => new Metadata(),
            onDispose ?? (() => { }));
    }
}
