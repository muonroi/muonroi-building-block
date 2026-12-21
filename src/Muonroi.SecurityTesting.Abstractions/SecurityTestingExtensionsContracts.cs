using Microsoft.Extensions.DependencyInjection;

namespace Muonroi.Core.Abstractions.SecurityTesting;

/// <summary>
/// Exception thrown when a security audit completes with one or more unsuppressed blocking findings.
/// </summary>
public sealed class SecurityAuditFailedException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityAuditFailedException"/> class.
    /// </summary>
    /// <param name="message">Formatted failure summary listing blocking findings.</param>
    /// <param name="report">Optional consolidated audit report.</param>
    public SecurityAuditFailedException(string message, MSecurityAuditReport? report = null)
        : base(message)
    {
        Report = report;
    }

    /// <summary>Gets the optional audit report associated with the failure.</summary>
    public MSecurityAuditReport? Report { get; }
}

/// <summary>
/// Pluggable host customizer discovered or registered with <c>MuonroiSecurityWebAppFactory</c>
/// to wire ecosystem-specific test spies or logging without coupling core <c>Muonroi.SecurityTesting</c>
/// to external frameworks (for example implemented by <c>Muonroi.SecurityTesting.Extensions.Muonroi</c>).
/// </summary>
public interface ISecurityHostCustomizer
{
    /// <summary>
    /// Configures test services inside the in-process web application host.
    /// </summary>
    /// <param name="services">Target test service collection.</param>
    /// <param name="hostProperties">Mutable property bag shared with the host context and spies.</param>
    void ConfigureTestServices(IServiceCollection services, IDictionary<string, object?> hostProperties);
}

/// <summary>
/// Running ephemeral database container handle managed for the lifetime of a security test host.
/// </summary>
public interface ISecurityDatabaseContainerHandle : IAsyncDisposable, IDisposable
{
    /// <summary>Gets the ADO.NET / EF Core connection string for the running database container.</summary>
    string ConnectionString { get; }
}

/// <summary>
/// Pluggable container database provider (for example implemented by <c>Muonroi.SecurityTesting.Testcontainers</c>)
/// so core <c>Muonroi.SecurityTesting</c> remains free of Docker/Testcontainers dependencies by default.
/// </summary>
public interface ISecurityDatabaseContainerProvider
{
    /// <summary>
    /// Returns <see langword="true"/> when this provider supports <paramref name="providerName"/>
    /// (for example <c>"PostgreSql"</c> or <c>"SqlServer"</c>).
    /// </summary>
    /// <param name="providerName">Normalized database provider key.</param>
    bool CanHandle(string providerName);

    /// <summary>
    /// Provisions and starts an ephemeral database container for the specified provider and Docker image.
    /// </summary>
    /// <param name="providerName">Normalized database provider key (<c>"PostgreSql"</c> or <c>"SqlServer"</c>).</param>
    /// <param name="imageName">Docker image tag.</param>
    ISecurityDatabaseContainerHandle Start(string providerName, string imageName);
}
