namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Abstraction for accumulating and emitting PDF indirect objects in buffered,
/// streaming, or PDF 1.5+ compressed object-stream (<c>/ObjStm</c> + <c>/XRef</c>) modes.
/// </summary>
internal interface IPdfObjectStore
{
    /// <summary>Reserves the next sequential positive PDF indirect object identifier.</summary>
    int ReserveId();

    /// <summary>
    /// Writes the body of indirect object <paramref name="id"/>.
    /// Set <paramref name="isStreamObject"/> to <see langword="true"/> for PDF stream objects
    /// (which ISO 32000-1 §7.5.7 prohibits from being stored inside an <c>/ObjStm</c>).
    /// </summary>
    void WriteObject(int id, Action<PdfObjectBodyWriter> body, bool isStreamObject = false);

    /// <summary>
    /// Emits the cross-reference table/stream, trailer, <c>startxref</c>, and <c>%%EOF</c>
    /// to <paramref name="destination"/> and returns the total number of PDF bytes written.
    /// </summary>
    long FinalizeToStream(Stream destination, int rootId, int infoId, int encryptId = -1, string pdfVersion = "1.7");

    /// <summary>
    /// Finalizes the PDF into a contiguous byte array.
    /// </summary>
    byte[] FinalizeToBytes(int rootId, int infoId, int encryptId = -1, string pdfVersion = "1.7");
}

/// <summary>
/// Writer passed to object-body callbacks in <see cref="IPdfObjectStore.WriteObject"/>.
/// Mirrors <c>OwnedPdfWriter.PdfWriter</c> with Latin-1 text encoding and raw binary writes.
/// </summary>
internal sealed class PdfObjectBodyWriter
{
    private readonly MemoryStream _ms = new();

    /// <summary>Writes Latin-1 encoded PDF syntax tokens without a trailing newline.</summary>
    public void WriteRaw(string text)
    {
        // Most object syntax consists of short dictionary fragments.
        if (text.Length <= 256)
        {
            Span<byte> bytes = stackalloc byte[256];
            int length = Encoding.Latin1.GetBytes(text, bytes);
            _ms.Write(bytes[..length]);
        }
        else
        {
            _ms.Write(Encoding.Latin1.GetBytes(text));
        }
    }

    /// <summary>Writes Latin-1 encoded PDF syntax tokens followed by LF (<c>\n</c>).</summary>
    public void WriteRawLine(string text)
    {
        WriteRaw(text);
        _ms.WriteByte((byte)'\n');
    }

    /// <summary>Writes raw bytes (e.g., compressed or encrypted stream payload).</summary>
    public void WriteBytes(byte[] data) => _ms.Write(data, 0, data.Length);

    /// <summary>Returns a copy of all bytes written to this object body.</summary>
    public byte[] ToBytes() => _ms.ToArray();

    internal ReadOnlySpan<byte> GetWrittenSpan()
    {
        if (_ms.TryGetBuffer(out ArraySegment<byte> segment) && segment.Array is not null)
            return segment.AsSpan();
        return _ms.ToArray();
    }
}

/// <summary>
/// Pure-BCL PDF object store implementing all three <see cref="PdfWriterMode"/> strategies:
/// <list type="bullet">
///   <item><see cref="PdfWriterMode.Buffered"/>: classic sorted-by-ID PDF 1.7 output (byte-for-byte golden compatible).</item>
///   <item><see cref="PdfWriterMode.Streaming"/>: writes indirect objects immediately to the target stream, retaining only <c>(Id, Offset)</c> pairs.</item>
///   <item><see cref="PdfWriterMode.CompressedObjectStreams"/>: ISO 32000-1 §7.5.7 <c>/ObjStm</c> (up to 100 objects/stream) + §7.5.8 binary <c>/XRef</c> stream (<c>/W [1 4 2]</c>).</item>
/// </list>
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly.")]
internal sealed class StreamingPdfObjectStore : IPdfObjectStore
{
    /// <summary>Deterministic sentinel trailer <c>/ID</c> array matching <c>OwnedPdfWriter</c>.</summary>
    internal const string DefaultTrailerId =
        "/ID [<00000000000000000000000000000000><00000000000000000000000000000000>]";

    /// <summary>Maximum number of compressed non-stream objects packed into a single <c>/ObjStm</c>.</summary>
    internal const int MaxObjectsPerObjectStream = 100;

    // %âãÏÓ\n — ISO 32000-1 §7.5.2 binary transport comment (4 bytes >= 0x80).
    private static readonly byte[] BinaryCommentHeader = [0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A];

    private readonly PdfWriterMode _mode;
    private readonly string _trailerId;
    private readonly string _streamingHeaderVersion;

    // Used in Buffered and CompressedObjectStreams modes.
    private readonly List<(int Id, byte[] Data, bool IsStreamObject)>? _bufferedObjects;

    // Used in Streaming mode only (zero object payloads retained in RAM).
    private readonly Stream? _streamingTarget;
    private readonly MemoryStream? _ownedStreamingBuffer;
    private readonly Dictionary<int, long>? _streamingOffsets;
    private long _streamingBytesWritten;
    private int _streamingMaxId;
    private bool _streamingHeaderWritten;

    private int _nextId = 1;
    private bool _finalized;

    /// <summary>
    /// Creates a new <see cref="StreamingPdfObjectStore"/> for the given <paramref name="mode"/>.
    /// </summary>
    /// <param name="mode">Output buffering/compression strategy.</param>
    /// <param name="streamingTarget">
    /// Optional target <see cref="Stream"/> for <see cref="PdfWriterMode.Streaming"/>. When omitted in
    /// streaming mode, an internal <see cref="MemoryStream"/> is used until finalization.
    /// </param>
    /// <param name="pdfVersion">PDF header version written lazily on first object in streaming mode (e.g. "1.7" or "2.0").</param>
    /// <param name="trailerId">Optional custom trailer <c>/ID [...]</c> entry. Defaults to <see cref="DefaultTrailerId"/>.</param>
    public StreamingPdfObjectStore(
        PdfWriterMode mode = PdfWriterMode.Buffered,
        Stream? streamingTarget = null,
        string pdfVersion = "1.7",
        string? trailerId = null)
    {
        _mode = mode;
        _streamingHeaderVersion = string.IsNullOrWhiteSpace(pdfVersion) ? "1.7" : pdfVersion;
        _trailerId = string.IsNullOrWhiteSpace(trailerId) ? DefaultTrailerId : trailerId;

        if (mode == PdfWriterMode.Streaming)
        {
            _streamingOffsets = new Dictionary<int, long>();
            if (streamingTarget is not null)
            {
                _streamingTarget = streamingTarget;
            }
            else
            {
                _ownedStreamingBuffer = new MemoryStream(64 * 1024);
                _streamingTarget = _ownedStreamingBuffer;
            }
        }
        else
        {
            _bufferedObjects = new List<(int Id, byte[] Data, bool IsStreamObject)>();
        }
    }

    /// <summary>Configured writer mode.</summary>
    public PdfWriterMode Mode => _mode;

    // Reserve room for buffered payloads plus object and cross-reference framing.
    // Only the owner of a growable destination can opt into this.
    internal void ReserveBufferedCapacity(MemoryStream buffer)
    {
        if (_mode != PdfWriterMode.Buffered || _bufferedObjects is null) return;
        long estimate = 512L + _bufferedObjects.Count * 48L;
        foreach (var obj in _bufferedObjects) estimate += obj.Data.Length;
        if (estimate > buffer.Capacity && estimate <= Array.MaxLength)
            buffer.Capacity = (int)estimate;
    }

    /// <inheritdoc />
    public int ReserveId() => _nextId++;

    /// <inheritdoc />
    public void WriteObject(int id, Action<PdfObjectBodyWriter> body, bool isStreamObject = false)
    {
        if (_finalized)
            throw new PdfFormatException("PDF-STORE-FINALIZED", "Cannot write objects after the PDF object store has been finalized.");
        if (id <= 0)
            throw new PdfFormatException("PDF-STORE-INVALID-ID", $"PDF object id must be positive, got {id}.");
        if (body is null)
            throw new PdfFormatException("PDF-STORE-NULL-BODY", "PDF object body writer callback cannot be null.");

        if (id >= _nextId)
            _nextId = id + 1;

        var writer = new PdfObjectBodyWriter();
        body(writer);

        if (_mode == PdfWriterMode.Streaming)
        {
            Stream? target = _streamingTarget;
            Dictionary<int, long>? offsets = _streamingOffsets;
            if (target is null || offsets is null)
                throw new PdfFormatException("PDF-STREAM-UNINITIALIZED", "Streaming target stream is not initialized.");

            if (!_streamingHeaderWritten)
            {
                _streamingBytesWritten += WriteHeader(target, _streamingHeaderVersion);
                _streamingHeaderWritten = true;
            }

            offsets[id] = _streamingBytesWritten;
            if (id > _streamingMaxId)
                _streamingMaxId = id;

            _streamingBytesWritten += WriteIndirectObject(target, id, writer.GetWrittenSpan());
            return;
        }

        if (_bufferedObjects is null)
            throw new PdfFormatException("PDF-STORE-UNINITIALIZED", "Buffered object list is not initialized.");

        _bufferedObjects.Add((id, writer.ToBytes(), isStreamObject));
    }

    /// <inheritdoc />
    public long FinalizeToStream(
        Stream destination,
        int rootId,
        int infoId,
        int encryptId = -1,
        string pdfVersion = "1.7")
    {
        if (destination is null)
            throw new PdfFormatException("PDF-STORE-NULL-DEST", "Destination stream cannot be null.");
        if (_finalized)
            throw new PdfFormatException("PDF-STORE-FINALIZED", "PDF object store has already been finalized.");

        _finalized = true;

        return _mode switch
        {
            PdfWriterMode.Buffered => FinalizeBuffered(destination, rootId, infoId, encryptId, pdfVersion),
            PdfWriterMode.Streaming => FinalizeStreaming(destination, rootId, infoId, encryptId, pdfVersion),
            PdfWriterMode.CompressedObjectStreams => FinalizeCompressedObjectStreams(destination, rootId, infoId, encryptId, pdfVersion),
            _ => throw new PdfFormatException("PDF-WRITER-MODE", $"Unsupported PdfWriterMode: {_mode}.")
        };
    }

    /// <inheritdoc />
    public byte[] FinalizeToBytes(
        int rootId,
        int infoId,
        int encryptId = -1,
        string pdfVersion = "1.7")
    {
        if (_mode == PdfWriterMode.Streaming)
        {
            if (_ownedStreamingBuffer is not null)
            {
                FinalizeToStream(_ownedStreamingBuffer, rootId, infoId, encryptId, pdfVersion);
                return _ownedStreamingBuffer.ToArray();
            }

            if (_streamingTarget is MemoryStream externalMemoryStream)
            {
                FinalizeToStream(externalMemoryStream, rootId, infoId, encryptId, pdfVersion);
                return externalMemoryStream.ToArray();
            }

            throw new PdfFormatException(
                "PDF-STREAM-FINALIZE",
                "Cannot call FinalizeToBytes when StreamingPdfObjectStore is bound to an external non-MemoryStream target; call FinalizeToStream instead.");
        }

        using var ms = new MemoryStream(512 * 1024);
        FinalizeToStream(ms, rootId, infoId, encryptId, pdfVersion);
        return ms.ToArray();
    }

    // ── Mode 1: Buffered (classic sorted-by-ID PDF 1.7) ───────────────────────

    private long FinalizeBuffered(
        Stream destination,
        int rootId,
        int infoId,
        int encryptId,
        string pdfVersion)
    {
        List<(int Id, byte[] Data, bool IsStreamObject)>? objects = _bufferedObjects;
        if (objects is null)
            throw new PdfFormatException("PDF-STORE-UNINITIALIZED", "Buffered object list is not initialized.");

        objects.Sort((a, b) => a.Id.CompareTo(b.Id));

        string version = string.IsNullOrWhiteSpace(pdfVersion) ? "1.7" : pdfVersion;
        long bytesWritten = WriteHeader(destination, version);

        var offsets = new Dictionary<int, long>(objects.Count);
        int maxId = 0;

        foreach ((int id, byte[] data, _) in objects)
        {
            offsets[id] = bytesWritten;
            if (id > maxId)
                maxId = id;
            bytesWritten += WriteIndirectObject(destination, id, data);
        }

        bytesWritten += WriteClassicXrefAndTrailer(
            destination,
            bytesWritten,
            offsets,
            maxId,
            rootId,
            infoId,
            encryptId,
            _trailerId);

        return bytesWritten;
    }

    // ── Mode 2: Streaming (objects already written directly to target) ────────

    private long FinalizeStreaming(
        Stream destination,
        int rootId,
        int infoId,
        int encryptId,
        string pdfVersion)
    {
        Stream? target = _streamingTarget;
        Dictionary<int, long>? offsets = _streamingOffsets;
        if (target is null || offsets is null)
            throw new PdfFormatException("PDF-STREAM-UNINITIALIZED", "Streaming target stream is not initialized.");

        if (_ownedStreamingBuffer is null && !ReferenceEquals(destination, target))
        {
            throw new PdfFormatException(
                "PDF-STREAM-MISMATCH",
                "FinalizeToStream destination must match the streaming target stream passed to the constructor.");
        }

        if (!_streamingHeaderWritten)
        {
            string version = string.IsNullOrWhiteSpace(pdfVersion) ? _streamingHeaderVersion : pdfVersion;
            _streamingBytesWritten += WriteHeader(target, version);
            _streamingHeaderWritten = true;
        }

        _streamingBytesWritten += WriteClassicXrefAndTrailer(
            target,
            _streamingBytesWritten,
            offsets,
            _streamingMaxId,
            rootId,
            infoId,
            encryptId,
            _trailerId);

        if (_ownedStreamingBuffer is not null && !ReferenceEquals(destination, _ownedStreamingBuffer))
        {
            _ownedStreamingBuffer.Position = 0;
            _ownedStreamingBuffer.CopyTo(destination);
        }

        return _streamingBytesWritten;
    }

    // ── Mode 3: PDF 1.5+ /ObjStm + /XRef Stream (ISO 32000-1 §7.5.7 & §7.5.8) ─

    private long FinalizeCompressedObjectStreams(
        Stream destination,
        int rootId,
        int infoId,
        int encryptId,
        string pdfVersion)
    {
        List<(int Id, byte[] Data, bool IsStreamObject)>? rawObjects = _bufferedObjects;
        if (rawObjects is null)
            throw new PdfFormatException("PDF-STORE-UNINITIALIZED", "Buffered object list is not initialized.");

        string version = NormalizeMinVersion15(pdfVersion);

        // Deduplicate by object ID (latest write wins) and sort ascending by ID.
        var latestById = new Dictionary<int, (int Id, byte[] Data, bool IsStreamObject)>(rawObjects.Count);
        foreach ((int Id, byte[] Data, bool IsStreamObject) entry in rawObjects)
            latestById[entry.Id] = entry;

        var sortedObjects = new List<(int Id, byte[] Data, bool IsStreamObject)>(latestById.Values);
        sortedObjects.Sort((a, b) => a.Id.CompareTo(b.Id));

        // Partition into top-level objects vs. compressible objects per ISO 32000-1 §7.5.7:
        // - Stream objects MUST stay top-level.
        // - The /Encrypt dictionary MUST NOT be stored inside an object stream.
        var topLevelObjects = new List<(int Id, byte[] Data)>();
        var compressibleObjects = new List<(int Id, byte[] Data)>();

        foreach ((int id, byte[] data, bool isStreamObject) in sortedObjects)
        {
            bool mustStayTopLevel = isStreamObject
                || (encryptId > 0 && id == encryptId)
                || LooksLikeStreamObject(data);

            if (mustStayTopLevel)
                topLevelObjects.Add((id, data));
            else
                compressibleObjects.Add((id, data));
        }

        long bytesWritten = WriteHeader(destination, version);
        var xrefEntries = new Dictionary<int, XrefEntry>(sortedObjects.Count + 4);
        int maxId = 0;

        // 1. Emit top-level objects (streams + /Encrypt)
        foreach ((int id, byte[] data) in topLevelObjects)
        {
            long offset = bytesWritten;
            bytesWritten += WriteIndirectObject(destination, id, data);
            xrefEntries[id] = new XrefEntry(Type: 1, Field2: offset, Field3: 0);
            if (id > maxId)
                maxId = id;
        }

        // 2. Pack non-stream objects into FlateDecode /ObjStm streams (up to 100 objects per /ObjStm)
        for (int batchStart = 0; batchStart < compressibleObjects.Count; batchStart += MaxObjectsPerObjectStream)
        {
            int count = Math.Min(MaxObjectsPerObjectStream, compressibleObjects.Count - batchStart);
            int objStmId = ReserveId();

            using var bodyStream = new MemoryStream(count * 128);
            var headerBuilder = new StringBuilder(count * 12);

            for (int indexInStm = 0; indexInStm < count; indexInStm++)
            {
                (int objId, byte[] rawData) = compressibleObjects[batchStart + indexInStm];
                ReadOnlySpan<byte> trimmedBody = TrimAsciiWhitespace(rawData);

                long relativeOffset = bodyStream.Length;
                if (indexInStm > 0)
                    headerBuilder.Append(' ');

                headerBuilder.Append(objId.ToString(CultureInfo.InvariantCulture));
                headerBuilder.Append(' ');
                headerBuilder.Append(relativeOffset.ToString(CultureInfo.InvariantCulture));

                bodyStream.Write(trimmedBody);
                bodyStream.WriteByte((byte)'\n');

                xrefEntries[objId] = new XrefEntry(Type: 2, Field2: objStmId, Field3: indexInStm);
                if (objId > maxId)
                    maxId = objId;
            }

            headerBuilder.Append('\n');
            byte[] headerBytes = Encoding.ASCII.GetBytes(headerBuilder.ToString());
            int firstOffset = headerBytes.Length;

            byte[] bodyBytes = bodyStream.ToArray();
            byte[] uncompressedObjStm = new byte[headerBytes.Length + bodyBytes.Length];
            Buffer.BlockCopy(headerBytes, 0, uncompressedObjStm, 0, headerBytes.Length);
            Buffer.BlockCopy(bodyBytes, 0, uncompressedObjStm, headerBytes.Length, bodyBytes.Length);

            byte[] compressedObjStm = CompressFlateDecode(uncompressedObjStm);

            long objStmOffset = bytesWritten;
            string objStmHeader = string.Create(
                CultureInfo.InvariantCulture,
                $"{objStmId} 0 obj\n<< /Type /ObjStm /N {count} /First {firstOffset} /Length {compressedObjStm.Length} /Filter /FlateDecode >>\nstream\n");
            bytesWritten += WriteAscii(destination, objStmHeader);
            bytesWritten += WriteSpan(destination, compressedObjStm);
            bytesWritten += WriteAscii(destination, "\nendstream\nendobj\n");

            xrefEntries[objStmId] = new XrefEntry(Type: 1, Field2: objStmOffset, Field3: 0);
            if (objStmId > maxId)
                maxId = objStmId;
        }

        // 3. Emit PDF 1.5+ Cross-Reference Stream (/Type /XRef /W [1 4 2]) including itself
        int xrefObjId = ReserveId();
        long xrefOffset = bytesWritten;
        xrefEntries[xrefObjId] = new XrefEntry(Type: 1, Field2: xrefOffset, Field3: 0);
        if (xrefObjId > maxId)
            maxId = xrefObjId;

        int size = maxId + 1;
        byte[] rawXrefBytes = BuildBinaryXrefTable(size, xrefEntries);
        byte[] compressedXrefBytes = CompressFlateDecode(rawXrefBytes);

        string infoEntry = infoId > 0
            ? string.Create(CultureInfo.InvariantCulture, $" /Info {infoId} 0 R")
            : string.Empty;
        string encryptEntry = encryptId > 0
            ? string.Create(CultureInfo.InvariantCulture, $" /Encrypt {encryptId} 0 R")
            : string.Empty;

        string xrefDict = string.Create(
            CultureInfo.InvariantCulture,
            $"{xrefObjId} 0 obj\n<< /Type /XRef /W [1 4 2] /Size {size} /Root {rootId} 0 R{infoEntry}{encryptEntry} {_trailerId} /Filter /FlateDecode /Length {compressedXrefBytes.Length} >>\nstream\n");
        bytesWritten += WriteAscii(destination, xrefDict);
        bytesWritten += WriteSpan(destination, compressedXrefBytes);
        bytesWritten += WriteAscii(destination, "\nendstream\nendobj\n");

        // Per ISO 32000-1 §7.5.8.2: no classic `trailer` keyword when using an XRef stream.
        bytesWritten += WriteAscii(
            destination,
            string.Create(CultureInfo.InvariantCulture, $"startxref\n{xrefOffset}\n%%EOF\n"));

        return bytesWritten;
    }

    // ── shared low-level writers & helpers ────────────────────────────────────

    private static byte[] BuildBinaryXrefTable(int size, Dictionary<int, XrefEntry> entries)
    {
        // /W [1 4 2] -> 7 bytes per entry:
        //   Byte 0:   entry type (0 = free, 1 = uncompressed top-level, 2 = compressed in /ObjStm)
        //   Bytes 1-4: 4-byte big-endian field 2 (nextFree / byte offset / objStmId)
        //   Bytes 5-6: 2-byte big-endian field 3 (gen / indexInObjStm)
        const int entryWidth = 7;
        byte[] table = new byte[size * entryWidth];

        // Entry 0: free list head (type=0, nextFree=0, gen=65535)
        table[0] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(1, 4), 0u);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(5, 2), 65535);

        for (int id = 1; id < size; id++)
        {
            int pos = id * entryWidth;
            if (entries.TryGetValue(id, out XrefEntry entry))
            {
                if (entry.Field2 < 0 || entry.Field2 > uint.MaxValue)
                {
                    throw new PdfFormatException(
                        "PDF-XREF-OVERFLOW",
                        $"Cross-reference field2 value {entry.Field2} for object {id} exceeds 4-byte unsigned range.");
                }

                if (entry.Field3 < 0 || entry.Field3 > ushort.MaxValue)
                {
                    throw new PdfFormatException(
                        "PDF-XREF-OVERFLOW",
                        $"Cross-reference field3 value {entry.Field3} for object {id} exceeds 2-byte unsigned range.");
                }

                table[pos] = entry.Type;
                BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(pos + 1, 4), (uint)entry.Field2);
                BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(pos + 5, 2), (ushort)entry.Field3);
            }
            else
            {
                table[pos] = 0;
                BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(pos + 1, 4), 0u);
                BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(pos + 5, 2), 65535);
            }
        }

        return table;
    }

    private static long WriteHeader(Stream destination, string pdfVersion)
    {
        long written = WriteAscii(destination, $"%PDF-{pdfVersion}\n");
        written += WriteSpan(destination, BinaryCommentHeader);
        return written;
    }

    private static long WriteIndirectObject(Stream destination, int id, ReadOnlySpan<byte> body)
    {
        long written = WriteAscii(destination, string.Create(CultureInfo.InvariantCulture, $"{id} 0 obj\n"));
        written += WriteSpan(destination, body);
        if (body.Length > 0 && body[^1] != (byte)'\n')
        {
            destination.WriteByte((byte)'\n');
            written++;
        }

        written += WriteAscii(destination, "endobj\n");
        return written;
    }

    private static long WriteClassicXrefAndTrailer(
        Stream destination,
        long xrefPos,
        Dictionary<int, long> offsets,
        int maxId,
        int rootId,
        int infoId,
        int encryptId,
        string trailerId)
    {
        long written = 0;
        written += WriteAscii(destination, "xref\n");
        written += WriteAscii(destination, string.Create(CultureInfo.InvariantCulture, $"0 {maxId + 1}\n"));
        written += WriteAscii(destination, "0000000000 65535 f \n");

        for (int i = 1; i <= maxId; i++)
        {
            if (offsets.TryGetValue(i, out long off))
                written += WriteAscii(destination, string.Create(CultureInfo.InvariantCulture, $"{off:D10} 00000 n \n"));
            else
                written += WriteAscii(destination, "0000000000 65535 f \n");
        }

        written += WriteAscii(destination, "trailer\n");
        string infoEntry = infoId > 0
            ? string.Create(CultureInfo.InvariantCulture, $" /Info {infoId} 0 R")
            : string.Empty;
        string encryptEntry = encryptId > 0
            ? string.Create(CultureInfo.InvariantCulture, $" /Encrypt {encryptId} 0 R")
            : string.Empty;
        written += WriteAscii(
            destination,
            string.Create(CultureInfo.InvariantCulture, $"<< /Size {maxId + 1} /Root {rootId} 0 R{infoEntry}{encryptEntry} {trailerId} >>\n"));
        written += WriteAscii(destination, "startxref\n");
        written += WriteAscii(destination, string.Create(CultureInfo.InvariantCulture, $"{xrefPos}\n"));
        written += WriteAscii(destination, "%%EOF\n");
        return written;
    }

    private static long WriteAscii(Stream destination, string text)
    {
        if (text.Length > 256)
            return WriteSpan(destination, Encoding.ASCII.GetBytes(text));

        Span<byte> bytes = stackalloc byte[256];
        int length = Encoding.ASCII.GetBytes(text, bytes);
        return WriteSpan(destination, bytes[..length]);
    }

    private static long WriteSpan(Stream destination, ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
            return 0;
        destination.Write(data);
        return data.Length;
    }

    private static byte[] CompressFlateDecode(byte[] data)
    {
        using var output = new MemoryStream(data.Length / 2 + 64);
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(data, 0, data.Length);
        return output.ToArray();
    }

    private static bool LooksLikeStreamObject(byte[] data)
    {
        ReadOnlySpan<byte> span = data;
        int streamIdx = span.IndexOf(">>\nstream\n"u8);
        if (streamIdx < 0)
            streamIdx = span.IndexOf(">>\r\nstream\r\n"u8);
        if (streamIdx < 0)
            streamIdx = span.IndexOf(">>\r\nstream\n"u8);
        if (streamIdx < 0)
            return false;
        return span.Slice(streamIdx).IndexOf("endstream"u8) >= 0;
    }

    private static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        int start = 0;
        int end = span.Length;
        while (start < end && IsAsciiWhitespace(span[start]))
            start++;
        while (end > start && IsAsciiWhitespace(span[end - 1]))
            end--;
        return span.Slice(start, end - start);
    }

    private static bool IsAsciiWhitespace(byte b) =>
        b is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t';

    private static string NormalizeMinVersion15(string pdfVersion)
    {
        if (string.IsNullOrWhiteSpace(pdfVersion))
            return "1.7";

        if (double.TryParse(pdfVersion, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            && parsed < 1.5d)
        {
            return "1.5";
        }

        return pdfVersion;
    }

    private readonly record struct XrefEntry(byte Type, long Field2, int Field3);
}
