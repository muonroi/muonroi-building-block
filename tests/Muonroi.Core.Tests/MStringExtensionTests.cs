namespace Muonroi.Core.Tests;

public class MStringExtensionTests
{
    [Fact]
    public void ToBase64String_Null_And_Empty_Returns_Empty()
    {
        Assert.Equal(string.Empty, MStringExtension.ToBase64String(null!));
        Assert.Equal(string.Empty, string.Empty.ToBase64String());
    }

    [Fact]
    public void ToBase64String_Valid_String_Returns_Base64()
    {
        Assert.Equal("dGVzdA==", "test".ToBase64String());
    }

    [Fact]
    public void FromBase64String_Null_Or_Empty_Returns_Empty()
    {
        Assert.Equal(string.Empty, MStringExtension.FromBase64String(null!));
        Assert.Equal(string.Empty, string.Empty.FromBase64String());

        string encoded = "dGVzdA==";
        Assert.Equal("test", encoded.FromBase64String());
    }

    [Fact]
    public void Truncate_Long_String_Returns_Truncated()
    {
        string result = "abcdef".Truncate(3)!;

        Assert.Equal("abc", result);
    }

    [Fact]
    public void Truncate_Short_Or_Equal_String_Returns_Original()
    {
        Assert.Equal("abc", "abc".Truncate(3));
        Assert.Equal("abc", "abc".Truncate(10));
    }

    [Fact]
    public void Truncate_Null_Throws()
    {
        Assert.Throws<MArgumentException>(() => MStringExtension.Truncate(null, 1));
    }

    [Fact]
    public void Left_Valid_Length_Returns_Substring()
    {
        Assert.Equal("ab", "abcdef".Left(2));
        Assert.Equal("abcdef", "abcdef".Left(6));
    }

    [Fact]
    public void Left_Length_Greater_Than_String_Throws()
    {
        Assert.Throws<MArgumentException>(() => "abc".Left(5));
    }

    [Fact]
    public void Left_Null_String_Throws()
    {
        Assert.Throws<MArgumentException>(() => MStringExtension.Left(null, 1));
    }

    [Fact]
    public void NormalizeString_Removes_Diacritics()
    {
        const string input = "\u0110\u1ea5T  \u0111\u01b0\u1eddng N\u01b0\u1edbc ";

        string normalized = input.NormalizeString();

        Assert.Equal("datduongnuoc", normalized);
    }

    [Fact]
    public void DecryptConfigurationValue_Covers_All_Branches()
    {
        const string secretKey = "string-ext-secret";
        string encryptedDefault = MCryptographyExtension.Encrypt(secretKey, "default-secret-val");
        string encryptedCustom = MCryptographyExtension.Encrypt("custom-key", "custom-secret-val");

        IConfiguration enabledConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "true",
                ["SecretKey"] = secretKey,
                ["CustomConfigKey"] = encryptedCustom
            })
            .Build();

        IConfiguration disabledConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "false"
            })
            .Build();

        MStringExtension.DecryptConfigurationValue(enabledConfig, null, true).Should().BeNull();
        MStringExtension.DecryptConfigurationValue(enabledConfig, string.Empty, true).Should().BeEmpty();
        MStringExtension.DecryptConfigurationValue(disabledConfig, "plain", true).Should().Be("plain");

        MStringExtension.DecryptConfigurationValue(enabledConfig, encryptedDefault, isSecrectDefault: true)
            .Should().Be("default-secret-val");

        MStringExtension.DecryptConfigurationValue(enabledConfig, "CustomConfigKey", isSecrectDefault: false, sereckey: "custom-key")
            .Should().Be("custom-secret-val");
    }
}
