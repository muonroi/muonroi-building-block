namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Abstractions.Models;
using Muonroi.Logging.Ecs;
using Muonroi.Logging.Masking;
using Xunit;

[Collection("SelfDiagnostics")]
public sealed class EcsFileSinkTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mlog-ecsfile-" + Guid.NewGuid().ToString("N"));
    private readonly List<MEcsFileSink> _sinks = [];

    public void Dispose()
    {
        foreach (MEcsFileSink sink in _sinks)
        {
            sink.Dispose();
        }

        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private MEcsFileSink Sink(long maxFileBytes = 100 * 1024 * 1024, int retained = 10, string? directory = null)
    {
        var sink = new MEcsFileSink(
            new MEcsFileOptions { Directory = directory ?? _dir, MaxFileBytes = maxFileBytes, RetainedFiles = retained, ServiceName = "svc" },
            new MLogMasker(new MLogMaskingOptions()));
        _sinks.Add(sink);
        return sink;
    }

    private static LogEvent Event(string template = "order {OrderId}", object?[]? properties = null, LogLevel level = LogLevel.Information, Exception? exception = null) =>
        new() { MessageTemplate = template, Level = level, CategoryName = "Orders", Properties = properties ?? [42], Exception = exception, Timestamp = DateTimeOffset.UtcNow };

    private string[] Files() => Directory.GetFiles(_dir, "*.ndjson").OrderBy(f => f, StringComparer.Ordinal).ToArray();

    private static string[] Lines(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    [Fact]
    public void Write_ThenFlush_ProducesOneEcsLinePerRecord()
    {
        MEcsFileSink sink = Sink();
        sink.Write(Event());
        sink.Write(Event("payment failed", [], LogLevel.Error, new InvalidOperationException("card declined")));
        sink.Flush(durable: false);

        string[] lines = Lines(Assert.Single(Files()));

        Assert.Equal(2, lines.Length);
        using JsonDocument first = JsonDocument.Parse(lines[0]);
        using JsonDocument second = JsonDocument.Parse(lines[1]);
        Assert.Equal("order 42", first.RootElement.GetProperty("message").GetString());
        Assert.Equal("info", first.RootElement.GetProperty("log.level").GetString());
        // B2: extra scalars are always strings, so a path keeps one JSON type.
        Assert.Equal("42", first.RootElement.GetProperty("extra").GetProperty("OrderId").GetString());
        Assert.Equal("error", second.RootElement.GetProperty("log.level").GetString());
        Assert.Contains("card declined", second.RootElement.GetRawText());
    }

    [Fact]
    public void Rotation_AtMaxFileBytes_NewFileNoRename()
    {
        MEcsFileSink sink = Sink(maxFileBytes: 600);
        sink.Write(Event());
        sink.Flush(durable: false);
        string firstFile = Assert.Single(Files());

        for (int i = 0; i < 9; i++)
        {
            sink.Write(Event());
        }

        sink.Flush(durable: false);

        string[] files = Files();
        Assert.True(files.Length > 1, $"expected rotation, got {files.Length} file(s)");
        Assert.Contains(firstFile, files);
        Assert.All(files, f => Assert.True(new FileInfo(f).Length <= 600 || Lines(f).Length == 1, $"{f} is {new FileInfo(f).Length} bytes"));
        Assert.Equal(10, files.Sum(f => Lines(f).Length));
    }

    [Fact]
    public void Retention_KeepsNewestFiles()
    {
        MEcsFileSink sink = Sink(maxFileBytes: 1, retained: 3);
        var seen = new List<string>();
        for (int i = 0; i < 6; i++)
        {
            sink.Write(Event());
            sink.Flush(durable: false);
            seen.AddRange(Files().Except(seen));
        }

        Assert.Equal(seen.OrderBy(f => f, StringComparer.Ordinal).TakeLast(3), Files());
    }

    [Fact]
    public void Rotation_WhileOldFileIsOpenByReader()
    {
        MEcsFileSink sink = Sink(maxFileBytes: 1, retained: 1);
        sink.Write(Event());
        sink.Flush(durable: false);
        string held = Assert.Single(Files());
        using var shipper = new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        Exception? thrown = Record.Exception(() =>
        {
            sink.Write(Event());
            sink.Write(Event());
            sink.Flush(durable: false);
        });

        Assert.Null(thrown);
        Assert.Contains(Files(), f => f != held && Lines(f).Length == 1);
    }

    [Fact]
    public void Retention_IgnoresOtherPrefixes_AndNeverDeletesTheCurrentFile()
    {
        Directory.CreateDirectory(_dir);
        for (int i = 0; i < 3; i++)
        {
            File.WriteAllText(Path.Combine(_dir, $"muonroi-audit-2026121{i}-000000-000.ndjson"), "{}\n");
        }

        MEcsFileSink sink = Sink(retained: 3);
        sink.Write(Event());
        sink.Write(Event());
        sink.Flush(durable: true);

        Assert.Equal(3, Directory.GetFiles(_dir, "muonroi-audit-*.ndjson").Length);
        string current = Assert.Single(Files(), f => !Path.GetFileName(f).StartsWith("muonroi-audit-", StringComparison.Ordinal));
        Assert.Equal(2, Lines(current).Length);
    }

    [Fact]
    public void Rotation_FsyncsTheClosedFile()
    {
        MEcsFileSink sink = Sink(maxFileBytes: 1);
        sink.Write(Event());
        sink.Write(Event());
        sink.Write(Event());
        sink.Flush(durable: true);

        // Two rotations close two files durably, then the final durable flush: the receipt covers every file.
        Assert.Equal(3, sink.DurableFlushCount);
    }

    [Fact]
    public void DeletedCurrentFile_DurableFlushThrows_ThenNextWriteStartsANewFile()
    {
        MEcsFileSink sink = Sink();
        sink.Write(Event());
        sink.Flush(durable: true);
        string first = Assert.Single(Files());
        File.Delete(first);
        sink.Write(Event());

        var ex = Assert.Throws<Muonroi.Core.Abstractions.Exceptions.MTransientException>(() => sink.Flush(durable: true));
        Assert.IsType<FileNotFoundException>(ex.InnerException);

        sink.Write(Event());
        sink.Flush(durable: true);
        Assert.Single(Lines(Assert.Single(Files())));
    }

    [Fact]
    public void FailedFlushOnRotation_DoesNotWedgeTheSink()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Needs a mandatory byte-range lock to make the flush fail; Linux locks are advisory.
        }

        MEcsFileSink sink = Sink(maxFileBytes: 4096);
        sink.Write(Event());
        sink.Flush(durable: false);
        string first = Assert.Single(Files());
        long flushed = new FileInfo(first).Length;
        sink.Write(Event());

        using (var locker = new FileStream(first, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            locker.Lock(0, long.MaxValue);
            Assert.ThrowsAny<IOException>(() =>
            {
                for (int i = 0; i < 20; i++)
                {
                    sink.Write(Event()); // fills the file until rotation must flush the locked one
                }
            });
            locker.Unlock(0, long.MaxValue);
        }

        Exception? next = Record.Exception(() =>
        {
            sink.Write(Event());
            sink.Flush(durable: true);
        });

        Assert.Null(next);
        Assert.True(flushed > 0);
    }

    [Fact]
    public void Write_UnwritableDirectory_Throws()
    {
        Directory.CreateDirectory(_dir);
        string notADirectory = Path.Combine(_dir, "plain-file");
        File.WriteAllText(notADirectory, "x");
        MEcsFileSink sink = Sink(directory: notADirectory);

        Assert.ThrowsAny<IOException>(() =>
        {
            sink.Write(Event());
            sink.Flush(durable: true);
        });
    }
}
