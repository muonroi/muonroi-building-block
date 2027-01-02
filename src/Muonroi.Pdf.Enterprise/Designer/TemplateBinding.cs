#pragma warning disable CS1591 // Designer/lifecycle API documented at type level
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Muonroi.Pdf.Enterprise.Designer;

/// <summary>Missing-fact behaviour for template binding.</summary>
public enum PdfBindingMissingMode { Strict, Lenient }

/// <summary>Binding diagnostic (missing fact, formatter issue).</summary>
public sealed record PdfBindingDiagnostic(string Code, string Message, string? FactPath = null);

/// <summary>Typed binding failure (syntax, missing fact in strict mode, cap exceeded).</summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Typed designer exception.")]
public sealed class PdfTemplateBindingException(string message) : Exception(message);

/// <summary>One fact a template requires (binding-schema extraction for Studio picker).</summary>
public sealed record PdfBindingFact(string Path, bool Required, IReadOnlyList<string> Formatters);

/// <summary>Extracted binding schema of a template.</summary>
public sealed record PdfBindingSchema(IReadOnlyList<PdfBindingFact> Facts);

/// <summary>Binding caps (DoS guard for user-edited templates).</summary>
public sealed record PdfBindingLimits
{
    public int MaxTemplateBytes { get; init; } = 512 * 1024;
    public int MaxOutputBytes { get; init; } = 2 * 1024 * 1024;
    public int MaxLoopIterations { get; init; } = 10_000;
    public int MaxDepth { get; init; } = 32;
}

/// <summary>Result of binding facts into a template.</summary>
public sealed record PdfBindingResult(string Html, IReadOnlyList<PdfBindingDiagnostic> Diagnostics);

/// <summary>
/// Minimal, sandboxed fact-binding engine for designer templates. Syntax mirrors the
/// Studio fact bag: <c>{{fact}}</c>, <c>{{order.total | money}}</c>,
/// <c>{{#each items}}...{{this.name}} {{@index}}...{{/each}}</c>,
/// <c>{{#if tier == 'vip'}}...{{else}}...{{/if}}</c>, <c>{{{rawHtml}}}</c> (explicit raw).
/// Values are HTML-escaped by default. No IO, no reflection: facts are dictionaries,
/// lists, primitives or <see cref="JsonElement"/> only. Rule engine computes numbers;
/// the template only presents them (formatters: money, number, percent, date, upper,
/// lower, default).
/// </summary>
/// <remarks>
/// Decision vs Scriban (already a RuleEngine adapter, CPM 7.2.5, BSD-2): Scriban's
/// object model leans on reflection/member accessors, which fights NativeAOT/trimming
/// and widens the sandbox surface for user-edited templates. This engine is ~400 LOC,
/// allocation-light, AOT-safe and deliberately inexpressive (no arithmetic, no calls).
/// </remarks>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Binding validation throws typed exception.")]
public static partial class PdfTemplateBinding
{
    public static PdfBindingResult Bind(
        string templateHtml,
        IReadOnlyDictionary<string, object?> facts,
        PdfBindingMissingMode missingMode = PdfBindingMissingMode.Strict,
        string culture = "vi-VN",
        PdfBindingLimits? limits = null)
    {
        MGuard.NotNull(templateHtml); MGuard.NotNull(facts);
        limits ??= new PdfBindingLimits();
        if (Encoding.UTF8.GetByteCount(templateHtml) > limits.MaxTemplateBytes)
            throw new PdfTemplateBindingException($"Template exceeds {limits.MaxTemplateBytes} bytes.");
        var ctx = new Ctx(facts, missingMode, CultureInfo.GetCultureInfo(culture), limits);
        var sb = new StringBuilder(templateHtml.Length + 256);
        Render(templateHtml, 0, templateHtml.Length, ctx, sb, depth: 0);
        if (sb.Length > limits.MaxOutputBytes)
            throw new PdfTemplateBindingException($"Bound output exceeds {limits.MaxOutputBytes} bytes.");
        return new PdfBindingResult(sb.ToString(), ctx.Diagnostics);
    }

    /// <summary>Extracts the facts a template references (required unless guarded by if/default).</summary>
    public static PdfBindingSchema ExtractSchema(string templateHtml)
    {
        MGuard.NotNull(templateHtml);
        var map = new Dictionary<string, (bool Required, HashSet<string> Fmt)>(StringComparer.Ordinal);
        foreach (Match m in TokenRegex().Matches(templateHtml))
        {
            string inner = m.Groups[1].Value.Trim();
            if (inner.StartsWith("#each ", StringComparison.Ordinal))
                Add(map, inner[6..].Trim(), required: true, null);
            else if (inner.StartsWith("#if ", StringComparison.Ordinal))
            {
                string path = ConditionPath(inner[4..].Trim());
                if (path.Length > 0) Add(map, path, required: false, null);
            }
            else if (inner is "else" || inner.StartsWith("/", StringComparison.Ordinal)) { }
            else
            {
                string[] parts = inner.Split('|');
                string path = parts[0].Trim();
                if (path.StartsWith("this.", StringComparison.Ordinal) || path == "@index") continue;
                bool hasDefault = parts.Skip(1).Any(p => p.Trim().StartsWith("default", StringComparison.Ordinal));
                foreach (string p in parts.Skip(1))
                    Add(map, path, !hasDefault, p.Trim().Split(':')[0].Trim());
                if (parts.Length == 1) Add(map, path, required: true, null);
            }
        }
        return new PdfBindingSchema(map
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new PdfBindingFact(kv.Key, kv.Value.Required, kv.Value.Fmt.OrderBy(f => f).ToList()))
            .ToList());
        static void Add(Dictionary<string, (bool, HashSet<string>)> map, string path, bool required, string? fmt)
        {
            if (!map.TryGetValue(path, out var e)) e = (false, new HashSet<string>());
            map[path] = (e.Item1 || required, e.Item2);
            if (fmt is not null) map[path].Item2.Add(fmt);
        }
    }

    [GeneratedRegex(@"\{\{\{?\s*(.+?)\s*\}?\}\}", RegexOptions.Singleline)]
    private static partial Regex TokenRegex();

    private sealed class Ctx(
        IReadOnlyDictionary<string, object?> facts, PdfBindingMissingMode mode,
        CultureInfo culture, PdfBindingLimits limits)
    {
        public IReadOnlyDictionary<string, object?> Facts = facts;
        public PdfBindingMissingMode Mode = mode;
        public CultureInfo Culture = culture;
        public PdfBindingLimits Limits = limits;
        public List<PdfBindingDiagnostic> Diagnostics = [];
        public int Iterations;
        public Stack<(object? Item, int Index)> Scopes = new();
    }

    private static void Render(string t, int start, int end, Ctx ctx, StringBuilder sb, int depth)
    {
        if (depth > ctx.Limits.MaxDepth)
            throw new PdfTemplateBindingException("Template nesting exceeds max depth.");
        int i = start;
        while (i < end)
        {
            int open = t.IndexOf("{{", i, StringComparison.Ordinal);
            if (open < 0 || open >= end) { sb.Append(t, i, end - i); return; }
            sb.Append(t, i, open - i);
            bool raw = open + 2 < end && t[open + 2] == '{';
            string closeToken = raw ? "}}}" : "}}";
            int close = t.IndexOf(closeToken, open, StringComparison.Ordinal);
            if (close < 0 || close >= end)
                throw new PdfTemplateBindingException($"Unclosed binding at offset {open}.");
            string inner = t[(open + (raw ? 3 : 2))..close].Trim();
            int after = close + closeToken.Length;

            if (inner.StartsWith("#each ", StringComparison.Ordinal))
            {
                var (bodyEnd, elseStart, elseEnd, blockAfter) = FindBlock(t, after, end, "each");
                object? value = Resolve(inner[6..].Trim(), ctx, required: true);
                var items = AsList(value);
                if (items is { Count: > 0 })
                {
                    for (int idx = 0; idx < items.Count; idx++)
                    {
                        if (++ctx.Iterations > ctx.Limits.MaxLoopIterations)
                            throw new PdfTemplateBindingException("Loop iteration cap exceeded.");
                        ctx.Scopes.Push((items[idx], idx));
                        Render(t, after, bodyEnd, ctx, sb, depth + 1);
                        ctx.Scopes.Pop();
                    }
                }
                else if (elseStart >= 0) Render(t, elseStart, elseEnd, ctx, sb, depth + 1);
                i = blockAfter;
            }
            else if (inner.StartsWith("#if ", StringComparison.Ordinal))
            {
                var (bodyEnd, elseStart, elseEnd, blockAfter) = FindBlock(t, after, end, "if");
                if (EvalCondition(inner[4..].Trim(), ctx))
                    Render(t, after, bodyEnd, ctx, sb, depth + 1);
                else if (elseStart >= 0) Render(t, elseStart, elseEnd, ctx, sb, depth + 1);
                i = blockAfter;
            }
            else if (inner is "else" || inner.StartsWith("/", StringComparison.Ordinal))
                throw new PdfTemplateBindingException($"Unexpected '{inner}' without opening block.");
            else
            {
                sb.Append(EvalExpression(inner, ctx, raw));
                i = after;
            }
            if (sb.Length > ctx.Limits.MaxOutputBytes)
                throw new PdfTemplateBindingException("Bound output exceeds cap.");
        }
    }

    private static (int BodyEnd, int ElseStart, int ElseEnd, int After) FindBlock(
        string t, int start, int end, string kind)
    {
        int depth = 1, i = start, elseStart = -1, elseBodyStart = -1;
        while (i < end)
        {
            int open = t.IndexOf("{{", i, StringComparison.Ordinal);
            if (open < 0 || open >= end) break;
            int close = t.IndexOf("}}", open, StringComparison.Ordinal);
            if (close < 0) break;
            string inner = t[(open + 2)..close].Trim();
            if (inner.StartsWith("#" + kind + " ", StringComparison.Ordinal)) depth++;
            else if (inner == "/" + kind)
            {
                if (--depth == 0)
                    return (elseStart >= 0 ? elseStart : open,
                            elseBodyStart, open, close + 2);
            }
            else if (inner == "else" && depth == 1 && elseStart < 0)
            { elseStart = open; elseBodyStart = close + 2; }
            i = close + 2;
        }
        throw new PdfTemplateBindingException($"Unclosed block.");
    }

    private static string EvalExpression(string inner, Ctx ctx, bool raw)
    {
        string[] parts = SplitPipes(inner);
        string path = parts[0].Trim();
        object? value = Resolve(path, ctx, required: false);
        bool missing = value is Missing;
        string? text = null;
        foreach (string part in parts.Skip(1))
        {
            string p = part.Trim();
            string name = p.Split(':')[0].Trim();
            string? arg = p.Contains(':') ? Unquote(p[(p.IndexOf(':') + 1)..].Trim()) : null;
            if (name == "default" && (missing || value is null or ""))
            { text = arg ?? ""; missing = false; value = text; continue; }
            if (missing) continue;
            text = ApplyFormatter(name, arg, value, ctx, path);
            value = text;
        }
        if (missing)
        {
            if (ctx.Mode == PdfBindingMissingMode.Strict)
                throw new PdfTemplateBindingException($"Missing fact '{path}'.");
            ctx.Diagnostics.Add(new PdfBindingDiagnostic("binding.missing-fact", $"Missing fact '{path}'.", path));
            return "";
        }
        text ??= Stringify(value, ctx);
        return raw ? text : Escape(text);
    }

    private static string[] SplitPipes(string inner)
    {
        var parts = new List<string>(); int depth = 0, last = 0; char quote = '\0';
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; }
            else if (c is '\'' or '"') quote = c;
            else if (c == '|' && depth == 0) { parts.Add(inner[last..i]); last = i + 1; }
        }
        parts.Add(inner[last..]);
        return [.. parts];
    }

    private sealed class Missing { public static readonly Missing Instance = new(); }

    private static object? Resolve(string path, Ctx ctx, bool required)
    {
        if (path == "@index")
            return ctx.Scopes.Count > 0 ? ctx.Scopes.Peek().Index : Missing.Instance;
        object? current;
        string[] segs = path.Split('.');
        int startSeg = 0;
        if (segs[0] == "this")
        {
            if (ctx.Scopes.Count == 0) return Missing.Instance;
            current = ctx.Scopes.Peek().Item; startSeg = 1;
            if (segs.Length == 1) return current;
        }
        else if (!TryGet(ctx.Facts, segs[0], out current))
        {
            // Inside #each, bare names resolve against the item first.
            if (ctx.Scopes.Count > 0 && TryGet(ctx.Scopes.Peek().Item, segs[0], out current))
                startSeg = 1;
            else return Missing.Instance;
        }
        else startSeg = 1;
        for (int s = startSeg; s < segs.Length; s++)
            if (!TryGet(current, segs[s], out current)) return Missing.Instance;
        return current;
    }

    private static bool TryGet(object? container, string key, out object? value)
    {
        value = null;
        switch (container)
        {
            case IReadOnlyDictionary<string, object?> d: return d.TryGetValue(key, out value);
            case IDictionary<string, object?> d: return d.TryGetValue(key, out value);
            case JsonElement { ValueKind: JsonValueKind.Object } j:
                if (!j.TryGetProperty(key, out var p)) return false;
                value = p; return true;
            default: return false;
        }
    }

    private static List<object?>? AsList(object? value) => value switch
    {
        Missing => null,
        System.Collections.IEnumerable e when value is not string =>
            e.Cast<object?>().ToList(),
        JsonElement { ValueKind: JsonValueKind.Array } j =>
            j.EnumerateArray().Cast<object?>().ToList(),
        _ => null,
    };

    private static string ConditionPath(string cond)
    {
        cond = cond.TrimStart('!');
        int sp = cond.IndexOfAny([' ', '=', '!', '>', '<']);
        return (sp < 0 ? cond : cond[..sp]).Trim();
    }

    private static bool EvalCondition(string cond, Ctx ctx)
    {
        bool negate = cond.StartsWith('!');
        if (negate) cond = cond[1..].Trim();
        foreach (string op in new[] { "==", "!=", ">=", "<=", ">", "<" })
        {
            int at = cond.IndexOf(op, StringComparison.Ordinal);
            if (at < 0) continue;
            string path = cond[..at].Trim();
            string rhs = Unquote(cond[(at + op.Length)..].Trim());
            object? v = Resolve(path, ctx, required: false);
            if (v is Missing) return false;
            int cmp = Compare(v, rhs, ctx);
            bool r = op switch
            {
                "==" => cmp == 0, "!=" => cmp != 0, ">" => cmp > 0,
                "<" => cmp < 0, ">=" => cmp >= 0, _ => cmp <= 0,
            };
            return negate ? !r : r;
        }
        object? value = Resolve(cond.Trim(), ctx, required: false);
        bool truthy = value switch
        {
            Missing or null => false,
            bool b => b,
            string s => s.Length > 0,
            JsonElement j => j.ValueKind is JsonValueKind.True ||
                (j.ValueKind == JsonValueKind.String && (j.GetString() ?? "").Length > 0) ||
                (j.ValueKind == JsonValueKind.Number && j.GetDouble() != 0),
            _ => ToDouble(value) is { } d ? d != 0 : true,
        };
        return negate ? !truthy : truthy;
    }

    private static int Compare(object? v, string rhs, Ctx ctx)
    {
        if (ToDouble(v) is { } d && double.TryParse(rhs, NumberStyles.Any, CultureInfo.InvariantCulture, out double rd))
            return d.CompareTo(rd);
        return string.Compare(Stringify(v, ctx), rhs, StringComparison.Ordinal);
    }

    private static double? ToDouble(object? v) => v switch
    {
        null or Missing => null,
        byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal =>
            Convert.ToDouble(v, CultureInfo.InvariantCulture),
        JsonElement { ValueKind: JsonValueKind.Number } j => j.GetDouble(),
        string s when double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out double d) => d,
        _ => null,
    };

    private static string ApplyFormatter(string name, string? arg, object? value, Ctx ctx, string path)
    {
        CultureInfo culture = arg is not null && name != "date" && arg.Contains('-')
            ? CultureInfo.GetCultureInfo(arg) : ctx.Culture;
        switch (name)
        {
            case "money":
                return ToDouble(value) is { } m
                    ? m.ToString("N0", culture) + (culture.Name.StartsWith("vi") ? " ₫" : "")
                    : Fail(name, path);
            case "number":
                return ToDouble(value) is { } n ? n.ToString(arg ?? "N2", culture) : Fail(name, path);
            case "percent":
                return ToDouble(value) is { } pc ? pc.ToString("P1", culture) : Fail(name, path);
            case "date":
                DateTimeOffset? dt = value switch
                {
                    DateTimeOffset dto => dto,
                    DateTime d => new DateTimeOffset(d),
                    string s when DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var parsed) => parsed,
                    _ => null,
                };
                return dt is { } d2 ? d2.ToString(arg ?? "dd/MM/yyyy", ctx.Culture) : Fail(name, path);
            case "upper": return Stringify(value, ctx).ToUpper(ctx.Culture);
            case "lower": return Stringify(value, ctx).ToLower(ctx.Culture);
            default: throw new PdfTemplateBindingException($"Unknown formatter '{name}' for '{path}'.");
        }
        string Fail(string f, string p) =>
            throw new PdfTemplateBindingException($"Formatter '{f}' cannot format fact '{p}'.");
    }

    private static string Stringify(object? value, Ctx ctx) => value switch
    {
        null or Missing => "",
        string s => s,
        bool b => b ? "true" : "false",
        JsonElement j => j.ValueKind == JsonValueKind.String ? j.GetString() ?? "" : j.ToString(),
        IFormattable f => f.ToString(null, ctx.Culture),
        _ => value.ToString() ?? "",
    };

    private static string Unquote(string s) =>
        s.Length >= 2 && (s[0] is '\'' or '"') && s[^1] == s[0] ? s[1..^1] : s;

    private static string Escape(string s) => s
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
        .Replace("\"", "&quot;").Replace("'", "&#39;");
}
