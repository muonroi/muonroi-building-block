using System.Collections.Concurrent;

namespace Muonroi.Logging.Masking;

/// <summary>
/// Turns message args and scope values into masked, immutable values on the calling thread, so a queued
/// record neither leaks secrets nor changes when the caller mutates an object after logging.
/// </summary>
internal static class MLogDetach
{
    private const int TemplateCacheLimit = 4096;

    private static readonly ConcurrentDictionary<string, string[]> TemplateCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Masks and detaches <paramref name="args"/>. The placeholder at the same index (<c>{Name}</c>,
    /// <c>{@Name}</c>, <c>{$Name}</c>) is the key used for key-based masking.
    /// </summary>
    public static object?[] Args(string template, object?[] args, MLogMasker masker, MLogPayloadSerializer serializer)
    {
        if (args.Length == 0)
        {
            return args;
        }

        string[] names = PlaceholderNames(template);
        var result = new object?[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            result[i] = Detach(i < names.Length ? names[i] : null, args[i], masker, serializer);
        }

        return result;
    }

    /// <summary>Masks and detaches every value of <paramref name="scope"/> into a new dictionary.</summary>
    public static IReadOnlyDictionary<string, object?> Scope(IReadOnlyDictionary<string, object?> scope, MLogMasker masker, MLogPayloadSerializer serializer)
    {
        var result = new Dictionary<string, object?>(scope.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> pair in scope)
        {
            result[pair.Key] = Detach(pair.Key, pair.Value, masker, serializer);
        }

        return result;
    }

    private static object? Detach(string? key, object? value, MLogMasker masker, MLogPayloadSerializer serializer)
    {
        if (value == null || value is MLogJson)
        {
            return value;
        }

        if (key != null && masker.IsSensitiveKey(key, out _))
        {
            return masker.MaskValue(key, value);
        }

        if (value is string text)
        {
            return masker.MaskText(text);
        }

        return IsScalar(value) ? value : serializer.Serialize(value);
    }

    private static bool IsScalar(object value) =>
        value.GetType().IsPrimitive
        || value is decimal or DateTime or DateTimeOffset or TimeSpan or Guid or Enum;

    private static string[] PlaceholderNames(string template)
    {
        if (TemplateCache.TryGetValue(template, out string[]? cached))
        {
            return cached;
        }

        string[] names = Parse(template);
        if (TemplateCache.Count < TemplateCacheLimit)
        {
            TemplateCache.TryAdd(template, names);
        }

        return names;
    }

    /// <summary>Extracts placeholder names in order: skips <c>{{</c>, strips <c>@</c>/<c>$</c>, ends at <c>}</c>, <c>:</c> or <c>,</c>.</summary>
    private static string[] Parse(string template)
    {
        var names = new List<string>();
        int i = 0;
        while (i < template.Length)
        {
            char c = template[i];
            if (c == '{' && i + 1 < template.Length && template[i + 1] == '{')
            {
                i += 2;
                continue;
            }

            if (c != '{')
            {
                i++;
                continue;
            }

            int close = template.IndexOf('}', i + 1);
            if (close < 0)
            {
                break;
            }

            ReadOnlySpan<char> hole = template.AsSpan(i + 1, close - i - 1);
            int end = hole.IndexOfAny(':', ',');
            ReadOnlySpan<char> name = (end < 0 ? hole : hole[..end]).TrimStart("@$");
            names.Add(name.ToString());
            i = close + 1;
        }

        return [.. names];
    }
}
