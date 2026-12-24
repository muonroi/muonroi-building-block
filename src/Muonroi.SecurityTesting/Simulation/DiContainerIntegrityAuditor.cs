namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Deep runtime simulation module (<c>MSEC301</c>) that audits the ASP.NET Core DI container for
/// captive Scoped-in-Singleton dependencies (<c>CWE-662</c>) and missing or broken service activations (<c>CWE-754</c>).
/// </summary>
/// <param name="logger">Optional structured logger.</param>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class DiContainerIntegrityAuditor(ILogger<DiContainerIntegrityAuditor>? logger = null) : ISecurityDeepSimulationModule
{
    /// <summary>
    /// Property bag key under <see cref="ISecurityTestHostContext.Properties"/> storing the snapshotted
    /// <see cref="IReadOnlyList{T}"/> of <see cref="ServiceDescriptor"/> registrations captured at host configuration time.
    /// </summary>
    public const string ServiceDescriptorsPropertyKey = "Muonroi.SecurityTesting.ServiceDescriptors";

    private static readonly HashSet<string> ExcludedSecurityTestingAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "Muonroi.SecurityTesting",
        "Muonroi.SecurityTesting.Abstractions",
        "Muonroi.SecurityTesting.Enterprise",
        "Muonroi.SecurityTesting.Extensions.Muonroi",
        "Muonroi.SecurityTesting.Testcontainers"
    };

    /// <inheritdoc />
    public string Name => nameof(DiContainerIntegrityAuditor);

    /// <inheritdoc />
    public Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        ILogger effectiveLogger = logger
            ?? context.HostContext.Services.GetService<ILogger<DiContainerIntegrityAuditor>>()
            ?? (ILogger)NullLogger<DiContainerIntegrityAuditor>.Instance;

        if (!context.HostContext.Properties.TryGetValue(ServiceDescriptorsPropertyKey, out object? rawDescriptors)
            || rawDescriptors is not IEnumerable<ServiceDescriptor> enumerableDescriptors)
        {
            effectiveLogger.LogDebug(
                "[DiContainerIntegrityAuditor] Host property '{PropertyKey}' was not populated; skipping DI integrity audit.",
                ServiceDescriptorsPropertyKey);

            return Task.FromResult(new SecurityDeepSimulationModuleResult());
        }

        IReadOnlyList<ServiceDescriptor> descriptors = enumerableDescriptors as IReadOnlyList<ServiceDescriptor>
            ?? enumerableDescriptors.ToList();

        if (descriptors.Count == 0)
        {
            return Task.FromResult(new SecurityDeepSimulationModuleResult());
        }

        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        Dictionary<Type, ServiceLifetime> effectiveLifetimes = BuildLifetimeLookup(descriptors);
        HashSet<string> reportedCaptiveKeys = new(StringComparer.Ordinal);
        HashSet<Type> captiveServiceTypes = [];

        // 1. Captive Dependency Check: Singleton implementation requiring a Scoped constructor dependency.
        foreach (ServiceDescriptor descriptor in descriptors)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (descriptor.IsKeyedService || descriptor.Lifetime != ServiceLifetime.Singleton)
            {
                continue;
            }

            if (IsExcludedServiceDescriptor(descriptor))
            {
                continue;
            }

            Type? implType = descriptor.ImplementationType ?? descriptor.ImplementationInstance?.GetType();
            if (implType is null
                || implType.IsAbstract
                || implType.IsInterface
                || implType.IsGenericTypeDefinition
                || IsExcludedFrameworkType(implType))
            {
                continue;
            }

            ConstructorInfo? selectedCtor = SelectPrimaryDiConstructor(implType, effectiveLifetimes);
            if (selectedCtor is null)
            {
                continue;
            }

            probesExecuted++;

            foreach (ParameterInfo parameter in selectedCtor.GetParameters())
            {
                Type? scopedDependency = FindCaptiveScopedDependency(parameter.ParameterType, effectiveLifetimes);
                if (scopedDependency is null)
                {
                    continue;
                }

                string dedupeKey = $"{implType.FullName}|{scopedDependency.FullName}";
                if (!reportedCaptiveKeys.Add(dedupeKey))
                {
                    continue;
                }

                captiveServiceTypes.Add(descriptor.ServiceType);

                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC301,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A05:2025",
                    CweId = "CWE-662",
                    EndpointId = "DI_CONTAINER",
                    LocationType = implType.FullName ?? implType.Name,
                    LocationMember = parameter.Name ?? scopedDependency.Name,
                    Message = $"Captive dependency detected: Singleton '{implType.Name}' injects Scoped service '{scopedDependency.Name}' via constructor parameter '{parameter.Name}'. Capturing a Scoped dependency inside a Singleton leaks per-request state across concurrent tenants and users.",
                    Evidence = $"ServiceType={descriptor.ServiceType.FullName}; ImplementationType={implType.FullName}; Lifetime=Singleton; CaptiveDependency={scopedDependency.FullName} (Lifetime=Scoped)",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            }
        }

        // 2. Missing Dependency / Broken Activation Check in a fresh IServiceScope.
        HashSet<Type> probedServiceTypes = [];
        using IServiceScope scope = context.HostContext.Services.CreateScope();

        foreach (ServiceDescriptor descriptor in descriptors)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (descriptor.IsKeyedService || IsExcludedServiceDescriptor(descriptor))
            {
                continue;
            }

            if (!HasActivatableImplementation(descriptor))
            {
                continue;
            }

            if (!probedServiceTypes.Add(descriptor.ServiceType))
            {
                continue;
            }

            probesExecuted++;

            try
            {
                _ = scope.ServiceProvider.GetService(descriptor.ServiceType);
            }
            catch (InvalidOperationException ex)
            {
                effectiveLogger.LogWarning(
                    ex,
                    "[DiContainerIntegrityAuditor] DI activation failed for '{ServiceType}': {Message}",
                    descriptor.ServiceType.FullName,
                    ex.Message);

                bool isScopeValidationCaptiveError = ex.Message.Contains(
                    "Cannot consume scoped service",
                    StringComparison.OrdinalIgnoreCase);

                if (isScopeValidationCaptiveError && captiveServiceTypes.Contains(descriptor.ServiceType))
                {
                    continue;
                }

                string implName = descriptor.ImplementationType?.FullName
                    ?? descriptor.ServiceType.FullName
                    ?? descriptor.ServiceType.Name;

                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC301,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A05:2025",
                    CweId = isScopeValidationCaptiveError ? "CWE-662" : "CWE-754",
                    EndpointId = "DI_CONTAINER",
                    LocationType = implName,
                    LocationMember = ".ctor",
                    Message = isScopeValidationCaptiveError
                        ? $"Captive dependency activation failure for '{descriptor.ServiceType.Name}': {ex.Message}"
                        : $"Missing dependency or broken DI activation for '{descriptor.ServiceType.Name}': {ex.Message}",
                    Evidence = $"ServiceType={descriptor.ServiceType.FullName}; Lifetime={descriptor.Lifetime}; Exception={ex.GetType().Name}: {ex.Message}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            }
            catch (AggregateException ex)
            {
                Exception primary = ex.Flatten().InnerExceptions.FirstOrDefault() ?? ex;

                effectiveLogger.LogWarning(
                    ex,
                    "[DiContainerIntegrityAuditor] Aggregate activation failure for '{ServiceType}': {Message}",
                    descriptor.ServiceType.FullName,
                    primary.Message);

                string implName = descriptor.ImplementationType?.FullName
                    ?? descriptor.ServiceType.FullName
                    ?? descriptor.ServiceType.Name;

                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC301,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A05:2025",
                    CweId = "CWE-754",
                    EndpointId = "DI_CONTAINER",
                    LocationType = implName,
                    LocationMember = ".ctor",
                    Message = $"Missing dependency or broken DI activation for '{descriptor.ServiceType.Name}': {primary.Message}",
                    Evidence = $"ServiceType={descriptor.ServiceType.FullName}; Lifetime={descriptor.Lifetime}; Exception={primary.GetType().Name}: {primary.Message}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            }
        }

        return Task.FromResult(new SecurityDeepSimulationModuleResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted,
            FlowChainsExecuted = 0
        });
    }

    private static Dictionary<Type, ServiceLifetime> BuildLifetimeLookup(IReadOnlyList<ServiceDescriptor> descriptors)
    {
        Dictionary<Type, ServiceLifetime> map = [];
        foreach (ServiceDescriptor descriptor in descriptors)
        {
            if (descriptor.IsKeyedService || descriptor.ServiceType.IsGenericTypeDefinition)
            {
                continue;
            }

            map[descriptor.ServiceType] = descriptor.Lifetime;
        }

        return map;
    }

    private static ConstructorInfo? SelectPrimaryDiConstructor(
        Type implementationType,
        Dictionary<Type, ServiceLifetime> lifetimes)
    {
        ConstructorInfo[] constructors = implementationType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        if (constructors.Length == 0)
        {
            return null;
        }

        if (constructors.Length == 1)
        {
            return constructors[0];
        }

        foreach (ConstructorInfo ctor in constructors)
        {
            if (ctor.GetCustomAttributes(inherit: false)
                .Any(static a => string.Equals(a.GetType().Name, "ActivatorUtilitiesConstructorAttribute", StringComparison.Ordinal)))
            {
                return ctor;
            }
        }

        return constructors
            .OrderByDescending(c => CountResolvableParameters(c, lifetimes))
            .ThenByDescending(static c => c.GetParameters().Length)
            .First();
    }

    private static int CountResolvableParameters(ConstructorInfo ctor, Dictionary<Type, ServiceLifetime> lifetimes)
    {
        int count = 0;
        foreach (ParameterInfo parameter in ctor.GetParameters())
        {
            if (lifetimes.ContainsKey(parameter.ParameterType) || parameter.HasDefaultValue)
            {
                count++;
            }
        }

        return count;
    }

    private static Type? FindCaptiveScopedDependency(Type parameterType, Dictionary<Type, ServiceLifetime> lifetimes)
    {
        if (lifetimes.TryGetValue(parameterType, out ServiceLifetime directLifetime)
            && directLifetime == ServiceLifetime.Scoped)
        {
            return parameterType;
        }

        if (parameterType.IsGenericType && parameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            Type elementType = parameterType.GetGenericArguments()[0];
            if (lifetimes.TryGetValue(elementType, out ServiceLifetime elementLifetime)
                && elementLifetime == ServiceLifetime.Scoped)
            {
                return elementType;
            }
        }

        return null;
    }

    private static bool HasActivatableImplementation(ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is not null || descriptor.ImplementationFactory is not null)
        {
            return true;
        }

        Type? implType = descriptor.ImplementationType;
        if (implType is null)
        {
            return false;
        }

        return !implType.IsAbstract && !implType.IsInterface && !implType.IsGenericTypeDefinition;
    }

    private static bool IsExcludedServiceDescriptor(ServiceDescriptor descriptor)
    {
        Type serviceType = descriptor.ServiceType;
        if (serviceType.IsGenericTypeDefinition)
        {
            return true;
        }

        if (IsExcludedFrameworkType(serviceType))
        {
            return true;
        }

        if (descriptor.ImplementationType is Type implType)
        {
            if (implType.IsGenericTypeDefinition || IsExcludedFrameworkType(implType))
            {
                return true;
            }
        }

        if (descriptor.ImplementationInstance is object instance
            && IsExcludedFrameworkType(instance.GetType()))
        {
            return true;
        }

        return false;
    }

    private static bool IsExcludedFrameworkType(Type type)
    {
        string? assemblyName = type.Assembly.GetName().Name;
        if (!string.IsNullOrEmpty(assemblyName) && ExcludedSecurityTestingAssemblies.Contains(assemblyName))
        {
            return true;
        }

        string? ns = type.Namespace;
        if (string.IsNullOrEmpty(ns))
        {
            return false;
        }

        if (ns.Equals("Microsoft", StringComparison.Ordinal)
            || ns.StartsWith("Microsoft.", StringComparison.Ordinal)
            || ns.Equals("System", StringComparison.Ordinal)
            || ns.StartsWith("System.", StringComparison.Ordinal)
            || ns.Equals("Muonroi.Core.Abstractions.SecurityTesting", StringComparison.Ordinal)
            || ns.StartsWith("Muonroi.Core.Abstractions.SecurityTesting.", StringComparison.Ordinal))
        {
            return true;
        }

        if ((ns.Equals("Muonroi.SecurityTesting", StringComparison.Ordinal)
                || ns.StartsWith("Muonroi.SecurityTesting.", StringComparison.Ordinal))
            && !ns.StartsWith("Muonroi.SecurityTesting.Tests", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }
}
