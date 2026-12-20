using System.Text;
using Microsoft.AspNetCore.Mvc;
using Muonroi.RuleEngine.DecisionTable.Converters;
using Muonroi.RuleEngine.DecisionTable.Feel;
using Muonroi.RuleEngine.DecisionTable.Stores;
using Muonroi.RuleEngine.DecisionTable.Validators;
using Muonroi.RuleEngine.DecisionTable.Web.Controllers;
using Muonroi.RuleEngine.DecisionTable.Web.ViewModels;
using NSubstitute;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Web.Tests;

public sealed class DecisionTableValidationFeelExportControllerTests
{
    [Fact]
    public async Task ValidationController_Validate_ShouldReturnNotFoundWhenMissing()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        store.GetByIdAsync("missing", Arg.Any<CancellationToken>()).Returns((DecisionTableModel?)null);

        DecisionTableValidationController controller = new(store, new DecisionTableValidator());
        IActionResult result = await controller.Validate("missing");

        result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task ValidationController_Validate_ShouldReturnOkWithValidationResult()
    {
        DecisionTableModel valid = DecisionTableTestFixtures.CreateValidTable("dt-1");
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        store.GetByIdAsync("dt-1", Arg.Any<CancellationToken>()).Returns(valid);

        DecisionTableValidationController controller = new(store, new DecisionTableValidator());
        IActionResult result = await controller.Validate("dt-1");

        OkObjectResult ok = result.Should().BeOfType<OkObjectResult>().Subject;
        ValidationResult validation = ok.Value.Should().BeOfType<ValidationResult>().Subject;
        validation.IsValid.Should().BeTrue();
    }

    [Fact]
    public void FeelController_ValidateExpression_ShouldReturnValidAndInvalidResponses()
    {
        IFeelCellEvaluator evaluator = Substitute.For<IFeelCellEvaluator>();
        evaluator.Validate(">= 10", "number").Returns((string?)null);
        evaluator.Validate("invalid??", "number").Returns("Syntax error");

        DecisionTableFeelController controller = new();

        IActionResult validResult = controller.ValidateExpression(
            "dt-1",
            evaluator,
            new FeelValidateRequest { Expression = ">= 10", ColumnDataType = "number" });
        FeelValidateResponse validBody = validResult.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<FeelValidateResponse>().Subject;
        validBody.IsValid.Should().BeTrue();
        validBody.Error.Should().BeNull();

        IActionResult invalidResult = controller.ValidateExpression(
            "dt-1",
            evaluator,
            new FeelValidateRequest { Expression = "invalid??", ColumnDataType = "number" });
        FeelValidateResponse invalidBody = invalidResult.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<FeelValidateResponse>().Subject;
        invalidBody.IsValid.Should().BeFalse();
        invalidBody.Error.Should().Be("Syntax error");
    }

    [Fact]
    public async Task ExportController_Export_ShouldReturnNotFoundWhenMissing()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        IDecisionTableConverter converter = Substitute.For<IDecisionTableConverter>();
        store.GetByIdAsync("missing", Arg.Any<CancellationToken>()).Returns((DecisionTableModel?)null);

        DecisionTableExportController controller = new(store, converter);
        IActionResult result = await controller.Export("missing", "json");

        result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task ExportController_Export_ShouldSupportJsonXmlDmnExcelAndRejectUnsupported()
    {
        DecisionTableModel table = DecisionTableTestFixtures.CreateCsvEscapingTable(includeNullCell: false);
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        IDecisionTableConverter converter = Substitute.For<IDecisionTableConverter>();
        store.GetByIdAsync(table.Id, Arg.Any<CancellationToken>()).Returns(table);
        converter.Convert(table).Returns("{\"ok\":true}");

        DecisionTableExportController controller = new(store, converter);

        // JSON
        FileContentResult jsonFile = (await controller.Export(table.Id, " JSON "))
            .Should().BeOfType<FileContentResult>().Subject;
        jsonFile.ContentType.Should().Be("application/json");
        jsonFile.FileDownloadName.Should().Be("CsvEscape.json");
        Encoding.UTF8.GetString(jsonFile.FileContents).Should().Be("{\"ok\":true}");

        // ExportJson shortcut
        FileContentResult jsonPost = (await controller.ExportJson(table.Id))
            .Should().BeOfType<FileContentResult>().Subject;
        jsonPost.FileDownloadName.Should().Be("CsvEscape.json");

        // XML
        FileContentResult xmlFile = (await controller.Export(table.Id, "xml"))
            .Should().BeOfType<FileContentResult>().Subject;
        xmlFile.ContentType.Should().Be("application/xml");
        xmlFile.FileDownloadName.Should().Be("CsvEscape.xml");
        Encoding.UTF8.GetString(xmlFile.FileContents).Should().Contain("decisionTable");

        // DMN
        FileContentResult dmnFile = (await controller.Export(table.Id, "dmn"))
            .Should().BeOfType<FileContentResult>().Subject;
        dmnFile.ContentType.Should().Be("application/xml");
        dmnFile.FileDownloadName.Should().Be("CsvEscape.dmn.xml");

        // ExportDmn shortcut
        FileContentResult dmnPost = (await controller.ExportDmn(table.Id))
            .Should().BeOfType<FileContentResult>().Subject;
        dmnPost.FileDownloadName.Should().Be("CsvEscape.dmn.xml");

        // Excel (CSV) with special chars and row ordering
        FileContentResult excelFile = (await controller.Export(table.Id, "excel"))
            .Should().BeOfType<FileContentResult>().Subject;
        excelFile.ContentType.Should().Be("text/csv");
        excelFile.FileDownloadName.Should().Be("CsvEscape.csv");
        string csv = Encoding.UTF8.GetString(excelFile.FileContents);
        csv.Should().Contain("in:Comma,Header");
        csv.Should().Contain("plain,normal,ok,done");
        csv.Should().Contain("\"a,b\",\"say \"\"hi\"\"\",\"line1\nline2\",\"cr1\rcr2\"");
        csv.IndexOf("plain", StringComparison.Ordinal).Should().BeLessThan(csv.IndexOf("\"a,b\"", StringComparison.Ordinal));

        // Unsupported & null format
        (await controller.Export(table.Id, "pdf")).Should().BeOfType<BadRequestObjectResult>();
        (await controller.Export(table.Id, null!)).Should().BeOfType<BadRequestObjectResult>();
    }
}
