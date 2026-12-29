# Muonroi.Pdf 1.2.0 — Release Notes

Existing-PDF release for the pure-managed HTML/CSS-to-PDF engine, in two
parts: (1) manipulation — password-protected input can now be decrypted,
merging preserves document structure (outlines, links, form fields, named
destinations), and redaction removes vector/image content instead of only
covering it; (2) digital signing — sign **existing** PDFs sequentially with
Vietnamese Unicode appearance stamps, full certificate chains, online
revocation data, external HSM/cloud signers, DocMDP certification, document
timestamps and built-in verification. `Muonroi.Pdf` and
`Muonroi.Pdf.Abstractions` move to 1.2.0; every other Muonroi package stays
at its current version under per-package SemVer (see `docs/VERSIONING.md`).
Still zero third-party code dependencies.

[![Muonroi Studio live demo](assets/demo-1.0.0.png)](https://demo.muonroi.com/?lang=en)

*Live showcase: [demo.muonroi.com](https://demo.muonroi.com) (English: [demo.muonroi.com/?lang=en](https://demo.muonroi.com/?lang=en)) — pricing rules, Studio workflows and governed PDF generation.*

## Manipulation highlights

- **Decrypt password-protected PDFs** in every `PdfManipulator` operation
  (inspect, merge, split, extract pages/text, redact, overlay) with the new
  `PdfOpenOptions` overloads. Standard security handler R=2..6: RC4-40,
  RC4-128, AES-128 (V=4 crypt filters, incl. `/EncryptMetadata false`) and
  AES-256 (V=5, R=5 and R=6). User and owner passwords both work; each
  supplied password is tried as both. Permissions-only documents (empty
  user password) open automatically, like desktop readers. Output is
  always written unencrypted.
- **Merge preserves structure**: outlines/bookmarks (concatenated in input
  order, destinations remapped by page offset), link annotations (internal
  GoTo — direct and named — plus URI), AcroForm fields with widgets kept
  attached to their pages, and named destinations. Name collisions are
  renamed deterministically (`customer` → `customer (2)`, so
  `customer.name` becomes `customer (2).name`; `chapter1` →
  `chapter1 (2)`) and references from the renamed document are rewritten.
  Extract/split keep the structure that targets the selected pages;
  outline items pointing at excluded pages are dropped with their
  children promoted, and links to excluded pages are removed rather than
  copying the excluded page into the output.
- **Deeper redaction**: vector fill/stroke paths, image/form XObject
  placements, inline images and direct shading intersecting a redaction
  rect are removed from the content stream (not just covered by the black
  box), XObject resources that become unused are unreferenced so their
  bytes leave the file, and `/ActualText`/`/Alt`/`/E` marked-content
  entries are stripped. Text blanking works as before.

## Text extraction: form XObjects

- `PdfManipulator.ExtractTextAsync` now recurses into form XObjects
  (`Do` operator) with their own resources, tracking `cm`/form-matrix
  translation and scale for word/line spacing. Stamped overlay text —
  including the invisible OCR text layer from `Muonroi.Pdf.Ocr` — is now
  extracted instead of silently skipped. Behavior change: documents whose
  pages stamp text via form XObjects return more extracted text than before.
- OCR-layer robustness: extraction no longer returns empty/garbled text on
  searchable layers from external OCR tools — form XObjects without
  `/Subtype`, fonts/XObjects defined only at page level while the form
  carries partial `/Resources`, direct CIDFontType2 fonts and ToUnicode
  codespace variants (`<0000><FFFF>`) are handled, and inline images whose
  `EI` terminator sits on its own line no longer swallow the rest of the
  content stream (including a following OCR overlay stamp).

## New APIs

- `Muonroi.Pdf.Manipulation.PdfOpenOptions` (`Password`, `OwnerPassword`).
- Password overloads for `PdfManipulator.Inspect`, `MergeAsync` (single
  password for all inputs, or per-input `IReadOnlyList<PdfOpenOptions?>`),
  `ExtractPagesAsync`, `SplitAsync`, `ExtractTextAsync`, `RedactAsync`
  and `OverlayAsync` (separate options for base and overlay documents).
- Typed errors via the existing `PdfSecurityException` with rule ids
  `manipulation.encrypted` (password required),
  `manipulation.wrong-password`,
  `manipulation.unsupported-security-handler` (certificate/public-key
  handlers, revisions outside R=2..6) and
  `manipulation.password-too-long`.

```csharp
var open = new PdfOpenOptions { Password = "user-pw" }; // or OwnerPassword
var info = PdfManipulator.Inspect(pdf, open);           // info.IsEncrypted == true
byte[] merged = await PdfManipulator.MergeAsync(
    [encryptedPdf, plainPdf], [open, null]);
```

## Breaking changes

- No breaking API changes: no public API was removed or changed; all new
  surface is additive overloads plus `PdfOpenOptions`. (Source-level note:
  a call passing a bare `null` as the second argument to `MergeAsync` /
  `ExtractTextAsync` / `Inspect` is now ambiguous between the limits and
  open-options overloads — pass a typed null or named argument.)
- Behavior changes, all in existing-PDF manipulation output:
  - Permissions-only encrypted input (empty user password) now opens
    instead of throwing; `Inspect` returns its pages/metadata with
    `IsEncrypted=true` instead of zero pages.
  - Merge/extract/split/overlay output now carries outlines, named
    destinations, AcroForm fields and remapped links that were previously
    dropped or left pointing at copied orphan pages. `/PageMode` becomes
    `/UseOutlines` when outlines exist.
  - Link annotations with action types other than GoTo/URI (JavaScript,
    Launch, GoToR, …) lose their action; a link left without a
    destination is dropped. Chained actions (`/Next`) are not preserved.
  - Redaction removes intersecting vector/image/shading operators and
    strips `/ActualText` etc. With the default
    `PdfRedactOptions.ScrubMetadata=true`, redacted output also drops
    outlines, named destinations and form fields (their titles/values can
    contain the redacted text); set it to `false` to preserve them.
  - Corrupt stream data now surfaces as `PdfFormatException`
    (`manipulation.stream-decode`) instead of `InvalidDataException`.

## Deprecated (Obsolete) APIs

- None.

## Known limits (honest)

- Decryption: Standard handler only — no certificate/public-key handlers.
  R≤4 passwords are treated as Latin-1 byte strings; R=5/6 passwords use
  FormKC-normalized UTF-8 truncated to 127 bytes (SASLprep approximation,
  same as the writer). Damaged-xref recovery does not combine with
  encryption.
- Preservation: structure tree (`/StructTreeRoot`), article threads,
  embedded-file/JavaScript name trees, optional-content properties and
  page labels are not carried over. AcroForm `/XFA` is dropped; `/DA`,
  `/DR`, `/Q` come from the first input with a form. Digital signatures
  are copied as fields but invalidated by the rewrite, as in every editor.
- Redaction: a form XObject is removed whole when its box intersects;
  content inside form XObjects, Type3 glyphs and tiling patterns that do
  not intersect as a whole is not scrubbed. A painting clipping path is
  kept as clip-only (geometry retained) so later content stays clipped.
  Rects are in unrotated page space (rotation/CropBox origin ignored).
- Still no JavaScript in core (by design). Rasterization and OCR ship as
  separate opt-in packages (`Muonroi.Pdf.Rasterizer`, `Muonroi.Pdf.Ocr`,
  `Muonroi.Pdf.Ocr.Tesseract`, all 1.0.0) so the core stays zero-dependency.

## Verification

- Muonroi.Pdf.Tests: 1350/1350 passing (manipulation suite covers
  pikepdf/qpdf-generated encrypted fixtures for R=2, R=3, R=4 RC4,
  R=4 AES-128 incl. cleartext metadata, R=5, R=6 and empty-user-password,
  plus own-writer AES-128/AES-256 round-trips).
- Muonroi.Pdf.Governance.Tests: 64/64 passing.
- Merged/decrypted/redacted outputs verified with qpdf `--check` and
  pikepdf (outline destinations, field names/values, named destinations
  and link targets) in an isolated Docker container.

## Upgrading

Bump `Muonroi.Pdf` (and `Muonroi.Pdf.Abstractions`, pulled in transitively) to 1.2.0. Its dependencies are unchanged
(`Muonroi.Pdf.Abstractions >= 1.2.0`, `Muonroi.Pdf.Governance >= 1.1.0`).
No code changes required.
## Signing: sign existing PDFs, sequentially

- `PdfSigner.SignAsync(byte[] pdf, PdfSignatureOptions options)` appends an
  incremental update (ISO 32000-1 §7.5.6): original bytes are never modified,
  so calling it again on the result adds a second signature without
  invalidating the first. `/ByteRange` is patched per revision; a taken field
  name is automatically suffixed (`Signature1` → `Signature2`).
- The same engine backs render-time signing (`PdfRenderOptions.Signature`),
  which is now fully async (no blocking `HttpClient.Send` for TSA).

## Vietnamese Unicode appearance

- Visible stamps embed a subset TrueType font (CIDFontType2, Identity-H,
  ToUnicode) from the bundled Liberation Sans — or a caller-supplied TTF via
  `PdfSignatureAppearance.FontBytes` — so Vietnamese diacritics render exactly
  instead of being transliterated to ASCII through Type1 Helvetica (the old
  behaviour, kept only as a fallback for slim builds without bundled fonts).
- Custom layout: `TextLines` (text, size, color, bold, alignment),
  `TextColor`/`BackgroundColor`/`BorderColor`, PNG/JPEG stamp image
  (`ImageBytes`) and tick badge, both with opacity (`ImageOpacity`,
  `TickOpacity`, emitted as ExtGState).
- `PdfSignatureAppearance.Vietnamese(...)` preset: red text, green tick,
  "Ký bởi / Lý do / Địa điểm / Ngày ký" labels, no card border — matching
  common Vietnamese CA stamps.

## Chains, OCSP/CRL, DSS (PAdES-LT)

- PFX loading now imports the **full container**: the signing certificate
  (private key, digitalSignature usage preferred) plus every intermediate/root,
  ordered signer-first and embedded in the CMS.
- Opt-in online revocation (`FetchRevocationOnline`): OCSP via AIA responders,
  CRLs via CDP, missing issuers via AIA caIssuers — async `HttpClient` with
  per-request timeout, response-size and fetch-count caps, http/https only,
  non-fatal unless `FailOnError`. Results are embedded in the `/DSS` with a
  `/VRI` entry (SHA-1 keyed) in its own incremental revision; an existing
  `/DSS` is extended, not replaced.

## External signing (HSM / cloud CA)

- `IExternalSignature` one-shot: the library builds CMS signed attributes,
  your HSM/remote service returns the raw signature value.
- Two-phase deferred flow: `PrepareExternalSignatureAsync` returns the
  placeholder PDF plus `DataToSign`/`DigestToSign`;
  `CompleteExternalSignatureAsync` embeds the returned signature (optional
  PAdES-T timestamp), and `CompleteExternalSignatureWithCmsAsync` accepts a
  complete CMS from a cloud CA after checking its messageDigest.

## Verification

- `PdfSigner.Verify(pdf)` lists every signature/document timestamp with
  signer, issuer, serial, SubFilter, signing/timestamp times, byte range,
  revision length, `CoversWholeDocument`, per-revision integrity
  (messageDigest + signature value + timestamp imprint), embedded chain
  subjects, offline chain status (trusted / untrusted root / incomplete /
  time-invalid), DocMDP level and `/DSS` presence.

## Certification, field locks, document timestamps

- DocMDP certification (`CertificationLevel` P=1/2/3) with `/Perms` and
  `/Reference` transform params; rejected on non-first signatures.
- Signature field locks (`FieldLockAction` + `LockedFieldNames`) emitted as
  `/Lock` SigFieldLock and FieldMDP reference.
- `PdfSigner.AddDocTimeStampAsync` appends an `ETSI.RFC3161`
  `/DocTimeStamp` — the PAdES-LTA archival step after PAdES-LT.

## Algorithms and placeholder

- SHA-256/384/512 (`HashAlgorithm`), RSA-PSS (`RsaPadding`, RFC 4055 params)
  alongside PKCS#1 v1.5 and ECDSA; ESS signing-certificate-v2 follows the
  chosen hash.
- Configurable `/Contents` placeholder (`ContentsPlaceholderBytes`,
  1 KiB–1 MiB) with an actionable overflow error.
- Async TSA: `IPdfAsyncTsaTokenProvider`, caller-supplied `HttpClient`,
  capped responses; the synchronous path now only supports custom offline
  providers.

## Verified

- Sign an existing PDF twice sequentially (PFX chain signer + simulated HSM
  external signer, SHA-384), verify both: first signature covers its revision
  only, second covers the whole document; tampering breaks the digest check.
- `pdfsig` (Poppler) reports both signatures **Valid** (ETSI.CAdES.detached,
  SHA-256 + SHA-384); `qpdf --check` reports no syntax/stream errors.
- OpenSSL-generated root → intermediate → leaf PFX: all 3 certificates are
  embedded and reported by verification.
- Online OCSP/CRL/AIA fetching exercised against a fake HTTP handler;
  DocMDP/field-lock, DocTimeStamp, SHA-384/512 + RSA-PSS covered by tests.

## Breaking changes (signing)

None. All API additions are new types or new init-only properties with
defaults preserving previous behaviour. Two behavioural notes:

- Visible signature appearances now embed a subset font instead of Type1
  Helvetica, so signed output is larger and stamp text keeps full Unicode.
- Render-time signing now stamps the actual signing time (previously a fixed
  sentinel date in the appearance/`/M`); set
  `PdfSignatureOptions.SigningTimeUtc` for deterministic output.


## Standards: PDF/A-4, PDF/UA-2, PDF/X-4 and PdfValidator

Third part of 1.2.0: the ISO conformance family is completed on the same
pure-managed writer (still zero third-party dependencies).

- **PDF/A-4 / PDF/A-4e / PDF/A-4f** (ISO 19005-4:2020) via
  `PdfRenderOptions.Conformance = PdfAConformance.PdfA4 | PdfA4e | PdfA4f`:
  PDF 2.0 header, XMP `pdfaid:part=4` + `pdfaid:rev=2020` (conformance letter
  `E`/`F` only for the extensions — base PDF/A-4 carries none, per §6.7.3),
  sRGB OutputIntent, embedded subset fonts, no encryption, and **no `/Info`
  dictionary** (§6.1.3 forbids the trailer key without `/PieceInfo`; title and
  author live in XMP only). Embedded files: arbitrary files only under
  PDF/A-4f; base PDF/A-4 and PDF/A-4e accept only attachments that are
  themselves PDF/A-4 identified (typed `PDFA-ATTACHMENT-CONFLICT` otherwise).
  Factur-X stays PDF/A-3-only (`FACTURX-PDFA-CONFLICT` under PDF/A-4*).
  PDF/A-4e engineering annotations (3D/RichMedia) are permitted by the profile
  but not generated by the HTML/CSS writer.
- **PDF/UA-2** (ISO 14289-2:2024) via the new backward-compatible
  `PdfRenderOptions.UaConformance` (`PdfUa1`/`PdfUa2`; legacy
  `EnableTaggedPdf = true` still selects PDF/UA-1): PDF 2.0 header, XMP
  `pdfuaid:part=2` + `pdfuaid:rev=2024`, structure elements in the PDF 2.0
  standard structure namespace (`http://iso.org/pdf2/ssn`, `/Namespaces` +
  per-element `/NS`), `Table/TR/TH/TD` and `L/LI` regrouping of the flat
  reading-order tag stream (words of one cell merge into a single cell
  element), header-cell `/Scope /Column`, `Span`/`Link` wrapped in `P`, and
  all decorative painting (backgrounds, borders, shadows) marked `/Artifact`.
  Nothing is fabricated: missing document language/title, image alternative
  text or table header cells abort with typed `PdfFormatException`
  (`PDFUA2-LANG-MISSING`, `PDFUA2-TITLE-MISSING`, `PDFUA2-FIGURE-ALT`,
  `PDFUA2-TABLE-HEADER`). PDF/UA-2 combines with PDF/A-4 for archival +
  accessible files and is rejected with PDF/A-2/-3 (`PDFUA2-PDFA-CONFLICT`).
  The artifact marking, table regrouping and header scope also apply to
  PDF/UA-1 output, which now passes veraPDF `ua1` as well.
- **PDF/X-4 basic** (ISO 15930-7) via `PdfRenderOptions.XConformance =
  PdfXConformance.PdfX4`: PDF 1.6 header, XMP `pdfxid:GTS_PDFXVersion =
  PDF/X-4:2010` with the `pdfaExtension:schemas` description mirrored in
  `/Info` plus `/Trapped /False`, a single `/S /GTS_PDFX` output intent with
  embedded ICC profile, `/TrimBox` + `/BleedBox` on every page, embedded
  fonts, no encryption. Attachments, signatures, form fields, combination
  with PDF/A or PDF/UA-2, and a missing title are rejected with typed
  `PDFX-*` exceptions. Honest limit: the output intent carries the bundled
  sRGB profile and content keeps DeviceRGB colours — a structural PDF/X-4
  envelope, not a CMYK press-ready workflow; veraPDF has no PDF/X flavour, so
  PDF/X-4 output is verified structurally (`PdfValidator` + qpdf), not by an
  ISO validator.
- **`PdfValidator.Validate(byte[] pdf, PdfValidationProfile profile)`**
  returns a `PdfValidationReport` (`IsValid`, `Issues` with stable
  `Code`/`Severity`/`Message`, `PdfVersion`, `PageCount`) for profiles
  `PdfA2b/A3b/A3u/A4/A4e/A4f`, `PdfUa1/Ua2` and `PdfX4`. Structural checks:
  header version, XMP identification, output intent, encryption, embedded-file
  rules, `/Info` restrictions, embedded fonts, tagged structure (namespace,
  figure alt, table headers, language/title, DisplayDocTitle) and page boxes.
  It never throws on malformed input. It is a fast CI/request-path gate, not
  a replacement for veraPDF (content-stream, colour and font-program rules
  are out of scope).

```csharp
// Archival + accessible Vietnamese invoice (PDF/A-4 + PDF/UA-2)
var options = new PdfRenderOptions
{
    Conformance = PdfAConformance.PdfA4,
    UaConformance = PdfUaConformance.PdfUa2,
    Metadata = new PdfDocumentMetadata { Title = "Hóa đơn GTGT số 0000123", Language = "vi-VN" }
};
(byte[] pdf, _) = await MPdf.RenderToBytesAsync(html, options);
PdfValidationReport report = PdfValidator.Validate(pdf, PdfValidationProfile.PdfA4);
```

### Verified (standards)

- Vietnamese VAT invoice rendered at every level (PDF/A-2b, PDF/A-3b+XML,
  PDF/A-4, PDF/A-4e, PDF/A-4f+XML, PDF/UA-1, PDF/UA-2, PDF/A-4+PDF/UA-2,
  PDF/X-4): `PdfValidator` clean for each profile, `qpdf --check` clean.
- veraPDF 1.30.4 (Docker): flavours `2b`, `3b`, `4`, `4e`, `4f`, `ua1`, `ua2`
  **PASS**, including the combined PDF/A-4+PDF/UA-2 file under both `4` and
  `ua2`. PDF/X-4 has no veraPDF flavour (structural verification only).
- 23 new standards tests (invoice per conformance + unhappy cases: encryption
  conflicts, attachment rules, missing lang/title/alt/table-header, profile
  combinations, validator issue codes on plain/wrong-profile/encrypted/
  garbage input).

### Breaking changes (standards)

None. All additions are new enum members and init-only options with defaults
preserving previous behaviour. Two behavioural notes for tagged output
(`EnableTaggedPdf` / `UaConformance`): decorative painting is now wrapped in
`/Artifact` marked content and table/list tags are regrouped into
`Table/TR/cell` and `L/LI` nesting with header `/Scope`, so tagged bytes
change (structure semantics improve; this is what makes veraPDF `ua1` pass).
