using System.Linq.Expressions;
using System.Reflection.Emit;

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

    private static readonly MethodInfo DispatchProxyCreateOpen = typeof(DispatchProxy)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(static m => m.Name == nameof(DispatchProxy.Create) && m.GetGenericArguments().Length == 2);

    private static readonly MethodInfo RecordDynamicRouteOpen = MGuard.NotNull(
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

        Type? openRouterType = ResolveLoadedType(MessageRouterOpenName);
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
        Type? outboxStoreType = ResolveLoadedType(EventOutboxStoreName);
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

        Type? schedulerType = ResolveLoadedType(BackgroundJobSchedulerName);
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

    internal static async Task TryRunAuxiliaryGovernanceExportAsync(
        object? explicitService,
        IServiceProvider? serviceProvider,
        IMLog? logger,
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

    internal static object CreateMessageRouterProxy(
        Type closedRouterInterface,
        InMemoryMessageRouterSpy rootSpy,
        IMLog? logger = null)
    {
        MGuard.NotNull(closedRouterInterface);
        MGuard.NotNull(rootSpy);
        Type openRouterType = closedRouterInterface.GetGenericTypeDefinition();
        Type messageType = closedRouterInterface.GetGenericArguments()[0];
        Type openSpyType = MGuard.NotNull(GetOrEmitOpenGenericMessageRouterSpyType(openRouterType, logger));
        Type closedSpyType = openSpyType.MakeGenericType(messageType);
        return MGuard.NotNull(Activator.CreateInstance(closedSpyType, rootSpy));
    }

    internal static object CreateEventOutboxProxy(Type outboxInterface, InMemoryMessageRouterSpy rootSpy, object? innerStore)
    {
        object proxy = MGuard.NotNull(
            DispatchProxyCreateOpen
                .MakeGenericMethod(outboxInterface, typeof(EventOutboxDispatchProxy))
                .Invoke(null, null));
        ((EventOutboxDispatchProxy)proxy).Configure(rootSpy, innerStore);
        return proxy;
    }

    internal static object CreateBackgroundJobProxy(Type schedulerInterface, InMemoryBackgroundJobSpy jobSpy)
    {
        object proxy = MGuard.NotNull(
            DispatchProxyCreateOpen
                .MakeGenericMethod(schedulerInterface, typeof(BackgroundJobDispatchProxy))
                .Invoke(null, null));
        ((BackgroundJobDispatchProxy)proxy).Configure(jobSpy);
        return proxy;
    }

    internal static TDecision? ResolvePassThroughDecision<TDecision>(IMLog? logger = null)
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

    private static Type? GetOrEmitOpenGenericMessageRouterSpyType(Type openRouterType, IMLog? logger = null) =>
        EmittedOpenRouterSpyCache.GetOrAdd(openRouterType, t => EmitOpenGenericMessageRouterSpyType(t, logger));

    private static Type? EmitOpenGenericMessageRouterSpyType(Type openRouterType, IMLog? logger)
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
                ConstructorInfo objCtor = MGuard.NotNull(typeof(object).GetConstructor(Type.EmptyTypes));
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
                        PropertyInfo completedTaskProp = MGuard.NotNull(typeof(Task).GetProperty(nameof(Task.CompletedTask)));
                        il.Emit(OpCodes.Call, MGuard.NotNull(completedTaskProp.GetGetMethod()));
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

    private static Type? ResolveLoadedType(string fullTypeName)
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
        private static readonly MethodInfo SpyEnqueueOpen = MGuard.NotNull(
            typeof(InMemoryBackgroundJobSpy).GetMethod(nameof(InMemoryBackgroundJobSpy.Enqueue), BindingFlags.Public | BindingFlags.Instance));

        private static readonly MethodInfo SpyScheduleOpen = MGuard.NotNull(
            typeof(InMemoryBackgroundJobSpy).GetMethod(nameof(InMemoryBackgroundJobSpy.Schedule), BindingFlags.Public | BindingFlags.Instance));

        private static readonly MethodInfo SpyAddOrUpdateRecurringOpen = MGuard.NotNull(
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
}
