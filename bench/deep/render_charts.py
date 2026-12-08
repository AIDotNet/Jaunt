#!/usr/bin/env python3
"""Render a self-contained HTML dashboard from a Jaunt deep-suite results.json.

Usage:
    python bench/deep/render_charts.py artifacts/deep-default/results.json \
        --out artifacts/deep-charts/dashboard.html

No third-party dependencies. The dashboard embeds its data, renders inline SVG,
supports light/dark mode, hover/focus tooltips and a table view per chart.
"""
from __future__ import annotations

import argparse
import html
import json
import math
import statistics
from datetime import datetime
from pathlib import Path


def fmt_us(us: float) -> str:
    if us >= 1_000_000:
        return f"{us / 1_000_000:.2f} s"
    if us >= 1_000:
        return f"{us / 1_000:.1f} ms"
    if us >= 1:
        return f"{us:.1f} µs"
    return f"{us * 1000:.0f} ns"


def fmt_bytes(b: float) -> str:
    value = float(b)
    for unit in ("B", "KB", "MB", "GB"):
        if abs(value) < 1024 or unit == "GB":
            return f"{value:.0f} {unit}" if unit in ("B", "KB") else f"{value:.1f} {unit}"
        value /= 1024
    return f"{value:.1f} GB"


def esc(value) -> str:
    return html.escape(str(value), quote=True)


def load(path: Path) -> dict:
    with path.open("r", encoding="utf-8") as f:
        return json.load(f)


def build_data(doc: dict, source_label: str) -> dict:
    env = doc.get("environment", {})
    results = doc.get("results", {})
    latency = list(results.get("latency", []))
    memory = {r["workload"]: r for r in results.get("memory", [])}
    concurrency = list(results.get("concurrency", []))
    compile_rows = list(results.get("compile", {}).get("rows", []))
    host = list(results.get("host", []))
    limits = list(results.get("limits", []))
    checkpoints = list(results.get("checkpoints", []))
    soak = list(results.get("soak", []))
    errors = list(doc.get("errors", []))
    unsupported = [e for e in errors if e.get("severity") == "unsupported"]

    for row in latency:
        row["short"] = row["workload"].split("/")[-1]
        row["category"] = row["workload"].split("/")[0] if "/" in row["workload"] else "other"
        mem = memory.get(row["workload"], {})
        row["gcPausePerK"] = mem.get("pauseMsPerKCalls")
        row["gen2PerK"] = mem.get("gen2PerKCalls")
        row["retainedPerCall"] = mem.get("retainedBytesPerCall")

    top_latency = sorted(latency, key=lambda r: r["p50Us"], reverse=True)[:20]

    host_labels = {
        "host-to-js.arity0": "host→JS · 0 args",
        "host-to-js.arity1": "host→JS · 1 arg",
        "host-to-js.arity2": "host→JS · 2 args",
        "host-to-js.arity3": "host→JS · 3 args",
        "host-to-js.span": "host→JS · span",
        "js-to-host.typed": "JS→host · typed",
        "js-to-host.raw": "JS→host · raw",
        "js-to-host.local-baseline": "JS→JS local baseline",
        "module.cached-export": "Module · cached export",
        "dto.flat.from-object": "DTO · flat → JS",
        "dto.flat.to-object": "DTO · JS → flat",
        "dto.nested.from-object": "DTO · nested → JS",
        "dto.nested.to-object": "DTO · JS → nested",
        "plugin.end-to-end": "Plugin request · FreshRealm",
    }
    host_by_case = {r["case"]: r for r in host}
    host_scalar = []
    for case, label in host_labels.items():
        row = host_by_case.get(case)
        if not row:
            continue
        host_scalar.append({
            "case": case,
            "label": label,
            "ns": row.get("nsPerOp") or 0,
            "us": row.get("usPerOp") or 0,
            "alloc": row.get("allocBPerOp") or 0,
            "method": row.get("method", ""),
            "note": row.get("note", ""),
            "baseline": case == "js-to-host.local-baseline",
        })
    host_scalar.sort(key=lambda r: r["ns"], reverse=True)

    json_groups = [("1kb", "1 KB"), ("100kb", "100 KB"), ("1mb", "1 MB")]
    json_series = [
        ("parse-string", "Parse string"),
        ("parse-utf8", "Parse UTF-8"),
        ("to-string", "Stringify"),
    ]
    json_values = []
    for op, _ in json_series:
        json_values.append([
            (host_by_case.get(f"json.{op}.{group}") or {}).get("mbPerSec")
            for group, _ in json_groups
        ])
    json_all = [r for r in host if r.get("case", "").startswith("json.")]

    gc = sorted(memory.values(), key=lambda r: r.get("pauseMsPerKCalls") or 0, reverse=True)[:12]
    for row in gc:
        row["short"] = row["workload"].split("/")[-1]

    limit_labels = {
        "timeout.2ms": "Timeout 2 ms",
        "timeout.5ms": "Timeout 5 ms",
        "timeout.20ms": "Timeout 20 ms",
        "cancel.token": "Cancel token · signal→exception",
        "cancel.interrupt": "Interrupt · signal→exception",
        "instructions.precision": "Instruction budget",
        "blocked-host": "Blocked host callback · 1 ms deadline",
    }
    limit_rows = []
    for row in limits:
        case = row.get("case", "")
        label = limit_labels.get(case)
        if not label:
            continue
        if case.startswith("cancel."):
            value = row.get("overshootP99Ms")
        else:
            value = row.get("p50Ms")
        if value is None:
            continue
        limit_rows.append({
            "case": case,
            "label": label,
            "valueMs": value,
            "kind": row.get("kind", ""),
            "attempts": row.get("attempts", 0),
            "p50": row.get("p50Ms"),
            "p99": row.get("p99Ms"),
            "max": row.get("maxMs"),
            "overshoot": row.get("overshootP99Ms"),
            "note": row.get("note", ""),
        })
    limit_rows.sort(key=lambda r: r["valueMs"])

    shared = [r for r in concurrency if r["scenario"] == "shared"]
    plugin = [r for r in concurrency if r["scenario"] == "plugin"]
    shared16 = next((r for r in shared if r["threads"] == max(x["threads"] for x in shared)), None)
    plugin1 = next((r for r in plugin if r["threads"] == 1), None)
    plugin16 = next((r for r in plugin if r["threads"] == max(x["threads"] for x in plugin)), None)
    plugin_peak = max(plugin, key=lambda r: r["opsPerSec"]) if plugin else None

    compile_section = results.get("compile", {})
    exponent = compile_section.get("scalingExponent")
    r2 = compile_section.get("r2")
    largest = max(compile_rows, key=lambda r: r["sourceBytes"]) if compile_rows else None

    soak_invoke = next((r for r in soak if r["mode"] == "invoke"), None)
    soak_churn = next((r for r in soak if r["mode"] == "churn"), None)
    blocked = next((r for r in limit_rows if r["case"] == "blocked-host"), None)
    cancel = next((r for r in limit_rows if r["case"] == "cancel.token"), None)

    p50_median = statistics.median([r["p50Us"] for r in latency]) if latency else 0
    alloc_median = statistics.median([r["allocBPerCall"] for r in latency]) if latency else 0
    slowest = max(latency, key=lambda r: r["p50Us"]) if latency else None
    fastest = min(latency, key=lambda r: r["p50Us"]) if latency else None
    alloc_top = sorted(latency, key=lambda r: r["allocBPerCall"], reverse=True)[:3]

    kpis = []
    kpis.append({
        "label": "Workloads measured",
        "value": str(len(latency)),
        "sub": f"{len(unsupported)} unsupported (Intl)",
    })
    if exponent is not None:
        kpis.append({
            "label": "Compile scaling",
            "value": f"{exponent:.2f}×",
            "sub": f"log-log exponent · R² {r2:.3f}" if r2 is not None else "log-log exponent",
        })
    if shared16:
        kpis.append({
            "label": "Shared 16-thread speedup",
            "value": f"{shared16['speedup']:.2f}×",
            "sub": f"scaling efficiency {shared16['scalingEfficiency']:.2f}",
        })
    if plugin1 and plugin16:
        kpis.append({
            "label": "Plugin 1-thread",
            "value": f"{plugin1['opsPerSec'] / 1000:.1f}k",
            "sub": f"req/s · 16T {plugin16['opsPerSec'] / 1000:.1f}k ({plugin16['speedup']:.2f}×)",
        })
    if soak_invoke:
        kpis.append({
            "label": "Soak retained",
            "value": f"{soak_invoke['retainedKbPerMin']:+.2f}",
            "sub": "KB/min · no leak suspected" if not soak_invoke.get("leakSuspected") else "KB/min · leak suspected",
        })

    findings = []
    if slowest and fastest:
        findings.append(
            f"<strong>Tail range is wide.</strong> Median per-call time spans "
            f"{esc(fmt_us(fastest['p50Us']))} (<code>{esc(fastest['workload'])}</code>) to "
            f"{esc(fmt_us(slowest['p50Us']))} (<code>{esc(slowest['workload'])}</code>); "
            f"the median workload is {esc(fmt_us(p50_median))}. Slow algorithmic workloads, not dispatch, dominate the top."
        )
    if alloc_top:
        names = ", ".join(f"<code>{esc(r['workload'])}</code> {esc(fmt_bytes(r['allocBPerCall']))}" for r in alloc_top)
        findings.append(
            f"<strong>Allocation is the second axis.</strong> Median allocation is "
            f"{esc(fmt_bytes(alloc_median))}/call; the three largest are {names}. "
            "Large result arrays and object graphs, not the VM loop, drive GC pressure."
        )
    if shared16 and plugin_peak and plugin16:
        findings.append(
            f"<strong>Sharing beats isolation until GC contends.</strong> One compiled script scales to "
            f"{shared16['speedup']:.2f}× at {shared16['threads']} threads (efficiency {shared16['scalingEfficiency']:.2f}). "
            f"The FreshRealm plugin peaks at {plugin_peak['threads']} threads "
            f"({plugin_peak['opsPerSec'] / 1000:.1f}k req/s) and falls to {plugin16['opsPerSec'] / 1000:.1f}k at "
            f"{plugin16['threads']} threads ({plugin16['speedup']:.2f}× vs one thread), a per-request engine/GC cost."
        )
    if exponent is not None and largest:
        findings.append(
            f"<strong>Compile is linear.</strong> The log-log exponent is {exponent:.2f} "
            f"(R² {r2:.3f}), and a {largest['targetKb']} KB source compiles in {esc(fmt_us(largest['medianUs']))} "
            f"({esc(fmt_bytes(largest['allocBPerCompile']))} allocated)."
        )
    if blocked and cancel:
        findings.append(
            f"<strong>Limits are cooperative.</strong> Token cancellation is observed in "
            f"{cancel['valueMs']:.3f} ms (p99), but a blocking host callback can stretch a 1 ms deadline to "
            f"{esc(fmt_us(blocked['valueMs'] * 1000))}: the VM polls deadlines every 1024 work units, so time spent "
            "inside host code is not preempted."
        )

    date_label = doc.get("startedAtUtc", "")
    try:
        date_label = datetime.fromisoformat(date_label.replace("Z", "+00:00")).strftime("%Y-%m-%d %H:%M UTC")
    except Exception:
        pass

    return {
        "meta": {
            "label": doc.get("label", ""),
            "date": date_label,
            "status": doc.get("status", ""),
            "durationMs": doc.get("durationMs", 0),
            "commandLine": doc.get("commandLine", ""),
            "source": source_label,
            "environment": env,
            "unsupported": unsupported,
        },
        "kpis": kpis,
        "findings": findings,
        "latency": latency,
        "topLatency": top_latency,
        "concurrency": concurrency,
        "compile": {
            "rows": compile_rows,
            "exponent": exponent,
            "r2": r2,
            "fitPoints": compile_section.get("fitPoints"),
        },
        "hostScalar": host_scalar,
        "json": {
            "groups": [g[1] for g in json_groups],
            "series": [s[1] for s in json_series],
            "values": json_values,
            "all": json_all,
        },
        "gc": gc,
        "limits": limit_rows,
        "checkpoints": checkpoints,
        "soak": soak,
        "soakInvoke": soak_invoke,
        "soakChurn": soak_churn,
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
    --surface-1: #ffffff;
    --page: #f9f9f9;
    --text-primary: #191919;
    --text-secondary: #666666;
    --grid: #e7e7e7;
    --baseline: #c2c2c2;
    --range: #c2c2c2;
    --series-1: #257de0;
    --series-2: #f47230;
    --series-3: #00b894;
    --series-4: #f2a600;
    --series-1-wash: rgba(37,125,224,.10);
    --focus-wash: rgba(37,125,224,.10);
    --border: rgba(11,11,11,.10);
    --tooltip-bg: #ffffff;
    --tooltip-shadow: 0 8px 24px rgba(0,0,0,.18);
  }
  @media (prefers-color-scheme: dark) {
    :root:where(:not([data-theme="light"])) {
      color-scheme: dark;
      --surface-1: #191919;
      --page: #0b0b0b;
      --text-primary: #efefef;
      --text-secondary: #9c9c9c;
      --grid: #303030;
      --baseline: #474747;
      --range: #474747;
      --series-1: #338ced;
      --series-2: #e76624;
      --series-3: #00a888;
      --series-4: #d28e05;
      --series-1-wash: rgba(51,140,237,.16);
      --focus-wash: rgba(51,140,237,.18);
      --border: rgba(255,255,255,.10);
      --tooltip-bg: #242424;
      --tooltip-shadow: 0 8px 24px rgba(0,0,0,.45);
    }
  }
  :root[data-theme="dark"] {
    color-scheme: dark;
    --surface-1: #191919;
    --page: #0b0b0b;
    --text-primary: #efefef;
    --text-secondary: #9c9c9c;
    --grid: #303030;
    --baseline: #474747;
    --range: #474747;
    --series-1: #338ced;
    --series-2: #e76624;
    --series-3: #00a888;
    --series-4: #d28e05;
    --series-1-wash: rgba(51,140,237,.16);
    --focus-wash: rgba(51,140,237,.18);
    --border: rgba(255,255,255,.10);
    --tooltip-bg: #242424;
    --tooltip-shadow: 0 8px 24px rgba(0,0,0,.45);
  }

  * { box-sizing: border-box; }
  html, body { margin: 0; padding: 0; }
  body {
    background: var(--page);
    color: var(--text-primary);
    font-family: system-ui, -apple-system, "Segoe UI", sans-serif;
    font-size: 14px;
    line-height: 1.5;
    -webkit-font-smoothing: antialiased;
  }
  .page { max-width: 1240px; margin: 0 auto; padding: 36px 28px 64px; }
  .hero { padding: 8px 0 22px; border-bottom: 1px solid var(--border); }
  .eyebrow { color: var(--text-secondary); font-size: 12px; font-weight: 600; letter-spacing: .08em; text-transform: uppercase; }
  h1 { font-size: clamp(28px, 4vw, 44px); line-height: 1.08; margin: 8px 0 10px; letter-spacing: -.02em; font-weight: 650; }
  .lede { max-width: 860px; color: var(--text-secondary); font-size: 16px; margin: 0 0 18px; }
  .meta { display: flex; flex-wrap: wrap; align-items: center; gap: 8px 14px; color: var(--text-secondary); font-size: 12.5px; }
  .meta code { font-family: ui-monospace, SFMono-Regular, Consolas, monospace; font-size: 12px; }
  .chip { border: 1px solid var(--border); border-radius: 999px; padding: 3px 10px; color: var(--text-secondary); }
  .theme-btn {
    margin-left: auto; border: 1px solid var(--border); background: var(--surface-1);
    color: var(--text-primary); border-radius: 8px; padding: 6px 10px; font: inherit; font-size: 12px; cursor: pointer;
  }
  .theme-btn:hover { border-color: var(--baseline); }
  .kpis { display: grid; grid-template-columns: repeat(auto-fit, minmax(190px, 1fr)); gap: 14px; margin: 22px 0 18px; }
  .kpi { background: var(--surface-1); border: 1px solid var(--border); border-radius: 12px; padding: 16px 18px; }
  .kpi-label { color: var(--text-secondary); font-size: 12px; font-weight: 600; }
  .kpi-value { font-size: 30px; font-weight: 650; line-height: 1.2; margin: 6px 0 2px; letter-spacing: -.02em; }
  .kpi-sub { color: var(--text-secondary); font-size: 11.5px; }
  .card { background: var(--surface-1); border: 1px solid var(--border); border-radius: 14px; padding: 20px 22px 16px; margin: 16px 0; }
  .card-head { display: flex; align-items: flex-start; justify-content: space-between; gap: 18px; }
  .card h2 { font-size: 18px; margin: 0; letter-spacing: -.01em; }
  .card p.sub { color: var(--text-secondary); font-size: 12.5px; margin: 4px 0 0; max-width: 820px; }
  .findings ul { margin: 10px 0 2px; padding-left: 20px; }
  .findings li { margin: 7px 0; color: var(--text-primary); }
  .findings code, .meta code { color: var(--text-primary); }
  .chart { margin-top: 14px; overflow: hidden; }
  .chart svg { display: block; width: 100%; height: auto; overflow: visible; }
  .legend { display: flex; flex-wrap: wrap; gap: 12px; align-items: center; color: var(--text-secondary); font-size: 12px; white-space: nowrap; }
  .key { display: inline-flex; align-items: center; gap: 6px; }
  .swatch { width: 10px; height: 10px; border-radius: 50%; display: inline-block; }
  .line-key { width: 16px; height: 2px; border-radius: 2px; display: inline-block; }
  .panel-grid { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 16px; }
  .panel { border: 1px solid var(--border); border-radius: 10px; padding: 10px 10px 4px; }
  .panel h3 { margin: 2px 0 0; font-size: 13px; }
  .panel .panel-sub { color: var(--text-secondary); font-size: 11px; margin-bottom: 2px; }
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
  #tooltip {
    position: fixed; z-index: 50; pointer-events: none; background: var(--tooltip-bg);
    color: var(--text-primary); border: 1px solid var(--border); border-radius: 9px;
    padding: 8px 10px; font-size: 12px; line-height: 1.45; box-shadow: var(--tooltip-shadow);
    opacity: 0; transition: opacity .1s ease; max-width: 340px;
  }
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
  .range-line { stroke: var(--range); stroke-width: 2; stroke-linecap: round; }
  .line-1 { stroke: var(--series-1); fill: none; stroke-width: 2; stroke-linejoin: round; stroke-linecap: round; }
  .line-2 { stroke: var(--series-2); fill: none; stroke-width: 2; stroke-linejoin: round; stroke-linecap: round; }
  .dot-ring { stroke: var(--surface-1); stroke-width: 2; }
  .hit { fill: transparent; cursor: default; outline: none; }
  .hit:focus-visible { fill: var(--focus-wash); }
  .tick-label { fill: var(--text-secondary); font-size: 10.5px; font-variant-numeric: tabular-nums; }
  @media (max-width: 900px) {
    .page { padding: 22px 14px 40px; }
    .card-head { flex-direction: column; gap: 6px; }
    .panel-grid { grid-template-columns: 1fr; }
    .theme-btn { margin-left: 0; }
  }
  @media print {
    body { background: #fff; }
    .theme-btn { display: none; }
    .card { break-inside: avoid; }
  }
</style>
</head>
<body>
<div class="page">
  <header class="hero">
    <div class="eyebrow">Jaunt deep performance</div>
    <h1>Latency, memory, scaling and host cost</h1>
    <p class="lede">One default <code>--deep all</code> run over the cross-engine workload corpus. The charts show per-call tail latency, allocation pressure, shared-script vs FreshRealm scaling, compile scaling, the host boundary, GC cost and limit behaviour. Every chart has a table view; hover or focus a mark for exact values.</p>
    <div class="meta">
      <span class="chip" id="meta-date"></span>
      <span class="chip" id="meta-env"></span>
      <span class="chip" id="meta-duration"></span>
      <span class="chip" id="meta-status"></span>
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
          <h2>Latency: p50 → p99</h2>
          <p class="sub">The 20 slowest workloads by median per-call time. The line spans p50 to p99; a long line is a heavy tail. Values are per <code>main()</code> invocation, including the workload's own work.</p>
        </div>
        <div class="legend">
          <span class="key"><span class="swatch" style="background:var(--series-1)"></span>p50</span>
          <span class="key"><span class="swatch" style="background:var(--series-2)"></span>p99</span>
        </div>
      </div>
      <div id="chart-latency" class="chart"></div>
      <details class="table-view"><summary>Data table</summary><div id="table-latency" class="table-wrap"></div></details>
    </section>

    <section class="card">
      <div class="card-head">
        <div>
          <h2>Cost map: time vs allocation</h2>
          <p class="sub">Each dot is one workload (median per call). The log axes separate work that is slow from work that is allocation-heavy; both curves matter for embedded use. Labels mark the largest allocators and the slowest workloads.</p>
        </div>
      </div>
      <div id="chart-cost" class="chart"></div>
      <details class="table-view"><summary>Data table</summary><div id="table-cost" class="table-wrap"></div></details>
    </section>

    <section class="card">
      <div class="card-head">
        <div>
          <h2>Concurrency: shared code vs FreshRealm</h2>
          <p class="sub">Independent engines share one immutable compiled script; the plugin creates a new realm per request. Each panel has its own y scale; the third panel indexes both to one thread so their shapes are comparable.</p>
        </div>
        <div class="legend" id="legend-concurrency"></div>
      </div>
      <div id="chart-concurrency" class="panel-grid"></div>
      <details class="table-view"><summary>Data table</summary><div id="table-concurrency" class="table-wrap"></div></details>
    </section>

    <section class="card">
      <div class="card-head">
        <div>
          <h2>Compile scaling</h2>
          <p class="sub">End-to-end <code>JsCompiler.CompileScript</code> on generated, valid sources. Both axes are logarithmic; a slope near 1 means time grows linearly with source size.</p>
        </div>
        <div class="legend" id="legend-compile"></div>
      </div>
      <div id="chart-compile" class="chart"></div>
      <details class="table-view"><summary>Data table</summary><div id="table-compile" class="table-wrap"></div></details>
    </section>

    <section class="card">
      <div class="card-head">
        <div>
          <h2>Host boundary: cost per operation</h2>
          <p class="sub">Scalar and request-shaped operations on a logarithmic axis. The gray JS→JS call is the context baseline; plugin requests include a fresh engine, module init, conversion and output.</p>
        </div>
        <div class="legend">
          <span class="key"><span class="swatch" style="background:var(--series-1)"></span>host call</span>
          <span class="key"><span class="swatch" style="background:var(--text-secondary)"></span>JS→JS baseline</span>
        </div>
      </div>
      <div id="chart-host" class="chart"></div>
      <details class="table-view"><summary>Data table</summary><div id="table-host" class="table-wrap"></div></details>
    </section>

    <section class="card">
      <div class="card-head">
        <div>
          <h2>JSON throughput</h2>
          <p class="sub">Parse and stringify throughput by payload size, in decimal MB/s. Higher is better. UTF-8 parse is measured through an execution scope, so scope creation is included.</p>
        </div>
        <div class="legend" id="legend-json">
          <span class="key"><span class="swatch" style="background:var(--series-1)"></span>Parse string</span>
          <span class="key"><span class="swatch" style="background:var(--series-2)"></span>Parse UTF-8</span>
          <span class="key"><span class="swatch" style="background:var(--series-3)"></span>Stringify</span>
        </div>
      </div>
      <div id="chart-json" class="chart"></div>
      <details class="table-view"><summary>Data table</summary><div id="table-json" class="table-wrap"></div></details>
    </section>

    <section class="card">
      <div class="card-head">
        <div>
          <h2>GC cost leaders</h2>
          <p class="sub">The twelve workloads with the most GC pause per 1,000 calls. Pause is process-wide total pause time during the measurement window; it is not GC CPU time.</p>
        </div>
      </div>
      <div id="chart-gc" class="chart"></div>
      <details class="table-view"><summary>Data table</summary><div id="table-gc" class="table-wrap"></div></details>
    </section>

    <section class="card">
      <div class="card-head">
        <div>
          <h2>Limits and cancellation</h2>
          <p class="sub">Observed response time on a logarithmic axis. Cancellation and interrupt use signal→exception p99; timeouts use the observed elapsed p50; the blocked-host case documents cooperative deadline polling.</p>
        </div>
      </div>
      <div id="chart-limits" class="chart"></div>
      <details class="table-view"><summary>Data table</summary><div id="table-limits" class="table-wrap"></div></details>
      <h3 style="font-size:13px;margin:16px 0 4px">Checkpoint overhead A/B</h3>
      <p class="note">Alternating rounds over a fixed-work loop. Percentages are relative to the unlimited configuration.</p>
      <div id="table-checkpoints" class="table-wrap"></div>
    </section>

    <section class="card">
      <div class="card-head">
        <div>
          <h2>Soak / retention screening</h2>
          <p class="sub">The default soak is a screening run, not a leak investigation. A leak flag requires a retained slope above the threshold and R² &gt; 0.5.</p>
        </div>
      </div>
      <div id="table-soak" class="table-wrap"></div>
    </section>
  </main>

  <footer>
    Data: <code id="source-path"></code>. Generated by <code>bench/deep/render_charts.py</code>.
    Methodology and options: <code>bench/deep/README.md</code>. These are local measurements, not performance commitments.
    The 2 Intl workloads are reported as unsupported when the host has no <code>Intl</code> global.
  </footer>
</div>

<div id="tooltip" role="status" aria-live="polite"></div>

<script>
const DATA = __DATA_JSON__;

const SVGNS = "http://www.w3.org/2000/svg";
const $ = (id) => document.getElementById(id);
const esc = (s) => String(s).replace(/[&<>"']/g, c => ({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&#39;"}[c]));

function fmtUs(us) {
  if (us >= 1e6) return (us / 1e6).toFixed(2) + " s";
  if (us >= 1e3) return (us / 1e3).toFixed(us >= 1e4 ? 0 : 1) + " ms";
  if (us >= 1) return us.toFixed(us >= 100 ? 0 : 1) + " µs";
  return (us * 1000).toFixed(0) + " ns";
}
function fmtNs(ns) { return fmtUs(ns / 1000); }
function fmtMs(ms) { return fmtUs(ms * 1000); }
function fmtBytes(b) {
  let v = Number(b) || 0;
  const units = ["B", "KB", "MB", "GB"];
  let i = 0;
  while (Math.abs(v) >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return (i <= 1 ? v.toFixed(0) : v.toFixed(1)) + " " + units[i];
}
function fmtInt(n) { return Math.round(Number(n || 0)).toLocaleString("en-US"); }
function fmtPct(n, digits = 1) { return (n * 100).toFixed(digits) + "%"; }
function niceMax(v) {
  if (!(v > 0)) return 1;
  const p = Math.pow(10, Math.floor(Math.log10(v)));
  const n = v / p;
  const m = n <= 1 ? 1 : n <= 2 ? 2 : n <= 2.5 ? 2.5 : n <= 5 ? 5 : 10;
  return m * p;
}
function clamp(v, lo, hi) { return Math.max(lo, Math.min(hi, v)); }

function svgEl(tag, attrs = {}, parent = null) {
  const el = document.createElementNS(SVGNS, tag);
  for (const [k, v] of Object.entries(attrs)) if (v !== null && v !== undefined) el.setAttribute(k, v);
  if (parent) parent.appendChild(el);
  return el;
}
function textEl(parent, x, y, content, attrs = {}) {
  const t = svgEl("text", { x, y, ...attrs }, parent);
  t.textContent = content;
  return t;
}
function clear(node) { while (node.firstChild) node.removeChild(node.firstChild); }

function makeSvg(containerId, width, height, ariaLabel) {
  const container = $(containerId);
  clear(container);
  const svg = svgEl("svg", { viewBox: `0 0 ${width} ${height}`, role: "img", "aria-label": ariaLabel });
  container.appendChild(svg);
  return svg;
}
function logScale(d0, d1, r0, r1) {
  const a = Math.log10(d0), b = Math.log10(d1);
  return (v) => r0 + (Math.log10(v) - a) / (b - a) * (r1 - r0);
}
function linearScale(d0, d1, r0, r1) { return (v) => r0 + (v - d0) / (d1 - d0) * (r1 - r0); }
function logTicks(min, max, multipliers = [1, 2, 5]) {
  const out = [];
  for (let e = Math.floor(Math.log10(min)); e <= Math.ceil(Math.log10(max)); e++) {
    for (const m of multipliers) {
      const v = m * Math.pow(10, e);
      if (v >= min && v <= max) out.push(v);
    }
  }
  return out;
}

/* ---------- tooltip ---------- */
const tip = $("tooltip");
let tipVisible = false;
function showTip(html, x, y) {
  tip.innerHTML = html;
  tip.style.opacity = "1";
  tipVisible = true;
  moveTip(x, y);
}
function moveTip(x, y) {
  if (!tipVisible) return;
  const pad = 14;
  const w = tip.offsetWidth, h = tip.offsetHeight;
  let left = x + pad, top = y + pad;
  if (left + w > window.innerWidth - 8) left = x - w - pad;
  if (top + h > window.innerHeight - 8) top = y - h - pad;
  tip.style.left = Math.max(8, left) + "px";
  tip.style.top = Math.max(8, top) + "px";
}
function hideTip() { tip.style.opacity = "0"; tipVisible = false; }
function bindTip(node, htmlFn, aria) {
  const show = (e) => showTip(htmlFn(), e.clientX, e.clientY);
  node.addEventListener("mouseenter", show);
  node.addEventListener("mousemove", (e) => moveTip(e.clientX, e.clientY));
  node.addEventListener("mouseleave", hideTip);
  node.addEventListener("focus", () => {
    const r = node.getBoundingClientRect();
    showTip(htmlFn(), r.left + r.width / 2, r.top + r.height / 2);
  });
  node.addEventListener("blur", hideTip);
  if (aria) node.setAttribute("aria-label", aria);
}
function tipTitle(s) { return `<div class="t">${esc(s)}</div>`; }
function tipRow(k, v) { return `<div class="r"><span>${esc(k)}</span><b>${v}</b></div>`; }

/* ---------- tables ---------- */
function makeTable(id, columns, rows) {
  const host = $(id);
  clear(host);
  const table = document.createElement("table");
  const thead = document.createElement("thead");
  const trh = document.createElement("tr");
  for (const col of columns) {
    const th = document.createElement("th");
    th.textContent = col.h;
    trh.appendChild(th);
  }
  thead.appendChild(trh);
  table.appendChild(thead);
  const tbody = document.createElement("tbody");
  for (const row of rows) {
    const tr = document.createElement("tr");
    for (const col of columns) {
      const td = document.createElement("td");
      td.textContent = col.f(row);
      tr.appendChild(td);
    }
    tbody.appendChild(tr);
  }
  table.appendChild(tbody);
  host.appendChild(table);
}

/* ---------- latency range ---------- */
function renderLatency() {
  const rows = DATA.topLatency;
  if (!rows.length) return;
  const W = 1100, rowH = 26, m = { l: 250, r: 80, t: 56, b: 42 };
  const H = rows.length * rowH + m.t + m.b;
  const svg = makeSvg("chart-latency", W, H, "Per-call p50 to p99 range for the 20 slowest workloads");
  const min = Math.min(...rows.map(r => r.p50Us)) * 0.7;
  const max = Math.max(...rows.map(r => r.p99Us)) * 1.25;
  const xs = logScale(min, max, m.l, W - m.r);
  const ticks = logTicks(min, max, [1, 2, 5]).filter(v => xs(v) > m.l + 8 && xs(v) < W - m.r - 8);

  for (const t of ticks) {
    svgEl("line", { x1: xs(t), x2: xs(t), y1: m.t, y2: H - m.b, class: "gridline" }, svg);
    textEl(svg, xs(t), H - m.b + 18, fmtUs(t), { class: "axis-text", "text-anchor": "middle" });
  }
  svgEl("line", { x1: m.l, x2: W - m.r, y1: H - m.b, y2: H - m.b, class: "baseline-line" }, svg);
  textEl(svg, W - m.r, H - 8, "per-call time (log scale)", { class: "axis-title", "text-anchor": "end" });

  rows.forEach((d, i) => {
    const cy = m.t + i * rowH + rowH / 2;
    textEl(svg, m.l - 14, cy + 4, d.workload, { class: "label-text", "text-anchor": "end" });
    svgEl("line", { x1: xs(d.p50Us), x2: xs(d.p99Us), y1: cy, y2: cy, class: "range-line" }, svg);
    svgEl("circle", { cx: xs(d.p50Us), cy, r: 5, fill: "var(--series-1)", class: "dot-ring" }, svg);
    svgEl("circle", { cx: xs(d.p99Us), cy, r: 4, fill: "var(--series-2)", class: "dot-ring" }, svg);
    if (i < 5) {
      const right = xs(d.p50Us) < W * 0.62;
      textEl(svg, xs(d.p50Us) + (right ? 9 : -9), cy - 8, fmtUs(d.p50Us), {
        class: "value-text", "text-anchor": right ? "start" : "end",
      });
    }
    const hit = svgEl("rect", { x: 0, y: cy - rowH / 2, width: W, height: rowH, class: "hit", tabindex: "0", role: "img" }, svg);
    const htmlFn = () => tipTitle(d.workload) +
      tipRow("samples", fmtInt(d.n)) +
      tipRow("p50", fmtUs(d.p50Us)) +
      tipRow("p90", fmtUs(d.p90Us)) +
      tipRow("p99", fmtUs(d.p99Us)) +
      tipRow("max", fmtUs(d.maxUs)) +
      tipRow("alloc / call", fmtBytes(d.allocBPerCall)) +
      (d.gcPausePerK != null ? tipRow("GC pause / 1k", d.gcPausePerK.toFixed(1) + " ms") : "");
    bindTip(hit, htmlFn, `${d.workload}, p50 ${fmtUs(d.p50Us)}, p99 ${fmtUs(d.p99Us)}`);
    let focusRing = null;
    hit.addEventListener("focus", () => {
      if (focusRing) focusRing.remove();
      focusRing = svgEl("circle", { cx: xs(d.p50Us), cy, r: 8, fill: "none", stroke: "var(--text-primary)", "stroke-width": 1.5 }, svg);
    });
    hit.addEventListener("blur", () => {
      if (focusRing) { focusRing.remove(); focusRing = null; }
    });
  });

  makeTable("table-latency", [
    { h: "Workload", f: r => r.workload },
    { h: "n", f: r => fmtInt(r.n) },
    { h: "p50", f: r => fmtUs(r.p50Us) },
    { h: "p90", f: r => fmtUs(r.p90Us) },
    { h: "p99", f: r => fmtUs(r.p99Us) },
    { h: "max", f: r => fmtUs(r.maxUs) },
    { h: "alloc / call", f: r => fmtBytes(r.allocBPerCall) },
    { h: "GC pause / 1k", f: r => r.gcPausePerK == null ? "-" : r.gcPausePerK.toFixed(1) + " ms" },
  ], rows);
}

/* ---------- cost map ---------- */
function renderCostMap() {
  const rows = DATA.latency;
  if (!rows.length) return;
  const W = 1000, H = 520, m = { l: 78, r: 36, t: 28, b: 56 };
  const svg = makeSvg("chart-cost", W, H, "Scatter of median per-call time versus allocation per call for every workload");
  const minX = Math.min(...rows.map(r => r.p50Us)) * 0.7;
  const maxX = Math.max(...rows.map(r => r.p50Us)) * 1.4;
  const minY = Math.max(1, Math.min(...rows.map(r => r.allocBPerCall)) * 0.5);
  const maxY = Math.max(...rows.map(r => r.allocBPerCall)) * 2;
  const xs = logScale(minX, maxX, m.l, W - m.r);
  const ys = logScale(minY, maxY, H - m.b, m.t);

  const xt = logTicks(minX, maxX, [1, 2, 5]).filter(v => xs(v) > m.l + 10 && xs(v) < W - m.r - 10);
  const yt = logTicks(minY, maxY, [1, 2, 5]).filter(v => ys(v) > m.t + 8 && ys(v) < H - m.b - 8);
  for (const t of xt) {
    svgEl("line", { x1: xs(t), x2: xs(t), y1: m.t, y2: H - m.b, class: "gridline" }, svg);
    textEl(svg, xs(t), H - m.b + 18, fmtUs(t), { class: "axis-text", "text-anchor": "middle" });
  }
  for (const t of yt) {
    svgEl("line", { x1: m.l, x2: W - m.r, y1: ys(t), y2: ys(t), class: "gridline" }, svg);
    textEl(svg, m.l - 10, ys(t) + 4, fmtBytes(t), { class: "axis-text", "text-anchor": "end" });
  }
  svgEl("line", { x1: m.l, x2: W - m.r, y1: H - m.b, y2: H - m.b, class: "baseline-line" }, svg);
  svgEl("line", { x1: m.l, x2: m.l, y1: m.t, y2: H - m.b, class: "baseline-line" }, svg);
  textEl(svg, W - m.r, H - 8, "median per-call time (log scale)", { class: "axis-title", "text-anchor": "end" });
  textEl(svg, 12, m.t - 10, "alloc / call (log scale)", { class: "axis-title" });

  const labelRows = new Set(
    [...rows].sort((a, b) => b.allocBPerCall - a.allocBPerCall).slice(0, 5)
      .concat([...rows].sort((a, b) => b.p50Us - a.p50Us).slice(0, 3))
      .map(r => r.workload)
  );
  const labelBoxes = [];
  for (const d of rows) {
    const x = xs(d.p50Us), y = ys(d.allocBPerCall);
    svgEl("circle", { cx: x, cy: y, r: 5.5, fill: "var(--series-1)", class: "dot-ring", opacity: ".92" }, svg);
    if (labelRows.has(d.workload)) {
      const short = d.short;
      const width = short.length * 6.2 + 6;
      const candidates = [
        { dx: 9, dy: 4, anchor: "start" },
        { dx: -9, dy: 4, anchor: "end" },
        { dx: 9, dy: -10, anchor: "start" },
        { dx: -9, dy: -10, anchor: "end" },
        { dx: 0, dy: 17, anchor: "middle" },
        { dx: 0, dy: -16, anchor: "middle" },
      ];
      for (const c of candidates) {
        const lx = x + c.dx, ly = y + c.dy;
        const bx0 = c.anchor === "end" ? lx - width : c.anchor === "middle" ? lx - width / 2 : lx;
        const box = { x: bx0, y: ly - 11, w: width, h: 14 };
        if (box.x < m.l || box.x + box.w > W - m.r || box.y < m.t || box.y + box.h > H - m.b) continue;
        if (labelBoxes.some(b => !(box.x + box.w < b.x - 2 || box.x > b.x + b.w + 2 || box.y + box.h < b.y - 2 || box.y > b.y + b.h + 2))) continue;
        labelBoxes.push(box);
        if (Math.abs(c.dx) > 6) {
          svgEl("line", { x1: x, y1: y, x2: lx - (c.anchor === "end" ? -2 : 2), y2: ly - 4, stroke: "var(--grid)", "stroke-width": 1 }, svg);
        }
        textEl(svg, lx, ly, short, { class: "sub-text", "text-anchor": c.anchor });
        break;
      }
    }
  }

  const overlay = svgEl("rect", { x: m.l, y: m.t, width: W - m.l - m.r, height: H - m.t - m.b, fill: "transparent" }, svg);
  const highlight = svgEl("circle", { r: 9, fill: "none", stroke: "var(--text-primary)", "stroke-width": 1.5, opacity: "0", "pointer-events": "none" }, svg);
  let active = null;
  overlay.addEventListener("mousemove", (e) => {
    const rect = svg.getBoundingClientRect();
    const px = (e.clientX - rect.left) * W / rect.width;
    const py = (e.clientY - rect.top) * H / rect.height;
    let best = null, bestD = 30;
    for (const d of rows) {
      const dx = xs(d.p50Us) - px, dy = ys(d.allocBPerCall) - py;
      const dist = Math.sqrt(dx * dx + dy * dy);
      if (dist < bestD) { bestD = dist; best = d; }
    }
    if (best) {
      active = best;
      highlight.setAttribute("cx", xs(best.p50Us));
      highlight.setAttribute("cy", ys(best.allocBPerCall));
      highlight.setAttribute("opacity", "1");
      showTip(tipTitle(best.workload) +
        tipRow("category", best.category) +
        tipRow("p50", fmtUs(best.p50Us)) +
        tipRow("p99", fmtUs(best.p99Us)) +
        tipRow("alloc / call", fmtBytes(best.allocBPerCall)) +
        (best.gcPausePerK != null ? tipRow("GC pause / 1k", best.gcPausePerK.toFixed(1) + " ms") : ""), e.clientX, e.clientY);
    } else {
      active = null;
      highlight.setAttribute("opacity", "0");
      hideTip();
    }
  });
  overlay.addEventListener("mouseleave", () => { highlight.setAttribute("opacity", "0"); hideTip(); });

  makeTable("table-cost", [
    { h: "Workload", f: r => r.workload },
    { h: "category", f: r => r.category },
    { h: "p50", f: r => fmtUs(r.p50Us) },
    { h: "p99", f: r => fmtUs(r.p99Us) },
    { h: "alloc / call", f: r => fmtBytes(r.allocBPerCall) },
    { h: "GC pause / 1k", f: r => r.gcPausePerK == null ? "-" : r.gcPausePerK.toFixed(1) + " ms" },
    { h: "gen2 / 1k", f: r => r.gen2PerK == null ? "-" : r.gen2PerK.toFixed(2) },
  ], [...rows].sort((a, b) => b.p50Us - a.p50Us));
}

/* ---------- concurrency ---------- */
function renderPanel(container, title, subtitle, rows, opts = {}) {
  const panel = document.createElement("div");
  panel.className = "panel";
  const h = document.createElement("h3");
  h.textContent = title;
  panel.appendChild(h);
  const sub = document.createElement("div");
  sub.className = "panel-sub";
  sub.textContent = subtitle;
  panel.appendChild(sub);
  const chart = document.createElement("div");
  panel.appendChild(chart);
  container.appendChild(panel);

  const W = 360, H = 300, m = { l: 54, r: 18, t: 28, b: 38 };
  const svg = svgEl("svg", { viewBox: `0 0 ${W} ${H}`, role: "img", "aria-label": title });
  chart.appendChild(svg);
  const threads = [...new Set(rows.map(r => r.threads))].sort((a, b) => a - b);
  const maxLog = Math.max(1, Math.log2(Math.max(...threads)));
  const xs = (t) => m.l + (Math.log2(t) / maxLog) * (W - m.l - m.r);
  const yMax = opts.yMax ?? niceMax(Math.max(...rows.map(r => r.value)));
  const ys = (v) => H - m.b - (v / yMax) * (H - m.t - m.b);

  for (let i = 0; i <= 2; i++) {
    const v = yMax * i / 2;
    svgEl("line", { x1: m.l, x2: W - m.r, y1: ys(v), y2: ys(v), class: "gridline" }, svg);
    textEl(svg, m.l - 8, ys(v) + 4, opts.formatY ? opts.formatY(v) : fmtInt(v), { class: "axis-text", "text-anchor": "end" });
  }
  for (const t of threads) {
    textEl(svg, xs(t), H - m.b + 17, String(t), { class: "axis-text", "text-anchor": "middle" });
  }
  textEl(svg, W - m.r, H - 5, "threads", { class: "axis-title", "text-anchor": "end" });

  const points = threads.map(t => {
    const row = rows.find(r => r.threads === t);
    return { t, row, x: xs(t), y: ys(row.value) };
  });
  svgEl("path", { d: points.map((p, i) => `${i ? "L" : "M"}${p.x},${p.y}`).join(" "), class: "line-1" }, svg);
  for (const p of points) {
    const circle = svgEl("circle", { cx: p.x, cy: p.y, r: 4.5, fill: "var(--series-1)", class: "dot-ring", tabindex: "0", role: "img" }, svg);
    bindTip(circle, () => tipTitle(`${opts.scenario ?? title} · ${p.t} thread${p.t === 1 ? "" : "s"}`) +
      tipRow("ops/s", fmtInt(p.row.value)) +
      tipRow("speedup", p.row.speedup.toFixed(2) + "×") +
      tipRow("efficiency", p.row.efficiency.toFixed(2)) +
      tipRow("CPU util", p.row.cpuUtil.toFixed(2)) +
      tipRow("GC pause / s", (p.row.gcPauseMsPerSec ?? 0).toFixed(1) + " ms"),
      `${opts.scenario ?? title}, ${p.t} threads, ${fmtInt(p.row.value)} ops per second`);
  }
  const last = points[points.length - 1];
  const labelY = opts.endLabelBelow ? last.y + 17 : last.y - 10;
  textEl(svg, last.x - 4, labelY, opts.formatValue ? opts.formatValue(last.row.value) : fmtInt(last.row.value), {
    class: "value-text", "text-anchor": "end",
  });
  if (opts.annotation) {
    const ann = typeof opts.annotation === "function" ? opts.annotation(rows) : opts.annotation;
    if (ann) textEl(svg, m.l, m.t - 8, ann, { class: "sub-text" });
  }
}

function renderConcurrency() {
  const root = $("chart-concurrency");
  clear(root);
  const shared = DATA.concurrency.filter(r => r.scenario === "shared").sort((a, b) => a.threads - b.threads);
  const plugin = DATA.concurrency.filter(r => r.scenario === "plugin").sort((a, b) => a.threads - b.threads);
  const shared16 = shared[shared.length - 1];
  const pluginPeak = plugin.reduce((a, b) => b.opsPerSec > a.opsPerSec ? b : a, plugin[0]);
  const plugin16 = plugin[plugin.length - 1];

  renderPanel(root, "Shared compiled script", "ops per second", shared.map(r => ({ ...r, value: r.opsPerSec })),
    {
      scenario: "shared", yMax: 1600,
      formatValue: v => fmtInt(v) + " ops/s",
      annotation: shared16 ? `${shared16.speedup.toFixed(2)}× @${shared16.threads}T · eff ${shared16.scalingEfficiency.toFixed(2)}` : "",
    });
  renderPanel(root, "FreshRealm plugin", "requests per second", plugin.map(r => ({ ...r, value: r.opsPerSec })),
    {
      scenario: "plugin", yMax: 100000, endLabelBelow: true,
      formatValue: v => (v / 1000).toFixed(1) + "k/s",
      annotation: pluginPeak && plugin16 ? `peak ${(pluginPeak.opsPerSec / 1000).toFixed(1)}k @${pluginPeak.threads}T · ${plugin16.speedup.toFixed(2)}× @${plugin16.threads}T` : "",
    });

  // Efficiency panel: both scenarios indexed to one thread.
  const panel = document.createElement("div");
  panel.className = "panel";
  const h = document.createElement("h3");
  h.textContent = "Scaling efficiency";
  panel.appendChild(h);
  const sub = document.createElement("div");
  sub.className = "panel-sub";
  sub.textContent = "speedup ÷ threads";
  panel.appendChild(sub);
  const legend = document.createElement("div");
  legend.className = "legend";
  legend.style.margin = "4px 0 0";
  legend.innerHTML = `<span class="key"><span class="line-key" style="background:var(--series-1)"></span>shared</span>
    <span class="key"><span class="line-key" style="background:var(--series-2)"></span>plugin</span>`;
  panel.appendChild(legend);
  const chart = document.createElement("div");
  panel.appendChild(chart);
  root.appendChild(panel);

  const W = 360, H = 300, m = { l: 54, r: 18, t: 30, b: 38 };
  const svg = svgEl("svg", { viewBox: `0 0 ${W} ${H}`, role: "img", "aria-label": "Scaling efficiency" });
  chart.appendChild(svg);
  const threads = [...new Set(DATA.concurrency.map(r => r.threads))].sort((a, b) => a - b);
  const maxLog = Math.max(1, Math.log2(Math.max(...threads)));
  const xs = (t) => m.l + (Math.log2(t) / maxLog) * (W - m.l - m.r);
  const yMax = 1.1;
  const ys = (v) => H - m.b - (v / yMax) * (H - m.t - m.b);
  for (const v of [0, 0.5, 1]) {
    svgEl("line", { x1: m.l, x2: W - m.r, y1: ys(v), y2: ys(v), class: "gridline" }, svg);
    textEl(svg, m.l - 8, ys(v) + 4, v.toFixed(1), { class: "axis-text", "text-anchor": "end" });
  }
  for (const t of threads) textEl(svg, xs(t), H - m.b + 17, String(t), { class: "axis-text", "text-anchor": "middle" });
  textEl(svg, W - m.r, H - 5, "threads", { class: "axis-title", "text-anchor": "end" });

  const drawSeries = (rows, cls, color) => {
    const points = rows.map(r => ({ r, x: xs(r.threads), y: ys(r.scalingEfficiency) }));
    svgEl("path", { d: points.map((p, i) => `${i ? "L" : "M"}${p.x},${p.y}`).join(" "), class: cls }, svg);
    for (const p of points) {
      const c = svgEl("circle", { cx: p.x, cy: p.y, r: 4, fill: color, class: "dot-ring", tabindex: "0", role: "img" }, svg);
      bindTip(c, () => tipTitle(`${p.r.scenario} · ${p.r.threads} threads`) +
        tipRow("efficiency", p.r.scalingEfficiency.toFixed(2)) +
        tipRow("speedup", p.r.speedup.toFixed(2) + "×") +
        tipRow("ops/s", fmtInt(p.r.opsPerSec)),
        `${p.r.scenario}, ${p.r.threads} threads, efficiency ${p.r.scalingEfficiency.toFixed(2)}`);
    }
    const last = points[points.length - 1];
    textEl(svg, last.x - 4, last.y - 9, last.r.scalingEfficiency.toFixed(2), { class: "value-text", "text-anchor": "end" });
  };
  drawSeries(shared, "line-1", "var(--series-1)");
  drawSeries(plugin, "line-2", "var(--series-2)");

  makeTable("table-concurrency", [
    { h: "scenario", f: r => r.scenario },
    { h: "threads", f: r => r.threads },
    { h: "ops/s", f: r => fmtInt(r.opsPerSec) },
    { h: "speedup", f: r => r.speedup.toFixed(2) + "×" },
    { h: "efficiency", f: r => r.scalingEfficiency.toFixed(2) },
    { h: "CPU util", f: r => r.cpuUtilization.toFixed(2) },
    { h: "alloc / call", f: r => fmtBytes(r.allocBPerCall) },
    { h: "GC pause / s", f: r => (r.gcPauseMsPerSec ?? 0).toFixed(1) + " ms" },
    { h: "per-thread med", f: r => fmtInt(r.perThreadMedianOpsPerSec) },
  ], DATA.concurrency);
}

/* ---------- compile ---------- */
function renderCompile() {
  const rows = DATA.compile.rows;
  if (!rows.length) return;
  const W = 900, H = 360, m = { l: 72, r: 30, t: 30, b: 52 };
  const svg = makeSvg("chart-compile", W, H, "Compile time versus source size on log-log axes");
  const xs = logScale(0.8, 320, m.l, W - m.r);
  const ys = logScale(50, 60000, H - m.b, m.t);
  for (const t of [1, 4, 16, 64, 256]) {
    svgEl("line", { x1: xs(t), x2: xs(t), y1: m.t, y2: H - m.b, class: "gridline" }, svg);
    textEl(svg, xs(t), H - m.b + 18, t + " KB", { class: "axis-text", "text-anchor": "middle" });
  }
  for (const t of [100, 1000, 10000]) {
    svgEl("line", { x1: m.l, x2: W - m.r, y1: ys(t), y2: ys(t), class: "gridline" }, svg);
    textEl(svg, m.l - 10, ys(t) + 4, fmtUs(t), { class: "axis-text", "text-anchor": "end" });
  }
  svgEl("line", { x1: m.l, x2: W - m.r, y1: H - m.b, y2: H - m.b, class: "baseline-line" }, svg);
  textEl(svg, W - m.r, H - 8, "source size (log scale)", { class: "axis-title", "text-anchor": "end" });
  textEl(svg, 12, m.t - 10, "median compile time (log scale)", { class: "axis-title" });

  const points = rows.map(r => ({ r, x: xs(r.sourceBytes / 1024), y: ys(r.medianUs) }));
  svgEl("path", { d: points.map((p, i) => `${i ? "L" : "M"}${p.x},${p.y}`).join(" "), class: "line-1" }, svg);
  for (const p of points) {
    const c = svgEl("circle", { cx: p.x, cy: p.y, r: 5, fill: "var(--series-1)", class: "dot-ring", tabindex: "0", role: "img" }, svg);
    const above = p.y > m.t + 30;
    textEl(svg, p.x, p.y + (above ? -10 : 18), fmtUs(p.r.medianUs), { class: "value-text", "text-anchor": "middle" });
    bindTip(c, () => tipTitle(`${p.r.targetKb} KB source`) +
      tipRow("source bytes", fmtInt(p.r.sourceBytes)) +
      tipRow("median", fmtUs(p.r.medianUs)) +
      tipRow("min", fmtUs(p.r.minUs)) +
      tipRow("alloc / compile", fmtBytes(p.r.allocBPerCompile)) +
      tipRow("µs / KB", p.r.usPerKb.toFixed(1)) +
      tipRow("MB / s", (p.r.mbPerSec ?? 0).toFixed(1)),
      `${p.r.targetKb} KB, median ${fmtUs(p.r.medianUs)}`);
  }
  if (DATA.compile.exponent != null) {
    textEl(svg, m.l, m.t + 4, `exponent ${DATA.compile.exponent.toFixed(2)} · R² ${(DATA.compile.r2 ?? 0).toFixed(3)}`,
      { class: "sub-text" });
  }

  makeTable("table-compile", [
    { h: "target", f: r => r.targetKb + " KB" },
    { h: "source bytes", f: r => fmtInt(r.sourceBytes) },
    { h: "samples", f: r => r.samples },
    { h: "median", f: r => fmtUs(r.medianUs) },
    { h: "min", f: r => fmtUs(r.minUs) },
    { h: "alloc / compile", f: r => fmtBytes(r.allocBPerCompile) },
    { h: "µs / KB", f: r => r.usPerKb.toFixed(1) },
    { h: "MB / s", f: r => (r.mbPerSec ?? 0).toFixed(1) },
  ], rows);
}

/* ---------- host ---------- */
function renderHost() {
  const rows = DATA.hostScalar;
  if (!rows.length) return;
  const W = 1000, rowH = 28, m = { l: 250, r: 90, t: 50, b: 42 };
  const H = rows.length * rowH + m.t + m.b;
  const svg = makeSvg("chart-host", W, H, "Scalar and request host-boundary costs on a logarithmic axis");
  const min = 8, max = 20000;
  const xs = logScale(min, max, m.l, W - m.r);
  for (const t of [10, 100, 1000, 10000]) {
    svgEl("line", { x1: xs(t), x2: xs(t), y1: m.t, y2: H - m.b, class: "gridline" }, svg);
    textEl(svg, xs(t), H - m.b + 18, fmtNs(t), { class: "axis-text", "text-anchor": "middle" });
  }
  svgEl("line", { x1: m.l, x2: W - m.r, y1: H - m.b, y2: H - m.b, class: "baseline-line" }, svg);
  textEl(svg, W - m.r, H - 8, "time per operation (log scale)", { class: "axis-title", "text-anchor": "end" });

  rows.forEach((d, i) => {
    const cy = m.t + i * rowH + rowH / 2;
    textEl(svg, m.l - 14, cy + 4, d.label, { class: "label-text", "text-anchor": "end" });
    svgEl("line", { x1: xs(min), x2: xs(d.ns), y1: cy, y2: cy, stroke: "var(--range)", "stroke-width": 1 }, svg);
    svgEl("circle", { cx: xs(d.ns), cy, r: 5, fill: d.baseline ? "var(--text-secondary)" : "var(--series-1)", class: "dot-ring" }, svg);
    const right = xs(d.ns) < W - m.r - 60;
    textEl(svg, xs(d.ns) + (right ? 9 : -9), cy + 4, fmtNs(d.ns), {
      class: "value-text", "text-anchor": right ? "start" : "end",
    });
    const hit = svgEl("rect", { x: 0, y: cy - rowH / 2, width: W, height: rowH, class: "hit", tabindex: "0", role: "img" }, svg);
    bindTip(hit, () => tipTitle(d.label) +
      tipRow("per op", fmtNs(d.ns)) +
      tipRow("alloc / op", fmtBytes(d.alloc)) +
      (d.method ? tipRow("method", esc(d.method)) : "") +
      (d.note ? `<div style="margin-top:4px;color:var(--text-secondary)">${esc(d.note)}</div>` : ""),
      `${d.label}, ${fmtNs(d.ns)} per operation`);
  });

  makeTable("table-host", [
    { h: "case", f: r => r.label },
    { h: "ns / op", f: r => r.ns.toFixed(1) },
    { h: "µs / op", f: r => r.us.toFixed(3) },
    { h: "alloc / op", f: r => fmtBytes(r.alloc) },
    { h: "method", f: r => r.method },
  ], rows);
}

/* ---------- JSON ---------- */
function roundedTopPath(x, y, w, h, r = 4) {
  r = Math.min(r, w / 2, h);
  return `M${x},${y + h}V${y + r}Q${x},${y} ${x + r},${y}H${x + w - r}Q${x + w},${y} ${x + w},${y + r}V${y + h}Z`;
}
function renderJson() {
  const groups = DATA.json.groups, series = DATA.json.series, values = DATA.json.values;
  const W = 900, H = 360, m = { l: 56, r: 24, t: 36, b: 64 };
  const svg = makeSvg("chart-json", W, H, "JSON parse and stringify throughput by payload size");
  const all = values.flat().filter(v => v != null);
  const yMax = Math.max(50, Math.ceil(Math.max(...all) / 50) * 50);
  const ys = linearScale(0, yMax, H - m.b, m.t);
  for (let i = 0; i <= 5; i++) {
    const v = yMax * i / 5;
    svgEl("line", { x1: m.l, x2: W - m.r, y1: ys(v), y2: ys(v), class: "gridline" }, svg);
    textEl(svg, m.l - 8, ys(v) + 4, v.toFixed(0), { class: "axis-text", "text-anchor": "end" });
  }
  const groupW = (W - m.l - m.r) / groups.length;
  const barW = 22, gap = 4, totalW = series.length * barW + (series.length - 1) * gap;
  const colors = ["var(--series-1)", "var(--series-2)", "var(--series-3)"];
  groups.forEach((g, gi) => {
    const cx = m.l + groupW * (gi + 0.5);
    textEl(svg, cx, H - m.b + 20, g, { class: "axis-text", "text-anchor": "middle" });
    series.forEach((s, si) => {
      const v = values[si][gi];
      if (v == null) return;
      const x = cx - totalW / 2 + si * (barW + gap);
      const y = ys(v);
      const h = H - m.b - y;
      svgEl("path", { d: roundedTopPath(x, y, barW, h, 4), fill: colors[si] }, svg);
      textEl(svg, x + barW / 2, y - 6, v.toFixed(0), { class: "value-text", "text-anchor": "middle", "font-size": "10px" });
      const hit = svgEl("rect", { x, y: y - 8, width: barW, height: h + 12, class: "hit", tabindex: "0", role: "img" }, svg);
      bindTip(hit, () => tipTitle(`${g} · ${s}`) +
        tipRow("throughput", v.toFixed(1) + " MB/s") +
        tipRow("payload", g), `${g}, ${s}, ${v.toFixed(1)} MB/s`);
    });
  });
  svgEl("line", { x1: m.l, x2: W - m.r, y1: H - m.b, y2: H - m.b, class: "baseline-line" }, svg);
  textEl(svg, W - m.r, H - 8, "throughput (decimal MB/s) · higher is better", { class: "axis-title", "text-anchor": "end" });

  makeTable("table-json", [
    { h: "case", f: r => r.case },
    { h: "µs / op", f: r => (r.usPerOp ?? 0).toFixed(2) },
    { h: "alloc / op", f: r => fmtBytes(r.allocBPerOp) },
    { h: "MB / s", f: r => (r.mbPerSec ?? 0).toFixed(1) },
    { h: "method", f: r => r.method },
  ], DATA.json.all);
}

/* ---------- GC ---------- */
function roundedRightPath(x, y, w, h, r = 4) {
  r = Math.min(r, h / 2, w);
  return `M${x},${y}H${x + w - r}Q${x + w},${y} ${x + w},${y + r}V${y + h - r}Q${x + w},${y + h} ${x + w - r},${y + h}H${x}Z`;
}
function renderGc() {
  const rows = DATA.gc;
  if (!rows.length) return;
  const W = 900, rowH = 28, m = { l: 250, r: 80, t: 40, b: 40 };
  const H = rows.length * rowH + m.t + m.b;
  const svg = makeSvg("chart-gc", W, H, "Workloads with the most GC pause per thousand calls");
  const max = niceMax(Math.max(...rows.map(r => r.pauseMsPerKCalls || 0)) * 1.05);
  const xs = linearScale(0, max, m.l, W - m.r);
  for (let i = 0; i <= 4; i++) {
    const v = max * i / 4;
    svgEl("line", { x1: xs(v), x2: xs(v), y1: m.t, y2: H - m.b, class: "gridline" }, svg);
    textEl(svg, xs(v), H - m.b + 18, fmtInt(v) + " ms", { class: "axis-text", "text-anchor": "middle" });
  }
  svgEl("line", { x1: m.l, x2: m.l, y1: m.t, y2: H - m.b, class: "baseline-line" }, svg);
  textEl(svg, W - m.r, H - 8, "GC pause per 1,000 calls", { class: "axis-title", "text-anchor": "end" });

  rows.forEach((d, i) => {
    const cy = m.t + i * rowH + rowH / 2;
    const w = Math.max(1, xs(d.pauseMsPerKCalls || 0) - m.l);
    textEl(svg, m.l - 14, cy + 4, d.workload, { class: "label-text", "text-anchor": "end" });
    svgEl("path", { d: roundedRightPath(m.l, cy - 8, w, 16, 4), fill: "var(--series-1)" }, svg);
    textEl(svg, m.l + w + 8, cy + 4, (d.pauseMsPerKCalls || 0).toFixed(0) + " ms", { class: "value-text" });
    const hit = svgEl("rect", { x: 0, y: cy - rowH / 2, width: W, height: rowH, class: "hit", tabindex: "0", role: "img" }, svg);
    bindTip(hit, () => tipTitle(d.workload) +
      tipRow("pause / 1k", (d.pauseMsPerKCalls || 0).toFixed(1) + " ms") +
      tipRow("alloc / call", fmtBytes(d.allocBPerCall)) +
      tipRow("gen2 / 1k", (d.gen2PerKCalls || 0).toFixed(2)) +
      tipRow("samples", fmtInt(d.n)),
      `${d.workload}, ${(d.pauseMsPerKCalls || 0).toFixed(1)} ms pause per 1000 calls`);
  });

  makeTable("table-gc", [
    { h: "Workload", f: r => r.workload },
    { h: "pause / 1k", f: r => (r.pauseMsPerKCalls || 0).toFixed(1) + " ms" },
    { h: "alloc / call", f: r => fmtBytes(r.allocBPerCall) },
    { h: "gen0 / 1k", f: r => (r.gen0PerKCalls || 0).toFixed(1) },
    { h: "gen2 / 1k", f: r => (r.gen2PerKCalls || 0).toFixed(2) },
    { h: "n", f: r => fmtInt(r.n) },
  ], rows);
}

/* ---------- limits ---------- */
function renderLimits() {
  const rows = DATA.limits;
  if (!rows.length) return;
  const W = 900, rowH = 30, m = { l: 280, r: 90, t: 44, b: 44 };
  const H = rows.length * rowH + m.t + m.b;
  const svg = makeSvg("chart-limits", W, H, "Observed limit and cancellation response times");
  const min = 0.05, max = 5000;
  const xs = logScale(min, max, m.l, W - m.r);
  for (const t of [0.1, 1, 10, 100, 1000]) {
    svgEl("line", { x1: xs(t), x2: xs(t), y1: m.t, y2: H - m.b, class: "gridline" }, svg);
    textEl(svg, xs(t), H - m.b + 18, fmtMs(t), { class: "axis-text", "text-anchor": "middle" });
  }
  svgEl("line", { x1: m.l, x2: W - m.r, y1: H - m.b, y2: H - m.b, class: "baseline-line" }, svg);
  textEl(svg, W - m.r, H - 8, "observed response time (log scale)", { class: "axis-title", "text-anchor": "end" });

  rows.forEach((d, i) => {
    const cy = m.t + i * rowH + rowH / 2;
    textEl(svg, m.l - 14, cy + 4, d.label, { class: "label-text", "text-anchor": "end" });
    svgEl("line", { x1: xs(min), x2: xs(d.valueMs), y1: cy, y2: cy, stroke: "var(--range)", "stroke-width": 1 }, svg);
    svgEl("circle", { cx: xs(d.valueMs), cy, r: 5, fill: "var(--series-1)", class: "dot-ring" }, svg);
    const right = xs(d.valueMs) < W - m.r - 60;
    textEl(svg, xs(d.valueMs) + (right ? 9 : -9), cy + 4, fmtMs(d.valueMs), {
      class: "value-text", "text-anchor": right ? "start" : "end",
    });
    const hit = svgEl("rect", { x: 0, y: cy - rowH / 2, width: W, height: rowH, class: "hit", tabindex: "0", role: "img" }, svg);
    bindTip(hit, () => tipTitle(d.label) +
      tipRow("kind", d.kind) +
      tipRow("attempts", d.attempts) +
      (d.p50 != null ? tipRow("p50", fmtMs(d.p50)) : "") +
      (d.p99 != null ? tipRow("p99", fmtMs(d.p99)) : "") +
      (d.overshoot != null ? tipRow("overshoot p99", fmtMs(d.overshoot)) : "") +
      (d.note ? `<div style="margin-top:4px;color:var(--text-secondary)">${esc(d.note)}</div>` : ""),
      `${d.label}, ${fmtMs(d.valueMs)}`);
  });

  makeTable("table-limits", [
    { h: "case", f: r => r.label },
    { h: "kind", f: r => r.kind },
    { h: "attempts", f: r => r.attempts },
    { h: "p50", f: r => r.p50 == null ? "-" : fmtMs(r.p50) },
    { h: "p99", f: r => r.p99 == null ? "-" : fmtMs(r.p99) },
    { h: "max", f: r => r.max == null ? "-" : fmtMs(r.max) },
    { h: "overshoot p99", f: r => r.overshoot == null ? "-" : fmtMs(r.overshoot) },
    { h: "note", f: r => r.note },
  ], rows);

  makeTable("table-checkpoints", [
    { h: "configuration", f: r => r.configuration },
    { h: "rounds", f: r => r.rounds },
    { h: "median", f: r => fmtUs(r.medianUs) },
    { h: "Δ vs unlimited", f: r => r.deltaPercent.toFixed(2) + "%" },
    { h: "spread", f: r => r.spreadPercent.toFixed(1) + "%" },
  ], DATA.checkpoints);
}

/* ---------- soak ---------- */
function renderSoak() {
  makeTable("table-soak", [
    { h: "mode", f: r => r.mode },
    { h: "retained", f: r => (r.retainedKbPerMin >= 0 ? "+" : "") + r.retainedKbPerMin.toFixed(2) + " KB/min" },
    { h: "R²", f: r => r.r2.toFixed(3) },
    { h: "ops/s", f: r => fmtInt(r.opsPerSecMedian) },
    { h: "GC pause", f: r => r.gcPausePercent.toFixed(2) + "%" },
    { h: "leak", f: r => r.leakSuspected ? "suspected" : "no" },
  ], DATA.soak);
}

/* ---------- meta, KPIs, findings, theme ---------- */
function renderMeta() {
  const env = DATA.meta.environment || {};
  $("meta-date").textContent = DATA.meta.date || "";
  $("meta-env").textContent = `${env.os || ""} · ${env.runtime || ""} · ${env.processorCount || "?"} logical cores · ${env.serverGC ? "Server GC" : "Workstation GC"}`;
  $("meta-duration").textContent = `${(DATA.meta.durationMs / 1000).toFixed(1)} s run`;
  $("meta-status").textContent = DATA.meta.status || "";
  if (DATA.meta.unsupported.length) {
    $("meta-status").textContent = `${DATA.meta.status} · ${DATA.meta.unsupported.length} unsupported`;
  }
  $("source-path").textContent = DATA.meta.source || "";

  const kpis = $("kpis");
  clear(kpis);
  for (const k of DATA.kpis) {
    const el = document.createElement("div");
    el.className = "kpi";
    el.innerHTML = `<div class="kpi-label">${esc(k.label)}</div><div class="kpi-value">${esc(k.value)}</div><div class="kpi-sub">${esc(k.sub)}</div>`;
    kpis.appendChild(el);
  }

  const findings = $("findings");
  clear(findings);
  for (const f of DATA.findings) {
    const li = document.createElement("li");
    li.innerHTML = f;
    findings.appendChild(li);
  }
}

function initTheme() {
  const params = new URLSearchParams(location.search);
  let stored = null;
  try { stored = localStorage.getItem("jaunt-deep-theme"); } catch (e) { }
  const theme = params.get("theme") || stored || "auto";
  applyTheme(theme);
  $("theme-btn").addEventListener("click", () => {
    const current = document.documentElement.dataset.theme || "auto";
    const next = current === "auto" ? "light" : current === "light" ? "dark" : "auto";
    applyTheme(next);
    try { localStorage.setItem("jaunt-deep-theme", next); } catch (e) { }
  });
}
function applyTheme(theme) {
  if (theme === "light" || theme === "dark") {
    document.documentElement.dataset.theme = theme;
  } else {
    delete document.documentElement.dataset.theme;
  }
  const btn = $("theme-btn");
  if (btn) btn.textContent = "Theme: " + (theme === "auto" ? "Auto" : theme === "light" ? "Light" : "Dark");
}

document.addEventListener("DOMContentLoaded", () => {
  initTheme();
  renderMeta();
  try { renderLatency(); } catch (e) { console.error(e); }
  try { renderCostMap(); } catch (e) { console.error(e); }
  try { renderConcurrency(); } catch (e) { console.error(e); }
  try { renderCompile(); } catch (e) { console.error(e); }
  try { renderHost(); } catch (e) { console.error(e); }
  try { renderJson(); } catch (e) { console.error(e); }
  try { renderGc(); } catch (e) { console.error(e); }
  try { renderLimits(); } catch (e) { console.error(e); }
  try { renderSoak(); } catch (e) { console.error(e); }
});
</script>
</body>
</html>
"""


def main() -> int:
    parser = argparse.ArgumentParser(description="Render Jaunt deep-suite charts as a self-contained HTML dashboard.")
    parser.add_argument("results", type=Path, help="path to a deep-suite results.json")
    parser.add_argument("--out", type=Path, default=Path("artifacts/deep-charts/dashboard.html"))
    parser.add_argument("--title", default="Jaunt deep performance — charts")
    args = parser.parse_args()

    doc = load(args.results)
    data = build_data(doc, str(args.results).replace("\\", "/"))
    data_json = json.dumps(data, ensure_ascii=False, separators=(",", ":")).replace("</", "<\\/")

    kpi_html = "\n".join(
        f'<div class="kpi"><div class="kpi-label">{esc(k["label"])}</div>'
        f'<div class="kpi-value">{esc(k["value"])}</div>'
        f'<div class="kpi-sub">{esc(k["sub"])}</div></div>'
        for k in data["kpis"]
    )
    findings_html = "\n".join(f"<li>{f}</li>" for f in data["findings"])

    html_out = (
        TEMPLATE
        .replace("__TITLE__", html.escape(args.title))
        .replace("__DATA_JSON__", data_json)
        .replace("__KPI_HTML__", kpi_html)
        .replace("__FINDINGS_HTML__", findings_html)
    )
    # The template uses placeholders only in the head/body mark-up; replace KPIs/findings there.
    html_out = html_out.replace('<section class="kpis" id="kpis"></section>', f'<section class="kpis" id="kpis">{kpi_html}</section>')
    html_out = html_out.replace('<ul id="findings"></ul>', f'<ul id="findings">{findings_html}</ul>')

    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(html_out, encoding="utf-8")
    print(f"wrote {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
