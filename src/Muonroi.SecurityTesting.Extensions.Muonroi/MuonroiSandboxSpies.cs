using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Extensions.Muonroi;

/// <summary>
/// Runtime reflection/IL bridge for optional Muonroi ecosystem packages (<c>Muonroi.Logging</c>,
/// <c>Muonroi.Messaging.Abstractions</c>, and <c>Muonroi.BackgroundJobs.Abstractions</c>).
/// <para>
/// GAP 118-1 / 126-1: Keeps <c>Muonroi.SecurityTesting.Extensions.Muonroi</c> free of all Muonroi
/// runtime implementation dependencies (<c>Muonroi.Core</c>, <c>Muonroi.Logging</c>,
/// <c>Muonroi.Mediator</c>, <c>Muonroi.Mapper</c>, <c>Muonroi.Tenancy.Core</c>) so installing the
/// extension package never lifts a target Muonroi app's pinned runtime packages.
/// </para>
/// </summary>
public static class MuonroiDynamicSandboxBridge
{
    private const string MessageRouterOpenName = "Muonroi.Messaging.Abstractions.Contracts.IMessageRouter`1";
    private const string MessageRouterAssemblyName = "Muonroi.Messaging.Abstractions";
    private const string RoutingDecisionTypeName = "Muonroi.Messaging.Abstractions.Contracts.RoutingDecision";
    private const string BackgroundJobSchedulerName = "Muonroi.BackgroundJobs.Abstractions.IBackgroundJobScheduler";
    private const string BackgroundJobAssemblyName = "Muonroi.BackgroundJobs.Abstractions";
    private const string MuonroiLoggingExtensionsName = "Muonroi.Logging.MLogServiceCollectionExtensions";
    private const string MuonroiLoggingAssemblyName = "Muonroi.Logging";
    private const string SystemExecutionContextAccessorInterfaceName = "Muonroi.Core.Abstractions.Context.ISystemExecutionContextAccessor";
    private const string SystemExecutionContextAccessorImplName = "Muonroi.Core.Abstractions.Context.SystemExecutionContextAccessor";

    private static readonly MethodInfo DispatchProxyCreateOpen = typeof(DispatchProxy)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(static m => m.Name == nameof(DispatchProxy.Create) && m.GetGenericArguments().Length == 2);

    private static readonly MethodInfo RecordDynamicRouteOpen = RequireNotNull(
        typeof(MuonroiDynamicSandboxBridge)
            .GetMethod(nameof(RecordDynamicRouteAsync), BindingFlags.Public | BindingFlags.Static));

    private static readonly ConcurrentDictionary<Type, Type?> EmittedOpenRouterSpyCache = new();
    private static readonly object EmitSync = new();
    private static ModuleBuilder? _dynamicModule;
    private static string? _lastEmitError;

    internal static string? LastEmitError => _lastEmitError;

    internal sealed record MuonroiDynamicSandboxBridgeDiagnostic(string Message);

    /// <summary>
    /// Infrastructure hook invoked by dynamically emitted <c>IMessageRouter&lt;TMessage&gt;</c>
    /// sandbox spies to record routed messages into <see cref="SandboxMessageRouterSpy"/>.
    /// </summary>
    /// <typeparam name="TDecision">The host routing decision contract type.</typeparam>
    /// <param name="recorder">Shared singleton message recorder.</param>
    /// <param name="message">The routed message instance.</param>
    /// <param name="routingContext">Optional host routing context carrying <c>TenantId</c> and <c>CorrelationId</c>.</param>
    /// <returns>A completed task carrying the host pass-through routing decision.</returns>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static Task<TDecision?> RecordDynamicRouteAsync<TDecision>(
        SandboxMessageRouterSpy recorder,
        object? message,
        object? routingContext)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        if (message is not null)
        {
            string? tenantId = routingContext?.GetType().GetProperty("TenantId")?.GetValue(routingContext)?.ToString();
            string correlationId = routingContext?.GetType().GetProperty("CorrelationId")?.GetValue(routingContext)?.ToString()
                ?? string.Empty;
            string messageTypeName = message.GetType().FullName ?? message.GetType().Name;
            recorder.Record(new SandboxRoutedMessageRecord(
                messageTypeName,
                message,
                tenantId,
                correlationId,
                DateTimeOffset.UtcNow));
        }

        TDecision? decision = ResolvePassThroughDecision<TDecision>();
        return Task.FromResult(decision);
    }

    /// <summary>
    /// Creates an in-memory <c>IMessageRouter&lt;TMessage&gt;</c> spy instance backed by
    /// <paramref name="recorder"/> when the host has loaded <c>Muonroi.Messaging.Abstractions</c>.
    /// </summary>
    /// <param name="closedRouterInterface">Closed <c>IMessageRouter&lt;TMessage&gt;</c> interface type.</param>
    /// <param name="recorder">Shared singleton message recorder.</param>
    /// <returns>An instance implementing <paramref name="closedRouterInterface"/>.</returns>
    public static object CreateMessageRouterSpy(Type closedRouterInterface, SandboxMessageRouterSpy recorder)
    {
        ArgumentNullException.ThrowIfNull(closedRouterInterface);
        ArgumentNullException.ThrowIfNull(recorder);
        Type openRouterType = closedRouterInterface.GetGenericTypeDefinition();
        Type messageType = closedRouterInterface.GetGenericArguments()[0];
        Type openSpyType = RequireNotNull(GetOrEmitOpenGenericMessageRouterSpyType(openRouterType));
        Type closedSpyType = openSpyType.MakeGenericType(messageType);
        return RequireNotNull(Activator.CreateInstance(closedSpyType, recorder));
    }

    /// <summary>
    /// Creates an in-memory <c>IBackgroundJobScheduler</c> spy instance backed by
    /// <paramref name="recorder"/> when the host has loaded <c>Muonroi.BackgroundJobs.Abstractions</c>.
    /// </summary>
    /// <param name="schedulerInterface">The loaded <c>IBackgroundJobScheduler</c> interface type.</param>
    /// <param name="recorder">Shared singleton background job recorder.</param>
    /// <returns>An instance implementing <paramref name="schedulerInterface"/>.</returns>
    public static object CreateBackgroundJobSchedulerSpy(Type schedulerInterface, SandboxBackgroundJobSpy recorder)
    {
        ArgumentNullException.ThrowIfNull(schedulerInterface);
        ArgumentNullException.ThrowIfNull(recorder);
        object proxy = RequireNotNull(
            DispatchProxyCreateOpen
                .MakeGenericMethod(schedulerInterface, typeof(SandboxBackgroundJobDispatchProxy))
                .Invoke(null, null));
        ((SandboxBackgroundJobDispatchProxy)proxy).Configure(recorder);
        return proxy;
    }

    internal static void TryEnsureSystemExecutionContextAccessor(IServiceCollection services)
    {
        Type? ifaceType = ResolveLoadedType(SystemExecutionContextAccessorInterfaceName);
        Type? implType = ResolveLoadedType(SystemExecutionContextAccessorImplName);
        if (ifaceType is null || implType is null || !ifaceType.IsAssignableFrom(implType))
        {
            return;
        }

        services.TryAddSingleton(ifaceType, implType);
    }

    internal static void TryAddSynchronousMuonroiLogging(IServiceCollection services)
    {
        Type? loggingExtensions = ResolveLoadedType(MuonroiLoggingExtensionsName, MuonroiLoggingAssemblyName);
        if (loggingExtensions is null)
        {
            return;
        }

        MethodInfo? addMethod = loggingExtensions
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(static m =>
                string.Equals(m.Name, "AddMuonroiLogging", StringComparison.Ordinal)
                && m.GetParameters() is { Length: >= 2 } parameters
                && parameters[0].ParameterType == typeof(ILoggingBuilder)
                && parameters[1].ParameterType == typeof(bool));
        if (addMethod is null)
        {
            return;
        }

        services.AddLogging(logging =>
        {
            ParameterInfo[] parameters = addMethod.GetParameters();
            object?[] invokeArgs = new object?[parameters.Length];
            invokeArgs[0] = logging;
            invokeArgs[1] = false;
            for (int i = 2; i < parameters.Length; i++)
            {
                invokeArgs[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
            }

            try
            {
                _ = addMethod.Invoke(null, invokeArgs);
            }
            catch (Exception ex)
            {
                _ = ex;
                logging.Services.AddSingleton(new MuonroiDynamicSandboxBridgeDiagnostic(
                    $"Could not invoke AddMuonroiLogging(useAsyncQueue: false): {ex.Message}"));
            }
        });
    }

    internal static void TryWireMessageRouterSpy(IServiceCollection services, SandboxMessageRouterSpy messageSpy)
    {
        Type? openRouterType = ResolveLoadedType(MessageRouterOpenName, MessageRouterAssemblyName);
        if (openRouterType is null)
        {
            return;
        }

        for (int i = services.Count - 1; i >= 0; i--)
        {
            Type st = services[i].ServiceType;
            if ((st.IsGenericTypeDefinition && st == openRouterType)
                || (st.IsGenericType && st.GetGenericTypeDefinition() == openRouterType))
            {
                services.RemoveAt(i);
            }
        }

        Type? openSpyType = GetOrEmitOpenGenericMessageRouterSpyType(openRouterType);
        if (openSpyType is not null)
        {
            services.AddSingleton(openRouterType, openSpyType);
        }
    }

    internal static void TryWireBackgroundJobSpy(IServiceCollection services, SandboxBackgroundJobSpy jobSpy)
    {
        Type? schedulerType = ResolveLoadedType(BackgroundJobSchedulerName, BackgroundJobAssemblyName);
        if (schedulerType is null)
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

        services.AddSingleton(schedulerType, CreateBackgroundJobSchedulerSpy(schedulerType, jobSpy));
    }

    private static TDecision? ResolvePassThroughDecision<TDecision>()
    {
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

        return default;
    }

    private static Type? GetOrEmitOpenGenericMessageRouterSpyType(Type openRouterType) =>
        EmittedOpenRouterSpyCache.GetOrAdd(openRouterType, EmitOpenGenericMessageRouterSpyType);

    private static Type? EmitOpenGenericMessageRouterSpyType(Type openRouterType)
    {
        try
        {
            lock (EmitSync)
            {
                _dynamicModule ??= AssemblyBuilder
                    .DefineDynamicAssembly(
                        new AssemblyName("Muonroi.SecurityTesting.Extensions.Muonroi.DynamicSpies"),
                        AssemblyBuilderAccess.Run)
                    .DefineDynamicModule("DynamicSpies");

                string uniqueName = $"Muonroi.SecurityTesting.Sandbox.SandboxMessageRouterSpy_{Guid.NewGuid():N}`1";
                TypeBuilder tb = _dynamicModule.DefineType(
                    uniqueName,
                    TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);

                GenericTypeParameterBuilder[] genParams = tb.DefineGenericParameters("TMessage");
                GenericTypeParameterBuilder tMessage = genParams[0];
                Type openArg = openRouterType.GetGenericArguments()[0];
                tMessage.SetGenericParameterAttributes(openArg.GenericParameterAttributes);

                Type closedIface = openRouterType.MakeGenericType(tMessage);
                tb.AddInterfaceImplementation(closedIface);

                FieldBuilder recorderField = tb.DefineField(
                    "_recorder",
                    typeof(SandboxMessageRouterSpy),
                    FieldAttributes.Private | FieldAttributes.InitOnly);

                ConstructorBuilder ctor = tb.DefineConstructor(
                    MethodAttributes.Public,
                    CallingConventions.Standard,
                    [typeof(SandboxMessageRouterSpy)]);
                ILGenerator ctorIl = ctor.GetILGenerator();
                ConstructorInfo objCtor = RequireNotNull(typeof(object).GetConstructor(Type.EmptyTypes));
                ctorIl.Emit(OpCodes.Ldarg_0);
                ctorIl.Emit(OpCodes.Call, objCtor);
                ctorIl.Emit(OpCodes.Ldarg_0);
                ctorIl.Emit(OpCodes.Ldarg_1);
                ctorIl.Emit(OpCodes.Stfld, recorderField);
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
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ret);
                    }
                    else if (string.Equals(ifaceMethod.Name, "get_Code", StringComparison.Ordinal) && returnType == typeof(string))
                    {
                        il.Emit(OpCodes.Ldstr, "Muonroi.SecurityTesting.SandboxMessageRouterSpy");
                        il.Emit(OpCodes.Ret);
                    }
                    else if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
                    {
                        Type decisionType = returnType.GetGenericArguments()[0];
                        MethodInfo closedRecordMethod = RecordDynamicRouteOpen.MakeGenericMethod(decisionType);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, recorderField);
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

                        il.Emit(OpCodes.Call, closedRecordMethod);
                        il.Emit(OpCodes.Ret);
                    }
                    else if (returnType == typeof(Task))
                    {
                        PropertyInfo completedTaskProp = RequireNotNull(typeof(Task).GetProperty(nameof(Task.CompletedTask)));
                        il.Emit(OpCodes.Call, RequireNotNull(completedTaskProp.GetGetMethod()));
                        il.Emit(OpCodes.Ret);
                    }
                    else if (returnType == typeof(void))
                    {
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
            _lastEmitError = $"Could not emit open-generic sandbox router spy for '{openRouterType.FullName}': {ex.Message}";
            return null;
        }
    }

    private static T RequireNotNull<T>(T? value) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        return value;
    }

    private static Type? ResolveLoadedType(string fullTypeName, string? optionalAssemblyName = null)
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

        if (!string.IsNullOrWhiteSpace(optionalAssemblyName))
        {
            return Type.GetType($"{fullTypeName}, {optionalAssemblyName}", throwOnError: false);
        }

        return null;
    }

    internal class SandboxBackgroundJobDispatchProxy : DispatchProxy
    {
        private static readonly MethodInfo RecorderEnqueueOpen = RequireNotNull(
            typeof(SandboxBackgroundJobSpy).GetMethod(nameof(SandboxBackgroundJobSpy.Enqueue), BindingFlags.Public | BindingFlags.Instance));

        private static readonly MethodInfo RecorderScheduleOpen = RequireNotNull(
            typeof(SandboxBackgroundJobSpy).GetMethod(nameof(SandboxBackgroundJobSpy.Schedule), BindingFlags.Public | BindingFlags.Instance));

        private static readonly MethodInfo RecorderAddOrUpdateRecurringOpen = RequireNotNull(
            typeof(SandboxBackgroundJobSpy).GetMethod(nameof(SandboxBackgroundJobSpy.AddOrUpdateRecurring), BindingFlags.Public | BindingFlags.Instance));

        private SandboxBackgroundJobSpy? _recorder;

        public void Configure(SandboxBackgroundJobSpy recorder) => _recorder = recorder;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || _recorder is null)
            {
                return null;
            }

            string name = targetMethod.Name;
            Type? jobType = targetMethod.IsGenericMethod ? targetMethod.GetGenericArguments().FirstOrDefault() : null;

            if (string.Equals(name, "Enqueue", StringComparison.Ordinal) && jobType is not null && args is { Length: >= 1 } && args[0] is LambdaExpression enqueueExpr)
            {
                return RecorderEnqueueOpen.MakeGenericMethod(jobType).Invoke(_recorder, [enqueueExpr]);
            }

            if (string.Equals(name, "Schedule", StringComparison.Ordinal) && jobType is not null && args is { Length: >= 2 } && args[0] is LambdaExpression schedExpr && args[1] is DateTimeOffset enqueueAt)
            {
                return RecorderScheduleOpen.MakeGenericMethod(jobType).Invoke(_recorder, [schedExpr, enqueueAt]);
            }

            if (string.Equals(name, "AddOrUpdateRecurring", StringComparison.Ordinal) && jobType is not null && args is { Length: >= 3 } && args[1] is LambdaExpression recExpr)
            {
                string recId = args[0]?.ToString() ?? "recurring";
                string cron = args[2]?.ToString() ?? "* * * * *";
                _ = RecorderAddOrUpdateRecurringOpen.MakeGenericMethod(jobType).Invoke(_recorder, [recId, recExpr, cron]);
                return null;
            }

            if (string.Equals(name, "RemoveRecurring", StringComparison.Ordinal) && args is { Length: >= 1 } && args[0] is string rmId)
            {
                _recorder.RemoveRecurring(rmId);
                return null;
            }

            return targetMethod.ReturnType == typeof(string) ? $"sandbox-job:{Guid.NewGuid():N}" : null;
        }
    }
}
