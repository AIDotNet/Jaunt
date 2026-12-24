# Jaunt.Jit — Opt-In Tiered IL JIT Compiler

`Jaunt.Jit` is a dedicated, opt-in NuGet package that adds tiered native JIT compilation (`DynamicMethod` -> CLR IL -> RyuJIT x64/ARM64 machine code) on top of `Jaunt` for CoreCLR hosts that want maximum throughput on compute-, array-, string-, and loop-heavy JavaScript.

Core `Jaunt` stays **100% NativeAOT-compatible** (zero `Reflection.Emit`, zero AOT/trim warnings) and pays zero runtime overhead when `JitCompiler` is not configured.

## Quick Start

```csharp
using Jaunt;
using Jaunt.Jit;

// Option 1: Convenience facade (uses shared JsJitCompiler.Default)
using var engine = JsJit.CreateEngine();
double r = engine.Evaluate("""
    function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); }
    fib(25);
    """).AsNumber();

// Option 2: Attach a shared JsJitCompiler to JsEngineOptions
var jit = new JsJitCompiler(new JsJitOptions
{
    Mode = JsJitMode.Tiered,
    CallThreshold = 4,
    Tier2Threshold = 16,
    LoopThreshold = 64,
    EnableOsr = true,
    EnableTier2 = true,
    EnableFastCalls = true,
    EnableIntrinsics = true,
});

var script = JsCompiler.CompileScript(source);
jit.Precompile(script); // optional: compile ahead of first call

using var e1 = new JsEngine(new JsEngineOptions { JitCompiler = jit });
using var e2 = new JsEngine(new JsEngineOptions { JitCompiler = jit });
```

Or use the extension method `new JsEngineOptions { Limits = ... }.WithJit(jit)`.

## Architecture

```text
JsCompiler ─▶ verified, immutable FunctionTemplate (shared across engines & threads)
                     │
                     ▼  ConditionalWeakTable<FunctionTemplate, CompiledFunction>
              JsJitCompiler (thread-safe, shareable, GC-collectible)
                ├── Tier 1: BaselineJitCompiler
                │     • Full bytecode coverage (excluding dynamic-scope eval/with), never deoptimizes
                │     • Eliminates interpreter dispatch loop & Castclass overhead
                │     • Inline caches (OwnData, ProtoData, NotFound, OwnGetter, ProtoGetter,
                │       AddTransition, KeyedOwnData, ArrayLength, StringLength, StringProtoData, GlobalProp/Cell)
                │     • Inline String GetElem, dense array append (a[a.length] = v), DelProp/DelElem,
                │       AddConst, ToStringOp, Eq/Ne, In, InstanceOf, and guarded Map/Set/Array/String/Math intrinsics
                │     • Zero-CLR-exception local unwind & throw propagation for try/catch/finally
                │     • Full OSR entry into hot loops
                │
                ├── Tier 2: OptimizingJitCompiler (driven by BytecodeAnalyzer)
                │     • CFG + backward liveness (with exceptional edges) + SSA-like Def-Use Register Web Splitting
                │       (isolates sequential scopes/temporaries sharing virtual registers)
                │     • Compiles functions with try/catch/finally and for..of handlers (keeping only handler-live
                │       webs boxed while promoting inner webs to CPU GP int32 / XMM double registers)
                │     • Single-definition web constant propagation across loops & native integer `%` (magic-multiply)
                │     • Proven overflow-free loop counters & wrapping 32-bit bitwise-truncated expression trees (`| 0`)
                │     • Overflow-aware Mul typing, BigInt/String taint analysis, unary `+` coercion, and
                │       truthiness/nullish read guards for zero spurious deoptimizations
                │     • Unboxed dense JsArray, JsTypedArray, KeyedOwnData, OwnGetter, String GetElem,
                │       DestructArray numeric unboxing, and DefineFieldK AddTransition
                │     • 46 guarded native intrinsics: 23 Math.* (1–4 args), String.fromCharCode/charAt/charCodeAt/
                │       codePointAt, Number.isFinite/isInteger/isNaN/isSafeInteger, Array.push/pop, Map.get/has/set/delete,
                │       Set.has/add/delete, and DataView.get/set Int32/Uint32/Float64 (big- & little-endian)
                │     • Live-only OSR unboxing & out-of-line per-PC live-only cold deopt stubs
                │
                ├── Direct Unboxed Fast-Call & Self-Recursion (JsJitFastD0..D4, JsJitFastB1..B2)
                │     • Pure numeric functions (0–4 args) & boolean predicates (1–2 args) skip Frame push completely
                │     • Unused-parameter tracking, guarded Math.* intrinsics, and direct native self-recursion
                │       with exact MaxStackDepth (> 512 supported) and MaxInstructions enforcement
                │
                └── Hoisted Single-Frame & Unboxed Array Callback Loops
                      • Array.from, forEach, map, filter, some, every, find/findIndex/findLast/findLastIndex,
                        reduce/reduceRight, and sort reuse a single hoisted Frame or unboxed JitFastEntry delegate
```

### Design Invariants Preserved

- **100% NativeAOT core**: `Jaunt` core only defines the tiny `IJsJitCompiler` interface and internal dispatch hooks; all `System.Reflection.Emit` code lives exclusively in `Jaunt.Jit`. Publishing `samples/Jaunt.AotHost` with `PublishAot=true` and `IlcTreatWarningsAsErrors=true` passes with zero warnings.
- **Immutable shared code & realm isolation**: `FunctionTemplate` and `ScriptTemplate` are never mutated. Compiled native code is stored in a `ConditionalWeakTable<FunctionTemplate, CompiledFunction>` inside `JsJitCompiler` and automatically collected when the `JsScript`/`JsModule` is GC'd. Inline caches (`Feedback.Ics`) remain strictly realm-private, so a single `JsJitCompiler` can safely serve many concurrent `JsEngine` and `JsPlugin` instances.
- **100% ECMA-262 fidelity**: exact `-0`, `NaN`, `Int32` overflow, monkey-patching guards on all 46 `Math.*` / `String.*` / `Number.is*` / `Array.*` / `Map.*` / `Set.*` / `DataView.*` intrinsics and self-recursive globals, `try/catch/finally` with exact stack traces, Proper Tail Calls, and all `JsLimits` (`MaxInstructions`, `Timeout`, `CancellationToken`, `Interrupt`, `MaxStackDepth`, `MaxTrackedBytes`).
- **Graceful fallback on AOT**: if `RequireJit` is `false` (default) on a runtime where `RuntimeFeature.IsDynamicCodeCompiled` is `false`, `JsJitCompiler` transparently falls back to the interpreter. Set `RequireJit = true` to fail fast with `PlatformNotSupportedException`.

## Configuration (`JsJitOptions`)

| Property | Default | Description |
| --- | --- | --- |
| `Mode` | `JsJitMode.Tiered` | `Tiered` (Tier 1 -> Tier 2), `Optimizing` (straight to Tier 2), `BaselineOnly` (Tier 1 only, never deopts), or `Eager` (compile on first call). |
| `CallThreshold` | `15` | Calls before compiling a function in `Tiered`/`Optimizing` mode. |
| `Tier2Threshold` | `80` | Calls before upgrading a Tier 1 function to Tier 2. |
| `LoopThreshold` | `256` | Backward loop iterations before triggering On-Stack Replacement (OSR). |
| `EnableOsr` | `true` | Enables mid-loop entry into compiled native code for single-call hot loops. |
| `EnableTier2` | `true` | Enables Tier 2 web-promoted optimizing compilation. |
| `EnableFastCalls` | `true` | Enables frameless unboxed numeric/predicate fast-calls (`D0..D4`, `B1..B2`) and direct IL self-recursion. |
| `EnableIntrinsics` | `true` | Enables guarded inlining of `Math.*`, `String.*`, `Number.is*`, `Array.push/pop`, `Map.*`, `Set.*`, and `DataView.*`. |
| `MaxDeoptimizations` | `4` | Deoptimizations on a realm `Feedback` before auto-demoting that function to Tier 1. |
| `MaxBytecodeLength` | `32768` | Maximum bytecode length eligible for JIT compilation. |
| `MaxRegisterCount` | `256` | Maximum register count eligible for JIT compilation. |
| `RequireJit` | `false` | Throw `PlatformNotSupportedException` if dynamic code compilation is unavailable. |
| `OnCompiled` | `null` | Optional telemetry callback (`JsJitCompilationEvent`) invoked after each compilation. |

## Telemetry & Lifecycle

- `jit.GetStatistics()` returns a `JsJitStatistics` snapshot (`CompiledFunctions`, `Tier1Compilations`, `Tier2Compilations`, `FastCallCompilations`, `OsrEntries`, `Deoptimizations`, `CacheHits`, `SkippedFunctions`, `TotalCompileTime`).
- `jit.Precompile(JsScript)` and `jit.Precompile(JsModule)` compile functions ahead of first execution.
- `jit.ClearCache()` releases all cached `DynamicMethod` delegates.

## Benchmarks (CoreCLR .NET 11, x64 Linux)

Run locally via:

```bash
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --jit
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --jit-cross
```

### QuickBench (`--jit`, 0 deoptimizations across all 8 workloads)

| Workload | Interpreter (µs) | `Jaunt.Jit` (µs) | Speedup |
| --- | ---: | ---: | ---: |
| `numeric-loop` | 2,130.86 | 298.55 | **7.14x** |
| `fib(20)` | 713.11 | 132.23 | **5.39x** |
| `arrays` | 1,377.18 | 795.25 | **1.73x** |
| `small-call` | 0.16 | 0.10 | **1.60x** |
| `objects` | 5,313.81 | 3,590.37 | **1.48x** |
| `strings` | 628.80 | 502.01 | **1.25x** |
| `classes` | 3,006.11 | 2,423.42 | **1.24x** |
| `json` | 215.55 | 192.11 | **1.12x** |
| **Geomean** | | | **2.02x** |

### Cross-Engine Corpus (`--jit-cross`, all 59 workloads, 59/59 bit-for-bit exact, 0 deoptimizations)

| Category | Workloads | Category Geomean Speedup | Highlights |
| --- | ---: | ---: | --- |
| `compute` | 15 | **2.78x – 2.98x** | `int-loop` 10.84x, `mandelbrot` 8.06x, `fib` 5.88x, `game-of-life` 4.05x, `nqueens` 4.03x, `float-loop` 3.23x, `spectral-norm` 2.95x, `sieve` 2.42x, `nbody` 2.39x, `fannkuch` 2.13x, `matmul` 2.05x, `levenshtein` 1.92x, `sha256` 1.62x |
| `strings` | 5 | **1.43x** | `string-hash-codec` 2.00x, `unicode-text` 1.73x, `split-search` 1.46x, `concat-build` 1.35x |
| `collections` | 6 | **1.35x – 1.48x** | `typed-arrays` 2.59x, `date-json-math` 1.72x, `array-ops` 1.42x, `map-set` 1.38x, `weakmap-symbol` 1.18x |
| `functional` | 5 | **1.27x – 1.28x** | `control-flow` 1.84x, `exceptions` 1.38x, `closures` 1.24x, `higher-order` 1.20x |
| `apps` | 10 | **1.20x – 1.27x** | `sudoku` 1.94x, `template-markdown` 1.83x, `graph-algos` 1.82x, `state-reducer` 1.39x, `raytracer` 1.31x, `event-emitter-lru` 1.23x |
| `objects` | 6 | **1.19x** | `classes-inheritance` 1.47x, `accessors-defprops` 1.37x, `alloc-shapes` 1.35x |
| `advanced` | 9 | **1.16x – 1.20x** | `temporal-basic` 2.62x, `json-roundtrip` 2.26x, `iterator-helpers` 1.53x, `proxy-reflect` 1.35x |
| `async` | 3 | **1.05x – 1.17x** | `event-loop-scheduler` 1.31x, `promise-chains` 1.17x |
| **OVERALL** | **59** | **1.52x – 1.59x** | 59/59 bit-for-bit exact against interpreter, 0 deoptimizations |
