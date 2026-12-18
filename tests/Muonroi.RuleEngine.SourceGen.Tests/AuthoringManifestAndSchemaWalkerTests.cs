namespace Muonroi.RuleEngine.SourceGen.Tests;

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Muonroi.RuleEngine.SourceGenerators;
using Xunit;

public sealed class AuthoringManifestAndSchemaWalkerTests
{
    private static Compilation CreateCompilation(string source)
    {
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        List<MetadataReference> references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Collections.dll")),
        ];

        return CSharpCompilation.Create(
            "ManifestTestAssembly",
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    [Fact]
    public void RuleCatalogRegistrationGenerator_FullSchemaWalkerAndManifestExtractorCoverage()
    {
        string source = """
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.Threading;

            namespace Muonroi.RuleEngine.Abstractions.Authoring
            {
                public sealed class MRuleContextDescriptionAttribute : Attribute
                {
                    public string? Title { get; set; }
                    public string? Description { get; set; }
                }

                [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
                public sealed class MRuleFactDescriptionAttribute : Attribute
                {
                    public MRuleFactDescriptionAttribute() { }
                    public MRuleFactDescriptionAttribute(string key) { }
                    public string? Label { get; set; }
                    public string? Description { get; set; }
                    public string? Example { get; set; }
                }

                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
                public sealed class MRuleCatalogEntryAttribute : Attribute
                {
                    public string? DisplayName { get; set; }
                    public string? Category { get; set; }
                    public string? Icon { get; set; }
                    public string[]? Tags { get; set; }
                    public string? Description { get; set; }
                    public bool IsPaletteVisible { get; set; } = true;
                }
            }

            namespace MyApp.Rules
            {
                using Muonroi.RuleEngine.Abstractions.Authoring;

                public sealed class MExtractAsRuleAttribute : Attribute
                {
                    public MExtractAsRuleAttribute() { }
                    public MExtractAsRuleAttribute(string code) { }
                    public int Order { get; set; }
                    public string[]? DependsOn { get; set; }
                }

                public sealed class FactBag
                {
                    public T? Get<T>(string key) => default;
                    public object? Get(string key) => null;
                    public object? Get() => null;
                    public bool TryGet<T>(string key, out T? value) { value = default; return false; }
                    public void Set<T>(string key, T value) { }
                    public void Set(string key, object? value) { }
                    public void Set(string key) { }
                    public void Other(string key) { }
                    public object? this[string key] { get => null; set { } }
                }

                public sealed class ItemDto
                {
                    public string Sku { get; set; } = "";
                }

                // Deep hierarchy (> 4 levels) + cyclic self-reference
                public sealed class Level4 { public string Leaf { get; set; } = ""; }
                public sealed class Level3 { public Level4 L4 { get; set; } = new(); }
                public sealed class Level2 { public Level3 L3 { get; set; } = new(); }
                public sealed class Level1 { public Level2 L2 { get; set; } = new(); }

                public sealed class CyclicNode
                {
                    public string Name { get; set; } = "";
                    public CyclicNode? Next { get; set; }
                }

                public sealed class AllTypesContext
                {
                    // All primitive SpecialTypes
                    public bool PBool { get; set; }
                    public byte PByte { get; set; }
                    public char PChar { get; set; }
                    public decimal PDecimal { get; set; }
                    public double PDouble { get; set; }
                    public short PShort { get; set; }
                    public int PInt { get; set; }
                    public long PLong { get; set; }
                    public sbyte PSByte { get; set; }
                    public float PFloat { get; set; }
                    public string PString { get; set; } = "";
                    public ushort PUShort { get; set; }
                    public uint PUInt { get; set; }
                    public ulong PULong { get; set; }
                    public object PObject { get; set; } = new();

                    // Non-SpecialType primitives
                    public Guid PGuid { get; set; }
                    public DateTime PDateTime { get; set; }
                    public DateOnly PDateOnly { get; set; }
                    public TimeOnly PTimeOnly { get; set; }

                    // Nullables
                    public int? NullableInt { get; set; }
                    public string? NullableString { get; set; }

                    // Collections (array, IEnumerable<T>, List<T>)
                    public ItemDto[] ItemArray { get; set; } = [];
                    public IEnumerable<ItemDto> ItemEnumerable { get; set; } = [];
                    public List<ItemDto> ItemList { get; set; } = [];

                    // Deep nesting + cycle
                    public Level1 Deep { get; set; } = new();
                    public CyclicNode Cycle { get; set; } = new();

                    // Single char property & acronym
                    public string X { get; set; } = "";
                    public string IDCode { get; set; } = "";

                    // Skipped properties (non-public, static, write-only)
                    private int PrivateProp { get; set; }
                    public static int StaticProp { get; set; }
                    public int WriteOnlyProp { set { _ = value; } }
                }

                [MRuleCatalogEntry(
                    DisplayName = "Class Level Display",
                    Category = "Finance",
                    Icon = "wallet",
                    Tags = new[] { "class-tag", "" },
                    Description = "Class level desc",
                    IsPaletteVisible = false)]
                public sealed class ClassCatalogRules
                {
                    private const string ConstKey = "fact.const";

                    [MExtractAsRule("FULL_SCHEMA_RULE", Order = 2, DependsOn = new[] { "DEP_A", "" })]
                    [MRuleContextDescription(Title = "All Types Context", Description = "Exercises every schema walker branch")]
                    [MRuleFactDescription("fact.dup", Label = "Dup Label", Description = "Dup Desc", Example = "123")]
                    [MRuleFactDescription("")]
                    [MRuleFactDescription]
                    [MRuleCatalogEntry(
                        DisplayName = "Method Level Display",
                        Category = "Orders",
                        Icon = "cart",
                        Tags = new[] { "order", "vip", "" },
                        Description = "Method level desc",
                        IsPaletteVisible = true)]
                    public void FullRule(CancellationToken ct, FactBag facts, AllTypesContext context)
                    {
                        string dynamicKey = context.PString;
                        var other = new Dictionary<string, string>();
                        other["x"] = "y";

                        // Consumed facts: untyped then typed on same key (preferExistingType: true), TryGet, const, nameof, ignored forms
                        _ = facts.Get("fact.dup");
                        _ = facts.Get<string>("fact.dup");
                        facts.TryGet<int>(ConstKey, out _);
                        _ = facts.Get<string>(nameof(AllTypesContext.PString));
                        _ = facts.Get();
                        _ = facts.Get<string>(dynamicKey);
                        facts.Other("ignored");

                        // Produced facts: inferred type, explicit generic type updating same key (preferExistingType: false), indexer, ignored forms
                        facts.Set("fact.dup", context.PInt);
                        facts.Set<decimal>("fact.dup", 12.5m);
                        facts.Set("onlyOneArg");
                        facts.Set(dynamicKey, "ignored");
                        facts["fact.indexed"] = context.Deep;
                        facts[ConstKey] = context.PGuid;
                        facts[dynamicKey] = "ignored";
                    }

                    // Uses class-level MRuleCatalogEntry fallback + top-level array context + no context param variant
                    [MExtractAsRule]
                    public void ArrayContextRule(ItemDto[] items, FactBag facts)
                    {
                        facts.Set("items.count", items.Length);
                    }

                    [MExtractAsRule("NO_CONTEXT_RULE", Order = 1)]
                    public void NoContextRule(FactBag facts, CancellationToken ct)
                    {
                        facts.Set("ping", true);
                    }
                }
            }
            """;

        Compilation compilation = CreateCompilation(source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new RuleCatalogRegistrationGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out ImmutableArray<Diagnostic> diagnostics);

        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        string generated = driver.GetRunResult().GeneratedTrees.Single().ToString();

        Assert.Contains("FULL_SCHEMA_RULE", generated);
        Assert.Contains("Method Level Display", generated);
        Assert.Contains("Class Level Display", generated);
        Assert.Contains("NO_CONTEXT_RULE", generated);
        Assert.Contains("ArrayContextRule", generated);
        Assert.Contains("Dup Label", generated);
        Assert.Contains("Dup Desc", generated);
        Assert.Contains("123", generated);
        Assert.Contains("fact.const", generated);
        Assert.Contains("fact.indexed", generated);
        Assert.Contains("itemArray[]", generated);
        Assert.Contains("itemEnumerable[]", generated);
        Assert.Contains("itemList[]", generated);
        Assert.Contains("items.sku", generated);
        Assert.Contains("boolean", generated);
        Assert.Contains("number", generated);
        Assert.Contains("date", generated);
        Assert.Contains("array", generated);
        Assert.DoesNotContain("privateProp", generated);
        Assert.DoesNotContain("staticProp", generated);
        Assert.DoesNotContain("writeOnlyProp", generated);
    }
}
