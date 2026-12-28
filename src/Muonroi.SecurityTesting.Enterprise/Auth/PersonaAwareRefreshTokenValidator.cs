namespace Muonroi.SecurityTesting.Enterprise.Auth;

/// <summary>
/// Dynamic <c>IRefreshTokenValidator</c> decorator backend that delegates first to the application's real
/// <c>IRefreshTokenValidator</c> and, when no database refresh-token row exists for an ephemeral
/// security-audit persona, cryptographically validates the incoming Bearer JWT against the host's configured
/// <see cref="JwtBearerOptions"/> and <c>ITokenRevocationStore</c> before populating the host's
/// <c>MAuthenticateInfoContext</c> via reflection.
/// </summary>
internal sealed class PersonaAwareRefreshTokenValidator(
    object? innerValidator,
    IServiceProvider serviceProvider,
    IConfiguration configuration,
    ILogger<PersonaAwareRefreshTokenValidator>? logger = null)
{
    private readonly object? _innerValidator = innerValidator;
    private readonly IServiceProvider _serviceProvider = SecurityGuard.NotNull(serviceProvider);
    private readonly IConfiguration _configuration = SecurityGuard.NotNull(configuration);
    private readonly ILogger<PersonaAwareRefreshTokenValidator>? _logger = logger;

    public async Task<object?> ValidateDynamicAsync(HttpContext httpContext, Type authContextType)
    {
        SecurityGuard.NotNull(httpContext);
        SecurityGuard.NotNull(authContextType);

        // 1. Always try the application's real refresh-token validator first.
        if (_innerValidator is not null)
        {
            try
            {
                MethodInfo? validateMethod = _innerValidator.GetType().GetMethod("ValidateAsync", [typeof(HttpContext)]);
                if (validateMethod?.Invoke(_innerValidator, [httpContext]) is Task task)
                {
                    await task.ConfigureAwait(false);
                    object? innerResult = task.GetType().GetProperty("Result")?.GetValue(task);
                    bool isAuth = innerResult?.GetType().GetProperty("IsAuthenticated")?.GetValue(innerResult) is true;
                    if (isAuth)
                    {
                        return innerResult;
                    }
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
            ?? principal.FindFirst(SecurityClaimConstants.TokenValidityKey)?.Value;
        if (!string.IsNullOrWhiteSpace(jti)
            && HostAuthServiceBridge.TryIsTokenRevoked(_serviceProvider, jti, _logger, out _))
        {
            return null;
        }

        List<Claim> claims = [.. principal.Claims];
        string rawSub = FindClaimValue(claims, SecurityClaimConstants.UserIdentifier)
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

        object? context = Activator.CreateInstance(authContextType, [true]);
        if (context is null)
        {
            return null;
        }

        SetPropertyIfWritable(context, "CorrelationId", httpContext.Request.Headers[SecurityHeaderConstants.CorrelationId].FirstOrDefault() ?? Guid.NewGuid().ToString());
        SetPropertyIfWritable(context, "AccessToken", rawAuth);
        SetPropertyIfWritable(context, "CurrentUserGuid", userGuid);
        SetPropertyIfWritable(
            context,
            "CurrentUsername",
            FindClaimValue(claims, SecurityClaimConstants.Username) ?? principal.FindFirst(ClaimTypes.Name)?.Value ?? rawSub);
        SetPropertyIfWritable(
            context,
            "TenantId",
            FindClaimValue(claims, SecurityClaimConstants.TenantId) ?? httpContext.Request.Headers[SecurityHeaderConstants.TenantId].FirstOrDefault());
        SetPropertyIfWritable(context, "TokenValidityKey", jti ?? string.Empty);
        SetPropertyIfWritable(context, "Permission", FindClaimValue(claims, SecurityClaimConstants.Permission) ?? string.Empty);
        SetPropertyIfWritable(context, "Language", language);
        SetPropertyIfWritable(context, "ApiKey", _configuration[SecurityClaimConstants.ApiKey]);

        string contextItemKey = authContextType.FullName ?? authContextType.Name;
        httpContext.Items[contextItemKey] = context;
        return context;
    }

    private static string? FindClaimValue(IReadOnlyList<Claim> claims, string claimType) =>
        claims.FirstOrDefault(c => string.Equals(c.Type, claimType, StringComparison.OrdinalIgnoreCase))?.Value;

    private static void SetPropertyIfWritable(object target, string propertyName, object? value)
    {
        PropertyInfo? prop = target.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
        if (prop is not null && prop.CanWrite)
        {
            prop.SetValue(target, value);
        }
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
