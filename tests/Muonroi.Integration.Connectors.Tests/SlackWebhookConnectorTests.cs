using Muonroi.Integration.Connectors.Slack;

namespace Muonroi.Integration.Connectors.Tests;

public class SlackWebhookConnectorTests
{
    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            if (request.Content is not null)
            {
                LastBody = await request.Content.ReadAsStringAsync(cancellationToken);
            }

            return await fn(request, cancellationToken);
        }
    }

    private static (SlackWebhookConnector connector, DelegateHandler handler) Create(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn)
    {
        DelegateHandler handler = new(fn);
        HttpClient client = new(handler);
        FakeHttpClientFactory factory = new(client);
        return (new SlackWebhookConnector(factory), handler);
    }

    private static ConnectorContext CreateContext(string configJson, Dictionary<string, string>? credentials = null)
    {
        return new ConnectorContext
        {
            Config = JsonDocument.Parse(configJson),
            InputFacts = new FactBag(),
            Credentials = credentials ?? new Dictionary<string, string>(),
            TenantId = "t1",
            CorrelationId = "c1"
        };
    }

    [Fact]
    public void Metadata_And_ConfigSchema_ArePopulated()
    {
        (SlackWebhookConnector connector, _) = Create((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        ConnectorMetadata meta = connector.Metadata;
        meta.Type.Should().Be("slack");
        meta.DisplayName.Should().Be("Slack Webhook");
        meta.Category.Should().Be("Communication");
        meta.IconSvg.Should().NotBeNullOrWhiteSpace();
        meta.Description.Should().NotBeNullOrWhiteSpace();
        meta.RequiresCredentials.Should().BeTrue();

        JsonElement schema = connector.GetConfigSchema();
        schema.GetProperty("type").GetString().Should().Be("object");
        schema.GetProperty("properties").TryGetProperty("text", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("channel", out _).Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_WithCredentialWebhookAndChannel_SendsPayloadAndReturnsOk()
    {
        (SlackWebhookConnector connector, DelegateHandler handler) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") }));

        ConnectorContext ctx = CreateContext(
            """{"text":"Hello Slack","channel":"#alerts"}""",
            new Dictionary<string, string> { ["webhookUrl"] = "https://hooks.slack.com/services/T1/B1/X1" });

        ConnectorResult result = await connector.ExecuteAsync(ctx, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.StatusCode.Should().Be(200);
        result.OutputFacts["slackSent"].Should().Be(true);
        handler.LastRequest!.RequestUri!.ToString().Should().Be("https://hooks.slack.com/services/T1/B1/X1");
        handler.LastBody.Should().Contain("Hello Slack").And.Contain("#alerts");
    }

    [Fact]
    public async Task ExecuteAsync_WithConfigWebhookFallback_AndOmittedChannelAndNullText_SendsEmptyText()
    {
        (SlackWebhookConnector connector, DelegateHandler handler) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        ConnectorContext ctx = CreateContext(
            """{"webhookUrl":"https://hooks.slack.com/services/T2/B2/X2","text":null}""");

        ConnectorResult result = await connector.ExecuteAsync(ctx, CancellationToken.None);

        result.Success.Should().BeTrue();
        handler.LastBody.Should().Be("""{"text":""}""");
    }

    [Fact]
    public async Task ExecuteAsync_WithConfigWebhook_AndOmittedTextProperty_SendsEmptyText()
    {
        (SlackWebhookConnector connector, DelegateHandler handler) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        ConnectorContext ctx = CreateContext(
            """{"webhookUrl":"https://hooks.slack.com/services/T2/B2/X2","channel":""}""");

        ConnectorResult result = await connector.ExecuteAsync(ctx, CancellationToken.None);

        result.Success.Should().BeTrue();
        handler.LastBody.Should().Be("""{"text":""}""");
    }

    [Theory]
    [InlineData("""{"text":"hi"}""")]
    [InlineData("""{"webhookUrl":null,"text":"hi"}""")]
    [InlineData("""{"webhookUrl":"","text":"hi"}""")]
    public async Task ExecuteAsync_WhenWebhookUrlMissing_ReturnsFail(string configJson)
    {
        (SlackWebhookConnector connector, _) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        ConnectorResult result = await connector.ExecuteAsync(CreateContext(configJson), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("Slack webhook URL is required.");
    }

    [Fact]
    public async Task ExecuteAsync_WhenNonSuccessStatusCode_ReturnsFailWithStatusAndBody()
    {
        (SlackWebhookConnector connector, _) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("invalid_payload")
            }));

        ConnectorContext ctx = CreateContext(
            """{"text":"bad"}""",
            new Dictionary<string, string> { ["webhookUrl"] = "https://hooks.slack.com/services/T1/B1/X1" });

        ConnectorResult result = await connector.ExecuteAsync(ctx, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.StatusCode.Should().Be(400);
        result.ErrorMessage.Should().Contain("Slack API error: invalid_payload");
    }

    [Fact]
    public async Task ExecuteAsync_WhenHttpThrows_ReturnsFailWithExceptionMessage()
    {
        (SlackWebhookConnector connector, _) = Create((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("network down")));

        ConnectorContext ctx = CreateContext(
            """{"text":"hello"}""",
            new Dictionary<string, string> { ["webhookUrl"] = "https://hooks.slack.com/services/T1/B1/X1" });

        ConnectorResult result = await connector.ExecuteAsync(ctx, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Slack error: network down");
    }

    [Theory]
    [InlineData("https://hooks.slack.com/services/T00/B00/XXX", true)]
    [InlineData("https://example.com/webhook", false)]
    [InlineData("not-a-uri", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public async Task TestConnectionAsync_ValidatesSlackWebhookUrl(string? webhookUrl, bool expected)
    {
        (SlackWebhookConnector connector, _) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        Dictionary<string, string> creds = webhookUrl is not null
            ? new Dictionary<string, string> { ["webhookUrl"] = webhookUrl }
            : new Dictionary<string, string>();

        bool actual = await connector.TestConnectionAsync(CreateContext("{}", creds), CancellationToken.None);

        actual.Should().Be(expected);
    }
}
