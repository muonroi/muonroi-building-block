using System.Text.Json;

namespace Muonroi.RuleEngine.Testing.Golden;

/// <summary>
/// One golden case: named inputs plus the outputs the engine produced when
/// the baseline was captured. Re-running the case and comparing against
/// <see cref="ExpectedOutputs"/> detects behaviour/amount regressions.
/// </summary>
public sealed class GoldenCase
{
    /// <summary>Unique, stable case name (shown in regression reports).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Input facts for the case, keyed by fact/column name.</summary>
    public Dictionary<string, object?> Inputs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Expected outputs captured from the baseline run.</summary>
    public Dictionary<string, object?> ExpectedOutputs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// A named, versioned set of <see cref="GoldenCase"/>s persisted as JSON.
/// Capture a baseline once (see <see cref="GoldenSetRunner.CaptureAsync"/>),
/// commit the JSON next to the rules, and replay it in CI: any case whose
/// result or amount changed is reported by name with the numeric delta.
/// </summary>
public sealed class GoldenSet
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Set name, e.g. the rule set / decision table it covers.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Baseline version. Bump when the baseline is intentionally re-captured
    /// so reviewers can tell a deliberate change from a regression.
    /// </summary>
    public string Version { get; set; } = "1";

    /// <summary>The golden cases in this set.</summary>
    public List<GoldenCase> Cases { get; set; } = [];

    /// <summary>Serializes the set to indented JSON.</summary>
    /// <returns>The JSON representation.</returns>
    public string ToJson()
    {
        Validate();
        return JsonSerializer.Serialize(this, JsonOptions);
    }

    /// <summary>
    /// Parses a golden set from JSON, normalizing JSON values to CLR types
    /// (numbers to <see cref="long"/>/<see cref="decimal"/>, strings, booleans,
    /// nested objects/arrays to dictionaries/lists) so executors receive
    /// plain facts instead of <see cref="JsonElement"/>s.
    /// </summary>
    /// <param name="json">JSON produced by <see cref="ToJson"/> or written by hand.</param>
    /// <returns>The parsed set.</returns>
    public static GoldenSet FromJson(string json)
    {
        MGuard.NotEmpty(json, nameof(json));
        GoldenSet set = MGuard.NotNull(JsonSerializer.Deserialize<GoldenSet>(json, JsonOptions));
        foreach (GoldenCase goldenCase in set.Cases)
        {
            goldenCase.Inputs = NormalizeMap(goldenCase.Inputs);
            goldenCase.ExpectedOutputs = NormalizeMap(goldenCase.ExpectedOutputs);
        }

        set.Validate();
        return set;
    }

    /// <summary>Saves the set as JSON to <paramref name="path"/> (creating directories).</summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    public async Task SaveAsync(string path, CancellationToken cancellationToken = default)
    {
        MGuard.NotEmpty(path, nameof(path));
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(path, ToJson(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Loads a golden set previously saved with <see cref="SaveAsync"/>.</summary>
    /// <param name="path">Source file path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The loaded set.</returns>
    public static async Task<GoldenSet> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        MGuard.NotEmpty(path, nameof(path));
        string json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        return FromJson(json);
    }

    /// <summary>
    /// Validates structural invariants: named set, named cases, no duplicate
    /// case names (reports key on names, so duplicates would be ambiguous).
    /// </summary>
    public void Validate()
    {
        MGuard.NotEmpty(Name, nameof(Name));
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (GoldenCase goldenCase in Cases)
        {
            MGuard.NotEmpty(goldenCase.Name, nameof(GoldenCase.Name));
            MGuard.State(
                seen.Add(goldenCase.Name),
                $"Duplicate golden case name '{goldenCase.Name}' in set '{Name}'.");
        }
    }

    private static Dictionary<string, object?> NormalizeMap(Dictionary<string, object?> map)
    {
        Dictionary<string, object?> normalized = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, object? value) in map)
        {
            normalized[key] = NormalizeValue(value);
        }

        return normalized;
    }

    internal static object? NormalizeValue(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.False } => false,
        JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
        JsonElement { ValueKind: JsonValueKind.Number } je =>
            je.TryGetInt64(out long l) ? l
            : je.TryGetDecimal(out decimal d) ? d
            : je.GetDouble(),
        JsonElement { ValueKind: JsonValueKind.Array } je =>
            je.EnumerateArray().Select(e => NormalizeValue(e)).ToList(),
        JsonElement { ValueKind: JsonValueKind.Object } je =>
            je.EnumerateObject().ToDictionary(
                p => p.Name, p => NormalizeValue(p.Value), StringComparer.OrdinalIgnoreCase),
        _ => value
    };
}
