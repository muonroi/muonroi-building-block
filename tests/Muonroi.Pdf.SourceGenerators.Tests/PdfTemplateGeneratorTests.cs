using System.Text;
using Microsoft.CodeAnalysis.Text;

namespace Muonroi.Pdf.SourceGenerators.Tests;

/// <summary>
/// Tests for PdfTemplateGenerator — verifies that the source generator:
/// 1. Emits a sealed renderer class implementing IMPdfRenderer&lt;TModel&gt; for [PdfTemplate]-decorated models.
/// 2. Emits the DI service-extension method alongside the renderer.
/// </summary>
public sealed class PdfTemplateGeneratorTests
{
    // -----------------------------------------------------------------------
    // Shared stubs included in every test compilation
    // -----------------------------------------------------------------------

    private const string PdfTemplateAttributeStub = """
        using System;
        namespace Muonroi.Pdf.Abstractions
        {
            [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
            public sealed class PdfTemplateAttribute : Attribute
            {
                public PdfTemplateAttribute(string templateId, string? templateResourceName = null)
                {
                    TemplateId = templateId;
                    TemplateResourceName = templateResourceName;
                }
                public string TemplateId { get; }
                public string? TemplateResourceName { get; }
            }
        }
        """;

    private const string PdfAbstractionsStubs = """
        using System;
        using System.IO;
        using System.Threading;
        using System.Threading.Tasks;
        namespace Muonroi.Pdf.Abstractions
        {
            public interface IMPdfRenderer<in TModel>
            {
                string TemplateId { get; }
                Task<PdfRenderResult> RenderAsync(TModel model, Stream destination,
                    PdfRenderOptions? options = null, CancellationToken cancellationToken = default);
            }
            public interface IMPdfService
            {
                Task<PdfRenderResult> RenderAsync(string html, Stream destination,
                    PdfRenderOptions options, CancellationToken cancellationToken = default);
            }
            public sealed record PdfRenderResult(int PageCount);
            public sealed record PdfRenderOptions();
        }
        namespace Microsoft.Extensions.DependencyInjection
        {
            public interface IServiceCollection { }
        }
        namespace Microsoft.Extensions.DependencyInjection.Extensions
        {
            public static class ServiceCollectionDescriptorExtensions
            {
                public static void TryAddSingleton<TService, TImplementation>(
                    this Microsoft.Extensions.DependencyInjection.IServiceCollection services)
                    where TService : class
                    where TImplementation : class, TService
                { }
            }
        }
        """;

    // -----------------------------------------------------------------------
    // Helper: run generator and return generated source texts
    // -----------------------------------------------------------------------

    private static IReadOnlyList<string> RunGenerator(string testSource, params string[] additionalSources)
    {
        // Do NOT include PdfTemplateAttributeStub here — the SG emits it via RegisterPostInitializationOutput.
        // Including it would create a duplicate definition causing ForAttributeWithMetadataName to fail.
        var sources = new List<string> { PdfAbstractionsStubs, testSource };
        sources.AddRange(additionalSources);

        var syntaxTrees = sources.Select(s => CSharpSyntaxTree.ParseText(s)).ToArray();

        var references = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Attribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.IO.Stream).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Threading.Tasks.Task).Assembly.Location),
        };

        var compilation = CSharpCompilation.Create(
            "TestAssembly",
            syntaxTrees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var generator = new PdfTemplateGenerator();
        var driver = CSharpGeneratorDriver.Create(generator);
        driver = (CSharpGeneratorDriver)driver.RunGeneratorsAndUpdateCompilation(
            compilation, out _, out _);

        var runResult = driver.GetRunResult();
        return runResult.GeneratedTrees
            .Select(t => t.ToString())
            .ToList();
    }

    // -----------------------------------------------------------------------
    // Test 1 — Generator emits renderer class for [PdfTemplate]-decorated class
    // -----------------------------------------------------------------------

    [Fact]
    public void Generator_EmitsRenderer_ForPdfTemplateDecoratedClass()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("invoice")]
                public partial class InvoiceModel
                {
                    public string CustomerName { get; set; } = "";
                }
            }
            """;

        var generatedSources = RunGenerator(testSource);

        Assert.True(generatedSources.Count > 0, "Expected at least one generated source file.");


        // Renderer class must exist
        var rendererSource = generatedSources.FirstOrDefault(s => s.Contains("InvoiceModelPdfRenderer"));
        Assert.NotNull(rendererSource);

        // Must implement IMPdfRenderer
        Assert.Contains("IMPdfRenderer", rendererSource);

        // TemplateId must return the supplied id
        Assert.Contains("\"invoice\"", rendererSource);

        // Must be a sealed class
        Assert.Contains("sealed class InvoiceModelPdfRenderer", rendererSource);
    }

    // -----------------------------------------------------------------------
    // Test 2 — Generator emits DI service extension for [PdfTemplate]-decorated class
    // -----------------------------------------------------------------------

    [Fact]
    public void Generator_EmitsServiceExtension_ForPdfTemplateDecoratedClass()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("invoice")]
                public partial class InvoiceModel
                {
                    public string CustomerName { get; set; } = "";
                }
            }
            """;

        var generatedSources = RunGenerator(testSource);

        Assert.True(generatedSources.Count > 0, "Expected at least one generated source file.");

        // Service extensions class must exist
        var extSource = generatedSources.FirstOrDefault(s => s.Contains("AddPdfRendererInvoiceModel"));
        Assert.NotNull(extSource);

        // Must use TryAddSingleton
        Assert.Contains("TryAddSingleton", extSource);

        // Must reference the renderer type
        Assert.Contains("InvoiceModelPdfRenderer", extSource);
    }

    // -----------------------------------------------------------------------
    // Enhanced helper supporting AdditionalTexts, diagnostics & compilation
    // -----------------------------------------------------------------------

    private sealed class InMemoryAdditionalText : AdditionalText
    {
        private readonly string? _content;

        public InMemoryAdditionalText(string path, string? content)
        {
            Path = path;
            _content = content;
        }

        public override string Path { get; }

        public override SourceText? GetText(CancellationToken cancellationToken = default)
            => _content is null ? null : SourceText.From(_content, Encoding.UTF8);
    }

    private sealed record GeneratorExecutionResult(
        IReadOnlyList<string> GeneratedSources,
        ImmutableArray<Diagnostic> GeneratorDiagnostics,
        Compilation OutputCompilation,
        CSharpGeneratorDriver Driver);

    private static CSharpCompilation CreateCompilation(string testSource, params string[] additionalSources)
    {
        var sources = new List<string> { PdfAbstractionsStubs, testSource };
        sources.AddRange(additionalSources);

        var syntaxTrees = sources.Select(s => CSharpSyntaxTree.ParseText(s)).ToArray();

        var references = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location),
            MetadataReference.CreateFromFile(typeof(Attribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.IO.Stream).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Threading.Tasks.Task).Assembly.Location),
        };

        return CSharpCompilation.Create(
            "TestAssembly",
            syntaxTrees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static GeneratorExecutionResult RunGeneratorDetailed(
        string testSource,
        IEnumerable<AdditionalText>? additionalTexts = null,
        params string[] additionalSources)
    {
        var compilation = CreateCompilation(testSource, additionalSources);
        var generator = new PdfTemplateGenerator();
        var driver = CSharpGeneratorDriver.Create(
            generators: [generator.AsSourceGenerator()],
            additionalTexts: additionalTexts ?? []);

        driver = (CSharpGeneratorDriver)driver.RunGeneratorsAndUpdateCompilation(
            compilation, out var outputCompilation, out var diagnostics);

        var runResult = driver.GetRunResult();
        var generatedSources = runResult.GeneratedTrees.Select(t => t.ToString()).ToList();

        return new GeneratorExecutionResult(generatedSources, diagnostics, outputCompilation, driver);
    }

    // -----------------------------------------------------------------------
    // Diagnostics: PDFSG0001 (NotPartial) & PDFSG0002 (EmptyTemplateId)
    // -----------------------------------------------------------------------

    [Fact]
    public void Generator_NonPartialClass_ReportsPdfsg0001Warning_AndStillEmitsRenderer()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("invoice-non-partial")]
                public class NonPartialInvoiceModel
                {
                    public string Name { get; set; } = "";
                }
            }
            """;

        var result = RunGeneratorDetailed(testSource);

        var warning = Assert.Single(result.GeneratorDiagnostics);
        Assert.Equal("PDFSG0001", warning.Id);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains("NonPartialInvoiceModel", warning.GetMessage());

        Assert.Contains(result.GeneratedSources, s => s.Contains("sealed class NonPartialInvoiceModelPdfRenderer"));
        Assert.Contains(result.GeneratedSources, s => s.Contains("AddPdfRendererNonPartialInvoiceModel"));
    }

    [Fact]
    public void Generator_NonPartialRecord_ReportsPdfsg0001Warning_AndStillEmitsRenderer()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("record-non-partial")]
                public record NonPartialInvoiceRecord(string CustomerName);
            }
            """;

        var result = RunGeneratorDetailed(testSource);

        var warning = Assert.Single(result.GeneratorDiagnostics);
        Assert.Equal("PDFSG0001", warning.Id);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains("NonPartialInvoiceRecord", warning.GetMessage());

        Assert.Contains(result.GeneratedSources, s => s.Contains("sealed class NonPartialInvoiceRecordPdfRenderer"));
    }

    [Fact]
    public void Generator_PartialRecord_EmitsRendererWithoutDiagnostics()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("partial-record")]
                public partial record PartialInvoiceRecord(string CustomerName);
            }
            """;

        var result = RunGeneratorDetailed(testSource);

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Contains(result.GeneratedSources, s => s.Contains("sealed class PartialInvoiceRecordPdfRenderer"));
        Assert.Contains(result.GeneratedSources, s => s.Contains("AddPdfRendererPartialInvoiceRecord"));
    }

    [Fact]
    public void Generator_EmptyTemplateId_ReportsPdfsg0002Error_AndDoesNotEmitRenderer()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("")]
                public partial class EmptyIdModel { }
            }
            """;

        var result = RunGeneratorDetailed(testSource);

        var error = Assert.Single(result.GeneratorDiagnostics);
        Assert.Equal("PDFSG0002", error.Id);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Contains("EmptyIdModel", error.GetMessage());

        Assert.DoesNotContain(result.GeneratedSources, s => s.Contains("EmptyIdModelPdfRenderer"));
        Assert.DoesNotContain(result.GeneratedSources, s => s.Contains("AddPdfRendererEmptyIdModel"));
    }

    [Fact]
    public void Generator_NullTemplateId_ReportsPdfsg0002Error_AndDoesNotEmitRenderer()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate(null!)]
                public partial class NullIdModel { }
            }
            """;

        var result = RunGeneratorDetailed(testSource);

        var error = Assert.Single(result.GeneratorDiagnostics);
        Assert.Equal("PDFSG0002", error.Id);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Contains("NullIdModel", error.GetMessage());

        Assert.DoesNotContain(result.GeneratedSources, s => s.Contains("NullIdModelPdfRenderer"));
    }

    [Fact]
    public void Generator_MissingTemplateIdArgument_ReportsPdfsg0002Error()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate()]
                public partial class MissingArgModel { }
            }
            """;

        var result = RunGeneratorDetailed(testSource);

        var error = Assert.Single(result.GeneratorDiagnostics);
        Assert.Equal("PDFSG0002", error.Id);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.DoesNotContain(result.GeneratedSources, s => s.Contains("MissingArgModelPdfRenderer"));
    }

    // -----------------------------------------------------------------------
    // Syntax predicate & attribute discovery
    // -----------------------------------------------------------------------

    [Fact]
    public void Generator_StructWithPdfTemplateAttribute_IsIgnoredByPredicate()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("struct-template")]
                public partial struct StructTemplateModel
                {
                    public string Title { get; set; }
                }
            }
            """;

        var result = RunGeneratorDetailed(testSource);

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.DoesNotContain(result.GeneratedSources, s => s.Contains("StructTemplateModelPdfRenderer"));
        // Only the post-initialization PdfTemplateAttribute.g.cs should be generated
        Assert.Single(result.GeneratedSources);
        Assert.Contains("class PdfTemplateAttribute", result.GeneratedSources[0]);
    }

    [Fact]
    public void Generator_ClassWithOtherAttributesBeforePdfTemplate_FindsPdfTemplateAttribute()
    {
        const string testSource = """
            using System;
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [Obsolete("legacy")]
                [PdfTemplate("multi-attr")]
                public partial class MultiAttrModel
                {
                    public string Title { get; set; } = "";
                }
            }
            """;

        var result = RunGeneratorDetailed(testSource);

        Assert.Empty(result.GeneratorDiagnostics);
        var renderer = result.GeneratedSources.Single(s => s.Contains("sealed class MultiAttrModelPdfRenderer"));
        Assert.Contains("\"multi-attr\"", renderer);
    }

    [Fact]
    public void Generator_ClassWithoutPdfTemplateAttribute_EmitsOnlyAttributeSource()
    {
        const string testSource = """
            namespace TestApp
            {
                public partial class PlainModel
                {
                    public string Title { get; set; } = "";
                }
            }
            """;

        var result = RunGeneratorDetailed(testSource);

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Single(result.GeneratedSources);
        Assert.Contains("PdfTemplateAttribute", result.GeneratedSources[0]);
    }

    // -----------------------------------------------------------------------
    // AdditionalTexts & HTML inlining / interpolation
    // -----------------------------------------------------------------------

    [Fact]
    public void Generator_NullTemplateResourceName_EmitsEmptyHtmlStringStub()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("stub-id")]
                public partial class StubModel { }
            }
            """;

        var result = RunGeneratorDetailed(testSource);

        Assert.Empty(result.GeneratorDiagnostics);
        var renderer = result.GeneratedSources.Single(s => s.Contains("sealed class StubModelPdfRenderer"));
        Assert.Contains("string html = \"\";", renderer);
    }

    [Fact]
    public void Generator_TemplateFileNotFoundInAdditionalTexts_EmitsCommentWithEscapedMarker()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("missing-html", "templates/bad*/invoice.html")]
                public partial class MissingTemplateModel { }
            }
            """;

        var additionalTexts = new AdditionalText[]
        {
            new InMemoryAdditionalText("/other/unrelated.html", "<h1>Other</h1>"),
        };

        var result = RunGeneratorDetailed(testSource, additionalTexts);

        Assert.Empty(result.GeneratorDiagnostics);
        var renderer = result.GeneratedSources.Single(s => s.Contains("sealed class MissingTemplateModelPdfRenderer"));
        Assert.Contains("/* template file not found in AdditionalTexts: templates/bad* /invoice.html */", renderer);
    }

    [Fact]
    public void Generator_AdditionalTextReturningNullSourceText_EmitsNotFoundComment()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("null-text", "templates/null.html")]
                public partial class NullTextModel { }
            }
            """;

        var additionalTexts = new AdditionalText[]
        {
            new InMemoryAdditionalText("/app/templates/null.html", null),
        };

        var result = RunGeneratorDetailed(testSource, additionalTexts);

        Assert.Empty(result.GeneratorDiagnostics);
        var renderer = result.GeneratedSources.Single(s => s.Contains("sealed class NullTextModelPdfRenderer"));
        Assert.Contains("/* template file not found in AdditionalTexts: templates/null.html */", renderer);
    }

    [Fact]
    public void Generator_PlainHtmlWithoutTokensOrBraces_InlinesVerbatimStringWithEscapedQuotes()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("plain-html", "templates/plain.html")]
                public partial class PlainHtmlModel { }
            }
            """;

        var additionalTexts = new AdditionalText[]
        {
            new InMemoryAdditionalText("/project/templates/plain.html", "<h1 class=\"title\">Hello World</h1>"),
        };

        var result = RunGeneratorDetailed(testSource, additionalTexts);

        Assert.Empty(result.GeneratorDiagnostics);
        var renderer = result.GeneratedSources.Single(s => s.Contains("sealed class PlainHtmlModelPdfRenderer"));
        Assert.Contains("string html = @\"<h1 class=\"\"title\"\">Hello World</h1>\";", renderer);
    }

    [Fact]
    public void Generator_EmptyHtmlAdditionalText_InlinesEmptyVerbatimString()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("empty-html", "templates/empty.html")]
                public partial class EmptyHtmlModel { }
            }
            """;

        var additionalTexts = new AdditionalText[]
        {
            new InMemoryAdditionalText("/project/templates/empty.html", ""),
        };

        var result = RunGeneratorDetailed(testSource, additionalTexts);

        Assert.Empty(result.GeneratorDiagnostics);
        var renderer = result.GeneratedSources.Single(s => s.Contains("sealed class EmptyHtmlModelPdfRenderer"));
        Assert.Contains("string html = @\"\";", renderer);
    }

    [Fact]
    public void Generator_BackslashAdditionalTextPath_MatchesForwardSlashResourceNameCaseInsensitively()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("win-path", "templates/receipt.html")]
                public partial class WinPathModel
                {
                    public string Number { get; set; } = "";
                }
            }
            """;

        var additionalTexts = new AdditionalText[]
        {
            new InMemoryAdditionalText(@"C:\Repo\Templates\Receipt.html", "<p>Receipt #{{Number}}</p>"),
        };

        var result = RunGeneratorDetailed(testSource, additionalTexts);

        Assert.Empty(result.GeneratorDiagnostics);
        var renderer = result.GeneratedSources.Single(s => s.Contains("sealed class WinPathModelPdfRenderer"));
        Assert.Contains("string html = $@\"<p>Receipt #{model.Number}</p>\";", renderer);
    }

    [Fact]
    public void Generator_HtmlWithMultipleTokensCssBracesAndQuotes_BuildsValidInterpolatedHtml()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("full-invoice", "templates/invoice.html")]
                public partial class FullInvoiceModel
                {
                    public string CustomerName { get; set; } = "";
                    public decimal Total { get; set; }
                }
            }
            """;

        const string html = "<style>body { color: red; }</style><div class=\"inv\"><h1>{{CustomerName}}</h1><p>Total: {{Total}}</p></div>";

        var additionalTexts = new AdditionalText[]
        {
            new InMemoryAdditionalText("/app/templates/other.html", "<p>ignored</p>"),
            new InMemoryAdditionalText("/app/templates/invoice.html", html),
        };

        var result = RunGeneratorDetailed(testSource, additionalTexts);

        Assert.Empty(result.GeneratorDiagnostics);
        var renderer = result.GeneratedSources.Single(s => s.Contains("sealed class FullInvoiceModelPdfRenderer"));
        Assert.Contains(
            "string html = $@\"<style>body {{ color: red; }}</style><div class=\"\"inv\"\"><h1>{model.CustomerName}</h1><p>Total: {model.Total}</p></div>\";",
            renderer);

        var compilationErrors = result.OutputCompilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        Assert.Empty(compilationErrors);
    }

    [Fact]
    public void Generator_HtmlWithOnlyOpenBrace_EscapesBraceInInterpolatedString()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("open-brace", "templates/open.html")]
                public partial class OpenBraceModel { }
            }
            """;

        var additionalTexts = new AdditionalText[]
        {
            new InMemoryAdditionalText("/templates/open.html", "<p>open { brace</p>"),
        };

        var result = RunGeneratorDetailed(testSource, additionalTexts);

        Assert.Empty(result.GeneratorDiagnostics);
        var renderer = result.GeneratedSources.Single(s => s.Contains("sealed class OpenBraceModelPdfRenderer"));
        Assert.Contains("string html = $@\"<p>open {{ brace</p>\";", renderer);
    }

    [Fact]
    public void Generator_HtmlWithOnlyCloseBrace_EscapesBraceInInterpolatedString()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("close-brace", "templates/close.html")]
                public partial class CloseBraceModel { }
            }
            """;

        var additionalTexts = new AdditionalText[]
        {
            new InMemoryAdditionalText("/templates/close.html", "<p>close } brace</p>"),
        };

        var result = RunGeneratorDetailed(testSource, additionalTexts);

        Assert.Empty(result.GeneratorDiagnostics);
        var renderer = result.GeneratedSources.Single(s => s.Contains("sealed class CloseBraceModelPdfRenderer"));
        Assert.Contains("string html = $@\"<p>close }} brace</p>\";", renderer);
    }

    // -----------------------------------------------------------------------
    // String escaping, multiple models & incremental caching
    // -----------------------------------------------------------------------

    [Fact]
    public void Generator_TemplateIdWithQuotesAndBackslashes_EscapesAndCompilesCleanly()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("inv\\\"2026\\v1")]
                public partial class EscapedIdModel { }
            }
            """;

        var result = RunGeneratorDetailed(testSource);

        Assert.Empty(result.GeneratorDiagnostics);
        var renderer = result.GeneratedSources.Single(s => s.Contains("sealed class EscapedIdModelPdfRenderer"));
        Assert.Contains("public string TemplateId => \"inv\\\\\\\"2026\\\\v1\";", renderer);

        var compilationErrors = result.OutputCompilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        Assert.Empty(compilationErrors);
    }

    [Fact]
    public void Generator_MultipleDecoratedModels_EmitsRendererAndExtensionsForEach()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("first")]
                public partial class FirstModel { }

                [PdfTemplate("second")]
                public partial class SecondModel { }
            }
            """;

        var result = RunGeneratorDetailed(testSource);

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Contains(result.GeneratedSources, s => s.Contains("sealed class FirstModelPdfRenderer"));
        Assert.Contains(result.GeneratedSources, s => s.Contains("AddPdfRendererFirstModel"));
        Assert.Contains(result.GeneratedSources, s => s.Contains("sealed class SecondModelPdfRenderer"));
        Assert.Contains(result.GeneratedSources, s => s.Contains("AddPdfRendererSecondModel"));
    }

    [Fact]
    public void Generator_IncrementalRun_ProducesConsistentCachedOutput()
    {
        const string testSource = """
            using Muonroi.Pdf.Abstractions;
            namespace TestApp
            {
                [PdfTemplate("cached-id", "templates/cached.html")]
                public partial class CachedModel
                {
                    public string Title { get; set; } = "";
                }
            }
            """;

        var compilation = CreateCompilation(testSource);
        var additionalTexts = new AdditionalText[]
        {
            new InMemoryAdditionalText("/app/templates/cached.html", "<h1>{{Title}}</h1>"),
        };

        var generator = new PdfTemplateGenerator();
        var driver = CSharpGeneratorDriver.Create(
            generators: [generator.AsSourceGenerator()],
            additionalTexts: additionalTexts);

        driver = (CSharpGeneratorDriver)driver.RunGenerators(compilation);
        var firstRun = driver.GetRunResult();

        // Re-run on the same compilation to exercise incremental value-model equality caching
        driver = (CSharpGeneratorDriver)driver.RunGenerators(compilation);
        var secondRun = driver.GetRunResult();

        Assert.Empty(firstRun.Diagnostics);
        Assert.Empty(secondRun.Diagnostics);
        Assert.Equal(firstRun.GeneratedTrees.Length, secondRun.GeneratedTrees.Length);
    }
}
