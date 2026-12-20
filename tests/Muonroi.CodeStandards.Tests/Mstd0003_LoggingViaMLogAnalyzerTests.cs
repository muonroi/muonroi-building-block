namespace Muonroi.CodeStandards.Tests;

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Muonroi.CodeStandards.Analyzers;
using Xunit;

public class Mstd0003_LoggingViaMLogAnalyzerTests
{
    // Fake logging infrastructure compiled into every test source so the analyzer can resolve
    // Microsoft.Extensions.Logging.ILogger, Muonroi.Logging.Abstractions.IMLog and Serilog.Log
    // without referencing the real assemblies (which would conflict with these declarations).
    private const string Prelude = @"
namespace Microsoft.Extensions.Logging
{
    public interface ILogger
    {
        void Log(string message);
        void BeginScope(string state);
    }
    public interface ILogger<out T> : ILogger { }
    public interface ICustomMsLogger : ILogger
    {
        void LogCustom(string message);
    }
    public sealed class NonLoggerDisposable : System.IDisposable
    {
        public void Dispose() { }
        public void LogFake(string message) { }
    }
    public static class LoggerExtensions
    {
        public static void LogInformation(this ILogger logger, string message) { }
        public static void LogError(this ILogger logger, string message) { }
        public static void LogWarning(this ILogger logger, string message) { }
        public static void LogDebug(this ILogger logger, string message) { }
    }
}
namespace Muonroi.Logging.Abstractions
{
    public interface IMLog : Microsoft.Extensions.Logging.ILogger { void Info(string message); }
    public interface IMLog<out T> : IMLog, Microsoft.Extensions.Logging.ILogger<T> { }
}
namespace CustomLogging
{
    public interface ILogger { void LogCustom(string message); }
    public interface IMLog : Microsoft.Extensions.Logging.ILogger { }
}
namespace Serilog
{
    public static class Log
    {
        public static void Error(string message) { }
        public static void Information(string message) { }
    }
}
";

    [Fact]
    public void Mstd0003_ConsoleWriteLine_InMuonroiNamespace_ShouldError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    public class Worker
    {
        public void Run() { System.Console.WriteLine(""hello""); }
    }
}";
        Assert.Contains(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_ConsoleErrorWriteLine_ShouldError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    public class Worker
    {
        public void Run() { System.Console.Error.WriteLine(""boom""); }
    }
}";
        Assert.Contains(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_DebugWriteLine_ShouldError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    public class Worker
    {
        public void Run() { System.Diagnostics.Debug.WriteLine(""x""); }
    }
}";
        Assert.Contains(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_SerilogStaticLog_ShouldError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    public class Worker
    {
        public void Run() { Serilog.Log.Error(""x""); }
    }
}";
        Assert.Contains(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_RawILoggerLogCall_ShouldError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    using Microsoft.Extensions.Logging;
    public class Worker
    {
        private readonly ILogger<Worker> _logger;
        public Worker(ILogger<Worker> logger) { _logger = logger; }
        public void Run() { _logger.LogInformation(""x""); }
    }
}";
        Assert.Contains(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_IMLogUsage_ShouldNotError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    using Microsoft.Extensions.Logging;
    using Muonroi.Logging.Abstractions;
    public class Worker
    {
        private readonly IMLog<Worker> _log;
        public Worker(IMLog<Worker> log) { _log = log; }
        public void Run()
        {
            _log.Info(""x"");
            _log.LogInformation(""y"");
        }
    }
}";
        Assert.DoesNotContain(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_LoggingInfrastructureNamespace_ShouldNotError()
    {
        string source = Prelude + @"
namespace Muonroi.Logging
{
    using Microsoft.Extensions.Logging;
    public class Wrapper
    {
        private readonly ILogger<Wrapper> _inner;
        public Wrapper(ILogger<Wrapper> inner) { _inner = inner; }
        public void Run() { _inner.LogInformation(""x""); System.Console.WriteLine(""y""); }
    }
}";
        Assert.DoesNotContain(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_NonMuonroiNamespace_ShouldNotError()
    {
        string source = Prelude + @"
namespace MyApp.Services
{
    public class Worker
    {
        public void Run() { System.Console.WriteLine(""x""); }
    }
}";
        Assert.DoesNotContain(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_InTestAssembly_ShouldNotError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    public class Worker
    {
        public void Run() { System.Console.WriteLine(""x""); }
    }
}";
        Assert.DoesNotContain(
            GetDiagnostics(source, assemblyName: "MyProject.Tests"),
            d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_ConsoleReadLine_ShouldNotError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    public class Worker
    {
        public string? Run() { return System.Console.ReadLine(); }
    }
}";
        Assert.DoesNotContain(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_ConsoleWrite_ShouldError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    public class Worker
    {
        public void Run() { System.Console.Write(""hello""); }
    }
}";
        Assert.Contains(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_ConsoleOutWriteAndWriteLine_ShouldError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    public class Worker
    {
        public void Run()
        {
            System.Console.Out.Write(""a"");
            System.Console.Out.WriteLine(""b"");
        }
    }
}";
        ImmutableArray<Diagnostic> diagnostics = GetDiagnostics(source);
        Assert.Equal(2, diagnostics.Count(d => d.Id == "MSTD0003"));
    }

    [Fact]
    public void Mstd0003_TraceWriteLine_ShouldError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    public class Worker
    {
        public void Run() { System.Diagnostics.Trace.WriteLine(""trace""); }
    }
}";
        Assert.Contains(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_NonConsoleTextWriterPropertyAndLocal_ShouldNotError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    public static class StreamHolder
    {
        public static System.IO.TextWriter Out => System.IO.TextWriter.Null;
        public static System.IO.TextWriter Stream => System.IO.TextWriter.Null;
    }

    public class Worker
    {
        public void Run()
        {
            System.IO.TextWriter local = System.IO.TextWriter.Null;
            local.WriteLine(""local"");
            StreamHolder.Out.WriteLine(""custom out"");
            StreamHolder.Stream.Write(""custom stream"");
        }
    }
}";
        Assert.DoesNotContain(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_DirectILoggerLogAndCustomMsLogger_ShouldError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    using Microsoft.Extensions.Logging;

    public class Worker
    {
        public void Run(ILogger logger, ICustomMsLogger customLogger)
        {
            logger.Log(""direct"");
            customLogger.LogCustom(""custom"");
        }
    }
}";
        ImmutableArray<Diagnostic> diagnostics = GetDiagnostics(source);
        Assert.Equal(2, diagnostics.Count(d => d.Id == "MSTD0003"));
    }

    [Fact]
    public void Mstd0003_ILoggerBeginScopeAndNonLoggerInMsNamespace_ShouldNotError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    using Microsoft.Extensions.Logging;

    public class Worker
    {
        public void Run(ILogger logger, NonLoggerDisposable helper)
        {
            logger.BeginScope(""scope"");
            helper.LogFake(""not a logger"");
        }
    }
}";
        Assert.DoesNotContain(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_StaticLoggerExtensionsAndUsingStaticInvocation_ShouldNotError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    using Microsoft.Extensions.Logging;
    using static Microsoft.Extensions.Logging.LoggerExtensions;

    public class Worker
    {
        public void Run(ILogger logger)
        {
            LoggerExtensions.LogInformation(logger, ""static member access"");
            LogInformation(logger, ""using static identifier"");
        }
    }
}";
        Assert.DoesNotContain(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_DerivedIMLogInterface_ShouldNotError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    using Microsoft.Extensions.Logging;
    using Muonroi.Logging.Abstractions;

    public interface IAppCompositeLog : System.IDisposable, IMLog { }

    public class Worker
    {
        public void Run(IAppCompositeLog log)
        {
            log.LogInformation(""via derived IMLog"");
        }
    }
}";
        Assert.DoesNotContain(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_FakeIMLogInWrongNamespace_ShouldError()
    {
        string source = Prelude + @"
namespace Muonroi.MyService
{
    using Microsoft.Extensions.Logging;

    public class Worker
    {
        public void Run(CustomLogging.IMLog fakeLog)
        {
            fakeLog.LogInformation(""fake IMLog"");
        }
    }
}";
        Assert.Contains(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    [Fact]
    public void Mstd0003_FakeILoggerInWrongNamespaceAndUnresolvedCall_ShouldNotError()
    {
        string source = Prelude + @"
namespace Microsoft.Extensions.Logging
{
    public sealed class FakeNamespaceLoggerImpl : CustomLogging.ILogger
    {
        public void LogCustom(string message) { }
    }
}

namespace Muonroi.MyService
{
    public class Worker
    {
        public void Run(Microsoft.Extensions.Logging.FakeNamespaceLoggerImpl fake)
        {
            fake.LogCustom(""wrong ILogger namespace"");
            NonExistentMethodCall();
        }
    }
}";
        Assert.DoesNotContain(GetDiagnostics(source), d => d.Id == "MSTD0003");
    }

    private static ImmutableArray<Diagnostic> GetDiagnostics(string source, string assemblyName = "TestCompilation")
    {
        CSharpParseOptions parseOptions = CSharpParseOptions.Default
            .WithLanguageVersion(LanguageVersion.Latest);

        // Use the full trusted-platform-assembly set so framework types referenced by the
        // analyzer (System.Console, System.Diagnostics.Debug, System.IO.TextWriter, ...) resolve.
        // The real Microsoft.Extensions.Logging / Serilog / Muonroi.Logging assemblies are NOT
        // in this set, so the in-source fakes above are unambiguous.
        string tpa = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        List<MetadataReference> references = tpa
            .Split(Path.PathSeparator)
            .Where(p => p.Length > 0)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList();

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName,
            new[] { CSharpSyntaxTree.ParseText(source, parseOptions) },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithNullableContextOptions(NullableContextOptions.Enable));

        ImmutableArray<DiagnosticAnalyzer> analyzers =
            ImmutableArray.Create<DiagnosticAnalyzer>(new Mstd0003_LoggingViaMLogAnalyzer());
        return compilation.WithAnalyzers(analyzers)
            .GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
    }
}
