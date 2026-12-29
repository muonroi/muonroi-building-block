using Muonroi.Core.Abstractions.SecurityTesting;

namespace Muonroi.SecurityTesting.Enterprise.Iast;

/// <summary>
/// Enterprise <see cref="ISecondOrderTaintSinkMonitor"/> bridging <see cref="DbCommandTaintInterceptor"/>
/// into <c>CombinatorialFlowMatrixRunner</c> so stored SQL canaries (<c>__MUONROI_TAINT_SECOND_ORDER_SQL__</c>)
/// concatenated into downstream raw SQL queries trigger <c>MSEC308</c> (Second-Order SQL Injection, <c>CWE-89</c>).
/// </summary>
public sealed class EnterpriseSqlSecondOrderSinkMonitor(DbCommandTaintInterceptor interceptor) : ISecondOrderTaintSinkMonitor
{
    private readonly DbCommandTaintInterceptor _interceptor = SecurityGuard.NotNull(interceptor);

    /// <inheritdoc />
    public string SinkKind => "Sql";

    /// <inheritdoc />
    public void RegisterCanary(string canaryToken)
    {
        // DbCommandTaintInterceptor automatically inspects every command for TaintPrefix ("__MUONROI_TAINT_").
    }

    /// <inheritdoc />
    public int CaptureSnapshotCount() => _interceptor.Observations.Count;

    /// <inheritdoc />
    public string? FindTriggeredEvidenceSince(int snapshotCount, string canaryToken)
    {
        if (string.IsNullOrWhiteSpace(canaryToken))
        {
            return null;
        }

        SqlCommandObservation[] observations = _interceptor.Observations.ToArray();
        int start = Math.Clamp(snapshotCount, 0, observations.Length);
        for (int i = start; i < observations.Length; i++)
        {
            SqlCommandObservation obs = observations[i];
            if (obs.ContainsRawTaint
                && obs.CommandText.Contains(canaryToken, StringComparison.OrdinalIgnoreCase))
            {
                string excerpt = obs.CommandText.Length > 200
                    ? obs.CommandText[..200] + "..."
                    : obs.CommandText;
                return $"SecondOrderSqlTaintDetected(Canary='{canaryToken}', CommandText='{excerpt}')";
            }
        }

        return null;
    }
}

/// <summary>
/// Enterprise <see cref="ISecondOrderTaintSinkMonitor"/> bridging <see cref="SensitiveLeakLogSpy"/>
/// into <c>CombinatorialFlowMatrixRunner</c> so stored sensitive/log canaries leaked unredacted by a downstream
/// consumer endpoint into logs, traces, messages, or jobs trigger <c>MSEC308</c> (<c>CWE-532</c>).
/// </summary>
public sealed class EnterpriseLogSecondOrderSinkMonitor(SensitiveLeakLogSpy logSpy) : ISecondOrderTaintSinkMonitor
{
    private readonly SensitiveLeakLogSpy _logSpy = SecurityGuard.NotNull(logSpy);

    /// <inheritdoc />
    public string SinkKind => "Log";

    /// <inheritdoc />
    public void RegisterCanary(string canaryToken)
    {
        if (!string.IsNullOrWhiteSpace(canaryToken))
        {
            _logSpy.TrackSensitiveCanary("SecondOrderLogCanary", canaryToken);
        }
    }

    /// <inheritdoc />
    public int CaptureSnapshotCount() => _logSpy.Leaks.Count;

    /// <inheritdoc />
    public string? FindTriggeredEvidenceSince(int snapshotCount, string canaryToken)
    {
        SensitiveDataLeakHit[] leaks = _logSpy.Leaks.ToArray();
        int start = Math.Clamp(snapshotCount, 0, leaks.Length);
        for (int i = start; i < leaks.Length; i++)
        {
            SensitiveDataLeakHit hit = leaks[i];
            if (string.Equals(hit.PropertyName, "SecondOrderLogCanary", StringComparison.OrdinalIgnoreCase)
                || hit.SinkKind.Contains("Log", StringComparison.OrdinalIgnoreCase)
                || hit.SinkKind.Contains("Trace", StringComparison.OrdinalIgnoreCase))
            {
                return $"SecondOrderLogLeakDetected(Sink='{hit.SinkKind}', Target='{hit.SinkTarget}', Canary='{canaryToken}')";
            }
        }

        return null;
    }
}
