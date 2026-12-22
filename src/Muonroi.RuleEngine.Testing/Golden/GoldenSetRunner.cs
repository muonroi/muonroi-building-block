using System.Globalization;
using System.Text;
using Muonroi.RuleEngine.Abstractions.Execution;

namespace Muonroi.RuleEngine.Testing.Golden;

/// <summary>Outcome of replaying one golden case.</summary>
public enum GoldenCaseStatus
{
    /// <summary>Actual outputs match the baseline.</summary>
    Passed,

    /// <summary>Actual outputs differ from the baseline.</summary>
    Changed,

    /// <summary>The executor threw for this case.</summary>
    Error
}

/// <summary>One differing output key within a golden case.</summary>
/// <param name="Key">Output key that changed.</param>
/// <param name="Expected">Baseline value (<c>null</c> when the key is new).</param>
/// <param name="Actual">Current value (<c>null</c> when the key disappeared).</param>
/// <param name="NumericDelta">
/// <c>Actual - Expected</c> when both values are numeric — the amount a
/// price/discount moved by — otherwise <c>null</c>.
/// </param>
public sealed record GoldenDiff(string Key, object? Expected, object? Actual, decimal? NumericDelta);

/// <summary>Replay result for one golden case.</summary>
/// <param name="Name">Case name.</param>
/// <param name="Status">Pass / changed / error.</param>
/// <param name="Diffs">Differing output keys; empty when passed.</param>
/// <param name="Error">Executor error message when <paramref name="Status"/> is Error.</param>
public sealed record GoldenCaseResult(
    string Name,
    GoldenCaseStatus Status,
    IReadOnlyList<GoldenDiff> Diffs,
    string? Error = null);

/// <summary>Replay report for a whole golden set.</summary>
/// <param name="SetName">Golden set name.</param>
/// <param name="SetVersion">Baseline version that was replayed.</param>
/// <param name="Results">Per-case results, in set order.</param>
public sealed record GoldenRunReport(
    string SetName,
    string SetVersion,
    IReadOnlyList<GoldenCaseResult> Results)
{
    /// <summary>True when every case passed.</summary>
    public bool Passed => Results.All(x => x.Status == GoldenCaseStatus.Passed);

    /// <summary>Cases whose outputs changed.</summary>
    public IReadOnlyList<GoldenCaseResult> Changed =>
        [.. Results.Where(x => x.Status == GoldenCaseStatus.Changed)];

    /// <summary>Cases whose executor threw.</summary>
    public IReadOnlyList<GoldenCaseResult> Errors =>
        [.. Results.Where(x => x.Status == GoldenCaseStatus.Error)];

    /// <summary>
    /// Human-readable summary naming every changed/errored case and, for
    /// numeric outputs, the amount delta. Suitable for CI logs and test
    /// failure messages.
    /// </summary>
    /// <returns>The formatted report.</returns>
    public string Format()
    {
        StringBuilder sb = new();
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"Golden set '{SetName}' v{SetVersion}: {Results.Count(x => x.Status == GoldenCaseStatus.Passed)}/{Results.Count} passed.");
        foreach (GoldenCaseResult result in Results.Where(x => x.Status != GoldenCaseStatus.Passed))
        {
            if (result.Status == GoldenCaseStatus.Error)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  ERROR   {result.Name}: {result.Error}");
                continue;
            }

            foreach (GoldenDiff diff in result.Diffs)
            {
                string delta = diff.NumericDelta is { } d
                    ? $" (delta {(d >= 0 ? "+" : string.Empty)}{d.ToString(CultureInfo.InvariantCulture)})"
                    : string.Empty;
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"  CHANGED {result.Name}.{diff.Key}: expected {Render(diff.Expected)}, actual {Render(diff.Actual)}{delta}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Throws <see cref="GoldenRegressionException"/> with the formatted
    /// report when any case changed or errored. Call this in tests/CI to
    /// gate on the golden set.
    /// </summary>
    public void EnsurePassed()
    {
        if (!Passed)
        {
            throw new GoldenRegressionException(Format());
        }
    }

    private static string Render(object? value) => value switch
    {
        null => "<null>",
        string s => $"\"{s}\"",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "<null>"
    };
}

/// <summary>Thrown by <see cref="GoldenRunReport.EnsurePassed"/> on regression.</summary>
/// <param name="message">Formatted golden report.</param>
public sealed class GoldenRegressionException(string message)
    : MException("RuleEngine:GoldenRegression", message, MExceptionCategory.Domain, 500);

/// <summary>Comparison options for <see cref="GoldenSetRunner"/>.</summary>
public sealed class GoldenRunOptions
{
    /// <summary>
    /// Absolute tolerance for numeric outputs. Default <c>0</c> (exact):
    /// amounts must match to the last decimal unless a tolerance is
    /// deliberately configured.
    /// </summary>
    public decimal NumericTolerance { get; init; }

    /// <summary>
    /// When <c>true</c>, output keys present in the actual result but absent
    /// from the baseline are ignored instead of reported as changes.
    /// Missing baseline keys are always reported.
    /// </summary>
    public bool IgnoreExtraOutputs { get; init; }
}

/// <summary>
/// Captures and replays <see cref="GoldenSet"/> baselines against any
/// executor delegate — a decision table, the orchestrator, or a plain
/// function — so regression coverage does not depend on one engine surface.
/// </summary>
public static class GoldenSetRunner
{
    /// <summary>
    /// Replays every case through <paramref name="execute"/> and diffs the
    /// actual outputs against the baseline. Executor exceptions are captured
    /// per case (status <see cref="GoldenCaseStatus.Error"/>) so one broken
    /// case does not hide the rest of the report.
    /// </summary>
    /// <param name="set">Baseline set to replay.</param>
    /// <param name="execute">Runs one case and returns its outputs.</param>
    /// <param name="options">Comparison options; defaults are exact.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The run report; call <see cref="GoldenRunReport.EnsurePassed"/> to gate on it.</returns>
    public static async Task<GoldenRunReport> RunAsync(
        GoldenSet set,
        Func<GoldenCase, CancellationToken, Task<IReadOnlyDictionary<string, object?>>> execute,
        GoldenRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(set);
        MGuard.NotNull(execute);
        set.Validate();
        options ??= new GoldenRunOptions();

        List<GoldenCaseResult> results = [];
        foreach (GoldenCase goldenCase in set.Cases)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                IReadOnlyDictionary<string, object?> actual =
                    await execute(goldenCase, cancellationToken).ConfigureAwait(false);
                List<GoldenDiff> diffs = Diff(goldenCase.ExpectedOutputs, actual, options);
                results.Add(new GoldenCaseResult(
                    goldenCase.Name,
                    diffs.Count == 0 ? GoldenCaseStatus.Passed : GoldenCaseStatus.Changed,
                    diffs));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                results.Add(new GoldenCaseResult(
                    goldenCase.Name, GoldenCaseStatus.Error, [], ex.Message));
            }
        }

        return new GoldenRunReport(set.Name, set.Version, results);
    }

    /// <summary>
    /// Captures a new baseline: runs each supplied case (name + inputs) and
    /// stores its actual outputs as <see cref="GoldenCase.ExpectedOutputs"/>.
    /// Use to create the first baseline or to deliberately re-baseline after
    /// an intended behaviour change (bump <paramref name="version"/>).
    /// </summary>
    /// <param name="setName">Name for the captured set.</param>
    /// <param name="cases">Cases with names and inputs; expected outputs are overwritten.</param>
    /// <param name="execute">Runs one case and returns its outputs.</param>
    /// <param name="version">Baseline version stamp.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The captured set, ready to <see cref="GoldenSet.SaveAsync"/>.</returns>
    public static async Task<GoldenSet> CaptureAsync(
        string setName,
        IEnumerable<GoldenCase> cases,
        Func<GoldenCase, CancellationToken, Task<IReadOnlyDictionary<string, object?>>> execute,
        string version = "1",
        CancellationToken cancellationToken = default)
    {
        MGuard.NotEmpty(setName, nameof(setName));
        MGuard.NotNull(cases);
        MGuard.NotNull(execute);

        GoldenSet set = new() { Name = setName, Version = version };
        foreach (GoldenCase source in cases)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyDictionary<string, object?> actual =
                await execute(source, cancellationToken).ConfigureAwait(false);
            set.Cases.Add(new GoldenCase
            {
                Name = source.Name,
                Inputs = new Dictionary<string, object?>(source.Inputs, StringComparer.OrdinalIgnoreCase),
                ExpectedOutputs = actual.ToDictionary(
                    x => x.Key, x => GoldenSet.NormalizeValue(x.Value), StringComparer.OrdinalIgnoreCase)
            });
        }

        set.Validate();
        return set;
    }

    private static List<GoldenDiff> Diff(
        IReadOnlyDictionary<string, object?> expected,
        IReadOnlyDictionary<string, object?> actual,
        GoldenRunOptions options)
    {
        Dictionary<string, object?> actualByKey = new(actual, StringComparer.OrdinalIgnoreCase);
        HashSet<string> expectedKeys = new(expected.Keys, StringComparer.OrdinalIgnoreCase);
        List<GoldenDiff> diffs = [];

        foreach ((string key, object? expectedValue) in expected)
        {
            object? expectedNorm = GoldenSet.NormalizeValue(expectedValue);
            if (!actualByKey.TryGetValue(key, out object? actualValue))
            {
                diffs.Add(new GoldenDiff(key, expectedNorm, null, null));
                continue;
            }

            object? actualNorm = GoldenSet.NormalizeValue(actualValue);
            bool expectedNumeric = RuleNumericValue.TryToDecimal(expectedNorm, out decimal expectedAmount);
            bool actualNumeric = RuleNumericValue.TryToDecimal(actualNorm, out decimal actualAmount);
            if (expectedNumeric && actualNumeric)
            {
                decimal delta = actualAmount - expectedAmount;
                if (Math.Abs(delta) > options.NumericTolerance)
                {
                    diffs.Add(new GoldenDiff(key, expectedNorm, actualNorm, delta));
                }
            }
            else if (!RuleNumericValue.ValuesEqual(expectedNorm, actualNorm))
            {
                diffs.Add(new GoldenDiff(key, expectedNorm, actualNorm, null));
            }
        }

        if (!options.IgnoreExtraOutputs)
        {
            foreach ((string key, object? actualValue) in actualByKey)
            {
                if (!expectedKeys.Contains(key))
                {
                    diffs.Add(new GoldenDiff(key, null, GoldenSet.NormalizeValue(actualValue), null));
                }
            }
        }

        return diffs;
    }
}
