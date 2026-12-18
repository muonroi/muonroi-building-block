namespace Muonroi.Tenancy.SiteProfile.SourceGenerators.Tests;

/// <summary>
/// Provides offline .NET runtime metadata references from TRUSTED_PLATFORM_ASSEMBLIES
/// so Roslyn analyzer/generator tests never attempt NuGet downloads at runtime.
/// </summary>
public static class OfflineTestReferences
{
    /// <summary>
    /// Empty ReferenceAssemblies instance (no NuGet package resolution).
    /// </summary>
    public static readonly ReferenceAssemblies Empty = new("net8.0");

    /// <summary>
    /// Cached BCL MetadataReferences loaded from the current test host's TRUSTED_PLATFORM_ASSEMBLIES.
    /// </summary>
    public static ImmutableArray<MetadataReference> BclReferences { get; } = LoadBclReferences();

    private static ImmutableArray<MetadataReference> LoadBclReferences()
    {
        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (string.IsNullOrEmpty(tpa))
        {
            return ImmutableArray.Create<MetadataReference>(
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        }

        var builder = ImmutableArray.CreateBuilder<MetadataReference>();
        foreach (var path in tpa.Split(Path.PathSeparator))
        {
            if (string.IsNullOrEmpty(path))
                continue;

            var fileName = Path.GetFileName(path);
            if (fileName.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("netstandard.dll", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase))
            {
                builder.Add(MetadataReference.CreateFromFile(path));
            }
        }

        return builder.ToImmutable();
    }

    /// <summary>
    /// Configures a <see cref="CSharpAnalyzerTest{TAnalyzer, TVerifier}"/> to use local BCL references
    /// on both the primary project and all additional projects.
    /// </summary>
    public static CSharpAnalyzerTest<TAnalyzer, DefaultVerifier> ConfigureOffline<TAnalyzer>(
        this CSharpAnalyzerTest<TAnalyzer, DefaultVerifier> test)
        where TAnalyzer : DiagnosticAnalyzer, new()
    {
        test.ReferenceAssemblies = Empty;
        test.TestState.AdditionalReferences.AddRange(BclReferences);
        foreach (var project in test.TestState.AdditionalProjects.Values)
        {
            project.AdditionalReferences.AddRange(BclReferences);
        }
        return test;
    }

    /// <summary>
    /// Runs a <see cref="DiagnosticAnalyzer"/> directly on a Roslyn compilation built from the given sources
    /// and optional referenced compilations, returning all analyzer diagnostics.
    /// </summary>
    public static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync<TAnalyzer>(
        IEnumerable<(string FilePath, string Source)> sources,
        IEnumerable<MetadataReference>? extraReferences = null,
        string assemblyName = "TestAssembly")
        where TAnalyzer : DiagnosticAnalyzer, new()
    {
        var syntaxTrees = sources
            .Select(s => CSharpSyntaxTree.ParseText(s.Source, path: s.FilePath))
            .ToArray();

        var refs = new List<MetadataReference>(BclReferences);
        if (extraReferences is not null)
        {
            refs.AddRange(extraReferences);
        }

        var compilation = CSharpCompilation.Create(
            assemblyName,
            syntaxTrees,
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var analyzer = new TAnalyzer();
        var compilationWithAnalyzers = compilation.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(analyzer));

        return await compilationWithAnalyzers.GetAnalyzerDiagnosticsAsync(CancellationToken.None);
    }

    /// <summary>
    /// Compiles a referenced assembly in-memory and returns its <see cref="MetadataReference"/>.
    /// </summary>
    public static MetadataReference CreateAssemblyReference(
        string assemblyName,
        IEnumerable<string> sources,
        IEnumerable<MetadataReference>? extraReferences = null)
    {
        var trees = sources.Select(s => CSharpSyntaxTree.ParseText(s)).ToArray();
        var refs = new List<MetadataReference>(BclReferences);
        if (extraReferences is not null)
        {
            refs.AddRange(extraReferences);
        }

        var compilation = CSharpCompilation.Create(
            assemblyName,
            trees,
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var ms = new MemoryStream();
        var emitResult = compilation.Emit(ms);
        if (!emitResult.Success)
        {
            var errors = string.Join(Environment.NewLine, emitResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
            throw new InvalidOperationException($"Failed to emit referenced assembly '{assemblyName}': {errors}");
        }

        return MetadataReference.CreateFromImage(ms.ToArray());
    }
}

/// <summary>
/// Shared helper that wraps CSharpAnalyzerTest setup for all MSP0xx analyzer tests.
/// </summary>
/// <typeparam name="TAnalyzer">The Roslyn DiagnosticAnalyzer to test.</typeparam>
public static class CSharpAnalyzerVerifier<TAnalyzer>
    where TAnalyzer : DiagnosticAnalyzer, new()
{
    /// <summary>
    /// Creates a <see cref="DiagnosticResult"/> template for the given diagnostic ID.
    /// Callers chain .WithLocation() and .WithArguments() to complete the expectation.
    /// </summary>
    public static DiagnosticResult Diagnostic(string diagnosticId)
        => CSharpAnalyzerVerifier<TAnalyzer, DefaultVerifier>.Diagnostic(diagnosticId);

    /// <summary>
    /// Runs the analyzer against <paramref name="source"/> and asserts that exactly
    /// the <paramref name="expected"/> diagnostics are produced.
    /// </summary>
    public static async Task VerifyAnalyzerAsync(string source, params DiagnosticResult[] expected)
    {
        var test = new CSharpAnalyzerTest<TAnalyzer, DefaultVerifier>
        {
            TestCode = source,
        }.ConfigureOffline();
        test.ExpectedDiagnostics.AddRange(expected);
        await test.RunAsync(CancellationToken.None);
    }
}
