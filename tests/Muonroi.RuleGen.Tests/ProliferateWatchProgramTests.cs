using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Muonroi.RuleEngine.Proliferation.Models;

namespace Muonroi.RuleGen.Tests;

[Collection(BuildSerialCollection.Name)]
public sealed class ProliferateWatchProgramTests
{
    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "muonroi-rulegen-misc-cmd-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ProliferateWatchProgramTests] Cleanup warning for '{dir}': {ex.Message}");
        }
    }

    private static CommandContext CreateContext(string workingDirectory, Dictionary<string, string> rawOptions)
    {
        return new CommandContext
        {
            WorkingDirectory = workingDirectory,
            Config = new RuleGenConfig(),
            RawOptions = new Dictionary<string, string>(rawOptions, StringComparer.OrdinalIgnoreCase)
        };
    }

    private static int GetUnusedLoopbackPort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<int> InvokeProgramMainAsync(params string[] args)
    {
        MethodInfo? mainMethod = typeof(Program).GetMethod("Main", BindingFlags.NonPublic | BindingFlags.Static);
        mainMethod.Should().NotBeNull();
        Task<int> task = (Task<int>)mainMethod!.Invoke(null, [args])!;
        return await task;
    }

    // -------------------------------------------------------------------------
    // CommandLineWriter
    // -------------------------------------------------------------------------

    [Fact]
    public void CommandLineWriter_WriteHelpers_ShouldExecuteWithoutThrowing()
    {
        Action act = () =>
        {
            CommandLineWriter.WriteSuccess("ok [brackets]");
            CommandLineWriter.WriteSuccess(null!);
            CommandLineWriter.WriteError("err [brackets]");
            CommandLineWriter.WriteError(null!);
            CommandLineWriter.WriteWarning("warn [brackets]");
            CommandLineWriter.WriteWarning(null!);
            CommandLineWriter.WriteInfo("info [brackets]");
            CommandLineWriter.WriteInfo(null!);
            CommandLineWriter.WriteLocationError("loc err", "file.cs", 42);
            CommandLineWriter.WriteLocationError(null!, null!, 1);
        };

        act.Should().NotThrow();
    }

    [Fact]
    public void CommandLineWriter_PrintUsage_ShouldRenderWithoutThrowing()
    {
        Action act = CommandLineWriter.PrintUsage;
        act.Should().NotThrow();
    }

    // -------------------------------------------------------------------------
    // Program.Main
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ProgramMain_ShouldDispatchAllCommandsAndHandleExceptionsInProcess()
    {
        string tempDir = CreateTempDir();
        TextWriter origErr = Console.Error;
        using StringWriter errCapture = new();
        try
        {
            Console.SetError(errCapture);

            // Empty args render usage cleanly and exit with 1; help aliases render usage and exit with 0
            (await InvokeProgramMainAsync()).Should().Be(1);
            (await InvokeProgramMainAsync("help")).Should().Be(0);
            (await InvokeProgramMainAsync("--help")).Should().Be(0);
            (await InvokeProgramMainAsync("-h")).Should().Be(0);

            // Unknown command prints usage + error and exits with 1
            (await InvokeProgramMainAsync("does-not-exist")).Should().Be(1);
            errCapture.ToString().Should().Contain("Unknown command 'does-not-exist'");

            // Dispatch each command arm with missing required args -> exercises switch arms + error handling
            (await InvokeProgramMainAsync("extract")).Should().Be(1);
            (await InvokeProgramMainAsync("verify")).Should().Be(1);
            (await InvokeProgramMainAsync("register")).Should().Be(1);
            (await InvokeProgramMainAsync("generate-tests")).Should().Be(1);
            (await InvokeProgramMainAsync("merge")).Should().Be(1);
            (await InvokeProgramMainAsync("split")).Should().Be(1);
            (await InvokeProgramMainAsync("watch")).Should().Be(1);
            (await InvokeProgramMainAsync("proliferate")).Should().Be(1);
            (await InvokeProgramMainAsync("security-audit")).Should().Be(1);
            errCapture.ToString().Should().Contain("[rulegen] ERROR:");
        }
        finally
        {
            Console.SetError(origErr);
            SafeDeleteDir(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // ProliferateCommand (in-process)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ProliferateCommand_ValidationFailures_ShouldReturn1()
    {
        string tempDir = CreateTempDir();
        try
        {
            // Missing --workflow-name
            int rc1 = await ProliferateCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["ruleset-file"] = "x.json"
            }));
            rc1.Should().Be(1);

            // Missing --ruleset-file
            int rc2 = await ProliferateCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["workflow-name"] = "order-wf"
            }));
            rc2.Should().Be(1);

            // Nonexistent ruleset file
            int rc3 = await ProliferateCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["workflow-name"] = "order-wf",
                ["ruleset-file"] = Path.Combine(tempDir, "missing.json")
            }));
            rc3.Should().Be(1);
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task ProliferateCommand_RunAsync_AndRunInlineAsync_ShouldExportReportsForFormatsAndFlowGraph()
    {
        string tempDir = CreateTempDir();
        string? prevEndpoint = Environment.GetEnvironmentVariable("MUONROI_Proliferation__OllamaEndpoint");
        string? prevFallback = Environment.GetEnvironmentVariable("MUONROI_Proliferation__FallbackModel");
        string? prevTimeout = Environment.GetEnvironmentVariable("MUONROI_Proliferation__AiTimeoutSeconds");
        try
        {
            int closedPort = GetUnusedLoopbackPort();
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__OllamaEndpoint", $"http://127.0.0.1:{closedPort}");
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__FallbackModel", "");
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__AiTimeoutSeconds", "1");

            // DecisionTable JSON with many columns so > 20 scenarios can be produced when max-scenarios is large
            string decisionTableJson = """
                {
                  "workflowName": "order-approval",
                  "hitPolicy": "FIRST",
                  "inputColumns": [
                    { "name": "amount", "dataType": "decimal", "isRequired": true },
                    { "name": "tier", "dataType": "string", "isRequired": true },
                    { "name": "country", "dataType": "string", "isRequired": false },
                    { "name": "isVip", "dataType": "boolean", "isRequired": true },
                    { "name": "age", "dataType": "int", "isRequired": true },
                    { "name": "score", "dataType": "int", "isRequired": false },
                    { "name": "currency", "dataType": "string", "isRequired": false }
                  ],
                  "outputColumns": [
                    { "name": "approved", "dataType": "boolean" }
                  ],
                  "rows": [
                    { "inputs": { "amount": "> 100", "tier": "'Gold'" }, "outputs": { "approved": true } }
                  ]
                }
                """;

            string rulesetFile = Path.Combine(tempDir, "decision-table.json");
            await File.WriteAllTextAsync(rulesetFile, decisionTableJson);

            // 1. xunit format (default) with max-scenarios=25
            string xunitOut = Path.Combine(tempDir, "reports", "xunit.xml");
            int rcXunit = await ProliferateCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["workflow-name"] = "order-approval",
                ["ruleset-file"] = rulesetFile,
                ["output"] = xunitOut,
                ["format"] = "xunit",
                ["max-scenarios"] = "25"
            }));
            rcXunit.Should().Be(0);
            File.Exists(xunitOut).Should().BeTrue();

            // 2. trx format
            string trxOut = Path.Combine(tempDir, "reports", "result.trx");
            int rcTrx = await ProliferateCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["workflow-name"] = "order-approval",
                ["ruleset-file"] = rulesetFile,
                ["output"] = trxOut,
                ["format"] = "trx",
                ["max-scenarios"] = "5"
            }));
            rcTrx.Should().Be(0);
            File.Exists(trxOut).Should().BeTrue();

            // 3. json format fallback
            string jsonOut = Path.Combine(tempDir, "reports", "fallback.xml");
            int rcJson = await ProliferateCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["workflow-name"] = "order-approval",
                ["ruleset-file"] = rulesetFile,
                ["output"] = jsonOut,
                ["format"] = "json",
                ["max-scenarios"] = "not-a-number"
            }));
            rcJson.Should().Be(0);
            File.Exists(jsonOut).Should().BeTrue();

            // 4. RunInlineAsync with FlowGraph ruleset so FlowCoverage branch executes
            string flowGraphJson = """
                {
                  "workflowName": "approval-flow",
                  "nodes": [
                    { "id": "start", "type": "start", "label": "Start" },
                    { "id": "check", "type": "decision", "label": "Check Amount", "condition": "amount > 1000" },
                    { "id": "approve", "type": "end", "label": "Approve" },
                    { "id": "reject", "type": "end", "label": "Reject" }
                  ],
                  "edges": [
                    { "source": "start", "target": "check" },
                    { "source": "check", "target": "approve", "condition": "amount > 1000" },
                    { "source": "check", "target": "reject", "condition": "amount <= 1000" }
                  ]
                }
                """;

            ProliferationPlan flowPlan = await ProliferateCommand.RunInlineAsync("approval-flow", flowGraphJson, tempDir);
            flowPlan.Should().NotBeNull();
            flowPlan.SeedRuleCode.Should().Be("approval-flow");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__OllamaEndpoint", prevEndpoint);
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__FallbackModel", prevFallback);
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__AiTimeoutSeconds", prevTimeout);
            SafeDeleteDir(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // WatchCommand (deterministic, zero leaked FileSystemWatchers)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WatchCommand_ValidationAndInitialExtractFailure_ShouldThrowAndCleanUp()
    {
        string tempDir = CreateTempDir();
        try
        {
            // 1. Missing --source
            Func<Task> actMissingOpt = () => WatchCommand.RunAsync(CreateContext(tempDir, []));
            await actMissingOpt.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*Missing required option --source*");

            // 2. Nonexistent --source directory
            Func<Task> actMissingDir = () => WatchCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source"] = Path.Combine(tempDir, "NoSuchWatchDir")
            }));
            await actMissingDir.Should().ThrowAsync<DirectoryNotFoundException>();

            // 3. Existing empty watch dir: sets up panel, CancelKeyPress, FileSystemWatcher, events, then initial ExtractCommand throws (disposing watcher cleanly)
            string emptyWatchDir = Path.Combine(tempDir, "EmptyWatch");
            Directory.CreateDirectory(emptyWatchDir);
            Func<Task> actEmptyWatch = () => WatchCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source"] = emptyWatchDir
            }));
            await actEmptyWatch.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*No source files discovered*");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }
}
