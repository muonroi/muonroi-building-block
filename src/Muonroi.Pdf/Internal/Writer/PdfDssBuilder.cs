using System.Security.Cryptography;

namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Indirect DER stream object belonging to a PAdES-LT Document Security Store (<c>/DSS</c>).
/// </summary>
internal sealed record DssStreamObject(int ObjectId, byte[] RawDerBytes);

/// <summary>
/// Complete set of PDF objects needed to emit an ETSI EN 319 142-1 §5.4.2 Document Security Store (<c>/DSS</c>).
/// </summary>
internal sealed record DssBuildResult(
    int DssObjectId,
    string DssDictionary,
    IReadOnlyList<DssStreamObject> StreamObjects);

/// <summary>
/// Builds PAdES-LT Document Security Store (<c>/DSS</c>) and Validation-Related Information (<c>/VRI</c>)
/// objects per ETSI EN 319 142-1 §5.4.2 and ISO 32000-2 §12.8.4.3.
/// </summary>
internal static class PdfDssBuilder
{
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="ltv"/> contains at least one non-empty
    /// certificate, OCSP response, or CRL entry.
    /// </summary>
    internal static bool HasValidationData(PdfLtvValidationData? ltv)
    {
        if (ltv is null)
            return false;

        return HasNonEmpty(ltv.ExtraCertificates)
            || HasNonEmpty(ltv.OcspResponses)
            || HasNonEmpty(ltv.Crls);
    }

    /// <summary>
    /// Allocates indirect object IDs via <paramref name="reserveObjectId"/> for the <c>/DSS</c> dictionary
    /// and each certificate, OCSP response, and CRL stream, returning the complete <c>/DSS</c> dictionary
    /// (including <c>/VRI</c> keyed by uppercase SHA-1 of <paramref name="primarySigContentsDer"/> when supplied).
    /// </summary>
    internal static DssBuildResult Build(
        PdfLtvValidationData ltv,
        Func<int> reserveObjectId,
        byte[]? primarySigContentsDer = null)
    {
        int dssObjectId = reserveObjectId();

        var streamObjects = new List<DssStreamObject>();
        var certIds = new List<int>();
        var ocspIds = new List<int>();
        var crlIds = new List<int>();

        foreach (byte[] certDer in ltv.ExtraCertificates)
        {
            if (certDer is null || certDer.Length == 0) continue;
            int id = reserveObjectId();
            certIds.Add(id);
            streamObjects.Add(new DssStreamObject(id, certDer));
        }

        foreach (byte[] ocspDer in ltv.OcspResponses)
        {
            if (ocspDer is null || ocspDer.Length == 0) continue;
            int id = reserveObjectId();
            ocspIds.Add(id);
            streamObjects.Add(new DssStreamObject(id, ocspDer));
        }

        foreach (byte[] crlDer in ltv.Crls)
        {
            if (crlDer is null || crlDer.Length == 0) continue;
            int id = reserveObjectId();
            crlIds.Add(id);
            streamObjects.Add(new DssStreamObject(id, crlDer));
        }

        string dssDict = BuildDssDictionary(certIds, ocspIds, crlIds, primarySigContentsDer);
        return new DssBuildResult(dssObjectId, dssDict, streamObjects);
    }

    /// <summary>
    /// Formats a <c>/DSS</c> dictionary string referencing already-allocated indirect stream IDs.
    /// </summary>
    [SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms",
        Justification = "ETSI EN 319 142-1 §5.4.2 and ISO 32000-2 §12.8.4.3 mandate uppercase SHA-1 hex of the signature /Contents as the /VRI dictionary key.")]
    internal static string BuildDssDictionary(
        IReadOnlyList<int> certIds,
        IReadOnlyList<int> ocspIds,
        IReadOnlyList<int> crlIds,
        byte[]? primarySigContentsDer = null)
    {
        var sb = new StringBuilder(256);
        sb.Append("<< /Type /DSS");

        if (certIds.Count > 0)
        {
            sb.Append(" /Certs [");
            AppendRefs(sb, certIds);
            sb.Append(" ]");
        }

        if (ocspIds.Count > 0)
        {
            sb.Append(" /OCSPs [");
            AppendRefs(sb, ocspIds);
            sb.Append(" ]");
        }

        if (crlIds.Count > 0)
        {
            sb.Append(" /CRLs [");
            AppendRefs(sb, crlIds);
            sb.Append(" ]");
        }

        if (primarySigContentsDer is { Length: > 0 })
        {
            string vriKey = Convert.ToHexString(SHA1.HashData(primarySigContentsDer));
            sb.Append(" /VRI << /").Append(vriKey).Append(" << /Type /VRI");
            if (certIds.Count > 0)
            {
                sb.Append(" /Cert [");
                AppendRefs(sb, certIds);
                sb.Append(" ]");
            }
            if (ocspIds.Count > 0)
            {
                sb.Append(" /OCSP [");
                AppendRefs(sb, ocspIds);
                sb.Append(" ]");
            }
            if (crlIds.Count > 0)
            {
                sb.Append(" /CRL [");
                AppendRefs(sb, crlIds);
                sb.Append(" ]");
            }
            sb.Append(" >> >>");
        }

        sb.Append(" >>");
        return sb.ToString();
    }

    private static bool HasNonEmpty(IReadOnlyList<byte[]>? items)
    {
        if (items is null)
            return false;

        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is { Length: > 0 })
                return true;
        }
        return false;
    }

    private static void AppendRefs(StringBuilder sb, IReadOnlyList<int> ids)
    {
        for (int i = 0; i < ids.Count; i++)
        {
            sb.Append(' ').Append(ids[i].ToString(CultureInfo.InvariantCulture)).Append(" 0 R");
        }
    }
}
