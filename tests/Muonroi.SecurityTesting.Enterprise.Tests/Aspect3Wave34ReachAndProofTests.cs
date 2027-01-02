using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Aspect 3 Wave 3.4 Enterprise regression tests covering:
/// 1. GAP 118-1: Complete runtime dependency decoupling — <c>Muonroi.SecurityTesting.Enterprise</c>
///    references ZERO runtime Muonroi implementation assemblies (<c>Core</c>, <c>Mediator</c>,
///    <c>Tenancy.Core</c>, <c>Logging</c>, <c>Governance</c>, <c>Mapper</c>, <c>Auth</c>, <c>AuthZ</c>,
///    <c>Messaging.Abstractions</c>, <c>BackgroundJobs.Abstractions</c>, <c>Extensions.Muonroi</c>).
/// 2. B-5, B-6, B-7: Live end-to-end reach for route/query parameter 400 repair (<c>GET /drivers/{customerNo}</c>,
///    <c>GET /entry-exit-histories/{key}</c>), colon-delimited single and multi allowed values (<c>: GateIn</c>,
///    <c>: Driver, SubDriver</c>), and whitebox B-7 positional char + static set constraints (<c>phone</c>, <c>gender</c>).
/// </summary>
public sealed class Aspect3Wave34ReachAndProofTests
{
    [Fact]
    public void Gap118_1_EnterpriseScannerAssembly_DoesNotReferenceMuonroiRuntimeImplementations()
    {
        Assembly enterpriseAsm = typeof(StatefulCrudAttackRunner).Assembly;
        string[] referencedNames = enterpriseAsm
            .GetReferencedAssemblies()
            .Select(static a => a.Name ?? string.Empty)
            .ToArray();

        string[] forbiddenRuntimePackages =
        [
            "Muonroi.Auth",
            "Muonroi.AuthZ",
            "Muonroi.Core",
            "Muonroi.Mediator",
            "Muonroi.Tenancy.Core",
            "Muonroi.Logging",
            "Muonroi.Logging.Core",
            "Muonroi.Governance",
            "Muonroi.Governance.Enterprise",
            "Muonroi.Mapper",
            "Muonroi.Messaging.Abstractions",
            "Muonroi.BackgroundJobs.Abstractions",
            "Muonroi.Data.EntityFrameworkCore",
            "Muonroi.SecurityTesting.Extensions.Muonroi"
        ];

        foreach (string forbidden in forbiddenRuntimePackages)
        {
            referencedNames.Should().NotContain(
                n => string.Equals(n, forbidden, StringComparison.OrdinalIgnoreCase),
                $"GAP 118-1: Muonroi.SecurityTesting.Enterprise must NOT reference runtime package '{forbidden}' so NuGet never lifts the target app's pinned version");
        }
    }

    [Fact]
    public async Task WorkstreamB5_B6_B7_LiveOeehStyleEndpoints_Reach100PercentViaRouteQueryColonAndPositionalConstraints()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("TestScheme")
            .AddScheme<AuthenticationSchemeOptions, Wave34HeaderAuthHandler>("TestScheme", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(Wave34OeehController).Assembly);

        await using WebApplication app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();

        MApiSecurityGraph fullGraph = new ApiAnatomyScanner().Scan(app.Services);
        MApiSecurityGraph oeehGraph = new()
        {
            ApplicationName = "Wave34OeehVariantApp",
            Endpoints = fullGraph.Endpoints
                .Where(static e => e.Transport.RouteTemplate.Contains("wave34-oeeh", StringComparison.OrdinalIgnoreCase))
                .ToList()
        };

        oeehGraph.Endpoints.Should().HaveCount(4);

        // Strip whitebox constraints on the 2 GET route-parameter endpoints so B-5 runtime 400 route repair
        // is proven end-to-end even when validation lives behind an external gateway/unscanned layer!
        foreach (MApiSecurityEndpointNode ep in oeehGraph.Endpoints)
        {
            if (string.Equals(ep.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            {
                ep.ValidationAndStorage.FieldConstraints = [];
            }
        }

        Wave34HeaderAuthAdapter adapter = new();
        EnterpriseSecurityAuditOptions cfg = new()
        {
            AuthAdapter = adapter,
            AuditProfile = SecurityAuditProfile.SingleTenant,
            TenantAId = "default",
            TenantBId = "default",
            UserAId = "owner-1",
            UserBId = "viewer-2",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(cfg);
        DelegateEnterpriseHostContext hostContext = new(app.Services, () => app.GetTestClient());

        _ = await runner.RunAsync(hostContext, oeehGraph, CancellationToken.None);

        hostContext.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTelemetry)
            .Should().BeTrue();
        SecurityOwnerBaselineTelemetry telemetry = (SecurityOwnerBaselineTelemetry)rawTelemetry!;

        telemetry.AuthenticatedOwnerEndpointsTotal.Should().Be(4);
        telemetry.AuthenticatedOwnerEndpointsReached.Should().Be(
            4,
            $"B-5 (route/query repair), B-6 (colon single/multi values), and B-7 (positional phone + static gender set) must reach all 4/4 endpoints; misses={string.Join(", ", telemetry.OwnerBaselineNon2xxReasons.Select(static kv => $"{kv.Key}={kv.Value}"))}");
    }

    private static StatefulCrudAttackRunner CreateRunner(EnterpriseSecurityAuditOptions options)
    {
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx, null, null);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(Microsoft.Extensions.Options.Options.Create(options));

        return new StatefulCrudAttackRunner(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            Microsoft.Extensions.Options.Options.Create(options));
    }

    private sealed class Wave34HeaderAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-User", out Microsoft.Extensions.Primitives.StringValues userHeader)
                || string.IsNullOrWhiteSpace(userHeader.ToString()))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            string user = userHeader.ToString();
            Claim[] claims = [new(ClaimTypes.NameIdentifier, user), new(ClaimTypes.Name, user), new(ClaimTypes.Role, "Admin")];
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
        }
    }

    private sealed class Wave34HeaderAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "TestScheme";
        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.AuthorizedOwner or SecurityPersonaDescriptor.Anonymous;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                SubjectUserId = "owner-1",
                ClaimTenantId = "default",
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-Test-User"] = "owner-1" }
            });
        }
    }

    private sealed class DelegateEnterpriseHostContext(
        IServiceProvider services,
        Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
    }
}

public sealed class Wave34OeehCreateDriverDto
{
    public string DriverType { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string Gender { get; set; } = string.Empty;
}

[ApiController]
[Authorize]
[Route("api/v1/wave34-oeeh")]
public sealed class Wave34OeehController : ControllerBase
{
    private static readonly HashSet<string> AllowedGenders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Male",
        "Female"
    };

    [HttpGet("drivers/{customerNo}")]
    public IActionResult GetDriver(string customerNo)
    {
        if (string.IsNullOrWhiteSpace(customerNo)
            || customerNo.Length != 12
            || !customerNo.All(char.IsAsciiDigit))
        {
            return new ContentResult
            {
                StatusCode = StatusCodes.Status400BadRequest,
                ContentType = "text/plain",
                Content = "CCCD phải gồm đúng 12 chữ số."
            };
        }

        return Ok(new { customerNo });
    }

    [HttpGet("entry-exit-histories/{key}")]
    public IActionResult GetHistory(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 20)
        {
            return new ContentResult
            {
                StatusCode = StatusCodes.Status400BadRequest,
                ContentType = "text/plain",
                Content = "Mã tra cứu không được vượt quá 20 ký tự."
            };
        }

        return Ok(new { key });
    }

    [HttpGet("gates")]
    public IActionResult GetByGateDirection([FromQuery] string direction)
    {
        if (!string.Equals(direction, "GateIn", StringComparison.OrdinalIgnoreCase))
        {
            return new ContentResult
            {
                StatusCode = StatusCodes.Status400BadRequest,
                ContentType = "text/plain",
                Content = "Hướng cổng phải là một trong các giá trị: GateIn"
            };
        }

        return Ok(new { direction });
    }

    [HttpPost("drivers")]
    public IActionResult CreateDriver([FromBody] Wave34OeehCreateDriverDto dto)
    {
        if (dto.Phone is null
            || dto.Phone.Length != 10
            || dto.Phone[0] != '0'
            || dto.Phone[1] is < '3' or > '9'
            || !dto.Phone.All(char.IsAsciiDigit))
        {
            return new ContentResult
            {
                StatusCode = StatusCodes.Status400BadRequest,
                ContentType = "text/plain",
                Content = "Số điện thoại không hợp lệ."
            };
        }

        if (string.IsNullOrWhiteSpace(dto.Gender) || !AllowedGenders.Contains(dto.Gender))
        {
            return new ContentResult
            {
                StatusCode = StatusCodes.Status400BadRequest,
                ContentType = "text/plain",
                Content = "Giới tính không hợp lệ."
            };
        }

        if (!string.Equals(dto.DriverType, "Driver", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(dto.DriverType, "SubDriver", StringComparison.OrdinalIgnoreCase))
        {
            return new ContentResult
            {
                StatusCode = StatusCodes.Status400BadRequest,
                ContentType = "text/plain",
                Content = "Vai trò phải là một trong các giá trị: Driver, SubDriver"
            };
        }

        return Ok(new { created = true, dto.DriverType, dto.Phone, dto.Gender });
    }
}
