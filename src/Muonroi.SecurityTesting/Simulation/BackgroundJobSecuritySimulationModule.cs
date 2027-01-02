using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Deep runtime simulation module auditing background jobs (<c>BackgroundService</c>, <c>IHostedService</c> jobs,
/// <c>Quartz.IJob</c>, <c>IBackgroundJob</c>, and periodic jobs neutralized during HTTP fuzzing) in controlled
/// ambient-free single-cycle executions. Detects <c>HttpContext</c>/null crashes, unscoped cross-tenant
/// <c>UPDATE</c>/<c>DELETE</c> mutations lacking <c>TenantId</c> predicates, non-idempotent duplicate inserts
/// across consecutive triggers (<c>MSEC313</c>), and captures warning/error log and SQL telemetry into
/// <see cref="SecurityAsyncSurfaceRecord"/> for every discovered worker.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class BackgroundJobSecuritySimulationModule : ISecurityDeepSimulationModule
{
    private const string JobLogCaptureProviderPropertyKey = "Muonroi.SecurityTesting.JobLogCaptureProvider";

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

        ScopedJobLogCaptureProvider? logCapture = TryAttachLogCaptureProvider(context.HostContext);
        HashSet<string> multiTenantTables = ScopedEfSqlAuditListener.DiscoverMultiTenantTableNames(context.HostContext.Services);
        WriteSinkRunTracker writeSinkTracker = WriteSinkRunTracker.FromServices(
            context.HostContext.Services,
            _options,
            evaluateWriteOnlySink: false);
        using ScopedEfSqlAuditListener sqlListener = new();

        List<MSecurityFinding> findings = [];
        List<SecurityAsyncSurfaceRecord> surfaceRecords = [];
        int probesExecuted = 0;

        foreach (DiscoveredBackgroundJob job in jobs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string endpointId = $"JOB {job.ImplementationType.Name}";
            int jobProbesRun = 0;
            int totalSqlReads = 0;
            int totalSqlWrites = 0;
            int totalLogWarnings = 0;
            int totalLogErrors = 0;
            List<string> warningSamples = [];
            List<string> errorSamples = [];
            List<string> notes = [$"Invocation={job.Kind}"];
            string? exceptionSummary = null;

            void AccumulateTelemetry(JobRunResult run)
            {
                (int reads, int writes) = CountSqlOperations(run.SqlCommands, writeSinkTracker, endpointId);
                totalSqlReads += reads;
                totalSqlWrites += writes;
                totalLogWarnings += run.Logs.Warnings;
                totalLogErrors += run.Logs.Errors;

                foreach (string msg in run.Logs.WarningSamples)
                {
                    if (warningSamples.Count < 3)
                    {
                        warningSamples.Add(msg);
                    }
                }

                foreach (string msg in run.Logs.ErrorSamples)
                {
                    if (errorSamples.Count < 3)
                    {
                        errorSamples.Add(msg);
                    }
                }

                if (run.DiResolutionException is not null)
                {
                    exceptionSummary ??= FormatRootException(run.DiResolutionException);
                }
                else if (run.UnhandledException is not null)
                {
                    exceptionSummary ??= FormatRootException(run.UnhandledException);
                }
                else if (!string.IsNullOrWhiteSpace(run.Logs.FirstExceptionSummary))
                {
                    exceptionSummary ??= run.Logs.FirstExceptionSummary;
                }
            }

            // Cycle 1 — Ambient-free execution (no HttpContext, empty ITenantContext)
            probesExecuted++;
            jobProbesRun++;
            JobRunResult run1 = await ExecuteJobSingleCycleAsync(
                    context.HostContext,
                    job,
                    sqlListener,
                    logCapture,
                    cancellationToken)
                .ConfigureAwait(false);

            AccumulateTelemetry(run1);

            bool crashed = false;

            // 1. Check ambient-free HttpContext / null crash
            if (run1.UnhandledException is not null
                && IsUnhandledJobCrash(run1.UnhandledException)
                && !run1.TriggeredDownstreamHttpInSandbox)
            {
                crashed = true;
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

            _ = writeSinkTracker.RecordCommandsAndObserve(
                endpointId,
                callerKey: endpointId,
                succeeded: run1.UnhandledException is null && run1.DiResolutionException is null && !run1.TimedOut,
                refusedBeforeHandler: false,
                commands: run1.SqlCommands);

            // 2. Check unscoped cross-tenant UPDATE/DELETE on multi-tenant tables vs single-tenant / Tier-3 tables
            ObservedSqlCommand? unscopedMultiTenantMutation = run1.SqlCommands.FirstOrDefault(cmd =>
                (string.Equals(cmd.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(cmd.Operation, "DELETE", StringComparison.OrdinalIgnoreCase))
                && writeSinkTracker.ClassifyWrite(endpointId, cmd) == WriteSinkPassiveReason.None
                && multiTenantTables.Contains(cmd.TableName)
                && !cmd.HasTenantPredicate);

            if (unscopedMultiTenantMutation is not null)
            {
                notes.Add($"UnscopedMutation=MultiTenantTable({unscopedMultiTenantMutation.TableName})");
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
                    Message = $"Background job '{job.ImplementationType.Name}' executed {unscopedMultiTenantMutation.Operation} on multi-tenant table '{unscopedMultiTenantMutation.TableName}' without a TenantId predicate in an ambient-free scope.",
                    Evidence = $"Probe=CrossTenantJobMutation; JobType={job.ImplementationType.FullName}; Table={unscopedMultiTenantMutation.TableName}; Sql={Truncate(unscopedMultiTenantMutation.CommandText, 220)}"
                });
            }
            else
            {
                ObservedSqlCommand? unscopedOtherTableMutation = run1.SqlCommands.FirstOrDefault(cmd =>
                    (string.Equals(cmd.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(cmd.Operation, "DELETE", StringComparison.OrdinalIgnoreCase))
                    && writeSinkTracker.ClassifyWrite(endpointId, cmd) == WriteSinkPassiveReason.None
                    && !cmd.HasTenantPredicate);

                if (unscopedOtherTableMutation is not null)
                {
                    notes.Add($"UnscopedMutation=SingleTenantOrTier3Table({unscopedOtherTableMutation.TableName})");
                }
            }

            // 3. Cycle 2 — Consecutive Trigger Idempotency Verification
            List<WriteSinkPassiveReason> jobPassiveReasons = [];
            List<string> firstInserts = [];
            foreach (ObservedSqlCommand cmd in run1.SqlCommands)
            {
                if (!string.Equals(cmd.Operation, "INSERT", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                WriteSinkPassiveReason reason = writeSinkTracker.ClassifyWrite(endpointId, cmd);
                if (reason == WriteSinkPassiveReason.None)
                {
                    if (!string.IsNullOrWhiteSpace(cmd.TableName)
                        && !firstInserts.Contains(cmd.TableName, StringComparer.OrdinalIgnoreCase))
                    {
                        firstInserts.Add(cmd.TableName);
                    }
                }
                else
                {
                    jobPassiveReasons.Add(reason);
                }
            }

            if (jobPassiveReasons.Count > 0)
            {
                notes.Add($"PassiveReason={WriteSinkRunTracker.FormatPassiveReasons(jobPassiveReasons)}");
            }

            int run1Inserts = firstInserts.Count;
            int run1Updates = run1.SqlCommands.Count(cmd =>
                string.Equals(cmd.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
                && writeSinkTracker.ClassifyWrite(endpointId, cmd) == WriteSinkPassiveReason.None);
            int run1Deletes = run1.SqlCommands.Count(cmd =>
                string.Equals(cmd.Operation, "DELETE", StringComparison.OrdinalIgnoreCase)
                && writeSinkTracker.ClassifyWrite(endpointId, cmd) == WriteSinkPassiveReason.None);

            if (run1.DiResolutionException is not null)
            {
                notes.Add("Idempotency=NotEvaluated(InvalidProbeSetup)");
            }
            else if (run1.UnhandledException is not null)
            {
                notes.Add($"Idempotency=NotEvaluated(ExceptionOnRun1:{run1.UnhandledException.GetType().Name})");
            }
            else if (run1Inserts == 0)
            {
                notes.Add($"Idempotency=NotEvaluated(NoSqlInsertsOnRun1; Updates={run1Updates}, Deletes={run1Deletes})");
            }
            else
            {
                probesExecuted++;
                jobProbesRun++;
                JobRunResult run2 = await ExecuteJobSingleCycleAsync(
                        context.HostContext,
                        job,
                        sqlListener,
                        logCapture,
                        cancellationToken)
                    .ConfigureAwait(false);

                _ = writeSinkTracker.RecordCommandsAndObserve(
                    endpointId,
                    callerKey: endpointId,
                    succeeded: run2.UnhandledException is null && run2.DiResolutionException is null && !run2.TimedOut,
                    refusedBeforeHandler: false,
                    commands: run2.SqlCommands);
                AccumulateTelemetry(run2);

                List<string> duplicateInserts = run2.SqlCommands
                    .Where(cmd => string.Equals(cmd.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
                        && writeSinkTracker.ClassifyWrite(endpointId, cmd) == WriteSinkPassiveReason.None
                        && firstInserts.Contains(cmd.TableName, StringComparer.OrdinalIgnoreCase))
                    .Select(static cmd => cmd.TableName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (run2.UnhandledException is null && duplicateInserts.Count > 0)
                {
                    notes.Add("Idempotency=FailedDuplicateInsert");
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
                else if (run2.UnhandledException is null && run2.DiResolutionException is null && !run2.TimedOut)
                {
                    notes.Add("Idempotency=Verified");
                }
            }

            if (warningSamples.Count > 0)
            {
                notes.Add($"WarningLogs=[{string.Join(" | ", warningSamples)}]");
            }

            if (errorSamples.Count > 0)
            {
                notes.Add($"ErrorLogs=[{string.Join(" | ", errorSamples)}]");
            }

            string status;
            if (run1.DiResolutionException is not null)
            {
                status = "InvalidProbeSetup";
            }
            else if (crashed)
            {
                status = "Crashed";
            }
            else if (run1.TimedOut && job.Kind != JobInvocationKind.BoundedExecuteAsync)
            {
                status = "Timeout";
            }
            else
            {
                status = "Executed";
            }

            surfaceRecords.Add(new SecurityAsyncSurfaceRecord
            {
                SurfaceKind = "BackgroundJob",
                ServiceName = job.ImplementationType.Name,
                MemberName = job.InvokeMethod.Name,
                Target = endpointId,
                Status = status,
                ProbesRun = jobProbesRun,
                ObservedSqlReads = totalSqlReads,
                ObservedSqlWrites = totalSqlWrites,
                LogWarnings = totalLogWarnings,
                LogErrors = totalLogErrors,
                ExceptionSummary = exceptionSummary,
                Notes = notes.Count > 0 ? string.Join("; ", notes) : null
            });
        }

        return new SecurityDeepSimulationModuleResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted,
            SurfaceRecords = surfaceRecords
        };
    }

    private ScopedJobLogCaptureProvider? TryAttachLogCaptureProvider(ISecurityTestHostContext hostContext)
    {
        if (hostContext.Properties.TryGetValue(JobLogCaptureProviderPropertyKey, out object? existing)
            && existing is ScopedJobLogCaptureProvider cached)
        {
            return cached;
        }

        ILoggerFactory? loggerFactory = hostContext.Services.GetService<ILoggerFactory>();
        if (loggerFactory is null)
        {
            return null;
        }

        try
        {
            ScopedJobLogCaptureProvider provider = new();
            loggerFactory.AddProvider(provider);
            hostContext.Properties[JobLogCaptureProviderPropertyKey] = provider;
            return provider;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[BackgroundJobSecuritySimulationModule] Could not attach in-memory log capture provider to host ILoggerFactory: {Message}",
                ex.Message);
            return null;
        }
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

    private async Task<JobRunResult> ExecuteJobSingleCycleAsync(
        ISecurityTestHostContext hostContext,
        DiscoveredBackgroundJob job,
        ScopedEfSqlAuditListener sqlListener,
        ScopedJobLogCaptureProvider? logCapture,
        CancellationToken cancellationToken)
    {
        int outboundBefore = ScopedEfSqlAuditListener.GetOutboundHttpSnapshotCount(hostContext);
        List<ObservedSqlCommand> capturedSql = [];
        CapturedJobLogs capturedLogs = new();
        Exception? unhandled = null;
        bool timedOut = false;

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(job.Kind == JobInvocationKind.BoundedExecuteAsync
            ? TimeSpan.FromMilliseconds(1500)
            : TimeSpan.FromSeconds(3));

        await using AsyncServiceScope scope = hostContext.Services.CreateAsyncScope();
        if (!TryResolveOrCreateJobInstance(scope.ServiceProvider, job, out object? instance, out Exception? resolutionException)
            || instance is null)
        {
            return new JobRunResult(
                SqlCommands: [],
                Logs: capturedLogs,
                UnhandledException: null,
                DiResolutionException: resolutionException ?? new InvalidOperationException($"Job '{job.ImplementationType.FullName}' resolved to null."),
                TriggeredDownstreamHttpInSandbox: false,
                TimedOut: false);
        }

        using IDisposable sqlScope = sqlListener.BeginCapture(out capturedSql);
        using IDisposable? logScope = logCapture?.BeginCapture(out capturedLogs);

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
            if (tie.InnerException is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
            }
            else
            {
                unhandled = tie.InnerException;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Expected cancellation of bounded infinite while-loop BackgroundService, or timeout of single-cycle job
            timedOut = true;
        }
        catch (Exception ex)
        {
            unhandled = ex;
        }

        int outboundAfter = ScopedEfSqlAuditListener.GetOutboundHttpSnapshotCount(hostContext);
        return new JobRunResult(
            SqlCommands: capturedSql,
            Logs: capturedLogs,
            UnhandledException: unhandled,
            DiResolutionException: null,
            TriggeredDownstreamHttpInSandbox: outboundAfter > outboundBefore,
            TimedOut: timedOut);
    }

    private bool TryResolveOrCreateJobInstance(
        IServiceProvider scopedServices,
        DiscoveredBackgroundJob job,
        out object? instance,
        out Exception? resolutionException)
    {
        instance = null;
        resolutionException = null;

        try
        {
            if (job.ServiceType is not null && job.ServiceType != typeof(IHostedService))
            {
                object? fromDi = scopedServices.GetService(job.ServiceType);
                if (fromDi is not null && fromDi.GetType() == job.ImplementationType)
                {
                    instance = fromDi;
                    return true;
                }
            }

            object? direct = scopedServices.GetService(job.ImplementationType);
            if (direct is not null)
            {
                instance = direct;
                return true;
            }

            instance = ActivatorUtilities.CreateInstance(scopedServices, job.ImplementationType);
            return instance is not null;
        }
        catch (Exception ex)
        {
            resolutionException = ex;
            _logger.LogWarning(
                ex,
                "[BackgroundJobSecuritySimulationModule] Could not instantiate job '{Type}': {RootException}",
                job.ImplementationType.FullName,
                FormatRootException(ex));
            return false;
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

    private static (int Reads, int Writes) CountSqlOperations(
        IReadOnlyList<ObservedSqlCommand> commands,
        WriteSinkRunTracker writeSinkTracker,
        string callerKey)
    {
        int reads = 0;
        int writes = 0;
        foreach (ObservedSqlCommand cmd in commands)
        {
            if (ScopedEfSqlAuditListener.IsWriteOperation(cmd.Operation))
            {
                if (writeSinkTracker.ClassifyWrite(callerKey, cmd) == WriteSinkPassiveReason.None)
                {
                    writes++;
                }
            }
            else if (string.Equals(cmd.Operation, "SELECT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cmd.Operation, "READ", StringComparison.OrdinalIgnoreCase))
            {
                reads++;
            }
        }

        return (reads, writes);
    }

    private static string FormatRootException(Exception ex)
    {
        Exception root = ex;
        while (root.InnerException is not null)
        {
            root = root.InnerException;
        }

        if (ReferenceEquals(root, ex))
        {
            return $"{ex.GetType().Name}: {Truncate(ex.Message, 220)}";
        }

        return $"{ex.GetType().Name} -> {root.GetType().Name}: {Truncate(root.Message, 200)}";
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
        CapturedJobLogs Logs,
        Exception? UnhandledException,
        Exception? DiResolutionException,
        bool TriggeredDownstreamHttpInSandbox,
        bool TimedOut);

    private sealed class CapturedJobLogs
    {
        public int Warnings { get; set; }

        public int Errors { get; set; }

        public List<string> WarningSamples { get; } = [];

        public List<string> ErrorSamples { get; } = [];

        public string? FirstExceptionSummary { get; set; }
    }

    /// <summary>
    /// Thread-safe, <see cref="AsyncLocal{T}"/>-scoped <see cref="ILoggerProvider"/> that records
    /// Warning/Error counts and sample messages emitted during an active background job cycle without
    /// leaking across concurrent executions.
    /// </summary>
    private sealed class ScopedJobLogCaptureProvider : ILoggerProvider
    {
        private readonly AsyncLocal<CapturedJobLogs?> _activeBuffer = new();

        public IDisposable BeginCapture(out CapturedJobLogs logs)
        {
            logs = new CapturedJobLogs();
            CapturedJobLogs? previous = _activeBuffer.Value;
            _activeBuffer.Value = logs;
            return new LogCaptureScope(_activeBuffer, previous);
        }

        public ILogger CreateLogger(string categoryName) => new ScopedJobLogger(categoryName, _activeBuffer);

        public void Dispose()
        {
            _activeBuffer.Value = null;
        }

        private sealed class LogCaptureScope(
            AsyncLocal<CapturedJobLogs?> slot,
            CapturedJobLogs? previous) : IDisposable
        {
            public void Dispose()
            {
                slot.Value = previous;
            }
        }

        private sealed class ScopedJobLogger(
            string categoryName,
            AsyncLocal<CapturedJobLogs?> activeBuffer) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) =>
                logLevel >= LogLevel.Warning && activeBuffer.Value is not null;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel < LogLevel.Warning)
                {
                    return;
                }

                CapturedJobLogs? buffer = activeBuffer.Value;
                if (buffer is null)
                {
                    return;
                }

                if (categoryName.StartsWith("Muonroi.SecurityTesting.Simulation", StringComparison.Ordinal))
                {
                    return;
                }

                string rendered;
                try
                {
                    rendered = formatter(state, exception);
                }
                catch (Exception ex)
                {
                    rendered = $"<log formatter failed: {ex.Message}>";
                }

                string sample = exception is not null
                    ? $"{Truncate(rendered, 140)} ({exception.GetType().Name}: {Truncate(exception.Message, 80)})"
                    : Truncate(rendered, 180);

                lock (buffer)
                {
                    if (logLevel == LogLevel.Warning)
                    {
                        buffer.Warnings++;
                        if (buffer.WarningSamples.Count < 5 && !string.IsNullOrWhiteSpace(sample))
                        {
                            buffer.WarningSamples.Add(sample);
                        }
                    }
                    else if (logLevel is LogLevel.Error or LogLevel.Critical)
                    {
                        buffer.Errors++;
                        if (buffer.ErrorSamples.Count < 5 && !string.IsNullOrWhiteSpace(sample))
                        {
                            buffer.ErrorSamples.Add(sample);
                        }
                    }

                    if (exception is not null && buffer.FirstExceptionSummary is null)
                    {
                        buffer.FirstExceptionSummary = FormatRootException(exception);
                    }
                }
            }
        }
    }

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
