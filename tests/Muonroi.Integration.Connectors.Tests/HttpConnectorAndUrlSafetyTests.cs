using Muonroi.Core.Abstractions.Exceptions;

namespace Muonroi.Integration.Connectors.Tests;

public class HttpConnectorAndUrlSafetyTests
{
    private sealed class InspectingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn)
        : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }
        public string? LastContentType { get; private set; }
        public Dictionary<string, string[]> CapturedClientHeaders { get; } = new(StringComparer.OrdinalIgnoreCase);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            foreach (KeyValuePair<string, IEnumerable<string>> h in request.Headers)
            {
                CapturedClientHeaders[h.Key] = h.Value.ToArray();
            }

            if (request.Content is not null)
            {
                LastBody = await request.Content.ReadAsStringAsync(cancellationToken);
                LastContentType = request.Content.Headers.ContentType?.MediaType;
            }

            return await fn(request, cancellationToken);
        }
    }

    private static (HttpConnector connector, InspectingHandler handler, HttpClient client) Create(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn)
    {
        InspectingHandler handler = new(fn);
        HttpClient client = new(handler);
        FakeHttpClientFactory factory = new(client);
        HttpConnector connector = new(factory, NullLogger<HttpConnector>.Instance);
        return (connector, handler, client);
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

    // ---------------------------------------------------------------------------
    // UrlSafetyValidator tests — cover every IP range & branch
    // ---------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task UrlSafetyValidator_NullOrWhitespace_ThrowsMInternalException(string? url)
    {
        Func<Task> act = () => UrlSafetyValidator.ValidateAsync(url);
        await act.Should().ThrowAsync<MInternalException>();
    }

    [Fact]
    public async Task UrlSafetyValidator_InvalidRelativeUri_ThrowsMArgumentException()
    {
        Func<Task> act = () => UrlSafetyValidator.ValidateAsync("/relative/path");
        await act.Should().ThrowAsync<MArgumentException>();
    }

    [Theory]
    [InlineData("ftp://8.8.8.8/file")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ws://8.8.8.8/socket")]
    public async Task UrlSafetyValidator_DisallowedScheme_ThrowsMInternalException(string url)
    {
        Func<Task> act = () => UrlSafetyValidator.ValidateAsync(url);
        await act.Should().ThrowAsync<MInternalException>();
    }

    [Theory]
    [InlineData("http://127.0.0.1/admin")]
    [InlineData("https://127.255.0.1/admin")]
    [InlineData("http://[::1]/admin")]
    [InlineData("http://[::ffff:127.0.0.1]/admin")]
    [InlineData("http://[::ffff:10.0.0.1]/admin")]
    [InlineData("http://[fe80::1]/meta")]
    [InlineData("http://10.0.0.1/internal")]
    [InlineData("http://172.16.0.1/internal")]
    [InlineData("http://172.31.255.254/internal")]
    [InlineData("http://192.168.1.1/router")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://localhost/local")]
    public async Task UrlSafetyValidator_BlockedAddresses_ThrowMInternalException(string url)
    {
        Func<Task> act = () => UrlSafetyValidator.ValidateAsync(url);
        await act.Should().ThrowAsync<MInternalException>();
    }

    [Theory]
    [InlineData("http://8.8.8.8/ok")]
    [InlineData("https://1.1.1.1/ok")]
    [InlineData("https://[::ffff:8.8.8.8]/ok")]
    [InlineData("https://[2001:4860:4860::8888]/ok")]
    [InlineData("http://172.15.0.1/ok")]
    [InlineData("http://172.32.0.1/ok")]
    [InlineData("http://192.167.1.1/ok")]
    [InlineData("http://169.253.1.1/ok")]
    [InlineData("https://nonexistent.invalid.muonroi.test/path")]
    public async Task UrlSafetyValidator_AllowedOrUnresolvableAddresses_Succeed(string url)
    {
        Func<Task> act = () => UrlSafetyValidator.ValidateAsync(url);
        await act.Should().NotThrowAsync();
    }

    // ---------------------------------------------------------------------------
    // HttpConnector metadata & schema
    // ---------------------------------------------------------------------------

    [Fact]
    public void Metadata_And_ConfigSchema_ArePopulated()
    {
        (HttpConnector connector, _, _) = Create((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        ConnectorMetadata meta = connector.Metadata;
        meta.Type.Should().Be("http");
        meta.DisplayName.Should().Be("HTTP / REST API");
        meta.Category.Should().Be("API");
        meta.IconSvg.Should().NotBeNullOrWhiteSpace();
        meta.Description.Should().NotBeNullOrWhiteSpace();
        meta.RequiresCredentials.Should().BeFalse();

        JsonElement schema = connector.GetConfigSchema();
        schema.GetProperty("type").GetString().Should().Be("object");
        schema.GetProperty("properties").TryGetProperty("url", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("responseMapping", out _).Should().BeTrue();
    }

    // ---------------------------------------------------------------------------
    // HttpConnector ExecuteAsync — headers, auth, body, timeout, mapping, errors
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task ExecuteAsync_NullUrl_ThrowsMArgumentException()
    {
        (HttpConnector connector, _, _) = Create((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        Func<Task> act = () => connector.ExecuteAsync(
            CreateContext("""{"url":null}"""),
            CancellationToken.None);

        await act.Should().ThrowAsync<MArgumentException>();
    }

    [Fact]
    public async Task ExecuteAsync_WithDefaultsAndApiKeyHeaderAndFullResponseMapping_MapsAllJsonTypes()
    {
        string responseJson = """
            {
              "strVal": "hello",
              "intVal": 42,
              "dblVal": 3.14,
              "trueVal": true,
              "falseVal": false,
              "nullVal": null,
              "objVal": { "nested": 1 },
              "sameName": "mapped-by-prop-name"
            }
            """;

        (HttpConnector connector, InspectingHandler handler, HttpClient client) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            }));

        string configJson = """
            {
              "url": "https://8.8.8.8/api/items",
              "headers": {
                "X-Custom": "val1",
                "X-Trace": "trace-9"
              },
              "timeout": 15,
              "responseMapping": {
                "outStr": "strVal",
                "outInt": "intVal",
                "outDbl": "dblVal",
                "outTrue": "trueVal",
                "outFalse": "falseVal",
                "outNull": "nullVal",
                "outObj": "objVal",
                "sameName": null,
                "missingKey": "doesNotExist"
              }
            }
            """;

        ConnectorContext ctx = CreateContext(
            configJson,
            new Dictionary<string, string>
            {
                ["apiKey"] = "secret-key",
                ["apiKeyHeader"] = "X-Api-Key"
            });

        ConnectorResult result = await connector.ExecuteAsync(ctx, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.StatusCode.Should().Be(200);
        client.Timeout.Should().Be(TimeSpan.FromSeconds(15));
        handler.LastRequest!.Method.Should().Be(HttpMethod.Get);
        handler.CapturedClientHeaders["X-Custom"].Should().Contain("val1");
        handler.CapturedClientHeaders["X-Api-Key"].Should().Contain("secret-key");

        result.OutputFacts["httpStatusCode"].Should().Be(200);
        result.OutputFacts["httpSuccess"].Should().Be(true);
        result.OutputFacts["outStr"].Should().Be("hello");
        result.OutputFacts["outInt"].Should().Be(42L);
        result.OutputFacts["outDbl"].Should().Be(3.14d);
        result.OutputFacts["outTrue"].Should().Be(true);
        result.OutputFacts["outFalse"].Should().Be(false);
        result.OutputFacts["outNull"].Should().BeNull();
        result.OutputFacts["outObj"].Should().Be("""{ "nested": 1 }""");
        result.OutputFacts["sameName"].Should().Be("mapped-by-prop-name");
        result.OutputFacts.Should().NotContainKey("missingKey");
    }

    [Fact]
    public async Task ExecuteAsync_WithNullMethod_ApiKeyWithoutHeader_AndNonStringBody_UsesDefaults()
    {
        (HttpConnector connector, InspectingHandler handler, _) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("not-json-body")
            }));

        string configJson = """
            {
              "url": "https://8.8.8.8/plain",
              "method": null,
              "body": 123,
              "responseMapping": {
                "a": "a"
              }
            }
            """;

        ConnectorContext ctx = CreateContext(
            configJson,
            new Dictionary<string, string> { ["apiKey"] = "only-key-no-header" });

        ConnectorResult result = await connector.ExecuteAsync(ctx, CancellationToken.None);

        result.Success.Should().BeTrue();
        handler.LastRequest!.Method.Should().Be(HttpMethod.Get);
        handler.LastBody.Should().BeNull();
        result.OutputFacts.Should().NotContainKey("a");
    }

    [Fact]
    public async Task ExecuteAsync_WithBodyAndContentTypeVariants_SendsRequestContent()
    {
        (HttpConnector connector1, InspectingHandler handler1, _) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{}") }));

        ConnectorResult r1 = await connector1.ExecuteAsync(
            CreateContext("""{"url":"https://8.8.8.8/items","method":"POST","body":"<xml/>","contentType":"application/xml"}"""),
            CancellationToken.None);

        r1.Success.Should().BeTrue();
        handler1.LastBody.Should().Be("<xml/>");
        handler1.LastContentType.Should().Be("application/xml");

        // Body with null contentType falls back to application/json
        (HttpConnector connector2, InspectingHandler handler2, _) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") }));

        ConnectorResult r2 = await connector2.ExecuteAsync(
            CreateContext("""{"url":"https://8.8.8.8/items","method":"PUT","body":"hello","contentType":null}"""),
            CancellationToken.None);

        r2.Success.Should().BeTrue();
        handler2.LastContentType.Should().Be("application/json");

        // Body with omitted contentType falls back to application/json
        (HttpConnector connector3, InspectingHandler handler3, _) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") }));

        ConnectorResult r3 = await connector3.ExecuteAsync(
            CreateContext("""{"url":"https://8.8.8.8/items","method":"PATCH","body":"{}"}"""),
            CancellationToken.None);

        r3.Success.Should().BeTrue();
        handler3.LastContentType.Should().Be("application/json");
    }

    [Fact]
    public async Task ExecuteAsync_WhenSendThrows_ReturnsFail()
    {
        (HttpConnector connector, _, _) = Create((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused")));

        ConnectorResult result = await connector.ExecuteAsync(
            CreateContext("""{"url":"https://8.8.8.8/fail"}"""),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("HTTP request failed: connection refused");
    }

    [Fact]
    public async Task ExecuteAsync_WhenNonSuccessWithLongBodyAndMapping_TruncatesErrorAndSkipsMapping()
    {
        string longError = new('E', 700);
        (HttpConnector connector, _, _) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent(longError)
            }));

        ConnectorResult result = await connector.ExecuteAsync(
            CreateContext("""{"url":"https://8.8.8.8/err","responseMapping":{"k":"v"}}"""),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.StatusCode.Should().Be(500);
        result.ErrorMessage.Should().Be($"HTTP 500: {longError[..500]}");
    }

    // ---------------------------------------------------------------------------
    // TestConnectionAsync
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task TestConnectionAsync_CoversSuccessFailureAndException()
    {
        (HttpConnector okConn, _, _) = Create((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        (await okConn.TestConnectionAsync(CreateContext("""{"url":"https://8.8.8.8/health"}"""), CancellationToken.None))
            .Should().BeTrue();

        (HttpConnector failConn, _, _) = Create((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)));
        (await failConn.TestConnectionAsync(CreateContext("""{"url":"https://8.8.8.8/health"}"""), CancellationToken.None))
            .Should().BeFalse();

        // Blocked URL causes ValidateAsync to throw -> TestConnectionAsync catches and returns false
        (await okConn.TestConnectionAsync(CreateContext("""{"url":"http://127.0.0.1/blocked"}"""), CancellationToken.None))
            .Should().BeFalse();
    }

    // ---------------------------------------------------------------------------
    // ReadJsonAsync — covers 200 valid, 200 empty, 200 invalid JSON, 401, 403, 500, network throw
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task ReadJsonAsync_CoversAllResponseAndErrorBranches()
    {
        ConnectorContext ctx = CreateContext("{}", new Dictionary<string, string> { ["authorization"] = "Bearer tok" });

        // 1. Valid JSON
        (HttpConnector okConn, _, _) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            }));
        (JsonDocument? doc1, bool denied1) = await okConn.ReadJsonAsync(ctx, "https://8.8.8.8/data", "GET", null, CancellationToken.None);
        denied1.Should().BeFalse();
        doc1.Should().NotBeNull();
        doc1!.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        doc1.Dispose();

        // 2. Empty / whitespace body on 200
        (HttpConnector emptyConn, _, _) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("   ", Encoding.UTF8, "application/json")
            }));
        (JsonDocument? doc2, bool denied2) = await emptyConn.ReadJsonAsync(ctx, "https://8.8.8.8/empty", "GET", null, CancellationToken.None);
        denied2.Should().BeFalse();
        doc2.Should().BeNull();

        // 3. Invalid JSON on 200
        (HttpConnector badJsonConn, _, _) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{not valid json", Encoding.UTF8, "application/json")
            }));
        (JsonDocument? doc3, bool denied3) = await badJsonConn.ReadJsonAsync(ctx, "https://8.8.8.8/bad", "GET", null, CancellationToken.None);
        denied3.Should().BeFalse();
        doc3.Should().BeNull();

        // 4. 401 Unauthorized -> IsPermissionDenied = true
        (HttpConnector unauthConn, _, _) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("unauth") }));
        (JsonDocument? doc4, bool denied4) = await unauthConn.ReadJsonAsync(ctx, "https://8.8.8.8/401", "GET", null, CancellationToken.None);
        denied4.Should().BeTrue();
        doc4.Should().BeNull();

        // 5. 403 Forbidden -> IsPermissionDenied = true
        (HttpConnector forbidConn, _, _) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("forbid") }));
        (JsonDocument? doc5, bool denied5) = await forbidConn.ReadJsonAsync(ctx, "https://8.8.8.8/403", "GET", null, CancellationToken.None);
        denied5.Should().BeTrue();
        doc5.Should().BeNull();

        // 6. 500 Server Error -> IsPermissionDenied = false
        (HttpConnector errConn, _, _) = Create((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("boom") }));
        (JsonDocument? doc6, bool denied6) = await errConn.ReadJsonAsync(ctx, "https://8.8.8.8/500", "POST", """{"a":1}""", CancellationToken.None);
        denied6.Should().BeFalse();
        doc6.Should().BeNull();

        // 7. SendAsync throws -> IsPermissionDenied = false
        (HttpConnector throwConn, _, _) = Create((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("dns fail")));
        (JsonDocument? doc7, bool denied7) = await throwConn.ReadJsonAsync(ctx, "https://8.8.8.8/err", "GET", null, CancellationToken.None);
        denied7.Should().BeFalse();
        doc7.Should().BeNull();
    }
}
