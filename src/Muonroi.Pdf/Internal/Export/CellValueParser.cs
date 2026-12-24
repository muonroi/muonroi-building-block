using System.Text.RegularExpressions;

namespace Muonroi.Pdf.Internal.Export;

internal enum CellNumberKind
{
    Number,
    Percent,
    Currency,
}

/// <summary>A successfully recognised numeric cell value.</summary>
internal sealed record CellNumber(decimal Value, CellNumberKind Kind, string? CurrencySymbol);

/// <summary>
/// Recognises whole-cell numbers as authored in Vietnamese and invariant formats:
/// <c>1.234.567,89</c>, <c>1,234,567.89</c>, <c>15%</c>, <c>1.500.000 ₫</c>,
/// <c>(2.000)</c> (accounting negative). Anything else stays text.
/// </summary>
internal static partial class CellValueParser
{
    private static readonly string[] CurrencyTokens =
        { "₫", "VNĐ", "VND", "đ", "$", "€", "£", "¥" };

    // 1.234.567,89 | 1.234.567 | 1234,89  (dot = thousands, comma = decimal)
    [GeneratedRegex(@"^-?\d{1,3}(\.\d{3})+(,\d+)?$|^-?\d+,\d+$")]
    private static partial Regex VietnameseNumber();

    // 1,234,567.89 | 1,234,567 | 1234.89  (comma = thousands, dot = decimal)
    [GeneratedRegex(@"^-?\d{1,3}(,\d{3})+(\.\d+)?$|^-?\d+\.\d+$")]
    private static partial Regex InvariantNumber();

    [GeneratedRegex(@"^-?\d+$")]
    private static partial Regex PlainInteger();

    internal static bool TryParse(string? text, out CellNumber result)
    {
        result = null!;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string s = text.Trim();
        bool negative = false;
        if (s.StartsWith('(') && s.EndsWith(')'))
        {
            negative = true;
            s = s[1..^1].Trim();
        }

        var kind = CellNumberKind.Number;
        string? currency = null;
        if (s.EndsWith('%'))
        {
            kind = CellNumberKind.Percent;
            s = s[..^1].Trim();
        }
        else
        {
            foreach (string token in CurrencyTokens)
            {
                if (s.EndsWith(token, StringComparison.OrdinalIgnoreCase))
                {
                    currency = token;
                    s = s[..^token.Length].Trim();
                    break;
                }
                if (s.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                {
                    currency = token;
                    s = s[token.Length..].Trim();
                    break;
                }
            }
            if (currency is not null)
                kind = CellNumberKind.Currency;
        }

        // Inner spaces are thousand grouping in some locales ("1 234 567").
        s = s.Replace(" ", string.Empty).Replace("\u00A0", string.Empty);
        if (s.Length == 0 || s.Any(c => !(char.IsDigit(c) || c is '.' or ',' or '-' or '+')))
            return false;

        string normalized;
        if (PlainInteger().IsMatch(s))
            normalized = s;
        else if (VietnameseNumber().IsMatch(s))
            normalized = s.Replace(".", string.Empty).Replace(',', '.');
        else if (InvariantNumber().IsMatch(s))
            normalized = s.Replace(",", string.Empty);
        else
            return false;

        if (!decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal value))
            return false;

        if (negative)
            value = -Math.Abs(value);
        if (kind == CellNumberKind.Percent)
            value /= 100m;

        result = new CellNumber(value, kind, currency);
        return true;
    }
}
