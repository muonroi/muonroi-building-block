using System.Collections.Concurrent;

namespace Muonroi.SecurityTesting.Sandbox;

/// <summary>
/// Forensic record of an external infrastructure method call automatically intercepted by
/// <see cref="ExternalDependencyAutoVirtualizer"/> via <see cref="DispatchProxy"/>.
/// </summary>
/// <param name="InterfaceTypeName">Full name of the proxied external infrastructure interface.</param>
/// <param name="MethodName">Invoked method name.</param>
/// <param name="TimestampUtc">UTC timestamp of interception.</param>
public sealed record ExternalProxyCallRecord(
    string InterfaceTypeName,
    string MethodName,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Pure-BCL <see cref="DispatchProxy"/> that dynamically virtualizes external infrastructure interfaces
/// (Redis, Kafka, RabbitMQ, MinIO, S3, Dapper cache providers, session managers, runtime config providers,
/// and output-cache backplanes) in-process so enterprise services can be audited with zero hand-written test stubs.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public class ExternalDependencyAutoProxy : DispatchProxy
{
    private static readonly HashSet<string> BlockingListenerMethodNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ListeningAsync",
        "ListenAsync",
        "StartListeningAsync",
        "PollAsync",
        "ReceiveLoopAsync",
        "Listening",
        "Listen"
    };

    private static readonly string[] StaticSuccessSingletonNames =
    [
        "Success",
        "Succeeded",
        "Ok",
        "Empty"
    ];

    private readonly ConcurrentDictionary<string, object?> _kvStore = new(StringComparer.Ordinal);
    private string _interfaceName = string.Empty;
    private ConcurrentQueue<ExternalProxyCallRecord>? _callLog;

    internal void Initialize(string interfaceName, ConcurrentQueue<ExternalProxyCallRecord> callLog)
    {
        _interfaceName = interfaceName;
        _callLog = callLog;
    }

    /// <summary>
    /// Creates an in-process <see cref="DispatchProxy"/> instance implementing <paramref name="interfaceType"/>.
    /// </summary>
    /// <param name="interfaceType">Target external infrastructure interface type.</param>
    /// <param name="callLog">Shared thread-safe call log recording intercepted calls.</param>
    /// <returns>Proxy instance assignable to <paramref name="interfaceType"/>.</returns>
    public static object CreateForInterface(
        Type interfaceType,
        ConcurrentQueue<ExternalProxyCallRecord> callLog)
    {
        ArgumentNullException.ThrowIfNull(interfaceType);
        ArgumentNullException.ThrowIfNull(callLog);

        MethodInfo? rawCreate = typeof(DispatchProxy).GetMethod(nameof(Create), Type.EmptyTypes)
            ?? throw new InvalidOperationException("DispatchProxy.Create<T, TProxy>() method was not found.");
        MethodInfo createMethod = rawCreate.MakeGenericMethod(interfaceType, typeof(ExternalDependencyAutoProxy));

        object proxy = createMethod.Invoke(null, null)
            ?? throw new InvalidOperationException($"DispatchProxy.Create returned null for '{interfaceType.FullName}'.");

        ((ExternalDependencyAutoProxy)proxy).Initialize(interfaceType.FullName ?? interfaceType.Name, callLog);
        return proxy;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null)
        {
            return null;
        }

        _callLog?.Enqueue(new ExternalProxyCallRecord(
            _interfaceName,
            targetMethod.Name,
            DateTimeOffset.UtcNow));

        string methodName = targetMethod.Name;
        Type returnType = targetMethod.ReturnType;
        object?[] safeArgs = args ?? [];

        // Handle Task (non-generic)
        if (returnType == typeof(Task))
        {
            if (BlockingListenerMethodNames.Contains(methodName)
                && TryExtractCancellationToken(safeArgs, out CancellationToken listenerCt))
            {
                return ParkUntilCancelledAsync(listenerCt);
            }

            TryRecordKeyValueMutation(methodName, safeArgs);
            return Task.CompletedTask;
        }

        // Handle ValueTask (non-generic)
        if (returnType == typeof(ValueTask))
        {
            if (BlockingListenerMethodNames.Contains(methodName)
                && TryExtractCancellationToken(safeArgs, out CancellationToken listenerCt))
            {
                return new ValueTask(ParkUntilCancelledAsync(listenerCt));
            }

            TryRecordKeyValueMutation(methodName, safeArgs);
            return ValueTask.CompletedTask;
        }

        // Handle Task<T>
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            Type innerType = returnType.GetGenericArguments()[0];
            object? value = ResolveReturnValue(methodName, innerType, safeArgs);
            return WrapInCompletedTask(innerType, value);
        }

        // Handle ValueTask<T>
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            Type innerType = returnType.GetGenericArguments()[0];
            object? value = ResolveReturnValue(methodName, innerType, safeArgs);
            return Activator.CreateInstance(returnType, value);
        }

        if (returnType == typeof(void))
        {
            TryRecordKeyValueMutation(methodName, safeArgs);
            return null;
        }

        return ResolveReturnValue(methodName, returnType, safeArgs);
    }

    private void TryRecordKeyValueMutation(string methodName, object?[] args)
    {
        if (args.Length >= 2 && args[0] is string key && !string.IsNullOrWhiteSpace(key))
        {
            if (methodName.StartsWith("Set", StringComparison.OrdinalIgnoreCase)
                || methodName.StartsWith("TrySet", StringComparison.OrdinalIgnoreCase)
                || methodName.StartsWith("Put", StringComparison.OrdinalIgnoreCase))
            {
                _kvStore[key] = args[1];
                return;
            }
        }

        if (args.Length >= 1 && args[0] is string removeKey && !string.IsNullOrWhiteSpace(removeKey)
            && (methodName.StartsWith("Remove", StringComparison.OrdinalIgnoreCase)
                || methodName.StartsWith("Delete", StringComparison.OrdinalIgnoreCase)))
        {
            _kvStore.TryRemove(removeKey, out _);
        }
    }

    private object? ResolveReturnValue(string methodName, Type targetType, object?[] args)
    {
        // Stateful GetOrSetAsync<T>(key, factory, ...) support
        if (methodName.Contains("GetOrSet", StringComparison.OrdinalIgnoreCase)
            && args.Length >= 2
            && args[0] is string cacheKey)
        {
            if (_kvStore.TryGetValue(cacheKey, out object? cached)
                && (cached is null || targetType.IsInstanceOfType(cached)))
            {
                return cached;
            }

            if (args[1] is Delegate factory)
            {
                try
                {
                    object? produced = factory.DynamicInvoke();
                    if (produced is Task producedTask)
                    {
                        producedTask.GetAwaiter().GetResult();
                        PropertyInfo? resultProp = producedTask.GetType().GetProperty("Result");
                        object? awaited = resultProp?.GetValue(producedTask);
                        if (awaited is not null)
                        {
                            _kvStore[cacheKey] = awaited;
                        }

                        return awaited;
                    }

                    if (produced is not null)
                    {
                        _kvStore[cacheKey] = produced;
                    }

                    return produced;
                }
                catch (Exception ex)
                {
                    NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                        ex,
                        "[ExternalDependencyAutoProxy] Factory delegate for '{Interface}.{Method}' failed; returning safe default: {Message}",
                        _interfaceName,
                        methodName,
                        ex.Message);
                }
            }
        }

        // Stateful Get / TryGet
        if (methodName.StartsWith("Get", StringComparison.OrdinalIgnoreCase)
            && args.Length >= 1
            && args[0] is string getKey
            && _kvStore.TryGetValue(getKey, out object? found)
            && found is not null
            && targetType.IsInstanceOfType(found))
        {
            return found;
        }

        if (methodName.StartsWith("TrySet", StringComparison.OrdinalIgnoreCase) && targetType == typeof(bool))
        {
            TryRecordKeyValueMutation(methodName, args);
            return true;
        }

        if (methodName.StartsWith("Set", StringComparison.OrdinalIgnoreCase)
            || methodName.StartsWith("Remove", StringComparison.OrdinalIgnoreCase))
        {
            TryRecordKeyValueMutation(methodName, args);
        }

        return CreateSafeDefaultValue(targetType);
    }

    private static bool TryExtractCancellationToken(object?[] args, out CancellationToken cancellationToken)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is CancellationToken ct && ct.CanBeCanceled)
            {
                cancellationToken = ct;
                return true;
            }
        }

        cancellationToken = CancellationToken.None;
        return false;
    }

    private static async Task ParkUntilCancelledAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                ex,
                "[ExternalDependencyAutoProxy] Parked listener loop exited cleanly on cancellation.");
        }
    }

    private object? CreateSafeDefaultValue(Type targetType)
    {
        if (targetType == typeof(string))
        {
            return null;
        }

        if (IsScalarValueType(targetType))
        {
            return Activator.CreateInstance(targetType);
        }

        if (targetType.IsArray)
        {
            Type? elementType = targetType.GetElementType();
            return elementType is not null ? Array.CreateInstance(elementType, 0) : null;
        }

        if (targetType.IsGenericType)
        {
            Type genericDef = targetType.GetGenericTypeDefinition();
            Type[] typeArgs = targetType.GetGenericArguments();

            if (genericDef == typeof(IEnumerable<>)
                || genericDef == typeof(IReadOnlyList<>)
                || genericDef == typeof(IReadOnlyCollection<>)
                || genericDef == typeof(IList<>)
                || genericDef == typeof(ICollection<>)
                || genericDef == typeof(List<>))
            {
                return Activator.CreateInstance(typeof(List<>).MakeGenericType(typeArgs));
            }

            if (genericDef == typeof(IDictionary<,>)
                || genericDef == typeof(IReadOnlyDictionary<,>)
                || genericDef == typeof(Dictionary<,>))
            {
                return Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeArgs));
            }
        }

        // Resolve static success/ok/empty singletons (e.g., OperateResult.Success, Result.Ok)
        if (TryGetStaticSuccessSingleton(targetType, out object? singletonValue))
        {
            return singletonValue;
        }

        // Recursively proxy public domain/transport interfaces (e.g., IConsumerClientFactory.CreateAsync -> IConsumerClient)
        if (targetType.IsInterface)
        {
            if (CanCreateRecursiveInterfaceProxy(targetType))
            {
                try
                {
                    return CreateForInterface(targetType, _callLog ?? new ConcurrentQueue<ExternalProxyCallRecord>());
                }
                catch (Exception ex)
                {
                    NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                        ex,
                        "[ExternalDependencyAutoProxy] Could not create recursive interface proxy for '{TypeName}': {Message}",
                        targetType.FullName,
                        ex.Message);
                }
            }

            return null;
        }

        if (!targetType.IsAbstract && !typeof(Delegate).IsAssignableFrom(targetType))
        {
            ConstructorInfo? paramless = targetType.GetConstructor(Type.EmptyTypes);
            if (paramless is not null)
            {
                try
                {
                    return Activator.CreateInstance(targetType);
                }
                catch (Exception ex)
                {
                    NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                        ex,
                        "[ExternalDependencyAutoProxy] Could not instantiate '{TypeName}' via parameterless ctor: {Message}",
                        targetType.FullName,
                        ex.Message);
                }
            }

            // For CacheValue<T>-style wrapper structs/classes, pick the shortest public constructor with default args
            if (targetType.Name.Contains("CacheValue", StringComparison.OrdinalIgnoreCase))
            {
                ConstructorInfo? ctor = targetType
                    .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                    .OrderBy(static c => c.GetParameters().Length)
                    .FirstOrDefault();
                if (ctor is not null)
                {
                    ParameterInfo[] ps = ctor.GetParameters();
                    object?[] ctorArgs = new object?[ps.Length];
                    for (int i = 0; i < ps.Length; i++)
                    {
                        ctorArgs[i] = ps[i].ParameterType.IsValueType
                            ? Activator.CreateInstance(ps[i].ParameterType)
                            : null;
                    }

                    try
                    {
                        return ctor.Invoke(ctorArgs);
                    }
                    catch (Exception ex)
                    {
                        NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                            ex,
                            "[ExternalDependencyAutoProxy] Could not instantiate wrapper '{TypeName}': {Message}",
                            targetType.FullName,
                            ex.Message);
                    }
                }
            }

            // Instantiate immutable value-object structs/classes lacking a parameterless ctor
            // (e.g., BrokerAddress(string name, string endpoint)) using safe non-null primitives/strings/URIs
            if (TryInstantiateValueObject(targetType, out object? valueObject))
            {
                return valueObject;
            }
        }

        if (targetType.IsValueType)
        {
            return Activator.CreateInstance(targetType);
        }

        return null;
    }

    private static bool IsScalarValueType(Type targetType)
    {
        if (!targetType.IsValueType)
        {
            return false;
        }

        return targetType.IsPrimitive
            || targetType.IsEnum
            || targetType == typeof(decimal)
            || targetType == typeof(DateTime)
            || targetType == typeof(DateTimeOffset)
            || targetType == typeof(TimeSpan)
            || targetType == typeof(Guid)
            || targetType == typeof(DateOnly)
            || targetType == typeof(TimeOnly)
            || targetType == typeof(CancellationToken)
            || Nullable.GetUnderlyingType(targetType) is not null;
    }

    private static bool TryGetStaticSuccessSingleton(Type targetType, out object? singletonValue)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;

        foreach (string memberName in StaticSuccessSingletonNames)
        {
            PropertyInfo? prop = targetType.GetProperty(memberName, flags);
            if (prop is not null
                && prop.CanRead
                && prop.GetIndexParameters().Length == 0
                && targetType.IsAssignableFrom(prop.PropertyType))
            {
                try
                {
                    object? val = prop.GetValue(null);
                    if (val is not null)
                    {
                        singletonValue = val;
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                        ex,
                        "[ExternalDependencyAutoProxy] Failed reading static property '{TypeName}.{Member}': {Message}",
                        targetType.FullName,
                        memberName,
                        ex.Message);
                }
            }

            FieldInfo? field = targetType.GetField(memberName, flags);
            if (field is not null && targetType.IsAssignableFrom(field.FieldType))
            {
                try
                {
                    object? val = field.GetValue(null);
                    if (val is not null)
                    {
                        singletonValue = val;
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                        ex,
                        "[ExternalDependencyAutoProxy] Failed reading static field '{TypeName}.{Member}': {Message}",
                        targetType.FullName,
                        memberName,
                        ex.Message);
                }
            }
        }

        singletonValue = null;
        return false;
    }

    private static bool CanCreateRecursiveInterfaceProxy(Type targetType)
    {
        if (!targetType.IsInterface
            || targetType.IsGenericTypeDefinition
            || !IsPubliclyAccessible(targetType))
        {
            return false;
        }

        if (targetType == typeof(IDisposable)
            || targetType == typeof(IAsyncDisposable)
            || targetType == typeof(System.Collections.IEnumerable)
            || targetType == typeof(System.Collections.ICollection)
            || targetType == typeof(System.Collections.IList)
            || targetType == typeof(System.Collections.IDictionary)
            || targetType == typeof(IServiceProvider))
        {
            return false;
        }

        string? ns = targetType.Namespace;
        if (!string.IsNullOrWhiteSpace(ns)
            && (string.Equals(ns, "System", StringComparison.Ordinal)
                || ns.StartsWith("System.", StringComparison.Ordinal)))
        {
            return false;
        }

        return true;
    }

    private static bool IsPubliclyAccessible(Type type)
    {
        if (type.IsPublic)
        {
            return true;
        }

        return type.IsNestedPublic
            && type.DeclaringType is not null
            && IsPubliclyAccessible(type.DeclaringType);
    }

    private static bool TryInstantiateValueObject(Type targetType, out object? instance)
    {
        ConstructorInfo[] constructors = targetType
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .Where(static c => c.GetParameters().Length > 0)
            .OrderBy(static c => c.GetParameters().Length)
            .ToArray();

        foreach (ConstructorInfo ctor in constructors)
        {
            ParameterInfo[] parameters = ctor.GetParameters();
            object?[] ctorArgs = new object?[parameters.Length];
            bool allSupported = true;

            for (int i = 0; i < parameters.Length; i++)
            {
                if (!TryCreateValueObjectCtorArgument(parameters[i], out object? argValue))
                {
                    allSupported = false;
                    break;
                }

                ctorArgs[i] = argValue;
            }

            if (!allSupported)
            {
                continue;
            }

            try
            {
                instance = ctor.Invoke(ctorArgs);
                if (instance is not null)
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                    ex,
                    "[ExternalDependencyAutoProxy] Could not instantiate value object '{TypeName}': {Message}",
                    targetType.FullName,
                    ex.Message);
            }
        }

        instance = null;
        return false;
    }

    private static bool TryCreateValueObjectCtorArgument(ParameterInfo parameter, out object? value)
    {
        Type paramType = parameter.ParameterType;

        if (paramType == typeof(string))
        {
            value = parameter.HasDefaultValue && parameter.DefaultValue is string defaultStr && !string.IsNullOrEmpty(defaultStr)
                ? defaultStr
                : "in-memory";
            return true;
        }

        if (paramType == typeof(Uri))
        {
            value = parameter.HasDefaultValue && parameter.DefaultValue is Uri defaultUri
                ? defaultUri
                : new Uri("http://in-memory.local");
            return true;
        }

        if (paramType == typeof(TimeSpan))
        {
            value = parameter.HasDefaultValue && parameter.DefaultValue is TimeSpan defaultTs
                ? defaultTs
                : TimeSpan.Zero;
            return true;
        }

        if (paramType.IsValueType)
        {
            value = parameter.HasDefaultValue ? parameter.DefaultValue : Activator.CreateInstance(paramType);
            return true;
        }

        value = null;
        return false;
    }

    private static object? WrapInCompletedTask(Type resultType, object? value)
    {
        MethodInfo? rawFromResult = typeof(Task).GetMethod(nameof(Task.FromResult));
        if (rawFromResult is null)
        {
            return Task.CompletedTask;
        }

        MethodInfo fromResult = rawFromResult.MakeGenericMethod(resultType);
        return fromResult.Invoke(null, [value]);
    }
}

/// <summary>
/// Scans an ASP.NET Core <see cref="IServiceCollection"/> during test-host startup and automatically neutralizes
/// external network-bound infrastructure services (Redis, Kafka, RabbitMQ, MinIO, S3, OutputCache backplanes,
/// external session/cache providers) via <see cref="ExternalDependencyAutoProxy"/> so deep runtime simulation
/// boots cleanly without manual mock boilerplate.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
internal static class ExternalDependencyAutoVirtualizer
{
    public const string ExternalProxyCallsPropertyKey = "Muonroi.SecurityTesting.ExternalProxyCalls";
    public const string NeutralizedHostedServiceTypesPropertyKey = "Muonroi.SecurityTesting.NeutralizedHostedServiceTypes";

    private enum ExternalTransportKind
    {
        None = 0,
        Redis = 1,
        Kafka = 2,
        MessageBroker = 3,
        ObjectStorage = 4,
        ExternalSdk = 5
    }

    private static readonly string[] PeriodicBackgroundJobTokens =
    [
        "Backplane",
        "EvictSubscriber",
        "KeyRotationBackgroundJob",
        "RevocationCacheRefreshJob",
        "SyncJob",
        "RetentionJob",
        "AutoCloseJob",
        "AssignmentJob",
        "PollingJob",
        "CleanupJob",
        "HeartbeatJob"
    ];

    public static int VirtualizeExternalDependencies(
        IServiceCollection services,
        IDictionary<string, object?> hostProperties,
        IEnumerable<KeyValuePair<string, string?>>? hostConfigurationOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(hostProperties);

        bool hasLiveLoopbackKafka = HasLiveLoopbackConfigOverride(hostConfigurationOverrides, isKafka: true);
        bool hasLiveLoopbackRedis = HasLiveLoopbackConfigOverride(hostConfigurationOverrides, isKafka: false);

        ConcurrentQueue<ExternalProxyCallRecord> callLog = new();
        hostProperties[ExternalProxyCallsPropertyKey] = callLog;
        List<Type> neutralizedHostedServiceTypes = [];
        hostProperties[NeutralizedHostedServiceTypesPropertyKey] = neutralizedHostedServiceTypes;

        int virtualizedCount = 0;

        // Build lookup of single-registered service interfaces -> implementation type for bounded transitive
        // transport-client inspection (depth <= 3).
        List<ServiceDescriptor> initialSnapshot = [.. services];
        Dictionary<Type, List<ServiceDescriptor>> descriptorsByServiceType = [];
        foreach (ServiceDescriptor d in initialSnapshot)
        {
            if (d.IsKeyedService)
            {
                continue;
            }

            if (!descriptorsByServiceType.TryGetValue(d.ServiceType, out List<ServiceDescriptor>? list))
            {
                list = [];
                descriptorsByServiceType[d.ServiceType] = list;
            }

            list.Add(d);
        }

        // 1. Remove external transport-backed and periodic background-job IHostedServices so they don't block
        //    host startup or mutate DB state asynchronously during probes.
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor desc = services[i];
            if (desc.ServiceType != typeof(IHostedService))
            {
                continue;
            }

            Type? implType = desc.ImplementationType ?? desc.ImplementationInstance?.GetType();
            string? implName = implType?.FullName
                ?? desc.ImplementationFactory?.Method.DeclaringType?.FullName;

            bool isTransportBackedHostedService =
                TryResolveDescriptorExternalTransport(
                    desc,
                    descriptorsByServiceType,
                    hasLiveLoopbackKafka,
                    hasLiveLoopbackRedis,
                    out _);

            if (isTransportBackedHostedService || IsPeriodicBackgroundJobHostedService(implName))
            {
                if (implType is not null && !neutralizedHostedServiceTypes.Contains(implType))
                {
                    neutralizedHostedServiceTypes.Add(implType);
                }

                services.RemoveAt(i);
                virtualizedCount++;
            }
        }

        // 2. Replace ONLY individual service registrations whose concrete implementation depends on a known
        //    external network transport client (Redis multiplexer, Kafka producer/consumer, RabbitMQ/ServiceBus/NATS,
        //    cloud object storage S3/MinIO/AzureBlob/GCS, SMTP/Consul/Elastic/raw socket) — NEVER by user type name
        //    tokens and NEVER collapsing multi-registered interfaces (IEnumerable<T>) via RemoveAll.
        for (int i = 0; i < services.Count; i++)
        {
            ServiceDescriptor desc = services[i];
            if (desc.IsKeyedService)
            {
                continue;
            }

            Type serviceType = desc.ServiceType;
            if (!serviceType.IsInterface
                || serviceType.IsGenericTypeDefinition
                || (!serviceType.IsPublic && !serviceType.IsNestedPublic)
                || serviceType == typeof(IHostedService))
            {
                continue;
            }

            if (IsProtectedFrameworkOrSecurityType(serviceType))
            {
                continue;
            }

            if (!TryResolveDescriptorExternalTransport(
                desc,
                descriptorsByServiceType,
                hasLiveLoopbackKafka,
                hasLiveLoopbackRedis,
                out _))
            {
                continue;
            }

            try
            {
                // Replace ONLY this specific descriptor in-place so multi-registered interfaces preserve all
                // in-process registrations intact for IEnumerable<T> consumers.
                object proxy = ExternalDependencyAutoProxy.CreateForInterface(serviceType, callLog);
                services[i] = new ServiceDescriptor(serviceType, proxy);
                virtualizedCount++;
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[ExternalDependencyAutoVirtualizer] Could not create DispatchProxy for '{ServiceType}': {Message}",
                    serviceType.FullName,
                    ex.Message);
            }
        }

        return virtualizedCount;
    }

    private static bool TryResolveDescriptorExternalTransport(
        ServiceDescriptor descriptor,
        Dictionary<Type, List<ServiceDescriptor>> descriptorsByServiceType,
        bool hasLiveLoopbackKafka,
        bool hasLiveLoopbackRedis,
        out ExternalTransportKind transportKind)
    {
        transportKind = ExternalTransportKind.None;

        // 1. Service interface itself is a known external transport client interface
        //    (e.g. StackExchange.Redis.IConnectionMultiplexer, Confluent.Kafka.IProducer<,>, Amazon.S3.IAmazonS3).
        if (IsKnownExternalTransportClientType(descriptor.ServiceType, out ExternalTransportKind serviceKind)
            && IsEligibleForVirtualization(serviceKind, hasLiveLoopbackKafka, hasLiveLoopbackRedis))
        {
            transportKind = serviceKind;
            return true;
        }

        HashSet<Type> visited = [];

        // 2. Concrete implementation type or instance type.
        Type? implType = descriptor.ImplementationType ?? descriptor.ImplementationInstance?.GetType();
        if (implType is not null
            && TryFindExternalTransportDependency(
                implType,
                descriptorsByServiceType,
                hasLiveLoopbackKafka,
                hasLiveLoopbackRedis,
                depth: 0,
                visited,
                out ExternalTransportKind implKind))
        {
            transportKind = implKind;
            return true;
        }

        // 3. Factory delegate: inspect return type and captured closure fields.
        if (descriptor.ImplementationFactory is { } factory)
        {
            if (TryFindExternalTransportDependency(
                factory.Method.ReturnType,
                descriptorsByServiceType,
                hasLiveLoopbackKafka,
                hasLiveLoopbackRedis,
                depth: 0,
                visited,
                out ExternalTransportKind retKind))
            {
                transportKind = retKind;
                return true;
            }

            object? target = factory.Target;
            if (target is not null)
            {
                foreach (FieldInfo field in target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    Type fieldType = field.FieldType;
                    if (TryFindExternalTransportDependency(
                        fieldType,
                        descriptorsByServiceType,
                        hasLiveLoopbackKafka,
                        hasLiveLoopbackRedis,
                        depth: 1,
                        visited,
                        out ExternalTransportKind closureKind))
                    {
                        transportKind = closureKind;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool TryFindExternalTransportDependency(
        Type candidateType,
        Dictionary<Type, List<ServiceDescriptor>> descriptorsByServiceType,
        bool hasLiveLoopbackKafka,
        bool hasLiveLoopbackRedis,
        int depth,
        HashSet<Type> visited,
        out ExternalTransportKind transportKind)
    {
        transportKind = ExternalTransportKind.None;

        if (depth > 3 || candidateType == typeof(object) || candidateType.IsPrimitive || candidateType == typeof(string))
        {
            return false;
        }

        if (IsKnownExternalTransportClientType(candidateType, out ExternalTransportKind directKind)
            && IsEligibleForVirtualization(directKind, hasLiveLoopbackKafka, hasLiveLoopbackRedis))
        {
            transportKind = directKind;
            return true;
        }

        if (!visited.Add(candidateType))
        {
            return false;
        }

        // Unwrap generic wrappers such as Lazy<T>, Func<T>, IEnumerable<T>
        if (candidateType.IsGenericType)
        {
            Type genericDef = candidateType.GetGenericTypeDefinition();
            if (genericDef == typeof(Lazy<>)
                || genericDef == typeof(Func<>)
                || genericDef == typeof(IEnumerable<>)
                || genericDef == typeof(IReadOnlyList<>)
                || genericDef == typeof(IReadOnlyCollection<>))
            {
                foreach (Type arg in candidateType.GetGenericArguments())
                {
                    if (TryFindExternalTransportDependency(
                        arg,
                        descriptorsByServiceType,
                        hasLiveLoopbackKafka,
                        hasLiveLoopbackRedis,
                        depth + 1,
                        visited,
                        out transportKind))
                    {
                        return true;
                    }
                }
            }
        }

        // If candidateType is a single-registered interface in the DI container, inspect its concrete implementation.
        if (candidateType.IsInterface)
        {
            if (descriptorsByServiceType.TryGetValue(candidateType, out List<ServiceDescriptor>? regs)
                && regs.Count == 1)
            {
                Type? registeredImpl = regs[0].ImplementationType ?? regs[0].ImplementationInstance?.GetType();
                if (registeredImpl is not null
                    && TryFindExternalTransportDependency(
                        registeredImpl,
                        descriptorsByServiceType,
                        hasLiveLoopbackKafka,
                        hasLiveLoopbackRedis,
                        depth + 1,
                        visited,
                        out transportKind))
                {
                    return true;
                }
            }

            return false;
        }

        if (candidateType.IsAbstract || candidateType.IsEnum || candidateType.IsValueType)
        {
            return false;
        }

        // Inspect public constructors' parameter types.
        foreach (ConstructorInfo ctor in candidateType.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
        {
            foreach (ParameterInfo param in ctor.GetParameters())
            {
                if (TryFindExternalTransportDependency(
                    param.ParameterType,
                    descriptorsByServiceType,
                    hasLiveLoopbackKafka,
                    hasLiveLoopbackRedis,
                    depth + 1,
                    visited,
                    out transportKind))
                {
                    return true;
                }
            }
        }

        // Inspect declared/inherited instance fields (catches wrappers that instantiate transport clients internally
        // and store them in private readonly fields such as IConnectionMultiplexer, IProducer<,>, MinioClient, SmtpClient).
        foreach (FieldInfo field in candidateType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (IsKnownExternalTransportClientType(field.FieldType, out ExternalTransportKind fieldKind)
                && IsEligibleForVirtualization(fieldKind, hasLiveLoopbackKafka, hasLiveLoopbackRedis))
            {
                transportKind = fieldKind;
                return true;
            }
        }

        return false;
    }

    private static bool IsEligibleForVirtualization(
        ExternalTransportKind kind,
        bool hasLiveLoopbackKafka,
        bool hasLiveLoopbackRedis)
    {
        if (kind == ExternalTransportKind.None)
        {
            return false;
        }

        if (kind == ExternalTransportKind.Kafka && hasLiveLoopbackKafka)
        {
            return false;
        }

        if (kind == ExternalTransportKind.Redis && hasLiveLoopbackRedis)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Identifies known external network transport client SDK types by their CLR type/namespace identity
    /// (Redis multiplexers, Kafka producers/consumers, RabbitMQ/ServiceBus/NATS/SQS clients, cloud object
    /// storage clients, SMTP/Consul/Elasticsearch/raw socket clients) — never by user-defined type name tokens.
    /// </summary>
    private static bool IsKnownExternalTransportClientType(Type type, out ExternalTransportKind kind)
    {
        kind = ExternalTransportKind.None;

        string? ns = type.Namespace;
        string name = type.Name;
        if (string.IsNullOrWhiteSpace(ns))
        {
            return false;
        }

        // Redis clients
        if (ns.Equals("StackExchange.Redis", StringComparison.Ordinal)
            || ns.StartsWith("StackExchange.Redis.", StringComparison.Ordinal)
            || ns.Equals("CSRedis", StringComparison.Ordinal)
            || ns.StartsWith("CSRedis.", StringComparison.Ordinal)
            || ns.Equals("FreeRedis", StringComparison.Ordinal)
            || ns.StartsWith("FreeRedis.", StringComparison.Ordinal)
            || ns.Equals("NRedisStack", StringComparison.Ordinal)
            || ns.StartsWith("NRedisStack.", StringComparison.Ordinal))
        {
            if (name.Contains("Multiplexer", StringComparison.Ordinal)
                || name.Contains("Database", StringComparison.Ordinal)
                || name.Contains("Subscriber", StringComparison.Ordinal)
                || name.Contains("Server", StringComparison.Ordinal)
                || name.Contains("Client", StringComparison.Ordinal))
            {
                kind = ExternalTransportKind.Redis;
                return true;
            }

            return false;
        }

        // Kafka clients
        if (ns.Equals("Confluent.Kafka", StringComparison.Ordinal)
            || ns.StartsWith("Confluent.Kafka.", StringComparison.Ordinal)
            || ns.Equals("KafkaFlow", StringComparison.Ordinal)
            || ns.StartsWith("KafkaFlow.", StringComparison.Ordinal))
        {
            if (name.StartsWith("IProducer", StringComparison.Ordinal)
                || name.StartsWith("IConsumer", StringComparison.Ordinal)
                || name.StartsWith("IAdminClient", StringComparison.Ordinal)
                || name.StartsWith("IClient", StringComparison.Ordinal)
                || name.StartsWith("ProducerBuilder", StringComparison.Ordinal)
                || name.StartsWith("ConsumerBuilder", StringComparison.Ordinal)
                || name.StartsWith("IMessageProducer", StringComparison.Ordinal))
            {
                kind = ExternalTransportKind.Kafka;
                return true;
            }

            return false;
        }

        // Message brokers (RabbitMQ, Azure Service Bus, Azure Event Hubs, NATS, AWS SQS/SNS, MassTransit transports)
        if (ns.Equals("RabbitMQ.Client", StringComparison.Ordinal)
            || ns.StartsWith("RabbitMQ.Client.", StringComparison.Ordinal))
        {
            if (name is "IConnection" or "IConnectionFactory" or "ConnectionFactory" or "IModel" or "IChannel")
            {
                kind = ExternalTransportKind.MessageBroker;
                return true;
            }

            return false;
        }

        if (ns.Equals("Azure.Messaging.ServiceBus", StringComparison.Ordinal)
            || ns.Equals("Azure.Messaging.EventHubs", StringComparison.Ordinal)
            || ns.StartsWith("Azure.Messaging.EventHubs.", StringComparison.Ordinal))
        {
            if (name.Contains("Client", StringComparison.Ordinal)
                || name.Contains("Sender", StringComparison.Ordinal)
                || name.Contains("Receiver", StringComparison.Ordinal)
                || name.Contains("Processor", StringComparison.Ordinal))
            {
                kind = ExternalTransportKind.MessageBroker;
                return true;
            }

            return false;
        }

        if (ns.Equals("NATS.Client", StringComparison.Ordinal)
            || ns.StartsWith("NATS.Client.", StringComparison.Ordinal))
        {
            if (name.Contains("Connection", StringComparison.Ordinal) || name.Contains("Client", StringComparison.Ordinal))
            {
                kind = ExternalTransportKind.MessageBroker;
                return true;
            }

            return false;
        }

        if (ns.Equals("Amazon.SQS", StringComparison.Ordinal)
            || ns.Equals("Amazon.SimpleNotificationService", StringComparison.Ordinal))
        {
            if (name.Contains("SQS", StringComparison.Ordinal) || name.Contains("NotificationService", StringComparison.Ordinal))
            {
                kind = ExternalTransportKind.MessageBroker;
                return true;
            }

            return false;
        }

        if (ns.StartsWith("MassTransit.RabbitMqTransport", StringComparison.Ordinal)
            || ns.StartsWith("MassTransit.KafkaIntegration", StringComparison.Ordinal)
            || ns.StartsWith("MassTransit.AzureServiceBus", StringComparison.Ordinal)
            || ns.StartsWith("MassTransit.AmazonSqsTransport", StringComparison.Ordinal))
        {
            kind = ExternalTransportKind.MessageBroker;
            return true;
        }

        // Cloud Object Storage clients (MinIO, AWS S3, Azure Blob Storage, Google Cloud Storage)
        if (ns.Equals("Minio", StringComparison.Ordinal) || ns.StartsWith("Minio.", StringComparison.Ordinal))
        {
            if (name.Contains("MinioClient", StringComparison.Ordinal))
            {
                kind = ExternalTransportKind.ObjectStorage;
                return true;
            }

            return false;
        }

        if (ns.Equals("Amazon.S3", StringComparison.Ordinal))
        {
            if (name is "IAmazonS3" or "AmazonS3Client")
            {
                kind = ExternalTransportKind.ObjectStorage;
                return true;
            }

            return false;
        }

        if (ns.Equals("Azure.Storage.Blobs", StringComparison.Ordinal))
        {
            if (name is "BlobServiceClient" or "BlobContainerClient" or "BlobClient")
            {
                kind = ExternalTransportKind.ObjectStorage;
                return true;
            }

            return false;
        }

        if (ns.Equals("Google.Cloud.Storage.V1", StringComparison.Ordinal) && name == "StorageClient")
        {
            kind = ExternalTransportKind.ObjectStorage;
            return true;
        }

        // Direct SMTP / MailKit / Consul / Elasticsearch / Raw Socket network clients
        if ((ns.Equals("System.Net.Mail", StringComparison.Ordinal) && name == "SmtpClient")
            || ((ns.Equals("MailKit.Net.Smtp", StringComparison.Ordinal) || ns.Equals("MailKit.Net.Imap", StringComparison.Ordinal))
                && (name.Contains("SmtpClient", StringComparison.Ordinal) || name.Contains("ImapClient", StringComparison.Ordinal)))
            || (ns.Equals("Consul", StringComparison.Ordinal) && name is "IConsulClient" or "ConsulClient")
            || (ns.Equals("Elastic.Clients.Elasticsearch", StringComparison.Ordinal) && name == "ElasticsearchClient")
            || (ns.Equals("Nest", StringComparison.Ordinal) && name is "IElasticClient" or "ElasticClient")
            || (ns.Equals("System.Net.Sockets", StringComparison.Ordinal) && name is "TcpClient" or "UdpClient" or "Socket"))
        {
            kind = ExternalTransportKind.ExternalSdk;
            return true;
        }

        return false;
    }

    private static bool HasLiveLoopbackConfigOverride(
        IEnumerable<KeyValuePair<string, string?>>? configOverrides,
        bool isKafka)
    {
        if (configOverrides is null)
        {
            return false;
        }

        bool sawLoopbackHost = false;
        bool sawPort = false;
        bool sawDirectLoopbackEndpoint = false;

        foreach (KeyValuePair<string, string?> kvp in configOverrides)
        {
            if (string.IsNullOrWhiteSpace(kvp.Key) || string.IsNullOrWhiteSpace(kvp.Value))
            {
                continue;
            }

            string key = kvp.Key;
            string val = kvp.Value.Trim();

            if (isKafka)
            {
                if (key.Contains("Kafka", StringComparison.OrdinalIgnoreCase) &&
                    (key.EndsWith(":Enable", StringComparison.OrdinalIgnoreCase) ||
                     key.EndsWith(":Enabled", StringComparison.OrdinalIgnoreCase)) &&
                    string.Equals(val, "false", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                bool isKafkaKey = key.Contains("BootstrapServers", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("Kafka", StringComparison.OrdinalIgnoreCase);
                if (isKafkaKey && IsLoopbackAddressWithPort(val))
                {
                    sawDirectLoopbackEndpoint = true;
                }
            }
            else
            {
                if (!key.Contains("Redis", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if ((key.EndsWith(":Enable", StringComparison.OrdinalIgnoreCase) ||
                     key.EndsWith(":Enabled", StringComparison.OrdinalIgnoreCase)) &&
                    string.Equals(val, "false", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (IsLoopbackAddressWithPort(val))
                {
                    sawDirectLoopbackEndpoint = true;
                }

                if (key.EndsWith(":Host", StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(val, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(val, "localhost", StringComparison.OrdinalIgnoreCase)))
                {
                    sawLoopbackHost = true;
                }
                else if (key.EndsWith(":Port", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(val, out int port) &&
                         port > 0)
                {
                    sawPort = true;
                }
            }
        }

        return sawDirectLoopbackEndpoint || (!isKafka && sawLoopbackHost && sawPort);
    }

    private static bool IsLoopbackAddressWithPort(string value)
    {
        foreach (string part in value.Split(',', ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string normalized = part;
            int schemeIdx = normalized.IndexOf("://", StringComparison.Ordinal);
            if (schemeIdx >= 0)
            {
                normalized = normalized[(schemeIdx + 3)..];
            }

            if ((normalized.StartsWith("127.0.0.1:", StringComparison.OrdinalIgnoreCase) ||
                 normalized.StartsWith("localhost:", StringComparison.OrdinalIgnoreCase)) &&
                int.TryParse(normalized[(normalized.IndexOf(':') + 1)..].Split('/')[0], out int port) &&
                port > 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPeriodicBackgroundJobHostedService(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return false;
        }

        if (typeName.StartsWith("Microsoft.", StringComparison.Ordinal)
            || (typeName.StartsWith("Muonroi.SecurityTesting.", StringComparison.Ordinal)
                && !typeName.StartsWith("Muonroi.SecurityTesting.Tests", StringComparison.Ordinal)))
        {
            return false;
        }

        if (typeName.Contains("Bootstrapper", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("StorageInitializer", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (string token in PeriodicBackgroundJobTokens)
        {
            if (typeName.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsProtectedFrameworkOrSecurityType(Type serviceType)
    {
        string? ns = serviceType.Namespace;
        if (string.IsNullOrWhiteSpace(ns))
        {
            return false;
        }

        return ns.StartsWith("System", StringComparison.Ordinal)
            || ns.StartsWith("Microsoft.", StringComparison.Ordinal)
            || string.Equals(ns, "Muonroi.SecurityTesting", StringComparison.Ordinal)
            || (ns.StartsWith("Muonroi.SecurityTesting.", StringComparison.Ordinal)
                && !ns.StartsWith("Muonroi.SecurityTesting.Tests", StringComparison.Ordinal))
            || ns.StartsWith("Muonroi.Governance", StringComparison.Ordinal)
            || ns.StartsWith("Muonroi.Core.Abstractions", StringComparison.Ordinal);
    }
}
