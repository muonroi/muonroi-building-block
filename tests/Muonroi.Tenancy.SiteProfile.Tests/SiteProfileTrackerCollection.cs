namespace Muonroi.Tenancy.SiteProfile.Tests;

/// <summary>
/// Test classes that touch the process-wide SiteProfileExtensions tracker (ResetTracker / AddSiteInfrastructure)
/// run in this collection, one at a time: in parallel, one class's ResetTracker clears another's state mid-test.
/// </summary>
[CollectionDefinition(Name)]
public sealed class SiteProfileTrackerCollection
{
    public const string Name = "SiteProfileTracker";
}
