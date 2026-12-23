# Jaunt.Jit — Opt-In Tiered IL JIT Compiler

`Jaunt.Jit` is a dedicated, opt-in NuGet package that adds tiered native JIT compilation (`DynamicMethod` -> CLR IL -> RyuJIT x64/ARM64 machine code) on top of `Jaunt` for CoreCLR hosts that want maximum throughput on compute-, array-, and loop-heavy JavaScript.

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
                │     • 100% bytecode opcode coverage, never deoptimizes
                │     • Eliminates interpreter dispatch loop & Castclass overhead
                │     • Inline caches (OwnData, ProtoData, NotFound, ProtoGetter,
                │       AddTransition, ArrayLength, StringLength, StringProtoData, GlobalProp/Cell)
                │     • Zero-CLR-exception local unwind & throw propagation for try/catch/finally
                │     • Full OSR entry into hot loops
                │
                ├── Tier 2: OptimizingJitCompiler (driven by BytecodeAnalyzer)
                │     • Linear-time type inference & dominating entry-block constant propagation
                │     • Unboxed CLR int32 (GP registers) & double (XMM registers) locals
                │     • Proven overflow-free loop counters & exact Int32 overflow / -0 / NaN guards
                │     • Native integer `%` (enables RyuJIT magic-multiply for constant divisors)
                │     • Unboxed dense JsArray & JsTypedArray reads/writes (zero JsValue XOR)
                │     • Unboxed GetProp/SetProp ICs & inline Array.prototype.push fast append
                │     • Guarded native Math.* (1/2/3-arg) & String.prototype.charCodeAt intrinsics
                │     • Per-loop-header backward liveness analysis for zero-spurious-deopt OSR
                │     • Seamless deoptimization spill to interpreter + auto-demotion to Tier 1
                │
                └── Direct Unboxed Fast-Call & Self-Recursion (JsJitFastD0..D3, JsJitFastB1)
                      • Pure numeric functions & boolean predicates skip Frame push completely
                      • Self-recursive calls (e.g. fib(n-1)) emit direct native `call rel32`
                        with guarded monkey-patch fallback and exact MaxStackDepth / MaxInstructions checks
```

### Design Invariants Preserved

- **100% NativeAOT core**: `Jaunt` core only defines the tiny `IJsJitCompiler` interface and internal dispatch hooks; all `System.Reflection.Emit` code lives exclusively in `Jaunt.Jit`. Publishing `samples/Jaunt.AotHost` with `PublishAot=true` and `IlcTreatWarningsAsErrors=true` passes with zero warnings.
- **Immutable shared code & realm isolation**: `FunctionTemplate` and `ScriptTemplate` are never mutated. Compiled native code is stored in a `ConditionalWeakTable<FunctionTemplate, CompiledFunction>` inside `JsJitCompiler` and automatically collected when the `JsScript`/`JsModule` is GC'd. Inline caches (`Feedback.Ics`) remain strictly realm-private, so a single `JsJitCompiler` can safely serve many concurrent `JsEngine` and `JsPlugin` instances.
- **100% ECMA-262 fidelity**: exact `-0`, `NaN`, `Int32` overflow, monkey-patching guards on `Math.*` / `Array.prototype.push` / `String.prototype.charCodeAt` / self-recursive globals, `try/catch/finally` with exact stack traces, Proper Tail Calls, and all `JsLimits` (`MaxInstructions`, `Timeout`, `CancellationToken`, `Interrupt`, `MaxStackDepth`, `MaxTrackedBytes`).
- **Graceful fallback on AOT**: if `RequireJit` is `false` (default) on a runtime where `RuntimeFeature.IsDynamicCodeCompiled` is `false`, `JsJitCompiler` transparently falls back to the interpreter. Set `RequireJit = true` to fail fast with `PlatformNotSupportedException`.

## Configuration (`JsJitOptions`)

| Property | Default | Description |
| --- | --- | --- |
| `Mode` | `JsJitMode.Tiered` | `Tiered` (Tier 1 -> Tier 2), `Optimizing` (straight to Tier 2), `BaselineOnly` (Tier 1 only, never deopts), or `Eager` (compile on first call). |
| `CallThreshold` | `15` | Calls before compiling a function in `Tiered`/`Optimizing` mode. |
| `Tier2Threshold` | `80` | Calls before upgrading a Tier 1 function to Tier 2. |
| `LoopThreshold` | `256` | Backward loop iterations before triggering On-Stack Replacement (OSR). |
| `EnableOsr` | `true` | Enables mid-loop entry into compiled native code for single-call hot loops. |
| `EnableTier2` | `true` | Enables Tier 2 unboxed register-promoted compilation. |
| `EnableFastCalls` | `true` | Enables frameless unboxed numeric/predicate fast-calls and direct IL self-recursion. |
| `EnableIntrinsics` | `true` | Enables guarded `Math.*`, `Array.prototype.push`, and `String.prototype.charCodeAt` inlining. |
| `MaxDeoptimizations` | `4` | Deoptimizations on a realm `Feedback` before auto-demoting that function to Tier 1. |
| `MaxBytecodeLength` | `32768` | Maximum bytecode length eligible for JIT compilation. |
| `MaxRegisterCount` | `256` | Maximum register count eligible for JIT compilation. |
| `RequireJit` | `false` | Throw `PlatformNotSupportedException` if dynamic code compilation is unavailable. |
| `OnCompiled` | `null` | Optional telemetry callback (`JsJitCompilationEvent`) invoked after each compilation. |

## Telemetry & Lifecycle

- `jit.GetStatistics()` returns a `JsJitStatistics` snapshot (`CompiledFunctions`, `Tier1Compilations`, `Tier2Compilations`, `FastCallCompilations`, `OsrEntries`, `Deoptimizations`, `CacheHits`, `SkippedFunctions`, `TotalCompileTime`).
- `jit.Precompile(JsScript)` and `jit.Precompile(JsModule)` compile functions ahead of first execution.
- `jit.ClearCache()` releases all cached `DynamicMethod` delegates.

## Benchmarks (CoreCLR .NET 10, x64 Linux)

Run locally via:

```bash
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --jit
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --jit-cross
```

### QuickBench (`--jit`)

| Workload | Interpreter (µs) | `Jaunt.Jit` (µs) | Speedup |
| --- | ---: | ---: | ---: |
| `numeric-loop` | 2,130.28 | 299.70 | **7.11x** |
| `fib(20)` | 695.05 | 116.80 | **5.95x** |
| `arrays` | 2,027.93 | 1,240.64 | **1.63x** |
| `small-call` | 0.16 | 0.11 | **1.46x** |
| `objects` | 6,525.64 | 4,923.60 | **1.33x** |
| `json` | 254.28 | 234.41 | **1.08x** |
| `classes` | 3,449.54 | 3,283.75 | **1.05x** |
| `strings` | 624.79 | 613.06 | **1.02x** |
| **Geomean** | | | **1.88x** |

### Cross-Engine Corpus (`--jit-cross`, all 59 workloads, 59/59 bit-for-bit exact)

| Category | Workloads | Category Geomean Speedup | Highlights |
| --- | ---: | ---: | --- |
| `compute` | 15 | **2.05x** | `mandelbrot` 6.98x, `int-loop` 6.47x, `fib` 5.32x, `nqueens` 3.24x, `float-loop` 3.20x, `spectral-norm` 1.66x, `sieve` 1.53x, `levenshtein` 1.44x |
| `strings` | 5 | **1.30x** | `string-hash-codec` 1.89x, `unicode-text` 1.35x, `split-search` 1.23x |
| `collections` | 6 | **1.29x** | `typed-arrays` 1.79x, `date-json-math` 1.41x, `array-ops` 1.37x |
| `advanced` | 9 | **1.27x** | `temporal-basic` 2.49x, `iterator-helpers` 2.22x, `dynamic-code` 1.44x |
| `async` | 3 | **1.26x** | `async-await` 1.51x, `promise-chains` 1.26x |
| `functional` | 5 | **1.23x** | `control-flow` 1.60x, `exceptions` 1.27x, `higher-order` 1.24x |
| `apps` | 10 | **1.19x** | `template-markdown` 1.75x, `sudoku` 1.34x, `raytracer` 1.28x, `graph-algos` 1.24x |
| `objects` | 6 | **1.13x** | `classes-inheritance` 1.27x, `accessors-defprops` 1.24x, `alloc-shapes` 1.23x |
| **OVERALL** | **59** | **1.40x** | 59/59 bit-for-bit exact against interpreter |
