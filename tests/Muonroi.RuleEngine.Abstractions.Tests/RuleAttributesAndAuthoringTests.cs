namespace Muonroi.RuleEngine.Abstractions.Tests;

public class RuleAttributesAndAuthoringTests
{
    [Fact]
    public void MExtractAsRuleAttribute_DefaultsAndSetters_Work()
    {
        var defaults = new MExtractAsRuleAttribute("CODE_1");
        Assert.Equal("CODE_1", defaults.Code);
        Assert.Equal(0, defaults.Order);
        Assert.Equal(HookPoint.BeforeRule, defaults.HookPoint);
        Assert.Empty(defaults.DependsOn);
        Assert.Null(defaults.Expression);
        Assert.False(defaults.UseFactBagAware);

        var configured = new MExtractAsRuleAttribute("CODE_2")
        {
            Order = 5,
            HookPoint = HookPoint.AfterRule,
            DependsOn = ["CODE_1"],
            Expression = "amount > 100",
            UseFactBagAware = true
        };

        Assert.Equal("CODE_2", configured.Code);
        Assert.Equal(5, configured.Order);
        Assert.Equal(HookPoint.AfterRule, configured.HookPoint);
        Assert.Equal(["CODE_1"], configured.DependsOn);
        Assert.Equal("amount > 100", configured.Expression);
        Assert.True(configured.UseFactBagAware);
    }

    [Fact]
    public void MRuleCatalogEntryAttribute_DefaultsAndSetters_Work()
    {
        var defaults = new MRuleCatalogEntryAttribute();
        Assert.Null(defaults.DisplayName);
        Assert.Null(defaults.Category);
        Assert.Null(defaults.Icon);
        Assert.Empty(defaults.Tags);
        Assert.Null(defaults.Description);
        Assert.True(defaults.IsPaletteVisible);

        var configured = new MRuleCatalogEntryAttribute
        {
            DisplayName = "Check Credit Limit",
            Category = "Risk",
            Icon = "shield",
            Tags = ["credit", "risk"],
            Description = "Validates customer credit limit.",
            IsPaletteVisible = false
        };

        Assert.Equal("Check Credit Limit", configured.DisplayName);
        Assert.Equal("Risk", configured.Category);
        Assert.Equal("shield", configured.Icon);
        Assert.Equal(["credit", "risk"], configured.Tags);
        Assert.Equal("Validates customer credit limit.", configured.Description);
        Assert.False(configured.IsPaletteVisible);
    }

    [Fact]
    public void RuleGroupAttribute_StoresKey()
    {
        var attr = new RuleGroupAttribute("orders");
        Assert.Equal("orders", attr.Key);
    }

    [Fact]
    public void TenantRuleGroupAttribute_StoresWorkflowTenantAndCompositeKey()
    {
        var attr = new TenantRuleGroupAttribute("checkout", "tenant-a");

        Assert.Equal("checkout", attr.Workflow);
        Assert.Equal("tenant-a", attr.Tenant);
        Assert.Equal("checkout:tenant-a", attr.Key);
    }

    [Fact]
    public void AuthoringModels_AllPropertiesAndDefaults_RoundTrip()
    {
        var emptyManifest = new MRuleAuthoringManifest();
        Assert.Equal(string.Empty, emptyManifest.AssemblyName);
        Assert.Equal(string.Empty, emptyManifest.AssemblyVersion);
        Assert.Empty(emptyManifest.Rules);

        var emptyEntry = new MRuleAuthoringEntry();
        Assert.Equal(string.Empty, emptyEntry.Code);
        Assert.Equal(0, emptyEntry.Order);
        Assert.Empty(emptyEntry.DependsOn);
        Assert.Null(emptyEntry.ContextTypeName);
        Assert.Null(emptyEntry.ContextTitle);
        Assert.Null(emptyEntry.ContextDescription);
        Assert.Null(emptyEntry.ContextSchema);
        Assert.Empty(emptyEntry.ConsumedFacts);
        Assert.Empty(emptyEntry.ProducedFacts);
        Assert.Null(emptyEntry.DisplayName);
        Assert.Null(emptyEntry.Category);
        Assert.Null(emptyEntry.Icon);
        Assert.Empty(emptyEntry.Tags);
        Assert.Null(emptyEntry.Description);
        Assert.True(emptyEntry.IsPaletteVisible);

        var emptyFact = new MFactEntry();
        Assert.Equal(string.Empty, emptyFact.Key);
        Assert.Null(emptyFact.Label);
        Assert.Null(emptyFact.ClrTypeName);
        Assert.Null(emptyFact.Description);
        Assert.Null(emptyFact.Example);
        Assert.Null(emptyFact.Schema);

        var emptyNode = new MFactSchemaNode();
        Assert.Equal(string.Empty, emptyNode.TypeName);
        Assert.False(emptyNode.IsNullable);
        Assert.Null(emptyNode.Description);
        Assert.Empty(emptyNode.Fields);

        var emptyField = new MFactSchemaField();
        Assert.Equal(string.Empty, emptyField.Path);
        Assert.Equal(string.Empty, emptyField.Label);
        Assert.Equal("string", emptyField.DataType);
        Assert.False(emptyField.Required);
        Assert.Null(emptyField.Description);
        Assert.Null(emptyField.Example);
        Assert.Empty(emptyField.Children);

        var childField = new MFactSchemaField
        {
            Path = "customer.tier",
            Label = "Tier",
            DataType = "string",
            Required = true,
            Description = "Loyalty tier",
            Example = "GOLD",
            Children = []
        };

        var rootField = new MFactSchemaField
        {
            Path = "customer",
            Label = "Customer",
            DataType = "object",
            Required = true,
            Description = "Customer object",
            Example = "{ }",
            Children = [childField]
        };

        var schemaNode = new MFactSchemaNode
        {
            TypeName = "OrderContext",
            IsNullable = true,
            Description = "Order context schema",
            Fields = [rootField]
        };

        var consumedFact = new MFactEntry
        {
            Key = "facts.input",
            Label = "Input",
            ClrTypeName = "System.String",
            Description = "Input fact",
            Example = "abc",
            Schema = schemaNode
        };

        var entry = new MRuleAuthoringEntry
        {
            Code = "RULE_1",
            Order = 10,
            DependsOn = ["RULE_0"],
            ContextTypeName = "MyApp.OrderContext",
            ContextTitle = "Order Context",
            ContextDescription = "Order processing context",
            ContextSchema = schemaNode,
            ConsumedFacts = [consumedFact],
            ProducedFacts = [consumedFact],
            DisplayName = "Rule One",
            Category = "Orders",
            Icon = "check",
            Tags = ["order"],
            Description = "Runs order check",
            IsPaletteVisible = false
        };

        var manifest = new MRuleAuthoringManifest
        {
            AssemblyName = "MyApp.Rules",
            AssemblyVersion = "2.1.0",
            Rules = [entry]
        };

        Assert.Equal("MyApp.Rules", manifest.AssemblyName);
        Assert.Equal("2.1.0", manifest.AssemblyVersion);
        Assert.Single(manifest.Rules);

        MRuleAuthoringEntry r = manifest.Rules[0];
        Assert.Equal("RULE_1", r.Code);
        Assert.Equal(10, r.Order);
        Assert.Equal(["RULE_0"], r.DependsOn);
        Assert.Equal("MyApp.OrderContext", r.ContextTypeName);
        Assert.Equal("Order Context", r.ContextTitle);
        Assert.Equal("Order processing context", r.ContextDescription);
        Assert.Same(schemaNode, r.ContextSchema);
        Assert.Single(r.ConsumedFacts);
        Assert.Single(r.ProducedFacts);
        Assert.Equal("Rule One", r.DisplayName);
        Assert.Equal("Orders", r.Category);
        Assert.Equal("check", r.Icon);
        Assert.Equal(["order"], r.Tags);
        Assert.Equal("Runs order check", r.Description);
        Assert.False(r.IsPaletteVisible);

        MFactEntry f = r.ConsumedFacts[0];
        Assert.Equal("facts.input", f.Key);
        Assert.Equal("Input", f.Label);
        Assert.Equal("System.String", f.ClrTypeName);
        Assert.Equal("Input fact", f.Description);
        Assert.Equal("abc", f.Example);
        Assert.Same(schemaNode, f.Schema);

        Assert.Equal("OrderContext", schemaNode.TypeName);
        Assert.True(schemaNode.IsNullable);
        Assert.Equal("Order context schema", schemaNode.Description);
        Assert.Single(schemaNode.Fields);

        MFactSchemaField rf = schemaNode.Fields[0];
        Assert.Equal("customer", rf.Path);
        Assert.Equal("Customer", rf.Label);
        Assert.Equal("object", rf.DataType);
        Assert.True(rf.Required);
        Assert.Equal("Customer object", rf.Description);
        Assert.Equal("{ }", rf.Example);
        Assert.Single(rf.Children);
        Assert.Equal("customer.tier", rf.Children[0].Path);
    }
}
