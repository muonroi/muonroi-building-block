using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.RuleEngine.Abstractions.Rules;

namespace Muonroi.RuleEngine.EntityFrameworkCore.Tests;

public sealed class RuleEngineDbContextTests
{
    private static RuleEngineDbContext CreateInMemoryContext()
    {
        DbContextOptions<RuleEngineDbContext> options = new DbContextOptionsBuilder<RuleEngineDbContext>()
            .UseInMemoryDatabase($"rule-engine-dbctx-{Guid.NewGuid():N}")
            .Options;
        return new RuleEngineDbContext(options);
    }

    [Fact]
    public void DbContextFactory_UsesDefaultConnectionString_WhenEnvVarNotSet()
    {
        string? original = Environment.GetEnvironmentVariable("MUONROI_RULEDB_CONNECTION");
        try
        {
            Environment.SetEnvironmentVariable("MUONROI_RULEDB_CONNECTION", null);
            RuleEngineDbContextFactory factory = new();
            using RuleEngineDbContext db = factory.CreateDbContext([]);
            db.Should().NotBeNull();
            db.Database.GetConnectionString().Should().Contain("Database=muonroi_rules");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUONROI_RULEDB_CONNECTION", original);
        }
    }

    [Fact]
    public void DbContextFactory_UsesEnvVarConnectionString_WhenSet()
    {
        string? original = Environment.GetEnvironmentVariable("MUONROI_RULEDB_CONNECTION");
        const string customConn = "Host=custom-host;Database=custom_rules;Username=u;Password=p";
        try
        {
            Environment.SetEnvironmentVariable("MUONROI_RULEDB_CONNECTION", customConn);
            RuleEngineDbContextFactory factory = new();
            using RuleEngineDbContext db = factory.CreateDbContext([]);
            db.Should().NotBeNull();
            db.Database.GetConnectionString().Should().Be(customConn);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUONROI_RULEDB_CONNECTION", original);
        }
    }

    [Fact]
    public void DbSets_AreAllAccessible()
    {
        using RuleEngineDbContext db = CreateInMemoryContext();

        db.RuleSets.Should().NotBeNull();
        db.CanaryRollouts.Should().NotBeNull();
        db.RuleSetAudits.Should().NotBeNull();
        db.TenantRuleAssignments.Should().NotBeNull();
        db.TenantQuotaOverrides.Should().NotBeNull();
        db.PdfTemplates.Should().NotBeNull();
        db.PdfTemplateVersions.Should().NotBeNull();
        db.PdfTemplateApprovals.Should().NotBeNull();
        db.Requirements.Should().NotBeNull();
        db.RuleLinks.Should().NotBeNull();
        db.TestLinks.Should().NotBeNull();
        db.DryRunExamples.Should().NotBeNull();
        db.CopilotDraftProvenance.Should().NotBeNull();
        db.IngestedSourceDocuments.Should().NotBeNull();
        db.OutboundSyncJobs.Should().NotBeNull();
    }

    [Theory]
    [InlineData(RuleSetStatus.Draft, RuleSetStatus.PendingApproval)]
    [InlineData(RuleSetStatus.Draft, RuleSetStatus.Active)]
    [InlineData(RuleSetStatus.PendingApproval, RuleSetStatus.Approved)]
    [InlineData(RuleSetStatus.PendingApproval, RuleSetStatus.Draft)]
    [InlineData(RuleSetStatus.Approved, RuleSetStatus.Active)]
    [InlineData(RuleSetStatus.Active, RuleSetStatus.Superseded)]
    [InlineData(RuleSetStatus.Draft, RuleSetStatus.Rejected)]
    public async Task SaveChangesAsync_RuleSet_AllowsValidStatusTransitions(RuleSetStatus from, RuleSetStatus to)
    {
        await using RuleEngineDbContext db = CreateInMemoryContext();
        RuleSetRecord record = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            WorkflowName = "wf",
            Version = 1,
            Json = "{\"rules\":[]}",
            Status = from
        };
        db.RuleSets.Add(record);
        await db.SaveChangesAsync();

        record.Status = to;
        record.UpdatedAt = DateTimeOffset.UtcNow;
        int saved = await db.SaveChangesAsync();

        saved.Should().Be(1);
        record.Status.Should().Be(to);
    }

    [Theory]
    [InlineData(RuleSetStatus.Draft, RuleSetStatus.Approved)]
    [InlineData(RuleSetStatus.Draft, RuleSetStatus.Superseded)]
    [InlineData(RuleSetStatus.Active, RuleSetStatus.Draft)]
    [InlineData(RuleSetStatus.Active, RuleSetStatus.PendingApproval)]
    [InlineData(RuleSetStatus.Superseded, RuleSetStatus.Active)]
    [InlineData(RuleSetStatus.Rejected, RuleSetStatus.Active)]
    [InlineData(RuleSetStatus.Rejected, RuleSetStatus.PendingApproval)]
    public async Task SaveChangesAsync_RuleSet_RejectsInvalidStatusTransitions(RuleSetStatus from, RuleSetStatus to)
    {
        await using RuleEngineDbContext db = CreateInMemoryContext();
        RuleSetRecord record = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            WorkflowName = "wf",
            Version = 1,
            Json = "{\"rules\":[]}",
            Status = from
        };
        db.RuleSets.Add(record);
        await db.SaveChangesAsync();

        record.Status = to;
        Func<Task> act = () => db.SaveChangesAsync();

        await act.Should().ThrowAsync<MInternalException>()
            .WithMessage($"*Invalid status transition from '{from}' to '{to}'*");
    }

    [Theory]
    [InlineData(RuleSetStatus.PendingApproval)]
    [InlineData(RuleSetStatus.Approved)]
    [InlineData(RuleSetStatus.Active)]
    [InlineData(RuleSetStatus.Superseded)]
    public async Task SaveChangesAsync_RuleSet_RejectsJsonMutation_WhenPublished(RuleSetStatus status)
    {
        await using RuleEngineDbContext db = CreateInMemoryContext();
        RuleSetRecord record = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            WorkflowName = "wf",
            Version = 1,
            Json = "{\"v\":1}",
            Status = status
        };
        db.RuleSets.Add(record);
        await db.SaveChangesAsync();

        record.Json = "{\"v\":2}";
        Func<Task> act = () => db.SaveChangesAsync();

        await act.Should().ThrowAsync<MInternalException>()
            .WithMessage($"*Cannot modify Json of ruleset version with status '{status}'*");
    }

    [Theory]
    [InlineData(RuleSetStatus.Draft)]
    [InlineData(RuleSetStatus.Rejected)]
    public async Task SaveChangesAsync_RuleSet_AllowsJsonMutation_WhenDraftOrRejected(RuleSetStatus status)
    {
        await using RuleEngineDbContext db = CreateInMemoryContext();
        RuleSetRecord record = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            WorkflowName = "wf",
            Version = 1,
            Json = "{\"v\":1}",
            Status = status
        };
        db.RuleSets.Add(record);
        await db.SaveChangesAsync();

        record.Json = "{\"v\":2}";
        int saved = await db.SaveChangesAsync();

        saved.Should().Be(1);
    }

    [Fact]
    public async Task SaveChangesAsync_RuleSet_AllowsNonJsonMutationWithSameStatus_WhenPublished()
    {
        await using RuleEngineDbContext db = CreateInMemoryContext();
        RuleSetRecord record = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            WorkflowName = "wf",
            Version = 1,
            Json = "{\"v\":1}",
            Status = RuleSetStatus.Active
        };
        db.RuleSets.Add(record);
        await db.SaveChangesAsync();

        record.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(1);
        int saved = await db.SaveChangesAsync();

        saved.Should().Be(1);
    }

    [Theory]
    [InlineData(PdfTemplateStatus.Draft, PdfTemplateStatus.PendingApproval)]
    [InlineData(PdfTemplateStatus.Draft, PdfTemplateStatus.Active)]
    [InlineData(PdfTemplateStatus.PendingApproval, PdfTemplateStatus.Approved)]
    [InlineData(PdfTemplateStatus.PendingApproval, PdfTemplateStatus.Draft)]
    [InlineData(PdfTemplateStatus.Approved, PdfTemplateStatus.Active)]
    [InlineData(PdfTemplateStatus.Active, PdfTemplateStatus.Superseded)]
    public async Task SaveChangesAsync_PdfTemplateVersion_AllowsValidStatusTransitions(
        PdfTemplateStatus from,
        PdfTemplateStatus to)
    {
        await using RuleEngineDbContext db = CreateInMemoryContext();
        PdfTemplateVersionRecord version = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            TemplateId = "tpl-1",
            Version = 1,
            ContentJson = "<html>v1</html>",
            Status = from
        };
        db.PdfTemplateVersions.Add(version);
        await db.SaveChangesAsync();

        version.Status = to;
        int saved = await db.SaveChangesAsync();

        saved.Should().Be(1);
        version.Status.Should().Be(to);
    }

    [Theory]
    [InlineData(PdfTemplateStatus.Draft, PdfTemplateStatus.Approved)]
    [InlineData(PdfTemplateStatus.Draft, PdfTemplateStatus.Rejected)]
    [InlineData(PdfTemplateStatus.Active, PdfTemplateStatus.Draft)]
    [InlineData(PdfTemplateStatus.Superseded, PdfTemplateStatus.Active)]
    [InlineData(PdfTemplateStatus.RolledBack, PdfTemplateStatus.Active)]
    public async Task SaveChangesAsync_PdfTemplateVersion_RejectsInvalidStatusTransitions(
        PdfTemplateStatus from,
        PdfTemplateStatus to)
    {
        await using RuleEngineDbContext db = CreateInMemoryContext();
        PdfTemplateVersionRecord version = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            TemplateId = "tpl-1",
            Version = 1,
            ContentJson = "<html>v1</html>",
            Status = from
        };
        db.PdfTemplateVersions.Add(version);
        await db.SaveChangesAsync();

        version.Status = to;
        Func<Task> act = () => db.SaveChangesAsync();

        await act.Should().ThrowAsync<MInternalException>()
            .WithMessage($"*Invalid status transition from '{from}' to '{to}'*");
    }

    [Theory]
    [InlineData(PdfTemplateStatus.PendingApproval)]
    [InlineData(PdfTemplateStatus.Approved)]
    [InlineData(PdfTemplateStatus.Active)]
    [InlineData(PdfTemplateStatus.Superseded)]
    public async Task SaveChangesAsync_PdfTemplateVersion_RejectsContentMutation_WhenPublished(PdfTemplateStatus status)
    {
        await using RuleEngineDbContext db = CreateInMemoryContext();
        PdfTemplateVersionRecord version = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            TemplateId = "tpl-1",
            Version = 1,
            ContentJson = "<html>v1</html>",
            Status = status
        };
        db.PdfTemplateVersions.Add(version);
        await db.SaveChangesAsync();

        version.ContentJson = "<html>v2</html>";
        Func<Task> act = () => db.SaveChangesAsync();

        await act.Should().ThrowAsync<MInternalException>()
            .WithMessage($"*Cannot modify ContentJson of PDF template version with status '{status}'*");
    }

    [Theory]
    [InlineData(PdfTemplateStatus.Draft)]
    [InlineData(PdfTemplateStatus.Rejected)]
    [InlineData(PdfTemplateStatus.RolledBack)]
    public async Task SaveChangesAsync_PdfTemplateVersion_AllowsContentMutation_WhenUnpublished(PdfTemplateStatus status)
    {
        await using RuleEngineDbContext db = CreateInMemoryContext();
        PdfTemplateVersionRecord version = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            TemplateId = "tpl-1",
            Version = 1,
            ContentJson = "<html>v1</html>",
            Status = status
        };
        db.PdfTemplateVersions.Add(version);
        await db.SaveChangesAsync();

        version.ContentJson = "<html>v2</html>";
        int saved = await db.SaveChangesAsync();

        saved.Should().Be(1);
    }

    [Fact]
    public async Task SaveChangesAsync_PdfTemplateVersion_AllowsSameStatusMetadataUpdate_WhenPublished()
    {
        await using RuleEngineDbContext db = CreateInMemoryContext();
        PdfTemplateVersionRecord version = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            TemplateId = "tpl-1",
            Version = 1,
            ContentJson = "<html>v1</html>",
            Status = PdfTemplateStatus.Active
        };
        db.PdfTemplateVersions.Add(version);
        await db.SaveChangesAsync();

        version.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(2);
        int saved = await db.SaveChangesAsync();

        saved.Should().Be(1);
    }
}
