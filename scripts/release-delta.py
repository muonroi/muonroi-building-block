#!/usr/bin/env python3
"""Per-package release delta (UNRELEASED batch) for muonroi-building-block.

Scans packable src/ projects, reads per-package versions from
build/PackageVersions.props, checks NuGet.org flat-container for existence,
and emits the batch of packages whose version is not yet on the feed,
topologically sorted by internal ProjectReference dependencies.

Pre-checks (fail loudly):
  - code changed since --baseline-ref but version already on feed (forgot bump)
  - version lower than latest stable on feed, or skipping an unreleased
    intermediate (patch/minor jump >1 over latest stable) UNLESS every
    skipped intermediate has docs/releases/<Pkg>@<version>.md, proving it
    was declared then superseded before publish (e.g. Pdf 1.1.0 notes exist,
    1.2.0 ships both feature sets; 1.1.0 itself never reached the feed)
Use --force PkgA,PkgB to pack specific packages regardless (dry-run/sample),
--no-feed to skip network checks (offline), --json for machine output.
"""
import argparse, concurrent.futures, json, pathlib, re, subprocess, sys, urllib.request

EXCLUDE = {"Muonroi.RuleEngine.NRules"}  # FROZEN
ROOT = pathlib.Path(__file__).resolve().parent.parent

def versions():
    t = (ROOT / "build/PackageVersions.props").read_text()
    return dict(re.findall(r"MSBuildProjectName\)' == '([^']+)'\">([0-9]+\.[0-9]+\.[0-9]+)</VersionPrefix>", t))

def packable():
    out = {}
    for csproj in sorted((ROOT / "src").glob("*/*.csproj")):
        t = csproj.read_text(errors="ignore")
        if re.search(r"<IsPackable>\s*false\s*</IsPackable>", t, re.I):
            continue
        deps = [pathlib.Path(d.replace("\\", "/")).stem
                for d in re.findall(r'<ProjectReference Include="([^"]+)"', t)]
        out[csproj.stem] = {"path": str(csproj.parent.relative_to(ROOT)), "deps": deps,
                            "commercial": "<IsCommercialPackage>true</IsCommercialPackage>" in t}
    return out

_FEED_CACHE = {}
def feed_versions(pkg):
    # Listed versions only, via the search API. The flat-container index also
    # contains UNLISTED versions (e.g. the pre-1.0.0 clean-slate 2.x/3.x line),
    # which would make every 1.x bump look lower than the feed latest.
    if pkg in _FEED_CACHE:
        return _FEED_CACHE[pkg]
    url = ("https://azuresearch-usnc.nuget.org/query"
           f"?q=packageid:{pkg}&prerelease=true&semVerLevel=2.0.0")
    try:
        with urllib.request.urlopen(url, timeout=20) as r:
            data = json.load(r).get("data", [])
        match = [d for d in data if d.get("id", "").lower() == pkg.lower()]
        _FEED_CACHE[pkg] = ([v["version"] for v in match[0].get("versions", [])]
                            if match else [])
    except Exception:
        _FEED_CACHE[pkg] = []
    return _FEED_CACHE[pkg]

def prefetch(pkgs):
    with concurrent.futures.ThreadPoolExecutor(max_workers=16) as ex:
        list(ex.map(feed_versions, pkgs))

def parse(v):
    return tuple(int(x) for x in v.split("-")[0].split("."))

def topo(batch, pkgs):
    order, seen = [], set()
    def visit(n):
        if n in seen or n not in batch:
            return
        seen.add(n)
        for d in pkgs[n]["deps"]:
            visit(d)
        order.append(n)
    for n in sorted(batch):
        visit(n)
    return order

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--baseline-ref", default="")
    ap.add_argument("--force", default="")
    ap.add_argument("--no-feed", action="store_true")
    ap.add_argument("--json", action="store_true")
    a = ap.parse_args()
    vers, pkgs = versions(), packable()
    errors, batch = [], {}
    changed = set()
    if a.baseline_ref:
        diff = subprocess.run(["git", "diff", "--name-only", a.baseline_ref, "HEAD"],
                              cwd=ROOT, capture_output=True, text=True).stdout
        changed = {pathlib.Path(l).parts[1] for l in diff.splitlines()
                   if l.startswith("src/") and len(pathlib.Path(l).parts) > 2}
    if not a.no_feed:
        prefetch(pkgs)
    force = {x.strip() for x in a.force.split(",") if x.strip()}
    for name, info in pkgs.items():
        if name in EXCLUDE and name not in force:
            continue
        if name not in vers:
            errors.append(f"{name}: packable but no entry in build/PackageVersions.props (MUON1001)")
            continue
        v = vers[name]
        feed = [] if a.no_feed else feed_versions(name)
        stable = [x for x in feed if "-" not in x]
        latest = max(stable, key=parse) if stable else None
        baseline = latest if latest and parse(latest) < parse(v) else None
        if name in force:
            batch[name] = {**info, "version": v, "baseline": baseline, "forced": True}
            continue
        if v in feed:
            if name in changed:
                errors.append(f"{name}: code changed since {a.baseline_ref} but {v} already on feed — bump build/PackageVersions.props")
            continue
        if latest and parse(v) < parse(latest):
            errors.append(f"{name}: version {v} is lower than feed latest {latest}")
            continue
        if latest:
            lv, nv = parse(latest), parse(v)
            skipped = []
            if nv[0] == lv[0] and nv[1] == lv[1] and nv[2] > lv[2] + 1:
                skipped = [f"{lv[0]}.{lv[1]}.{p}" for p in range(lv[2] + 1, nv[2])]
            elif nv[0] == lv[0] and nv[1] > lv[1] + 1:
                skipped = [f"{lv[0]}.{m}.0" for m in range(lv[1] + 1, nv[1])]
            if skipped:
                undocumented = [s for s in skipped
                                if not (ROOT / "docs/releases" / f"{name}@{s}.md").exists()]
                if undocumented:
                    errors.append(f"{name}: version {v} skips unreleased {undocumented} after {latest} (no release notes proving superseded)")
                    continue
                print(f"::warning::{name}: {v} supersedes unreleased {skipped} (release notes present, never published)", file=sys.stderr)
        # internal deps outside batch must already be on feed at >= their version
        batch[name] = {**info, "version": v, "baseline": baseline}
    # dependency closure: unreleased internal deps join the batch
    queue = list(batch)
    while queue:
        n = queue.pop()
        for d in pkgs.get(n, {}).get("deps", []):
            if d in pkgs and d not in batch and d not in EXCLUDE:
                dv = vers.get(d)
                if dv and (a.no_feed or dv not in feed_versions(d)):
                    batch[d] = {**pkgs[d], "version": dv, "baseline": None}
                    queue.append(d)
    order = topo(set(batch), pkgs)
    result = [{"name": n, **batch[n]} for n in order]
    if a.json:
        print(json.dumps({"batch": result, "errors": errors}, indent=1))
    else:
        for r in result:
            print(f"{r['name']} {r['version']} baseline={r['baseline'] or '-'} {r['path']}")
        print(f"batch: {len(result)} package(s)")
    for e in errors:
        print(f"::error::{e}", file=sys.stderr)
    return 1 if errors else 0

if __name__ == "__main__":
    sys.exit(main())
