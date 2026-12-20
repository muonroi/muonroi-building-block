using System.Diagnostics;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Http;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Core.Abstractions.Models.Common;
using Muonroi.Logging.Abstractions;
using Muonroi.Tenancy.Core;
using Muonroi.Tenancy.Core.Legacy;
using NSubstitute;

namespace Muonroi.Grpc.Tests;

public class GrpcServerInterceptorTests
{
    private static GrpcServerInterceptor CreateInterceptor(
        SystemExecutionContextAccessor? accessor = null,
        ITenantContextPolicy? tenantPolicy = null,
        MTokenInfo? tokenInfo = null,
        IMLog<GrpcServerInterceptor>? logger = null,
        LicenseState? licenseState = null,
        GrpcServicesConfig? grpcConfig = null,
        GrpcRateLimiter? rateLimiter = null,
        MultiTenantConfigs? multiTenantConfigs = null,
        ILicenseGuard? licenseGuard = null,
        ILogScopeFactory? logScopeFactory = null)
    {
        return new GrpcServerInterceptor(
            accessor ?? new SystemExecutionContextAccessor(),
            tenantPolicy ?? new DefaultTenantContextPolicy(new NullContextResolver()),
            tokenInfo ?? new MTokenInfo { MultiTenantEnabled = false },
            logger: logger,
            licenseState: licenseState,
            grpcConfigOptions: grpcConfig is null ? null : Options.Create(grpcConfig),
            rateLimiter: rateLimiter,
            multiTenantOptions: multiTenantConfigs is null ? null : Options.Create(multiTenantConfigs),
            licenseGuard: licenseGuard,
            logScopeFactory: logScopeFactory);
    }

    // ==================== Guard & License Checks ====================

    [Fact]
    public async Task AllHandlers_Throw_When_Context_Is_Null()
    {
        GrpcServerInterceptor interceptor = CreateInterceptor(licenseState: GrpcTestHelpers.CreateGrpcLicense());
        IAsyncStreamReader<string> reqStream = Substitute.For<IAsyncStreamReader<string>>();
        IServerStreamWriter<string> respStream = Substitute.For<IServerStreamWriter<string>>();

        Func<Task> unary = () => interceptor.UnaryServerHandler<string, string>("req", null!, (_, _) => Task.FromResult("ok"));
        Func<Task> clientStream = () => interceptor.ClientStreamingServerHandler<string, string>(reqStream, null!, (_, _) => Task.FromResult("ok"));
        Func<Task> serverStream = () => interceptor.ServerStreamingServerHandler<string, string>("req", respStream, null!, (_, _, _) => Task.CompletedTask);
        Func<Task> duplexStream = () => interceptor.DuplexStreamingServerHandler<string, string>(reqStream, respStream, null!, (_, _, _) => Task.CompletedTask);

        await unary.Should().ThrowAsync<MArgumentException>();
        await clientStream.Should().ThrowAsync<MArgumentException>();
        await serverStream.Should().ThrowAsync<MArgumentException>();
        await duplexStream.Should().ThrowAsync<MArgumentException>();
    }

    [Fact]
    public async Task AllHandlers_Throw_PermissionDenied_When_Unlicensed_And_Use_LicenseGuard_When_Provided()
    {
        GrpcServerInterceptor unlicensed = CreateInterceptor();
        TestServerCallContext ctx = new();
        IAsyncStreamReader<string> reqStream = Substitute.For<IAsyncStreamReader<string>>();
        IServerStreamWriter<string> respStream = Substitute.For<IServerStreamWriter<string>>();

        (await FluentActions.Invoking(() => unlicensed.UnaryServerHandler("req", ctx, (_, _) => Task.FromResult("ok")))
            .Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        (await FluentActions.Invoking(() => unlicensed.ClientStreamingServerHandler(reqStream, ctx, (_, _) => Task.FromResult("ok")))
            .Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        (await FluentActions.Invoking(() => unlicensed.ServerStreamingServerHandler("req", respStream, ctx, (_, _, _) => Task.CompletedTask))
            .Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        (await FluentActions.Invoking(() => unlicensed.DuplexStreamingServerHandler(reqStream, respStream, ctx, (_, _, _) => Task.CompletedTask))
            .Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);

        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        GrpcServerInterceptor guarded = CreateInterceptor(licenseGuard: guard);
        string resp = await guarded.UnaryServerHandler("req", new TestServerCallContext(), (_, _) => Task.FromResult("ok"));
        resp.Should().Be("ok");
        guard.Received(1).EnsureFeature(FreeTierFeatures.Premium.Grpc);
    }

    // ==================== All 4 Handlers: Success, RpcException, Generic Exception (With & Without Activity) ====================

    [Fact]
    public async Task UnaryServerHandler_Covers_Success_RpcException_And_GenericException_With_And_Without_Activity()
    {
        SystemExecutionContextAccessor accessor = new();
        IMLog<GrpcServerInterceptor> logger = Substitute.For<IMLog<GrpcServerInterceptor>>();
        ILogScopeFactory scopeFactory = Substitute.For<ILogScopeFactory>();
        scopeFactory.BeginScope(Arg.Any<IReadOnlyDictionary<string, object?>>()).Returns(Substitute.For<IDisposable>());

        GrpcServerInterceptor interceptorWithDeps = CreateInterceptor(
            accessor: accessor,
            logger: logger,
            licenseState: GrpcTestHelpers.CreateGrpcLicense(),
            logScopeFactory: scopeFactory);
        GrpcServerInterceptor interceptorNoLogger = CreateInterceptor(
            accessor: accessor,
            licenseState: GrpcTestHelpers.CreateGrpcLicense());

        // Without ActivityListener
        TestServerCallContext ctxOk = new(requestHeaders: [new Metadata.Entry(CustomHeader.CorrelationId, "corr-u1")]);
        string res = await interceptorNoLogger.UnaryServerHandler("req", ctxOk, (_, _) => Task.FromResult("ok"));
        res.Should().Be("ok");
        ctxOk.ResponseTrailers.GetValue(CustomHeader.CorrelationId).Should().Be("corr-u1");

        await FluentActions.Invoking(() => interceptorNoLogger.UnaryServerHandler<string, string>(
                "req",
                new TestServerCallContext(),
                (_, _) => throw new RpcException(new Status(StatusCode.NotFound, "missing"))))
            .Should().ThrowAsync<RpcException>();

        await FluentActions.Invoking(() => interceptorNoLogger.UnaryServerHandler<string, string>(
                "req",
                new TestServerCallContext(),
                (_, _) => throw new InvalidOperationException("boom")))
            .Should().ThrowAsync<InvalidOperationException>();

        // With ActivityListener + logger + logScopeFactory
        List<Activity> activities = [];
        using ActivityListener listener = GrpcTestHelpers.CreateGrpcActivityListener(activities);

        TestServerCallContext ctxAct = new(requestHeaders: [new Metadata.Entry(CustomHeader.TenantId, "t-1")]);
        string resAct = await interceptorWithDeps.UnaryServerHandler("req", ctxAct, (_, _) => Task.FromResult("ok-act"));
        resAct.Should().Be("ok-act");
        ctxAct.ResponseTrailers.GetValue(CustomHeader.CorrelationId).Should().NotBeNullOrWhiteSpace();
        logger.Received(2).Info(Arg.Any<string>(), Arg.Any<object?[]>());

        await FluentActions.Invoking(() => interceptorWithDeps.UnaryServerHandler<string, string>(
                "req",
                new TestServerCallContext(),
                (_, _) => throw new RpcException(new Status(StatusCode.Internal, "rpc-err"))))
            .Should().ThrowAsync<RpcException>();

        await FluentActions.Invoking(() => interceptorWithDeps.UnaryServerHandler<string, string>(
                "req",
                new TestServerCallContext(),
                (_, _) => throw new InvalidOperationException("gen-err")))
            .Should().ThrowAsync<InvalidOperationException>();

        activities.Should().HaveCount(3);
        activities[0].GetTagItem("grpc.call_type").Should().Be("unary");
        activities[0].GetTagItem("tenant.id").Should().Be("t-1");
        activities[1].Status.Should().Be(ActivityStatusCode.Error);
        activities[2].Status.Should().Be(ActivityStatusCode.Error);
    }

    [Fact]
    public async Task StreamingHandlers_Cover_Success_RpcException_And_GenericException_With_And_Without_Activity()
    {
        GrpcServerInterceptor interceptor = CreateInterceptor(licenseState: GrpcTestHelpers.CreateGrpcLicense());
        IAsyncStreamReader<string> reqStream = Substitute.For<IAsyncStreamReader<string>>();
        IServerStreamWriter<string> respStream = Substitute.For<IServerStreamWriter<string>>();

        // Run once without ActivityListener and once with ActivityListener
        for (int round = 0; round < 2; round++)
        {
            using ActivityListener? listener = round == 1 ? GrpcTestHelpers.CreateGrpcActivityListener() : null;

            // ClientStreaming
            TestServerCallContext csCtx = new();
            string csRes = await interceptor.ClientStreamingServerHandler(reqStream, csCtx, (_, _) => Task.FromResult("cs-ok"));
            csRes.Should().Be("cs-ok");
            csCtx.ResponseTrailers.GetValue(CustomHeader.CorrelationId).Should().BeNull();

            await FluentActions.Invoking(() => interceptor.ClientStreamingServerHandler<string, string>(
                    reqStream,
                    new TestServerCallContext(),
                    (_, _) => throw new RpcException(new Status(StatusCode.Aborted, "cs-rpc"))))
                .Should().ThrowAsync<RpcException>();

            await FluentActions.Invoking(() => interceptor.ClientStreamingServerHandler<string, string>(
                    reqStream,
                    new TestServerCallContext(),
                    (_, _) => throw new InvalidOperationException("cs-err")))
                .Should().ThrowAsync<InvalidOperationException>();

            // ServerStreaming
            TestServerCallContext ssCtx = new();
            bool ssCalled = false;
            await interceptor.ServerStreamingServerHandler("req", respStream, ssCtx, (_, _, _) =>
            {
                ssCalled = true;
                return Task.CompletedTask;
            });
            ssCalled.Should().BeTrue();
            ssCtx.ResponseTrailers.GetValue(CustomHeader.CorrelationId).Should().BeNull();

            await FluentActions.Invoking(() => interceptor.ServerStreamingServerHandler<string, string>(
                    "req",
                    respStream,
                    new TestServerCallContext(),
                    (_, _, _) => throw new RpcException(new Status(StatusCode.Cancelled, "ss-rpc"))))
                .Should().ThrowAsync<RpcException>();

            await FluentActions.Invoking(() => interceptor.ServerStreamingServerHandler<string, string>(
                    "req",
                    respStream,
                    new TestServerCallContext(),
                    (_, _, _) => throw new InvalidOperationException("ss-err")))
                .Should().ThrowAsync<InvalidOperationException>();

            // DuplexStreaming
            TestServerCallContext dsCtx = new();
            bool dsCalled = false;
            await interceptor.DuplexStreamingServerHandler(reqStream, respStream, dsCtx, (_, _, _) =>
            {
                dsCalled = true;
                return Task.CompletedTask;
            });
            dsCalled.Should().BeTrue();
            dsCtx.ResponseTrailers.GetValue(CustomHeader.CorrelationId).Should().BeNull();

            await FluentActions.Invoking(() => interceptor.DuplexStreamingServerHandler<string, string>(
                    reqStream,
                    respStream,
                    new TestServerCallContext(),
                    (_, _, _) => throw new RpcException(new Status(StatusCode.DataLoss, "ds-rpc"))))
                .Should().ThrowAsync<RpcException>();

            await FluentActions.Invoking(() => interceptor.DuplexStreamingServerHandler<string, string>(
                    reqStream,
                    respStream,
                    new TestServerCallContext(),
                    (_, _, _) => throw new InvalidOperationException("ds-err")))
                .Should().ThrowAsync<InvalidOperationException>();
        }
    }

    // ==================== NormalizeExecutionContext (Headers, Claims, Permissions, HttpContext) ====================

    [Fact]
    public async Task NormalizeExecutionContext_Populates_From_Headers_Claims_And_Fallbacks()
    {
        SystemExecutionContextAccessor accessor = new();
        GrpcServerInterceptor interceptor = CreateInterceptor(
            accessor: accessor,
            licenseState: GrpcTestHelpers.CreateGrpcLicense());

        // Case 1: Values from headers + non-HttpContext entry in UserState -> falls back to GetHttpContext() catch -> null
        ISystemExecutionContext? captured1 = null;
        TestServerCallContext ctx1 = new(requestHeaders:
        [
            new Metadata.Entry(CustomHeader.CorrelationId, "corr-1"),
            new Metadata.Entry(CustomHeader.TenantId, " tenant-1 "),
            new Metadata.Entry(ClaimConstants.UserIdentifier, " hdr-uid "),
            new Metadata.Entry(ClaimConstants.Username, " hdr-user "),
            new Metadata.Entry(ClaimConstants.AccessToken, " tok-1 "),
            new Metadata.Entry(CustomHeader.ApiKey, " key-1 ")
        ]);
        ctx1.UserState["__HttpContext"] = "not-an-http-context";

        await interceptor.UnaryServerHandler("req", ctx1, (_, _) =>
        {
            captured1 = accessor.Get();
            return Task.FromResult("ok");
        });

        captured1.Should().NotBeNull();
        captured1!.CorrelationId.Should().Be("corr-1");
        captured1.TenantId.Should().Be("tenant-1");
        captured1.UserId.Should().Be("hdr-uid");
        captured1.Username.Should().Be("hdr-user");
        captured1.AccessToken.Should().Be("tok-1");
        captured1.ApiKey.Should().Be("key-1");
        captured1.IsAuthenticated.Should().BeTrue();
        captured1.Permissions.Should().BeEmpty();

        // Case 2: Values from HttpContext.User ClaimConstants + Permissions + Roles (with duplicates and blanks)
        ISystemExecutionContext? captured2 = null;
        DefaultHttpContext httpContext2 = new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimConstants.UserIdentifier, "claim-uid"),
                new Claim(ClaimConstants.Username, "claim-user"),
                new Claim(ClaimConstants.Permission, "orders.read"),
                new Claim(ClaimConstants.Permission, "ORDERS.READ"),
                new Claim(ClaimConstants.Permission, "   "),
                new Claim(ClaimTypes.Role, "admin"),
                new Claim("other_claim", "ignored")
            ], "Bearer"))
        };
        TestServerCallContext ctx2 = new();
        ctx2.UserState["__HttpContext"] = httpContext2;

        await interceptor.UnaryServerHandler("req", ctx2, (_, _) =>
        {
            captured2 = accessor.Get();
            return Task.FromResult("ok");
        });

        captured2!.UserId.Should().Be("claim-uid");
        captured2.Username.Should().Be("claim-user");
        captured2.IsAuthenticated.Should().BeTrue();
        captured2.Permissions.Should().BeEquivalentTo(["orders.read", "admin"]);

        // Case 3: Fallback to ClaimTypes.NameIdentifier and Identity.Name (unauthenticated identity, no accessToken)
        ISystemExecutionContext? captured3 = null;
        DefaultHttpContext httpContext3 = new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "name-id-3"),
                new Claim(ClaimTypes.Name, "identity-name-3")
            ]))
        };
        TestServerCallContext ctx3 = new();
        ctx3.UserState["__HttpContext"] = httpContext3;

        await interceptor.UnaryServerHandler("req", ctx3, (_, _) =>
        {
            captured3 = accessor.Get();
            return Task.FromResult("ok");
        });

        captured3!.UserId.Should().Be("name-id-3");
        captured3.Username.Should().Be("identity-name-3");
        captured3.IsAuthenticated.Should().BeFalse();
    }

    // ==================== ValidateTenantContext ====================

    [Fact]
    public async Task ValidateTenantContext_Enforces_MultiTenant_License_And_Security_Rules()
    {
        MTokenInfo multiTenantToken = new() { MultiTenantEnabled = true };

        // 1. Missing MultiTenant license
        GrpcServerInterceptor noMtLicense = CreateInterceptor(
            tokenInfo: multiTenantToken,
            licenseState: GrpcTestHelpers.CreateGrpcLicense(includeMultiTenant: false));

        (await FluentActions.Invoking(() => noMtLicense.UnaryServerHandler(
                "req",
                new TestServerCallContext(requestHeaders: [new Metadata.Entry(CustomHeader.TenantId, "t1")]),
                (_, _) => Task.FromResult("ok")))
            .Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.PermissionDenied);

        // 2. MultiTenant via ILicenseGuard
        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        GrpcServerInterceptor guardedMt = CreateInterceptor(
            tokenInfo: multiTenantToken,
            licenseGuard: guard);

        string guardedRes = await guardedMt.UnaryServerHandler(
            "req",
            new TestServerCallContext(requestHeaders: [new Metadata.Entry(CustomHeader.TenantId, "t1")]),
            (_, _) => Task.FromResult("ok"));
        guardedRes.Should().Be("ok");
        guard.Received(1).EnsureFeature(FreeTierFeatures.Premium.Grpc);
        guard.Received(1).EnsureFeature(FreeTierFeatures.Premium.MultiTenant);

        // 3. Licensed MultiTenant interceptor
        GrpcServerInterceptor mtInterceptor = CreateInterceptor(
            tokenInfo: multiTenantToken,
            licenseState: GrpcTestHelpers.CreateGrpcLicense(includeMultiTenant: true));

        // Missing tenant header -> Unauthenticated ("Tenant ID is required.")
        (await FluentActions.Invoking(() => mtInterceptor.UnaryServerHandler(
                "req",
                new TestServerCallContext(),
                (_, _) => Task.FromResult("ok")))
            .Should().ThrowAsync<RpcException>())
            .Which.Status.Should().Be(new Status(StatusCode.Unauthenticated, "Tenant ID is required."));

        // Authenticated user missing tenant claim (requireTenantClaim = true) -> Unauthenticated ("Tenant claim is required.")
        TestServerCallContext ctxMissingClaim = new(requestHeaders: [new Metadata.Entry(CustomHeader.TenantId, "t1")]);
        ctxMissingClaim.UserState["__HttpContext"] = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "Bearer"))
        };
        (await FluentActions.Invoking(() => mtInterceptor.UnaryServerHandler(
                "req",
                ctxMissingClaim,
                (_, _) => Task.FromResult("ok")))
            .Should().ThrowAsync<RpcException>())
            .Which.Status.Should().Be(new Status(StatusCode.Unauthenticated, "Tenant claim is required."));

        // Tenant mismatch -> PermissionDenied ("Tenant mismatch.")
        TestServerCallContext ctxMismatch = new(requestHeaders: [new Metadata.Entry(CustomHeader.TenantId, "t1")]);
        ctxMismatch.UserState["__HttpContext"] = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimConstants.TenantId, "t2")], "Bearer"))
        };
        (await FluentActions.Invoking(() => mtInterceptor.UnaryServerHandler(
                "req",
                ctxMismatch,
                (_, _) => Task.FromResult("ok")))
            .Should().ThrowAsync<RpcException>())
            .Which.Status.Should().Be(new Status(StatusCode.PermissionDenied, "Tenant mismatch."));

        // Matching tenant claim -> Succeeds
        TestServerCallContext ctxMatch = new(requestHeaders: [new Metadata.Entry(CustomHeader.TenantId, "t1")]);
        ctxMatch.UserState["__HttpContext"] = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimConstants.TenantId, "t1")], "Bearer"))
        };
        string matchRes = await mtInterceptor.UnaryServerHandler("req", ctxMatch, (_, _) => Task.FromResult("matched"));
        matchRes.Should().Be("matched");

        // RequireTenantClaimForAuthenticatedUser = false -> Succeeds even without tenant claim
        GrpcServerInterceptor mtOptionalClaim = CreateInterceptor(
            tokenInfo: multiTenantToken,
            licenseState: GrpcTestHelpers.CreateGrpcLicense(includeMultiTenant: true),
            multiTenantConfigs: new MultiTenantConfigs { RequireTenantClaimForAuthenticatedUser = false });
        TestServerCallContext ctxNoClaimAllowed = new(requestHeaders: [new Metadata.Entry(CustomHeader.TenantId, "t1")]);
        ctxNoClaimAllowed.UserState["__HttpContext"] = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "Bearer"))
        };
        string optRes = await mtOptionalClaim.UnaryServerHandler("req", ctxNoClaimAllowed, (_, _) => Task.FromResult("allowed"));
        optRes.Should().Be("allowed");
    }

    // ==================== EnforceRateLimit ====================

    [Fact]
    public async Task EnforceRateLimit_Throws_ResourceExhausted_When_Limit_Exceeded()
    {
        GrpcServicesConfig config = new()
        {
            Server = new GrpcServerConfig
            {
                RateLimit = new GrpcRateLimitConfig
                {
                    Enabled = true,
                    RequestsPerMinutePerApiKey = 1,
                    RequestsPerMinutePerTenant = 10
                }
            }
        };

        GrpcServerInterceptor interceptor = CreateInterceptor(
            licenseState: GrpcTestHelpers.CreateGrpcLicense(),
            grpcConfig: config,
            rateLimiter: new GrpcRateLimiter());

        Metadata headers = [new Metadata.Entry(CustomHeader.ApiKey, "rl-key")];
        string first = await interceptor.UnaryServerHandler("req", new TestServerCallContext(requestHeaders: headers), (_, _) => Task.FromResult("ok"));
        first.Should().Be("ok");

        (await FluentActions.Invoking(() => interceptor.UnaryServerHandler(
                "req",
                new TestServerCallContext(requestHeaders: headers),
                (_, _) => Task.FromResult("ok")))
            .Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.ResourceExhausted);
    }

    // ==================== ValidateMutualTls ====================

    [Fact]
    public async Task ValidateMutualTls_Enforces_Certificate_Presence_And_Thumbprint_Allowlist()
    {
        using X509Certificate2 cert = GrpcTestHelpers.CreateSelfSignedCertificate();
        string formattedThumbprint = string.Join(":", Enumerable.Range(0, cert.Thumbprint.Length / 2)
            .Select(i => cert.Thumbprint.Substring(i * 2, 2)))
            .ToLowerInvariant();

        // 1. Missing HttpContext / certificate -> Unauthenticated
        GrpcServerInterceptor mtlsAny = CreateInterceptor(
            licenseState: GrpcTestHelpers.CreateGrpcLicense(),
            grpcConfig: new GrpcServicesConfig
            {
                Server = new GrpcServerConfig
                {
                    RequireMutualTls = true,
                    AllowedClientCertificateThumbprints = []
                }
            });

        (await FluentActions.Invoking(() => mtlsAny.UnaryServerHandler("req", new TestServerCallContext(), (_, _) => Task.FromResult("ok")))
            .Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.Unauthenticated);

        TestServerCallContext ctxNoCert = new();
        ctxNoCert.UserState["__HttpContext"] = new DefaultHttpContext();
        (await FluentActions.Invoking(() => mtlsAny.UnaryServerHandler("req", ctxNoCert, (_, _) => Task.FromResult("ok")))
            .Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.Unauthenticated);

        // 2. Certificate present + empty allowlist -> Succeeds
        TestServerCallContext ctxWithCert = new();
        DefaultHttpContext httpWithCert = new();
        httpWithCert.Connection.ClientCertificate = cert;
        ctxWithCert.UserState["__HttpContext"] = httpWithCert;

        string anyRes = await mtlsAny.UnaryServerHandler("req", ctxWithCert, (_, _) => Task.FromResult("mtls-any-ok"));
        anyRes.Should().Be("mtls-any-ok");

        // 3. Certificate present + matching thumbprint (case-insensitive, colon-normalized) -> Succeeds
        GrpcServerInterceptor mtlsTrusted = CreateInterceptor(
            licenseState: GrpcTestHelpers.CreateGrpcLicense(),
            grpcConfig: new GrpcServicesConfig
            {
                Server = new GrpcServerConfig
                {
                    RequireMutualTls = true,
                    AllowedClientCertificateThumbprints = [formattedThumbprint]
                }
            });

        string trustedRes = await mtlsTrusted.UnaryServerHandler("req", ctxWithCert, (_, _) => Task.FromResult("mtls-trusted-ok"));
        trustedRes.Should().Be("mtls-trusted-ok");

        // 4. Certificate present + non-matching thumbprint -> PermissionDenied
        GrpcServerInterceptor mtlsUntrusted = CreateInterceptor(
            licenseState: GrpcTestHelpers.CreateGrpcLicense(),
            grpcConfig: new GrpcServicesConfig
            {
                Server = new GrpcServerConfig
                {
                    RequireMutualTls = true,
                    AllowedClientCertificateThumbprints = ["DE:AD:BE:EF"]
                }
            });

        (await FluentActions.Invoking(() => mtlsUntrusted.UnaryServerHandler("req", ctxWithCert, (_, _) => Task.FromResult("ok")))
            .Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
    }

    // ==================== MetadataExtensions ====================

    [Fact]
    public void MetadataExtensions_GetValue_Is_CaseInsensitive_And_Returns_Null_When_Missing()
    {
        Metadata metadata = [new Metadata.Entry("x-custom-header", "abc")];

        MetadataExtensions.GetValue(metadata, "X-CUSTOM-HEADER").Should().Be("abc");
        MetadataExtensions.GetValue(metadata, "x-missing").Should().BeNull();
    }
}
