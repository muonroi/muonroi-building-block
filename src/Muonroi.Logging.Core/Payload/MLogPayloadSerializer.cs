namespace Muonroi.Logging.Payload;

/// <summary>
/// Serializes log payloads into masked, size-bounded JSON. A payload larger than
/// <see cref="MLogPayloadOptions.SerializationLimit"/> stops early and is written again as a sample (the
/// first <see cref="MLogPayloadOptions.SampleArrayItems"/> items of every collection). Failures produce a
/// marker object that never carries the exception message.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards and internal control-flow exceptions.")]
public sealed class MLogPayloadSerializer
{
    private readonly MLogPayloadOptions _options;
    private readonly MLogMasker _masker;
    private readonly JsonSerializerOptions _normal;
    private readonly JsonSerializerOptions _sample;

    /// <summary>Creates a serializer.</summary>
    /// <param name="options">The payload limits.</param>
    /// <param name="masker">The masker applied to sensitive property names and to the final JSON text.</param>
    public MLogPayloadSerializer(MLogPayloadOptions options, MLogMasker masker)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(masker);
        _options = options;
        _masker = masker;
        _normal = CreateOptions(sample: false);
        _sample = CreateOptions(sample: true);
    }

    /// <summary>Longest string kept as-is; longer strings become an omission marker.</summary>
    internal int MaxStringLength => _options.MaxStringLength;

    /// <summary>Serializes <paramref name="value"/> into masked, bounded JSON.</summary>
    /// <param name="value">The payload.</param>
    public MLogJson Serialize(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Type type = value.GetType();
        try
        {
            string? json = TryWrite(value, type, _normal) ?? TryWrite(value, type, _sample);
            if (json == null)
            {
                return Marker(("_omitted", "payload exceeds limit"), ("_type", TypeName(type)));
            }

            string masked = _masker.MaskText(json);
            if (masked == MLogMasker.MaskingFailed)
            {
                return Marker(("_error", MLogMasker.MaskingFailed), ("_type", TypeName(type)));
            }

            return Encoding.UTF8.GetByteCount(masked) <= _options.MaxBytes
                ? new MLogJson(masked)
                : Marker(("_omitted", "payload exceeds limit"), ("_type", TypeName(type)));
        }
        catch (Exception ex)
        {
            string exceptionType = TypeName(ex.GetType());
            MLogSelfDiagnostics.Report("Payload.Serialize", exceptionType, "[message omitted]");
            return Marker(("_error", "Serialization failed"), ("_type", TypeName(type)), ("_exception_type", exceptionType));
        }
    }

    /// <summary>Returns the JSON, or <see langword="null"/> when it exceeds a limit.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Dynamic payload serialization for arbitrary runtime log objects; failures fall back to a safe marker JSON object.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dynamic payload serialization for arbitrary runtime log objects; failures fall back to a safe marker JSON object.")]
    private string? TryWrite(object value, Type type, JsonSerializerOptions serializerOptions)
    {
        var buffer = new BoundedBufferWriter(_options.SerializationLimit);
        try
        {
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = serializerOptions.Encoder, SkipValidation = true }))
            {
                JsonSerializer.Serialize(writer, value, type, serializerOptions);
            }

            return buffer.WrittenCount <= _options.MaxBytes ? Encoding.UTF8.GetString(buffer.WrittenSpan) : null;
        }
        catch (PayloadLimitExceededException)
        {
            // Expected control flow: the caller retries in sample mode or writes the omission marker.
            return null;
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "DefaultJsonTypeInfoResolver is used for arbitrary runtime payload masking; failures are safely caught in Serialize.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "DefaultJsonTypeInfoResolver is used for arbitrary runtime payload masking; failures are safely caught in Serialize.")]
    private JsonSerializerOptions CreateOptions(bool sample)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(MaskSensitiveProperties);

        var serializerOptions = new JsonSerializerOptions
        {
            ReferenceHandler = ReferenceHandler.IgnoreCycles,
            WriteIndented = false,
            MaxDepth = _options.MaxDepth,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = resolver
        };
        serializerOptions.Converters.Add(new MarkerConverterFactory());
        serializerOptions.Converters.Add(new BoundedStringConverter(_options.MaxStringLength));
        if (sample)
        {
            serializerOptions.Converters.Add(new SampleCollectionConverterFactory(_options.SampleArrayItems));
        }

        return serializerOptions;
    }

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Constructs closed MaskedValueConverter<T> for sensitive property masking; errors are safely caught in Serialize.")]
    [UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "Constructs closed MaskedValueConverter<T> for sensitive property masking.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "MaskedValueConverter<T> constructor is preserved on the generic type definition.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "MaskedValueConverter<T> constructor is preserved on the generic type definition.")]
    private void MaskSensitiveProperties(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }

        foreach (JsonPropertyInfo property in typeInfo.Properties)
        {
            if (_masker.IsSensitiveKey(property.Name, out _))
            {
                Type converterType = typeof(MaskedValueConverter<>).MakeGenericType(property.PropertyType);
                if (Activator.CreateInstance(converterType, _masker, property.Name) is not JsonConverter converter)
                {
                    throw new InvalidOperationException($"Could not instantiate masked value converter for '{property.PropertyType.FullName}'.");
                }

                property.CustomConverter = converter;
            }
        }
    }

    private static MLogJson Marker(params (string Name, string Value)[] fields)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach ((string name, string value) in fields)
            {
                writer.WriteString(name, value);
            }

            writer.WriteEndObject();
        }

        return new MLogJson(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    private static string TypeName(Type type) => type.FullName ?? type.Name;

    private sealed class PayloadLimitExceededException()
        : Exception("Payload exceeds the serialization limit.");

    /// <summary>Buffer that aborts serialization once more than <c>limit</c> bytes are committed.</summary>
    [SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Internal control-flow exception for bounded payload serialization.")]
    private sealed class BoundedBufferWriter(int limit) : IBufferWriter<byte>
    {
        private byte[] _buffer = new byte[Math.Clamp(limit, 256, 4096)];

        public int WrittenCount { get; private set; }

        public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, WrittenCount);

        public void Advance(int count)
        {
            WrittenCount += count;
            if (WrittenCount > limit)
            {
                throw new PayloadLimitExceededException();
            }
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Ensure(sizeHint);
            return _buffer.AsMemory(WrittenCount);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Ensure(sizeHint);
            return _buffer.AsSpan(WrittenCount);
        }

        private void Ensure(int sizeHint)
        {
            int required = WrittenCount + Math.Max(sizeHint, 1);
            if (required > limit)
            {
                // Abort before allocating: a large value (base64 of a big byte[]) would grow the buffer first.
                throw new PayloadLimitExceededException();
            }

            if (required > _buffer.Length)
            {
                Array.Resize(ref _buffer, Math.Max(required, _buffer.Length * 2));
            }
        }
    }

    private sealed class MaskedValueConverter<T>(MLogMasker masker, string name) : JsonConverter<T>
    {
        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => default;

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            if (masker.MaskValue(name, value) is string masked)
            {
                writer.WriteStringValue(masked);
            }
            else
            {
                writer.WriteNullValue();
            }
        }
    }

    private sealed class BoundedStringConverter(int maxLength) : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString();

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            if (value.Length > maxLength)
            {
                writer.WriteStringValue($"[OMITTED: string of {value.Length} chars]");
            }
            else
            {
                writer.WriteStringValue(value);
            }
        }

        public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            => writer.WritePropertyName(value);

        public override string ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetString() ?? string.Empty;
    }

    /// <summary>Writes markers for values that must never be serialized (or would block or throw).</summary>
    [SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
    private sealed class MarkerConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) =>
            IsBinary(typeToConvert)
            || typeof(MemberInfo).IsAssignableFrom(typeToConvert)
            || typeof(Delegate).IsAssignableFrom(typeToConvert)
            || typeof(Stream).IsAssignableFrom(typeToConvert)
            || typeof(Task).IsAssignableFrom(typeToConvert)
            || typeToConvert == typeof(CancellationToken)
            || typeToConvert == typeof(IntPtr)
            || typeToConvert == typeof(UIntPtr)
            || IsAsyncEnumerable(typeToConvert);

        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Constructs closed MarkerConverter<T> for runtime payload serialization.")]
        [UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "Constructs closed MarkerConverter<T> for runtime payload serialization.")]
        [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "MarkerConverter<T> has a public parameterless constructor.")]
        [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "MarkerConverter<T> has a public parameterless constructor.")]
        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
        {
            Type converterType = typeof(MarkerConverter<>).MakeGenericType(typeToConvert);
            if (Activator.CreateInstance(converterType) is not JsonConverter converter)
            {
                throw new InvalidOperationException($"Could not instantiate marker converter for '{typeToConvert.FullName}'.");
            }

            return converter;
        }

        private static bool IsBinary(Type type) =>
            type == typeof(byte[]) || type == typeof(Memory<byte>) || type == typeof(ReadOnlyMemory<byte>) || type == typeof(ArraySegment<byte>);

        [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Inspects interfaces of runtime log payload types to avoid enumerating IAsyncEnumerable<T>.")]
        private static bool IsAsyncEnumerable(Type type) =>
            (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
            || Array.Exists(type.GetInterfaces(), static i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>));
    }

    private sealed class MarkerConverter<T> : JsonConverter<T>
    {
        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => default;

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            switch (value)
            {
                case byte[] bytes:
                    writer.WriteStringValue($"[BINARY: {bytes.Length} bytes]");
                    break;
                case Memory<byte> memory:
                    writer.WriteStringValue($"[BINARY: {memory.Length} bytes]");
                    break;
                case ReadOnlyMemory<byte> readOnlyMemory:
                    writer.WriteStringValue($"[BINARY: {readOnlyMemory.Length} bytes]");
                    break;
                case ArraySegment<byte> segment:
                    writer.WriteStringValue($"[BINARY: {segment.Count} bytes]");
                    break;
                case IntPtr pointer:
                    writer.WriteNumberValue(pointer.ToInt64());
                    break;
                case UIntPtr pointer:
                    writer.WriteNumberValue(pointer.ToUInt64());
                    break;
                case Type type:
                    writer.WriteStringValue($"[TYPE: {TypeName(type)}]");
                    break;
                case MemberInfo member:
                    writer.WriteStringValue($"[TYPE: {(member.DeclaringType == null ? member.Name : TypeName(member.DeclaringType) + "." + member.Name)}]");
                    break;
                case Delegate:
                    writer.WriteStringValue("[DELEGATE]");
                    break;
                case Stream:
                    writer.WriteStringValue("[STREAM]");
                    break;
                case Task:
                    writer.WriteStringValue("[TASK]");
                    break;
                case CancellationToken:
                    writer.WriteStringValue("[CANCELLATION_TOKEN]");
                    break;
                default:
                    writer.WriteStringValue("[ASYNC_ENUMERABLE: not enumerated]");
                    break;
            }
        }
    }

    /// <summary>Sample mode: keeps the first items of every collection and notes how many were left out.</summary>
    [SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
    private sealed class SampleCollectionConverterFactory(int items) : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) =>
            typeToConvert != typeof(string) && typeof(IEnumerable).IsAssignableFrom(typeToConvert);

        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Constructs closed SampleCollectionConverter<T> for runtime payload sampling.")]
        [UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "Constructs closed SampleCollectionConverter<T> for runtime payload sampling.")]
        [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "SampleCollectionConverter<T> constructor is preserved.")]
        [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "SampleCollectionConverter<T> constructor is preserved.")]
        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
        {
            Type converterType = typeof(SampleCollectionConverter<>).MakeGenericType(typeToConvert);
            if (Activator.CreateInstance(converterType, items) is not JsonConverter converter)
            {
                throw new InvalidOperationException($"Could not instantiate sample collection converter for '{typeToConvert.FullName}'.");
            }

            return converter;
        }
    }

    private sealed class SampleCollectionConverter<T>(int items) : JsonConverter<T>
    {
        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => default;

        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Serializes runtime collection elements in bounded sample mode; errors are caught in Serialize.")]
        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Serializes runtime collection elements in bounded sample mode; errors are caught in Serialize.")]
        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            if (value is IDictionary dictionary)
            {
                WriteDictionary(writer, dictionary, options);
                return;
            }

            if (value is not IEnumerable sequence)
            {
                writer.WriteNullValue();
                return;
            }

            writer.WriteStartArray();
            int written = 0;
            bool more = false;
            foreach (object? item in sequence)
            {
                if (written == items)
                {
                    more = true;
                    break;
                }

                JsonSerializer.Serialize(writer, item, item?.GetType() ?? typeof(object), options);
                written++;
            }

            if (more)
            {
                int? count = KnownCount(value);
                writer.WriteStringValue(count is int total ? $"[+{total - written} more]" : "[+more]");
            }

            writer.WriteEndArray();
        }

        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Serializes runtime dictionary values in bounded sample mode; errors are caught in Serialize.")]
        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Serializes runtime dictionary values in bounded sample mode; errors are caught in Serialize.")]
        private void WriteDictionary(Utf8JsonWriter writer, IDictionary dictionary, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            int written = 0;
            foreach (DictionaryEntry entry in dictionary)
            {
                if (written == items)
                {
                    writer.WriteNumber("_more", dictionary.Count - written);
                    break;
                }

                writer.WritePropertyName(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty);
                JsonSerializer.Serialize(writer, entry.Value, entry.Value?.GetType() ?? typeof(object), options);
                written++;
            }

            writer.WriteEndObject();
        }

        [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Inspects IReadOnlyCollection<T>.Count on runtime collection when ICollection is not implemented.")]
        private static int? KnownCount(object? value)
        {
            if (value is ICollection collection)
            {
                return collection.Count;
            }

            Type? readOnly = value == null ? null : Array.Find(value.GetType().GetInterfaces(),
                static i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReadOnlyCollection<>));
            return readOnly?.GetProperty(nameof(IReadOnlyCollection<object>.Count))?.GetValue(value) as int?;
        }
    }
}
