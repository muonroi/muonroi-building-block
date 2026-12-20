using System.Diagnostics;
using System.Net.Http;
using Muonroi.Core.Abstractions.Exceptions;
using NSubstitute;
using GrpcBaseService = Muonroi.Grpc.Grpc.BaseGrpcService;
using ServicesBaseService = Muonroi.Grpc.Services.BaseGrpcService;

namespace Muonroi.Grpc.Tests;

public class BaseGrpcServiceTests
{
    private sealed class TestGrpcBaseService(
        ISystemExecutionContextAccessor contextAccessor,
        LicenseState? licenseState = null,
        IOptions<GrpcServicesConfig>? grpcConfigOptions = null,
        ILicenseGuard? licenseGuard = null)
        : GrpcBaseService(contextAccessor, licenseState, grpcConfigOptions, licenseGuard)
    {
        public Metadata ExposeCreateMetadata() => CreateMetadata();

        public Task<TResponse> ExposeCallAsync<TResponse>(Func<Metadata, Task<TResponse>> grpcCall)
            => CallGrpcServiceAsync(grpcCall);

        public Task<TResponse> ExposeCallAsync<TResponse>(
            string methodName,
            Func<Metadata, Task<TResponse>> grpcCall,
            GrpcMethodPolicyConfig? policy)
            => CallGrpcServiceAsync(methodName, grpcCall, policy);
    }

    private sealed class TestServicesBaseService(
        ISystemExecutionContextAccessor contextAccessor,
        LicenseState? licenseState = null,
        IOptions<GrpcServicesConfig>? grpcConfigOptions = null,
        ILicenseGuard? licenseGuard = null)
        : ServicesBaseService(contextAccessor, licenseState, grpcConfigOptions, licenseGuard)
    {
        public Metadata ExposeCreateMetadata() => CreateMetadata();

        public Task<TResponse> ExposeCallAsync<TResponse>(Func<Metadata, Task<TResponse>> grpcCall)
            => CallGrpcServiceAsync(grpcCall);

        public Task<TResponse> ExposeCallAsync<TResponse>(
            string methodName,
            Func<Metadata, Task<TResponse>> grpcCall,
            GrpcMethodPolicyConfig? policy)
            => CallGrpcServiceAsync(methodName, grpcCall, policy);
    }

    private static ISystemExecutionContextAccessor CreateMockAccessor(string? correlationId, string? apiKey, string? tenantId)
    {
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        ISystemExecutionContext context = Substitute.For<ISystemExecutionContext>();
        context.CorrelationId.Returns(correlationId ?? string.Empty);
        context.ApiKey.Returns(apiKey);
        context.TenantId.Returns(tenantId);
        accessor.Get().Returns(context);
        return accessor;
    }

    // ==================== Muonroi.Grpc.Grpc.BaseGrpcService ====================

    [Fact]
    public void GrpcBaseService_Constructor_Throws_When_Accessor_Is_Null()
    {
        Action act = () => _ = new TestGrpcBaseService(null!);

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void GrpcBaseService_CreateMetadata_Handles_Empty_And_Populated_Context()
    {
        TestGrpcBaseService emptySvc = new(CreateMockAccessor(string.Empty, null, "   "));
        emptySvc.ExposeCreateMetadata().Should().BeEmpty();

        TestGrpcBaseService fullSvc = new(CreateMockAccessor("corr-1", "api-1", "tenant-1"));
        Metadata metadata = fullSvc.ExposeCreateMetadata();
        metadata.GetValue(CustomHeader.CorrelationId).Should().Be("corr-1");
        metadata.GetValue(CustomHeader.ApiKey).Should().Be("api-1");
        metadata.GetValue(CustomHeader.TenantId).Should().Be("tenant-1");
    }

    [Fact]
    public async Task GrpcBaseService_CallGrpcServiceAsync_Validates_Args_And_Licensing()
    {
        ISystemExecutionContextAccessor accessor = CreateMockAccessor("corr-1", "api-1", "tenant-1");

        // Null grpcCall
        TestGrpcBaseService licensed = new(accessor, GrpcTestHelpers.CreateGrpcLicense());
        Func<Task> nullCall = () => licensed.ExposeCallAsync<string>(null!);
        await nullCall.Should().ThrowAsync<MArgumentException>();

        // Free/unlicensed default
        TestGrpcBaseService unlicensed = new(accessor);
        Func<Task> deniedCall = () => unlicensed.ExposeCallAsync(_ => Task.FromResult("ok"));
        (await deniedCall.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.PermissionDenied);

        // LicenseGuard provided
        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        TestGrpcBaseService guarded = new(accessor, licenseGuard: guard);
        string result = await guarded.ExposeCallAsync(_ => Task.FromResult("guarded-ok"));
        result.Should().Be("guarded-ok");
        guard.Received(1).EnsureFeature(FreeTierFeatures.Premium.Grpc);
    }

    [Fact]
    public async Task GrpcBaseService_CallGrpcServiceAsync_Covers_Success_Retries_And_Errors_With_And_Without_Activity()
    {
        IOptions<GrpcServicesConfig> options = Options.Create(new GrpcServicesConfig
        {
            ClientDefaults = new GrpcClientDefaultsConfig
            {
                RetryCount = 1,
                InitialBackoffSeconds = 1,
                MaxBackoffSeconds = 1,
                TimeoutSeconds = 5
            }
        });

        // Without ActivityListener + null tenantId
        TestGrpcBaseService noTenantSvc = new(
            CreateMockAccessor("corr-1", null, null),
            GrpcTestHelpers.CreateGrpcLicense(),
            options);

        string okNoActivity = await noTenantSvc.ExposeCallAsync(meta =>
        {
            meta.GetValue(CustomHeader.CorrelationId).Should().Be("corr-1");
            return Task.FromResult("ok-default");
        });
        okNoActivity.Should().Be("ok-default");

        GrpcMethodPolicyConfig noRetryPolicy = new()
        {
            RetryCount = 0,
            InitialBackoffSeconds = 1,
            MaxBackoffSeconds = 1,
            TimeoutSeconds = 5
        };

        // RpcException without ActivityListener
        Func<Task> rpcNoAct = () => noTenantSvc.ExposeCallAsync<string>(
            "/svc/RpcFail",
            _ => throw new RpcException(new Status(StatusCode.InvalidArgument, "bad arg")),
            noRetryPolicy);
        (await rpcNoAct.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.InvalidArgument);

        // Generic Exception without ActivityListener
        Func<Task> genNoAct = () => noTenantSvc.ExposeCallAsync<string>(
            "/svc/GenFail",
            _ => throw new InvalidOperationException("generic fail"),
            noRetryPolicy);
        await genNoAct.Should().ThrowAsync<InvalidOperationException>();

        // With ActivityListener + non-null tenantId
        List<Activity> activities = [];
        using ActivityListener listener = GrpcTestHelpers.CreateGrpcActivityListener(activities);

        TestGrpcBaseService tenantSvc = new(
            CreateMockAccessor("corr-2", "api-2", "tenant-2"),
            GrpcTestHelpers.CreateGrpcLicense(),
            options);

        // Retry on Unavailable then succeed
        int unavailableAttempts = 0;
        string retryUnavailable = await tenantSvc.ExposeCallAsync(
            "/svc/RetryUnavailable",
            _ =>
            {
                unavailableAttempts++;
                if (unavailableAttempts == 1)
                {
                    throw new RpcException(new Status(StatusCode.Unavailable, "temp"));
                }

                return Task.FromResult("recovered-unavailable");
            },
            new GrpcMethodPolicyConfig
            {
                RetryCount = 1,
                InitialBackoffSeconds = 1,
                MaxBackoffSeconds = 1,
                TimeoutSeconds = 10
            });
        retryUnavailable.Should().Be("recovered-unavailable");
        unavailableAttempts.Should().Be(2);

        // Retry on DeadlineExceeded then succeed (using defaults from options)
        int deadlineAttempts = 0;
        string retryDeadline = await tenantSvc.ExposeCallAsync(
            "/svc/RetryDeadline",
            _ =>
            {
                deadlineAttempts++;
                if (deadlineAttempts == 1)
                {
                    throw new RpcException(new Status(StatusCode.DeadlineExceeded, "slow"));
                }

                return Task.FromResult("recovered-deadline");
            },
            null);
        retryDeadline.Should().Be("recovered-deadline");
        deadlineAttempts.Should().Be(2);

        // RpcException with ActivityListener
        Func<Task> rpcWithAct = () => tenantSvc.ExposeCallAsync<string>(
            "/svc/RpcErrAct",
            _ => throw new RpcException(new Status(StatusCode.NotFound, "not found")),
            noRetryPolicy);
        await rpcWithAct.Should().ThrowAsync<RpcException>();

        // Generic Exception with ActivityListener
        Func<Task> genWithAct = () => tenantSvc.ExposeCallAsync<string>(
            "/svc/GenErrAct",
            _ => throw new InvalidOperationException("act fail"),
            noRetryPolicy);
        await genWithAct.Should().ThrowAsync<InvalidOperationException>();

        activities.Should().HaveCount(4);
        activities[0].GetTagItem("tenant.id").Should().Be("tenant-2");
        activities[2].Status.Should().Be(ActivityStatusCode.Error);
        activities[3].Status.Should().Be(ActivityStatusCode.Error);
    }

    // ==================== Muonroi.Grpc.Services.BaseGrpcService ====================

    [Fact]
    public void ServicesBaseService_Constructor_Throws_When_Accessor_Is_Null()
    {
        Action act = () => _ = new TestServicesBaseService(null!);

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void ServicesBaseService_CreateMetadata_Handles_Empty_And_Populated_Context()
    {
        TestServicesBaseService emptySvc = new(CreateMockAccessor(string.Empty, null, "   "));
        emptySvc.ExposeCreateMetadata().Should().BeEmpty();

        TestServicesBaseService fullSvc = new(CreateMockAccessor("corr-s1", "api-s1", "tenant-s1"));
        Metadata metadata = fullSvc.ExposeCreateMetadata();
        metadata.GetValue(CustomHeader.CorrelationId).Should().Be("corr-s1");
        metadata.GetValue(CustomHeader.ApiKey).Should().Be("api-s1");
        metadata.GetValue(CustomHeader.TenantId).Should().Be("tenant-s1");
    }

    [Fact]
    public async Task ServicesBaseService_CallGrpcServiceAsync_Validates_Args_And_Licensing()
    {
        ISystemExecutionContextAccessor accessor = CreateMockAccessor("corr-s", "api-s", "tenant-s");

        TestServicesBaseService licensed = new(accessor, GrpcTestHelpers.CreateGrpcLicense());
        Func<Task> nullCall = () => licensed.ExposeCallAsync<string>(null!);
        await nullCall.Should().ThrowAsync<MArgumentException>();

        TestServicesBaseService unlicensed = new(accessor);
        Func<Task> deniedCall = () => unlicensed.ExposeCallAsync(_ => Task.FromResult("ok"));
        (await deniedCall.Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.PermissionDenied);

        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        TestServicesBaseService guarded = new(accessor, licenseGuard: guard);
        string result = await guarded.ExposeCallAsync(_ => Task.FromResult("guarded-services"));
        result.Should().Be("guarded-services");
        guard.Received(1).EnsureFeature(FreeTierFeatures.Premium.Grpc);
    }

    [Fact]
    public async Task ServicesBaseService_CallGrpcServiceAsync_Covers_Success_Retries_MException_And_Errors()
    {
        IOptions<GrpcServicesConfig> options = Options.Create(new GrpcServicesConfig
        {
            ClientDefaults = new GrpcClientDefaultsConfig
            {
                RetryCount = 1,
                InitialBackoffSeconds = 1,
                MaxBackoffSeconds = 1,
                TimeoutSeconds = 10
            }
        });

        GrpcMethodPolicyConfig explicitPolicy = new()
        {
            RetryCount = 1,
            InitialBackoffSeconds = 1,
            MaxBackoffSeconds = 1,
            TimeoutSeconds = 10
        };

        // Without ActivityListener + null tenantId
        TestServicesBaseService noTenantSvc = new(
            CreateMockAccessor("corr-s1", null, null),
            GrpcTestHelpers.CreateGrpcLicense(),
            options);

        string okDefault = await noTenantSvc.ExposeCallAsync(_ => Task.FromResult("ok-services"));
        okDefault.Should().Be("ok-services");

        // Non-retryable RpcException without ActivityListener
        Func<Task> rpcNoAct = () => noTenantSvc.ExposeCallAsync<string>(
            "/svc/RpcFail",
            _ => throw new RpcException(new Status(StatusCode.InvalidArgument, "invalid")),
            explicitPolicy);
        await rpcNoAct.Should().ThrowAsync<RpcException>();

        // Non-MException without ActivityListener
        Func<Task> genNoAct = () => noTenantSvc.ExposeCallAsync<string>(
            "/svc/GenFail",
            _ => throw new InvalidOperationException("generic"),
            explicitPolicy);
        await genNoAct.Should().ThrowAsync<InvalidOperationException>();

        // With ActivityListener + non-null tenantId
        List<Activity> activities = [];
        using ActivityListener listener = GrpcTestHelpers.CreateGrpcActivityListener(activities);

        TestServicesBaseService tenantSvc = new(
            CreateMockAccessor("corr-s2", "api-s2", "tenant-s2"),
            GrpcTestHelpers.CreateGrpcLicense(),
            options);

        // Retry on MTransientException -> triggers OnRetry callback
        int transientAttempts = 0;
        string transientOk = await tenantSvc.ExposeCallAsync(
            "/svc/RetryTransient",
            _ =>
            {
                transientAttempts++;
                if (transientAttempts == 1)
                {
                    throw new MTransientException("transient");
                }

                return Task.FromResult("transient-recovered");
            },
            explicitPolicy);
        transientOk.Should().Be("transient-recovered");
        transientAttempts.Should().Be(2);

        // Retry on RpcException(Unavailable)
        int rpcUnavailAttempts = 0;
        string rpcUnavailOk = await tenantSvc.ExposeCallAsync(
            "/svc/RetryRpcUnavailable",
            _ =>
            {
                rpcUnavailAttempts++;
                if (rpcUnavailAttempts == 1)
                {
                    throw new RpcException(new Status(StatusCode.Unavailable, "down"));
                }

                return Task.FromResult("rpc-unavail-recovered");
            },
            explicitPolicy);
        rpcUnavailOk.Should().Be("rpc-unavail-recovered");

        // Retry on RpcException(DeadlineExceeded)
        int rpcDeadlineAttempts = 0;
        string rpcDeadlineOk = await tenantSvc.ExposeCallAsync(
            "/svc/RetryRpcDeadline",
            _ =>
            {
                rpcDeadlineAttempts++;
                if (rpcDeadlineAttempts == 1)
                {
                    throw new RpcException(new Status(StatusCode.DeadlineExceeded, "timeout"));
                }

                return Task.FromResult("rpc-deadline-recovered");
            },
            explicitPolicy);
        rpcDeadlineOk.Should().Be("rpc-deadline-recovered");

        // Retry on HttpRequestException
        int httpAttempts = 0;
        string httpOk = await tenantSvc.ExposeCallAsync(
            "/svc/RetryHttp",
            _ =>
            {
                httpAttempts++;
                if (httpAttempts == 1)
                {
                    throw new HttpRequestException("network");
                }

                return Task.FromResult("http-recovered");
            },
            explicitPolicy);
        httpOk.Should().Be("http-recovered");

        // Non-retryable RpcException with ActivityListener
        Func<Task> rpcAct = () => tenantSvc.ExposeCallAsync<string>(
            "/svc/RpcNotFound",
            _ => throw new RpcException(new Status(StatusCode.NotFound, "missing")),
            explicitPolicy);
        await rpcAct.Should().ThrowAsync<RpcException>();

        // MValidationException (MException) with ActivityListener -> hits ExceptionCount.Add
        Func<Task> mexAct = () => tenantSvc.ExposeCallAsync<string>(
            "/svc/ValidationFail",
            _ => throw new MValidationException("field", "bad value"),
            explicitPolicy);
        await mexAct.Should().ThrowAsync<MValidationException>();

        // Non-MException with ActivityListener
        Func<Task> genAct = () => tenantSvc.ExposeCallAsync<string>(
            "/svc/GenericActFail",
            _ => throw new InvalidOperationException("unexpected"),
            explicitPolicy);
        await genAct.Should().ThrowAsync<InvalidOperationException>();

        activities.Should().HaveCount(7);
        activities[4].Status.Should().Be(ActivityStatusCode.Error);
        activities[5].Status.Should().Be(ActivityStatusCode.Error);
        activities[6].Status.Should().Be(ActivityStatusCode.Error);
    }
}
