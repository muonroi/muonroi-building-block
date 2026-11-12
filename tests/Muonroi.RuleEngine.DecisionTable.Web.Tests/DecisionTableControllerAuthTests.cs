using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.Enums;
using Muonroi.Governance.License;
using Muonroi.RuleEngine.DecisionTable.Web.Controllers;

namespace Muonroi.RuleEngine.DecisionTable.Web.Tests;

[ApiController]
[Authorize]
[Route("api/v1/unrelated-dt-protected")]
public sealed class UnrelatedDecisionTableHostController : ControllerBase
{
    [HttpGet]
    public IActionResult Get() => Ok(new { ok = true });
}

public sealed class DecisionTableControllerAuthTests
{
    [Fact]
    public void DecisionTableControllers_ShouldDeclareAuthorizeAttribute()
    {
        typeof(DecisionTableController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Should().NotBeEmpty();
        typeof(DecisionTableCompatControllerBase).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Should().NotBeEmpty();
        typeof(DecisionTableExportController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Should().NotBeEmpty();
        typeof(DecisionTableFeelController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Should().NotBeEmpty();
        typeof(DecisionTableValidationController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("Production", false, HttpStatusCode.Unauthorized)]
    [InlineData("Development", false, HttpStatusCode.Unauthorized)]
    [InlineData("Production", true, HttpStatusCode.Unauthorized)]
    [InlineData("Development", true, HttpStatusCode.OK)]
    public async Task AnonymousRequests_ShouldRespectDefaultAuthAndDevelopmentBypass(
        string environmentName,
        bool allowAnonymousInDev,
        HttpStatusCode expectedStatus)
    {
        using TestServer server = CreateTestServer(environmentName, allowAnonymousInDev);
        using HttpClient client = server.CreateClient();

        HttpResponseMessage response = await client.GetAsync("/api/v1/rule-engine/decision-tables");
        response.StatusCode.Should().Be(expectedStatus);

        HttpResponseMessage unrelatedResponse = await client.GetAsync("/api/v1/unrelated-dt-protected");
        unrelatedResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AuthenticatedRequests_ShouldReturnOkInProduction()
    {
        using TestServer server = CreateTestServer(Environments.Production, allowAnonymousInDev: false);
        using HttpClient client = server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test", "valid-token");

        HttpResponseMessage response = await client.GetAsync("/api/v1/rule-engine/decision-tables");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static TestServer CreateTestServer(string environmentName, bool allowAnonymousInDev)
    {
        IWebHostBuilder builder = new WebHostBuilder()
            .UseEnvironment(environmentName)
            .ConfigureServices(services =>
            {
                services.AddSingleton(new LicenseState
                {
                    IsValid = true,
                    Tier = LicenseTier.Licensed
                });
                services.AddSingleton(new LicenseRuntimeStatus());

                services.AddAuthentication("Test")
                    .AddScheme<AuthenticationSchemeOptions, HeaderCheckingAuthHandler>("Test", null);
                services.AddAuthorization();
                services.AddRouting();

                services.AddDecisionTableWeb(
                    configure: null,
                    configureWeb: webOptions => webOptions.AllowAnonymousRuleStudioInDevelopment = allowAnonymousInDev);

                services.AddControllers()
                    .AddApplicationPart(typeof(UnrelatedDecisionTableHostController).Assembly);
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

        return new TestServer(builder);
    }

    private sealed class HeaderCheckingAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("Authorization", out var headerValues) ||
                string.IsNullOrWhiteSpace(headerValues.ToString()))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            Claim[] claims = [new Claim(ClaimTypes.Name, "TestUser")];
            ClaimsIdentity identity = new(claims, "Test");
            ClaimsPrincipal principal = new(identity);
            AuthenticationTicket ticket = new(principal, "Test");

            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
