namespace Muonroi.SecurityTesting.Enterprise.Auth;

/// <summary>
/// Test-host <see cref="IRefreshTokenValidator"/> decorator that delegates first to the application's real
/// <see cref="IRefreshTokenValidator"/> and, when no database refresh-token row exists for an ephemeral
/// security-audit persona, cryptographically validates the incoming Bearer JWT against the host's configured
/// <see cref="JwtBearerOptions"/> and <see cref="ITokenRevocationStore"/> before populating <see cref="MAuthenticateInfoContext"/>.
/// <para>
/// Unauthenticated, expired, alg-none/tampered, and revoked tokens ALWAYS fail validation and return <see langword="null"/>,
/// preserving authentic 401/403 enforcement while allowing valid audit personas to execute deep authenticated flows.
/// </para>
/// </summary>
internal sealed class PersonaAwareRefreshTokenValidator(
    IRefreshTokenValidator? innerValidator,
    IServiceProvider serviceProvider,
    IConfiguration configuration,
    IMLog<PersonaAwareRefreshTokenValidator>? logger = null) : IRefreshTokenValidator
{
    private readonly IRefreshTokenValidator? _innerValidator = innerValidator;
    private readonly IServiceProvider _serviceProvider = MGuard.NotNull(serviceProvider);
    private readonly IConfiguration _configuration = MGuard.NotNull(configuration);
    private readonly IMLog<PersonaAwareRefreshTokenValidator>? _logger = logger;

    /// <inheritdoc />
    public async Task<MAuthenticateInfoContext?> ValidateAsync(HttpContext httpContext)
    {
        MGuard.NotNull(httpContext);

        // 1. Always try the application's real refresh-token validator first (e.g. real /login tokens persisted in DB).
        if (_innerValidator is not null)
        {
            try
            {
                MAuthenticateInfoContext? innerResult = await _innerValidator.ValidateAsync(httpContext).ConfigureAwait(false);
                if (innerResult is { IsAuthenticated: true })
                {
                    return innerResult;
                }
            }
            catch (Exception ex)
            {
                _logger?.Debug(
                    "[PersonaAwareRefreshTokenValidator] Inner IRefreshTokenValidator threw; falling back to cryptographic JWT validation: {Message}",
                    ex.Message);
            }
        }

        // 2. Extract Bearer token; anonymous callers must fail closed.
        string rawAuth = httpContext.Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(rawAuth) ||
            !rawAuth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string token = rawAuth["Bearer ".Length..].Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        // 3. Strictly verify JWT cryptographic signature, issuer, audience, and lifetime against host JwtBearerOptions.
        ClaimsPrincipal? principal = TryValidateJwtCryptographically(token);
        if (principal is null)
        {
            return null;
        }

        // 4. Strictly enforce token revocation store (RevokedToken persona MUST still be rejected).
        string? jti = principal.FindFirst(JwtRegisteredClaimNames.Jti)?.Value
            ?? principal.FindFirst(ClaimConstants.TokenValidityKey)?.Value;
        ITokenRevocationStore? revocationStore = _serviceProvider.GetService<ITokenRevocationStore>();
        if (!string.IsNullOrWhiteSpace(jti) && revocationStore is not null && revocationStore.IsRevoked(jti))
        {
            return null;
        }

        List<Claim> claims = [.. principal.Claims];
        string rawSub = MAuthenticateInfoContext.GetClaimValue<string>(claims, ClaimConstants.UserIdentifier)
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
            ?? string.Empty;

        if (string.IsNullOrWhiteSpace(rawSub))
        {
            return null;
        }

        string userGuid = Guid.TryParse(rawSub, out Guid parsedGuid)
            ? parsedGuid.ToString("D")
            : CreateDeterministicGuid(rawSub).ToString("D");

        string langHeader = httpContext.Request.Headers.AcceptLanguage.ToString();
        string language = string.IsNullOrWhiteSpace(langHeader)
            ? "vi-VN"
            : langHeader.Split(',').FirstOrDefault() ?? "vi-VN";

        MAuthenticateInfoContext context = new(true)
        {
            CorrelationId = httpContext.Request.Headers[CustomHeader.CorrelationId].FirstOrDefault()
                ?? Guid.NewGuid().ToString(),
            AccessToken = rawAuth,
            CurrentUserGuid = userGuid,
            CurrentUsername = MAuthenticateInfoContext.GetClaimValue<string>(claims, ClaimConstants.Username)
                ?? principal.FindFirst(ClaimTypes.Name)?.Value
                ?? rawSub,
            TenantId = MAuthenticateInfoContext.GetClaimValue<string>(claims, ClaimConstants.TenantId)
                ?? httpContext.Request.Headers[CustomHeader.TenantId].FirstOrDefault(),
            TokenValidityKey = jti ?? string.Empty,
            Permission = MAuthenticateInfoContext.GetClaimValue<string>(claims, ClaimConstants.Permission) ?? string.Empty,
            Language = language,
            ApiKey = _configuration[ClaimConstants.ApiKey]
        };

        string contextItemKey = typeof(MAuthenticateInfoContext).FullName ?? nameof(MAuthenticateInfoContext);
        httpContext.Items[contextItemKey] = context;
        return context;
    }

    private ClaimsPrincipal? TryValidateJwtCryptographically(string token)
    {
        IOptionsMonitor<JwtBearerOptions>? jwtMonitor = _serviceProvider.GetService<IOptionsMonitor<JwtBearerOptions>>();
        if (jwtMonitor is null)
        {
            return null;
        }

        try
        {
            JwtBearerOptions bearerOptions = jwtMonitor.Get(JwtBearerDefaults.AuthenticationScheme);
            TokenValidationParameters validationParameters = bearerOptions.TokenValidationParameters.Clone();
            validationParameters.RequireSignedTokens = true;
            validationParameters.ValidateIssuerSigningKey = true;
            validationParameters.ValidateLifetime = true;

            JwtSecurityTokenHandler handler = new();
            return handler.ValidateToken(token, validationParameters, out _);
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PersonaAwareRefreshTokenValidator] Bearer JWT failed cryptographic validation: {Message}",
                ex.Message);
            return null;
        }
    }

    private static Guid CreateDeterministicGuid(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"muonroi-sec-persona:{input}"));
        byte[] guidBytes = new byte[16];
        Array.Copy(hash, guidBytes, 16);
        guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
        return new Guid(guidBytes);
    }
}
