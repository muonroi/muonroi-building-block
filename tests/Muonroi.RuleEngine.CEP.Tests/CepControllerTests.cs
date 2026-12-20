using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using NSubstitute;

namespace Muonroi.RuleEngine.CEP.Tests;

public class CepControllerTests
{
    [Fact]
    public async Task SaveAndList_UsesRepositoryBackedState()
    {
        CepController controller = CreateController("tenant-a");

        ActionResult<CepConfigDto> save = await controller.Save(
            "fraud",
            new CepConfigDto
            {
                Name = "Fraud",
                WindowType = "Sliding",
                WindowSizeSeconds = 30,
                TimeToLiveSeconds = 60,
                CorrelationKey = "cardId"
            },
            CancellationToken.None);

        ActionResult<IReadOnlyList<CepConfigDto>> list = await controller.List(CancellationToken.None);

        CepConfigDto saved = Assert.IsType<CepConfigDto>(Assert.IsType<OkObjectResult>(save.Result).Value);
        IReadOnlyList<CepConfigDto> items =
            Assert.IsAssignableFrom<IReadOnlyList<CepConfigDto>>(Assert.IsType<OkObjectResult>(list.Result).Value);

        Assert.Equal("fraud", saved.Id);
        Assert.Single(items);
        Assert.Equal("tenant-a", items[0].TenantId);
    }

    [Fact]
    public async Task Save_ReturnsBadRequest_ForInvalidWindowType()
    {
        CepController controller = CreateController("tenant-a");

        ActionResult<CepConfigDto> result = await controller.Save(
            "fraud",
            new CepConfigDto
            {
                Name = "Fraud",
                WindowType = "Unknown",
                WindowSizeSeconds = 30,
                TimeToLiveSeconds = 60
            },
            CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Simulate_ReturnsWindowCounts()
    {
        CepController controller = CreateController("tenant-a");
        await controller.Save(
            "fraud",
            new CepConfigDto
            {
                Name = "Fraud",
                WindowType = "Sliding",
                WindowSizeSeconds = 30,
                TimeToLiveSeconds = 60,
                CorrelationKey = "cardId"
            },
            CancellationToken.None);

        ActionResult<CepSimulationResponse> result = await controller.Simulate(
            "fraud",
            new CepSimulationRequest
            {
                Events =
                [
                    new CepSimulationEvent
                    {
                        TimestampUtc = new DateTime(2026, 3, 9, 10, 0, 0, DateTimeKind.Utc),
                        Payload = new Dictionary<string, object?> { ["cardId"] = "card-01", ["amount"] = 120m }
                    },
                    new CepSimulationEvent
                    {
                        TimestampUtc = new DateTime(2026, 3, 9, 10, 0, 10, DateTimeKind.Utc),
                        Payload = new Dictionary<string, object?> { ["cardId"] = "card-01", ["amount"] = 140m }
                    }
                ]
            },
            CancellationToken.None);

        CepSimulationResponse response = Assert.IsType<CepSimulationResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);

        Assert.Equal(2, response.ProcessedEvents);
        Assert.Equal(1, response.Windows[0].Count);
        Assert.Equal(2, response.Windows[1].Count);
        Assert.All(response.Windows, item => Assert.Equal("card-01", item.Key));
    }

    [Fact]
    public async Task Delete_RemovesConfig()
    {
        CepController controller = CreateController("tenant-a");
        await controller.Save(
            "fraud",
            new CepConfigDto
            {
                Name = "Fraud",
                WindowType = "Sliding",
                WindowSizeSeconds = 30,
                TimeToLiveSeconds = 60
            },
            CancellationToken.None);

        IActionResult delete = await controller.Delete("fraud", CancellationToken.None);
        ActionResult<CepConfigDto> get = await controller.Get("fraud", CancellationToken.None);

        Assert.IsType<NoContentResult>(delete);
        Assert.IsType<NotFoundResult>(get.Result);
    }

    [Fact]
    public async Task Get_ReturnsOk_WhenConfigExists()
    {
        CepController controller = CreateController("tenant-a");
        await controller.Save(
            "fraud",
            new CepConfigDto
            {
                TenantId = "tenant-a",
                Name = "  Fraud Detection  ",
                Description = "  Detects rapid card use  ",
                WindowType = "Tumbling",
                WindowSizeSeconds = 30,
                TimeToLiveSeconds = 60,
                CorrelationKey = "   "
            },
            CancellationToken.None);

        ActionResult<CepConfigDto> get = await controller.Get("fraud", CancellationToken.None);

        CepConfigDto dto = Assert.IsType<CepConfigDto>(Assert.IsType<OkObjectResult>(get.Result).Value);
        Assert.Equal("fraud", dto.Id);
        Assert.Equal("Fraud Detection", dto.Name);
        Assert.Equal("Detects rapid card use", dto.Description);
        Assert.Equal("default", dto.CorrelationKey);
    }

    [Theory]
    [InlineData("", "Sliding", 30, 60)]
    [InlineData("   ", "Sliding", 30, 60)]
    [InlineData("Valid", "Sliding", 0, 60)]
    [InlineData("Valid", "Sliding", -5, 60)]
    [InlineData("Valid", "Sliding", 30, 0)]
    [InlineData("Valid", "Sliding", 30, -1)]
    [InlineData("Valid", "Sliding", 60, 30)]
    public async Task Save_ReturnsBadRequest_ForInvalidInputs(
        string name,
        string windowType,
        int windowSizeSeconds,
        int timeToLiveSeconds)
    {
        CepController controller = CreateController("tenant-a");

        ActionResult<CepConfigDto> result = await controller.Save(
            "fraud",
            new CepConfigDto
            {
                Name = name,
                WindowType = windowType,
                WindowSizeSeconds = windowSizeSeconds,
                TimeToLiveSeconds = timeToLiveSeconds
            },
            CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Delete_ReturnsNotFound_WhenMissing()
    {
        CepController controller = CreateController("tenant-a");

        IActionResult result = await controller.Delete("does-not-exist", CancellationToken.None);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Simulate_ReturnsNotFound_WhenConfigMissing()
    {
        CepController controller = CreateController("tenant-a");

        ActionResult<CepSimulationResponse> result = await controller.Simulate(
            "missing",
            new CepSimulationRequest(),
            CancellationToken.None);

        Assert.IsType<NotFoundResult>(result.Result);
    }

    [Fact]
    public async Task Simulate_HandlesExplicitKeyNonUtcTimestampsAndFallbackKeys()
    {
        CepController controller = CreateController("tenant-a");
        await controller.Save(
            "fraud",
            new CepConfigDto
            {
                Name = "Fraud",
                WindowType = "Sliding",
                WindowSizeSeconds = 30,
                TimeToLiveSeconds = 60,
                CorrelationKey = "cardId"
            },
            CancellationToken.None);

        DateTime localTime = new(2026, 3, 9, 10, 0, 0, DateTimeKind.Local);
        ActionResult<CepSimulationResponse> result = await controller.Simulate(
            "fraud",
            new CepSimulationRequest
            {
                Events =
                [
                    new CepSimulationEvent
                    {
                        Key = "  explicit-key  ",
                        TimestampUtc = localTime,
                        Payload = new Dictionary<string, object?>()
                    },
                    new CepSimulationEvent
                    {
                        Key = null,
                        TimestampUtc = new DateTime(2026, 3, 9, 10, 0, 1, DateTimeKind.Utc),
                        Payload = new Dictionary<string, object?>()
                    },
                    new CepSimulationEvent
                    {
                        Key = "   ",
                        TimestampUtc = new DateTime(2026, 3, 9, 10, 0, 2, DateTimeKind.Utc),
                        Payload = new Dictionary<string, object?> { ["cardId"] = null }
                    },
                    new CepSimulationEvent
                    {
                        TimestampUtc = new DateTime(2026, 3, 9, 10, 0, 3, DateTimeKind.Utc),
                        Payload = new Dictionary<string, object?> { ["cardId"] = "   " }
                    },
                    new CepSimulationEvent
                    {
                        TimestampUtc = new DateTime(2026, 3, 9, 10, 0, 4, DateTimeKind.Utc),
                        Payload = new Dictionary<string, object?> { ["cardId"] = new NullToStringObject() }
                    }
                ]
            },
            CancellationToken.None);

        CepSimulationResponse response = Assert.IsType<CepSimulationResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(5, response.ProcessedEvents);
        Assert.Contains(response.Windows, w => w.Key == "explicit-key");
        Assert.Equal(4, response.Windows.Count(w => w.Key == "default"));
    }

    [Fact]
    public async Task Simulate_FallsBackToDefaultKey_WhenConfigCorrelationKeyIsWhitespace()
    {
        ICepConfigRepository repo = NSubstitute.Substitute.For<ICepConfigRepository>();
        repo.GetAsync("blank-corr", Arg.Any<CancellationToken>())
            .Returns(new CepConfig
            {
                Id = "blank-corr",
                TenantId = "tenant-a",
                Name = "Blank Corr",
                WindowType = WindowType.Sliding,
                WindowSize = TimeSpan.FromSeconds(30),
                TimeToLive = TimeSpan.FromSeconds(60),
                CorrelationKey = "   "
            });

        CepController controller = new(repo);
        ActionResult<CepSimulationResponse> result = await controller.Simulate(
            "blank-corr",
            new CepSimulationRequest
            {
                Events =
                [
                    new CepSimulationEvent
                    {
                        TimestampUtc = new DateTime(2026, 3, 9, 10, 0, 0, DateTimeKind.Utc),
                        Payload = new Dictionary<string, object?> { ["cardId"] = "card-01" }
                    }
                ]
            },
            CancellationToken.None);

        CepSimulationResponse response = Assert.IsType<CepSimulationResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Single(response.Windows);
        Assert.Equal("default", response.Windows[0].Key);
    }

    private sealed class NullToStringObject
    {
        public override string? ToString() => null;
    }

    private static CepController CreateController(string tenantId)
    {
        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(tenantId, null, null, "corr", null, null, false, [], "test"));
        InMemoryCepConfigRepository repository = new(
            new StubDateTimeService(new DateTime(2026, 3, 9, 10, 0, 0, DateTimeKind.Utc)),
            accessor);
        return new CepController(repository);
    }

    [Fact]
    public void CepController_ShouldDeclareAuthorizeAttribute()
    {
        Assert.NotEmpty(typeof(CepController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), inherit: true));
    }

    [Theory]
    [InlineData("Production", false, System.Net.HttpStatusCode.Unauthorized)]
    [InlineData("Development", false, System.Net.HttpStatusCode.Unauthorized)]
    [InlineData("Production", true, System.Net.HttpStatusCode.Unauthorized)]
    [InlineData("Development", true, System.Net.HttpStatusCode.OK)]
    public async Task CepHttpPipeline_AnonymousRequests_ShouldRespectDefaultAuthAndDevelopmentBypass(
        string environmentName,
        bool allowAnonymousInDev,
        System.Net.HttpStatusCode expectedStatus)
    {
        using Microsoft.AspNetCore.TestHost.TestServer server = CreateCepTestServer(environmentName, allowAnonymousInDev);
        using HttpClient client = server.CreateClient();

        HttpResponseMessage response = await client.GetAsync("/api/v1/rule-engine/cep");
        Assert.Equal(expectedStatus, response.StatusCode);

        HttpResponseMessage unrelatedResponse = await client.GetAsync("/api/v1/unrelated-cep-protected");
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unrelatedResponse.StatusCode);
    }

    [Fact]
    public async Task CepHttpPipeline_AuthenticatedRequest_ShouldReturnOkInProduction()
    {
        using Microsoft.AspNetCore.TestHost.TestServer server = CreateCepTestServer(
            Microsoft.Extensions.Hosting.Environments.Production,
            allowAnonymousInDev: false);
        using HttpClient client = server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Test", "valid-token");

        HttpResponseMessage response = await client.GetAsync("/api/v1/rule-engine/cep");
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    private static Microsoft.AspNetCore.TestHost.TestServer CreateCepTestServer(string environmentName, bool allowAnonymousInDev)
    {
        Microsoft.AspNetCore.Hosting.IWebHostBuilder builder = new Microsoft.AspNetCore.Hosting.WebHostBuilder()
            .UseEnvironment(environmentName)
            .ConfigureServices(services =>
            {
                services.AddAuthentication("Test")
                    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, CepTestAuthHandler>("Test", null);
                services.AddAuthorization();
                services.AddRouting();

                services.AddCepWeb(options =>
                {
                    options.AllowAnonymousRuleStudioInDevelopment = allowAnonymousInDev;
                });

                services.AddControllers()
                    .AddApplicationPart(typeof(UnrelatedCepHostController).Assembly);
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapControllers();
                });
            });

        return new Microsoft.AspNetCore.TestHost.TestServer(builder);
    }

    private sealed class CepTestAuthHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("Authorization", out var headerValues) ||
                string.IsNullOrWhiteSpace(headerValues.ToString()))
            {
                return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
            }

            System.Security.Claims.Claim[] claims = [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "TestUser")];
            System.Security.Claims.ClaimsIdentity identity = new(claims, "Test");
            System.Security.Claims.ClaimsPrincipal principal = new(identity);
            Microsoft.AspNetCore.Authentication.AuthenticationTicket ticket = new(principal, "Test");

            return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(ticket));
        }
    }
}

[ApiController]
[Microsoft.AspNetCore.Authorization.Authorize]
[Route("api/v1/unrelated-cep-protected")]
public sealed class UnrelatedCepHostController : ControllerBase
{
    [HttpGet]
    public IActionResult Get() => Ok(new { ok = true });
}
