using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Muonroi.Pdf.Benchmarks;

internal static class PrintWorkload
{
    internal static string Html(int rows)
    {
        var html = new StringBuilder("""
            <html><head><meta charset="utf-8"><style>
            body{font-family:Arial;font-size:10pt;margin:0}
            table{width:100%;table-layout:fixed;border-collapse:collapse}
            td,th{border:1px solid #444;padding:4px}th{background:#eee}
            </style></head><body><h2>Phiếu đăng ký vận chuyển</h2>
            <p>Ngày giao hàng 24/12/2026</p>
            <table><thead><tr><th>Mã</th><th>Lô hàng</th><th>Cảng</th><th>Khối lượng</th></tr></thead><tbody>
            """);
        for (int i = 1; i <= rows; i++)
            html.Append($"<tr><td>ITEM{i:D4}</td><td>LOT-{i:D5}</td><td>Hải Phòng</td><td>{i * 100} kg</td></tr>");
        return html.Append("</tbody></table><p>Người đăng ký</p></body></html>").ToString();
    }

    private static string PagedHtml(int pages)
    {
        var html = new StringBuilder("""
            <html><head><meta charset="utf-8"><style>
            body{font-family:Arial;font-size:10pt;margin:0}
            table{width:100%;table-layout:fixed;border-collapse:collapse}
            td{border:1px solid #444;padding:4px}
            </style></head><body>
            """);
        for (int i = 1; i <= pages; i++)
        {
            html.Append(i == 1 ? "<div>" : "<div style='page-break-before:always'>");
            html.Append($"<h2>Phiếu vận chuyển SHEET{i:D5}</h2><p>Hải Phòng</p><table>");
            for (int row = 1; row <= 3; row++)
                html.Append($"<tr><td>LINE{row}</td><td>LOT{i:D5}</td><td>{row * 100} kg</td></tr>");
            html.Append($"</table><p>APPROVED{i:D5}</p></div>");
        }
        return html.Append("</body></html>").ToString();
    }

    private static async Task<int> PrintPagesAsync(string[] args, Func<string, Task<byte[]>> render,
        TextWriter report, TextWriter errorsOutput)
    {
        if (args.Length != 2 || !int.TryParse(args[1], out int pages) || pages < 1)
        {
            errorsOutput.WriteLine("Usage: --print-pages <positive page count>");
            return 2;
        }

        string html = PagedHtml(pages);
        string warmup = PagedHtml(5);
        for (int i = 0; i < 3; i++) await render(warmup);
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        long before = GC.GetTotalAllocatedBytes(true);
        var watch = Stopwatch.StartNew();
        try
        {
            byte[] pdf = await render(html);
            watch.Stop();
            long allocated = GC.GetTotalAllocatedBytes(true) - before;
            double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            long peak = process.PeakWorkingSet64;
            await using var output = new FileStream("report.pdf", FileMode.CreateNew, FileAccess.Write);
            await output.WriteAsync(pdf);
            report.WriteLine(JsonSerializer.Serialize(new
            {
                pages, elapsedMs = watch.Elapsed.TotalMilliseconds, cpuMs,
                managedBytes = allocated, peakWorkingSetBytes = peak,
                inputBytes = Encoding.UTF8.GetByteCount(html), pdfBytes = pdf.Length
            }));
            return 0;
        }
        catch (Exception err)
        {
            errorsOutput.WriteLine($"[PrintWorkload] single {pages}-page render failed: {err.Message}");
            return 1;
        }
    }

    public static async Task<int> RunAsync(string[] args, Func<string, Task<byte[]>> render)
    {
        TextWriter errorsOutput = Console.Error;
        TextWriter report = Console.Out;
        if (args.FirstOrDefault() == "--print-pages")
            return await PrintPagesAsync(args, render, report, errorsOutput);

        if (args.Length == 4 && args[0] == "--print-soak")
        {
            if (!int.TryParse(args[3], out int seconds) || seconds is < 1 or > 86400) return 2;
            var timer = Stopwatch.StartNew();
            do
            {
                int status = await RunAsync(["--print-load", args[1], args[2], "512"], render);
                if (status != 0) return status;
            } while (timer.Elapsed.TotalSeconds < seconds);
            return 0;
        }

        bool batch = args.Length > 0 && args[0] == "--print-batch";
        if (args.Length != 4 || !int.TryParse(args[1], out int rows) || rows is < 1 or > 1000 ||
            !int.TryParse(args[2], out int workers) || workers is < 1 or > 64 ||
            !int.TryParse(args[3], out int count) || count < workers || count > 10000)
        {
            errorsOutput.WriteLine("Usage: --print-load|--print-batch rows workers count");
            return 2;
        }

        // A private fixture folder is mounted read-only in the offline container.
        // Bind only the unique job identifier here. Bind all business data beforehand.
        string[]? forms = null;
        if (batch && Environment.GetEnvironmentVariable("PDF_BATCH_FORMS") is { Length: > 0 } directory)
        {
            forms = Directory.EnumerateFiles(directory, "*.html").Order(StringComparer.Ordinal)
                .Select(File.ReadAllText).ToArray();
            if (forms.Length == 0 || forms.Any(form => !form.Contains("{{jobId}}", StringComparison.Ordinal)))
            {
                errorsOutput.WriteLine("Each batch form requires a visible {{jobId}} field.");
                return 2;
            }
        }
        string html = forms is null ? Html(rows) : forms[0].Replace("{{jobId}}", "JOB0000000", StringComparison.Ordinal);
        ThreadPool.GetMinThreads(out int min, out int ports);
        ThreadPool.SetMinThreads(Math.Max(min, workers + 1), ports);
        var clock = Stopwatch.StartNew();
        byte[] first = await render(html);
        double coldMs = clock.Elapsed.TotalMilliseconds;
        if (Environment.GetEnvironmentVariable("PDF_SAMPLE") is { Length: > 0 } sample)
            await File.WriteAllBytesAsync(sample, first);
        for (int i = 0; i < 5; i++) await render(html);

        int offset = 0;
        if (batch)
        {
            if (!int.TryParse(Environment.GetEnvironmentVariable("PDF_OFFSET"), out offset) || offset is < 0 or > 1000000)
                return 2;
            report.WriteLine("READY");
            if (await Console.In.ReadLineAsync() != "GO") return 2;
        }
        var samples = new double[count];
        int errors = 0;
        using var process = Process.GetCurrentProcess();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, workers).Select(async worker =>
        {
            await start.Task.ConfigureAwait(false);
            for (int i = worker; i < count; i += workers)
            {
                long begin = Stopwatch.GetTimestamp();
                try
                {
                    string id = batch ? $"JOB{offset + i + 1:D7}" : string.Empty;
                    string input = forms is not null
                        ? forms[(offset + i) % forms.Length].Replace("{{jobId}}", id, StringComparison.Ordinal)
                        : batch ? html.Replace("24/12/2026", id, StringComparison.Ordinal) : html;
                    byte[] pdf = await render(input).ConfigureAwait(false);
                    if (batch)
                    {
                        using var output = new FileStream(id + ".pdf", FileMode.CreateNew, FileAccess.Write);
                        output.Write(pdf);
                    }
                    if (!pdf.AsSpan().StartsWith("%PDF-"u8) || pdf.AsSpan().IndexOf("%%EOF"u8) < 0)
                        Interlocked.Increment(ref errors);
                }
                catch (Exception err)
                {
                    errorsOutput.WriteLine($"[PrintWorkload] render {i} failed: {err.Message}");
                    Interlocked.Increment(ref errors);
                }
                samples[i] = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            }
        }).ToArray();
        long allocated = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        TimeSpan paused = GC.GetTotalPauseDuration();
        clock.Restart();
        start.SetResult();
        await Task.WhenAll(tasks);
        clock.Stop();
        long finished = Stopwatch.GetTimestamp();
        double pauseMs = (GC.GetTotalPauseDuration() - paused).TotalMilliseconds;
        long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        Array.Sort(samples);
        report.WriteLine(JsonSerializer.Serialize(new
        {
            rows, workers, count, errors, coldMs, medianMs = (samples[(count - 1) / 2] + samples[count / 2]) / 2,
            p95Ms = samples[(int)Math.Ceiling(count * 0.95) - 1],
            p99Ms = samples[(int)Math.Ceiling(count * 0.99) - 1],
            elapsedMs = clock.Elapsed.TotalMilliseconds, finishedSeconds = finished / (double)Stopwatch.Frequency,
            gen0 = GC.CollectionCount(0) - gen0, gen1 = GC.CollectionCount(1) - gen1, gen2 = GC.CollectionCount(2) - gen2,
            pauseMs, heapBytes = GC.GetGCMemoryInfo().HeapSizeBytes, workingSetBytes = process.WorkingSet64,
            lohBytes = LargeObjectHeapBytes(),
            serviceMs = batch ? samples : null,
            documentsPerSecond = (count - errors) / clock.Elapsed.TotalSeconds,
            managedBytesPerRequest = bytes / count, cpuMsPerRequest = cpuMs / count,
            peakWorkingSetBytes = process.PeakWorkingSet64, sampleBytes = first.Length
        }));
        return errors == 0 ? 0 : 1;
    }

    private static long? LargeObjectHeapBytes()
    {
        var generations = GC.GetGCMemoryInfo().GenerationInfo;
        return generations.Length > 3 ? generations[3].SizeAfterBytes : null;
    }
}
