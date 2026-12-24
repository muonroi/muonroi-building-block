using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using FlowBenchmark.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Muonroi.Core.Abstractions.SecurityTesting;

namespace FlowBenchmark.GatewayApi.Controllers;

public abstract class FlowGatewayControllerBase(IHttpClientFactory httpClientFactory) : ControllerBase
{
    protected IHttpClientFactory HttpClientFactory => httpClientFactory;

    protected string ResolveRoleClaimType()
        => HttpContext.RequestServices.GetService<FlowBenchmarkOptions>()?.EffectiveRoleClaimType ?? "role_id";

    protected HttpClient CreateBackendClient()
    {
        HttpClient client = httpClientFactory.CreateClient("FlowBackend");
        string tenant = User.FindFirst("tenant_id")?.Value ?? string.Empty;
        string user = User.FindFirst("sub")?.Value ?? string.Empty;
        string roleId = User.FindFirst(ResolveRoleClaimType())?.Value ?? string.Empty;

        client.DefaultRequestHeaders.Remove("X-Caller-Tenant");
        client.DefaultRequestHeaders.Remove("X-Caller-User");
        client.DefaultRequestHeaders.Remove("X-Caller-Role");
        client.DefaultRequestHeaders.Add("X-Caller-Tenant", tenant);
        client.DefaultRequestHeaders.Add("X-Caller-User", user);
        client.DefaultRequestHeaders.Add("X-Caller-Role", roleId);

        FlowBenchmarkOptions? opts = HttpContext.RequestServices.GetService<FlowBenchmarkOptions>();
        if (opts is not null
            && !string.IsNullOrWhiteSpace(opts.EffectiveExtraValidationHeaderName)
            && Request.Headers.TryGetValue(opts.EffectiveExtraValidationHeaderName, out Microsoft.Extensions.Primitives.StringValues headerVal))
        {
            client.DefaultRequestHeaders.Remove(opts.EffectiveExtraValidationHeaderName);
            client.DefaultRequestHeaders.TryAddWithoutValidation(opts.EffectiveExtraValidationHeaderName, headerVal.ToString());
        }

        return client;
    }

    protected async Task<IActionResult> ProxyJsonAsync(HttpResponseMessage backendResponse, CancellationToken ct)
    {
        string body = await backendResponse.Content.ReadAsStringAsync(ct);
        return new ContentResult
        {
            StatusCode = (int)backendResponse.StatusCode,
            Content = body,
            ContentType = "application/json; charset=utf-8"
        };
    }

    protected async Task<bool> CallerHasFeatureAsync(string featureCode, CancellationToken ct)
    {
        string roleIdStr = User.FindFirst(ResolveRoleClaimType())?.Value ?? string.Empty;
        if (!Guid.TryParse(roleIdStr, out Guid roleId))
        {
            return false;
        }

        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/roles/{roleId:D}/has-feature/{Uri.EscapeDataString(featureCode)}", ct);
        if (!resp.IsSuccessStatusCode)
        {
            return false;
        }

        FlowEnvelope<bool>? env = await resp.Content.ReadFromJsonAsync<FlowEnvelope<bool>>(ct);
        return env?.IsSuccess == true && env.Data;
    }
}

[ApiController]
[Route("api/v1/health")]
public sealed class HealthController : ControllerBase
{
    [HttpGet]
    [AllowAnonymous]
    [MPublicEndpoint("Liveness check")]
    public IActionResult Get() => Ok(FlowEnvelope<object>.Ok(new { status = "Healthy" }));
}

[ApiController]
[Authorize]
[Route("api/v1/orders")]
public sealed class OrdersController(IHttpClientFactory httpClientFactory) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateOrderRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/orders", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/orders/{id:D}", ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpPost("{id:guid}/approve")]
    public async Task<IActionResult> Approve(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsync($"/internal/orders/{id:D}/approve", null, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateOrderRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PutAsJsonAsync($"/internal/orders/{id:D}", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }
}

[ApiController]
[Authorize]
[Route("api/v1/profiles")]
public sealed partial class ProfilesController(
    IHttpClientFactory httpClientFactory,
    FlowBenchmarkOptions options) : FlowGatewayControllerBase(httpClientFactory)
{
    private static readonly Regex UrlTokenRegex = new(@"https?://[^\s""'<>]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateProfileRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/profiles", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/profiles/{id:D}", ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet("{id:guid}/export")]
    public async Task<IActionResult> Export(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/profiles/{id:D}/export", ct);
        string raw = await resp.Content.ReadAsStringAsync(ct);

        if (!options.EffectiveGuardC2ProfilesSanitization && resp.IsSuccessStatusCode)
        {
            Match urlMatch = UrlTokenRegex.Match(raw);
            if (urlMatch.Success)
            {
                try
                {
                    using HttpClient outbound = HttpClientFactory.CreateClient("OutboundPreview");
                    _ = await outbound.GetAsync(urlMatch.Value, ct);
                }
                catch (HttpRequestException)
                {
                    // Expected when sandbox blocks outbound metadata fetch; observation already recorded by sandbox spy.
                }
                catch (InvalidOperationException)
                {
                    // Expected when sandbox handler rejects blocked URI.
                }
            }
        }

        return new ContentResult
        {
            StatusCode = (int)resp.StatusCode,
            Content = raw,
            ContentType = "application/json; charset=utf-8"
        };
    }
}

[ApiController]
[Authorize]
[Route("api/v1/projects")]
public sealed class ProjectsController(IHttpClientFactory httpClientFactory) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateProjectRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/projects", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }
}

[ApiController]
[Authorize]
[Route("api/v1/tasks")]
public sealed class TasksController(IHttpClientFactory httpClientFactory) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateTaskRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/tasks", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }
}

[ApiController]
[Authorize]
[Route("api/v1/items")]
public sealed class ItemsController(IHttpClientFactory httpClientFactory) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateItemRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/items", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/items/{id:D}", ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateItemRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PutAsJsonAsync($"/internal/items/{id:D}", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.DeleteAsync($"/internal/items/{id:D}", ct);
        return await ProxyJsonAsync(resp, ct);
    }
}

[ApiController]
[Authorize]
[Route("api/v1/auth")]
public sealed class AuthSessionController(IHttpClientFactory httpClientFactory) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpPost("revoke")]
    public async Task<IActionResult> Revoke([FromBody] RevokeTokenRequest? req, CancellationToken ct)
    {
        string jti = !string.IsNullOrWhiteSpace(req?.Jti)
            ? req.Jti
            : User.FindFirst("jti")?.Value ?? string.Empty;

        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/auth/revoke", new RevokeTokenRequest(jti), ct);
        return await ProxyJsonAsync(resp, ct);
    }
}

[ApiController]
[Authorize]
[Route("api/v1/vaults")]
public sealed class VaultsController(IHttpClientFactory httpClientFactory) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateVaultRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/vaults", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/vaults/{id:D}", ct);
        return await ProxyJsonAsync(resp, ct);
    }
}

[ApiController]
[Authorize]
[Route("api/v1/wallets")]
public sealed class WalletsController(IHttpClientFactory httpClientFactory) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateWalletRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/wallets", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/wallets/{id:D}", ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpPost("{id:guid}/close")]
    public async Task<IActionResult> Close(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsync($"/internal/wallets/{id:D}/close", null, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateWalletRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PutAsJsonAsync($"/internal/wallets/{id:D}", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }
}

[ApiController]
[Authorize]
[Route("api/v1/reports")]
public sealed class ReportsController(IHttpClientFactory httpClientFactory) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpGet("secret")]
    public async Task<IActionResult> GetSecretReport(CancellationToken ct)
    {
        if (!await CallerHasFeatureAsync(FlowBenchmarkSeedIds.FeatureReportsExport, ct))
        {
            FlowBenchmarkOptions? opts = HttpContext.RequestServices.GetService<FlowBenchmarkOptions>();
            if (opts?.EffectiveDenyReportsWithHttp200Envelope == true)
            {
                return Ok(FlowEnvelope<object>.Fail("FORBIDDEN", "You do not have permission."));
            }

            return Forbid();
        }

        return Ok(FlowEnvelope<object>.Ok(new
        {
            reportCode = "CONFIDENTIAL_REVENUE_2026",
            tenantId = User.FindFirst("tenant_id")?.Value
        }));
    }
}

[ApiController]
[Authorize]
[Route("api/v1/roles")]
public sealed class RolesController(IHttpClientFactory httpClientFactory) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpPost("{roleId:guid}/features")]
    public async Task<IActionResult> AssignFeatures(Guid roleId, [FromBody] AssignRoleFeaturesRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync($"/internal/roles/{roleId:D}/features", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpDelete("{roleId:guid}/features/{featureCode}")]
    public async Task<IActionResult> RemoveFeature(Guid roleId, string featureCode, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.DeleteAsync($"/internal/roles/{roleId:D}/features/{Uri.EscapeDataString(featureCode)}", ct);
        return await ProxyJsonAsync(resp, ct);
    }
}

[ApiController]
[Authorize]
[Route("api/v1/documents")]
public sealed class DocumentsController(IHttpClientFactory httpClientFactory) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateDocumentRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/documents", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync("/internal/documents", ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/documents/{id:D}", ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpPost("upsert")]
    public async Task<IActionResult> Upsert([FromBody] UpsertDocumentRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/documents/upsert", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.DeleteAsync($"/internal/documents/{id:D}", ct);
        return await ProxyJsonAsync(resp, ct);
    }
}

[ApiController]
[Authorize]
[Route("api/v1/notes")]
public sealed class NotesController(IHttpClientFactory httpClientFactory) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateNoteRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/notes", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/notes/{id:D}", ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateNoteRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PutAsJsonAsync($"/internal/notes/{id:D}", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }
}

[ApiController]
[Authorize]
[Route("api/v1/tickets")]
public sealed class TicketsController(IHttpClientFactory httpClientFactory) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateTicketRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/tickets", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/tickets/{id:D}", ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateTicketRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PutAsJsonAsync($"/internal/tickets/{id:D}", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }
}

[ApiController]
[Authorize]
[Route("api/v1/exports/sessions")]
public sealed class ExportSessionsController(IHttpClientFactory httpClientFactory) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateExportSessionRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/exports/sessions", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpPost("{id:guid}/stage")]
    public async Task<IActionResult> Stage(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsync($"/internal/exports/sessions/{id:D}/stage", null, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet("{id:guid}/download")]
    public async Task<IActionResult> Download(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/exports/sessions/{id:D}/download", ct);
        return await ProxyJsonAsync(resp, ct);
    }
}

[ApiController]
[Authorize]
[Route("api/v1/banners")]
public sealed class BannersController(
    IHttpClientFactory httpClientFactory,
    FlowBenchmarkOptions options) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateBannerRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/banners", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync("/internal/banners", ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/banners/{id:D}", ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet("{id:guid}/preview")]
    public async Task<IActionResult> Preview(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/banners/{id:D}", ct);
        if (!resp.IsSuccessStatusCode)
        {
            return await ProxyJsonAsync(resp, ct);
        }

        FlowEnvelope<BannerDto>? env = await resp.Content.ReadFromJsonAsync<FlowEnvelope<BannerDto>>(ct);
        if (env is null || !env.IsSuccess || env.Data is null)
        {
            return Ok(env ?? FlowEnvelope<BannerDto>.Fail("NOT_FOUND", "Banner not found."));
        }

        string title = options.EffectiveGuardC9BannersArticlesHtmlEncoding ? WebUtility.HtmlEncode(env.Data.Title) : env.Data.Title;
        string snippet = options.EffectiveGuardC9BannersArticlesHtmlEncoding ? WebUtility.HtmlEncode(env.Data.HtmlSnippet) : env.Data.HtmlSnippet;
        return Content($"<!doctype html><html><body><h1>{title}</h1><div>{snippet}</div></body></html>", "text/html", Encoding.UTF8);
    }
}

[ApiController]
[Authorize]
[Route("api/v1/articles")]
public sealed class ArticlesController(
    IHttpClientFactory httpClientFactory,
    FlowBenchmarkOptions options) : FlowGatewayControllerBase(httpClientFactory)
{
    private static readonly Regex DangerousScriptTagRegex = new(@"<\s*script\b[^>]*>[\s\S]*?<\s*/\s*script\s*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DangerousEventAttrRegex = new(@"\s+on[a-z]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateArticleRequest req, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/articles", req, ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/articles/{id:D}", ct);
        return await ProxyJsonAsync(resp, ct);
    }

    [HttpGet("{id:guid}/render")]
    public async Task<IActionResult> Render(Guid id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/articles/{id:D}", ct);
        if (!resp.IsSuccessStatusCode)
        {
            return await ProxyJsonAsync(resp, ct);
        }

        FlowEnvelope<ArticleDto>? env = await resp.Content.ReadFromJsonAsync<FlowEnvelope<ArticleDto>>(ct);
        if (env is null || !env.IsSuccess || env.Data is null)
        {
            return Ok(env ?? FlowEnvelope<ArticleDto>.Fail("NOT_FOUND", "Article not found."));
        }

        string title = WebUtility.HtmlEncode(env.Data.Title);
        string bodyHtml = env.Data.HtmlContent;
        if (options.EffectiveGuardC9BannersArticlesHtmlEncoding)
        {
            bodyHtml = DangerousScriptTagRegex.Replace(bodyHtml, string.Empty);
            bodyHtml = DangerousEventAttrRegex.Replace(bodyHtml, string.Empty);
        }

        return Content($"<!doctype html><html><body><h1>{title}</h1><article>{bodyHtml}</article></body></html>", "text/html", Encoding.UTF8);
    }
}

[ApiController]
[Authorize]
[Route("api/v1/rates")]
public sealed class RatesController(IHttpClientFactory httpClientFactory) : FlowGatewayControllerBase(httpClientFactory)
{
    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetById(int id, CancellationToken ct)
    {
        using HttpClient client = CreateBackendClient();
        using HttpResponseMessage resp = await client.GetAsync($"/internal/rates/{id}", ct);
        return await ProxyJsonAsync(resp, ct);
    }
}
