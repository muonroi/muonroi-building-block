using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Auth.Jwt;
using Muonroi.Core.Abstractions.Constants;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class PersonaTokenMinterTests
{
    private const string SymmetricSecret = "TestSymmetricSigningSecretWithAtLeast32Bytes!!";
    private const string Issuer = "test-issuer";
    private const string Audience = "test-audience";

    private static ServiceProvider CreateHostServices(bool registerRevocationStore = true, IRsaKeyStore? rsaStore = null)
    {
        ServiceCollection services = new();
        SymmetricSecurityKey key = new(Encoding.UTF8.GetBytes(SymmetricSecret));

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = Issuer,
                    ValidateAudience = true,
                    ValidAudience = Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = key,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero
                };
            });

        if (registerRevocationStore)
        {
            services.AddSingleton<ITokenRevocationStore, TestTokenRevocationStore>();
        }

        if (rsaStore is not null)
        {
            services.AddSingleton(rsaStore);
        }

        return services.BuildServiceProvider();
    }

    private static MApiSecurityEndpointNode CreateSampleEndpoint() => new()
    {
        EndpointId = "GET /api/v1/orders/{id}",
        Transport = new MApiTransportMetadata
        {
            HttpMethod = "GET",
            RouteTemplate = "/api/v1/orders/{id}"
        },
        EndpointAuth = new MEndpointAuthMetadata
        {
            HasAuthorizeAttribute = true,
            Roles = ["Manager"],
            Permissions =
            [
                new MPermissionRequirementDescriptor
                {
                    PermissionName = "Orders.ReadWrite",
                    BitmaskValue = 0b0101, // 5 (bits 1 and 4)
                    SourceAttribute = "PermissionAttribute"
                }
            ],
            IsOwnerScoped = true,
            RequiresTenantIsolation = true
        }
    };

    [Fact]
    public void Mint_Anonymous_ProducesNoAuthorizationAndNoTenantHeader()
    {
        using ServiceProvider sp = CreateHostServices();
        PersonaTokenMinter minter = new();
        PersonaAuthMaterial material = minter.Mint(SecurityPersonaKind.Anonymous, CreateSampleEndpoint(), sp);

        Assert.Null(material.BearerToken);
        Assert.Null(material.TenantHeaderValue);

        using HttpRequestMessage req = new(HttpMethod.Get, "/api/v1/orders/1");
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer stale");
        req.Headers.TryAddWithoutValidation("X-Tenant-Id", "tenant-a");
        material.ApplyTo(req);

        Assert.Null(req.Headers.Authorization);
        Assert.False(req.Headers.Contains("X-Tenant-Id"));
    }

    [Fact]
    public void Mint_ExpiredToken_HasValidSignatureButPastExpiration()
    {
        using ServiceProvider sp = CreateHostServices();
        PersonaTokenMinter minter = new();
        PersonaAuthMaterial material = minter.Mint(SecurityPersonaKind.ExpiredToken, CreateSampleEndpoint(), sp);

        Assert.NotNull(material.BearerToken);
        JwtSecurityTokenHandler handler = new();
        TokenValidationParameters tvp = new()
        {
            ValidateIssuer = true,
            ValidIssuer = Issuer,
            ValidateAudience = true,
            ValidAudience = Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SymmetricSecret)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero
        };

        Assert.Throws<SecurityTokenExpiredException>(() => handler.ValidateToken(material.BearerToken, tvp, out _));

        // Signature itself is authentic when lifetime validation is disabled.
        tvp.ValidateLifetime = false;
        ClaimsPrincipal principal = handler.ValidateToken(material.BearerToken, tvp, out _);
        Assert.NotNull(principal);
    }

    [Fact]
    public void Mint_RevokedToken_RegistersJtiInRevocationStore()
    {
        using ServiceProvider sp = CreateHostServices(registerRevocationStore: true);
        PersonaTokenMinter minter = new();
        PersonaAuthMaterial material = minter.Mint(SecurityPersonaKind.RevokedToken, CreateSampleEndpoint(), sp);

        Assert.True(material.RevocationRegisteredInStore);
        Assert.NotNull(material.Jti);

        ITokenRevocationStore store = sp.GetRequiredService<ITokenRevocationStore>();
        Assert.True(store.IsRevoked(material.Jti));
    }

    [Fact]
    public void Mint_TamperedAlgorithm_EmitsAlgNoneWithStrippedSignature()
    {
        using ServiceProvider sp = CreateHostServices();
        PersonaTokenMinter minter = new();
        PersonaAuthMaterial material = minter.Mint(SecurityPersonaKind.TamperedAlgorithm, CreateSampleEndpoint(), sp);

        Assert.NotNull(material.BearerToken);
        string[] segments = material.BearerToken.Split('.');
        Assert.Equal(3, segments.Length);
        Assert.Equal(string.Empty, segments[2]);

        string headerJson = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(segments[0]));
        using JsonDocument doc = JsonDocument.Parse(headerJson);
        Assert.Equal("none", doc.RootElement.GetProperty("alg").GetString());
    }

    [Fact]
    public void Mint_TenantHeaderClaimMismatch_MintsTenantATokenWithTenantBHeader()
    {
        using ServiceProvider sp = CreateHostServices();
        PersonaTokenMinter minter = new();
        PersonaAuthMaterial material = minter.Mint(SecurityPersonaKind.TenantHeaderClaimMismatch, CreateSampleEndpoint(), sp);

        Assert.Equal("tenant-a", material.ClaimTenantId);
        Assert.Equal("tenant-b", material.TenantHeaderValue);

        JwtSecurityToken jwt = new JwtSecurityTokenHandler().ReadJwtToken(material.BearerToken);
        Assert.Equal("tenant-a", jwt.Claims.First(c => c.Type == ClaimConstants.TenantId).Value);
    }

    [Fact]
    public void Mint_InsufficientPermissionOrRole_StripsLowestRequiredPermissionBit()
    {
        using ServiceProvider sp = CreateHostServices();
        PersonaTokenMinter minter = new();
        MApiSecurityEndpointNode endpoint = CreateSampleEndpoint();

        PersonaAuthMaterial owner = minter.Mint(SecurityPersonaKind.AuthorizedOwner, endpoint, sp);
        PersonaAuthMaterial insufficient = minter.Mint(SecurityPersonaKind.InsufficientPermissionOrRole, endpoint, sp);

        JwtSecurityToken ownerJwt = new JwtSecurityTokenHandler().ReadJwtToken(owner.BearerToken);
        JwtSecurityToken insufficientJwt = new JwtSecurityTokenHandler().ReadJwtToken(insufficient.BearerToken);

        long ownerMask = long.Parse(ownerJwt.Claims.First(c => c.Type == ClaimConstants.Permission).Value);
        long strippedMask = long.Parse(insufficientJwt.Claims.First(c => c.Type == ClaimConstants.Permission).Value);

        Assert.Equal(5L, ownerMask);
        Assert.Equal(4L, strippedMask); // Lowest bit (1) stripped from 5 -> 4
    }

    [Fact]
    public void Mint_CrossTenantAndIntraTenantPersonas_AssignExpectedTenantAndSubjectCoordinates()
    {
        using ServiceProvider sp = CreateHostServices();
        PersonaTokenMinter minter = new(Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions()));
        MApiSecurityEndpointNode endpoint = CreateSampleEndpoint();

        PersonaAuthMaterial crossTenant = minter.Mint(SecurityPersonaKind.CrossTenantAttacker, endpoint, sp);
        Assert.Equal("tenant-b", crossTenant.ClaimTenantId);
        Assert.Equal("tenant-b", crossTenant.TenantHeaderValue);
        Assert.Equal("user-b", crossTenant.SubjectUserId);

        PersonaAuthMaterial intraTenant = minter.Mint(SecurityPersonaKind.IntraTenantNonOwner, endpoint, sp);
        Assert.Equal("tenant-a", intraTenant.ClaimTenantId);
        Assert.Equal("tenant-a", intraTenant.TenantHeaderValue);
        Assert.Equal("user-b", intraTenant.SubjectUserId);
    }

    [Fact]
    public void Mint_WhenRsaKeyStoreRegistered_SignsWithRsa256AndKid()
    {
        using RSA rsa = RSA.Create(2048);
        TestRsaKeyStore rsaStore = new(rsa, "rsa-kid-01");
        using ServiceProvider sp = CreateHostServices(registerRevocationStore: false, rsaStore: rsaStore);

        PersonaTokenMinter minter = new();
        PersonaAuthMaterial material = minter.Mint(SecurityPersonaKind.AuthorizedOwner, CreateSampleEndpoint(), sp);

        JwtSecurityTokenHandler handler = new();
        JwtSecurityToken parsed = handler.ReadJwtToken(material.BearerToken);
        Assert.Equal(SecurityAlgorithms.RsaSha256, parsed.Header.Alg);
        Assert.Equal("rsa-kid-01", parsed.Header.Kid);

        ClaimsPrincipal principal = handler.ValidateToken(
            material.BearerToken,
            new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = Issuer,
                ValidateAudience = true,
                ValidAudience = Audience,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = rsaStore.GetKey("rsa-kid-01"),
                ValidateLifetime = true
            },
            out _);
        Assert.NotNull(principal);
    }

    private sealed class TestTokenRevocationStore : ITokenRevocationStore
    {
        private readonly HashSet<string> _revoked = new(StringComparer.Ordinal);

        public void Revoke(string jti, DateTime expires) => _revoked.Add(jti);

        public bool IsRevoked(string jti) => _revoked.Contains(jti);
    }

    private sealed class TestRsaKeyStore(RSA rsa, string keyId) : IRsaKeyStore
    {
        private readonly RsaSecurityKey _key = new(rsa) { KeyId = keyId };

        public SigningCredentials GetCurrentSigningCredentials() =>
            new(_key, SecurityAlgorithms.RsaSha256);

        public void RotateKeys()
        {
        }

        public SecurityKey? GetKey(string kid) => kid == keyId ? _key : null;

        public JsonWebKeySet GetJsonWebKeySet() => new();
    }
}
