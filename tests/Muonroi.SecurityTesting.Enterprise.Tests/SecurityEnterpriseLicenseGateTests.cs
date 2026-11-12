using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.SecurityTesting.Enterprise;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.SecurityTesting.Enterprise.License;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class SecurityEnterpriseLicenseGateTests
{
    [Fact]
    public void EnsureLicensed_WhenGuardIsNull_ThrowsSecurityTestingLicenseException()
    {
        SecurityEnterpriseLicenseGate gate = new(licenseGuard: null);

        Assert.False(gate.IsLicensed());
        SecurityTestingLicenseException ex = Assert.Throws<SecurityTestingLicenseException>(() => gate.EnsureLicensed());
        Assert.Equal(StatusCodes.Status403Forbidden, ex.HttpStatusCode);
        Assert.Equal(LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit, ex.RequiredCapability);
    }

    [Fact]
    public void EnsureLicensed_WhenFreeTierWithoutCapability_ThrowsSecurityTestingLicenseException()
    {
        FakeLicenseGuard freeGuard = new(LicenseTier.Free, features: []);
        SecurityEnterpriseLicenseGate gate = new(freeGuard);

        Assert.False(gate.IsLicensed());
        SecurityTestingLicenseException ex = Assert.Throws<SecurityTestingLicenseException>(() => gate.EnsureLicensed());
        Assert.Contains("Free", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("SECURITY_RUNTIME_AUDIT_UNLICENSED", ex.ErrorCode);
    }

    [Fact]
    public void EnsureLicensed_WhenEnterpriseTierAndValid_Succeeds()
    {
        FakeLicenseGuard enterpriseGuard = new(
            LicenseTier.Enterprise,
            features: [],
            state: new LicenseState { Tier = LicenseTier.Enterprise, IsValid = true });

        SecurityEnterpriseLicenseGate gate = new(enterpriseGuard);

        Assert.True(gate.IsLicensed());
        Exception? exception = Record.Exception(() => gate.EnsureLicensed());
        Assert.Null(exception);
    }

    [Fact]
    public void EnsureLicensed_WhenEnterpriseTierExpiredOrInvalid_ThrowsSecurityTestingLicenseException()
    {
        FakeLicenseGuard invalidEnterpriseGuard = new(
            LicenseTier.Enterprise,
            features: [],
            state: new LicenseState { Tier = LicenseTier.Enterprise, IsValid = false, IsExpired = true });

        SecurityEnterpriseLicenseGate gate = new(invalidEnterpriseGuard);

        Assert.False(gate.IsLicensed());
        Assert.Throws<SecurityTestingLicenseException>(() => gate.EnsureLicensed());
    }

    [Theory]
    [InlineData(LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit)]
    [InlineData("security-runtime-audit")]
    public void EnsureLicensed_WhenLicensedTierHasRuntimeAuditCapability_Succeeds(string capability)
    {
        FakeLicenseGuard licensedGuard = new(LicenseTier.Licensed, features: [capability]);
        SecurityEnterpriseLicenseGate gate = new(licensedGuard);

        Assert.True(gate.IsLicensed());
        Exception? exception = Record.Exception(() => gate.EnsureLicensed());
        Assert.Null(exception);
    }

    [Fact]
    public async Task EnterprisePlugin_WhenHostHasFreeLicense_ThrowsSecurityTestingLicenseException()
    {
        ServiceCollection services = new();
        services.AddSingleton<ILicenseGuard>(new FakeLicenseGuard(LicenseTier.Free, features: []));
        services.AddMuonroiSecurityTestingEnterprise(o => o.ExportComplianceEvidencePack = false);

        await using ServiceProvider sp = services.BuildServiceProvider();
        ISecuritySuiteEnterprisePlugin plugin = sp.GetRequiredService<ISecuritySuiteEnterprisePlugin>();

        StubHostContext hostContext = new(sp);
        MApiSecurityGraph graph = new() { ApplicationName = "UnlicensedApp" };

        await Assert.ThrowsAsync<SecurityTestingLicenseException>(
            () => plugin.ExecuteEnterpriseAuditAsync(hostContext, graph));
    }

    internal sealed class FakeLicenseGuard(
        LicenseTier tier,
        IReadOnlyCollection<string> features,
        LicenseState? state = null) : ILicenseGuard
    {
        private readonly HashSet<string> _features = new(features, StringComparer.OrdinalIgnoreCase);

        public LicenseTier Tier { get; } = tier;

        public bool IsFreeMode => Tier == LicenseTier.Free;

        public LicenseState Current { get; } = state ?? new LicenseState
        {
            Tier = tier,
            IsValid = true
        };

        public void EnsureValid(string actionType, string? actionName = null, string? payloadHash = null, string? correlationId = null)
        {
        }

        public bool HasFeature(string featureName) => _features.Contains(featureName);

        public void EnsureFeature(string featureName)
        {
        }

        public void RecordAction(LicenseActionContext context)
        {
        }

        public string GetChainToken() => string.Empty;

        public string DecryptSecurely(string purpose, string encryptedData, Func<string, string, string> decryptor) =>
            encryptedData;
    }

    private sealed class StubHostContext(IServiceProvider services) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();

        public HttpClient CreateClient() => new();
    }
}
