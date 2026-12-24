"""Measure one HTML -> one multi-page PDF. Run inside the Linux benchmark image."""
import argparse
import json
from pathlib import Path
import re
import subprocess
import tempfile


def check(pdf, pages):
    info = subprocess.check_output(["pdfinfo", pdf])
    count = int(re.search(rb"Pages:\s+(\d+)", info)[1])
    text = subprocess.check_output(["pdftotext", "-layout", pdf, "-"]).decode()
    parts = text.split("\f")
    if count != pages or len(parts) != pages + 1 or parts[-1].strip():
        raise ValueError(f"Requested {pages} pages, found {count} with {len(parts)-1} page boundaries")
    for i, page in enumerate(parts[:-1], 1):
        key = f"{i:05}"
        if (re.findall(r"SHEET(\d+)", page) != [key] or re.findall(r"APPROVED(\d+)", page) != [key]
                or re.findall(r"LOT(\d+)", page) != [key] * 3
                or re.findall(r"LINE(\d+)", page) != ["1", "2", "3"] or "Hải Phòng" not in page):
            raise ValueError(f"Content mismatch on page {i}/{pages}")


def measure(assembly, pages, maximum):
    with tempfile.TemporaryDirectory() as folder:
        result = subprocess.run(["dotnet", assembly, "--print-pages", str(pages)],
                                cwd=folder, capture_output=True, text=True, timeout=180)
        pdf = Path(folder) / "report.pdf"
        if maximum and pages > maximum:
            # Large tables can hit the DOM policy before the layout page cap.
            if (pages > maximum + 1 and result.returncode == 1
                    and "limit.max-element-count" in result.stderr and not pdf.exists()):
                return dict(pages=pages, status="limit.max-element-count", verified=0)
            if (result.returncode != 1 or "PAGE-MAX-PAGES" not in result.stderr
                    or f"MaxPages = {pages}, limit = {maximum}" not in result.stderr or pdf.exists()):
                raise RuntimeError(f"Unexpected boundary result for {pages} pages: {result.stderr[-500:]}")
            return dict(pages=pages, status="PAGE-MAX-PAGES", verified=0)
        if result.returncode != 0:
            raise RuntimeError(f"Render failed at {pages} pages: {result.stderr[-500:]}")
        stats = json.loads(result.stdout)
        if stats["pages"] != pages or pdf.stat().st_size != stats["pdfBytes"]:
            raise ValueError("Mismatched page request or PDF size")
        check(pdf, pages)
        return dict(**stats, status="ok", verified=pages)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("assembly", type=Path)
    parser.add_argument("--pages", type=int, nargs="+", default=[5, 30, 300, 1000, 1001, 3000])
    parser.add_argument("--expected-limit", type=int)
    parser.add_argument("--repeat", type=int, default=1)
    args = parser.parse_args()
    if args.repeat < 1 or any(n < 1 for n in args.pages):
        parser.error("Use positive repetitions and positive page counts")
    for trial in range(1, args.repeat + 1):
        for n in args.pages:
            report = measure(args.assembly.resolve(), n, args.expected_limit)
            print(json.dumps(dict(trial=trial, **report)), flush=True)
