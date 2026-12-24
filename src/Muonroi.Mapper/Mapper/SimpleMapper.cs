namespace Muonroi.Mapper.Mapper;

/// <summary>
/// Reflection-based mapper using cached mapping actions.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Mapper uses standard ArgumentNullException guards.")]
public sealed class SimpleMapper : IMapper
{
    private readonly MappingConfiguration _configuration;

    /// <summary>
    /// Initializes a new instance of <see cref="SimpleMapper"/>.
    /// </summary>
    /// <param name="configuration">The mapping configuration storing compiled mapping delegates.</param>
    public SimpleMapper(MappingConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _configuration = configuration;
    }

    /// <inheritdoc/>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "SimpleMapper is the runtime reflection fallback; use [MMapper] source generation for NativeAOT-safe mapping.")]
    [UnconditionalSuppressMessage("Trimming", "IL2091", Justification = "SimpleMapper is the runtime reflection fallback; use [MMapper] source generation for NativeAOT-safe mapping.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "SimpleMapper is the runtime reflection fallback; use [MMapper] source generation for NativeAOT-safe mapping.")]
    public TDestination Map<TDestination>(object source)
    {
        ArgumentNullException.ThrowIfNull(source);

        TDestination destination = Activator.CreateInstance<TDestination>();
        if (destination is null)
        {
            throw new InvalidOperationException($"Unable to create an instance of '{typeof(TDestination).FullName}'.");
        }

        Action<object, object> action = _configuration.GetOrAdd(source.GetType(), typeof(TDestination));
        action(source, destination);
        return destination;
    }

    /// <inheritdoc/>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "SimpleMapper is the runtime reflection fallback; use [MMapper] source generation for NativeAOT-safe mapping.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "SimpleMapper is the runtime reflection fallback; use [MMapper] source generation for NativeAOT-safe mapping.")]
    public TDestination Map<TSource, TDestination>(TSource source, TDestination destination)
    {
        if (source is null)
        {
            throw new ArgumentNullException(nameof(source), "Source cannot be null.");
        }

        if (destination is null)
        {
            throw new ArgumentNullException(nameof(destination), "Destination cannot be null.");
        }

        Action<object, object> action = _configuration.GetOrAdd(typeof(TSource), typeof(TDestination));
        action(source, destination);
        return destination;
    }

    /// <inheritdoc/>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "SimpleMapper is the runtime reflection fallback; use [MMapper] source generation for NativeAOT-safe mapping.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "SimpleMapper is the runtime reflection fallback; use [MMapper] source generation for NativeAOT-safe mapping.")]
    public object Map(object source, object destination)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        Action<object, object> action = _configuration.GetOrAdd(source.GetType(), destination.GetType());
        action(source, destination);
        return destination;
    }
}
