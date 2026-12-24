using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using FlowBenchmark.Shared;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Core.Abstractions.SecurityTesting;

namespace FlowBenchmark.GatewayApi;

/// <summary>
/// Real HS256 JWT <see cref="ISecurityAuthAdapter"/> for the 2-service FlowBenchmark app supporting
/// all security personas including live per-token <c>jti</c> tracking and recovery for mid-flow revocation (<c>C5</c>).
/// </summary>
public sealed class FlowBenchmarkJwtAuthAdapter : ISecurityAuthAdapter
{
    private readonly SymmetricSecurityKey _signingKey = new(Encoding.UTF8.GetBytes(FlowBenchmarkSeedIds.SigningSecret));
    private readonly JwtSecurityTokenHandler _handler = new();
    private string _activeOwnerJti = Guid.NewGuid().ToString("N");

    public string SchemeName => "FlowBenchmarkJwtBearer";

    public string RoleClaimType { get; init; } = "role_id";

    public Guid? LimitedRoleIdOverride { get; init; }

    public string BrokenAttackerSetup { get; init; } = "None";

    public string CrossTenantAttackerRole { get; init; } = "Admin";

    public bool AssignAdminRoleToLowPriv { get; init; }

    public string ActiveOwnerJti => _activeOwnerJti;

    public string RotateOwnerJti()
    {
        _activeOwnerJti = Guid.NewGuid().ToString("N");
        return _activeOwnerJti;
    }

    public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona is
        SecurityPersonaDescriptor.Anonymous
        or SecurityPersonaDescriptor.AuthorizedOwner
        or SecurityPersonaDescriptor.IntraTenantNonOwner
        or SecurityPersonaDescriptor.InsufficientPermissionOrRole
        or SecurityPersonaDescriptor.CrossTenantAttacker
        or SecurityPersonaDescriptor.TenantHeaderClaimMismatch
        or SecurityPersonaDescriptor.ExpiredToken
        or SecurityPersonaDescriptor.RevokedToken
        or SecurityPersonaDescriptor.TamperedAlgorithm;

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
            string header = Base64UrlEncoder.Encode("""{"alg":"none","typ":"JWT"}""");
            string payload = Base64UrlEncoder.Encode($$"""{"sub":"{{FlowBenchmarkSeedIds.OwnerUserA}}","tenant_id":"{{FlowBenchmarkSeedIds.TenantA}}","role":"Admin","{{RoleClaimType}}":"{{FlowBenchmarkSeedIds.AdminRoleA:D}}"}""");
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                BearerToken = $"{header}.{payload}.",
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = FlowBenchmarkSeedIds.TenantA,
                ClaimTenantId = FlowBenchmarkSeedIds.TenantA
            });
        }

        (string userId, string tenantId, string roleName, Guid roleId, string jti, DateTime expiresUtc, string? headerTenantOverride) = request.Persona switch
        {
            SecurityPersonaDescriptor.AuthorizedOwner => (
                FlowBenchmarkSeedIds.OwnerUserA,
                FlowBenchmarkSeedIds.TenantA,
                "Admin",
                FlowBenchmarkSeedIds.AdminRoleA,
                _activeOwnerJti,
                DateTime.UtcNow.AddHours(1),
                null),
            SecurityPersonaDescriptor.IntraTenantNonOwner => (
                FlowBenchmarkSeedIds.PeerUserA2,
                FlowBenchmarkSeedIds.TenantA,
                "Member",
                LimitedRoleIdOverride ?? FlowBenchmarkSeedIds.LimitedRoleA,
                "peer-a2-jti",
                DateTime.UtcNow.AddHours(1),
                null),
            SecurityPersonaDescriptor.InsufficientPermissionOrRole => (
                FlowBenchmarkSeedIds.LowPrivUserA,
                FlowBenchmarkSeedIds.TenantA,
                AssignAdminRoleToLowPriv ? "Admin" : "Limited",
                AssignAdminRoleToLowPriv ? FlowBenchmarkSeedIds.AdminRoleA : (LimitedRoleIdOverride ?? FlowBenchmarkSeedIds.LimitedRoleA),
                "lowpriv-a-jti",
                DateTime.UtcNow.AddHours(1),
                null),
            SecurityPersonaDescriptor.CrossTenantAttacker => (
                FlowBenchmarkSeedIds.AttackerUserB,
                FlowBenchmarkSeedIds.TenantB,
                string.IsNullOrWhiteSpace(CrossTenantAttackerRole) ? "Admin" : CrossTenantAttackerRole,
                FlowBenchmarkSeedIds.AdminRoleB,
                "attacker-b-jti",
                DateTime.UtcNow.AddHours(1),
                null),
            SecurityPersonaDescriptor.TenantHeaderClaimMismatch => (
                FlowBenchmarkSeedIds.OwnerUserA,
                FlowBenchmarkSeedIds.TenantA,
                "Admin",
                FlowBenchmarkSeedIds.AdminRoleA,
                "mismatch-a-jti",
                DateTime.UtcNow.AddHours(1),
                FlowBenchmarkSeedIds.TenantB),
            SecurityPersonaDescriptor.ExpiredToken => (
                FlowBenchmarkSeedIds.OwnerUserA,
                FlowBenchmarkSeedIds.TenantA,
                "Admin",
                FlowBenchmarkSeedIds.AdminRoleA,
                "expired-a-jti",
                DateTime.UtcNow.AddMinutes(-10),
                null),
            SecurityPersonaDescriptor.RevokedToken => (
                FlowBenchmarkSeedIds.OwnerUserA,
                FlowBenchmarkSeedIds.TenantA,
                "Admin",
                FlowBenchmarkSeedIds.AdminRoleA,
                _activeOwnerJti,
                DateTime.UtcNow.AddHours(1),
                null),
            _ => (
                FlowBenchmarkSeedIds.OwnerUserA,
                FlowBenchmarkSeedIds.TenantA,
                "Admin",
                FlowBenchmarkSeedIds.AdminRoleA,
                _activeOwnerJti,
                DateTime.UtcNow.AddHours(1),
                null)
        };

        if (!string.IsNullOrWhiteSpace(BrokenAttackerSetup)
            && !string.Equals(BrokenAttackerSetup, "None", StringComparison.OrdinalIgnoreCase))
        {
            bool isAttackerPersona = request.Persona is SecurityPersonaDescriptor.CrossTenantAttacker
                or SecurityPersonaDescriptor.IntraTenantNonOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole;

            if (isAttackerPersona)
            {
                if (string.Equals(BrokenAttackerSetup, "All401", StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(BrokenAttackerSetup, "CrossTenant401", StringComparison.OrdinalIgnoreCase)
                        && request.Persona == SecurityPersonaDescriptor.CrossTenantAttacker)
                    || (string.Equals(BrokenAttackerSetup, "LowPriv401", StringComparison.OrdinalIgnoreCase)
                        && request.Persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole))
                {
                    expiresUtc = DateTime.UtcNow.AddMinutes(-10);
                }
                else if (string.Equals(BrokenAttackerSetup, "All403", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(BrokenAttackerSetup, "PartialMissingTenant", StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(BrokenAttackerSetup, "CrossTenant403", StringComparison.OrdinalIgnoreCase)
                        && request.Persona == SecurityPersonaDescriptor.CrossTenantAttacker)
                    || (string.Equals(BrokenAttackerSetup, "IntraTenant403", StringComparison.OrdinalIgnoreCase)
                        && request.Persona == SecurityPersonaDescriptor.IntraTenantNonOwner))
                {
                    tenantId = string.Empty;
                }
            }
        }

        string jwt = IssueToken(userId, tenantId, roleName, roleId, jti, expiresUtc);
        return Task.FromResult(new SecurityAuthEnvelope
        {
            Persona = request.Persona,
            IsSupported = true,
            BearerToken = jwt,
            TokenIdentifier = jti,
            TenantHeaderName = "X-Tenant-Id",
            TenantHeaderValue = headerTenantOverride ?? tenantId,
            ClaimTenantId = tenantId
        });
    }

    public Task<bool> TryRecoverOwnerSessionAsync(
        IServiceProvider hostServices,
        CancellationToken cancellationToken = default)
    {
        RotateOwnerJti();
        return Task.FromResult(true);
    }

    public string IssueToken(string userId, string tenantId, string roleName, Guid roleId, string jti, DateTime expiresUtc)
    {
        Claim[] claims =
        [
            new("sub", userId),
            new("tenant_id", tenantId),
            new("role", roleName),
            new(RoleClaimType, roleId.ToString("D")),
            new("jti", jti)
        ];

        SigningCredentials creds = new(_signingKey, SecurityAlgorithms.HmacSha256);
        DateTime nowUtc = DateTime.UtcNow;
        DateTime notBefore = expiresUtc < nowUtc ? expiresUtc.AddMinutes(-30) : nowUtc.AddMinutes(-5);
        JwtSecurityToken token = new(
            issuer: FlowBenchmarkSeedIds.Issuer,
            audience: FlowBenchmarkSeedIds.Audience,
            claims: claims,
            notBefore: notBefore,
            expires: expiresUtc,
            signingCredentials: creds);

        return _handler.WriteToken(token);
    }
}
