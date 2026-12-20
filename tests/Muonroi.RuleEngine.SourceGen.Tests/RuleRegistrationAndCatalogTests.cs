namespace Muonroi.RuleEngine.SourceGen.Tests;

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Muonroi.RuleEngine.SourceGenerators;
using Muonroi.RuleEngine.SourceGenerators.Diagnostics;
using Xunit;

public sealed class RuleRegistrationAndCatalogTests
{
    private static List<MetadataReference> CreateReferences()
    {
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Collections.dll")),
        ];
    }

    private static CSharpCompilation CreateCompilation(string source, string assemblyName = "TestRulesAssembly")
    {
        return CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            CreateReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    // ======================== RuleRegistrationGenerator ========================

    [Fact]
    public void RuleRegistrationGenerator_NoRuleClasses_EmitsNothing()
    {
        string source = """
            namespace MyApp
            {
                public interface IRule { }
                public class PlainClass { }
                public class NonGenericRule : IRule { }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new RuleRegistrationGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out ImmutableArray<Diagnostic> diagnostics);

        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Empty(driver.GetRunResult().GeneratedTrees);
    }

    [Fact]
    public void RuleRegistrationGenerator_WithGenericRuleClassesAndPartials_GeneratesRegistrations()
    {
        string source = """
            namespace Muonroi.RuleEngine.Abstractions
            {
                public interface IRule<TContext> { }
            }

            namespace MyApp.Rules
            {
                using Muonroi.RuleEngine.Abstractions;

                public sealed class OrderContext { }
                public sealed class InvoiceContext { }

                public partial class OrderRule : IRule<OrderContext> { }
                public partial class OrderRule { }

                public sealed class InvoiceRule : IRule<InvoiceContext> { }
                public sealed class NonRule { }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new RuleRegistrationGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out ImmutableArray<Diagnostic> diagnostics);

        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        GeneratorDriverRunResult result = driver.GetRunResult();
        Assert.Single(result.GeneratedTrees);

        string generated = result.GeneratedTrees[0].ToString();
        Assert.Contains("AddGeneratedRules", generated);
        Assert.Contains("services.AddTransient<IRule<MyApp.Rules.OrderContext>, MyApp.Rules.OrderRule>();", generated);
        Assert.Contains("services.AddTransient<IRule<MyApp.Rules.InvoiceContext>, MyApp.Rules.InvoiceRule>();", generated);
        Assert.DoesNotContain("NonRule", generated);
    }

    // ======================== RuleCatalogRegistrationGenerator ========================

    [Fact]
    public void RuleCatalogRegistrationGenerator_NoMatchingMethods_EmitsNothing()
    {
        string source = """
            using System;
            namespace MyApp
            {
                public class RegularClass
                {
                    [Obsolete]
                    public void NotARule() { }
                    public void NoAttributes() { }
                }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new RuleCatalogRegistrationGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);

        Assert.Empty(driver.GetRunResult().GeneratedTrees);
    }

    [Fact]
    public void RuleCatalogRegistrationGenerator_ExtractAsRuleWithoutMPrefix_AndDigitAssemblyName_GeneratesManifest()
    {
        string source = """
            using System;

            public sealed class ExtractAsRuleAttribute : Attribute
            {
                public ExtractAsRuleAttribute(string code) { }
            }

            public sealed class GlobalRules
            {
                [ExtractAsRule("RULE_GLOBAL")]
                public void Run(string ctx) { }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source, assemblyName: "123-My.Assembly");
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new RuleCatalogRegistrationGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out ImmutableArray<Diagnostic> diagnostics);

        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        string generated = driver.GetRunResult().GeneratedTrees.Single().ToString();
        Assert.Contains("RULE_GLOBAL", generated);

        // Empty-code rule (manifest.Rules.Count == 0) with digit-prefixed assembly name hits ToIdentifier("123-My.Assembly")
        string emptyCodeSource = """
            using System;
            namespace MyApp
            {
                public sealed class ExtractAsRuleAttribute : Attribute
                {
                    public ExtractAsRuleAttribute(string code) { }
                }
                public sealed class EmptyHolder
                {
                    [ExtractAsRule("   ")]
                    public void Run(string ctx) { }
                }
            }
            """;

        CSharpCompilation digitComp = CreateCompilation(emptyCodeSource, assemblyName: "123-My.Assembly");
        GeneratorDriver digitDriver = CSharpGeneratorDriver.Create(new RuleCatalogRegistrationGenerator());
        digitDriver = digitDriver.RunGeneratorsAndUpdateCompilation(digitComp, out _, out _);
        string digitGenerated = digitDriver.GetRunResult().GeneratedTrees.Single().ToString();
        Assert.Contains("R_123_My_Assembly", digitGenerated);
    }

    [Fact]
    public void RuleCatalogRegistrationGenerator_WhitespaceRuleCode_FallsBackToAssemblyIdentifier()
    {
        string source = """
            using System;
            namespace MyApp
            {
                public sealed class MExtractAsRuleAttribute : Attribute
                {
                    public MExtractAsRuleAttribute(string code) { }
                }

                public sealed class EmptyCodeRules
                {
                    [MExtractAsRule("   ")]
                    public void Run(string ctx) { }
                }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source, assemblyName: "   ");
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new RuleCatalogRegistrationGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);

        string generated = driver.GetRunResult().GeneratedTrees.Single().ToString();
        Assert.Contains("GeneratedRule", generated);
    }

    // ======================== RuleAuthoringDiagnosticAnalyzer & RuleAuthoringAnalyzer ========================

    [Fact]
    public async Task RuleAuthoringDiagnosticAnalyzer_NoRuleMethods_ProducesNoDiagnostics()
    {
        RuleAuthoringDiagnosticAnalyzer analyzer = new();
        Assert.Equal(5, analyzer.SupportedDiagnostics.Length);

        string source = """
            using System;
            namespace MyApp
            {
                public class Plain
                {
                    [Obsolete]
                    public void Foo() { }
                }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        ImmutableArray<Diagnostic> diags = await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(analyzer))
            .GetAnalyzerDiagnosticsAsync();

        Assert.Empty(diags);
    }

    [Fact]
    public async Task RuleAuthoringDiagnosticAnalyzer_AllDiagnostics_PositiveAndNegativeCases()
    {
        string source = """
            #nullable enable
            using System;
            using System.Collections.Generic;

            namespace MyApp
            {
                public sealed class MExtractAsRuleAttribute : Attribute
                {
                    public MExtractAsRuleAttribute() { }
                    public MExtractAsRuleAttribute(string code) { }
                    public int Order { get; set; }
                    public string[]? DependsOn { get; set; }
                }

                public sealed class FactBag
                {
                    private readonly Dictionary<string, object?> _data = new();
                    public object? this[string key]
                    {
                        get => _data.TryGetValue(key, out var v) ? v : null;
                        set => _data[key] = value;
                    }
                    public T? Get<T>(string key) => default;
                    public object? Get() => null;
                }

                public sealed class OtherStore
                {
                    public string? Get(string key) => null;
                }

                public sealed class OrderContext
                {
                    public string Name { get; set; } = string.Empty;
                    public string? OptionalName { get; set; }
                    public int Count { get; set; }
                    public string OrderId { get; set; } = string.Empty;
                }

                public sealed class Rules
                {
                    private const string ConstFactKey = "fact.const";
                    private const string ConstName = "const-name";
                    private static string? GetMaybeNull() => null;
                    private static string? Get(string k) => null;

                    // Ignored: empty code
                    [MExtractAsRule("   ")]
                    public void IgnoredBlankCode(OrderContext ctx, FactBag facts) { }

                    // Parameterless attribute -> code falls back to method name "ProducerRule"
                    [MExtractAsRule(Order = 1)]
                    public void ProducerRule(OrderContext ctx, FactBag facts)
                    {
                        var dict = new Dictionary<string, string>();
                        string dynamicKey = ctx.OrderId;
                        dict["ignored"] = "v";
                        facts[dynamicKey] = "dynamic";
                        facts["fact.one"] = "val1";
                        facts[ConstFactKey] = "val2";
                        facts[nameof(OrderContext.OrderId)] = "val3";

                        // Self-consumption should NOT emit MRULE004
                        _ = facts.Get<string>("fact.one");
                    }

                    // Order > 1 without DependsOn -> MRULE003
                    // Consumes fact.one, fact.const, OrderId without depending on ProducerRule -> MRULE004 (3x)
                    // Nullable assigned to non-nullable string -> MRULE005
                    // Fact guard throws InvalidOperationException -> MRULE006 (3x)
                    [MExtractAsRule("CONSUMER_UNDECLARED", Order = 2)]
                    public void ConsumerUndeclared(OrderContext ctx, FactBag facts)
                    {
                        string dynamicKey = ctx.OrderId;
                        var other = new OtherStore();
                        _ = Get("fact.one");
                        _ = other.Get("fact.one");
                        _ = facts.Get();
                        _ = facts.Get<string>(dynamicKey);
                        _ = facts.Get<string>("fact.unknown");

                        // MRULE006 cases (literal, const, nameof)
                        var a = facts.Get<string>("fact.one") ?? throw new InvalidOperationException("missing");
                        var b = facts.Get<string>(ConstFactKey) ?? throw new InvalidOperationException("missing");
                        var c = facts.Get<string>(nameof(OrderContext.OrderId)) ?? throw new InvalidOperationException("missing");

                        // Non-MRULE006 coalesce / binary expressions
                        var sum = 1 + 2;
                        var d = facts.Get<string>("fact.one") ?? "fallback";
                        var e = facts.Get<string>("fact.one") ?? throw new ArgumentException("not invalid op");
                        var f = other.Get("fact.one") ?? throw new InvalidOperationException("not facts");
                        var g = facts.Get<string>(dynamicKey) ?? throw new InvalidOperationException("dynamic");
                        var h = facts.Get() ?? throw new InvalidOperationException("no args");

                        // MRULE005: nullable assigned to non-nullable string property
                        string? maybe = GetMaybeNull();
                        ctx.Name = maybe!; // NotAnnotated flow, wait -> test real maybe-null below:
                        string? rawMaybe = GetMaybeNull();
                        ctx.Name = rawMaybe;

                        // Safe string assignments -> NO MRULE005
                        ctx.Name = "literal";
                        ctx.Name = $"interp {rawMaybe}";
                        ctx.Name = rawMaybe ?? "safe";
                        ctx.Name = ConstName;
                        string definite = "ok";
                        ctx.Name = definite;

                        // Non-matching targets -> NO MRULE005
                        ctx.OptionalName = rawMaybe;
                        ctx.Count = sum;
                        string? localVar = rawMaybe;
                        _ = (a, b, c, d, e, f, g, h, localVar);
                    }

                    // Depends on ProducerRule -> transitive path works
                    [MExtractAsRule("MID_RULE", Order = 2, DependsOn = new[] { "ProducerRule", "" })]
                    public void MidRule(OrderContext ctx, FactBag facts)
                    {
                        _ = facts.Get<string>("fact.one");
                    }

                    // Transitive dependency on ProducerRule via MID_RULE -> NO MRULE004
                    // Plus missing dependency reference -> MRULE002
                    [MExtractAsRule("TRANSITIVE_CONSUMER", Order = 3, DependsOn = new[] { "MID_RULE", "MISSING_DEP" })]
                    public void TransitiveConsumer(OrderContext ctx, FactBag facts)
                    {
                        _ = facts.Get<string>("fact.one");
                    }

                    // Cyclic dependencies to test visited check in GetTransitiveDependencies
                    [MExtractAsRule("CYCLE_A", Order = 4, DependsOn = new[] { "CYCLE_B" })]
                    public void CycleA(OrderContext ctx, FactBag facts)
                    {
                        _ = facts.Get<string>("fact.one");
                    }

                    [MExtractAsRule("CYCLE_B", Order = 5, DependsOn = new[] { "CYCLE_A" })]
                    public void CycleB(OrderContext ctx, FactBag facts)
                    {
                    }
                }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        RuleAuthoringDiagnosticAnalyzer analyzer = new();
        ImmutableArray<Diagnostic> diags = await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(analyzer))
            .GetAnalyzerDiagnosticsAsync();

        Assert.Contains(diags, d => d.Id == "MRG005" && d.GetMessage().Contains("MISSING_DEP"));
        Assert.Contains(diags, d => d.Id == "MRG006" && d.GetMessage().Contains("CONSUMER_UNDECLARED"));
        Assert.DoesNotContain(diags, d => d.Id == "MRG006" && d.GetMessage().Contains("MID_RULE"));
        Assert.Contains(diags, d => d.Id == "MRG007" && d.GetMessage().Contains("CONSUMER_UNDECLARED") && d.GetMessage().Contains("fact.one"));
        Assert.Contains(diags, d => d.Id == "MRG007" && d.GetMessage().Contains("CONSUMER_UNDECLARED") && d.GetMessage().Contains("fact.const"));
        Assert.Contains(diags, d => d.Id == "MRG007" && d.GetMessage().Contains("CONSUMER_UNDECLARED") && d.GetMessage().Contains("OrderId"));
        Assert.DoesNotContain(diags, d => d.Id == "MRG007" && d.GetMessage().Contains("Rule 'TRANSITIVE_CONSUMER'"));
        Assert.DoesNotContain(diags, d => d.Id == "MRG007" && d.GetMessage().Contains("Rule 'ProducerRule'"));
        Assert.Contains(diags, d => d.Id == "MRG008" && d.GetMessage().Contains("Name"));
        Assert.Equal(3, diags.Count(d => d.Id == "MRG009"));
    }
}
