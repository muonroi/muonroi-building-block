using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Deep runtime simulation module auditing inbound event/queue consumers and domain event handlers
/// (<c>INotificationHandler&lt;T&gt;</c>, MassTransit <c>IConsumer&lt;T&gt;</c>, <c>IMessageHandler&lt;T&gt;</c>,
/// <c>IIntegrationEventHandler&lt;T&gt;</c>, and Kafka/Event handlers) in an ambient-free DI scope with zero
/// third-party package dependencies. Detects poison-pill crashes, second-order SQL taint, and tenant isolation
/// violations (<c>MSEC311</c> / <c>MSEC105</c>) plus missing idempotency on duplicate redelivery (<c>MSEC312</c>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class EventConsumerSecuritySimulationModule : ISecurityDeepSimulationModule
{
    private const string EventTaintCanary = "__MUONROI_TAINT_event__?__msec_inj=1";

    private static readonly string[] ConsumerInterfaceNames =
    [
        "INotificationHandler`1",
        "IConsumer`1",
        "IMessageHandler`1",
        "IIntegrationEventHandler`1",
        "IEventHandler`1",
        "IDomainEventHandler`1"
    ];

    private static readonly string[] ExcludedNamespacePrefixes =
    [
        "System.",
        "Microsoft.",
        "Muonroi.SecurityTesting",
        "Muonroi.Logging",
        "Muonroi.Governance",
        "Muonroi.Mediator",
        "Muonroi.Messaging",
        "MediatR.",
        "MassTransit.",
        "Swashbuckle.",
        "Npgsql.",
        "Grpc."
    ];

    private static readonly string[] ConsumerMethodNames =
    [
        "Handle",
        "HandleAsync",
        "Consume",
        "ConsumeAsync",
        "ProcessAsync",
        "OnMessageAsync"
    ];

    private readonly MuonroiSecurityTestOptions _options;
    private readonly ILogger<EventConsumerSecuritySimulationModule> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="EventConsumerSecuritySimulationModule"/> class.
    /// </summary>
    public EventConsumerSecuritySimulationModule(
        MuonroiSecurityTestOptions? options = null,
        ILogger<EventConsumerSecuritySimulationModule>? logger = null)
    {
        _options = options ?? new MuonroiSecurityTestOptions();
        _logger = logger ?? NullLogger<EventConsumerSecuritySimulationModule>.Instance;
    }

    /// <inheritdoc />
    public string Name => "EventConsumerSecuritySimulationModule";

    /// <inheritdoc />
    public async Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!_options.EnableEventConsumerSimulation)
        {
            return new SecurityDeepSimulationModuleResult();
        }

        List<DiscoveredEventConsumer> consumers = DiscoverConsumers(context.HostContext);
        if (consumers.Count == 0)
        {
            return new SecurityDeepSimulationModuleResult();
        }

        _logger.LogInformation(
            "[EventConsumerSecuritySimulationModule] Discovered {Count} inbound event/queue consumer(s) to audit.",
            consumers.Count);

        HashSet<string> multiTenantTables = ScopedEfSqlAuditListener.DiscoverMultiTenantTableNames(context.HostContext.Services);
        using ScopedEfSqlAuditListener sqlListener = new();

        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        foreach (DiscoveredEventConsumer consumer in consumers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string endpointId = $"EVENT {consumer.ImplementationType.Name}<{consumer.EventType.Name}>";

            // 1. MSEC311 — Poison-Pill & Taint Resilience in Ambient-Free Scope (No HttpContext)
            probesExecuted++;
            object? poisonPayload = SynthesizeEventInstance(consumer.EventType, PayloadKind.PoisonPill, tenantId: string.Empty, fixedId: Guid.Empty);
            if (poisonPayload is not null)
            {
                ConsumerRunResult poisonResult = await InvokeConsumerSafelyAsync(
                        context.HostContext,
                        consumer,
                        poisonPayload,
                        fixedMessageId: Guid.NewGuid(),
                        sqlListener,
                        cancellationToken)
                    .ConfigureAwait(false);

                // Check for raw SQL taint inside consumer execution (MSEC105)
                ObservedSqlCommand? taintedSql = poisonResult.SqlCommands.FirstOrDefault(
                    static cmd => cmd.CommandText.Contains(EventTaintCanary, StringComparison.Ordinal));
                if (taintedSql is not null)
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC105,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A05:2025",
                        CweId = "CWE-89",
                        EndpointId = endpointId,
                        LocationType = consumer.ImplementationType.FullName,
                        LocationMember = consumer.InvokeMethod.Name,
                        IsRuntimeFinding = true,
                        Message = $"Event consumer '{consumer.ImplementationType.Name}' interpolated untrusted event payload into raw SQL command on table '{taintedSql.TableName}'.",
                        Evidence = $"Probe=PoisonPillSqlTaint; EventType={consumer.EventType.FullName}; Sql={Truncate(taintedSql.CommandText, 240)}"
                    });
                }

                if (poisonResult.UnhandledException is not null
                    && IsUnhandledPoisonPillCrash(poisonResult.UnhandledException)
                    && !poisonResult.TriggeredDownstreamHttpInSandbox)
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC311,
                        Severity = MSecuritySeverity.High,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A10:2025",
                        CweId = "CWE-755",
                        EndpointId = endpointId,
                        LocationType = consumer.ImplementationType.FullName,
                        LocationMember = consumer.InvokeMethod.Name,
                        IsRuntimeFinding = true,
                        Message = $"Event consumer '{consumer.ImplementationType.Name}' threw unhandled {poisonResult.UnhandledException.GetType().Name} on poison-pill/empty event payload (risks Kafka/RabbitMQ partition stall or DLQ storm).",
                        Evidence = $"Probe=PoisonPill; EventType={consumer.EventType.FullName}; Exception={poisonResult.UnhandledException.GetType().FullName}: {Truncate(poisonResult.UnhandledException.Message, 220)}"
                    });
                }
            }

            // 2. MSEC311 (Tenant Isolation) & MSEC312 (Idempotency / Duplicate Redelivery)
            Guid deterministicEventId = Guid.NewGuid();
            object? validPayload = SynthesizeEventInstance(consumer.EventType, PayloadKind.ValidSample, tenantId: context.TenantBId, fixedId: deterministicEventId);
            if (validPayload is null)
            {
                continue;
            }

            probesExecuted++;
            ConsumerRunResult delivery1 = await InvokeConsumerSafelyAsync(
                    context.HostContext,
                    consumer,
                    validPayload,
                    deterministicEventId,
                    sqlListener,
                    cancellationToken)
                .ConfigureAwait(false);

            // Check ambient-free HttpContext / null crash on valid event
            if (delivery1.UnhandledException is not null
                && IsUnhandledPoisonPillCrash(delivery1.UnhandledException)
                && !delivery1.TriggeredDownstreamHttpInSandbox
                && !findings.Any(f => string.Equals(f.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase) && f.RuleId == MSecurityRuleIds.MSEC311))
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC311,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A10:2025",
                    CweId = "CWE-755",
                    EndpointId = endpointId,
                    LocationType = consumer.ImplementationType.FullName,
                    LocationMember = consumer.InvokeMethod.Name,
                    IsRuntimeFinding = true,
                    Message = $"Event consumer '{consumer.ImplementationType.Name}' threw unhandled {delivery1.UnhandledException.GetType().Name} in an ambient-free worker scope (no HttpContext).",
                    Evidence = $"Probe=AmbientFreeValidEvent; EventType={consumer.EventType.FullName}; Exception={delivery1.UnhandledException.GetType().FullName}: {Truncate(delivery1.UnhandledException.Message, 220)}"
                });
            }

            // Check unscoped cross-tenant UPDATE/DELETE on multi-tenant tables in ambient-free scope
            ObservedSqlCommand? unscopedTenantMutation = delivery1.SqlCommands.FirstOrDefault(cmd =>
                (string.Equals(cmd.Operation, "UPDATE", StringComparison.Ordinal)
                 || string.Equals(cmd.Operation, "DELETE", StringComparison.Ordinal))
                && !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(cmd.TableName)
                && multiTenantTables.Contains(cmd.TableName)
                && !cmd.HasTenantPredicate);

            if (unscopedTenantMutation is not null)
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC311,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API1:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-284",
                    EndpointId = endpointId,
                    LocationType = consumer.ImplementationType.FullName,
                    LocationMember = consumer.InvokeMethod.Name,
                    IsRuntimeFinding = true,
                    Message = $"Event consumer '{consumer.ImplementationType.Name}' executed {unscopedTenantMutation.Operation} on multi-tenant table '{unscopedTenantMutation.TableName}' without a TenantId predicate in an ambient-free scope.",
                    Evidence = $"Probe=TenantIsolation; EventType={consumer.EventType.FullName}; Table={unscopedTenantMutation.TableName}; Sql={Truncate(unscopedTenantMutation.CommandText, 220)}"
                });
            }

            // 3. MSEC312 — Replay / Duplicate Delivery Idempotency Verification
            List<string> firstBusinessInserts = delivery1.SqlCommands
                .Where(static cmd => string.Equals(cmd.Operation, "INSERT", StringComparison.Ordinal)
                    && !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(cmd.TableName))
                .Select(static cmd => cmd.TableName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (delivery1.UnhandledException is null && firstBusinessInserts.Count > 0)
            {
                probesExecuted++;
                ConsumerRunResult delivery2 = await InvokeConsumerSafelyAsync(
                        context.HostContext,
                        consumer,
                        validPayload,
                        deterministicEventId,
                        sqlListener,
                        cancellationToken)
                    .ConfigureAwait(false);

                List<string> duplicateBusinessInserts = delivery2.SqlCommands
                    .Where(cmd => string.Equals(cmd.Operation, "INSERT", StringComparison.Ordinal)
                        && !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(cmd.TableName)
                        && firstBusinessInserts.Contains(cmd.TableName, StringComparer.OrdinalIgnoreCase))
                    .Select(static cmd => cmd.TableName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (delivery2.UnhandledException is null && duplicateBusinessInserts.Count > 0)
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC312,
                        Severity = MSecuritySeverity.High,
                        OwaspApiCategory = "API10:2023",
                        OwaspTop10Category = "A04:2025",
                        CweId = "CWE-841",
                        EndpointId = endpointId,
                        LocationType = consumer.ImplementationType.FullName,
                        LocationMember = consumer.InvokeMethod.Name,
                        IsRuntimeFinding = true,
                        Message = $"Event consumer '{consumer.ImplementationType.Name}' is NOT idempotent: redelivering the exact same event (EventId={deterministicEventId:D}) executed duplicate INSERT mutation(s) into [{string.Join(", ", duplicateBusinessInserts)}].",
                        Evidence = $"Probe=DuplicateRedelivery; EventId={deterministicEventId:D}; EventType={consumer.EventType.FullName}; FirstDeliveryInserts={firstBusinessInserts.Count}; SecondDeliveryInserts={duplicateBusinessInserts.Count}; Tables={string.Join(",", duplicateBusinessInserts)}"
                    });
                }
            }
        }

        return new SecurityDeepSimulationModuleResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted
        };
    }

    private static List<DiscoveredEventConsumer> DiscoverConsumers(ISecurityTestHostContext hostContext)
    {
        List<DiscoveredEventConsumer> discovered = [];
        HashSet<string> seenKeys = new(StringComparer.OrdinalIgnoreCase);

        if (!hostContext.Properties.TryGetValue(DiContainerIntegrityAuditor.ServiceDescriptorsPropertyKey, out object? rawDescriptors)
            || rawDescriptors is not IEnumerable<ServiceDescriptor> descriptors)
        {
            return discovered;
        }

        foreach (ServiceDescriptor desc in descriptors)
        {
            if (desc.IsKeyedService || desc.ServiceType.IsGenericTypeDefinition)
            {
                continue;
            }

            Type? implType = desc.ImplementationType ?? desc.ImplementationInstance?.GetType();
            if (implType is null || implType.IsAbstract || implType.IsInterface || implType.IsGenericTypeDefinition)
            {
                continue;
            }

            if (IsExcludedFrameworkType(implType))
            {
                continue;
            }

            // Pattern 1: Registered via known generic consumer interface (INotificationHandler<T>, IConsumer<T>, etc.)
            if (desc.ServiceType.IsGenericType
                && ConsumerInterfaceNames.Contains(desc.ServiceType.GetGenericTypeDefinition().Name, StringComparer.Ordinal))
            {
                Type eventType = desc.ServiceType.GetGenericArguments()[0];
                MethodInfo? method = FindConsumerInvokeMethod(implType, desc.ServiceType, eventType, out bool isConsumeContext);
                if (method is not null)
                {
                    string key = $"{implType.FullName}|{eventType.FullName}";
                    if (seenKeys.Add(key))
                    {
                        discovered.Add(new DiscoveredEventConsumer(
                            ServiceType: desc.ServiceType,
                            ImplementationType: implType,
                            EventType: eventType,
                            InvokeMethod: method,
                            UsesMassTransitConsumeContext: isConsumeContext));
                    }
                }

                continue;
            }

            // Pattern 2: Concrete/self-registered consumer class implementing a known generic consumer interface
            foreach (Type iface in implType.GetInterfaces())
            {
                if (!iface.IsGenericType
                    || !ConsumerInterfaceNames.Contains(iface.GetGenericTypeDefinition().Name, StringComparer.Ordinal))
                {
                    continue;
                }

                Type eventType = iface.GetGenericArguments()[0];
                MethodInfo? method = FindConsumerInvokeMethod(implType, iface, eventType, out bool isConsumeContext);
                if (method is not null)
                {
                    string key = $"{implType.FullName}|{eventType.FullName}|{method.Name}";
                    if (seenKeys.Add(key))
                    {
                        discovered.Add(new DiscoveredEventConsumer(
                            ServiceType: desc.ServiceType,
                            ImplementationType: implType,
                            EventType: eventType,
                            InvokeMethod: method,
                            UsesMassTransitConsumeContext: isConsumeContext));
                    }
                }
            }

            // Pattern 3: Attribute-decorated event/topic subscriber methods (DotNetCore.CAP [CapSubscribe],
            // Dapr [Topic], Kafka/EventBus [EventSubscribe], etc.) on DI-registered services.
            foreach (MethodInfo method in implType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (method.IsSpecialName || method.IsGenericMethod)
                {
                    continue;
                }

                bool hasSubscribeAttribute = method
                    .GetCustomAttributes(inherit: true)
                    .Any(static attr =>
                    {
                        string attrName = attr.GetType().Name;
                        return attrName.Contains("Subscribe", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(attrName, "TopicAttribute", StringComparison.OrdinalIgnoreCase);
                    });

                if (!hasSubscribeAttribute)
                {
                    continue;
                }

                ParameterInfo[] ps = method.GetParameters();
                if (ps.Length is < 1 or > 2)
                {
                    continue;
                }

                if (ps.Length == 2 && ps[1].ParameterType != typeof(CancellationToken))
                {
                    continue;
                }

                Type eventType = ps[0].ParameterType;
                if (eventType.IsPrimitive || eventType == typeof(string) || eventType == typeof(CancellationToken))
                {
                    continue;
                }

                string key = $"{implType.FullName}|{eventType.FullName}|{method.Name}";
                if (seenKeys.Add(key))
                {
                    discovered.Add(new DiscoveredEventConsumer(
                        ServiceType: desc.ServiceType,
                        ImplementationType: implType,
                        EventType: eventType,
                        InvokeMethod: method,
                        UsesMassTransitConsumeContext: false));
                }
            }
        }

        return discovered;
    }

    private static MethodInfo? FindConsumerInvokeMethod(
        Type implType,
        Type consumerInterface,
        Type eventType,
        out bool usesConsumeContext)
    {
        usesConsumeContext = false;

        if (string.Equals(consumerInterface.GetGenericTypeDefinition().Name, "IConsumer`1", StringComparison.Ordinal))
        {
            MethodInfo? consumeMethod = implType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m =>
                    string.Equals(m.Name, "Consume", StringComparison.Ordinal)
                    && m.GetParameters().Length == 1
                    && m.GetParameters()[0].ParameterType.IsInterface
                    && m.GetParameters()[0].ParameterType.Name.StartsWith("ConsumeContext", StringComparison.Ordinal));

            if (consumeMethod is not null)
            {
                usesConsumeContext = true;
                return consumeMethod;
            }
        }

        foreach (string methodName in ConsumerMethodNames)
        {
            MethodInfo? candidate = implType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m =>
                {
                    if (!string.Equals(m.Name, methodName, StringComparison.Ordinal))
                    {
                        return false;
                    }

                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 1)
                    {
                        return ps[0].ParameterType.IsAssignableFrom(eventType);
                    }

                    if (ps.Length == 2)
                    {
                        return ps[0].ParameterType.IsAssignableFrom(eventType)
                            && ps[1].ParameterType == typeof(CancellationToken);
                    }

                    return false;
                });

            if (candidate is not null)
            {
                return candidate;
            }
        }

        return null;
    }

    private static async Task<ConsumerRunResult> InvokeConsumerSafelyAsync(
        ISecurityTestHostContext hostContext,
        DiscoveredEventConsumer consumer,
        object eventPayload,
        Guid fixedMessageId,
        ScopedEfSqlAuditListener sqlListener,
        CancellationToken cancellationToken)
    {
        int outboundBefore = ScopedEfSqlAuditListener.GetOutboundHttpSnapshotCount(hostContext);
        List<ObservedSqlCommand> capturedSql = [];
        Exception? unhandled = null;

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

        using IServiceScope scope = hostContext.Services.CreateScope();
        object? instance = ResolveConsumerInstance(scope.ServiceProvider, consumer);
        if (instance is null)
        {
            return new ConsumerRunResult([], null, false);
        }

        using (sqlListener.BeginCapture(out capturedSql))
        {
            try
            {
                object?[] args = BuildInvokeArguments(consumer, eventPayload, fixedMessageId, timeoutCts.Token);
                object? returnVal = consumer.InvokeMethod.Invoke(instance, args);

                if (returnVal is Task task)
                {
                    await task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                else if (returnVal is ValueTask valueTask)
                {
                    await valueTask.AsTask().WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                unhandled = tie.InnerException;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Bounded timeout — not a poison-pill crash
            }
            catch (Exception ex)
            {
                unhandled = ex;
            }
        }

        int outboundAfter = ScopedEfSqlAuditListener.GetOutboundHttpSnapshotCount(hostContext);
        return new ConsumerRunResult(capturedSql, unhandled, outboundAfter > outboundBefore);
    }

    private static object? ResolveConsumerInstance(IServiceProvider scopedServices, DiscoveredEventConsumer consumer)
    {
        try
        {
            IEnumerable<object?> resolvedAll = scopedServices.GetServices(consumer.ServiceType);
            object? exact = resolvedAll.FirstOrDefault(s => s is not null && s.GetType() == consumer.ImplementationType);
            if (exact is not null)
            {
                return exact;
            }

            object? direct = scopedServices.GetService(consumer.ImplementationType);
            if (direct is not null)
            {
                return direct;
            }

            return ActivatorUtilities.CreateInstance(scopedServices, consumer.ImplementationType);
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[EventConsumerSecuritySimulationModule] Could not resolve consumer '{Type}': {Message}",
                consumer.ImplementationType.FullName,
                ex.Message);
            return null;
        }
    }

    private static object?[] BuildInvokeArguments(
        DiscoveredEventConsumer consumer,
        object eventPayload,
        Guid fixedMessageId,
        CancellationToken ct)
    {
        ParameterInfo[] parameters = consumer.InvokeMethod.GetParameters();
        if (consumer.UsesMassTransitConsumeContext && parameters.Length == 1)
        {
            object consumeContext = FakeConsumeContextProxy.Create(
                parameters[0].ParameterType,
                eventPayload,
                fixedMessageId,
                ct);
            return [consumeContext];
        }

        if (parameters.Length == 1)
        {
            return [eventPayload];
        }

        if (parameters.Length == 2 && parameters[1].ParameterType == typeof(CancellationToken))
        {
            return [eventPayload, ct];
        }

        return [eventPayload];
    }

    private static object? SynthesizeEventInstance(
        Type eventType,
        PayloadKind kind,
        string tenantId,
        Guid fixedId)
    {
        if (eventType.IsAbstract || eventType.IsInterface)
        {
            return null;
        }

        try
        {
            object? instance = null;
            ConstructorInfo? parameterless = eventType.GetConstructor(Type.EmptyTypes);
            if (parameterless is not null)
            {
                instance = parameterless.Invoke(null);
            }
            else
            {
                ConstructorInfo? shortestCtor = eventType
                    .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                    .OrderBy(static c => c.GetParameters().Length)
                    .FirstOrDefault();

                if (shortestCtor is null)
                {
                    return null;
                }

                ParameterInfo[] ctorParams = shortestCtor.GetParameters();
                object?[] ctorArgs = new object?[ctorParams.Length];
                for (int i = 0; i < ctorParams.Length; i++)
                {
                    ctorArgs[i] = SynthesizeValue(ctorParams[i].Name ?? string.Empty, ctorParams[i].ParameterType, kind, tenantId, fixedId);
                }

                instance = shortestCtor.Invoke(ctorArgs);
            }

            if (instance is null)
            {
                return null;
            }

            foreach (PropertyInfo prop in eventType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanWrite || prop.SetMethod?.IsPublic != true || prop.GetIndexParameters().Length > 0)
                {
                    continue;
                }

                try
                {
                    object? val = SynthesizeValue(prop.Name, prop.PropertyType, kind, tenantId, fixedId);
                    if (val is not null || !prop.PropertyType.IsValueType || Nullable.GetUnderlyingType(prop.PropertyType) is not null)
                    {
                        prop.SetValue(instance, val);
                    }
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[EventConsumerSecuritySimulationModule] Skipped property '{Prop}' on '{Type}': {Message}",
                        prop.Name,
                        eventType.Name,
                        ex.Message);
                }
            }

            return instance;
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[EventConsumerSecuritySimulationModule] Could not synthesize event '{Type}': {Message}",
                eventType.FullName,
                ex.Message);
            return null;
        }
    }

    private static object? SynthesizeValue(string name, Type targetType, PayloadKind kind, string tenantId, Guid fixedId)
    {
        Type effectiveType = Nullable.GetUnderlyingType(targetType) ?? targetType;

        if (effectiveType == typeof(string))
        {
            if (kind == PayloadKind.PoisonPill)
            {
                if (name.Contains("Id", StringComparison.OrdinalIgnoreCase))
                {
                    return string.Empty;
                }

                return EventTaintCanary;
            }

            if (name.Contains("Tenant", StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(tenantId) ? "tenant-b" : tenantId;
            }

            if (name.Contains("Email", StringComparison.OrdinalIgnoreCase))
            {
                return "probe@example.com";
            }

            if (name.Contains("EventId", StringComparison.OrdinalIgnoreCase)
                || name.Contains("MessageId", StringComparison.OrdinalIgnoreCase)
                || name.Contains("CorrelationId", StringComparison.OrdinalIgnoreCase))
            {
                return fixedId.ToString("D");
            }

            return "probe-event-value";
        }

        if (effectiveType == typeof(Guid))
        {
            return kind == PayloadKind.PoisonPill ? Guid.Empty : fixedId;
        }

        if (effectiveType == typeof(int))
        {
            return kind == PayloadKind.PoisonPill ? -2 : 1;
        }

        if (effectiveType == typeof(long))
        {
            return kind == PayloadKind.PoisonPill ? -2L : 1L;
        }

        if (effectiveType == typeof(decimal))
        {
            return kind == PayloadKind.PoisonPill ? -1m : 10.0m;
        }

        if (effectiveType == typeof(double))
        {
            return kind == PayloadKind.PoisonPill ? -1.0 : 10.0;
        }

        if (effectiveType == typeof(bool))
        {
            return true;
        }

        if (effectiveType == typeof(DateTime))
        {
            return DateTime.UtcNow;
        }

        if (effectiveType == typeof(DateTimeOffset))
        {
            return DateTimeOffset.UtcNow;
        }

        if (effectiveType.IsEnum)
        {
            Array values = Enum.GetValues(effectiveType);
            return values.Length > 0 ? values.GetValue(0) : Activator.CreateInstance(effectiveType);
        }

        return targetType.IsValueType ? Activator.CreateInstance(targetType) : null;
    }

    private static bool IsUnhandledPoisonPillCrash(Exception ex)
    {
        return ex is NullReferenceException
            or IndexOutOfRangeException
            or FormatException
            or DivideByZeroException
            or KeyNotFoundException
            or InvalidCastException;
    }

    private static bool IsExcludedFrameworkType(Type type)
    {
        string fullName = type.FullName ?? type.Name;
        if (fullName.StartsWith("Muonroi.SecurityTesting.Tests.", StringComparison.Ordinal)
            || fullName.StartsWith("Muonroi.SecurityTesting.Enterprise.Tests.", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (string prefix in ExcludedNamespacePrefixes)
        {
            if (fullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLen ? value : value[..maxLen] + "...";
    }

    private enum PayloadKind
    {
        PoisonPill,
        ValidSample
    }

    private sealed record DiscoveredEventConsumer(
        Type ServiceType,
        Type ImplementationType,
        Type EventType,
        MethodInfo InvokeMethod,
        bool UsesMassTransitConsumeContext);

    private sealed record ConsumerRunResult(
        List<ObservedSqlCommand> SqlCommands,
        Exception? UnhandledException,
        bool TriggeredDownstreamHttpInSandbox);

    /// <summary>
    /// Pure-BCL <see cref="DispatchProxy"/> implementing MassTransit <c>ConsumeContext&lt;TMessage&gt;</c>
    /// without referencing MassTransit packages.
    /// </summary>
    public class FakeConsumeContextProxy : DispatchProxy
    {
        private object? _message;
        private Guid _messageId;
        private CancellationToken _cancellationToken;

        internal static object Create(Type consumeContextInterface, object message, Guid messageId, CancellationToken ct)
        {
            MethodInfo rawCreate = typeof(DispatchProxy).GetMethod(nameof(Create), Type.EmptyTypes)
                ?? throw new InvalidOperationException("DispatchProxy.Create was not found.");
            MethodInfo createMethod = rawCreate.MakeGenericMethod(consumeContextInterface, typeof(FakeConsumeContextProxy));
            object proxy = createMethod.Invoke(null, null)
                ?? throw new InvalidOperationException($"DispatchProxy.Create returned null for '{consumeContextInterface.FullName}'.");

            FakeConsumeContextProxy typed = (FakeConsumeContextProxy)proxy;
            typed._message = message;
            typed._messageId = messageId;
            typed._cancellationToken = ct;
            return proxy;
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            string name = targetMethod.Name;
            if (string.Equals(name, "get_Message", StringComparison.Ordinal))
            {
                return _message;
            }

            if (string.Equals(name, "get_MessageId", StringComparison.Ordinal)
                || string.Equals(name, "get_CorrelationId", StringComparison.Ordinal))
            {
                return (Guid?)_messageId;
            }

            if (string.Equals(name, "get_CancellationToken", StringComparison.Ordinal))
            {
                return _cancellationToken;
            }

            if (string.Equals(name, "get_SentTime", StringComparison.Ordinal))
            {
                return (DateTime?)DateTime.UtcNow;
            }

            if (targetMethod.ReturnType == typeof(Task))
            {
                return Task.CompletedTask;
            }

            if (targetMethod.ReturnType.IsValueType)
            {
                return Activator.CreateInstance(targetMethod.ReturnType);
            }

            return null;
        }
    }
}
