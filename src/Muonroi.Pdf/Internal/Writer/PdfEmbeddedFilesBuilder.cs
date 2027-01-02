using System.Security.Cryptography;
using System.Xml;

namespace Muonroi.Pdf.Internal.Writer;

// Embedded associated files (ISO 32000-2 §7.11) for PdfRenderOptions.Attachments and
// Factur-X 1.0 / ZUGFeRD 2.x hybrid e-invoices (PdfRenderOptions.FacturX):
//   /Type /Filespec dicts + /Type /EmbeddedFile streams (FlateDecode, /Params /Size +
//   /CheckSum), catalog /AF array and /Names /EmbeddedFiles name tree.
// Factur-X contributes one synthetic attachment named factur-x.xml
// (/AFRelationship /Alternative, /Subtype /text#2Fxml); its fx: XMP extension schema is
// emitted by PdfAConformanceHelper. Caller bytes are embedded verbatim — never executed,
// never referenced by any action (no /JavaScript, /Launch or /OpenAction is ever emitted).
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException/PdfInputLimitException are the public PDF-contract exception types; consumers catch them directly.")]
internal sealed class PdfEmbeddedFilesBuilder
{
    internal const int MaxAttachmentCount = 32;
    internal const int MaxAttachmentBytes = 32 * 1024 * 1024;
    internal const int MaxTotalAttachmentBytes = 64 * 1024 * 1024;
    internal const string FacturXFileName = "factur-x.xml";

    private sealed class AttachmentPlan
    {
        public required string FileName { get; init; }
        public required string MimeType { get; init; }
        public string? Description { get; init; }
        public required string RelationshipName { get; init; }
        public required byte[] Data { get; init; }
        public required int FileSpecId { get; init; }
        public required int EmbeddedFileId { get; init; }
    }

    private readonly List<AttachmentPlan> _plans;
    private readonly int _nameTreeId;

    private PdfEmbeddedFilesBuilder(List<AttachmentPlan> plans, int nameTreeId)
    {
        _plans = plans;
        _nameTreeId = nameTreeId;
    }

    /// <summary>
    /// Validates attachments + Factur-X options and reserves object ids.
    /// Returns null when neither is present, keeping attachment-free output byte-identical.
    /// </summary>
    public static PdfEmbeddedFilesBuilder? Prepare(
        IReadOnlyList<PdfAttachment>? attachments,
        PdfFacturXOptions? facturX,
        Func<int> reserveId)
    {
        int userCount = attachments?.Count ?? 0;
        if (userCount == 0 && facturX is null)
            return null;

        int totalCount = userCount + (facturX is not null ? 1 : 0);
        if (totalCount > MaxAttachmentCount)
            throw new PdfInputLimitException("ATTACHMENT-COUNT-LIMIT", "MaxAttachments", totalCount, MaxAttachmentCount);

        var plans = new List<AttachmentPlan>(totalCount);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;

        void Add(string fileName, string mimeType, string? description, string relationshipName, byte[] data)
        {
            if (data.Length > MaxAttachmentBytes)
                throw new PdfInputLimitException("ATTACHMENT-SIZE-LIMIT", "MaxAttachmentBytes", data.Length, MaxAttachmentBytes);
            totalBytes += data.Length;
            if (totalBytes > MaxTotalAttachmentBytes)
                throw new PdfInputLimitException("ATTACHMENT-TOTAL-SIZE-LIMIT", "MaxTotalAttachmentBytes", totalBytes, MaxTotalAttachmentBytes);
            if (!seenNames.Add(fileName))
                throw new PdfFormatException("ATTACHMENT-DUPLICATE-NAME",
                    $"Duplicate attachment file name '{fileName}'; embedded file names must be unique.");
            plans.Add(new AttachmentPlan
            {
                FileName = fileName,
                MimeType = mimeType,
                Description = description,
                RelationshipName = relationshipName,
                Data = data,
                FileSpecId = reserveId(),
                EmbeddedFileId = reserveId()
            });
        }

        if (attachments is not null)
        {
            foreach (PdfAttachment attachment in attachments)
            {
                if (attachment is null)
                    throw new PdfFormatException("ATTACHMENT-INVALID", "Attachment entries must not be null.");
                if (attachment.Data is null)
                    throw new PdfFormatException("ATTACHMENT-DATA-MISSING",
                        $"Attachment '{attachment.FileName}' has no data.");
                Add(
                    SanitizeFileName(attachment.FileName),
                    NormalizeMimeType(attachment.MimeType),
                    NormalizeDescription(attachment.Description),
                    RelationshipName(attachment.Relationship),
                    attachment.Data);
            }
        }

        if (facturX is not null)
        {
            ValidateFacturX(facturX);
            Add(FacturXFileName, "text/xml", "Factur-X invoice XML", "Alternative", facturX.Xml);
        }

        // Name-tree keys must be sorted (ISO 32000-1 §7.9.6); keep /AF in the same order.
        plans.Sort(static (a, b) => string.CompareOrdinal(a.FileName, b.FileName));
        return new PdfEmbeddedFilesBuilder(plans, reserveId());
    }

    /// <summary>Catalog fragment: <c>/AF [...] /Names &lt;&lt; /EmbeddedFiles N 0 R &gt;&gt;</c>.</summary>
    public string CatalogFragment()
    {
        var sb = new StringBuilder(" /AF [");
        foreach (AttachmentPlan plan in _plans)
            sb.Append(' ').Append(plan.FileSpecId).Append(" 0 R");
        sb.Append(" ] /Names << /EmbeddedFiles ").Append(_nameTreeId).Append(" 0 R >>");
        return sb.ToString();
    }

    public void Emit(
        IPdfObjectStore store,
        IPdfStreamEncryptor? encryptor,
        Func<byte[], byte[]> compressFlateDecode,
        Func<string, int, string> formatPdfString,
        string sentinelDateString)
    {
        foreach (AttachmentPlan plan in _plans)
        {
            byte[] compressed = compressFlateDecode(plan.Data);
            byte[] payload = encryptor is not null
                ? encryptor.EncryptData(compressed, plan.EmbeddedFileId)
                : compressed;
            string checkSum = Convert.ToHexString(MD5.HashData(plan.Data));
            store.WriteObject(plan.EmbeddedFileId, w =>
            {
                w.WriteRawLine(
                    $"<< /Type /EmbeddedFile /Subtype /{EscapePdfName(plan.MimeType)}" +
                    $" /Params << /Size {plan.Data.Length}" +
                    $" /CreationDate {formatPdfString(sentinelDateString, plan.EmbeddedFileId)}" +
                    $" /ModDate {formatPdfString(sentinelDateString, plan.EmbeddedFileId)}" +
                    $" /CheckSum <{checkSum}> >>" +
                    $" /Filter /FlateDecode /Length {payload.Length} >>");
                w.WriteRawLine("stream");
                w.WriteBytes(payload);
                w.WriteRawLine("\nendstream");
            }, isStreamObject: true);

            store.WriteObject(plan.FileSpecId, w =>
            {
                w.WriteRaw("<< /Type /Filespec");
                w.WriteRaw($" /F {formatPdfString(plan.FileName, plan.FileSpecId)}");
                w.WriteRaw($" /UF {formatPdfString(plan.FileName, plan.FileSpecId)}");
                if (plan.Description is { Length: > 0 } description)
                    w.WriteRaw($" /Desc {formatPdfString(description, plan.FileSpecId)}");
                w.WriteRaw($" /AFRelationship /{plan.RelationshipName}");
                w.WriteRaw($" /EF << /F {plan.EmbeddedFileId} 0 R /UF {plan.EmbeddedFileId} 0 R >>");
                w.WriteRawLine(" >>");
            });
        }

        store.WriteObject(_nameTreeId, w =>
        {
            w.WriteRaw("<< /Names [");
            foreach (AttachmentPlan plan in _plans)
                w.WriteRaw($" {formatPdfString(plan.FileName, _nameTreeId)} {plan.FileSpecId} 0 R");
            w.WriteRawLine(" ] >>");
        });
    }

    // ── Factur-X ──────────────────────────────────────────────────────────────

    /// <summary>Exact <c>fx:ConformanceLevel</c> spelling mandated by Factur-X 1.0.</summary>
    internal static string FacturXConformanceLevel(PdfFacturXProfile profile) => profile switch
    {
        PdfFacturXProfile.Minimum => "MINIMUM",
        PdfFacturXProfile.BasicWl => "BASIC WL",
        PdfFacturXProfile.Basic => "BASIC",
        PdfFacturXProfile.En16931 => "EN 16931",
        PdfFacturXProfile.Extended => "EXTENDED",
        _ => throw new PdfFormatException("FACTURX-PROFILE-INVALID", $"Unknown Factur-X profile value {(int)profile}.")
    };

    private static void ValidateFacturX(PdfFacturXOptions facturX)
    {
        _ = FacturXConformanceLevel(facturX.Profile); // rejects undefined enum values

        string version = facturX.Version?.Trim() ?? string.Empty;
        if (version.Length is 0 or > 16 || version.Any(c => !(char.IsDigit(c) || c == '.')))
            throw new PdfFormatException("FACTURX-VERSION-INVALID",
                $"Factur-X version '{facturX.Version}' is invalid; expected a dotted numeric version such as \"1.0\".");

        byte[] xml = facturX.Xml;
        if (xml is null || xml.Length == 0)
            throw new PdfFormatException("FACTURX-XML-MISSING", "Factur-X XML must not be empty.");
        if (xml.Length > MaxAttachmentBytes)
            throw new PdfInputLimitException("ATTACHMENT-SIZE-LIMIT", "MaxAttachmentBytes", xml.Length, MaxAttachmentBytes);

        // Well-formedness only: EN 16931 content validation is the caller's contract.
        // DTDs are prohibited outright (no entity-expansion / XXE surface).
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxAttachmentBytes,
            IgnoreWhitespace = false
        };
        try
        {
            using var stream = new MemoryStream(xml, writable: false);
            using XmlReader reader = XmlReader.Create(stream, settings);
            bool sawElement = false;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                    sawElement = true;
            }
            if (!sawElement)
                throw new PdfFormatException("FACTURX-XML-INVALID", "Factur-X XML has no root element.");
        }
        catch (XmlException ex)
        {
            throw new PdfFormatException("FACTURX-XML-INVALID",
                $"Factur-X XML is not well-formed: {ex.Message}", ex);
        }
    }

    // ── Attachment field validation ───────────────────────────────────────────

    private static string SanitizeFileName(string? fileName)
    {
        string raw = fileName ?? string.Empty;
        // Keep only the final path component (both separator styles).
        int cut = raw.LastIndexOfAny(['/', '\\']);
        if (cut >= 0)
            raw = raw[(cut + 1)..];

        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c < 0x20 || c == 0x7F)
                continue; // strip control characters
            sb.Append(c);
        }
        string name = sb.ToString().Trim().TrimEnd('.');
        if (name.Length == 0 || name is "." or "..")
            throw new PdfFormatException("ATTACHMENT-FILENAME-INVALID",
                $"Attachment file name '{fileName}' is empty after sanitization.");
        if (name.Length > 255)
            throw new PdfFormatException("ATTACHMENT-FILENAME-INVALID",
                $"Attachment file name exceeds 255 characters ({name.Length}).");
        return name;
    }

    private static string NormalizeMimeType(string? mimeType)
    {
        if (string.IsNullOrWhiteSpace(mimeType))
            return "application/octet-stream";
        string mime = mimeType.Trim().ToLowerInvariant();
        int slash = mime.IndexOf('/');
        if (slash <= 0 || slash != mime.LastIndexOf('/') || slash == mime.Length - 1 ||
            !mime.All(IsMimeTokenChar))
            throw new PdfFormatException("ATTACHMENT-MIMETYPE-INVALID",
                $"Attachment MIME type '{mimeType}' is invalid; expected \"type/subtype\" without parameters.");
        return mime;
    }

    private static bool IsMimeTokenChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '/' or '!' or '#' or '$' or '&' or '^' or '_' or '.' or '+' or '-';

    private static string? NormalizeDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
            return null;
        string trimmed = description.Trim();
        if (trimmed.Length > 1024)
            throw new PdfFormatException("ATTACHMENT-DESCRIPTION-INVALID",
                $"Attachment description exceeds 1024 characters ({trimmed.Length}).");
        return trimmed;
    }

    private static string RelationshipName(PdfAttachmentRelationship relationship) => relationship switch
    {
        PdfAttachmentRelationship.Source => "Source",
        PdfAttachmentRelationship.Data => "Data",
        PdfAttachmentRelationship.Alternative => "Alternative",
        PdfAttachmentRelationship.Supplement => "Supplement",
        PdfAttachmentRelationship.Unspecified => "Unspecified",
        _ => throw new PdfFormatException("ATTACHMENT-RELATIONSHIP-INVALID",
            $"Unknown attachment relationship value {(int)relationship}.")
    };

    /// <summary>PDF name escaping (ISO 32000-1 §7.3.5): delimiters/whitespace/# as <c>#XX</c>.</summary>
    private static string EscapePdfName(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (byte b in Encoding.UTF8.GetBytes(value))
        {
            char c = (char)b;
            if (b is < 0x21 or > 0x7E || c is '#' or '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%')
                sb.Append('#').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            else
                sb.Append(c);
        }
        return sb.ToString();
    }
}
