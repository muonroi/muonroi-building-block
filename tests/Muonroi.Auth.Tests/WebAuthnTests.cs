namespace Muonroi.Auth.Tests;

using Muonroi.Auth.Mfa.WebAuthenticate;
using Muonroi.Core.Abstractions.Interfaces;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.Extensions.Caching.Distributed;

public class WebAuthnTests
{
    private readonly IWebAuthnCredentialStore _credentialStore = Substitute.For<IWebAuthnCredentialStore>();
    private readonly IFido2 _fido2 = Substitute.For<IFido2>();
    private readonly IDistributedCache _cache = Substitute.For<IDistributedCache>();
    private readonly IMJsonSerializeService _jsonService = Substitute.For<IMJsonSerializeService>();
    private readonly IMDateTimeService _dateTimeService = Substitute.For<IMDateTimeService>();
    private readonly WebAuthenticateService _service;

    public WebAuthnTests()
    {
        _credentialStore.GetCredentialIdsByUserAsync(Arg.Any<string?>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new List<byte[]>());
        _credentialStore.GetCredentialsByUserAsync(Arg.Any<string?>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new List<WebAuthnCredentialInfo>());
        _credentialStore.GetAllCredentialIdsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new List<byte[]>());

        _service = new WebAuthenticateService(_fido2, _cache, _credentialStore, _jsonService, _dateTimeService);
    }

    [Fact]
    public void AddWebAuthn_ShouldRegisterServices()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WebAuthn:ServerDomain"] = "localhost",
                ["WebAuthn:ServerName"] = "Test"
            })
            .Build();

        // Act
        services.AddWebAuthn(configuration);

        // Assert
        services.Any(d => d.ServiceType == typeof(WebAuthenticateService)).Should().BeTrue();
    }

    [Fact]
    public async Task BeginRegistrationAsync_ShouldReturnOptions()
    {
        // Arrange
        var userId = Guid.NewGuid();
        var options = new CredentialCreateOptions
        {
            Rp = new PublicKeyCredentialRpEntity("id", "name"),
            User = new Fido2User { Id = [1], Name = "name", DisplayName = "display" },
            Challenge = [1],
            PubKeyCredParams = []
        };
        _fido2.RequestNewCredential(Arg.Any<RequestNewCredentialParams>())
            .Returns(options);

        // Act
        var result = await _service.BeginRegistrationAsync(userId, "user", "display", CancellationToken.None);

        // Assert
        result.Should().BeSameAs(options);
        await _cache.Received().SetAsync(Arg.Is<string>(s => s.StartsWith("webauthn:reg:")), Arg.Any<byte[]>(), Arg.Any<DistributedCacheEntryOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BeginAuthenticationAsync_ShouldReturnOptions()
    {
        // Arrange
        var userId = Guid.NewGuid();
        var options = new AssertionOptions
        {
            Challenge = [1]
        };
        _fido2.GetAssertionOptions(Arg.Any<GetAssertionOptionsParams>())
            .Returns(options);

        // Act
        var result = await _service.BeginAuthenticationAsync(userId, CancellationToken.None);

        // Assert
        result.Should().BeSameAs(options);
        await _cache.Received().SetAsync(Arg.Is<string>(s => s.StartsWith("webauthn:auth:")), Arg.Any<byte[]>(), Arg.Any<DistributedCacheEntryOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void AddWebAuthn_ShouldThrow_WhenConfigurationIsNull()
    {
        ServiceCollection services = new();

        Action act = () => services.AddWebAuthn(null!);

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void AddWebAuthn_ShouldBindConfiguredFido2Options()
    {
        ServiceCollection services = new();
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WebAuthn:ServerDomain"] = "example.com",
                ["WebAuthn:ServerName"] = "Example App",
                ["WebAuthn:Origins:0"] = "https://example.com"
            })
            .Build();

        services.AddWebAuthn(configuration);
        using ServiceProvider provider = services.BuildServiceProvider();

        Fido2Configuration options = provider.GetRequiredService<IOptions<Fido2Configuration>>().Value;
        options.ServerDomain.Should().Be("example.com");
        options.ServerName.Should().Be("Example App");
        options.Origins.Should().Contain("https://example.com");
        options.TimestampDriftTolerance.Should().Be(300_000);
    }

    [Fact]
    public void AddWebAuthn_ShouldUseDefaults_WhenConfigSectionMissing()
    {
        ServiceCollection services = new();
        IConfiguration configuration = new ConfigurationBuilder().Build();

        services.AddWebAuthn(configuration);
        using ServiceProvider provider = services.BuildServiceProvider();

        Fido2Configuration options = provider.GetRequiredService<IOptions<Fido2Configuration>>().Value;
        options.ServerDomain.Should().Be(string.Empty);
        options.ServerName.Should().Be("Muonroi");
        options.Origins.Should().BeEmpty();
        options.TimestampDriftTolerance.Should().Be(300_000);
    }

    [Theory]
    [InlineData("", "display")]
    [InlineData("   ", "display")]
    [InlineData("user", "")]
    [InlineData("user", "   ")]
    public async Task BeginRegistrationAsync_ShouldThrow_WhenNameOrDisplayNameEmpty(string userName, string displayName)
    {
        Func<Task> act = () => _service.BeginRegistrationAsync(Guid.NewGuid(), userName, displayName);

        await act.Should().ThrowAsync<MArgumentException>();
    }

    [Fact]
    public async Task BeginRegistrationAsync_ShouldMapExistingCredentials()
    {
        Guid userId = Guid.NewGuid();
        byte[] existingId = [1, 2, 3, 4];
        _credentialStore.GetCredentialIdsByUserAsync(Arg.Any<string?>(), userId, Arg.Any<CancellationToken>())
            .Returns([existingId]);
        RequestNewCredentialParams? captured = null;
        CredentialCreateOptions options = CreateCredentialCreateOptions();
        _fido2.RequestNewCredential(Arg.Do<RequestNewCredentialParams>(p => captured = p))
            .Returns(options);
        _jsonService.Serialize(options).Returns("{\"challenge\":\"AQ\"}");

        CredentialCreateOptions result = await _service.BeginRegistrationAsync(userId, "alice", "Alice");

        result.Should().BeSameAs(options);
        captured.Should().NotBeNull();
        captured!.ExcludeCredentials.Should().HaveCount(1);
        captured.ExcludeCredentials.First().Id.Should().Equal(existingId);
    }

    [Fact]
    public async Task BeginAuthenticationAsync_ShouldMapAllowedCredentials()
    {
        Guid userId = Guid.NewGuid();
        byte[] existingId = [5, 6, 7, 8];
        _credentialStore.GetCredentialIdsByUserAsync(Arg.Any<string?>(), userId, Arg.Any<CancellationToken>())
            .Returns([existingId]);
        GetAssertionOptionsParams? captured = null;
        AssertionOptions options = new() { Challenge = [1] };
        _fido2.GetAssertionOptions(Arg.Do<GetAssertionOptionsParams>(p => captured = p))
            .Returns(options);
        _jsonService.Serialize(options).Returns("{\"challenge\":\"AQ\"}");

        AssertionOptions result = await _service.BeginAuthenticationAsync(userId);

        result.Should().BeSameAs(options);
        captured.Should().NotBeNull();
        captured!.AllowedCredentials.Should().HaveCount(1);
        captured.AllowedCredentials.First().Id.Should().Equal(existingId);
    }

    [Fact]
    public async Task CompleteRegistrationAsync_ShouldThrow_WhenResponseIsNull()
    {
        Func<Task> act = () => _service.CompleteRegistrationAsync(Guid.NewGuid(), null!);

        await act.Should().ThrowAsync<MArgumentException>();
    }

    [Fact]
    public async Task CompleteRegistrationAsync_ShouldThrow_WhenChallengeMissing()
    {
        Guid userId = Guid.NewGuid();
        _cache.GetAsync($"webauthn:reg:{userId:N}", Arg.Any<CancellationToken>())
            .Returns((byte[]?)null);

        Func<Task> act = () => _service.CompleteRegistrationAsync(userId, CreateAttestationResponse());

        await act.Should().ThrowAsync<MInternalException>()
            .WithMessage("*Registration challenge not found or expired*");
    }

    [Fact]
    public async Task CompleteRegistrationAsync_ShouldThrow_WhenChallengePayloadInvalid()
    {
        Guid userId = Guid.NewGuid();
        _cache.GetAsync($"webauthn:reg:{userId:N}", Arg.Any<CancellationToken>())
            .Returns(Encoding.UTF8.GetBytes("{invalid}"));
        _jsonService.Deserialize<CredentialCreateOptions>("{invalid}")
            .Returns((CredentialCreateOptions?)null);

        Func<Task> act = () => _service.CompleteRegistrationAsync(userId, CreateAttestationResponse());

        await act.Should().ThrowAsync<MInternalException>()
            .WithMessage("*Registration challenge payload is invalid*");
    }

    [Theory]
    [InlineData(false, false, false, 2)]
    [InlineData(true, false, true, 3)]
    [InlineData(false, true, true, 3)]
    public async Task CompleteRegistrationAsync_ShouldSaveCredential_InvokeUniquenessCallback_AndReturnResult(
        bool isBackupEligible,
        bool isBackedUp,
        bool expectedSyncable,
        int expectedAal)
    {
        Guid userId = Guid.NewGuid();
        byte[] credId = [10, 20, 30];
        byte[] existingId = [99, 98, 97];
        CredentialCreateOptions options = CreateCredentialCreateOptions();
        _cache.GetAsync($"webauthn:reg:{userId:N}", Arg.Any<CancellationToken>())
            .Returns(Encoding.UTF8.GetBytes("{\"ok\":true}"));
        _jsonService.Deserialize<CredentialCreateOptions>("{\"ok\":true}")
            .Returns(options);
        _credentialStore.GetAllCredentialIdsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns([existingId]);

        bool uniqueForNew = false;
        bool uniqueForDuplicate = true;
        _fido2.MakeNewCredentialAsync(Arg.Any<MakeNewCredentialParams>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                MakeNewCredentialParams p = callInfo.Arg<MakeNewCredentialParams>();
                uniqueForNew = await p.IsCredentialIdUniqueToUserCallback(
                    new IsCredentialIdUniqueToUserParams(credId, options.User),
                    CancellationToken.None);
                uniqueForDuplicate = await p.IsCredentialIdUniqueToUserCallback(
                    new IsCredentialIdUniqueToUserParams(existingId, options.User),
                    CancellationToken.None);
                return new RegisteredPublicKeyCredential
                {
                    Type = PublicKeyCredentialType.PublicKey,
                    Id = credId,
                    PublicKey = [1, 2, 3],
                    SignCount = 42,
                    AaGuid = Guid.NewGuid(),
                    IsBackupEligible = isBackupEligible,
                    IsBackedUp = isBackedUp,
                    AttestationObject = [1],
                    AttestationClientDataJson = [2],
                    Transports = []
                };
            });

        WebAuthnCredentialInfo? saved = null;
        await _credentialStore.SaveCredentialAsync(Arg.Do<WebAuthnCredentialInfo>(c => saved = c), Arg.Any<CancellationToken>());

        RegistrationResult result = await _service.CompleteRegistrationAsync(userId, CreateAttestationResponse());

        uniqueForNew.Should().BeTrue();
        uniqueForDuplicate.Should().BeFalse();
        saved.Should().NotBeNull();
        saved!.UserId.Should().Be(userId);
        saved.CredentialId.Should().Equal(credId);
        saved.SignCount.Should().Be(42);
        result.UserId.Should().Be(userId);
        result.CredentialId.Should().Be(Base64UrlEncoder.Encode(credId));
        result.Syncable.Should().Be(expectedSyncable);
        result.Aal.Should().Be(expectedAal);
        await _cache.Received(1).RemoveAsync($"webauthn:reg:{userId:N}", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CompleteAuthenticationAsync_ShouldThrow_WhenResponseIsNull()
    {
        Func<Task> act = () => _service.CompleteAuthenticationAsync(Guid.NewGuid(), null!);

        await act.Should().ThrowAsync<MArgumentException>();
    }

    [Fact]
    public async Task CompleteAuthenticationAsync_ShouldThrow_WhenChallengeMissing()
    {
        Guid userId = Guid.NewGuid();
        _cache.GetAsync($"webauthn:auth:{userId:N}", Arg.Any<CancellationToken>())
            .Returns((byte[]?)null);

        Func<Task> act = () => _service.CompleteAuthenticationAsync(userId, CreateAssertionResponse(rawId: [1, 2]));

        await act.Should().ThrowAsync<MInternalException>()
            .WithMessage("*Authentication challenge not found or expired*");
    }

    [Fact]
    public async Task CompleteAuthenticationAsync_ShouldThrow_WhenChallengePayloadInvalid()
    {
        Guid userId = Guid.NewGuid();
        _cache.GetAsync($"webauthn:auth:{userId:N}", Arg.Any<CancellationToken>())
            .Returns(Encoding.UTF8.GetBytes("{bad}"));
        _jsonService.Deserialize<AssertionOptions>("{bad}")
            .Returns((AssertionOptions?)null);

        Func<Task> act = () => _service.CompleteAuthenticationAsync(userId, CreateAssertionResponse(rawId: [1, 2]));

        await act.Should().ThrowAsync<MInternalException>()
            .WithMessage("*Authentication challenge payload is invalid*");
    }

    [Fact]
    public async Task CompleteAuthenticationAsync_ShouldThrow_WhenCredentialIdMissing()
    {
        Guid userId = Guid.NewGuid();
        AssertionOptions options = new() { Challenge = [1] };
        _cache.GetAsync($"webauthn:auth:{userId:N}", Arg.Any<CancellationToken>())
            .Returns(Encoding.UTF8.GetBytes("{\"ok\":true}"));
        _jsonService.Deserialize<AssertionOptions>("{\"ok\":true}")
            .Returns(options);

        AuthenticatorAssertionRawResponse response = new()
        {
            Id = string.Empty,
            RawId = [],
            Type = PublicKeyCredentialType.PublicKey,
            Response = new AuthenticatorAssertionRawResponse.AssertionResponse
            {
                AuthenticatorData = [1],
                ClientDataJson = [2],
                Signature = [3]
            }
        };

        Func<Task> act = () => _service.CompleteAuthenticationAsync(userId, response);

        await act.Should().ThrowAsync<MInternalException>()
            .WithMessage("*does not contain credential id*");
    }

    [Fact]
    public async Task CompleteAuthenticationAsync_ShouldThrow_WhenCredentialNotFound()
    {
        Guid userId = Guid.NewGuid();
        AssertionOptions options = new() { Challenge = [1] };
        _cache.GetAsync($"webauthn:auth:{userId:N}", Arg.Any<CancellationToken>())
            .Returns(Encoding.UTF8.GetBytes("{\"ok\":true}"));
        _jsonService.Deserialize<AssertionOptions>("{\"ok\":true}")
            .Returns(options);
        _credentialStore.GetCredentialsByUserAsync(Arg.Any<string?>(), userId, Arg.Any<CancellationToken>())
            .Returns([new WebAuthnCredentialInfo { CredentialId = [9, 9, 9] }]);

        Func<Task> act = () => _service.CompleteAuthenticationAsync(userId, CreateAssertionResponse(rawId: [1, 2, 3]));

        await act.Should().ThrowAsync<MInternalException>()
            .WithMessage("*Credential not found for user*");
    }

    [Theory]
    [InlineData(false, false, 2)]
    [InlineData(true, false, 3)]
    [InlineData(false, true, 3)]
    public async Task CompleteAuthenticationAsync_ShouldVerifyAndUpdateCredential_WithIdFallbackAndUserHandle(
        bool isBackupEligible,
        bool verificationIsBackedUp,
        int expectedAal)
    {
        Guid userId = Guid.NewGuid();
        byte[] credId = [11, 22, 33];
        byte[] userHandleBytes = [44, 55, 66];
        DateTime now = new(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
        _dateTimeService.UtcNow().Returns(now);

        AssertionOptions options = new() { Challenge = [1] };
        _cache.GetAsync($"webauthn:auth:{userId:N}", Arg.Any<CancellationToken>())
            .Returns(Encoding.UTF8.GetBytes("{\"ok\":true}"));
        _jsonService.Deserialize<AssertionOptions>("{\"ok\":true}")
            .Returns(options);

        WebAuthnCredentialInfo storedCredential = new()
        {
            UserId = userId,
            CredentialId = credId,
            PublicKey = [1, 2, 3],
            SignCount = 1,
            IsBackupEligible = isBackupEligible,
            IsBackedUp = false,
            UserHandle = "old-handle"
        };
        _credentialStore.GetCredentialsByUserAsync(Arg.Any<string?>(), userId, Arg.Any<CancellationToken>())
            .Returns([new WebAuthnCredentialInfo { CredentialId = [0] }, storedCredential]);

        VerifyAssertionResult verification = new()
        {
            CredentialId = credId,
            SignCount = 5,
            IsBackedUp = verificationIsBackedUp
        };
        _fido2.MakeAssertionAsync(Arg.Any<MakeAssertionParams>(), Arg.Any<CancellationToken>())
            .Returns(verification);

        AuthenticatorAssertionRawResponse response = CreateAssertionResponse(
            id: Base64UrlEncoder.Encode(credId),
            rawId: [],
            userHandle: userHandleBytes);

        AuthenticationResult result = await _service.CompleteAuthenticationAsync(userId, response);

        result.Verification.Should().BeSameAs(verification);
        result.Aal.Should().Be(expectedAal);
        storedCredential.SignCount.Should().Be(5);
        storedCredential.IsBackedUp.Should().Be(verificationIsBackedUp);
        storedCredential.LastUsedAt.Should().Be(now);
        storedCredential.UserHandle.Should().Be(Base64UrlEncoder.Encode(userHandleBytes));
        await _credentialStore.Received(1).UpdateCredentialAsync(storedCredential, Arg.Any<CancellationToken>());
        await _cache.Received(1).RemoveAsync($"webauthn:auth:{userId:N}", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CompleteAuthenticationAsync_ShouldPreserveUserHandle_WhenResponseOrUserHandleNullOrEmpty_AndExerciseOwnerCallback()
    {
        Guid userId = Guid.NewGuid();
        byte[] credId = [7, 8, 9];
        byte[] ownerHandleBytes = [70, 80, 90];
        string encodedHandle = Base64UrlEncoder.Encode(ownerHandleBytes);

        AssertionOptions options = new() { Challenge = [1] };
        _cache.GetAsync($"webauthn:auth:{userId:N}", Arg.Any<CancellationToken>())
            .Returns(Encoding.UTF8.GetBytes("{\"ok\":true}"));
        _jsonService.Deserialize<AssertionOptions>("{\"ok\":true}")
            .Returns(options);

        WebAuthnCredentialInfo storedCredential = new()
        {
            UserId = userId,
            CredentialId = credId,
            PublicKey = [1, 2, 3],
            SignCount = 2,
            IsBackupEligible = false,
            IsBackedUp = false,
            UserHandle = encodedHandle
        };
        _credentialStore.GetCredentialsByUserAsync(Arg.Any<string?>(), userId, Arg.Any<CancellationToken>())
            .Returns([storedCredential]);
        _credentialStore.GetCredentialsByUserAsync(Arg.Any<string?>(), Guid.Empty, Arg.Any<CancellationToken>())
            .Returns([storedCredential]);

        bool unknownCredResult = true;
        bool nullHandleResult = false;
        bool emptyHandleResult = false;
        bool matchingHandleResult = false;
        bool mismatchHandleResult = true;

        _fido2.MakeAssertionAsync(Arg.Any<MakeAssertionParams>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                MakeAssertionParams p = callInfo.Arg<MakeAssertionParams>();
                unknownCredResult = await p.IsUserHandleOwnerOfCredentialIdCallback(
                    new IsUserHandleOwnerOfCredentialIdParams([1, 1, 1], ownerHandleBytes),
                    CancellationToken.None);
                nullHandleResult = await p.IsUserHandleOwnerOfCredentialIdCallback(
                    new IsUserHandleOwnerOfCredentialIdParams(credId, null!),
                    CancellationToken.None);
                emptyHandleResult = await p.IsUserHandleOwnerOfCredentialIdCallback(
                    new IsUserHandleOwnerOfCredentialIdParams(credId, []),
                    CancellationToken.None);
                matchingHandleResult = await p.IsUserHandleOwnerOfCredentialIdCallback(
                    new IsUserHandleOwnerOfCredentialIdParams(credId, ownerHandleBytes),
                    CancellationToken.None);
                mismatchHandleResult = await p.IsUserHandleOwnerOfCredentialIdCallback(
                    new IsUserHandleOwnerOfCredentialIdParams(credId, [1, 2, 3]),
                    CancellationToken.None);
                return new VerifyAssertionResult
                {
                    CredentialId = credId,
                    SignCount = 3,
                    IsBackedUp = false
                };
            });

        // Case 1: empty UserHandle preserves existing UserHandle
        AuthenticatorAssertionRawResponse emptyHandleResponse = CreateAssertionResponse(rawId: credId, userHandle: []);
        await _service.CompleteAuthenticationAsync(userId, emptyHandleResponse);
        storedCredential.UserHandle.Should().Be(encodedHandle);

        // Case 2: null Response preserves existing UserHandle
        AuthenticatorAssertionRawResponse nullResponse = new()
        {
            Id = Base64UrlEncoder.Encode(credId),
            RawId = credId,
            Type = PublicKeyCredentialType.PublicKey,
            Response = null!
        };
        await _service.CompleteAuthenticationAsync(userId, nullResponse);
        storedCredential.UserHandle.Should().Be(encodedHandle);

        unknownCredResult.Should().BeFalse();
        nullHandleResult.Should().BeTrue();
        emptyHandleResult.Should().BeTrue();
        matchingHandleResult.Should().BeTrue();
        mismatchHandleResult.Should().BeFalse();
    }

    private static CredentialCreateOptions CreateCredentialCreateOptions() => new()
    {
        Rp = new PublicKeyCredentialRpEntity("id", "name"),
        User = new Fido2User { Id = [1], Name = "name", DisplayName = "display" },
        Challenge = [1],
        PubKeyCredParams = []
    };

    private static AuthenticatorAttestationRawResponse CreateAttestationResponse() => new()
    {
        Id = "AQID",
        RawId = [1, 2, 3],
        Type = PublicKeyCredentialType.PublicKey,
        Response = new AuthenticatorAttestationRawResponse.AttestationResponse
        {
            AttestationObject = [1],
            ClientDataJson = [2]
        }
    };

    private static AuthenticatorAssertionRawResponse CreateAssertionResponse(
        string? id = null,
        byte[]? rawId = null,
        byte[]? userHandle = null) => new()
    {
        Id = id ?? Base64UrlEncoder.Encode(rawId ?? [1, 2, 3]),
        RawId = rawId ?? [1, 2, 3],
        Type = PublicKeyCredentialType.PublicKey,
        Response = new AuthenticatorAssertionRawResponse.AssertionResponse
        {
            AuthenticatorData = [1],
            ClientDataJson = [2],
            Signature = [3],
            UserHandle = userHandle
        }
    };
}
