namespace Muonroi.Logging.Ecs;

/// <summary>Service identity written into every ECS document.</summary>
public class MEcsOptions
{
    /// <summary><c>service.name</c>. Default: the entry assembly name.</summary>
    public string? ServiceName { get; set; }

    /// <summary><c>service.version</c>. Default: the entry assembly informational version.</summary>
    public string? ServiceVersion { get; set; }

    /// <summary><c>service.environment</c>. Default: not written.</summary>
    public string? ServiceEnvironment { get; set; }
}
