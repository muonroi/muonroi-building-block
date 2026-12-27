using Muonroi.Core.Abstractions.SecurityTesting;

namespace Muonroi.SecurityTesting.StaticAudit;

/// <summary>
/// Shared, generic classifier identifying endpoints that are public by design (infrastructure probes,
/// OpenAPI/Swagger documents, front-end catch-all routes, and unauthenticated authentication-flow pages/endpoints).
/// Used by static <c>MSEC001</c> auditing and runtime <c>MSEC101</c> broken-authentication probing so public
/// endpoints do not produce false Critical findings.
/// </summary>
internal static class PublicEndpointRouteClassifier
{
    private static readonly HashSet<string> ExactAuthFlowSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        // Sign-in / login
        "login",
        "signin",
        "sign-in",
        "log-in",
        "authenticate",
        "login-2fa",
        "login2fa",
        "loginwith2fa",
        "login-with-2fa",
        "loginwithrecoverycode",
        "login-with-recovery-code",

        // 2FA / MFA
        "2fa",
        "twofactor",
        "two-factor",
        "verify-2fa",
        "verify2fa",
        "mfa",
        "totp",
        "recovery-code",
        "recoverycode",

        // Sign-out / logout
        "logout",
        "signout",
        "sign-out",
        "log-out",
        "signout-oidc",
        "signout-callback-oidc",
        "endsession",
        "end-session",

        // Registration / sign-up
        "register",
        "registration",
        "signup",
        "sign-up",
        "self-register",
        "registerconfirmation",
        "register-confirmation",

        // External login / OAuth / OIDC callbacks & challenges
        "externallogin",
        "external-login",
        "externalcallback",
        "external-callback",
        "linklogin",
        "link-login",
        "signin-oidc",
        "signin-google",
        "signin-microsoft",
        "signin-github",
        "signin-facebook",
        "oauth-callback",
        "oidc-callback",
        "challenge",

        // Password & email recovery / lockout pages
        "forgot-password",
        "forgotpassword",
        "forgot-password-confirmation",
        "forgotpasswordconfirmation",
        "reset-password",
        "resetpassword",
        "reset-password-confirmation",
        "resetpasswordconfirmation",
        "confirm-email",
        "confirmemail",
        "confirm-email-change",
        "confirmemailchange",
        "resend-email-confirmation",
        "resendemailconfirmation",
        "verify-email",
        "verifyemail",
        "lockout",
        "access-denied",
        "accessdenied"
    };

    private static readonly string[] OpenApiFileSuffixes =
    [
        "/swagger.json",
        "/openapi.json",
        "/swagger.yaml",
        "/openapi.yaml",
        "/swagger.yml",
        "/openapi.yml"
    ];

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="endpoint"/> is public by design and should be silent
    /// for static missing-auth (<c>MSEC001</c>) and skipped as a protected auth target by <c>MSEC101</c>.
    /// Endpoints that explicitly declare <c>[Authorize]</c> (without <c>[AllowAnonymous]</c>) are NOT considered
    /// public by design for auth-flow/OpenAPI/catch-all checks, so authenticated logout/2FA endpoints are still probed.
    /// </summary>
    internal static bool IsPublicByDesignForMissingAuth(MApiSecurityEndpointNode endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        string? routeTemplate = endpoint.Transport.RouteTemplate;
        string httpMethod = endpoint.Transport.HttpMethod;

        if (IsStandardInfrastructurePublicRoute(endpoint.EndpointId, httpMethod, routeTemplate))
        {
            return true;
        }

        // If an endpoint explicitly requires [Authorize] (without [AllowAnonymous]), keep it under auth testing.
        bool hasExplicitAuthorizeOnly = endpoint.EndpointAuth.HasAuthorizeAttribute
            && !endpoint.EndpointAuth.HasAllowAnonymous;
        if (hasExplicitAuthorizeOnly)
        {
            return false;
        }

        if (IsOpenApiDocumentEndpoint(endpoint))
        {
            return true;
        }

        if (IsFrontEndCatchAllRoute(httpMethod, routeTemplate))
        {
            return true;
        }

        return IsAuthenticationFlowEndpoint(endpoint);
    }

    internal static bool IsStandardInfrastructurePublicRoute(string? endpointId, string? httpMethod, string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return false;
        }

        string normalized = NormalizeLeadingSlash(routeTemplate);

        if (string.Equals(normalized, "/", StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(endpointId))
            {
                return string.Equals(endpointId.Trim(), "GET /", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        return normalized.StartsWith("/.well-known/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/health", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("/health/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/healthz", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/readyz", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/livez", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/grpc/live", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/grpc/ready", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsOpenApiDocumentEndpoint(MApiSecurityEndpointNode endpoint)
    {
        string? routeTemplate = endpoint.Transport.RouteTemplate;
        if (!string.IsNullOrWhiteSpace(routeTemplate))
        {
            string normalized = NormalizeLeadingSlash(routeTemplate).TrimEnd('/');
            if (string.Equals(normalized, "/swagger", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("/swagger/", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "/openapi", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("/openapi/", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "/api-docs", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("/api-docs/", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/swagger/", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/openapi/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            foreach (string suffix in OpenApiFileSuffixes)
            {
                if (normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        string? controllerType = endpoint.Transport.ControllerTypeName;
        if (!string.IsNullOrWhiteSpace(controllerType)
            && (controllerType.Contains("Swagger", StringComparison.OrdinalIgnoreCase)
                || controllerType.Contains("OpenApi", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    internal static bool IsFrontEndCatchAllRoute(string? httpMethod, string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return false;
        }

        bool isGet = string.IsNullOrWhiteSpace(httpMethod)
            || string.Equals(httpMethod, "GET", StringComparison.OrdinalIgnoreCase);
        if (!isGet)
        {
            return false;
        }

        // Any GET catch-all route ({*...} or {**...}, with or without :nonfile) is a front-end/SPA/CMS page catch-all.
        return routeTemplate.Contains("{*", StringComparison.Ordinal);
    }

    internal static bool IsAuthenticationFlowEndpoint(MApiSecurityEndpointNode endpoint)
    {
        string? routeTemplate = endpoint.Transport.RouteTemplate;
        if (!string.IsNullOrWhiteSpace(routeTemplate))
        {
            string normalized = NormalizeLeadingSlash(routeTemplate);

            // Standard OAuth2 / OpenID Connect protocol endpoints (OpenIddict, Duende, IdentityServer, ASP.NET Core Identity).
            if (normalized.Contains("/connect/authorize", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/connect/token", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/connect/logout", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/connect/endsession", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/connect/revocation", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/connect/introspect", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/oauth/authorize", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/oauth/token", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/oauth2/authorize", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/oauth2/token", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string[] rawSegments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            List<string> staticSegments = [];
            foreach (string raw in rawSegments)
            {
                if (raw.StartsWith('{') && raw.EndsWith('}'))
                {
                    continue;
                }

                staticSegments.Add(raw.Trim());
            }

            if (staticSegments.Count > 0)
            {
                // Match on the leaf static segment (or penultimate when leaf is e.g. "callback" / "post" / "confirm")
                // so admin routes under /auth/sessions or /users/admin are never falsely classified as auth-flow.
                string leaf = staticSegments[^1];
                if (ExactAuthFlowSegments.Contains(leaf)
                    || leaf.StartsWith("signin-", StringComparison.OrdinalIgnoreCase)
                    || leaf.StartsWith("signout-", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (staticSegments.Count >= 2)
                {
                    string prev = staticSegments[^2];
                    if (ExactAuthFlowSegments.Contains(prev)
                        && (string.Equals(leaf, "callback", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(leaf, "confirm", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(leaf, "verify", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(leaf, "complete", StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
            }
        }

        // Also inspect Razor Page / MVC action names for standard auth-flow handlers when route templates are short.
        string? actionName = endpoint.Transport.ActionMethodName;
        if (!string.IsNullOrWhiteSpace(actionName))
        {
            string trimmedAction = StripAsyncSuffix(actionName);
            if (ExactAuthFlowSegments.Contains(trimmedAction))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeLeadingSlash(string routeTemplate)
    {
        string normalized = routeTemplate.Trim();
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        return normalized;
    }

    private static string StripAsyncSuffix(string name)
    {
        string trimmed = name.Trim();
        return trimmed.EndsWith("Async", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 5
            ? trimmed[..^5]
            : trimmed;
    }
}
