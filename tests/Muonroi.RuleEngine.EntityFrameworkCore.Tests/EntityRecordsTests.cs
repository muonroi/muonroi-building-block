namespace Muonroi.RuleEngine.EntityFrameworkCore.Tests;

public sealed class EntityRecordsTests
{
    private static RuleEngineDbContext CreateInMemoryContext()
    {
        DbContextOptions<RuleEngineDbContext> options = new DbContextOptionsBuilder<RuleEngineDbContext>()
            .UseInMemoryDatabase($"entity-records-{Guid.NewGuid():N}")
            .Options;
        return new RuleEngineDbContext(options);
    }

    [Fact]
    public async Task AllEntityRecords_DefaultsGettersSettersAndPersistence_WorkAsExpected()
    {
        await using RuleEngineDbContext db = CreateInMemoryContext();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTime nowUtc = DateTime.UtcNow;

        // RuleSetAuditRecord
        RuleSetAuditRecord auditDefault = new();
        auditDefault.TenantId.Should().Be("default");
        auditDefault.WorkflowName.Should().BeEmpty();
        auditDefault.EventType.Should().BeEmpty();
        auditDefault.Actor.Should().Be("system");
        auditDefault.ContentHash.Should().BeEmpty();
        auditDefault.SignatureAlgorithm.Should().BeEmpty();
        auditDefault.SignatureKeyId.Should().BeEmpty();
        auditDefault.Signature.Should().BeEmpty();

        RuleSetAuditRecord audit = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            WorkflowName = "wf",
            TargetTenantId = "t2",
            Version = 3,
            EventType = "Approve",
            Actor = "bob",
            Detail = "approved",
            OccurredAt = now,
            ContentHash = "hash",
            SignatureAlgorithm = "RS256",
            SignatureKeyId = "kid-1",
            Signature = "sig"
        };
        db.RuleSetAudits.Add(audit);

        // TenantQuotaOverrideRecord
        TenantQuotaOverrideRecord quotaDefault = new();
        quotaDefault.TenantId.Should().Be("default");
        quotaDefault.TargetTenantId.Should().BeEmpty();
        quotaDefault.UpdatedBy.Should().Be("system");

        TenantQuotaOverrideRecord quota = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            TargetTenantId = "t2",
            MaxRequestsPerDay = 1000,
            MaxConcurrentRules = 10,
            MaxWorkflows = 5,
            UpdatedBy = "admin",
            UpdatedAt = now
        };
        db.TenantQuotaOverrides.Add(quota);

        // TenantRuleAssignmentRecord
        TenantRuleAssignmentRecord assignmentDefault = new();
        assignmentDefault.TenantId.Should().Be("default");
        assignmentDefault.TargetTenantId.Should().BeEmpty();
        assignmentDefault.WorkflowName.Should().BeEmpty();
        assignmentDefault.AssignedBy.Should().Be("system");

        TenantRuleAssignmentRecord assignment = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            TargetTenantId = "t2",
            WorkflowName = "wf",
            Version = 2,
            AssignedBy = "admin",
            AssignedAt = now
        };
        db.TenantRuleAssignments.Add(assignment);

        // PdfTemplateRecord
        PdfTemplateRecord pdfDefault = new();
        pdfDefault.TenantId.Should().Be("default");
        pdfDefault.TemplateId.Should().BeEmpty();
        pdfDefault.Name.Should().BeEmpty();
        pdfDefault.Status.Should().Be(PdfTemplateStatus.Draft);
        pdfDefault.CreatedBy.Should().Be("system");

        Guid versionId = Guid.NewGuid();
        PdfTemplateRecord pdf = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            TemplateId = "invoice",
            Name = "Invoice Template",
            Status = PdfTemplateStatus.Active,
            IsActive = true,
            CurrentVersionId = versionId,
            CreatedBy = "alice",
            SubmittedBy = "alice",
            SubmittedAt = now,
            ApprovedBy = "bob",
            ApprovedAt = now,
            RejectedBy = "carol",
            RejectedReason = "fix layout",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.PdfTemplates.Add(pdf);

        // PdfTemplateVersionRecord
        PdfTemplateVersionRecord pdfVerDefault = new();
        pdfVerDefault.TenantId.Should().Be("default");
        pdfVerDefault.TemplateId.Should().BeEmpty();
        pdfVerDefault.ContentJson.Should().BeEmpty();
        pdfVerDefault.ContentType.Should().Be("text/html");
        pdfVerDefault.Status.Should().Be(PdfTemplateStatus.Draft);
        pdfVerDefault.CreatedBy.Should().Be("system");

        PdfTemplateVersionRecord pdfVer = new()
        {
            Id = versionId,
            TenantId = "t1",
            TemplateId = "invoice",
            Version = 1,
            ContentJson = "<html/>",
            ContentType = "text/html",
            Status = PdfTemplateStatus.Active,
            CreatedBy = "alice",
            SubmittedBy = "alice",
            SubmittedAt = now,
            ApprovedBy = "bob",
            ApprovedAt = now,
            RejectedBy = "carol",
            RejectedReason = "reason",
            PublishedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.PdfTemplateVersions.Add(pdfVer);

        // PdfTemplateApprovalRecord
        PdfTemplateApprovalRecord pdfApprovalDefault = new();
        pdfApprovalDefault.TenantId.Should().Be("default");
        pdfApprovalDefault.TemplateId.Should().BeEmpty();
        pdfApprovalDefault.SubmittedBy.Should().BeEmpty();

        PdfTemplateApprovalRecord pdfApproval = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            TemplateVersionId = versionId,
            TemplateId = "invoice",
            Version = 1,
            SubmittedBy = "alice",
            SubmittedAt = now,
            ApprovedBy = "bob",
            ApprovedAt = now,
            RejectedBy = "carol",
            RejectedAt = now,
            RejectionReason = "reason",
            CreatedAt = now
        };
        db.PdfTemplateApprovals.Add(pdfApproval);

        // IngestedSourceDocumentRecord
        IngestedSourceDocumentRecord ingestedDefault = new();
        ingestedDefault.Id.Should().NotBeEmpty();
        ingestedDefault.TenantId.Should().Be("default");
        ingestedDefault.ConnectorId.Should().BeEmpty();
        ingestedDefault.SourceRef.Should().BeEmpty();
        ingestedDefault.RedactedContent.Should().BeEmpty();
        ingestedDefault.IngestedBy.Should().BeEmpty();

        IngestedSourceDocumentRecord ingested = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            ConnectorId = "jira",
            SourceRef = "PROJ-123",
            RedactedContent = "redacted",
            NormalizedContent = "normalized",
            CorrelationId = "corr-1",
            DocType = "rule",
            IngestedAt = now,
            IngestedBy = "svc"
        };
        db.IngestedSourceDocuments.Add(ingested);

        // CopilotDraftProvenanceRecord
        CopilotDraftProvenanceRecord provDefault = new();
        provDefault.Id.Should().NotBeEmpty();
        provDefault.TenantId.Should().Be("default");
        provDefault.Workflow.Should().BeEmpty();
        provDefault.AiOriginalHash.Should().BeEmpty();
        provDefault.AiOriginalSnapshot.Should().BeEmpty();
        provDefault.GeneratedBy.Should().BeEmpty();

        CopilotDraftProvenanceRecord prov = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            Workflow = "wf",
            Version = 1,
            AiOriginalHash = "sha256",
            AiOriginalSnapshot = "{}",
            GeneratedAt = now,
            GeneratedBy = "gpt",
            EditedBeforeApproval = true,
            ApprovedAt = now,
            SourceDocumentId = ingested.Id,
            SourceRef = "PROJ-123"
        };
        db.CopilotDraftProvenance.Add(prov);

        // DryRunExampleRecord
        DryRunExampleRecord dryRunDefault = new();
        dryRunDefault.Id.Should().NotBeEmpty();
        dryRunDefault.TenantId.Should().Be("default");
        dryRunDefault.Workflow.Should().BeEmpty();
        dryRunDefault.NodeId.Should().BeEmpty();
        dryRunDefault.InputsJson.Should().Be("{}");
        dryRunDefault.PromotedBy.Should().Be("system");

        DryRunExampleRecord dryRun = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            Workflow = "wf",
            NodeId = "n1",
            Version = 1,
            InputsJson = "{\"amount\":100}",
            ContextType = "OrderContext",
            PromotedBy = "alice",
            PromotedAt = now
        };
        db.DryRunExamples.Add(dryRun);

        // OutboundSyncJobRecord
        OutboundSyncJobRecord syncDefault = new();
        syncDefault.Id.Should().NotBeEmpty();
        syncDefault.TenantId.Should().Be("default");
        syncDefault.Workflow.Should().BeEmpty();
        syncDefault.Approver.Should().BeEmpty();
        syncDefault.Status.Should().Be("Pending");

        OutboundSyncJobRecord sync = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            Workflow = "wf",
            Version = 1,
            SourceDocumentId = ingested.Id,
            Approver = "bob",
            EnqueuedAtUtc = nowUtc,
            Status = "Failed",
            AttemptCount = 2,
            LastError = "HTTP 500",
            LastAttemptUtc = nowUtc,
            NextRetryUtc = nowUtc.AddMinutes(5)
        };
        db.OutboundSyncJobs.Add(sync);

        // RequirementRecord
        RequirementRecord reqDefault = new();
        reqDefault.Id.Should().NotBeEmpty();
        reqDefault.TenantId.Should().Be("default");
        reqDefault.Title.Should().BeEmpty();
        reqDefault.CreatedBy.Should().Be("system");

        RequirementRecord req = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            Title = "Require approval",
            SourceSystem = "Jira",
            SourceRef = "PROJ-123",
            Approver = "bob",
            CreatedBy = "alice",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Requirements.Add(req);

        // RuleLinkRecord
        RuleLinkRecord ruleLinkDefault = new();
        ruleLinkDefault.Id.Should().NotBeEmpty();
        ruleLinkDefault.TenantId.Should().Be("default");
        ruleLinkDefault.Workflow.Should().BeEmpty();
        ruleLinkDefault.NodeId.Should().BeEmpty();
        ruleLinkDefault.CreatedBy.Should().Be("system");

        RuleLinkRecord ruleLink = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            RequirementId = req.Id,
            Workflow = "wf",
            NodeId = "n1",
            CreatedBy = "alice",
            CreatedAt = now
        };
        db.RuleLinks.Add(ruleLink);

        // TestLinkRecord
        TestLinkRecord testLinkDefault = new();
        testLinkDefault.Id.Should().NotBeEmpty();
        testLinkDefault.TenantId.Should().Be("default");
        testLinkDefault.Workflow.Should().BeEmpty();
        testLinkDefault.NodeId.Should().BeEmpty();
        testLinkDefault.CaseId.Should().BeEmpty();

        TestLinkRecord testLink = new()
        {
            Id = Guid.NewGuid(),
            TenantId = "t1",
            Workflow = "wf",
            NodeId = "n1",
            CaseId = "TC-01",
            Kind = TestLinkKind.UnitTest,
            CreatedAt = now
        };
        db.TestLinks.Add(testLink);

        await db.SaveChangesAsync();

        // Read back and verify properties
        RuleSetAuditRecord loadedAudit = await db.RuleSetAudits.SingleAsync();
        loadedAudit.Id.Should().Be(audit.Id);
        loadedAudit.TargetTenantId.Should().Be("t2");
        loadedAudit.Version.Should().Be(3);
        loadedAudit.Detail.Should().Be("approved");
        loadedAudit.OccurredAt.Should().Be(now);
        loadedAudit.ContentHash.Should().Be("hash");
        loadedAudit.SignatureAlgorithm.Should().Be("RS256");
        loadedAudit.SignatureKeyId.Should().Be("kid-1");
        loadedAudit.Signature.Should().Be("sig");

        TenantQuotaOverrideRecord loadedQuota = await db.TenantQuotaOverrides.SingleAsync();
        loadedQuota.Id.Should().Be(quota.Id);
        loadedQuota.MaxRequestsPerDay.Should().Be(1000);
        loadedQuota.MaxConcurrentRules.Should().Be(10);
        loadedQuota.MaxWorkflows.Should().Be(5);
        loadedQuota.UpdatedBy.Should().Be("admin");
        loadedQuota.UpdatedAt.Should().Be(now);

        TenantRuleAssignmentRecord loadedAssign = await db.TenantRuleAssignments.SingleAsync();
        loadedAssign.Id.Should().Be(assignment.Id);
        loadedAssign.Version.Should().Be(2);
        loadedAssign.AssignedBy.Should().Be("admin");
        loadedAssign.AssignedAt.Should().Be(now);

        PdfTemplateRecord loadedPdf = await db.PdfTemplates.SingleAsync();
        loadedPdf.Name.Should().Be("Invoice Template");
        loadedPdf.Status.Should().Be(PdfTemplateStatus.Active);
        loadedPdf.IsActive.Should().BeTrue();
        loadedPdf.CurrentVersionId.Should().Be(versionId);
        loadedPdf.CreatedBy.Should().Be("alice");
        loadedPdf.SubmittedBy.Should().Be("alice");
        loadedPdf.SubmittedAt.Should().Be(now);
        loadedPdf.ApprovedBy.Should().Be("bob");
        loadedPdf.ApprovedAt.Should().Be(now);
        loadedPdf.RejectedBy.Should().Be("carol");
        loadedPdf.RejectedReason.Should().Be("fix layout");
        loadedPdf.CreatedAt.Should().Be(now);
        loadedPdf.UpdatedAt.Should().Be(now);

        PdfTemplateVersionRecord loadedPdfVer = await db.PdfTemplateVersions.SingleAsync();
        loadedPdfVer.Version.Should().Be(1);
        loadedPdfVer.ContentJson.Should().Be("<html/>");
        loadedPdfVer.ContentType.Should().Be("text/html");
        loadedPdfVer.CreatedBy.Should().Be("alice");
        loadedPdfVer.SubmittedBy.Should().Be("alice");
        loadedPdfVer.SubmittedAt.Should().Be(now);
        loadedPdfVer.ApprovedBy.Should().Be("bob");
        loadedPdfVer.ApprovedAt.Should().Be(now);
        loadedPdfVer.RejectedBy.Should().Be("carol");
        loadedPdfVer.RejectedReason.Should().Be("reason");
        loadedPdfVer.PublishedAt.Should().Be(now);
        loadedPdfVer.CreatedAt.Should().Be(now);
        loadedPdfVer.UpdatedAt.Should().Be(now);

        PdfTemplateApprovalRecord loadedApproval = await db.PdfTemplateApprovals.SingleAsync();
        loadedApproval.TemplateVersionId.Should().Be(versionId);
        loadedApproval.TemplateId.Should().Be("invoice");
        loadedApproval.Version.Should().Be(1);
        loadedApproval.SubmittedBy.Should().Be("alice");
        loadedApproval.SubmittedAt.Should().Be(now);
        loadedApproval.ApprovedBy.Should().Be("bob");
        loadedApproval.ApprovedAt.Should().Be(now);
        loadedApproval.RejectedBy.Should().Be("carol");
        loadedApproval.RejectedAt.Should().Be(now);
        loadedApproval.RejectionReason.Should().Be("reason");
        loadedApproval.CreatedAt.Should().Be(now);

        IngestedSourceDocumentRecord loadedIngested = await db.IngestedSourceDocuments.SingleAsync();
        loadedIngested.ConnectorId.Should().Be("jira");
        loadedIngested.SourceRef.Should().Be("PROJ-123");
        loadedIngested.RedactedContent.Should().Be("redacted");
        loadedIngested.NormalizedContent.Should().Be("normalized");
        loadedIngested.CorrelationId.Should().Be("corr-1");
        loadedIngested.DocType.Should().Be("rule");
        loadedIngested.IngestedAt.Should().Be(now);
        loadedIngested.IngestedBy.Should().Be("svc");

        CopilotDraftProvenanceRecord loadedProv = await db.CopilotDraftProvenance.SingleAsync();
        loadedProv.Workflow.Should().Be("wf");
        loadedProv.Version.Should().Be(1);
        loadedProv.AiOriginalHash.Should().Be("sha256");
        loadedProv.AiOriginalSnapshot.Should().Be("{}");
        loadedProv.GeneratedAt.Should().Be(now);
        loadedProv.GeneratedBy.Should().Be("gpt");
        loadedProv.EditedBeforeApproval.Should().BeTrue();
        loadedProv.ApprovedAt.Should().Be(now);
        loadedProv.SourceDocumentId.Should().Be(ingested.Id);
        loadedProv.SourceRef.Should().Be("PROJ-123");

        DryRunExampleRecord loadedDryRun = await db.DryRunExamples.SingleAsync();
        loadedDryRun.NodeId.Should().Be("n1");
        loadedDryRun.Version.Should().Be(1);
        loadedDryRun.InputsJson.Should().Be("{\"amount\":100}");
        loadedDryRun.ContextType.Should().Be("OrderContext");
        loadedDryRun.PromotedBy.Should().Be("alice");
        loadedDryRun.PromotedAt.Should().Be(now);

        OutboundSyncJobRecord loadedSync = await db.OutboundSyncJobs.SingleAsync();
        loadedSync.Workflow.Should().Be("wf");
        loadedSync.Version.Should().Be(1);
        loadedSync.SourceDocumentId.Should().Be(ingested.Id);
        loadedSync.Approver.Should().Be("bob");
        loadedSync.EnqueuedAtUtc.Should().Be(nowUtc);
        loadedSync.Status.Should().Be("Failed");
        loadedSync.AttemptCount.Should().Be(2);
        loadedSync.LastError.Should().Be("HTTP 500");
        loadedSync.LastAttemptUtc.Should().Be(nowUtc);
        loadedSync.NextRetryUtc.Should().Be(nowUtc.AddMinutes(5));

        RequirementRecord loadedReq = await db.Requirements.SingleAsync();
        loadedReq.Title.Should().Be("Require approval");
        loadedReq.SourceSystem.Should().Be("Jira");
        loadedReq.SourceRef.Should().Be("PROJ-123");
        loadedReq.Approver.Should().Be("bob");
        loadedReq.CreatedBy.Should().Be("alice");
        loadedReq.CreatedAt.Should().Be(now);
        loadedReq.UpdatedAt.Should().Be(now);

        RuleLinkRecord loadedRuleLink = await db.RuleLinks.SingleAsync();
        loadedRuleLink.RequirementId.Should().Be(req.Id);
        loadedRuleLink.Workflow.Should().Be("wf");
        loadedRuleLink.NodeId.Should().Be("n1");
        loadedRuleLink.CreatedBy.Should().Be("alice");
        loadedRuleLink.CreatedAt.Should().Be(now);

        TestLinkRecord loadedTestLink = await db.TestLinks.SingleAsync();
        loadedTestLink.Workflow.Should().Be("wf");
        loadedTestLink.NodeId.Should().Be("n1");
        loadedTestLink.CaseId.Should().Be("TC-01");
        loadedTestLink.Kind.Should().Be(TestLinkKind.UnitTest);
        loadedTestLink.CreatedAt.Should().Be(now);
    }
}
