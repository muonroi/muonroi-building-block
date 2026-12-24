"""Run inside Docker on Linux with .NET 8 and Poppler. No network is needed."""
import argparse
import json
import math
import os
import shutil
from pathlib import Path
import re
import statistics
import subprocess
import tempfile
import time


def check_files(folder, count, rows, forms=False):
    files = sorted(folder.glob("JOB*.pdf"))
    if len(files) != count:
        raise ValueError(f"Expected {count} files, found {len(files)}")
    expected = list(range(1, rows + 1))
    pages = 0
    # Merge short documents in bounded chunks for one Poppler invocation.
    # Long reports have variable pagination, so validate each independently.
    chunk = 40 if rows == 8 or forms else 1
    for start in range(0, count, chunk):
        group = files[start:start + chunk]
        src = group[0]
        if len(group) > 1:
            src = folder / "audit.pdf"
            subprocess.run(["pdfunite", *group, src], check=True)
        text = subprocess.check_output(["pdftotext", "-layout", src, "-"]).decode()
        pages += text.count("\f")
        if (rows == 8 or forms) and text.count("\f") != len(group):
            raise ValueError(f"Unexpected page count in group {start}")
        docs = text.rstrip("\f").split("\f") if rows == 8 or forms else [text]
        for idx, doc in enumerate(docs, start + 1):
            token = f"JOB{idx:07}"
            if re.findall(r"JOB\d+", doc) != [token]:
                raise ValueError(f"Missing or duplicate job identifier at {token}")
            if forms:
                continue
            if (doc.count("Hải Phòng") != rows
                    or [int(n) for n in re.findall(r"ITEM(\d{4})", doc)] != expected
                    or [int(n) for n in re.findall(r"LOT-(\d{5})", doc)] != expected):
                raise ValueError(f"Incorrect content at {token}")
    return pages, sum(f.stat().st_size for f in files)


def batch(assembly, rows, count, processes, workers, samples=None):
    if not 1 <= processes <= 32 or not 1 <= workers <= 64 or not processes * workers <= count <= 10000:
        raise ValueError("Invalid pool size or file count")
    with tempfile.TemporaryDirectory() as temp:
        children = []
        try:
            for i in range(processes):
                start = count * i // processes
                size = count * (i + 1) // processes - start
                children.append(subprocess.Popen(
                    ["dotnet", assembly, "--print-batch", str(rows), str(workers), str(size)],
                    cwd=temp, env=dict(os.environ, PDF_OFFSET=str(start)), text=True,
                    stdin=subprocess.PIPE, stdout=subprocess.PIPE))
            for child in children:
                if child.stdout.readline().strip() != "READY":
                    raise RuntimeError("Worker failed during warmup")
            # Linux CLOCK_MONOTONIC is common to Python and .NET Stopwatch.
            begin = time.monotonic()
            for child in children:
                child.stdin.write("GO\n")
                child.stdin.flush()
            results = [json.loads(child.stdout.readline()) for child in children]
            if any(child.wait(timeout=60) != 0 for child in children):
                raise RuntimeError("Worker failed")
        finally:
            for child in children:
                if child.poll() is None:
                    child.kill()
                    child.wait()
        elapsed = max(r["finishedSeconds"] for r in results) - begin
        latencies = sorted(t for r in results for t in r["serviceMs"])
        if len(latencies) != count or any(r["errors"] for r in results) or elapsed <= 0:
            raise ValueError("Incomplete batch or invalid timer")
        forms = bool(os.environ.get("PDF_BATCH_FORMS"))
        pages, size = check_files(Path(temp), count, rows, forms)
        if samples:
            samples.mkdir(parents=True, exist_ok=False)
            for index in range(1, min(3, count) + 1):
                shutil.copyfile(Path(temp) / f"JOB{index:07}.pdf", samples / f"{index}.pdf")
        return dict(rows=None if forms else rows, files=count, processes=processes, workersPerProcess=workers,
                    seconds=round(elapsed, 4), docsPerSec=round(count / elapsed, 2),
                    p50=round(statistics.median(latencies), 3),
                    p95=latencies[math.ceil(.95 * count) - 1], p99=latencies[math.ceil(.99 * count) - 1],
                    sumPeakMiB=round(sum(r["peakWorkingSetBytes"] for r in results) / 2**20, 2),
                    cpuMsPerDoc=round(sum(r["cpuMsPerRequest"] * r["count"] for r in results) / count, 3),
                    pages=pages, bytes=size, verified=count)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("assembly", type=Path)
    parser.add_argument("--rows", type=int, default=8)
    parser.add_argument("--counts", nargs="+", type=int, default=[30, 300, 3000])
    parser.add_argument("--processes", type=int, default=1)
    parser.add_argument("--workers", type=int, default=4)
    parser.add_argument("--repeat", type=int, default=1)
    parser.add_argument("--samples", type=Path, help="Save up to three verified samples per run")
    args = parser.parse_args()
    if args.repeat < 1:
        parser.error("--repeat must be positive")
    for trial in range(1, args.repeat + 1):
        for n in args.counts:
            samples = args.samples / f"{trial}-{n}" if args.samples else None
            result = batch(args.assembly.resolve(), args.rows, n, args.processes, args.workers, samples)
            print(json.dumps(dict(trial=trial, **result)), flush=True)
