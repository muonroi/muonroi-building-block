"""Small CI gate. Wall-clock performance is measured separately on pinned hosts."""
from pathlib import Path
import json
import os
from unittest.mock import patch
import subprocess
import sys

from batch import batch
from pages import measure


def main(assembly):
    # Both sizes leave a remainder when jobs are divided among four workers.
    for rows, count in [(8, 30), (160, 5)]:
        print(json.dumps(batch(assembly, rows, count, 1, 4)), flush=True)

    for pages in (30, 1000, 1001):
        result = measure(assembly, pages, 1000)
        print(json.dumps(result), flush=True)
        # Total managed allocation, not RSS. The preceding release used 88 MB per 1,000 pages.
        if pages == 1000 and not 0 < result["managedBytes"] <= 72_000_000:
            raise ValueError("1,000-page render exceeded the 72 MB allocation budget")

    with patch.dict(os.environ, {
        "PdfConfigs__Limits__MaxPages": "3000",
        "PdfConfigs__Limits__MaxElementCount": "200000",
        "PdfConfigs__Policy__UseConfiguredDocumentLimits": "true",
        "PdfConfigs__Limits__MaxRenderDurationMs": "120000",
    }):
        for pages in (3000, 3001):
            print(json.dumps(measure(assembly, pages, 3000)), flush=True)

    # Managed allocations per report, including automatic table pagination.
    for rows, count, budget in [(160, 128, 5_500_000), (1000, 30, 12_000_000)]:
        output = subprocess.check_output(
            ["dotnet", assembly, "--print-load", str(rows), "1", str(count)], text=True, timeout=180)
        report = json.loads(output)
        print(output, flush=True)
        if report["count"] != count or report["errors"] or report["rows"] != rows:
            raise ValueError(f"Incomplete {rows}-row allocation probe")
        if not 0 < report["managedBytesPerRequest"] <= budget:
            raise ValueError(f"{rows}-row render exceeded the {budget:,} byte managed allocation budget")
        if not 0 < report["medianMs"] <= report["p95Ms"] <= report["p99Ms"]:
            raise ValueError("Invalid response time distribution")


if __name__ == "__main__":
    main(Path(sys.argv[1]).resolve())
