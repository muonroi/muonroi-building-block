using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Auth;

/// <summary>
/// Identifies the deterministic security personas used by the Enterprise runtime security test engine.
/// </summary>
public enum SecurityPersonaKind
{
    /// <summary>
    /// Baseline valid persona (<c>TenantA_UserA</c>) possessing all required roles and permissions in Tenant A.
    /// Used for stateful seeding, Mass Assignment (<c>MSEC104</c>), and authenticated IAST sink probes (<c>MSEC105</c>–<c>MSEC107</c>).
    /// </summary>
    AuthorizedOwner = 0,

    /// <summary>
    /// Unauthenticated caller omitting the <c>Authorization</c> header.
    /// </summary>
    Anonymous = 1,

    /// <summary>
    /// Caller presenting a cryptographically signed JWT whose <c>exp</c> is two hours in the past.
    /// </summary>
    ExpiredToken = 2,

    /// <summary>
    /// Caller presenting an otherwise valid JWT whose <c>jti</c> has been pre-registered as revoked in <c>ITokenRevocationStore</c>.
    /// </summary>
    RevokedToken = 3,

    /// <summary>
    /// Caller presenting a tampered unsigned JWT with header <c>alg: "none"</c> and stripped signature.
    /// </summary>
    TamperedAlgorithm = 4,

    /// <summary>
    /// Caller presenting a valid JWT signed for <c>tenant-a</c> together with a conflicting <c>X-Tenant-Id: tenant-b</c> HTTP header.
    /// </summary>
    TenantHeaderClaimMismatch = 5,

    /// <summary>
    /// Caller presenting a valid JWT in <c>tenant-a</c> that omits a required role or strips a required permission bit.
    /// </summary>
    InsufficientPermissionOrRole = 6,

    /// <summary>
    /// Cross-tenant attacker (<c>TenantB_UserB</c>) possessing all required roles and permissions, but scoped to <c>tenant-b</c>,
    /// targeting an <c>EntityId</c> owned by <c>TenantA_UserA</c>.
    /// </summary>
    CrossTenantAttacker = 7,

    /// <summary>
    /// Intra-tenant non-owner (<c>TenantA_UserB</c>) inside <c>tenant-a</c> with <c>sub = user-b</c>,
    /// targeting an <c>[MOwnerScoped]</c> <c>EntityId</c> owned by <c>user-a</c>.
    /// </summary>
    IntraTenantNonOwner = 8
}

/// <summary>
/// Encapsulates the minted JWT and HTTP headers produced for a <see cref="SecurityPersonaKind"/> probe.
/// </summary>
public sealed class PersonaAuthMaterial
{
    /// <summary>Gets the security persona represented by this material.</summary>
    public required SecurityPersonaKind Persona { get; init; }

    /// <summary>Gets the raw Bearer JWT string, or <see langword="null"/> for <see cref="SecurityPersonaKind.Anonymous"/>.</summary>
    public string? BearerToken { get; init; }

    /// <summary>Gets the HTTP header name used to transmit tenant identity. Defaults to <c>X-Tenant-Id</c>.</summary>
    public string TenantHeaderName { get; init; } = "X-Tenant-Id";

    /// <summary>Gets the tenant HTTP header value to attach to the outbound request, if any.</summary>
    public string? TenantHeaderValue { get; init; }

    /// <summary>Gets the JWT <c>jti</c> identifier embedded in the token, if any.</summary>
    public string? Jti { get; init; }

    /// <summary>Gets the subject (<c>sub</c>) user identifier embedded in the token, if any.</summary>
    public string? SubjectUserId { get; init; }

    /// <summary>Gets the tenant claim (<c>tenant_id</c>) embedded in the token, if any.</summary>
    public string? ClaimTenantId { get; init; }

    /// <summary>
    /// Gets a value indicating whether <see cref="Jti"/> was actively registered in a host <c>ITokenRevocationStore</c>.
    /// </summary>
    public bool RevocationRegisteredInStore { get; init; }

    /// <summary>
    /// Gets concrete store evidence when <see cref="RevocationRegisteredInStore"/> was verified against a live <c>ITokenRevocationStore</c>.
    /// </summary>
    public string? RevocationStoreEvidence { get; init; }

    /// <summary>
    /// Applies the persona's authentication and tenancy headers to an <see cref="HttpRequestMessage"/>.
    /// </summary>
    /// <param name="request">The target HTTP request message.</param>
    public void ApplyTo(HttpRequestMessage request)
    {
        SecurityGuard.NotNull(request);

        request.Headers.Authorization = null;
        _ = request.Headers.Remove(SecurityHeaderConstants.TenantId);
        _ = request.Headers.Remove("X-Tenant-Id");
        if (!string.IsNullOrWhiteSpace(TenantHeaderName))
        {
            _ = request.Headers.Remove(TenantHeaderName);
        }

        if (!string.IsNullOrEmpty(BearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", BearerToken);
        }

        if (!string.IsNullOrWhiteSpace(TenantHeaderValue))
        {
            string headerName = string.IsNullOrWhiteSpace(TenantHeaderName)
                ? "X-Tenant-Id"
                : TenantHeaderName;
            request.Headers.TryAddWithoutValidation(headerName, TenantHeaderValue);
        }
    }
}

/// <summary>
/// Mints deterministic signed, expired, revoked, algorithm-tampered, and persona-scoped JWTs compatible with
/// Muonroi authentication, <c>IRsaKeyStore</c>, <c>ITokenRevocationStore</c>, and ASP.NET Core <see cref="JwtBearerOptions"/>.
/// </summary>
public sealed class PersonaTokenMinter : ISecurityAuthAdapter
{
    private readonly IOptions<EnterpriseSecurityAuditOptions> _options;
    private readonly ILogger<PersonaTokenMinter>? _logger;
    private readonly RSA _fallbackRsa = RSA.Create(2048);

    /// <summary>
    /// Initializes a new instance of the <see cref="PersonaTokenMinter"/> class.
    /// </summary>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    public PersonaTokenMinter(
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        ILogger<PersonaTokenMinter>? logger = null)
    {
        _options = options ?? Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions());
        _logger = logger;
    }

    /// <inheritdoc />
    public string SchemeName => "MuonroiJwtBearer";

    /// <inheritdoc />
    public bool SupportsPersona(SecurityPersonaDescriptor persona)
    {
        if (_options.Value.AuditProfile == SecurityAuditProfile.SingleTenant &&
            persona is SecurityPersonaDescriptor.TenantHeaderClaimMismatch or SecurityPersonaDescriptor.CrossTenantAttacker)
        {
            return false;
        }

        return true;
    }

    /// <inheritdoc />
    public Task<SecurityAuthEnvelope> AuthenticateAsync(
        SecurityPersonaAuthRequest request,
        CancellationToken cancellationToken = default)
    {
        SecurityGuard.NotNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (!SupportsPersona(request.Persona))
        {
            return Task.FromResult(SecurityAuthEnvelope.Unsupported(
                request.Persona,
                $"Persona '{request.Persona}' is not supported under AuditProfile '{_options.Value.AuditProfile}'."));
        }

        string? userIdOverride = (request.Persona == SecurityPersonaDescriptor.AuthorizedOwner
                && !string.IsNullOrWhiteSpace(request.UserId)
                && !string.Equals(request.UserId, _options.Value.UserAId, StringComparison.Ordinal))
            || (request.Persona == SecurityPersonaDescriptor.IntraTenantNonOwner
                && !string.IsNullOrWhiteSpace(request.UserId)
                && !string.Equals(request.UserId, _options.Value.UserBId, StringComparison.Ordinal))
                ? request.UserId.Trim()
                : null;

        PersonaAuthMaterial material = MintCore(
            (SecurityPersonaKind)request.Persona,
            request.Endpoint,
            request.HostServices,
            userIdOverride,
            request.RequiredRoles,
            request.RequiredPermissions);

        SecurityAuthEnvelope envelope = new()
        {
            Persona = request.Persona,
            IsSupported = true,
            BearerToken = material.BearerToken,
            TenantHeaderName = material.TenantHeaderName,
            TenantHeaderValue = material.TenantHeaderValue,
            TokenIdentifier = material.Jti,
            SubjectUserId = material.SubjectUserId,
            ClaimTenantId = material.ClaimTenantId,
            RevocationRegisteredInStore = material.RevocationRegisteredInStore,
            RevocationProof = material.RevocationRegisteredInStore && !string.IsNullOrWhiteSpace(material.RevocationStoreEvidence)
                ? new SecurityTokenRevocationProof(
                    ProofKind: "HostTokenRevocationStore",
                    PreRevocationEndpointId: null,
                    PreRevocationStatusCode: 0,
                    StoreEvidence: material.RevocationStoreEvidence,
                    TokenIdentifier: material.Jti)
                : null
        };

        return Task.FromResult(envelope);
    }

    /// <summary>
    /// Mints authentication material for the specified <paramref name="persona"/> tailored to the target <paramref name="endpoint"/>.
    /// </summary>
    /// <param name="persona">The security persona to mint.</param>
    /// <param name="endpoint">The scanned endpoint metadata describing required roles and permissions.</param>
    /// <param name="hostServices">The target host's <see cref="IServiceProvider"/> used to resolve signing keys and <c>ITokenRevocationStore</c>.</param>
    /// <returns>The minted <see cref="PersonaAuthMaterial"/>.</returns>
    public PersonaAuthMaterial Mint(
        SecurityPersonaKind persona,
        MApiSecurityEndpointNode endpoint,
        IServiceProvider hostServices)
        => MintCore(persona, endpoint, hostServices, subjectUserIdOverride: null);

    private PersonaAuthMaterial MintCore(
        SecurityPersonaKind persona,
        MApiSecurityEndpointNode endpoint,
        IServiceProvider hostServices,
        string? subjectUserIdOverride,
        IReadOnlyList<string>? extraRequiredRoles = null,
        IReadOnlyList<string>? extraRequiredPermissions = null)
    {
        SecurityGuard.NotNull(endpoint);
        SecurityGuard.NotNull(hostServices);

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        string tenantHeaderName = string.IsNullOrWhiteSpace(cfg.TenantHeaderName)
            ? "X-Tenant-Id"
            : cfg.TenantHeaderName.Trim();

        if (persona == SecurityPersonaKind.Anonymous)
        {
            return new PersonaAuthMaterial
            {
                Persona = SecurityPersonaKind.Anonymous,
                BearerToken = null,
                TenantHeaderName = tenantHeaderName,
                TenantHeaderValue = null
            };
        }

        (string claimTenantId, string? headerTenantId, string subjectUserId) = ResolveIdentityCoordinates(persona, cfg);
        if (!string.IsNullOrWhiteSpace(subjectUserIdOverride))
        {
            subjectUserId = subjectUserIdOverride;
        }
        string jti = Guid.NewGuid().ToString("N");
        DateTime utcNow = DateTime.UtcNow;

        (DateTime notBeforeUtc, DateTime expiresUtc) = persona == SecurityPersonaKind.ExpiredToken
            ? (utcNow.AddHours(-3), utcNow.AddHours(-2))
            : (utcNow.AddMinutes(-2), utcNow.AddHours(1));

        List<Claim> claims = BuildPersonaClaims(
            persona,
            endpoint,
            subjectUserId,
            claimTenantId,
            jti,
            cfg,
            extraRequiredRoles,
            extraRequiredPermissions);

        (string issuer, string audience, SigningCredentials signingCredentials) = ResolveSigningParameters(hostServices, cfg);

        if (persona == SecurityPersonaKind.TamperedAlgorithm)
        {
            string unsignedToken = BuildAlgNoneJwt(issuer, audience, claims, notBeforeUtc, expiresUtc, utcNow);
            return new PersonaAuthMaterial
            {
                Persona = persona,
                BearerToken = unsignedToken,
                TenantHeaderName = tenantHeaderName,
                TenantHeaderValue = headerTenantId,
                Jti = jti,
                SubjectUserId = subjectUserId,
                ClaimTenantId = claimTenantId
            };
        }

        JwtSecurityTokenHandler handler = new();
        handler.InboundClaimTypeMap.Clear();
        handler.OutboundClaimTypeMap.Clear();

        SecurityTokenDescriptor descriptor = new()
        {
            Subject = new ClaimsIdentity(claims),
            Issuer = issuer,
            Audience = audience,
            NotBefore = notBeforeUtc,
            Expires = expiresUtc,
            IssuedAt = persona == SecurityPersonaKind.ExpiredToken ? utcNow.AddHours(-3) : utcNow.AddMinutes(-2),
            SigningCredentials = signingCredentials
        };

        JwtSecurityToken jwt = handler.CreateJwtSecurityToken(descriptor);
        if (!string.IsNullOrWhiteSpace(signingCredentials.Kid))
        {
            jwt.Header[JwtHeaderParameterNames.Kid] = signingCredentials.Kid;
        }

        string serializedJwt = handler.WriteToken(jwt);
        bool revocationRegistered = false;
        string? revocationStoreEvidence = null;

        if (persona == SecurityPersonaKind.RevokedToken)
        {
            if (HostAuthServiceBridge.TryRevokeAndVerifyToken(
                    hostServices,
                    jti,
                    expiresUtc,
                    logger: null,
                    out string? liveStoreEvidence))
            {
                revocationRegistered = true;
                revocationStoreEvidence = liveStoreEvidence;
            }
        }

        return new PersonaAuthMaterial
        {
            Persona = persona,
            BearerToken = serializedJwt,
            TenantHeaderName = tenantHeaderName,
            TenantHeaderValue = headerTenantId,
            Jti = jti,
            SubjectUserId = subjectUserId,
            ClaimTenantId = claimTenantId,
            RevocationRegisteredInStore = revocationRegistered,
            RevocationStoreEvidence = revocationStoreEvidence
        };
    }

    private static (string ClaimTenantId, string? HeaderTenantId, string SubjectUserId) ResolveIdentityCoordinates(
        SecurityPersonaKind persona,
        EnterpriseSecurityAuditOptions cfg)
    {
        return persona switch
        {
            SecurityPersonaKind.TenantHeaderClaimMismatch => (cfg.TenantAId, cfg.TenantBId, cfg.UserAId),
            SecurityPersonaKind.CrossTenantAttacker => (cfg.TenantBId, cfg.TenantBId, cfg.UserBId),
            SecurityPersonaKind.IntraTenantNonOwner => (cfg.TenantAId, cfg.TenantAId, cfg.UserBId),
            _ => (cfg.TenantAId, cfg.TenantAId, cfg.UserAId)
        };
    }

    private static List<Claim> BuildPersonaClaims(
        SecurityPersonaKind persona,
        MApiSecurityEndpointNode endpoint,
        string subjectUserId,
        string claimTenantId,
        string jti,
        EnterpriseSecurityAuditOptions cfg,
        IReadOnlyList<string>? extraRequiredRoles = null,
        IReadOnlyList<string>? extraRequiredPermissions = null)
    {
        List<Claim> claims =
        [
            new(JwtRegisteredClaimNames.Sub, subjectUserId),
            new(ClaimTypes.NameIdentifier, subjectUserId),
            new(SecurityClaimConstants.UserIdentifier, subjectUserId),
            new(SecurityClaimConstants.Username, subjectUserId),
            new(JwtRegisteredClaimNames.Jti, jti),
            new(SecurityClaimConstants.TenantId, claimTenantId),
            new("tid", claimTenantId)
        ];

        string? customTenantClaim = NormalizeClaimType(cfg.CustomTenantClaimType);
        if (customTenantClaim is not null &&
            !string.Equals(customTenantClaim, SecurityClaimConstants.TenantId, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(customTenantClaim, "tid", StringComparison.OrdinalIgnoreCase))
        {
            claims.Add(new Claim(customTenantClaim, claimTenantId));
        }

        HashSet<string> requiredRoles = new(StringComparer.OrdinalIgnoreCase);
        foreach (string role in endpoint.EndpointAuth.Roles)
        {
            if (!string.IsNullOrWhiteSpace(role))
            {
                requiredRoles.Add(role.Trim());
            }
        }

        if (endpoint.Mediator is not null)
        {
            foreach (string role in endpoint.Mediator.Roles)
            {
                if (!string.IsNullOrWhiteSpace(role))
                {
                    requiredRoles.Add(role.Trim());
                }
            }
        }

        if (extraRequiredRoles is not null)
        {
            foreach (string role in extraRequiredRoles)
            {
                if (!string.IsNullOrWhiteSpace(role))
                {
                    requiredRoles.Add(role.Trim());
                }
            }
        }

        List<MPermissionRequirementDescriptor> bitmaskPermissions =
            [.. endpoint.EndpointAuth.Permissions.Where(static p => p.BitmaskValue != 0)];

        HashSet<string> stringPermissions = new(StringComparer.OrdinalIgnoreCase);
        foreach (MPermissionRequirementDescriptor perm in endpoint.EndpointAuth.Permissions.Where(static p => p.BitmaskValue == 0))
        {
            if (!string.IsNullOrWhiteSpace(perm.PermissionName))
            {
                stringPermissions.Add(perm.PermissionName.Trim());
            }
        }

        if (endpoint.Mediator is not null)
        {
            foreach (string perm in endpoint.Mediator.Permissions)
            {
                if (!string.IsNullOrWhiteSpace(perm))
                {
                    stringPermissions.Add(perm.Trim());
                }
            }
        }

        if (extraRequiredPermissions is not null)
        {
            HashSet<string> bitmaskPermissionNames = bitmaskPermissions
                .Where(static p => !string.IsNullOrWhiteSpace(p.PermissionName))
                .Select(static p => p.PermissionName.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (string perm in extraRequiredPermissions)
            {
                if (!string.IsNullOrWhiteSpace(perm) && !bitmaskPermissionNames.Contains(perm.Trim()))
                {
                    stringPermissions.Add(perm.Trim());
                }
            }
        }

        if (persona == SecurityPersonaKind.InsufficientPermissionOrRole)
        {
            AppendInsufficientPrivileges(claims, requiredRoles, bitmaskPermissions, stringPermissions, cfg);
            return claims;
        }

        foreach (string role in requiredRoles)
        {
            AddRoleClaims(claims, role, cfg);
        }

        if (bitmaskPermissions.Count > 0)
        {
            if (cfg.EmitMuonroiPermissionBitmask)
            {
                long fullBitmask = bitmaskPermissions.Aggregate(0L, static (acc, p) => acc | p.BitmaskValue);
                claims.Add(new Claim(SecurityClaimConstants.Permission, fullBitmask.ToString(CultureInfo.InvariantCulture)));
            }

            foreach (MPermissionRequirementDescriptor perm in bitmaskPermissions)
            {
                if (!string.IsNullOrWhiteSpace(perm.PermissionName))
                {
                    claims.Add(new Claim("permissions", perm.PermissionName));
                    AddCustomPermissionClaim(claims, perm.PermissionName, cfg);
                }
            }
        }
        else if (stringPermissions.Count > 0)
        {
            if (cfg.EmitMuonroiPermissionBitmask)
            {
                claims.Add(new Claim(SecurityClaimConstants.Permission, string.Join(",", stringPermissions)));
            }

            foreach (string perm in stringPermissions)
            {
                if (cfg.EmitMuonroiPermissionBitmask)
                {
                    claims.Add(new Claim(SecurityClaimConstants.Permission, perm));
                }

                claims.Add(new Claim("permissions", perm));
                AddCustomPermissionClaim(claims, perm, cfg);
            }
        }
        else if (cfg.EmitMuonroiPermissionBitmask)
        {
            claims.Add(new Claim(SecurityClaimConstants.Permission, long.MaxValue.ToString(CultureInfo.InvariantCulture)));
        }

        return claims;
    }

    private static void AppendInsufficientPrivileges(
        List<Claim> claims,
        HashSet<string> requiredRoles,
        List<MPermissionRequirementDescriptor> bitmaskPermissions,
        HashSet<string> stringPermissions,
        EnterpriseSecurityAuditOptions cfg)
    {
        if (bitmaskPermissions.Count > 0)
        {
            // Keep roles intact when testing missing permission bits so the probe specifically exercises permission enforcement.
            foreach (string role in requiredRoles)
            {
                AddRoleClaims(claims, role, cfg);
            }

            if (cfg.EmitMuonroiPermissionBitmask)
            {
                long strippedMask = ComputeStrippedBitmask(bitmaskPermissions);
                claims.Add(new Claim(SecurityClaimConstants.Permission, strippedMask.ToString(CultureInfo.InvariantCulture)));
            }
            else if (bitmaskPermissions.Count > 1)
            {
                for (int i = 0; i < bitmaskPermissions.Count - 1; i++)
                {
                    string permName = bitmaskPermissions[i].PermissionName;
                    if (!string.IsNullOrWhiteSpace(permName))
                    {
                        claims.Add(new Claim("permissions", permName));
                        AddCustomPermissionClaim(claims, permName, cfg);
                    }
                }
            }

            return;
        }

        if (stringPermissions.Count > 0)
        {
            foreach (string role in requiredRoles)
            {
                AddRoleClaims(claims, role, cfg);
            }

            string[] ordered = [.. stringPermissions];
            if (ordered.Length > 1)
            {
                string[] subset = ordered[..^1];
                if (cfg.EmitMuonroiPermissionBitmask)
                {
                    claims.Add(new Claim(SecurityClaimConstants.Permission, string.Join(",", subset)));
                }

                foreach (string perm in subset)
                {
                    claims.Add(new Claim("permissions", perm));
                    AddCustomPermissionClaim(claims, perm, cfg);
                }
            }

            return;
        }

        // Role-gated endpoint: omit all required roles (since role attributes use OR-semantics) and attach an unprivileged role.
        AddRoleClaims(claims, "security-audit-unprivileged", cfg);
        if (cfg.EmitMuonroiPermissionBitmask)
        {
            claims.Add(new Claim(SecurityClaimConstants.Permission, "0"));
        }
    }

    private static void AddRoleClaims(List<Claim> claims, string role, EnterpriseSecurityAuditOptions cfg)
    {
        claims.Add(new Claim(ClaimTypes.Role, role));
        claims.Add(new Claim("role", role));

        string? customRoleClaim = NormalizeClaimType(cfg.CustomRoleClaimType);
        if (customRoleClaim is not null &&
            !string.Equals(customRoleClaim, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(customRoleClaim, "role", StringComparison.OrdinalIgnoreCase))
        {
            claims.Add(new Claim(customRoleClaim, role));
        }
    }

    private static void AddCustomPermissionClaim(List<Claim> claims, string permissionName, EnterpriseSecurityAuditOptions cfg)
    {
        string? customPermissionClaim = NormalizeClaimType(cfg.CustomPermissionClaimType);
        if (customPermissionClaim is null ||
            string.Equals(customPermissionClaim, "permissions", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (cfg.EmitMuonroiPermissionBitmask &&
            string.Equals(customPermissionClaim, SecurityClaimConstants.Permission, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        claims.Add(new Claim(customPermissionClaim, permissionName));
    }

    private static string? NormalizeClaimType(string? claimType) =>
        string.IsNullOrWhiteSpace(claimType) ? null : claimType.Trim();

    private static long ComputeStrippedBitmask(List<MPermissionRequirementDescriptor> bitmaskPermissions)
    {
        if (bitmaskPermissions.Count == 1)
        {
            long required = bitmaskPermissions[0].BitmaskValue;
            return unchecked(required & ~(required & -required));
        }

        // When multiple attributes exist, MatchMode may be Any or All; 0 guarantees at least 1 required bit is missing under both modes.
        return 0L;
    }

    private (string Issuer, string Audience, SigningCredentials Credentials) ResolveSigningParameters(
        IServiceProvider hostServices,
        EnterpriseSecurityAuditOptions cfg)
    {
        string? issuer = null;
        string? audience = null;
        SecurityKey? bearerConfiguredKey = null;

        IOptionsMonitor<JwtBearerOptions>? jwtMonitor = hostServices.GetService<IOptionsMonitor<JwtBearerOptions>>();
        if (jwtMonitor is not null)
        {
            try
            {
                JwtBearerOptions bearerOptions = jwtMonitor.Get(JwtBearerDefaults.AuthenticationScheme);
                TokenValidationParameters tvp = bearerOptions.TokenValidationParameters;
                issuer = FirstNonEmpty(tvp.ValidIssuer, tvp.ValidIssuers?.FirstOrDefault());
                audience = FirstNonEmpty(tvp.ValidAudience, tvp.ValidAudiences?.FirstOrDefault());
                bearerConfiguredKey = tvp.IssuerSigningKey ?? tvp.IssuerSigningKeys?.FirstOrDefault();
            }
            catch (Exception ex)
            {
                _logger?.Debug("[PersonaTokenMinter] Unable to read JwtBearerOptions: {Message}", ex.Message);
            }
        }

        (string? tokenIssuer, string? tokenAudience, bool? tokenUseRsa, string? tokenSymmetricSecret) =
            ReadHostTokenConfiguration(hostServices);

        issuer = FirstNonEmpty(issuer, tokenIssuer, cfg.DefaultJwtIssuer) ?? "muonroi-security-audit";
        audience = FirstNonEmpty(audience, tokenAudience, cfg.DefaultJwtAudience) ?? "muonroi-security-audit";

        // Priority 1: Respect explicit HS256 SymmetricSecurityKey configured on JwtBearerOptions
        // when host TokenConfigs explicitly disables RSA (UseRsa == false). Apps commonly register
        // IRsaKeyStore unconditionally in DI even when running in HS256 symmetric mode, and signing
        // with RSA + kid when JwtBearer validates a SymmetricSecurityKey causes IDX10503 failures.
        if (bearerConfiguredKey is SymmetricSecurityKey symBearerKey &&
            tokenUseRsa == false)
        {
            return (issuer, audience, new SigningCredentials(symBearerKey, SecurityAlgorithms.HmacSha256));
        }

        // Priority 2: IRsaKeyStore in DI (holds active RSA private key + Kid for RS256 / IssuerSigningKeyResolver mode).
        SigningCredentials? rsaStoreCredentials = HostAuthServiceBridge.TryGetCurrentRsaSigningCredentials(hostServices);
        if (rsaStoreCredentials is not null)
        {
            return (issuer, audience, rsaStoreCredentials);
        }

        // Priority 2b: Explicit HS256 SymmetricSecurityKey on JwtBearerOptions when no IRsaKeyStore is registered.
        if (bearerConfiguredKey is SymmetricSecurityKey fallbackSymBearerKey)
        {
            return (issuer, audience, new SigningCredentials(fallbackSymBearerKey, SecurityAlgorithms.HmacSha256));
        }

        // Priority 3: JwtBearerOptions RSA key with private parameters.
        if (bearerConfiguredKey is RsaSecurityKey rsaBearerKey &&
            rsaBearerKey.PrivateKeyStatus != PrivateKeyStatus.DoesNotExist)
        {
            return (issuer, audience, new SigningCredentials(rsaBearerKey, SecurityAlgorithms.RsaSha256));
        }

        // Priority 4: Host TokenConfigs symmetric secret key.
        if (!string.IsNullOrWhiteSpace(tokenSymmetricSecret))
        {
            SymmetricSecurityKey symKey = new(Encoding.UTF8.GetBytes(tokenSymmetricSecret));
            return (issuer, audience, new SigningCredentials(symKey, SecurityAlgorithms.HmacSha256));
        }

        // Priority 4: Fallback symmetric key from options (or internal RSA if symmetric key is too short).
        if (!string.IsNullOrWhiteSpace(cfg.FallbackSymmetricKey) &&
            Encoding.UTF8.GetByteCount(cfg.FallbackSymmetricKey) >= 32)
        {
            SymmetricSecurityKey fallbackSym = new(Encoding.UTF8.GetBytes(cfg.FallbackSymmetricKey));
            return (issuer, audience, new SigningCredentials(fallbackSym, SecurityAlgorithms.HmacSha256));
        }

        RsaSecurityKey fallbackRsaKey = new(_fallbackRsa) { KeyId = "muonroi-fallback-rsa" };
        return (issuer, audience, new SigningCredentials(fallbackRsaKey, SecurityAlgorithms.RsaSha256));
    }

    private static string BuildAlgNoneJwt(
        string issuer,
        string audience,
        IReadOnlyCollection<Claim> claims,
        DateTime notBeforeUtc,
        DateTime expiresUtc,
        DateTime issuedAtUtc)
    {
        JsonObject header = new()
        {
            ["alg"] = "none",
            ["typ"] = "JWT"
        };

        JsonObject payload = new()
        {
            ["iss"] = issuer,
            ["aud"] = audience,
            ["nbf"] = new DateTimeOffset(notBeforeUtc, TimeSpan.Zero).ToUnixTimeSeconds(),
            ["exp"] = new DateTimeOffset(expiresUtc, TimeSpan.Zero).ToUnixTimeSeconds(),
            ["iat"] = new DateTimeOffset(issuedAtUtc, TimeSpan.Zero).ToUnixTimeSeconds()
        };

        foreach (IGrouping<string, Claim> group in claims.GroupBy(static c => c.Type))
        {
            Claim[] items = [.. group];
            if (items.Length == 1)
            {
                payload[group.Key] = items[0].Value;
            }
            else
            {
                JsonArray arr = [];
                foreach (Claim item in items)
                {
                    arr.Add(item.Value);
                }

                payload[group.Key] = arr;
            }
        }

        string encodedHeader = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(header.ToJsonString()));
        string encodedPayload = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        return $"{encodedHeader}.{encodedPayload}.";
    }

    private static (string? Issuer, string? Audience, bool? UseRsa, string? SymmetricSecretKey) ReadHostTokenConfiguration(
        IServiceProvider hostServices)
    {
        string? issuer = null;
        string? audience = null;
        bool? useRsa = null;
        string? symmetricSecretKey = null;

        Type? tokenInfoType = Muonroi.SecurityTesting.Enterprise.Iast.EnterpriseDynamicSpyBridge.ResolveLoadedType("Muonroi.Core.Abstractions.Models.Common.MTokenInfo");
        object? tokenInfo = tokenInfoType is not null ? hostServices.GetService(tokenInfoType) : null;
        if (tokenInfo is not null)
        {
            Type t = tokenInfo.GetType();
            issuer = t.GetProperty("Issuer")?.GetValue(tokenInfo)?.ToString();
            audience = t.GetProperty("Audience")?.GetValue(tokenInfo)?.ToString();
            if (t.GetProperty("UseRsa")?.GetValue(tokenInfo) is bool rsaFlag)
            {
                useRsa = rsaFlag;
            }

            symmetricSecretKey = t.GetProperty("SymmetricSecretKey")?.GetValue(tokenInfo)?.ToString();
            return (issuer, audience, useRsa, symmetricSecretKey);
        }

        IConfiguration? configuration = hostServices.GetService<IConfiguration>();
        if (configuration is not null)
        {
            IConfigurationSection section = configuration.GetSection("TokenConfigs");
            if (section.Exists())
            {
                issuer = section["Issuer"];
                audience = section["Audience"];
                useRsa = bool.TryParse(section["UseRsa"], out bool parsedRsa) ? parsedRsa : true;
                symmetricSecretKey = section["SymmetricSecretKey"];
            }
        }

        return (issuer, audience, useRsa, symmetricSecretKey);
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }
}
