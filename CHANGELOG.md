# Changelog

Jaunt follows [Semantic Versioning](https://semver.org/) from 1.0.0. See "Versioning" in the [README](README.md) for what
counts as public API.

## 1.0.8 (2026-12-24)

### Added

- **Expanded `Jaunt.Jit` Tier 2 & Fast-Call coverage**:
  - **SSA-like Def-Use Register Web Splitting** (`BytecodeAnalyzer`): splits reused virtual registers across sequential
    scopes, loop variables, and temporaries into disjoint webs with exact CFG + exceptional-edge backward liveness.
  - **Tier 2 compilation for `try/catch/finally` and `for..of` functions**: functions with exception handler tables now
    compile in Tier 2 using zero-CLR-exception local unwind while keeping inner numeric webs unboxed in GP/XMM registers.
  - **Expanded unboxed Fast-Calls (`JsJitFastD0..D4`, `JsJitFastB1..B2`)**: added 4-arg numeric fast-calls, 2-arg boolean
    predicates, unused-parameter masks, and guarded `Math.*` intrinsic calls inside frameless fast-call methods.
  - **46 guarded builtin intrinsics across Tier 1 & Tier 2**: added guarded native fast paths (with full monkey-patching
    checks) for `Math.sign`/`cbrt`/`tan`/`log10`/`log2`/`hypot` and 4-arg `Math.min`/`max`, `String.fromCharCode`,
    `String.prototype.charAt`/`codePointAt`, `Number.isFinite`/`isInteger`/`isNaN`/`isSafeInteger`, `Array.prototype.pop`,
    `Map.prototype.get`/`has`/`set`/`delete`, `Set.prototype.has`/`add`/`delete`, and `DataView.prototype.getInt32`/
    `getUint32`/`getFloat64`/`setInt32`/`setUint32`/`setFloat64` (big- and little-endian).
  - **Hoisted single-frame JIT Array higher-order loops**: extended `Array.from`, `forEach`, `map`, `filter`, `some`,
    `every`, `find`/`findIndex`/`findLast`/`findLastIndex`, `reduce`/`reduceRight`, and `Array.prototype.sort` to reuse
    a single hoisted `Frame` across general object/string/closure `JsJitEntry` callbacks in addition to unboxed fast-calls.

### Performance

- **Zero-deoptimization Tier 2 type & taint analysis (`BytecodeAnalyzer` / `OptimizingJitCompiler`)**:
  - Single-definition web constant propagation anywhere in the CFG (including inside loops), unlocking `UShr` (`>>> k`)
    `Int32` promotion, immediate shift masks, and RyuJIT magic-multiply integer `%`.
  - Wrapping 32-bit `Int32` arithmetic (`WebOnlyBitwiseTruncated`) for acyclic expression trees feeding bitwise
    truncation (`(a + b) | 0`), plus overflow-aware `Op.Mul` typing for large multipliers and loop-carried 32-bit PRNG/hash
    states (`x * 1103515245`, `h * 31 | 0`).
  - `BigInt` call/operator taint propagation, backward string-concatenation flow tracking, unary `+` (`Op.Plus`)
    inline boolean/number coercion, dictionary-key relational guards, and `Op.DestructArray` numeric target unboxing,
    eliminating spurious deoptimizations across **all 67 QuickBench + CrossBench workloads (`Deopt = 0`)**.
- **Tier 1, Tier 2, and VM dispatch hot paths**:
  - Inline overlapping-window `JitCallClosure` / `JitCallClosureNoThrow` / `JitNew` / `JitSuperCall` /
    `JitCallCachedGetter` now accelerate Tier 1 functions as well as Tier 2 with inline upgrade at `Tier2Threshold`.
  - Added `IcKind.KeyedOwnData`, `IcKind.OwnGetter`, inline String `GetElem` (`str[i]`), dense array exact-length append
    (`a[a.length] = v`), `DefineFieldK` `AddTransition`, and direct `DelProp`/`DelElem`/`AddConst`/`ToStringOp`/`Eq`/`Ne`/
    `In`/`InstanceOf` emission in Tier 1 and Tier 2; skipped `HasDynamicScope` (`eval`/`with`) wrappers from JIT.
  - Cross-engine 59-workload JIT geomean speedup improved to **1.52x–1.59x** (**compute 2.78x–2.98x**: `int-loop`
    **10.84x**, `mandelbrot` **8.06x**, `fib` **5.88x**, `game-of-life` **4.05x**, `nqueens` **4.03x**, `float-loop`
    **3.23x**, `spectral-norm` **2.95x**, `sieve` **2.42x**, `nbody` **2.39x**, `fannkuch` **2.13x**; `typed-arrays`
    **2.59x**, `string-hash-codec` **2.00x**, `sudoku` **1.94x**) and QuickBench geomean reached **2.02x** with 0 deopts.

### Fixed

- Recursive unboxed `FastCall` functions now enforce `JsLimits.MaxStackDepth` values above `512` accurately by computing
  the remaining budget from `_spLimit - Sp` with periodic native stack probes instead of clamping at `512`.
- Moved the conditional C# 15 `<LangVersion>` upgrade from `Directory.Build.props` to `Directory.Build.targets` (after
  `Sdk.props` defines `$(NETCoreSdkVersion)`), fixing `MSB4184` when building with the .NET 10 SDK.
- Switched the `osx-arm64` CI verification matrix runner from the legacy `macos-15` pool to `macos-latest` (macOS ARM64)
  to avoid hosted runner acquisition timeouts during release builds.

## 1.0.7 (2026-12-23)

### Breaking changes

- Minimum target framework is now .NET 10. `Jaunt` and `Jaunt.Jit` ship `net10.0` and `net11.0` assets; .NET 8 assets
  were removed. `Jaunt.Generators` remains `netstandard2.0` so the bundled analyzer works in every SDK/IDE host.

### Added

- **Bulk binary & TypedArray host transfer APIs**:
  - `JsTypeInfo.Bytes` (`byte[]` ↔ `Uint8Array`), `JsTypeInfo.Float64Array` (`double[]` ↔ `Float64Array`),
    `JsTypeInfo.Int32Array` (`int[]` ↔ `Int32Array`), and `JsTypeInfo.Single` (`float`).
  - Zero-intermediate-allocation `JsExecution` span APIs: `FromBytes`, `FromFloat64Array`, `FromInt32Array`, `ToBytes`,
    `ToFloat64Array`, `ToInt32Array`, `CopyBytes`, and `CopyFloat64Array`.
  - `Jaunt.Generators` (`[JsSerializable]`) now maps `byte[]` to `JsTypeInfo.Bytes` and `float` to `JsTypeInfo.Single`.
- **C# 15 language support on .NET 11 SDK**: `Directory.Build.props` enables `<LangVersion>15.0</LangVersion>` when
  building with .NET 11 SDK (retaining C# 14 compatibility on .NET 10 SDK) and adopts C# 15 collection expression
  arguments (`[with(capacity: ...)]`, `[with(capacity: ..., comparer: ...)]`).
- **Complex enterprise large-data transfer benchmark** (`--biz` / `--biz --jit` in `BusinessDataBench.cs`): e-commerce
  batch settlement DTO pipeline (2,000 orders / 10,000 lines), ~940 KB UTF-8 JSON telemetry ETL, and 100K-element
  time-series analytics (`JsArray` vs bulk `TypedArray`).
- JSON/JSON5/JSONL and DocNode root input conveniences, keeping ordinary JavaScript blocks and statements unchanged.
- Opt-in TypeScript syntax erasure via `JsCompileOptions.EnableTypeScript` (compilation support only; no type checking).
- Experimental `WebAssembly` subset (module validation/instantiation, memory, tables, globals, and integer functions).
- `IJsDynamicModuleResolver` for host-driven asynchronous dynamic `import()` resolution.
- `JsLimits.CatchableStackOverflow` to surface bytecode depth exhaustion as a catchable JavaScript `RangeError`.
- `JsCompileOptions.EnableDecorators` can disable stage-3 decorator parsing; decorators remain enabled by default.

### Performance

- **Large-data DTO marshaling (`JsTypeInfo` / `JsConversionContext`)**:
  - Value-type `PathSegment[]` stack eliminates per-property and per-element string allocations (`"." + name`, `"[" + i + "]"`)
    on the success path.
  - `JsObjectTypeInfoBuilder<T>.Built` caches the final shared `Shape` for one-shot object construction on `Write` and
    uses a re-entrant monomorphic `ShapeReadCache` for O(1) slot reads on `Read`.
  - `List<T>` / `T[]` descriptors write and read directly against `JsArray` backing storage via `CollectionsMarshal` and
    `JsArray.TakingItems` with zero-delegate specialized fast paths for `double`, `int`, and `string` arrays/lists.
  - On the 2,000-order / 10,000-line DTO settlement benchmark: `FromObject` improved **3.3x–3.6x** (32.67 → 9.03–9.92 ms,
    −65% alloc), `ToObject` improved **5.55x** (8.05 → 1.45 ms, −83% alloc), `JsArray` 100K numeric marshal improved
    **10.5x** (12.50 → 1.19 ms, −83% alloc), and bulk `TypedArray` transfer runs at **0.48 ms in / 0.09 ms out (0 KB alloc)**.
- **Direct UTF-8 JSON channel (`JsonUtf8`)**:
  - `JsExecution.ParseJson(ReadOnlySpan<byte>)` parses UTF-8 directly without intermediate UTF-16 transcoding, using
    SIMD `SearchValues<byte>`, predictive `(depth, key-prefix)` zero-resize object layouts, 128-entry UTF-8 key caching,
    15-digit integer parsing, and `Utf8Parser` floats (**−25% latency, −44% allocation** on 940 KB telemetry JSON).
  - `JsExecution.ToJsonUtf8` and `JsExecution.WriteJson(JsValue, IBufferWriter<byte>)` serialize directly to UTF-8 via a
    pooled 8 KB staging buffer and `NumberFormatting.FormatFiniteUtf8`, cutting `WriteJson` allocation by **99.8%**
    (118.1 → 0.2 KB).
- **Bytecode compiler, interpreter, and NativeAOT**:
  - Non-derived, non-arrow, non-generator functions referencing `this` ≥ 2 times cache `this` in a dedicated register
    at prologue (cutting 20%–36% of bytecode dispatches in `this`-heavy methods and constructors).
  - New fused `Op.NewObjectLiteral` instruction constructs 1–8 property static data literals directly at their cached
    final `Shape` in one opcode (including direct unboxed stores in Tier 2 JIT). `objects` improved **−17%** in
    interpreter (6719 → 5582 µs, 6.02x vs Jint) and **−20%** in JIT (4931 → 3936 µs).
  - `Op.IterNext` supports paged arrays (`TryGetElement`) in both interpreter and JIT; `Op.TailCall` reuses frames in
    place on same-realm ≤4-arg calls; `PushConstructFrame` emits lightweight `FrameFlags.Construct` frames with an
    inline `Return:` fast path and cached `ConstructRootShape` on `Feedback`.
- **`Jaunt.Jit` runtime breakthroughs**:
  - Direct JIT dispatch for shallow non-self `JitTailCall`, `JitCallCachedGetter`, `JitSuperCall`, and `JitRunFieldInit`
    (deep/self strict PTC still delegates to O(1)-stack interpreter). `classes` under JIT improved **−27%** (3294 → 2400 µs).
  - Hoisted unboxed `JitFastEntry` tight loops in `Array.prototype.map`/`filter`/`reduce`/`some`/`every`/`forEach`
    (`TryRunJitArrayIterate` / `TryRunJitArrayReduce`). `arrays` under JIT improved **−39%** (1271 → 780 µs); overall
    JIT geomean reached **2.01x** over the optimized interpreter with 0 deopts.
- **Realm cold start & memory**:
  - Registered `DataView.prototype.get*/set*` (22 methods), `TypedArray` `keys`/`entries`, and `Date.prototype.get*/set*`
    (~35 methods, using `stackalloc` in setters) lazily. `+ Date` realm setup dropped **−75% memory / −37% time**
    (7.2 → 1.8 KB, 3.66 → 2.29 µs) and `+ TypedArray` dropped **−17% memory / −12% time** (35.9 → 29.9 KB).

### Fixed

- Large `Number.prototype.toString(radix)` values at or above `2^64` now format correctly.
- Dynamic import host completions now wake the async execution pump, honor cancellation, and propagate engine limits
  instead of turning them into catchable `TypeError`s.
- `JsException.FromThrownValue` describes thrown values without running user getters/traps; empty constructor names
  fall back to `Error`.

### Quality

- Verified with 763/763 `Jaunt.Tests` on `net10.0` (including 763/763 under `JAUNT_POISON_REGISTERS=1`), 27/27
  `Jaunt.Jit.Tests`, and zero warnings from `samples/Jaunt.AotHost` under `IlcTreatWarningsAsErrors=true`.

## 1.0.6 (2026-12-23)

Adds the opt-in `Jaunt.Jit` tiered IL JIT compiler package and delivers major non-JIT interpreter and NativeAOT
performance improvements. `Jaunt` remains 100% NativeAOT-compatible with zero runtime or trim overhead when JIT is not
enabled.

### Added

- **Opt-in `Jaunt.Jit` package** (`net8.0;net10.0;net11.0`, [docs/jit.md](docs/jit.md)): a dedicated tiered IL JIT
  compiler enabled via `JsJit.CreateEngine()` or `new JsEngineOptions().WithJit()` on JIT-capable .NET runtimes
  (`RuntimeFeature.IsDynamicCodeCompiled`), keeping the core `Jaunt` package completely free of `Reflection.Emit` and
  100% NativeAOT/trim clean.
  - **Tier 1 Baseline JIT**: compiles hot bytecode functions directly to IL (`DynamicMethod`) with inlined register/constant
    access, arithmetic, bitwise, comparisons, monomorphic property/element/global inline caches, direct closure calls,
    and exception/cancellation/budget checkpoints.
  - **Tier 2 Type-Specialized Optimizing JIT**: unboxes numeric registers (`double`) and array/typed-array elements,
    inlines pure `Math.*` and `String.prototype.charCodeAt` intrinsics, specializes monomorphic loops with speculative
    guards and exact PC-level deoptimization back into the interpreter, and compiles unboxed fast-call entry points
    (`JitFastEntry`) for hot numeric functions and array callbacks.
  - **On-Stack Replacement (OSR)**: compiles and enters hot long-running loops mid-execution without waiting for the
    enclosing function to return.
  - **Full semantic & security parity**: preserves `MaxInstructions`, `Timeout`, `MaxTrackedBytes`, `MaxOutputBytes`,
    `MaxStackDepth`, `CancellationToken`, realm isolation, and `JsPlugin` `FreshRealm` isolation.
  - Core JIT extension hook (`IJsJitCompiler`, `JsJitStats`, `JsEngineOptions.JitCompiler`, `JsEngine.JitStats`) and
    dedicated benchmark modes (`--jit`, `--jit-cross`).

### Performance

- **In-loop dense `Array` callback runner (`CallbackLoop`)**: `Array.prototype.map`, `filter`, `reduce`, `reduceRight`,
  `forEach`, `some`, and `every` on dense arrays (length ≥ 4) reuse a single callback `Frame` and register window across
  elements inside one `RunGuarded`/`RunLoop` activation, avoiding per-element frame rent/setup/teardown and EH re-entry.
  `arrays` improved from 2375 µs to 1390.5 µs (**1.71x faster**, 3.95x vs Jint).
- **Classes, constructors, getters, and private fields**:
  - `ObjectExtras` stores the first private class element (`Private0`) inline, eliminating the `PrivateElement[2]` array
    allocation and linear scan for single-private-field classes.
  - Cached 0-arg getters use `PushGetterFrame` with `FrameFlags.None` when fitting in the current chunk and realm,
    returning on the 4-instruction fast return path.
  - `ConstructThis` uses `PrototypeFast()` and `NewOp` dispatches directly to `PushConstructFrame`.
  - `classes` improved from 4450 µs to 2970.6 µs (**1.50x faster**, 10.49x vs Jint) with 29% less allocation
    (1328 → 937.6 KB/op).
- **Zero-overhead non-JIT isolation**: moved JIT fast-call/OSR/entry hooks in `Vm` and `Interpreter` behind `[NoInlining]`
  helpers (`Vm.JitSupport.cs`), keeping `CallClosure` and `CallCallback` completely free of `try/catch` frames and
  shrinking `RunLoop` IL size. `fib(20)` improved from 744.8 µs to 668.5 µs (**10.11x vs Jint**).
- **Direct intrinsic dispatch, literal IC inlining, and dense push**:
  - `CallOutOfLoop` dispatches pure `Math.*` and `String.prototype.charCodeAt` calls directly (`TryCallBuiltinIntrinsic`)
    without `NativeArgs` or delegate indirection.
  - `Op.DefinePropK` inlines the `AddTransition` IC fast path; `Op.ArrayPush` and `arr.push(v)` use `JsArray.PushDenseChecked`.
- **`String.prototype.split` and `JSON` optimizations**:
  - `String.prototype.split` pre-counts single-character separators with SIMD `ReadOnlySpan<char>.Count` (and exact-sizes
    empty-separator splits), allocating one exact `JsValue[]` via `JsArray.TakingItems`. `strings` allocation dropped 28%
    (456 → 326.4 KB/op).
  - `JsonParser` adds a 64-entry direct-mapped `(Shape, key)` transition cache for repeated object shapes, and
    `NumberFormatting.AppendFinite` formats finite floats via `stackalloc char[32]` directly into `StringBuilder` with
    zero temporary string allocation in `JSON.stringify`.
- **Lazy builtin registration**: Annex B HTML methods on `String.prototype`, `String.prototype.charCodeAt`, and `Math`
  single-argument methods are registered lazily via `Realm.Method`, eliminating eager `JsBuiltin` and delegate allocations
  during realm setup.

### Quality

- Fixed pre-existing XML documentation parameter warnings in `Realm.cs`, `DynamicScope.cs`, and `VmHelpers.cs` (zero
  code warnings across `net8.0`, `net10.0`, and `net11.0`).
- Verified with 650/650 `Jaunt.Tests` on `net10.0` (including 650/650 under `JAUNT_POISON_REGISTERS=1`), 27/27
  `Jaunt.Jit.Tests` (59/59 cross-engine workloads bit-for-bit exact between interpreter and JIT), zero AOT/trim warnings
  under `IlcTreatWarningsAsErrors=true`, and updated CI workflows (`verify.yml`, `release.yml`, `verify-package.sh`) to
  test and ship both `Jaunt` and `Jaunt.Jit`.

## 1.0.5 (2026-12-10)

A performance release. No public API change.

### Performance

- VM-wide megamorphic and keyed caches are now lazily allocated struct arrays. An empty engine retains 9.1 KiB
  instead of 108.3 KiB, and its classes retain 24.0 KiB instead of 123.9 KiB.
- An inline-cache entry shrank from 48 to 32 bytes: the mutually exclusive holder, new-shape and cell fields share one
  `Target` field.
- Realm construction shares immutable `LazyFunction` descriptors in predicted bulk layouts, pools its bulk scratch
  tables, replaces the group-initialization flags with a `uint` bitmask, and allocates global lexical bindings, the
  unhandled-rejection list, the symbol registry and the module table only when first used. A new realm's core heap
  dropped from 105.6 KiB to 5.9 KiB and realm creation from 13.91 to 10.42 µs.
- `JsEngine.Invoke` with two or three arguments passes them through a stack-allocated `InlineArray` instead of
  engine-owned argument arrays.
- `for-of` over a pristine array or string iterates inline through `JsValue.InternalPair`, with no iterator record or
  result object allocated per step. `compute/nbody` allocation dropped by 99.6%.
- New `CallSpread1` and `CallSpread2` instructions handle `f(...xs)` and `f(...xs, ...ys)` over pristine dense arrays
  without materializing argument arrays. In the benchmark corpus, `event-emitter-lru` allocated 46.3% less,
  `closures` 25.6% less allocation and 15.8% less time, and `destructure-spread` 25.2% less allocation and 8.4% less
  time.
- A new dense array starts its push capacity at 4 instead of 8. `FillDense` stores without a write barrier;
  `slice`, `map`, `TryAppendDense` and rest-from-iterator skip redundant hole marking; object rest uses an
  exact-size fast add path; and result sinks and callback arguments are structs rather than per-call objects.
- Function-template source positions are VLQ delta-encoded, about 70% smaller than the previous struct array.
  `JsClosure` shrank from 136 to 128 bytes, `JsBuiltin` keeps two slots for non-constructors and dispatches redirected
  builtins through an `IsRedirected` fast path, and ordered-table number bit hashing is shorter.

### Added

- NativeAOT/ILLink feature switches `Jaunt.EnableIntl` and `Jaunt.EnableTemporal`, both enabled by default. A host that
  does not need those subsystems can set either to `false` with `Trim="true"` to remove their code and tables from the
  published binary.

### Quality

- Verified with 652/652 unit tests on `net10.0`, 279/279 tests with `JAUNT_POISON_REGISTERS=1`, and zero AOT/trim
  warnings from the AOT host on `net10.0` and `net11.0`.

## 1.0.4 (2026-12-08)

A performance release. No breaking public API change: `JsEngine.Invoke` and `JsExecution.Invoke` gain additive
`params ReadOnlySpan<JsValue>` overloads on .NET 10 and later, and the array overloads remain.

### Performance

- The project builds with C# 14. Compiler-internal argument lists use `params ReadOnlySpan<T>`, so emitting class
  decorators and hoisting loop constants no longer allocates an argument array per call (about 0.85% less allocation
  when compiling generated sources; wall time is unchanged within run-to-run noise).
- On `net10.0` and later, `JsEngine.Invoke(JsExport, ...)` and `JsExecution.Invoke(...)` have `params ReadOnlySpan<JsValue>`
  overloads selected by `OverloadResolutionPriority`. Inline host calls no longer allocate the argument array; the
  existing array overloads remain for binary compatibility.
- `Reflect.apply`, `Reflect.construct`, the list path of `Function.prototype.apply`, and callback replacement in the
  general `RegExp` path pass their already-materialized argument snapshot directly to the VM instead of copying it to
  another array. A 50,000-call `Reflect.apply` probe dropped from 8.80 MB to 5.20 MB allocated (about 176 to 104 bytes
  per call).
- `JsObject` carries a one-byte element kind, so the interpreter's element read/write, array-length, `push`,
  destructuring and spread fast paths use a field compare instead of repeated `is JsArray`/`is JsTypedArray` type
  tests. Controlled run-loop A/B: `matmul` 5.34/5.28 → 5.10/4.98 ms, `fannkuch` 24.54/24.53 → 24.30/24.06 ms. Full
  cross-run aggregates moved in both directions between runs on the same machine and are not used as evidence.
- The queue/page-mode state of a `JsArray` moved into the object's rare-state bag (`ObjectExtras`), making every dense
  array 8 bytes smaller. `apps/sudoku` allocation dropped from 41.99 MB to 40.65 MB per call (−3.2%); workloads with
  few queue-mode arrays are unchanged.
- Compound member assignments (`obj[key] op= value`) fuse the nullish-base check and `ToPropertyKey` into one
  `ToPropertyKeyChk` instruction instead of a branch, a throw and a separate conversion. A focused typed-array
  `a[i] += i` loop improved from 133.9 to 128.6 µs/run (−3.9%).
- Literal stores to computed elements (`a[j] = false`, `a[i] = 0`, …) use one `SetElemK` instruction that carries the
  constant and the assignment result register, instead of loading the literal into a register and then emitting
  `SetElem`. `compute/sieve` executed 348M `LoadFalse` instructions in an 8 s loop; the control run read 11.4–12.8 ms
  before and 11.4–12.0 ms after (noisy workstation), with one dispatch removed per inner-loop store.
- Loop-constant hoisting now includes literal computed array indices. In `while ((k = perm[0]) !== 0)`, `perm[0]`
  reuses the register loaded before the loop instead of emitting `LoadInt 0` on every test.
- A member base that already lives in a stable local register is used directly instead of being copied to a
  temporary: assignment targets require a `const` base, while reads also accept a non-`const` base when the key
  expression cannot write it. Captured/eval/with bindings and TDZ-checked reads fall back. Disassembly of
  `fannkuch` shows the `Mov` before array element accesses disappearing; three run-loop readings after the change
  were 23.2 ms versus 27.6–31.4 ms for the immediately preceding build in the same session (workstation noise applies,
  but the bytecode reduction is deterministic).

### Added

- The benchmark harness has a `--deep` suite (`bench/Jaunt.Benchmarks/Deep`): per-invocation tail latency,
  allocation/GC/retained heap, shared-script and plugin concurrency scaling, compile scaling, the host boundary matrix,
  limit/cancellation costs, and a short soak screen. It writes `artifacts/deep/results.json` plus a generated report,
  can gate central metrics against a baseline (`--baseline`, `--gate-percent`), and renders an HTML dashboard
  (`bench/deep/render_charts.py`).
- The cross-engine harness renders a self-contained comparison dashboard (`bench/cross/render_compare.py`), and the
  MoeJS runner builds and reports process CPU time on Windows as well as Unix. See
  [docs/benchmarks.md](docs/benchmarks.md#moejs-v011-comparison-2026-12-04) for the MoeJS v0.1.1 comparison.

## 1.0.3 (2026-11-11)

### Performance

- Number arithmetic, comparisons and bitwise operators keep numbers in floating-point registers, and `ToInt32` decodes the bits
  with integer instructions. Loops test their condition at the bottom.
- Regular expressions run on Jaunt's own engine, which now skips start positions with a literal prefix or first-character set,
  makes loops atomic where backtracking cannot help, and moves the next start past a failed leading loop. Patterns such as
  `/\s+$/`, `/\w+@/` and `/(\w+)@/` stay linear on long input. `test` and global `match` allocate less.
- `for-in` over ordinary objects takes enumerable keys from a cache on the object's shape: about six times faster for a small object.
- Generators consumed by `for-of`, spread, destructuring and `yield*` are resumed directly, without allocating result objects or
  looking up `next` on every step, while `next` is the original builtin. Creating a generator does not enter the interpreter.
- Template literals and `+` chains of three or more string parts build their result in one allocation. `Array.prototype.join`
  sizes its result in one pass. `split` with a one-character separator searches for the character.
- `map`, `filter`, `slice` and the other species-creating array methods skip the `constructor` lookup while `Array.prototype` is
  unmodified. Custom iterators with a plain `next` method are called directly.
- Bitwise operators decode their operands with a shorter dependency chain, and number truthiness is tested without leaving integer
  registers.
- Calls through a call instruction set up only what a plain call needs, and the call path keeps the new frame in a register:
  `fib` about 20% faster, plain and method calls about 18–23% faster.
- Stores that do not change a reference skip the write barrier. `Array.prototype.push` and `pop` skip the prototype walk, and
  `Array.from({ length })` and array-like index reads avoid key strings.

### Changed

- `JsLimits.MaxInstructions` counts one work unit fewer per loop entry, because a loop that runs n times now takes n − 1 back edges.

### Fixed

- A `u` or `v` regular expression whose `lastIndex` falls inside a surrogate pair now starts the search at the pair, as in other engines.

## 1.0.2 (2026-11-09)

A performance release. No public API changed. Over the 59 workloads of the benchmark corpus under NativeAOT, wall time is about 5%
lower than 1.0.1 (geometric mean, Apple M4, two passes measured separately: −2.5% and −2.7%). Details and the method are in
[docs/benchmarks.md](docs/benchmarks.md).

### Performance

- Script compilation is about 16% faster and allocates about 11% less, measured under NativeAOT on the benchmark corpus.
- `Object.assign` into an empty object, `instanceof`, `new` and class fields with constant names are faster.
- Repeated `eval` of the same source reuses its compiled code, up to a bounded total source length.
- Closures and environments are smaller.
- `regex.test` and capture-free `exec`, `replace` and `split` no longer build match objects, and legacy `RegExp` statics are captured lazily.
- `promise.then` allocates less, and the job queue no longer copies when it grows.
- `arguments.length` and `arguments[i]` read from the call frame when the object cannot be observed. Rest and spread allocate their exact size.
- Class field initializers run in the interpreter loop rather than a nested one. Closures allocate less.
- `typeof x === 'name'` ends at a reference comparison, and bitwise operators keep their fast path for values outside the int32 range.

### Hosting

- The README now recommends `OptimizationPreference=Speed` for NativeAOT hosts: about 2% faster overall and 6% faster to compile
  scripts on the benchmark corpus, for about 0.3 MB of binary size. The sample AOT host uses it.

## 1.0.1 (2026-11-08)

First release on NuGet. Everything listed under 1.0.0 applies; that tag failed its release checks and was never published.

### Fixed

- `Function.prototype.apply`, `Reflect.apply`, `Reflect.construct` and the other users of `CreateListFromArrayLike` allocated the
  whole list for the claimed length before any budget check: 1.4 GB for `{ length: 90000000 }`, not charged to
  `MaxTrackedBytes`, and able to stall the process. A long list now grows as it fills and each growth is charged.

## 1.0.0 (2026-11-08)

Tagged but not published.

First stable release: a fully managed, NativeAOT-compatible JavaScript engine for .NET 8, .NET 10 and .NET 11.

### Language and standard library

- ECMA-262 through ES2025, plus the library additions that reached stage 4 since and the stage 3 proposals tested at
  the pinned test262 revision. Includes modules, top-level `await`, generators, async generators, classes with private
  elements, BigInt, proper tail calls, explicit resource management, `with`, direct `eval` and Annex B.
- Temporal, and ECMA-402 `Intl` on the platform ICU. Without an ICU the `Intl` global is not installed.
- Native RegExp engine with Unicode 17 properties, the `v` flag, modifiers and lookbehind.
- Multiple realms and multi-agent `Atomics`.
- `eval` and `Function` compile to Jaunt bytecode at run time, so they work in NativeAOT binaries. The Hardened profile
  disables them.

The exact surface is in [docs/FEATURES.md](docs/FEATURES.md), including what is not supported and the known deviations.

### Hosting

- Compiled scripts and modules are immutable and can be shared by any number of engines and threads.
- `JsEngine` with typed host functions, raw native functions, async host functions and ES module loading.
- Isolated realms, and `JsPlugin` for a fresh realm per call with bounded concurrency.
- Budgets through `JsLimits`: timeout, instructions, stack depth, tracked bytes and output bytes, plus cancellation.
- Reflection-free DTO mapping, by hand with `JsTypeInfo` or through the source generator bundled in the package.

### Performance

- Register bytecode VM with inline caches, shared hidden-class shapes and lazily built intrinsics.
- This release's last optimization pass: array destructuring of local targets as one instruction, private fields and
  number `**` in the dispatch loop.
- Measured against MoeJS v0.1.0-alpha.11 under NativeAOT, on one Apple M4 and 55 comparable workloads: warm wall time 28%
  lower (geometric mean), faster on 53 and within ±3% on 2. Script compilation is 29% slower than MoeJS, and first-call
  conditions differ between the two engines. Details and method are in [docs/benchmarks.md](docs/benchmarks.md).

### Quality

- test262 at revision `045bf6f`: 100,167 of 100,169 variants pass on macOS with ICU 78 and nothing is skipped. The two
  failures are one `intl402` file affected by Apple's locale data. Results on other platforms follow their ICU version
  (see [docs/test262.md](docs/test262.md)).
- Every release passes unit tests, test262 and a NativeAOT gate that runs newly written JavaScript in published binaries,
  on Linux x64, Windows x64 and macOS ARM64.

### Fixed before release

- `JsEngine.Interrupt()` could be lost when it arrived just as an execution began, leaving the script running until another
  limit stopped it. CI exposed this as an intermittent test failure.

### Compatibility notes

- The `net11.0` assets are built with the .NET 11 SDK 11.0.100 (general availability), and NativeAOT builds pin the 11.0.0 runtime
  and ILCompiler packs.
