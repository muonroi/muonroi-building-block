using System.Net;
using System.Net.Sockets;

namespace Muonroi.RuleGen.Tests;

[Collection(BuildSerialCollection.Name)]
public sealed class ExtractCommandTests
{
    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "muonroi-rulegen-extract-cmd-tests", Guid.NewGuid().ToString("N"));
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
            Debug.WriteLine($"[ExtractCommandTests] Cleanup warning for '{dir}': {ex.Message}");
        }
    }

    private static CommandContext CreateContext(string workingDirectory, Dictionary<string, string> rawOptions, RuleGenConfig? config = null)
    {
        return new CommandContext
        {
            WorkingDirectory = workingDirectory,
            Config = config ?? new RuleGenConfig(),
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

    [Fact]
    public async Task RunAsync_WhenNoAttributedMethodsFound_ShouldReturn2()
    {
        string tempDir = CreateTempDir();
        try
        {
            string srcFile = Path.Combine(tempDir, "Plain.cs");
            await File.WriteAllTextAsync(srcFile, "namespace Demo; public class Plain { public void DoNothing() {} }");

            CommandContext ctx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source"] = srcFile,
                ["output"] = Path.Combine(tempDir, "Out")
            });

            int rc = await ExtractCommand.RunAsync(ctx);
            rc.Should().Be(2);
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RunAsync_WhenValidationFails_ShouldReturn3()
    {
        string tempDir = CreateTempDir();
        try
        {
            string srcFile = Path.Combine(tempDir, "DuplicateRules.cs");
            await File.WriteAllTextAsync(srcFile, """
                using Muonroi.RuleEngine.Abstractions;

                namespace Demo.Validation;

                public class BadHandler
                {
                    [MExtractAsRule("DUP-001", Order = 1, DependsOn = new[] { "MISSING-DEP" })]
                    public Task<RuleResult> First(MyCtx ctx) => Task.FromResult(RuleResult.Passed());

                    [MExtractAsRule("DUP-001", Order = 2)]
                    public Task<RuleResult> Second(MyCtx ctx) => Task.FromResult(RuleResult.Passed());
                }
                """);

            CommandContext ctx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source"] = srcFile,
                ["output"] = Path.Combine(tempDir, "Out"),
                ["validate"] = "true"
            });

            int rc = await ExtractCommand.RunAsync(ctx);
            rc.Should().Be(3);
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RunAsync_FullPipeline_OrganizeByNamespace_GenerateTests_AutoRegister_Dispatchers_AndOverwrite()
    {
        string tempDir = CreateTempDir();
        try
        {
            string srcDir = Path.Combine(tempDir, "src");
            Directory.CreateDirectory(srcDir);

            // Include a rule with global namespace AND one with block namespace AND a warning (e.g. negative order or self-contained)
            await File.WriteAllTextAsync(Path.Combine(srcDir, "OrderRules.cs"), """
                using Muonroi.RuleEngine.Abstractions;

                namespace Demo.Orders
                {
                    public class OrderRules
                    {
                        [MExtractAsRule("ORD-001", Order = 1)]
                        public Task<RuleResult> CheckOrder(OrderContext ctx, FactBag facts, CancellationToken ct)
                        {
                            return Task.FromResult(RuleResult.Passed());
                        }
                    }
                }
                """);

            await File.WriteAllTextAsync(Path.Combine(srcDir, "GlobalRule.cs"), """
                using Muonroi.RuleEngine.Abstractions;

                public class GlobalRuleHost
                {
                    [MExtractAsRule("GLB-001", Order = 2)]
                    public Task<RuleResult> CheckGlobal(OrderContext ctx) => Task.FromResult(RuleResult.Passed());
                }
                """);

            string outDir = Path.Combine(tempDir, "Generated", "Rules");
            string dispatcherDir = Path.Combine(tempDir, "Generated", "Dispatchers");

            // First run: organize by namespace, generate tests, auto-register, generate dispatchers, register dispatchers
            CommandContext ctx1 = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source-dir"] = srcDir,
                ["output"] = outDir,
                ["organize-by-namespace"] = "true",
                ["generate-tests"] = "true",
                ["validate"] = "true",
                ["parallel"] = "true",
                ["tenant"] = "tenant-a",
                ["auto-register"] = "true",
                ["registration-file-name"] = "CustomReg.g.cs",
                ["registration-class"] = "CustomRegExtensions",
                ["registration-namespace"] = "Demo.Reg",
                ["generate-dispatchers"] = "true",
                ["register-dispatchers"] = "true",
                ["include-rule-engine"] = "true",
                ["dispatcher-output"] = dispatcherDir,
                ["dispatcher-namespace"] = "Demo.Dispatchers",
                ["dispatcher-overwrite"] = "false",
                ["dispatcher-suffix"] = "CustomDispatcher",
                ["workflow-name"] = "order-wf"
            });

            int rc1 = await ExtractCommand.RunAsync(ctx1);
            rc1.Should().Be(0);

            File.Exists(Path.Combine(outDir, "Demo", "Orders", "ORD_001.g.cs")).Should().BeTrue();
            File.Exists(Path.Combine(outDir, "global", "GLB_001.g.cs")).Should().BeTrue();
            File.Exists(Path.Combine(outDir, "Tests", "ORD_001RuleTests.cs")).Should().BeTrue();
            File.Exists(Path.Combine(outDir, "CustomReg.g.cs")).Should().BeTrue();
            Directory.GetFiles(dispatcherDir, "*.cs").Should().NotBeEmpty();

            string regContent = await File.ReadAllTextAsync(Path.Combine(outDir, "CustomReg.g.cs"));
            regContent.Should().Contain("namespace Demo.Reg;");
            regContent.Should().Contain("CustomRegExtensions");

            // Second run with dispatcher-overwrite=false (hits skippedDispatcherCount++) and proliferate without workflow-name (hits warning)
            CommandContext ctx2 = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source-dir"] = srcDir,
                ["output"] = outDir,
                ["auto-register"] = "true",
                ["generate-dispatchers"] = "true",
                ["register-dispatchers"] = "false",
                ["dispatcher-output"] = dispatcherDir,
                ["dispatcher-overwrite"] = "false",
                ["dispatcher-suffix"] = "CustomDispatcher",
                ["proliferate"] = "true",
                ["validate"] = "false"
            });

            int rc2 = await ExtractCommand.RunAsync(ctx2);
            rc2.Should().Be(0);

            // Third run with dispatcher-overwrite=true (overwrites existing dispatcher)
            CommandContext ctx3 = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source-dir"] = srcDir,
                ["output"] = outDir,
                ["auto-register"] = "true",
                ["generate-dispatchers"] = "true",
                ["dispatcher-output"] = dispatcherDir,
                ["dispatcher-overwrite"] = "true",
                ["dispatcher-suffix"] = "CustomDispatcher"
            });

            int rc3 = await ExtractCommand.RunAsync(ctx3);
            rc3.Should().Be(0);
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RunAsync_WithProliferateAndWorkflowName_ShouldRunInlineProliferation()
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

            string srcFile = Path.Combine(tempDir, "OrderCheck.cs");
            await File.WriteAllTextAsync(srcFile, """
                using Muonroi.RuleEngine.Abstractions;

                namespace Demo.Prolif;

                public class OrderCheck
                {
                    [MExtractAsRule("PROL-001", Order = 1)]
                    public Task<RuleResult> ValidateOrder(OrderContext ctx, int amount, string customerCode)
                    {
                        return Task.FromResult(RuleResult.Passed());
                    }
                }
                """);

            CommandContext ctx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source"] = srcFile,
                ["output"] = Path.Combine(tempDir, "Out"),
                ["proliferate"] = "true",
                ["workflow-name"] = "order-prolif-wf"
            });

            int rc = await ExtractCommand.RunAsync(ctx);
            rc.Should().Be(0);
            File.Exists(Path.Combine(tempDir, "Out", "PROL_001.g.cs")).Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__OllamaEndpoint", prevEndpoint);
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__FallbackModel", prevFallback);
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__AiTimeoutSeconds", prevTimeout);
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public void ExtractOptions_FromContext_CoversProjectSourceDirAndRelativeNamespaceResolution()
    {
        string tempDir = CreateTempDir();
        try
        {
            // 1. --project inference + block namespace + special segment normalization
            string projDir = Path.Combine(tempDir, "MyProj");
            Directory.CreateDirectory(projDir);
            string projPath = Path.Combine(projDir, "MyProj.csproj");
            File.WriteAllText(projPath, "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
            File.WriteAllText(Path.Combine(projDir, "Sample.cs"), "namespace Company.Core.Domain\n{\n    public class Foo {}\n}");

            CommandContext projCtx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["project"] = projPath
            });
            ExtractCommand.ExtractOptions projOpts = ExtractCommand.ExtractOptions.FromContext(projCtx);
            projOpts.Output.Should().Be(Path.Combine(projDir, "Generated", "Rules"));
            projOpts.Namespace.Should().Be("Company.Core.Domain.Generated.Rules");

            // 2. --source-dir with output navigating up ("..") and into digit-leading / dash-only segment
            string srcSub = Path.Combine(tempDir, "App", "Feature");
            Directory.CreateDirectory(srcSub);
            File.WriteAllText(Path.Combine(srcSub, "F.cs"), "namespace Company.App.Feature;\npublic class F {}");

            string targetSibling = Path.Combine(tempDir, "App", "123-gen", "---");
            CommandContext dirCtx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source-dir"] = srcSub,
                ["output"] = targetSibling
            });
            ExtractCommand.ExtractOptions dirOpts = ExtractCommand.ExtractOptions.FromContext(dirCtx);
            dirOpts.Namespace.Should().Be("Company.App._123_gen");

            // 3. --source-dir with no output -> infers <sourceDir>/Rules
            CommandContext dirDefaultOutCtx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source-dir"] = srcSub
            });
            ExtractCommand.ExtractOptions dirDefaultOpts = ExtractCommand.ExtractOptions.FromContext(dirDefaultOutCtx);
            dirDefaultOpts.Output.Should().Be(Path.Combine(srcSub, "Rules"));
            dirDefaultOpts.Namespace.Should().Be("Company.App.Feature.Rules");

            // 4. --source pointing to directory with no namespace in files -> falls back to configured / default
            string emptyNsDir = Path.Combine(tempDir, "NoNsDir");
            Directory.CreateDirectory(emptyNsDir);
            File.WriteAllText(Path.Combine(emptyNsDir, "GlobalOnly.cs"), "public class GlobalOnly {}");
            CommandContext noNsCtx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source"] = emptyNsDir
            });
            ExtractCommand.ExtractOptions noNsOpts = ExtractCommand.ExtractOptions.FromContext(noNsCtx);
            noNsOpts.Output.Should().Be(Path.Combine(emptyNsDir, "Rules"));
            noNsOpts.Namespace.Should().Be("Generated.Rules");

            // 5. Explicit --namespace overrides everything
            CommandContext explicitNsCtx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source"] = emptyNsDir,
                ["namespace"] = "Explicit.Rules.Ns"
            });
            ExtractCommand.ExtractOptions explicitOpts = ExtractCommand.ExtractOptions.FromContext(explicitNsCtx);
            explicitOpts.Namespace.Should().Be("Explicit.Rules.Ns");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }
}
