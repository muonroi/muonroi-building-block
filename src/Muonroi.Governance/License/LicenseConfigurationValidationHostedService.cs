namespace Muonroi.Governance.License;

internal sealed class LicenseConfigurationValidationHostedService(
    LicenseConfigs configs,
    LicenseState state,
    IHostEnvironment environment,
    IMLog<LicenseConfigurationValidationHostedService>? logger = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        ValidateConfiguration();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Returns the startup warning for a container that keeps the machine-bound fingerprint, or null.
    /// The MachineAndProject fingerprint includes the host name, which Docker sets to the container id and
    /// Kubernetes to the pod name, so it changes whenever the container is recreated: the activation proof
    /// then belongs to "another machine" and the app falls back to the Free tier until it re-activates.
    /// </summary>
    internal static string? GetContainerFingerprintWarning(LicenseConfigs configs, string? dotnetRunningInContainer)
    {
        bool inContainer = string.Equals(dotnetRunningInContainer, "true", StringComparison.OrdinalIgnoreCase);
        if (!inContainer || configs.FingerprintScope != LicenseFingerprintScope.MachineAndProject)
        {
            return null;
        }

        return "[License] Running in a container with FingerprintScope=MachineAndProject: the fingerprint includes the " +
               "container host name, so every recreated container (new id / pod name) invalidates the activation proof and " +
               "takes a new activation seat. Set LicenseConfigs:FingerprintScope=ProjectOnly (with a ProjectSeed) for containers.";
    }

    private void ValidateConfiguration()
    {
        if (configs.Mode == LicenseMode.Offline)
        {
            logger?.Info("[License] Running in Offline mode.");
        }

        string? containerWarning = GetContainerFingerprintWarning(
            configs, Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"));
        if (containerWarning != null)
        {
            logger?.Warn(containerWarning);
        }

        string? proofPath = configs.ActivationProofPath;
        if (!string.IsNullOrWhiteSpace(proofPath))
        {
            string resolvedProofPath = Path.IsPathRooted(proofPath)
                ? proofPath
                : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, proofPath));

            bool proofRequired = configs.Mode == LicenseMode.Online && !configs.FallbackToOnlineActivation;
            if (proofRequired && !File.Exists(resolvedProofPath))
            {
                throw new LicenseException(
                    $"[LICENSE] Activation proof file was not found at '{resolvedProofPath}'. Re-activate the license or enable fallback online activation.");
            }
        }

        if (!environment.IsProduction())
        {
            return;
        }

        LicenseTier tier = state.TrustedTier;
        if (tier != LicenseTier.Enterprise)
        {
            return;
        }

        if (!configs.EnableServerValidation)
        {
            logger?.Warn("[License] Enterprise tier is running without server validation.");
        }

        if (!configs.EnableAntiTampering)
        {
            logger?.Warn("[License] Enterprise tier is running without anti-tampering protection.");
        }
    }
}
