using System.Reflection.Emit;
using Microsoft.AspNetCore.Mvc.Filters;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Internal;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Scanner;

/// <summary>
/// Extracts the five-layer <see cref="MApiSecurityGraph"/> (Transport, Endpoint Auth, Mediator,
/// Validation &amp; Storage, and RuleFlow &amp; Sinks) plus host runtime security posture from an application
/// <see cref="IServiceProvider"/>.
/// </summary>
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0001",
    Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0003",
    Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class ApiAnatomyScanner : IApiAnatomyScanner
{
    private static readonly Regex FeelComparisonRegex = new(
        @"input\.(\w+(?:\.\w+)*)\s*(>=|<=|>|<|=)\s*(\d+(?:\.\d+)?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FeelBetweenRegex = new(
        @"input\.(\w+(?:\.\w+)*)\s+between\s+(\d+(?:\.\d+)?)\s+and\s+(\d+(?:\.\d+)?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ConnectionStringPasswordRegex = new(
        @"(?:^|;)\s*(?:Password|Pwd)\s*=\s*([^;]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CommentedJsonKeyValueRegex = new(
        @"""([^""\\]{1,128})""\s*:\s*""((?:[^""\\]|\\.)*)""",
        RegexOptions.Compiled);

    private static readonly string[] IgnoredConfigFileNameTokens =
    [
        "development",
        "local",
        "test",
        "sample",
        "example",
        "template"
    ];

    private static readonly string[] IgnoredKeyFileNameTokens =
    [
        "public",
        "pub",
        "cert",
        "test",
        "sample",
        "example"
    ];

    private static readonly string[] PasswordKeyNamePatterns =
    [
        "Password",
        "Passphrase"
    ];

    private static readonly string[] SecretKeyNamePatterns =
    [
        "SecretKey",
        "SymmetricSecretKey",
        "PrivateKey",
        "ApiKey",
        "API_KEY",
        "AdminKey",
        "ADMIN_API_KEY",
        "ClientSecret",
        "SigningKey",
        "MasterKey",
        "JwtSecret",
        "AccessKey",
        "WebhookSecret"
    ];

    private static readonly string[] SigningKeyNamePatterns =
    [
        "SymmetricSecretKey",
        "JwtSecret",
        "SigningKey",
        "TokenSecret",
        "JwtKey"
    ];

    private static readonly string[] BenignSecretKeyNamePatterns =
    [
        "PasswordHashAlgorithm",
        "PasswordMinLength",
        "PasswordPolicy",
        "PasswordFormat",
        "PasswordExpiry",
        "PasswordExpiration",
        "PasswordRequiredLength",
        "ApiKeyHeader",
        "ApiKeyName",
        "SecretKeyName",
        "UseSecret",
        "EnablePassword",
        "RequirePassword",
        "PasswordReset",
        "PasswordHistory"
    ];

    private static readonly string[] ExplicitPlaceholderTokens =
    [
        "change_me",
        "changeme",
        "your_",
        "your-",
        "replace_",
        "replace-",
        "replace_me",
        "placeholder",
        "secret-here",
        "not-set",
        "todo",
        "***",
        "<your"
    ];

    private static readonly string[] SoftPlaceholderTokens =
    [
        "example",
        "sample",
        "dummy",
        "fake",
        "none",
        "null",
        "test",
        "eval-",
        "dev-",
        "local",
        "localhost",
        "xxx",
        "1234",
        "0000"
    ];

    private static readonly string[] AuthResponseTypeSuffixes =
    [
        "LoginResponseModel",
        "LoginResponse",
        "TokenResponseModel",
        "TokenResponse",
        "AuthResponseModel",
        "AuthResponse",
        "JwtResponse"
    ];

    private static readonly (OpCode[] SingleByte, OpCode[] MultiByte) IlOpCodeTables = BuildIlOpCodeTables();

    private static volatile Type? _fluentValidatorOpenGenericType;

    private static readonly HashSet<string> PaginationParamNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pageIndex",
        "pageSize",
        "page",
        "pageNumber",
        "limit",
        "offset",
        "skip",
        "take"
    };

    private static readonly string[] DtoAffixesToStrip =
    [
        "Create",
        "Update",
        "Upsert",
        "Patch",
        "Delete",
        "Register",
        "Get",
        "List",
        "Query",
        "Command",
        "Request",
        "Response",
        "ViewModel",
        "Input",
        "Model",
        "Dto",
        "Vm"
    ];

    private readonly ILogger<ApiAnatomyScanner>? _injectedLogger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ApiAnatomyScanner"/> class.
    /// </summary>
    /// <param name="logger">Optional structured logger.</param>
    public ApiAnatomyScanner(ILogger<ApiAnatomyScanner>? logger = null)
    {
        _injectedLogger = logger;
    }

    /// <inheritdoc />
    public MApiSecurityGraph Scan(IServiceProvider serviceProvider)
        => Scan(serviceProvider, options: null);

    /// <summary>
    /// Scans endpoint metadata, Mediator handlers, FluentValidation descriptors, EF Core models, and RuleFlows
    /// using the supplied <paramref name="options"/> (falling back to <see cref="MuonroiSecurityTestOptions"/> in DI when <see langword="null"/>).
    /// </summary>
    /// <param name="serviceProvider">The root or scoped service provider of the target application host.</param>
    /// <param name="options">Optional security test options supplying recognized custom auth attributes, filters, and global middleware flags.</param>
    /// <returns>The populated <see cref="MApiSecurityGraph"/>.</returns>
    public MApiSecurityGraph Scan(IServiceProvider serviceProvider, MuonroiSecurityTestOptions? options)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        ILogger<ApiAnatomyScanner> logger = _injectedLogger
            ?? serviceProvider.GetService<ILogger<ApiAnatomyScanner>>()
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ApiAnatomyScanner>.Instance;

        using IServiceScope scope = serviceProvider.CreateScope();
        IServiceProvider scopedProvider = scope.ServiceProvider;
        MuonroiSecurityTestOptions? effectiveOptions = options ?? scopedProvider.GetService<MuonroiSecurityTestOptions>();

        IHostEnvironment? hostEnv = scopedProvider.GetService<IHostEnvironment>();
        string appName = !string.IsNullOrWhiteSpace(hostEnv?.ApplicationName)
            ? hostEnv.ApplicationName
            : Assembly.GetEntryAssembly()?.GetName().Name ?? "MuonroiApplication";

        List<RouteEndpoint> routeEndpoints = CollectRouteEndpoints(scopedProvider);
        MApiRuntimePostureMetadata posture = ExtractPosture(scopedProvider, hostEnv, routeEndpoints, effectiveOptions, logger);
        HostPublicRouteEvidenceCatalog publicFlowCatalog = BuildPublicRouteEvidenceCatalog(scopedProvider, logger);

        List<EfEntityModelEntry> efEntities = CollectEfCoreEntityModels(scopedProvider, routeEndpoints, logger);
        IReadOnlyList<RuleWorkflowDescriptor> workflows = CollectRuleWorkflows(scopedProvider, logger);

        List<MApiSecurityEndpointNode> endpointNodes = [];

        foreach (RouteEndpoint routeEndpoint in routeEndpoints)
        {
            string rawRoute = routeEndpoint.RoutePattern.RawText ?? "/";
            string normalizedRoute = NormalizeRouteTemplate(rawRoute);

            if (IsInfrastructureSwaggerRoute(normalizedRoute)
                || IsGrpcServerRoute(routeEndpoint, normalizedRoute)
                || IsSignalRTransportRoute(routeEndpoint))
            {
                continue;
            }

            HttpMethodMetadata? methodMetadata = routeEndpoint.Metadata.GetMetadata<HttpMethodMetadata>();
            IReadOnlyList<string> httpMethods = methodMetadata is { HttpMethods.Count: > 0 }
                ? methodMetadata.HttpMethods
                : ["GET"];

            foreach (string rawVerb in httpMethods)
            {
                string verb = rawVerb.ToUpperInvariant();
                MApiSecurityEndpointNode node = BuildEndpointNode(
                    scopedProvider,
                    routeEndpoint,
                    verb,
                    normalizedRoute,
                    efEntities,
                    workflows,
                    publicFlowCatalog,
                    effectiveOptions,
                    logger);
                endpointNodes.Add(node);
            }
        }

        PropagatePairedAuthFormEvidence(endpointNodes);

        List<MApiSecurityEndpointNode> orderedEndpoints = endpointNodes
            .OrderBy(static e => e.Transport.RouteTemplate, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static e => e.Transport.HttpMethod, StringComparer.OrdinalIgnoreCase)
            .ToList();

        logger.LogInformation(
            "[ApiAnatomyScanner] Extracted security graph for {ApplicationName} with {EndpointCount} endpoints.",
            appName,
            orderedEndpoints.Count);

        return new MApiSecurityGraph
        {
            ApplicationName = appName,
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            Posture = posture,
            Endpoints = orderedEndpoints
        };
    }

    private static List<RouteEndpoint> CollectRouteEndpoints(IServiceProvider scopedProvider)
    {
        IEnumerable<EndpointDataSource> dataSources = scopedProvider.GetServices<EndpointDataSource>();
        List<RouteEndpoint> result = [];
        foreach (EndpointDataSource ds in dataSources)
        {
            foreach (Endpoint ep in ds.Endpoints)
            {
                if (ep is RouteEndpoint routeEp)
                {
                    result.Add(routeEp);
                }
            }
        }

        return result;
    }

    private static MApiRuntimePostureMetadata ExtractPosture(
        IServiceProvider scopedProvider,
        IHostEnvironment? hostEnv,
        List<RouteEndpoint> routeEndpoints,
        MuonroiSecurityTestOptions? options,
        ILogger<ApiAnatomyScanner> logger)
    {
        string environmentName = !string.IsNullOrWhiteSpace(hostEnv?.EnvironmentName)
            ? hostEnv.EnvironmentName
            : Environments.Production;
        bool isDevelopment = string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase);

        IConfiguration? configuration = scopedProvider.GetService<IConfiguration>();

        bool swaggerExposedPublicly = false;
        bool deepTraceAllowedInNonDev = false;

        if (!isDevelopment)
        {
            swaggerExposedPublicly = DetectPublicSwagger(routeEndpoints, configuration);
            deepTraceAllowedInNonDev = DetectDeepTraceInNonDevelopment(scopedProvider, configuration, logger);
        }

        bool requireTenantClaim = DetectRequireTenantClaim(scopedProvider, configuration, logger);
        bool hasMuonroiDiagnostics = DetectHasMuonroiDiagnostics(scopedProvider, logger);
        (IReadOnlyList<string> exposedConfigSecrets, IReadOnlyList<string> defaultSigningKeys) =
            DetectExposedConfigSecrets(hostEnv?.ContentRootPath, options?.TargetSourceRootPath, logger);

        return new MApiRuntimePostureMetadata
        {
            EnvironmentName = environmentName,
            SwaggerExposedPublicly = swaggerExposedPublicly,
            DeepTraceHeaderAllowedInNonDevelopment = deepTraceAllowedInNonDev,
            RequireTenantClaimForAuthenticatedUser = requireTenantClaim,
            HasMuonroiDiagnostics = hasMuonroiDiagnostics,
            ExposedConfigSecretLocations = exposedConfigSecrets,
            DefaultSigningKeyConfigLocations = defaultSigningKeys
        };
    }

    private static (IReadOnlyList<string> HardcodedSecrets, IReadOnlyList<string> DefaultSigningKeys) DetectExposedConfigSecrets(
        string? contentRootPath,
        string? explicitSourceRootPath,
        ILogger<ApiAnatomyScanner> logger)
    {
        if (string.IsNullOrWhiteSpace(contentRootPath) || !Directory.Exists(contentRootPath))
        {
            return ([], []);
        }

        string fullContentRoot;
        try
        {
            fullContentRoot = Path.GetFullPath(contentRootPath);
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Invalid content root path '{ContentRoot}': {Message}",
                contentRootPath,
                ex.Message);
            return ([], []);
        }

        // Precision Class 4: Files outside the target source tree (build outputs, temp/harness staging dirs,
        // or git-untracked runtime setup configs) are not checked-in config and must not emit MSEC004 Critical.
        if (ContainsBuildOutputSegment(fullContentRoot))
        {
            logger.LogDebug(
                "[ApiAnatomyScanner] Skipping MSEC004 config scan for build output directory '{ContentRoot}'.",
                fullContentRoot);
            return ([], []);
        }

        string? fullExplicitSourceRoot = null;
        if (!string.IsNullOrWhiteSpace(explicitSourceRootPath))
        {
            try
            {
                fullExplicitSourceRoot = Path.GetFullPath(explicitSourceRootPath);
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[ApiAnatomyScanner] Invalid TargetSourceRootPath '{SourceRoot}': {Message}",
                    explicitSourceRootPath,
                    ex.Message);
                return ([], []);
            }

            if (!IsPathUnderDirectory(fullContentRoot, fullExplicitSourceRoot))
            {
                logger.LogDebug(
                    "[ApiAnatomyScanner] Skipping MSEC004 config scan for out-of-tree content root '{ContentRoot}' (TargetSourceRootPath='{SourceRoot}').",
                    fullContentRoot,
                    fullExplicitSourceRoot);
                return ([], []);
            }
        }

        string? gitRoot = FindAncestorGitRoot(fullContentRoot);
        bool hasProjectAnchor = HasProjectFileInDirectory(fullContentRoot);
        if (gitRoot is null && !hasProjectAnchor && fullExplicitSourceRoot is null)
        {
            logger.LogDebug(
                "[ApiAnatomyScanner] Skipping MSEC004 config scan for non-source-tree directory '{ContentRoot}' (no .git ancestor, no project file, no TargetSourceRootPath).",
                fullContentRoot);
            return ([], []);
        }

        HashSet<string> hardcodedSecretLocations = new(StringComparer.Ordinal);
        HashSet<string> defaultSigningKeyLocations = new(StringComparer.Ordinal);

        try
        {
            foreach (string filePath in Directory.EnumerateFiles(fullContentRoot, "*.json", SearchOption.TopDirectoryOnly))
            {
                string fileName = Path.GetFileName(filePath);
                if (!fileName.Contains("setting", StringComparison.OrdinalIgnoreCase)
                    || ContainsAnyToken(fileName, IgnoredConfigFileNameTokens))
                {
                    continue;
                }

                if (!IsCheckedInSourceFile(filePath, gitRoot, hasProjectAnchor, logger))
                {
                    continue;
                }

                ScanJsonConfigFileForSecrets(
                    filePath,
                    fileName,
                    hardcodedSecretLocations,
                    defaultSigningKeyLocations,
                    logger);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Failed enumerating JSON settings files in content root: {Message}",
                ex.Message);
        }

        try
        {
            foreach (string filePath in Directory.EnumerateFiles(fullContentRoot, "*.*", SearchOption.TopDirectoryOnly))
            {
                string extension = Path.GetExtension(filePath);
                if (!string.Equals(extension, ".pem", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(extension, ".key", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string fileName = Path.GetFileName(filePath);
                if (ContainsAnyToken(fileName, IgnoredKeyFileNameTokens))
                {
                    continue;
                }

                if (!IsCheckedInSourceFile(filePath, gitRoot, hasProjectAnchor, logger))
                {
                    continue;
                }

                ScanPrivateKeyFileHeader(filePath, fileName, hardcodedSecretLocations, logger);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Failed enumerating PEM/KEY files in content root: {Message}",
                ex.Message);
        }

        IReadOnlyList<string> orderedHardcoded = hardcodedSecretLocations.Count == 0
            ? []
            : hardcodedSecretLocations
                .OrderBy(static loc => loc, StringComparer.Ordinal)
                .ToList();

        IReadOnlyList<string> orderedDefaultSigningKeys = defaultSigningKeyLocations.Count == 0
            ? []
            : defaultSigningKeyLocations
                .OrderBy(static loc => loc, StringComparer.Ordinal)
                .ToList();

        return (orderedHardcoded, orderedDefaultSigningKeys);
    }

    private static bool ContainsBuildOutputSegment(string fullPath)
    {
        string[] segments = fullPath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (string.Equals(seg, "bin", StringComparison.OrdinalIgnoreCase)
                || string.Equals(seg, "obj", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPathUnderDirectory(string candidatePath, string rootDirectory)
    {
        string normalizedCandidate = candidatePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedRoot = rootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (string.Equals(normalizedCandidate, normalizedRoot, comparison))
        {
            return true;
        }

        return normalizedCandidate.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, comparison)
            || normalizedCandidate.StartsWith(normalizedRoot + Path.AltDirectorySeparatorChar, comparison);
    }

    private static string? FindAncestorGitRoot(string directoryPath)
    {
        try
        {
            DirectoryInfo? current = new(directoryPath);
            while (current is not null)
            {
                string gitMarker = Path.Combine(current.FullName, ".git");
                if (Directory.Exists(gitMarker) || File.Exists(gitMarker))
                {
                    return current.FullName;
                }

                current = current.Parent;
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ApiAnatomyScanner] Failed probing ancestor .git directory from '{Path}': {Message}",
                directoryPath,
                ex.Message);
        }

        return null;
    }

    private static bool HasProjectFileInDirectory(string directoryPath)
    {
        try
        {
            return Directory.EnumerateFiles(directoryPath, "*.csproj", SearchOption.TopDirectoryOnly).Any()
                || Directory.EnumerateFiles(directoryPath, "*.fsproj", SearchOption.TopDirectoryOnly).Any()
                || Directory.EnumerateFiles(directoryPath, "*.vbproj", SearchOption.TopDirectoryOnly).Any();
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ApiAnatomyScanner] Failed checking project files in '{Path}': {Message}",
                directoryPath,
                ex.Message);
            return false;
        }
    }

    private static bool IsCheckedInSourceFile(
        string filePath,
        string? gitRoot,
        bool hasProjectAnchor,
        ILogger<ApiAnatomyScanner> logger)
    {
        if (gitRoot is null)
        {
            return true;
        }

        try
        {
            string relativePath = Path.GetRelativePath(gitRoot, filePath).Replace('\\', '/');
            using System.Diagnostics.Process process = new();
            process.StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "git",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = gitRoot
            };
            process.StartInfo.ArgumentList.Add("ls-files");
            process.StartInfo.ArgumentList.Add("--error-unmatch");
            process.StartInfo.ArgumentList.Add("--");
            process.StartInfo.ArgumentList.Add(relativePath);

            if (!process.Start())
            {
                return hasProjectAnchor;
            }

            bool exited = process.WaitForExit(3000);
            if (!exited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception killEx)
                {
                    logger.LogDebug(
                        killEx,
                        "[ApiAnatomyScanner] Failed terminating timed-out git ls-files process: {Message}",
                        killEx.Message);
                }

                return hasProjectAnchor;
            }

            if (process.ExitCode == 0)
            {
                return true;
            }

            logger.LogDebug(
                "[ApiAnatomyScanner] Skipping untracked config file '{RelativePath}' under git root '{GitRoot}' (not checked-in config).",
                relativePath,
                gitRoot);
            return false;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Unable to query git tracking status for '{FilePath}'; falling back to project-anchor check: {Message}",
                filePath,
                ex.Message);
            return hasProjectAnchor;
        }
    }

    private static void ScanJsonConfigFileForSecrets(
        string filePath,
        string fileName,
        HashSet<string> hardcodedSecretLocations,
        HashSet<string> defaultSigningKeyLocations,
        ILogger<ApiAnatomyScanner> logger)
    {
        try
        {
            string rawJson = File.ReadAllText(filePath);
            if (string.IsNullOrWhiteSpace(rawJson))
            {
                return;
            }

            using JsonDocument document = JsonDocument.Parse(
                rawJson,
                new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });

            InspectJsonElementForSecrets(
                document.RootElement,
                fileName,
                currentPath: string.Empty,
                leafPropertyName: null,
                hardcodedSecretLocations,
                defaultSigningKeyLocations);

            ScanJsonCommentsForSecrets(rawJson, fileName, hardcodedSecretLocations);
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Skipped unreadable or invalid JSON settings file '{FileName}': {Message}",
                fileName,
                ex.Message);
        }
    }

    private static void ScanJsonCommentsForSecrets(
        string rawJson,
        string fileName,
        HashSet<string> locations)
    {
        string[] lines = rawJson.Split('\n');
        bool inBlockComment = false;

        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            string line = lines[lineIndex].TrimEnd('\r');
            string commentText = ExtractCommentTextFromJsonLine(line, ref inBlockComment);
            if (string.IsNullOrWhiteSpace(commentText))
            {
                continue;
            }

            int lineNum = lineIndex + 1;
            bool recordedConnectionString = false;

            foreach (Match kvMatch in CommentedJsonKeyValueRegex.Matches(commentText))
            {
                string keyName = kvMatch.Groups[1].Value.Trim();
                string rawValue = kvMatch.Groups[2].Value.Trim();
                if (string.IsNullOrWhiteSpace(keyName) || string.IsNullOrWhiteSpace(rawValue))
                {
                    continue;
                }

                Match valueConnMatch = ConnectionStringPasswordRegex.Match(rawValue);
                if (valueConnMatch.Success)
                {
                    string capturedPassword = valueConnMatch.Groups[1].Value.Trim().TrimEnd(',').Trim().Trim('"', '\'');
                    if (!string.IsNullOrEmpty(capturedPassword) && !IsLikelyPlaceholderSecret(capturedPassword))
                    {
                        locations.Add($"{fileName}:(commented-line-{lineNum}):ConnectionString");
                        recordedConnectionString = true;
                        continue;
                    }
                }

                if (!ContainsAnyToken(keyName, BenignSecretKeyNamePatterns))
                {
                    bool isPasswordKey = ContainsAnyToken(keyName, PasswordKeyNamePatterns);
                    bool isSecretKey = !isPasswordKey && ContainsAnyToken(keyName, SecretKeyNamePatterns);
                    if (isPasswordKey || isSecretKey)
                    {
                        int minLength = isPasswordKey ? 8 : 12;
                        if (rawValue.Length >= minLength && !IsLikelyPlaceholderSecret(rawValue))
                        {
                            locations.Add($"{fileName}:(commented-line-{lineNum}):{keyName}");
                        }
                    }
                }
            }

            if (!recordedConnectionString)
            {
                Match rawConnMatch = ConnectionStringPasswordRegex.Match(commentText);
                if (rawConnMatch.Success)
                {
                    string capturedPassword = rawConnMatch.Groups[1].Value.Trim().TrimEnd(',').Trim().Trim('"', '\'');
                    if (!string.IsNullOrEmpty(capturedPassword) && !IsLikelyPlaceholderSecret(capturedPassword))
                    {
                        locations.Add($"{fileName}:(commented-line-{lineNum}):ConnectionString");
                    }
                }
            }
        }
    }

    private static string ExtractCommentTextFromJsonLine(string line, ref bool inBlockComment)
    {
        if (string.IsNullOrEmpty(line))
        {
            return string.Empty;
        }

        StringBuilder? commentBuilder = null;
        bool inString = false;
        bool escaped = false;
        int i = 0;

        while (i < line.Length)
        {
            if (inBlockComment)
            {
                int closeIndex = line.IndexOf("*/", i, StringComparison.Ordinal);
                commentBuilder ??= new StringBuilder();
                if (closeIndex >= 0)
                {
                    if (closeIndex > i)
                    {
                        commentBuilder.Append(line, i, closeIndex - i).Append(' ');
                    }

                    inBlockComment = false;
                    i = closeIndex + 2;
                    continue;
                }

                commentBuilder.Append(line, i, line.Length - i);
                break;
            }

            char current = line[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (current == '\\')
                {
                    escaped = true;
                }
                else if (current == '"')
                {
                    inString = false;
                }

                i++;
                continue;
            }

            if (current == '"')
            {
                inString = true;
                i++;
                continue;
            }

            if (current == '/' && i + 1 < line.Length)
            {
                char next = line[i + 1];
                if (next == '/')
                {
                    commentBuilder ??= new StringBuilder();
                    if (i + 2 < line.Length)
                    {
                        commentBuilder.Append(line, i + 2, line.Length - (i + 2));
                    }

                    break;
                }

                if (next == '*')
                {
                    inBlockComment = true;
                    i += 2;
                    continue;
                }
            }

            i++;
        }

        return commentBuilder?.ToString() ?? string.Empty;
    }

    private static void InspectJsonElementForSecrets(
        JsonElement element,
        string fileName,
        string currentPath,
        string? leafPropertyName,
        HashSet<string> hardcodedSecretLocations,
        HashSet<string> defaultSigningKeyLocations)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    string nextPath = string.IsNullOrEmpty(currentPath)
                        ? prop.Name
                        : $"{currentPath}:{prop.Name}";
                    InspectJsonElementForSecrets(
                        prop.Value,
                        fileName,
                        nextPath,
                        prop.Name,
                        hardcodedSecretLocations,
                        defaultSigningKeyLocations);
                }
                break;

            case JsonValueKind.Array:
                int index = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    string nextPath = string.IsNullOrEmpty(currentPath)
                        ? $"[{index}]"
                        : $"{currentPath}[{index}]";
                    InspectJsonElementForSecrets(
                        item,
                        fileName,
                        nextPath,
                        leafPropertyName,
                        hardcodedSecretLocations,
                        defaultSigningKeyLocations);
                    index++;
                }
                break;

            case JsonValueKind.String:
                string? rawValue = element.GetString();
                if (string.IsNullOrWhiteSpace(rawValue))
                {
                    return;
                }

                string trimmedValue = rawValue.Trim();
                string pathLabel = string.IsNullOrEmpty(currentPath) ? "(root)" : currentPath;

                if (trimmedValue.Contains("-----BEGIN ", StringComparison.OrdinalIgnoreCase)
                    && trimmedValue.Contains("PRIVATE KEY-----", StringComparison.OrdinalIgnoreCase))
                {
                    hardcodedSecretLocations.Add($"{fileName}:{pathLabel}");
                    return;
                }

                Match connPasswordMatch = ConnectionStringPasswordRegex.Match(trimmedValue);
                if (connPasswordMatch.Success)
                {
                    string capturedPassword = connPasswordMatch.Groups[1].Value.Trim().Trim('"', '\'');
                    if (!string.IsNullOrEmpty(capturedPassword) && !IsLikelyPlaceholderSecret(capturedPassword))
                    {
                        hardcodedSecretLocations.Add($"{fileName}:{pathLabel}");
                        return;
                    }
                }

                if (!string.IsNullOrWhiteSpace(leafPropertyName)
                    && !ContainsAnyToken(leafPropertyName, BenignSecretKeyNamePatterns))
                {
                    bool isPasswordKey = ContainsAnyToken(leafPropertyName, PasswordKeyNamePatterns);
                    bool isSecretKey = !isPasswordKey && ContainsAnyToken(leafPropertyName, SecretKeyNamePatterns);
                    bool isSigningKey = ContainsAnyToken(leafPropertyName, SigningKeyNamePatterns);
                    if (isPasswordKey || isSecretKey || isSigningKey)
                    {
                        int minLength = isPasswordKey ? 8 : 12;
                        if (trimmedValue.Length >= minLength && !IsLikelyPlaceholderSecret(trimmedValue))
                        {
                            hardcodedSecretLocations.Add($"{fileName}:{pathLabel}");
                        }
                        else if (isSigningKey
                            && Encoding.UTF8.GetByteCount(trimmedValue) >= 32
                            && !HasUnexpandedTemplateSyntax(trimmedValue))
                        {
                            defaultSigningKeyLocations.Add($"{fileName}:{pathLabel}");
                        }
                    }
                }
                break;
        }
    }

    private static void ScanPrivateKeyFileHeader(
        string filePath,
        string fileName,
        HashSet<string> locations,
        ILogger<ApiAnatomyScanner> logger)
    {
        try
        {
            using StreamReader reader = new(filePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            char[] buffer = new char[128];
            int charsRead = reader.Read(buffer, 0, buffer.Length);
            if (charsRead <= 0)
            {
                return;
            }

            string header = new(buffer, 0, charsRead);
            if (header.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase))
            {
                locations.Add($"{fileName}:PEM_PRIVATE_KEY");
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Skipped unreadable key file '{FileName}': {Message}",
                fileName,
                ex.Message);
        }
    }

    private static bool HasUnexpandedTemplateSyntax(string value)
    {
        return value.Contains("${", StringComparison.Ordinal)
            || value.Contains("{{", StringComparison.Ordinal)
            || value.Contains("$(", StringComparison.Ordinal)
            || value.Contains('<')
            || value.Contains('>');
    }

    private static bool IsLikelyPlaceholderSecret(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        string trimmed = value.Trim();

        if (HasUnexpandedTemplateSyntax(trimmed))
        {
            return true;
        }

        if (ContainsAnyToken(trimmed, ExplicitPlaceholderTokens))
        {
            return true;
        }

        if (trimmed.Distinct().Count() < 4 || trimmed.All(char.IsDigit))
        {
            return true;
        }

        if (IsHighEntropySecret(trimmed))
        {
            return false;
        }

        return ContainsAnyToken(trimmed, SoftPlaceholderTokens);
    }

    private static bool IsHighEntropySecret(string value)
    {
        if (value.Length < 28 || value.Any(char.IsWhiteSpace))
        {
            return false;
        }

        if (value.Distinct().Count() < 18)
        {
            return false;
        }

        bool hasUpper = false;
        bool hasLower = false;
        bool hasDigit = false;
        bool hasSymbol = false;

        foreach (char c in value)
        {
            if (char.IsUpper(c))
            {
                hasUpper = true;
            }
            else if (char.IsLower(c))
            {
                hasLower = true;
            }
            else if (char.IsDigit(c))
            {
                hasDigit = true;
            }
            else if (c is '+' or '/' or '=' or '-' or '_' || !char.IsLetterOrDigit(c))
            {
                hasSymbol = true;
            }
        }

        int classCount = (hasUpper ? 1 : 0)
            + (hasLower ? 1 : 0)
            + (hasDigit ? 1 : 0)
            + (hasSymbol ? 1 : 0);
        return classCount >= 3;
    }

    private static bool ContainsAnyToken(string value, string[] tokens)
    {
        foreach (string token in tokens)
        {
            if (value.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DetectHasMuonroiDiagnostics(
        IServiceProvider scopedProvider,
        ILogger<ApiAnatomyScanner> logger)
    {
        RegisteredHostServiceCatalog? catalog = scopedProvider.GetService<RegisteredHostServiceCatalog>();
        if (catalog is { HasDiagnosticsPipelineBehavior: true } or { HasRealTraceSessionStore: true })
        {
            return true;
        }

        bool? reflectedDiagOption = TryReadReflectedBoolOption(
            scopedProvider,
            "MDiagnosticsSecurityOptions",
            ["AllowDeepTraceHeaderInNonDevelopment", "AllowDeepTraceHeader", "AllowExternalTraceHeader"],
            logger);
        if (reflectedDiagOption.HasValue)
        {
            return true;
        }

        if (ResolveServiceByTypeName(scopedProvider, "MDiagnosticsSecurityOptions", logger) is not null)
        {
            return true;
        }

        (Type ServiceType, object Instance)? resolvedTraceStore = ResolveServiceByTypeName(
            scopedProvider,
            "ITraceSessionStore",
            logger);
        if (resolvedTraceStore is not null)
        {
            object? traceStore = UnwrapTraceSessionStore(
                resolvedTraceStore.Value.Instance,
                resolvedTraceStore.Value.ServiceType);
            if (traceStore is not null
                && !string.Equals(traceStore.GetType().Name, "NoOpTraceSessionStore", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DetectPublicSwagger(List<RouteEndpoint> routeEndpoints, IConfiguration? configuration)
    {
        foreach (RouteEndpoint ep in routeEndpoints)
        {
            string route = NormalizeRouteTemplate(ep.RoutePattern.RawText ?? "/");
            if (IsInfrastructureSwaggerRoute(route))
            {
                bool hasAuthorize = ep.Metadata.GetOrderedMetadata<IAuthorizeData>().Count > 0;
                bool hasAllowAnon = ep.Metadata.GetMetadata<IAllowAnonymous>() is not null;
                bool hasPublicAttr = ep.Metadata.GetMetadata<MPublicEndpointAttribute>() is not null;
                if ((!hasAuthorize || hasAllowAnon) && !hasPublicAttr)
                {
                    return true;
                }
            }
        }

        if (configuration is not null)
        {
            if (configuration.GetValue("Swagger:Enabled", false)
                || configuration.GetValue("Swagger:ExposeInProduction", false)
                || configuration.GetValue("OpenApi:ExposePublicly", false))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DetectDeepTraceInNonDevelopment(
        IServiceProvider scopedProvider,
        IConfiguration? configuration,
        ILogger<ApiAnatomyScanner> logger)
    {
        if (configuration is not null)
        {
            string? explicitConfig = configuration["Diagnostics:AllowDeepTraceHeaderInNonDevelopment"]
                ?? configuration["Muonroi:Diagnostics:AllowDeepTraceHeaderInNonDevelopment"];
            if (bool.TryParse(explicitConfig, out bool parsedConfig))
            {
                return parsedConfig;
            }
        }

        bool? reflectedOption = TryReadReflectedBoolOption(
            scopedProvider,
            "MDiagnosticsSecurityOptions",
            ["AllowDeepTraceHeaderInNonDevelopment", "AllowDeepTraceHeader", "AllowExternalTraceHeader"],
            logger);
        if (reflectedOption.HasValue)
        {
            return reflectedOption.Value;
        }

        RegisteredHostServiceCatalog? catalog = scopedProvider.GetService<RegisteredHostServiceCatalog>();
        if (catalog is { HasDiagnosticsPipelineBehavior: true, HasRealTraceSessionStore: true })
        {
            return true;
        }

        (Type ServiceType, object Instance)? resolvedTraceStore = ResolveServiceByTypeName(
            scopedProvider,
            "ITraceSessionStore",
            logger);
        if (resolvedTraceStore is not null)
        {
            object? traceStore = UnwrapTraceSessionStore(
                resolvedTraceStore.Value.Instance,
                resolvedTraceStore.Value.ServiceType);
            if (traceStore is not null
                && !string.Equals(traceStore.GetType().Name, "NoOpTraceSessionStore", StringComparison.Ordinal))
            {
                if (ResolveServiceByTypeName(scopedProvider, "IMediator", logger) is not null)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static object? UnwrapTraceSessionStore(object? store, Type traceStoreInterfaceType)
    {
        object? current = store;
        for (int depth = 0; depth < 4 && current is not null; depth++)
        {
            PropertyInfo? innerProp = current.GetType().GetProperty(
                "InnerStore",
                BindingFlags.Public | BindingFlags.Instance);
            if (innerProp is null
                || (!traceStoreInterfaceType.IsAssignableFrom(innerProp.PropertyType)
                    && !InheritsOrImplementsTypeName(innerProp.PropertyType, "ITraceSessionStore")))
            {
                break;
            }

            current = innerProp.GetValue(current);
        }

        return current;
    }

    private static bool DetectRequireTenantClaim(
        IServiceProvider scopedProvider,
        IConfiguration? configuration,
        ILogger<ApiAnatomyScanner> logger)
    {
        if (configuration is not null)
        {
            string? rawValue = configuration["MultiTenantConfigs:RequireTenantClaimForAuthenticatedUser"]
                ?? configuration["Tenancy:RequireTenantClaimForAuthenticatedUser"];
            if (bool.TryParse(rawValue, out bool configFlag) && !configFlag)
            {
                return false;
            }
        }

        string[] optionTypeNames =
        [
            "MultiTenantOptions",
            "MultiTenantConfigs",
            "TenantResolutionOptions"
        ];

        foreach (string optionTypeName in optionTypeNames)
        {
            bool? flag = TryReadReflectedBoolOption(
                scopedProvider,
                optionTypeName,
                ["RequireTenantClaimForAuthenticatedUser"],
                logger);
            if (flag == false)
            {
                return false;
            }
        }

        return true;
    }

    private static bool? TryReadReflectedBoolOption(
        IServiceProvider scopedProvider,
        string optionTypeShortName,
        string[] candidatePropertyNames,
        ILogger<ApiAnatomyScanner> logger)
    {
        try
        {
            foreach (Type candidateType in FindLoadedTypesByName(optionTypeShortName, logger))
            {
                if (candidateType.IsGenericTypeDefinition)
                {
                    continue;
                }

                object? instance = scopedProvider.GetService(candidateType);
                if (instance is null && !candidateType.IsValueType && !candidateType.IsAbstract)
                {
                    Type iOptionsType = typeof(IOptions<>).MakeGenericType(candidateType);
                    object? optionsWrapper = scopedProvider.GetService(iOptionsType);
                    if (optionsWrapper is not null)
                    {
                        // Only trust IOptions<T> when explicitly wrapped (e.g. Options.Create) or when
                        // at least one IConfigureOptions<T> / IPostConfigureOptions<T> is registered.
                        string wrapperTypeName = optionsWrapper.GetType().Name;
                        bool isExplicitWrapper =
                            !wrapperTypeName.StartsWith("UnnamedOptionsManager", StringComparison.Ordinal)
                            && !wrapperTypeName.StartsWith("OptionsManager", StringComparison.Ordinal);

                        Type configureType = typeof(IConfigureOptions<>).MakeGenericType(candidateType);
                        Type postConfigureType = typeof(IPostConfigureOptions<>).MakeGenericType(candidateType);
                        if (isExplicitWrapper
                            || scopedProvider.GetServices(configureType).Any()
                            || scopedProvider.GetServices(postConfigureType).Any())
                        {
                            instance = iOptionsType.GetProperty("Value")?.GetValue(optionsWrapper);
                        }
                    }
                }

                if (instance is null)
                {
                    continue;
                }

                foreach (string propName in candidatePropertyNames)
                {
                    PropertyInfo? prop = candidateType.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
                    if (prop?.PropertyType == typeof(bool) && prop.GetValue(instance) is bool boolVal)
                    {
                        return boolVal;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "[ApiAnatomyScanner] Failed inspecting reflected option {OptionName}: {Error}",
                optionTypeShortName,
                ex.Message);
        }

        return null;
    }

    private static MApiSecurityEndpointNode BuildEndpointNode(
        IServiceProvider scopedProvider,
        RouteEndpoint routeEndpoint,
        string httpMethod,
        string normalizedRoute,
        List<EfEntityModelEntry> efEntities,
        IReadOnlyList<RuleWorkflowDescriptor> workflows,
        HostPublicRouteEvidenceCatalog publicFlowCatalog,
        MuonroiSecurityTestOptions? options,
        ILogger<ApiAnatomyScanner> logger)
    {
        ControllerActionDescriptor? cad = routeEndpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
        MethodInfo? delegateMethod = cad?.MethodInfo ?? routeEndpoint.Metadata.GetMetadata<MethodInfo>();
        Type? controllerType = cad?.ControllerTypeInfo.AsType() ?? delegateMethod?.DeclaringType;

        (
            MApiTransportMetadata transport,
            Type? requestBodyType,
            Type? unwrappedResponseType,
            List<(ParameterInfo Param, MApiParameterDescriptor Descriptor)> parameterPairs
        ) = ExtractLayer1Transport(routeEndpoint, httpMethod, normalizedRoute, cad, delegateMethod, controllerType, logger);

        MEndpointAuthMetadata endpointAuth = ExtractLayer2Auth(
            routeEndpoint,
            httpMethod,
            normalizedRoute,
            cad,
            delegateMethod,
            controllerType,
            publicFlowCatalog,
            options,
            logger);

        (MMediatorAuthMetadata? mediatorMetadata, IReadOnlyList<Type> mediatorRequestTypes) = ExtractLayer3Mediator(
            requestBodyType,
            controllerType,
            delegateMethod,
            cad?.ActionName ?? delegateMethod?.Name,
            logger);

        MValidationAndStorageMetadata validationAndStorage = ExtractLayer4ValidationAndStorage(
            scopedProvider,
            requestBodyType,
            unwrappedResponseType,
            controllerType,
            cad?.MethodInfo ?? delegateMethod,
            parameterPairs,
            transport.Parameters,
            mediatorRequestTypes,
            efEntities,
            logger);

        MRuleFlowEndpointSummary? ruleFlowSummary = ExtractLayer5RuleEngineAndSinks(
            scopedProvider,
            controllerType,
            mediatorMetadata,
            validationAndStorage.MappedEntityTypeName,
            workflows,
            logger);

        return new MApiSecurityEndpointNode
        {
            EndpointId = $"{httpMethod} {normalizedRoute}",
            Transport = transport,
            EndpointAuth = endpointAuth,
            Mediator = mediatorMetadata,
            ValidationAndStorage = validationAndStorage,
            RuleEngineAndSinks = ruleFlowSummary
        };
    }

    private static (
        MApiTransportMetadata Transport,
        Type? RequestBodyType,
        Type? UnwrappedResponseType,
        List<(ParameterInfo Param, MApiParameterDescriptor Descriptor)> ParameterPairs
    ) ExtractLayer1Transport(
        RouteEndpoint routeEndpoint,
        string httpMethod,
        string normalizedRoute,
        ControllerActionDescriptor? cad,
        MethodInfo? methodInfo,
        Type? controllerType,
        ILogger<ApiAnatomyScanner> logger)
    {
        List<MApiParameterDescriptor> parameters = [];
        List<(ParameterInfo Param, MApiParameterDescriptor Descriptor)> parameterPairs = [];
        Type? requestBodyType = null;
        bool bindsEntityDirectly = false;

        HashSet<string> routeParameterNames = ExtractRouteParameterNames(normalizedRoute);

        if (cad is not null)
        {
            foreach (ParameterDescriptor paramDesc in cad.Parameters)
            {
                ParameterInfo? paramInfo = (paramDesc as ControllerParameterDescriptor)?.ParameterInfo;
                Type paramType = paramDesc.ParameterType;
                if (IsIgnoredSpecialParameterType(paramType))
                {
                    continue;
                }

                string source = ResolveBindingSource(
                    paramDesc.BindingInfo?.BindingSource,
                    paramInfo,
                    paramDesc.Name,
                    paramType,
                    httpMethod,
                    routeParameterNames);

                if (string.Equals(source, "Services", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool isExplicitBodySource = string.Equals(source, "Body", StringComparison.OrdinalIgnoreCase);
                bool isFormSource = string.Equals(source, "Form", StringComparison.OrdinalIgnoreCase);
                if (requestBodyType is null
                    && (isExplicitBodySource || (isFormSource && IsComplexDtoType(paramType))))
                {
                    requestBodyType = paramType;
                }

                Type unwrappedParam = UnwrapCollectionAndNullable(paramType);
                if (IsMEntityType(unwrappedParam))
                {
                    bindsEntityDirectly = true;
                }

                bool isOptional = (paramInfo?.HasDefaultValue ?? false)
                    || Nullable.GetUnderlyingType(paramType) is not null
                    || (paramInfo is not null && IsNullableReferenceParameter(paramInfo));

                bool isPagination = string.Equals(source, "Query", StringComparison.OrdinalIgnoreCase)
                    && PaginationParamNames.Contains(paramDesc.Name);

                bool isSensitive = (paramInfo is not null && HasAttributeByName(paramInfo, "MTraceSensitiveAttribute"))
                    || HasSensitiveMembers(unwrappedParam);

                MApiParameterDescriptor apiParam = new()
                {
                    Name = paramDesc.Name,
                    Source = source,
                    TypeName = paramType.FullName ?? paramType.Name,
                    IsOptional = isOptional,
                    IsPaginationParameter = isPagination,
                    IsSensitive = isSensitive
                };

                parameters.Add(apiParam);
                if (paramInfo is not null)
                {
                    parameterPairs.Add((paramInfo, apiParam));
                }

                // Expand complex [FromQuery] DTO properties (both pagination and query filter/lookup fields)
                // so FluentValidation constraint discovery and owner-baseline synthesis see the real query contract.
                if (string.Equals(source, "Query", StringComparison.OrdinalIgnoreCase) && IsComplexDtoType(paramType))
                {
                    ExpandComplexQueryProperties(paramType, parameters, logger);
                }
            }
        }
        else if (methodInfo is not null)
        {
            foreach (ParameterInfo paramInfo in methodInfo.GetParameters())
            {
                Type paramType = paramInfo.ParameterType;
                if (IsIgnoredSpecialParameterType(paramType))
                {
                    continue;
                }

                string paramName = paramInfo.Name ?? "param";
                string source = ResolveBindingSource(null, paramInfo, paramName, paramType, httpMethod, routeParameterNames);
                if (string.Equals(source, "Services", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool isExplicitBodySource = string.Equals(source, "Body", StringComparison.OrdinalIgnoreCase);
                bool isFormSource = string.Equals(source, "Form", StringComparison.OrdinalIgnoreCase);
                if (requestBodyType is null
                    && (isExplicitBodySource || (isFormSource && IsComplexDtoType(paramType))))
                {
                    requestBodyType = paramType;
                }

                Type unwrappedParam = UnwrapCollectionAndNullable(paramType);
                if (IsMEntityType(unwrappedParam))
                {
                    bindsEntityDirectly = true;
                }

                bool isOptional = paramInfo.HasDefaultValue
                    || Nullable.GetUnderlyingType(paramType) is not null
                    || IsNullableReferenceParameter(paramInfo);

                bool isPagination = string.Equals(source, "Query", StringComparison.OrdinalIgnoreCase)
                    && PaginationParamNames.Contains(paramName);

                bool isSensitive = HasAttributeByName(paramInfo, "MTraceSensitiveAttribute")
                    || HasSensitiveMembers(unwrappedParam);

                MApiParameterDescriptor apiParam = new()
                {
                    Name = paramName,
                    Source = source,
                    TypeName = paramType.FullName ?? paramType.Name,
                    IsOptional = isOptional,
                    IsPaginationParameter = isPagination,
                    IsSensitive = isSensitive
                };

                parameters.Add(apiParam);
                parameterPairs.Add((paramInfo, apiParam));

                if (string.Equals(source, "Query", StringComparison.OrdinalIgnoreCase) && IsComplexDtoType(paramType))
                {
                    ExpandComplexQueryProperties(paramType, parameters, logger);
                }
            }
        }

        Type? unwrappedResponseType = ResolveUnwrappedResponseType(routeEndpoint, methodInfo, controllerType, logger);
        bool exposesSensitiveEntity = unwrappedResponseType is not null
            && IsMEntityType(unwrappedResponseType)
            && HasSensitiveMembers(unwrappedResponseType);

        bool hasUncheckedRecordWith = false;
        string? uncheckedRecordWithParam = null;
        MethodInfo? effectiveActionMethod = cad?.MethodInfo ?? methodInfo;
        if (effectiveActionMethod is not null
            && (string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                || string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase)))
        {
            ParameterInfo[] bodyParamInfos = parameterPairs
                .Where(static p => string.Equals(p.Descriptor.Source, "Body", StringComparison.OrdinalIgnoreCase))
                .Select(static p => p.Param)
                .ToArray();
            if (bodyParamInfos.Length > 0)
            {
                hasUncheckedRecordWith = IlBranchSeedExtractor.TryDetectUncheckedRecordWithOnBodyParameter(
                    effectiveActionMethod,
                    bodyParamInfos,
                    out uncheckedRecordWithParam);
            }
        }

        ObsoleteAttribute? obsoleteAttr =
            effectiveActionMethod?.GetCustomAttribute<ObsoleteAttribute>(inherit: true)
            ?? (cad?.ControllerTypeInfo ?? controllerType)?.GetCustomAttribute<ObsoleteAttribute>(inherit: true)
            ?? routeEndpoint.Metadata.GetMetadata<ObsoleteAttribute>();

        MApiTransportMetadata transport = new()
        {
            HttpMethod = httpMethod,
            RouteTemplate = normalizedRoute,
            ControllerTypeName = cad?.ControllerTypeInfo.FullName ?? controllerType?.FullName,
            ActionMethodName = cad?.MethodInfo.Name ?? methodInfo?.Name,
            RequestBodyTypeName = requestBodyType?.FullName,
            ResponseTypeName = unwrappedResponseType?.FullName,
            BindsEntityDirectly = bindsEntityDirectly,
            ExposesSensitiveEntityDirectly = exposesSensitiveEntity,
            Parameters = parameters,
            HasUncheckedRecordWithOnBody = hasUncheckedRecordWith,
            UncheckedRecordWithBodyParameter = uncheckedRecordWithParam,
            IsDeprecated = obsoleteAttr is not null,
            DeprecationMessage = obsoleteAttr?.Message
        };

        return (transport, requestBodyType, unwrappedResponseType, parameterPairs);
    }

    private static void ExpandComplexQueryProperties(
        Type queryDtoType,
        List<MApiParameterDescriptor> parameters,
        ILogger<ApiAnatomyScanner> logger)
    {
        NullabilityInfoContext nullabilityCtx = new();
        object? defaultInstance = null;
        try
        {
            if (queryDtoType.GetConstructor(Type.EmptyTypes) is not null)
            {
                defaultInstance = Activator.CreateInstance(queryDtoType);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Could not instantiate default [FromQuery] DTO '{DtoType}' while inspecting property defaults: {Message}",
                queryDtoType.FullName,
                ex.Message);
            defaultInstance = null;
        }

        foreach (PropertyInfo prop in queryDtoType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanWrite || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            if (HasAttributeByName(prop, "JsonIgnoreAttribute") || HasAttributeByName(prop, "BindNeverAttribute"))
            {
                continue;
            }

            Type unwrapped = UnwrapCollectionAndNullable(prop.PropertyType);
            if (IsComplexDtoType(unwrapped) && !unwrapped.IsEnum && unwrapped != typeof(string))
            {
                continue;
            }

            if (parameters.Any(p => string.Equals(p.Name, prop.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            bool isPagination = PaginationParamNames.Contains(prop.Name);
            bool hasRequiredAttribute = HasAttributeByName(prop, "RequiredAttribute")
                || HasAttributeByName(prop, "BindRequiredAttribute")
                || HasAttributeByName(prop, "RequiredMemberAttribute");

            bool isNullableType = Nullable.GetUnderlyingType(prop.PropertyType) is not null
                || (!prop.PropertyType.IsValueType && nullabilityCtx.Create(prop).ReadState == NullabilityState.Nullable);

            bool hasNonEmptyDefault = false;
            if (defaultInstance is not null && prop.CanRead)
            {
                try
                {
                    object? rawDefault = prop.GetValue(defaultInstance);
                    hasNonEmptyDefault = rawDefault switch
                    {
                        string s => !string.IsNullOrWhiteSpace(s),
                        int i => i != 0,
                        long l => l != 0,
                        short sh => sh != 0,
                        decimal d => d != 0m,
                        double db => db != 0d,
                        float fl => fl != 0f,
                        Guid g => g != Guid.Empty,
                        bool b => b,
                        _ => false
                    };
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[ApiAnatomyScanner] Could not read default value for [FromQuery] property '{DtoType}.{PropName}': {Message}",
                        queryDtoType.Name,
                        prop.Name,
                        ex.Message);
                    hasNonEmptyDefault = false;
                }
            }

            bool isOptional = !hasRequiredAttribute && (isNullableType || isPagination || hasNonEmptyDefault || prop.PropertyType == typeof(bool));

            parameters.Add(new MApiParameterDescriptor
            {
                Name = prop.Name,
                Source = "Query",
                TypeName = prop.PropertyType.FullName ?? prop.PropertyType.Name,
                IsOptional = isOptional,
                IsPaginationParameter = isPagination,
                IsSensitive = HasAttributeByName(prop, "MTraceSensitiveAttribute")
            });
        }
    }

    private static MEndpointAuthMetadata ExtractLayer2Auth(
        RouteEndpoint routeEndpoint,
        string httpMethod,
        string normalizedRoute,
        ControllerActionDescriptor? cad,
        MethodInfo? methodInfo,
        Type? controllerType,
        HostPublicRouteEvidenceCatalog publicFlowCatalog,
        MuonroiSecurityTestOptions? options,
        ILogger<ApiAnatomyScanner> logger)
    {
        bool hasAllowAnonymous = routeEndpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null
            || routeEndpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Mvc.Authorization.IAllowAnonymousFilter>() is not null
            || cad?.FilterDescriptors.Any(static f => f.Filter is Microsoft.AspNetCore.Mvc.Authorization.IAllowAnonymousFilter) == true
            || methodInfo?.GetCustomAttributes(inherit: true).OfType<IAllowAnonymous>().Any() == true
            || controllerType?.GetCustomAttributes(inherit: true).OfType<IAllowAnonymous>().Any() == true;
        MPublicEndpointAttribute? publicAttr = routeEndpoint.Metadata.GetMetadata<MPublicEndpointAttribute>()
            ?? methodInfo?.GetCustomAttribute<MPublicEndpointAttribute>(inherit: true)
            ?? controllerType?.GetCustomAttribute<MPublicEndpointAttribute>(inherit: true);

        IReadOnlyList<IAuthorizeData> authorizeMetadata = routeEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
        List<string> roles = [];
        List<string> policies = [];

        foreach (IAuthorizeData authItem in authorizeMetadata)
        {
            if (!string.IsNullOrWhiteSpace(authItem.Roles))
            {
                foreach (string role in authItem.Roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!roles.Contains(role, StringComparer.OrdinalIgnoreCase))
                    {
                        roles.Add(role);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(authItem.Policy)
                && !policies.Contains(authItem.Policy, StringComparer.OrdinalIgnoreCase))
            {
                policies.Add(authItem.Policy);
            }
        }

        MOwnerScopedAttribute? ownerAttr = routeEndpoint.Metadata.GetMetadata<MOwnerScopedAttribute>()
            ?? methodInfo?.GetCustomAttribute<MOwnerScopedAttribute>(inherit: true)
            ?? controllerType?.GetCustomAttribute<MOwnerScopedAttribute>(inherit: true);

        List<MPermissionRequirementDescriptor> permissions = ExtractMuonroiPermissions(
            routeEndpoint,
            httpMethod,
            cad,
            methodInfo,
            controllerType);

        bool hasPublicEndpoint = publicAttr is not null;
        (bool hasRecognizedCustomAuthGate, string? recognizedCustomAuthGateName) = ResolveRecognizedCustomAuthGate(
            routeEndpoint,
            cad,
            methodInfo,
            controllerType,
            hasAllowAnonymous,
            hasPublicEndpoint,
            options);

        (bool hasEvidenceVerifiedPublicFlow, string? publicFlowEvidenceReason) = ResolveEvidenceVerifiedPublicFlow(
            routeEndpoint,
            normalizedRoute,
            methodInfo,
            controllerType,
            publicFlowCatalog,
            logger);

        (bool hasInCodeAuthDecision, string? inCodeAuthEvidence) = TryDetectInCodeAuthorizationDecision(
            methodInfo,
            controllerType,
            logger);

        return new MEndpointAuthMetadata
        {
            HasAllowAnonymous = hasAllowAnonymous,
            HasPublicEndpointAttribute = hasPublicEndpoint,
            PublicEndpointReason = publicAttr?.Reason,
            HasEvidenceVerifiedPublicFlow = hasEvidenceVerifiedPublicFlow,
            PublicFlowEvidenceReason = publicFlowEvidenceReason,
            HasAuthorizeAttribute = authorizeMetadata.Count > 0,
            Roles = roles,
            Policies = policies,
            Permissions = permissions,
            IsOwnerScoped = ownerAttr is not null,
            OwnerPropertyName = ownerAttr?.OwnerPropertyName,
            OwnerRouteParameterName = ownerAttr?.RouteParameterName,
            RequiresTenantIsolation = !hasPublicEndpoint && !hasAllowAnonymous,
            HasRecognizedCustomAuthGate = hasRecognizedCustomAuthGate,
            RecognizedCustomAuthGateName = recognizedCustomAuthGateName,
            HasInCodeAuthorizationDecision = hasInCodeAuthDecision,
            InCodeAuthorizationEvidence = inCodeAuthEvidence
        };
    }

    private sealed class HostPublicRouteEvidenceCatalog
    {
        public Dictionary<string, string> ConfiguredAuthPaths { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool TryMatchConfiguredPath(string normalizedRoute, out string reason)
        {
            string key = NormalizeComparablePath(normalizedRoute);
            if (!string.IsNullOrEmpty(key) && ConfiguredAuthPaths.TryGetValue(key, out string? matched))
            {
                reason = matched;
                return true;
            }

            reason = string.Empty;
            return false;
        }

        public static string NormalizeComparablePath(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            string trimmed = raw.Trim();
            int qIndex = trimmed.IndexOf('?');
            if (qIndex >= 0)
            {
                trimmed = trimmed[..qIndex];
            }

            if (!trimmed.StartsWith('/'))
            {
                trimmed = "/" + trimmed;
            }

            return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
        }
    }

    private static readonly string[] AuthOptionsPathPropertyNames =
    [
        "LoginPath",
        "LogoutPath",
        "AccessDeniedPath",
        "CallbackPath",
        "SignedOutCallbackPath",
        "RemoteSignOutPath"
    ];

    private static readonly string[] OidcEndpointUriCollectionPropertyNames =
    [
        "AuthorizationEndpointUris",
        "TokenEndpointUris",
        "LogoutEndpointUris",
        "EndSessionEndpointUris",
        "ConfigurationEndpointUris",
        "CryptographyEndpointUris",
        "IntrospectionEndpointUris",
        "RevocationEndpointUris",
        "UserinfoEndpointUris"
    ];

    private static readonly HashSet<string> DirectAuthFlowCalleeMethodNames = new(StringComparer.Ordinal)
    {
        "SignInAsync",
        "SignOutAsync",
        "ChallengeAsync",
        "PasswordSignInAsync",
        "TwoFactorSignInAsync",
        "TwoFactorAuthenticatorSignInAsync",
        "TwoFactorRecoveryCodeSignInAsync",
        "ExternalLoginSignInAsync",
        "ConfigureExternalAuthenticationProperties",
        "GetExternalLoginInfoAsync"
    };

    private static readonly HashSet<string> RoleOrPrivilegeElevationCalleeNames = new(StringComparer.Ordinal)
    {
        "AddToRoleAsync",
        "AddToRolesAsync",
        "RemoveFromRoleAsync",
        "RemoveFromRolesAsync",
        "AddClaimAsync",
        "AddClaimsAsync",
        "ReplaceClaimAsync",
        "RemoveClaimAsync",
        "RemoveClaimsAsync",
        "DeleteAsync",
        "SetLockoutEnabledAsync",
        "SetLockoutEndDateAsync"
    };

    private static HostPublicRouteEvidenceCatalog BuildPublicRouteEvidenceCatalog(
        IServiceProvider scopedProvider,
        ILogger<ApiAnatomyScanner> logger)
    {
        HostPublicRouteEvidenceCatalog catalog = new();

        try
        {
            Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider? schemeProvider =
                scopedProvider.GetService<Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider>();
            if (schemeProvider is not null)
            {
                IEnumerable<Microsoft.AspNetCore.Authentication.AuthenticationScheme> schemes =
                    schemeProvider.GetAllSchemesAsync().GetAwaiter().GetResult();
                foreach (Microsoft.AspNetCore.Authentication.AuthenticationScheme scheme in schemes)
                {
                    Type? optionsType = ResolveAuthenticationOptionsType(scheme.HandlerType);
                    if (optionsType is null)
                    {
                        continue;
                    }

                    object? optionsInstance = TryResolveNamedOptionsInstance(scopedProvider, optionsType, scheme.Name, logger);
                    if (optionsInstance is null)
                    {
                        continue;
                    }

                    foreach (string propName in AuthOptionsPathPropertyNames)
                    {
                        PropertyInfo? prop = optionsType.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
                        if (prop is null || !prop.CanRead)
                        {
                            continue;
                        }

                        object? rawVal = prop.GetValue(optionsInstance);
                        string? pathText = rawVal switch
                        {
                            PathString ps when ps.HasValue => ps.Value,
                            string s when !string.IsNullOrWhiteSpace(s) => s,
                            _ => null
                        };

                        string normalized = HostPublicRouteEvidenceCatalog.NormalizeComparablePath(pathText);
                        if (!string.IsNullOrEmpty(normalized) && !string.Equals(normalized, "/", StringComparison.Ordinal))
                        {
                            catalog.ConfiguredAuthPaths.TryAdd(normalized, $"ConfiguredAuthPath:{scheme.Name}.{propName}");
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Could not inspect configured authentication scheme paths: {Message}",
                ex.Message);
        }

        // Also inspect OpenIddict / Duende / IdentityServer configured endpoint URIs from registered IOptions<T> if present.
        try
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string? asmName = asm.GetName().Name;
                if (string.IsNullOrWhiteSpace(asmName)
                    || (!asmName.StartsWith("OpenIddict", StringComparison.OrdinalIgnoreCase)
                        && !asmName.StartsWith("Duende", StringComparison.OrdinalIgnoreCase)
                        && !asmName.StartsWith("IdentityServer", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                Type[] types;
                try
                {
                    types = asm.GetTypes();
                }
                catch (ReflectionTypeLoadException rtle)
                {
                    types = rtle.Types.Where(static t => t is not null).Cast<Type>().ToArray();
                }

                foreach (Type candidate in types)
                {
                    if (!candidate.IsClass || candidate.IsAbstract || candidate.IsGenericTypeDefinition)
                    {
                        continue;
                    }

                    if (!candidate.Name.EndsWith("Options", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    bool hasEndpointProp = OidcEndpointUriCollectionPropertyNames.Any(p =>
                        candidate.GetProperty(p, BindingFlags.Public | BindingFlags.Instance) is not null);
                    if (!hasEndpointProp)
                    {
                        continue;
                    }

                    object? optionsInstance = TryResolveNamedOptionsInstance(
                        scopedProvider,
                        candidate,
                        Microsoft.Extensions.Options.Options.DefaultName,
                        logger);
                    if (optionsInstance is null)
                    {
                        continue;
                    }

                    foreach (string propName in OidcEndpointUriCollectionPropertyNames)
                    {
                        PropertyInfo? prop = candidate.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
                        if (prop?.GetValue(optionsInstance) is not System.Collections.IEnumerable uris)
                        {
                            continue;
                        }

                        foreach (object? item in uris)
                        {
                            string? uriPath = item switch
                            {
                                Uri u => u.IsAbsoluteUri ? u.AbsolutePath : u.OriginalString,
                                string s => s,
                                _ => item?.ToString()
                            };
                            string normalized = HostPublicRouteEvidenceCatalog.NormalizeComparablePath(uriPath);
                            if (!string.IsNullOrEmpty(normalized) && !string.Equals(normalized, "/", StringComparison.Ordinal))
                            {
                                catalog.ConfiguredAuthPaths.TryAdd(normalized, $"ConfiguredOidcEndpoint:{candidate.Name}.{propName}");
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Could not inspect configured OIDC server endpoint options: {Message}",
                ex.Message);
        }

        return catalog;
    }

    private static Type? ResolveAuthenticationOptionsType(Type? handlerType)
    {
        Type? current = handlerType;
        while (current is not null && current != typeof(object))
        {
            if (current.IsGenericType)
            {
                Type genericDef = current.GetGenericTypeDefinition();
                if (string.Equals(genericDef.Name, "AuthenticationHandler`1", StringComparison.Ordinal)
                    || string.Equals(genericDef.Name, "RemoteAuthenticationHandler`1", StringComparison.Ordinal)
                    || string.Equals(genericDef.Name, "SignInAuthenticationHandler`1", StringComparison.Ordinal))
                {
                    return current.GetGenericArguments()[0];
                }
            }

            current = current.BaseType;
        }

        return null;
    }

    private static object? TryResolveNamedOptionsInstance(
        IServiceProvider scopedProvider,
        Type optionsType,
        string schemeName,
        ILogger<ApiAnatomyScanner> logger)
    {
        try
        {
            Type monitorType = typeof(IOptionsMonitor<>).MakeGenericType(optionsType);
            object? monitor = scopedProvider.GetService(monitorType);
            if (monitor is not null)
            {
                MethodInfo? getMethod = monitorType.GetMethod("Get", [typeof(string)]);
                if (getMethod is not null)
                {
                    return getMethod.Invoke(monitor, [schemeName]);
                }
            }

            Type snapshotType = typeof(IOptions<>).MakeGenericType(optionsType);
            object? opts = scopedProvider.GetService(snapshotType);
            return opts is not null
                ? snapshotType.GetProperty("Value")?.GetValue(opts)
                : null;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Could not resolve options '{OptionsType}' for scheme '{Scheme}': {Message}",
                optionsType.FullName,
                schemeName,
                ex.Message);
            return null;
        }
    }

    private static (bool IsPublicFlow, string? Reason) ResolveEvidenceVerifiedPublicFlow(
        RouteEndpoint routeEndpoint,
        string normalizedRoute,
        MethodInfo? methodInfo,
        Type? controllerType,
        HostPublicRouteEvidenceCatalog publicFlowCatalog,
        ILogger<ApiAnatomyScanner> logger)
    {
        // Evidence 1: Route matches an explicit path configured in the app's own authentication/OIDC options.
        if (publicFlowCatalog.TryMatchConfiguredPath(normalizedRoute, out string configuredReason))
        {
            return (true, configuredReason);
        }

        // Evidence 2: Framework middleware endpoint metadata (HealthCheck, OpenAPI/Swagger, OIDC discovery, MapFallback).
        if (TryMatchFrameworkPublicMiddlewareMetadata(routeEndpoint, out string middlewareReason))
        {
            return (true, middlewareReason);
        }

        // Evidence 3: Action / handler IL (including compiler-generated async state machine MoveNext) invokes
        // ASP.NET Core authentication or unprivileged self-registration APIs.
        if (TryMatchAuthFlowActionIl(methodInfo, controllerType, logger, out string ilReason))
        {
            return (true, ilReason);
        }

        return (false, null);
    }

    private static bool TryMatchFrameworkPublicMiddlewareMetadata(RouteEndpoint routeEndpoint, out string reason)
    {
        string? delegateNs = routeEndpoint.RequestDelegate?.Method.DeclaringType?.Namespace
            ?? routeEndpoint.RequestDelegate?.Target?.GetType().Namespace;
        string? delegateTypeName = routeEndpoint.RequestDelegate?.Method.DeclaringType?.FullName
            ?? routeEndpoint.RequestDelegate?.Target?.GetType().FullName;

        // 1. Framework HealthCheck middleware (MapHealthChecks / gRPC Health)
        if ((!string.IsNullOrWhiteSpace(delegateNs)
                && (delegateNs.StartsWith("Microsoft.AspNetCore.Diagnostics.HealthChecks", StringComparison.Ordinal)
                    || delegateNs.StartsWith("Grpc.AspNetCore.HealthChecks", StringComparison.Ordinal)))
            || (!string.IsNullOrWhiteSpace(routeEndpoint.DisplayName)
                && string.Equals(routeEndpoint.DisplayName, "Health checks", StringComparison.OrdinalIgnoreCase))
            || routeEndpoint.Metadata.Any(static m =>
                m.GetType().FullName?.Contains("HealthCheck", StringComparison.OrdinalIgnoreCase) == true))
        {
            reason = "MiddlewareMetadata:HealthCheck";
            return true;
        }

        // 2. Framework OpenAPI / Swagger document middleware (MapOpenApi, Swashbuckle, NSwag)
        if ((!string.IsNullOrWhiteSpace(delegateNs)
                && (delegateNs.StartsWith("Microsoft.AspNetCore.OpenApi", StringComparison.Ordinal)
                    || delegateNs.StartsWith("Swashbuckle.AspNetCore", StringComparison.Ordinal)
                    || delegateNs.StartsWith("NSwag.AspNetCore", StringComparison.Ordinal)))
            || DelegateClosureReferencesNamespace(
                routeEndpoint.RequestDelegate?.Target,
                "Microsoft.AspNetCore.OpenApi",
                "Swashbuckle.AspNetCore",
                "NSwag.AspNetCore")
            || routeEndpoint.Metadata.Any(static m =>
            {
                string? ns = m.GetType().Namespace;
                string name = m.GetType().Name;
                return (!string.IsNullOrWhiteSpace(ns)
                        && (ns.StartsWith("Microsoft.AspNetCore.OpenApi", StringComparison.Ordinal)
                            || ns.StartsWith("Swashbuckle.AspNetCore", StringComparison.Ordinal)
                            || ns.StartsWith("NSwag.AspNetCore", StringComparison.Ordinal)))
                    || string.Equals(name, "OpenApiDocumentMetadata", StringComparison.Ordinal)
                    || name.Contains("OpenApiDocument", StringComparison.Ordinal)
                    || name.Contains("SwaggerDocument", StringComparison.Ordinal);
            }))
        {
            reason = "MiddlewareMetadata:OpenApiDocument";
            return true;
        }

        // 3. Framework OIDC / OAuth / Identity discovery & protocol middleware (OpenIddict, Duende, IdentityServer, ASP.NET Core Identity APIs)
        if (!string.IsNullOrWhiteSpace(delegateNs)
            && (delegateNs.StartsWith("OpenIddict.", StringComparison.Ordinal)
                || delegateNs.StartsWith("Duende.", StringComparison.Ordinal)
                || delegateNs.StartsWith("IdentityServer", StringComparison.Ordinal)
                || delegateNs.StartsWith("Microsoft.AspNetCore.Authentication.", StringComparison.Ordinal)
                || delegateNs.StartsWith("Microsoft.AspNetCore.Identity.", StringComparison.Ordinal)))
        {
            reason = $"MiddlewareMetadata:AuthProtocol({delegateTypeName ?? delegateNs})";
            return true;
        }

        // 4. ASP.NET Core MapFallback* endpoints (official framework fallback metadata / int.MaxValue order)
        if (routeEndpoint.Order == int.MaxValue
            || routeEndpoint.Metadata.Any(static m =>
                string.Equals(m.GetType().Name, "FallbackMetadata", StringComparison.Ordinal)))
        {
            reason = "MiddlewareMetadata:MapFallback";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    private static bool DelegateClosureReferencesNamespace(object? closureTarget, params string[] namespacePrefixes)
    {
        if (closureTarget is null)
        {
            return false;
        }

        Type targetType = closureTarget.GetType();
        foreach (FieldInfo field in targetType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            string? fieldTypeNs = field.FieldType.Namespace;
            if (MatchesAnyPrefix(fieldTypeNs, namespacePrefixes))
            {
                return true;
            }

            try
            {
                object? val = field.GetValue(closureTarget);
                if (val is not null && MatchesAnyPrefix(val.GetType().Namespace, namespacePrefixes))
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[ApiAnatomyScanner] Could not inspect delegate closure field '{Field}' on '{Type}': {Message}",
                    field.Name,
                    targetType.Name,
                    ex.Message);
            }
        }

        return false;
    }

    private static bool MatchesAnyPrefix(string? value, string[] prefixes)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        foreach (string prefix in prefixes)
        {
            if (value.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryMatchAuthFlowActionIl(
        MethodInfo? methodInfo,
        Type? controllerType,
        ILogger<ApiAnatomyScanner> logger,
        out string reason)
    {
        reason = string.Empty;
        if (methodInfo is null)
        {
            return false;
        }

        HashSet<MethodBase> visited = [];
        List<MethodBase> targets = [];
        EnqueueMethodAndAsyncStateMachine(methodInfo, visited, targets);

        string? directAuthCallee = null;
        bool callsUserManagerCreate = false;
        bool callsPrivilegeElevation = false;

        int index = 0;
        while (index < targets.Count && index < 8)
        {
            MethodBase current = targets[index++];
            InspectMethodIlForAuthFlowCallees(
                current,
                controllerType,
                visited,
                targets,
                ref directAuthCallee,
                ref callsUserManagerCreate,
                ref callsPrivilegeElevation,
                logger);
        }

        if (callsPrivilegeElevation)
        {
            // Never silence an action that assigns roles/claims or deletes/locks users (e.g. /register-admin).
            return false;
        }

        if (!string.IsNullOrWhiteSpace(directAuthCallee))
        {
            reason = $"ActionIl:{directAuthCallee}";
            return true;
        }

        if (callsUserManagerCreate)
        {
            reason = "ActionIl:UserManager.CreateAsync";
            return true;
        }

        return false;
    }

    /// <summary>
    /// Inspects the action's IL (including async state machine <c>MoveNext</c> and same-controller / base-controller
    /// helpers) to detect whether the action makes its own per-row/in-code authorization decision (calling an
    /// authorization/permission service, <c>IsInRole</c>, <c>Forbid</c>/<c>Unauthorized</c>, or returning 401/403).
    /// </summary>
    private static (bool Detected, string? Evidence) TryDetectInCodeAuthorizationDecision(
        MethodInfo? methodInfo,
        Type? controllerType,
        ILogger<ApiAnatomyScanner> logger)
    {
        if (methodInfo is null)
        {
            return (false, null);
        }

        HashSet<MethodBase> visited = [];
        List<MethodBase> queue = [];
        EnqueueMethodAndAsyncStateMachine(methodInfo, visited, queue);

        int idx = 0;
        while (idx < queue.Count && idx < 12)
        {
            MethodBase current = queue[idx++];
            string? evidence = InspectMethodIlForInCodeAuthorizationDecision(current, controllerType, visited, queue, logger);
            if (!string.IsNullOrWhiteSpace(evidence))
            {
                return (true, evidence);
            }
        }

        return (false, null);
    }

    private static string? InspectMethodIlForInCodeAuthorizationDecision(
        MethodBase method,
        Type? controllerType,
        HashSet<MethodBase> visited,
        List<MethodBase> queue,
        ILogger<ApiAnatomyScanner> logger)
    {
        MethodBody? body;
        try
        {
            body = method.GetMethodBody();
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Could not read IL body for in-code authz inspection on {DeclaringType}.{Method}: {Message}",
                method.DeclaringType?.FullName,
                method.Name,
                ex.Message);
            return null;
        }

        byte[]? il = body?.GetILAsByteArray();
        if (il is null || il.Length == 0)
        {
            return null;
        }

        Module module = method.Module;
        Type[]? genericTypeArgs = method.DeclaringType is { IsGenericType: true } declaringType
            ? declaringType.GetGenericArguments()
            : null;
        Type[]? genericMethodArgs = method is MethodInfo mi && mi.IsGenericMethod
            ? mi.GetGenericArguments()
            : null;

        (OpCode[] singleByte, OpCode[] multiByte) = IlOpCodeTables;
        int offset = 0;
        int? recentAuthStatusConstant = null;
        int instructionsSinceAuthStatus = 0;

        while (offset < il.Length)
        {
            byte opcodeByte = il[offset++];
            OpCode opCode;
            if (opcodeByte == 0xFE)
            {
                if (offset >= il.Length)
                {
                    break;
                }

                opCode = multiByte[il[offset++]];
            }
            else
            {
                opCode = singleByte[opcodeByte];
            }

            if (opCode.Size == 0)
            {
                break;
            }

            instructionsSinceAuthStatus++;
            if (instructionsSinceAuthStatus > 8)
            {
                recentAuthStatusConstant = null;
            }

            switch (opCode.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    offset += 1;
                    break;
                case OperandType.InlineVar:
                    offset += 2;
                    break;
                case OperandType.InlineI:
                    if (offset + 4 > il.Length)
                    {
                        return null;
                    }

                    int intVal = BitConverter.ToInt32(il, offset);
                    offset += 4;
                    if (intVal is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
                    {
                        recentAuthStatusConstant = intVal;
                        instructionsSinceAuthStatus = 0;
                    }

                    break;
                case OperandType.InlineBrTarget:
                case OperandType.InlineField:
                case OperandType.InlineSig:
                case OperandType.InlineString:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                case OperandType.ShortInlineR:
                    offset += 4;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    offset += 8;
                    break;
                case OperandType.InlineSwitch:
                    if (offset + 4 > il.Length)
                    {
                        return null;
                    }

                    int caseCount = BitConverter.ToInt32(il, offset);
                    offset += 4 + (caseCount * 4);
                    break;
                case OperandType.InlineMethod:
                    if (offset + 4 > il.Length)
                    {
                        return null;
                    }

                    int token = BitConverter.ToInt32(il, offset);
                    offset += 4;

                    if (opCode != OpCodes.Call && opCode != OpCodes.Callvirt && opCode != OpCodes.Newobj)
                    {
                        continue;
                    }

                    MethodBase? callee = null;
                    try
                    {
                        callee = module.ResolveMethod(token, genericTypeArgs, genericMethodArgs);
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(
                            ex,
                            "[ApiAnatomyScanner] Could not resolve IL token 0x{Token:X} during in-code authz inspection in {Method}: {Message}",
                            token,
                            method.Name,
                            ex.Message);
                    }

                    if (callee is null)
                    {
                        continue;
                    }

                    string calleeName = callee.Name;
                    string calleeTypeName = callee.DeclaringType?.Name ?? string.Empty;
                    string calleeNs = callee.DeclaringType?.Namespace ?? string.Empty;

                    // 1. Explicit 401/403 result factories or constructors: Forbid(), Unauthorized(), ForbidResult, UnauthorizedResult.
                    if ((string.Equals(calleeName, "Forbid", StringComparison.Ordinal)
                            || string.Equals(calleeName, "Unauthorized", StringComparison.Ordinal))
                        && (string.Equals(calleeTypeName, "ControllerBase", StringComparison.Ordinal)
                            || string.Equals(calleeTypeName, "Results", StringComparison.Ordinal)
                            || string.Equals(calleeTypeName, "TypedResults", StringComparison.Ordinal)))
                    {
                        return $"ActionIl:{calleeTypeName}.{calleeName}";
                    }

                    if (opCode == OpCodes.Newobj
                        && (string.Equals(calleeTypeName, "ForbidResult", StringComparison.Ordinal)
                            || string.Equals(calleeTypeName, "UnauthorizedResult", StringComparison.Ordinal)
                            || string.Equals(calleeTypeName, "UnauthorizedObjectResult", StringComparison.Ordinal)))
                    {
                        return $"ActionIl:new {calleeTypeName}";
                    }

                    if (recentAuthStatusConstant.HasValue
                        && (string.Equals(calleeName, "StatusCode", StringComparison.Ordinal)
                            || string.Equals(calleeName, "set_StatusCode", StringComparison.Ordinal)
                            || (opCode == OpCodes.Newobj
                                && (string.Equals(calleeTypeName, "StatusCodeResult", StringComparison.Ordinal)
                                    || string.Equals(calleeTypeName, "ObjectResult", StringComparison.Ordinal)))))
                    {
                        return $"ActionIl:StatusCode({recentAuthStatusConstant.Value})";
                    }

                    // 2. Authorization / permission services and principal role/permission checks.
                    if (string.Equals(calleeName, "IsInRole", StringComparison.Ordinal)
                        && (calleeTypeName.Contains("Principal", StringComparison.Ordinal)
                            || calleeNs.StartsWith("System.Security", StringComparison.Ordinal)))
                    {
                        return $"ActionIl:{calleeTypeName}.IsInRole";
                    }

                    if (calleeTypeName.Contains("AuthorizationService", StringComparison.OrdinalIgnoreCase)
                        || calleeTypeName.Contains("PermissionService", StringComparison.OrdinalIgnoreCase)
                        || calleeTypeName.Contains("UserPermissions", StringComparison.OrdinalIgnoreCase)
                        || calleeTypeName.Contains("AuthzService", StringComparison.OrdinalIgnoreCase))
                    {
                        return $"ActionIl:{calleeTypeName}.{calleeName}";
                    }

                    if (calleeName.StartsWith("IsAuthorized", StringComparison.OrdinalIgnoreCase)
                        || calleeName.StartsWith("HasPermission", StringComparison.OrdinalIgnoreCase)
                        || calleeName.StartsWith("CheckPermission", StringComparison.OrdinalIgnoreCase)
                        || calleeName.StartsWith("VerifyPermission", StringComparison.OrdinalIgnoreCase)
                        || calleeName.StartsWith("AuthorizeAsync", StringComparison.OrdinalIgnoreCase)
                        || calleeName.StartsWith("EnsureAuthorized", StringComparison.OrdinalIgnoreCase)
                        || calleeName.StartsWith("RequirePermission", StringComparison.OrdinalIgnoreCase)
                        || calleeName.StartsWith("CanView", StringComparison.OrdinalIgnoreCase)
                        || calleeName.StartsWith("CanAccess", StringComparison.OrdinalIgnoreCase)
                        || calleeName.StartsWith("CanEdit", StringComparison.OrdinalIgnoreCase))
                    {
                        return $"ActionIl:{calleeTypeName}.{calleeName}";
                    }

                    // Follow 1-hop helper methods on the controller or its non-framework base controller class.
                    if (controllerType is not null
                        && callee.DeclaringType is { } declType
                        && declType != typeof(object)
                        && declType != typeof(ControllerBase)
                        && declType != typeof(Controller)
                        && (declType == controllerType || declType.IsAssignableFrom(controllerType))
                        && queue.Count < 12)
                    {
                        EnqueueMethodAndAsyncStateMachine(callee, visited, queue);
                    }

                    break;
                default:
                    return null;
            }
        }

        return null;
    }

    private static void EnqueueMethodAndAsyncStateMachine(
        MethodBase method,
        HashSet<MethodBase> visited,
        List<MethodBase> queue)
    {
        if (visited.Add(method))
        {
            queue.Add(method);
        }

        AsyncStateMachineAttribute? asyncAttr = method.GetCustomAttribute<AsyncStateMachineAttribute>();
        if (asyncAttr?.StateMachineType is not null)
        {
            MethodInfo? moveNext = asyncAttr.StateMachineType.GetMethod(
                "MoveNext",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (moveNext is not null && visited.Add(moveNext))
            {
                queue.Add(moveNext);
            }
        }
    }

    private static void InspectMethodIlForAuthFlowCallees(
        MethodBase method,
        Type? controllerType,
        HashSet<MethodBase> visited,
        List<MethodBase> queue,
        ref string? directAuthCallee,
        ref bool callsUserManagerCreate,
        ref bool callsPrivilegeElevation,
        ILogger<ApiAnatomyScanner> logger)
    {
        MethodBody? body;
        try
        {
            body = method.GetMethodBody();
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Could not read IL body for auth-flow inspection on {DeclaringType}.{Method}: {Message}",
                method.DeclaringType?.FullName,
                method.Name,
                ex.Message);
            return;
        }

        byte[]? il = body?.GetILAsByteArray();
        if (il is null || il.Length == 0)
        {
            return;
        }

        Module module = method.Module;
        Type[]? genericTypeArgs = method.DeclaringType is { IsGenericType: true } declaringType
            ? declaringType.GetGenericArguments()
            : null;
        Type[]? genericMethodArgs = method is MethodInfo mi && mi.IsGenericMethod
            ? mi.GetGenericArguments()
            : null;

        (OpCode[] singleByte, OpCode[] multiByte) = IlOpCodeTables;
        int offset = 0;

        while (offset < il.Length)
        {
            byte opcodeByte = il[offset++];
            OpCode opCode;
            if (opcodeByte == 0xFE)
            {
                if (offset >= il.Length)
                {
                    break;
                }

                opCode = multiByte[il[offset++]];
            }
            else
            {
                opCode = singleByte[opcodeByte];
            }

            if (opCode.Size == 0)
            {
                break;
            }

            switch (opCode.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    offset += 1;
                    break;
                case OperandType.InlineVar:
                    offset += 2;
                    break;
                case OperandType.InlineBrTarget:
                case OperandType.InlineI:
                case OperandType.InlineField:
                case OperandType.InlineSig:
                case OperandType.InlineString:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                case OperandType.ShortInlineR:
                    offset += 4;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    offset += 8;
                    break;
                case OperandType.InlineSwitch:
                    if (offset + 4 > il.Length)
                    {
                        return;
                    }

                    int caseCount = BitConverter.ToInt32(il, offset);
                    offset += 4 + (caseCount * 4);
                    break;
                case OperandType.InlineMethod:
                    if (offset + 4 > il.Length)
                    {
                        return;
                    }

                    int token = BitConverter.ToInt32(il, offset);
                    offset += 4;

                    if (opCode != OpCodes.Call && opCode != OpCodes.Callvirt)
                    {
                        continue;
                    }

                    MethodBase? callee = null;
                    try
                    {
                        callee = module.ResolveMethod(token, genericTypeArgs, genericMethodArgs);
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(
                            ex,
                            "[ApiAnatomyScanner] Could not resolve IL call token 0x{Token:X} in {Method}: {Message}",
                            token,
                            method.Name,
                            ex.Message);
                    }

                    if (callee is null)
                    {
                        continue;
                    }

                    string calleeName = callee.Name;
                    string calleeTypeName = callee.DeclaringType?.Name ?? string.Empty;
                    string calleeNs = callee.DeclaringType?.Namespace ?? string.Empty;

                    if (RoleOrPrivilegeElevationCalleeNames.Contains(calleeName)
                        && (calleeTypeName.StartsWith("UserManager", StringComparison.Ordinal)
                            || calleeTypeName.StartsWith("RoleManager", StringComparison.Ordinal)))
                    {
                        callsPrivilegeElevation = true;
                        continue;
                    }

                    if (DirectAuthFlowCalleeMethodNames.Contains(calleeName)
                        && (calleeNs.StartsWith("Microsoft.AspNetCore.Authentication", StringComparison.Ordinal)
                            || calleeNs.StartsWith("Microsoft.AspNetCore.Identity", StringComparison.Ordinal)
                            || calleeTypeName.StartsWith("SignInManager", StringComparison.Ordinal)
                            || calleeTypeName.EndsWith("SignInManager", StringComparison.Ordinal)
                            || calleeTypeName.Contains("AuthenticationService", StringComparison.Ordinal)))
                    {
                        directAuthCallee ??= calleeName;
                        continue;
                    }

                    if ((string.Equals(calleeName, "SignOut", StringComparison.Ordinal)
                            || string.Equals(calleeName, "SignIn", StringComparison.Ordinal)
                            || string.Equals(calleeName, "Challenge", StringComparison.Ordinal))
                        && (string.Equals(calleeTypeName, "ControllerBase", StringComparison.Ordinal)
                            || string.Equals(calleeTypeName, "Results", StringComparison.Ordinal)
                            || string.Equals(calleeTypeName, "TypedResults", StringComparison.Ordinal))
                        && (calleeNs.StartsWith("Microsoft.AspNetCore.Mvc", StringComparison.Ordinal)
                            || calleeNs.StartsWith("Microsoft.AspNetCore.Http", StringComparison.Ordinal)))
                    {
                        directAuthCallee ??= $"{calleeTypeName}.{calleeName}";
                        continue;
                    }

                    if (string.Equals(calleeName, "CreateAsync", StringComparison.Ordinal)
                        && calleeTypeName.StartsWith("UserManager", StringComparison.Ordinal))
                    {
                        callsUserManagerCreate = true;
                        continue;
                    }

                    // Follow 1-hop private/helper methods on the same controller/page class.
                    if (controllerType is not null
                        && callee.DeclaringType == controllerType
                        && queue.Count < 8)
                    {
                        EnqueueMethodAndAsyncStateMachine(callee, visited, queue);
                    }

                    break;
                default:
                    return;
            }
        }
    }

    private static void PropagatePairedAuthFormEvidence(List<MApiSecurityEndpointNode> endpointNodes)
    {
        Dictionary<(string Route, string Controller), string> postAuthFlowReasons = new();
        foreach (MApiSecurityEndpointNode ep in endpointNodes)
        {
            if (string.Equals(ep.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                && ep.EndpointAuth.HasEvidenceVerifiedPublicFlow
                && !string.IsNullOrWhiteSpace(ep.EndpointAuth.PublicFlowEvidenceReason)
                && ep.EndpointAuth.PublicFlowEvidenceReason.StartsWith("ActionIl:", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(ep.Transport.ControllerTypeName))
            {
                string normRoute = HostPublicRouteEvidenceCatalog.NormalizeComparablePath(ep.Transport.RouteTemplate);
                postAuthFlowReasons[(normRoute.ToLowerInvariant(), ep.Transport.ControllerTypeName)] = ep.EndpointAuth.PublicFlowEvidenceReason;
            }
        }

        if (postAuthFlowReasons.Count == 0)
        {
            return;
        }

        foreach (MApiSecurityEndpointNode ep in endpointNodes)
        {
            if (string.Equals(ep.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                && !ep.EndpointAuth.HasEvidenceVerifiedPublicFlow
                && !ep.EndpointAuth.HasAuthorizeAttribute
                && !string.IsNullOrWhiteSpace(ep.Transport.ControllerTypeName))
            {
                string normRoute = HostPublicRouteEvidenceCatalog.NormalizeComparablePath(ep.Transport.RouteTemplate);
                if (postAuthFlowReasons.TryGetValue((normRoute.ToLowerInvariant(), ep.Transport.ControllerTypeName), out string? pairedReason))
                {
                    ep.EndpointAuth.HasEvidenceVerifiedPublicFlow = true;
                    ep.EndpointAuth.PublicFlowEvidenceReason = $"PairedForm:{pairedReason}";
                }
            }
        }
    }

    private static (bool HasGate, string? GateName) ResolveRecognizedCustomAuthGate(
        RouteEndpoint routeEndpoint,
        ControllerActionDescriptor? cad,
        MethodInfo? methodInfo,
        Type? controllerType,
        bool hasAllowAnonymous,
        bool hasPublicEndpoint,
        MuonroiSecurityTestOptions? options)
    {
        if (options is null)
        {
            return (false, null);
        }

        if (options.RecognizedAuthAttributeNames.Count > 0)
        {
            List<object> candidateAttributes = CollectCandidateAuthMetadata(routeEndpoint, methodInfo, controllerType);
            foreach (object item in candidateAttributes)
            {
                if (TryMatchRecognizedTypeHierarchy(item.GetType(), options.RecognizedAuthAttributeNames, out string? matchedName))
                {
                    return (true, matchedName);
                }
            }
        }

        if (options.RecognizedAuthFilterTypeNames.Count > 0)
        {
            List<Type> candidateFilterTypes = CollectCandidateFilterTypes(routeEndpoint, cad, methodInfo, controllerType);
            foreach (Type filterType in candidateFilterTypes)
            {
                if (TryMatchRecognizedTypeHierarchy(filterType, options.RecognizedAuthFilterTypeNames, out string? matchedName))
                {
                    return (true, matchedName);
                }
            }
        }

        if (options.GlobalAuthMiddlewareEnabled && !hasAllowAnonymous && !hasPublicEndpoint)
        {
            return (true, "GlobalAuthMiddleware");
        }

        return (false, null);
    }

    private static List<object> CollectCandidateAuthMetadata(
        RouteEndpoint routeEndpoint,
        MethodInfo? methodInfo,
        Type? controllerType)
    {
        List<object> candidates = [.. routeEndpoint.Metadata];
        if (controllerType is not null)
        {
            foreach (object attr in controllerType.GetCustomAttributes(inherit: true))
            {
                if (!candidates.Contains(attr))
                {
                    candidates.Add(attr);
                }
            }
        }

        if (methodInfo is not null)
        {
            foreach (object attr in methodInfo.GetCustomAttributes(inherit: true))
            {
                if (!candidates.Contains(attr))
                {
                    candidates.Add(attr);
                }
            }
        }

        return candidates;
    }

    private static List<Type> CollectCandidateFilterTypes(
        RouteEndpoint routeEndpoint,
        ControllerActionDescriptor? cad,
        MethodInfo? methodInfo,
        Type? controllerType)
    {
        List<Type> types = [];
        HashSet<Type> seen = [];

        void AddObjectAndWrappedFilterType(object? candidate)
        {
            if (candidate is null)
            {
                return;
            }

            Type itemType = candidate.GetType();
            if (seen.Add(itemType))
            {
                types.Add(itemType);
            }

            if (candidate is ServiceFilterAttribute serviceFilter && seen.Add(serviceFilter.ServiceType))
            {
                types.Add(serviceFilter.ServiceType);
            }
            else if (candidate is TypeFilterAttribute typeFilter && seen.Add(typeFilter.ImplementationType))
            {
                types.Add(typeFilter.ImplementationType);
            }
        }

        foreach (object metadataItem in CollectCandidateAuthMetadata(routeEndpoint, methodInfo, controllerType))
        {
            AddObjectAndWrappedFilterType(metadataItem);
        }

        if (cad?.FilterDescriptors is not null)
        {
            foreach (FilterDescriptor descriptor in cad.FilterDescriptors)
            {
                AddObjectAndWrappedFilterType(descriptor.Filter);
            }
        }

        return types;
    }

    private static bool TryMatchRecognizedTypeHierarchy(
        Type candidateType,
        ISet<string> recognizedNames,
        out string? matchedName)
    {
        Type? current = candidateType;
        while (current is not null && current != typeof(object) && current != typeof(Attribute))
        {
            if (TryMatchSingleRecognizedType(current, recognizedNames, out matchedName))
            {
                return true;
            }

            current = current.BaseType;
        }

        foreach (Type iface in candidateType.GetInterfaces())
        {
            if (TryMatchSingleRecognizedType(iface, recognizedNames, out matchedName))
            {
                return true;
            }
        }

        matchedName = null;
        return false;
    }

    private static bool TryMatchSingleRecognizedType(
        Type candidateType,
        ISet<string> recognizedNames,
        out string? matchedName)
    {
        string shortName = candidateType.Name;
        int genericTick = shortName.IndexOf('`');
        if (genericTick > 0)
        {
            shortName = shortName[..genericTick];
        }

        string? fullName = candidateType.FullName;
        string strippedAttr = StripAttributeSuffix(shortName);

        foreach (string configured in recognizedNames)
        {
            if (string.IsNullOrWhiteSpace(configured))
            {
                continue;
            }

            string trimmed = configured.Trim();
            string configuredStripped = StripAttributeSuffix(trimmed);

            if (string.Equals(shortName, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(strippedAttr, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(strippedAttr, configuredStripped, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(fullName) && string.Equals(fullName, trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                matchedName = shortName;
                return true;
            }
        }

        matchedName = null;
        return false;
    }

    private static string StripAttributeSuffix(string name)
    {
        const string suffix = "Attribute";
        return name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && name.Length > suffix.Length
            ? name[..^suffix.Length]
            : name;
    }

    private static List<MPermissionRequirementDescriptor> ExtractMuonroiPermissions(
        RouteEndpoint routeEndpoint,
        string httpMethod,
        ControllerActionDescriptor? cad,
        MethodInfo? methodInfo,
        Type? controllerType)
    {
        List<object> candidateAttributes = [.. routeEndpoint.Metadata];
        if (controllerType is not null)
        {
            foreach (object attr in controllerType.GetCustomAttributes(inherit: true))
            {
                if (!candidateAttributes.Contains(attr))
                {
                    candidateAttributes.Add(attr);
                }
            }
        }

        if (methodInfo is not null)
        {
            foreach (object attr in methodInfo.GetCustomAttributes(inherit: true))
            {
                if (!candidateAttributes.Contains(attr))
                {
                    candidateAttributes.Add(attr);
                }
            }
        }

        List<MPermissionRequirementDescriptor> permissions = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (object metadataItem in candidateAttributes)
        {
            Type attrType = metadataItem.GetType();

            if (InheritsOrImplementsTypeName(attrType, "AuthorizePermissionAttribute"))
            {
                if (GetStringPropertyValue(metadataItem, "PermissionKey") is string permissionKey)
                {
                    string dedupKey = $"AuthorizePermissionAttribute:{permissionKey}";
                    if (seen.Add(dedupKey))
                    {
                        permissions.Add(new MPermissionRequirementDescriptor
                        {
                            PermissionName = permissionKey,
                            BitmaskValue = 0,
                            SourceAttribute = "AuthorizePermissionAttribute"
                        });
                    }
                }

                continue;
            }

            if (InheritsOrImplementsTypeName(attrType, "GenericCrudPermissionAttribute"))
            {
                bool skipPermissionCheck = GetBoolPropertyValue(metadataItem, "SkipPermissionCheck") == true;
                if (!skipPermissionCheck)
                {
                    string? resolved = ResolveGenericCrudPermission(metadataItem, httpMethod, cad, controllerType);
                    if (!string.IsNullOrWhiteSpace(resolved))
                    {
                        string dedupKey = $"GenericCrudPermissionAttribute:{resolved}";
                        if (seen.Add(dedupKey))
                        {
                            permissions.Add(new MPermissionRequirementDescriptor
                            {
                                PermissionName = resolved,
                                BitmaskValue = 0,
                                SourceAttribute = "GenericCrudPermissionAttribute"
                            });
                        }
                    }
                }

                continue;
            }

            Type? genericPermAttrType = FindClosedGenericBaseTypeByName(attrType, "PermissionAttribute`1");
            if (genericPermAttrType is not null)
            {
                PropertyInfo? reqProp = genericPermAttrType.GetProperty(
                    "RequiredPermission",
                    BindingFlags.Public | BindingFlags.Instance);
                object? enumObj = reqProp?.GetValue(metadataItem);
                if (enumObj is Enum enumVal)
                {
                    string permName = enumVal.ToString();
                    long bitmask = Convert.ToInt64(enumVal, CultureInfo.InvariantCulture);
                    string dedupKey = $"PermissionAttribute:{permName}:{bitmask}";
                    if (seen.Add(dedupKey))
                    {
                        permissions.Add(new MPermissionRequirementDescriptor
                        {
                            PermissionName = permName,
                            BitmaskValue = bitmask,
                            SourceAttribute = "PermissionAttribute"
                        });
                    }
                }
            }
        }

        return permissions;
    }

    private static string? ResolveGenericCrudPermission(
        object crudPerm,
        string httpMethod,
        ControllerActionDescriptor? cad,
        Type? controllerType)
    {
        string operation = httpMethod switch
        {
            "GET" => "View",
            "POST" => "Create",
            "PUT" or "PATCH" => "Update",
            "DELETE" => "Delete",
            _ => "View"
        };

        string? explicitPerm = operation switch
        {
            "View" => GetStringPropertyValue(crudPerm, "ReadPermission"),
            "Create" => GetStringPropertyValue(crudPerm, "CreatePermission"),
            "Update" => GetStringPropertyValue(crudPerm, "UpdatePermission"),
            "Delete" => GetStringPropertyValue(crudPerm, "DeletePermission"),
            _ => null
        };

        if (!string.IsNullOrWhiteSpace(explicitPerm))
        {
            return explicitPerm;
        }

        string? entityName = FindGenericControllerEntityType(controllerType)?.Name;
        string rawPrefix = GetStringPropertyValue(crudPerm, "PermissionPrefix")
            ?? entityName?.Replace("Entity", string.Empty, StringComparison.Ordinal)
            ?? cad?.ControllerName
            ?? "Resource";

        return $"{rawPrefix}.{operation}";
    }

    private static (MMediatorAuthMetadata? Metadata, IReadOnlyList<Type> DiscoveredRequestTypes) ExtractLayer3Mediator(
        Type? requestBodyType,
        Type? controllerType,
        MethodInfo? actionMethod,
        string? actionName,
        ILogger<ApiAnatomyScanner> logger)
    {
        List<Type> discoveredRequestTypes = [];
        Type? mediatorRequestType = null;

        if (requestBodyType is not null && IsMediatorRequestType(requestBodyType))
        {
            mediatorRequestType = requestBodyType;
            discoveredRequestTypes.Add(requestBodyType);
        }

        // Inspect action IL (including async MoveNext) for constructed/dispatched IRequest<T> Query/Command types
        // across assembly boundaries (e.g. Controller in *.Api calling new SearchPortsQuery(...) in *.Application).
        if (actionMethod is not null)
        {
            HashSet<Type> referencedTypes = CollectTypesReferencedByMethod(actionMethod, logger);
            foreach (Type candidate in referencedTypes)
            {
                if (IsConcreteMediatorRequestType(candidate) && !discoveredRequestTypes.Contains(candidate))
                {
                    discoveredRequestTypes.Add(candidate);
                }
            }
        }

        if (mediatorRequestType is null && controllerType is not null)
        {
            mediatorRequestType = CorrelateMediatorRequestInAssembly(
                controllerType,
                actionMethod,
                requestBodyType,
                actionName,
                logger);
            if (mediatorRequestType is not null && !discoveredRequestTypes.Contains(mediatorRequestType))
            {
                discoveredRequestTypes.Insert(0, mediatorRequestType);
            }
        }

        if (mediatorRequestType is null && discoveredRequestTypes.Count > 0)
        {
            mediatorRequestType = discoveredRequestTypes[0];
        }

        if (mediatorRequestType is null)
        {
            return (null, discoveredRequestTypes);
        }

        Type? requestIface = FindClosedGenericInterfaceByName(mediatorRequestType, "IRequest`1");
        Type? mediatorResponseType = requestIface?.GetGenericArguments().FirstOrDefault();
        string? responseTypeName = mediatorResponseType is not null
            && !string.Equals(mediatorResponseType.Name, "Unit", StringComparison.Ordinal)
                ? mediatorResponseType.FullName
                : null;

        object[] mAuthAttrs = mediatorRequestType
            .GetCustomAttributes(inherit: true)
            .Where(static attr => InheritsOrImplementsTypeName(attr.GetType(), "MAuthorizeAttribute"))
            .ToArray();

        List<string> roles = [];
        List<string> permissions = [];
        string? policy = null;

        foreach (object attr in mAuthAttrs)
        {
            string? rawRoles = GetStringPropertyValue(attr, "Roles");
            if (!string.IsNullOrWhiteSpace(rawRoles))
            {
                foreach (string r in rawRoles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!roles.Contains(r, StringComparer.OrdinalIgnoreCase))
                    {
                        roles.Add(r);
                    }
                }
            }

            string? rawPermissions = GetStringPropertyValue(attr, "Permissions");
            if (!string.IsNullOrWhiteSpace(rawPermissions))
            {
                foreach (string p in rawPermissions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!permissions.Contains(p, StringComparer.OrdinalIgnoreCase))
                    {
                        permissions.Add(p);
                    }
                }
            }

            if (policy is null
                && GetStringPropertyValue(attr, "Policy") is string pol
                && !string.IsNullOrWhiteSpace(pol))
            {
                policy = pol;
            }
        }

        bool implementsTenantRequest = FindClosedGenericInterfaceByName(mediatorRequestType, "IMTenantRequest`1") is not null
            || mediatorRequestType.GetInterfaces().Any(static i => string.Equals(i.Name, "IMTenantRequest", StringComparison.Ordinal));

        MMediatorAuthMetadata metadata = new()
        {
            RequestTypeName = mediatorRequestType.FullName ?? mediatorRequestType.Name,
            ResponseTypeName = responseTypeName,
            HasMAuthorize = mAuthAttrs.Length > 0,
            Roles = roles,
            Permissions = permissions,
            Policy = policy,
            ImplementsTenantRequest = implementsTenantRequest
        };

        return (metadata, discoveredRequestTypes);
    }

    private static bool IsMediatorRequestType(Type type)
    {
        if (FindClosedGenericInterfaceByName(type, "IRequest`1") is not null)
        {
            return true;
        }

        return type.GetInterfaces().Any(static i =>
            string.Equals(i.Name, "IRequest", StringComparison.Ordinal)
            || string.Equals(i.Name, "IBaseRequest", StringComparison.Ordinal)
            || i.Name.StartsWith("IMCommand", StringComparison.Ordinal)
            || i.Name.StartsWith("IMQuery", StringComparison.Ordinal));
    }

    private static bool IsConcreteMediatorRequestType(Type type)
    {
        return type.IsClass
            && !type.IsAbstract
            && !type.IsInterface
            && !type.IsGenericTypeDefinition
            && !type.IsGenericType
            && IsMediatorRequestType(type);
    }

    private static Type? CorrelateMediatorRequestInAssembly(
        Type controllerType,
        MethodInfo? actionMethod,
        Type? requestBodyType,
        string? actionName,
        ILogger<ApiAnatomyScanner> logger)
    {
        try
        {
            Assembly searchAssembly = actionMethod?.DeclaringType is Type declaringType
                && declaringType.Assembly != controllerType.Assembly
                ? declaringType.Assembly
                : controllerType.Assembly;

            bool hasSameNameOverloads = false;
            if (actionMethod is not null)
            {
                int matchingPublicMethods = controllerType
                    .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .Count(m => string.Equals(m.Name, actionMethod.Name, StringComparison.OrdinalIgnoreCase)
                        || (!string.IsNullOrWhiteSpace(actionName)
                            && string.Equals(m.Name, actionName, StringComparison.OrdinalIgnoreCase)));
                hasSameNameOverloads = matchingPublicMethods > 1;
            }

            bool isInheritedMethod = actionMethod?.DeclaringType is Type actionDeclaringType
                && actionDeclaringType != controllerType;
            bool requiresReferenceVerification = actionMethod is not null
                && (hasSameNameOverloads || isInheritedMethod);

            HashSet<string> candidateTypeNames = new(StringComparer.OrdinalIgnoreCase);
            string controllerStem = StripSuffix(controllerType.Name, "Controller");
            string singularControllerStem = Singularize(controllerStem);

            if (!string.IsNullOrWhiteSpace(actionName))
            {
                string cleanAction = StripSuffix(actionName, "Async");
                candidateTypeNames.Add($"{cleanAction}Command");
                candidateTypeNames.Add($"{cleanAction}Query");
                candidateTypeNames.Add($"{cleanAction}Request");
                candidateTypeNames.Add($"{cleanAction}{singularControllerStem}Command");
                candidateTypeNames.Add($"{cleanAction}{singularControllerStem}Query");
                candidateTypeNames.Add($"{singularControllerStem}{cleanAction}Command");
                candidateTypeNames.Add($"{singularControllerStem}{cleanAction}Query");
            }

            if (requestBodyType is not null)
            {
                string bodyStem = StripKnownDtoAffixes(requestBodyType.Name);
                if (!string.IsNullOrWhiteSpace(bodyStem))
                {
                    candidateTypeNames.Add($"{bodyStem}Command");
                    candidateTypeNames.Add($"Create{bodyStem}Command");
                    candidateTypeNames.Add($"Update{bodyStem}Command");
                }

                string dtoReplaced = StripSuffix(StripSuffix(requestBodyType.Name, "Dto"), "Request");
                if (!string.IsNullOrWhiteSpace(dtoReplaced))
                {
                    candidateTypeNames.Add($"{dtoReplaced}Command");
                    candidateTypeNames.Add($"{dtoReplaced}Query");
                }
            }

            if (candidateTypeNames.Count == 0)
            {
                return null;
            }

            HashSet<Type>? referencedTypes = null;

            foreach (TypeInfo definedType in searchAssembly.DefinedTypes)
            {
                if (definedType.IsAbstract || definedType.IsInterface)
                {
                    continue;
                }

                Type asType = definedType.AsType();
                if (!candidateTypeNames.Contains(asType.Name)
                    || FindClosedGenericInterfaceByName(asType, "IRequest`1") is null)
                {
                    continue;
                }

                if (requiresReferenceVerification && actionMethod is not null)
                {
                    referencedTypes ??= CollectTypesReferencedByMethod(actionMethod, logger);
                    if (!IsCandidateReferencedByMethod(asType, referencedTypes))
                    {
                        continue;
                    }
                }

                return asType;
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Failed correlating Mediator request for {Controller}.{Action}: {Message}",
                controllerType.FullName,
                actionName,
                ex.Message);
        }

        return null;
    }

    private static bool IsCandidateReferencedByMethod(Type candidateType, HashSet<Type> referencedTypes)
    {
        if (referencedTypes.Contains(candidateType))
        {
            return true;
        }

        if (candidateType.IsGenericType)
        {
            Type genericDef = candidateType.GetGenericTypeDefinition();
            if (referencedTypes.Contains(genericDef))
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<Type> CollectTypesReferencedByMethod(
        MethodInfo actionMethod,
        ILogger<ApiAnatomyScanner> logger)
    {
        HashSet<Type> referencedTypes = [];

        AddTypeAndGenericArguments(actionMethod.ReturnType, referencedTypes, depth: 0);
        foreach (ParameterInfo parameter in actionMethod.GetParameters())
        {
            AddTypeAndGenericArguments(parameter.ParameterType, referencedTypes, depth: 0);
        }

        CollectMethodBodyReferencedTypes(actionMethod, referencedTypes, logger);

        AsyncStateMachineAttribute? asyncAttr = actionMethod.GetCustomAttribute<AsyncStateMachineAttribute>();
        if (asyncAttr?.StateMachineType is Type stateMachineType)
        {
            Type effectiveStateMachineType = stateMachineType;
            if (stateMachineType.IsGenericTypeDefinition
                && actionMethod.DeclaringType is { IsGenericType: true } declaringGenericType)
            {
                Type[] declaringArgs = declaringGenericType.GetGenericArguments();
                if (declaringArgs.Length == stateMachineType.GetGenericArguments().Length)
                {
                    try
                    {
                        effectiveStateMachineType = stateMachineType.MakeGenericType(declaringArgs);
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(
                            ex,
                            "[ApiAnatomyScanner] Could not close generic state machine type {StateMachineType}: {Message}",
                            stateMachineType.FullName,
                            ex.Message);
                    }
                }
            }

            try
            {
                foreach (FieldInfo field in effectiveStateMachineType.GetFields(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
                {
                    AddTypeAndGenericArguments(field.FieldType, referencedTypes, depth: 0);
                }

                MethodInfo? moveNextMethod = effectiveStateMachineType.GetMethod(
                    "MoveNext",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (moveNextMethod is not null)
                {
                    CollectMethodBodyReferencedTypes(moveNextMethod, referencedTypes, logger);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[ApiAnatomyScanner] Failed inspecting async state machine {StateMachineType} for {Method}: {Message}",
                    effectiveStateMachineType.FullName,
                    actionMethod.Name,
                    ex.Message);
            }
        }

        return referencedTypes;
    }

    private static void CollectMethodBodyReferencedTypes(
        MethodBase method,
        HashSet<Type> referencedTypes,
        ILogger<ApiAnatomyScanner> logger)
    {
        MethodBody? body;
        try
        {
            body = method.GetMethodBody();
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Could not read method body for {DeclaringType}.{Method}: {Message}",
                method.DeclaringType?.FullName,
                method.Name,
                ex.Message);
            return;
        }

        if (body is null)
        {
            return;
        }

        foreach (LocalVariableInfo localVar in body.LocalVariables)
        {
            AddTypeAndGenericArguments(localVar.LocalType, referencedTypes, depth: 0);
        }

        byte[]? il = body.GetILAsByteArray();
        if (il is null || il.Length == 0)
        {
            return;
        }

        Module module = method.Module;
        Type[]? genericTypeArgs = method.DeclaringType is { IsGenericType: true } declaringType
            ? declaringType.GetGenericArguments()
            : null;
        Type[]? genericMethodArgs = method is MethodInfo mi && mi.IsGenericMethod
            ? mi.GetGenericArguments()
            : null;

        (OpCode[] singleByte, OpCode[] multiByte) = IlOpCodeTables;
        int offset = 0;

        while (offset < il.Length)
        {
            byte opcodeByte = il[offset++];
            OpCode opCode;
            if (opcodeByte == 0xFE)
            {
                if (offset >= il.Length)
                {
                    break;
                }

                opCode = multiByte[il[offset++]];
            }
            else
            {
                opCode = singleByte[opcodeByte];
            }

            if (opCode.Size == 0)
            {
                break;
            }

            switch (opCode.OperandType)
            {
                case OperandType.InlineNone:
                    break;

                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    offset += 1;
                    break;

                case OperandType.InlineVar:
                    offset += 2;
                    break;

                case OperandType.InlineBrTarget:
                case OperandType.InlineI:
                case OperandType.InlineSig:
                case OperandType.InlineString:
                case OperandType.ShortInlineR:
                    offset += 4;
                    break;

                case OperandType.InlineI8:
                case OperandType.InlineR:
                    offset += 8;
                    break;

                case OperandType.InlineSwitch:
                    if (offset + 4 > il.Length)
                    {
                        return;
                    }

                    int switchCount = BitConverter.ToInt32(il, offset);
                    offset += 4;
                    if (switchCount < 0 || offset > il.Length - (long)switchCount * 4)
                    {
                        return;
                    }

                    offset += switchCount * 4;
                    break;

                case OperandType.InlineType:
                    if (offset + 4 > il.Length)
                    {
                        return;
                    }

                    int typeToken = BitConverter.ToInt32(il, offset);
                    offset += 4;
                    TryResolveIlTypeToken(module, typeToken, genericTypeArgs, genericMethodArgs, referencedTypes, logger);
                    break;

                case OperandType.InlineMethod:
                case OperandType.InlineField:
                    if (offset + 4 > il.Length)
                    {
                        return;
                    }

                    int memberToken = BitConverter.ToInt32(il, offset);
                    offset += 4;
                    TryResolveIlMemberToken(module, memberToken, genericTypeArgs, genericMethodArgs, referencedTypes, logger);
                    break;

                case OperandType.InlineTok:
                    if (offset + 4 > il.Length)
                    {
                        return;
                    }

                    int anyToken = BitConverter.ToInt32(il, offset);
                    offset += 4;
                    int tableId = (anyToken >> 24) & 0xFF;
                    if (tableId is 0x01 or 0x02 or 0x1B)
                    {
                        TryResolveIlTypeToken(module, anyToken, genericTypeArgs, genericMethodArgs, referencedTypes, logger);
                    }
                    else if (tableId is 0x04 or 0x06 or 0x0A or 0x2B)
                    {
                        TryResolveIlMemberToken(module, anyToken, genericTypeArgs, genericMethodArgs, referencedTypes, logger);
                    }
                    break;

                default:
                    return;
            }
        }
    }

    private static void TryResolveIlTypeToken(
        Module module,
        int metadataToken,
        Type[]? genericTypeArgs,
        Type[]? genericMethodArgs,
        HashSet<Type> referencedTypes,
        ILogger<ApiAnatomyScanner> logger)
    {
        try
        {
            Type resolvedType = module.ResolveType(metadataToken, genericTypeArgs, genericMethodArgs);
            AddTypeAndGenericArguments(resolvedType, referencedTypes, depth: 0);
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Could not resolve IL type token 0x{Token:X8}: {Message}",
                metadataToken,
                ex.Message);
        }
    }

    private static void TryResolveIlMemberToken(
        Module module,
        int metadataToken,
        Type[]? genericTypeArgs,
        Type[]? genericMethodArgs,
        HashSet<Type> referencedTypes,
        ILogger<ApiAnatomyScanner> logger)
    {
        try
        {
            MemberInfo? member = module.ResolveMember(metadataToken, genericTypeArgs, genericMethodArgs);
            if (member is null)
            {
                return;
            }

            if (member.DeclaringType is Type declaringType)
            {
                AddTypeAndGenericArguments(declaringType, referencedTypes, depth: 0);
            }

            if (member is FieldInfo fieldInfo)
            {
                AddTypeAndGenericArguments(fieldInfo.FieldType, referencedTypes, depth: 0);
            }
            else if (member is MethodBase methodBase)
            {
                foreach (ParameterInfo parameter in methodBase.GetParameters())
                {
                    AddTypeAndGenericArguments(parameter.ParameterType, referencedTypes, depth: 0);
                }

                if (methodBase is MethodInfo methodInfo)
                {
                    AddTypeAndGenericArguments(methodInfo.ReturnType, referencedTypes, depth: 0);
                    if (methodInfo.IsGenericMethod)
                    {
                        foreach (Type genericArg in methodInfo.GetGenericArguments())
                        {
                            AddTypeAndGenericArguments(genericArg, referencedTypes, depth: 0);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Could not resolve IL member token 0x{Token:X8}: {Message}",
                metadataToken,
                ex.Message);
        }
    }

    private static void AddTypeAndGenericArguments(Type? type, HashSet<Type> referencedTypes, int depth)
    {
        if (type is null || depth > 4)
        {
            return;
        }

        referencedTypes.Add(type);

        if (type.IsByRef || type.IsArray || type.IsPointer)
        {
            AddTypeAndGenericArguments(type.GetElementType(), referencedTypes, depth + 1);
            return;
        }

        if (type.IsGenericType)
        {
            referencedTypes.Add(type.GetGenericTypeDefinition());
            foreach (Type genericArg in type.GetGenericArguments())
            {
                AddTypeAndGenericArguments(genericArg, referencedTypes, depth + 1);
            }
        }
    }

    private static (OpCode[] SingleByte, OpCode[] MultiByte) BuildIlOpCodeTables()
    {
        OpCode[] singleByte = new OpCode[256];
        OpCode[] multiByte = new OpCode[256];

        foreach (FieldInfo field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode opCode)
            {
                continue;
            }

            ushort value = unchecked((ushort)opCode.Value);
            if (value < 0x100)
            {
                singleByte[value] = opCode;
            }
            else if ((value & 0xFF00) == 0xFE00)
            {
                multiByte[value & 0xFF] = opCode;
            }
        }

        return (singleByte, multiByte);
    }

    private static MValidationAndStorageMetadata ExtractLayer4ValidationAndStorage(
        IServiceProvider scopedProvider,
        Type? requestBodyType,
        Type? unwrappedResponseType,
        Type? controllerType,
        MethodInfo? actionMethod,
        List<(ParameterInfo Param, MApiParameterDescriptor Descriptor)> parameterPairs,
        IReadOnlyList<MApiParameterDescriptor> allParameters,
        IReadOnlyList<Type> mediatorRequestTypes,
        List<EfEntityModelEntry> efEntities,
        ILogger<ApiAnatomyScanner> logger)
    {
        Dictionary<string, MFieldConstraintDescriptor> constraintsByPath = new(StringComparer.OrdinalIgnoreCase);
        string? validatorTypeName = null;
        Type? openValidatorInterface = null;

        if (requestBodyType is not null && IsComplexDtoType(requestBodyType))
        {
            PopulateDtoPropertyConstraints(requestBodyType, constraintsByPath);
            WhiteboxIlConstraintExtractor.MergeWhiteboxCodeConstraints(
                requestBodyType,
                controllerType,
                constraintsByPath,
                logger);

            try
            {
                openValidatorInterface = ResolveFluentValidatorOpenGenericType(logger);
                if (openValidatorInterface is not null)
                {
                    Type validatorServiceType = openValidatorInterface.MakeGenericType(requestBodyType);
                    object? validator = scopedProvider.GetService(validatorServiceType);
                    if (validator is not null)
                    {
                        validatorTypeName = validator.GetType().FullName;
                        MergeFluentValidationConstraints(validator, requestBodyType, constraintsByPath);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "[ApiAnatomyScanner] Failed resolving IValidator<{RequestType}>: {Message}",
                    requestBodyType.FullName,
                    ex.Message);
            }
        }

        // Resolve FluentValidation IValidator<TRequest> for MediatR queries/commands constructed inside the action
        // (supports DeferValidationToMediatorPipeline where controller binds query/body params and dispatches a Query/Command).
        if (mediatorRequestTypes.Count > 0)
        {
            openValidatorInterface ??= ResolveFluentValidatorOpenGenericType(logger);
            if (openValidatorInterface is not null)
            {
                HashSet<string>? allowedQueryParamNames = requestBodyType is null
                    ? new HashSet<string>(
                        allParameters
                            .Where(static p => string.Equals(p.Source, "Query", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(p.Source, "Route", StringComparison.OrdinalIgnoreCase))
                            .Select(static p => p.Name),
                        StringComparer.OrdinalIgnoreCase)
                    : null;

                foreach (Type mediatorReqType in mediatorRequestTypes)
                {
                    if (mediatorReqType == requestBodyType)
                    {
                        continue;
                    }

                    try
                    {
                        Type validatorServiceType = openValidatorInterface.MakeGenericType(mediatorReqType);
                        object? mediatorValidator = scopedProvider.GetService(validatorServiceType);
                        if (mediatorValidator is null)
                        {
                            continue;
                        }

                        validatorTypeName ??= mediatorValidator.GetType().FullName;
                        MergeFluentValidationConstraints(
                            mediatorValidator,
                            mediatorReqType,
                            constraintsByPath,
                            allowedPropertyNames: allowedQueryParamNames);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(
                            ex,
                            "[ApiAnatomyScanner] Failed resolving MediatR pipeline IValidator<{RequestType}>: {Message}",
                            mediatorReqType.FullName,
                            ex.Message);
                    }
                }
            }
        }

        foreach ((ParameterInfo paramInfo, MApiParameterDescriptor paramDesc) in parameterPairs)
        {
            if (!string.Equals(paramDesc.Source, "Query", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (IsComplexDtoType(paramInfo.ParameterType))
            {
                PopulateDtoPropertyConstraints(paramInfo.ParameterType, constraintsByPath);
                openValidatorInterface ??= ResolveFluentValidatorOpenGenericType(logger);
                if (openValidatorInterface is not null)
                {
                    try
                    {
                        Type queryValidatorType = openValidatorInterface.MakeGenericType(paramInfo.ParameterType);
                        object? queryValidator = scopedProvider.GetService(queryValidatorType);
                        if (queryValidator is not null)
                        {
                            validatorTypeName ??= queryValidator.GetType().FullName;
                            MergeFluentValidationConstraints(queryValidator, paramInfo.ParameterType, constraintsByPath);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(
                            ex,
                            "[ApiAnatomyScanner] Failed resolving [FromQuery] IValidator<{QueryType}>: {Message}",
                            paramInfo.ParameterType.FullName,
                            ex.Message);
                    }
                }

                continue;
            }

            MFieldConstraintDescriptor? queryConstraint = ExtractParameterDataAnnotationConstraint(paramInfo, paramDesc);
            if (queryConstraint is not null && !constraintsByPath.ContainsKey(queryConstraint.FieldPath))
            {
                constraintsByPath[queryConstraint.FieldPath] = queryConstraint;
            }
        }

        WhiteboxIlConstraintExtractor.MergeWhiteboxActionParameterConstraints(
            actionMethod,
            allParameters,
            constraintsByPath,
            logger);

        EfEntityModelEntry? matchedEntity = CorrelateEfEntity(
            requestBodyType,
            unwrappedResponseType,
            controllerType,
            efEntities);

        HashSet<string> sensitiveProps = new(StringComparer.OrdinalIgnoreCase);
        CollectSensitivePropertyNames(requestBodyType, sensitiveProps);
        CollectSensitivePropertyNames(unwrappedResponseType, sensitiveProps);
        CollectSensitivePropertyNames(matchedEntity?.ClrType, sensitiveProps);

        return new MValidationAndStorageMetadata
        {
            ValidatorTypeName = validatorTypeName,
            MappedEntityTypeName = matchedEntity?.ClrType.FullName,
            EntityIsTenantScoped = matchedEntity?.IsTenantScoped ?? false,
            FieldConstraints = constraintsByPath.Values
                .OrderBy(static f => f.FieldPath, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            DbColumnConstraints = matchedEntity?.Columns ?? [],
            SensitivePropertyNames = sensitiveProps
                .OrderBy(static s => s, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };
    }

    private static void PopulateDtoPropertyConstraints(
        Type dtoType,
        Dictionary<string, MFieldConstraintDescriptor> constraintsByPath)
    {
        NullabilityInfoContext nullabilityCtx = new();

        foreach (PropertyInfo prop in dtoType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            // Skip base MEntity infrastructure properties when someone binds an MEntity directly unless decorated
            if (prop.DeclaringType is not null
                && MatchesTypeName(prop.DeclaringType, "MEntity")
                && string.Equals(prop.Name, "DomainEvents", StringComparison.Ordinal))
            {
                continue;
            }

            if (!prop.CanWrite)
            {
                continue;
            }

            Type propType = prop.PropertyType;
            Type underlying = Nullable.GetUnderlyingType(propType) ?? propType;

            MFieldConstraintDescriptor field = new()
            {
                FieldPath = prop.Name,
                TypeName = underlying.FullName ?? underlying.Name,
                IsSensitive = HasAttributeByName(prop, "MTraceSensitiveAttribute")
            };

            // Inspect DataAnnotations
            NullabilityInfo propNullInfo = nullabilityCtx.Create(prop);
            field.IsNullable = Nullable.GetUnderlyingType(prop.PropertyType) is not null
                || propNullInfo.WriteState == NullabilityState.Nullable;

            RequiredAttribute? reqAttr = prop.GetCustomAttribute<RequiredAttribute>(inherit: true);
            if (reqAttr is not null)
            {
                field.IsNotNull = true;
                if (!reqAttr.AllowEmptyStrings)
                {
                    field.IsNotEmpty = true;
                }
            }
            else if (prop.IsDefined(typeof(RequiredMemberAttribute), inherit: true))
            {
                if (propNullInfo.WriteState == NullabilityState.NotNull)
                {
                    field.IsNotNull = true;
                }
            }

            MaxLengthAttribute? maxLenAttr = prop.GetCustomAttribute<MaxLengthAttribute>(inherit: true);
            if (maxLenAttr is { Length: > 0 })
            {
                field.MaxLength = MergeUpperInt(field.MaxLength, maxLenAttr.Length);
            }

            MinLengthAttribute? minLenAttr = prop.GetCustomAttribute<MinLengthAttribute>(inherit: true);
            if (minLenAttr is { Length: >= 0 })
            {
                field.MinLength = MergeLowerInt(field.MinLength, minLenAttr.Length);
                if (minLenAttr.Length > 0)
                {
                    field.IsNotEmpty = true;
                }
            }

            StringLengthAttribute? strLenAttr = prop.GetCustomAttribute<StringLengthAttribute>(inherit: true);
            if (strLenAttr is not null)
            {
                if (strLenAttr.MaximumLength > 0)
                {
                    field.MaxLength = MergeUpperInt(field.MaxLength, strLenAttr.MaximumLength);
                }

                if (strLenAttr.MinimumLength > 0)
                {
                    field.MinLength = MergeLowerInt(field.MinLength, strLenAttr.MinimumLength);
                    field.IsNotEmpty = true;
                }
            }

            RangeAttribute? rangeAttr = prop.GetCustomAttribute<RangeAttribute>(inherit: true);
            if (rangeAttr is not null)
            {
                if (TryConvertToDecimal(rangeAttr.Minimum, out decimal minDec))
                {
                    field.GreaterThanOrEqual = MergeLowerDecimal(field.GreaterThanOrEqual, minDec);
                }

                if (TryConvertToDecimal(rangeAttr.Maximum, out decimal maxDec))
                {
                    field.LessThanOrEqual = MergeUpperDecimal(field.LessThanOrEqual, maxDec);
                }
            }

            RegularExpressionAttribute? regexAttr = prop.GetCustomAttribute<RegularExpressionAttribute>(inherit: true);
            if (regexAttr is not null && !string.IsNullOrWhiteSpace(regexAttr.Pattern))
            {
                field.RegexPattern = regexAttr.Pattern;
            }

            if (prop.IsDefined(typeof(EmailAddressAttribute), inherit: true))
            {
                field.IsEmail = true;
            }

            IReadOnlyList<string> propAllowedValues = ExtractAllowedValuesFromMember(prop, prop.PropertyType);
            if (propAllowedValues.Count > 0)
            {
                field.AllowedValues = MergeAllowedValues(field.AllowedValues, propAllowedValues);
            }

            constraintsByPath[field.FieldPath] = field;
        }
    }

    private static MFieldConstraintDescriptor? ExtractParameterDataAnnotationConstraint(
        ParameterInfo paramInfo,
        MApiParameterDescriptor paramDesc)
    {
        RangeAttribute? rangeAttr = paramInfo.GetCustomAttribute<RangeAttribute>(inherit: true);
        MaxLengthAttribute? maxLenAttr = paramInfo.GetCustomAttribute<MaxLengthAttribute>(inherit: true);
        MinLengthAttribute? minLenAttr = paramInfo.GetCustomAttribute<MinLengthAttribute>(inherit: true);
        StringLengthAttribute? strLenAttr = paramInfo.GetCustomAttribute<StringLengthAttribute>(inherit: true);
        RegularExpressionAttribute? regexAttr = paramInfo.GetCustomAttribute<RegularExpressionAttribute>(inherit: true);
        RequiredAttribute? reqAttr = paramInfo.GetCustomAttribute<RequiredAttribute>(inherit: true);
        IReadOnlyList<string> allowedValues = ExtractAllowedValuesFromMember(paramInfo, paramInfo.ParameterType);

        if (rangeAttr is null
            && maxLenAttr is null
            && minLenAttr is null
            && strLenAttr is null
            && regexAttr is null
            && reqAttr is null
            && allowedValues.Count == 0)
        {
            return null;
        }

        Type underlying = Nullable.GetUnderlyingType(paramInfo.ParameterType) ?? paramInfo.ParameterType;
        MFieldConstraintDescriptor descriptor = new()
        {
            FieldPath = paramDesc.Name,
            TypeName = underlying.FullName ?? underlying.Name,
            IsNotNull = reqAttr is not null,
            IsNotEmpty = reqAttr is { AllowEmptyStrings: false },
            IsSensitive = paramDesc.IsSensitive,
            AllowedValues = allowedValues
        };

        if (rangeAttr is not null)
        {
            if (TryConvertToDecimal(rangeAttr.Minimum, out decimal minDec))
            {
                descriptor.GreaterThanOrEqual = minDec;
            }

            if (TryConvertToDecimal(rangeAttr.Maximum, out decimal maxDec))
            {
                descriptor.LessThanOrEqual = maxDec;
            }
        }

        if (maxLenAttr is { Length: > 0 })
        {
            descriptor.MaxLength = maxLenAttr.Length;
        }

        if (minLenAttr is { Length: >= 0 })
        {
            descriptor.MinLength = minLenAttr.Length;
        }

        if (strLenAttr is not null)
        {
            if (strLenAttr.MaximumLength > 0)
            {
                descriptor.MaxLength = MergeUpperInt(descriptor.MaxLength, strLenAttr.MaximumLength);
            }

            if (strLenAttr.MinimumLength > 0)
            {
                descriptor.MinLength = MergeLowerInt(descriptor.MinLength, strLenAttr.MinimumLength);
            }
        }

        if (regexAttr is not null && !string.IsNullOrWhiteSpace(regexAttr.Pattern))
        {
            descriptor.RegexPattern = regexAttr.Pattern;
        }

        return descriptor;
    }

    private static Type? ResolveFluentValidatorOpenGenericType(ILogger<ApiAnatomyScanner> logger)
    {
        Type? cached = _fluentValidatorOpenGenericType;
        if (cached is not null)
        {
            return cached;
        }

        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic || IsFrameworkSystemAssembly(asm))
            {
                continue;
            }

            try
            {
                Type? candidate = asm.GetType("FluentValidation.IValidator`1", throwOnError: false);
                if (candidate is { IsInterface: true, IsGenericTypeDefinition: true })
                {
                    _fluentValidatorOpenGenericType = candidate;
                    return candidate;
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[ApiAnatomyScanner] Failed probing FluentValidation.IValidator<> in assembly {Assembly}.",
                    asm.FullName);
            }
        }

        return null;
    }

    private static void MergeFluentValidationConstraints(
        object validator,
        Type requestBodyType,
        Dictionary<string, MFieldConstraintDescriptor> constraintsByPath,
        HashSet<string>? allowedPropertyNames = null)
    {
        MethodInfo? createDescriptorMethod = validator.GetType().GetMethod(
            "CreateDescriptor",
            BindingFlags.Public | BindingFlags.Instance,
            binder: null,
            types: Type.EmptyTypes,
            modifiers: null);

        if (createDescriptorMethod is null)
        {
            Type? iValidatorIface = validator.GetType().GetInterfaces()
                .FirstOrDefault(static i => string.Equals(i.FullName, "FluentValidation.IValidator", StringComparison.Ordinal));
            createDescriptorMethod = iValidatorIface?.GetMethod(
                "CreateDescriptor",
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
        }

        object? descriptor = createDescriptorMethod?.Invoke(validator, null);
        if (descriptor is null)
        {
            return;
        }

        if (GetPropertyValue(descriptor, "Rules") is not System.Collections.IEnumerable rules)
        {
            return;
        }

        foreach (object? rule in rules)
        {
            if (rule is null)
            {
                continue;
            }

            string? propertyName = GetStringPropertyValue(rule, "PropertyName");
            if (string.IsNullOrWhiteSpace(propertyName))
            {
                continue;
            }

            if (allowedPropertyNames is not null
                && !allowedPropertyNames.Contains(propertyName)
                && !PaginationParamNames.Contains(propertyName))
            {
                continue;
            }

            if (!constraintsByPath.TryGetValue(propertyName, out MFieldConstraintDescriptor? field))
            {
                Type memberType = GetPropertyValue(rule, "TypeToValidate") as Type
                    ?? requestBodyType.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)?.PropertyType
                    ?? typeof(string);
                Type underlying = Nullable.GetUnderlyingType(memberType) ?? memberType;

                field = new MFieldConstraintDescriptor
                {
                    FieldPath = propertyName,
                    TypeName = underlying.FullName ?? underlying.Name
                };
                constraintsByPath[propertyName] = field;
            }

            if (GetPropertyValue(rule, "Components") is not System.Collections.IEnumerable components)
            {
                continue;
            }

            foreach (object? component in components)
            {
                if (component is null)
                {
                    continue;
                }

                object? propValidator = GetPropertyValue(component, "Validator");
                if (propValidator is not null)
                {
                    ApplyFluentPropertyValidator(propValidator, field);
                }
            }
        }

        // Workstream B-8: Inspect FluentValidation Must/MustAsync/Matches/When lambdas bound by RuleFor(x => x.Prop)
        // so code-only rules (string equality sets, numeric/date TryParse + bounds, [GeneratedRegex]) are captured
        // even when error middleware replaces all validation messages with a uniform string like "The request is invalid.".
        WhiteboxIlConstraintExtractor.MergeFluentValidationLambdaConstraints(
            validator,
            requestBodyType,
            constraintsByPath);
    }

    private static void ApplyFluentPropertyValidator(object propValidator, MFieldConstraintDescriptor field)
    {
        Type validatorType = propValidator.GetType();
        string? validatorName = GetStringPropertyValue(propValidator, "Name");

        if (InheritsOrImplementsTypeName(validatorType, "INotNullValidator")
            || InheritsOrImplementsTypeName(validatorType, "NotNullValidator")
            || string.Equals(validatorName, "NotNullValidator", StringComparison.OrdinalIgnoreCase))
        {
            field.IsNotNull = true;
        }

        if (InheritsOrImplementsTypeName(validatorType, "INotEmptyValidator")
            || InheritsOrImplementsTypeName(validatorType, "NotEmptyValidator")
            || string.Equals(validatorName, "NotEmptyValidator", StringComparison.OrdinalIgnoreCase))
        {
            field.IsNotNull = true;
            field.IsNotEmpty = true;
        }

        bool isLengthValidator = InheritsOrImplementsTypeName(validatorType, "ILengthValidator")
            || InheritsOrImplementsTypeName(validatorType, "LengthValidator")
            || InheritsOrImplementsTypeName(validatorType, "MaximumLengthValidator")
            || InheritsOrImplementsTypeName(validatorType, "MinimumLengthValidator")
            || InheritsOrImplementsTypeName(validatorType, "ExactLengthValidator");
        if (isLengthValidator)
        {
            int min = GetPropertyValue(propValidator, "Min") is int minVal ? minVal : 0;
            int max = GetPropertyValue(propValidator, "Max") is int maxVal ? maxVal : -1;
            bool isMinLengthValidator = InheritsOrImplementsTypeName(validatorType, "IMinimumLengthValidator")
                || InheritsOrImplementsTypeName(validatorType, "MinimumLengthValidator");

            if (min > 0 || isMinLengthValidator)
            {
                field.MinLength = MergeLowerInt(field.MinLength, min);
                if (min > 0)
                {
                    field.IsNotEmpty = true;
                }
            }

            if (max >= 0)
            {
                field.MaxLength = MergeUpperInt(field.MaxLength, max);
            }
        }

        bool isComparisonValidator = InheritsOrImplementsTypeName(validatorType, "IComparisonValidator")
            || InheritsOrImplementsTypeName(validatorType, "GreaterThanValidator")
            || InheritsOrImplementsTypeName(validatorType, "GreaterThanOrEqualValidator")
            || InheritsOrImplementsTypeName(validatorType, "LessThanValidator")
            || InheritsOrImplementsTypeName(validatorType, "LessThanOrEqualValidator");
        if (isComparisonValidator
            && TryConvertToDecimal(GetPropertyValue(propValidator, "ValueToCompare"), out decimal compDec))
        {
            string? comparisonName = GetPropertyValue(propValidator, "Comparison")?.ToString();
            switch (comparisonName)
            {
                case "GreaterThan":
                    field.GreaterThan = MergeLowerDecimal(field.GreaterThan, compDec);
                    break;
                case "GreaterThanOrEqual":
                    field.GreaterThanOrEqual = MergeLowerDecimal(field.GreaterThanOrEqual, compDec);
                    break;
                case "LessThan":
                    field.LessThan = MergeUpperDecimal(field.LessThan, compDec);
                    break;
                case "LessThanOrEqual":
                    field.LessThanOrEqual = MergeUpperDecimal(field.LessThanOrEqual, compDec);
                    break;
            }
        }

        bool isBetweenValidator = InheritsOrImplementsTypeName(validatorType, "IBetweenValidator")
            || InheritsOrImplementsTypeName(validatorType, "InclusiveBetweenValidator")
            || InheritsOrImplementsTypeName(validatorType, "ExclusiveBetweenValidator");
        if (isBetweenValidator)
        {
            bool isExclusive = string.Equals(validatorName, "ExclusiveBetweenValidator", StringComparison.OrdinalIgnoreCase)
                || InheritsOrImplementsTypeName(validatorType, "ExclusiveBetweenValidator");
            if (TryConvertToDecimal(GetPropertyValue(propValidator, "From"), out decimal fromDec))
            {
                if (isExclusive)
                {
                    field.GreaterThan = MergeLowerDecimal(field.GreaterThan, fromDec);
                }
                else
                {
                    field.GreaterThanOrEqual = MergeLowerDecimal(field.GreaterThanOrEqual, fromDec);
                }
            }

            if (TryConvertToDecimal(GetPropertyValue(propValidator, "To"), out decimal toDec))
            {
                if (isExclusive)
                {
                    field.LessThan = MergeUpperDecimal(field.LessThan, toDec);
                }
                else
                {
                    field.LessThanOrEqual = MergeUpperDecimal(field.LessThanOrEqual, toDec);
                }
            }
        }

        if ((InheritsOrImplementsTypeName(validatorType, "IRegularExpressionValidator")
            || InheritsOrImplementsTypeName(validatorType, "RegularExpressionValidator"))
            && GetStringPropertyValue(propValidator, "Expression") is string regexExpression
            && !string.IsNullOrWhiteSpace(regexExpression))
        {
            field.RegexPattern ??= regexExpression;
        }

        if (InheritsOrImplementsTypeName(validatorType, "IEmailValidator")
            || InheritsOrImplementsTypeName(validatorType, "EmailValidator")
            || InheritsOrImplementsTypeName(validatorType, "AspNetCoreCompatibleEmailValidator")
            || string.Equals(validatorName, "EmailValidator", StringComparison.OrdinalIgnoreCase)
            || string.Equals(validatorName, "AspNetCoreCompatibleEmailValidator", StringComparison.OrdinalIgnoreCase))
        {
            field.IsEmail = true;
        }

        if (InheritsOrImplementsTypeName(validatorType, "IStringEnumValidator")
            || InheritsOrImplementsTypeName(validatorType, "StringEnumValidator")
            || InheritsOrImplementsTypeName(validatorType, "IEnumValidator")
            || InheritsOrImplementsTypeName(validatorType, "EnumValidator"))
        {
            Type? enumType = GetPropertyValue(propValidator, "EnumType") as Type
                ?? validatorType.GetField("_enumType", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(propValidator) as Type;
            if (enumType is { IsEnum: true })
            {
                string[] names = Enum.GetNames(enumType);
                if (names.Length > 0)
                {
                    int maxNameLen = names.Max(static n => n.Length);
                    field.MaxLength = MergeUpperInt(field.MaxLength, maxNameLen);
                    field.IsNotNull = true;
                    field.IsNotEmpty = true;
                    field.AllowedValues = MergeAllowedValues(field.AllowedValues, names);
                }
            }
        }
    }

    private static IReadOnlyList<string> ExtractAllowedValuesFromMember(
        ICustomAttributeProvider attributeProvider,
        Type memberType)
    {
        List<string> values = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void AddValue(string? val)
        {
            if (!string.IsNullOrWhiteSpace(val) && seen.Add(val.Trim()))
            {
                values.Add(val.Trim());
            }
        }

        Type underlying = Nullable.GetUnderlyingType(memberType) ?? memberType;
        if (underlying.IsEnum)
        {
            foreach (string name in Enum.GetNames(underlying))
            {
                AddValue(name);
            }
        }

        foreach (object attr in attributeProvider.GetCustomAttributes(inherit: true))
        {
            if (attr is EnumDataTypeAttribute enumDataType && enumDataType.EnumType is { IsEnum: true })
            {
                foreach (string name in Enum.GetNames(enumDataType.EnumType))
                {
                    AddValue(name);
                }
            }
            else if (string.Equals(attr.GetType().Name, "AllowedValuesAttribute", StringComparison.Ordinal))
            {
                if (GetPropertyValue(attr, "Values") is Array arr)
                {
                    foreach (object? item in arr)
                    {
                        if (item is not null)
                        {
                            AddValue(Convert.ToString(item, CultureInfo.InvariantCulture));
                        }
                    }
                }
            }
        }

        return values;
    }

    private static IReadOnlyList<string> MergeAllowedValues(
        IReadOnlyList<string>? existing,
        IEnumerable<string> additions)
    {
        List<string> merged = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        if (existing is not null)
        {
            foreach (string item in existing)
            {
                if (!string.IsNullOrWhiteSpace(item) && seen.Add(item.Trim()))
                {
                    merged.Add(item.Trim());
                }
            }
        }

        foreach (string item in additions)
        {
            if (!string.IsNullOrWhiteSpace(item) && seen.Add(item.Trim()))
            {
                merged.Add(item.Trim());
            }
        }

        return merged;
    }

    private static List<EfEntityModelEntry> CollectEfCoreEntityModels(
        IServiceProvider scopedProvider,
        List<RouteEndpoint> routeEndpoints,
        ILogger<ApiAnatomyScanner> logger)
    {
        HashSet<Type> candidateContextTypes = [];

        RegisteredHostServiceCatalog? catalog = scopedProvider.GetService<RegisteredHostServiceCatalog>();
        if (catalog is not null)
        {
            foreach (Type ctxType in catalog.DbContextTypes)
            {
                candidateContextTypes.Add(ctxType);
            }
        }

        HashSet<Assembly> candidateAssemblies = [];
        if (Assembly.GetEntryAssembly() is Assembly entryAsm)
        {
            candidateAssemblies.Add(entryAsm);
        }

        foreach (RouteEndpoint ep in routeEndpoints)
        {
            ControllerActionDescriptor? cad = ep.Metadata.GetMetadata<ControllerActionDescriptor>();
            if (cad is not null)
            {
                candidateAssemblies.Add(cad.ControllerTypeInfo.Assembly);
            }
            else if (ep.Metadata.GetMetadata<MethodInfo>()?.DeclaringType?.Assembly is Assembly minApiAsm)
            {
                candidateAssemblies.Add(minApiAsm);
            }
        }

        foreach (Assembly loadedAsm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (loadedAsm.IsDynamic || IsFrameworkSystemAssembly(loadedAsm))
            {
                continue;
            }

            candidateAssemblies.Add(loadedAsm);
        }

        foreach (Assembly asm in candidateAssemblies)
        {
            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                logger.LogDebug(
                    ex,
                    "[ApiAnatomyScanner] Partial type load scanning DbContexts in {Assembly}: {Message}",
                    asm.FullName,
                    ex.Message);
                types = ex.Types.OfType<Type>().ToArray();
            }

            foreach (Type t in types)
            {
                if (!t.IsAbstract
                    && !t.IsGenericTypeDefinition
                    && typeof(DbContext).IsAssignableFrom(t)
                    && t != typeof(DbContext)
                    && !MatchesTypeName(t, "MDbContext")
                    && !MatchesTypeName(t, "MDbContextBase"))
                {
                    candidateContextTypes.Add(t);
                }
            }
        }

        List<DbContext> resolvedContexts = [];
        List<DbContext> ownedFallbackContexts = [];
        HashSet<Type> seenContextRuntimeTypes = [];
        HashSet<Type> failedRegisteredContextTypes = [];
        HashSet<Type> catalogContextTypes = catalog is not null
            ? [.. catalog.DbContextTypes]
            : [];

        void TryResolveContext(IServiceProvider provider, Type serviceType, bool trackFailures)
        {
            if (seenContextRuntimeTypes.Contains(serviceType))
            {
                return;
            }

            try
            {
                if (provider.GetService(serviceType) is DbContext ctx
                    && seenContextRuntimeTypes.Add(ctx.GetType()))
                {
                    resolvedContexts.Add(ctx);
                }
                else if (trackFailures && catalogContextTypes.Contains(serviceType))
                {
                    failedRegisteredContextTypes.Add(serviceType);
                }
            }
            catch (Exception ex)
            {
                if (trackFailures)
                {
                    failedRegisteredContextTypes.Add(serviceType);
                }

                logger.LogWarning(
                    ex,
                    "[ApiAnatomyScanner] Could not resolve DbContext {ContextType} during scan: {Message}",
                    serviceType.FullName,
                    ex.Message);
            }
        }

        foreach (Type ctxType in candidateContextTypes)
        {
            TryResolveContext(scopedProvider, ctxType, trackFailures: true);
        }

        foreach (Type mDbContextType in FindLoadedTypesByName("MDbContext", logger))
        {
            if (!mDbContextType.IsGenericTypeDefinition && typeof(DbContext).IsAssignableFrom(mDbContextType))
            {
                TryResolveContext(scopedProvider, mDbContextType, trackFailures: false);
            }
        }

        TryResolveContext(scopedProvider, typeof(DbContext), trackFailures: false);

        // Layer 1 (Multi-tenant scope bootstrap): If any registered DbContext failed to resolve in the
        // tenant-less scan scope (e.g., Tier-3 DB-per-tenant DbContext requiring a tenant context),
        // bootstrap a configured tenant into a child DI scope and retry resolving the missing DbContexts.
        IServiceScope? tenantScanScope = null;
        EventConsumerSecuritySimulationModule.BootstrappedTenantScope? bootstrappedTenant = null;
        try
        {
            List<Type> unresolvedRegistered = failedRegisteredContextTypes
                .Where(t => !seenContextRuntimeTypes.Contains(t))
                .ToList();

            if (unresolvedRegistered.Count > 0)
            {
                IServiceScopeFactory? scopeFactory = scopedProvider.GetService<IServiceScopeFactory>();
                SecurityHostServiceDescriptorSnapshot? descriptorSnapshot =
                    scopedProvider.GetService<SecurityHostServiceDescriptorSnapshot>();

                if (scopeFactory is not null)
                {
                    tenantScanScope = scopeFactory.CreateScope();
                    try
                    {
                        IConfiguration? scanConfig = tenantScanScope.ServiceProvider.GetService<IConfiguration>();
                        bootstrappedTenant = EventConsumerSecuritySimulationModule
                            .TryBootstrapTenantContextInScopeAsync(
                                tenantScanScope.ServiceProvider,
                                scanConfig,
                                preferredTenantIdentifier: null,
                                CancellationToken.None,
                                descriptorSnapshot?.Descriptors)
                            .GetAwaiter()
                            .GetResult();

                        if (bootstrappedTenant.IsBootstrapped)
                        {
                            logger.LogDebug(
                                "[ApiAnatomyScanner] Bootstrapped tenant '{TenantId}' via {Mechanism} for EF Core model scan.",
                                bootstrappedTenant.TenantIdentifier ?? bootstrappedTenant.TenantId,
                                bootstrappedTenant.Mechanism);

                            foreach (Type missingCtxType in unresolvedRegistered)
                            {
                                TryResolveContext(tenantScanScope.ServiceProvider, missingCtxType, trackFailures: false);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(
                            ex,
                            "[ApiAnatomyScanner] Tenant-bootstrapped DbContext resolution fallback encountered an error: {Message}",
                            ex.Message);
                    }
                }
            }

            // Layer 2 (Resilient read-only model-inspection fallback): For any registered DbContext that STILL
            // could not be resolved via DI (for example tenant connection factory throws outside full bus/request pipeline),
            // instantiate a temporary DbContext with read-only relational DbContextOptions purely to inspect dbContext.Model.
            // EF Core compiles IModel in-memory without opening a live database connection.
            List<Type> stillUnresolved = failedRegisteredContextTypes
                .Where(t => !seenContextRuntimeTypes.Contains(t))
                .ToList();

            if (stillUnresolved.Count > 0)
            {
                IServiceProvider fallbackProvider = tenantScanScope?.ServiceProvider ?? scopedProvider;
                SecurityContainerDatabaseMetadata? containerMetadata =
                    scopedProvider.GetService<SecurityContainerDatabaseMetadata>();

                foreach (Type missingCtxType in stillUnresolved)
                {
                    DbContext? fallbackCtx = TryCreateReadOnlyModelInspectionContext(
                        fallbackProvider,
                        missingCtxType,
                        containerMetadata,
                        logger);

                    if (fallbackCtx is not null && seenContextRuntimeTypes.Add(fallbackCtx.GetType()))
                    {
                        resolvedContexts.Add(fallbackCtx);
                        ownedFallbackContexts.Add(fallbackCtx);
                    }
                }
            }

            Dictionary<Type, EfEntityModelEntry> entitiesByClrType = [];
            foreach (DbContext dbContext in resolvedContexts)
            {
                try
                {
                    foreach (IEntityType entityType in dbContext.Model.GetEntityTypes())
                    {
                        Type clrType = entityType.ClrType;
                        if (entityType.IsOwned() || entitiesByClrType.ContainsKey(clrType))
                        {
                            continue;
                        }

                        StoreObjectIdentifier? tableId = StoreObjectIdentifier.Create(entityType, StoreObjectType.Table);
                        List<MDbColumnConstraintDescriptor> columns = [];

                        foreach (IProperty prop in entityType.GetProperties())
                        {
                            string columnName = (tableId.HasValue ? prop.GetColumnName(tableId.Value) : null)
                                ?? prop.GetColumnName()
                                ?? prop.Name;

                            columns.Add(new MDbColumnConstraintDescriptor
                            {
                                PropertyName = prop.Name,
                                ColumnName = columnName,
                                IsNullable = prop.IsNullable,
                                MaxLength = prop.GetMaxLength(),
                                IsPrimaryKey = prop.IsPrimaryKey()
                            });
                        }

                        bool isTenantScoped = IsEntityTenantScoped(clrType);
                        entitiesByClrType[clrType] = new EfEntityModelEntry(
                            clrType,
                            NormalizeEntityStem(clrType.Name),
                            isTenantScoped,
                            columns);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "[ApiAnatomyScanner] Failed reading EF Core model from {ContextType}: {Message}",
                        dbContext.GetType().FullName,
                        ex.Message);
                }
            }

            return [.. entitiesByClrType.Values];
        }
        finally
        {
            foreach (DbContext fallbackCtx in ownedFallbackContexts)
            {
                try
                {
                    fallbackCtx.Dispose();
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[ApiAnatomyScanner] Ignoring dispose error on temporary model-inspection DbContext {ContextType}: {Message}",
                        fallbackCtx.GetType().FullName,
                        ex.Message);
                }
            }

            bootstrappedTenant?.Dispose();
            tenantScanScope?.Dispose();
        }
    }

    private static DbContext? TryCreateReadOnlyModelInspectionContext(
        IServiceProvider serviceProvider,
        Type dbContextType,
        SecurityContainerDatabaseMetadata? containerMetadata,
        ILogger<ApiAnatomyScanner> logger)
    {
        List<(string ProviderName, string ConnectionString)> providerCandidates = [];

        if (containerMetadata is not null && !string.IsNullOrWhiteSpace(containerMetadata.ProviderName))
        {
            string conn = containerMetadata.DistinctDatabases.Count > 0
                ? containerMetadata.DistinctDatabases[0].ConnectionString
                : containerMetadata.ConnectionString;
            if (!string.IsNullOrWhiteSpace(conn))
            {
                providerCandidates.Add((containerMetadata.ProviderName, conn));
            }
        }

        // Probe available relational EF Core providers matching the host's loaded assemblies (no network connection
        // is opened just to build dbContext.Model), with in-memory SQLite as the universal final fallback.
        providerCandidates.Add(("SqlServer", "Server=localhost;Database=SecurityModelScan;TrustServerCertificate=True;"));
        providerCandidates.Add(("PostgreSql", "Host=localhost;Database=security_model_scan;Username=postgres;Password=postgres"));
        providerCandidates.Add(("Sqlite", "DataSource=:memory:"));

        HashSet<string> attemptedProviders = new(StringComparer.OrdinalIgnoreCase);

        foreach ((string providerName, string connectionString) in providerCandidates)
        {
            if (!attemptedProviders.Add(providerName))
            {
                continue;
            }

            DbContextOptions? tempOptions = BuildTemporaryDbContextOptions(
                dbContextType,
                providerName,
                connectionString,
                logger);

            if (tempOptions is null)
            {
                continue;
            }

            DbContext? candidate = InstantiateDbContextWithOptions(
                serviceProvider,
                dbContextType,
                tempOptions,
                logger);

            if (candidate is null)
            {
                continue;
            }

            try
            {
                // Verify that Model compiles cleanly under this relational provider before accepting it.
                _ = candidate.Model.GetEntityTypes();
                logger.LogInformation(
                    "[ApiAnatomyScanner] Extracted EF Core model for {ContextType} using temporary read-only {ProviderName} fallback options.",
                    dbContextType.FullName,
                    providerName);
                return candidate;
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[ApiAnatomyScanner] Temporary {ProviderName} model inspection failed for {ContextType}: {Message}",
                    providerName,
                    dbContextType.FullName,
                    ex.Message);
                try
                {
                    candidate.Dispose();
                }
                catch (Exception disposeEx)
                {
                    logger.LogDebug(
                        disposeEx,
                        "[ApiAnatomyScanner] Ignoring dispose failure on rejected fallback DbContext {ContextType}: {Message}",
                        dbContextType.FullName,
                        disposeEx.Message);
                }
            }
        }

        return null;
    }

    private static DbContextOptions? BuildTemporaryDbContextOptions(
        Type dbContextType,
        string providerName,
        string connectionString,
        ILogger<ApiAnatomyScanner> logger)
    {
        try
        {
            Type builderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(dbContextType);
            if (Activator.CreateInstance(builderType) is not DbContextOptionsBuilder optionsBuilder)
            {
                return null;
            }

            if (string.Equals(providerName, "Sqlite", StringComparison.OrdinalIgnoreCase))
            {
                optionsBuilder.UseSqlite(connectionString);
                return optionsBuilder.Options;
            }

            MethodInfo? providerExtension = SecurityDatabaseProviderHelper.FindRelationalUseExtension(providerName);
            if (providerExtension is null)
            {
                return null;
            }

            ParameterInfo[] parameters = providerExtension.GetParameters();
            object?[] invokeArgs = new object?[parameters.Length];
            invokeArgs[0] = optionsBuilder;
            invokeArgs[1] = connectionString;
            for (int i = 2; i < parameters.Length; i++)
            {
                invokeArgs[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
            }

            providerExtension.Invoke(null, invokeArgs);
            return optionsBuilder.Options;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Could not construct temporary {ProviderName} DbContextOptions for {ContextType}: {Message}",
                providerName,
                dbContextType.FullName,
                ex.Message);
            return null;
        }
    }

    private static DbContext? InstantiateDbContextWithOptions(
        IServiceProvider serviceProvider,
        Type dbContextType,
        DbContextOptions options,
        ILogger<ApiAnatomyScanner> logger)
    {
        try
        {
            if (ActivatorUtilities.CreateInstance(serviceProvider, dbContextType, options) is DbContext created)
            {
                return created;
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] ActivatorUtilities fallback instantiation failed for {ContextType}; trying direct constructor binding: {Message}",
                dbContextType.FullName,
                ex.Message);
        }

        // Secondary constructor fallback for DbContexts whose secondary DI parameters (e.g. tenant info or
        // optional event dispatchers) cannot be resolved outside a full request/message scope.
        ConstructorInfo[] constructors = dbContextType
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .OrderBy(static c => c.GetParameters().Length)
            .ToArray();

        foreach (ConstructorInfo ctor in constructors)
        {
            ParameterInfo[] parameters = ctor.GetParameters();
            object?[] args = new object?[parameters.Length];
            bool matchedOptions = false;

            for (int i = 0; i < parameters.Length; i++)
            {
                Type paramType = parameters[i].ParameterType;
                if (typeof(DbContextOptions).IsAssignableFrom(paramType) && paramType.IsInstanceOfType(options))
                {
                    args[i] = options;
                    matchedOptions = true;
                    continue;
                }

                try
                {
                    object? resolved = serviceProvider.GetService(paramType);
                    if (resolved is not null)
                    {
                        args[i] = resolved;
                        continue;
                    }
                }
                catch (Exception resolveEx)
                {
                    logger.LogDebug(
                        resolveEx,
                        "[ApiAnatomyScanner] Optional constructor parameter '{ParamName}' ({ParamType}) on {ContextType} could not be resolved; using default value.",
                        parameters[i].Name,
                        paramType.FullName,
                        dbContextType.FullName);
                }

                args[i] = parameters[i].HasDefaultValue
                    ? parameters[i].DefaultValue
                    : (paramType.IsValueType ? Activator.CreateInstance(paramType) : null);
            }

            if (!matchedOptions && parameters.Length > 0)
            {
                continue;
            }

            try
            {
                if (ctor.Invoke(args) is DbContext instance)
                {
                    return instance;
                }
            }
            catch (Exception ctorEx)
            {
                logger.LogDebug(
                    ctorEx,
                    "[ApiAnatomyScanner] Direct constructor invocation failed for {ContextType} ({ParamCount} params): {Message}",
                    dbContextType.FullName,
                    parameters.Length,
                    ctorEx.Message);
            }
        }

        return null;
    }

    private static EfEntityModelEntry? CorrelateEfEntity(
        Type? requestBodyType,
        Type? unwrappedResponseType,
        Type? controllerType,
        List<EfEntityModelEntry> efEntities)
    {
        if (efEntities.Count == 0)
        {
            return null;
        }

        if (requestBodyType is not null)
        {
            EfEntityModelEntry? directBody = efEntities.FirstOrDefault(e => e.ClrType == requestBodyType);
            if (directBody is not null)
            {
                return directBody;
            }
        }

        if (unwrappedResponseType is not null)
        {
            EfEntityModelEntry? directResp = efEntities.FirstOrDefault(e => e.ClrType == unwrappedResponseType);
            if (directResp is not null)
            {
                return directResp;
            }
        }

        Type? genericControllerEntity = FindGenericControllerEntityType(controllerType);
        if (genericControllerEntity is not null)
        {
            EfEntityModelEntry? genericMatch = efEntities.FirstOrDefault(e => e.ClrType == genericControllerEntity);
            if (genericMatch is not null)
            {
                return genericMatch;
            }
        }

        List<string> candidateStems = [];
        if (requestBodyType is not null)
        {
            string bodyStem = StripKnownDtoAffixes(requestBodyType.Name);
            if (!string.IsNullOrWhiteSpace(bodyStem))
            {
                candidateStems.Add(NormalizeEntityStem(bodyStem));
            }
        }

        if (unwrappedResponseType is not null)
        {
            string respStem = StripKnownDtoAffixes(unwrappedResponseType.Name);
            if (!string.IsNullOrWhiteSpace(respStem))
            {
                candidateStems.Add(NormalizeEntityStem(respStem));
            }
        }

        if (controllerType is not null)
        {
            string ctrlStem = StripSuffix(controllerType.Name, "Controller");
            if (!string.IsNullOrWhiteSpace(ctrlStem))
            {
                candidateStems.Add(NormalizeEntityStem(ctrlStem));
            }
        }

        foreach (string stem in candidateStems)
        {
            EfEntityModelEntry? match = efEntities.FirstOrDefault(
                e => string.Equals(e.NormalizedStem, stem, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static IReadOnlyList<RuleWorkflowDescriptor> CollectRuleWorkflows(
        IServiceProvider scopedProvider,
        ILogger<ApiAnatomyScanner> logger)
    {
        (Type ServiceType, object Instance)? resolvedStore = ResolveServiceByTypeName(
            scopedProvider,
            "IRuleSetStore",
            logger);
        if (resolvedStore is null)
        {
            return [];
        }

        Type storeServiceType = resolvedStore.Value.ServiceType;
        object store = resolvedStore.Value.Instance;

        List<RuleWorkflowDescriptor> descriptors = [];
        try
        {
            MethodInfo? getWorkflowsMethod = FindInterfaceOrInstanceMethod(store, storeServiceType, "GetWorkflowsAsync", 0);
            MethodInfo? getAsyncMethod = FindInterfaceOrInstanceMethod(store, storeServiceType, "GetAsync", 1);
            if (getWorkflowsMethod is null || getAsyncMethod is null)
            {
                return [];
            }

            if (InvokeTaskMethodAndGetResult(getWorkflowsMethod, store) is not IEnumerable<string> workflowNames)
            {
                return [];
            }

            foreach (string wfName in workflowNames)
            {
                string? json = InvokeTaskMethodAndGetResult(getAsyncMethod, store, wfName) as string;
                if (string.IsNullOrWhiteSpace(json))
                {
                    continue;
                }

                List<string> expressions = ExtractRawFeelExpressions(json, logger);
                List<decimal> thresholds = ExtractFeelNumericThresholds(json, expressions, logger);
                List<MExternalSinkDescriptor> connectorSinks = ExtractRuleFlowConnectorSinks(json, logger);

                descriptors.Add(new RuleWorkflowDescriptor(wfName, expressions, thresholds, connectorSinks));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[ApiAnatomyScanner] Failed reading workflows from IRuleSetStore: {Message}", ex.Message);
        }

        return descriptors;
    }

    private static List<string> ExtractRawFeelExpressions(string json, ILogger<ApiAnatomyScanner> logger)
    {
        List<string> results = [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            JsonElement graphRoot = root.TryGetProperty("flowGraph", out JsonElement fg) ? fg : root;

            if (graphRoot.TryGetProperty("nodes", out JsonElement nodes) && nodes.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement node in nodes.EnumerateArray())
                {
                    if (!node.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (data.TryGetProperty("condition", out JsonElement cond) && cond.ValueKind == JsonValueKind.String)
                    {
                        string? s = cond.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            results.Add(s);
                        }
                    }

                    if (data.TryGetProperty("expression", out JsonElement expr))
                    {
                        if (expr.ValueKind == JsonValueKind.String)
                        {
                            string? s = expr.GetString();
                            if (!string.IsNullOrWhiteSpace(s))
                            {
                                results.Add(s);
                            }
                        }
                        else if (expr.ValueKind == JsonValueKind.Object
                            && expr.TryGetProperty("body", out JsonElement body)
                            && body.ValueKind == JsonValueKind.String)
                        {
                            string? s = body.GetString();
                            if (!string.IsNullOrWhiteSpace(s))
                            {
                                results.Add(s);
                            }
                        }
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "[ApiAnatomyScanner] Treating non-JSON ruleset content as raw FEEL expression.");
            if (!string.IsNullOrWhiteSpace(json))
            {
                results.Add(json);
            }
        }

        return results;
    }

    private static List<decimal> ExtractFeelNumericThresholds(
        string json,
        List<string> rawExpressions,
        ILogger<ApiAnatomyScanner> logger)
    {
        List<string> expressionsToScan = [.. rawExpressions];

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("rules", out JsonElement rules) && rules.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement rule in rules.EnumerateArray())
                {
                    if (rule.TryGetProperty("conditions", out JsonElement conds) && conds.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement cond in conds.EnumerateArray())
                        {
                            if (cond.ValueKind == JsonValueKind.String)
                            {
                                string? condStr = cond.GetString();
                                if (!string.IsNullOrWhiteSpace(condStr))
                                {
                                    expressionsToScan.Add(condStr);
                                }
                            }
                        }
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "[ApiAnatomyScanner] Ruleset content is not JSON when scanning decision table rules.");
        }

        if (expressionsToScan.Count == 0 && !string.IsNullOrWhiteSpace(json))
        {
            expressionsToScan.Add(json);
        }

        List<decimal> thresholds = [];
        foreach (string expression in expressionsToScan)
        {
            foreach (Match m in FeelBetweenRegex.Matches(expression))
            {
                if (decimal.TryParse(m.Groups[2].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal lower))
                {
                    thresholds.Add(lower);
                }
            }

            string stripped = FeelBetweenRegex.Replace(expression, string.Empty);
            foreach (Match m in FeelComparisonRegex.Matches(stripped))
            {
                if (decimal.TryParse(m.Groups[3].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal value))
                {
                    thresholds.Add(value);
                }
            }
        }

        return thresholds
            .Distinct()
            .OrderBy(static d => d)
            .ToList();
    }

    private static List<MExternalSinkDescriptor> ExtractRuleFlowConnectorSinks(string json, ILogger<ApiAnatomyScanner> logger)
    {
        List<MExternalSinkDescriptor> sinks = [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            JsonElement graphRoot = root.TryGetProperty("flowGraph", out JsonElement fg) ? fg : root;
            if (graphRoot.TryGetProperty("nodes", out JsonElement nodes) && nodes.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement node in nodes.EnumerateArray())
                {
                    if (!node.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (data.TryGetProperty("connectorType", out JsonElement connType) && connType.ValueKind == JsonValueKind.String)
                    {
                        string rawConnector = connType.GetString() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(rawConnector))
                        {
                            continue;
                        }

                        string sinkKind = rawConnector.ToLowerInvariant() switch
                        {
                            "http" or "rest" or "webhook" => "Http",
                            "sql" or "postgres" or "mssql" or "database" => "Sql",
                            "amqp" or "kafka" or "rabbitmq" or "messagebus" => "MessageBus",
                            _ => rawConnector
                        };

                        string target = node.TryGetProperty("label", out JsonElement lbl) && lbl.ValueKind == JsonValueKind.String
                            ? lbl.GetString() ?? rawConnector
                            : rawConnector;

                        sinks.Add(new MExternalSinkDescriptor
                        {
                            SinkKind = sinkKind,
                            TargetName = target
                        });
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[ApiAnatomyScanner] Ignored non-graph ruleset JSON while scanning connector sinks: {Message}", ex.Message);
        }

        return sinks;
    }

    private static MRuleFlowEndpointSummary? ExtractLayer5RuleEngineAndSinks(
        IServiceProvider scopedProvider,
        Type? controllerType,
        MMediatorAuthMetadata? mediator,
        string? mappedEntityTypeName,
        IReadOnlyList<RuleWorkflowDescriptor> workflows,
        ILogger<ApiAnatomyScanner> logger)
    {
        List<string> matchedWorkflowNames = [];
        List<string> feelExpressions = [];
        List<decimal> thresholds = [];
        List<MExternalSinkDescriptor> sinks = [];

        string? ctrlStem = controllerType is not null ? Singularize(StripSuffix(controllerType.Name, "Controller")) : null;
        string? entityShortName = mappedEntityTypeName?.Split('.').LastOrDefault();

        foreach (RuleWorkflowDescriptor wf in workflows)
        {
            bool matches = (ctrlStem is not null && wf.WorkflowName.Contains(ctrlStem, StringComparison.OrdinalIgnoreCase))
                || (entityShortName is not null && wf.WorkflowName.Contains(entityShortName, StringComparison.OrdinalIgnoreCase))
                || workflows.Count <= 3;

            if (matches)
            {
                matchedWorkflowNames.Add(wf.WorkflowName);
                feelExpressions.AddRange(wf.FeelExpressions);
                thresholds.AddRange(wf.NumericThresholds);
                sinks.AddRange(wf.ConnectorSinks);
            }
        }

        InspectConstructorSinks(controllerType, sinks);
        if (mediator is not null)
        {
            InspectMediatorHandlerSinks(scopedProvider, mediator.RequestTypeName, sinks, logger);
        }

        if (matchedWorkflowNames.Count == 0 && feelExpressions.Count == 0 && sinks.Count == 0)
        {
            return null;
        }

        return new MRuleFlowEndpointSummary
        {
            WorkflowNames = matchedWorkflowNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            FeelExpressions = feelExpressions.Distinct(StringComparer.Ordinal).ToList(),
            NumericThresholds = thresholds.Distinct().OrderBy(static d => d).ToList(),
            ExternalSinks = sinks
                .GroupBy(static s => $"{s.SinkKind}:{s.TargetName}", StringComparer.OrdinalIgnoreCase)
                .Select(static g => g.First())
                .ToList()
        };
    }

    private static void InspectConstructorSinks(Type? implementationType, List<MExternalSinkDescriptor> sinks)
    {
        if (implementationType is null)
        {
            return;
        }

        foreach (ConstructorInfo ctor in implementationType.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
        {
            foreach (ParameterInfo p in ctor.GetParameters())
            {
                Type pt = p.ParameterType;
                if (pt == typeof(HttpClient) || pt == typeof(IHttpClientFactory))
                {
                    sinks.Add(new MExternalSinkDescriptor { SinkKind = "Http", TargetName = pt.Name });
                }
                else if (InheritsOrImplementsTypeName(pt, "IBackgroundJobScheduler"))
                {
                    sinks.Add(new MExternalSinkDescriptor { SinkKind = "BackgroundJob", TargetName = pt.Name });
                }
                else if (FindClosedGenericInterfaceByName(pt, "IMessageRouter`1") is Type routerIface)
                {
                    sinks.Add(new MExternalSinkDescriptor { SinkKind = "MessageBus", TargetName = routerIface.GetGenericArguments()[0].Name });
                }
                else if (typeof(DbContext).IsAssignableFrom(pt))
                {
                    sinks.Add(new MExternalSinkDescriptor { SinkKind = "Sql", TargetName = pt.Name });
                }
            }
        }
    }

    private static void InspectMediatorHandlerSinks(
        IServiceProvider scopedProvider,
        string requestTypeName,
        List<MExternalSinkDescriptor> sinks,
        ILogger<ApiAnatomyScanner> logger)
    {
        try
        {
            Type? reqType = AppDomain.CurrentDomain.GetAssemblies()
                .Where(static a => !a.IsDynamic)
                .Select(a => a.GetType(requestTypeName, throwOnError: false))
                .FirstOrDefault(static t => t is not null);
            if (reqType is null)
            {
                return;
            }

            Type? reqIface = FindClosedGenericInterfaceByName(reqType, "IRequest`1");
            if (reqIface is null)
            {
                return;
            }

            Type respType = reqIface.GetGenericArguments()[0];
            Type? openHandlerInterface = FindOpenGenericInterfaceInAssemblyOrLoaded(
                reqIface.Assembly,
                "IRequestHandler`2",
                logger);
            if (openHandlerInterface is null)
            {
                return;
            }

            Type handlerServiceType = openHandlerInterface.MakeGenericType(reqType, respType);
            object? handler = scopedProvider.GetService(handlerServiceType);
            if (handler is not null)
            {
                InspectConstructorSinks(handler.GetType(), sinks);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[ApiAnatomyScanner] Could not inspect Mediator handler sinks for {RequestType}: {Message}",
                requestTypeName,
                ex.Message);
        }
    }

    private static Type? ResolveUnwrappedResponseType(
        RouteEndpoint routeEndpoint,
        MethodInfo? methodInfo,
        Type? controllerType,
        ILogger<ApiAnatomyScanner> logger)
    {
        Type? candidate = methodInfo?.ReturnType;

        if (candidate is not null)
        {
            candidate = UnwrapResponseWrappers(candidate);
        }

        if (candidate is null || IsUntypedActionReturn(candidate))
        {
            IApiResponseMetadataProvider? produces2xx = routeEndpoint.Metadata
                .GetOrderedMetadata<IApiResponseMetadataProvider>()
                .FirstOrDefault(static m => m.StatusCode is >= 200 and < 300 && m.Type is not null && m.Type != typeof(void));

            if (produces2xx?.Type is Type producesType)
            {
                candidate = UnwrapResponseWrappers(producesType);
            }
        }

        if ((candidate is null || IsUntypedActionReturn(candidate))
            && methodInfo is not null
            && !string.Equals(methodInfo.Name, "Delete", StringComparison.OrdinalIgnoreCase))
        {
            Type? genericEntity = FindGenericControllerEntityType(controllerType);
            if (genericEntity is not null)
            {
                candidate = genericEntity;
            }
        }

        if ((candidate is null || IsUntypedActionReturn(candidate)) && methodInfo is not null)
        {
            candidate = InferResponseTypeFromMethodReferences(methodInfo, logger);
        }

        return candidate is not null && !IsUntypedActionReturn(candidate) ? candidate : null;
    }

    private static Type? InferResponseTypeFromMethodReferences(
        MethodInfo methodInfo,
        ILogger<ApiAnatomyScanner> logger)
    {
        HashSet<Type> referencedTypes = CollectTypesReferencedByMethod(methodInfo, logger);
        if (referencedTypes.Count == 0)
        {
            return null;
        }

        HashSet<Type> parameterTypes = [];
        foreach (ParameterInfo parameter in methodInfo.GetParameters())
        {
            parameterTypes.Add(parameter.ParameterType);
        }

        List<Type> mResponseDtoCandidates = [];
        List<Type> authResponseCandidates = [];

        foreach (Type referencedType in referencedTypes)
        {
            if (referencedType.IsGenericType
                && !referencedType.IsGenericTypeDefinition
                && referencedType.Name.StartsWith("MResponse`", StringComparison.Ordinal))
            {
                Type unwrapped = UnwrapResponseWrappers(referencedType);
                if (IsConcreteNonPrimitiveResponseDto(unwrapped) && !parameterTypes.Contains(unwrapped))
                {
                    mResponseDtoCandidates.Add(unwrapped);
                }
            }

            if (IsConcreteNonPrimitiveResponseDto(referencedType)
                && !parameterTypes.Contains(referencedType)
                && IsAuthResponseTypeName(referencedType))
            {
                authResponseCandidates.Add(referencedType);
            }
        }

        if (mResponseDtoCandidates.Count > 0)
        {
            return mResponseDtoCandidates
                .OrderByDescending(static t => IsAuthResponseTypeName(t))
                .ThenBy(static t => t.FullName ?? t.Name, StringComparer.Ordinal)
                .First();
        }

        if (authResponseCandidates.Count > 0)
        {
            return authResponseCandidates
                .OrderBy(static t => t.FullName ?? t.Name, StringComparer.Ordinal)
                .First();
        }

        return null;
    }

    private static bool IsConcreteNonPrimitiveResponseDto(Type type)
    {
        if (type.IsPrimitive
            || type.IsEnum
            || type.IsInterface
            || type.IsAbstract
            || type.IsGenericParameter
            || type.IsGenericTypeDefinition
            || type.IsPointer
            || type.IsByRef
            || IsUntypedActionReturn(type))
        {
            return false;
        }

        if (type == typeof(string)
            || type == typeof(decimal)
            || type == typeof(Guid)
            || type == typeof(DateTime)
            || type == typeof(DateTimeOffset)
            || type == typeof(TimeSpan)
            || type == typeof(DateOnly)
            || type == typeof(TimeOnly)
            || type == typeof(Uri))
        {
            return false;
        }

        string? ns = type.Namespace;
        if (ns is not null
            && (string.Equals(ns, "System", StringComparison.Ordinal)
                || ns.StartsWith("System.", StringComparison.Ordinal)
                || ns.StartsWith("Microsoft.", StringComparison.Ordinal)))
        {
            return false;
        }

        return true;
    }

    private static bool IsAuthResponseTypeName(Type type)
    {
        string rawName = type.Name;
        int tickIndex = rawName.IndexOf('`');
        string cleanName = tickIndex > 0 ? rawName[..tickIndex] : rawName;

        foreach (string suffix in AuthResponseTypeSuffixes)
        {
            if (cleanName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static Type UnwrapResponseWrappers(Type type)
    {
        Type current = type;
        int guard = 0;
        while (guard++ < 8)
        {
            if (current.IsArray && current.GetElementType() is Type elemType && elemType != typeof(byte))
            {
                current = elemType;
                continue;
            }

            if (!current.IsGenericType)
            {
                break;
            }

            Type def = current.GetGenericTypeDefinition();
            if (def == typeof(Task<>)
                || def == typeof(ValueTask<>)
                || def == typeof(ActionResult<>)
                || string.Equals(def.Name, "MResponse`1", StringComparison.Ordinal)
                || string.Equals(def.Name, "MPagedResult`1", StringComparison.Ordinal)
                || def == typeof(IEnumerable<>)
                || def == typeof(IReadOnlyList<>)
                || def == typeof(IReadOnlyCollection<>)
                || def == typeof(ICollection<>)
                || def == typeof(IList<>)
                || def == typeof(List<>)
                || string.Equals(def.Name, "PagedResult`1", StringComparison.Ordinal))
            {
                current = current.GetGenericArguments()[0];
                continue;
            }

            break;
        }

        return Nullable.GetUnderlyingType(current) ?? current;
    }

    private static bool IsUntypedActionReturn(Type type)
    {
        return type == typeof(void)
            || type == typeof(Task)
            || type == typeof(ValueTask)
            || type == typeof(object)
            || typeof(IActionResult).IsAssignableFrom(type)
            || typeof(IResult).IsAssignableFrom(type)
            || type == typeof(HttpResponseMessage);
    }

    private static string ResolveBindingSource(
        BindingSource? mvcSource,
        ParameterInfo? paramInfo,
        string paramName,
        Type paramType,
        string httpMethod,
        HashSet<string> routeParameterNames)
    {
        if (mvcSource is not null)
        {
            if (mvcSource == BindingSource.Path)
            {
                return "Route";
            }

            if (mvcSource == BindingSource.Body)
            {
                return "Body";
            }

            if (mvcSource == BindingSource.Form || mvcSource == BindingSource.FormFile)
            {
                return "Form";
            }

            if (mvcSource == BindingSource.Header)
            {
                return "Header";
            }

            if (mvcSource == BindingSource.Services || mvcSource == BindingSource.Special)
            {
                return "Services";
            }

            if (mvcSource == BindingSource.Query)
            {
                return "Query";
            }
        }

        if (paramInfo is not null)
        {
            if (paramInfo.IsDefined(typeof(FromServicesAttribute), inherit: true))
            {
                return "Services";
            }

            if (paramInfo.IsDefined(typeof(FromBodyAttribute), inherit: true))
            {
                return "Body";
            }

            if (paramInfo.IsDefined(typeof(FromFormAttribute), inherit: true)
                || typeof(IFormFile).IsAssignableFrom(paramType)
                || typeof(IFormFileCollection).IsAssignableFrom(paramType))
            {
                return "Form";
            }

            if (paramInfo.IsDefined(typeof(FromRouteAttribute), inherit: true))
            {
                return "Route";
            }

            if (paramInfo.IsDefined(typeof(FromHeaderAttribute), inherit: true))
            {
                return "Header";
            }

            if (paramInfo.IsDefined(typeof(FromQueryAttribute), inherit: true))
            {
                return "Query";
            }
        }

        if (routeParameterNames.Contains(paramName))
        {
            return "Route";
        }

        if (IsComplexDtoType(paramType) && httpMethod is "POST" or "PUT" or "PATCH")
        {
            return "Body";
        }

        return "Query";
    }

    private static bool IsIgnoredSpecialParameterType(Type paramType)
    {
        return paramType == typeof(CancellationToken)
            || typeof(HttpContext).IsAssignableFrom(paramType)
            || typeof(HttpRequest).IsAssignableFrom(paramType)
            || typeof(HttpResponse).IsAssignableFrom(paramType)
            || typeof(System.Security.Claims.ClaimsPrincipal).IsAssignableFrom(paramType);
    }

    private static bool IsComplexDtoType(Type type)
    {
        Type unwrapped = Nullable.GetUnderlyingType(type) ?? type;
        return !unwrapped.IsPrimitive
            && !unwrapped.IsEnum
            && unwrapped != typeof(string)
            && unwrapped != typeof(decimal)
            && unwrapped != typeof(Guid)
            && unwrapped != typeof(DateTime)
            && unwrapped != typeof(DateTimeOffset)
            && unwrapped != typeof(DateOnly)
            && unwrapped != typeof(TimeOnly)
            && unwrapped != typeof(TimeSpan)
            && unwrapped != typeof(Uri)
            && unwrapped != typeof(byte[])
            && !typeof(IFormFile).IsAssignableFrom(unwrapped);
    }

    private static Type UnwrapCollectionAndNullable(Type type)
    {
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        if (t.IsArray && t.GetElementType() is Type elem && elem != typeof(byte))
        {
            return Nullable.GetUnderlyingType(elem) ?? elem;
        }

        if (t.IsGenericType)
        {
            Type def = t.GetGenericTypeDefinition();
            if (def == typeof(IEnumerable<>)
                || def == typeof(IReadOnlyList<>)
                || def == typeof(IReadOnlyCollection<>)
                || def == typeof(ICollection<>)
                || def == typeof(IList<>)
                || def == typeof(List<>))
            {
                Type inner = t.GetGenericArguments()[0];
                return Nullable.GetUnderlyingType(inner) ?? inner;
            }
        }

        return t;
    }

    private static bool IsNullableReferenceParameter(ParameterInfo paramInfo)
    {
        if (paramInfo.ParameterType.IsValueType)
        {
            return Nullable.GetUnderlyingType(paramInfo.ParameterType) is not null;
        }

        NullabilityInfoContext ctx = new();
        return ctx.Create(paramInfo).ReadState == NullabilityState.Nullable;
    }

    private static bool HasSensitiveMembers(Type type)
    {
        if (HasAttributeByName(type, "MTraceSensitiveAttribute"))
        {
            return true;
        }

        foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (HasAttributeByName(prop, "MTraceSensitiveAttribute"))
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectSensitivePropertyNames(Type? type, HashSet<string> sink)
    {
        if (type is null)
        {
            return;
        }

        foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (HasAttributeByName(prop, "MTraceSensitiveAttribute"))
            {
                sink.Add(prop.Name);
            }
        }
    }

    private static bool IsEntityTenantScoped(Type entityType)
    {
        return entityType.GetInterfaces().Any(
            static i => string.Equals(i.Name, "ITenantScoped", StringComparison.Ordinal)
                || string.Equals(i.Name, "IMustHaveTenant", StringComparison.Ordinal));
    }

    private static Type? FindGenericControllerEntityType(Type? controllerType)
    {
        Type? current = controllerType;
        while (current is not null && current != typeof(object))
        {
            if (current.IsGenericType)
            {
                Type def = current.GetGenericTypeDefinition();
                if (string.Equals(def.Name, "MGenericController`2", StringComparison.Ordinal)
                    || string.Equals(def.Name, "MGenericController`1", StringComparison.Ordinal))
                {
                    Type candidate = current.GetGenericArguments()[0];
                    if (IsMEntityType(candidate))
                    {
                        return candidate;
                    }
                }
            }

            current = current.BaseType;
        }

        return null;
    }

    private static bool IsMEntityType(Type type)
        => InheritsOrImplementsTypeName(type, "MEntity");

    private static bool HasAttributeByName(ICustomAttributeProvider provider, string attributeTypeName)
    {
        object[] attributes = provider.GetCustomAttributes(inherit: true);
        foreach (object attr in attributes)
        {
            if (InheritsOrImplementsTypeName(attr.GetType(), attributeTypeName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesTypeName(Type type, string shortOrFullName)
    {
        if (shortOrFullName.Contains('.'))
        {
            if (string.Equals(type.FullName, shortOrFullName, StringComparison.Ordinal))
            {
                return true;
            }

            if (type.IsGenericType)
            {
                Type genericDef = type.GetGenericTypeDefinition();
                return string.Equals(genericDef.FullName, shortOrFullName, StringComparison.Ordinal);
            }

            return false;
        }

        if (string.Equals(type.Name, shortOrFullName, StringComparison.Ordinal))
        {
            return true;
        }

        if (!shortOrFullName.Contains('`') && type.IsGenericType)
        {
            string defName = type.GetGenericTypeDefinition().Name;
            int backtickIndex = defName.IndexOf('`');
            if (backtickIndex > 0)
            {
                return string.Equals(defName[..backtickIndex], shortOrFullName, StringComparison.Ordinal);
            }
        }

        return false;
    }

    private static bool InheritsOrImplementsTypeName(Type type, string shortOrFullName)
    {
        for (Type? current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            if (MatchesTypeName(current, shortOrFullName))
            {
                return true;
            }
        }

        foreach (Type iface in type.GetInterfaces())
        {
            if (MatchesTypeName(iface, shortOrFullName))
            {
                return true;
            }
        }

        return false;
    }

    private static Type? FindClosedGenericBaseTypeByName(Type? type, string openGenericBaseName)
    {
        Type? current = type;
        while (current is not null && current != typeof(object))
        {
            if (current.IsGenericType
                && MatchesTypeName(current.GetGenericTypeDefinition(), openGenericBaseName))
            {
                return current;
            }

            current = current.BaseType;
        }

        return null;
    }

    private static Type? FindClosedGenericInterfaceByName(Type type, string openGenericInterfaceName)
    {
        if (type.IsInterface
            && type.IsGenericType
            && MatchesTypeName(type.GetGenericTypeDefinition(), openGenericInterfaceName))
        {
            return type;
        }

        return type.GetInterfaces().FirstOrDefault(
            i => i.IsGenericType && MatchesTypeName(i.GetGenericTypeDefinition(), openGenericInterfaceName));
    }

    private static PropertyInfo? FindReadableProperty(Type type, string propertyName)
    {
        for (Type? current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            PropertyInfo? declared = current.GetProperty(
                propertyName,
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (declared is { CanRead: true } && declared.GetIndexParameters().Length == 0)
            {
                return declared;
            }
        }

        foreach (Type iface in type.GetInterfaces())
        {
            PropertyInfo? ifaceProp = iface.GetProperty(
                propertyName,
                BindingFlags.Public | BindingFlags.Instance);
            if (ifaceProp is { CanRead: true } && ifaceProp.GetIndexParameters().Length == 0)
            {
                return ifaceProp;
            }
        }

        return null;
    }

    private static object? GetPropertyValue(object target, string propertyName)
    {
        PropertyInfo? prop = FindReadableProperty(target.GetType(), propertyName);
        return prop?.GetValue(target);
    }

    private static string? GetStringPropertyValue(object target, string propertyName)
        => GetPropertyValue(target, propertyName) as string;

    private static bool? GetBoolPropertyValue(object target, string propertyName)
        => GetPropertyValue(target, propertyName) is bool value ? value : null;

    private static bool IsFrameworkSystemAssembly(Assembly asm)
    {
        string? name = asm.GetName().Name;
        return name is null
            || name.StartsWith("System.", StringComparison.Ordinal)
            || string.Equals(name, "System", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.", StringComparison.Ordinal)
            || string.Equals(name, "netstandard", StringComparison.Ordinal)
            || string.Equals(name, "mscorlib", StringComparison.Ordinal);
    }

    private static List<Type> FindLoadedTypesByName(string shortOrFullName, ILogger<ApiAnatomyScanner> logger)
    {
        List<Type> matches = [];
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic || IsFrameworkSystemAssembly(asm))
            {
                continue;
            }

            if (shortOrFullName.Contains('.'))
            {
                try
                {
                    Type? exact = asm.GetType(shortOrFullName, throwOnError: false);
                    if (exact is not null)
                    {
                        matches.Add(exact);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[ApiAnatomyScanner] Failed probing type {TypeName} in assembly {Assembly}.",
                        shortOrFullName,
                        asm.FullName);
                }

                continue;
            }

            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                logger.LogDebug(
                    ex,
                    "[ApiAnatomyScanner] Partial type load while searching for {TypeName} in assembly {Assembly}: {Message}",
                    shortOrFullName,
                    asm.FullName,
                    ex.Message);
                types = ex.Types.OfType<Type>().ToArray();
            }

            foreach (Type candidate in types)
            {
                if (MatchesTypeName(candidate, shortOrFullName))
                {
                    matches.Add(candidate);
                }
            }
        }

        return matches;
    }

    private static (Type ServiceType, object Instance)? ResolveServiceByTypeName(
        IServiceProvider scopedProvider,
        string shortOrFullName,
        ILogger<ApiAnatomyScanner> logger)
    {
        foreach (Type serviceType in FindLoadedTypesByName(shortOrFullName, logger))
        {
            if (serviceType.IsGenericTypeDefinition)
            {
                continue;
            }

            try
            {
                object? instance = scopedProvider.GetService(serviceType);
                if (instance is not null)
                {
                    return (serviceType, instance);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[ApiAnatomyScanner] Failed resolving reflected service {ServiceType}.",
                    serviceType.FullName);
            }
        }

        return null;
    }

    private static Type? FindOpenGenericInterfaceInAssemblyOrLoaded(
        Assembly preferredAssembly,
        string openGenericInterfaceName,
        ILogger<ApiAnatomyScanner> logger)
    {
        if (!preferredAssembly.IsDynamic)
        {
            Type[] preferredTypes;
            try
            {
                preferredTypes = preferredAssembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                logger.LogDebug(
                    ex,
                    "[ApiAnatomyScanner] Partial type load searching {TypeName} in assembly {Assembly}.",
                    openGenericInterfaceName,
                    preferredAssembly.FullName);
                preferredTypes = ex.Types.OfType<Type>().ToArray();
            }

            foreach (Type t in preferredTypes)
            {
                if (t.IsInterface && t.IsGenericTypeDefinition && MatchesTypeName(t, openGenericInterfaceName))
                {
                    return t;
                }
            }
        }

        foreach (Type t in FindLoadedTypesByName(openGenericInterfaceName, logger))
        {
            if (t.IsInterface && t.IsGenericTypeDefinition)
            {
                return t;
            }
        }

        return null;
    }

    private static MethodInfo? FindInterfaceOrInstanceMethod(
        object target,
        Type serviceType,
        string methodName,
        int leadingArgCount)
    {
        static MethodInfo? MatchOnType(Type t, string name, int minArgs)
        {
            return t.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => string.Equals(m.Name, name, StringComparison.Ordinal)
                    && !m.IsGenericMethodDefinition
                    && m.GetParameters().Length >= minArgs)
                .OrderBy(static m => m.GetParameters().Length)
                .FirstOrDefault();
        }

        MethodInfo? match = MatchOnType(serviceType, methodName, leadingArgCount)
            ?? MatchOnType(target.GetType(), methodName, leadingArgCount);
        if (match is not null)
        {
            return match;
        }

        foreach (Type iface in target.GetType().GetInterfaces())
        {
            match = MatchOnType(iface, methodName, leadingArgCount);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static object? InvokeTaskMethodAndGetResult(MethodInfo method, object target, params object?[] leadingArgs)
    {
        ParameterInfo[] parameters = method.GetParameters();
        object?[] invokeArgs = new object?[parameters.Length];

        for (int i = 0; i < parameters.Length; i++)
        {
            if (i < leadingArgs.Length)
            {
                invokeArgs[i] = leadingArgs[i];
            }
            else if (parameters[i].ParameterType == typeof(CancellationToken))
            {
                invokeArgs[i] = CancellationToken.None;
            }
            else if (parameters[i].HasDefaultValue)
            {
                invokeArgs[i] = parameters[i].DefaultValue;
            }
            else
            {
                invokeArgs[i] = null;
            }
        }

        object? rawResult = method.Invoke(target, invokeArgs);
        if (rawResult is Task task)
        {
            task.GetAwaiter().GetResult();
            return task.GetType().GetProperty("Result", BindingFlags.Public | BindingFlags.Instance)?.GetValue(task);
        }

        return rawResult;
    }

    private static HashSet<string> ExtractRouteParameterNames(string routeTemplate)
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(routeTemplate, @"\{([^}:?*=]+)"))
        {
            if (m.Groups.Count > 1 && !string.IsNullOrWhiteSpace(m.Groups[1].Value))
            {
                names.Add(m.Groups[1].Value);
            }
        }

        return names;
    }

    private static string NormalizeRouteTemplate(string rawRoute)
    {
        string trimmed = rawRoute.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return "/";
        }

        return trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
    }

    private static bool IsInfrastructureSwaggerRoute(string normalizedRoute)
    {
        return normalizedRoute.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase)
            || normalizedRoute.StartsWith("/openapi", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGrpcServerRoute(RouteEndpoint routeEndpoint, string normalizedRoute)
    {
        if (normalizedRoute.Contains(":grpcunimplemented", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (object meta in routeEndpoint.Metadata)
        {
            if (string.Equals(meta.GetType().Name, "GrpcMethodMetadata", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSignalRTransportRoute(RouteEndpoint routeEndpoint)
    {
        foreach (object meta in routeEndpoint.Metadata)
        {
            string? fullName = meta.GetType().FullName;
            if (string.Equals(fullName, "Microsoft.AspNetCore.SignalR.HubMetadata", StringComparison.Ordinal)
                || string.Equals(fullName, "Microsoft.AspNetCore.Http.Connections.NegotiateMetadata", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeEntityStem(string name)
    {
        string stripped = StripSuffix(name, "Entity");
        return Singularize(stripped);
    }

    private static string StripKnownDtoAffixes(string rawName)
    {
        string current = rawName;
        bool changed = true;
        while (changed && current.Length > 2)
        {
            changed = false;
            foreach (string affix in DtoAffixesToStrip)
            {
                if (current.EndsWith(affix, StringComparison.OrdinalIgnoreCase) && current.Length > affix.Length)
                {
                    current = current[..^affix.Length];
                    changed = true;
                }
                else if (current.StartsWith(affix, StringComparison.OrdinalIgnoreCase) && current.Length > affix.Length)
                {
                    current = current[affix.Length..];
                    changed = true;
                }
            }
        }

        return Singularize(current);
    }

    private static string StripSuffix(string value, string suffix)
    {
        return value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && value.Length > suffix.Length
            ? value[..^suffix.Length]
            : value;
    }

    private static string Singularize(string word)
    {
        if (word.Length <= 3)
        {
            return word;
        }

        if (word.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && word.Length > 4)
        {
            return word[..^3] + "y";
        }

        if (word.EndsWith("ses", StringComparison.OrdinalIgnoreCase)
            || word.EndsWith("xes", StringComparison.OrdinalIgnoreCase)
            || word.EndsWith("zes", StringComparison.OrdinalIgnoreCase))
        {
            return word[..^2];
        }

        if (word.EndsWith('s') && !word.EndsWith("ss", StringComparison.OrdinalIgnoreCase) && !word.EndsWith("us", StringComparison.OrdinalIgnoreCase))
        {
            return word[..^1];
        }

        return word;
    }

    private static int MergeLowerInt(int? existing, int candidate)
        => existing.HasValue ? Math.Max(existing.Value, candidate) : candidate;

    private static int MergeUpperInt(int? existing, int candidate)
        => existing.HasValue ? Math.Min(existing.Value, candidate) : candidate;

    private static decimal MergeLowerDecimal(decimal? existing, decimal candidate)
        => existing.HasValue ? Math.Max(existing.Value, candidate) : candidate;

    private static decimal MergeUpperDecimal(decimal? existing, decimal candidate)
        => existing.HasValue ? Math.Min(existing.Value, candidate) : candidate;

    private static bool TryConvertToDecimal(object? value, out decimal result)
    {
        result = 0m;
        if (value is null)
        {
            return false;
        }

        return value switch
        {
            decimal d => (result = d) == d,
            int i => (result = i) == i,
            long l => (result = l) == l,
            short s => (result = s) == s,
            byte b => (result = b) == b,
            double db when !double.IsNaN(db) && !double.IsInfinity(db) => decimal.TryParse(
                db.ToString(CultureInfo.InvariantCulture),
                NumberStyles.Any,
                CultureInfo.InvariantCulture,
                out result),
            float fl when !float.IsNaN(fl) && !float.IsInfinity(fl) => decimal.TryParse(
                fl.ToString(CultureInfo.InvariantCulture),
                NumberStyles.Any,
                CultureInfo.InvariantCulture,
                out result),
            string str => decimal.TryParse(str, NumberStyles.Any, CultureInfo.InvariantCulture, out result),
            _ => false
        };
    }

    private sealed record EfEntityModelEntry(
        Type ClrType,
        string NormalizedStem,
        bool IsTenantScoped,
        IReadOnlyList<MDbColumnConstraintDescriptor> Columns);

    private sealed record RuleWorkflowDescriptor(
        string WorkflowName,
        IReadOnlyList<string> FeelExpressions,
        IReadOnlyList<decimal> NumericThresholds,
        IReadOnlyList<MExternalSinkDescriptor> ConnectorSinks);
}
