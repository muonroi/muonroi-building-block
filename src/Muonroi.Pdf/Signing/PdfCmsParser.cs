using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Muonroi.Pdf.Abstractions.Manipulation;
using Muonroi.Pdf.Manipulation;

namespace Muonroi.Pdf.Signing;

/// <summary>Parsed CMS SignedData (first SignerInfo) from a signature /Contents.</summary>
internal sealed record PdfCmsInfo
{
    public required IReadOnlyList<byte[]> CertificatesDer { get; init; }
    public required string DigestAlgorithmOid { get; init; }
    public required string SignatureAlgorithmOid { get; init; }
    public byte[]? SignatureAlgorithmParametersDer { get; init; }
    public byte[]? SignedAttributesSetDer { get; init; }
    public byte[]? MessageDigest { get; init; }
    public DateTimeOffset? SigningTimeUtc { get; init; }
    public required byte[] SignatureValue { get; init; }
    public byte[]? TimeStampTokenDer { get; init; }
    public byte[]? EncapsulatedContent { get; init; }
    public string? EncapsulatedContentTypeOid { get; init; }
    public byte[]? IssuerNameDer { get; init; }
    public byte[]? SerialNumberDer { get; init; }
}

/// <summary>Parsed RFC 3161 TSTInfo.</summary>
internal sealed record PdfTstInfo(
    string MessageImprintAlgorithmOid,
    byte[] MessageImprintDigest,
    DateTimeOffset GenTimeUtc);

[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly.")]
internal static class PdfCmsParser
{
    internal const string OidSignedData = "1.2.840.113549.1.7.2";
    private const string OidMessageDigest = "1.2.840.113549.1.9.4";
    private const string OidSigningTime = "1.2.840.113549.1.9.5";

    internal static PdfSignatureHashAlgorithm? HashAlgorithmFromOid(string oid) => oid switch
    {
        "2.16.840.1.101.3.4.2.1" => PdfSignatureHashAlgorithm.Sha256,
        "2.16.840.1.101.3.4.2.2" => PdfSignatureHashAlgorithm.Sha384,
        "2.16.840.1.101.3.4.2.3" => PdfSignatureHashAlgorithm.Sha512,
        _ => null
    };

    /// <summary>Trims zero padding after the first DER SEQUENCE in a /Contents blob.</summary>
    internal static byte[] TrimDer(byte[] contents)
    {
        if (contents.Length < 2 || contents[0] != 0x30)
            return contents;
        int pos = 1;
        int firstLen = contents[pos++];
        long length;
        if (firstLen < 0x80)
        {
            length = firstLen;
        }
        else
        {
            int lenBytes = firstLen & 0x7F;
            if (lenBytes == 0 || lenBytes > 4 || pos + lenBytes > contents.Length)
                return contents;
            length = 0;
            for (int i = 0; i < lenBytes; i++)
                length = (length << 8) | contents[pos++];
        }
        long total = pos + length;
        return total > 0 && total <= contents.Length ? contents[..(int)total] : contents;
    }

    internal static PdfCmsInfo Parse(byte[] cmsDer)
    {
        try
        {
            var reader = new AsnReader(cmsDer, AsnEncodingRules.BER);
            AsnReader contentInfo = reader.ReadSequence();
            string contentType = contentInfo.ReadObjectIdentifier();
            if (contentType != OidSignedData)
                throw new PdfFormatException("SIG-CMS-TYPE",
                    $"CMS ContentInfo type {contentType} is not SignedData.");
            AsnReader explicit0 = contentInfo.ReadSequence(
                new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
            AsnReader signedData = explicit0.ReadSequence();
            _ = signedData.ReadInteger(); // version
            _ = signedData.ReadSetOf();   // digestAlgorithms

            AsnReader encap = signedData.ReadSequence();
            string eContentType = encap.ReadObjectIdentifier();
            byte[]? eContent = null;
            if (encap.HasData)
            {
                AsnReader eContentExplicit = encap.ReadSequence(
                    new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
                eContent = eContentExplicit.ReadOctetString();
            }

            var certs = new List<byte[]>();
            if (signedData.HasData
                && signedData.PeekTag().HasSameClassAndValue(
                    new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            {
                AsnReader certSet = signedData.ReadSetOf(
                    new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
                while (certSet.HasData)
                {
                    ReadOnlyMemory<byte> encoded = certSet.ReadEncodedValue();
                    // Only X.509 certificates (SEQUENCE); skip attribute certs [2].
                    if (encoded.Length > 0 && encoded.Span[0] == 0x30)
                        certs.Add(encoded.ToArray());
                }
            }
            // Optional CRLs [1] — skip.
            if (signedData.HasData
                && signedData.PeekTag().HasSameClassAndValue(
                    new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true)))
            {
                _ = signedData.ReadEncodedValue();
            }

            AsnReader signerInfos = signedData.ReadSetOf();
            AsnReader signerInfo = signerInfos.ReadSequence();
            _ = signerInfo.ReadInteger(); // version
            byte[]? issuerDer = null;
            byte[]? serialDer = null;
            if (signerInfo.PeekTag().HasSameClassAndValue(Asn1Tag.Sequence))
            {
                AsnReader sid = signerInfo.ReadSequence();
                issuerDer = sid.ReadEncodedValue().ToArray();
                serialDer = sid.ReadEncodedValue().ToArray();
            }
            else
            {
                _ = signerInfo.ReadEncodedValue(); // subjectKeyIdentifier [0]
            }

            string digestOid = ReadAlgorithmOid(signerInfo, out _);

            byte[]? signedAttrsSet = null;
            byte[]? messageDigest = null;
            DateTimeOffset? signingTime = null;
            if (signerInfo.HasData
                && signerInfo.PeekTag().HasSameClassAndValue(
                    new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            {
                byte[] implicitAttrs = signerInfo.ReadEncodedValue().ToArray();
                signedAttrsSet = (byte[])implicitAttrs.Clone();
                signedAttrsSet[0] = 0x31; // [0] IMPLICIT -> SET OF for verification
                (messageDigest, signingTime) = ParseSignedAttributes(signedAttrsSet);
            }

            string signatureOid = ReadAlgorithmOid(signerInfo, out byte[]? sigParams);
            byte[] signatureValue = signerInfo.ReadOctetString();

            byte[]? tsToken = null;
            if (signerInfo.HasData
                && signerInfo.PeekTag().HasSameClassAndValue(
                    new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true)))
            {
                AsnReader unsigned = signerInfo.ReadSetOf(
                    new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true));
                while (unsigned.HasData)
                {
                    AsnReader attr = unsigned.ReadSequence();
                    string attrOid = attr.ReadObjectIdentifier();
                    AsnReader values = attr.ReadSetOf();
                    if (attrOid == PdfDigitalSigner.OidSignatureTimeStampToken && values.HasData)
                        tsToken = values.ReadEncodedValue().ToArray();
                }
            }

            return new PdfCmsInfo
            {
                CertificatesDer = certs,
                DigestAlgorithmOid = digestOid,
                SignatureAlgorithmOid = signatureOid,
                SignatureAlgorithmParametersDer = sigParams,
                SignedAttributesSetDer = signedAttrsSet,
                MessageDigest = messageDigest,
                SigningTimeUtc = signingTime,
                SignatureValue = signatureValue,
                TimeStampTokenDer = tsToken,
                EncapsulatedContent = eContent,
                EncapsulatedContentTypeOid = eContentType,
                IssuerNameDer = issuerDer,
                SerialNumberDer = serialDer
            };
        }
        catch (Exception ex) when (ex is not PdfFormatException)
        {
            throw new PdfFormatException("SIG-CMS-PARSE", $"Failed to parse CMS SignedData: {ex.Message}", ex);
        }
    }

    private static string ReadAlgorithmOid(AsnReader reader, out byte[]? parametersDer)
    {
        AsnReader alg = reader.ReadSequence();
        string oid = alg.ReadObjectIdentifier();
        parametersDer = alg.HasData ? alg.ReadEncodedValue().ToArray() : null;
        return oid;
    }

    private static (byte[]? MessageDigest, DateTimeOffset? SigningTime) ParseSignedAttributes(byte[] setDer)
    {
        byte[]? digest = null;
        DateTimeOffset? time = null;
        var reader = new AsnReader(setDer, AsnEncodingRules.BER);
        AsnReader set = reader.ReadSetOf();
        while (set.HasData)
        {
            AsnReader attr = set.ReadSequence();
            string oid = attr.ReadObjectIdentifier();
            AsnReader values = attr.ReadSetOf();
            if (!values.HasData)
                continue;
            if (oid == OidMessageDigest)
                digest = values.ReadOctetString();
            else if (oid == OidSigningTime)
            {
                Asn1Tag tag = values.PeekTag();
                time = tag.HasSameClassAndValue(new Asn1Tag(UniversalTagNumber.UtcTime))
                    ? values.ReadUtcTime()
                    : values.ReadGeneralizedTime();
            }
        }
        return (digest, time);
    }

    internal static PdfTstInfo ParseTimeStampToken(byte[] tokenDer, out PdfCmsInfo tokenCms)
    {
        tokenCms = Parse(tokenDer);
        if (tokenCms.EncapsulatedContent is null)
            throw new PdfFormatException("SIG-TST-PARSE", "TimeStampToken has no encapsulated TSTInfo.");
        try
        {
            var reader = new AsnReader(tokenCms.EncapsulatedContent, AsnEncodingRules.BER);
            AsnReader tst = reader.ReadSequence();
            _ = tst.ReadInteger();              // version
            _ = tst.ReadObjectIdentifier();     // policy
            AsnReader imprint = tst.ReadSequence();
            string algOid = ReadAlgorithmOid(imprint, out _);
            byte[] digest = imprint.ReadOctetString();
            _ = tst.ReadInteger();              // serialNumber
            DateTimeOffset genTime = tst.ReadGeneralizedTime();
            return new PdfTstInfo(algOid, digest, genTime);
        }
        catch (Exception ex) when (ex is not PdfFormatException)
        {
            throw new PdfFormatException("SIG-TST-PARSE", $"Failed to parse TSTInfo: {ex.Message}", ex);
        }
    }

    /// <summary>Finds the signer certificate among embedded certs by issuer+serial, else first cert.</summary>
    internal static X509Certificate2? FindSignerCertificate(PdfCmsInfo cms)
    {
        X509Certificate2? first = null;
        foreach (byte[] der in cms.CertificatesDer)
        {
            X509Certificate2 cert;
            try { cert = new X509Certificate2(der); }
            catch { continue; }
            first ??= cert;
            if (cms.IssuerNameDer is not null
                && cert.IssuerName.RawData.AsSpan().SequenceEqual(cms.IssuerNameDer)
                && SerialMatches(cert, cms.SerialNumberDer))
            {
                if (!ReferenceEquals(first, cert))
                    first?.Dispose();
                return cert;
            }
            if (!ReferenceEquals(first, cert))
                cert.Dispose();
        }
        return first;
    }

    private static bool SerialMatches(X509Certificate2 cert, byte[]? serialDer)
    {
        if (serialDer is null)
            return true;
        try
        {
            var reader = new AsnReader(serialDer, AsnEncodingRules.BER);
            System.Numerics.BigInteger serial = reader.ReadInteger();
            byte[] serialBe = cert.GetSerialNumber();
            Array.Reverse(serialBe);
            var certSerial = new System.Numerics.BigInteger(serialBe, isUnsigned: true, isBigEndian: true);
            return serial == certSerial;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Verifies the CMS signature value over signed attributes (or eContent when no attrs).</summary>
    internal static bool VerifySignatureValue(PdfCmsInfo cms, X509Certificate2 signerCert, out string? error)
    {
        error = null;
        PdfSignatureHashAlgorithm? hashAlg = HashAlgorithmFromOid(cms.DigestAlgorithmOid);
        if (hashAlg is null)
        {
            error = $"Unsupported digest algorithm OID {cms.DigestAlgorithmOid}.";
            return false;
        }
        byte[] data = cms.SignedAttributesSetDer ?? cms.EncapsulatedContent ?? Array.Empty<byte>();
        HashAlgorithmName hash = PdfTsaClient.HashName(hashAlg.Value);
        try
        {
            using RSA? rsa = signerCert.GetRSAPublicKey();
            if (rsa is not null)
            {
                RSASignaturePadding padding = cms.SignatureAlgorithmOid == PdfDigitalSigner.OidRsaPss
                    ? RSASignaturePadding.Pss
                    : RSASignaturePadding.Pkcs1;
                return rsa.VerifyData(data, cms.SignatureValue, hash, padding);
            }
            using ECDsa? ecdsa = signerCert.GetECDsaPublicKey();
            if (ecdsa is not null)
            {
                return ecdsa.VerifyData(data, cms.SignatureValue, hash,
                    DSASignatureFormat.Rfc3279DerSequence);
            }
            error = "Signer certificate key is neither RSA nor ECDSA.";
            return false;
        }
        catch (Exception ex)
        {
            error = $"Signature verification error: {ex.Message}";
            return false;
        }
    }
}

/// <summary>Verifies every signature field in a PDF (integrity, coverage, chain, timestamp).</summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly.")]
internal static class PdfSignatureVerifier
{
    internal static PdfSignatureVerificationResult Verify(byte[] pdf)
    {
        PdfDocumentReader reader = PdfDocumentReader.Open(pdf, new PdfManipulationLimits());
        PdfDict catalog = reader.Catalog;
        bool hasDss = catalog.Get("DSS") is not null;
        var infos = new List<PdfSignatureInfo>();

        foreach ((string fieldName, PdfDict field) in PdfSigner.CollectSignatureFields(reader, catalog))
        {
            try
            {
                infos.Add(VerifyOne(pdf, reader, fieldName, field, hasDss));
            }
            catch (PdfFormatException ex)
            {
                infos.Add(new PdfSignatureInfo
                {
                    FieldName = fieldName,
                    ByteRange = Array.Empty<long>(),
                    HasDocumentSecurityStore = hasDss,
                    Errors = [$"Signature could not be parsed: {ex.Message}"]
                });
            }
        }
        return new PdfSignatureVerificationResult { Signatures = infos };
    }

    private static PdfSignatureInfo VerifyOne(
        byte[] pdf, PdfDocumentReader reader, string fieldName, PdfDict field, bool hasDss)
    {
        var errors = new List<string>();
        PdfDict? sig = field.Get("V") is { } v && reader.Resolve(v) is PdfDict sigDict ? sigDict : null;
        if (sig is null)
        {
            return new PdfSignatureInfo
            {
                FieldName = fieldName,
                ByteRange = Array.Empty<long>(),
                HasDocumentSecurityStore = hasDss,
                Errors = ["Signature field has no /V signature dictionary (unsigned field)."]
            };
        }

        string? subFilter = sig.GetName("SubFilter");
        bool isDocTimeStamp = sig.GetName("Type") == "DocTimeStamp"
            || subFilter == "ETSI.RFC3161";
        PdfCertificationLevel certLevel = ReadCertificationLevel(reader, sig);

        long[] byteRange = PdfIncrementalUpdate.ResolveArray(reader, sig.Get("ByteRange"))
            .Select(item => (long)((reader.Resolve(item) as PdfNumber)?.Value ?? -1))
            .ToArray();
        byte[] contents = sig.Get("Contents") is PdfString contentsString
            ? PdfCmsParser.TrimDer(contentsString.Bytes)
            : Array.Empty<byte>();

        long revisionLength = byteRange.Length == 4 ? byteRange[2] + byteRange[3] : 0;
        bool coversWhole = byteRange.Length == 4 && revisionLength == pdf.Length;
        bool byteRangeSane = byteRange.Length == 4
            && byteRange[0] == 0 && byteRange[1] > 0
            && byteRange[2] > byteRange[1] && byteRange[3] >= 0
            && revisionLength <= pdf.Length;
        if (!byteRangeSane)
            errors.Add("Malformed /ByteRange.");

        bool digestValid = false;
        bool signatureValid = false;
        bool tsImprintValid = false;
        DateTimeOffset? signingTime = null;
        DateTimeOffset? timestampTime = null;
        string? signerSubject = null;
        string? issuer = null;
        string? serial = null;
        var chainSubjects = new List<string>();
        PdfSignatureChainStatus chainStatus = PdfSignatureChainStatus.NotChecked;

        if (contents.Length == 0 || contents.All(b => b == 0))
        {
            errors.Add("Signature /Contents is empty (placeholder never completed).");
        }
        else
        {
            try
            {
                if (isDocTimeStamp)
                {
                    PdfTstInfo tst = PdfCmsParser.ParseTimeStampToken(contents, out PdfCmsInfo tokenCms);
                    timestampTime = tst.GenTimeUtc;
                    PdfSignatureHashAlgorithm? imprintAlg =
                        PdfCmsParser.HashAlgorithmFromOid(tst.MessageImprintAlgorithmOid);
                    if (imprintAlg is not null && byteRangeSane)
                    {
                        byte[] docDigest = ComputeDigest(pdf, byteRange, imprintAlg.Value);
                        digestValid = docDigest.AsSpan().SequenceEqual(tst.MessageImprintDigest);
                        tsImprintValid = digestValid;
                        if (!digestValid)
                            errors.Add("Document timestamp message imprint does not match byte-range digest.");
                    }
                    using X509Certificate2? tsaCert = PdfCmsParser.FindSignerCertificate(tokenCms);
                    if (tsaCert is not null)
                    {
                        signerSubject = tsaCert.Subject;
                        issuer = tsaCert.Issuer;
                        serial = tsaCert.SerialNumber;
                        signatureValid = VerifyTokenCms(tokenCms, tsaCert, errors);
                        (chainSubjects, chainStatus) = BuildChain(tokenCms, tsaCert, timestampTime);
                    }
                }
                else
                {
                    PdfCmsInfo cms = PdfCmsParser.Parse(contents);
                    signingTime = cms.SigningTimeUtc;
                    PdfSignatureHashAlgorithm? hashAlg =
                        PdfCmsParser.HashAlgorithmFromOid(cms.DigestAlgorithmOid);
                    if (hashAlg is null)
                    {
                        errors.Add($"Unsupported digest algorithm OID {cms.DigestAlgorithmOid}.");
                    }
                    else if (byteRangeSane)
                    {
                        byte[] docDigest = ComputeDigest(pdf, byteRange, hashAlg.Value);
                        digestValid = cms.MessageDigest is not null
                            && docDigest.AsSpan().SequenceEqual(cms.MessageDigest);
                        if (!digestValid)
                            errors.Add("CMS messageDigest does not match recomputed byte-range digest (document modified after signing).");
                    }

                    using X509Certificate2? signerCert = PdfCmsParser.FindSignerCertificate(cms);
                    if (signerCert is null)
                    {
                        errors.Add("No signer certificate embedded in CMS.");
                    }
                    else
                    {
                        signerSubject = signerCert.Subject;
                        issuer = signerCert.Issuer;
                        serial = signerCert.SerialNumber;
                        signatureValid = PdfCmsParser.VerifySignatureValue(cms, signerCert, out string? sigError);
                        if (!signatureValid)
                            errors.Add(sigError ?? "CMS signature value does not verify.");
                        (chainSubjects, chainStatus) = BuildChain(cms, signerCert, signingTime);
                    }

                    if (cms.TimeStampTokenDer is not null)
                    {
                        try
                        {
                            PdfTstInfo tst = PdfCmsParser.ParseTimeStampToken(
                                cms.TimeStampTokenDer, out PdfCmsInfo tokenCms);
                            timestampTime = tst.GenTimeUtc;
                            PdfSignatureHashAlgorithm? imprintAlg =
                                PdfCmsParser.HashAlgorithmFromOid(tst.MessageImprintAlgorithmOid);
                            if (imprintAlg is not null)
                            {
                                byte[] expected = PdfTsaClient.HashData(imprintAlg.Value, cms.SignatureValue);
                                tsImprintValid = expected.AsSpan().SequenceEqual(tst.MessageImprintDigest);
                                if (!tsImprintValid)
                                    errors.Add("Signature timestamp imprint does not match signature value hash.");
                            }
                            using X509Certificate2? tsaCert = PdfCmsParser.FindSignerCertificate(tokenCms);
                            if (tsaCert is not null && !VerifyTokenCms(tokenCms, tsaCert, errors))
                                errors.Add("Signature timestamp token CMS does not verify.");
                        }
                        catch (PdfFormatException ex)
                        {
                            errors.Add($"Timestamp token parse failed: {ex.Message}");
                        }
                    }
                }
            }
            catch (PdfFormatException ex)
            {
                errors.Add(ex.Message);
            }
        }

        return new PdfSignatureInfo
        {
            FieldName = fieldName,
            SignerSubject = signerSubject,
            Issuer = issuer,
            SerialNumber = serial,
            SubFilter = subFilter,
            IsDocTimeStamp = isDocTimeStamp,
            CertificationLevel = certLevel,
            SigningTimeUtc = signingTime,
            TimestampTimeUtc = timestampTime,
            TimestampImprintValid = tsImprintValid,
            ByteRange = byteRange,
            RevisionLength = revisionLength,
            CoversWholeDocument = coversWhole,
            DocumentDigestValid = digestValid,
            SignatureValid = signatureValid,
            CertificateChainSubjects = chainSubjects,
            ChainStatus = chainStatus,
            HasDocumentSecurityStore = hasDss,
            Errors = errors
        };
    }

    private static bool VerifyTokenCms(PdfCmsInfo tokenCms, X509Certificate2 tsaCert, List<string> errors)
    {
        // messageDigest attr must equal hash of encapsulated TSTInfo.
        PdfSignatureHashAlgorithm? hashAlg = PdfCmsParser.HashAlgorithmFromOid(tokenCms.DigestAlgorithmOid);
        if (hashAlg is not null && tokenCms.EncapsulatedContent is not null
            && tokenCms.MessageDigest is not null)
        {
            byte[] expected = PdfTsaClient.HashData(hashAlg.Value, tokenCms.EncapsulatedContent);
            if (!expected.AsSpan().SequenceEqual(tokenCms.MessageDigest))
            {
                errors.Add("Timestamp token messageDigest does not match TSTInfo hash.");
                return false;
            }
        }
        bool ok = PdfCmsParser.VerifySignatureValue(tokenCms, tsaCert, out string? error);
        if (!ok && error is not null)
            errors.Add(error);
        return ok;
    }

    private static byte[] ComputeDigest(byte[] pdf, long[] byteRange, PdfSignatureHashAlgorithm alg)
    {
        using var hasher = IncrementalHash.CreateHash(PdfTsaClient.HashName(alg));
        hasher.AppendData(pdf, (int)byteRange[0], (int)byteRange[1]);
        hasher.AppendData(pdf, (int)byteRange[2], (int)byteRange[3]);
        return hasher.GetHashAndReset();
    }

    private static PdfCertificationLevel ReadCertificationLevel(PdfDocumentReader reader, PdfDict sig)
    {
        foreach (PdfValue item in PdfIncrementalUpdate.ResolveArray(reader, sig.Get("Reference")))
        {
            if (reader.Resolve(item) is PdfDict reference
                && reference.GetName("TransformMethod") == "DocMDP"
                && reference.Get("TransformParams") is { } tp
                && reader.Resolve(tp) is PdfDict transformParams
                && transformParams.Get("P") is { } p
                && reader.Resolve(p) is PdfNumber pNumber)
            {
                int level = (int)pNumber.Value;
                if (level is >= 1 and <= 3)
                    return (PdfCertificationLevel)level;
            }
        }
        return PdfCertificationLevel.None;
    }

    private static (List<string> Subjects, PdfSignatureChainStatus Status) BuildChain(
        PdfCmsInfo cms, X509Certificate2 signerCert, DateTimeOffset? verificationTime)
    {
        var subjects = new List<string> { signerCert.Subject };
        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.IgnoreEndRevocationUnknown
                | X509VerificationFlags.IgnoreCertificateAuthorityRevocationUnknown
                | X509VerificationFlags.IgnoreRootRevocationUnknown;
            if (verificationTime is { } time)
                chain.ChainPolicy.VerificationTime = time.UtcDateTime;
            foreach (byte[] der in cms.CertificatesDer)
            {
                if (der.AsSpan().SequenceEqual(signerCert.RawData))
                    continue;
                try { chain.ChainPolicy.ExtraStore.Add(new X509Certificate2(der)); }
                catch { /* ignore unparseable extra cert */ }
            }
            bool built = chain.Build(signerCert);
            if (chain.ChainElements.Count > 1)
            {
                subjects = chain.ChainElements.Select(e => e.Certificate.Subject).ToList();
            }
            else
            {
                foreach (byte[] der in cms.CertificatesDer)
                {
                    try
                    {
                        using var extra = new X509Certificate2(der);
                        if (!subjects.Contains(extra.Subject))
                            subjects.Add(extra.Subject);
                    }
                    catch { /* ignore */ }
                }
            }
            if (built)
                return (subjects, PdfSignatureChainStatus.Trusted);
            X509ChainStatusFlags flags = chain.ChainStatus
                .Aggregate(X509ChainStatusFlags.NoError, (acc, s) => acc | s.Status);
            if (flags.HasFlag(X509ChainStatusFlags.NotTimeValid))
                return (subjects, PdfSignatureChainStatus.TimeInvalid);
            if (flags.HasFlag(X509ChainStatusFlags.PartialChain))
                return (subjects, PdfSignatureChainStatus.Incomplete);
            if (flags.HasFlag(X509ChainStatusFlags.UntrustedRoot)
                || flags.HasFlag(X509ChainStatusFlags.RevocationStatusUnknown))
                return (subjects, PdfSignatureChainStatus.UntrustedRoot);
            // Self-signed signer: complete but untrusted.
            if (signerCert.SubjectName.RawData.AsSpan().SequenceEqual(signerCert.IssuerName.RawData))
                return (subjects, PdfSignatureChainStatus.UntrustedRoot);
            return (subjects, PdfSignatureChainStatus.Invalid);
        }
        catch
        {
            return (subjects, PdfSignatureChainStatus.Invalid);
        }
    }
}
