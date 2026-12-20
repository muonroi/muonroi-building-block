using Asp.Versioning;

namespace Muonroi.AspNetCore.Tests.Extensions;

public sealed class Batch1ExtensionsCoverageTests
{
    // ─────────────────────────────────────────────────────────────────────────
    // MControllerBaseConvention
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void MControllerBaseConvention_AppliesFiltersToMControllerBaseActionsOnly()
    {
        MControllerBaseConvention convention = new();
        ApplicationModel app = new();

        ControllerModel mController = new(typeof(SampleMController).GetTypeInfo(), Array.Empty<object>());
        ActionModel taskMResponseAction = new(
            typeof(SampleMController).GetMethod(nameof(SampleMController.GetItemAsync))!,
            Array.Empty<object>());
        ActionModel taskStringAction = new(
            typeof(SampleMController).GetMethod(nameof(SampleMController.GetRawAsync))!,
            Array.Empty<object>());
        ActionModel taskListAction = new(
            typeof(SampleMController).GetMethod(nameof(SampleMController.GetListAsync))!,
            Array.Empty<object>());
        ActionModel nonGenericAction = new(
            typeof(SampleMController).GetMethod(nameof(SampleMController.Ping))!,
            Array.Empty<object>());
        ActionModel genericNonTaskAction = new(
            typeof(SampleMController).GetMethod(nameof(SampleMController.GetSyncResponse))!,
            Array.Empty<object>());

        mController.Actions.Add(taskMResponseAction);
        mController.Actions.Add(taskStringAction);
        mController.Actions.Add(taskListAction);
        mController.Actions.Add(nonGenericAction);
        mController.Actions.Add(genericNonTaskAction);

        ControllerModel regularController = new(typeof(RegularController).GetTypeInfo(), Array.Empty<object>());
        ActionModel regularAction = new(
            typeof(RegularController).GetMethod(nameof(RegularController.Hello))!,
            Array.Empty<object>());
        regularController.Actions.Add(regularAction);

        app.Controllers.Add(mController);
        app.Controllers.Add(regularController);

        convention.Apply(app);

        taskMResponseAction.Filters.OfType<ProducesResponseTypeAttribute>()
            .Should().Contain(f => f.StatusCode == (int)HttpStatusCode.OK && f.Type == typeof(MResponse<string>))
            .And.Contain(f => f.StatusCode == (int)HttpStatusCode.BadRequest && f.Type == typeof(MVoidMethodResult));

        taskStringAction.Filters.OfType<ProducesResponseTypeAttribute>()
            .Should().OnlyContain(f => f.StatusCode == (int)HttpStatusCode.BadRequest);

        taskListAction.Filters.OfType<ProducesResponseTypeAttribute>()
            .Should().OnlyContain(f => f.StatusCode == (int)HttpStatusCode.BadRequest);

        nonGenericAction.Filters.OfType<ProducesResponseTypeAttribute>()
            .Should().OnlyContain(f => f.StatusCode == (int)HttpStatusCode.BadRequest);

        genericNonTaskAction.Filters.OfType<ProducesResponseTypeAttribute>()
            .Should().OnlyContain(f => f.StatusCode == (int)HttpStatusCode.BadRequest);

        regularAction.Filters.Should().BeEmpty();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // MCookieAuthExtension
    // ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Strict", "samesite=strict")]
    [InlineData("NotAValidMode", "samesite=lax")]
    public void AppendAuthCookie_CookieAuthEnabled_AppendsEncryptedCookieWithExpectedSameSite(
        string configuredSameSite, string expectedHeaderFragment)
    {
        DefaultHttpContext ctx = new();
        MTokenInfo info = new()
        {
            EnableCookieAuth = true,
            CookieName = "m_auth",
            CookieSameSite = configuredSameSite,
            SymmetricSecretKey = "secret-key-1234567890123456789012"
        };

        ctx.Response.AppendAuthCookie("raw-jwt-token", info);

        string setCookie = ctx.Response.Headers.SetCookie.ToString();
        setCookie.Should().Contain("m_auth=");
        setCookie.Should().Contain("httponly");
        setCookie.Should().Contain("secure");
        setCookie.Should().Contain(expectedHeaderFragment);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // UiEnginePolicyExtensions
    // ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddUiEngineChangePolicies_ResolvesAuthorizationOptionsPolicies(bool useClaimRequirement)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddUiEngineChangePolicies(opts =>
        {
            opts.UseClaimRequirement = useClaimRequirement;
            opts.ClaimType = "perm";
            opts.ProposeClaimValue = "propose-val";
            opts.ApplyClaimValue = "apply-val";
        });

        using ServiceProvider sp = services.BuildServiceProvider();
        AuthorizationOptions authOptions = sp.GetRequiredService<IOptions<AuthorizationOptions>>().Value;

        AuthorizationPolicy? propose = authOptions.GetPolicy(UiEnginePolicyNames.Propose);
        AuthorizationPolicy? apply = authOptions.GetPolicy(UiEnginePolicyNames.Apply);

        propose.Should().NotBeNull();
        apply.Should().NotBeNull();
        if (useClaimRequirement)
        {
            propose!.Requirements.Should().HaveCount(2);
            apply!.Requirements.Should().HaveCount(2);
        }
        else
        {
            propose!.Requirements.Should().HaveCount(1);
            apply!.Requirements.Should().HaveCount(1);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // ServiceCollectionExtensions
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void AddBaseApi_ConfiguresApiVersioningOptions()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddBaseApi();

        using ServiceProvider sp = services.BuildServiceProvider();
        ApiVersioningOptions options = sp.GetRequiredService<IOptions<ApiVersioningOptions>>().Value;

        options.ReportApiVersions.Should().BeTrue();
        options.AssumeDefaultVersionWhenUnspecified.Should().BeTrue();
        options.DefaultApiVersion.Should().Be(new ApiVersion(1, 0));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // MHttpContextExtension
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void GetRequestedIpAddress_IPv6Loopback_NormalizesToIPv4Loopback()
    {
        DefaultHttpContext ctx = new();
        ctx.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;

        ctx.GetRequestedIpAddress().Should().Be(IPAddress.Loopback.ToString());
    }

    [Fact]
    public void GetRequestedIpAddress_IPv4WithPort_StripsPort()
    {
        DefaultHttpContext ctx = new();
        ctx.Request.Headers["X-FORWARDED-FOR"] = "10.20.30.40:51234";

        ctx.GetRequestedIpAddress().Should().Be("10.20.30.40");
    }

    [Fact]
    public void GetRequestedIpAddress_ForwardedHeaderEmptyEntry_FallsBackToRemoteIp()
    {
        DefaultHttpContext ctx = new();
        ctx.Request.Headers["X-FORWARDED-FOR"] = string.Empty;
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.5");

        ctx.GetRequestedIpAddress().Should().Be("192.168.1.5");
    }

    private sealed class SampleMController(IMediator mediator, IMLog<MControllerBase> logger) : MControllerBase(mediator, logger)
    {
        public Task<MResponse<string>> GetItemAsync() => Task.FromResult(new MResponse<string>());
        public Task<string> GetRawAsync() => Task.FromResult("ok");
        public Task<List<int>> GetListAsync() => Task.FromResult(new List<int>());
        public string Ping() => "pong";
        public MResponse<string> GetSyncResponse() => new();
    }

    private sealed class RegularController : ControllerBase
    {
        public string Hello() => "hi";
    }
}
