using System.Linq.Expressions;
using Muonroi.RuleEngine.Runtime.Compilation.JavaScript;

namespace Muonroi.RuleEngine.Runtime.Tests;

public class FeelAndJintCompilerCoverageTests
{
    private sealed class SamplePoco
    {
        public string Title { get; set; } = string.Empty;
        public SamplePoco? Nested { get; set; }
        public int Score { get; set; }
    }

    private sealed class ReadOnlyOnlyMap : IReadOnlyDictionary<string, object>
    {
        private readonly Dictionary<string, object> _inner;
        public ReadOnlyOnlyMap(Dictionary<string, object> inner) => _inner = inner;
        public object this[string key] => _inner[key];
        public IEnumerable<string> Keys => _inner.Keys;
        public IEnumerable<object> Values => _inner.Values;
        public int Count => _inner.Count;
        public bool ContainsKey(string key) => _inner.ContainsKey(key);
        public IEnumerator<KeyValuePair<string, object>> GetEnumerator() => _inner.GetEnumerator();
        public bool TryGetValue(string key, out object value) => _inner.TryGetValue(key, out value!);
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _inner.GetEnumerator();
    }

    private sealed class NonConvertibleObject
    {
        public override string ToString() => "custom";
    }

    private sealed record UnknownSyntaxNode : FeelSyntaxNode;

    // --- FeelExpressionCompiler internal helpers ---

    [Fact]
    public void FeelExpressionCompiler_GetValue_CoversAllBranches()
    {
        Dictionary<string, object> vars = new()
        {
            ["direct.key"] = "directVal",
            ["dict"] = new Dictionary<string, object>
            {
                ["inner"] = new ReadOnlyOnlyMap(new Dictionary<string, object>
                {
                    ["poco"] = new SamplePoco { Title = "Hello", Nested = null }
                })
            },
            ["nullRoot"] = null!
        };

        FeelExpressionCompiler.GetValue(vars, "").Should().BeNull();
        FeelExpressionCompiler.GetValue(vars, "   ").Should().BeNull();
        FeelExpressionCompiler.GetValue(vars, "...").Should().BeNull();
        FeelExpressionCompiler.GetValue(vars, "direct.key").Should().Be("directVal");
        FeelExpressionCompiler.GetValue(vars, "missing.path").Should().BeNull();
        FeelExpressionCompiler.GetValue(vars, "nullRoot.child").Should().BeNull();
        FeelExpressionCompiler.GetValue(vars, "dict.inner.poco.Title").Should().Be("Hello");
        FeelExpressionCompiler.GetValue(vars, "dict.inner.poco.Nested.Title").Should().BeNull();
        FeelExpressionCompiler.GetValue(vars, "dict.inner.poco.Missing").Should().BeNull();
    }

    [Fact]
    public void FeelExpressionCompiler_ToBoolean_CoversAllTypes()
    {
        FeelExpressionCompiler.ToBoolean(null).Should().BeFalse();
        FeelExpressionCompiler.ToBoolean(true).Should().BeTrue();
        FeelExpressionCompiler.ToBoolean(false).Should().BeFalse();
        FeelExpressionCompiler.ToBoolean("true").Should().BeTrue();
        FeelExpressionCompiler.ToBoolean("false").Should().BeFalse();
        FeelExpressionCompiler.ToBoolean("hello").Should().BeTrue();
        FeelExpressionCompiler.ToBoolean("   ").Should().BeFalse();
        FeelExpressionCompiler.ToBoolean(5).Should().BeTrue();
        FeelExpressionCompiler.ToBoolean(0).Should().BeFalse();
        FeelExpressionCompiler.ToBoolean(new NonConvertibleObject()).Should().BeTrue();
    }

    [Fact]
    public void FeelExpressionCompiler_CompareValues_CoversAllOperatorsAndTypes()
    {
        FeelExpressionCompiler.CompareValues(null, null, "=").Should().BeTrue();
        FeelExpressionCompiler.CompareValues(null, 1, "<").Should().BeTrue();
        FeelExpressionCompiler.CompareValues(1, null, ">").Should().BeTrue();
        FeelExpressionCompiler.CompareValues(10, 20, "!=").Should().BeTrue();
        FeelExpressionCompiler.CompareValues(10, 10, "<=").Should().BeTrue();
        FeelExpressionCompiler.CompareValues(10, 10, ">=").Should().BeTrue();
        FeelExpressionCompiler.CompareValues(true, false, ">").Should().BeTrue();
        FeelExpressionCompiler.CompareValues(new DateTime(2025, 1, 1), new DateTime(2025, 1, 2), "<").Should().BeTrue();
        FeelExpressionCompiler.CompareValues(new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 2), "<").Should().BeTrue();
        FeelExpressionCompiler.CompareValues("alpha", "beta", "<").Should().BeTrue();

        Action badOp = () => FeelExpressionCompiler.CompareValues(1, 2, "~");
        badOp.Should().Throw<Exception>();
    }

    [Fact]
    public void FeelExpressionCompiler_ContainsAndInOperatorAndRange_CoverAllBranches()
    {
        FeelExpressionCompiler.Contains("Hello World", "world").Should().BeTrue();
        FeelExpressionCompiler.Contains("Hello", "xyz").Should().BeFalse();
        FeelExpressionCompiler.Contains("", "a").Should().BeFalse();
        FeelExpressionCompiler.Contains("a", "").Should().BeFalse();
        FeelExpressionCompiler.Contains(null, "a").Should().BeFalse();

        FeelExpressionCompiler.FeelRangeBounds inclusive = FeelExpressionCompiler.CreateRange(1, 10, true, true);
        FeelExpressionCompiler.InOperator(1, inclusive).Should().BeTrue();
        FeelExpressionCompiler.InOperator(10, inclusive).Should().BeTrue();
        FeelExpressionCompiler.InOperator(0, inclusive).Should().BeFalse();

        FeelExpressionCompiler.FeelRangeBounds exclusive = FeelExpressionCompiler.CreateRange(1, 10, false, false);
        FeelExpressionCompiler.InOperator(1, exclusive).Should().BeFalse();
        FeelExpressionCompiler.InOperator(10, exclusive).Should().BeFalse();
        FeelExpressionCompiler.InOperator(5, exclusive).Should().BeTrue();

        FeelExpressionCompiler.InOperator("b", new object?[] { "a", "b", "c" }).Should().BeTrue();
        FeelExpressionCompiler.InOperator("z", new object?[] { "a", "b", "c" }).Should().BeFalse();
        FeelExpressionCompiler.InOperator(42, 42).Should().BeTrue();
        FeelExpressionCompiler.InOperator(42, 99).Should().BeFalse();
    }

    [Fact]
    public void FeelExpressionCompiler_Compile_EmptyNullAndFallback()
    {
        FeelExpressionCompiler.Compile(null!)(new Dictionary<string, object>()).Should().BeFalse();
        FeelExpressionCompiler.Compile("   ")(new Dictionary<string, object>()).Should().BeFalse();

        // Trigger fallback catch path (unknown function call fails ExpressionTreeVisitor.VisitAsObject -> EvaluateWithFallback)
        Func<IDictionary<string, object>, bool> fallback = FeelExpressionCompiler.Compile("string length(\"abc\") = 3");
        // Calling it exercises EvaluateWithFallback and its dictionary normalization loop
        Action call = () => _ = fallback(new Dictionary<string, object> { ["x"] = 1 });
        call.Should().NotThrow();
    }

    // --- ExpressionTreeVisitor & FeelExpressionParser full coverage ---

    [Fact]
    public void ExpressionTreeVisitor_Arithmetic_Between_If_Quantifiers_For_Lists_Unary()
    {
        Dictionary<string, object> vars = new()
        {
            ["a"] = 10,
            ["b"] = 2.5f,
            ["c"] = 4m,
            ["d"] = (short)2,
            ["e"] = (byte)1,
            ["f"] = 3L,
            ["name"] = "Muon",
            ["nums"] = new object?[] { 1, 5, 10 },
            ["intArr"] = new[] { 2, 4, 6 },
            ["scalar"] = 7,
            ["dt1"] = new DateTime(2025, 1, 1),
            ["dt2"] = new DateTime(2025, 6, 1),
            ["flagT"] = true,
            ["flagF"] = false,
            ["strNum"] = "3.5",
            ["strTrue"] = "true",
            ["strFalse"] = "false",
            ["obj"] = new NonConvertibleObject(),
            ["nested"] = new Dictionary<string, object>
            {
                ["Item"] = new SamplePoco { Title = "Box", Score = 99 }
            },
            ["nullVal"] = null!
        };

        // Arithmetic (+, -, *, /, unary -, string concat)
        FeelExpressionCompiler.Compile("(a + b - c) * d / e = 17")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("-a = -10")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("-a")(vars).Should().BeTrue(); // Unary Negate in VisitAsBoolean
        FeelExpressionCompiler.Compile("name + \"roi\" = \"Muonroi\"")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile(".5 + .5 = 1")(vars).Should().BeTrue();

        // Division by zero
        Func<IDictionary<string, object>, bool> divZero = FeelExpressionCompiler.Compile("a / 0 = 1");
        Action divZeroAct = () => divZero(vars);
        divZeroAct.Should().Throw<DivideByZeroException>();

        // Non-numeric arithmetic failure
        Func<IDictionary<string, object>, bool> nonNum = FeelExpressionCompiler.Compile("name - 1 = 0");
        Action nonNumAct = () => nonNum(vars);
        nonNumAct.Should().Throw<Exception>();

        // Logical & comparison operators & null/bool/DateTime/string comparisons
        FeelExpressionCompiler.Compile("not false and (true or false)")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("not(false) = true")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("(not false) = true")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("(true and true) = true")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("(a > 5) = true")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("a != 5 and a >= 10 and a <= 10 and a < 20")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("nullVal = null")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("nullVal < a")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("a > nullVal")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("dt1 < dt2")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("flagT > flagF")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("name = 'muon'")(vars).Should().BeTrue();

        // ToBoolean branches
        FeelExpressionCompiler.Compile("nullVal")(vars).Should().BeFalse();
        FeelExpressionCompiler.Compile("flagT")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("strTrue")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("strFalse")(vars).Should().BeFalse();
        FeelExpressionCompiler.Compile("strNum")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("f")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("obj")(vars).Should().BeTrue();

        // Contains (both matches and null cases)
        FeelExpressionCompiler.Compile("contains(name, \"uo\")")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("contains(nullVal, \"uo\")")(vars).Should().BeFalse();
        FeelExpressionCompiler.Compile("contains(name, nullVal)")(vars).Should().BeFalse();

        // In values: parens, brackets list, brackets range, single primary, and in object position
        FeelExpressionCompiler.Compile("a in (5, 10, 15)")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("(a in (5, 10)) = true")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("a in [1, 10, 20]")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("a in [1..10]")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("(a in [1..10]) = true")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("a in 10")(vars).Should().BeTrue();

        // Between (boolean position & object position)
        FeelExpressionCompiler.Compile("a between 5 and 15")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("a between 11 and 15")(vars).Should().BeFalse();
        FeelExpressionCompiler.Compile("(a between 5 and 15) = true")(vars).Should().BeTrue();

        // If / Then / Else (boolean position & object position)
        FeelExpressionCompiler.Compile("if a > 5 then true else false")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("if a < 5 then true else false")(vars).Should().BeFalse();
        FeelExpressionCompiler.Compile("(if a > 5 then 100 else 200) = 100")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("(if a < 5 then 100 else 200) = 200")(vars).Should().BeTrue();

        // Some / Every quantifiers (boolean position & object position + CoerceToList branches: object[], int[], scalar, null, list literal)
        FeelExpressionCompiler.Compile("some x in nums satisfies x > 8")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("some x in nums satisfies x > 100")(vars).Should().BeFalse();
        FeelExpressionCompiler.Compile("if false then false else some x in [1, 2, 3] satisfies x = 2")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("every x in intArr satisfies x > 0")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("every x in intArr satisfies x > 4")(vars).Should().BeFalse();
        FeelExpressionCompiler.Compile("if false then false else every x in [] satisfies x > 0")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("some x in scalar satisfies x = 7")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("some x in nullVal satisfies x = 7")(vars).Should().BeFalse();

        // For expression (returns list -> ToBoolean is true)
        FeelExpressionCompiler.Compile("for x in [1, 2, 3] return x * 2")(vars).Should().BeTrue();

        // Nested member resolution: case-insensitive dict key + POCO property + missing property
        FeelExpressionCompiler.Compile("nested.item.title = \"Box\"")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("nested.item.score = 99")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("nested.missing.title = null")(vars).Should().BeTrue();
        FeelExpressionCompiler.Compile("nested.item.missing = null")(vars).Should().BeTrue();
    }

    [Fact]
    public void FeelExpressionParser_And_ExpressionTreeVisitor_ErrorPaths()
    {
        // Unterminated string
        Action unterminated = () => FeelExpressionParser.Parse("\"abc");
        unterminated.Should().Throw<Exception>();

        // Unsupported character token
        Action badChar = () => FeelExpressionParser.Parse("a @ b");
        badChar.Should().Throw<Exception>();

        // Unexpected token in primary
        Action unexpected = () => FeelExpressionParser.Parse(")");
        unexpected.Should().Throw<Exception>();

        // Missing expected token (unclosed paren)
        Action missingParen = () => FeelExpressionParser.Parse("(1 + 2");
        missingParen.Should().Throw<Exception>();

        // Function with zero arguments parses cleanly
        FeelSyntaxNode zeroArgFn = FeelExpressionParser.Parse("foo()");
        zeroArgFn.Should().BeOfType<FeelFunctionCallNode>();

        // Unsupported AST node in ExpressionTreeVisitor
        ParameterExpression param = Expression.Parameter(typeof(IDictionary<string, object>), "vars");
        Action unsupportedNode = () => ExpressionTreeVisitor.VisitAsBoolean(new UnknownSyntaxNode(), param);
        unsupportedNode.Should().Throw<Exception>();

        // Direct bad operator via reflection or AST construction
        FeelBinaryNode badComparison = new(new FeelNumberLiteralNode(1), new FeelNumberLiteralNode(2), (FeelBinaryOperator)999);
        Action badCompAct = () => ExpressionTreeVisitor.VisitAsBoolean(badComparison, param);
        badCompAct.Should().Throw<Exception>();
    }

    // --- JintExpressionCompiler full coverage ---

    [Fact]
    public void JintExpressionCompiler_Compile_CoversAllTypesAndBranches()
    {
        // Empty / whitespace
        JintExpressionCompiler.Compile(null!)(new Dictionary<string, object?>(), CancellationToken.None).Should().BeNull();
        JintExpressionCompiler.Compile("   ")(new Dictionary<string, object?>(), CancellationToken.None).Should().BeNull();

        // Skip __ keys and handle null value
        Func<IDictionary<string, object?>, CancellationToken, object?> fn =
            JintExpressionCompiler.Compile("typeof __secret === 'undefined' && nullVar === null");
        object? res = fn(new Dictionary<string, object?>
        {
            ["__secret"] = "hidden",
            ["nullVar"] = null
        }, CancellationToken.None);
        res.Should().Be(true);

        // Return types: null, undefined, bool, number, string, array, object
        JintExpressionCompiler.Compile("null")(new Dictionary<string, object?>(), CancellationToken.None).Should().BeNull();
        JintExpressionCompiler.Compile("undefined")(new Dictionary<string, object?>(), CancellationToken.None).Should().BeNull();
        JintExpressionCompiler.Compile("true")(new Dictionary<string, object?>(), CancellationToken.None).Should().Be(true);
        JintExpressionCompiler.Compile("40 + 2")(new Dictionary<string, object?>(), CancellationToken.None).Should().Be(42d);
        JintExpressionCompiler.Compile("'hello'")(new Dictionary<string, object?>(), CancellationToken.None).Should().Be("hello");

        object? arr = JintExpressionCompiler.Compile("[1, 'two', true, null]")(new Dictionary<string, object?>(), CancellationToken.None);
        arr.Should().BeAssignableTo<List<object?>>();
        ((List<object?>)arr!).Should().ContainInOrder(1d, "two", true, null);

        object? obj = JintExpressionCompiler.Compile("({ a: 1, b: 'ok' })")(new Dictionary<string, object?>(), CancellationToken.None);
        obj.Should().BeAssignableTo<Dictionary<string, object?>>();
        Dictionary<string, object?> dict = (Dictionary<string, object?>)obj!;
        dict["a"].Should().Be(1d);
        dict["b"].Should().Be("ok");

        // Symbol / BigInt hits fallback `value.ToString()` in ConvertJsValue
        object? sym = JintExpressionCompiler.Compile("Symbol('tag')")(new Dictionary<string, object?>(), CancellationToken.None);
        sym.Should().NotBeNull();
    }

    [Fact]
    public void JintExpressionCompiler_CompileBoolean_CoversAllToBooleanBranches()
    {
        Dictionary<string, object> vars = new() { ["x"] = 10 };

        JintExpressionCompiler.CompileBoolean("null")(vars).Should().BeFalse();
        JintExpressionCompiler.CompileBoolean("true")(vars).Should().BeTrue();
        JintExpressionCompiler.CompileBoolean("false")(vars).Should().BeFalse();
        JintExpressionCompiler.CompileBoolean("x")(vars).Should().BeTrue();
        JintExpressionCompiler.CompileBoolean("0")(vars).Should().BeFalse();
        JintExpressionCompiler.CompileBoolean("'nonempty'")(vars).Should().BeTrue();
        JintExpressionCompiler.CompileBoolean("''")(vars).Should().BeFalse();
        JintExpressionCompiler.CompileBoolean("({ k: 1 })")(vars).Should().BeTrue();
    }
}
