namespace Muonroi.RuleEngine.Proliferation.Tests.Brain;

public sealed class DefaultPromptBuilderExtendedTests
{
    private readonly DefaultPromptBuilder _sut = new();

    [Fact]
    public void BuildSystemPrompt_AllRuleSetKinds_ReturnsExpectedSections()
    {
        string generic = _sut.BuildSystemPrompt();
        generic.Should().Contain("rule proliferation analyzer");

        _sut.BuildSystemPrompt(RuleSetKind.Unknown).Should().Be(generic);
        _sut.BuildSystemPrompt(RuleSetKind.FlowGraph).Should().Contain("Rule Type: Flow Graph");
        _sut.BuildSystemPrompt(RuleSetKind.DecisionTable).Should().Contain("Rule Type: Decision Table");
        _sut.BuildSystemPrompt(RuleSetKind.CodeBased).Should().Contain("Rule Type: Code-Based Rules");
    }

    [Fact]
    public void BuildUserPrompt_AllAnalysisSectionsPopulated_IncludesEverySection()
    {
        RuleSetSchema schema = new(
            RuleSetKind.FlowGraph,
            InputFields:
            [
                new FieldSchema("amount", "number", true, "Order total"),
                new FieldSchema("coupon", "string", false, null)
            ],
            OutputFields:
            [
                new FieldSchema("approved", "boolean", false, null)
            ]);

        FlowGraphAnalysis flowAnalysis = new(
            Paths:
            [
                new FlowPath("P1", ["start", "rule1", "end"], ["always", "on-true"], "start -> rule1 -> end")
            ],
            Nodes:
            [
                new FlowNodeSummary("rule1", "Validate Amount", "RuleTask", ["amount"], ["approved"]),
                new FlowNodeSummary("end", "End Node", "End", [], [])
            ],
            Edges: []);

        CrossRuleAnalysis crossRule = new(
            Dependencies:
            [
                new FactKeyDependency("n1", "CalcTax", "n2", "CheckLimit", "totalWithTax", "number")
            ],
            Conflicts:
            [
                new FactKeyConflict("n1", "n3", "discount", "DuplicateProducer")
            ]);

        BoundaryExtractionResult boundaries = new(
            Boundaries:
            [
                new FieldBoundary("amount", ">", 100, [99, 100, 101])
            ],
            Branches:
            [
                new BranchHint("tier", "tier == 'gold'", "tier != 'gold'")
            ]);

        HitPolicyAnalysis hitPolicy = new(
            HitPolicy: "Unique",
            RowCount: 4,
            InputColumns: ["amount", "tier"],
            PolicyHints: ["Ensure no overlapping rows"]);

        using JsonDocument execDoc = JsonDocument.Parse("""{"isSuccess":true}""");
        using JsonDocument bagDoc = JsonDocument.Parse("""{"amount":50}""");

        string prompt = _sut.BuildUserPrompt(
            ruleSetJson: """{"nodes":[]}""",
            executionResult: execDoc.RootElement.Clone(),
            factBagSnapshot: bagDoc.RootElement.Clone(),
            budget: 5,
            focusAreas: ["boundary", "null-handling"],
            schema: schema,
            flowAnalysis: flowAnalysis,
            crossRuleAnalysis: crossRule,
            boundaries: boundaries,
            hitPolicyAnalysis: hitPolicy);

        prompt.Should().Contain("Generate 5 test scenarios.");
        prompt.Should().Contain("## Input Field Schema");
        prompt.Should().Contain("- amount (number, required) — Order total");
        prompt.Should().Contain("- coupon (string)");
        prompt.Should().Contain("## Output Fields");
        prompt.Should().Contain("- approved (boolean)");
        prompt.Should().Contain("## Flow Graph Paths");
        prompt.Should().Contain("[P1] start -> rule1 -> end");
        prompt.Should().Contain("## Flow Graph Nodes");
        prompt.Should().Contain("[RuleTask] Validate Amount: inputs=[amount], outputs=[approved]");
        prompt.Should().Contain("[End] End Node: inputs=[(none)], outputs=[(none)]");
        prompt.Should().Contain("## Cross-Rule Dependencies");
        prompt.Should().Contain("'totalWithTax' (number): produced by [CalcTax], consumed by [CheckLimit]");
        prompt.Should().Contain("## Fact Key Conflicts");
        prompt.Should().Contain("'discount': DuplicateProducer between [n1] and [n3]");
        prompt.Should().Contain("## Boundary Values");
        prompt.Should().Contain("- amount (> 100): test with [99, 100, 101]");
        prompt.Should().Contain("Branch paths to cover:");
        prompt.Should().Contain("- tier: tier == 'gold'");
        prompt.Should().Contain("## Hit Policy Analysis");
        prompt.Should().Contain("Hit policy: Unique | Rows: 4");
        prompt.Should().Contain("Input columns: amount, tier");
        prompt.Should().Contain("- Ensure no overlapping rows");
        prompt.Should().Contain("Previous execution result:");
        prompt.Should().Contain("Previous FactBag state:");
        prompt.Should().Contain("Focus areas: boundary, null-handling");
    }

    [Fact]
    public void BuildUserPrompt_PartialOptionalSections_HandlesBranchesOnlyAndNoInputColumns()
    {
        BoundaryExtractionResult branchesOnly = new(
            Boundaries: [],
            Branches: [new BranchHint("flag", "flag == true", "flag == false")]);

        HitPolicyAnalysis hitPolicyNoCols = new(
            HitPolicy: "First",
            RowCount: 2,
            InputColumns: [],
            PolicyHints: ["Test row priority"]);

        string prompt = _sut.BuildUserPrompt(
            ruleSetJson: "{}",
            executionResult: null,
            factBagSnapshot: null,
            budget: 2,
            focusAreas: [],
            boundaries: branchesOnly,
            hitPolicyAnalysis: hitPolicyNoCols);

        prompt.Should().Contain("## Boundary Values");
        prompt.Should().Contain("Branch paths to cover:");
        prompt.Should().Contain("## Hit Policy Analysis");
        prompt.Should().NotContain("Input columns:");
        prompt.Should().NotContain("Focus areas:");
    }

    [Fact]
    public void BuildNlConversionPrompt_DecisionTableAndFlowGraph_FormatsCorrectly()
    {
        string dtPrompt = _sut.BuildNlConversionPrompt("Approve if score >= 700", "decisiontable");
        dtPrompt.Should().Contain("decisiontable JSON definition");
        dtPrompt.Should().Contain("inputColumns");
        dtPrompt.Should().Contain("Approve if score >= 700");

        string fgPrompt = _sut.BuildNlConversionPrompt("Check credit then approve", "flowgraph");
        fgPrompt.Should().Contain("flowgraph JSON definition");
        fgPrompt.Should().Contain("triggerData");
        fgPrompt.Should().Contain("Check credit then approve");
    }
}
