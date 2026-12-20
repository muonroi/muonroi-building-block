using Muonroi.Logging.Abstractions;

namespace Muonroi.Experience.Runtime.Tests;

[Trait("Category", "Extraction")]
public sealed class ExperienceBrainExtendedTests
{
    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private static ExperienceBrainOptions MakeOptions(string apiKey = "test-key", int timeoutSeconds = 30) => new()
    {
        ClaudeEndpoint = "https://api.anthropic.com/",
        ClaudeApiKey = apiKey,
        ClaudeModel = "claude-haiku-4-5-20251001",
        OllamaEndpoint = "http://127.0.0.1:11434/",
        OllamaPrimaryModel = "qwen2.5-coder:14b",
        AiTimeoutSeconds = timeoutSeconds,
        MaxTokens = 800,
        Temperature = 0.3f
    };

    private static IHttpClientFactory MakeFactory(HttpMessageHandler handler, string clientName)
    {
        var httpClient = new HttpClient(handler);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient(clientName)).Returns(httpClient);
        return factoryMock.Object;
    }

    private static string WrapClaudeText(string text) =>
        $$"""{"content":[{"type":"text","text":{{JsonSerializer.Serialize(text)}}}]}""";

    private const string ValidExperienceJson =
        """{"trigger":"edit failed","question":"why?","reasoning":["locked"," ",null],"solution":"unlock first"}""";

    // =========================================================================
    // ClaudeExperienceBrain.ExtractAsync
    // =========================================================================

    [Fact]
    public async Task Claude_ExtractAsync_NoApiKeyAndNoReasoningArray_ParsesAndOmitsApiKeyHeader()
    {
        bool? hadApiKeyHeader = null;
        const string inner = """{"trigger":"t","question":"q","reasoning":"not-an-array","solution":"s"}""";
        var handler = new DelegateHttpMessageHandler((req, _) =>
        {
            hadApiKeyHeader = req.Headers.Contains("x-api-key");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(WrapClaudeText(inner), Encoding.UTF8, "application/json")
            });
        });

        var brain = new ClaudeExperienceBrain(
            MakeFactory(handler, "ClaudeExperienceBrain"),
            MakeOptions(apiKey: ""),
            Mock.Of<IMLog<ClaudeExperienceBrain>>());

        List<NeuronExperience> result = (await brain.ExtractAsync("log")).ToList();

        hadApiKeyHeader.Should().BeFalse();
        result.Should().ContainSingle();
        result[0].Reasoning.Should().BeEmpty();
    }

    [Fact]
    public async Task Claude_ExtractAsync_ReasoningArrayFiltersNullAndWhitespace()
    {
        var handler = new FakeHttpMessageHandler(WrapClaudeText(ValidExperienceJson), HttpStatusCode.OK);
        var brain = new ClaudeExperienceBrain(MakeFactory(handler, "ClaudeExperienceBrain"), MakeOptions());

        NeuronExperience exp = (await brain.ExtractAsync("log")).Single();

        exp.Reasoning.Should().Equal("locked");
    }

    [Theory]
    [InlineData("""{"id":"no-content"}""", true)]
    [InlineData("""{"id":"no-content"}""", false)]
    [InlineData("""{"content":[]}""", true)]
    [InlineData("""{"content":[{"type":"tool_use"}]}""", true)]
    [InlineData("""{"content":[{"type":"tool_use"}]}""", false)]
    [InlineData("""{"content":[{"type":"text","text":"   "}]}""", true)]
    [InlineData("""{"content":[{"type":"text","text":"{\"trigger\":\"\",\"question\":\"q\",\"solution\":\"s\"}"}]}""", true)]
    [InlineData("""{"content":[{"type":"text","text":"{\"trigger\":\"t\",\"question\":\"\",\"solution\":\"s\"}"}]}""", false)]
    [InlineData("""{"content":[{"type":"text","text":"{\"trigger\":\"t\",\"question\":\"q\",\"solution\":\"\"}"}]}""", true)]
    [InlineData("""{"content":[{"type":"text","text":"{\"other\":1}"}]}""", true)]
    [InlineData("""{"content":[{"type":"text","text":"bad-json"}]}""", true)]
    public async Task Claude_ExtractAsync_InvalidOrMissingFields_ReturnsEmpty(string body, bool withLogger)
    {
        var handler = new FakeHttpMessageHandler(body, HttpStatusCode.OK);
        var log = withLogger ? Mock.Of<IMLog<ClaudeExperienceBrain>>() : null;
        var brain = new ClaudeExperienceBrain(MakeFactory(handler, "ClaudeExperienceBrain"), MakeOptions(), log);

        IEnumerable<NeuronExperience> result = await brain.ExtractAsync("log");

        result.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Claude_ExtractAsync_HttpError_ReturnsEmpty(bool withLogger)
    {
        var handler = new FakeHttpMessageHandler("server error", HttpStatusCode.InternalServerError);
        var log = withLogger ? Mock.Of<IMLog<ClaudeExperienceBrain>>() : null;
        var brain = new ClaudeExperienceBrain(MakeFactory(handler, "ClaudeExperienceBrain"), MakeOptions(), log);

        IEnumerable<NeuronExperience> result = await brain.ExtractAsync("log");

        result.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Claude_ExtractAsync_Timeout_ReturnsEmpty(bool withLogger)
    {
        var handler = new DelegateHttpMessageHandler((_, _) => throw new TaskCanceledException("timeout"));
        var log = withLogger ? Mock.Of<IMLog<ClaudeExperienceBrain>>() : null;
        var brain = new ClaudeExperienceBrain(MakeFactory(handler, "ClaudeExperienceBrain"), MakeOptions(), log);

        IEnumerable<NeuronExperience> result = await brain.ExtractAsync("log", CancellationToken.None);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task Claude_ExtractAsync_CallerCancelled_ReturnsEmpty()
    {
        var handler = new DelegateHttpMessageHandler((_, ct) => throw new OperationCanceledException(ct));
        var brain = new ClaudeExperienceBrain(
            MakeFactory(handler, "ClaudeExperienceBrain"),
            MakeOptions(),
            Mock.Of<IMLog<ClaudeExperienceBrain>>());

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        IEnumerable<NeuronExperience> result = await brain.ExtractAsync("log", cts.Token);

        result.Should().BeEmpty();
    }

    // =========================================================================
    // ClaudeExperienceBrain.AbstractAsync
    // =========================================================================

    [Theory]
    [InlineData("secret-key")]
    [InlineData("")]
    public async Task Claude_AbstractAsync_ValidResponse_ReturnsPrinciple(string apiKey)
    {
        var handler = new FakeHttpMessageHandler(WrapClaudeText(ValidExperienceJson), HttpStatusCode.OK);
        var brain = new ClaudeExperienceBrain(
            MakeFactory(handler, "ClaudeExperienceBrain"),
            MakeOptions(apiKey: apiKey),
            Mock.Of<IMLog<ClaudeExperienceBrain>>());

        NeuronExperience result = await brain.AbstractAsync("prompt");

        result.Trigger.Should().Be("edit failed");
        result.Solution.Should().Be("unlock first");
        result.CreatedFrom.Should().Be("claude-brain");
    }

    [Theory]
    [InlineData("""{"id":"no-content"}""", "*no content*")]
    [InlineData("""{"content":[]}""", "*no content*")]
    [InlineData("""{"content":[{"type":"tool_use"}]}""", "*no text*")]
    [InlineData("""{"content":[{"type":"text","text":"   "}]}""", "*empty text*")]
    [InlineData("""{"content":[{"type":"text","text":"not-json"}]}""", "*could not parse*")]
    public async Task Claude_AbstractAsync_MalformedResponse_ThrowsMInternalException(string body, string expectedMessage)
    {
        var handler = new FakeHttpMessageHandler(body, HttpStatusCode.OK);
        var brain = new ClaudeExperienceBrain(MakeFactory(handler, "ClaudeExperienceBrain"), MakeOptions());

        Func<Task> act = () => brain.AbstractAsync("prompt");

        await act.Should().ThrowAsync<MInternalException>().WithMessage(expectedMessage);
    }

    [Fact]
    public async Task Claude_AbstractAsync_HttpError_ThrowsMInternalException()
    {
        var handler = new FakeHttpMessageHandler("bad gateway", HttpStatusCode.BadGateway);
        var brain = new ClaudeExperienceBrain(MakeFactory(handler, "ClaudeExperienceBrain"), MakeOptions());

        Func<Task> act = () => brain.AbstractAsync("prompt");

        await act.Should().ThrowAsync<MInternalException>().WithMessage("*AbstractAsync failed*");
    }

    [Fact]
    public async Task Claude_AbstractAsync_Timeout_ThrowsMInternalException()
    {
        var handler = new DelegateHttpMessageHandler((_, _) => throw new TaskCanceledException("timeout"));
        var brain = new ClaudeExperienceBrain(MakeFactory(handler, "ClaudeExperienceBrain"), MakeOptions());

        Func<Task> act = () => brain.AbstractAsync("prompt", CancellationToken.None);

        await act.Should().ThrowAsync<MInternalException>().WithMessage("*timed out*");
    }

    [Fact]
    public async Task Claude_AbstractAsync_CallerCancelled_ThrowsMInternalException()
    {
        var handler = new DelegateHttpMessageHandler((_, ct) => throw new OperationCanceledException(ct));
        var brain = new ClaudeExperienceBrain(MakeFactory(handler, "ClaudeExperienceBrain"), MakeOptions());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Func<Task> act = () => brain.AbstractAsync("prompt", cts.Token);

        await act.Should().ThrowAsync<MInternalException>().WithMessage("*AbstractAsync failed*");
    }

    // =========================================================================
    // OllamaExperienceBrain.ExtractAsync
    // =========================================================================

    [Fact]
    public async Task Ollama_ExtractAsync_HandlesBlankMalformedNullAndMissingFieldsInStream()
    {
        string ndjson = string.Join("\n",
            "",
            "not-valid-json-chunk",
            """{"done":false}""",
            """{"response":null,"done":false}""",
            $$"""{"response":{{JsonSerializer.Serialize(ValidExperienceJson)}},"done":false}""",
            """{"response":"","done":true}""",
            """{"response":"ignored-after-done","done":false}""");

        var handler = new FakeHttpMessageHandler(ndjson, HttpStatusCode.OK);
        var brain = new OllamaExperienceBrain(
            MakeFactory(handler, "OllamaExperienceBrain"),
            MakeOptions(),
            Mock.Of<IMLog<OllamaExperienceBrain>>());

        NeuronExperience exp = (await brain.ExtractAsync("log")).Single();

        exp.Trigger.Should().Be("edit failed");
        exp.Reasoning.Should().Equal("locked");
        exp.CreatedFrom.Should().Be("ollama-brain");
    }

    [Theory]
    [InlineData("""{"trigger":"","question":"q","solution":"s"}""", true)]
    [InlineData("""{"trigger":"t","question":"","solution":"s"}""", false)]
    [InlineData("""{"trigger":"t","question":"q","solution":""}""", true)]
    [InlineData("""{"other":1}""", true)]
    [InlineData("invalid-json", true)]
    [InlineData("invalid-json", false)]
    public async Task Ollama_ExtractAsync_InvalidOrMissingFields_ReturnsEmpty(string innerJson, bool withLogger)
    {
        string ndjson = $$"""{"response":{{JsonSerializer.Serialize(innerJson)}},"done":true}""" + "\n";
        var handler = new FakeHttpMessageHandler(ndjson, HttpStatusCode.OK);
        var log = withLogger ? Mock.Of<IMLog<OllamaExperienceBrain>>() : null;
        var brain = new OllamaExperienceBrain(MakeFactory(handler, "OllamaExperienceBrain"), MakeOptions(), log);

        IEnumerable<NeuronExperience> result = await brain.ExtractAsync("log");

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task Ollama_ExtractAsync_NonArrayReasoning_ReturnsEmptyReasoningArray()
    {
        const string inner = """{"trigger":"t","question":"q","reasoning":123,"solution":"s"}""";
        string ndjson = $$"""{"response":{{JsonSerializer.Serialize(inner)}},"done":true}""" + "\n";
        var handler = new FakeHttpMessageHandler(ndjson, HttpStatusCode.OK);
        var brain = new OllamaExperienceBrain(MakeFactory(handler, "OllamaExperienceBrain"), MakeOptions());

        NeuronExperience exp = (await brain.ExtractAsync("log")).Single();

        exp.Reasoning.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ollama_ExtractAsync_HttpError_ReturnsEmpty(bool withLogger)
    {
        var handler = new FakeHttpMessageHandler("err", HttpStatusCode.InternalServerError);
        var log = withLogger ? Mock.Of<IMLog<OllamaExperienceBrain>>() : null;
        var brain = new OllamaExperienceBrain(MakeFactory(handler, "OllamaExperienceBrain"), MakeOptions(), log);

        IEnumerable<NeuronExperience> result = await brain.ExtractAsync("log");

        result.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ollama_ExtractAsync_Timeout_ReturnsEmpty(bool withLogger)
    {
        var handler = new DelegateHttpMessageHandler((_, _) => throw new TaskCanceledException("timeout"));
        var log = withLogger ? Mock.Of<IMLog<OllamaExperienceBrain>>() : null;
        var brain = new OllamaExperienceBrain(MakeFactory(handler, "OllamaExperienceBrain"), MakeOptions(), log);

        IEnumerable<NeuronExperience> result = await brain.ExtractAsync("log", CancellationToken.None);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task Ollama_ExtractAsync_CallerCancelled_ReturnsEmpty()
    {
        var handler = new DelegateHttpMessageHandler((_, ct) => throw new OperationCanceledException(ct));
        var brain = new OllamaExperienceBrain(
            MakeFactory(handler, "OllamaExperienceBrain"),
            MakeOptions(),
            Mock.Of<IMLog<OllamaExperienceBrain>>());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        IEnumerable<NeuronExperience> result = await brain.ExtractAsync("log", cts.Token);

        result.Should().BeEmpty();
    }

    // =========================================================================
    // OllamaExperienceBrain.AbstractAsync
    // =========================================================================

    [Fact]
    public async Task Ollama_AbstractAsync_ValidNdjsonStream_ReturnsPrinciple()
    {
        string ndjson = string.Join("\n",
            "",
            "corrupt-chunk",
            """{"done":false}""",
            """{"response":null,"done":false}""",
            $$"""{"response":{{JsonSerializer.Serialize(ValidExperienceJson)}},"done":false}""",
            """{"response":"","done":true}""");

        var handler = new FakeHttpMessageHandler(ndjson, HttpStatusCode.OK);
        var brain = new OllamaExperienceBrain(
            MakeFactory(handler, "OllamaExperienceBrain"),
            MakeOptions(),
            Mock.Of<IMLog<OllamaExperienceBrain>>());

        NeuronExperience result = await brain.AbstractAsync("prompt");

        result.Trigger.Should().Be("edit failed");
        result.Solution.Should().Be("unlock first");
        result.CreatedFrom.Should().Be("ollama-brain");
    }

    [Fact]
    public async Task Ollama_AbstractAsync_StreamWithoutDoneTrue_ParsesAccumulatedResult()
    {
        string ndjson = $$"""{"response":{{JsonSerializer.Serialize(ValidExperienceJson)}},"done":false}""";
        var handler = new FakeHttpMessageHandler(ndjson, HttpStatusCode.OK);
        var brain = new OllamaExperienceBrain(MakeFactory(handler, "OllamaExperienceBrain"), MakeOptions());

        NeuronExperience result = await brain.AbstractAsync("prompt");

        result.Trigger.Should().Be("edit failed");
    }

    [Theory]
    [InlineData("""{"response":"   ","done":true}""", "*empty response*")]
    [InlineData("""{"response":"not-json","done":true}""", "*could not parse*")]
    public async Task Ollama_AbstractAsync_EmptyOrInvalidPayload_ThrowsMInternalException(string ndjson, string expectedMessage)
    {
        var handler = new FakeHttpMessageHandler(ndjson, HttpStatusCode.OK);
        var brain = new OllamaExperienceBrain(MakeFactory(handler, "OllamaExperienceBrain"), MakeOptions());

        Func<Task> act = () => brain.AbstractAsync("prompt");

        await act.Should().ThrowAsync<MInternalException>().WithMessage(expectedMessage);
    }

    [Fact]
    public async Task Ollama_AbstractAsync_HttpError_ThrowsMInternalException()
    {
        var handler = new FakeHttpMessageHandler("err", HttpStatusCode.ServiceUnavailable);
        var brain = new OllamaExperienceBrain(MakeFactory(handler, "OllamaExperienceBrain"), MakeOptions());

        Func<Task> act = () => brain.AbstractAsync("prompt");

        await act.Should().ThrowAsync<MInternalException>().WithMessage("*AbstractAsync failed*");
    }

    [Fact]
    public async Task Ollama_AbstractAsync_Timeout_ThrowsMInternalException()
    {
        var handler = new DelegateHttpMessageHandler((_, _) => throw new TaskCanceledException("timeout"));
        var brain = new OllamaExperienceBrain(MakeFactory(handler, "OllamaExperienceBrain"), MakeOptions());

        Func<Task> act = () => brain.AbstractAsync("prompt", CancellationToken.None);

        await act.Should().ThrowAsync<MInternalException>().WithMessage("*timed out*");
    }

    [Fact]
    public async Task Ollama_AbstractAsync_CallerCancelled_ThrowsMInternalException()
    {
        var handler = new DelegateHttpMessageHandler((_, ct) => throw new OperationCanceledException(ct));
        var brain = new OllamaExperienceBrain(MakeFactory(handler, "OllamaExperienceBrain"), MakeOptions());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Func<Task> act = () => brain.AbstractAsync("prompt", cts.Token);

        await act.Should().ThrowAsync<MInternalException>().WithMessage("*AbstractAsync failed*");
    }

    // =========================================================================
    // CompositeExperienceBrain — logger branches + AbstractAsync
    // =========================================================================

    [Fact]
    public async Task Composite_ExtractAsync_WithLogger_CoversAllFallbackLogPaths()
    {
        var primaryMock = new Mock<IExperienceBrain>();
        var fallbackMock = new Mock<IExperienceBrain>();
        var logMock = new Mock<IMLog<CompositeExperienceBrain>>();
        var composite = new CompositeExperienceBrain(primaryMock.Object, fallbackMock.Object, logMock.Object);

        // Path 1: primary returns empty
        primaryMock.Setup(b => b.ExtractAsync("empty", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        fallbackMock.Setup(b => b.ExtractAsync("empty", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        (await composite.ExtractAsync("empty")).Should().BeEmpty();

        // Path 2: primary throws, fallback throws
        primaryMock.Setup(b => b.ExtractAsync("throw", It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("p"));
        fallbackMock.Setup(b => b.ExtractAsync("throw", It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("f"));
        (await composite.ExtractAsync("throw")).Should().BeEmpty();
    }

    [Fact]
    public async Task Composite_AbstractAsync_PrimarySucceeds_ReturnsPrimaryWithoutCallingFallback()
    {
        var expected = new NeuronExperience
        {
            Id = Guid.NewGuid().ToString(),
            Trigger = "t",
            Question = "q",
            Reasoning = [],
            Solution = "s",
            CreatedFrom = "primary",
            CreatedAt = DateTimeOffset.UtcNow
        };

        var primaryMock = new Mock<IExperienceBrain>();
        var fallbackMock = new Mock<IExperienceBrain>();
        primaryMock.Setup(b => b.AbstractAsync("prompt", It.IsAny<CancellationToken>())).ReturnsAsync(expected);

        var composite = new CompositeExperienceBrain(primaryMock.Object, fallbackMock.Object);

        NeuronExperience result = await composite.AbstractAsync("prompt");

        result.Should().Be(expected);
        fallbackMock.Verify(b => b.AbstractAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Composite_AbstractAsync_PrimaryThrows_FallsBackToSecondary(bool withLogger)
    {
        var fallbackResult = new NeuronExperience
        {
            Id = Guid.NewGuid().ToString(),
            Trigger = "t",
            Question = "q",
            Reasoning = [],
            Solution = "fallback-s",
            CreatedFrom = "fallback",
            CreatedAt = DateTimeOffset.UtcNow
        };

        var primaryMock = new Mock<IExperienceBrain>();
        var fallbackMock = new Mock<IExperienceBrain>();
        primaryMock.Setup(b => b.AbstractAsync("prompt", It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("primary down"));
        fallbackMock.Setup(b => b.AbstractAsync("prompt", It.IsAny<CancellationToken>())).ReturnsAsync(fallbackResult);

        var log = withLogger ? Mock.Of<IMLog<CompositeExperienceBrain>>() : null;
        var composite = new CompositeExperienceBrain(primaryMock.Object, fallbackMock.Object, log);

        NeuronExperience result = await composite.AbstractAsync("prompt");

        result.Should().Be(fallbackResult);
        fallbackMock.Verify(b => b.AbstractAsync("prompt", It.IsAny<CancellationToken>()), Times.Once);
    }
}
