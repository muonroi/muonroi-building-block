using System.Collections.ObjectModel;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Enums;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Governance.License;
using Muonroi.RuleEngine.Abstractions;
using Muonroi.RuleEngine.Runtime.Rules;
using Muonroi.RuleEngine.Runtime.Web.Services;
using RulesEngine.Actions;
using RulesEngine.Models;

namespace Muonroi.RuleEngine.Runtime.Web.Tests;

public sealed class DryRunSampleContext
{
    public int Amount { get; set; }
    public string Code { get; set; } = string.Empty;
}

public sealed class DryRunPassingRule : IRule<DryRunSampleContext>
{
    public string Code => "DRYRUN_PASS_RULE";
    public string Name => Code;
    public int Order => 1;

    public Task<RuleResult> EvaluateAsync(DryRunSampleContext ctx, FactBag facts, CancellationToken ct)
    {
        facts["approved"] = ctx.Amount > 0;
        facts[$"__trace.node.{Code}.input"] = new Dictionary<string, object?> { ["amount"] = ctx.Amount };
        facts[$"__trace.node.{Code}.output"] = new Dictionary<string, object?> { ["approved"] = true };
        return Task.FromResult(RuleResult.Passed());
    }
}

public sealed class DryRunFailingRule : IRule<DryRunSampleContext>
{
    public string Code => "DRYRUN_FAIL_RULE";
    public string Name => Code;
    public int Order => 2;

    public Task<RuleResult> EvaluateAsync(DryRunSampleContext ctx, FactBag facts, CancellationToken ct)
    {
        return Task.FromResult(RuleResult.Failure("Amount exceeded limit"));
    }
}

public sealed class DryRunDictContextRule : IRule<Dictionary<string, object?>>
{
    public string Code => "DRYRUN_DICT_RULE";
    public string Name => Code;

    public Task<RuleResult> EvaluateAsync(Dictionary<string, object?> ctx, FactBag facts, CancellationToken ct)
    {
        facts["dictSeen"] = ctx.Count;
        return Task.FromResult(RuleResult.Passed());
    }
}

public sealed class RuleDryRunServiceTests
{
    private sealed class CustomReturnAction(Func<object?> producer) : ActionBase
    {
        public override ValueTask<object> Run(ActionContext context, RuleParameter[] ruleParameters)
        {
            return ValueTask.FromResult(producer()!);
        }
    }

    private sealed class ThrowingCustomAction : ActionBase
    {
        public override ValueTask<object> Run(ActionContext context, RuleParameter[] ruleParameters)
        {
            throw new InvalidOperationException("Action exploded");
        }
    }

    private sealed class FakeExecutionContext : ISystemExecutionContext
    {
        public string? TenantId { get; init; }
        public string? UserId { get; init; } = "u1";
        public string? Username { get; init; } = "user1";
        public string CorrelationId { get; init; } = "corr-1";
        public string? AccessToken { get; init; } = "tok";
        public string? ApiKey { get; init; } = "key";
        public bool IsAuthenticated { get; init; } = true;
        public IReadOnlyList<string> Permissions { get; init; } = ["p1"];
        public string SourceType { get; init; } = "http";
    }

    private sealed class FakeExecutionContextAccessor(ISystemExecutionContext initial) : ISystemExecutionContextAccessor
    {
        private ISystemExecutionContext _current = initial;
        public ISystemExecutionContext Get() => _current;
        public void Set(ISystemExecutionContext context) => _current = context;
        public void Clear() => _current = SystemExecutionContext.Empty;
    }

    private static RuleDryRunService CreateService(
        Mock<IRuleSetDefinitionValidator>? validatorMock = null,
        IServiceProvider? sp = null,
        ISystemExecutionContextAccessor? accessor = null,
        ReSettings? settings = null,
        ILicenseGuard? licenseGuard = null)
    {
        Mock<IRuleSetStore> store = new();
        Mock<IRuleSetDefinitionValidator> validator = validatorMock ?? new Mock<IRuleSetDefinitionValidator>();
        if (validatorMock is null)
        {
            validator.Setup(v => v.Validate(It.IsAny<string>(), It.IsAny<string>()))
                .Returns((string wf, string _) => new RuleSetValidationResult { WorkflowName = wf });
        }

        IServiceProvider serviceProvider = sp ?? new ServiceCollection().BuildServiceProvider();
        ISystemExecutionContextAccessor contextAccessor = accessor ?? new SystemExecutionContextAccessor();

        return new RuleDryRunService(
            store.Object,
            validator.Object,
            serviceProvider,
            contextAccessor,
            settings,
            licenseGuard,
            proofTierAccessor: null);
    }

    [Fact]
    public void Constructor_WhenRequiredDependenciesAreNull_ShouldThrowMArgumentException()
    {
        IRuleSetStore store = new Mock<IRuleSetStore>().Object;
        IRuleSetDefinitionValidator validator = new Mock<IRuleSetDefinitionValidator>().Object;
        IServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        ISystemExecutionContextAccessor accessor = new SystemExecutionContextAccessor();

        Action a1 = () => _ = new RuleDryRunService(null!, validator, sp, accessor);
        Action a2 = () => _ = new RuleDryRunService(store, null!, sp, accessor);
        Action a3 = () => _ = new RuleDryRunService(store, validator, null!, accessor);
        Action a4 = () => _ = new RuleDryRunService(store, validator, sp, null!);

        a1.Should().Throw<MArgumentException>();
        a2.Should().Throw<MArgumentException>();
        a3.Should().Throw<MArgumentException>();
        a4.Should().Throw<MArgumentException>();
    }

    [Fact]
    public async Task RunAsync_WhenContentEmptyOrFormatUnsupported_ShouldReturnErrors()
    {
        RuleDryRunService service = CreateService();

        RuleDryRunResult empty = await service.RunAsync("   ", RuleSetFormat.Json, new Dictionary<string, object?>());
        empty.RulesMatched.Should().BeFalse();
        empty.Errors.Should().Contain("Ruleset content is required.");

        RuleDryRunResult xml = await service.RunAsync("{}", RuleSetFormat.Xml, new Dictionary<string, object?>());
        xml.Errors.Should().ContainSingle(e => e.Contains("Xml"));

        RuleDryRunResult dmn = await service.RunAsync("{}", RuleSetFormat.Dmn, new Dictionary<string, object?>());
        dmn.Errors.Should().ContainSingle(e => e.Contains("Dmn"));
    }

    [Fact]
    public async Task RunAsync_WhenValidationFails_ShouldReturnValidationErrorsAndTraces()
    {
        Mock<IRuleSetDefinitionValidator> validator = new();
        RuleSetValidationResult invalid = new() { WorkflowName = "CodeFlow" };
        invalid.Errors.Add(new RuleSetValidationIssue("VAL01", "Broken schema"));
        validator.Setup(v => v.Validate(It.IsAny<string>(), It.IsAny<string>())).Returns(invalid);

        RuleDryRunService service = CreateService(validatorMock: validator);

        // Code ruleset -> produces invalid validation traces per declared code
        RuleDryRunResult codeRes = await service.RunAsync(
            """{"workflowName":"CodeFlow","rules":["R1","R2","  ","R1"]}""",
            RuleSetFormat.Json,
            new Dictionary<string, object?>());
        codeRes.Errors.Should().Contain("VAL01: Broken schema");
        codeRes.Traces.Should().HaveCount(2);
        codeRes.Traces.All(t => !t.Matched && t.FailReason == "Ruleset validation failed.").Should().BeTrue();

        // Legacy ruleset -> no rule codes -> empty traces
        RuleDryRunResult legacyRes = await service.RunAsync(
            """{"WorkflowName":"Legacy","Rules":[{"RuleName":"L1","Expression":"true"}]}""",
            RuleSetFormat.Json,
            new Dictionary<string, object?>());
        legacyRes.Traces.Should().BeEmpty();

        // Malformed JSON -> ParseMetadata catches JsonException and falls back to "dry-run"
        RuleDryRunResult badJson = await service.RunAsync(
            "{not valid json",
            RuleSetFormat.Json,
            new Dictionary<string, object?>());
        badJson.Errors.Should().NotBeEmpty();
        badJson.Traces.Should().BeEmpty();
    }

    [Fact]
    public async Task RunAsync_TenantContextSwitching_CoversSystemAndCustomContextsAndRestores()
    {
        // 1. SystemExecutionContext
        SystemExecutionContextAccessor sysAccessor = new();
        sysAccessor.Set(SystemExecutionContext.Empty.With(tenantId: "orig-tenant"));
        RuleDryRunService svc1 = CreateService(accessor: sysAccessor);
        await svc1.RunAsync(
            """{"WorkflowName":"W1","Rules":[{"RuleName":"R1","Expression":"true"}]}""",
            RuleSetFormat.Json,
            new Dictionary<string, object?>(),
            tenantId: "override-tenant");
        sysAccessor.Get().TenantId.Should().Be("orig-tenant");

        // 2. Non-SystemExecutionContext implementation
        FakeExecutionContext customOrig = new() { TenantId = "custom-orig" };
        FakeExecutionContextAccessor fakeAccessor = new(customOrig);
        RuleDryRunService svc2 = CreateService(accessor: fakeAccessor);
        await svc2.RunAsync(
            """{"WorkflowName":"W1","Rules":[{"RuleName":"R1","Expression":"true"}]}""",
            RuleSetFormat.Json,
            new Dictionary<string, object?>(),
            tenantId: "custom-override");
        fakeAccessor.Get().Should().BeSameAs(customOrig);
    }

    [Fact]
    public async Task RunLegacyAsync_CoversObjectArraySingleRuleAndUnparseableShapes()
    {
        Mock<ILicenseGuard> licenseGuard = new();
        RuleDryRunService service = CreateService(licenseGuard: licenseGuard.Object);

        // 1. Workflow object with matching and non-matching rules + rich JsonElement + CLR inputs
        using JsonDocument jsonInputs = JsonDocument.Parse(
            """{"n":null,"t":true,"f":false,"s":"abc","i32":10,"i64":3000000000,"dec":12.34,"dbl":1e300,"arr":[1,{"k":"v"}],"obj":{"nested":5}}""");
        Dictionary<string, object?> inputs = new()
        {
            ["amount"] = 150,
            ["nullVal"] = null,
            ["nestedDict"] = new Dictionary<string, object?> { ["x"] = 1 },
            ["roDict"] = new ReadOnlyDictionary<string, object?>(new Dictionary<string, object?> { ["y"] = 2 }),
            ["listVal"] = new List<object?> { null, new Dictionary<string, object?> { ["z"] = 3 }, "str" }
        };
        foreach (JsonProperty prop in jsonInputs.RootElement.EnumerateObject())
        {
            inputs[prop.Name] = prop.Value.Clone();
        }

        string workflowObjJson = """
        {
          "WorkflowName": "OrderFlow",
          "Rules": [
            {
              "RuleName": "PassRule",
              "Expression": "input1.value != null",
              "Actions": {
                "OnSuccess": {
                  "Name": "OutputExpression",
                  "Context": { "Expression": "150 * 2" }
                }
              }
            },
            {
              "RuleName": "FailRule",
              "Expression": "1 == 2"
            },
            {
              "RuleName": "SyntaxErrorRule",
              "Expression": "input1.value >>> ???"
            }
          ]
        }
        """;

        RuleDryRunResult objResult = await service.RunAsync(workflowObjJson, RuleSetFormat.Json, inputs);
        objResult.RulesMatched.Should().BeTrue();
        objResult.Traces.Should().HaveCount(3);
        objResult.Traces.Single(t => t.RuleName == "PassRule").Matched.Should().BeTrue();
        objResult.Traces.Single(t => t.RuleName == "FailRule").FailReason.Should().Be("Condition evaluated to false.");
        objResult.Traces.Single(t => t.RuleName == "SyntaxErrorRule").Matched.Should().BeFalse();
        objResult.OutputFacts["PassRule"].Should().Be(300);
        objResult.Errors.Should().NotBeEmpty();
        licenseGuard.Verify(g => g.EnsureFeature(FreeTierFeatures.Premium.RuleEngine), Times.Once);

        // 2. Workflow array JSON
        string workflowArrJson = """[{"WorkflowName":"ArrFlow","Rules":[{"RuleName":"A1","Expression":"true"}]}]""";
        RuleDryRunResult arrResult = await service.RunAsync(workflowArrJson, RuleSetFormat.Json, new Dictionary<string, object?>());
        arrResult.RulesMatched.Should().BeTrue();
        arrResult.Traces.Should().ContainSingle(t => t.RuleName == "A1" && t.Matched);

        // 3. Single Rule JSON (lowercase ruleName, no workflowName -> defaults to "dry-run")
        string singleRuleJson = """{"ruleName":"SoloRule","expression":"true"}""";
        RuleDryRunResult soloResult = await service.RunAsync(
            singleRuleJson,
            RuleSetFormat.Json,
            new Dictionary<string, object?> { ["flag"] = true });
        soloResult.RulesMatched.Should().BeTrue();
        soloResult.Traces.Should().ContainSingle(t => t.RuleName == "SoloRule" && t.Matched);

        // 4. Single Rule JSON with PascalCase RuleName and WorkflowName
        string singleRulePascalJson = """{"WorkflowName":"CustomSolo","RuleName":"SoloPascal","Expression":"true"}""";
        RuleDryRunResult soloPascal = await service.RunAsync(singleRulePascalJson, RuleSetFormat.Json, new Dictionary<string, object?>());
        soloPascal.RulesMatched.Should().BeTrue();

        // 5. Non-object/non-array JSON ("123") -> DeserializeLegacyWorkflows returns []
        RuleDryRunResult primitiveJson = await service.RunAsync("123", RuleSetFormat.Json, new Dictionary<string, object?>());
        primitiveJson.RulesMatched.Should().BeFalse();
        primitiveJson.Errors.Should().Contain("Legacy workflow ruleset cannot be parsed.");

        // 6. Empty workflow array ("[]") -> DeserializeLegacyWorkflows returns []
        RuleDryRunResult emptyArrayJson = await service.RunAsync("[]", RuleSetFormat.Json, new Dictionary<string, object?>());
        emptyArrayJson.RulesMatched.Should().BeFalse();
        emptyArrayJson.Errors.Should().Contain("Legacy workflow ruleset cannot be parsed.");
    }

    [Fact]
    public async Task RunLegacyAsync_CustomActions_CoversDictionaryJsonElementOutputsAndActionException()
    {
        using JsonDocument elemDoc = JsonDocument.Parse(
            """{"n":null,"t":true,"f":false,"s":"hi","i32":7,"i64":3000000000,"dec":1.5,"dbl":1e300,"arr":[1,"a"],"obj":{"k":"v"}}""");
        JsonElement clonedRoot = elemDoc.RootElement.Clone();

        ReSettings settings = new()
        {
            CustomActions = new Dictionary<string, Func<ActionBase>>
            {
                ["ReturnNullableDict"] = () => new CustomReturnAction(() => new Dictionary<string, object?>
                {
                    ["fromNullableDict"] = clonedRoot
                }),
                ["ReturnObjDict"] = () => new CustomReturnAction(() => new Dictionary<string, object>
                {
                    ["fromObjDict"] = "hello"
                }),
                ["ReturnNull"] = () => new CustomReturnAction(() => null),
                ["ThrowAction"] = () => new ThrowingCustomAction()
            }
        };

        RuleDryRunService service = CreateService(settings: settings);
        string ruleset = """
        {
          "WorkflowName": "ActionFlow",
          "Rules": [
            {
              "RuleName": "R_NullableDict",
              "Expression": "true",
              "Actions": { "OnSuccess": { "Name": "ReturnNullableDict", "Context": {} } }
            },
            {
              "RuleName": "R_ObjDict",
              "Expression": "true",
              "Actions": { "OnSuccess": { "Name": "ReturnObjDict", "Context": {} } }
            },
            {
              "RuleName": "R_Null",
              "Expression": "true",
              "Actions": { "OnSuccess": { "Name": "ReturnNull", "Context": {} } }
            },
            {
              "RuleName": "R_Throw",
              "Expression": "true",
              "Actions": { "OnSuccess": { "Name": "ThrowAction", "Context": {} } }
            }
          ]
        }
        """;

        RuleDryRunResult res = await service.RunAsync(ruleset, RuleSetFormat.Json, new Dictionary<string, object?>());

        res.RulesMatched.Should().BeTrue();
        res.OutputFacts.Should().ContainKey("fromNullableDict");
        Dictionary<string, object?> normalizedObj = res.OutputFacts["fromNullableDict"]
            .Should().BeOfType<Dictionary<string, object?>>().Subject;
        normalizedObj["n"].Should().BeNull();
        normalizedObj["t"].Should().Be(true);
        normalizedObj["f"].Should().Be(false);
        normalizedObj["s"].Should().Be("hi");
        normalizedObj["i32"].Should().Be(7);
        normalizedObj["i64"].Should().Be(3000000000L);
        normalizedObj["dec"].Should().Be(1.5m);
        normalizedObj["dbl"].Should().Be(1e300d);
        normalizedObj["arr"].Should().BeOfType<List<object?>>();
        normalizedObj["obj"].Should().BeOfType<Dictionary<string, object?>>();

        res.OutputFacts["fromObjDict"].Should().Be("hello");
        res.OutputFacts.Should().NotContainKey("R_Null");

        RuleExecutionTrace throwTrace = res.Traces.Single(t => t.RuleName == "R_Throw");
        throwTrace.Matched.Should().BeFalse();
        throwTrace.FailReason.Should().Contain("Action exploded");
        res.Errors.Should().Contain(e => e.Contains("Action exploded"));
    }

    [Fact]
    public async Task RunCodeAsync_WithExplicitAndDefaultContextTypes_CoversTracesEdgeSnapshotsAndErrors()
    {
        ServiceCollection sc = new();
        MRuleContextJsonRegistry contextRegistry = new();
        contextRegistry.AddRuleContext<DryRunSampleContext>(
            typeof(DryRunSampleContext).AssemblyQualifiedName!,
            typeof(DryRunSampleContext).FullName!,
            nameof(DryRunSampleContext));
        contextRegistry.AddRuleContext<Dictionary<string, object?>>(
            typeof(Dictionary<string, object?>).AssemblyQualifiedName!,
            typeof(Dictionary<string, object?>).FullName!);
        sc.AddSingleton(contextRegistry);
        sc.AddSingleton<IRule<DryRunSampleContext>, DryRunPassingRule>();
        sc.AddSingleton<IRule<DryRunSampleContext>, DryRunFailingRule>();
        sc.AddSingleton<IRule<Dictionary<string, object?>>, DryRunDictContextRule>();
        ServiceProvider sp = sc.BuildServiceProvider();

        RuleDryRunService service = CreateService(sp: sp);

        // 1. Passing code rule with explicit __contextType and edge-scoped __trace.node.* snapshots
        string passJson = """{"workflowName":"CodePass","rules":["DRYRUN_PASS_RULE"]}""";
        RuleDryRunResult passRes = await service.RunAsync(
            passJson,
            RuleSetFormat.Json,
            new Dictionary<string, object?>
            {
                ["__contextType"] = typeof(DryRunSampleContext).AssemblyQualifiedName!,
                ["Amount"] = 50,
                ["Code"] = "OK"
            });

        passRes.RulesMatched.Should().BeTrue();
        passRes.Errors.Should().BeEmpty();
        passRes.OutputFacts["approved"].Should().Be(true);
        passRes.Traces.Should().ContainSingle(t => t.RuleName == "DRYRUN_PASS_RULE" && t.Matched);
        passRes.Traces[0].InputFactsJson.Should().Contain("50");
        passRes.Traces[0].OutputFactsJson.Should().Contain("true");

        // 2. Failing code rule (returns Failure -> RulesEngineService throws -> caught in RunCodeAsync)
        string failJson = """{"workflowName":"CodeFail","rules":["DRYRUN_PASS_RULE","DRYRUN_FAIL_RULE"]}""";
        RuleDryRunResult failRes = await service.RunAsync(
            failJson,
            RuleSetFormat.Json,
            new Dictionary<string, object?>
            {
                ["__contextType"] = typeof(DryRunSampleContext).AssemblyQualifiedName!,
                ["Amount"] = 10
            });

        failRes.Errors.Should().NotBeEmpty();
        failRes.Traces.Should().Contain(t => t.RuleName == "DRYRUN_FAIL_RULE" && !t.Matched);

        // 3. Default contextType (Dictionary<string, object?>) with non-string/whitespace __contextType
        string dictJson = """{"workflowName":"DictFlow","rules":["DRYRUN_DICT_RULE"]}""";
        RuleDryRunResult dictRes = await service.RunAsync(
            dictJson,
            RuleSetFormat.Json,
            new Dictionary<string, object?>
            {
                ["__contextType"] = "   ",
                ["k1"] = "v1"
            });
        dictRes.RulesMatched.Should().BeTrue();
        dictRes.OutputFacts["dictSeen"].Should().Be(1);

        // 4. Unknown rule code -> no trace entries -> fallback BuildCodeTraces with sharedError
        string missingRuleJson = """{"workflowName":"MissingCode","rules":["NON_EXISTENT_CODE_XYZ"]}""";
        RuleDryRunResult missingRes = await service.RunAsync(
            missingRuleJson,
            RuleSetFormat.Json,
            new Dictionary<string, object?>
            {
                ["__contextType"] = 12345 // non-string __contextType
            });
        missingRes.RulesMatched.Should().BeFalse();
        missingRes.Errors.Should().NotBeEmpty();
        missingRes.Traces.Should().ContainSingle(t => t.RuleName == "NON_EXISTENT_CODE_XYZ" && !t.Matched);

        // 5. Flow-graph-only ruleset (no Rules[] array) routes to RunCodeAsync
        string flowGraphJson = """{"workflowName":"GraphOnly","flowGraph":{"nodes":[],"edges":[]}}""";
        RuleDryRunResult graphRes = await service.RunAsync(
            flowGraphJson,
            RuleSetFormat.Json,
            new Dictionary<string, object?>());
        graphRes.Should().NotBeNull();
    }
}
