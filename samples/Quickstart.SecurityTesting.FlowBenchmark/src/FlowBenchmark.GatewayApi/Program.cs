using System.Text;
using FlowBenchmark.Shared;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

bool enforceStrictGuards = builder.Configuration.GetValue("FlowBenchmark:EnforceStrictGuards", defaultValue: true);
string holdoutVariant = builder.Configuration["FlowBenchmark:HoldoutVariant"] ?? string.Empty;
string? variantProfileJson = builder.Configuration["FlowBenchmark:VariantProfileJson"];
builder.Services.AddSingleton(FlowBenchmarkOptions.FromRawValues(enforceStrictGuards, holdoutVariant, variantProfileJson));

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
                if (!opts.EffectiveGuardC5TokenRevocation)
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
                if (check.IsSuccessStatusCode)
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
builder.Services.AddControllers();

WebApplication app = builder.Build();

app.UseAuthentication();

app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true)
    {
        string? claimTenantId = context.User.FindFirst("tenant_id")?.Value;
        if (string.IsNullOrWhiteSpace(claimTenantId))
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

    await next();
});

app.UseAuthorization();
app.MapControllers();

await app.RunAsync();

public partial class GatewayProgram;
