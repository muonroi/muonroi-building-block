using System.Linq.Expressions;
using System.Reflection.Emit;
using Muonroi.SecurityTesting.Enterprise.Auth;

namespace Muonroi.SecurityTesting.Enterprise.Iast;

/// <summary>
/// Dynamic reflection/IL bridge for optional Muonroi ecosystem interfaces
/// (<c>IMessageRouter&lt;T&gt;</c>, <c>IEventOutboxStore</c>, <c>IBackgroundJobScheduler</c>, and
/// <c>IMComplianceExportService</c>).
/// <para>
/// GAP 118-1: Avoids compile-time / NuGet dependencies from <c>Muonroi.SecurityTesting.Enterprise</c>
/// onto <c>Muonroi.SecurityTesting.Extensions.Muonroi</c>, <c>Muonroi.Messaging.Abstractions</c>,
/// <c>Muonroi.BackgroundJobs.Abstractions</c>, <c>Muonroi.Mediator</c>, <c>Muonroi.Mapper</c>,
/// <c>Muonroi.Core</c>, <c>Muonroi.Tenancy.Core</c>, <c>Muonroi.Logging</c>, <c>Muonroi.Governance</c>,
/// and <c>Muonroi.Governance.Enterprise</c>, so installing the scanner never lifts the target app's
/// pinned Muonroi runtime packages while still intercepting those interfaces at runtime when present.
/// </para>
/// </summary>
internal static class EnterpriseDynamicSpyBridge
{
    private const string MessageRouterOpenName = "Muonroi.Messaging.Abstractions.Contracts.IMessageRouter`1";
    private const string RoutingDecisionTypeName = "Muonroi.Messaging.Abstractions.Contracts.RoutingDecision";
    private const string EventOutboxStoreName = "Muonroi.Messaging.Abstractions.Events.IEventOutboxStore";
    private const string BackgroundJobSchedulerName = "Muonroi.BackgroundJobs.Abstractions.IBackgroundJobScheduler";
    private const string ComplianceExportServiceName = "Muonroi.Governance.Compliance.IMComplianceExportService";
    private const string InterceptedLogWriterName = "Muonroi.Logging.Abstractions.IInterceptedLogWriter";
    private const string TraceSessionStoreName = "Muonroi.Core.Abstractions.Diagnostics.ITraceSessionStore";
    private const string RefreshTokenValidatorName = "Muonroi.Core.Abstractions.Interfaces.IRefreshTokenValidator";
    private const string MessagingAbstractionsAssemblyName = "Muonroi.Messaging.Abstractions";
    private const string BackgroundJobsAbstractionsAssemblyName = "Muonroi.BackgroundJobs.Abstractions";

    private static readonly MethodInfo DispatchProxyCreateOpen = typeof(DispatchProxy)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(static m => m.Name == nameof(DispatchProxy.Create) && m.GetGenericArguments().Length == 2);

    private static readonly MethodInfo RecordDynamicRouteOpen = SecurityGuard.NotNull(
        typeof(InMemoryMessageRouterSpy)
            .GetMethod(nameof(InMemoryMessageRouterSpy.RecordDynamicRouteAsync), BindingFlags.Public | BindingFlags.Instance));

    private static readonly ConcurrentDictionary<Type, Type?> EmittedOpenRouterSpyCache = new();
    private static readonly object EmitSync = new();
    private static ModuleBuilder? _dynamicModule;

    internal static void WireMessageRouterSpies(IServiceCollection services)
    {
        // Remove OSS SandboxMessageRouterSpy<> descriptors by type name if Extensions.Muonroi was loaded by the host.
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor d = services[i];
            if (string.Equals(d.ServiceType.FullName, MessageRouterOpenName, StringComparison.Ordinal)
                && d.ImplementationType is not null
                && d.ImplementationType.Name.StartsWith("SandboxMessageRouterSpy", StringComparison.Ordinal))
            {
                services.RemoveAt(i);
            }
        }

        services.TryAddSingleton<InMemoryMessageRouterSpy>();

        Type? openRouterType = ResolveSinkType(MessageRouterOpenName, MessagingAbstractionsAssemblyName);
        if (openRouterType is null)
        {
            return;
        }

        Type? openSpyType = GetOrEmitOpenGenericMessageRouterSpyType(openRouterType);
        if (openSpyType is not null)
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton(openRouterType, openSpyType));
        }
    }

    internal static void WireEventOutboxSpy(
        IServiceCollection services,
        Func<IServiceProvider, ServiceDescriptor, object?> resolveDescriptor,
        ConditionalWeakTable<ServiceDescriptor, object> decoratedDescriptors,
        object decoratedSentinel)
    {
        Type? outboxStoreType = ResolveSinkType(EventOutboxStoreName, MessagingAbstractionsAssemblyName);
        if (outboxStoreType is null)
        {
            return;
        }

        ServiceDescriptor? existing = services.LastOrDefault(d => d.ServiceType == outboxStoreType);
        if (existing is not null)
        {
            if (decoratedDescriptors.TryGetValue(existing, out _))
            {
                return;
            }

            if (existing.Lifetime == ServiceLifetime.Singleton)
            {
                services.Remove(existing);
                ServiceDescriptor wrapped = ServiceDescriptor.Singleton(
                    outboxStoreType,
                    sp =>
                    {
                        object? inner = resolveDescriptor(sp, existing);
                        return CreateEventOutboxProxy(outboxStoreType, sp.GetRequiredService<InMemoryMessageRouterSpy>(), inner);
                    });
                decoratedDescriptors.AddOrUpdate(wrapped, decoratedSentinel);
                services.Add(wrapped);
            }
        }
        else
        {
            ServiceDescriptor fallback = ServiceDescriptor.Singleton(
                outboxStoreType,
                sp => CreateEventOutboxProxy(outboxStoreType, sp.GetRequiredService<InMemoryMessageRouterSpy>(), innerStore: null));
            decoratedDescriptors.AddOrUpdate(fallback, decoratedSentinel);
            services.Add(fallback);
        }
    }

    internal static void WireBackgroundJobSpy(
        IServiceCollection services,
        ConditionalWeakTable<ServiceDescriptor, object> decoratedDescriptors,
        object decoratedSentinel)
    {
        services.TryAddSingleton<InMemoryBackgroundJobSpy>();

        Type? schedulerType = ResolveSinkType(BackgroundJobSchedulerName, BackgroundJobsAbstractionsAssemblyName);
        if (schedulerType is null)
        {
            return;
        }

        ServiceDescriptor? tail = services.LastOrDefault(d => d.ServiceType == schedulerType);
        if (tail is not null && decoratedDescriptors.TryGetValue(tail, out _))
        {
            return;
        }

        for (int i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == schedulerType)
            {
                services.RemoveAt(i);
            }
        }

        ServiceDescriptor replacement = ServiceDescriptor.Singleton(
            schedulerType,
            sp => CreateBackgroundJobProxy(schedulerType, sp.GetRequiredService<InMemoryBackgroundJobSpy>()));
        decoratedDescriptors.AddOrUpdate(replacement, decoratedSentinel);
        services.Add(replacement);
    }

    internal static void WireInterceptedLogWriterSpy(
        IServiceCollection services,
        Func<IServiceProvider, ServiceDescriptor, object?> resolveDescriptor,
        ConditionalWeakTable<ServiceDescriptor, object> decoratedDescriptors,
        object decoratedSentinel)
    {
        Type? writerType = ResolveLoadedType(InterceptedLogWriterName);
        if (writerType is null)
        {
            services.TryAddSingleton<SensitiveLeakLogSpy>(static sp =>
                new SensitiveLeakLogSpy(null, sp.GetRequiredService<SecurityProbeCaptureContext>()));
            return;
        }

        ServiceDescriptor? tail = services.LastOrDefault(d => d.ServiceType == writerType);
        if (tail is not null && decoratedDescriptors.TryGetValue(tail, out _))
        {
            return;
        }

        ServiceDescriptor? existingDescriptor = tail;
        services.RemoveAll<SensitiveLeakLogSpy>();
        if (existingDescriptor is not null)
        {
            services.Remove(existingDescriptor);
            services.AddSingleton<SensitiveLeakLogSpy>(sp =>
            {
                object? inner = resolveDescriptor(sp, existingDescriptor);
                return new SensitiveLeakLogSpy(inner, sp.GetRequiredService<SecurityProbeCaptureContext>());
            });
        }
        else
        {
            services.AddSingleton<SensitiveLeakLogSpy>(static sp =>
                new SensitiveLeakLogSpy(null, sp.GetRequiredService<SecurityProbeCaptureContext>()));
        }

        ServiceDescriptor proxyDescriptor = ServiceDescriptor.Singleton(
            writerType,
            sp => CreateInterceptedLogWriterProxy(writerType, sp.GetRequiredService<SensitiveLeakLogSpy>()));
        decoratedDescriptors.AddOrUpdate(proxyDescriptor, decoratedSentinel);
        services.Add(proxyDescriptor);
    }

    internal static void WireTraceSessionStoreSpy(
        IServiceCollection services,
        Func<IServiceProvider, ServiceDescriptor, object?> resolveDescriptor,
        ConditionalWeakTable<ServiceDescriptor, object> decoratedDescriptors,
        object decoratedSentinel)
    {
        Type? storeType = ResolveLoadedType(TraceSessionStoreName);
        if (storeType is null)
        {
            services.TryAddSingleton<SensitiveLeakTraceStoreSpy>(static sp =>
                new SensitiveLeakTraceStoreSpy(sp.GetRequiredService<SensitiveLeakLogSpy>(), null));
            return;
        }

        ServiceDescriptor? tail = services.LastOrDefault(d => d.ServiceType == storeType);
        if (tail is not null && decoratedDescriptors.TryGetValue(tail, out _))
        {
            return;
        }

        ServiceDescriptor? existingDescriptor = tail;
        services.RemoveAll<SensitiveLeakTraceStoreSpy>();
        if (existingDescriptor is not null)
        {
            services.Remove(existingDescriptor);
            services.AddSingleton<SensitiveLeakTraceStoreSpy>(sp =>
            {
                object? inner = resolveDescriptor(sp, existingDescriptor);
                return new SensitiveLeakTraceStoreSpy(sp.GetRequiredService<SensitiveLeakLogSpy>(), inner);
            });
        }
        else
        {
            services.AddSingleton<SensitiveLeakTraceStoreSpy>(static sp =>
                new SensitiveLeakTraceStoreSpy(sp.GetRequiredService<SensitiveLeakLogSpy>(), null));
        }

        ServiceDescriptor proxyDescriptor = ServiceDescriptor.Singleton(
            storeType,
            sp => CreateTraceSessionStoreProxy(storeType, sp.GetRequiredService<SensitiveLeakTraceStoreSpy>()));
        decoratedDescriptors.AddOrUpdate(proxyDescriptor, decoratedSentinel);
        services.Add(proxyDescriptor);
    }

    internal static void WirePersonaRefreshTokenValidator(
        IServiceCollection services,
        Func<IServiceProvider, ServiceDescriptor, object?> resolveDescriptor,
        ConditionalWeakTable<ServiceDescriptor, object> decoratedDescriptors,
        object decoratedSentinel)
    {
        Type? validatorType = ResolveLoadedType(RefreshTokenValidatorName);
        if (validatorType is null)
        {
            return;
        }

        ServiceDescriptor? existing = services.LastOrDefault(d => d.ServiceType == validatorType);
        if (existing is null || decoratedDescriptors.TryGetValue(existing, out _))
        {
            return;
        }

        decoratedDescriptors.Add(existing, decoratedSentinel);
        services.Remove(existing);
        ServiceDescriptor wrapped = new(
            validatorType,
            sp =>
            {
                object? inner = resolveDescriptor(sp, existing);
                IConfiguration configuration = sp.GetRequiredService<IConfiguration>();
                ILogger<PersonaAwareRefreshTokenValidator>? logger = sp.GetService<ILogger<PersonaAwareRefreshTokenValidator>>();
                PersonaAwareRefreshTokenValidator backend = new(inner, sp, configuration, logger);
                return CreateRefreshTokenValidatorProxy(validatorType, backend);
            },
            existing.Lifetime);
        decoratedDescriptors.Add(wrapped, decoratedSentinel);
        services.Add(wrapped);
    }

    internal static object CreateInterceptedLogWriterProxy(Type writerInterface, SensitiveLeakLogSpy logSpy)
    {
        object proxy = SecurityGuard.NotNull(
            DispatchProxyCreateOpen
                .MakeGenericMethod(writerInterface, typeof(InterceptedLogWriterDispatchProxy))
                .Invoke(null, null));
        ((InterceptedLogWriterDispatchProxy)proxy).Configure(logSpy);
        return proxy;
    }

    internal static object CreateTraceSessionStoreProxy(Type storeInterface, SensitiveLeakTraceStoreSpy storeSpy)
    {
        object proxy = SecurityGuard.NotNull(
            DispatchProxyCreateOpen
                .MakeGenericMethod(storeInterface, typeof(TraceSessionStoreDispatchProxy))
                .Invoke(null, null));
        ((TraceSessionStoreDispatchProxy)proxy).Configure(storeSpy);
        return proxy;
    }

    internal static object CreateRefreshTokenValidatorProxy(Type validatorInterface, PersonaAwareRefreshTokenValidator backend)
    {
        object proxy = SecurityGuard.NotNull(
            DispatchProxyCreateOpen
                .MakeGenericMethod(validatorInterface, typeof(RefreshTokenValidatorDispatchProxy))
                .Invoke(null, null));
        ((RefreshTokenValidatorDispatchProxy)proxy).Configure(backend);
        return proxy;
    }

    internal static async Task TryRunAuxiliaryGovernanceExportAsync(
        object? explicitService,
        IServiceProvider? serviceProvider,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        object? svc = explicitService;
        if (svc is null && serviceProvider is not null)
        {
            Type? svcType = ResolveLoadedType(ComplianceExportServiceName);
            if (svcType is not null)
            {
                svc = serviceProvider.GetService(svcType);
            }
        }

        if (svc is null)
        {
            return;
        }

        try
        {
            PropertyInfo? isEnabledProp = svc.GetType().GetProperty("IsEnabled", BindingFlags.Public | BindingFlags.Instance);
            if (isEnabledProp?.GetValue(svc) is not true)
            {
                return;
            }

            MethodInfo? exportMethod = svc.GetType().GetMethod("ExportAsync", [typeof(CancellationToken)]);
            if (exportMethod?.Invoke(svc, [cancellationToken]) is Task task)
            {
                await task.ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger?.Warn(
                "[SecurityComplianceEvidenceExporter] Auxiliary governance compliance export failed: {Message}",
                ex.Message);
        }
    }

    internal static bool IsEventOutboxProxy(object? instance) =>
        instance is EventOutboxDispatchProxy;

    internal static bool IsBackgroundJobProxy(object? instance) =>
        instance is BackgroundJobDispatchProxy;

    internal static bool IsInterceptedLogWriterProxy(object? instance) =>
        instance is InterceptedLogWriterDispatchProxy;

    internal static bool IsTraceSessionStoreProxy(object? instance) =>
        instance is TraceSessionStoreDispatchProxy;

    internal static object CreateMessageRouterProxy(
        Type closedRouterInterface,
        InMemoryMessageRouterSpy rootSpy,
        ILogger? logger = null)
    {
        SecurityGuard.NotNull(closedRouterInterface);
        SecurityGuard.NotNull(rootSpy);
        Type openRouterType = closedRouterInterface.GetGenericTypeDefinition();
        Type messageType = closedRouterInterface.GetGenericArguments()[0];
        Type openSpyType = SecurityGuard.NotNull(GetOrEmitOpenGenericMessageRouterSpyType(openRouterType, logger));
        Type closedSpyType = openSpyType.MakeGenericType(messageType);
        return SecurityGuard.NotNull(Activator.CreateInstance(closedSpyType, rootSpy));
    }

    internal static object CreateEventOutboxProxy(Type outboxInterface, InMemoryMessageRouterSpy rootSpy, object? innerStore)
    {
        object proxy = SecurityGuard.NotNull(
            DispatchProxyCreateOpen
                .MakeGenericMethod(outboxInterface, typeof(EventOutboxDispatchProxy))
                .Invoke(null, null));
        ((EventOutboxDispatchProxy)proxy).Configure(rootSpy, innerStore);
        return proxy;
    }

    internal static object CreateBackgroundJobProxy(Type schedulerInterface, InMemoryBackgroundJobSpy jobSpy)
    {
        object proxy = SecurityGuard.NotNull(
            DispatchProxyCreateOpen
                .MakeGenericMethod(schedulerInterface, typeof(BackgroundJobDispatchProxy))
                .Invoke(null, null));
        ((BackgroundJobDispatchProxy)proxy).Configure(jobSpy);
        return proxy;
    }

    internal static TDecision? ResolvePassThroughDecision<TDecision>(ILogger? logger = null)
    {
        Type valueType = typeof(TDecision);
        Type? routingDecisionType = ResolveLoadedType(RoutingDecisionTypeName);
        if (routingDecisionType is not null)
        {
            FieldInfo? passThroughField = routingDecisionType.GetField("PassThrough", BindingFlags.Public | BindingFlags.Static);
            object? passThrough = passThroughField?.GetValue(null);
            if (passThrough is null)
            {
                PropertyInfo? passThroughProp = routingDecisionType.GetProperty("PassThrough", BindingFlags.Public | BindingFlags.Static);
                passThrough = passThroughProp?.GetValue(null);
            }

            if (passThrough is TDecision typed)
            {
                return typed;
            }
        }

        if (valueType.IsEnum)
        {
            try
            {
                if (Enum.TryParse(valueType, "PassThrough", ignoreCase: true, out object? parsed) && parsed is TDecision parsedEnum)
                {
                    return parsedEnum;
                }
            }
            catch (Exception ex)
            {
                logger?.Debug(
                    "[EnterpriseDynamicSpyBridge] Could not parse PassThrough enum on '{Type}': {Message}",
                    valueType.FullName,
                    ex.Message);
            }
        }

        return default;
    }

    private static Type? GetOrEmitOpenGenericMessageRouterSpyType(Type openRouterType, ILogger? logger = null) =>
        EmittedOpenRouterSpyCache.GetOrAdd(openRouterType, t => EmitOpenGenericMessageRouterSpyType(t, logger));

    private static Type? EmitOpenGenericMessageRouterSpyType(Type openRouterType, ILogger? logger)
    {
        try
        {
            lock (EmitSync)
            {
                _dynamicModule ??= AssemblyBuilder
                    .DefineDynamicAssembly(
                        new AssemblyName("Muonroi.SecurityTesting.Enterprise.DynamicSpies"),
                        AssemblyBuilderAccess.Run)
                    .DefineDynamicModule("DynamicSpies");

                string uniqueName = $"Muonroi.SecurityTesting.Enterprise.Iast.DynamicMessageRouterSpy_{Guid.NewGuid():N}`1";
                TypeBuilder tb = _dynamicModule.DefineType(
                    uniqueName,
                    TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);

                GenericTypeParameterBuilder[] genParams = tb.DefineGenericParameters("TMessage");
                GenericTypeParameterBuilder tMessage = genParams[0];
                Type openArg = openRouterType.GetGenericArguments()[0];
                tMessage.SetGenericParameterAttributes(openArg.GenericParameterAttributes);

                Type closedIface = openRouterType.MakeGenericType(tMessage);
                tb.AddInterfaceImplementation(closedIface);

                FieldBuilder spyField = tb.DefineField(
                    "_spy",
                    typeof(InMemoryMessageRouterSpy),
                    FieldAttributes.Private | FieldAttributes.InitOnly);

                ConstructorBuilder ctor = tb.DefineConstructor(
                    MethodAttributes.Public,
                    CallingConventions.Standard,
                    [typeof(InMemoryMessageRouterSpy)]);
                ILGenerator ctorIl = ctor.GetILGenerator();
                ConstructorInfo objCtor = SecurityGuard.NotNull(typeof(object).GetConstructor(Type.EmptyTypes));
                ctorIl.Emit(OpCodes.Ldarg_0);
                ctorIl.Emit(OpCodes.Call, objCtor);
                ctorIl.Emit(OpCodes.Ldarg_0);
                ctorIl.Emit(OpCodes.Ldarg_1);
                ctorIl.Emit(OpCodes.Stfld, spyField);
                ctorIl.Emit(OpCodes.Ret);

                const MethodAttributes ifaceImplAttrs =
                    MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot;

                foreach (MethodInfo ifaceMethod in openRouterType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    ParameterInfo[] ifaceParams = ifaceMethod.GetParameters();
                    Type[] paramTypes = new Type[ifaceParams.Length];
                    for (int i = 0; i < ifaceParams.Length; i++)
                    {
                        paramTypes[i] = ifaceParams[i].ParameterType == openArg ? tMessage : ifaceParams[i].ParameterType;
                    }

                    Type returnType = ifaceMethod.ReturnType == openArg ? tMessage : ifaceMethod.ReturnType;
                    MethodBuilder mb = tb.DefineMethod(ifaceMethod.Name, ifaceImplAttrs, returnType, paramTypes);
                    ILGenerator il = mb.GetILGenerator();

                    if (string.Equals(ifaceMethod.Name, "get_Order", StringComparison.Ordinal) && returnType == typeof(int))
                    {
                        il.Emit(OpCodes.Ldc_I4, int.MinValue);
                        il.Emit(OpCodes.Ret);
                    }
                    else if (string.Equals(ifaceMethod.Name, "get_Code", StringComparison.Ordinal) && returnType == typeof(string))
                    {
                        il.Emit(OpCodes.Ldstr, "muonroi.security.message-spy");
                        il.Emit(OpCodes.Ret);
                    }
                    else if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
                    {
                        Type decisionType = returnType.GetGenericArguments()[0];
                        MethodInfo closedRecordMethod = RecordDynamicRouteOpen.MakeGenericMethod(decisionType);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, spyField);
                        if (paramTypes.Length >= 1)
                        {
                            il.Emit(OpCodes.Ldarg_1);
                            if (!paramTypes[0].IsClass && !paramTypes[0].IsInterface)
                            {
                                il.Emit(OpCodes.Box, paramTypes[0]);
                            }
                        }
                        else
                        {
                            il.Emit(OpCodes.Ldnull);
                        }

                        if (paramTypes.Length >= 2)
                        {
                            il.Emit(OpCodes.Ldarg_2);
                            if (paramTypes[1].IsValueType)
                            {
                                il.Emit(OpCodes.Box, paramTypes[1]);
                            }
                        }
                        else
                        {
                            il.Emit(OpCodes.Ldnull);
                        }

                        il.Emit(OpCodes.Callvirt, closedRecordMethod);
                        il.Emit(OpCodes.Ret);
                    }
                    else if (returnType == typeof(Task))
                    {
                        PropertyInfo completedTaskProp = SecurityGuard.NotNull(typeof(Task).GetProperty(nameof(Task.CompletedTask)));
                        il.Emit(OpCodes.Call, SecurityGuard.NotNull(completedTaskProp.GetGetMethod()));
                        il.Emit(OpCodes.Ret);
                    }
                    else if (returnType == typeof(void))
                    {
                        il.Emit(OpCodes.Ret);
                    }
                    else if (returnType.IsValueType)
                    {
                        LocalBuilder loc = il.DeclareLocal(returnType);
                        il.Emit(OpCodes.Ldloca, loc);
                        il.Emit(OpCodes.Initobj, returnType);
                        il.Emit(OpCodes.Ldloc, loc);
                        il.Emit(OpCodes.Ret);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldnull);
                        il.Emit(OpCodes.Ret);
                    }

                    MethodInfo targetIfaceMethod = TypeBuilder.GetMethod(closedIface, ifaceMethod);
                    tb.DefineMethodOverride(mb, targetIfaceMethod);
                }

                return tb.CreateType();
            }
        }
        catch (Exception ex)
        {
            logger?.Warn(
                "[EnterpriseDynamicSpyBridge] Could not emit open-generic message router spy for '{Type}': {Message}",
                openRouterType.FullName,
                ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Resolves a side-effect sink interface (<c>IMessageRouter&lt;T&gt;</c>, <c>IEventOutboxStore</c>,
    /// <c>IBackgroundJobScheduler</c>), loading its known assembly by simple name when the host has not
    /// loaded it yet. Assembly loading is lazy: whether the sink assembly is already loaded when
    /// <c>AddMuonroiSecurityTestingEnterprise</c> runs depends on host/test execution order, so a
    /// loaded-only lookup intermittently left the spy unregistered. An endpoint injecting an
    /// unregistered <c>IBackgroundJobScheduler</c> is then inferred by Minimal APIs as a JSON body
    /// parameter and throws before the handler runs, silently hiding the message/job side-effect leak
    /// (<c>MSEC101</c>/<c>MSEC102</c>) the spy exists to detect. Loading by simple name resolves through
    /// the host app's own dependency graph, so the app's pinned version is used and the scanner never
    /// lifts it (GAP 132-1); when the app does not reference the assembly at all, the load fails and
    /// wiring is skipped exactly as before.
    /// </summary>
    private static Type? ResolveSinkType(string fullTypeName, string assemblySimpleName)
    {
        Type? loaded = ResolveLoadedType(fullTypeName);
        if (loaded is not null)
        {
            return loaded;
        }

        try
        {
            Assembly assembly = Assembly.Load(new AssemblyName(assemblySimpleName));
            return assembly.GetType(fullTypeName, throwOnError: false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return null;
        }
    }

    internal static Type? ResolveLoadedType(string fullTypeName)
    {
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic)
            {
                continue;
            }

            Type? candidate = asm.GetType(fullTypeName, throwOnError: false);
            if (candidate is not null)
            {
                return candidate;
            }
        }

        return null;
    }

    internal class EventOutboxDispatchProxy : DispatchProxy
    {
        private readonly ConcurrentQueue<object> _fallbackItems = new();
        private InMemoryMessageRouterSpy? _rootSpy;
        private object? _innerStore;

        public void Configure(InMemoryMessageRouterSpy rootSpy, object? innerStore)
        {
            _rootSpy = rootSpy;
            _innerStore = innerStore;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            if (string.Equals(targetMethod.Name, "AddAsync", StringComparison.Ordinal) && args is { Length: > 0 } && args[0] is object outboxObj)
            {
                _rootSpy?.RecordMessageObject(outboxObj, tenantId: null, correlationId: null);
                if (_innerStore is null)
                {
                    _fallbackItems.Enqueue(outboxObj);
                }
            }

            if (_innerStore is not null)
            {
                return targetMethod.Invoke(_innerStore, args);
            }

            Type returnType = targetMethod.ReturnType;
            if (returnType == typeof(Task))
            {
                return Task.CompletedTask;
            }

            if (returnType == typeof(Task<int>))
            {
                return Task.FromResult(_fallbackItems.Count);
            }

            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(IQueryable<>))
            {
                Type elemType = returnType.GetGenericArguments()[0];
                object[] snapshot = _fallbackItems.Where(elemType.IsInstanceOfType).ToArray();
                Array typedArr = Array.CreateInstance(elemType, snapshot.Length);
                for (int i = 0; i < snapshot.Length; i++)
                {
                    typedArr.SetValue(snapshot[i], i);
                }

                MethodInfo asQueryable = typeof(Queryable)
                    .GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .First(static m => m.Name == nameof(Queryable.AsQueryable) && m.IsGenericMethodDefinition)
                    .MakeGenericMethod(elemType);
                return asQueryable.Invoke(null, [typedArr]);
            }

            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }
    }

    internal class BackgroundJobDispatchProxy : DispatchProxy
    {
        private static readonly MethodInfo SpyEnqueueOpen = SecurityGuard.NotNull(
            typeof(InMemoryBackgroundJobSpy).GetMethod(nameof(InMemoryBackgroundJobSpy.Enqueue), BindingFlags.Public | BindingFlags.Instance));

        private static readonly MethodInfo SpyScheduleOpen = SecurityGuard.NotNull(
            typeof(InMemoryBackgroundJobSpy).GetMethod(nameof(InMemoryBackgroundJobSpy.Schedule), BindingFlags.Public | BindingFlags.Instance));

        private static readonly MethodInfo SpyAddOrUpdateRecurringOpen = SecurityGuard.NotNull(
            typeof(InMemoryBackgroundJobSpy).GetMethod(nameof(InMemoryBackgroundJobSpy.AddOrUpdateRecurring), BindingFlags.Public | BindingFlags.Instance));

        private InMemoryBackgroundJobSpy? _jobSpy;

        public void Configure(InMemoryBackgroundJobSpy jobSpy) => _jobSpy = jobSpy;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || _jobSpy is null)
            {
                return null;
            }

            string name = targetMethod.Name;
            Type? jobType = targetMethod.IsGenericMethod ? targetMethod.GetGenericArguments().FirstOrDefault() : null;

            if (string.Equals(name, "Enqueue", StringComparison.Ordinal) && jobType is not null && args is { Length: >= 1 } && args[0] is LambdaExpression enqueueExpr)
            {
                return SpyEnqueueOpen.MakeGenericMethod(jobType).Invoke(_jobSpy, [enqueueExpr]);
            }

            if (string.Equals(name, "Schedule", StringComparison.Ordinal) && jobType is not null && args is { Length: >= 2 } && args[0] is LambdaExpression schedExpr)
            {
                if (args[1] is DateTimeOffset dto)
                {
                    return SpyScheduleOpen.MakeGenericMethod(jobType).Invoke(_jobSpy, [schedExpr, dto]);
                }

                string enqueueAt = args[1]?.ToString() ?? "scheduled";
                return _jobSpy.CaptureJobExpression(jobType, schedExpr, $"schedule:{enqueueAt}:{Guid.NewGuid():N}");
            }

            if (string.Equals(name, "AddOrUpdateRecurring", StringComparison.Ordinal) && jobType is not null && args is { Length: >= 3 } && args[1] is LambdaExpression recExpr)
            {
                string recId = args[0]?.ToString() ?? "recurring";
                string cron = args[2]?.ToString() ?? "* * * * *";
                _ = SpyAddOrUpdateRecurringOpen.MakeGenericMethod(jobType).Invoke(_jobSpy, [recId, recExpr, cron]);
                return null;
            }

            if (string.Equals(name, "RemoveRecurring", StringComparison.Ordinal) && args is { Length: >= 1 } && args[0] is string rmId)
            {
                _jobSpy.RemoveRecurring(rmId);
                return null;
            }

            return targetMethod.ReturnType == typeof(string) ? $"job:{Guid.NewGuid():N}" : null;
        }
    }

    internal class InterceptedLogWriterDispatchProxy : DispatchProxy
    {
        private SensitiveLeakLogSpy? _logSpy;

        public void Configure(SensitiveLeakLogSpy logSpy) => _logSpy = logSpy;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || _logSpy is null || args is null)
            {
                return null;
            }

            if (string.Equals(targetMethod.Name, "Write", StringComparison.Ordinal))
            {
                if (args.Length == 5
                    && args[0] is string cat5
                    && args[1] is LogLevel lvl5
                    && args[3] is string tpl5)
                {
                    _logSpy.Write(cat5, lvl5, args[2] as ILogger, tpl5, args[4] as object?[] ?? []);
                    return null;
                }

                if (args.Length == 6
                    && args[0] is string cat6
                    && args[1] is LogLevel lvl6
                    && args[3] is Exception ex6
                    && args[4] is string tpl6)
                {
                    _logSpy.Write(cat6, lvl6, args[2] as ILogger, ex6, tpl6, args[5] as object?[] ?? []);
                    return null;
                }
            }

            return null;
        }
    }

    internal class TraceSessionStoreDispatchProxy : DispatchProxy
    {
        private SensitiveLeakTraceStoreSpy? _storeSpy;

        public void Configure(SensitiveLeakTraceStoreSpy storeSpy) => _storeSpy = storeSpy;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || _storeSpy is null)
            {
                return null;
            }

            string name = targetMethod.Name;
            if (string.Equals(name, "SaveAsync", StringComparison.Ordinal) && args is { Length: >= 1 } && args[0] is { } sessionArg)
            {
                TimeSpan? ttl = args.Length > 1 ? args[1] as TimeSpan? : null;
                CancellationToken ct = args.Length > 2 && args[2] is CancellationToken token ? token : default;
                return _storeSpy.SaveAsync(sessionArg, ttl, ct);
            }

            if (_storeSpy.InnerStore is not null)
            {
                return targetMethod.Invoke(_storeSpy.InnerStore, args);
            }

            Type returnType = targetMethod.ReturnType;
            if (string.Equals(name, "GetAsync", StringComparison.Ordinal)
                && returnType.IsGenericType
                && returnType.GetGenericTypeDefinition() == typeof(Task<>)
                && args is { Length: >= 1 })
            {
                Type elemType = returnType.GetGenericArguments()[0];
                object? found = _storeSpy.TryGetFallbackSession(args[0]?.ToString() ?? string.Empty, args.Length > 1 ? args[1]?.ToString() : null);
                MethodInfo fromResult = SecurityGuard.NotNull(typeof(Task).GetMethod(nameof(Task.FromResult))).MakeGenericMethod(elemType);
                return fromResult.Invoke(null, [found]);
            }

            if (string.Equals(name, "QueryByTenantAsync", StringComparison.Ordinal)
                && returnType.IsGenericType
                && returnType.GetGenericTypeDefinition() == typeof(Task<>)
                && args is { Length: >= 3 })
            {
                Type listIface = returnType.GetGenericArguments()[0];
                Type elemType = listIface.IsGenericType ? listIface.GetGenericArguments()[0] : typeof(object);
                string tenantId = args[0]?.ToString() ?? string.Empty;
                DateTime from = args[1] is DateTime f ? f : DateTime.MinValue;
                DateTime to = args[2] is DateTime t ? t : DateTime.MaxValue;
                int max = args.Length > 3 && args[3] is int m ? m : 100;
                IReadOnlyList<object> raw = _storeSpy.QueryFallbackByTenant(tenantId, from, to, max);
                Type concreteListType = typeof(List<>).MakeGenericType(elemType);
                object typedList = SecurityGuard.NotNull(Activator.CreateInstance(concreteListType));
                MethodInfo addMethod = SecurityGuard.NotNull(concreteListType.GetMethod("Add"));
                foreach (object item in raw)
                {
                    if (elemType.IsInstanceOfType(item))
                    {
                        addMethod.Invoke(typedList, [item]);
                    }
                }

                MethodInfo fromResult = SecurityGuard.NotNull(typeof(Task).GetMethod(nameof(Task.FromResult))).MakeGenericMethod(listIface);
                return fromResult.Invoke(null, [typedList]);
            }

            return returnType == typeof(Task) ? Task.CompletedTask : null;
        }
    }

    internal class RefreshTokenValidatorDispatchProxy : DispatchProxy
    {
        private PersonaAwareRefreshTokenValidator? _backend;

        public void Configure(PersonaAwareRefreshTokenValidator backend) => _backend = backend;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || _backend is null)
            {
                return null;
            }

            if (string.Equals(targetMethod.Name, "ValidateAsync", StringComparison.Ordinal)
                && args is { Length: >= 1 }
                && args[0] is HttpContext httpContext
                && targetMethod.ReturnType.IsGenericType
                && targetMethod.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                Type resultType = targetMethod.ReturnType.GetGenericArguments()[0];
                MethodInfo typedHelper = SecurityGuard.NotNull(
                    typeof(RefreshTokenValidatorDispatchProxy).GetMethod(nameof(InvokeTypedAsync), BindingFlags.NonPublic | BindingFlags.Static))
                    .MakeGenericMethod(resultType);
                return typedHelper.Invoke(null, [_backend, httpContext]);
            }

            return null;
        }

        private static async Task<TResult?> InvokeTypedAsync<TResult>(
            PersonaAwareRefreshTokenValidator backend,
            HttpContext httpContext)
            where TResult : class
        {
            object? result = await backend.ValidateDynamicAsync(httpContext, typeof(TResult)).ConfigureAwait(false);
            return result as TResult;
        }
    }
}
