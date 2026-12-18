namespace Muonroi.CodeStandards.Tests;

using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Muonroi.CodeStandards.Analyzers;
using Xunit;

public class Mstd0004_DirectMGuardBypassAnalyzerTests
{
    private const string ExceptionsPrelude = @"
namespace Muonroi.Core.Abstractions.Exceptions
{
    public abstract class MException : System.Exception
    {
        protected MException(string message) : base(message) { }
    }
    public sealed class MInternalException : MException
    {
        public MInternalException(string message) : base(message) { }
    }
    public sealed class MConfigurationException : MException
    {
        public MConfigurationException(string message) : base(message) { }
    }
    public sealed class MArgumentException : MException
    {
        public MArgumentException(string message) : base(message) { }
    }
    public sealed class MNotFoundException : MException
    {
        public MNotFoundException(string message) : base(message) { }
    }
    public sealed class MCustomDomainException : MException
    {
        public MCustomDomainException(string message) : base(message) { }
    }
}
";

    [Theory]
    [InlineData("MInternalException")]
    [InlineData("MConfigurationException")]
    [InlineData("MArgumentException")]
    [InlineData("MNotFoundException")]
    public void Mstd0004_DirectThrowStatement_ForbiddenMException_ShouldError(string exceptionType)
    {
        string source = ExceptionsPrelude + $@"
namespace Muonroi.MyService
{{
    using Muonroi.Core.Abstractions.Exceptions;

    public class MyService
    {{
        public void DoWork()
        {{
            throw new {exceptionType}(""direct throw"");
        }}
    }}
}}
";
        ImmutableArray<Diagnostic> diagnostics = GetDiagnostics(source);
        Diagnostic diagnostic = Assert.Single(diagnostics, d => d.Id == "MSTD0004");
        Assert.Contains(exceptionType, diagnostic.GetMessage());
    }

    [Fact]
    public void Mstd0004_DirectThrowExpression_ForbiddenMException_ShouldError()
    {
        string source = ExceptionsPrelude + @"
namespace Muonroi.MyService
{
    using Muonroi.Core.Abstractions.Exceptions;

    public class MyService
    {
        public int GetValue(string? value) =>
            value is not null ? value.Length : throw new MArgumentException(""missing"");
    }
}
";
        ImmutableArray<Diagnostic> diagnostics = GetDiagnostics(source);
        Assert.Contains(diagnostics, d => d.Id == "MSTD0004");
    }

    [Fact]
    public void Mstd0004_DirectThrow_InRootMuonroiNamespace_ShouldError()
    {
        string source = ExceptionsPrelude + @"
namespace Muonroi
{
    using Muonroi.Core.Abstractions.Exceptions;

    public class RootService
    {
        public void Run() => throw new MNotFoundException(""missing"");
    }
}
";
        ImmutableArray<Diagnostic> diagnostics = GetDiagnostics(source);
        Assert.Contains(diagnostics, d => d.Id == "MSTD0004");
    }

    [Fact]
    public void Mstd0004_ThrowOtherMException_ShouldNotError()
    {
        string source = ExceptionsPrelude + @"
namespace Muonroi.MyService
{
    using Muonroi.Core.Abstractions.Exceptions;

    public class MyService
    {
        public void DoWork()
        {
            throw new MCustomDomainException(""domain error"");
        }
    }
}
";
        ImmutableArray<Diagnostic> diagnostics = GetDiagnostics(source);
        Assert.DoesNotContain(diagnostics, d => d.Id == "MSTD0004");
    }

    [Fact]
    public void Mstd0004_RethrowAndThrowVariable_ShouldNotError()
    {
        string source = ExceptionsPrelude + @"
namespace Muonroi.MyService
{
    using Muonroi.Core.Abstractions.Exceptions;

    public class MyService
    {
        public void Rethrow()
        {
            try { }
            catch
            {
                throw;
            }
        }

        public void ThrowExisting(MArgumentException ex)
        {
            throw ex;
        }
    }
}
";
        ImmutableArray<Diagnostic> diagnostics = GetDiagnostics(source);
        Assert.DoesNotContain(diagnostics, d => d.Id == "MSTD0004");
    }

    [Fact]
    public void Mstd0004_InsideGuardsNamespace_ShouldNotError()
    {
        string source = ExceptionsPrelude + @"
namespace Muonroi.Core.Abstractions.Guards
{
    using Muonroi.Core.Abstractions.Exceptions;

    public static class MGuard
    {
        public static void ThrowInvalid()
        {
            throw new MArgumentException(""guard"");
        }
    }
}
";
        ImmutableArray<Diagnostic> diagnostics = GetDiagnostics(source);
        Assert.DoesNotContain(diagnostics, d => d.Id == "MSTD0004");
    }

    [Fact]
    public void Mstd0004_InNonMuonroiNamespace_ShouldNotError()
    {
        string source = ExceptionsPrelude + @"
namespace MyApp.Services
{
    using Muonroi.Core.Abstractions.Exceptions;

    public class AppService
    {
        public void Run()
        {
            throw new MInternalException(""external"");
        }
    }
}
";
        ImmutableArray<Diagnostic> diagnostics = GetDiagnostics(source);
        Assert.DoesNotContain(diagnostics, d => d.Id == "MSTD0004");
    }

    [Fact]
    public void Mstd0004_InGlobalNamespace_ShouldNotError()
    {
        string source = ExceptionsPrelude + @"
using Muonroi.Core.Abstractions.Exceptions;

public class GlobalService
{
    public void Run()
    {
        throw new MInternalException(""global"");
    }
}
";
        ImmutableArray<Diagnostic> diagnostics = GetDiagnostics(source);
        Assert.DoesNotContain(diagnostics, d => d.Id == "MSTD0004");
    }

    [Fact]
    public void Mstd0004_InTestAssembly_ShouldNotError()
    {
        string source = ExceptionsPrelude + @"
namespace Muonroi.MyService
{
    using Muonroi.Core.Abstractions.Exceptions;

    public class MyServiceTests
    {
        public void Run()
        {
            throw new MNotFoundException(""test"");
        }
    }
}
";
        ImmutableArray<Diagnostic> diagnostics = GetDiagnostics(source, assemblyName: "MyProject.Tests");
        Assert.DoesNotContain(diagnostics, d => d.Id == "MSTD0004");
    }

    [Fact]
    public void Mstd0004_WithNullAssemblyName_ShouldError()
    {
        string source = ExceptionsPrelude + @"
namespace Muonroi.MyService
{
    using Muonroi.Core.Abstractions.Exceptions;

    public class MyService
    {
        public void Run()
        {
            throw new MConfigurationException(""bad config"");
        }
    }
}
";
        ImmutableArray<Diagnostic> diagnostics = GetDiagnostics(source, assemblyName: null);
        Assert.Contains(diagnostics, d => d.Id == "MSTD0004");
    }

    private static ImmutableArray<Diagnostic> GetDiagnostics(string source, string? assemblyName = "TestCompilation")
    {
        List<MetadataReference> references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(
                System.IO.Path.Combine(
                    System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!,
                    "System.Runtime.dll")),
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName,
            new[] { CSharpSyntaxTree.ParseText(source) },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        ImmutableArray<DiagnosticAnalyzer> analyzers =
            ImmutableArray.Create<DiagnosticAnalyzer>(new Mstd0004_DirectMGuardBypassAnalyzer());
        return compilation.WithAnalyzers(analyzers)
            .GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
    }
}
