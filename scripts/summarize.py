#!/usr/bin/env python3
"""Summarise SyncStat JSONL samples into threshold-tuning numbers.

Usage: summarize.py [samples_dir_or_files...] [--since YYYY-MM-DD] [--json]
Default dir: ~/.xlcore/pluginConfigs/SyncStat/samples

Per player (one value per player key per source: their largest measured value):
  VRAM / effective VRAM / tris distributions (p50 p75 p90 p95 max), and the share of
  players each candidate cap would pause.
Per tick (what was on screen at once): visible and applied synced players, summed VRAM
and tris, and frame time, overall and bucketed by how many players were applied.
"""
import json
import os
import statistics
import sys
from collections import defaultdict
from pathlib import Path

MiB = 1024 * 1024


def pct(vals, p):
    if not vals:
        return None
    s = sorted(vals)
    k = (len(s) - 1) * p / 100
    lo, hi = int(k), min(int(k) + 1, len(s) - 1)
    return s[lo] + (s[hi] - s[lo]) * (k - lo)


def dist(vals, scale=1.0, fmt="{:.0f}"):
    if not vals:
        return "n=0"
    parts = [f"n={len(vals)}"]
    for p in (50, 75, 90, 95):
        parts.append(f"p{p} " + fmt.format(pct(vals, p) / scale))
    parts.append("max " + fmt.format(max(vals) / scale))
    parts.append("mean " + fmt.format(statistics.fmean(vals) / scale))
    return "  ".join(parts)


def load(paths, since):
    files = []
    for p in paths:
        p = Path(p).expanduser()
        files += sorted(p.glob("*.jsonl")) if p.is_dir() else [p]
    for f in files:
        if since and f.stem < since:
            continue
        with open(f, encoding="utf-8") as fh:
            for line in fh:
                line = line.strip()
                if line:
                    try:
                        yield json.loads(line)
                    except json.JSONDecodeError:
                        pass  # partial last line while the game is writing


def main(argv):
    as_json = "--json" in argv
    since = None
    args = [a for a in argv if a != "--json"]
    if "--since" in args:
        i = args.index("--since")
        since = args[i + 1]
        del args[i:i + 2]
    paths = args or [os.path.expanduser("~/.xlcore/pluginConfigs/SyncStat/samples")]

    best = defaultdict(lambda: defaultdict(lambda: {"vram": -1, "vramEff": -1, "tris": -1}))
    ticks = []
    dedupe = defaultdict(int)
    dedupe_people = set()
    selfs = []
    for r in load(paths, since):
        t = r.get("t")
        if t == "pair":
            b = best[r["src"]][r["pk"]]
            for k in ("vram", "vramEff", "tris"):
                v = r.get(k, -1)
                if v is not None and v > b[k]:
                    b[k] = v
        elif t == "tick":
            ticks.append(r)
        elif t == "dedupe":
            dedupe[r.get("act", "?")] += 1
            if r.get("act") == "pause":
                dedupe_people.add(r.get("pk"))
        elif t == "self":
            selfs.append(r)

    out = {"players": {}, "ticks": {}}
    lines = []
    for src, players in sorted(best.items()):
        vram = [b["vram"] for b in players.values() if b["vram"] > 0]
        eff = [b["vramEff"] for b in players.values() if b["vramEff"] > 0]
        tris = [b["tris"] for b in players.values() if b["tris"] > 0]
        out["players"][src] = {"vram": vram, "vramEff": eff, "tris": tris}
        lines.append(f"== {src}: {len(players)} distinct players measured")
        lines.append(f"  VRAM MiB      {dist(vram, MiB)}")
        if eff:
            lines.append(f"  eff. VRAM MiB {dist(eff, MiB)}")
        lines.append(f"  tris (k)      {dist(tris, 1000)}")
        if vram:
            caps = [300, 400, 500, 600, 700, 800, 1000]
            lines.append("  paused by VRAM cap: " + "  ".join(
                f"{c}MiB {100 * sum(v > c * MiB for v in vram) / len(vram):.0f}%" for c in caps))
        if tris:
            caps = [250, 300, 400, 500, 600, 700, 800, 1000]
            lines.append("  paused by tris cap: " + "  ".join(
                f"{c}k {100 * sum(v > c * 1000 for v in tris) / len(tris):.0f}%" for c in caps))

    if ticks:
        lines.append(f"== on screen at once ({len(ticks)} ticks)")
        srcs = sorted({s for t in ticks for s in t.get("src", {})})
        for s in srcs:
            st = [t["src"][s] for t in ticks if s in t.get("src", {})]
            lines.append(f"  {s}: visible   {dist([x['vis'] for x in st])}")
            lines.append(f"  {s}: applied   {dist([x['applied'] for x in st])}")
            lines.append(f"  {s}: sum VRAM  {dist([x['vram'] for x in st], MiB)} MiB")
            if any(x.get("vramEff") for x in st):
                lines.append(f"  {s}: sum eff.  {dist([x['vramEff'] for x in st], MiB)} MiB")
            lines.append(f"  {s}: sum tris  {dist([x['tris'] for x in st], 1e6, '{:.1f}')} M")
        combined = [t for t in ticks if "all" in t]
        if combined:
            lines.append(f"  synced characters, counted once  {dist([t['all']['chars'] for t in combined])}")
            lines.append(f"    of which paired in both plugins {dist([t['all']['both'] for t in combined])}")
            lines.append(f"  est. VRAM, counted once  {dist([t['all']['vram'] for t in combined], MiB)} MiB")
            lines.append(f"  tris, counted once       {dist([t['all']['tris'] for t in combined], 1e6, '{:.1f}')} M")
        old = len(ticks) - len(combined)
        if old:
            lines.append(f"  ({old} older ticks have no per-character totals; their cross-plugin sums double-count and are left out)")
        lines.append(f"  other players in object table {dist([t['players'] for t in ticks])}")

        # Real GPU memory (driver/DXVK) against the plugins' estimate.
        gt = [t for t in combined if t.get("gpu")]
        if gt:
            used = [t["gpu"]["used"] for t in gt]
            lines.append(f"== real game VRAM (driver), {len(gt)} ticks")
            lines.append(f"  used    {dist(used, MiB)} MiB   (budget {gt[-1]['gpu']['budget'] / MiB:.0f} MiB)")
            spill = [t["gpu"]["nonLocal"] for t in gt]
            if max(spill) > 0:
                lines.append(f"  spilled to system RAM {dist(spill, MiB)} MiB")
            xs = [t["all"]["chars"] for t in gt]
            if len(set(xs)) > 2:
                # least squares: used = base + per_char * chars
                mx, my = statistics.fmean(xs), statistics.fmean(used)
                sxx = sum((x - mx) ** 2 for x in xs)
                k = sum((x - mx) * (y - my) for x, y in zip(xs, used)) / sxx
                base = my - k * mx
                est = [t["all"]["vram"] / max(1, t["all"]["chars"]) for t in gt if t["all"]["chars"]]
                lines.append(f"  fit: game VRAM ≈ {base / MiB:.0f} MiB + {k / MiB:.0f} MiB per synced character on screen")
                if est:
                    lines.append(f"  plugins' estimate per character (mean) {statistics.fmean(est) / MiB:.0f} MiB"
                                 f"  → real/estimate ≈ {k / statistics.fmean(est):.2f}")
                lines.append("  (rough: zone, vanilla crowd and texture streaming also move VRAM; compare within one zone for a cleaner read)")

        # Frame time against synced characters on screen, focused window only.
        focused = [t for t in combined if t.get("focus", 0) >= 0.9 and t.get("ft", {}).get("n")]
        unfocused = sum(1 for t in combined if t.get("focus", 1) < 0.9)
        buckets = defaultdict(list)
        for t in focused:
            buckets[min(t["all"]["chars"] // 10 * 10, 60)].append(t["ft"])
        if buckets:
            lines.append(f"== frame time by synced characters on screen (focused only; {unfocused} unfocused ticks left out)")
            for b in sorted(buckets):
                fts = buckets[b]
                label = f"{b}-{b + 9}" if b < 60 else "60+"
                a = statistics.fmean(f["avg"] for f in fts)
                lines.append(f"    {label:>6}: n={len(fts):5}  avg {a:6.2f} ms ({1000 / a:4.0f} fps)"
                             f"  p95 {statistics.fmean(f['p95'] for f in fts):6.2f} ms")

        # Per zone.
        zones = defaultdict(list)
        for t in combined:
            zones[(t.get("zone") or "?", t["terr"])].append(t)
        if zones:
            med = lambda a: sorted(a)[len(a) // 2] if a else 0
            lines.append("== by zone (medians; fps from focused ticks)")
            lines.append(f"    {'zone':28} {'ticks':>5} {'players':>7} {'synced':>6} {'estVRAM':>8} {'gpuUsed':>8} {'fps':>5}")
            for (name, terr), zt in sorted(zones.items(), key=lambda kv: -len(kv[1])):
                f = [t["ft"]["avg"] for t in zt if t.get("focus", 0) >= 0.9 and t["ft"].get("n")]
                g = [t["gpu"]["used"] for t in zt if t.get("gpu")]
                lines.append(f"    {(name + f' ({terr})')[:28]:28} {len(zt):5} {med([t['players'] for t in zt]):7}"
                             f" {med([t['all']['chars'] for t in zt]):6} {med([t['all']['vram'] for t in zt]) / MiB:8.0f}"
                             f" {(med(g) / MiB if g else 0):8.0f} {(1000 / med(f) if f else 0):5.0f}")
        out["ticks"]["count"] = len(ticks)

    if dedupe:
        out["dedupe"] = dict(dedupe)
        lines.append("")
        lines.append(f"== duplicate pauses (people synced by both, paused in PlayerSync): {len(dedupe_people)} people")
        lines.append("    " + ", ".join(f"{k} {v}" for k, v in sorted(dedupe.items(), key=lambda kv: -kv[1])))
    if selfs:
        first, last = selfs[0], selfs[-1]
        out["self"] = {"first": first, "last": last}
        lines.append("")
        lines.append("== you (Me tab; modded files only)")
        for label, r in (("first", first), ("latest", last)):
            lines.append(f"    {label:6} {r.get('ts', '')[:16]}  VRAM {r.get('vram', 0) / 1048576:6.0f} MiB"
                         f"  tris all {r.get('trisAll', 0) / 1000:5.0f}k  shown {r.get('trisDrawn', 0) / 1000:5.0f}k"
                         f"  BC7 could save {r.get('bc7Save', 0) / 1048576:4.0f} MiB")

    if as_json:
        json.dump(out, sys.stdout)
    else:
        print("\n".join(lines) if lines else "no samples found")


if __name__ == "__main__":
    main(sys.argv[1:])
