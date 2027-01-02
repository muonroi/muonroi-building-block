using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Class A regression tests for <c>MSEC001</c> behavioral promotion:
/// an action that performs per-row/in-code authorization (returning 403 for private rows and 200 for public rows to
/// anonymous) must NOT be promoted to <c>MSEC001 High</c> on the public row (at most <c>Info</c>), while an action
/// with zero authorization logic (RO46 salaries page) MUST stay <c>MSEC001 High</c>.
/// </summary>
public sealed class ClassAPerRowAuthMsec001Tests
{
    [Fact]
    public async Task Msec001_PerRowAuthorizedPublicAction_StaysInfo_WhileUnguardedSalariesAction_StaysHigh()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableBoundaryValidationRunner = false,
            EnableBuiltInBusinessLogicPacks = false,
            EnableBuiltInSinkProbes = false,
            EnableDeepRuntimeSimulation = false,
            EnableEnterprisePluginIfRegistered = false,
            EnableBehavioralAuthVerification = true
        };

        await using MuonroiSecurityWebAppFactory<PerRowAuthStartup> factory = new(options);
        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, options);

        // 1. Per-row authorized content action (returns 200 for public row id=1, 403 for private row id=2)
        //    must be downgraded to Info (silent at Medium/High/Critical).
        MSecurityFinding? perRowFinding = report.Findings.FirstOrDefault(f =>
            string.Equals(f.RuleId, MSecurityRuleIds.MSEC001, StringComparison.OrdinalIgnoreCase)
            && string.Equals(f.EndpointId, "GET /api/content/pages", StringComparison.OrdinalIgnoreCase));

        perRowFinding.Should().NotBeNull();
        perRowFinding!.Severity.Should().Be(
            MSecuritySeverity.Info,
            "an action that enforces per-row authorization in code (200 for public row, 403 for private row) must be at most Info on anonymous public access");
        perRowFinding.Evidence.Should().Contain("InCodePerRowAuthorization");

        // 2. RO46-style unguarded salaries endpoint with zero authorization logic MUST stay High!
        MSecurityFinding? salariesFinding = report.Findings.FirstOrDefault(f =>
            string.Equals(f.RuleId, MSecurityRuleIds.MSEC001, StringComparison.OrdinalIgnoreCase)
            && string.Equals(f.EndpointId, "GET /api/hr/salaries", StringComparison.OrdinalIgnoreCase));

        salariesFinding.Should().NotBeNull();
        salariesFinding!.Severity.Should().Be(
            MSecuritySeverity.High,
            "an action with zero authorization logic returning substantive anonymous data (RO46 salaries) must stay MSEC001 High");
        salariesFinding.Evidence.Should().Contain("RuntimeAnonymousDataExposed");
    }

    public sealed class PerRowAuthStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            IMvcBuilder mvc = services.AddControllers();
            mvc.ConfigureApplicationPartManager(apm =>
            {
                apm.ApplicationParts.Clear();
                apm.ApplicationParts.Add(new AssemblyPart(typeof(ClassAPerRowAuthMsec001Tests).Assembly));
                foreach (ControllerFeatureProvider existing in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
                {
                    apm.FeatureProviders.Remove(existing);
                }

                apm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(PerRowContentController), typeof(UnguardedSalariesController)));
            });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    [ApiController]
    [Route("api/content")]
    public sealed class PerRowContentController : ControllerBase
    {
        [HttpGet("pages")]
        public IActionResult GetPage([FromQuery] int id = 1)
        {
            bool isPublic = id == 1;
            if (!isPublic && !User.IsInRole("Admin"))
            {
                return Forbid();
            }

            return Ok(new
            {
                id,
                title = "Published Home Page",
                body = "Welcome to the public portal content rendered for visitors."
            });
        }
    }

    [ApiController]
    [Route("api/hr")]
    public sealed class UnguardedSalariesController : ControllerBase
    {
        [HttpGet("salaries")]
        public IActionResult GetSalaries()
        {
            return Ok(new[]
            {
                new { employeeId = 101, fullName = "Alice Vance", annualSalaryUsd = 185000 },
                new { employeeId = 102, fullName = "Bob Mercer", annualSalaryUsd = 162000 }
            });
        }
    }

    private sealed class SingleControllerFeatureProvider(params Type[] allowedControllers) : ControllerFeatureProvider
    {
        private readonly HashSet<Type> _allowed = [.. allowedControllers];

        protected override bool IsController(System.Reflection.TypeInfo typeInfo) => _allowed.Contains(typeInfo.AsType());
    }
}
