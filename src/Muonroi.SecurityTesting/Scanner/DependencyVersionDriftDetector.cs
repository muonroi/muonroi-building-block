using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Muonroi.SecurityTesting.Scanner;

/// <summary>
/// Scan-time dependency version drift detector (GAP 118-1 / GAP 132-1 / GAP 135-6).
/// Compares like with like:
/// <list type="number">
/// <item>The <c>assemblyVersion</c> recorded in the target application's <c>&lt;App&gt;.deps.json</c>
/// (<c>targets.*.runtime.*.assemblyVersion</c>) against the loaded assembly's <see cref="AssemblyName.Version"/>
/// (with build metadata stripped).</item>
/// <item>When a distinct scan-harness <c>.deps.json</c> exists alongside the target application's
/// <c>.deps.json</c>, compares NuGet package versions in <c>libraries</c> like-for-like (catching prerelease
/// lifts such as <c>1.0.0-alpha.15 -&gt; 1.0.0-alpha.36</c> whose <c>AssemblyVersion</c> stayed <c>1.0.0.0</c>,
/// without false positives from <c>InformationalVersion</c> git suffixes or <c>1.0.1-rc.2</c> vs <c>1.0.0</c>).</item>
/// </list>
/// </summary>
public static class DependencyVersionDriftDetector
{
    /// <summary>
    /// Detects version drifts for <paramref name="applicationName"/> by locating its <c>.deps.json</c>
    /// file and comparing pinned assembly/package versions like-for-like against the running scan host.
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

        Dictionary<string, string> loadedAssemblyVersions = CollectLoadedAssemblyVersions();
        List<MDependencyVersionDriftRecord> drifts =
            [.. DetectDriftFromDepsJson(depsJsonPath, loadedAssemblyVersions, logger)];

        string? harnessDepsJsonPath = TryLocateHarnessDepsJson(depsJsonPath);
        if (!string.IsNullOrWhiteSpace(harnessDepsJsonPath) && File.Exists(harnessDepsJsonPath))
        {
            IReadOnlyList<MDependencyVersionDriftRecord> pkgDrifts = DetectPackageDriftBetweenDepsJson(
                depsJsonPath,
                harnessDepsJsonPath,
                loadedAssemblyVersions,
                logger);

            HashSet<string> alreadyReported = new(
                drifts.Select(static d => d.PackageOrAssembly),
                StringComparer.OrdinalIgnoreCase);
            foreach (MDependencyVersionDriftRecord pkgDrift in pkgDrifts)
            {
                if (alreadyReported.Add(pkgDrift.PackageOrAssembly))
                {
                    drifts.Add(pkgDrift);
                }
            }
        }

        return drifts
            .OrderBy(static d => d.PackageOrAssembly, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Pure, deterministic drift comparison between a target <c>.deps.json</c> file and a map of loaded
    /// assembly versions (<c>AssemblyName -&gt; AssemblyName.Version</c>).
    /// <para>
    /// When <paramref name="depsJsonPath"/> contains a <c>targets</c> section (all real .NET <c>.deps.json</c>
    /// files), compares each runtime assembly's recorded <c>assemblyVersion</c> against
    /// <paramref name="loadedVersionsByName"/> (like-with-like). Falls back to <c>libraries</c> only when
    /// <c>targets</c> is absent (minimal synthetic test manifests).
    /// </para>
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

            HashSet<string> projectLibraryKeys = CollectProjectLibraryKeys(doc.RootElement);

            if (doc.RootElement.TryGetProperty("targets", out JsonElement targets)
                && targets.ValueKind == JsonValueKind.Object)
            {
                Dictionary<string, string> pinnedAssemblyVersions = CollectDepsRuntimeAssemblyVersions(
                    targets,
                    projectLibraryKeys);

                foreach (KeyValuePair<string, string> entry in pinnedAssemblyVersions)
                {
                    string assemblyName = entry.Key;
                    string pinnedAsmVer = entry.Value;
                    if (IsIgnoredFrameworkRuntimePackage(assemblyName))
                    {
                        continue;
                    }

                    if (!loadedVersionsByName.TryGetValue(assemblyName, out string? loadedRaw)
                        || string.IsNullOrWhiteSpace(loadedRaw))
                    {
                        continue;
                    }

                    string pinnedNorm = NormalizeVersionStripMetadata(pinnedAsmVer);
                    string loadedNorm = NormalizeVersionStripMetadata(loadedRaw);
                    if (!AreVersionsEquivalent(pinnedNorm, loadedNorm))
                    {
                        drifts.Add(new MDependencyVersionDriftRecord(
                            PackageOrAssembly: assemblyName,
                            AppPinnedVersion: pinnedNorm,
                            LoadedVersion: loadedNorm,
                            DepsJsonPath: depsJsonPath));
                    }
                }

                return drifts
                    .OrderBy(static d => d.PackageOrAssembly, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            // Fallback for minimal synthetic test fixtures that only populate "libraries" without "targets".
            if (!doc.RootElement.TryGetProperty("libraries", out JsonElement libraries)
                || libraries.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            foreach (JsonProperty lib in libraries.EnumerateObject())
            {
                if (!TrySplitLibraryKey(lib.Name, out string pkgName, out string pinnedRaw))
                {
                    continue;
                }

                if (IsIgnoredFrameworkRuntimePackage(pkgName) || projectLibraryKeys.Contains(lib.Name))
                {
                    continue;
                }

                if (!loadedVersionsByName.TryGetValue(pkgName, out string? loadedRaw)
                    || string.IsNullOrWhiteSpace(loadedRaw))
                {
                    continue;
                }

                string pinnedNorm = NormalizeVersionStripMetadata(pinnedRaw);
                string loadedNorm = NormalizeVersionStripMetadata(loadedRaw);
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
    /// Compares NuGet package versions in <c>libraries</c> like-for-like between the target application's
    /// <c>.deps.json</c> and the scan harness's <c>.deps.json</c> for non-framework packages whose runtime
    /// assembly is loaded in the scan process.
    /// </summary>
    public static IReadOnlyList<MDependencyVersionDriftRecord> DetectPackageDriftBetweenDepsJson(
        string appDepsJsonPath,
        string harnessDepsJsonPath,
        IReadOnlyDictionary<string, string> loadedAssembliesByName,
        ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(appDepsJsonPath)
            || string.IsNullOrWhiteSpace(harnessDepsJsonPath)
            || string.Equals(Path.GetFullPath(appDepsJsonPath), Path.GetFullPath(harnessDepsJsonPath), StringComparison.OrdinalIgnoreCase)
            || !File.Exists(appDepsJsonPath)
            || !File.Exists(harnessDepsJsonPath))
        {
            return [];
        }

        List<MDependencyVersionDriftRecord> drifts = [];
        try
        {
            Dictionary<string, string> appPackages = ReadPackageVersionsFromLibraries(appDepsJsonPath);
            Dictionary<string, string> harnessPackages = ReadPackageVersionsFromLibraries(harnessDepsJsonPath);

            foreach (KeyValuePair<string, string> appPkg in appPackages)
            {
                string pkgName = appPkg.Key;
                if (IsIgnoredFrameworkRuntimePackage(pkgName))
                {
                    continue;
                }

                if (!harnessPackages.TryGetValue(pkgName, out string? harnessVer)
                    || string.IsNullOrWhiteSpace(harnessVer))
                {
                    continue;
                }

                // Only flag packages whose assembly is actually loaded (and not from the shared .NET framework).
                if (loadedAssembliesByName.Count > 0 && !loadedAssembliesByName.ContainsKey(pkgName))
                {
                    continue;
                }

                string appNorm = NormalizeVersionStripMetadata(appPkg.Value);
                string harnessNorm = NormalizeVersionStripMetadata(harnessVer);
                if (!AreVersionsEquivalent(appNorm, harnessNorm))
                {
                    drifts.Add(new MDependencyVersionDriftRecord(
                        PackageOrAssembly: pkgName,
                        AppPinnedVersion: appNorm,
                        LoadedVersion: harnessNorm,
                        DepsJsonPath: appDepsJsonPath));
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(
                ex,
                "[DependencyVersionDriftDetector] Unable to compare app '{AppDeps}' vs harness '{HarnessDeps}': {Message}",
                appDepsJsonPath,
                harnessDepsJsonPath,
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

    private static HashSet<string> CollectProjectLibraryKeys(JsonElement root)
    {
        HashSet<string> projectKeys = new(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("libraries", out JsonElement libraries)
            || libraries.ValueKind != JsonValueKind.Object)
        {
            return projectKeys;
        }

        foreach (JsonProperty lib in libraries.EnumerateObject())
        {
            if (lib.Value.ValueKind == JsonValueKind.Object
                && lib.Value.TryGetProperty("type", out JsonElement typeEl)
                && string.Equals(typeEl.GetString(), "project", StringComparison.OrdinalIgnoreCase))
            {
                projectKeys.Add(lib.Name);
            }
        }

        return projectKeys;
    }

    private static Dictionary<string, string> CollectDepsRuntimeAssemblyVersions(
        JsonElement targets,
        HashSet<string> projectLibraryKeys)
    {
        Dictionary<string, string> pinnedByAssemblyName = new(StringComparer.OrdinalIgnoreCase);

        foreach (JsonProperty targetEntry in targets.EnumerateObject())
        {
            if (targetEntry.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (JsonProperty pkgProp in targetEntry.Value.EnumerateObject())
            {
                if (projectLibraryKeys.Contains(pkgProp.Name)
                    || pkgProp.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (TrySplitLibraryKey(pkgProp.Name, out string pkgName, out _)
                    && IsIgnoredFrameworkRuntimePackage(pkgName))
                {
                    continue;
                }

                if (!pkgProp.Value.TryGetProperty("runtime", out JsonElement runtimeObj)
                    || runtimeObj.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (JsonProperty runtimeDll in runtimeObj.EnumerateObject())
                {
                    string asmName = Path.GetFileNameWithoutExtension(runtimeDll.Name);
                    if (string.IsNullOrWhiteSpace(asmName) || IsIgnoredFrameworkRuntimePackage(asmName))
                    {
                        continue;
                    }

                    if (runtimeDll.Value.ValueKind == JsonValueKind.Object
                        && runtimeDll.Value.TryGetProperty("assemblyVersion", out JsonElement asmVerEl))
                    {
                        string? asmVer = asmVerEl.GetString();
                        if (!string.IsNullOrWhiteSpace(asmVer))
                        {
                            pinnedByAssemblyName[asmName] = NormalizeVersionStripMetadata(asmVer);
                        }
                    }
                }
            }
        }

        return pinnedByAssemblyName;
    }

    private static Dictionary<string, string> ReadPackageVersionsFromLibraries(string depsJsonPath)
    {
        Dictionary<string, string> packages = new(StringComparer.OrdinalIgnoreCase);
        string json = File.ReadAllText(depsJsonPath);
        using JsonDocument doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("libraries", out JsonElement libraries)
            || libraries.ValueKind != JsonValueKind.Object)
        {
            return packages;
        }

        foreach (JsonProperty lib in libraries.EnumerateObject())
        {
            if (lib.Value.ValueKind == JsonValueKind.Object
                && lib.Value.TryGetProperty("type", out JsonElement typeEl)
                && string.Equals(typeEl.GetString(), "project", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (TrySplitLibraryKey(lib.Name, out string pkgName, out string pkgVer))
            {
                packages[pkgName] = pkgVer;
            }
        }

        return packages;
    }

    private static bool TrySplitLibraryKey(string libraryKey, out string packageName, out string packageVersion)
    {
        packageName = string.Empty;
        packageVersion = string.Empty;
        int slash = libraryKey.IndexOf('/');
        if (slash <= 0 || slash + 1 >= libraryKey.Length)
        {
            return false;
        }

        packageName = libraryKey[..slash].Trim();
        packageVersion = libraryKey[(slash + 1)..].Trim();
        return !string.IsNullOrWhiteSpace(packageName) && !string.IsNullOrWhiteSpace(packageVersion);
    }

    private static string? TryLocateHarnessDepsJson(string appDepsJsonPath)
    {
        string fullAppPath = Path.GetFullPath(appDepsJsonPath);
        string? baseDir = AppContext.BaseDirectory;
        if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir))
        {
            return null;
        }

        string? entryName = Assembly.GetEntryAssembly()?.GetName().Name;
        if (!string.IsNullOrWhiteSpace(entryName))
        {
            string entryDeps = Path.Combine(baseDir, $"{entryName}.deps.json");
            if (File.Exists(entryDeps)
                && !string.Equals(Path.GetFullPath(entryDeps), fullAppPath, StringComparison.OrdinalIgnoreCase))
            {
                return entryDeps;
            }
        }

        return null;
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

            // GAP 135-6: Compare like with like — use AssemblyName.Version to match deps.json assemblyVersion.
            Version? asmVer = asm.GetName().Version;
            if (asmVer is not null)
            {
                map[name] = NormalizeVersionStripMetadata(asmVer.ToString());
            }
        }

        return map;
    }

    private static string NormalizeVersionStripMetadata(string raw)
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
