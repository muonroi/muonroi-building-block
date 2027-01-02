using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Aspect 2 — Step 3 tests for tree-scoped access (<c>user -&gt; [group -&gt;] granted root -&gt; descendants</c>)
/// discovered from both EF Core <see cref="Microsoft.EntityFrameworkCore.Metadata.IModel"/> self-referencing FKs
/// and read-only database schema FK introspection (<c>PRAGMA foreign_key_list</c>) when EF Core exposes no FKs.
/// </summary>
public sealed class TreeScopedMembershipTests
{
    private static string CreateTempSqlitePath(string prefix)
        => Path.Combine(Path.GetTempPath(), $"msec_{prefix}_{Guid.NewGuid():N}.db");

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort temp SQLite cleanup on Windows.
        }
    }

    [Fact]
    public async Task EfCoreModel_TreeScopedGroupGrant_DiscoversVictimSubtreeMinusAttackerSubtreeAndChildRows()
    {
        string dbPath = CreateTempSqlitePath("tree_ef");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            ServiceCollection services = new();
            services.AddDbContext<TreeEfDbContext>(opt => opt.UseSqlite(connStr));
            await using ServiceProvider sp = services.BuildServiceProvider();

            await using (AsyncServiceScope initScope = sp.CreateAsyncScope())
            {
                TreeEfDbContext db = initScope.ServiceProvider.GetRequiredService<TreeEfDbContext>();
                await db.Database.EnsureCreatedAsync();

                // Tree structure:
                //   Root(1)
                //     ├── VictimBranch(10)          [granted to VictimGroup(1)]
                //     │     ├── VictimChild(11)
                //     │     │     └── VictimLeaf(12)
                //     │     └── SharedSubBranch(13)  [ALSO granted to AttackerGroup(2) -> must be excluded!]
                //     │           └── SharedLeaf(14) [descendant of SharedSubBranch -> must be excluded!]
                //     └── AttackerBranch(20)         [granted to AttackerGroup(2) -> must be excluded!]
                //           └── AttackerChild(21)
                db.Nodes.AddRange(
                    new CmsNode { Id = 1, ParentId = null, Title = "Site Root" },
                    new CmsNode { Id = 10, ParentId = 1, Title = "Victim Section" },
                    new CmsNode { Id = 11, ParentId = 10, Title = "Victim Private Draft" },
                    new CmsNode { Id = 12, ParentId = 11, Title = "Victim Deep Leaf" },
                    new CmsNode { Id = 13, ParentId = 10, Title = "Shared Branch" },
                    new CmsNode { Id = 14, ParentId = 13, Title = "Shared Leaf" },
                    new CmsNode { Id = 20, ParentId = 1, Title = "Attacker Section" },
                    new CmsNode { Id = 21, ParentId = 20, Title = "Attacker Child" });

                db.Users.AddRange(
                    new CmsUser { Id = 101, UserName = "victim-editor", Email = "victim@cms.test", PasswordHash = "h1" },
                    new CmsUser { Id = 202, UserName = "attacker-editor", Email = "attacker@cms.test", PasswordHash = "h2" });

                db.Groups.AddRange(
                    new CmsUserGroup { Id = 1, Name = "Editors-A", StartNodeId = 10 },
                    new CmsUserGroup { Id = 2, Name = "Editors-B", StartNodeId = 20 },
                    new CmsUserGroup { Id = 3, Name = "Shared-Sub", StartNodeId = 13 });

                db.UserGroupLinks.AddRange(
                    new CmsUserToGroup { Id = 1, UserId = 101, GroupId = 1 },
                    new CmsUserToGroup { Id = 2, UserId = 202, GroupId = 2 },
                    new CmsUserToGroup { Id = 3, UserId = 202, GroupId = 3 });

                db.MediaAssets.AddRange(
                    new CmsMediaAsset { Id = 501, NodeId = 12, FileName = "victim-confidential.pdf" },
                    new CmsMediaAsset { Id = 502, NodeId = 14, FileName = "shared-brochure.pdf" },
                    new CmsMediaAsset { Id = 503, NodeId = 21, FileName = "attacker-logo.png" });

                await db.SaveChangesAsync();
            }

            SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(sp);
            resolver.HasTreeScopedMemberships.Should().BeTrue();
            resolver.GetAllTreeScopedMemberships().Should().Contain(c =>
                c.DiscoverySource == "EfCoreModel"
                && c.GrantKind == TreeScopedGrantKind.UserGroupColumnToNode
                && c.TreeNodeTableName == "CmsNode");

            IReadOnlyList<MembershipTargetRowSample> samples = await resolver.ReadVictimOnlyMembershipRowsAsync(
                sp,
                victimIdentityTokens: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "101" },
                attackerIdentityTokens: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "202" },
                maxRowsPerTable: 10);

            List<string> nodeIds = samples
                .Where(static s => string.Equals(s.MembershipTable.TableInfo.TableName, "CmsNode", StringComparison.OrdinalIgnoreCase))
                .Select(static s => s.PrimaryKeyValue)
                .ToList();

            nodeIds.Should().Contain(["10", "11", "12"]);
            nodeIds.Should().NotContain("1", "ungranted root must not be included");
            nodeIds.Should().NotContain("13", "shared sub-branch accessible to attacker must be subtracted");
            nodeIds.Should().NotContain("14", "descendant of shared sub-branch must be subtracted");
            nodeIds.Should().NotContain("20", "attacker branch must not be included");
            nodeIds.Should().NotContain("21", "attacker child must not be included");

            List<string> mediaIds = samples
                .Where(static s => string.Equals(s.MembershipTable.TableInfo.TableName, "CmsMediaAsset", StringComparison.OrdinalIgnoreCase))
                .Select(static s => s.PrimaryKeyValue)
                .ToList();

            mediaIds.Should().ContainSingle().Which.Should().Be("501");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task DbSchemaFkFallback_RawSqliteWithoutEfModel_DiscoversTreeScopedVictimDescendantRows()
    {
        string dbPath = CreateTempSqlitePath("tree_raw_sqlite");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            await using SqliteConnection conn = new(connStr);
            await conn.OpenAsync();

            // Pure raw SQLite schema with foreign keys and ZERO EF Core DbContext/IModel!
            await using (SqliteCommand ddl = conn.CreateCommand())
            {
                ddl.CommandText =
                    """
                    PRAGMA foreign_keys = ON;

                    CREATE TABLE AccountUser (
                        Id INTEGER PRIMARY KEY,
                        Email TEXT NOT NULL,
                        PasswordHash TEXT NOT NULL
                    );

                    CREATE TABLE FolderNode (
                        Id INTEGER PRIMARY KEY,
                        ParentFolderId INTEGER NULL REFERENCES FolderNode(Id),
                        Name TEXT NOT NULL
                    );

                    CREATE TABLE AccessGroup (
                        Id INTEGER PRIMARY KEY,
                        Title TEXT NOT NULL,
                        StartFolderId INTEGER NOT NULL REFERENCES FolderNode(Id)
                    );

                    CREATE TABLE AccountUserGroup (
                        AccountUserId INTEGER NOT NULL REFERENCES AccountUser(Id),
                        AccessGroupId INTEGER NOT NULL REFERENCES AccessGroup(Id),
                        PRIMARY KEY (AccountUserId, AccessGroupId)
                    );

                    CREATE TABLE VaultDocument (
                        Id INTEGER PRIMARY KEY,
                        FolderNodeId INTEGER NOT NULL REFERENCES FolderNode(Id),
                        SecretLabel TEXT NOT NULL
                    );

                    INSERT INTO FolderNode (Id, ParentFolderId, Name) VALUES
                        (1, NULL, 'Workspace'),
                        (100, 1, 'Finance Root'),
                        (101, 100, 'Payroll 2026'),
                        (102, 101, 'Executive Bonuses'),
                        (200, 1, 'Marketing Root'),
                        (201, 200, 'Public Flyers');

                    INSERT INTO AccountUser (Id, Email, PasswordHash) VALUES
                        (1, 'alice.finance@corp.test', 'hash-alice'),
                        (2, 'bob.marketing@corp.test', 'hash-bob');

                    INSERT INTO AccessGroup (Id, Title, StartFolderId) VALUES
                        (10, 'Finance', 100),
                        (20, 'Marketing', 200);

                    INSERT INTO AccountUserGroup (AccountUserId, AccessGroupId) VALUES
                        (1, 10),
                        (2, 20);

                    INSERT INTO VaultDocument (Id, FolderNodeId, SecretLabel) VALUES
                        (9001, 102, 'CEO-Comp-2026'),
                        (9002, 201, 'Q4-Banner');
                    """;
                await ddl.ExecuteNonQueryAsync();
            }

            // Resolver built with NO EF Core model at all (services = null).
            SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(services: null);
            resolver.HasModelMetadata.Should().BeFalse();

            IReadOnlyList<MembershipTargetRowSample> samples = await resolver.ReadVictimOnlyTreeScopedRowsFromConnectionAsync(
                conn,
                victimIdentityTokens: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "alice.finance@corp.test" },
                attackerIdentityTokens: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bob.marketing@corp.test" },
                userTableHints: null,
                maxRowsPerTable: 10);

            List<string> folderIds = samples
                .Where(static s => string.Equals(s.MembershipTable.TableInfo.TableName, "FolderNode", StringComparison.OrdinalIgnoreCase))
                .Select(static s => s.PrimaryKeyValue)
                .ToList();

            folderIds.Should().Contain(["100", "101", "102"]);
            folderIds.Should().NotContain(["1", "200", "201"]);

            List<string> docIds = samples
                .Where(static s => string.Equals(s.MembershipTable.TableInfo.TableName, "VaultDocument", StringComparison.OrdinalIgnoreCase))
                .Select(static s => s.PrimaryKeyValue)
                .ToList();

            docIds.Should().ContainSingle().Which.Should().Be("9001");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public void EvaluateLaw1UnauthorizedMutation_DeleteWithRowDeletedFalseAndEmptyChangedColumns_NeverEmitsCritical()
    {
        // Reproduces flaky MSEC303 Critical on DELETE where RowDeleted=False and ChangedColumns=[]
        // (RowChanged was true solely because RowCreated=True between snapshots).
        FlowDataDelta delta = new(
            CanObserveDb: true,
            ObservationSource: "EfCoreDb",
            RowChanged: true,
            RowDeleted: false,
            RowCreated: true,
            ChangedColumns: [],
            PeerSqlWriteCount: 0,
            PeerSqlWriteTables: [],
            PeerSqlMutationIds: []);

        FlowEntityRowSnapshot victimSnapshot = new(
            Found: true,
            ObservationSource: "EfCoreDb",
            TableName: "AppUserChapterRating",
            EntityTypeName: "AppUserChapterRating",
            KeyValue: "42",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "42",
                ["AppUserId"] = "1"
            });

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: true,
            delta: delta,
            readBackConfirmedMutation: false,
            targetEntityId: "42",
            ownerSnapshot: victimSnapshot,
            isCrossTenantCheck: false,
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: true,
            victimUserId: "1",
            attackerUserId: "2",
            isDeleteRequest: true);

        result.Verdict.Should().Be("NotEvaluated");
        result.Reason.Should().Be("AttackSucceededNoDbStateChange");
        result.RecommendedSeverity.Should().Be(Muonroi.Core.Abstractions.SecurityTesting.MSecuritySeverity.Info);
    }

    [Fact]
    public void Msec001_OpenApiSpecificationDocument_RecognizedAndNotTreatedAsSubstantiveBusinessData()
    {
        const string openApi3 = """{"openapi":"3.0.1","info":{"title":"Management API","version":"1.0"},"paths":{"/api/v1/ping":{"get":{}}}}""";
        const string swagger2 = """{"swagger":"2.0","info":{"title":"Legacy API","version":"1.0"},"paths":{"/api/ping":{"get":{}}}}""";
        const string realBusinessData = """{"employees":[{"name":"Alice","salary":180000}]}""";

        SecurityAuditOrchestrator.IsOpenApiSpecificationDocument(openApi3).Should().BeTrue();
        SecurityAuditOrchestrator.IsOpenApiSpecificationDocument(swagger2).Should().BeTrue();
        SecurityAuditOrchestrator.IsOpenApiSpecificationDocument(realBusinessData).Should().BeFalse();

        SecurityAuditOrchestrator.HasRuntimeAnonymousSubstantiveData("application/json", openApi3).Should().BeFalse();
        SecurityAuditOrchestrator.HasRuntimeAnonymousSubstantiveData(null, openApi3).Should().BeFalse();
        SecurityAuditOrchestrator.HasRuntimeAnonymousSubstantiveData("application/json", swagger2).Should().BeFalse();
        SecurityAuditOrchestrator.HasRuntimeAnonymousSubstantiveData("application/json", realBusinessData).Should().BeTrue();
    }

    private sealed class CmsUser
    {
        public int Id { get; set; }

        public string UserName { get; set; } = string.Empty;

        public string Email { get; set; } = string.Empty;

        public string PasswordHash { get; set; } = string.Empty;
    }

    private sealed class CmsNode
    {
        public int Id { get; set; }

        public int? ParentId { get; set; }

        public string Title { get; set; } = string.Empty;

        public CmsNode? Parent { get; set; }
    }

    private sealed class CmsUserGroup
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public int StartNodeId { get; set; }

        public CmsNode? StartNode { get; set; }
    }

    private sealed class CmsUserToGroup
    {
        public int Id { get; set; }

        public int UserId { get; set; }

        public int GroupId { get; set; }

        public CmsUser? User { get; set; }

        public CmsUserGroup? Group { get; set; }
    }

    private sealed class CmsMediaAsset
    {
        public int Id { get; set; }

        public int NodeId { get; set; }

        public string FileName { get; set; } = string.Empty;

        public CmsNode? Node { get; set; }
    }

    private sealed class TreeEfDbContext(DbContextOptions<TreeEfDbContext> options) : DbContext(options)
    {
        public DbSet<CmsUser> Users => Set<CmsUser>();

        public DbSet<CmsNode> Nodes => Set<CmsNode>();

        public DbSet<CmsUserGroup> Groups => Set<CmsUserGroup>();

        public DbSet<CmsUserToGroup> UserGroupLinks => Set<CmsUserToGroup>();

        public DbSet<CmsMediaAsset> MediaAssets => Set<CmsMediaAsset>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<CmsUser>().ToTable("CmsUser");
            modelBuilder.Entity<CmsNode>().ToTable("CmsNode")
                .HasOne(n => n.Parent).WithMany().HasForeignKey(n => n.ParentId);
            modelBuilder.Entity<CmsUserGroup>().ToTable("CmsUserGroup")
                .HasOne(g => g.StartNode).WithMany().HasForeignKey(g => g.StartNodeId);
            modelBuilder.Entity<CmsUserToGroup>().ToTable("CmsUserToGroup")
                .HasOne(l => l.User).WithMany().HasForeignKey(l => l.UserId);
            modelBuilder.Entity<CmsUserToGroup>()
                .HasOne(l => l.Group).WithMany().HasForeignKey(l => l.GroupId);
            modelBuilder.Entity<CmsMediaAsset>().ToTable("CmsMediaAsset")
                .HasOne(m => m.Node).WithMany().HasForeignKey(m => m.NodeId);
        }
    }
}
