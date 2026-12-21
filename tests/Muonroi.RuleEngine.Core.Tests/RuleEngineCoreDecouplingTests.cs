using System.Reflection;

namespace Muonroi.RuleEngine.Core.Tests;

public sealed class RuleEngineCoreDecouplingTests
{
    public sealed record DecouplingRuleContext(string Value);

    public interface IDecouplingRuleSubInterface : IRule<DecouplingRuleContext>;

    public abstract class AbstractDecouplingRule : IRule<DecouplingRuleContext>
    {
        public abstract string Code { get; }
    }

    public sealed class OpenGenericDecouplingRule<T> : IRule<T>
    {
        public string Code => "OPEN_GENERIC_RULE";
    }

    [RuleGroup("decoupling-group")]
    public sealed class ConcreteDecouplingRule : IRule<DecouplingRuleContext>
    {
        public string Code => "DECOUPLING_CONCRETE_RULE";

        public Task<RuleResult> EvaluateAsync(
            DecouplingRuleContext ctx,
            FactBag facts,
            CancellationToken ct)
        {
            facts["decoupled"] = ctx.Value;
            return Task.FromResult(RuleResult.Passed());
        }
    }

    public sealed class ConcreteDecouplingHook : IHookHandler<DecouplingRuleContext>
    {
        public Task HandleAsync(
            HookPoint point,
            IRule<DecouplingRuleContext> rule,
            RuleResult result,
            FactBag facts,
            DecouplingRuleContext context,
            TimeSpan? duration = null,
            CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void RuleEngineCoreAssembly_HasZeroForbiddenReferences()
    {
        string[] forbiddenPatterns =
        [
            "Scrutor",
            "Muonroi.Integration.Connectors",
            "MailKit",
            "MimeKit",
            "BouncyCastle",
            "StackExchange.Redis"
        ];

        Assembly coreAssembly = typeof(RuleOrchestrator<>).Assembly;
        string[] referencedNames = coreAssembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        string[] violations = referencedNames
            .Where(name => forbiddenPatterns.Any(pattern =>
                name.Contains(pattern, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        Assert.Empty(violations);
    }

    [Fact]
    public async Task AddRulesFromAssemblies_DiscoversAndRegistersConcreteRulesAndHooksCleanly()
    {
        ServiceCollection services = new();
        services.AddRulesFromAssemblies(typeof(RuleEngineCoreDecouplingTests).Assembly);

        ServiceDescriptor ruleDescriptor = Assert.Single(
            services,
            d => d.ServiceType == typeof(IRule<DecouplingRuleContext>) && !d.IsKeyedService);
        Assert.Equal(typeof(ConcreteDecouplingRule), ruleDescriptor.ImplementationType);
        Assert.Equal(ServiceLifetime.Scoped, ruleDescriptor.Lifetime);

        ServiceDescriptor hookDescriptor = Assert.Single(
            services,
            d => d.ServiceType == typeof(IHookHandler<DecouplingRuleContext>) && !d.IsKeyedService);
        Assert.Equal(typeof(ConcreteDecouplingHook), hookDescriptor.ImplementationType);
        Assert.Equal(ServiceLifetime.Scoped, hookDescriptor.Lifetime);

        Assert.DoesNotContain(services, d => !d.IsKeyedService && d.ImplementationType == typeof(AbstractDecouplingRule));
        Assert.DoesNotContain(services, d => !d.IsKeyedService && d.ImplementationType == typeof(OpenGenericDecouplingRule<>));
        Assert.DoesNotContain(services, d => !d.IsKeyedService && d.ImplementationType == typeof(IDecouplingRuleSubInterface));

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();

        IRule<DecouplingRuleContext> resolvedRule = Assert.Single(
            scope.ServiceProvider.GetServices<IRule<DecouplingRuleContext>>());
        Assert.IsType<ConcreteDecouplingRule>(resolvedRule);

        IHookHandler<DecouplingRuleContext> resolvedHook = Assert.Single(
            scope.ServiceProvider.GetServices<IHookHandler<DecouplingRuleContext>>());
        Assert.IsType<ConcreteDecouplingHook>(resolvedHook);

        IRule<DecouplingRuleContext> keyedRule = Assert.Single(
            scope.ServiceProvider.GetKeyedServices<IRule<DecouplingRuleContext>>("decoupling-group"));
        Assert.IsType<ConcreteDecouplingRule>(keyedRule);

        FactBag facts = new();
        RuleResult result = await resolvedRule.EvaluateAsync(
            new DecouplingRuleContext("ok"),
            facts,
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("ok", facts.Get<string>("decoupled"));
    }

    [Fact]
    public void AddRulesFromAssemblies_NullArguments_ThrowMArgumentException()
    {
        IServiceCollection? nullServices = null;
        Assert.Throws<MArgumentException>(() => nullServices!.AddRulesFromAssemblies(typeof(RuleEngineCoreDecouplingTests).Assembly));

        ServiceCollection services = new();
        Assembly[]? nullAssemblies = null;
        Assert.Throws<MArgumentException>(() => services.AddRulesFromAssemblies(nullAssemblies!));
    }
}
