namespace Muonroi.Logging.Masking;

/// <summary>
/// Masks sensitive values by key and by content. Masking is fail-closed: when a pattern cannot be
/// evaluated (regex timeout twice, the per-call time budget is spent, or any unexpected error) the whole
/// text becomes <see cref="MaskingFailed"/> instead of leaking the original.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
public sealed class MLogMasker
{
    /// <summary>The value written when masking could not complete.</summary>
    public const string MaskingFailed = "[MASKING_FAILED]";

    private const string Mask = "***";
    private const int ContainsMatchMinLength = 5;
    private const int PartialMinLength = 8;
    private const int CardMinDigits = 13;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);

    // Short keys (< 5 chars) also match as a prefix or suffix of a longer key (dbPwd, otpCode), except where
    // that hits ordinary words: "pan" (timespan, company) never, "pin" only as a suffix (userPin, not pinned).
    private static readonly HashSet<string> NoShortSuffix = new(StringComparer.Ordinal) { "pan" };
    private static readonly HashSet<string> NoShortPrefix = new(StringComparer.Ordinal) { "pan", "pin" };

    // A JSON string pair at any escape depth (\" \\\" \u0022 ...). The match starts at the beginning of a
    // backslash run, and a delimiter preceded by a backslash belongs to a deeper level (an escaped quote).
    private static readonly Regex EscapedJsonPair = new(
        @"(?<!\\)(?<q>\\+(?:""|u0022))(?<k>[^""\\]{1,64})\k<q>\s*:\s*\k<q>(?<v>(?:(?!(?<!\\)\k<q>).)*)(?<!\\)\k<q>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex JsonStringPair = new(
        @"(?<!\\)""(?<k>[^""\\]{1,64})""\s*:\s*""(?<v>(?:[^""\\]|\\.)*)""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    // A number or boolean under a key, plain or escaped.
    private static readonly Regex JsonScalarPair = new(
        @"(?<!\\)(?<q>""|\\+(?:""|u0022))(?<k>[^""\\]{1,64})\k<q>\s*:\s*(?<v>-?\d[\d.eE+\-]*|true|false)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    // An array or object under a key, plain or escaped; the value end is found by bracket matching.
    private static readonly Regex JsonStructuredPair = new(
        @"(?<!\\)(?<q>""|\\+(?:""|u0022))(?<k>[^""\\]{1,64})\k<q>\s*:\s*(?<v>[\[{])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    // key=value or key: value; a value is quoted, or runs to the next ; & , or line end.
    private static readonly Regex KeyValuePair = new(
        @"(?<![A-Za-z0-9_.\-])(?<k>[A-Za-z0-9_.\-]{1,64})[ \t]*[=:][ \t]*(?<v>""[^""\r\n]*""|'[^'\r\n]*'|[^;&,\r\n""'<>]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex Jwt = new(
        @"\beyJ[A-Za-z0-9_-]{7,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex Bearer = new(
        @"\bBearer\s+[A-Za-z0-9\-_.=~+/]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, Timeout);

    private static readonly Regex Basic = new(
        @"\bBasic\s+[A-Za-z0-9+/]{8,}={0,2}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, Timeout);

    private static readonly Regex Email = new(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    // Issuer prefixes 3-6 (Amex, Visa, Mastercard, Discover...), not inside a hex or alphanumeric id.
    private static readonly Regex CardNumber = new(
        @"(?<![0-9A-Za-z])[3-6]\d{12,18}(?![0-9A-Za-z])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, Timeout);

    private const int TemplateCacheLimit = 4096;

    private readonly ConcurrentDictionary<string, string> _templates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _fullKeys;
    private readonly HashSet<string> _partialKeys;
    private readonly bool _maskContent;

    /// <summary>Creates a masker from a snapshot of <paramref name="options"/>.</summary>
    /// <param name="options">The masking configuration.</param>
    public MLogMasker(MLogMaskingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _fullKeys = Normalize(options.FullMaskKeys);
        _partialKeys = Normalize(options.PartialMaskKeys);
        _maskContent = options.MaskContent;
    }

    /// <summary>
    /// Returns whether <paramref name="key"/> names a sensitive value. After normalization (lower-case;
    /// <c>_ - . :</c> and spaces removed) a key matches a configured key exactly, contains a configured key
    /// of at least 5 characters (<c>passwordConfirmation</c>), or starts/ends with a shorter one
    /// (<c>dbPwd</c>, <c>otpCode</c>).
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
            var scan = new Scan(this, text);
            // Each pattern runs only when its required literal is present (cheap prefilter).
            bool masked =
                (!(text.Contains(':') && (text.Contains('"') || text.Contains("u0022", StringComparison.Ordinal)))
                    || (scan.Pairs(EscapedJsonPair, "EscapedJson")
                        && scan.Pairs(JsonStringPair, "JsonString")
                        && scan.Pairs(JsonScalarPair, "JsonScalar", quoteValue: true)
                        && scan.Structured()))
                && (!(scan.Text.Contains('=') || scan.Text.Contains(':')) || scan.Pairs(KeyValuePair, "KeyValue"))
                && (!scan.Text.Contains("eyJ", StringComparison.Ordinal) || scan.Replace(Jwt, static _ => "***JWT***", "Jwt"))
                && (!scan.Text.Contains("bearer", StringComparison.OrdinalIgnoreCase) || scan.Replace(Bearer, static _ => "Bearer ***", "Bearer"))
                && (!scan.Text.Contains("basic", StringComparison.OrdinalIgnoreCase) || scan.Replace(Basic, static _ => "Basic ***", "Basic"))
                && (!scan.Text.Contains('@') || scan.Replace(Email, static _ => "***@***", "Email"))
                && (!HasDigitRun(scan.Text, CardMinDigits) || scan.Replace(CardNumber, static m => IsLuhnValid(m.Value) ? "****" + m.Value[^4..] : m.Value, "Card"));

            return masked ? scan.Text : MaskingFailed;
        }
        catch (Exception ex)
        {
            MLogSelfDiagnostics.Report("Masker.MaskText", TypeName(ex), "[message omitted]");
            return MaskingFailed;
        }
    }

    /// <summary>
    /// Masks the literal text of a message template (between placeholders), so a secret written into the
    /// template itself (<c>"password=hunter2"</c>, an interpolated string) is masked too. Placeholders are kept.
    /// </summary>
    internal string MaskTemplate(string template)
    {
        if (!_maskContent || string.IsNullOrEmpty(template))
        {
            return template;
        }

        if (_templates.TryGetValue(template, out string? cached))
        {
            return cached;
        }

        string masked = MLogDetach.MapLiterals(template, segment => segment.Length == 0 ? segment : MaskText(segment));
        if (_templates.Count < TemplateCacheLimit)
        {
            _templates.TryAdd(template, masked);
        }

        return masked;
    }

    /// <summary>Returns the masked value for a pair match, or <see langword="null"/> when the key is not sensitive.</summary>
    private string? MaskPair(Match match, bool quoteValue)
    {
        if (!IsSensitiveKey(match.Groups["k"].Value, out bool partial))
        {
            return null;
        }

        Group value = match.Groups["v"];
        string raw = value.Value;
        string quote = match.Groups["q"].Value;
        string masked;
        if (raw.Length >= 2 && raw[0] is '"' or '\'' && raw[^1] == raw[0])
        {
            // Quoted key=value: keep the quotes, mask what is inside.
            masked = raw[0] + MaskSensitive(raw[1..^1], partial) + raw[0];
        }
        else if (quoteValue)
        {
            // A JSON number or boolean becomes a string at the same escape level.
            masked = quote + MaskSensitive(raw, partial) + quote;
        }
        else
        {
            masked = MaskSensitive(raw, partial);
        }

        int start = value.Index - match.Index;
        return string.Concat(match.Value.AsSpan(0, start), masked, match.Value.AsSpan(start + value.Length));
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

    private bool Matches(HashSet<string> keys, string normalized)
    {
        if (keys.Contains(normalized))
        {
            return true;
        }

        foreach (string key in keys)
        {
            if (normalized.Length <= key.Length)
            {
                continue;
            }

            bool hit = key.Length >= ContainsMatchMinLength
                ? normalized.Contains(key, StringComparison.Ordinal)
                : (!NoShortSuffix.Contains(key) && normalized.EndsWith(key, StringComparison.Ordinal))
                    || (!NoShortPrefix.Contains(key) && normalized.StartsWith(key, StringComparison.Ordinal));
            if (hit)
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
            if (c is not ('_' or '-' or '.' or ' ' or ':'))
            {
                buffer[length++] = char.ToLowerInvariant(c);
            }
        }

        return new string(buffer[..length]);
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

    /// <summary>Returns the index of the bracket closing the one at <paramref name="open"/>, or the last index.</summary>
    private static int FindClose(string text, int open)
    {
        int depth = 0;
        bool inString = false;
        for (int i = open; i < text.Length; i++)
        {
            char c = text[i];
            if (inString)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '[' or '{':
                    depth++;
                    break;
                case ']' or '}' when --depth == 0:
                    return i;
            }
        }

        return text.Length - 1;
    }

    private static string TypeName(Exception ex) => ex.GetType().FullName ?? ex.GetType().Name;

    /// <summary>One masking pass over a text, with a shared time budget across all patterns.</summary>
    private sealed class Scan(MLogMasker owner, string text)
    {
        private readonly long _started = Stopwatch.GetTimestamp();

        public string Text { get; private set; } = text;

        /// <summary>Replaces every match; one retry on a regex timeout.</summary>
        public bool Replace(Regex regex, MatchEvaluator evaluator, string pattern)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (OverBudget(pattern))
                {
                    return false;
                }

                try
                {
                    Text = regex.Replace(Text, evaluator);
                    return true;
                }
                catch (RegexMatchTimeoutException ex)
                {
                    // Retry once: a timeout can come from a transient CPU stall rather than the input.
                    if (attempt == 1)
                    {
                        MLogSelfDiagnostics.Report("Masker.Timeout", TypeName(ex), $"pattern {pattern}, input length {Text.Length}");
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Masks pair values. A pair whose key is not sensitive does not consume its value: the scan resumes at
        /// the value, so pairs nested inside it (escaped JSON, "user=bob password=x") are still found.
        /// </summary>
        public bool Pairs(Regex regex, string pattern, bool quoteValue = false)
        {
            return Walk(regex, pattern, match =>
            {
                string? replacement = owner.MaskPair(match, quoteValue);
                return replacement == null ? null : (match.Index, match.Index + match.Length, replacement);
            });
        }

        /// <summary>Masks a whole array or object under a sensitive key.</summary>
        public bool Structured()
        {
            return Walk(JsonStructuredPair, "JsonStructured", match =>
            {
                if (!owner.IsSensitiveKey(match.Groups["k"].Value, out _))
                {
                    return null;
                }

                Group value = match.Groups["v"];
                string quote = match.Groups["q"].Value;
                return (value.Index, FindClose(Text, value.Index) + 1, quote + Mask + quote);
            });
        }

        private bool Walk(Regex regex, string pattern, Func<Match, (int Start, int End, string Replacement)?> replace)
        {
            StringBuilder? output = null;
            int copied = 0;
            int position = 0;
            string input = Text;
            while (position <= input.Length)
            {
                if (OverBudget(pattern))
                {
                    return false;
                }

                Match match;
                try
                {
                    match = regex.Match(input, position);
                }
                catch (RegexMatchTimeoutException ex)
                {
                    MLogSelfDiagnostics.Report("Masker.Timeout", TypeName(ex), $"pattern {pattern}, input length {input.Length}");
                    return false;
                }

                if (!match.Success)
                {
                    break;
                }

                (int Start, int End, string Replacement)? edit = replace(match);
                if (edit is { } change && change.Start >= copied)
                {
                    output ??= new StringBuilder(input.Length);
                    output.Append(input, copied, change.Start - copied).Append(change.Replacement);
                    copied = change.End;
                    position = Math.Max(change.End, match.Index + 1);
                }
                else
                {
                    position = Math.Max(match.Groups["v"].Index, match.Index + 1);
                }
            }

            if (output != null)
            {
                Text = output.Append(input, copied, input.Length - copied).ToString();
            }

            return true;
        }

        private bool OverBudget(string pattern)
        {
            if (Stopwatch.GetElapsedTime(_started) <= Budget)
            {
                return false;
            }

            MLogSelfDiagnostics.Report("Masker.Budget", "System.TimeoutException", $"pattern {pattern}, input length {Text.Length}");
            return true;
        }
    }
}
