using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Auth.Jwt;
using Muonroi.Core.Abstractions.Constants;
using Muonroi.Core.Abstractions.Models.Common;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Logging.Abstractions;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Options;
using NSubstitute;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class PersonaTokenMinterExtendedTests
{
    [Fact]
    public void Mint_MediatorRolesAndStringPermissions_CoversAuthorizedInsufficientAndTamperedArray()
    {
        using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        PersonaTokenMinter minter = new();

        MApiSecurityEndpointNode stringPermEndpoint = new()
        {
            EndpointId = "POST /api/v1/reports",
            EndpointAuth = new MEndpointAuthMetadata
            {
                Roles = ["Admin", "   "],
                Permissions =
                [
                    new MPermissionRequirementDescriptor { PermissionName = "Reports.Read", BitmaskValue = 0 },
                    new MPermissionRequirementDescriptor { PermissionName = "  ", BitmaskValue = 0 }
                ]
            },
            Mediator = new MMediatorAuthMetadata
            {
                Roles = ["Auditor", "  "],
                Permissions = ["Reports.Export", "  "]
            }
        };

        // AuthorizedOwner with string permissions (no bitmask)
        PersonaAuthMaterial owner = minter.Mint(SecurityPersonaKind.AuthorizedOwner, stringPermEndpoint, sp);
        JwtSecurityToken ownerJwt = new JwtSecurityTokenHandler().ReadJwtToken(owner.BearerToken);
        Assert.Contains(ownerJwt.Claims, c => c.Type == "role" && c.Value == "Admin");
        Assert.Contains(ownerJwt.Claims, c => c.Type == "role" && c.Value == "Auditor");
        Assert.Contains(ownerJwt.Claims, c => c.Type == "permissions" && c.Value == "Reports.Read");
        Assert.Contains(ownerJwt.Claims, c => c.Type == "permissions" && c.Value == "Reports.Export");

        // InsufficientPermissionOrRole with 2 string permissions -> subset of 1
        PersonaAuthMaterial insufficientMulti = minter.Mint(SecurityPersonaKind.InsufficientPermissionOrRole, stringPermEndpoint, sp);
        JwtSecurityToken insMultiJwt = new JwtSecurityTokenHandler().ReadJwtToken(insufficientMulti.BearerToken);
        Assert.Single(insMultiJwt.Claims, c => c.Type == "permissions");

        // InsufficientPermissionOrRole with 1 string permission -> omits permission claim
        MApiSecurityEndpointNode singleStrPermEp = new()
        {
            EndpointId = "GET /api/v1/single",
            EndpointAuth = new MEndpointAuthMetadata
            {
                Roles = ["Reader"],
                Permissions = [new MPermissionRequirementDescriptor { PermissionName = "Single.Read", BitmaskValue = 0 }]
            }
        };
        PersonaAuthMaterial insufficientSingle = minter.Mint(SecurityPersonaKind.InsufficientPermissionOrRole, singleStrPermEp, sp);
        JwtSecurityToken insSingleJwt = new JwtSecurityTokenHandler().ReadJwtToken(insufficientSingle.BearerToken);
        Assert.DoesNotContain(insSingleJwt.Claims, c => c.Type == "permissions");

        // TamperedAlgorithm with duplicate claim types (multiple roles & permissions) hits JsonArray branch
        PersonaAuthMaterial tampered = minter.Mint(SecurityPersonaKind.TamperedAlgorithm, stringPermEndpoint, sp);
        string[] parts = tampered.BearerToken!.Split('.');
        string payloadJson = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(parts[1]));
        using JsonDocument doc = JsonDocument.Parse(payloadJson);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("role").ValueKind);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("permissions").ValueKind);
    }

    [Fact]
    public void Mint_InsufficientPermissionOrRole_MultipleBitmasksAndRoleOnly()
    {
        using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        PersonaTokenMinter minter = new();

        // Multiple bitmask permissions -> ComputeStrippedBitmask returns 0L
        MApiSecurityEndpointNode multiBitmaskEp = new()
        {
            EndpointId = "POST /api/v1/multi-bit",
            EndpointAuth = new MEndpointAuthMetadata
            {
                Permissions =
                [
                    new MPermissionRequirementDescriptor { PermissionName = "P1", BitmaskValue = 1 },
                    new MPermissionRequirementDescriptor { PermissionName = "P2", BitmaskValue = 4 }
                ]
            }
        };
        PersonaAuthMaterial insBitmask = minter.Mint(SecurityPersonaKind.InsufficientPermissionOrRole, multiBitmaskEp, sp);
        JwtSecurityToken bitJwt = new JwtSecurityTokenHandler().ReadJwtToken(insBitmask.BearerToken);
        Assert.Equal("0", bitJwt.Claims.First(c => c.Type == ClaimConstants.Permission).Value);

        // Role-only endpoint (no bitmask, no string permissions) -> security-audit-unprivileged + permission "0"
        MApiSecurityEndpointNode roleOnlyEp = new()
        {
            EndpointId = "DELETE /api/v1/role-only",
            EndpointAuth = new MEndpointAuthMetadata
            {
                Roles = ["SuperAdmin"]
            }
        };
        PersonaAuthMaterial insRole = minter.Mint(SecurityPersonaKind.InsufficientPermissionOrRole, roleOnlyEp, sp);
        JwtSecurityToken roleJwt = new JwtSecurityTokenHandler().ReadJwtToken(insRole.BearerToken);
        Assert.Contains(roleJwt.Claims, c => c.Type == "role" && c.Value == "security-audit-unprivileged");
        Assert.Equal("0", roleJwt.Claims.First(c => c.Type == ClaimConstants.Permission).Value);

        // AuthorizedOwner on endpoint with NO roles/permissions gets long.MaxValue
        MApiSecurityEndpointNode openAuthEp = new() { EndpointId = "GET /api/v1/basic" };
        PersonaAuthMaterial openOwner = minter.Mint(SecurityPersonaKind.AuthorizedOwner, openAuthEp, sp);
        JwtSecurityToken openJwt = new JwtSecurityTokenHandler().ReadJwtToken(openOwner.BearerToken);
        Assert.Equal(long.MaxValue.ToString(), openJwt.Claims.First(c => c.Type == ClaimConstants.Permission).Value);
    }

    [Fact]
    public void Mint_SigningKeyPriorities_RsaBearer_MTokenInfo_FallbackSym_FallbackRsa_AndThrowingMonitor()
    {
        MApiSecurityEndpointNode ep = new() { EndpointId = "GET /api/v1/sign" };

        // 1. JwtBearerOptions with ValidIssuers/ValidAudiences/IssuerSigningKeys (plural) and RsaSecurityKey with private key
        using RSA rsa = RSA.Create(2048);
        RsaSecurityKey rsaPrivateKey = new(rsa) { KeyId = "bearer-rsa-kid" };
        ServiceCollection sc1 = new();
        sc1.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(o =>
            {
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuers = ["plural-issuer"],
                    ValidAudiences = ["plural-audience"],
                    IssuerSigningKeys = [rsaPrivateKey]
                };
            });
        using (ServiceProvider sp1 = sc1.BuildServiceProvider())
        {
            PersonaTokenMinter minter1 = new();
            PersonaAuthMaterial m1 = minter1.Mint(SecurityPersonaKind.AuthorizedOwner, ep, sp1);
            JwtSecurityToken jwt1 = new JwtSecurityTokenHandler().ReadJwtToken(m1.BearerToken);
            Assert.Equal("plural-issuer", jwt1.Issuer);
            Assert.Contains("plural-audience", jwt1.Audiences);
            Assert.Equal(SecurityAlgorithms.RsaSha256, jwt1.Header.Alg);
            Assert.Equal("bearer-rsa-kid", jwt1.Header.Kid);
        }

        // 2. Throwing IOptionsMonitor<JwtBearerOptions> + MTokenInfo with SymmetricSecretKey + IMLog
        IOptionsMonitor<JwtBearerOptions> throwingMonitor = Substitute.For<IOptionsMonitor<JwtBearerOptions>>();
        throwingMonitor.Get(Arg.Any<string>()).Returns(_ => throw new InvalidOperationException("bad options"));
        IMLog<PersonaTokenMinter> logger = Substitute.For<IMLog<PersonaTokenMinter>>();

        ServiceCollection sc2 = new();
        sc2.AddSingleton(throwingMonitor);
        sc2.AddSingleton(new MTokenInfo
        {
            Issuer = "token-info-issuer",
            Audience = "token-info-audience",
            SymmetricSecretKey = "MTokenInfoSymmetricKeyWith32BytesLength!!"
        });
        using (ServiceProvider sp2 = sc2.BuildServiceProvider())
        {
            PersonaTokenMinter minter2 = new(logger: logger);
            PersonaAuthMaterial m2 = minter2.Mint(SecurityPersonaKind.AuthorizedOwner, ep, sp2);
            JwtSecurityToken jwt2 = new JwtSecurityTokenHandler().ReadJwtToken(m2.BearerToken);
            Assert.Equal("token-info-issuer", jwt2.Issuer);
            Assert.Equal(SecurityAlgorithms.HmacSha256, jwt2.Header.Alg);
        }

        // 3. Public-only RsaSecurityKey in JwtBearerOptions falls through to FallbackSymmetricKey from options
        RSAParameters pubParams = rsa.ExportParameters(includePrivateParameters: false);
        RsaSecurityKey publicOnlyRsa = new(pubParams);
        ServiceCollection sc3 = new();
        sc3.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(o =>
            {
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    IssuerSigningKey = publicOnlyRsa
                };
            });
        using (ServiceProvider sp3 = sc3.BuildServiceProvider())
        {
            PersonaTokenMinter minter3 = new(Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions
            {
                FallbackSymmetricKey = "CustomFallbackSymmetricKeyWithMoreThan32Bytes!!"
            }));
            PersonaAuthMaterial m3 = minter3.Mint(SecurityPersonaKind.AuthorizedOwner, ep, sp3);
            JwtSecurityToken jwt3 = new JwtSecurityTokenHandler().ReadJwtToken(m3.BearerToken);
            Assert.Equal(SecurityAlgorithms.HmacSha256, jwt3.Header.Alg);
        }

        // 4. Short/empty FallbackSymmetricKey + empty DefaultJwtIssuer/Audience + IConfiguration -> falls back to internal RSA & defaults
        IConfiguration emptyConfig = new ConfigurationBuilder().Build();
        ServiceCollection sc4 = new();
        sc4.AddSingleton(emptyConfig);
        using (ServiceProvider sp4 = sc4.BuildServiceProvider())
        {
            PersonaTokenMinter minter4 = new(Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions
            {
                DefaultJwtIssuer = "   ",
                DefaultJwtAudience = "",
                FallbackSymmetricKey = "short"
            }));
            PersonaAuthMaterial m4 = minter4.Mint(SecurityPersonaKind.RevokedToken, ep, sp4);
            Assert.False(m4.RevocationRegisteredInStore);
            JwtSecurityToken jwt4 = new JwtSecurityTokenHandler().ReadJwtToken(m4.BearerToken);
            Assert.Equal("muonroi-security-audit", jwt4.Issuer);
            Assert.Contains("muonroi-security-audit", jwt4.Audiences);
            Assert.Equal("muonroi-fallback-rsa", jwt4.Header.Kid);
            Assert.Equal(SecurityAlgorithms.RsaSha256, jwt4.Header.Alg);
        }
    }
}
