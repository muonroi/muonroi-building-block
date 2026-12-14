namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Extensions.Options;
using Muonroi.Logging.Masking;
using Muonroi.Logging.Payload;
using Xunit;

public class PayloadSerializerTests
{
    private static MLogPayloadSerializer Create(MLogPayloadOptions? options = null)
        => new(options ?? new MLogPayloadOptions(), new MLogMasker(new MLogMaskingOptions()));

    [Fact]
    public void Serialize_SmallObject_IsExactAndMaskedByKey()
    {
        MLogJson json = Create().Serialize(new { Id = 1, Password = "x" });

        Assert.Equal("{\"Id\":1,\"Password\":\"***\"}", json.Json);
        Assert.Equal(json.Json, json.ToString());
    }

    [Fact]
    public void Serialize_SensitiveNumericProperty_IsMasked()
    {
        Assert.Equal("{\"Pin\":\"***\"}", Create().Serialize(new { Pin = 1234 }).Json);
    }

    [Fact]
    public void Serialize_OverSerializationLimit_IsSampled()
    {
        var options = new MLogPayloadOptions { SerializationLimit = 65_536 };
        MLogPayloadSerializer serializer = Create(options);
        List<Item> items = Enumerable.Range(0, 20_000).Select(i => new Item { Id = i, Name = "item-" + i }).ToList();
        serializer.Serialize(new List<Item> { new() { Id = 0, Name = "warm" } });

        long before = GC.GetAllocatedBytesForCurrentThread();
        MLogJson json = serializer.Serialize(items);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(Encoding.UTF8.GetByteCount(json.Json) <= options.MaxBytes);
        Assert.Contains("\"[+19997 more]\"", json.Json);
        Assert.True(allocated < 4 * 1024 * 1024, $"allocated {allocated} bytes");
        using var document = System.Text.Json.JsonDocument.Parse(json.Json);
    }

    [Fact]
    public void Serialize_SampleStillTooLarge_IsOmitted()
    {
        var options = new MLogPayloadOptions { MaxBytes = 64 };
        MLogJson json = Create(options).Serialize(new { A = new string('a', 200) });

        Assert.Contains("\"_omitted\":\"payload exceeds limit\"", json.Json);
        Assert.Contains("\"_type\"", json.Json);
    }

    [Fact]
    public void Serialize_LongString_IsOmitted()
    {
        MLogJson json = Create().Serialize(new { Text = new string('x', 10_000) });

        Assert.Contains("\"[OMITTED: string of 10000 chars]\"", json.Json);
    }

    [Fact]
    public void Serialize_SpecialTypes_UseMarkers()
    {
        MLogJson json = Create().Serialize(new
        {
            T = typeof(int),
            D = (Action)(() => { }),
            S = Stream.Null,
            C = CancellationToken.None
        });

        Assert.Contains("\"[TYPE: System.Int32]\"", json.Json);
        Assert.Contains("\"[DELEGATE]\"", json.Json);
        Assert.Contains("\"[STREAM]\"", json.Json);
        Assert.Contains("\"[CANCELLATION_TOKEN]\"", json.Json);
    }

    [Fact]
    public void Serialize_Task_IsMarkerAndDoesNotBlock()
    {
        var pending = new TaskCompletionSource<int>();

        MLogJson json = Create().Serialize(new { Work = pending.Task });

        Assert.Contains("\"[TASK]\"", json.Json);
    }

    [Fact]
    public void Serialize_ThrowingGetter_ReturnsErrorMarkerWithoutMessage()
    {
        MLogJson json = Create().Serialize(new Throwing());

        Assert.Contains("\"_error\"", json.Json);
        Assert.Contains("InvalidOperationException", json.Json);
        Assert.DoesNotContain("secret", json.Json);
        Assert.DoesNotContain("4111111111111111", json.Json);
    }

    [Fact]
    public void Serialize_NineLevels_StillWorks()
    {
        var payload = new { A = new { B = new { C = new { D = new { E = new { F = new { G = new { H = new { I = 9 } } } } } } } } };

        Assert.Contains("\"I\":9", Create().Serialize(payload).Json);
    }

    [Fact]
    public void Serialize_ContentInsideValues_IsMasked()
    {
        MLogJson json = Create().Serialize(new { Note = "card 4111111111111111", Data = new Dictionary<string, string> { ["token"] = "t1" } });

        Assert.DoesNotContain("4111111111111111", json.Json);
        Assert.DoesNotContain("t1", json.Json);
    }

    [Fact]
    public void Serialize_SensitiveKeyWithStructuredValue_IsMasked()
    {
        string json = Create().Serialize(new
        {
            Bag = new Dictionary<string, object> { ["password"] = new[] { "p@ss-arr" }, ["pin"] = 4321 },
            Secret = new { Value = "s3" }
        }).Json;

        Assert.DoesNotContain("p@ss-arr", json);
        Assert.DoesNotContain("4321", json);
        Assert.DoesNotContain("s3\"", json);
    }

    [Fact]
    public void Serialize_LargeByteArray_IsMarkerAndBounded()
    {
        MLogPayloadSerializer serializer = Create();
        var payload = new { Blob = new byte[20_000_000] };
        serializer.Serialize(new { Blob = new byte[1] });

        long before = GC.GetAllocatedBytesForCurrentThread();
        MLogJson json = serializer.Serialize(payload);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Contains("\"[BINARY: 20000000 bytes]\"", json.Json);
        Assert.True(allocated < 4 * 1024 * 1024, $"allocated {allocated} bytes");
    }

    [Fact]
    public void Resolver_DiConstructor_UsesConfiguredLimits()
    {
        var resolver = new MLogArgumentResolver(
            Options.Create(new MLogMaskingOptions()),
            Options.Create(new MLogPayloadOptions { MaxStringLength = 5 }));

        string result = Assert.IsType<string>(resolver.Resolve(new { Text = "123456" }));

        Assert.Contains("[OMITTED: string of 6 chars]", result);
    }

    private sealed class Item
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    private sealed class Throwing
    {
        public int Ok => 1;

        public string Bad => throw new InvalidOperationException("secret 4111111111111111");
    }
}
