using FluentAssertions;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;

namespace Muonroi.Governance.Tests;

public sealed class ContainerFingerprintWarningTests
{
    [Theory]
    [InlineData("true")]
    [InlineData("TRUE")]
    public void Container_With_MachineAndProject_Scope_Is_Warned(string runningInContainer)
    {
        LicenseConfigs configs = new() { FingerprintScope = LicenseFingerprintScope.MachineAndProject };

        string? warning = LicenseConfigurationValidationHostedService.GetContainerFingerprintWarning(configs, runningInContainer);

        warning.Should().NotBeNull();
        warning.Should().Contain("LicenseConfigs:FingerprintScope=ProjectOnly");
    }

    [Theory]
    [InlineData(LicenseFingerprintScope.ProjectOnly, "true")]
    [InlineData(LicenseFingerprintScope.MachineAndProject, null)]
    [InlineData(LicenseFingerprintScope.MachineAndProject, "false")]
    public void No_Warning_Outside_A_Container_Or_With_ProjectOnly(LicenseFingerprintScope scope, string? runningInContainer)
    {
        LicenseConfigs configs = new() { FingerprintScope = scope };

        LicenseConfigurationValidationHostedService.GetContainerFingerprintWarning(configs, runningInContainer)
            .Should().BeNull();
    }
}
