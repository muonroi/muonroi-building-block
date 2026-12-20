using System.Reflection;
using Muonroi.Logging.Abstractions;

namespace Muonroi.Experience.Runtime.Tests;

[Trait("Category", "Evolution")]
public sealed class EvolutionBackgroundServiceAndReportTests
{
    private static NeuronExperience MakeEntry(
        string trigger = "null check missing on handler",
        int hitCount = 0,
        DateTimeOffset? createdAt = null,
        string? id = null) => new()
    {
        Id = id ?? Guid.NewGuid().ToString(),
        Trigger = trigger,
        Question = "How should this be handled?",
        Reasoning = ["step 1", "step 2"],
        Solution = "always validate input",
        Tier = ExperienceTier.SelfQA,
        HitCount = hitCount,
        Confidence = 0.7f,
        CreatedFrom = "evo-test",
        CreatedAt = createdAt ?? DateTimeOffset.UtcNow
    };

    private static ExperienceEvolutionOrchestrator MakeOrchestrator(
        IExperienceStore? store = null,
        IExperienceBrain? brain = null,
        IExperienceArchive? archive = null,
        EvolutionOptions? opts = null,
        ExperienceBudgetConfig? budget = null,
        IMLog<ExperienceEvolutionOrchestrator>? log = null) =>
        new(
            store ?? Mock.Of<IExperienceStore>(),
            brain ?? Mock.Of<IExperienceBrain>(),
            archive ?? Mock.Of<IExperienceArchive>(),
            opts ?? new EvolutionOptions { MinClusterSize = 2, ClusterSimilarityThreshold = 0.5f },
            budget ?? new ExperienceBudgetConfig { PromotionHitThreshold = 3, ArchivalDaysThreshold = 90 },
            log);

    // -------------------------------------------------------------------------
    // EvolutionReport
    // -------------------------------------------------------------------------

    [Fact]
    public void EvolutionReport_ToString_ContainsAllFormattedMetrics()
    {
        var report = new EvolutionReport
        {
            RunAt = new DateTimeOffset(2026, 4, 15, 0, 0, 0, TimeSpan.Zero),
            TokensBefore = 200,
            TokensAfter = 100,
            CompressionRatio = 0.5f,
            PromotedCount = 2,
            ArchivedCount = 3,
            ClustersFormed = 1,
            PrinciplesCreated = 1
        };

        string formatted = report.ToString();

        formatted.Should().Contain("Evolution Run: 2026-04-15");
        formatted.Should().Contain("Promoted: 2");
        formatted.Should().Contain("Clustered: 1 clusters → 1 principles");
        formatted.Should().Contain("Archived: 3");
        formatted.Should().Contain("Tokens before: 200");
        formatted.Should().Contain("Tokens after: 100");
        formatted.Should().Contain("Compression: 0.50x");
    }

    // -------------------------------------------------------------------------
    // EvolutionBackgroundService
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackgroundService_Disabled_ExitsImmediately(bool withLogger)
    {
        var orchestrator = MakeOrchestrator();
        var options = new EvolutionOptions { EnableBackgroundService = false };
        var log = withLogger ? Mock.Of<IMLog<EvolutionBackgroundService>>() : null;

        using var service = new EvolutionBackgroundService(orchestrator, options, log);

        await service.StartAsync(CancellationToken.None);
        if (service.ExecuteTask is not null)
            await service.ExecuteTask;
        await service.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackgroundService_Enabled_CancelsCleanlyDuringDelay(bool withLogger)
    {
        var orchestrator = MakeOrchestrator();
        var options = new EvolutionOptions { EnableBackgroundService = true };
        var log = withLogger ? Mock.Of<IMLog<EvolutionBackgroundService>>() : null;

        using var service = new EvolutionBackgroundService(orchestrator, options, log);

        await service.StartAsync(CancellationToken.None);
        // Give ExecuteAsync a brief tick to enter Task.Delay
        await Task.Delay(25);
        await service.StopAsync(CancellationToken.None);

        service.ExecuteTask.Should().NotBeNull();
        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task BackgroundService_Enabled_AlreadyCancelledToken_ExitsLoopImmediately()
    {
        var orchestrator = MakeOrchestrator();
        var options = new EvolutionOptions { EnableBackgroundService = true };
        using var service = new EvolutionBackgroundService(orchestrator, options);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        MethodInfo executeAsync = typeof(EvolutionBackgroundService)
            .GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)executeAsync.Invoke(service, [cts.Token])!;
        await task;

        task.IsCompletedSuccessfully.Should().BeTrue();
    }

    // -------------------------------------------------------------------------
    // ExperienceEvolutionOrchestrator
    // -------------------------------------------------------------------------

    [Fact]
    public void Orchestrator_Constructor_NullArgs_ThrowMArgumentException()
    {
        var store = Mock.Of<IExperienceStore>();
        var brain = Mock.Of<IExperienceBrain>();
        var archive = Mock.Of<IExperienceArchive>();
        var opts = new EvolutionOptions();
        var budget = new ExperienceBudgetConfig();

        Action a1 = () => _ = new ExperienceEvolutionOrchestrator(null!, brain, archive, opts, budget);
        Action a2 = () => _ = new ExperienceEvolutionOrchestrator(store, null!, archive, opts, budget);
        Action a3 = () => _ = new ExperienceEvolutionOrchestrator(store, brain, null!, opts, budget);
        Action a4 = () => _ = new ExperienceEvolutionOrchestrator(store, brain, archive, null!, budget);
        Action a5 = () => _ = new ExperienceEvolutionOrchestrator(store, brain, archive, opts, null!);

        a1.Should().Throw<MArgumentException>();
        a2.Should().Throw<MArgumentException>();
        a3.Should().Throw<MArgumentException>();
        a4.Should().Throw<MArgumentException>();
        a5.Should().Throw<MArgumentException>();
    }

    [Fact]
    public async Task RunEvolutionAsync_EmptyStore_ReturnsCompressionRatioOne()
    {
        var storeMock = new Mock<IExperienceStore>();
        storeMock
            .Setup(s => s.FindAllInTierAsync(ExperienceTier.SelfQA, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var logMock = new Mock<IMLog<ExperienceEvolutionOrchestrator>>();
        var orchestrator = MakeOrchestrator(store: storeMock.Object, log: logMock.Object);

        EvolutionReport report = await orchestrator.RunEvolutionAsync();

        report.TokensBefore.Should().Be(0);
        report.TokensAfter.Should().Be(0);
        report.CompressionRatio.Should().Be(1.0f);
        report.PromotedCount.Should().Be(0);
        report.ClustersFormed.Should().Be(0);
        report.PrinciplesCreated.Should().Be(0);
        report.ArchivedCount.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunEvolutionAsync_FullPipeline_PromotesClustersAndArchives(bool withLogger)
    {
        var promotedEntry = MakeEntry(trigger: "unique promote trigger xyz", hitCount: 5);
        var clusterA = MakeEntry(trigger: "database connection timeout retry failure", hitCount: 1);
        var clusterB = MakeEntry(trigger: "database connection timeout retry error", hitCount: 1);
        var singleton = MakeEntry(trigger: "completely unrelated alpha beta gamma", hitCount: 1);
        var stale = MakeEntry(trigger: "ancient obsolete zzz", hitCount: 0, createdAt: DateTimeOffset.UtcNow.AddDays(-120));

        var tier2List = new List<NeuronExperience> { promotedEntry, clusterA, clusterB, singleton, stale };

        var storeMock = new Mock<IExperienceStore>();
        storeMock
            .Setup(s => s.FindAllInTierAsync(ExperienceTier.SelfQA, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => tier2List.ToList());

        storeMock
            .Setup(s => s.PromoteAsync(It.IsAny<NeuronExperience>(), It.IsAny<CancellationToken>()))
            .Callback<NeuronExperience, CancellationToken>((e, _) => tier2List.RemoveAll(x => x.Id == e.Id))
            .ReturnsAsync((NeuronExperience e, CancellationToken _) => e with { Tier = ExperienceTier.Behavioral });

        NeuronExperience principle = MakeEntry(trigger: "general db principle") with { Tier = ExperienceTier.Principle };
        storeMock
            .Setup(s => s.ClusterAndAbstractAsync(It.IsAny<IEnumerable<NeuronExperience>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(principle);

        storeMock
            .Setup(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((id, _) => tier2List.RemoveAll(x => x.Id == id))
            .Returns(Task.CompletedTask);

        var archiveMock = new Mock<IExperienceArchive>();
        var log = withLogger ? Mock.Of<IMLog<ExperienceEvolutionOrchestrator>>() : null;

        var orchestrator = MakeOrchestrator(store: storeMock.Object, archive: archiveMock.Object, log: log);

        EvolutionReport report = await orchestrator.RunEvolutionAsync();

        report.PromotedCount.Should().Be(1);
        report.ClustersFormed.Should().Be(1);
        report.PrinciplesCreated.Should().Be(1);
        report.ArchivedCount.Should().Be(1);
        report.TokensBefore.Should().BeGreaterThan(0);
        report.TokensAfter.Should().BeLessThan(report.TokensBefore);
        report.CompressionRatio.Should().BeLessThan(1.0f);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunEvolutionAsync_PromoteAndArchiveAndDeleteExceptions_AreHandledGracefully(bool withLogger)
    {
        var toPromote = MakeEntry(trigger: "alpha beta gamma", hitCount: 5);
        var clusterA = MakeEntry(trigger: "shared build warning error code", hitCount: 1);
        var clusterB = MakeEntry(trigger: "shared build warning error message", hitCount: 1);
        var stale = MakeEntry(trigger: "omega delta epsilon", hitCount: 0, createdAt: DateTimeOffset.UtcNow.AddDays(-120));

        var storeMock = new Mock<IExperienceStore>();
        storeMock
            .Setup(s => s.FindAllInTierAsync(ExperienceTier.SelfQA, It.IsAny<CancellationToken>()))
            .ReturnsAsync([toPromote, clusterA, clusterB, stale]);

        storeMock
            .Setup(s => s.PromoteAsync(It.IsAny<NeuronExperience>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("promote failed"));

        storeMock
            .Setup(s => s.ClusterAndAbstractAsync(It.IsAny<IEnumerable<NeuronExperience>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeEntry() with { Tier = ExperienceTier.Principle });

        storeMock
            .Setup(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("delete failed"));

        var archiveMock = new Mock<IExperienceArchive>();
        archiveMock
            .Setup(a => a.ArchiveAsync(It.IsAny<NeuronExperience>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("archive failed"));

        var log = withLogger ? Mock.Of<IMLog<ExperienceEvolutionOrchestrator>>() : null;
        var orchestrator = MakeOrchestrator(store: storeMock.Object, archive: archiveMock.Object, log: log);

        EvolutionReport report = await orchestrator.RunEvolutionAsync();

        report.PromotedCount.Should().Be(0);
        report.PrinciplesCreated.Should().Be(1);
        report.ArchivedCount.Should().Be(0);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task RunEvolutionAsync_ClusterAndAbstractThrows_PreservesSourceEntries(
        bool throwNotSupported,
        bool withLogger)
    {
        var clusterA = MakeEntry(trigger: "redis cache key expiry mismatch", hitCount: 1);
        var clusterB = MakeEntry(trigger: "redis cache key expiry failure", hitCount: 1);

        var storeMock = new Mock<IExperienceStore>();
        storeMock
            .Setup(s => s.FindAllInTierAsync(ExperienceTier.SelfQA, It.IsAny<CancellationToken>()))
            .ReturnsAsync([clusterA, clusterB]);

        Exception ex = throwNotSupported
            ? new NotSupportedException("no brain")
            : new InvalidOperationException("budget exceeded");

        storeMock
            .Setup(s => s.ClusterAndAbstractAsync(It.IsAny<IEnumerable<NeuronExperience>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ex);

        var log = withLogger ? Mock.Of<IMLog<ExperienceEvolutionOrchestrator>>() : null;
        var orchestrator = MakeOrchestrator(store: storeMock.Object, log: log);

        EvolutionReport report = await orchestrator.RunEvolutionAsync();

        report.ClustersFormed.Should().Be(1);
        report.PrinciplesCreated.Should().Be(0);
        storeMock.Verify(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
