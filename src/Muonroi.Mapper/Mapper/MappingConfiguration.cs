namespace Muonroi.Mapper.Mapper;

/// <summary>
/// Stores mapping actions between source and destination types.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Mapper uses standard ArgumentNullException guards.")]
public sealed class MappingConfiguration
{
    private readonly ConcurrentDictionary<(Type Source, Type Destination), Action<object, object>> _maps = new();

    [RequiresUnreferencedCode("Runtime reflection mapping inspects properties dynamically. Use [MMapper] source generation for NativeAOT-safe mapping.")]
    [RequiresDynamicCode("Runtime expression-tree compilation requires dynamic code. Use [MMapper] source generation for NativeAOT-safe mapping.")]
    internal Action<object, object> GetOrAdd(Type sourceType, Type destinationType)
    {
        ArgumentNullException.ThrowIfNull(sourceType);
        ArgumentNullException.ThrowIfNull(destinationType);

        (Type Source, Type Destination) key = (sourceType, destinationType);
        if (_maps.TryGetValue(key, out Action<object, object>? existing))
        {
            return existing;
        }

        Action<object, object> created = CreateMapAction(sourceType, destinationType);
        return _maps.GetOrAdd(key, created);
    }

    [RequiresUnreferencedCode("Runtime reflection mapping inspects properties dynamically. Use [MMapper] source generation for NativeAOT-safe mapping.")]
    [RequiresDynamicCode("Runtime expression-tree compilation requires dynamic code. Use [MMapper] source generation for NativeAOT-safe mapping.")]
    internal static Action<object, object> CreateMapAction(Type sourceType, Type destinationType)
    {
        ArgumentNullException.ThrowIfNull(sourceType);
        ArgumentNullException.ThrowIfNull(destinationType);

        ParameterExpression srcObj = Expression.Parameter(typeof(object), "src");
        ParameterExpression destObj = Expression.Parameter(typeof(object), "dest");

        UnaryExpression source = Expression.Convert(srcObj, sourceType);
        UnaryExpression dest = Expression.Convert(destObj, destinationType);

        List<Expression> assigns = [];

        foreach (PropertyInfo destProp in destinationType.GetProperties())
        {
            if (!destProp.CanWrite) continue;
            PropertyInfo? sourceProp = sourceType.GetProperty(destProp.Name);
            if (sourceProp == null || !sourceProp.CanRead) continue;
            if (!destProp.PropertyType.IsAssignableFrom(sourceProp.PropertyType)) continue;
            assigns.Add(Expression.Assign(
                Expression.Property(dest, destProp),
                Expression.Property(source, sourceProp)));
        }

        Expression body = assigns.Count == 0
            ? Expression.Empty()
            : Expression.Block(assigns);

        return Expression.Lambda<Action<object, object>>(body, srcObj, destObj).Compile();
    }
}
