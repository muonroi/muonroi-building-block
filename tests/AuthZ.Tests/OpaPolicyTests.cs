namespace Muonroi.AuthZ.Tests;

public class OpaPolicyTests
{
    private static HttpClient CreateMockClient(bool allowed)
    {
        var response = new { result = allowed };
        MockHttpMessageHandler handler = new(JsonSerializer.Serialize(response));
        HttpClient client = new(handler)
        {
            BaseAddress = new Uri("http://localhost:8181")
        };
        return client;
    }

    [Fact]
    public async Task Allows_valid_request()
    {
        HttpClient client = CreateMockClient(true);
        OpaAuthorizationService svc = new(client);
        var input = new
        {
            tenant_id = "tenant1",
            resource = new { tenant_id = "tenant1" },
            scopes = new[] { "read" },
            attributes = new { role = "admin" }
        };
        Assert.True(await svc.AuthorizeAsync(input));
    }

    [Fact]
    public async Task Denies_mismatched_tenant()
    {
        HttpClient client = CreateMockClient(false);
        OpaAuthorizationService svc = new(client);
        var input = new
        {
            tenant_id = "tenant1",
            resource = new { tenant_id = "tenant2" },
            scopes = new[] { "read" },
            attributes = new { role = "admin" }
        };
        Assert.False(await svc.AuthorizeAsync(input));
    }

    [Fact]
    public async Task Denies_on_http_error()
    {
        MockHttpMessageHandler handler = new("", HttpStatusCode.InternalServerError);
        HttpClient client = new(handler) { BaseAddress = new Uri("http://localhost") };
        OpaAuthorizationService svc = new(client);
        Assert.False(await svc.AuthorizeAsync(new { }));
    }

    [Fact]
    public async Task Denies_when_http_client_throws_exception()
    {
        ThrowingHttpMessageHandler handler = new();
        HttpClient client = new(handler) { BaseAddress = new Uri("http://localhost:8181") };
        OpaAuthorizationService svc = new(client);

        Assert.False(await svc.AuthorizeAsync(new { user = "alice" }));
    }

    [Fact]
    public async Task Denies_when_opa_returns_null_json_payload()
    {
        MockHttpMessageHandler handler = new("null");
        HttpClient client = new(handler) { BaseAddress = new Uri("http://localhost:8181") };
        OpaAuthorizationService svc = new(client, "/v1/data/custom/allow");

        Assert.False(await svc.AuthorizeAsync(new { user = "alice" }));
        Assert.Equal("/v1/data/custom/allow", handler.LastRequestUri?.AbsolutePath);
    }

    private class MockHttpMessageHandler(string response, HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
    {
        public Uri? LastRequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri;
            HttpResponseMessage result = new()
            {
                StatusCode = statusCode,
                Content = new StringContent(response)
            };
            return Task.FromResult(result);
        }
    }

    private sealed class ThrowingHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw new HttpRequestException("OPA unavailable");
        }
    }
}