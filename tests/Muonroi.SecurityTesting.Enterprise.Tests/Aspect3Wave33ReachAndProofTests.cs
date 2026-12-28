using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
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
/// Aspect 3 Wave 3.3 Enterprise regression tests covering:
/// 1. 5b (P0 Proof): Role-matrix read guarded by an inline per-object View ACL open to everyone
///    next to Edit/List-only refusing siblings -> 0 <c>MSEC102</c> findings (<c>ObjectLevelAclPassed</c>).
/// 2. B-1: Top-level collection (<c>IList&lt;int&gt;</c>, <c>List&lt;int&gt;</c>) and primitive (<c>string</c>)
///    request bodies synthesize JSON arrays/primitives rather than <c>{}</c>.
/// 3. B-2: <c>text/plain</c> 400 error bodies feed into repair hints and classify into
///    <c>BusinessRuleRejected</c> / <c>FeatureGated</c> vs <c>ValidationRejected</c>.
/// 4. B-3: Language-independent (Vietnamese) 400 validation repair with differential single-field
///    probing converges to HTTP 200 without English property names in the error message.
/// 5. GAP 118-1: <c>Muonroi.SecurityTesting.Enterprise</c> has zero assembly reference to
///    <c>Muonroi.Auth</c>, <c>Muonroi.AuthZ</c>, or <c>Muonroi.Data.EntityFrameworkCore</c>.
/// </summary>
public sealed class Aspect3Wave33ReachAndProofTests
{
    // =========================================================================
    // 5b Generated Variant: Per-Object View ACL Open to Everyone Next to Edit-Only Export Sibling -> 0 MSEC102
    // =========================================================================

    [Fact]
    public async Task Proof5b_Variant_InlineObjectLevelViewAclNextToEditExportSiblings_EmitsZeroMsec102()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("TestScheme")
            .AddScheme<AuthenticationSchemeOptions, Wave33HeaderAuthHandler>("TestScheme", _ => { });
        builder.Services.AddAuthorization(static o =>
        {
            o.AddPolicy("EditDocument", static p => p.RequireRole("Editor", "Admin"));
            o.AddPolicy("ListDocuments", static p => p.RequireRole("Admin"));
        });
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(Wave33ObjectAclDocumentController).Assembly);

        await using WebApplication app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();

        using HttpClient client = app.GetTestClient();
        MApiSecurityGraph fullGraph = new ApiAnatomyScanner().Scan(app.Services);
        MApiSecurityGraph docGraph = new()
        {
            ApplicationName = "ObjectAclVariantApp",
            Endpoints = fullGraph.Endpoints
                .Where(static e => e.Transport.RouteTemplate.Contains("wave33-acl-docs", StringComparison.OrdinalIgnoreCase))
                .ToList()
        };

        docGraph.Endpoints.Should().HaveCount(3, "fixture must register View (inline ACL), Export (Edit policy), and List (List policy)");

        Wave33HeaderAuthAdapter authAdapter = new();
        EnterpriseSecurityAuditOptions cfg = new()
        {
            AuthAdapter = authAdapter,
            AuditProfile = SecurityAuditProfile.StandardAspNetCore,
            TenantAId = "tenant-a",
            TenantBId = "tenant-b",
            UserAId = "admin-a",
            UserBId = "viewer-b",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(cfg);
        DelegateEnterpriseHostContext hostContext = new(app.Services, () => app.GetTestClient());

        var result = await runner.RunAsync(
            hostContext,
            docGraph,
            CancellationToken.None);

        result.Findings
            .Where(static f => string.Equals(f.RuleId, MSecurityRuleIds.MSEC102, StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty(
                "5b: per-object View ACL open to everyone next to Edit/List-only siblings must NEVER emit false MSEC102");

        result.OracleVerifications.Should().Contain(
            static v => string.Equals(v.RuleId, MSecurityRuleIds.MSEC102, StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.Contains("wave33-acl-docs/{id", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "ObjectLevelAclPassed", StringComparison.OrdinalIgnoreCase),
            "5b: inline object-level ACL read must be recorded transparently as ObjectLevelAclPassed");
    }

    // =========================================================================
    // B-1: Top-Level Collection (IList<int>, List<int>) and Primitive Bodies
    // =========================================================================

    [Fact]
    public void WorkstreamB1_BuildJsonPayloadNode_EmitsJsonArrayForTopLevelCollectionAndScalarForPrimitive()
    {
        EnterpriseSecurityAuditOptions opts = new();
        SensitiveLeakLogSpy spy = new();

        MApiSecurityEndpointNode listEndpoint = new()
        {
            EndpointId = "POST /api/v1/series/like",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/series/like",
                RequestBodyTypeName = typeof(IList<int>).FullName,
                Parameters =
                [
                    new MApiParameterDescriptor
                    {
                        Name = "ids",
                        Source = "Body",
                        TypeName = typeof(IList<int>).FullName ?? "System.Collections.Generic.IList`1[System.Int32]"
                    }
                ]
            }
        };

        Dictionary<string, IReadOnlyList<string>> discovered = new(StringComparer.OrdinalIgnoreCase)
        {
            ["series"] = ["42", "43"]
        };

        JsonNode? listNode = EndpointPayloadSynthesizer.BuildJsonPayloadNode(
            listEndpoint,
            opts,
            spy,
            discoveredResourceIds: discovered);

        listNode.Should().BeOfType<JsonArray>("B-1: IList<int> body must synthesize a JSON array, not {}");
        JsonArray arr = (JsonArray)listNode!;
        arr.Count.Should().BeGreaterThanOrEqualTo(1);
        arr[0]!.GetValue<long>().Should().Be(42L);

        MApiSecurityEndpointNode primitiveEndpoint = new()
        {
            EndpointId = "POST /api/v1/flags/set",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/flags/set",
                RequestBodyTypeName = typeof(string).FullName,
                Parameters =
                [
                    new MApiParameterDescriptor
                    {
                        Name = "flagName",
                        Source = "Body",
                        TypeName = typeof(string).FullName ?? "System.String"
                    }
                ]
            }
        };

        JsonNode? primNode = EndpointPayloadSynthesizer.BuildJsonPayloadNode(primitiveEndpoint, opts, spy);
        primNode.Should().BeAssignableTo<JsonValue>("B-1: [FromBody] string body must synthesize a JSON string value, not {}");
        primNode!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
    }

    // =========================================================================
    // B-2: text/plain 400 Error Bodies + BusinessRuleRejected / FeatureGated Sub-Reasons
    // =========================================================================

    [Fact]
    public void WorkstreamB2_ClassifyOwnerClientMissSubReason_SplitsBusinessRuleAndFeatureGatedFromValidation()
    {
        StatefulCrudAttackRunner.ClassifyOwnerClientMissSubReason(400, "user-already-confirmed")
            .Should().Be("BusinessRuleRejected");
        StatefulCrudAttackRunner.ClassifyOwnerClientMissSubReason(400, "\"cannot-delete-admin\"")
            .Should().Be("BusinessRuleRejected");
        StatefulCrudAttackRunner.ClassifyOwnerClientMissSubReason(400, "feature-not-licensed")
            .Should().Be("FeatureGated");
        StatefulCrudAttackRunner.ClassifyOwnerClientMissSubReason(400, "\"requires-license\"")
            .Should().Be("FeatureGated");
        StatefulCrudAttackRunner.ClassifyOwnerClientMissSubReason(400, "CCCD phải gồm đúng 12 chữ số.")
            .Should().Be("ValidationRejected");
        StatefulCrudAttackRunner.ClassifyOwnerClientMissSubReason(
                400,
                "{\"title\":\"One or more validation errors occurred.\",\"errors\":{\"ids\":[\"The ids field is required.\"]}}")
            .Should().Be("ValidationRejected");
    }

    // =========================================================================
    // B-1 + B-2 + B-3 Live End-to-End: Top-Level Collection + Plain-Text Misses + Vietnamese Differential Repair
    // =========================================================================

    [Fact]
    public async Task WorkstreamB1_B2_B3_LiveApp_CollectionBody_PlainTextMisses_AndVietnameseDifferentialRepair()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("TestScheme")
            .AddScheme<AuthenticationSchemeOptions, Wave33HeaderAuthHandler>("TestScheme", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(Wave33WorkstreamBController).Assembly);

        await using WebApplication app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();

        using HttpClient client = app.GetTestClient();
        MApiSecurityGraph fullGraph = new ApiAnatomyScanner().Scan(app.Services);
        MApiSecurityGraph wbGraph = new()
        {
            ApplicationName = "WorkstreamBApp",
            Endpoints = fullGraph.Endpoints
                .Where(static e => e.Transport.RouteTemplate.Contains("wave33-wb", StringComparison.OrdinalIgnoreCase))
                .ToList()
        };

        // Strip whitebox B-4 constraints on the Vietnamese endpoint to PROVE B-3 differential 400 repair works standalone!
        foreach (MApiSecurityEndpointNode ep in wbGraph.Endpoints)
        {
            if (ep.Transport.RouteTemplate.Contains("vn-register", StringComparison.OrdinalIgnoreCase))
            {
                ep.ValidationAndStorage.FieldConstraints = [];
            }
        }

        Wave33HeaderAuthAdapter authAdapter = new();
        EnterpriseSecurityAuditOptions cfg = new()
        {
            AuthAdapter = authAdapter,
            AuditProfile = SecurityAuditProfile.StandardAspNetCore,
            TenantAId = "tenant-a",
            TenantBId = "tenant-b",
            UserAId = "admin-a",
            UserBId = "viewer-b",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(cfg);
        DelegateEnterpriseHostContext hostContext = new(app.Services, () => app.GetTestClient());

        _ = await runner.RunAsync(hostContext, wbGraph, CancellationToken.None);

        hostContext.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTelemetry)
            .Should().BeTrue();
        SecurityOwnerBaselineTelemetry telemetry = (SecurityOwnerBaselineTelemetry)rawTelemetry!;

        // 1. Top-level List<int> endpoint AND Vietnamese plain-text 400 endpoint must BOTH reach HTTP 200!
        telemetry.AuthenticatedOwnerEndpointsReached.Should().BeGreaterThanOrEqualTo(2,
            "B-1 (POST List<int>) and B-3 (Vietnamese plain-text 400 differential repair) must both reach HTTP 200");

        // 2. Plain-text 400 business-state and license refusals must land in BusinessRuleRejected & FeatureGated!
        telemetry.OwnerReachMisses.Should().ContainKey("BusinessRuleRejected");
        telemetry.OwnerReachMisses.Should().ContainKey("FeatureGated");

        // 3. Exact accounting invariant: Reached + sum(OwnerReachMisses) == Total.
        int totalMisses = telemetry.OwnerReachMisses.Values.Sum();
        (telemetry.AuthenticatedOwnerEndpointsReached + totalMisses)
            .Should().Be(telemetry.AuthenticatedOwnerEndpointsTotal);
    }

    // =========================================================================
    // GAP 118-1: Muonroi.SecurityTesting.Enterprise MUST NOT reference Muonroi.Auth / Muonroi.AuthZ
    // =========================================================================

    [Fact]
    public void Gap118_1_EnterpriseScannerAssembly_DoesNotReferenceMuonroiAuthOrAuthZ()
    {
        Assembly enterpriseAsm = typeof(StatefulCrudAttackRunner).Assembly;
        string[] referencedNames = enterpriseAsm
            .GetReferencedAssemblies()
            .Select(static a => a.Name ?? string.Empty)
            .ToArray();

        referencedNames.Should().NotContain(
            static n => string.Equals(n, "Muonroi.Auth", StringComparison.OrdinalIgnoreCase),
            "GAP 118-1: Enterprise scanner must not directly reference Muonroi.Auth so NuGet never lifts the target app's Auth version");
        referencedNames.Should().NotContain(
            static n => string.Equals(n, "Muonroi.AuthZ", StringComparison.OrdinalIgnoreCase),
            "GAP 118-1: Enterprise scanner must not directly reference Muonroi.AuthZ");
        referencedNames.Should().NotContain(
            static n => string.Equals(n, "Muonroi.Data.EntityFrameworkCore", StringComparison.OrdinalIgnoreCase),
            "GAP 118-1: Enterprise scanner must not directly reference Muonroi.Data.EntityFrameworkCore");
    }

    // =========================================================================
    // Test Controllers & Auth Fixtures
    // =========================================================================

    private sealed class Wave33HeaderAuthHandler(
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
            string role = Request.Headers.TryGetValue("X-Test-Role", out Microsoft.Extensions.Primitives.StringValues roleHeader)
                ? roleHeader.ToString()
                : "Viewer";

            Claim[] claims =
            [
                new(ClaimTypes.NameIdentifier, user),
                new(ClaimTypes.Name, user),
                new(ClaimTypes.Role, role)
            ];
            ClaimsIdentity identity = new(claims, Scheme.Name);
            ClaimsPrincipal principal = new(identity);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }

    private sealed class Wave33HeaderAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "TestScheme";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.Anonymous
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole
                or SecurityPersonaDescriptor.IntraTenantNonOwner;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            bool isOwner = request.Persona == SecurityPersonaDescriptor.AuthorizedOwner;
            string userId = isOwner ? "admin-a" : "viewer-b";
            string role = isOwner ? "Admin" : "Viewer";
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                SubjectUserId = userId,
                ClaimTenantId = "tenant-a",
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Test-User"] = userId,
                    ["X-Test-Role"] = role
                }
            });
        }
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

    private sealed class DelegateEnterpriseHostContext(
        IServiceProvider services,
        Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
    }
}

[ApiController]
[Authorize]
[Route("api/v1/wave33-acl-docs")]
public sealed class Wave33ObjectAclDocumentController : ControllerBase
{
    private static bool IsAuthorized(ClaimsPrincipal user, string entityAcl, string permission) =>
        string.Equals(permission, "View", StringComparison.OrdinalIgnoreCase)
        && entityAcl.Contains("AllUsers", StringComparison.OrdinalIgnoreCase);

    [HttpGet("{id:int}")]
    public IActionResult GetById(int id)
    {
        string objectViewAcl = "AllUsers,Editors,Admins";
        if (!IsAuthorized(User, objectViewAcl, "View"))
        {
            return Forbid();
        }

        return Ok(new { Id = id, Title = "Shared Knowledge Page", OwnerUserId = "admin-a" });
    }

    [HttpGet("export")]
    [Authorize(Policy = "EditDocument")]
    public IActionResult Export([FromQuery] int id = 1) => Ok(new { Id = id, Format = "pdf" });

    [HttpGet("list")]
    [Authorize(Policy = "ListDocuments")]
    public IActionResult ListAll() => Ok(new[] { new { Id = 1, Title = "Shared Knowledge Page" } });
}

public sealed class Wave33VietnameseCitizenDto
{
    public string FullName { get; set; } = string.Empty;
    public string CitizenId { get; set; } = string.Empty;
    public string BirthDate { get; set; } = string.Empty;
}

[ApiController]
[Authorize]
[Route("api/v1/wave33-wb")]
public sealed class Wave33WorkstreamBController : ControllerBase
{
    [HttpPost("like")]
    public IActionResult Like([FromBody] IList<int> ids)
    {
        if (ids is null || ids.Count == 0)
        {
            return BadRequest(new { errors = new { ids = new[] { "The ids field is required." } } });
        }

        return Ok(new { liked = ids.Count });
    }

    [HttpPost("confirm")]
    public IActionResult Confirm()
    {
        return new ContentResult
        {
            StatusCode = StatusCodes.Status400BadRequest,
            ContentType = "text/plain",
            Content = "user-already-confirmed"
        };
    }

    [HttpPost("premium-sync")]
    public IActionResult PremiumSync()
    {
        return new ContentResult
        {
            StatusCode = StatusCodes.Status400BadRequest,
            ContentType = "text/plain",
            Content = "feature-not-licensed"
        };
    }

    [HttpPost("vn-register")]
    public IActionResult RegisterVietnamese([FromBody] Wave33VietnameseCitizenDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.CitizenId)
            || dto.CitizenId.Length != 12
            || !dto.CitizenId.All(char.IsAsciiDigit))
        {
            return new ContentResult
            {
                StatusCode = StatusCodes.Status400BadRequest,
                ContentType = "text/plain",
                Content = "CCCD phải gồm đúng 12 chữ số."
            };
        }

        if (!DateTime.TryParseExact(
                dto.BirthDate,
                "dd/MM/yyyy",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out _))
        {
            return new ContentResult
            {
                StatusCode = StatusCodes.Status400BadRequest,
                ContentType = "text/plain",
                Content = "Ngày sinh phải đúng định dạng dd/MM/yyyy."
            };
        }

        return Ok(new { ok = true, dto.CitizenId, dto.BirthDate });
    }
}
