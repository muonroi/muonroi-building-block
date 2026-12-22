using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Mediator.Mediator.Attributes;
using Muonroi.Mediator.Mediator.Interfaces;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.SecurityTesting.Tests;

public sealed class ScannerAndStaticAuditGapTests
{
    [Fact]
    public void G1_StaticPolicyAuditor_Flags_Mutating_Rbac_And_User_Endpoints_With_Bare_Authorize_Only()
    {
        StaticPolicyAuditor auditor = new();

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "IdentityGapTestApp",
            Endpoints =
            [
                CreateEndpoint(
                    "POST",
                    "/api/v1/roles",
                    hasAuthorize: true),
                CreateEndpoint(
                    "DELETE",
                    "/api/v1/users/{id:guid}",
                    hasAuthorize: true),
                CreateEndpoint(
                    "POST",
                    "/api/v1/roles",
                    hasAuthorize: true,
                    roles: ["Admin"]),
                CreateEndpoint(
                    "POST",
                    "/api/v1/roles/assign-role",
                    hasAuthorize: true,
                    permissions:
                    [
                        new MPermissionRequirementDescriptor
                        {
                            PermissionName = "Roles.Assign",
                            SourceAttribute = "PermissionAttribute"
                        }
                    ]),
                CreateEndpoint(
                    "POST",
                    "/api/v1/auth/change-password",
                    hasAuthorize: true),
                CreateEndpoint(
                    "PUT",
                    "/api/v1/users/me",
                    hasAuthorize: true),
                CreateEndpoint(
                    "GET",
                    "/api/v1/roles",
                    hasAuthorize: true)
            ]
        };

        // Give the role-protected POST a distinct route so EndpointId assertions are unambiguous
        graph.Endpoints[2].EndpointId = "POST /api/v1/admin/roles";
        graph.Endpoints[2].Transport.RouteTemplate = "/api/v1/admin/roles";

        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

        findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "POST /api/v1/roles"
            && f.Severity == MSecuritySeverity.High
            && f.OwaspApiCategory == "API5:2023"
            && f.OwaspTop10Category == "A01:2025"
            && f.CweId == "CWE-862"
            && !f.IsRuntimeFinding);

        findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "DELETE /api/v1/users/{id:guid}"
            && f.Severity == MSecuritySeverity.High
            && f.CweId == "CWE-862");

        findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "POST /api/v1/admin/roles");

        findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "POST /api/v1/roles/assign-role");

        findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "POST /api/v1/auth/change-password");

        findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "PUT /api/v1/users/me");

        findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "GET /api/v1/roles");
    }

    [Fact]
    public async Task G3_ApiAnatomyScanner_Does_Not_Correlate_Derived_Command_Onto_Base_Controller_Overload()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorization();

        IMvcBuilder mvc = builder.Services.AddControllers();
        mvc.ConfigureApplicationPartManager(apm =>
        {
            apm.ApplicationParts.Clear();
            apm.ApplicationParts.Add(new AssemblyPart(typeof(ScannerAndStaticAuditGapTests).Assembly));
            foreach (ControllerFeatureProvider provider in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
            {
                apm.FeatureProviders.Remove(provider);
            }

            apm.FeatureProviders.Add(new SingleSetControllerFeatureProvider([typeof(DerivedProvisionController)]));
        });

        await using WebApplication app = builder.Build();
        app.MapControllers();
        await app.StartAsync();

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(app.Services);
        await app.StopAsync();

        MApiSecurityEndpointNode baseActionNode = graph.Endpoints.Single(
            e => e.EndpointId == "POST /api/gap-provision/base");
        baseActionNode.Mediator.Should().BeNull(
            "the inherited base controller overload does not reference ProvisionCommand and must not inherit its [MAuthorize] metadata");

        MApiSecurityEndpointNode derivedActionNode = graph.Endpoints.Single(
            e => e.EndpointId == "POST /api/gap-provision/derived");
        derivedActionNode.Mediator.Should().NotBeNull();
        derivedActionNode.Mediator?.RequestTypeName.Should().Be(typeof(ProvisionCommand).FullName);
        derivedActionNode.Mediator?.HasMAuthorize.Should().BeTrue();
        derivedActionNode.Mediator?.Roles.Should().Contain("Admin");
    }

    [Fact]
    public void G4_StaticPolicyAuditor_Flags_Anonymous_Account_Registration_And_Skips_Device_Registration()
    {
        StaticPolicyAuditor auditor = new();

        MApiSecurityEndpointNode privilegedRegister = CreateEndpoint(
            "POST",
            "/api/v1/auth/register",
            hasAllowAnonymous: true,
            responseTypeName: "SampleApp.Auth.LoginResponse",
            fieldConstraints:
            [
                new MFieldConstraintDescriptor { FieldPath = "Email", TypeName = typeof(string).FullName ?? "System.String" },
                new MFieldConstraintDescriptor { FieldPath = "Password", TypeName = typeof(string).FullName ?? "System.String" },
                new MFieldConstraintDescriptor { FieldPath = "IsActive", TypeName = typeof(bool).FullName ?? "System.Boolean" }
            ]);

        MApiSecurityEndpointNode plainRegister = CreateEndpoint(
            "POST",
            "/api/v1/accounts/register",
            hasAllowAnonymous: true,
            fieldConstraints:
            [
                new MFieldConstraintDescriptor { FieldPath = "Email", TypeName = typeof(string).FullName ?? "System.String" },
                new MFieldConstraintDescriptor { FieldPath = "Password", TypeName = typeof(string).FullName ?? "System.String" }
            ]);

        MApiSecurityEndpointNode deviceRegister = CreateEndpoint(
            "POST",
            "/api/v1/devices/register",
            hasAllowAnonymous: true,
            fieldConstraints:
            [
                new MFieldConstraintDescriptor { FieldPath = "DeviceToken", TypeName = typeof(string).FullName ?? "System.String" }
            ]);

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "RegistrationGapTestApp",
            Endpoints = [privilegedRegister, plainRegister, deviceRegister]
        };

        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

        MSecurityFinding criticalFinding = findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "POST /api/v1/auth/register");
        criticalFinding.Severity.Should().Be(MSecuritySeverity.Critical);
        criticalFinding.OwaspApiCategory.Should().Be("API6:2023");
        criticalFinding.OwaspTop10Category.Should().Be("A01:2025");
        criticalFinding.CweId.Should().Be("CWE-915");
        criticalFinding.IsRuntimeFinding.Should().BeFalse();
        criticalFinding.Message.Should().Contain("IsActive");
        criticalFinding.Evidence.Should().Contain("IsActive");
        criticalFinding.Evidence.Should().Contain("DirectTokenResponse=True");

        MSecurityFinding highFinding = findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "POST /api/v1/accounts/register");
        highFinding.Severity.Should().Be(MSecuritySeverity.High);
        highFinding.OwaspApiCategory.Should().Be("API6:2023");
        highFinding.OwaspTop10Category.Should().Be("A07:2025");
        highFinding.CweId.Should().Be("CWE-306");
        highFinding.IsRuntimeFinding.Should().BeFalse();

        findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "POST /api/v1/devices/register");
    }

    [Fact]
    public async Task G10_Scanner_And_Auditor_Detect_Hardcoded_Config_Secrets_With_Redacted_Paths_Only()
    {
        const string prodDbPassword = "Pr0dDb#Secret987!";
        const string prodSymmetricKey = "K9vQ2mX8rT4wL7pN3zB6cF1jH5sY0dA2";

        string tempDir = Path.Combine(
            Path.GetTempPath(),
            "muonroi-sec-g10-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string prodSettingsPath = Path.Combine(tempDir, "appsetting-prod.json");
            await File.WriteAllTextAsync(
                prodSettingsPath,
                $$"""
                {
                  // Non-dev settings file with hardcoded production secrets
                  "ConnectionStrings": {
                    "Primary": "Host=db.internal;Database=app;Username=svc;Password={{prodDbPassword}};",
                    "PlaceholderConn": "Host=db.internal;Database=app;Username=svc;Password=${DB_PASSWORD};"
                  },
                  "TokenConfigs": {
                    "SymmetricSecretKey": "{{prodSymmetricKey}}",
                    "ApiKey": "${SERVICE_API_KEY}",
                    "AdminKey": "CHANGE_ME_IN_PRODUCTION",
                    "PasswordMinLength": "12",
                    "PasswordHashAlgorithm": "PBKDF2WithHmacSHA512"
                  },
                }
                """);

            string devSettingsPath = Path.Combine(tempDir, "appsettings.Development.json");
            await File.WriteAllTextAsync(
                devSettingsPath,
                """
                {
                  "ConnectionStrings": {
                    "Primary": "Host=db.dev;Database=app;Username=dev;Password=DevDb#Secret987!;"
                  },
                  "TokenConfigs": {
                    "SymmetricSecretKey": "Z8wR3nY9qU5xM6kP2aC7dE4gJ1vB0hT3"
                  }
                }
                """);

            string privateKeyPath = Path.Combine(tempDir, "signing.pem");
            await File.WriteAllTextAsync(
                privateKeyPath,
                "-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcwggSj\n-----END PRIVATE KEY-----\n");

            string publicCertPath = Path.Combine(tempDir, "public-cert.pem");
            await File.WriteAllTextAsync(
                publicCertPath,
                "-----BEGIN PRIVATE KEY-----\nIgnoredByFileNameFilter\n-----END PRIVATE KEY-----\n");

            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Production,
                ContentRootPath = tempDir
            });
            builder.WebHost.UseTestServer();

            await using WebApplication app = builder.Build();
            await app.StartAsync();

            ApiAnatomyScanner scanner = new();
            MApiSecurityGraph graph = scanner.Scan(app.Services);
            await app.StopAsync();

            graph.Posture.ExposedConfigSecretLocations.Should().BeEquivalentTo(
                [
                    "appsetting-prod.json:ConnectionStrings:Primary",
                    "appsetting-prod.json:TokenConfigs:SymmetricSecretKey",
                    "signing.pem:PEM_PRIVATE_KEY"
                ]);

            foreach (string location in graph.Posture.ExposedConfigSecretLocations)
            {
                location.Should().NotContain(prodDbPassword);
                location.Should().NotContain(prodSymmetricKey);
            }

            StaticPolicyAuditor auditor = new();
            IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

            MSecurityFinding prodConfigFinding = findings.Single(f =>
                f.RuleId == MSecurityRuleIds.MSEC004
                && f.CweId == "CWE-798"
                && f.LocationMember == "appsetting-prod.json");
            prodConfigFinding.Severity.Should().Be(MSecuritySeverity.Critical);
            prodConfigFinding.OwaspApiCategory.Should().Be("API8:2023");
            prodConfigFinding.OwaspTop10Category.Should().Be("A02:2025");
            prodConfigFinding.EndpointId.Should().Be("HOST");
            prodConfigFinding.IsRuntimeFinding.Should().BeFalse();
            prodConfigFinding.Message.Should().Contain("ConnectionStrings:Primary");
            prodConfigFinding.Message.Should().Contain("TokenConfigs:SymmetricSecretKey");
            prodConfigFinding.Message.Should().NotContain(prodDbPassword);
            prodConfigFinding.Message.Should().NotContain(prodSymmetricKey);
            prodConfigFinding.Evidence.Should().NotBeNull();
            prodConfigFinding.Evidence.Should().NotContain(prodDbPassword);
            prodConfigFinding.Evidence.Should().NotContain(prodSymmetricKey);

            findings.Should().ContainSingle(f =>
                f.RuleId == MSecurityRuleIds.MSEC004
                && f.Severity == MSecuritySeverity.Critical
                && f.CweId == "CWE-798"
                && f.LocationMember == "signing.pem");

            findings.Should().NotContain(f =>
                f.LocationMember == "appsettings.Development.json"
                || f.LocationMember == "public-cert.pem");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static MApiSecurityEndpointNode CreateEndpoint(
        string httpMethod,
        string routeTemplate,
        bool hasAuthorize = false,
        bool hasAllowAnonymous = false,
        IReadOnlyList<string>? roles = null,
        IReadOnlyList<MPermissionRequirementDescriptor>? permissions = null,
        string? responseTypeName = null,
        IReadOnlyList<MFieldConstraintDescriptor>? fieldConstraints = null)
    {
        return new MApiSecurityEndpointNode
        {
            EndpointId = $"{httpMethod} {routeTemplate}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = httpMethod,
                RouteTemplate = routeTemplate,
                ControllerTypeName = "SampleApp.Controllers.GapTestController",
                ActionMethodName = "Execute",
                ResponseTypeName = responseTypeName
            },
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = hasAuthorize,
                HasAllowAnonymous = hasAllowAnonymous,
                Roles = roles ?? [],
                Permissions = permissions ?? []
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints = fieldConstraints ?? []
            }
        };
    }

    public sealed class ProvisionInputDto
    {
        public string Title { get; set; } = string.Empty;
    }

    [MAuthorize(Roles = "Admin")]
    public sealed record ProvisionCommand(string Title) : IRequest<string>;

    public abstract class BaseProvisionController : ControllerBase
    {
        [HttpPost("base")]
        public Task<IActionResult> Provision([FromQuery] string label)
            => Task.FromResult<IActionResult>(Ok(label));
    }

    [ApiController]
    [Route("api/gap-provision")]
    public sealed class DerivedProvisionController : BaseProvisionController
    {
        [HttpPost("derived")]
        public async Task<IActionResult> Provision([FromBody] ProvisionInputDto input)
        {
            await Task.Yield();
            ProvisionCommand command = new(input.Title);
            return Ok(command.Title);
        }
    }

    private sealed class SingleSetControllerFeatureProvider(IReadOnlyCollection<Type> controllerTypes)
        : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo)
            => controllerTypes.Contains(typeInfo.AsType());
    }
}
