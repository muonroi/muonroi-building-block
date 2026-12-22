using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Muonroi.SecurityTesting.Internal;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Captured SQL write/query command observed in-process via EF Core <see cref="DiagnosticListener"/>
/// without requiring any Enterprise or provider-specific package references.
/// </summary>
internal sealed record ObservedSqlCommand(
    string Operation,
    string TableName,
    string CommandText,
    bool HasTenantPredicate,
    DateTimeOffset ObservedAtUtc);

/// <summary>
/// Thread-safe, AsyncLocal-scoped EF Core <see cref="DiagnosticListener"/> observer used by
/// <see cref="EventConsumerSecuritySimulationModule"/> and <see cref="BackgroundJobSecuritySimulationModule"/>
/// to verify database mutations, idempotency, SQL taint, and multi-tenant <c>WHERE TenantId</c> scoping.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
internal sealed class ScopedEfSqlAuditListener : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private static readonly Regex InsertTableRegex = new(
        @"^\s*INSERT\s+(?:OR\s+\w+\s+)?INTO\s+[""`\[\]]?([A-Za-z0-9_.\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UpdateTableRegex = new(
        @"^\s*UPDATE\s+[""`\[\]]?([A-Za-z0-9_.\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DeleteTableRegex = new(
        @"^\s*DELETE\s+FROM\s+[""`\[\]]?([A-Za-z0-9_.\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] IgnoredTelemetryAndInboxTableTokens =
    [
        "ApiLog",
        "Observability",
        "AuditLog",
        "__EFMigrationsHistory",
        "Inbox",
        "Outbox",
        "ProcessedEvent",
        "ProcessedMessage",
        "Idempotency",
        "DataProtectionKey",
        "Hangfire",
        "Quartz",
        "QRTZ_"
    ];

    private readonly AsyncLocal<List<ObservedSqlCommand>?> _activeBuffer = new();
    private readonly ConcurrentBag<IDisposable> _subscriptions = [];
    private readonly IDisposable _allListenersSubscription;
    private int _disposed;

    public ScopedEfSqlAuditListener()
    {
        _allListenersSubscription = DiagnosticListener.AllListeners.Subscribe(this);
    }

    public IDisposable BeginCapture(out List<ObservedSqlCommand> buffer)
    {
        buffer = [];
        List<ObservedSqlCommand>? previous = _activeBuffer.Value;
        _activeBuffer.Value = buffer;
        return new CaptureScope(_activeBuffer, previous);
    }

    public void OnNext(DiagnosticListener value)
    {
        if (string.Equals(value.Name, "Microsoft.EntityFrameworkCore", StringComparison.Ordinal))
        {
            IDisposable sub = value.Subscribe(this);
            _subscriptions.Add(sub);
        }
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        List<ObservedSqlCommand>? buffer = _activeBuffer.Value;
        if (buffer is null)
        {
            return;
        }

        if (!string.Equals(value.Key, "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting", StringComparison.Ordinal))
        {
            return;
        }

        if (value.Value is null)
        {
            return;
        }

        PropertyInfo? commandProp = value.Value.GetType().GetProperty("Command", BindingFlags.Public | BindingFlags.Instance);
        if (commandProp?.GetValue(value.Value) is not DbCommand dbCommand)
        {
            return;
        }

        string sql = dbCommand.CommandText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return;
        }

        string? operation = null;
        string tableName = string.Empty;

        Match insertMatch = InsertTableRegex.Match(sql);
        if (insertMatch.Success)
        {
            operation = "INSERT";
            tableName = NormalizeTableName(insertMatch.Groups[1].Value);
        }
        else
        {
            Match updateMatch = UpdateTableRegex.Match(sql);
            if (updateMatch.Success)
            {
                operation = "UPDATE";
                tableName = NormalizeTableName(updateMatch.Groups[1].Value);
            }
            else
            {
                Match deleteMatch = DeleteTableRegex.Match(sql);
                if (deleteMatch.Success)
                {
                    operation = "DELETE";
                    tableName = NormalizeTableName(deleteMatch.Groups[1].Value);
                }
            }
        }

        if (operation is null)
        {
            return;
        }

        bool hasTenantPredicate = HasTenantFilterInWhere(sql);
        lock (buffer)
        {
            buffer.Add(new ObservedSqlCommand(operation, tableName, sql, hasTenantPredicate, DateTimeOffset.UtcNow));
        }
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _allListenersSubscription.Dispose();
        while (_subscriptions.TryTake(out IDisposable? sub))
        {
            sub.Dispose();
        }
    }

    internal static bool IsTelemetryOrInfrastructureTable(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return true;
        }

        foreach (string token in IgnoredTelemetryAndInboxTableTokens)
        {
            if (tableName.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Discovers all EF Core table names whose entity CLR model defines a <c>TenantId</c> property.
    /// </summary>
    internal static HashSet<string> DiscoverMultiTenantTableNames(IServiceProvider rootServices)
    {
        HashSet<string> tables = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            using IServiceScope scope = rootServices.CreateScope();
            List<ServiceDescriptor>? descriptors = rootServices
                .GetService<RegisteredHostServiceCatalog>() is { DbContextTypes.Count: > 0 } catalog
                    ? catalog.DbContextTypes.Select(static t => ServiceDescriptor.Scoped(t, t)).ToList()
                    : null;

            IEnumerable<Type> dbContextTypes = descriptors?.Select(static d => d.ServiceType)
                ?? Enumerable.Empty<Type>();

            foreach (Type dbContextType in dbContextTypes)
            {
                if (scope.ServiceProvider.GetService(dbContextType) is not DbContext dbContext)
                {
                    continue;
                }

                foreach (IEntityType entityType in dbContext.Model.GetEntityTypes())
                {
                    if (entityType.FindProperty("TenantId") is null)
                    {
                        continue;
                    }

                    string? tableName = entityType.GetTableName();
                    if (!string.IsNullOrWhiteSpace(tableName))
                    {
                        tables.Add(NormalizeTableName(tableName));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ScopedEfSqlAuditListener] Could not inspect EF Core multi-tenant tables: {Message}",
                ex.Message);
        }

        return tables;
    }

    internal static int GetOutboundHttpSnapshotCount(ISecurityTestHostContext hostContext)
    {
        if (hostContext.Properties.TryGetValue(SandboxPropertyKeys.OutboundHttpRequests, out object? raw)
            && raw is IReadOnlyCollection<SandboxOutboundHttpRequestRecord> records)
        {
            return records.Count;
        }

        return 0;
    }

    private static string NormalizeTableName(string raw)
    {
        string cleaned = raw.Trim().Trim('"', '`', '[', ']');
        int dotIdx = cleaned.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx + 1 < cleaned.Length)
        {
            cleaned = cleaned[(dotIdx + 1)..].Trim('"', '`', '[', ']');
        }

        return cleaned;
    }

    private static bool HasTenantFilterInWhere(string sql)
    {
        int whereIdx = sql.IndexOf("WHERE", StringComparison.OrdinalIgnoreCase);
        if (whereIdx < 0)
        {
            return false;
        }

        string whereClause = sql[whereIdx..];
        return whereClause.Contains("TenantId", StringComparison.OrdinalIgnoreCase)
            || whereClause.Contains("tenant_id", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class CaptureScope(
        AsyncLocal<List<ObservedSqlCommand>?> slot,
        List<ObservedSqlCommand>? previous) : IDisposable
    {
        public void Dispose()
        {
            slot.Value = previous;
        }
    }
}
