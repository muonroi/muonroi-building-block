namespace Muonroi.RuleGen.Tests;

[Collection(BuildSerialCollection.Name)]
public sealed class RuleGenServicesGapTests
{
    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "muonroi-rulegen-services-gap", Guid.NewGuid().ToString("N"));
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
            Debug.WriteLine($"[RuleGenServicesGapTests] Cleanup warning for '{dir}': {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // RuleClassWriter gap coverage
    // -------------------------------------------------------------------------

    [Fact]
    public void RuleClassWriter_CoversAllReturnTypesHelpersDepsDocsAndFactBagAware()
    {
        ExtractedRuleDefinition MakeDef(
            string code,
            string returnType,
            bool isAsync,
            bool useFactBagAware,
            string? doc = null,
            string? body = "{ return default!; }",
            string? exprBody = null,
            IReadOnlyList<ServiceDependency>? deps = null,
            IReadOnlyList<HelperMethodDefinition>? helpers = null,
            IReadOnlyList<ParameterModel>? parameters = null,
            IReadOnlyList<string>? usings = null,
            IReadOnlyList<string>? customAttrs = null)
        {
            return new ExtractedRuleDefinition(
                Code: code,
                MethodName: "CheckMethod",
                ClassName: "SampleClass",
                SourceNamespace: "Sample.Src",
                OutputNamespace: "Sample.Out",
                ContextType: "OrderContext",
                ReturnType: returnType,
                Order: 1,
                HookPoint: "BeforeRule",
                DependsOn: ["PRE-1"],
                Usings: usings ?? ["System.Linq", "using Muonroi.RuleEngine.Abstractions;", "   "],
                CustomAttributes: customAttrs ?? ["[Obsolete(\"old\")]"],
                Parameters: parameters ??
                [
                    new ParameterModel("ctx", "OrderContext", false, null),
                    new ParameterModel("facts", "Muonroi.RuleEngine.Abstractions.FactBag", false, null),
                    new ParameterModel("ct", "System.Threading.CancellationToken", false, null),
                    new ParameterModel("opt", "int", true, "42"),
                    new ParameterModel("extra", "string", false, null)
                ],
                Dependencies: deps ?? [],
                HelperMethods: helpers ?? [],
                DocumentationComment: doc,
                MethodBody: body,
                ExpressionBody: exprBody,
                IsAsync: isAsync,
                SourceFile: "Order.cs",
                SourceLine: 10,
                UseFactBagAware: useFactBagAware);
        }

        // 1. Custom XML doc comments (with ///, <summary>, plain text, blank line), dependencies with same field/param collision, helpers (block, expr, empty), Task<string>
        string renderedAsyncGeneric = RuleClassWriter.Render(
            MakeDef(
                code: "123-CODE",
                returnType: "Task<string>",
                isAsync: true,
                useFactBagAware: true,
                doc: "/// <summary>\n<remarks>xml line</remarks>\nplain text\n\n/// </summary>",
                body: "{ facts.Set(\"k\", facts.Get<int>(\"a\")); return Task.FromResult(\"ok\"); }",
                deps:
                [
                    new ServiceDependency("ISvc", "_svc", ""),
                    new ServiceDependency("ISvc", "svc", "svc"),
                    new ServiceDependency("ISvc", "___", "___"),
                    new ServiceDependency("ISvc", "_a", "")
                ],
                helpers:
                [
                    new HelperMethodDefinition("H1", "int", [new ParameterModel("x", "int", true, "1")], "{ facts.Set(\"h\", x); return x; }", null, false, true),
                    new HelperMethodDefinition("H2", "int", [new ParameterModel("x", "int", false, null)], null, "facts.Get<int>(\"x\")", false, false),
                    new HelperMethodDefinition("H3", "Task<int>", [], null, null, true, false)
                ]),
            tenantId: "t1",
            author: "dev@example.com",
            gitCommit: "abc1234");

        renderedAsyncGeneric.Should().Contain("R_123_CODERule");
        renderedAsyncGeneric.Should().Contain("WriteFact(\"123-CODE:result\", __value);");
        renderedAsyncGeneric.Should().Contain("pSvc");
        renderedAsyncGeneric.Should().Contain("pValue");
        renderedAsyncGeneric.Should().Contain("ReadFact<int>(\"a\")");
        renderedAsyncGeneric.Should().Contain("// Tenant: t1");
        renderedAsyncGeneric.Should().Contain("// Author: dev@example.com");
        renderedAsyncGeneric.Should().Contain("// Commit: abc1234");

        // 2. Non-FactBagAware Task<int> and sync int return types + expression body + empty body
        string taskInt = RuleClassWriter.Render(MakeDef("T-INT", "Task<int>", false, false, body: null, exprBody: "Task.FromResult(5)"), null, null, null);
        taskInt.Should().Contain("facts[\"T-INT:result\"] = __value;");

        string syncInt = RuleClassWriter.Render(MakeDef("S-INT", "int", false, false, body: null, exprBody: null), null, null, null);
        syncInt.Should().Contain("facts[\"S-INT:result\"] = __value;");
        syncInt.Should().Contain("return default!;");

        string syncIntFactBag = RuleClassWriter.Render(MakeDef("S-FB", "int", false, true, body: null, exprBody: "facts.Get<int>(\"x\")"), null, null, null);
        syncIntFactBag.Should().Contain("WriteFact(\"S-FB:result\", __value);");

        // 3. RuleResult, Task<bool>, bool, Task, void return types
        RuleClassWriter.Render(MakeDef("R-SYNC", "RuleResult", false, false), null, null, null)
            .Should().Contain("return Task.FromResult(__result);");
        RuleClassWriter.Render(MakeDef("B-ASYNC", "Task<bool>", true, false), null, null, null)
            .Should().Contain("Condition not met.");
        RuleClassWriter.Render(MakeDef("B-SYNC", "bool", false, false), null, null, null)
            .Should().Contain("Task.FromResult(__ok ? RuleResult.Passed()");
        RuleClassWriter.Render(MakeDef("T-VOID", "Task", true, false), null, null, null)
            .Should().Contain("await __source_CheckMethod(");
        RuleClassWriter.Render(MakeDef("V-SYNC", "void", false, false), null, null, null)
            .Should().Contain("return Task.FromResult(RuleResult.Passed());");

        // 4. ToIdentifier empty/whitespace
        RuleClassWriter.ToIdentifier("").Should().Be("GeneratedRule");
        RuleClassWriter.ToIdentifier("   ").Should().Be("GeneratedRule");
        RuleClassWriter.ToIdentifier("9abc").Should().Be("R_9abc");
    }

    // -------------------------------------------------------------------------
    // SourceDiscoveryService gap coverage
    // -------------------------------------------------------------------------

    [Fact]
    public void SourceDiscoveryService_CoversProjectCompileIncludesGlobDirectoryAndErrors()
    {
        string tempDir = CreateTempDir();
        try
        {
            string sub = Path.Combine(tempDir, "Src");
            Directory.CreateDirectory(sub);
            string aFile = Path.Combine(sub, "A.cs");
            string bFile = Path.Combine(sub, "B.cs");
            string ignoredGen = Path.Combine(sub, "B.g.cs");
            string excludedFile = Path.Combine(sub, "SkipMe.cs");
            File.WriteAllText(aFile, "class A {}");
            File.WriteAllText(bFile, "class B {}");
            File.WriteAllText(ignoredGen, "class BG {}");
            File.WriteAllText(excludedFile, "class S {}");

            // 1. Project with explicit <Compile Include="..." /> (single file + glob pattern + excludes)
            string csprojExplicit = Path.Combine(tempDir, "Explicit.csproj");
            File.WriteAllText(csprojExplicit, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup>
                    <Compile Include="Src/A.cs" />
                    <Compile Include="Src/*.cs" />
                  </ItemGroup>
                </Project>
                """);

            IReadOnlyList<string> explicitFound = SourceDiscoveryService.Discover(
                tempDir,
                source: null,
                sourceDir: null,
                projectPath: csprojExplicit,
                includePattern: "**/*.cs",
                excludes: ["**/SkipMe.cs"]);
            explicitFound.Should().Contain(aFile);
            explicitFound.Should().Contain(bFile);
            explicitFound.Should().NotContain(ignoredGen);
            explicitFound.Should().NotContain(excludedFile);

            // 2. Project without <Compile Include> (SDK-style default discovery)
            string csprojSdk = Path.Combine(tempDir, "Sdk.csproj");
            File.WriteAllText(csprojSdk, "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
            IReadOnlyList<string> sdkFound = SourceDiscoveryService.Discover(
                tempDir,
                source: null,
                sourceDir: null,
                projectPath: csprojSdk,
                includePattern: "**/*.cs",
                excludes: ["**/SkipMe.cs"]);
            sdkFound.Should().Contain(aFile);

            // 3. Error branches: missing project, missing sourceDir, missing source, no files discovered
            Action actMissingProj = () => SourceDiscoveryService.Discover(tempDir, null, null, "nope.csproj", "**/*.cs", []);
            actMissingProj.Should().Throw<FileNotFoundException>();

            Action actMissingDir = () => SourceDiscoveryService.Discover(tempDir, null, "NoSuchDir", null, "**/*.cs", []);
            actMissingDir.Should().Throw<DirectoryNotFoundException>();

            Action actMissingSource = () => SourceDiscoveryService.Discover(tempDir, "NoSuchFile.cs", null, null, "**/*.cs", []);
            actMissingSource.Should().Throw<FileNotFoundException>();

            string emptyDir = Path.Combine(tempDir, "Empty");
            Directory.CreateDirectory(emptyDir);
            Action actEmpty = () => SourceDiscoveryService.Discover(tempDir, emptyDir, null, null, "**/*.cs", []);
            actEmpty.Should().Throw<InvalidOperationException>();
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // RuntimeRuleJsonService gap coverage
    // -------------------------------------------------------------------------

    [Fact]
    public void RuntimeRuleJsonService_CoversLegacyStringsPascalCaseActionsNumbersAndErrors()
    {
        string tempDir = CreateTempDir();
        try
        {
            // 1. Missing file
            Action actMissing = () => RuntimeRuleJsonService.Load(Path.Combine(tempDir, "missing.json"), null, null);
            actMissing.Should().Throw<FileNotFoundException>();

            // 2. Invalid root JSON (number)
            string numJson = Path.Combine(tempDir, "num.json");
            File.WriteAllText(numJson, "123");
            Action actNum = () => RuntimeRuleJsonService.Load(numJson, null, null);
            actNum.Should().Throw<Exception>();

            // 3. Object without rules array -> 0 rules -> throws
            string noRulesJson = Path.Combine(tempDir, "norules.json");
            File.WriteAllText(noRulesJson, """{ "WorkflowName": "wf" }""");
            Action actNoRules = () => RuntimeRuleJsonService.Load(noRulesJson, null, null);
            actNoRules.Should().Throw<Exception>();

            // 4. Root array with legacy strings, non-object items, missing code, PascalCase props, numeric string, string int order, Actions.OnSuccess/onSuccess
            string richArrJson = Path.Combine(tempDir, "rich-arr.json");
            File.WriteAllText(richArrJson, """
                [
                  "LEGACY-STR-1",
                  "   ",
                  42,
                  { "Name": "NoCodeSkipped" },
                  {
                    "RuleName": "PASCAL-1",
                    "Order": "15",
                    "HookPoint": "AfterRule",
                    "Type": "Business",
                    "DependsOn": ["DEP-A", 123, ""],
                    "Expression": "ctx.Total > 5",
                    "Actions": { "OnSuccess": "facts['k'] = 1" },
                    "Source": 99
                  },
                  {
                    "Code": "PASCAL-2",
                    "Name": "Named2",
                    "Order": "not-an-int",
                    "Actions": { "onSuccess": "facts['k2'] = 2" }
                  }
                ]
                """);

            RuntimeRuleSet set1 = RuntimeRuleJsonService.Load(richArrJson, "default-wf", null);
            set1.WorkflowName.Should().Be("default-wf");
            set1.Rules.Should().HaveCount(3);
            set1.Rules[0].Code.Should().Be("LEGACY-STR-1");
            set1.Rules[1].Code.Should().Be("PASCAL-1");
            set1.Rules[1].Order.Should().Be(15);
            set1.Rules[1].Action.Should().Be("facts['k'] = 1");
            set1.Rules[1].Source.Should().Be("99");
            set1.Rules[2].Code.Should().Be("PASCAL-2");
            set1.Rules[2].Order.Should().Be(0);
            set1.Rules[2].Action.Should().Be("facts['k2'] = 2");

            // 5. PascalCase object wrapper with TenantId & Version as string
            string pascalObjJson = Path.Combine(tempDir, "pascal-obj.json");
            File.WriteAllText(pascalObjJson, """
                {
                  "WorkflowName": "PascalWf",
                  "Version": "7",
                  "TenantId": "tenant-x",
                  "Rules": [{ "code": "R1" }]
                }
                """);
            RuntimeRuleSet set2 = RuntimeRuleJsonService.Load(pascalObjJson, null, null);
            set2.WorkflowName.Should().Be("PascalWf");
            set2.Version.Should().Be(7);
            set2.TenantId.Should().Be("tenant-x");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // RuleTypeDiscoveryService gap coverage
    // -------------------------------------------------------------------------

    [Fact]
    public void RuleTypeDiscoveryService_CoversQualifiedAliasGenericNestedAndErrors()
    {
        string tempDir = CreateTempDir();
        try
        {
            // Missing directory -> throws
            Action actMissing = () => RuleTypeDiscoveryService.Discover(Path.Combine(tempDir, "NoDir"));
            actMissing.Should().Throw<DirectoryNotFoundException>();

            // Multiple syntax forms of IRule<T>: direct, qualified, global:: alias, nested generic IRule<List<Order>>, global namespace class, non-IRule base class, class without base list
            File.WriteAllText(Path.Combine(tempDir, "Rules.cs"), """
                public class NoBaseList { }
                public class OtherBase : IDisposable { public void Dispose() {} }
                public class GlobalDirectRule : IRule<OrderCtx> { }
                public class GlobalAliasRule : global::IRule<AliasCtx> { }

                namespace Demo.Rules
                {
                    public class QualifiedRule : Muonroi.RuleEngine.Abstractions.IRule<QualCtx> { }
                    public class GenericArgRule : CustomWrapper<IRule<Dictionary<string, List<int>>>> { }
                }
                """);

            IReadOnlyList<DiscoveredRuleType> discovered = RuleTypeDiscoveryService.Discover(tempDir);
            discovered.Should().Contain(r => r.ClassName == "GlobalDirectRule" && r.ContextType == "OrderCtx");
            discovered.Should().Contain(r => r.ClassName == "GlobalAliasRule" && r.ContextType == "AliasCtx");
            discovered.Should().Contain(r => r.ClassName == "Demo.Rules.QualifiedRule" && r.ContextType == "QualCtx");
            discovered.Should().Contain(r => r.ClassName == "Demo.Rules.GenericArgRule" && r.ContextType == "Dictionary<string, List<int>>");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // RoslynRuleExtractor gap coverage
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RoslynRuleExtractor_CoversParallelPrimaryCtorCollectionExprNameofHelpersAndAttributes()
    {
        string tempDir = CreateTempDir();
        try
        {
            // Empty files list -> returns empty
            IReadOnlyList<ExtractedRuleDefinition> empty = await RoslynRuleExtractor.ExtractAsync([], "OutNs", null, false, CancellationToken.None);
            empty.Should().BeEmpty();

            string f1 = Path.Combine(tempDir, "PrimaryCtorRule.cs");
            await File.WriteAllTextAsync(f1, """
                using System.Threading;
                using System.Threading.Tasks;
                using Muonroi.RuleEngine.Abstractions;

                namespace Demo.Extract;

                public class PrimaryRuleHost(IOrderRepo _repo)
                {
                    private const string RuleCodeConst = "CONST-001";

                    [MExtractAsRule(RuleCodeConst, Order = 5, HookPoint = HookPoint.AfterRule, DependsOn = ["DEP-A", nameof(SecondaryRule)], UseFactBagAware = true)]
                    [System.Obsolete("legacy")]
                    public async Task<RuleResult> CheckPrimary(FactBag facts, CancellationToken ct = default)
                    {
                        return await HelperLevel1(ct);
                    }

                    [ExtractAsRuleAttribute("ARR-002", DependsOn = new string[] { "CONST-001" })]
                    public Task<RuleResult> SecondaryRule(OrderCtx ctx) => Task.FromResult(RuleResult.Passed());

                    [MExtractAsRule("SINGLE-DEP", DependsOn = "CONST-001")]
                    public Task<RuleResult> SingleDepRule(OrderCtx ctx) => Task.FromResult(RuleResult.Passed());

                    [MExtractAsRule]
                    public Task<RuleResult> NoArgSkipped(OrderCtx ctx) => Task.FromResult(RuleResult.Passed());

                    private Task<RuleResult> HelperLevel1(CancellationToken ct) => this.HelperLevel2(ct);

                    private static Task<RuleResult> HelperLevel2(CancellationToken ct)
                    {
                        _ = _repo;
                        return Task.FromResult(RuleResult.Passed());
                    }
                }
                """);

            IReadOnlyList<ExtractedRuleDefinition> parallelResults = await RoslynRuleExtractor.ExtractAsync(
                [f1],
                "Demo.Out",
                contextOverride: null,
                useParallel: true,
                CancellationToken.None);

            parallelResults.Should().HaveCount(3);
            ExtractedRuleDefinition primary = parallelResults.Single(r => r.Code == "CONST-001");
            primary.ContextType.Should().Be("object");
            primary.UseFactBagAware.Should().BeTrue();
            primary.DependsOn.Should().BeEquivalentTo(["DEP-A", "SecondaryRule"]);
            primary.HelperMethods.Select(h => h.MethodName).Should().BeEquivalentTo(["HelperLevel1", "HelperLevel2"]);
            primary.Dependencies.Should().Contain(d => d.FieldName == "_repo");
            primary.CustomAttributes.Should().Contain(a => a.Contains("Obsolete"));

            parallelResults.Single(r => r.Code == "ARR-002").DependsOn.Should().Contain("CONST-001");
            parallelResults.Single(r => r.Code == "SINGLE-DEP").DependsOn.Should().Contain("CONST-001");
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // DispatcherWriter, FeelCSharpTranslator, CSharpRulePatternService, AuditMetadataService, RegisterCommand gaps
    // -------------------------------------------------------------------------

    [Fact]
    public void SmallServices_CoverRemainingEdgeBranches()
    {
        // DispatcherWriter: blank suffix, duplicate stems, global::, nullable?, generic<T>, nested+Type, version-aware vs code-first
        IReadOnlyList<DiscoveredDispatcherContext> ctxs = DispatcherWriter.BuildContexts(
        [
            new DiscoveredRuleType("R1", "global::My.Ns.OrderContext?"),
            new DiscoveredRuleType("R2", "Other.Ns.Outer+OrderContext<int>"),
            new DiscoveredRuleType("R3", "PlainDto")
        ], dispatcherSuffix: "   ", workflowName: "my-wf");

        ctxs.Should().HaveCount(3);
        ctxs.Select(c => c.ClassName).Should().Contain("OrderRuleEngineDispatcher");
        ctxs.Select(c => c.ClassName).Should().Contain("Order2RuleEngineDispatcher");
        ctxs.Select(c => c.ClassName).Should().Contain("PlainDtoRuleEngineDispatcher");

        string versionAware = DispatcherWriter.Render("My.Disp", ctxs[0]);
        versionAware.Should().Contain("using Muonroi.RuleEngine.Runtime.Rules;");
        versionAware.Should().Contain("MWorkflowName = \"my-wf\"");

        // FeelCSharpTranslator: single-char segments, already ctx.-prefixed, null/empty, unsupported action
        FeelCSharpTranslator.FeelToCSharpCondition(null).Should().Be("true");
        FeelCSharpTranslator.FeelToCSharpCondition("ctx.A.B = 1 and a.b = 'x' or not c.d").Should().Contain("ctx.A.B == 1");
        FeelCSharpTranslator.ActionToCSharp(null).Should().BeEmpty();
        FeelCSharpTranslator.ActionToCSharp("doSomething()").Should().StartWith("// Unsupported action expression:");
        FeelCSharpTranslator.CSharpToFeel(null).Should().Be("true");
        FeelCSharpTranslator.CSharpToFeel("ctx.A.B == 1 && ctx.C == 2 || ctx.D == 3").Should().Contain("a.b = 1 and c = 2 or d = 3");

        // CSharpRulePatternService: null body, unparseable body, no if stmt with facts assignment, if without failure + for/foreach/this._svc, non-facts element access
        CSharpRulePatternService.ExtractConditionAndAction(null).Should().Be(("true", string.Empty, true));
        CSharpRulePatternService.ExtractConditionAndAction("{ facts[\"a\"] = 1; arr[0] = 2; x = 3; }").ActionFeel.Should().Contain("facts['a'] = 1");
        var customRes = CSharpRulePatternService.ExtractConditionAndAction("{ if (ctx.Ok) { for (int i = 0; i < 1; i++) { _svc.Run(); } } }");
        customRes.IsCustom.Should().BeTrue();
        customRes.ConditionFeel.Should().Be("ok");

        // AuditMetadataService: GIT_AUTHOR_EMAIL unset vs set, ResolveGitCommit in non-git temp dir
        string? prevEmail = Environment.GetEnvironmentVariable("GIT_AUTHOR_EMAIL");
        string tempDir = CreateTempDir();
        try
        {
            Environment.SetEnvironmentVariable("GIT_AUTHOR_EMAIL", "ci-test@example.com");
            AuditMetadataService.ResolveAuthor().Should().Be("ci-test@example.com");

            Environment.SetEnvironmentVariable("GIT_AUTHOR_EMAIL", null);
            AuditMetadataService.ResolveAuthor().Should().NotBeNullOrWhiteSpace();

            // Non-git directory -> ResolveGitCommit returns null (exit code != 0)
            AuditMetadataService.ResolveGitCommit(tempDir).Should().BeNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_AUTHOR_EMAIL", prevEmail);
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RegisterCommand_CoversMissingOutputSkipExistingAndOverwriteDispatchers()
    {
        string tempDir = CreateTempDir();
        try
        {
            // Missing --output
            CommandContext missingOutCtx = new()
            {
                WorkingDirectory = tempDir,
                Config = new RuleGenConfig(),
                RawOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["rules"] = tempDir }
            };
            Func<Task> actMissingOut = () => RegisterCommand.RunAsync(missingOutCtx);
            await actMissingOut.Should().ThrowAsync<Exception>();

            // Valid rules dir -> first run creates dispatcher, second run skips existing, third run with generate-dispatchers=false
            string rulesDir = Path.Combine(tempDir, "Rules");
            Directory.CreateDirectory(rulesDir);
            await File.WriteAllTextAsync(Path.Combine(rulesDir, "R1.g.cs"), """
                namespace My.Rules;
                public sealed class R1Rule : IRule<OrderContext> { }
                """);

            string outFile = Path.Combine(tempDir, "Reg", "MGeneratedRuleRegistrationExtensions.g.cs");

            CommandContext run1 = new()
            {
                WorkingDirectory = tempDir,
                Config = new RuleGenConfig(),
                RawOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["rules"] = rulesDir,
                    ["output"] = outFile,
                    ["generate-dispatchers"] = "true",
                    ["dispatcher-overwrite"] = "false"
                }
            };
            (await RegisterCommand.RunAsync(run1)).Should().Be(0);

            // Second run hits skippedDispatcherCount++
            (await RegisterCommand.RunAsync(run1)).Should().Be(0);

            // Third run with generate-dispatchers=false and register-dispatchers=false
            CommandContext run3 = new()
            {
                WorkingDirectory = tempDir,
                Config = new RuleGenConfig(),
                RawOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["rules"] = rulesDir,
                    ["output"] = outFile,
                    ["generate-dispatchers"] = "false",
                    ["register-dispatchers"] = "false"
                }
            };
            (await RegisterCommand.RunAsync(run3)).Should().Be(0);
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }
}
