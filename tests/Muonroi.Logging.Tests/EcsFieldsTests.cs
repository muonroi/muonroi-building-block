namespace Muonroi.Logging.Tests;

using Muonroi.Logging.Ecs;
using Xunit;

public class EcsFieldsTests
{
    [Fact]
    public void EventKindValues_ContainEvent_AndMappingTargetsAreAllowed()
    {
        Assert.Contains("event", MEcsFields.EventKindValues);
        Assert.DoesNotContain("audit", MEcsFields.EventKindValues);
        Assert.Contains(MEcsFields.AuditEventKind, MEcsFields.EventKindValues);
        Assert.Contains("success", MEcsFields.EventOutcomeValues);
        Assert.Contains("failure", MEcsFields.EventOutcomeValues);
    }

    [Fact]
    public void AllPaths_CoverEveryEmittedField_AndExcludeExtra()
    {
        string[] emitted =
        [
            MEcsFields.Timestamp, MEcsFields.Message, MEcsFields.LogLevel, MEcsFields.LogLogger,
            MEcsFields.ErrorType, MEcsFields.ErrorMessage, MEcsFields.ErrorStackTrace,
            MEcsFields.TraceId, MEcsFields.SpanId, MEcsFields.UserId, MEcsFields.OrganizationId,
            MEcsFields.EventKind, MEcsFields.EventAction, MEcsFields.EventOutcome,
            MEcsFields.ServiceName, MEcsFields.ServiceVersion, MEcsFields.ServiceEnvironment,
            MEcsFields.HostName, MEcsFields.ProcessPid, MEcsFields.EcsVersionField
        ];

        Assert.All(emitted, path => Assert.Contains(path, MEcsFields.AllPaths));
        Assert.DoesNotContain(MEcsFields.AllPaths, path => path == MEcsFields.Extra || path.StartsWith(MEcsFields.Extra + ".", System.StringComparison.Ordinal));
        Assert.Equal("9.6.0", MEcsFields.EcsVersion);
    }
}
