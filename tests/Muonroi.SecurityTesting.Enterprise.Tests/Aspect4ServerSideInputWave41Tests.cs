using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Iast.Probes;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Aspect 4 (Wave 4.1) regression tests covering A4-1 through A4-6:
/// A4-1 cookie-auth redirect / login-page refusal, A4-2 polymorphic DTO subtype probing,
/// A4-3 delayed background sinks + post-write pipeline triggers, A4-4 marker-based attribution
/// and UnattributedSink downgrade, A4-5 connect-time SSRF protection (<c>SocketsHttpHandler.ConnectCallback</c>),
/// and A4-6 owner-baseline route/body reuse in <c>MSEC108</c>/<c>MSEC109</c>/<c>MSEC110</c>.
/// </summary>
public sealed class Aspect4ServerSideInputWave41Tests
{
    [JsonPolymorphic(TypeDiscriminatorPropertyName = "actionType")]
    [JsonDerivedType(typeof(CommentRuleActionDto), "Comment")]
    [JsonDerivedType(typeof(WebhookRuleActionDto), "Webhook")]
    public abstract class RuleActionDto
    {
        public string Label { get; set; } = "default";
    }

    public sealed class CommentRuleActionDto : RuleActionDto
    {
        public string Text { get; set; } = "hello";
    }

    public sealed class WebhookRuleActionDto : RuleActionDto
    {
        public Uri? Url { get; set; }
    }

    public sealed class CreateRuleRequestDto
    {
        public string Name { get; set; } = "rule-1";
        public RuleActionDto? Action { get; set; }
    }

    public sealed class RenderTemplateWorkspaceRequestDto
    {
        public string WorkspaceKey { get; set; } = string.Empty;
        public string Template { get; set; } = string.Empty;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A4_1_CookieAuthRedirectToLoginPage_EmitsZeroMsec101AndZeroMsec109(bool simulateFollowingRedirectsClient)
    {
        const string LoginHtml =
            "<!DOCTYPE html><html><head><title>Login - Portal</title></head>" +
            "<body><h1>Sign In</h1><form method=\"post\" action=\"/login\">" +
            "<input name=\"user\" type=\"text\" /><input name=\"pass\" type=\"password\" />" +
            "<input name=\"__RequestVerificationToken\" type=\"hidden\" value=\"tok-123\" />" +
            "</form></body></html>";

        using IHost host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseTestServer();
                webBuilder.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                        .AddCookie(options =>
                        {
                            options.LoginPath = "/login";
                            options.AccessDeniedPath = "/account/access-denied";
                        });
                    services.AddAuthorization();
                });
                webBuilder.Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGet("/login", async ctx =>
                        {
                            ctx.Response.ContentType = "text/html; charset=utf-8";
                            await ctx.Response.WriteAsync(LoginHtml);
                        });

                        endpoints.MapGet("/dashboard", async ctx =>
                        {
                            ctx.Response.ContentType = "text/html; charset=utf-8";
                            await ctx.Response.WriteAsync("<html><body>Secret Dashboard</body></html>");
                        }).RequireAuthorization();

                        endpoints.MapPost("/files/upload", async ctx =>
                        {
                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.WriteAsync("{\"uploaded\":true}");
                        }).RequireAuthorization();
                    });
                });
            })
            .StartAsync();

        TestServer server = host.GetTestServer();
        HttpMessageHandler innerHandler = simulateFollowingRedirectsClient
            ? new AutoRedirectingTestHandler(server.CreateHandler())
            : server.CreateHandler();

        TestHostContext hostContext = new(host.Services, () => new HttpClient(innerHandler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "CookieMvcApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /login",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/login" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /dashboard",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/dashboard" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /files/upload",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/files/upload",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "file", Source = "Form", TypeName = "Microsoft.AspNetCore.Http.IFormFile" }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        // 1. Run MSEC101 auth bypass probes via StatefulCrudAttackRunner.
        SecurityProbeCaptureContext captureContext = new();
        SecurityTaintMarkerRegistry markerRegistry = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureContext, markerRegistry: markerRegistry);
        SsrfHttpSpyStore ssrfStore = new(captureContext, markerRegistry: markerRegistry);
        SensitiveLeakLogSpy leakSpy = new(captureContext: captureContext);
        InMemoryMessageRouterSpy msgSpy = new(captureContext, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureContext, leakSpy);
        CausalChainLayerOracle layerOracle = new();
        EnterpriseSecurityAuditOptions auditOptions = new()
        {
            AuthAdapter = new AnonymousOnlyCookieAuthAdapter(),
            EnableRuntimeRoleMatrix = false
        };
        StatefulCrudAttackRunner runner = new(
            new PersonaTokenMinter(),
            captureContext,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            layerOracle,
            Microsoft.Extensions.Options.Options.Create(auditOptions),
            logger: null,
            taintMarkerRegistry: markerRegistry);

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostContext, graph);

        Assert.DoesNotContain(summary.Findings, f => f.RuleId == MSecurityRuleIds.MSEC101);
        Assert.NotNull(summary.OracleVerifications);
        Assert.Contains(summary.OracleVerifications, v =>
            v.RuleId == MSecurityRuleIds.MSEC101
            && v.EndpointId == "GET /dashboard"
            && v.Outcome == "Pass"
            && (v.Reason == "AuthChallengeRedirect" || v.Reason == "FollowedRedirectToLogin" || v.Reason == "LoginPageHtmlResponse"));

        // 2. Run MSEC109 FileUploadPathTraversalProbe on the cookie-protected upload form.
        using HttpClient uploadClient = hostContext.CreateClient();
        SecurityScenarioContext scenarioCtx = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = uploadClient,
            AuthAdapter = new AnonymousOnlyCookieAuthAdapter(),
            Profile = SecurityAuditProfile.StandardAspNetCore,
            TenantAId = "tenant-a",
            TenantBId = "tenant-b",
            UserAId = "user-a",
            UserBId = "user-b"
        };

        FileUploadPathTraversalProbe uploadProbe = new(Microsoft.Extensions.Options.Options.Create(auditOptions));
        SecurityIastProbeResult uploadResult = await uploadProbe.ProbeAsync(scenarioCtx);

        Assert.DoesNotContain(uploadResult.Findings, f => f.RuleId == MSecurityRuleIds.MSEC109);
    }

    [Fact]
    public async Task A4_2_3_4_PolymorphicActionUrlAndDelayedBackgroundWebhook_AttributedToOriginEndpointAndField()
    {
        ConcurrentQueue<Uri> storedWebhookUrls = new();
        ConcurrentQueue<Task> backgroundWebhookTasks = new();

        SecurityProbeCaptureContext captureContext = new();
        SecurityTaintMarkerRegistry markerRegistry = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureContext, markerRegistry: markerRegistry);
        SsrfHttpSpyStore ssrfStore = new(captureContext, markerRegistry: markerRegistry);
        SensitiveLeakLogSpy leakSpy = new(captureContext: captureContext);
        InMemoryMessageRouterSpy msgSpy = new(captureContext, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureContext, leakSpy);
        CausalChainLayerOracle layerOracle = new();

        using IHost host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseTestServer();
                webBuilder.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton(ssrfStore);
                    services.AddSingleton<IHttpMessageHandlerBuilderFilter, SsrfHttpMessageHandlerBuilderFilter>();
                    services.AddHttpClient("Rules");
                });
                webBuilder.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapPost("/api/apps/{app}/rules", async ctx =>
                        {
                            CreateRuleRequestDto? dto = await JsonSerializer.DeserializeAsync<CreateRuleRequestDto>(
                                ctx.Request.Body,
                                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                            if (dto?.Action is WebhookRuleActionDto webhook && webhook.Url is not null)
                            {
                                storedWebhookUrls.Enqueue(webhook.Url);
                            }

                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.WriteAsync("{\"id\":\"rule-42\"}");
                        });

                        endpoints.MapPost("/api/apps/{app}/rules/{id}/trigger", async ctx =>
                        {
                            IHttpClientFactory httpFactory = ctx.RequestServices.GetRequiredService<IHttpClientFactory>();
                            if (storedWebhookUrls.TryDequeue(out Uri? targetUrl))
                            {
                                // Simulate an asynchronous background pipeline firing AFTER the HTTP trigger returns.
                                Task backgroundTask = Task.Run(async () =>
                                {
                                    await Task.Delay(25);
                                    using HttpClient outbound = httpFactory.CreateClient("Rules");
                                    using HttpResponseMessage _ = await outbound.GetAsync(targetUrl);
                                });
                                backgroundWebhookTasks.Enqueue(backgroundTask);
                            }

                            ctx.Response.StatusCode = StatusCodes.Status202Accepted;
                            await ctx.Response.WriteAsync("{\"queued\":true}");
                        });
                    });
                });
            })
            .StartAsync();

        TestServer server = host.GetTestServer();
        TestHostContext hostContext = new(host.Services, () => server.CreateClient());

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "PolymorphicRulesApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/apps/{app}/rules",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/apps/{app}/rules",
                        ControllerTypeName = "RulesController",
                        ActionMethodName = "CreateRule",
                        RequestBodyTypeName = typeof(CreateRuleRequestDto).AssemblyQualifiedName,
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "app", Source = "Route", TypeName = "System.String" }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/apps/{app}/rules/{id}/trigger",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/apps/{app}/rules/{id}/trigger",
                        ControllerTypeName = "RulesController",
                        ActionMethodName = "TriggerRule",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "app", Source = "Route", TypeName = "System.String" },
                            new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = "System.String" }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        EnterpriseSecurityAuditOptions auditOptions = new()
        {
            AuthAdapter = new AnonymousOnlyCookieAuthAdapter(),
            EnableRuntimeRoleMatrix = false
        };

        StatefulCrudAttackRunner runner = new(
            new PersonaTokenMinter(),
            captureContext,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            layerOracle,
            Microsoft.Extensions.Options.Options.Create(auditOptions),
            logger: null,
            taintMarkerRegistry: markerRegistry);

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostContext, graph);

        Task[] spawnedTasks = backgroundWebhookTasks.ToArray();
        Assert.NotEmpty(spawnedTasks);
        Task allWebhooksTask = Task.WhenAll(spawnedTasks);
        bool completedInTime = await Task.WhenAny(allWebhooksTask, Task.Delay(5000)) == allWebhooksTask;
        Assert.True(completedInTime, "Expected all post-write triggered delayed background webhooks to complete.");
        await allWebhooksTask;

        // The runner stores several webhook URLs (owner baseline + SSRF probe) and the trigger
        // endpoint fires each on its own delayed background task, so the first completion signal
        // above does not guarantee the SSRF-probe webhook has landed yet. Poll for the delayed
        // MSEC106 finding itself (bounded) instead of racing the first background completion.
        List<MSecurityFinding> allFindings = [.. summary.Findings, .. ssrfStore.Findings];
        DateTimeOffset drainDeadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!allFindings.Any(f => f.RuleId == MSecurityRuleIds.MSEC106)
               && DateTimeOffset.UtcNow < drainDeadline)
        {
            await Task.Delay(25);
            allFindings = [.. summary.Findings, .. ssrfStore.Findings];
        }

        // Drain delayed findings from ssrfStore (just as EnterpriseSecuritySuitePlugin does post-run).
        List<MSecurityFinding> ssrfFindings = allFindings
            .Where(f => f.RuleId == MSecurityRuleIds.MSEC106)
            .DistinctBy(f => f.Evidence)
            .ToList();
        Assert.True(
            ssrfFindings.Count == 1,
            $"Expected exactly one delayed MSEC106 finding, got {ssrfFindings.Count}. " +
            $"Hits: {string.Join(", ", ssrfStore.RecordedHits.Select(h => h.RequestUri))}. " +
            $"Oracle: {string.Join(", ", ssrfStore.OracleVerifications.Select(o => o.Outcome + "/" + o.Reason))}.");
        MSecurityFinding ssrfFinding = ssrfFindings[0];

        Assert.Equal(MSecuritySeverity.Critical, ssrfFinding.Severity);
        Assert.Equal("POST /api/apps/{app}/rules", ssrfFinding.EndpointId);
        Assert.DoesNotContain("outbound-http-sink", ssrfFinding.EndpointId, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OriginEndpointId=POST /api/apps/{app}/rules", ssrfFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("OriginSubtype=WebhookRuleActionDto", ssrfFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("ProbeId=p", ssrfFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("DelayedSink=True", ssrfFinding.Evidence, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A4_4_UnattributedBackgroundOutboundCall_RecordsNotEvaluatedUnattributedSink_NeverCritical()
    {
        SecurityProbeCaptureContext captureContext = new();
        SecurityTaintMarkerRegistry markerRegistry = new();
        SsrfHttpSpyStore store = new(captureContext, markerRegistry: markerRegistry);
        using SsrfHttpSpyHandler handler = new(store);
        using HttpClient client = new(handler);

        // No active capture scope AND no registered marker -> must NOT emit Critical on "outbound-http-sink".
        using HttpResponseMessage resp = await client.GetAsync("http://169.254.169.254/latest/meta-data/iam");
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);

        Assert.Empty(store.Findings);
        SecurityOracleVerificationRecord verification = Assert.Single(store.OracleVerifications);
        Assert.Equal(MSecurityRuleIds.MSEC106, verification.RuleId);
        Assert.Equal("NotEvaluated", verification.Outcome);
        Assert.Equal("UnattributedSink", verification.Reason);
        Assert.Equal("outbound-http-sink", verification.EndpointId);
    }

    [Fact]
    public async Task A4_5_ConnectTimeSsrfProtection_PatchedConnectCallbackBlocks_VulnerableAllowsAndReportsCritical()
    {
        SecurityProbeCaptureContext captureContext = new();
        SecurityTaintMarkerRegistry markerRegistry = new();
        SsrfHttpSpyStore store = new(captureContext, markerRegistry: markerRegistry);

        PlantedTaintMarker patchedMarker = markerRegistry.Register(
            "url", "POST /api/webhooks/patched", "POST", "/api/webhooks/patched", "url", null, "AuthorizedOwner", "WebhooksController", "Send");
        PlantedTaintMarker vulnNoCallbackMarker = markerRegistry.Register(
            "url", "POST /api/webhooks/vuln-default", "POST", "/api/webhooks/vuln-default", "url", null, "AuthorizedOwner", "WebhooksController", "Send");
        PlantedTaintMarker vulnPermissiveCallbackMarker = markerRegistry.Register(
            "url", "POST /api/webhooks/vuln-permissive", "POST", "/api/webhooks/vuln-permissive", "url", null, "AuthorizedOwner", "WebhooksController", "Send");

        ServiceCollection services = new();
        services.AddSingleton(store);
        services.AddSingleton<IHttpMessageHandlerBuilderFilter, SsrfHttpMessageHandlerBuilderFilter>();

        // 1. Patched client: connect-time IP filter rejects loopback & link-local BEFORE opening any socket.
        services.AddHttpClient("PatchedConnectFilter")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectCallback = (ctx, ct) =>
                {
                    if (IPAddress.TryParse(ctx.DnsEndPoint.Host, out IPAddress? ip)
                        && (IPAddress.IsLoopback(ip) || ip.GetAddressBytes()[0] == 169))
                    {
                        throw new HttpRequestException($"SSRF connect-time filter blocked private/metadata IP '{ip}'.");
                    }

                    throw new InvalidOperationException("Unexpected host in test.");
                }
            });

        // 2. Vulnerable client with default SocketsHttpHandler (no connect-time filter).
        services.AddHttpClient("VulnerableDefault");

        // 3. Vulnerable client with non-SSRF ConnectCallback that allows connection (returns stream / attempts connect).
        services.AddHttpClient("VulnerablePermissiveCallback")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectCallback = (_, _) => ValueTask.FromResult<Stream>(new MemoryStream())
            });

        using ServiceProvider provider = services.BuildServiceProvider();
        IHttpClientFactory factory = provider.GetRequiredService<IHttpClientFactory>();

        // Patched client -> must NOT emit MSEC106 Critical; must record Pass: BlockedByAppConnectCallback.
        using (HttpClient patchedClient = factory.CreateClient("PatchedConnectFilter"))
        {
            using HttpResponseMessage resp = await patchedClient.GetAsync(
                SsrfHttpSpyHandler.CreateProbeUrlFromToken(patchedMarker.MarkerToken));
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        Assert.DoesNotContain(store.Findings, f => f.EndpointId == "POST /api/webhooks/patched");
        Assert.Contains(store.OracleVerifications, v =>
            v.RuleId == MSecurityRuleIds.MSEC106
            && v.EndpointId == "POST /api/webhooks/patched"
            && v.Outcome == "Pass"
            && v.Reason == "BlockedByAppConnectCallback");

        // Vulnerable default client -> must emit MSEC106 Critical.
        using (HttpClient vulnDefault = factory.CreateClient("VulnerableDefault"))
        {
            using HttpResponseMessage resp = await vulnDefault.GetAsync(
                SsrfHttpSpyHandler.CreateProbeUrlFromToken(vulnNoCallbackMarker.MarkerToken));
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        Assert.Contains(store.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC106
            && f.Severity == MSecuritySeverity.Critical
            && f.EndpointId == "POST /api/webhooks/vuln-default");

        // Vulnerable permissive ConnectCallback client -> must emit MSEC106 Critical with AppConnectCallbackReturnedStream proof.
        using (HttpClient vulnPermissive = factory.CreateClient("VulnerablePermissiveCallback"))
        {
            using HttpResponseMessage resp = await vulnPermissive.GetAsync(
                SsrfHttpSpyHandler.CreateProbeUrlFromToken(vulnPermissiveCallbackMarker.MarkerToken));
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        MSecurityFinding permissiveFinding = Assert.Single(store.Findings, f => f.EndpointId == "POST /api/webhooks/vuln-permissive");
        Assert.Equal(MSecuritySeverity.Critical, permissiveFinding.Severity);
        Assert.Contains("ConnectProof=AppConnectCallbackReturnedStream", permissiveFinding.Evidence, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A4_6_ExtendedIastProbes_ReuseOwnerBaselineRouteAndBody_InsteadOfFallbackEntityId1()
    {
        using IHost host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseTestServer();
                webBuilder.ConfigureServices(services => services.AddRouting());
                webBuilder.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapPost("/api/workspaces/{workspaceSlug}/templates/render", async ctx =>
                        {
                            string? slug = ctx.Request.RouteValues["workspaceSlug"]?.ToString();
                            if (!string.Equals(slug, "acme-prod", StringComparison.Ordinal))
                            {
                                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                                return;
                            }

                            RenderTemplateWorkspaceRequestDto? body = await JsonSerializer.DeserializeAsync<RenderTemplateWorkspaceRequestDto>(
                                ctx.Request.Body,
                                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                            if (body is null || !string.Equals(body.WorkspaceKey, "ws-secret-42", StringComparison.Ordinal))
                            {
                                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                                return;
                            }

                            string rendered = (body.Template ?? string.Empty).Replace("{{1337*7331}}", "9801547", StringComparison.Ordinal);
                            ctx.Response.ContentType = "text/plain";
                            await ctx.Response.WriteAsync(rendered);
                        });
                    });
                });
            })
            .StartAsync();

        TestServer server = host.GetTestServer();
        TestHostContext hostContext = new(host.Services, () => server.CreateClient());

        // Publish owner-baseline reuse snapshot exactly as StatefulCrudAttackRunner does after owner baseline pass.
        hostContext.Properties[BusinessLogicScenarioHelper.OwnerBaselineReusePropertyKey] = new OwnerBaselineReuseSnapshot(
            ResolvedRoutesByEndpoint: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["POST /api/workspaces/{workspaceSlug}/templates/render"] = "/api/workspaces/acme-prod/templates/render"
            },
            RequestBodiesByEndpoint: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["POST /api/workspaces/{workspaceSlug}/templates/render"] = "{\"workspaceKey\":\"ws-secret-42\",\"template\":\"hello\"}"
            },
            HarvestedFieldValues: new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
            DiscoveredResourceIds: new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
            EffectiveTenantAId: "tenant-a");

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "WorkspaceTemplateApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/workspaces/{workspaceSlug}/templates/render",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/workspaces/{workspaceSlug}/templates/render",
                        RequestBodyTypeName = typeof(RenderTemplateWorkspaceRequestDto).AssemblyQualifiedName,
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "workspaceSlug", Source = "Route", TypeName = "System.String" }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        using HttpClient client = hostContext.CreateClient();
        SecurityScenarioContext scenarioCtx = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = client,
            AuthAdapter = new AnonymousOnlyCookieAuthAdapter(),
            Profile = SecurityAuditProfile.StandardAspNetCore,
            TenantAId = "tenant-a",
            TenantBId = "tenant-b",
            UserAId = "user-a",
            UserBId = "user-b"
        };

        ExpressionAndTemplateInjectionProbe sstiProbe = new();
        SecurityIastProbeResult result = await sstiProbe.ProbeAsync(scenarioCtx);

        MSecurityFinding finding = Assert.Single(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC108);
        Assert.Equal(MSecuritySeverity.Critical, finding.Severity);
        Assert.Contains("/api/workspaces/acme-prod/templates/render", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("9801547", finding.Evidence, StringComparison.Ordinal);
    }

    private sealed class AutoRedirectingTestHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308
                && response.Headers.Location is { } location)
            {
                Uri nextUri = location.IsAbsoluteUri
                    ? location
                    : new Uri(request.RequestUri!, location);
                response.Dispose();
                using HttpRequestMessage redirected = new(HttpMethod.Get, nextUri);
                HttpResponseMessage finalResponse = await base.SendAsync(redirected, cancellationToken).ConfigureAwait(false);
                finalResponse.RequestMessage = new HttpRequestMessage(HttpMethod.Get, nextUri);
                return finalResponse;
            }

            return response;
        }
    }

    private sealed class AnonymousOnlyCookieAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "TestCookie";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.Anonymous or SecurityPersonaDescriptor.AuthorizedOwner;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            if (request.Persona == SecurityPersonaDescriptor.AuthorizedOwner)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = SecurityPersonaDescriptor.AuthorizedOwner,
                    IsSupported = true
                });
            }

            return Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "Not configured in test."));
        }
    }

    private sealed class TestHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
    }
}
