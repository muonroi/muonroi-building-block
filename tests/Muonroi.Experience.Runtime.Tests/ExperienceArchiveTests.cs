using Muonroi.Logging.Abstractions;

namespace Muonroi.Experience.Runtime.Tests;

[Trait("Category", "Evolution")]
public sealed class ExperienceArchiveTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "exp-archive-tests-" + Guid.NewGuid());

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static NeuronExperience MakeEntry(string? id = null, string trigger = "stale trigger") => new()
    {
        Id = id ?? Guid.NewGuid().ToString(),
        Trigger = trigger,
        Question = "Why did it happen?",
        Reasoning = ["reason 1"],
        Solution = "do X",
        Tier = ExperienceTier.SelfQA,
        Confidence = 0.5f,
        CreatedFrom = "archive-test",
        CreatedAt = DateTimeOffset.UtcNow
    };

    // -------------------------------------------------------------------------
    // FileExperienceArchive
    // -------------------------------------------------------------------------

    [Fact]
    public async Task FileArchive_GetArchivedAsync_NoFile_ReturnsEmpty()
    {
        var opts = Options.Create(new ExperienceStoreOptions { FileDirectoryPath = _tempDir });
        var archive = new FileExperienceArchive(opts);

        IEnumerable<NeuronExperience> entries = await archive.GetArchivedAsync();

        entries.Should().BeEmpty();
    }

    [Fact]
    public async Task FileArchive_ArchiveAndGet_PersistsMultipleEntries_WithAndWithoutLogger()
    {
        var opts = Options.Create(new ExperienceStoreOptions { FileDirectoryPath = _tempDir });
        var logMock = new Mock<IMLog<FileExperienceArchive>>();

        var archiveWithLog = new FileExperienceArchive(opts, logMock.Object);
        var archiveNoLog = new FileExperienceArchive(opts, log: null);

        NeuronExperience first = MakeEntry(trigger: "first");
        NeuronExperience second = MakeEntry(trigger: "second");

        await archiveWithLog.ArchiveAsync(first);
        await archiveNoLog.ArchiveAsync(second);

        List<NeuronExperience> loaded = (await archiveWithLog.GetArchivedAsync()).ToList();

        loaded.Should().HaveCount(2);
        loaded.Select(e => e.Id).Should().ContainInOrder(first.Id, second.Id);
    }

    [Fact]
    public async Task FileArchive_NullJsonFile_ReturnsEmpty()
    {
        Directory.CreateDirectory(_tempDir);
        await System.IO.File.WriteAllTextAsync(Path.Combine(_tempDir, "archived.json"), "null");

        var opts = Options.Create(new ExperienceStoreOptions { FileDirectoryPath = _tempDir });
        var archive = new FileExperienceArchive(opts);

        IEnumerable<NeuronExperience> entries = await archive.GetArchivedAsync();

        entries.Should().BeEmpty();
    }

    // -------------------------------------------------------------------------
    // QdrantExperienceArchive
    // -------------------------------------------------------------------------

    [Fact]
    public void QdrantArchive_Constructor_NullOrInvalidArgs_ThrowsMArgumentException()
    {
        var clientMock = new Mock<IQdrantClientWrapper>();
        var validOpts = Options.Create(new ExperienceStoreOptions { VectorSize = 4 });
        var zeroOpts = Options.Create(new ExperienceStoreOptions { VectorSize = 0 });

        Action nullClient = () => _ = new QdrantExperienceArchive(null!, validOpts);
        Action nullOpts = () => _ = new QdrantExperienceArchive(clientMock.Object, null!);
        Action zeroVector = () => _ = new QdrantExperienceArchive(clientMock.Object, zeroOpts);

        nullClient.Should().Throw<MArgumentException>();
        nullOpts.Should().Throw<MArgumentException>();
        zeroVector.Should().Throw<MArgumentException>().WithMessage("*VectorSize*");
    }

    [Fact]
    public async Task QdrantArchive_ArchiveAsync_EnsuresCollectionOnceAndUpserts()
    {
        var clientMock = new Mock<IQdrantClientWrapper>();
        var logMock = new Mock<IMLog<QdrantExperienceArchive>>();
        var opts = Options.Create(new ExperienceStoreOptions { VectorSize = 4 });

        PointStruct? captured = null;
        clientMock
            .Setup(c => c.UpsertAsync("experience_archive", It.IsAny<IReadOnlyList<PointStruct>>(), It.IsAny<CancellationToken>()))
            .Callback<string, IReadOnlyList<PointStruct>, CancellationToken>((_, pts, _) => captured = pts[0])
            .Returns(Task.CompletedTask);

        var archive = new QdrantExperienceArchive(clientMock.Object, opts, logMock.Object);
        NeuronExperience e1 = MakeEntry();
        NeuronExperience e2 = MakeEntry();

        await archive.ArchiveAsync(e1);
        await archive.ArchiveAsync(e2);

        // Collection created only once due to _collectionEnsured flag
        clientMock.Verify(
            c => c.CreateCollectionAsync("experience_archive", It.IsAny<VectorParams>(), It.IsAny<CancellationToken>()),
            Times.Once);
        clientMock.Verify(
            c => c.UpsertAsync("experience_archive", It.IsAny<IReadOnlyList<PointStruct>>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));

        captured.Should().NotBeNull();
        captured!.Payload["json"].StringValue.Should().Contain(e2.Id);

        // Also cover log == null branch
        var archiveNoLog = new QdrantExperienceArchive(clientMock.Object, opts, log: null);
        await archiveNoLog.ArchiveAsync(MakeEntry());
    }

    [Fact]
    public async Task QdrantArchive_GetArchivedAsync_DeserializesValidAndSkipsInvalidPoints()
    {
        var clientMock = new Mock<IQdrantClientWrapper>();
        var opts = Options.Create(new ExperienceStoreOptions { VectorSize = 4 });

        NeuronExperience valid = MakeEntry(trigger: "valid archived");

        var validPoint = new RetrievedPoint { Id = new PointId { Uuid = valid.Id } };
        validPoint.Payload["json"] = JsonSerializer.Serialize(valid);

        var missingKeyPoint = new RetrievedPoint { Id = new PointId { Uuid = Guid.NewGuid().ToString() } };

        var corruptJsonPoint = new RetrievedPoint { Id = new PointId { Uuid = Guid.NewGuid().ToString() } };
        corruptJsonPoint.Payload["json"] = "{not valid json";

        var nullJsonPoint = new RetrievedPoint { Id = new PointId { Uuid = Guid.NewGuid().ToString() } };
        nullJsonPoint.Payload["json"] = "null";

        clientMock
            .Setup(c => c.ScrollAsync("experience_archive", 1000u, It.IsAny<CancellationToken>()))
            .ReturnsAsync([validPoint, missingKeyPoint, corruptJsonPoint, nullJsonPoint]);

        var archive = new QdrantExperienceArchive(clientMock.Object, opts);

        List<NeuronExperience> results = (await archive.GetArchivedAsync()).ToList();

        results.Should().ContainSingle(e => e.Id == valid.Id && e.Trigger == "valid archived");
    }
}
