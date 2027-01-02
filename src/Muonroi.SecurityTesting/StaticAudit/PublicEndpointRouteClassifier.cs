// Public only as cross-package internal contract ([EditorBrowsable(Never)]).
#pragma warning disable CS1591
using Muonroi.Core.Abstractions.SecurityTesting;

namespace Muonroi.SecurityTesting.StaticAudit;

/// <summary>
/// Evidence-based classifier identifying endpoints proven public by design from:
/// <list type="number">
/// <item>Explicit <see cref="MPublicEndpointAttribute"/> declarations.</item>
/// <item>Live application auth configuration (<c>LoginPath</c>, <c>LogoutPath</c>, <c>AccessDeniedPath</c>,
/// <c>CallbackPath</c>, <c>SignedOutCallbackPath</c>, OIDC/OAuth configured endpoint URIs).</item>
/// <item>Framework middleware endpoint metadata (HealthChecks, OpenAPI/Swagger document middleware,
/// OIDC discovery middleware, ASP.NET Core <c>MapFallback</c> metadata).</item>
/// <item>Action / handler IL calling ASP.NET Core authentication/self-registration APIs
/// (<c>SignInAsync</c>, <c>SignOutAsync</c>, <c>ChallengeAsync</c>, <c>PasswordSignInAsync</c>,
/// <c>TwoFactorSignInAsync</c>, <c>ExternalLoginSignInAsync</c>, <c>UserManager.CreateAsync</c> without role elevation).</item>
/// </list>
/// Never uses route-name or controller-name lists to decide a verdict.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class PublicEndpointRouteClassifier
{
    /// <summary>
    /// Returns <see langword="true"/> ONLY when <paramref name="endpoint"/> has concrete non-name-list
    /// evidence that it is public by design. Endpoints that explicitly declare <c>[Authorize]</c>
    /// (without <c>[AllowAnonymous]</c>) remain under auth testing.
    /// </summary>
    public static bool IsPublicByDesignForMissingAuth(MApiSecurityEndpointNode endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        if (endpoint.EndpointAuth.HasPublicEndpointAttribute)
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

        return endpoint.EndpointAuth.HasEvidenceVerifiedPublicFlow;
    }
}
