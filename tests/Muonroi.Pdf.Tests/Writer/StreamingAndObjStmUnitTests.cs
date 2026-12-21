namespace Muonroi.Pdf.Tests.Writer;

/// <summary>
/// Unit tests for <see cref="StreamingPdfObjectStore"/> covering <see cref="PdfWriterMode.Buffered"/>,
/// <see cref="PdfWriterMode.Streaming"/>, and <see cref="PdfWriterMode.CompressedObjectStreams"/>
/// (ISO 32000-1 §7.5.7 <c>/ObjStm</c> + §7.5.8 <c>/XRef</c> stream).
/// </summary>
public sealed class StreamingAndObjStmUnitTests
{
    [Fact]
    public void BufferedMode_EmitsSortedObjectsAndExactClassicXrefOffsets()
    {
        var store = new StreamingPdfObjectStore(PdfWriterMode.Buffered);

        int id1 = store.ReserveId(); // 1 - Catalog
        int id2 = store.ReserveId(); // 2 - Pages
        int id3 = store.ReserveId(); // 3 - Page
        int id4 = store.ReserveId(); // 4 - Info

        // Intentionally write out of ID order to verify Buffered mode sorts ascending by ID.
        store.WriteObject(id4, w => w.WriteRawLine("<< /Producer (Muonroi.Pdf) >>"));
        store.WriteObject(id2, w => w.WriteRawLine($"<< /Type /Pages /Kids [ {id3} 0 R ] /Count 1 >>"));
        store.WriteObject(id1, w => w.WriteRawLine($"<< /Type /Catalog /Pages {id2} 0 R >>"));
        store.WriteObject(id3, w => w.WriteRawLine($"<< /Type /Page /Parent {id2} 0 R /MediaBox [0 0 595 842] >>"));

        byte[] pdf = store.FinalizeToBytes(rootId: id1, infoId: id4);
        string latin1 = Encoding.Latin1.GetString(pdf);

        Assert.StartsWith("%PDF-1.7\n", latin1, StringComparison.Ordinal);
        Assert.Equal(0x25, pdf[9]);
        Assert.Equal(0xE2, pdf[10]);
        Assert.Equal(0xE3, pdf[11]);
        Assert.Equal(0xCF, pdf[12]);
        Assert.Equal(0xD3, pdf[13]);

        // Verify objects are emitted in ascending ID order.
        int pos1 = latin1.IndexOf("1 0 obj\n", StringComparison.Ordinal);
        int pos2 = latin1.IndexOf("2 0 obj\n", StringComparison.Ordinal);
        int pos3 = latin1.IndexOf("3 0 obj\n", StringComparison.Ordinal);
        int pos4 = latin1.IndexOf("4 0 obj\n", StringComparison.Ordinal);
        Assert.True(pos1 > 0 && pos1 < pos2 && pos2 < pos3 && pos3 < pos4,
            "Buffered mode must emit objects sorted ascending by ID.");

        // Verify exact classic xref offsets and startxref.
        AssertClassicXrefOffsetsExact(pdf, expectedObjectIds: [1, 2, 3, 4]);
        Assert.Contains($"/Size 5 /Root {id1} 0 R /Info {id4} 0 R", latin1, StringComparison.Ordinal);
        Assert.Contains(StreamingPdfObjectStore.DefaultTrailerId, latin1, StringComparison.Ordinal);
        Assert.EndsWith("%%EOF\n", latin1, StringComparison.Ordinal);
    }

    [Fact]
    public void StreamingMode_WritesIncrementallyToNonSeekableStreamBeforeFinalize_WithExactXrefOffsets()
    {
        using var trackingStream = new TrackingNonSeekableStream();
        var store = new StreamingPdfObjectStore(PdfWriterMode.Streaming, trackingStream);

        int catalogId = store.ReserveId();
        int pagesId = store.ReserveId();
        int pageId = store.ReserveId();
        int contentId = store.ReserveId();
        int infoId = store.ReserveId();

        // Header must be written lazily on the first WriteObject, NOT in the constructor.
        Assert.Equal(0, trackingStream.BytesWritten);
        Assert.Equal(0, trackingStream.WriteCallCount);

        store.WriteObject(contentId, w =>
        {
            byte[] compressed = CompressZlib("BT /F0 12 Tf 72 720 Td (Hello Stream) Tj ET"u8.ToArray());
            w.WriteRawLine($"<< /Length {compressed.Length} /Filter /FlateDecode >>");
            w.WriteRawLine("stream");
            w.WriteBytes(compressed);
            w.WriteRawLine("\nendstream");
        }, isStreamObject: true);

        long afterContent = trackingStream.BytesWritten;
        Assert.True(afterContent > 15, "First WriteObject must flush PDF header + object body immediately.");

        store.WriteObject(pageId, w => w.WriteRawLine($"<< /Type /Page /Parent {pagesId} 0 R /Contents {contentId} 0 R >>"));
        long afterPage = trackingStream.BytesWritten;
        Assert.True(afterPage > afterContent, "Second WriteObject must flush incrementally before FinalizeToStream.");

        store.WriteObject(pagesId, w => w.WriteRawLine($"<< /Type /Pages /Kids [ {pageId} 0 R ] /Count 1 >>"));
        long afterPages = trackingStream.BytesWritten;
        Assert.True(afterPages > afterPage);

        store.WriteObject(catalogId, w => w.WriteRawLine($"<< /Type /Catalog /Pages {pagesId} 0 R >>"));
        long afterCatalog = trackingStream.BytesWritten;
        Assert.True(afterCatalog > afterPages);

        store.WriteObject(infoId, w => w.WriteRawLine("<< /Producer (Muonroi.Pdf) >>"));
        long afterInfo = trackingStream.BytesWritten;
        Assert.True(afterInfo > afterCatalog);

        long totalReturned = store.FinalizeToStream(trackingStream, rootId: catalogId, infoId: infoId);
        Assert.Equal(trackingStream.BytesWritten, totalReturned);
        Assert.True(totalReturned > afterInfo, "FinalizeToStream must append xref + trailer + startxref + %%EOF.");

        byte[] pdf = trackingStream.ToArray();
        Assert.Equal(totalReturned, pdf.LongLength);

        string latin1 = Encoding.Latin1.GetString(pdf);
        Assert.StartsWith("%PDF-1.7\n", latin1, StringComparison.Ordinal);
        AssertClassicXrefOffsetsExact(pdf, expectedObjectIds: [1, 2, 3, 4, 5]);
        Assert.Contains($"/Root {catalogId} 0 R /Info {infoId} 0 R", latin1, StringComparison.Ordinal);
    }

    [Fact]
    public void CompressedObjectStreams_EmitsObjStmAndXRefStream_KeepsEncryptOutside_CompressesSmaller_AndRoundTripsEveryObject()
    {
        // Build identical logical document in Buffered vs CompressedObjectStreams modes.
        var bufferedStore = new StreamingPdfObjectStore(PdfWriterMode.Buffered);
        var compressedStore = new StreamingPdfObjectStore(PdfWriterMode.CompressedObjectStreams);

        var expectedBodies = new Dictionary<int, string>();

        int catalogId = ReserveBoth(bufferedStore, compressedStore);
        int pagesId = ReserveBoth(bufferedStore, compressedStore);
        int infoId = ReserveBoth(bufferedStore, compressedStore);
        int encryptId = ReserveBoth(bufferedStore, compressedStore);
        int streamId = ReserveBoth(bufferedStore, compressedStore);

        // Add 125 dictionary objects (> 100) to verify multi-ObjStm chunking (100 + 25) and size reduction.
        var pageIds = new List<int>(125);
        for (int i = 0; i < 125; i++)
            pageIds.Add(ReserveBoth(bufferedStore, compressedStore));

        string catalogBody = $"<< /Type /Catalog /Pages {pagesId} 0 R /Lang (vi-VN) >>";
        WriteBoth(bufferedStore, compressedStore, catalogId, catalogBody, isStream: false);
        expectedBodies[catalogId] = catalogBody;

        string kidsJoined = string.Join(" ", pageIds.Select(id => $"{id} 0 R"));
        string pagesBody = $"<< /Type /Pages /Kids [ {kidsJoined} ] /Count {pageIds.Count} >>";
        WriteBoth(bufferedStore, compressedStore, pagesId, pagesBody, isStream: false);
        expectedBodies[pagesId] = pagesBody;

        string infoBody = "<< /Producer (Muonroi.Pdf) /Title (Compressed Object Streams Verification) >>";
        WriteBoth(bufferedStore, compressedStore, infoId, infoBody, isStream: false);
        expectedBodies[infoId] = infoBody;

        string encryptBody = "<< /Filter /Standard /V 4 /R 4 /Length 128 /P -3904 /O <00> /U <00> >>";
        WriteBoth(bufferedStore, compressedStore, encryptId, encryptBody, isStream: false);

        byte[] contentPayload = CompressZlib("q 1 0 0 1 0 0 cm Q"u8.ToArray());
        Action<PdfObjectBodyWriter> writeStream = w =>
        {
            w.WriteRawLine($"<< /Length {contentPayload.Length} /Filter /FlateDecode >>");
            w.WriteRawLine("stream");
            w.WriteBytes(contentPayload);
            w.WriteRawLine("\nendstream");
        };
        bufferedStore.WriteObject(streamId, writeStream, isStreamObject: true);
        compressedStore.WriteObject(streamId, writeStream, isStreamObject: true);

        for (int i = 0; i < pageIds.Count; i++)
        {
            int pid = pageIds[i];
            string pageBody = $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 595.28 841.89] /Contents {streamId} 0 R /Resources << /ProcSet [/PDF /Text] >> >>";
            WriteBoth(bufferedStore, compressedStore, pid, pageBody, isStream: false);
            expectedBodies[pid] = pageBody;
        }

        byte[] bufferedPdf = bufferedStore.FinalizeToBytes(catalogId, infoId, encryptId);
        byte[] compressedPdf = compressedStore.FinalizeToBytes(catalogId, infoId, encryptId);

        Assert.True(
            compressedPdf.Length < bufferedPdf.Length,
            $"CompressedObjectStreams ({compressedPdf.Length} bytes) should be smaller than Buffered ({bufferedPdf.Length} bytes).");

        string latin1 = Encoding.Latin1.GetString(compressedPdf);

        // Must emit /ObjStm and /XRef /W [1 4 2], and MUST NOT emit classic xref or trailer keywords.
        Assert.Contains("/Type /ObjStm", latin1, StringComparison.Ordinal);
        Assert.Contains("/Type /XRef /W [1 4 2]", latin1, StringComparison.Ordinal);
        Assert.Contains($"/Encrypt {encryptId} 0 R", latin1, StringComparison.Ordinal);
        Assert.DoesNotContain("\nxref\n", latin1, StringComparison.Ordinal);
        Assert.DoesNotContain("\ntrailer\n", latin1, StringComparison.Ordinal);

        // Verify /Encrypt and the stream object remain uncompressed top-level indirect objects.
        Assert.Contains($"{encryptId} 0 obj\n{encryptBody}", latin1, StringComparison.Ordinal);
        Assert.Contains($"{streamId} 0 obj\n<< /Length {contentPayload.Length} /Filter /FlateDecode >>", latin1, StringComparison.Ordinal);

        // Parse startxref -> locate /XRef object -> inflate binary /XRef table (/W [1 4 2]).
        long xrefOffset = ParseStartXrefOffset(latin1);
        string xrefPrefix = Encoding.Latin1.GetString(compressedPdf, (int)xrefOffset, Math.Min(256, compressedPdf.Length - (int)xrefOffset));
        Match xrefObjHeader = Regex.Match(xrefPrefix, @"^(\d+) 0 obj\n<< /Type /XRef /W \[1 4 2\] /Size (\d+) ");
        Assert.True(xrefObjHeader.Success, $"Expected /XRef object at startxref offset {xrefOffset}. Got: {xrefPrefix}");

        int xrefObjId = int.Parse(xrefObjHeader.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        int xrefSize = int.Parse(xrefObjHeader.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);

        byte[] xrefStreamRaw = InflateZlib(ExtractObjectStreamAtOffset(compressedPdf, (int)xrefOffset));
        Assert.Equal(xrefSize * 7, xrefStreamRaw.Length);

        var xrefTable = new Dictionary<int, (byte Type, uint Field2, ushort Field3)>(xrefSize);
        for (int id = 0; id < xrefSize; id++)
        {
            int pos = id * 7;
            byte type = xrefStreamRaw[pos];
            uint field2 = BinaryPrimitives.ReadUInt32BigEndian(xrefStreamRaw.AsSpan(pos + 1, 4));
            ushort field3 = BinaryPrimitives.ReadUInt16BigEndian(xrefStreamRaw.AsSpan(pos + 5, 2));
            xrefTable[id] = (type, field2, field3);
        }

        // Entry 0: free head (type=0, next=0, gen=65535).
        Assert.Equal(((byte)0, 0u, (ushort)65535), xrefTable[0]);

        // /XRef itself, /Encrypt, and stream object must all be Type 1 with exact byte offsets.
        AssertType1OffsetMatchesHeader(compressedPdf, xrefTable, xrefObjId);
        AssertType1OffsetMatchesHeader(compressedPdf, xrefTable, encryptId);
        AssertType1OffsetMatchesHeader(compressedPdf, xrefTable, streamId);

        // Collect all /ObjStm IDs referenced by Type 2 entries and verify chunking (128 packed objs -> 2 ObjStms: 100 + 28).
        var objStmContents = new Dictionary<int, (int N, int First, byte[] Uncompressed, List<(int ObjId, int RelOffset)> Index)>();

        foreach (int packedId in expectedBodies.Keys)
        {
            (byte type, uint objStmIdU, ushort indexInStm) = xrefTable[packedId];
            Assert.Equal((byte)2, type);
            int objStmId = (int)objStmIdU;

            if (!objStmContents.TryGetValue(objStmId, out var parsedStm))
            {
                AssertType1OffsetMatchesHeader(compressedPdf, xrefTable, objStmId);
                int objStmOffset = (int)xrefTable[objStmId].Field2;
                parsedStm = ParseAndDecompressObjStm(compressedPdf, objStmOffset);
                objStmContents[objStmId] = parsedStm;
            }

            Assert.True(indexInStm < parsedStm.N, $"Index {indexInStm} out of bounds for /ObjStm {objStmId} (/N {parsedStm.N}).");
            (int headerObjId, int relOffset) = parsedStm.Index[indexInStm];
            Assert.Equal(packedId, headerObjId);

            int startByte = parsedStm.First + relOffset;
            int endByte = indexInStm + 1 < parsedStm.N
                ? parsedStm.First + parsedStm.Index[indexInStm + 1].RelOffset
                : parsedStm.Uncompressed.Length;

            string recoveredBody = Encoding.Latin1.GetString(parsedStm.Uncompressed, startByte, endByte - startByte).Trim();
            Assert.Equal(expectedBodies[packedId], recoveredBody);
        }

        // 125 pages + catalog + pages + info = 128 compressed objects => 2 ObjStms (100 and 28).
        Assert.Equal(2, objStmContents.Count);
        int[] counts = objStmContents.Values.Select(v => v.N).OrderBy(n => n).ToArray();
        Assert.Equal([28, 100], counts);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static int ReserveBoth(StreamingPdfObjectStore a, StreamingPdfObjectStore b)
    {
        int idA = a.ReserveId();
        int idB = b.ReserveId();
        Assert.Equal(idA, idB);
        return idA;
    }

    private static void WriteBoth(
        StreamingPdfObjectStore a,
        StreamingPdfObjectStore b,
        int id,
        string bodyLine,
        bool isStream)
    {
        a.WriteObject(id, w => w.WriteRawLine(bodyLine), isStreamObject: isStream);
        b.WriteObject(id, w => w.WriteRawLine(bodyLine), isStreamObject: isStream);
    }

    private static void AssertClassicXrefOffsetsExact(byte[] pdf, int[] expectedObjectIds)
    {
        string latin1 = Encoding.Latin1.GetString(pdf);
        long startXref = ParseStartXrefOffset(latin1);
        Assert.Equal("xref\n", Encoding.ASCII.GetString(pdf, (int)startXref, 5));

        string xrefSection = latin1.Substring((int)startXref);
        MatchCollection entries = Regex.Matches(xrefSection, @"^(\d{10}) (\d{5}) ([nf]) $", RegexOptions.Multiline);
        Assert.True(entries.Count > expectedObjectIds.Max(), "xref table must contain entries for all objects.");

        foreach (int id in expectedObjectIds)
        {
            Match entry = entries[id];
            Assert.Equal("n", entry.Groups[3].Value);
            int offset = int.Parse(entry.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            string expectedHeader = $"{id} 0 obj\n";
            string actualHeader = Encoding.ASCII.GetString(pdf, offset, expectedHeader.Length);
            Assert.Equal(expectedHeader, actualHeader);
        }
    }

    private static void AssertType1OffsetMatchesHeader(
        byte[] pdf,
        Dictionary<int, (byte Type, uint Field2, ushort Field3)> xrefTable,
        int objId)
    {
        (byte type, uint offset, ushort gen) = xrefTable[objId];
        Assert.Equal((byte)1, type);
        Assert.Equal((ushort)0, gen);
        string expectedHeader = $"{objId} 0 obj\n";
        string actualHeader = Encoding.ASCII.GetString(pdf, (int)offset, expectedHeader.Length);
        Assert.Equal(expectedHeader, actualHeader);
    }

    private static long ParseStartXrefOffset(string latin1)
    {
        Match match = Regex.Match(latin1, @"startxref\n(\d+)\n%%EOF\n$");
        Assert.True(match.Success, "PDF must end with startxref\\n<offset>\\n%%EOF\\n.");
        return long.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static byte[] ExtractObjectStreamAtOffset(byte[] pdf, int objOffset)
    {
        byte[] streamMarker = "stream\n"u8.ToArray();
        int streamRel = pdf.AsSpan(objOffset).IndexOf(streamMarker);
        Assert.True(streamRel >= 0, $"Expected stream marker at object offset {objOffset}.");
        int dataStart = objOffset + streamRel + streamMarker.Length;

        byte[] endMarker = "\nendstream"u8.ToArray();
        int endRel = pdf.AsSpan(dataStart).IndexOf(endMarker);
        Assert.True(endRel >= 0, $"Expected endstream marker after offset {dataStart}.");

        return pdf[dataStart..(dataStart + endRel)];
    }

    private static (int N, int First, byte[] Uncompressed, List<(int ObjId, int RelOffset)> Index) ParseAndDecompressObjStm(
        byte[] pdf,
        int objStmOffset)
    {
        string headerSnippet = Encoding.Latin1.GetString(pdf, objStmOffset, Math.Min(256, pdf.Length - objStmOffset));
        Match m = Regex.Match(headerSnippet, @"/Type /ObjStm /N (\d+) /First (\d+) /Length (\d+) /Filter /FlateDecode");
        Assert.True(m.Success, $"Invalid /ObjStm header at offset {objStmOffset}: {headerSnippet}");

        int n = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        int first = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        int length = int.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);

        byte[] compressed = ExtractObjectStreamAtOffset(pdf, objStmOffset);
        Assert.Equal(length, compressed.Length);

        byte[] uncompressed = InflateZlib(compressed);
        string indexHeader = Encoding.ASCII.GetString(uncompressed, 0, first).Trim();
        string[] tokens = indexHeader.Split([' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(n * 2, tokens.Length);

        var index = new List<(int ObjId, int RelOffset)>(n);
        for (int i = 0; i < n; i++)
        {
            int objId = int.Parse(tokens[i * 2], System.Globalization.CultureInfo.InvariantCulture);
            int relOffset = int.Parse(tokens[i * 2 + 1], System.Globalization.CultureInfo.InvariantCulture);
            index.Add((objId, relOffset));
        }

        return (n, first, uncompressed, index);
    }

    private static byte[] CompressZlib(byte[] plain)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(plain, 0, plain.Length);
        return ms.ToArray();
    }

    private static byte[] InflateZlib(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>
    /// Non-seekable write-only stream that proves <see cref="PdfWriterMode.Streaming"/> never reads
    /// <see cref="Stream.Position"/> and flushes bytes incrementally during <c>WriteObject</c>.
    /// </summary>
    private sealed class TrackingNonSeekableStream : Stream
    {
        private readonly MemoryStream _sink = new();

        public long BytesWritten { get; private set; }
        public int WriteCallCount { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException("Non-seekable stream does not support Length.");

        public override long Position
        {
            get => throw new NotSupportedException("Non-seekable stream does not support Position.");
            set => throw new NotSupportedException("Non-seekable stream does not support Position.");
        }

        public override void Flush() => _sink.Flush();

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("Write-only stream.");

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException("Non-seekable stream.");

        public override void SetLength(long value) =>
            throw new NotSupportedException("Non-seekable stream.");

        public override void Write(byte[] buffer, int offset, int count)
        {
            _sink.Write(buffer, offset, count);
            BytesWritten += count;
            WriteCallCount++;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _sink.Write(buffer);
            BytesWritten += buffer.Length;
            WriteCallCount++;
        }

        public override void WriteByte(byte value)
        {
            _sink.WriteByte(value);
            BytesWritten++;
            WriteCallCount++;
        }

        public byte[] ToArray() => _sink.ToArray();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _sink.Dispose();
            base.Dispose(disposing);
        }
    }
}
