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
    /// Caller presenting an otherwise valid JWT whose <c>jti</c> has been pre-registered as revoked in <see cref="ITokenRevocationStore"/>.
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

    /// <summary>Gets the <c>X-Tenant-Id</c> HTTP header value to attach to the outbound request, if any.</summary>
    public string? TenantHeaderValue { get; init; }

    /// <summary>Gets the JWT <c>jti</c> identifier embedded in the token, if any.</summary>
    public string? Jti { get; init; }

    /// <summary>Gets the subject (<c>sub</c>) user identifier embedded in the token, if any.</summary>
    public string? SubjectUserId { get; init; }

    /// <summary>Gets the tenant claim (<c>tenant_id</c>) embedded in the token, if any.</summary>
    public string? ClaimTenantId { get; init; }

    /// <summary>
    /// Gets a value indicating whether <see cref="Jti"/> was actively registered in a host <see cref="ITokenRevocationStore"/>.
    /// </summary>
    public bool RevocationRegisteredInStore { get; init; }

    /// <summary>
    /// Applies the persona's authentication and tenancy headers to an <see cref="HttpRequestMessage"/>.
    /// </summary>
    /// <param name="request">The target HTTP request message.</param>
    public void ApplyTo(HttpRequestMessage request)
    {
        MGuard.NotNull(request);

        request.Headers.Authorization = null;
        _ = request.Headers.Remove(CustomHeader.TenantId);
        _ = request.Headers.Remove("X-Tenant-Id");

        if (!string.IsNullOrEmpty(BearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", BearerToken);
        }

        if (!string.IsNullOrWhiteSpace(TenantHeaderValue))
        {
            request.Headers.TryAddWithoutValidation("X-Tenant-Id", TenantHeaderValue);
        }
    }
}

/// <summary>
/// Mints deterministic signed, expired, revoked, algorithm-tampered, and persona-scoped JWTs compatible with
/// Muonroi authentication, <see cref="IRsaKeyStore"/>, <see cref="ITokenRevocationStore"/>, and ASP.NET Core <see cref="JwtBearerOptions"/>.
/// </summary>
public sealed class PersonaTokenMinter
{
    private readonly IOptions<EnterpriseSecurityAuditOptions> _options;
    private readonly IMLog<PersonaTokenMinter>? _logger;
    private readonly RSA _fallbackRsa = RSA.Create(2048);

    /// <summary>
    /// Initializes a new instance of the <see cref="PersonaTokenMinter"/> class.
    /// </summary>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    public PersonaTokenMinter(
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        IMLog<PersonaTokenMinter>? logger = null)
    {
        _options = options ?? Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions());
        _logger = logger;
    }

    /// <summary>
    /// Mints authentication material for the specified <paramref name="persona"/> tailored to the target <paramref name="endpoint"/>.
    /// </summary>
    /// <param name="persona">The security persona to mint.</param>
    /// <param name="endpoint">The scanned endpoint metadata describing required roles and permissions.</param>
    /// <param name="hostServices">The target host's <see cref="IServiceProvider"/> used to resolve signing keys and <see cref="ITokenRevocationStore"/>.</param>
    /// <returns>The minted <see cref="PersonaAuthMaterial"/>.</returns>
    public PersonaAuthMaterial Mint(
        SecurityPersonaKind persona,
        MApiSecurityEndpointNode endpoint,
        IServiceProvider hostServices)
    {
        MGuard.NotNull(endpoint);
        MGuard.NotNull(hostServices);

        EnterpriseSecurityAuditOptions cfg = _options.Value;

        if (persona == SecurityPersonaKind.Anonymous)
        {
            return new PersonaAuthMaterial
            {
                Persona = SecurityPersonaKind.Anonymous,
                BearerToken = null,
                TenantHeaderValue = null
            };
        }

        (string claimTenantId, string? headerTenantId, string subjectUserId) = ResolveIdentityCoordinates(persona, cfg);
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
            jti);

        (string issuer, string audience, SigningCredentials signingCredentials) = ResolveSigningParameters(hostServices, cfg);

        if (persona == SecurityPersonaKind.TamperedAlgorithm)
        {
            string unsignedToken = BuildAlgNoneJwt(issuer, audience, claims, notBeforeUtc, expiresUtc, utcNow);
            return new PersonaAuthMaterial
            {
                Persona = persona,
                BearerToken = unsignedToken,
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

        if (persona == SecurityPersonaKind.RevokedToken)
        {
            ITokenRevocationStore? revocationStore = hostServices.GetService<ITokenRevocationStore>();
            if (revocationStore is not null)
            {
                revocationStore.Revoke(jti, expiresUtc);
                revocationRegistered = true;
            }
        }

        return new PersonaAuthMaterial
        {
            Persona = persona,
            BearerToken = serializedJwt,
            TenantHeaderValue = headerTenantId,
            Jti = jti,
            SubjectUserId = subjectUserId,
            ClaimTenantId = claimTenantId,
            RevocationRegisteredInStore = revocationRegistered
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
        string jti)
    {
        List<Claim> claims =
        [
            new(JwtRegisteredClaimNames.Sub, subjectUserId),
            new(ClaimTypes.NameIdentifier, subjectUserId),
            new(ClaimConstants.UserIdentifier, subjectUserId),
            new(ClaimConstants.Username, subjectUserId),
            new(JwtRegisteredClaimNames.Jti, jti),
            new(ClaimConstants.TenantId, claimTenantId),
            new("tid", claimTenantId)
        ];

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

        List<MPermissionRequirementDescriptor> bitmaskPermissions =
            [.. endpoint.EndpointAuth.Permissions.Where(static p => p.BitmaskValue > 0)];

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

        if (persona == SecurityPersonaKind.InsufficientPermissionOrRole)
        {
            AppendInsufficientPrivileges(claims, requiredRoles, bitmaskPermissions, stringPermissions);
            return claims;
        }

        foreach (string role in requiredRoles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
            claims.Add(new Claim("role", role));
        }

        if (bitmaskPermissions.Count > 0)
        {
            long fullBitmask = bitmaskPermissions.Aggregate(0L, static (acc, p) => acc | p.BitmaskValue);
            claims.Add(new Claim(ClaimConstants.Permission, fullBitmask.ToString(CultureInfo.InvariantCulture)));
            foreach (MPermissionRequirementDescriptor perm in bitmaskPermissions)
            {
                if (!string.IsNullOrWhiteSpace(perm.PermissionName))
                {
                    claims.Add(new Claim("permissions", perm.PermissionName));
                }
            }
        }
        else if (stringPermissions.Count > 0)
        {
            claims.Add(new Claim(ClaimConstants.Permission, string.Join(",", stringPermissions)));
            foreach (string perm in stringPermissions)
            {
                claims.Add(new Claim(ClaimConstants.Permission, perm));
                claims.Add(new Claim("permissions", perm));
            }
        }
        else
        {
            claims.Add(new Claim(ClaimConstants.Permission, long.MaxValue.ToString(CultureInfo.InvariantCulture)));
        }

        return claims;
    }

    private static void AppendInsufficientPrivileges(
        List<Claim> claims,
        HashSet<string> requiredRoles,
        List<MPermissionRequirementDescriptor> bitmaskPermissions,
        HashSet<string> stringPermissions)
    {
        if (bitmaskPermissions.Count > 0)
        {
            // Keep roles intact when testing missing permission bits so the probe specifically exercises permission enforcement.
            foreach (string role in requiredRoles)
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
                claims.Add(new Claim("role", role));
            }

            long strippedMask = ComputeStrippedBitmask(bitmaskPermissions);
            claims.Add(new Claim(ClaimConstants.Permission, strippedMask.ToString(CultureInfo.InvariantCulture)));
            return;
        }

        if (stringPermissions.Count > 0)
        {
            foreach (string role in requiredRoles)
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
                claims.Add(new Claim("role", role));
            }

            string[] ordered = [.. stringPermissions];
            if (ordered.Length > 1)
            {
                string[] subset = ordered[..^1];
                claims.Add(new Claim(ClaimConstants.Permission, string.Join(",", subset)));
                foreach (string perm in subset)
                {
                    claims.Add(new Claim("permissions", perm));
                }
            }

            return;
        }

        // Role-gated endpoint: omit all required roles (since role attributes use OR-semantics) and attach an unprivileged role.
        claims.Add(new Claim(ClaimTypes.Role, "security-audit-unprivileged"));
        claims.Add(new Claim("role", "security-audit-unprivileged"));
        claims.Add(new Claim(ClaimConstants.Permission, "0"));
    }

    private static long ComputeStrippedBitmask(List<MPermissionRequirementDescriptor> bitmaskPermissions)
    {
        if (bitmaskPermissions.Count == 1)
        {
            long required = bitmaskPermissions[0].BitmaskValue;
            long lowestSetBit = required & -required;
            return required & ~lowestSetBit;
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

        MTokenInfo? tokenInfo = hostServices.GetService<MTokenInfo>();
        if (tokenInfo is null)
        {
            IConfiguration? configuration = hostServices.GetService<IConfiguration>();
            if (configuration is not null)
            {
                MTokenInfo bound = new();
                configuration.GetSection(bound.SectionName).Bind(bound);
                tokenInfo = bound;
            }
        }

        issuer = FirstNonEmpty(issuer, tokenInfo?.Issuer, cfg.DefaultJwtIssuer) ?? "muonroi-security-audit";
        audience = FirstNonEmpty(audience, tokenInfo?.Audience, cfg.DefaultJwtAudience) ?? "muonroi-security-audit";

        // Priority 1: IRsaKeyStore in DI (holds active RSA private key + Kid).
        IRsaKeyStore? rsaKeyStore = hostServices.GetService<IRsaKeyStore>();
        if (rsaKeyStore is not null)
        {
            return (issuer, audience, rsaKeyStore.GetCurrentSigningCredentials());
        }

        // Priority 2: JwtBearerOptions signing key if symmetric or RSA with private parameters.
        if (bearerConfiguredKey is SymmetricSecurityKey symBearerKey)
        {
            return (issuer, audience, new SigningCredentials(symBearerKey, SecurityAlgorithms.HmacSha256));
        }

        if (bearerConfiguredKey is RsaSecurityKey rsaBearerKey &&
            rsaBearerKey.PrivateKeyStatus != PrivateKeyStatus.DoesNotExist)
        {
            return (issuer, audience, new SigningCredentials(rsaBearerKey, SecurityAlgorithms.RsaSha256));
        }

        // Priority 3: MTokenInfo symmetric secret key.
        if (!string.IsNullOrWhiteSpace(tokenInfo?.SymmetricSecretKey))
        {
            SymmetricSecurityKey symKey = new(Encoding.UTF8.GetBytes(tokenInfo.SymmetricSecretKey));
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
