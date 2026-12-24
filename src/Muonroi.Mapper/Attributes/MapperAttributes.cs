namespace Muonroi.Mapper;

/// <summary>
/// Marks a <see langword="partial"/> class for compile-time Roslyn object mapping generation.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class MMapperAttribute : Attribute
{
}

/// <summary>
/// Excludes the annotated destination property from compile-time generated mappings.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false, AllowMultiple = false)]
public sealed class MMapIgnoreAttribute : Attribute
{
}

/// <summary>
/// Explicitly maps a differently named source property to a target destination property on a generated mapping method.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Mapper uses standard ArgumentException guards.")]
[AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = true)]
public sealed class MMapPropertyAttribute : Attribute
{
    /// <summary>
    /// Initializes a new instance of <see cref="MMapPropertyAttribute"/>.
    /// </summary>
    /// <param name="source">The source property name.</param>
    /// <param name="target">The destination property name.</param>
    public MMapPropertyAttribute(string source, string target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);

        Source = source;
        Target = target;
    }

    /// <summary>
    /// Gets the source property name.
    /// </summary>
    public string Source { get; }

    /// <summary>
    /// Gets the destination property name.
    /// </summary>
    public string Target { get; }
}
