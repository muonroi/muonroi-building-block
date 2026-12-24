using System.Buffers;
using System.Security.Cryptography;

namespace Muonroi.SecurityTesting.Auth;

/// <summary>
/// Pure-BCL HS256 JWT <see cref="ISecurityAuthAdapter"/> using <see cref="HMACSHA256"/> and
/// <see cref="Utf8JsonWriter"/> with zero third-party dependencies.
/// Works with any standard ASP.NET Core JWT Bearer application without assuming Muonroi Auth or permission bitmasks.
/// </summary>
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0001",
    Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public sealed class StandardJwtAuthAdapter : ISecurityAuthAdapter
{
    /// <inheritdoc />
    public string SchemeName { get; set; } = "JwtBearer";

    /// <summary>
    /// Gets or sets the symmetric UTF-8 secret used to sign HS256 JWT tokens.
    /// </summary>
    public string SigningSecret { get; set; } = "Muonroi-SecurityTesting-Default-HS256-Signing-Key-32Bytes!";

    /// <summary>
    /// Gets or sets the JWT <c>iss</c> (issuer) claim value.
    /// </summary>
    public string Issuer { get; set; } = "https://security-test.local";

    /// <summary>
    /// Gets or sets the JWT <c>aud</c> (audience) claim value.
    /// </summary>
    public string Audience { get; set; } = "api";

    /// <summary>
    /// Gets or sets the JWT claim type carrying the tenant identifier.
    /// Set to <see langword="null"/> for single-tenant applications. Defaults to <c>tenant_id</c>.
    /// </summary>
    public string? TenantClaimType { get; set; } = "tenant_id";

    /// <summary>
    /// Gets or sets the JWT claim type carrying user roles. Defaults to <c>role</c>.
    /// </summary>
    public string RoleClaimType { get; set; } = "role";

    /// <summary>
    /// Gets or sets the JWT claim type carrying fine-grained permissions. Defaults to <c>permissions</c>.
    /// </summary>
    public string PermissionClaimType { get; set; } = "permissions";

    /// <summary>
    /// Gets or sets the optional HTTP header name used to transmit tenant identity.
    /// Set to <see langword="null"/> when no tenant header is used. Defaults to <c>X-Tenant-Id</c>.
    /// </summary>
    public string? TenantHeaderName { get; set; } = "X-Tenant-Id";

    /// <summary>
    /// Gets or sets a value indicating whether the target application is single-tenant.
    /// When <see langword="true"/>, tenant claims/headers are omitted and cross-tenant personas report unsupported.
    /// </summary>
    public bool IsSingleTenant { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether unsigned <c>alg: none</c> tokens are generated for
    /// <see cref="SecurityPersonaDescriptor.TamperedAlgorithm"/> probes. Defaults to <see langword="true"/>.
    /// </summary>
    public bool IncludeAlgNoneProbe { get; set; } = true;

    /// <summary>
    /// Gets or sets an optional callback invoked with <c>(jti, expiresAtUtc)</c> when generating a
    /// <see cref="SecurityPersonaDescriptor.RevokedToken"/> credential so the host's revocation store can record it.
    /// When <see langword="null"/>, <see cref="SecurityPersonaDescriptor.RevokedToken"/> reports unsupported.
    /// </summary>
    public Action<string, DateTimeOffset>? RevokeCallback { get; set; }

    /// <summary>
    /// Gets or sets the lifetime applied to valid generated tokens. Defaults to 1 hour.
    /// </summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets or sets optional default roles granted to authorized personas in addition to endpoint-declared roles.
    /// </summary>
    public IReadOnlyList<string> DefaultOwnerRoles { get; set; } = [];

    /// <summary>
    /// Gets or sets optional extra custom claims written to every generated JWT payload.
    /// </summary>
    public IReadOnlyDictionary<string, string>? AdditionalClaims { get; set; }

    /// <inheritdoc />
    public bool SupportsPersona(SecurityPersonaDescriptor persona)
    {
        return persona switch
        {
            SecurityPersonaDescriptor.Anonymous => true,
            SecurityPersonaDescriptor.AuthorizedOwner => true,
            SecurityPersonaDescriptor.ExpiredToken => true,
            SecurityPersonaDescriptor.RevokedToken => RevokeCallback is not null,
            SecurityPersonaDescriptor.TamperedAlgorithm => IncludeAlgNoneProbe,
            SecurityPersonaDescriptor.TenantHeaderClaimMismatch =>
                !IsSingleTenant
                && !string.IsNullOrWhiteSpace(TenantClaimType)
                && !string.IsNullOrWhiteSpace(TenantHeaderName),
            SecurityPersonaDescriptor.InsufficientPermissionOrRole => true,
            SecurityPersonaDescriptor.CrossTenantAttacker => !IsSingleTenant,
            SecurityPersonaDescriptor.IntraTenantNonOwner => true,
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

        if (request.Persona == SecurityPersonaDescriptor.TamperedAlgorithm && !IncludeAlgNoneProbe)
        {
            return Task.FromResult(SecurityAuthEnvelope.Unsupported(
                request.Persona,
                "IncludeAlgNoneProbe is disabled on StandardJwtAuthAdapter."));
        }

        if (request.Persona == SecurityPersonaDescriptor.RevokedToken && RevokeCallback is null)
        {
            return Task.FromResult(SecurityAuthEnvelope.Unsupported(
                request.Persona,
                "RevokeCallback is not configured on StandardJwtAuthAdapter."));
        }

        if (IsSingleTenant
            && request.Persona is SecurityPersonaDescriptor.CrossTenantAttacker or SecurityPersonaDescriptor.TenantHeaderClaimMismatch)
        {
            return Task.FromResult(SecurityAuthEnvelope.Unsupported(
                request.Persona,
                $"StandardJwtAuthAdapter is configured in single-tenant mode (IsSingleTenant=true); persona '{request.Persona}' is not applicable."));
        }

        if (request.Persona == SecurityPersonaDescriptor.TenantHeaderClaimMismatch
            && (string.IsNullOrWhiteSpace(TenantClaimType) || string.IsNullOrWhiteSpace(TenantHeaderName)))
        {
            return Task.FromResult(SecurityAuthEnvelope.Unsupported(
                request.Persona,
                "TenantClaimType and TenantHeaderName must both be configured for TenantHeaderClaimMismatch probes."));
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset notBefore = request.Persona == SecurityPersonaDescriptor.ExpiredToken
            ? now.AddHours(-2)
            : now.AddMinutes(-1);
        DateTimeOffset expires = request.Persona == SecurityPersonaDescriptor.ExpiredToken
            ? now.AddHours(-1)
            : now.Add(TokenLifetime > TimeSpan.Zero ? TokenLifetime : TimeSpan.FromHours(1));

        string jti = Guid.NewGuid().ToString("N");
        bool includeAuthGrants = request.Persona != SecurityPersonaDescriptor.InsufficientPermissionOrRole;

        List<string> roles = includeAuthGrants ? CollectRoles(request.Endpoint) : [];
        List<string> permissions = includeAuthGrants ? CollectPermissions(request.Endpoint) : [];

        bool isAlgNone = request.Persona == SecurityPersonaDescriptor.TamperedAlgorithm;
        string headerEncoded = EncodeHeader(isAlgNone ? "none" : "HS256");
        string payloadEncoded = EncodePayload(request, jti, now, notBefore, expires, roles, permissions);

        string token;
        if (isAlgNone)
        {
            token = $"{headerEncoded}.{payloadEncoded}.";
        }
        else
        {
            if (string.IsNullOrEmpty(SigningSecret))
            {
                throw new InvalidOperationException(
                    "StandardJwtAuthAdapter.SigningSecret must be non-empty when signing HS256 JWT tokens.");
            }

            string signingInput = $"{headerEncoded}.{payloadEncoded}";
            byte[] signature = HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(SigningSecret),
                Encoding.UTF8.GetBytes(signingInput));
            token = $"{signingInput}.{Base64UrlEncode(signature)}";
        }

        bool revocationRegistered = false;
        if (request.Persona == SecurityPersonaDescriptor.RevokedToken && RevokeCallback is not null)
        {
            RevokeCallback(jti, expires);
            revocationRegistered = true;
        }

        bool includeTenantHeader = !IsSingleTenant && !string.IsNullOrWhiteSpace(TenantHeaderName);
        string tenantHeaderName = includeTenantHeader && TenantHeaderName is not null ? TenantHeaderName : string.Empty;
        string? tenantHeaderValue = includeTenantHeader ? (request.HeaderTenantId ?? request.TenantId) : null;

        SecurityAuthEnvelope envelope = new()
        {
            Persona = request.Persona,
            IsSupported = true,
            BearerToken = token,
            TenantHeaderName = tenantHeaderName,
            TenantHeaderValue = tenantHeaderValue,
            TokenIdentifier = jti,
            SubjectUserId = request.UserId,
            ClaimTenantId = IsSingleTenant || string.IsNullOrWhiteSpace(TenantClaimType) ? null : request.TenantId,
            RevocationRegisteredInStore = revocationRegistered
        };

        return Task.FromResult(envelope);
    }

    private List<string> CollectRoles(MApiSecurityEndpointNode endpoint)
    {
        List<string> roles = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void AddRole(string? role)
        {
            if (!string.IsNullOrWhiteSpace(role) && seen.Add(role))
            {
                roles.Add(role);
            }
        }

        foreach (string role in endpoint.EndpointAuth.Roles)
        {
            AddRole(role);
        }

        if (endpoint.Mediator is not null)
        {
            foreach (string role in endpoint.Mediator.Roles)
            {
                AddRole(role);
            }
        }

        foreach (string role in DefaultOwnerRoles)
        {
            AddRole(role);
        }

        return roles;
    }

    private static List<string> CollectPermissions(MApiSecurityEndpointNode endpoint)
    {
        List<string> permissions = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void AddPermission(string? perm)
        {
            if (!string.IsNullOrWhiteSpace(perm) && seen.Add(perm))
            {
                permissions.Add(perm);
            }
        }

        foreach (MPermissionRequirementDescriptor perm in endpoint.EndpointAuth.Permissions)
        {
            AddPermission(perm.PermissionName);
        }

        if (endpoint.Mediator is not null)
        {
            foreach (string perm in endpoint.Mediator.Permissions)
            {
                AddPermission(perm);
            }
        }

        return permissions;
    }

    private static string EncodeHeader(string algorithm)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("alg", algorithm);
            writer.WriteString("typ", "JWT");
            writer.WriteEndObject();
        }

        return Base64UrlEncode(buffer.WrittenSpan);
    }

    private string EncodePayload(
        SecurityPersonaAuthRequest request,
        string jti,
        DateTimeOffset issuedAt,
        DateTimeOffset notBefore,
        DateTimeOffset expires,
        List<string> roles,
        List<string> permissions)
    {
        ArrayBufferWriter<byte> buffer = new();
        HashSet<string> writtenClaims = new(StringComparer.Ordinal);

        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();

            WriteClaimString(writer, writtenClaims, "sub", request.UserId);
            WriteClaimString(writer, writtenClaims, "jti", jti);

            if (!string.IsNullOrWhiteSpace(Issuer))
            {
                WriteClaimString(writer, writtenClaims, "iss", Issuer);
            }

            if (!string.IsNullOrWhiteSpace(Audience))
            {
                WriteClaimString(writer, writtenClaims, "aud", Audience);
            }

            writer.WriteNumber("iat", issuedAt.ToUnixTimeSeconds());
            writtenClaims.Add("iat");
            writer.WriteNumber("nbf", notBefore.ToUnixTimeSeconds());
            writtenClaims.Add("nbf");
            writer.WriteNumber("exp", expires.ToUnixTimeSeconds());
            writtenClaims.Add("exp");

            if (!IsSingleTenant
                && !string.IsNullOrWhiteSpace(TenantClaimType)
                && !string.IsNullOrWhiteSpace(request.TenantId))
            {
                WriteClaimString(writer, writtenClaims, TenantClaimType, request.TenantId);
            }

            if (roles.Count > 0 && !string.IsNullOrWhiteSpace(RoleClaimType))
            {
                WriteStringOrArrayClaim(writer, writtenClaims, RoleClaimType, roles);
            }

            if (permissions.Count > 0 && !string.IsNullOrWhiteSpace(PermissionClaimType))
            {
                WriteStringOrArrayClaim(writer, writtenClaims, PermissionClaimType, permissions);
            }

            if (AdditionalClaims is not null)
            {
                foreach (KeyValuePair<string, string> claim in AdditionalClaims)
                {
                    if (!string.IsNullOrWhiteSpace(claim.Key) && writtenClaims.Add(claim.Key))
                    {
                        writer.WriteString(claim.Key, claim.Value);
                    }
                }
            }

            writer.WriteEndObject();
        }

        return Base64UrlEncode(buffer.WrittenSpan);
    }

    private static void WriteClaimString(
        Utf8JsonWriter writer,
        HashSet<string> writtenClaims,
        string claimType,
        string value)
    {
        if (writtenClaims.Add(claimType))
        {
            writer.WriteString(claimType, value);
        }
    }

    private static void WriteStringOrArrayClaim(
        Utf8JsonWriter writer,
        HashSet<string> writtenClaims,
        string claimType,
        List<string> values)
    {
        if (!writtenClaims.Add(claimType))
        {
            return;
        }

        if (values.Count == 1)
        {
            writer.WriteString(claimType, values[0]);
            return;
        }

        writer.WriteStartArray(claimType);
        foreach (string val in values)
        {
            writer.WriteStringValue(val);
        }

        writer.WriteEndArray();
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
