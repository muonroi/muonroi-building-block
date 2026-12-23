namespace Muonroi.Governance.License;

/// <summary>
/// Represents the Fingerprint Provider.
/// </summary>
public sealed class FingerprintProvider(
    LicenseConfigs configs,
    IHostEnvironment? environment) : ILicenseFingerprintProvider
{
    /// <summary>
    /// Executes the Get Fingerprint operation.
    /// </summary>
    public string GetFingerprint()
    {
        string appName = environment?.ApplicationName ?? "MUONROI_APP";
        string projectSeed = configs.ProjectSeed ?? "DEFAULT_SEED";

        // Activation proofs are bound to this value. ProjectOnly drops hardware so a proof activated in CI
        // verifies on any machine running the same project; MachineAndProject (default) binds the host too.
        string[] parts = configs.FingerprintScope == LicenseFingerprintScope.ProjectOnly
            ?
            [
                appName,
                projectSeed
            ]
            :
            [
                GetHardwareId(),
                Environment.OSVersion.Platform.ToString(),
                appName,
                projectSeed
            ];

        string raw = string.Join("|", parts) + "|" + (configs.FingerprintSalt ?? string.Empty);
        using SHA256 sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash);
    }

    private static string GetHardwareId()
    {
        string machine = Environment.MachineName;
        string os = RuntimeInformation.OSDescription;
        string arch = RuntimeInformation.OSArchitecture.ToString();
        string proc = Environment.ProcessorCount.ToString();
        return $"{machine}|{os}|{arch}|{proc}";
    }
}
