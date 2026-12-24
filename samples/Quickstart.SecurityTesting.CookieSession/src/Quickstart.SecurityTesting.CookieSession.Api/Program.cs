using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Muonroi.Core.Abstractions.SecurityTesting;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<CookieSessionStore>();
builder.Services.AddSingleton<NoteRepository>();
builder.Services.AddSingleton<CouponRedemptionService>();

WebApplication app = builder.Build();

string webhookSecret = app.Configuration["Stripe:WebhookSecret"]
    ?? "whsec_quickstart_cookie_session_demo_secret_2026";

HashSet<string> publicPaths = new(StringComparer.OrdinalIgnoreCase)
{
    "/api/health",
    "/api/auth/login",
    "/api/webhooks/stripe"
};

// Security response headers (passes MSEC113 strict header checks when enabled).
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    await next();
});

// Custom cookie-session middleware: validates `sid` cookie on every non-public route.
app.Use(async (context, next) =>
{
    string path = context.Request.Path.Value ?? string.Empty;
    if (publicPaths.Contains(path))
    {
        await next();
        return;
    }

    CookieSessionStore sessionStore = context.RequestServices.GetRequiredService<CookieSessionStore>();
    if (!context.Request.Cookies.TryGetValue("sid", out string? sid)
        || string.IsNullOrWhiteSpace(sid)
        || !sessionStore.TryValidateSession(sid, out CookieSessionRecord? session)
        || session is null)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { error = "Valid session cookie 'sid' is required." });
        return;
    }

    context.Items["Session"] = session;
    await next();
});

// 1. Public liveness health check (explicitly declared via [MPublicEndpoint]).
app.MapGet("/api/health", () => Results.Ok(new { status = "Healthy" }))
    .WithMetadata(new MPublicEndpointAttribute("Liveness health check"));

// 2. Cookie session sign-in endpoint (sets HttpOnly, SameSite=Strict `sid` cookie).
app.MapPost("/api/auth/login", (
    LoginRequest request,
    HttpContext httpContext,
    CookieSessionStore sessionStore) =>
{
    if (string.IsNullOrWhiteSpace(request.Username)
        || string.IsNullOrWhiteSpace(request.Password)
        || request.Username.Length > 64
        || request.Password.Length > 128)
    {
        return Results.BadRequest(new { error = "Username and password are required." });
    }

    if (!sessionStore.TryAuthenticateUser(request.Username.Trim(), request.Password, out string userId))
    {
        return Results.Unauthorized();
    }

    CookieSessionRecord session = sessionStore.CreateSession(userId);
    httpContext.Response.Cookies.Append("sid", session.SessionId, new CookieOptions
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = httpContext.Request.IsHttps,
        IsEssential = true,
        Expires = session.ExpiresAtUtc
    });

    return Results.Ok(new
    {
        userId = session.UserId,
        expiresAtUtc = session.ExpiresAtUtc
    });
}).WithMetadata(new MPublicEndpointAttribute("Cookie session sign-in endpoint"));

// 3. Owner-scoped notes (enforces intra-tenant owner isolation).
app.MapGet("/api/notes", (HttpContext httpContext, NoteRepository notes) =>
{
    CookieSessionRecord session = GetRequiredSession(httpContext);
    IReadOnlyList<NoteResponse> owned = notes.ListByOwner(session.UserId);
    return Results.Ok(owned);
});

app.MapGet("/api/notes/{id:guid}", (Guid id, HttpContext httpContext, NoteRepository notes) =>
{
    CookieSessionRecord session = GetRequiredSession(httpContext);
    if (!notes.TryGetById(id, out NoteRecord? note) || note is null)
    {
        return Results.NotFound(new { error = "Note not found." });
    }

    if (!string.Equals(note.OwnerUserId, session.UserId, StringComparison.Ordinal))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    return Results.Ok(new NoteResponse(note.Id, note.Title, note.Body, note.OwnerUserId));
}).WithMetadata(new MOwnerScopedAttribute
{
    OwnerPropertyName = nameof(NoteRecord.OwnerUserId),
    RouteParameterName = "id"
});

app.MapPost("/api/notes", (
    CreateNoteRequest request,
    HttpContext httpContext,
    NoteRepository notes) =>
{
    if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 120)
    {
        return Results.BadRequest(new { error = "Title is required and must be at most 120 characters." });
    }

    if (request.Body is { Length: > 2000 })
    {
        return Results.BadRequest(new { error = "Body must be at most 2000 characters." });
    }

    CookieSessionRecord session = GetRequiredSession(httpContext);
    NoteRecord created = notes.Create(session.UserId, request.Title.Trim(), request.Body ?? string.Empty);

    return Results.Created(
        $"/api/notes/{created.Id:D}",
        new NoteResponse(created.Id, created.Title, created.Body, created.OwnerUserId));
});

// 4. Thread-safe single-use coupon redemption (SemaphoreSlim guarded against MSEC201 TOCTOU bursts).
app.MapPost("/api/coupons/redeem", async (
    RedeemCouponRequest request,
    HttpContext httpContext,
    CouponRedemptionService coupons,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.Code) || request.Code.Length > 64)
    {
        return Results.BadRequest(new { error = "Coupon code is required and must be at most 64 characters." });
    }

    CookieSessionRecord session = GetRequiredSession(httpContext);
    bool redeemed = await coupons.TryRedeemAsync(request.Code.Trim(), session.UserId, cancellationToken);
    if (!redeemed)
    {
        return Results.Conflict(new { error = "Coupon code has already been redeemed." });
    }

    return Results.Ok(new
    {
        code = request.Code.Trim(),
        redeemedBy = session.UserId,
        status = "Redeemed"
    });
});

// 5. Stripe webhook verified via constant-time HMAC-SHA256 signature and 5-minute replay window (passes MSEC203).
app.MapPost("/api/webhooks/stripe", async (HttpRequest httpRequest, CancellationToken cancellationToken) =>
{
    if (!httpRequest.Headers.TryGetValue("Stripe-Signature", out Microsoft.Extensions.Primitives.StringValues sigValues)
        || string.IsNullOrWhiteSpace(sigValues.ToString()))
    {
        return Results.Unauthorized();
    }

    using StreamReader reader = new(httpRequest.Body, Encoding.UTF8);
    string rawBody = await reader.ReadToEndAsync(cancellationToken);

    if (!VerifyStripeSignature(sigValues.ToString(), rawBody, webhookSecret, DateTimeOffset.UtcNow))
    {
        return Results.Unauthorized();
    }

    return Results.Ok(new { received = true });
}).WithMetadata(new MPublicEndpointAttribute(
    "Stripe webhook verified via HMAC-SHA256 signature and 5-minute timestamp replay window"));

// 6. Bounded batch order endpoint (max 50 items enforced; passes MSEC205 bulk amplification probe).
app.MapPost("/api/orders/batch", (BatchOrdersRequest request, HttpContext httpContext) =>
{
    if (request.Items is null || request.Items.Count == 0)
    {
        return Results.BadRequest(new { error = "At least one order item is required." });
    }

    if (request.Items.Count > 50)
    {
        return Results.BadRequest(new { error = "Batch size exceeds maximum limit of 50 items." });
    }

    foreach (BatchOrderItem item in request.Items)
    {
        if (string.IsNullOrWhiteSpace(item.Sku)
            || item.Sku.Length > 64
            || item.Quantity is < 1 or > 1000)
        {
            return Results.BadRequest(new { error = "Each item requires a valid Sku (<=64 chars) and Quantity (1..1000)." });
        }
    }

    CookieSessionRecord session = GetRequiredSession(httpContext);
    return Results.Ok(new
    {
        accepted = request.Items.Count,
        submittedBy = session.UserId
    });
});

await app.RunAsync();

static CookieSessionRecord GetRequiredSession(HttpContext httpContext)
{
    if (httpContext.Items.TryGetValue("Session", out object? raw) && raw is CookieSessionRecord session)
    {
        return session;
    }

    throw new InvalidOperationException("Session middleware must run before accessing session state.");
}

static bool VerifyStripeSignature(
    string headerValue,
    string rawBody,
    string secret,
    DateTimeOffset nowUtc)
{
    long? timestamp = null;
    string? providedV1 = null;

    foreach (string part in headerValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        int eq = part.IndexOf('=', StringComparison.Ordinal);
        if (eq <= 0 || eq == part.Length - 1)
        {
            continue;
        }

        string key = part[..eq];
        string value = part[(eq + 1)..];

        if (string.Equals(key, "t", StringComparison.Ordinal)
            && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedTs))
        {
            timestamp = parsedTs;
        }
        else if (string.Equals(key, "v1", StringComparison.Ordinal))
        {
            providedV1 = value;
        }
    }

    if (!timestamp.HasValue || string.IsNullOrWhiteSpace(providedV1))
    {
        return false;
    }

    long deltaSeconds = Math.Abs(nowUtc.ToUnixTimeSeconds() - timestamp.Value);
    if (deltaSeconds > 300)
    {
        return false;
    }

    if (!TryDecodeHex(providedV1, out byte[] providedBytes))
    {
        return false;
    }

    string signedPayload = $"{timestamp.Value.ToString(CultureInfo.InvariantCulture)}.{rawBody}";
    byte[] expectedBytes = HMACSHA256.HashData(
        Encoding.UTF8.GetBytes(secret),
        Encoding.UTF8.GetBytes(signedPayload));

    return providedBytes.Length == expectedBytes.Length
        && CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
}

static bool TryDecodeHex(string hex, out byte[] bytes)
{
    bytes = [];
    if (string.IsNullOrWhiteSpace(hex) || (hex.Length & 1) != 0)
    {
        return false;
    }

    foreach (char c in hex)
    {
        if (!Uri.IsHexDigit(c))
        {
            return false;
        }
    }

    bytes = Convert.FromHexString(hex);
    return true;
}

public sealed record LoginRequest(
    [property: Required, StringLength(64)] string Username,
    [property: Required, StringLength(128)] string Password);

public sealed record CreateNoteRequest(
    [property: Required, StringLength(120)] string Title,
    [property: StringLength(2000)] string? Body);

public sealed record NoteResponse(Guid Id, string Title, string Body, string OwnerUserId);

public sealed record RedeemCouponRequest(
    [property: Required, StringLength(64)] string Code);

public sealed record BatchOrdersRequest(List<BatchOrderItem>? Items);

public sealed record BatchOrderItem(
    [property: Required, StringLength(64)] string Sku,
    [property: Range(1, 1000)] int Quantity);

public sealed record CookieSessionRecord(
    string SessionId,
    string UserId,
    DateTimeOffset ExpiresAtUtc,
    bool IsRevoked = false);

public sealed record NoteRecord(Guid Id, string OwnerUserId, string Title, string Body);

public sealed class CookieSessionStore
{
    private readonly ConcurrentDictionary<string, CookieSessionRecord> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _demoCredentials = new(StringComparer.OrdinalIgnoreCase)
    {
        ["user-a"] = "demo-pass-a",
        ["user-b"] = "demo-pass-b"
    };

    public CookieSessionStore()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        _sessions["sid-owner-user-a"] = new CookieSessionRecord("sid-owner-user-a", "user-a", now.AddHours(2));
        _sessions["sid-other-user-b"] = new CookieSessionRecord("sid-other-user-b", "user-b", now.AddHours(2));
        _sessions["sid-expired"] = new CookieSessionRecord("sid-expired", "user-a", now.AddHours(-1));
        _sessions["sid-revoked"] = new CookieSessionRecord("sid-revoked", "user-a", now.AddHours(2), IsRevoked: true);
    }

    public bool TryAuthenticateUser(string username, string password, out string userId)
    {
        if (_demoCredentials.TryGetValue(username, out string? expectedPassword)
            && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(password),
                Encoding.UTF8.GetBytes(expectedPassword)))
        {
            userId = username.ToLowerInvariant();
            return true;
        }

        userId = string.Empty;
        return false;
    }

    public CookieSessionRecord CreateSession(string userId)
    {
        string sid = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        CookieSessionRecord record = new(sid, userId, DateTimeOffset.UtcNow.AddHours(1));
        _sessions[sid] = record;
        return record;
    }

    public bool TryValidateSession(string sessionId, out CookieSessionRecord? session)
    {
        if (_sessions.TryGetValue(sessionId, out CookieSessionRecord? candidate)
            && !candidate.IsRevoked
            && candidate.ExpiresAtUtc > DateTimeOffset.UtcNow)
        {
            session = candidate;
            return true;
        }

        session = null;
        return false;
    }
}

public sealed class NoteRepository
{
    private readonly ConcurrentDictionary<Guid, NoteRecord> _notes = new();

    public NoteRepository()
    {
        Guid seededId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        _notes[seededId] = new NoteRecord(seededId, "user-a", "Seeded Owner Note", "Visible only to user-a.");
    }

    public IReadOnlyList<NoteResponse> ListByOwner(string ownerUserId) =>
        _notes.Values
            .Where(n => string.Equals(n.OwnerUserId, ownerUserId, StringComparison.Ordinal))
            .Select(static n => new NoteResponse(n.Id, n.Title, n.Body, n.OwnerUserId))
            .ToList();

    public bool TryGetById(Guid id, out NoteRecord? note) => _notes.TryGetValue(id, out note);

    public NoteRecord Create(string ownerUserId, string title, string body)
    {
        NoteRecord record = new(Guid.NewGuid(), ownerUserId, title, body);
        _notes[record.Id] = record;
        return record;
    }
}

public sealed class CouponRedemptionService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, string> _redeemedByUser = new(StringComparer.OrdinalIgnoreCase);

    public async Task<bool> TryRedeemAsync(string code, string userId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_redeemedByUser.ContainsKey(code))
            {
                return false;
            }

            _redeemedByUser[code] = userId;
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }
}

public partial class Program;
