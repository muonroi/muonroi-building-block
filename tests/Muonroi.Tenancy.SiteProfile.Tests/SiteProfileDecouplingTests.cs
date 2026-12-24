namespace Muonroi.Tenancy.SiteProfile.Tests;

/// <summary>
/// Architecture boundary tests ensuring <c>Muonroi.Tenancy.SiteProfile</c> remains decoupled
/// from ASP.NET Core, <c>Muonroi.Tenancy.Core</c>, and third-party packages.
/// </summary>
public sealed class SiteProfileDecouplingTests
{
    private static readonly Assembly SiteProfileAssembly = typeof(ISiteProfile).Assembly;

    private static readonly string[] AllowedPrefixes =
    [
        "System.",
        "Microsoft.Extensions."
    ];

    private static readonly string[] AllowedExactNames =
    [
        "System",
        "netstandard",
        "mscorlib",
        "Muonroi.Core.Abstractions",
        "Muonroi.Logging.Abstractions"
    ];

    [Fact]
    public void SiteProfileAssembly_HasZeroAspNetCoreReferences()
    {
        string[] violations = SiteProfileAssembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .Where(name => name.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        violations.Should().BeEmpty(
            $"Muonroi.Tenancy.SiteProfile must not reference Microsoft.AspNetCore.* — found: [{string.Join(", ", violations)}]");
    }

    [Fact]
    public void SiteProfileAssembly_HasZeroTenancyCoreReferences()
    {
        string[] violations = SiteProfileAssembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .Where(name =>
                name.Equals("Muonroi.Tenancy.Core", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Muonroi.Tenancy.Core.", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        violations.Should().BeEmpty(
            $"Muonroi.Tenancy.SiteProfile must not reference Muonroi.Tenancy.Core — found: [{string.Join(", ", violations)}]");
    }

    [Fact]
    public void SiteProfileAssembly_HasZeroThirdPartyPackageReferences()
    {
        string[] violations = SiteProfileAssembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .Where(name => !IsAllowedReference(name))
            .ToArray();

        violations.Should().BeEmpty(
            $"Muonroi.Tenancy.SiteProfile must only reference BCL, Microsoft.Extensions.*, Muonroi.Core.Abstractions, and Muonroi.Logging.Abstractions — found unexpected: [{string.Join(", ", violations)}]");
    }

    private static bool IsAllowedReference(string assemblyName) =>
        AllowedExactNames.Any(exact => assemblyName.Equals(exact, StringComparison.OrdinalIgnoreCase)) ||
        AllowedPrefixes.Any(prefix => assemblyName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}
