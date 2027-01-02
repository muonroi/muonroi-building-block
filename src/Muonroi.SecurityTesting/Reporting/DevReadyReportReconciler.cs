using System.Text.RegularExpressions;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Reporting;

/// <summary>
/// Post-consolidation developer-ready report reconciler implementing DR-1 through DR-5:
/// <list type="bullet">
/// <item>DR-1: Drops static-only findings contradicted by runtime 401/403 refusal for the lower persona.</item>
/// <item>DR-2: Reclassifies scan-environment 5xx (<c>MSEC307</c>) as <c>NotEvaluated: DependencyUnavailableInScan</c> and collapses systemic host failures (&gt;=50% of endpoints) into one environment warning.</item>
/// <item>DR-3: Groups <c>MSEC101</c>, <c>MSEC306</c>, and <c>MSEC307</c> findings by shared root cause while preserving full affected endpoint and persona lists.</item>
/// <item>DR-4: Builds the structured <see cref="MSecurityCoverageDisclosure"/> summary.</item>
/// <item>DR-5: Populates <see cref="MSecurityFindingCategory"/> counts for the default developer Security view.</item>
/// </list>
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public static partial class DevReadyReportReconciler
{
    private static readonly string[] LowerPrivilegePersonas =
    [
        "InsufficientPermissionOrRole",
        "CrossTenantAttacker",
        "IntraTenantNonOwner"
    ];

    private static readonly string[] EnvironmentDependencyFailureTokens =
    [
        "Cause=DownstreamHttpBlockedInSandbox",
        "Cause=DownstreamUnavailable",
        "Cause=VirtualDownstreamArtifact",
        "Cause=DownstreamMethodUnimplemented",
        "DependencyBlockedByScan",
        "UpstreamGateway5xx",
        "VirtualDownstreamOnly",
        "SocketException",
        "HttpRequestException",
        "RedisConnectionException",
        "BrokerUnreachableException",
        "No connection could be made",
        "Connection refused",
        "Name or service not known",
        "Failed to connect",
        "Unable to connect to"
    ];

    [GeneratedRegex(@"(?:Status\s*=\s*(?:HTTP\s*)?|HTTP\s+)(?<code>50[0-9])\b", RegexOptions.IgnoreCase)]
    private static partial Regex Status5xxRegex();

    [GeneratedRegex(@"ServerException\s*=\s*(?<ex>[^;,\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ServerExceptionRegex();

    [GeneratedRegex(@"persona\s+'(?<persona>[A-Za-z0-9_]+)'", RegexOptions.IgnoreCase)]
    private static partial Regex PersonaFromMessageRegex();

    /// <summary>
    /// Runs DR-1, DR-2, and DR-3 reconciliation passes in order over <paramref name="allFindings"/> and
    /// <paramref name="oracleVerifications"/>.
    /// </summary>
    public static void Reconcile(
        List<MSecurityFinding> allFindings,
        List<SecurityOracleVerificationRecord> oracleVerifications,
        MApiSecurityGraph graph,
        ISecurityTestHostContext? hostContext = null)
    {
        ArgumentNullException.ThrowIfNull(allFindings);
        ArgumentNullException.ThrowIfNull(oracleVerifications);
        ArgumentNullException.ThrowIfNull(graph);

        ReconcileStaticFindingsWithRuntimeRefusal(allFindings, oracleVerifications);
        ReconcileScanEnvironmentServerErrors(allFindings, oracleVerifications, graph, hostContext);
        GroupFindingsByRootCause(allFindings);
    }

    /// <summary>
    /// DR-1: Drops static-only authorization findings (such as static <c>MSEC202</c> "guarded only by bare [Authorize]")
    /// when runtime oracle verification for the same endpoint already proved the lower-privilege persona was refused (401/403).
    /// </summary>
    internal static void ReconcileStaticFindingsWithRuntimeRefusal(
        List<MSecurityFinding> allFindings,
        List<SecurityOracleVerificationRecord> oracleVerifications)
    {
        if (allFindings.Count == 0 || oracleVerifications.Count == 0)
        {
            return;
        }

        foreach (MSecurityFinding finding in allFindings)
        {
            // DR-1 & DR-10 invariant: NEVER touch runtime findings (especially runtime Security Medium+).
            if (finding.IsRuntimeFinding || finding.IsSuppressedByBaseline || string.IsNullOrWhiteSpace(finding.EndpointId))
            {
                continue;
            }

            bool isStaticAuthzCandidate =
                string.Equals(finding.RuleId, MSecurityRuleIds.MSEC202, StringComparison.OrdinalIgnoreCase)
                || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC102, StringComparison.OrdinalIgnoreCase);

            if (!isStaticAuthzCandidate)
            {
                continue;
            }

            // If a runtime finding on the same endpoint proved a real bypass, keep it (ConsolidateFindings already merged).
            bool hasRuntimeBypass = allFindings.Any(other =>
                other.IsRuntimeFinding
                && !other.IsSuppressedByBaseline
                && string.Equals(other.EndpointId, finding.EndpointId, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(other.RuleId, MSecurityRuleIds.MSEC202, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(other.RuleId, MSecurityRuleIds.MSEC102, StringComparison.OrdinalIgnoreCase)));
            if (hasRuntimeBypass)
            {
                continue;
            }

            SecurityOracleVerificationRecord? runtimeRefusal = oracleVerifications.FirstOrDefault(v =>
                string.Equals(v.EndpointId, finding.EndpointId, StringComparison.OrdinalIgnoreCase)
                && v.StatusCode is 401 or 403
                && LowerPrivilegePersonas.Contains(v.Persona, StringComparer.OrdinalIgnoreCase));

            if (runtimeRefusal is not null)
            {
                MSecuritySeverity originalSeverity = finding.Severity;
                finding.Severity = MSecuritySeverity.Info;
                finding.IsBehavioralVerified = true;
                finding.DevViewExclusionReason = "RuntimeRefused";
                finding.Evidence = string.IsNullOrWhiteSpace(finding.Evidence)
                    ? $"DevViewExcluded=RuntimeRefused; OriginalSeverity={originalSeverity}; RefusedPersona={runtimeRefusal.Persona}; RefusedStatus=HTTP {runtimeRefusal.StatusCode}"
                    : $"{finding.Evidence}; DevViewExcluded=RuntimeRefused; OriginalSeverity={originalSeverity}; RefusedPersona={runtimeRefusal.Persona}; RefusedStatus=HTTP {runtimeRefusal.StatusCode}";

                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: finding.RuleId,
                    Persona: "StaticPolicyAuditor",
                    EndpointId: finding.EndpointId,
                    Outcome: "Pass",
                    StatusCode: runtimeRefusal.StatusCode,
                    Reason: "RuntimeRefused",
                    Details: $"Excluded static {finding.RuleId} ({originalSeverity}) from dev view because runtime probe for '{runtimeRefusal.Persona}' was refused with HTTP {runtimeRefusal.StatusCode} ({runtimeRefusal.Reason})."));
            }
        }
    }

    /// <summary>
    /// DR-2: Reclassifies scan-environment 5xx (<c>MSEC307</c>) correlated with blocked/virtualized/unavailable
    /// dependencies into <c>NotEvaluated: DependencyUnavailableInScan</c>, and collapses systemic host failures
    /// affecting &gt;= 50% of endpoints with the same signature into a single Info environment warning.
    /// </summary>
    internal static void ReconcileScanEnvironmentServerErrors(
        List<MSecurityFinding> allFindings,
        List<SecurityOracleVerificationRecord> oracleVerifications,
        MApiSecurityGraph graph,
        ISecurityTestHostContext? hostContext)
    {
        if (allFindings.Count == 0)
        {
            return;
        }

        HashSet<string> dependencyBlockedEndpoints = new(StringComparer.OrdinalIgnoreCase);
        foreach (SecurityOracleVerificationRecord v in oracleVerifications)
        {
            if (!string.IsNullOrWhiteSpace(v.EndpointId)
                && (string.Equals(v.Reason, RuntimeFailureClassifier.DependencyBlockedByScanReason, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(v.Reason, "VirtualDownstreamOnly", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(v.Reason, "DependencyUnavailableInScan", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(v.Reason, "UpstreamGateway5xx", StringComparison.OrdinalIgnoreCase)
                    || v.StatusCode is 502 or 503 or 504))
            {
                dependencyBlockedEndpoints.Add(v.EndpointId);
            }
        }

        if (hostContext?.Properties.TryGetValue(SandboxPropertyKeys.OutboundHttpRequests, out object? rawOutbound) == true
            && rawOutbound is IEnumerable<SandboxOutboundHttpRequestRecord> outboundRecords)
        {
            foreach (SandboxOutboundHttpRequestRecord rec in outboundRecords)
            {
                if (!string.IsNullOrWhiteSpace(rec.TraceId))
                {
                    // Marker presence handled per finding below when matching endpoints or causes.
                }
            }
        }

        // Part A: Individual scan-environment MSEC307 findings (Low+) -> NotEvaluated: DependencyUnavailableInScan.
        // Preserve already-Info environment diagnostics (e.g. T15 Cause=DownstreamUnavailable / T16 SchemaProvisioningGap).
        HashSet<MSecurityFinding> envRemoved = new(ReferenceEqualityComparer.Instance);
        foreach (MSecurityFinding finding in allFindings)
        {
            if (finding.IsSuppressedByBaseline
                || finding.Severity <= MSecuritySeverity.Info
                || !string.Equals(finding.RuleId, MSecurityRuleIds.MSEC307, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (IsScanEnvironmentDependencyFailure(finding, dependencyBlockedEndpoints, out int statusCode, out string envCause))
            {
                envRemoved.Add(finding);
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC307,
                    Persona: "FuzzProbe",
                    EndpointId: finding.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: statusCode,
                    Reason: "DependencyUnavailableInScan",
                    Details: $"Suppressed scan-environment MSEC307 ({envCause}): {Truncate(finding.Message, 200)}"));
            }
        }

        if (envRemoved.Count > 0)
        {
            allFindings.RemoveAll(f => envRemoved.Contains(f));
        }

        // Part B: Systemic host failure — >= 50% of endpoints (min 3) fail with the same MSEC307 exception/5xx signature
        // (or >= 5 endpoints including /health failing with the same 5xx signature) -> collapse to 1 Info environment warning.
        // Never collapse already-Info diagnostics or High stack-trace information-disclosure leaks.
        List<MSecurityFinding> remainingMsec307 = allFindings
            .Where(static f => !f.IsSuppressedByBaseline
                && f.Severity > MSecuritySeverity.Info
                && string.Equals(f.RuleId, MSecurityRuleIds.MSEC307, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(f.EndpointId)
                && !(f.Evidence?.Contains("LeakedStackTrace=True", StringComparison.OrdinalIgnoreCase) ?? false)
                && !(f.Evidence?.Contains("EnvironmentWarning=SystemicHostFailure", StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();

        if (remainingMsec307.Count < 3)
        {
            return;
        }

        int hostEndpointCount = Math.Max(
            graph.Endpoints.Count,
            remainingMsec307.Select(static f => f.EndpointId).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (IGrouping<string, MSecurityFinding> sigGroup in remainingMsec307
            .GroupBy(ExtractMsec307FailureSignature, StringComparer.OrdinalIgnoreCase))
        {
            List<MSecurityFinding> items = [.. sigGroup];
            List<string> distinctEndpoints = items
                .Select(static f => f.EndpointId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static ep => ep, StringComparer.OrdinalIgnoreCase)
                .ToList();

            bool isGenericOpaque500 = string.Equals(sigGroup.Key, "HTTP 500", StringComparison.OrdinalIgnoreCase);
            bool exceedsHalfHost = distinctEndpoints.Count >= 3
                && distinctEndpoints.Count * 2 >= hostEndpointCount
                && (!isGenericOpaque500 || hostEndpointCount >= 8);
            bool systemicHealthFailure = distinctEndpoints.Count >= 5 && distinctEndpoints.Any(IsHealthEndpoint);

            if (!exceedsHalfHost && !systemicHealthFailure)
            {
                continue;
            }

            HashSet<MSecurityFinding> groupSet = new(items, ReferenceEqualityComparer.Instance);
            int insertIdx = allFindings.FindIndex(f => groupSet.Contains(f));
            List<string> shown = distinctEndpoints.Take(25).ToList();
            MSecurityFinding template = items[0];

            MSecurityFinding envWarning = new()
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Info,
                Category = MSecurityFindingCategory.Resilience,
                OwaspApiCategory = "API8:2023",
                OwaspTop10Category = "A10:2025",
                CweId = "CWE-755",
                EndpointId = $"ENVIRONMENT ({distinctEndpoints.Count}/{hostEndpointCount} endpoints)",
                LocationType = template.LocationType,
                LocationMember = "SystemicHostEnvironmentFailure",
                Message = $"Environment warning: {distinctEndpoints.Count} of {hostEndpointCount} endpoints failed with the same failure signature '{sigGroup.Key}' (likely an unavailable dependency in the scan environment rather than individual endpoint defects; endpoints: {string.Join(", ", shown)}).",
                Evidence = $"EnvironmentWarning=SystemicHostFailure; FailureSignature={sigGroup.Key}; AffectedEndpointCount={distinctEndpoints.Count}; TotalEndpoints={hostEndpointCount}; Endpoints=[{string.Join(", ", shown)}]",
                AffectedEndpoints = distinctEndpoints,
                DevViewExclusionReason = "EnvironmentCaused",
                IsRuntimeFinding = true
            };

            allFindings.RemoveAll(f => groupSet.Contains(f));
            if (insertIdx >= 0 && insertIdx <= allFindings.Count)
            {
                allFindings.Insert(insertIdx, envWarning);
            }
            else
            {
                allFindings.Add(envWarning);
            }

            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC307,
                Persona: "HostEnvironment",
                EndpointId: envWarning.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: 500,
                Reason: "DependencyUnavailableInScan",
                Details: envWarning.Evidence));
        }
    }

    /// <summary>
    /// DR-3: Groups duplicate <c>MSEC101</c>, <c>MSEC306</c>, and <c>MSEC307</c> findings sharing the same root cause
    /// into one consolidated finding listing all affected endpoints and personas. Singletons are left untouched.
    /// </summary>
    internal static void GroupFindingsByRootCause(List<MSecurityFinding> allFindings)
    {
        if (allFindings.Count <= 1)
        {
            return;
        }

        GroupMsec101ByAuthComponent(allFindings);
        GroupMsec306ByFaultSite(allFindings);
        GroupMsec307ByExceptionSite(allFindings);
    }

    private static void GroupMsec101ByAuthComponent(List<MSecurityFinding> allFindings)
    {
        List<IGrouping<string, MSecurityFinding>> groups = allFindings
            .Where(static f => !f.IsSuppressedByBaseline
                && !f.IsBehavioralVerified
                && string.Equals(f.RuleId, MSecurityRuleIds.MSEC101, StringComparison.OrdinalIgnoreCase))
            .GroupBy(ExtractMsec101RootCauseKey, StringComparer.OrdinalIgnoreCase)
            .Where(static g => g.Count() > 1)
            .ToList();

        foreach (IGrouping<string, MSecurityFinding> group in groups)
        {
            List<MSecurityFinding> items = [.. group];
            HashSet<MSecurityFinding> groupSet = new(items, ReferenceEqualityComparer.Instance);
            int insertIdx = allFindings.FindIndex(f => groupSet.Contains(f));

            MSecurityFinding primary = items.OrderByDescending(static f => f.Severity).First();
            List<string> distinctEndpoints = items
                .Select(static f => f.EndpointId)
                .Where(static e => !string.IsNullOrWhiteSpace(e))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static e => e, StringComparer.OrdinalIgnoreCase)
                .ToList();
            List<string> distinctPersonas = items
                .Select(ExtractPersonaFromMsec101)
                .Where(static p => !string.IsNullOrWhiteSpace(p))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            string endpointLabel = distinctEndpoints.Count == 1
                ? distinctEndpoints[0]
                : $"{distinctEndpoints[0]} (+{distinctEndpoints.Count - 1} more)";
            string personasSummary = distinctPersonas.Count > 0
                ? string.Join(", ", distinctPersonas)
                : "multiple personas";

            MSecurityFinding grouped = new()
            {
                RuleId = MSecurityRuleIds.MSEC101,
                Severity = primary.Severity,
                Category = MSecurityFindingCategory.Security,
                OwaspApiCategory = primary.OwaspApiCategory,
                OwaspTop10Category = primary.OwaspTop10Category,
                CweId = primary.CweId,
                EndpointId = endpointLabel,
                LocationType = primary.LocationType,
                LocationMember = primary.LocationMember,
                Message = $"Broken Authentication ({group.Key}) across {distinctEndpoints.Count} endpoint(s) for persona(s) [{personasSummary}]: endpoints=[{string.Join(", ", distinctEndpoints.Take(20))}].",
                Evidence = $"GroupedRootCause=MSEC101; AuthComponent={group.Key}; GroupedCount={items.Count}; AffectedEndpoints=[{string.Join(", ", distinctEndpoints)}]; AffectedPersonas=[{personasSummary}]; PrimaryEvidence={primary.Evidence}",
                AffectedEndpoints = distinctEndpoints,
                AffectedPersonas = distinctPersonas,
                IsRuntimeFinding = primary.IsRuntimeFinding
            };

            allFindings.RemoveAll(f => groupSet.Contains(f));
            if (insertIdx >= 0 && insertIdx <= allFindings.Count)
            {
                allFindings.Insert(insertIdx, grouped);
            }
            else
            {
                allFindings.Add(grouped);
            }
        }
    }

    private static void GroupMsec306ByFaultSite(List<MSecurityFinding> allFindings)
    {
        List<IGrouping<string, MSecurityFinding>> groups = allFindings
            .Where(static f => !f.IsSuppressedByBaseline
                && !f.IsBehavioralVerified
                && f.Severity > MSecuritySeverity.Info
                && string.Equals(f.RuleId, MSecurityRuleIds.MSEC306, StringComparison.OrdinalIgnoreCase))
            .GroupBy(ExtractMsec306RootCauseKey, StringComparer.OrdinalIgnoreCase)
            .Where(static g => g.Count() > 1)
            .ToList();

        foreach (IGrouping<string, MSecurityFinding> group in groups)
        {
            List<MSecurityFinding> items = [.. group];
            HashSet<MSecurityFinding> groupSet = new(items, ReferenceEqualityComparer.Instance);
            int insertIdx = allFindings.FindIndex(f => groupSet.Contains(f));

            MSecurityFinding primary = items.OrderByDescending(static f => f.Severity).First();
            List<string> distinctEndpoints = items
                .Select(static f => f.EndpointId)
                .Where(static e => !string.IsNullOrWhiteSpace(e))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static e => e, StringComparer.OrdinalIgnoreCase)
                .ToList();

            string endpointLabel = distinctEndpoints.Count == 1
                ? distinctEndpoints[0]
                : $"{distinctEndpoints[0]} (+{distinctEndpoints.Count - 1} more)";

            MSecurityFinding grouped = new()
            {
                RuleId = MSecurityRuleIds.MSEC306,
                Severity = primary.Severity,
                Category = MSecurityFindingCategory.Resilience,
                OwaspApiCategory = primary.OwaspApiCategory,
                OwaspTop10Category = primary.OwaspTop10Category,
                CweId = primary.CweId,
                EndpointId = endpointLabel,
                LocationType = primary.LocationType,
                LocationMember = primary.LocationMember,
                Message = $"Downstream Resilience Failure ({group.Key}) across {distinctEndpoints.Count} endpoint(s): endpoints=[{string.Join(", ", distinctEndpoints.Take(20))}].",
                Evidence = $"GroupedRootCause=MSEC306; FaultSite={group.Key}; GroupedCount={items.Count}; AffectedEndpoints=[{string.Join(", ", distinctEndpoints)}]; PrimaryEvidence={primary.Evidence}",
                AffectedEndpoints = distinctEndpoints,
                IsRuntimeFinding = primary.IsRuntimeFinding
            };

            allFindings.RemoveAll(f => groupSet.Contains(f));
            if (insertIdx >= 0 && insertIdx <= allFindings.Count)
            {
                allFindings.Insert(insertIdx, grouped);
            }
            else
            {
                allFindings.Add(grouped);
            }
        }
    }

    private static void GroupMsec307ByExceptionSite(List<MSecurityFinding> allFindings)
    {
        List<IGrouping<string, MSecurityFinding>> groups = allFindings
            .Where(static f => !f.IsSuppressedByBaseline
                && !f.IsBehavioralVerified
                && f.Severity > MSecuritySeverity.Info
                && string.Equals(f.RuleId, MSecurityRuleIds.MSEC307, StringComparison.OrdinalIgnoreCase)
                && !(f.Evidence?.Contains("EnvironmentWarning=SystemicHostFailure", StringComparison.OrdinalIgnoreCase) ?? false))
            .GroupBy(ExtractMsec307ExceptionSiteKey, StringComparer.OrdinalIgnoreCase)
            .Where(static g => !string.IsNullOrWhiteSpace(g.Key) && g.Count() > 1)
            .ToList();

        foreach (IGrouping<string, MSecurityFinding> group in groups)
        {
            List<MSecurityFinding> items = [.. group];
            HashSet<MSecurityFinding> groupSet = new(items, ReferenceEqualityComparer.Instance);
            int insertIdx = allFindings.FindIndex(f => groupSet.Contains(f));

            MSecurityFinding primary = items.OrderByDescending(static f => f.Severity).First();
            List<string> distinctEndpoints = items
                .Select(static f => f.EndpointId)
                .Where(static e => !string.IsNullOrWhiteSpace(e))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static e => e, StringComparer.OrdinalIgnoreCase)
                .ToList();

            string endpointLabel = distinctEndpoints.Count == 1
                ? distinctEndpoints[0]
                : $"{distinctEndpoints[0]} (+{distinctEndpoints.Count - 1} more)";

            MSecurityFinding grouped = new()
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = primary.Severity,
                Category = MSecurityFindingCategory.Resilience,
                OwaspApiCategory = primary.OwaspApiCategory,
                OwaspTop10Category = primary.OwaspTop10Category,
                CweId = primary.CweId,
                EndpointId = endpointLabel,
                LocationType = primary.LocationType,
                LocationMember = primary.LocationMember,
                Message = $"Unhandled Server Error ({group.Key}) across {distinctEndpoints.Count} endpoint(s): endpoints=[{string.Join(", ", distinctEndpoints.Take(20))}].",
                Evidence = $"GroupedRootCause=MSEC307; ExceptionSite={group.Key}; GroupedCount={items.Count}; AffectedEndpoints=[{string.Join(", ", distinctEndpoints)}]; PrimaryEvidence={primary.Evidence}",
                AffectedEndpoints = distinctEndpoints,
                IsRuntimeFinding = primary.IsRuntimeFinding
            };

            allFindings.RemoveAll(f => groupSet.Contains(f));
            if (insertIdx >= 0 && insertIdx <= allFindings.Count)
            {
                allFindings.Insert(insertIdx, grouped);
            }
            else
            {
                allFindings.Add(grouped);
            }
        }
    }

    /// <summary>
    /// DR-4 &amp; DR-5: Populates <see cref="MSecurityCoverageAxisReport.Disclosure"/> and category counts.
    /// </summary>
    public static void PopulateDisclosureAndCategoryCounts(
        MSecurityCoverageAxisReport coverage,
        MApiSecurityGraph graph,
        IReadOnlyList<MSecurityFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(coverage);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(findings);

        coverage.DevViewFindingsCount = findings.Count(static f => f.IsDevViewIncluded);
        coverage.ResilienceFindingsCount = findings.Count(static f =>
            !f.IsSuppressedByBaseline && !f.IsBehavioralVerified && f.Category == MSecurityFindingCategory.Resilience);
        coverage.HygieneFindingsCount = findings.Count(static f =>
            !f.IsSuppressedByBaseline && !f.IsBehavioralVerified && f.Category == MSecurityFindingCategory.Hygiene);

        int graphTotal = coverage.AuthenticatedGraphEndpointsTotal > 0
            ? coverage.AuthenticatedGraphEndpointsTotal
            : (coverage.AuthenticatedOwnerEndpointsTotal > 0
                ? coverage.AuthenticatedOwnerEndpointsTotal
                : graph.Endpoints.Count);
        int reached = Math.Clamp(coverage.AuthenticatedOwnerEndpointsReached, 0, graphTotal);
        int unreached = Math.Max(0, graphTotal - reached);

        Dictionary<string, int> missesByReason = new(StringComparer.OrdinalIgnoreCase);
        if (coverage.OwnerReachMisses is { Count: > 0 })
        {
            foreach (KeyValuePair<string, int> kvp in coverage.OwnerReachMisses)
            {
                if (kvp.Value > 0)
                {
                    missesByReason[kvp.Key] = kvp.Value;
                }
            }
        }

        Dictionary<string, List<string>> endpointIdsByReasonMutable = new(StringComparer.OrdinalIgnoreCase);
        if (coverage.OwnerBaselineNon2xxReasons is { Count: > 0 })
        {
            foreach (KeyValuePair<string, string> kvp in coverage.OwnerBaselineNon2xxReasons)
            {
                string bucket = NormalizeReasonBucket(kvp.Value);
                if (!endpointIdsByReasonMutable.TryGetValue(bucket, out List<string>? list))
                {
                    list = [];
                    endpointIdsByReasonMutable[bucket] = list;
                }

                list.Add(kvp.Key);
            }
        }

        Dictionary<string, IReadOnlyList<string>> endpointIdsByReason = endpointIdsByReasonMutable
            .ToDictionary(
                static kvp => kvp.Key,
                static kvp => (IReadOnlyList<string>)kvp.Value.OrderBy(static e => e, StringComparer.OrdinalIgnoreCase).ToList(),
                StringComparer.OrdinalIgnoreCase);

        if (missesByReason.Count == 0 && endpointIdsByReason.Count > 0)
        {
            foreach (KeyValuePair<string, IReadOnlyList<string>> kvp in endpointIdsByReason)
            {
                missesByReason[kvp.Key] = kvp.Value.Count;
            }
        }

        coverage.Disclosure = new MSecurityCoverageDisclosure
        {
            OwnerReach = coverage.OwnerReach,
            OwnerEndpointsReached = reached,
            OwnerEndpointsEvaluatedTotal = coverage.AuthenticatedOwnerEndpointsTotal,
            PhaseProbedEndpointsTotal = coverage.PhaseProbedOwnerEndpointsTotal,
            PhaseProbedOwnerReach = coverage.PhaseProbedOwnerReach,
            GraphNonPublicEndpointsTotal = coverage.AuthenticatedGraphEndpointsTotal,
            GraphOwnerReach = coverage.AuthenticatedGraphOwnerReach,
            UnreachedEndpointsCount = unreached,
            TotalEndpointsCount = graphTotal,
            UnreachedEndpointsByReason = missesByReason,
            UnreachedEndpointIdsByReason = endpointIdsByReason,
            UnsupportedPersonas = coverage.UnsupportedPersonas ?? [],
            FidelityViolations = coverage.FidelityViolations ?? [],
            PlainSummary = $"{unreached} of {graphTotal} endpoints were not exercised by an authenticated owner; absence of findings there is not evidence of safety."
        };
    }

    private static bool IsScanEnvironmentDependencyFailure(
        MSecurityFinding finding,
        HashSet<string> dependencyBlockedEndpoints,
        out int statusCode,
        out string cause)
    {
        statusCode = 500;
        cause = string.Empty;

        string combined = $"{finding.Message} {finding.Evidence}";
        Match statusMatch = Status5xxRegex().Match(combined);
        if (statusMatch.Success && int.TryParse(statusMatch.Groups["code"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            statusCode = parsed;
        }

        // HTTP 502/503/504 are upstream gateway / dependency availability failures, not app input-validation bugs.
        if (statusCode is 502 or 503 or 504)
        {
            cause = $"HTTP {statusCode} upstream/dependency failure";
            return true;
        }

        foreach (string token in EnvironmentDependencyFailureTokens)
        {
            if (combined.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                cause = token;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(finding.EndpointId)
            && dependencyBlockedEndpoints.Contains(finding.EndpointId)
            && !combined.Contains("ArgumentException", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("FormatException", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("NullReferenceException", StringComparison.OrdinalIgnoreCase))
        {
            cause = "EndpointDependencyUnavailableInScan";
            return true;
        }

        return false;
    }

    private static string ExtractMsec307FailureSignature(MSecurityFinding finding)
    {
        string combined = $"{finding.Message} {finding.Evidence}";
        Match exMatch = ServerExceptionRegex().Match(combined);
        if (exMatch.Success)
        {
            string ex = exMatch.Groups["ex"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(ex) && !string.Equals(ex, "none", StringComparison.OrdinalIgnoreCase))
            {
                return ex;
            }
        }

        if (combined.Contains("500 at step 1", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("at step 1", StringComparison.OrdinalIgnoreCase))
        {
            return "HTTP 500 at step 1";
        }

        if (combined.Contains("BaselineAlwaysFails=True", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("fails on valid owner baseline", StringComparison.OrdinalIgnoreCase))
        {
            return "OwnerBaselineAlwaysFails500";
        }

        Match statusMatch = Status5xxRegex().Match(combined);
        return statusMatch.Success ? $"HTTP {statusMatch.Groups["code"].Value}" : "HTTP 500";
    }

    private static string ExtractMsec101RootCauseKey(MSecurityFinding finding)
    {
        string? persona = ExtractPersonaFromMsec101(finding);
        string failureClass = persona switch
        {
            "ExpiredToken" or "TamperedAlgorithm" or "RevokedToken" => "TokenValidationBypass",
            "TenantHeaderClaimMismatch" => "TenantClaimMismatch",
            "Anonymous" => "AnonymousAccessBypass",
            _ => "AuthBypass"
        };

        // Keep different severities separate and group token-validation middleware failures across endpoints.
        if (string.Equals(failureClass, "TokenValidationBypass", StringComparison.Ordinal))
        {
            return $"{finding.Severity}|{failureClass}";
        }

        string component = !string.IsNullOrWhiteSpace(finding.LocationType)
            ? finding.LocationType
            : "AuthMiddleware";
        return $"{finding.Severity}|{failureClass}|{component}";
    }

    private static string ExtractMsec306RootCauseKey(MSecurityFinding finding)
    {
        string combined = $"{finding.Message} {finding.Evidence}";
        if (combined.Contains("gRPC", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("RpcException", StringComparison.OrdinalIgnoreCase))
        {
            return $"{finding.Severity}|GrpcDownstreamChaos";
        }

        if (combined.Contains("duplicate", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("idempoten", StringComparison.OrdinalIgnoreCase))
        {
            return $"{finding.Severity}|DuplicateEventResilience|{finding.EndpointId}";
        }

        Match exMatch = ServerExceptionRegex().Match(combined);
        if (exMatch.Success && !string.IsNullOrWhiteSpace(exMatch.Groups["ex"].Value))
        {
            return $"{finding.Severity}|{exMatch.Groups["ex"].Value.Trim()}";
        }

        return $"{finding.Severity}|DownstreamChaosFault";
    }

    private static string ExtractMsec307ExceptionSiteKey(MSecurityFinding finding)
    {
        string combined = $"{finding.Message} {finding.Evidence}";
        Match exMatch = ServerExceptionRegex().Match(combined);
        if (exMatch.Success)
        {
            string ex = exMatch.Groups["ex"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(ex) && !string.Equals(ex, "none", StringComparison.OrdinalIgnoreCase))
            {
                return $"{finding.Severity}|{ex}";
            }
        }

        if (!string.IsNullOrWhiteSpace(finding.LocationType) && !string.IsNullOrWhiteSpace(finding.LocationMember))
        {
            return $"{finding.Severity}|{finding.LocationType}.{finding.LocationMember}";
        }

        return string.Empty;
    }

    private static string? ExtractPersonaFromMsec101(MSecurityFinding finding)
    {
        string combined = $"{finding.Message} {finding.Evidence}";
        Match m = PersonaFromMessageRegex().Match(combined);
        if (m.Success)
        {
            return m.Groups["persona"].Value.Trim();
        }

        string[] known = ["ExpiredToken", "RevokedToken", "TamperedAlgorithm", "TenantHeaderClaimMismatch", "Anonymous"];
        foreach (string p in known)
        {
            if (combined.Contains(p, StringComparison.OrdinalIgnoreCase))
            {
                return p;
            }
        }

        return null;
    }

    private static bool IsHealthEndpoint(string endpointId) =>
        endpointId.Contains("/health", StringComparison.OrdinalIgnoreCase)
        || endpointId.Contains("/ready", StringComparison.OrdinalIgnoreCase)
        || endpointId.Contains("/live", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeReasonBucket(string rawReason)
    {
        if (string.IsNullOrWhiteSpace(rawReason))
        {
            return "OtherNon2xx";
        }

        int colon = rawReason.IndexOf(':', StringComparison.Ordinal);
        string head = (colon > 0 ? rawReason[..colon] : rawReason).Trim();
        return head.Length > 48 ? head[..48] : head;
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        string clean = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= maxLen ? clean : clean[..maxLen] + "...";
    }
}
