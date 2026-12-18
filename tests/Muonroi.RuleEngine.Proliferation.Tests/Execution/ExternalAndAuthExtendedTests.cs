namespace Muonroi.RuleEngine.Proliferation.Tests.Execution;

public sealed class ExternalAndAuthExtendedTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => fn(request, cancellationToken);
    }

    private sealed class UnserializableObj
    {
        public UnserializableObj Self => this;
    }

    private static NeuronScenario MakeScenario(string inputJson)
    {
        using JsonDocument doc = JsonDocument.Parse(inputJson);
        return new NeuronScenario
        {
            Id = "ext-1",
            SeedRuleCode = "EXT_WF",
            ScenarioName = "External",
            ProliferationReason = "Test",
            InputFacts = doc.RootElement.Clone(),
            TenantId = "t-1",
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    [Fact]
    public async Task ExternalScenarioExecutor_CoversAllJsonKindsHeadersMappingErrorFallbackAndExceptions()
    {
        ConnectorContext? captured = null;
        Mock<IServiceTaskConnector> connector = new();
        connector.Setup(c => c.ExecuteAsync(It.IsAny<ConnectorContext>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectorContext, CancellationToken>((ctx, _) => captured = ctx)
            .ReturnsAsync(new ConnectorResult
            {
                Success = false,
                OutputFacts = new Dictionary<string, object?>
                {
                    ["result"] = new Dictionary<string, object?>
                    {
                        ["status"] = "FAIL",
                        ["data"] = new UnserializableObj(), // triggers SerializeToJsonElement catch
                        ["err"] = "Custom error from mapping"
                    }
                }
            });

        Mock<IAuthStrategyResolver> authResolver = new();
        authResolver.Setup(a => a.ResolveAsync(It.IsAny<ExternalProjectConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AuthResult { Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer new" } });

        Mock<IMLog<ExternalScenarioExecutor>> logger = new();
        ExternalScenarioExecutor sut = new(connector.Object, authResolver.Object, null, logger.Object);

        ExternalProjectConfig config = new()
        {
            ProjectId = "p1",
            TenantId = "t-1",
            ExecutionEndpointUrl = "https://api.example.com/eval",
            ExecutionHeaders = new Dictionary<string, string> { ["X-Base"] = "1", ["Authorization"] = "Bearer old" },
            ResponseMapping = new ResponseMapping
            {
                SuccessField = "result.status",
                SuccessValue = "OK",
                OutputFieldsPath = "result.data",
                ErrorFieldPath = "result.err"
            }
        };

        NeuronScenario scenario = MakeScenario("""{"str":"hi","intVal":42,"dblVal":3.14,"t":true,"f":false,"n":null,"arr":[1,2]}""");
        ScenarioResult result = await sut.ExecuteAsync(scenario, config);

        result.IsSuccess.Should().BeFalse();
        result.Errors.Should().Equal("Custom error from mapping");
        result.OutputFacts.Should().BeNull();
        captured.Should().NotBeNull();
        captured!.Credentials["Authorization"].Should().Be("Bearer new");
        captured.Credentials["X-Base"].Should().Be("1");
        captured.InputFacts["intVal"].Should().Be(42L);
        captured.InputFacts["dblVal"].Should().Be(3.14);
        captured.InputFacts["t"].Should().Be(true);
        captured.InputFacts["f"].Should().Be(false);
        captured.InputFacts["n"].Should().BeNull();

        // ExtractDotPath non-dict intermediate segment and missing key
        ExternalScenarioExecutor.ExtractDotPath(new Dictionary<string, object?> { ["a"] = "scalar" }, "a.b").Should().BeNull();
        ExternalScenarioExecutor.ExtractDotPath(new Dictionary<string, object?> { ["a"] = new Dictionary<string, object?>() }, "a.missing").Should().BeNull();
    }

    [Fact]
    public async Task ExternalScenarioExecutor_OAuth2UnauthorizedRetryAndDefaultFallbackErrorsAndException()
    {
        int calls = 0;
        Mock<IServiceTaskConnector> connector = new();
        connector.Setup(c => c.ExecuteAsync(It.IsAny<ConnectorContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                calls++;
                return calls == 1
                    ? new ConnectorResult { Success = false, ErrorMessage = "HTTP Unauthorized" }
                    : new ConnectorResult
                    {
                        Success = false,
                        OutputFacts = new Dictionary<string, object?> { ["ok"] = "no" }
                    };
            });

        Mock<IAuthStrategyResolver> authResolver = new();
        authResolver.Setup(a => a.ResolveAsync(It.IsAny<ExternalProjectConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AuthResult { Headers = new Dictionary<string, string>() });

        Mock<IOAuth2TokenProvider> tokenProvider = new();
        Mock<IMLog<ExternalScenarioExecutor>> logger = new();

        ExternalScenarioExecutor sut = new(connector.Object, authResolver.Object, tokenProvider.Object, logger.Object);
        OAuth2Config oauth = new() { TokenEndpoint = "https://auth.example.com/token", ClientId = "c", ClientSecret = "s" };
        ExternalProjectConfig config = new()
        {
            ProjectId = "p2",
            TenantId = "t-1",
            ExecutionEndpointUrl = "https://api.example.com/eval",
            AuthStrategy = AuthStrategy.OAuth2ClientCredentials,
            OAuth2 = oauth,
            ResponseMapping = new ResponseMapping
            {
                SuccessField = "ok",
                SuccessValue = "yes",
                ErrorFieldPath = "missing.err"
            }
        };

        ScenarioResult res = await sut.ExecuteAsync(MakeScenario("{}"), config);
        calls.Should().Be(2);
        tokenProvider.Verify(t => t.InvalidateToken(oauth), Times.Once);
        res.IsSuccess.Should().BeFalse();
        res.Errors.Should().ContainSingle(e => e.Contains("expected: yes"));

        // Connector throws exception
        Mock<IServiceTaskConnector> throwingConnector = new();
        throwingConnector.Setup(c => c.ExecuteAsync(It.IsAny<ConnectorContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("network fail"));

        ExternalScenarioExecutor sutErr = new(throwingConnector.Object, logger: logger.Object);
        ScenarioResult errRes = await sutErr.ExecuteAsync(MakeScenario("{}"), new ExternalProjectConfig
        {
            ProjectId = "p3",
            TenantId = "t-1",
            ExecutionEndpointUrl = "https://api.example.com/eval"
        });
        errRes.IsSuccess.Should().BeFalse();
        errRes.ActualBehavior.Should().Be("error: network fail");
    }

    [Fact]
    public async Task ApiKeyRotationService_CoversAllWarningAndFallbackAndHeaderBranches()
    {
        Mock<IMLog<ApiKeyRotationService>> logger = new();

        // 1. Missing rotation URL when expiring soon
        Mock<IHttpClientFactory> factory1 = new();
        ApiKeyRotationService svc1 = new(factory1.Object, logger.Object);
        IReadOnlyDictionary<string, string> h1 = await svc1.CheckAndRotateAsync(new ExternalProjectConfig
        {
            ProjectId = "p1",
            TenantId = "t-1",
            ExecutionEndpointUrl = "https://example.com",
            ExecutionHeaders = null,
            ApiKeyRotation = new ApiKeyRotationConfig
            {
                ApiKeyExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
                ApiKeyRotationUrl = ""
            }
        }, CancellationToken.None);
        h1.Should().BeEmpty();

        // 2. HTTP 500 non-success status
        factory1.Setup(f => f.CreateClient(nameof(ApiKeyRotationService)))
            .Returns(() => new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)))));
        ExternalProjectConfig expiringConfig = new()
        {
            ProjectId = "p2",
            TenantId = "t-1",
            ExecutionEndpointUrl = "https://example.com",
            ExecutionHeaders = new Dictionary<string, string> { ["Api-Key"] = "old-key" },
            ApiKeyRotation = new ApiKeyRotationConfig
            {
                ApiKeyExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                ApiKeyRotationUrl = "https://auth.example.com/rotate"
            }
        };
        IReadOnlyDictionary<string, string> h2 = await svc1.CheckAndRotateAsync(expiringConfig, CancellationToken.None);
        h2["Api-Key"].Should().Be("old-key");

        // 3. Missing apiKey field
        factory1.Setup(f => f.CreateClient(nameof(ApiKeyRotationService)))
            .Returns(() => new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"other":"val"}""", Encoding.UTF8, "application/json")
            }))));
        (await svc1.CheckAndRotateAsync(expiringConfig, CancellationToken.None))["Api-Key"].Should().Be("old-key");

        // 4. Empty apiKey value
        factory1.Setup(f => f.CreateClient(nameof(ApiKeyRotationService)))
            .Returns(() => new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"apiKey":"   "}""", Encoding.UTF8, "application/json")
            }))));
        (await svc1.CheckAndRotateAsync(expiringConfig, CancellationToken.None))["Api-Key"].Should().Be("old-key");

        // 5. Success replacing Api-Key header (not X-Api-Key)
        factory1.Setup(f => f.CreateClient(nameof(ApiKeyRotationService)))
            .Returns(() => new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"apiKey":"rotated-123"}""", Encoding.UTF8, "application/json")
            }))));
        IReadOnlyDictionary<string, string> h5 = await svc1.CheckAndRotateAsync(expiringConfig, CancellationToken.None);
        h5["Api-Key"].Should().Be("rotated-123");

        // 6. Exception thrown during rotation -> graceful fallback
        factory1.Setup(f => f.CreateClient(nameof(ApiKeyRotationService)))
            .Returns(() => new HttpClient(new StubHandler((_, _) => throw new HttpRequestException("dns fail"))));
        IReadOnlyDictionary<string, string> h6 = await svc1.CheckAndRotateAsync(expiringConfig, CancellationToken.None);
        h6["Api-Key"].Should().Be("old-key");
    }
}
