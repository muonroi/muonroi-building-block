namespace Muonroi.SecurityTesting.OpenApi;

/// <summary>
/// Options controlling static in-memory OpenAPI / Swagger attack-surface analysis.
/// </summary>
public sealed class OpenApiAnalysisOptions
{
    /// <summary>
    /// Gets or sets the maximum number of HTTP operations analyzed from a single OpenAPI document.
    /// Defaults to <c>500</c>.
    /// </summary>
    public int MaxOperations { get; set; } = 500;

    /// <summary>
    /// Gets or sets the optional .NET project or namespace prefix used when generating <c>SecurityAuditTests.cs</c>.
    /// </summary>
    public string? ProjectName { get; set; }

    /// <summary>
    /// Gets or sets the ASP.NET Core entry-point class name (defaults to <c>Program</c>) used when generating <c>SecurityAuditTests.cs</c>.
    /// </summary>
    public string? EntryPointType { get; set; }
}

/// <summary>
/// Single OWASP API Security 2023 / MSEC static risk flag detected on an OpenAPI operation.
/// </summary>
/// <param name="RuleId">Canonical Muonroi Security rule identifier (for example <c>MSEC103</c>, <c>MSEC106</c>, <c>MSEC005</c>, <c>MSEC206</c>).</param>
/// <param name="Severity">Risk severity (<c>Critical</c>, <c>High</c>, <c>Medium</c>, or <c>Low</c>).</param>
/// <param name="Scope">Target tier (<c>OSS</c> or <c>Enterprise</c>).</param>
/// <param name="OwaspApiCategory">OWASP API Security 2023 category identifier (for example <c>API1:2023</c>, <c>API7:2023</c>).</param>
/// <param name="Title">Concise English description of the detected risk.</param>
/// <param name="RemediationHint">Actionable remediation and runtime probe guidance.</param>
/// <param name="MatchedFields">Optional schema property or parameter names that triggered the finding.</param>
public sealed record OpenApiRiskFlag(
    string RuleId,
    string Severity,
    string Scope,
    string OwaspApiCategory,
    string Title,
    string RemediationHint,
    IReadOnlyList<string> MatchedFields);

/// <summary>
/// Static security analysis summary for a single HTTP operation discovered in an OpenAPI document.
/// </summary>
/// <param name="EndpointId">Canonical endpoint key (<c>METHOD /route</c>).</param>
/// <param name="Method">HTTP method in uppercase.</param>
/// <param name="Route">OpenAPI path template.</param>
/// <param name="Summary">Operation summary or operationId.</param>
/// <param name="Archetype">Inferred operation archetype (<c>Reader</c>, <c>Creator</c>, <c>Updater</c>, <c>Deleter</c>, <c>Exporter</c>, or <c>PrivilegeSession</c>).</param>
/// <param name="AuthMode">Declared authentication posture (<c>Protected</c>, <c>Public</c>, <c>Mixed</c>, or <c>Missing</c>).</param>
/// <param name="IsDeprecated">Whether the operation is marked <c>"deprecated": true</c>.</param>
/// <param name="SecuritySchemes">Security scheme names attached to the operation.</param>
/// <param name="Risks">All static OWASP/MSEC risk flags detected for this operation.</param>
public sealed record OpenApiEndpointAnalysis(
    string EndpointId,
    string Method,
    string Route,
    string Summary,
    string Archetype,
    string AuthMode,
    bool IsDeprecated,
    IReadOnlyList<string> SecuritySchemes,
    IReadOnlyList<OpenApiRiskFlag> Risks);

/// <summary>
/// Consolidated attack-surface analysis report produced by <see cref="OpenApiAttackSurfaceAnalyzer"/>.
/// </summary>
/// <param name="SpecVersion">OpenAPI or Swagger specification version string.</param>
/// <param name="ApiTitle">API title from <c>info.title</c>.</param>
/// <param name="ApiVersion">API version from <c>info.version</c>.</param>
/// <param name="TotalEndpoints">Number of HTTP operations analyzed.</param>
/// <param name="Truncated">Whether analysis stopped at <see cref="OpenApiAnalysisOptions.MaxOperations"/>.</param>
/// <param name="AuthProtectedCount">Number of operations declaring an authentication scheme.</param>
/// <param name="AuthMissingCount">Number of operations without an authentication scheme.</param>
/// <param name="HighRiskCount">Total count of Critical/High risk flags.</param>
/// <param name="MediumRiskCount">Total count of Medium risk flags.</param>
/// <param name="BolaCandidates">Number of endpoints flagged as BOLA/IDOR (<c>MSEC103</c>) targets.</param>
/// <param name="BflaCandidates">Number of endpoints flagged as BFLA (<c>MSEC102</c>) targets.</param>
/// <param name="ToctouCandidates">Number of endpoints flagged as TOCTOU (<c>MSEC201</c>) targets.</param>
/// <param name="SsrfCandidates">Number of endpoints flagged as SSRF (<c>MSEC106</c>) targets.</param>
/// <param name="MassAssignmentCandidates">Number of endpoints flagged as Mass Assignment (<c>MSEC104</c>) targets.</param>
/// <param name="AuthBruteForceCandidates">Number of auth/OTP endpoints flagged for brute-force rate-limit checks (<c>MSEC206</c>).</param>
/// <param name="DeprecatedEndpoints">Number of exposed deprecated operations (<c>MSEC005</c>).</param>
/// <param name="DetectedSchemes">Security scheme names declared in the specification.</param>
/// <param name="Endpoints">Per-endpoint static analysis results.</param>
/// <param name="GeneratedTestCs">Ready-to-paste xUnit <c>SecurityAuditTests.cs</c> source code.</param>
public sealed record OpenApiAttackSurfaceReport(
    string SpecVersion,
    string ApiTitle,
    string ApiVersion,
    int TotalEndpoints,
    bool Truncated,
    int AuthProtectedCount,
    int AuthMissingCount,
    int HighRiskCount,
    int MediumRiskCount,
    int BolaCandidates,
    int BflaCandidates,
    int ToctouCandidates,
    int SsrfCandidates,
    int MassAssignmentCandidates,
    int AuthBruteForceCandidates,
    int DeprecatedEndpoints,
    IReadOnlyList<string> DetectedSchemes,
    IReadOnlyList<OpenApiEndpointAnalysis> Endpoints,
    string GeneratedTestCs);
