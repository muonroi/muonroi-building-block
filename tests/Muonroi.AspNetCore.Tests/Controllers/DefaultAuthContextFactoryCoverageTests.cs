namespace Muonroi.AspNetCore.Tests.Controllers;

public sealed class DefaultAuthContextFactoryCoverageTests
{
    private static TestDbContext CreateDbContext()
    {
        DbContextOptions<TestDbContext> options = new DbContextOptionsBuilder<TestDbContext>()
            .UseInMemoryDatabase($"auth-ctx-factory-{Guid.NewGuid()}")
            .Options;
        return new TestDbContext(options);
    }

    private static string BuildUnsignedJwt(params Claim[] claims)
    {
        JwtSecurityToken token = new(
            issuer: "test-issuer",
            audience: "test-audience",
            claims: claims,
            expires: DateTime.UtcNow.AddHours(1));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    [Fact]
    public void Create_WithCachedValidatedAuthContext_ReusesItAndSetsLanguage()
    {
        using TestDbContext db = CreateDbContext();
        ResourceSetting resourceSetting = new();
        IHttpContextAccessor accessor = Substitute.For<IHttpContextAccessor>();
        DefaultHttpContext httpContext = new();
        MAuthenticateInfoContext validated = new(true)
        {
            CurrentUsername = "cached-user",
            Language = "en-US"
        };
        httpContext.Items[typeof(MAuthenticateInfoContext).FullName!] = validated;
        accessor.HttpContext.Returns(httpContext);

        DefaultAuthContextFactory factory = new(accessor, resourceSetting, new ConfigurationBuilder().Build(), db);

        IAuthenticateInfoContext result = factory.Create();

        result.Should().BeSameAs(validated);
        resourceSetting[ResourceSettingKeys.Lang].Should().Be("en-US");
    }

    [Fact]
    public void Create_WithCachedValidatedAuthContextEmptyLang_DefaultsToViVn()
    {
        using TestDbContext db = CreateDbContext();
        ResourceSetting resourceSetting = new();
        IHttpContextAccessor accessor = Substitute.For<IHttpContextAccessor>();
        DefaultHttpContext httpContext = new();
        MAuthenticateInfoContext validated = new(true) { Language = "" };
        httpContext.Items[typeof(MAuthenticateInfoContext).FullName!] = validated;
        accessor.HttpContext.Returns(httpContext);

        DefaultAuthContextFactory factory = new(accessor, resourceSetting, new ConfigurationBuilder().Build(), db);

        IAuthenticateInfoContext result = factory.Create();

        result.Should().BeSameAs(validated);
        resourceSetting[ResourceSettingKeys.Lang].Should().Be("vi-VN");
    }

    [Fact]
    public void Create_WithCachedUnauthenticatedContext_FallsBackToHeadersAndApiKey()
    {
        using TestDbContext db = CreateDbContext();
        ResourceSetting resourceSetting = new();
        IHttpContextAccessor accessor = Substitute.For<IHttpContextAccessor>();
        DefaultHttpContext httpContext = new();
        httpContext.Items[typeof(MAuthenticateInfoContext).FullName!] = new MAuthenticateInfoContext(false);
        httpContext.Items[nameof(MAuthenticateInfoContext.IsAuthenticated)] = true;
        httpContext.Request.Headers[CustomHeader.CorrelationId] = "corr-123";
        httpContext.Request.Headers.AcceptLanguage = "fr-FR,en;q=0.8";
        accessor.HttpContext.Returns(httpContext);

        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [ClaimConstants.ApiKey] = "my-api-key" })
            .Build();

        DefaultAuthContextFactory factory = new(accessor, resourceSetting, config, db);

        IAuthenticateInfoContext result = factory.Create();

        result.IsAuthenticated.Should().BeTrue();
        result.CorrelationId.Should().Be("corr-123");
        result.Language.Should().Be("fr-FR");
        result.ApiKey.Should().Be("my-api-key");
        resourceSetting[ResourceSettingKeys.Lang].Should().Be("fr-FR");
    }

    [Fact]
    public void Create_WithBearerTokenAndActiveUserInDb_AuthenticatesAndPopulatesClaims()
    {
        using TestDbContext db = CreateDbContext();
        Guid userId = Guid.NewGuid();
        db.Users.Add(new MUser
        {
            EntityId = userId,
            UserName = "alice",
            IsActive = true,
            EmailAddress = "alice@example.com",
            Name = "Alice",
            Surname = "Smith",
            Password = "hash",
            Salt = "salt"
        });
        db.SaveChanges();

        string jwt = BuildUnsignedJwt(
            new Claim(ClaimConstants.UserIdentifier, userId.ToString()),
            new Claim(ClaimConstants.Username, "alice-claim"),
            new Claim(ClaimConstants.TenantId, "tenant-1"),
            new Claim(ClaimConstants.TokenValidityKey, "vk-1"),
            new Claim(ClaimConstants.Permission, "perm-1"));

        ResourceSetting resourceSetting = new();
        IHttpContextAccessor accessor = Substitute.For<IHttpContextAccessor>();
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers.Authorization = $"Bearer {jwt}";
        accessor.HttpContext.Returns(httpContext);

        DefaultAuthContextFactory factory = new(accessor, resourceSetting, new ConfigurationBuilder().Build(), db);

        IAuthenticateInfoContext result = factory.Create();

        result.IsAuthenticated.Should().BeTrue();
        result.CurrentUserGuid.Should().Be(userId.ToString());
        result.CurrentUsername.Should().Be("alice");
        result.TenantId.Should().Be("tenant-1");
        result.TokenValidityKey.Should().Be("vk-1");
        result.Permission.Should().Be("perm-1");
    }

    [Fact]
    public void Create_WithBearerTokenAndInactiveUser_ReturnsUnauthenticated()
    {
        using TestDbContext db = CreateDbContext();
        Guid userId = Guid.NewGuid();
        db.Users.Add(new MUser
        {
            EntityId = userId,
            UserName = "disabled-user",
            IsActive = false,
            EmailAddress = "disabled@example.com",
            Name = "Disabled",
            Surname = "User",
            Password = "hash",
            Salt = "salt"
        });
        db.SaveChanges();

        string jwt = BuildUnsignedJwt(new Claim(ClaimConstants.UserIdentifier, userId.ToString()));
        IHttpContextAccessor accessor = Substitute.For<IHttpContextAccessor>();
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers.Authorization = $"Bearer {jwt}";
        accessor.HttpContext.Returns(httpContext);

        DefaultAuthContextFactory factory = new(accessor, new ResourceSetting(), new ConfigurationBuilder().Build(), db);

        IAuthenticateInfoContext result = factory.Create();

        result.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public void Create_WithBearerTokenAndMissingUserInDb_ReturnsUnauthenticated()
    {
        using TestDbContext db = CreateDbContext();
        string jwt = BuildUnsignedJwt(new Claim(ClaimConstants.UserIdentifier, Guid.NewGuid().ToString()));
        IHttpContextAccessor accessor = Substitute.For<IHttpContextAccessor>();
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers.Authorization = $"Bearer {jwt}";
        accessor.HttpContext.Returns(httpContext);

        DefaultAuthContextFactory factory = new(accessor, new ResourceSetting(), new ConfigurationBuilder().Build(), db);

        IAuthenticateInfoContext result = factory.Create();

        result.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public void Create_WithBearerTokenNonGuidUserIdentifier_ReturnsUnauthenticated()
    {
        using TestDbContext db = CreateDbContext();
        string jwt = BuildUnsignedJwt(new Claim(ClaimConstants.UserIdentifier, "not-a-guid"));
        IHttpContextAccessor accessor = Substitute.For<IHttpContextAccessor>();
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers.Authorization = $"Bearer {jwt}";
        accessor.HttpContext.Returns(httpContext);

        DefaultAuthContextFactory factory = new(accessor, new ResourceSetting(), new ConfigurationBuilder().Build(), db);

        IAuthenticateInfoContext result = factory.Create();

        result.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public void Create_WithMalformedBearerToken_HandlesDecodeFailureAndReturnsUnauthenticated()
    {
        using TestDbContext db = CreateDbContext();
        IHttpContextAccessor accessor = Substitute.For<IHttpContextAccessor>();
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers.Authorization = "Bearer totally.not.a.jwt";
        accessor.HttpContext.Returns(httpContext);

        DefaultAuthContextFactory factory = new(accessor, new ResourceSetting(), new ConfigurationBuilder().Build(), db);

        IAuthenticateInfoContext result = factory.Create();

        result.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public void Create_WhenDbLookupThrows_LogsErrorAndReturnsUnauthenticated()
    {
        TestDbContext db = CreateDbContext();
        db.Dispose(); // querying disposed DbContext throws ObjectDisposedException

        IMLog<DefaultAuthContextFactory> logger = Substitute.For<IMLog<DefaultAuthContextFactory>>();
        string jwt = BuildUnsignedJwt(new Claim(ClaimConstants.UserIdentifier, Guid.NewGuid().ToString()));
        IHttpContextAccessor accessor = Substitute.For<IHttpContextAccessor>();
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers.Authorization = $"Bearer {jwt}";
        accessor.HttpContext.Returns(httpContext);

        DefaultAuthContextFactory factory = new(accessor, new ResourceSetting(), new ConfigurationBuilder().Build(), db, null, logger);

        IAuthenticateInfoContext result = factory.Create();

        result.IsAuthenticated.Should().BeFalse();
        logger.Received(1).Error(Arg.Any<Exception>(), Arg.Any<string>(), Arg.Any<object?[]>());
    }

    [Fact]
    public void Create_WithAmqpContextAllHeadersPopulatedAndEmptyToken_MapsFields()
    {
        using TestDbContext db = CreateDbContext();
        IHttpContextAccessor accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns((HttpContext)null!);

        Muonroi.Core.Abstractions.Interfaces.IAmqpContext amqp = Substitute.For<Muonroi.Core.Abstractions.Interfaces.IAmqpContext>();
        amqp.GetHeaderByKey(CustomHeader.CorrelationId).Returns("amqp-corr");
        amqp.GetHeaderByKey(ClaimConstants.UserIdentifier).Returns("u-1");
        amqp.GetHeaderByKey(ClaimConstants.Username).Returns("bob");
        amqp.GetHeaderByKey(CustomHeader.TenantId).Returns("t-9");
        amqp.GetHeaderByKey(ClaimConstants.AccessToken).Returns(string.Empty);

        DefaultAuthContextFactory factory = new(accessor, new ResourceSetting(), new ConfigurationBuilder().Build(), db, amqp);

        IAuthenticateInfoContext result = factory.Create();

        result.IsAuthenticated.Should().BeFalse();
        result.CorrelationId.Should().Be("amqp-corr");
        result.CurrentUserGuid.Should().Be("u-1");
        result.CurrentUsername.Should().Be("bob");
        result.TenantId.Should().Be("t-9");
    }
}
