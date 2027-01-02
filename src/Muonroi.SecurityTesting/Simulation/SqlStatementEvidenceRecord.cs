// Public only as a cross-package internal contract ([EditorBrowsable(Never)]); not consumer API.
#pragma warning disable CS1591
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging.Abstractions;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// A single parsed column predicate extracted from a SQL statement's <c>WHERE</c> clause
/// (for example <c>TenantId = 'tenant-b'</c> or <c>Id = '11111111-...'</c>).
/// </summary>
/// <param name="ColumnName">Unquoted, table-alias-stripped SQL column name.</param>
/// <param name="Operator">Comparison operator (<c>=</c>, <c>IN</c>, <c>IS NULL</c>, <c>IS NOT NULL</c>, etc.).</param>
/// <param name="Value">Sanitized literal or resolved <see cref="DbParameter"/> value, or <see langword="null"/> when unavailable/sensitive.</param>
/// <param name="IsEmptyOrNull"><see langword="true"/> when the bound value is <c>NULL</c>, empty string, or empty GUID.</param>
public sealed record SqlWherePredicateTerm(
    string ColumnName,
    string Operator,
    string? Value,
    bool IsEmptyOrNull = false);

/// <summary>
/// Per-statement forensic SQL evidence record captured for every executed SQL statement
/// (local host or cross-service peer). All security proof oracles evaluate individual
/// <see cref="SqlStatementEvidenceRecord"/> instances via <see cref="SqlStatementProofOracle"/>
/// rather than request-aggregated counters or table-name denylists (Aspect 1 / S2).
/// </summary>
/// <param name="Operation">Normalized SQL verb (<c>SELECT</c>, <c>INSERT</c>, <c>UPDATE</c>, <c>DELETE</c>, <c>MERGE</c>, <c>REPLACE</c>).</param>
/// <param name="TableName">Normalized primary table name targeted by this statement (schema and quotes stripped).</param>
/// <param name="TablesReferenced">All normalized table names referenced by this statement (<c>FROM</c>/<c>JOIN</c> for reads; target table for writes).</param>
/// <param name="WherePredicates">Parsed column predicates from this statement's <c>WHERE</c> clause.</param>
/// <param name="ReferencedIds">Distinct sanitized identifier values (GUIDs or positive numeric IDs) referenced by this statement.</param>
/// <param name="HasTenantPredicate">Whether this statement's <c>WHERE</c> clause carries a non-empty tenant filter predicate.</param>
/// <param name="HasOwnerPredicate">Whether this statement's <c>WHERE</c> clause carries a non-empty owner/user filter predicate.</param>
/// <param name="IsScalarAggregateQuery">Whether this <c>SELECT</c> is a scalar existence/aggregate probe (<c>EXISTS</c>, <c>COUNT</c>, <c>ANY</c>, <c>SELECT 1</c>) whose boolean/numeric result cannot be verified without reading the data reader.</param>
/// <param name="RowsReturned">Exact number of entity rows returned for a non-scalar <c>SELECT</c>, or <see langword="null"/> when unknown (never treated as proof).</param>
/// <param name="RowsAffected">Exact number of rows mutated for a DML statement, or <see langword="null"/> when unknown/ambiguous (never treated as proof).</param>
/// <param name="ObservedAtUtc">UTC timestamp when this statement was observed.</param>
/// <param name="SequenceNumber">Monotonic process-wide sequence number for chronological ordering relative to post-read writes and calls.</param>
/// <param name="DatabaseIsolationKey">Normalized physical database identity (<c>DataSource|Database</c> or private in-memory token), if available.</param>
/// <param name="MutatedColumns">Columns assigned in an <c>UPDATE ... SET</c> clause, if applicable.</param>
/// <param name="HasTenantInsert">Whether an <c>INSERT</c> statement bound a non-empty tenant column value.</param>
/// <param name="InsertParameterValues">Non-sensitive scalar parameter values referenced in an <c>INSERT</c> statement.</param>
/// <param name="WhereParameterValues">Non-sensitive scalar parameter values referenced in this statement's <c>WHERE</c> clause.</param>
/// <param name="CommandText">Original SQL text of this statement (sanitized/parameterized).</param>
/// <param name="IsProbeAttributed">Whether this statement was positively attributed to the active probe's async flow or W3C trace ID; host-filtered off-flow background statements are recorded with <see langword="false"/> and never count as probe proof (Aspect 1).</param>
public sealed record SqlStatementEvidenceRecord(
    string Operation,
    string TableName,
    IReadOnlyList<string> TablesReferenced,
    IReadOnlyList<SqlWherePredicateTerm> WherePredicates,
    IReadOnlyList<string> ReferencedIds,
    bool HasTenantPredicate,
    bool HasOwnerPredicate,
    bool IsScalarAggregateQuery,
    int? RowsReturned,
    int? RowsAffected,
    DateTimeOffset ObservedAtUtc,
    long SequenceNumber = 0,
    string? DatabaseIsolationKey = null,
    IReadOnlyList<string>? MutatedColumns = null,
    bool HasTenantInsert = false,
    IReadOnlyList<string>? InsertParameterValues = null,
    IReadOnlyList<string>? WhereParameterValues = null,
    string? CommandText = null,
    bool IsProbeAttributed = true);

/// <summary>
/// Structural table identity metadata extracted from an EF Core <see cref="IModel"/> or relational database schema
/// so <see cref="SqlStatementProofOracle"/> can identify target tables positively without table-name denylists.
/// </summary>
/// <param name="TableName">Normalized table name (schema and quotes stripped).</param>
/// <param name="ClrTypeName">Optional EF Core entity CLR type name.</param>
/// <param name="PrimaryKeyColumns">Normalized primary key column names for this table.</param>
/// <param name="ForeignKeyColumns">Normalized foreign key column names for this table.</param>
public sealed record EntityTableSchemaInfo(
    string TableName,
    string? ClrTypeName,
    IReadOnlyList<string> PrimaryKeyColumns,
    IReadOnlyList<string> ForeignKeyColumns);

/// <summary>
/// Shared SQL statement splitter, predicate extractor, and scalar-aggregate detector used by both
/// <see cref="ScopedEfSqlAuditListener"/> (OSS/peer) and Enterprise SQL interception so every
/// captured statement produces an identical <see cref="SqlStatementEvidenceRecord"/>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class SqlStatementSqlParser
{
    private const int MaxReferencedIdsPerStatement = 16;

    private static readonly string[] SensitiveSqlParameterNameTokens =
    [
        "password",
        "secret",
        "token",
        "hash",
        "salt",
        "key",
        "credential"
    ];

    private static readonly HashSet<string> TenantColumnNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "TenantId",
        "tenant_id"
    };

    private static readonly HashSet<string> OwnerColumnNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "OwnerId",
        "owner_id",
        "CreatedBy",
        "created_by",
        "CreatedByUserId",
        "created_by_user_id",
        "AuthorId",
        "author_id",
        "UserId",
        "user_id",
        "AccountId",
        "account_id",
        "MemberId",
        "member_id"
    };

    private static readonly Regex LeadingNoiseRegex = new(
        @"^(?:\s*(?:--[^\r\n]*|/\*[\s\S]*?\*/)\s*)+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DriverRowCountEpilogueRegex = new(
        @"^\s*SELECT\s+(?:@@ROWCOUNT|SCOPE_IDENTITY\s*\(\s*\)|LAST_INSERT_ROWID\s*\(\s*\)|changes\s*\(\s*\))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ScalarAggregateSelectRegex = new(
        @"^\s*SELECT\s+(?:TOP\s*\(\s*1\s*\)\s+)?(?:DISTINCT\s+)?(?:CASE\s+WHEN\s+EXISTS\b|EXISTS\s*\(|COUNT\s*\(|SUM\s*\(|AVG\s*\(|MIN\s*\(|MAX\s*\(|COALESCE\s*\(\s*(?:COUNT|SUM|AVG|MIN|MAX)\s*\(|1\s+FROM\b|CAST\s*\(\s*1\s+AS\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReturningOrOutputClauseRegex = new(
        @"\b(?:RETURNING|OUTPUT)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WhereClauseBoundaryRegex = new(
        @"\b(?:GROUP\s+BY|ORDER\s+BY|HAVING|LIMIT|OFFSET|FETCH\s+NEXT|OPTION\s*\(|FOR\s+UPDATE|RETURNING|OUTPUT)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ColEqualsValRegex = new(
        @"(?:[""`\[\]]?[A-Za-z0-9_]+[""`\[\]]?\.)?[""`\[\]]?(?<col>[A-Za-z_][A-Za-z0-9_]*)[""`\[\]]?\s*=\s*(?<val>[@:$?][A-Za-z0-9_]+\b|N?'[^']*'|-?\d+\b|(?:NULL|TRUE|FALSE)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ValEqualsColRegex = new(
        @"(?<val>[@:$?][A-Za-z0-9_]+\b|N?'[^']*'|-?\d+\b)\s*=\s*(?:[""`\[\]]?[A-Za-z0-9_]+[""`\[\]]?\.)?[""`\[\]]?(?<col>[A-Za-z_][A-Za-z0-9_]*)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ColIsNullRegex = new(
        @"(?:[""`\[\]]?[A-Za-z0-9_]+[""`\[\]]?\.)?[""`\[\]]?(?<col>[A-Za-z_][A-Za-z0-9_]*)[""`\[\]]?\s+IS\s+(?<not>NOT\s+)?NULL\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FromTableRegex = new(
        @"\bFROM\s+(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JoinTableRegex = new(
        @"\bJOIN\s+(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex InsertColsValsRegex = new(
        @"\bINSERT\s+(?:OR\s+\w+\s+)?INTO\s+(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\s*\((?<cols>[^)]+)\)\s*VALUES\s*\((?<vals>[^)]+)\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex InlineGuidRegex = new(
        @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b",
        RegexOptions.Compiled);

    private static readonly Regex InlineCompactGuidRegex = new(
        @"'(?<guid>[0-9a-fA-F]{32})'",
        RegexOptions.Compiled);

    private static long s_globalStatementSequence;

    public static long NextSequenceNumber() => Interlocked.Increment(ref s_globalStatementSequence);

    public static bool IsTenantColumnName(string? columnName) =>
        !string.IsNullOrWhiteSpace(columnName) && TenantColumnNames.Contains(columnName.Trim());

    public sealed record ParsedBatchStatement(
        string StatementSql,
        string Operation,
        string TableName,
        IReadOnlyList<string> TablesReferenced,
        bool HasReturningOrOutput,
        bool HasRowCountEpilogue,
        bool IsScalarAggregateQuery);

    /// <summary>
    /// Splits a potentially multi-statement SQL batch into top-level executable statements,
    /// stripping comments and <c>SET</c>/<c>DECLARE</c> preambles and pairing SQL Server
    /// <c>SELECT @@ROWCOUNT</c> epilogues with their preceding DML statement.
    /// </summary>
    public static IReadOnlyList<ParsedBatchStatement> ParseBatchStatements(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return [];
        }

        List<string> rawSegments = SplitTopLevelSqlStatements(sql);
        List<ParsedBatchStatement> results = [];

        foreach (string rawSegment in rawSegments)
        {
            string cleaned = LeadingNoiseRegex.Replace(rawSegment, string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                continue;
            }

            if (StartsWithSqlKeyword(cleaned, "SET")
                || StartsWithSqlKeyword(cleaned, "DECLARE")
                || StartsWithSqlKeyword(cleaned, "BEGIN")
                || StartsWithSqlKeyword(cleaned, "COMMIT")
                || StartsWithSqlKeyword(cleaned, "ROLLBACK")
                || StartsWithSqlKeyword(cleaned, "SAVEPOINT")
                || StartsWithSqlKeyword(cleaned, "RELEASE")
                || StartsWithSqlKeyword(cleaned, "PRAGMA"))
            {
                continue;
            }

            if (DriverRowCountEpilogueRegex.IsMatch(cleaned))
            {
                if (results.Count > 0 && IsWriteOperation(results[^1].Operation))
                {
                    results[^1] = results[^1] with { HasRowCountEpilogue = true };
                }

                continue;
            }

            IReadOnlyList<(string Operation, string TableName)> classified = ScopedEfSqlAuditListener.ClassifySqlCommands(cleaned);
            if (classified.Count == 0)
            {
                continue;
            }

            foreach ((string operation, string tableName) in classified)
            {
                if (string.IsNullOrWhiteSpace(tableName) && IsWriteOperation(operation))
                {
                    continue;
                }

                bool isSelect = string.Equals(operation, "SELECT", StringComparison.OrdinalIgnoreCase);
                bool isWrite = IsWriteOperation(operation);
                IReadOnlyList<string> tablesReferenced = isSelect
                    ? ExtractSelectTables(cleaned, tableName)
                    : string.IsNullOrWhiteSpace(tableName)
                        ? []
                        : [tableName];
                bool isScalarAggregate = isSelect && IsScalarAggregateSelect(cleaned);
                bool hasReturningOrOutput = isWrite && ReturningOrOutputClauseRegex.IsMatch(cleaned);

                results.Add(new ParsedBatchStatement(
                    StatementSql: cleaned,
                    Operation: operation.ToUpperInvariant(),
                    TableName: tableName,
                    TablesReferenced: tablesReferenced,
                    HasReturningOrOutput: hasReturningOrOutput,
                    HasRowCountEpilogue: false,
                    IsScalarAggregateQuery: isScalarAggregate));
            }
        }

        return results;
    }

    public static bool IsWriteOperation(string? operation) =>
        string.Equals(operation, "INSERT", StringComparison.OrdinalIgnoreCase)
        || string.Equals(operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
        || string.Equals(operation, "DELETE", StringComparison.OrdinalIgnoreCase)
        || string.Equals(operation, "MERGE", StringComparison.OrdinalIgnoreCase)
        || string.Equals(operation, "REPLACE", StringComparison.OrdinalIgnoreCase);

    public static bool IsScalarAggregateSelect(string? statementSql)
    {
        if (string.IsNullOrWhiteSpace(statementSql))
        {
            return false;
        }

        string cleaned = LeadingNoiseRegex.Replace(statementSql, string.Empty).TrimStart();
        if (ScalarAggregateSelectRegex.IsMatch(cleaned))
        {
            return true;
        }

        // Also catch SELECT (SELECT COUNT(*) ...) or SELECT EXISTS(...) wrapped in parentheses
        if (Regex.IsMatch(cleaned, @"^\s*SELECT\s+\(\s*(?:SELECT\s+COUNT\s*\(|EXISTS\s*\()", RegexOptions.IgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static SqlStatementEvidenceRecord BuildStatementRecord(
        ParsedBatchStatement parsed,
        DbCommand? command,
        DateTimeOffset observedAtUtc,
        string? databaseIsolationKey = null,
        int? rowsReturned = null,
        int? rowsAffected = null,
        bool filterParamsByStatement = true,
        bool isProbeAttributed = true)
    {
        string stmtSql = parsed.StatementSql;
        string? whereClause = ExtractWhereClause(stmtSql);
        IReadOnlyList<SqlWherePredicateTerm> wherePredicates = ExtractWherePredicates(whereClause, command);
        bool hasTenantPredicate = EvaluateHasTenantPredicate(wherePredicates, whereClause, command);
        bool hasOwnerPredicate = EvaluateHasOwnerPredicate(wherePredicates);
        IReadOnlyList<string> referencedIds = ExtractReferencedIds(command, stmtSql, filterParamsByStatement);
        IReadOnlyList<string>? whereParamValues = ExtractScalarParameterValues(command, whereClause);
        bool isInsert = string.Equals(parsed.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(parsed.Operation, "REPLACE", StringComparison.OrdinalIgnoreCase);
        bool hasTenantInsert = isInsert && HasTenantColumnInInsert(stmtSql, command);
        IReadOnlyList<string>? insertParamValues = isInsert ? ExtractScalarParameterValues(command, stmtSql) : null;
        IReadOnlyList<string>? mutatedColumns = string.Equals(parsed.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
            ? ScopedEfSqlAuditListener.ExtractUpdatedColumns(stmtSql)
            : null;

        return new SqlStatementEvidenceRecord(
            Operation: parsed.Operation,
            TableName: parsed.TableName,
            TablesReferenced: parsed.TablesReferenced,
            WherePredicates: wherePredicates,
            ReferencedIds: referencedIds,
            HasTenantPredicate: hasTenantPredicate,
            HasOwnerPredicate: hasOwnerPredicate,
            IsScalarAggregateQuery: parsed.IsScalarAggregateQuery,
            RowsReturned: rowsReturned,
            RowsAffected: rowsAffected,
            ObservedAtUtc: observedAtUtc,
            SequenceNumber: NextSequenceNumber(),
            DatabaseIsolationKey: string.IsNullOrWhiteSpace(databaseIsolationKey) ? null : databaseIsolationKey.Trim(),
            MutatedColumns: mutatedColumns is { Count: > 0 } ? mutatedColumns : null,
            HasTenantInsert: hasTenantInsert,
            InsertParameterValues: insertParamValues,
            WhereParameterValues: whereParamValues,
            CommandText: stmtSql,
            IsProbeAttributed: isProbeAttributed);
    }

    public static string NormalizeTableName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string cleaned = raw
            .Trim()
            .Replace("[", string.Empty, StringComparison.Ordinal)
            .Replace("]", string.Empty, StringComparison.Ordinal)
            .Replace("\"", string.Empty, StringComparison.Ordinal)
            .Replace("`", string.Empty, StringComparison.Ordinal);

        int dotIdx = cleaned.LastIndexOf('.');
        return dotIdx >= 0 && dotIdx + 1 < cleaned.Length
            ? cleaned[(dotIdx + 1)..].Trim()
            : cleaned.Trim();
    }

    /// <summary>
    /// Verifies whether an <c>UPDATE</c> or <c>DELETE</c> statement's <c>WHERE</c> clause binds
    /// equality predicates for every primary key column of its entity table in <paramref name="dbContext"/>.
    /// Used strictly for completed EF Core <c>CommandSource.SaveChanges</c> batches where EF Core enforces
    /// single-row concurrency checks (Aspect 1 Defect 7).
    /// </summary>
    public static bool StatementWhereHoldsFullPrimaryKey(
        SqlStatementEvidenceRecord? stmt,
        DbContext? dbContext)
    {
        if (stmt is null || dbContext is null)
        {
            return false;
        }

        bool isUpdateOrDelete =
            string.Equals(stmt.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stmt.Operation, "DELETE", StringComparison.OrdinalIgnoreCase);
        if (!isUpdateOrDelete || stmt.WherePredicates is not { Count: > 0 })
        {
            return false;
        }

        string bareTable = SqlStatementProofOracle.StripSchemaAndQuotes(stmt.TableName);
        if (string.IsNullOrWhiteSpace(bareTable))
        {
            return false;
        }

        try
        {
            foreach (IEntityType entityType in dbContext.Model.GetEntityTypes())
            {
                string? rawTable = entityType.GetTableName();
                if (string.IsNullOrWhiteSpace(rawTable))
                {
                    continue;
                }

                if (!string.Equals(
                        SqlStatementProofOracle.StripSchemaAndQuotes(rawTable),
                        bareTable,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                IKey? pk = entityType.FindPrimaryKey();
                if (pk is null || pk.Properties.Count == 0)
                {
                    continue;
                }

                StoreObjectIdentifier storeObj = StoreObjectIdentifier.Table(rawTable, entityType.GetSchema());
                bool allPkColsBound = true;
                foreach (IProperty pkProp in pk.Properties)
                {
                    string? colName = pkProp.GetColumnName(storeObj) ?? pkProp.GetColumnName();
                    bool found = false;
                    foreach (SqlWherePredicateTerm term in stmt.WherePredicates)
                    {
                        if (!string.Equals(term.Operator, "=", StringComparison.Ordinal) || term.IsEmptyOrNull)
                        {
                            continue;
                        }

                        if ((!string.IsNullOrWhiteSpace(colName)
                                && string.Equals(term.ColumnName, colName, StringComparison.OrdinalIgnoreCase))
                            || string.Equals(term.ColumnName, pkProp.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        allPkColsBound = false;
                        break;
                    }
                }

                if (allPkColsBound)
                {
                    return true;
                }
            }
        }
        catch (Exception)
        {
            // Model inspection unavailable -> never infer primary key coverage.
            return false;
        }

        return false;
    }

    public static IReadOnlyList<EntityTableSchemaInfo> ExtractSchemaInfoFromDbContexts(
        IEnumerable<DbContext> dbContexts)
    {
        Dictionary<string, EntityTableSchemaInfo> byTable = new(StringComparer.OrdinalIgnoreCase);
        foreach (DbContext dbContext in dbContexts)
        {
            try
            {
                foreach (IEntityType entityType in dbContext.Model.GetEntityTypes())
                {
                    string? rawTable = entityType.GetTableName();
                    if (string.IsNullOrWhiteSpace(rawTable))
                    {
                        continue;
                    }

                    string tableName = NormalizeTableName(rawTable);
                    if (string.IsNullOrWhiteSpace(tableName))
                    {
                        continue;
                    }

                    StoreObjectIdentifier storeObject = StoreObjectIdentifier.Table(rawTable, entityType.GetSchema());
                    HashSet<string> pkCols = new(StringComparer.OrdinalIgnoreCase);
                    IKey? primaryKey = entityType.FindPrimaryKey();
                    if (primaryKey is not null)
                    {
                        foreach (IProperty pkProp in primaryKey.Properties)
                        {
                            string colName = pkProp.GetColumnName(storeObject) ?? pkProp.Name;
                            if (!string.IsNullOrWhiteSpace(colName))
                            {
                                pkCols.Add(colName.Trim());
                            }
                        }
                    }

                    HashSet<string> fkCols = new(StringComparer.OrdinalIgnoreCase);
                    foreach (IForeignKey fk in entityType.GetForeignKeys())
                    {
                        foreach (IProperty fkProp in fk.Properties)
                        {
                            string colName = fkProp.GetColumnName(storeObject) ?? fkProp.Name;
                            if (!string.IsNullOrWhiteSpace(colName))
                            {
                                fkCols.Add(colName.Trim());
                            }
                        }
                    }

                    if (byTable.TryGetValue(tableName, out EntityTableSchemaInfo? existing))
                    {
                        foreach (string col in existing.PrimaryKeyColumns)
                        {
                            pkCols.Add(col);
                        }

                        foreach (string col in existing.ForeignKeyColumns)
                        {
                            fkCols.Add(col);
                        }
                    }

                    byTable[tableName] = new EntityTableSchemaInfo(
                        TableName: tableName,
                        ClrTypeName: entityType.ClrType.Name,
                        PrimaryKeyColumns: [.. pkCols],
                        ForeignKeyColumns: [.. fkCols]);
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[SqlStatementSqlParser] Could not inspect EF Core IModel schema for DbContext '{DbContext}': {Message}",
                    dbContext.GetType().Name,
                    ex.Message);
            }
        }

        return byTable.Count > 0 ? [.. byTable.Values] : [];
    }

    private static List<string> SplitTopLevelSqlStatements(string sql)
    {
        List<string> statements = [];
        bool inSingleQuote = false;
        bool inDoubleQuote = false;
        bool inLineComment = false;
        bool inBlockComment = false;
        int start = 0;

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (inLineComment)
            {
                if (c == '\n')
                {
                    inLineComment = false;
                }

                continue;
            }

            if (inBlockComment)
            {
                if (c == '*' && next == '/')
                {
                    inBlockComment = false;
                    i++;
                }

                continue;
            }

            if (inSingleQuote)
            {
                if (c == '\'')
                {
                    if (next == '\'')
                    {
                        i++;
                    }
                    else
                    {
                        inSingleQuote = false;
                    }
                }

                continue;
            }

            if (inDoubleQuote)
            {
                if (c == '"')
                {
                    inDoubleQuote = false;
                }

                continue;
            }

            if (c == '-' && next == '-')
            {
                inLineComment = true;
                i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = true;
                continue;
            }

            if (c == '"')
            {
                inDoubleQuote = true;
                continue;
            }

            if (c == ';')
            {
                string segment = sql[start..i].Trim();
                if (!string.IsNullOrWhiteSpace(segment))
                {
                    statements.Add(segment);
                }

                start = i + 1;
            }
        }

        if (start < sql.Length)
        {
            string tail = sql[start..].Trim();
            if (!string.IsNullOrWhiteSpace(tail))
            {
                statements.Add(tail);
            }
        }

        return statements;
    }

    private static bool StartsWithSqlKeyword(string text, string keyword)
    {
        if (!text.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return text.Length == keyword.Length || !char.IsLetterOrDigit(text[keyword.Length]);
    }

    private static IReadOnlyList<string> ExtractSelectTables(string sql, string primaryTable)
    {
        List<string> tables = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(primaryTable) && seen.Add(primaryTable))
        {
            tables.Add(primaryTable);
        }

        foreach (Match match in FromTableRegex.Matches(sql))
        {
            string norm = NormalizeTableName(match.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(norm)
                && !string.Equals(norm, "SELECT", StringComparison.OrdinalIgnoreCase)
                && seen.Add(norm))
            {
                tables.Add(norm);
            }
        }

        foreach (Match match in JoinTableRegex.Matches(sql))
        {
            string norm = NormalizeTableName(match.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(norm)
                && !string.Equals(norm, "SELECT", StringComparison.OrdinalIgnoreCase)
                && seen.Add(norm))
            {
                tables.Add(norm);
            }
        }

        return tables;
    }

    private static string? ExtractWhereClause(string statementSql)
    {
        int whereIdx = statementSql.IndexOf("WHERE", StringComparison.OrdinalIgnoreCase);
        if (whereIdx < 0)
        {
            return null;
        }

        // Ensure WHERE is a word boundary
        if (whereIdx > 0 && (char.IsLetterOrDigit(statementSql[whereIdx - 1]) || statementSql[whereIdx - 1] == '_'))
        {
            Match m = Regex.Match(statementSql, @"\bWHERE\b", RegexOptions.IgnoreCase);
            if (!m.Success)
            {
                return null;
            }

            whereIdx = m.Index;
        }

        string rest = statementSql[(whereIdx + 5)..];
        Match boundary = WhereClauseBoundaryRegex.Match(rest);
        return boundary.Success ? rest[..boundary.Index].Trim() : rest.Trim();
    }

    private static IReadOnlyList<SqlWherePredicateTerm> ExtractWherePredicates(string? whereClause, DbCommand? command)
    {
        if (string.IsNullOrWhiteSpace(whereClause))
        {
            return [];
        }

        List<SqlWherePredicateTerm> terms = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in ColEqualsValRegex.Matches(whereClause))
        {
            string col = m.Groups["col"].Value.Trim();
            string rawVal = m.Groups["val"].Value.Trim();
            (string? resolvedVal, bool isEmptyOrNull) = ResolveSqlToken(rawVal, command);
            string key = $"{col}=:{resolvedVal}:{isEmptyOrNull}";
            if (seen.Add(key))
            {
                terms.Add(new SqlWherePredicateTerm(col, "=", resolvedVal, isEmptyOrNull));
            }
        }

        foreach (Match m in ValEqualsColRegex.Matches(whereClause))
        {
            string col = m.Groups["col"].Value.Trim();
            string rawVal = m.Groups["val"].Value.Trim();
            (string? resolvedVal, bool isEmptyOrNull) = ResolveSqlToken(rawVal, command);
            string key = $"{col}=:{resolvedVal}:{isEmptyOrNull}";
            if (seen.Add(key))
            {
                terms.Add(new SqlWherePredicateTerm(col, "=", resolvedVal, isEmptyOrNull));
            }
        }

        foreach (Match m in ColIsNullRegex.Matches(whereClause))
        {
            string col = m.Groups["col"].Value.Trim();
            bool isNot = !string.IsNullOrWhiteSpace(m.Groups["not"].Value);
            string op = isNot ? "IS NOT NULL" : "IS NULL";
            string key = $"{col}:{op}";
            if (seen.Add(key))
            {
                terms.Add(new SqlWherePredicateTerm(col, op, Value: null, IsEmptyOrNull: !isNot));
            }
        }

        return terms;
    }

    private static (string? ResolvedValue, bool IsEmptyOrNull) ResolveSqlToken(string token, DbCommand? command)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return (null, true);
        }

        string trimmed = token.Trim();
        if (string.Equals(trimmed, "NULL", StringComparison.OrdinalIgnoreCase))
        {
            return (null, true);
        }

        if (trimmed.Length >= 3 && (trimmed[0] == 'N' || trimmed[0] == 'n') && trimmed[1] == '\'' && trimmed[^1] == '\'')
        {
            string inner = trimmed[2..^1];
            return (inner, string.IsNullOrWhiteSpace(inner));
        }

        if (trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\'')
        {
            string inner = trimmed[1..^1];
            return (inner, string.IsNullOrWhiteSpace(inner));
        }

        if (trimmed[0] is '@' or ':' or '$' or '?')
        {
            if (IsSensitiveParameterName(trimmed))
            {
                return (null, false);
            }

            if (command is not null && TryResolveParameterValue(command, trimmed, out object? rawVal, out bool paramsAccessible))
            {
                if (rawVal is null or DBNull)
                {
                    return (null, true);
                }

                string? formatted = FormatScalarValue(rawVal);
                bool empty = rawVal switch
                {
                    string s => string.IsNullOrWhiteSpace(s),
                    Guid g => g == Guid.Empty,
                    _ => string.IsNullOrWhiteSpace(formatted)
                };
                return (formatted, empty);
            }

            // Parameterized token without accessible parameter collection: non-empty binding by syntax.
            return (null, false);
        }

        return (trimmed, string.IsNullOrWhiteSpace(trimmed));
    }

    private static bool EvaluateHasTenantPredicate(
        IReadOnlyList<SqlWherePredicateTerm> predicates,
        string? whereClause,
        DbCommand? command)
    {
        if (string.IsNullOrWhiteSpace(whereClause))
        {
            return false;
        }

        bool sawExplicitTenantTerm = false;
        foreach (SqlWherePredicateTerm term in predicates)
        {
            if (!TenantColumnNames.Contains(term.ColumnName))
            {
                continue;
            }

            sawExplicitTenantTerm = true;
            if (!term.IsEmptyOrNull && !string.Equals(term.Operator, "IS NULL", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (sawExplicitTenantTerm)
        {
            return false;
        }

        // Handle non-equality tenant predicates such as TenantId IN (@p0, @p1)
        bool mentionsTenant = whereClause.Contains("TenantId", StringComparison.OrdinalIgnoreCase)
            || whereClause.Contains("tenant_id", StringComparison.OrdinalIgnoreCase);
        if (!mentionsTenant)
        {
            return false;
        }

        _ = command;
        return !Regex.IsMatch(whereClause, @"[""`\[\]]?(?:TenantId|tenant_id)[""`\[\]]?\s*(?:IS\s+NULL|=\s*''|=\s*NULL)", RegexOptions.IgnoreCase);
    }

    private static bool EvaluateHasOwnerPredicate(IReadOnlyList<SqlWherePredicateTerm> predicates)
    {
        foreach (SqlWherePredicateTerm term in predicates)
        {
            if (OwnerColumnNames.Contains(term.ColumnName)
                && !term.IsEmptyOrNull
                && !string.Equals(term.Operator, "IS NULL", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasTenantColumnInInsert(string sql, DbCommand? command)
    {
        Match m = InsertColsValsRegex.Match(sql);
        if (!m.Success)
        {
            return false;
        }

        string[] cols = m.Groups["cols"].Value.Split(',');
        string[] vals = m.Groups["vals"].Value.Split(',');
        if (cols.Length != vals.Length)
        {
            return false;
        }

        for (int i = 0; i < cols.Length; i++)
        {
            string col = cols[i].Trim().Trim('"', '`', '[', ']');
            if (TenantColumnNames.Contains(col))
            {
                (_, bool isEmptyOrNull) = ResolveSqlToken(vals[i].Trim(), command);
                if (!isEmptyOrNull)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IReadOnlyList<string> ExtractReferencedIds(DbCommand? command, string statementSql, bool filterByStatement)
    {
        List<string> values = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        if (command is not null)
        {
            try
            {
                DbParameterCollection parameters = command.Parameters;
                for (int i = 0; i < parameters.Count && values.Count < MaxReferencedIdsPerStatement; i++)
                {
                    DbParameter? param = parameters[i];
                    if (param is null)
                    {
                        continue;
                    }

                    string paramName = param.ParameterName ?? string.Empty;
                    if (IsSensitiveParameterName(paramName))
                    {
                        continue;
                    }

                    if (filterByStatement && !SegmentReferencesParameter(statementSql, paramName))
                    {
                        continue;
                    }

                    object? rawVal = param.Value;
                    if (rawVal is null or DBNull)
                    {
                        continue;
                    }

                    string? extracted = TryExtractScalarIdValue(paramName, rawVal);
                    if (!string.IsNullOrWhiteSpace(extracted) && seen.Add(extracted))
                    {
                        values.Add(extracted);
                    }
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[SqlStatementSqlParser] Could not inspect DbCommand.Parameters: {Message}",
                    ex.Message);
            }
        }

        if (values.Count < MaxReferencedIdsPerStatement && !string.IsNullOrWhiteSpace(statementSql))
        {
            foreach (Match match in InlineGuidRegex.Matches(statementSql))
            {
                if (values.Count >= MaxReferencedIdsPerStatement)
                {
                    break;
                }

                if (Guid.TryParse(match.Value, out Guid inlineGuid) && inlineGuid != Guid.Empty)
                {
                    string formatted = inlineGuid.ToString("D");
                    if (seen.Add(formatted))
                    {
                        values.Add(formatted);
                    }
                }
            }

            foreach (Match match in InlineCompactGuidRegex.Matches(statementSql))
            {
                if (values.Count >= MaxReferencedIdsPerStatement)
                {
                    break;
                }

                if (Guid.TryParse(match.Groups["guid"].Value, out Guid compactGuid) && compactGuid != Guid.Empty)
                {
                    string formatted = compactGuid.ToString("D");
                    if (seen.Add(formatted))
                    {
                        values.Add(formatted);
                    }
                }
            }
        }

        return values;
    }

    private static IReadOnlyList<string>? ExtractScalarParameterValues(DbCommand? command, string? clauseSql)
    {
        if (command is null || string.IsNullOrWhiteSpace(clauseSql))
        {
            return null;
        }

        List<string> values = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            DbParameterCollection parameters = command.Parameters;
            for (int i = 0; i < parameters.Count && values.Count < MaxReferencedIdsPerStatement; i++)
            {
                DbParameter? param = parameters[i];
                if (param is null)
                {
                    continue;
                }

                string paramName = param.ParameterName ?? string.Empty;
                if (IsSensitiveParameterName(paramName) || !SegmentReferencesParameter(clauseSql, paramName))
                {
                    continue;
                }

                string? formatted = FormatScalarValue(param.Value);
                if (!string.IsNullOrWhiteSpace(formatted) && seen.Add(formatted))
                {
                    values.Add(formatted);
                }
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[SqlStatementSqlParser] Could not extract scalar parameter values: {Message}",
                ex.Message);
        }

        return values.Count > 0 ? values : null;
    }

    private static bool TryResolveParameterValue(
        DbCommand command,
        string token,
        out object? value,
        out bool parametersAccessible)
    {
        value = null;
        parametersAccessible = false;
        string bare = token.Trim().TrimStart('@', ':', '$', '?');
        if (string.IsNullOrEmpty(bare))
        {
            return false;
        }

        try
        {
            DbParameterCollection parameters = command.Parameters;
            parametersAccessible = parameters.Count > 0;
            for (int i = 0; i < parameters.Count; i++)
            {
                DbParameter? param = parameters[i];
                if (param is null || string.IsNullOrWhiteSpace(param.ParameterName))
                {
                    continue;
                }

                string pBare = param.ParameterName.Trim().TrimStart('@', ':', '$', '?');
                if (string.Equals(pBare, bare, StringComparison.OrdinalIgnoreCase))
                {
                    value = param.Value;
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            parametersAccessible = false;
            NullLogger.Instance.LogDebug(
                ex,
                "[SqlStatementSqlParser] Could not resolve parameter '{ParameterName}': {Message}",
                token,
                ex.Message);
        }

        return false;
    }

    private static bool SegmentReferencesParameter(string segmentSql, string paramName)
    {
        if (string.IsNullOrWhiteSpace(segmentSql) || string.IsNullOrWhiteSpace(paramName))
        {
            return false;
        }

        string bare = paramName.Trim().TrimStart('@', ':', '$', '?');
        if (string.IsNullOrEmpty(bare))
        {
            return false;
        }

        int searchFrom = 0;
        while (searchFrom < segmentSql.Length)
        {
            int idx = segmentSql.IndexOf(bare, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false;
            }

            bool validPrefix = idx > 0 && segmentSql[idx - 1] is '@' or ':' or '$';
            int afterIdx = idx + bare.Length;
            bool validSuffix = afterIdx >= segmentSql.Length || (!char.IsLetterOrDigit(segmentSql[afterIdx]) && segmentSql[afterIdx] != '_');
            if (validPrefix && validSuffix)
            {
                return true;
            }

            searchFrom = idx + bare.Length;
        }

        return false;
    }

    private static bool IsSensitiveParameterName(string? paramName)
    {
        if (string.IsNullOrWhiteSpace(paramName))
        {
            return false;
        }

        foreach (string token in SensitiveSqlParameterNameTokens)
        {
            if (paramName.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? FormatScalarValue(object? rawVal) =>
        rawVal switch
        {
            null or DBNull => null,
            Guid g when g != Guid.Empty => g.ToString("D"),
            string s when !string.IsNullOrWhiteSpace(s) && s.Trim().Length <= 128 => s.Trim(),
            int i => i.ToString(CultureInfo.InvariantCulture),
            long l => l.ToString(CultureInfo.InvariantCulture),
            short sh => sh.ToString(CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            _ => null
        };

    private static string? TryExtractScalarIdValue(string paramName, object rawVal)
    {
        switch (rawVal)
        {
            case Guid guidVal when guidVal != Guid.Empty:
                return guidVal.ToString("D");

            case string strVal:
            {
                string trimmed = strVal.Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    return null;
                }

                if (Guid.TryParse(trimmed, out Guid parsedGuid) && parsedGuid != Guid.Empty)
                {
                    return parsedGuid.ToString("D");
                }

                if (trimmed.Length <= 20
                    && IsIdLikeParameterName(paramName)
                    && long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedLong)
                    && parsedLong > 0)
                {
                    return parsedLong.ToString(CultureInfo.InvariantCulture);
                }

                return null;
            }

            case int intVal when intVal > 0 && IsIdLikeParameterName(paramName):
                return intVal.ToString(CultureInfo.InvariantCulture);

            case long longVal when longVal > 0 && IsIdLikeParameterName(paramName):
                return longVal.ToString(CultureInfo.InvariantCulture);

            case short shortVal when shortVal > 0 && IsIdLikeParameterName(paramName):
                return shortVal.ToString(CultureInfo.InvariantCulture);

            default:
                return null;
        }
    }

    private static bool IsIdLikeParameterName(string? paramName)
    {
        if (string.IsNullOrWhiteSpace(paramName))
        {
            return false;
        }

        ReadOnlySpan<char> cleaned = paramName.AsSpan().Trim().TrimStart("@:$?");
        if (cleaned.IsEmpty)
        {
            return false;
        }

        if (cleaned.Contains("id", StringComparison.OrdinalIgnoreCase)
            || cleaned.StartsWith("__", StringComparison.Ordinal))
        {
            return true;
        }

        if ((cleaned[0] == 'p' || cleaned[0] == 'P') && cleaned.Length >= 2)
        {
            for (int i = 1; i < cleaned.Length; i++)
            {
                if (!char.IsAsciiDigit(cleaned[i]))
                {
                    return false;
                }
            }

            return true;
        }

        for (int i = 0; i < cleaned.Length; i++)
        {
            if (!char.IsAsciiDigit(cleaned[i]))
            {
                return false;
            }
        }

        return true;
    }
}
