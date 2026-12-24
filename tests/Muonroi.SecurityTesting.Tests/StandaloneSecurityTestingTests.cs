using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Reporting;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Verifies that core <c>Muonroi.SecurityTesting</c> and <c>Muonroi.SecurityTesting.Abstractions</c>
/// remain standalone with zero unintended Muonroi/third-party assembly references and execute cleanly
/// against a pure vanilla ASP.NET Core application.
/// </summary>
public sealed class StandaloneSecurityTestingTests
{
    [Fact]
    public void Core_And_Abstractions_Assemblies_Have_Zero_Forbidden_External_Or_Muonroi_Framework_References()
    {
        Assembly[] standaloneAssemblies =
        [
            typeof(SecurityAuditOrchestrator).Assembly,
            typeof(MApiSecurityGraph).Assembly
        ];

        string[] forbiddenThirdParty =
        [
            "FluentValidation",
            "Testcontainers",
            "Docker",
            "BouncyCastle"
        ];

        foreach (Assembly assembly in standaloneAssemblies)
        {
            string assemblyName = assembly.GetName().Name ?? assembly.FullName ?? "<unknown>";
            string[] referencedNames = assembly
                .GetReferencedAssemblies()
                .Select(static a => a.Name ?? string.Empty)
                .ToArray();

            foreach (string forbidden in forbiddenThirdParty)
            {
                referencedNames.Should().NotContain(
                    name => name.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                    $"because {assemblyName} must stay standalone without referencing {forbidden}");
            }

            string[] disallowedMuonroiRefs = referencedNames
                .Where(static name =>
                    name.StartsWith("Muonroi.", StringComparison.OrdinalIgnoreCase)
                    && !name.Equals("Muonroi.SecurityTesting", StringComparison.OrdinalIgnoreCase)
                    && !name.StartsWith("Muonroi.SecurityTesting.", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            disallowedMuonroiRefs.Should().BeEmpty(
                $"because {assemblyName} must not reference Muonroi.* assemblies outside Muonroi.SecurityTesting.*");
        }
    }

    [Fact]
    public async Task AspNetSecurityAudit_Runs_EndToEnd_On_Vanilla_AspNetCore_App_With_DataAnnotations_And_Sarif()
    {
        VanillaTestStartup.ResetCapturedServices();

        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<VanillaTestStartup>();

        // 1. Verify zero Muonroi framework services were registered by the vanilla ASP.NET Core app
        VanillaTestStartup.LastRegisteredServiceTypes.Should().NotBeEmpty();
        VanillaTestStartup.LastRegisteredServiceTypes.Should().NotContain(
            static serviceType => serviceType.StartsWith("Muonroi.", StringComparison.OrdinalIgnoreCase),
            "because the vanilla ASP.NET Core application registers zero Muonroi framework services");

        // 2. Verify MSEC001 is accurately detected ONLY on the unprotected [AllowAnonymous] endpoint
        report.Coverage.TotalEndpoints.Should().Be(3);
        report.HasBlockingFailures.Should().BeTrue();

        MSecurityFinding[] msec001Findings = report.Findings
            .Where(static f => string.Equals(f.RuleId, MSecurityRuleIds.MSEC001, StringComparison.Ordinal))
            .ToArray();

        msec001Findings.Should().ContainSingle(f =>
            string.Equals(f.EndpointId, "GET /api/vanilla/unprotected", StringComparison.OrdinalIgnoreCase));

        report.Findings.Should().NotContain(f =>
            string.Equals(f.RuleId, MSecurityRuleIds.MSEC001, StringComparison.Ordinal)
            && string.Equals(f.EndpointId, "GET /api/vanilla/health", StringComparison.OrdinalIgnoreCase));

        report.Findings.Should().NotContain(f =>
            string.Equals(f.RuleId, MSecurityRuleIds.MSEC001, StringComparison.Ordinal)
            && string.Equals(f.EndpointId, "POST /api/vanilla/items", StringComparison.OrdinalIgnoreCase));

        // 3. Verify DataAnnotations boundary mutations executed cleanly with zero 5xx crashes
        report.Coverage.BoundaryMutationsExecuted.Should().BeGreaterThan(0);
        report.Coverage.UnhandledServerErrors.Should().Be(0);

        // 4. Verify SARIF v2.1.0 report serializes cleanly with the MSEC001 result
        SarifReportWriter sarifWriter = new();
        string sarifJson = sarifWriter.Serialize(report);

        sarifJson.Should().NotBeNullOrWhiteSpace();
        using JsonDocument sarifDoc = JsonDocument.Parse(sarifJson);
        sarifDoc.RootElement.GetProperty("version").GetString().Should().Be("2.1.0");

        JsonElement results = sarifDoc.RootElement
            .GetProperty("runs")[0]
            .GetProperty("results");

        results.EnumerateArray().Should().Contain(result =>
            result.GetProperty("ruleId").GetString() == MSecurityRuleIds.MSEC001
            && result.GetProperty("properties").GetProperty("endpointId").GetString() == "GET /api/vanilla/unprotected");
    }
}

public sealed class VanillaCreateItemDto
{
    [Required]
    [StringLength(16)]
    public string Code { get; set; } = string.Empty;

    [Range(1, 100)]
    public int Quantity { get; set; }
}

[ApiController]
[Route("api/vanilla")]
public sealed class VanillaItemsController : ControllerBase
{
    [HttpPost("items")]
    [Authorize]
    public IActionResult CreateItem([FromBody] VanillaCreateItemDto dto)
        => Ok(new { dto.Code, dto.Quantity });

    [HttpGet("health")]
    [AllowAnonymous]
    [MPublicEndpoint("Health check")]
    public IActionResult Health()
        => Ok(new { status = "Healthy" });

    [HttpGet("unprotected")]
    [AllowAnonymous]
    public IActionResult Unprotected()
        => Ok(new { leaked = true });
}

public sealed class VanillaTestStartup
{
    private static readonly object Sync = new();
    private static string[] _lastRegisteredServiceTypes = [];

    public static IReadOnlyList<string> LastRegisteredServiceTypes
    {
        get
        {
            lock (Sync)
            {
                return _lastRegisteredServiceTypes;
            }
        }
    }

    public static void ResetCapturedServices()
    {
        lock (Sync)
        {
            _lastRegisteredServiceTypes = [];
        }
    }

    public void ConfigureServices(IServiceCollection services)
    {
        IMvcBuilder mvc = services.AddControllers();
        mvc.ConfigureApplicationPartManager(apm =>
        {
            apm.ApplicationParts.Clear();
            apm.ApplicationParts.Add(new AssemblyPart(typeof(VanillaTestStartup).Assembly));

            List<ControllerFeatureProvider> existingProviders = apm.FeatureProviders
                .OfType<ControllerFeatureProvider>()
                .ToList();

            foreach (ControllerFeatureProvider provider in existingProviders)
            {
                apm.FeatureProviders.Remove(provider);
            }

            apm.FeatureProviders.Add(new VanillaControllerFeatureProvider(typeof(VanillaItemsController)));
        });

        services.AddAuthentication("VanillaTestScheme")
            .AddCookie("VanillaTestScheme", options =>
            {
                options.Events.OnRedirectToLogin = ctx =>
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
            });

        services.AddAuthorization();

        string[] snapshot = services
            .Select(static d => d.ServiceType.FullName ?? d.ServiceType.Name)
            .ToArray();

        lock (Sync)
        {
            _lastRegisteredServiceTypes = snapshot;
        }
    }

    public void Configure(IApplicationBuilder app)
    {
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseEndpoints(endpoints =>
        {
            endpoints.MapControllers();
        });
    }

    private sealed class VanillaControllerFeatureProvider(params Type[] controllerTypes)
        : ControllerFeatureProvider
    {
        private readonly HashSet<Type> _allowed = [.. controllerTypes];

        protected override bool IsController(TypeInfo typeInfo)
            => _allowed.Contains(typeInfo.AsType());
    }
}
