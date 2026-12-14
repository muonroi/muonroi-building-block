namespace Muonroi.Logging.Masking;

/// <summary>
/// Masks sensitive values by key and by content. Masking is fail-closed: when a pattern cannot be
/// evaluated (regex timeout twice, or any unexpected error) the whole text becomes
/// <see cref="MaskingFailed"/> instead of leaking the original.
/// </summary>
public sealed class MLogMasker
{
    /// <summary>The value written when masking could not complete.</summary>
    public const string MaskingFailed = "[MASKING_FAILED]";

    private const string Mask = "***";
    private const int SuffixMatchMinLength = 5;
    private const int PartialMinLength = 8;
    private const int CardMinDigits = 13;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    private static readonly Regex EscapedJsonPair = new(
        @"(?<q>\\+(?:""|u0022))(?<k>[^""\\]{1,64})\k<q>\s*:\s*\k<q>(?<v>(?:(?!\k<q>).)*)\k<q>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex JsonStringPair = new(
        @"""(?<k>[^""\\]{1,64})""\s*:\s*""(?<v>(?:[^""\\]|\\.)*)""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex JsonNumberPair = new(
        @"""(?<k>[^""\\]{1,64})""\s*:\s*(?<v>-?\d[\d.eE+\-]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex KeyValuePair = new(
        @"(?<k>[A-Za-z0-9_.\-]{1,64})\s*=\s*(?<v>[^\s;&,""'<>]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex Jwt = new(
        @"\b[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex Bearer = new(
        @"\bBearer\s+[A-Za-z0-9\-_.=~+/]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, Timeout);

    private static readonly Regex Email = new(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex CardNumber = new(
        @"(?<!\d)\d{13,19}(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    private readonly HashSet<string> _fullKeys;
    private readonly HashSet<string> _partialKeys;
    private readonly bool _maskContent;
    private readonly MatchEvaluator _pairEvaluator;
    private readonly MatchEvaluator _numberPairEvaluator;

    /// <summary>Creates a masker from a snapshot of <paramref name="options"/>.</summary>
    /// <param name="options">The masking configuration.</param>
    public MLogMasker(MLogMaskingOptions options)
    {
        MGuard.NotNull(options);
        _fullKeys = Normalize(options.FullMaskKeys);
        _partialKeys = Normalize(options.PartialMaskKeys);
        _maskContent = options.MaskContent;
        _pairEvaluator = MaskPairValue;
        _numberPairEvaluator = MaskNumberPairValue;
    }

    /// <summary>
    /// Returns whether <paramref name="key"/> names a sensitive value. A normalized key matches a configured
    /// key exactly, or ends with a configured key of at least 5 characters (<c>newPassword</c>).
    /// </summary>
    /// <param name="key">The property, placeholder or field name.</param>
    /// <param name="partial">Set to <see langword="true"/> when the value keeps its last 4 characters.</param>
    public bool IsSensitiveKey(string key, out bool partial)
    {
        partial = false;
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        string normalized = NormalizeKey(key);
        if (Matches(_fullKeys, normalized))
        {
            return true;
        }

        partial = Matches(_partialKeys, normalized);
        return partial;
    }

    /// <summary>
    /// Masks one value: a sensitive key gives <c>***</c> (or <c>***</c> + last 4 for partial keys), a string
    /// goes through <see cref="MaskText"/>, and any other value is returned unchanged.
    /// </summary>
    /// <param name="key">The value's key, or <see langword="null"/> when unknown.</param>
    /// <param name="value">The value to mask.</param>
    public object? MaskValue(string? key, object? value)
    {
        if (key != null && IsSensitiveKey(key, out bool partial))
        {
            return value == null ? null : MaskSensitive(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty, partial);
        }

        return value is string text ? MaskText(text) : value;
    }

    /// <summary>Masks secrets found in free text. Returns <see cref="MaskingFailed"/> when masking fails.</summary>
    /// <param name="text">The text to scan.</param>
    public string MaskText(string text)
    {
        if (!_maskContent || string.IsNullOrEmpty(text))
        {
            return text;
        }

        try
        {
            string result = text;
            // Each pattern runs only when its required literal is present (cheap prefilter).
            bool masked =
                (!(result.Contains(':') && (result.Contains('"') || result.Contains("u0022", StringComparison.Ordinal)))
                    || (TryApplyPairs(EscapedJsonPair, ref result, _pairEvaluator, "EscapedJson")
                        && TryApplyPairs(JsonStringPair, ref result, _pairEvaluator, "JsonString")
                        && TryApply(JsonNumberPair, ref result, _numberPairEvaluator, "JsonNumber")))
                && (!result.Contains('=') || TryApply(KeyValuePair, ref result, _pairEvaluator, "KeyValue"))
                && (CountOf(result, '.') < 2 || TryApply(Jwt, ref result, static _ => "***JWT***", "Jwt"))
                && (!result.Contains("bearer", StringComparison.OrdinalIgnoreCase) || TryApply(Bearer, ref result, static _ => "Bearer ***", "Bearer"))
                && (!result.Contains('@') || TryApply(Email, ref result, static _ => "***@***", "Email"))
                && (!HasDigitRun(result, CardMinDigits) || TryApply(CardNumber, ref result, static m => IsLuhnValid(m.Value) ? "****" + m.Value[^4..] : m.Value, "Card"));

            return masked ? result : MaskingFailed;
        }
        catch (Exception ex)
        {
            MLogSelfDiagnostics.Report("Masker.MaskText", TypeName(ex), "[message omitted]");
            return MaskingFailed;
        }
    }

    private static bool TryApply(Regex regex, ref string input, MatchEvaluator evaluator, string pattern)
    {
        // One retry: a timeout can be caused by a transient CPU stall rather than the input.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                input = regex.Replace(input, evaluator);
                return true;
            }
            catch (RegexMatchTimeoutException ex)
            {
                if (attempt == 1)
                {
                    MLogSelfDiagnostics.Report("Masker.Timeout", TypeName(ex), $"pattern {pattern}, input length {input.Length}");
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Like <see cref="TryApply"/>, but a pair whose key is not sensitive does not consume its value: the
    /// scan resumes at the value, so pairs nested in an escaped JSON string value are still found.
    /// </summary>
    private static bool TryApplyPairs(Regex regex, ref string input, MatchEvaluator evaluator, string pattern)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                input = ReplacePairs(regex, input, evaluator);
                return true;
            }
            catch (RegexMatchTimeoutException ex)
            {
                if (attempt == 1)
                {
                    MLogSelfDiagnostics.Report("Masker.Timeout", TypeName(ex), $"pattern {pattern}, input length {input.Length}");
                }
            }
        }

        return false;
    }

    private static string ReplacePairs(Regex regex, string input, MatchEvaluator evaluator)
    {
        StringBuilder? output = null;
        int copied = 0;
        Match match = regex.Match(input);
        while (match.Success)
        {
            string original = match.Value;
            string replacement = evaluator(match);
            int next;
            if (string.Equals(replacement, original, StringComparison.Ordinal))
            {
                next = match.Groups["v"].Index;
            }
            else
            {
                output ??= new StringBuilder(input.Length);
                output.Append(input, copied, match.Index - copied).Append(replacement);
                copied = match.Index + match.Length;
                next = copied;
            }

            match = regex.Match(input, Math.Max(next, match.Index + 1));
        }

        return output == null ? input : output.Append(input, copied, input.Length - copied).ToString();
    }

    private static string TypeName(Exception ex) => ex.GetType().FullName ?? ex.GetType().Name;

    private string MaskPairValue(Match match)
    {
        if (!IsSensitiveKey(match.Groups["k"].Value, out bool partial))
        {
            return match.Value;
        }

        Group value = match.Groups["v"];
        return ReplaceGroup(match, value, MaskSensitive(value.Value, partial));
    }

    private string MaskNumberPairValue(Match match)
    {
        if (!IsSensitiveKey(match.Groups["k"].Value, out bool partial))
        {
            return match.Value;
        }

        Group value = match.Groups["v"];
        return ReplaceGroup(match, value, "\"" + MaskSensitive(value.Value, partial) + "\"");
    }

    private static string ReplaceGroup(Match match, Group group, string replacement)
    {
        int start = group.Index - match.Index;
        return string.Concat(match.Value.AsSpan(0, start), replacement, match.Value.AsSpan(start + group.Length));
    }

    private static string MaskSensitive(string value, bool partial)
    {
        // Already-masked values stay as they are, so masking is idempotent.
        if (value.StartsWith(Mask, StringComparison.Ordinal))
        {
            return partial ? value : Mask;
        }

        return !partial || value.Length < PartialMinLength ? Mask : Mask + value[^4..];
    }

    private static bool Matches(HashSet<string> keys, string normalized)
    {
        if (keys.Contains(normalized))
        {
            return true;
        }

        foreach (string key in keys)
        {
            if (key.Length >= SuffixMatchMinLength && normalized.Length > key.Length && normalized.EndsWith(key, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<string> Normalize(IEnumerable<string>? keys)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (keys != null)
        {
            foreach (string key in keys)
            {
                result.Add(NormalizeKey(key));
            }
        }

        return result;
    }

    private static string NormalizeKey(string key)
    {
        Span<char> buffer = key.Length <= 128 ? stackalloc char[key.Length] : new char[key.Length];
        int length = 0;
        foreach (char c in key)
        {
            if (c is not ('_' or '-' or '.' or ' '))
            {
                buffer[length++] = char.ToLowerInvariant(c);
            }
        }

        return new string(buffer[..length]);
    }

    private static int CountOf(string text, char value)
    {
        int count = 0;
        foreach (char c in text)
        {
            if (c == value && ++count >= 2)
            {
                break;
            }
        }

        return count;
    }

    private static bool HasDigitRun(string text, int length)
    {
        int run = 0;
        foreach (char c in text)
        {
            run = char.IsAsciiDigit(c) ? run + 1 : 0;
            if (run >= length)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLuhnValid(string digits)
    {
        int sum = 0;
        bool doubleIt = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            int d = digits[i] - '0';
            if (doubleIt)
            {
                d *= 2;
                if (d > 9)
                {
                    d -= 9;
                }
            }

            sum += d;
            doubleIt = !doubleIt;
        }

        return sum % 10 == 0;
    }
}
