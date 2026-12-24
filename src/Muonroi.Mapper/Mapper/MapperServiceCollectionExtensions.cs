namespace Muonroi.Mapper.Mapper;

/// <summary>
/// Service registration helpers for the mapper.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Mapper uses standard ArgumentNullException guards.")]
public static class MapperServiceCollectionExtensions
{
    private const string MapFromInterfaceMetadataName = "IMapFrom`1";

    /// <summary>
    /// Scans assemblies and registers mapping configuration and mapper services.
    /// </summary>
    /// <param name="services">The dependency injection service collection.</param>
    /// <param name="assemblies">Optional assemblies to scan for <c>IMapFrom&lt;T&gt;</c> implementations.</param>
    /// <returns>The updated service collection.</returns>
    [RequiresUnreferencedCode("Runtime assembly scanning inspects exported types via reflection. Use [MMapper] source generation for NativeAOT-safe mapping.")]
    [RequiresDynamicCode("Runtime expression-tree compilation requires dynamic code. Use [MMapper] source generation for NativeAOT-safe mapping.")]
    public static IServiceCollection ConfigureMapper(this IServiceCollection services, params Assembly[]? assemblies)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (assemblies == null || assemblies.Length == 0)
        {
            assemblies = [.. AppDomain.CurrentDomain.GetAssemblies().Where(static a => !a.IsDynamic)];
        }

        MappingConfiguration configuration = new();
        foreach (Assembly assembly in assemblies)
        {
            ApplyMappingsFromAssembly(configuration, assembly);
        }

        services.AddSingleton(configuration);
        services.AddSingleton<IMapper, SimpleMapper>();
        return services;
    }

    [RequiresUnreferencedCode("Runtime assembly scanning inspects exported types via reflection. Use [MMapper] source generation for NativeAOT-safe mapping.")]
    [RequiresDynamicCode("Runtime expression-tree compilation requires dynamic code. Use [MMapper] source generation for NativeAOT-safe mapping.")]
    private static void ApplyMappingsFromAssembly(MappingConfiguration config, Assembly assembly)
    {
        foreach (Type type in assembly.GetExportedTypes())
        {
            foreach (Type iface in type.GetInterfaces())
            {
                if (!iface.IsGenericType)
                {
                    continue;
                }

                Type genericDef = iface.GetGenericTypeDefinition();
                if (genericDef.Name == MapFromInterfaceMetadataName && iface.GetGenericArguments().Length == 1)
                {
                    Type sourceType = iface.GetGenericArguments()[0];
                    config.GetOrAdd(sourceType, type);
                    config.GetOrAdd(type, sourceType);
                }
            }
        }
    }
}
