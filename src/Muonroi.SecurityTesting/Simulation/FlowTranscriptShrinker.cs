namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Deterministic Delta-Debugging (<c>ddmin</c>) auto-shrinker that reduces a failing multi-step API flow
/// transcript down to a minimal reproducing step sequence and formats it as a clean <c>.http</c> snippet.
/// </summary>
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0001",
    Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public sealed class FlowTranscriptShrinker
{
    private const string DefaultBaseUrl = "http://localhost:5000";

    /// <summary>
    /// Shrinks <paramref name="failingSteps"/> using deterministic Delta-Debugging (<c>ddmin</c>),
    /// repeatedly testing subsets and complements at increasing granularities (<c>n = 2, 4, ...</c>)
    /// until no further step can be removed while <paramref name="stillFailsAsync"/> remains <see langword="true"/>.
    /// </summary>
    /// <param name="failingSteps">The original failing sequence of multi-step flow records.</param>
    /// <param name="stillFailsAsync">Predicate replaying a candidate subsequence and returning <see langword="true"/> when the defect still reproduces.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The minimal 1-minimal reproducing subsequence of <see cref="SecurityFlowStepRecord"/> entries.</returns>
    public async Task<IReadOnlyList<SecurityFlowStepRecord>> ShrinkAsync(
        IReadOnlyList<SecurityFlowStepRecord> failingSteps,
        Func<IReadOnlyList<SecurityFlowStepRecord>, CancellationToken, Task<bool>> stillFailsAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(failingSteps);
        ArgumentNullException.ThrowIfNull(stillFailsAsync);

        if (failingSteps.Count <= 1)
        {
            return failingSteps.ToList();
        }

        List<IndexedStep> current = new(failingSteps.Count);
        for (int i = 0; i < failingSteps.Count; i++)
        {
            current.Add(new IndexedStep(i, failingSteps[i]));
        }

        Dictionary<string, bool> memo = new(StringComparer.Ordinal);
        int granularity = 2;

        while (current.Count >= 2)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int chunkCount = Math.Min(granularity, current.Count);
            List<(int Start, int Length)> ranges = PartitionRanges(current.Count, chunkCount);
            bool reduced = false;

            // Phase 1: Test each subset chunk directly.
            foreach ((int start, int length) in ranges)
            {
                cancellationToken.ThrowIfCancellationRequested();

                List<IndexedStep> subset = current.GetRange(start, length);
                if (await EvaluateCandidateAsync(subset, memo, stillFailsAsync, cancellationToken).ConfigureAwait(false))
                {
                    current = subset;
                    granularity = 2;
                    reduced = true;
                    break;
                }
            }

            if (reduced)
            {
                continue;
            }

            // Phase 2: Test each complement (removing one chunk at a time).
            // When chunkCount == 2, complements equal the opposite subsets already evaluated in Phase 1.
            if (chunkCount > 2)
            {
                foreach ((int start, int length) in ranges)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    List<IndexedStep> complement = BuildComplement(current, start, length);
                    if (complement.Count == 0)
                    {
                        continue;
                    }

                    if (await EvaluateCandidateAsync(complement, memo, stillFailsAsync, cancellationToken).ConfigureAwait(false))
                    {
                        current = complement;
                        granularity = Math.Max(chunkCount - 1, 2);
                        reduced = true;
                        break;
                    }
                }
            }

            if (reduced)
            {
                continue;
            }

            if (chunkCount >= current.Count)
            {
                break;
            }

            granularity = Math.Min(current.Count, chunkCount * 2);
        }

        return current.Select(static item => item.Record).ToList();
    }

    /// <summary>
    /// Formats a <see cref="SecurityFlowTranscript"/> (preferring <see cref="SecurityFlowTranscript.MinimalShrunkSteps"/>
    /// when populated) into a clean VS Code REST Client / JetBrains <c>.http</c> multi-step reproducer snippet.
    /// </summary>
    /// <param name="transcript">The captured failing flow transcript.</param>
    /// <param name="baseUrl">Target base URL prepended to relative step URIs. Defaults to <c>http://localhost:5000</c>.</param>
    /// <returns>A formatted <c>.http</c> document representing the minimal reproducing chain.</returns>
    public string FormatTranscriptAsHttp(
        SecurityFlowTranscript transcript,
        string baseUrl = DefaultBaseUrl)
    {
        ArgumentNullException.ThrowIfNull(transcript);

        string normalizedBaseUrl = NormalizeBaseUrl(baseUrl);
        IReadOnlyList<SecurityFlowStepRecord> steps = transcript.MinimalShrunkSteps.Count > 0
            ? transcript.MinimalShrunkSteps
            : transcript.OriginalSteps;

        StringBuilder sb = new(1024);
        sb.AppendLine("# Muonroi.SecurityTesting — Delta-Debugged Multi-Step Flow Reproducer");
        sb.Append("# RuleId: ").AppendLine(SanitizeSingleLine(transcript.RuleId));
        sb.Append("# Chain: ").AppendLine(SanitizeSingleLine(transcript.ChainName));
        sb.Append("# Seed: ").AppendLine(transcript.Seed.ToString(CultureInfo.InvariantCulture));
        sb.Append("# Steps: ")
            .Append(steps.Count.ToString(CultureInfo.InvariantCulture))
            .Append(" (shrunk from ")
            .Append(transcript.OriginalSteps.Count.ToString(CultureInfo.InvariantCulture))
            .AppendLine(")");
        sb.AppendLine();

        for (int i = 0; i < steps.Count; i++)
        {
            SecurityFlowStepRecord step = steps[i];
            string label = string.IsNullOrWhiteSpace(step.ChainLabel)
                ? step.Method
                : SanitizeSingleLine(step.ChainLabel);
            string resolvedUrl = ResolveAbsoluteUrl(normalizedBaseUrl, step.RequestUri);

            sb.Append("### Step ")
                .Append((i + 1).ToString(CultureInfo.InvariantCulture))
                .Append(": ")
                .Append(label)
                .Append(" [Persona=")
                .Append(step.Persona.ToString())
                .Append("] (Observed HTTP ")
                .Append(step.StatusCode.ToString(CultureInfo.InvariantCulture))
                .AppendLine(")");

            sb.Append(step.Method.ToUpperInvariant()).Append(' ').AppendLine(resolvedUrl);
            sb.AppendLine("Accept: application/json");

            if (!string.IsNullOrEmpty(step.RequestBody))
            {
                sb.AppendLine("Content-Type: application/json");
                sb.AppendLine();
                sb.AppendLine(step.RequestBody);
            }

            if (!string.IsNullOrWhiteSpace(step.ResponseExcerpt))
            {
                sb.Append("# ResponseExcerpt: ").AppendLine(SanitizeSingleLine(step.ResponseExcerpt));
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static async Task<bool> EvaluateCandidateAsync(
        List<IndexedStep> candidate,
        Dictionary<string, bool> memo,
        Func<IReadOnlyList<SecurityFlowStepRecord>, CancellationToken, Task<bool>> stillFailsAsync,
        CancellationToken cancellationToken)
    {
        string key = BuildCandidateKey(candidate);
        if (memo.TryGetValue(key, out bool cached))
        {
            return cached;
        }

        IReadOnlyList<SecurityFlowStepRecord> records = candidate.Select(static item => item.Record).ToList();
        bool result = await stillFailsAsync(records, cancellationToken).ConfigureAwait(false);
        memo[key] = result;
        return result;
    }

    private static string BuildCandidateKey(List<IndexedStep> candidate)
    {
        StringBuilder sb = new(candidate.Count * 4);
        for (int i = 0; i < candidate.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(candidate[i].OriginalPosition.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private static List<(int Start, int Length)> PartitionRanges(int totalCount, int chunkCount)
    {
        List<(int Start, int Length)> ranges = new(chunkCount);
        int baseSize = totalCount / chunkCount;
        int remainder = totalCount % chunkCount;
        int cursor = 0;

        for (int i = 0; i < chunkCount; i++)
        {
            int size = baseSize + (i < remainder ? 1 : 0);
            if (size > 0)
            {
                ranges.Add((cursor, size));
                cursor += size;
            }
        }

        return ranges;
    }

    private static List<IndexedStep> BuildComplement(List<IndexedStep> source, int excludedStart, int excludedLength)
    {
        List<IndexedStep> complement = new(source.Count - excludedLength);
        for (int i = 0; i < excludedStart; i++)
        {
            complement.Add(source[i]);
        }

        for (int i = excludedStart + excludedLength; i < source.Count; i++)
        {
            complement.Add(source[i]);
        }

        return complement;
    }

    private static string NormalizeBaseUrl(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return DefaultBaseUrl;
        }

        return baseUrl.Trim().TrimEnd('/');
    }

    private static string ResolveAbsoluteUrl(string normalizedBaseUrl, string requestUri)
    {
        if (string.IsNullOrWhiteSpace(requestUri))
        {
            return normalizedBaseUrl + "/";
        }

        string trimmed = requestUri.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return trimmed.StartsWith('/')
            ? normalizedBaseUrl + trimmed
            : normalizedBaseUrl + "/" + trimmed;
    }

    private static string SanitizeSingleLine(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private sealed record IndexedStep(int OriginalPosition, SecurityFlowStepRecord Record);
}
