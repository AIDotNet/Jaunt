# Benchmarks

Measured 2026-11-06 with `bench/Jaunt.Benchmarks` against **Jint 4.17.0** (stable NuGet release), using each
engine's optimized usage: Jint `PrepareScript`/`PrepareModule` and cached function handles, Jaunt compiled
`JsScript`/`JsModule` shared across engines. These are local measurements, not performance commitments.

## Environment

```text
BenchmarkDotNet v0.15.8, macOS Tahoe 26.6.2 (25G83) [Darwin 25.6.0]
Apple M5, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.401, runtime .NET 10.0.12, Arm64 RyuJIT (CoreCLR, tiered PGO default)
Job=ShortRun  IterationCount=3  LaunchCount=1  WarmupCount=3
```

The machine was a developer workstation with other processes running; `ShortRun` error bars are wide. Read
**ratios**, not absolute times. Reproduce with:

```bash
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --filter '*' --job short
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --quick     # in-process alternating harness
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --realm     # engine-creation cost per intrinsic group
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --compile   # compile phases (JAUNT_ALLOC=1 samples allocation types)
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --micro file.js fnA fnB   # per-function Jaunt vs Jint
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --run-loop arrays    # 8 s loop for dotnet-trace
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --deep all          # latency/memory/concurrency/compile/host/limits/soak
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --deep all --baseline artifacts/deep/results.json --gate-percent 10
```

## Deep performance suite

`--deep` complements the cross-engine, cold-start and BenchmarkDotNet numbers with Jaunt-only depth: per-invocation tail
latency (`latency`), allocation/GC/retained heap (`memory`), shared-script and FreshRealm plugin throughput scaling
(`concurrency`), generated-source compile scaling (`compile`), the host boundary matrix (`host`), timeout/cancellation
and checkpoint costs (`limits`), and a short soak/leak screen (`soak`). It reuses the 59-workload `bench/cross` corpus
and Node-derived `expected.json`; selecting `latency,memory` runs the corpus once for both views.

It writes `artifacts/deep/results.json` (schema `jaunt-deep/1`, with a flat metric map) and a generated
`artifacts/deep/report.md`. Results are local measurements, not performance commitments. Only central, low-noise metrics
are gated against a baseline (latency p50 and allocation/call, maximum concurrency ops/s, compile medians up to 256 KB,
stable host/plugin costs); tail percentiles, GC pauses, retained memory, limits and soak trends are report-only.
Environment/protocol mismatches make entries incomparable unless `--strict-baseline` is used.

Full option reference, methodology and the baseline workflow are in [`bench/deep/README.md`](../bench/deep/README.md).
The same results can be rendered as a self-contained HTML dashboard (light/dark, hover/focus tooltips and a table view
per chart) with `python bench/deep/render_charts.py artifacts/deep/results.json --out artifacts/deep-charts/dashboard.html`.
Startup stays in "Cold start and shared costs" below; NativeAOT vs CoreCLR hot paths stay in
"NativeAOT vs CoreCLR JIT" and `bench/cross/aot-vs-jit.sh`.

## Warm invocation (`WarmInvocation`)

One engine per framework, script loaded once; each operation calls the exported workload function.
Ratio < 1 means Jaunt is faster.

| Workload | Jint | Jaunt | Ratio | Jint alloc | Jaunt alloc |
| --- | ---: | ---: | ---: | ---: | ---: |
| fib (recursive calls) | 2,151 µs | 803 µs | **0.37** | 1.2 KB | 0.1 KB |
| numeric loop | 4,281 µs | 1,518 µs | **0.35** | 9.2 MB | 0.1 KB |
| classes (fields, private, inheritance) | 5,138 µs | 1,944 µs | **0.38** | 3.9 MB | 2.0 MB |
| objects (alloc + property access) | 8,280 µs | 3,613 µs | **0.44** | 11.1 MB | 6.6 MB |
| arrays (higher-order builtins) | 1,487 µs | 1,069 µs | **0.72** | 746 KB | 798 KB |
| strings | 397 µs | 301 µs | **0.76** | 685 KB | 625 KB |
| JSON stringify + parse | 125 µs | 100 µs | **0.80** | 178 KB | 255 KB |

## Host → JS scalar call (`ScalarCalls`)

Fixed-arity call of a cached JS function with two numbers, returning a number.

| | Mean | Ratio | Allocated |
| --- | ---: | ---: | ---: |
| Jint | 71.3 ns | 1.00 | 104 B |
| Jaunt | 39.9 ns | **0.56** | 120 B |

## Isolation (`Isolation`)

| | Mean | Allocated |
| --- | ---: | ---: |
| Jaunt new engine (FreshRealm) | 1,280 ns | 14.3 KB |
| Jint new engine | 671 ns | 9.5 KB |
| Jaunt plugin request (new engine + module instantiate + JSON in + call + JSON out) | 4,467 ns | 30.6 KB |
| Jint plugin request (same steps) | 5,679 ns | 40.5 KB |

## Reading the results

These are single `ShortRun` measurements of CoreCLR .NET 10 on one busy developer workstation; they describe these
workloads on this machine, not Jaunt's performance in general (research doc §3.5/§7: no fixed multiples, no
"necessarily faster"). NativeAOT start-up is measured in "Cold start and shared costs" below, NativeAOT hot-path throughput in
"NativeAOT vs CoreCLR JIT" (the AOT gate itself checks behaviour, not speed).

* In these runs the interpreter-bound workloads (calls, numeric loops, classes, objects) took 0.35–0.44× of Jint's
  time; the register VM keeps numbers unboxed in 16-byte values and JS→JS calls don't recurse on the CLR stack.
* The builtin-heavy workloads (arrays, strings, JSON) took 0.72–0.80× of Jint's time; time is dominated by builtin
  code rather than dispatch.
* Creating a bare `JsEngine` is the one measurement where Jaunt is slower than Jint (about 2× here). Note the two
  "new engine" figures in this document measure different things: `Isolation.JauntNewEngine` only constructs the
  engine (1,280 ns), while the quick harness and `EngineCreation` also evaluate `1` (which initializes the intrinsic
  groups a script touches). In the end-to-end plugin request — the workload FreshRealm exists for — Jaunt took
  0.79× of Jint's time in `Isolation` (BenchmarkDotNet) and 0.46× in the quick harness (alternating in-process loop,
  later code); the two harnesses differ in warm-up and GC accounting, so read each ratio within its own table.
* History: the first implementation took 224 µs to create an engine and 840 µs per plugin request; lazy
  intrinsics, realm-independent shapes, predicted builtin layouts and removing per-realm dictionaries brought
  that to the numbers above.

## Cold start and shared costs

Research doc §3.5: a "new engine" figure is not a cold start, and process-wide shared costs must not vanish from the
denominator. Measured 2026-11-07 on the same machine (load average 12–24 during these runs; medians).

Whole process, start to printed result (`samples/Jaunt.AotHost run <file>`; 20 runs each; the NativeAOT binary is
6.4 MB, osx-arm64, net10.0; CoreCLR is the same host as a framework-dependent `dotnet Jaunt.AotHost.dll`):

| Script | NativeAOT | CoreCLR (JIT) |
| --- | ---: | ---: |
| `1 + 1` | 7.9 ms | 98.5 ms |
| `classes` workload + `main(1)` | 11.7 ms | 192.8 ms |

Inside one CoreCLR process (`--cold 15`: 15 fresh child processes; each creates 50 engines that evaluate `1` and
then the `classes` workload):

| | Time | Allocated |
| --- | ---: | ---: |
| process start → `Main` | 42.9 ms | — |
| engine #1 (type loading, JIT, process-wide shared state) | 155.7 ms | 2,129 KB |
| engines #2…#50, mean | 9.4 ms | 2,050 KB |
| managed memory still held once every engine is disposed (process-wide shared state: realm-independent shapes, predicted builtin layouts, tables) | — | 197 KB |

So on CoreCLR the first engine in a process costs ~17× a later one, almost all of it JIT and type loading;
NativeAOT removes that (the whole native process finishes in under 12 ms). The process-wide state Jaunt shares
between engines is about 0.2 MB. Reproduce:

```bash
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --cold 15
dotnet publish samples/Jaunt.AotHost -f net10.0 -r osx-arm64 -c Release -o out && out/Jaunt.AotHost run file.js
```

## Other engines: Okojo and ClearScript/V8 (`EngineWarmInvocation`, `EngineHostCalls`, `EngineCreation`)

Research doc §1/§2/§4 names Okojo (managed register VM, the closest architecture) and ClearScript/V8 (native V8) as
required comparisons. `bench/Jaunt.Benchmarks/EngineComparison.cs` runs the same JS on all four engines, each used
the way its documentation recommends for repeated calls (compiled once, function handle cached):

* Jint **4.17.0** (stable), `PrepareScript`;
* Okojo **0.2.0-preview.2** (NuGet `Okojo.JavaScript.Embedding`; the snapshot the research reviewed; prerelease,
  .NET 10+), `realm.Execute` + `realm.Call`;
* ClearScript **7.5.1.1** (`Microsoft.ClearScript.V8` + native package; V8 JIT tiers enabled), `ScriptObject.InvokeAsFunction`.
  Host functions are measured both with the convenience binding (a delegate via `AddHostObject`) and with the
  FastProxy binding (`V8FastHostFunction`).

`--engines-check` verifies that all engines compute the same `main(1)` for every workload (they do). Measured
2026-11-07, same machine and job as above; the machine was loaded (load average 16.6 → 6.3 during the run), so
absolute times are inflated — **compare ratios** (engine time ÷ Jint time; < 1 is faster than Jint).

| Workload | Jaunt | Okojo | ClearScript V8 |
| --- | ---: | ---: | ---: |
| numeric loop | 0.42 | 0.49 | 0.12 |
| fib (recursive calls) | 0.40 | 0.31 | 0.02 |
| classes | 0.50 | 0.67 | 0.06 |
| objects | 0.37 | 0.63 | 0.009 |
| arrays | 0.74 | 1.16 | 0.13 |
| strings | 0.64 | 1.15 | 0.24 |
| JSON stringify + parse | 0.64 | 1.69 | 0.41 |

| JS → host calls (10,000 × `add(a, b)`) | Ratio to Jint | Managed allocation per run |
| --- | ---: | ---: |
| Jint (`Func<double,double,double>`) | 1.00 | 1.3 MB |
| Jaunt typed (`SetFunction((double a, double b) => …)`) | 0.28 | 120 B |
| Jaunt raw (`JsNativeFunction`) | 0.29 | 120 B |
| Okojo (`JsHostFunctionBody`) | 0.55 | 0 B |
| ClearScript V8, convenience (delegate host object) | 33.8 | 100.7 MB |
| ClearScript V8, FastProxy (`V8FastHostFunction`) | 0.97 | 297 B |

| Create an instance and evaluate `1` | Ratio to Jint | Managed allocation |
| --- | ---: | ---: |
| Jint | 1.00 | 9.5 KB |
| Jaunt | 2.6 | 15.1 KB |
| Okojo | 213 | 1,215 KB |
| ClearScript V8, new `V8ScriptEngine` (new isolate) | 515 | 9.5 KB (+ native) |
| ClearScript V8, engine from a shared `V8Runtime` | 303 | 5.9 KB (+ native) |

Retained memory per live instance (`--engines-memory 50`: 50 live instances, after full collections; ClearScript's
native V8 heap reported separately via `V8Runtime.GetHeapInfo().TotalHeapSize`; working-set deltas are noisy and
include code pages and allocator slack):

| Engine | Managed, empty | V8 heap, empty | Managed, `classes` loaded | V8 heap, `classes` loaded |
| --- | ---: | ---: | ---: | ---: |
| Jaunt | 22 KB | — | 53 KB | — |
| Jint 4.17.0 | 19 KB | — | 279 KB | — |
| Okojo 0.2.0-preview.2 | 1,373 KB | — | 1,608 KB | — |
| ClearScript V8 7.5.1.1 | 18 KB | 768 KB | 21 KB | 2,877 KB |

Reading: on these warm loops V8's optimizing JIT is 1.6× (JSON) to 41× (objects) faster than the fastest managed engine, at the cost of a native
isolate per engine (sub-millisecond to create, ~0.8–2.9 MB native heap each) and of a JS↔.NET boundary whose
convenience binding is expensive (FastProxy brings host calls to Jint's level). Among the managed engines, Jaunt and
Okojo are close on interpreter-bound code (Okojo ahead on recursive calls, Jaunt on object allocation and builtins);
Okojo creates its realm eagerly (≈1.2 MB per instance), Jaunt and Jint lazily. Reproduce:

```bash
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --engines-check
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --filter '*Engine*' --job short
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --engines-memory 50
```

## Quick harness after the feature-complete pass

`--quick` (warm-up ≥ 1.5 s, alternating in one process; **ratio = Jint time / Jaunt time, > 1 means Jaunt is
faster**), same machine, after adding BigInt, direct `eval`/`with`, async generators, the native RegExp engine and the
remaining ES2025 library, and after the follow-up performance pass described below. The machine had a background
process (`cloudd`) holding one core busy; ratios from the alternating harness are stable, absolute times are not.

| Workload | Jaunt µs/op | Jint µs/op | Ratio | Alloc Jaunt / Jint (KB/op) |
| --- | ---: | ---: | ---: | ---: |
| numeric loop | 1,426 | 3,895 | 2.73× | 0.1 / 9,231 |
| fib(20) | 792 | 2,122 | 2.68× | 0.1 / 1.2 |
| objects | 3,453 | 8,358 | 2.42× | 6,563 / 11,056 |
| arrays | 1,101 | 1,569 | 1.43× | 798 / 746 |
| strings | 264 | 399 | 1.51× | 625 / 685 |
| classes | 1,920 | 7,390 | 3.85× | 1,992 / 3,940 |
| JSON stringify + parse | 130 | 170 | 1.31× | 191 / 178 |
| scalar host→JS call | 0.07 | 0.16 | 2.18× | 0.1 / 0.3 |
| JS→host typed callbacks | 198 | 1,053 | 5.32× | 0.2 / 703 |
| compile 18 KB | 706 | 677 | 0.96× | 915 / 740 |
| new engine | 2.9 | 2.7 | 0.92× | 8.8 / 9.5 |
| plugin request (end to end) | 10.8 | 23.6 | 2.18× | 27.4 / 40.5 |

What changed in the performance pass (each verified against the full unit and test262 suites):

* **Engine creation** (0.64× → 0.92×, 13.2 KB → 8.8 KB, now allocating less than Jint): the register stack is
  allocated on first call instead of eagerly (4 KB), and the frame pool starts smaller.
* **Compilation** (0.85× → 0.96×, 1.93 MB → 0.92 MB per 18 KB): one Acornima parser is cached per thread and
  option set (its string pool and scope buffers survive between parses); analysis maps are pre-sized from node
  counts gathered during parsing; `ResolvedRef` became a struct; per-statement closures and boxed statement-list
  enumerators were removed; the verifier reuses its scratch buffers; the per-token native-stack probe was dropped
  (Acornima's own `StackGuard` raises `InsufficientExecutionStackException`, still reported as
  `NestingTooDeep` — covered by a test that compiles 13 nesting attacks on a 256 KB thread).
  Profiling showed about two thirds of compile CPU time is GC, so allocation volume is what drives compile speed.
* **Arrays**: an inline-cache kind for `array.length` (was always a slow-path lookup); an append fast path for
  `a[a.length] = v`; a direct path for `arr.push(v)` on plain arrays with a clean prototype chain; vectorized
  fill/copy when growing backing stores.

Remaining gaps: compile is still slightly slower than Jint's `PrepareScript` (Jaunt additionally does scope
analysis, register allocation and bytecode verification up front, and the AST allocated by the shared parser is now
the largest item), and creating a bare engine is at rough parity. A JS function call costs about 23 ns (JS→JS
or native→JS); that is the main cost left in callback-heavy builtins such as `map`/`filter`.

## Cross-engine pass driven by `design/08-performance-optimization.md` (2026-11-07)

Same machine and harness as `bench/cross` (Apple M4, .NET SDK 10.0.401, Workstation concurrent GC; MoeJS
v0.1.0-alpha.11 on Go 1.27.3; Jint 4.17.0), two rounds, best of both. **The relative geometric mean did not move
(MoeJS/Jaunt 0.974 → 0.976, Jint/Jaunt 2.58 → 2.59): Jaunt's own geometric mean got 2.3% faster, and so did MoeJS in the
same session (machine state).** The targeted workloads moved; the untouched ones scatter within ±4%, which is this
machine's run-to-run noise.

| Workload | Jaunt before | Jaunt after | Δ | MoeJS/Jaunt before → after | Jaunt alloc/call |
| --- | ---: | ---: | ---: | ---: | ---: |
| compute/matmul | 9.03 ms | 5.39 ms | −40% | 0.58 → 0.91 | −91% |
| functional/higher-order | 12.85 ms | 10.38 ms | −19% | 0.54 → 0.66 | −33% |
| apps/graph-algos | 23.3 ms | 20.4 ms | −12% | 0.71 → 0.80 | |
| compute/fib | 3.99 ms | 3.56 ms | −11% | 0.60 → 0.66 | |
| compute/sha256 | 2.91 ms | 2.63 ms | −10% | 0.94 → 1.03 | |
| compute/game-of-life / sieve | 28.4 / 16.8 ms | 26.4 / 15.7 ms | −7% / −6% | 1.01 → 1.14 / 0.86 → 0.93 | |
| compute/sort-compare | 14.65 ms | 13.74 ms | −6% | 0.66 → 0.69 | −22% |
| collections/array-ops | 3.98 ms | 3.82 ms | −4% | 0.67 → 0.68 | −27% |
| apps/state-reducer | 64.3 ms | 62.8 ms | −2% | 0.90 → 0.87 | −37% |

Isolated micro-workloads (appendix A of the design document; MoeJS/Jaunt > 1 means Jaunt is faster):

| Micro | Jaunt before | Jaunt after | MoeJS | MoeJS/Jaunt | Bytes/call before → after |
| --- | ---: | ---: | ---: | ---: | ---: |
| `c[i] += 0.5*b[i]` on Float64Array (115k) | 6.81 ms | 3.10 ms | 3.66 ms | 1.18 | 2.0 MB → 37 KB |
| Float64Array read (115k) | 1.52 ms | 1.10 ms | 0.91 ms | 0.83 | |
| `[...items, x]` ×1500 | 2.79 ms | 1.40 ms | 10.9 ms | 7.8 | 53 MB → 18 MB |
| `flatMap` over 10k objects ×3 | 6.26 ms | 3.64 ms | 3.30 ms | 0.91 | 10.9 MB → 6.7 MB |
| plain object, numeric keys (100k) | 6.91 ms | 4.27 ms | 3.25 ms | 0.76 | |
| plain object, string keys (100k) | 7.42 ms | 4.83 ms | 8.19 ms | 1.69 | |
| regex literal `.test` in a function (10k) | 1.71 ms | 1.48 ms | 1.24 ms | 0.84 | |
| JS→JS call (100k) | 23.5 ns | 21.7 ns | 19.2 ns | 0.89 | |
| builtin → JS callback (`forEach`, 100k) | 26.6 ns | 24.1 ns | 16.8 ns | 0.70 | |

What changed (every item verified against the unit tests, the unit tests with `JAUNT_POISON_REGISTERS=1`, the
full test262 run at the pinned revision — 100,167/100,169, the two known Apple ICU data differences — and the
NativeAOT gate):

* **Index keys stay numeric.** `ToPropertyKey` returns an array-index number unchanged (it has no observable conversion)
  and the opcode is in the hot loop; compound and logical assignment on `a[i]` therefore keep the element fast paths
  instead of converting the index to a string per access (the 2 MB/call of matmul).
* **Typed arrays** read and write their backing store directly for the eight number kinds (one bounds check for the
  whole view; length-tracking and out-of-bounds views, Float16 and BigInt views take the checked path).
* **Computed-key inline cache** for ordinary objects: a per-site (shape, key) → slot entry, backed by a Vm-wide
  direct-mapped (shape, key) cache for sites that cycle through many keys (objects used as maps).
* **Array literal spread** reserves room for the elements that follow (`[...a, x]` allocated 3× its size).
* **Sort** collects into one exactly sized buffer and merges through a reusable Vm scratch (no `List` + `ToArray` +
  temporary — four LOH allocations per 20k-element sort became one); a closure comparator is pushed and run directly.
* **Regexp literals** cache the compiled program at the evaluating site (no process-wide lock per evaluation).
* **Dense fast paths** in `flat`/`flatMap`, `lastIndexOf`, `copyWithin`, `toReversed`/`with`/`toSpliced`; callback
  builtins (`map`/`filter`/`forEach`/`some`/`every`/`find*`/`reduce*`/`flatMap`) call a plain closure without the
  per-element delegate and native-stack probe.
* **Calls:** registers are no longer cleared when a frame returns (the stack is cleared once when the root execution
  ends; a function's own-scope registers are initialized on entry, see `FunctionTemplate.InitUndefEnd`), and
  `Call`/`CallMethod` push the callee frame straight from the caller's register window. JS→JS call: 23.5 → 21.7 ns.

Remaining gap to MoeJS (fib, sort-compare, spectral-norm, higher-order, huffman-lz, crc-base64, levenshtein,
json-roundtrip, classes-inheritance; 1.3–1.5×): the per-call cost (~21 ns vs 16–19 ns) and dispatch density
(~5 ns per instruction). Stages B/C of `design/08` (frame setup folding, call-site IC, unchecked operand access
justified by the verifier, superinstructions, JSON output buffering) target these.

## Second cross-engine pass: inline caches for accessors and absences, string iteration (2026-11-07)

Same harness, two rounds, best of both; MoeJS measured the same as in the previous pass (geometric mean ×0.999),
so this time the relative numbers are comparable. **MoeJS/Jaunt geometric mean 0.976 → 1.013** (Jaunt now
slightly ahead overall; Jint/Jaunt 2.59 → 2.68). Jaunt alone: ×0.963. Fastest per workload: Jaunt 26, MoeJS 30, Jint 3.

| Workload | Jaunt before | Jaunt after | Δ | MoeJS/Jaunt before → after |
| --- | ---: | ---: | ---: | ---: |
| apps/huffman-lz | 24.4 ms | 14.7 ms | −40% | 0.69 → 1.17 |
| compute/crc-base64 | 14.9 ms | 10.9 ms | −27% | 0.68 → 0.93 |
| compute/spectral-norm | 7.95 ms | 5.84 ms | −27% | 0.73 → 0.98 |
| strings/unicode-text | 3.82 ms | 2.84 ms | −26% | 0.93 → 1.26 |
| compute/levenshtein | 6.74 ms | 5.24 ms | −22% | 0.70 → 0.90 |
| objects/alloc-shapes / classes-inheritance | 7.80 / 7.50 ms | 7.32 / 7.06 ms | −6% | 1.11 → 1.18 / 0.71 → 0.75 |
| advanced/json-roundtrip | 10.1 ms | 9.6 ms | −4% | 0.71 → 0.74 |

Per category (MoeJS/Jaunt): apps 0.92 → 0.97, compute 0.92 → 0.97, strings 1.06 → 1.14, objects 1.10 → 1.13,
collections 0.97 → 0.98, advanced 0.97 → 0.99, functional 1.17 → 1.16, async 0.83 → 0.82.

Found by aggregating the receivers and IC states of every `GetPropSlow` call (a temporary counter): the profiler
had shown `GetPropSlow` at 33% of spectral-norm, 26% of crc-base64 and 16% of levenshtein, but not why.

* **Accessor properties never entered the inline caches.** `u.length` on a typed array, `map.size`, every class
  getter and every `get` on a prototype did a full lookup (string hash, prototype walk) on each access, then called
  the getter. The getter slot is now cached like a data slot (`IcKind.OwnGetter`/`ProtoGetter`, guarded by the shape
  and the prototype epoch; the slot is re-read on every hit, so a redefined getter is seen). Typed-array `length`
  read: 28 → 12 ns.
* **A string receiver's methods missed in `GetProp`.** The `StringProtoData` cache kind was honoured by `CallMethod`
  only; `a.charCodeAt(i)` compiled through `GetProp` + `Call` took the slow path 64 million times per levenshtein run.
* **Absent properties were not cached.** `node.ch` on a tree whose leaves have `ch` and inner nodes do not walked
  the chain every time. `IcKind.NotFound` caches the absence for a receiver shape while the prototype epoch is
  unchanged (and every object on the chain is in shape mode).
* **Megamorphic sites stayed slow for good.** After eight shapes a site did a full lookup per access. A Vm-wide
  direct-mapped (shape, name) → lookup-result cache now sits behind megamorphic sites (own/prototype data, getters,
  absences); 4-shape polymorphic access: 23 ns.
* **`for (const c of str)`** walked the iterator protocol (a result object and two property reads per code point).
  With String.prototype[Symbol.iterator] and %StringIteratorPrototype%.next unmodified (the same pristine guard the
  array and Map paths use), the record yields code points directly. huffman-lz −31% from this alone.
* **RegExp objects** carry one reference to the shared, immutable compiled program (backends, group tables, source,
  flags, pre-parsed flag bits) instead of a copy of eleven fields and four flag scans per literal evaluation:
  regex-literal micro 1.48 → 1.27 ms, 420 → 340 bytes per evaluation (the rest is the match result).

Tried and reverted (no measurable gain): reading operands and registers in the interpreter loop without bounds
checks (justified by the verifier) — dispatch-dense workloads moved −3…+7%, within noise; the checks are
predicted and effectively free on this machine.

Verified: unit tests (plain and `JAUNT_POISON_REGISTERS=1`), 13 new `FastPathSemanticsTests` cases (getter
redefinition and prototype mutation, absence then addition on the prototype and on `Object.prototype`, a Proxy
on the chain, megamorphic sites with later redefinition, patched `String.prototype.charCodeAt`, string iteration
with surrogate pairs and patched `Symbol.iterator`/`next`), test262 100,167/100,169, NativeAOT gate unchanged.

## NativeAOT vs CoreCLR JIT: hot-path throughput (2026-11-07)

Every other table in this document runs Jaunt on CoreCLR with the JIT. This one runs the same host twice: `samples/Jaunt.AotHost
bench` as the published NativeAOT binary (`PublishAot=true`, 7.1 MB, osx-arm64) and as the framework-dependent
`dotnet Jaunt.AotHost.dll`, over the `bench/cross/workloads` corpus under the cross-engine protocol
(`bench/cross/dotnet/CrossProtocol.cs`: compile, cold call checked against Node, warm-up until the tiers settle, 7 samples of
~60 ms, wall and CPU time per call). Script: `bench/cross/aot-vs-jit.sh`; raw results `artifacts/cross/jaunt-{aot,jit}.jsonl`.

Environment: Apple M4 developer workstation (load average ~3; other builds ran on the machine during the first AOT pass, so
the AOT side is the best of two passes), .NET SDK 10.0.300; CoreCLR runtime **10.0.8**, ILCompiler/runtime pack **10.0.14**
for the native binary — the two sides therefore run slightly different BCL builds. The host sets
`InvariantGlobalization=true`, so `String.prototype.normalize` is a no-op for non-ASCII text on both sides
(`strings/unicode-text` is flagged `mismatch` against Node on both for that reason; its timings are still comparable between
AOT and JIT). Engine source as of this commit plus the uncommitted working tree of that day. 59 workloads.

| Geometric mean, AOT time / JIT time | |
| --- | ---: |
| warm per-call wall time | **1.08** |
| warm per-call CPU time | 1.09 |
| cold (new engine + load + first call) | **0.69** |
| bytes allocated per call | 1.00 |

Per category (warm): strings 1.04, compute 1.05, collections 1.07, async 1.08, apps 1.08, objects 1.12, advanced 1.13,
functional 1.14. 20 of 59 workloads were within ±3% either way; AOT was faster on 14 (best: compute/float-loop 0.94,
compute/matmul 0.96, strings/string-hash-codec 0.97, apps/huffman-lz 0.98).

Largest gaps:

| Workload | JIT | NativeAOT | AOT/JIT |
| --- | ---: | ---: | ---: |
| apps/state-reducer | 47.3 ms | 75.8 ms | 1.60 |
| advanced/iterator-helpers | 3.42 ms | 4.61 ms | 1.35 |
| objects/prototype-chain | 6.87 ms | 8.95 ms | 1.30 |
| advanced/dynamic-code | 1.81 ms | 2.28 ms | 1.26 |
| compute/sieve | 16.1 ms | 20.0 ms | 1.24 |
| async/event-loop-scheduler | 2.39 ms | 2.91 ms | 1.22 |
| compute/sort-compare | 13.9 ms | 16.7 ms | 1.21 |
| compute/fib | 3.05 ms | 3.45 ms | 1.13 |
| functional/control-flow | 4.37 ms | 4.80 ms | 1.10 |

Where the gap comes from (same host, `DOTNET_TieredPGO=0` and `DOTNET_TieredCompilation=0` on the CoreCLR side, workloads run
one per process; best of 5 samples):

| Workload | JIT | JIT, no PGO | JIT, no tiering | NativeAOT |
| --- | ---: | ---: | ---: | ---: |
| compute/fib | 2.77 ms | 3.17 ms | 3.23 ms | 3.34 ms |
| functional/control-flow | 4.07 ms | 4.57 ms | 4.76 ms | 4.75 ms |
| objects/prototype-chain | 6.23 ms | 7.11 ms | 7.39 ms | 9.00 ms |
| apps/state-reducer | 45.0 ms | 62.4 ms | 53.3 ms | 76.0 ms |
| compute/float-loop | 10.7 ms | 10.7 ms | 10.7 ms | 11.9 ms |

Reading: for the interpreter-dispatch workloads (`fib`, `control-flow`) the whole AOT gap is the JIT's dynamic PGO — with PGO
off, CoreCLR lands within 3% of the native binary; the JS→JS call path (`Op.Call` → `PushCallFrame`, sealed `JsClosure` and
`Frame`) contains no virtual call for either compiler to devirtualize. The workloads that stay slower under AOT even against
the PGO-less JIT are the ones that re-enter the interpreter from native code: callbacks from builtin loops, `Function.prototype
.call/apply`, bound functions, accessors, sort comparators. Isolated JS micro-workloads (300k operations each, same two hosts)
put the extra NativeAOT cost at about **12 ns per native→JS re-entry** and at most 2–4 ns for everything else:

| Operation | JIT | NativeAOT | Δ per op |
| --- | ---: | ---: | ---: |
| JS→JS call `f(s)` | 16.5 ns | 18.7 ns | +2.2 ns |
| `f.call(null, s)` (delegate → virtual `Call` → `CallClosure` → `Run` → `RunLoop`) | 31.6 ns | 44.3 ns | +12.7 ns |
| bound function `g(s)` (two virtual `Call`s, two stack probes, re-entry) | 30.7 ns | 42.2 ns | +11.5 ns |
| `arr.forEach(cb)` per callback (`CallClosureFast`, no virtual call, re-entry) | 20.7 ns | 32.6 ns | +11.9 ns |
| builtin call `Math.abs(i)` (`NativeFn` delegate, no re-entry) | 20.1 ns | 18.4 ns | −1.7 ns |
| property read, inline-cache hit through a 3-deep prototype chain | 9.6 ns | 10.4 ns | +0.8 ns |
| megamorphic property read (16 shapes; virtual `CanCacheNamed`, Vm-wide cache) | 25.1 ns | 28.7 ns | +3.7 ns |
| dictionary-mode property read (virtual `JsObject.Get` every time) | 20.3 ns | 20.4 ns | +0.1 ns |

So the virtual calls on the call path (`JsFunctionObject.Call`, six implementations; `JsObject.Get/Set/...`, seven
overriding classes each; the `NativeFn` delegate) are not what NativeAOT loses on — a polymorphic virtual call costs ~1.5 ns
there against ~0.8 ns on CoreCLR. The re-entry cost is in `Vm.RunLoop` itself: RyuJIT disassembly (`DOTNET_JitDisasm` on
CoreCLR, `--codegenopt:JitDisasm` on ILC) shows ILC's RunLoop at 28.7 KB with a 1,472-byte frame of which 1,240 bytes are
zeroed on every entry (store-pair loop), against 24.6 KB, a 624-byte frame and ~570 zeroed bytes (`dc zva`) at Tier1; ILC also
emits 142 write-barrier calls (44 of them byref struct copies of `JsValue`) against 78. Smaller items on the same path:
`Vm.Run`'s `[ThreadStatic]` round trip (4.2 ns vs 2.0 ns) and `TryEnsureSufficientExecutionStack` in `CallClosure` and
`JsBoundFunction.Call` (3.8 ns vs 1.8 ns), and the `Vm.PoisonRegisters` static read in every pushed frame, which the JIT folds
to a constant while ILC guards it with a class-initialization check (`Vm`'s static constructor reads an environment variable,
so it cannot be pre-initialized). Raising the gen0 budget (`DOTNET_GCgen0size`) changes nothing on the AOT side. Allocation is
identical throughout.

## Fourth cross-engine pass: Map/Set tables, JSON reviver, result arrays, GC guidance (2026-11-08)

Same harness, two rounds, best of both; MoeJS measured the same as in the previous pass (×1.001). **MoeJS/Jaunt
geometric mean 1.028 → 1.049**, Jint/Jaunt 2.72 → 2.77; Jaunt alone ×0.982. Fastest per workload: Jaunt 31, MoeJS 26,
Jint 2. Per category (MoeJS/Jaunt): collections 0.97 → 1.02, advanced 0.99 → 1.04, apps 1.00 → 1.03, the rest within ±0.02.

| Workload | Jaunt before | Jaunt after | Δ | MoeJS/Jaunt before → after |
| --- | ---: | ---: | ---: | ---: |
| apps/state-reducer | 61.1 ms | 49.3 ms | −19% | 0.91 → 1.12 |
| collections/map-set | 4.04 ms | 3.28 ms | −19% | 0.72 → 0.89 |
| advanced/json-roundtrip | 9.68 ms | 7.94 ms | −18% | 0.73 → 0.90 |
| strings/concat-build | 1.07 ms | 0.99 ms | −7% | 0.97 → 1.05 |
| objects/dynamic-props | 1.68 ms | 1.56 ms | −7% | 1.05 → 1.13 |
| compute/crc-base64 / apps/huffman-lz | 10.9 / 14.6 ms | 10.3 / 13.9 ms | −5% | 0.93 → 0.98 / 1.15 → 1.22 |
| functional/higher-order | 9.94 ms | 10.8 ms | +8% (see below) | 0.68 → 0.63 |

Sampling (`dotnet-trace`) of map-set, json-roundtrip and higher-order showed that none of them is bound where the
design expected: **GC pauses are 20–26% of wall time** (`--run-loop` pause counters: 2.06 s, 2.10 s and 1.57 s of 8 s),
with a gen2 collection on nearly every run, because an 8000-entry Map or Set and the doubling chain of a 10000-element
result array are large-object-heap allocations and the LOH budget triggers gen2. What changed (`design/08`, §11):

* **Map/Set tables** (`OrderedTable`): the `Dictionary<JsValue, int>` index is replaced by an inline chained hash index
  over the insertion-ordered slots (three `int` arrays), the hash is computed once per operation with number, string
  and object fast paths, and a Set stores no value array: ~70 → ~40 bytes per entry, fewer and smaller LOH arrays.
  Numbers and object identities go through a MurmurHash3 finalizer before bucketing (an integer-valued double differs
  from its neighbours only in its high bits; the first version without it was 6.6× slower on integer keys); strings
  keep the runtime's randomized ordinal hash, so attacker-chosen keys cannot be made to collide. String-key micro:
  4.38 → 2.78 ms (−37%, together with the concatenation change below); integer-key micro unchanged at ~20 ns per
  `has`/`get`, which is the method call, not the lookup.
* **JSON.parse with a reviver** (A4, the measured bottleneck of json-roundtrip; stringify was 14% of it): the per-property
  context object uses a shared one-slot shape instead of a fresh object plus a shape transition, keys of shape-mode
  objects come straight from the layout, the argument array is reused, and the source-text records keep an ordered
  list matched by a cursor instead of a `Dictionary` per object (a repeated key, detected from the property count,
  falls back to a search). json-roundtrip −16% in `--run-loop`. The design's chunked output buffer was not built:
  the serializer already reuses a thread-cached `StringBuilder`, and `Quote`/`Append` were under 5% of the samples.
* **filter / flat / flatMap results** (A5): elements are collected in the Vm's scratch buffer (shared with sort) and
  the result gets an exactly sized element store at the end, instead of growing from empty by doubling (about twice
  the final size allocated, every piece of a large result on the LOH). Only for a fresh intrinsic Array result; a
  species-created result may be observed by user code and is appended to as before. A/B in `--run-loop`, alternating
  builds three times each: 9.8–10.0 ms with the buffer vs 10.6–11.0 ms without (−7%). The cross-engine table above
  shows higher-order +8%: that workload is GC-bound and two consecutive `--run-loop` runs of the same build differed by
  30%, so its cross-engine figure is inside the noise; the controlled A/B is the number to trust.
* **String + integer** (`'k' + i`, `i + 'px'`): the digits are written straight into the result string in one
  allocation instead of formatting a digit string first (same text, `-0` prints "0").

**GC configuration (host-level, design §4.7).** These knobs belong to the host process (`runtimeconfig.json` or
`DOTNET_*` environment variables), not to the engine, and `bench/cross` keeps the defaults. Measured here with
`--run-loop` on the same build:

| Configuration | map-set | json-roundtrip | higher-order |
| --- | ---: | ---: | ---: |
| default (workstation, concurrent) | 3.26 ms, pause 1.94 s | 8.28 ms, pause 2.00 s | 9.45 ms, pause 1.53 s |
| `GCgen0size=0x4000000` (64 MB) | 2.44 ms (−25%) | 7.15 ms (−14%) | 11.0 ms (+17%) |
| `gcConcurrent=0` | 2.53 ms (−22%) | 7.28 ms (−12%) | 8.90 ms (−6%) |
| `GCLOHThreshold=0x100000` (1 MB) | 2.50 ms (−23%), gen2 491 → 1 | 7.88 ms (−5%) | 9.17 ms (−3%), gen2 507 → 0 |

Raising the LOH threshold to 1 MB removes almost every gen2 collection in allocation-heavy scripts without a
downside in these workloads; a larger gen0 helps short-lived object churn but hurts higher-order, so it is not a
general recommendation. These figures are from CoreCLR at that time; a later measurement under NativeAOT found no effect
from either setting (see "Seventh pass").

Verified: unit tests 578/578 plain and poisoned, 17 new `FastPathSemanticsTests` cases (Map/Set deletion and insertion
during iteration, compaction under a live iterator, −0/NaN keys, rope and mixed-type keys, clear during iteration, a
20000-entry table; reviver with duplicate keys, `context.source`, holder mutation, index-like key order, nested arrays;
string + integer edge cases; result collection with a user species, re-entrant filter/flatMap, a throwing callback,
70000-element results), test262 100,167/100,169 in both modes.

## Fifth pass: array destructuring, private fields, `**`; two negative results (2026-11-08)

Fresh baseline first, both engines on the same machine in the same hour (Apple M4, .NET SDK 10.0.300 / runtime 10.0.8,
MoeJS v0.1.0-alpha.11; the earlier passes' numbers in this file come from a different machine): **MoeJS/Jaunt geometric
mean 1.42** over 56 shared workloads, Jaunt ahead on all but compute/float-loop (0.98, bound by `Math.sin` itself) and
level on functional/higher-order (1.03). With no laggards left, this pass went after language constructs with a large
absolute cost, found with isolated micro-benchmarks (`--run-loop`, same build, alternating A/B); `dotnet-trace` sampling
is still dominated by the GC poll thread on this machine and was only used to point at the callback machinery.

| Change | Micro (µs/run, 8 s hot loop) | Cross-engine effect (JIT) |
| --- | ---: | --- |
| **Array patterns as one instruction.** `const [v, w] = x`, `for (const [k, v] of map)`: when every target is an elision or an identifier bound to a register or environment slot, CodeGen emits `Op.DestructArray src, dst, n` instead of GetIterator + n × IterNextOrUndef + IterClose (four rare-op dispatches and an `IteratorRecord`). The fast path reads the first n elements straight from a dense array whose iteration is pristine; a hole, paged storage or any other iterable takes the full protocol (an abrupt `next()` closes nothing, a normal end calls `return`). Script-level, `with`/`eval`-dynamic and import targets stay on the general path, as do const / function-name / TDZ-checked targets in assignment patterns, because those throw between two iterator steps. | destructure 3263 → 650 (the same loop reading `e[0], e[1]`: 632); destructure-decl 3115 → 712 | graph-algos −6% (NativeAOT −9%, 5.5 → 3.4 MB allocated per call), map-set −8%, astar-heap −8.5%, dynamic-props −13% |
| **Private fields in the dispatch loop.** `PrivateGet`/`PrivateSet` are main-switch cases whose common case (the object has the field) is a small out-of-line scan of `PrivateElements`; methods, accessors and the error cases keep the previous slow path. `PrivateDefine` is called from the main loop too. | class-base-fields 4152 → 3631 (−12.5%); class-new 4481 → 3965 | classes-inheritance −9.6% |
| **`**` number fast path.** `Op.Exp` in the main switch: two numbers go straight to `MathBuiltins.Pow` (`x ** 2` is `x * x`), everything else to the BigInt/ToNumeric path. | pow 10943 → 4769 (equivalent multiplications: 3876) | classes-inheritance uses `r ** 2`, so part of its −9.6% may be this. collections/bigint moved −19% in the same run, but its `**` are all BigInt and never reach this path, so that change is unexplained |

Jaunt alone: geometric mean ×0.986 over the 59 workloads; **MoeJS/Jaunt 1.418 → 1.438**. Everything not touched
is within ±3% (intl-format +3.8% is noise). Results of every workload still match Node.

**Measured and not adopted.**

* *Interpreter-driven callback builtins.* forEach/map/filter/some/every/find/findIndex/reduce were implemented as loops
  driven by the running `RunLoop` (a `Driver` frame whose return hook pushes the next callback frame), so a callback no
  longer re-entered the interpreter through `CallCallback → Run → RunGuarded → RunLoop`. Semantics matched Node on
  every edge case tried (mutating callbacks, early exit, species, bound/native/generator callbacks, throws, `error.stack`).
  It bought nothing: JIT cb-foreach 1345 µs vs 1320 µs for the builtin path (`Array.prototype.forEach.call`), cb-map
  1533 vs 1511; NativeAOT 1650 vs 1597 and 1786 vs 1788. The nested loop entry is not a cost on the current code (the
  earlier "+12 ns per native→JS re-entry under AOT" is not reproducible on this build), so the change was reverted.
* *Polymorphic inline caches:* a method call over three alternating classes costs 1.6 ns more than the monomorphic one
  (3111 vs 2965 µs for 90k calls); the Vm-wide megamorphic cache already covers it.
* *`instanceof`:* about 20 ns per check; 0.7% of classes-inheritance.
* *Math unary builtins:* the whole call (`GetGlobal Math`, `CallMethod`, delegate, `ToNumber`) is about 5 ns; float-loop
  is `Math.sin`. Hoisting `Math.sqrt` into a local saves only the 4 ns of `GetGlobal`.

Verified: unit tests 622/622 (one new Node-generated comparison covering array patterns over arrays, strings, Sets,
Maps, custom iterators with `return`, exhausted and throwing iterators, holes and prototype indices, defaults, swaps,
captured loop bindings, parameters, member targets, rest, generators, `eval`/`with`, queue-mode and sparse arrays;
private fields, methods, accessors, `#x in o`, frozen objects, proxies, missing fields; `**` edge cases), test262
100,167/100,169 (the two Apple ICU locale-data differences, nothing skipped), NativeAOT `verify` gate all PASS on
ILCompiler 10.0.14, and under NativeAOT 58/59 workloads match Node (strings/unicode-text is the known
InvariantGlobalization mismatch).

## Sixth pass: compile time (2026-11-08)

Before this pass Jaunt compiled the 59 workloads (64 KB) in 2.26 ms under NativeAOT, against 1.63 ms for both QuickJS 2026-06-04 and
MoeJS v0.1.0-alpha.11, on an Apple M4. More than half of that was the parser. This pass changes Jaunt's own stages and hooks; the
parser is untouched. A/B of the same harness, alternating builds, three rounds:

| Compile time, NativeAOT | Before | After | Δ |
| --- | ---: | ---: | ---: |
| 59 workloads, sum of medians | 2263 µs | 1894 µs | −16% |
| Allocation, same corpus | 2815 KB | 2505 KB | −11% |
| 12 KB script | 510 µs | 440 µs | −14% |
| 64 KB script | 3252 µs | 2758 µs | −15% |
| 256 KB script | 17756 µs | 14351 µs | −19% |
| 1 MB script | 76.5 ms | 77.7 ms | within its noise (68–93 ms) |

* **Analysis results on the AST nodes.** Resolved references, scopes and function records were three dictionaries keyed by node. They
  now ride on `Node.UserData`; a plain binding is stored as the `Binding` itself, with no allocation.
* **Fewer parser hook calls.** Nodes are no longer counted by type to size those dictionaries. The per-token budget hook is only
  installed for sources over 256 KB. Below that, nodes check the budget; a run of tokens without nodes (`[,,,`) lasted 9.4 ms at
  most, and a 15 MB one still stops at a 20 ms compile timeout.
* **Stack probe every 16 levels** in the analyzer and code generator instead of on every node.
* **The verifier walks the code once**, instead of a second time to find the last instruction.

The parser is now about 60% of compile time, and the remaining gap to QuickJS (about 16%) is mostly there. Verified: unit tests 628/628
plain and poisoned, test262 100,167/100,169, NativeAOT `verify` on net10.0.

## Seventh pass: slow operations against V8 jitless, and NativeAOT settings (2026-11-09)

Single-operation micro-benchmarks against `node --jitless` (V8 13.6) showed that property access, calls, `for-of` and destructuring
were already level or ahead, and that a few operations lagged. Times are per operation under NativeAOT on an Apple M4, with each
engine's empty loop subtracted:

| Operation | Before | After | V8 jitless |
| --- | ---: | ---: | ---: |
| `Object.assign({}, plain)` | 166 ns | 46 ns | 31 ns |
| `x instanceof F` | 21 ns | 11 ns | 8 ns |
| class with two constant-name fields | 95 ns | 69 ns | 31 ns |
| `new F(a, b)` | 45 ns | 41 ns | 20 ns |

Over the 59 workloads, three rounds alternating with the previous build on default settings, the geometric mean of wall time is
−2.5% and of allocation −2.9%. Ten workloads improved by more than 3%: `dynamic-code` −47%, `alloc-shapes` −25%,
`prototype-chain` −7.5%, `mini-interpreter` −6.3%, `classes-inheritance` −4.4% among them. The `dynamic-code` figure is a best case,
because that workload evaluates the same strings on every call; distinct strings gain nothing, and `new Function` does not use the
cache. `compute/nqueens` got 7.3% slower (0.90 to 0.96 ms) in these default-settings builds, though it does not use the changed
paths. The cause is not established.

Tried and reverted: moving `Dict` out of `JsObject` (saved 8 bytes, slowed `graph-algos` and `async-await`), growing slots by half and
reserving room in object spread (no stable gain), and moving `HomeObject` and `Module` out of closures (an extra allocation for every
method and module function). Making objects and environments smaller on its own hardly changed wall time.

**NativeAOT settings**, measured on the host, three rounds alternating:

| Setting | Effect |
| --- | --- |
| `OptimizationPreference=Speed` | wall −2.0%, 19 workloads better and 2 worse by more than 3%; compile −6%, first call +2%, 6.8 to 7.1 MB; `nqueens` 0.97 to 0.89 ms, `graph-algos` +3.8%, `event-loop-scheduler` +3.1% |
| `IlcInstructionSet=apple-m1` | within about ±2% on 8 workloads, except `closures` +4% |
| `[SkipLocalsInit]` on `RunLoop` | no stable gain |
| `DOTNET_gcConcurrent=0` | `higher-order` −9%, `map-set` −5%, others within about ±2% on 6 allocation-heavy workloads |
| `DOTNET_GCgen0size`, `DOTNET_GCgen0MaxBudget`, `DOTNET_GCLOHThreshold` | within about ±2% on those workloads |

`samples/Jaunt.AotHost` now publishes with `Speed`, so NativeAOT figures from here on are not directly comparable with earlier ones.

Verified: unit tests 629/629 plain and poisoned, one Node-generated comparison of 101 lines, test262 100,167/100,169, NativeAOT `verify`.

## Eighth pass: slow operations, and a static PGO experiment (2026-11-09)

Compared with the previous commit, both on `OptimizationPreference=Speed`, alternating under NativeAOT on an Apple M4. Times are per
operation with the empty loop subtracted, over three rounds:

| Operation | Before | After | V8 jitless |
| --- | ---: | ---: | ---: |
| `promise.then` | 150 ns | 74 ns | 44 ns |
| `/re/.test(s)` | 125 ns | 88 ns | 42 ns |
| `arguments.length` | 48 ns | 14 ns | 17 ns |
| rest parameter | 42 ns | 34 ns | 16 ns |
| array spread | 43 ns | 34 ns | 18 ns |
| object spread | 43 ns | 30 ns | 11 ns |
| `new F(a, b)` | 38 ns | 34 ns | 20 ns |
| class, no fields | 30 ns | 27 ns | 15 ns |
| class with two constant-name fields | 70 ns | 46 ns | 31 ns |
| derived class | 64 ns | 52 ns | 37 ns |
| closure creation | 50 ns | 30 ns | 29 ns |
| `typeof x === 'name'` | 5.3 ns | 2.5 ns | 1.5 ns |
| bitwise operators | 12.0 ns | 12.3 ns | 4.0 ns |

Most of the `promise.then` gain comes from the job queue, and only bursts of over 4096 queued jobs benefit from that, as this
micro-benchmark does. `async/promise-chains` is the more realistic figure.

Over the 59 workloads, three rounds, the geometric mean of wall time is −2.7%, of allocation −2.5% and of first call −5.0%; compile time
is unchanged and the binary size grew by 48 bytes. 17 workloads improved by more than 3% and none got worse by that much in this run:
`promise-chains` −26%, `crc-base64` −11%, `closures` −10%, `regex` −10%, `sha256` −10%, `string-hash-codec` −7%. `compute/nqueens` is
+1 to +3%. `apps/graph-algos` is unsettled: under +1% in that run, but +3.3% over seven rounds on its own, so a small regression is possible.
The `crc-base64` and `sha256` gains come from `ToInt32`, because those values leave the int32 range.

Tried and reverted, no gain on real workloads: immediate forms of bitwise operators and `BitNot` in the main loop (literals in loops are
already hoisted), a payload-only number store (`bitops` −7%, `mandelbrot` +6%), and rewriting `JsMod`.

**Static PGO is not adopted.** `dotnet-pgo` 10.0.14-servicing.26522.126 from the `dotnet10-transport` feed produced a profile that ILC
accepted through `--mibc`, with data reaching `RunLoop`. Trained and measured on the same workloads, excluding the two below, wall time was
−7.2% over 57 workloads, compile −14.6%, first call −9.9% and size +4.0%. However, that build reported `advanced/proxy-reflect` at about
10,000 times its real wall time, while CPU time and time measured from outside the process stayed normal, and it ran for 45 minutes on
input the normal build finished. `compute/nbody` was also bimodal. Neither fault was explained, and whether scripts can get wrong results
was not tested. Treat the gain as real but the build as untrustworthy until those are understood.

Verified on the merged result: unit tests 634/634 plain and poisoned, test262 100,167/100,169, NativeAOT `verify`, and a script of 49 cases
plus promise job order crossing the changed features that matched the previous build exactly and Node except for the wording of one error message.

## Ninth pass: integer paths and the regex engine (2026-11-09)

Compared with Jaunt 1.0.2, both on `OptimizationPreference=Speed`, alternating under NativeAOT on an Apple M4.

**Numbers.** `JsValue` has no int32 tag: every number is a double. Measured with a latency micro-benchmark, the cost was not the
arithmetic but moving each value between the integer and floating-point register files: about 30 cycles per step of a bitwise chain,
and 19 cycles for `i++` through integer registers against 7 through floating-point ones. Number handlers now load and store the payload
through floating-point registers, `ToInt32` decodes the bits with integer instructions and no branch on the sign, and loops test their
condition at the bottom. Bitwise operators went from 12.3 to 10.5 ns. The x64 effect was reasoned about, not measured.

**Regex.** Almost every pattern in the workloads ran on .NET's `System.Text.RegularExpressions`, which is an interpreter under
NativeAOT, with Jaunt's engine as the fallback. Jaunt's engine now skips start positions by literal prefix or first-character set,
uses an ASCII bitmap and vectorised search for class loops, makes a greedy loop atomic when what follows cannot start with a character
it accepts, moves the next start past a failed leading loop, and flattens nested repeats without captures. With that, every pattern it
can compile runs on it. The first version without the last three steps made `/\s+$/`, `/\w+@/` and `/\d+x/` quadratic, taking over
5 s on 1 MB of input where 1.0.2 took 1 ms; V8 is also quadratic on those. The final version is linear on all 30 probe rows, including
`/(\w+)@/` and `/(?<=x)x+y/`, which time out on 1.0.2. Catastrophic patterns such as `/(a+)+$/` still stop on Timeout, Interrupt and
MaxInstructions.

| Workload | Change, 7 rounds unless noted |
| --- | ---: |
| `strings/regex` | −24% |
| `apps/template-markdown` | −15% (3 rounds) |
| `compute/spectral-norm` | −15.5% |
| `compute/game-of-life` | −11% (3 rounds) |
| `compute/mandelbrot` | −10% (3 rounds) |
| `apps/graph-algos` | −8.7% (3 rounds) |
| `compute/int-loop` | −5% |
| `compute/nqueens` | −5% |
| `objects/prototype-chain` | +2 to +4.5% |
| `apps/raytracer` | +3.7% |
| `compute/fib` | +3.4% |

Over all 59 workloads in one 3-round run the geometric mean of wall time is −0.85%, with allocation down on the regex workloads.
`prototype-chain`, `raytracer` and `fib` got slower in builds that do not touch the paths they use: `fib` has no loops and still moved
+4% from adding eight handlers to `RunLoop`, and `prototype-chain` moved in a build with only the regex changes. A rebuild of unchanged
main matched 1.0.2 within 0.8%, so this is not machine drift. Machine-code layout is the likely cause, not established.

Still open: `/[xz]{2}/i` is about 48% slower than on .NET, which searches for both sets at once; and nested quantifiers with captures,
such as `(a+)+$`, remain exponential, as in V8, bounded by the limits.

Verified on the merged result: unit tests 636/636 plain and poisoned, test262 100,167/100,169, NativeAOT `verify`.

## Tenth pass: generators, for-in, and a call-path investigation (2026-11-10)

Against main at 0104abd, both on `OptimizationPreference=Speed`, three rounds over all 59 workloads: wall-time geometric mean −2.1%,
nothing slower by 3% or more. `functional/control-flow` −29% (allocation 3.43 → 0.22 MB), `functional/iterators-generators` −20%
(8.33 → 1.59 MB), `collections/weakmap-symbol` −14.5%.

| Operation | Before | After | V8 jitless |
| --- | ---: | ---: | ---: |
| `for-in` over 3 keys | 407 ns | 64 ns | |
| `for-of` over a 3-yield generator | 237 ns | 136 ns | 168 ns |
| spread of a generator | 243 ns | 150 ns | 156 ns |
| destructuring from a generator | 183 ns | 107 ns | 132 ns |
| `yield*` step | 66 ns | 43 ns | 63 ns |

`for-in` takes an ordinary object's enumerable string keys from a cache on its `Shape`, re-checking each key only if the object
changed shape, and falls back to the full walk when a prototype has enumerable keys. Generators under `for-of`, spread, destructuring
and `yield*` are stepped directly while `next` is the original builtin, guarded by a per-realm check of the generator shape and
prototype. `switch` and `try`/`finally` were measured and showed no gap.

Still slower than V8 jitless: creating a generator (37 against 18 ns, mostly the frame object), spreading a custom iterator class
(2.3×, one nested interpreter run per `next`), and `it.next()` called from script (1.15×).

**Call and construct paths.** After the ninth pass, call and construct micro-benchmarks looked 3–12% slower than in 1.0.2. Most of that
was the method: each version subtracted its own empty loop, and the empty loop itself became about 9% faster because `i++` now runs
through floating-point registers. Measured raw, `arguments.length` is −2.7%, `class new` +4%, `new F(a, b)` +2%. The machine code of the
call, construct and return paths in `RunLoop` is identical between the two versions apart from relocations, and shifting `RunLoop` by
32–96 bytes moved workloads ±3% in no consistent direction, so a layout explanation is not supported either. Copying property and array
reads through floating-point registers gave `prototype-chain` −2.6 to −3.1%, inside the noise, and was not kept. The remaining
`prototype-chain` difference of a few percent is unexplained. Single-operation figures in these reports now subtract the older version's
empty loop from both versions.

Verified: unit tests 637/637 plain and poisoned, test262 100,167/100,169, NativeAOT `verify`, and 56 cross-checks of `for-in` and
generator edge cases that match main exactly. They match Node except where a key is made non-enumerable during the loop, which the
specification leaves to the implementation.

## Eleventh pass: string building, builtin callbacks, nqueens (2026-11-10)

Three changes, built in parallel and measured merged against the tenth pass, three rounds over 59 workloads plus seven rounds on the
targets. Wall-time geometric mean −0.8% against the tenth pass, and −4.3% against 1.0.2 for everything since that release.

| Workload | Change, 7 rounds |
| --- | ---: |
| `strings/concat-build` | −12.6% |
| `compute/nqueens` | −5.8% |
| `apps/state-reducer` | −4.2% |
| `functional/higher-order` | −3.3% |
| `strings/regex` | −4.6% (3 rounds) |
| `apps/graph-algos` | −4.3% (3 rounds) |
| `functional/iterators-generators` | +0.4% |

`compute/matmul` read +6.3% in the 3-round run; it alternates between about 3.4 and 3.7 ms in unchanged builds as well, so it is
treated as noise. `closures` and `mandelbrot` read +3.0 to +3.1%, at the noise level.

**Strings.** Jaunt already had a rope for results of 256 characters or more, flattened once and iteratively. Template literals and `+`
chains that are strings from their first operand now convert their parts in source order and build the result in one allocation
of the exact size (`ToStrPart`/`StrConcat`, handled outside `RunLoop`). Results of 256 characters or more still concatenate pairwise, so
ropes and memory charges are unchanged. When a later operand can run code, earlier parts are converted first, and the
`MaxStringLength` RangeError is raised at the same point as before: with the limit at 1000, nine probes of throw position and side
effects match the previous build exactly, and 28 evaluation-order cases match both Node and the previous build. `join` of dense string
arrays sizes the result in one pass. Single operations: template literals −50 to −57%, `join` −51%. An append buffer for `s += x` helped
long loops by 21–44% but slowed `string-hash-codec` by 9–10% and was not kept.

**Builtin callbacks.** A callback from a builtin already cost less than a JS-to-JS call (12.5–15 ns against 19 ns). The gap was a fixed
cost per builtin call: `ArraySpeciesCreate` read `constructor` on every `map` or `slice`. It is now skipped while the array is ordinary
and `Array.prototype.constructor` is the original data property. `[].map(cb)` −29%, `map-3` −19%. Limits and stack depth inside long
`map`, `forEach` and spread loops are covered by new tests.

**nqueens.** A shorter `ToInt32` decode, checked against a BigInteger reference on 20 million random doubles, and number truthiness
tested on the integer bits. A dependent bitwise operation still costs about 18 cycles here (decode, encode, then store-to-load
forwarding), and removing that dependency made a model interpreter 2.5 times faster, so closing the gap to QuickJS (about 1.49 times
slower) likely needs an int32 representation rather than handler tuning.

Verified on the merged result: unit tests 649/649 plain and poisoned, test262 100,167/100,169, NativeAOT `verify`.

## Twelfth pass: reviving the 2026-11-08 experiments (2026-11-10)

Nine commits on the `perf3/fib` and `perf3/hof` branches never reached main. They were ported one by one onto main at 1e3b3f9, each
measured on its own, and kept only with a gain beyond noise.

| Original | Result | Measured, 5–7 rounds |
| --- | --- | --- |
| 506b161, lighter frame for call instructions | kept | `fib` −18.5%, `call-method` −22.6%, `call-mono` −17.6%, `sha256` −5.9%, `spectral-norm` −5.8%; `new-ctor2` +3.7% |
| 7ba2c88, no write barrier when a store keeps the reference | kept | `nbody` −9.4%, `fannkuch` −4.9%, `float-loop` −3.9%, `fib` −2.3% |
| ecfcb72, new frame in a callee-saved register | kept, borderline | `fib` −4.4%, `matmul` −3.6%, calls −3.5 to −3.9% |
| f8b5392, array-like index reads and plain array construction | kept, species part dropped (main had it) | `Array.from({length})` −19.5%, `higher-order` −3.2% |
| 86fb6b9 + b777130, push/pop without a prototype walk | kept | `array-push-pop` −6% |
| 7fd70e7, object literals in one step | reverted | literal of 4 numbers −18 to −26%, but of 3 references +9% |
| 6561f26, globals through a realm dictionary | reverted | `sieve` +4.9%, the rest flat |
| 7ef511c, objects 8 bytes smaller | skipped | measured on 2026-11-09 as slowing `graph-algos` and `async-await` |

Over all 59 workloads, three rounds against main: wall-time geometric mean −2.9%. `fib` −24.8%, `control-flow` −17.1%, `sha256` −9.3%.
Five workloads read 1.3–5.5% slower at three rounds and between −1.1% and +1.3% at seven.

Verified: unit tests 652/652 plain and poisoned, test262 100,167/100,169, NativeAOT `verify`, and 35 call-semantics cases (`this`,
`new.target`, derived constructors, bound functions, tail calls, proxies, push/pop on unusual arrays) that match main exactly.

## Thirteenth pass: C# 14 span arguments (2026-12-04)

The language version moved from 12 to 14 (the .NET 10 SDK's default) and the argument lists that were still arrays in
hot paths became `params ReadOnlySpan<T>` / span snapshots. C# 15 was evaluated first under the .NET 11 GA SDK and
not adopted: none of its features (collection expression arguments, union types, closed hierarchies, labeled jumps,
extension indexers) produced a stable speedup. A closed-hierarchy virtual-dispatch micro-benchmark was 5.28 ms open
vs 5.73 ms closed (9 alternating rounds, median); union types box value-type cases; and the engine's collection
expressions already allocate exact sizes.

| Change | Measurement |
| --- | --- |
| Compiler-internal `params ReadOnlySpan<int>/<Node?>` for decorator emission and loop-constant hoisting | 16 KB generated source: 1,192,072 → 1,181,896 B allocated per compile (−0.85%); wall time within run-to-run noise (6.00 ms baseline vs 5.91–6.11 ms after) |
| Span overloads for `JsEngine.Invoke(JsExport, ...)` / `JsExecution.Invoke(...)` on net10+ (`OverloadResolutionPriority`) | inline host calls no longer allocate the argument array; the array overloads remain for binary compatibility |
| `CollectionsMarshal.AsSpan` for already-materialized argument snapshots (`Reflect.apply`, `Reflect.construct`, list path of `Function.prototype.apply`, callback replacement in the general RegExp path) | `Reflect.apply` probe, 50,000 calls: 8.80 MB → 5.20 MB allocated per run (176 → 104 B/call, −41%); median time 3.97 → 3.77 ms in one run, not separated from machine noise |

The allocation figures are the reliable result; wall time on the developer machine varied by more than the expected
gain. Verified: unit tests 652/652 on net8.0, net10.0 and net11.0. NativeAOT publish was not repeated because the local
MSVC link step is unavailable; the AOT host still builds with the trimming/AOT analyzers enabled.

## MoeJS v0.1.1 comparison (2026-12-04)

MoeJS was updated from pseudo-version `9341716` (2026-11-09) to the tagged **v0.1.1** (2026-11-15, commit `b7f49c1`),
and the Go runner now builds and runs on Windows as well. The comparison used the shared cross protocol on a Windows 11
workstation (.NET 10.0.8 CoreCLR JIT, 16 logical cores, workstation GC; Go 1.25.4): 5 samples per workload, 40 ms target,
500 ms minimum warm-up, 2 s warm-up cap. One run, so treat small differences as noise; the machine was a developer
workstation. Warm time is the median of `main()` invocations; cold is new runtime + load + first call.

**MoeJS/Jaunt warm geomean 1.25×** over the 55 workloads both engines completed (Jaunt faster on 41, MoeJS on 14; median
ratio 1.16×). **MoeJS/Jaunt cold geomean 0.78×** (MoeJS faster on 33 of 55), because MoeJS shares one frozen intrinsic set
per process while Jaunt builds mutable intrinsics per engine.

| Category | Workloads | Warm geomean MoeJS/Jaunt | Cold geomean MoeJS/Jaunt |
| --- | ---: | ---: | ---: |
| async | 3 | 2.37 | 0.69 |
| collections | 6 | 1.62 | 0.53 |
| functional | 5 | 1.45 | 1.13 |
| strings | 5 | 1.34 | 0.88 |
| objects | 6 | 1.22 | 1.27 |
| advanced | 5 | 1.16 | 0.27 |
| apps | 10 | 1.13 | 0.72 |
| compute | 15 | 1.02 | 0.96 |

Largest Jaunt warm advantages: `collections/array-ops` 5.08×, `async/event-loop-scheduler` 3.78×,
`functional/iterators-generators` 2.29×, `functional/exceptions` 1.97×, `async/promise-chains` 1.92×. MoeJS was faster on
`advanced/dynamic-code` 0.72×, `compute/levenshtein` 0.80×, `compute/matmul` 0.80×, `compute/fannkuch` 0.81× and
`compute/sieve` 0.87×; compute is the closest category overall.

Not shared: Jaunt reports `advanced/intl-format` and `advanced/intl-collator-list` as errors on this host (Windows without
an `Intl` global); MoeJS reports `advanced/iterator-helpers`, `advanced/temporal-basic` and `advanced/intl-collator-list` as
errors. Every completed workload's result matched `expected.json`.

The generated dashboard is `artifacts/cross-charts/compare.html` (light/dark, tooltips, per-chart tables) with
`bench/cross/render_compare.py`; both remain local artifacts. This run is CoreCLR, not the NativeAOT comparison in the
README's performance chart, so the two are not directly comparable.

## Fourteenth pass: element kind, and where the remaining time goes (2026-12-04)

`JsObject` now carries a one-byte `ElementKind` (`Array`, `TypedArray`, none). The interpreter's `GetElem`/`SetElem`,
array-length IC, `arr.push`, array destructuring and array spread fast paths compare that field instead of repeatedly
testing `is JsArray` / `is JsTypedArray`. Typed-array `matmul` had spent 6.4% of sampled time in
`CastHelpers.IsInstanceOfClass`; the fast path targets exactly those tests.

Controlled run-loop A/B on the same build/machine (two runs each, medians shown as the pair):

| Workload | Before | After |
| --- | ---: | ---: |
| `compute/matmul` | 5.34 / 5.28 ms | **5.10 / 4.98 ms** |
| `compute/fannkuch` | 24.54 / 24.53 ms | **24.30 / 24.06 ms** |
| `compute/sieve` | 10.87 / 10.64 ms | 10.78 / 10.82 ms (noise) |
| `apps/sudoku` | 131.4 / 133.8 ms | 131.9 / 132.4 ms (noise) |
| `apps/state-reducer` | 71.2 / 72.2 ms | 70.4 / 71.4 ms (noise) |

A full cross run after the element-kind change read 2.2% faster than the previous build; a later run after all three
changes read 4.7% slower. The cross-run aggregate is dominated by workstation variance on this machine (even the MoeJS
ratio moved between 1.20 and 1.28 across runs of the same corpus), so the controlled A/B numbers above are the
evidence; do not read the full-run geomean as the effect of these changes. The comparison dashboard in
`artifacts/cross-charts` predates this pass; it was not regenerated.

Two follow-ups landed in the same pass:

- **Smaller arrays.** `JsArray`'s queue/page-mode state moved from a per-array field into the object's rare-state bag
  (`ObjectExtras`), so dense arrays no longer reserve 8 bytes for a mode they do not use. `apps/sudoku` allocation fell
  from **41.99 MB to 40.65 MB per call (−3.2%)**; `state-reducer` changed by about −0.3%, and workloads with few
  queue-mode arrays are effectively unchanged.
- **Fused compound-assignment key handling.** `obj[key] op= value` used to emit a nullish check, a throw block and a
  separate `ToPropertyKey`; it now emits one `ToPropertyKeyChk`. A focused typed-array `a[i] += i` loop improved from
  **133.9 to 128.6 µs/run (−3.9%)**. `matmul` contains the same pattern but its other costs and machine noise dominate
  the single-run difference.
- **Literal element stores.** `a[j] = false` / `a[i] = 0`-style assignments now use one `SetElemK` instruction carrying
  the constant and the result register instead of `LoadFalse`/`LoadInt` followed by `SetElem`. The opcode histogram
  showed 348M `LoadFalse` executions in an 8 s `compute/sieve` loop; run-loop readings were 11.4–12.8 ms before and
  11.4–12.0 ms after (five runs each, noisy workstation). The instruction removes one dispatch per inner-loop store;
  the GC/LOH cost of the 4.8 MB sieve array still dominates.
- **Hoisted array-index literals.** Loop-constant hoisting now also sees computed member indices such as `perm[0]`, so
  the literal index is loaded once before the loop instead of on every test/access. This targets `fannkuch`-style
  while loops; the disassembly shows `perm[0]` reusing a register instead of `LoadInt 0`, though wall-time readings on
  this machine remain too noisy to quantify separately.
- **Direct member bases.** When the base of a property/element access is a stable local register, code generation uses
  that register instead of copying it to a temporary. Assignment targets require a `const` base (a later RHS write
  cannot change the snapshot); reads also accept a non-`const` base when the computed key cannot mention it, and
  captured/eval/with/TDZ cases keep the old copy path. `fannkuch` disassembly loses the `Mov` before several
  `GetElem`/`SetElem` instructions; three run-loop readings were 23.2 ms against 27.6–31.4 ms for the immediately
  preceding build in the same session. The deterministic part is the removed bytecode; the wall-time gap is larger
  than the usual noise but still from a loaded workstation.

### Where the time goes now

Profiles (`dotnet-trace` sampled thread time, `--run-loop`; `--alloc-run <file> [function] [seconds]` samples
`GCAllocationTick` types):

- **`apps/state-reducer`**: 79% of samples in `Thread.PollGC`, 8.6% `RunLoop`, 5.6% `ArrayBuiltins.Iterate`;
  allocations are **93.2% `JsValue[]`**. This workload is GC-bound: immutable updates allocate new result arrays.
- **`apps/sudoku`**: 96% in `Thread.PollGC`; allocations are **59.9% `JsValue[]` + 35.1% `JsArray`** plus 3.3%
  `IteratorRecord`. The recursion creates very many small option arrays; both the array object and its element store
  are separate allocations.
- **`compute/fannkuch`**: 98% of samples in `RunLoop`, no GC. This is the pure interpreter-dispatch case (array reads,
  writes, index arithmetic, shifts); allocation work cannot help.
- **`compute/sieve`**: 91% `RunLoop`, 5.3% in `Array.prototype.fill`; `new Array(300001).fill(true)` creates a
  ~4.8 MB large-object array, so a gen2 collection occurs on nearly every run. The main loop is array read/write bound.
- **`compute/matmul`**: 87% `RunLoop`; typed-array accesses and the element kind tests above.

### Suggested next steps, in value order

1. **Small-array allocation** (sudoku/state-reducer): the dominant cost is two allocations per small array
   (`JsArray` + `JsValue[]`). An inline 4–8 element store or a single-allocation small-array representation is the
   highest-leverage change for the slowest workloads, but it touches the interpreter's element fast paths and needs a
   careful A/B. Moving the rare `JsArray._queue` into `ObjectExtras` (8 bytes per array) is the cheap first experiment.
2. **Large-array/LOH policy** (sieve): page-mode storage for large `new Array(n)` results, or an exact-size fill path
   that does not create a large contiguous object, could remove the per-run gen2 pause. A host `GCLOHThreshold` change
   is possible but applies to both engines and is not an engine fix.
3. **Interpreter dispatch for compute** (fannkuch/sieve): gather an opcode histogram (temporary counters or a sampling
   profile with IL offsets) and try superinstructions for the hottest sequences. Past passes already fused compare+jump;
   the remaining structural gap is the absence of an int32 representation, which is a large, risky change.
4. **Array `for-of` iterator record** (sudoku/all array loops): `IteratorRecord` is allocated even when the array
   fast path is used. A register-pair/array-index fast loop would remove the object and the `Close` machinery for
   pristine dense arrays.
5. **Compile/eval** (`advanced/dynamic-code` still 0.72× vs MoeJS): profile compile versus eval cache hit rates before
   changing the compiler; the parser is already the dominant compile cost.
6. **Cold start** is architectural: MoeJS shares a frozen intrinsic set per process, while Jaunt builds mutable
   intrinsics per engine. Beating it would require shared immutable intrinsics with per-realm copy-on-write, not a
   local optimization.

These changes are in the working tree and pass the full unit suite (652/652) on net8.0, net10.0 and net11.0.
