using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.RuleEngine.DecisionTable.Feel;

namespace Muonroi.RuleEngine.DecisionTable.Tests.Feel;

public sealed class FeelCellEvaluatorTests
{
    private static IFeelCellEvaluator CreateSimplifiedEvaluator()
    {
        ServiceCollection services = new();
        services.AddDecisionTableEngine();
        using ServiceProvider provider = services.BuildServiceProvider();
        Type simplifiedType = typeof(DecisionTableExecutor).Assembly
            .GetType("Muonroi.RuleEngine.DecisionTable.Feel.SimplifiedFeelCellEvaluator")!;
        return (IFeelCellEvaluator)provider.GetRequiredService(simplifiedType);
    }

    private static IFeelCellEvaluator CreateFullEvaluator()
    {
        ServiceCollection services = new();
        services.AddDecisionTableEngine();
        using ServiceProvider provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IFeelCellEvaluator>();
    }

    [Fact]
    public void SimplifiedEvaluator_Evaluate_CoversWildcardsRangesBetweenListsOperatorsAndTypes()
    {
        IFeelCellEvaluator eval = CreateSimplifiedEvaluator();

        // Wildcards
        eval.Evaluate("", 123).Should().BeTrue();
        eval.Evaluate("-", 123).Should().BeTrue();
        eval.Evaluate("*", null).Should().BeTrue();
        eval.Evaluate("any", "x").Should().BeTrue();

        // Ranges: inclusive and exclusive bounds, non-numeric actual falls through
        eval.Evaluate("[10..20]", 10).Should().BeTrue();
        eval.Evaluate("[10..20]", 20).Should().BeTrue();
        eval.Evaluate("[10..20]", 21).Should().BeFalse();
        eval.Evaluate("(10..20)", 10).Should().BeFalse();
        eval.Evaluate("(10..20)", 20).Should().BeFalse();
        eval.Evaluate("(10..20)", 15).Should().BeTrue();
        eval.Evaluate("[10..20]", "not-a-number").Should().BeFalse();

        // Between
        eval.Evaluate("between 10 and 20", 10).Should().BeTrue();
        eval.Evaluate("between 10 and 20", 25).Should().BeFalse();
        eval.Evaluate("between 10 and 20", "abc").Should().BeFalse();

        // Lists: with and without 'in ', empty list falls through
        eval.Evaluate("in ('A', 'B')", "a").Should().BeTrue();
        eval.Evaluate("('A', 'B')", "C").Should().BeFalse();
        eval.Evaluate("()", "x").Should().BeFalse();

        // Numeric operators: >, >=, <, <=, !=, =
        eval.Evaluate("> 10", 11).Should().BeTrue();
        eval.Evaluate("> 10", 10).Should().BeFalse();
        eval.Evaluate(">= 10", 10).Should().BeTrue();
        eval.Evaluate("< 10", 9).Should().BeTrue();
        eval.Evaluate("<= 10", 10).Should().BeTrue();
        eval.Evaluate("!= 10", 11).Should().BeTrue();
        eval.Evaluate("!= 10", 10).Should().BeFalse();
        eval.Evaluate("= 10", 10).Should().BeTrue();
        eval.Evaluate("10", 10).Should().BeTrue();

        // Boolean comparisons
        eval.Evaluate("true", true).Should().BeTrue();
        eval.Evaluate("!= true", false).Should().BeTrue();
        eval.Evaluate("!= true", true).Should().BeFalse();

        // String comparisons
        eval.Evaluate("VIP", "vip").Should().BeTrue();
        eval.Evaluate("!= VIP", "BASIC").Should().BeTrue();
        eval.Evaluate("!= VIP", "VIP").Should().BeFalse();
        eval.Evaluate("VIP", null).Should().BeFalse();
    }

    [Fact]
    public void SimplifiedEvaluator_Validate_CoversValidAndInvalidExpressions()
    {
        IFeelCellEvaluator eval = CreateSimplifiedEvaluator();

        eval.Validate(null!).Should().BeNull();
        eval.Validate("").Should().BeNull();
        eval.Validate("-").Should().BeNull();
        eval.Validate("*").Should().BeNull();
        eval.Validate("any").Should().BeNull();
        eval.Validate("[1..10]").Should().BeNull();
        eval.Validate("between 1 and 10").Should().BeNull();
        eval.Validate(">= 5").Should().BeNull();
        eval.Validate("in (A, B)").Should().BeNull();
        eval.Validate("'hello'").Should().BeNull();

        eval.Validate("'unclosed").Should().NotBeNull();
        eval.Validate("(unbalanced").Should().NotBeNull();
    }

    [Fact]
    public void FullFeelCellEvaluator_Evaluate_CoversUnaryNormalizationCoercionFallbackAndEquality()
    {
        IFeelCellEvaluator eval = CreateFullEvaluator();

        // Wildcards (including null expression)
        eval.Evaluate(null!, 1).Should().BeTrue();
        eval.Evaluate("", 1).Should().BeTrue();
        eval.Evaluate("-", 1).Should().BeTrue();
        eval.Evaluate("*", 1).Should().BeTrue();
        eval.Evaluate("any", 1).Should().BeTrue();

        // Unary normalization: in, between, operator prefix, range unary
        eval.Evaluate("in (10, 20)", "10", "number").Should().BeTrue();
        eval.Evaluate("between 1 and 5", "3", "numeric").Should().BeTrue();
        eval.Evaluate(">= 18", "20", "number").Should().BeTrue();
        eval.Evaluate("[10..20]", "15", "number").Should().BeTrue();

        // Coercion for boolean, date, datetime, null input, null datatype, and failed coercion parses
        eval.Evaluate("= true", "true", "boolean").Should().BeTrue();
        eval.Evaluate("= false", "false", "bool").Should().BeTrue();
        eval.Evaluate("= 'bad'", "bad", "number").Should().BeTrue();
        eval.Evaluate("= 'bad'", "bad", "bool").Should().BeTrue();
        eval.Evaluate("= 'bad'", "bad", "date").Should().BeTrue();
        eval.Evaluate("= 'bad'", "bad", "datetime").Should().BeTrue();
        eval.Evaluate("= date('2025-03-15')", "2025-03-15", "date").Should().BeTrue();
        eval.Evaluate("= date and time('2025-03-15T10:00:00Z')", "2025-03-15T10:00:00Z", "datetime").Should().BeTrue();
        eval.Evaluate("= date and time('2025-03-15T10:00:00Z')", "2025-03-15T10:00:00Z", "date-time").Should().BeTrue();
        eval.Evaluate("= 10", null, "number").Should().BeFalse();

        // Non-boolean FEEL result compared via EqualsByValue (reference equal, null, numeric, string)
        eval.Evaluate("42", 42, "number").Should().BeTrue();
        eval.Evaluate("42", 41, "number").Should().BeFalse();
        eval.Evaluate("'gold'", "GOLD", "string").Should().BeTrue();
        eval.Evaluate("'gold'", null, "string").Should().BeFalse();
        eval.Evaluate("input", "exact", null).Should().BeTrue();

        // Fallback when FeelEvaluator returns null (e.g. expression with invalid FEEL token)
        eval.Evaluate("('A', 'B')", "A", "string").Should().BeTrue();
    }

    [Fact]
    public void FullFeelCellEvaluator_Validate_CoversAllDataTypesAndErrors()
    {
        IFeelCellEvaluator eval = CreateFullEvaluator();

        eval.Validate(null!).Should().BeNull();
        eval.Validate("").Should().BeNull();
        eval.Validate("-").Should().BeNull();
        eval.Validate(">= 10", "number").Should().BeNull();
        eval.Validate(">= 10", "numeric").Should().BeNull();
        eval.Validate("true", "boolean").Should().BeNull();
        eval.Validate("false", "bool").Should().BeNull();
        eval.Validate("date('2026-01-01')", "date").Should().BeNull();
        eval.Validate("date and time('2026-01-01T00:00:00Z')", "datetime").Should().BeNull();
        eval.Validate("date and time('2026-01-01T00:00:00Z')", "date-time").Should().BeNull();
        eval.Validate("'sample'", "string").Should().BeNull();
        eval.Validate("'sample'", null).Should().BeNull();

        // Invalid expression triggering fallback validation error
        eval.Validate("@@@ 'unclosed", "string").Should().NotBeNull();
        // Valid in fallback? Wait: "@@@" has even quotes & parens, so fallback returns null -> FullFeelCellEvaluator returns "Invalid FEEL expression."
        eval.Validate("@@@", "string").Should().Be("Invalid FEEL expression.");
    }
}
