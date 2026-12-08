# Deep performance suite

`bench/Jaunt.Benchmarks --deep` measures the dimensions that throughput benchmarks alone do not show:

| Dimension | What it answers |
| --- | --- |
| `latency` | Per-invocation p50/p90/p99/p99.9/max, throughput and allocation over the 57 runnable `bench/cross/workloads` workloads. |
| `memory` | Allocation rate, gen0/1/2 counts, GC pause time, retained heap delta and the engine's cumulative tracked-bytes counter per workload. Shares the latency pass. |
| `concurrency` | Throughput scaling at 1, 2, 4 and `ProcessorCount` threads: one shared immutable script across independent engines, and a FreshRealm `JsPlugin` per request. |
| `compile` | End-to-end compile time and allocation over deterministic generated sources of 1/4/16/64/256 KB, with a log-log scaling exponent. |
| `host` | Host→JS fixed arities, JS→host typed/raw callbacks, JSON parse/stringify, DTO conversion, cached module exports and plugin end-to-end. |
| `limits` | Timeout overshoot, cancellation/interrupt latency, instruction-budget precision, checkpoint overhead A/B and blocked host callbacks. |
| `soak` | Invocation and engine-churn soak with periodic full-GC heap samples, retained-memory slope and a leak screening flag. |

Unlike `bench/cross`, which compares Jaunt with other engines, the deep suite is Jaunt-only. It complements:

- `--cold` for fresh-process startup and shared state;
- `bench/cross/run.sh` for Jaunt/Jint/MoeJS ratios;
- `bench/cross/aot-vs-jit.sh` for NativeAOT vs CoreCLR hot paths;
- `--quick` and BenchmarkDotNet for micro-benchmarks.

## Quick start

```bash
dotnet build -c Release bench/Jaunt.Benchmarks
DLL=bench/Jaunt.Benchmarks/bin/Release/net10.0/Jaunt.Benchmarks.dll

dotnet $DLL --deep list
dotnet $DLL --deep selfcheck

# one dimension
dotnet $DLL --deep latency --filter compute/int-loop
dotnet $DLL --deep compile --compile-sizes 1,16,64,256
dotnet $DLL --deep host --case-filter plugin
dotnet $DLL --deep concurrency --conc-levels 1,2,4,16
dotnet $DLL --deep limits
dotnet $DLL --deep soak --soak-seconds 60

# everything (about 4–6 minutes on a quiet workstation)
dotnet $DLL --deep all
```

`bench/deep/run.sh` builds first and forwards its arguments:

```bash
bench/deep/run.sh all --out artifacts/deep
```

Outputs go to `artifacts/deep/` by default:

- `results.json` — machine-readable results and the flattened metric map;
- `report.md` — generated tables, environment, methodology and limitations.

Both are ignored by git; do not commit machine-specific baselines.

## Charts

`render_charts.py` turns a `results.json` into a self-contained HTML dashboard (no CDN or third-party packages):

```bash
python bench/deep/render_charts.py artifacts/deep/results.json \
    --out artifacts/deep-charts/dashboard.html
```

The dashboard renders inline SVG for latency ranges, the time/allocation cost map, concurrency scaling, compile
scaling, host-boundary costs, JSON throughput, GC pause leaders and limit/cancellation response times. It supports
light/dark mode, hover and keyboard-focus tooltips, and a data table under every chart. Add `?theme=light` or
`?theme=dark` to the URL to force a theme. For a shareable image:

```bash
chrome --headless=new --disable-gpu --hide-scrollbars --window-size=1440,7200 \
  --screenshot=artifacts/deep-charts/dashboard-light.png \
  "file:///absolute/path/to/artifacts/deep-charts/dashboard.html?theme=light"
```

The chart palette is the validated three-slot categorical default (blue / orange / aqua) with dark-mode steps;
light-mode orange and aqua rely on direct labels and the table view for relief.

## Options

All options are `--key value` (kebab-case), matching the cross harness.

| Option | Default | Meaning |
| --- | --- | --- |
| `--filter <substr>` | empty | Case-sensitive substring filter for `latency`/`memory` workload names. |
| `--case-filter <substr>` | empty | Case-sensitive substring filter for `host`/`limits` case identifiers. |
| `--warm-ms 1000` | 1000 | Minimum warm-up time. Batches are sized to ~50 ms. |
| `--warm-max-ms 5000` | 5000 | Hard warm-up cap when stability is not reached. |
| `--warm-min-calls 64` | 64 | Minimum warm-up calls (defends against .NET tiering). |
| `--latency-target-ms 1000` | 1000 | Measurement window floor, together with `--latency-target-calls`. |
| `--latency-target-calls 1000` | 1000 | Sample floor for reliable tail percentiles. |
| `--latency-max-ms 3000` | 3000 | Window cap for slow workloads. |
| `--latency-max-calls 100000` | 100000 | Sample cap for very fast workloads. |
| `--samples 7` | 7 | Batch samples for compile/host/checkpoint dimensions (minimum 3). |
| `--compile-sizes 1,4,16,64,256` | 1,4,16,64,256 | Compile source sizes in KB. 1024 is opt-in. |
| `--conc-levels 1,2,4,<cores>` | 1,2,4,cores | Deduplicated, sorted thread counts. Values above `ProcessorCount` are marked oversubscribed. |
| `--conc-ms 1000` | 1000 | Measurement window per round. |
| `--conc-rounds 3` | 3 | Rounds per level; medians are reported. |
| `--conc-scenarios shared,plugin` | both | `shared` = one compiled script across engines; `plugin` = FreshRealm per request. |
| `--host-batch 10000` | 10000 | Batch size for sub-microsecond host cases. |
| `--limit-timeouts 2,5,20` | 2,5,20 | Timeout values (ms) for overshoot measurement. |
| `--limit-attempts 20` | 20 | Attempts per timeout/cancellation case. |
| `--soak-seconds 15` | 15 | Soak duration per mode. |
| `--soak-sample-seconds 3` | 3 | Interval between full-GC heap samples. |
| `--soak-modes invoke,churn` | both | Continuous invocation or engine create/dispose churn. |
| `--out artifacts/deep` | artifacts/deep | Output directory. |
| `--json`, `--report` | under `--out` | Override the individual result and report paths. |
| `--baseline <results.json>` | — | Compare against a previous run (report only). |
| `--gate` / `--gate-percent 10` | off / 10 | Enforce gated regressions (requires `--baseline`). |
| `--strict-baseline` | off | Environment/protocol mismatch or a missing gated metric exits 2. |
| `--save-baseline <path>` | — | Copy the current `results.json` to `<path>`. |
| `--high-priority` | off | Temporarily raise process priority, recorded in the environment. |
| `--no-control` | off | Skip the start/end drift-control workload. |
| `--fail-on-error` | off | Any non-`unsupported` error fails the run. `--gate` implies it. |
| `--allow-errors` | off | Allow errors even with `--fail-on-error`. |

Exit codes: `0` success, `1` enforced gate regression or an enforced error, `2` usage/configuration error.

## Baseline workflow

```bash
# record a baseline on a quiet machine
dotnet $DLL --deep all --out artifacts/deep-base --save-baseline artifacts/deep-baseline.json

# after a change: report-only comparison
dotnet $DLL --deep all --baseline artifacts/deep-baseline.json --out artifacts/deep-current

# enforce a 10% regression threshold
dotnet $DLL --deep all --baseline artifacts/deep-baseline.json --gate-percent 10 --out artifacts/deep-current

# strict: also fail on environment/protocol mismatch or missing gated metrics
dotnet $DLL --deep all --baseline artifacts/deep-baseline.json --gate-percent 10 --strict-baseline
```

Only central, low-noise metrics are gated: latency p50 and allocation per call, the highest concurrency level's ops/s, compile medians up to 256 KB, and stable host/plugin call costs. Tail percentiles, GC/pause, retained/tracked memory, limits and soak trends are report-only.

Environment/protocol fingerprints include OS/architecture, processor count, runtime major.minor, GC mode, tiering/PGO/GC environment variables and the protocol options actually used. A mismatch makes gated entries incomparable instead of failing, unless `--strict-baseline` is set.

## Methodology and caveats

- One shared pass produces the `latency` and `memory` views; selecting both does not run the corpus twice.
- Corpus calls are timed individually with QPC timestamps. Sub-microsecond host cases are batched so that each batch lasts at least ~50 µs.
- Two full blocking compacting collections run before and after each measurement window. GC collected between calls inside the window is counted; the forced setup collections are outside it.
- Percentiles are exact nearest-rank values. `p99.9` is `null` below 1,000 samples; `p99` is flagged unreliable below 100.
- Slow workloads (for example `apps/state-reducer`, `apps/sudoku`) stop at `--latency-max-ms`; their actual `n` is reported and tail percentiles are marked unreliable rather than invented.
- `retainedBytesPerCall` is a short-window signed heap delta, not a leak verdict. `TrackedBytes` is cumulative engine accounting, not live memory.
- The soak leak flag is a screening signal: it requires a retained slope above `--soak-leak-kb-per-min` and `R² > 0.5`. Use `--soak-seconds 300` or more for a real leak investigation.
- CPU time is process-wide; multi-threaded scenarios report aggregate utilization and never claim per-thread CPU.
- The suite runs CoreCLR with the benchmark project's workstation-GC configuration. NativeAOT and Server GC are separate measurements (`bench/cross/aot-vs-jit.sh`, shell/GC environment variables).
- The cross corpus has two workloads (`advanced/intl-format`, `advanced/intl-collator-list`) that require an `Intl` global. When the host has no ICU/Intl, they are reported with severity `unsupported` and do not fail a normal gate run.
- `--allow-errors` is the escape hatch for a known unsupported workload in a gate run.

## JSON schema

`results.json` has schema `jaunt-deep/1`:

```text
schema, suite, label, startedAtUtc, commandLine, durationMs, dimensions,
environment, protocol, results { latency, memory, concurrency, compile, host, limits, checkpoints, soak },
metrics { "<dimension>.<case>.<metric>": { value, unit, direction, gate, n, status } },
comparison { ... }, errors, status, controlDriftPercent
```

Metric keys are stable. Renaming a workload or case creates a new metric key instead of failing an existing baseline entry.
