namespace Muonroi.SecurityTesting.Reporting;

/// <summary>
/// Exports actionable, ready-to-run security finding reproducers from an <see cref="MSecurityAuditReport"/>
/// in three developer-native formats: VS Code / JetBrains <c>.http</c>, POSIX <c>curl</c> shell script (<c>.sh</c>),
/// and a compilable xUnit C# regression test class.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class SecurityFindingReproducerWriter
{
    private const string DefaultBaseUrl = "http://localhost:5000";

    private static readonly Regex RoutePlaceholderRegex = new(
        @"\{(\*{1,2})?([^}:?*=]+)(?::([^}?=]+))?(\?)?(?:=[^}]+)?\}",
        RegexOptions.Compiled);

    private static readonly Regex InvalidIdentifierCharRegex = new(
        @"[^A-Za-z0-9_]+",
        RegexOptions.Compiled);

    private static readonly Regex QuotedPropertyOrFieldRegex = new(
        @"(?:property|field)\s+'([A-Za-z0-9_.]+)'",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QuotedDriftOnFieldRegex = new(
        @"(?:drift|risk)\s+on\s+'([A-Za-z0-9_.]+)'",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex IdentifierWordBoundaryRegex = new(
        @"[A-Z]+(?=[A-Z][a-z]|\d|$)|[A-Z]?[a-z]+|\d+",
        RegexOptions.Compiled);

    private static readonly Regex AnchoredLiteralAlternationRegex = new(
        @"^\^?\(([A-Za-z0-9_\-]+)(?:\|[A-Za-z0-9_\-]+)+\)\$?$",
        RegexOptions.Compiled);

    private static readonly HashSet<string> RangeStartTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "start", "starts", "from", "min", "minimum", "begin", "begins", "lower", "since"
    };

    private static readonly HashSet<string> RangeEndTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "end", "ends", "to", "max", "maximum", "finish", "finishes", "upper", "until", "thru", "through"
    };

    private static readonly HashSet<string> ValidHttpMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"
    };

    private static readonly HashSet<string> BodyHttpMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "POST", "PUT", "PATCH"
    };

    private readonly ILogger<SecurityFindingReproducerWriter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityFindingReproducerWriter"/> class.
    /// </summary>
    /// <param name="logger">Optional structured logger.</param>
    public SecurityFindingReproducerWriter(ILogger<SecurityFindingReproducerWriter>? logger = null)
    {
        _logger = logger ?? NullLogger<SecurityFindingReproducerWriter>.Instance;
    }

    /// <summary>
    /// Generates a VS Code REST Client / JetBrains <c>.http</c> file with ready-to-run HTTP requests
    /// for every unsuppressed, non-behavioral-verified blocking finding in <paramref name="report"/>.
    /// </summary>
    /// <param name="report">The consolidated security audit report.</param>
    /// <param name="baseUrl">Target server base URL. Defaults to <c>http://localhost:5000</c>.</param>
    /// <returns>The generated <c>.http</c> file content.</returns>
    public string BuildHttpFile(MSecurityAuditReport report, string baseUrl = DefaultBaseUrl)
    {
        ArgumentNullException.ThrowIfNull(report);

        string normalizedBaseUrl = NormalizeBaseUrl(baseUrl);
        List<MSecurityFinding> blockingFindings = GetBlockingFindings(report);
        Dictionary<string, MApiSecurityEndpointNode> endpointsById = BuildEndpointLookup(report);
        string? authSchemeName = report.Coverage?.AuthSchemeName;
        IReadOnlyDictionary<string, string>? harvestedNonJwtHeaders = HarvestNonJwtAuthHeaders(report);

        StringBuilder sb = new(4096);
        sb.AppendLine("# Muonroi.SecurityTesting — Auto-Generated HTTP Reproducers");
        sb.Append("# Application: ").AppendLine(SanitizeSingleLine(report.Graph?.ApplicationName ?? "Unnamed Application"));
        sb.Append("# Base URL: ").AppendLine(SanitizeSingleLine(normalizedBaseUrl));
        if (IsNonJwtAuthScheme(authSchemeName))
        {
            sb.Append("# Token setup: Active auth scheme is '").Append(SanitizeSingleLine(authSchemeName))
                .AppendLine("' (non-JWT) — use the scheme headers below instead of Bearer JWT tokens.");
            sb.AppendLine("#   Anonymous requests omit auth headers and require no credentials.");
        }
        else
        {
            sb.AppendLine("# Token setup: Replace <AUTHORIZED_USER_JWT>, <LOW_PRIVILEGE_USER_JWT>, or <replace-with-test-token>");
            sb.AppendLine("#   with valid JWTs from your auth login endpoint (or set @token = <your-jwt> in REST Client).");
            sb.AppendLine("#   Anonymous requests omit the Authorization header and require no token.");
            sb.AppendLine("#   Expired, revoked, and alg:none placeholders intentionally test invalid token handling.");
        }

        sb.AppendLine();

        if (blockingFindings.Count == 0)
        {
            sb.AppendLine("# No blocking security findings require reproduction.");
            return sb.ToString();
        }

        foreach (MSecurityFinding finding in blockingFindings)
        {
            string cwe = string.IsNullOrWhiteSpace(finding.CweId) ? "N/A" : finding.CweId;
            SecurityFlowTranscript? transcript = FindMatchingTranscript(report, finding);
            IReadOnlyList<SecurityFlowStepRecord> flowSteps = ResolveTranscriptSteps(transcript);

            if (transcript is not null && flowSteps.Count > 0)
            {
                sb.Append("# =====================================================================\n");
                sb.Append("# Multi-Step Flow Reproducer [").Append(SanitizeSingleLine(finding.RuleId)).Append("] ")
                    .Append(finding.Severity.ToString()).Append(" | ")
                    .Append(SanitizeSingleLine(cwe)).Append(" | ")
                    .AppendLine(SanitizeSingleLine(finding.EndpointId));
                sb.Append("# Chain: ").Append(SanitizeSingleLine(transcript.ChainName))
                    .Append(" | Seed: 0x").AppendLine(transcript.Seed.ToString("X16", CultureInfo.InvariantCulture));

                if (!string.IsNullOrWhiteSpace(finding.Message))
                {
                    sb.Append("# Message: ").AppendLine(SanitizeSingleLine(finding.Message));
                }

                sb.AppendLine();

                for (int stepIdx = 0; stepIdx < flowSteps.Count; stepIdx++)
                {
                    SecurityFlowStepRecord step = flowSteps[stepIdx];
                    string stepUrl = CombineBaseAndRelativeUrl(normalizedBaseUrl, step.RequestUri);
                    string label = string.IsNullOrWhiteSpace(step.ChainLabel) ? $"Step{stepIdx + 1}" : step.ChainLabel;

                    sb.Append("### [").Append(SanitizeSingleLine(finding.RuleId)).Append("] Step ")
                        .Append(stepIdx + 1).Append('/').Append(flowSteps.Count)
                        .Append(" (").Append(SanitizeSingleLine(label)).Append(" | Persona: ")
                        .Append(step.Persona.ToString()).Append(" | Expected/Observed: HTTP ")
                        .Append(step.StatusCode.ToString(CultureInfo.InvariantCulture)).AppendLine(")");

                    sb.Append(SanitizeSingleLine(step.Method)).Append(' ').AppendLine(stepUrl);
                    foreach (KeyValuePair<string, string> header in BuildStepHeaders(step, authSchemeName, harvestedNonJwtHeaders))
                    {
                        sb.Append(header.Key).Append(": ").AppendLine(header.Value);
                    }

                    if (!string.IsNullOrWhiteSpace(step.RequestBody))
                    {
                        sb.AppendLine();
                        sb.AppendLine(step.RequestBody);
                    }

                    sb.AppendLine();
                }

                continue;
            }

            if (IsNonHttpFinding(finding))
            {
                ReproducerCardModel asyncCard = BuildNonHttpReproducerCard(finding, normalizedBaseUrl);
                sb.Append("### [").Append(SanitizeSingleLine(finding.RuleId)).Append("] ")
                    .Append(finding.Severity.ToString()).Append(" | ")
                    .Append(SanitizeSingleLine(cwe)).Append(" | ")
                    .AppendLine(SanitizeSingleLine(finding.EndpointId));
                if (!string.IsNullOrWhiteSpace(finding.Message))
                {
                    sb.Append("# Message: ").AppendLine(SanitizeSingleLine(finding.Message));
                }

                sb.AppendLine(asyncCard.HttpRequest);
                sb.AppendLine();
                continue;
            }

            ReproducerRequestSpec spec = BuildRequestSpec(
                finding,
                endpointsById,
                normalizedBaseUrl,
                authSchemeName,
                harvestedNonJwtHeaders);

            sb.Append("### [").Append(SanitizeSingleLine(finding.RuleId)).Append("] ")
                .Append(finding.Severity.ToString()).Append(" | ")
                .Append(SanitizeSingleLine(cwe)).Append(" | ")
                .AppendLine(SanitizeSingleLine(finding.EndpointId));

            if (!string.IsNullOrWhiteSpace(finding.Message))
            {
                sb.Append("# Message: ").AppendLine(SanitizeSingleLine(finding.Message));
            }

            if (!string.IsNullOrWhiteSpace(finding.Evidence))
            {
                sb.Append("# Evidence: ").AppendLine(SanitizeSingleLine(finding.Evidence));
            }

            sb.Append(spec.Method).Append(' ').AppendLine(spec.Url);
            foreach (KeyValuePair<string, string> header in spec.Headers)
            {
                sb.Append(header.Key).Append(": ").AppendLine(header.Value);
            }

            if (!string.IsNullOrEmpty(spec.JsonBody))
            {
                sb.AppendLine();
                sb.AppendLine(spec.JsonBody);
            }

            if (!string.IsNullOrWhiteSpace(spec.FollowUpHttpComment))
            {
                sb.AppendLine(spec.FollowUpHttpComment);
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Generates a POSIX bash script (<c>#!/usr/bin/env bash</c>) containing copy-pasteable, single-quote-escaped
    /// <c>curl -i -X ...</c> commands for every blocking finding in <paramref name="report"/>.
    /// </summary>
    /// <param name="report">The consolidated security audit report.</param>
    /// <param name="baseUrl">Target server base URL. Defaults to <c>http://localhost:5000</c>.</param>
    /// <returns>The generated bash script content with LF line endings.</returns>
    public string BuildCurlScript(MSecurityAuditReport report, string baseUrl = DefaultBaseUrl)
    {
        ArgumentNullException.ThrowIfNull(report);

        string normalizedBaseUrl = NormalizeBaseUrl(baseUrl);
        List<MSecurityFinding> blockingFindings = GetBlockingFindings(report);
        Dictionary<string, MApiSecurityEndpointNode> endpointsById = BuildEndpointLookup(report);
        string? authSchemeName = report.Coverage?.AuthSchemeName;
        IReadOnlyDictionary<string, string>? harvestedNonJwtHeaders = HarvestNonJwtAuthHeaders(report);

        StringBuilder sb = new(4096);
        sb.Append("#!/usr/bin/env bash\n");
        sb.Append("set -euo pipefail\n\n");
        sb.Append("# Muonroi.SecurityTesting — Auto-Generated curl Reproducers\n");
        sb.Append("# Application: ").Append(SanitizeSingleLine(report.Graph?.ApplicationName ?? "Unnamed Application")).Append('\n');
        sb.Append("# Base URL: ").Append(SanitizeSingleLine(normalizedBaseUrl)).Append('\n');
        if (IsNonJwtAuthScheme(authSchemeName))
        {
            sb.Append("# Token setup: Active auth scheme is '").Append(SanitizeSingleLine(authSchemeName))
                .Append("' (non-JWT) — use the scheme headers below instead of Bearer JWT tokens.\n\n");
        }
        else
        {
            sb.Append("# Token setup: Replace <AUTHORIZED_USER_JWT> / <LOW_PRIVILEGE_USER_JWT> / <replace-with-test-token> with real tokens for authenticated requests; anonymous probes work as-is.\n\n");
        }

        if (blockingFindings.Count == 0)
        {
            sb.Append("echo 'No blocking security findings to reproduce.'\n");
            return sb.ToString();
        }

        foreach (MSecurityFinding finding in blockingFindings)
        {
            string cwe = string.IsNullOrWhiteSpace(finding.CweId) ? "N/A" : finding.CweId;
            SecurityFlowTranscript? transcript = FindMatchingTranscript(report, finding);
            IReadOnlyList<SecurityFlowStepRecord> flowSteps = ResolveTranscriptSteps(transcript);

            if (transcript is not null && flowSteps.Count > 0)
            {
                sb.Append("# Multi-Step Flow [").Append(SanitizeSingleLine(finding.RuleId)).Append("] ")
                    .Append(finding.Severity.ToString()).Append(" | ")
                    .Append(SanitizeSingleLine(cwe)).Append(" | ")
                    .Append(SanitizeSingleLine(finding.EndpointId))
                    .Append(" | Chain: ").Append(SanitizeSingleLine(transcript.ChainName))
                    .Append(" | Seed: 0x").Append(transcript.Seed.ToString("X16", CultureInfo.InvariantCulture)).Append('\n');

                if (!string.IsNullOrWhiteSpace(finding.Message))
                {
                    sb.Append("# Message: ").Append(SanitizeSingleLine(finding.Message)).Append('\n');
                }

                for (int stepIdx = 0; stepIdx < flowSteps.Count; stepIdx++)
                {
                    SecurityFlowStepRecord step = flowSteps[stepIdx];
                    string stepUrl = CombineBaseAndRelativeUrl(normalizedBaseUrl, step.RequestUri);
                    string label = string.IsNullOrWhiteSpace(step.ChainLabel) ? $"Step{stepIdx + 1}" : step.ChainLabel;

                    sb.Append("# Step ").Append(stepIdx + 1).Append('/').Append(flowSteps.Count)
                        .Append(" (").Append(SanitizeSingleLine(label)).Append(" | Persona: ")
                        .Append(step.Persona.ToString()).Append(" | HTTP ")
                        .Append(step.StatusCode.ToString(CultureInfo.InvariantCulture)).Append(")\n");

                    sb.Append("curl -i -X ").Append(SanitizeSingleLine(step.Method)).Append(' ')
                        .Append(EscapeBashSingleQuoted(stepUrl));

                    foreach (KeyValuePair<string, string> header in BuildStepHeaders(step, authSchemeName, harvestedNonJwtHeaders))
                    {
                        sb.Append(" \\\n  -H ").Append(EscapeBashSingleQuoted($"{header.Key}: {header.Value}"));
                    }

                    if (!string.IsNullOrWhiteSpace(step.RequestBody))
                    {
                        sb.Append(" \\\n  -d ").Append(EscapeBashSingleQuoted(step.RequestBody));
                    }

                    sb.Append('\n');
                }

                sb.Append('\n');
                continue;
            }

            if (IsNonHttpFinding(finding))
            {
                ReproducerCardModel asyncCard = BuildNonHttpReproducerCard(finding, normalizedBaseUrl);
                sb.Append("# [").Append(SanitizeSingleLine(finding.RuleId)).Append("] ")
                    .Append(finding.Severity.ToString()).Append(" | ")
                    .Append(SanitizeSingleLine(cwe)).Append(" | ")
                    .Append(SanitizeSingleLine(finding.EndpointId)).Append('\n');
                if (!string.IsNullOrWhiteSpace(finding.Message))
                {
                    sb.Append("# Message: ").Append(SanitizeSingleLine(finding.Message)).Append('\n');
                }

                sb.Append(asyncCard.CurlCommand).Append("\n\n");
                continue;
            }

            ReproducerRequestSpec spec = BuildRequestSpec(
                finding,
                endpointsById,
                normalizedBaseUrl,
                authSchemeName,
                harvestedNonJwtHeaders);

            sb.Append("# [").Append(SanitizeSingleLine(finding.RuleId)).Append("] ")
                .Append(finding.Severity.ToString()).Append(" | ")
                .Append(SanitizeSingleLine(cwe)).Append(" | ")
                .Append(SanitizeSingleLine(finding.EndpointId)).Append('\n');

            if (!string.IsNullOrWhiteSpace(finding.Message))
            {
                sb.Append("# Message: ").Append(SanitizeSingleLine(finding.Message)).Append('\n');
            }

            sb.Append("curl -i -X ").Append(spec.Method).Append(' ').Append(EscapeBashSingleQuoted(spec.Url));

            foreach (KeyValuePair<string, string> header in spec.Headers)
            {
                sb.Append(" \\\n  -H ").Append(EscapeBashSingleQuoted($"{header.Key}: {header.Value}"));
            }

            if (!string.IsNullOrEmpty(spec.JsonBody))
            {
                sb.Append(" \\\n  -d ").Append(EscapeBashSingleQuoted(spec.JsonBody));
            }

            if (!string.IsNullOrWhiteSpace(spec.FollowUpCurlComment))
            {
                sb.Append('\n').Append(spec.FollowUpCurlComment);
            }

            sb.Append("\n\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Generates a compilable C# xUnit regression test class backed by a shared <c>IClassFixture&lt;SecurityAuditRunFixture&gt;</c>
    /// so the audit executes once per class run and each blocking finding is asserted synchronously against the shared report.
    /// </summary>
    /// <param name="report">The consolidated security audit report.</param>
    /// <param name="entryPointTypeName">ASP.NET Core entry point type name (for example <c>Program</c>).</param>
    /// <param name="namespaceName">Target C# namespace for the generated test class.</param>
    /// <returns>Compilable C# xUnit test source code.</returns>
    public string BuildXunitRegressionClass(
        MSecurityAuditReport report,
        string entryPointTypeName = "Program",
        string namespaceName = "SecurityRegressionTests")
    {
        ArgumentNullException.ThrowIfNull(report);

        string safeEntryPoint = SanitizeTypeOrNamespaceName(entryPointTypeName, "Program");
        string safeNamespace = SanitizeTypeOrNamespaceName(namespaceName, "SecurityRegressionTests");
        List<MSecurityFinding> blockingFindings = GetBlockingFindings(report);
        IReadOnlyList<SecurityFlowTranscript> transcripts = report.FlowTranscripts ?? [];
        SecurityFlowTranscript? primaryTranscript = transcripts.Count > 0 ? transcripts[0] : null;

        StringBuilder sb = new(4096);
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("// Generated by Muonroi.SecurityTesting — Security Finding Regression Reproducer");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Linq;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine("using Muonroi.Core.Abstractions.SecurityTesting;");
        sb.AppendLine("using Muonroi.SecurityTesting;");
        sb.AppendLine("using Xunit;");
        sb.AppendLine();
        sb.Append("namespace ").Append(safeNamespace).AppendLine(";");
        sb.AppendLine();
        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// Shared xUnit class fixture that executes the security audit once per test class run");
        sb.AppendLine("/// so every regression fact evaluates against a single consolidated report.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("public sealed class SecurityAuditRunFixture : IAsyncLifetime");
        sb.AppendLine("{");
        sb.AppendLine("    /// <summary>");
        sb.AppendLine("    /// Gets the consolidated security audit report produced during fixture initialization.");
        sb.AppendLine("    /// </summary>");
        sb.AppendLine("    public MSecurityAuditReport Report { get; private set; } = new();");
        sb.AppendLine();
        sb.AppendLine("    /// <inheritdoc />");
        sb.AppendLine("    public async Task InitializeAsync()");
        sb.AppendLine("    {");
        ulong effectiveSeed = primaryTranscript is not null
            ? primaryTranscript.Seed
            : (report.Coverage is { SimulationSeed: > 0UL, SimulationFlowChainsAttempted: > 0 }
                ? report.Coverage.SimulationSeed
                : 0UL);
        if (primaryTranscript is not null || effectiveSeed != 0UL)
        {
            sb.Append("        Report = await AspNetSecurityAudit.RunDeepSimulationAsync<")
                .Append(safeEntryPoint)
                .AppendLine(">(options =>");
            sb.AppendLine("        {");
            sb.Append("            options.SimulationSeed = 0x")
                .Append(effectiveSeed.ToString("X16", CultureInfo.InvariantCulture))
                .AppendLine("UL;");
            sb.AppendLine("        });");
        }
        else
        {
            sb.Append("        Report = await AspNetSecurityAudit.RunAsync<")
                .Append(safeEntryPoint)
                .AppendLine(">();");
        }
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    /// <inheritdoc />");
        sb.AppendLine("    public Task DisposeAsync() => Task.CompletedTask;");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// Auto-generated xUnit security regression tests for blocking findings detected by Muonroi.SecurityTesting.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("public sealed class SecurityRegressionReproducerTests : IClassFixture<SecurityAuditRunFixture>");
        sb.AppendLine("{");
        sb.AppendLine("    private readonly SecurityAuditRunFixture _fixture;");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>");
        sb.AppendLine("    /// Initializes a new instance of the <see cref=\"SecurityRegressionReproducerTests\"/> class.");
        sb.AppendLine("    /// </summary>");
        sb.AppendLine("    /// <param name=\"fixture\">Shared single-run security audit fixture.</param>");
        sb.AppendLine("    public SecurityRegressionReproducerTests(SecurityAuditRunFixture fixture)");
        sb.AppendLine("    {");
        sb.AppendLine("        _fixture = fixture;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>");
        sb.AppendLine("    /// Verifies that the overall security audit gate passes with zero unsuppressed blocking findings.");
        sb.AppendLine("    /// </summary>");
        sb.AppendLine("    [Fact]");
        sb.AppendLine("    public void SecurityAudit_Should_Have_No_Blocking_Failures()");
        sb.AppendLine("    {");
        sb.Append("        // Reuses the shared SecurityAuditRunFixture report (equivalent to AspNetSecurityAudit.RunAndAssertAsync<")
            .Append(safeEntryPoint)
            .AppendLine(">() without re-running the audit).");
        sb.AppendLine("        Assert.False(_fixture.Report.HasBlockingFailures);");
        sb.AppendLine("    }");

        HashSet<string> usedMethodNames = new(StringComparer.Ordinal);
        int index = 1;
        foreach (MSecurityFinding finding in blockingFindings)
        {
            string methodName = BuildUniqueMethodName(index, finding.RuleId, finding.EndpointId, usedMethodNames);
            string escapedRuleId = EscapeCSharpStringLiteral(finding.RuleId);
            string escapedEndpointId = EscapeCSharpStringLiteral(finding.EndpointId);
            string cwe = string.IsNullOrWhiteSpace(finding.CweId) ? "N/A" : finding.CweId;
            string xmlSummary = WebUtility.HtmlEncode(
                $"Regression test for [{SanitizeSingleLine(finding.RuleId)}] ({finding.Severity} | {SanitizeSingleLine(cwe)}) on {SanitizeSingleLine(finding.EndpointId)}.");

            sb.AppendLine();
            sb.AppendLine("    /// <summary>");
            sb.Append("    /// ").AppendLine(xmlSummary);
            sb.AppendLine("    /// </summary>");
            sb.AppendLine("    [Fact]");
            sb.Append("    public void ").Append(methodName).AppendLine("()");
            sb.AppendLine("    {");

            SecurityFlowTranscript? transcript = FindMatchingTranscript(report, finding);
            if (transcript is not null)
            {
                IReadOnlyList<SecurityFlowStepRecord> flowSteps = ResolveTranscriptSteps(transcript);
                sb.Append("        // Multi-step minimal flow (").Append(flowSteps.Count)
                    .Append(" step(s), Seed=0x").Append(transcript.Seed.ToString("X16", CultureInfo.InvariantCulture))
                    .Append("): ").AppendLine(SanitizeSingleLine(transcript.ChainName));
            }

            sb.AppendLine("        MSecurityAuditReport report = _fixture.Report;");
            sb.AppendLine("        bool stillFailing = report.Findings.Any(f =>");
            sb.AppendLine("            !f.IsSuppressedByBaseline");
            sb.AppendLine("            // IsBehavioralVerified == true means runtime proved a static warning safe (downgraded to Info)");
            sb.AppendLine("            && !f.IsBehavioralVerified");
            sb.AppendLine("            && f.Severity >= report.MinimumBlockingSeverity");
            sb.Append("            && string.Equals(f.RuleId, \"").Append(escapedRuleId).AppendLine("\", StringComparison.OrdinalIgnoreCase)");
            sb.Append("            && string.Equals(f.EndpointId, \"").Append(escapedEndpointId).AppendLine("\", StringComparison.OrdinalIgnoreCase));");
            sb.AppendLine();
            sb.Append("        Assert.False(stillFailing, \"Expected blocking finding [")
                .Append(escapedRuleId)
                .Append("] on '")
                .Append(escapedEndpointId)
                .AppendLine("' to be remediated.\");");
            sb.AppendLine("    }");

            index++;
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>
    /// Writes <c>reproduce.http</c>, <c>reproduce.sh</c>, and <c>SecurityRegressionReproducerTests.cs</c>
    /// into <paramref name="outputDirectory"/> (creating the directory if needed) and returns the written file paths.
    /// </summary>
    /// <param name="report">The consolidated security audit report.</param>
    /// <param name="outputDirectory">Destination directory for the reproducer bundle.</param>
    /// <param name="baseUrl">Target server base URL for HTTP and curl reproducers. Defaults to <c>http://localhost:5000</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The full paths of all written reproducer files.</returns>
    public async Task<IReadOnlyList<string>> WriteAllAsync(
        MSecurityAuditReport report,
        string outputDirectory,
        string baseUrl = DefaultBaseUrl,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        string fullDirectory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(fullDirectory);

        string httpPath = Path.Combine(fullDirectory, "reproduce.http");
        string curlPath = Path.Combine(fullDirectory, "reproduce.sh");
        string xunitPath = Path.Combine(fullDirectory, "SecurityRegressionReproducerTests.cs");

        string httpContent = ArtifactPrivacyRedactor.Redact(BuildHttpFile(report, baseUrl), logger: _logger);
        string curlContent = ArtifactPrivacyRedactor.Redact(BuildCurlScript(report, baseUrl), logger: _logger);
        string xunitContent = ArtifactPrivacyRedactor.Redact(BuildXunitRegressionClass(report), logger: _logger);

        await File.WriteAllTextAsync(httpPath, httpContent, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(curlPath, curlContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(xunitPath, xunitContent, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        string[] writtenPaths = [httpPath, curlPath, xunitPath];

        _logger.LogInformation(
            "[SecurityFindingReproducerWriter] Exported {ArtifactCount} reproducer artifacts for {BlockingCount} blocking finding(s) to {OutputDirectory}.",
            writtenPaths.Length,
            GetBlockingFindings(report).Count,
            fullDirectory);

        return writtenPaths;
    }

    private static List<MSecurityFinding> GetBlockingFindings(MSecurityAuditReport report)
    {
        IReadOnlyList<MSecurityFinding> findings = report.Findings ?? [];
        return findings
            .Where(f => !f.IsSuppressedByBaseline
                && !f.IsBehavioralVerified
                && f.Severity >= report.MinimumBlockingSeverity)
            .ToList();
    }

    private static Dictionary<string, MApiSecurityEndpointNode> BuildEndpointLookup(MSecurityAuditReport report)
    {
        IReadOnlyList<MApiSecurityEndpointNode> endpoints = report.Graph?.Endpoints ?? [];
        return endpoints
            .Where(static e => !string.IsNullOrWhiteSpace(e.EndpointId))
            .GroupBy(static e => e.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds a self-contained single-finding developer reproducer (both <c>curl</c> and <c>.http</c>)
    /// for embedding directly inside the HTML executive report.
    /// </summary>
    internal ReproducerCardModel BuildSingleFindingReproducer(
        MSecurityAuditReport report,
        MSecurityFinding finding,
        Dictionary<string, MApiSecurityEndpointNode> endpointsById,
        string baseUrl = DefaultBaseUrl)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(finding);

        string normalizedBaseUrl = NormalizeBaseUrl(baseUrl);
        string? authSchemeName = report.Coverage?.AuthSchemeName;
        IReadOnlyDictionary<string, string>? harvestedNonJwtHeaders = HarvestNonJwtAuthHeaders(report);
        SecurityFlowTranscript? transcript = FindMatchingTranscript(report, finding);
        IReadOnlyList<SecurityFlowStepRecord> flowSteps = ResolveTranscriptSteps(transcript);

        if (transcript is not null && flowSteps.Count > 0)
        {
            StringBuilder httpSb = new();
            StringBuilder curlSb = new();
            httpSb.Append("# Multi-Step Chain: ").Append(SanitizeSingleLine(transcript.ChainName))
                .Append(" | Seed: 0x").AppendLine(transcript.Seed.ToString("X16", CultureInfo.InvariantCulture));
            curlSb.Append("# Multi-Step Chain: ").Append(SanitizeSingleLine(transcript.ChainName))
                .Append(" | Seed: 0x").AppendLine(transcript.Seed.ToString("X16", CultureInfo.InvariantCulture));

            for (int i = 0; i < flowSteps.Count; i++)
            {
                SecurityFlowStepRecord step = flowSteps[i];
                string stepUrl = CombineBaseAndRelativeUrl(normalizedBaseUrl, step.RequestUri);
                string label = string.IsNullOrWhiteSpace(step.ChainLabel) ? $"Step{i + 1}" : step.ChainLabel;
                Dictionary<string, string> stepHeaders = BuildStepHeaders(step, authSchemeName, harvestedNonJwtHeaders);

                httpSb.Append("### Step ").Append(i + 1).Append('/').Append(flowSteps.Count)
                    .Append(" [").Append(SanitizeSingleLine(label)).Append(" | Persona: ")
                    .Append(step.Persona.ToString()).Append(" | Observed: HTTP ")
                    .Append(step.StatusCode.ToString(CultureInfo.InvariantCulture)).AppendLine("]");
                httpSb.Append(SanitizeSingleLine(step.Method)).Append(' ').AppendLine(stepUrl);
                foreach (KeyValuePair<string, string> h in stepHeaders)
                {
                    httpSb.Append(h.Key).Append(": ").AppendLine(h.Value);
                }

                if (!string.IsNullOrWhiteSpace(step.RequestBody))
                {
                    httpSb.AppendLine();
                    httpSb.AppendLine(step.RequestBody);
                }

                httpSb.AppendLine();

                curlSb.Append("# Step ").Append(i + 1).Append(" (").Append(SanitizeSingleLine(label))
                    .Append(" | ").Append(step.Persona.ToString()).Append(" => HTTP ")
                    .Append(step.StatusCode.ToString(CultureInfo.InvariantCulture)).AppendLine(")");
                curlSb.Append("curl -i -X ").Append(SanitizeSingleLine(step.Method)).Append(" '")
                    .Append(EscapeSingleQuotes(stepUrl)).Append('\'');
                foreach (KeyValuePair<string, string> h in stepHeaders)
                {
                    curlSb.Append(" \\\n  -H '").Append(EscapeSingleQuotes($"{h.Key}: {h.Value}")).Append('\'');
                }

                if (!string.IsNullOrWhiteSpace(step.RequestBody))
                {
                    curlSb.Append(" \\\n  -d '").Append(EscapeSingleQuotes(step.RequestBody)).Append('\'');
                }

                curlSb.AppendLine();
                if (i + 1 < flowSteps.Count)
                {
                    curlSb.AppendLine();
                }
            }

            string personas = string.Join(" -> ", flowSteps.Select(static s => s.Persona.ToString()).Distinct());
            return new ReproducerCardModel(
                CurlCommand: curlSb.ToString().TrimEnd(),
                HttpRequest: httpSb.ToString().TrimEnd(),
                PersonaLabel: personas,
                IsMultiStep: true);
        }

        if (IsNonHttpFinding(finding))
        {
            return BuildNonHttpReproducerCard(finding, normalizedBaseUrl);
        }

        ReproducerRequestSpec spec = BuildRequestSpec(
            finding,
            endpointsById,
            normalizedBaseUrl,
            authSchemeName,
            harvestedNonJwtHeaders);
        StringBuilder singleHttp = new();
        singleHttp.Append(spec.Method).Append(' ').AppendLine(spec.Url);
        foreach (KeyValuePair<string, string> h in spec.Headers)
        {
            singleHttp.Append(h.Key).Append(": ").AppendLine(h.Value);
        }

        if (!string.IsNullOrEmpty(spec.JsonBody))
        {
            singleHttp.AppendLine();
            singleHttp.AppendLine(spec.JsonBody);
        }

        if (!string.IsNullOrWhiteSpace(spec.FollowUpHttpComment))
        {
            singleHttp.AppendLine(spec.FollowUpHttpComment);
        }

        StringBuilder singleCurl = new();
        if (!string.IsNullOrWhiteSpace(spec.MultipartFileName))
        {
            singleCurl.Append("curl -i -X ").Append(spec.Method).Append(" '")
                .Append(EscapeSingleQuotes(spec.Url)).Append('\'');
            foreach (KeyValuePair<string, string> h in spec.Headers)
            {
                if (!string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    singleCurl.Append(" \\\n  -H '").Append(EscapeSingleQuotes($"{h.Key}: {h.Value}")).Append('\'');
                }
            }

            string fieldName = string.IsNullOrWhiteSpace(spec.MultipartFieldName) ? "file" : spec.MultipartFieldName;
            singleCurl.Append(" \\\n  -F '").Append(EscapeSingleQuotes($"{fieldName}=@probe.txt;filename={spec.MultipartFileName}")).Append('\'');
        }
        else
        {
            singleCurl.Append("curl -i -X ").Append(spec.Method).Append(" '")
                .Append(EscapeSingleQuotes(spec.Url)).Append('\'');
            foreach (KeyValuePair<string, string> h in spec.Headers)
            {
                singleCurl.Append(" \\\n  -H '").Append(EscapeSingleQuotes($"{h.Key}: {h.Value}")).Append('\'');
            }

            if (!string.IsNullOrEmpty(spec.JsonBody))
            {
                singleCurl.Append(" \\\n  -d '").Append(EscapeSingleQuotes(spec.JsonBody)).Append('\'');
            }
        }

        if (!string.IsNullOrWhiteSpace(spec.FollowUpCurlComment))
        {
            singleCurl.Append('\n').Append(spec.FollowUpCurlComment);
        }

        return new ReproducerCardModel(
            CurlCommand: singleCurl.ToString().TrimEnd(),
            HttpRequest: singleHttp.ToString().TrimEnd(),
            PersonaLabel: spec.PersonaLabel,
            IsMultiStep: false);
    }

    private static ReproducerRequestSpec BuildRequestSpec(
        MSecurityFinding finding,
        Dictionary<string, MApiSecurityEndpointNode> endpointsById,
        string normalizedBaseUrl,
        string? authSchemeName = null,
        IReadOnlyDictionary<string, string>? harvestedNonJwtHeaders = null)
    {
        endpointsById.TryGetValue(finding.EndpointId ?? string.Empty, out MApiSecurityEndpointNode? endpoint);

        (string method, string routeTemplate) = ResolveMethodAndRoute(finding, endpoint);
        string evidence = finding.Evidence ?? string.Empty;

        string? observedUri = ExtractEvidenceToken(evidence, "TargetUri=")
            ?? ExtractEvidenceToken(evidence, "ProbeUrl=")
            ?? ExtractEvidenceToken(evidence, "Url=");
        string? targetEntityId = ExtractEvidenceToken(evidence, "TargetEntityId=");

        string resolvedRoute = !string.IsNullOrWhiteSpace(observedUri)
            ? observedUri
            : ResolveRoutePlaceholders(routeTemplate, endpoint, targetEntityId);

        // For MSEC106 taint findings where no explicit ProbeUrl was logged, inject the exact observed taint canary
        // (including query-breakout or path-traversal probes) into matching route/query placeholders so the developer
        // sees the exact input parameter that triggered it.
        if (string.IsNullOrWhiteSpace(observedUri)
            && string.Equals(finding.RuleId, MSecurityRuleIds.MSEC106, StringComparison.OrdinalIgnoreCase))
        {
            Match taintMatch = Regex.Match(evidence, @"__MUONROI_TAINT_([A-Za-z0-9_]+)__", RegexOptions.IgnoreCase);
            if (taintMatch.Success)
            {
                string taintToken = taintMatch.Value;
                string taintedParam = taintMatch.Groups[1].Value;
                bool hasBackslashTraversal =
                    evidence.Contains(@"..\", StringComparison.Ordinal)
                    || evidence.Contains(@"\..\", StringComparison.Ordinal)
                    || evidence.Contains("%5C", StringComparison.OrdinalIgnoreCase);
                bool hasQueryBreakout = !hasBackslashTraversal
                    && evidence.Contains("__msec_inj=1", StringComparison.OrdinalIgnoreCase);
                bool hasDoubleSlashTraversal = !hasBackslashTraversal
                    && !hasQueryBreakout
                    && evidence.Contains("../../", StringComparison.Ordinal);
                bool hasPathTraversal = !hasBackslashTraversal
                    && !hasQueryBreakout
                    && !hasDoubleSlashTraversal
                    && evidence.Contains("/../", StringComparison.Ordinal);

                string routeInjectedValue = hasBackslashTraversal
                    ? $"..%5C..%5C{taintToken}"
                    : hasQueryBreakout
                        ? $"{taintToken}%3F__msec_inj%3D1"
                        : hasDoubleSlashTraversal
                            ? $"..%2F..%2F{taintToken}"
                            : hasPathTraversal
                                ? $"..%2F{taintToken}"
                                : taintToken;

                string queryRawValue = hasBackslashTraversal
                    ? $@"..\..\{taintToken}"
                    : hasQueryBreakout
                        ? $"{taintToken}?__msec_inj=1"
                        : hasDoubleSlashTraversal
                            ? $"../../{taintToken}"
                            : hasPathTraversal
                                ? $"../{taintToken}"
                                : taintToken;

                bool injectedIntoRoute = false;
                string replaced = RoutePlaceholderRegex.Replace(routeTemplate, m =>
                {
                    string pName = m.Groups[2].Value;
                    string constraint = m.Groups[3].Success ? m.Groups[3].Value : string.Empty;
                    if (string.Equals(pName, "version", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(pName, "apiVersion", StringComparison.OrdinalIgnoreCase)
                        || constraint.Contains("apiVersion", StringComparison.OrdinalIgnoreCase))
                    {
                        return "1";
                    }

                    if (string.Equals(pName, taintedParam, StringComparison.OrdinalIgnoreCase))
                    {
                        injectedIntoRoute = true;
                        return routeInjectedValue;
                    }

                    return "1";
                });

                resolvedRoute = injectedIntoRoute
                    ? replaced
                    : $"{resolvedRoute}{(resolvedRoute.Contains('?', StringComparison.Ordinal) ? "&" : "?")}{Uri.EscapeDataString(taintedParam)}={Uri.EscapeDataString(queryRawValue)}";
            }
        }

        // For MSEC003 unbounded pagination findings without an explicit ProbeUrl, inject a negative pagination value
        // so the reproducer sends a boundary-violating query parameter.
        if (string.IsNullOrWhiteSpace(observedUri)
            && string.Equals(finding.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase))
        {
            string? paginationParam = ExtractEvidenceToken(evidence, "Parameter=");
            if (!string.IsNullOrWhiteSpace(paginationParam)
                && evidence.Contains("HasLowerBound=", StringComparison.OrdinalIgnoreCase))
            {
                string separator = resolvedRoute.Contains('?', StringComparison.Ordinal) ? "&" : "?";
                resolvedRoute = $"{resolvedRoute}{separator}{Uri.EscapeDataString(paginationParam)}=-2";
            }
        }

        if (!resolvedRoute.StartsWith('/') && !resolvedRoute.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !resolvedRoute.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            resolvedRoute = "/" + resolvedRoute;
        }

        string url = CombineBaseAndRelativeUrl(normalizedBaseUrl, resolvedRoute);

        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Accept"] = "application/json"
        };

        string? multipartFileName = ExtractEvidenceToken(evidence, "FileName=");
        string? multipartFieldName = ExtractEvidenceToken(evidence, "FormField=");
        bool isMultipart = !string.IsNullOrWhiteSpace(multipartFileName);

        bool hasBody = BodyHttpMethods.Contains(method) && !isMultipart;
        if (hasBody)
        {
            headers["Content-Type"] = "application/json";
        }
        else if (isMultipart)
        {
            headers["Content-Type"] = "multipart/form-data; boundary=----MuonroiProbeBoundary";
        }

        string personaLabel = ApplyRuleSpecificHeadersAndPersona(
            finding,
            endpoint,
            evidence,
            headers,
            authSchemeName,
            harvestedNonJwtHeaders);

        string? body = null;
        if (isMultipart)
        {
            string field = string.IsNullOrWhiteSpace(multipartFieldName) ? "file" : multipartFieldName;
            body = $"------MuonroiProbeBoundary\r\nContent-Disposition: form-data; name=\"{field}\"; filename=\"{multipartFileName}\"\r\nContent-Type: text/plain\r\n\r\nmuonroi-traversal-probe\r\n------MuonroiProbeBoundary--";
        }
        else if (hasBody)
        {
            body = TryExtractEvidencePayload(finding, evidence) ?? BuildSampleJsonBody(finding, endpoint, method);
        }

        (string? followUpHttpComment, string? followUpCurlComment) = BuildMsec003TruncationFollowUpComments(
            finding,
            endpoint,
            method,
            url,
            evidence);

        return new ReproducerRequestSpec(
            method,
            url,
            headers,
            body,
            personaLabel,
            multipartFieldName,
            multipartFileName,
            followUpHttpComment,
            followUpCurlComment);
    }

    private static string? ExtractEvidenceToken(string evidence, string keyPrefix)
    {
        if (string.IsNullOrWhiteSpace(evidence))
        {
            return null;
        }

        int idx = evidence.IndexOf(keyPrefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }

        int start = idx + keyPrefix.Length;
        int end = start;
        while (end < evidence.Length && evidence[end] != ';' && evidence[end] != ',' && evidence[end] != '\r' && evidence[end] != '\n')
        {
            end++;
        }

        string value = evidence[start..end].Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? TryExtractEvidencePayload(MSecurityFinding finding, string evidence)
    {
        if (!string.IsNullOrWhiteSpace(evidence))
        {
            int payloadIdx = evidence.IndexOf("Payload=", StringComparison.OrdinalIgnoreCase);
            if (payloadIdx >= 0)
            {
                string rawAfter = evidence[(payloadIdx + "Payload=".Length)..].Trim();
                int semiIdx = FindEvidenceFieldEnd(rawAfter);
                string candidate = (semiIdx >= 0 ? rawAfter[..semiIdx] : rawAfter).Trim();
                if (candidate.StartsWith('{')
                    || candidate.StartsWith('[')
                    || string.Equals(candidate, "null", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            if (string.Equals(finding.RuleId, MSecurityRuleIds.MSEC111, StringComparison.OrdinalIgnoreCase))
            {
                bool isUnboundNullCrash = string.Equals(finding.CweId, "CWE-476", StringComparison.OrdinalIgnoreCase)
                    || evidence.Contains("ProbeKind=UnboundNullBodyCrash", StringComparison.OrdinalIgnoreCase);
                if (isUnboundNullCrash)
                {
                    string? controlNull = ExtractEvidenceToken(evidence, "ControlNullStatus=");
                    string? controlMalformed = ExtractEvidenceToken(evidence, "ControlMalformedStatus=");
                    if (!string.Equals(controlNull, "500", StringComparison.Ordinal)
                        && string.Equals(controlMalformed, "500", StringComparison.Ordinal))
                    {
                        return "{";
                    }

                    return "null";
                }

                if (evidence.Contains("ProbeKind=DeepJsonNesting", StringComparison.OrdinalIgnoreCase))
                {
                    int depth = 128;
                    string? rawDepth = ExtractEvidenceToken(evidence, "Depth=");
                    if (int.TryParse(rawDepth, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedDepth)
                        && parsedDepth is > 0 and <= 512)
                    {
                        depth = parsedDepth;
                    }

                    return BuildDeepNestingPayload(depth);
                }
            }

            string? field = ExtractEvidenceToken(evidence, "Field=");
            string? seedValue = ExtractEvidenceToken(evidence, "SeedValue=");
            if (!string.IsNullOrWhiteSpace(field) && seedValue is not null)
            {
                Dictionary<string, object?> dict = new(StringComparer.Ordinal)
                {
                    [ToCamelCase(field)] = seedValue
                };
                return JsonSerializer.Serialize(dict);
            }
        }

        if (string.Equals(finding.RuleId, MSecurityRuleIds.MSEC111, StringComparison.OrdinalIgnoreCase)
            && string.Equals(finding.CweId, "CWE-476", StringComparison.OrdinalIgnoreCase))
        {
            return "null";
        }

        return null;
    }

    private static int FindEvidenceFieldEnd(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return -1;
        }

        int depth = 0;
        bool inString = false;
        bool escaped = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (c == '"')
            {
                inString = true;
            }
            else if (c is '{' or '[')
            {
                depth++;
            }
            else if (c is '}' or ']')
            {
                if (depth > 0)
                {
                    depth--;
                }
            }
            else if (depth == 0 && c is ';' or '\r' or '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static string BuildDeepNestingPayload(int depth)
    {
        StringBuilder sb = new(depth * 7 + 1);
        for (int i = 0; i < depth; i++)
        {
            sb.Append("{\"a\":");
        }

        sb.Append('1');
        sb.Append('}', depth);
        return sb.ToString();
    }

    private static Dictionary<string, string> ParseAppliedHeaders(string evidence)
    {
        Dictionary<string, string> parsed = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(evidence))
        {
            return parsed;
        }

        const string prefix = "AppliedHeaders=";
        int idx = evidence.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return parsed;
        }

        int start = idx + prefix.Length;
        int end = start;
        while (end < evidence.Length && evidence[end] != ';' && evidence[end] != '\r' && evidence[end] != '\n')
        {
            end++;
        }

        string raw = evidence[start..end].Trim().Trim('[', ']');
        if (string.IsNullOrWhiteSpace(raw))
        {
            return parsed;
        }

        string[] entries = raw.Split([',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string entry in entries)
        {
            int sepIdx = entry.IndexOf(':');
            if (sepIdx <= 0)
            {
                sepIdx = entry.IndexOf('=');
            }

            if (sepIdx <= 0 || sepIdx >= entry.Length - 1)
            {
                continue;
            }

            string key = entry[..sepIdx].Trim();
            string value = entry[(sepIdx + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
            {
                parsed[key] = value;
            }
        }

        return parsed;
    }

    private static string ApplyRuleSpecificHeadersAndPersona(
        MSecurityFinding finding,
        MApiSecurityEndpointNode? endpoint,
        string evidence,
        Dictionary<string, string> headers,
        string? authSchemeName = null,
        IReadOnlyDictionary<string, string>? harvestedNonJwtHeaders = null)
    {
        string? observedPersona = ExtractEvidenceToken(evidence, "Persona=");

        // Honor exact AppliedHeaders captured at runtime (e.g. non-JWT DevHeader / API key / custom tenant headers)
        // instead of fabricating dummy JWT Bearer or X-Tenant-Id headers.
        Dictionary<string, string> appliedHeaders = ParseAppliedHeaders(evidence);
        if (appliedHeaders.Count > 0)
        {
            foreach (KeyValuePair<string, string> kv in appliedHeaders)
            {
                headers[kv.Key] = kv.Value;
            }

            return observedPersona ?? "AppliedHeaders";
        }

        if (string.Equals(observedPersona, "Anonymous", StringComparison.OrdinalIgnoreCase))
        {
            return "Anonymous (no Authorization header)";
        }

        if (string.Equals(observedPersona, "ExpiredToken", StringComparison.OrdinalIgnoreCase))
        {
            headers["Authorization"] = "Bearer <EXPIRED_JWT_TOKEN>";
            return "ExpiredToken";
        }

        if (string.Equals(observedPersona, "TamperedAlgorithm", StringComparison.OrdinalIgnoreCase))
        {
            headers["Authorization"] = "Bearer <ALG_NONE_UNSIGNED_JWT>";
            return "TamperedAlgorithm (alg: none)";
        }

        if (string.Equals(observedPersona, "RevokedToken", StringComparison.OrdinalIgnoreCase))
        {
            headers["Authorization"] = "Bearer <REVOKED_JWT_TOKEN>";
            return "RevokedToken";
        }

        if (string.Equals(finding.RuleId, MSecurityRuleIds.MSEC004, StringComparison.OrdinalIgnoreCase)
            && ((finding.Message ?? string.Empty).Contains("Trace", StringComparison.OrdinalIgnoreCase)
                || evidence.Contains("Trace", StringComparison.OrdinalIgnoreCase)))
        {
            headers["X-Muonroi-Trace"] = "deep";
            return "Anonymous";
        }

        if (string.Equals(finding.RuleId, MSecurityRuleIds.MSEC203, StringComparison.OrdinalIgnoreCase))
        {
            headers["X-Webhook-Signature"] = "forged-hmac-signature";
            headers["X-Webhook-Timestamp"] = "1577836800";
            return "ForgedWebhookCaller";
        }

        if (string.Equals(finding.RuleId, MSecurityRuleIds.MSEC001, StringComparison.OrdinalIgnoreCase))
        {
            return "Anonymous (no Authorization header)";
        }

        if (evidence.Contains("InboundAllowAnonymous=True", StringComparison.OrdinalIgnoreCase))
        {
            return "Anonymous (no Authorization header)";
        }

        bool isTokenSpecificRule =
            string.Equals(finding.RuleId, MSecurityRuleIds.MSEC101, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC102, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC103, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC202, StringComparison.OrdinalIgnoreCase);

        bool evidenceMentionsAnonymous =
            evidence.Contains("HasAllowAnonymous=True", StringComparison.OrdinalIgnoreCase)
            || evidence.Contains("Anonymous", StringComparison.OrdinalIgnoreCase);

        bool isNoAuthPersona = string.IsNullOrWhiteSpace(observedPersona)
            || string.Equals(observedPersona, "Anonymous", StringComparison.OrdinalIgnoreCase);

        if (endpoint?.EndpointAuth.HasAllowAnonymous == true
            && isNoAuthPersona
            && (!isTokenSpecificRule || evidenceMentionsAnonymous))
        {
            return "Anonymous (no Authorization header)";
        }

        // When the audited host uses a non-JWT authentication scheme (e.g., DevHeader, ApiKey, CookieSession),
        // reuse harvested non-JWT headers from other findings in the same report (or emit a scheme-appropriate
        // header template) rather than fabricating an inapplicable Bearer JWT header.
        if (IsNonJwtAuthScheme(authSchemeName) && authSchemeName is not null)
        {
            if (harvestedNonJwtHeaders is { Count: > 0 })
            {
                foreach (KeyValuePair<string, string> kv in harvestedNonJwtHeaders)
                {
                    headers[kv.Key] = kv.Value;
                }

                return observedPersona ?? $"{authSchemeName} (AppliedHeaders)";
            }

            ApplyNonJwtSchemeTemplateHeaders(authSchemeName, headers);
            return observedPersona ?? authSchemeName;
        }

        if (string.Equals(finding.RuleId, MSecurityRuleIds.MSEC202, StringComparison.OrdinalIgnoreCase))
        {
            headers["Authorization"] = "Bearer <LOW_PRIVILEGE_USER_JWT>";
            headers["X-Tenant-Id"] = "tenant-a";
            return "InsufficientPermissionOrRole / IntraTenantNonOwner";
        }

        if (string.Equals(finding.RuleId, MSecurityRuleIds.MSEC102, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC103, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC104, StringComparison.OrdinalIgnoreCase))
        {
            headers["Authorization"] = "Bearer <replace-with-test-token>";
            headers["X-Tenant-Id"] = "tenant-b";
            return observedPersona ?? "CrossTenant / InsufficientPermission";
        }

        headers["Authorization"] = "Bearer <AUTHORIZED_USER_JWT>";
        return observedPersona ?? "AuthorizedOwner";
    }

    private static bool IsNonJwtAuthScheme(string? authSchemeName)
    {
        if (string.IsNullOrWhiteSpace(authSchemeName))
        {
            return false;
        }

        string trimmed = authSchemeName.Trim();
        return !string.Equals(trimmed, "Default", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(trimmed, "PersonaTokenMinter", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(trimmed, "JwtBearer", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(trimmed, "Bearer", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(trimmed, "Jwt", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(trimmed, "Oidc", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(trimmed, "OpenIdConnect", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyDictionary<string, string>? HarvestNonJwtAuthHeaders(MSecurityAuditReport report)
    {
        if (!IsNonJwtAuthScheme(report.Coverage?.AuthSchemeName))
        {
            return null;
        }

        Dictionary<string, string>? preferredOwnerHeaders = null;
        Dictionary<string, string>? fallbackHttpHeaders = null;

        foreach (MSecurityFinding finding in report.Findings ?? [])
        {
            if (IsNonHttpFinding(finding) || string.IsNullOrWhiteSpace(finding.Evidence))
            {
                continue;
            }

            Dictionary<string, string> parsed = ParseAppliedHeaders(finding.Evidence);
            if (parsed.Count == 0)
            {
                continue;
            }

            string? persona = ExtractEvidenceToken(finding.Evidence, "Persona=");
            bool isAdversarialPersona =
                string.Equals(persona, "CrossTenantAttacker", StringComparison.OrdinalIgnoreCase)
                || string.Equals(persona, "TenantHeaderClaimMismatch", StringComparison.OrdinalIgnoreCase)
                || string.Equals(persona, "InsufficientPermissionOrRole", StringComparison.OrdinalIgnoreCase)
                || string.Equals(persona, "IntraTenantNonOwner", StringComparison.OrdinalIgnoreCase);

            if (!isAdversarialPersona && preferredOwnerHeaders is null)
            {
                preferredOwnerHeaders = parsed;
                break;
            }

            fallbackHttpHeaders ??= parsed;
        }

        return preferredOwnerHeaders ?? fallbackHttpHeaders;
    }

    private static void ApplyNonJwtSchemeTemplateHeaders(string authSchemeName, Dictionary<string, string> headers)
    {
        if (authSchemeName.Contains("ApiKey", StringComparison.OrdinalIgnoreCase))
        {
            headers["X-Api-Key"] = "<API_KEY>";
            return;
        }

        if (authSchemeName.Contains("Cookie", StringComparison.OrdinalIgnoreCase)
            || authSchemeName.Contains("Session", StringComparison.OrdinalIgnoreCase))
        {
            headers["Cookie"] = "<SESSION_COOKIE>";
            return;
        }

        if (authSchemeName.Contains("Basic", StringComparison.OrdinalIgnoreCase))
        {
            headers["Authorization"] = "Basic <BASE64_CREDENTIALS>";
            return;
        }

        if (authSchemeName.Contains("Dev", StringComparison.OrdinalIgnoreCase)
            || authSchemeName.Contains("Header", StringComparison.OrdinalIgnoreCase))
        {
            headers["X-Dev-User-Id"] = "<DEV_USER_ID>";
            headers["X-Dev-Tenant-Id"] = "<DEV_TENANT_ID>";
            headers["X-Dev-Roles"] = "<DEV_ROLES>";
            return;
        }

        string tokenName = InvalidIdentifierCharRegex.Replace(authSchemeName.ToUpperInvariant(), "_").Trim('_');
        headers["X-Auth-Credentials"] = $"<{(string.IsNullOrEmpty(tokenName) ? "AUTH" : tokenName)}_CREDENTIALS>";
    }

    private static (string Method, string RouteTemplate) ResolveMethodAndRoute(
        MSecurityFinding finding,
        MApiSecurityEndpointNode? endpoint)
    {
        MApiTransportMetadata? transport = endpoint?.Transport;
        if (transport is not null
            && !string.IsNullOrWhiteSpace(transport.HttpMethod)
            && !string.IsNullOrWhiteSpace(transport.RouteTemplate))
        {
            return (
                transport.HttpMethod.ToUpperInvariant(),
                transport.RouteTemplate);
        }

        string endpointId = (finding.EndpointId ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(endpointId))
        {
            int spaceIndex = endpointId.IndexOf(' ');
            if (spaceIndex > 0)
            {
                string verbCandidate = endpointId[..spaceIndex].Trim();
                string routeCandidate = endpointId[(spaceIndex + 1)..].Trim();
                if (ValidHttpMethods.Contains(verbCandidate) && !string.IsNullOrWhiteSpace(routeCandidate))
                {
                    return (verbCandidate.ToUpperInvariant(), routeCandidate);
                }
            }

            if (endpointId.StartsWith('/'))
            {
                return ("GET", endpointId);
            }
        }

        return ("GET", "/");
    }

    private static string ResolveRoutePlaceholders(
        string template,
        MApiSecurityEndpointNode? endpoint,
        string? targetEntityId = null)
    {
        IReadOnlyList<MApiParameterDescriptor>? parameters = endpoint?.Transport?.Parameters;
        Dictionary<string, string> routeParamTypes = parameters is not null
            ? parameters
                .Where(static p => string.Equals(p.Source, "Route", StringComparison.OrdinalIgnoreCase))
                .GroupBy(static p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static g => g.Key, static g => g.First().TypeName, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string? safeTargetEntityId = string.IsNullOrWhiteSpace(targetEntityId) ? null : targetEntityId;

        return RoutePlaceholderRegex.Replace(template, match =>
        {
            string paramName = match.Groups[2].Value;
            string constraint = match.Groups[3].Success ? match.Groups[3].Value : string.Empty;
            if (string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase)
                || string.Equals(paramName, "apiVersion", StringComparison.OrdinalIgnoreCase)
                || constraint.Contains("apiVersion", StringComparison.OrdinalIgnoreCase))
            {
                return "1";
            }

            if (safeTargetEntityId is not null)
            {
                return Uri.EscapeDataString(safeTargetEntityId);
            }

            routeParamTypes.TryGetValue(paramName, out string? paramType);

            if (constraint.Contains("guid", StringComparison.OrdinalIgnoreCase)
                || (paramType is not null && paramType.Contains("Guid", StringComparison.OrdinalIgnoreCase)))
            {
                return "00000000-0000-0000-0000-000000000001";
            }

            if (constraint.Contains("bool", StringComparison.OrdinalIgnoreCase)
                || (paramType is not null && paramType.Contains("Boolean", StringComparison.OrdinalIgnoreCase)))
            {
                return "true";
            }

            if (constraint.Contains("alpha", StringComparison.OrdinalIgnoreCase))
            {
                return "sample";
            }

            return "1";
        });
    }

    private static string BuildSampleJsonBody(
        MSecurityFinding finding,
        MApiSecurityEndpointNode? endpoint,
        string method)
    {
        if (string.Equals(finding.RuleId, MSecurityRuleIds.MSEC104, StringComparison.OrdinalIgnoreCase))
        {
            return "{\"tenantId\":\"tenant-attacker\",\"isDeleted\":true,\"creatorUserId\":\"attacker-user\"}";
        }

        if (string.Equals(finding.RuleId, MSecurityRuleIds.MSEC111, StringComparison.OrdinalIgnoreCase))
        {
            return "{\"$type\":\"System.Object, System.Private.CoreLib\",\"payload\":\"probe\"}";
        }

        if (string.Equals(finding.RuleId, MSecurityRuleIds.MSEC203, StringComparison.OrdinalIgnoreCase))
        {
            return "{\"event\":\"webhook.reproducer\",\"timestamp\":\"2020-01-01T00:00:00Z\"}";
        }

        if (string.Equals(finding.RuleId, MSecurityRuleIds.MSEC205, StringComparison.OrdinalIgnoreCase))
        {
            return "{\"items\":[1,2,3]}";
        }

        bool isMsec003Post = string.Equals(finding.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase)
            && string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase);
        string? msec003TargetProp = isMsec003Post
            ? ResolveMsec003PropertyName(finding, endpoint, finding.Evidence ?? string.Empty)
            : null;

        string baseJson = "{}";
        IReadOnlyList<MFieldConstraintDescriptor>? fields = endpoint?.ValidationAndStorage?.FieldConstraints;
        if (fields is not null && fields.Count > 0)
        {
            Dictionary<string, object?> samplePayload = new(StringComparer.Ordinal);
            Dictionary<string, decimal> numericStartValuesByStem = new(StringComparer.OrdinalIgnoreCase);
            List<(string JsonName, string Stem, MFieldConstraintDescriptor Field, decimal Value)> numericEndFields = [];

            foreach (MFieldConstraintDescriptor field in fields)
            {
                if (string.IsNullOrWhiteSpace(field.FieldPath) || field.FieldPath.Contains('.', StringComparison.Ordinal))
                {
                    continue;
                }

                string jsonName = ToCamelCase(field.FieldPath);
                if (samplePayload.ContainsKey(jsonName))
                {
                    continue;
                }

                // Y2: On POST MSEC003 reproducers, avoid hardcoding a static client-supplied 'id' UUID
                // (00000000-0000-0000-0000-000000000001) that triggers primary-key collisions on repeat runs.
                if (isMsec003Post
                    && string.Equals(field.FieldPath, "Id", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(field.FieldPath, msec003TargetProp, StringComparison.OrdinalIgnoreCase))
                {
                    if (!field.IsNotEmpty && !field.IsNotNull)
                    {
                        continue;
                    }

                    if ((field.TypeName ?? string.Empty).Contains("Guid", StringComparison.OrdinalIgnoreCase))
                    {
                        samplePayload[jsonName] = Guid.NewGuid().ToString("D");
                        continue;
                    }
                }

                (FieldRangeRole role, string stem) = ClassifyFieldRangeRole(field.FieldPath);
                if (IsNumericTypeName(field.TypeName))
                {
                    decimal numericValue = SynthesizeSampleNumericDecimal(field, role);
                    samplePayload[jsonName] = BoxNumericSampleValue(numericValue, field.TypeName ?? string.Empty);

                    if (role == FieldRangeRole.Start)
                    {
                        numericStartValuesByStem[stem] = numericValue;
                    }
                    else if (role == FieldRangeRole.End)
                    {
                        numericEndFields.Add((jsonName, stem, field, numericValue));
                    }
                }
                else
                {
                    samplePayload[jsonName] = CreateSampleFieldValue(field, role);
                }
            }

            // Ensure paired numeric End/To/Max fields are strictly greater than their Start/From/Min counterpart
            // when the Start field's explicit numeric lower bound pushes it above the default End seed.
            foreach ((string jsonName, string stem, MFieldConstraintDescriptor endField, decimal currentEndValue) in numericEndFields)
            {
                if (!numericStartValuesByStem.TryGetValue(stem, out decimal startValue) || currentEndValue > startValue)
                {
                    continue;
                }

                string typeName = endField.TypeName ?? string.Empty;
                bool isIntegral = IsIntegralNumericTypeName(typeName);
                decimal bumped = startValue + (isIntegral ? 1000m : 1m);
                (_, decimal? maxBound) = ResolveNumericBounds(endField, isIntegral);
                if (maxBound.HasValue && bumped > maxBound.Value)
                {
                    bumped = maxBound.Value;
                }

                samplePayload[jsonName] = BoxNumericSampleValue(bumped, typeName);
            }

            if (samplePayload.Count > 0)
            {
                baseJson = JsonSerializer.Serialize(samplePayload);
            }
        }

        if (string.Equals(finding.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase))
        {
            return ApplyMsec003DriftPayload(finding, endpoint, baseJson);
        }

        return baseJson;
    }

    private static string ApplyMsec003DriftPayload(
        MSecurityFinding finding,
        MApiSecurityEndpointNode? endpoint,
        string baseJson)
    {
        string evidence = finding.Evidence ?? string.Empty;

        string? rawDbMaxLength = ExtractEvidenceToken(evidence, "DbMaxLength=");
        if (int.TryParse(rawDbMaxLength, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dbMaxLength)
            && dbMaxLength > 0)
        {
            int overflowLength = dbMaxLength + 1;
            string? rawDtoMaxLength = ExtractEvidenceToken(evidence, "DtoMaxLength=");
            if (int.TryParse(rawDtoMaxLength, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dtoMaxLength)
                && dtoMaxLength > dbMaxLength)
            {
                overflowLength = Math.Min(dtoMaxLength, dbMaxLength + 1);
            }

            overflowLength = Math.Min(overflowLength, 4096);

            string? propName = ResolveMsec003PropertyName(finding, endpoint, evidence);
            if (!string.IsNullOrWhiteSpace(propName))
            {
                return UpsertJsonObjectProperty(baseJson, propName, JsonValue.Create(new string('A', overflowLength)));
            }
        }

        bool hasDbColumn = !string.IsNullOrWhiteSpace(ExtractEvidenceToken(evidence, "DbColumn="));
        bool isNullabilityDrift = hasDbColumn
            && (evidence.Contains("DbIsNullable=false", StringComparison.OrdinalIgnoreCase)
                || evidence.Contains("DtoAllowsNull", StringComparison.OrdinalIgnoreCase)
                || evidence.Contains("NOT NULL", StringComparison.OrdinalIgnoreCase)
                || evidence.Contains("Nullability", StringComparison.OrdinalIgnoreCase)
                || (finding.Message?.Contains("NOT NULL", StringComparison.OrdinalIgnoreCase) ?? false));

        if (isNullabilityDrift)
        {
            string? propName = ResolveMsec003PropertyName(finding, endpoint, evidence);
            if (!string.IsNullOrWhiteSpace(propName))
            {
                return UpsertJsonObjectProperty(baseJson, propName, null);
            }
        }

        return baseJson;
    }

    private static string? ResolveMsec003PropertyName(
        MSecurityFinding finding,
        MApiSecurityEndpointNode? endpoint,
        string evidence)
    {
        if (!string.IsNullOrWhiteSpace(finding.Message))
        {
            Match propMatch = QuotedPropertyOrFieldRegex.Match(finding.Message);
            if (propMatch.Success)
            {
                return ExtractLeafPropertyName(propMatch.Groups[1].Value);
            }

            Match driftMatch = QuotedDriftOnFieldRegex.Match(finding.Message);
            if (driftMatch.Success)
            {
                return ExtractLeafPropertyName(driftMatch.Groups[1].Value);
            }
        }

        string? explicitDtoProp = ExtractEvidenceToken(evidence, "DtoProperty=")
            ?? ExtractEvidenceToken(evidence, "Field=");
        if (!string.IsNullOrWhiteSpace(explicitDtoProp))
        {
            return ExtractLeafPropertyName(explicitDtoProp);
        }

        string? dbColumn = ExtractEvidenceToken(evidence, "DbColumn=");
        IReadOnlyList<MFieldConstraintDescriptor>? constraints = endpoint?.ValidationAndStorage?.FieldConstraints;
        if (constraints is { Count: > 0 })
        {
            if (!string.IsNullOrWhiteSpace(finding.LocationMember))
            {
                string memberLeaf = ExtractLeafPropertyName(finding.LocationMember);
                MFieldConstraintDescriptor? memberMatch = constraints.FirstOrDefault(f =>
                    string.Equals(f.FieldPath, finding.LocationMember, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ExtractLeafPropertyName(f.FieldPath), memberLeaf, StringComparison.OrdinalIgnoreCase));
                if (memberMatch is not null)
                {
                    return ExtractLeafPropertyName(memberMatch.FieldPath);
                }
            }

            if (!string.IsNullOrWhiteSpace(dbColumn))
            {
                MFieldConstraintDescriptor? columnMatch = constraints.FirstOrDefault(f =>
                    string.Equals(f.FieldPath, dbColumn, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ExtractLeafPropertyName(f.FieldPath), dbColumn, StringComparison.OrdinalIgnoreCase));
                if (columnMatch is not null)
                {
                    return ExtractLeafPropertyName(columnMatch.FieldPath);
                }
            }
        }

        return !string.IsNullOrWhiteSpace(dbColumn) ? ExtractLeafPropertyName(dbColumn) : null;
    }

    private static string ExtractLeafPropertyName(string propertyPath)
    {
        string trimmed = propertyPath.Trim();
        int lastDot = trimmed.LastIndexOf('.');
        return lastDot >= 0 && lastDot + 1 < trimmed.Length
            ? trimmed[(lastDot + 1)..]
            : trimmed;
    }

    private static string UpsertJsonObjectProperty(string baseJson, string propertyName, JsonNode? value)
    {
        JsonObject jsonObj;
        try
        {
            jsonObj = JsonNode.Parse(baseJson) as JsonObject ?? new JsonObject();
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[SecurityFindingReproducerWriter] Failed parsing baseline sample JSON for MSEC003 property '{PropertyName}'; using empty JSON object.",
                propertyName);
            jsonObj = new JsonObject();
        }

        string? existingKey = null;
        foreach (KeyValuePair<string, JsonNode?> kv in jsonObj)
        {
            if (string.Equals(kv.Key, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                existingKey = kv.Key;
                break;
            }
        }

        string targetKey = existingKey ?? ToCamelCase(propertyName);
        jsonObj[targetKey] = value;
        return jsonObj.ToJsonString();
    }

    private enum FieldRangeRole
    {
        None = 0,
        Start = 1,
        End = 2
    }

    private static object CreateSampleFieldValue(MFieldConstraintDescriptor field, FieldRangeRole rangeRole = FieldRangeRole.None)
    {
        string typeName = field.TypeName ?? string.Empty;
        if (IsNumericTypeName(typeName))
        {
            decimal numericValue = SynthesizeSampleNumericDecimal(field, rangeRole);
            return BoxNumericSampleValue(numericValue, typeName);
        }

        if (typeName.Contains("Boolean", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (typeName.Contains("Guid", StringComparison.OrdinalIgnoreCase))
        {
            return "00000000-0000-0000-0000-000000000001";
        }

        if (typeName.Contains("DateTime", StringComparison.OrdinalIgnoreCase))
        {
            return rangeRole == FieldRangeRole.End
                ? "2026-01-02T00:00:00Z"
                : "2026-01-01T00:00:00Z";
        }

        if (typeName.Contains("DateOnly", StringComparison.OrdinalIgnoreCase))
        {
            return rangeRole == FieldRangeRole.End
                ? "2026-01-02"
                : "2026-01-01";
        }

        if (typeName.Contains("TimeOnly", StringComparison.OrdinalIgnoreCase))
        {
            return rangeRole == FieldRangeRole.End
                ? "10:00:00"
                : "09:00:00";
        }

        if (string.Equals(typeName, typeof(Uri).FullName, StringComparison.Ordinal))
        {
            return "https://example.invalid/resource";
        }

        return SynthesizeSampleString(field);
    }

    private static bool IsNumericTypeName(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return false;
        }

        return IsIntegralNumericTypeName(typeName)
            || typeName.Contains("Decimal", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Double", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Single", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "float", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIntegralNumericTypeName(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return false;
        }

        return typeName.Contains("Int16", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Int32", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Int64", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("System.Byte", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("System.SByte", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "int", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "long", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "short", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "byte", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "sbyte", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "uint", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "ulong", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "ushort", StringComparison.OrdinalIgnoreCase);
    }

    private static (FieldRangeRole Role, string Stem) ClassifyFieldRangeRole(string? fieldPath)
    {
        if (string.IsNullOrWhiteSpace(fieldPath))
        {
            return (FieldRangeRole.None, string.Empty);
        }

        string leaf = ExtractLeafPropertyName(fieldPath);
        MatchCollection matches = IdentifierWordBoundaryRegex.Matches(leaf);
        if (matches.Count == 0)
        {
            return (FieldRangeRole.None, leaf.ToLowerInvariant());
        }

        bool hasStart = false;
        bool hasEnd = false;
        StringBuilder stemBuilder = new(leaf.Length);

        foreach (Match match in matches)
        {
            string token = match.Value;
            if (RangeStartTokens.Contains(token))
            {
                hasStart = true;
            }
            else if (RangeEndTokens.Contains(token))
            {
                hasEnd = true;
            }
            else
            {
                stemBuilder.Append(token.ToLowerInvariant());
            }
        }

        if (hasStart && !hasEnd)
        {
            return (FieldRangeRole.Start, stemBuilder.ToString());
        }

        if (hasEnd && !hasStart)
        {
            return (FieldRangeRole.End, stemBuilder.ToString());
        }

        return (FieldRangeRole.None, leaf.ToLowerInvariant());
    }

    private static (decimal? MinBound, decimal? MaxBound) ResolveNumericBounds(
        MFieldConstraintDescriptor field,
        bool isIntegral)
    {
        decimal step = isIntegral ? 1m : 0.01m;
        decimal? minBound = null;

        if (field.GreaterThanOrEqual.HasValue)
        {
            minBound = isIntegral
                ? Math.Ceiling(field.GreaterThanOrEqual.Value)
                : field.GreaterThanOrEqual.Value;
        }

        if (field.GreaterThan.HasValue)
        {
            decimal gtMin = isIntegral
                ? Math.Floor(field.GreaterThan.Value) + 1m
                : field.GreaterThan.Value + step;
            minBound = minBound.HasValue ? Math.Max(minBound.Value, gtMin) : gtMin;
        }

        decimal? maxBound = null;
        if (field.LessThanOrEqual.HasValue)
        {
            maxBound = isIntegral
                ? Math.Floor(field.LessThanOrEqual.Value)
                : field.LessThanOrEqual.Value;
        }

        if (field.LessThan.HasValue)
        {
            decimal ltMax = isIntegral
                ? Math.Ceiling(field.LessThan.Value) - 1m
                : field.LessThan.Value - step;
            maxBound = maxBound.HasValue ? Math.Min(maxBound.Value, ltMax) : ltMax;
        }

        if (minBound.HasValue && maxBound.HasValue && minBound.Value > maxBound.Value)
        {
            maxBound = minBound;
        }

        return (minBound, maxBound);
    }

    private static decimal SynthesizeSampleNumericDecimal(MFieldConstraintDescriptor field, FieldRangeRole rangeRole)
    {
        bool isIntegral = IsIntegralNumericTypeName(field.TypeName);
        decimal step = isIntegral ? 1m : 0.01m;
        (decimal? minBound, decimal? maxBound) = ResolveNumericBounds(field, isIntegral);

        decimal value;
        if (rangeRole == FieldRangeRole.Start)
        {
            value = 1000m;
            if (maxBound.HasValue && value > maxBound.Value)
            {
                value = minBound.HasValue
                    ? minBound.Value
                    : (maxBound.Value > 1m ? Math.Floor(maxBound.Value / 2m) : maxBound.Value - step);
            }

            if (minBound.HasValue && value < minBound.Value)
            {
                value = minBound.Value;
            }
        }
        else if (rangeRole == FieldRangeRole.End)
        {
            value = 2000m;
            if (minBound.HasValue && value <= minBound.Value)
            {
                decimal bumped = minBound.Value + (isIntegral ? 1000m : 1m);
                value = maxBound.HasValue ? Math.Min(maxBound.Value, bumped) : bumped;
            }

            if (maxBound.HasValue && value > maxBound.Value)
            {
                value = maxBound.Value;
            }

            if (minBound.HasValue && value < minBound.Value)
            {
                value = minBound.Value;
            }
        }
        else
        {
            value = 1m;
            if (minBound.HasValue && value < minBound.Value)
            {
                value = minBound.Value;
            }

            if (maxBound.HasValue && value > maxBound.Value)
            {
                value = maxBound.Value;
            }
        }

        return value;
    }

    private static object BoxNumericSampleValue(decimal value, string typeName)
    {
        if (typeName.Contains("Int64", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "long", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "ulong", StringComparison.OrdinalIgnoreCase))
        {
            return (long)Math.Clamp(value, (decimal)long.MinValue, (decimal)long.MaxValue);
        }

        if (IsIntegralNumericTypeName(typeName))
        {
            if (value is >= int.MinValue and <= int.MaxValue)
            {
                return (int)value;
            }

            return (long)Math.Clamp(value, (decimal)long.MinValue, (decimal)long.MaxValue);
        }

        return value;
    }

    private static string SynthesizeSampleString(MFieldConstraintDescriptor field)
    {
        int? minLen = field.MinLength is int ml and > 0 ? ml : null;
        int? maxLen = field.MaxLength is int xl and > 0 ? xl : null;
        if (minLen.HasValue && maxLen.HasValue && minLen.Value > maxLen.Value)
        {
            minLen = maxLen;
        }

        if (field.IsEmail)
        {
            const string defaultEmail = "security-test@example.invalid";
            if (!maxLen.HasValue || maxLen.Value >= defaultEmail.Length)
            {
                return defaultEmail;
            }

            if (maxLen.Value >= 7)
            {
                return "a@b.com";
            }

            if (maxLen.Value >= 6)
            {
                return "a@b.io";
            }
        }

        if (!string.IsNullOrWhiteSpace(field.RegexPattern))
        {
            Match altMatch = AnchoredLiteralAlternationRegex.Match(field.RegexPattern.Trim());
            if (altMatch.Success)
            {
                string firstAllowed = altMatch.Groups[1].Value;
                if ((!minLen.HasValue || firstAllowed.Length >= minLen.Value)
                    && (!maxLen.HasValue || firstAllowed.Length <= maxLen.Value))
                {
                    return firstAllowed;
                }
            }
        }

        int lower = minLen ?? 1;
        int upper = maxLen ?? Math.Max(6, lower);
        int targetLength = Math.Min(Math.Clamp(6, lower, upper), 1024);

        if (!string.IsNullOrWhiteSpace(field.RegexPattern))
        {
            string pattern = field.RegexPattern.Trim();
            bool digitsOnlyHint = (pattern.Contains("[0-9]", StringComparison.Ordinal)
                    || pattern.Contains("\\d", StringComparison.Ordinal))
                && !pattern.Contains("A-Z", StringComparison.Ordinal)
                && !pattern.Contains("a-z", StringComparison.Ordinal);
            if (digitsOnlyHint)
            {
                const string digits = "1234567890";
                StringBuilder digitBuilder = new(targetLength);
                for (int i = 0; i < targetLength; i++)
                {
                    digitBuilder.Append(digits[i % digits.Length]);
                }

                return digitBuilder.ToString();
            }

            bool uppercaseOnlyHint = pattern.Contains("A-Z", StringComparison.Ordinal)
                && !pattern.Contains("a-z", StringComparison.Ordinal);
            if (uppercaseOnlyHint)
            {
                return BuildBoundedAlphaSample(targetLength, preferUppercase: true);
            }
        }

        return BuildBoundedAlphaSample(targetLength, preferUppercase: targetLength < 6);
    }

    private static string BuildBoundedAlphaSample(int targetLength, bool preferUppercase)
    {
        if (targetLength <= 0)
        {
            return string.Empty;
        }

        if (targetLength == 6)
        {
            return preferUppercase ? "SAMPLE" : "sample";
        }

        if (targetLength > 6)
        {
            string prefix = preferUppercase ? "SAMPLE" : "sample";
            char pad = preferUppercase ? 'A' : 'a';
            return prefix + new string(pad, targetLength - 6);
        }

        string shortToken = targetLength switch
        {
            1 => "A",
            2 => "AA",
            3 => "AAA",
            4 => "SAMP",
            5 => "SAMPL",
            _ => "SAMPLE"
        };

        return preferUppercase ? shortToken : shortToken.ToLowerInvariant();
    }

    private static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name) || char.IsLower(name[0]))
        {
            return name;
        }

        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static string NormalizeBaseUrl(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return DefaultBaseUrl;
        }

        return baseUrl.Trim().TrimEnd('/');
    }

    private static string EscapeBashSingleQuoted(string value)
    {
        return "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    }

    private static string SanitizeSingleLine(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
    }

    private static string EscapeCSharpStringLiteral(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);
    }

    private static string SanitizeTypeOrNamespaceName(string? rawName, string fallback)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return fallback;
        }

        string[] segments = rawName.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        List<string> validSegments = [];
        foreach (string segment in segments)
        {
            string cleaned = InvalidIdentifierCharRegex.Replace(segment, "_").Trim('_');
            if (string.IsNullOrEmpty(cleaned))
            {
                continue;
            }

            if (char.IsDigit(cleaned[0]))
            {
                cleaned = "_" + cleaned;
            }

            validSegments.Add(cleaned);
        }

        return validSegments.Count > 0 ? string.Join(".", validSegments) : fallback;
    }

    private static string BuildUniqueMethodName(
        int index,
        string? ruleId,
        string? endpointId,
        HashSet<string> usedNames)
    {
        string safeRule = InvalidIdentifierCharRegex.Replace(ruleId ?? "RULE", "_").Trim('_');
        if (string.IsNullOrEmpty(safeRule))
        {
            safeRule = "RULE";
        }

        string safeEndpoint = InvalidIdentifierCharRegex.Replace(endpointId ?? "Endpoint", "_").Trim('_');
        if (string.IsNullOrEmpty(safeEndpoint))
        {
            safeEndpoint = "Endpoint";
        }

        if (safeEndpoint.Length > 48)
        {
            safeEndpoint = safeEndpoint[..48].TrimEnd('_');
        }

        string candidate = $"Regression_{index.ToString("D2", CultureInfo.InvariantCulture)}_{safeRule}_{safeEndpoint}";
        string uniqueName = candidate;
        int suffix = 2;
        while (!usedNames.Add(uniqueName))
        {
            uniqueName = $"{candidate}_{suffix.ToString(CultureInfo.InvariantCulture)}";
            suffix++;
        }

        return uniqueName;
    }

    private static SecurityFlowTranscript? FindMatchingTranscript(
        MSecurityAuditReport report,
        MSecurityFinding finding)
    {
        IReadOnlyList<SecurityFlowTranscript> transcripts = report.FlowTranscripts ?? [];
        if (transcripts.Count == 0)
        {
            return null;
        }

        SecurityFlowTranscript? exact = transcripts.FirstOrDefault(t =>
            string.Equals(t.RuleId, finding.RuleId, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(t.EndpointId)
            && string.Equals(t.EndpointId, finding.EndpointId, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        if (!string.IsNullOrWhiteSpace(finding.EndpointId))
        {
            SecurityFlowTranscript? byChainName = transcripts.FirstOrDefault(t =>
                string.Equals(t.RuleId, finding.RuleId, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(t.ChainName)
                && t.ChainName.Contains(finding.EndpointId, StringComparison.OrdinalIgnoreCase));
            if (byChainName is not null)
            {
                return byChainName;
            }
        }

        return null;
    }

    private static IReadOnlyList<SecurityFlowStepRecord> ResolveTranscriptSteps(SecurityFlowTranscript? transcript)
    {
        if (transcript is null)
        {
            return [];
        }

        return transcript.MinimalShrunkSteps.Count > 0
            ? transcript.MinimalShrunkSteps
            : transcript.OriginalSteps;
    }

    private static string CombineBaseAndRelativeUrl(string normalizedBaseUrl, string? relativeUri)
    {
        if (string.IsNullOrWhiteSpace(relativeUri))
        {
            return normalizedBaseUrl + "/";
        }

        if (relativeUri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || relativeUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return relativeUri;
        }

        return relativeUri.StartsWith('/')
            ? normalizedBaseUrl + relativeUri
            : normalizedBaseUrl + "/" + relativeUri;
    }

    private static Dictionary<string, string> BuildStepHeaders(
        SecurityFlowStepRecord step,
        string? authSchemeName = null,
        IReadOnlyDictionary<string, string>? harvestedNonJwtHeaders = null)
    {
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Accept"] = "application/json"
        };

        if (!string.IsNullOrWhiteSpace(step.RequestBody))
        {
            headers["Content-Type"] = "application/json";
        }

        if (step.Persona != SecurityPersonaDescriptor.Anonymous && IsNonJwtAuthScheme(authSchemeName) && authSchemeName is not null)
        {
            if (harvestedNonJwtHeaders is { Count: > 0 })
            {
                foreach (KeyValuePair<string, string> kv in harvestedNonJwtHeaders)
                {
                    headers[kv.Key] = kv.Value;
                }
            }
            else
            {
                ApplyNonJwtSchemeTemplateHeaders(authSchemeName, headers);
            }

            return headers;
        }

        switch (step.Persona)
        {
            case SecurityPersonaDescriptor.AuthorizedOwner:
                headers["Authorization"] = "Bearer <OWNER_ACCESS_TOKEN>";
                headers["X-Tenant-Id"] = "tenant-a";
                break;
            case SecurityPersonaDescriptor.CrossTenantAttacker:
                headers["Authorization"] = "Bearer <TENANT_B_ACCESS_TOKEN>";
                headers["X-Tenant-Id"] = "tenant-b";
                break;
            case SecurityPersonaDescriptor.IntraTenantNonOwner:
                headers["Authorization"] = "Bearer <USER_B_TENANT_A_TOKEN>";
                headers["X-Tenant-Id"] = "tenant-a";
                break;
            case SecurityPersonaDescriptor.InsufficientPermissionOrRole:
                headers["Authorization"] = "Bearer <LOW_PRIVILEGE_TOKEN>";
                headers["X-Tenant-Id"] = "tenant-a";
                break;
            case SecurityPersonaDescriptor.RevokedToken:
                headers["Authorization"] = "Bearer <REVOKED_ACCESS_TOKEN>";
                headers["X-Tenant-Id"] = "tenant-a";
                break;
            case SecurityPersonaDescriptor.ExpiredToken:
                headers["Authorization"] = "Bearer <EXPIRED_ACCESS_TOKEN>";
                break;
            case SecurityPersonaDescriptor.TenantHeaderClaimMismatch:
                headers["Authorization"] = "Bearer <TENANT_A_ACCESS_TOKEN>";
                headers["X-Tenant-Id"] = "tenant-b";
                break;
        }

        return headers;
    }

    private static bool IsConfigSecretFinding(MSecurityFinding finding)
    {
        return string.Equals(finding.RuleId, MSecurityRuleIds.MSEC004, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(finding.CweId, "CWE-798", StringComparison.OrdinalIgnoreCase)
                || (finding.Evidence?.Contains("ConfigFile=", StringComparison.OrdinalIgnoreCase) ?? false));
    }

    private static bool IsNonHttpFinding(MSecurityFinding finding)
    {
        return IsConfigSecretFinding(finding)
            || finding.EndpointId.StartsWith("GRPC ", StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC309, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC310, StringComparison.OrdinalIgnoreCase)
            || finding.EndpointId.StartsWith("EVENT ", StringComparison.OrdinalIgnoreCase)
            || finding.EndpointId.StartsWith("JOB ", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> ExtractRedactedKeyPaths(string evidence)
    {
        if (string.IsNullOrWhiteSpace(evidence))
        {
            return [];
        }

        const string prefix = "RedactedKeyPaths=";
        int idx = evidence.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return [];
        }

        int start = idx + prefix.Length;
        int end = start;
        while (end < evidence.Length && evidence[end] != '\r' && evidence[end] != '\n')
        {
            end++;
        }

        string raw = evidence[start..end].Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        List<string> results = [];
        string[] parts = raw.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            if (part.Contains('=', StringComparison.Ordinal))
            {
                break;
            }

            string sanitized = SanitizeSingleLine(part);
            if (!string.IsNullOrWhiteSpace(sanitized))
            {
                results.Add(sanitized);
            }
        }

        return results;
    }

    private static ReproducerCardModel BuildConfigSecretReproducerCard(MSecurityFinding finding)
    {
        string evidence = finding.Evidence ?? string.Empty;
        string configFile = SanitizeSingleLine(
            ExtractEvidenceToken(evidence, "ConfigFile=")
            ?? finding.LocationMember
            ?? "appsettings.json");
        IReadOnlyList<string> redactedKeyPaths = ExtractRedactedKeyPaths(evidence);

        StringBuilder httpSb = new();
        httpSb.AppendLine("# Non-HTTP Configuration Secret Finding (Static Audit — no HTTP request applies)");
        httpSb.Append("# Config File: ").AppendLine(configFile);
        httpSb.AppendLine("# Redacted Key Paths (secret values intentionally omitted):");
        if (redactedKeyPaths.Count > 0)
        {
            foreach (string keyPath in redactedKeyPaths)
            {
                httpSb.Append("#   - ").AppendLine(keyPath);
            }
        }
        else
        {
            httpSb.AppendLine("#   - (see finding message / evidence)");
        }

        httpSb.AppendLine("# Local Verification & Remediation:");
        httpSb.Append("#   1. Confirm git tracking: git ls-files -- ").AppendLine(EscapeBashSingleQuoted(configFile));
        httpSb.AppendLine("#   2. Audit the redacted key path(s) above in the committed file (never log or commit live secret values).");
        httpSb.Append("#   3. Rotate exposed credentials and move them to environment variables or a secret store.");

        string keyPathsSummary = redactedKeyPaths.Count > 0
            ? string.Join(", ", redactedKeyPaths)
            : "(see finding message / evidence)";

        StringBuilder curlSb = new();
        curlSb.Append("# Non-HTTP Configuration Secret Verification (Static Audit — no HTTP request applies)\n");
        curlSb.Append("# Config File: ").Append(configFile).Append('\n');
        curlSb.Append("# Redacted Key Paths (values intentionally omitted): ").Append(keyPathsSummary).Append('\n');
        curlSb.Append("# Remediation: Rotate exposed credentials and move them to environment variables or a secret store.\n");
        curlSb.Append("git ls-files -- ").Append(EscapeBashSingleQuoted(configFile));

        return new ReproducerCardModel(
            CurlCommand: curlSb.ToString(),
            HttpRequest: httpSb.ToString(),
            PersonaLabel: "StaticConfigAudit (Non-HTTP)",
            IsMultiStep: false);
    }

    private static ReproducerCardModel BuildNonHttpReproducerCard(MSecurityFinding finding, string normalizedBaseUrl)
    {
        if (IsConfigSecretFinding(finding))
        {
            return BuildConfigSecretReproducerCard(finding);
        }

        if (finding.EndpointId.StartsWith("GRPC ", StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC309, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC310, StringComparison.OrdinalIgnoreCase))
        {
            string evidenceText = finding.Evidence ?? string.Empty;
            string grpcPath = ExtractEvidenceToken(evidenceText, "GrpcPath=")
                ?? (finding.EndpointId.StartsWith("GRPC ", StringComparison.OrdinalIgnoreCase)
                    ? finding.EndpointId[5..].Trim()
                    : finding.EndpointId.Trim());
            string grpcTarget = grpcPath.TrimStart('/');

            // Resolve concrete RPC method when EndpointId is service-grouped (e.g., "pkg.Svc/*")
            IReadOnlyList<string> affectedMethods = ExtractBracketedEvidenceList(evidenceText, "AffectedMethods=");
            if (grpcTarget.EndsWith("/*", StringComparison.Ordinal) && affectedMethods.Count > 0)
            {
                grpcTarget = grpcTarget[..^1] + affectedMethods[0];
            }

            string hostPort = ResolveGrpcHostPort(evidenceText, normalizedBaseUrl);

            string persona = ExtractEvidenceToken(evidenceText, "Persona=")
                ?? (evidenceText.Contains("ForgedJwt", StringComparison.OrdinalIgnoreCase)
                    ? "ForgedJwt"
                    : "Anonymous");

            Dictionary<string, string> appliedHeaders = ParseAppliedHeaders(evidenceText);

            // Merge TenantHeaderUsed=HeaderName=HeaderValue (when present and not "none") into gRPC headers
            (string HeaderName, string HeaderValue)? tenantHeader = ParseTenantHeaderUsed(evidenceText);
            if (tenantHeader.HasValue && !appliedHeaders.ContainsKey(tenantHeader.Value.HeaderName))
            {
                appliedHeaders[tenantHeader.Value.HeaderName] = tenantHeader.Value.HeaderValue;
            }

            StringBuilder headerFlags = new();
            List<string> headerCommentLines = [];

            if (appliedHeaders.Count > 0)
            {
                foreach (KeyValuePair<string, string> kv in appliedHeaders)
                {
                    headerFlags.Append(" -H ").Append(EscapeBashSingleQuoted($"{kv.Key}: {kv.Value}"));
                    headerCommentLines.Add($"{kv.Key}: {kv.Value}");
                }
            }
            else if (string.Equals(persona, "ForgedJwt", StringComparison.OrdinalIgnoreCase))
            {
                headerFlags.Append(" -H 'authorization: Bearer invalid.forged.token'");
                headerCommentLines.Add("authorization: Bearer invalid.forged.token");
            }
            else if (!string.Equals(persona, "Anonymous", StringComparison.OrdinalIgnoreCase))
            {
                headerFlags.Append(" -H 'authorization: Bearer <AUTHORIZED_USER_JWT>'");
                headerCommentLines.Add("authorization: Bearer <AUTHORIZED_USER_JWT>");
            }

            string grpcPayload = "{}";
            int payloadIdx = evidenceText.IndexOf("Payload=", StringComparison.OrdinalIgnoreCase);
            if (payloadIdx >= 0)
            {
                string rawAfter = evidenceText[(payloadIdx + "Payload=".Length)..].Trim();
                int semiIdx = FindEvidenceFieldEnd(rawAfter);
                string candidate = (semiIdx >= 0 ? rawAfter[..semiIdx] : rawAfter).Trim();
                if (candidate.StartsWith('{'))
                {
                    grpcPayload = candidate;
                }
            }

            string grpcCommandLine = $"grpcurl -plaintext{headerFlags} -d {EscapeBashSingleQuoted(grpcPayload)} {hostPort} {grpcTarget}";
            const string protoReflectionNote =
                "# Note: If gRPC Server Reflection is disabled on this service, add: -import-path <proto-dir> -proto <service>.proto";

            StringBuilder grpcCurlSb = new();
            if (affectedMethods.Count > 1)
            {
                grpcCurlSb.Append("# Affected methods (").Append(affectedMethods.Count.ToString(CultureInfo.InvariantCulture))
                    .Append("): ").Append(SanitizeSingleLine(string.Join(", ", affectedMethods))).Append('\n');
            }

            grpcCurlSb.Append(protoReflectionNote).Append('\n');
            grpcCurlSb.Append(grpcCommandLine);

            StringBuilder grpcHttp = new();
            grpcHttp.AppendLine("# Non-HTTP/1.1 gRPC (HTTP/2 h2c) Reproducer — execute with grpcurl (REST Client does not support protobuf framing):");
            grpcHttp.Append("# Service/Method: ").AppendLine(SanitizeSingleLine(grpcTarget));
            if (affectedMethods.Count > 1)
            {
                grpcHttp.Append("# Affected Methods (").Append(affectedMethods.Count.ToString(CultureInfo.InvariantCulture))
                    .Append("): ").AppendLine(SanitizeSingleLine(string.Join(", ", affectedMethods)));
            }

            grpcHttp.Append("# Target: ").Append(SanitizeSingleLine(hostPort)).AppendLine(" (HTTP/2 plaintext)");
            if (headerCommentLines.Count > 0)
            {
                grpcHttp.Append("# Headers: ").AppendLine(SanitizeSingleLine(string.Join(", ", headerCommentLines)));
            }
            else
            {
                grpcHttp.AppendLine("# Headers: (none — anonymous probe)");
            }

            grpcHttp.AppendLine(protoReflectionNote);
            grpcHttp.Append("# Command:\n#   ").Append(grpcCommandLine);

            return new ReproducerCardModel(
                CurlCommand: grpcCurlSb.ToString(),
                HttpRequest: grpcHttp.ToString(),
                PersonaLabel: persona,
                IsMultiStep: false);
        }

        if (finding.EndpointId.StartsWith("EVENT ", StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC311, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC312, StringComparison.OrdinalIgnoreCase))
        {
            return BuildEventConsumerReproducerCard(finding);
        }

        string target = SanitizeSingleLine(finding.EndpointId);
        string evidence = SanitizeSingleLine(finding.Evidence ?? string.Empty);
        string snippet = $"# In-Process Async Audit Reproducer ({target})\n# Rule: {SanitizeSingleLine(finding.RuleId)}\n# Evidence: {evidence}\ndotnet test --filter FullyQualifiedName~Security";

        return new ReproducerCardModel(
            CurlCommand: snippet,
            HttpRequest: snippet,
            PersonaLabel: "AmbientFreeWorkerScope",
            IsMultiStep: false);
    }

    private static ReproducerCardModel BuildEventConsumerReproducerCard(MSecurityFinding finding)
    {
        string evidence = finding.Evidence ?? string.Empty;
        string handler = ResolveEventHandlerLabel(finding);
        string? probe = ExtractEvidenceSegmentUntilSemicolon(evidence, "Probe=");
        string? eventType = ExtractEvidenceSegmentUntilSemicolon(evidence, "EventType=");
        string? topAppFrame = ExtractEvidenceSegmentUntilSemicolon(evidence, "TopAppFrame=");
        string? nullContractFields = ExtractEvidenceSegmentUntilSemicolon(evidence, "NullContractFields=");
        string? busRetryPolicy = ExtractEvidenceSegmentUntilSemicolon(evidence, "BusRetryPolicy=");
        string? headers = ExtractEvidenceSegmentUntilSemicolon(evidence, "Headers=");
        string? payloadJson = ExtractEvidenceJsonField(evidence, "PayloadJson=");
        string? exception = ExtractEvidenceSegmentUntilSemicolon(evidence, "Exception=");
        string? sql = ExtractEvidenceSegmentUntilSemicolon(evidence, "Sql=");
        string? tables = ExtractEvidenceSegmentUntilSemicolon(evidence, "Tables=")
            ?? ExtractEvidenceSegmentUntilSemicolon(evidence, "Table=");

        bool hasStructuredDetails = !string.IsNullOrWhiteSpace(eventType)
            || !string.IsNullOrWhiteSpace(topAppFrame)
            || !string.IsNullOrWhiteSpace(nullContractFields)
            || !string.IsNullOrWhiteSpace(busRetryPolicy)
            || !string.IsNullOrWhiteSpace(headers)
            || !string.IsNullOrWhiteSpace(payloadJson);

        StringBuilder httpSb = new();
        httpSb.AppendLine("# Event Consumer In-Process Reproducer (Non-HTTP)");
        httpSb.Append("# Rule: ").Append(SanitizeSingleLine(finding.RuleId));
        if (!string.IsNullOrWhiteSpace(probe))
        {
            httpSb.Append(" | Probe: ").Append(SanitizeSingleLine(probe));
        }

        httpSb.AppendLine();
        httpSb.Append("# Handler: ").AppendLine(handler);

        if (!string.IsNullOrWhiteSpace(eventType))
        {
            httpSb.Append("# EventType: ").AppendLine(SanitizeSingleLine(eventType));
        }

        if (!string.IsNullOrWhiteSpace(topAppFrame))
        {
            httpSb.Append("# TopAppFrame: ").AppendLine(SanitizeSingleLine(topAppFrame));
        }

        if (!string.IsNullOrWhiteSpace(nullContractFields))
        {
            httpSb.Append("# NullContractFields: ").AppendLine(SanitizeSingleLine(nullContractFields));
        }

        if (!string.IsNullOrWhiteSpace(busRetryPolicy))
        {
            httpSb.Append("# BusRetryPolicy: ").AppendLine(SanitizeSingleLine(busRetryPolicy));
        }

        if (!string.IsNullOrWhiteSpace(headers))
        {
            httpSb.Append("# Headers: ").AppendLine(SanitizeSingleLine(headers));
        }

        if (!string.IsNullOrWhiteSpace(tables))
        {
            httpSb.Append("# Tables: ").AppendLine(SanitizeSingleLine(tables));
        }

        if (!string.IsNullOrWhiteSpace(sql))
        {
            httpSb.Append("# Sql: ").AppendLine(SanitizeSingleLine(sql));
        }

        if (!string.IsNullOrWhiteSpace(payloadJson))
        {
            httpSb.AppendLine("# PayloadJson:");
            httpSb.Append("#   ").AppendLine(SanitizeSingleLine(payloadJson));
        }

        if (!string.IsNullOrWhiteSpace(exception))
        {
            httpSb.Append("# Exception: ").AppendLine(SanitizeSingleLine(exception));
        }

        if (!hasStructuredDetails && !string.IsNullOrWhiteSpace(evidence))
        {
            httpSb.Append("# Evidence: ").AppendLine(SanitizeSingleLine(evidence));
        }

        httpSb.AppendLine("# Reproduce locally by dispatching the payload & headers above to the consumer, or re-run:");
        httpSb.Append("#   dotnet test --filter FullyQualifiedName~Security");

        StringBuilder curlSb = new();
        curlSb.Append("# Event Consumer In-Process Reproducer (Non-HTTP)\n");
        curlSb.Append("# Rule: ").Append(SanitizeSingleLine(finding.RuleId));
        if (!string.IsNullOrWhiteSpace(probe))
        {
            curlSb.Append(" | Probe: ").Append(SanitizeSingleLine(probe));
        }

        curlSb.Append('\n');
        curlSb.Append("# Handler: ").Append(handler).Append('\n');

        if (!string.IsNullOrWhiteSpace(eventType))
        {
            curlSb.Append("# EventType: ").Append(SanitizeSingleLine(eventType)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(topAppFrame))
        {
            curlSb.Append("# TopAppFrame: ").Append(SanitizeSingleLine(topAppFrame)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(nullContractFields))
        {
            curlSb.Append("# NullContractFields: ").Append(SanitizeSingleLine(nullContractFields)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(busRetryPolicy))
        {
            curlSb.Append("# BusRetryPolicy: ").Append(SanitizeSingleLine(busRetryPolicy)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(headers))
        {
            curlSb.Append("# Headers: ").Append(SanitizeSingleLine(headers)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(tables))
        {
            curlSb.Append("# Tables: ").Append(SanitizeSingleLine(tables)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(sql))
        {
            curlSb.Append("# Sql: ").Append(SanitizeSingleLine(sql)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(payloadJson))
        {
            curlSb.Append("# PayloadJson: ").Append(SanitizeSingleLine(payloadJson)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(exception))
        {
            curlSb.Append("# Exception: ").Append(SanitizeSingleLine(exception)).Append('\n');
        }

        if (!hasStructuredDetails && !string.IsNullOrWhiteSpace(evidence))
        {
            curlSb.Append("# Evidence: ").Append(SanitizeSingleLine(evidence)).Append('\n');
        }

        curlSb.Append("dotnet test --filter 'FullyQualifiedName~Security'");

        string personaLabel = !string.IsNullOrWhiteSpace(probe)
            ? $"EventConsumer ({SanitizeSingleLine(probe)})"
            : "AmbientFreeWorkerScope";

        return new ReproducerCardModel(
            CurlCommand: curlSb.ToString(),
            HttpRequest: httpSb.ToString().TrimEnd(),
            PersonaLabel: personaLabel,
            IsMultiStep: false);
    }

    private static string ResolveEventHandlerLabel(MSecurityFinding finding)
    {
        string typeName = SanitizeSingleLine(finding.LocationType);
        string memberName = SanitizeSingleLine(finding.LocationMember);
        if (!string.IsNullOrWhiteSpace(typeName) && !string.IsNullOrWhiteSpace(memberName))
        {
            return $"{typeName}.{memberName}";
        }

        if (!string.IsNullOrWhiteSpace(typeName))
        {
            return typeName;
        }

        if (!string.IsNullOrWhiteSpace(memberName))
        {
            return memberName;
        }

        string endpointId = SanitizeSingleLine(finding.EndpointId);
        return endpointId.StartsWith("EVENT ", StringComparison.OrdinalIgnoreCase)
            ? endpointId[6..].Trim()
            : endpointId;
    }

    private static string? ExtractEvidenceSegmentUntilSemicolon(string evidence, string keyPrefix)
    {
        if (string.IsNullOrWhiteSpace(evidence))
        {
            return null;
        }

        int idx = evidence.IndexOf(keyPrefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }

        int start = idx + keyPrefix.Length;
        int end = start;
        int bracketDepth = 0;
        int parenDepth = 0;
        while (end < evidence.Length)
        {
            char c = evidence[end];
            if (c is '\r' or '\n')
            {
                break;
            }

            if (c == '[')
            {
                bracketDepth++;
            }
            else if (c == ']' && bracketDepth > 0)
            {
                bracketDepth--;
            }
            else if (c == '(')
            {
                parenDepth++;
            }
            else if (c == ')' && parenDepth > 0)
            {
                parenDepth--;
            }
            else if (c == ';' && bracketDepth == 0 && parenDepth == 0)
            {
                break;
            }

            end++;
        }

        string value = evidence[start..end].Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? ExtractEvidenceJsonField(string evidence, string keyPrefix)
    {
        if (string.IsNullOrWhiteSpace(evidence))
        {
            return null;
        }

        int idx = evidence.IndexOf(keyPrefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }

        string rawAfter = evidence[(idx + keyPrefix.Length)..].Trim();
        if (string.IsNullOrWhiteSpace(rawAfter))
        {
            return null;
        }

        int endIdx = FindEvidenceFieldEnd(rawAfter);
        if (endIdx < 0)
        {
            // Handle payloads truncated mid-JSON (e.g. "...; Exception=...") so trailing evidence fields are not swallowed.
            int exceptionSep = rawAfter.IndexOf("; Exception=", StringComparison.OrdinalIgnoreCase);
            if (exceptionSep >= 0)
            {
                endIdx = exceptionSep;
            }
        }

        string candidate = (endIdx >= 0 ? rawAfter[..endIdx] : rawAfter).Trim();
        return string.IsNullOrWhiteSpace(candidate) ? null : candidate;
    }

    private static string ResolveGrpcHostPort(string evidenceText, string normalizedBaseUrl)
    {
        string fallbackHost = Uri.TryCreate(normalizedBaseUrl, UriKind.Absolute, out Uri? baseUri)
            ? baseUri.Host
            : "localhost";
        string fallbackPort = baseUri is not null
            ? baseUri.Port.ToString(CultureInfo.InvariantCulture)
            : "5000";

        string? explicitPort = ExtractEvidenceToken(evidenceText, "GrpcPort=")
            ?? ExtractEvidenceToken(evidenceText, "InternalPort=");
        if (!string.IsNullOrWhiteSpace(explicitPort))
        {
            return $"{fallbackHost}:{explicitPort}";
        }

        string? postureSource = ExtractEvidenceToken(evidenceText, "PostureSource=");
        if (!string.IsNullOrWhiteSpace(postureSource))
        {
            int lastEq = postureSource.LastIndexOf('=');
            string rawEndpoint = lastEq >= 0 && lastEq + 1 < postureSource.Length
                ? postureSource[(lastEq + 1)..].Trim()
                : postureSource.Trim();

            if (int.TryParse(rawEndpoint, NumberStyles.Integer, CultureInfo.InvariantCulture, out int numericPort)
                && numericPort is >= 1 and <= 65535)
            {
                return $"{fallbackHost}:{numericPort.ToString(CultureInfo.InvariantCulture)}";
            }

            // Normalize Kestrel wildcard bind addresses (http://+:8081, http://*:8081, http://0.0.0.0:8081)
            string sanitizedUrl = rawEndpoint
                .Replace("://+:", "://127.0.0.1:", StringComparison.Ordinal)
                .Replace("://*:", "://127.0.0.1:", StringComparison.Ordinal)
                .Replace("://0.0.0.0:", "://127.0.0.1:", StringComparison.Ordinal)
                .Replace("://[::]:", "://127.0.0.1:", StringComparison.Ordinal);

            if (Uri.TryCreate(sanitizedUrl, UriKind.Absolute, out Uri? parsedUri) && parsedUri.Port > 0)
            {
                string host = string.IsNullOrWhiteSpace(parsedUri.Host) ? "127.0.0.1" : parsedUri.Host;
                return $"{host}:{parsedUri.Port.ToString(CultureInfo.InvariantCulture)}";
            }
        }

        return $"{fallbackHost}:{fallbackPort}";
    }

    private static IReadOnlyList<string> ExtractBracketedEvidenceList(string evidence, string keyPrefix)
    {
        if (string.IsNullOrWhiteSpace(evidence))
        {
            return [];
        }

        int idx = evidence.IndexOf(keyPrefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return [];
        }

        int start = idx + keyPrefix.Length;
        while (start < evidence.Length && char.IsWhiteSpace(evidence[start]))
        {
            start++;
        }

        if (start >= evidence.Length)
        {
            return [];
        }

        string raw;
        if (evidence[start] == '[')
        {
            int closeIdx = evidence.IndexOf(']', start + 1);
            if (closeIdx <= start + 1)
            {
                return [];
            }

            raw = evidence[(start + 1)..closeIdx];
        }
        else
        {
            int endIdx = evidence.IndexOfAny([';', '\r', '\n'], start);
            raw = endIdx >= 0 ? evidence[start..endIdx] : evidence[start..];
        }

        return raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .ToList();
    }

    private static (string HeaderName, string HeaderValue)? ParseTenantHeaderUsed(string evidence)
    {
        string? raw = ExtractEvidenceToken(evidence, "TenantHeaderUsed=");
        if (string.IsNullOrWhiteSpace(raw)
            || string.Equals(raw, "none", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        int sepIdx = raw.IndexOf('=');
        if (sepIdx <= 0)
        {
            sepIdx = raw.IndexOf(':');
        }

        if (sepIdx <= 0 || sepIdx >= raw.Length - 1)
        {
            return null;
        }

        string name = raw[..sepIdx].Trim();
        string value = raw[(sepIdx + 1)..].Trim();
        return !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(value)
            ? (name, value)
            : null;
    }

    private static string EscapeSingleQuotes(string value)
    {
        return (value ?? string.Empty).Replace("'", "'\\''", StringComparison.Ordinal);
    }

    internal sealed record ReproducerCardModel(
        string CurlCommand,
        string HttpRequest,
        string PersonaLabel,
        bool IsMultiStep);

    private static (string? HttpComment, string? CurlComment) BuildMsec003TruncationFollowUpComments(
        MSecurityFinding finding,
        MApiSecurityEndpointNode? endpoint,
        string method,
        string url,
        string evidence)
    {
        if (!string.Equals(finding.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase)
            || !BodyHttpMethods.Contains(method))
        {
            return (null, null);
        }

        string? rawDbMaxLength = ExtractEvidenceToken(evidence, "DbMaxLength=");
        bool hasDbMaxLength = int.TryParse(rawDbMaxLength, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dbMaxLength)
            && dbMaxLength > 0;
        bool isSilentDomainTruncation = evidence.Contains("DomainTruncationDetected=True", StringComparison.OrdinalIgnoreCase)
            || (finding.Message?.Contains("Silent data truncation", StringComparison.OrdinalIgnoreCase) ?? false)
            || (finding.Message?.Contains("truncates value before persistence", StringComparison.OrdinalIgnoreCase) ?? false);

        if (!isSilentDomainTruncation && !hasDbMaxLength)
        {
            return (null, null);
        }

        string? propName = ResolveMsec003PropertyName(finding, endpoint, evidence);
        if (isSilentDomainTruncation)
        {
            string fieldLabel = !string.IsNullOrWhiteSpace(propName) ? ToCamelCase(propName) : "target field";
            string followUpUrl = string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                ? $"{url.TrimEnd('/')}/<created-id>"
                : url;
            string limitClause = hasDbMaxLength
                ? $"truncated to {dbMaxLength.ToString(CultureInfo.InvariantCulture)} chars (DB column max length)"
                : "silently truncated in storage";

            string httpComment = $"# Follow-up verification: GET {followUpUrl} and inspect '{fieldLabel}' to observe persisted value {limitClause}.";
            string curlComment = $"# Follow-up verification: curl -i -X GET {EscapeBashSingleQuoted(followUpUrl)}  # inspect '{fieldLabel}' to observe value {limitClause}";
            return (httpComment, curlComment);
        }

        string? dbColumn = ExtractEvidenceToken(evidence, "DbColumn=");
        string columnLabel = !string.IsNullOrWhiteSpace(dbColumn)
            ? dbColumn
            : (!string.IsNullOrWhiteSpace(propName) ? propName : "target column");
        string expectedComment = $"# Expected result: HTTP 500 Internal Server Error (SQL string/binary truncation on column '{columnLabel}' when value exceeds DB max length {dbMaxLength.ToString(CultureInfo.InvariantCulture)})";
        return (expectedComment, expectedComment);
    }

    private sealed record ReproducerRequestSpec(
        string Method,
        string Url,
        IReadOnlyDictionary<string, string> Headers,
        string? JsonBody,
        string PersonaLabel = "AuthorizedOwner",
        string? MultipartFieldName = null,
        string? MultipartFileName = null,
        string? FollowUpHttpComment = null,
        string? FollowUpCurlComment = null);
}
