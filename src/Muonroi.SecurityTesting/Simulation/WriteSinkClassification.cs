using System.Text;
using System.Text.RegularExpressions;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Auditable reason why a recorded SQL write was classified as passive journaling under the
/// corrected statement-and-model write-only sink rule (Aspect 2 Gate item 5: zero built-in table-name lists).
/// </summary>
public enum WriteSinkPassiveReason
{
    /// <summary>Write is substantive (not passive).</summary>
    None = 0,

    /// <summary>Target table of a pure <c>INSERT</c> is not mapped in any registered EF Core <c>DbContext</c> model.</summary>
    NotInModel = 1,

    /// <summary>
    /// Target table of a pure <c>INSERT</c> is in a <c>DbContext</c> model, is not a user/RBAC/tenant table,
    /// has no incoming navigation or FK from any other entity, has no FK to a user or tenant table,
    /// and has not been read back by the probing caller/persona in this run.
    /// </summary>
    WriteOnlySink = 2,

    /// <summary>Target table matched an explicit user-configured <c>AdditionalPassiveWriteTablePatterns</c> entry.</summary>
    ConfiguredPassivePattern = 3,

    /// <summary>
    /// Pure <c>INSERT</c> whose statement shape (same normalized table and canonical column set) was emitted across
    /// at least 3 distinct endpoints in this run, with at least one request refused before the handler
    /// (HTTP 401, 403, routing/auth 404, or gRPC Unauthenticated/PermissionDenied).
    /// </summary>
    PerRequestPipelineWrite = 4
}

/// <summary>
/// Shared statement-and-model write-only sink classifier (Aspect 2 Gate item 5).
/// Never uses any built-in table-name list to decide a verdict.
/// </summary>
internal static class WriteSinkClassifier
{
    private static readonly Regex UpsertUpdateClauseRegex = new(
        @"\bON\s+CONFLICT\b[\s\S]*?\bDO\s+UPDATE\b|\bON\s+DUPLICATE\s+KEY\s+UPDATE\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex InsertTableAndColumnListRegex = new(
        @"\bINSERT\s+(?:OR\s+\w+\s+|IGNORE\s+)?INTO\s+(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?(?<table>[A-Za-z0-9_\-]+)[""`\[\]]?\s*(?:\((?<cols>[^)]+)\))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Classifies a single SQL write operation under the corrected Gate item 5 statement-and-model sink rule:
    /// <list type="number">
    /// <item>User-configured <c>SubstantiveWriteTableNames</c> always wins (<see cref="WriteSinkPassiveReason.None"/>).</item>
    /// <item>User-configured <c>AdditionalPassiveWriteTablePatterns</c> marks passive (<see cref="WriteSinkPassiveReason.ConfiguredPassivePattern"/>).</item>
    /// <item><c>UPDATE</c>, <c>DELETE</c>, <c>MERGE</c>, <c>REPLACE</c>, and upserts (<c>ON CONFLICT DO UPDATE</c> /
    /// <c>ON DUPLICATE KEY UPDATE</c>) always count as substantive regardless of table name.</item>
    /// <item>Pure <c>INSERT</c> is passive if it is a per-request pipeline write (<see cref="WriteSinkPassiveReason.PerRequestPipelineWrite"/>).</item>
    /// <item>Otherwise, pure <c>INSERT</c> is passive ONLY when EF Core <c>DbContext</c> model metadata is present AND the table is
    /// either <see cref="WriteSinkPassiveReason.NotInModel"/> or <see cref="WriteSinkPassiveReason.WriteOnlySink"/> (not read back by
    /// the probing caller/persona). Without any registered <c>DbContext</c> model (and not a per-request pipeline write), writes fail closed as substantive.</item>
    /// </list>
    /// </summary>
    internal static WriteSinkPassiveReason ClassifyWriteOperationAsPassive(
        string? operation,
        string? rawTableName,
        string? statementSql,
        SecurityEntityOwnershipResolver? resolver,
        Func<string, bool>? hasObservedSelectByProbingCaller,
        Func<string, bool>? isPerRequestPipelineWrite,
        IEnumerable<string>? additionalPassiveWriteTablePatterns,
        IEnumerable<string>? substantiveWriteTableNames)
    {
        if (string.IsNullOrWhiteSpace(rawTableName))
        {
            return WriteSinkPassiveReason.None;
        }

        // User-configured substantive override always wins.
        if (substantiveWriteTableNames is not null
            && IsForcedSubstantive(rawTableName, substantiveWriteTableNames))
        {
            return WriteSinkPassiveReason.None;
        }

        // User-configured passive pattern (configuration, not built-in name list).
        if (additionalPassiveWriteTablePatterns is not null
            && MatchesConfiguredPassivePattern(rawTableName, additionalPassiveWriteTablePatterns))
        {
            return WriteSinkPassiveReason.ConfiguredPassivePattern;
        }

        // Existing-row mutations (UPDATE, DELETE, MERGE, REPLACE, ON CONFLICT/ON DUPLICATE KEY UPDATE)
        // ALWAYS count as substantive, whatever the table is called.
        if (!string.Equals(operation, "INSERT", StringComparison.OrdinalIgnoreCase)
            || IsExistingRowUpsertSql(statementSql))
        {
            return WriteSinkPassiveReason.None;
        }

        // Corrected Rule 1: Per-request pipeline write (same table + column set across >= 3 distinct endpoints
        // with at least one pre-handler refusal: 401, 403, routing/auth 404, or gRPC auth denial).
        if (isPerRequestPipelineWrite is not null
            && TryExtractInsertStatementShape(statementSql, rawTableName, out string shapeKey)
            && isPerRequestPipelineWrite(shapeKey))
        {
            return WriteSinkPassiveReason.PerRequestPipelineWrite;
        }

        // Corrected Rule 2: Write-only sink (NotInModel or isolated model entity not read back by the probing caller).
        // Without any registered DbContext model (and not a per-request pipeline write), fail closed as substantive.
        if (resolver is not { HasModelMetadata: true })
        {
            return WriteSinkPassiveReason.None;
        }

        string normTable = SecurityEntityOwnershipResolver.NormalizeIdentifier(rawTableName);
        if (string.IsNullOrWhiteSpace(normTable))
        {
            return WriteSinkPassiveReason.None;
        }

        if (!resolver.TryGetTableWriteSinkMetadata(normTable, out TableWriteSinkMetadata? sinkMeta)
            || sinkMeta is null)
        {
            return WriteSinkPassiveReason.NotInModel;
        }

        bool isReadByProbingCaller = hasObservedSelectByProbingCaller is not null
            && hasObservedSelectByProbingCaller(normTable);
        if (!sinkMeta.IsUserOrRbacOrTenantTable
            && !sinkMeta.HasIncomingNavigationOrFk
            && !sinkMeta.HasFkToUserOrTenantTable
            && !isReadByProbingCaller)
        {
            return WriteSinkPassiveReason.WriteOnlySink;
        }

        return WriteSinkPassiveReason.None;
    }

    internal static bool TryExtractInsertStatementShape(
        string? statementSql,
        string? fallbackTableName,
        out string shapeKey)
    {
        shapeKey = string.Empty;
        string? tableRaw = fallbackTableName;
        string? colsRaw = null;

        if (!string.IsNullOrWhiteSpace(statementSql))
        {
            Match match = InsertTableAndColumnListRegex.Match(statementSql);
            if (match.Success)
            {
                if (match.Groups["table"].Success && !string.IsNullOrWhiteSpace(match.Groups["table"].Value))
                {
                    tableRaw = match.Groups["table"].Value;
                }

                if (match.Groups["cols"].Success && !string.IsNullOrWhiteSpace(match.Groups["cols"].Value))
                {
                    colsRaw = match.Groups["cols"].Value;
                }
            }
        }

        string normTable = SecurityEntityOwnershipResolver.NormalizeIdentifier(tableRaw ?? string.Empty);
        if (string.IsNullOrWhiteSpace(normTable))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(colsRaw))
        {
            shapeKey = $"{normTable}|(*)";
            return true;
        }

        List<string> cols = [];
        foreach (string part in colsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string normCol = SecurityEntityOwnershipResolver.NormalizeIdentifier(part);
            if (!string.IsNullOrWhiteSpace(normCol))
            {
                cols.Add(normCol.ToLowerInvariant());
            }
        }

        if (cols.Count == 0)
        {
            shapeKey = $"{normTable}|(*)";
            return true;
        }

        cols.Sort(StringComparer.Ordinal);
        shapeKey = $"{normTable}|({string.Join(",", cols)})";
        return true;
    }

    internal static bool IsExistingRowUpsertSql(string? statementSql) =>
        !string.IsNullOrWhiteSpace(statementSql) && UpsertUpdateClauseRegex.IsMatch(statementSql);

    internal static bool IsForcedSubstantive(
        string? tableName,
        IEnumerable<string>? substantiveTableNames)
    {
        if (string.IsNullOrWhiteSpace(tableName) || substantiveTableNames is null)
        {
            return false;
        }

        string compactTable = CompactAlphaNumericTableName(tableName);
        if (compactTable.Length == 0)
        {
            return false;
        }

        foreach (string candidate in substantiveTableNames)
        {
            string compactCandidate = CompactAlphaNumericTableName(candidate);
            if (compactCandidate.Length > 0
                && string.Equals(compactTable, compactCandidate, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool MatchesConfiguredPassivePattern(
        string? tableName,
        IEnumerable<string>? additionalPassivePatterns)
    {
        if (string.IsNullOrWhiteSpace(tableName) || additionalPassivePatterns is null)
        {
            return false;
        }

        string compactTable = CompactAlphaNumericTableName(tableName);
        if (compactTable.Length == 0)
        {
            return false;
        }

        foreach (string pattern in additionalPassivePatterns)
        {
            string compactPattern = CompactAlphaNumericTableName(pattern);
            if (compactPattern.Length > 0
                && compactTable.Contains(compactPattern, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string CompactAlphaNumericTableName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string unquoted = raw.Trim();
        int dot = unquoted.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < unquoted.Length)
        {
            unquoted = unquoted[(dot + 1)..];
        }

        StringBuilder sb = new(unquoted.Length);
        foreach (char ch in unquoted)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }
}
