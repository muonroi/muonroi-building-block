using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Caching.Memory.MultiLevel;
using Muonroi.Core.Abstractions.Configuration;
using Muonroi.Core.Abstractions.Constants;
using Muonroi.Core.Abstractions.Models.Common.Requests.Login;
using Muonroi.Core.Abstractions.Models.Common.Responses.Login;
using Muonroi.RuleEngine.Abstractions;

namespace Muonroi.Data.EntityFrameworkCore.Tests;

public class LoginRulesAndAuthTests
{
    [Flags]
    private enum AuthTestPermission
    {
        None = 0,
        Read = 1,
        Write = 2
    }

    private sealed class FullAuthTestDbContext(DbContextOptions<FullAuthTestDbContext> options)
        : MDbContext(options, new NoMediator(), new TestLicenseGuard(), null, new MDateTimeService())
    {
    }

    private const string DefaultSecret = "0123456789abcdef0123456789abcdef";
    private const string TenantSecret = "fedcba9876543210fedcba9876543210";

    private static FullAuthTestDbContext CreateDb()
    {
        DbContextOptions<FullAuthTestDbContext> options = new DbContextOptionsBuilder<FullAuthTestDbContext>()
            .UseInMemoryDatabase("FullAuthDb_" + Guid.NewGuid())
            .Options;
        return new FullAuthTestDbContext(options);
    }

    private static MTokenInfo CreateSymmetricTokenInfo(bool multiTenant = false) => new()
    {
        UseRsa = false,
        SymmetricSecretKey = DefaultSecret,
        Issuer = "test-issuer",
        Audience = "test-audience",
        ExpiryMinutes = 60,
        RefreshTokenTtl = 120,
        RefreshTokenEim = 60,
        MultiTenantEnabled = multiTenant,
        SigningKeysByTenant = new Dictionary<string, string>
        {
            ["tenant-1"] = TenantSecret
        }
    };

    private static MAuthenticateTokenHelper<AuthTestPermission> CreateTokenHelper(MTokenInfo tokenInfo, RSA? rsa = null)
    {
        ITokenSigner signer = Substitute.For<ITokenSigner>();
        if (tokenInfo.UseRsa && rsa is not null)
        {
            signer.GetCredentials().Returns(new SigningCredentials(new RsaSecurityKey(rsa), SecurityAlgorithms.RsaSha256));
        }
        else
        {
            signer.GetCredentials().Returns(new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(tokenInfo.SymmetricSecretKey)),
                SecurityAlgorithms.HmacSha256));
        }

        return new MAuthenticateTokenHelper<AuthTestPermission>(tokenInfo, signer, new MDateTimeService());
    }

    private static MUser SeedUserWithPermissions(FullAuthTestDbContext db, string userName = "alice", string password = "hashed-pwd")
    {
        Guid userGuid = Guid.NewGuid();
        MUser user = new()
        {
            EntityId = userGuid,
            UserName = userName,
            EmailAddress = $"{userName}@example.com",
            Name = "Alice",
            Surname = "Wonder",
            Password = password,
            PhoneNumber = "555-0100",
            IsActive = true
        };
        MRole role = new()
        {
            EntityId = Guid.NewGuid(),
            Name = "Admin",
            DisplayName = "Admin",
            NormalizedName = "ADMIN"
        };
        MPermission perm = new()
        {
            EntityId = Guid.NewGuid(),
            Name = nameof(AuthTestPermission.Read),
            UiKey = "read",
            IsGranted = true
        };
        db.Users.Add(user);
        db.Roles.Add(role);
        db.Permissions.Add(perm);
        db.UserRoles.Add(new MUserRole { UserId = user.EntityId, RoleId = role.EntityId });
        db.RolePermissions.Add(new MRolePermission { RoleId = role.EntityId, PermissionId = perm.EntityId });
        db.SaveChanges();
        return user;
    }

    private static string MintJwt(
        MTokenInfo tokenInfo,
        Guid userId,
        string tokenValidityKey,
        string? tenantId = null,
        string? kid = null,
        RSA? rsa = null,
        bool expired = false,
        string? customUserClaim = null,
        string? customValidityClaim = null,
        string? customTenantClaim = null)
    {
        List<Claim> claims =
        [
            new(customUserClaim ?? ClaimConstants.UserIdentifier, userId.ToString()),
            new(customValidityClaim ?? ClaimConstants.TokenValidityKey, tokenValidityKey),
            new(ClaimConstants.Username, "alice"),
            new(ClaimConstants.Permission, "1")
        ];
        if (tenantId is not null)
        {
            claims.Add(new Claim(customTenantClaim ?? ClaimConstants.TenantId, tenantId));
        }

        SecurityKey key;
        string alg;
        if (tokenInfo.UseRsa && rsa is not null)
        {
            key = new RsaSecurityKey(rsa);
            alg = SecurityAlgorithms.RsaSha256;
        }
        else if (kid is not null && tokenInfo.SigningKeysByTenant.TryGetValue(kid, out string? tKey))
        {
            key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(tKey)) { KeyId = kid };
            alg = SecurityAlgorithms.HmacSha256;
        }
        else
        {
            key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(tokenInfo.SymmetricSecretKey));
            if (kid is not null) key.KeyId = kid;
            alg = SecurityAlgorithms.HmacSha256;
        }

        DateTime now = DateTime.UtcNow;
        SecurityTokenDescriptor descriptor = new()
        {
            Issuer = tokenInfo.Issuer,
            Audience = tokenInfo.Audience,
            Subject = new ClaimsIdentity(claims),
            NotBefore = expired ? now.AddHours(-2) : now.AddMinutes(-1),
            Expires = expired ? now.AddHours(-1) : now.AddHours(1),
            SigningCredentials = new SigningCredentials(key, alg)
        };
        JwtSecurityTokenHandler handler = new();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }

    #region AuthorizeInternal.ResolveTokenFromHttpContext & ResolveTokenValidityKey

    [Fact]
    public async Task ResolveTokenFromHttpContext_Returns_Null_When_No_Auth_Header()
    {
        using FullAuthTestDbContext db = CreateDb();
        DefaultHttpContext http = new();
        IMultiLevelCacheService cache = Substitute.For<IMultiLevelCacheService>();

        MRefreshToken? result = await db.ResolveTokenFromHttpContext(http, cache);

        result.Should().BeNull();
    }

    [Fact]
    public async Task ResolveTokenFromHttpContext_Handles_Jwt_Validation_Failures_And_Rsa_And_TenantKid()
    {
        string? origTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            using FullAuthTestDbContext db = CreateDb();
            IMultiLevelCacheService cache = Substitute.For<IMultiLevelCacheService>();
            IMLog<MDbContext> logger = Substitute.For<IMLog<MDbContext>>();
            MTokenInfo tokenInfo = CreateSymmetricTokenInfo(multiTenant: true);

            // 1. Null tokenInfo with unauthenticated user -> 401
            DefaultHttpContext httpNoTokenInfo = new();
            httpNoTokenInfo.Request.Headers.Authorization = "raw-token-without-bearer";
            (await db.ResolveTokenFromHttpContext(httpNoTokenInfo, cache, logger, null, null)).Should().BeNull();
            httpNoTokenInfo.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
            httpNoTokenInfo.Request.Headers.Authorization.ToString().Should().StartWith("Bearer ");

            // 2. Bearer with whitespace only -> 401
            DefaultHttpContext httpBlankBearer = new();
            httpBlankBearer.Request.Headers.Authorization = "Bearer   ";
            (await db.ResolveTokenFromHttpContext(httpBlankBearer, cache, logger, null, tokenInfo)).Should().BeNull();
            httpBlankBearer.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);

            // 3. Invalid JWT -> catch branch -> 401
            DefaultHttpContext httpInvalidJwt = new();
            httpInvalidJwt.Request.Headers.Authorization = "Bearer not-a-jwt";
            (await db.ResolveTokenFromHttpContext(httpInvalidJwt, cache, logger, null, tokenInfo)).Should().BeNull();
            httpInvalidJwt.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);

            // 4. Valid JWT with tenant kid & RSA validation
            Guid userId = Guid.NewGuid();
            string validityKey = "val-key-1";
            MRefreshToken storedToken = new()
            {
                Token = "ref-1",
                TokenValidityKey = validityKey,
                CreatorUserId = userId,
                IsDeleted = false,
                IsRevoked = false,
                ExpiredDate = DateTime.UtcNow.AddHours(1),
                CreationTime = DateTime.UtcNow
            };
            db.RefreshTokens.Add(storedToken);
            await db.SaveChangesAsync();

            // Tenant-specific kid key
            string tenantJwt = MintJwt(tokenInfo, userId, validityKey, tenantId: "tenant-1", kid: "tenant-1");
            TenantContext.CurrentTenantId = "tenant-1";
            DefaultHttpContext httpTenant = new();
            httpTenant.Request.Headers.Authorization = $"Bearer {tenantJwt}";
            MRefreshToken? resolved = await db.ResolveTokenFromHttpContext(httpTenant, cache, logger, null, tokenInfo);
            resolved.Should().NotBeNull();
            resolved!.Token.Should().Be("ref-1");
            httpTenant.Items[nameof(IAuthenticateInfoContext.IsAuthenticated)].Should().Be(true);

            // Tenant mismatch -> 401
            TenantContext.CurrentTenantId = "tenant-other";
            DefaultHttpContext httpMismatch = new();
            httpMismatch.Request.Headers.Authorization = $"Bearer {tenantJwt}";
            (await db.ResolveTokenFromHttpContext(httpMismatch, cache, logger, null, tokenInfo)).Should().BeNull();
            httpMismatch.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);

            // Unknown kid falls back to default signing key
            TenantContext.CurrentTenantId = null;
            string unknownKidJwt = MintJwt(tokenInfo, userId, validityKey, kid: "unknown-kid");
            DefaultHttpContext httpUnknownKid = new();
            httpUnknownKid.Request.Headers.Authorization = $"Bearer {unknownKidJwt}";
            (await db.ResolveTokenFromHttpContext(httpUnknownKid, cache, logger, null, tokenInfo)).Should().NotBeNull();

            // RSA validation
            using RSA rsa = RSA.Create(2048);
            MTokenInfo rsaTokenInfo = new()
            {
                UseRsa = true,
                PublicKey = rsa.ExportSubjectPublicKeyInfoPem(),
                PrivateKey = rsa.ExportRSAPrivateKeyPem(),
                Issuer = "test-issuer",
                Audience = "test-audience"
            };
            string rsaJwt = MintJwt(rsaTokenInfo, userId, validityKey, rsa: rsa);
            DefaultHttpContext httpRsa = new();
            httpRsa.Request.Headers.Authorization = $"Bearer {rsaJwt}";
            (await db.ResolveTokenFromHttpContext(httpRsa, cache, logger, null, rsaTokenInfo)).Should().NotBeNull();
        }
        finally
        {
            TenantContext.CurrentTenantId = origTenant;
        }
    }

    [Fact]
    public async Task ResolveTokenFromHttpContext_Handles_PreAuthenticatedUser_CacheOwnership_DbOwnership_And_Revoked()
    {
        using FullAuthTestDbContext db = CreateDb();
        IMultiLevelCacheService cache = Substitute.For<IMultiLevelCacheService>();
        IMLog<MDbContext> logger = Substitute.For<IMLog<MDbContext>>();

        Guid userId = Guid.NewGuid();
        Guid otherUser = Guid.NewGuid();
        string validityKey = "val-key-cache";

        // 1. Pre-authenticated user with invalid GUID claim -> 401
        DefaultHttpContext httpBadGuid = new();
        httpBadGuid.Request.Headers.Authorization = "Bearer anything";
        httpBadGuid.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.UserIdentifier, "not-a-guid"),
            new Claim(ClaimConstants.TokenValidityKey, validityKey)
        ], "TestAuth"));
        (await db.ResolveTokenFromHttpContext(httpBadGuid, cache, logger)).Should().BeNull();
        httpBadGuid.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);

        // 2. Cache hit with wrong owner -> evicted, DB also has wrong owner -> 401
        MRefreshToken wrongOwnerToken = new()
        {
            Token = "tok-wrong",
            TokenValidityKey = validityKey,
            CreatorUserId = otherUser,
            IsDeleted = false,
            IsRevoked = false,
            CreationTime = DateTime.UtcNow
        };
        db.RefreshTokens.Add(wrongOwnerToken);
        await db.SaveChangesAsync();

        cache.GetAsync<MRefreshToken>($"token_validity:{validityKey}").Returns(wrongOwnerToken);

        DefaultHttpContext httpWrongOwner = new();
        httpWrongOwner.Request.Headers.Authorization = "Bearer anything";
        httpWrongOwner.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.UserIdentifier, userId.ToString()),
            new Claim(ClaimConstants.TokenValidityKey, validityKey)
        ], "TestAuth"));
        (await db.ResolveTokenFromHttpContext(httpWrongOwner, cache, logger)).Should().BeNull();
        httpWrongOwner.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        await cache.Received(1).RemoveAsync($"token_validity:{validityKey}");

        // 3. Cache hit with matching user but revoked -> 403 Forbidden
        MRefreshToken revokedToken = new()
        {
            Token = "tok-rev",
            TokenValidityKey = "val-rev",
            CreatorUserId = userId,
            IsRevoked = true,
            IsDeleted = false
        };
        cache.GetAsync<MRefreshToken>("token_validity:val-rev").Returns(revokedToken);
        DefaultHttpContext httpRevoked = new();
        httpRevoked.Request.Headers.Authorization = "Bearer anything";
        httpRevoked.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.UserIdentifier, userId.ToString()),
            new Claim(ClaimConstants.TokenValidityKey, "val-rev")
        ], "TestAuth"));
        (await db.ResolveTokenFromHttpContext(httpRevoked, cache, logger)).Should().BeNull();
        httpRevoked.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);

        // 4. Custom AuthOptions claim map
        MRefreshToken validCached = new()
        {
            Token = "tok-ok",
            TokenValidityKey = "val-custom",
            CreatorUserId = userId,
            IsRevoked = false,
            IsDeleted = false
        };
        cache.GetAsync<MRefreshToken>("token_validity:val-custom").Returns(validCached);
        IOptions<AuthOptions> authOptions = Options.Create(new AuthOptions
        {
            ClaimMap = new AuthClaimMap
            {
                UserIdentifier = "custom_uid",
                TokenValidityKey = "custom_tvk",
                TenantId = "custom_tid"
            }
        });
        DefaultHttpContext httpCustom = new();
        httpCustom.Request.Headers.Authorization = "Bearer anything";
        httpCustom.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("custom_uid", userId.ToString()),
            new Claim("custom_tvk", "val-custom")
        ], "TestAuth"));
        MRefreshToken? okResult = await db.ResolveTokenFromHttpContext(httpCustom, cache, logger, authOptions);
        okResult.Should().NotBeNull();
        okResult!.Token.Should().Be("tok-ok");
    }

    #endregion

    #region AuthorizeInternal.ResolveLoginAsync, ResolveRefreshToken, TryGetUserIdFromExpiredToken, Permissions & Lockout

    [Fact]
    public async Task ResolveLoginAsync_Covers_Locked_ExpiredLock_WrongPassword_And_Success_With_CachePaths()
    {
        using FullAuthTestDbContext db = CreateDb();
        MUser user = SeedUserWithPermissions(db);
        MTokenInfo tokenInfo = CreateSymmetricTokenInfo();
        MAuthenticateTokenHelper<AuthTestPermission> tokenHelper = CreateTokenHelper(tokenInfo);
        IMultiLevelCacheService cache = Substitute.For<IMultiLevelCacheService>();
        IPasswordHasher hasher = Substitute.For<IPasswordHasher>();

        // 1. Account locked -> returns error
        MUserLoginAttempt lockedAttempt = new()
        {
            UserGuid = user.EntityId,
            AttemptTime = 3,
            LockTo = DateTime.UtcNow.AddMinutes(10),
            CreationTime = DateTime.UtcNow
        };
        db.MUserLoginAttempts.Add(lockedAttempt);
        await db.SaveChangesAsync();

        MResponse<LoginResponseModel> lockedRes = await db.ResolveLoginAsync(
            new LoginRequestModel { Username = "alice", Password = "pw" },
            new MResponse<LoginResponseModel>(),
            user, tokenInfo, tokenHelper, cache, "en", null, hasher, CancellationToken.None);
        lockedRes.IsOk.Should().BeFalse();

        // 2. Expired lock + wrong password -> unlocks, fails verification, increments attempt
        lockedAttempt.LockTo = DateTime.UtcNow.AddMinutes(-1);
        user.IsActive = false;
        await db.SaveChangesAsync();
        hasher.VerifyPassword("wrong", user.Password).Returns(false);

        MResponse<LoginResponseModel> badPwdRes = await db.ResolveLoginAsync(
            new LoginRequestModel { Username = "alice", Password = "wrong" },
            new MResponse<LoginResponseModel>(),
            user, tokenInfo, tokenHelper, cache, "en", null, hasher, CancellationToken.None);
        badPwdRes.IsOk.Should().BeFalse();

        // 3. Valid password -> queries DB permissions, populates cache, generates tokens, resets attempt
        hasher.VerifyPassword("good", user.Password).Returns(true);
        MResponse<LoginResponseModel> okRes = await db.ResolveLoginAsync(
            new LoginRequestModel { Username = "alice", Password = "good" },
            new MResponse<LoginResponseModel>(),
            user, tokenInfo, tokenHelper, cache, "en", [new Claim("extra", "1")], hasher, CancellationToken.None);
        okRes.IsOk.Should().BeTrue();
        okRes.Result.Should().NotBeNull();
        okRes.Result!.AccessToken.Should().NotBeNullOrEmpty();
        okRes.Result.RefreshToken.Should().NotBeNullOrEmpty();
        okRes.Result.Permissions.Should().Contain(nameof(AuthTestPermission.Read));

        // 4. GetPermissionsOfUser cache hit (primary key) and legacy key migration
        MethodInfo getPermsMethod = typeof(AuthorizeInternal)
            .GetMethod("GetPermissionsOfUser", BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(typeof(FullAuthTestDbContext), typeof(AuthTestPermission));

        IMultiLevelCacheService primaryCache = Substitute.For<IMultiLevelCacheService>();
        primaryCache.GetAsync<List<string>>(RbacCacheKeys.UserPermissionsByNumericId(user.Id))
            .Returns(["Read", "InvalidEnumName"]);
        List<AuthTestPermission> fromPrimary = await (Task<List<AuthTestPermission>>)getPermsMethod.Invoke(
            null, [user.Id, db, primaryCache, 5])!;
        fromPrimary.Should().ContainSingle(p => p == AuthTestPermission.Read);

        IMultiLevelCacheService legacyCache = Substitute.For<IMultiLevelCacheService>();
        legacyCache.GetAsync<List<string>>(RbacCacheKeys.UserPermissionsByNumericId(user.Id))
            .Returns((List<string>?)null);
        legacyCache.GetAsync<List<string>>(RbacCacheKeys.LegacyUserPermissions(user.Id))
            .Returns(["Write"]);
        List<AuthTestPermission> fromLegacy = await (Task<List<AuthTestPermission>>)getPermsMethod.Invoke(
            null, [user.Id, db, legacyCache, 5])!;
        fromLegacy.Should().ContainSingle(p => p == AuthTestPermission.Write);
        await legacyCache.Received(1).SetAsync(RbacCacheKeys.UserPermissionsByNumericId(user.Id), Arg.Any<List<string>>(), 5);

        // Null cache service hits DB directly
        List<AuthTestPermission> fromDbOnly = await (Task<List<AuthTestPermission>>)getPermsMethod.Invoke(
            null, [user.Id, db, null, 5])!;
        fromDbOnly.Should().ContainSingle(p => p == AuthTestPermission.Read);
    }

    [Fact]
    public async Task ResolveRefreshToken_Covers_All_Failure_And_Success_Paths()
    {
        using FullAuthTestDbContext db = CreateDb();
        MUser user = SeedUserWithPermissions(db);
        MTokenInfo tokenInfo = CreateSymmetricTokenInfo();
        MAuthenticateTokenHelper<AuthTestPermission> tokenHelper = CreateTokenHelper(tokenInfo);
        IMultiLevelCacheService cache = Substitute.For<IMultiLevelCacheService>();

        // 1. Invalid token -> fails VerifyPrincipalFromExpiredToken
        MResponse<RefreshTokenResponseModel> invalidRes = await db.ResolveRefreshToken(
            new RefreshTokenRequestModel { AccessToken = "Bearer invalid", RefreshToken = "ref" },
            new MResponse<RefreshTokenResponseModel>(),
            tokenInfo, tokenHelper, user, cache, "en", null, CancellationToken.None);
        invalidRes.IsOk.Should().BeFalse();

        // Mint valid expired JWT
        string validityKey = "ref-val-key";
        string jwt = MintJwt(tokenInfo, user.EntityId, validityKey, expired: true);

        // 2. Refresh token not found -> fails
        MResponse<RefreshTokenResponseModel> missingRes = await db.ResolveRefreshToken(
            new RefreshTokenRequestModel { AccessToken = $"Bearer {jwt}", RefreshToken = "missing" },
            new MResponse<RefreshTokenResponseModel>(),
            tokenInfo, tokenHelper, user, cache, "en", null, CancellationToken.None);
        missingRes.IsOk.Should().BeFalse();

        // 3. Expired TTL (CreationTime + RefreshTokenTtl <= UtcNow)
        MRefreshToken ttlExpired = new()
        {
            Token = "tok-ttl",
            TokenValidityKey = validityKey,
            CreatorUserId = user.EntityId,
            IsDeleted = false,
            IsRevoked = false,
            ExpiredDate = DateTime.UtcNow.AddHours(5),
            CreationTime = DateTime.UtcNow.AddMinutes(-200),
            LastUsedDate = DateTime.UtcNow
        };
        db.RefreshTokens.Add(ttlExpired);
        await db.SaveChangesAsync();
        // Reset CreationTime directly in case UpdateTimestamps overwrote it on add
        ttlExpired.CreationTime = DateTime.UtcNow.AddMinutes(-200);
        await db.SaveChangesAsync();

        MResponse<RefreshTokenResponseModel> ttlRes = await db.ResolveRefreshToken(
            new RefreshTokenRequestModel { AccessToken = jwt, RefreshToken = "tok-ttl" },
            new MResponse<RefreshTokenResponseModel>(),
            tokenInfo, tokenHelper, user, cache, "en", null, CancellationToken.None);
        ttlRes.IsOk.Should().BeFalse();

        // 4. Expired EIM (LastUsedDate + RefreshTokenEim <= UtcNow)
        ttlExpired.CreationTime = DateTime.UtcNow;
        ttlExpired.LastUsedDate = DateTime.UtcNow.AddMinutes(-200);
        await db.SaveChangesAsync();

        MResponse<RefreshTokenResponseModel> eimRes = await db.ResolveRefreshToken(
            new RefreshTokenRequestModel { AccessToken = jwt, RefreshToken = "tok-ttl" },
            new MResponse<RefreshTokenResponseModel>(),
            tokenInfo, tokenHelper, user, cache, "en", null, CancellationToken.None);
        eimRes.IsOk.Should().BeFalse();

        // 5. Valid refresh token -> rotates token, revokes old, returns new tokens
        ttlExpired.LastUsedDate = DateTime.UtcNow;
        await db.SaveChangesAsync();

        MResponse<RefreshTokenResponseModel> okRes = await db.ResolveRefreshToken(
            new RefreshTokenRequestModel { AccessToken = $"Bearer {jwt}", RefreshToken = "tok-ttl" },
            new MResponse<RefreshTokenResponseModel>(),
            tokenInfo, tokenHelper, user, cache, "en", [new Claim("custom", "val")], CancellationToken.None);
        okRes.IsOk.Should().BeTrue();
        okRes.Result.Should().NotBeNull();
        okRes.Result!.AccessToken.Should().NotBeNullOrEmpty();
        okRes.Result.RefreshToken.Should().NotBeNullOrEmpty();
        ttlExpired.IsRevoked.Should().BeTrue();
        ttlExpired.ReasonRevoked.Should().Be("RefreshToken");
    }

    [Fact]
    public void TryGetUserIdFromExpiredToken_And_UpdateLoginAttemptStatus_Cover_All_Branches()
    {
        MTokenInfo tokenInfo = CreateSymmetricTokenInfo();
        Guid userId = Guid.NewGuid();
        string expiredJwt = MintJwt(tokenInfo, userId, "vk", expired: true);

        AuthorizeInternal.TryGetUserIdFromExpiredToken(null, tokenInfo, out _).Should().BeFalse();
        AuthorizeInternal.TryGetUserIdFromExpiredToken("   ", tokenInfo, out _).Should().BeFalse();
        AuthorizeInternal.TryGetUserIdFromExpiredToken("Bearer malformed", tokenInfo, out _).Should().BeFalse();

        bool ok = AuthorizeInternal.TryGetUserIdFromExpiredToken($"Bearer {expiredJwt}", tokenInfo, out Guid parsed);
        ok.Should().BeTrue();
        parsed.Should().Be(userId);

        // UpdateLoginAttemptStatus switch cases 3, 4, 5, 6
        MethodInfo updateStatus = typeof(AuthorizeInternal).GetMethod(
            "UpdateLoginAttemptStatus", BindingFlags.NonPublic | BindingFlags.Static)!;

        foreach (int attemptCount in new[] { 1, 3, 4, 5, 6 })
        {
            MUser u = new() { IsActive = true };
            MUserLoginAttempt att = new() { AttemptTime = attemptCount };
            updateStatus.Invoke(null, [u, att]);
            if (attemptCount >= 3)
            {
                u.IsActive.Should().BeFalse();
                att.LockTo.Should().BeAfter(DateTime.UtcNow);
            }
            else
            {
                u.IsActive.Should().BeTrue();
            }
        }
    }

    [Fact]
    public async Task HandleFailedLoginAttempt_Resets_Expired_Lock_And_Updates_Existing_Record()
    {
        using FullAuthTestDbContext db = CreateDb();
        MUser user = SeedUserWithPermissions(db);
        MUserLoginAttempt existing = new()
        {
            UserGuid = user.EntityId,
            AttemptTime = 4,
            LockTo = DateTime.UtcNow.AddMinutes(-5),
            CreationTime = DateTime.UtcNow
        };
        db.MUserLoginAttempts.Add(existing);
        await db.SaveChangesAsync();

        await AuthorizeInternal.HandleFailedLoginAttempt(user, existing, db, CancellationToken.None);

        existing.AttemptTime.Should().Be(1);
        existing.LockTo.Should().Be(DateTime.MinValue);
    }

    #endregion

    #region DefaultRefreshTokenValidator & AuthenticateRepository

    [Fact]
    public async Task DefaultRefreshTokenValidator_Validates_All_Header_And_Claim_Paths()
    {
        using FullAuthTestDbContext db = CreateDb();
        IMultiLevelCacheService cache = Substitute.For<IMultiLevelCacheService>();
        ResourceSetting resourceSetting = new();
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [ClaimConstants.ApiKey] = "my-api-key" })
            .Build();
        MTokenInfo tokenInfo = CreateSymmetricTokenInfo();
        IMLog<MDbContext> logger = Substitute.For<IMLog<MDbContext>>();

        DefaultRefreshTokenValidator<FullAuthTestDbContext, AuthTestPermission> validator =
            new(db, cache, resourceSetting, config, tokenInfo, logger);

        // 1. Missing token -> returns null
        DefaultHttpContext emptyHttp = new();
        (await validator.ValidateAsync(emptyHttp)).Should().BeNull();

        // 2. Valid JWT in Authorization header + Accept-Language + CorrelationId
        Guid userId = Guid.NewGuid();
        string validityKey = "val-validator";
        MRefreshToken rt = new()
        {
            Token = "tok",
            TokenValidityKey = validityKey,
            CreatorUserId = userId,
            IsDeleted = false,
            IsRevoked = false
        };
        cache.GetAsync<MRefreshToken>($"token_validity:{validityKey}").Returns(rt);
        string jwt = MintJwt(tokenInfo, userId, validityKey, tenantId: "t-claim");

        DefaultHttpContext httpWithJwt = new();
        httpWithJwt.Request.Headers.Authorization = $"Bearer {jwt}";
        httpWithJwt.Request.Headers.AcceptLanguage = "en-US,en;q=0.9";
        httpWithJwt.Request.Headers[CustomHeader.CorrelationId] = "corr-123";

        MAuthenticateInfoContext? ctx1 = await validator.ValidateAsync(httpWithJwt);
        ctx1.Should().NotBeNull();
        ctx1!.Language.Should().Be("en-US");
        ctx1.CorrelationId.Should().Be("corr-123");
        ctx1.CurrentUsername.Should().Be("alice");
        ctx1.TenantId.Should().Be("t-claim");
        ctx1.ApiKey.Should().Be("my-api-key");
        httpWithJwt.Items[typeof(MAuthenticateInfoContext).FullName!].Should().BeSameAs(ctx1);

        // 3. Pre-authenticated user with malformed Authorization header -> falls back to HttpContext.User.Claims, default vi-VN language, header TenantId
        DefaultHttpContext httpFallback = new();
        httpFallback.Request.Headers.Authorization = "Bearer not-a-valid-jwt";
        httpFallback.Request.Headers[CustomHeader.TenantId] = "t-header";
        httpFallback.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.UserIdentifier, userId.ToString()),
            new Claim(ClaimConstants.TokenValidityKey, validityKey),
            new Claim(ClaimConstants.Username, "bob")
        ], "TestAuth"));

        MAuthenticateInfoContext? ctx2 = await validator.ValidateAsync(httpFallback);
        ctx2.Should().NotBeNull();
        ctx2!.Language.Should().Be("vi-VN");
        ctx2.CurrentUsername.Should().Be("bob");
        ctx2.TenantId.Should().Be("t-header");

        // 4. Exercise private GetClaimsFromAccessToken edge cases (empty, whitespace after Bearer)
        MethodInfo getClaims = typeof(DefaultRefreshTokenValidator<FullAuthTestDbContext, AuthTestPermission>)
            .GetMethod("GetClaimsFromAccessToken", BindingFlags.NonPublic | BindingFlags.Static)!;
        ((List<Claim>)getClaims.Invoke(null, [""])!).Should().BeEmpty();
        ((List<Claim>)getClaims.Invoke(null, ["Bearer   "])!).Should().BeEmpty();
        ((List<Claim>)getClaims.Invoke(null, [jwt])!).Should().NotBeEmpty();
    }

    [Fact]
    public async Task AuthenticateRepository_Covers_Login_RefreshToken_And_ValidateTokenValidity()
    {
        using FullAuthTestDbContext db = CreateDb();
        MUser user = SeedUserWithPermissions(db);
        MTokenInfo tokenInfo = CreateSymmetricTokenInfo();
        MAuthenticateTokenHelper<AuthTestPermission> tokenHelper = CreateTokenHelper(tokenInfo);
        IMultiLevelCacheService cache = Substitute.For<IMultiLevelCacheService>();
        IPasswordHasher hasher = Substitute.For<IPasswordHasher>();
        hasher.VerifyPassword("pw", user.Password).Returns(true);

        MAuthenticateInfoContext authContext = new(true)
        {
            CurrentUserGuid = "not-a-guid",
            CurrentUsername = "alice",
            Language = "en"
        };

        AuthenticateRepository<FullAuthTestDbContext, AuthTestPermission> repo =
            new(tokenHelper, db, authContext, tokenInfo, cache, hasher);

        // Login: missing user -> error
        MResponse<LoginResponseModel> loginMissing = await repo.Login(
            new LoginRequestModel { Username = "ghost", Password = "pw" }, CancellationToken.None);
        loginMissing.IsOk.Should().BeFalse();

        // Login: valid user -> success
        MResponse<LoginResponseModel> loginOk = await repo.Login(
            new LoginRequestModel { Username = "alice", Password = "pw" }, CancellationToken.None);
        loginOk.IsOk.Should().BeTrue();

        // RefreshToken: invalid guid in authContext -> error
        MResponse<RefreshTokenResponseModel> refBadGuid = await repo.RefreshToken(
            new RefreshTokenRequestModel { AccessToken = loginOk.Result!.AccessToken, RefreshToken = loginOk.Result.RefreshToken },
            CancellationToken.None);
        refBadGuid.IsOk.Should().BeFalse();

        // RefreshToken: unknown user guid -> error
        authContext.CurrentUserGuid = Guid.NewGuid().ToString();
        MResponse<RefreshTokenResponseModel> refNoUser = await repo.RefreshToken(
            new RefreshTokenRequestModel { AccessToken = loginOk.Result.AccessToken, RefreshToken = loginOk.Result.RefreshToken },
            CancellationToken.None);
        refNoUser.IsOk.Should().BeFalse();

        // RefreshToken: valid user -> delegates to ResolveRefreshToken and succeeds
        authContext.CurrentUserGuid = user.EntityId.ToString();
        MResponse<RefreshTokenResponseModel> refOk = await repo.RefreshToken(
            new RefreshTokenRequestModel { AccessToken = loginOk.Result.AccessToken, RefreshToken = loginOk.Result.RefreshToken },
            CancellationToken.None);
        refOk.IsOk.Should().BeTrue();

        // ValidateTokenValidity: empty -> error
        MResponse<string> valEmpty = await repo.ValidateTokenValidity("", CancellationToken.None);
        valEmpty.IsOk.Should().BeFalse();

        // ValidateTokenValidity: valid -> delegates to ResolveTokenValidity
        MRefreshToken activeToken = await db.RefreshTokens.FirstAsync(x => !x.IsRevoked);
        MResponse<string> valOk = await repo.ValidateTokenValidity(activeToken.TokenValidityKey, CancellationToken.None);
        valOk.IsOk.Should().BeTrue();
        valOk.Result.Should().Be(activeToken.Token);
    }

    #endregion

    #region Internal Login Rules (via reflection)

    [Fact]
    public async Task LoginRules_Execute_All_Metadata_Evaluate_And_Branches()
    {
        Assembly efAssembly = typeof(MDbContext).Assembly;
        Type ctxType = efAssembly.GetType("Muonroi.Data.EntityFrameworkCore.Rules.Login.LoginContext`2")!
            .MakeGenericType(typeof(AuthTestPermission), typeof(FullAuthTestDbContext));
        Type validateType = efAssembly.GetType("Muonroi.Data.EntityFrameworkCore.Rules.Login.ValidateLoginInfoRule`2")!
            .MakeGenericType(typeof(AuthTestPermission), typeof(FullAuthTestDbContext));
        Type loadUserType = efAssembly.GetType("Muonroi.Data.EntityFrameworkCore.Rules.Login.LoadUserRule`2")!
            .MakeGenericType(typeof(AuthTestPermission), typeof(FullAuthTestDbContext));
        Type checkLockType = efAssembly.GetType("Muonroi.Data.EntityFrameworkCore.Rules.Login.CheckAccountLockRule`2")!
            .MakeGenericType(typeof(AuthTestPermission), typeof(FullAuthTestDbContext));
        Type verifyPwdType = efAssembly.GetType("Muonroi.Data.EntityFrameworkCore.Rules.Login.VerifyPasswordRule`2")!
            .MakeGenericType(typeof(AuthTestPermission), typeof(FullAuthTestDbContext));
        Type genTokenType = efAssembly.GetType("Muonroi.Data.EntityFrameworkCore.Rules.Login.GenerateTokenRule`2")!
            .MakeGenericType(typeof(AuthTestPermission), typeof(FullAuthTestDbContext));

        using FullAuthTestDbContext db = CreateDb();
        MUser user = SeedUserWithPermissions(db);
        MTokenInfo tokenInfo = CreateSymmetricTokenInfo();
        MAuthenticateTokenHelper<AuthTestPermission> tokenHelper = CreateTokenHelper(tokenInfo);
        IMultiLevelCacheService cache = Substitute.For<IMultiLevelCacheService>();
        IMDateTimeService dtService = new MDateTimeService();
        IPasswordHasher hasher = Substitute.For<IPasswordHasher>();

        object CreateContext(string username, string password) =>
            Activator.CreateInstance(ctxType, db, new LoginRequestModel { Username = username, Password = password }, tokenInfo, tokenHelper, cache, "en")!;

        object validateRule = Activator.CreateInstance(validateType)!;
        object loadUserRule = Activator.CreateInstance(loadUserType)!;
        object checkLockRule = Activator.CreateInstance(checkLockType, dtService)!;
        object verifyPwdRule = Activator.CreateInstance(verifyPwdType, hasher)!;
        object genTokenRule = Activator.CreateInstance(genTokenType)!;

        static async Task AssertMetadataAndEvaluate(object rule, object ctx)
        {
            Type t = rule.GetType();
            t.GetProperty("Name")!.GetValue(rule).Should().NotBeNull();
            t.GetProperty("Code")!.GetValue(rule).Should().NotBeNull();
            t.GetProperty("Order")!.GetValue(rule).Should().NotBeNull();
            t.GetProperty("DependsOn")!.GetValue(rule).Should().NotBeNull();
            t.GetProperty("Dependencies")!.GetValue(rule).Should().NotBeNull();
            t.GetProperty("HookPoint")!.GetValue(rule).Should().NotBeNull();
            t.GetProperty("Type")!.GetValue(rule).Should().NotBeNull();

            Task<RuleResult> evalTask = (Task<RuleResult>)t.GetMethod("EvaluateAsync")!
                .Invoke(rule, [ctx, new FactBag(), CancellationToken.None])!;
            (await evalTask).IsSuccess.Should().BeTrue();
        }

        static Task Execute(object rule, object ctx) =>
            (Task)rule.GetType().GetMethod("ExecuteAsync")!.Invoke(rule, [ctx, CancellationToken.None])!;

        // 1. ValidateLoginInfoRule: empty fails, valid passes; downstream rules short-circuit on !IsOk
        object emptyCtx = CreateContext("", "");
        await AssertMetadataAndEvaluate(validateRule, emptyCtx);
        await AssertMetadataAndEvaluate(loadUserRule, emptyCtx);
        await AssertMetadataAndEvaluate(checkLockRule, emptyCtx);
        await AssertMetadataAndEvaluate(verifyPwdRule, emptyCtx);
        await AssertMetadataAndEvaluate(genTokenRule, emptyCtx);

        await Execute(validateRule, emptyCtx);
        ((MResponse<LoginResponseModel>)ctxType.GetProperty("Result")!.GetValue(emptyCtx)!).IsOk.Should().BeFalse();

        // Downstream rules short-circuit when !Result.IsOk
        await Execute(loadUserRule, emptyCtx);
        await Execute(checkLockRule, emptyCtx);
        await Execute(verifyPwdRule, emptyCtx);
        await Execute(genTokenRule, emptyCtx);

        // 2. LoadUserRule: missing user adds error
        object missingUserCtx = CreateContext("nobody", "pw");
        await Execute(validateRule, missingUserCtx);
        await Execute(loadUserRule, missingUserCtx);
        ((MResponse<LoginResponseModel>)ctxType.GetProperty("Result")!.GetValue(missingUserCtx)!).IsOk.Should().BeFalse();

        // 3. CheckAccountLockRule: locked account fails; expired lock re-activates user
        MUserLoginAttempt attempt = new()
        {
            UserGuid = user.EntityId,
            AttemptTime = 3,
            LockTo = DateTime.UtcNow.AddMinutes(10),
            CreationTime = DateTime.UtcNow
        };
        db.MUserLoginAttempts.Add(attempt);
        await db.SaveChangesAsync();

        object lockedCtx = CreateContext("alice", "pw");
        await Execute(validateRule, lockedCtx);
        await Execute(loadUserRule, lockedCtx);
        await Execute(checkLockRule, lockedCtx);
        ((MResponse<LoginResponseModel>)ctxType.GetProperty("Result")!.GetValue(lockedCtx)!).IsOk.Should().BeFalse();

        // Expired lock + wrong password (hits CheckAccountLockRule unlock + VerifyPasswordRule failure)
        attempt.LockTo = DateTime.UtcNow.AddMinutes(-5);
        user.IsActive = false;
        await db.SaveChangesAsync();
        hasher.VerifyPassword("bad", user.Password).Returns(false);

        object wrongPwdCtx = CreateContext("alice", "bad");
        await Execute(validateRule, wrongPwdCtx);
        await Execute(loadUserRule, wrongPwdCtx);
        await Execute(checkLockRule, wrongPwdCtx);
        user.IsActive.Should().BeTrue();
        await Execute(verifyPwdRule, wrongPwdCtx);
        ((MResponse<LoginResponseModel>)ctxType.GetProperty("Result")!.GetValue(wrongPwdCtx)!).IsOk.Should().BeFalse();

        // 4. Full happy path through all 5 rules -> GenerateTokenRule produces LoginResponseModel
        hasher.VerifyPassword("good", user.Password).Returns(true);
        object happyCtx = CreateContext("alice", "good");
        await Execute(validateRule, happyCtx);
        await Execute(loadUserRule, happyCtx);
        await Execute(checkLockRule, happyCtx);
        await Execute(verifyPwdRule, happyCtx);
        await Execute(genTokenRule, happyCtx);

        MResponse<LoginResponseModel> happyResult = (MResponse<LoginResponseModel>)ctxType.GetProperty("Result")!.GetValue(happyCtx)!;
        happyResult.IsOk.Should().BeTrue();
        happyResult.Result.Should().NotBeNull();
        happyResult.Result!.AccessToken.Should().NotBeNullOrEmpty();
    }

    #endregion
}
