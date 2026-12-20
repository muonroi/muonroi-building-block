namespace Muonroi.RuleEngine.Proliferation.Tests.Brain;

public sealed class RegressionRunnerTests
{
    private static NeuronScenario MakeScenario(string id, string name, ScenarioStatus status) => new()
    {
        Id = id,
        SeedRuleCode = "WF_REG",
        ScenarioName = name,
        ProliferationReason = "Regression test",
        Status = status,
        CreatedAt = DateTimeOffset.UtcNow
    };

    [Fact]
    public async Task RunRegressionAsync_NoPassedScenarios_ReturnsEmptyReport()
    {
        Mock<IProliferationStore> store = new();
        store.Setup(s => s.GetScenariosBySeedAsync("WF_REG", It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                MakeScenario("1", "Pending", ScenarioStatus.Pending),
                MakeScenario("2", "Failed", ScenarioStatus.Failed)
            ]);

        Mock<IScenarioExecutor> executor = new();
        DefaultRegressionRunner runner = new(store.Object, executor.Object);

        RegressionReport report = await runner.RunRegressionAsync("WF_REG", 2, CancellationToken.None);

        report.ScenariosRun.Should().Be(0);
        report.Passed.Should().Be(0);
        report.Failed.Should().Be(0);
        report.NewFailures.Should().Be(0);
        report.Regressions.Should().BeEmpty();
        executor.Verify(e => e.ExecuteAsync(It.IsAny<NeuronScenario>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunRegressionAsync_MixedPassFailError_ReportsRegressionsAccurately()
    {
        NeuronScenario s1 = MakeScenario("p1", "Still passes", ScenarioStatus.Passed);
        NeuronScenario s2 = MakeScenario("p2", "Now fails", ScenarioStatus.Passed);
        NeuronScenario s3 = MakeScenario("p3", "Throws error", ScenarioStatus.Passed);
        NeuronScenario s4 = MakeScenario("p4", "Already failed", ScenarioStatus.Failed);

        Mock<IProliferationStore> store = new();
        store.Setup(s => s.GetScenariosBySeedAsync("WF_REG", It.IsAny<CancellationToken>()))
            .ReturnsAsync([s1, s2, s3, s4]);

        Mock<IScenarioExecutor> executor = new();
        executor.Setup(e => e.ExecuteAsync(s1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScenarioResult { ScenarioId = "p1", IsSuccess = true, MatchesExpectation = true });
        executor.Setup(e => e.ExecuteAsync(s2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScenarioResult { ScenarioId = "p2", IsSuccess = false, MatchesExpectation = false, Errors = ["rule broken"] });
        executor.Setup(e => e.ExecuteAsync(s3, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        DefaultRegressionRunner runner = new(store.Object, executor.Object);

        RegressionReport report = await runner.RunRegressionAsync("WF_REG", 3, CancellationToken.None);

        report.ScenariosRun.Should().Be(3);
        report.Passed.Should().Be(1);
        report.Failed.Should().Be(2);
        report.NewFailures.Should().Be(2);
        report.Regressions.Should().HaveCount(2);

        report.Regressions[0].ScenarioId.Should().Be("p2");
        report.Regressions[0].ScenarioName.Should().Be("Now fails");
        report.Regressions[0].PreviousStatus.Should().Be("Passed");
        report.Regressions[0].CurrentStatus.Should().Be("Failed");
        report.Regressions[0].Errors.Should().Equal("rule broken");

        report.Regressions[1].ScenarioId.Should().Be("p3");
        report.Regressions[1].CurrentStatus.Should().Be("Error");
        report.Regressions[1].Errors.Should().Equal("boom");
    }

    [Fact]
    public async Task RunRegressionAsync_CancelledToken_StopsLoopEarly()
    {
        using CancellationTokenSource cts = new();
        cts.Cancel();

        Mock<IProliferationStore> store = new();
        store.Setup(s => s.GetScenariosBySeedAsync("WF_REG", It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeScenario("p1", "S1", ScenarioStatus.Passed)]);

        Mock<IScenarioExecutor> executor = new();
        DefaultRegressionRunner runner = new(store.Object, executor.Object);

        RegressionReport report = await runner.RunRegressionAsync("WF_REG", 2, cts.Token);

        report.ScenariosRun.Should().Be(1);
        report.Passed.Should().Be(0);
        report.Failed.Should().Be(0);
        executor.Verify(e => e.ExecuteAsync(It.IsAny<NeuronScenario>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
