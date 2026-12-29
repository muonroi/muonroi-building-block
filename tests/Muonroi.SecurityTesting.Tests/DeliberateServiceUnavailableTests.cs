using FluentAssertions;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

public sealed class DeliberateServiceUnavailableTests
{
    [Fact]
    public void Typed503_IsDeliberate()
    {
        RuntimeFailureClassifier.IsDeliberateServiceUnavailable(
            503,
            "{\"errorCode\":\"pdf.enterprise_designer_unavailable\",\"error\":\"license\"}",
            out string? code).Should().BeTrue();
        code.Should().Be("pdf.enterprise_designer_unavailable");
    }

    [Theory]
    [InlineData(503, "{\"error\":\"boom\"}")]
    [InlineData(503, "Service Unavailable")]
    [InlineData(503, "{\"errorCode\":\"x\"}")]
    [InlineData(500, "{\"errorCode\":\"pdf.enterprise_designer_unavailable\"}")]
    [InlineData(502, "{\"errorCode\":\"pdf.enterprise_designer_unavailable\"}")]
    public void BareOrNon503_IsNotDeliberate(int status, string body)
    {
        RuntimeFailureClassifier.IsDeliberateServiceUnavailable(
            status, body, out _).Should().BeFalse();
    }
}
