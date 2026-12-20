namespace Muonroi.Auth.Tests;

using Microsoft.Extensions.Caching.Distributed;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Reflection;

public class RedisRsaKeyStoreTests
{
    private readonly IDistributedCache _cache;
    private readonly IConfiguration _configuration;
    private readonly TestRsaKeyStore _store;
    private readonly byte[] _masterKey = new byte[32];

    private class ManualJsonService : IMJsonSerializeService
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            IncludeFields = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        public string Serialize<T>(T obj) => JsonSerializer.Serialize(obj, Options);
        public T? Deserialize<T>(string text) => JsonSerializer.Deserialize<T>(text, Options);
    }

    private class TestRsaKeyStore(IDistributedCache cache, IConfiguration configuration, IMJsonSerializeService jsonService)
        : RedisRsaKeyStore(cache, configuration, jsonService)
    {
        public SecurityKey? DummyKey { get; set; }

        protected override string EncryptPrivateParameters(RSAParameters parameters)
        {
            return "dummy-encrypted";
        }

        protected override RSAParameters DecryptPrivateParameters(string encodedPayload)
        {
            return new RSAParameters();
        }

        public override SecurityKey? GetKey(string kid)
        {
            if (string.IsNullOrWhiteSpace(kid)) return null;
            return DummyKey;
        }
    }

    public RedisRsaKeyStoreTests()
    {
        // Fixed 32-byte master key for AesGcm
        _masterKey = new byte[32];
        for (int i = 0; i < 32; i++) _masterKey[i] = (byte)i;
        var masterKeyBase64 = Convert.ToBase64String(_masterKey);

        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:RsaMasterKey"] = masterKeyBase64
            })
            .Build();

        var services = new ServiceCollection();
        services.AddDistributedMemoryCache();
        var serviceProvider = services.BuildServiceProvider();
        _cache = serviceProvider.GetRequiredService<IDistributedCache>();
        var jsonService = new ManualJsonService();

        _store = new TestRsaKeyStore(_cache, _configuration, jsonService);
        
        using var rsa = RSA.Create();
        _store.DummyKey = new RsaSecurityKey(rsa.ExportParameters(true));
        
        _store.RotateKeys();
    }

    [Fact]
    public void RotateKeys_ShouldSetCacheKeys()
    {
        // Act
        _store.RotateKeys();

        // Assert
        _cache.GetString("rsakey:current").Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void GetKey_ShouldReturnNull_WhenKidIsEmpty()
    {
        // Act
        var result = _store.GetKey("");

        // Assert
        result.Should().BeNull();
    }

    [Fact]
    public void GetJsonWebKeySet_ShouldReturnKeys()
    {
        // Arrange
        _store.RotateKeys();

        // Act
        var jwks = _store.GetJsonWebKeySet();

        // Assert
        jwks.Keys.Should().NotBeEmpty();
    }

    [Fact]
    public void GetCurrentSigningCredentials_ShouldWork()
    {
        // Act
        var credentials = _store.GetCurrentSigningCredentials();

        // Assert
        credentials.Should().NotBeNull();
    }

    [Fact]
    public void Ctor_ShouldThrow_WhenMasterKeyMissing()
    {
        IConfiguration emptyConfig = new ConfigurationBuilder().Build();
        Action act = () => _ = new RedisRsaKeyStore(_cache, emptyConfig, new ManualJsonService());

        act.Should().Throw<MConfigurationException>();
    }

    [Fact]
    public void Ctor_ShouldThrow_WhenMasterKeyWrongLength()
    {
        IConfiguration shortKeyConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:RsaMasterKey"] = Convert.ToBase64String(new byte[16])
            })
            .Build();

        Action act = () => _ = new RedisRsaKeyStore(_cache, shortKeyConfig, new ManualJsonService());

        act.Should().Throw<MConfigurationException>();
    }

    [Fact]
    public void Ctor_ShouldNotRotate_WhenCurrentKidAlreadyExists()
    {
        IDistributedCache cache = CreateMemoryCache();
        cache.SetString("rsakey:current", "existing-kid");

        _ = new RedisRsaKeyStore(cache, _configuration, new ManualJsonService());

        cache.GetString("rsakey:current").Should().Be("existing-kid");
    }

    [Fact]
    public void GetKey_RealStore_ShouldHandleEmptyMissingShortAndMalformedEncryptedPayloads()
    {
        IDistributedCache cache = CreateMemoryCache();
        RedisRsaKeyStore realStore = new(cache, _configuration, new ManualJsonService());

        realStore.GetKey(string.Empty).Should().BeNull();
        realStore.GetKey("   ").Should().BeNull();
        realStore.GetKey("missing-kid").Should().BeNull();

        cache.SetString("rsakey:private:short-kid", Convert.ToBase64String(new byte[10]));
        Action actShort = () => realStore.GetKey("short-kid");
        actShort.Should().Throw<SecurityTokenException>()
            .WithMessage("Invalid encrypted RSA payload.");

        string currentKid = cache.GetString("rsakey:current")!;
        Action actDecrypt = () => realStore.GetKey(currentKid);
        actDecrypt.Should().Throw<SecurityTokenException>()
            .WithMessage("Failed to restore RSA private key.");
    }

    [Fact]
    public void GetKey_RealImplementation_ShouldImportParametersAndReturnRsaSecurityKey()
    {
        IDistributedCache cache = CreateMemoryCache();
        DecryptOnlyRsaKeyStore store = new(cache, _configuration, new ManualJsonService());
        string currentKid = cache.GetString("rsakey:current")!;

        SecurityKey? key = store.GetKey(currentKid);

        key.Should().BeOfType<RsaSecurityKey>();
        key!.KeyId.Should().Be(currentKid);
    }

    [Fact]
    public void GetCurrentSigningCredentials_ShouldRotate_WhenCurrentKidMissing()
    {
        IDistributedCache cache = CreateMemoryCache();
        DecryptOnlyRsaKeyStore store = new(cache, _configuration, new ManualJsonService());
        cache.Remove("rsakey:current");

        SigningCredentials credentials = store.GetCurrentSigningCredentials();

        credentials.Should().NotBeNull();
        credentials.Algorithm.Should().Be(SecurityAlgorithms.RsaSha256);
        cache.GetString("rsakey:current").Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void GetCurrentSigningCredentials_ShouldRotateAndRecover_WhenPrivateKeyMissing()
    {
        IDistributedCache cache = CreateMemoryCache();
        DecryptOnlyRsaKeyStore store = new(cache, _configuration, new ManualJsonService());
        string oldKid = cache.GetString("rsakey:current")!;
        cache.Remove($"rsakey:private:{oldKid}");

        SigningCredentials credentials = store.GetCurrentSigningCredentials();

        credentials.Should().NotBeNull();
        cache.GetString("rsakey:current").Should().NotBe(oldKid);
    }

    [Fact]
    public void GetCurrentSigningCredentials_ShouldFail_WhenCurrentKidStillMissingAfterRotation()
    {
        IDistributedCache nullCache = Substitute.For<IDistributedCache>();
        nullCache.Get(Arg.Any<string>()).Returns((byte[]?)null);
        RedisRsaKeyStore store = new(nullCache, _configuration, new ManualJsonService());

        Action act = () => store.GetCurrentSigningCredentials();

        act.Should().Throw<MInternalException>()
            .WithMessage("*Unable to resolve current RSA key id*");
    }

    [Fact]
    public void GetCurrentSigningCredentials_ShouldFail_WhenFallbackKeyNotRsaSecurityKey()
    {
        IDistributedCache cache = CreateMemoryCache();
        TestRsaKeyStore store = new(cache, _configuration, new ManualJsonService())
        {
            DummyKey = new SymmetricSecurityKey(new byte[32])
        };

        Action act = () => store.GetCurrentSigningCredentials();

        act.Should().Throw<MInternalException>()
            .WithMessage("*Unable to resolve current RSA signing key*");
    }

    [Fact]
    public void GetJsonWebKeySet_ShouldSkipMissingPublicKey_AndHandleNullKeyOrder()
    {
        IDistributedCache cache = CreateMemoryCache();
        RedisRsaKeyStore store = new(cache, _configuration, new ManualJsonService());
        string currentKid = cache.GetString("rsakey:current")!;
        cache.Remove($"rsakey:public:{currentKid}");

        JsonWebKeySet skippedJwks = store.GetJsonWebKeySet();
        skippedJwks.Keys.Should().BeEmpty();

        cache.SetString("rsakey:index", "null");
        JsonWebKeySet nullOrderJwks = store.GetJsonWebKeySet();
        nullOrderJwks.Keys.Should().BeEmpty();
    }

    [Fact]
    public void RotateKeys_ShouldPruneKeysBeyondTwo()
    {
        IDistributedCache cache = CreateMemoryCache();
        RedisRsaKeyStore store = new(cache, _configuration, new ManualJsonService());
        string firstKid = cache.GetString("rsakey:current")!;

        store.RotateKeys();
        store.RotateKeys();

        cache.GetString($"rsakey:private:{firstKid}").Should().BeNull();
        cache.GetString($"rsakey:public:{firstKid}").Should().BeNull();
    }

    private static IDistributedCache CreateMemoryCache()
    {
        ServiceCollection services = new();
        services.AddDistributedMemoryCache();
        return services.BuildServiceProvider().GetRequiredService<IDistributedCache>();
    }

    private sealed class DecryptOnlyRsaKeyStore(IDistributedCache cache, IConfiguration configuration, IMJsonSerializeService jsonService)
        : RedisRsaKeyStore(cache, configuration, jsonService)
    {
        protected override RSAParameters DecryptPrivateParameters(string encodedPayload)
        {
            using RSA rsa = RSA.Create(2048);
            return rsa.ExportParameters(true);
        }
    }
}
