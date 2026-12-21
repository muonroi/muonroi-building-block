using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Core.Abstractions.Constants;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed partial class ExtendedIastSinkProbesEnterpriseTests
{
    private const string JwtSigningSecret = "ExtendedIastSinkProbesTestJwtSigningSecretKey_2026!";
    private const string JwtIssuer = "muonroi-extended-iast-test";
    private const string JwtAudience = "muonroi-extended-iast-test";

    [GeneratedRegex(@"\{\{\s*(\d+)\s*\*\s*(\d+)\s*\}\}", RegexOptions.Compiled)]
    private static partial Regex SimpleMultiplicationTemplateRegex();

    [GeneratedRegex("<img[^>]+src\\s*=\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ImgSrcRegex();

    [Fact]
    public async Task ExpressionAndTemplateInjectionProbe_VulnerableTemplateRender_DetectsCriticalMSEC108_AndExportsInEvidencePack()
    {
        string evidenceDir = Path.Combine(Path.GetTempPath(), $"muonroi-msec108-{Guid.NewGuid():N}");

        try
        {
            await using ExtendedIastTestHarness harness = await ExtendedIastTestHarness.StartAsync(
                configureOptions: opts =>
                {
                    opts.ExportComplianceEvidencePack = true;
                    opts.EvidenceOutputDirectory = evidenceDir;
                },
                mapEndpoints: app =>
                {
                    // Vulnerable SSTI endpoint: evaluates {{a*b}} arithmetic expressions server-side.
                    app.MapPost("/api/templates/render", (HttpContext http, RenderTemplateRequest req) =>
                    {
                        IResult? authFailure = EnforceAuthenticatedTenant(http);
                        if (authFailure is not null)
                        {
                            return authFailure;
                        }

                        string rendered = SimpleMultiplicationTemplateRegex().Replace(
                            req.Template,
                            static match =>
                            {
                                long left = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                                long right = long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                                return (left * right).ToString(CultureInfo.InvariantCulture);
                            });

                        return Results.Ok(new { output = rendered });
                    });

                    // Unrelated CRUD endpoint: must not be targeted by MSEC108.
                    app.MapPost("/api/orders", (HttpContext http, CreateOrderRequest req) =>
                    {
                        IResult? authFailure = EnforceAuthenticatedTenant(http);
                        return authFailure ?? Results.Ok(new { orderName = req.Description });
                    });
                });

            MApiSecurityGraph graph = BuildTemplateRenderGraph(includeUnrelatedOrdersEndpoint: true);
            MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

            MSecurityFinding finding = Assert.Single(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC108);
            Assert.Equal(MSecuritySeverity.Critical, finding.Severity);
            Assert.Equal("API8:2023", finding.OwaspApiCategory);
            Assert.Equal("A03:2025", finding.OwaspTop10Category);
            Assert.Equal("CWE-94", finding.CweId);
            Assert.Equal("POST /api/templates/render", finding.EndpointId);
            Assert.True(finding.IsRuntimeFinding);
            Assert.NotNull(finding.Evidence);
            Assert.Contains("9801547", finding.Evidence, StringComparison.Ordinal);
            Assert.Contains("{{1337*7331}}", finding.Evidence, StringComparison.Ordinal);

            Assert.True(result.IastProbesExecuted >= 1);
            Assert.Equal(result.IastProbesExecuted, harness.Properties["Muonroi.EnterpriseSecurity.IastProbesExecuted"]);

            Assert.NotNull(result.EvidencePackFilePath);
            Assert.True(SecurityComplianceEvidenceExporter.VerifyEvidencePack(result.EvidencePackFilePath, out string? error), error);
            string packJson = await File.ReadAllTextAsync(result.EvidencePackFilePath, Encoding.UTF8);
            Assert.Contains(MSecurityRuleIds.MSEC108, packJson, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(evidenceDir))
            {
                Directory.Delete(evidenceDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ExpressionAndTemplateInjectionProbe_HardenedLiteralReturn_ProducesZeroMSEC108()
    {
        await using ExtendedIastTestHarness harness = await ExtendedIastTestHarness.StartAsync(
            mapEndpoints: app =>
            {
                // Hardened endpoint: returns template input literally without evaluating expressions.
                app.MapPost("/api/templates/render", (HttpContext http, RenderTemplateRequest req) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    return authFailure ?? Results.Ok(new { output = req.Template });
                });
            });

        MApiSecurityGraph graph = BuildTemplateRenderGraph(includeUnrelatedOrdersEndpoint: false);
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        Assert.DoesNotContain(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC108);
        Assert.True(result.IastProbesExecuted >= 5);
    }

    [Fact]
    public async Task FileUploadPathTraversalProbe_VulnerableUpload_DetectsTraversalAndDangerousFileMSEC109()
    {
        await using ExtendedIastTestHarness harness = await ExtendedIastTestHarness.StartAsync(
            mapEndpoints: app =>
            {
                // Vulnerable: accepts traversal filename without stripping '..' and allows .exe/.svg uploads.
                app.MapPost("/api/files/upload", async (HttpContext http) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    if (authFailure is not null)
                    {
                        return authFailure;
                    }

                    if (!http.Request.HasFormContentType)
                    {
                        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
                    }

                    IFormCollection form = await http.Request.ReadFormAsync();
                    IFormFile? file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
                    if (file is null)
                    {
                        return Results.BadRequest(new { error = "Missing file" });
                    }

                    return Results.Ok(new { savedAs = file.FileName });
                });
            });

        MApiSecurityGraph graph = BuildFileUploadGraph();
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        List<MSecurityFinding> msec109 = [.. result.Findings.Where(f => f.RuleId == MSecurityRuleIds.MSEC109)];
        Assert.Equal(2, msec109.Count);

        MSecurityFinding traversalFinding = Assert.Single(msec109, f => f.Severity == MSecuritySeverity.Critical);
        Assert.Equal("API8:2023", traversalFinding.OwaspApiCategory);
        Assert.Equal("A01:2025", traversalFinding.OwaspTop10Category);
        Assert.Equal("CWE-22", traversalFinding.CweId);
        Assert.Equal("POST /api/files/upload", traversalFinding.EndpointId);
        Assert.True(traversalFinding.IsRuntimeFinding);
        Assert.NotNull(traversalFinding.Evidence);
        Assert.Contains("../../muonroi_traversal_probe.txt", traversalFinding.Evidence, StringComparison.Ordinal);

        MSecurityFinding dangerousFileFinding = Assert.Single(msec109, f => f.Severity == MSecuritySeverity.High);
        Assert.Equal("API8:2023", dangerousFileFinding.OwaspApiCategory);
        Assert.Equal("A01:2025", dangerousFileFinding.OwaspTop10Category);
        Assert.Equal("CWE-434", dangerousFileFinding.CweId);
        Assert.Equal("POST /api/files/upload", dangerousFileFinding.EndpointId);
        Assert.True(dangerousFileFinding.IsRuntimeFinding);
        Assert.NotNull(dangerousFileFinding.Evidence);
        Assert.Contains("invoice.pdf.exe", dangerousFileFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("probe.svg", dangerousFileFinding.Evidence, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileUploadPathTraversalProbe_HardenedPathGetFileNameAndAllowlist_ProducesZeroMSEC109()
    {
        HashSet<string> allowedExtensions = new(StringComparer.OrdinalIgnoreCase) { ".pdf", ".png", ".txt" };

        await using ExtendedIastTestHarness harness = await ExtendedIastTestHarness.StartAsync(
            mapEndpoints: app =>
            {
                // Hardened: strips path via Path.GetFileName and enforces extension allowlist (rejects .exe and .svg).
                app.MapPost("/api/files/upload", async (HttpContext http) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    if (authFailure is not null)
                    {
                        return authFailure;
                    }

                    if (!http.Request.HasFormContentType)
                    {
                        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
                    }

                    IFormCollection form = await http.Request.ReadFormAsync();
                    IFormFile? file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
                    if (file is null)
                    {
                        return Results.BadRequest(new { error = "Missing file" });
                    }

                    string safeName = Path.GetFileName(file.FileName);
                    string ext = Path.GetExtension(safeName);
                    if (string.IsNullOrWhiteSpace(safeName) || !allowedExtensions.Contains(ext))
                    {
                        return Results.BadRequest(new { error = "File type not permitted" });
                    }

                    return Results.Ok(new { savedAs = safeName });
                });
            });

        MApiSecurityGraph graph = BuildFileUploadGraph();
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        Assert.DoesNotContain(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC109);
        Assert.True(result.IastProbesExecuted >= 3);
    }

    [Fact]
    public async Task FileUploadPathTraversalProbe_VulnerableAndHardenedDownload_DetectsAndClearsMSEC109()
    {
        await using ExtendedIastTestHarness vulnerableHarness = await ExtendedIastTestHarness.StartAsync(
            mapEndpoints: app =>
            {
                app.MapGet("/api/files/download", (HttpContext http, string fileName) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    if (authFailure is not null)
                    {
                        return authFailure;
                    }

                    if (fileName.Contains("etc/passwd", StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.Text("root:x:0:0:root:/root:/bin/bash", "text/plain");
                    }

                    return Results.Ok(new { fileName });
                });
            });

        MApiSecurityGraph downloadGraph = BuildFileDownloadGraph();
        MSecurityEnterpriseRunResult vulnerableResult = await vulnerableHarness.ExecuteAuditAsync(downloadGraph);
        MSecurityFinding finding = Assert.Single(vulnerableResult.Findings, f => f.RuleId == MSecurityRuleIds.MSEC109);
        Assert.Equal(MSecuritySeverity.Critical, finding.Severity);
        Assert.Equal("CWE-22", finding.CweId);

        await using ExtendedIastTestHarness hardenedHarness = await ExtendedIastTestHarness.StartAsync(
            mapEndpoints: app =>
            {
                app.MapGet("/api/files/download", (HttpContext http, string fileName) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    if (authFailure is not null)
                    {
                        return authFailure;
                    }

                    if (fileName.Contains("..", StringComparison.Ordinal) ||
                        fileName.Contains('/', StringComparison.Ordinal) ||
                        fileName.Contains('\\', StringComparison.Ordinal))
                    {
                        return Results.BadRequest(new { error = "Invalid file name" });
                    }

                    return Results.Ok(new { fileName });
                });
            });

        MSecurityEnterpriseRunResult hardenedResult = await hardenedHarness.ExecuteAuditAsync(downloadGraph);
        Assert.DoesNotContain(hardenedResult.Findings, f => f.RuleId == MSecurityRuleIds.MSEC109);
    }

    [Fact]
    public async Task PdfAndHtmlRenderingSsrfProbe_VulnerablePdfRenderer_InterceptedBySsrfSpy_DetectsCriticalMSEC110()
    {
        await using ExtendedIastTestHarness harness = await ExtendedIastTestHarness.StartAsync(
            configureServices: services => services.AddHttpClient(),
            mapEndpoints: app =>
            {
                // Vulnerable PDF renderer: fetches embedded <img src="..."> URLs server-side via IHttpClientFactory.
                app.MapPost("/api/reports/pdf", async (HttpContext http, RenderPdfRequest req, IHttpClientFactory httpClientFactory) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    if (authFailure is not null)
                    {
                        return authFailure;
                    }

                    Match match = ImgSrcRegex().Match(req.Html);
                    if (match.Success && Uri.TryCreate(match.Groups[1].Value, UriKind.Absolute, out Uri? resourceUri)
                        && (resourceUri.Scheme == Uri.UriSchemeHttp || resourceUri.Scheme == Uri.UriSchemeHttps))
                    {
                        using HttpClient outbound = httpClientFactory.CreateClient();
                        using HttpResponseMessage _ = await outbound.GetAsync(resourceUri);
                    }

                    return Results.Ok(new { rendered = true, bytes = 256 });
                });
            });

        MApiSecurityGraph graph = BuildPdfRenderGraph();
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        MSecurityFinding finding = Assert.Single(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC110);
        Assert.Equal(MSecuritySeverity.Critical, finding.Severity);
        Assert.Equal("API7:2023", finding.OwaspApiCategory);
        Assert.Equal("A10:2025", finding.OwaspTop10Category);
        Assert.Equal("CWE-918", finding.CweId);
        Assert.Equal("POST /api/reports/pdf", finding.EndpointId);
        Assert.True(finding.IsRuntimeFinding);
        Assert.NotNull(finding.Evidence);
        Assert.Contains("169.254.169.254", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("muonroi-pdf-ssrf", finding.Evidence, StringComparison.Ordinal);

        SsrfHttpSpyStore spyStore = harness.Services.GetRequiredService<SsrfHttpSpyStore>();
        Assert.Contains(spyStore.RecordedHits, h => h.RequestUri.Contains("muonroi-pdf-ssrf", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PdfAndHtmlRenderingSsrfProbe_HardenedPdfRendererRejectingExternalUrls_ProducesZeroMSEC110()
    {
        await using ExtendedIastTestHarness harness = await ExtendedIastTestHarness.StartAsync(
            configureServices: services => services.AddHttpClient(),
            mapEndpoints: app =>
            {
                // Hardened PDF renderer: rejects HTML referencing external http/https/file URIs without outbound calls.
                app.MapPost("/api/reports/pdf", (HttpContext http, RenderPdfRequest req) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    if (authFailure is not null)
                    {
                        return authFailure;
                    }

                    if (req.Html.Contains("http://", StringComparison.OrdinalIgnoreCase) ||
                        req.Html.Contains("https://", StringComparison.OrdinalIgnoreCase) ||
                        req.Html.Contains("file://", StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.BadRequest(new { error = "External or local file URLs are not permitted in PDF rendering" });
                    }

                    return Results.Ok(new { rendered = true, bytes = 128 });
                });
            });

        MApiSecurityGraph graph = BuildPdfRenderGraph();
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        Assert.DoesNotContain(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC110);

        SsrfHttpSpyStore spyStore = harness.Services.GetRequiredService<SsrfHttpSpyStore>();
        Assert.Empty(spyStore.RecordedHits);
        Assert.True(result.IastProbesExecuted >= 1);
    }

    [Fact]
    public async Task ExtendedIastSinkProbes_WhenDisabledViaOptions_ProduceZeroExtendedFindings()
    {
        await using ExtendedIastTestHarness harness = await ExtendedIastTestHarness.StartAsync(
            configureOptions: opts => opts.EnableExtendedIastSinkProbes = false,
            mapEndpoints: app =>
            {
                app.MapPost("/api/templates/render", (HttpContext http, RenderTemplateRequest req) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    if (authFailure is not null)
                    {
                        return authFailure;
                    }

                    string rendered = req.Template.Replace("{{1337*7331}}", "9801547", StringComparison.Ordinal);
                    return Results.Ok(new { output = rendered });
                });
            });

        MApiSecurityGraph graph = BuildTemplateRenderGraph(includeUnrelatedOrdersEndpoint: false);
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        Assert.DoesNotContain(result.Findings, f =>
            f.RuleId is MSecurityRuleIds.MSEC108 or MSecurityRuleIds.MSEC109 or MSecurityRuleIds.MSEC110);
    }

    private static MApiSecurityGraph BuildTemplateRenderGraph(bool includeUnrelatedOrdersEndpoint)
    {
        List<MApiSecurityEndpointNode> endpoints =
        [
            new MApiSecurityEndpointNode
            {
                EndpointId = "POST /api/templates/render",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "POST",
                    RouteTemplate = "/api/templates/render",
                    ControllerTypeName = "TemplatesController",
                    ActionMethodName = "Render",
                    RequestBodyTypeName = typeof(RenderTemplateRequest).AssemblyQualifiedName
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAuthorizeAttribute = true,
                    RequiresTenantIsolation = true
                }
            }
        ];

        if (includeUnrelatedOrdersEndpoint)
        {
            endpoints.Add(new MApiSecurityEndpointNode
            {
                EndpointId = "POST /api/orders",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "POST",
                    RouteTemplate = "/api/orders",
                    ControllerTypeName = "OrdersController",
                    ActionMethodName = "Create",
                    RequestBodyTypeName = typeof(CreateOrderRequest).AssemblyQualifiedName
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAuthorizeAttribute = true,
                    RequiresTenantIsolation = true
                }
            });
        }

        return new MApiSecurityGraph
        {
            ApplicationName = "TemplateRenderApi",
            Endpoints = endpoints
        };
    }

    private static MApiSecurityGraph BuildFileUploadGraph() => new()
    {
        ApplicationName = "FileUploadApi",
        Endpoints =
        [
            new MApiSecurityEndpointNode
            {
                EndpointId = "POST /api/files/upload",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "POST",
                    RouteTemplate = "/api/files/upload",
                    ControllerTypeName = "FilesController",
                    ActionMethodName = "Upload",
                    Parameters =
                    [
                        new MApiParameterDescriptor
                        {
                            Name = "file",
                            Source = "Form",
                            TypeName = typeof(IFormFile).FullName ?? "Microsoft.AspNetCore.Http.IFormFile"
                        }
                    ]
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAuthorizeAttribute = true,
                    RequiresTenantIsolation = true
                }
            }
        ]
    };

    private static MApiSecurityGraph BuildFileDownloadGraph() => new()
    {
        ApplicationName = "FileDownloadApi",
        Endpoints =
        [
            new MApiSecurityEndpointNode
            {
                EndpointId = "GET /api/files/download",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "GET",
                    RouteTemplate = "/api/files/download",
                    ControllerTypeName = "FilesController",
                    ActionMethodName = "Download",
                    Parameters =
                    [
                        new MApiParameterDescriptor
                        {
                            Name = "fileName",
                            Source = "Query",
                            TypeName = typeof(string).FullName ?? "System.String"
                        }
                    ]
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAuthorizeAttribute = true,
                    RequiresTenantIsolation = true
                }
            }
        ]
    };

    private static MApiSecurityGraph BuildPdfRenderGraph() => new()
    {
        ApplicationName = "PdfRenderApi",
        Endpoints =
        [
            new MApiSecurityEndpointNode
            {
                EndpointId = "POST /api/reports/pdf",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "POST",
                    RouteTemplate = "/api/reports/pdf",
                    ControllerTypeName = "ReportsController",
                    ActionMethodName = "RenderPdf",
                    RequestBodyTypeName = typeof(RenderPdfRequest).AssemblyQualifiedName
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAuthorizeAttribute = true,
                    RequiresTenantIsolation = true
                }
            }
        ]
    };

    private static IResult? EnforceAuthenticatedTenant(HttpContext http)
    {
        if (http.User.Identity?.IsAuthenticated != true)
        {
            return Results.Unauthorized();
        }

        string claimTenant = http.User.FindFirst(ClaimConstants.TenantId)?.Value
            ?? http.User.FindFirst("tid")?.Value
            ?? string.Empty;
        if (string.IsNullOrWhiteSpace(claimTenant))
        {
            return Results.Unauthorized();
        }

        if (http.Request.Headers.TryGetValue("X-Tenant-Id", out var headerValues))
        {
            string? headerTenant = headerValues.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(headerTenant) &&
                !string.Equals(headerTenant, claimTenant, StringComparison.OrdinalIgnoreCase))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
        }

        return null;
    }

    public sealed class RenderTemplateRequest
    {
        public string Template { get; set; } = string.Empty;
    }

    public sealed class CreateOrderRequest
    {
        public string Description { get; set; } = string.Empty;
    }

    public sealed class RenderPdfRequest
    {
        public string Html { get; set; } = string.Empty;
    }

    private sealed class ExtendedIastTestHarness : IAsyncDisposable, ISecurityTestHostContext
    {
        private readonly WebApplication _app;

        private ExtendedIastTestHarness(WebApplication app)
        {
            _app = app;
        }

        public IServiceProvider Services => _app.Services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();

        public HttpClient CreateClient() => _app.GetTestClient();

        public static async Task<ExtendedIastTestHarness> StartAsync(
            Action<WebApplication> mapEndpoints,
            Action<EnterpriseSecurityAuditOptions>? configureOptions = null,
            Action<IServiceCollection>? configureServices = null)
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();

            SymmetricSecurityKey signingKey = new(Encoding.UTF8.GetBytes(JwtSigningSecret));
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(jwt =>
                {
                    jwt.MapInboundClaims = false;
                    jwt.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = JwtIssuer,
                        ValidateAudience = true,
                        ValidAudience = JwtAudience,
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = signingKey,
                        ValidateLifetime = true,
                        ClockSkew = TimeSpan.Zero,
                        RoleClaimType = ClaimTypes.Role
                    };
                });

            builder.Services.AddAuthorization();
            builder.Services.AddSingleton<ILicenseGuard>(new SecurityEnterpriseLicenseGateTests.FakeLicenseGuard(
                LicenseTier.Enterprise,
                [LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit]));

            configureServices?.Invoke(builder.Services);

            builder.Services.AddMuonroiSecurityTestingEnterprise(opts =>
            {
                opts.ExportComplianceEvidencePack = false;
                configureOptions?.Invoke(opts);
            });

            WebApplication app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            mapEndpoints(app);

            await app.StartAsync();
            return new ExtendedIastTestHarness(app);
        }

        public Task<MSecurityEnterpriseRunResult> ExecuteAuditAsync(MApiSecurityGraph graph)
        {
            ISecuritySuiteEnterprisePlugin plugin = _app.Services.GetRequiredService<ISecuritySuiteEnterprisePlugin>();
            return plugin.ExecuteEnterpriseAuditAsync(this, graph);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
