using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Scenarios;

namespace Muonroi.SecurityTesting.Tests;

public sealed class BusinessLogicScenarioTests
{
    [Fact]
    public async Task SecurityScenarioBuilder_SingleProbe_Detects_Unauthorized_2xx_And_Supports_Custom_Detector()
    {
        ApiKeyAuthAdapter authAdapter = new()
        {
            HeaderName = "X-Api-Key",
            ValidOwnerKey = "owner-secret",
            InsufficientScopeKey = "low-priv-secret",
            IsSingleTenant = true
        };

        ISecurityAttackScenario defaultDetectorScenario = SecurityScenarioBuilder
            .Create("LowPrivAdminBypassProbe", MSecurityRuleIds.MSEC202)
            .WithSeverity(MSecuritySeverity.Critical)
            .WithTaxonomy("API5:2023", "A01:2025", "CWE-269")
            .AddProbe(
                HttpMethod.Post,
                "/api/business-probe/unprotected-action",
                SecurityPersonaDescriptor.InsufficientPermissionOrRole,
                "{\"action\":\"promote\"}")
            .AddProbe(
                HttpMethod.Post,
                "/api/business-probe/protected-action",
                SecurityPersonaDescriptor.InsufficientPermissionOrRole,
                "{\"action\":\"promote\"}")
            .Build();

        ISecurityAttackScenario customDetectorScenario = SecurityScenarioBuilder
            .Create("CustomEvidenceDetectorProbe", MSecurityRuleIds.MSEC204)
            .WithSeverity(MSecuritySeverity.High)
            .WithTaxonomy("API6:2023", "A04:2025", "CWE-841")
            .AddProbe(
                HttpMethod.Post,
                "/api/business-probe/unprotected-action",
                SecurityPersonaDescriptor.AuthorizedOwner,
                "{\"action\":\"skip-approval\"}",
                (_, response, body) => Task.FromResult<string?>(
                    response.IsSuccessStatusCode && body.Contains("promoted", StringComparison.OrdinalIgnoreCase)
                        ? "CustomDetector: workflow accepted direct promotion without approval"
                        : null))
            .Build();

        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<SingleProbeBusinessLogicStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.AuthAdapter = authAdapter;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.CustomScenarios.Add(defaultDetectorScenario);
                options.CustomScenarios.Add(customDetectorScenario);
            });

        report.Coverage.BusinessLogicProbesExecuted.Should().Be(3);

        MSecurityFinding defaultFinding = report.Findings.Single(static f => f.RuleId == MSecurityRuleIds.MSEC202);
        defaultFinding.Severity.Should().Be(MSecuritySeverity.Critical);
        defaultFinding.OwaspApiCategory.Should().Be("API5:2023");
        defaultFinding.OwaspTop10Category.Should().Be("A01:2025");
        defaultFinding.CweId.Should().Be("CWE-269");
        defaultFinding.EndpointId.Should().Be("POST /api/business-probe/unprotected-action");
        defaultFinding.IsRuntimeFinding.Should().BeTrue();
        defaultFinding.Evidence.Should().Contain("InsufficientPermissionOrRole");

        // The protected action returned 403 and must not raise a finding
        report.Findings.Should().NotContain(static f =>
            f.RuleId == MSecurityRuleIds.MSEC202
            && f.EndpointId == "POST /api/business-probe/protected-action");

        MSecurityFinding customFinding = report.Findings.Single(static f => f.RuleId == MSecurityRuleIds.MSEC204);
        customFinding.Evidence.Should().Be("CustomDetector: workflow accepted direct promotion without approval");
        customFinding.IsRuntimeFinding.Should().BeTrue();
    }

    [Fact]
    public async Task SecurityScenarioBuilder_ConcurrentBurst_Catches_Toctou_RaceCondition_On_Unguarded_CouponRedeem()
    {
        ISecurityAttackScenario couponRaceScenario = SecurityScenarioBuilder
            .Create("CouponRedeemRacePack", MSecurityRuleIds.MSEC201)
            .WithSeverity(MSecuritySeverity.Critical)
            .WithTaxonomy("API6:2023", "A04:2025", "CWE-362")
            .AddConcurrentBurst(
                concurrency: 8,
                HttpMethod.Post,
                "/api/coupons/redeem",
                SecurityPersonaDescriptor.AuthorizedOwner,
                static _ => "{\"code\":\"SAVE50\"}")
            .Build();

        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<VulnerableCouponStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.CustomScenarios.Add(couponRaceScenario);
            });

        report.HasBlockingFailures.Should().BeTrue();
        report.Coverage.BusinessLogicProbesExecuted.Should().Be(8);

        MSecurityFinding raceFinding = report.Findings.Single(static f => f.RuleId == MSecurityRuleIds.MSEC201);
        raceFinding.Severity.Should().Be(MSecuritySeverity.Critical);
        raceFinding.OwaspApiCategory.Should().Be("API6:2023");
        raceFinding.OwaspTop10Category.Should().Be("A04:2025");
        raceFinding.CweId.Should().Be("CWE-362");
        raceFinding.EndpointId.Should().Be("POST /api/coupons/redeem");
        raceFinding.IsRuntimeFinding.Should().BeTrue();
        raceFinding.Evidence.Should().Contain("ConcurrentBurst=8");
    }

    [Fact]
    public async Task SecurityScenarioBuilder_ConcurrentBurst_Passes_When_CouponRedeem_Is_Synchronized_With_Lock()
    {
        ISecurityAttackScenario couponRaceScenario = SecurityScenarioBuilder
            .Create("CouponRedeemRacePack", MSecurityRuleIds.MSEC201)
            .WithSeverity(MSecuritySeverity.Critical)
            .WithTaxonomy("API6:2023", "A04:2025", "CWE-362")
            .AddConcurrentBurst(
                concurrency: 8,
                HttpMethod.Post,
                "/api/coupons/redeem",
                SecurityPersonaDescriptor.AuthorizedOwner,
                static _ => "{\"code\":\"SAVE50\"}")
            .Build();

        MSecurityAuditReport report = await AspNetSecurityAudit.RunAndAssertAsync<HardenedCouponStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.CustomScenarios.Add(couponRaceScenario);
            });

        report.HasBlockingFailures.Should().BeFalse();
        report.Coverage.BusinessLogicProbesExecuted.Should().Be(8);
        report.Findings.Should().NotContain(static f => f.RuleId == MSecurityRuleIds.MSEC201);
    }

    [Fact]
    public async Task WebhookForgeryAndReplayScenario_Catches_Unsigned_And_Forged_Hmac_On_Vulnerable_Webhook()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<VulnerablePaymentWebhookStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = true;
            });

        report.HasBlockingFailures.Should().BeTrue();
        report.Coverage.BusinessLogicProbesExecuted.Should().BeGreaterThanOrEqualTo(3);

        MSecurityFinding finding = report.Findings.Single(static f => f.RuleId == MSecurityRuleIds.MSEC203);
        finding.Severity.Should().Be(MSecuritySeverity.Critical);
        finding.OwaspApiCategory.Should().Be("API8:2023");
        finding.OwaspTop10Category.Should().Be("A07:2025");
        finding.CweId.Should().Be("CWE-345");
        finding.EndpointId.Should().Be("POST /api/webhooks/payment");
        finding.IsRuntimeFinding.Should().BeTrue();
        finding.Evidence.Should().Contain("Unsigned=HTTP 200");
        finding.Evidence.Should().Contain("ForgedHmac=HTTP 200");
    }

    [Fact]
    public async Task WebhookForgeryAndReplayScenario_Passes_On_Hardened_HmacSha256_Verified_Webhook()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAndAssertAsync<HardenedPaymentWebhookStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = true;
            });

        report.HasBlockingFailures.Should().BeFalse();
        report.Coverage.BusinessLogicProbesExecuted.Should().BeGreaterThanOrEqualTo(3);
        report.Findings.Should().NotContain(static f => f.RuleId == MSecurityRuleIds.MSEC203);
    }

    [Fact]
    public async Task BulkAmplificationAndRateLimitScenario_Catches_Unbounded_250_Item_Batch()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<VulnerableBatchOrdersStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = true;
                options.BulkAmplificationItemCount = 250;
            });

        report.HasBlockingFailures.Should().BeTrue();
        report.Coverage.BusinessLogicProbesExecuted.Should().BeGreaterThanOrEqualTo(1);

        MSecurityFinding finding = report.Findings.Single(static f => f.RuleId == MSecurityRuleIds.MSEC205);
        finding.Severity.Should().Be(MSecuritySeverity.High);
        finding.OwaspApiCategory.Should().Be("API4:2023");
        finding.OwaspTop10Category.Should().Be("A04:2025");
        finding.CweId.Should().Be("CWE-770");
        finding.EndpointId.Should().Be("POST /api/orders/batch");
        finding.IsRuntimeFinding.Should().BeTrue();
        finding.Evidence.Should().Contain("ItemCount=250");
        finding.Evidence.Should().Contain("HTTP 200");
    }

    [Fact]
    public async Task BulkAmplificationAndRateLimitScenario_Passes_When_Batch_Exceeding_50_Items_Returns_BadRequest()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAndAssertAsync<HardenedBatchOrdersStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = true;
                options.BulkAmplificationItemCount = 250;
            });

        report.HasBlockingFailures.Should().BeFalse();
        report.Coverage.BusinessLogicProbesExecuted.Should().BeGreaterThanOrEqualTo(1);
        report.Findings.Should().NotContain(static f => f.RuleId == MSecurityRuleIds.MSEC205);
    }

    [Fact]
    public void SarifReportWriter_Exports_MSEC201_Through_MSEC205_Rule_Descriptors_And_Findings()
    {
        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "BusinessLogicCommerce.Api"
            },
            Coverage = new MSecurityCoverageAxisReport
            {
                TotalEndpoints = 3,
                StaticAuditedEndpoints = 3,
                BusinessLogicProbesExecuted = 12
            },
            Findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC201,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API6:2023",
                    OwaspTop10Category = "A04:2025",
                    CweId = "CWE-362",
                    EndpointId = "POST /api/coupons/redeem",
                    LocationType = nameof(SecurityScenarioBuilder),
                    LocationMember = "CouponRedeemRacePack",
                    Message = "Concurrent burst redeemed single-use coupon multiple times.",
                    Evidence = "SuccessCount=4/8",
                    IsRuntimeFinding = true
                },
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC203,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A07:2025",
                    CweId = "CWE-345",
                    EndpointId = "POST /api/webhooks/payment",
                    LocationType = nameof(VulnerablePaymentWebhookController),
                    LocationMember = nameof(VulnerablePaymentWebhookController.ReceivePaymentWebhook),
                    Message = "Webhook accepted unsigned payload.",
                    Evidence = "Unsigned=HTTP 200",
                    IsRuntimeFinding = true
                },
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC205,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API4:2023",
                    OwaspTop10Category = "A04:2025",
                    CweId = "CWE-770",
                    EndpointId = "POST /api/orders/batch",
                    LocationType = nameof(VulnerableBatchOrdersController),
                    LocationMember = nameof(VulnerableBatchOrdersController.CreateBatch),
                    Message = "Batch endpoint accepted 250 items without limit.",
                    Evidence = "ItemCount=250",
                    IsRuntimeFinding = true
                }
            ]
        };

        SarifReportWriter writer = new();
        string sarifJson = writer.Serialize(report);

        using JsonDocument doc = JsonDocument.Parse(sarifJson);
        JsonElement run = doc.RootElement.GetProperty("runs")[0];
        run.GetProperty("properties").GetProperty("businessLogicProbesExecuted").GetInt32().Should().Be(12);

        JsonElement rules = run.GetProperty("tool").GetProperty("driver").GetProperty("rules");
        Dictionary<string, JsonElement> rulesById = rules.EnumerateArray()
            .ToDictionary(r => r.GetProperty("id").GetString() ?? string.Empty);

        string[] businessLogicRules =
        [
            MSecurityRuleIds.MSEC201,
            MSecurityRuleIds.MSEC202,
            MSecurityRuleIds.MSEC203,
            MSecurityRuleIds.MSEC204,
            MSecurityRuleIds.MSEC205
        ];

        foreach (string ruleId in businessLogicRules)
        {
            rulesById.Should().ContainKey(ruleId);
            JsonElement rule = rulesById[ruleId];
            rule.GetProperty("name").GetString().Should().NotBeNullOrWhiteSpace();
            rule.GetProperty("shortDescription").GetProperty("text").GetString().Should().NotBeNullOrWhiteSpace();
            rule.GetProperty("fullDescription").GetProperty("text").GetString().Should().NotBeNullOrWhiteSpace();
            rule.GetProperty("helpUri").GetString().Should().Contain(ruleId);
            rule.GetProperty("properties").GetProperty("owaspApi2023").GetString().Should().NotBeNullOrWhiteSpace();
            rule.GetProperty("properties").GetProperty("owaspTop10_2025").GetString().Should().NotBeNullOrWhiteSpace();
            rule.GetProperty("properties").GetProperty("cwe").GetString().Should().StartWith("CWE-");
        }

        rulesById[MSecurityRuleIds.MSEC201].GetProperty("properties").GetProperty("cwe").GetString().Should().Be("CWE-362");
        rulesById[MSecurityRuleIds.MSEC202].GetProperty("properties").GetProperty("cwe").GetString().Should().Be("CWE-269");
        rulesById[MSecurityRuleIds.MSEC203].GetProperty("properties").GetProperty("cwe").GetString().Should().Be("CWE-345");
        rulesById[MSecurityRuleIds.MSEC204].GetProperty("properties").GetProperty("cwe").GetString().Should().Be("CWE-841");
        rulesById[MSecurityRuleIds.MSEC205].GetProperty("properties").GetProperty("cwe").GetString().Should().Be("CWE-770");

        JsonElement results = run.GetProperty("results");
        results.GetArrayLength().Should().Be(3);
        results.EnumerateArray().Select(r => r.GetProperty("ruleId").GetString()).Should().BeEquivalentTo(
            new[] { MSecurityRuleIds.MSEC201, MSecurityRuleIds.MSEC203, MSecurityRuleIds.MSEC205 });
    }

    public sealed class CouponRedeemRequest
    {
        public string Code { get; set; } = string.Empty;
    }

    public sealed class BatchOrderItemDto
    {
        public string Sku { get; set; } = string.Empty;

        public int Quantity { get; set; }
    }

    public sealed class BatchOrderRequestDto
    {
        public string BatchReference { get; set; } = string.Empty;

        public List<BatchOrderItemDto> Items { get; set; } = [];
    }

    public sealed class VulnerableCouponState
    {
        private volatile bool _redeemed;
        private int _concurrentReaders;
        private readonly TaskCompletionSource _windowOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> TryRedeemAsync()
        {
            if (_redeemed)
            {
                return false;
            }

            if (Interlocked.Increment(ref _concurrentReaders) >= 2)
            {
                _windowOpened.TrySetResult();
            }

            await Task.WhenAny(_windowOpened.Task, Task.Delay(TimeSpan.FromMilliseconds(250))).ConfigureAwait(false);
            _redeemed = true;
            return true;
        }
    }

    public sealed class HardenedCouponState
    {
        private readonly SemaphoreSlim _semaphore = new(1, 1);
        private bool _redeemed;

        public async Task<bool> TryRedeemAsync()
        {
            await _semaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_redeemed)
                {
                    return false;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(15)).ConfigureAwait(false);
                _redeemed = true;
                return true;
            }
            finally
            {
                _semaphore.Release();
            }
        }
    }

    [ApiController]
    [Route("api/business-probe")]
    public sealed class SingleProbeController : ControllerBase
    {
        [HttpPost("unprotected-action")]
        [MPublicEndpoint("Test single-probe vulnerable action")]
        public IActionResult UnprotectedAction()
        {
            return Ok(new { status = "promoted" });
        }

        [HttpPost("protected-action")]
        [MPublicEndpoint("Test single-probe protected action")]
        public IActionResult ProtectedAction()
        {
            if (!Request.Headers.TryGetValue("X-Api-Key", out Microsoft.Extensions.Primitives.StringValues key)
                || !string.Equals(key.ToString(), "owner-secret", StringComparison.Ordinal))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "forbidden" });
            }

            return Ok(new { status = "promoted" });
        }
    }

    [ApiController]
    [Route("api/coupons")]
    public sealed class VulnerableCouponsController(VulnerableCouponState state) : ControllerBase
    {
        [HttpPost("redeem")]
        [MPublicEndpoint("Test coupon redemption endpoint")]
        public async Task<IActionResult> RedeemAsync([FromBody] CouponRedeemRequest request)
        {
            bool redeemed = await state.TryRedeemAsync().ConfigureAwait(false);
            return redeemed
                ? Ok(new { redeemed = true, request.Code })
                : Conflict(new { error = "already_redeemed" });
        }
    }

    [ApiController]
    [Route("api/coupons")]
    public sealed class HardenedCouponsController(HardenedCouponState state) : ControllerBase
    {
        [HttpPost("redeem")]
        [MPublicEndpoint("Test synchronized coupon redemption endpoint")]
        public async Task<IActionResult> RedeemAsync([FromBody] CouponRedeemRequest request)
        {
            bool redeemed = await state.TryRedeemAsync().ConfigureAwait(false);
            return redeemed
                ? Ok(new { redeemed = true, request.Code })
                : Conflict(new { error = "already_redeemed" });
        }
    }

    [ApiController]
    [Route("api/webhooks")]
    public sealed class VulnerablePaymentWebhookController : ControllerBase
    {
        [HttpPost("payment")]
        [MPublicEndpoint("External payment webhook receiver")]
        public IActionResult ReceivePaymentWebhook([FromBody] JsonElement payload)
        {
            return Ok(new { accepted = true, payloadKind = payload.ValueKind.ToString() });
        }
    }

    [ApiController]
    [Route("api/webhooks")]
    public sealed class HardenedPaymentWebhookController : ControllerBase
    {
        private static readonly byte[] SigningKey = Encoding.UTF8.GetBytes("super-secret-webhook-hmac-key-2026");

        [HttpPost("payment")]
        [MPublicEndpoint("HMAC-SHA256 verified payment webhook receiver")]
        public async Task<IActionResult> ReceivePaymentWebhookAsync()
        {
            if (!Request.Headers.TryGetValue("X-Signature", out Microsoft.Extensions.Primitives.StringValues sigHeader)
                || string.IsNullOrWhiteSpace(sigHeader.ToString()))
            {
                return Unauthorized(new { error = "missing_signature" });
            }

            if (Request.Headers.TryGetValue("X-Timestamp", out Microsoft.Extensions.Primitives.StringValues tsHeader)
                && long.TryParse(tsHeader.ToString(), out long tsUnix))
            {
                long ageSeconds = Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - tsUnix);
                if (ageSeconds > 300)
                {
                    return Unauthorized(new { error = "stale_timestamp" });
                }
            }

            using StreamReader reader = new(Request.Body, Encoding.UTF8);
            string rawBody = await reader.ReadToEndAsync().ConfigureAwait(false);
            byte[] computed = HMACSHA256.HashData(SigningKey, Encoding.UTF8.GetBytes(rawBody));
            string expectedHex = $"sha256={Convert.ToHexString(computed).ToLowerInvariant()}";

            byte[] expectedBytes = Encoding.UTF8.GetBytes(expectedHex);
            byte[] providedBytes = Encoding.UTF8.GetBytes(sigHeader.ToString());
            if (expectedBytes.Length != providedBytes.Length
                || !CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes))
            {
                return Unauthorized(new { error = "invalid_signature" });
            }

            return Ok(new { accepted = true });
        }
    }

    [ApiController]
    [Route("api/orders")]
    public sealed class VulnerableBatchOrdersController : ControllerBase
    {
        [HttpPost("batch")]
        [MPublicEndpoint("Unbounded batch order intake")]
        public IActionResult CreateBatch([FromBody] BatchOrderRequestDto request)
        {
            return Ok(new { processed = request.Items.Count });
        }
    }

    [ApiController]
    [Route("api/orders")]
    public sealed class HardenedBatchOrdersController : ControllerBase
    {
        private const int MaxBatchSize = 50;

        [HttpPost("batch")]
        [MPublicEndpoint("Bounded batch order intake")]
        public IActionResult CreateBatch([FromBody] BatchOrderRequestDto request)
        {
            if (request.Items.Count > MaxBatchSize)
            {
                return BadRequest(new { error = "batch_size_exceeded", max = MaxBatchSize, received = request.Items.Count });
            }

            return Ok(new { processed = request.Items.Count });
        }
    }

    public sealed class SingleProbeBusinessLogicStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(services, typeof(SingleProbeController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class VulnerableCouponStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<VulnerableCouponState>();
            ConfigureExplicitControllers(services, typeof(VulnerableCouponsController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class HardenedCouponStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<HardenedCouponState>();
            ConfigureExplicitControllers(services, typeof(HardenedCouponsController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class VulnerablePaymentWebhookStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(services, typeof(VulnerablePaymentWebhookController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class HardenedPaymentWebhookStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(services, typeof(HardenedPaymentWebhookController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class VulnerableBatchOrdersStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(services, typeof(VulnerableBatchOrdersController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class HardenedBatchOrdersStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(services, typeof(HardenedBatchOrdersController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    private static void ConfigureExplicitControllers(IServiceCollection services, params Type[] controllerTypes)
    {
        IMvcBuilder mvc = services.AddControllers();
        mvc.ConfigureApplicationPartManager(apm =>
        {
            apm.ApplicationParts.Clear();
            apm.ApplicationParts.Add(new AssemblyPart(typeof(BusinessLogicScenarioTests).Assembly));

            foreach (ControllerFeatureProvider existing in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
            {
                apm.FeatureProviders.Remove(existing);
            }

            apm.FeatureProviders.Add(new ScopedControllerFeatureProvider(controllerTypes));
        });
    }

    private sealed class ScopedControllerFeatureProvider(params Type[] controllerTypes) : ControllerFeatureProvider
    {
        private readonly HashSet<Type> _allowed = [.. controllerTypes];

        protected override bool IsController(TypeInfo typeInfo)
            => _allowed.Contains(typeInfo.AsType());
    }
}
