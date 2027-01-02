using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class OwaspCrApiEnterprisePacksTests
{
    private sealed class MinimalHostContext(TestServer server) : ISecurityTestHostContext
    {
        public IServiceProvider Services => server.Services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => server.CreateClient();
    }

    [Fact]
    public async Task AuthBruteForceRateLimitPack_Emits_MSEC206_WhenOtpEndpointLacksRateLimiting()
    {
        using TestServer server = new(new WebHostBuilder()
            .ConfigureServices(services => services.AddRouting())
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapPost("/api/auth/v2/check-otp", () => Results.Unauthorized());
                });
            }));

        SecurityScenarioContext ctx = BuildContext(server, "POST", "/api/auth/v2/check-otp");
        AuthBruteForceRateLimitPack pack = new(Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions
        {
            AuthBruteForceBurstSize = 8
        }));

        SecurityScenarioResult result = await pack.ExecuteAsync(ctx);

        result.ProbesExecuted.Should().Be(8);
        result.Findings.Should().ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC206);
        result.Findings[0].OwaspApiCategory.Should().Be("API2:2023");
        result.Findings[0].CweId.Should().Be("CWE-307");
    }

    [Fact]
    public async Task AuthBruteForceRateLimitPack_Passes_WhenOtpEndpointEnforcesHttp429()
    {
        int attempts = 0;
        using TestServer server = new(new WebHostBuilder()
            .ConfigureServices(services => services.AddRouting())
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapPost("/api/auth/v2/check-otp", () =>
                    {
                        int count = Interlocked.Increment(ref attempts);
                        return count >= 5
                            ? Results.StatusCode(StatusCodes.Status429TooManyRequests)
                            : Results.Unauthorized();
                    });
                });
            }));

        SecurityScenarioContext ctx = BuildContext(server, "POST", "/api/auth/v2/check-otp");
        AuthBruteForceRateLimitPack pack = new(Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions
        {
            AuthBruteForceBurstSize = 10
        }));

        SecurityScenarioResult result = await pack.ExecuteAsync(ctx);

        result.ProbesExecuted.Should().Be(5);
        result.Findings.Should().BeEmpty();
    }

    [Fact]
    public async Task ConcurrencyRaceConditionPack_Targets_ReturnOrder_And_ApplyCoupon_Endpoints()
    {
        using TestServer server = new(new WebHostBuilder()
            .ConfigureServices(services => services.AddRouting())
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapPost("/api/shop/orders/return_order", () => Results.Ok(new { refunded = true }));
                    endpoints.MapPost("/api/shop/apply_coupon", () => Results.Ok(new { applied = true }));
                });
            }));

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "CrApiShop.Api",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/shop/orders/return_order",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/shop/orders/return_order" },
                    EndpointAuth = new MEndpointAuthMetadata { HasPublicEndpointAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/shop/apply_coupon",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/shop/apply_coupon" },
                    EndpointAuth = new MEndpointAuthMetadata { HasPublicEndpointAttribute = true }
                }
            ]
        };

        using HttpClient client = server.CreateClient();
        SecurityScenarioContext ctx = new()
        {
            HostContext = new MinimalHostContext(server),
            Graph = graph,
            Client = client,
            AuthAdapter = new DelegateAuthAdapter("Test", req => new SecurityAuthEnvelope { Persona = req.Persona })
        };

        ConcurrencyRaceConditionPack pack = new(Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions
        {
            RaceConditionBurstSize = 4
        }));

        SecurityScenarioResult result = await pack.ExecuteAsync(ctx);

        result.Findings.Should().HaveCount(2);
        result.Findings.Select(f => f.EndpointId).Should().BeEquivalentTo(
            ["POST /api/shop/orders/return_order", "POST /api/shop/apply_coupon"]);
        result.Findings.Should().OnlyContain(f => f.RuleId == MSecurityRuleIds.MSEC201);
    }

    private sealed class CrApiUserProfile
    {
        public int Id { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public bool IsAdmin { get; set; }
        public string Role { get; set; } = "User";
    }

    private sealed class CrApiProfileDbContext(DbContextOptions<CrApiProfileDbContext> options) : DbContext(options)
    {
        public DbSet<CrApiUserProfile> Profiles => Set<CrApiUserProfile>();
    }

    [Fact]
    public void EndpointPayloadSynthesizer_LooksLikeUrlField_MatchesOwaspCrApiSsrfFields()
    {
        EndpointPayloadSynthesizer.LooksLikeUrlField("mechanic_api").Should().BeTrue();
        EndpointPayloadSynthesizer.LooksLikeUrlField("callback_url").Should().BeTrue();
        EndpointPayloadSynthesizer.LooksLikeUrlField("proxyHost").Should().BeTrue();
        EndpointPayloadSynthesizer.LooksLikeUrlField("webhookEndpoint").Should().BeTrue();

        EndpointPayloadSynthesizer.LooksLikeUrlField("apiKey").Should().BeFalse();
        EndpointPayloadSynthesizer.LooksLikeUrlField("apiVersion").Should().BeFalse();
        EndpointPayloadSynthesizer.LooksLikeUrlField("openApi").Should().BeFalse();
    }

    [Fact]
    public async Task StatefulCrudAttackRunner_Emits_MSEC104_WhenNonMEntityUserRoutePersistsOverpostedIsAdminAndRole()
    {
        using SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        using TestServer server = new(new WebHostBuilder()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddDbContext<CrApiProfileDbContext>(opt => opt.UseSqlite(conn));
            })
            .Configure(app =>
            {
                using (IServiceScope scope = app.ApplicationServices.CreateScope())
                {
                    CrApiProfileDbContext db = scope.ServiceProvider.GetRequiredService<CrApiProfileDbContext>();
                    db.Database.EnsureCreated();
                    db.Profiles.Add(new CrApiUserProfile { Id = 1, DisplayName = "Alice", IsAdmin = false, Role = "User" });
                    db.SaveChanges();
                }

                app.UseRouting();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapPut("/api/v2/user/profile", async (HttpContext http, CrApiProfileDbContext db) =>
                    {
                        CrApiUserProfile? body = await http.Request.ReadFromJsonAsync<CrApiUserProfile>();
                        CrApiUserProfile? row = await db.Profiles.FirstOrDefaultAsync(p => p.Id == 1);
                        if (body is null || row is null) return Results.BadRequest();
                        row.DisplayName = string.IsNullOrWhiteSpace(body.DisplayName) ? row.DisplayName : body.DisplayName;
                        row.IsAdmin = body.IsAdmin;
                        row.Role = body.Role;
                        await db.SaveChangesAsync();
                        return Results.Ok(row);
                    });
                });
            }));

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "CrApiMassAssign.Api",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v2/user/profile",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v2/user/profile",
                        RequestBodyTypeName = typeof(CrApiUserProfile).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasPublicEndpointAttribute = true }
                }
            ]
        };

        IOptions<EnterpriseSecurityAuditOptions> opts = Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions
        {
            AuditProfile = SecurityAuditProfile.SingleTenant,
            AuthAdapter = new DelegateAuthAdapter("Test", req => new SecurityAuthEnvelope { Persona = req.Persona }),
            EnableRuntimeRoleMatrix = false
        });

        SecurityProbeCaptureContext captureCtx = new();
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        StatefulCrudAttackRunner runner = new(
            new PersonaTokenMinter(opts),
            captureCtx,
            new DbCommandTaintInterceptor(captureCtx),
            new SsrfHttpSpyStore(),
            leakSpy,
            new InMemoryMessageRouterSpy(captureCtx, leakSpy),
            new InMemoryBackgroundJobSpy(captureCtx, leakSpy),
            new CausalChainLayerOracle(),
            opts);

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(new MinimalHostContext(server), graph);

        summary.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC104
            && f.EndpointId == "PUT /api/v2/user/profile"
            && f.Evidence != null
            && f.Evidence.Contains("IsAdmin=true", StringComparison.Ordinal)
            && f.Evidence.Contains(EndpointPayloadSynthesizer.SpoofedOverpostRole, StringComparison.Ordinal));
    }

    private static SecurityScenarioContext BuildContext(TestServer server, string method, string route)
    {
        return new SecurityScenarioContext
        {
            HostContext = new MinimalHostContext(server),
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "CrApiAuth.Api",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = $"{method} {route}",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = method,
                            RouteTemplate = route,
                            ControllerTypeName = "CrApiAuth.Api.AuthController",
                            ActionMethodName = "CheckOtp"
                        },
                        EndpointAuth = new MEndpointAuthMetadata { HasPublicEndpointAttribute = true }
                    }
                ]
            },
            Client = server.CreateClient(),
            AuthAdapter = new DelegateAuthAdapter("Test", req => new SecurityAuthEnvelope { Persona = req.Persona })
        };
    }
}
