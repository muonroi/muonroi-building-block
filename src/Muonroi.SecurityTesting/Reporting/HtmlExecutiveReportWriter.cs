namespace Muonroi.SecurityTesting.Reporting;

/// <summary>
/// Generates a self-contained, XSS-hardened HTML5 executive security report from an <see cref="MSecurityAuditReport"/>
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
    /// <returns>Complete HTML5 document text with inline CSS and HTML-encoded data.</returns>
    public string BuildHtml(MSecurityAuditReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        MApiSecurityGraph graph = report.Graph ?? new MApiSecurityGraph();
        MSecurityCoverageAxisReport coverage = report.Coverage ?? new MSecurityCoverageAxisReport();
        IReadOnlyList<MSecurityFinding> findings = report.Findings ?? [];
        IReadOnlyList<MApiSecurityEndpointNode> endpoints = graph.Endpoints ?? [];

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
        int blockingCount = findings.Count(static f => !f.IsSuppressedByBaseline && !f.IsBehavioralVerified);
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

        List<MSecurityFinding> orderedFindings = findings
            .OrderBy(static f => GetStatusSortOrder(f))
            .ThenByDescending(static f => (int)f.Severity)
            .ThenBy(static f => f.RuleId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static f => f.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        StringBuilder sb = new(16384);
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\" />");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\" />");
        sb.Append("  <title>Security Audit Executive Report — ").Append(Encode(appName)).AppendLine("</title>");
        AppendStyles(sb);
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("  <div class=\"container\">");

        // Header
        sb.AppendLine("    <header class=\"hero\">");
        sb.AppendLine("      <div class=\"hero-main\">");
        sb.AppendLine("        <p class=\"eyebrow\">Muonroi SecurityTesting Executive Report</p>");
        sb.Append("        <h1>").Append(Encode(appName)).AppendLine("</h1>");
        sb.Append("        <p class=\"meta\">Generated: <strong>").Append(Encode(timestampUtc))
            .Append("</strong> &middot; Environment: <strong>").Append(Encode(environmentName))
            .Append("</strong> &middot; Blocking Findings: <strong>")
            .Append(blockingCount.ToString(CultureInfo.InvariantCulture))
            .AppendLine("</strong></p>");
        sb.AppendLine("      </div>");
        sb.AppendLine("      <div class=\"hero-badges\">");
        if (hasBlockingFailures)
        {
            sb.Append("        <span class=\"gate-badge gate-fail\" data-gate=\"FAIL\">GATE: FAIL (")
                .Append(blockingCount.ToString(CultureInfo.InvariantCulture))
                .AppendLine(" blocking)</span>");
        }
        else
        {
            sb.AppendLine("        <span class=\"gate-badge gate-pass\" data-gate=\"PASS\">GATE: PASS</span>");
        }

        if (!string.IsNullOrWhiteSpace(report.EvidencePackSha256))
        {
            sb.AppendLine("        <div class=\"evidence-badge\" data-evidence-pack=\"sha256\">");
            sb.AppendLine("          <span class=\"evidence-label\">SHA-256 Tamper-Evident Evidence Pack</span>");
            sb.Append("          <code class=\"evidence-hash\">").Append(Encode(report.EvidencePackSha256)).AppendLine("</code>");
            if (!string.IsNullOrWhiteSpace(report.EvidencePackFilePath))
            {
                sb.Append("          <span class=\"evidence-path\">").Append(Encode(report.EvidencePackFilePath)).AppendLine("</span>");
            }

            sb.AppendLine("        </div>");
        }

        sb.AppendLine("      </div>");
        sb.AppendLine("    </header>");

        // 8-Axis Security Coverage KPI Cards
        IReadOnlyList<SecurityFlowTranscript> flowTranscripts = report.FlowTranscripts ?? [];
        sb.AppendLine("    <section class=\"section\" aria-label=\"Coverage KPIs\">");
        sb.AppendLine("      <h2>8-Axis Security Coverage</h2>");
        sb.AppendLine("      <div class=\"kpi-grid\">");
        AppendKpiCard(sb, "Total Endpoints", coverage.TotalEndpoints, "kpi-neutral");
        AppendKpiCard(sb, "Boundary Mutations", coverage.BoundaryMutationsExecuted, "kpi-neutral");
        AppendKpiCard(sb, "Persona Probes", coverage.PersonaProbesExecuted, "kpi-neutral");
        AppendKpiCard(sb, "IAST Probes", coverage.IastProbesExecuted, "kpi-neutral");
        AppendKpiCard(sb, "Business-Logic Probes", coverage.BusinessLogicProbesExecuted, "kpi-neutral");
        AppendKpiCard(sb, "Combinatorial Flow Chains", coverage.SimulationFlowChainsExecuted, "kpi-neutral");
        AppendKpiCard(
            sb,
            "Shrunk Flow Transcripts",
            flowTranscripts.Count,
            flowTranscripts.Count > 0 ? "kpi-danger" : "kpi-success");
        AppendKpiCard(
            sb,
            "Unhandled 5xx",
            coverage.UnhandledServerErrors,
            coverage.UnhandledServerErrors > 0 ? "kpi-danger" : "kpi-success");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </section>");

        // Severity Distribution Summary
        sb.AppendLine("    <section class=\"section\" aria-label=\"Severity Distribution\">");
        sb.AppendLine("      <h2>Severity Distribution</h2>");
        sb.AppendLine("      <div class=\"severity-strip\">");
        AppendSeveritySummaryPill(sb, "Critical", criticalCount, "sev-critical");
        AppendSeveritySummaryPill(sb, "High", highCount, "sev-high");
        AppendSeveritySummaryPill(sb, "Medium", mediumCount, "sev-medium");
        AppendSeveritySummaryPill(sb, "Low", lowCount, "sev-low");
        AppendSeveritySummaryPill(sb, "Info", infoCount, "sev-info");
        AppendSeveritySummaryPill(sb, "Baseline-Suppressed", suppressedCount, "status-suppressed");
        AppendSeveritySummaryPill(sb, "Behavioral-Verified", behavioralVerifiedCount, "status-verified");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </section>");

        // Endpoint x Finding Matrix
        sb.AppendLine("    <section class=\"section\" aria-label=\"Endpoint Finding Matrix\">");
        sb.AppendLine("      <h2>Endpoint &times; Finding Matrix</h2>");
        sb.AppendLine("      <div class=\"table-wrap\">");
        sb.AppendLine("        <table>");
        sb.AppendLine("          <thead>");
        sb.AppendLine("            <tr>");
        sb.AppendLine("              <th>Method</th>");
        sb.AppendLine("              <th>Route</th>");
        sb.AppendLine("              <th>Auth Status</th>");
        sb.AppendLine("              <th>Triggered Rules</th>");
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

                findingsByEndpoint.TryGetValue(endpoint.EndpointId, out List<MSecurityFinding>? endpointFindings);
                List<MSecurityFinding> blockingEndpointFindings = endpointFindings is null
                    ? []
                    : endpointFindings.Where(static f => !f.IsSuppressedByBaseline && !f.IsBehavioralVerified).ToList();

                sb.AppendLine("            <tr>");
                sb.Append("              <td><span class=\"method-badge\">").Append(Encode(method)).AppendLine("</span></td>");
                sb.Append("              <td><code>").Append(Encode(route)).AppendLine("</code></td>");
                sb.Append("              <td>").Append(Encode(authStatus)).AppendLine("</td>");
                sb.Append("              <td>");
                if (blockingEndpointFindings.Count == 0)
                {
                    sb.Append("<span class=\"pill pill-pass\">PASS</span>");
                    if (endpointFindings is not null && endpointFindings.Count > 0)
                    {
                        string nonBlockingNotes = string.Join(
                            ", ",
                            endpointFindings
                                .Select(static f => $"{f.RuleId} ({GetStatusLabel(f)})")
                                .Distinct(StringComparer.OrdinalIgnoreCase));
                        sb.Append(" <span class=\"muted\">").Append(Encode(nonBlockingNotes)).Append("</span>");
                    }
                }
                else
                {
                    IEnumerable<string> distinctRules = blockingEndpointFindings
                        .Select(static f => f.RuleId)
                        .Where(static r => !string.IsNullOrWhiteSpace(r))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(static r => r, StringComparer.OrdinalIgnoreCase);

                    foreach (string ruleId in distinctRules)
                    {
                        sb.Append("<span class=\"pill pill-rule\">").Append(Encode(ruleId)).Append("</span> ");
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

        // Detailed Findings Table
        sb.AppendLine("    <section class=\"section\" aria-label=\"Detailed Findings\">");
        sb.AppendLine("      <h2>Detailed Findings</h2>");
        sb.AppendLine("      <div class=\"table-wrap\">");
        sb.AppendLine("        <table>");
        sb.AppendLine("          <thead>");
        sb.AppendLine("            <tr>");
        sb.AppendLine("              <th>RuleId</th>");
        sb.AppendLine("              <th>Severity</th>");
        sb.AppendLine("              <th>OWASP API 2023 / Top 10:2025 / CWE</th>");
        sb.AppendLine("              <th>Endpoint</th>");
        sb.AppendLine("              <th>Location</th>");
        sb.AppendLine("              <th>Message</th>");
        sb.AppendLine("              <th>Evidence</th>");
        sb.AppendLine("              <th>Status</th>");
        sb.AppendLine("            </tr>");
        sb.AppendLine("          </thead>");
        sb.AppendLine("          <tbody>");
        if (orderedFindings.Count == 0)
        {
            sb.AppendLine("            <tr><td colspan=\"8\" class=\"empty-cell\">No security findings detected.</td></tr>");
        }
        else
        {
            foreach (MSecurityFinding finding in orderedFindings)
            {
                string taxonomy = FormatTaxonomy(finding);
                string location = FormatLocation(finding);
                string evidence = string.IsNullOrWhiteSpace(finding.Evidence) ? "-" : finding.Evidence;
                string statusLabel = GetStatusLabel(finding);
                string statusCss = GetStatusCssClass(finding);
                string severityCss = GetSeverityCssClass(finding.Severity);

                sb.AppendLine("            <tr>");
                sb.Append("              <td><code>").Append(Encode(finding.RuleId)).AppendLine("</code></td>");
                sb.Append("              <td><span class=\"pill ").Append(severityCss).Append("\">")
                    .Append(Encode(finding.Severity.ToString())).AppendLine("</span></td>");
                sb.Append("              <td><span class=\"taxonomy\">").Append(Encode(taxonomy)).AppendLine("</span></td>");
                sb.Append("              <td><code>").Append(Encode(finding.EndpointId)).AppendLine("</code></td>");
                sb.Append("              <td><code class=\"wrap\">").Append(Encode(location)).AppendLine("</code></td>");
                sb.Append("              <td class=\"wrap\">").Append(Encode(finding.Message)).AppendLine("</td>");
                sb.Append("              <td class=\"wrap\"><code>").Append(Encode(evidence)).AppendLine("</code></td>");
                sb.Append("              <td><span class=\"pill ").Append(statusCss).Append("\">")
                    .Append(Encode(statusLabel)).AppendLine("</span></td>");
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
            sb.AppendLine("    <section class=\"section\" aria-label=\"Deep Simulation Multi-Step Flow Transcripts\">");
            sb.AppendLine("      <h2>Deep Runtime Simulation &mdash; Multi-Step Combinatorial Attack Chains</h2>");
            sb.AppendLine("      <div class=\"table-wrap\">");
            sb.AppendLine("        <table>");
            sb.AppendLine("          <thead>");
            sb.AppendLine("            <tr>");
            sb.AppendLine("              <th>Rule</th>");
            sb.AppendLine("              <th>Chain</th>");
            sb.AppendLine("              <th>Seed</th>");
            sb.AppendLine("              <th>Minimal Shrunk Steps</th>");
            sb.AppendLine("            </tr>");
            sb.AppendLine("          </thead>");
            sb.AppendLine("          <tbody>");
            foreach (SecurityFlowTranscript transcript in flowTranscripts)
            {
                IReadOnlyList<SecurityFlowStepRecord> steps = transcript.MinimalShrunkSteps.Count > 0
                    ? transcript.MinimalShrunkSteps
                    : transcript.OriginalSteps;
                string stepSummary = string.Join(
                    " -> ",
                    steps.Select(static s => $"[{s.ChainLabel ?? $"Step{s.StepIndex + 1}"}:{s.Persona}] {s.Method} {s.RequestUri} => HTTP {s.StatusCode}"));

                sb.AppendLine("            <tr>");
                sb.Append("              <td><code>").Append(Encode(transcript.RuleId)).AppendLine("</code></td>");
                sb.Append("              <td class=\"wrap\"><code>").Append(Encode(transcript.ChainName)).AppendLine("</code></td>");
                sb.Append("              <td><code>0x").Append(Encode(transcript.Seed.ToString("X16", CultureInfo.InvariantCulture))).AppendLine("</code></td>");
                sb.Append("              <td class=\"wrap\"><code>").Append(Encode(stepSummary)).AppendLine("</code></td>");
                sb.AppendLine("            </tr>");
            }

            sb.AppendLine("          </tbody>");
            sb.AppendLine("        </table>");
            sb.AppendLine("      </div>");
            sb.AppendLine("    </section>");
        }

        sb.AppendLine("    <footer class=\"footer\">");
        sb.AppendLine("      Generated by <strong>Muonroi.SecurityTesting</strong> &middot; Self-contained HTML5 Executive Report");
        sb.AppendLine("    </footer>");
        sb.AppendLine("  </div>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");

        return sb.ToString();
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

    private static void AppendKpiCard(StringBuilder sb, string label, int value, string accentClass)
    {
        sb.Append("        <div class=\"kpi-card ").Append(accentClass).AppendLine("\">");
        sb.Append("          <div class=\"kpi-label\">").Append(Encode(label)).AppendLine("</div>");
        sb.Append("          <div class=\"kpi-value\">").Append(value.ToString(CultureInfo.InvariantCulture)).AppendLine("</div>");
        sb.AppendLine("        </div>");
    }

    private static void AppendSeveritySummaryPill(StringBuilder sb, string label, int count, string cssClass)
    {
        sb.Append("        <div class=\"sev-card ").Append(cssClass).AppendLine("\">");
        sb.Append("          <span class=\"sev-name\">").Append(Encode(label)).AppendLine("</span>");
        sb.Append("          <strong class=\"sev-count\">").Append(count.ToString(CultureInfo.InvariantCulture)).AppendLine("</strong>");
        sb.AppendLine("        </div>");
    }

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
    :root {
      color-scheme: light dark;
      --bg: #0f172a;
      --surface: #1e293b;
      --surface-alt: #162033;
      --border: #334155;
      --text: #f1f5f9;
      --muted: #94a3b8;
      --code-bg: #0b1220;
      --pass-bg: #064e3b;
      --pass-fg: #6ee7b7;
      --fail-bg: #7f1d1d;
      --fail-fg: #fecaca;
      --crit-bg: #7f1d1d;
      --crit-fg: #fca5a5;
      --high-bg: #7c2d12;
      --high-fg: #fdba74;
      --med-bg: #713f12;
      --med-fg: #fde047;
      --low-bg: #1e3a8a;
      --low-fg: #93c5fd;
      --info-bg: #334155;
      --info-fg: #cbd5e1;
      --sup-bg: #3b0764;
      --sup-fg: #d8b4fe;
      --ver-bg: #065f46;
      --ver-fg: #a7f3d0;
    }
    @media (prefers-color-scheme: light) {
      :root {
        --bg: #f8fafc;
        --surface: #ffffff;
        --surface-alt: #f1f5f9;
        --border: #cbd5e1;
        --text: #0f172a;
        --muted: #475569;
        --code-bg: #f1f5f9;
        --pass-bg: #dcfce7;
        --pass-fg: #166534;
        --fail-bg: #fee2e2;
        --fail-fg: #991b1b;
        --crit-bg: #fee2e2;
        --crit-fg: #991b1b;
        --high-bg: #ffedd5;
        --high-fg: #9a3412;
        --med-bg: #fef9c3;
        --med-fg: #854d0e;
        --low-bg: #dbeafe;
        --low-fg: #1e40af;
        --info-bg: #e2e8f0;
        --info-fg: #334155;
        --sup-bg: #f3e8ff;
        --sup-fg: #6b21a8;
        --ver-bg: #d1fae5;
        --ver-fg: #065f46;
      }
    }
    * { box-sizing: border-box; }
    body {
      margin: 0;
      font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, Inter, Helvetica, Arial, sans-serif;
      background: var(--bg);
      color: var(--text);
      line-height: 1.5;
    }
    .container { max-width: 1380px; margin: 0 auto; padding: 28px 20px 48px; }
    .hero {
      display: flex;
      flex-wrap: wrap;
      justify-content: space-between;
      align-items: flex-start;
      gap: 16px;
      padding: 24px;
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: 14px;
    }
    .eyebrow { margin: 0 0 6px; font-size: 0.78rem; text-transform: uppercase; letter-spacing: 0.08em; color: var(--muted); }
    .hero h1 { margin: 0 0 8px; font-size: 1.75rem; line-height: 1.2; }
    .meta { margin: 0; color: var(--muted); font-size: 0.92rem; }
    .hero-badges { display: flex; flex-direction: column; align-items: flex-end; gap: 10px; max-width: 100%; }
    .gate-badge {
      display: inline-block;
      padding: 8px 16px;
      border-radius: 999px;
      font-weight: 700;
      font-size: 0.9rem;
      letter-spacing: 0.04em;
    }
    .gate-pass { background: var(--pass-bg); color: var(--pass-fg); }
    .gate-fail { background: var(--fail-bg); color: var(--fail-fg); }
    .evidence-badge {
      display: flex;
      flex-direction: column;
      gap: 4px;
      padding: 10px 14px;
      background: var(--surface-alt);
      border: 1px solid var(--border);
      border-radius: 10px;
      max-width: 520px;
    }
    .evidence-label { font-size: 0.72rem; text-transform: uppercase; letter-spacing: 0.06em; color: var(--muted); font-weight: 600; }
    .evidence-hash { font-size: 0.78rem; word-break: break-all; }
    .evidence-path { font-size: 0.75rem; color: var(--muted); word-break: break-all; }
    .section { margin-top: 26px; }
    .section h2 { margin: 0 0 12px; font-size: 1.15rem; font-weight: 700; }
    .kpi-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(185px, 1fr)); gap: 14px; }
    .kpi-card {
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: 12px;
      padding: 16px 18px;
    }
    .kpi-label { font-size: 0.82rem; color: var(--muted); margin-bottom: 6px; }
    .kpi-value { font-size: 1.75rem; font-weight: 800; }
    .kpi-danger .kpi-value { color: var(--fail-fg); }
    .kpi-success .kpi-value { color: var(--pass-fg); }
    .severity-strip { display: grid; grid-template-columns: repeat(auto-fit, minmax(150px, 1fr)); gap: 10px; }
    .sev-card {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: 12px 14px;
      border-radius: 10px;
      font-size: 0.88rem;
      border: 1px solid var(--border);
    }
    .sev-count { font-size: 1.15rem; }
    .table-wrap {
      overflow-x: auto;
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: 12px;
    }
    table { width: 100%; border-collapse: collapse; font-size: 0.88rem; }
    th, td { padding: 11px 13px; text-align: left; border-bottom: 1px solid var(--border); vertical-align: top; }
    thead th { background: var(--surface-alt); font-size: 0.78rem; text-transform: uppercase; letter-spacing: 0.05em; color: var(--muted); }
    tbody tr:last-child td { border-bottom: none; }
    code {
      font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
      font-size: 0.82rem;
      background: var(--code-bg);
      padding: 2px 5px;
      border-radius: 5px;
    }
    .wrap { word-break: break-word; overflow-wrap: anywhere; max-width: 340px; }
    .method-badge {
      display: inline-block;
      font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
      font-weight: 700;
      font-size: 0.78rem;
      padding: 3px 8px;
      border-radius: 6px;
      background: var(--surface-alt);
      border: 1px solid var(--border);
    }
    .pill {
      display: inline-block;
      padding: 3px 9px;
      border-radius: 999px;
      font-size: 0.76rem;
      font-weight: 700;
      white-space: nowrap;
    }
    .pill-pass { background: var(--pass-bg); color: var(--pass-fg); }
    .pill-rule { background: var(--fail-bg); color: var(--fail-fg); margin: 2px 4px 2px 0; }
    .sev-critical { background: var(--crit-bg); color: var(--crit-fg); }
    .sev-high { background: var(--high-bg); color: var(--high-fg); }
    .sev-medium { background: var(--med-bg); color: var(--med-fg); }
    .sev-low { background: var(--low-bg); color: var(--low-fg); }
    .sev-info { background: var(--info-bg); color: var(--info-fg); }
    .status-blocking { background: var(--fail-bg); color: var(--fail-fg); }
    .status-suppressed { background: var(--sup-bg); color: var(--sup-fg); }
    .status-verified { background: var(--ver-bg); color: var(--ver-fg); }
    .taxonomy { font-size: 0.82rem; color: var(--muted); white-space: nowrap; }
    .muted { color: var(--muted); font-size: 0.8rem; }
    .empty-cell { text-align: center; color: var(--muted); padding: 24px; }
    .footer { margin-top: 28px; text-align: center; font-size: 0.82rem; color: var(--muted); }
  </style>
""");
    }
}
