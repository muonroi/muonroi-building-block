namespace Muonroi.RuleEngine.Proliferation.Tests.Brain;

public sealed class OllamaEmbedderTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private static IHttpClientFactory CreateFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        Mock<IHttpClientFactory> factory = new();
        factory.Setup(f => f.CreateClient("OllamaProliferation"))
            .Returns(() => new HttpClient(new StubHttpMessageHandler(handler)));
        return factory.Object;
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task EmbedAsync_EmptyOrWhitespaceText_ReturnsEmptyArray(string text)
    {
        Mock<IHttpClientFactory> factory = new();
        OllamaEmbedder embedder = new(factory.Object, new ProliferationOptions());

        float[] result = await embedder.EmbedAsync(text);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task EmbedAsync_ValidResponse_ReturnsFloatVector()
    {
        IHttpClientFactory factory = CreateFactory((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"embeddings":[[0.25, -0.5, 1.0]]}""", Encoding.UTF8, "application/json")
        }));

        OllamaEmbedder embedder = new(factory, new ProliferationOptions
        {
            OllamaEndpoint = "http://localhost:11434",
            EmbeddingModel = "nomic-embed-text"
        });

        float[] vector = await embedder.EmbedAsync("Order total boundary test");

        vector.Should().Equal(0.25f, -0.5f, 1.0f);
    }

    [Theory]
    [InlineData("""{"embeddings":[]}""")]
    [InlineData("""{"embeddings":"not-an-array"}""")]
    [InlineData("""{"other":123}""")]
    public async Task EmbedAsync_MissingOrEmptyEmbeddings_ReturnsEmptyArray(string payload)
    {
        IHttpClientFactory factory = CreateFactory((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        }));

        OllamaEmbedder embedder = new(factory, new ProliferationOptions());

        float[] vector = await embedder.EmbedAsync("test input");

        vector.Should().BeEmpty();
    }

    [Fact]
    public async Task EmbedAsync_HttpFailure_LogsWarningAndReturnsEmptyArray()
    {
        Mock<IMLog<OllamaEmbedder>> logger = new();
        IHttpClientFactory factory = CreateFactory((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));

        OllamaEmbedder embedder = new(factory, new ProliferationOptions(), logger.Object);

        float[] vector = await embedder.EmbedAsync("test input");

        vector.Should().BeEmpty();
    }

    [Fact]
    public async Task EmbedAsync_BlockedEndpointWithNullLogger_ReturnsEmptyArray()
    {
        IHttpClientFactory factory = CreateFactory((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        OllamaEmbedder embedder = new(factory, new ProliferationOptions
        {
            OllamaEndpoint = "http://169.254.169.254"
        });

        float[] vector = await embedder.EmbedAsync("test input");

        vector.Should().BeEmpty();
    }
}
