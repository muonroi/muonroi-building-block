using Muonroi.Experience.Runtime.Interception;

namespace Muonroi.Experience.Runtime.Tests;

public sealed class DefaultExperienceInterceptorTests
{
    private static NeuronExperience MakeExperience(
        string trigger = "null ref on cache",
        string solution = "check cache key before lookup") => new()
    {
        Id = Guid.NewGuid().ToString(),
        Trigger = trigger,
        Question = "Why did lookup fail?",
        Reasoning = ["key was missing"],
        Solution = solution,
        Tier = ExperienceTier.Behavioral,
        Confidence = 0.8f,
        CreatedFrom = "interceptor-test",
        CreatedAt = DateTimeOffset.UtcNow
    };

    [Fact]
    public void Constructor_NullStore_ThrowsMArgumentException()
    {
        Action act = () => _ = new DefaultExperienceInterceptor(null!);

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public async Task InterceptAsync_NoResults_ReturnsEmpty()
    {
        var storeMock = new Mock<IExperienceStore>();
        storeMock
            .Setup(s => s.FindRelevantAsync("Edit foo.cs", 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var interceptor = new DefaultExperienceInterceptor(storeMock.Object);

        string result = await interceptor.InterceptAsync("Edit", "foo.cs");

        result.Should().BeEmpty();
        storeMock.Verify(s => s.FindRelevantAsync("Edit foo.cs", 3, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task InterceptAsync_LowRelevanceScore_ReturnsEmpty()
    {
        var storeMock = new Mock<IExperienceStore>();
        storeMock
            .Setup(s => s.FindRelevantAsync(It.IsAny<string>(), 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ExperienceSearchResult(MakeExperience(), 0.49f)]);

        var interceptor = new DefaultExperienceInterceptor(storeMock.Object);

        string result = await interceptor.InterceptAsync("Bash", "dotnet build");

        result.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0.5f)]
    [InlineData(0.79f)]
    public async Task InterceptAsync_MediumRelevanceScore_ReturnsCondensedHint(float score)
    {
        NeuronExperience exp = MakeExperience(trigger: "stale lock file", solution: "delete lock");
        var storeMock = new Mock<IExperienceStore>();
        storeMock
            .Setup(s => s.FindRelevantAsync(It.IsAny<string>(), 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ExperienceSearchResult(exp, score)]);

        var interceptor = new DefaultExperienceInterceptor(storeMock.Object);

        string result = await interceptor.InterceptAsync("Bash", "git commit");

        result.Should().Be("[Hint] stale lock file");
    }

    [Theory]
    [InlineData(0.8f)]
    [InlineData(0.95f)]
    public async Task InterceptAsync_HighRelevanceScore_ReturnsFullExperienceBlock(float score)
    {
        NeuronExperience exp = MakeExperience(trigger: "migration drift", solution: "run ef migrations add");
        var storeMock = new Mock<IExperienceStore>();
        storeMock
            .Setup(s => s.FindRelevantAsync(It.IsAny<string>(), 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ExperienceSearchResult(exp, score)]);

        var interceptor = new DefaultExperienceInterceptor(storeMock.Object);

        string result = await interceptor.InterceptAsync("Bash", "dotnet ef");

        result.Should().Be("[Experience] migration drift: run ef migrations add");
    }

    [Fact]
    public async Task InterceptAsync_OperationCanceled_ReturnsEmpty()
    {
        var storeMock = new Mock<IExperienceStore>();
        storeMock
            .Setup(s => s.FindRelevantAsync(It.IsAny<string>(), 3, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var interceptor = new DefaultExperienceInterceptor(storeMock.Object);

        string result = await interceptor.InterceptAsync("Read", "Program.cs");

        result.Should().BeEmpty();
    }
}
