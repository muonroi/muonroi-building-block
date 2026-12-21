namespace Muonroi.Logging;

/// <summary>
/// Default implementation of <see cref="IMLogArgumentResolver"/>: strings are masked, scalars pass through,
/// and any other value becomes masked, size-bounded JSON (see <see cref="MLogPayloadSerializer"/>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
public sealed class MLogArgumentResolver : IMLogArgumentResolver
{
    private readonly MLogMasker _masker;
    private readonly MLogPayloadSerializer _serializer;

    /// <summary>Creates a resolver with the default masking and payload options.</summary>
    public MLogArgumentResolver()
        : this(new MLogMaskingOptions(), new MLogPayloadOptions())
    {
    }

    /// <summary>Creates a resolver from configured options.</summary>
    /// <param name="maskingOptions">The masking options.</param>
    /// <param name="payloadOptions">The payload limits.</param>
    public MLogArgumentResolver(IOptions<MLogMaskingOptions> maskingOptions, IOptions<MLogPayloadOptions> payloadOptions)
        : this(
            (maskingOptions ?? throw new ArgumentNullException(nameof(maskingOptions))).Value,
            (payloadOptions ?? throw new ArgumentNullException(nameof(payloadOptions))).Value)
    {
    }

    internal MLogArgumentResolver(MLogMasker masker, MLogPayloadSerializer serializer)
    {
        ArgumentNullException.ThrowIfNull(masker);
        ArgumentNullException.ThrowIfNull(serializer);
        _masker = masker;
        _serializer = serializer;
    }

    private MLogArgumentResolver(MLogMaskingOptions maskingOptions, MLogPayloadOptions payloadOptions)
    {
        _masker = new MLogMasker(maskingOptions);
        _serializer = new MLogPayloadSerializer(payloadOptions, _masker);
    }

    /// <inheritdoc />
    public object? Resolve(object? argument)
    {
        if (argument == null)
        {
            return null;
        }

        if (argument is string text)
        {
            return _masker.MaskText(text);
        }

        if (argument.GetType().IsPrimitive || argument is decimal || argument is DateTime || argument is Guid)
        {
            return argument;
        }

        return _serializer.Serialize(argument).Json;
    }
}
