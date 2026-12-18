using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Muonroi.Governance.Tests;

public sealed class LicenseInfoEndpointExtensionsTests
{
    [Fact]
    public async Task MapMuonroiLicenseInfoEndpoint_Returns_LicenseState_And_Store_Values()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        LicenseState state = new()
        {
            IsValid = true,
            Tier = LicenseTier.Enterprise
        };
        ILicenseStore store = Substitute.For<ILicenseStore>();
        store.LoadActivationJwt().Returns("jwt-token-123");
        store.LoadPublicKeyPem().Returns("-----BEGIN PUBLIC KEY-----");

        builder.Services.AddSingleton(state);
        builder.Services.AddSingleton(store);

        await using WebApplication app = builder.Build();
        app.MapMuonroiLicenseInfoEndpoint();
        await app.StartAsync();

        string address = GetServerAddress(app);
        using HttpClient client = new();
        HttpResponseMessage response = await client.GetAsync($"{address}/api/v1/license/info");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("tier").GetString().Should().Be("Enterprise");
        doc.RootElement.GetProperty("isValid").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("activationProof").GetString().Should().Be("jwt-token-123");
        doc.RootElement.GetProperty("publicKeyPem").GetString().Should().Be("-----BEGIN PUBLIC KEY-----");

        await app.StopAsync();
    }

    [Fact]
    public async Task MapMuonroiLicenseInfoEndpoint_Returns_Defaults_When_Services_Not_Registered()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        await using WebApplication app = builder.Build();
        app.MapMuonroiLicenseInfoEndpoint("/custom/license/info");
        await app.StartAsync();

        string address = GetServerAddress(app);
        using HttpClient client = new();
        HttpResponseMessage response = await client.GetAsync($"{address}/custom/license/info");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("tier").GetString().Should().Be("Free");
        doc.RootElement.GetProperty("isValid").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("activationProof").ValueKind.Should().Be(JsonValueKind.Null);
        doc.RootElement.GetProperty("publicKeyPem").ValueKind.Should().Be(JsonValueKind.Null);

        await app.StopAsync();
    }

    private static string GetServerAddress(WebApplication app)
    {
        IServer server = app.Services.GetRequiredService<IServer>();
        IServerAddressesFeature feature = server.Features.Get<IServerAddressesFeature>()!;
        return feature.Addresses.First().TrimEnd('/');
    }
}
