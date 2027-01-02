using System.Formats.Asn1;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Muonroi.Pdf.Signing;

/// <summary>Validation data collected online for PAdES-LT.</summary>
internal sealed record PdfRevocationFetchResult(
    IReadOnlyList<byte[]> ChainCertificatesDer,
    IReadOnlyList<byte[]> OcspResponses,
    IReadOnlyList<byte[]> Crls);

/// <summary>
/// Opt-in online revocation fetching: OCSP responses from AIA responders
/// (RFC 6960), CRLs from CDP distribution points, and missing issuer
/// certificates from AIA caIssuers. Every request is capped (count, size,
/// timeout) and only http/https URLs from certificate extensions are used.
/// Failures are non-fatal unless <see cref="PdfRevocationFetchOptions.FailOnError"/>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly.")]
[SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms",
    Justification = "RFC 6960 CertID issuerNameHash/issuerKeyHash conventionally use SHA-1; responders require it.")]
internal static class PdfRevocationFetcher
{
    private const string OidAuthorityInfoAccess = "1.3.6.1.5.5.7.1.1";
    private const string OidCrlDistributionPoints = "2.5.29.31";
    private const string OidOcspAccessMethod = "1.3.6.1.5.5.7.48.1";
    private const string OidCaIssuersAccessMethod = "1.3.6.1.5.5.7.48.2";
    private const string OidSha1 = "1.3.14.3.2.26";

    private static readonly HttpClient SharedHttpClient = new() { Timeout = Timeout.InfiniteTimeSpan };

    internal static async Task<PdfRevocationFetchResult> FetchAsync(
        IReadOnlyList<byte[]> chainDer,
        PdfRevocationFetchOptions options,
        CancellationToken cancellationToken = default)
    {
        var certs = new List<X509Certificate2>();
        try
        {
            foreach (byte[] der in chainDer)
            {
                try { certs.Add(new X509Certificate2(der)); }
                catch { /* skip unparseable */ }
            }

            var fetcher = new Fetcher(options, cancellationToken);

            // Complete the chain via AIA caIssuers (bounded rounds).
            if (options.FetchIssuerCertificates)
            {
                for (int round = 0; round < 4; round++)
                {
                    X509Certificate2? leaf = certs.FirstOrDefault(c =>
                        !IsSelfSigned(c) && FindIssuer(certs, c) is null);
                    if (leaf is null)
                        break;
                    List<string> urls = GetAiaUrls(leaf, OidCaIssuersAccessMethod);
                    bool added = false;
                    foreach (string url in urls)
                    {
                        byte[]? der = await fetcher.GetAsync(url).ConfigureAwait(false);
                        if (der is null)
                            continue;
                        foreach (byte[] certDer in ExtractCertificates(der))
                        {
                            try
                            {
                                var issuer = new X509Certificate2(certDer);
                                if (certs.Any(c => c.RawData.AsSpan().SequenceEqual(issuer.RawData)))
                                {
                                    issuer.Dispose();
                                    continue;
                                }
                                certs.Add(issuer);
                                added = true;
                            }
                            catch { /* not a certificate */ }
                        }
                        if (added)
                            break;
                    }
                    if (!added)
                        break;
                }
            }

            var ocspResponses = new List<byte[]>();
            var crls = new List<byte[]>();
            foreach (X509Certificate2 cert in certs)
            {
                if (IsSelfSigned(cert))
                    continue;
                if (options.FetchOcsp)
                {
                    X509Certificate2? issuer = FindIssuer(certs, cert);
                    if (issuer is not null)
                    {
                        foreach (string url in GetAiaUrls(cert, OidOcspAccessMethod))
                        {
                            byte[] request = BuildOcspRequest(cert, issuer);
                            byte[]? response = await fetcher.PostOcspAsync(url, request).ConfigureAwait(false);
                            if (response is not null && IsSuccessfulOcspResponse(response))
                            {
                                ocspResponses.Add(response);
                                break;
                            }
                        }
                    }
                }
                if (options.FetchCrl)
                {
                    foreach (string url in GetCdpUrls(cert))
                    {
                        byte[]? crl = await fetcher.GetAsync(url).ConfigureAwait(false);
                        if (crl is not null && crl.Length > 0 && crl[0] == 0x30)
                        {
                            crls.Add(crl);
                            break;
                        }
                    }
                }
            }

            return new PdfRevocationFetchResult(
                certs.Select(c => c.RawData).ToList(), ocspResponses, crls);
        }
        finally
        {
            foreach (X509Certificate2 cert in certs)
                cert.Dispose();
        }
    }

    private sealed class Fetcher
    {
        private readonly PdfRevocationFetchOptions _options;
        private readonly CancellationToken _ct;
        private int _fetchCount;

        internal Fetcher(PdfRevocationFetchOptions options, CancellationToken ct)
        {
            _options = options;
            _ct = ct;
        }

        internal async Task<byte[]?> GetAsync(string url)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            return await SendAsync(request).ConfigureAwait(false);
        }

        internal async Task<byte[]?> PostOcspAsync(string url, byte[] ocspRequestDer)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Content = new ByteArrayContent(ocspRequestDer);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/ocsp-request");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/ocsp-response"));
            return await SendAsync(request).ConfigureAwait(false);
        }

        private async Task<byte[]?> SendAsync(HttpRequestMessage request)
        {
            if (request.RequestUri is null
                || (request.RequestUri.Scheme != Uri.UriSchemeHttp
                    && request.RequestUri.Scheme != Uri.UriSchemeHttps))
            {
                return Fail($"Refusing non-http(s) revocation URL '{request.RequestUri}'.");
            }
            if (++_fetchCount > Math.Max(1, _options.MaxFetches))
                return Fail($"Revocation fetch cap ({_options.MaxFetches}) reached.");
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                cts.CancelAfter(_options.Timeout <= TimeSpan.Zero
                    ? TimeSpan.FromSeconds(10) : _options.Timeout);
                HttpClient client = _options.HttpClient ?? SharedHttpClient;
                using HttpResponseMessage response = await client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return Fail($"Revocation fetch HTTP {(int)response.StatusCode} from '{request.RequestUri}'.");
                return await PdfTsaClient.ReadCappedAsync(
                    response.Content, Math.Max(1024, _options.MaxResponseBytes), cts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !_ct.IsCancellationRequested)
            {
                return Fail($"Revocation fetch from '{request.RequestUri}' failed: {ex.Message}");
            }
        }

        private byte[]? Fail(string message)
        {
            if (_options.FailOnError)
                throw new PdfFormatException("SIG-REVOCATION-FETCH", message);
            return null;
        }
    }

    // ── Certificate helpers ──────────────────────────────────────────────────

    private static bool IsSelfSigned(X509Certificate2 cert) =>
        cert.SubjectName.RawData.AsSpan().SequenceEqual(cert.IssuerName.RawData);

    private static X509Certificate2? FindIssuer(List<X509Certificate2> certs, X509Certificate2 cert) =>
        certs.FirstOrDefault(c => !ReferenceEquals(c, cert)
            && c.SubjectName.RawData.AsSpan().SequenceEqual(cert.IssuerName.RawData));

    private static IEnumerable<byte[]> ExtractCertificates(byte[] data)
    {
        // DER certificate, or PEM, or PKCS#7 certs-only — handle DER/PEM.
        string text = Encoding.ASCII.GetString(data);
        if (text.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal))
        {
            foreach (string block in text.Split("-----BEGIN CERTIFICATE-----",
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string b64 = block.Split("-----END CERTIFICATE-----")[0];
                byte[]? der = null;
                try { der = Convert.FromBase64String(b64); }
                catch { /* skip */ }
                if (der is not null)
                    yield return der;
            }
        }
        else if (data.Length > 0 && data[0] == 0x30)
        {
            yield return data;
        }
    }

    internal static List<string> GetAiaUrls(X509Certificate2 cert, string accessMethodOid)
    {
        var urls = new List<string>();
        X509Extension? ext = cert.Extensions[OidAuthorityInfoAccess];
        if (ext is null)
            return urls;
        try
        {
            var reader = new AsnReader(ext.RawData, AsnEncodingRules.BER);
            AsnReader sequence = reader.ReadSequence();
            while (sequence.HasData)
            {
                AsnReader description = sequence.ReadSequence();
                string method = description.ReadObjectIdentifier();
                string? uri = ReadGeneralNameUri(description);
                if (method == accessMethodOid && uri is not null)
                    urls.Add(uri);
            }
        }
        catch { /* malformed extension: no URLs */ }
        return urls;
    }

    internal static List<string> GetCdpUrls(X509Certificate2 cert)
    {
        var urls = new List<string>();
        X509Extension? ext = cert.Extensions[OidCrlDistributionPoints];
        if (ext is null)
            return urls;
        try
        {
            var reader = new AsnReader(ext.RawData, AsnEncodingRules.BER);
            AsnReader sequence = reader.ReadSequence();
            while (sequence.HasData)
            {
                AsnReader point = sequence.ReadSequence();
                while (point.HasData)
                {
                    Asn1Tag tag = point.PeekTag();
                    if (tag.HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                    {
                        AsnReader distributionPoint = point.ReadSequence(
                            new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
                        if (distributionPoint.HasData
                            && distributionPoint.PeekTag().HasSameClassAndValue(
                                new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                        {
                            AsnReader names = distributionPoint.ReadSequence(
                                new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
                            while (names.HasData)
                            {
                                string? uri = ReadGeneralNameUri(names);
                                if (uri is not null)
                                    urls.Add(uri);
                            }
                        }
                    }
                    else
                    {
                        _ = point.ReadEncodedValue();
                    }
                }
            }
        }
        catch { /* malformed extension */ }
        return urls;
    }

    /// <summary>Reads one GeneralName; returns the URI when it is uniformResourceIdentifier [6].</summary>
    private static string? ReadGeneralNameUri(AsnReader reader)
    {
        if (!reader.HasData)
            return null;
        Asn1Tag tag = reader.PeekTag();
        ReadOnlyMemory<byte> encoded = reader.ReadEncodedValue();
        if (!tag.HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 6)))
            return null;
        // Implicit IA5String: content bytes after tag+length.
        var contentReader = new AsnReader(encoded, AsnEncodingRules.BER);
        ReadOnlyMemory<byte> content = contentReader.PeekContentBytes();
        return Encoding.ASCII.GetString(content.Span);
    }

    // ── OCSP (RFC 6960) ──────────────────────────────────────────────────────

    internal static byte[] BuildOcspRequest(X509Certificate2 cert, X509Certificate2 issuer)
    {
        byte[] issuerNameHash = SHA1.HashData(issuer.SubjectName.RawData);
        byte[] issuerKeyHash = SHA1.HashData(ExtractSubjectPublicKey(issuer));
        byte[] serialBe = cert.GetSerialNumber();
        Array.Reverse(serialBe);

        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence()) // OCSPRequest
        {
            using (w.PushSequence()) // TBSRequest
            {
                using (w.PushSequence()) // requestList
                {
                    using (w.PushSequence()) // Request
                    {
                        using (w.PushSequence()) // CertID
                        {
                            using (w.PushSequence()) // hashAlgorithm SHA-1
                            {
                                w.WriteObjectIdentifier(OidSha1);
                                w.WriteNull();
                            }
                            w.WriteOctetString(issuerNameHash);
                            w.WriteOctetString(issuerKeyHash);
                            w.WriteInteger(new System.Numerics.BigInteger(
                                serialBe, isUnsigned: true, isBigEndian: true));
                        }
                    }
                }
            }
        }
        return w.Encode();
    }

    private static byte[] ExtractSubjectPublicKey(X509Certificate2 cert)
    {
        // SubjectPublicKeyInfo ::= SEQUENCE { algorithm, subjectPublicKey BIT STRING }
        // issuerKeyHash is over the BIT STRING contents (excluding tag/length/unused-bits byte).
        byte[] spki = cert.PublicKey.ExportSubjectPublicKeyInfo();
        var reader = new AsnReader(spki, AsnEncodingRules.BER);
        AsnReader sequence = reader.ReadSequence();
        _ = sequence.ReadSequence(); // algorithm
        return sequence.ReadBitString(out _);
    }

    internal static bool IsSuccessfulOcspResponse(byte[] responseDer)
    {
        try
        {
            var reader = new AsnReader(responseDer, AsnEncodingRules.BER);
            AsnReader sequence = reader.ReadSequence();
            // responseStatus ENUMERATED: 0 = successful. (AsnReader.TryReadInt32
            // rejects the Enumerated tag, so decode the content bytes directly.)
            if (!sequence.HasData
                || !sequence.PeekTag().HasSameClassAndValue(
                    new Asn1Tag(UniversalTagNumber.Enumerated)))
                return false;
            ReadOnlyMemory<byte> content = sequence.PeekContentBytes();
            return content.Length > 0 && content.Span[^1] == 0;
        }
        catch
        {
            return false;
        }
    }
}
