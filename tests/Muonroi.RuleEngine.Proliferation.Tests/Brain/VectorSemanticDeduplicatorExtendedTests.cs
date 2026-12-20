namespace Muonroi.RuleEngine.Proliferation.Tests.Brain;

public sealed class VectorSemanticDeduplicatorExtendedTests
{
    private static NeuronScenario MakeScenario(string id, string name, string json, string? expected = "should pass")
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return new NeuronScenario
        {
            Id = id,
            SeedRuleCode = "SEED",
            ScenarioName = name,
            ProliferationReason = "Test",
            InputFacts = doc.RootElement.Clone(),
            ExpectedBehavior = expected,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    [Fact]
    public void Deduplicate_RemovesSemanticallySimilar_KeepsDistinctAndUnembeddable_UsesCache()
    {
        Mock<IVectorEmbedder> embedder = new();
        embedder.Setup(e => e.EmbedAsync(It.Is<string>(t => t.StartsWith("Existing")), It.IsAny<CancellationToken>()))
            .ReturnsAsync([1f, 0f, 0f]);
        embedder.Setup(e => e.EmbedAsync(It.Is<string>(t => t.StartsWith("NearDup")), It.IsAny<CancellationToken>()))
            .ReturnsAsync([0.99f, 0.1f, 0f]); // cosine ~ 0.995 >= 0.9
        embedder.Setup(e => e.EmbedAsync(It.Is<string>(t => t.StartsWith("Distinct1")), It.IsAny<CancellationToken>()))
            .ReturnsAsync([0f, 1f, 0f]);
        embedder.Setup(e => e.EmbedAsync(It.Is<string>(t => t.StartsWith("IntraBatchDup")), It.IsAny<CancellationToken>()))
            .ReturnsAsync([0f, 0.99f, 0.05f]); // similar to Distinct1
        embedder.Setup(e => e.EmbedAsync(It.Is<string>(t => t.StartsWith("EmptyEmb")), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        Mock<IMLog<VectorSemanticDeduplicator>> logger = new();
        ProliferationOptions options = new() { SemanticDedupThreshold = 0.9 };
        VectorSemanticDeduplicator sut = new(embedder.Object, options, new InputHashDeduplicator(), logger.Object);

        List<NeuronScenario> existing = [MakeScenario("e1", "Existing case", """{"a":1}""")];
        List<NeuronScenario> candidates =
        [
            MakeScenario("c1", "NearDup case", """{"a":2}"""),
            MakeScenario("c2", "Distinct1 case", """{"a":3}"""),
            MakeScenario("c3", "IntraBatchDup case", """{"a":4}"""),
            MakeScenario("c4", "EmptyEmb case", """{"a":5}""", expected: null)
        ];

        IReadOnlyList<NeuronScenario> result = sut.Deduplicate(candidates, existing);

        result.Select(s => s.Id).Should().Equal("c2", "c4");

        // Second call with same existing ID hits embedding cache
        IReadOnlyList<NeuronScenario> secondResult = sut.Deduplicate([MakeScenario("c5", "NearDup again", """{"a":6}""")], existing);
        secondResult.Should().BeEmpty();
        embedder.Verify(e => e.EmbedAsync(It.Is<string>(t => t.StartsWith("Existing")), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Deduplicate_ExistingEmbeddingsEmpty_FallsBackToHashOnly()
    {
        Mock<IVectorEmbedder> embedder = new();
        embedder.Setup(e => e.EmbedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        VectorSemanticDeduplicator sut = new(embedder.Object, new ProliferationOptions(), new InputHashDeduplicator());
        List<NeuronScenario> existing = [MakeScenario("e1", "Existing", """{"a":1}""")];
        List<NeuronScenario> candidates = [MakeScenario("c1", "Candidate", """{"a":2}""")];

        IReadOnlyList<NeuronScenario> result = sut.Deduplicate(candidates, existing);

        result.Should().ContainSingle(s => s.Id == "c1");
    }

    [Fact]
    public void Deduplicate_AllFilteredByHash_SkipsSemanticPass()
    {
        Mock<IVectorEmbedder> embedder = new();
        VectorSemanticDeduplicator sut = new(embedder.Object, new ProliferationOptions(), new InputHashDeduplicator());
        NeuronScenario same = MakeScenario("s1", "Same", """{"a":1}""");

        IReadOnlyList<NeuronScenario> result = sut.Deduplicate([same], [same]);

        result.Should().BeEmpty();
        embedder.Verify(e => e.EmbedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void CosineSimilarity_EdgeCases_ReturnExpectedValues()
    {
        VectorSemanticDeduplicator.CosineSimilarity([], []).Should().Be(0);
        VectorSemanticDeduplicator.CosineSimilarity([1f], [1f, 2f]).Should().Be(0);
        VectorSemanticDeduplicator.CosineSimilarity([0f, 0f], [1f, 0f]).Should().Be(0);
        VectorSemanticDeduplicator.CosineSimilarity([1f, 0f], [0f, 1f]).Should().Be(0);
        VectorSemanticDeduplicator.CosineSimilarity([1f, 2f], [1f, 2f]).Should().BeApproximately(1.0, 1e-6);
    }
}
