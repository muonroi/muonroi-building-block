using System.Collections;
using FluentAssertions;
using Muonroi.RuleEngine.DecisionTable.Feel;

namespace Muonroi.RuleEngine.DecisionTable.Tests.Feel;

public sealed class FeelEvaluatorTests
{
    private sealed class OrderItem
    {
        public string Sku { get; init; } = string.Empty;
        public double Price { get; init; }
        public object?[] Weights { get; init; } = [];
    }

    private sealed class OrderPayload
    {
        public string CustomerField = "VIP";
        public List<OrderItem> Items { get; init; } = [];
        public OrderItem? Primary { get; init; }
    }

    [Fact]
    public void Evaluate_EmptyAndInvalidExpressions_ReturnFalseOrNull()
    {
        Dictionary<string, object> vars = [];

        FeelEvaluator.EvaluateValue("", vars).Should().BeNull();
        FeelEvaluator.EvaluateValue("   ", vars).Should().BeNull();
        FeelEvaluator.Evaluate("", vars).Should().BeFalse();

        // Unsupported token, trailing tokens, missing closing paren, unknown function, invalid syntax
        FeelEvaluator.EvaluateValue("@invalid", vars).Should().BeNull();
        FeelEvaluator.EvaluateValue("1 2", vars).Should().BeNull();
        FeelEvaluator.EvaluateValue("(1 + 2", vars).Should().BeNull();
        FeelEvaluator.EvaluateValue("unknown_fn(1)", vars).Should().BeNull();
        FeelEvaluator.EvaluateValue("1 +", vars).Should().BeNull();
        FeelEvaluator.EvaluateValue("{ 123: 1 }", vars).Should().BeNull();
        FeelEvaluator.EvaluateValue("x in [1..10", new Dictionary<string, object> { ["x"] = 5 }).Should().BeNull();
        FeelEvaluator.EvaluateValue("x in (1..10", new Dictionary<string, object> { ["x"] = 5 }).Should().BeNull();
    }

    [Fact]
    public void Evaluate_IfThenElse_And_PreprocessAliases()
    {
        Dictionary<string, object> vars = new() { ["age"] = 20, ["name"] = "hello world" };

        FeelEvaluator.EvaluateValue("if age >= 18 then 'adult' else 'minor'", vars).Should().Be("adult");
        FeelEvaluator.EvaluateValue("if age < 18 then 'adult' else 'minor'", vars).Should().Be("minor");
        FeelEvaluator.EvaluateValue("string length(name)", vars).Should().Be(11d);
        FeelEvaluator.EvaluateValue("upper case('abc')", vars).Should().Be("ABC");
        FeelEvaluator.EvaluateValue("lower case('ABC')", vars).Should().Be("abc");
        FeelEvaluator.EvaluateValue("starts with('hello', 'he')", vars).Should().Be(true);
        FeelEvaluator.EvaluateValue("ends with('hello', 'lo')", vars).Should().Be(true);
        FeelEvaluator.EvaluateValue("round(3.456, 2)", vars).Should().Be(3.46);
    }

    [Fact]
    public void Evaluate_ForExpressions_TopLevelAndNestedInParser()
    {
        Dictionary<string, object> vars = new()
        {
            ["nums"] = new object?[] { 1d, 2d, 3d },
            ["nonGen"] = new ArrayList { 10, 20 },
            ["scalar"] = 5,
            ["text"] = "abc"
        };

        // Top-level ascending and descending ranges
        ((object?[])FeelEvaluator.EvaluateValue("for i in 1..3 return i * 2", vars)!)
            .Should().Equal(2d, 4d, 6d);
        ((object?[])FeelEvaluator.EvaluateValue("for i in 3..1 return i", vars)!)
            .Should().Equal(3d, 2d, 1d);

        // Top-level list variable, non-generic enumerable, non-list source (falls through to parser -> fails EnsureEnd -> null)
        ((object?[])FeelEvaluator.EvaluateValue("for x in nums return x + 1", vars)!)
            .Should().Equal(2d, 3d, 4d);
        ((object?[])FeelEvaluator.EvaluateValue("for x in nonGen return x + 1", vars)!)
            .Should().Equal(11d, 21d);
        FeelEvaluator.EvaluateValue("for x in text return x", vars).Should().BeNull();
        FeelEvaluator.EvaluateValue("for x in scalar return x", vars).Should().BeNull();

        // Parser-level for expressions (wrapped in function call so top-level regex does not match)
        FeelEvaluator.EvaluateValue("sum(for x in nums return x * 2)", vars).Should().Be(12d);
        FeelEvaluator.EvaluateValue("sum(for x in [1, 2, 3] return x * 3)", vars).Should().Be(18d);
        FeelEvaluator.EvaluateValue("sum(for x in 1..4 return x)", vars).Should().Be(10d);
        FeelEvaluator.EvaluateValue("sum(for x in 4..1 return x)", vars).Should().Be(10d);
        FeelEvaluator.EvaluateValue("sum(for x in nonGen return x)", vars).Should().Be(30d);
        FeelEvaluator.EvaluateValue("count(for x in text return x)", vars).Should().BeNull();
        FeelEvaluator.EvaluateValue("count(for x in scalar return x)", vars).Should().BeNull();
        FeelEvaluator.EvaluateValue("sum(for x in (nums) return x)", vars).Should().Be(6d);

        // Parser-level for error paths
        FeelEvaluator.EvaluateValue("sum(for x in nums x)", vars).Should().BeNull();
    }

    [Fact]
    public void Evaluate_QuantifiedExpressions_TopLevelAndParserLevel()
    {
        Dictionary<string, object> vars = new()
        {
            ["nums"] = new object?[] { 2d, 4d, 6d },
            ["nonGen"] = new ArrayList { 1, 3, 5 },
            ["scalar"] = 42
        };

        // Top-level some / every
        FeelEvaluator.Evaluate("some x in nums satisfies x > 5", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("some x in nums satisfies x > 10", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("every x in nums satisfies x >= 2", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("every x in nums satisfies x > 3", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("some x in nonGen satisfies x = 3", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("some x in scalar satisfies x = 42", vars).Should().BeFalse();

        // Parser-level quantified expressions (inside parentheses)
        FeelEvaluator.Evaluate("(some x in nums satisfies x = 4)", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("(some x in nums satisfies x = 99)", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("(every x in nums satisfies x >= 2)", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("(every x in nums satisfies x > 4)", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("(some x in [1, 2, 3] satisfies x = 2)", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("(every x in nonGen satisfies x < 10)", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("(some x in (nums) satisfies x = 6)", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("(some x in scalar satisfies x = 1)", vars).Should().BeFalse();
        FeelEvaluator.EvaluateValue("(some x in nums x = 1)", vars).Should().BeNull();
    }

    [Fact]
    public void Evaluate_FilterContextBetweenInstanceOfAndLegacyPatterns()
    {
        Dictionary<string, object> vars = new()
        {
            ["nums"] = new object?[] { 1d, 5d, 10d, 15d },
            ["scalar"] = 5,
            ["score"] = 75,
            ["dScore"] = 75.0,
            ["code"] = "VIP",
            ["email"] = "user@example.com",
            ["d1"] = new DateOnly(2025, 5, 1),
            ["d2"] = new DateOnly(2025, 1, 1),
            ["d3"] = new DateOnly(2025, 12, 31),
            ["dt1"] = new DateTime(2025, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            ["dt2"] = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            ["dt3"] = new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc),
            ["t1"] = new TimeOnly(10, 0),
            ["ctx"] = new Dictionary<string, object> { ["a"] = 1 },
            ["nctx"] = new Dictionary<string, object?> { ["b"] = 2 },
            ["flag"] = true
        };

        // Filter expression
        ((object?[])FeelEvaluator.EvaluateValue("nums[item > 5]", vars)!).Should().Equal(10d, 15d);
        ((object?[])FeelEvaluator.EvaluateValue("[1, 2, 3, 4][item >= 3]", vars)!).Should().Equal(3d, 4d);
        // Numeric index inside brackets falls through to path resolution
        FeelEvaluator.EvaluateValue("nums[1]", vars).Should().Be(5d);
        // Non-list filter falls through
        FeelEvaluator.EvaluateValue("scalar[item > 1]", vars).Should().BeNull();

        // Context projection
        FeelEvaluator.EvaluateValue("{ a: 10, b: a + 5 }.b", vars).Should().Be(15d);
        FeelEvaluator.EvaluateValue("{ 'key': 42 }.key", vars).Should().Be(42d);
        FeelEvaluator.EvaluateValue("{}.missing", vars).Should().BeNull();

        // Between
        FeelEvaluator.Evaluate("score between 50 and 100", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("score between 80 and 100", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("d1 between d2 and d3", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("dt1 between dt2 and dt3", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("code between 'A' and 'Z'", vars).Should().BeTrue();

        // Instance of (all types + unknown)
        FeelEvaluator.Evaluate("score instance of number", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("code instance of string", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("flag instance of boolean", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("nums instance of list", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("ctx instance of context", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("nctx instance of context", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("d1 instance of date", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("dt1 instance of date", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("t1 instance of time", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("score instance of unknown", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("nonGenList instance of list", new Dictionary<string, object> { ["nonGenList"] = new ArrayList { 1 } }).Should().BeTrue();
        FeelEvaluator.EvaluateValue("{}", vars).Should().BeAssignableTo<IDictionary<string, object?>>();
        FeelEvaluator.EvaluateValue("today()", vars).Should().BeOfType<DateTime>();
        FeelEvaluator.EvaluateValue("'unclosed", vars).Should().Be("unclosed");
        FeelEvaluator.EvaluateValue("1.2.3", vars).Should().BeNull();
        FeelEvaluator.EvaluateValue("ctx.a", vars).Should().Be(1);
        FeelEvaluator.EvaluateValue("scalar[0]", vars).Should().Be("scalar[0]");
        FeelEvaluator.EvaluateValue("code[0]", vars).Should().Be("code[0]");

        // Legacy range, comparison, in-list, matches
        FeelEvaluator.Evaluate("score in [50..100]", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("dScore in [80..100]", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("missing in [1..10]", vars).Should().BeFalse();

        FeelEvaluator.Evaluate("score > 70", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("score >= 75", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("score < 80", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("score <= 75", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("score = 75", vars).Should().BeTrue();

        FeelEvaluator.Evaluate("code in (VIP, GOLD)", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("code in (BASIC, SILVER)", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("missing in (VIP, GOLD)", vars).Should().BeFalse();

        FeelEvaluator.Evaluate("email matches \"^[^@]+@example\\.com$\"", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("missing matches \"^foo$\"", vars).Should().BeFalse();
    }

    [Fact]
    public void Evaluate_BooleanLogicComparisonsArithmeticAndRanges()
    {
        DateTime baseDt = new(2025, 1, 10, 0, 0, 0, DateTimeKind.Utc);
        Dictionary<string, object> vars = new()
        {
            ["a"] = 10,
            ["b"] = 5,
            ["name"] = "MuonroiEngine",
            ["flagT"] = true,
            ["flagF"] = false,
            ["dt"] = baseDt,
            ["dt2"] = baseDt.AddDays(2),
            ["span1"] = TimeSpan.FromHours(5),
            ["span2"] = TimeSpan.FromHours(2),
            ["sbyteVal"] = (sbyte)1,
            ["byteVal"] = (byte)0,
            ["shortVal"] = (short)1,
            ["ushortVal"] = (ushort)0,
            ["uintVal"] = 1u,
            ["longVal"] = 1L,
            ["ulongVal"] = 0UL,
            ["floatVal"] = 1.5f,
            ["doubleVal"] = 0d,
            ["decVal"] = 1.5m,
            ["objVal"] = new object(),
            ["nullKey"] = null!
        };

        // Boolean operators
        FeelEvaluator.Evaluate("true or false", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("false or false", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("true and true", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("true and false", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("not false", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("not true", vars).Should().BeFalse();

        // ToBoolean across all numeric/object types
        FeelEvaluator.Evaluate("a", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("sbyteVal", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("byteVal", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("shortVal", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("ushortVal", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("uintVal", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("longVal", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("ulongVal", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("floatVal", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("doubleVal", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("decVal", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("objVal", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("'text'", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("''", vars).Should().BeFalse();

        // String comparison operators
        FeelEvaluator.Evaluate("name contains 'Engine'", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("name startswith 'Muon'", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("a != b", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("a = 10 and b = 5", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("a > b and b < a and a >= 10 and b <= 5", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("flagT = true and flagF != true", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("dt < dt2", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("nullKey = nullKey", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("nullKey != a", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("a != nullKey", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("nullKey between nullKey and nullKey", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("nullKey between 1 and 10", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("1 between nullKey and 10", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("5 between 5 and 5", vars).Should().BeTrue();
        FeelEvaluator.EvaluateValue("nullKey + 1", vars).Should().Be(1d);

        // Arithmetic & unary & division by zero & DateTime/TimeSpan arithmetic
        FeelEvaluator.EvaluateValue("a + b * 2 - 4 / 2", vars).Should().Be(18d);
        FeelEvaluator.EvaluateValue("-a", vars).Should().Be(-10d);
        FeelEvaluator.EvaluateValue("a / 0", vars).Should().Be(0d);
        FeelEvaluator.EvaluateValue(".5 + 1.5", vars).Should().Be(2d);
        FeelEvaluator.EvaluateValue("dt + span1", vars).Should().Be(baseDt + TimeSpan.FromHours(5));
        FeelEvaluator.EvaluateValue("dt - span1", vars).Should().Be(baseDt - TimeSpan.FromHours(5));
        FeelEvaluator.EvaluateValue("span1 + span2", vars).Should().Be(TimeSpan.FromHours(7));
        FeelEvaluator.EvaluateValue("span1 - span2", vars).Should().Be(TimeSpan.FromHours(3));

        // IN operator: all 4 bracket/paren range combos, list literals, empty parens, scalar
        FeelEvaluator.Evaluate("(a) in [10..20]", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("(a) in [10..20)", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("(a) in (10..20)", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("(a) in (5..10]", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("(a) in [5, 10, 15]", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("(a) in (5, 10, 15)", vars).Should().BeTrue();
        FeelEvaluator.Evaluate("(a) in ()", vars).Should().BeFalse();
        FeelEvaluator.Evaluate("(a) in 10", vars).Should().BeTrue();

        // List literal & range list literal
        ((object?[])FeelEvaluator.EvaluateValue("[]", vars)!).Should().BeEmpty();
        ((object?[])FeelEvaluator.EvaluateValue("[1..3]", vars)!).Should().Equal(1d, 2d, 3d);
        ((object?[])FeelEvaluator.EvaluateValue("[3..1]", vars)!).Should().Equal(3d, 2d, 1d);
        ((object?[])FeelEvaluator.EvaluateValue("[1, 2, 3]", vars)!).Should().Equal(1d, 2d, 3d);
    }

    [Fact]
    public void Evaluate_UserDefinedFunctions_And_PathResolutionWithObjectsAndJson()
    {
        using JsonDocument jsonDoc = JsonDocument.Parse("""
            {
                "arr": [10, "hi", true, false, [1, 2], {"x": 1}]
            }
            """);

        OrderPayload payload = new()
        {
            Items =
            [
                new OrderItem { Sku = "A", Price = 10, Weights = [1, 2] },
                new OrderItem { Sku = "B", Price = 25, Weights = [3] }
            ],
            Primary = new OrderItem { Sku = "P", Price = 99 }
        };

        Dictionary<string, object> vars = new()
        {
            ["order"] = payload,
            ["jarr"] = jsonDoc.RootElement.GetProperty("arr"),
            ["jstr"] = JsonDocument.Parse("\"hello\"").RootElement,
            ["dict"] = new Dictionary<string, object?> { ["nested"] = new Dictionary<string, object> { ["v"] = 7 } }
        };

        // Path resolution on POCO properties, public field, wildcard, index, nested lists, JsonElement
        FeelEvaluator.EvaluateValue("order.CustomerField", vars).Should().Be("VIP");
        FeelEvaluator.EvaluateValue("order.Primary.Price", vars).Should().Be(99d);
        FeelEvaluator.EvaluateValue("order.Items[0].Sku", vars).Should().Be("A");
        FeelEvaluator.EvaluateValue("order.Items[1].Price", vars).Should().Be(25d);
        FeelEvaluator.EvaluateValue("sum(order.Items[*].Price)", vars).Should().Be(35d);
        FeelEvaluator.EvaluateValue("sum(order.Items[*].Weights)", vars).Should().Be(6d);
        FeelEvaluator.EvaluateValue("jarr[0]", vars).Should().Be(10d);
        FeelEvaluator.EvaluateValue("jarr[1]", vars).Should().Be("hi");
        FeelEvaluator.EvaluateValue("jarr[2]", vars).Should().Be(true);
        FeelEvaluator.EvaluateValue("jarr[3]", vars).Should().Be(false);
        FeelEvaluator.EvaluateValue("jarr[4]", vars).Should().BeOfType<List<object?>>();
        FeelEvaluator.EvaluateValue("jstr[0]", vars).Should().Be("jstr[0]");
        FeelEvaluator.EvaluateValue("dict.nested.v", vars).Should().Be(7);

        // User-defined functions in context (with args, 0 args, nested parens/brackets/braces, errors)
        FeelEvaluator.EvaluateValue("{ add: function(x, y) x + y, res: add(3, 4) }.res", vars).Should().Be(7d);
        FeelEvaluator.EvaluateValue("{ constFn: function() (1 + 2), res: constFn() }.res", vars).Should().Be(3d);
        FeelEvaluator.EvaluateValue("{ fmt: function(s) [s, { k: 'v' }], res: fmt('hi') }.res", vars).Should().NotBeNull();
        FeelEvaluator.EvaluateValue("{ bad: function(123) 1 }", vars).Should().BeNull();
        FeelEvaluator.EvaluateValue("{ bad: function(x) }", vars).Should().BeNull();
    }
}
