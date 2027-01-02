using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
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
                    "/api/v1/orders",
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
            && f.Severity == MSecuritySeverity.Medium
            && f.OwaspApiCategory == "API5:2023"
            && f.OwaspTop10Category == "A01:2025"
            && f.CweId == "CWE-862"
            && !f.IsRuntimeFinding);

        findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "DELETE /api/v1/users/{id:guid}"
            && f.Severity == MSecuritySeverity.Medium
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
            && f.EndpointId == "GET /api/v1/orders");
    }

    [Fact]
    public void G1_StaticPolicyAuditor_Flags_ReadOnly_Identity_Directory_Endpoints_With_Bare_Authorize_And_Skips_SelfService()
    {
        StaticPolicyAuditor auditor = new();

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "ReadOnlyIdentityGapTestApp",
            Endpoints =
            [
                CreateEndpoint("GET", "/api/v1/auth/users", hasAuthorize: true),
                CreateEndpoint("GET", "/api/v1/auth/users/{id}", hasAuthorize: true),
                CreateEndpoint("GET", "/api/v1/auth/roles", hasAuthorize: true),
                CreateEndpoint("GET", "/api/v1/auth/me", hasAuthorize: true),
                CreateEndpoint("GET", "/users/me", hasAuthorize: true),
                CreateEndpoint("GET", "/users/profile", hasAuthorize: true),
                CreateEndpoint("GET", "/api/v1/users/my-permissions", hasAuthorize: true),
                CreateEndpoint("GET", "/api/v1/roles/lookup", hasAuthorize: true),
                CreateEndpoint("GET", "/api/v1/admin/users", hasAuthorize: true, roles: ["Admin"])
            ]
        };

        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

        findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "GET /api/v1/auth/users"
            && f.Severity == MSecuritySeverity.Medium
            && f.OwaspApiCategory == "API5:2023"
            && f.OwaspTop10Category == "A01:2025"
            && f.CweId == "CWE-862"
            && !f.IsRuntimeFinding);

        findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "GET /api/v1/auth/users/{id}"
            && f.Severity == MSecuritySeverity.Medium
            && f.CweId == "CWE-862"
            && !f.IsRuntimeFinding);

        findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "GET /api/v1/auth/roles"
            && f.Severity == MSecuritySeverity.Medium
            && f.CweId == "CWE-862");

        string[] excludedEndpoints =
        [
            "GET /api/v1/auth/me",
            "GET /users/me",
            "GET /users/profile",
            "GET /api/v1/users/my-permissions",
            "GET /api/v1/roles/lookup",
            "GET /api/v1/admin/users"
        ];
        findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && excludedEndpoints.Contains(f.EndpointId));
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

        MSecurityFinding mediumFinding = findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "POST /api/v1/accounts/register");
        mediumFinding.Severity.Should().Be(MSecuritySeverity.Medium);
        mediumFinding.OwaspApiCategory.Should().Be("API6:2023");
        mediumFinding.OwaspTop10Category.Should().Be("A07:2025");
        mediumFinding.CweId.Should().Be("CWE-306");
        mediumFinding.IsRuntimeFinding.Should().BeFalse();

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

            await File.WriteAllTextAsync(Path.Combine(tempDir, "TestApp.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");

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

    [Fact]
    public async Task G10_Scanner_Flags_HighEntropy_Secret_With_SoftTokens_And_Jsonc_Commented_Secrets_Redacted()
    {
        const string highEntropyKey = "K9vQ2mX8rT4wL7pNtest1234noneH5sY0dA2+9kQ/mZ=";
        const string commentedDbPassword = "RealProdPass!99";
        const string commentedSigningKey = "R7wE3nY9qU5xM6kP2aC7dF4gJ1vB0hT8+LsQ=";

        string tempDir = Path.Combine(
            Path.GetTempPath(),
            "muonroi-sec-g10-wave10-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempDir, "TestApp.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");

            string settingsPath = Path.Combine(tempDir, "appsettings.json");
            await File.WriteAllTextAsync(
                settingsPath,
                $$"""
                {
                  "TokenConfigs": {
                    "SymmetricSecretKey": "{{highEntropyKey}}",
                    "DevPlaceholderKey": "local-test-1234"
                  },
                  // "PostgreSqlConnectionString": "Host=db;Password={{commentedDbPassword}}",
                  // "PlaceholderConn": "Host=db;Password=${DB_PASSWORD};",
                  /* "SigningKey": "{{commentedSigningKey}}" */
                  "AllowedHosts": "*"
                }
                """);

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
                    "appsettings.json:TokenConfigs:SymmetricSecretKey",
                    "appsettings.json:(commented-line-6):ConnectionString",
                    "appsettings.json:(commented-line-8):SigningKey"
                ]);

            foreach (string location in graph.Posture.ExposedConfigSecretLocations)
            {
                location.Should().NotContain(highEntropyKey);
                location.Should().NotContain(commentedDbPassword);
                location.Should().NotContain(commentedSigningKey);
            }

            StaticPolicyAuditor auditor = new();
            IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

            MSecurityFinding secretFinding = findings.Single(f =>
                f.RuleId == MSecurityRuleIds.MSEC004
                && f.Severity == MSecuritySeverity.Critical
                && f.CweId == "CWE-798"
                && f.LocationMember == "appsettings.json");
            secretFinding.Message.Should().Contain("TokenConfigs:SymmetricSecretKey");
            secretFinding.Message.Should().Contain("(commented-line-6):ConnectionString");
            secretFinding.Message.Should().Contain("(commented-line-8):SigningKey");
            secretFinding.Message.Should().NotContain(highEntropyKey);
            secretFinding.Message.Should().NotContain(commentedDbPassword);
            secretFinding.Message.Should().NotContain(commentedSigningKey);
            secretFinding.Evidence.Should().NotBeNull();
            secretFinding.Evidence.Should().NotContain(highEntropyKey);
            secretFinding.Evidence.Should().NotContain(commentedDbPassword);
            secretFinding.Evidence.Should().NotContain(commentedSigningKey);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task G4_Scanner_Infers_ResponseType_From_IActionResult_MResponse_And_Auditor_Flags_LoginOverride_Bypass()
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

            apm.FeatureProviders.Add(new SingleSetControllerFeatureProvider([typeof(AuthRegisterInferenceController)]));
        });

        await using WebApplication app = builder.Build();
        app.MapControllers();
        await app.StartAsync();

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(app.Services);
        await app.StopAsync();

        MApiSecurityEndpointNode registerNode = graph.Endpoints.Single(
            e => e.EndpointId == "POST /api/v1/gap-auth/register");
        registerNode.Transport.ResponseTypeName.Should().Be(typeof(LoginResponseModel).FullName);
        registerNode.Mediator.Should().BeNull();

        MApiSecurityEndpointNode loginNode = graph.Endpoints.Single(
            e => e.EndpointId == "POST /api/v1/gap-auth/login");
        loginNode.Mediator.Should().NotBeNull();
        loginNode.Mediator?.RequestTypeName.Should().Be(typeof(GapLoginCommand).FullName);

        StaticPolicyAuditor auditor = new();
        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

        MSecurityFinding registerFinding = findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "POST /api/v1/gap-auth/register");
        registerFinding.Evidence.Should().Contain("DirectTokenResponse=True");
        registerFinding.Evidence.Should().Contain("BypassesOverriddenLoginFlow=True");
        registerFinding.Message.Should().Contain("bypass login-handler protections");
    }

    [Fact]
    public void Orchestrator_Counts_Medium_UnhandledServerErrors_Merges_Msec202_And_Aggregates_Sandbox_Info()
    {
        List<MSecurityFinding> findings =
        [
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC202,
                Severity = MSecuritySeverity.High,
                OwaspApiCategory = "API5:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-862",
                EndpointId = "POST /api/v1/roles/assign-role",
                Message = "Static bare [Authorize] on assign-role.",
                Evidence = "HttpMethod=POST; MatchedSegment=assign-role",
                IsRuntimeFinding = false
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC202,
                Severity = MSecuritySeverity.Critical,
                OwaspApiCategory = "API5:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-269",
                EndpointId = "POST /api/v1/roles/assign-role",
                Message = "Runtime low-privilege user assigned role.",
                Evidence = "Persona=LowPriv; Status=200",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Medium,
                EndpointId = "POST /api/v1/orders",
                Message = "Unhandled exception on fuzz probe.",
                Evidence = "Cause=ApplicationUnhandledError; Status=HTTP 500",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC303,
                Severity = MSecuritySeverity.Medium,
                EndpointId = "DELETE /api/v1/orders/{id}",
                Message = "Combinatorial flow triggered HTTP 500.",
                Evidence = "Status=500",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Info,
                EndpointId = "GET /api/v1/proxy/a",
                Message = "Sandbox blocked downstream.",
                Evidence = "Cause=DownstreamHttpBlockedInSandbox; Status=HTTP 500",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Info,
                EndpointId = "GET /api/v1/proxy/b",
                Message = "Sandbox blocked downstream.",
                Evidence = "Cause=DownstreamHttpBlockedInSandbox; Status=HTTP 500",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Info,
                EndpointId = "GET /api/v1/proxy/c",
                Message = "Sandbox blocked downstream.",
                Evidence = "Cause=DownstreamHttpBlockedInSandbox; Status=HTTP 500",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC310,
                Severity = MSecuritySeverity.Info,
                EndpointId = "GRPC /sample.ProxyService/Call",
                Message = "Single sandbox blocked downstream.",
                Evidence = "Cause=DownstreamHttpBlockedInSandbox; HttpStatus=500",
                IsRuntimeFinding = true
            }
        ];

        SecurityAuditOrchestrator.ConsolidateFindings(findings);

        // Static + runtime MSEC202 merged into 1 runtime finding with both forensic evidences preserved.
        MSecurityFinding mergedMsec202 = findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "POST /api/v1/roles/assign-role");
        mergedMsec202.IsRuntimeFinding.Should().BeTrue();
        mergedMsec202.Severity.Should().Be(MSecuritySeverity.Critical);
        mergedMsec202.Evidence.Should().Contain("Persona=LowPriv; Status=200");
        mergedMsec202.Evidence.Should().Contain("StaticAuditEvidence=CWE-862: HttpMethod=POST; MatchedSegment=assign-role");

        // 3 MSEC307 sandbox Info rows collapsed to 1 summary finding.
        MSecurityFinding sandboxSummary = findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.Severity == MSecuritySeverity.Info);
        sandboxSummary.CweId.Should().Be("CWE-755");
        sandboxSummary.EndpointId.Should().Be("SANDBOX (3 endpoints)");
        sandboxSummary.Message.Should().Contain("3 unique endpoint(s) (3 probe finding(s))");
        sandboxSummary.Evidence.Should().Contain("Cause=DownstreamHttpBlockedInSandbox");
        sandboxSummary.Evidence.Should().Contain("AffectedEndpointCount=3");
        sandboxSummary.Evidence.Should().Contain("TotalSandboxFindings=3");

        // Single MSEC310 sandbox Info finding preserved untouched.
        findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC310
            && f.Severity == MSecuritySeverity.Info
            && f.EndpointId == "GRPC /sample.ProxyService/Call");

        // Medium MSEC307 and Medium MSEC303 crashes are counted in Coverage.UnhandledServerErrors.
        int unhandledCount = SecurityAuditOrchestrator.CountSimulationUnhandledServerErrors(findings);
        unhandledCount.Should().Be(2);
    }

    [Fact]
    public async Task G10_Scanner_And_Auditor_Flag_Default_Placeholder_Signing_Key_As_High_Skip_Templates_And_Keep_Critical()
    {
        const string placeholderSigningKey = "replace-with-your-32-byte-jwt-signing-key-00";
        const string realSigningKey = "K9vQ2mX8rT4wL7pN3zB6cF1jH5sY0dA2";

        string tempDir = Path.Combine(
            Path.GetTempPath(),
            "muonroi-sec-g10-wave11-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempDir, "TestApp.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");

            string settingsPath = Path.Combine(tempDir, "appsettings.json");
            await File.WriteAllTextAsync(
                settingsPath,
                $$"""
                {
                  "TokenConfigs": {
                    "SymmetricSecretKey": "{{placeholderSigningKey}}",
                    "JwtSecret": "${JWT_SIGNING_KEY}",
                    "SigningKey": "{{realSigningKey}}"
                  }
                }
                """);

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

            graph.Posture.DefaultSigningKeyConfigLocations.Should().BeEquivalentTo(
                ["appsettings.json:TokenConfigs:SymmetricSecretKey"]);
            graph.Posture.ExposedConfigSecretLocations.Should().BeEquivalentTo(
                ["appsettings.json:TokenConfigs:SigningKey"]);

            foreach (string location in graph.Posture.DefaultSigningKeyConfigLocations
                         .Concat(graph.Posture.ExposedConfigSecretLocations))
            {
                location.Should().NotContain(placeholderSigningKey);
                location.Should().NotContain(realSigningKey);
            }

            StaticPolicyAuditor auditor = new();
            IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

            MSecurityFinding defaultKeyFinding = findings.Single(f =>
                f.RuleId == MSecurityRuleIds.MSEC004
                && f.Severity == MSecuritySeverity.High
                && f.CweId == "CWE-798"
                && f.LocationMember == "appsettings.json");
            defaultKeyFinding.OwaspApiCategory.Should().Be("API8:2023");
            defaultKeyFinding.OwaspTop10Category.Should().Be("A02:2025");
            defaultKeyFinding.EndpointId.Should().Be("HOST");
            defaultKeyFinding.IsRuntimeFinding.Should().BeFalse();
            defaultKeyFinding.Message.Should().Contain("TokenConfigs:SymmetricSecretKey");
            defaultKeyFinding.Message.Should().NotContain(placeholderSigningKey);
            defaultKeyFinding.Evidence.Should().Contain("ConfigFile=appsettings.json");
            defaultKeyFinding.Evidence.Should().Contain("KeyKind=DefaultSigningKey");
            defaultKeyFinding.Evidence.Should().Contain("RedactedKeyPaths=TokenConfigs:SymmetricSecretKey");
            defaultKeyFinding.Evidence.Should().NotContain(placeholderSigningKey);

            MSecurityFinding criticalKeyFinding = findings.Single(f =>
                f.RuleId == MSecurityRuleIds.MSEC004
                && f.Severity == MSecuritySeverity.Critical
                && f.CweId == "CWE-798"
                && f.LocationMember == "appsettings.json");
            criticalKeyFinding.Message.Should().Contain("TokenConfigs:SigningKey");
            criticalKeyFinding.Message.Should().NotContain(realSigningKey);
            criticalKeyFinding.Evidence.Should().NotContain(realSigningKey);

            findings.Should().NotContain(f =>
                (f.Message != null && f.Message.Contains("JwtSecret", StringComparison.Ordinal))
                || (f.Evidence != null && f.Evidence.Contains("JwtSecret", StringComparison.Ordinal)));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Orchestrator_ConsolidateFindings_Sandbox_Summary_Distinguishes_Unique_Endpoints_From_Probe_Findings()
    {
        List<MSecurityFinding> findings =
        [
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Info,
                EndpointId = "GET /api/v1/proxy/a",
                Message = "Sandbox blocked downstream (probe 1).",
                Evidence = "Cause=DownstreamHttpBlockedInSandbox; Status=HTTP 500",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Info,
                EndpointId = "GET /api/v1/proxy/a",
                Message = "Sandbox blocked downstream (probe 2).",
                Evidence = "Cause=DownstreamHttpBlockedInSandbox; Status=HTTP 500",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Info,
                EndpointId = "GET /api/v1/proxy/b",
                Message = "Sandbox blocked downstream (probe 1).",
                Evidence = "Cause=DownstreamHttpBlockedInSandbox; Status=HTTP 500",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Info,
                EndpointId = "GET /api/v1/proxy/b",
                Message = "Sandbox blocked downstream (probe 2).",
                Evidence = "Cause=DownstreamHttpBlockedInSandbox; Status=HTTP 500",
                IsRuntimeFinding = true
            }
        ];

        SecurityAuditOrchestrator.ConsolidateFindings(findings);

        MSecurityFinding summary = findings.Should().ContainSingle().Subject;
        summary.RuleId.Should().Be(MSecurityRuleIds.MSEC307);
        summary.Severity.Should().Be(MSecuritySeverity.Info);
        summary.CweId.Should().Be("CWE-755");
        summary.EndpointId.Should().Be("SANDBOX (2 endpoints)");
        summary.Message.Should().Contain("2 unique endpoint(s) (4 probe finding(s))");
        summary.Message.Should().Contain("endpoints: GET /api/v1/proxy/a, GET /api/v1/proxy/b");
        summary.Evidence.Should().Be(
            "Cause=DownstreamHttpBlockedInSandbox; AffectedEndpointCount=2; TotalSandboxFindings=4; Endpoints=[GET /api/v1/proxy/a, GET /api/v1/proxy/b]");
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

    public sealed class MResponse<T>
    {
        public T? Result { get; set; }
    }

    public sealed class LoginResponseModel
    {
        public string AccessToken { get; set; } = string.Empty;
    }

    public sealed class GapRegisterInputDto
    {
        public string Email { get; set; } = string.Empty;

        public string Password { get; set; } = string.Empty;
    }

    public sealed class GapLoginRequest
    {
        public string Email { get; set; } = string.Empty;

        public string Password { get; set; } = string.Empty;
    }

    public sealed record GapLoginCommand(string Email, string Password) : IRequest<string>;

    public abstract class BaseGapAuthController : ControllerBase
    {
        [AllowAnonymous]
        [HttpPost("register")]
        public async Task<IActionResult> Register([FromBody] GapRegisterInputDto input)
        {
            await Task.Yield();
            MResponse<LoginResponseModel> response = new()
            {
                Result = new LoginResponseModel { AccessToken = input.Email }
            };
            return Ok(response);
        }
    }

    [ApiController]
    [Route("api/v1/gap-auth")]
    public sealed class AuthRegisterInferenceController : BaseGapAuthController
    {
        [AllowAnonymous]
        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] GapLoginRequest input)
        {
            await Task.Yield();
            GapLoginCommand command = new(input.Email, input.Password);
            return Ok(command.Email);
        }
    }

    private sealed class SingleSetControllerFeatureProvider(IReadOnlyCollection<Type> controllerTypes)
        : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo)
            => controllerTypes.Contains(typeInfo.AsType());
    }
}
