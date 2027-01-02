// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
namespace Muonroi.Pdf.Rasterizer.Internal;

/// <summary>PDF affine matrix [a b c d e f]: x' = a*x + c*y + e, y' = b*x + d*y + f.</summary>
internal readonly record struct Matrix(double A, double B, double C, double D, double E, double F)
{
    public static Matrix Identity => new(1, 0, 0, 1, 0, 0);
    public static Matrix Translate(double x, double y) => new(1, 0, 0, 1, x, y);
    public static Matrix Scale(double x, double y) => new(x, 0, 0, y, 0, 0);

    /// <summary>Returns outer ∘ inner (inner applied first), PDF cm concatenation order.</summary>
    public Matrix Concat(Matrix inner) => new(
        A * inner.A + C * inner.B,
        B * inner.A + D * inner.B,
        A * inner.C + C * inner.D,
        B * inner.C + D * inner.D,
        A * inner.E + C * inner.F + E,
        B * inner.E + D * inner.F + F);

    public (double X, double Y) Apply(double x, double y) =>
        (A * x + C * y + E, B * x + D * y + F);

    public double Determinant => A * D - B * C;

    public bool TryInvert(out Matrix inverse)
    {
        double det = Determinant;
        if (Math.Abs(det) < 1e-12) { inverse = Identity; return false; }
        inverse = new Matrix(
            D / det, -B / det, -C / det, A / det,
            (C * F - D * E) / det, (B * E - A * F) / det);
        return true;
    }
}

internal readonly record struct PointD(double X, double Y);

/// <summary>A path of flattened subpaths in user space.</summary>
internal sealed class PathBuilder
{
    public List<List<PointD>> Subpaths { get; } = [];
    public List<bool> Closed { get; } = [];
    private List<PointD>? _current;
    private PointD _start;
    private PointD _last;

    public bool IsEmpty => Subpaths.Count == 0;
    public PointD CurrentPoint => _last;

    public void MoveTo(double x, double y)
    {
        _current = [new PointD(x, y)];
        Subpaths.Add(_current);
        Closed.Add(false);
        _start = _last = new PointD(x, y);
    }

    public void LineTo(double x, double y)
    {
        EnsureCurrent();
        _current!.Add(new PointD(x, y));
        _last = new PointD(x, y);
    }

    public void CurveTo(double x1, double y1, double x2, double y2, double x3, double y3)
    {
        EnsureCurrent();
        const int steps = 24;
        PointD p0 = _last;
        for (int i = 1; i <= steps; i++)
        {
            double t = i / (double)steps, u = 1 - t;
            double x = u * u * u * p0.X + 3 * u * u * t * x1 + 3 * u * t * t * x2 + t * t * t * x3;
            double y = u * u * u * p0.Y + 3 * u * u * t * y1 + 3 * u * t * t * y2 + t * t * t * y3;
            _current!.Add(new PointD(x, y));
        }
        _last = new PointD(x3, y3);
    }

    public void QuadTo(double x1, double y1, double x2, double y2)
    {
        EnsureCurrent();
        const int steps = 16;
        PointD p0 = _last;
        for (int i = 1; i <= steps; i++)
        {
            double t = i / (double)steps, u = 1 - t;
            _current!.Add(new PointD(
                u * u * p0.X + 2 * u * t * x1 + t * t * x2,
                u * u * p0.Y + 2 * u * t * y1 + t * t * y2));
        }
        _last = new PointD(x2, y2);
    }

    public void Rect(double x, double y, double w, double h)
    {
        MoveTo(x, y);
        LineTo(x + w, y);
        LineTo(x + w, y + h);
        LineTo(x, y + h);
        Close();
    }

    public void Close()
    {
        if (_current is null) return;
        Closed[^1] = true;
        _last = _start;
    }

    public void AddSubpath(List<PointD> points, bool closed)
    {
        Subpaths.Add(points);
        Closed.Add(closed);
        _current = points;
        if (points.Count > 0) { _start = points[0]; _last = points[^1]; }
    }

    public PathBuilder Transformed(Matrix m)
    {
        var result = new PathBuilder();
        TransformedInto(result, m);
        return result;
    }

    private readonly List<List<PointD>> _spare = [];

    /// <summary>
    /// Transform into a reusable scratch builder, recycling its subpath
    /// lists instead of allocating new ones per glyph/path fill. The
    /// scratch must not be this builder, and its previous contents are
    /// discarded; callers must finish reading it before the next reuse.
    /// </summary>
    public void TransformedInto(PathBuilder target, Matrix m)
    {
        target.ResetForReuse();
        for (int i = 0; i < Subpaths.Count; i++)
        {
            List<PointD> source = Subpaths[i];
            List<PointD> pts = target.RentSubpath(source.Count);
            foreach (PointD p in source)
            {
                (double x, double y) = m.Apply(p.X, p.Y);
                pts.Add(new PointD(x, y));
            }
            target.AddSubpath(pts, Closed[i]);
        }
    }

    private void ResetForReuse()
    {
        foreach (List<PointD> sub in Subpaths)
        {
            sub.Clear();
            _spare.Add(sub);
        }
        Subpaths.Clear();
        Closed.Clear();
        _current = null;
    }

    private List<PointD> RentSubpath(int capacity)
    {
        if (_spare.Count > 0)
        {
            List<PointD> list = _spare[^1];
            _spare.RemoveAt(_spare.Count - 1);
            if (list.Capacity < capacity) list.Capacity = capacity;
            return list;
        }
        return new List<PointD>(capacity);
    }

    private void EnsureCurrent()
    {
        if (_current is null) MoveTo(0, 0);
    }
}

/// <summary>RGBA color, components 0..1.</summary>
internal readonly record struct RgbaColor(double R, double G, double B, double A)
{
    public static RgbaColor Black => new(0, 0, 0, 1);
    public RgbaColor WithAlpha(double a) => this with { A = a };
    public static RgbaColor FromGray(double g, double a = 1) => new(g, g, g, a);
    public static RgbaColor FromCmyk(double c, double m, double y, double k, double a = 1) =>
        new((1 - c) * (1 - k), (1 - m) * (1 - k), (1 - y) * (1 - k), a);
    public RgbaColor Lerp(RgbaColor other, double t) => new(
        R + (other.R - R) * t, G + (other.G - G) * t,
        B + (other.B - B) * t, A + (other.A - A) * t);
}
