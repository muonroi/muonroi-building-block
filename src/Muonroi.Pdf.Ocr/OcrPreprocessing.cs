// Typed Pdf* exceptions are the public error contract.
#pragma warning disable MSTD0001, MSTD0002
namespace Muonroi.Pdf.Ocr;

/// <summary>Binarization strategy applied at the end of OCR preprocessing.</summary>
public enum PdfOcrBinarizationMode
{
    /// <summary>
    /// Decide from image statistics: Sauvola for low-contrast / washed-out
    /// scans, no binarization for clean high-contrast pages (where forcing
    /// binary slightly hurts diacritics). Default.
    /// </summary>
    Auto,

    /// <summary>Keep the (grayscale) image as-is; let the engine threshold.</summary>
    None,

    /// <summary>Global Otsu threshold. Fast; struggles with uneven lighting.</summary>
    Otsu,

    /// <summary>
    /// Adaptive Sauvola threshold (local mean/standard deviation). Best for
    /// degraded scans with shadows, stains or uneven illumination.
    /// </summary>
    Sauvola,
}

/// <summary>
/// Pure-managed image preprocessing applied before OCR recognition. Every
/// step is individually toggleable; the defaults target degraded scans
/// (skew, salt-and-pepper noise, low contrast, low DPI) while leaving clean
/// 300-DPI pages essentially unchanged apart from grayscale conversion.
/// Pipeline order: median denoise → contrast stretch → deskew (projection
/// profile) → border autocrop → upscale → binarize.
/// </summary>
public sealed record PdfOcrPreprocessingOptions
{
    /// <summary>Master switch. Default true.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Estimate skew by projection profile and rotate to level. Default true.</summary>
    public bool Deskew { get; init; } = true;

    /// <summary>Largest skew angle (degrees) searched. Default 10.</summary>
    public double MaxDeskewAngleDegrees { get; init; } = 10;

    /// <summary>Skew below this (degrees) is left alone. Default 0.3.</summary>
    public double MinDeskewAngleDegrees { get; init; } = 0.3;

    /// <summary>Median-filter denoise (salt-and-pepper / speckle). Default true.</summary>
    public bool Denoise { get; init; } = true;

    /// <summary>Median kernel radius; 1 = 3×3 (default), 2 = 5×5.</summary>
    public int MedianRadius { get; init; } = 1;

    /// <summary>Percentile contrast stretch. Default true.</summary>
    public bool ContrastStretch { get; init; } = true;

    /// <summary>Low percentile mapped to black. Default 1.</summary>
    public double ContrastLowPercentile { get; init; } = 1;

    /// <summary>High percentile mapped to white. Default 99.</summary>
    public double ContrastHighPercentile { get; init; } = 99;

    /// <summary>
    /// Crop scanner borders / empty margins to the content bounding box
    /// (plus <see cref="AutoCropMarginPixels"/>). Default true.
    /// </summary>
    public bool AutoCrop { get; init; } = true;

    /// <summary>Margin kept around content when autocropping. Default 16 px.</summary>
    public int AutoCropMarginPixels { get; init; } = 16;

    /// <summary>Upscale low-resolution pages before recognition. Default true.</summary>
    public bool Upscale { get; init; } = true;

    /// <summary>Upscale factor. Default 2.</summary>
    public double UpscaleFactor { get; init; } = 2;

    /// <summary>
    /// Only upscale when the page DPI is below this. Default 250 (so a
    /// 150-DPI scan becomes 300-DPI-equivalent; 300-DPI pages are untouched).
    /// Set to 0 to always upscale.
    /// </summary>
    public double UpscaleBelowDpi { get; init; } = 250;

    /// <summary>Binarization mode. Default <see cref="PdfOcrBinarizationMode.Sauvola"/>.</summary>
    public PdfOcrBinarizationMode Binarization { get; init; } = PdfOcrBinarizationMode.Auto;

    /// <summary>Sauvola window size in output pixels (odd). Default 31.</summary>
    public int SauvolaWindow { get; init; } = 31;

    /// <summary>Sauvola k parameter (0.1–0.5 typical). Default 0.2.</summary>
    public double SauvolaK { get; init; } = 0.2;

    /// <summary>Preprocessing fully disabled (engine sees the raw page).</summary>
    public static PdfOcrPreprocessingOptions None => new() { Enabled = false };

    /// <summary>
    /// Aggressive preset for badly degraded scans: always upscale 2x and
    /// force Sauvola binarization (median stays 3x3 - 5x5 destroys thin
    /// Vietnamese diacritic strokes at 150 DPI, measured).
    /// </summary>
    public static PdfOcrPreprocessingOptions ForDegradedScan => new()
    {
        UpscaleBelowDpi = 0,
        Binarization = PdfOcrBinarizationMode.Sauvola,
    };
}

/// <summary>
/// Result of <see cref="PdfOcrPreprocessor.Process"/>: the image handed to
/// the OCR engine plus the transform needed to map recognized word boxes
/// back into original page-image coordinates (for the searchable text layer).
/// </summary>
public sealed record PdfOcrPreprocessedImage(
    byte[] Rgba, int Width, int Height, double Dpi,
    double DeskewAngleDegrees, PdfOcrBox ContentBox, double Scale)
{
    /// <summary>Binarization actually applied (resolves Auto).</summary>
    public PdfOcrBinarizationMode AppliedBinarization { get; init; }

    internal int OriginalWidth { get; init; }
    internal int OriginalHeight { get; init; }
    internal double CropX { get; init; }
    internal double CropY { get; init; }

    /// <summary>Encode the preprocessed image as PNG (for the engine / debugging).</summary>
    public byte[] ToPng() => PdfPngCodec.Encode(Rgba, Width, Height);

    /// <summary>
    /// Map a box from preprocessed-image coordinates back to original
    /// page-image coordinates (inverse of deskew rotation, autocrop offset
    /// and upscale), clamped to the original page.
    /// </summary>
    public PdfOcrBox MapBoxToOriginal(PdfOcrBox box)
    {
        ArgumentNullException.ThrowIfNull(box);
        double angle = -DeskewAngleDegrees * Math.PI / 180.0; // correction applied
        double cos = Math.Cos(-angle), sin = Math.Sin(-angle); // inverse rotation
        double cx = OriginalWidth / 2.0, cy = OriginalHeight / 2.0;
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach ((double qx, double qy) in new[]
        {
            ((double)box.X, (double)box.Y),
            (box.X + box.Width, (double)box.Y),
            ((double)box.X, box.Y + box.Height),
            (box.X + box.Width, box.Y + box.Height),
        })
        {
            double x = qx / Scale + CropX - cx;
            double y = qy / Scale + CropY - cy;
            double px = x * cos - y * sin + cx;
            double py = x * sin + y * cos + cy;
            minX = Math.Min(minX, px); maxX = Math.Max(maxX, px);
            minY = Math.Min(minY, py); maxY = Math.Max(maxY, py);
        }
        int x0 = Math.Clamp((int)Math.Floor(minX), 0, Math.Max(0, OriginalWidth - 1));
        int y0 = Math.Clamp((int)Math.Floor(minY), 0, Math.Max(0, OriginalHeight - 1));
        int x1 = Math.Clamp((int)Math.Ceiling(maxX), x0 + 1, Math.Max(x0 + 1, OriginalWidth));
        int y1 = Math.Clamp((int)Math.Ceiling(maxY), y0 + 1, Math.Max(y0 + 1, OriginalHeight));
        return new PdfOcrBox(x0, y0, x1 - x0, y1 - y0);
    }
}

/// <summary>
/// Pure-managed OCR image preprocessing on RGBA pixels: median denoise,
/// percentile contrast stretch, projection-profile deskew, border autocrop,
/// bilinear upscale and Otsu/Sauvola binarization. No native dependencies.
/// </summary>
public static class PdfOcrPreprocessor
{
    /// <summary>Run the preprocessing pipeline over one page image.</summary>
    public static PdfOcrPreprocessedImage Process(byte[] rgba, int width, int height,
        double dpi, PdfOcrPreprocessingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (width <= 0 || height <= 0 || rgba.Length < (long)width * height * 4)
            throw new ArgumentException("RGBA buffer does not match width/height.", nameof(rgba));
        options ??= new PdfOcrPreprocessingOptions();
        if (!options.Enabled)
        {
            return new PdfOcrPreprocessedImage(rgba, width, height, dpi, 0,
                new PdfOcrBox(0, 0, width, height), 1)
            { OriginalWidth = width, OriginalHeight = height };
        }

        byte[] gray = ToGrayscale(rgba, width, height);
        PdfOcrBinarizationMode binarization = options.Binarization;
        if (binarization == PdfOcrBinarizationMode.Auto)
        {
            // Washed-out scans (gray text on near-white, narrow histogram)
            // need adaptive thresholding; clean pages OCR best grayscale.
            (int p1, int p99) = Percentiles(gray);
            binarization = p99 - p1 < 140
                ? PdfOcrBinarizationMode.Sauvola
                : PdfOcrBinarizationMode.None;
        }
        if (options.Denoise)
            gray = Median(gray, width, height, Math.Clamp(options.MedianRadius, 1, 3));
        if (options.ContrastStretch)
            ContrastStretchInPlace(gray, options.ContrastLowPercentile,
                options.ContrastHighPercentile);

        double skew = 0;
        if (options.Deskew)
        {
            skew = EstimateSkewAngleDegrees(gray, width, height,
                options.MaxDeskewAngleDegrees);
            if (Math.Abs(skew) < options.MinDeskewAngleDegrees) skew = 0;
            else gray = Rotate(gray, width, height, -skew);
        }

        int cropX = 0, cropY = 0, cropW = width, cropH = height;
        if (options.AutoCrop)
        {
            PdfOcrBox content = FindContentBox(gray, width, height,
                Math.Max(0, options.AutoCropMarginPixels));
            (cropX, cropY, cropW, cropH) = (content.X, content.Y, content.Width, content.Height);
            if (cropX != 0 || cropY != 0 || cropW != width || cropH != height)
                gray = Crop(gray, width, cropX, cropY, cropW, cropH);
        }

        double scale = 1;
        int outW = cropW, outH = cropH;
        if (options.Upscale && options.UpscaleFactor > 1.01
            && (options.UpscaleBelowDpi <= 0 || dpi < options.UpscaleBelowDpi))
        {
            scale = Math.Clamp(options.UpscaleFactor, 1, 4);
            outW = Math.Max(1, (int)Math.Round(cropW * scale));
            outH = Math.Max(1, (int)Math.Round(cropH * scale));
            gray = ResizeBilinear(gray, cropW, cropH, outW, outH);
        }

        gray = binarization switch
        {
            PdfOcrBinarizationMode.Otsu => BinarizeOtsu(gray),
            PdfOcrBinarizationMode.Sauvola => BinarizeSauvola(gray, outW, outH,
                options.SauvolaWindow, options.SauvolaK),
            _ => gray,
        };

        return new PdfOcrPreprocessedImage(GrayToRgba(gray), outW, outH,
            dpi * scale, skew, new PdfOcrBox(cropX, cropY, cropW, cropH), scale)
        {
            OriginalWidth = width,
            OriginalHeight = height,
            CropX = cropX,
            CropY = cropY,
            AppliedBinarization = binarization,
        };
    }

    /// <summary>RGBA → 8-bit grayscale (Rec. 601 luma, alpha composited on white).</summary>
    public static byte[] ToGrayscale(byte[] rgba, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        var gray = new byte[width * height];
        Parallel.For(0, height, y =>
        {
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                int i = (row + x) * 4;
                int a = rgba[i + 3];
                int r = (rgba[i] * a + 255 * (255 - a)) / 255;
                int g = (rgba[i + 1] * a + 255 * (255 - a)) / 255;
                int b = (rgba[i + 2] * a + 255 * (255 - a)) / 255;
                gray[row + x] = (byte)((299 * r + 587 * g + 114 * b + 500) / 1000);
            }
        });
        return gray;
    }

    /// <summary>Otsu global threshold for a grayscale image.</summary>
    public static int OtsuThreshold(ReadOnlySpan<byte> gray)
    {
        var histogram = new long[256];
        foreach (byte value in gray) histogram[value]++;
        long total = gray.Length;
        double sum = 0;
        for (int i = 0; i < 256; i++) sum += (double)i * histogram[i];
        double sumBackground = 0;
        long weightBackground = 0;
        double bestVariance = -1;
        int threshold = 127;
        for (int i = 0; i < 256; i++)
        {
            weightBackground += histogram[i];
            if (weightBackground == 0) continue;
            long weightForeground = total - weightBackground;
            if (weightForeground == 0) break;
            sumBackground += (double)i * histogram[i];
            double meanBackground = sumBackground / weightBackground;
            double meanForeground = (sum - sumBackground) / weightForeground;
            double variance = (double)weightBackground * weightForeground
                * (meanBackground - meanForeground) * (meanBackground - meanForeground);
            if (variance > bestVariance) { bestVariance = variance; threshold = i; }
        }
        return threshold;
    }

    /// <summary>
    /// Estimate page skew (degrees, positive = text lines slope downwards to
    /// the right) by maximizing the variance of the horizontal projection
    /// profile of dark pixels. Coarse-to-fine search.
    /// </summary>
    public static double EstimateSkewAngleDegrees(byte[] gray, int width, int height,
        double maxAngleDegrees = 10)
    {
        ArgumentNullException.ThrowIfNull(gray);
        int threshold = OtsuThreshold(gray);
        // Collect dark-pixel coordinates, strided to cap the point count.
        var points = new List<(int X, int Y)>();
        int stride = Math.Max(1, (int)Math.Sqrt((double)width * height / 2_000_000));
        for (int y = 0; y < height; y += stride)
        {
            int row = y * width;
            for (int x = 0; x < width; x += stride)
                if (gray[row + x] <= threshold) points.Add((x, y));
        }
        if (points.Count < 200) return 0;
        if (points.Count > 80_000)
        {
            int keep = points.Count / 80_000 + 1;
            points = points.Where((_, i) => i % keep == 0).ToList();
        }

        double Score(double angleDegrees)
        {
            double radians = angleDegrees * Math.PI / 180.0;
            double sin = Math.Sin(radians), cos = Math.Cos(radians);
            // Perpendicular coordinate u = -x·sinθ + y·cosθ; histogram it.
            int offset = (int)Math.Ceiling(width * Math.Abs(sin)) + 2;
            var profile = new int[height + 2 * offset];
            foreach ((int x, int y) in points)
            {
                int u = (int)Math.Round(-x * sin + y * cos) + offset;
                if ((uint)u < (uint)profile.Length) profile[u]++;
            }
            double score = 0;
            foreach (int count in profile) score += (double)count * count;
            return score;
        }

        double best = 0, bestScore = Score(0);
        for (double angle = -maxAngleDegrees; angle <= maxAngleDegrees; angle += 0.5)
        {
            double score = Score(angle);
            if (score > bestScore) { bestScore = score; best = angle; }
        }
        for (double angle = best - 0.5; angle <= best + 0.5; angle += 0.1)
        {
            if (Math.Abs(angle) > maxAngleDegrees) continue;
            double score = Score(angle);
            if (score > bestScore) { bestScore = score; best = angle; }
        }
        return Math.Round(best, 2);
    }

    private static (int P1, int P99) Percentiles(byte[] gray)
    {
        var histogram = new long[256];
        foreach (byte value in gray) histogram[value]++;
        long lowTarget = gray.Length / 100, highTarget = gray.Length * 99L / 100;
        int p1 = 0, p99 = 255;
        long cumulative = 0;
        for (int i = 0; i < 256; i++)
        {
            cumulative += histogram[i];
            if (cumulative <= lowTarget) p1 = i;
            if (cumulative <= highTarget) p99 = i;
        }
        return (p1, p99);
    }

    internal static byte[] Median(byte[] gray, int width, int height, int radius)
    {
        var output = new byte[gray.Length];
        int size = 2 * radius + 1;
        Parallel.For(0, height, () => new byte[size * size], (y, _, window) =>
        {
            for (int x = 0; x < width; x++)
            {
                int n = 0;
                for (int dy = -radius; dy <= radius; dy++)
                {
                    int yy = Math.Clamp(y + dy, 0, height - 1) * width;
                    for (int dx = -radius; dx <= radius; dx++)
                        window[n++] = gray[yy + Math.Clamp(x + dx, 0, width - 1)];
                }
                Array.Sort(window, 0, n);
                output[y * width + x] = window[n / 2];
            }
            return window;
        }, _ => { });
        return output;
    }

    internal static void ContrastStretchInPlace(byte[] gray, double lowPercentile,
        double highPercentile)
    {
        var histogram = new long[256];
        foreach (byte value in gray) histogram[value]++;
        long lowTarget = (long)(gray.Length * Math.Clamp(lowPercentile, 0, 50) / 100.0);
        long highTarget = (long)(gray.Length * Math.Clamp(highPercentile, 50, 100) / 100.0);
        int low = 0, high = 255;
        long cumulative = 0;
        for (int i = 0; i < 256; i++)
        {
            cumulative += histogram[i];
            if (cumulative <= lowTarget) low = i;
            if (cumulative <= highTarget) high = i;
        }
        if (high - low < 16) return; // already full-range / near-blank
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
            lut[i] = (byte)Math.Clamp((i - low) * 255 / (high - low), 0, 255);
        Parallel.For(0, gray.Length, i => gray[i] = lut[gray[i]]);
    }

    /// <summary>Rotate grayscale image by <paramref name="angleDegrees"/>
    /// (positive = clockwise in screen coordinates), white fill, bilinear.</summary>
    internal static byte[] Rotate(byte[] gray, int width, int height, double angleDegrees)
    {
        double radians = angleDegrees * Math.PI / 180.0;
        double cos = Math.Cos(radians), sin = Math.Sin(radians);
        double cx = width / 2.0, cy = height / 2.0;
        var output = new byte[gray.Length];
        Parallel.For(0, height, y =>
        {
            for (int x = 0; x < width; x++)
            {
                // Inverse map: source = R(-angle)·(dest − center) + center.
                double dx = x - cx, dy = y - cy;
                double sx = dx * cos + dy * sin + cx;
                double sy = -dx * sin + dy * cos + cy;
                output[y * width + x] = SampleBilinear(gray, width, height, sx, sy);
            }
        });
        return output;
    }

    internal static PdfOcrBox FindContentBox(byte[] gray, int width, int height, int margin)
    {
        int threshold = Math.Min(OtsuThreshold(gray), 220);
        var rowDark = new int[height];
        var colDark = new int[width];
        for (int y = 0; y < height; y++)
        {
            int row = y * width, count = 0;
            for (int x = 0; x < width; x++)
                if (gray[row + x] <= threshold) { count++; colDark[x]++; }
            rowDark[y] = count;
        }
        // Trim solid-dark scanner border bands at the edges first.
        int top = 0, bottom = height - 1, left = 0, right = width - 1;
        while (top < bottom && rowDark[top] > width * 0.8) top++;
        while (bottom > top && rowDark[bottom] > width * 0.8) bottom--;
        while (left < right && colDark[left] > height * 0.8) left++;
        while (right > left && colDark[right] > height * 0.8) right--;
        // Content extent: ignore rows/cols whose dark count is mere speckle.
        int rowMin = Math.Max(3, width / 500);
        int colMin = Math.Max(3, height / 500);
        int contentTop = -1, contentBottom = -1, contentLeft = -1, contentRight = -1;
        for (int y = top; y <= bottom; y++)
            if (rowDark[y] >= rowMin) { contentTop = y; break; }
        for (int y = bottom; y >= top; y--)
            if (rowDark[y] >= rowMin) { contentBottom = y; break; }
        for (int x = left; x <= right; x++)
            if (colDark[x] >= colMin) { contentLeft = x; break; }
        for (int x = right; x >= left; x--)
            if (colDark[x] >= colMin) { contentRight = x; break; }
        if (contentTop < 0 || contentLeft < 0)
            return new PdfOcrBox(0, 0, width, height); // blank page: keep as-is
        int x0 = Math.Max(0, contentLeft - margin);
        int y0 = Math.Max(0, contentTop - margin);
        int x1 = Math.Min(width, contentRight + 1 + margin);
        int y1 = Math.Min(height, contentBottom + 1 + margin);
        // Only crop when it actually removes a meaningful border.
        if (x0 < 4 && y0 < 4 && width - x1 < 4 && height - y1 < 4)
            return new PdfOcrBox(0, 0, width, height);
        return new PdfOcrBox(x0, y0, x1 - x0, y1 - y0);
    }

    internal static byte[] BinarizeOtsu(byte[] gray)
    {
        int threshold = OtsuThreshold(gray);
        var output = new byte[gray.Length];
        Parallel.For(0, gray.Length, i => output[i] = gray[i] <= threshold ? (byte)0 : (byte)255);
        return output;
    }

    internal static byte[] BinarizeSauvola(byte[] gray, int width, int height,
        int window, double k)
    {
        window = Math.Clamp(window | 1, 3, 201);
        int half = window / 2;
        // Integral images of value and value².
        int stride = width + 1;
        var sum = new long[stride * (height + 1)];
        var sumSq = new double[stride * (height + 1)];
        for (int y = 0; y < height; y++)
        {
            long rowSum = 0;
            double rowSumSq = 0;
            int row = y * width, integralRow = (y + 1) * stride, prevRow = y * stride;
            for (int x = 0; x < width; x++)
            {
                int value = gray[row + x];
                rowSum += value;
                rowSumSq += (double)value * value;
                sum[integralRow + x + 1] = sum[prevRow + x + 1] + rowSum;
                sumSq[integralRow + x + 1] = sumSq[prevRow + x + 1] + rowSumSq;
            }
        }
        var output = new byte[gray.Length];
        Parallel.For(0, height, y =>
        {
            int y0 = Math.Max(0, y - half), y1 = Math.Min(height, y + half + 1);
            for (int x = 0; x < width; x++)
            {
                int x0 = Math.Max(0, x - half), x1 = Math.Min(width, x + half + 1);
                double count = (x1 - x0) * (double)(y1 - y0);
                long s = sum[y1 * stride + x1] - sum[y0 * stride + x1]
                    - sum[y1 * stride + x0] + sum[y0 * stride + x0];
                double sq = sumSq[y1 * stride + x1] - sumSq[y0 * stride + x1]
                    - sumSq[y1 * stride + x0] + sumSq[y0 * stride + x0];
                double mean = s / count;
                double variance = Math.Max(0, sq / count - mean * mean);
                double stdDev = Math.Sqrt(variance);
                double threshold = mean * (1 + k * (stdDev / 128.0 - 1));
                output[y * width + x] = gray[y * width + x] <= threshold
                    ? (byte)0 : (byte)255;
            }
        });
        return output;
    }

    private static byte SampleBilinear(byte[] gray, int width, int height,
        double sx, double sy)
    {
        if (sx < -1 || sy < -1 || sx > width || sy > height) return 255;
        int x0 = Math.Clamp((int)Math.Floor(sx), 0, width - 1);
        int y0 = Math.Clamp((int)Math.Floor(sy), 0, height - 1);
        int x1 = Math.Min(x0 + 1, width - 1), y1 = Math.Min(y0 + 1, height - 1);
        double fx = Math.Clamp(sx - x0, 0, 1), fy = Math.Clamp(sy - y0, 0, 1);
        double top = gray[y0 * width + x0] * (1 - fx) + gray[y0 * width + x1] * fx;
        double bottom = gray[y1 * width + x0] * (1 - fx) + gray[y1 * width + x1] * fx;
        return (byte)Math.Round(top * (1 - fy) + bottom * fy);
    }

    private static byte[] Crop(byte[] gray, int width, int x, int y, int cropW, int cropH)
    {
        var output = new byte[cropW * cropH];
        Parallel.For(0, cropH, row =>
            Array.Copy(gray, (y + row) * width + x, output, row * cropW, cropW));
        return output;
    }

    private static byte[] ResizeBilinear(byte[] gray, int width, int height,
        int outW, int outH)
    {
        var output = new byte[outW * outH];
        double scaleX = (double)width / outW, scaleY = (double)height / outH;
        Parallel.For(0, outH, y =>
        {
            double sy = (y + 0.5) * scaleY - 0.5;
            for (int x = 0; x < outW; x++)
            {
                double sx = (x + 0.5) * scaleX - 0.5;
                output[y * outW + x] = SampleBilinear(gray, width, height, sx, sy);
            }
        });
        return output;
    }

    private static byte[] GrayToRgba(byte[] gray)
    {
        var rgba = new byte[gray.Length * 4];
        Parallel.For(0, gray.Length, i =>
        {
            byte value = gray[i];
            rgba[i * 4] = value;
            rgba[i * 4 + 1] = value;
            rgba[i * 4 + 2] = value;
            rgba[i * 4 + 3] = 255;
        });
        return rgba;
    }
}
