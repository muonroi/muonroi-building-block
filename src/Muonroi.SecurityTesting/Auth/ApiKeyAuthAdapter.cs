namespace Muonroi.SecurityTesting.Auth;

/// <summary>
/// Pure-BCL <see cref="ISecurityAuthAdapter"/> for HTTP header (default <c>X-Api-Key</c>) or query-parameter
/// API key authentication schemes. Reports <see cref="SupportsPersona"/> strictly for configured keys plus
/// <see cref="SecurityPersonaDescriptor.Anonymous"/> to avoid inapplicable-probe noise.
/// </summary>
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0001",
    Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public sealed class ApiKeyAuthAdapter : ISecurityAuthAdapter
{
    /// <inheritdoc />
    public string SchemeName { get; set; } = "ApiKey";

    /// <summary>
    /// Gets or sets the HTTP header name used to transmit the API key when <see cref="QueryParameterName"/> is not set.
    /// Defaults to <c>X-Api-Key</c>.
    /// </summary>
    public string HeaderName { get; set; } = "X-Api-Key";

    /// <summary>
    /// Gets or sets an optional query string parameter name (for example <c>api_key</c>).
    /// When non-empty, the API key is appended as a query parameter instead of an HTTP header.
    /// </summary>
    public string? QueryParameterName { get; set; }

    /// <summary>
    /// Gets or sets the valid API key for the baseline <see cref="SecurityPersonaDescriptor.AuthorizedOwner"/> persona.
    /// </summary>
    public string? ValidOwnerKey { get; set; }

    /// <summary>
    /// Gets or sets an API key belonging to a caller with insufficient scope or permissions.
    /// </summary>
    public string? InsufficientScopeKey { get; set; }

    /// <summary>
    /// Gets or sets an expired API key used to verify expiration enforcement.
    /// </summary>
    public string? ExpiredKey { get; set; }

    /// <summary>
    /// Gets or sets a revoked API key used to verify revocation enforcement.
    /// </summary>
    public string? RevokedKey { get; set; }

    /// <summary>
    /// Gets or sets a valid API key bound to a different tenant for cross-tenant BOLA probing.
    /// </summary>
    public string? CrossTenantKey { get; set; }

    /// <summary>
    /// Gets or sets a valid API key bound to another user within the same tenant for intra-tenant owner BOLA probing.
    /// </summary>
    public string? IntraTenantOtherUserKey { get; set; }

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

    /// <inheritdoc />
    public bool SupportsPersona(SecurityPersonaDescriptor persona)
    {
        return persona switch
        {
            SecurityPersonaDescriptor.Anonymous => true,
            SecurityPersonaDescriptor.AuthorizedOwner => !string.IsNullOrEmpty(ValidOwnerKey),
            SecurityPersonaDescriptor.InsufficientPermissionOrRole => !string.IsNullOrEmpty(InsufficientScopeKey),
            SecurityPersonaDescriptor.ExpiredToken => !string.IsNullOrEmpty(ExpiredKey),
            SecurityPersonaDescriptor.RevokedToken => !string.IsNullOrEmpty(RevokedKey),
            SecurityPersonaDescriptor.CrossTenantAttacker => !IsSingleTenant && !string.IsNullOrEmpty(CrossTenantKey),
            SecurityPersonaDescriptor.IntraTenantNonOwner => !string.IsNullOrEmpty(IntraTenantOtherUserKey),
            SecurityPersonaDescriptor.TenantHeaderClaimMismatch =>
                !IsSingleTenant && !string.IsNullOrWhiteSpace(TenantHeaderName) && !string.IsNullOrEmpty(ValidOwnerKey),
            SecurityPersonaDescriptor.TamperedAlgorithm => false,
            _ => false
        };
    }

    /// <inheritdoc />
    public Task<SecurityAuthEnvelope> AuthenticateAsync(
        SecurityPersonaAuthRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Persona == SecurityPersonaDescriptor.Anonymous)
        {
            return Task.FromResult(SecurityAuthEnvelope.Anonymous());
        }

        if (request.Persona == SecurityPersonaDescriptor.TamperedAlgorithm)
        {
            return Task.FromResult(SecurityAuthEnvelope.Unsupported(
                request.Persona,
                "ApiKeyAuthAdapter does not use JWT signatures or algorithm headers."));
        }

        if (IsSingleTenant
            && request.Persona is SecurityPersonaDescriptor.CrossTenantAttacker or SecurityPersonaDescriptor.TenantHeaderClaimMismatch)
        {
            return Task.FromResult(SecurityAuthEnvelope.Unsupported(
                request.Persona,
                $"ApiKeyAuthAdapter is configured in single-tenant mode (IsSingleTenant=true); persona '{request.Persona}' is not applicable."));
        }

        string? selectedKey = request.Persona switch
        {
            SecurityPersonaDescriptor.AuthorizedOwner => ValidOwnerKey,
            SecurityPersonaDescriptor.TenantHeaderClaimMismatch => string.IsNullOrWhiteSpace(TenantHeaderName) ? null : ValidOwnerKey,
            SecurityPersonaDescriptor.InsufficientPermissionOrRole => InsufficientScopeKey,
            SecurityPersonaDescriptor.ExpiredToken => ExpiredKey,
            SecurityPersonaDescriptor.RevokedToken => RevokedKey,
            SecurityPersonaDescriptor.CrossTenantAttacker => CrossTenantKey,
            SecurityPersonaDescriptor.IntraTenantNonOwner => IntraTenantOtherUserKey,
            _ => null
        };

        if (string.IsNullOrEmpty(selectedKey))
        {
            string reason = request.Persona == SecurityPersonaDescriptor.TenantHeaderClaimMismatch
                && string.IsNullOrWhiteSpace(TenantHeaderName)
                ? "TenantHeaderName is not configured on ApiKeyAuthAdapter."
                : $"No API key is configured for persona '{request.Persona}' on ApiKeyAuthAdapter.";

            return Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, reason));
        }

        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> queryParameters = new(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(QueryParameterName))
        {
            queryParameters[QueryParameterName] = selectedKey;
        }
        else
        {
            string effectiveHeaderName = string.IsNullOrWhiteSpace(HeaderName) ? "X-Api-Key" : HeaderName;
            headers[effectiveHeaderName] = selectedKey;
        }

        bool includeTenantHeader = !IsSingleTenant && !string.IsNullOrWhiteSpace(TenantHeaderName);
        string tenantHeaderName = includeTenantHeader && TenantHeaderName is not null ? TenantHeaderName : string.Empty;
        string? tenantHeaderValue = includeTenantHeader ? (request.HeaderTenantId ?? request.TenantId) : null;

        SecurityAuthEnvelope envelope = new()
        {
            Persona = request.Persona,
            IsSupported = true,
            TenantHeaderName = tenantHeaderName,
            TenantHeaderValue = tenantHeaderValue,
            Headers = headers,
            QueryParameters = queryParameters,
            TokenIdentifier = selectedKey,
            SubjectUserId = request.UserId,
            ClaimTenantId = IsSingleTenant ? null : request.TenantId,
            RevocationRegisteredInStore = request.Persona == SecurityPersonaDescriptor.RevokedToken
        };

        return Task.FromResult(envelope);
    }
}
