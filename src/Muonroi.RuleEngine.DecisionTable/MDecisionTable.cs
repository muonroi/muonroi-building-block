using Muonroi.RuleEngine.DecisionTable.Dmn;

namespace Muonroi.RuleEngine.DecisionTable;

/// <summary>
/// Zero-DI convenience facade for loading and evaluating DMN decision tables
/// without configuring dependency injection or database persistence.
/// </summary>
public static class MDecisionTable
{
    private static readonly DecisionTableExecutor DefaultExecutor = new();

    /// <summary>
    /// Evaluates the specified decision table synchronously against the provided input facts.
    /// </summary>
    /// <param name="table">Decision table model to evaluate.</param>
    /// <param name="inputs">Input facts keyed by column name.</param>
    /// <returns>Evaluation result containing matched rows and outputs.</returns>
    public static DecisionTableExecutionResult Evaluate(
        DecisionTableModel table,
        IEnumerable<KeyValuePair<string, object?>> inputs)
    {
        MGuard.NotNull(table);
        MGuard.NotNull(inputs);

        IReadOnlyDictionary<string, object?> factMap = ToReadOnlyFacts(inputs);
        return DefaultExecutor.ExecuteAsync(table, factMap, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>
    /// Evaluates the specified decision table asynchronously against the provided input facts.
    /// </summary>
    /// <param name="table">Decision table model to evaluate.</param>
    /// <param name="inputs">Input facts keyed by column name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Evaluation result containing matched rows and outputs.</returns>
    public static Task<DecisionTableExecutionResult> EvaluateAsync(
        DecisionTableModel table,
        IEnumerable<KeyValuePair<string, object?>> inputs,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(table);
        MGuard.NotNull(inputs);

        IReadOnlyDictionary<string, object?> factMap = ToReadOnlyFacts(inputs);
        return DefaultExecutor.ExecuteAsync(table, factMap, cancellationToken);
    }

    /// <summary>
    /// Deserializes a decision table from a JSON string.
    /// </summary>
    /// <param name="json">JSON representation of a decision table.</param>
    /// <returns>The deserialized decision table.</returns>
    public static DecisionTableModel FromJson(string json)
    {
        MGuard.NotEmpty(json);
        return DecisionTableJsonSerializer.Deserialize(json);
    }

    /// <summary>
    /// Serializes a decision table to a JSON string.
    /// </summary>
    /// <param name="table">Decision table model to serialize.</param>
    /// <returns>The JSON representation of the decision table.</returns>
    public static string ToJson(DecisionTableModel table)
    {
        MGuard.NotNull(table);
        return DecisionTableJsonSerializer.Serialize(table);
    }

    /// <summary>
    /// Loads a decision table from an OpenXML <c>.xlsx</c> stream using the built-in pure-BCL reader.
    /// </summary>
    /// <param name="xlsxStream">Stream containing an OpenXML <c>.xlsx</c> workbook.</param>
    /// <param name="tableName">Name assigned to the imported table.</param>
    /// <param name="tenantId">Optional tenant identifier to attach to the table.</param>
    /// <returns>The imported decision table.</returns>
    public static DecisionTableModel FromXlsx(
        Stream xlsxStream,
        string tableName = "DecisionTable",
        string? tenantId = null)
    {
        MGuard.NotNull(xlsxStream);
        MGuard.NotEmpty(tableName);
        return ExcelToDecisionTableConverter.Convert(xlsxStream, tableName, tenantId);
    }

    /// <summary>
    /// Loads a decision table from an OpenXML <c>.xlsx</c> file path using the built-in pure-BCL reader.
    /// </summary>
    /// <param name="filePath">Path to the <c>.xlsx</c> file.</param>
    /// <param name="tenantId">Optional tenant identifier to attach to the table.</param>
    /// <returns>The imported decision table.</returns>
    public static DecisionTableModel FromXlsxFile(string filePath, string? tenantId = null)
    {
        MGuard.NotEmpty(filePath);
        using FileStream stream = File.OpenRead(filePath);
        string tableName = Path.GetFileNameWithoutExtension(filePath);
        return ExcelToDecisionTableConverter.Convert(stream, tableName, tenantId);
    }

    /// <summary>
    /// Imports a decision table from a DMN 1.3 XML string.
    /// </summary>
    /// <param name="dmnXml">DMN 1.3 XML content.</param>
    /// <returns>Import result containing the table or validation errors.</returns>
    public static DmnImportResult FromDmnXml(string dmnXml)
    {
        return DmnImporter.ImportFromDmnXml(dmnXml);
    }

    /// <summary>
    /// Exports a decision table to a DMN 1.3 XML string.
    /// </summary>
    /// <param name="table">Decision table model to export.</param>
    /// <returns>A DMN 1.3 compliant XML string.</returns>
    public static string ToDmnXml(DecisionTableModel table)
    {
        MGuard.NotNull(table);
        return DmnExporter.ExportToDmnXml(table);
    }

    private static IReadOnlyDictionary<string, object?> ToReadOnlyFacts(
        IEnumerable<KeyValuePair<string, object?>> inputs)
    {
        if (inputs is IReadOnlyDictionary<string, object?> readOnly)
        {
            return readOnly;
        }

        Dictionary<string, object?> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, object?> pair in inputs)
        {
            map[pair.Key] = pair.Value;
        }

        return map;
    }
}
