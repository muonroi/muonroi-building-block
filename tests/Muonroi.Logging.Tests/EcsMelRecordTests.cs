namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Ecs;
using Xunit;

public class EcsMelRecordTests
{
    [Fact]
    public void MelRecord_StateWinsOverScope_TextScopesJoined()
    {
        var scopes = new LoggerExternalScopeProvider();
        using IDisposable a = scopes.Push(new Dictionary<string, object?> { ["order.id"] = "S", ["{OriginalFormat}"] = "scope template" });
        using IDisposable b = scopes.Push("txt-a");
        using IDisposable c = scopes.Push("txt-b");
        var state = new List<KeyValuePair<string, object?>> { new("order.id", "A"), new("{OriginalFormat}", "t {order.id}") };

        MEcsLogRecord record = MEcsMelRecord.Create(
            DateTimeOffset.UnixEpoch, LogLevel.Information, "cat", state, null, (s, _) => "t A", scopes);

        Assert.Equal("A", record.Properties.Last(p => p.Key == "order.id").Value);
        Assert.Equal("txt-a => txt-b", record.Properties.Single(p => p.Key == "scope").Value);
        Assert.Equal("t {order.id}", record.Properties.Single(p => p.Key == "{OriginalFormat}").Value);
        Assert.Equal("t A", record.Message);
        Assert.Equal("cat", record.Category);
    }
}
