using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Wave 33 (W1 from gap-analysis-wave32-2c8be531-vs-source.md) verification tests:
/// When a DbContext throws during caller-identity / caller-role lookup (e.g. SQLite Error 5 / broken model),
/// CombinatorialFlowMatrixRunner logs the error and completes cleanly with a reasoned NotEvaluated ledger row
/// instead of aborting ExecuteAsync.
/// </summary>
[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave33W1CallerLookupResilienceTests
{
    private static string MintUnsignedJwt(params (string Type, string Value)[] claims)
    {
        JwtPayload payload = new(claims.Select(static c => new Claim(c.Type, c.Value)));
        JwtSecurityToken token = new(new JwtHeader(), payload);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    [Fact]
    public async Task W1_DbThrowsDuringCallerLookup_ScanCompletesCleanlyLogsErrorAndRecordsNotEvaluated()
    {
        List<string> loggedWarnings = [];
        CapturingLogger logger = new(loggedWarnings);

        ServiceCollection services = new();
        services.AddScoped<ThrowingCallerLookupDbContext>();
        await using ServiceProvider sp = services.BuildServiceProvider();

        string ownerJwt = MintUnsignedJwt(("sub", "owner-guid-1"), ("tenant_id", "tenant-a"));
        string lowPrivJwt = MintUnsignedJwt(("sub", "lowpriv-guid-2"), ("tenant_id", "tenant-a"));

        int orderCounter = 0;
        ConcurrentDictionary<string, string> orderStates = new(StringComparer.OrdinalIgnoreCase);

        StubHostContext host = new(sp, () => new HttpClient(new DelegateHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            string? auth = req.Headers.Authorization?.Parameter;
            bool isLowPriv = string.Equals(auth, lowPrivJwt, StringComparison.Ordinal);

            if (req.Method == HttpMethod.Post && path.Equals("/api/v1/orders", StringComparison.OrdinalIgnoreCase))
            {
                string id = $"ord-{Interlocked.Increment(ref orderCounter)}";
                orderStates[id] = "Draft";
                return Task.FromResult(JsonResponse(HttpStatusCode.Created, $"{{\"id\":\"{id}\",\"status\":\"Draft\",\"title\":\"Order\"}}"));
            }

            if (req.Method == HttpMethod.Post && path.EndsWith("/approve", StringComparison.OrdinalIgnoreCase))
            {
                string id = ExtractSegmentBeforeTail(path);
                orderStates[id] = "Approved";
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $"{{\"id\":\"{id}\",\"status\":\"Approved\"}}"));
            }

            if (req.Method == HttpMethod.Put && path.StartsWith("/api/v1/orders/", StringComparison.OrdinalIgnoreCase))
            {
                string id = path["/api/v1/orders/".Length..];
                if (orderStates.TryGetValue(id, out string? st) && st == "Approved")
                {
                    return Task.FromResult(JsonResponse(HttpStatusCode.Conflict, "{\"error\":\"Already approved\"}"));
                }

                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $"{{\"id\":\"{id}\",\"status\":\"Draft\",\"title\":\"Updated\"}}"));
            }

            if (req.Method == HttpMethod.Get && path.Equals("/api/v1/admin/reports", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(isLowPriv
                    ? JsonResponse(HttpStatusCode.Forbidden, "{\"error\":\"Forbidden\"}")
                    : JsonResponse(HttpStatusCode.OK, "{\"items\":[{\"id\":\"r-1\"}]}"));
            }

            if (req.Method == HttpMethod.Post && path.Equals("/api/v1/roles/assign-feature", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.Forbidden, "{\"error\":\"Forbidden\"}"));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.OK, "{\"items\":[]}"));
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "W1ThrowingDbApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/orders" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders/{id}/approve",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/orders/{id}/approve" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/orders/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/orders/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/admin/reports",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/admin/reports" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/roles/assign-feature",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/roles/assign-feature" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        JwtPersonaAdapter authAdapter = new(ownerJwt, lowPrivJwt);
        CombinatorialFlowMatrixRunner runner = new(
            new MuonroiSecurityTestOptions
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                SimulationSeed = 3301,
                MaxSimulationRequests = 120
            },
            logger);

        SecurityScenarioContext simContext = new()
        {
            HostContext = host,
            Graph = graph,
            Client = host.CreateClient(),
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise
        };

        // Must complete without throwing even though ThrowingCallerLookupDbContext throws on every Model/Database lookup.
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(simContext);

        result.Should().NotBeNull();
        result.ProbesExecuted.Should().BeGreaterThan(0);

        // Must have logged the DB lookup failure instead of swallowing it silently.
        loggedWarnings.Should().Contain(
            m => m.Contains("Simulated SQLite Error 5", StringComparison.Ordinal),
            "DB lookup failure during caller resolution must be logged with context");

        // C7 must record a reasoned NotEvaluated ledger row reflecting the caller role DB lookup failure.
        result.OracleVerifications.Should().Contain(
            v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, "CallerRoleDbLookupFailed", StringComparison.OrdinalIgnoreCase)
                 && (v.Details ?? string.Empty).Contains("CallerLookupDbError=", StringComparison.Ordinal),
            "C7 must emit NotEvaluated with CallerRoleDbLookupFailed when DB throws during caller lookup");
    }

    private static string ExtractSegmentBeforeTail(string path)
    {
        string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? parts[^2] : "unknown";
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class ThrowingCallerLookupDbContext : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder.UseSqlite("Data Source=:memory:");
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            throw new InvalidOperationException("Simulated SQLite Error 5: 'database is locked' during caller identity lookup");
        }
    }

    private sealed class CapturingLogger(List<string> messages) : ILogger<CombinatorialFlowMatrixRunner>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                lock (messages)
                {
                    messages.Add(formatter(state, exception));
                }
            }
        }
    }

    private sealed class JwtPersonaAdapter(string ownerJwt, string lowPrivJwt) : ISecurityAuthAdapter
    {
        public string SchemeName => "BearerJwtW1";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole
                or SecurityPersonaDescriptor.Anonymous;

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
                    Persona = request.Persona,
                    IsSupported = true,
                    ClaimTenantId = "tenant-a",
                    TenantHeaderValue = "tenant-a",
                    SubjectUserId = "owner-guid-1",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = $"Bearer {ownerJwt}",
                        ["X-Tenant-Id"] = "tenant-a"
                    }
                });
            }

            if (request.Persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    ClaimTenantId = "tenant-a",
                    TenantHeaderValue = "tenant-a",
                    SubjectUserId = "lowpriv-guid-2",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = $"Bearer {lowPrivJwt}",
                        ["X-Tenant-Id"] = "tenant-a"
                    }
                });
            }

            return Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "Unsupported"));
        }
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services => services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
