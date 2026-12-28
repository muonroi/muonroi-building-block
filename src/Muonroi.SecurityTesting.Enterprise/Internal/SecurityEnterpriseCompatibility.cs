namespace Muonroi.SecurityTesting.Enterprise.Internal;

/// <summary>
/// Self-contained guard helpers owned by <c>Muonroi.SecurityTesting.Enterprise</c> so the scanner
/// carries zero compile-time or NuGet dependency on <c>Muonroi.Core.Abstractions</c>.
/// </summary>
internal static class SecurityGuard
{
    public static T NotNull<T>(T? value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        return value;
    }

    public static string NotEmpty(string? value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        return value;
    }

    [SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Self-contained Enterprise scanner carries zero Muonroi.Core.Abstractions dependency (GAP 132-1).")]
    public static T Fail<T>(string message) =>
        throw new InvalidOperationException(message);
}

/// <summary>
/// Scanner-owned copies of Muonroi JWT claim names so <c>Muonroi.SecurityTesting.Enterprise</c>
/// interoperates with any version of <c>Muonroi.Core.Abstractions</c> without referencing it.
/// </summary>
internal static class SecurityClaimConstants
{
    public const string TokenValidityKey = "token_validity_key";
    public const string UserIdentifier = "user_identifier";
    public const string Username = "user_name";
    public const string Permission = "permission";
    public const string ApiKey = "ApiKey";
    public const string TenantId = "tenant_id";
}

/// <summary>
/// Scanner-owned copies of Muonroi HTTP header names so <c>Muonroi.SecurityTesting.Enterprise</c>
/// interoperates with any version of <c>Muonroi.Core.Abstractions</c> without referencing it.
/// </summary>
internal static class SecurityHeaderConstants
{
    public const string CorrelationId = "x-correlation-id";
    public const string ApiKey = "x-api-key";
    public const string TenantId = "x-tenant-id";
}

/// <summary>
/// Structured logging convenience adapters over <see cref="ILogger"/> so <c>Muonroi.SecurityTesting.Enterprise</c>
/// uses standard <c>Microsoft.Extensions.Logging</c> with zero dependency on <c>Muonroi.Logging.Abstractions</c>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Self-contained Enterprise scanner uses Microsoft.Extensions.Logging.ILogger with zero Muonroi.Logging.Abstractions dependency (GAP 132-1).")]
internal static class SecurityLoggerExtensions
{
    public static void Debug(this ILogger logger, string messageTemplate, params object?[] args) =>
        logger.LogDebug(messageTemplate, args);

    public static void Info(this ILogger logger, string messageTemplate, params object?[] args) =>
        logger.LogInformation(messageTemplate, args);

    public static void Warn(this ILogger logger, string messageTemplate, params object?[] args) =>
        logger.LogWarning(messageTemplate, args);

    public static void Error(this ILogger logger, string messageTemplate, params object?[] args) =>
        logger.LogError(messageTemplate, args);

    public static void Error(this ILogger logger, Exception exception, string messageTemplate, params object?[] args) =>
        logger.LogError(exception, messageTemplate, args);
}
