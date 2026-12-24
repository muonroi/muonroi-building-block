using System.Formats.Asn1;
using System.Net.Http.Headers;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Pure-BCL RFC 3161 Time-Stamp Protocol (TSP) client and ASN.1 DER encoder/decoder
/// for PAdES-T (<c>id-aa-signatureTimeStampToken</c>) PDF digital signatures.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type.")]
internal static class PdfTsaClient
{
    internal const string OidSignedData = "1.2.840.113549.1.7.2";
    internal const string OidTstInfo = "1.2.840.113549.1.9.16.1.4";
    private const string OidSha256 = "2.16.840.1.101.3.4.2.1";
    private const string OidSha256WithRsa = "1.2.840.113549.1.1.11";
    private const string OidEcdsaWithSha256 = "1.2.840.10045.4.3.2";
    private const string OidContentType = "1.2.840.113549.1.9.3";
    private const string OidMessageDigest = "1.2.840.113549.1.9.4";
    private const string OidSigningTime = "1.2.840.113549.1.9.5";
    private const string TestTsaPolicyOid = "1.3.6.1.4.1.55555.1.1";

    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    /// <summary>
    /// Builds a DER-encoded RFC 3161 <c>TimeStampReq</c> for a 32-byte SHA-256 digest
    /// (<c>version=1</c>, <c>messageImprint={SHA-256, digest}</c>, optional <c>nonce</c>, <c>certReq=TRUE</c>).
    /// </summary>
    internal static byte[] BuildTimeStampRequest(byte[] sha256Digest, byte[]? nonce = null)
    {
        if (sha256Digest is null || sha256Digest.Length != 32)
            throw new PdfFormatException("SIG-TSA-FAILED", "RFC 3161 messageImprint requires a 32-byte SHA-256 digest.");

        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence()) // TimeStampReq
        {
            w.WriteInteger(1); // version = v1(1)

            // messageImprint MessageImprint
            using (w.PushSequence())
            {
                WriteAlgorithmIdentifier(w, OidSha256, writeNullParam: true);
                w.WriteOctetString(sha256Digest);
            }

            // Optional nonce INTEGER
            if (nonce is { Length: > 0 })
            {
                w.WriteInteger(new BigInteger(nonce, isUnsigned: true, isBigEndian: true));
            }

            // certReq BOOLEAN TRUE
            w.WriteBoolean(true);
        }

        return w.Encode();
    }

    /// <summary>
    /// Parses a DER/BER-encoded RFC 3161 <c>TimeStampResp</c>, asserts <c>PKIStatus</c> is
    /// <c>granted (0)</c> or <c>grantedWithMods (1)</c>, and returns the exact DER-encoded <c>TimeStampToken</c> (<c>ContentInfo</c>).
    /// </summary>
    internal static byte[] ExtractTimeStampToken(byte[] tsaResponseDer)
    {
        if (tsaResponseDer is null || tsaResponseDer.Length == 0)
            throw new PdfFormatException("SIG-TSA-FAILED", "RFC 3161 TSA response is empty.");

        try
        {
            var reader = new AsnReader(tsaResponseDer, AsnEncodingRules.BER);
            AsnReader respSeq = reader.ReadSequence();

            // PKIStatusInfo ::= SEQUENCE { status INTEGER, statusString OPTIONAL, failInfo OPTIONAL }
            AsnReader statusSeq = respSeq.ReadSequence();
            if (!statusSeq.TryReadInt32(out int statusCode))
                throw new PdfFormatException("SIG-TSA-FAILED", "RFC 3161 TimeStampResp PKIStatus is not a valid 32-bit integer.");

            if (statusCode != 0 && statusCode != 1)
            {
                string detail = string.Empty;
                if (statusSeq.HasData && statusSeq.PeekTag().HasSameClassAndValue(Asn1Tag.Sequence))
                {
                    AsnReader freeText = statusSeq.ReadSequence();
                    if (freeText.HasData && freeText.PeekTag().HasSameClassAndValue(new Asn1Tag(UniversalTagNumber.UTF8String)))
                        detail = $" ({freeText.ReadCharacterString(UniversalTagNumber.UTF8String)})";
                }
                throw new PdfFormatException("SIG-TSA-FAILED", $"RFC 3161 TSA rejected request with PKIStatus={statusCode}{detail}.");
            }

            if (!respSeq.HasData)
                throw new PdfFormatException("SIG-TSA-FAILED", "RFC 3161 TimeStampResp omitted TimeStampToken.");

            ReadOnlyMemory<byte> tokenMemory = respSeq.ReadEncodedValue();

            // Verify token starts with a valid SEQUENCE tag (CMS ContentInfo).
            var tokenCheck = new AsnReader(tokenMemory, AsnEncodingRules.BER);
            _ = tokenCheck.ReadSequence();

            return tokenMemory.ToArray();
        }
        catch (Exception ex) when (ex is not PdfFormatException)
        {
            throw new PdfFormatException("SIG-TSA-FAILED", $"Failed to parse RFC 3161 TimeStampResp: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Requests a DER-encoded RFC 3161 <c>TimeStampToken</c> over <paramref name="signatureValueBytes"/>
    /// via <see cref="PdfTimestampOptions.CustomProvider"/> or HTTP POST to <see cref="PdfTimestampOptions.TsaUrl"/>.
    /// </summary>
    internal static byte[] RequestTimeStampToken(PdfTimestampOptions options, byte[] signatureValueBytes)
    {
        if (signatureValueBytes is null || signatureValueBytes.Length == 0)
            throw new PdfFormatException("SIG-TSA-FAILED", "Signature value bytes cannot be empty when requesting a timestamp.");

        byte[] digest = SHA256.HashData(signatureValueBytes);

        if (options.CustomProvider is not null)
        {
            try
            {
                byte[] token = options.CustomProvider.GetTimeStampToken(digest);
                if (token is null || token.Length == 0)
                    throw new PdfFormatException("SIG-TSA-FAILED", "Custom TSA provider returned an empty TimeStampToken.");
                return token;
            }
            catch (Exception ex) when (ex is not PdfFormatException)
            {
                throw new PdfFormatException("SIG-TSA-FAILED", $"Custom TSA provider threw an error: {ex.Message}", ex);
            }
        }

        if (string.IsNullOrWhiteSpace(options.TsaUrl) ||
            !Uri.TryCreate(options.TsaUrl, UriKind.Absolute, out Uri? tsaUri) ||
            (tsaUri.Scheme != Uri.UriSchemeHttp && tsaUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new PdfFormatException("SIG-TSA-FAILED", $"Invalid or missing TSA URL: '{options.TsaUrl ?? string.Empty}'.");
        }

        byte[] requestDer = BuildTimeStampRequest(digest);
        int timeoutMs = Math.Max(1000, options.TimeoutMilliseconds);

        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using var request = new HttpRequestMessage(HttpMethod.Post, tsaUri);
            request.Content = new ByteArrayContent(requestDer);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/timestamp-query");

            if (!string.IsNullOrEmpty(options.Username))
            {
                string credentials = $"{options.Username}:{options.Password ?? string.Empty}";
                string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
            }

            using HttpResponseMessage response = SharedHttpClient.Send(request, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                string bodySnippet = ReadResponseSnippet(response, cts.Token);
                throw new PdfFormatException(
                    "SIG-TSA-FAILED",
                    $"TSA HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) from '{tsaUri}'. Body: {bodySnippet}");
            }

            using Stream stream = response.Content.ReadAsStream(cts.Token);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ExtractTimeStampToken(ms.ToArray());
        }
        catch (Exception ex) when (ex is not PdfFormatException)
        {
            throw new PdfFormatException(
                "SIG-TSA-FAILED",
                $"RFC 3161 TSA HTTP request to '{tsaUri}' failed: {ex.Message}",
                ex);
        }
    }

    /// <summary>
    /// Builds a structurally valid offline RFC 3161 <c>TimeStampToken</c> (CMS <c>SignedData</c> encapsulating
    /// <c>TSTInfo</c> with <c>eContentType = 1.2.840.113549.1.9.16.1.4</c>) signed by <paramref name="tsaCert"/>.
    /// Intended for deterministic offline PAdES-T unit testing without network access.
    /// </summary>
    internal static byte[] BuildSelfSignedTestTimeStampToken(
        X509Certificate2 tsaCert,
        byte[] signatureSha256Digest,
        DateTimeOffset genTimeUtc)
    {
        if (signatureSha256Digest is null || signatureSha256Digest.Length != 32)
            throw new PdfFormatException("SIG-TSA-FAILED", "Test TSA token requires a 32-byte SHA-256 digest.");
        if (!tsaCert.HasPrivateKey)
            throw new PdfFormatException("SIG-TSA-FAILED", "Test TSA certificate must include a private key.");

        // 1. Encode RFC 3161 TSTInfo DER
        byte[] tstInfoDer;
        {
            var tst = new AsnWriter(AsnEncodingRules.DER);
            using (tst.PushSequence()) // TSTInfo
            {
                tst.WriteInteger(1); // version = v1(1)
                tst.WriteObjectIdentifier(TestTsaPolicyOid); // policy TSAPolicyId

                // messageImprint MessageImprint
                using (tst.PushSequence())
                {
                    WriteAlgorithmIdentifier(tst, OidSha256, writeNullParam: true);
                    tst.WriteOctetString(signatureSha256Digest);
                }

                // serialNumber INTEGER (positive)
                long serial = Math.Max(1L, genTimeUtc.ToUnixTimeSeconds());
                tst.WriteInteger(serial);

                // genTime GeneralizedTime (UTC, no fractional seconds)
                tst.WriteGeneralizedTime(genTimeUtc.ToUniversalTime(), omitFractionalSeconds: true);
            }
            tstInfoDer = tst.Encode();
        }

        // 2. Encode SignedAttributes SET for TSTInfo
        byte[] tstInfoHash = SHA256.HashData(tstInfoDer);
        byte[] signedAttrsSetDer;
        {
            var sa = new AsnWriter(AsnEncodingRules.DER);
            using (sa.PushSetOf())
            {
                using (sa.PushSequence())
                {
                    sa.WriteObjectIdentifier(OidContentType);
                    using (sa.PushSetOf())
                        sa.WriteObjectIdentifier(OidTstInfo);
                }
                using (sa.PushSequence())
                {
                    sa.WriteObjectIdentifier(OidSigningTime);
                    using (sa.PushSetOf())
                        sa.WriteUtcTime(genTimeUtc.ToUniversalTime());
                }
                using (sa.PushSequence())
                {
                    sa.WriteObjectIdentifier(OidMessageDigest);
                    using (sa.PushSetOf())
                        sa.WriteOctetString(tstInfoHash);
                }
            }
            signedAttrsSetDer = sa.Encode();
        }

        // 3. Sign SignedAttributes SET with TSA private key
        byte[] signatureBytes;
        string sigAlgOid;
        using (RSA? rsa = tsaCert.GetRSAPrivateKey())
        {
            if (rsa is not null)
            {
                signatureBytes = rsa.SignData(signedAttrsSetDer, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                sigAlgOid = OidSha256WithRsa;
            }
            else
            {
                using ECDsa? ecdsa = tsaCert.GetECDsaPrivateKey();
                if (ecdsa is null)
                    throw new PdfFormatException("SIG-TSA-FAILED", "Test TSA certificate must use RSA or ECDSA.");
                signatureBytes = ecdsa.SignData(signedAttrsSetDer, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
                sigAlgOid = OidEcdsaWithSha256;
            }
        }

        byte[] signedAttrsImplicit0 = (byte[])signedAttrsSetDer.Clone();
        signedAttrsImplicit0[0] = 0xA0;

        // 4. Wrap in CMS ContentInfo { SignedData (version=3, eContentType=id-ct-TSTInfo) }
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence()) // ContentInfo
        {
            w.WriteObjectIdentifier(OidSignedData);
            using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true))) // [0] EXPLICIT
            {
                using (w.PushSequence()) // SignedData
                {
                    w.WriteInteger(3); // RFC 5652 §5.1: version=3 when eContentType != id-data

                    using (w.PushSetOf())
                        WriteAlgorithmIdentifier(w, OidSha256, writeNullParam: true);

                    // encapContentInfo with eContent = [0] EXPLICIT OCTET STRING (tstInfoDer)
                    using (w.PushSequence())
                    {
                        w.WriteObjectIdentifier(OidTstInfo);
                        using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                        {
                            w.WriteOctetString(tstInfoDer);
                        }
                    }

                    // certificates [0] IMPLICIT CertificateSet
                    using (w.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                    {
                        w.WriteEncodedValue(tsaCert.RawData);
                    }

                    // signerInfos SET OF SignerInfo
                    using (w.PushSetOf())
                    {
                        using (w.PushSequence())
                        {
                            w.WriteInteger(1); // IssuerAndSerialNumber

                            using (w.PushSequence())
                            {
                                w.WriteEncodedValue(tsaCert.IssuerName.RawData);
                                byte[] serialBe = tsaCert.GetSerialNumber();
                                Array.Reverse(serialBe);
                                w.WriteInteger(new BigInteger(serialBe, isUnsigned: true, isBigEndian: true));
                            }

                            WriteAlgorithmIdentifier(w, OidSha256, writeNullParam: true);
                            w.WriteEncodedValue(signedAttrsImplicit0);
                            WriteAlgorithmIdentifier(w, sigAlgOid, writeNullParam: sigAlgOid == OidSha256WithRsa);
                            w.WriteOctetString(signatureBytes);
                        }
                    }
                }
            }
        }

        return w.Encode();
    }

    /// <summary>
    /// Wraps a DER-encoded <c>TimeStampToken</c> into a granted RFC 3161 <c>TimeStampResp</c>
    /// (helper for unit testing <see cref="ExtractTimeStampToken"/>).
    /// </summary>
    internal static byte[] BuildTimeStampResponse(int pkiStatus, byte[]? timeStampTokenDer = null)
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence()) // TimeStampResp
        {
            using (w.PushSequence()) // PKIStatusInfo
            {
                w.WriteInteger(pkiStatus);
            }

            if (timeStampTokenDer is { Length: > 0 })
            {
                w.WriteEncodedValue(timeStampTokenDer);
            }
        }
        return w.Encode();
    }

    private static string ReadResponseSnippet(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using Stream s = response.Content.ReadAsStream(ct);
            byte[] buf = new byte[256];
            int read = s.Read(buf, 0, buf.Length);
            return read > 0 ? Encoding.UTF8.GetString(buf, 0, read) : "<empty>";
        }
        catch (Exception ex)
        {
            return $"<unreadable: {ex.Message}>";
        }
    }

    private static void WriteAlgorithmIdentifier(AsnWriter w, string oid, bool writeNullParam)
    {
        using (w.PushSequence())
        {
            w.WriteObjectIdentifier(oid);
            if (writeNullParam)
                w.WriteNull();
        }
    }
}
