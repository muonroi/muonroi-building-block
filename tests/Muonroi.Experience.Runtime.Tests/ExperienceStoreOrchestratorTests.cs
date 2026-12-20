using Muonroi.Logging.Abstractions;

namespace Muonroi.Experience.Runtime.Tests;

public sealed class ExperienceStoreOrchestratorTests
{
    private static NeuronExperience MakeEntry(ExperienceTier tier = ExperienceTier.SelfQA) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Trigger = "trigger",
        Question = "question?",
        Reasoning = ["r1"],
        Solution = "solution",
        Tier = tier,
        Confidence = 0.6f,
        CreatedFrom = "orch-test",
        CreatedAt = DateTimeOffset.UtcNow
    };

    [Fact]
    public void Constructor_NullStore_ThrowsMArgumentException()
    {
        Action act = () => _ = new ExperienceStoreOrchestrator(null!);

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public async Task AllMethods_DelegateToUnderlyingStore_WithAndWithoutLogger()
    {
        var storeMock = new Mock<IExperienceStore>();
        var logMock = new Mock<IMLog<ExperienceStoreOrchestrator>>();

        NeuronExperience entry = MakeEntry();
        NeuronExperience promoted = entry with { Tier = ExperienceTier.Behavioral };
        NeuronExperience demoted = entry with { Tier = ExperienceTier.RawTrajectory };
        NeuronExperience principle = entry with { Tier = ExperienceTier.Principle };
        var searchResults = new[] { new ExperienceSearchResult(entry, 0.9f) };

        storeMock.Setup(s => s.StoreAsync(entry, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        storeMock.Setup(s => s.FindRelevantAsync("q", 5, It.IsAny<CancellationToken>())).ReturnsAsync(searchResults);
        storeMock.Setup(s => s.PromoteAsync(entry, It.IsAny<CancellationToken>())).ReturnsAsync(promoted);
        storeMock.Setup(s => s.DemoteAsync(entry, It.IsAny<CancellationToken>())).ReturnsAsync(demoted);
        storeMock.Setup(s => s.ClusterAndAbstractAsync(It.IsAny<IEnumerable<NeuronExperience>>(), It.IsAny<CancellationToken>())).ReturnsAsync(principle);
        storeMock.Setup(s => s.FindAllInTierAsync(ExperienceTier.SelfQA, It.IsAny<CancellationToken>())).ReturnsAsync([entry]);
        storeMock.Setup(s => s.DeleteAsync(entry.Id, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var withLog = new ExperienceStoreOrchestrator(storeMock.Object, logMock.Object);
        var noLog = new ExperienceStoreOrchestrator(storeMock.Object, log: null);

        (await withLog.RouteAndStoreAsync(entry)).Should().BeTrue();
        (await noLog.RouteAndStoreAsync(entry)).Should().BeTrue();

        (await withLog.FindRelevantAsync("q")).Should().BeEquivalentTo(searchResults);
        (await withLog.PromoteAsync(entry)).Should().Be(promoted);
        (await withLog.DemoteAsync(entry)).Should().Be(demoted);
        (await withLog.ClusterAndAbstractAsync([entry])).Should().Be(principle);
        (await withLog.FindAllInTierAsync(ExperienceTier.SelfQA)).Should().ContainSingle(e => e.Id == entry.Id);
        await withLog.DeleteAsync(entry.Id);

        storeMock.Verify(s => s.StoreAsync(entry, It.IsAny<CancellationToken>()), Times.Exactly(2));
        storeMock.Verify(s => s.DeleteAsync(entry.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(ExperienceTier.Principle, TierCollectionNames.Principle)]
    [InlineData(ExperienceTier.Behavioral, TierCollectionNames.Behavioral)]
    [InlineData(ExperienceTier.SelfQA, TierCollectionNames.SelfQA)]
    [InlineData(ExperienceTier.RawTrajectory, TierCollectionNames.Raw)]
    public void TierCollectionNames_For_ReturnsExpectedName(ExperienceTier tier, string expected)
    {
        TierCollectionNames.For(tier).Should().Be(expected);
    }

    [Fact]
    public void TierCollectionNames_For_UnknownTier_ThrowsMInternalException()
    {
        Action act = () => _ = TierCollectionNames.For((ExperienceTier)999);

        act.Should().Throw<MInternalException>().WithMessage("*Unknown ExperienceTier*");
    }

    [Fact]
    public void TokenBudgetEnforcer_GetBudgetForTier_UnknownTier_ThrowsMInternalException()
    {
        Action act = () => _ = TokenBudgetEnforcer.GetBudgetForTier((ExperienceTier)999, new ExperienceBudgetConfig());

        act.Should().Throw<MInternalException>().WithMessage("*Unknown ExperienceTier*");
    }

    [Fact]
    public void MistakeSignal_RecordPropertiesAndDeconstruction_WorkAsExpected()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string[] tools = ["Edit|foo.cs|replace"];
        var signal = new MistakeSignal("retry_loop", "context lines", tools, now);

        signal.SignalType.Should().Be("retry_loop");
        signal.Context.Should().Be("context lines");
        signal.ToolCalls.Should().BeSameAs(tools);
        signal.DetectedAt.Should().Be(now);

        var (signalType, context, toolCalls, detectedAt) = signal;
        signalType.Should().Be("retry_loop");
        context.Should().Be("context lines");
        toolCalls.Should().BeSameAs(tools);
        detectedAt.Should().Be(now);

        MistakeSignal copy = signal with { SignalType = "git_revert" };
        copy.SignalType.Should().Be("git_revert");
        copy.Should().NotBe(signal);
    }
}
