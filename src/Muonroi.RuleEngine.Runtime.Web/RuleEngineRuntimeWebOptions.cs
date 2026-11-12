namespace Muonroi.RuleEngine.Runtime.Web;

/// <summary>
/// Security and hosting options for rule engine runtime web endpoints.
/// </summary>
public sealed class RuleEngineRuntimeWebOptions
{
    /// <summary>
    /// Configuration section name for runtime web options.
    /// </summary>
    public const string SectionName = "RuleEngineRuntimeWeb";

    /// <summary>
    /// Gets or sets a value indicating whether anonymous access to Rule Studio runtime web controllers
    /// is permitted when running in the <c>Development</c> environment.
    /// Defaults to <see langword="false"/> and is always ignored outside <c>Development</c>.
    /// </summary>
    public bool AllowAnonymousRuleStudioInDevelopment { get; set; }
}
