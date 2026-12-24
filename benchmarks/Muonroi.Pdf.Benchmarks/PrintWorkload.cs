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

    public static async Task<int> RunAsync(string[] args, Func<string, Task<byte[]>> render)
    {
        TextWriter errorsOutput = Console.Error;
        TextWriter report = Console.Out;
        if (args.Length != 4 || !int.TryParse(args[1], out int rows) || rows is < 1 or > 1000 ||
            !int.TryParse(args[2], out int workers) || workers is < 1 or > 64 ||
            !int.TryParse(args[3], out int count) || count < workers || count > 10000 || count % workers != 0)
        {
            errorsOutput.WriteLine("Usage: --print-load rows workers count (count must be a multiple of workers)");
            return 2;
        }

        string html = Html(rows);
        ThreadPool.GetMinThreads(out int min, out int ports);
        ThreadPool.SetMinThreads(Math.Max(min, workers + 1), ports);
        var clock = Stopwatch.StartNew();
        byte[] first = await render(html);
        double coldMs = clock.Elapsed.TotalMilliseconds;
        if (Environment.GetEnvironmentVariable("PDF_SAMPLE") is { Length: > 0 } sample)
            await File.WriteAllBytesAsync(sample, first);
        for (int i = 0; i < 5; i++) await render(html);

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
                    byte[] pdf = await render(html).ConfigureAwait(false);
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
        clock.Restart();
        start.SetResult();
        await Task.WhenAll(tasks);
        clock.Stop();
        long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        Array.Sort(samples);
        report.WriteLine(JsonSerializer.Serialize(new
        {
            rows, workers, count, errors, coldMs, medianMs = (samples[(count - 1) / 2] + samples[count / 2]) / 2,
            p95Ms = samples[(int)Math.Ceiling(count * 0.95) - 1],
            documentsPerSecond = (count - errors) / clock.Elapsed.TotalSeconds,
            managedBytesPerRequest = bytes / count, cpuMsPerRequest = cpuMs / count,
            peakWorkingSetBytes = process.PeakWorkingSet64, sampleBytes = first.Length
        }));
        return errors == 0 ? 0 : 1;
    }
}
