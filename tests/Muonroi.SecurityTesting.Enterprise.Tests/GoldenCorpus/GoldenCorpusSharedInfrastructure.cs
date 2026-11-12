using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.AspNetCore.Attributes;
using Muonroi.Auth.Jwt;
using Muonroi.Core.Abstractions.Constants;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;

namespace Muonroi.SecurityTesting.Enterprise.Tests.GoldenCorpus;

[Flags]
public enum CorpusPermission
{
    None = 0,
    OrdersRead = 1 << 0,
    OrdersWrite = 1 << 1,
    AdminPayout = 1 << 2,
    AdminOverride = 1 << 3
}

public sealed record CorpusPayoutTriggeredEvent(string AccountId, decimal Amount);

public interface ICorpusPayoutJob
{
    Task DispatchPayoutAsync(string accountId, decimal amount);
}

internal static class GoldenCorpusAuthConstants
{
    public const string JwtSigningSecret = "MuonroiGoldenCorpusVerificationJwtSigningKey_2026!";
    public const string JwtIssuer = "muonroi-golden-corpus";
    public const string JwtAudience = "muonroi-golden-corpus-api";

    public static Guid ToDeterministicUserGuid(string userId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(userId));
        return new Guid(hash.AsSpan(0, 16));
    }

    public static string GetClaimTenantId(ClaimsPrincipal user) =>
        user.FindFirst(ClaimConstants.TenantId)?.Value
        ?? user.FindFirst("tid")?.Value
        ?? string.Empty;

    public static string GetClaimUserId(ClaimsPrincipal user) =>
        user.FindFirst("sub")?.Value
        ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
        ?? user.FindFirst(ClaimConstants.UserIdentifier)?.Value
        ?? string.Empty;

    public static long GetClaimPermissionMask(ClaimsPrincipal user)
    {
        string? raw = user.FindFirst(ClaimConstants.Permission)?.Value;
        return long.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out long mask)
            ? mask
            : 0L;
    }
}

public sealed class CorpusControllerFeatureProvider(params Type[] controllerTypes)
    : IApplicationFeatureProvider<ControllerFeature>
{
    private readonly HashSet<Type> _allowed = [.. controllerTypes];

    public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
    {
        feature.Controllers.Clear();
        foreach (Type type in _allowed)
        {
            feature.Controllers.Add(type.GetTypeInfo());
        }
    }
}

public sealed class CorpusInMemoryRevocationStore : ITokenRevocationStore
{
    private readonly ConcurrentDictionary<string, DateTime> _revoked = new(StringComparer.Ordinal);

    public void Revoke(string jti, DateTime expires)
    {
        if (!string.IsNullOrWhiteSpace(jti))
        {
            _revoked[jti] = expires;
        }
    }

    public bool IsRevoked(string jti) =>
        !string.IsNullOrWhiteSpace(jti) && _revoked.ContainsKey(jti);
}

public sealed class CorpusEnterpriseLicenseGuard : ILicenseGuard
{
    private readonly HashSet<string> _features = new(StringComparer.OrdinalIgnoreCase)
    {
        LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit
    };

    public LicenseTier Tier => LicenseTier.Enterprise;

    public bool IsFreeMode => false;

    public LicenseState Current { get; } = new()
    {
        Tier = LicenseTier.Enterprise,
        IsValid = true
    };

    public void EnsureValid(string actionType, string? actionName = null, string? payloadHash = null, string? correlationId = null)
    {
    }

    public bool HasFeature(string featureName) =>
        !string.IsNullOrWhiteSpace(featureName) && _features.Contains(featureName);

    public void EnsureFeature(string featureName)
    {
    }

    public void RecordAction(LicenseActionContext context)
    {
    }

    public string GetChainToken() => string.Empty;

    public string DecryptSecurely(string purpose, string encryptedData, Func<string, string, string> decryptor) =>
        encryptedData;
}

/// <summary>
/// Production-grade Muonroi authorization filter enforcing JWT authentication, JTI revocation via <see cref="ITokenRevocationStore"/>,
/// strict tenant claim presence, <c>X-Tenant-Id</c> header/claim parity, and <see cref="PermissionAttribute{T}"/> bitmasks
/// prior to controller action execution.
/// </summary>
public sealed class StrictMuonroiSecurityAuthorizationFilter : IAsyncAuthorizationFilter
{
    public Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        Endpoint? endpoint = context.HttpContext.GetEndpoint();
        if (endpoint?.Metadata.GetMetadata<MPublicEndpointAttribute>() is not null
            || endpoint?.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            return Task.CompletedTask;
        }

        ClaimsPrincipal user = context.HttpContext.User;
        if (user.Identity?.IsAuthenticated != true)
        {
            context.Result = new UnauthorizedResult();
            return Task.CompletedTask;
        }

        ITokenRevocationStore? revocationStore = context.HttpContext.RequestServices.GetService<ITokenRevocationStore>();
        if (revocationStore is not null)
        {
            string? jti = user.FindFirst("jti")?.Value;
            if (string.IsNullOrWhiteSpace(jti) || revocationStore.IsRevoked(jti))
            {
                context.Result = new UnauthorizedResult();
                return Task.CompletedTask;
            }
        }

        string claimTenant = GoldenCorpusAuthConstants.GetClaimTenantId(user);
        if (string.IsNullOrWhiteSpace(claimTenant))
        {
            context.Result = new UnauthorizedResult();
            return Task.CompletedTask;
        }

        if (context.HttpContext.Request.Headers.TryGetValue(CustomHeader.TenantId, out var headerValues)
            || context.HttpContext.Request.Headers.TryGetValue("X-Tenant-Id", out headerValues))
        {
            string headerTenant = headerValues.ToString();
            if (!string.IsNullOrWhiteSpace(headerTenant)
                && !string.Equals(headerTenant, claimTenant, StringComparison.Ordinal))
            {
                context.Result = new UnauthorizedObjectResult(new { error = "tenant_header_claim_mismatch" });
                return Task.CompletedTask;
            }
        }

        long requiredMask = ExtractRequiredPermissionBitmask(context.ActionDescriptor, endpoint);
        if (requiredMask > 0)
        {
            long callerMask = GoldenCorpusAuthConstants.GetClaimPermissionMask(user);
            if ((callerMask & requiredMask) != requiredMask)
            {
                context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
                return Task.CompletedTask;
            }
        }

        return Task.CompletedTask;
    }

    private static long ExtractRequiredPermissionBitmask(ActionDescriptor actionDescriptor, Endpoint? endpoint)
    {
        long mask = 0L;

        if (endpoint is not null)
        {
            foreach (PermissionAttribute<CorpusPermission> attr in endpoint.Metadata.GetOrderedMetadata<PermissionAttribute<CorpusPermission>>())
            {
                mask |= Convert.ToInt64(attr.RequiredPermission, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        if (actionDescriptor is ControllerActionDescriptor cad)
        {
            foreach (PermissionAttribute<CorpusPermission> attr in cad.ControllerTypeInfo.GetCustomAttributes(typeof(PermissionAttribute<CorpusPermission>), inherit: true))
            {
                mask |= Convert.ToInt64(attr.RequiredPermission, System.Globalization.CultureInfo.InvariantCulture);
            }

            foreach (PermissionAttribute<CorpusPermission> attr in cad.MethodInfo.GetCustomAttributes(typeof(PermissionAttribute<CorpusPermission>), inherit: true))
            {
                mask |= Convert.ToInt64(attr.RequiredPermission, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        return mask;
    }
}
