namespace Muonroi.Logging.Ecs;

/// <summary>Options of the Muonroi-owned ECS NDJSON file sink (<see cref="MEcsFileSink"/>).</summary>
public sealed class MEcsFileOptions : MEcsOptions
{
    /// <summary>The directory the files are written to. Default: <c>logs</c> (relative to the working directory).</summary>
    public string Directory { get; set; } = "logs";

    /// <summary>The file name prefix: files are named <c>&lt;prefix&gt;-&lt;yyyyMMdd-HHmmss&gt;-&lt;seq&gt;.ndjson</c>.
    /// Default: <c>muonroi</c>.</summary>
    public string FilePrefix { get; set; } = "muonroi";

    /// <summary>The size at which a new file is started. Default: 100 MiB.</summary>
    public long MaxFileBytes { get; set; } = 100 * 1024 * 1024;

    /// <summary>How many files with this prefix are kept; older ones are deleted on rotation. Default: 10.</summary>
    public int RetainedFiles { get; set; } = 10;
}
