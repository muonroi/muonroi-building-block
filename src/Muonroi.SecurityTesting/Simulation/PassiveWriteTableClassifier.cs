// Public only as cross-package internal contract ([EditorBrowsable(Never)]).
#pragma warning disable CS1591
using System.Text.RegularExpressions;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// SQL target-table extractor and explicit user-configuration matcher (Aspect 2 Gate item 5:
/// all built-in table-name lists have been removed; passive write classification is decided
/// exclusively by <see cref="WriteSinkClassifier"/> using SQL statement semantics, EF Core
/// <c>DbContext</c> model structure, per-request pipeline observation, and caller-scoped reads).
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class PassiveWriteTableClassifier
{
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
    /// True when <paramref name="tableName"/> is explicitly forced substantive via user-configured
    /// <c>SubstantiveWriteTableNames</c> (exact compacted-name match).
    /// </summary>
    public static bool IsForcedSubstantive(
        string? tableName,
        IEnumerable<string>? substantiveTableNames) =>
        WriteSinkClassifier.IsForcedSubstantive(tableName, substantiveTableNames);

    /// <summary>
    /// Extracts every target table mutated by a single or batched multi-statement SQL command
    /// in statement order.
    /// </summary>
    /// <param name="sql">The SQL command text.</param>
    /// <returns>All extracted unquoted table names; empty when none could be parsed.</returns>
    public static IReadOnlyList<string> ExtractMutatedTableNames(string? sql)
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
    /// Compacts a table name or pattern for matching: drops any schema qualifier and quotes,
    /// removes separators (<c>_</c>, <c>-</c>, spaces, dots) and lower-cases.
    /// </summary>
    internal static string CompactTableName(string? tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return string.Empty;
        }

        string trimmed = tableName.Trim();
        int dotIndex = trimmed.LastIndexOf('.');
        if (dotIndex >= 0 && dotIndex + 1 < trimmed.Length)
        {
            trimmed = trimmed[(dotIndex + 1)..];
        }

        char[] buffer = new char[trimmed.Length];
        int length = 0;
        foreach (char ch in trimmed)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer[length++] = char.ToLowerInvariant(ch);
            }
        }

        return length == 0 ? string.Empty : new string(buffer, 0, length);
    }
}
