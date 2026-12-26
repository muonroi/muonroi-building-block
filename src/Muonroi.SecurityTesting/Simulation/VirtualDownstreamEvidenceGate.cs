using System.Text;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Outcome produced by <see cref="VirtualDownstreamEvidenceGate"/> when evaluating whether an oracle
/// verdict may rely on HTTP response status/body after a request hit a virtualized downstream stub.
/// </summary>
public enum VirtualDownstreamEvidenceOutcome
{
    /// <summary>
    /// No virtualized HTTP or gRPC downstream stub was hit during the request(s).
    /// Standard oracle evaluation applies.
    /// </summary>
    NotApplicable = 0,

    /// <summary>
    /// A virtualized downstream stub was hit, but concrete target-data database evidence
    /// directly proves a security failure.
    /// </summary>
    AllowFailFromDbProof = 1,

    /// <summary>
    /// A virtualized downstream stub was hit, but substantive owner-tenant domain database writes
    /// on the target resource table directly prove the safe owner path.
    /// </summary>
    AllowPassFromDbProof = 2,

    /// <summary>
    /// A virtualized downstream stub was hit and no concrete target-data database or real-peer evidence
    /// proves either <c>Fail</c> or <c>Pass</c>. The oracle MUST emit <c>NotEvaluated</c> with
    /// <see cref="VirtualDownstreamEvidenceGate.NotEvaluatedReason"/>.
    /// </summary>
    RequireNotEvaluated = 3,

    /// <summary>
    /// A virtualized downstream stub was hit (for example a trailing notification/email stub),
    /// but a correlated real non-virtual, non-plumbing peer service call (<c>IsVirtualized=False</c>)
    /// succeeded with the exact victim entity ID and executed database reads or writes (Wave 38 G1).
    /// </summary>
    AllowFailFromRealPeerProof = 4
}

/// <summary>
/// Decision returned by <see cref="VirtualDownstreamEvidenceGate.Evaluate(bool, bool, bool, bool, bool)"/>.
/// </summary>
/// <param name="Outcome">The gating outcome.</param>
/// <param name="Reason">Canonical reason code when <see cref="MustDegradeToNotEvaluated"/> is <see langword="true"/>.</param>
/// <param name="Evidence">Structured evidence key-value pairs describing the virtualized downstream gate decision.</param>
public sealed record VirtualDownstreamEvidenceDecision(
    VirtualDownstreamEvidenceOutcome Outcome,
    string Reason,
    string Evidence)
{
    /// <summary>
    /// Gets a value indicating whether the caller MUST emit <c>NotEvaluated</c> with
    /// <see cref="VirtualDownstreamEvidenceGate.NotEvaluatedReason"/> and suppress any
    /// <c>Pass</c> or <c>Fail</c> verdict derived solely from HTTP status or response body.
    /// </summary>
    public bool MustDegradeToNotEvaluated => Outcome == VirtualDownstreamEvidenceOutcome.RequireNotEvaluated;
}

/// <summary>
/// Unified V1 + G1 + G2 oracle law governing virtualized HTTP and gRPC downstream stubs across all security oracles
/// (<c>MSEC101</c>, <c>MSEC103</c>, <c>MSEC204</c>, and combinatorial flow chains <c>C1</c>–<c>C9</c>/<c>TierA</c>).
/// <para>
/// Law: Once a request hits a virtualized downstream stub (HTTP or gRPC), its HTTP status code and response
/// body MUST NEVER be used as <c>Pass</c> or <c>Fail</c> proof — even when SQL queries (such as permission
/// lookups or auxiliary side-effect writes to unrelated tables) executed during the same request.
/// <c>Fail</c> is permitted ONLY with:
/// (1) concrete DB evidence on the target resource table (and victim ID for BOLA), OR
/// (2) a correlated real non-virtual, non-plumbing peer service call (<c>IsVirtualized=False</c>) that succeeded,
///     carried the victim entity ID, and read or wrote the peer database (G1).
/// <c>Pass</c> is permitted ONLY with substantive owner-tenant domain SQL writes on the target resource table.
/// Otherwise the oracle MUST record <c>NotEvaluated</c> (<see cref="NotEvaluatedReason"/>).
/// </para>
/// </summary>
public static class VirtualDownstreamEvidenceGate
{
    /// <summary>
    /// Canonical <c>NotEvaluated</c> reason emitted whenever a verdict would otherwise rely on a
    /// response sourced from a virtualized HTTP or gRPC downstream stub without concrete target DB
    /// or real-peer evidence.
    /// </summary>
    public const string NotEvaluatedReason = "ResponseSourcedFromVirtualDownstreamStub";

    private static readonly HashSet<string> NonResourceRouteSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "api",
        "internal",
        "external",
        "public",
        "private",
        "admin",
        "app",
        "web",
        "mobile",
        "service",
        "services",
        "v1",
        "v2",
        "v3",
        "v4"
    };

    /// <summary>
    /// Evaluates the unified virtualized-downstream evidence law for separate HTTP and gRPC stub flags.
    /// </summary>
    /// <param name="hitVirtualHttp">Whether any evaluated request hit a virtualized outbound HTTP stub.</param>
    /// <param name="hitVirtualGrpc">Whether any evaluated request hit a virtualized outbound gRPC stub.</param>
    /// <param name="hasTargetDbFailProof">
    /// Whether concrete database evidence tied directly to the target resource table (and victim ID for BOLA)
    /// proves a violation.
    /// </param>
    /// <param name="hasOwnerTenantDomainWritePassProof">
    /// Whether concrete substantive domain SQL writes on the target resource table scoped to the owner's tenant
    /// directly prove the safe owner-tenant path without relying on virtualized HTTP status/body.
    /// </param>
    /// <param name="hasRealPeerTargetEvidence">
    /// Whether a correlated real non-virtual, non-plumbing peer service call (<c>IsVirtualized=False</c>)
    /// succeeded, carried the exact victim entity ID, and executed DB reads or writes (Wave 38 G1).
    /// </param>
    /// <returns>The gating decision.</returns>
    public static VirtualDownstreamEvidenceDecision Evaluate(
        bool hitVirtualHttp,
        bool hitVirtualGrpc,
        bool hasTargetDbFailProof,
        bool hasOwnerTenantDomainWritePassProof = false,
        bool hasRealPeerTargetEvidence = false)
    {
        if (!hitVirtualHttp && !hitVirtualGrpc)
        {
            return new VirtualDownstreamEvidenceDecision(
                VirtualDownstreamEvidenceOutcome.NotApplicable,
                Reason: string.Empty,
                Evidence: "VirtualHttpStub=False; VirtualGrpcStub=False");
        }

        string stubSegment = $"VirtualHttpStub={hitVirtualHttp}; VirtualGrpcStub={hitVirtualGrpc}";

        if (hasTargetDbFailProof)
        {
            return new VirtualDownstreamEvidenceDecision(
                VirtualDownstreamEvidenceOutcome.AllowFailFromDbProof,
                Reason: string.Empty,
                Evidence: $"{stubSegment}; TargetDbFailProof=True");
        }

        if (hasRealPeerTargetEvidence)
        {
            return new VirtualDownstreamEvidenceDecision(
                VirtualDownstreamEvidenceOutcome.AllowFailFromRealPeerProof,
                Reason: string.Empty,
                Evidence: $"{stubSegment}; RealPeerTargetEvidence=True");
        }

        if (hasOwnerTenantDomainWritePassProof)
        {
            return new VirtualDownstreamEvidenceDecision(
                VirtualDownstreamEvidenceOutcome.AllowPassFromDbProof,
                Reason: string.Empty,
                Evidence: $"{stubSegment}; OwnerTenantDomainWriteProof=True");
        }

        return new VirtualDownstreamEvidenceDecision(
            VirtualDownstreamEvidenceOutcome.RequireNotEvaluated,
            Reason: NotEvaluatedReason,
            Evidence: $"{stubSegment}; TargetDbFailProof=False; RealPeerTargetEvidence=False; OwnerTenantDomainWriteProof=False");
    }

    /// <summary>
    /// Evaluates the unified virtualized-downstream evidence law when HTTP and gRPC stub flags are combined.
    /// </summary>
    /// <param name="hitVirtualDownstream">Whether any evaluated request hit a virtualized HTTP or gRPC stub.</param>
    /// <param name="hasTargetDbFailProof">Whether concrete target-data database evidence proves a failure.</param>
    /// <param name="hasOwnerTenantDomainWritePassProof">Whether substantive owner-tenant target-table SQL writes prove a pass.</param>
    /// <param name="hasRealPeerTargetEvidence">Whether a correlated real non-virtual peer call succeeded with victim ID and DB activity (G1).</param>
    /// <returns>The gating decision.</returns>
    public static VirtualDownstreamEvidenceDecision Evaluate(
        bool hitVirtualDownstream,
        bool hasTargetDbFailProof,
        bool hasOwnerTenantDomainWritePassProof = false,
        bool hasRealPeerTargetEvidence = false)
    {
        if (!hitVirtualDownstream)
        {
            return new VirtualDownstreamEvidenceDecision(
                VirtualDownstreamEvidenceOutcome.NotApplicable,
                Reason: string.Empty,
                Evidence: "VirtualDownstreamStub=False");
        }

        if (hasTargetDbFailProof)
        {
            return new VirtualDownstreamEvidenceDecision(
                VirtualDownstreamEvidenceOutcome.AllowFailFromDbProof,
                Reason: string.Empty,
                Evidence: "VirtualDownstreamStub=True; TargetDbFailProof=True");
        }

        if (hasRealPeerTargetEvidence)
        {
            return new VirtualDownstreamEvidenceDecision(
                VirtualDownstreamEvidenceOutcome.AllowFailFromRealPeerProof,
                Reason: string.Empty,
                Evidence: "VirtualDownstreamStub=True; RealPeerTargetEvidence=True");
        }

        if (hasOwnerTenantDomainWritePassProof)
        {
            return new VirtualDownstreamEvidenceDecision(
                VirtualDownstreamEvidenceOutcome.AllowPassFromDbProof,
                Reason: string.Empty,
                Evidence: "VirtualDownstreamStub=True; OwnerTenantDomainWriteProof=True");
        }

        return new VirtualDownstreamEvidenceDecision(
            VirtualDownstreamEvidenceOutcome.RequireNotEvaluated,
            Reason: NotEvaluatedReason,
            Evidence: "VirtualDownstreamStub=True; TargetDbFailProof=False; RealPeerTargetEvidence=False; OwnerTenantDomainWriteProof=False");
    }

    /// <summary>
    /// Determines whether any mutated SQL table name matches the target resource of the specified endpoint route
    /// using known seeded/EF table mappings first and strict normalized singular/plural equality as fallback
    /// (never loose substring matching, so auxiliary tables like <c>RecentReports</c> never match
    /// <c>/api/v1/reports/{id}</c>) (Wave 38 G2 + Wave 39 H2).
    /// Returns <see langword="false"/> when no table name or endpoint resource token can be determined.
    /// </summary>
    /// <param name="mutatedTableNames">Extracted table names from a substantive SQL write command.</param>
    /// <param name="routeTemplate">The endpoint route template (for example <c>/api/v1/reports/{id}</c>).</param>
    /// <param name="controllerTypeName">Optional controller type name used only as a fallback when the route has no literal resource segment.</param>
    /// <param name="knownTargetTables">Optional table names resolved from seeded entity metadata or EF Core <c>IModel</c> mappings (checked before route fallback).</param>
    /// <returns><see langword="true"/> when at least one mutated table matches the endpoint's target resource; otherwise <see langword="false"/>.</returns>
    public static bool MatchesEndpointResourceTable(
        IReadOnlyCollection<string>? mutatedTableNames,
        string? routeTemplate,
        string? controllerTypeName = null,
        IReadOnlyCollection<string>? knownTargetTables = null)
    {
        if (mutatedTableNames is null || mutatedTableNames.Count == 0)
        {
            return false;
        }

        // Layer 1 (Wave 39 H2): Prefer known seeded / EF Core mapped table names when provided.
        if (knownTargetTables is { Count: > 0 })
        {
            HashSet<string> normalizedKnown = new(StringComparer.OrdinalIgnoreCase);
            foreach (string known in knownTargetTables)
            {
                string bareKnown = StripSchemaAndQuotes(known);
                if (!string.IsNullOrWhiteSpace(bareKnown) && !IsAuxiliarySideEffectTableName(bareKnown))
                {
                    normalizedKnown.Add(bareKnown);
                }
            }

            if (normalizedKnown.Count > 0)
            {
                foreach (string rawTable in mutatedTableNames)
                {
                    string bare = StripSchemaAndQuotes(rawTable);
                    if (!string.IsNullOrWhiteSpace(bare)
                        && !IsAuxiliarySideEffectTableName(bare)
                        && normalizedKnown.Contains(bare))
                    {
                        return true;
                    }
                }
            }
        }

        HashSet<string> expectedResourceTokens = ExtractNormalizedRouteResourceTokens(routeTemplate, controllerTypeName);
        if (expectedResourceTokens.Count == 0)
        {
            return false;
        }

        foreach (string rawTable in mutatedTableNames)
        {
            string bare = StripSchemaAndQuotes(rawTable);
            if (string.IsNullOrWhiteSpace(bare) || IsAuxiliarySideEffectTableName(bare))
            {
                continue;
            }

            string normalizedTable = NormalizeResourceToken(StripLegacyTablePrefix(bare));
            if (string.IsNullOrWhiteSpace(normalizedTable))
            {
                continue;
            }

            if (expectedResourceTokens.Contains(normalizedTable))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Determines whether a SQL table name represents a non-domain auxiliary side-effect table
    /// (for example <c>RecentReports</c>, <c>AuditLogs</c>, <c>ViewHistory</c>, <c>OutboxMessages</c>)
    /// that must not be treated as primary target-resource mutation proof (Wave 39 H2).
    /// </summary>
    /// <param name="rawTableName">Raw or schema-qualified table name.</param>
    /// <returns><see langword="true"/> when the table name indicates an auxiliary side-effect table.</returns>
    public static bool IsAuxiliarySideEffectTableName(string? rawTableName)
    {
        string bare = StripSchemaAndQuotes(rawTableName);
        if (string.IsNullOrWhiteSpace(bare))
        {
            return true;
        }

        string lower = bare.ToLowerInvariant();
        if (lower.StartsWith("recent", StringComparison.Ordinal)
            || lower.StartsWith("audit", StringComparison.Ordinal)
            || lower.StartsWith("outbox", StringComparison.Ordinal)
            || lower.StartsWith("inbox", StringComparison.Ordinal)
            || lower.StartsWith("telemetry", StringComparison.Ordinal)
            || lower.StartsWith("metric", StringComparison.Ordinal)
            || lower.StartsWith("analytics", StringComparison.Ordinal)
            || lower.StartsWith("tracking", StringComparison.Ordinal)
            || lower.StartsWith("cache", StringComparison.Ordinal)
            || lower.StartsWith("session", StringComparison.Ordinal)
            || lower.StartsWith("activity", StringComparison.Ordinal)
            || lower.StartsWith("log_", StringComparison.Ordinal)
            || lower.StartsWith("logs_", StringComparison.Ordinal)
            || lower.StartsWith("sys_", StringComparison.Ordinal)
            || lower.StartsWith("cap_", StringComparison.Ordinal)
            || lower.StartsWith("tcis_bus", StringComparison.Ordinal))
        {
            return true;
        }

        if (lower.EndsWith("history", StringComparison.Ordinal)
            || lower.EndsWith("histories", StringComparison.Ordinal)
            || lower.EndsWith("audit", StringComparison.Ordinal)
            || lower.EndsWith("audits", StringComparison.Ordinal)
            || lower.EndsWith("auditlog", StringComparison.Ordinal)
            || lower.EndsWith("auditlogs", StringComparison.Ordinal)
            || lower.EndsWith("log", StringComparison.Ordinal)
            || lower.EndsWith("logs", StringComparison.Ordinal)
            || lower.EndsWith("metric", StringComparison.Ordinal)
            || lower.EndsWith("metrics", StringComparison.Ordinal)
            || lower.EndsWith("telemetry", StringComparison.Ordinal)
            || lower.EndsWith("outbox", StringComparison.Ordinal)
            || lower.EndsWith("inbox", StringComparison.Ordinal)
            || lower.EndsWith("cache", StringComparison.Ordinal)
            || lower.EndsWith("caches", StringComparison.Ordinal)
            || lower.EndsWith("activity", StringComparison.Ordinal)
            || lower.EndsWith("activities", StringComparison.Ordinal)
            || lower.EndsWith("viewed", StringComparison.Ordinal)
            || lower.EndsWith("views", StringComparison.Ordinal)
            || lower.EndsWith("visits", StringComparison.Ordinal)
            || lower.EndsWith("recents", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Strips common legacy database table prefixes (<c>tbl_</c>, <c>tb_</c>, <c>t_</c>) so tables such as
    /// <c>tbl_reports</c> normalize cleanly to the underlying resource token without loosening auxiliary prefixes.
    /// </summary>
    private static string StripLegacyTablePrefix(string bareTableName)
    {
        if (bareTableName.StartsWith("tbl_", StringComparison.OrdinalIgnoreCase) && bareTableName.Length > 4)
        {
            return bareTableName[4..];
        }

        if (bareTableName.StartsWith("tb_", StringComparison.OrdinalIgnoreCase) && bareTableName.Length > 3)
        {
            return bareTableName[3..];
        }

        if (bareTableName.StartsWith("t_", StringComparison.OrdinalIgnoreCase) && bareTableName.Length > 2)
        {
            return bareTableName[2..];
        }

        return bareTableName;
    }

    private static HashSet<string> ExtractNormalizedRouteResourceTokens(string? routeTemplate, string? controllerTypeName)
    {
        HashSet<string> tokens = new(StringComparer.OrdinalIgnoreCase);
        List<string> literalNormalizedSegments = [];

        if (!string.IsNullOrWhiteSpace(routeTemplate))
        {
            string cleaned = routeTemplate.Split('?', '#')[0];
            string[] segments = cleaned.Split('/', StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawSegment in segments)
            {
                string segment = rawSegment.Trim();
                if (string.IsNullOrWhiteSpace(segment)
                    || segment.Contains('{', StringComparison.Ordinal)
                    || segment.Contains('}', StringComparison.Ordinal))
                {
                    continue;
                }

                if (NonResourceRouteSegments.Contains(segment))
                {
                    continue;
                }

                // Skip version tokens like v1, v2, v1.0
                if (segment.Length >= 2
                    && (segment[0] == 'v' || segment[0] == 'V')
                    && char.IsDigit(segment[1]))
                {
                    continue;
                }

                string norm = NormalizeResourceToken(segment);
                if (norm.Length >= 2)
                {
                    tokens.Add(norm);
                    literalNormalizedSegments.Add(norm);
                }
            }

            // Include adjacent compound resource names (e.g. /orders/{id}/items -> "orderitem").
            for (int i = 0; i + 1 < literalNormalizedSegments.Count; i++)
            {
                tokens.Add(literalNormalizedSegments[i] + literalNormalizedSegments[i + 1]);
            }
        }

        if (tokens.Count == 0 && !string.IsNullOrWhiteSpace(controllerTypeName))
        {
            int dot = controllerTypeName.LastIndexOf('.');
            string leaf = dot >= 0 && dot + 1 < controllerTypeName.Length
                ? controllerTypeName[(dot + 1)..]
                : controllerTypeName;
            if (leaf.EndsWith("Controller", StringComparison.OrdinalIgnoreCase) && leaf.Length > "Controller".Length)
            {
                leaf = leaf[..^"Controller".Length];
            }

            string norm = NormalizeResourceToken(leaf);
            if (norm.Length >= 2)
            {
                tokens.Add(norm);
            }
        }

        return tokens;
    }

    private static string StripSchemaAndQuotes(string? rawTable)
    {
        if (string.IsNullOrWhiteSpace(rawTable))
        {
            return string.Empty;
        }

        string unquoted = rawTable
            .Trim()
            .Replace("[", string.Empty, StringComparison.Ordinal)
            .Replace("]", string.Empty, StringComparison.Ordinal)
            .Replace("\"", string.Empty, StringComparison.Ordinal)
            .Replace("`", string.Empty, StringComparison.Ordinal);

        int dot = unquoted.LastIndexOf('.');
        return dot >= 0 && dot + 1 < unquoted.Length
            ? unquoted[(dot + 1)..].Trim()
            : unquoted.Trim();
    }

    private static string NormalizeResourceToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        StringBuilder sb = new(raw.Length);
        foreach (char ch in raw)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        string s = sb.ToString();
        if (s.Length <= 2)
        {
            return s;
        }

        if (s.EndsWith("ies", StringComparison.Ordinal) && s.Length > 4)
        {
            return s[..^3] + "y";
        }

        if ((s.EndsWith("ches", StringComparison.Ordinal)
                || s.EndsWith("shes", StringComparison.Ordinal)
                || s.EndsWith("xes", StringComparison.Ordinal)
                || s.EndsWith("zes", StringComparison.Ordinal)
                || s.EndsWith("sses", StringComparison.Ordinal))
            && s.Length > 4)
        {
            return s[..^2];
        }

        if (s.EndsWith('s') && !s.EndsWith("ss", StringComparison.Ordinal) && !s.EndsWith("us", StringComparison.Ordinal) && s.Length > 3)
        {
            return s[..^1];
        }

        return s;
    }
}
