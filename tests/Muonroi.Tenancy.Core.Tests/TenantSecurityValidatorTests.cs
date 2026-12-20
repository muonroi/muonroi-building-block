namespace Muonroi.Tenancy.Core.Tests;

public class TenantSecurityValidatorTests
{
    [Fact]
    public void TryValidate_Returns_False_When_Context_Is_Missing()
    {
        bool isValid = TenantSecurityValidator.TryValidate(null, "tenant-a", "tenant-a", true, out string errorCode);

        isValid.Should().BeFalse();
        errorCode.Should().Be(TenantSecurityValidator.MissingTenantContext);
    }

    [Fact]
    public void TryValidate_Returns_False_When_Claim_Is_Required_But_Missing()
    {
        bool isValid = TenantSecurityValidator.TryValidate("tenant-a", null, null, true, out string errorCode);

        isValid.Should().BeFalse();
        errorCode.Should().Be(TenantSecurityValidator.MissingTenantClaim);
    }

    [Fact]
    public void TryValidate_Returns_True_For_Matching_Context_Claim_And_Header()
    {
        bool isValid = TenantSecurityValidator.TryValidate(" tenant-a ", "tenant-a", "tenant-a", true, out string errorCode);

        isValid.Should().BeTrue();
        errorCode.Should().BeEmpty();
    }

    [Fact]
    public void SecurityNamespace_Validator_Returns_HeaderClaimMismatch()
    {
        bool isValid = Security.TenantSecurityValidator.TryValidate("tenant-a", "tenant-a", "tenant-b", true, out string? errorCode);

        isValid.Should().BeFalse();
        errorCode.Should().Be(Security.TenantSecurityValidator.HeaderClaimMismatch);
    }

    [Theory]
    [InlineData("   ", "tenant-a", "tenant-a", true, false, TenantSecurityValidator.MissingTenantContext)]
    [InlineData("tenant-a", "   ", null, true, false, TenantSecurityValidator.MissingTenantClaim)]
    [InlineData("tenant-a", null, null, false, true, "")]
    [InlineData("tenant-a", null, "tenant-b", false, true, "")]
    [InlineData("tenant-a", "tenant-b", "tenant-b", true, false, TenantSecurityValidator.TenantMismatch)]
    [InlineData("tenant-a", "tenant-a", "tenant-b", true, false, TenantSecurityValidator.HeaderClaimMismatch)]
    [InlineData("tenant-a", "tenant-a", null, true, true, "")]
    [InlineData("tenant-a", "tenant-a", "   ", true, true, "")]
    public void TryValidate_Covers_All_Branches(
        string? contextTenantId,
        string? claimTenantId,
        string? headerTenantId,
        bool requireTenantClaim,
        bool expectedValid,
        string expectedError)
    {
        bool isValid = TenantSecurityValidator.TryValidate(
            contextTenantId,
            claimTenantId,
            headerTenantId,
            requireTenantClaim,
            out string errorCode);

        isValid.Should().Be(expectedValid);
        errorCode.Should().Be(expectedError);
    }

    [Theory]
    [InlineData(null, "tenant-a", "tenant-a", true, false, Security.TenantSecurityValidator.MissingTenantContext)]
    [InlineData("   ", "tenant-a", "tenant-a", true, false, Security.TenantSecurityValidator.MissingTenantContext)]
    [InlineData("tenant-a", null, null, true, false, Security.TenantSecurityValidator.MissingTenantClaim)]
    [InlineData("tenant-a", "   ", null, true, false, Security.TenantSecurityValidator.MissingTenantClaim)]
    [InlineData("tenant-a", null, null, false, true, null)]
    [InlineData("tenant-a", null, "tenant-b", false, true, null)]
    [InlineData("tenant-a", "tenant-b", "tenant-b", true, false, Security.TenantSecurityValidator.TenantMismatch)]
    [InlineData("tenant-a", "tenant-a", "tenant-b", true, false, Security.TenantSecurityValidator.HeaderClaimMismatch)]
    [InlineData("tenant-a", "tenant-a", null, true, true, null)]
    [InlineData("tenant-a", "tenant-a", "   ", true, true, null)]
    [InlineData(" tenant-a ", " tenant-a ", " tenant-a ", true, true, null)]
    public void SecurityNamespace_TryValidate_Covers_All_Branches(
        string? contextTenantId,
        string? claimTenantId,
        string? headerTenantId,
        bool requireTenantClaim,
        bool expectedValid,
        string? expectedError)
    {
        bool isValid = Security.TenantSecurityValidator.TryValidate(
            contextTenantId,
            claimTenantId,
            headerTenantId,
            requireTenantClaim,
            out string? errorCode);

        isValid.Should().Be(expectedValid);
        errorCode.Should().Be(expectedError);
    }
}
