namespace Muonroi.SecurityTesting.Reporting;

/// <summary>
/// Generates a self-contained, XSS-hardened, interactive HTML5 executive security dashboard from an <see cref="MSecurityAuditReport"/>
/// using only .NET BCL primitives and <see cref="WebUtility.HtmlEncode(string?)"/> on all dynamic content.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class HtmlExecutiveReportWriter
{
    private readonly ILogger<HtmlExecutiveReportWriter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="HtmlExecutiveReportWriter"/> class.
    /// </summary>
    /// <param name="logger">Optional structured logger.</param>
    public HtmlExecutiveReportWriter(ILogger<HtmlExecutiveReportWriter>? logger = null)
    {
        _logger = logger ?? NullLogger<HtmlExecutiveReportWriter>.Instance;
    }

    /// <summary>
    /// Builds a self-contained HTML5 executive security report for <paramref name="report"/>.
    /// </summary>
    /// <param name="report">The consolidated security audit report.</param>
    /// <returns>Complete HTML5 document text with inline CSS, interactive filtering, and HTML-encoded data.</returns>
    public string BuildHtml(MSecurityAuditReport report) =>
        BuildHtml(report, userNameOverride: null, machineNameOverride: null, userProfileOverride: null);

    internal string BuildHtml(
        MSecurityAuditReport report,
        string? userNameOverride,
        string? machineNameOverride,
        string? userProfileOverride = null)
    {
        ArgumentNullException.ThrowIfNull(report);

        MApiSecurityGraph graph = report.Graph ?? new MApiSecurityGraph();
        MSecurityCoverageAxisReport coverage = report.Coverage ?? new MSecurityCoverageAxisReport();
        IReadOnlyList<MSecurityFinding> findings = report.Findings ?? [];
        if (coverage.Disclosure is null)
        {
            DevReadyReportReconciler.PopulateDisclosureAndCategoryCounts(coverage, graph, findings);
        }
        IReadOnlyList<MApiSecurityEndpointNode> endpoints = graph.Endpoints ?? [];
        IReadOnlyList<SecurityFlowTranscript> flowTranscripts = report.FlowTranscripts ?? [];

        string appName = string.IsNullOrWhiteSpace(graph.ApplicationName)
            ? "Unnamed Application"
            : graph.ApplicationName;
        string timestampUtc = graph.GeneratedAtUtc
            .ToUniversalTime()
            .ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        MApiRuntimePostureMetadata posture = graph.Posture ?? new MApiRuntimePostureMetadata();
        string environmentName = string.IsNullOrWhiteSpace(posture.EnvironmentName)
            ? "Unknown"
            : posture.EnvironmentName;

        bool hasBlockingFailures = report.HasBlockingFailures;
        int blockingCount = findings.Count(f => !f.IsSuppressedByBaseline && !f.IsBehavioralVerified && f.Severity >= report.MinimumBlockingSeverity);
        int criticalCount = findings.Count(static f => f.Severity == MSecuritySeverity.Critical);
        int highCount = findings.Count(static f => f.Severity == MSecuritySeverity.High);
        int mediumCount = findings.Count(static f => f.Severity == MSecuritySeverity.Medium);
        int lowCount = findings.Count(static f => f.Severity == MSecuritySeverity.Low);
        int infoCount = findings.Count(static f => f.Severity == MSecuritySeverity.Info);
        int suppressedCount = findings.Count(static f => f.IsSuppressedByBaseline);
        int behavioralVerifiedCount = findings.Count(static f => f.IsBehavioralVerified);

        Dictionary<string, List<MSecurityFinding>> findingsByEndpoint = new(StringComparer.OrdinalIgnoreCase);
        foreach (MSecurityFinding finding in findings)
        {
            if (string.IsNullOrWhiteSpace(finding.EndpointId))
            {
                continue;
            }

            if (!findingsByEndpoint.TryGetValue(finding.EndpointId, out List<MSecurityFinding>? list))
            {
                list = [];
                findingsByEndpoint[finding.EndpointId] = list;
            }

            list.Add(finding);
        }

        int cleanEndpointCount = 0;
        foreach (MApiSecurityEndpointNode endpoint in endpoints)
        {
            if (!findingsByEndpoint.TryGetValue(endpoint.EndpointId, out List<MSecurityFinding>? epFindings)
                || !epFindings.Any(f => !f.IsSuppressedByBaseline && !f.IsBehavioralVerified && f.Severity >= report.MinimumBlockingSeverity))
            {
                cleanEndpointCount++;
            }
        }

        int flaggedEndpointCount = Math.Max(0, endpoints.Count - cleanEndpointCount);
        int passRatePercent = endpoints.Count > 0
            ? (int)Math.Round(cleanEndpointCount * 100.0 / endpoints.Count, MidpointRounding.AwayFromZero)
            : 100;

        List<MSecurityFinding> orderedFindings = findings
            .OrderBy(static f => GetStatusSortOrder(f))
            .ThenByDescending(static f => (int)f.Severity)
            .ThenBy(static f => f.RuleId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static f => f.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var ruleGroups = orderedFindings
            .GroupBy(
                static f => (RuleId: string.IsNullOrWhiteSpace(f.RuleId) ? "UNKNOWN" : f.RuleId, f.Category, f.IsDevViewIncluded),
                EqualityComparer<(string RuleId, MSecurityFindingCategory Category, bool IsDevViewIncluded)>.Default)
            .Select(g => new
            {
                RuleId = g.Key.RuleId,
                Category = g.Key.Category,
                IsDevViewIncluded = g.Key.IsDevViewIncluded,
                MaxSeverity = g.Max(static f => f.Severity),
                BlockingCount = g.Count(f => !f.IsSuppressedByBaseline && !f.IsBehavioralVerified && f.Severity >= report.MinimumBlockingSeverity),
                Items = g.ToList(),
                Taxonomy = FormatTaxonomy(g.First())
            })
            .OrderByDescending(static g => g.IsDevViewIncluded ? 1 : 0)
            .ThenBy(static g => (int)g.Category)
            .ThenByDescending(static g => g.BlockingCount > 0 ? 1 : 0)
            .ThenByDescending(static g => (int)g.MaxSeverity)
            .ThenByDescending(static g => g.Items.Count)
            .ThenBy(static g => g.RuleId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var securityRuleGroups = ruleGroups.Where(static g => g.IsDevViewIncluded).ToList();
        var nonSecurityRuleGroups = ruleGroups.Where(static g => !g.IsDevViewIncluded).ToList();

        Dictionary<string, MApiSecurityEndpointNode> endpointsById = endpoints
            .Where(static e => !string.IsNullOrWhiteSpace(e.EndpointId))
            .GroupBy(static e => e.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);
        SecurityFindingReproducerWriter reproducerWriter = new();

        StringBuilder sb = new(65536);
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\" data-theme=\"light\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\" />");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\" />");
        sb.Append("  <title>Security Audit Executive Report — ").Append(Encode(appName)).AppendLine("</title>");
        AppendStyles(sb);
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");

        // Top Sticky Header Bar
        sb.AppendLine("  <nav class=\"topbar\" aria-label=\"Report Navigation\">");
        sb.AppendLine("    <div class=\"topbar-inner\">");
        sb.AppendLine("      <div class=\"brand\">");
        sb.AppendLine("        <span class=\"brand-icon\" aria-hidden=\"true\">&#128737;</span>");
        sb.AppendLine("        <div>");
        sb.AppendLine("          <div class=\"brand-title\">Muonroi SecurityTesting</div>");
        sb.Append("          <div class=\"brand-sub\">").Append(Encode(appName)).AppendLine("</div>");
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");
        sb.AppendLine("      <div class=\"topbar-tabs\" role=\"tablist\">");
        sb.AppendLine("        <button type=\"button\" class=\"tab-btn active\" data-tab-target=\"sec-overview\" role=\"tab\" aria-selected=\"true\">Overview</button>");
        sb.Append("        <button type=\"button\" class=\"tab-btn\" data-tab-target=\"sec-findings\" role=\"tab\" aria-selected=\"false\">Findings <span class=\"tab-count\">")
            .Append(orderedFindings.Count.ToString(CultureInfo.InvariantCulture)).AppendLine("</span></button>");
        sb.Append("        <button type=\"button\" class=\"tab-btn\" data-tab-target=\"sec-matrix\" role=\"tab\" aria-selected=\"false\">Endpoints <span class=\"tab-count\">")
            .Append(endpoints.Count.ToString(CultureInfo.InvariantCulture)).AppendLine("</span></button>");
        if (flowTranscripts.Count > 0)
        {
            sb.Append("        <button type=\"button\" class=\"tab-btn\" data-tab-target=\"sec-flows\" role=\"tab\" aria-selected=\"false\">Flow Chains <span class=\"tab-count\">")
                .Append(flowTranscripts.Count.ToString(CultureInfo.InvariantCulture)).AppendLine("</span></button>");
        }

        sb.AppendLine("      </div>");
        sb.AppendLine("      <div class=\"topbar-actions\">");
        sb.AppendLine("        <button type=\"button\" id=\"theme-toggle\" class=\"icon-btn\" title=\"Toggle Dark/Light Theme\" aria-label=\"Toggle Dark/Light Theme\">&#9790; Theme</button>");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </div>");
        sb.AppendLine("  </nav>");

        sb.AppendLine("  <div class=\"container\">");

        // Executive Hero Section
        sb.AppendLine("    <header class=\"hero\" id=\"sec-overview\">");
        sb.AppendLine("      <div class=\"hero-grid\">");
        sb.AppendLine("        <div class=\"hero-main\">");
        sb.AppendLine("          <div class=\"eyebrow-row\">");
        sb.AppendLine("            <span class=\"eyebrow\">Muonroi SecurityTesting Executive Report</span>");
        sb.Append("            <span class=\"env-pill\">").Append(Encode(environmentName)).AppendLine("</span>");
        sb.AppendLine("          </div>");
        sb.Append("          <h1>").Append(Encode(appName)).AppendLine("</h1>");
        sb.Append("          <p class=\"meta\">Generated <strong>").Append(Encode(timestampUtc))
            .Append("</strong> &middot; Blocking Findings: <strong>")
            .Append(blockingCount.ToString(CultureInfo.InvariantCulture))
            .Append("</strong> &middot; Clean Endpoints: <strong>")
            .Append(cleanEndpointCount.ToString(CultureInfo.InvariantCulture))
            .Append("/")
            .Append(endpoints.Count.ToString(CultureInfo.InvariantCulture))
            .Append(" (").Append(passRatePercent.ToString(CultureInfo.InvariantCulture)).Append("%)</strong>");
        if (coverage.SimulationSeed != 0UL)
        {
            string seedHex = !string.IsNullOrWhiteSpace(coverage.SimulationSeedHex)
                ? coverage.SimulationSeedHex
                : $"0x{coverage.SimulationSeed:X16}";
            sb.Append(" &middot; Simulation Seed: <code data-simulation-seed=\"")
                .Append(Encode(seedHex))
                .Append("\">")
                .Append(Encode(seedHex))
                .Append("</code>");
        }

        sb.AppendLine("</p>");

        // Endpoint Pass-Rate Visual Progress Bar
        sb.AppendLine("          <div class=\"health-bar-wrap\" aria-label=\"Endpoint Pass Rate\">");
        sb.AppendLine("            <div class=\"health-bar-head\">");
        sb.AppendLine("              <span>Endpoint Security Posture</span>");
        sb.Append("              <span>").Append(cleanEndpointCount.ToString(CultureInfo.InvariantCulture))
            .Append(" clean &middot; ").Append(flaggedEndpointCount.ToString(CultureInfo.InvariantCulture))
            .AppendLine(" flagged</span>");
        sb.AppendLine("            </div>");
        sb.AppendLine("            <div class=\"health-bar-track\">");
        sb.Append("              <div class=\"health-bar-fill\" style=\"width:")
            .Append(passRatePercent.ToString(CultureInfo.InvariantCulture)).AppendLine("%\"></div>");
        sb.AppendLine("            </div>");
        sb.AppendLine("          </div>");
        sb.AppendLine("        </div>");

        sb.AppendLine("        <div class=\"hero-badges\">");
        if (hasBlockingFailures)
        {
            sb.Append("          <span class=\"gate-badge gate-fail\" data-gate=\"FAIL\"><span class=\"gate-dot\"></span>GATE: FAIL (")
                .Append(blockingCount.ToString(CultureInfo.InvariantCulture))
                .AppendLine(" blocking)</span>");
        }
        else
        {
            sb.AppendLine("          <span class=\"gate-badge gate-pass\" data-gate=\"PASS\"><span class=\"gate-dot\"></span>GATE: PASS</span>");
        }

        if (!string.IsNullOrWhiteSpace(report.EvidencePackSha256))
        {
            sb.AppendLine("          <div class=\"evidence-badge\" data-evidence-pack=\"sha256\">");
            sb.AppendLine("            <div class=\"evidence-head\">");
            sb.AppendLine("              <span class=\"evidence-label\">SHA-256 Tamper-Evident Evidence Pack</span>");
            sb.Append("              <button type=\"button\" class=\"copy-btn\" data-copy=\"")
                .Append(Encode(report.EvidencePackSha256)).AppendLine("\">Copy SHA-256</button>");
            sb.AppendLine("            </div>");
            sb.Append("            <code class=\"evidence-hash\">").Append(Encode(report.EvidencePackSha256)).AppendLine("</code>");
            if (!string.IsNullOrWhiteSpace(report.EvidencePackFilePath))
            {
                sb.Append("            <span class=\"evidence-path\">").Append(Encode(report.EvidencePackFilePath)).AppendLine("</span>");
            }

            sb.AppendLine("          </div>");
        }

        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </header>");

        // First-page Outbound Network Isolation Banner (shows escapes prominently; claims "nothing left the machine" ONLY when verified).
        IReadOnlyList<SecurityOutboundEscapeRecord> escapedCalls = report.OutboundEscapedCalls ?? [];
        IReadOnlyList<SecurityBlockedOutboundCallRecord> blockedCalls = report.BlockedOutboundExternalCalls ?? [];
        if (escapedCalls.Count > 0)
        {
            sb.AppendLine("    <section class=\"outbound-escape-banner\" role=\"alert\" data-outbound-isolation=\"Escaped\" style=\"margin:16px 0;padding:16px 18px;border-radius:10px;border:2px solid #dc2626;background:#fef2f2;color:#991b1b;\">");
            sb.Append("      <strong>&#9888; OutboundEscaped &mdash; ")
                .Append(Encode(report.OutboundIsolationStatus))
                .Append("</strong> (Blocked by proxy/sandbox: ")
                .Append(blockedCalls.Count.ToString(CultureInfo.InvariantCulture))
                .AppendLine("). Escaping endpoints were skipped in subsequent passes.");
            sb.AppendLine("      <table style=\"width:100%;margin-top:10px;border-collapse:collapse;font-size:13px;\">");
            sb.AppendLine("        <thead><tr><th style=\"text-align:left;padding:6px 8px;border-bottom:1px solid #fecaca;\">Source</th><th style=\"text-align:left;padding:6px 8px;border-bottom:1px solid #fecaca;\">Address</th><th style=\"text-align:left;padding:6px 8px;border-bottom:1px solid #fecaca;\">Transport</th><th style=\"text-align:left;padding:6px 8px;border-bottom:1px solid #fecaca;\">Observed (UTC)</th></tr></thead>");
            sb.AppendLine("        <tbody>");
            foreach (SecurityOutboundEscapeRecord esc in escapedCalls)
            {
                sb.Append("          <tr><td style=\"padding:6px 8px;border-bottom:1px solid #fee2e2;\"><code>")
                    .Append(Encode(esc.Source))
                    .Append("</code></td><td style=\"padding:6px 8px;border-bottom:1px solid #fee2e2;\"><code>")
                    .Append(Encode(esc.Address))
                    .Append("</code></td><td style=\"padding:6px 8px;border-bottom:1px solid #fee2e2;\">")
                    .Append(Encode(esc.Transport))
                    .Append("</td><td style=\"padding:6px 8px;border-bottom:1px solid #fee2e2;\">")
                    .Append(Encode(esc.ObservedAtUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)))
                    .AppendLine("</td></tr>");
            }

            sb.AppendLine("        </tbody>");
            sb.AppendLine("      </table>");
            sb.AppendLine("    </section>");
        }
        else if (report.OutboundIsolationVerified)
        {
            sb.AppendLine("    <div class=\"outbound-isolation-banner\" data-outbound-isolation=\"Verified\" style=\"margin:16px 0;padding:12px 18px;border-radius:10px;border:1px solid #16a34a;background:#f0fdf4;color:#166534;\">");
            sb.Append("      <strong>&#10003; Outbound Network Isolation:</strong> ")
                .Append(Encode(report.OutboundIsolationStatus))
                .Append(" &middot; Blocked external calls: <strong>")
                .Append(blockedCalls.Count.ToString(CultureInfo.InvariantCulture))
                .AppendLine("</strong>.");
            sb.AppendLine("    </div>");
        }
        else
        {
            sb.AppendLine("    <div class=\"outbound-isolation-banner\" data-outbound-isolation=\"Unverified\" style=\"margin:16px 0;padding:12px 18px;border-radius:10px;border:1px solid #d97706;background:#fffbeb;color:#92400e;\">");
            sb.Append("      <strong>&#9432; Outbound Network Isolation:</strong> ")
                .Append(Encode(report.OutboundIsolationStatus))
                .AppendLine(".");
            sb.AppendLine("    </div>");
        }

        if (string.Equals(coverage.FlowCoverageStatus, "InsufficientOwnerCoverage", StringComparison.OrdinalIgnoreCase))
        {
            string reachPct = string.Format(
                CultureInfo.InvariantCulture,
                "{0:0.0}%",
                coverage.AuthenticatedOwnerReachRatio * 100.0);
            string insufficientReason = !string.IsNullOrWhiteSpace(coverage.FlowCoverageInsufficientReason)
                ? coverage.FlowCoverageInsufficientReason
                : $"Owner reached {coverage.AuthenticatedOwnerEndpointsReached}/{coverage.AuthenticatedOwnerEndpointsTotal} ({reachPct}) < 80.0% minimum threshold; flow coverage is insufficient to conclude the application is clean.";

            sb.AppendLine("    <div class=\"coverage-warning-banner\" role=\"alert\" data-flow-coverage-status=\"InsufficientOwnerCoverage\" style=\"margin:16px 0;padding:14px 18px;border-radius:10px;border:1px solid #f59e0b;background:#fffbeb;color:#92400e;\">");
            sb.Append("      <strong>&#9888; Insufficient Owner Flow Coverage (")
                .Append(Encode(coverage.FlowCoverageStatus))
                .Append(" &mdash; ")
                .Append(Encode(reachPct))
                .AppendLine("):</strong> ")
                .Append(Encode(insufficientReason))
                .AppendLine("    </div>");
        }
        else if (string.Equals(coverage.FlowCoverageStatus, "NotMeasured", StringComparison.OrdinalIgnoreCase))
        {
            string notMeasuredReason = !string.IsNullOrWhiteSpace(coverage.FlowCoverageInsufficientReason)
                ? coverage.FlowCoverageInsufficientReason
                : "No authenticated owner endpoints were measured (AuthenticatedOwnerEndpointsTotal == 0); flow coverage cannot be evaluated.";

            sb.AppendLine("    <div class=\"coverage-warning-banner\" role=\"status\" data-flow-coverage-status=\"NotMeasured\" style=\"margin:16px 0;padding:14px 18px;border-radius:10px;border:1px solid #64748b;background:#f8fafc;color:#334155;\">");
            sb.Append("      <strong>&#8505; Owner Flow Coverage Not Measured (")
                .Append(Encode(coverage.FlowCoverageStatus))
                .AppendLine("):</strong> ")
                .Append(Encode(notMeasuredReason))
                .AppendLine("    </div>");
        }

        if (!string.IsNullOrWhiteSpace(coverage.TokenRevocationCoverageWarning))
        {
            sb.AppendLine("    <div class=\"coverage-warning-banner\" role=\"alert\" data-token-revocation-warning=\"true\" style=\"margin:16px 0;padding:14px 18px;border-radius:10px;border:1px solid #f59e0b;background:#fffbeb;color:#92400e;\">");
            sb.Append("      <strong>&#9888; Token Revocation Coverage Warning (C5):</strong> ")
                .Append(Encode(coverage.TokenRevocationCoverageWarning))
                .AppendLine("    </div>");
        }

        // DR-4: Developer Coverage Disclosure Header (OwnerReach denominators, unreached by sub-reason,
        // unsupported personas, fidelity violations, and plain-language safety disclaimer).
        if (coverage.Disclosure is { } disclosure)
        {
            string evalReachPct = string.Format(CultureInfo.InvariantCulture, "{0:0.0}%", disclosure.OwnerReach * 100.0);
            string probedReachPct = string.Format(CultureInfo.InvariantCulture, "{0:0.0}%", disclosure.PhaseProbedOwnerReach * 100.0);
            string graphReachPct = string.Format(CultureInfo.InvariantCulture, "{0:0.0}%", disclosure.GraphOwnerReach * 100.0);

            sb.AppendLine("    <section class=\"coverage-disclosure-banner\" id=\"sec-coverage-disclosure\" data-coverage-disclosure=\"true\" style=\"margin:16px 0;padding:16px 18px;border-radius:10px;border:1px solid #3b82f6;background:#eff6ff;color:#1e3a8a;\">");
            sb.AppendLine("      <div style=\"font-weight:700;margin-bottom:6px;\">&#128202; Scan Coverage Disclosure</div>");
            sb.Append("      <p style=\"margin:0 0 8px 0;font-weight:600;\" data-coverage-plain-summary=\"true\">")
                .Append(Encode(disclosure.PlainSummary))
                .AppendLine("</p>");
            sb.Append("      <div style=\"font-size:13px;line-height:1.6;\">")
                .Append("<strong>OwnerReach:</strong> ")
                .Append(Encode(evalReachPct))
                .Append(" (")
                .Append(disclosure.OwnerEndpointsReached.ToString(CultureInfo.InvariantCulture))
                .Append('/')
                .Append(disclosure.OwnerEndpointsEvaluatedTotal.ToString(CultureInfo.InvariantCulture))
                .Append(" evaluated) &middot; Phase-probed: ")
                .Append(Encode(probedReachPct))
                .Append(" (")
                .Append(disclosure.PhaseProbedEndpointsTotal.ToString(CultureInfo.InvariantCulture))
                .Append(") &middot; Graph non-public: ")
                .Append(Encode(graphReachPct))
                .Append(" (")
                .Append(disclosure.GraphNonPublicEndpointsTotal.ToString(CultureInfo.InvariantCulture))
                .Append(")<br />");

            if (disclosure.UnreachedEndpointsByReason.Count > 0)
            {
                string reasonsText = string.Join(
                    ", ",
                    disclosure.UnreachedEndpointsByReason
                        .OrderByDescending(static kvp => kvp.Value)
                        .Select(static kvp => $"{kvp.Key}={kvp.Value}"));
                sb.Append("<strong>Unreached by reason:</strong> ").Append(Encode(reasonsText)).Append("<br />");
            }

            if (disclosure.UnsupportedPersonas.Count > 0)
            {
                sb.Append("<strong>Unsupported personas:</strong> ")
                    .Append(Encode(string.Join(", ", disclosure.UnsupportedPersonas)))
                    .Append("<br />");
            }

            sb.Append("<strong>Fidelity violations:</strong> ")
                .Append(disclosure.FidelityViolations.Count.ToString(CultureInfo.InvariantCulture));
            if (disclosure.FidelityViolations.Count > 0)
            {
                string violList = string.Join(
                    "; ",
                    disclosure.FidelityViolations.Take(10).Select(static v => $"{v.PackageOrAssembly} ({v.AppPinnedVersion}->{v.LoadedVersion})"));
                sb.Append(" [").Append(Encode(violList)).Append(']');
            }

            sb.AppendLine("</div>");
            sb.AppendLine("    </section>");
        }

        // Developer Quick-Start Guide (Collapsible)
        sb.AppendLine("    <details class=\"dev-guide\">");
        sb.AppendLine("      <summary class=\"dev-guide-summary\">&#128214; Developer Guide: How to Read This Report &amp; Reproduce Findings</summary>");
        sb.AppendLine("      <div class=\"dev-guide-body\">");
        sb.AppendLine("        <div class=\"guide-col\">");
        sb.AppendLine("          <h3>1. Triage Priority</h3>");
        sb.AppendLine("          <p>Start with <strong>Critical</strong> and <strong>High</strong> findings marked <span class=\"pill status-blocking\">Blocking</span>. Use the severity cards or rule dropdown to focus on one vulnerability class at a time.</p>");
        sb.AppendLine("        </div>");
        sb.AppendLine("        <div class=\"guide-col\">");
        sb.AppendLine("          <h3>2. Reproduce in 1 Click</h3>");
        sb.AppendLine("          <p>Every finding card includes the exact <strong>Test Case (<code>curl</code> &amp; <code>.http</code>)</strong> that the engine fired, including persona/auth context and payload. Replace <code>http://localhost:5000</code> and token placeholders with your local dev instance and run.</p>");
        sb.AppendLine("        </div>");
        sb.AppendLine("        <div class=\"guide-col\">");
        sb.AppendLine("          <h3>3. Fix &amp; Re-Verify</h3>");
        sb.AppendLine("          <p>Read the <strong>Why It Matters &amp; How to Fix</strong> callout inside each card, apply the guard at the cited <code>Location</code>, and re-run <code>dotnet test</code> to confirm the finding disappears.</p>");
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </details>");

        // 8-Axis Security Coverage KPI Cards
        sb.AppendLine("    <section class=\"section\" aria-label=\"Coverage KPIs\">");
        sb.AppendLine("      <div class=\"section-head\">");
        sb.AppendLine("        <h2>8-Axis Security Coverage</h2>");
        sb.AppendLine("        <span class=\"section-sub\">Static anatomy, boundary fuzzing, 7-persona RBAC/BOLA, IAST sinks, business-logic &amp; combinatorial flows</span>");
        sb.AppendLine("      </div>");
        sb.AppendLine("      <div class=\"kpi-grid\">");
        AppendKpiCard(sb, "Total Endpoints", coverage.TotalEndpoints, "kpi-accent-indigo", "Discovered API surface");
        AppendKpiCard(sb, "Boundary Mutations", coverage.BoundaryMutationsExecuted, "kpi-accent-blue", "Single & pairwise inputs");
        AppendKpiCard(sb, "Persona Probes", coverage.PersonaProbesExecuted, "kpi-accent-violet", "Auth, BOLA & BFLA checks");
        AppendKpiCard(sb, "IAST Probes", coverage.IastProbesExecuted, "kpi-accent-cyan", "SQL, SSRF, Log & Upload");
        AppendKpiCard(sb, "Business-Logic Probes", coverage.BusinessLogicProbesExecuted, "kpi-accent-amber", "Packs, IL & coverage fuzz");
        string flowChainSubtitle = string.Format(
            CultureInfo.InvariantCulture,
            "Attempted {0} · Completed {1} · Evaluated {2}",
            coverage.SimulationFlowChainsAttempted,
            coverage.SimulationFlowChainsCompleted,
            coverage.SimulationFlowChainsEvaluated);
        if (coverage.SimulationMaxRequests > 0 || coverage.BudgetExhaustedChainsCount > 0)
        {
            flowChainSubtitle = string.Format(
                CultureInfo.InvariantCulture,
                "{0} · Requests used: {1} / {2} · Budget-exhausted chains: {3}",
                flowChainSubtitle,
                coverage.SimulationRequestsUsed,
                coverage.SimulationMaxRequests,
                coverage.BudgetExhaustedChainsCount);
        }

        AppendKpiCard(sb, "Combinatorial Flow Chains", coverage.SimulationFlowChainsExecuted, "kpi-accent-teal", flowChainSubtitle);
        AppendKpiCard(
            sb,
            "Shrunk Flow Transcripts",
            flowTranscripts.Count,
            flowTranscripts.Count > 0 ? "kpi-danger" : "kpi-success",
            "Minimal attack reproducers");
        AppendKpiCard(
            sb,
            "Unhandled 5xx",
            coverage.UnhandledServerErrors,
            coverage.UnhandledServerErrors > 0 ? "kpi-danger" : "kpi-success",
            "Runtime stability faults");
        if (coverage.AuthenticatedOwnerEndpointsTotal > 0)
        {
            string ownerReachLabel = string.Format(
                CultureInfo.InvariantCulture,
                "{0}/{1} ({2:0.0}%) · {3}",
                coverage.AuthenticatedOwnerEndpointsReached,
                coverage.AuthenticatedOwnerEndpointsTotal,
                coverage.AuthenticatedOwnerReachRatio * 100.0,
                coverage.FlowCoverageStatus);
            AppendKpiCard(
                sb,
                "Owner Reach %",
                (int)Math.Round(coverage.AuthenticatedOwnerReachRatio * 100.0, MidpointRounding.AwayFromZero),
                string.Equals(coverage.FlowCoverageStatus, "InsufficientOwnerCoverage", StringComparison.OrdinalIgnoreCase)
                    ? "kpi-danger"
                    : "kpi-success",
                ownerReachLabel);
            string noOverrideLabel = string.Format(
                CultureInfo.InvariantCulture,
                "{0}/{1} ({2:0.0}%) without overrides · {3} using overrides",
                coverage.AuthenticatedOwnerEndpointsReachedWithoutOverrides,
                coverage.AuthenticatedOwnerEndpointsTotal,
                coverage.AuthenticatedOwnerReachRatioWithoutOverrides * 100.0,
                coverage.AuthenticatedOwnerEndpointsUsingOverrides);
            AppendKpiCard(
                sb,
                "Owner Reach (No Overrides) %",
                (int)Math.Round(coverage.AuthenticatedOwnerReachRatioWithoutOverrides * 100.0, MidpointRounding.AwayFromZero),
                coverage.AuthenticatedOwnerReachRatioWithoutOverrides < 0.80
                    ? "kpi-accent-amber"
                    : "kpi-success",
                noOverrideLabel);
        }
        else if (string.Equals(coverage.FlowCoverageStatus, "NotMeasured", StringComparison.OrdinalIgnoreCase))
        {
            AppendKpiCard(
                sb,
                "Owner Reach %",
                0,
                "kpi-accent-amber",
                "0/0 · NotMeasured");
        }

        sb.AppendLine("      </div>");
        sb.AppendLine("    </section>");

        // Persona Operational Health (Preflight & Runtime)
        if (coverage.PersonaOperationalStatuses is { Count: > 0 })
        {
            int operationalCount = coverage.PersonaOperationalStatuses.Count(static p => p.IsOperational);
            int nonOperationalCount = coverage.PersonaOperationalStatuses.Count - operationalCount;

            sb.AppendLine("    <section class=\"section\" id=\"sec-persona-health\" aria-label=\"Persona Operational Health\">");
            sb.AppendLine("      <div class=\"section-head\">");
            sb.AppendLine("        <h2>Persona Operational Health (Preflight &amp; Runtime)</h2>");
            sb.Append("        <span class=\"section-sub\">")
                .Append(operationalCount.ToString(CultureInfo.InvariantCulture))
                .Append(" operational &middot; ")
                .Append(nonOperationalCount.ToString(CultureInfo.InvariantCulture))
                .AppendLine(" non-operational</span>");
            sb.AppendLine("      </div>");
            sb.AppendLine("      <div class=\"table-wrap\">");
            sb.AppendLine("        <table id=\"persona-operational-health-table\">");
            sb.AppendLine("          <thead>");
            sb.AppendLine("            <tr>");
            sb.AppendLine("              <th>Persona</th>");
            sb.AppendLine("              <th>Status</th>");
            sb.AppendLine("              <th>Probe Endpoint</th>");
            sb.AppendLine("              <th>HTTP Status</th>");
            sb.AppendLine("              <th>Reason</th>");
            sb.AppendLine("              <th>Warning</th>");
            sb.AppendLine("            </tr>");
            sb.AppendLine("          </thead>");
            sb.AppendLine("          <tbody>");
            foreach (SecurityPersonaOperationalStatusRecord personaStatus in coverage.PersonaOperationalStatuses)
            {
                bool hasWarning = !string.IsNullOrWhiteSpace(personaStatus.Warning);
                string badgeCss = !personaStatus.IsOperational
                    ? "sev-critical"
                    : hasWarning
                        ? "sev-medium"
                        : "pill-pass";
                string badgeText = !personaStatus.IsOperational
                    ? "NOT OPERATIONAL"
                    : hasWarning
                        ? "Warning"
                        : "Operational";
                string probeEndpointText = !string.IsNullOrWhiteSpace(personaStatus.ProbeEndpointId)
                    ? personaStatus.ProbeEndpointId
                    : "-";
                string httpStatusText = personaStatus.ObservedStatusCode > 0
                    ? personaStatus.ObservedStatusCode.ToString(CultureInfo.InvariantCulture)
                    : "-";
                List<string> reasonParts = [];
                if (!string.IsNullOrWhiteSpace(personaStatus.Reason))
                {
                    reasonParts.Add(personaStatus.Reason);
                }

                if (personaStatus.OnlyReceived401AcrossRun)
                {
                    reasonParts.Add("OnlyReceived401AcrossRun=true");
                }

                if (personaStatus.FailedMidRun)
                {
                    reasonParts.Add("FailedMidRun=true");
                }

                string reasonText = reasonParts.Count > 0 ? string.Join(" · ", reasonParts) : "-";
                string warningText = hasWarning ? (personaStatus.Warning ?? "-") : "-";

                sb.Append("            <tr data-persona=\"")
                    .Append(Encode(personaStatus.Persona))
                    .Append("\" data-persona-operational=\"")
                    .Append(personaStatus.IsOperational ? "true" : "false")
                    .AppendLine("\">");
                sb.Append("              <td><strong>").Append(Encode(personaStatus.Persona)).AppendLine("</strong></td>");
                sb.Append("              <td><span class=\"pill ").Append(badgeCss).Append("\">")
                    .Append(Encode(badgeText)).AppendLine("</span></td>");
                sb.Append("              <td><code class=\"route-code\">").Append(Encode(probeEndpointText)).AppendLine("</code></td>");
                sb.Append("              <td><code>").Append(Encode(httpStatusText)).AppendLine("</code></td>");
                sb.Append("              <td>").Append(Encode(reasonText)).AppendLine("</td>");
                sb.Append("              <td>").Append(Encode(warningText)).AppendLine("</td>");
                sb.AppendLine("            </tr>");
            }

            sb.AppendLine("          </tbody>");
            sb.AppendLine("        </table>");
            sb.AppendLine("      </div>");
            sb.AppendLine("    </section>");
        }

        // Persona × Endpoint Capability Matrix (Scoped per-(Persona, EndpointId) own-record self-control verification)
        IReadOnlyList<SecurityPersonaResourceCapabilityRecord>? endpointCapabilities =
            coverage.PersonaEndpointCapabilities is { Count: > 0 }
                ? coverage.PersonaEndpointCapabilities
                : coverage.PersonaResourceCapabilities;
        if (endpointCapabilities is { Count: > 0 })
        {
            int capableCount = endpointCapabilities.Count(static c => c.IsCapable);
            int unprovenCount = endpointCapabilities.Count - capableCount;

            sb.AppendLine("    <section class=\"section\" id=\"sec-persona-capabilities\" aria-label=\"Persona Endpoint Capability Matrix\">");
            sb.AppendLine("      <div class=\"section-head\">");
            sb.AppendLine("        <h2>Persona &times; Endpoint Capability Matrix</h2>");
            sb.Append("        <span class=\"section-sub\">")
                .Append(capableCount.ToString(CultureInfo.InvariantCulture))
                .Append(" capable &middot; ")
                .Append(unprovenCount.ToString(CultureInfo.InvariantCulture))
                .AppendLine(" unproven</span>");
            sb.AppendLine("      </div>");
            sb.AppendLine("      <div class=\"table-wrap\">");
            sb.AppendLine("        <table id=\"persona-resource-capability-table\">");
            sb.AppendLine("          <thead>");
            sb.AppendLine("            <tr>");
            sb.AppendLine("              <th>Persona</th>");
            sb.AppendLine("              <th>Endpoint</th>");
            sb.AppendLine("              <th>Resource Family</th>");
            sb.AppendLine("              <th>Capability</th>");
            sb.AppendLine("              <th>Scope</th>");
            sb.AppendLine("              <th>Probe Endpoint</th>");
            sb.AppendLine("              <th>HTTP Status</th>");
            sb.AppendLine("              <th>Tenant Scope Proof</th>");
            sb.AppendLine("              <th>Reason</th>");
            sb.AppendLine("            </tr>");
            sb.AppendLine("          </thead>");
            sb.AppendLine("          <tbody>");
            foreach (SecurityPersonaResourceCapabilityRecord cap in endpointCapabilities)
            {
                string capBadgeCss = cap.IsCapable ? "pill-pass" : "sev-critical";
                string capBadgeText = cap.IsCapable ? "Capable" : "UNPROVEN";
                string endpointText = !string.IsNullOrWhiteSpace(cap.EndpointId)
                    ? cap.EndpointId
                    : (!string.IsNullOrWhiteSpace(cap.ProbeEndpoint) ? cap.ProbeEndpoint : "-");
                string probeEndpointText = !string.IsNullOrWhiteSpace(cap.ProbeEndpoint)
                    ? cap.ProbeEndpoint
                    : "-";
                string httpStatusText = cap.ObservedStatusCode > 0
                    ? cap.ObservedStatusCode.ToString(CultureInfo.InvariantCulture)
                    : "-";
                string tenantProofText = !string.IsNullOrWhiteSpace(cap.TenantScopeProof)
                    ? cap.TenantScopeProof
                    : "None";
                string reasonText = !string.IsNullOrWhiteSpace(cap.Reason)
                    ? (!string.IsNullOrWhiteSpace(cap.SelfControlRejection)
                        ? $"{cap.Reason} ({cap.SelfControlRejection})"
                        : cap.Reason)
                    : "-";

                sb.Append("            <tr data-persona=\"")
                    .Append(Encode(cap.Persona))
                    .Append("\" data-endpoint-id=\"")
                    .Append(Encode(cap.EndpointId))
                    .Append("\" data-resource-family=\"")
                    .Append(Encode(cap.ResourceFamily))
                    .Append("\" data-capable=\"")
                    .Append(cap.IsCapable ? "true" : "false")
                    .AppendLine("\">");
                sb.Append("              <td><strong>").Append(Encode(cap.Persona)).AppendLine("</strong></td>");
                sb.Append("              <td><code class=\"route-code\">").Append(Encode(endpointText)).AppendLine("</code></td>");
                sb.Append("              <td><code>").Append(Encode(cap.ResourceFamily)).AppendLine("</code></td>");
                sb.Append("              <td><span class=\"pill ").Append(capBadgeCss).Append("\">")
                    .Append(Encode(capBadgeText)).AppendLine("</span></td>");
                sb.Append("              <td>").Append(Encode(cap.Scope)).AppendLine("</td>");
                sb.Append("              <td><code class=\"route-code\">").Append(Encode(probeEndpointText)).AppendLine("</code></td>");
                sb.Append("              <td><code>").Append(Encode(httpStatusText)).AppendLine("</code></td>");
                sb.Append("              <td><code>").Append(Encode(tenantProofText)).AppendLine("</code></td>");
                sb.Append("              <td>").Append(Encode(reasonText)).AppendLine("</td>");
                sb.AppendLine("            </tr>");
            }

            sb.AppendLine("          </tbody>");
            sb.AppendLine("        </table>");
            sb.AppendLine("      </div>");
            sb.AppendLine("    </section>");
        }

        // Endpoints Not Verified for Ownership (Rule 7: all attempted attacker personas failed self-control or were non-operational)
        if (coverage.OwnershipUnverifiedEndpoints is { Count: > 0 })
        {
            sb.AppendLine("    <section class=\"section\" id=\"sec-ownership-unverified\" aria-label=\"Endpoints Not Verified for Ownership\">");
            sb.AppendLine("      <div class=\"section-head\">");
            sb.AppendLine("        <h2>Endpoints Not Verified for Ownership</h2>");
            sb.Append("        <span class=\"section-sub\">")
                .Append(coverage.OwnershipUnverifiedEndpoints.Count.ToString(CultureInfo.InvariantCulture))
                .AppendLine(" endpoint(s) had zero attacker personas prove capability on the endpoint</span>");
            sb.AppendLine("      </div>");
            sb.AppendLine("      <div class=\"table-wrap\">");
            sb.AppendLine("        <table id=\"ownership-unverified-endpoints-table\">");
            sb.AppendLine("          <thead>");
            sb.AppendLine("            <tr>");
            sb.AppendLine("              <th>Endpoint</th>");
            sb.AppendLine("              <th>Status</th>");
            sb.AppendLine("              <th>Detail</th>");
            sb.AppendLine("            </tr>");
            sb.AppendLine("          </thead>");
            sb.AppendLine("          <tbody>");
            foreach (string unverifiedEndpoint in coverage.OwnershipUnverifiedEndpoints)
            {
                sb.Append("            <tr data-ownership-unverified-endpoint=\"")
                    .Append(Encode(unverifiedEndpoint))
                    .AppendLine("\">");
                sb.Append("              <td><code class=\"route-code\">").Append(Encode(unverifiedEndpoint)).AppendLine("</code></td>");
                sb.AppendLine("              <td><span class=\"pill sev-high\">NOT VERIFIED</span></td>");
                sb.AppendLine("              <td>No attacker persona proved same-endpoint own-record capability or triggered a confirmed violation; ownership enforcement remains unverified.</td>");
                sb.AppendLine("            </tr>");
            }

            sb.AppendLine("          </tbody>");
            sb.AppendLine("        </table>");
            sb.AppendLine("      </div>");
            sb.AppendLine("    </section>");
        }

        // Severity Distribution Summary (interactive quick filters + stacked bar)
        sb.AppendLine("    <section class=\"section\" aria-label=\"Severity Distribution\">");
        sb.AppendLine("      <div class=\"section-head\">");
        sb.AppendLine("        <h2>Severity Distribution</h2>");
        sb.AppendLine("        <span class=\"section-sub\">Click any severity card to filter Detailed Findings</span>");
        sb.AppendLine("      </div>");

        int totalSev = Math.Max(1, criticalCount + highCount + mediumCount + lowCount + infoCount);
        if (findings.Count > 0)
        {
            sb.AppendLine("      <div class=\"sev-stacked-bar\" role=\"img\" aria-label=\"Severity proportions\">");
            AppendStackedSegment(sb, "bar-crit", criticalCount, totalSev, "Critical");
            AppendStackedSegment(sb, "bar-high", highCount, totalSev, "High");
            AppendStackedSegment(sb, "bar-med", mediumCount, totalSev, "Medium");
            AppendStackedSegment(sb, "bar-low", lowCount, totalSev, "Low");
            AppendStackedSegment(sb, "bar-info", infoCount, totalSev, "Info");
            sb.AppendLine("      </div>");
        }

        sb.AppendLine("      <div class=\"severity-strip\">");
        AppendSeveritySummaryPill(sb, "Critical", criticalCount, "sev-critical", "Critical");
        AppendSeveritySummaryPill(sb, "High", highCount, "sev-high", "High");
        AppendSeveritySummaryPill(sb, "Medium", mediumCount, "sev-medium", "Medium");
        AppendSeveritySummaryPill(sb, "Low", lowCount, "sev-low", "Low");
        AppendSeveritySummaryPill(sb, "Info", infoCount, "sev-info", "Info");
        AppendSeveritySummaryPill(sb, "Baseline-Suppressed", suppressedCount, "status-suppressed", "STATUS:Suppressed");
        AppendSeveritySummaryPill(sb, "Behavioral-Verified", behavioralVerifiedCount, "status-verified", "STATUS:Behavioral-Verified");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </section>");

        // Detailed Findings Explorer (Grouped by Rule — clean, filterable, searchable)
        sb.AppendLine("    <section class=\"section\" id=\"sec-findings\" aria-label=\"Detailed Findings\">");
        sb.AppendLine("      <div class=\"section-head\">");
        sb.AppendLine("        <h2>Detailed Findings</h2>");
        sb.Append("        <span class=\"section-sub\" id=\"findings-counter\">Showing ")
            .Append(orderedFindings.Count.ToString(CultureInfo.InvariantCulture))
            .Append(" of ")
            .Append(orderedFindings.Count.ToString(CultureInfo.InvariantCulture))
            .AppendLine(" findings</span>");
        sb.AppendLine("      </div>");

        // Filter Toolbar
        sb.AppendLine("      <div class=\"toolbar\">");
        sb.AppendLine("        <div class=\"search-box\">");
        sb.AppendLine("          <input type=\"search\" id=\"finding-search\" placeholder=\"Search rule, endpoint, CWE, message, or evidence...\" aria-label=\"Search findings\" />");
        sb.AppendLine("        </div>");
        sb.AppendLine("        <div class=\"filter-controls\">");
        sb.AppendLine("          <select id=\"severity-filter\" aria-label=\"Filter by severity\">");
        sb.AppendLine("            <option value=\"ALL\">All Severities</option>");
        sb.AppendLine("            <option value=\"Critical\">Critical</option>");
        sb.AppendLine("            <option value=\"High\">High</option>");
        sb.AppendLine("            <option value=\"Medium\">Medium</option>");
        sb.AppendLine("            <option value=\"Low\">Low</option>");
        sb.AppendLine("            <option value=\"Info\">Info</option>");
        sb.AppendLine("          </select>");
        sb.AppendLine("          <select id=\"rule-filter\" aria-label=\"Filter by rule\">");
        sb.AppendLine("            <option value=\"ALL\">All Rules</option>");
        foreach (var group in ruleGroups)
        {
            sb.Append("            <option value=\"").Append(Encode(group.RuleId)).Append("\">")
                .Append(Encode(group.RuleId)).Append(" (")
                .Append(group.Items.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(")</option>");
        }

        sb.AppendLine("          </select>");
        sb.AppendLine("          <select id=\"status-filter\" aria-label=\"Filter by status\">");
        sb.AppendLine("            <option value=\"ALL\">All Statuses</option>");
        sb.AppendLine("            <option value=\"Blocking\">Blocking</option>");
        sb.AppendLine("            <option value=\"Behavioral-Verified\">Behavioral-Verified</option>");
        sb.AppendLine("            <option value=\"Suppressed\">Suppressed</option>");
        sb.AppendLine("          </select>");
        sb.AppendLine("          <button type=\"button\" id=\"reset-filters\" class=\"ghost-btn\">Reset</button>");
        sb.AppendLine("          <button type=\"button\" id=\"toggle-expand-all\" class=\"ghost-btn\">Expand / Collapse All</button>");
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");

        if (orderedFindings.Count == 0)
        {
            sb.AppendLine("      <div class=\"empty-state\">");
            sb.AppendLine("        <div class=\"empty-icon\">&#9989;</div>");
            sb.AppendLine("        <h3>No security findings detected.</h3>");
            sb.AppendLine("        <p>All static policy rules, runtime persona probes, IAST sinks, and flow checks passed cleanly.</p>");
            sb.AppendLine("      </div>");
        }
        else
        {
            void RenderRuleGroup(
                string groupRuleId,
                MSecurityFindingCategory groupCategory,
                MSecuritySeverity groupMaxSeverity,
                int groupBlockingCount,
                string groupTaxonomy,
                List<MSecurityFinding> groupItems,
                bool openByDefault)
            {
                string sevCss = GetSeverityCssClass(groupMaxSeverity);

                sb.Append("        <details class=\"rule-group\" data-rule-group=\"")
                    .Append(Encode(groupRuleId))
                    .Append("\" data-category=\"")
                    .Append(Encode(groupCategory.ToString()))
                    .Append(openByDefault ? "\" open>" : "\">")
                    .AppendLine();
                sb.AppendLine("          <summary class=\"rule-group-summary\">");
                sb.AppendLine("            <div class=\"rule-group-left\">");
                sb.Append("              <span class=\"pill ").Append(sevCss).Append("\">")
                    .Append(Encode(groupMaxSeverity.ToString())).AppendLine("</span>");
                sb.Append("              <span class=\"taxonomy-chip\" data-category-badge=\"")
                    .Append(Encode(groupCategory.ToString()))
                    .Append("\">")
                    .Append(Encode(groupCategory.ToString()))
                    .AppendLine("</span>");
                sb.Append("              <code class=\"rule-code\">").Append(Encode(groupRuleId)).AppendLine("</code>");
                sb.Append("              <span class=\"taxonomy-chip\">").Append(Encode(groupTaxonomy)).AppendLine("</span>");
                sb.AppendLine("            </div>");
                sb.AppendLine("            <div class=\"rule-group-right\">");
                if (groupBlockingCount > 0)
                {
                    sb.Append("              <span class=\"pill status-blocking\">")
                        .Append(groupBlockingCount.ToString(CultureInfo.InvariantCulture))
                        .AppendLine(" blocking</span>");
                }

                sb.Append("              <span class=\"group-count\" data-group-count>")
                    .Append(groupItems.Count.ToString(CultureInfo.InvariantCulture))
                    .AppendLine(" findings</span>");
                sb.AppendLine("              <span class=\"chevron\" aria-hidden=\"true\">&#9662;</span>");
                sb.AppendLine("            </div>");
                sb.AppendLine("          </summary>");
                sb.AppendLine("          <div class=\"finding-list\">");

                foreach (MSecurityFinding finding in groupItems)
                {
                    string taxonomy = FormatTaxonomy(finding);
                    string location = FormatLocation(finding);
                    string evidence = string.IsNullOrWhiteSpace(finding.Evidence) ? "-" : finding.Evidence;
                    string statusLabel = GetStatusLabel(finding);
                    string statusCss = GetStatusCssClass(finding);
                    string severityCss = GetSeverityCssClass(finding.Severity);
                    (string verb, string routePart) = SplitEndpointVerb(finding.EndpointId);
                    string methodCss = GetMethodCssClass(verb);
                    string searchBlob = $"{finding.RuleId} {finding.Category} {finding.Severity} {taxonomy} {finding.EndpointId} {location} {finding.Message} {evidence} {statusLabel}";

                    sb.Append("            <article class=\"finding-card\" data-severity=\"")
                        .Append(Encode(finding.Severity.ToString()))
                        .Append("\" data-category=\"")
                        .Append(Encode(finding.Category.ToString()))
                        .Append("\" data-dev-view-included=\"")
                        .Append(finding.IsDevViewIncluded ? "true" : "false")
                        .Append(string.IsNullOrWhiteSpace(finding.DevViewExclusionReason)
                            ? string.Empty
                            : $"\" data-dev-view-exclusion-reason=\"{Encode(finding.DevViewExclusionReason)}")
                        .Append("\" data-rule=\"")
                        .Append(Encode(finding.RuleId))
                        .Append("\" data-status=\"")
                        .Append(Encode(statusLabel))
                        .Append("\" data-search=\"")
                        .Append(Encode(searchBlob.ToLowerInvariant()))
                        .AppendLine("\">");

                    sb.AppendLine("              <div class=\"finding-head\">");
                    sb.AppendLine("                <div class=\"finding-title-row\">");
                    sb.Append("                  <span class=\"pill ").Append(severityCss).Append("\">")
                        .Append(Encode(finding.Severity.ToString())).AppendLine("</span>");
                    sb.Append("                  <code class=\"rule-mini\">").Append(Encode(finding.RuleId)).AppendLine("</code>");
                    if (!string.IsNullOrEmpty(verb))
                    {
                        sb.Append("                  <span class=\"method-badge ").Append(methodCss).Append("\">")
                            .Append(Encode(verb)).AppendLine("</span>");
                        sb.Append("                  <code class=\"endpoint-path\">").Append(Encode(routePart)).AppendLine("</code>");
                    }
                    else
                    {
                        sb.Append("                  <code class=\"endpoint-path\">").Append(Encode(finding.EndpointId)).AppendLine("</code>");
                    }

                    sb.AppendLine("                </div>");
                    sb.AppendLine("                <div class=\"finding-meta-pills\">");
                    sb.Append("                  <span class=\"taxonomy\">").Append(Encode(taxonomy)).AppendLine("</span>");
                    sb.Append("                  <span class=\"pill ").Append(statusCss).Append("\">")
                        .Append(Encode(statusLabel)).AppendLine("</span>");
                    if (!string.IsNullOrWhiteSpace(finding.DevViewExclusionReason))
                    {
                        sb.Append("                  <span class=\"taxonomy-chip\" data-exclusion-reason=\"")
                            .Append(Encode(finding.DevViewExclusionReason))
                            .Append("\">Excluded: ")
                            .Append(Encode(finding.DevViewExclusionReason))
                            .AppendLine("</span>");
                    }

                    sb.AppendLine("                </div>");
                    sb.AppendLine("              </div>");

                    sb.Append("              <p class=\"finding-msg\">").Append(Encode(finding.Message)).AppendLine("</p>");

                    sb.AppendLine("              <div class=\"finding-details-row\">");
                    sb.Append("                <span class=\"detail-chip\"><strong>Location:</strong> <code>")
                        .Append(Encode(location)).AppendLine("</code></span>");
                    sb.AppendLine("              </div>");

                    (string whyItMatters, string howToFix) = GetDeveloperGuidance(finding.RuleId, finding.Message);
                    sb.AppendLine("              <div class=\"guidance-box\">");
                    sb.Append("                <div><strong>Why it matters:</strong> ").Append(Encode(whyItMatters)).AppendLine("</div>");
                    sb.Append("                <div><strong>How to fix:</strong> ").Append(Encode(howToFix)).AppendLine("</div>");
                    sb.AppendLine("              </div>");

                    SecurityFindingReproducerWriter.ReproducerCardModel repro = reproducerWriter.BuildSingleFindingReproducer(
                        report,
                        finding,
                        endpointsById);

                    sb.AppendLine("              <details class=\"repro-box\" open>");
                    sb.Append("                <summary>Test Case Used to Trigger &mdash; Persona: <span class=\"persona-inline\">")
                        .Append(Encode(repro.PersonaLabel)).AppendLine("</span></summary>");
                    sb.AppendLine("                <div class=\"repro-body\">");
                    sb.AppendLine("                  <div class=\"repro-tabs\">");
                    sb.AppendLine("                    <button type=\"button\" class=\"repro-tab active\" data-repro-mode=\"curl\">curl (Terminal)</button>");
                    sb.AppendLine("                    <button type=\"button\" class=\"repro-tab\" data-repro-mode=\"http\">.http (VS Code / Rider)</button>");
                    sb.Append("                    <button type=\"button\" class=\"copy-btn repro-copy\" data-copy=\"")
                        .Append(Encode(repro.CurlCommand)).AppendLine("\">Copy curl</button>");
                    sb.Append("                    <button type=\"button\" class=\"copy-btn repro-copy hidden\" data-copy=\"")
                        .Append(Encode(repro.HttpRequest)).AppendLine("\">Copy .http</button>");
                    sb.AppendLine("                  </div>");
                    sb.Append("                  <pre class=\"repro-code\" data-repro-pane=\"curl\"><code>")
                        .Append(Encode(repro.CurlCommand)).AppendLine("</code></pre>");
                    sb.Append("                  <pre class=\"repro-code hidden\" data-repro-pane=\"http\"><code>")
                        .Append(Encode(repro.HttpRequest)).AppendLine("</code></pre>");
                    sb.AppendLine("                </div>");
                    sb.AppendLine("              </details>");

                    if (!string.Equals(evidence, "-", StringComparison.Ordinal))
                    {
                        sb.AppendLine("              <details class=\"evidence-box\">");
                        sb.AppendLine("                <summary>View Raw Forensic Evidence</summary>");
                        sb.AppendLine("                <div class=\"evidence-pre-wrap\">");
                        sb.Append("                  <button type=\"button\" class=\"copy-btn copy-inline\" data-copy=\"")
                            .Append(Encode(evidence)).AppendLine("\">Copy</button>");
                        sb.Append("                  <pre><code>").Append(Encode(evidence)).AppendLine("</code></pre>");
                        sb.AppendLine("                </div>");
                        sb.AppendLine("              </details>");
                    }

                    sb.AppendLine("            </article>");
                }

                sb.AppendLine("          </div>");
                sb.AppendLine("        </details>");
            }

            // DR-5 Default Developer View: Actionable Security Findings first.
            sb.AppendLine("      <div class=\"rule-groups\" id=\"rule-groups-container\" data-dev-view=\"security\">");
            if (securityRuleGroups.Count == 0)
            {
                sb.AppendLine("        <div class=\"empty-state\" style=\"padding:18px;\">");
                sb.AppendLine("          <h3>No actionable Security findings in the default developer view.</h3>");
                sb.AppendLine("        </div>");
            }
            else
            {
                int secIdx = 0;
                foreach (var group in securityRuleGroups)
                {
                    bool openByDefault = secIdx < 3 || group.MaxSeverity is MSecuritySeverity.Critical or MSecuritySeverity.High;
                    secIdx++;
                    RenderRuleGroup(group.RuleId, group.Category, group.MaxSeverity, group.BlockingCount, group.Taxonomy, group.Items, openByDefault);
                }
            }

            sb.AppendLine("      </div>");

            // DR-5 & DR-10 Secondary Section: Resilience, Hygiene, and auditable excluded findings collapsed separately.
            if (nonSecurityRuleGroups.Count > 0)
            {
                int resCount = nonSecurityRuleGroups.Where(static g => g.Category == MSecurityFindingCategory.Resilience).Sum(static g => g.Items.Count);
                int hygCount = nonSecurityRuleGroups.Where(static g => g.Category == MSecurityFindingCategory.Hygiene).Sum(static g => g.Items.Count);
                int exclSecCount = nonSecurityRuleGroups.Where(static g => g.Category == MSecurityFindingCategory.Security).Sum(static g => g.Items.Count);
                sb.AppendLine("      <details class=\"resilience-hygiene-section\" id=\"sec-resilience-hygiene\" data-dev-view=\"resilience-hygiene\" style=\"margin-top:20px;border:1px solid #cbd5e1;border-radius:10px;padding:12px 16px;\">");
                sb.Append("        <summary style=\"cursor:pointer;font-weight:700;\">&#128295; Resilience, Hygiene &amp; Excluded Findings (")
                    .Append(resCount.ToString(CultureInfo.InvariantCulture))
                    .Append(" resilience, ")
                    .Append(hygCount.ToString(CultureInfo.InvariantCulture))
                    .Append(" hygiene, ")
                    .Append(exclSecCount.ToString(CultureInfo.InvariantCulture))
                    .AppendLine(" auditable exclusions &mdash; separated from default Security dev view)</summary>");
                sb.AppendLine("        <div class=\"rule-groups\" style=\"margin-top:12px;\">");
                foreach (var group in nonSecurityRuleGroups)
                {
                    RenderRuleGroup(group.RuleId, group.Category, group.MaxSeverity, group.BlockingCount, group.Taxonomy, group.Items, openByDefault: false);
                }

                sb.AppendLine("        </div>");
                sb.AppendLine("      </details>");
            }

            sb.AppendLine("      <div class=\"empty-state hidden\" id=\"findings-no-match\">");
            sb.AppendLine("        <h3>No findings match the current filters.</h3>");
            sb.AppendLine("        <p>Try clearing the search query or selecting All Severities / All Rules.</p>");
            sb.AppendLine("      </div>");
        }

        sb.AppendLine("    </section>");

        // Endpoint x Finding Matrix (Searchable & Filterable)
        sb.AppendLine("    <section class=\"section\" id=\"sec-matrix\" aria-label=\"Endpoint Finding Matrix\">");
        sb.AppendLine("      <div class=\"section-head\">");
        sb.AppendLine("        <h2>Endpoint &times; Finding Matrix</h2>");
        sb.Append("        <span class=\"section-sub\">")
            .Append(endpoints.Count.ToString(CultureInfo.InvariantCulture))
            .Append(" endpoints &middot; ")
            .Append(cleanEndpointCount.ToString(CultureInfo.InvariantCulture))
            .Append(" clean &middot; ")
            .Append(flaggedEndpointCount.ToString(CultureInfo.InvariantCulture))
            .AppendLine(" with blocking findings</span>");
        sb.AppendLine("      </div>");

        sb.AppendLine("      <div class=\"toolbar\">");
        sb.AppendLine("        <div class=\"search-box\">");
        sb.AppendLine("          <input type=\"search\" id=\"matrix-search\" placeholder=\"Filter endpoints by HTTP method, route, auth gate, or rule...\" aria-label=\"Search endpoints\" />");
        sb.AppendLine("        </div>");
        sb.AppendLine("        <div class=\"filter-controls\">");
        sb.AppendLine("          <select id=\"matrix-status-filter\" aria-label=\"Filter endpoints by status\">");
        sb.AppendLine("            <option value=\"ALL\">All Endpoints</option>");
        sb.AppendLine("            <option value=\"FLAGGED\">Flagged Only</option>");
        sb.AppendLine("            <option value=\"PASS\">Clean (PASS) Only</option>");
        sb.AppendLine("          </select>");
        sb.AppendLine("        </div>");
        sb.AppendLine("      </div>");

        sb.AppendLine("      <div class=\"table-wrap\">");
        sb.AppendLine("        <table id=\"endpoint-matrix-table\">");
        sb.AppendLine("          <thead>");
        sb.AppendLine("            <tr>");
        sb.AppendLine("              <th style=\"width:92px\">Method</th>");
        sb.AppendLine("              <th>Route</th>");
        sb.AppendLine("              <th style=\"width:28%\">Auth Status</th>");
        sb.AppendLine("              <th style=\"width:24%\">Triggered Rules</th>");
        sb.AppendLine("            </tr>");
        sb.AppendLine("          </thead>");
        sb.AppendLine("          <tbody>");
        if (endpoints.Count == 0)
        {
            sb.AppendLine("            <tr><td colspan=\"4\" class=\"empty-cell\">No endpoints discovered in the API security graph.</td></tr>");
        }
        else
        {
            foreach (MApiSecurityEndpointNode endpoint in endpoints)
            {
                MApiTransportMetadata transport = endpoint.Transport ?? new MApiTransportMetadata();
                string method = string.IsNullOrWhiteSpace(transport.HttpMethod)
                    ? "GET"
                    : transport.HttpMethod;
                string route = string.IsNullOrWhiteSpace(transport.RouteTemplate)
                    ? "/"
                    : transport.RouteTemplate;
                string authStatus = DescribeAuthStatus(endpoint);
                string methodCss = GetMethodCssClass(method);

                findingsByEndpoint.TryGetValue(endpoint.EndpointId, out List<MSecurityFinding>? endpointFindings);
                List<MSecurityFinding> blockingEndpointFindings = endpointFindings is null
                    ? []
                    : endpointFindings.Where(static f => !f.IsSuppressedByBaseline && !f.IsBehavioralVerified).ToList();

                List<string> distinctRules = blockingEndpointFindings
                    .Select(static f => f.RuleId)
                    .Where(static r => !string.IsNullOrWhiteSpace(r))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static r => r, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                string rowState = distinctRules.Count == 0 ? "PASS" : "FLAGGED";
                string rowSearch = $"{method} {route} {authStatus} {string.Join(" ", distinctRules)}".ToLowerInvariant();

                sb.Append("            <tr data-matrix-state=\"").Append(rowState)
                    .Append("\" data-matrix-search=\"").Append(Encode(rowSearch)).AppendLine("\">");
                sb.Append("              <td><span class=\"method-badge ").Append(methodCss).Append("\">")
                    .Append(Encode(method)).AppendLine("</span></td>");
                sb.Append("              <td><code class=\"route-code\">").Append(Encode(route)).AppendLine("</code></td>");
                sb.Append("              <td><span class=\"auth-text\">").Append(Encode(authStatus)).AppendLine("</span></td>");
                sb.Append("              <td>");
                if (distinctRules.Count == 0)
                {
                    sb.Append("<span class=\"pill pill-pass\">PASS</span>");
                    if (endpointFindings is not null && endpointFindings.Count > 0)
                    {
                        string nonBlockingNotes = string.Join(
                            ", ",
                            endpointFindings
                                .Select(static f => $"{f.RuleId} ({GetStatusLabel(f)})")
                                .Distinct(StringComparer.OrdinalIgnoreCase));
                        sb.Append(" <span class=\"muted-note\">").Append(Encode(nonBlockingNotes)).Append("</span>");
                    }
                }
                else
                {
                    foreach (string ruleId in distinctRules)
                    {
                        sb.Append("<button type=\"button\" class=\"pill pill-rule rule-jump\" data-jump-rule=\"")
                            .Append(Encode(ruleId)).Append("\">").Append(Encode(ruleId)).Append("</button> ");
                    }
                }

                sb.AppendLine("</td>");
                sb.AppendLine("            </tr>");
            }
        }

        sb.AppendLine("          </tbody>");
        sb.AppendLine("        </table>");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </section>");

        // Deep Runtime Simulation — Multi-Step Combinatorial Flow Transcripts
        if (flowTranscripts.Count > 0)
        {
            sb.AppendLine("    <section class=\"section\" id=\"sec-flows\" aria-label=\"Deep Simulation Multi-Step Flow Transcripts\">");
            sb.AppendLine("      <div class=\"section-head\">");
            sb.AppendLine("        <h2>Deep Runtime Simulation &mdash; Multi-Step Combinatorial Attack Chains</h2>");
            sb.Append("        <span class=\"section-sub\">")
                .Append(flowTranscripts.Count.ToString(CultureInfo.InvariantCulture))
                .AppendLine(" minimal shrunk multi-step reproducer chains</span>");
            sb.AppendLine("      </div>");
            sb.AppendLine("      <div class=\"flow-cards\">");
            foreach (SecurityFlowTranscript transcript in flowTranscripts)
            {
                IReadOnlyList<SecurityFlowStepRecord> steps = transcript.MinimalShrunkSteps.Count > 0
                    ? transcript.MinimalShrunkSteps
                    : transcript.OriginalSteps;

                sb.AppendLine("        <article class=\"flow-card\">");
                sb.AppendLine("          <div class=\"flow-card-head\">");
                sb.Append("            <code class=\"rule-code\">").Append(Encode(transcript.RuleId)).AppendLine("</code>");
                sb.Append("            <strong>").Append(Encode(transcript.ChainName)).AppendLine("</strong>");
                sb.Append("            <span class=\"seed-chip\">Seed <code>0x")
                    .Append(Encode(transcript.Seed.ToString("X16", CultureInfo.InvariantCulture)))
                    .AppendLine("</code></span>");
                sb.AppendLine("          </div>");
                sb.AppendLine("          <ol class=\"flow-steps\">");
                foreach (SecurityFlowStepRecord step in steps)
                {
                    string stepMethodCss = GetMethodCssClass(step.Method);
                    string statusPillCss = step.StatusCode is >= 200 and < 300 ? "pill-pass"
                        : step.StatusCode >= 500 ? "sev-critical" : "sev-info";
                    sb.AppendLine("            <li class=\"flow-step\">");
                    sb.Append("              <span class=\"step-label\">")
                        .Append(Encode(step.ChainLabel ?? $"Step{step.StepIndex + 1}")).AppendLine("</span>");
                    sb.Append("              <span class=\"persona-chip\">").Append(Encode(step.Persona.ToString())).AppendLine("</span>");
                    sb.Append("              <span class=\"method-badge ").Append(stepMethodCss).Append("\">")
                        .Append(Encode(step.Method)).AppendLine("</span>");
                    sb.Append("              <code class=\"endpoint-path\">").Append(Encode(step.RequestUri)).AppendLine("</code>");
                    sb.Append("              <span class=\"pill ").Append(statusPillCss).Append("\">HTTP ")
                        .Append(step.StatusCode.ToString(CultureInfo.InvariantCulture)).AppendLine("</span>");
                    sb.AppendLine("            </li>");
                }

                sb.AppendLine("          </ol>");
                sb.AppendLine("        </article>");
            }

            sb.AppendLine("      </div>");
            sb.AppendLine("    </section>");
        }

        sb.AppendLine("    <footer class=\"footer\">");
        sb.AppendLine("      Generated by <strong>Muonroi.SecurityTesting</strong> &middot; Self-contained HTML5 Executive Report &middot; Zero external CDN assets");
        sb.AppendLine("    </footer>");
        sb.AppendLine("  </div>");
        AppendScripts(sb);
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");

        return ArtifactPrivacyRedactor.Redact(sb.ToString(), userNameOverride, machineNameOverride, userProfileOverride, _logger);
    }

    /// <summary>
    /// Generates the HTML5 executive report for <paramref name="report"/> and writes it to <paramref name="outputPath"/>.
    /// </summary>
    /// <param name="report">The consolidated security audit report.</param>
    /// <param name="outputPath">Destination file path for the HTML report.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task WriteToFileAsync(
        MSecurityAuditReport report,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        string fullPath = Path.GetFullPath(outputPath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string html = BuildHtml(report);
        await File.WriteAllTextAsync(fullPath, html, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "[HtmlExecutiveReportWriter] Exported HTML executive security report ({FindingCount} findings, Blocking={HasBlockingFailures}) to {OutputPath}.",
            report.Findings.Count,
            report.HasBlockingFailures,
            fullPath);
    }

    private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    private static void AppendKpiCard(StringBuilder sb, string label, int value, string accentClass, string subtitle)
    {
        sb.Append("        <div class=\"kpi-card ").Append(accentClass).AppendLine("\">");
        sb.Append("          <div class=\"kpi-label\">").Append(Encode(label)).AppendLine("</div>");
        sb.Append("          <div class=\"kpi-value\">").Append(value.ToString(CultureInfo.InvariantCulture)).AppendLine("</div>");
        sb.Append("          <div class=\"kpi-sub\">").Append(Encode(subtitle)).AppendLine("</div>");
        sb.AppendLine("        </div>");
    }

    private static void AppendStackedSegment(StringBuilder sb, string cssClass, int count, int total, string label)
    {
        if (count <= 0)
        {
            return;
        }

        double pct = Math.Max(1.5, count * 100.0 / total);
        sb.Append("        <div class=\"sev-seg ").Append(cssClass).Append("\" style=\"width:")
            .Append(pct.ToString("0.##", CultureInfo.InvariantCulture))
            .Append("%\" title=\"")
            .Append(Encode($"{label}: {count}"))
            .AppendLine("\"></div>");
    }

    private static void AppendSeveritySummaryPill(StringBuilder sb, string label, int count, string cssClass, string filterValue)
    {
        sb.Append("        <button type=\"button\" class=\"sev-card ").Append(cssClass)
            .Append("\" data-quick-filter=\"").Append(Encode(filterValue)).AppendLine("\">");
        sb.Append("          <span class=\"sev-name\">").Append(Encode(label)).AppendLine("</span>");
        sb.Append("          <strong class=\"sev-count\">").Append(count.ToString(CultureInfo.InvariantCulture)).AppendLine("</strong>");
        sb.AppendLine("        </button>");
    }

    private static (string Verb, string Route) SplitEndpointVerb(string? endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            return (string.Empty, "-");
        }

        int spaceIndex = endpointId.IndexOf(' ');
        if (spaceIndex <= 0 || spaceIndex >= endpointId.Length - 1)
        {
            return (string.Empty, endpointId);
        }

        string candidateVerb = endpointId[..spaceIndex].Trim();
        if (candidateVerb.Length <= 8 && candidateVerb.All(char.IsLetter))
        {
            return (candidateVerb.ToUpperInvariant(), endpointId[(spaceIndex + 1)..].Trim());
        }

        return (string.Empty, endpointId);
    }

    private static string GetMethodCssClass(string method) => method.ToUpperInvariant() switch
    {
        "GET" => "m-get",
        "POST" => "m-post",
        "PUT" => "m-put",
        "PATCH" => "m-patch",
        "DELETE" => "m-delete",
        _ => "m-other"
    };

    private static string DescribeAuthStatus(MApiSecurityEndpointNode endpoint)
    {
        MEndpointAuthMetadata? auth = endpoint.EndpointAuth;
        if (auth is null)
        {
            return "Unprotected";
        }

        if (auth.HasPublicEndpointAttribute)
        {
            return string.IsNullOrWhiteSpace(auth.PublicEndpointReason)
                ? "Public ([MPublicEndpoint])"
                : $"Public ({auth.PublicEndpointReason})";
        }

        if (auth.HasAllowAnonymous)
        {
            return "AllowAnonymous";
        }

        List<string> gates = [];
        if (auth.HasAuthorizeAttribute)
        {
            gates.Add("[Authorize]");
        }

        if (auth.HasRecognizedCustomAuthGate)
        {
            gates.Add(string.IsNullOrWhiteSpace(auth.RecognizedCustomAuthGateName)
                ? "CustomAuth"
                : auth.RecognizedCustomAuthGateName);
        }

        if (auth.Permissions.Count > 0)
        {
            gates.Add($"Permissions({auth.Permissions.Count.ToString(CultureInfo.InvariantCulture)})");
        }

        if (auth.Roles.Count > 0)
        {
            gates.Add($"Roles({string.Join(", ", auth.Roles)})");
        }

        if (auth.Policies.Count > 0)
        {
            gates.Add($"Policies({string.Join(", ", auth.Policies)})");
        }

        if (endpoint.Mediator?.HasMAuthorize == true)
        {
            gates.Add("Mediator [MAuthorize]");
        }

        if (auth.IsOwnerScoped)
        {
            gates.Add("[MOwnerScoped]");
        }

        return gates.Count > 0
            ? string.Join(" + ", gates)
            : "Unprotected";
    }

    private static string FormatTaxonomy(MSecurityFinding finding)
    {
        List<string> parts = [];
        if (!string.IsNullOrWhiteSpace(finding.OwaspApiCategory))
        {
            parts.Add(finding.OwaspApiCategory);
        }

        if (!string.IsNullOrWhiteSpace(finding.OwaspTop10Category))
        {
            parts.Add(finding.OwaspTop10Category);
        }

        if (!string.IsNullOrWhiteSpace(finding.CweId))
        {
            parts.Add(finding.CweId);
        }

        return parts.Count > 0 ? string.Join(" / ", parts) : "-";
    }

    private static string FormatLocation(MSecurityFinding finding)
    {
        bool hasType = !string.IsNullOrWhiteSpace(finding.LocationType);
        bool hasMember = !string.IsNullOrWhiteSpace(finding.LocationMember);

        if (hasType && hasMember)
        {
            return $"{finding.LocationType}.{finding.LocationMember}";
        }

        if (hasType)
        {
            return finding.LocationType ?? "-";
        }

        if (hasMember)
        {
            return finding.LocationMember ?? "-";
        }

        return "-";
    }

    private static int GetStatusSortOrder(MSecurityFinding finding)
    {
        if (finding.IsSuppressedByBaseline)
        {
            return 2;
        }

        if (finding.IsBehavioralVerified)
        {
            return 1;
        }

        return 0;
    }

    private static string GetStatusLabel(MSecurityFinding finding)
    {
        if (finding.IsSuppressedByBaseline)
        {
            return "Suppressed";
        }

        if (finding.IsBehavioralVerified)
        {
            return "Behavioral-Verified";
        }

        return "Blocking";
    }

    private static string GetStatusCssClass(MSecurityFinding finding)
    {
        if (finding.IsSuppressedByBaseline)
        {
            return "status-suppressed";
        }

        if (finding.IsBehavioralVerified)
        {
            return "status-verified";
        }

        return "status-blocking";
    }

    private static (string WhyItMatters, string HowToFix) GetDeveloperGuidance(string? ruleId, string? message)
    {
        string normalized = (ruleId ?? string.Empty).Trim().ToUpperInvariant();
        return normalized switch
        {
            "MSEC001" => (
                "Endpoint has no explicit authentication gate ([Authorize], [Permission], or Mediator [MAuthorize]) and is not documented as intentionally public.",
                "Add [Authorize] + [Permission<T>(...)] if restricted, or explicitly mark intentionally public health/JWKS routes with [MPublicEndpoint(\"reason\")]."),
            "MSEC002" => (
                "Controller binds or returns an EF Core domain entity directly, exposing internal fields (IsAdmin, TenantId, PasswordHash) to Mass Assignment or data leakage.",
                "Introduce dedicated Request/Response DTOs and explicitly map only allowed properties."),
            "MSEC003" => (
                "Input DTO or pagination query parameters do not match database column constraints or lack numeric bounds, risking DB truncation crashes (500) or unbounded pageSize OOM/DoS.",
                "Add [MaxLength(N)] / [Required] matching EF Core column configs and clamp pageIndex >= 1, 1 <= pageSize <= 100 via FluentValidation or DataAnnotations."),
            "MSEC004" => (
                "Runtime host posture exposes debug tooling (Swagger/CORS/Trace headers) or misses hardening headers in non-Development environments.",
                "Gate Swagger/developer pages behind app.Environment.IsDevelopment(), restrict CORS origins, and set strict HSTS/CSP/X-Frame-Options headers."),
            "MSEC101" => (
                "Endpoint accepted an unauthenticated, expired, alg:none-tampered, or revoked caller with HTTP 2xx or leaked a server-side write/event.",
                "Ensure [Authorize] runs before any DB/bus side-effects, validate token signature & lifetime strictly, and mark genuinely public endpoints with [MPublicEndpoint]."),
            "MSEC102" => (
                "Low-privilege caller lacking the required role/permission bitmask reached the action or triggered state-mutating side-effects (Broken Function Level Authorization).",
                "Enforce [Permission<T>(...)] or role policy on the endpoint (and override/lock inherited base controller routes such as assign-role / assign-permission)."),
            "MSEC103" => (
                "Caller from another tenant or non-owner user accessed or mutated another user's resource (BOLA / Cross-Tenant IDOR).",
                "Filter every query/command by authenticated TenantId and OwnerUserId from verified JWT claims — never trust client-supplied IDs alone."),
            "MSEC104" => (
                "Server persisted privileged/internal fields (TenantId, Role, IsDeleted) sent in the JSON payload (Mass Assignment).",
                "Remove sensitive fields from the request DTO and set TenantId/OwnerId/Status exclusively on the server from authenticated claims."),
            "MSEC105" => (
                "User-supplied input reached a raw SQL command without parameterization (SQL Injection).",
                "Replace interpolated SQL with EF Core LINQ or FormattableString / parameterized SqlParameter queries."),
            "MSEC106" => (
                "User-controlled input flowed into an outbound HTTP URL host or internal downstream service path (SSRF / Downstream Path Traversal, especially dangerous when the HttpClient attaches internal secrets like X-Admin-Key).",
                "Validate route/ID inputs against a strict allowlist (e.g. Guid.TryParse or ^[A-Za-z0-9_-]{1,64}$), encode path segments with Uri.EscapeDataString, and never allow arbitrary user-supplied URLs to hit internal/metadata hosts."),
            "MSEC107" => (
                "Sensitive secret or [MTraceSensitive] property leaked into HTTP response, logs, traces, or outbound messages.",
                "Mask/redact sensitive properties before logging or returning DTOs."),
            "MSEC108" => (
                "Untrusted user input reached an expression or template evaluator (SSTI / Code Injection).",
                "Avoid evaluating raw user expressions; use parameterized templates or strict AST allowlists."),
            "MSEC109" => (
                "File upload endpoint accepted or crashed (HTTP 500) on path-traversal filename (e.g. ../../probe.txt) instead of rejecting cleanly with HTTP 400.",
                "Reject filenames containing '..', '/', '\\', or null bytes with 400 BadRequest before forwarding, and map downstream storage errors to 502/503 instead of 500."),
            "MSEC111" => (
                "Endpoint crashed (HTTP 500) on untrusted polymorphic JSON ($type) or deeply nested JSON (>64 levels) instead of rejecting with HTTP 400.",
                "Null-check [FromBody] request DTOs, enforce JsonSerializerOptions.MaxDepth <= 32, disable TypeNameHandling, and map JsonException to 400 BadRequest."),
            "MSEC202" => (
                "Unprivileged user succeeded (HTTP 200) on a role/permission assignment or impersonation endpoint — enabling full Privilege Escalation to Admin!",
                "Apply [Permission<T>(...)] + Admin role verification on ALL role/permission endpoints (including inherited MAuthControllerBase actions like assign-role & assign-permission), and prevent self-escalation."),
            "MSEC204" => (
                "Endpoint allowed duplicate or out-of-order state-machine transition (e.g., closing an already-closed ticket returned HTTP 200 twice).",
                "Check current entity state inside an optimistic-concurrency transaction and return 409 Conflict / 400 BadRequest when already in a terminal state."),
            "MSEC303" => (
                "A multi-step API sequence (combinatorial flow chain) triggered an invalid post-transition mutation, authorization bypass, or unhandled HTTP 500.",
                "Replay the exact numbered steps in the Test Case block above, enforce state guards & null/downstream error handling, and add a regression test."),
            "MSEC304" => (
                "Safe GET endpoint mutated database state, leaked stack traces, or returned an error status without standard JSON / ProblemDetails Content-Type.",
                "Ensure GET endpoints are read-only and standardize error responses with ProblemDetails (application/problem+json)."),
            "MSEC307" => (
                "IL branch-seeded or coverage-guided fuzz input reached an internal branch that threw an unhandled HTTP 500 or excessive latency.",
                "Replay the exact seed payload above, add defensive input validation (400 BadRequest) and null/downstream exception handling (502/503 instead of 500)."),
            "MSEC308" => (
                "Second-order injection: tainted data stored by an earlier endpoint reached a dangerous SQL, SSRF, template, or PDF sink on a downstream endpoint.",
                "Treat database-persisted strings as untrusted input; use parameterized queries, Uri.EscapeDataString, and strict allowlists before downstream sinks."),
            "MSEC309" => (
                "Inbound gRPC server method accepted unauthenticated, forged-token, or spoofed-tenant metadata calls without returning UNAUTHENTICATED (16) or PERMISSION_DENIED (7).",
                "Decorate the gRPC service/method with [Authorize] (or enforce a server-side auth/tenant interceptor) and derive TenantId strictly from verified JWT claims."),
            "MSEC310" => (
                "Inbound gRPC server method threw an unhandled INTERNAL (13) / HTTP 500 error or leaked internal exception details on fuzzed Protobuf input or malformed frames.",
                "Validate all Protobuf message fields at entry, throw RpcException(StatusCode.InvalidArgument) for invalid inputs, and disable detailed server exception messages in production."),
            "MSEC311" => (
                "Inbound event/queue consumer crashed on a poison-pill payload (risking Kafka/RabbitMQ partition stall or DLQ storm) or operated without tenant isolation in an ambient-free scope.",
                "Add defensive null/schema validation at consumer entry, never depend on HttpContext in async handlers, and explicitly bind/verify TenantId before querying or writing multi-tenant entities."),
            "MSEC312" => (
                "Inbound event/queue consumer is NOT idempotent: delivering the exact same event twice caused duplicate database inserts (risking double-charge or duplicate records under at-least-once delivery).",
                "Persist processed EventId/MessageId values in an inbox/idempotency table inside the same DB transaction (or enforce a unique constraint) so redelivered events become safe no-ops."),
            "MSEC313" => (
                "Background job crashed without HttpContext, executed an unscoped multi-tenant DB mutation without TenantId filtering, or duplicated business inserts when triggered twice.",
                "Resolve scoped services from IServiceScopeFactory without HttpContext, scope all multi-tenant DB mutations explicitly by TenantId, and make job cycles idempotent across retries."),
            _ => (
                "Automated security probe detected unexpected behavior violating OWASP API security invariants.",
                "Replay the exact test case below against your local server, inspect the handler at Location, and enforce strict validation/authorization.")
        };
    }

    private static string GetSeverityCssClass(MSecuritySeverity severity) => severity switch
    {
        MSecuritySeverity.Critical => "sev-critical",
        MSecuritySeverity.High => "sev-high",
        MSecuritySeverity.Medium => "sev-medium",
        MSecuritySeverity.Low => "sev-low",
        _ => "sev-info"
    };

    private static void AppendStyles(StringBuilder sb)
    {
        sb.AppendLine("""
  <style>
    :root, [data-theme="light"] {
      color-scheme: light;
      --bg: #f4f6fb;
      --surface: #ffffff;
      --surface-alt: #f8fafc;
      --surface-hover: #f1f5f9;
      --border: #e2e8f0;
      --border-strong: #cbd5e1;
      --text: #0f172a;
      --text-secondary: #334155;
      --muted: #64748b;
      --code-bg: #f1f5f9;
      --code-fg: #0f172a;
      --shadow-sm: 0 1px 2px rgba(15, 23, 42, 0.05);
      --shadow-md: 0 4px 16px rgba(15, 23, 42, 0.06);
      --accent: #4f46e5;
      --accent-soft: #eef2ff;
      --pass-bg: #dcfce7;
      --pass-fg: #15803d;
      --fail-bg: #fee2e2;
      --fail-fg: #b91c1c;
      --crit-bg: #fef2f2;
      --crit-fg: #b91c1c;
      --crit-border: #fecaca;
      --high-bg: #fff7ed;
      --high-fg: #c2410c;
      --high-border: #fed7aa;
      --med-bg: #fefce8;
      --med-fg: #a16207;
      --med-border: #fef08a;
      --low-bg: #eff6ff;
      --low-fg: #1d4ed8;
      --low-border: #bfdbfe;
      --info-bg: #f1f5f9;
      --info-fg: #475569;
      --info-border: #cbd5e1;
      --sup-bg: #faf5ff;
      --sup-fg: #7e22ce;
      --sup-border: #e9d5ff;
      --ver-bg: #ecfdf5;
      --ver-fg: #047857;
      --ver-border: #a7f3d0;
    }
    [data-theme="dark"] {
      color-scheme: dark;
      --bg: #0b1120;
      --surface: #111827;
      --surface-alt: #172033;
      --surface-hover: #1e293b;
      --border: #243045;
      --border-strong: #334155;
      --text: #f1f5f9;
      --text-secondary: #cbd5e1;
      --muted: #94a3b8;
      --code-bg: #090e1a;
      --code-fg: #e2e8f0;
      --shadow-sm: 0 1px 2px rgba(0, 0, 0, 0.35);
      --shadow-md: 0 6px 22px rgba(0, 0, 0, 0.4);
      --accent: #818cf8;
      --accent-soft: #1e1b4b;
      --pass-bg: #052e16;
      --pass-fg: #4ade80;
      --fail-bg: #450a0a;
      --fail-fg: #fca5a5;
      --crit-bg: #3b0d11;
      --crit-fg: #fca5a5;
      --crit-border: #7f1d1d;
      --high-bg: #3b1708;
      --high-fg: #fdba74;
      --high-border: #7c2d12;
      --med-bg: #362707;
      --med-fg: #fde047;
      --med-border: #713f12;
      --low-bg: #112247;
      --low-fg: #93c5fd;
      --low-border: #1e3a8a;
      --info-bg: #1e293b;
      --info-fg: #cbd5e1;
      --info-border: #334155;
      --sup-bg: #291247;
      --sup-fg: #d8b4fe;
      --sup-border: #581c87;
      --ver-bg: #063526;
      --ver-fg: #6ee7b7;
      --ver-border: #065f46;
    }
    * { box-sizing: border-box; }
    html { scroll-behavior: smooth; }
    body {
      margin: 0;
      font-family: "Inter", -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, Helvetica, Arial, sans-serif;
      background: var(--bg);
      color: var(--text);
      line-height: 1.55;
      -webkit-font-smoothing: antialiased;
    }
    .topbar {
      position: sticky;
      top: 0;
      z-index: 40;
      background: var(--surface);
      border-bottom: 1px solid var(--border);
      box-shadow: var(--shadow-sm);
    }
    .topbar-inner {
      max-width: 1360px;
      margin: 0 auto;
      padding: 10px 24px;
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 16px;
      flex-wrap: wrap;
    }
    .brand { display: flex; align-items: center; gap: 10px; }
    .brand-icon {
      width: 34px;
      height: 34px;
      border-radius: 9px;
      background: var(--accent-soft);
      color: var(--accent);
      display: inline-flex;
      align-items: center;
      justify-content: center;
      font-size: 1.15rem;
    }
    .brand-title { font-weight: 700; font-size: 0.92rem; line-height: 1.2; }
    .brand-sub { font-size: 0.76rem; color: var(--muted); }
    .topbar-tabs { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
    .tab-btn {
      appearance: none;
      border: 1px solid transparent;
      background: transparent;
      color: var(--text-secondary);
      font-size: 0.84rem;
      font-weight: 600;
      padding: 6px 12px;
      border-radius: 8px;
      cursor: pointer;
      display: inline-flex;
      align-items: center;
      gap: 6px;
      transition: background 0.15s ease, color 0.15s ease;
    }
    .tab-btn:hover { background: var(--surface-hover); color: var(--text); }
    .tab-btn.active { background: var(--accent-soft); color: var(--accent); border-color: var(--border); }
    .tab-count {
      font-size: 0.72rem;
      padding: 1px 7px;
      border-radius: 999px;
      background: var(--surface-alt);
      border: 1px solid var(--border);
      color: var(--muted);
      font-variant-numeric: tabular-nums;
    }
    .icon-btn, .ghost-btn, .copy-btn {
      appearance: none;
      border: 1px solid var(--border-strong);
      background: var(--surface);
      color: var(--text-secondary);
      font-size: 0.8rem;
      font-weight: 600;
      padding: 6px 12px;
      border-radius: 8px;
      cursor: pointer;
      transition: background 0.15s ease, border-color 0.15s ease;
    }
    .icon-btn:hover, .ghost-btn:hover, .copy-btn:hover { background: var(--surface-hover); color: var(--text); }
    .copy-btn { font-size: 0.72rem; padding: 3px 9px; }
    .container { max-width: 1360px; margin: 0 auto; padding: 24px 24px 56px; }
    .hero {
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: 16px;
      padding: 24px 28px;
      box-shadow: var(--shadow-md);
    }
    .hero-grid {
      display: grid;
      grid-template-columns: minmax(0, 1.4fr) minmax(280px, 0.9fr);
      gap: 24px;
      align-items: start;
    }
    @media (max-width: 900px) { .hero-grid { grid-template-columns: 1fr; } }
    .eyebrow-row { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; margin-bottom: 8px; }
    .eyebrow { font-size: 0.74rem; font-weight: 700; text-transform: uppercase; letter-spacing: 0.08em; color: var(--accent); }
    .env-pill {
      font-size: 0.72rem;
      font-weight: 700;
      padding: 2px 9px;
      border-radius: 999px;
      background: var(--surface-alt);
      border: 1px solid var(--border-strong);
      color: var(--text-secondary);
    }
    .hero h1 { margin: 0 0 8px; font-size: 1.65rem; font-weight: 800; letter-spacing: -0.02em; line-height: 1.25; }
    .meta { margin: 0 0 18px; color: var(--muted); font-size: 0.88rem; }
    .meta strong { color: var(--text); font-weight: 600; }
    .health-bar-wrap { max-width: 560px; }
    .health-bar-head {
      display: flex;
      justify-content: space-between;
      font-size: 0.78rem;
      font-weight: 600;
      color: var(--text-secondary);
      margin-bottom: 6px;
    }
    .health-bar-track {
      height: 9px;
      border-radius: 999px;
      background: var(--fail-bg);
      overflow: hidden;
      border: 1px solid var(--border);
    }
    .health-bar-fill {
      height: 100%;
      background: linear-gradient(90deg, #16a34a, #22c55e);
      border-radius: 999px;
      transition: width 0.3s ease;
    }
    .hero-badges { display: flex; flex-direction: column; align-items: flex-end; gap: 12px; }
    @media (max-width: 900px) { .hero-badges { align-items: flex-start; } }
    .gate-badge {
      display: inline-flex;
      align-items: center;
      gap: 8px;
      padding: 8px 16px;
      border-radius: 999px;
      font-weight: 800;
      font-size: 0.86rem;
      letter-spacing: 0.04em;
    }
    .gate-dot { width: 9px; height: 9px; border-radius: 50%; background: currentColor; }
    .gate-pass { background: var(--pass-bg); color: var(--pass-fg); }
    .gate-fail { background: var(--fail-bg); color: var(--fail-fg); }
    .evidence-badge {
      width: 100%;
      display: flex;
      flex-direction: column;
      gap: 6px;
      padding: 12px 14px;
      background: var(--surface-alt);
      border: 1px solid var(--border);
      border-radius: 12px;
    }
    .evidence-head { display: flex; justify-content: space-between; align-items: center; gap: 8px; }
    .evidence-label { font-size: 0.7rem; text-transform: uppercase; letter-spacing: 0.06em; color: var(--muted); font-weight: 700; }
    .evidence-hash { font-size: 0.74rem; word-break: break-all; display: block; padding: 5px 8px; }
    .evidence-path { font-size: 0.72rem; color: var(--muted); word-break: break-all; }
    .section { margin-top: 28px; scroll-margin-top: 72px; }
    .section-head {
      display: flex;
      justify-content: space-between;
      align-items: baseline;
      flex-wrap: wrap;
      gap: 8px;
      margin-bottom: 14px;
    }
    .section h2 { margin: 0; font-size: 1.15rem; font-weight: 800; letter-spacing: -0.01em; }
    .section-sub { font-size: 0.82rem; color: var(--muted); }
    .kpi-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
      gap: 14px;
    }
    .kpi-card {
      background: var(--surface);
      border: 1px solid var(--border);
      border-top: 3px solid var(--border-strong);
      border-radius: 12px;
      padding: 16px 18px;
      box-shadow: var(--shadow-sm);
    }
    .kpi-accent-indigo { border-top-color: #6366f1; }
    .kpi-accent-blue { border-top-color: #3b82f6; }
    .kpi-accent-violet { border-top-color: #8b5cf6; }
    .kpi-accent-cyan { border-top-color: #06b6d4; }
    .kpi-accent-amber { border-top-color: #f59e0b; }
    .kpi-accent-teal { border-top-color: #14b8a6; }
    .kpi-danger { border-top-color: #ef4444; }
    .kpi-danger .kpi-value { color: var(--fail-fg); }
    .kpi-success { border-top-color: #22c55e; }
    .kpi-success .kpi-value { color: var(--pass-fg); }
    .kpi-label { font-size: 0.78rem; font-weight: 600; color: var(--muted); text-transform: uppercase; letter-spacing: 0.04em; }
    .kpi-value { font-size: 1.85rem; font-weight: 800; margin: 4px 0 2px; font-variant-numeric: tabular-nums; line-height: 1.15; }
    .kpi-sub { font-size: 0.76rem; color: var(--muted); }
    .sev-stacked-bar {
      display: flex;
      height: 11px;
      border-radius: 999px;
      overflow: hidden;
      background: var(--surface-alt);
      border: 1px solid var(--border);
      margin-bottom: 12px;
      gap: 2px;
    }
    .sev-seg { height: 100%; }
    .bar-crit { background: #dc2626; }
    .bar-high { background: #ea580c; }
    .bar-med { background: #eab308; }
    .bar-low { background: #3b82f6; }
    .bar-info { background: #94a3b8; }
    .severity-strip {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(150px, 1fr));
      gap: 10px;
    }
    .sev-card {
      appearance: none;
      width: 100%;
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: 12px 15px;
      border-radius: 12px;
      font-size: 0.86rem;
      font-weight: 600;
      border: 1px solid var(--border);
      cursor: pointer;
      transition: transform 0.12s ease, box-shadow 0.15s ease;
    }
    .sev-card:hover { transform: translateY(-1px); box-shadow: var(--shadow-sm); }
    .sev-count { font-size: 1.2rem; font-weight: 800; font-variant-numeric: tabular-nums; }
    .toolbar {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      justify-content: space-between;
      gap: 10px;
      padding: 12px 14px;
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: 12px;
      margin-bottom: 14px;
      box-shadow: var(--shadow-sm);
    }
    .search-box { flex: 1 1 280px; }
    .search-box input {
      width: 100%;
      padding: 8px 12px;
      border-radius: 8px;
      border: 1px solid var(--border-strong);
      background: var(--surface-alt);
      color: var(--text);
      font-size: 0.86rem;
    }
    .search-box input:focus, .filter-controls select:focus {
      outline: 2px solid var(--accent);
      outline-offset: 1px;
    }
    .filter-controls { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
    .filter-controls select {
      padding: 7px 10px;
      border-radius: 8px;
      border: 1px solid var(--border-strong);
      background: var(--surface-alt);
      color: var(--text);
      font-size: 0.82rem;
      font-weight: 500;
    }
    .rule-groups { display: flex; flex-direction: column; gap: 12px; }
    .rule-group {
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: 14px;
      overflow: hidden;
      box-shadow: var(--shadow-sm);
    }
    .rule-group-summary {
      list-style: none;
      cursor: pointer;
      padding: 14px 18px;
      background: var(--surface-alt);
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: 12px;
      flex-wrap: wrap;
      user-select: none;
    }
    .rule-group-summary::-webkit-details-marker { display: none; }
    .rule-group[open] .rule-group-summary { border-bottom: 1px solid var(--border); }
    .rule-group[open] .chevron { transform: rotate(180deg); }
    .chevron { transition: transform 0.15s ease; color: var(--muted); font-size: 0.9rem; }
    .rule-group-left, .rule-group-right { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
    .rule-code { font-size: 0.88rem; font-weight: 800; padding: 3px 8px; }
    .taxonomy-chip { font-size: 0.78rem; color: var(--muted); font-weight: 500; }
    .group-count { font-size: 0.82rem; font-weight: 700; color: var(--text-secondary); }
    .finding-list { display: flex; flex-direction: column; divide-y: 1px solid var(--border); }
    .finding-card {
      padding: 16px 20px;
      border-bottom: 1px solid var(--border);
      transition: background 0.12s ease;
    }
    .finding-card:last-child { border-bottom: none; }
    .finding-card:hover { background: var(--surface-hover); }
    .finding-head {
      display: flex;
      justify-content: space-between;
      align-items: flex-start;
      gap: 12px;
      flex-wrap: wrap;
      margin-bottom: 8px;
    }
    .finding-title-row, .finding-meta-pills { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
    .rule-mini { font-size: 0.76rem; font-weight: 700; }
    .endpoint-path { font-size: 0.84rem; font-weight: 600; word-break: break-all; }
    .finding-msg { margin: 0 0 10px; color: var(--text); font-size: 0.9rem; line-height: 1.55; }
    .finding-details-row { display: flex; flex-wrap: wrap; gap: 10px; font-size: 0.78rem; color: var(--muted); }
    .detail-chip strong { color: var(--text-secondary); }
    .evidence-box {
      margin-top: 10px;
      border: 1px solid var(--border);
      border-radius: 10px;
      background: var(--code-bg);
      overflow: hidden;
    }
    .evidence-box summary {
      cursor: pointer;
      padding: 7px 12px;
      font-size: 0.78rem;
      font-weight: 600;
      color: var(--accent);
      user-select: none;
    }
    .dev-guide {
      margin-top: 18px;
      background: var(--surface);
      border: 1px solid var(--border);
      border-left: 4px solid var(--accent);
      border-radius: 12px;
      box-shadow: var(--shadow-sm);
    }
    .dev-guide-summary {
      cursor: pointer;
      padding: 12px 18px;
      font-size: 0.88rem;
      font-weight: 700;
      color: var(--text);
      user-select: none;
    }
    .dev-guide-body {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(260px, 1fr));
      gap: 16px;
      padding: 4px 18px 16px;
      border-top: 1px solid var(--border);
    }
    .guide-col h3 { margin: 10px 0 4px; font-size: 0.86rem; color: var(--accent); }
    .guide-col p { margin: 0; font-size: 0.82rem; color: var(--text-secondary); line-height: 1.5; }
    .guidance-box {
      margin-top: 10px;
      padding: 10px 14px;
      border-radius: 10px;
      background: var(--accent-soft);
      border: 1px solid var(--border);
      font-size: 0.82rem;
      color: var(--text-secondary);
      display: flex;
      flex-direction: column;
      gap: 4px;
    }
    .guidance-box strong { color: var(--text); }
    .repro-box {
      margin-top: 10px;
      border: 1px solid var(--border-strong);
      border-radius: 10px;
      background: var(--surface-alt);
      overflow: hidden;
    }
    .repro-box summary {
      cursor: pointer;
      padding: 8px 12px;
      font-size: 0.8rem;
      font-weight: 700;
      color: var(--text);
      user-select: none;
    }
    .persona-inline {
      font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
      font-size: 0.74rem;
      padding: 2px 7px;
      border-radius: 999px;
      background: var(--surface);
      border: 1px solid var(--border-strong);
      color: var(--accent);
    }
    .repro-body { border-top: 1px solid var(--border); background: var(--code-bg); }
    .repro-tabs {
      display: flex;
      align-items: center;
      gap: 6px;
      padding: 7px 10px;
      background: var(--surface-alt);
      border-bottom: 1px solid var(--border);
      flex-wrap: wrap;
    }
    .repro-tab {
      appearance: none;
      border: 1px solid transparent;
      background: transparent;
      color: var(--muted);
      font-size: 0.74rem;
      font-weight: 700;
      padding: 4px 10px;
      border-radius: 6px;
      cursor: pointer;
    }
    .repro-tab.active {
      background: var(--surface);
      color: var(--accent);
      border-color: var(--border-strong);
    }
    .repro-copy { margin-left: auto; }
    .repro-code {
      margin: 0;
      padding: 12px 14px;
      white-space: pre-wrap;
      word-break: break-word;
      font-size: 0.77rem;
      line-height: 1.5;
      max-height: 300px;
      overflow-y: auto;
    }
    .repro-code code { background: transparent; padding: 0; }
    .evidence-pre-wrap { position: relative; border-top: 1px solid var(--border); padding: 10px 12px; }
    .copy-inline { position: absolute; top: 8px; right: 10px; }
    .evidence-pre-wrap pre {
      margin: 0;
      padding-right: 60px;
      white-space: pre-wrap;
      word-break: break-word;
      font-size: 0.78rem;
      line-height: 1.5;
      max-height: 280px;
      overflow-y: auto;
    }
    .evidence-pre-wrap pre code { background: transparent; padding: 0; }
    .table-wrap {
      overflow-x: auto;
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: 14px;
      box-shadow: var(--shadow-sm);
      max-height: 620px;
      overflow-y: auto;
    }
    table { width: 100%; border-collapse: collapse; font-size: 0.86rem; }
    th, td { padding: 11px 14px; text-align: left; border-bottom: 1px solid var(--border); vertical-align: middle; }
    thead th {
      position: sticky;
      top: 0;
      z-index: 5;
      background: var(--surface-alt);
      font-size: 0.74rem;
      font-weight: 700;
      text-transform: uppercase;
      letter-spacing: 0.05em;
      color: var(--muted);
      border-bottom: 1px solid var(--border-strong);
    }
    tbody tr:hover { background: var(--surface-hover); }
    tbody tr:last-child td { border-bottom: none; }
    code {
      font-family: "JetBrains Mono", ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
      font-size: 0.8rem;
      background: var(--code-bg);
      color: var(--code-fg);
      padding: 2px 6px;
      border-radius: 6px;
    }
    .route-code { word-break: break-all; }
    .auth-text { font-size: 0.82rem; color: var(--text-secondary); }
    .muted-note { font-size: 0.76rem; color: var(--muted); margin-left: 4px; }
    .method-badge {
      display: inline-block;
      font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
      font-weight: 800;
      font-size: 0.72rem;
      padding: 3px 8px;
      border-radius: 6px;
      letter-spacing: 0.03em;
      min-width: 58px;
      text-align: center;
    }
    .m-get { background: #dcfce7; color: #166534; }
    .m-post { background: #dbeafe; color: #1d4ed8; }
    .m-put { background: #fef3c7; color: #b45309; }
    .m-patch { background: #f3e8ff; color: #7e22ce; }
    .m-delete { background: #fee2e2; color: #b91c1c; }
    .m-other { background: var(--surface-alt); color: var(--text-secondary); border: 1px solid var(--border); }
    [data-theme="dark"] .m-get { background: #052e16; color: #4ade80; }
    [data-theme="dark"] .m-post { background: #172554; color: #60a5fa; }
    [data-theme="dark"] .m-put { background: #451a03; color: #fbbf24; }
    [data-theme="dark"] .m-patch { background: #3b0764; color: #c084fc; }
    [data-theme="dark"] .m-delete { background: #450a0a; color: #f87171; }
    .pill {
      display: inline-block;
      padding: 3px 10px;
      border-radius: 999px;
      font-size: 0.74rem;
      font-weight: 700;
      white-space: nowrap;
      border: 1px solid transparent;
    }
    .pill-pass { background: var(--pass-bg); color: var(--pass-fg); }
    .pill-rule { background: var(--fail-bg); color: var(--fail-fg); margin: 2px 4px 2px 0; cursor: pointer; }
    .pill-rule:hover { filter: brightness(0.95); }
    .sev-critical { background: var(--crit-bg); color: var(--crit-fg); border-color: var(--crit-border); }
    .sev-high { background: var(--high-bg); color: var(--high-fg); border-color: var(--high-border); }
    .sev-medium { background: var(--med-bg); color: var(--med-fg); border-color: var(--med-border); }
    .sev-low { background: var(--low-bg); color: var(--low-fg); border-color: var(--low-border); }
    .sev-info { background: var(--info-bg); color: var(--info-fg); border-color: var(--info-border); }
    .status-blocking { background: var(--fail-bg); color: var(--fail-fg); border-color: var(--crit-border); }
    .status-suppressed { background: var(--sup-bg); color: var(--sup-fg); border-color: var(--sup-border); }
    .status-verified { background: var(--ver-bg); color: var(--ver-fg); border-color: var(--ver-border); }
    .taxonomy { font-size: 0.76rem; color: var(--muted); font-weight: 500; }
    .flow-cards { display: flex; flex-direction: column; gap: 12px; }
    .flow-card {
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: 14px;
      padding: 16px 20px;
      box-shadow: var(--shadow-sm);
    }
    .flow-card-head { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; margin-bottom: 12px; }
    .seed-chip { margin-left: auto; font-size: 0.78rem; color: var(--muted); }
    .flow-steps { margin: 0; padding: 0; list-style: none; display: flex; flex-direction: column; gap: 8px; }
    .flow-step {
      display: flex;
      align-items: center;
      gap: 8px;
      flex-wrap: wrap;
      padding: 8px 12px;
      background: var(--surface-alt);
      border: 1px solid var(--border);
      border-radius: 10px;
      font-size: 0.82rem;
    }
    .step-label { font-weight: 700; color: var(--accent); }
    .persona-chip {
      font-size: 0.72rem;
      font-weight: 700;
      padding: 2px 8px;
      border-radius: 999px;
      background: var(--surface);
      border: 1px solid var(--border-strong);
      color: var(--text-secondary);
    }
    .empty-state {
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: 14px;
      padding: 36px 24px;
      text-align: center;
      color: var(--muted);
    }
    .empty-icon { font-size: 2rem; margin-bottom: 8px; }
    .empty-state h3 { margin: 0 0 6px; color: var(--text); }
    .empty-state p { margin: 0; font-size: 0.88rem; }
    .empty-cell { text-align: center; color: var(--muted); padding: 24px; }
    .hidden { display: none !important; }
    .footer {
      margin-top: 36px;
      padding-top: 18px;
      border-top: 1px solid var(--border);
      color: var(--muted);
      font-size: 0.8rem;
      text-align: center;
    }
    @media print {
      .topbar, .toolbar, .copy-btn { display: none !important; }
      .table-wrap { max-height: none; overflow: visible; }
      body { background: #fff; color: #000; }
    }
  </style>
""");
    }

    private static void AppendScripts(StringBuilder sb)
    {
        sb.AppendLine("""
  <script>
    (function () {
      var root = document.documentElement;
      try {
        var saved = localStorage.getItem('muonroi-sec-theme');
        if (saved === 'dark' || saved === 'light') {
          root.setAttribute('data-theme', saved);
        } else if (window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches) {
          root.setAttribute('data-theme', 'dark');
        }
      } catch (e) { console.debug('[HtmlExecutiveReportWriter] localStorage read failed:', e && e.message ? e.message : e); }

      var themeBtn = document.getElementById('theme-toggle');
      if (themeBtn) {
        themeBtn.addEventListener('click', function () {
          var next = root.getAttribute('data-theme') === 'dark' ? 'light' : 'dark';
          root.setAttribute('data-theme', next);
          try { localStorage.setItem('muonroi-sec-theme', next); } catch (e) { console.debug('[HtmlExecutiveReportWriter] localStorage write failed:', e && e.message ? e.message : e); }
        });
      }

      document.querySelectorAll('.tab-btn').forEach(function (btn) {
        btn.addEventListener('click', function () {
          document.querySelectorAll('.tab-btn').forEach(function (b) {
            b.classList.remove('active');
            b.setAttribute('aria-selected', 'false');
          });
          btn.classList.add('active');
          btn.setAttribute('aria-selected', 'true');
          var targetId = btn.getAttribute('data-tab-target');
          var el = targetId ? document.getElementById(targetId) : null;
          if (el) el.scrollIntoView({ behavior: 'smooth', block: 'start' });
        });
      });

      document.querySelectorAll('.copy-btn').forEach(function (btn) {
        btn.addEventListener('click', function () {
          var text = btn.getAttribute('data-copy') || '';
          if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(text).then(function () {
              var old = btn.textContent;
              btn.textContent = 'Copied!';
              setTimeout(function () { btn.textContent = old; }, 1400);
            });
          }
        });
      });

      var searchInput = document.getElementById('finding-search');
      var sevFilter = document.getElementById('severity-filter');
      var ruleFilter = document.getElementById('rule-filter');
      var statusFilter = document.getElementById('status-filter');
      var counterEl = document.getElementById('findings-counter');
      var noMatchEl = document.getElementById('findings-no-match');
      var cards = Array.prototype.slice.call(document.querySelectorAll('.finding-card'));
      var groups = Array.prototype.slice.call(document.querySelectorAll('.rule-group'));

      function applyFindingFilters() {
        var q = (searchInput ? searchInput.value : '').trim().toLowerCase();
        var sev = sevFilter ? sevFilter.value : 'ALL';
        var rule = ruleFilter ? ruleFilter.value : 'ALL';
        var status = statusFilter ? statusFilter.value : 'ALL';
        var shown = 0;

        groups.forEach(function (g) {
          var groupShown = 0;
          g.querySelectorAll('.finding-card').forEach(function (c) {
            var okSev = sev === 'ALL' || c.getAttribute('data-severity') === sev;
            var okRule = rule === 'ALL' || c.getAttribute('data-rule') === rule;
            var okStatus = status === 'ALL' || c.getAttribute('data-status') === status;
            var okSearch = !q || (c.getAttribute('data-search') || '').indexOf(q) !== -1;
            var visible = okSev && okRule && okStatus && okSearch;
            c.classList.toggle('hidden', !visible);
            if (visible) { groupShown++; shown++; }
          });
          g.classList.toggle('hidden', groupShown === 0);
          var badge = g.querySelector('[data-group-count]');
          if (badge) badge.textContent = groupShown + (groupShown === 1 ? ' finding' : ' findings');
        });

        if (counterEl) counterEl.textContent = 'Showing ' + shown + ' of ' + cards.length + ' findings';
        if (noMatchEl) noMatchEl.classList.toggle('hidden', shown > 0 || cards.length === 0);
      }

      [searchInput, sevFilter, ruleFilter, statusFilter].forEach(function (el) {
        if (el) el.addEventListener('input', applyFindingFilters);
        if (el) el.addEventListener('change', applyFindingFilters);
      });

      var resetBtn = document.getElementById('reset-filters');
      if (resetBtn) {
        resetBtn.addEventListener('click', function () {
          if (searchInput) searchInput.value = '';
          if (sevFilter) sevFilter.value = 'ALL';
          if (ruleFilter) ruleFilter.value = 'ALL';
          if (statusFilter) statusFilter.value = 'ALL';
          applyFindingFilters();
        });
      }

      var expandBtn = document.getElementById('toggle-expand-all');
      if (expandBtn) {
        expandBtn.addEventListener('click', function () {
          var anyClosed = groups.some(function (g) { return !g.classList.contains('hidden') && !g.open; });
          groups.forEach(function (g) { if (!g.classList.contains('hidden')) g.open = anyClosed; });
        });
      }

      document.querySelectorAll('[data-quick-filter]').forEach(function (btn) {
        btn.addEventListener('click', function () {
          var val = btn.getAttribute('data-quick-filter') || '';
          if (val.indexOf('STATUS:') === 0) {
            if (sevFilter) sevFilter.value = 'ALL';
            if (statusFilter) statusFilter.value = val.substring(7);
          } else {
            if (statusFilter) statusFilter.value = 'ALL';
            if (sevFilter) sevFilter.value = val;
          }
          if (ruleFilter) ruleFilter.value = 'ALL';
          applyFindingFilters();
          groups.forEach(function (g) { if (!g.classList.contains('hidden')) g.open = true; });
          var sec = document.getElementById('sec-findings');
          if (sec) sec.scrollIntoView({ behavior: 'smooth', block: 'start' });
        });
      });

      document.querySelectorAll('.rule-jump').forEach(function (btn) {
        btn.addEventListener('click', function () {
          var ruleId = btn.getAttribute('data-jump-rule') || 'ALL';
          if (ruleFilter) ruleFilter.value = ruleId;
          if (sevFilter) sevFilter.value = 'ALL';
          if (statusFilter) statusFilter.value = 'ALL';
          applyFindingFilters();
          groups.forEach(function (g) { if (!g.classList.contains('hidden')) g.open = true; });
          var sec = document.getElementById('sec-findings');
          if (sec) sec.scrollIntoView({ behavior: 'smooth', block: 'start' });
        });
      });

      document.querySelectorAll('.repro-box').forEach(function (box) {
        var tabs = box.querySelectorAll('.repro-tab');
        var panes = box.querySelectorAll('[data-repro-pane]');
        var copies = box.querySelectorAll('.repro-copy');
        tabs.forEach(function (tab, idx) {
          tab.addEventListener('click', function () {
            var mode = tab.getAttribute('data-repro-mode');
            tabs.forEach(function (t) { t.classList.toggle('active', t === tab); });
            panes.forEach(function (p) { p.classList.toggle('hidden', p.getAttribute('data-repro-pane') !== mode); });
            copies.forEach(function (c, cIdx) { c.classList.toggle('hidden', cIdx !== idx); });
          });
        });
      });

      var matrixSearch = document.getElementById('matrix-search');
      var matrixStatus = document.getElementById('matrix-status-filter');
      var matrixRows = Array.prototype.slice.call(document.querySelectorAll('#endpoint-matrix-table tbody tr[data-matrix-state]'));
      function applyMatrixFilters() {
        var q = (matrixSearch ? matrixSearch.value : '').trim().toLowerCase();
        var st = matrixStatus ? matrixStatus.value : 'ALL';
        matrixRows.forEach(function (tr) {
          var okSt = st === 'ALL' || tr.getAttribute('data-matrix-state') === st;
          var okQ = !q || (tr.getAttribute('data-matrix-search') || '').indexOf(q) !== -1;
          tr.classList.toggle('hidden', !(okSt && okQ));
        });
      }
      if (matrixSearch) matrixSearch.addEventListener('input', applyMatrixFilters);
      if (matrixStatus) matrixStatus.addEventListener('change', applyMatrixFilters);
    })();
  </script>
""");
    }
}
