# Batch printing and long-document qualification

These are separate tests. A batch produces independent files with distinct identifiers. A long document is one HTML string, one conversion and one PDF. Page count, file count and rows per table are independent.

## Automatic pagination of long tables

Each [batch trial](table-batch-results.csv) prints 30 distinct PDFs on one worker. Each report contains 1,000 data rows with a repeating table header. Timing begins after five warmups and includes file writes. Poppler checked all 810 files for job and row content after timing. Both Muonroi builds produced 26 pages per report. DinkToPdf with one SynchronizedConverter and shrinking enabled produced 22. All reports use generated data.

Medians below come from six trials per engine under default settings. Runner order covers all six permutations on the same four logical CPUs. Docker limited each container to 4 CPUs and 1 GiB. The host was shared with other jobs. The p95 column is the median of the per-trial p95 values. Keep the ranges in the CSV in mind when comparing latency.

| Renderer | Batch seconds | p50 ms | p95 ms | Peak process MiB |
| --- | ---: | ---: | ---: | ---: |
| Muonroi.Pdf 6e8870d2 | 2.685 | 81.78 | 157.47 | 104.85 |
| Muonroi.Pdf updated | 2.462 | 68.90 | 144.92 | 109.85 |
| DinkToPdf | 8.084 | 258.60 | 333.71 | 82.75 |

Median batch time fell 8.3% and median p95 fell 8.0% compared with 6e8870d2. Median peak memory **rose 5.00 MiB**. The slowest updated trial took 5.59 seconds and its p95 was 284.56 ms. We retained all trials, including the slowest DinkToPdf trial of 13.62 seconds. These results do not establish a latency guarantee.

### Separate heap limit experiment

Three more trials per engine ran on a separate set of four logical CPUs with the same container limits and a 24 MiB .NET heap limit for all three workers. [Microsoft's GC configuration reference](https://learn.microsoft.com/en-us/dotnet/core/runtime-config/garbage-collector#heap-limit) defines this limit for managed heap and GC bookkeeping. Native memory and other process costs still contribute to peak RSS.

| Renderer | Batch seconds | p95 ms | Peak process MiB |
| --- | ---: | ---: | ---: |
| Muonroi.Pdf 6e8870d2 | 2.539 | 123.37 | 83.86 |
| Muonroi.Pdf updated | 2.196 | 126.32 | 83.27 |
| DinkToPdf | 7.406 | 290.37 | 82.48 |

This setting belongs to the isolated worker experiment. The library leaves the application's GC settings unchanged. The 24 MiB budget was tested only with this single-worker table workload. A larger document or a shared application can exhaust that heap. Do not apply the test budget to a general PDF service.

### Render-to-bytes allocation checks

The [in-memory load test](table-load-results.csv) ran four alternating trials per Muonroi build. It renders the same input to bytes, checks the PDF envelope, and excludes file I/O. Each trial uses 30 reports per worker. Cumulative managed allocations per report and process peak memory measure different costs.

| Workers | Version | MB allocated per report | Peak MiB | p95 ms |
| ---: | --- | ---: | ---: | ---: |
| 1 | Muonroi.Pdf 6e8870d2 | 20.48 | 103.75 | 158.62 |
| 1 | Muonroi.Pdf | 9.09 | 108.67 | 184.35 |
| 4 | Muonroi.Pdf 6e8870d2 | 20.51 | 149.82 | 244.52 |
| 4 | Muonroi.Pdf | 8.83 | 139.31 | 265.23 |

Compared with 6e8870d2, the updated worker allocated 55.6% less per report with one worker and 57.0% less with four. The four-worker peak fell 10.51 MiB. The single-worker peak rose 4.92 MiB. In this separate in-memory workload, p95 rose at both concurrency levels, even though the four-worker median duration for 120 reports fell from 4.64 to 4.41 seconds.

Short plain lines are measured before emission. Wrapping, links, fields and counters keep their full layout path. Pagination retains continuous coordinates for repeated headers and group bands while reusing owned body positions. The writer formats border coordinates once per cell and compresses commands incrementally within one page stream. The built-in writer can transfer an exact-size private byte buffer to the caller.

Three saved table samples, all 268 offline renders and the separate 10,000- and 15,000-page exports matched 6e8870d2 byte for byte. The new CI probe allows 12 MB of managed allocations per 1,000-row report. The existing 160-row and 1,000-page gates also passed. Production values, assets and concurrency still require validation.

From the reproduction setup below, run the following commands for the updated worker. Rotate workers between trials for the comparison. Use a separate container for every invocation.

~~~powershell
docker @runArgs pdf-batch:8 python3 /tools/batch.py $dll --workers 1 --rows 1000 --counts 30
docker @runArgs -e DOTNET_GCHeapHardLimit=0x1800000 pdf-batch:8 python3 /tools/batch.py $dll --workers 1 --rows 1000 --counts 30
docker @runArgs pdf-batch:8 dotnet $dll --print-load 1000 1 30
docker @runArgs pdf-batch:8 dotnet $dll --print-load 1000 4 120
~~~

## Peak memory across document sizes at 6e8870d2

The [single-document measurements](peak-results.csv) compare the published ebfe048c worker, the updated renderer and DinkToPdf with one SynchronizedConverter. Each process warmed up on three short forms before converting a single HTML document to bytes. Poppler then validated page counts and content markers on every page. The 75 timed files all passed. See Reproduction below for the Docker limits and commands.

The table shows **median conversion time in ms / median peak process memory in MiB**. Peak memory includes startup and warmup. Compare process peaks across engines because managed allocations exclude native wkhtmltox memory. Runner order rotated on four logical CPUs. Other jobs ran on this host, including the table workload on a separate CPU set. The CSV includes observed timing ranges.

| Pages | Trials per engine | ebfe048c | Updated | DinkToPdf |
| ---: | ---: | ---: | ---: | ---: |
| 5 | 3 | 2.57 / 60.94 | 2.56 / 52.81 | 7.90 / 58.59 |
| 30 | 3 | 11.49 / 62.97 | 10.85 / 54.38 | 23.19 / 59.53 |
| 300 | 5 | 131.82 / 83.28 | 124.86 / 69.69 | 188.15 / 68.75 |
| 1,000 | 5 | 390.09 / 103.41 | 329.94 / 98.52 | 665.79 / 91.41 |
| 3,000 | 3 | 1,030.43 / 175.55 | 993.40 / 149.42 | 3,325.78 / 157.19 |
| 5,000 | 3 | 1,383.11 / 235.42 | 1,275.64 / 199.25 | 6,797.44 / 221.72 |
| 10,000 | 3 | 2,354.66 / 349.57 | 2,082.27 / 323.66 | 22,212.93 / 380.78 |

The updated renderer used 13.59 MiB less memory at 300 pages and 36.17 MiB less at 5,000 pages than ebfe048c. DinkToPdf retained a 0.94 MiB advantage at 300 pages and 7.11 MiB at 1,000. Median cumulative managed allocations at 1,000 pages fell from 88.25 to 57.37 MB. The CI budget is now 72 MB for that case and remains 5.5 MB per 160-row report.

Embedded fonts load on demand. Layout reuses positions it owns when no repeated bands or table headers depend on them. Plain single-word cells avoid intermediate line lists. The writer reuses compression buffers and resource maps within each document and releases oversized scratch buffers between pages. Public options and default limits are unchanged.

### Tables with automatic page breaks at 6e8870d2

The [table run](flow-table-results.csv) uses one worker and 30 independent reports of 1,000 rows each per trial. The values below are medians of three trials per engine. Batch time includes file writes. All 270 reports passed job and row validation.

| Engine | Pages per batch | Seconds per batch | p50 ms | p95 ms | Peak MiB |
| --- | ---: | ---: | ---: | ---: | ---: |
| Muonroi.Pdf ebfe048c | 780 | 2.445 | 68.19 | 167.58 | 106.76 |
| Muonroi.Pdf | 780 | 2.480 | 65.67 | 169.46 | 104.31 |
| DinkToPdf | 660 | 6.188 | 203.98 | 234.21 | 82.80 |

Against ebfe048c, the updated renderer saved 2.45 MiB, while median batch duration rose 35 ms and p95 rose 1.87 ms. Batch time ranges overlap. DinkToPdf used 21.51 MiB less peak memory and produced 22 pages per report with shrinking enabled. Muonroi produced 26. Compare per-report times with that pagination difference in mind.

Separate 10,000- and 15,000-page exports and 268 offline renders matched ebfe048c byte for byte. These checks use generated data. Production peak memory and the maximum practical page count depend on the application workload and resource budgets.

## Previous long-document run at ebfe048c

The [earlier comparison](footprint-results.csv) uses the same forced-break HTML, .NET 8 and per-container Docker limits as the previous run. Each trial starts a new process, warms it on three short forms and times conversion to bytes. Poppler checks the page count and all sheet, row, port, lot and approval markers after timing. The baseline is the published worker from 70018640. Runner order rotates on the same four logical CPUs. Other work ran on this host, including separate tests on disjoint CPU sets. The CSV includes elapsed ranges to show the variation.

Each cell gives **median milliseconds / median peak process MiB**. The 15,000-page case is a single timed extension on a separate four-CPU set with the same 1 GiB limit. Sample exports are excluded from timings.

| Pages | Trials | 70018640 | ebfe048c | DinkToPdf |
| ---: | ---: | ---: | ---: | ---: |
| 5 | 3 | 2.95 / 61.6 | 2.66 / 61.1 | 9.98 / 58.8 |
| 30 | 3 | 17.28 / 65.0 | 13.88 / 63.0 | 25.83 / 59.4 |
| 300 | 5 | 206.93 / 95.6 | 141.28 / 83.4 | 211.24 / 68.6 |
| 1,000 | 5 | 782.18 / 151.2 | 432.52 / 103.6 | 721.42 / 91.4 |
| 1,001 | 3 | 774.90 / 150.4 | 479.81 / 103.7 | 790.38 / 91.6 |
| 3,000 | 3 | 1,673.16 / 273.0 | 1,099.38 / 172.5 | 3,465.54 / 156.9 |
| 5,000 | 3 | 2,284.25 / 403.3 | 1,713.06 / 235.3 | 7,412.39 / 221.7 |
| 10,000 | 3 | 4,269.59 / 727.1 | 3,038.34 / 355.4 | 25,196.06 / 380.3 |
| 15,000 | 1 | n/a | 3,977.03 / 493.5 | 93,814.54 / 539.2 |

At 10,000 pages, peak memory fell by 51.1% and managed allocations fell from 1,488 to 851 MB. These allocations are cumulative over a render. The DinkToPdf managed column omits wkhtmltox native allocations, so compare process peaks across engines. At 300 and 1,000 pages the updated renderer was faster than the reference and still needed more peak memory.

The same 10,000-page export and 268 offline input PDFs matched the preceding Muonroi build byte for byte. As a separate check with automatic pagination, four 1,000-row tables passed row and job validation on each renderer. Both Muonroi builds produced 104 pages in total. DinkToPdf produced 88 with shrinking enabled. These checks use generated values. They do not establish a production maximum.

The cascade reuses styles within a document for tag-only selectors when the tag, exact inline declaration and resolved parent match. Any other attributes or contextual selectors bypass this cache. The 128-entry bound remains in place. Text shares only the inherited subset. Most layout boxes avoid allocating storage for optional positioning, decoration and flex/grid properties. Child collections no longer require a second copy and simple inline runs skip redundant traversal. The CI probe at ebfe048c limited cumulative managed allocation to 110 MB for 1,000 pages and 5.5 MB per 160-row report. Latency and peak RSS are reported separately.

For the 15,000-page check, increase the trusted worker's budgets to 15,000 pages, 300,000 elements and 16 MiB HTML. Keep the 120-second timeout. The reference runner uses the current workload source with the same DinkToPdf and wkhtmltox versions. From the reproduction setup below, run

```powershell
$stretch = @("-e", "PdfConfigs__Limits__MaxPages=15000", "-e", "PdfConfigs__Limits__MaxElementCount=300000",
    "-e", "PdfConfigs__Limits__MaxHtmlBytes=16777216", "-e", "PdfConfigs__Policy__UseConfiguredDocumentLimits=true",
    "-e", "PdfConfigs__Limits__MaxRenderDurationMs=120000")
docker @runArgs @stretch pdf-batch:8 python3 /tools/pages.py $dll --expected-limit 15000 --pages 15000
```

## Previous single-document run at 70018640

Each section starts a new physical page. It includes a Vietnamese heading, port, a three-row table, a distinct lot number and an approval marker. After timing, `pdfinfo` and `pdftotext` check the physical page count and the markers on **every** page. The timer covers conversion to bytes after three short warmups. Saving the large file and verifying it happen outside this timer. Every measurement uses a fresh worker process.

[Extended results](extended-page-results.csv) report three trials per engine per size. Each cell below is the median elapsed time or median peak process memory. The engines used the same generated HTML and the same four logical CPUs with 1 GiB per container. Order rotated across rounds on a shared host.

| Pages | Muonroi.Pdf | DinkToPdf | Muonroi MiB | Dink MiB |
| ---: | ---: | ---: | ---: | ---: |
| 5 | 3.18 ms | 10.64 ms | 61.4 | 58.6 |
| 30 | 16.50 ms | 24.09 ms | 65.0 | 59.4 |
| 300 | 214.04 ms | 209.64 ms | 95.7 | 68.0 |
| 1,000 | 851.51 ms | 760.99 ms | 150.6 | 91.3 |
| 1,001 | 881.63 ms | 777.90 ms | 151.1 | 91.4 |
| 3,000 | 1.649 s | 4.237 s | 273.0 | 157.3 |
| 5,000 | 2.595 s | 8.058 s | 403.3 | 221.9 |
| 10,000 | 5.207 s | 34.236 s | 726.6 | 380.8 |

At 10,000 pages the native managed engine produced 8,264,800 bytes versus 15,751,285 bytes. Its elapsed time ranged from 3.89 to 8.47 s versus 26.14 to 35.93 s. The reference had lower median latency at 300, 1,000 and 1,001 pages and lower memory at every size. Forced breaks isolate pagination. They do not model a dense, automatically paginated table. The separate 1,000-row table check produced 26 pages per file in Muonroi and 22 in Dink with shrinking.

The [original boundary run](page-results.csv) recorded a page refusal at 1,001 and an element-count refusal at 3,000 and above. The updated engine honors [application limits](../../src/Muonroi.Pdf/README.md#page-limits-for-large-documents). With default settings CI accepts 1,000 and rejects 1,001. The trusted worker opted into a 200,000-element budget, 8 MiB HTML, a 120-second timeout and 10,000 pages. A 10,001-page request gave `PAGE-MAX-PAGES` and no output file. The configurable limit applies to the combined physical page count for merged documents.

[DinkToPdf](https://github.com/rdvojmoc/DinkToPdf) wraps wkhtmltopdf. The [native settings reference](https://wkhtmltopdf.org/libwkhtmltox/pagesettings.html) gives no fixed maximum page count. The original run stopped at 10,000 pages. The follow-up above validated 15,000 pages on each renderer. Actual capacity depends on content, available memory and time limits.

## Independent PDFs at 70018640

The runner warms each worker, releases them together, binds the job ID, converts and writes a distinct file on the Linux container filesystem. Timing ends when the last file is closed. It excludes container startup, service initialization, warmups, output validation and transfers to another system. No durable storage flush is requested. Per-job percentiles measure service time including the file write, excluding queue time. The total batch time includes queueing.

| Eight-row forms | Muonroi 1 worker | Dink 1 process | Muonroi 4 workers | Dink 4 processes |
| ---: | ---: | ---: | ---: | ---: |
| 30 | 0.121 s | 0.396 s | 0.044 s | 0.112 s |
| 300 | 1.481 s | 3.465 s | 0.377 s | 1.104 s |
| 1,000 | 3.254 s | 11.704 s | 1.475 s | 3.874 s |
| 3,000 | 6.907 s | 42.273 s | 3.601 s | 11.065 s |

The table reports medians over five rounds with rotating runner order on the same four logical CPUs. Poppler verified every job ID, row ID, lot ID and port count. The multi-process runner divides files into contiguous shards. The reported sum of process peaks is an upper bound on the sum of concurrent resident sets, which can also count shared pages more than once.

| Local one-page forms | Muonroi 1 worker | Dink 1 process | Muonroi 4 workers | Dink 4 processes |
| ---: | ---: | ---: | ---: | ---: |
| 30 | 0.406 s | 1.156 s | 0.258 s | 0.737 s |
| 300 | 3.491 s | 13.157 s | 3.487 s | 6.634 s |
| 3,000 | 21.979 s | 112.604 s | 19.006 s | 58.847 s |

Three adapted A4 landscape forms rotated through a single run per configuration with synthetic long values, a PNG logo, a fixed test barcode and unique lot IDs. Poppler checked each output's ID and page count. The first three files per configuration also had two image draws and the expected Code 128 value at 300 DPI. Decode results are resolution-sensitive. One reference sample gave a different symbology at 180 DPI with unrestricted detection. [Batch measurements](batch-results.csv) include the observed time range, CPU, bytes and memory. Across both tables 99,920 files passed the automated checks.

The local archive contained 268 HTML entries, 262 with double-brace markers, and 40 PDFs. Of the PDFs, 22 reported wkhtmltopdf in metadata. No source was paired to a PDF by matching basename or directory, and text similarity did not establish equivalent data. The offline sweep retained identical 96 DPI rasters and extracted text boxes on 268 documents (308 pages) compared with the preceding Muonroi output. 245 files were byte-identical. The other 23 had identical decompressed streams. Production replay still requires corresponding self-contained HTML with the actual bound values, assets and print settings.

## Performance profile at 70018640

The benchmark used Linux amd64, .NET 8.0.34, Docker, a four-CPU quota and 1 GiB per container with no extra swap. Both engines used A4 and 10 mm margins. The local runner used DinkToPdf 1.0.8 with libwkhtmltox 0.12.4, one SynchronizedConverter per process, intelligent shrinking enabled, JavaScript disabled and zero JS delay. The comparison library remains outside the product. Runs shared a host with other work. Pinning tests to separate CPU sets does not isolate thermal, storage and memory pressure. Results are specific to these inputs and this host.

A 20-iteration stage probe on 160 rows measured managed allocation per traversal. It forces two additional tree walks for attribution, so stage numbers cannot be added to estimate request totals.

| Stage | Original bytes | Revised bytes |
| --- | ---: | ---: |
| Policy | 1,833,480 | 13,936 |
| First explicit style walk | 2,910,288 | 426,904 |
| Repeated walk | 2,909,816 | 32,600 |
| Layout with resources | 9,235,512 | 3,311,680 |
| Writer | 3,278,316 | 1,854,840 |

The cascade now retains wrappers only for the lifetime of a styled document. At this revision, tag-only rules reused resolved styles on attribute-free nodes with the same tag and parent map. At 128 entries new keys take the uncached path. Selectors with classes, IDs, pseudo-classes, combinators or attributes disable this optimization. Page compression consumes normalized StringBuilder chunks directly. The buffered writer starts at 16 KiB instead of reserving 256 KiB per document. No global template-data cache or retained customer buffers are required.

[Load results](load-results.csv) use medians across five trials of 1,000 conversions per configuration. They include 100,000 requests in the full matrix plus 20,000 in the focused comparison, all successful. For 160 rows and one caller the focused p50/p95 moved from 20.82/30.83 ms on 8abfdd9c to 13.72/23.82 ms. Managed allocation fell from 14.34 to 5.87 MB per document. The synchronized reference measured 51.57/76.47 ms in this run. Its managed allocation excludes the native engine. Use process memory for cross-engine comparisons.

At four callers the focused run delivered 100.95 documents/s. The full matrix reached 73.4 documents/s at four callers on the same four-CPU quota. The 15/35 ms single-caller latency, 7 MB allocation and 60 documents/s throughput targets passed in the focused run. Median process peaks were 85.78 and 112.30 MiB for one and four callers, above the 70 and 85 MiB targets. Measure large files separately and bound concurrency by observed peak memory. The CI check gates allocation and correctness. Host-dependent timings remain benchmark observations.

One process with four workers rendered 177,664 reports with 160 rows in 347 windows of 512 requests over 1,801.8 seconds with zero errors. The first and last ten windows had median working sets of 105.84 and 108.65 MiB. The peak was 123.21 MiB. This is a bounded observation. The sustained and batch runs preceded the configurable page-budget change. Replaying all 268 local inputs on the updated build produced byte-identical PDFs to the optimized build.

## Reproduction

From the repository root in PowerShell, run the following. The default batch includes 30, 300 and 3,000 independent jobs. A single invocation over the same file count uses one container for all child processes.

```powershell
$bench = (Resolve-Path "benchmarks/Muonroi.Pdf.Benchmarks").Path
$out = Join-Path $env:TEMP "pdf-qualification"
dotnet publish $bench -c Release -o "$out/app"
docker build -t pdf-batch:8 -f "$bench/Dockerfile.batch" $bench
$runArgs = @("run", "--rm", "--network", "none", "--cpus", "4", "--memory", "1g", "--memory-swap", "1g",
    "--mount", "type=bind,source=$out/app,target=/app,readonly",
    "--mount", "type=bind,source=$bench,target=/tools,readonly")
$dll = "/app/Muonroi.Pdf.Benchmarks.dll"
docker @runArgs pdf-batch:8 python3 /tools/check-print.py $dll
docker @runArgs pdf-batch:8 python3 /tools/batch.py $dll --workers 4 --repeat 5 --counts 30 300 1000 3000
docker @runArgs pdf-batch:8 python3 /tools/pages.py $dll --expected-limit 1000
docker @runArgs pdf-batch:8 python3 /tools/pages.py $dll --pages 5 30 300 1000 --repeat 5
$large = @("-e", "PdfConfigs__Limits__MaxPages=10000", "-e", "PdfConfigs__Limits__MaxElementCount=200000",
    "-e", "PdfConfigs__Policy__UseConfiguredDocumentLimits=true", "-e", "PdfConfigs__Limits__MaxRenderDurationMs=120000")
docker @runArgs @large pdf-batch:8 python3 /tools/pages.py $dll --expected-limit 10000 --pages 5 30 300 1000 1001 3000 5000 10000 10001
# Peak memory matrix. Rotate the three runners between trials for comparisons.
docker @runArgs @large pdf-batch:8 python3 /tools/pages.py $dll --pages 5 30 300 1000 3000 5000 10000 --repeat 3
docker @runArgs @large pdf-batch:8 python3 /tools/pages.py $dll --pages 300 1000 --repeat 2
docker @runArgs pdf-batch:8 python3 /tools/batch.py $dll --workers 1 --rows 1000 --counts 30 --repeat 3
docker @runArgs pdf-batch:8 dotnet $dll --print-soak 160 4 1800
& "$bench/measure.ps1" -PublishDirectory "$out/app" -OutputDirectory "$out/load" -Image pdf-batch:8 -Count 1000 -Repeat 5 -Workers 1,4,8,16,32
```

For one-page form replay, bind all business values and assets offline. Give each UTF-8 HTML file one visible `{{jobId}}` placeholder. Use a dedicated read-only folder of approved inputs. The runner rotates through the files in name order. Add `--samples /samples` with a fresh writable output mount to retain the first three PDFs of each batch. Keep private fixtures and generated PDFs outside Git.

```powershell
docker @runArgs --mount "type=bind,source=$forms,target=/forms,readonly" -e PDF_BATCH_FORMS=/forms -e PDF_LANDSCAPE=1 pdf-batch:8 python3 /tools/batch.py $dll --workers 4
```

For an external comparison runner link [PrintWorkload.cs](PrintWorkload.cs) and pass the same HTML to the other renderer with a byte-returning delegate. Use its DLL in place of the benchmark assembly. Run `batch.py` with `--processes 4 --workers 1` for four independent converters and omit `--expected-limit` from `pages.py`. The matrix measures concurrent callers within one process, so its Dink results include queueing.
