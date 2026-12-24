using System.Globalization;
using System.Text.Json;

namespace Muonroi.RuleEngine.Abstractions.Execution;

/// <summary>
/// Converts rule fact/output values to <see cref="decimal"/> for money-safe
/// aggregation and comparison. Decimal is used deliberately: aggregating
/// prices or discounts through <see cref="double"/> accumulates binary
/// floating-point error into amounts.
/// </summary>
public static class RuleNumericValue
{
    /// <summary>
    /// Attempts to interpret <paramref name="value"/> as a decimal number.
    /// Accepts the built-in numeric types, numeric strings (invariant
    /// culture) and JSON numbers. Booleans, <c>null</c>, NaN/infinity and
    /// non-numeric strings are rejected.
    /// </summary>
    /// <param name="value">The value to convert.</param>
    /// <param name="result">The decimal value when conversion succeeds.</param>
    /// <returns><c>true</c> when the value is numeric.</returns>
    public static bool TryToDecimal(object? value, out decimal result)
    {
        result = 0m;
        switch (value)
        {
            case null:
            case bool:
                return false;
            case decimal d:
                result = d;
                return true;
            case byte or sbyte or short or ushort or int or uint or long:
                result = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                return true;
            case ulong ul:
                result = ul;
                return true;
            case float f when float.IsFinite(f):
                result = (decimal)f;
                return true;
            case double db when double.IsFinite(db):
                try
                {
                    result = (decimal)db;
                    return true;
                }
                catch (OverflowException)
                {
                    return false;
                }
            case string s:
                return decimal.TryParse(
                    s.Trim(), NumberStyles.Float | NumberStyles.AllowThousands,
                    CultureInfo.InvariantCulture, out result);
            case JsonElement { ValueKind: JsonValueKind.Number } je:
                return je.TryGetDecimal(out result);
            case JsonElement { ValueKind: JsonValueKind.String } je:
                return TryToDecimal(je.GetString(), out result);
            default:
                return false;
        }
    }

    /// <summary>
    /// Value equality for rule outputs: numeric values compare by decimal
    /// value across types (so <c>10</c>, <c>10.0</c> and <c>"10"</c> are
    /// equal), strings compare ordinally, everything else uses
    /// <see cref="object.Equals(object, object)"/>.
    /// </summary>
    /// <param name="left">First value.</param>
    /// <param name="right">Second value.</param>
    /// <returns><c>true</c> when the values are equal under rule semantics.</returns>
    public static bool ValuesEqual(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        if (TryToDecimal(left, out decimal l) && TryToDecimal(right, out decimal r))
        {
            return l == r;
        }

        if (left is string ls && right is string rs)
        {
            return string.Equals(ls, rs, StringComparison.Ordinal);
        }

        return left.Equals(right);
    }

    /// <summary>
    /// Total ordering for rule outputs, used by OUTPUT ORDER hit policy:
    /// <c>null</c> sorts first, numbers compare by decimal value, strings
    /// ordinally, booleans false-before-true, and mixed non-numeric types
    /// fall back to ordinal comparison of their invariant text form.
    /// </summary>
    /// <param name="left">First value.</param>
    /// <param name="right">Second value.</param>
    /// <returns>Negative, zero or positive as <paramref name="left"/> sorts before, equal to, or after <paramref name="right"/>.</returns>
    public static int CompareValues(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return left is null ? (right is null ? 0 : -1) : 1;
        }

        if (TryToDecimal(left, out decimal l) && TryToDecimal(right, out decimal r))
        {
            return l.CompareTo(r);
        }

        if (left is bool lb && right is bool rb)
        {
            return lb.CompareTo(rb);
        }

        return string.Compare(
            Convert.ToString(left, CultureInfo.InvariantCulture),
            Convert.ToString(right, CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }
}
