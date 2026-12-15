namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Ecs;
using Muonroi.Logging.Masking;
using Muonroi.Logging.Payload;
using Xunit;

public class EcsDocumentWriterTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 14, 1, 2, 3, TimeSpan.Zero);

    private static readonly MEcsDocumentWriter Writer = new(
        new MEcsOptions { ServiceName = "orders-api", ServiceVersion = "1.2.3", ServiceEnvironment = "test" },
        new MLogMasker(new MLogMaskingOptions()));

    internal static MEcsLogRecord Record(
        string message = "m",
        string? template = null,
        Exception? exception = null,
        LogLevel level = LogLevel.Information,
        params (string Key, object? Value)[] properties)
        => new(At, level, "Orders.Service", message, template, exception,
            properties.Select(p => new KeyValuePair<string, object?>(p.Key, p.Value)).ToList());

    internal static Dictionary<string, JsonElement> Flatten(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        Walk(document.RootElement, null, result);
        return result;
    }

    private static void Walk(JsonElement element, string? prefix, Dictionary<string, JsonElement> result)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                Walk(property.Value, prefix == null ? property.Name : prefix + "." + property.Name, result);
            }

            return;
        }

        result[prefix ?? string.Empty] = element.Clone();
    }

    private static string Str(Dictionary<string, JsonElement> doc, string path) => doc[path].GetString()!;

    [Fact]
    public void Info_WithExecutionContext_MapsCoreFields()
    {
        var doc = Flatten(Writer.Format(Record("x 1", null, null, LogLevel.Information,
            ("tenant.id", "T1"), ("user.id", "U1"), ("trace.correlation_id", "C1"), ("trace.id", "abc"),
            ("span.id", "def"), ("{OriginalFormat}", "x {V}"), ("V", 1))));

        Assert.Equal("T1", Str(doc, "organization.id"));
        Assert.Equal("U1", Str(doc, "user.id"));
        Assert.Equal("C1", Str(doc, "extra.correlation_id"));
        Assert.Equal("abc", Str(doc, "trace.id"));
        Assert.Equal("def", Str(doc, "span.id"));
        Assert.Equal("x {V}", Str(doc, "extra.message_template"));
        Assert.Equal("1", Str(doc, "extra.V"));
        Assert.Equal("info", Str(doc, "log.level"));
        Assert.Equal("Orders.Service", Str(doc, "log.logger"));
        Assert.Equal("x 1", Str(doc, "message"));
        Assert.Equal(MEcsFields.EcsVersion, Str(doc, "ecs.version"));
        Assert.Equal("orders-api", Str(doc, "service.name"));
        Assert.Equal("1.2.3", Str(doc, "service.version"));
        Assert.Equal("test", Str(doc, "service.environment"));
        Assert.Equal(Environment.MachineName, Str(doc, "host.name"));
        Assert.Equal(Environment.ProcessId, doc["process.pid"].GetInt32());
        Assert.False(doc.ContainsKey("extra.tenant_id"));
    }

    [Fact]
    public void Output_UsesDottedKeysForTimestampLevelAndVersion()
    {
        string json = Writer.Format(Record());

        Assert.StartsWith("{\"@timestamp\":\"2026-12-14T01:02:03", json);
        Assert.Contains("\"log.level\":\"info\"", json);
        Assert.Contains("\"ecs.version\":\"" + MEcsFields.EcsVersion + "\"", json);
        Assert.Contains("\"log\":{\"logger\":\"Orders.Service\"", json);
    }

    [Fact]
    public void Timestamp_ComesFromEventCreated()
    {
        var doc = Flatten(Writer.Format(Record("m", null, null, LogLevel.Information, ("event.created", "2026-12-13T09:08:07.0000000+00:00"))));

        Assert.StartsWith("2026-12-13T09:08:07", Str(doc, "@timestamp"));
        Assert.DoesNotContain(doc.Keys, k => k.Contains("created", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(LogLevel.Trace, "trace")]
    [InlineData(LogLevel.Debug, "debug")]
    [InlineData(LogLevel.Warning, "warn")]
    [InlineData(LogLevel.Error, "error")]
    [InlineData(LogLevel.Critical, "fatal")]
    public void Level_MapsToEcsKeyword(LogLevel level, string expected)
    {
        Assert.Equal(expected, Str(Flatten(Writer.Format(Record(level: level))), "log.level"));
    }

    [Fact]
    public void Error_MapsErrorFieldsMasked()
    {
        var doc = Flatten(Writer.Format(Record("failed", null, new InvalidOperationException("token=abc"), LogLevel.Error)));

        Assert.Equal("System.InvalidOperationException", Str(doc, "error.type"));
        Assert.DoesNotContain("abc", Str(doc, "error.message"));
        Assert.DoesNotContain("abc", Str(doc, "error.stack_trace"));
    }

    [Fact]
    public void AggregateException_StackIncludesInner_MessageMasked()
    {
        var error = new AggregateException(new InvalidOperationException("inner password=p1secret"));

        var doc = Flatten(Writer.Format(Record("failed", null, error, LogLevel.Error)));

        Assert.Equal("System.AggregateException", Str(doc, "error.type"));
        Assert.Contains("InvalidOperationException", Str(doc, "error.stack_trace"));
        Assert.DoesNotContain("p1secret", Str(doc, "error.stack_trace"));
        Assert.DoesNotContain("p1secret", Str(doc, "error.message"));
    }

    [Fact]
    public void Audit_MapsToEcsEvent()
    {
        var doc = Flatten(Writer.Format(Record("Audit: Approve", null, null, LogLevel.Information,
            ("event.kind", "audit"), ("event.category", "business"), ("AuditAction", "Approve"), ("ObjectType", "Order"),
            ("ObjectId", "O-42"), ("IsSuccess", true), ("PreviousStatus", "Draft"), ("NewStatus", "Approved"))));

        Assert.Equal("event", Str(doc, "event.kind"));
        Assert.Equal("Approve", Str(doc, "event.action"));
        Assert.Equal("success", Str(doc, "event.outcome"));
        Assert.Equal("Order", Str(doc, "extra.audit.object_type"));
        Assert.Equal("O-42", Str(doc, "extra.audit.object_id"));
        Assert.Equal("Draft", Str(doc, "extra.audit.previous_status"));
        Assert.Equal("Approved", Str(doc, "extra.audit.new_status"));
        Assert.Equal("business", Str(doc, "extra.event_category"));
        Assert.False(doc.ContainsKey("event.category"));
        Assert.False(doc.ContainsKey("extra.AuditAction"));
    }

    [Fact]
    public void Audit_Failure_MapsOutcomeFailure()
    {
        var doc = Flatten(Writer.Format(Record("a", null, null, LogLevel.Information,
            ("event.kind", "audit"), ("AuditAction", "Approve"), ("IsSuccess", false))));

        Assert.Equal("failure", Str(doc, "event.outcome"));
    }

    [Fact]
    public void CallerInfo_MapsToLogOrigin_AndErrorCode()
    {
        var doc = Flatten(Writer.Format(Record("m", null, null, LogLevel.Error,
            ("CallerMemberName", "Approve"), ("CallerFilePath", "/src/OrderService.cs"), ("CallerLineNumber", 42),
            ("ErrorCode", "ORD-001"), ("Retryable", false))));

        Assert.Equal("Approve", Str(doc, "log.origin.function"));
        Assert.Equal("/src/OrderService.cs", Str(doc, "log.origin.file.name"));
        Assert.Equal(42, doc["log.origin.file.line"].GetInt32());
        Assert.Equal("ORD-001", Str(doc, "error.code"));
        Assert.Equal("false", Str(doc, "extra.Retryable"));
    }

    [Fact]
    public void ReservedKeyCollision_GoesToExtra()
    {
        var doc = Flatten(Writer.Format(Record("real", null, null, LogLevel.Information, ("message", "evil"), ("log.level", "x"))));

        Assert.Equal("real", Str(doc, "message"));
        Assert.Equal("evil", Str(doc, "extra.message"));
        Assert.Equal("info", Str(doc, "log.level"));
        Assert.Equal("x", Str(doc, "extra.log_level"));
    }

    [Fact]
    public void ExtraReservedNameCollision_GetsValueSuffix()
    {
        var doc = Flatten(Writer.Format(Record("m", null, null, LogLevel.Information, ("data", "x"), ("audit", "y"))));

        Assert.Equal("x", Str(doc, "extra.data_value"));
        Assert.Equal("y", Str(doc, "extra.audit_value"));
        Assert.False(doc.ContainsKey("extra.data"));
    }

    [Fact]
    public void RuleEngineKeys_GoToExtra()
    {
        var doc = Flatten(Writer.Format(Record("m", null, null, LogLevel.Information, ("rule.code", "R1"), ("ruleset.version", 3))));

        Assert.Equal("R1", Str(doc, "extra.rule_code"));
        Assert.Equal("3", Str(doc, "extra.ruleset_version"));
        Assert.DoesNotContain(doc.Keys, k => k.StartsWith("rule.", StringComparison.Ordinal));
    }

    [Fact]
    public void SensitiveScalar_IsMaskedInExtra()
    {
        var doc = Flatten(Writer.Format(Record("m", null, null, LogLevel.Information, ("password", "p@ss"), ("Note", "Bearer abcdefghijklmnop"))));

        Assert.Equal("***", Str(doc, "extra.password"));
        Assert.DoesNotContain("abcdefghijklmnop", Str(doc, "extra.Note"));
    }

    [Fact]
    public void NonAsciiMessage_RoundTrips()
    {
        const string text = "Đơn hàng đã duyệt – 注文";

        var doc = Flatten(Writer.Format(Record(text)));

        Assert.Equal(text, Str(doc, "message"));
    }

    [Fact]
    public void MultilineAndHugeValues_StaySingleLine()
    {
        string json = Writer.Format(Record("line1\nline2\r\nline3", null, new InvalidOperationException("a\nb"), LogLevel.Error,
            ("Big", new string('x', 1_000_000))));

        Assert.DoesNotContain('\n', json);
        Assert.DoesNotContain('\r', json);
        Assert.Equal("line1\nline2\r\nline3", Str(Flatten(json), "message"));
    }

    [Fact]
    public void NonScalarProperty_GoesToExtraData()
    {
        var doc = Flatten(Writer.Format(Record("m", null, null, LogLevel.Information, ("Order", new MLogJson("{\"id\":1}")))));

        Assert.Equal(1, doc["extra.data.Order.id"].GetInt32());
        Assert.False(doc.ContainsKey("extra.Order"));
    }

    [Fact]
    public void DestructuredJsonString_GoesToExtraData()
    {
        var doc = Flatten(Writer.Format(Record("m", "x {@Request} {Plain}", null, LogLevel.Information,
            ("Request", "{\"a\":1}"), ("Plain", "{\"b\":2}"))));

        Assert.Equal(1, doc["extra.data.Request.a"].GetInt32());
        Assert.Equal("{\"b\":2}", Str(doc, "extra.Plain"));
    }

    [Fact]
    public void DestructuredKeyFromMel_IsStrippedAndGoesToExtraData()
    {
        // MEL's FormattedLogValues keeps the operator in the key: "{@Request}" arrives as "@Request".
        var doc = Flatten(Writer.Format(Record("m", "x {@Request} {$Kind}", null, LogLevel.Information,
            ("@Request", "{\"a\":1}"), ("$Kind", "k"))));

        Assert.Equal(1, doc["extra.data.Request.a"].GetInt32());
        Assert.Equal("k", Str(doc, "extra.Kind"));
        Assert.DoesNotContain(doc.Keys, k => k.Contains('@', StringComparison.Ordinal) && k != "@timestamp");
    }

    [Fact]
    public void ExtraScalars_AreAlwaysStrings()
    {
        var doc = Flatten(Writer.Format(Record("m", null, null, LogLevel.Information,
            ("Count", 5), ("Ok", true), ("Ratio", 1.5), ("At", new DateTimeOffset(2026, 12, 14, 1, 2, 3, TimeSpan.Zero)), ("Id", Guid.Empty))));

        Assert.All(new[] { "extra.Count", "extra.Ok", "extra.Ratio", "extra.At", "extra.Id" },
            path => Assert.Equal(JsonValueKind.String, doc[path].ValueKind));
        Assert.Equal("5", Str(doc, "extra.Count"));
        Assert.Equal("true", Str(doc, "extra.Ok"));
        Assert.Equal("1.5", Str(doc, "extra.Ratio"));
        Assert.StartsWith("2026-12-14T01:02:03", Str(doc, "extra.At"));
    }

    [Fact]
    public void ScalarArray_GoesToExtraAsStrings_ObjectArrayToData()
    {
        var doc = Flatten(Writer.Format(Record("m", null, null, LogLevel.Information,
            ("Items", new MLogJson("[1,2]")), ("Lines", new MLogJson("[{\"a\":1}]")), ("Mixed", new MLogJson("[1,{\"a\":1}]")))));

        Assert.Equal(JsonValueKind.Array, doc["extra.Items"].ValueKind);
        Assert.Equal(new[] { "1", "2" }, doc["extra.Items"].EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.False(doc.ContainsKey("extra.data.Items"));
        Assert.Equal(JsonValueKind.Array, doc["extra.data.Lines"].ValueKind);
        Assert.Equal(JsonValueKind.String, doc["extra.Mixed"].ValueKind);
    }

    [Fact]
    public void JsonValue_IsMaskedAgainInWriter()
    {
        var doc = Flatten(Writer.Format(Record("m", null, null, LogLevel.Information,
            ("Login", new MLogJson("{\"User\":\"bob\",\"Password\":\"hunter2\"}")))));

        Assert.Equal("***", Str(doc, "extra.data.Login.Password"));
    }

    [Fact]
    public void ErrorCodeAndOutcome_MapToEcs()
    {
        var doc = Flatten(Writer.Format(Record("m", null, new InvalidOperationException("x"), LogLevel.Error,
            ("error.code", "E1"), ("event.outcome", "failure"), ("failure.kind", "incident"))));

        Assert.Equal("E1", Str(doc, "error.code"));
        Assert.Equal("failure", Str(doc, "event.outcome"));
        Assert.Equal("incident", Str(doc, "extra.failure_kind"));
        Assert.False(doc.ContainsKey("extra.error_code"));
    }

    [Fact]
    public void InvalidOutcome_GoesToExtra()
    {
        var doc = Flatten(Writer.Format(Record("m", null, null, LogLevel.Information, ("event.outcome", "partial"))));

        Assert.False(doc.ContainsKey("event.outcome"));
        Assert.Equal("partial", Str(doc, "extra.event_outcome"));
    }

    [Fact]
    public void InvalidJsonValue_IsWrittenAsString()
    {
        var doc = Flatten(Writer.Format(Record("m", null, null, LogLevel.Information, ("Order", new MLogJson("{not json")))));

        Assert.Equal("{not json", Str(doc, "extra.Order"));
    }

    [Fact]
    public void Output_AllNonExtraPathsAreEcsFields()
    {
        string json = Writer.Format(Record("m", "x {@Request}", new InvalidOperationException("boom"), LogLevel.Error,
            ("tenant.id", "T1"), ("user.id", "U1"), ("trace.correlation_id", "C1"), ("trace.id", "abc"), ("span.id", "def"),
            ("event.created", "2026-12-13T09:08:07.0000000+00:00"), ("event.kind", "audit"), ("event.category", "business"),
            ("AuditAction", "Approve"), ("ObjectType", "Order"), ("ObjectId", "O-42"), ("IsSuccess", true),
            ("CallerMemberName", "M"), ("CallerFilePath", "F"), ("CallerLineNumber", 1), ("ErrorCode", "E"),
            ("Request", "{\"a\":[1,2]}"), ("rule.code", "R1"), ("message", "evil"), ("Order", new MLogJson("{\"id\":1}"))));

        foreach (string path in Flatten(json).Keys)
        {
            Assert.True(path.StartsWith("extra.", StringComparison.Ordinal) || MEcsFields.AllPaths.Contains(path), $"non-ECS path: {path}");
        }
    }
}
