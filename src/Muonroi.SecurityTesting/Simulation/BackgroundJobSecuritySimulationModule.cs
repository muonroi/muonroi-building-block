using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Deep runtime simulation module auditing background jobs (<c>BackgroundService</c>, <c>IHostedService</c> jobs,
/// <c>Quartz.IJob</c>, <c>IBackgroundJob</c>, and periodic jobs neutralized during HTTP fuzzing) in controlled
/// ambient-free single-cycle executions. Detects <c>HttpContext</c>/null crashes, unscoped cross-tenant
/// <c>UPDATE</c>/<c>DELETE</c> mutations lacking <c>TenantId</c> predicates, and non-idempotent duplicate inserts
/// across consecutive triggers (<c>MSEC313</c>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class BackgroundJobSecuritySimulationModule : ISecurityDeepSimulationModule
{
    private static readonly string[] JobClassNameTokens =
    [
        "Job",
        "Worker",
        "Scheduler",
        "Retention",
        "AutoClose",
        "SyncJob",
        "Cleanup",
        "AssignmentJob",
        "Dispatcher",
        "OutboxRelay"
    ];

    private static readonly string[] SingleCycleMethodTokens =
    [
        "Once",
        "Cycle",
        "Process",
        "CloseExpired",
        "Cleanup",
        "Purge",
        "Sync",
        "Assign",
        "Sweep",
        "Tick",
        "Dispatch",
        "RunJob",
        "ExecuteJob"
    ];

    private static readonly string[] ExcludedFrameworkPrefixes =
    [
        "System.",
        "Microsoft.",
        "Muonroi.SecurityTesting",
        "Muonroi.Logging",
        "Muonroi.Governance",
        "Muonroi.Experience.",
        "Muonroi.AuthZ.HotReload",
        "Muonroi.RuleEngine.Runtime.Web.HotReload",
        "Muonroi.Tenancy.SiteProfile.Web.HotReload",
        "TCIS.Logging.",
        "Quartz.Impl.",
        "Hangfire.",
        "MassTransit.",
        "Confluent."
    ];

    private readonly MuonroiSecurityTestOptions _options;
    private readonly ILogger<BackgroundJobSecuritySimulationModule> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackgroundJobSecuritySimulationModule"/> class.
    /// </summary>
    public BackgroundJobSecuritySimulationModule(
        MuonroiSecurityTestOptions? options = null,
        ILogger<BackgroundJobSecuritySimulationModule>? logger = null)
    {
        _options = options ?? new MuonroiSecurityTestOptions();
        _logger = logger ?? NullLogger<BackgroundJobSecuritySimulationModule>.Instance;
    }

    /// <inheritdoc />
    public string Name => "BackgroundJobSecuritySimulationModule";

    /// <inheritdoc />
    public async Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!_options.EnableBackgroundJobSimulation)
        {
            return new SecurityDeepSimulationModuleResult();
        }

        List<DiscoveredBackgroundJob> jobs = DiscoverJobs(context.HostContext);
        if (jobs.Count == 0)
        {
            return new SecurityDeepSimulationModuleResult();
        }

        _logger.LogInformation(
            "[BackgroundJobSecuritySimulationModule] Discovered {Count} background job(s) to audit.",
            jobs.Count);

        HashSet<string> multiTenantTables = ScopedEfSqlAuditListener.DiscoverMultiTenantTableNames(context.HostContext.Services);
        using ScopedEfSqlAuditListener sqlListener = new();

        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        foreach (DiscoveredBackgroundJob job in jobs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string endpointId = $"JOB {job.ImplementationType.Name}";

            // Cycle 1 — Ambient-free execution (no HttpContext, empty ITenantContext)
            probesExecuted++;
            JobRunResult run1 = await ExecuteJobSingleCycleAsync(
                    context.HostContext,
                    job,
                    sqlListener,
                    cancellationToken)
                .ConfigureAwait(false);

            // 1. Check ambient-free HttpContext / null crash
            if (run1.UnhandledException is not null
                && IsUnhandledJobCrash(run1.UnhandledException)
                && !run1.TriggeredDownstreamHttpInSandbox)
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC313,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A10:2025",
                    CweId = "CWE-664",
                    EndpointId = endpointId,
                    LocationType = job.ImplementationType.FullName,
                    LocationMember = job.InvokeMethod.Name,
                    IsRuntimeFinding = true,
                    Message = $"Background job '{job.ImplementationType.Name}' crashed with unhandled {run1.UnhandledException.GetType().Name} when executed in an ambient-free worker scope (no HttpContext).",
                    Evidence = $"Probe=AmbientFreeExecution; JobType={job.ImplementationType.FullName}; Method={job.InvokeMethod.Name}; Exception={run1.UnhandledException.GetType().FullName}: {Truncate(run1.UnhandledException.Message, 220)}"
                });
            }

            // 2. Check unscoped cross-tenant UPDATE/DELETE on multi-tenant tables
            ObservedSqlCommand? unscopedMutation = run1.SqlCommands.FirstOrDefault(cmd =>
                (string.Equals(cmd.Operation, "UPDATE", StringComparison.Ordinal)
                 || string.Equals(cmd.Operation, "DELETE", StringComparison.Ordinal))
                && !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(cmd.TableName)
                && multiTenantTables.Contains(cmd.TableName)
                && !cmd.HasTenantPredicate);

            if (unscopedMutation is not null)
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC313,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API1:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-284",
                    EndpointId = endpointId,
                    LocationType = job.ImplementationType.FullName,
                    LocationMember = job.InvokeMethod.Name,
                    IsRuntimeFinding = true,
                    Message = $"Background job '{job.ImplementationType.Name}' executed {unscopedMutation.Operation} on multi-tenant table '{unscopedMutation.TableName}' without a TenantId predicate in an ambient-free scope.",
                    Evidence = $"Probe=CrossTenantJobMutation; JobType={job.ImplementationType.FullName}; Table={unscopedMutation.TableName}; Sql={Truncate(unscopedMutation.CommandText, 220)}"
                });
            }

            // 3. Cycle 2 — Consecutive Trigger Idempotency Verification
            List<string> firstInserts = run1.SqlCommands
                .Where(static cmd => string.Equals(cmd.Operation, "INSERT", StringComparison.Ordinal)
                    && !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(cmd.TableName))
                .Select(static cmd => cmd.TableName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (run1.UnhandledException is null && firstInserts.Count > 0)
            {
                probesExecuted++;
                JobRunResult run2 = await ExecuteJobSingleCycleAsync(
                        context.HostContext,
                        job,
                        sqlListener,
                        cancellationToken)
                    .ConfigureAwait(false);

                List<string> duplicateInserts = run2.SqlCommands
                    .Where(cmd => string.Equals(cmd.Operation, "INSERT", StringComparison.Ordinal)
                        && !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(cmd.TableName)
                        && firstInserts.Contains(cmd.TableName, StringComparer.OrdinalIgnoreCase))
                    .Select(static cmd => cmd.TableName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (run2.UnhandledException is null && duplicateInserts.Count > 0)
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC313,
                        Severity = MSecuritySeverity.High,
                        OwaspApiCategory = "API10:2023",
                        OwaspTop10Category = "A04:2025",
                        CweId = "CWE-841",
                        EndpointId = endpointId,
                        LocationType = job.ImplementationType.FullName,
                        LocationMember = job.InvokeMethod.Name,
                        IsRuntimeFinding = true,
                        Message = $"Background job '{job.ImplementationType.Name}' is NOT idempotent: consecutive execution duplicated INSERT mutation(s) into [{string.Join(", ", duplicateInserts)}] on unchanged database state.",
                        Evidence = $"Probe=DuplicateJobTrigger; JobType={job.ImplementationType.FullName}; Run1Inserts={firstInserts.Count}; Run2Inserts={duplicateInserts.Count}; Tables={string.Join(",", duplicateInserts)}"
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

    private static List<DiscoveredBackgroundJob> DiscoverJobs(ISecurityTestHostContext hostContext)
    {
        List<DiscoveredBackgroundJob> discovered = [];
        HashSet<Type> seenTypes = [];

        void TryAddJobType(Type? implType, Type? serviceType)
        {
            if (implType is null || implType.IsAbstract || implType.IsInterface || implType.IsGenericTypeDefinition)
            {
                return;
            }

            if (IsExcludedFrameworkType(implType) || !seenTypes.Add(implType))
            {
                return;
            }

            DiscoveredBackgroundJob? job = TryBuildJobDescriptor(implType, serviceType);
            if (job is not null)
            {
                discovered.Add(job);
            }
        }

        // 1. Inspect neutralized periodic jobs recorded by ExternalDependencyAutoVirtualizer
        if (hostContext.Properties.TryGetValue(ExternalDependencyAutoVirtualizer.NeutralizedHostedServiceTypesPropertyKey, out object? rawNeutralized)
            && rawNeutralized is IEnumerable<Type> neutralizedTypes)
        {
            foreach (Type jobType in neutralizedTypes)
            {
                if (IsJobCandidateType(jobType))
                {
                    TryAddJobType(jobType, null);
                }
            }
        }

        // 2. Inspect active DI descriptors for Quartz.IJob, IBackgroundJob, and BackgroundService/IHostedService jobs
        if (hostContext.Properties.TryGetValue(DiContainerIntegrityAuditor.ServiceDescriptorsPropertyKey, out object? rawDescriptors)
            && rawDescriptors is IEnumerable<ServiceDescriptor> descriptors)
        {
            foreach (ServiceDescriptor desc in descriptors)
            {
                if (desc.IsKeyedService || desc.ServiceType.IsGenericTypeDefinition)
                {
                    continue;
                }

                Type? implType = desc.ImplementationType ?? desc.ImplementationInstance?.GetType();
                if (implType is null)
                {
                    continue;
                }

                bool isQuartzJob = ImplementsInterfaceNamed(implType, "Quartz.IJob")
                    || ImplementsInterfaceNamed(implType, "IJob");
                bool isBackgroundJobInterface = ImplementsInterfaceNamed(implType, "IBackgroundJob")
                    || ImplementsInterfaceNamed(implType, "IRecurringJob");
                bool isHostedJob = desc.ServiceType == typeof(IHostedService) && IsJobCandidateType(implType);

                if (isQuartzJob || isBackgroundJobInterface || isHostedJob)
                {
                    TryAddJobType(implType, desc.ServiceType);
                }
            }
        }

        return discovered;
    }

    private static DiscoveredBackgroundJob? TryBuildJobDescriptor(Type implType, Type? serviceType)
    {
        // Quartz.IJob / IJob: Task Execute(IJobExecutionContext context)
        if (ImplementsInterfaceNamed(implType, "Quartz.IJob")
            || ImplementsInterfaceNamed(implType, "IJob"))
        {
            MethodInfo? execute = implType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m =>
                    string.Equals(m.Name, "Execute", StringComparison.Ordinal)
                    && m.GetParameters().Length == 1
                    && m.GetParameters()[0].ParameterType.IsInterface);

            if (execute is not null)
            {
                return new DiscoveredBackgroundJob(implType, serviceType, execute, JobInvocationKind.QuartzJob);
            }
        }

        // Explicit single-cycle method on BackgroundService / job class (bypasses initial Task.Delay(30s) loops)
        MethodInfo? singleCycle = implType
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m =>
                !m.IsSpecialName
                && !m.IsGenericMethod
                && typeof(Task).IsAssignableFrom(m.ReturnType)
                && !string.Equals(m.Name, "ExecuteAsync", StringComparison.Ordinal)
                && !string.Equals(m.Name, "StartAsync", StringComparison.Ordinal)
                && !string.Equals(m.Name, "StopAsync", StringComparison.Ordinal)
                && !string.Equals(m.Name, "DisposeAsync", StringComparison.Ordinal)
                && IsSingleCycleParameters(m.GetParameters())
                && SingleCycleMethodTokens.Any(tok => m.Name.Contains(tok, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(static m => m.IsPublic ? 0 : 1)
            .FirstOrDefault();

        if (singleCycle is not null)
        {
            return new DiscoveredBackgroundJob(implType, serviceType, singleCycle, JobInvocationKind.SingleCycleMethod);
        }

        // Standard ExecuteAsync(CancellationToken) / RunAsync(CancellationToken)
        MethodInfo? executeAsync = implType
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(m =>
                (string.Equals(m.Name, "ExecuteAsync", StringComparison.Ordinal)
                 || string.Equals(m.Name, "RunAsync", StringComparison.Ordinal))
                && typeof(Task).IsAssignableFrom(m.ReturnType)
                && IsSingleCycleParameters(m.GetParameters()));

        if (executeAsync is not null)
        {
            return new DiscoveredBackgroundJob(implType, serviceType, executeAsync, JobInvocationKind.BoundedExecuteAsync);
        }

        return null;
    }

    private static async Task<JobRunResult> ExecuteJobSingleCycleAsync(
        ISecurityTestHostContext hostContext,
        DiscoveredBackgroundJob job,
        ScopedEfSqlAuditListener sqlListener,
        CancellationToken cancellationToken)
    {
        int outboundBefore = ScopedEfSqlAuditListener.GetOutboundHttpSnapshotCount(hostContext);
        List<ObservedSqlCommand> capturedSql = [];
        Exception? unhandled = null;

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(job.Kind == JobInvocationKind.BoundedExecuteAsync
            ? TimeSpan.FromMilliseconds(1500)
            : TimeSpan.FromSeconds(3));

        using IServiceScope scope = hostContext.Services.CreateScope();
        object? instance = ResolveOrCreateJobInstance(scope.ServiceProvider, job);
        if (instance is null)
        {
            return new JobRunResult([], null, false);
        }

        using (sqlListener.BeginCapture(out capturedSql))
        {
            try
            {
                object?[] args = BuildJobArguments(job, timeoutCts.Token);
                object? returnVal = job.InvokeMethod.Invoke(instance, args);
                if (returnVal is Task task)
                {
                    await task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                if (tie.InnerException is not OperationCanceledException)
                {
                    unhandled = tie.InnerException;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Expected cancellation of bounded infinite while-loop BackgroundService
            }
            catch (Exception ex)
            {
                unhandled = ex;
            }
        }

        int outboundAfter = ScopedEfSqlAuditListener.GetOutboundHttpSnapshotCount(hostContext);
        return new JobRunResult(capturedSql, unhandled, outboundAfter > outboundBefore);
    }

    private static object? ResolveOrCreateJobInstance(IServiceProvider scopedServices, DiscoveredBackgroundJob job)
    {
        try
        {
            if (job.ServiceType is not null && job.ServiceType != typeof(IHostedService))
            {
                object? fromDi = scopedServices.GetService(job.ServiceType);
                if (fromDi is not null && fromDi.GetType() == job.ImplementationType)
                {
                    return fromDi;
                }
            }

            object? direct = scopedServices.GetService(job.ImplementationType);
            if (direct is not null)
            {
                return direct;
            }

            return ActivatorUtilities.CreateInstance(scopedServices, job.ImplementationType);
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[BackgroundJobSecuritySimulationModule] Could not instantiate job '{Type}': {Message}",
                job.ImplementationType.FullName,
                ex.Message);
            return null;
        }
    }

    private static object?[] BuildJobArguments(DiscoveredBackgroundJob job, CancellationToken ct)
    {
        ParameterInfo[] parameters = job.InvokeMethod.GetParameters();
        if (job.Kind == JobInvocationKind.QuartzJob && parameters.Length == 1)
        {
            object ctxProxy = FakeJobExecutionContextProxy.Create(parameters[0].ParameterType, ct);
            return [ctxProxy];
        }

        if (parameters.Length == 1 && parameters[0].ParameterType == typeof(CancellationToken))
        {
            return [ct];
        }

        return [];
    }

    private static bool IsSingleCycleParameters(ParameterInfo[] parameters)
    {
        return parameters.Length == 0
            || (parameters.Length == 1 && parameters[0].ParameterType == typeof(CancellationToken));
    }

    private static bool IsJobCandidateType(Type type)
    {
        string name = type.Name;
        // Skip pure broker subscribers (Kafka/Redis/RabbitMQ) — those are event consumers, not scheduled jobs
        if (name.Contains("Subscriber", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Kafka", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Rabbit", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Consul", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Heartbeat", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (string token in JobClassNameTokens)
        {
            if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ImplementsInterfaceNamed(Type type, string interfaceFullOrShortName)
    {
        foreach (Type iface in type.GetInterfaces())
        {
            if (string.Equals(iface.FullName, interfaceFullOrShortName, StringComparison.Ordinal)
                || string.Equals(iface.Name, interfaceFullOrShortName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUnhandledJobCrash(Exception ex)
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

        foreach (string prefix in ExcludedFrameworkPrefixes)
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

    private enum JobInvocationKind
    {
        QuartzJob,
        SingleCycleMethod,
        BoundedExecuteAsync
    }

    private sealed record DiscoveredBackgroundJob(
        Type ImplementationType,
        Type? ServiceType,
        MethodInfo InvokeMethod,
        JobInvocationKind Kind);

    private sealed record JobRunResult(
        List<ObservedSqlCommand> SqlCommands,
        Exception? UnhandledException,
        bool TriggeredDownstreamHttpInSandbox);

    /// <summary>
    /// Pure-BCL <see cref="DispatchProxy"/> implementing <c>Quartz.IJobExecutionContext</c>
    /// without referencing Quartz packages.
    /// </summary>
    public class FakeJobExecutionContextProxy : DispatchProxy
    {
        private CancellationToken _cancellationToken;

        internal static object Create(Type contextInterface, CancellationToken ct)
        {
            MethodInfo rawCreate = typeof(DispatchProxy).GetMethod(nameof(Create), Type.EmptyTypes)
                ?? throw new InvalidOperationException("DispatchProxy.Create was not found.");
            MethodInfo createMethod = rawCreate.MakeGenericMethod(contextInterface, typeof(FakeJobExecutionContextProxy));
            object proxy = createMethod.Invoke(null, null)
                ?? throw new InvalidOperationException($"DispatchProxy.Create returned null for '{contextInterface.FullName}'.");

            ((FakeJobExecutionContextProxy)proxy)._cancellationToken = ct;
            return proxy;
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            if (string.Equals(targetMethod.Name, "get_CancellationToken", StringComparison.Ordinal))
            {
                return _cancellationToken;
            }

            if (string.Equals(targetMethod.Name, "get_FireInstanceId", StringComparison.Ordinal))
            {
                return "sec-audit-job-instance";
            }

            if (string.Equals(targetMethod.Name, "get_FireTimeUtc", StringComparison.Ordinal))
            {
                return DateTimeOffset.UtcNow;
            }

            if (targetMethod.ReturnType.IsValueType)
            {
                return Activator.CreateInstance(targetMethod.ReturnType);
            }

            return null;
        }
    }
}
