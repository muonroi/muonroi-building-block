using Muonroi.SecurityTesting.Enterprise.Extensions;

namespace Muonroi.SecurityTesting.Enterprise;

/// <summary>
/// Reflection-friendly entry point invoked automatically by OSS <c>MuonroiSecurityWebAppFactory</c>
/// when <c>Muonroi.SecurityTesting.Enterprise</c> is loaded in the test process.
/// </summary>
public static class EnterpriseSecurityAutoWire
{
    /// <summary>
    /// Idempotently registers all Enterprise security testing services, persona minters, IAST interceptors,
    /// side-effect spies, and compliance exporters into <paramref name="services"/>.
    /// </summary>
    /// <param name="services">The host <see cref="IServiceCollection"/> under configuration.</param>
    public static void TryConfigureServices(IServiceCollection services)
    {
        SecurityGuard.NotNull(services);
        _ = services.AddMuonroiSecurityTestingEnterprise();
    }
}
