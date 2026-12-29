# Muonroi.Pdf 1.2.0 — Release Notes

Existing-PDF manipulation release for the pure-managed HTML/CSS-to-PDF
engine: password-protected input can now be decrypted, merging preserves
document structure (outlines, links, form fields, named destinations), and
redaction removes vector/image content instead of only covering it. Only
`Muonroi.Pdf` moves to 1.2.0; every other Muonroi package stays at its
current version under per-package SemVer (see `docs/VERSIONING.md`).
Still zero third-party code dependencies — decryption is BCL
MD5/SHA/AES plus a managed RC4, reusing the writer's R=6 hardened hash.

[![Muonroi Studio live demo](assets/demo-1.0.0.png)](https://demo.muonroi.com/?lang=en)

*Live showcase: [demo.muonroi.com](https://demo.muonroi.com) (English: [demo.muonroi.com/?lang=en](https://demo.muonroi.com/?lang=en)) — pricing rules, Studio workflows and governed PDF generation.*

## Highlights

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
- Still no JavaScript in core (by design), no OCR/rasterizer.

## Verification

- Muonroi.Pdf.Tests: 1311/1311 passing (manipulation suite covers
  pikepdf/qpdf-generated encrypted fixtures for R=2, R=3, R=4 RC4,
  R=4 AES-128 incl. cleartext metadata, R=5, R=6 and empty-user-password,
  plus own-writer AES-128/AES-256 round-trips).
- Muonroi.Pdf.Governance.Tests: 64/64 passing.
- Merged/decrypted/redacted outputs verified with qpdf `--check` and
  pikepdf (outline destinations, field names/values, named destinations
  and link targets) in an isolated Docker container.

## Upgrading

Bump `Muonroi.Pdf` to 1.2.0. Its dependencies are unchanged
(`Muonroi.Pdf.Abstractions >= 1.0.1`, `Muonroi.Pdf.Governance >= 1.1.0`).
No code changes required.
