# Muonroi.Pdf 1.2.1 — Release Notes

Signing-size patch for the pure-managed HTML/CSS-to-PDF engine: a signed PDF
no longer carries a fixed 16 KiB signature placeholder and two unstripped
appearance-font subsets. No new public API and no breaking API changes, so
this is a PATCH under the per-package SemVer policy (`docs/VERSIONING.md`);
only `Muonroi.Pdf` moves to 1.2.1, every other Muonroi package stays at its
current version. Still zero third-party code dependencies.

[![Muonroi Studio live demo](assets/demo-1.0.0.png)](https://demo.muonroi.com/?lang=en)

*Live showcase: [demo.muonroi.com](https://demo.muonroi.com) (English: [demo.muonroi.com/?lang=en](https://demo.muonroi.com/?lang=en)) — pricing rules, Studio workflows and governed PDF generation.*

## Measured sizes

Fixture: one-page Vietnamese contract rendered by Muonroi.Pdf (12,843 B),
signed with a self-signed RSA-2048 certificate and the Vietnamese appearance
preset (`Ký bởi: Nguyễn Văn Định / Lý do: … / Địa điểm: Hồ Chí Minh /
Ngày ký: …`), then signed a second time (`Trần Thị Mai`). Same fixture,
before (1.2.0) and after (1.2.1):

| Document | 1.2.0 | 1.2.1 | Change |
| --- | ---: | ---: | ---: |
| Base (unsigned) | 12,843 B | 12,843 B | — |
| Signed once, VN appearance | 67,644 B | 23,890 B | −65% |
| Signed twice sequentially | 120,131 B | 32,036 B | −73% |
| Signed once, invisible | 46,569 B | 16,509 B | −65% |
| Signed once + DSS (PAdES-LT data) | 66,133 B | 24,077 B | −64% |
| Render + sign in one pass | 67,099 B | 24,590 B | −63% |

The first signature revision shrinks from 54,801 B to 11,047 B; the second
from 52,487 B to 8,146 B (font reuse, below). Rendered appearance is
unchanged: the 200 dpi page raster before/after is byte-identical, Vietnamese
diacritics intact.

## What changed

- **Auto-sized `/Contents` placeholder.** When
  `PdfSignatureOptions.ContentsPlaceholderBytes` is not set, the CMS is
  pre-built with a zero digest and a dummy signature of the exact (RSA) or
  maximum (ECDSA) length, so the placeholder is the exact CMS estimate plus a
  64-byte margin instead of a fixed 16,384 B (32 KiB of hex in the file,
  mostly zero padding). A configured RFC 3161 timestamp adds an 8 KiB token
  allowance. If an unpredictable part (timestamp token, external/HSM
  signature value) still overflows, signing grows the placeholder to the
  known CMS length and retries from the original bytes (the external signer /
  TSA may be called again). An explicitly set `ContentsPlaceholderBytes` is
  honored exactly and never retried, as before. The same auto-sizing applies
  to render-and-sign (`PdfRenderOptions.Signature`), two-phase external
  signing (`PrepareExternalSignatureAsync`, estimate-only — see limits) and
  `AddDocTimeStampAsync` (token allowance + grow-and-retry).
- **Appearance fonts: only used glyphs, stripped, reused.** Subsets now
  contain only the glyphs of the lines that actually fit, only the weights
  actually used (a regular-only stamp embeds one font, not two; a custom
  `FontBytes` face embeds a single union subset), and the subsetter drops the
  `name`/`cvt `/`fpgm`/`prep` tables plus per-glyph TrueType instructions for
  appearance fonts (outlines/metrics untouched; stamps render unhinted).
  Liberation Sans regular+bold appearance subsets drop from ~17.4 KB to
  ~5.2 KB compressed. On sequential signing, glyphs already covered by an
  earlier signature's Liberation Sans font (found via its ToUnicode map) are
  reused by reference and only the missing glyphs get a fresh subset, with
  the appearance content switching font resource per run.
- **Compressed incremental revisions.** For PDF 1.5+ unencrypted documents,
  each signing/DSS revision packs its non-stream objects (catalog, page,
  widget, font dictionaries, DSS) into a FlateDecode object stream and writes
  an xref stream instead of a plain xref table. The signature dictionary
  always stays a plain indirect object (its `/ByteRange` and `/Contents` are
  patched and hashed in place). PDF < 1.5 and encrypted documents keep the
  plain xref table. The document reader now resolves revised objects
  newest-revision-first across the `/Prev` chain, so an object revised into
  an object stream is not shadowed by its older plain entry.
- **DSS deduplication.** Identical certificate/OCSP/CRL DER blobs are stored
  once in the Document Security Store (render path and incremental path),
  referenced from every category that listed them.
- **Minimal appearance graphics.** The tick stays vector-drawn; ExtGState
  dictionaries are emitted only for translucent tick/image, shared per
  opacity value, without the optional `/Type`; numbers and the form
  dictionary drop redundant trailing zeros/defaults.

## Breaking changes

None. No public API was added, removed or changed; explicit
`ContentsPlaceholderBytes` values keep their exact meaning, and
`SIG-OVERFLOW` is still thrown when an explicit placeholder is too small.

Behavior changes to be aware of:

- With no explicit placeholder, signed files are much smaller and the
  `/Contents` gap is estimate-sized. Anything that assumed a fixed 16 KiB
  placeholder (e.g. patching a larger CMS into a prepared signature) should
  set `ContentsPlaceholderBytes` explicitly.
- Two-phase external signing cannot grow-and-retry after the digest is sent
  to the HSM: the prepared placeholder is the exact CMS estimate plus margin.
  Completing a prepared signature with a timestamp token, or with a supplied
  CMS larger than the estimate, now needs an explicit
  `ContentsPlaceholderBytes` at prepare time (previously the fixed 16 KiB
  usually absorbed it); otherwise completion fails with `SIG-OVERFLOW`.
- Signing revisions of PDF 1.5+ documents contain an object stream and an
  xref stream. Readers must support PDF 1.5 compressed objects (all
  mainstream readers and validators do; verified with Poppler `pdfsig` and
  `qpdf --check`).

## Deprecated (Obsolete) APIs

None.

## Known limits (honest)

- Font reuse only recognizes embedded Liberation Sans Type0 fonts with
  Identity-H encoding and a parseable ToUnicode map (earlier Muonroi.Pdf
  appearances and body text). Custom appearance fonts are never reused, and
  render-and-sign does not reuse the document body fonts for the stamp.
- Appearance subsets are unhinted and carry no `name` table; at stamp sizes
  this is invisible (byte-identical raster in the fixture), but the subset
  is not a general-purpose font program.
- The placeholder estimate is exact for the CMS structure, chain and RSA
  signature; ECDSA uses the maximum DER length, and timestamp tokens use an
  allowance plus grow-and-retry, so a PAdES-T/LTA signature can still carry
  up to ~8 KiB of placeholder headroom when the TSA token is small.
- A CMS `/Contents` is hex-encoded by the PDF signature format itself, so
  the embedded CMS always costs twice its DER length in the file.

## Verification

- `Muonroi.Pdf.Tests` 1357/1357 and `Muonroi.Pdf.Governance.Tests` 64/64,
  including new size/reuse/strip/dedupe/grow-and-retry tests.
- Sequential double-signing verified with Poppler `pdfsig` in Docker: both
  signatures "Signature is Valid" (self-signed fixture certificates, so
  certificate validation reports unknown issuer as expected), Vietnamese
  signer names preserved; `qpdf --check` reports no syntax/stream errors.
- Before/after appearance sheet rendered with `pdftoppm` at 200 dpi:
  Vietnamese diacritics and the vector tick are unchanged.

## Upgrading

Update the `Muonroi.Pdf` package reference to 1.2.1. No code changes are
required; set `ContentsPlaceholderBytes` explicitly only if you relied on the
old fixed-size placeholder headroom (see Breaking changes).
