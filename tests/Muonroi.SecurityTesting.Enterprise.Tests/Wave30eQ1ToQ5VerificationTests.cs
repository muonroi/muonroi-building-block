using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave30eQ1ToQ5VerificationTests
{
    private const string TenantA = "11111111-1111-4111-8111-111111111111";
    private const string TenantB = "22222222-2222-4222-8222-222222222222";

    public sealed class Wave30eCreateModuleDto
    {
        public string? Id { get; set; }
        public string ModuleCode { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    public sealed class Wave30eModuleEntity
    {
        public Guid Id { get; set; }
        public string ModuleCode { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool HasChildFeatures { get; set; }
    }

    public sealed class Wave30eReadOnlyLookupEntity
    {
        private Wave30eReadOnlyLookupEntity(Guid id)
        {
            Id = id;
        }

        public Guid Id { get; private set; }
        public string? LookupCd { get; private set; }
        public string Name { get; private set; } = string.Empty;
        public bool IsDeleted { get; private set; }
    }

    public sealed class Wave30eDbContext(DbContextOptions<Wave30eDbContext> options) : DbContext(options)
    {
        public DbSet<Wave30eModuleEntity> Modules => Set<Wave30eModuleEntity>();
        public DbSet<Wave30eReadOnlyLookupEntity> ReadOnlyLookups => Set<Wave30eReadOnlyLookupEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Wave30eModuleEntity>(e =>
            {
                e.ToTable("AdminModules");
                e.HasKey(x => x.Id);
            });
            modelBuilder.Entity<Wave30eReadOnlyLookupEntity>(e =>
            {
                e.ToTable("Wave30eReadOnlyLookups");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).ValueGeneratedNever();
                e.Property(x => x.LookupCd).HasMaxLength(4);
                e.Property(x => x.Name).HasMaxLength(64).IsRequired();
            });
        }
    }

    [Fact]
    public void Q1_Synthesizer_PrefersNonDisposableParentFromDiscoveredIds_OverSeededDeletionTarget()
    {
        const string disposableMod = "55555555-1111-4111-8111-111111111199";
        const string coreMod = "55555555-1111-4111-8111-111111111101";

        EnterpriseSecurityAuditOptions options = new();
        options.SeededResourceIds["admin-module"] = [disposableMod];

        Dictionary<string, IReadOnlyList<string>> discovered = new(StringComparer.OrdinalIgnoreCase)
        {
            ["admin-module"] = [disposableMod, coreMod]
        };

        // Direct target lookup keeps explicit disposable seed first.
        EndpointPayloadSynthesizer.TryResolveTypedResourceId(
            "moduleId",
            "/api/v1/administrator/admin-module/{moduleId}",
            options,
            null,
            null,
            out string directId,
            discovered,
            preferNonDisposableParent: false).Should().BeTrue();
        directId.Should().Be(disposableMod);

        // Child endpoint foreign-key parent lookup prefers non-disposable DB parent first.
        EndpointPayloadSynthesizer.TryResolveTypedResourceId(
            "moduleId",
            "/api/v1/administrator/admin-feature",
            options,
            null,
            null,
            out string parentId,
            discovered,
            preferNonDisposableParent: true).Should().BeTrue();
        parentId.Should().Be(coreMod);
    }

    [Fact]
    public async Task Q1_Msec202Delete_WhenInitialTargetHasChildDependency_ProvisionsCleanOwnerTargetAndConfirmsCritical()
    {
        Guid dirtyModuleId = Guid.Parse("55555555-1111-4111-8111-111111111199");
        string dbName = $"wave30e_q1_del_{Guid.NewGuid():N}";

        ServiceCollection services = new();
        services.AddDbContext<Wave30eDbContext>(o => o.UseInMemoryDatabase(dbName));
        RegisteredDbContextRegistry registry = new();
        registry.Register(typeof(Wave30eDbContext));
        services.AddSingleton(registry);
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            Wave30eDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave30eDbContext>();
            db.Modules.Add(new Wave30eModuleEntity
            {
                Id = dirtyModuleId,
                ModuleCode = "DIRTY_MOD",
                Name = "Dirty Module",
                HasChildFeatures = true
            });
            await db.SaveChangesAsync();
        }

        SymmetricSecurityKey q1Key = new(Encoding.UTF8.GetBytes("wave30e-q1-delete-test-signing-key-32b!!"));
        string MakeJwt(string sub, string role) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: "wave30e",
            audience: "wave30e",
            claims: [new Claim("tenant_id", TenantA), new Claim("sub", sub), new Claim("role", role)],
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: new SigningCredentials(q1Key, SecurityAlgorithms.HmacSha256)));

        Wave30eDelegateAuthAdapter adapter = new("Wave30eJwt", (req, _) => Task.FromResult(new SecurityAuthEnvelope
        {
            Persona = req.Persona,
            BearerToken = req.Persona == SecurityPersonaDescriptor.AuthorizedOwner
                ? MakeJwt("owner-a", "Admin")
                : MakeJwt($"user-{req.Persona}", "Viewer"),
            TenantHeaderName = "X-Tenant-Id",
            TenantHeaderValue = TenantA,
            SubjectUserId = req.Persona.ToString()
        }));

        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = TenantA,
            TenantBId = TenantB,
            ExportComplianceEvidencePack = false
        };
        options.SeededResourceIds["admin-module"] = [dirtyModuleId.ToString("D")];

        MApiSecurityEndpointNode createEp = new()
        {
            EndpointId = "POST /api/v1/administrator/admin-module",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/administrator/admin-module",
                ControllerTypeName = "AdminModulesController",
                RequestBodyTypeName = typeof(Wave30eCreateModuleDto).AssemblyQualifiedName
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, Roles = ["Admin"], Policies = ["AdminManage"] }
        };

        MApiSecurityEndpointNode deleteEp = new()
        {
            EndpointId = "DELETE /api/v1/administrator/admin-module/{moduleId}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "DELETE",
                RouteTemplate = "/api/v1/administrator/admin-module/{moduleId}",
                ControllerTypeName = "AdminModulesController",
                Parameters = [new MApiParameterDescriptor { Name = "moduleId", Source = "Route", TypeName = "System.String" }]
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
        };

        using HttpClient client = new(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path == "/api/v1/administrator/admin-module")
            {
                using IServiceScope s = sp.CreateScope();
                Wave30eDbContext db = s.ServiceProvider.GetRequiredService<Wave30eDbContext>();
                Guid createdId = Guid.NewGuid();
                db.Modules.Add(new Wave30eModuleEntity
                {
                    Id = createdId,
                    ModuleCode = $"CLEAN_{createdId:N}"[..12],
                    Name = "Clean Empty Module",
                    HasChildFeatures = false
                });
                await db.SaveChangesAsync(ct);
                // Intentionally return a TCIS-style envelope with volatile correlation "id" and data=true (no entity ID in response!)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$$"""{"id":"{{{Guid.NewGuid():D}}}","utcTime":"2026-12-25T00:00:00Z","isSuccess":true,"data":true}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (req.Method == HttpMethod.Delete && path.StartsWith("/api/v1/administrator/admin-module/", StringComparison.OrdinalIgnoreCase))
            {
                string rawId = path["/api/v1/administrator/admin-module/".Length..];
                if (!Guid.TryParse(rawId, out Guid targetGuid))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                using IServiceScope s = sp.CreateScope();
                Wave30eDbContext db = s.ServiceProvider.GetRequiredService<Wave30eDbContext>();
                Wave30eModuleEntity? mod = await db.Modules.FindAsync([targetGuid], ct);
                if (mod is null)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"isSuccess":false,"message":"Module not found"}""", Encoding.UTF8, "application/json")
                    };
                }

                if (mod.HasChildFeatures)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"isSuccess":false,"message":"Please remove or move all features before deleting this module."}""", Encoding.UTF8, "application/json")
                    };
                }

                // VULNERABLE: no role check!
                db.Modules.Remove(mod);
                await db.SaveChangesAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://localhost")
        };

        StubHostContext hostCtx = new(sp, () => client);
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave30eQ1CleanDeleteApp",
            Endpoints = [createEp, deleteEp]
        };

        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(options));
        SecurityScenarioContext ctx = new()
        {
            HostContext = hostCtx,
            Client = client,
            Graph = graph,
            AuthAdapter = adapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            TenantAId = TenantA,
            TenantBId = TenantB,
            UserAId = "owner-a",
            UserBId = "attacker-b"
        };

        SecurityScenarioResult result = await pack.ExecuteAsync(ctx, CancellationToken.None);
        string diag = hostCtx.Properties.TryGetValue(
            PrivilegeEscalationAndImpersonationPack.ScenarioOracleVerificationsPropertyKey,
            out object? rawDiagLedger) && rawDiagLedger is IEnumerable<SecurityOracleVerificationRecord> diagRecs
            ? string.Join(" | ", diagRecs.Select(r => $"{r.EndpointId}:{r.Persona}:{r.Outcome}:{r.Reason}:{r.Details}"))
            : "NO_LEDGER";
        result.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC202 &&
                 f.EndpointId == "DELETE /api/v1/administrator/admin-module/{moduleId}",
            because: $"Ledger was: {diag}");
        MSecurityFinding deleteFinding = result.Findings.Single(f =>
            f.RuleId == MSecurityRuleIds.MSEC202 &&
            f.EndpointId == "DELETE /api/v1/administrator/admin-module/{moduleId}");
        deleteFinding.Severity.Should().Be(MSecuritySeverity.Critical);
        deleteFinding.Evidence.Should().Contain("EntitySeedSource=OwnerProvisionedCleanTarget");
    }

    [Theory]
    [InlineData("SHARED_OK", "channels", "channelName", false, null)]
    [InlineData("SHARED_OK", "topics", "topicName", false, null)]
    [InlineData("TENANT_LEAK", "channels", "channelName", true, MSecuritySeverity.Critical)]
    [InlineData("TENANT_OK", "channels", "channelName", false, null)]
    [InlineData("NO_LIST_LEAK", "sessions", "username", true, MSecuritySeverity.High)]
    public async Task Q2_NonDbBehavioralOwnershipGate_HandlesSharedCatalog_TenantLeak_TenantOk_AndNoListCapHigh(
        string mode,
        string resource,
        string paramName,
        bool expectFinding,
        MSecuritySeverity? expectedSeverity)
    {
        const string victimItem = "tenantA-item-01";
        ServiceCollection services = new();
        await using ServiceProvider sp = services.BuildServiceProvider();

        Wave30eDelegateAuthAdapter adapter = new("Wave30eNonDbJwt", (req, _) =>
        {
            if (req.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            string tenant = req.Persona == SecurityPersonaDescriptor.CrossTenantAttacker ? TenantB : TenantA;
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = req.Persona,
                BearerToken = $"tok-{req.Persona}",
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = tenant,
                SubjectUserId = req.Persona.ToString()
            });
        });

        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = TenantA,
            TenantBId = TenantB,
            EnableBusinessLogicScenarioPacks = false,
            EnableExtendedIastSinkProbes = false,
            ExportComplianceEvidencePack = false
        };
        options.SeededResourceIds[resource.TrimEnd('s')] = [victimItem];
        options.SeededResourceIds[paramName] = [victimItem];

        List<MApiSecurityEndpointNode> endpoints = [];
        if (mode != "NO_LIST_LEAK")
        {
            endpoints.Add(new MApiSecurityEndpointNode
            {
                EndpointId = $"GET /api/v1/{resource}",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "GET",
                    RouteTemplate = $"/api/v1/{resource}"
                },
                EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
            });
        }

        endpoints.Add(new MApiSecurityEndpointNode
        {
            EndpointId = $"GET /api/v1/{resource}/{{{paramName}}}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "GET",
                RouteTemplate = $"/api/v1/{resource}/{{{paramName}}}",
                Parameters = [new MApiParameterDescriptor { Name = paramName, Source = "Route", TypeName = "System.String" }]
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
        });

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (req.Headers.Authorization is null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string callerTenant = req.Headers.TryGetValues("X-Tenant-Id", out IEnumerable<string>? vals)
                ? vals.FirstOrDefault() ?? string.Empty
                : string.Empty;
            string path = req.RequestUri!.AbsolutePath;

            if (path == $"/api/v1/{resource}")
            {
                bool showVictim = mode == "SHARED_OK" || string.Equals(callerTenant, TenantA, StringComparison.OrdinalIgnoreCase);
                string json = showVictim
                    ? $$$"""{"isSuccess":true,"data":[{"{{{paramName}}}":"{{{victimItem}}}"}]}"""
                    : """{"isSuccess":true,"data":[]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }

            if (path.EndsWith("/" + victimItem, StringComparison.OrdinalIgnoreCase))
            {
                if (mode == "TENANT_OK" && !string.Equals(callerTenant, TenantA, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$$"""{"isSuccess":true,"data":{"{{{paramName}}}":"{{{victimItem}}}","partitions":3}}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        {
            BaseAddress = new Uri("https://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = $"Wave30eQ2_{mode}",
            Endpoints = endpoints
        };

        StatefulCrudAttackRunner runner = CreateRunner(options);
        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph, CancellationToken.None);

        List<MSecurityFinding> bolaFindings = summary.Findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC103)
            .ToList();

        if (!expectFinding)
        {
            bolaFindings.Should().BeEmpty();
            if (mode == "SHARED_OK")
            {
                summary.OracleVerifications.Should().Contain(v =>
                    v.RuleId == MSecurityRuleIds.MSEC103 &&
                    v.Outcome == "NotEvaluated" &&
                    v.Reason == "SharedResourceConfirmedByCollectionParity");
            }
            else if (mode == "TENANT_OK")
            {
                summary.OracleVerifications.Should().Contain(v =>
                    v.RuleId == MSecurityRuleIds.MSEC103 &&
                    v.Outcome == "Pass");
            }
        }
        else
        {
            MSecurityFinding finding = bolaFindings.Should().ContainSingle().Subject;
            finding.Severity.Should().Be(expectedSeverity!.Value);
            if (mode == "TENANT_LEAK")
            {
                finding.Evidence.Should().Contain("ProofSource=CollectionDifferentialOwnerOnly");
            }
            else if (mode == "NO_LIST_LEAK")
            {
                finding.Evidence.Should().Contain("ProofSource=NoDbOrCollectionOwnershipProof");
                finding.Message.Should().Contain("ownership unverified");
            }
        }
    }

    [Fact]
    public async Task Q3_EmptyReadOnlyEfTableWithPrivatePkCtor_AutoSeedsSyntheticRowAndReachesLookupGet200()
    {
        string dbName = $"wave30e_q3_empty_{Guid.NewGuid():N}";
        ServiceCollection services = new();
        services.AddDbContext<Wave30eDbContext>(o => o.UseInMemoryDatabase(dbName));
        RegisteredDbContextRegistry registry = new();
        registry.Register(typeof(Wave30eDbContext));
        services.AddSingleton(registry);
        await using ServiceProvider sp = services.BuildServiceProvider();

        Wave30eDelegateAuthAdapter adapter = new("Wave30eQ3Auth", (req, _) =>
        {
            if (req.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            string tenant = req.Persona == SecurityPersonaDescriptor.CrossTenantAttacker ? TenantB : TenantA;
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = req.Persona,
                BearerToken = $"tok-{req.Persona}",
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = tenant,
                SubjectUserId = req.Persona.ToString()
            });
        });
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            EnableBusinessLogicScenarioPacks = false,
            EnableExtendedIastSinkProbes = false,
            ExportComplianceEvidencePack = false
        };

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (req.Headers.Authorization is null)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string path = req.RequestUri!.AbsolutePath;
            if (path.StartsWith("/api/v1/lookups/by-code/", StringComparison.OrdinalIgnoreCase))
            {
                string code = Uri.UnescapeDataString(path["/api/v1/lookups/by-code/".Length..]);
                using IServiceScope s = sp.CreateScope();
                Wave30eDbContext db = s.ServiceProvider.GetRequiredService<Wave30eDbContext>();
                Wave30eReadOnlyLookupEntity? hit = await db.ReadOnlyLookups
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.LookupCd == code, ct);
                if (hit is null)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$$"""{"isSuccess":true,"data":{"id":"{{{hit.Id:D}}}","lookupCd":"{{{hit.LookupCd}}}","name":"{{{hit.Name}}}"}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave30eQ3AutoSeedApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/lookups/by-code/{lookupCd}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/lookups/by-code/{lookupCd}",
                        Parameters = [new MApiParameterDescriptor { Name = "lookupCd", Source = "Route", TypeName = "System.String" }]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunner runner = CreateRunner(options);
        await runner.RunAsync(hostCtx, graph, CancellationToken.None);

        hostCtx.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTel).Should().BeTrue();
        SecurityOwnerBaselineTelemetry tel = rawTel.Should().BeOfType<SecurityOwnerBaselineTelemetry>().Subject;
        tel.AuthenticatedOwnerEndpointsTotal.Should().Be(1);
        tel.AuthenticatedOwnerEndpointsReachedWithoutOverrides.Should().Be(1);
        tel.AuthenticatedOwnerEndpointsUsingOverrides.Should().Be(0);
    }

    public sealed class Q4PriceEntity
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Title { get; set; } = string.Empty;
    }

    public sealed class Q4PriceHistoryEntity
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid PriceId { get; set; }
        public Q4PriceEntity? Price { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    public sealed class Q4PriceLogDbContext(DbContextOptions<Q4PriceLogDbContext> options) : DbContext(options)
    {
        public DbSet<Q4PriceEntity> Prices => Set<Q4PriceEntity>();
        public DbSet<Q4PriceHistoryEntity> PriceHistory => Set<Q4PriceHistoryEntity>();
    }

    [Fact]
    public async Task Q4_AppendOnlyLogTableWithTwoDomainColumnsAndCreatedAt_IsUnconfirmedNotCritical()
    {
        // 1. Unit check on CrossTenantOwnershipResolver + CrossTenantVerdictGate directly.
        FlowEntityRowSnapshot logSnap = new(
            Found: true,
            ObservationSource: "EfCoreSnapshot",
            TableName: "Prices",
            EntityTypeName: "PriceEntity",
            KeyValue: "p-1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "p-1",
                ["Title"] = "Standard Tariff"
            },
            TenantScopeEvaluatedFromModel: true,
            CandidateIncomingLinks:
            [
                new CandidateIncomingLinkEvidence(
                    LinkTableName: "PriceHistory",
                    RefColumnName: "PriceId",
                    TenantColumnName: "TenantId",
                    TargetActiveTenants: [TenantA],
                    ActiveTargetEntityLinks:
                    [
                        new KeyValuePair<string, string>("p-1", TenantA),
                        new KeyValuePair<string, string>("p-2", TenantB)
                    ],
                    DomainColumnCount: 2,
                    HasUniqueOrCompositeKeyOnRefAndTenant: false,
                    HasAppendOnlyTimestampWithoutMutationAudit: true)
            ]);

        RowOwnershipResolution res = CrossTenantOwnershipResolver.ResolveRowOwnership(
            logSnap,
            victimTenantId: TenantA,
            attackerTenantId: TenantB,
            isSingleTenantProfile: false);

        res.Kind.Should().Be(RowOwnershipKind.Tenant);
        res.ProofSource.Should().Be(RowOwnershipProofSource.IncomingLinkTableUnconfirmed);

        CrossTenantGateDecision decision = CrossTenantVerdictGate.Evaluate(
            CrossTenantOperationKind.Read,
            logSnap,
            hasOperationProof: true,
            victimTenantId: TenantA,
            attackerTenantId: TenantB,
            isSingleTenantProfile: false);
        decision.AllowCritical.Should().BeFalse();
        decision.MaxAllowedSeverity.Should().Be(MSecuritySeverity.High);

        // 2. End-to-end EF Core SQLite capture check matching Reviewer PriceHistoryEntity (Id, PriceId, TenantId, CreatedAt).
        await using SqliteConnection conn = new("Data Source=:memory:");
        await conn.OpenAsync();
        ServiceCollection sc = new();
        sc.AddSingleton(conn);
        sc.AddDbContext<Q4PriceLogDbContext>(o => o.UseSqlite(conn));
        await using ServiceProvider sp = sc.BuildServiceProvider();

        Guid priceId = Guid.NewGuid();
        Guid priceBId = Guid.NewGuid();
        using (IServiceScope seedScope = sp.CreateScope())
        {
            Q4PriceLogDbContext db = seedScope.ServiceProvider.GetRequiredService<Q4PriceLogDbContext>();
            await db.Database.EnsureCreatedAsync();
            Q4PriceEntity priceA = new() { Id = priceId, Title = "Global Port Price A" };
            Q4PriceEntity priceB = new() { Id = priceBId, Title = "Global Port Price B" };
            db.Prices.AddRange(priceA, priceB);
            db.PriceHistory.AddRange(
                new Q4PriceHistoryEntity { Price = priceA, TenantId = TenantA, CreatedAt = DateTime.UtcNow },
                new Q4PriceHistoryEntity { Price = priceB, TenantId = TenantB, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot efSnap = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            sp,
            priceId.ToString("D"),
            resourceFamilyHint: "prices");
        efSnap.Found.Should().BeTrue();
        efSnap.CandidateIncomingLinks.Should().NotBeNullOrEmpty();
        efSnap.CandidateIncomingLinks![0].HasAppendOnlyTimestampWithoutMutationAudit.Should().BeTrue();

        RowOwnershipResolution efRes = CrossTenantOwnershipResolver.ResolveRowOwnership(
            efSnap,
            victimTenantId: TenantA,
            attackerTenantId: TenantB,
            isSingleTenantProfile: false);
        efRes.Kind.Should().Be(RowOwnershipKind.Tenant);
        efRes.ProofSource.Should().Be(RowOwnershipProofSource.IncomingLinkTableUnconfirmed);

        CrossTenantGateDecision efDecision = CrossTenantVerdictGate.Evaluate(
            CrossTenantOperationKind.Read,
            efSnap,
            hasOperationProof: true,
            victimTenantId: TenantA,
            attackerTenantId: TenantB,
            isSingleTenantProfile: false);
        efDecision.AllowCritical.Should().BeFalse();
        efDecision.MaxAllowedSeverity.Should().Be(MSecuritySeverity.High);
    }

    [Fact]
    public async Task Q5_CustomRoleClaimNameMatchingRequiredRole_MarksCallerPrivilegeUnprovenZeroCritical()
    {
        SymmetricSecurityKey signingKey = new(Encoding.UTF8.GetBytes("wave30e-custom-claim-signing-key-32bytes!!"));
        string customRoleToken = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: "test",
            audience: "test",
            claims: [new Claim("tenant_id", TenantA), new Claim("sub", "user-intra-1"), new Claim("RoleName", "Admin")],
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256)));

        Wave30eDelegateAuthAdapter adapter = new("CustomRoleClaimAdapter", (req, _) =>
        {
            if (req.Persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
            {
                return Task.FromResult(SecurityAuthEnvelope.Unsupported(req.Persona, "NotUsedInCustomClaimTest"));
            }

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = req.Persona,
                BearerToken = customRoleToken,
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = TenantA,
                SubjectUserId = req.Persona == SecurityPersonaDescriptor.AuthorizedOwner ? "owner-1" : "user-intra-1"
            });
        });

        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = TenantA,
            TenantBId = TenantB,
            ExportComplianceEvidencePack = false
        };

        ServiceCollection services = new();
        await using ServiceProvider sp = services.BuildServiceProvider();

        using HttpClient client = new(new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
            })))
        {
            BaseAddress = new Uri("https://localhost")
        };

        MApiSecurityEndpointNode ep = new()
        {
            EndpointId = "POST /api/v1/roles/assign",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/roles/assign"
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, Roles = ["Admin"] }
        };

        MApiSecurityGraph graph = new() { ApplicationName = "Wave30eQ5App", Endpoints = [ep] };
        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(options));
        StubHostContext hostCtx = new(sp, () => client);
        SecurityScenarioContext ctx = new()
        {
            HostContext = hostCtx,
            Client = client,
            Graph = graph,
            AuthAdapter = adapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            TenantAId = TenantA,
            TenantBId = TenantB,
            UserAId = "owner-1",
            UserBId = "attacker-2"
        };

        SecurityScenarioResult result = await pack.ExecuteAsync(ctx, CancellationToken.None);
        result.Findings.Where(static f => f.RuleId == MSecurityRuleIds.MSEC202 && f.Severity >= MSecuritySeverity.High)
            .Should().BeEmpty();
        hostCtx.Properties.TryGetValue(
            PrivilegeEscalationAndImpersonationPack.ScenarioOracleVerificationsPropertyKey,
            out object? rawLedger).Should().BeTrue();
        IReadOnlyList<SecurityOracleVerificationRecord> ledger =
            rawLedger.Should().BeAssignableTo<IReadOnlyList<SecurityOracleVerificationRecord>>().Subject;
        ledger.Should().Contain(v =>
            v.RuleId == MSecurityRuleIds.MSEC202 &&
            v.Outcome == "NotEvaluated" &&
            v.Reason == "CallerPrivilegeUnproven" &&
            (v.Details ?? string.Empty).Contains("TokenCustomClaimMatchesRequiredRole", StringComparison.Ordinal));
    }

    private static StatefulCrudAttackRunner CreateRunner(EnterpriseSecurityAuditOptions options)
    {
        Microsoft.Extensions.Options.IOptions<EnterpriseSecurityAuditOptions> wrapped =
            Microsoft.Extensions.Options.Options.Create(options);
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(wrapped);

        return new StatefulCrudAttackRunner(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            wrapped);
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.Ordinal);
        public HttpClient CreateClient() => clientFactory();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Wave30eDelegateAuthAdapter(
        string schemeName,
        Func<SecurityPersonaAuthRequest, CancellationToken, Task<SecurityAuthEnvelope>> authenticate) : ISecurityAuthAdapter
    {
        public string SchemeName { get; } = schemeName;
        public bool SupportsPersona(SecurityPersonaDescriptor persona) => true;
        public Task<SecurityAuthEnvelope> AuthenticateAsync(SecurityPersonaAuthRequest request, CancellationToken cancellationToken = default) =>
            authenticate(request, cancellationToken);
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
