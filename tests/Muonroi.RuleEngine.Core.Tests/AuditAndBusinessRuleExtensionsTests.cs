using System.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Muonroi.RuleEngine.Abstractions.Models;
using Muonroi.RuleEngine.Core.Extensions;

namespace Muonroi.RuleEngine.Core.Tests;

public sealed class AuditAndBusinessRuleExtensionsTests
{
    private sealed class StubRule(string? name) : IRule<string>
    {
        public string Code => "STUB";
        public int Order => 0;
        public IReadOnlyList<string> DependsOn => [];
        public HookPoint HookPoint => HookPoint.BeforeRule;
        public RuleType Type => RuleType.Validation;
        public string Name => name!;
        public IEnumerable<Type> Dependencies => [];

        public Task<RuleResult> EvaluateAsync(string context, FactBag facts, CancellationToken cancellationToken = default)
            => Task.FromResult(RuleResult.Passed());

        public Task ExecuteAsync(string context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class CountingBusinessRule<TContext>(string code, Func<TContext, bool> predicate) : IBusinessRule<TContext>
    {
        public int CallCount { get; private set; }
        public string Code { get; } = code;

        public Task<bool> IsSatisfiedAsync(TContext context, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(predicate(context));
        }
    }

    [Fact]
    public async Task RuleAuditLogger_OnRuleMatchedAndFired_LogsWithAndWithoutActivityAndLogger()
    {
        IMLog<RuleAuditLogger<string>> logger = Substitute.For<IMLog<RuleAuditLogger<string>>>();
        RuleAuditLogger<string> auditLogger = new(logger);
        FactBag facts = new();
        facts["a"] = 1;

        IReadOnlyDictionary<string, (object? OldValue, object? NewValue)> changes =
            new Dictionary<string, (object? OldValue, object? NewValue)>
            {
                ["a"] = (null, 1)
            };

        // Without active Activity, with non-null rule name
        await auditLogger.OnRuleMatchedAsync(new StubRule("RuleA"), "ctx", facts);
        await auditLogger.OnRuleFiredAsync(new StubRule("RuleA"), RuleResult.Passed(), facts, changes, "ctx", TimeSpan.FromMilliseconds(12));

        // With active Activity and null rule name
        using (Activity activity = new Activity("test-op").Start())
        {
            await auditLogger.OnRuleMatchedAsync(new StubRule(null), "ctx", facts);
            await auditLogger.OnRuleFiredAsync(new StubRule(null), RuleResult.Failure("err"), facts, changes, "ctx", TimeSpan.FromMilliseconds(5));
        }

        logger.Received(4).Info(Arg.Any<string>(), Arg.Any<object?[]>());

        // With null logger (defensive null-conditional branch)
        RuleAuditLogger<string> nullLoggerAudit = new(null!);
        await nullLoggerAudit.OnRuleMatchedAsync(new StubRule("RuleB"), "ctx", facts);
        await nullLoggerAudit.OnRuleFiredAsync(new StubRule("RuleB"), RuleResult.Passed(), facts, changes, "ctx", TimeSpan.Zero);
    }

    [Fact]
    public async Task AuditTrailHook_HandleAsync_CoversProjectorDurationRuleNameAndLoggerBranches()
    {
        IMLog<AuditTrailHook<string>> logger = Substitute.For<IMLog<AuditTrailHook<string>>>();
        FactBag facts = new();
        facts["k"] = "v";

        // With projector returning non-null, duration non-null, rule name non-null
        AuditTrailHook<string> hookWithProjector = new(logger, ctx => new { Length = ctx.Length });
        await hookWithProjector.HandleAsync(HookPoint.AfterRule, new StubRule("Rule1"), RuleResult.Passed(), facts, "hello", TimeSpan.FromMilliseconds(25));

        // Without projector (minimal == null -> "<null>"), duration null (-> 0d), rule name null (-> "")
        AuditTrailHook<string> hookWithoutProjector = new(logger);
        await hookWithoutProjector.HandleAsync(HookPoint.BeforeRule, new StubRule(null), RuleResult.Failure("bad"), facts, "hello", null);

        // With projector returning null
        AuditTrailHook<string> hookNullProjection = new(logger, _ => null);
        await hookNullProjection.HandleAsync(HookPoint.Error, new StubRule("Rule2"), RuleResult.Failure("err"), facts, "hello", TimeSpan.FromMilliseconds(1));

        logger.Received(3).Info(Arg.Any<string>(), Arg.Any<object?[]>());

        // With null logger
        AuditTrailHook<string> nullLoggerHook = new(null!);
        await nullLoggerHook.HandleAsync(HookPoint.AfterRule, new StubRule("Rule3"), RuleResult.Passed(), facts, "hello", null);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public async Task BusinessRuleExtensions_And_EvaluatesLogicalAnd(bool leftVal, bool rightVal, bool expected)
    {
        CountingBusinessRule<int> left = new("L", _ => leftVal);
        CountingBusinessRule<int> right = new("R", _ => rightVal);

        IBusinessRule<int> combined = left.And(right);

        Assert.Equal("L AND R", combined.Code);
        Assert.Equal(expected, await combined.IsSatisfiedAsync(1));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task BusinessRuleExtensions_Or_EvaluatesLogicalOr(bool leftVal, bool rightVal, bool expected)
    {
        CountingBusinessRule<int> left = new("L", _ => leftVal);
        CountingBusinessRule<int> right = new("R", _ => rightVal);

        IBusinessRule<int> combined = left.Or(right);

        Assert.Equal("L OR R", combined.Code);
        Assert.Equal(expected, await combined.IsSatisfiedAsync(1));
    }

    [Fact]
    public async Task BusinessRuleExtensions_Cache_CachesResultWithDefaultAndCustomDurationAndHandlesNullContext()
    {
        using MemoryCache cache = new(new MemoryCacheOptions());
        CountingBusinessRule<string?> inner = new("CHK", s => s?.Length > 0);

        IBusinessRule<string?> cachedDefault = inner.Cache(cache);
        Assert.Equal("CHK", cachedDefault.Code);

        bool first = await cachedDefault.IsSatisfiedAsync("abc");
        bool second = await cachedDefault.IsSatisfiedAsync("abc");
        Assert.True(first);
        Assert.True(second);
        Assert.Equal(1, inner.CallCount);

        // Null context branch: context?.GetHashCode() ?? 0
        bool nullFirst = await cachedDefault.IsSatisfiedAsync(null);
        bool nullSecond = await cachedDefault.IsSatisfiedAsync(null);
        Assert.False(nullFirst);
        Assert.False(nullSecond);
        Assert.Equal(2, inner.CallCount);

        // Explicit custom duration
        CountingBusinessRule<int> innerInt = new("INT", x => x > 10);
        IBusinessRule<int> cachedCustom = innerInt.Cache(cache, TimeSpan.FromSeconds(30));
        Assert.True(await cachedCustom.IsSatisfiedAsync(20));
        Assert.True(await cachedCustom.IsSatisfiedAsync(20));
        Assert.Equal(1, innerInt.CallCount);
    }

    [Fact]
    public async Task BusinessRuleExtensions_Adapt_MapsOuterContextToInnerContext()
    {
        CountingBusinessRule<int> inner = new("POSITIVE", x => x > 0);
        IBusinessRule<string> adapted = inner.Adapt<string, int>(s => s.Length);

        Assert.Equal("POSITIVE", adapted.Code);
        Assert.True(await adapted.IsSatisfiedAsync("hello"));
        Assert.False(await adapted.IsSatisfiedAsync(string.Empty));
        Assert.Equal(2, inner.CallCount);
    }
}
