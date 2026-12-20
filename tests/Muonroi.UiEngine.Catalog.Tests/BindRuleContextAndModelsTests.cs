using FluentAssertions;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.UiEngine.Catalog.Attributes;
using Muonroi.UiEngine.Catalog.Models;
using Muonroi.UiEngine.Catalog.Options;

namespace Muonroi.UiEngine.Catalog.Tests;

public sealed class BindRuleContextAndModelsTests
{
    [Fact]
    public void BindRuleContextAttribute_SetsContextTypeAndWorkflowName()
    {
        BindRuleContextAttribute attr = new(typeof(string))
        {
            WorkflowName = "order-workflow"
        };

        attr.ContextType.Should().Be(typeof(string));
        attr.WorkflowName.Should().Be("order-workflow");
    }

    [Fact]
    public void BindRuleContextAttribute_DefaultWorkflowNameIsNull()
    {
        BindRuleContextAttribute attr = new(typeof(int));

        attr.ContextType.Should().Be(typeof(int));
        attr.WorkflowName.Should().BeNull();
    }

    [Fact]
    public void BindRuleContextAttribute_NullContextType_ThrowsMArgumentException()
    {
        Type? nullType = null;
#pragma warning disable CS8604 // Intentional null test for MGuard.NotNull
        Action act = () => _ = new BindRuleContextAttribute(nullType);
#pragma warning restore CS8604

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void UiEngineCatalogOptions_HasExpectedDefaultsAndSupportsMutation()
    {
        UiEngineCatalogOptions options = new();

        options.PostgresConnectionString.Should().BeNull();
        options.SqlServerConnectionString.Should().BeNull();
        options.Schema.Should().Be("dbo");
        options.AutoMigrateDatabase.Should().BeTrue();

        options.PostgresConnectionString = "Host=localhost;Database=catalog";
        options.SqlServerConnectionString = "Server=localhost;Database=catalog";
        options.Schema = "ui_catalog";
        options.AutoMigrateDatabase = false;

        options.PostgresConnectionString.Should().Be("Host=localhost;Database=catalog");
        options.SqlServerConnectionString.Should().Be("Server=localhost;Database=catalog");
        options.Schema.Should().Be("ui_catalog");
        options.AutoMigrateDatabase.Should().BeFalse();
    }

    [Fact]
    public void MRuleCatalogCompatModels_ExposePropertiesAndValueEquality()
    {
        string[] tags = ["Validation", "code-first", "BeforeRule"];
        object inputSchema = new { type = "object" };
        object outputSchema = new { type = "boolean" };

        MRuleCatalogItemResponse item1 = new(
            Code: "RULE_01",
            DisplayName: "Rule One",
            Category: "OrderContext",
            Description: "Checks order",
            Icon: "check",
            Tags: tags,
            InputSchema: inputSchema,
            OutputSchema: outputSchema);

        MRuleCatalogItemResponse item2 = item1 with { };

        item1.Code.Should().Be("RULE_01");
        item1.DisplayName.Should().Be("Rule One");
        item1.Category.Should().Be("OrderContext");
        item1.Description.Should().Be("Checks order");
        item1.Icon.Should().Be("check");
        item1.Tags.Should().Equal(tags);
        item1.InputSchema.Should().BeSameAs(inputSchema);
        item1.OutputSchema.Should().BeSameAs(outputSchema);
        item1.Should().Be(item2);

        MRuleCatalogGroupResponse group1 = new("OrderContext", [item1]);
        MRuleCatalogGroupResponse group2 = group1 with { };

        group1.Category.Should().Be("OrderContext");
        group1.Items.Should().ContainSingle().Which.Should().Be(item1);
        group1.Should().Be(group2);
    }
}
