using System.Net.Http;
using System.Net.Http.Headers;

namespace Muonroi.Core.Abstractions.SecurityTesting;

/// <summary>
/// Controls which posture rules and multi-tenant/ecosystem probes are enforced during a security audit.
/// </summary>
public enum SecurityAuditProfile
{
    /// <summary>
    /// Full Muonroi Enterprise multi-tenant posture (default): enforces tenant-claim requirements,
    /// Muonroi deep-trace checks, cross-tenant BOLA, and all 7+1 personas.
    /// </summary>
    MuonroiEnterprise = 0,

    /// <summary>
    /// Standard ASP.NET Core multi-tenant or modular API posture: suppresses Muonroi-only diagnostics rules
    /// when Muonroi diagnostics are not registered and honors recognized custom authentication gates.
    /// </summary>
    StandardAspNetCore = 1,

    /// <summary>
    /// Single-tenant ASP.NET Core API posture: disables tenant-claim <c>MSEC004</c> checks,
    /// <c>TenantHeaderClaimMismatch</c> probes, and cross-tenant BOLA probes while retaining all authentication,
    /// BFLA, intra-tenant owner BOLA, Mass Assignment, and IAST sink checks.
    /// </summary>
    SingleTenant = 2
}

/// <summary>
/// Framework-agnostic persona identifiers used by <see cref="ISecurityAuthAdapter"/> implementations.
/// Numeric values align 1:1 with <c>SecurityPersonaKind</c> in <c>Muonroi.SecurityTesting.Enterprise</c>.
/// </summary>
public enum SecurityPersonaDescriptor
{
    /// <summary>Baseline valid owner persona (<c>TenantA_UserA</c>) possessing required roles/permissions.</summary>
    AuthorizedOwner = 0,

    /// <summary>Unauthenticated caller without credentials.</summary>
    Anonymous = 1,

    /// <summary>Caller presenting an expired credential (JWT, session cookie, or API key).</summary>
    ExpiredToken = 2,

    /// <summary>Caller presenting a revoked or logged-out credential.</summary>
    RevokedToken = 3,

    /// <summary>Caller presenting a tampered or unsigned token (for example JWT <c>alg: none</c> or forged cookie).</summary>
    TamperedAlgorithm = 4,

    /// <summary>Caller presenting valid credentials for Tenant A paired with a conflicting Tenant B header.</summary>
    TenantHeaderClaimMismatch = 5,

    /// <summary>Caller authenticated in Tenant A lacking a required role, policy, or permission.</summary>
    InsufficientPermissionOrRole = 6,

    /// <summary>Cross-tenant attacker (<c>TenantB_UserB</c>) targeting a Tenant A resource.</summary>
    CrossTenantAttacker = 7,

    /// <summary>Intra-tenant non-owner (<c>TenantA_UserB</c>) targeting a resource owned by <c>user-a</c>.</summary>
    IntraTenantNonOwner = 8
}

/// <summary>
/// Input context passed to <see cref="ISecurityAuthAdapter.AuthenticateAsync"/> to produce persona credentials.
/// </summary>
public sealed class SecurityPersonaAuthRequest
{
    /// <summary>Gets the target persona to authenticate as.</summary>
    public required SecurityPersonaDescriptor Persona { get; init; }

    /// <summary>Gets the target scanned API endpoint node.</summary>
    public required MApiSecurityEndpointNode Endpoint { get; init; }

    /// <summary>Gets the target in-process host <see cref="IServiceProvider"/>.</summary>
    public required IServiceProvider HostServices { get; init; }

    /// <summary>Gets the logical tenant identifier for the persona's credential.</summary>
    public required string TenantId { get; init; }

    /// <summary>Gets the tenant header value to attach to the outbound HTTP request, if applicable.</summary>
    public string? HeaderTenantId { get; init; }

    /// <summary>Gets the logical user identifier for the persona.</summary>
    public required string UserId { get; init; }

    /// <summary>Gets an optional in-process <see cref="HttpClient"/> that session/cookie adapters can call to sign in.</summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>Gets required roles discovered on the target endpoint (for example from <c>[Authorize(Roles = "...")]</c>).</summary>
    public IReadOnlyList<string> RequiredRoles { get; init; } = [];

    /// <summary>Gets required permissions discovered on the target endpoint.</summary>
    public IReadOnlyList<string> RequiredPermissions { get; init; } = [];
}

/// <summary>
/// Transport-agnostic credential envelope produced by an <see cref="ISecurityAuthAdapter"/> and applied to an <see cref="HttpRequestMessage"/>.
/// Supports Bearer tokens, custom HTTP headers, cookies, and query parameters, plus explicit unsupported-persona signaling to avoid false positives.
/// </summary>
public sealed class SecurityAuthEnvelope
{
    /// <summary>Gets the persona represented by this envelope.</summary>
    public required SecurityPersonaDescriptor Persona { get; init; }

    /// <summary>
    /// Gets a value indicating whether the active authentication scheme supports probing this persona.
    /// When <see langword="false"/>, the attack runner skips the inapplicable probe cleanly without emitting false-positive noise.
    /// </summary>
    public bool IsSupported { get; init; } = true;

    /// <summary>Gets an optional diagnostic explanation when <see cref="IsSupported"/> is <see langword="false"/>.</summary>
    public string? UnsupportedReason { get; init; }

    /// <summary>Gets the raw Bearer token, if using Bearer authentication.</summary>
    public string? BearerToken { get; init; }

    /// <summary>Gets the HTTP header name used to transmit tenant identity. Defaults to <c>X-Tenant-Id</c>.</summary>
    public string TenantHeaderName { get; init; } = "X-Tenant-Id";

    /// <summary>Gets the tenant HTTP header value to attach, if any.</summary>
    public string? TenantHeaderValue { get; init; }

    /// <summary>Gets arbitrary HTTP headers to attach (for example <c>X-Api-Key</c>, <c>X-Session-Id</c>, or <c>X-CSRF-Token</c>).</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets HTTP cookies to attach in the <c>Cookie</c> request header (for example <c>.AspNetCore.Cookies</c> or <c>sid</c>).</summary>
    public IReadOnlyDictionary<string, string> Cookies { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets optional query string parameters to append to the request URI (for example <c>api_key</c>).</summary>
    public IReadOnlyDictionary<string, string> QueryParameters { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets the token or session identifier (such as JWT <c>jti</c> or session ID), if any.</summary>
    public string? TokenIdentifier { get; init; }

    /// <summary>Gets the subject user identifier embedded in the credential, if any.</summary>
    public string? SubjectUserId { get; init; }

    /// <summary>Gets the tenant identifier embedded in the credential, if any.</summary>
    public string? ClaimTenantId { get; init; }

    /// <summary>Gets a value indicating whether <see cref="TokenIdentifier"/> was actively registered as revoked in the host store.</summary>
    public bool RevocationRegisteredInStore { get; init; }

    /// <summary>
    /// Gets verifiable runtime evidence proving that this <see cref="SecurityPersonaDescriptor.RevokedToken"/>
    /// credential was accepted prior to revocation and was actively revoked (via a 2xx HTTP revocation endpoint
    /// call or a verified entry in the application's own revocation store). A bare
    /// <see cref="RevocationRegisteredInStore"/> flag without this proof is never sufficient for <c>MSEC101</c> Critical.
    /// </summary>
    public SecurityTokenRevocationProof? RevocationProof { get; init; }

    /// <summary>Gets the roles explicitly granted to this persona (from seed, token claims, or auth adapter), used in <c>MSEC102</c> evidence and granted-right checks.</summary>
    public IReadOnlyList<string> GrantedRoles { get; init; } = [];

    /// <summary>Gets the fine-grained permissions explicitly granted to this persona (from seed, token claims, or auth adapter), used in <c>MSEC102</c> evidence and granted-right checks.</summary>
    public IReadOnlyList<string> GrantedPermissions { get; init; } = [];

    /// <summary>Creates an anonymous (unauthenticated) credential envelope.</summary>
    public static SecurityAuthEnvelope Anonymous() => new()
    {
        Persona = SecurityPersonaDescriptor.Anonymous,
        IsSupported = true
    };

    /// <summary>Creates an explicit unsupported-persona envelope so the runner skips inapplicable probes cleanly.</summary>
    /// <param name="persona">The inapplicable persona.</param>
    /// <param name="reason">Human-readable explanation (for example <c>CookieSession auth does not use JWT alg:none</c>).</param>
    public static SecurityAuthEnvelope Unsupported(SecurityPersonaDescriptor persona, string reason) => new()
    {
        Persona = persona,
        IsSupported = false,
        UnsupportedReason = reason
    };

    /// <summary>
    /// Applies all headers, cookies, Bearer tokens, tenant headers, and query parameters in this envelope to <paramref name="request"/>.
    /// </summary>
    /// <param name="request">The outbound <see cref="HttpRequestMessage"/> to decorate.</param>
    public void ApplyTo(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);

        request.Headers.Authorization = null;
        _ = request.Headers.Remove("X-Tenant-Id");
        if (!string.IsNullOrWhiteSpace(TenantHeaderName))
        {
            _ = request.Headers.Remove(TenantHeaderName);
        }

        if (!string.IsNullOrEmpty(BearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", BearerToken);
        }

        if (!string.IsNullOrWhiteSpace(TenantHeaderValue) && !string.IsNullOrWhiteSpace(TenantHeaderName))
        {
            request.Headers.TryAddWithoutValidation(TenantHeaderName, TenantHeaderValue);
        }

        if (Headers.Count > 0)
        {
            foreach (KeyValuePair<string, string> header in Headers)
            {
                if (string.IsNullOrWhiteSpace(header.Key))
                {
                    continue;
                }

                _ = request.Headers.Remove(header.Key);
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        if (Cookies.Count > 0)
        {
            _ = request.Headers.Remove("Cookie");
            string cookieHeader = string.Join(
                "; ",
                Cookies
                    .Where(static kv => !string.IsNullOrWhiteSpace(kv.Key))
                    .Select(static kv => $"{kv.Key}={kv.Value}"));
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            }
        }

        if (QueryParameters.Count > 0 && request.RequestUri is not null)
        {
            string existing = request.RequestUri.OriginalString;
            string separator = existing.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            string appended = string.Join(
                "&",
                QueryParameters
                    .Where(static kv => !string.IsNullOrWhiteSpace(kv.Key))
                    .Select(static kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value ?? string.Empty)}"));
            if (!string.IsNullOrEmpty(appended))
            {
                request.RequestUri = new Uri(
                    existing + separator + appended,
                    request.RequestUri.IsAbsoluteUri ? UriKind.Absolute : UriKind.Relative);
            }
        }
    }
}

/// <summary>
/// Pluggable authentication adapter enabling <c>Muonroi.SecurityTesting</c> and <c>Muonroi.SecurityTesting.Enterprise</c>
/// to audit any ASP.NET Core authentication architecture (JWT Bearer, Cookie/Session, API Key, OIDC, or custom middleware)
/// without assuming Muonroi Auth or permission bitmasks.
/// </summary>
public interface ISecurityAuthAdapter
{
    /// <summary>Gets a short diagnostic name for the authentication scheme (for example <c>JwtBearer</c>, <c>CookieSession</c>, <c>ApiKey</c>).</summary>
    string SchemeName { get; }

    /// <summary>
    /// Returns <see langword="true"/> when this adapter can meaningfully construct credentials for <paramref name="persona"/>.
    /// Returning <see langword="false"/> suppresses inapplicable probes (eliminating model-mismatch noise).
    /// </summary>
    /// <param name="persona">The security persona to check.</param>
    bool SupportsPersona(SecurityPersonaDescriptor persona);

    /// <summary>
    /// Produces the <see cref="SecurityAuthEnvelope"/> for the requested persona and endpoint.
    /// </summary>
    /// <param name="request">The persona, endpoint, host services, and tenant/user coordinates.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<SecurityAuthEnvelope> AuthenticateAsync(
        SecurityPersonaAuthRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Attempts to re-establish or refresh the <see cref="SecurityPersonaDescriptor.AuthorizedOwner"/> session
    /// after a session-terminating endpoint (for example logout or session invalidation) revoked it during probing.
    /// </summary>
    /// <param name="hostServices">The target in-process host <see cref="IServiceProvider"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when the owner session was recovered; otherwise <see langword="false"/>.</returns>
    Task<bool> TryRecoverOwnerSessionAsync(
        IServiceProvider hostServices,
        CancellationToken cancellationToken = default) => Task.FromResult(false);
}

/// <summary>
/// Verifiable runtime evidence that a <see cref="SecurityPersonaDescriptor.RevokedToken"/> credential was
/// accepted prior to revocation and was actively revoked via either (a) a real HTTP revocation endpoint
/// returning 2xx or (b) a verified entry in the application's own revocation store.
/// </summary>
/// <param name="ProofKind">Canonical proof source (<c>LiveRevocationEndpoint</c> or <c>HostTokenRevocationStore</c>).</param>
/// <param name="PreRevocationEndpointId">Endpoint that accepted the token with HTTP 2xx prior to revocation.</param>
/// <param name="PreRevocationStatusCode">Observed HTTP 2xx status code prior to revocation.</param>
/// <param name="RevocationEndpointId">Optional revocation/logout endpoint invoked to revoke the token.</param>
/// <param name="RevocationStatusCode">Optional HTTP 2xx status code returned by the revocation endpoint.</param>
/// <param name="StoreEvidence">Optional description of the verified revocation record in the application's own store.</param>
/// <param name="TokenIdentifier">Optional token/session identifier (for example JWT <c>jti</c>) that was revoked.</param>
public sealed record SecurityTokenRevocationProof(
    string ProofKind,
    string? PreRevocationEndpointId,
    int PreRevocationStatusCode,
    string? RevocationEndpointId = null,
    int? RevocationStatusCode = null,
    string? StoreEvidence = null,
    string? TokenIdentifier = null)
{
    /// <summary>
    /// Gets a value indicating whether this proof contains BOTH pre-revocation 2xx acceptance AND
    /// concrete revocation evidence (either a 2xx revocation HTTP response or a verified store entry).
    /// </summary>
    public bool IsValid =>
        PreRevocationStatusCode is >= 200 and < 300
        && ((RevocationStatusCode is >= 200 and < 300 && !string.IsNullOrWhiteSpace(RevocationEndpointId))
            || !string.IsNullOrWhiteSpace(StoreEvidence));

    /// <summary>Formats a concise deterministic summary for <c>MSEC101</c> / <c>MSEC303</c> finding evidence.</summary>
    public string FormatEvidence()
    {
        string pre = $"{PreRevocationEndpointId ?? "unknown"}->{PreRevocationStatusCode}";
        string rev = RevocationStatusCode.HasValue && !string.IsNullOrWhiteSpace(RevocationEndpointId)
            ? $"Revoke={RevocationEndpointId}->{RevocationStatusCode.Value}"
            : $"Store={StoreEvidence ?? "none"}";
        string jti = !string.IsNullOrWhiteSpace(TokenIdentifier) ? $"; TokenId={TokenIdentifier}" : string.Empty;
        return $"{ProofKind}(PreRevoke={pre}; {rev}{jti})";
    }
}
