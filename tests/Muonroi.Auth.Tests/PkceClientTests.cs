namespace Muonroi.Auth.Tests;

using System.Net.Http;
using System.Text.Json;
using Muonroi.Core.Abstractions.Exceptions;

public class PkceClientTests
{
    private readonly OidcOptions _options;
    private readonly PkceClient _client;

    public PkceClientTests()
    {
        _options = new OidcOptions
        {
            Authority = "https://auth.com",
            ClientId = "test-client",
            RedirectUri = "https://localhost/callback",
            Scopes = ["openid", "profile"]
        };
        _client = new PkceClient(_options);
    }

    [Fact]
    public void CreateAuthorizationRequest_ShouldReturnValidRequest()
    {
        // Act
        var request = _client.CreateAuthorizationRequest();

        // Assert
        request.Url.Should().Contain("client_id=test-client");
        request.Url.Should().Contain("response_type=code");
        request.Url.Should().Contain("code_challenge=");
        request.CodeVerifier.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task RedeemCodeForTokenAsync_ShouldThrow_WhenRedirectUriMismatch()
    {
        // Act
        Func<Task> act = () => _client.RedeemCodeForTokenAsync("code", "verifier", "wrong-uri", new HttpClient());

        // Assert — MGuard.Against throws MArgumentException (redirect URI is a method argument).
        await act.Should().ThrowAsync<MArgumentException>()
            .WithMessage("Redirect URI must exactly match configured redirect URI.");
    }

    [Fact]
    public async Task RedeemCodeForTokenAsync_ShouldExchangeCodeAndDeserializeTokens()
    {
        string? capturedBody = null;
        Uri? capturedUri = null;
        using HttpClient httpClient = new(new StubHttpMessageHandler(async request =>
        {
            capturedUri = request.RequestUri;
            capturedBody = request.Content is not null ? await request.Content.ReadAsStringAsync() : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"at-1","refresh_token":"rt-1","id_token":"it-1"}""", Encoding.UTF8, "application/json")
            };
        }));

        TokenResponse result = await _client.RedeemCodeForTokenAsync("auth-code", "verifier-1", _options.RedirectUri, httpClient);

        capturedUri.Should().Be(new Uri("https://auth.com/token"));
        capturedBody.Should().Contain("grant_type=authorization_code");
        capturedBody.Should().Contain("code=auth-code");
        capturedBody.Should().Contain("code_verifier=verifier-1");
        result.AccessToken.Should().Be("at-1");
        result.RefreshToken.Should().Be("rt-1");
        result.IdToken.Should().Be("it-1");
    }

    [Fact]
    public async Task RedeemCodeForTokenAsync_ShouldReturnEmptyTokenResponse_WhenJsonIsNull()
    {
        using HttpClient httpClient = new(new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("null", Encoding.UTF8, "application/json")
        })));

        TokenResponse result = await _client.RedeemCodeForTokenAsync("auth-code", "verifier-1", _options.RedirectUri, httpClient);

        result.AccessToken.Should().BeNull();
        result.RefreshToken.Should().BeNull();
        result.IdToken.Should().BeNull();
    }

    [Fact]
    public async Task RefreshTokenAsync_ShouldExchangeRefreshTokenAndDeserializeTokens()
    {
        string? capturedBody = null;
        using HttpClient httpClient = new(new StubHttpMessageHandler(async request =>
        {
            capturedBody = request.Content is not null ? await request.Content.ReadAsStringAsync() : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"at-2","refresh_token":"rt-2","id_token":"it-2"}""", Encoding.UTF8, "application/json")
            };
        }));

        TokenResponse result = await _client.RefreshTokenAsync("refresh-1", httpClient);

        capturedBody.Should().Contain("grant_type=refresh_token");
        capturedBody.Should().Contain("refresh_token=refresh-1");
        result.AccessToken.Should().Be("at-2");
        result.RefreshToken.Should().Be("rt-2");
        result.IdToken.Should().Be("it-2");
    }

    [Fact]
    public async Task RefreshTokenAsync_ShouldReturnEmptyTokenResponse_WhenJsonIsNull()
    {
        using HttpClient httpClient = new(new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("null", Encoding.UTF8, "application/json")
        })));

        TokenResponse result = await _client.RefreshTokenAsync("refresh-1", httpClient);

        result.AccessToken.Should().BeNull();
        result.RefreshToken.Should().BeNull();
        result.IdToken.Should().BeNull();
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return handler(request);
        }
    }
}
