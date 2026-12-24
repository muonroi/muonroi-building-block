namespace Muonroi.Governance.License;

/// <summary>
/// Verifies that loaded Muonroi assemblies still match the activation proof manifest.
/// </summary>
public sealed class CodeIntegrityVerifier(
    IAssemblyHashCollector assemblyHashCollector,
    IMLog<CodeIntegrityVerifier>? logger = null)
{
    private readonly IAssemblyHashCollector _assemblyHashCollector = MGuard.NotNull(assemblyHashCollector);

    /// <summary>
    /// Executes the Verify Integrity operation.
    /// </summary>
    public bool VerifyIntegrity(LicenseState state, bool throwOnFailure = false)
    {
        MGuard.NotNull(state);

        ActivationProof? proof = state.ActivationProof;
        if (proof == null || proof.AllowedAssemblyHashes.Length == 0)
        {
            if (state.Tier == LicenseTier.Free)
            {
                logger?.Info("[License] Free tier without assembly manifest. Integrity verification skipped.");
                return true;
            }

            // Fail closed: a paid tier without a server-approved manifest cannot prove that the loaded
            // Muonroi assemblies are unmodified. Previously this path skipped verification, which made the
            // check bypassable by simply activating with an empty manifest (SkipAssemblyWhitelist).
            string reason = proof == null
                ? "no activation proof is loaded"
                : "the activation proof has no approved assembly manifest";
            return Fail(
                $"[SEC_INTEGRITY] Tier '{state.Tier}' requires an activation proof with an approved assembly manifest, but {reason}. " +
                "Re-activate without SkipAssemblyWhitelist so the license server can approve the manifest.",
                throwOnFailure);
        }

        IReadOnlyList<AssemblyManifestEntry> runtimeManifest = _assemblyHashCollector.Collect();
        Dictionary<string, AssemblyManifestEntry> approved = proof.AllowedAssemblyHashes.ToDictionary(
            x => $"{x.AssemblyName}|{x.Version}",
            x => x,
            StringComparer.OrdinalIgnoreCase);

        List<string> mismatches = [];
        foreach (AssemblyManifestEntry runtimeEntry in runtimeManifest)
        {
            string key = $"{runtimeEntry.AssemblyName}|{runtimeEntry.Version}";
            if (!approved.TryGetValue(key, out AssemblyManifestEntry? expected))
            {
                mismatches.Add($"{runtimeEntry.AssemblyName}@{runtimeEntry.Version}: not approved");
                continue;
            }

            if (!string.Equals(expected.Sha256Hash, runtimeEntry.Sha256Hash, StringComparison.Ordinal) ||
                !string.Equals(expected.PublicKeyToken ?? string.Empty, runtimeEntry.PublicKeyToken ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase))
            {
                mismatches.Add($"{runtimeEntry.AssemblyName}@{runtimeEntry.Version}: hash mismatch");
            }
        }

        if (mismatches.Count == 0)
        {
            return true;
        }

        return Fail("[SEC_INTEGRITY] Assembly integrity validation failed: " + string.Join(", ", mismatches), throwOnFailure);
    }

    private bool Fail(string message, bool throwOnFailure)
    {
        logger?.Warn(message);
        MGuard.State(!throwOnFailure, message, MErrorCodes.Governance.CodeIntegrityFailed);
        return false;
    }
}
