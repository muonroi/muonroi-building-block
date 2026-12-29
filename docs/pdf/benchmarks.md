# Muonroi.Pdf benchmarks

> **Status:** staging draft, measured 2026-12-29. Numbers below are from one
> reproducible harness run, not a marketing claim. Where a later fix changed a
> result, it is listed separately under [Updates since this run](#updates-since-this-run-2026-12-29)
> and is **not** folded into the tables, because it was not re-measured in the
> same harness.

Muonroi.Pdf is a pure-managed, zero-native-dependency HTML/CSS → PDF engine
(Apache-2.0), with existing-PDF manipulation, digital signing, rasterization
and searchable OCR in companion packages. This page compares it, on identical
inputs where the input model allows it, against the engines .NET teams
usually evaluate instead.

## Headline results

- **HTML rendering:** Muonroi rendered the Vietnamese invoice in **5.4 ms**
  (median) and a 1,000-row table in **414 ms** — roughly 20× faster than
  headless Chromium and 37× faster than iText pdfHTML on the invoice, and
  15× faster than iText on the table, at a fraction of iText's managed
  allocation (16.4 MB vs 2,680 MB on the table).
- **Code-first comparison:** QuestPDF (which has no HTML input) was fastest
  on the 1,000-row table (324 ms) but paginated it into **39 pages** where
  the HTML engines produced 18–20, so that row is not like-for-like — see
  [Caveats](#caveats-read-before-quoting).
- **Signing / manipulation:** Muonroi merged 10 invoices in **3.9 ms**
  (iText 6.5 ms) and decrypted an AES-256/R6 file with the *user* password in
  **4.1 ms**, where iText refused the copy operation under user-password
  permissions. Signing was slower and larger than iText in this run
  (91 ms / 73,899 B vs 11 ms / 36,800 B); the size gap has since been mostly
  closed — see Updates.
- **Rasterize / OCR:** page rasterization at 150 dpi took 222 ms
  (supersample 1) vs 275 ms for Poppler including process spawn; searchable
  OCR (Tesseract `vie+eng`, 200 dpi) took 2,930 ms/page at 92.9 mean
  confidence with 100% key-token recall on this fixture.

## Methodology

- **Isolation:** all engines ran inside a single Docker container
  (`muonroi-ocr-test:latest`) on one VPS, so no engine had a host advantage.
  The VPS was shared and there was **no CPU pinning**; treat absolute
  milliseconds as indicative and ratios as the signal. Four full runs were
  made; results were stable within ±15%, and the tables use the final run.
- **Timing:** one warmup iteration, then median (and min) of 5 repetitions
  for invoice / sign / merge / decrypt / rasterize, 3 repetitions for the
  1,000-row table and OCR. Chromium timing excludes browser launch (browser
  pre-launched, new page per repetition); WeasyPrint timing excludes
  interpreter start and import.
- **Allocation:** median delta of `GC.GetTotalAllocatedBytes` around each
  repetition. This is **managed allocation only** — Chromium's and
  Tesseract's subprocess memory is excluded, which flatters both. End-of-run
  process RSS was 503–693 MB.
- **Correctness check:** every generated PDF was re-opened and text-extracted
  (iText extractor / `pdftotext`); outputs had to contain the expected
  Vietnamese strings (`HÓA ĐƠN`, `Sản phẩm số 1000`) to count as `ok`.
- **Inputs:** the same two HTML templates for every HTML engine — a
  Vietnamese VAT invoice (8 rows) and a 1,000-row report table with a
  repeating header group. QuestPDF received a hand-written code-first
  equivalent (it cannot consume HTML). Signing used the Muonroi-rendered
  invoice as input, a self-signed RSA-2048 certificate, CAdES, and a visible
  stamp; signatures were cross-verified (Muonroi verifies iText's and vice
  versa).

### Versions measured

| Engine | Version / build |
|---|---|
| Muonroi.Pdf | 1.2.0 candidate: signing worktree `0557d05f` (Pdf/Abstractions/Governance) + OCR/rasterizer `03cd4228` |
| iText | pdfHTML 6.3.4, kernel/sign 9.8.0 (+ Bouncy Castle adapter) |
| QuestPDF | 2025.12.0, Community license setting, code-first equivalent documents |
| Chromium | 156, headless, via PuppeteerSharp 20.2.5 |
| WeasyPrint | 70.0 |
| Poppler | `pdftoppm`, rasterize reference only |
| Tesseract | via Muonroi.Pdf.Ocr.Tesseract, `vie+eng`, 200 dpi |

Muonroi was configured with `Policy.AllowModernLayout = true` (flex/grid
enabled). Apryse, Aspose, Syncfusion, IronPDF and DinkToPdf were compared on
features and licensing only (commercial / archived) and were **not**
benchmarked; no performance claim is made about them here.

## Results

### Rendering (median ms / output bytes / pages / managed alloc MB)

| Case | Muonroi | QuestPDF (code) | Chromium | iText | WeasyPrint |
|---|---|---|---|---|---|
| Invoice (VN) | **5.4** / 19,252 / 1 / 0.73 | 5.5 / 21,405 / 1 / 0.19 | 118.9 / 65,361 / 1 / 0.93* | 199.3 / 31,441 / 1 / 53.8 | 108.2 / 12,542 / 1 / — |
| 1,000-row table | 414.3 / 217,983 / 18 / 16.4 | **323.6** / 147,996 / **39** / 10.2 | 1,016 / 1,246,852 / 18 / 19.9* | 6,278 / 192,203 / 19 / 2,680 | 8,853 / 115,110 / 20 / — |

Minima: invoice Muonroi 4.8 ms, QuestPDF 5.2 ms, WeasyPrint 93.6 ms,
Chromium 106.6 ms, iText 192.1 ms. Table Muonroi 353.7 ms, QuestPDF
296.5 ms, Chromium 1,002.9 ms, iText 5,939.6 ms, WeasyPrint 8,567.4 ms.
\* Chromium allocation excludes the browser process.

Notes: WeasyPrint produced the smallest files in both cases. Chromium's
table output was ~5.7× Muonroi's size. Muonroi's 1,000-row median improved
from 613–798 ms in the previous comparison round to ~414 ms.

### Signing an existing PDF

Input: the Muonroi invoice PDF; self-signed RSA-2048; CAdES; visible stamp.

| Engine | Median ms | Output bytes | Notes |
|---|---|---|---|
| Muonroi `PdfSigner.SignAsync` (Vietnamese preset) | 91.2 (51.7–55.5 in runs 1–3) | 73,899 | Verify: 1 signature, integrity valid; stamp keeps full Vietnamese diacritics |
| iText `PdfSigner.SignDetached` | 11.0 | 36,800 | Muonroi verifies the iText-signed file; iText's default appearance mangles Vietnamese diacritics in the stamp text |

The appearance was not like-for-like: Muonroi embedded a subset font for its
Vietnamese stamp and reserved a 16 KB signature placeholder, which accounts
for most of the +37 KB. Both have since been optimized (see Updates).

### Manipulation

| Case | Muonroi | iText |
|---|---|---|
| Merge 10× invoice | **3.9 ms**, 189,422 B, 10 pages, 2.25 MB alloc | 6.5 ms, 180,397 B, 10 pages, 5.93 MB alloc |
| Decrypt AES-256 (R6, Muonroi-written) → plain | **4.1 ms** with the **user** password, 19,313 B | User password: refused (`BadPasswordException`, copy requires owner password); owner password: 70.0 ms, 18,678 B |

The encrypted file opens in Poppler with the user password, so this is a
permissions-enforcement difference, not an interop failure.

### Rasterize (invoice page 1, 150 dpi PNG)

| Engine | Median ms | PNG bytes | Managed alloc |
|---|---|---|---|
| Muonroi, supersample 2 (default at the time) | 694 | 70,570 | 1,220 MB |
| Muonroi, supersample 1 | **222** | 51,546 | 338 MB |
| Poppler `pdftoppm` (incl. process spawn) | 275 | 180,822 | — |

Image similarity vs Poppler was SSIM 0.9854 in the prior round (not
re-measured here). The allocation figures were the known weak point and
have since been reduced by ~97% (see Updates).

### Searchable OCR (image-only scan at 200 dpi → Tesseract `vie+eng`)

- Muonroi pipeline: **2,930 ms/page** median, 94,752 B output, 469.6 MB
  managed alloc (including rasterize + Tesseract subprocess orchestration).
- 246 words, mean confidence **92.9**, key-token recall **15/15 (100%)** on
  this fixture.
- Known bug at measurement time: Muonroi's own `ExtractTextAsync` returned
  empty text for its own OCR layer (invisible-text rendering mode), while
  `pdftotext` extracted it correctly. Fixed since — see Updates.

## Licensing snapshot (indicative, accessed 2026-12-29)

Prices change; verify with each vendor before budgeting. This table is a
positioning summary, not a quote.

| Engine | License model (indicative) | HTML/CSS | Signing | Native deps |
|---|---|---|---|---|
| **Muonroi.Pdf** | Apache-2.0, unconditional | Yes | Yes (incl. VN/HSM/LTA workflows) | None (pure managed) |
| iText | AGPL or commercial quote | Yes (pdfHTML) | Yes | Managed + Bouncy Castle |
| QuestPDF | Free only under $1M revenue; Pro $1,999/yr, Enterprise $4,999/yr | No (code-first) | No | Native Skia |
| Chromium headless | Free (BSD-style) | Yes + JavaScript | No | Full browser binary |
| WeasyPrint | Free (BSD) | Yes, paged-media CSS | No | Python + Pango/Cairo |
| Apryse | From ~$1,500/yr, modular | Yes | Yes | Native |
| Aspose.PDF | From ~$1,199 perpetual (MIT FOSS subset exists) | Yes | Yes | Managed/native mix |
| Syncfusion | ~$1,199/dev/yr, community caps | Yes | Yes | Native Blink |
| IronPDF | From ~$999 perpetual; OCR separate | Yes (embedded Chromium) | Limited | Embedded Chromium |
| DinkToPdf / wkhtmltopdf | Free, **archived 2023**; unsafe with untrusted HTML | Legacy WebKit | No | Native Qt WebKit |

## Updates since this run (2026-12-29)

These landed after the harness run (develop `ab60eb52`, PR #45 merged) and
are reported from their own verification, **not** re-measured above:

- **OCR text extraction fixed:** `ExtractTextAsync` now returns the OCR
  layer's text (the empty-result bug above is closed).
- **Rasterizer allocation:** supersample 1 and 2 both down to **11.1 MiB**
  managed allocation (from 338 MB / 1,220 MB in the table above).
- **Standards conformance:** veraPDF validation now **passes** for
  PDF/A-4 and PDF/UA-2 output (in addition to the previously shipped
  PDF/A-3 / Factur-X path).
- **Signing size:** Vietnamese-preset signed invoice is now **23,890 B**
  with one signature and **32,036 B** with two (was 73,899 B for one),
  via auto-sized signature placeholder, stripped/reused appearance fonts
  and compressed revisions (1.2.1). That puts a single Muonroi signature
  below iText's 36,800 B from this run — but on a different build, so treat
  it as directional until the harness is re-run.

## Caveats (read before quoting)

1. **QuestPDF is not an HTML engine.** Its documents were hand-written
   equivalents; its 1,000-row table paginated to 39 pages vs 18–20 for the
   HTML engines (different row heights/margins), so its table time and size
   are not directly comparable. It remains the code-first speed/DX
   benchmark; Muonroi's claim is HTML-in at comparable speed.
2. **Single shared VPS, no CPU pinning, one container.** Absolute times
   will differ on your hardware; signing median alone varied 52–91 ms
   across runs. Re-run the harness on your target instance class.
3. **Startup excluded where noted:** Chromium launch and WeasyPrint
   import are not in their numbers; Muonroi/iText/QuestPDF numbers are
   in-process calls after warmup. Cold-start behaviour differs.
4. **Allocation is managed-only.** Chromium and Tesseract subprocess memory
   is excluded; do not compare those cells against in-process engines.
5. **Signing appearance differed** (embedded-font Vietnamese preset vs
   iText default), affecting both time and size.
6. **One invoice, one table, one scan.** Real templates with images, web
   fonts, flex/grid, or complex scripts will rank engines differently.
   Chromium remains the fidelity/JavaScript benchmark; Muonroi has no
   JavaScript by design (see the CSS support matrix for the exact subset).
7. **Prices are indicative as of 2026-12-29** and exclude support tiers,
   OEM/redistribution terms and negotiation.

## Reproduce it

The harness is a single .NET console program plus a small Python script for
WeasyPrint. It is staged to be copied into the repo at `benchmarks/pdf-vs/`:

| File | Purpose |
|---|---|
| `benchmarks/pdf-vs/Program.cs` | All .NET cases: render, sign, merge, decrypt, rasterize, OCR; writes `out/*.pdf`, `out/invoice.html`, `out/table1000.html` and prints `RESULT …` lines |
| `benchmarks/pdf-vs/PdfVs2.csproj` | net9.0; pins iText pdfHTML 6.3.4 / sign 9.8.0, PuppeteerSharp 20.2.5, QuestPDF 2025.12.0; project-references the Muonroi.Pdf sources under test |
| `benchmarks/pdf-vs/weasy.py` | WeasyPrint 70.0 render cases; reads the HTML files `Program.cs` emitted into `out/` |

To re-run:

1. Copy the three files above into `benchmarks/pdf-vs/` in a checkout of
   the commit you want to measure, and fix the `ProjectReference` paths in
   `PdfVs2.csproj` to point at that checkout's `src/Muonroi.Pdf*` projects
   (the staging harness referenced them via a `src/src/…` mount layout).
2. Run inside Docker (any .NET 9 SDK image with Chromium, Poppler and
   Tesseract `vie+eng` installed) so host differences don't leak in:
   set `CHROME_PATH` if Chromium is not at `/usr/bin/chromium`.
3. `dotnet run -c Release` — this prints one `RESULT` line per case
   (median/min ms, bytes, pages, alloc MB) and leaves the PDFs in `out/`
   for visual/text inspection.
4. `python3 weasy.py` (with `weasyprint==70.0` importable; the staging run
   used a `pip --target` directory on `sys.path`) for the WeasyPrint rows.
5. Compare medians across at least two full runs; expect ±15% on a shared
   host. If you publish numbers, publish the commit, container image,
   instance type and the `RESULT` lines with them.

## What we are not claiming

- No claim against Apryse/Aspose/Syncfusion/IronPDF performance (not
  measured), and no claim of browser-grade CSS/JS fidelity — Chromium wins
  that by construction.
- No claim that these two templates represent your workload. The harness
  is public precisely so you can swap in your own invoice/report HTML and
  measure that instead.
