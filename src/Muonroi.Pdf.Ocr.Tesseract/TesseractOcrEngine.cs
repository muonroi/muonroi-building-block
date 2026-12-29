// Typed Pdf* exceptions are the public error contract.
#pragma warning disable MSTD0001, MSTD0002
namespace Muonroi.Pdf.Ocr.Tesseract;

/// <summary>Options for <see cref="TesseractOcrEngine"/>.</summary>
public sealed record TesseractOcrOptions
{
    /// <summary>Path or name of the tesseract executable. Default "tesseract" (PATH lookup).</summary>
    public string ExecutablePath { get; init; } = "tesseract";

    /// <summary>Optional tessdata directory (passed as --tessdata-dir).</summary>
    public string? TessdataPath { get; init; }

    /// <summary>Tesseract page segmentation mode (--psm). Default 3 (fully automatic).</summary>
    public int PageSegmentationMode { get; init; } = 3;

    /// <summary>Per-page timeout. Default 120 seconds.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(120);
}

/// <summary>
/// Thrown when the tesseract executable or a requested language pack is not
/// available on the host. Tesseract is an optional native dependency: install
/// it (e.g. <c>apt install tesseract-ocr tesseract-ocr-vie</c>) or register a
/// different <see cref="IPdfOcrEngine"/>.
/// </summary>
public sealed class TesseractNotAvailableException(string message, Exception? inner = null)
    : PdfException("ocr.tesseract-unavailable", message, message, inner);

/// <summary>
/// <see cref="IPdfOcrEngine"/> adapter invoking the Tesseract OCR CLI as an
/// external process (PNG on stdin, TSV word boxes/confidences on stdout).
/// Vietnamese + English by default (<c>-l vie+eng</c>). The native binary and
/// language data are NOT bundled with this package; see
/// <see cref="IsAvailableAsync"/> to probe the host.
/// </summary>
public sealed class TesseractOcrEngine(TesseractOcrOptions? options = null) : IPdfOcrEngine
{
    private readonly TesseractOcrOptions _options = options ?? new TesseractOcrOptions();

    /// <inheritdoc/>
    public async Task<PdfOcrResult> RecognizeAsync(PdfOcrImage image, PdfOcrOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(options);
        string languages = LanguageCodes(options.Languages);
        var args = new List<string>
        {
            "stdin", "stdout",
            "--psm", _options.PageSegmentationMode.ToString(CultureInfo.InvariantCulture),
            "-l", languages,
            "--dpi", ((int)Math.Round(image.Dpi)).ToString(CultureInfo.InvariantCulture),
        };
        if (_options.TessdataPath is { } tessdata)
        {
            args.Add("--tessdata-dir");
            args.Add(tessdata);
        }
        args.Add("tsv");
        string tsv = await RunAsync(args, image.Png, cancellationToken).ConfigureAwait(false);
        return ParseTsv(tsv);
    }

    /// <summary>
    /// Probe whether tesseract runs and which languages are installed.
    /// Returns (false, empty) instead of throwing when unavailable.
    /// </summary>
    public async Task<(bool Available, IReadOnlyList<string> Languages)> IsAvailableAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var args = new List<string> { "--list-langs" };
            if (_options.TessdataPath is { } tessdata)
            {
                args.Add("--tessdata-dir");
                args.Add(tessdata);
            }
            string output = await RunAsync(args, stdin: null, cancellationToken)
                .ConfigureAwait(false);
            string[] languages = output.Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0
                    && !line.StartsWith("List of", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return (true, languages);
        }
        catch (TesseractNotAvailableException)
        {
            return (false, []);
        }
    }

    internal static string LanguageCodes(PdfOcrLanguages languages)
    {
        var codes = new List<string>();
        if (languages.HasFlag(PdfOcrLanguages.Vietnamese)) codes.Add("vie");
        if (languages.HasFlag(PdfOcrLanguages.English)) codes.Add("eng");
        return codes.Count == 0 ? "eng" : string.Join("+", codes);
    }

    internal static PdfOcrResult ParseTsv(string tsv)
    {
        var words = new List<PdfOcrWord>();
        string[] lines = tsv.Split('\n');
        for (int i = 1; i < lines.Length; i++)
        {
            string[] fields = lines[i].TrimEnd('\r').Split('\t');
            if (fields.Length < 12) continue;
            // level, page, block, par, line, word, left, top, width, height, conf, text
            if (!int.TryParse(fields[0], out int level) || level != 5) continue;
            string text = fields[11].Trim();
            if (text.Length == 0) continue;
            int.TryParse(fields[2], out int block);
            int.TryParse(fields[3], out int paragraph);
            int.TryParse(fields[4], out int line);
            int.TryParse(fields[6], out int left);
            int.TryParse(fields[7], out int top);
            int.TryParse(fields[8], out int width);
            int.TryParse(fields[9], out int height);
            double.TryParse(fields[10], NumberStyles.Float,
                CultureInfo.InvariantCulture, out double confidence);
            words.Add(new PdfOcrWord(text, new PdfOcrBox(left, top, width, height),
                Math.Clamp(confidence, 0, 100), block, paragraph, line));
        }
        return new PdfOcrResult(words);
    }

    private async Task<string> RunAsync(List<string> args, byte[]? stdin,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _options.ExecutablePath,
            RedirectStandardInput = stdin is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string arg in args) startInfo.ArgumentList.Add(arg);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        Process process;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new TesseractNotAvailableException(
                    $"Could not start '{_options.ExecutablePath}'.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
            or FileNotFoundException or DirectoryNotFoundException)
        {
            throw new TesseractNotAvailableException(
                $"Tesseract executable '{_options.ExecutablePath}' was not found. " +
                "Install it (Debian/Ubuntu: apt install tesseract-ocr tesseract-ocr-vie; " +
                "Alpine: apk add tesseract-ocr tesseract-ocr-data-vie) or set " +
                "TesseractOcrOptions.ExecutablePath.", ex);
        }
        using (process)
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            if (stdin is not null)
            {
                await process.StandardInput.BaseStream.WriteAsync(stdin, timeout.Token)
                    .ConfigureAwait(false);
                process.StandardInput.Close();
            }
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* already exited */ }
                throw new PdfFormatException("ocr.tesseract-timeout",
                    $"Tesseract did not finish within {_options.Timeout}.");
            }
            string output = await stdout.ConfigureAwait(false);
            string error = await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                if (error.Contains("Failed loading language", StringComparison.OrdinalIgnoreCase)
                    || error.Contains("Error opening data file", StringComparison.OrdinalIgnoreCase))
                {
                    throw new TesseractNotAvailableException(
                        "Tesseract language data is missing for the requested languages " +
                        "(Vietnamese needs the 'vie' pack: apt install tesseract-ocr-vie). " +
                        $"Tesseract said: {error.Trim()}");
                }
                throw new PdfFormatException("ocr.tesseract-failed",
                    $"Tesseract exited with code {process.ExitCode}: {error.Trim()}");
            }
            return output;
        }
    }
}

/// <summary>Dependency-injection registration for the Tesseract OCR engine.</summary>
public static class TesseractOcrServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="TesseractOcrEngine"/> as the
    /// <see cref="IPdfOcrEngine"/> plus the OCR pipeline (<c>AddPdfOcr</c>).
    /// </summary>
    public static IServiceCollection AddTesseractOcr(this IServiceCollection services,
        TesseractOcrOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(options ?? new TesseractOcrOptions());
        services.TryAddSingleton<IPdfOcrEngine, TesseractOcrEngine>();
        return services.AddPdfOcr();
    }
}
