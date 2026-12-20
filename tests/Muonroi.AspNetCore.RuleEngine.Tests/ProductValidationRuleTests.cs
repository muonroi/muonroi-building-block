namespace Muonroi.AspNetCore.RuleEngine.Tests;

using Muonroi.AspNetCore.Controllers.Rules;

public class ProductValidationRuleTests
{
    public class TestProduct : MEntity
    {
        public string Name { get; set; } = string.Empty;
        public decimal Price { get; set; }
        public int Stock { get; set; }
    }

    public class BareEntity : MEntity { }

    public class NonMatchingTypesProduct : MEntity
    {
        public string? Name { get; set; }
        public string Price { get; set; } = "not-decimal";
        public string Stock { get; set; } = "not-int";
    }

    private readonly ProductValidationRule<TestProduct> _rule = new();

    [Fact]
    public void RuleMetadata_ShouldReturnExpectedValues()
    {
        _rule.Code.Should().Be("PRODUCT_VALIDATION");
        _rule.Name.Should().Be("Product Validation Rule");
        _rule.Order.Should().Be(10);
        _rule.DependsOn.Should().BeEmpty();
        _rule.Dependencies.Should().BeEmpty();
        _rule.HookPoint.Should().Be(HookPoint.BeforeCreate);
        _rule.Type.Should().Be(RuleType.Validation);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldComplete()
    {
        var context = new CrudContext<TestProduct> { Entity = new TestProduct() };
        await _rule.ExecuteAsync(context, CancellationToken.None);
    }

    [Fact]
    public async Task Evaluate_ShouldPass_WhenProductIsValid()
    {
        // Arrange
        var product = new TestProduct { Name = "Laptop", Price = 1000, Stock = 10 };
        var context = new CrudContext<TestProduct> { Entity = product, OperationType = CrudOperationType.Create };
        var facts = new FactBag();

        // Act
        var result = await _rule.EvaluateAsync(context, facts, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Evaluate_ShouldFail_WhenPriceIsZeroOrLess()
    {
        // Arrange
        var product = new TestProduct { Name = "Laptop", Price = 0, Stock = 10 };
        var context = new CrudContext<TestProduct> { Entity = product, OperationType = CrudOperationType.Create };
        var facts = new FactBag();

        // Act
        var result = await _rule.EvaluateAsync(context, facts, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Errors.Should().Contain("Price must be greater than 0");
    }

    [Fact]
    public async Task Evaluate_ShouldFail_WhenStockIsNegative()
    {
        // Arrange
        var product = new TestProduct { Name = "Laptop", Price = 1000, Stock = -1 };
        var context = new CrudContext<TestProduct> { Entity = product, OperationType = CrudOperationType.Create };
        var facts = new FactBag();

        // Act
        var result = await _rule.EvaluateAsync(context, facts, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Errors.Should().Contain("Stock cannot be negative");
    }

    [Fact]
    public async Task Evaluate_ShouldFail_WhenNameIsEmpty()
    {
        // Arrange
        var product = new TestProduct { Name = "", Price = 1000, Stock = 10 };
        var context = new CrudContext<TestProduct> { Entity = product, OperationType = CrudOperationType.Create };
        var facts = new FactBag();

        // Act
        var result = await _rule.EvaluateAsync(context, facts, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.Errors.Should().Contain("Product name is required");
    }

    [Fact]
    public async Task Evaluate_ShouldPass_WhenEntityHasNoProductProperties()
    {
        var rule = new ProductValidationRule<BareEntity>();
        var context = new CrudContext<BareEntity> { Entity = new BareEntity(), OperationType = CrudOperationType.Create };

        var result = await rule.EvaluateAsync(context, new FactBag(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Evaluate_ShouldPass_WhenPropertiesHaveNonMatchingTypesOrNullName()
    {
        var rule = new ProductValidationRule<NonMatchingTypesProduct>();
        var context = new CrudContext<NonMatchingTypesProduct>
        {
            Entity = new NonMatchingTypesProduct { Name = null },
            OperationType = CrudOperationType.Create
        };

        var result = await rule.EvaluateAsync(context, new FactBag(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
    }
}
