using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Muonroi.Core.Abstractions.Interfaces;
using Muonroi.RuleEngine.NRules.Controllers;
using NSubstitute;

namespace Muonroi.RuleEngine.NRules.Tests;

public class NRulesControllerTests
{
    private static readonly DateTime FixedUtc = new(2026, 6, 15, 10, 30, 0, DateTimeKind.Utc);

    private static (NRulesController Controller, IServiceProvider Services, IMDateTimeService Clock) CreateController(
        NRulesEngine? engine = null)
    {
        IServiceProvider services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(NRulesEngine)).Returns(engine);

        IMDateTimeService clock = Substitute.For<IMDateTimeService>();
        clock.UtcNow().Returns(FixedUtc);

        NRulesController controller = new(services, clock);
        return (controller, services, clock);
    }

    private static NRulesEngine CreateEngine()
    {
        RuleOptions options = new();
        options.Rules["DiscountRule"] = new RuleConfig { Version = "1.0" };
        return new NRulesEngine([typeof(NRulesEngineTests.DiscountRuleV1).Assembly], Options.Create(options));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Save_WithBlankName_ReturnsBadRequest(string name)
    {
        (NRulesController controller, _, _) = CreateController();
        string id = $"blank-{Guid.NewGuid():N}";

        IActionResult result = controller.Save(id, new NRulesDefinitionDto { Name = name });

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public void Save_And_Get_PersistDefinitionWithStampedIdAndTimestamp()
    {
        (NRulesController controller, _, _) = CreateController();
        string id = $"save-{Guid.NewGuid():N}";
        NRulesDefinitionDto input = new()
        {
            Id = "ignored-id",
            Name = $"Rule-{id}",
            Description = "Applies discount",
            RuleExpression = "order.Amount > 100",
            ActionExpression = "order.SetDiscount(10)"
        };

        IActionResult saveResult = controller.Save(id, input);

        OkObjectResult saveOk = saveResult.Should().BeOfType<OkObjectResult>().Subject;
        NRulesDefinitionDto saved = saveOk.Value.Should().BeOfType<NRulesDefinitionDto>().Subject;
        saved.Id.Should().Be(id);
        saved.Name.Should().Be(input.Name);
        saved.Description.Should().Be("Applies discount");
        saved.RuleExpression.Should().Be("order.Amount > 100");
        saved.ActionExpression.Should().Be("order.SetDiscount(10)");
        saved.UpdatedAtUtc.Should().Be(FixedUtc);

        IActionResult getResult = controller.Get(id);
        OkObjectResult getOk = getResult.Should().BeOfType<OkObjectResult>().Subject;
        getOk.Value.Should().BeEquivalentTo(saved);
    }

    [Fact]
    public void Get_WhenMissing_ReturnsNotFound()
    {
        (NRulesController controller, _, _) = CreateController();

        IActionResult result = controller.Get($"missing-{Guid.NewGuid():N}");

        result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public void List_ReturnsSavedDefinitionsOrderedByName()
    {
        (NRulesController controller, _, _) = CreateController();
        string suffix = Guid.NewGuid().ToString("N");
        string idZ = $"list-z-{suffix}";
        string idA = $"list-a-{suffix}";

        controller.Save(idZ, new NRulesDefinitionDto { Name = $"z-rule-{suffix}" });
        controller.Save(idA, new NRulesDefinitionDto { Name = $"A-rule-{suffix}" });

        IActionResult result = controller.List();

        OkObjectResult ok = result.Should().BeOfType<OkObjectResult>().Subject;
        List<NRulesDefinitionDto> items = ok.Value.Should().BeAssignableTo<IEnumerable<NRulesDefinitionDto>>()
            .Subject.ToList();

        int indexA = items.FindIndex(x => x.Id == idA);
        int indexZ = items.FindIndex(x => x.Id == idZ);
        indexA.Should().BeGreaterThanOrEqualTo(0);
        indexZ.Should().BeGreaterThan(indexA);
    }

    [Fact]
    public void Test_WhenRuleNotFound_ReturnsNotFound()
    {
        (NRulesController controller, _, _) = CreateController();
        NRulesTestRequest request = new()
        {
            RuleId = $"unknown-{Guid.NewGuid():N}",
            Facts = [new Dictionary<string, object?> { ["amount"] = 100 }]
        };

        IActionResult result = controller.Test(request);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public void Test_WhenEngineNotRegistered_ReturnsOkWithEngineAvailableFalse()
    {
        (NRulesController controller, _, _) = CreateController(engine: null);
        string id = $"no-engine-{Guid.NewGuid():N}";
        controller.Save(id, new NRulesDefinitionDto { Name = $"Rule-{id}" });

        NRulesTestRequest request = new()
        {
            RuleId = id,
            Facts = [new Dictionary<string, object?> { ["amount"] = 200 }]
        };

        IActionResult result = controller.Test(request);

        OkObjectResult ok = result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().NotBeNull();
        string json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        json.Should().Contain($"\"RuleId\":\"{id}\"");
        json.Should().Contain("\"factCount\":1");
        json.Should().Contain("\"engineAvailable\":false");
    }

    [Fact]
    public void Test_WhenEngineRegistered_FiresFactsAndReturnsOkWithEngineAvailableTrue()
    {
        NRulesEngine engine = CreateEngine();
        (NRulesController controller, _, _) = CreateController(engine);
        string id = $"with-engine-{Guid.NewGuid():N}";
        controller.Save(id, new NRulesDefinitionDto { Name = $"Rule-{id}" });

        NRulesTestRequest request = new()
        {
            RuleId = id,
            Facts =
            [
                new Dictionary<string, object?> { ["amount"] = 200 },
                new Dictionary<string, object?> { ["amount"] = 50 }
            ]
        };

        IActionResult result = controller.Test(request);

        OkObjectResult ok = result.Should().BeOfType<OkObjectResult>().Subject;
        string json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        json.Should().Contain($"\"RuleId\":\"{id}\"");
        json.Should().Contain("\"factCount\":2");
        json.Should().Contain("\"engineAvailable\":true");
    }

    [Fact]
    public void Test_WhenEngineThrows_ReturnsBadRequestWithDetail()
    {
        NRulesEngine engine = CreateEngine();
        (NRulesController controller, _, _) = CreateController(engine);
        string id = $"throw-engine-{Guid.NewGuid():N}";
        controller.Save(id, new NRulesDefinitionDto { Name = $"Rule-{id}" });

        NRulesTestRequest request = new()
        {
            RuleId = id,
            Facts = [new Dictionary<string, object?> { ["__throw_for_test__"] = true }]
        };

        IActionResult result = controller.Test(request);

        BadRequestObjectResult badRequest = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        string json = System.Text.Json.JsonSerializer.Serialize(badRequest.Value);
        json.Should().Contain("NRules execution failed.");
        json.Should().Contain("Failed to evaluate rule action");
    }

    [Fact]
    public void Dtos_HaveExpectedDefaultPropertyValues()
    {
        NRulesDefinitionDto dto = new();
        dto.Id.Should().BeEmpty();
        dto.Name.Should().BeEmpty();
        dto.Description.Should().BeNull();
        dto.RuleExpression.Should().BeEmpty();
        dto.ActionExpression.Should().BeEmpty();
        dto.UpdatedAtUtc.Kind.Should().Be(DateTimeKind.Utc);

        NRulesTestRequest req = new();
        req.RuleId.Should().BeEmpty();
        req.Facts.Should().BeEmpty();
    }
}
