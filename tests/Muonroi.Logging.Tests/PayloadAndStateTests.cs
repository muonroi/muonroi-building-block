namespace Muonroi.Logging.Tests;

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Tests.Support;
using Xunit;

public class PayloadAndStateTests
{
    [Fact]
    public void Resolve_NineLevelPayload_IsSerialized()
    {
        var payload = new { A = new { B = new { C = new { D = new { E = new { F = new { G = new { H = new { I = 9 } } } } } } } } };

        string result = Assert.IsType<string>(new MLogArgumentResolver().Resolve(payload));

        Assert.Contains("\"I\":9", result);
        Assert.DoesNotContain("Serialization Error", result);
    }

    [Fact]
    public void Resolve_CyclicPayload_DoesNotThrow()
    {
        var node = new Node { Name = "n" };
        node.Self = node;

        string result = Assert.IsType<string>(new MLogArgumentResolver().Resolve(node));

        Assert.Contains("\"Name\":\"n\"", result);
    }

    [Fact]
    public async Task ILoggerExtension_ThroughIMLog_KeepsTemplateAndArgs()
    {
        var (sp, cap) = TestLogging.Build(async: false);

        var records = await TestLogging.RunAsync<PayloadAndStateTests>(sp, cap,
            log => ((ILogger)log).LogInformation("User {UserId} paid {Amount}", 5, 10m));

        CapturedLog record = Assert.Single(records);
        Assert.Equal("User {UserId} paid {Amount}", record.OriginalFormat);
        Assert.Equal("User 5 paid 10", record.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ILoggerExtension_MessageWithBraces_MatchesPlainMel(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);
        ILogger plain = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Plain");
        plain.LogInformation("literal {{x}}");
        plain.LogInformation("value {V}", "{weird}");
        string[] expected = cap.Records.Where(r => r.Category == "Plain").Select(r => r.Message).ToArray();

        var records = await TestLogging.RunAsync<PayloadAndStateTests>(sp, cap, log =>
        {
            ((ILogger)log).LogInformation("literal {{x}}");
            ((ILogger)log).LogInformation("value {V}", "{weird}");
        });

        Assert.Equal(expected, records.Select(r => r.Message).ToArray());
    }

    [Fact]
    public async Task ILoggerLog_CustomStateWithBraces_IsLiteral()
    {
        var (sp, cap) = TestLogging.Build(async: false);

        var records = await TestLogging.RunAsync<PayloadAndStateTests>(sp, cap,
            log => log.Log(LogLevel.Information, default, "raw {x}", null, (s, _) => s));

        Assert.Equal("raw {x}", Assert.Single(records).Message);
    }

    private sealed class Node
    {
        public string Name { get; set; } = string.Empty;

        public Node? Self { get; set; }
    }
}
