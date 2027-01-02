using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Muonroi.Pdf.Manipulation;
using Muonroi.Pdf.Signing;

namespace Muonroi.Pdf;

/// <summary>
/// Signs and verifies existing PDF documents. Signing always appends an
/// incremental update (ISO 32000-1 §7.5.6), so it can be applied sequentially
/// to an already-signed document without invalidating earlier signatures.
/// Supports PAdES-B/T/LT/LTA (<c>ETSI.CAdES.detached</c>), PKCS#7, DocMDP
/// certification, field locks, external HSM/cloud signers (one-shot and
/// two-phase deferred), SHA-256/384/512, RSA-PSS, Unicode (Vietnamese)
/// appearance stamps, full PFX chains and opt-in online OCSP/CRL fetching.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly.")]
public static class PdfSigner
{
    /// <summary>
    /// Signs an existing PDF, appending an incremental revision. Safe to call
    /// repeatedly on the result for sequential multi-signing; each call needs a
    /// distinct <see cref="PdfSignatureOptions.FieldName"/> (a taken name is
    /// automatically suffixed, e.g. <c>Signature1</c> → <c>Signature2</c>).
    /// </summary>
    public static async Task<byte[]> SignAsync(
        byte[] pdf, PdfSignatureOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(options);

        (List<byte[]> chainDer, PdfLtvValidationData? ltv) =
            await ResolveChainAndLtvAsync(options, cancellationToken).ConfigureAwait(false);

        string signerCn = PdfDigitalSigner.ExtractSignerCommonName(options);
        DateTimeOffset signingTime = options.SigningTimeUtc ?? DateTimeOffset.UtcNow;
        // Auto-size the /Contents placeholder from the exact CMS estimate
        // (explicit ContentsPlaceholderBytes is honored exactly and never
        // retried). If an unpredictable part (timestamp token, external
        // signature) still overflows, grow to the known CMS length and retry:
        // the placeholder is in the hashed byte range, so the whole revision
        // is rebuilt and re-signed from the original bytes.
        bool autoSize = options.ContentsPlaceholderBytes is null;
        int placeholder = PdfDigitalSigner.PlaceholderBytes(options, chainDer, signingTime);
        for (int attempt = 0; ; attempt++)
        {
            PdfSignatureOptions effective = options with
            {
                SigningTimeUtc = signingTime,
                ContentsPlaceholderBytes = placeholder
            };
            byte[] withPlaceholder = AppendSignaturePlaceholder(
                pdf, effective, signerCn, signingTime, isDocTimeStamp: false,
                placeholderBytes: placeholder,
                appearance: effective.Appearance, fieldName: effective.FieldName,
                out _);
            try
            {
                (byte[] signed, byte[] cmsDer) = await PdfDigitalSigner.SignInPlaceWithCmsAsync(
                    withPlaceholder, effective, chainDer, cancellationToken).ConfigureAwait(false);
                if (ltv is not null && PdfDssBuilder.HasValidationData(ltv))
                    signed = AppendDocumentSecurityStore(signed, ltv, cmsDer);
                return signed;
            }
            catch (PdfCmsOverflowException overflow)
            {
                if (!autoSize || attempt >= 2)
                    throw overflow.ToPublic();
                placeholder = Math.Min(1024 * 1024,
                    overflow.CmsLength + PdfDigitalSigner.PlaceholderMarginBytes);
            }
        }
    }

    /// <summary>
    /// Phase 1 of deferred external signing: appends the signature placeholder
    /// and computes the digest to send to the HSM/cloud CA. The chain comes from
    /// <see cref="PdfSignatureOptions.ExternalSignature"/> or
    /// <see cref="PdfSignatureOptions.ExternalCertificateChainDer"/>.
    /// </summary>
    public static Task<PdfPreparedSignature> PrepareExternalSignatureAsync(
        byte[] pdf, PdfSignatureOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<byte[]>? chain = options.ExternalSignature?.CertificateChainDer
            ?? options.ExternalCertificateChainDer;
        if (chain is null || chain.Count == 0)
            throw new PdfFormatException("SIG-NO-CERT",
                "PrepareExternalSignatureAsync requires ExternalSignature or ExternalCertificateChainDer.");
        List<byte[]> chainDer = PdfDigitalSigner.MergeChainDer(chain,
            options.AdditionalChainCertificatesDer);
        using X509Certificate2 cert = PdfDigitalSigner.LoadCertificateDer(chainDer[0]);
        string signerCn = PdfDigitalSigner.ExtractSignerCommonName(cert);
        DateTimeOffset signingTime = options.SigningTimeUtc ?? DateTimeOffset.UtcNow;
        // Deferred signing cannot grow-and-retry after the digest is sent to
        // the HSM, so the placeholder is the exact CMS estimate plus margin.
        // Completing with a timestamp token or a larger supplied CMS needs an
        // explicit ContentsPlaceholderBytes at prepare time.
        int placeholder = PdfDigitalSigner.PlaceholderBytes(options, chainDer, signingTime);
        PdfSignatureOptions effective = options with
        {
            SigningTimeUtc = signingTime,
            ContentsPlaceholderBytes = placeholder
        };
        byte[] withPlaceholder = AppendSignaturePlaceholder(
            pdf, effective, signerCn, signingTime, isDocTimeStamp: false,
            placeholderBytes: placeholder, appearance: effective.Appearance,
            fieldName: effective.FieldName, out string actualFieldName);

        (int openAngle, int closeAngle) = PdfDigitalSigner.LocatePlaceholder(withPlaceholder, placeholder);
        PdfDigitalSigner.PatchByteRange(withPlaceholder, openAngle, closeAngle);
        byte[] docDigest = PdfDigitalSigner.ComputeByteRangeDigest(
            withPlaceholder, openAngle, closeAngle, effective.HashAlgorithm);
        byte[] signedAttrs = PdfDigitalSigner.EncodeSignedAttributes(
            cert, docDigest, effective.UseCadesDetached, signingTime, effective.HashAlgorithm);
        return Task.FromResult(new PdfPreparedSignature
        {
            PdfWithPlaceholder = withPlaceholder,
            FieldName = actualFieldName,
            DocumentDigest = docDigest,
            DataToSign = signedAttrs,
            DigestToSign = PdfTsaClient.HashData(effective.HashAlgorithm, signedAttrs),
            HashAlgorithm = effective.HashAlgorithm,
            RsaPadding = effective.RsaPadding,
            CertificateChainDer = chainDer,
            SigningTimeUtc = signingTime,
            UseCadesDetached = effective.UseCadesDetached
        });
    }

    /// <summary>
    /// Phase 2 of deferred external signing: embeds the raw signature value
    /// returned by the HSM/cloud CA (RSA PKCS#1/PSS bytes or ECDSA DER), with an
    /// optional PAdES-T timestamp over the signature value.
    /// </summary>
    public static async Task<byte[]> CompleteExternalSignatureAsync(
        PdfPreparedSignature prepared,
        byte[] signatureValue,
        PdfTimestampOptions? timestamp = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(signatureValue);
        if (signatureValue.Length == 0)
            throw new PdfFormatException("SIG-EXTERNAL-EMPTY", "Signature value is empty.");

        byte[] pdf = (byte[])prepared.PdfWithPlaceholder.Clone();
        (int openAngle, int closeAngle, int placeholder) = LocatePatchedPlaceholder(pdf);
        byte[] docDigest = PdfDigitalSigner.ComputeByteRangeDigest(
            pdf, openAngle, closeAngle, prepared.HashAlgorithm);
        if (!docDigest.AsSpan().SequenceEqual(prepared.DocumentDigest))
            throw new PdfFormatException("SIG-PREPARED-TAMPERED",
                "Prepared PDF byte ranges no longer match the prepared document digest.");

        using X509Certificate2 cert = PdfDigitalSigner.LoadCertificateDer(prepared.CertificateChainDer[0]);
        byte[] signedAttrs = PdfDigitalSigner.EncodeSignedAttributes(
            cert, docDigest, prepared.UseCadesDetached, prepared.SigningTimeUtc, prepared.HashAlgorithm);
        if (!signedAttrs.AsSpan().SequenceEqual(prepared.DataToSign))
            throw new PdfFormatException("SIG-PREPARED-TAMPERED",
                "Prepared signed attributes do not match the recomputed attributes.");

        byte[]? tsToken = timestamp is null
            ? null
            : await PdfTsaClient.RequestTimeStampTokenAsync(
                timestamp, signatureValue, prepared.HashAlgorithm, cancellationToken).ConfigureAwait(false);
        byte[] cmsDer = PdfDigitalSigner.AssembleCms(
            cert, prepared.CertificateChainDer.ToList(), signedAttrs, signatureValue,
            PdfDigitalSigner.SignatureAlgorithmOid(cert, prepared.HashAlgorithm, prepared.RsaPadding),
            prepared.HashAlgorithm, prepared.RsaPadding, tsToken);
        try
        {
            PdfDigitalSigner.EmbedCms(pdf, openAngle, placeholder, cmsDer);
        }
        catch (PdfCmsOverflowException overflow)
        {
            throw overflow.ToPublic();
        }
        return pdf;
    }

    /// <summary>
    /// Completes a prepared signature with a complete CMS <c>SignedData</c> DER
    /// returned by a cloud CA / remote signing service. The CMS messageDigest
    /// is verified against the prepared document digest before embedding.
    /// </summary>
    public static Task<byte[]> CompleteExternalSignatureWithCmsAsync(
        PdfPreparedSignature prepared, byte[] cmsDer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(cmsDer);
        cancellationToken.ThrowIfCancellationRequested();
        byte[] pdf = (byte[])prepared.PdfWithPlaceholder.Clone();
        (int openAngle, int closeAngle, int placeholder) = LocatePatchedPlaceholder(pdf);
        byte[] docDigest = PdfDigitalSigner.ComputeByteRangeDigest(
            pdf, openAngle, closeAngle, prepared.HashAlgorithm);
        PdfCmsInfo cms = PdfCmsParser.Parse(cmsDer);
        if (cms.MessageDigest is null || !cms.MessageDigest.AsSpan().SequenceEqual(docDigest))
            throw new PdfFormatException("SIG-CMS-DIGEST",
                "Supplied CMS messageDigest does not match the prepared document digest.");
        try
        {
            PdfDigitalSigner.EmbedCms(pdf, openAngle, placeholder, cmsDer);
        }
        catch (PdfCmsOverflowException overflow)
        {
            throw overflow.ToPublic();
        }
        return Task.FromResult(pdf);
    }

    /// <summary>
    /// Appends a document timestamp (<c>/DocTimeStamp</c>, <c>ETSI.RFC3161</c>)
    /// as an incremental revision — the PAdES-LTA archival step, typically
    /// applied after PAdES-LT signing.
    /// </summary>
    public static async Task<byte[]> AddDocTimeStampAsync(
        byte[] pdf, PdfDocTimeStampOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(options);
        // Token size depends on the TSA chain: start from a typical-token
        // allowance and grow-and-retry (re-requesting the token) if needed.
        // An explicit placeholder is honored exactly and never retried.
        bool autoSize = options.ContentsPlaceholderBytes is null;
        int placeholder = autoSize
            ? PdfDigitalSigner.TimestampTokenAllowanceBytes + PdfDigitalSigner.PlaceholderMarginBytes
            : PdfDigitalSigner.ValidatePlaceholder(options.ContentsPlaceholderBytes);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        for (int attempt = 0; ; attempt++)
        {
            var sigOptions = new PdfSignatureOptions
            {
                FieldName = options.FieldName,
                HashAlgorithm = options.HashAlgorithm,
                ContentsPlaceholderBytes = placeholder,
                Appearance = options.Appearance
            };
            byte[] withPlaceholder = AppendSignaturePlaceholder(
                pdf, sigOptions, "Document Timestamp", now, isDocTimeStamp: true,
                placeholderBytes: placeholder, appearance: options.Appearance,
                fieldName: options.FieldName, out _);
            (int openAngle, int closeAngle) = PdfDigitalSigner.LocatePlaceholder(withPlaceholder, placeholder);
            PdfDigitalSigner.PatchByteRange(withPlaceholder, openAngle, closeAngle);
            byte[] docDigest = PdfDigitalSigner.ComputeByteRangeDigest(
                withPlaceholder, openAngle, closeAngle, options.HashAlgorithm);
            byte[] token = await PdfTsaClient.RequestTokenForDigestAsync(
                options.Timestamp, docDigest, options.HashAlgorithm, cancellationToken).ConfigureAwait(false);
            try
            {
                PdfDigitalSigner.EmbedCms(withPlaceholder, openAngle, placeholder, token);
                return withPlaceholder;
            }
            catch (PdfCmsOverflowException overflow)
            {
                if (!autoSize || attempt >= 2)
                    throw overflow.ToPublic();
                placeholder = Math.Min(1024 * 1024,
                    overflow.CmsLength + PdfDigitalSigner.PlaceholderMarginBytes);
            }
        }
    }

    /// <summary>Lists and cryptographically verifies every signature/document timestamp in a PDF.</summary>
    public static PdfSignatureVerificationResult Verify(byte[] pdf)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return PdfSignatureVerifier.Verify(pdf);
    }

    /// <summary>Async wrapper over <see cref="Verify"/>.</summary>
    public static Task<PdfSignatureVerificationResult> VerifyAsync(
        byte[] pdf, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Verify(pdf));
    }

    // ── Chain / LTV resolution ───────────────────────────────────────────────

    internal static async Task<(List<byte[]> ChainDer, PdfLtvValidationData? Ltv)>
        ResolveChainAndLtvAsync(PdfSignatureOptions options, CancellationToken ct)
    {
        List<byte[]> chainDer;
        if (options.ExternalSignature is { } external)
        {
            chainDer = PdfDigitalSigner.MergeChainDer(
                external.CertificateChainDer, options.AdditionalChainCertificatesDer);
        }
        else
        {
            (X509Certificate2 cert, List<X509Certificate2> chain) = PdfDigitalSigner.LoadPfxChain(options);
            using (cert)
            {
                try
                {
                    chainDer = PdfDigitalSigner.MergeChainDer(
                        chain.Select(c => c.RawData), options.AdditionalChainCertificatesDer);
                }
                finally
                {
                    foreach (X509Certificate2 c in chain) c.Dispose();
                }
            }
        }

        PdfLtvValidationData? ltv = options.LtvValidationData;
        if (options.FetchRevocationOnline)
        {
            PdfRevocationFetchResult fetched = await PdfRevocationFetcher.FetchAsync(
                chainDer, options.RevocationFetch ?? new PdfRevocationFetchOptions(), ct)
                .ConfigureAwait(false);
            chainDer = PdfDigitalSigner.MergeChainDer(chainDer, fetched.ChainCertificatesDer);
            ltv = new PdfLtvValidationData
            {
                ExtraCertificates = PdfDigitalSigner.MergeChainDer(
                    chainDer, ltv?.ExtraCertificates, fetched.ChainCertificatesDer),
                OcspResponses = PdfDigitalSigner.MergeChainDer(
                    ltv?.OcspResponses, fetched.OcspResponses),
                Crls = PdfDigitalSigner.MergeChainDer(ltv?.Crls, fetched.Crls)
            };
        }
        else if (ltv is not null)
        {
            // Caller-supplied LTV data: make sure the signer chain is in the DSS too.
            ltv = ltv with
            {
                ExtraCertificates = PdfDigitalSigner.MergeChainDer(chainDer, ltv.ExtraCertificates)
            };
        }
        return (chainDer, ltv);
    }

    // ── Incremental placeholder append ───────────────────────────────────────

    internal static byte[] AppendSignaturePlaceholder(
        byte[] pdf,
        PdfSignatureOptions options,
        string signerCommonName,
        DateTimeOffset signingTime,
        bool isDocTimeStamp,
        int placeholderBytes,
        PdfSignatureAppearance? appearance,
        string fieldName,
        out string actualFieldName)
    {
        var update = PdfIncrementalUpdate.Open(pdf);
        PdfDocumentReader reader = update.Reader;
        PdfDict catalog = reader.Catalog;
        PdfRef rootRef = reader.RootRef ?? throw new PdfFormatException("SIG-NO-CATALOG", "PDF trailer has no /Root.");

        List<(string Name, PdfDict Field)> existingFields = CollectSignatureFields(reader, catalog);
        if (options.CertificationLevel != PdfCertificationLevel.None && existingFields.Count > 0)
            throw new PdfFormatException("SIG-CERTIFY-NOT-FIRST",
                "DocMDP certification is only permitted on the first signature of a document.");
        actualFieldName = UniqueFieldName(
            string.IsNullOrWhiteSpace(fieldName) ? "Signature1" : fieldName.Trim(),
            existingFields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal));

        int pageIndex = appearance is null
            ? 0
            : Math.Clamp(appearance.PageIndex, 0, Math.Max(0, reader.Pages.Count - 1));
        if (appearance is not null && (appearance.PageIndex < 0 || appearance.PageIndex >= reader.Pages.Count))
            throw new PdfFormatException("SIG-PAGE",
                $"Appearance PageIndex {appearance.PageIndex} is outside the document ({reader.Pages.Count} page(s)).");
        if (reader.Pages.Count == 0)
            throw new PdfFormatException("SIG-NO-PAGES", "PDF has no pages to sign.");
        PdfPageNode page = reader.Pages[pageIndex];
        if (page.Ref.Number <= 0)
            throw new PdfFormatException("SIG-PAGE-INLINE",
                "Page object is not an indirect object; incremental signing is not supported for this file.");

        int sigId = update.ReserveId();
        int widgetId = update.ReserveId();

        // Appearance stream + font/image extras.
        int appearanceId = -1;
        string rect = "[0 0 0 0]";
        if (appearance is not null)
        {
            appearanceId = update.ReserveId();
            string dateDisplay = signingTime.ToUniversalTime()
                .ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
            AppearanceBuildResult built = PdfSignatureAppearanceBuilder.Build(
                appearance, options, signerCommonName, dateDisplay, update.ReserveId,
                CollectExistingAppearanceFonts(reader));
            update.SetAppearanceExtraObjects(built.ExtraObjects);
            update.SetStreamObject(appearanceId, built.FormDictPrefix, built.ContentStream);

            (double pageWidth, double pageHeight) = reader.PageSize(page);
            _ = pageWidth;
            double[] box = reader.ReadBox(page.Dict.Get("CropBox")) ?? page.InheritedCropBox
                ?? reader.ReadBox(page.Dict.Get("MediaBox")) ?? page.InheritedMediaBox
                ?? [0, 0, pageWidth, pageHeight];
            double llx = box[0] + appearance.X;
            double ury = box[3] - appearance.Y;
            double urx = llx + appearance.Width;
            double lly = ury - appearance.Height;
            rect = $"[{Fmt(llx)} {Fmt(lly)} {Fmt(urx)} {Fmt(ury)}]";
        }

        // Widget / field dictionary.
        var widget = new StringBuilder();
        widget.Append("<< /Type /Annot /Subtype /Widget /FT /Sig");
        widget.Append(" /T ").Append(PdfIncrementalUpdate.TextStringHex(actualFieldName));
        widget.Append(" /Rect ").Append(rect).Append(" /F 132");
        widget.Append($" /P {page.Ref.Number} {page.Ref.Generation} R");
        if (appearanceId > 0)
            widget.Append($" /AP << /N {appearanceId} 0 R >>");
        widget.Append($" /V {sigId} 0 R");
        string? lockDict = BuildFieldLockDict(options);
        if (lockDict is not null)
            widget.Append(" /Lock ").Append(lockDict);
        widget.Append(" >>");
        update.SetRawObject(widgetId, widget.ToString());

        // Signature dictionary with placeholder.
        string subFilter = isDocTimeStamp
            ? "/ETSI.RFC3161"
            : options.UseCadesDetached ? "/ETSI.CAdES.detached" : "/adbe.pkcs7.detached";
        var sig = new StringBuilder();
        sig.Append(isDocTimeStamp ? "<< /Type /DocTimeStamp" : "<< /Type /Sig");
        sig.Append(" /Filter /Adobe.PPKLite /SubFilter ").Append(subFilter);
        sig.Append(" /ByteRange ").Append(PdfDigitalSigner.ByteRangePlaceholder);
        sig.Append(" /Contents <").Append(new string('0', placeholderBytes * 2)).Append('>');
        sig.Append(" /M (").Append(PdfIncrementalUpdate.PdfDateString(signingTime)).Append(')');
        if (!isDocTimeStamp)
        {
            sig.Append(" /Name ").Append(PdfIncrementalUpdate.TextStringHex(signerCommonName));
            if (!string.IsNullOrEmpty(options.Reason))
                sig.Append(" /Reason ").Append(PdfIncrementalUpdate.TextStringHex(options.Reason));
            if (!string.IsNullOrEmpty(options.Location))
                sig.Append(" /Location ").Append(PdfIncrementalUpdate.TextStringHex(options.Location));
            if (!string.IsNullOrEmpty(options.ContactInfo))
                sig.Append(" /ContactInfo ").Append(PdfIncrementalUpdate.TextStringHex(options.ContactInfo));
        }
        string? reference = BuildReferenceArray(options, rootRef);
        if (reference is not null)
            sig.Append(" /Reference ").Append(reference);
        sig.Append(" /Prop_Build << /App << /Name /Muonroi.Pdf >> >>");
        sig.Append(" >>");
        update.SetRawObject(sigId, sig.ToString(), keepPlain: true);

        // Page: append widget to /Annots (revised page object, same number).
        PdfDict pageDict = PdfIncrementalUpdate.CloneDict(page.Dict);
        List<PdfValue> annots = PdfIncrementalUpdate.ResolveArray(reader, pageDict.Get("Annots"));
        annots.Add(new PdfRef(widgetId, 0));
        pageDict.Entries["Annots"] = new PdfArray(annots);
        update.SetObject(page.Ref.Number, pageDict);

        // Catalog + AcroForm.
        PdfDict catalogClone = PdfIncrementalUpdate.CloneDict(catalog);
        PdfValue? acroFormValue = catalogClone.Get("AcroForm");
        PdfDict acroForm;
        int? acroFormId = null;
        if (acroFormValue is PdfRef acroRef && reader.Resolve(acroRef) is PdfDict existingAcro)
        {
            acroForm = PdfIncrementalUpdate.CloneDict(existingAcro);
            acroFormId = acroRef.Number;
        }
        else if (acroFormValue is not null && reader.Resolve(acroFormValue) is PdfDict inlineAcro)
        {
            acroForm = PdfIncrementalUpdate.CloneDict(inlineAcro);
        }
        else
        {
            acroForm = new PdfDict(new Dictionary<string, PdfValue>());
        }
        List<PdfValue> fields = PdfIncrementalUpdate.ResolveArray(reader, acroForm.Get("Fields"));
        fields.Add(new PdfRef(widgetId, 0));
        acroForm.Entries["Fields"] = new PdfArray(fields);
        acroForm.Entries["SigFlags"] = new PdfNumber(3, "3");
        if (acroFormId is { } aid)
            update.SetObject(aid, acroForm);
        else
            catalogClone.Entries["AcroForm"] = acroForm;

        if (options.CertificationLevel != PdfCertificationLevel.None)
        {
            PdfDict perms = catalogClone.Get("Perms") is { } permsValue
                && reader.Resolve(permsValue) is PdfDict existingPerms
                ? PdfIncrementalUpdate.CloneDict(existingPerms)
                : new PdfDict(new Dictionary<string, PdfValue>());
            perms.Entries["DocMDP"] = new PdfRef(sigId, 0);
            catalogClone.Entries["Perms"] = perms;
        }
        update.SetObject(rootRef.Number, catalogClone);

        return update.Build();
    }

    internal static string? BuildFieldLockDict(PdfSignatureOptions options)
    {
        PdfFieldLockAction? action = options.FieldLockAction
            ?? (options.LockedFieldNames is { Count: > 0 } ? PdfFieldLockAction.Include : null);
        if (action is null)
            return null;
        var sb = new StringBuilder("<< /Type /SigFieldLock /Action /");
        sb.Append(action.Value.ToString());
        if (action.Value != PdfFieldLockAction.All && options.LockedFieldNames is { Count: > 0 })
        {
            sb.Append(" /Fields [");
            foreach (string name in options.LockedFieldNames)
                sb.Append(' ').Append(PdfIncrementalUpdate.TextStringHex(name));
            sb.Append(" ]");
        }
        sb.Append(" >>");
        return sb.ToString();
    }

    internal static string? BuildReferenceArray(PdfSignatureOptions options, PdfRef catalogRef)
    {
        var entries = new List<string>();
        if (options.CertificationLevel != PdfCertificationLevel.None)
        {
            entries.Add(
                $"<< /Type /SigRef /TransformMethod /DocMDP /Data {catalogRef.Number} {catalogRef.Generation} R " +
                $"/TransformParams << /Type /TransformParams /P {(int)options.CertificationLevel} /V /1.2 >> >>");
        }
        string? lockDict = BuildFieldLockDict(options);
        if (lockDict is not null)
        {
            // FieldMDP transform params mirror the SigFieldLock dictionary.
            string transformParams = lockDict.Replace("/Type /SigFieldLock", "/Type /TransformParams");
            entries.Add(
                $"<< /Type /SigRef /TransformMethod /FieldMDP /TransformParams {transformParams} >>");
        }
        return entries.Count == 0 ? null : "[ " + string.Join(" ", entries) + " ]";
    }

    // ── DSS append (PAdES-LT) ────────────────────────────────────────────────

    /// <summary>
    /// Appends (or extends) the Document Security Store in its own incremental
    /// revision, with a /VRI entry keyed by SHA-1 of the signature Contents.
    /// </summary>
    [SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms",
        Justification = "ETSI EN 319 142-1 mandates SHA-1 of the signature Contents as the /VRI key.")]
    internal static byte[] AppendDocumentSecurityStore(
        byte[] pdf, PdfLtvValidationData ltv, byte[] signatureCmsDer)
    {
        var update = PdfIncrementalUpdate.Open(pdf);
        PdfDocumentReader reader = update.Reader;
        PdfDict catalog = PdfIncrementalUpdate.CloneDict(reader.Catalog);

        var certRefs = new List<PdfValue>();
        var ocspRefs = new List<PdfValue>();
        var crlRefs = new List<PdfValue>();
        var vriEntries = new Dictionary<string, PdfValue>();
        var existingDer = new HashSet<string>(StringComparer.Ordinal);

        if (catalog.Get("DSS") is { } dssValue && reader.Resolve(dssValue) is PdfDict existingDss)
        {
            void Collect(string key, List<PdfValue> target)
            {
                foreach (PdfValue item in PdfIncrementalUpdate.ResolveArray(reader, existingDss.Get(key)))
                {
                    target.Add(item);
                    if (reader.Resolve(item) is PdfStream stream)
                    {
                        try
                        {
                            existingDer.Add(Convert.ToHexString(reader.DecodeStream(stream)));
                        }
                        catch (PdfFormatException) { /* keep ref; dedup just misses */ }
                    }
                }
            }
            Collect("Certs", certRefs);
            Collect("OCSPs", ocspRefs);
            Collect("CRLs", crlRefs);
            if (existingDss.Get("VRI") is { } vriValue && reader.Resolve(vriValue) is PdfDict existingVri)
            {
                foreach ((string k, PdfValue v) in existingVri.Entries)
                    vriEntries[k] = v;
            }
        }

        List<PdfValue> AddStreams(IReadOnlyList<byte[]> ders, List<PdfValue> refs)
        {
            var added = new List<PdfValue>();
            foreach (byte[] der in ders)
            {
                if (der is null || der.Length == 0)
                    continue;
                string hex = Convert.ToHexString(der);
                if (!existingDer.Add(hex))
                    continue;
                int id = update.ReserveId();
                update.SetStreamObject(id, "<<", der);
                var reference = new PdfRef(id, 0);
                refs.Add(reference);
                added.Add(reference);
            }
            return added;
        }

        AddStreams(ltv.ExtraCertificates, certRefs);
        AddStreams(ltv.OcspResponses, ocspRefs);
        AddStreams(ltv.Crls, crlRefs);

        var vri = new Dictionary<string, PdfValue>
        {
            ["Type"] = new PdfName("VRI")
        };
        if (certRefs.Count > 0) vri["Cert"] = new PdfArray(new List<PdfValue>(certRefs));
        if (ocspRefs.Count > 0) vri["OCSP"] = new PdfArray(new List<PdfValue>(ocspRefs));
        if (crlRefs.Count > 0) vri["CRL"] = new PdfArray(new List<PdfValue>(crlRefs));
        string vriKey = Convert.ToHexString(SHA1.HashData(signatureCmsDer));
        vriEntries[vriKey] = new PdfDict(vri);

        var dss = new Dictionary<string, PdfValue> { ["Type"] = new PdfName("DSS") };
        if (certRefs.Count > 0) dss["Certs"] = new PdfArray(certRefs);
        if (ocspRefs.Count > 0) dss["OCSPs"] = new PdfArray(ocspRefs);
        if (crlRefs.Count > 0) dss["CRLs"] = new PdfArray(crlRefs);
        dss["VRI"] = new PdfDict(vriEntries);

        int dssId = update.ReserveId();
        update.SetObject(dssId, new PdfDict(dss));
        catalog.Entries["DSS"] = new PdfRef(dssId, 0);
        update.SetObject((reader.RootRef ?? throw new PdfFormatException("SIG-NO-CATALOG", "PDF trailer has no /Root.")).Number, catalog);
        return update.Build();
    }

    // ── Existing appearance-font reuse ───────────────────────────────────────

    /// <summary>
    /// Finds embedded Liberation Sans Type0 fonts (earlier signature
    /// appearances or body text) whose glyphs the new appearance can reuse.
    /// Only Identity-H/CIDFontType2 with a parseable ToUnicode map qualify:
    /// the map is the authoritative codepoint→CID table for encoding.
    /// </summary>
    internal static List<ExistingAppearanceFont> CollectExistingAppearanceFonts(
        PdfDocumentReader reader)
    {
        var result = new List<ExistingAppearanceFont>();
        for (int number = 1; number <= reader.MaxObjectNumber; number++)
        {
            PdfValue value;
            try { value = reader.GetObject(number); }
            catch (PdfFormatException) { continue; }
            if (value is not PdfDict font
                || font.GetName("Subtype") != "Type0"
                || font.GetName("Encoding") != "Identity-H")
                continue;
            string baseFont = font.GetName("BaseFont") ?? string.Empty;
            if (!baseFont.Contains("LiberationSans", StringComparison.Ordinal))
                continue;
            if (font.Get("DescendantFonts") is not { } descendants
                || PdfIncrementalUpdate.ResolveArray(reader, descendants)
                       .Select(reader.Resolve).OfType<PdfDict>().FirstOrDefault() is not { } cidFont
                || cidFont.GetName("Subtype") != "CIDFontType2"
                || cidFont.GetName("CIDToGIDMap") is { } mapName && mapName != "Identity")
                continue;
            if (font.Get("ToUnicode") is not { } toUnicode
                || reader.Resolve(toUnicode) is not PdfStream cmapStream)
                continue;
            Dictionary<int, ushort> cpToGid;
            try
            {
                cpToGid = ParseToUnicodeCMap(reader.DecodeStream(cmapStream));
            }
            catch (PdfFormatException) { continue; }
            if (cpToGid.Count == 0)
                continue;
            result.Add(new ExistingAppearanceFont(
                number,
                baseFont.Contains("Bold", StringComparison.Ordinal),
                cpToGid));
        }
        return result;
    }

    /// <summary>Parses bfchar/bfrange entries of a ToUnicode CMap into codepoint→CID.</summary>
    internal static Dictionary<int, ushort> ParseToUnicodeCMap(byte[] cmapBytes)
    {
        string text = Encoding.ASCII.GetString(cmapBytes);
        var result = new Dictionary<int, ushort>();
        foreach (System.Text.RegularExpressions.Match section in
                 System.Text.RegularExpressions.Regex.Matches(
                     text, @"begin(bfchar|bfrange)(.*?)end\1",
                     System.Text.RegularExpressions.RegexOptions.Singleline))
        {
            string body = section.Groups[2].Value;
            if (section.Groups[1].Value == "bfchar")
            {
                var hexes = System.Text.RegularExpressions.Regex.Matches(body, @"<([0-9A-Fa-f]+)>")
                    .Select(m => m.Groups[1].Value).ToList();
                for (int i = 0; i + 1 < hexes.Count; i += 2)
                {
                    if (TryParseHex(hexes[i], out int cid) && TryDecodeUtf16Hex(hexes[i + 1], out int cp))
                        result.TryAdd(cp, (ushort)cid);
                }
            }
            else
            {
                // <src1> <src2> <dst>  or  <src1> <src2> [<dst1> <dst2> ...]
                foreach (System.Text.RegularExpressions.Match entry in
                         System.Text.RegularExpressions.Regex.Matches(body,
                             @"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>\s*(?:<([0-9A-Fa-f]+)>|\[([^\]]*)\])"))
                {
                    if (!TryParseHex(entry.Groups[1].Value, out int src1)
                        || !TryParseHex(entry.Groups[2].Value, out int src2)
                        || src2 < src1 || src2 - src1 > 65535)
                        continue;
                    if (entry.Groups[3].Success)
                    {
                        if (!TryDecodeUtf16Hex(entry.Groups[3].Value, out int dstCp))
                            continue;
                        for (int cid = src1; cid <= src2; cid++)
                            result.TryAdd(dstCp + (cid - src1), (ushort)cid);
                    }
                    else
                    {
                        var dsts = System.Text.RegularExpressions.Regex
                            .Matches(entry.Groups[4].Value, @"<([0-9A-Fa-f]+)>")
                            .Select(m => m.Groups[1].Value).ToList();
                        for (int i = 0; i < dsts.Count && src1 + i <= src2; i++)
                        {
                            if (TryDecodeUtf16Hex(dsts[i], out int cp))
                                result.TryAdd(cp, (ushort)(src1 + i));
                        }
                    }
                }
            }
        }
        return result;
    }

    private static bool TryParseHex(string hex, out int value) =>
        int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);

    private static bool TryDecodeUtf16Hex(string hex, out int codepoint)
    {
        codepoint = 0;
        if (hex.Length == 0 || hex.Length % 4 != 0)
            return false;
        var chars = new char[hex.Length / 4];
        for (int i = 0; i < chars.Length; i++)
        {
            if (!TryParseHex(hex.Substring(i * 4, 4), out int unit))
                return false;
            chars[i] = (char)unit;
        }
        string text = new(chars);
        if (text.Length == 1)
        {
            codepoint = text[0];
            return true;
        }
        return Rune.TryCreate(text[0], text[1], out Rune rune)
               && (codepoint = rune.Value) >= 0;
    }

    // ── Field collection ─────────────────────────────────────────────────────

    internal static List<(string Name, PdfDict Field)> CollectSignatureFields(
        PdfDocumentReader reader, PdfDict catalog)
    {
        var result = new List<(string, PdfDict)>();
        if (catalog.Get("AcroForm") is not { } acroValue
            || reader.Resolve(acroValue) is not PdfDict acroForm)
            return result;
        var visited = new HashSet<int>();
        void Walk(PdfValue value, string prefix)
        {
            if (value is PdfRef r && !visited.Add(r.Number))
                return;
            if (reader.Resolve(value) is not PdfDict field)
                return;
            string name = field.Get("T") is PdfString t
                ? PdfDocumentReader.DecodePdfTextString(t.Bytes)
                : string.Empty;
            string fullName = string.IsNullOrEmpty(prefix) ? name
                : string.IsNullOrEmpty(name) ? prefix : prefix + "." + name;
            if (field.GetName("FT") == "Sig")
                result.Add((fullName, field));
            foreach (PdfValue kid in PdfIncrementalUpdate.ResolveArray(reader, field.Get("Kids")))
                Walk(kid, fullName);
        }
        foreach (PdfValue field in PdfIncrementalUpdate.ResolveArray(reader, acroForm.Get("Fields")))
            Walk(field, string.Empty);
        return result;
    }

    private static string UniqueFieldName(string desired, HashSet<string> taken)
    {
        if (!taken.Contains(desired))
            return desired;
        // Signature1 -> Signature2, Signature3, …; other names get a numeric suffix.
        string baseName = desired.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        if (baseName.Length == 0)
            baseName = desired;
        for (int n = 2; ; n++)
        {
            string candidate = baseName + n.ToString(CultureInfo.InvariantCulture);
            if (!taken.Contains(candidate))
                return candidate;
        }
    }

    private static (int OpenAngle, int CloseAngle, int Placeholder) LocatePatchedPlaceholder(byte[] pdf)
    {
        // The patched /ByteRange [0 <open> <close+1> <len>] tells us the placeholder span.
        string text = Encoding.Latin1.GetString(pdf);
        int idx = text.LastIndexOf("/ByteRange [", StringComparison.Ordinal);
        if (idx < 0)
            throw new PdfFormatException("SIG-PLACEHOLDER", "Prepared PDF has no patched /ByteRange.");
        int end = text.IndexOf(']', idx);
        string[] parts = text[(idx + "/ByteRange [".Length)..end]
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4
            || !long.TryParse(parts[1], out long open)
            || !long.TryParse(parts[2], out long range2))
            throw new PdfFormatException("SIG-PLACEHOLDER", "Prepared PDF /ByteRange is malformed.");
        int openAngle = (int)open;
        int closeAngle = (int)range2 - 1;
        int placeholder = (closeAngle - openAngle - 1) / 2;
        if (openAngle < 0 || closeAngle >= pdf.Length || pdf[openAngle] != (byte)'<'
            || pdf[closeAngle] != (byte)'>' || placeholder <= 0)
            throw new PdfFormatException("SIG-PLACEHOLDER", "Prepared PDF /Contents placeholder is malformed.");
        return (openAngle, closeAngle, placeholder);
    }

    private static string Fmt(double value) => value.ToString("F2", CultureInfo.InvariantCulture);
}
