namespace Muonroi.SecurityTesting.Auth;

/// <summary>
/// Pure-BCL <see cref="ISecurityAuthAdapter"/> for cookie- and session-based ASP.NET Core authentication schemes.
/// Supports static or dynamically resolved session cookies, optional CSRF header decoration, and single-tenant mode.
/// </summary>
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0001",
    Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public sealed class CookieSessionAuthAdapter : ISecurityAuthAdapter
{
    /// <inheritdoc />
    public string SchemeName { get; set; } = "CookieSession";

    /// <summary>
    /// Gets or sets the HTTP cookie name carrying the session or authentication ticket.
    /// Defaults to <c>.AspNetCore.Cookies</c>.
    /// </summary>
    public string CookieName { get; set; } = ".AspNetCore.Cookies";

    /// <summary>
    /// Gets or sets the optional HTTP header name used to transmit tenant identity.
    /// Set to <see langword="null"/> when no tenant header is used. Defaults to <c>X-Tenant-Id</c>.
    /// </summary>
    public string? TenantHeaderName { get; set; } = "X-Tenant-Id";

    /// <summary>
    /// Gets or sets a value indicating whether the target application is single-tenant.
    /// When <see langword="true"/>, cross-tenant and tenant header/claim mismatch personas report unsupported.
    /// </summary>
    public bool IsSingleTenant { get; set; }

    /// <summary>
    /// Gets or sets an optional static cookie value for the baseline <see cref="SecurityPersonaDescriptor.AuthorizedOwner"/> persona.
    /// </summary>
    public string? ValidOwnerCookieValue { get; set; }

    /// <summary>
    /// Gets or sets an optional synchronous factory that produces the valid session cookie value for a persona request.
    /// </summary>
    public Func<SecurityPersonaAuthRequest, string?>? ValidCookieFactory { get; set; }

    /// <summary>
    /// Gets or sets an optional asynchronous session resolver (for example signing in via
    /// <see cref="SecurityPersonaAuthRequest.HttpClient"/>) that produces a cookie value for the request.
    /// </summary>
    public Func<SecurityPersonaAuthRequest, CancellationToken, Task<string?>>? SessionResolverAsync { get; set; }

    /// <summary>
    /// Gets or sets the session cookie value for an authenticated caller with insufficient role/permissions.
    /// </summary>
    public string? InsufficientRoleCookieValue { get; set; }

    /// <summary>
    /// Gets or sets the session cookie value for a cross-tenant attacker persona.
    /// </summary>
    public string? CrossTenantCookieValue { get; set; }

    /// <summary>
    /// Gets or sets the session cookie value for an intra-tenant non-owner user persona.
    /// </summary>
    public string? IntraTenantOtherUserCookieValue { get; set; }

    /// <summary>
    /// Gets or sets an expired session cookie value used to verify expiration enforcement.
    /// </summary>
    public string? ExpiredCookieValue { get; set; }

    /// <summary>
    /// Gets or sets a revoked or logged-out session cookie value used to verify session revocation enforcement.
    /// </summary>
    public string? RevokedCookieValue { get; set; }

    /// <summary>
    /// Gets or sets a forged or tampered cookie value used for <see cref="SecurityPersonaDescriptor.TamperedAlgorithm"/> probes.
    /// When <see langword="null"/> or empty, tampered-algorithm probes report unsupported.
    /// </summary>
    public string? ForgedCookieValue { get; set; }

    /// <summary>
    /// Gets or sets an optional anti-forgery / CSRF HTTP header name (for example <c>X-CSRF-Token</c>) attached to cookie requests.
    /// </summary>
    public string? CsrfHeaderName { get; set; }

    /// <summary>
    /// Gets or sets the anti-forgery / CSRF header value attached when <see cref="CsrfHeaderName"/> is configured.
    /// </summary>
    public string? CsrfTokenValue { get; set; }

    /// <inheritdoc />
    public bool SupportsPersona(SecurityPersonaDescriptor persona)
    {
        return persona switch
        {
            SecurityPersonaDescriptor.Anonymous => true,
            SecurityPersonaDescriptor.AuthorizedOwner => HasValidOwnerSource(),
            SecurityPersonaDescriptor.ExpiredToken => !string.IsNullOrEmpty(ExpiredCookieValue),
            SecurityPersonaDescriptor.RevokedToken => !string.IsNullOrEmpty(RevokedCookieValue),
            SecurityPersonaDescriptor.TamperedAlgorithm => !string.IsNullOrEmpty(ForgedCookieValue),
            SecurityPersonaDescriptor.TenantHeaderClaimMismatch =>
                !IsSingleTenant && !string.IsNullOrWhiteSpace(TenantHeaderName) && HasValidOwnerSource(),
            SecurityPersonaDescriptor.InsufficientPermissionOrRole => !string.IsNullOrEmpty(InsufficientRoleCookieValue),
            SecurityPersonaDescriptor.CrossTenantAttacker => !IsSingleTenant && !string.IsNullOrEmpty(CrossTenantCookieValue),
            SecurityPersonaDescriptor.IntraTenantNonOwner => !string.IsNullOrEmpty(IntraTenantOtherUserCookieValue),
            _ => false
        };
    }

    /// <inheritdoc />
    public async Task<SecurityAuthEnvelope> AuthenticateAsync(
        SecurityPersonaAuthRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Persona == SecurityPersonaDescriptor.Anonymous)
        {
            return SecurityAuthEnvelope.Anonymous();
        }

        if (IsSingleTenant
            && request.Persona is SecurityPersonaDescriptor.CrossTenantAttacker or SecurityPersonaDescriptor.TenantHeaderClaimMismatch)
        {
            return SecurityAuthEnvelope.Unsupported(
                request.Persona,
                $"CookieSessionAuthAdapter is configured in single-tenant mode (IsSingleTenant=true); persona '{request.Persona}' is not applicable.");
        }

        string? cookieValue = request.Persona switch
        {
            SecurityPersonaDescriptor.AuthorizedOwner => await ResolveValidOwnerCookieAsync(request, cancellationToken).ConfigureAwait(false),
            SecurityPersonaDescriptor.TenantHeaderClaimMismatch => string.IsNullOrWhiteSpace(TenantHeaderName)
                ? null
                : await ResolveValidOwnerCookieAsync(request, cancellationToken).ConfigureAwait(false),
            SecurityPersonaDescriptor.InsufficientPermissionOrRole => InsufficientRoleCookieValue,
            SecurityPersonaDescriptor.CrossTenantAttacker => CrossTenantCookieValue,
            SecurityPersonaDescriptor.IntraTenantNonOwner => IntraTenantOtherUserCookieValue,
            SecurityPersonaDescriptor.ExpiredToken => ExpiredCookieValue,
            SecurityPersonaDescriptor.RevokedToken => RevokedCookieValue,
            SecurityPersonaDescriptor.TamperedAlgorithm => ForgedCookieValue,
            _ => null
        };

        if (string.IsNullOrEmpty(cookieValue))
        {
            string reason = request.Persona switch
            {
                SecurityPersonaDescriptor.TamperedAlgorithm =>
                    "CookieSessionAuthAdapter does not support JWT alg:none tampering unless ForgedCookieValue is configured.",
                SecurityPersonaDescriptor.TenantHeaderClaimMismatch when string.IsNullOrWhiteSpace(TenantHeaderName) =>
                    "TenantHeaderName is not configured on CookieSessionAuthAdapter.",
                _ =>
                    $"No cookie credential is configured for persona '{request.Persona}' on CookieSessionAuthAdapter."
            };

            return SecurityAuthEnvelope.Unsupported(request.Persona, reason);
        }

        string effectiveCookieName = string.IsNullOrWhiteSpace(CookieName) ? ".AspNetCore.Cookies" : CookieName;
        Dictionary<string, string> cookies = new(StringComparer.Ordinal)
        {
            [effectiveCookieName] = cookieValue
        };

        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(CsrfHeaderName) && !string.IsNullOrEmpty(CsrfTokenValue))
        {
            headers[CsrfHeaderName] = CsrfTokenValue;
        }

        bool includeTenantHeader = !IsSingleTenant && !string.IsNullOrWhiteSpace(TenantHeaderName);
        string tenantHeaderName = includeTenantHeader && TenantHeaderName is not null ? TenantHeaderName : string.Empty;
        string? tenantHeaderValue = includeTenantHeader ? (request.HeaderTenantId ?? request.TenantId) : null;

        return new SecurityAuthEnvelope
        {
            Persona = request.Persona,
            IsSupported = true,
            TenantHeaderName = tenantHeaderName,
            TenantHeaderValue = tenantHeaderValue,
            Headers = headers,
            Cookies = cookies,
            TokenIdentifier = cookieValue,
            SubjectUserId = request.UserId,
            ClaimTenantId = IsSingleTenant ? null : request.TenantId,
            RevocationRegisteredInStore = request.Persona == SecurityPersonaDescriptor.RevokedToken
        };
    }

    private bool HasValidOwnerSource()
        => SessionResolverAsync is not null
            || ValidCookieFactory is not null
            || !string.IsNullOrEmpty(ValidOwnerCookieValue);

    private async Task<string?> ResolveValidOwnerCookieAsync(
        SecurityPersonaAuthRequest request,
        CancellationToken cancellationToken)
    {
        if (SessionResolverAsync is not null)
        {
            string? resolved = await SessionResolverAsync(request, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(resolved))
            {
                return resolved;
            }
        }

        if (ValidCookieFactory is not null)
        {
            string? created = ValidCookieFactory(request);
            if (!string.IsNullOrEmpty(created))
            {
                return created;
            }
        }

        return ValidOwnerCookieValue;
    }
}
