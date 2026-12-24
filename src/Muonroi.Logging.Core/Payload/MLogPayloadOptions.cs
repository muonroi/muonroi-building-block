namespace Muonroi.Logging.Payload;

/// <summary>Limits that keep payload serialization cheap and bounded.</summary>
public sealed class MLogPayloadOptions
{
    /// <summary>Largest emitted payload in UTF-8 bytes. Default 16 384.</summary>
    public int MaxBytes { get; set; } = 16_384;

    /// <summary>Bytes written before full serialization stops and a sample is written instead. Default 65 536.</summary>
    public int SerializationLimit { get; set; } = 65_536;

    /// <summary>Items kept from each collection in sample mode. Default 3.</summary>
    public int SampleArrayItems { get; set; } = 3;

    /// <summary>Longest string written; longer strings become an omission marker. Default 8 192.</summary>
    public int MaxStringLength { get; set; } = 8_192;

    /// <summary>Maximum object nesting depth. Default 64.</summary>
    public int MaxDepth { get; set; } = 64;
}
