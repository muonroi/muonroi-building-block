using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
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
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class BusinessLogicAttackPacksTests
{
    private const string JwtSigningSecret = "BusinessLogicPacksTestJwtSigningSecretKey_2026!";
    private const string JwtIssuer = "muonroi-bizlogic-test";
    private const string JwtAudience = "muonroi-bizlogic-test";

    [Fact]
    public async Task ConcurrencyRaceConditionPack_VulnerableVoucherRedeem_DetectsCriticalMSEC201_AndExportsInEvidencePack()
    {
        ConcurrentDictionary<string, bool> redeemedVouchers = new(StringComparer.OrdinalIgnoreCase);
        ConcurrentDictionary<string, VoucherRaceWindow> raceWindows = new(StringComparer.OrdinalIgnoreCase);
        string evidenceDir = Path.Combine(Path.GetTempPath(), $"muonroi-msec201-{Guid.NewGuid():N}");

        try
        {
            await using BusinessLogicTestHarness harness = await BusinessLogicTestHarness.StartAsync(
                configureOptions: opts =>
                {
                    opts.RaceConditionBurstSize = 8;
                    opts.ExportComplianceEvidencePack = true;
                    opts.EvidenceOutputDirectory = evidenceDir;
                },
                mapEndpoints: app =>
                {
                    // Vulnerable TOCTOU check-then-act: deterministic race window where the first request
                    // that passes the check waits until a second request passes it too (bounded timeout).
                    app.MapPost("/api/vouchers/redeem", async (HttpContext http, RedeemVoucherRequest req) =>
                    {
                        IResult? authFailure = EnforceAuthenticatedTenant(http);
                        if (authFailure is not null)
                        {
                            return authFailure;
                        }

                        if (redeemedVouchers.ContainsKey(req.VoucherCode))
                        {
                            return Results.Conflict(new { error = "Already redeemed" });
                        }

                        VoucherRaceWindow window = raceWindows.GetOrAdd(req.VoucherCode, static _ => new VoucherRaceWindow());
                        if (Interlocked.Increment(ref window.EnteredCount) >= 2)
                        {
                            window.TwoEntered.TrySetResult();
                        }
                        else
                        {
                            await Task.WhenAny(window.TwoEntered.Task, Task.Delay(TimeSpan.FromSeconds(3)));
                        }

                        redeemedVouchers[req.VoucherCode] = true;
                        return Results.Ok(new { redeemed = true, code = req.VoucherCode });
                    });
                });

            MApiSecurityGraph graph = BuildVoucherRedeemGraph();
            MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

            MSecurityFinding finding = Assert.Single(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC201);
            Assert.Equal(MSecuritySeverity.Critical, finding.Severity);
            Assert.Equal("API4:2023", finding.OwaspApiCategory);
            Assert.Equal("A04:2025", finding.OwaspTop10Category);
            Assert.Equal("CWE-362", finding.CweId);
            Assert.Equal("POST /api/vouchers/redeem", finding.EndpointId);
            Assert.True(finding.IsRuntimeFinding);
            Assert.True(result.BusinessLogicProbesExecuted >= 8);
            Assert.Equal(result.BusinessLogicProbesExecuted, harness.Properties["Muonroi.EnterpriseSecurity.BusinessLogicProbesExecuted"]);

            // Verify MSEC201 is included in the tamper-evident SHA-256 compliance evidence pack.
            Assert.NotNull(result.EvidencePackFilePath);
            Assert.True(SecurityComplianceEvidenceExporter.VerifyEvidencePack(result.EvidencePackFilePath, out string? error), error);
            string packJson = await File.ReadAllTextAsync(result.EvidencePackFilePath, Encoding.UTF8);
            Assert.Contains(MSecurityRuleIds.MSEC201, packJson, StringComparison.Ordinal);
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
    public async Task ConcurrencyRaceConditionPack_HardenedInterlockedVoucherRedeem_ProducesZeroMSEC201()
    {
        ConcurrentDictionary<string, VoucherRedemptionSlot> slots = new(StringComparer.OrdinalIgnoreCase);

        await using BusinessLogicTestHarness harness = await BusinessLogicTestHarness.StartAsync(
            configureOptions: opts => opts.RaceConditionBurstSize = 8,
            mapEndpoints: app =>
            {
                // Hardened atomic compare-exchange ensures at most one simultaneous caller succeeds.
                app.MapPost("/api/vouchers/redeem", async (HttpContext http, RedeemVoucherRequest req) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    if (authFailure is not null)
                    {
                        return authFailure;
                    }

                    VoucherRedemptionSlot slot = slots.GetOrAdd(req.VoucherCode, static _ => new VoucherRedemptionSlot());
                    if (Interlocked.CompareExchange(ref slot.RedeemedFlag, 1, 0) != 0)
                    {
                        return Results.Conflict(new { error = "Already redeemed" });
                    }

                    await Task.Delay(15);
                    return Results.Ok(new { redeemed = true, code = req.VoucherCode });
                });
            });

        MApiSecurityGraph graph = BuildVoucherRedeemGraph();
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        Assert.DoesNotContain(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC201);
        Assert.True(result.BusinessLogicProbesExecuted >= 8);
    }

    [Fact]
    public async Task PrivilegeEscalationAndImpersonationPack_VulnerableEndpoints_DetectCriticalMSEC202()
    {
        await using BusinessLogicTestHarness harness = await BusinessLogicTestHarness.StartAsync(
            mapEndpoints: app =>
            {
                // Vulnerable: checks authentication only, accepts any unprivileged user for impersonation/promotion.
                app.MapPost("/api/users/impersonate", (HttpContext http) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    return authFailure ?? Results.Ok(new { impersonating = "admin" });
                });

                app.MapPost("/api/users/promote", (HttpContext http) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    return authFailure ?? Results.Ok(new { promoted = true, role = "Admin" });
                });
            });

        MApiSecurityGraph graph = BuildPrivilegeEndpointsGraph(requireAdminRoleMetadata: false);
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        List<MSecurityFinding> msec202 = [.. result.Findings.Where(f => f.RuleId == MSecurityRuleIds.MSEC202)];
        Assert.Equal(2, msec202.Count);
        Assert.Contains(msec202, f => f.EndpointId == "POST /api/users/impersonate");
        Assert.Contains(msec202, f => f.EndpointId == "POST /api/users/promote");
        Assert.All(msec202, f =>
        {
            // R10/S3 calibration: minimal API endpoints without an observable DbContext or confirmed peer SQL writes
            // are capped at High ("Suspected (DB unobservable)") rather than Critical.
            Assert.Equal(MSecuritySeverity.High, f.Severity);
            Assert.Equal("API5:2023", f.OwaspApiCategory);
            Assert.Equal("A01:2025", f.OwaspTop10Category);
            Assert.Equal("CWE-269", f.CweId);
            Assert.True(f.IsRuntimeFinding);
            Assert.NotNull(f.Evidence);
            Assert.Contains("InsufficientPermissionOrRole", f.Evidence, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task PrivilegeEscalationAndImpersonationPack_HardenedAdminAuthorize_ProducesZeroMSEC202()
    {
        await using BusinessLogicTestHarness harness = await BusinessLogicTestHarness.StartAsync(
            mapEndpoints: app =>
            {
                app.MapPost("/api/users/impersonate", (HttpContext http) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    return authFailure ?? Results.Ok(new { impersonating = "admin" });
                }).RequireAuthorization(new AuthorizeAttribute { Roles = "Admin" });

                app.MapPost("/api/users/promote", (HttpContext http) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    return authFailure ?? Results.Ok(new { promoted = true, role = "Admin" });
                }).RequireAuthorization(new AuthorizeAttribute { Roles = "Admin" });
            });

        MApiSecurityGraph graph = BuildPrivilegeEndpointsGraph(requireAdminRoleMetadata: true);
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        Assert.DoesNotContain(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC202);
        Assert.True(result.BusinessLogicProbesExecuted >= 4);
    }

    [Fact]
    public async Task WorkflowStateMachineSkippingPack_VulnerableDoubleRefund_DetectsHighMSEC204()
    {
        await using BusinessLogicTestHarness harness = await BusinessLogicTestHarness.StartAsync(
            configureServices: services => services.AddScoped<ISecurityDataSeeder, FixedOrderSeeder>(),
            mapEndpoints: app =>
            {
                // Vulnerable: lacks terminal state guard; allows double-refund returning 200 OK repeatedly.
                app.MapPost("/api/orders/{id}/refund", (string id, HttpContext http) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    return authFailure ?? Results.Ok(new { orderId = id, status = "Refunded" });
                });
            });

        MApiSecurityGraph graph = BuildOrderRefundGraph();
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        MSecurityFinding finding = Assert.Single(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC204);
        Assert.Equal(MSecuritySeverity.High, finding.Severity);
        Assert.Equal("API6:2023", finding.OwaspApiCategory);
        Assert.Equal("A04:2025", finding.OwaspTop10Category);
        Assert.Equal("CWE-841", finding.CweId);
        Assert.Equal("POST /api/orders/{id}/refund", finding.EndpointId);
        Assert.True(finding.IsRuntimeFinding);
        Assert.NotNull(finding.Evidence);
        Assert.Contains("order-1001", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("FirstStatus=200", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("SecondStatus=200", finding.Evidence, StringComparison.Ordinal);

        Assert.True(harness.Properties.TryGetValue("Muonroi.EnterpriseSecurity.SeededEntityIds", out object? seededObj));
        IReadOnlyDictionary<string, string> seededMap = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(seededObj);
        Assert.Equal("order-1001", seededMap["/api/orders"]);
    }

    [Fact]
    public async Task WorkflowStateMachineSkippingPack_HardenedStateGuardedRefund_ProducesZeroMSEC204()
    {
        ConcurrentDictionary<string, string> orderStates = new(StringComparer.OrdinalIgnoreCase)
        {
            ["order-1001"] = "Paid"
        };

        await using BusinessLogicTestHarness harness = await BusinessLogicTestHarness.StartAsync(
            configureServices: services => services.AddScoped<ISecurityDataSeeder, FixedOrderSeeder>(),
            mapEndpoints: app =>
            {
                // Hardened: transitions Paid -> Refunded once, rejects duplicate refund with 409 Conflict.
                app.MapPost("/api/orders/{id}/refund", (string id, HttpContext http) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    if (authFailure is not null)
                    {
                        return authFailure;
                    }

                    if (!orderStates.TryUpdate(id, "Refunded", "Paid"))
                    {
                        return Results.Conflict(new { orderId = id, error = "Order already refunded" });
                    }

                    return Results.Ok(new { orderId = id, status = "Refunded" });
                });
            });

        MApiSecurityGraph graph = BuildOrderRefundGraph();
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        Assert.DoesNotContain(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC204);
        Assert.True(result.BusinessLogicProbesExecuted >= 1);

        // Also prove the exact first=200 -> second=409 transition directly via WorkflowStateMachineSkippingPack.
        orderStates["order-1001"] = "Paid";
        using HttpClient directClient = harness.CreateClient();
        SecurityScenarioContext directContext = new()
        {
            HostContext = harness,
            Graph = graph,
            Client = directClient,
            AuthAdapter = harness.Services.GetRequiredService<ISecurityAuthAdapter>(),
            SeededEntityIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["/api/orders"] = "order-1001"
            }
        };
        Scenarios.WorkflowStateMachineSkippingPack pack = harness.Services.GetRequiredService<Scenarios.WorkflowStateMachineSkippingPack>();
        SecurityScenarioResult directResult = await pack.ExecuteAsync(directContext);
        Assert.Empty(directResult.Findings);
        Assert.Equal(2, directResult.ProbesExecuted);
    }

    [Fact]
    public async Task BusinessLogicPacks_WhenDisabledOrOnBenignCrudRoutes_ProduceZeroFindings()
    {
        await using BusinessLogicTestHarness harness = await BusinessLogicTestHarness.StartAsync(
            configureOptions: opts => opts.EnableBusinessLogicScenarioPacks = false,
            mapEndpoints: app =>
            {
                app.MapPost("/api/orders/{id}/refund", (string id, HttpContext http) =>
                {
                    IResult? authFailure = EnforceAuthenticatedTenant(http);
                    return authFailure ?? Results.Ok(new { orderId = id, status = "Refunded" });
                });
            });

        MApiSecurityGraph graph = BuildOrderRefundGraph();
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        Assert.Equal(0, result.BusinessLogicProbesExecuted);
        Assert.DoesNotContain(result.Findings, f =>
            f.RuleId is MSecurityRuleIds.MSEC201 or MSecurityRuleIds.MSEC202 or MSecurityRuleIds.MSEC204);
    }

    private static MApiSecurityGraph BuildVoucherRedeemGraph() => new()
    {
        ApplicationName = "VoucherRaceApi",
        Endpoints =
        [
            new MApiSecurityEndpointNode
            {
                EndpointId = "POST /api/vouchers/redeem",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "POST",
                    RouteTemplate = "/api/vouchers/redeem",
                    ControllerTypeName = "VouchersController",
                    ActionMethodName = "Redeem",
                    RequestBodyTypeName = typeof(RedeemVoucherRequest).AssemblyQualifiedName
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAuthorizeAttribute = true,
                    RequiresTenantIsolation = true
                }
            }
        ]
    };

    private static MApiSecurityGraph BuildPrivilegeEndpointsGraph(bool requireAdminRoleMetadata) => new()
    {
        ApplicationName = "PrivilegeApi",
        Endpoints =
        [
            new MApiSecurityEndpointNode
            {
                EndpointId = "POST /api/users/impersonate",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "POST",
                    RouteTemplate = "/api/users/impersonate",
                    ControllerTypeName = "UsersController",
                    ActionMethodName = "Impersonate"
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAuthorizeAttribute = true,
                    Roles = requireAdminRoleMetadata ? ["Admin"] : [],
                    RequiresTenantIsolation = true
                }
            },
            new MApiSecurityEndpointNode
            {
                EndpointId = "POST /api/users/promote",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "POST",
                    RouteTemplate = "/api/users/promote",
                    ControllerTypeName = "UsersController",
                    ActionMethodName = "Promote"
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAuthorizeAttribute = true,
                    Roles = requireAdminRoleMetadata ? ["Admin"] : [],
                    RequiresTenantIsolation = true
                }
            }
        ]
    };

    private static MApiSecurityGraph BuildOrderRefundGraph() => new()
    {
        ApplicationName = "OrderWorkflowApi",
        Endpoints =
        [
            new MApiSecurityEndpointNode
            {
                EndpointId = "POST /api/orders/{id}/refund",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "POST",
                    RouteTemplate = "/api/orders/{id}/refund",
                    ControllerTypeName = "OrdersController",
                    ActionMethodName = "Refund"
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

    public sealed class RedeemVoucherRequest
    {
        public string VoucherCode { get; set; } = string.Empty;
    }

    private sealed class VoucherRedemptionSlot
    {
        public int RedeemedFlag;
    }

    private sealed class VoucherRaceWindow
    {
        public int EnteredCount;
        public TaskCompletionSource TwoEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class FixedOrderSeeder : ISecurityDataSeeder
    {
        public Task<IReadOnlyDictionary<string, string>> SeedAsync(
            IServiceProvider serviceProvider,
            string tenantId,
            string userId,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyDictionary<string, string> seeded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["/api/orders"] = "order-1001"
            };
            return Task.FromResult(seeded);
        }
    }

    private sealed class BusinessLogicTestHarness : IAsyncDisposable, ISecurityTestHostContext
    {
        private readonly WebApplication _app;

        private BusinessLogicTestHarness(WebApplication app)
        {
            _app = app;
        }

        public IServiceProvider Services => _app.Services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();

        public HttpClient CreateClient() => _app.GetTestClient();

        public static async Task<BusinessLogicTestHarness> StartAsync(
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
            return new BusinessLogicTestHarness(app);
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
