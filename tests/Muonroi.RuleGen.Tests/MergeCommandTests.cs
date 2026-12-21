using System.Text.Json;

namespace Muonroi.RuleGen.Tests;

[Collection(BuildSerialCollection.Name)]
public sealed class MergeCommandTests
{
    private static CommandContext CreateContext(string workingDirectory, Dictionary<string, string> rawOptions, RuleGenConfig? config = null)
    {
        return new CommandContext
        {
            WorkingDirectory = workingDirectory,
            Config = config ?? new RuleGenConfig(),
            RawOptions = new Dictionary<string, string>(rawOptions, StringComparer.OrdinalIgnoreCase)
        };
    }

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "muonroi-rulegen-merge-tests", Guid.NewGuid().ToString("N"));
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
            Debug.WriteLine($"[MergeCommandTests] Cleanup warning for '{dir}': {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // Mode validation
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RunAsync_WhenNoModeSpecified_ShouldThrow()
    {
        string tempDir = CreateTempDir();
        try
        {
            CommandContext ctx = CreateContext(tempDir, []);
            Func<Task> act = () => MergeCommand.RunAsync(ctx);
            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*--rules-json or --rules-dir or --source-dir*");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RunAsync_WhenMultipleModesSpecified_ShouldThrow()
    {
        string tempDir = CreateTempDir();
        try
        {
            CommandContext ctx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = "a.json",
                ["rules-dir"] = "rules"
            });
            Func<Task> act = () => MergeCommand.RunAsync(ctx);
            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*Use only one of*");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RunAsync_WhenRulesJsonWithoutTarget_ShouldThrow()
    {
        string tempDir = CreateTempDir();
        try
        {
            CommandContext ctx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = "rules.json"
            });
            Func<Task> act = () => MergeCommand.RunAsync(ctx);
            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*Missing required option --target*");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RunAsync_WhenRulesJsonTargetFileMissing_ShouldThrowFileNotFound()
    {
        string tempDir = CreateTempDir();
        try
        {
            string jsonPath = Path.Combine(tempDir, "rules.json");
            await File.WriteAllTextAsync(jsonPath, """
                {
                  "workflowName": "wf",
                  "version": 1,
                  "rules": [
                    { "code": "R-001", "name": "CheckA", "order": 1, "condition": "true" }
                  ]
                }
                """);

            CommandContext ctx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath,
                ["target"] = Path.Combine(tempDir, "MissingHandler.cs"),
                ["compile-check"] = "false"
            });

            Func<Task> act = () => MergeCommand.RunAsync(ctx);
            await act.Should().ThrowAsync<FileNotFoundException>()
                .WithMessage("*Target file not found*");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // Mode 1: --rules-json
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RunAsync_RulesJson_AppendAndReplaceStrategies_ShouldHandleExistingGeneratedFile()
    {
        string tempDir = CreateTempDir();
        try
        {
            string targetPath = Path.Combine(tempDir, "OrderHandler.cs");
            await File.WriteAllTextAsync(targetPath, """
                using Muonroi.RuleEngine.Abstractions;

                namespace Sample.App;

                public class OrderHandler
                {
                    [MExtractAsRule("EXISTING-001", Order = 1)]
                    public Task<RuleResult> ExistingCheck(OrderContext ctx, FactBag facts, CancellationToken ct)
                    {
                        return Task.FromResult(RuleResult.Passed());
                    }
                }
                """);

            string jsonPath = Path.Combine(tempDir, "rules.json");
            await File.WriteAllTextAsync(jsonPath, """
                {
                  "workflowName": "order-flow",
                  "version": 1,
                  "rules": [
                    {
                      "code": "R-001",
                      "name": "FirstRule",
                      "order": 10,
                      "hookPoint": "AfterRule",
                      "dependsOn": ["EXISTING-001"],
                      "condition": "order.total > 10",
                      "action": "facts['ok'] = true"
                    },
                    {
                      "code": "R-002",
                      "name": "",
                      "order": 20,
                      "hookPoint": "UnknownHook",
                      "condition": "true"
                    }
                  ]
                }
                """);

            // First merge (creates OrderHandler.Generated.cs, infers context type OrderContext, adds partial modifier)
            CommandContext firstCtx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath,
                ["target"] = targetPath,
                ["partial-class"] = "true",
                ["compile-check"] = "false",
                ["strategy"] = "append"
            });

            int code1 = await MergeCommand.RunAsync(firstCtx);
            code1.Should().Be(0);

            string updatedTarget = await File.ReadAllTextAsync(targetPath);
            updatedTarget.Should().Contain("partial class OrderHandler");

            string generatedPath = Path.Combine(tempDir, "OrderHandler.Generated.cs");
            File.Exists(generatedPath).Should().BeTrue();
            string gen1 = await File.ReadAllTextAsync(generatedPath);
            gen1.Should().Contain("MExtractAsRule(\"R-001\", Order = 10, HookPoint = HookPoint.AfterRule, DependsOn = new[] { \"EXISTING-001\" })");
            gen1.Should().Contain("MExtractAsRule(\"R-002\", Order = 20, HookPoint = HookPoint.BeforeRule)");
            gen1.Should().Contain("facts[\"ok\"] = true;");

            // Second merge with append: R-001 already exists -> preserved; R-003 added
            string jsonPath2 = Path.Combine(tempDir, "rules2.json");
            await File.WriteAllTextAsync(jsonPath2, """
                {
                  "workflowName": "order-flow",
                  "version": 2,
                  "rules": [
                    { "code": "R-001", "name": "ModifiedFirst", "order": 10, "condition": "order.total > 999" },
                    { "code": "R-003", "name": "ThirdRule", "order": 30, "condition": "true" }
                  ]
                }
                """);

            CommandContext appendCtx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath2,
                ["target"] = targetPath,
                ["compile-check"] = "false",
                ["strategy"] = "append"
            });

            int code2 = await MergeCommand.RunAsync(appendCtx);
            code2.Should().Be(0);

            string gen2 = await File.ReadAllTextAsync(generatedPath);
            gen2.Should().Contain("FirstRule");
            gen2.Should().NotContain("ModifiedFirst");
            gen2.Should().Contain("ThirdRule");

            // Third merge with replace: R-001 replaced
            CommandContext replaceCtx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath2,
                ["target"] = targetPath,
                ["compile-check"] = "false",
                ["strategy"] = "replace"
            });

            int code3 = await MergeCommand.RunAsync(replaceCtx);
            code3.Should().Be(0);

            string gen3 = await File.ReadAllTextAsync(generatedPath);
            gen3.Should().Contain("ModifiedFirst");
            gen3.Should().Contain("999");

            // Fourth merge with unsupported strategy: rolls back existing generated file!
            CommandContext invalidStrategyCtx = CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath2,
                ["target"] = targetPath,
                ["compile-check"] = "false",
                ["strategy"] = "overwrite-magic"
            });

            int code4 = await MergeCommand.RunAsync(invalidStrategyCtx);
            code4.Should().Be(1);
            (await File.ReadAllTextAsync(generatedPath)).Should().Be(gen3);
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RunAsync_RulesJson_TargetErrorsAndRollback_ShouldReturn1AndRestore()
    {
        string tempDir = CreateTempDir();
        try
        {
            string jsonPath = Path.Combine(tempDir, "rules.json");
            await File.WriteAllTextAsync(jsonPath, """
                {
                  "workflowName": "wf",
                  "version": 1,
                  "rules": [{ "code": "R-001", "name": "RuleA", "order": 1, "condition": "true" }]
                }
                """);

            // 1. Target has no class
            string noClassPath = Path.Combine(tempDir, "NoClass.cs");
            await File.WriteAllTextAsync(noClassPath, "namespace EmptyNs;");
            int rcNoClass = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath,
                ["target"] = noClassPath,
                ["compile-check"] = "false"
            }));
            rcNoClass.Should().Be(1);

            // 2. Target has multiple classes, no --class
            string multiClassPath = Path.Combine(tempDir, "Multi.cs");
            await File.WriteAllTextAsync(multiClassPath, """
                namespace MultiNs;
                public class FirstHandler { }
                public class SecondHandler { }
                """);
            int rcMulti = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath,
                ["target"] = multiClassPath,
                ["context"] = "Ctx",
                ["compile-check"] = "false"
            }));
            rcMulti.Should().Be(1);

            // 3. Target has multiple classes, --class not found
            int rcNotFound = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath,
                ["target"] = multiClassPath,
                ["class"] = "UnknownHandler",
                ["context"] = "Ctx",
                ["compile-check"] = "false"
            }));
            rcNotFound.Should().Be(1);

            // 4. Ambiguous class name across two namespaces
            string ambigPath = Path.Combine(tempDir, "Ambig.cs");
            await File.WriteAllTextAsync(ambigPath, """
                namespace NsA { public class SharedHandler { } }
                namespace NsB { public class SharedHandler { } }
                """);
            int rcAmbig = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath,
                ["target"] = ambigPath,
                ["class"] = "SharedHandler",
                ["context"] = "Ctx",
                ["compile-check"] = "false"
            }));
            rcAmbig.Should().Be(1);

            // 5. Disambiguate using full namespace.ClassName
            int rcFullMatch = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath,
                ["target"] = ambigPath,
                ["class"] = "NsB.SharedHandler",
                ["context"] = "Ctx",
                ["compile-check"] = "false"
            }));
            rcFullMatch.Should().Be(0);
            File.Exists(Path.Combine(tempDir, "SharedHandler.Generated.cs")).Should().BeTrue();

            // 6. Cannot infer context type when no --context and no existing rule method
            string noContextPath = Path.Combine(tempDir, "NoCtx.cs");
            await File.WriteAllTextAsync(noContextPath, "public class PlainHandler { }");
            int rcNoCtx = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath,
                ["target"] = noContextPath,
                ["compile-check"] = "false"
            }));
            rcNoCtx.Should().Be(1);

            // 7. Global namespace class + existing generated file with mismatched class & non-attribute method
            string globalPath = Path.Combine(tempDir, "GlobalHandler.cs");
            await File.WriteAllTextAsync(globalPath, "public partial class GlobalHandler { }");
            string existingMismatchGen = Path.Combine(tempDir, "GlobalHandler.Generated.cs");
            await File.WriteAllTextAsync(existingMismatchGen, "public partial class OtherClass { public void Helper() {} }");
            int rcGlobal = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath,
                ["target"] = globalPath,
                ["context"] = "MyCtx",
                ["compile-check"] = "false"
            }));
            rcGlobal.Should().Be(0);
            (await File.ReadAllTextAsync(existingMismatchGen)).Should().Contain("namespace Generated.Handlers;");

            // 8. Existing generated file containing non-attributed method alongside attributed method
            await File.WriteAllTextAsync(existingMismatchGen, """
                namespace Generated.Handlers;
                public partial class GlobalHandler
                {
                    public void PlainHelper() { }
                    [MExtractAsRule("")]
                    public void BlankCode() { }
                }
                """);
            int rcSkipNonAttr = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath,
                ["target"] = globalPath,
                ["context"] = "MyCtx",
                ["compile-check"] = "false"
            }));
            rcSkipNonAttr.Should().Be(0);

            // 9. Compile-check enabled with missing explicit --compile-target -> rollback & return 1
            string cleanHandler = Path.Combine(tempDir, "CleanHandler.cs");
            string originalClean = "public class CleanHandler { }";
            await File.WriteAllTextAsync(cleanHandler, originalClean);
            int rcMissingCompileTarget = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath,
                ["target"] = cleanHandler,
                ["context"] = "MyCtx",
                ["compile-check"] = "true",
                ["compile-target"] = Path.Combine(tempDir, "DoesNotExist.csproj")
            }));
            rcMissingCompileTarget.Should().Be(1);
            (await File.ReadAllTextAsync(cleanHandler)).Should().Be(originalClean);
            File.Exists(Path.Combine(tempDir, "CleanHandler.Generated.cs")).Should().BeFalse();

            // 10. Compile-check enabled with no .sln/.csproj anywhere above tempDir -> auto-discovery fails & rolls back
            int rcNoAutoCompile = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-json"] = jsonPath,
                ["target"] = cleanHandler,
                ["context"] = "MyCtx",
                ["compile-check"] = "true"
            }));
            rcNoAutoCompile.Should().Be(1);
            File.Exists(Path.Combine(tempDir, "CleanHandler.Generated.cs")).Should().BeFalse();
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RunAsync_RulesJson_WithCompileCheckSuccessAndFailure_InProcess()
    {
        string handler = """
            using Muonroi.RuleEngine.Abstractions;

            namespace Sample.App;

            public class OrderHandler
            {
            }

            public sealed class OrderContext
            {
                public int Total { get; set; }
            }
            """;

        string validJson = """
            {
              "workflowName": "order-val",
              "version": 1,
              "rules": [
                {
                  "code": "VAL-001",
                  "name": "CheckTotal",
                  "order": 1,
                  "hookPoint": "BeforeRule",
                  "condition": "ctx.Total >= 0",
                  "action": "facts['ok'] = true"
                }
              ]
            }
            """;

        using TempProjectContext project = TempProjectContext.Create(handler, validJson);

        // Compile check success
        int okCode = await MergeCommand.RunAsync(CreateContext(project.RootPath, new Dictionary<string, string>
        {
            ["rules-json"] = project.RuntimeRulePath,
            ["target"] = project.HandlerPath,
            ["class"] = "OrderHandler",
            ["context"] = "Sample.App.OrderContext",
            ["partial-class"] = "true",
            ["compile-check"] = "true",
            ["compile-target"] = project.ProjectPath,
            ["strategy"] = "replace"
        }));
        okCode.Should().Be(0);

        // Now force compile failure and verify rollback restores previously existing generated file
        string badJsonPath = project.PathInRoot("bad-rules.json");
        await File.WriteAllTextAsync(badJsonPath, """
            {
              "workflowName": "order-val",
              "version": 2,
              "rules": [
                {
                  "code": "VAL-001",
                  "name": "CheckBroken",
                  "order": 1,
                  "condition": "ctx.DoesNotExist > 0"
                }
              ]
            }
            """);

        string generatedPath = project.PathInRoot(Path.Combine("src", "OrderHandler.Generated.cs"));
        string beforeBadContent = await File.ReadAllTextAsync(generatedPath);

        int failCode = await MergeCommand.RunAsync(CreateContext(project.RootPath, new Dictionary<string, string>
        {
            ["rules-json"] = badJsonPath,
            ["target"] = project.HandlerPath,
            ["class"] = "OrderHandler",
            ["context"] = "Sample.App.OrderContext",
            ["compile-check"] = "true",
            ["strategy"] = "replace"
        }));
        failCode.Should().Be(1);
        (await File.ReadAllTextAsync(generatedPath)).Should().Be(beforeBadContent);
    }

    // -------------------------------------------------------------------------
    // Mode 2: --rules-dir
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RunAsync_RulesDir_ErrorBranches_ShouldThrowExpectedExceptions()
    {
        string tempDir = CreateTempDir();
        try
        {
            // 1. Missing directory
            Func<Task> actMissing = () => MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-dir"] = Path.Combine(tempDir, "NoSuchDir")
            }));
            await actMissing.Should().ThrowAsync<DirectoryNotFoundException>();

            // 2. Empty directory (no *.g.cs)
            string emptyRulesDir = Path.Combine(tempDir, "EmptyRules");
            Directory.CreateDirectory(emptyRulesDir);
            Func<Task> actEmpty = () => MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-dir"] = emptyRulesDir
            }));
            await actEmpty.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*No generated rule files found*");

            // 3. Files exist but none implement IRule<T>
            string nonRuleDir = Path.Combine(tempDir, "NonRuleDir");
            Directory.CreateDirectory(nonRuleDir);
            await File.WriteAllTextAsync(Path.Combine(nonRuleDir, "NotARule.g.cs"), "public class NotARule { }");
            Func<Task> actNoIRule = () => MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-dir"] = nonRuleDir
            }));
            await actNoIRule.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*No IRule<T> generated files were detected*");

            // 4. IRule<T> class missing EvaluateAsync
            string missingEvalDir = Path.Combine(tempDir, "MissingEvalDir");
            Directory.CreateDirectory(missingEvalDir);
            await File.WriteAllTextAsync(Path.Combine(missingEvalDir, "BrokenRule.g.cs"), """
                using Muonroi.RuleEngine.Abstractions;
                namespace Sample.Rules;
                public sealed class BrokenRule : IRule<OrderContext> { }
                """);
            Func<Task> actMissingEval = () => MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-dir"] = missingEvalDir
            }));
            await actMissingEval.Should().ThrowAsync<InvalidDataException>()
                .WithMessage("*missing EvaluateAsync*");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RunAsync_RulesDir_FullFeatureMerge_ShouldMergeFieldsMethodsHelpersAndDeduplicate()
    {
        string tempDir = CreateTempDir();
        try
        {
            string rulesDir = Path.Combine(tempDir, "Orders", "Rules");
            Directory.CreateDirectory(rulesDir);

            // Rule 1: local function __source_, private readonly fields (including ___), implicit array DependsOn, expression body helper, custom using
            await File.WriteAllTextAsync(Path.Combine(rulesDir, "A_First.g.cs"), """
                using System.Linq;
                using Muonroi.RuleEngine.Abstractions;

                namespace Sample.Orders.Rules;

                public sealed class R1Rule : IRule<OrderContext>
                {
                    private readonly IOrderRepo _repo;
                    private readonly IAuditService ___;
                    private readonly IAuditService _audit;
                    private static readonly string IgnoredStatic = "x";
                    public string IgnoredPublic = "y";

                    public string Code => "R-001";
                    public int Order { get => 10; }
                    public HookPoint HookPoint => HookPoint.BeforeRule;
                    public IReadOnlyList<string> DependsOn => new[] { "DEP-0" };

                    public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
                    {
                        async Task<RuleResult> __source_CheckOrder(OrderContext ctx, int limit = 5)
                        {
                            return await Task.FromResult(RuleResult.Passed());
                        }
                        return __source_CheckOrder(ctx);
                    }

                    public Task ExecuteAsync(OrderContext ctx, CancellationToken ct = default) => Task.CompletedTask;

                    private static bool SharedHelper(int v) => v > 0;
                }
                """);

            // Rule 2: qualified IRule<T>, primary constructor dependency, ArrayCreation DependsOn, getter return block, NO __source_ local function, same method name collision
            await File.WriteAllTextAsync(Path.Combine(rulesDir, "B_Second.g.cs"), """
                using Muonroi.RuleEngine.Abstractions;

                namespace Sample.Orders.Rules;

                public sealed class CheckOrderRule(IOrderRepo _repo, IClock _clock) : Muonroi.RuleEngine.Abstractions.IRule<OrderContext>
                {
                    public string Code { get { return "R-002"; } }
                    public int Order { get { return 20; } }
                    public HookPoint HookPoint { get { return HookPoint.AfterRule; } }
                    public IReadOnlyList<string> DependsOn => new string[] { "R-001" };

                    public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct) => Task.FromResult(RuleResult.Passed());

                    private static bool SharedHelper(int v) => v > 0;
                }
                """);

            // Rule 3: duplicate code R-001 -> skipped with warning
            await File.WriteAllTextAsync(Path.Combine(rulesDir, "C_Duplicate.g.cs"), """
                using Muonroi.RuleEngine.Abstractions;

                namespace Sample.Orders.Rules;

                public sealed class DupRule : IRule<OrderContext>
                {
                    public string Code => "R-001";
                    public int Order => 10;
                    public HookPoint HookPoint => HookPoint.BeforeRule;
                    public IReadOnlyList<string> DependsOn => Array.Empty<string>();

                    public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
                    {
                        return Task.FromResult(RuleResult.Passed());
                    }
                }
                """);

            // Rule 4: expression body local function, class name NOT ending with Rule, missing Code/Order/DependsOn properties
            await File.WriteAllTextAsync(Path.Combine(rulesDir, "D_Fourth.g.cs"), """
                using Muonroi.RuleEngine.Abstractions;

                namespace Sample.Orders.Rules;

                public sealed class CustomFourth : IRule<OrderContext>
                {
                    public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
                    {
                        Task<RuleResult> __source_CheckOrder(OrderContext ctx) => Task.FromResult(RuleResult.Passed());
                        return __source_CheckOrder(ctx);
                    }
                }
                """);

            // Test default target resolution (no --target, rulesDir named "Rules" -> parent Orders/MyMerged.cs)
            int rc = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-dir"] = rulesDir,
                ["class"] = "MyMerged",
                ["compile-check"] = "false",
                ["recursive"] = "true"
            }));

            rc.Should().Be(0);

            string expectedTarget = Path.Combine(tempDir, "Orders", "MyMerged.cs");
            File.Exists(expectedTarget).Should().BeTrue();
            string content = await File.ReadAllTextAsync(expectedTarget);
            content.Should().Contain("namespace Sample.Orders;");
            content.Should().Contain("public partial class MyMerged");
            content.Should().Contain("private readonly IOrderRepo _repo;");
            content.Should().Contain("private readonly IClock _clock;");
            content.Should().Contain("pValue");
            content.Should().Contain("CheckOrder(");
            content.Should().Contain("CheckOrder2(");
            content.Should().Contain("CheckOrder3(");
            content.Should().Contain("SharedHelper");

            // Also test non-"Rules" folder name, no --class, target in subdir with special chars + leading digit -> NormalizeNamespaceSegment
            string altRulesDir = Path.Combine(tempDir, "CustomFolder");
            Directory.CreateDirectory(altRulesDir);
            File.Copy(Path.Combine(rulesDir, "A_First.g.cs"), Path.Combine(altRulesDir, "A_First.g.cs"));
            string targetSpecial = Path.Combine(altRulesDir, "123-sub", "---", "OutClass.cs");

            int rcAlt = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-dir"] = altRulesDir,
                ["target"] = targetSpecial,
                ["compile-check"] = "false",
                ["recursive"] = "false"
            }));
            rcAlt.Should().Be(0);
            string altContent = await File.ReadAllTextAsync(targetSpecial);
            altContent.Should().Contain("namespace Sample.Orders.Rules._123_sub;");

            // Also test no --target and no --class on non-"Rules" folder -> parent/MergedFromRules.cs
            int rcDefaultName = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-dir"] = altRulesDir,
                ["compile-check"] = "false"
            }));
            rcDefaultName.Should().Be(0);
            File.Exists(Path.Combine(tempDir, "MergedFromRules.cs")).Should().BeTrue();

            // Test compile-check failure rollback when target already existed vs did not exist
            string existingTarget = Path.Combine(tempDir, "ExistingRollback.cs");
            await File.WriteAllTextAsync(existingTarget, "namespace ExistingNs;\npublic class ExistingRollback {}");
            int rcRollbackExisting = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-dir"] = altRulesDir,
                ["target"] = existingTarget,
                ["compile-check"] = "true",
                ["compile-target"] = Path.Combine(tempDir, "Missing.csproj")
            }));
            rcRollbackExisting.Should().Be(1);
            (await File.ReadAllTextAsync(existingTarget)).Should().Contain("public class ExistingRollback {}");

            string brandNewTarget = Path.Combine(tempDir, "BrandNewRollback.cs");
            int rcRollbackNew = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-dir"] = altRulesDir,
                ["target"] = brandNewTarget,
                ["compile-check"] = "true",
                ["compile-target"] = Path.Combine(tempDir, "Missing.csproj")
            }));
            rcRollbackNew.Should().Be(1);
            File.Exists(brandNewTarget).Should().BeFalse();
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RunAsync_RulesDir_ConflictingContextsOrDependencies_ShouldThrow()
    {
        string tempDir = CreateTempDir();
        try
        {
            // 1. Conflicting context types without --context
            string multiCtxDir = Path.Combine(tempDir, "MultiCtx");
            Directory.CreateDirectory(multiCtxDir);
            await File.WriteAllTextAsync(Path.Combine(multiCtxDir, "R1.g.cs"), """
                using Muonroi.RuleEngine.Abstractions;
                namespace Ns;
                public sealed class R1Rule : IRule<CtxA>
                {
                    public string Code => "R1";
                    public Task<RuleResult> EvaluateAsync(CtxA ctx, FactBag f, CancellationToken ct) => Task.FromResult(RuleResult.Passed());
                }
                """);
            await File.WriteAllTextAsync(Path.Combine(multiCtxDir, "R2.g.cs"), """
                using Muonroi.RuleEngine.Abstractions;
                namespace Ns;
                public sealed class R2Rule : IRule<CtxB>
                {
                    public string Code => "R2";
                    public Task<RuleResult> EvaluateAsync(CtxB ctx, FactBag f, CancellationToken ct) => Task.FromResult(RuleResult.Passed());
                }
                """);

            Func<Task> actMultiCtx = () => MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-dir"] = multiCtxDir,
                ["compile-check"] = "false"
            }));
            await actMultiCtx.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*Multiple context types detected*");

            // With --context override -> succeeds
            int rcOverride = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-dir"] = multiCtxDir,
                ["context"] = "CtxA",
                ["namespace"] = "Override.Ns",
                ["compile-check"] = "false"
            }));
            rcOverride.Should().Be(0);

            // 2. Conflicting dependency field types across two files
            string conflictDepDir = Path.Combine(tempDir, "ConflictDep");
            Directory.CreateDirectory(conflictDepDir);
            await File.WriteAllTextAsync(Path.Combine(conflictDepDir, "D1.g.cs"), """
                using Muonroi.RuleEngine.Abstractions;
                namespace Ns;
                public sealed class D1Rule : IRule<CtxA>
                {
                    private readonly IServiceA _svc;
                    public string Code => "D1";
                    public Task<RuleResult> EvaluateAsync(CtxA ctx, FactBag f, CancellationToken ct) => Task.FromResult(RuleResult.Passed());
                }
                """);
            await File.WriteAllTextAsync(Path.Combine(conflictDepDir, "D2.g.cs"), """
                using Muonroi.RuleEngine.Abstractions;
                namespace Ns;
                public sealed class D2Rule : IRule<CtxA>
                {
                    private readonly IServiceB _svc;
                    public string Code => "D2";
                    public Task<RuleResult> EvaluateAsync(CtxA ctx, FactBag f, CancellationToken ct) => Task.FromResult(RuleResult.Passed());
                }
                """);

            Func<Task> actConflictDep = () => MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-dir"] = conflictDepDir,
                ["compile-check"] = "false"
            }));
            await actConflictDep.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*conflicting types*");

            // 3. Conflicting primary constructor dependency with field inside same class
            string conflictPrimaryDir = Path.Combine(tempDir, "ConflictPrimary");
            Directory.CreateDirectory(conflictPrimaryDir);
            await File.WriteAllTextAsync(Path.Combine(conflictPrimaryDir, "P1.g.cs"), """
                using Muonroi.RuleEngine.Abstractions;
                namespace Ns;
                public sealed class P1Rule(IServiceB _svc) : IRule<CtxA>
                {
                    private readonly IServiceA _svc;
                    public string Code => "P1";
                    public Task<RuleResult> EvaluateAsync(CtxA ctx, FactBag f, CancellationToken ct) => Task.FromResult(RuleResult.Passed());
                }
                """);

            Func<Task> actConflictPrimary = () => MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["rules-dir"] = conflictPrimaryDir,
                ["compile-check"] = "false"
            }));
            await actConflictPrimary.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*Primary constructor dependency*conflicting types*");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // Mode 3: --source-dir
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RunAsync_SourceDir_FullFeatureAndErrorBranches()
    {
        string tempDir = CreateTempDir();
        try
        {
            // 1. Nonexistent source-dir
            Func<Task> actMissing = () => MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source-dir"] = Path.Combine(tempDir, "MissingSrc")
            }));
            await actMissing.Should().ThrowAsync<DirectoryNotFoundException>();

            // 2. Source dir with no [MExtractAsRule] methods
            string noAttrDir = Path.Combine(tempDir, "NoAttr");
            Directory.CreateDirectory(noAttrDir);
            await File.WriteAllTextAsync(Path.Combine(noAttrDir, "Plain.cs"), "namespace PlainNs; public class Plain { public void Foo() {} }");
            Func<Task> actNoAttr = () => MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source-dir"] = noAttrDir,
                ["compile-check"] = "false"
            }));
            await actNoAttr.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*No methods marked with [MExtractAsRule] were found*");

            // 3. Valid multi-file attributed sources with dependencies, helpers (block & expr), duplicate code, colliding method names
            string srcDir = Path.Combine(tempDir, "Handlers");
            Directory.CreateDirectory(srcDir);

            await File.WriteAllTextAsync(Path.Combine(srcDir, "HandlerA.cs"), """
                using System.Linq;
                using Muonroi.RuleEngine.Abstractions;

                namespace MyApp.Handlers;

                public class HandlerA
                {
                    private readonly IRepo _repo;

                    [MExtractAsRule("SRC-001", Order = 1, HookPoint = HookPoint.BeforeRule, DependsOn = new[] { "PRE-1" })]
                    public async Task<RuleResult> Validate(OrderCtx ctx, FactBag facts, CancellationToken ct = default)
                    {
                        var ok = HelperBlock(ctx) && HelperExpr(ctx) && _repo is not null;
                        return await Task.FromResult(ok ? RuleResult.Passed() : RuleResult.Failure("fail"));
                    }

                    private static bool HelperBlock(OrderCtx ctx)
                    {
                        return ctx is not null;
                    }

                    private bool HelperExpr(OrderCtx ctx) => ctx is not null;
                }
                """);

            await File.WriteAllTextAsync(Path.Combine(srcDir, "HandlerB.cs"), """
                using Muonroi.RuleEngine.Abstractions;

                namespace MyApp.Handlers;

                public class HandlerB
                {
                    private readonly IRepo _repo;
                    private readonly IRepo _repo2;

                    [MExtractAsRule("SRC-002", Order = 2)]
                    public Task<RuleResult> Validate(OrderCtx ctx) => Task.FromResult(_repo is not null && _repo2 is not null ? RuleResult.Passed() : RuleResult.Failure("x"));

                    [MExtractAsRule("SRC-001", Order = 1)]
                    public Task<RuleResult> ZDuplicateCodeRule(OrderCtx ctx) => Task.FromResult(RuleResult.Passed());
                }
                """);

            // Default target (no --target, no --class -> Handlers/MergedFromAttributes.cs)
            int rcDefault = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source-dir"] = srcDir,
                ["compile-check"] = "false"
            }));
            rcDefault.Should().Be(0);

            string defaultTarget = Path.Combine(srcDir, "MergedFromAttributes.cs");
            File.Exists(defaultTarget).Should().BeTrue();
            string mergedText = await File.ReadAllTextAsync(defaultTarget);
            mergedText.Should().Contain("namespace MyApp.Handlers;");
            mergedText.Should().Contain("public partial class MergedFromAttributes");
            mergedText.Should().Contain("Validate(");
            mergedText.Should().Contain("Validate2(");
            mergedText.Should().Contain("HelperBlock");
            mergedText.Should().Contain("HelperExpr");

            // Explicit --class and --namespace, plus compile-check rollback on both existing and brand-new targets
            string existingTarget = Path.Combine(tempDir, "ExistingSrcMerged.cs");
            await File.WriteAllTextAsync(existingTarget, "namespace KeepMe;\npublic class ExistingSrcMerged {}");
            int rcRollbackExisting = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source-dir"] = srcDir,
                ["target"] = existingTarget,
                ["class"] = "CustomMerged",
                ["namespace"] = "Custom.Ns",
                ["compile-check"] = "true",
                ["compile-target"] = Path.Combine(tempDir, "Missing.csproj")
            }));
            rcRollbackExisting.Should().Be(1);
            (await File.ReadAllTextAsync(existingTarget)).Should().Contain("namespace KeepMe;");

            string newFailTarget = Path.Combine(tempDir, "NewSrcRollback.cs");
            int rcRollbackNew = await MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source-dir"] = srcDir,
                ["target"] = newFailTarget,
                ["compile-check"] = "true",
                ["compile-target"] = Path.Combine(tempDir, "Missing.csproj")
            }));
            rcRollbackNew.Should().Be(1);
            File.Exists(newFailTarget).Should().BeFalse();

            // 4. Conflicting context types across attributed sources
            string multiCtxSrc = Path.Combine(tempDir, "MultiCtxSrc");
            Directory.CreateDirectory(multiCtxSrc);
            await File.WriteAllTextAsync(Path.Combine(multiCtxSrc, "A.cs"), """
                using Muonroi.RuleEngine.Abstractions;
                namespace Ns;
                public class A
                {
                    [MExtractAsRule("A1")]
                    public Task<RuleResult> CheckA(CtxA ctx) => Task.FromResult(RuleResult.Passed());
                }
                """);
            await File.WriteAllTextAsync(Path.Combine(multiCtxSrc, "B.cs"), """
                using Muonroi.RuleEngine.Abstractions;
                namespace Ns;
                public class B
                {
                    [MExtractAsRule("B1")]
                    public Task<RuleResult> CheckB(CtxB ctx) => Task.FromResult(RuleResult.Passed());
                }
                """);

            Func<Task> actMultiCtx = () => MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source-dir"] = multiCtxSrc,
                ["compile-check"] = "false"
            }));
            await actMultiCtx.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*Multiple context types detected in attribute sources*");

            // 5. Conflicting dependency types across attributed sources
            string conflictDepSrc = Path.Combine(tempDir, "ConflictDepSrc");
            Directory.CreateDirectory(conflictDepSrc);
            await File.WriteAllTextAsync(Path.Combine(conflictDepSrc, "C1.cs"), """
                using Muonroi.RuleEngine.Abstractions;
                namespace Ns;
                public class C1
                {
                    private readonly ISvcOne _svc;
                    [MExtractAsRule("C1")]
                    public Task<RuleResult> Check1(CtxA ctx) => Task.FromResult(_svc is not null ? RuleResult.Passed() : RuleResult.Failure(""));
                }
                """);
            await File.WriteAllTextAsync(Path.Combine(conflictDepSrc, "C2.cs"), """
                using Muonroi.RuleEngine.Abstractions;
                namespace Ns;
                public class C2
                {
                    private readonly ISvcTwo _svc;
                    [MExtractAsRule("C2")]
                    public Task<RuleResult> Check2(CtxA ctx) => Task.FromResult(_svc is not null ? RuleResult.Passed() : RuleResult.Failure(""));
                }
                """);

            Func<Task> actConflictDep = () => MergeCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["source-dir"] = conflictDepSrc,
                ["compile-check"] = "false"
            }));
            await actConflictDep.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*Dependency field '_svc' has conflicting types*");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }
}
