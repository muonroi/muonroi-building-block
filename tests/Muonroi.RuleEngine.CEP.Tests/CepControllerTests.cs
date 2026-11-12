using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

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
