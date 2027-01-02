using System.Net.Http;
using System.Text;

namespace Muonroi.Core.Abstractions.SecurityTesting;

/// <summary>
/// Execution context provided to built-in and user-authored <see cref="ISecurityAttackScenario"/> probes.
/// </summary>
public sealed class SecurityScenarioContext
{
    /// <summary>Gets the active in-process security test host context.</summary>
    public required ISecurityTestHostContext HostContext { get; init; }

    /// <summary>Gets the extracted five-layer API security graph.</summary>
    public required MApiSecurityGraph Graph { get; init; }

    /// <summary>Gets an <see cref="HttpClient"/> bound to the in-process test host.</summary>
    public required HttpClient Client { get; init; }

    /// <summary>Gets the active <see cref="ISecurityAuthAdapter"/>, if configured or discovered.</summary>
    public ISecurityAuthAdapter? AuthAdapter { get; init; }

    /// <summary>Gets the effective <see cref="SecurityAuditProfile"/> for the current audit run.</summary>
    public SecurityAuditProfile Profile { get; init; } = SecurityAuditProfile.MuonroiEnterprise;

    /// <summary>Gets the baseline owner tenant identifier (<c>tenant-a</c> by default).</summary>
    public string TenantAId { get; init; } = "tenant-a";

    /// <summary>Gets the cross-tenant attacker tenant identifier (<c>tenant-b</c> by default).</summary>
    public string TenantBId { get; init; } = "tenant-b";

    /// <summary>Gets the baseline owner user identifier (<c>user-a</c> by default).</summary>
    public string UserAId { get; init; } = "user-a";

    /// <summary>Gets the secondary attacker user identifier (<c>user-b</c> by default).</summary>
    public string UserBId { get; init; } = "user-b";

    /// <summary>Gets entity IDs seeded during the baseline seeding phase (keyed by route base path or entity name).</summary>
    public IReadOnlyDictionary<string, string> SeededEntityIds { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates an <see cref="HttpRequestMessage"/> authenticated as <paramref name="persona"/> using the active <see cref="AuthAdapter"/>.
    /// Returns <see langword="null"/> when the active adapter explicitly marks <paramref name="persona"/> as unsupported.
    /// </summary>
    /// <param name="method">HTTP verb.</param>
    /// <param name="relativeUri">Target relative URI.</param>
    /// <param name="persona">Security persona to authenticate as.</param>
    /// <param name="endpoint">Optional target endpoint node for role/permission synthesis.</param>
    /// <param name="jsonBody">Optional JSON request payload.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<HttpRequestMessage?> CreateAuthenticatedRequestAsync(
        HttpMethod method,
        string relativeUri,
        SecurityPersonaDescriptor persona,
        MApiSecurityEndpointNode? endpoint = null,
        string? jsonBody = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeUri);

        HttpRequestMessage request = new(method, relativeUri);
        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        if (persona == SecurityPersonaDescriptor.Anonymous || AuthAdapter is null)
        {
            return request;
        }

        if (!AuthAdapter.SupportsPersona(persona))
        {
            request.Dispose();
            return null;
        }

        (string tenantId, string? headerTenantId, string userId) = ResolveCoordinates(persona);
        MApiSecurityEndpointNode effectiveEndpoint = endpoint ?? new MApiSecurityEndpointNode
        {
            EndpointId = $"{method.Method} {relativeUri}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = method.Method,
                RouteTemplate = relativeUri
            }
        };

        IReadOnlyList<string> requiredRoles = effectiveEndpoint.EndpointAuth.Roles.Count > 0
            ? effectiveEndpoint.EndpointAuth.Roles
            : effectiveEndpoint.Mediator?.Roles ?? [];

        IReadOnlyList<string> requiredPermissions = effectiveEndpoint.EndpointAuth.Permissions.Count > 0
            ? effectiveEndpoint.EndpointAuth.Permissions
                .Select(static p => p.PermissionName)
                .Where(static n => !string.IsNullOrWhiteSpace(n))
                .ToList()
            : effectiveEndpoint.Mediator?.Permissions ?? [];

        SecurityPersonaAuthRequest authRequest = new()
        {
            Persona = persona,
            Endpoint = effectiveEndpoint,
            HostServices = HostContext.Services,
            TenantId = tenantId,
            HeaderTenantId = headerTenantId,
            UserId = userId,
            HttpClient = Client,
            RequiredRoles = requiredRoles,
            RequiredPermissions = requiredPermissions
        };

        SecurityAuthEnvelope envelope = await AuthAdapter
            .AuthenticateAsync(authRequest, cancellationToken)
            .ConfigureAwait(false);

        if (!envelope.IsSupported)
        {
            request.Dispose();
            return null;
        }

        envelope.ApplyTo(request);
        return request;
    }

    private (string TenantId, string? HeaderTenantId, string UserId) ResolveCoordinates(SecurityPersonaDescriptor persona)
    {
        return persona switch
        {
            SecurityPersonaDescriptor.TenantHeaderClaimMismatch => (TenantAId, TenantBId, UserAId),
            SecurityPersonaDescriptor.CrossTenantAttacker => (TenantBId, TenantBId, UserBId),
            SecurityPersonaDescriptor.IntraTenantNonOwner => (TenantAId, TenantAId, UserBId),
            _ => (TenantAId, TenantAId, UserAId)
        };
    }
}

/// <summary>
/// Findings and probe telemetry returned by a single <see cref="ISecurityAttackScenario"/> execution.
/// </summary>
public sealed class SecurityScenarioResult
{
    /// <summary>Gets or sets all findings raised by the scenario.</summary>
    public IReadOnlyList<MSecurityFinding> Findings { get; init; } = [];

    /// <summary>Gets or sets the number of live HTTP/runtime probes executed by the scenario.</summary>
    public int ProbesExecuted { get; init; }
}

/// <summary>
/// Pluggable business-logic security attack scenario executed by <c>SecurityAuditOrchestrator</c>
/// (OSS and Enterprise) against the in-process security test host.
/// </summary>
public interface ISecurityAttackScenario
{
    /// <summary>Gets the concise scenario name (for example <c>QuotaRaceConditionPack</c>).</summary>
    string Name { get; }

    /// <summary>Gets the canonical rule identifier emitted by this scenario (for example <c>MSEC201</c>).</summary>
    string RuleId { get; }

    /// <summary>
    /// Executes the business-logic attack probes against the target application host.
    /// </summary>
    /// <param name="context">Active scenario execution context with graph, host services, client, and auth adapter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<SecurityScenarioResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default);
}
