namespace Muonroi.RuleEngine.DecisionTable.Web;

/// <summary>
/// Security and hosting options for decision table web endpoints.
/// </summary>
public sealed class DecisionTableWebOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether anonymous access to Rule Studio decision table controllers
    /// is permitted when running in the <c>Development</c> environment.
    /// Defaults to <see langword="false"/> and is always ignored outside <c>Development</c>.
    /// </summary>
    public bool AllowAnonymousRuleStudioInDevelopment { get; set; }
}
