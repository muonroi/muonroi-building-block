using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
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

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Aspect 3 Wave 3.5 verification tests covering:
/// 1. Workstream B-8: FluentValidation <c>Must</c>/<c>Matches</c>/<c>When</c> IL extraction for
///    string equality sets (<c>is "male" or "female" or "other"</c>), numeric <c>TryParse</c> + bounds
///    (<c>int.TryParse</c>, <c>double.TryParse</c>), and <c>[GeneratedRegex]</c> methods, even when
///    error middleware masks every validation failure as a uniform <c>"The request is invalid."</c>.
/// 2. Workstream B-8 miss classification: business-state and entity-lookup 400s classify as
///    <c>UnresolvedId</c> / <c>BusinessRuleRejected</c> instead of <c>ValidationRejected</c>.
/// 3. Reach denominator transparency: <c>AuthenticatedGraphEndpointsTotal</c>,
///    <c>AuthenticatedGraphOwnerReach</c>, <c>PhaseProbedOwnerEndpointsTotal</c>, and
///    <c>PhaseProbedOwnerReach</c> are emitted alongside <c>OwnerReach</c>.
/// </summary>
public sealed class Aspect3Wave35ReachAndLicenseTests
{
    [Fact]
    public async Task WorkstreamB8_FluentValidationLambdasWithUniformErrorMiddleware_Reach200AndClassifyBusinessStateMisses()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddAuthentication("TestScheme")
            .AddScheme<AuthenticationSchemeOptions, Wave35HeaderAuthHandler>("TestScheme", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddScoped<IValidator<Wave35WebBffOrderDto>, Wave35WebBffOrderDtoValidator>();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(Wave35WebBffController).Assembly);

        await using WebApplication app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();

        MApiSecurityGraph fullGraph = new ApiAnatomyScanner().Scan(app.Services);
        MApiSecurityGraph bffGraph = new()
        {
            ApplicationName = "Wave35WebBffVariantApp",
            Endpoints = fullGraph.Endpoints
                .Where(static e => e.Transport.RouteTemplate.Contains("wave35-bff", StringComparison.OrdinalIgnoreCase))
                .ToList()
        };

        bffGraph.Endpoints.Should().HaveCount(4);

        // Verify FluentValidation Must/GeneratedRegex IL extraction populated FieldConstraints on POST /orders!
        MApiSecurityEndpointNode createOrderEp = bffGraph.Endpoints
            .Single(static e => e.Transport.RouteTemplate.EndsWith("/orders", StringComparison.OrdinalIgnoreCase));

        MFieldConstraintDescriptor? genderConstraint = createOrderEp.ValidationAndStorage.FieldConstraints
            .FirstOrDefault(static c => string.Equals(c.FieldPath, nameof(Wave35WebBffOrderDto.Gender), StringComparison.OrdinalIgnoreCase));
        genderConstraint.Should().NotBeNull();
        genderConstraint!.AllowedValues.Should().Contain(["male", "female", "other"]);

        MFieldConstraintDescriptor? durationConstraint = createOrderEp.ValidationAndStorage.FieldConstraints
            .FirstOrDefault(static c => string.Equals(c.FieldPath, nameof(Wave35WebBffOrderDto.DurationDays), StringComparison.OrdinalIgnoreCase));
        durationConstraint.Should().NotBeNull();
        durationConstraint!.ParsedNumericKind.Should().Be("int");
        durationConstraint.GreaterThanOrEqual.Should().Be(0m);

        MFieldConstraintDescriptor? taxConstraint = createOrderEp.ValidationAndStorage.FieldConstraints
            .FirstOrDefault(static c => string.Equals(c.FieldPath, nameof(Wave35WebBffOrderDto.TaxRate), StringComparison.OrdinalIgnoreCase));
        taxConstraint.Should().NotBeNull();
        taxConstraint!.ParsedNumericKind.Should().Be("double");
        taxConstraint.GreaterThanOrEqual.Should().Be(0m);

        MFieldConstraintDescriptor? phoneConstraint = createOrderEp.ValidationAndStorage.FieldConstraints
            .FirstOrDefault(static c => string.Equals(c.FieldPath, nameof(Wave35WebBffOrderDto.PhoneNumber), StringComparison.OrdinalIgnoreCase));
        phoneConstraint.Should().NotBeNull();
        phoneConstraint!.RegexPattern.Should().Be(@"^0[35789]\d{8}$");

        // Run StatefulCrudAttackRunner live against all 4 endpoints.
        EnterpriseSecurityAuditOptions cfg = new()
        {
            AuthAdapter = new Wave35HeaderAuthAdapter(),
            AuditProfile = SecurityAuditProfile.SingleTenant,
            TenantAId = "default",
            TenantBId = "default",
            UserAId = "owner-1",
            UserBId = "viewer-2",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(cfg);
        DelegateEnterpriseHostContext hostContext = new(app.Services, () => app.GetTestClient());
        _ = await runner.RunAsync(hostContext, bffGraph, CancellationToken.None);

        hostContext.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTelemetry)
            .Should().BeTrue();
        SecurityOwnerBaselineTelemetry telemetry = (SecurityOwnerBaselineTelemetry)rawTelemetry!;

        // POST /orders MUST reach HTTP 200 despite uniform "The request is invalid." error masking!
        telemetry.AuthenticatedOwnerEndpointsReached.Should().Be(
            1,
            $"POST /orders must reach 200 via B-8 FluentValidation IL extraction; reasons={string.Join("; ", telemetry.OwnerBaselineNon2xxReasons.Select(static kv => $"{kv.Key}={kv.Value}"))}");

        // The 3 business-state / lookup misses MUST classify as UnresolvedId (2) and BusinessRuleRejected (1), NOT ValidationRejected!
        telemetry.OwnerReachMisses.Should().NotContainKey("ValidationRejected");
        telemetry.OwnerReachMisses.GetValueOrDefault("UnresolvedId").Should().Be(2);
        telemetry.OwnerReachMisses.GetValueOrDefault("BusinessRuleRejected").Should().Be(1);

        // Denominator transparency metrics MUST be populated cleanly.
        telemetry.AuthenticatedGraphEndpointsTotal.Should().Be(4);
        telemetry.AuthenticatedGraphOwnerReach.Should().Be(0.25);
        telemetry.PhaseProbedOwnerEndpointsTotal.Should().BeGreaterThan(0);
        telemetry.OwnerReachDenominatorDefinition.Should().NotBeNullOrWhiteSpace();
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

    private sealed class Wave35HeaderAuthHandler(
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

    private sealed class Wave35HeaderAuthAdapter : ISecurityAuthAdapter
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

public sealed class Wave35WebBffOrderDto
{
    public string Gender { get; set; } = string.Empty;
    public string DurationDays { get; set; } = string.Empty;
    public string TaxRate { get; set; } = string.Empty;
    public string PhoneNumber { get; set; } = string.Empty;
}

public sealed partial class Wave35WebBffOrderDtoValidator : AbstractValidator<Wave35WebBffOrderDto>
{
    public Wave35WebBffOrderDtoValidator()
    {
        RuleFor(x => x.Gender)
            .NotEmpty()
            .Must(g => g is "male" or "female" or "other");

        RuleFor(x => x.DurationDays)
            .NotEmpty()
            .Must(x => int.TryParse(x, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v >= 0);

        RuleFor(x => x.TaxRate)
            .NotEmpty()
            .Must(x => double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v >= 0);

        RuleFor(x => x.PhoneNumber)
            .NotEmpty()
            .Must(p => PhoneNumberRegex().IsMatch(p));
    }

    [GeneratedRegex(@"^0[35789]\d{8}$")]
    private static partial Regex PhoneNumberRegex();
}

[ApiController]
[Authorize]
[Route("api/v1/wave35-bff")]
public sealed class Wave35WebBffController(IValidator<Wave35WebBffOrderDto> validator) : ControllerBase
{
    [HttpPost("orders")]
    public async Task<IActionResult> CreateOrder([FromBody] Wave35WebBffOrderDto dto)
    {
        FluentValidation.Results.ValidationResult vr = await validator.ValidateAsync(dto);
        if (!vr.IsValid)
        {
            // Simulate web-bff error middleware masking every field error with "The request is invalid.".
            Dictionary<string, string[]> masked = vr.Errors
                .GroupBy(static e => e.PropertyName)
                .ToDictionary(static g => g.Key, static _ => new[] { "The request is invalid." });
            return BadRequest(new { title = "The request is invalid.", errors = masked });
        }

        return Ok(new { ok = true, dto.Gender, dto.DurationDays, dto.TaxRate, dto.PhoneNumber });
    }

    [HttpPost("site-order-lookup")]
    public IActionResult LookupOrderInSite([FromBody] Wave35WebBffOrderDto _)
        => BadRequest(new { message = "Order not found in the selected site" });

    [HttpPost("eir-plan-lookup")]
    public IActionResult LookupPlanByEir([FromBody] Wave35WebBffOrderDto _)
        => BadRequest(new { detail = "plan not found by EIR at this site" });

    [HttpPost("batch-plans")]
    public IActionResult BatchPlans([FromBody] Wave35WebBffOrderDto _)
        => BadRequest(new { message = "Select 1 to 100 plans" });
}
