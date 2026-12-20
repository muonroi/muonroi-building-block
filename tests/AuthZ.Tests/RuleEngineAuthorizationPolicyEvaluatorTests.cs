using FluentAssertions;
using Muonroi.Caching.Abstractions.Distributed;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Logging.Abstractions;
using Muonroi.RuleEngine.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Muonroi.AuthZ.Tests;

public class RuleEngineAuthorizationPolicyEvaluatorTests
{
    private static IAuthorizationPolicyEvaluator CreateEvaluator(
        IMRuleOrchestrator<AuthorizationRuleContext> orchestrator,
        IMCacheService cacheService,
        bool includeLogger = true,
        Action<IServiceCollection>? configureAdditional = null)
    {
        ServiceCollection services = [];
        services.AddSingleton(orchestrator);
        services.AddSingleton(cacheService);

        if (includeLogger)
        {
            services.AddSingleton(typeof(IMLog<>), typeof(NullMLog<>));
        }

        configureAdditional?.Invoke(services);
        services.AddMAuthorizationRuleEngine();

        ServiceProvider provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IAuthorizationPolicyEvaluator>();
    }

    private static AuthorizationRuleContext CreateContext() => new()
    {
        UserId = "user-42",
        TenantId = "tenant-1",
        Resource = "orders",
        Action = "write"
    };

    [Fact]
    public async Task EvaluateAsync_WhenContextIsNull_ThrowsMArgumentException()
    {
        IMRuleOrchestrator<AuthorizationRuleContext> orchestrator = Substitute.For<IMRuleOrchestrator<AuthorizationRuleContext>>();
        IMCacheService cache = Substitute.For<IMCacheService>();
        IAuthorizationPolicyEvaluator evaluator = CreateEvaluator(orchestrator, cache);

        Func<Task> act = () => evaluator.EvaluateAsync(null!);

        await act.Should().ThrowAsync<MArgumentException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EvaluateAsync_WhenCacheHit_ReturnsCachedDecisionWithoutInvokingOrchestrator(bool withLogger)
    {
        IMRuleOrchestrator<AuthorizationRuleContext> orchestrator = Substitute.For<IMRuleOrchestrator<AuthorizationRuleContext>>();
        IMCacheService cache = Substitute.For<IMCacheService>();
        AuthorizationResult cached = AuthorizationResult.Allow();
        cache.GetAsync<AuthorizationResult>("user-42:orders:write", Arg.Any<CancellationToken>())
            .Returns(cached);

        IAuthorizationPolicyEvaluator evaluator = CreateEvaluator(orchestrator, cache, includeLogger: withLogger);

        AuthorizationResult result = await evaluator.EvaluateAsync(CreateContext());

        result.Should().BeSameAs(cached);
        await orchestrator.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
        await cache.DidNotReceiveWithAnyArgs().SetAsync<AuthorizationResult>(default!, default!, default, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EvaluateAsync_WhenOrchestratorSucceeds_ReturnsAllowAndCachesDecision(bool withLogger)
    {
        IMRuleOrchestrator<AuthorizationRuleContext> orchestrator = Substitute.For<IMRuleOrchestrator<AuthorizationRuleContext>>();
        IMCacheService cache = Substitute.For<IMCacheService>();
        cache.GetAsync<AuthorizationResult>("user-42:orders:write", Arg.Any<CancellationToken>())
            .Returns((AuthorizationResult?)null);
        orchestrator.ExecuteAsync(Arg.Any<AuthorizationRuleContext>(), Arg.Any<CancellationToken>())
            .Returns(OrchestratorResult.Success(ExecutionMode.AllOrNothing, new FactBag(), new Dictionary<string, RuleResult>()));

        CacheEntryOptions? capturedOptions = null;
        cache.SetAsync(
                "user-42:orders:write",
                Arg.Any<AuthorizationResult>(),
                Arg.Do<CacheEntryOptions?>(o => capturedOptions = o),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        IAuthorizationPolicyEvaluator evaluator = CreateEvaluator(orchestrator, cache, includeLogger: withLogger);

        AuthorizationResult result = await evaluator.EvaluateAsync(CreateContext());

        result.IsAuthorized.Should().BeTrue();
        result.DeniedReason.Should().BeNull();
        capturedOptions.Should().NotBeNull();
        capturedOptions!.AbsoluteExpirationRelativeToNow.Should().Be(TimeSpan.FromMinutes(1));
        capturedOptions.KeyNamespace.Should().Be("authz:decision");
        capturedOptions.TenantScoped.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EvaluateAsync_WhenOrchestratorFailsWithErrors_ReturnsDenyWithFirstErrorAndCaches(bool withLogger)
    {
        IMRuleOrchestrator<AuthorizationRuleContext> orchestrator = Substitute.For<IMRuleOrchestrator<AuthorizationRuleContext>>();
        IMCacheService cache = Substitute.For<IMCacheService>();
        cache.GetAsync<AuthorizationResult>("user-42:orders:write", Arg.Any<CancellationToken>())
            .Returns((AuthorizationResult?)null);
        orchestrator.ExecuteAsync(Arg.Any<AuthorizationRuleContext>(), Arg.Any<CancellationToken>())
            .Returns(OrchestratorResult.Failure(
                ExecutionMode.AllOrNothing,
                new FactBag(),
                new Dictionary<string, RuleResult>(),
                ["Missing write scope", "Secondary error"],
                []));

        IAuthorizationPolicyEvaluator evaluator = CreateEvaluator(orchestrator, cache, includeLogger: withLogger);

        AuthorizationResult result = await evaluator.EvaluateAsync(CreateContext());

        result.IsAuthorized.Should().BeFalse();
        result.DeniedReason.Should().Be("Missing write scope");
        await cache.Received(1).SetAsync(
            "user-42:orders:write",
            Arg.Is<AuthorizationResult>(r => !r.IsAuthorized && r.DeniedReason == "Missing write scope"),
            Arg.Any<CacheEntryOptions?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EvaluateAsync_WhenOrchestratorFailsWithoutErrors_UsesFallbackDenyReason()
    {
        IMRuleOrchestrator<AuthorizationRuleContext> orchestrator = Substitute.For<IMRuleOrchestrator<AuthorizationRuleContext>>();
        IMCacheService cache = Substitute.For<IMCacheService>();
        cache.GetAsync<AuthorizationResult>("user-42:orders:write", Arg.Any<CancellationToken>())
            .Returns((AuthorizationResult?)null);
        orchestrator.ExecuteAsync(Arg.Any<AuthorizationRuleContext>(), Arg.Any<CancellationToken>())
            .Returns(OrchestratorResult.Failure(
                ExecutionMode.AllOrNothing,
                new FactBag(),
                new Dictionary<string, RuleResult>(),
                [],
                []));

        IAuthorizationPolicyEvaluator evaluator = CreateEvaluator(orchestrator, cache);

        AuthorizationResult result = await evaluator.EvaluateAsync(CreateContext());

        result.IsAuthorized.Should().BeFalse();
        result.DeniedReason.Should().Be("Authorization rule denied access");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EvaluateAsync_WhenOrchestratorThrows_ReturnsDenyWithEvaluationFailed(bool withLogger)
    {
        IMRuleOrchestrator<AuthorizationRuleContext> orchestrator = Substitute.For<IMRuleOrchestrator<AuthorizationRuleContext>>();
        IMCacheService cache = Substitute.For<IMCacheService>();
        cache.GetAsync<AuthorizationResult>("user-42:orders:write", Arg.Any<CancellationToken>())
            .Returns((AuthorizationResult?)null);
        orchestrator.ExecuteAsync(Arg.Any<AuthorizationRuleContext>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Rule engine boom"));

        IAuthorizationPolicyEvaluator evaluator = CreateEvaluator(orchestrator, cache, includeLogger: withLogger);

        AuthorizationResult result = await evaluator.EvaluateAsync(CreateContext());

        result.IsAuthorized.Should().BeFalse();
        result.DeniedReason.Should().Be("Authorization evaluation failed");
    }

    [Fact]
    public async Task EvaluateAsync_WithDefaultOrchestratorAdapter_ExecutesRegisteredRules()
    {
        IMCacheService cache = Substitute.For<IMCacheService>();
        cache.GetAsync<AuthorizationResult>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((AuthorizationResult?)null);

        ServiceCollection services = [];
        services.AddSingleton(cache);
        services.AddScoped<IRule<AuthorizationRuleContext>, AdminOnlyRule>();
        services.AddMAuthorizationRuleEngine();

        using ServiceProvider provider = services.BuildServiceProvider();
        IAuthorizationPolicyEvaluator evaluator = provider.GetRequiredService<IAuthorizationPolicyEvaluator>();

        AuthorizationResult allowed = await evaluator.EvaluateAsync(new AuthorizationRuleContext
        {
            UserId = "admin-1",
            Resource = "orders",
            Action = "delete",
            Roles = ["admin"]
        });

        AuthorizationResult denied = await evaluator.EvaluateAsync(new AuthorizationRuleContext
        {
            UserId = "guest-1",
            Resource = "orders",
            Action = "delete",
            Roles = ["viewer"]
        });

        allowed.IsAuthorized.Should().BeTrue();
        denied.IsAuthorized.Should().BeFalse();
        denied.DeniedReason.Should().Be("Admin role required");
    }

    private sealed class AdminOnlyRule : IRule<AuthorizationRuleContext>
    {
        public string Code => "ADMIN_ONLY";

        public Task<RuleResult> EvaluateAsync(AuthorizationRuleContext ctx, FactBag facts, CancellationToken ct)
        {
            return ctx.Roles.Contains("admin")
                ? Task.FromResult(RuleResult.Passed())
                : Task.FromResult(RuleResult.Failure("Admin role required"));
        }
    }
}
