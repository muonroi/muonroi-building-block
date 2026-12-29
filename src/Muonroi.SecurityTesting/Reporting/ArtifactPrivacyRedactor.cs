using System.Text.RegularExpressions;

namespace Muonroi.SecurityTesting.Reporting;

/// <summary>
/// Redacts local workstation privacy identifiers (host OS user name, machine name, and user-profile paths)
/// across every exported security artifact: HTML, SARIF, summary/graph JSON, reproducers, and compliance
/// evidence packs (DR-6).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public static partial class ArtifactPrivacyRedactor
{
    internal const string RedactedUserHome = "<USER_HOME>";
    internal const string RedactedUserToken = "<REDACTED_USER>";
    internal const string RedactedHostToken = "<REDACTED_HOST>";

    private static readonly Regex WindowsUserProfileRegex = new(
        @"[A-Za-z]:(?:\\|\\\\|/)Users(?:\\|\\\\|/)[^\\/\s""'<>|;,\)\]]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnixUserProfileRegex = new(
        @"/(?:home|Users)/[^/\s""'<>|;,\)\]]+",
        RegexOptions.Compiled);

    /// <summary>
    /// Redacts user profile paths, local OS user name, and machine name from <paramref name="text"/>.
    /// Optional overrides enable deterministic unit testing without mutating process environment state.
    /// </summary>
    public static string Redact(
        string? text,
        string? userNameOverride = null,
        string? machineNameOverride = null,
        string? userProfileOverride = null,
        ILogger? logger = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        string result = text;

        string? userProfile = userProfileOverride;
        if (userProfile is null)
        {
            try
            {
                userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            catch (Exception ex)
            {
                logger?.LogDebug("[ArtifactPrivacyRedactor] Could not read UserProfile folder: {Message}", ex.Message);
                userProfile = null;
            }
        }

        // 1. Replace explicit user profile paths (raw, forward-slash, and JSON-escaped double-backslash forms).
        if (!string.IsNullOrWhiteSpace(userProfile) && userProfile.Length >= 4)
        {
            string trimmedProfile = userProfile.TrimEnd('\\', '/');
            string forwardProfile = trimmedProfile.Replace('\\', '/');
            string jsonEscapedProfile = trimmedProfile.Replace("\\", "\\\\", StringComparison.Ordinal);

            result = ReplaceIgnoreCase(result, jsonEscapedProfile, RedactedUserHome);
            result = ReplaceIgnoreCase(result, trimmedProfile, RedactedUserHome);
            result = ReplaceIgnoreCase(result, forwardProfile, RedactedUserHome);
        }

        // 2. Scrub any remaining C:\Users\<name>, /home/<name>, /Users/<name> path prefixes.
        result = WindowsUserProfileRegex.Replace(result, RedactedUserHome);
        result = UnixUserProfileRegex.Replace(result, RedactedUserHome);

        // 3. Redact OS user name (avoiding ultra-short generic words < 3 chars unless explicitly overridden).
        string? userName = userNameOverride ?? SafeGetUserName(logger);
        if (!string.IsNullOrWhiteSpace(userName)
            && (userNameOverride is not null || userName.Length >= 3)
            && !IsGenericSystemUserName(userName))
        {
            result = ReplaceIdentifierToken(result, userName.Trim(), RedactedUserToken);
        }

        // 4. Redact local machine name.
        string? machineName = machineNameOverride ?? SafeGetMachineName(logger);
        if (!string.IsNullOrWhiteSpace(machineName)
            && (machineNameOverride is not null || machineName.Length >= 3)
            && !string.Equals(machineName, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            result = ReplaceIdentifierToken(result, machineName.Trim(), RedactedHostToken);
        }

        return result;
    }

    private static string ReplaceIdentifierToken(string input, string token, string replacement)
    {
        if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(token))
        {
            return input;
        }

        string pattern = $@"(?<![A-Za-z0-9]){Regex.Escape(token)}(?![A-Za-z0-9])";
        return Regex.Replace(input, pattern, replacement, RegexOptions.IgnoreCase);
    }

    private static string ReplaceIgnoreCase(string input, string target, string replacement)
    {
        if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(target))
        {
            return input;
        }

        return input.Replace(target, replacement, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGenericSystemUserName(string name) =>
        string.Equals(name, "root", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "user", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "admin", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "system", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "runner", StringComparison.OrdinalIgnoreCase);

    private static string? SafeGetUserName(ILogger? logger)
    {
        try
        {
            return Environment.UserName;
        }
        catch (Exception ex)
        {
            logger?.LogDebug("[ArtifactPrivacyRedactor] Could not read Environment.UserName: {Message}", ex.Message);
            return null;
        }
    }

    private static string? SafeGetMachineName(ILogger? logger)
    {
        try
        {
            return Environment.MachineName;
        }
        catch (Exception ex)
        {
            logger?.LogDebug("[ArtifactPrivacyRedactor] Could not read Environment.MachineName: {Message}", ex.Message);
            return null;
        }
    }
}
