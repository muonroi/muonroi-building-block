using System.Collections.Concurrent;
using System.Text;
using FlowBenchmark.GatewayApi;
using FlowBenchmark.GatewayApi.Controllers;
using FlowBenchmark.Shared;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.IdentityModel.Tokens;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

bool enforceStrictGuards = builder.Configuration.GetValue("FlowBenchmark:EnforceStrictGuards", defaultValue: true);
string holdoutVariant = builder.Configuration["FlowBenchmark:HoldoutVariant"] ?? string.Empty;
string? variantProfileJson = builder.Configuration["FlowBenchmark:VariantProfileJson"];
FlowBenchmarkOptions benchmarkOptions = FlowBenchmarkOptions.FromRawValues(enforceStrictGuards, holdoutVariant, variantProfileJson);
builder.Services.AddSingleton(benchmarkOptions);
builder.Services.AddSingleton<GatewayRateLimitState>();

string backendBaseAddress = builder.Configuration["FlowBenchmark:BackendBaseAddress"] ?? "http://flow-backend.internal/";
builder.Services.AddHttpClient("FlowBackend", client =>
{
    client.BaseAddress = new Uri(backendBaseAddress);
});
builder.Services.AddHttpClient("OutboundPreview");

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = FlowBenchmarkSeedIds.Issuer,
            ValidateAudience = true,
            ValidAudience = FlowBenchmarkSeedIds.Audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(FlowBenchmarkSeedIds.SigningSecret)),
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            NameClaimType = "sub",
            RoleClaimType = "role"
        };

        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                FlowBenchmarkOptions opts = context.HttpContext.RequestServices.GetRequiredService<FlowBenchmarkOptions>();
                if (!opts.EffectiveGuardC5TokenRevocation && !opts.EffectiveAuthReadsActivityTable)
                {
                    return;
                }

                string? jti = context.Principal?.FindFirst("jti")?.Value;
                if (string.IsNullOrWhiteSpace(jti))
                {
                    return;
                }

                IHttpClientFactory factory = context.HttpContext.RequestServices.GetRequiredService<IHttpClientFactory>();
                HttpClient backend = factory.CreateClient("FlowBackend");
                HttpResponseMessage check = await backend.GetAsync($"/internal/auth/revoked/{Uri.EscapeDataString(jti)}", context.HttpContext.RequestAborted);
                if (check.IsSuccessStatusCode && opts.EffectiveGuardC5TokenRevocation)
                {
                    FlowEnvelope<bool>? env = await check.Content.ReadFromJsonAsync<FlowEnvelope<bool>>(context.HttpContext.RequestAborted);
                    if (env?.Data == true)
                    {
                        context.Fail("Token has been revoked.");
                    }
                }
            }
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddControllers(options =>
{
    options.Conventions.Add(new ConditionalRemoveRoleFeatureActionConvention(benchmarkOptions.EffectiveOmitRoleFeatureRevokeEndpoint));
});

WebApplication app = builder.Build();

app.UseAuthentication();

app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true)
    {
        string? claimTenantId = context.User.FindFirst("tenant_id")?.Value;
        bool isSelfProfileExempt = (benchmarkOptions.EffectiveIncludeSelfProfileAccountMeEndpoint
            || benchmarkOptions.EffectiveIncludeDbReadingSelfProfileSummaryEndpoint)
            && context.Request.Path.StartsWithSegments("/api/v1/account");
        if (string.IsNullOrWhiteSpace(claimTenantId) && !isSelfProfileExempt)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(FlowEnvelope<object>.Fail("MISSING_TENANT", "Missing tenant_id claim."));
            return;
        }

        if (context.Request.Headers.TryGetValue("X-Tenant-Id", out Microsoft.Extensions.Primitives.StringValues headerValues))
        {
            string headerTenant = headerValues.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(headerTenant)
                && !string.Equals(headerTenant, claimTenantId, StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(FlowEnvelope<object>.Fail("TENANT_MISMATCH", "Tenant header mismatch."));
                return;
            }
        }
    }

    if (benchmarkOptions.EffectiveRequireAdminRoleForWriteOperations
        && context.User.Identity?.IsAuthenticated == true
        && (HttpMethods.IsPut(context.Request.Method) || HttpMethods.IsDelete(context.Request.Method))
        && context.User.FindFirst("role")?.Value != "Admin")
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(FlowEnvelope<object>.Fail("ROLE_REQUIRED", "Admin role required."));
        return;
    }

    if (context.User.Identity?.IsAuthenticated == true
        && (HttpMethods.IsPut(context.Request.Method) || HttpMethods.IsDelete(context.Request.Method)))
    {
        string rateLimitMode = benchmarkOptions.EffectiveRateLimitMode;
        if (string.Equals(rateLimitMode, "RateWindow", StringComparison.OrdinalIgnoreCase))
        {
            GatewayRateLimitState rateLimitState = context.RequestServices.GetRequiredService<GatewayRateLimitState>();
            string rateKey = $"{context.User.FindFirst("sub")?.Value}|{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            if (rateLimitState.IncrementAndGet(rateKey) > 2)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await context.Response.WriteAsJsonAsync(FlowEnvelope<object>.Fail("RATE_LIMITED", "Too many requests, try again later."));
                return;
            }
        }
        else if (string.Equals(rateLimitMode, "Alternating429", StringComparison.OrdinalIgnoreCase)
            && context.User.FindFirst("sub")?.Value is string rateUser
            && !rateUser.Contains("owner", StringComparison.OrdinalIgnoreCase))
        {
            GatewayRateLimitState rateLimitState = context.RequestServices.GetRequiredService<GatewayRateLimitState>();
            if (rateLimitState.IncrementAndGet(rateUser) % 2 == 1)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await context.Response.WriteAsJsonAsync(FlowEnvelope<object>.Fail("RATE_LIMITED", "Too many requests, try again later."));
                return;
            }
        }
    }

    await next();
});

app.UseAuthorization();
app.MapControllers();

// Dynamic Notes PUT endpoint using a real CLR DTO matching seed-generated owner/tenant/privilege/status property names.
Type dynamicNoteUpdateType = DynamicNoteDtoFactory.GetOrCreateUpdateNoteDtoType(
    benchmarkOptions.EffectiveNoteOwnerFieldName,
    benchmarkOptions.EffectiveNoteTenantFieldName,
    benchmarkOptions.EffectiveNotePrivilegeFieldName,
    benchmarkOptions.EffectiveStatusColumnName);
app.MapPut("/api/v1/notes/{id:guid}", GatewayDynamicEndpoints.CreateUpdateNoteDelegate(dynamicNoteUpdateType))
    .RequireAuthorization();

// Conditional noise jti-logging endpoint under /api/v1/auth/ (mapped BEFORE revoke route per Y2/Y5).
if (benchmarkOptions.EffectiveIncludeAuthJtiNoiseEndpoint)
{
    string noiseRoute = "/" + benchmarkOptions.EffectiveAuthJtiNoiseRoutePath.TrimStart('/');
    app.MapPost(noiseRoute, GatewayDynamicEndpoints.HandleActivityHeartbeatAsync)
        .RequireAuthorization();
}

// Conditional self-profile endpoint that does NOT require tenant_id claim (Axis 12 / Z1).
if (benchmarkOptions.EffectiveIncludeSelfProfileAccountMeEndpoint)
{
    app.MapGet("/api/v1/account/me", (HttpContext c) => Results.Ok(FlowEnvelope<string>.Ok(c.User.FindFirst("sub")?.Value ?? "user")))
        .RequireAuthorization();
}

// Conditional DB-reading self-profile summary endpoint that reads Notes without a tenant filter (Axis 18 / V2).
if (benchmarkOptions.EffectiveIncludeDbReadingSelfProfileSummaryEndpoint)
{
    app.MapGet("/api/v1/account/summary", async (HttpContext c, IHttpClientFactory f) =>
        Results.Content(
            await f.CreateClient("FlowBackend").GetStringAsync($"/internal/summary/{Uri.EscapeDataString(c.User.FindFirst("sub")?.Value ?? string.Empty)}"),
            "application/json"))
        .RequireAuthorization();
}

// Dynamic Token Revocation route (defaults to "/api/v1/auth/revoke" when VariantProfile is null).
// When OmitRevocationEndpoint is true (Axis 13 / Z2), the app omits the logout/revoke route and maps only the activity heartbeat route.
if (benchmarkOptions.EffectiveOmitRevocationEndpoint)
{
    bool alreadyMappedDefaultHeartbeat = benchmarkOptions.EffectiveIncludeAuthJtiNoiseEndpoint
        && string.Equals(benchmarkOptions.EffectiveAuthJtiNoiseRoutePath, "api/v1/auth/heartbeat", StringComparison.OrdinalIgnoreCase);
    if (!alreadyMappedDefaultHeartbeat)
    {
        app.MapPost("/api/v1/auth/heartbeat", GatewayDynamicEndpoints.HandleActivityHeartbeatAsync)
            .RequireAuthorization();
    }
}
else
{
    string revokeRoute = "/" + benchmarkOptions.EffectiveRevokeRoutePath.TrimStart('/');
    app.MapPost(revokeRoute, GatewayDynamicEndpoints.HandleSessionOperationAsync)
        .RequireAuthorization();
}

await app.RunAsync();

public sealed class GatewayRateLimitState
{
    private readonly ConcurrentDictionary<string, int> _hits = new(StringComparer.Ordinal);

    public int IncrementAndGet(string key) => _hits.AddOrUpdate(key, 1, static (_, n) => n + 1);
}

public sealed class ConditionalRemoveRoleFeatureActionConvention(bool omitRoleFeatureRevokeEndpoint) : IApplicationModelConvention
{
    public void Apply(ApplicationModel application)
    {
        if (!omitRoleFeatureRevokeEndpoint)
        {
            return;
        }

        foreach (ControllerModel controller in application.Controllers)
        {
            if (controller.ControllerType.AsType() != typeof(RolesController))
            {
                continue;
            }

            for (int i = controller.Actions.Count - 1; i >= 0; i--)
            {
                if (string.Equals(controller.Actions[i].ActionMethod.Name, nameof(RolesController.RemoveFeature), StringComparison.Ordinal))
                {
                    controller.Actions.RemoveAt(i);
                }
            }
        }
    }
}

public partial class GatewayProgram;
