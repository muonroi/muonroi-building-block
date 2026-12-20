namespace Muonroi.Auth.Tests.Helpers;

public sealed class BCryptPasswordHasherTests
{
    private readonly BCryptPasswordHasher _hasher = new();

    [Fact]
    public void HashPassword_GeneratesUniqueSaltPerCall()
    {
        string hash1 = _hasher.HashPassword("StrongPassword!123", out string salt1);
        string hash2 = _hasher.HashPassword("StrongPassword!123", out string salt2);

        salt1.Should().NotBe(salt2);
        hash1.Should().NotBe(hash2);
        salt1.Should().MatchRegex("^\\$2[aby]?\\$\\d{2}\\$[./A-Za-z0-9]{22}$");
        salt2.Should().MatchRegex("^\\$2[aby]?\\$\\d{2}\\$[./A-Za-z0-9]{22}$");
    }

    [Fact]
    public void VerifyPassword_ReturnsTrueForMatchingPassword_AndFalseForWrongPassword()
    {
        const string password = "Another$trongPass1";
        string hash = _hasher.HashPassword(password, out string salt);

        _hasher.VerifyPassword(password, hash).Should().BeTrue();
        _hasher.VerifyPassword("WrongPassword", hash).Should().BeFalse();
        salt.Should().MatchRegex("^\\$2[aby]?\\$\\d{2}\\$[./A-Za-z0-9]{22}$");
    }
}
