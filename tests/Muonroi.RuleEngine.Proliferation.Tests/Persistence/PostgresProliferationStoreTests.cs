using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Muonroi.RuleEngine.Proliferation.Persistence;
using Muonroi.RuleEngine.Proliferation.Persistence.Entities;
using Muonroi.Tenancy.Core;

namespace Muonroi.RuleEngine.Proliferation.Tests.Persistence;

public sealed class PostgresProliferationStoreTests : IDisposable
{
    private sealed class SqliteProliferationDbContext(DbContextOptions<ProliferationDbContext> options)
        : ProliferationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            DateTimeOffsetToBinaryConverter converter = new();
            modelBuilder.Entity<NeuronScenarioEntity>().Property(e => e.CreatedAt).HasConversion(converter);
            modelBuilder.Entity<RuleLineageEntity>().Property(e => e.CreatedAt).HasConversion(converter);
            modelBuilder.Entity<ScenarioResultEntity>().Property(e => e.ExecutedAt).HasConversion(converter);
        }
    }

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<ProliferationDbContext> _options;

    public PostgresProliferationStoreTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _options = new DbContextOptionsBuilder<ProliferationDbContext>()
            .UseSqlite(_connection)
            .Options;

        TenantContext.CurrentTenantId = null;
        using ProliferationDbContext db = CreateContext();
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        TenantContext.CurrentTenantId = null;
        _connection.Dispose();
    }

    private ProliferationDbContext CreateContext() => new SqliteProliferationDbContext(_options);

    private static JsonElement ParseJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task SaveScenariosAsync_And_GetQueries_RoundTripAllProperties()
    {
        DateTimeOffset t1 = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        DateTimeOffset t2 = new(2026, 1, 1, 11, 0, 0, TimeSpan.Zero);
        DateTimeOffset t3 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        List<NeuronScenario> scenarios =
        [
            new NeuronScenario
            {
                Id = "sc-1",
                SeedRuleCode = "RULE_A",
                ScenarioName = "Boundary high",
                Type = ScenarioType.Business,
                Scope = ProliferationScope.Rule,
                ParentScenarioId = null,
                GenerationDepth = 0,
                ProliferationReason = "Initial seed",
                InputFacts = ParseJson("""{"amount":100,"tier":"gold"}"""),
                ExpectedBehavior = "approve",
                GeneratedRuleFlowGraph = """{"nodes":[]}""",
                Status = ScenarioStatus.Pending,
                CreatedAt = t2,
                TenantId = null
            },
            new NeuronScenario
            {
                Id = "sc-2",
                SeedRuleCode = "RULE_A",
                ScenarioName = "Child scenario undefined facts",
                Type = ScenarioType.Technical,
                Scope = ProliferationScope.Workflow,
                ParentScenarioId = "sc-1",
                GenerationDepth = 1,
                ProliferationReason = "Mutation from sc-1",
                InputFacts = default, // JsonValueKind.Undefined -> "{}"
                ExpectedBehavior = null,
                GeneratedRuleFlowGraph = null,
                Status = ScenarioStatus.Pending,
                CreatedAt = t1,
                TenantId = null
            },
            new NeuronScenario
            {
                Id = "sc-3",
                SeedRuleCode = "RULE_B",
                ScenarioName = "Already passed",
                Type = ScenarioType.Business,
                Scope = ProliferationScope.CrossRule,
                ParentScenarioId = null,
                GenerationDepth = 2,
                ProliferationReason = "Other seed",
                InputFacts = ParseJson("""{"flag":true}"""),
                ExpectedBehavior = "pass",
                Status = ScenarioStatus.Passed,
                CreatedAt = t3,
                TenantId = null
            }
        ];

        await using (ProliferationDbContext db = CreateContext())
        {
            PostgresProliferationStore store = new(db);
            await store.SaveScenariosAsync(scenarios);
        }

        await using (ProliferationDbContext db = CreateContext())
        {
            PostgresProliferationStore store = new(db);

            // GetPendingScenariosAsync ordered by CreatedAt and respects limit
            IReadOnlyList<NeuronScenario> pendingOne = await store.GetPendingScenariosAsync(limit: 1);
            pendingOne.Should().HaveCount(1);
            pendingOne[0].Id.Should().Be("sc-2");
            pendingOne[0].InputFacts.GetRawText().Should().Be("{}");

            IReadOnlyList<NeuronScenario> pendingAll = await store.GetPendingScenariosAsync(limit: 10);
            pendingAll.Should().HaveCount(2);
            pendingAll.Select(s => s.Id).Should().ContainInOrder("sc-2", "sc-1");
            pendingAll[1].ScenarioName.Should().Be("Boundary high");
            pendingAll[1].Type.Should().Be(ScenarioType.Business);
            pendingAll[1].Scope.Should().Be(ProliferationScope.Rule);
            pendingAll[1].ExpectedBehavior.Should().Be("approve");
            pendingAll[1].GeneratedRuleFlowGraph.Should().Be("""{"nodes":[]}""");
            pendingAll[1].InputFacts.GetProperty("amount").GetInt32().Should().Be(100);

            // GetScenariosBySeedAsync
            IReadOnlyList<NeuronScenario> bySeedA = await store.GetScenariosBySeedAsync("RULE_A");
            bySeedA.Should().HaveCount(2);
            bySeedA.Select(s => s.Id).Should().ContainInOrder("sc-2", "sc-1");

            IReadOnlyList<NeuronScenario> bySeedB = await store.GetScenariosBySeedAsync("RULE_B");
            bySeedB.Should().ContainSingle(s => s.Id == "sc-3");

            // GetLineageAsync ordered by Depth then CreatedAt
            IReadOnlyList<RuleLineage> lineage = await store.GetLineageAsync("RULE_A");
            lineage.Should().HaveCount(2);
            lineage[0].ScenarioId.Should().Be("sc-1");
            lineage[0].Depth.Should().Be(0);
            lineage[0].ParentScenarioId.Should().BeNull();
            lineage[0].Reason.Should().Be("Initial seed");
            lineage[0].SeedRuleCode.Should().Be("RULE_A");
            lineage[0].CreatedAt.Should().Be(t2);

            lineage[1].ScenarioId.Should().Be("sc-2");
            lineage[1].Depth.Should().Be(1);
            lineage[1].ParentScenarioId.Should().Be("sc-1");
        }
    }

    [Fact]
    public async Task SaveResultAsync_InsertAndUpdate_And_GetResults()
    {
        DateTimeOffset execTime = new(2026, 2, 1, 8, 30, 0, TimeSpan.Zero);

        await using (ProliferationDbContext db = CreateContext())
        {
            PostgresProliferationStore store = new(db);
            await store.SaveScenariosAsync(
            [
                new NeuronScenario
                {
                    Id = "res-1",
                    SeedRuleCode = "WF_1",
                    ScenarioName = "S1",
                    ProliferationReason = "R1",
                    InputFacts = ParseJson("""{"a":1}"""),
                    CreatedAt = execTime
                },
                new NeuronScenario
                {
                    Id = "res-2",
                    SeedRuleCode = "WF_2",
                    ScenarioName = "S2",
                    ProliferationReason = "R2",
                    InputFacts = ParseJson("""{"a":2}"""),
                    CreatedAt = execTime
                }
            ]);

            // Insert with OutputFacts and Errors
            await store.SaveResultAsync(new ScenarioResult
            {
                ScenarioId = "res-1",
                IsSuccess = false,
                MatchesExpectation = false,
                ActualBehavior = "rejected",
                OutputFacts = ParseJson("""{"decision":"reject"}"""),
                Errors = ["err1", "err2"],
                Duration = TimeSpan.FromMilliseconds(125),
                ExecutedAt = execTime
            });

            // Insert without OutputFacts
            await store.SaveResultAsync(new ScenarioResult
            {
                ScenarioId = "res-2",
                IsSuccess = true,
                MatchesExpectation = true,
                ActualBehavior = "approved",
                OutputFacts = null,
                Errors = [],
                Duration = TimeSpan.FromMilliseconds(42),
                ExecutedAt = execTime
            });
        }

        await using (ProliferationDbContext db = CreateContext())
        {
            PostgresProliferationStore store = new(db);

            ScenarioResult? missing = await store.GetResultAsync("does-not-exist");
            missing.Should().BeNull();

            ScenarioResult? r1 = await store.GetResultAsync("res-1");
            r1.Should().NotBeNull();
            r1!.IsSuccess.Should().BeFalse();
            r1.MatchesExpectation.Should().BeFalse();
            r1.ActualBehavior.Should().Be("rejected");
            r1.OutputFacts.Should().NotBeNull();
            r1.OutputFacts!.Value.GetProperty("decision").GetString().Should().Be("reject");
            r1.Errors.Should().Equal("err1", "err2");
            r1.Duration.Should().Be(TimeSpan.FromMilliseconds(125));
            r1.ExecutedAt.Should().Be(execTime);

            ScenarioResult? r2 = await store.GetResultAsync("res-2");
            r2.Should().NotBeNull();
            r2!.OutputFacts.Should().BeNull();
            r2.Errors.Should().BeEmpty();

            // Update existing result
            await store.SaveResultAsync(new ScenarioResult
            {
                ScenarioId = "res-1",
                IsSuccess = true,
                MatchesExpectation = true,
                ActualBehavior = "approved-on-retry",
                OutputFacts = null,
                Errors = [],
                Duration = TimeSpan.FromMilliseconds(55),
                ExecutedAt = execTime.AddMinutes(1)
            });

            ScenarioResult? updated = await store.GetResultAsync("res-1");
            updated.Should().NotBeNull();
            updated!.IsSuccess.Should().BeTrue();
            updated.MatchesExpectation.Should().BeTrue();
            updated.ActualBehavior.Should().Be("approved-on-retry");
            updated.OutputFacts.Should().BeNull();
            updated.Errors.Should().BeEmpty();
            updated.Duration.Should().Be(TimeSpan.FromMilliseconds(55));

            // GetResultsByWorkflowAsync filters by seedRuleCode
            IReadOnlyList<ScenarioResult> wf1Results = await store.GetResultsByWorkflowAsync("WF_1");
            wf1Results.Should().ContainSingle(r => r.ScenarioId == "res-1");

            IReadOnlyList<ScenarioResult> wf2Results = await store.GetResultsByWorkflowAsync("WF_2");
            wf2Results.Should().ContainSingle(r => r.ScenarioId == "res-2");

            IReadOnlyList<ScenarioResult> noneResults = await store.GetResultsByWorkflowAsync("WF_NONE");
            noneResults.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task UpdateStatusAsync_And_GetStatsAsync_HandleEmptyAndFilteredAndAll()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;

        await using (ProliferationDbContext db = CreateContext())
        {
            PostgresProliferationStore store = new(db);

            // Empty stats (total == 0 -> maxDepth == 0)
            ProliferationStats emptyStats = await store.GetStatsAsync();
            emptyStats.TotalScenarios.Should().Be(0);
            emptyStats.MaxDepthReached.Should().Be(0);
            emptyStats.BySeedRule.Should().BeEmpty();

            await store.SaveScenariosAsync(
            [
                new NeuronScenario
                {
                    Id = "st-1",
                    SeedRuleCode = "SEED_1",
                    ScenarioName = "N1",
                    ProliferationReason = "R",
                    GenerationDepth = 1,
                    Status = ScenarioStatus.Pending,
                    CreatedAt = now
                },
                new NeuronScenario
                {
                    Id = "st-2",
                    SeedRuleCode = "SEED_1",
                    ScenarioName = "N2",
                    ProliferationReason = "R",
                    GenerationDepth = 3,
                    Status = ScenarioStatus.Failed,
                    CreatedAt = now
                },
                new NeuronScenario
                {
                    Id = "st-3",
                    SeedRuleCode = "SEED_2",
                    ScenarioName = "N3",
                    ProliferationReason = "R",
                    GenerationDepth = 2,
                    Status = ScenarioStatus.Pending,
                    CreatedAt = now
                }
            ]);

            // Update status of st-1 to Passed via ExecuteUpdateAsync
            await store.UpdateStatusAsync("st-1", ScenarioStatus.Passed);
        }

        await using (ProliferationDbContext db = CreateContext())
        {
            PostgresProliferationStore store = new(db);

            ProliferationStats allStats = await store.GetStatsAsync();
            allStats.TotalScenarios.Should().Be(3);
            allStats.Passed.Should().Be(1);
            allStats.Failed.Should().Be(1);
            allStats.Pending.Should().Be(1);
            allStats.MaxDepthReached.Should().Be(3);
            allStats.BySeedRule.Should().ContainKey("SEED_1").WhoseValue.Should().Be(2);
            allStats.BySeedRule.Should().ContainKey("SEED_2").WhoseValue.Should().Be(1);

            ProliferationStats seed1Stats = await store.GetStatsAsync("SEED_1");
            seed1Stats.TotalScenarios.Should().Be(2);
            seed1Stats.Passed.Should().Be(1);
            seed1Stats.Failed.Should().Be(1);
            seed1Stats.Pending.Should().Be(0);
            seed1Stats.MaxDepthReached.Should().Be(3);

            ProliferationStats unknownSeedStats = await store.GetStatsAsync("UNKNOWN");
            unknownSeedStats.TotalScenarios.Should().Be(0);
            unknownSeedStats.MaxDepthReached.Should().Be(0);
        }
    }

    [Fact]
    public async Task ToModel_And_ToResultModel_HandleEmptyOrNullJsonFields()
    {
        await using (ProliferationDbContext db = CreateContext())
        {
            db.NeuronScenarios.Add(new NeuronScenarioEntity
            {
                Id = "raw-1",
                SeedRuleCode = "RAW_SEED",
                ScenarioName = "Raw empty facts",
                ProliferationReason = "Direct insert",
                InputFactsJson = "   ",
                Status = ScenarioStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow
            });

            db.ScenarioResults.Add(new ScenarioResultEntity
            {
                ScenarioId = "raw-1",
                IsSuccess = true,
                MatchesExpectation = true,
                OutputFactsJson = "   ",
                ErrorsJson = "",
                DurationMs = 10,
                ExecutedAt = DateTimeOffset.UtcNow
            });

            db.ScenarioResults.Add(new ScenarioResultEntity
            {
                ScenarioId = "raw-2",
                IsSuccess = false,
                MatchesExpectation = false,
                OutputFactsJson = null,
                ErrorsJson = "null",
                DurationMs = 5,
                ExecutedAt = DateTimeOffset.UtcNow
            });

            await db.SaveChangesAsync();
        }

        await using (ProliferationDbContext db = CreateContext())
        {
            PostgresProliferationStore store = new(db);

            IReadOnlyList<NeuronScenario> scenarios = await store.GetScenariosBySeedAsync("RAW_SEED");
            scenarios.Should().ContainSingle();
            scenarios[0].InputFacts.ValueKind.Should().Be(JsonValueKind.Undefined);

            ScenarioResult? r1 = await store.GetResultAsync("raw-1");
            r1.Should().NotBeNull();
            r1!.OutputFacts.Should().BeNull();
            r1.Errors.Should().BeEmpty();

            ScenarioResult? r2 = await store.GetResultAsync("raw-2");
            r2.Should().NotBeNull();
            r2!.Errors.Should().BeEmpty();
        }
    }

    [Fact]
    public void Entities_DefaultPropertyValues_AreInitialized()
    {
        NeuronScenarioEntity scenario = new();
        scenario.Id.Should().BeEmpty();
        scenario.SeedRuleCode.Should().BeEmpty();
        scenario.ScenarioName.Should().BeEmpty();
        scenario.ProliferationReason.Should().BeEmpty();
        scenario.InputFactsJson.Should().Be("{}");
        scenario.TenantId.Should().BeNull();

        RuleLineageEntity lineage = new();
        lineage.ScenarioId.Should().BeEmpty();
        lineage.SeedRuleCode.Should().BeEmpty();
        lineage.Reason.Should().BeEmpty();
        lineage.ParentScenarioId.Should().BeNull();

        ScenarioResultEntity result = new();
        result.ScenarioId.Should().BeEmpty();
        result.ErrorsJson.Should().Be("[]");
        result.ActualBehavior.Should().BeNull();
        result.OutputFactsJson.Should().BeNull();
    }

    [Fact]
    public void AddMProliferationPostgres_ReplacesInMemoryStoreWithPostgresStore()
    {
        ServiceCollection services = new();
        services.AddSingleton<IProliferationStore, InMemoryProliferationStore>();

        IServiceCollection returned = services.AddMProliferationPostgres("Host=localhost;Port=5432;Database=test_db;Username=postgres;Password=postgres");

        returned.Should().BeSameAs(services);

        ServiceDescriptor? storeDescriptor = services.SingleOrDefault(d => d.ServiceType == typeof(IProliferationStore));
        storeDescriptor.Should().NotBeNull();
        storeDescriptor!.Lifetime.Should().Be(ServiceLifetime.Scoped);
        storeDescriptor.ImplementationType.Should().Be(typeof(PostgresProliferationStore));

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        IProliferationStore store = scope.ServiceProvider.GetRequiredService<IProliferationStore>();
        store.Should().BeOfType<PostgresProliferationStore>();

        ProliferationDbContext ctx = scope.ServiceProvider.GetRequiredService<ProliferationDbContext>();
        ctx.Should().NotBeNull();
    }
}
