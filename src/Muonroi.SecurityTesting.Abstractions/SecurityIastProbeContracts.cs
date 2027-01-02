namespace Muonroi.Core.Abstractions.SecurityTesting;

/// <summary>
/// Findings and probe telemetry returned by a pluggable <see cref="ISecurityIastProbe"/> execution.
/// </summary>
public sealed class SecurityIastProbeResult
{
    /// <summary>Gets or sets all findings emitted by the sink probe.</summary>
    public IReadOnlyList<MSecurityFinding> Findings { get; init; } = [];

    /// <summary>Gets or sets the number of live sink probes executed.</summary>
    public int ProbesExecuted { get; init; }

    /// <summary>Gets or sets optional oracle verification records (for example <c>NotEvaluated</c> proof reasons) emitted by the sink probe.</summary>
    public IReadOnlyList<SecurityOracleVerificationRecord> OracleVerifications { get; init; } = [];
}

/// <summary>
/// Pluggable IAST sink probe contract enabling OSS, Enterprise, and custom application security teams
/// to inspect specialized runtime sinks (expression engines, file uploads, PDF renderers, deserializers,
/// SignalR hubs, open redirects, and security headers).
/// </summary>
public interface ISecurityIastProbe
{
    /// <summary>Gets the concise diagnostic name of this probe (for example <c>FileUploadPathTraversalProbe</c>).</summary>
    string Name { get; }

    /// <summary>Gets the canonical rule identifier emitted by this probe (for example <c>MSEC109</c>).</summary>
    string RuleId { get; }

    /// <summary>
    /// Executes sink-specific security probes against the active in-process security test host.
    /// </summary>
    /// <param name="context">Active execution context with graph, host services, client, and auth adapter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<SecurityIastProbeResult> ProbeAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default);
}
