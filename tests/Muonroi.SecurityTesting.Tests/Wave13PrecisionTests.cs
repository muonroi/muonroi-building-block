using System.ComponentModel.DataAnnotations;
using FluentValidation;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Probes;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.SecurityTesting.Tests;

public sealed class Wave13PrecisionTests
{
    // =========================================================================
    // W1: Single-Tenant vs Multi-Tenant Container Override + Resilient EF Model Scan
    // =========================================================================

    [Fact]
    public void W1_BuildContainerConnectionStringOverrides_SingleTenantWithMultipleConfigKeys_UnifiesToContainerConnectionString()
    {
        // Single-tenant app with TWO different non-tenant DB names (e.g. Persistence + ConfigurationStore)
        // must NOT trigger Tier-3 multi-tenant distinct DB preservation.
        IConfigurationRoot singleTenantConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Persistence:ConnectionString"] = "Server=dev-sql;Database=CatalogDb;Trusted_Connection=True;",
                ["ConfigurationStore:ConnectionString"] = "Server=dev-sql;Database=Catalog_ConfigDb;Trusted_Connection=True;",
                ["ConnectionStrings:DefaultConnection"] = "Server=dev-sql;Database=CatalogDb;Trusted_Connection=True;"
            })
            .Build();

        const string containerConn = "Server=127.0.0.1,14339;User Id=sa;Password=StrongPass123!;TrustServerCertificate=True;Database=master;";
        Dictionary<string, string?> overrides = MuonroiSecurityWebAppFactory<W1TenantGatedStartup>
            .BuildContainerConnectionStringOverridesWithDatabases(
                singleTenantConfig,
                containerConn,
                "SqlServer",
                out List<(string DatabaseName, string ConnectionString)> distinctDatabases);

        Assert.Empty(distinctDatabases);
        Assert.Equal(containerConn, overrides["Persistence:ConnectionString"]);
        Assert.Equal(containerConn, overrides["ConfigurationStore:ConnectionString"]);
        Assert.Equal(containerConn, overrides["ConnectionStrings:DefaultConnection"]);

        // Contrast: Tier-3 DB-per-tenant with >=2 distinct tenant DBs under MultiTenancy:/Tenants: keys
        // MUST preserve distinct per-tenant databases.
        IConfigurationRoot multiTenantConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:ConnectionString"] = "Server=dev-sql;Database=Service_Alpha;",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:ConnectionString"] = "Server=dev-sql;Database=Service_Beta;"
            })
            .Build();

        Dictionary<string, string?> mtOverrides = MuonroiSecurityWebAppFactory<W1TenantGatedStartup>
            .BuildContainerConnectionStringOverridesWithDatabases(
                multiTenantConfig,
                containerConn,
                "SqlServer",
                out List<(string DatabaseName, string ConnectionString)> distinctMtDbs);

        Assert.Equal(2, distinctMtDbs.Count);
        Assert.Contains("Service_Alpha", mtOverrides["MultiTenancy:Stores:ConfigurationStore:Tenants:0:ConnectionString"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Service_Beta", mtOverrides["MultiTenancy:Stores:ConfigurationStore:Tenants:1:ConnectionString"], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void W1_ApiAnatomyScanner_ExtractsEfCoreColumnConstraints_WhenDbContextThrowsOnTenantlessDiResolution()
    {
        // Use UseApplicationDefault so the factory preserves the app's tenant-gated DbContext factory
        // that throws "SQL Server write connection string is missing for tenant 'Unknown'" outside a tenant scope.
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        using MuonroiSecurityWebAppFactory<W1TenantGatedStartup> factory = new(options);
        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, options);

        MApiSecurityEndpointNode? endpoint = graph.Endpoints.FirstOrDefault(e =>
            string.Equals(e.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase)
            && e.Transport.RouteTemplate.Contains("w1-catalog-items", StringComparison.OrdinalIgnoreCase));

        Assert.NotNull(endpoint);
        Assert.Equal(typeof(W1CatalogItem).FullName, endpoint.ValidationAndStorage.MappedEntityTypeName);
        Assert.NotEmpty(endpoint.ValidationAndStorage.DbColumnConstraints);

        MDbColumnConstraintDescriptor? nameCol = endpoint.ValidationAndStorage.DbColumnConstraints
            .FirstOrDefault(c => string.Equals(c.PropertyName, "Name", StringComparison.OrdinalIgnoreCase));
        MDbColumnConstraintDescriptor? scopeCol = endpoint.ValidationAndStorage.DbColumnConstraints
            .FirstOrDefault(c => string.Equals(c.PropertyName, "Scope", StringComparison.OrdinalIgnoreCase));

        Assert.NotNull(nameCol);
        Assert.Equal(100, nameCol.MaxLength);
        Assert.NotNull(scopeCol);
        Assert.Equal(10, scopeCol.MaxLength);

        // StaticPolicyAuditor must detect MSEC003 drift (DTO Name 200 vs DB 100, DTO Scope 50 vs DB 10)
        StaticPolicyAuditor auditor = new();
        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph, options);
        Assert.Contains(findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC003
            && f.EndpointId == endpoint.EndpointId
            && f.Message.Contains("Name", StringComparison.OrdinalIgnoreCase)
            && f.Message.Contains("100", StringComparison.Ordinal));
    }

    [Fact]
    public void W1_ApiAnatomyScanner_BootstrapsTenantScope_BeforeFallback_ForMultiTenantDbContext()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        using MuonroiSecurityWebAppFactory<W1BootstrappableMultiTenantStartup> factory = new(options);
        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, options);

        MApiSecurityEndpointNode? endpoint = graph.Endpoints.FirstOrDefault(e =>
            e.Transport.RouteTemplate.Contains("w1-mt-records", StringComparison.OrdinalIgnoreCase));

        Assert.NotNull(endpoint);
        Assert.NotEmpty(endpoint.ValidationAndStorage.DbColumnConstraints);
        MDbColumnConstraintDescriptor? titleCol = endpoint.ValidationAndStorage.DbColumnConstraints
            .FirstOrDefault(c => string.Equals(c.PropertyName, "Title", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(titleCol);
        Assert.Equal(80, titleCol.MaxLength);
        Assert.True(W1BootstrappableMultiTenantStartup.ResolvedWithBootstrappedTenant);
    }

    // =========================================================================
    // W4 & W5: HostConfigurationOverrides (UseSetting) + TestServer.PreserveExecutionContext
    // =========================================================================

    [Fact]
    public async Task W4_And_W5_HostConfigurationOverrides_VisibleBeforeStartup_And_PreserveExecutionContext_FlowsAsyncLocal()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            HostConfigurationOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["EventBus:Enabled"] = "false",
                ["Wave13:StartupFlag"] = "override-applied"
            }
        };

        using MuonroiSecurityWebAppFactory<W4W5ConfigAndAsyncLocalStartup> factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();

        // W4: Startup ConfigureServices saw EventBus:Enabled=false and did NOT register W4EventBusMarker
        Assert.Null(factory.Services.GetService<W4EventBusMarker>());
        IConfiguration cfg = factory.Services.GetRequiredService<IConfiguration>();
        Assert.Equal("false", cfg["EventBus:Enabled"]);
        Assert.Equal("override-applied", cfg["Wave13:StartupFlag"]);
        Assert.Equal("override-applied", W4W5ConfigAndAsyncLocalStartup.CapturedStartupFlagDuringConfigureServices);

        // W5: TestServer.PreserveExecutionContext is true and AsyncLocal flows into in-process handler
        Assert.True(factory.Server.PreserveExecutionContext);

        W4W5ConfigAndAsyncLocalStartup.AmbientProbeTag.Value = "wave13-trace-flow-42";
        try
        {
            string observed = await client.GetStringAsync("/w5/async-local");
            Assert.Equal("wave13-trace-flow-42", observed);
        }
        finally
        {
            W4W5ConfigAndAsyncLocalStartup.AmbientProbeTag.Value = null;
        }
    }

    // =========================================================================
    // W7: Runtime MSEC111 on Role-Gated & Required-Property Record-With Endpoints
    // =========================================================================

    [Fact]
    public async Task W7_DeserializationAndNestingProbe_SuppliesRequiredRoles_AndConfirmsRuntimeMsec111_IncludingRequiredPropertyDtos()
    {
        List<string> observedRequestedRoles = [];

        DelegateAuthAdapter devHeaderAuth = new("DevHeader", (req, _) =>
        {
            if (req.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            List<string> roles = ["user"];
            foreach (string role in req.RequiredRoles)
            {
                observedRequestedRoles.Add(role);
                if (!roles.Contains(role, StringComparer.OrdinalIgnoreCase))
                {
                    roles.Add(role);
                }
            }

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = req.Persona,
                IsSupported = true,
                TenantHeaderName = "X-Site-Code",
                TenantHeaderValue = "ALPHA",
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Dev-User-Id"] = req.UserId,
                    ["X-Dev-Tenant-Id"] = req.TenantId,
                    ["X-Dev-Roles"] = string.Join(",", roles)
                }
            });
        });

        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            AuthAdapter = devHeaderAuth,
            EnableDeepRuntimeSimulation = true
        };

        using MuonroiSecurityWebAppFactory<W7RecordWithStartup> factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, options);

        SecurityScenarioContext scenarioContext = new()
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = devHeaderAuth,
            Profile = options.Profile
        };

        DeserializationAndNestingProbe probe = new();
        SecurityIastProbeResult result = await probe.ProbeAsync(scenarioContext);

        // 1. Role-gated endpoint [Authorize(Roles = "catalog.manage")] where {} -> 400, null/{ -> 500 NRE
        Assert.Contains("catalog.manage", observedRequestedRoles, StringComparer.OrdinalIgnoreCase);

        MSecurityFinding? roleGatedFinding = result.Findings.FirstOrDefault(f =>
            f.RuleId == MSecurityRuleIds.MSEC111
            && f.EndpointId.Contains("/w7/ports/", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(roleGatedFinding);
        Assert.Equal(MSecuritySeverity.Medium, roleGatedFinding.Severity);
        Assert.Equal("CWE-476", roleGatedFinding.CweId);
        Assert.True(roleGatedFinding.IsRuntimeFinding);
        Assert.NotNull(roleGatedFinding.Evidence);
        Assert.Contains("AppliedHeaders=[", roleGatedFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("X-Dev-Roles:", roleGatedFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("catalog.manage", roleGatedFinding.Evidence, StringComparison.Ordinal);

        // 2. Endpoint with C# 11 `required` collection property where `{}` itself returns 500 NRE,
        //    while populated baseline `{"items":[]}` returns 400 -> MUST still be confirmed at runtime!
        MSecurityFinding? requiredPropFinding = result.Findings.FirstOrDefault(f =>
            f.RuleId == MSecurityRuleIds.MSEC111
            && f.EndpointId.Contains("/w7/berths/", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(requiredPropFinding);
        Assert.Equal(MSecuritySeverity.Medium, requiredPropFinding.Severity);
        Assert.Equal("CWE-476", requiredPropFinding.CweId);
        Assert.True(requiredPropFinding.IsRuntimeFinding);
    }

    // =========================================================================
    // W6: Accurate Non-JWT HTTP & Concrete grpcurl Reproducers
    // =========================================================================

    [Fact]
    public void W6_ReproducerWriter_EmitsConcreteGrpcurl_RealPosturePort_TenantHeader_ProtoHint_AndNonJwtHttpHeaders()
    {
        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "PortOps.Api",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "PUT /api/v1/services/{serviceId:guid}",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "PUT",
                            RouteTemplate = "/api/v1/services/{serviceId:guid}"
                        }
                    },
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/v1/operator-context",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/v1/operator-context"
                        }
                    }
                ]
            },
            Coverage = new MSecurityCoverageAxisReport
            {
                AuthSchemeName = "DevHeader"
            },
            Findings =
            [
                // 1. MSEC111 with AppliedHeaders captured from DevHeader auth adapter
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC111,
                    Severity = MSecuritySeverity.Medium,
                    CweId = "CWE-476",
                    EndpointId = "PUT /api/v1/services/{serviceId:guid}",
                    Message = "Endpoint crashed with HTTP 500 on null body.",
                    Evidence = "ProbeKind=UnboundNullBodyCrash; ControlNullStatus=500; ControlMalformedStatus=500; NestingStatus=500; ProbeUrl=/api/v1/services/11111111-2222-3333-4444-555555555555; AppliedHeaders=[X-Site-Code:ALPHA, X-Dev-User-Id:user-1, X-Dev-Tenant-Id:tenant-alpha, X-Dev-Roles:admin]",
                    IsRuntimeFinding = true
                },
                // 2. MSEC113 WITHOUT its own AppliedHeaders -> must inherit harvested DevHeader headers, NOT Bearer JWT
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC113,
                    Severity = MSecuritySeverity.Medium,
                    CweId = "CWE-693",
                    EndpointId = "GET /api/v1/operator-context",
                    Message = "Endpoint omitted strict security response headers.",
                    Evidence = "ProbeKind=StrictSecurityHeaders; ProbeUrl=/api/v1/operator-context; Status=HTTP 200 (OK)",
                    IsRuntimeFinding = true
                },
                // 3. Service-grouped MSEC309 gRPC finding with PostureSource URL, AffectedMethods, and TenantHeaderUsed
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC309,
                    Severity = MSecuritySeverity.Medium,
                    CweId = "CWE-306",
                    EndpointId = "GRPC /acme.ops.v1.PortCallQueries/*",
                    Message = "Internal-port gRPC service accepted unauthenticated calls.",
                    Evidence = "Persona=Anonymous; InternalPortPosture=True; PostureSource=Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:8081; ExploitationCondition=IfInternalGrpcPortExposed; AffectedCount=2/2; AffectedMethods=[ListPortCalls, GetPortCall]; TenantHeaderRoutable=True; TenantHeaderUsed=X-Site-Code=ALPHA",
                    IsRuntimeFinding = true
                },
                // 4. Service-grouped MSEC309 with wildcard Kestrel bind http://+:8082 and TenantHeaderUsed=none
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC309,
                    Severity = MSecuritySeverity.Medium,
                    CweId = "CWE-306",
                    EndpointId = "GRPC /acme.mdm.v1.CatalogQueries/*",
                    Message = "Internal-port gRPC service accepted unauthenticated calls.",
                    Evidence = "Persona=Anonymous; InternalPortPosture=True; PostureSource=Kestrel:Endpoints:Grpc:Url=http://+:8082; AffectedMethods=[GetPortByCode, ListShips]; TenantHeaderRoutable=False; TenantHeaderUsed=none",
                    IsRuntimeFinding = true
                }
            ]
        };

        SecurityFindingReproducerWriter writer = new();
        string httpFile = writer.BuildHttpFile(report, "http://localhost:5000");
        string curlScript = writer.BuildCurlScript(report, "http://localhost:5000");

        // W6-gRPC #1: concrete host:port 127.0.0.1:8081, concrete method ListPortCalls (no /*), -H 'X-Site-Code: ALPHA', proto hint
        const string expectedGrpc1 = "grpcurl -plaintext -H 'X-Site-Code: ALPHA' -d '{}' 127.0.0.1:8081 acme.ops.v1.PortCallQueries/ListPortCalls";
        Assert.Contains(expectedGrpc1, curlScript, StringComparison.Ordinal);
        Assert.Contains(expectedGrpc1, httpFile, StringComparison.Ordinal);
        Assert.Contains("# Headers: X-Site-Code: ALPHA", httpFile, StringComparison.Ordinal);
        Assert.Contains("-import-path <proto-dir> -proto <service>.proto", curlScript, StringComparison.Ordinal);
        Assert.Contains("-import-path <proto-dir> -proto <service>.proto", httpFile, StringComparison.Ordinal);
        Assert.DoesNotContain("localhost:5000 acme.ops.v1.PortCallQueries", curlScript, StringComparison.Ordinal);
        Assert.DoesNotContain("acme.ops.v1.PortCallQueries/*", curlScript.Replace("# [MSEC309] Medium | CWE-306 | GRPC /acme.ops.v1.PortCallQueries/*", "", StringComparison.Ordinal), StringComparison.Ordinal);

        // W6-gRPC #2: wildcard http://+:8082 normalized to 127.0.0.1:8082, concrete method GetPortByCode, no tenant header
        const string expectedGrpc2 = "grpcurl -plaintext -d '{}' 127.0.0.1:8082 acme.mdm.v1.CatalogQueries/GetPortByCode";
        Assert.Contains(expectedGrpc2, curlScript, StringComparison.Ordinal);
        Assert.Contains(expectedGrpc2, httpFile, StringComparison.Ordinal);

        // W6-HTTP: Non-JWT DevHeader propagated across ALL HTTP findings (including MSEC113 without AppliedHeaders), ZERO Bearer JWT
        Assert.DoesNotContain("Authorization: Bearer <AUTHORIZED_USER_JWT>", httpFile, StringComparison.Ordinal);
        Assert.DoesNotContain("Authorization: Bearer <AUTHORIZED_USER_JWT>", curlScript, StringComparison.Ordinal);

        // Verify MSEC113 section specifically has the harvested DevHeader headers
        int msec113Idx = httpFile.IndexOf("### [MSEC113]", StringComparison.Ordinal);
        Assert.True(msec113Idx >= 0);
        string msec113Section = httpFile[msec113Idx..httpFile.IndexOf("### [MSEC309]", msec113Idx, StringComparison.Ordinal)];
        Assert.Contains("X-Dev-User-Id: user-1", msec113Section, StringComparison.Ordinal);
        Assert.Contains("X-Dev-Tenant-Id: tenant-alpha", msec113Section, StringComparison.Ordinal);
        Assert.Contains("X-Dev-Roles: admin", msec113Section, StringComparison.Ordinal);
        Assert.Contains("X-Site-Code: ALPHA", msec113Section, StringComparison.Ordinal);
        Assert.DoesNotContain("Authorization: Bearer", msec113Section, StringComparison.Ordinal);

        // Also test DevHeader report with ZERO AppliedHeaders on any finding -> falls back to DevHeader template, NOT Bearer JWT
        MSecurityAuditReport headerOnlyReport = new()
        {
            Coverage = new MSecurityCoverageAxisReport { AuthSchemeName = "DevHeader" },
            Findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC113,
                    Severity = MSecuritySeverity.Medium,
                    CweId = "CWE-693",
                    EndpointId = "GET /api/v1/notifications",
                    Message = "Missing security headers.",
                    Evidence = "ProbeKind=StrictSecurityHeaders; ProbeUrl=/api/v1/notifications; Status=HTTP 200",
                    IsRuntimeFinding = true
                }
            ]
        };

        string fallbackHttp = writer.BuildHttpFile(headerOnlyReport, "http://localhost:5000");
        Assert.Contains("X-Dev-User-Id: <DEV_USER_ID>", fallbackHttp, StringComparison.Ordinal);
        Assert.Contains("X-Dev-Tenant-Id: <DEV_TENANT_ID>", fallbackHttp, StringComparison.Ordinal);
        Assert.DoesNotContain("Authorization: Bearer", fallbackHttp, StringComparison.Ordinal);
    }

    [Fact]
    public void X2_GetReadQueryFilterSkipped_AndMustIsValidMethodGroupRecognized()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "X2ValidationApp",
            Endpoints =
            [
                // GET query filter should NOT emit MSEC003 write-column drift
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/orders",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/orders"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor { FieldPath = "Status", TypeName = "System.String", IsNullable = true }
                        ],
                        DbColumnConstraints =
                        [
                            new MDbColumnConstraintDescriptor { PropertyName = "Status", ColumnName = "Status", IsNullable = false, MaxLength = 20 }
                        ]
                    }
                },
                // PATCH with .Must(X2OrderStatus.IsValid) allowlist should NOT emit MSEC003 drift
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/orders/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/orders/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        ValidatorTypeName = typeof(X2PatchOrderValidator).FullName,
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor { FieldPath = "Status", TypeName = "System.String", IsNullable = true }
                        ],
                        DbColumnConstraints =
                        [
                            new MDbColumnConstraintDescriptor { PropertyName = "Status", ColumnName = "Status", IsNullable = false, MaxLength = 20 }
                        ]
                    }
                }
            ]
        };

        StaticPolicyAuditor auditor = new();
        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph, new MuonroiSecurityTestOptions
        {
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        Assert.DoesNotContain(findings, f => f.RuleId == MSecurityRuleIds.MSEC003);
    }

    public static class X2OrderStatus
    {
        private static readonly string[] Allowed = ["Draft", "Active", "Closed"];
        public static bool IsValid(string? code) => !string.IsNullOrWhiteSpace(code) && Allowed.Contains(code, StringComparer.OrdinalIgnoreCase);
    }

    public sealed class X2PatchOrderRequest
    {
        public string? Status { get; set; }
    }

    public sealed class X2PatchOrderValidator : FluentValidation.AbstractValidator<X2PatchOrderRequest>
    {
        public X2PatchOrderValidator()
        {
            RuleFor(x => x.Status).Must(X2OrderStatus.IsValid);
        }
    }

    // =========================================================================
    // Test Fixtures
    // =========================================================================

    public sealed class W1CatalogItem
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Scope { get; set; } = string.Empty;
    }

    public sealed class W1UpsertCatalogItemRequest
    {
        [MaxLength(200)]
        public string Name { get; set; } = string.Empty;

        [MaxLength(50)]
        public string Scope { get; set; } = string.Empty;
    }

    public sealed class W1TenantGatedDbContext(DbContextOptions<W1TenantGatedDbContext> options) : DbContext(options)
    {
        public DbSet<W1CatalogItem> Items => Set<W1CatalogItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<W1CatalogItem>(b =>
            {
                b.HasKey(x => x.Id);
                b.Property(x => x.Name).HasMaxLength(100).IsRequired();
                b.Property(x => x.Scope).HasMaxLength(10).IsRequired();
            });
        }
    }

    [ApiController]
    [Route("api/v1/w1-catalog-items")]
    public sealed class W1CatalogItemsController : ControllerBase
    {
        [HttpPut("{id:guid}")]
        public ActionResult<W1CatalogItem> Upsert(Guid id, [FromBody] W1UpsertCatalogItemRequest request)
            => Ok(new W1CatalogItem { Id = id, Name = request.Name, Scope = request.Scope });
    }

    private sealed class SingleControllerFeatureProvider<TController> : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(typeof(TController).GetTypeInfo());
        }
    }

    public sealed class W1TenantGatedStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddControllers()
                .ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new SingleControllerFeatureProvider<W1CatalogItemsController>()));
            services.AddScoped<W1TenantGatedDbContext>(_ =>
                throw new InvalidOperationException("SQL Server write connection string is missing for tenant 'Unknown'."));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints => endpoints.MapControllers());
        }
    }

    public sealed class W1MtRecord
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = string.Empty;
    }

    public sealed class W1MtTenantInfo(string id, string identifier)
    {
        public string Id { get; } = id;
        public string Identifier { get; } = identifier;
    }

    public interface IW1FakeTenantStore
    {
        Task<IEnumerable<W1MtTenantInfo>> GetAllAsync();
    }

    public sealed class W1FakeTenantStore : IW1FakeTenantStore
    {
        public Task<IEnumerable<W1MtTenantInfo>> GetAllAsync()
            => Task.FromResult<IEnumerable<W1MtTenantInfo>>([new W1MtTenantInfo("tenant-1", "ALPHA")]);
    }

    public sealed class W1FakeTenantContextAccessor
    {
        public string? TenantId { get; set; }
    }

    public sealed class W1BootstrappableDbContext(DbContextOptions<W1BootstrappableDbContext> options) : DbContext(options)
    {
        public DbSet<W1MtRecord> Records => Set<W1MtRecord>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<W1MtRecord>(b =>
            {
                b.HasKey(x => x.Id);
                b.Property(x => x.Title).HasMaxLength(80).IsRequired();
            });
        }
    }

    [ApiController]
    [Route("api/v1/w1-mt-records")]
    public sealed class W1MtRecordsController : ControllerBase
    {
        [HttpPost]
        public ActionResult<W1MtRecord> Create([FromBody] W1MtRecord record) => Ok(record);
    }

    public sealed class W1BootstrappableMultiTenantStartup
    {
        public static bool ResolvedWithBootstrappedTenant { get; private set; }

        public void ConfigureServices(IServiceCollection services)
        {
            ResolvedWithBootstrappedTenant = false;
            services.AddControllers()
                .ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new SingleControllerFeatureProvider<W1MtRecordsController>()));
            services.AddSingleton<IW1FakeTenantStore, W1FakeTenantStore>();
            services.AddScoped<W1FakeTenantContextAccessor>();
            services.AddScoped<W1BootstrappableDbContext>(sp =>
            {
                W1FakeTenantContextAccessor accessor = sp.GetRequiredService<W1FakeTenantContextAccessor>();
                if (string.IsNullOrWhiteSpace(accessor.TenantId))
                {
                    throw new InvalidOperationException("SQL Server write connection string is missing for tenant 'Unknown'.");
                }

                ResolvedWithBootstrappedTenant = true;
                DbContextOptionsBuilder<W1BootstrappableDbContext> builder = new();
                builder.UseSqlite("DataSource=:memory:");
                return new W1BootstrappableDbContext(builder.Options);
            });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints => endpoints.MapControllers());
        }
    }

    public sealed class W4EventBusMarker;

    public sealed class W4W5ConfigAndAsyncLocalStartup(IConfiguration configuration)
    {
        public static readonly AsyncLocal<string?> AmbientProbeTag = new();
        public static string? CapturedStartupFlagDuringConfigureServices { get; private set; }

        public void ConfigureServices(IServiceCollection services)
        {
            CapturedStartupFlagDuringConfigureServices = configuration["Wave13:StartupFlag"];
            bool eventBusEnabled = !string.Equals(configuration["EventBus:Enabled"], "false", StringComparison.OrdinalIgnoreCase);
            if (eventBusEnabled)
            {
                services.AddSingleton<W4EventBusMarker>();
            }

            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/w5/async-local", () => AmbientProbeTag.Value ?? "MISSING");
            });
        }
    }

    public sealed record W7UpsertPortCommand
    {
        public string Code { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
    }

    public sealed record W7ReplaceBerthLayoutCommand
    {
        public Guid BerthId { get; init; }
        public required IReadOnlyList<string> Items { get; init; }
    }

    [Route("w7")]
    public sealed class W7TestController : ControllerBase
    {
        [HttpPut("ports/{code}")]
        [Authorize(Roles = "catalog.manage")]
        public IActionResult UpsertPort(string code, [FromBody] W7UpsertPortCommand command)
        {
            // Deliberately matches real controller pattern: `command with { ... }` without null check
            W7UpsertPortCommand normalized = command with { Code = code };
            if (string.IsNullOrWhiteSpace(normalized.Name))
            {
                return BadRequest(new { code = "VALIDATION_ERROR" });
            }

            return Ok(normalized);
        }

        [HttpPut("berths/{berthId:guid}/layout")]
        [Authorize]
        public IActionResult ReplaceLayout(Guid berthId, [FromBody] W7ReplaceBerthLayoutCommand command)
        {
            // Deliberately matches real controller pattern: `required` property causes `{}` to bind `command = null`
            W7ReplaceBerthLayoutCommand normalized = command with { BerthId = berthId };
            if (normalized.Items.Count == 0)
            {
                return BadRequest(new { code = "VALIDATION_ERROR" });
            }

            return Ok(normalized);
        }
    }

    public sealed class W7DevHeaderAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Dev-User-Id", out Microsoft.Extensions.Primitives.StringValues userId)
                || string.IsNullOrWhiteSpace(userId.ToString()))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            List<Claim> claims =
            [
                new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                new Claim("tenant_id", Request.Headers["X-Dev-Tenant-Id"].ToString())
            ];

            string rolesHeader = Request.Headers["X-Dev-Roles"].ToString();
            foreach (string role in rolesHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
            }

            ClaimsIdentity identity = new(claims, Scheme.Name);
            ClaimsPrincipal principal = new(identity);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }

    public sealed class W7RecordWithStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddAuthentication("DevHeader")
                .AddScheme<AuthenticationSchemeOptions, W7DevHeaderAuthHandler>("DevHeader", _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new SingleControllerFeatureProvider<W7TestController>()));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(endpoints => endpoints.MapControllers());
        }
    }
}
