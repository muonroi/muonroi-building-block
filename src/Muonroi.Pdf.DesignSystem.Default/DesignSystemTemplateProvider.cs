namespace Muonroi.Pdf.DesignSystem;

/// <summary>
/// Provides default HTML/CSS templates embedded in the Muonroi.Pdf.DesignSystem.Default assembly.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "Standalone OSS package — uses idiomatic .NET KeyNotFoundException / InvalidOperationException with zero Muonroi.Core dependency.")]
public static class DesignSystemTemplateProvider
{
    private static readonly Dictionary<string, string> _cache = LoadAll();

    private static Dictionary<string, string> LoadAll()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Assembly assembly = Assembly.GetExecutingAssembly();

        string[] names = { "invoice", "receipt", "report" };
        foreach (string name in names)
        {
            string resourceName = $"Muonroi.Pdf.DesignSystem.Default.Templates.{name}.html";
            using Stream stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException(
                    $"Embedded resource not found: {resourceName}. " +
                    $"Available resources: {string.Join(", ", assembly.GetManifestResourceNames())}");
            using var reader = new StreamReader(stream);
            result[name] = reader.ReadToEnd();
        }

        return result;
    }

    /// <summary>
    /// Returns the raw HTML string for the named template.
    /// </summary>
    /// <param name="name">Template name — one of: "invoice", "receipt", "report" (case-insensitive).</param>
    /// <returns>HTML template string with <c>{{TokenName}}</c> placeholders.</returns>
    /// <exception cref="KeyNotFoundException">Thrown when <paramref name="name"/> is not a known template.</exception>
    public static string GetTemplate(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        string key = name.ToLowerInvariant();

        if (!_cache.TryGetValue(key, out string? html))
        {
            throw new KeyNotFoundException(
                $"Design system template '{name}' not found (valid: invoice, receipt, report).");
        }
        return html;
    }
}
