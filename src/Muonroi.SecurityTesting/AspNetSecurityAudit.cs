using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting;

/// <summary>
/// Zero-boilerplate entry point for running runtime API security and validation boundary audits
/// against any ASP.NET Core application (<c>Program</c> or <c>Startup</c>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
public static class AspNetSecurityAudit
{
    /// <summary>
    /// Boots <typeparamref name="TEntryPoint"/> in-process with <see cref="MuonroiSecurityWebAppFactory{TEntryPoint}"/>,
    /// executes the full security and validation boundary audit, and returns the consolidated <see cref="MSecurityAuditReport"/>.
    /// </summary>
    /// <typeparam name="TEntryPoint">ASP.NET Core entry point or startup type (for example <c>Program</c>).</typeparam>
    /// <param name="configure">Optional callback to configure <see cref="MuonroiSecurityTestOptions"/>.</param>
    /// <param name="configureTestServices">Optional callback to register or override services in the in-process test host.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The consolidated <see cref="MSecurityAuditReport"/>.</returns>
    public static async Task<MSecurityAuditReport> RunAsync<TEntryPoint>(
        Action<MuonroiSecurityTestOptions>? configure = null,
        Action<IServiceCollection>? configureTestServices = null,
        CancellationToken cancellationToken = default)
        where TEntryPoint : class
    {
        MuonroiSecurityTestOptions options = new();
        configure?.Invoke(options);

        await using MuonroiSecurityWebAppFactory<TEntryPoint> factory = new(options, configureTestServices);
        SecurityAuditOrchestrator orchestrator = factory.Services.GetService<SecurityAuditOrchestrator>()
            ?? new SecurityAuditOrchestrator();

        return await orchestrator
            .RunAuditAsync(factory, options, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Boots <typeparamref name="TEntryPoint"/> in-process with deep runtime simulation enabled
    /// (<see cref="MuonroiSecurityTestOptions.EnableDeepRuntimeSimulation"/> defaulted to <see langword="true"/> and
    /// <see cref="MuonroiSecurityTestOptions.Profile"/> defaulted to <see cref="SecurityAuditProfile.StandardAspNetCore"/>),
    /// executes the full security and deep simulation audit, and returns the consolidated <see cref="MSecurityAuditReport"/>.
    /// </summary>
    /// <typeparam name="TEntryPoint">ASP.NET Core entry point or startup type (for example <c>Program</c>).</typeparam>
    /// <param name="configure">Optional callback to customize <see cref="MuonroiSecurityTestOptions"/> after deep-simulation defaults are applied.</param>
    /// <param name="configureTestServices">Optional callback to register or override services in the in-process test host.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The consolidated <see cref="MSecurityAuditReport"/>.</returns>
    public static Task<MSecurityAuditReport> RunDeepSimulationAsync<TEntryPoint>(
        Action<MuonroiSecurityTestOptions>? configure = null,
        Action<IServiceCollection>? configureTestServices = null,
        CancellationToken cancellationToken = default)
        where TEntryPoint : class
    {
        return RunAsync<TEntryPoint>(
            options =>
            {
                options.EnableDeepRuntimeSimulation = true;
                options.AutoVirtualizeExternalDependencies = true;
                options.AutoVirtualizeGrpcDownstreams = true;
                options.Profile = SecurityAuditProfile.StandardAspNetCore;
                configure?.Invoke(options);
            },
            configureTestServices,
            cancellationToken);
    }

    /// <summary>
    /// Executes <see cref="RunAsync{TEntryPoint}"/> and throws <see cref="SecurityAuditFailedException"/>
    /// if the resulting report contains any unsuppressed blocking findings.
    /// </summary>
    /// <typeparam name="TEntryPoint">ASP.NET Core entry point or startup type (for example <c>Program</c>).</typeparam>
    /// <param name="configure">Optional callback to configure <see cref="MuonroiSecurityTestOptions"/>.</param>
    /// <param name="configureTestServices">Optional callback to register or override services in the in-process test host.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The passing <see cref="MSecurityAuditReport"/>.</returns>
    public static async Task<MSecurityAuditReport> RunAndAssertAsync<TEntryPoint>(
        Action<MuonroiSecurityTestOptions>? configure = null,
        Action<IServiceCollection>? configureTestServices = null,
        CancellationToken cancellationToken = default)
        where TEntryPoint : class
    {
        MSecurityAuditReport report = await RunAsync<TEntryPoint>(
                configure,
                configureTestServices,
                cancellationToken)
            .ConfigureAwait(false);

        if (report.HasBlockingFailures)
        {
            string formatted = string.Join(
                Environment.NewLine,
                report.Findings
                    .Where(static f => !f.IsSuppressedByBaseline && !f.IsBehavioralVerified)
                    .Select(static f => $"  [{f.RuleId}] ({f.Severity}) {f.EndpointId} -> {f.Message}"));

            throw new SecurityAuditFailedException(
                $"Security audit failed with unsuppressed finding(s):{Environment.NewLine}{formatted}",
                report);
        }

        return report;
    }
}
