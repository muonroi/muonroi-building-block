using Muonroi.RuleEngine.Proliferation.Telemetry;

namespace Muonroi.RuleEngine.Proliferation.Tests.Export;

public sealed class TestReportExporterTests
{
    private static readonly NeuronScenario SampleScenario = new()
    {
        Id = "sc-exp-1",
        SeedRuleCode = "ORDER_WF",
        ScenarioName = "Order total positive",
        ProliferationReason = "Happy path",
        Status = ScenarioStatus.Passed,
        CreatedAt = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)
    };

    private static readonly ScenarioResult SampleResult = new()
    {
        ScenarioId = "sc-exp-1",
        IsSuccess = true,
        MatchesExpectation = true,
        Duration = TimeSpan.FromMilliseconds(25),
        ExecutedAt = new DateTimeOffset(2026, 3, 1, 0, 0, 1, TimeSpan.Zero)
    };

    [Fact]
    public void Export_XUnitXml_ReturnsValidXml()
    {
        string xml = TestReportExporter.Export(
            "ORDER_WF",
            [SampleScenario],
            [SampleResult],
            TestReportFormat.XUnitXml,
            new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));

        xml.Should().Contain("<assemblies");
        xml.Should().Contain("Order total positive");
    }

    [Fact]
    public void Export_Trx_WithDefaultTimestamp_ReturnsValidTrx()
    {
        string xml = TestReportExporter.Export(
            "ORDER_WF",
            [SampleScenario],
            [SampleResult],
            TestReportFormat.Trx);

        xml.Should().Contain("<TestRun");
        xml.Should().Contain("Order total positive");
    }

    [Fact]
    public void Export_UnsupportedFormat_ThrowsMException()
    {
        Action act = () => TestReportExporter.Export(
            "ORDER_WF",
            [SampleScenario],
            [SampleResult],
            (TestReportFormat)999);

        act.Should().Throw<MInternalException>()
            .WithMessage("*Unsupported report format*");
    }

    [Fact]
    public void ProliferationTelemetryDescriptor_ExposesActivityAndMeterNames()
    {
        ProliferationTelemetryDescriptor descriptor = new();

        descriptor.ActivitySourceNames.Should().ContainSingle().Which.Should().Be("Muonroi.RuleEngine.Proliferation");
        descriptor.MeterNames.Should().ContainSingle().Which.Should().Be("Muonroi.RuleEngine.Proliferation");
    }
}
