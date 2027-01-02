#!/usr/bin/env python3
"""Extract CSS property evidence for Muonroi.Pdf from engine source + tests.

The owned CSS parser (OwnedCssParser.cs) preserves *all* declarations, so
"parsed" != "supported". Support is determined downstream: a property counts
as consumed only if layout/writer/cascade/policy code reads it by name.
This script inventories those reads so css-support.md can be regenerated /
audited against a new commit instead of hand-maintained.

Usage:
    # from a repo checkout (or a `git archive origin/develop ...` extraction):
    python3 gen-css-matrix.py --root /path/to/repo [--json out.json] [--md out.md]

    # defaults: --root . ; prints a Markdown evidence table to stdout.

What it extracts (string-literal based, deliberately conservative):
  * GetValue("x") / GetValueOrDefault("x") / TryGetValue("x") / HasProperty("x")
  * style["x"] / map["x"] / Properties["x"] indexer reads
  * case "x": in cascade shorthand expansion
  * property-name literals in policy files (forbidden/unsupported sets)
  * property names appearing in test HTML/CSS strings (tests/ only)
Known blind spots (why the hand-written matrix still marks partials):
  * properties built by interpolation, e.g. $"margin-{side}", $"border-{side}-width"
    -> reported separately as dynamic patterns, expanded manually in the matrix.
  * value-level support (which keywords/functions) is NOT inferred here.
"""
from __future__ import annotations

import argparse
import json
import re
import sys
from collections import defaultdict
from pathlib import Path

# A plausible CSS property name: lowercase kebab, optional vendor prefix.
PROP = r"-?[a-z][a-z0-9]*(?:-[a-z0-9]+)*"
# Exclude HTML tag names / generic words that appear as literals but are not
# CSS properties when read via generic accessors. Kept small and explicit.
NOT_CSS = {
    "style", "href", "src", "class", "id", "name", "type", "value", "width-attr",
}

# Receivers that hold a resolved style map. Bare TryGetValue/ContainsKey also
# hit font-table tags ("glyf", "loca", ...) and other dictionaries, and a bare
# `case "x":` mostly switches on values/tags, so both are receiver/path gated.
STYLE_RECEIVER = r"(?:style|map|props|Properties|resolved|parentResolved|computed|bgStyle)"
READ_PATTERNS = [
    ("GetValue", re.compile(rf'\bGetValue\(\s*"({PROP})"')),
    ("GetValueOrDefault", re.compile(rf'\b{STYLE_RECEIVER}\??\.GetValueOrDefault\(\s*"({PROP})"')),
    ("TryGetValue", re.compile(rf'\b{STYLE_RECEIVER}\.TryGetValue\(\s*"({PROP})"')),
    ("HasProperty", re.compile(rf'\bHasProperty\(\s*"({PROP})"')),
    ("ContainsKey", re.compile(rf'\b{STYLE_RECEIVER}\.ContainsKey\(\s*"({PROP})"')),
    ("indexer", re.compile(rf'\b{STYLE_RECEIVER}\[\s*"({PROP})"\s*\]')),
]
# Shorthand-expansion switch: only meaningful inside the cascade.
CASE_RE = re.compile(rf'\bcase\s+"({PROP})"\s*:')
DYNAMIC_RE = re.compile(r'\$"(?:[a-z][a-z0-9-]*-)?\{[^}]+\}(?:-[a-z][a-z0-9-]*)?"')
# Test CSS:  property: value  inside string literals in test sources.
TEST_DECL_RE = re.compile(rf'(?<![\w-])({PROP})\s*:\s*[^;"\'<>]{{1,60}};')
# Policy string sets: any kebab literal in a Policies/*.cs file.
KEBAB_RE = re.compile(rf'"({PROP})"')

SRC_GLOBS = ["src/Muonroi.Pdf/**/*.cs", "src/Muonroi.Pdf.Governance/**/*.cs",
             "src/Muonroi.Pdf.Abstractions/**/*.cs"]
TEST_GLOBS = ["tests/Muonroi.Pdf.Tests/**/*.cs",
              "tests/Muonroi.Pdf.Governance.Tests/**/*.cs"]


def scan(root: Path, globs: list[str]) -> list[Path]:
    files: list[Path] = []
    for g in globs:
        files.extend(sorted(root.glob(g)))
    return [f for f in files if f.is_file()]


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--root", default=".", help="repo root (default: cwd)")
    ap.add_argument("--json", help="also write JSON evidence to this path")
    ap.add_argument("--md", help="write Markdown evidence table here instead of stdout")
    args = ap.parse_args()
    root = Path(args.root).resolve()
    if not (root / "src").is_dir():
        print(f"error: {root} has no src/ - pass --root <repo checkout>", file=sys.stderr)
        return 2

    consumed: dict[str, dict[str, set[str]]] = defaultdict(lambda: defaultdict(set))
    dynamic: dict[str, set[str]] = defaultdict(set)
    policy_literals: dict[str, set[str]] = defaultdict(set)

    for path in scan(root, SRC_GLOBS):
        rel = str(path.relative_to(root))
        text = path.read_text(encoding="utf-8", errors="replace")
        for kind, rx in READ_PATTERNS:
            for m in rx.finditer(text):
                prop = m.group(1)
                if prop not in NOT_CSS:
                    consumed[prop][kind].add(rel)
        if "/Cascade/" in rel:
            for m in CASE_RE.finditer(text):
                if m.group(1) not in NOT_CSS:
                    consumed[m.group(1)]["case(cascade)"].add(rel)
        for m in DYNAMIC_RE.finditer(text):
            dynamic[m.group(0)].add(rel)
        if "/Policies/" in rel:
            for m in KEBAB_RE.finditer(text):
                if "-" in m.group(1) or m.group(1) in {
                        "display", "float", "position", "transform",
                        "transition", "animation", "filter", "gap"}:
                    policy_literals[m.group(1)].add(rel)

    tested: dict[str, set[str]] = defaultdict(set)
    for path in scan(root, TEST_GLOBS):
        rel = str(path.relative_to(root))
        text = path.read_text(encoding="utf-8", errors="replace")
        for m in TEST_DECL_RE.finditer(text):
            if m.group(1) not in NOT_CSS:
                tested[m.group(1)].add(rel)

    evidence = {
        "root": str(root),
        "consumed": {p: {k: sorted(v) for k, v in sorted(kinds.items())}
                     for p, kinds in sorted(consumed.items())},
        "dynamic_patterns": {p: sorted(v) for p, v in sorted(dynamic.items())},
        "policy_literals": {p: sorted(v) for p, v in sorted(policy_literals.items())},
        "tested": {p: sorted(v) for p, v in sorted(tested.items())},
    }
    if args.json:
        Path(args.json).write_text(json.dumps(evidence, indent=1), encoding="utf-8")

    lines = [
        "# CSS property evidence (generated by gen-css-matrix.py)",
        "",
        f"Source root: `{root}`  ·  consumed properties: **{len(consumed)}**  ·  "
        f"properties in tests: **{len(tested)}**",
        "",
        "| property | read via | evidence files (first 3) | in tests |",
        "|---|---|---|---|",
    ]
    for prop in sorted(consumed):
        kinds = ", ".join(sorted(consumed[prop]))
        files = sorted({f for v in consumed[prop].values() for f in v})
        shown = "<br>".join(f"`{f}`" for f in files[:3])
        if len(files) > 3:
            shown += f"<br>… +{len(files) - 3} more"
        lines.append(f"| `{prop}` | {kinds} | {shown} | {'yes' if prop in tested else '—'} |")
    lines += ["", "## Dynamic property-name patterns (expand manually)", ""]
    for pat in sorted(dynamic):
        lines.append(f"- `{pat}` — {', '.join(sorted(dynamic[pat])[:3])}")
    lines += ["", "## Policy-file property literals", ""]
    for prop in sorted(policy_literals):
        lines.append(f"- `{prop}` — {', '.join(sorted(policy_literals[prop]))}")
    lines += ["", "## In tests but never read by name in engine source", "",
              "Candidates for silently-ignored properties (verify before claiming support):", ""]
    for prop in sorted(set(tested) - set(consumed)):
        lines.append(f"- `{prop}` — e.g. `{sorted(tested[prop])[0]}`")
    out = "\n".join(lines) + "\n"
    if args.md:
        Path(args.md).write_text(out, encoding="utf-8")
    else:
        sys.stdout.write(out)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
