using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Core.Abstractions.Interfaces;
using Muonroi.Core.Abstractions.SeedWorks;
using Muonroi.RuleEngine.Abstractions.Rules;
using Muonroi.RuleEngine.Runtime.Rules;
using NSubstitute;

namespace Muonroi.RuleEngine.EntityFrameworkCore.Tests;

public sealed class PostgresRuleSetAuditStoreTests
{
    private static RuleEngineDbContext CreateContext()
    {
        DbContextOptions<RuleEngineDbContext> options = new DbContextOptionsBuilder<RuleEngineDbContext>()
            .UseInMemoryDatabase($"audit-store-{Guid.NewGuid():N}")
            .Options;
        return new RuleEngineDbContext(options);
    }

    private static ISystemExecutionContextAccessor CreateContextAccessor(string? tenantId)
    {
        ISystemExecutionContext ctx = Substitute.For<ISystemExecutionContext>();
        ctx.TenantId.Returns(tenantId);
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        accessor.Get().Returns(ctx);
        return accessor;
    }

    [Fact]
    public async Task AppendAsync_NullEntry_ThrowsMArgumentException()
    {
        await using RuleEngineDbContext db = CreateContext();
        IRuleSetAuditSigner signer = RsaRuleSetAuditSigner.CreateEphemeral("k1");
        IMJsonSerializeService serializer = new MJsonSerializeService();
        PostgresRuleSetAuditStore store = new(db, signer, serializer);

        await FluentActions.Awaiting(() => store.AppendAsync(null!))
            .Should().ThrowAsync<MArgumentException>();
    }

    [Fact]
    public async Task AppendAsync_WithExplicitValues_TrimsSignsAndPersists()
    {
        await using RuleEngineDbContext db = CreateContext();
        IRuleSetAuditSigner signer = RsaRuleSetAuditSigner.CreateEphemeral("key-42");
        IMJsonSerializeService serializer = new MJsonSerializeService();
        PostgresRuleSetAuditStore store = new(db, signer, serializer, CreateContextAccessor("ctx-tenant"));

        DateTimeOffset ts = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        await store.AppendAsync(new RuleSetAuditEntry
        {
            TenantId = "  tenant-explicit  ",
            WorkflowName = "  billing  ",
            TargetTenantId = "  target-t  ",
            Version = 7,
            Action = "  Approve  ",
            Actor = "  alice  ",
            Detail = "Approved v7",
            TimestampUtc = ts
        });

        RuleSetAuditRecord saved = await db.RuleSetAudits.SingleAsync();
        saved.TenantId.Should().Be("tenant-explicit");
        saved.WorkflowName.Should().Be("billing");
        saved.TargetTenantId.Should().Be("target-t");
        saved.Version.Should().Be(7);
        saved.EventType.Should().Be("Approve");
        saved.Actor.Should().Be("alice");
        saved.Detail.Should().Be("Approved v7");
        saved.OccurredAt.Should().Be(ts);
        saved.ContentHash.Should().NotBeNullOrWhiteSpace();
        saved.Signature.Should().NotBeNullOrWhiteSpace();
        saved.SignatureAlgorithm.Should().Be(signer.SignatureAlgorithm);
        saved.SignatureKeyId.Should().Be("key-42");
    }

    [Fact]
    public async Task AppendAsync_WithMissingOptionalFields_AppliesDefaults()
    {
        await using RuleEngineDbContext db = CreateContext();
        IRuleSetAuditSigner signer = RsaRuleSetAuditSigner.CreateEphemeral("k2");
        IMJsonSerializeService serializer = new MJsonSerializeService();
        PostgresRuleSetAuditStore store = new(db, signer, serializer, CreateContextAccessor("  "));

        await store.AppendAsync(new RuleSetAuditEntry
        {
            TenantId = "",
            WorkflowName = null!,
            TargetTenantId = "   ",
            Action = "",
            Actor = "   ",
            Detail = "   ",
            TimestampUtc = default
        });

        RuleSetAuditRecord saved = await db.RuleSetAudits.SingleAsync();
        saved.TenantId.Should().Be("default");
        saved.WorkflowName.Should().BeEmpty();
        saved.TargetTenantId.Should().BeNull();
        saved.EventType.Should().Be("unknown");
        saved.Actor.Should().Be("system");
        saved.Detail.Should().BeNull();
        saved.OccurredAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task QueryAsync_FiltersByTenantWorkflowAndClampsPagination()
    {
        await using RuleEngineDbContext db = CreateContext();
        IRuleSetAuditSigner signer = RsaRuleSetAuditSigner.CreateEphemeral("k3");
        IMJsonSerializeService serializer = new MJsonSerializeService();
        PostgresRuleSetAuditStore storeT1 = new(db, signer, serializer, CreateContextAccessor("tenant-1"));
        PostgresRuleSetAuditStore storeT2 = new(db, signer, serializer, CreateContextAccessor("tenant-2"));

        DateTimeOffset t0 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        await storeT1.AppendAsync(new RuleSetAuditEntry { TenantId = "", WorkflowName = "wf-a", Action = "A1", TimestampUtc = t0 });
        await storeT1.AppendAsync(new RuleSetAuditEntry { TenantId = "", WorkflowName = "wf-a", Action = "A2", TimestampUtc = t0.AddMinutes(1), Detail = "d2", Version = 2 });
        await storeT1.AppendAsync(new RuleSetAuditEntry { TenantId = "", WorkflowName = "wf-b", Action = "B1", TimestampUtc = t0.AddMinutes(2) });
        await storeT2.AppendAsync(new RuleSetAuditEntry { TenantId = "", WorkflowName = "wf-a", Action = "T2", TimestampUtc = t0.AddMinutes(3) });

        // Clamp page < 1 and pageSize > 500
        RuleSetAuditPage allT1 = await storeT1.QueryAsync(workflowName: null, page: 0, pageSize: 1000);
        allT1.Page.Should().Be(1);
        allT1.PageSize.Should().Be(500);
        allT1.TotalCount.Should().Be(3);
        allT1.Items.Select(x => x.Action).Should().Equal("B1", "A2", "A1");

        // Filter by workflowName (trimmed) and clamp pageSize < 1
        RuleSetAuditPage filteredPage1 = await storeT1.QueryAsync(workflowName: "  wf-a  ", page: 1, pageSize: 0);
        filteredPage1.Page.Should().Be(1);
        filteredPage1.PageSize.Should().Be(1);
        filteredPage1.TotalCount.Should().Be(2);
        filteredPage1.Items.Should().ContainSingle();
        filteredPage1.Items[0].Action.Should().Be("A2");
        filteredPage1.Items[0].Version.Should().Be(2);
        filteredPage1.Items[0].Detail.Should().Be("d2");
        filteredPage1.Items[0].Id.Should().HaveLength(32);

        // Tenant 2 isolation
        RuleSetAuditPage t2Page = await storeT2.QueryAsync();
        t2Page.TotalCount.Should().Be(1);
        t2Page.Items[0].Action.Should().Be("T2");
    }
}
