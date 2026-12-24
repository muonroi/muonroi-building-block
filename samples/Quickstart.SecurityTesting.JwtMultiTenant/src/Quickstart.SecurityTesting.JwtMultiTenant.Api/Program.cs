using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Core.Abstractions.SecurityTesting;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

string signingSecret = builder.Configuration["Jwt:SigningSecret"]
    ?? "Quickstart-JwtMultiTenant-HS256-Signing-Key-32Bytes!";
string issuer = builder.Configuration["Jwt:Issuer"]
    ?? "https://security-test.local";
string audience = builder.Configuration["Jwt:Audience"]
    ?? "jwt-multitenant-api";

builder.Services.AddSingleton<RevokedJwtTokenStore>();
builder.Services.AddSingleton<TenantInvoiceRepository>();

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            ValidAudience = audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingSecret)),
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            NameClaimType = "sub",
            RoleClaimType = "role"
        };

        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                string? jti = context.Principal?.FindFirst("jti")?.Value;
                RevokedJwtTokenStore revokedStore = context.HttpContext.RequestServices
                    .GetRequiredService<RevokedJwtTokenStore>();

                if (!string.IsNullOrWhiteSpace(jti) && revokedStore.IsRevoked(jti))
                {
                    context.Fail("Token has been revoked.");
                }

                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization();

WebApplication app = builder.Build();

// Security response headers (passes MSEC113 strict header verification).
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next();
});

app.UseAuthentication();

// Multi-tenant verification middleware: enforces `tenant_id` claim and rejects `X-Tenant-Id` header spoofing.
app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true)
    {
        string? claimTenantId = context.User.FindFirst("tenant_id")?.Value;
        if (string.IsNullOrWhiteSpace(claimTenantId))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "Missing required 'tenant_id' claim." });
            return;
        }

        if (context.Request.Headers.TryGetValue("X-Tenant-Id", out Microsoft.Extensions.Primitives.StringValues headerValues))
        {
            string headerTenantId = headerValues.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(headerTenantId)
                && !string.Equals(headerTenantId, claimTenantId, StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "X-Tenant-Id header does not match authenticated tenant_id claim."
                });
                return;
            }
        }

        context.Items["TenantId"] = claimTenantId;
    }

    await next();
});

app.UseAuthorization();

// 1. Public liveness health check (explicitly declared via [MPublicEndpoint]).
app.MapGet("/api/health", () => Results.Ok(new { status = "Healthy" }))
    .WithMetadata(new MPublicEndpointAttribute("Liveness health check"));

// 2. Tenant-isolated invoices ([Authorize] + strict tenant_id scoping).
app.MapGet("/api/invoices", (HttpContext httpContext, TenantInvoiceRepository invoices) =>
{
    string tenantId = GetRequiredTenantId(httpContext);
    return Results.Ok(invoices.ListByTenant(tenantId));
}).RequireAuthorization();

app.MapGet("/api/invoices/{id:guid}", (
    Guid id,
    HttpContext httpContext,
    TenantInvoiceRepository invoices) =>
{
    string tenantId = GetRequiredTenantId(httpContext);
    if (!invoices.TryGetById(id, out InvoiceRecord? invoice) || invoice is null)
    {
        return Results.NotFound(new { error = "Invoice not found." });
    }

    if (!string.Equals(invoice.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    return Results.Ok(new InvoiceResponse(invoice.Id, invoice.TenantId, invoice.CustomerName, invoice.Amount));
}).RequireAuthorization();

app.MapPost("/api/invoices", (
    CreateInvoiceRequest request,
    HttpContext httpContext,
    TenantInvoiceRepository invoices) =>
{
    if (string.IsNullOrWhiteSpace(request.CustomerName) || request.CustomerName.Length > 120)
    {
        return Results.BadRequest(new { error = "CustomerName is required and must be at most 120 characters." });
    }

    if (request.Amount is <= 0m or > 1_000_000m)
    {
        return Results.BadRequest(new { error = "Amount must be between 0.01 and 1,000,000." });
    }

    // TenantId is stamped strictly from the verified JWT claim (never from client JSON).
    string tenantId = GetRequiredTenantId(httpContext);
    InvoiceRecord created = invoices.Create(tenantId, request.CustomerName.Trim(), request.Amount);

    return Results.Created(
        $"/api/invoices/{created.Id:D}",
        new InvoiceResponse(created.Id, created.TenantId, created.CustomerName, created.Amount));
}).RequireAuthorization();

// 3. Hardened local-only redirect (rejects external & protocol-relative URLs; passes MSEC113).
app.MapGet("/api/redirect", ([FromQuery] string? returnUrl) =>
{
    if (string.IsNullOrWhiteSpace(returnUrl))
    {
        return Results.Ok(new { destination = "/dashboard" });
    }

    if (!IsLocalRelativeUrl(returnUrl))
    {
        return Results.BadRequest(new { error = "Only local relative redirect URLs are permitted." });
    }

    return Results.LocalRedirect(returnUrl);
}).RequireAuthorization();

// 4. Hardened file upload accepting only .pdf and .png (blocks traversal, double extensions, and SVG/HTML; passes MSEC109).
app.MapPost("/api/files/upload", (IFormFile? file, HttpContext httpContext) =>
{
    if (file is null || file.Length == 0)
    {
        return Results.BadRequest(new { error = "A non-empty file is required." });
    }

    if (file.Length > 5 * 1024 * 1024)
    {
        return Results.BadRequest(new { error = "File exceeds the 5 MB limit." });
    }

    string rawFileName = file.FileName ?? string.Empty;
    if (!TryValidateAllowedUpload(rawFileName, file.ContentType, out string safeExtension, out string validationError))
    {
        return Results.BadRequest(new { error = validationError });
    }

    string tenantId = GetRequiredTenantId(httpContext);
    string storageId = $"{Guid.NewGuid():N}{safeExtension}";

    return Results.Created(
        $"/api/files/{storageId}",
        new
        {
            fileId = storageId,
            tenantId,
            sizeBytes = file.Length,
            contentType = file.ContentType
        });
}).RequireAuthorization().DisableAntiforgery();

await app.RunAsync();

static string GetRequiredTenantId(HttpContext httpContext)
{
    if (httpContext.Items.TryGetValue("TenantId", out object? raw)
        && raw is string tenantId
        && !string.IsNullOrWhiteSpace(tenantId))
    {
        return tenantId;
    }

    throw new InvalidOperationException("Tenant verification middleware must run before accessing TenantId.");
}

static bool IsLocalRelativeUrl(string url)
{
    if (string.IsNullOrWhiteSpace(url) || !url.StartsWith('/'))
    {
        return false;
    }

    if (url.StartsWith("//", StringComparison.Ordinal)
        || url.StartsWith("/\\", StringComparison.Ordinal)
        || url.Contains("://", StringComparison.Ordinal)
        || url.Contains('\r')
        || url.Contains('\n'))
    {
        return false;
    }

    return true;
}

static bool TryValidateAllowedUpload(
    string rawFileName,
    string? contentType,
    out string safeExtension,
    out string errorMessage)
{
    safeExtension = string.Empty;
    errorMessage = string.Empty;

    if (string.IsNullOrWhiteSpace(rawFileName)
        || rawFileName.Contains("..", StringComparison.Ordinal)
        || rawFileName.Contains('/')
        || rawFileName.Contains('\\')
        || rawFileName.Contains('\0')
        || rawFileName.Contains("%2e", StringComparison.OrdinalIgnoreCase))
    {
        errorMessage = "Filename contains invalid path characters or directory traversal sequences.";
        return false;
    }

    string cleanName = Path.GetFileName(rawFileName);
    string extension = Path.GetExtension(cleanName);
    if (!string.Equals(extension, ".pdf", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase))
    {
        errorMessage = "Only .pdf and .png files are allowed.";
        return false;
    }

    // Reject deceptive double extensions (e.g., invoice.exe.pdf or payload.svg.png).
    string nameWithoutExt = Path.GetFileNameWithoutExtension(cleanName);
    if (string.IsNullOrWhiteSpace(nameWithoutExt) || nameWithoutExt.Contains('.'))
    {
        errorMessage = "Multiple file extensions are not permitted.";
        return false;
    }

    string normalizedContentType = (contentType ?? string.Empty).Trim();
    bool validMime =
        (string.Equals(extension, ".pdf", StringComparison.OrdinalIgnoreCase)
            && string.Equals(normalizedContentType, "application/pdf", StringComparison.OrdinalIgnoreCase))
        || (string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase)
            && string.Equals(normalizedContentType, "image/png", StringComparison.OrdinalIgnoreCase));

    if (!validMime)
    {
        errorMessage = "Content-Type does not match allowed .pdf or .png file type.";
        return false;
    }

    safeExtension = extension.ToLowerInvariant();
    return true;
}

public sealed record CreateInvoiceRequest(
    [property: Required, StringLength(120)] string CustomerName,
    [property: Range(0.01, 1000000)] decimal Amount);

public sealed record InvoiceResponse(Guid Id, string TenantId, string CustomerName, decimal Amount);

public sealed record InvoiceRecord(Guid Id, string TenantId, string CustomerName, decimal Amount);

public sealed class RevokedJwtTokenStore
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _revokedJtis = new(StringComparer.Ordinal);

    public void Revoke(string jti, DateTimeOffset expiresAtUtc) => _revokedJtis[jti] = expiresAtUtc;

    public bool IsRevoked(string jti) => _revokedJtis.ContainsKey(jti);
}

public sealed class TenantInvoiceRepository
{
    private readonly ConcurrentDictionary<Guid, InvoiceRecord> _invoices = new();

    public TenantInvoiceRepository()
    {
        Guid seededId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        _invoices[seededId] = new InvoiceRecord(seededId, "tenant-a", "Acme Corp", 1250.00m);
    }

    public IReadOnlyList<InvoiceResponse> ListByTenant(string tenantId) =>
        _invoices.Values
            .Where(i => string.Equals(i.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            .Select(static i => new InvoiceResponse(i.Id, i.TenantId, i.CustomerName, i.Amount))
            .ToList();

    public bool TryGetById(Guid id, out InvoiceRecord? invoice) => _invoices.TryGetValue(id, out invoice);

    public InvoiceRecord Create(string tenantId, string customerName, decimal amount)
    {
        InvoiceRecord record = new(Guid.NewGuid(), tenantId, customerName, amount);
        _invoices[record.Id] = record;
        return record;
    }
}

public partial class Program;
