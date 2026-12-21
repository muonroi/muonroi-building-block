namespace Muonroi.RuleGen.Mcp.Tests;

[Collection("NonParallel")]
public sealed class RuleGenToolCoverageTests
{
    private readonly MJsonSerializeService _jsonService = new();

    [Fact]
    public async Task ExtractRulesTool_Covers_ValidationErrors_ConfigLoading_OrganizeByNamespace_And_GenerateTests()
    {
        using TestWorkspace workspace = new();
        WriteRuleGenProject(workspace);

        // 1. Validation error (duplicate rule code) -> returns 0 extracted and non-empty Errors
        _ = workspace.WriteFile(
            Path.Combine("DupHandlers", "DupRuleSource.cs"),
            """
            using Muonroi.RuleEngine.Abstractions;

            namespace Sample.Dup;

            public sealed class DupRuleSource
            {
                [MExtractAsRule("DUP_RULE", Order = 1, HookPoint = HookPoint.BeforeRule)]
                public Task<RuleResult> FirstAsync(OrderContext ctx, FactBag facts, CancellationToken ct = default)
                    => Task.FromResult(RuleResult.Passed());

                [MExtractAsRule("DUP_RULE", Order = 2, HookPoint = HookPoint.BeforeRule)]
                public Task<RuleResult> SecondAsync(OrderContext ctx, FactBag facts, CancellationToken ct = default)
                    => Task.FromResult(RuleResult.Passed());
            }

            public sealed class OrderContext { public decimal Amount { get; set; } }
            """);

        ExtractRulesTool extractTool = new(_jsonService);
        JsonElement errorResult = JsonSerializer.Deserialize<JsonElement>(
            await extractTool.ExecuteAsync(
                "DupHandlers",
                Path.Combine("Out", "Dup"),
                workingDirectory: workspace.RootPath,
                ct: CancellationToken.None));
        Assert.Equal(0, errorResult.GetProperty("ExtractedCount").GetInt32());
        Assert.NotEmpty(errorResult.GetProperty("Errors").EnumerateArray());

        // 2. .rulegenrc.json with comments + trailing commas + organizeByNamespace: true + generateTests + tenantId + contextType + parallel + validate: false
        _ = workspace.WriteFile(
            ".rulegenrc.json",
            """
            {
              // comment supported by loader
              "extract": {
                "namespace": "Configured.Rules",
                "organizeByNamespace": true,
              },
            }
            """);
        _ = workspace.WriteFile(
            Path.Combine("Handlers", "NamespacedRuleSource.cs"),
            """
            using Muonroi.RuleEngine.Abstractions;

            namespace Sample.Billing;

            public sealed class NamespacedRuleSource
            {
                [MExtractAsRule("BILLING_CHECK", Order = 1, HookPoint = HookPoint.BeforeRule)]
                public Task<RuleResult> CheckAsync(OrderContext ctx, FactBag facts, CancellationToken ct = default)
                    => Task.FromResult(RuleResult.Passed());
            }

            public sealed class OrderContext { public decimal Amount { get; set; } }
            """);
        _ = workspace.WriteFile(
            Path.Combine("Handlers", "GlobalRuleSource.cs"),
            """
            using Muonroi.RuleEngine.Abstractions;

            public sealed class GlobalRuleSource
            {
                [MExtractAsRule("GLOBAL_CHECK", Order = 2, HookPoint = HookPoint.BeforeRule)]
                public Task<RuleResult> CheckGlobalAsync(OrderContext ctx, FactBag facts, CancellationToken ct = default)
                    => Task.FromResult(RuleResult.Passed());
            }
            """);

        JsonElement organizedResult = JsonSerializer.Deserialize<JsonElement>(
            await extractTool.ExecuteAsync(
                "Handlers",
                Path.Combine("Generated", "Organized"),
                @namespace: null,
                contextType: "OrderContext",
                generateTests: true,
                validate: false,
                tenantId: "tenant-42",
                parallel: true,
                workingDirectory: workspace.RootPath,
                ct: CancellationToken.None));

        Assert.Equal(2, organizedResult.GetProperty("ExtractedCount").GetInt32());
        string[] files = [.. organizedResult.GetProperty("Files").EnumerateArray().Select(x => x.GetString() ?? string.Empty)];
        Assert.Contains(files, f => f.Contains(Path.Combine("Sample", "Billing", "BILLING_CHECK.g.cs"), StringComparison.Ordinal));
        Assert.Contains(files, f => f.Contains(Path.Combine("global", "GLOBAL_CHECK.g.cs"), StringComparison.Ordinal));
        Assert.Contains(files, f => f.EndsWith("Tests.cs", StringComparison.Ordinal));

        // 3. .rulegen.json containing "null" -> exercises config ??= new RuleGenConfig()
        File.Delete(Path.Combine(workspace.RootPath, ".rulegenrc.json"));
        _ = workspace.WriteFile(".rulegen.json", "null");

        JsonElement nullConfigResult = JsonSerializer.Deserialize<JsonElement>(
            await extractTool.ExecuteAsync(
                "Handlers",
                Path.Combine("Generated", "NullConfig"),
                workingDirectory: workspace.RootPath,
                ct: CancellationToken.None));
        Assert.Equal(2, nullConfigResult.GetProperty("ExtractedCount").GetInt32());
    }

    [Fact]
    public async Task VerifyRulesTool_And_RegisterRulesTool_Cover_Mismatches_And_Optional_Flags()
    {
        using TestWorkspace workspace = new();
        WriteRuleGenProject(workspace);
        _ = workspace.WriteFile(
            Path.Combine("Handlers", "OrderRuleSource.cs"),
            """
            using Muonroi.RuleEngine.Abstractions;

            namespace Sample.Handlers;

            public sealed class OrderRuleSource
            {
                [MExtractAsRule("ORDER_CHECK", Order = 0, HookPoint = HookPoint.BeforeRule)]
                public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct = default)
                    => Task.FromResult(RuleResult.Passed());
            }

            public sealed class OrderContext { public decimal Amount { get; set; } }
            """);

        // Create rules directory with an extra stale file and missing ORDER_CHECK.g.cs
        _ = workspace.WriteFile(Path.Combine("StaleRules", "EXTRA_RULE.g.cs"), "// stale");

        VerifyRulesTool verifyTool = new(_jsonService);
        JsonElement mismatchResult = JsonSerializer.Deserialize<JsonElement>(
            await verifyTool.ExecuteAsync(
                "Handlers",
                "StaleRules",
                @namespace: null,
                contextType: "OrderContext",
                workingDirectory: workspace.RootPath,
                ct: CancellationToken.None));

        Assert.False(mismatchResult.GetProperty("Passed").GetBoolean());
        Assert.Contains("ORDER_CHECK.g.cs", mismatchResult.GetProperty("MissingFiles").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("EXTRA_RULE.g.cs", mismatchResult.GetProperty("ExtraFiles").EnumerateArray().Select(x => x.GetString()));

        // Extract and register with generateDispatchers: false, registerDispatchers: false, @namespace: null
        _ = await new ExtractRulesTool(_jsonService).ExecuteAsync(
            "Handlers",
            Path.Combine("Generated", "Rules"),
            workingDirectory: workspace.RootPath,
            ct: CancellationToken.None);

        RegisterRulesTool registerTool = new(_jsonService);
        JsonElement regResult = JsonSerializer.Deserialize<JsonElement>(
            await registerTool.ExecuteAsync(
                Path.Combine("Generated", "Rules"),
                Path.Combine("Generated", "Reg.g.cs"),
                @namespace: null,
                generateDispatchers: false,
                dispatcherOutputDir: Path.Combine("Generated", "Dispatchers"),
                dispatcherNamespace: "Custom.Dispatchers",
                registerDispatchers: false,
                includeRuleEngineRegistration: false,
                workingDirectory: workspace.RootPath,
                ct: CancellationToken.None));

        Assert.Equal(0, regResult.GetProperty("DispatcherCount").GetInt32());
        Assert.Equal(1, regResult.GetProperty("RuleCount").GetInt32());
        Assert.Empty(regResult.GetProperty("DispatcherFiles").EnumerateArray());
    }

    [Fact]
    public async Task MergeRulesTool_SplitRulesTool_And_LoadRulesetJsonTool_Cover_Success_And_Error_Paths()
    {
        using TestWorkspace workspace = new();
        WriteRuleGenProject(workspace);
        _ = workspace.WriteFile(
            Path.Combine("Handlers", "OrderRuleSource.cs"),
            """
            using Muonroi.RuleEngine.Abstractions;

            namespace Sample.Handlers;

            public sealed class OrderRuleSource
            {
                [MExtractAsRule("ORDER_CHECK", Order = 1, HookPoint = HookPoint.BeforeRule)]
                public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct = default)
                {
                    if (!(ctx.Amount > 0))
                    {
                        return Task.FromResult(RuleResult.Failure("Amount must be positive."));
                    }

                    return Task.FromResult(RuleResult.Passed());
                }
            }

            public sealed class OrderContext { public decimal Amount { get; set; } }
            """);

        ConsoleIsolationRunner isolationRunner = new();

        // 1. SplitRulesTool with exportJson and all optional parameters
        SplitRulesTool splitTool = new(_jsonService, isolationRunner);
        JsonElement splitWithExport = JsonSerializer.Deserialize<JsonElement>(
            await splitTool.ExecuteAsync(
                source: "Handlers",
                outputDir: Path.Combine("Split", "WithJson"),
                exportJson: Path.Combine("Split", "rules.json"),
                classTarget: "OrderRuleSource",
                workflowName: "order-wf",
                contextType: "OrderContext",
                tenantId: "tenant-1",
                version: 2,
                parallel: true,
                workingDirectory: workspace.RootPath,
                ct: CancellationToken.None));

        Assert.Equal(1, splitWithExport.GetProperty("SplitCount").GetInt32());
        string exportJsonPath = splitWithExport.GetProperty("ExportJsonPath").GetString() ?? string.Empty;
        Assert.True(File.Exists(exportJsonPath));

        // 2. SplitRulesTool without exportJson
        JsonElement splitWithoutExport = JsonSerializer.Deserialize<JsonElement>(
            await splitTool.ExecuteAsync(
                source: "Handlers",
                outputDir: Path.Combine("Split", "NoJson"),
                exportJson: null,
                workingDirectory: workspace.RootPath,
                ct: CancellationToken.None));
        Assert.Equal(1, splitWithoutExport.GetProperty("SplitCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, splitWithoutExport.GetProperty("ExportJsonPath").ValueKind);

        // 3. SplitRulesTool failure (non-existent source -> exit code != 0 -> throws InvalidOperationException)
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            splitTool.ExecuteAsync(
                source: "MissingHandlersDir",
                outputDir: Path.Combine("Split", "Fail"),
                workingDirectory: workspace.RootPath,
                ct: CancellationToken.None));

        // 4. LoadRulesetJsonTool (both explicit workingDirectory and default current directory)
        LoadRulesetJsonTool loadTool = new(_jsonService);
        JsonElement loaded = JsonSerializer.Deserialize<JsonElement>(
            loadTool.Execute(Path.Combine("Split", "rules.json"), defaultWorkflow: "order-wf", tenantId: "tenant-1", workingDirectory: workspace.RootPath));
        Assert.Equal("order-wf", loaded.GetProperty("WorkflowName").GetString());

        string originalCwd = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(workspace.RootPath);
            JsonElement loadedFromCwd = JsonSerializer.Deserialize<JsonElement>(
                loadTool.Execute(Path.Combine("Split", "rules.json"), workingDirectory: null));
            Assert.Equal("order-wf", loadedFromCwd.GetProperty("WorkflowName").GetString());
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
        }

        // 5. MergeRulesTool from rulesJson (creates OrderHandler.Generated.cs)
        _ = workspace.WriteFile(
            Path.Combine("MergeTarget", "OrderHandler.cs"),
            """
            namespace Sample.Handlers;

            public class OrderHandler
            {
            }
            """);

        MergeRulesTool mergeTool = new(_jsonService, isolationRunner);
        JsonElement mergeJsonResult = JsonSerializer.Deserialize<JsonElement>(
            await mergeTool.ExecuteAsync(
                target: Path.Combine("MergeTarget", "OrderHandler.cs"),
                rulesJson: Path.Combine("Split", "rules.json"),
                classTarget: "OrderHandler",
                contextType: "OrderContext",
                strategy: "replace",
                partialClass: true,
                compileCheck: false,
                workflowName: "order-wf",
                tenantId: "tenant-1",
                workingDirectory: workspace.RootPath,
                ct: CancellationToken.None));

        Assert.Equal(1, mergeJsonResult.GetProperty("MergedRuleCount").GetInt32());
        string[] mergedFiles = [.. mergeJsonResult.GetProperty("OutputFiles").EnumerateArray().Select(x => x.GetString() ?? string.Empty)];
        Assert.Equal(2, mergedFiles.Length);
        Assert.Contains(mergedFiles, f => f.EndsWith("OrderHandler.Generated.cs", StringComparison.Ordinal));

        // 6. MergeRulesTool from rulesDir
        JsonElement mergeRulesDirResult = JsonSerializer.Deserialize<JsonElement>(
            await mergeTool.ExecuteAsync(
                target: Path.Combine("MergeTarget", "MergedFromRulesDir.cs"),
                rulesDir: Path.Combine("Split", "NoJson"),
                compileCheck: false,
                workingDirectory: workspace.RootPath,
                ct: CancellationToken.None));
        Assert.Equal(1, mergeRulesDirResult.GetProperty("MergedRuleCount").GetInt32());

        // 7. MergeRulesTool from sourceDir
        JsonElement mergeSourceDirResult = JsonSerializer.Deserialize<JsonElement>(
            await mergeTool.ExecuteAsync(
                target: Path.Combine("MergeTarget", "MergedFromSourceDir.cs"),
                sourceDir: "Handlers",
                compileCheck: false,
                workingDirectory: workspace.RootPath,
                ct: CancellationToken.None));
        Assert.Equal(1, mergeSourceDirResult.GetProperty("MergedRuleCount").GetInt32());

        // 8. MergeRulesTool failure (compileCheck: true with missing compileTarget -> exit code 1 -> throws InvalidOperationException)
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            mergeTool.ExecuteAsync(
                target: Path.Combine("MergeTarget", "OrderHandler.cs"),
                rulesJson: Path.Combine("Split", "rules.json"),
                contextType: "OrderContext",
                compileCheck: true,
                compileTarget: "missing-compile-target.csproj",
                workingDirectory: workspace.RootPath,
                ct: CancellationToken.None));
    }

    [Fact]
    public async Task WatchRulesTool_Deterministic_InitialExtract_And_SkipInitialExtract_Both_Complete_Cleanly()
    {
        using TestWorkspace workspace = new();
        WriteRuleGenProject(workspace);
        _ = workspace.WriteFile(
            Path.Combine("Handlers", "OrderRuleSource.cs"),
            """
            using Muonroi.RuleEngine.Abstractions;

            namespace Sample.Handlers;

            public sealed class OrderRuleSource
            {
                [MExtractAsRule("WATCH_ORDER", Order = 0, HookPoint = HookPoint.BeforeRule)]
                public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct = default)
                    => Task.FromResult(RuleResult.Passed());
            }

            public sealed class OrderContext { public decimal Amount { get; set; } }
            """);

        WatchRulesTool tool = new(_jsonService);

        // 1. Run with initial extract and contextType; cancel cleanly once initial output is written
        //    so cold Roslyn extraction never races against a 1-second timer under full-solution CPU load.
        string watch1OutDir = Path.Combine(workspace.RootPath, "Generated", "Watch1");
        using CancellationTokenSource initialCts = new(TimeSpan.FromSeconds(15));
        Task<string> watchTask = tool.ExecuteAsync(
            sourceDir: "Handlers",
            outputDir: Path.Combine("Generated", "Watch1"),
            @namespace: "Generated.Watch",
            contextType: "OrderContext",
            debounceMs: 100,
            runInitialExtract: true,
            durationSeconds: 15,
            workingDirectory: workspace.RootPath,
            ct: initialCts.Token);

        System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
        while (!watchTask.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (Directory.Exists(watch1OutDir) && Directory.EnumerateFiles(watch1OutDir, "*.cs", SearchOption.AllDirectories).Any())
            {
                await Task.Delay(150);
                initialCts.Cancel();
                break;
            }

            await Task.Delay(50);
        }

        JsonElement withInitial = JsonSerializer.Deserialize<JsonElement>(await watchTask);

        Assert.True(withInitial.GetProperty("Started").GetBoolean());
        Assert.True(withInitial.GetProperty("InitialExtractSucceeded").GetBoolean());
        Assert.NotEmpty(withInitial.GetProperty("Files").EnumerateArray());

        // 2. Run with runInitialExtract: false and immediate cancellation
        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(100));
        JsonElement withoutInitial = JsonSerializer.Deserialize<JsonElement>(
            await tool.ExecuteAsync(
                sourceDir: "Handlers",
                outputDir: Path.Combine("Generated", "Watch2"),
                runInitialExtract: false,
                durationSeconds: 5,
                workingDirectory: workspace.RootPath,
                ct: cts.Token));

        Assert.True(withoutInitial.GetProperty("Started").GetBoolean());
        Assert.Equal(0, withoutInitial.GetProperty("EventCount").GetInt32());
        Assert.Empty(withoutInitial.GetProperty("Files").EnumerateArray());
    }

    [Fact]
    public async Task SecurityAuditTool_Covers_AssemblyMode_BaselineOption_And_NoProliferation()
    {
        using TestWorkspace workspace = new();
        _ = workspace.WriteFile(
            "graph.json",
            """
            {
              "applicationName": "AuditSample",
              "posture": {
                "environmentName": "Production",
                "swaggerExposedPublicly": false,
                "deepTraceHeaderAllowedInNonDevelopment": false,
                "requireTenantClaimForAuthenticatedUser": true
              },
              "endpoints": []
            }
            """);

        SecurityAuditTool auditTool = new(_jsonService, new ConsoleIsolationRunner());

        // 1. Assembly offline inspection mode with format: json and proliferate: false
        JsonElement assemblyResult = JsonSerializer.Deserialize<JsonElement>(
            await auditTool.ExecuteAsync(
                assembly: typeof(RuleGenToolCoverageTests).Assembly.Location,
                output: "assembly-audit.json",
                format: "json",
                failOnFindings: false,
                proliferate: false,
                workingDirectory: workspace.RootPath,
                ct: CancellationToken.None));

        Assert.Equal(0, assemblyResult.GetProperty("ExitCode").GetInt32());
        Assert.True(assemblyResult.GetProperty("Passed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, assemblyResult.GetProperty("ScenariosOutputPath").ValueKind);
        Assert.True(File.Exists(assemblyResult.GetProperty("OutputPath").GetString()));

        // 2. Baseline option with missing baseline file -> non-zero exit code (Passed = false)
        JsonElement missingBaselineResult = JsonSerializer.Deserialize<JsonElement>(
            await auditTool.ExecuteAsync(
                graphFile: "graph.json",
                baselineFile: "missing-baseline.json",
                output: "baseline-audit.sarif.json",
                proliferate: false,
                workingDirectory: workspace.RootPath,
                ct: CancellationToken.None));

        Assert.NotEqual(0, missingBaselineResult.GetProperty("ExitCode").GetInt32());
        Assert.False(missingBaselineResult.GetProperty("Passed").GetBoolean());
    }

    private static void WriteRuleGenProject(TestWorkspace workspace)
    {
        string ruleEngineAbstractionsPath = workspace.GetRepoRelativePath(
            Path.Combine("src", "Muonroi.RuleEngine.Abstractions", "Muonroi.RuleEngine.Abstractions.csproj"));
        _ = workspace.WriteFile(
            "Sample.csproj",
            $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="{{ruleEngineAbstractionsPath}}" />
              </ItemGroup>
            </Project>
            """);
    }
}
