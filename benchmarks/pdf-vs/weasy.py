import statistics, time, sys
sys.path.insert(0, "/work/pylibs")
from weasyprint import HTML
for name, reps in [("01-invoice-vn", 5), ("02-table-1000-rows", 3)]:
    src = "out/invoice.html" if name.startswith("01") else "out/table1000.html"
    html = open(src, encoding="utf-8").read()
    pdf = HTML(string=html).write_pdf()  # warmup
    times = []
    for _ in range(reps):
        t0 = time.perf_counter(); pdf = HTML(string=html).write_pdf(); times.append((time.perf_counter()-t0)*1000)
    open(f"out/WeasyPrint-{name}.pdf", "wb").write(pdf)
    print(f"RESULT WeasyPrint {name:28s} bytes={len(pdf)} medianMs={statistics.median(times):.1f} minMs={min(times):.1f}")
