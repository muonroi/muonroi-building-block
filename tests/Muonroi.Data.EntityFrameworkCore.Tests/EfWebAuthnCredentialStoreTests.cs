namespace Muonroi.Data.EntityFrameworkCore.Tests;

public class EfWebAuthnCredentialStoreTests
{
    private sealed class WebAuthnTestDbContext(DbContextOptions<WebAuthnTestDbContext> options)
        : MDbContext(options, new NoMediator(), new TestLicenseGuard(), null, new MDateTimeService())
    {
    }

    private static WebAuthnTestDbContext CreateDb()
    {
        DbContextOptions<WebAuthnTestDbContext> options = new DbContextOptionsBuilder<WebAuthnTestDbContext>()
            .UseInMemoryDatabase("WebAuthnDb_" + Guid.NewGuid())
            .Options;
        return new WebAuthnTestDbContext(options);
    }

    [Fact]
    public async Task Save_Get_And_Update_Credentials_Work_EndToEnd()
    {
        using WebAuthnTestDbContext db = CreateDb();
        EfWebAuthnCredentialStore store = new(db);

        Guid user1 = Guid.NewGuid();
        Guid user2 = Guid.NewGuid();
        byte[] credId1 = [1, 2, 3, 4];
        byte[] credId2 = [5, 6, 7, 8];
        DateTime now = DateTime.UtcNow;

        WebAuthnCredentialInfo info1 = new()
        {
            TenantId = "tenant-a",
            UserId = user1,
            CredentialId = credId1,
            PublicKey = [10, 20, 30],
            SignCount = 1,
            AaGuid = Guid.NewGuid(),
            CredType = "public-key",
            IsBackupEligible = true,
            IsBackedUp = false,
            UserHandle = "u1-handle",
            LastUsedAt = now
        };

        WebAuthnCredentialInfo info2 = new()
        {
            TenantId = "tenant-a",
            UserId = user2,
            CredentialId = credId2,
            PublicKey = [40, 50, 60],
            SignCount = 2,
            AaGuid = Guid.NewGuid(),
            CredType = "public-key",
            IsBackupEligible = false,
            IsBackedUp = false,
            UserHandle = "u2-handle",
            LastUsedAt = now
        };

        await store.SaveCredentialAsync(info1);
        await store.SaveCredentialAsync(info2);

        List<byte[]> user1Ids = await store.GetCredentialIdsByUserAsync("tenant-a", user1);
        user1Ids.Should().HaveCount(1);
        user1Ids[0].Should().Equal(credId1);

        List<WebAuthnCredentialInfo> user1Creds = await store.GetCredentialsByUserAsync("tenant-a", user1);
        user1Creds.Should().HaveCount(1);
        user1Creds[0].SignCount.Should().Be(1u);
        user1Creds[0].PublicKey.Should().Equal(10, 20, 30);
        user1Creds[0].UserHandle.Should().Be("u1-handle");

        List<byte[]> allTenantIds = await store.GetAllCredentialIdsAsync("tenant-a");
        allTenantIds.Should().HaveCount(2);

        // Update existing credential
        DateTime updatedAt = now.AddMinutes(5);
        info1.SignCount = 9;
        info1.IsBackedUp = true;
        info1.LastUsedAt = updatedAt;
        info1.UserHandle = "u1-updated";
        await store.UpdateCredentialAsync(info1);

        List<WebAuthnCredentialInfo> afterUpdate = await store.GetCredentialsByUserAsync("tenant-a", user1);
        afterUpdate[0].SignCount.Should().Be(9u);
        afterUpdate[0].IsBackedUp.Should().BeTrue();
        afterUpdate[0].LastUsedAt.Should().Be(updatedAt);
        afterUpdate[0].UserHandle.Should().Be("u1-updated");

        // Update non-existent credential is a safe no-op
        WebAuthnCredentialInfo missing = new()
        {
            TenantId = "tenant-a",
            UserId = Guid.NewGuid(),
            CredentialId = [99, 98, 97],
            PublicKey = [1],
            SignCount = 5
        };
        await store.UpdateCredentialAsync(missing);
        (await db.WebAuthnCredentials.CountAsync()).Should().Be(2);
    }
}
