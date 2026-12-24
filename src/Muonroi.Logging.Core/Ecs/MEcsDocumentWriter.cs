using System.Text.Encodings.Web;

namespace Muonroi.Logging.Ecs;

/// <summary>
/// Writes one log record as one Elastic Common Schema document (a single JSON line). Fields ECS defines are
/// written under their ECS names; everything else goes under <c>extra</c>: scalars and arrays of scalars as
/// strings in <c>extra.&lt;key&gt;</c> (<c>.</c> → <c>_</c>), JSON objects and arrays of objects in
/// <c>extra.data.&lt;key&gt;</c>. A path therefore keeps one JSON type across records, so Elasticsearch never
/// rejects a document for a type change. Uses <see cref="Utf8JsonWriter"/> only (no reflection serializer):
/// trim/AOT safe.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
public sealed class MEcsDocumentWriter
{
    private const string OriginalFormat = "{OriginalFormat}";

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false
    };

    private static readonly HashSet<string> ReservedExtraNames = new(StringComparer.Ordinal)
    {
        MEcsFields.ExtraData, MEcsFields.ExtraAudit, MEcsFields.ExtraMessageTemplate, MEcsFields.ExtraCorrelationId,
        "event_category", "event_kind", "event_outcome"
    };

    private static readonly string HostName = Environment.MachineName;
    private static readonly int ProcessId = Environment.ProcessId;

    private readonly MLogMasker _masker;
    private readonly string? _serviceName;
    private readonly string? _serviceVersion;
    private readonly string? _serviceEnvironment;

    /// <summary>Creates a writer.</summary>
    /// <param name="options">Service identity.</param>
    /// <param name="masker">Masks messages, exception text and string values (defence in depth for raw <c>ILogger</c> state).</param>
    public MEcsDocumentWriter(MEcsOptions options, MLogMasker masker)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(masker);
        _masker = masker;
        Assembly? entry = Assembly.GetEntryAssembly();
        _serviceName = options.ServiceName ?? entry?.GetName().Name;
        _serviceVersion = options.ServiceVersion ?? entry?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        _serviceEnvironment = options.ServiceEnvironment;
    }

    /// <summary>Writes <paramref name="record"/> as one ECS JSON object.</summary>
    /// <param name="record">The record.</param>
    /// <param name="writer">The JSON writer.</param>
    public void Write(in MEcsLogRecord record, Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Document document = Collect(record);

        writer.WriteStartObject();
        writer.WriteString(MEcsFields.Timestamp, document.Timestamp.ToUniversalTime());
        writer.WriteString(MEcsFields.LogLevel, LevelName(record.Level));
        writer.WriteString(MEcsFields.Message, _masker.MaskText(record.Message ?? string.Empty));
        writer.WriteString(MEcsFields.EcsVersionField, MEcsFields.EcsVersion);

        WriteError(writer, record.Exception, document.ErrorCode);
        WriteEvent(writer, document);
        WriteExtra(writer, document);

        writer.WriteStartObject("host");
        writer.WriteString("name", HostName);
        writer.WriteEndObject();

        writer.WriteStartObject("log");
        writer.WriteString("logger", record.Category);
        WriteOrigin(writer, document);
        writer.WriteEndObject();

        WriteSingle(writer, "organization", "id", document.OrganizationId);

        writer.WriteStartObject("process");
        writer.WriteNumber("pid", ProcessId);
        writer.WriteEndObject();

        if (_serviceName != null || _serviceVersion != null || _serviceEnvironment != null)
        {
            writer.WriteStartObject("service");
            WriteIfPresent(writer, "environment", _serviceEnvironment);
            WriteIfPresent(writer, "name", _serviceName);
            WriteIfPresent(writer, "version", _serviceVersion);
            writer.WriteEndObject();
        }

        WriteSingle(writer, "span", "id", document.SpanId);
        WriteSingle(writer, "trace", "id", document.TraceId);
        WriteSingle(writer, "user", "id", document.UserId);
        writer.WriteEndObject();
    }

    /// <summary>Formats <paramref name="record"/> as one JSON line without a trailing newline.</summary>
    /// <param name="record">The record.</param>
    public string Format(in MEcsLogRecord record)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            Write(record, writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Options for a <see cref="Utf8JsonWriter"/> that writes ECS documents.</summary>
    public static JsonWriterOptions JsonOptions => WriterOptions;

    private Document Collect(in MEcsLogRecord record)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var destructuredKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> pair in record.Properties ?? [])
        {
            // MEL keeps the capture operator in the key ("{@Request}" arrives as "@Request").
            string key = pair.Key;
            if (key.Length > 1 && key[0] is '@' or '$')
            {
                if (key[0] == '@')
                {
                    destructuredKeys.Add(key[1..]);
                }

                key = key[1..];
            }

            values[key] = pair.Value;
        }

        var document = new Document { Timestamp = record.Timestamp };
        string? template = record.MessageTemplate ?? (values.TryGetValue(OriginalFormat, out object? format) ? format as string : null);
        HashSet<string> destructured = DestructuredNames(template);
        destructured.UnionWith(destructuredKeys);
        document.IsAudit = values.TryGetValue(LogPropertyConventions.EventKind, out object? kind) && kind is "audit";
        if (template != null)
        {
            document.Extra[MEcsFields.ExtraMessageTemplate] = _masker.MaskTemplate(template);
        }

        foreach ((string key, object? value) in values)
        {
            if (!MapWellKnown(document, key, value))
            {
                AddExtra(document, key, value, destructured.Contains(key));
            }
        }

        return document;
    }

    /// <summary>Maps a property that has an ECS field (or a fixed extra slot). Returns false for any other key.</summary>
    private bool MapWellKnown(Document document, string key, object? value)
    {
        switch (key)
        {
            case OriginalFormat:
                return true;
            case LogPropertyConventions.EventCreated:
                if (TryTimestamp(value, out DateTimeOffset created))
                {
                    document.Timestamp = created;
                }

                return true;
            case LogPropertyConventions.TenantId:
                document.OrganizationId = Text(value);
                return true;
            case LogPropertyConventions.UserId:
                document.UserId = Text(value);
                return true;
            case LogPropertyConventions.TraceId:
                document.TraceId = Text(value);
                return true;
            case LogPropertyConventions.SpanId:
                document.SpanId = Text(value);
                return true;
            case LogPropertyConventions.CorrelationId:
                document.Extra[MEcsFields.ExtraCorrelationId] = Text(value);
                return true;
            case LogPropertyConventions.EventKind:
                string? kind = Text(value);
                if (document.IsAudit)
                {
                    document.EventKind = MEcsFields.AuditEventKind;
                }
                else if (kind != null && MEcsFields.EventKindValues.Contains(kind))
                {
                    document.EventKind = kind;
                }
                else
                {
                    document.Extra["event_kind"] = kind;
                }

                return true;
            case LogPropertyConventions.EventCategory:
                // Muonroi uses "business", which is not an allowed ECS event.category value.
                document.Extra["event_category"] = Text(value);
                return true;
            case "CallerMemberName":
                document.OriginFunction = Text(value);
                return true;
            case "CallerFilePath":
                document.OriginFile = Text(value);
                return true;
            case "CallerLineNumber" when value is int line:
                document.OriginLine = line;
                return true;
            case "ErrorCode" or LogPropertyConventions.ErrorCode:
                document.ErrorCode = Text(value);
                return true;
            case LogPropertyConventions.EventOutcome:
                string? outcome = Text(value);
                if (outcome != null && MEcsFields.EventOutcomeValues.Contains(outcome))
                {
                    document.EventOutcome = outcome;
                }
                else
                {
                    document.Extra["event_outcome"] = outcome;
                }

                return true;
        }

        if (!document.IsAudit)
        {
            return false;
        }

        switch (key)
        {
            case "AuditAction":
                document.EventAction = Text(value);
                return true;
            case "IsSuccess":
                document.EventOutcome = value is bool success ? (success ? "success" : "failure") : "unknown";
                return true;
            case "ObjectType":
                document.Audit["object_type"] = Text(value);
                return true;
            case "ObjectId":
                document.Audit["object_id"] = Text(value);
                return true;
            case "PreviousStatus":
                document.Audit["previous_status"] = Text(value);
                return true;
            case "NewStatus":
                document.Audit["new_status"] = Text(value);
                return true;
            default:
                return false;
        }
    }

    private void AddExtra(Document document, string key, object? value, bool destructured)
    {
        string name = key.Replace('.', '_');
        if (ReservedExtraNames.Contains(name))
        {
            name += "_value";
        }

        if (_masker.IsSensitiveKey(key, out _))
        {
            document.Extra[name] = _masker.MaskValue(key, value);
            return;
        }

        switch (value)
        {
            case null:
                document.Extra[name] = null;
                return;
            case MLogJson json:
                // Masked again: an adapter (Serilog) can hand over JSON that never went through MLogDetach.
                AddJson(document, name, _masker.MaskText(json.Json), report: true);
                return;
            case string text when destructured && text.Length > 1 && text[0] is '{' or '[':
                AddJson(document, name, _masker.MaskText(text), report: false);
                return;
            default:
                document.Extra[name] = _masker.MaskText(ScalarText(value));
                return;
        }
    }

    /// <summary>The invariant text of a scalar: extra scalars are always strings, so a path never changes type.</summary>
    private static string ScalarText(object value) => value switch
    {
        string text => text,
        bool flag => flag ? "true" : "false",
        DateTimeOffset offset => offset.ToString("O", CultureInfo.InvariantCulture),
        DateTime dateTime => dateTime.ToString("O", CultureInfo.InvariantCulture),
        TimeSpan span => span.ToString("c", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
    };

    private static void AddJson(Document document, string name, string json, bool report)
    {
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(json);
            JsonElement root = parsed.RootElement;
            switch (root.ValueKind)
            {
                case JsonValueKind.Object:
                    document.Data[name] = root.Clone();
                    break;
                case JsonValueKind.Array when root.EnumerateArray().All(static e => e.ValueKind == JsonValueKind.Object):
                    document.Data[name] = root.Clone();
                    break;
                case JsonValueKind.Array when root.EnumerateArray().All(static e => e.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)):
                    // An array of scalars is a multi-valued scalar: strings under extra, like any other scalar.
                    document.Extra[name] = root.EnumerateArray().Select(JsonText).ToArray();
                    break;
                case JsonValueKind.Array:
                    // Mixed arrays have no stable mapping: keep them as text.
                    document.Extra[name] = json;
                    break;
                default:
                    document.Extra[name] = JsonText(root);
                    break;
            }
        }
        catch (JsonException ex)
        {
            // Not JSON after all: keep the text as a scalar. Expected for a destructured string such as "{x}".
            if (report)
            {
                MLogSelfDiagnostics.Report("Ecs.Json", ex.GetType().FullName ?? nameof(JsonException), $"invalid JSON for '{name}'");
            }

            document.Extra[name] = json;
        }
    }

    private void WriteError(Utf8JsonWriter writer, Exception? exception, string? errorCode)
    {
        if (exception == null && errorCode == null)
        {
            return;
        }

        writer.WriteStartObject("error");
        WriteIfPresent(writer, "code", errorCode);
        if (exception != null)
        {
            writer.WriteString("message", _masker.MaskText(exception.Message));
            writer.WriteString("stack_trace", _masker.MaskText(exception.ToString()));
            writer.WriteString("type", exception.GetType().FullName ?? exception.GetType().Name);
        }

        writer.WriteEndObject();
    }

    private static void WriteEvent(Utf8JsonWriter writer, Document document)
    {
        if (document.EventAction == null && document.EventKind == null && document.EventOutcome == null)
        {
            return;
        }

        writer.WriteStartObject("event");
        WriteIfPresent(writer, "action", document.EventAction);
        WriteIfPresent(writer, "kind", document.EventKind);
        WriteIfPresent(writer, "outcome", document.EventOutcome);
        writer.WriteEndObject();
    }

    private static void WriteExtra(Utf8JsonWriter writer, Document document)
    {
        if (document.Extra.Count == 0 && document.Data.Count == 0 && document.Audit.Count == 0)
        {
            return;
        }

        writer.WriteStartObject(MEcsFields.Extra);
        if (document.Audit.Count > 0)
        {
            writer.WriteStartObject(MEcsFields.ExtraAudit);
            foreach ((string key, string? value) in document.Audit)
            {
                WriteValue(writer, key, value);
            }

            writer.WriteEndObject();
        }

        if (document.Data.Count > 0)
        {
            writer.WriteStartObject(MEcsFields.ExtraData);
            foreach ((string key, JsonElement value) in document.Data)
            {
                writer.WritePropertyName(key);
                value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        foreach ((string key, object? value) in document.Extra)
        {
            WriteValue(writer, key, value);
        }

        writer.WriteEndObject();
    }

    private static void WriteOrigin(Utf8JsonWriter writer, Document document)
    {
        if (document.OriginFunction == null && document.OriginFile == null && document.OriginLine == null)
        {
            return;
        }

        writer.WriteStartObject("origin");
        if (document.OriginFile != null || document.OriginLine != null)
        {
            writer.WriteStartObject("file");
            if (document.OriginLine is int line)
            {
                writer.WriteNumber("line", line);
            }

            WriteIfPresent(writer, "name", document.OriginFile);
            writer.WriteEndObject();
        }

        WriteIfPresent(writer, "function", document.OriginFunction);
        writer.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter writer, string name, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNull(name);
                break;
            case string text:
                writer.WriteString(name, text);
                break;
            case bool flag:
                writer.WriteBoolean(name, flag);
                break;
            case string?[] items:
                writer.WriteStartArray(name);
                foreach (string? item in items)
                {
                    writer.WriteStringValue(item);
                }

                writer.WriteEndArray();
                break;
            case DateTimeOffset offset:
                writer.WriteString(name, offset);
                break;
            case DateTime dateTime:
                writer.WriteString(name, dateTime);
                break;
            case Guid guid:
                writer.WriteString(name, guid);
                break;
            case byte or sbyte or short or ushort or int or uint or long:
                writer.WriteNumber(name, Convert.ToInt64(value, CultureInfo.InvariantCulture));
                break;
            case ulong unsigned:
                writer.WriteNumber(name, unsigned);
                break;
            case float or double:
                double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (double.IsFinite(number))
                {
                    writer.WriteNumber(name, number);
                }
                else
                {
                    writer.WriteString(name, number.ToString(CultureInfo.InvariantCulture));
                }

                break;
            case decimal money:
                writer.WriteNumber(name, money);
                break;
            default:
                writer.WriteString(name, Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
        }
    }

    private static string? JsonText(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Null => null,
        _ => element.GetRawText()
    };

    private static void WriteSingle(Utf8JsonWriter writer, string objectName, string property, string? value)
    {
        if (value == null)
        {
            return;
        }

        writer.WriteStartObject(objectName);
        writer.WriteString(property, value);
        writer.WriteEndObject();
    }

    private static void WriteIfPresent(Utf8JsonWriter writer, string name, string? value)
    {
        if (value != null)
        {
            writer.WriteString(name, value);
        }
    }

    private string? Text(object? value) => value == null
        ? null
        : _masker.MaskText(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);

    private static bool TryTimestamp(object? value, out DateTimeOffset timestamp)
    {
        switch (value)
        {
            case DateTimeOffset offset:
                timestamp = offset;
                return true;
            case DateTime dateTime:
                timestamp = new DateTimeOffset(dateTime.ToUniversalTime());
                return true;
            case string text:
                return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out timestamp);
            default:
                timestamp = default;
                return false;
        }
    }

    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "trace",
        LogLevel.Debug => "debug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warn",
        LogLevel.Error => "error",
        LogLevel.Critical => "fatal",
        _ => "none"
    };

    /// <summary>Placeholder names written with <c>@</c> (destructured) in <paramref name="template"/>.</summary>
    private static HashSet<string> DestructuredNames(string? template)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (template == null)
        {
            return names;
        }

        int index = template.IndexOf("{@", StringComparison.Ordinal);
        while (index >= 0)
        {
            int end = template.IndexOfAny(['}', ':', ','], index + 2);
            if (end < 0)
            {
                break;
            }

            names.Add(template[(index + 2)..end]);
            index = template.IndexOf("{@", end, StringComparison.Ordinal);
        }

        return names;
    }

    private sealed class Document
    {
        public DateTimeOffset Timestamp { get; set; }

        public bool IsAudit { get; set; }

        public string? OrganizationId { get; set; }

        public string? UserId { get; set; }

        public string? TraceId { get; set; }

        public string? SpanId { get; set; }

        public string? EventKind { get; set; }

        public string? EventAction { get; set; }

        public string? EventOutcome { get; set; }

        public string? ErrorCode { get; set; }

        public string? OriginFunction { get; set; }

        public string? OriginFile { get; set; }

        public int? OriginLine { get; set; }

        public SortedDictionary<string, object?> Extra { get; } = new(StringComparer.Ordinal);

        public SortedDictionary<string, JsonElement> Data { get; } = new(StringComparer.Ordinal);

        public SortedDictionary<string, string?> Audit { get; } = new(StringComparer.Ordinal);
    }
}
