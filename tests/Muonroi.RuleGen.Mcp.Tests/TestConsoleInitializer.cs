using System.Runtime.CompilerServices;
using Spectre.Console;

namespace Muonroi.RuleGen.Mcp.Tests;

internal static class TestConsoleInitializer
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        // Pre-initialize Spectre.Console's static AnsiConsole singleton with a non-disposable sink
        // so ConsoleIsolationRunner's temporary StringWriter is never captured and later written to
        // after disposal by AnsiConsole.Status / CommandLineWriter across sequential tests.
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(TextWriter.Null),
            Interactive = InteractionSupport.No
        });
    }
}
