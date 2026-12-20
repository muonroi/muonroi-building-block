using NSubstitute;

namespace Muonroi.Pdf.Governance.Tests.Policies;

public sealed class SignedPdfCssPolicyDecoratorTests
{
    private static IPdfDocumentContext CreateContext()
    {
        IPdfDocumentContext ctx = Substitute.For<IPdfDocumentContext>();
        ctx.ElementCount.Returns(5);
        ctx.MaxDepth.Returns(3);
        ctx.SourceHtmlBytes.Returns(128);
        ctx.TotalStylesheetBytes.Returns(0);
        return ctx;
    }

    [Fact]
    public void Properties_DelegateToInnerPolicy()
    {
        var inner = new DefaultStrictPolicy();
        var configs = new PdfConfigs { RequirePolicySignature = false };
        var decorator = new SignedPdfCssPolicyDecorator(inner, configs, () => true);

        decorator.Id.Should().Be(inner.Id);
        decorator.Limits.Should().Be(inner.Limits);
    }

    [Fact]
    public async Task ValidateAsync_SignatureNotRequired_SkipsVerifierAndDelegates()
    {
        bool verifierCalled = false;
        var inner = new DefaultStrictPolicy();
        var configs = new PdfConfigs { RequirePolicySignature = false };
        var decorator = new SignedPdfCssPolicyDecorator(inner, configs, () =>
        {
            verifierCalled = true;
            return false;
        });

        PolicyValidationResult result = await decorator.ValidateAsync(CreateContext()).ConfigureAwait(false);

        verifierCalled.Should().BeFalse();
        result.Accepted.Should().BeTrue();
    }

    [Fact]
    public async Task ValidateAsync_SignatureRequiredAndValid_DelegatesToInnerPolicy()
    {
        bool verifierCalled = false;
        var inner = new DefaultStrictPolicy();
        var configs = new PdfConfigs { RequirePolicySignature = true };
        var decorator = new SignedPdfCssPolicyDecorator(inner, configs, () =>
        {
            verifierCalled = true;
            return true;
        });

        PolicyValidationResult result = await decorator.ValidateAsync(CreateContext()).ConfigureAwait(false);

        verifierCalled.Should().BeTrue();
        result.Accepted.Should().BeTrue();
    }

    [Fact]
    public async Task ValidateAsync_SignatureRequiredAndInvalid_ThrowsPdfPolicyExceptionWithoutCallingInner()
    {
        IPdfCssPolicy inner = Substitute.For<IPdfCssPolicy>();
        var configs = new PdfConfigs { RequirePolicySignature = true };
        var decorator = new SignedPdfCssPolicyDecorator(inner, configs, () => false);

        Func<Task> act = async () => await decorator.ValidateAsync(CreateContext()).ConfigureAwait(false);

        PdfPolicyException ex = (await act.Should().ThrowAsync<PdfPolicyException>().ConfigureAwait(false)).Which;
        ex.Violations.Should().ContainSingle(v =>
            v.RuleId == "gov.policy.signature-invalid" &&
            v.Severity == PolicySeverity.Error &&
            v.PropertyName == "RequirePolicySignature" &&
            v.RejectedValue == "unsigned");
        await inner.DidNotReceive().ValidateAsync(Arg.Any<IPdfDocumentContext>(), Arg.Any<CancellationToken>()).ConfigureAwait(false);
    }
}
