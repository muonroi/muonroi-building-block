using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Muonroi.Caching.Abstractions.Distributed;
using Muonroi.Core.Abstractions.Context;
using NSubstitute;
using AuthZResult = Muonroi.AuthZ.Authorization.AuthorizationResult;

namespace Muonroi.AuthZ.Tests;

public class MuonroiAuthorizationHandlerTests
{
    private static IAuthorizationHandler CreateHandler(
        IAuthorizationPolicyEvaluator evaluator,
        ISystemExecutionContextAccessor contextAccessor)
    {
        ServiceCollection services = [];
        services.AddSingleton(Substitute.For<IMCacheService>());
        services.AddMAuthorizationRuleEngine();
        services.AddSingleton(evaluator);
        services.AddSingleton(contextAccessor);

        ServiceProvider provider = services.BuildServiceProvider();
        return provider.GetServices<IAuthorizationHandler>()
            .Single(h => h.GetType().Name == "MuonroiAuthorizationHandler");
    }

    [Fact]
    public async Task HandleAsync_WhenEvaluatorAllows_SucceedsAndMapsPrincipalClaims()
    {
        AuthorizationRuleContext? captured = null;
        IAuthorizationPolicyEvaluator evaluator = Substitute.For<IAuthorizationPolicyEvaluator>();
        evaluator.EvaluateAsync(
                Arg.Do<AuthorizationRuleContext>(ctx => captured = ctx),
                Arg.Any<CancellationToken>())
            .Returns(AuthZResult.Allow());

        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        accessor.Get().Returns(SystemExecutionContext.Empty.With(userId: "fallback-user", tenantId: "fallback-tenant"));

        ClaimsPrincipal user = new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "claim-user-1"),
            new Claim("tenant_id", "claim-tenant-1"),
            new Claim(ClaimTypes.Role, "admin"),
            new Claim(ClaimTypes.Role, "billing"),
            new Claim("department", "engineering"),
            new Claim("department", "platform")
        ], "TestAuth"));

        MuonroiAuthorizationRequirement requirement = new("invoices", "approve");
        AuthorizationHandlerContext authContext = new([requirement], user, resource: null);
        IAuthorizationHandler handler = CreateHandler(evaluator, accessor);

        await handler.HandleAsync(authContext);

        authContext.HasSucceeded.Should().BeTrue();
        authContext.HasFailed.Should().BeFalse();
        captured.Should().NotBeNull();
        captured!.UserId.Should().Be("claim-user-1");
        captured.TenantId.Should().Be("claim-tenant-1");
        captured.Resource.Should().Be("invoices");
        captured.Action.Should().Be("approve");
        captured.Roles.Should().BeEquivalentTo(["admin", "billing"]);
        captured.Claims.Should().ContainKey("department").WhoseValue.Should().Be("engineering");
    }

    [Fact]
    public async Task HandleAsync_WhenIdentityClaimsMissing_FallsBackToExecutionContext()
    {
        AuthorizationRuleContext? captured = null;
        IAuthorizationPolicyEvaluator evaluator = Substitute.For<IAuthorizationPolicyEvaluator>();
        evaluator.EvaluateAsync(
                Arg.Do<AuthorizationRuleContext>(ctx => captured = ctx),
                Arg.Any<CancellationToken>())
            .Returns(AuthZResult.Allow());

        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        accessor.Get().Returns(SystemExecutionContext.Empty.With(userId: "exec-user", tenantId: "exec-tenant"));

        ClaimsPrincipal user = new(new ClaimsIdentity());
        MuonroiAuthorizationRequirement requirement = new("orders", "read");
        AuthorizationHandlerContext authContext = new([requirement], user, resource: null);
        IAuthorizationHandler handler = CreateHandler(evaluator, accessor);

        await handler.HandleAsync(authContext);

        authContext.HasSucceeded.Should().BeTrue();
        captured!.UserId.Should().Be("exec-user");
        captured.TenantId.Should().Be("exec-tenant");
        captured.Roles.Should().BeEmpty();
    }

    [Fact]
    public async Task HandleAsync_WhenClaimsAndExecutionContextMissing_DefaultsUserIdAndTenantIdToEmpty()
    {
        AuthorizationRuleContext? captured = null;
        IAuthorizationPolicyEvaluator evaluator = Substitute.For<IAuthorizationPolicyEvaluator>();
        evaluator.EvaluateAsync(
                Arg.Do<AuthorizationRuleContext>(ctx => captured = ctx),
                Arg.Any<CancellationToken>())
            .Returns(AuthZResult.Allow());

        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        accessor.Get().Returns(SystemExecutionContext.Empty);

        ClaimsPrincipal user = new(new ClaimsIdentity());
        MuonroiAuthorizationRequirement requirement = new("reports", "export");
        AuthorizationHandlerContext authContext = new([requirement], user, resource: null);
        IAuthorizationHandler handler = CreateHandler(evaluator, accessor);

        await handler.HandleAsync(authContext);

        authContext.HasSucceeded.Should().BeTrue();
        captured!.UserId.Should().BeEmpty();
        captured.TenantId.Should().BeEmpty();
    }

    [Fact]
    public async Task HandleAsync_WhenEvaluatorDeniesWithReason_FailsWithProvidedReason()
    {
        IAuthorizationPolicyEvaluator evaluator = Substitute.For<IAuthorizationPolicyEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<AuthorizationRuleContext>(), Arg.Any<CancellationToken>())
            .Returns(AuthZResult.Deny("Tenant mismatch"));

        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        accessor.Get().Returns(SystemExecutionContext.Empty);

        MuonroiAuthorizationRequirement requirement = new("orders", "delete");
        AuthorizationHandlerContext authContext = new([requirement], new ClaimsPrincipal(), resource: null);
        IAuthorizationHandler handler = CreateHandler(evaluator, accessor);

        await handler.HandleAsync(authContext);

        authContext.HasSucceeded.Should().BeFalse();
        authContext.HasFailed.Should().BeTrue();
        authContext.FailureReasons.Should().ContainSingle().Which.Message.Should().Be("Tenant mismatch");
    }

    [Fact]
    public async Task HandleAsync_WhenEvaluatorDeniesWithNullReason_FailsWithDefaultDeniedMessage()
    {
        IAuthorizationPolicyEvaluator evaluator = Substitute.For<IAuthorizationPolicyEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<AuthorizationRuleContext>(), Arg.Any<CancellationToken>())
            .Returns(AuthZResult.Deny(null!));

        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        accessor.Get().Returns(SystemExecutionContext.Empty);

        MuonroiAuthorizationRequirement requirement = new("orders", "delete");
        AuthorizationHandlerContext authContext = new([requirement], new ClaimsPrincipal(), resource: null);
        IAuthorizationHandler handler = CreateHandler(evaluator, accessor);

        await handler.HandleAsync(authContext);

        authContext.HasFailed.Should().BeTrue();
        authContext.FailureReasons.Should().ContainSingle().Which.Message.Should().Be("Denied");
    }
}
