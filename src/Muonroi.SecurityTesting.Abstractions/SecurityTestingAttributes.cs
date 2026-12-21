using System.Diagnostics.CodeAnalysis;

namespace Muonroi.Core.Abstractions.SecurityTesting;

/// <summary>
/// Explicitly declares an API controller or action as intentionally public (anonymous access allowed)
/// with a mandatory security justification recorded in the security audit graph and SARIF report.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency abstractions package uses standard ArgumentException guards.")]
public sealed class MPublicEndpointAttribute : Attribute
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MPublicEndpointAttribute"/> class.
    /// </summary>
    /// <param name="reason">Mandatory business or technical justification for exposing the endpoint anonymously.</param>
    public MPublicEndpointAttribute(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Reason for public endpoint cannot be null or whitespace.", nameof(reason));
        Reason = reason;
    }

    /// <summary>
    /// Gets the mandatory justification for allowing unauthenticated access.
    /// </summary>
    public string Reason { get; }
}

/// <summary>
/// Marks an API controller or action as owner-scoped within a tenant, instructing the runtime security
/// audit engine to verify intra-tenant Broken Object Level Authorization (BOLA) between distinct users
/// in the same tenant (for example comparing <c>CreatorUserId</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class MOwnerScopedAttribute : Attribute
{
    /// <summary>
    /// Gets or sets the entity property name storing the owning user identifier. Defaults to <c>CreatorUserId</c>.
    /// </summary>
    public string OwnerPropertyName { get; set; } = "CreatorUserId";

    /// <summary>
    /// Gets or sets the route parameter name carrying the target entity identifier. Defaults to <c>id</c>.
    /// </summary>
    public string RouteParameterName { get; set; } = "id";
}
