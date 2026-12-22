using System.Text.RegularExpressions;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Wave 15: single source of truth deciding whether a database write targets a passive
/// log/audit/telemetry/infrastructure table (for example a durable request journal such as
/// <c>SystemLogs</c> written for every HTTP request) rather than substantive domain state.
/// Every mutation oracle (Enterprise probe capture / Layer Oracle / privilege-escalation pack,
/// EF + ADO.NET interceptors, and the gRPC / background-job / event-consumer / InsideOut deep
/// simulation modules) must classify writes through this type so a correctly rejected
/// 401/403/404 probe that only appended a log row is never reported as a DbWrites mutation leak.
/// </summary>
/// <remarks>
/// Matching is deliberately pattern-based, not a bare <c>Log</c> substring: the compacted table
/// name (schema/quotes stripped, separators removed, lower-cased, so <c>system_logs</c>,
/// <c>[dbo].[SystemLogs]</c> and <c>"public"."system-logs"</c> all compact to <c>systemlogs</c>)
/// must contain a known audit/journal/telemetry token or a known <c>*Log</c> family prefix
/// (<c>SystemLog</c>, <c>ApiLog</c>, <c>RequestLog</c>, ...). Business tables that merely contain
/// the letters "log" (<c>Catalog</c>, <c>OrderLogs</c>, <c>BlogPosts</c>) stay substantive.
/// Applications whose passive tables use other names extend the set via
/// <c>AdditionalPassiveWriteTablePatterns</c> on the security test options; applications with a
/// genuinely substantive table that matches a built-in pattern (for example an accounting
/// <c>JournalEntries</c>) force it back to substantive via <c>SubstantiveWriteTableNames</c>,
/// which always wins over the built-in and additional patterns.
/// </remarks>
internal static class PassiveWriteTableClassifier
{
    /// <summary>
    /// Known passive tokens matched as substrings of the compacted table name. The audit and
    /// journal families match anywhere (<c>SystemAudit*</c>, <c>SecurityAudit*</c>,
    /// <c>TenantAudit*</c>, <c>AuditLogs</c>, <c>Journal*</c>, <c>MPermissionAuditLogs</c>);
    /// log tables must carry a known family prefix so business <c>*Log</c> tables are not
    /// silently excluded.
    /// </summary>
    private static readonly string[] PassiveTableTokens =
    [
        // Audit / journal families (any position).
        "audit",
        "journal",

        // Known log-table families (never a bare "log": Catalog/OrderLogs stay substantive).
        "systemlog",
        "apilog",
        "requestlog",
        "accesslog",
        "httplog",
        "gatewaylog",
        "errorlog",
        "exceptionlog",
        "eventlog",
        "activitylog",
        "historylog",
        "tracelog",
        "securitylog",
        "logentry",
        "logentries",

        // Telemetry / observability.
        "telemetry",
        "observability",
        "usagemetric",

        // Messaging / idempotency / scheduler / framework infrastructure.
        "efmigrationshistory",
        "inbox",
        "outbox",
        "processedevent",
        "processedmessage",
        "idempotency",
        "dataprotectionkey",
        "hangfire",
        "quartz",
        "qrtz"
    ];

    /// <summary>Compacted names that are passive only as a whole table name (for example a Serilog sink table literally named <c>Logs</c>).</summary>
    private static readonly HashSet<string> ExactPassiveTableNames = new(StringComparer.Ordinal)
    {
        "log",
        "logs",
        "traces",
        "spans"
    };

    /// <summary>SQL keywords that must never be mistaken for a mutated table name (for example <c>ON CONFLICT DO UPDATE SET</c> upserts).</summary>
    private static readonly HashSet<string> NonTableKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SET",
        "WHERE",
        "VALUES",
        "SELECT",
        "INTO",
        "FROM",
        "ON",
        "USING",
        "WHEN"
    };

    private static readonly Regex MutatedTableNameRegex = new(
        @"(?:INSERT\s+(?:OR\s+\w+\s+)?INTO|REPLACE\s+INTO|UPDATE\s+(?:OR\s+\w+\s+)?(?:TOP\s*\([^)]*\)\s+)?|DELETE\s+(?:TOP\s*\([^)]*\)\s+)?FROM|MERGE\s+(?:TOP\s*\([^)]*\)\s+)?(?:INTO\s+)?)\s*(?:[""`\[]?[A-Za-z0-9_\-]+[""`\]]?\s*\.\s*)?[""`\[]?([A-Za-z0-9_\-]+)[""`\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Determines whether <paramref name="tableName"/> is a passive log/audit/telemetry/infrastructure
    /// table whose writes must not count as substantive mutations.
    /// </summary>
    /// <param name="tableName">Raw table name, optionally schema-qualified and/or quoted.</param>
    /// <param name="additionalPassivePatterns">Optional extra substring patterns (compacted the same way) from security test options.</param>
    /// <param name="substantiveTableNames">Optional exact table names forced substantive; these always win.</param>
    /// <returns><see langword="true"/> only when the name matches a known passive pattern and is not forced substantive. Unknown/empty names return <see langword="false"/> (fail-closed: the write still counts).</returns>
    internal static bool IsPassiveTable(
        string? tableName,
        IEnumerable<string>? additionalPassivePatterns = null,
        IEnumerable<string>? substantiveTableNames = null)
    {
        string compact = CompactTableName(tableName);
        if (compact.Length == 0)
        {
            return false;
        }

        if (IsForcedSubstantive(tableName, substantiveTableNames))
        {
            return false;
        }

        if (ExactPassiveTableNames.Contains(compact))
        {
            return true;
        }

        foreach (string token in PassiveTableTokens)
        {
            if (compact.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        if (additionalPassivePatterns is not null)
        {
            foreach (string pattern in additionalPassivePatterns)
            {
                string compactPattern = CompactTableName(pattern);
                if (compactPattern.Length > 0 && compact.Contains(compactPattern, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="tableName"/> is explicitly forced substantive via
    /// <c>SubstantiveWriteTableNames</c> (exact compacted-name match). Callers that classify an
    /// entity by more than one name (CLR type name OR mapped table name, InsideOut snapshot-diff)
    /// must consult this for <b>every</b> name first: an override naming either one wins over a
    /// passive-pattern match on the other (QA wave15 C3 — CLR <c>JournalEntry</c> mapped to table
    /// <c>JournalEntries</c> with override <c>["JournalEntries"]</c> is substantive).
    /// </summary>
    internal static bool IsForcedSubstantive(
        string? tableName,
        IEnumerable<string>? substantiveTableNames)
    {
        string compact = CompactTableName(tableName);
        if (compact.Length == 0 || substantiveTableNames is null)
        {
            return false;
        }

        foreach (string substantive in substantiveTableNames)
        {
            if (string.Equals(CompactTableName(substantive), compact, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Extracts every target table mutated by a single or batched multi-statement SQL command
    /// (for example an EF Core <c>SaveChanges</c> batch writing both a log table and a domain table),
    /// in statement order.
    /// </summary>
    /// <param name="sql">The SQL command text.</param>
    /// <returns>All extracted unquoted table names; empty when none could be parsed.</returns>
    internal static IReadOnlyList<string> ExtractMutatedTableNames(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return [];
        }

        List<string> tables = [];
        foreach (Match match in MutatedTableNameRegex.Matches(sql))
        {
            if (!match.Success || match.Groups.Count <= 1)
            {
                continue;
            }

            string tableName = match.Groups[1].Value;
            if (!string.IsNullOrWhiteSpace(tableName) && !NonTableKeywords.Contains(tableName))
            {
                tables.Add(tableName);
            }
        }

        return tables;
    }

    /// <summary>
    /// Determines whether a mutating SQL command writes <b>only</b> to passive tables. A batched
    /// command that also touches a substantive table is not passive, and a command whose target
    /// table cannot be parsed is not passive either (fail-closed: the write still counts).
    /// </summary>
    /// <param name="sql">The SQL command text.</param>
    /// <param name="additionalPassivePatterns">Optional extra passive substring patterns from security test options.</param>
    /// <param name="substantiveTableNames">Optional exact table names forced substantive; these always win.</param>
    /// <returns><see langword="true"/> when at least one mutated table was extracted and every extracted table is passive.</returns>
    internal static bool IsPassiveWriteSql(
        string? sql,
        IEnumerable<string>? additionalPassivePatterns = null,
        IEnumerable<string>? substantiveTableNames = null)
    {
        IReadOnlyList<string> tables = ExtractMutatedTableNames(sql);
        return tables.Count > 0
            && tables.All(table => IsPassiveTable(table, additionalPassivePatterns, substantiveTableNames));
    }

    /// <summary>
    /// Determines whether an observed SQL operation is a substantive mutation: a write verb
    /// (<c>INSERT</c>/<c>UPDATE</c>/<c>DELETE</c>/<c>MERGE</c>/<c>REPLACE</c>) against a
    /// non-passive table.
    /// </summary>
    /// <param name="operation">The classified SQL operation.</param>
    /// <param name="tableName">The mutated table name.</param>
    /// <param name="additionalPassivePatterns">Optional extra passive substring patterns from security test options.</param>
    /// <param name="substantiveTableNames">Optional exact table names forced substantive; these always win.</param>
    /// <returns><see langword="true"/> when the operation mutates substantive domain state.</returns>
    internal static bool IsSubstantiveWriteOperation(
        string? operation,
        string? tableName,
        IEnumerable<string>? additionalPassivePatterns = null,
        IEnumerable<string>? substantiveTableNames = null)
    {
        bool isWrite = string.Equals(operation, "INSERT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(operation, "DELETE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(operation, "MERGE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(operation, "REPLACE", StringComparison.OrdinalIgnoreCase);
        return isWrite && !IsPassiveTable(tableName, additionalPassivePatterns, substantiveTableNames);
    }

    /// <summary>
    /// Compacts a table name or pattern for matching: drops any schema qualifier and quotes,
    /// removes separators (<c>_</c>, <c>-</c>, spaces, dots) and lower-cases, so
    /// <c>[dbo].[System_Logs]</c>, <c>"public"."system-logs"</c> and <c>SystemLogs</c> compare equal.
    /// </summary>
    /// <param name="tableName">Raw table name or pattern.</param>
    /// <returns>The compacted name, or an empty string for null/blank input.</returns>
    internal static string CompactTableName(string? tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return string.Empty;
        }

        string name = tableName.Trim();
        int dotIdx = name.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx + 1 < name.Length)
        {
            name = name[(dotIdx + 1)..];
        }

        StringBuilder compact = new(name.Length);
        foreach (char ch in name)
        {
            if (char.IsLetterOrDigit(ch))
            {
                compact.Append(char.ToLowerInvariant(ch));
            }
        }

        return compact.ToString();
    }
}
