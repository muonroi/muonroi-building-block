namespace Muonroi.CodeStandards.Tests;

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Muonroi.CodeStandards.Analyzers;
using Muonroi.CodeStandards.CodeFixes;
using Xunit;

public class Mstd0002_NullForgivingCodeFixTests
{
    [Fact]
    public async Task Mstd0002_CodeFix_ReplacesNullForgivingWithMGuardNotNull()
    {
        string source = @"
#nullable enable
namespace Muonroi.MyService
{
    public class Product { public int Id; }
    public class MyService
    {
        public int Read(Product? product) { return product!.Id; }
    }
}
";
        string fixedSource = await ApplyCodeFixAsync(source);

        Assert.Contains("MGuard.NotNull(product)", fixedSource);
        Assert.DoesNotContain("product!", fixedSource);
        Assert.Contains("using Muonroi.Core.Abstractions.Guards", fixedSource);
    }

    [Fact]
    public void Mstd0002_CodeFix_MetadataProperties_ShouldBeConfigured()
    {
        Mstd0002_NullForgivingCodeFix codeFix = new Mstd0002_NullForgivingCodeFix();

        Assert.Contains("MSTD0002", codeFix.FixableDiagnosticIds);
        Assert.Same(WellKnownFixAllProviders.BatchFixer, codeFix.GetFixAllProvider());
    }

    [Fact]
    public async Task Mstd0002_CodeFix_WhenGuardsUsingAlreadyExists_DoesNotDuplicateUsing()
    {
        string source = @"
#nullable enable
using System;
using Muonroi.Core.Abstractions.Guards;

namespace Muonroi.MyService
{
    public class Product { public int Id; }
    public class MyService
    {
        public int Read(Product? product) { return product!.Id; }
    }
}
";
        string fixedSource = await ApplyCodeFixAsync(source);

        Assert.Contains("MGuard.NotNull(product)", fixedSource);
        int occurrences = fixedSource.Split("using Muonroi.Core.Abstractions.Guards;").Length - 1;
        Assert.Equal(1, occurrences);
    }

    [Fact]
    public async Task Mstd0002_CodeFix_WhenOtherUsingsAndNonNameAliasExist_AddsGuardsUsing()
    {
        string source = @"
#nullable enable
using System;
using IntPair = (int A, int B);

namespace Muonroi.MyService
{
    public class Product { public int Id; }
    public class MyService
    {
        public int Read(Product? product) { return product!.Id; }
    }
}
";
        string fixedSource = await ApplyCodeFixAsync(source);

        Assert.Contains("MGuard.NotNull(product)", fixedSource);
        Assert.Contains("using Muonroi.Core.Abstractions.Guards;", fixedSource);
    }

    [Fact]
    public async Task Mstd0002_CodeFix_DiagnosticOnOperandChildNode_ResolvesAncestorPostfix()
    {
        string source = @"
#nullable enable
namespace Muonroi.MyService
{
    public class Product { public int Id; }
    public class MyService
    {
        public int Read(Product? product) { return product!.Id; }
    }
}
";
        Document document = CreateDocument(source);
        SyntaxNode root = (await document.GetSyntaxRootAsync())!;
        SyntaxNode operandNode = root.DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax>()
            .First()
            .Operand;

        Diagnostic synthetic = CreateSyntheticMstd0002Diagnostic(operandNode.GetLocation());
        List<CodeAction> actions = await RegisterCodeFixesForDiagnosticAsync(document, synthetic);

        Assert.Single(actions);
        ImmutableArray<CodeActionOperation> operations =
            await actions[0].GetOperationsAsync(CancellationToken.None);
        ApplyChangesOperation applyOp = operations.OfType<ApplyChangesOperation>().First();
        Document changedDoc = applyOp.ChangedSolution.GetDocument(document.Id)!;
        string fixedSource = (await changedDoc.GetTextAsync()).ToString();
        Assert.Contains("MGuard.NotNull(product)", fixedSource);
    }

    [Fact]
    public async Task Mstd0002_CodeFix_DiagnosticOnNonPostfixNode_DoesNotRegisterFix()
    {
        string source = @"
#nullable enable
namespace Muonroi.MyService
{
    public class MyService
    {
        public string Read(string s) { return s; }
    }
}
";
        Document document = CreateDocument(source);
        SyntaxNode root = (await document.GetSyntaxRootAsync())!;
        SyntaxNode returnNode = root.DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax>()
            .First();

        Diagnostic synthetic = CreateSyntheticMstd0002Diagnostic(returnNode.GetLocation());
        List<CodeAction> actions = await RegisterCodeFixesForDiagnosticAsync(document, synthetic);

        Assert.Empty(actions);
    }

    [Fact]
    public async Task Mstd0002_CodeFix_DiagnosticOnPostIncrementExpression_DoesNotRegisterFix()
    {
        string source = @"
#nullable enable
namespace Muonroi.MyService
{
    public class MyService
    {
        public int Next(int value) { return value++; }
    }
}
";
        Document document = CreateDocument(source);
        SyntaxNode root = (await document.GetSyntaxRootAsync())!;
        SyntaxNode incrementNode = root.DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax>()
            .First();

        Diagnostic synthetic = CreateSyntheticMstd0002Diagnostic(incrementNode.GetLocation());
        List<CodeAction> actions = await RegisterCodeFixesForDiagnosticAsync(document, synthetic);

        Assert.Empty(actions);
    }

    private static Document CreateDocument(string source)
    {
        CSharpParseOptions parseOptions = CSharpParseOptions.Default
            .WithLanguageVersion(LanguageVersion.Latest);

        AdhocWorkspace workspace = new AdhocWorkspace();
        Project project = workspace.AddProject("TestProject", LanguageNames.CSharp)
            .WithCompilationOptions(
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                    .WithNullableContextOptions(NullableContextOptions.Enable))
            .WithParseOptions(parseOptions)
            .AddMetadataReference(MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
            .AddMetadataReference(MetadataReference.CreateFromFile(
                System.IO.Path.Combine(
                    System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!,
                    "System.Runtime.dll")));

        return project.AddDocument("Test.cs", SourceText.From(source));
    }

    private static Diagnostic CreateSyntheticMstd0002Diagnostic(Location location)
    {
        DiagnosticDescriptor descriptor = new DiagnosticDescriptor(
            id: "MSTD0002",
            title: "Test",
            messageFormat: "Test",
            category: "Muonroi.CodeStandards",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);
        return Diagnostic.Create(descriptor, location);
    }

    private static async Task<List<CodeAction>> RegisterCodeFixesForDiagnosticAsync(
        Document document,
        Diagnostic diagnostic)
    {
        Mstd0002_NullForgivingCodeFix codeFix = new Mstd0002_NullForgivingCodeFix();
        List<CodeAction> actions = new List<CodeAction>();
        CodeFixContext fixContext = new CodeFixContext(
            document, diagnostic, (action, _) => actions.Add(action), CancellationToken.None);
        await codeFix.RegisterCodeFixesAsync(fixContext);
        return actions;
    }

    private static async Task<string> ApplyCodeFixAsync(string source)
    {
        Document document = CreateDocument(source);

        Compilation? compilation = await document.Project.GetCompilationAsync();
        Assert.NotNull(compilation);

        ImmutableArray<DiagnosticAnalyzer> analyzers =
            ImmutableArray.Create<DiagnosticAnalyzer>(new Mstd0002_NullForgivingAnalyzer());
        ImmutableArray<Diagnostic> diagnostics =
            await compilation!.WithAnalyzers(analyzers).GetAnalyzerDiagnosticsAsync();

        Diagnostic? target = diagnostics.FirstOrDefault(d => d.Id == "MSTD0002");
        Assert.NotNull(target);

        List<CodeAction> actions = await RegisterCodeFixesForDiagnosticAsync(document, target!);
        Assert.NotEmpty(actions);

        ImmutableArray<CodeActionOperation> operations =
            await actions[0].GetOperationsAsync(CancellationToken.None);
        ApplyChangesOperation applyOp = operations.OfType<ApplyChangesOperation>().First();
        Document changedDoc = applyOp.ChangedSolution.GetDocument(document.Id)!;
        SourceText changedText = await changedDoc.GetTextAsync();
        return changedText.ToString();
    }
}
