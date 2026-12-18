using Muonroi.RuleEngine.Abstractions.Models;
using Muonroi.RuleEngine.Abstractions.Rules;

namespace Muonroi.RuleEngine.Abstractions.Tests;

public class ModelsAndRulesRecordsTests
{
    [Fact]
    public void FeelValues_AllTypes_ExposeTypeAndUnderlyingValue()
    {
        var date = new DateOnly(2026, 5, 10);
        var time = new TimeOnly(14, 30, 0);
        var dt = new DateTime(2026, 5, 10, 14, 30, 0, DateTimeKind.Utc);
        var duration = TimeSpan.FromMinutes(45);

        FeelValue nil = new FeelNull();
        var num = new FeelNumber(42.5);
        var str = new FeelString("hello");
        var boolean = new FeelBoolean(true);
        var d = new FeelDate(date);
        var t = new FeelTime(time);
        var dtm = new FeelDateTime(dt);
        var dur = new FeelDuration(duration);
        IReadOnlyList<FeelValue> items = [num, str];
        var list = new FeelList(items);
        IReadOnlyDictionary<string, FeelValue> entries = new Dictionary<string, FeelValue> { ["k"] = num };
        var ctx = new FeelContext(entries);
        var range = new FeelRange(new FeelNumber(1), new FeelNumber(10), true, false);

        Assert.Equal(FeelType.Null, nil.Type);
        Assert.Null(nil.Value);

        Assert.Equal(FeelType.Number, num.Type);
        Assert.Equal(42.5, num.Number);
        Assert.Equal(42.5, num.Value);

        Assert.Equal(FeelType.String, str.Type);
        Assert.Equal("hello", str.Text);
        Assert.Equal("hello", str.Value);

        Assert.Equal(FeelType.Boolean, boolean.Type);
        Assert.True(boolean.Bool);
        Assert.Equal(true, boolean.Value);

        Assert.Equal(FeelType.Date, d.Type);
        Assert.Equal(date, d.Date);
        Assert.Equal(date, d.Value);

        Assert.Equal(FeelType.Time, t.Type);
        Assert.Equal(time, t.Time);
        Assert.Equal(time, t.Value);

        Assert.Equal(FeelType.DateTime, dtm.Type);
        Assert.Equal(dt, dtm.DateTime);
        Assert.Equal(dt, dtm.Value);

        Assert.Equal(FeelType.Duration, dur.Type);
        Assert.Equal(duration, dur.Duration);
        Assert.Equal(duration, dur.Value);

        Assert.Equal(FeelType.List, list.Type);
        Assert.Same(items, list.Items);
        Assert.Same(items, list.Value);

        Assert.Equal(FeelType.Context, ctx.Type);
        Assert.Same(entries, ctx.Entries);
        Assert.Same(entries, ctx.Value);

        Assert.Equal(FeelType.Range, range.Type);
        Assert.Equal(new FeelNumber(1), range.Start);
        Assert.Equal(new FeelNumber(10), range.End);
        Assert.True(range.IncludeStart);
        Assert.False(range.IncludeEnd);
        Assert.Equal((range.Start, range.End, true, false), range.Value);
    }

    [Fact]
    public void RawDecisionTableAndRule_StoreHeadersRulesAndWarnings()
    {
        var inputs = new Dictionary<string, string> { ["age"] = ">= 18" };
        var outputs = new Dictionary<string, string> { ["approved"] = "true" };
        var rule = new RawDecisionRule(inputs, outputs);

        var table = new RawDecisionTable
        {
            HitPolicy = RawHitPolicy.Unique
        };
        table.InputHeaders.Add("age");
        table.OutputHeaders.Add("approved");
        table.Rules.Add(rule);
        table.Warnings.Add("minor warning");

        Assert.Equal(RawHitPolicy.Unique, table.HitPolicy);
        Assert.Single(table.InputHeaders, "age");
        Assert.Single(table.OutputHeaders, "approved");
        Assert.Single(table.Rules, rule);
        Assert.Single(table.Warnings, "minor warning");
        Assert.Same(inputs, rule.Inputs);
        Assert.Same(outputs, rule.Outputs);
    }

    [Fact]
    public void LintMessage_StoresCodeMessageAndSeverity()
    {
        var warning = new LintMessage("LINT001", "Unused rule", LintSeverity.Warning);
        var error = new LintMessage("LINT002", "Cycle detected", LintSeverity.Error);

        Assert.Equal("LINT001", warning.Code);
        Assert.Equal("Unused rule", warning.Message);
        Assert.Equal(LintSeverity.Warning, warning.Severity);
        Assert.Equal(LintSeverity.Error, error.Severity);
    }

    [Fact]
    public void StartCanaryRequest_DefaultsAndSetters_Work()
    {
        var defaults = new StartCanaryRequest();
        Assert.Equal(string.Empty, defaults.WorkflowName);
        Assert.Equal(0, defaults.Version);
        Assert.Empty(defaults.TargetTenantIds);
        Assert.Null(defaults.TargetPercentage);
        Assert.Equal("system", defaults.StartedBy);

        var req = new StartCanaryRequest
        {
            WorkflowName = "pricing",
            Version = 3,
            TargetTenantIds = ["t1", "t2"],
            TargetPercentage = 25,
            StartedBy = "alice"
        };

        Assert.Equal("pricing", req.WorkflowName);
        Assert.Equal(3, req.Version);
        Assert.Equal(["t1", "t2"], req.TargetTenantIds);
        Assert.Equal(25, req.TargetPercentage);
        Assert.Equal("alice", req.StartedBy);
    }

    [Fact]
    public void CanaryRolloutRecord_DefaultsAndSetters_Work()
    {
        var defaults = new CanaryRolloutRecord();
        Assert.Equal(Guid.Empty, defaults.Id);
        Assert.Equal("default", defaults.TenantId);
        Assert.Equal(string.Empty, defaults.WorkflowName);
        Assert.Equal(0, defaults.Version);
        Assert.Empty(defaults.TargetTenantIds);
        Assert.Null(defaults.TargetPercentage);
        Assert.Equal(CanaryStatus.Active, defaults.Status);
        Assert.Null(defaults.CompletedAt);
        Assert.Equal("system", defaults.StartedBy);
        Assert.Null(defaults.PromotedBy);
        Assert.Null(defaults.RolledBackBy);
        Assert.Null(defaults.RollbackReason);

        var id = Guid.NewGuid();
        var started = DateTimeOffset.UtcNow.AddMinutes(-5);
        var completed = DateTimeOffset.UtcNow;

        var record = new CanaryRolloutRecord
        {
            Id = id,
            TenantId = "tenant-1",
            WorkflowName = "checkout",
            Version = 4,
            TargetTenantIds = ["t1"],
            TargetPercentage = 50,
            Status = CanaryStatus.RolledBack,
            StartedAt = started,
            CompletedAt = completed,
            StartedBy = "alice",
            PromotedBy = "bob",
            RolledBackBy = "charlie",
            RollbackReason = "high error rate"
        };

        Assert.Equal(id, record.Id);
        Assert.Equal("tenant-1", record.TenantId);
        Assert.Equal("checkout", record.WorkflowName);
        Assert.Equal(4, record.Version);
        Assert.Equal(["t1"], record.TargetTenantIds);
        Assert.Equal(50, record.TargetPercentage);
        Assert.Equal(CanaryStatus.RolledBack, record.Status);
        Assert.Equal(started, record.StartedAt);
        Assert.Equal(completed, record.CompletedAt);
        Assert.Equal("alice", record.StartedBy);
        Assert.Equal("bob", record.PromotedBy);
        Assert.Equal("charlie", record.RolledBackBy);
        Assert.Equal("high error rate", record.RollbackReason);
    }

    [Fact]
    public void RuleSetRecord_DefaultsAndSetters_Work()
    {
        var defaults = new RuleSetRecord();
        Assert.Equal(Guid.Empty, defaults.Id);
        Assert.Equal("default", defaults.TenantId);
        Assert.Equal(string.Empty, defaults.WorkflowName);
        Assert.Equal(0, defaults.Version);
        Assert.Equal(string.Empty, defaults.Json);
        Assert.Equal(RuleSetStatus.Draft, defaults.Status);
        Assert.False(defaults.IsActive);
        Assert.Equal("system", defaults.CreatedBy);
        Assert.Null(defaults.SubmittedBy);
        Assert.Null(defaults.SubmittedAt);
        Assert.Null(defaults.ApprovedBy);
        Assert.Null(defaults.ApprovedAt);
        Assert.Null(defaults.RejectedBy);
        Assert.Null(defaults.RejectedReason);

        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var record = new RuleSetRecord
        {
            Id = id,
            TenantId = "t-99",
            WorkflowName = "loan-approval",
            Version = 2,
            Json = "{\"rules\":[]}",
            Status = RuleSetStatus.Active,
            IsActive = true,
            CreatedBy = "creator",
            SubmittedBy = "submitter",
            SubmittedAt = now.AddMinutes(-10),
            ApprovedBy = "approver",
            ApprovedAt = now.AddMinutes(-5),
            RejectedBy = "rejector",
            RejectedReason = "reason",
            CreatedAt = now.AddMinutes(-20),
            UpdatedAt = now
        };

        Assert.Equal(id, record.Id);
        Assert.Equal("t-99", record.TenantId);
        Assert.Equal("loan-approval", record.WorkflowName);
        Assert.Equal(2, record.Version);
        Assert.Equal("{\"rules\":[]}", record.Json);
        Assert.Equal(RuleSetStatus.Active, record.Status);
        Assert.True(record.IsActive);
        Assert.Equal("creator", record.CreatedBy);
        Assert.Equal("submitter", record.SubmittedBy);
        Assert.Equal(now.AddMinutes(-10), record.SubmittedAt);
        Assert.Equal("approver", record.ApprovedBy);
        Assert.Equal(now.AddMinutes(-5), record.ApprovedAt);
        Assert.Equal("rejector", record.RejectedBy);
        Assert.Equal("reason", record.RejectedReason);
        Assert.Equal(now.AddMinutes(-20), record.CreatedAt);
        Assert.Equal(now, record.UpdatedAt);
    }
}
