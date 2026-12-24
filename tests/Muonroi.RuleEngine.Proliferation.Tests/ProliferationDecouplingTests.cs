using System.Reflection;
using Muonroi.RuleEngine.Proliferation.Persistence;

namespace Muonroi.RuleEngine.Proliferation.Tests;

/// <summary>
/// Architecture boundary tests ensuring <c>Muonroi.RuleEngine.Proliferation</c> and
/// <c>Muonroi.RuleEngine.Proliferation.Persistence</c> remain decoupled from unused
/// third-party packages and concrete connector implementations.
/// </summary>
public sealed class ProliferationDecouplingTests
{
    private static readonly Assembly ProliferationAssembly =
        typeof(ProliferationServiceCollectionExtensions).Assembly;

    private static readonly Assembly ProliferationPersistenceAssembly =
        typeof(ProliferationPersistenceExtensions).Assembly;

    private static readonly string[] ForbiddenAssemblies =
    [
        "BouncyCastle",
        "Muonroi.Integration.Connectors",
        "MailKit",
        "MimeKit",
        "StackExchange.Redis",
        "ExcelDataReader",
        "Scrutor"
    ];

    [Fact]
    public void ProliferationAssembly_HasZeroForbiddenThirdPartyOrConnectorReferences()
    {
        string[] referenced = ProliferationAssembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        string[] violations = referenced
            .Where(IsForbiddenReference)
            .ToArray();

        violations.Should().BeEmpty(
            $"Muonroi.RuleEngine.Proliferation must not reference decoupled third-party or connector assemblies — found: [{string.Join(", ", violations)}]");
    }

    [Fact]
    public void ProliferationAssembly_HasZeroTemplatingReferences()
    {
        string[] violations = ProliferationAssembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .Where(n => n.StartsWith("Muonroi.Templating", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        violations.Should().BeEmpty(
            $"Muonroi.RuleEngine.Proliferation must not reference Muonroi.Templating.* — found: [{string.Join(", ", violations)}]");
    }

    [Fact]
    public void ProliferationPersistenceAssembly_HasZeroForbiddenThirdPartyOrConnectorReferences()
    {
        string[] violations = ProliferationPersistenceAssembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .Where(IsForbiddenReference)
            .ToArray();

        violations.Should().BeEmpty(
            $"Muonroi.RuleEngine.Proliferation.Persistence must not reference decoupled third-party or connector assemblies — found: [{string.Join(", ", violations)}]");
    }

    private static bool IsForbiddenReference(string assemblyName) =>
        ForbiddenAssemblies.Any(forbidden =>
            assemblyName.Equals(forbidden, StringComparison.OrdinalIgnoreCase) ||
            assemblyName.StartsWith(forbidden + ".", StringComparison.OrdinalIgnoreCase) ||
            assemblyName.Contains(forbidden, StringComparison.OrdinalIgnoreCase));
}
