using Microsoft.Extensions.Hosting;
using Muonroi.Logging.Abstractions;

namespace Muonroi.Experience.Runtime.Tests;

public sealed class QdrantStoreAndDiExtendedTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "qdrant-di-tests-" + Guid.NewGuid());

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static IOptions<ExperienceStoreOptions> MakeOpts(int vectorSize = 4, ExperienceBudgetConfig? budget = null) =>
        Options.Create(new ExperienceStoreOptions
        {
            VectorSize = vectorSize,
            StoreType = ExperienceStoreType.Qdrant,
            Budget = budget ?? new ExperienceBudgetConfig()
        });

    private static NeuronExperience MakeEntry(
        ExperienceTier tier = ExperienceTier.SelfQA,
        int hitCount = 0,
        string? id = null,
        string trigger = "test trigger",
        string solution = "test solution") => new()
    {
        Id = id ?? Guid.NewGuid().ToString(),
        Trigger = trigger,
        Question = "test question?",
        Reasoning = ["step 1"],
        Solution = solution,
        Tier = tier,
        HitCount = hitCount,
        Confidence = 0.7f,
        CreatedFrom = "qdrant-ext-test",
        CreatedAt = DateTimeOffset.UtcNow
    };

    // =========================================================================
    // QdrantClientWrapper
    // =========================================================================

    [Fact]
    public void QdrantClientWrapper_NullClient_ThrowsMArgumentException()
    {
        Action act = () => _ = new QdrantClientWrapper(null!);

        act.Should().Throw<MArgumentException>();
    }

    // =========================================================================
    // QdrantExperienceStore extended coverage
    // =========================================================================

    [Fact]
    public void QdrantStore_Constructor_NullArgs_ThrowMArgumentException()
    {
        var client = Mock.Of<IQdrantClientWrapper>();
        var opts = MakeOpts();

        Action a1 = () => _ = new QdrantExperienceStore(null!, opts);
        Action a2 = () => _ = new QdrantExperienceStore(client, null!);

        a1.Should().Throw<MArgumentException>();
        a2.Should().Throw<MArgumentException>();
    }

    [Fact]
    public async Task QdrantStore_StoreAsync_RawTrajectory_SkipsBudgetCheckAndReusesEnsuredCollection()
    {
        var mockWrapper = new Mock<IQdrantClientWrapper>();
        var logMock = new Mock<IMLog<QdrantExperienceStore>>();
        var store = new QdrantExperienceStore(mockWrapper.Object, MakeOpts(), logMock.Object);

        bool first = await store.StoreAsync(MakeEntry(ExperienceTier.RawTrajectory));
        bool second = await store.StoreAsync(MakeEntry(ExperienceTier.RawTrajectory));

        first.Should().BeTrue();
        second.Should().BeTrue();
        mockWrapper.Verify(w => w.ScrollAsync(It.IsAny<string>(), It.IsAny<uint>(), It.IsAny<CancellationToken>()), Times.Never);
        mockWrapper.Verify(w => w.CreateCollectionAsync("experience-raw", It.IsAny<VectorParams>(), It.IsAny<CancellationToken>()), Times.Once);
        mockWrapper.Verify(w => w.UpsertAsync("experience-raw", It.IsAny<IReadOnlyList<PointStruct>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task QdrantStore_StoreAsync_BudgetExceededWithLogger_LogsWarningAndReturnsFalse()
    {
        var mockWrapper = new Mock<IQdrantClientWrapper>();
        var logMock = new Mock<IMLog<QdrantExperienceStore>>();
        mockWrapper
            .Setup(w => w.ScrollAsync("experience-principles", It.IsAny<uint>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var tinyBudget = new ExperienceBudgetConfig { PrincipleBudget = 1 };
        var store = new QdrantExperienceStore(mockWrapper.Object, MakeOpts(budget: tinyBudget), logMock.Object);

        bool stored = await store.StoreAsync(MakeEntry(ExperienceTier.Principle));

        stored.Should().BeFalse();
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task QdrantStore_FindRelevantAsync_NullOrEmptyVector_ReturnsEmpty(string query)
    {
        var mockWrapper = new Mock<IQdrantClientWrapper>();
        var store = new QdrantExperienceStore(mockWrapper.Object, MakeOpts());

        IEnumerable<ExperienceSearchResult> results = await store.FindRelevantAsync(query);

        results.Should().BeEmpty();
        mockWrapper.Verify(w => w.SearchAsync(It.IsAny<string>(), It.IsAny<float[]>(), It.IsAny<ulong>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task QdrantStore_FindRelevantAsync_SkipsPointsWithoutJsonOrInvalidJson()
    {
        var mockWrapper = new Mock<IQdrantClientWrapper>();

        NeuronExperience valid = MakeEntry(ExperienceTier.Principle);
        var validPoint = new ScoredPoint { Id = new PointId { Uuid = valid.Id }, Score = 0.9f };
        validPoint.Payload["json"] = JsonSerializer.Serialize(valid);

        var noJsonPoint = new ScoredPoint { Id = new PointId { Uuid = Guid.NewGuid().ToString() }, Score = 0.95f };

        var corruptPoint = new ScoredPoint { Id = new PointId { Uuid = Guid.NewGuid().ToString() }, Score = 0.99f };
        corruptPoint.Payload["json"] = "{corrupt";

        var nullJsonPoint = new ScoredPoint { Id = new PointId { Uuid = Guid.NewGuid().ToString() }, Score = 0.85f };
        nullJsonPoint.Payload["json"] = "null";

        mockWrapper
            .Setup(w => w.SearchAsync("experience-principles", It.IsAny<float[]>(), It.IsAny<ulong>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([noJsonPoint, corruptPoint, nullJsonPoint, validPoint]);
        mockWrapper
            .Setup(w => w.SearchAsync("experience-behavioral", It.IsAny<float[]>(), It.IsAny<ulong>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        mockWrapper
            .Setup(w => w.SearchAsync("experience-selfqa", It.IsAny<float[]>(), It.IsAny<ulong>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var store = new QdrantExperienceStore(mockWrapper.Object, MakeOpts());

        List<ExperienceSearchResult> results = (await store.FindRelevantAsync("[0.1, 0.2, 0.3, 0.4]")).ToList();

        results.Should().ContainSingle(r => r.Experience.Id == valid.Id);
    }

    [Fact]
    public async Task QdrantStore_PromoteAsync_Principle_ThrowsMInternalException()
    {
        var store = new QdrantExperienceStore(Mock.Of<IQdrantClientWrapper>(), MakeOpts());

        Func<Task> act = () => store.PromoteAsync(MakeEntry(ExperienceTier.Principle));

        await act.Should().ThrowAsync<MInternalException>().WithMessage("*highest tier*");
    }

    [Fact]
    public async Task QdrantStore_PromoteAsync_SelfQA_MovesToBehavioral()
    {
        var mockWrapper = new Mock<IQdrantClientWrapper>();
        var store = new QdrantExperienceStore(mockWrapper.Object, MakeOpts());
        NeuronExperience entry = MakeEntry(ExperienceTier.SelfQA);

        NeuronExperience promoted = await store.PromoteAsync(entry);

        promoted.Tier.Should().Be(ExperienceTier.Behavioral);
        mockWrapper.Verify(w => w.DeleteAsync("experience-selfqa", Guid.Parse(entry.Id), It.IsAny<CancellationToken>()), Times.Once);
        mockWrapper.Verify(w => w.UpsertAsync("experience-behavioral", It.IsAny<IReadOnlyList<PointStruct>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task QdrantStore_DemoteAsync_RawTrajectory_ThrowsMInternalException()
    {
        var store = new QdrantExperienceStore(Mock.Of<IQdrantClientWrapper>(), MakeOpts());

        Func<Task> act = () => store.DemoteAsync(MakeEntry(ExperienceTier.RawTrajectory));

        await act.Should().ThrowAsync<MInternalException>().WithMessage("*lowest tier*");
    }

    [Fact]
    public async Task QdrantStore_DemoteAsync_Behavioral_MovesToSelfQAAndResetsHitCount()
    {
        var mockWrapper = new Mock<IQdrantClientWrapper>();
        var store = new QdrantExperienceStore(mockWrapper.Object, MakeOpts());
        NeuronExperience entry = MakeEntry(ExperienceTier.Behavioral, hitCount: 7);

        NeuronExperience demoted = await store.DemoteAsync(entry);

        demoted.Tier.Should().Be(ExperienceTier.SelfQA);
        demoted.HitCount.Should().Be(0);
        mockWrapper.Verify(w => w.DeleteAsync("experience-behavioral", Guid.Parse(entry.Id), It.IsAny<CancellationToken>()), Times.Once);
        mockWrapper.Verify(w => w.UpsertAsync("experience-selfqa", It.IsAny<IReadOnlyList<PointStruct>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task QdrantStore_ClusterAndAbstractAsync_NullBrain_ThrowsNotSupportedException()
    {
        var store = new QdrantExperienceStore(Mock.Of<IQdrantClientWrapper>(), MakeOpts());

        Func<Task> act = () => store.ClusterAndAbstractAsync([MakeEntry()]);

        await act.Should().ThrowAsync<NotSupportedException>().WithMessage("*IExperienceBrain not registered*");
    }

    [Fact]
    public async Task QdrantStore_ClusterAndAbstractAsync_WithBrain_StoresPrinciple()
    {
        var mockWrapper = new Mock<IQdrantClientWrapper>();
        mockWrapper
            .Setup(w => w.ScrollAsync("experience-principles", It.IsAny<uint>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        string? capturedPrompt = null;
        var brainMock = new Mock<IExperienceBrain>();
        brainMock
            .Setup(b => b.AbstractAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((p, _) => capturedPrompt = p)
            .ReturnsAsync(MakeEntry(solution: "general principle rule"));

        var store = new QdrantExperienceStore(mockWrapper.Object, MakeOpts(), brain: brainMock.Object);

        NeuronExperience result = await store.ClusterAndAbstractAsync([MakeEntry(trigger: "t1"), MakeEntry(trigger: "t2")]);

        capturedPrompt.Should().Contain("Given these 2 related experiences:");
        capturedPrompt.Should().Contain("t1");
        capturedPrompt.Should().Contain("t2");
        result.Tier.Should().Be(ExperienceTier.Principle);
        result.Principle.Should().Be("general principle rule");
        result.CreatedFrom.Should().Be("evolution-engine");
        mockWrapper.Verify(w => w.UpsertAsync("experience-principles", It.IsAny<IReadOnlyList<PointStruct>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task QdrantStore_ClusterAndAbstractAsync_BudgetExceeded_ThrowsMInternalException()
    {
        var mockWrapper = new Mock<IQdrantClientWrapper>();
        mockWrapper
            .Setup(w => w.ScrollAsync("experience-principles", It.IsAny<uint>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var brainMock = new Mock<IExperienceBrain>();
        brainMock
            .Setup(b => b.AbstractAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeEntry(solution: new string('a', 1000)));

        var tinyBudget = new ExperienceBudgetConfig { PrincipleBudget = 1 };
        var store = new QdrantExperienceStore(mockWrapper.Object, MakeOpts(budget: tinyBudget), brain: brainMock.Object);

        Func<Task> act = () => store.ClusterAndAbstractAsync([MakeEntry()]);

        await act.Should().ThrowAsync<MInternalException>().WithMessage("*Principle budget exceeded*");
    }

    [Fact]
    public async Task QdrantStore_FindAllInTierAsync_SkipsInvalidAndMissingJsonPoints()
    {
        var mockWrapper = new Mock<IQdrantClientWrapper>();
        NeuronExperience valid = MakeEntry(ExperienceTier.SelfQA);

        var validPoint = new RetrievedPoint { Id = new PointId { Uuid = valid.Id } };
        validPoint.Payload["json"] = JsonSerializer.Serialize(valid);

        var missingKeyPoint = new RetrievedPoint { Id = new PointId { Uuid = Guid.NewGuid().ToString() } };

        var invalidJsonPoint = new RetrievedPoint { Id = new PointId { Uuid = Guid.NewGuid().ToString() } };
        invalidJsonPoint.Payload["json"] = "{broken";

        var nullJsonPoint = new RetrievedPoint { Id = new PointId { Uuid = Guid.NewGuid().ToString() } };
        nullJsonPoint.Payload["json"] = "null";

        mockWrapper
            .Setup(w => w.ScrollAsync("experience-selfqa", 1000u, It.IsAny<CancellationToken>()))
            .ReturnsAsync([validPoint, missingKeyPoint, invalidJsonPoint, nullJsonPoint]);

        var store = new QdrantExperienceStore(mockWrapper.Object, MakeOpts());

        List<NeuronExperience> results = (await store.FindAllInTierAsync(ExperienceTier.SelfQA)).ToList();

        results.Should().ContainSingle(e => e.Id == valid.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QdrantStore_DeleteAsync_IteratesTiersUntilSuccessOrExhausted(bool withLogger)
    {
        var mockWrapper = new Mock<IQdrantClientWrapper>();
        Guid id = Guid.NewGuid();

        // Fail on Principle, succeed on Behavioral
        mockWrapper
            .Setup(w => w.DeleteAsync("experience-principles", id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("not in principles"));
        mockWrapper
            .Setup(w => w.DeleteAsync("experience-behavioral", id, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var log = withLogger ? Mock.Of<IMLog<QdrantExperienceStore>>() : null;
        var store = new QdrantExperienceStore(mockWrapper.Object, MakeOpts(), log);

        await store.DeleteAsync(id.ToString());

        mockWrapper.Verify(w => w.DeleteAsync("experience-principles", id, It.IsAny<CancellationToken>()), Times.Once);
        mockWrapper.Verify(w => w.DeleteAsync("experience-behavioral", id, It.IsAny<CancellationToken>()), Times.Once);
        mockWrapper.Verify(w => w.DeleteAsync("experience-selfqa", id, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task QdrantStore_DeleteAsync_FailsAllTiers_CompletesWithoutThrowing()
    {
        var mockWrapper = new Mock<IQdrantClientWrapper>();
        mockWrapper
            .Setup(w => w.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("missing"));

        var store = new QdrantExperienceStore(mockWrapper.Object, MakeOpts());

        await store.DeleteAsync(Guid.NewGuid().ToString());

        mockWrapper.Verify(w => w.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Exactly(4));
    }

    // =========================================================================
    // ServiceCollectionExtensions — Qdrant URL branches + AddExperienceEvolution
    // =========================================================================

    [Theory]
    [InlineData("https://qdrant.local")]
    [InlineData("http://qdrant.local")]
    [InlineData("https://qdrant.local:6335")]
    public void AddExperienceStore_QdrantUrlVariants_ResolvesStore(string url)
    {
        ServiceCollection services = new();
        services.AddExperienceStore(opts =>
        {
            opts.StoreType = ExperienceStoreType.Qdrant;
            opts.QdrantUrl = url;
            opts.VectorSize = 4;
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        IExperienceStore store = provider.GetRequiredService<IExperienceStore>();

        store.Should().BeOfType<QdrantExperienceStore>();
    }

    [Fact]
    public void AddExperienceEvolution_FileStore_BackgroundDisabled_ResolvesArchiveAndOrchestratorOnly()
    {
        ServiceCollection services = new();
        services.AddExperienceStore(opts =>
        {
            opts.StoreType = ExperienceStoreType.File;
            opts.FileDirectoryPath = _tempDir;
        });
        services.AddExperienceBrain();
        services.AddExperienceEvolution(opts => opts.EnableBackgroundService = false);

        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetRequiredService<IExperienceArchive>().Should().BeOfType<FileExperienceArchive>();
        provider.GetRequiredService<ExperienceEvolutionOrchestrator>().Should().NotBeNull();
        provider.GetService<EvolutionBackgroundService>().Should().BeNull();
        provider.GetServices<IHostedService>().Should().BeEmpty();
    }

    [Fact]
    public void AddExperienceEvolution_FileStore_BackgroundEnabled_RegistersHostedService()
    {
        ServiceCollection services = new();
        services.AddExperienceStore(opts =>
        {
            opts.StoreType = ExperienceStoreType.File;
            opts.FileDirectoryPath = _tempDir;
        });
        services.AddExperienceBrain();
        services.AddExperienceEvolution(opts => opts.EnableBackgroundService = true);

        using ServiceProvider provider = services.BuildServiceProvider();

        EvolutionBackgroundService bg = provider.GetRequiredService<EvolutionBackgroundService>();
        IHostedService hosted = provider.GetRequiredService<IHostedService>();

        bg.Should().NotBeNull();
        hosted.Should().BeSameAs(bg);
    }

    [Fact]
    public void AddExperienceEvolution_QdrantStore_ResolvesQdrantArchiveAndOrchestrator()
    {
        ServiceCollection services = new();
        services.AddExperienceStore(opts =>
        {
            opts.StoreType = ExperienceStoreType.Qdrant;
            opts.QdrantUrl = "http://localhost:6334";
            opts.VectorSize = 4;
        });
        services.AddExperienceBrain();
        services.AddExperienceEvolution();

        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetRequiredService<IExperienceArchive>().Should().BeOfType<QdrantExperienceArchive>();
        provider.GetRequiredService<ExperienceEvolutionOrchestrator>().Should().NotBeNull();
    }
}
