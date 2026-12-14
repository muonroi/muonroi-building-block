namespace Muonroi.Logging.Ecs;

/// <summary>A provider-neutral log record that <see cref="MEcsDocumentWriter"/> turns into one ECS document.</summary>
/// <param name="Timestamp">The time of the call; replaced by an <c>event.created</c> property when present.</param>
/// <param name="Level">The log level.</param>
/// <param name="Category">The logger category, written as <c>log.logger</c>.</param>
/// <param name="Message">The rendered message.</param>
/// <param name="MessageTemplate">The message template, or <see langword="null"/> to use the <c>{OriginalFormat}</c> property.</param>
/// <param name="Exception">The exception, if any.</param>
/// <param name="Properties">Scope values and message args; a later key wins over an earlier one.</param>
public readonly record struct MEcsLogRecord(
    DateTimeOffset Timestamp,
    LogLevel Level,
    string Category,
    string Message,
    string? MessageTemplate,
    Exception? Exception,
    IReadOnlyList<KeyValuePair<string, object?>> Properties);
