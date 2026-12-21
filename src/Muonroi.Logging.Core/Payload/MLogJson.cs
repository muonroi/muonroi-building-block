namespace Muonroi.Logging.Payload;

/// <summary>
/// An already masked and bounded JSON value. Writers that understand JSON (the ECS writer) emit it raw;
/// everything else sees the JSON text through <see cref="ToString"/>.
/// </summary>
/// <param name="json">The JSON text.</param>
public readonly struct MLogJson(string json)
{
    /// <summary>The JSON text.</summary>
    public string Json { get; } = json ?? "null";

    /// <inheritdoc />
    public override string ToString() => Json;
}
