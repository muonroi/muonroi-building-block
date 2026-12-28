using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Muonroi.SecurityTesting.Scanner;

/// <summary>
/// Scan-time dependency version drift detector (GAP 118-1).
/// Compares the target application's pinned package/assembly versions in <c>&lt;App&gt;.deps.json</c>
/// against the versions actually loaded in <see cref="AppDomain.CurrentDomain"/> so any NuGet version
/// lift introduced by the scanner harness is surfaced transparently as a coverage diagnostic.
/// </summary>
public static class DependencyVersionDriftDetector
{
    /// <summary>
    /// Detects version drifts for <paramref name="applicationName"/> by locating its <c>.deps.json</c>
    /// file and comparing pinned library versions against assemblies currently loaded in the AppDomain.
    /// </summary>
    public static IReadOnlyList<MDependencyVersionDriftRecord> DetectForApplication(
        string? applicationName,
        IReadOnlyList<MApiSecurityEndpointNode>? endpoints = null,
        ILogger? logger = null)
    {
        string? depsJsonPath = TryLocateTargetDepsJson(applicationName, endpoints, logger);
        if (string.IsNullOrWhiteSpace(depsJsonPath) || !File.Exists(depsJsonPath))
        {
            return [];
        }

        Dictionary<string, string> loadedVersions = CollectLoadedAssemblyVersions();
        return DetectDriftFromDepsJson(depsJsonPath, loadedVersions, logger);
    }

    /// <summary>
    /// Pure, deterministic drift comparison between a <c>.deps.json</c> file and a map of loaded
    /// assembly/package versions (<c>Name -&gt; SemanticVersion</c>).
    /// </summary>
    public static IReadOnlyList<MDependencyVersionDriftRecord> DetectDriftFromDepsJson(
        string depsJsonPath,
        IReadOnlyDictionary<string, string> loadedVersionsByName,
        ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(depsJsonPath) || !File.Exists(depsJsonPath) || loadedVersionsByName.Count == 0)
        {
            return [];
        }

        List<MDependencyVersionDriftRecord> drifts = [];
        try
        {
            string json = File.ReadAllText(depsJsonPath);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("libraries", out JsonElement libraries)
                || libraries.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            foreach (JsonProperty lib in libraries.EnumerateObject())
            {
                int slash = lib.Name.IndexOf('/');
                if (slash <= 0 || slash + 1 >= lib.Name.Length)
                {
                    continue;
                }

                string pkgName = lib.Name[..slash].Trim();
                string pinnedRaw = lib.Name[(slash + 1)..].Trim();
                if (string.IsNullOrWhiteSpace(pkgName) || string.IsNullOrWhiteSpace(pinnedRaw))
                {
                    continue;
                }

                if (IsIgnoredFrameworkRuntimePackage(pkgName))
                {
                    continue;
                }

                // Skip project entries (only compare external packages / library dependencies).
                if (lib.Value.ValueKind == JsonValueKind.Object
                    && lib.Value.TryGetProperty("type", out JsonElement typeEl)
                    && string.Equals(typeEl.GetString(), "project", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!loadedVersionsByName.TryGetValue(pkgName, out string? loadedRaw)
                    || string.IsNullOrWhiteSpace(loadedRaw))
                {
                    continue;
                }

                string pinnedNorm = NormalizeSemanticVersion(pinnedRaw);
                string loadedNorm = NormalizeSemanticVersion(loadedRaw);
                if (!AreVersionsEquivalent(pinnedNorm, loadedNorm))
                {
                    drifts.Add(new MDependencyVersionDriftRecord(
                        PackageOrAssembly: pkgName,
                        AppPinnedVersion: pinnedNorm,
                        LoadedVersion: loadedNorm,
                        DepsJsonPath: depsJsonPath));
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(
                ex,
                "[DependencyVersionDriftDetector] Unable to parse '{DepsJsonPath}': {Message}",
                depsJsonPath,
                ex.Message);
        }

        return drifts
            .OrderBy(static d => d.PackageOrAssembly, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Converts detected non-framework dependency version drifts into scan-quality fidelity violation records
    /// (<c>Coverage.FidelityViolations</c>, GAP 132-1).
    /// </summary>
    public static IReadOnlyList<MFidelityViolationRecord> ToFidelityViolations(
        IReadOnlyList<MDependencyVersionDriftRecord>? drifts)
    {
        if (drifts is null || drifts.Count == 0)
        {
            return [];
        }

        return drifts
            .Select(static d => new MFidelityViolationRecord(
                Category: "DependencyVersionDrift",
                Severity: "ScanQualityFailure",
                PackageOrAssembly: d.PackageOrAssembly,
                AppPinnedVersion: d.AppPinnedVersion,
                LoadedVersion: d.LoadedVersion,
                Message: $"Pinned non-framework dependency '{d.PackageOrAssembly}' drifted from app version '{d.AppPinnedVersion}' to loaded version '{d.LoadedVersion}'.",
                DepsJsonPath: d.DepsJsonPath))
            .ToList();
    }

    private static string? TryLocateTargetDepsJson(
        string? applicationName,
        IReadOnlyList<MApiSecurityEndpointNode>? endpoints,
        ILogger? logger)
    {
        HashSet<string> candidateAppNames = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> candidateDirs = new(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(applicationName))
        {
            candidateAppNames.Add(applicationName.Trim());
        }

        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
        {
            candidateDirs.Add(AppContext.BaseDirectory);
        }

        // Also inspect assemblies of scanned controllers to locate the target app's own .deps.json
        // (distinct from the test harness .deps.json when running inside WebApplicationFactory!).
        if (endpoints is { Count: > 0 })
        {
            foreach (MApiSecurityEndpointNode ep in endpoints.Take(20))
            {
                string? ctrlName = ep.Transport.ControllerTypeName;
                if (string.IsNullOrWhiteSpace(ctrlName))
                {
                    continue;
                }

                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.IsDynamic)
                    {
                        continue;
                    }

                    if (asm.GetType(ctrlName, throwOnError: false) is null)
                    {
                        continue;
                    }

                    string? asmName = asm.GetName().Name;
                    if (!string.IsNullOrWhiteSpace(asmName))
                    {
                        candidateAppNames.Add(asmName);
                    }

                    try
                    {
                        string? locDir = Path.GetDirectoryName(asm.Location);
                        if (!string.IsNullOrWhiteSpace(locDir))
                        {
                            candidateDirs.Add(locDir);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger?.LogDebug(
                            ex,
                            "[DependencyVersionDriftDetector] Unable to read location of assembly '{Assembly}': {Message}",
                            asmName,
                            ex.Message);
                    }

                    break;
                }
            }
        }

        foreach (string dir in candidateDirs)
        {
            foreach (string appName in candidateAppNames)
            {
                string path = Path.Combine(dir, $"{appName}.deps.json");
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }

        return null;
    }

    private static Dictionary<string, string> CollectLoadedAssemblyVersions()
    {
        Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic)
            {
                continue;
            }

            string? name = asm.GetName().Name;
            if (string.IsNullOrWhiteSpace(name) || IsIgnoredFrameworkRuntimePackage(name))
            {
                continue;
            }

            if (IsLoadedFromSharedDotNetFramework(asm))
            {
                continue;
            }

            string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            string? ver = !string.IsNullOrWhiteSpace(infoVer)
                ? NormalizeSemanticVersion(infoVer)
                : asm.GetName().Version?.ToString();

            if (!string.IsNullOrWhiteSpace(ver))
            {
                map[name] = ver;
            }
        }

        return map;
    }

    private static string NormalizeSemanticVersion(string raw)
    {
        string trimmed = raw.Trim();
        int plusIdx = trimmed.IndexOf('+');
        if (plusIdx > 0)
        {
            trimmed = trimmed[..plusIdx];
        }

        return trimmed;
    }

    private static bool AreVersionsEquivalent(string pinned, string loaded)
    {
        if (string.Equals(pinned, loaded, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Treat "1.2.3" and "1.2.3.0" as equivalent when neither has a prerelease suffix.
        if (!pinned.Contains('-') && !loaded.Contains('-')
            && Version.TryParse(pinned, out Version? v1)
            && Version.TryParse(loaded, out Version? v2))
        {
            return v1.Major == v2.Major
                && v1.Minor == v2.Minor
                && Math.Max(0, v1.Build) == Math.Max(0, v2.Build)
                && Math.Max(0, v1.Revision) == Math.Max(0, v2.Revision);
        }

        return false;
    }

    private static bool IsLoadedFromSharedDotNetFramework(Assembly asm)
    {
        try
        {
            string loc = asm.Location;
            if (string.IsNullOrWhiteSpace(loc))
            {
                return false;
            }

            string normalized = loc.Replace('\\', '/');
            return normalized.Contains("/shared/Microsoft.NETCore.App/", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/shared/Microsoft.AspNetCore.App/", StringComparison.OrdinalIgnoreCase);
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsIgnoredFrameworkRuntimePackage(string name) =>
        name.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Microsoft.NETCore.", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Microsoft.AspNetCore.", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("runtime.", StringComparison.OrdinalIgnoreCase)
        || name.Equals("NETStandard.Library", StringComparison.OrdinalIgnoreCase);
}
