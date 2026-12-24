using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting;

/// <summary>
/// Base class for turn-key API security and validation coverage test suites targeting an ASP.NET Core <typeparamref name="TEntryPoint"/>.
/// Manages a <see cref="MuonroiSecurityWebAppFactory{TEntryPoint}"/> instance and executes <see cref="SecurityAuditOrchestrator"/>.
/// </summary>
/// <typeparam name="TEntryPoint">Application entry point class (for example <c>Program</c>).</typeparam>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
public abstract class MuonroiSecuritySuiteBase<TEntryPoint> : IAsyncDisposable, IDisposable
    where TEntryPoint : class
{
    private MuonroiSecurityWebAppFactory<TEntryPoint>? _factory;
    private bool _disposed;

    /// <summary>
    /// Gets the active <see cref="MuonroiSecurityWebAppFactory{TEntryPoint}"/> test host, lazily initialized on first access.
    /// </summary>
    protected MuonroiSecurityWebAppFactory<TEntryPoint> Factory
    {
        get
        {
            if (_factory is null)
            {
                MuonroiSecurityTestOptions options = new();
                ConfigureSecurityOptions(options);
                _factory = new MuonroiSecurityWebAppFactory<TEntryPoint>(options, ConfigureTestServices);
            }

            return _factory;
        }
    }

    /// <summary>
    /// Overrides security test options (such as database provider, baseline path, or SARIF output path)
    /// before the test host starts.
    /// </summary>
    /// <param name="options">Mutable options instance.</param>
    protected virtual void ConfigureSecurityOptions(MuonroiSecurityTestOptions options)
    {
    }

    /// <summary>
    /// Registers or overrides additional services (such as custom <see cref="ISecurityDataSeeder"/> implementations)
    /// inside the in-process test host.
    /// </summary>
    /// <param name="services">Test host service collection.</param>
    protected virtual void ConfigureTestServices(IServiceCollection services)
    {
    }

    /// <summary>
    /// Executes the full OSS + optional Enterprise security audit against <see cref="Factory"/> and returns the report.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The consolidated <see cref="MSecurityAuditReport"/>.</returns>
    public virtual async Task<MSecurityAuditReport> ExecuteSecurityAuditAsync(CancellationToken cancellationToken = default)
    {
        MuonroiSecurityWebAppFactory<TEntryPoint> host = Factory;
        SecurityAuditOrchestrator orchestrator = host.Services.GetService<SecurityAuditOrchestrator>()
            ?? new SecurityAuditOrchestrator();

        return await orchestrator
            .RunAuditAsync(host, host.SecurityOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Asserts that <paramref name="report"/> contains zero unsuppressed security findings, throwing
    /// <see cref="SecurityAuditFailedException"/> with a formatted summary when blocking failures exist.
    /// </summary>
    /// <param name="report">Audit report to verify.</param>
    protected static void AssertZeroBlockingFindings(MSecurityAuditReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        if (!report.HasBlockingFailures)
        {
            return;
        }

        string formatted = string.Join(
            Environment.NewLine,
            report.Findings
                .Where(static f => !f.IsSuppressedByBaseline && !f.IsBehavioralVerified)
                .Select(static f => $"  [{f.RuleId}] ({f.Severity}) {f.EndpointId} -> {f.Message}"));

        throw new SecurityAuditFailedException(
            $"Security audit failed with unsuppressed finding(s):{Environment.NewLine}{formatted}",
            report);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc />
    public virtual async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            if (_factory is not null)
            {
                await _factory.DisposeAsync().ConfigureAwait(false);
                _factory = null;
            }

            _disposed = true;
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases managed resources held by the security suite.
    /// </summary>
    /// <param name="disposing">Whether called from <see cref="Dispose()"/>.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                _factory?.Dispose();
                _factory = null;
            }

            _disposed = true;
        }
    }
}
