namespace Muonroi.RuleEngine.SourceGen.Tests;

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Muonroi.RuleEngine.SourceGenerators;
using Xunit;

public sealed class ExtractAsRuleAndFeelTests
{
    private static Compilation CreateCompilation(string source, string assemblyName = "TestComp")
    {
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        List<MetadataReference> references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Threading.Tasks.dll")),
        ];

        return CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static (GeneratorDriverRunResult RunResult, ImmutableArray<Diagnostic> Diagnostics) RunExtractGenerator(
        string source,
        IDictionary<string, string>? globalOptions = null)
    {
        Compilation compilation = CreateCompilation(source);
        AnalyzerConfigOptionsProvider? optionsProvider = globalOptions is null
            ? null
            : new SimpleOptionsProvider(globalOptions);

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new ExtractAsRuleGenerator().AsSourceGenerator()],
            additionalTexts: ImmutableArray<AdditionalText>.Empty,
            parseOptions: (CSharpParseOptions)compilation.SyntaxTrees.First().Options,
            optionsProvider: optionsProvider);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out ImmutableArray<Diagnostic> diagnostics);
        return (driver.GetRunResult(), diagnostics);
    }

    private static string GetAllGeneratedSource(GeneratorDriverRunResult runResult)
    {
        return string.Join("\n\n", runResult.Results.SelectMany(r => r.GeneratedSources).Select(s => s.SourceText.ToString()));
    }

    [Fact]
    public void ExtractAsRuleGenerator_NoMatchingMethods_EmitsNothing()
    {
        string source = """
            using System;
            namespace MyApp
            {
                public class Plain
                {
                    [Obsolete]
                    public void Foo() { }
                    public void Bar() { }
                }
            }
            """;

        (GeneratorDriverRunResult run, ImmutableArray<Diagnostic> diags) = RunExtractGenerator(
            source,
            new Dictionary<string, string> { ["build_property.MuonroiRuleGenDiagnosticsOnly"] = "not-a-bool" });

        Assert.Empty(diags);
        Assert.Empty(run.GeneratedTrees);
    }

    [Fact]
    public void ExtractAsRuleGenerator_ValidFeelExpression_GeneratesFeelRuleAndHelpers()
    {
        string source = """
            using System;
            namespace MyApp
            {
                public sealed class MExtractAsRuleAttribute : Attribute
                {
                    public MExtractAsRuleAttribute(string code) { }
                    public string? Expression { get; set; }
                }

                public sealed class OrderContext
                {
                    public decimal Amount { get; set; }
                    public string Status { get; set; } = "";
                }

                public sealed class FeelRules
                {
                    [MExtractAsRule("FEEL_COMPLEX", Expression = "not (amount >= 100 and status != 'CLOSED' or tier in [1, 2, 3..10] and name = \"VIP\" and score <= 50 and score > 0 and score < 999)")]
                    public bool ComplexFeel(OrderContext ctx) => true;
                }
            }
            """;

        (GeneratorDriverRunResult run, ImmutableArray<Diagnostic> diags) = RunExtractGenerator(source);

        Assert.Empty(diags.Where(d => d.Severity == DiagnosticSeverity.Error));
        string generated = GetAllGeneratedSource(run);
        Assert.Contains("BuildFeelVariables", generated);
        Assert.Contains("FeelExpressionCompiler.Compile", generated);
        Assert.Contains("\"\"VIP\"\"", generated);
    }

    [Theory]
    [InlineData(")")]
    [InlineData("]")]
    [InlineData("and 1")]
    [InlineData("1 and or 2")]
    [InlineData(", 1")]
    [InlineData(".. 10")]
    [InlineData("(amount = 1")]
    [InlineData("[1, 2")]
    [InlineData("amount >=")]
    public void ExtractAsRuleGenerator_InvalidFeelExpression_ReportsMRG010(string badExpression)
    {
        string escaped = badExpression.Replace("\\", "\\\\").Replace("\"", "\\\"");
        string source = $$"""
            using System;
            namespace MyApp
            {
                public sealed class MExtractAsRuleAttribute : Attribute
                {
                    public MExtractAsRuleAttribute(string code) { }
                    public string? Expression { get; set; }
                }

                public sealed class FeelRules
                {
                    [MExtractAsRule("BAD_FEEL", Expression = "{{escaped}}")]
                    public bool BadFeel(string ctx) => true;
                }
            }
            """;

        (GeneratorDriverRunResult run, ImmutableArray<Diagnostic> diags) = RunExtractGenerator(source);

        Assert.Contains(diags, d => d.Id == "MRG010");
        Assert.Empty(run.GeneratedTrees);
    }

    [Theory]
    [InlineData("status = 'unterminated")]
    [InlineData("status = \"unterminated")]
    [InlineData("a @ b")]
    public void ExtractAsRuleGenerator_FeelTokenizerInvalidTokenBranches_AreHandled(string expr)
    {
        string escaped = expr.Replace("\\", "\\\\").Replace("\"", "\\\"");
        string source = $$"""
            using System;
            namespace MyApp
            {
                public sealed class MExtractAsRuleAttribute : Attribute
                {
                    public MExtractAsRuleAttribute(string code) { }
                    public string? Expression { get; set; }
                }

                public sealed class FeelRules
                {
                    [MExtractAsRule("TOK_FEEL", Expression = "{{escaped}}")]
                    public bool TokFeel(string ctx) => true;
                }
            }
            """;

        (GeneratorDriverRunResult run, _) = RunExtractGenerator(source);
        Assert.Single(run.GeneratedTrees);
    }

    [Fact]
    public void ExtractAsRuleGenerator_DuplicateRuleCodes_ReportsDiagnosticAndSkipsDuplicateGeneration()
    {
        string source = """
            using System;
            namespace MyApp
            {
                public sealed class MExtractAsRuleAttribute : Attribute
                {
                    public MExtractAsRuleAttribute(string code) { }
                }

                public sealed class DupRules
                {
                    [MExtractAsRule("DUP_CODE")]
                    public bool First(string ctx) => true;

                    [MExtractAsRule("DUP_CODE")]
                    public bool Second(string ctx) => false;

                    [MExtractAsRule("UNIQUE_CODE")]
                    public bool Third(string ctx) => true;
                }
            }
            """;

        (GeneratorDriverRunResult run, ImmutableArray<Diagnostic> diags) = RunExtractGenerator(source);

        Assert.Equal(2, diags.Count(d => d.Id == "MRG001"));
        string generated = GetAllGeneratedSource(run);
        Assert.DoesNotContain("DUP_CODERule", generated);
        Assert.Contains("UNIQUE_CODERule", generated);
    }

    [Fact]
    public void ExtractAsRuleGenerator_AllReturnTypes_Dependencies_Helpers_FactBagAware_AndAttributes()
    {
        string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Muonroi.RuleEngine.Abstractions
            {
                public enum HookPoint { BeforeRule, AfterRule }
                public sealed class RuleResult { }
                public sealed class FactBag
                {
                    public T? Get<T>(string key) => default;
                    public bool TryGet<T>(string key, out T? value) { value = default; return false; }
                    public void Set<T>(string key, T value) { }
                    public void Set(string key, object value) { }
                    public object? this[string key] { get => null; set { } }
                }
            }

            namespace MyApp
            {
                using Muonroi.RuleEngine.Abstractions;

                public sealed class ExtractAsRuleAttribute : Attribute
                {
                    public ExtractAsRuleAttribute() { }
                    public ExtractAsRuleAttribute(string code) { }
                    public int Order { get; set; }
                    public HookPoint HookPoint { get; set; }
                    public string[]? DependsOn { get; set; }
                    public bool UseFactBagAware { get; set; }
                }

                public sealed class MRuleCatalogEntryAttribute : Attribute
                {
                    public string? DisplayName { get; set; }
                }

                public interface IOrderRepository { int Count(); }
                public interface IUnderscoreDep { int Ping(); }
                public sealed class ConcreteDependency { public int Value() => 1; }

                public sealed class OrderContext
                {
                    public string OrderId { get; set; } = "";
                }

                public sealed class ComprehensiveRules
                {
                    private readonly IOrderRepository _repo = null!;
                    private readonly IUnderscoreDep _ = null!;
                    private readonly ConcreteDependency _concrete = null!;

                    private int SyncBlockHelper(int x, string? label = null)
                    {
                        return x + 1;
                    }

                    private async Task<int> AsyncExprHelper(int x = 5) => await Task.FromResult(x);

                    private void FactAwareBlockHelper(FactBag facts)
                    {
                        var v = facts.Get<string>("a");
                        facts.Set("b", v ?? "");
                        facts.Set<int>("c", 1);
                        facts.TryGet<int>("c", out _);
                    }

                    private string? FactAwareExprHelper(FactBag facts) => facts.Get<string>("a");

                    private void UnusedPrivateHelper() { }
                    public void PublicMethod() { }

                    // 1. Task<RuleResult>, Dependencies (interface, "_", non-interface), Helpers, Custom attribute, DependsOn, HookPoint, default params
                    [ExtractAsRule("123-TASK-RESULT", Order = 2, HookPoint = HookPoint.AfterRule, DependsOn = new[] { "SYNC_RESULT", "" })]
                    [Obsolete]
                    [MRuleCatalogEntry(DisplayName = "Filtered")]
                    public async Task<RuleResult> ReturnTaskRuleResult(
                        OrderContext context,
                        FactBag facts,
                        CancellationToken ct = default,
                        int retries = 3,
                        string? tag = null,
                        double noDefault = 0d)
                    {
                        _ = _repo.Count() + _.Ping() + _concrete.Value();
                        _ = SyncBlockHelper(retries, tag);
                        _ = await AsyncExprHelper(retries);
                        PublicMethod();
                        return new RuleResult();
                    }

                    // 2. Sync RuleResult + extra parameter without default value + parameterless attribute fallback
                    [ExtractAsRule]
                    public RuleResult ReturnRuleResult(OrderContext ctx, int extraNoDefault)
                    {
                        return new RuleResult();
                    }

                    // 3. Task<bool>
                    [ExtractAsRule("TASK_BOOL")]
                    public async Task<bool> ReturnTaskBool(OrderContext ctx, CancellationToken token)
                    {
                        await Task.Yield();
                        return true;
                    }

                    // 4. Sync bool expression-bodied + no context param (object fallback)
                    [ExtractAsRule("SYNC_BOOL")]
                    public bool ReturnBool(FactBag facts, CancellationToken ct) => true;

                    // 5. Task (void async)
                    [ExtractAsRule("VOID_TASK")]
                    public async Task ReturnTask(OrderContext ctx)
                    {
                        await Task.Yield();
                    }

                    // 6. Task<string> standard (not FactBagAware)
                    [ExtractAsRule("TASK_STRING_STD")]
                    public async Task<string> ReturnTaskStringStd(OrderContext ctx)
                    {
                        await Task.Yield();
                        return ctx.OrderId;
                    }

                    // 7. Task<string> FactBagAware + helpers with FactBag transforms
                    [ExtractAsRule("TASK_STRING_FBA", UseFactBagAware = true)]
                    public async Task<string> ReturnTaskStringFba(OrderContext ctx, FactBag facts)
                    {
                        FactAwareBlockHelper(facts);
                        _ = FactAwareExprHelper(facts);
                        var prev = facts.Get<string>("prev");
                        facts.Set("cur", prev ?? "");
                        await Task.Yield();
                        return ctx.OrderId;
                    }

                    // 8. Sync int standard (not FactBagAware)
                    [ExtractAsRule("SYNC_INT_STD")]
                    public int ReturnIntStd(OrderContext ctx) => 42;

                    // 9. Sync int FactBagAware expression-bodied
                    [ExtractAsRule("SYNC_INT_FBA", UseFactBagAware = true)]
                    public int ReturnIntFba(OrderContext ctx, FactBag facts) => facts.Get<int>("n");
                }
            }
            """;

        (GeneratorDriverRunResult run, ImmutableArray<Diagnostic> diags) = RunExtractGenerator(source);

        // NonInterfaceDependency diagnostic for _concrete
        Assert.Contains(diags, d => d.Id == "MRG003" && d.GetMessage().Contains("_concrete"));

        string generated = GetAllGeneratedSource(run);

        // Digit-prefixed rule code -> R_123_TASK_RESULTRule
        Assert.Contains("public sealed class R_123_TASK_RESULTRule : IRule<OrderContext>", generated);
        Assert.Contains("IUnderscoreDep dependency", generated);
        Assert.Contains("[ObsoleteAttribute]", generated);
        Assert.DoesNotContain("MRuleCatalogEntryAttribute", generated);
        Assert.Contains("CancellationToken ct = default", generated);
        Assert.Contains("string? tag = null", generated);
        Assert.Contains("int retries = 3", generated);

        // Return type patterns
        Assert.Contains("var __result = await __source_ReturnTaskRuleResult(", generated);
        Assert.Contains("var __result = __source_ReturnRuleResult(ctx, default!);", generated);
        Assert.Contains("var __ok = await __source_ReturnTaskBool(", generated);
        Assert.Contains("public sealed class SYNC_BOOLRule : IRule<object>", generated);
        Assert.Contains("await __source_ReturnTask(ctx);", generated);
        Assert.Contains("facts[\"TASK_STRING_STD:result\"] = __value;", generated);
        Assert.Contains("WriteFact(\"TASK_STRING_FBA:result\", __value);", generated);
        Assert.Contains("facts[\"SYNC_INT_STD:result\"] = __value;", generated);
        Assert.Contains("WriteFact(\"SYNC_INT_FBA:result\", __value);", generated);

        // FactBagAware overrides & transforms
        Assert.Contains("MFactBagAwareRule<OrderContext>", generated);
        Assert.Contains("protected async override Task<RuleResult> EvaluateCoreAsync(", generated);
        Assert.Contains("ReadFact<", generated);
        Assert.Contains("WriteFact(", generated);
        Assert.Contains("WriteFact<", generated);
        Assert.Contains("Facts.TryGet<", generated);

        // Helper methods emitted
        Assert.Contains("private static int SyncBlockHelper(", generated);
        Assert.Contains("private static async Task<int> AsyncExprHelper(", generated);
        Assert.DoesNotContain("UnusedPrivateHelper", generated);
    }

    [Fact]
    public void ExtractAsRuleGenerator_GlobalNamespaceClass_UsesGeneratedRulesNamespace()
    {
        string source = """
            using System;

            public sealed class MExtractAsRuleAttribute : Attribute
            {
                public MExtractAsRuleAttribute(string code) { }
            }

            public sealed class GlobalRuleHolder
            {
                [MExtractAsRule("GLOBAL_NS_RULE")]
                public void Execute(string ctx) { }
            }
            """;

        (GeneratorDriverRunResult run, ImmutableArray<Diagnostic> diags) = RunExtractGenerator(source);

        Assert.Empty(diags.Where(d => d.Severity == DiagnosticSeverity.Error));
        string generated = GetAllGeneratedSource(run);
        Assert.Contains("namespace Generated.Rules;", generated);
    }

    private sealed class SimpleOptionsProvider(IDictionary<string, string> globalOptions) : AnalyzerConfigOptionsProvider
    {
        private readonly AnalyzerConfigOptions _global = new DictOptions(globalOptions);
        private static readonly AnalyzerConfigOptions Empty = new DictOptions(new Dictionary<string, string>());

        public override AnalyzerConfigOptions GlobalOptions => _global;
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => Empty;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => Empty;

        private sealed class DictOptions(IDictionary<string, string> values) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, out string value)
            {
                if (values.TryGetValue(key, out string? existing))
                {
                    value = existing;
                    return true;
                }

                value = string.Empty;
                return false;
            }
        }
    }
}
