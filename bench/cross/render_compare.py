#!/usr/bin/env python3
"""Render a Jaunt-vs-MoeJS comparison dashboard from a cross-engine summary.json.

Usage:
    python bench/cross/render_compare.py artifacts/cross/summary-moejs.json \
        --out artifacts/cross-charts/compare.html \
        --moejs "v0.1.1 (b7f49c1, 2026-11-15)"

The script is dependency-free. It reads the object written by report.py
({workloads: [...], summary: {...}}) and emits a self-contained HTML dashboard with
inline SVG, light/dark themes, hover/focus tooltips and a table view per chart.
"""
from __future__ import annotations

import argparse
import html
import json
import math
import statistics
from datetime import datetime
from pathlib import Path


def esc(v) -> str:
    return html.escape(str(v), quote=True)


def fmt_us(us: float) -> str:
    if us >= 1_000_000:
        return f"{us / 1_000_000:.2f} s"
    if us >= 1_000:
        return f"{us / 1_000:.2f} ms"
    if us >= 1:
        return f"{us:.1f} µs"
    return f"{us * 1000:.0f} ns"


def fmt_bytes(b: float | None) -> str:
    if b is None:
        return "-"
    v = float(b)
    for unit in ("B", "KB", "MB", "GB"):
        if abs(v) < 1024 or unit == "GB":
            return (f"{v:.0f} {unit}" if unit in ("B", "KB") else f"{v:.1f} {unit}")
        v /= 1024
    return f"{v:.1f} GB"


def gm(values: list[float]) -> float | None:
    values = [v for v in values if v and v > 0]
    if not values:
        return None
    return math.exp(sum(math.log(v) for v in values) / len(values))


def valid_rc(row: dict) -> bool:
    return (row.get("jaunt", {}).get("status") == "ok"
            and row.get("moejs", {}).get("status") == "ok"
            and row.get("jaunt", {}).get("medianUs")
            and row.get("moejs", {}).get("medianUs"))


def build_data(summary: dict, args: argparse.Namespace) -> dict:
    rows = list(summary.get("workloads", []))
    shared = [r for r in rows if valid_rc(r)]
    points = []
    for r in shared:
        j = r["jaunt"]
        m = r["moejs"]
        ratio = m["medianUs"] / j["medianUs"]
        cold_ratio = None
        if j.get("coldUs") and m.get("coldUs"):
            cold_ratio = m["coldUs"] / j["coldUs"]
        alloc_ratio = None
        if j.get("allocB") and m.get("allocB"):
            alloc_ratio = m["allocB"] / j["allocB"]
        points.append({
            "name": r["name"],
            "category": r.get("category") or r["name"].split("/")[0],
            "jauntUs": j["medianUs"],
            "moejsUs": m["medianUs"],
            "ratio": ratio,
            "jauntCold": j.get("coldUs"),
            "moejsCold": m.get("coldUs"),
            "coldRatio": cold_ratio,
            "jauntAlloc": j.get("allocB"),
            "moejsAlloc": m.get("allocB"),
            "allocRatio": alloc_ratio,
            "jauntStatus": j.get("status"),
            "moejsStatus": m.get("status"),
        })
    points.sort(key=lambda p: p["ratio"], reverse=True)

    categories: dict[str, list[dict]] = {}
    for p in points:
        categories.setdefault(p["category"], []).append(p)
    cat_rows = []
    for name, items in categories.items():
        warm = gm([p["ratio"] for p in items])
        cold = gm([p["coldRatio"] for p in items if p["coldRatio"]])
        cat_rows.append({"category": name, "n": len(items), "warm": warm, "cold": cold})
    cat_rows.sort(key=lambda r: r["warm"], reverse=True)

    ratios = [p["ratio"] for p in points]
    cold_ratios = [p["coldRatio"] for p in points if p["coldRatio"]]
    jaunt_wins = sum(1 for r in ratios if r > 1)
    moejs_wins = sum(1 for r in ratios if r < 1)
    overall = gm(ratios)
    median_ratio = statistics.median(ratios) if ratios else None
    cold_overall = gm(cold_ratios)
    cold_jaunt_wins = sum(1 for r in cold_ratios if r > 1)
    cold_moejs_wins = sum(1 for r in cold_ratios if r < 1)

    kpis = [
        {"label": "Warm time ratio", "value": f"{overall:.2f}×" if overall else "-",
         "sub": "MoeJS ÷ Jaunt · >1 means Jaunt faster"},
        {"label": "Jaunt faster", "value": f"{jaunt_wins}", "sub": f"of {len(points)} shared workloads"},
        {"label": "MoeJS faster", "value": f"{moejs_wins}", "sub": f"of {len(points)} shared workloads"},
        {"label": "Cold-start ratio", "value": f"{cold_overall:.2f}×" if cold_overall else "-",
         "sub": "MoeJS ÷ Jaunt · <1 means MoeJS faster"},
        {"label": "Shared workloads", "value": f"{len(points)} / {len(rows)}",
         "sub": "others unsupported or errored"},
        {"label": "MoeJS", "value": args.moejs_short, "sub": args.moejs},
    ]

    def top(items, n=5):
        return items[:n]

    fastest = top(points, 5)
    slowest = sorted(points, key=lambda p: p["ratio"])[:5]
    findings = []
    findings.append(
        f"<strong>Jaunt is faster on warm calls overall.</strong> MoeJS/Jaunt warm geomean is "
        f"<strong>{overall:.2f}×</strong> (median {median_ratio:.2f}×); Jaunt wins "
        f"{jaunt_wins} of {len(points)} shared workloads, MoeJS {moejs_wins}. Warm time is per "
        f"<code>main()</code> invocation with the same protocol on both engines."
    )
    findings.append(
        f"<strong>MoeJS wins cold start.</strong> Its cold geomean is "
        f"<strong>{cold_overall:.2f}×</strong> Jaunt's (MoeJS faster on {cold_moejs_wins} of "
        f"{len(cold_ratios)}). MoeJS builds intrinsics once per process and shares them; Jaunt "
        f"creates mutable intrinsics per engine unless `JsProfile.Hardened` is used."
    )
    if cat_rows:
        best = cat_rows[0]
        closest = min(cat_rows, key=lambda r: abs((r["warm"] or 1) - 1))
        findings.append(
            f"<strong>Category shape.</strong> Jaunt's largest warm advantage is "
            f"<code>{esc(best['category'])}</code> at {best['warm']:.2f}×; the closest category is "
            f"<code>{esc(closest['category'])}</code> at {closest['warm']:.2f}×."
        )
    if fastest and slowest:
        fnames = ", ".join(f"<code>{esc(p['name'])}</code> {p['ratio']:.2f}×" for p in fastest)
        snames = ", ".join(f"<code>{esc(p['name'])}</code> {p['ratio']:.2f}×" for p in slowest)
        findings.append(f"<strong>Largest Jaunt wins:</strong> {fnames}.")
        findings.append(f"<strong>MoeJS wins:</strong> {snames}.")
    all_rows = []
    for r in rows:
        j = r.get("jaunt", {})
        m = r.get("moejs", {})
        jm = j.get("medianUs")
        mm = m.get("medianUs")
        ratio = mm / jm if jm and mm else None
        jc, mc = j.get("coldUs"), m.get("coldUs")
        cold_ratio = mc / jc if jc and mc else None
        all_rows.append({
            "name": r["name"],
            "category": r.get("category") or r["name"].split("/")[0],
            "jauntUs": jm, "moejsUs": mm, "ratio": ratio,
            "jauntCold": jc, "moejsCold": mc, "coldRatio": cold_ratio,
            "jauntAlloc": j.get("allocB"), "moejsAlloc": m.get("allocB"),
            "jauntStatus": j.get("status"), "moejsStatus": m.get("status"),
        })
    all_rows.sort(key=lambda r: r["name"])
    shared_names = {p["name"] for p in points}
    errors = [r for r in rows if r["name"] not in shared_names]
    if errors:
        names = ", ".join(
            f"<code>{esc(r['name'])}</code> (Jaunt {esc(r.get('jaunt', {}).get('status'))}, MoeJS {esc(r.get('moejs', {}).get('status'))})"
            for r in errors
        )
        findings.append(f"<strong>Not shared:</strong> {names}.")

    return {
        "meta": {
            "title": args.title,
            "jaunt": args.jaunt,
            "moejs": args.moejs,
            "moejsShort": args.moejs_short,
            "machine": args.machine,
            "settings": args.settings,
            "source": str(args.summary).replace("\\", "/"),
            "date": datetime.now().strftime("%Y-%m-%d %H:%M"),
            "rows": len(rows),
        },
        "kpis": kpis,
        "findings": findings,
        "points": points,
        "categories": cat_rows,
        "all": all_rows,
        "errors": errors,
        "overall": overall,
        "median": median_ratio,
        "coldOverall": cold_overall,
        "jauntWins": jaunt_wins,
        "moejsWins": moejs_wins,
        "coldJauntWins": cold_jaunt_wins,
        "coldMoejsWins": cold_moejs_wins,
    }


TEMPLATE = r"""<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>__TITLE__</title>
<style>
  :root {
    color-scheme: light;
    --surface-1: #ffffff; --page: #f9f9f9;
    --text-primary: #191919; --text-secondary: #666666;
    --grid: #e7e7e7; --baseline: #c2c2c2; --range: #c2c2c2;
    --series-1: #257de0; --series-2: #f47230; --critical: #ec4647;
    --series-1-wash: rgba(37,125,224,.10);
    --focus-wash: rgba(37,125,224,.10);
    --border: rgba(11,11,11,.10);
    --tooltip-bg: #ffffff; --tooltip-shadow: 0 8px 24px rgba(0,0,0,.18);
  }
  @media (prefers-color-scheme: dark) {
    :root:where(:not([data-theme="light"])) {
      color-scheme: dark;
      --surface-1: #191919; --page: #0b0b0b;
      --text-primary: #efefef; --text-secondary: #9c9c9c;
      --grid: #303030; --baseline: #474747; --range: #474747;
      --series-1: #338ced; --series-2: #e76624; --critical: #eb6263;
      --series-1-wash: rgba(51,140,237,.16);
      --focus-wash: rgba(51,140,237,.18);
      --border: rgba(255,255,255,.10);
      --tooltip-bg: #242424; --tooltip-shadow: 0 8px 24px rgba(0,0,0,.45);
    }
  }
  :root[data-theme="dark"] {
    color-scheme: dark;
    --surface-1: #191919; --page: #0b0b0b;
    --text-primary: #efefef; --text-secondary: #9c9c9c;
    --grid: #303030; --baseline: #474747; --range: #474747;
    --series-1: #338ced; --series-2: #e76624; --critical: #eb6263;
    --series-1-wash: rgba(51,140,237,.16);
    --focus-wash: rgba(51,140,237,.18);
    --border: rgba(255,255,255,.10);
    --tooltip-bg: #242424; --tooltip-shadow: 0 8px 24px rgba(0,0,0,.45);
  }
  * { box-sizing: border-box; }
  html, body { margin: 0; padding: 0; }
  body { background: var(--page); color: var(--text-primary);
    font-family: system-ui, -apple-system, "Segoe UI", sans-serif; font-size: 14px; line-height: 1.5; }
  .page { max-width: 1240px; margin: 0 auto; padding: 36px 28px 64px; }
  .hero { padding: 8px 0 22px; border-bottom: 1px solid var(--border); }
  .eyebrow { color: var(--text-secondary); font-size: 12px; font-weight: 600; letter-spacing: .08em; text-transform: uppercase; }
  h1 { font-size: clamp(28px, 4vw, 44px); line-height: 1.08; margin: 8px 0 10px; letter-spacing: -.02em; font-weight: 650; }
  .lede { max-width: 880px; color: var(--text-secondary); font-size: 16px; margin: 0 0 18px; }
  .meta { display: flex; flex-wrap: wrap; align-items: center; gap: 8px 14px; color: var(--text-secondary); font-size: 12.5px; }
  .chip { border: 1px solid var(--border); border-radius: 999px; padding: 3px 10px; }
  .theme-btn { margin-left: auto; border: 1px solid var(--border); background: var(--surface-1);
    color: var(--text-primary); border-radius: 8px; padding: 6px 10px; font: inherit; font-size: 12px; cursor: pointer; }
  .kpis { display: grid; grid-template-columns: repeat(auto-fit, minmax(180px, 1fr)); gap: 14px; margin: 22px 0 18px; }
  .kpi { background: var(--surface-1); border: 1px solid var(--border); border-radius: 12px; padding: 16px 18px; }
  .kpi-label { color: var(--text-secondary); font-size: 12px; font-weight: 600; }
  .kpi-value { font-size: 30px; font-weight: 650; line-height: 1.2; margin: 6px 0 2px; letter-spacing: -.02em; }
  .kpi-sub { color: var(--text-secondary); font-size: 11.5px; }
  .card { background: var(--surface-1); border: 1px solid var(--border); border-radius: 14px; padding: 20px 22px 16px; margin: 16px 0; }
  .card-head { display: flex; align-items: flex-start; justify-content: space-between; gap: 18px; }
  .card h2 { font-size: 18px; margin: 0; letter-spacing: -.01em; }
  .card p.sub { color: var(--text-secondary); font-size: 12.5px; margin: 4px 0 0; max-width: 860px; }
  .findings ul { margin: 10px 0 2px; padding-left: 20px; }
  .findings li { margin: 7px 0; }
  .chart { margin-top: 14px; overflow: hidden; }
  .chart svg { display: block; width: 100%; height: auto; overflow: visible; }
  .legend { display: flex; flex-wrap: wrap; gap: 12px; align-items: center; color: var(--text-secondary); font-size: 12px; }
  .key { display: inline-flex; align-items: center; gap: 6px; }
  .swatch { width: 10px; height: 10px; border-radius: 50%; display: inline-block; }
  .line-key { width: 16px; height: 2px; border-radius: 2px; display: inline-block; }
  .table-view { margin-top: 10px; border-top: 1px solid var(--grid); padding-top: 8px; }
  .table-view summary { cursor: pointer; color: var(--text-secondary); font-size: 12px; font-weight: 600; }
  .table-wrap { overflow: auto; max-height: 420px; margin-top: 8px; }
  table { border-collapse: collapse; width: 100%; font-size: 12px; font-variant-numeric: tabular-nums; }
  th, td { padding: 5px 8px; border-bottom: 1px solid var(--grid); text-align: right; white-space: nowrap; }
  th:first-child, td:first-child { text-align: left; }
  th { position: sticky; top: 0; background: var(--surface-1); color: var(--text-secondary); font-weight: 600; }
  .note { color: var(--text-secondary); font-size: 12px; margin: 8px 0 0; }
  footer { color: var(--text-secondary); font-size: 12px; margin-top: 26px; padding-top: 16px; border-top: 1px solid var(--border); }
  footer code { color: var(--text-primary); }
  #tooltip { position: fixed; z-index: 50; pointer-events: none; background: var(--tooltip-bg);
    color: var(--text-primary); border: 1px solid var(--border); border-radius: 9px;
    padding: 8px 10px; font-size: 12px; line-height: 1.45; box-shadow: var(--tooltip-shadow);
    opacity: 0; transition: opacity .1s ease; max-width: 340px; }
  #tooltip .t { font-weight: 650; margin-bottom: 3px; }
  #tooltip .r { display: flex; justify-content: space-between; gap: 18px; color: var(--text-secondary); }
  #tooltip .r b { color: var(--text-primary); font-weight: 600; }
  .axis-text { fill: var(--text-secondary); font-size: 11px; font-variant-numeric: tabular-nums; }
  .axis-title { fill: var(--text-secondary); font-size: 11px; }
  .label-text { fill: var(--text-primary); font-size: 11.5px; }
  .value-text { fill: var(--text-primary); font-size: 11px; font-variant-numeric: tabular-nums; }
  .sub-text { fill: var(--text-secondary); font-size: 10.5px; }
  .gridline { stroke: var(--grid); stroke-width: 1; }
  .baseline-line { stroke: var(--baseline); stroke-width: 1; }
  .dot-ring { stroke: var(--surface-1); stroke-width: 2; }
  .hit { fill: transparent; cursor: default; outline: none; }
  .hit:focus-visible { fill: var(--focus-wash); }
  @media (max-width: 900px) {
    .page { padding: 22px 14px 40px; }
    .card-head { flex-direction: column; gap: 6px; }
    .theme-btn { margin-left: 0; }
  }
</style>
</head>
<body>
<div class="page">
  <header class="hero">
    <div class="eyebrow">Cross-engine performance</div>
    <h1>Jaunt vs MoeJS</h1>
    <p class="lede">Warm per-call time and cold start on the shared <code>bench/cross/workloads</code> corpus. Ratios are MoeJS time ÷ Jaunt time, so values above 1 favor Jaunt. Cold start is a new runtime plus load plus first call; warm is the median of <code>main()</code> invocations after tier warm-up.</p>
    <div class="meta">
      <span class="chip" id="meta-jaunt"></span>
      <span class="chip" id="meta-moejs"></span>
      <span class="chip" id="meta-machine"></span>
      <span class="chip" id="meta-settings"></span>
      <span class="chip" id="meta-date"></span>
      <button class="theme-btn" id="theme-btn" type="button">Theme: Auto</button>
    </div>
  </header>

  <section class="kpis" id="kpis"></section>

  <section class="card findings">
    <h2>What stands out</h2>
    <ul id="findings"></ul>
  </section>

  <main>
    <section class="card">
      <div class="card-head">
        <div>
          <h2>Warm per-call ratio by workload</h2>
          <p class="sub">All shared workloads, sorted by MoeJS/Jaunt. Bars to the right mean Jaunt is faster; bars to the left mean MoeJS is faster. The axis is logarithmic so equal speedups and slowdowns are symmetric.</p>
        </div>
        <div class="legend">
          <span class="key"><span class="swatch" style="background:var(--series-1)"></span>Jaunt faster</span>
          <span class="key"><span class="swatch" style="background:var(--critical)"></span>MoeJS faster</span>
        </div>
      </div>
      <div id="chart-ratio" class="chart"></div>
      <details class="table-view"><summary>Data table</summary><div id="table-ratio" class="table-wrap"></div></details>
    </section>

    <section class="card">
      <div class="card-head">
        <div>
          <h2>Category geomean</h2>
          <p class="sub">Geometric mean of the per-workload MoeJS/Jaunt ratio within each category. Fewer workloads per category means a single outlier moves the bar more.</p>
        </div>
      </div>
      <div id="chart-category" class="chart"></div>
      <details class="table-view"><summary>Data table</summary><div id="table-category" class="table-wrap"></div></details>
    </section>

    <section class="card">
      <div class="card-head">
        <div>
          <h2>Absolute time parity</h2>
          <p class="sub">Each dot is one workload: Jaunt median time on the x-axis, MoeJS on the y-axis, both logarithmic. Points below the diagonal are faster on MoeJS; points above are faster on Jaunt. Labels mark the largest ratios in both directions.</p>
        </div>
        <div class="legend">
          <span class="key"><span class="swatch" style="background:var(--series-1)"></span>Jaunt faster</span>
          <span class="key"><span class="swatch" style="background:var(--critical)"></span>MoeJS faster</span>
        </div>
      </div>
      <div id="chart-parity" class="chart"></div>
      <details class="table-view"><summary>Data table</summary><div id="table-parity" class="table-wrap"></div></details>
    </section>

    <section class="card">
      <div class="card-head">
        <div>
          <h2>Cold start vs warm call</h2>
          <p class="sub">Category geomeans for the cold (new runtime + load + first call) and warm per-call ratios. Both use the same MoeJS ÷ Jaunt direction; below 1 means MoeJS is faster.</p>
        </div>
        <div class="legend">
          <span class="key"><span class="line-key" style="background:var(--series-1)"></span>warm call</span>
          <span class="key"><span class="line-key" style="background:var(--series-2)"></span>cold start</span>
        </div>
      </div>
      <div id="chart-cold" class="chart"></div>
      <details class="table-view"><summary>Data table</summary><div id="table-cold" class="table-wrap"></div></details>
    </section>

    <section class="card">
      <div class="card-head">
        <div>
          <h2>All results</h2>
          <p class="sub">Every workload, including those not shared because one engine reported an error. Allocation is bytes per call from the harness; cold is new runtime + load + first call.</p>
        </div>
      </div>
      <div id="table-all" class="table-wrap"></div>
    </section>
  </main>

  <footer>
    Data: <code id="source-path"></code>. Generated by <code>bench/cross/render_compare.py</code>.
    MoeJS is built from the version shown above with the same cross-protocol runner. These are local measurements, not
    performance commitments. The two Intl workloads fail on Jaunt when the host has no <code>Intl</code> global; MoeJS does
    not support <code>iterator-helpers</code> or <code>temporal-basic</code> in this build.
  </footer>
</div>
<div id="tooltip" role="status" aria-live="polite"></div>

<script>
const DATA = __DATA_JSON__;
const SVGNS = "http://www.w3.org/2000/svg";
const $ = (id) => document.getElementById(id);
const esc = (s) => String(s).replace(/[&<>"']/g, c => ({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&#39;"}[c]));

function fmtUs(us) {
  if (us == null) return "-";
  if (us >= 1e6) return (us / 1e6).toFixed(2) + " s";
  if (us >= 1e3) return (us / 1e3).toFixed(2) + " ms";
  if (us >= 1) return us.toFixed(1) + " µs";
  return (us * 1000).toFixed(0) + " ns";
}
function fmtBytes(b) {
  if (b == null) return "-";
  let v = Number(b) || 0; const units = ["B", "KB", "MB", "GB"]; let i = 0;
  while (Math.abs(v) >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return (i <= 1 ? v.toFixed(0) : v.toFixed(1)) + " " + units[i];
}
function fmtInt(n) { return Math.round(Number(n || 0)).toLocaleString("en-US"); }
function fmtRatio(r) { return r == null ? "-" : r.toFixed(2) + "×"; }
function niceMax(v) { if (!(v > 0)) return 1; const p = Math.pow(10, Math.floor(Math.log10(v))); const n = v / p; const m = n <= 1 ? 1 : n <= 2 ? 2 : n <= 2.5 ? 2.5 : n <= 5 ? 5 : 10; return m * p; }
function logScale(d0, d1, r0, r1) { const a = Math.log10(d0), b = Math.log10(d1); return v => r0 + (Math.log10(v) - a) / (b - a) * (r1 - r0); }
function log2Scale(d0, d1, r0, r1) { const a = Math.log2(d0), b = Math.log2(d1); return v => r0 + (Math.log2(v) - a) / (b - a) * (r1 - r0); }
function localLog2Scale(d0, d1, r0, r1) { return log2Scale(d0, d1, r0, r1); }
function svgEl(tag, attrs = {}, parent = null) { const el = document.createElementNS(SVGNS, tag); for (const [k, v] of Object.entries(attrs)) if (v != null) el.setAttribute(k, v); if (parent) parent.appendChild(el); return el; }
function textEl(parent, x, y, content, attrs = {}) { const t = svgEl("text", { x, y, ...attrs }, parent); t.textContent = content; return t; }
function clear(node) { while (node.firstChild) node.removeChild(node.firstChild); }
function makeSvg(id, w, h, label) { const c = $(id); clear(c); const s = svgEl("svg", { viewBox: `0 0 ${w} ${h}`, role: "img", "aria-label": label }); c.appendChild(s); return s; }

const tip = $("tooltip"); let tipVisible = false;
function showTip(html, x, y) { tip.innerHTML = html; tip.style.opacity = "1"; tipVisible = true; moveTip(x, y); }
function moveTip(x, y) {
  if (!tipVisible) return;
  const pad = 14, w = tip.offsetWidth, h = tip.offsetHeight;
  let left = x + pad, top = y + pad;
  if (left + w > window.innerWidth - 8) left = x - w - pad;
  if (top + h > window.innerHeight - 8) top = y - h - pad;
  tip.style.left = Math.max(8, left) + "px"; tip.style.top = Math.max(8, top) + "px";
}
function hideTip() { tip.style.opacity = "0"; tipVisible = false; }
function bindTip(node, htmlFn, aria) {
  const show = (e) => showTip(htmlFn(), e.clientX, e.clientY);
  node.addEventListener("mouseenter", show);
  node.addEventListener("mousemove", (e) => moveTip(e.clientX, e.clientY));
  node.addEventListener("mouseleave", hideTip);
  node.addEventListener("focus", () => { const r = node.getBoundingClientRect(); showTip(htmlFn(), r.left + r.width / 2, r.top + r.height / 2); });
  node.addEventListener("blur", hideTip);
  if (aria) node.setAttribute("aria-label", aria);
}
const tipTitle = (s) => `<div class="t">${esc(s)}</div>`;
const tipRow = (k, v) => `<div class="r"><span>${esc(k)}</span><b>${v}</b></div>`;

function makeTable(id, columns, rows) {
  const host = $(id); clear(host);
  const table = document.createElement("table"); const thead = document.createElement("thead"); const trh = document.createElement("tr");
  for (const c of columns) { const th = document.createElement("th"); th.textContent = c.h; trh.appendChild(th); }
  thead.appendChild(trh); table.appendChild(thead);
  const tbody = document.createElement("tbody");
  for (const r of rows) { const tr = document.createElement("tr"); for (const c of columns) { const td = document.createElement("td"); td.textContent = c.f(r); tr.appendChild(td); } tbody.appendChild(tr); }
  table.appendChild(tbody); host.appendChild(table);
}

/* ---------- ratio bars ---------- */
function renderRatioBars() {
  const rows = DATA.points; if (!rows.length) return;
  const W = 1000, rowH = 22, m = { l: 255, r: 80, t: 42, b: 52 };
  const H = rows.length * rowH + m.t + m.b;
  const svg = makeSvg("chart-ratio", W, H, "MoeJS to Jaunt warm per-call ratio for every shared workload");
  const min = Math.min(0.6, Math.min(...rows.map(r => r.ratio)) * 0.95);
  const max = Math.max(1.6, Math.max(...rows.map(r => r.ratio)) * 1.05);
  const xs = log2Scale(min, max, m.l, W - m.r);
  const x1 = xs(1);
  const ticks = [0.5, 0.75, 1, 1.5, 2, 3, 4, 5].filter(v => v >= min && v <= max);
  for (const t of ticks) {
    svgEl("line", { x1: xs(t), x2: xs(t), y1: m.t, y2: H - m.b, class: t === 1 ? "baseline-line" : "gridline" }, svg);
    textEl(svg, xs(t), H - m.b + 18, fmtRatio(t), { class: "axis-text", "text-anchor": "middle" });
  }
  textEl(svg, W - m.r, H - 8, "MoeJS ÷ Jaunt warm time (log scale)", { class: "axis-title", "text-anchor": "end" });
  rows.forEach((d, i) => {
    const cy = m.t + i * rowH + rowH / 2;
    const x = xs(d.ratio);
    const lo = Math.min(x, x1), hi = Math.max(x, x1);
    svgEl("rect", { x: lo, y: cy - 7, width: Math.max(1, hi - lo), height: 14, fill: d.ratio >= 1 ? "var(--series-1)" : "var(--critical)" }, svg);
    textEl(svg, d.ratio >= 1 ? x + 7 : x - 7, cy + 4, fmtRatio(d.ratio), {
      class: "value-text", "text-anchor": d.ratio >= 1 ? "start" : "end",
    });
    textEl(svg, m.l - 10, cy + 4, d.name, { class: "label-text", "text-anchor": "end" });
    const hit = svgEl("rect", { x: 0, y: cy - rowH / 2, width: W, height: rowH, class: "hit", tabindex: "0", role: "img" }, svg);
    bindTip(hit, () => tipTitle(d.name) +
      tipRow("Jaunt warm", fmtUs(d.jauntUs)) +
      tipRow("MoeJS warm", fmtUs(d.moejsUs)) +
      tipRow("ratio", fmtRatio(d.ratio)) +
      (d.coldRatio != null ? tipRow("cold ratio", fmtRatio(d.coldRatio)) : "") +
      tipRow("Jaunt alloc", fmtBytes(d.jauntAlloc)) +
      tipRow("MoeJS alloc", fmtBytes(d.moejsAlloc)),
      `${d.name}, MoeJS ${fmtRatio(d.ratio)} Jaunt warm time`);
  });
  makeTable("table-ratio", [
    { h: "Workload", f: r => r.name }, { h: "Jaunt warm", f: r => fmtUs(r.jauntUs) },
    { h: "MoeJS warm", f: r => fmtUs(r.moejsUs) }, { h: "MoeJS ÷ Jaunt", f: r => fmtRatio(r.ratio) },
  ], rows);
}

/* ---------- category ---------- */
function renderCategory() {
  const rows = DATA.categories; if (!rows.length) return;
  const W = 900, rowH = 34, m = { l: 130, r: 90, t: 36, b: 52 };
  const H = rows.length * rowH + m.t + m.b;
  const svg = makeSvg("chart-category", W, H, "Category geomean of MoeJS to Jaunt warm time");
  const min = Math.min(0.6, Math.min(...rows.map(r => r.warm)) * 0.95);
  const max = Math.max(1.6, Math.max(...rows.map(r => r.warm)) * 1.05);
  const xs = log2Scale(min, max, m.l, W - m.r);
  const x1 = xs(1);
  for (const t of [0.5, 0.75, 1, 1.5, 2, 3].filter(v => v >= min && v <= max)) {
    svgEl("line", { x1: xs(t), x2: xs(t), y1: m.t, y2: H - m.b, class: t === 1 ? "baseline-line" : "gridline" }, svg);
    textEl(svg, xs(t), H - m.b + 18, fmtRatio(t), { class: "axis-text", "text-anchor": "middle" });
  }
  textEl(svg, W - m.r, H - 8, "MoeJS ÷ Jaunt warm time (log scale)", { class: "axis-title", "text-anchor": "end" });
  rows.forEach((d, i) => {
    const cy = m.t + i * rowH + rowH / 2; const x = xs(d.warm);
    const lo = Math.min(x, x1), hi = Math.max(x, x1);
    svgEl("rect", { x: lo, y: cy - 9, width: Math.max(1, hi - lo), height: 18, fill: d.warm >= 1 ? "var(--series-1)" : "var(--critical)" }, svg);
    textEl(svg, x + 8, cy + 4, fmtRatio(d.warm), { class: "value-text" });
    textEl(svg, m.l - 10, cy + 4, d.category, { class: "label-text", "text-anchor": "end" });
    textEl(svg, m.l - 10, cy + 17, `${d.n} workloads`, { class: "sub-text", "text-anchor": "end" });
    const hit = svgEl("rect", { x: 0, y: cy - rowH / 2, width: W, height: rowH, class: "hit", tabindex: "0", role: "img" }, svg);
    bindTip(hit, () => tipTitle(d.category) + tipRow("warm geomean", fmtRatio(d.warm)) + tipRow("cold geomean", fmtRatio(d.cold)) + tipRow("workloads", d.n),
      `${d.category}, warm ${fmtRatio(d.warm)}`);
  });
  makeTable("table-category", [
    { h: "Category", f: r => r.category }, { h: "Workloads", f: r => r.n },
    { h: "Warm geomean", f: r => fmtRatio(r.warm) }, { h: "Cold geomean", f: r => fmtRatio(r.cold) },
  ], rows);
}

/* ---------- parity scatter ---------- */
function renderParity() {
  const rows = DATA.points; if (!rows.length) return;
  const W = 900, H = 560, m = { l: 72, r: 36, t: 30, b: 56 };
  const svg = makeSvg("chart-parity", W, H, "Jaunt and MoeJS absolute per-call times, log-log");
  const all = rows.flatMap(r => [r.jauntUs, r.moejsUs]);
  const min = Math.min(...all) * 0.7, max = Math.max(...all) * 1.4;
  const xs = logScale(min, max, m.l, W - m.r), ys = logScale(min, max, H - m.b, m.t);
  for (const t of [10, 30, 100, 300, 1000, 3000, 10000, 30000, 100000, 300000].filter(v => v >= min && v <= max)) {
    svgEl("line", { x1: xs(t), x2: xs(t), y1: m.t, y2: H - m.b, class: "gridline" }, svg);
    svgEl("line", { x1: m.l, x2: W - m.r, y1: ys(t), y2: ys(t), class: "gridline" }, svg);
    textEl(svg, xs(t), H - m.b + 18, fmtUs(t), { class: "axis-text", "text-anchor": "middle" });
    textEl(svg, m.l - 10, ys(t) + 4, fmtUs(t), { class: "axis-text", "text-anchor": "end" });
  }
  svgEl("line", { x1: xs(min), y1: ys(min), x2: xs(max), y2: ys(max), class: "baseline-line" }, svg);
  textEl(svg, W - m.r, H - 8, "Jaunt median per call (log scale)", { class: "axis-title", "text-anchor": "end" });
  textEl(svg, 12, m.t - 10, "MoeJS median per call (log scale)", { class: "axis-title" });
  const labeled = new Set([...rows.slice(0, 3), ...rows.slice(-3)].map(r => r.name));
  const labelBoxes = [];
  rows.forEach(d => {
    const x = xs(d.jauntUs), y = ys(d.moejsUs);
    svgEl("circle", { cx: x, cy: y, r: 5, fill: d.ratio >= 1 ? "var(--series-1)" : "var(--critical)", class: "dot-ring", opacity: ".92" }, svg);
    if (!labeled.has(d.name)) return;
    const short = d.name.split("/").pop();
    const width = short.length * 5.9 + 4;
    const candidates = [
      { dx: 9, dy: -8, anchor: "start" }, { dx: 9, dy: 12, anchor: "start" },
      { dx: -9, dy: -8, anchor: "end" }, { dx: -9, dy: 12, anchor: "end" },
      { dx: 0, dy: -15, anchor: "middle" }, { dx: 0, dy: 18, anchor: "middle" },
    ];
    for (const c of candidates) {
      const lx = x + c.dx, ly = y + c.dy;
      const bx0 = c.anchor === "end" ? lx - width : c.anchor === "middle" ? lx - width / 2 : lx;
      const box = { x: bx0, y: ly - 11, w: width, h: 14 };
      if (box.x < m.l || box.x + box.w > W - m.r || box.y < m.t || box.y + box.h > H - m.b) continue;
      if (labelBoxes.some(b => !(box.x + box.w < b.x - 2 || box.x > b.x + b.w + 2 || box.y + box.h < b.y - 2 || box.y > b.y + b.h + 2))) continue;
      labelBoxes.push(box);
      if (Math.abs(c.dx) > 6 || Math.abs(c.dy) > 10) {
        svgEl("line", { x1: x, y1: y, x2: lx - (c.anchor === "end" ? -2 : 2), y2: ly - 4, stroke: "var(--grid)", "stroke-width": 1 }, svg);
      }
      textEl(svg, lx, ly, short, { class: "sub-text", "text-anchor": c.anchor });
      break;
    }
  });
  const overlay = svgEl("rect", { x: m.l, y: m.t, width: W - m.l - m.r, height: H - m.t - m.b, fill: "transparent" }, svg);
  const ring = svgEl("circle", { r: 9, fill: "none", stroke: "var(--text-primary)", "stroke-width": 1.5, opacity: "0", "pointer-events": "none" }, svg);
  overlay.addEventListener("mousemove", (e) => {
    const r = svg.getBoundingClientRect();
    const px = (e.clientX - r.left) * W / r.width, py = (e.clientY - r.top) * H / r.height;
    let best = null, bestD = 32;
    for (const d of rows) { const dx = xs(d.jauntUs) - px, dy = ys(d.moejsUs) - py; const dist = Math.sqrt(dx * dx + dy * dy); if (dist < bestD) { bestD = dist; best = d; } }
    if (best) {
      ring.setAttribute("cx", xs(best.jauntUs)); ring.setAttribute("cy", ys(best.moejsUs)); ring.setAttribute("opacity", "1");
      showTip(tipTitle(best.name) + tipRow("Jaunt", fmtUs(best.jauntUs)) + tipRow("MoeJS", fmtUs(best.moejsUs)) + tipRow("ratio", fmtRatio(best.ratio)), e.clientX, e.clientY);
    } else { ring.setAttribute("opacity", "0"); hideTip(); }
  });
  overlay.addEventListener("mouseleave", () => { ring.setAttribute("opacity", "0"); hideTip(); });
  makeTable("table-parity", [
    { h: "Workload", f: r => r.name }, { h: "Jaunt", f: r => fmtUs(r.jauntUs) },
    { h: "MoeJS", f: r => fmtUs(r.moejsUs) }, { h: "ratio", f: r => fmtRatio(r.ratio) },
    { h: "Jaunt cold", f: r => fmtUs(r.jauntCold) }, { h: "MoeJS cold", f: r => fmtUs(r.moejsCold) },
  ], rows);
}

/* ---------- cold vs warm dumbbell ---------- */
function renderCold() {
  const rows = DATA.categories; if (!rows.length) return;
  const W = 900, rowH = 38, m = { l: 130, r: 90, t: 36, b: 54 };
  const H = rows.length * rowH + m.t + m.b;
  const svg = makeSvg("chart-cold", W, H, "Category geomean warm and cold ratios");
  const values = rows.flatMap(r => [r.warm, r.cold]).filter(v => v);
  const min = Math.min(0.5, Math.min(...values) * 0.95);
  const max = Math.max(1.6, Math.max(...values) * 1.05);
  const xs = log2Scale(min, max, m.l, W - m.r);
  const x1 = xs(1);
  for (const t of [0.5, 0.75, 1, 1.5, 2, 3].filter(v => v >= min && v <= max)) {
    svgEl("line", { x1: xs(t), x2: xs(t), y1: m.t, y2: H - m.b, class: t === 1 ? "baseline-line" : "gridline" }, svg);
    textEl(svg, xs(t), H - m.b + 18, fmtRatio(t), { class: "axis-text", "text-anchor": "middle" });
  }
  textEl(svg, W - m.r, H - 8, "MoeJS ÷ Jaunt (log scale)", { class: "axis-title", "text-anchor": "end" });
  rows.forEach((d, i) => {
    const cy = m.t + i * rowH + rowH / 2;
    svgEl("line", { x1: xs(d.warm), x2: xs(d.cold || d.warm), y1: cy, y2: cy, stroke: "var(--range)", "stroke-width": 2 }, svg);
    svgEl("circle", { cx: xs(d.warm), cy, r: 5, fill: "var(--series-1)", class: "dot-ring" }, svg);
    if (d.cold) svgEl("circle", { cx: xs(d.cold), cy, r: 5, fill: "var(--series-2)", class: "dot-ring" }, svg);
    textEl(svg, m.l - 10, cy + 4, d.category, { class: "label-text", "text-anchor": "end" });
    const warmRight = xs(d.warm) < W * 0.72;
    textEl(svg, xs(d.warm) + (warmRight ? 8 : -8), cy - 7, fmtRatio(d.warm), { class: "sub-text", "text-anchor": warmRight ? "start" : "end" });
    if (d.cold) {
      const coldRight = xs(d.cold) < W * 0.72;
      textEl(svg, xs(d.cold) + (coldRight ? 8 : -8), cy + 15, fmtRatio(d.cold), { class: "sub-text", "text-anchor": coldRight ? "start" : "end" });
    }
    const hit = svgEl("rect", { x: 0, y: cy - rowH / 2, width: W, height: rowH, class: "hit", tabindex: "0", role: "img" }, svg);
    bindTip(hit, () => tipTitle(d.category) + tipRow("warm", fmtRatio(d.warm)) + tipRow("cold", fmtRatio(d.cold)) + tipRow("workloads", d.n), `${d.category}, warm ${fmtRatio(d.warm)}, cold ${fmtRatio(d.cold)}`);
  });
  makeTable("table-cold", [
    { h: "Category", f: r => r.category }, { h: "Warm", f: r => fmtRatio(r.warm) },
    { h: "Cold", f: r => fmtRatio(r.cold) }, { h: "Workloads", f: r => r.n },
  ], rows);
}

/* ---------- all table ---------- */
function renderAll() {
  const rows = DATA.all;
  makeTable("table-all", [
    { h: "Workload", f: r => r.name }, { h: "Category", f: r => r.category },
    { h: "Jaunt warm", f: r => fmtUs(r.jauntUs) }, { h: "MoeJS warm", f: r => fmtUs(r.moejsUs) },
    { h: "Warm ratio", f: r => fmtRatio(r.ratio) },
    { h: "Jaunt cold", f: r => fmtUs(r.jauntCold) }, { h: "MoeJS cold", f: r => fmtUs(r.moejsCold) },
    { h: "Cold ratio", f: r => fmtRatio(r.coldRatio) },
    { h: "Jaunt alloc", f: r => fmtBytes(r.jauntAlloc) }, { h: "MoeJS alloc", f: r => fmtBytes(r.moejsAlloc) },
    { h: "Jaunt", f: r => r.jauntStatus ?? "-" }, { h: "MoeJS", f: r => r.moejsStatus ?? "-" },
  ], rows);
}

function renderMeta() {
  $("meta-jaunt").textContent = DATA.meta.jaunt;
  $("meta-moejs").textContent = "MoeJS " + DATA.meta.moejs;
  $("meta-machine").textContent = DATA.meta.machine;
  $("meta-settings").textContent = DATA.meta.settings;
  $("meta-date").textContent = DATA.meta.date;
  $("source-path").textContent = DATA.meta.source;
  const kpis = $("kpis"); clear(kpis);
  for (const k of DATA.kpis) {
    const el = document.createElement("div"); el.className = "kpi";
    el.innerHTML = `<div class="kpi-label">${esc(k.label)}</div><div class="kpi-value">${esc(k.value)}</div><div class="kpi-sub">${esc(k.sub)}</div>`;
    kpis.appendChild(el);
  }
  const findings = $("findings"); clear(findings);
  for (const f of DATA.findings) { const li = document.createElement("li"); li.innerHTML = f; findings.appendChild(li); }
}

function initTheme() {
  const params = new URLSearchParams(location.search);
  let stored = null; try { stored = localStorage.getItem("jaunt-compare-theme"); } catch (e) { }
  applyTheme(params.get("theme") || stored || "auto");
  $("theme-btn").addEventListener("click", () => {
    const current = document.documentElement.dataset.theme || "auto";
    const next = current === "auto" ? "light" : current === "light" ? "dark" : "auto";
    applyTheme(next); try { localStorage.setItem("jaunt-compare-theme", next); } catch (e) { }
  });
}
function applyTheme(theme) {
  if (theme === "light" || theme === "dark") document.documentElement.dataset.theme = theme;
  else delete document.documentElement.dataset.theme;
  const btn = $("theme-btn"); if (btn) btn.textContent = "Theme: " + (theme === "auto" ? "Auto" : theme === "light" ? "Light" : "Dark");
}

document.addEventListener("DOMContentLoaded", () => {
  initTheme(); renderMeta();
  try { renderRatioBars(); } catch (e) { console.error(e); }
  try { renderCategory(); } catch (e) { console.error(e); }
  try { renderParity(); } catch (e) { console.error(e); }
  try { renderCold(); } catch (e) { console.error(e); }
  try { renderAll(); } catch (e) { console.error(e); }
});
</script>
</body>
</html>
"""


def main() -> int:
    parser = argparse.ArgumentParser(description="Render a Jaunt vs MoeJS comparison dashboard.")
    parser.add_argument("summary", type=Path, help="summary.json written by bench/cross/report.py")
    parser.add_argument("--out", type=Path, default=Path("artifacts/cross-charts/compare.html"))
    parser.add_argument("--title", default="Jaunt vs MoeJS — performance comparison")
    parser.add_argument("--jaunt", default="Jaunt main (C# 14 span pass)")
    parser.add_argument("--moejs", default="v0.1.1 (b7f49c1, 2026-11-15)")
    parser.add_argument("--moejs-short", default="v0.1.1")
    parser.add_argument("--machine", default="Windows 11 · .NET 10.0.8 · 16 logical cores")
    parser.add_argument("--settings", default="5 samples · 40 ms target · 500 ms warm-up")
    args = parser.parse_args()

    with args.summary.open("r", encoding="utf-8") as f:
        summary = json.load(f)
    data = build_data(summary, args)
    data_json = json.dumps(data, ensure_ascii=False, separators=(",", ":")).replace("</", "<\\/")
    html_out = (TEMPLATE
                .replace("__TITLE__", html.escape(args.title))
                .replace("__DATA_JSON__", data_json))
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(html_out, encoding="utf-8")
    print(f"wrote {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
