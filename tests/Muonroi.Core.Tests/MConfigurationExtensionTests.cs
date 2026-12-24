using NSubstitute;

namespace Muonroi.Core.Tests;

public class MConfigurationExtensionTests
{
    private const string TestSecretKey = "config-secret-key-xyz";

    private sealed class SampleOptions
    {
        public string Name { get; set; } = "default";
        public int Count { get; set; } = 42;
    }

    [Fact]
    public void GetOptions_Binds_Section_Successfully()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sample:Name"] = "custom",
                ["Sample:Count"] = "7"
            })
            .Build();

        SampleOptions options = configuration.GetOptions<SampleOptions>("Sample");

        options.Name.Should().Be("custom");
        options.Count.Should().Be(7);
    }

    [Fact]
    public void GetOptions_Throws_When_Configuration_Null_Or_Section_Empty()
    {
        IConfiguration configuration = new ConfigurationBuilder().Build();

        Action nullConfig = () => MConfigurationExtension.GetOptions<SampleOptions>(null!, "Sample");
        Action emptySection = () => configuration.GetOptions<SampleOptions>(string.Empty);

        nullConfig.Should().Throw<MArgumentException>();
        emptySection.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void GetOptions_Ignores_Binding_Errors_And_Returns_Default_Model()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sample:Count"] = "not-an-integer"
            })
            .Build();

        SampleOptions options = configuration.GetOptions<SampleOptions>("Sample");

        options.Name.Should().Be("default");
        options.Count.Should().Be(42);
    }

    [Fact]
    public void ConfigureStartupConfig_Binds_And_Handles_Errors_And_Guards()
    {
        ServiceCollection services = [];
        IConfiguration validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Name"] = "startup",
                ["Count"] = "9"
            })
            .Build();

        SampleOptions bound = services.ConfigureStartupConfig<SampleOptions>(validConfig);
        bound.Name.Should().Be("startup");
        bound.Count.Should().Be(9);

        IConfiguration invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Count"] = "invalid-int"
            })
            .Build();

        SampleOptions fallback = services.ConfigureStartupConfig<SampleOptions>(invalidConfig);
        fallback.Count.Should().Be(42);

        Action nullServices = () => MConfigurationExtension.ConfigureStartupConfig<SampleOptions>(null!, validConfig);
        Action nullConfig = () => services.ConfigureStartupConfig<SampleOptions>(null!);

        nullServices.Should().Throw<MArgumentException>();
        nullConfig.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void GetConfigHelper_Returns_Plain_Value_When_Encryption_Disabled()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "false",
                ["MyKey"] = "value"
            })
            .Build();

        configuration.GetConfigHelper("MyKey").Should().Be("value");
    }

    [Fact]
    public void GetConfigHelper_Returns_Empty_When_Key_Missing()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "false"
            })
            .Build();

        configuration.GetConfigHelper("Missing").Should().BeEmpty();
    }

    [Fact]
    public void GetConfigHelper_Decrypts_Value_When_Encryption_Enabled()
    {
        string encrypted = MCryptographyExtension.Encrypt(TestSecretKey, "decrypted-secret");
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "true",
                ["SecretKey"] = TestSecretKey,
                ["MyKey"] = encrypted
            })
            .Build();

        configuration.GetConfigHelper("MyKey").Should().Be("decrypted-secret");
    }

    [Fact]
    public void GetConfigHelper_Returns_Raw_Value_On_CryptographicException()
    {
        // Use a deterministic truncated-block base64 payload (16-byte IV + 9-byte incomplete AES block)
        // so AES-CBC decryption deterministically throws CryptographicException instead of hitting the
        // 1-in-256 random PKCS7 padding collision when decrypting a random IV with a wrong key.
        string encryptedWithOtherKey = Convert.ToBase64String(new byte[25]);
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "true",
                ["SecretKey"] = TestSecretKey,
                ["MyKey"] = encryptedWithOtherKey
            })
            .Build();

        configuration.GetConfigHelper("MyKey").Should().Be(encryptedWithOtherKey);
    }

    [Fact]
    public void GetConfigHelper_Throws_When_Encryption_Enabled_And_SecretKey_Missing()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "true",
                ["MyKey"] = "some-value"
            })
            .Build();

        Action act = () => configuration.GetConfigHelper("MyKey");

        act.Should().Throw<MConfigurationException>();
    }

    [Fact]
    public void GetCryptConfigValue_Throws_When_Key_Is_Empty()
    {
        IConfiguration configuration = new ConfigurationBuilder().Build();

        Action action = () => configuration.GetCryptConfigValue(string.Empty);

        action.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void GetCryptConfigValue_With_SecretKey_Covers_All_Branches()
    {
        string encrypted = MCryptographyExtension.Encrypt(TestSecretKey, "plain-value");
        string saltedKey = MCryptographyExtension.GenerateSha256String(TestSecretKey + "my-salt");
        string saltedEncrypted = MCryptographyExtension.Encrypt(saltedKey, "salted-value");

        IConfiguration encryptedConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "true",
                ["Key1"] = encrypted,
                ["KeySalted"] = saltedEncrypted,
                ["EmptyKey"] = ""
            })
            .Build();

        IConfiguration disabledConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "false",
                ["Key1"] = encrypted
            })
            .Build();

        Action emptyKey = () => encryptedConfig.GetCryptConfigValue(string.Empty, TestSecretKey);
        emptyKey.Should().Throw<MArgumentException>();

        encryptedConfig.GetCryptConfigValue("MissingKey", TestSecretKey).Should().BeNull();
        encryptedConfig.GetCryptConfigValue("EmptyKey", TestSecretKey).Should().BeEmpty();
        disabledConfig.GetCryptConfigValue("Key1", TestSecretKey).Should().Be(encrypted);

        Action emptySecret = () => encryptedConfig.GetCryptConfigValue("Key1", string.Empty);
        emptySecret.Should().Throw<MArgumentException>();

        encryptedConfig.GetCryptConfigValue("Key1", TestSecretKey).Should().Be("plain-value");
        encryptedConfig.GetCryptConfigValue("KeySalted", TestSecretKey, "my-salt").Should().Be("salted-value");
    }

    [Fact]
    public void GetCryptConfigValue_With_UseConfiguredSecretKey_Covers_All_Branches()
    {
        string encryptedConfigured = MCryptographyExtension.Encrypt(TestSecretKey, "configured-val");
        string encryptedExplicit = MCryptographyExtension.Encrypt("explicit-key", "explicit-val");

        IConfiguration configWithSecret = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "true",
                ["SecretKey"] = TestSecretKey,
                ["ConfiguredKey"] = encryptedConfigured,
                ["ExplicitKey"] = encryptedExplicit
            })
            .Build();

        IConfiguration configWithoutSecret = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "true",
                ["ConfiguredKey"] = encryptedConfigured
            })
            .Build();

        IConfiguration disabledConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "false",
                ["ConfiguredKey"] = encryptedConfigured
            })
            .Build();

        Action emptyKey = () => configWithSecret.GetCryptConfigValue(string.Empty, true, string.Empty);
        emptyKey.Should().Throw<MArgumentException>();

        configWithSecret.GetCryptConfigValue("Missing", true, string.Empty).Should().BeNull();
        disabledConfig.GetCryptConfigValue("ConfiguredKey", true, string.Empty).Should().Be(encryptedConfigured);

        configWithSecret.GetCryptConfigValue("ConfiguredKey", useConfiguredSecretKey: true, secretKey: string.Empty)
            .Should().Be("configured-val");

        Action missingConfiguredSecret = () =>
            configWithoutSecret.GetCryptConfigValue("ConfiguredKey", useConfiguredSecretKey: true, secretKey: string.Empty);
        missingConfiguredSecret.Should().Throw<MArgumentException>();

        configWithSecret.GetCryptConfigValue("ExplicitKey", useConfiguredSecretKey: false, secretKey: "explicit-key")
            .Should().Be("explicit-val");

        Action emptyExplicitSecret = () =>
            configWithSecret.GetCryptConfigValue("ExplicitKey", useConfiguredSecretKey: false, secretKey: string.Empty);
        emptyExplicitSecret.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void GetCryptConfigValueCipherText_Covers_All_Branches()
    {
        string encryptedNoSalt = MCryptographyExtension.Encrypt(TestSecretKey, "plain-no-salt");
        string seedKey = MCryptographyExtension.GenerateSha256String(TestSecretKey + "proj-seed");
        string encryptedWithSeed = MCryptographyExtension.Encrypt(seedKey, "plain-seed");
        string explicitSaltKey = MCryptographyExtension.GenerateSha256String(TestSecretKey + "explicit-salt");
        string encryptedWithExplicitSalt = MCryptographyExtension.Encrypt(explicitSaltKey, "plain-explicit-salt");

        IConfiguration disabledConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "false"
            })
            .Build();

        IConfiguration missingSecretConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "true"
            })
            .Build();

        IConfiguration noSeedConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "true",
                ["SecretKey"] = TestSecretKey
            })
            .Build();

        IConfiguration withSeedConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "true",
                ["SecretKey"] = TestSecretKey,
                ["LicenseConfigs:ProjectSeed"] = "proj-seed"
            })
            .Build();

        noSeedConfig.GetCryptConfigValueCipherText(null).Should().BeNull();
        noSeedConfig.GetCryptConfigValueCipherText(string.Empty).Should().BeEmpty();
        disabledConfig.GetCryptConfigValueCipherText(encryptedNoSalt).Should().Be(encryptedNoSalt);

        Action missingSecret = () => missingSecretConfig.GetCryptConfigValueCipherText(encryptedNoSalt);
        missingSecret.Should().Throw<MArgumentException>();

        noSeedConfig.GetCryptConfigValueCipherText(encryptedNoSalt).Should().Be("plain-no-salt");
        withSeedConfig.GetCryptConfigValueCipherText(encryptedWithSeed).Should().Be("plain-seed");
        withSeedConfig.GetCryptConfigValueCipherText(encryptedWithExplicitSalt, "explicit-salt")
            .Should().Be("plain-explicit-salt");
    }

    [Fact]
    public void ConfigureDictionary_Binds_KeyValue_Pairs_And_Null_Values()
    {
        ServiceCollection services = [];
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Test:One"] = "1",
                ["Test:Two"] = "2",
                ["Test:Nested:Sub"] = "subval"
            })
            .Build();

        services.ConfigureDictionary<Dictionary<string, string>>(configuration.GetSection("Test"));
        using ServiceProvider provider = services.BuildServiceProvider();

        Dictionary<string, string> options =
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Dictionary<string, string>>>().Value;

        options.Should().ContainKey("One").WhoseValue.Should().Be("1");
        options.Should().ContainKey("Two").WhoseValue.Should().Be("2");
        options.Should().ContainKey("Nested").WhoseValue.Should().BeEmpty();
    }

    [Fact]
    public void ConfigureDictionary_Throws_On_Duplicate_Keys()
    {
        ServiceCollection services = [];
        IConfigurationSection dup1 = Substitute.For<IConfigurationSection>();
        dup1.Key.Returns("Dup");
        dup1.Value.Returns("1");

        IConfigurationSection dup2 = Substitute.For<IConfigurationSection>();
        dup2.Key.Returns("Dup");
        dup2.Value.Returns("2");

        IConfigurationSection section = Substitute.For<IConfigurationSection>();
        section.Path.Returns("Test");
        section.GetChildren().Returns([dup1, dup2]);

        Action act = () => services.ConfigureDictionary<Dictionary<string, string>>(section);

        act.Should().Throw<MArgumentException>()
            .WithMessage("*An item with the same key has already been added*Test:Dup*");
    }
}
