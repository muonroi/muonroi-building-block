namespace Muonroi.RuleEngine.Proliferation.Tests.Brain;

public sealed class EndpointValidatorTests
{
    [Theory]
    [InlineData("https://api.openai.com/", "/v1/chat/completions", "https://api.openai.com/v1/chat/completions")]
    [InlineData("https://api.anthropic.com", "/v1/messages", "https://api.anthropic.com/v1/messages")]
    [InlineData("https://8.8.8.8", "/api", "https://8.8.8.8/api")]
    [InlineData("https://172.15.0.1", "/api", "https://172.15.0.1/api")]
    [InlineData("https://172.32.0.1", "/api", "https://172.32.0.1/api")]
    [InlineData("https://[2001:4860:4860::8888]", "/api", "https://[2001:4860:4860::8888]/api")]
    public void ValidateExternal_AllowedHttpsPublicHosts_ReturnsUri(string baseUrl, string path, string expected)
    {
        string result = EndpointValidator.ValidateExternal(baseUrl, path);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("not-a-uri", "/v1")]
    [InlineData("http://api.openai.com", "/v1")]
    [InlineData("https://localhost", "/v1")]
    [InlineData("https://LOCALHOST:8443", "/v1")]
    [InlineData("https://127.0.0.1", "/v1")]
    [InlineData("https://10.0.0.5", "/v1")]
    [InlineData("https://172.16.0.1", "/v1")]
    [InlineData("https://172.31.255.254", "/v1")]
    [InlineData("https://192.168.1.10", "/v1")]
    [InlineData("https://169.254.1.10", "/v1")]
    [InlineData("https://169.254.169.254", "/latest/meta-data")]
    [InlineData("https://metadata.google.internal", "/computeMetadata")]
    [InlineData("https://metadata.azure.internal", "/metadata")]
    [InlineData("https://[::1]", "/v1")]
    [InlineData("https://[fe80::1]", "/v1")]
    public void ValidateExternal_BlockedOrInvalidEndpoints_Throws(string baseUrl, string path)
    {
        Action act = () => EndpointValidator.ValidateExternal(baseUrl, path);
        act.Should().Throw<MException>();
    }

    [Theory]
    [InlineData("http://localhost:11434/", "/api/generate", "http://localhost:11434/api/generate")]
    [InlineData("http://127.0.0.1:11434", "/api/embed", "http://127.0.0.1:11434/api/embed")]
    [InlineData("http://192.168.1.50:11434", "/api/tags", "http://192.168.1.50:11434/api/tags")]
    public void ValidateLocal_AllowedLocalEndpoints_ReturnsUri(string baseUrl, string path, string expected)
    {
        string result = EndpointValidator.ValidateLocal(baseUrl, path);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData(":::bad-uri", "/api")]
    [InlineData("http://169.254.169.254", "/latest")]
    [InlineData("http://metadata.google.internal", "/v1")]
    [InlineData("http://metadata.azure.internal", "/v1")]
    public void ValidateLocal_InvalidOrMetadataEndpoints_Throws(string baseUrl, string path)
    {
        Action act = () => EndpointValidator.ValidateLocal(baseUrl, path);
        act.Should().Throw<MException>();
    }
}
