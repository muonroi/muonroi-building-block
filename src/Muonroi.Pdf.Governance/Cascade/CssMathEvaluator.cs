// Public only as cross-package internal contract ([EditorBrowsable(Never)]).
#pragma warning disable CS1591
using System.Globalization;

namespace Muonroi.Pdf.Governance.Cascade;

/// <summary>Outcome of folding math functions in a CSS value at cascade time.</summary>
internal enum CssMathFoldResult
{
    /// <summary>Value contains no calc()/min()/max()/clamp() function.</summary>
    NoMath,

    /// <summary>Every math function was evaluated and replaced by a literal.</summary>
    Folded,

    /// <summary>
    /// At least one math function depends on a percentage base that only layout
    /// knows; the (partially folded) value must stay symbolic until layout.
    /// </summary>
    DeferredPercent,

    /// <summary>A math function is syntactically or type invalid (CSS Values 4 §10).</summary>
    Invalid,
}

/// <summary>
/// Evaluator for CSS math functions: <c>calc()</c>, <c>min()</c>, <c>max()</c>,
/// <c>clamp()</c> (CSS Values &amp; Units 4 §10). Pure-managed, no dependencies.
///
/// <para>Lengths are tracked symbolically as <c>Px + Percent%</c> so a percentage
/// term can survive the cascade and be resolved at layout time against the
/// containing block. Type algebra follows the spec: length ± length,
/// length × number, length ÷ number; length × length and division by zero
/// (or by a length) are invalid.</para>
///
/// <para>Deliberate leniency: whitespace around binary <c>+</c>/<c>-</c> is not
/// required (the spec tokenizes <c>calc(100%-40px)</c> as invalid; print
/// templates in the wild write it both ways and accepting it cannot change
/// the meaning of any spec-valid input).</para>
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class CssMathEvaluator
{
    private const int MaxValueLength = 4096;
    private const int MaxDepth = 32;
    private const int MaxFunctions = 64;

    /// <summary>Root font size in px, the rem base (matches CascadeResolver).</summary>
    internal const double RootFontSizePx = 16d;

    private readonly struct MathValue
    {
        internal bool IsLength { get; init; }
        internal double Px { get; init; }
        internal double Percent { get; init; }
        internal double Number { get; init; }

        /// <summary>min/max/clamp ordering could not be decided without a % base.</summary>
        internal bool Indeterminate { get; init; }

        internal static MathValue Length(double px, double percent = 0d) =>
            new() { IsLength = true, Px = px, Percent = percent };

        internal static MathValue Num(double n) => new() { Number = n };
    }

    public static bool ContainsMathFunction(string value) =>
        value.Contains("calc(", StringComparison.OrdinalIgnoreCase)
        || value.Contains("min(", StringComparison.OrdinalIgnoreCase)
        || value.Contains("max(", StringComparison.OrdinalIgnoreCase)
        || value.Contains("clamp(", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Folds every math function in <paramref name="value"/> that does not need a
    /// percentage base into a literal (<c>Npx</c> for lengths, plain number
    /// otherwise). Functions containing <c>%</c> are left symbolic and reported
    /// as <see cref="CssMathFoldResult.DeferredPercent"/>.
    /// </summary>
    internal static CssMathFoldResult TryFoldValue(string value, double emBasePx, out string folded)
    {
        folded = value;
        if (!ContainsMathFunction(value))
            return CssMathFoldResult.NoMath;
        if (value.Length > MaxValueLength)
            return CssMathFoldResult.Invalid;

        var sb = new System.Text.StringBuilder(value.Length);
        bool deferred = false;
        int functions = 0;
        int i = 0;
        while (i < value.Length)
        {
            char c = value[i];

            // Quoted strings are literal text; math functions inside them are not evaluated.
            if (c is '"' or '\'')
            {
                int end = SkipQuoted(value, i);
                sb.Append(value, i, end - i);
                i = end;
                continue;
            }

            // url(...) contents are opaque (a data URI may contain "calc(" as text).
            if ((c is 'u' or 'U') && IsFunctionAt(value, i, "url"))
            {
                int end = SkipParenthesised(value, i + 3);
                sb.Append(value, i, end - i);
                i = end;
                continue;
            }

            if (TryMathFunctionNameAt(value, i, out string name))
            {
                if (++functions > MaxFunctions)
                    return CssMathFoldResult.Invalid;

                var parser = new Parser(value, i, emBasePx);
                if (!parser.TryParseFunction(name, out MathValue result))
                    return CssMathFoldResult.Invalid;

                if (result.Indeterminate || (result.IsLength && result.Percent != 0d))
                {
                    // Needs the layout percentage base; keep the original text.
                    deferred = true;
                    sb.Append(value, i, parser.Pos - i);
                }
                else
                {
                    sb.Append(FormatLiteral(result));
                }
                i = parser.Pos;
                continue;
            }

            sb.Append(c);
            i++;
        }

        folded = sb.ToString();
        return deferred ? CssMathFoldResult.DeferredPercent : CssMathFoldResult.Folded;
    }

    /// <summary>
    /// Evaluates a value that consists of a single math function (the whole
    /// trimmed string) at layout time. <paramref name="percentBasePx"/> is the
    /// containing-block size percentages resolve against, in px.
    /// Returns the length in px, or the plain number when <paramref name="isLength"/>
    /// is false.
    /// </summary>
    public static bool TryEvaluate(
        string value, double emBasePx, double? percentBasePx,
        out double result, out bool isLength)
    {
        result = 0d;
        isLength = false;
        string trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxValueLength)
            return false;
        if (!TryMathFunctionNameAt(trimmed, 0, out string name))
            return false;

        var parser = new Parser(trimmed, 0, emBasePx, percentBasePx);
        if (!parser.TryParseFunction(name, out MathValue v))
            return false;
        parser.SkipWhitespace();
        if (parser.Pos != trimmed.Length || v.Indeterminate)
            return false;

        isLength = v.IsLength;
        if (!v.IsLength)
        {
            result = v.Number;
            return double.IsFinite(result);
        }
        if (v.Percent != 0d && percentBasePx is null)
            return false;
        result = v.Px + v.Percent / 100d * (percentBasePx ?? 0d);
        return double.IsFinite(result);
    }

    private static string FormatLiteral(MathValue v) =>
        v.IsLength
            ? v.Px.ToString("0.####", CultureInfo.InvariantCulture) + "px"
            : v.Number.ToString("0.####", CultureInfo.InvariantCulture);

    private static int SkipQuoted(string s, int start)
    {
        char quote = s[start];
        int i = start + 1;
        while (i < s.Length)
        {
            if (s[i] == '\\') { i += 2; continue; }
            if (s[i] == quote) return i + 1;
            i++;
        }
        return s.Length;
    }

    /// <summary>Index just past the ')' matching the '(' at <paramref name="openParen"/>.</summary>
    private static int SkipParenthesised(string s, int openParen)
    {
        int depth = 0;
        for (int i = openParen; i < s.Length; i++)
        {
            if (s[i] is '"' or '\'') { i = SkipQuoted(s, i) - 1; continue; }
            if (s[i] == '(') depth++;
            else if (s[i] == ')' && --depth == 0) return i + 1;
        }
        return s.Length;
    }

    private static bool IsFunctionAt(string s, int i, string name)
    {
        if (i > 0 && (char.IsLetterOrDigit(s[i - 1]) || s[i - 1] is '-' or '_'))
            return false;
        if (i + name.Length >= s.Length || s[i + name.Length] != '(')
            return false;
        return s.AsSpan(i, name.Length).Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryMathFunctionNameAt(string s, int i, out string name)
    {
        foreach (string candidate in (string[])["calc", "min", "max", "clamp"])
        {
            if (IsFunctionAt(s, i, candidate))
            {
                name = candidate;
                return true;
            }
        }
        name = string.Empty;
        return false;
    }

    // -----------------------------------------------------------------------
    // Recursive-descent parser: sum := product (('+'|'-') product)*
    // product := unary (('*'|'/') unary)* ; unary := ('+'|'-') unary | primary
    // primary := number[unit|%] | '(' sum ')' | math-function
    // -----------------------------------------------------------------------
    private sealed class Parser(string text, int pos, double emBasePx, double? percentBasePx = null)
    {
        internal int Pos { get; private set; } = pos;

        internal void SkipWhitespace()
        {
            while (Pos < text.Length && char.IsWhiteSpace(text[Pos]))
                Pos++;
        }

        internal bool TryParseFunction(string name, out MathValue result)
        {
            result = default;
            Pos += name.Length + 1; // name + '('
            return TryParseFunctionBody(name, 0, out result);
        }

        private bool TryParseFunctionBody(string name, int depth, out MathValue result)
        {
            result = default;
            if (depth > MaxDepth)
                return false;

            var args = new List<MathValue>();
            while (true)
            {
                if (!TryParseSum(depth + 1, out MathValue arg))
                    return false;
                args.Add(arg);
                SkipWhitespace();
                if (Pos < text.Length && text[Pos] == ',')
                {
                    Pos++;
                    continue;
                }
                break;
            }

            SkipWhitespace();
            if (Pos >= text.Length || text[Pos] != ')')
                return false;
            Pos++;

            switch (name)
            {
                case "calc":
                    if (args.Count != 1) return false;
                    result = args[0];
                    return true;
                case "min":
                case "max":
                    return TryMinMax(args, wantMin: name == "min", out result);
                case "clamp":
                    if (args.Count != 3) return false;
                    // clamp(MIN, VAL, MAX) = max(MIN, min(VAL, MAX))
                    if (!TryMinMax([args[1], args[2]], wantMin: true, out MathValue capped))
                        return false;
                    return TryMinMax([args[0], capped], wantMin: false, out result);
                default:
                    return false;
            }
        }

        private bool TryMinMax(List<MathValue> args, bool wantMin, out MathValue result)
        {
            result = default;
            if (args.Count == 0)
                return false;
            bool isLength = args[0].IsLength;
            foreach (MathValue a in args)
            {
                if (a.IsLength != isLength)
                    return false; // mixing lengths and numbers is invalid
            }

            MathValue best = args[0];
            for (int i = 1; i < args.Count; i++)
            {
                MathValue a = args[i];
                if (best.Indeterminate || a.Indeterminate)
                {
                    best = best with { Indeterminate = true };
                    continue;
                }
                if (!isLength)
                {
                    if (wantMin ? a.Number < best.Number : a.Number > best.Number)
                        best = a;
                    continue;
                }
                if (percentBasePx is { } basePx)
                {
                    double aVal = a.Px + a.Percent / 100d * basePx;
                    double bestVal = best.Px + best.Percent / 100d * basePx;
                    if (wantMin ? aVal < bestVal : aVal > bestVal)
                        best = a;
                    continue;
                }
                if (a.Percent == best.Percent)
                {
                    if (wantMin ? a.Px < best.Px : a.Px > best.Px)
                        best = a;
                    continue;
                }
                // Different % coefficients: order is decidable for every
                // non-negative base only when one side dominates in both
                // components; otherwise defer to layout, which re-parses the
                // original text with a concrete percentage base.
                bool aSmaller = a.Px <= best.Px && a.Percent <= best.Percent;
                bool aLarger = a.Px >= best.Px && a.Percent >= best.Percent;
                if (wantMin && aSmaller) best = a;
                else if (!wantMin && aLarger) best = a;
                else if (!aSmaller && !aLarger) best = best with { Indeterminate = true };
            }
            result = best;
            return true;
        }

        private bool TryParseSum(int depth, out MathValue result)
        {
            result = default;
            if (depth > MaxDepth || !TryParseProduct(depth, out result))
                return false;
            while (true)
            {
                SkipWhitespace();
                if (Pos >= text.Length || text[Pos] is not ('+' or '-'))
                    return true;
                char op = text[Pos++];
                if (!TryParseProduct(depth, out MathValue rhs))
                    return false;
                if (result.IsLength != rhs.IsLength)
                    return false;
                double sign = op == '+' ? 1d : -1d;
                bool indeterminate = result.Indeterminate || rhs.Indeterminate;
                result = result.IsLength
                    ? MathValue.Length(result.Px + sign * rhs.Px, result.Percent + sign * rhs.Percent)
                        with { Indeterminate = indeterminate }
                    : MathValue.Num(result.Number + sign * rhs.Number)
                        with { Indeterminate = indeterminate };
            }
        }

        private bool TryParseProduct(int depth, out MathValue result)
        {
            result = default;
            if (!TryParseUnary(depth, out result))
                return false;
            while (true)
            {
                SkipWhitespace();
                if (Pos >= text.Length || text[Pos] is not ('*' or '/'))
                    return true;
                char op = text[Pos++];
                if (!TryParseUnary(depth, out MathValue rhs))
                    return false;

                bool indeterminate = result.Indeterminate || rhs.Indeterminate;
                if (op == '*')
                {
                    if (result.IsLength && rhs.IsLength)
                        return false; // length * length is invalid
                    result = result.IsLength
                        ? MathValue.Length(result.Px * rhs.Number, result.Percent * rhs.Number)
                        : rhs.IsLength
                            ? MathValue.Length(rhs.Px * result.Number, rhs.Percent * result.Number)
                            : MathValue.Num(result.Number * rhs.Number);
                }
                else
                {
                    if (rhs.IsLength || rhs.Number == 0d)
                        return false; // divide by a length or by zero is invalid
                    result = result.IsLength
                        ? MathValue.Length(result.Px / rhs.Number, result.Percent / rhs.Number)
                        : MathValue.Num(result.Number / rhs.Number);
                }
                result = result with { Indeterminate = indeterminate };
            }
        }

        private bool TryParseUnary(int depth, out MathValue result)
        {
            result = default;
            if (depth > MaxDepth)
                return false;
            SkipWhitespace();
            if (Pos < text.Length && text[Pos] is '+' or '-')
            {
                char sign = text[Pos++];
                if (!TryParseUnary(depth + 1, out result))
                    return false;
                if (sign == '-')
                {
                    result = result.IsLength
                        ? MathValue.Length(-result.Px, -result.Percent) with { Indeterminate = result.Indeterminate }
                        : MathValue.Num(-result.Number) with { Indeterminate = result.Indeterminate };
                }
                return true;
            }
            return TryParsePrimary(depth, out result);
        }

        private bool TryParsePrimary(int depth, out MathValue result)
        {
            result = default;
            SkipWhitespace();
            if (Pos >= text.Length)
                return false;

            if (text[Pos] == '(')
            {
                Pos++;
                if (!TryParseSum(depth + 1, out result))
                    return false;
                SkipWhitespace();
                if (Pos >= text.Length || text[Pos] != ')')
                    return false;
                Pos++;
                return true;
            }

            if (TryMathFunctionNameAt(text, Pos, out string name))
            {
                Pos += name.Length + 1;
                return TryParseFunctionBody(name, depth + 1, out result);
            }

            return TryParseNumber(out result);
        }

        private bool TryParseNumber(out MathValue result)
        {
            result = default;
            int start = Pos;
            bool anyDigit = false;
            while (Pos < text.Length && char.IsDigit(text[Pos])) { Pos++; anyDigit = true; }
            if (Pos < text.Length && text[Pos] == '.')
            {
                Pos++;
                while (Pos < text.Length && char.IsDigit(text[Pos])) { Pos++; anyDigit = true; }
            }
            if (!anyDigit)
                return false;
            if (Pos < text.Length && text[Pos] is 'e' or 'E')
            {
                int expStart = Pos;
                Pos++;
                if (Pos < text.Length && text[Pos] is '+' or '-') Pos++;
                bool expDigit = false;
                while (Pos < text.Length && char.IsDigit(text[Pos])) { Pos++; expDigit = true; }
                if (!expDigit) Pos = expStart; // "1em" — the e belongs to the unit
            }

            if (!double.TryParse(text.AsSpan(start, Pos - start),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out double n)
                || !double.IsFinite(n))
                return false;

            if (Pos < text.Length && text[Pos] == '%')
            {
                Pos++;
                result = MathValue.Length(0d, n);
                return true;
            }

            int unitStart = Pos;
            while (Pos < text.Length && char.IsLetter(text[Pos]))
                Pos++;
            if (unitStart == Pos)
            {
                result = MathValue.Num(n);
                return true;
            }

            double factor = text[unitStart..Pos].ToLowerInvariant() switch
            {
                "px" => 1d,
                "pt" => 4d / 3d,
                "pc" => 16d,
                "in" => 96d,
                "cm" => 96d / 2.54d,
                "mm" => 96d / 25.4d,
                "q" => 96d / 101.6d,
                "em" => emBasePx,
                "rem" => RootFontSizePx,
                _ => double.NaN,
            };
            if (double.IsNaN(factor))
                return false;
            result = MathValue.Length(n * factor);
            return double.IsFinite(result.Px);
        }
    }
}
