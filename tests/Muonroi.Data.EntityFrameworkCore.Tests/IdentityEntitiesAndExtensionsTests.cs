using Muonroi.Core.Abstractions.Security;
using Muonroi.Tenancy.Core;

namespace Muonroi.Data.EntityFrameworkCore.Tests;

public class IdentityEntitiesAndExtensionsTests
{
    [Flags]
    private enum SampleFlagsPermission
    {
        None = 0,
        Read = 1,
        Write = 2,
        Delete = 4
    }

    private sealed class ExtensionsTestDbContext(DbContextOptions<ExtensionsTestDbContext> options)
        : MDbContext(options, new NoMediator(), new TestLicenseGuard(), null, new MDateTimeService())
    {
    }

    private sealed class SamplePermissionProvider : IPermissionProvider
    {
        public IEnumerable<PermissionDefinition> GetPermissions() =>
        [
            new PermissionDefinition
            {
                GroupName = "Users",
                GroupDisplayName = "Users Management",
                Permissions = ["Users.View", "Users.Edit"]
            }
        ];
    }

    private abstract class AbstractPermissionProvider : IPermissionProvider
    {
        public abstract IEnumerable<PermissionDefinition> GetPermissions();
    }

    [Fact]
    public void MLanguage_Constructors_Properties_And_ToLanguageInfo()
    {
        MLanguage empty = new();
        empty.Name.Should().BeEmpty();
        empty.DisplayName.Should().BeEmpty();
        empty.Icon.Should().BeEmpty();
        empty.IsDisabled.Should().BeFalse();

        MLanguage lang = new("vi-VN", "Vietnamese", "flag-vn", true);
        lang.Name.Should().Be("vi-VN");
        lang.DisplayName.Should().Be("Vietnamese");
        lang.Icon.Should().Be("flag-vn");
        lang.IsDisabled.Should().BeTrue();

        MLanguageInfo info = lang.ToLanguageInfo();
        info.Name.Should().Be("vi-VN");
        info.DisplayName.Should().Be("Vietnamese");
        info.Icon.Should().Be("flag-vn");
        info.IsDisabled.Should().BeTrue();
    }

    [Fact]
    public void MUserToken_Constructors_And_Properties()
    {
        MUserToken empty = new();
        empty.UserId.Should().Be(0);
        empty.LoginProvider.Should().BeEmpty();
        empty.Name.Should().BeEmpty();
        empty.Value.Should().BeEmpty();
        empty.ExpireDate.Should().BeNull();

        DateTime exp = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        MUserToken token = new(42, "Google", "refresh", "secret-val", exp);
        token.UserId.Should().Be(42);
        token.LoginProvider.Should().Be("Google");
        token.Name.Should().Be("refresh");
        token.Value.Should().Be("secret-val");
        token.ExpireDate.Should().Be(exp);
    }

    [Fact]
    public void MPermission_And_Related_Identity_Entities_Properties()
    {
        MPermissionGroup group = new()
        {
            Name = "AdminGroup",
            DisplayName = "Administration"
        };
        group.Name.Should().Be("AdminGroup");
        group.DisplayName.Should().Be("Administration");

        MPermission parent = new() { Name = "Admin", UiKey = "admin" };
        Guid parentId = Guid.NewGuid();
        Guid groupId = Guid.NewGuid();
        MPermission perm = new()
        {
            Name = "Admin.Users",
            IsGranted = true,
            Discriminator = "Permission",
            Type = PermissionType.Action,
            UiKey = "admin.users",
            ParentUiKey = "admin",
            Label = "Users",
            Icon = "user-icon",
            Order = 10,
            Description = "Manage users",
            ParentId = parentId,
            Parent = parent,
            Children = [],
            PermissionGroupId = groupId,
            PermissionGroup = group
        };
        perm.Name.Should().Be("Admin.Users");
        perm.IsGranted.Should().BeTrue();
        perm.Discriminator.Should().Be("Permission");
        perm.Type.Should().Be(PermissionType.Action);
        perm.UiKey.Should().Be("admin.users");
        perm.ParentUiKey.Should().Be("admin");
        perm.Label.Should().Be("Users");
        perm.Icon.Should().Be("user-icon");
        perm.Order.Should().Be(10);
        perm.Description.Should().Be("Manage users");
        perm.ParentId.Should().Be(parentId);
        perm.Parent.Should().BeSameAs(parent);
        perm.Children.Should().BeEmpty();
        perm.PermissionGroupId.Should().Be(groupId);
        perm.PermissionGroup.Should().BeSameAs(group);

        Guid roleId = Guid.NewGuid();
        Guid permId = Guid.NewGuid();
        Guid userId = Guid.NewGuid();

        MRole role = new()
        {
            Name = "Admin",
            DisplayName = "Administrator",
            NormalizedName = "ADMIN",
            IsStatic = true,
            IsDefault = false,
            ConcurrencyStamp = "stamp-1"
        };
        role.Name.Should().Be("Admin");
        role.DisplayName.Should().Be("Administrator");
        role.NormalizedName.Should().Be("ADMIN");
        role.IsStatic.Should().BeTrue();
        role.IsDefault.Should().BeFalse();
        role.ConcurrencyStamp.Should().Be("stamp-1");

        MRolePermission rp = new() { RoleId = roleId, PermissionId = permId };
        rp.RoleId.Should().Be(roleId);
        rp.PermissionId.Should().Be(permId);

        MUserRole ur = new() { UserId = userId, RoleId = roleId };
        ur.UserId.Should().Be(userId);
        ur.RoleId.Should().Be(roleId);

        MPermissionAuditLog log = new()
        {
            RoleId = roleId,
            PermissionId = permId,
            Action = "Grant",
            PerformedBy = userId
        };
        log.RoleId.Should().Be(roleId);
        log.PermissionId.Should().Be(permId);
        log.Action.Should().Be("Grant");
        log.PerformedBy.Should().Be(userId);

        DateTime now = DateTime.UtcNow;
        MRefreshToken rt = new()
        {
            Token = "tok",
            TokenValidityKey = "key",
            ExpiredDate = now.AddHours(1),
            RevokedDate = now,
            LastUsedDate = now,
            ReasonRevoked = "logout",
            IsRevoked = true
        };
        rt.RevokedDate.Should().Be(now);
        rt.LastUsedDate.Should().Be(now);
        rt.ReasonRevoked.Should().Be("logout");

        MUserLoginAttempt attempt = new()
        {
            UserGuid = userId,
            UserNameOrEmailAddress = "alice@example.com",
            ClientIpAddress = "127.0.0.1",
            ClientName = "web",
            BrowserInfo = "Chrome",
            Result = MLoginResultType.Success,
            AttemptTime = 1,
            LockTo = now
        };
        attempt.UserNameOrEmailAddress.Should().Be("alice@example.com");
        attempt.ClientIpAddress.Should().Be("127.0.0.1");
        attempt.ClientName.Should().Be("web");
        attempt.BrowserInfo.Should().Be("Chrome");
        attempt.Result.Should().Be(MLoginResultType.Success);

        MWebAuthnCredential cred = new()
        {
            TenantId = "t1",
            UserId = userId,
            CredentialId = [1, 2, 3],
            PublicKey = [4, 5, 6],
            SignCount = 7,
            AaGuid = Guid.NewGuid(),
            CredType = "public-key",
            IsBackupEligible = true,
            IsBackedUp = true,
            UserHandle = "handle",
            LastUsedAt = now
        };
        cred.TenantId.Should().Be("t1");
        cred.UserId.Should().Be(userId);
        cred.CredentialId.Should().Equal(1, 2, 3);
        cred.PublicKey.Should().Equal(4, 5, 6);
        cred.SignCount.Should().Be(7u);
        cred.AaGuid.Should().NotBe(Guid.Empty);
        cred.CredType.Should().Be("public-key");
        cred.IsBackupEligible.Should().BeTrue();
        cred.IsBackedUp.Should().BeTrue();
        cred.UserHandle.Should().Be("handle");
        cred.LastUsedAt.Should().Be(now);
    }

    [Fact]
    public void MUser_And_MUserWithPermissions_Properties_And_Methods()
    {
        DateTime signInExp = DateTime.UtcNow.AddMinutes(30);
        MUser user = new()
        {
            UserName = "alice",
            EmailAddress = "alice@example.com",
            Name = "Alice",
            Surname = "Smith",
            Password = "hashed-password",
            PhoneNumber = "0123456789",
            IsPhoneNumberConfirmed = true,
            SecurityStamp = "sec-stamp",
            IsTwoFactorEnabled = true,
            IsEmailConfirmed = true,
            IsActive = true,
            ConcurrencyStamp = "conc-stamp",
            Salt = "salt-val",
            ProfilePictureId = 99,
            ShouldChangePasswordOnNextLogin = true,
            SignInTokenExpireTimeUtc = signInExp,
            IsUseThirdPartyLogin = true,
            ExternalLoginProvider = "Google",
            ExternalLoginToken = "ext-tok"
        };

        user.FullName.Should().Be("Alice Smith");
        user.NormalizedUserName.Should().Be("ALICE");
        user.NormalizedEmailAddress.Should().Be("ALICE@EXAMPLE.COM");
        user.PhoneNumber.Should().Be("0123456789");
        user.IsPhoneNumberConfirmed.Should().BeTrue();
        user.SecurityStamp.Should().Be("sec-stamp");
        user.IsTwoFactorEnabled.Should().BeTrue();
        user.IsEmailConfirmed.Should().BeTrue();
        user.ConcurrencyStamp.Should().Be("conc-stamp");
        user.Salt.Should().Be("salt-val");
        user.ProfilePictureId.Should().Be(99);
        user.ShouldChangePasswordOnNextLogin.Should().BeTrue();
        user.SignInTokenExpireTimeUtc.Should().Be(signInExp);
        user.IsUseThirdPartyLogin.Should().BeTrue();
        user.ExternalLoginProvider.Should().Be("Google");
        user.ExternalLoginToken.Should().Be("ext-tok");

        user.SetNewPasswordResetCode();
        user.PasswordResetCode.Should().NotBeNullOrEmpty();
        user.PasswordResetCode!.Length.Should().BeLessThanOrEqualTo(10);

        MUserWithPermissions userWithPerms = new()
        {
            UserName = "bob",
            Permissions =
            [
                new MPermission { Name = ((long)(SampleFlagsPermission.Read | SampleFlagsPermission.Write)).ToString() }
            ]
        };
        userWithPerms.HasPermission(SampleFlagsPermission.Read).Should().BeTrue();
        userWithPerms.HasPermission(SampleFlagsPermission.Write).Should().BeTrue();
        userWithPerms.HasPermission(SampleFlagsPermission.Delete).Should().BeFalse();
    }

    [Fact]
    public void ServiceCollection_Extensions_Register_WebAuthn_TenantQuota_And_PermissionProviders()
    {
        ServiceCollection services = new();

        services.AddEfWebAuthnCredentialStore().Should().BeSameAs(services);
        services.Should().Contain(sd =>
            sd.ServiceType == typeof(IWebAuthnCredentialStore) &&
            sd.ImplementationType == typeof(EfWebAuthnCredentialStore));

        services.AddTenantQuotaManagement<ExtensionsTestDbContext>().Should().BeSameAs(services);
        services.Should().Contain(sd =>
            sd.ServiceType == typeof(ITenantQuotaStore) &&
            sd.ImplementationType == typeof(EfTenantQuotaStore<ExtensionsTestDbContext>));
        services.Should().Contain(sd =>
            sd.ServiceType == typeof(ITenantQuotaTracker) &&
            sd.ImplementationType != null &&
            sd.ImplementationType.Name == "TenantQuotaTracker");

        services.AddPermissionProviders(typeof(IdentityEntitiesAndExtensionsTests).Assembly);
        services.Should().Contain(sd =>
            sd.ServiceType == typeof(IPermissionProvider) &&
            sd.ImplementationType == typeof(SamplePermissionProvider));
        services.Should().NotContain(sd =>
            sd.ImplementationType == typeof(AbstractPermissionProvider));
    }
}
