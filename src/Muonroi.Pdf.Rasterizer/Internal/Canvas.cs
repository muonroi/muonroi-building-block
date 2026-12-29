// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
namespace Muonroi.Pdf.Rasterizer.Internal;

/// <summary>
/// Exact-size buffer pool for canvas-sized allocations (pixels, clip mask,
/// clip-intersection mask). ArrayPool.Shared does not retain arrays above
/// 1 MiB, so supersampled A4 buffers (tens of MiB) would allocate on every
/// page; this pool retains at most two buffers per size and 256 MiB total,
/// which makes repeated same-size renders (multi-page OCR) allocation-free
/// for the big buffers while bounding retained memory.
/// </summary>
internal static class CanvasBufferPool
{
    private static readonly object Gate = new();
    private static readonly Dictionary<int, Stack<byte[]>> Pool = new();
    private static long _retainedBytes;
    private const long MaxRetainedBytes = 256L * 1024 * 1024;
    private const int MaxPerSize = 2;

    public static byte[] Rent(int length)
    {
        lock (Gate)
        {
            if (Pool.TryGetValue(length, out Stack<byte[]>? stack) && stack.Count > 0)
            {
                _retainedBytes -= length;
                return stack.Pop();
            }
        }
        return new byte[length];
    }

    public static void Return(byte[] buffer)
    {
        lock (Gate)
        {
            if (_retainedBytes + buffer.Length > MaxRetainedBytes) return;
            if (!Pool.TryGetValue(buffer.Length, out Stack<byte[]>? stack))
            {
                stack = new Stack<byte[]>();
                Pool[buffer.Length] = stack;
            }
            if (stack.Count >= MaxPerSize) return;
            stack.Push(buffer);
            _retainedBytes += buffer.Length;
        }
    }
}

/// <summary>
/// RGBA pixel canvas in device space (origin top-left, y down) with a binary
/// clip mask. Anti-aliasing comes from supersampling: the interpreter renders
/// at Supersample x resolution and the result is box-downsampled.
///
/// Allocation profile: the clip mask is rented from
/// <see cref="CanvasBufferPool"/> and q/Q clip snapshots are copy-on-write
/// (a snapshot is just a reference; the mask is cloned only if a clip
/// operator actually modifies it while a snapshot is live). Previously every
/// q cloned a whole canvas (pixels + clip), which dominated rasterizer
/// allocation (hundreds of MiB per A4 page). Supersampled pixel buffers are
/// pooled and returned on <see cref="Dispose"/> after downsampling; the
/// final 1x pixel buffer handed to the caller is never pooled.
/// </summary>
internal sealed class Canvas : IDisposable
{
    private readonly List<byte[]> _rentedClips = [];
    private readonly bool _pixelsPooled;
    private bool _clipShared;
    private bool _disposed;
    private List<(double X, int Dir)>? _crossings;

    public Canvas(int width, int height, bool poolPixels = false)
    {
        Width = width;
        Height = height;
        int pixelBytes = checked(width * height * 4);
        int clipBytes = checked(width * height);
        Pixels = poolPixels ? CanvasBufferPool.Rent(pixelBytes) : new byte[pixelBytes];
        _pixelsPooled = poolPixels;
        Clip = CanvasBufferPool.Rent(clipBytes);
        _rentedClips.Add(Clip);
        Array.Fill(Clip, (byte)255);
    }

    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }
    public byte[] Clip { get; private set; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (byte[] clip in _rentedClips) CanvasBufferPool.Return(clip);
        _rentedClips.Clear();
        if (_pixelsPooled) CanvasBufferPool.Return(Pixels);
    }

    public void Clear(RgbaColor color)
    {
        byte r = ToByte(color.R), g = ToByte(color.G), b = ToByte(color.B), a = ToByte(color.A);
        if (Pixels.Length < 4) return;
        Pixels[0] = r; Pixels[1] = g; Pixels[2] = b; Pixels[3] = a;
        // Exponential doubling copy: memset-speed fill without per-pixel loop.
        int filled = 4;
        while (filled < Pixels.Length)
        {
            int copy = Math.Min(filled, Pixels.Length - filled);
            Pixels.AsSpan(0, copy).CopyTo(Pixels.AsSpan(filled));
            filled += copy;
        }
    }

    /// <summary>
    /// Copy-on-write clip snapshot for q / form / pattern save-restore.
    /// Zero-allocation until a clip operator modifies the mask.
    /// </summary>
    public byte[] SnapshotClip()
    {
        _clipShared = true;
        return Clip;
    }

    public void RestoreClip(byte[] snapshot)
    {
        Clip = snapshot;
        // Conservative: another snapshot may still reference this buffer.
        _clipShared = true;
    }

    private void EnsureClipWritable()
    {
        if (!_clipShared) return;
        byte[] copy = CanvasBufferPool.Rent(Clip.Length);
        Array.Copy(Clip, copy, Clip.Length);
        _rentedClips.Add(copy);
        Clip = copy;
        _clipShared = false;
    }

    internal static byte ToByte(double v) =>
        (byte)Math.Clamp(Math.Round(v * 255), 0, 255);

    /// <summary>Src-over blend of one pixel, honoring the clip mask.</summary>
    public void BlendPixel(int x, int y, RgbaColor color)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) return;
        int ci = y * Width + x;
        double alpha = color.A * (Clip[ci] / 255.0);
        if (alpha <= 0) return;
        int i = ci * 4;
        if (alpha >= 0.999)
        {
            Pixels[i] = ToByte(color.R);
            Pixels[i + 1] = ToByte(color.G);
            Pixels[i + 2] = ToByte(color.B);
            Pixels[i + 3] = 255;
            return;
        }
        double inv = 1 - alpha;
        Pixels[i] = ToByte(color.R * alpha + Pixels[i] / 255.0 * inv);
        Pixels[i + 1] = ToByte(color.G * alpha + Pixels[i + 1] / 255.0 * inv);
        Pixels[i + 2] = ToByte(color.B * alpha + Pixels[i + 2] / 255.0 * inv);
        Pixels[i + 3] = ToByte(alpha + Pixels[i + 3] / 255.0 * inv);
    }

    /// <summary>Fill a device-space path (nonzero winding or even-odd).</summary>
    public void FillPath(PathBuilder devicePath, RgbaColor color, bool evenOdd)
    {
        if (color.A <= 0) return;
        byte r = ToByte(color.R), g = ToByte(color.G), b = ToByte(color.B);
        bool opaque = color.A >= 0.999;
        Scanline(devicePath, evenOdd, (y, x0, x1) =>
        {
            int row = y * Width;
            if (opaque)
            {
                // Fast path identical to BlendPixel for alpha >= 0.999 with
                // a fully-open clip byte; clipped pixels take the slow path.
                for (int x = x0; x < x1; x++)
                {
                    int ci = row + x;
                    if (Clip[ci] == 255)
                    {
                        int i = ci * 4;
                        Pixels[i] = r;
                        Pixels[i + 1] = g;
                        Pixels[i + 2] = b;
                        Pixels[i + 3] = 255;
                    }
                    else
                    {
                        BlendPixel(x, y, color);
                    }
                }
            }
            else
            {
                for (int x = x0; x < x1; x++) BlendPixel(x, y, color);
            }
        });
    }

    /// <summary>Intersect the clip mask with a device-space path.</summary>
    public void IntersectClip(PathBuilder devicePath, bool evenOdd)
    {
        EnsureClipWritable();
        byte[] mask = CanvasBufferPool.Rent(Clip.Length);
        try
        {
            Array.Clear(mask);
            Scanline(devicePath, evenOdd, (y, x0, x1) =>
            {
                int row = y * Width;
                for (int x = Math.Max(0, x0); x < Math.Min(Width, x1); x++) mask[row + x] = 255;
            });
            for (int i = 0; i < Clip.Length; i++)
                if (mask[i] == 0) Clip[i] = 0;
        }
        finally
        {
            CanvasBufferPool.Return(mask);
        }
    }

    /// <summary>Per-pixel shading fill over a device-space path (or whole clip when path is null).</summary>
    public void FillShading(PathBuilder? devicePath, Func<double, double, RgbaColor?> colorAtDevice)
    {
        void Row(int y, int x0, int x1)
        {
            for (int x = x0; x < x1; x++)
            {
                RgbaColor? c = colorAtDevice(x + 0.5, y + 0.5);
                if (c is { } color) BlendPixel(x, y, color);
            }
        }
        if (devicePath is null)
        {
            for (int y = 0; y < Height; y++) Row(y, 0, Width);
        }
        else
        {
            Scanline(devicePath, evenOdd: false, Row);
        }
    }

    private void Scanline(PathBuilder path, bool evenOdd, Action<int, int, int> span)
    {
        double minY = double.MaxValue, maxY = double.MinValue;
        foreach (List<PointD> sub in path.Subpaths)
            foreach (PointD p in sub)
            {
                if (p.Y < minY) minY = p.Y;
                if (p.Y > maxY) maxY = p.Y;
            }
        if (minY == double.MaxValue) return;
        int yStart = Math.Max(0, (int)Math.Floor(minY));
        int yEnd = Math.Min(Height - 1, (int)Math.Ceiling(maxY));
        // Reused across fills (span callbacks never re-enter Scanline).
        List<(double X, int Dir)> crossings = _crossings ??= new List<(double, int)>(64);
        for (int y = yStart; y <= yEnd; y++)
        {
            double yc = y + 0.5;
            crossings.Clear();
            foreach (List<PointD> sub in path.Subpaths)
            {
                int n = sub.Count;
                if (n < 2) continue;
                for (int i = 0; i < n; i++)
                {
                    PointD p1 = sub[i];
                    PointD p2 = sub[(i + 1) % n];
                    if (p1.Y == p2.Y) continue;
                    double lo = Math.Min(p1.Y, p2.Y), hi = Math.Max(p1.Y, p2.Y);
                    if (yc < lo || yc >= hi) continue;
                    double t = (yc - p1.Y) / (p2.Y - p1.Y);
                    crossings.Add((p1.X + t * (p2.X - p1.X), p2.Y > p1.Y ? 1 : -1));
                }
            }
            if (crossings.Count < 2) continue;
            crossings.Sort(static (a, b) => a.X.CompareTo(b.X));
            if (evenOdd)
            {
                for (int i = 0; i + 1 < crossings.Count; i += 2)
                    EmitSpan(span, y, crossings[i].X, crossings[i + 1].X);
            }
            else
            {
                int winding = 0;
                double spanStart = 0;
                foreach ((double x, int dir) in crossings)
                {
                    int before = winding;
                    winding += dir;
                    if (before == 0 && winding != 0) spanStart = x;
                    else if (before != 0 && winding == 0) EmitSpan(span, y, spanStart, x);
                }
            }
        }
    }

    private void EmitSpan(Action<int, int, int> span, int y, double x0, double x1)
    {
        int from = Math.Max(0, (int)Math.Ceiling(x0 - 0.5));
        int to = Math.Min(Width, (int)Math.Ceiling(x1 - 0.5));
        if (to > from) span(y, from, to);
    }

    /// <summary>Draw a decoded RGBA image mapped by device matrix (unit square to device).</summary>
    public void DrawImage(byte[] rgba, int imgW, int imgH, Matrix deviceMatrix,
        double alpha, bool interpolate)
    {
        if (!deviceMatrix.TryInvert(out Matrix inv)) return;
        (double x0, double y0) = deviceMatrix.Apply(0, 0);
        (double x1, double y1) = deviceMatrix.Apply(1, 0);
        (double x2, double y2) = deviceMatrix.Apply(0, 1);
        (double x3, double y3) = deviceMatrix.Apply(1, 1);
        int minX = Math.Max(0, (int)Math.Floor(Math.Min(Math.Min(x0, x1), Math.Min(x2, x3))));
        int maxX = Math.Min(Width - 1, (int)Math.Ceiling(Math.Max(Math.Max(x0, x1), Math.Max(x2, x3))));
        int minY = Math.Max(0, (int)Math.Floor(Math.Min(Math.Min(y0, y1), Math.Min(y2, y3))));
        int maxY = Math.Min(Height - 1, (int)Math.Ceiling(Math.Max(Math.Max(y0, y1), Math.Max(y2, y3))));
        for (int y = minY; y <= maxY; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                (double u, double v) = inv.Apply(x + 0.5, y + 0.5);
                if (u < 0 || u >= 1 || v < 0 || v >= 1) continue;
                // PDF image space: first sample row is at v=1 side after the
                // usual [w 0 0 -h 0 h] cm; sample row = (1-v) in unit space
                // is handled by the caller matrix, here v maps top-down:
                double sy = (1 - v) * imgH - 0.5;
                double sx = u * imgW - 0.5;
                RgbaColor color = interpolate
                    ? SampleBilinear(rgba, imgW, imgH, sx, sy)
                    : SampleNearest(rgba, imgW, imgH, sx, sy);
                BlendPixel(x, y, color.WithAlpha(color.A * alpha));
            }
        }
    }

    private static RgbaColor SampleNearest(byte[] rgba, int w, int h, double sx, double sy)
    {
        int x = Math.Clamp((int)Math.Round(sx), 0, w - 1);
        int y = Math.Clamp((int)Math.Round(sy), 0, h - 1);
        int i = (y * w + x) * 4;
        return new RgbaColor(rgba[i] / 255.0, rgba[i + 1] / 255.0, rgba[i + 2] / 255.0, rgba[i + 3] / 255.0);
    }

    private static RgbaColor SampleBilinear(byte[] rgba, int w, int h, double sx, double sy)
    {
        int x0 = Math.Clamp((int)Math.Floor(sx), 0, w - 1);
        int y0 = Math.Clamp((int)Math.Floor(sy), 0, h - 1);
        int x1 = Math.Min(w - 1, x0 + 1), y1 = Math.Min(h - 1, y0 + 1);
        double fx = Math.Clamp(sx - x0, 0, 1), fy = Math.Clamp(sy - y0, 0, 1);
        RgbaColor c00 = SampleNearest(rgba, w, h, x0, y0);
        RgbaColor c10 = SampleNearest(rgba, w, h, x1, y0);
        RgbaColor c01 = SampleNearest(rgba, w, h, x0, y1);
        RgbaColor c11 = SampleNearest(rgba, w, h, x1, y1);
        return c00.Lerp(c10, fx).Lerp(c01.Lerp(c11, fx), fy);
    }

    /// <summary>
    /// Box-downsample by an integer factor (supersampling resolve). Returns
    /// the caller-owned 1x RGBA buffer directly (no intermediate canvas/clip
    /// allocation); at factor 1 the canvas pixel buffer itself is handed out
    /// and must not be pooled.
    /// </summary>
    public byte[] Downsample(int factor)
    {
        if (factor <= 1) return Pixels;
        int w = Width / factor, h = Height / factor;
        var result = new byte[checked(w * h * 4)];
        int area = factor * factor;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int r = 0, g = 0, b = 0, a = 0;
                for (int dy = 0; dy < factor; dy++)
                {
                    int row = ((y * factor + dy) * Width + x * factor) * 4;
                    for (int dx = 0; dx < factor; dx++)
                    {
                        int i = row + dx * 4;
                        r += Pixels[i]; g += Pixels[i + 1]; b += Pixels[i + 2]; a += Pixels[i + 3];
                    }
                }
                int o = (y * w + x) * 4;
                result[o] = (byte)(r / area);
                result[o + 1] = (byte)(g / area);
                result[o + 2] = (byte)(b / area);
                result[o + 3] = (byte)(a / area);
            }
        }
        return result;
    }
}

/// <summary>Stroke outline generation in user space (width/caps/joins/dash per ISO 32000-1 §8.4).</summary>
internal static class StrokeBuilder
{
    public static PathBuilder Build(PathBuilder path, double width, int cap, int join,
        double miterLimit, double[]? dash, double dashPhase)
    {
        var result = new PathBuilder();
        double half = Math.Max(width, 0.01) / 2;
        for (int s = 0; s < path.Subpaths.Count; s++)
        {
            List<PointD> points = path.Subpaths[s];
            bool closed = path.Closed[s];
            if (points.Count < 2)
            {
                if (points.Count == 1 && cap != 0)
                    result.AddSubpath(Circle(points[0], half), true);
                continue;
            }
            List<(List<PointD> Points, bool Closed)> pieces =
                dash is { Length: > 0 } ? ApplyDash(points, closed, dash, dashPhase)
                : [(points, closed)];
            foreach ((List<PointD> piece, bool pieceClosed) in pieces)
            {
                if (piece.Count < 2) continue;
                result.AddSubpath(Outline(piece, pieceClosed, half, cap, join, miterLimit), true);
            }
        }
        return result;
    }

    private static List<PointD> Circle(PointD center, double radius)
    {
        var pts = new List<PointD>();
        for (int i = 0; i < 16; i++)
        {
            double a = i * Math.PI / 8;
            pts.Add(new PointD(center.X + radius * Math.Cos(a), center.Y + radius * Math.Sin(a)));
        }
        return pts;
    }

    private static List<PointD> Outline(List<PointD> pts, bool closed, double half,
        int cap, int join, double miterLimit)
    {
        int n = pts.Count;
        var left = new List<PointD>(n * 2);
        var right = new List<PointD>(n * 2);
        int segments = closed ? n : n - 1;
        for (int i = 0; i < segments; i++)
        {
            PointD p1 = pts[i % n], p2 = pts[(i + 1) % n];
            (double nx, double ny) = Normal(p1, p2);
            if (i == 0 && !closed)
            {
                left.Add(Offset(p1, nx, ny, half));
                right.Add(Offset(p1, -nx, -ny, half));
            }
            // Join at p2 (except final open endpoint).
            bool isLast = i == segments - 1;
            if (isLast && !closed)
            {
                left.Add(Offset(p2, nx, ny, half));
                right.Add(Offset(p2, -nx, -ny, half));
            }
            else
            {
                PointD p3 = pts[(i + 2) % n];
                (double nx2, double ny2) = Normal(p2, p3);
                AddJoin(left, p2, nx, ny, nx2, ny2, half, join, miterLimit);
                AddJoin(right, p2, -nx, -ny, -nx2, -ny2, half, join, miterLimit);
            }
        }
        var outline = new List<PointD>(left.Count + right.Count + 16);
        outline.AddRange(left);
        if (!closed && cap == 2) AddCapArc(outline, pts[^1], left[^1], right[^1], half);
        else if (!closed && cap == 1)
        {
            (double nx, double ny) = Normal(pts[^2], pts[^1]);
            outline.Add(new PointD(left[^1].X - ny * half, left[^1].Y + nx * half));
            outline.Add(new PointD(right[^1].X - ny * half, right[^1].Y + nx * half));
        }
        for (int i = right.Count - 1; i >= 0; i--) outline.Add(right[i]);
        if (!closed && cap == 2) AddCapArc(outline, pts[0], right[0], left[0], half);
        else if (!closed && cap == 1)
        {
            (double nx, double ny) = Normal(pts[0], pts[1]);
            outline.Add(new PointD(right[0].X + ny * half, right[0].Y - nx * half));
            outline.Add(new PointD(left[0].X + ny * half, left[0].Y - nx * half));
        }
        return outline;
    }

    private static void AddJoin(List<PointD> side, PointD vertex,
        double nx1, double ny1, double nx2, double ny2,
        double half, int join, double miterLimit)
    {
        PointD a = Offset(vertex, nx1, ny1, half);
        PointD b = Offset(vertex, nx2, ny2, half);
        double cross = nx1 * ny2 - ny1 * nx2;
        double dot = nx1 * nx2 + ny1 * ny2;
        if (join == 1 || Math.Abs(cross) < 1e-9) // bevel
        {
            side.Add(a); side.Add(b); return;
        }
        if (join == 2) // round
        {
            double start = Math.Atan2(a.Y - vertex.Y, a.X - vertex.X);
            double end = Math.Atan2(b.Y - vertex.Y, b.X - vertex.X);
            double sweep = end - start;
            while (sweep > Math.PI) sweep -= 2 * Math.PI;
            while (sweep < -Math.PI) sweep += 2 * Math.PI;
            int steps = Math.Max(2, (int)(Math.Abs(sweep) / (Math.PI / 12)));
            for (int i = 0; i <= steps; i++)
            {
                double ang = start + sweep * i / steps;
                side.Add(new PointD(vertex.X + half * Math.Cos(ang), vertex.Y + half * Math.Sin(ang)));
            }
            return;
        }
        // miter
        double mx = nx1 + nx2, my = ny1 + ny2;
        double len = Math.Sqrt(mx * mx + my * my);
        if (len < 1e-9) { side.Add(a); side.Add(b); return; }
        double miterLen = half / Math.Max(0.01, (1 + dot) / 2) * 0.5 + half * 0.5;
        double ratio = 1 / Math.Sqrt(Math.Max(0.0001, (1 + dot) / 2));
        if (ratio > miterLimit) { side.Add(a); side.Add(b); return; }
        _ = miterLen;
        side.Add(new PointD(vertex.X + mx / len * half * ratio, vertex.Y + my / len * half * ratio));
    }

    private static void AddCapArc(List<PointD> outline, PointD center, PointD from, PointD to, double half)
    {
        double start = Math.Atan2(from.Y - center.Y, from.X - center.X);
        double end = Math.Atan2(to.Y - center.Y, to.X - center.X);
        double sweep = end - start;
        while (sweep > Math.PI) sweep -= 2 * Math.PI;
        while (sweep < -Math.PI) sweep += 2 * Math.PI;
        // Cap arc must bulge outward: choose the sweep passing through the
        // direction away from the segment; the half-circle either way passes
        // through one side, sign picked by cross product of endpoints.
        int steps = 8;
        for (int i = 1; i < steps; i++)
        {
            double ang = start + sweep * i / steps;
            outline.Add(new PointD(center.X + half * Math.Cos(ang), center.Y + half * Math.Sin(ang)));
        }
    }

    private static (double, double) Normal(PointD p1, PointD p2)
    {
        double dx = p2.X - p1.X, dy = p2.Y - p1.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-12) return (0, 1);
        return (-dy / len, dx / len);
    }

    private static PointD Offset(PointD p, double nx, double ny, double half) =>
        new(p.X + nx * half, p.Y + ny * half);

    private static List<(List<PointD>, bool)> ApplyDash(
        List<PointD> pts, bool closed, double[] dash, double phase)
    {
        var pieces = new List<(List<PointD>, bool)>();
        double total = 0;
        foreach (double d in dash) total += Math.Abs(d);
        if (total <= 0) return [(pts, closed)];
        int idx = 0;
        double remaining = Math.Abs(dash[0]);
        bool on = true;
        double ph = ((phase % total) + total) % total;
        while (ph > 0)
        {
            double step = Math.Min(ph, remaining);
            remaining -= step; ph -= step;
            if (remaining <= 0)
            {
                idx = (idx + 1) % dash.Length;
                remaining = Math.Abs(dash[idx]);
                on = !on;
            }
        }
        List<PointD>? current = on ? [pts[0]] : null;
        int segments = closed ? pts.Count : pts.Count - 1;
        for (int i = 0; i < segments; i++)
        {
            PointD p1 = pts[i % pts.Count], p2 = pts[(i + 1) % pts.Count];
            double segLen = Math.Sqrt(Math.Pow(p2.X - p1.X, 2) + Math.Pow(p2.Y - p1.Y, 2));
            double consumed = 0;
            while (consumed < segLen)
            {
                double step = Math.Min(remaining, segLen - consumed);
                consumed += step; remaining -= step;
                double t = segLen == 0 ? 1 : consumed / segLen;
                var point = new PointD(p1.X + (p2.X - p1.X) * t, p1.Y + (p2.Y - p1.Y) * t);
                if (on) current?.Add(point);
                if (remaining <= 0)
                {
                    if (on && current is { Count: >= 2 }) pieces.Add((current, false));
                    on = !on;
                    idx = (idx + 1) % dash.Length;
                    remaining = Math.Abs(dash[idx]);
                    if (remaining == 0) remaining = total;
                    current = on ? [point] : null;
                }
            }
            if (on && current is not null && (current.Count == 0 || current[^1] != p2))
                current.Add(p2);
        }
        if (on && current is { Count: >= 2 }) pieces.Add((current, false));
        return pieces;
    }
}
