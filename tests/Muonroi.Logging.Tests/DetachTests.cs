namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Logging.Abstractions;
using Muonroi.Logging.Masking;
using Muonroi.Logging.Payload;
using Muonroi.Logging.Tests.Support;
using Xunit;

public class DetachTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Info_SensitivePlaceholder_IsMasked(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);

        var records = await TestLogging.RunAsync<DetachTests>(sp, cap, log => log.Info("login {Password}", "p@ss"));

        string message = Assert.Single(records).Message;
        Assert.DoesNotContain("p@ss", message);
        Assert.Contains("login ***", message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Info_DestructuredObject_IsMaskedJson(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);

        var records = await TestLogging.RunAsync<DetachTests>(sp, cap, log => log.Info("user {@User}", new { Name = "bob", Token = "t1" }));

        string message = Assert.Single(records).Message;
        Assert.Contains("bob", message);
        Assert.DoesNotContain("t1", message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BeginProperty_SensitiveKey_IsMaskedInScope(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);

        var records = await TestLogging.RunAsync<DetachTests>(sp, cap, log =>
        {
            using (log.BeginProperty("access_token", "abc"))
            {
                log.Info("call");
            }
        });

        Assert.Equal("***", Assert.Single(records).Scope["access_token"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ErrorContext_RequestPayload_IsMasked(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);

        var records = await TestLogging.RunAsync<DetachTests>(sp, cap, log =>
            log.ErrorContext(new InvalidOperationException("boom"), "m", request: new { Password = "x" }));

        string message = Assert.Single(records).Message;
        Assert.Contains("\"Password\":\"***\"", message);
        Assert.DoesNotContain("\"Password\":\"x\"", message);
    }

    [Fact]
    public async Task Async_MutationAfterLog_DoesNotChangeRecord()
    {
        var (sp, cap) = TestLogging.Build(async: true);
        IMLog<DetachTests> log = sp.GetRequiredService<IMLog<DetachTests>>();
        var dto = new Box { Value = "before" };

        // The processor is not running yet, so the record is still queued when the caller mutates the object.
        log.Info("{@Dto}", dto);
        dto.Value = "after";

        List<IHostedService> hosted = sp.GetServices<IHostedService>().ToList();
        foreach (IHostedService h in hosted)
        {
            await h.StartAsync(default);
        }

        foreach (IHostedService h in hosted)
        {
            await h.StopAsync(default);
        }

        string message = Assert.Single(cap.Records, r => r.Category == typeof(DetachTests).FullName).Message;
        Assert.Contains("before", message);
        Assert.DoesNotContain("after", message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BeginProperty_ObjectValue_IsMaskedForAnyLogger(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);
        Microsoft.Extensions.Logging.ILogger plain = sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DetachTests>>();

        var records = await TestLogging.RunAsync<DetachTests>(sp, cap, log =>
        {
            using (log.BeginProperty("request", new LoginDto("bob", "p@ss-obj")))
            {
                log.Info("call");
                Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(plain, "plain call");
            }
        });

        Assert.Equal(2, records.Count);
        Assert.All(records, r =>
        {
            Assert.Contains("bob", r.Scope["request"]);
            Assert.DoesNotContain("p@ss-obj", r.Scope["request"]);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Info_TemplateLiteralSecret_IsMasked(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);

        var records = await TestLogging.RunAsync<DetachTests>(sp, cap, log =>
        {
            log.Info("Login failed password=hunter2 Bearer abcdefghijklmnop");
            log.Info("pwd=hunter3 for {User}", "bob");
        });

        Assert.Equal(2, records.Count);
        Assert.All(records, r =>
        {
            Assert.DoesNotContain("hunter", r.Message);
            Assert.DoesNotContain("abcdefghijklmnop", r.Message);
        });
        Assert.Contains(records, r => r.Message.Contains("bob"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Info_NullParamsArray_StillLogs(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);

        var records = await TestLogging.RunAsync<DetachTests>(sp, cap, log => log.Info("value {V}", null!));

        Assert.Single(records);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Info_IntegerCardNumber_IsMasked(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);

        var records = await TestLogging.RunAsync<DetachTests>(sp, cap, log => log.Info("Paid {Amount} with {Card}", 10, 4111111111111111L));

        string message = Assert.Single(records).Message;
        Assert.DoesNotContain("4111111111111111", message);
        Assert.Contains("Paid 10", message);
    }

    [Fact]
    public void Args_HugeString_IsOmitted()
    {
        var masker = new MLogMasker(new MLogMaskingOptions());
        var serializer = new MLogPayloadSerializer(new MLogPayloadOptions(), masker);

        object?[] result = MLogDetach.Args("{Text}", [new string('x', 100_000)], masker, serializer);

        Assert.Equal("[OMITTED: string of 100000 chars]", result[0]);
    }

    [Fact]
    public void Args_UsesPlaceholderNameAsKey()
    {
        var masker = new MLogMasker(new MLogMaskingOptions());
        var serializer = new MLogPayloadSerializer(new MLogPayloadOptions(), masker);

        object?[] result = MLogDetach.Args("a {{x}} {UserName} {$Pin,5} {@Order:j} {Extra}", ["bob", 1234, new { Id = 7 }, 3.5, "unused"], masker, serializer);

        Assert.Equal("bob", result[0]);
        Assert.Equal("***", result[1]);
        Assert.Equal("{\"Id\":7}", Assert.IsType<MLogJson>(result[2]).Json);
        Assert.Equal(3.5, result[3]);
        Assert.Equal("unused", result[4]);
    }

    [Fact]
    public void Scope_NonScalarBecomesJson_SensitiveKeyMasked()
    {
        var masker = new MLogMasker(new MLogMaskingOptions());
        var serializer = new MLogPayloadSerializer(new MLogPayloadOptions(), masker);

        IReadOnlyDictionary<string, object?> result = MLogDetach.Scope(
            new Dictionary<string, object?> { ["scope"] = new[] { "a", "b" }, ["secret"] = "s", ["n"] = 5 }, masker, serializer);

        Assert.Equal("[\"a\",\"b\"]", Assert.IsType<MLogJson>(result["scope"]).Json);
        Assert.Equal("***", result["secret"]);
        Assert.Equal(5, result["n"]);
    }

    private sealed record LoginDto(string User, string Password);

    private sealed class Box
    {
        public string Value { get; set; } = string.Empty;
    }
}
