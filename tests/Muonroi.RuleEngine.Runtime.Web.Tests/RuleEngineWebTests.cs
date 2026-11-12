namespace Muonroi.RuleEngine.Runtime.Web.Tests;

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Enums;
using Muonroi.Governance.License;
using Muonroi.RuleEngine.Abstractions;
using Muonroi.RuleEngine.Core.Tracing;
using Muonroi.RuleEngine.Runtime.Rules;
using Muonroi.RuleEngine.Runtime.Tracing;
using Muonroi.RuleEngine.Runtime.Web;
using Muonroi.RuleEngine.Runtime.Web.Controllers;
using Muonroi.RuleEngine.Runtime.Web.Models;
using Muonroi.RuleEngine.Runtime.Web.Services;
using Xunit;

public sealed class TestRuleFlowExecuteController(
    RulesEngineService rulesEngineService,
    IRuleDryRunService dryRunService,
    ISystemExecutionContextAccessor executionContextAccessor)
    : MRuleFlowExecuteController(rulesEngineService, dryRunService, executionContextAccessor);

[ApiController]
[Authorize]
[Route("api/v1/unrelated-protected")]
public sealed class UnrelatedProtectedController : ControllerBase
{
    [HttpGet]
    public IActionResult Get() => Ok(new { ok = true });
}

public class RuleEngineWebTests
{
    [Fact]
    public async Task GetRuleSets_ShouldReturnSuccess()
    {
        // Arrange
        var builder = new WebHostBuilder()
            .ConfigureServices(services =>
            {
                services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", null);
                services.AddAuthorization();
                services.AddRouting();
                services.AddControllers(opt =>
                {
                    opt.Filters.Add(new AllowAnonymousFilter());
                })
                .AddApplicationPart(typeof(RuleEngineRuntimeEndpointExtensions).Assembly);

                services.AddSignalR();
                services.AddSingleton<ISystemExecutionContextAccessor, SystemExecutionContextAccessor>();

                var storeMock = new Mock<IRuleSetStore>();
                storeMock.Setup(x => x.GetWorkflowsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<string> { "Workflow1" });
                storeMock.Setup(x => x.GetVersionsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1 });
                storeMock.Setup(x => x.GetActiveVersionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);

                var service = new RulesEngineService(
                    storeMock.Object,
                    null, null, null, null, null, null, null);

                services.AddSingleton(service);
                services.AddSingleton(new Mock<IRuleSetAuditStore>().Object);
                services.AddSingleton(new Mock<IRuleDebuggerModeService>().Object);
                services.AddSingleton(new Mock<IRuleTraceStore>().Object);
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapRuleEngineRuntimeWeb();
                });
            });

        using var server = new TestServer(builder);
        using var client = server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");

        // Act
        var response = await client.GetAsync("/api/v1/rule-engine/rulesets");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void RuleStudioRuntimeControllers_ShouldDeclareAuthorizeAttribute()
    {
        Assert.NotEmpty(typeof(MRuleFlowContractController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true));
        Assert.NotEmpty(typeof(MRuleFlowExecuteController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true));
        Assert.NotEmpty(typeof(TestRuleFlowExecuteController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true));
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
        using TestServer server = CreateSecurityTestServer(environmentName, allowAnonymousInDev);
        using HttpClient client = server.CreateClient();

        HttpResponseMessage contractResponse = await client.GetAsync("/api/v1/rule-engine/flow-summaries");
        using StringContent body = new("{}", Encoding.UTF8, "application/json");
        HttpResponseMessage executeResponse = await client.PostAsync("/api/v1/rule-engine/execute/Workflow1", body);

        Assert.Equal(expectedStatus, contractResponse.StatusCode);
        Assert.Equal(expectedStatus, executeResponse.StatusCode);

        // Unrelated [Authorize] controllers must NEVER be bypassed even when Dev bypass is enabled
        HttpResponseMessage unrelatedResponse = await client.GetAsync("/api/v1/unrelated-protected");
        Assert.Equal(HttpStatusCode.Unauthorized, unrelatedResponse.StatusCode);
    }

    [Fact]
    public async Task AuthenticatedRequests_ShouldSucceedInProductionByDefault()
    {
        using TestServer server = CreateSecurityTestServer(Environments.Production, allowAnonymousInDev: false);
        using HttpClient client = server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test", "valid-token");

        HttpResponseMessage contractResponse = await client.GetAsync("/api/v1/rule-engine/flow-summaries");
        using StringContent body = new("{}", Encoding.UTF8, "application/json");
        HttpResponseMessage executeResponse = await client.PostAsync("/api/v1/rule-engine/execute/Workflow1", body);

        Assert.Equal(HttpStatusCode.OK, contractResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, executeResponse.StatusCode);
    }

    private static TestServer CreateSecurityTestServer(string environmentName, bool allowAnonymousInDev)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RuleStore:EnableRuntimeCache"] = "false"
            })
            .Build();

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
                services.AddSingleton<ISystemExecutionContextAccessor, SystemExecutionContextAccessor>();
                services.AddMemoryCache();
                services.AddSingleton(new Mock<Muonroi.Logging.Abstractions.IMLog<RuleSetHubNotifier>>().Object);

                services.AddAuthentication("Test")
                    .AddScheme<AuthenticationSchemeOptions, HeaderCheckingTestAuthHandler>("Test", null);
                services.AddAuthorization();
                services.AddRouting();

                services.AddRuleEngineRuntimeWeb(configuration, options =>
                {
                    options.AllowAnonymousRuleStudioInDevelopment = allowAnonymousInDev;
                });

                services.AddControllers()
                    .AddApplicationPart(typeof(TestRuleFlowExecuteController).Assembly);

                var storeMock = new Mock<IRuleSetStore>();
                storeMock.Setup(x => x.GetAsync("Workflow1", null, It.IsAny<CancellationToken>()))
                    .ReturnsAsync("{\"WorkflowName\":\"Workflow1\",\"Rules\":[]}");

                var rulesEngineService = new RulesEngineService(
                    storeMock.Object,
                    null, null, null, null, null, null, null);

                var dryRunMock = new Mock<IRuleDryRunService>();
                dryRunMock.Setup(x => x.RunAsync(
                        It.IsAny<string>(),
                        It.IsAny<RuleSetFormat>(),
                        It.IsAny<IReadOnlyDictionary<string, object?>>(),
                        It.IsAny<string?>(),
                        It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new RuleDryRunResult
                    {
                        RulesMatched = true,
                        Errors = [],
                        Traces = [],
                        OutputFacts = new Dictionary<string, object?>()
                    });

                var contractMock = new Mock<IMRuleFlowContractProvider>();
                contractMock.Setup(x => x.MListFlowsAsync(It.IsAny<CancellationToken>()))
                    .ReturnsAsync(Array.Empty<MRuleFlowSummary>());

                services.AddSingleton(rulesEngineService);
                services.AddSingleton(dryRunMock.Object);
                services.AddSingleton(contractMock.Object);
                services.AddSingleton(new Mock<IRuleSetAuditStore>().Object);
                services.AddSingleton(new Mock<IRuleDebuggerModeService>().Object);
                services.AddSingleton(new Mock<IRuleTraceStore>().Object);
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapRuleEngineRuntimeWeb();
                });
            });

        return new TestServer(builder);
    }

    private class AllowAnonymousFilter : IAllowAnonymous, Microsoft.AspNetCore.Mvc.Filters.IAsyncAuthorizationFilter
    {
        public Task OnAuthorizationAsync(Microsoft.AspNetCore.Mvc.Filters.AuthorizationFilterContext context)
        {
            return Task.CompletedTask;
        }
    }

    private class TestAuthHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var claims = new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "TestUser") };
            var identity = new System.Security.Claims.ClaimsIdentity(claims, "Test");
            var principal = new System.Security.Claims.ClaimsPrincipal(identity);
            var ticket = new AuthenticationTicket(principal, "Test");

            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }

    private sealed class HeaderCheckingTestAuthHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("Authorization", out var headerValues) ||
                string.IsNullOrWhiteSpace(headerValues.ToString()))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "TestUser") };
            var identity = new System.Security.Claims.ClaimsIdentity(claims, "Test");
            var principal = new System.Security.Claims.ClaimsPrincipal(identity);
            var ticket = new AuthenticationTicket(principal, "Test");

            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
