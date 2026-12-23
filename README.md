# Jaunt.X
Jaunt.X is a fork project of the Jaunt (js engine by c# AOT) to support JSON/JSON5/JSONL/DocNode/TypeScript.

## 分支扩展的目标

Jaunt.X 扩展的目标是面向AI和数据的动态可计算语言，也是面向声明式文档节点的JavaScript/JSON/JSON5超集扩展。

Jaunt.X 保持为 JavaScript、JSON 和 JSON5 的严格超集：这些格式的输入都可以直接解析运行；ShoneJS 的扩展语法不保证能被它们反向解析。JavaScript 的对象字段使用 `:`，对象简写和解构默认值遵循 JavaScript 规则，语句分号遵循 JavaScript 的自动插入规则。

## 分支扩展主要内容

- 支持 JSON/JSON5、JSONL 和 DOCNODE 根输入；增加实验性 Wasm 支持和 Intl 回归覆盖。
- 增加可选的 Stage 3 装饰器语法，改进抛出值诊断并补充相关回归。
- 支持由宿主异步解析动态导入。
- 修复大数调用非十进制 `toString(radix)` 时的格式化。
- 在编译期兼容 TypeScript 语法。

## JSON 对象与数组
可以把 JSON 数据直接放在表达式中。下面两个对象的字段和值相同。

```js
const a = { "x": 1, "y": 2 };
const b = { x: 1, y: 2 };
```

Jaunt.X 支持直接读取带花括号的根对象及根数组。根对象中的字段遵循 JSON/JSON5 及 JavaScript 对象字面量语法。独立的花括号根对象会作为对象解析；其他位置的花括号仍遵循 JavaScript 的语句块和表达式语法。

| 根输入 | 结果 |
|---|---|
| `{"x":3}` | 对象 `{ x: 3 }` |
| `{x:3}` | 对象 `{ x: 3 }` |
| `{}` | 空对象 |
| `[1, 2]` | 数组 `[1, 2]` |

```js
{ "x": 1, "items": [2, 3] }
```

完整 JSON/JSON5 根对象可直接传给 `Evaluate`，无需额外括号。

读取 JSON 字符串请用 `JSON.parse`。它严格遵循 JSON 语法，并将 `"__proto__"` 保留为普通数据字段。JavaScript 对象字面量中的 `"__proto__": null` 会设置对象原型。

## JSON5 常用语法

Jaunt.X 表达式支持单行和块注释、裸键、单引号字符串、反斜杠续行、对象和数组尾逗号、十六进制数、显式正号、`.5`、`1.`、`Infinity` 和 `NaN`。

```js
const config = {
    // 直接使用 JSON5 风格的数据
    name: 'demo',
    values: [0x2a, +.5, 1.,],
};
config.values[0] // 42
```

JSON5 风格的对象和数组可直接传给 `Evaluate`。`JSON.parse` 仍严格遵循 JSON 语法，会拒绝 JSON5 扩展。`Evaluate` 会执行代码，只应用于可信脚本。

## 声明式文档节点

节点是可求值的 Jaunt.X 表达式。`panel {}` 生成 `{ type: 'panel' }`，`button.save {}` 生成 `{ type: 'button', name: 'save' }`。类型名、实例名和字段名都可以用标识符或引号字符串，节点最多有一个用点号引入的实例名。

| 写法 | 含义 |
|---|---|
| `panel { width: base * 2 }` | 字段值可以是 ShoneJs 表达式 |
| `panel { title'概览' }` | 字符串属性，等价于 `title: '概览'` |
| `h1.'标题'` | 无名节点，等价于 `h1 { value: '标题' }` |
| `item { 1 }` | 单个表达式简写为 `item { value: 1 }` |
| `item { '保存' }` | 单个字符串简写为 `item { value: '保存' }` |
| `button.save'保存'` | 具名节点的字符串简写，等价于 `button.save { value: '保存' }` |

属性和子节点用逗号分隔，允许尾逗号。子节点按源码顺序生成 `children` 数组，叶节点省略 `children`，显式书写 `children` 字段会报语法错误。`type` 和 `name` 字段遵循普通对象的覆盖规则。如果一个节点同时有 `value` 和其他字段或子节点，请显式写出 `value:`。如果想把另一个节点对象作为 `value`，可以写成 `item { value: child {} }`。

```js
panel {
    title'概览',
    button.save'保存',
    button.cancel'取消',
    group {
        item { 1 },
        item { 2 },
    },
}
```

求值后的对象可用 `JSON.stringify` 序列化。

```json
{
  "type": "panel",
  "title": "概览",
  "children": [
    { "type": "button", "name": "save", "value": "保存" },
    { "type": "button", "name": "cancel", "value": "取消" },
    {
      "type": "group",
      "children": [
        { "type": "item", "value": 1 },
        { "type": "item", "value": 2 }
      ]
    }
  ]
}
```

在普通表达式位置，节点头末尾与 `{` 必须在同一行。文档体中的子节点可以在 `{` 前换行。节点使用字符串简写时，字符串与前面的点号（无名）或实例名（具名）须在同一行。点号后只有一个字符串时，它是无名节点的正文。带引号的实例名后面还有正文或花括号，例如 `button.'save as' '保存'`。使用 `JsEngine.Evaluate` 或 CLI 执行这类文档时，字段表达式会随节点一起求值。

## TypeScript 语法兼容（编译期）

Jaunt.X 默认按 JavaScript 编译；文件名和扩展名不会启用 TypeScript。显式启用后，可以编译脚本和 ES 模块，或让宿主的 `JsEngine.Evaluate` 使用同一选项：

```csharp
var ts = new JsCompileOptions { EnableTypeScript = true, SourceName = "example.ts" };
var script = JsCompiler.CompileScript("const answer: number = 42; answer;", ts);
var module = JsCompiler.CompileModule("export const answer: number = 42;", ts);

using var engine = new JsEngine(new JsEngineOptions { CompileOptions = ts });
var answer = engine.Evaluate(script).AsInt32();
var next = engine.Evaluate("const next: number = 43; next;").AsInt32();
```
 Jaunt.X 只擦除支持的类型语法，不做类型检查、类型推断或类型驱动的运行时代码生成。支持常见变量和解构注解、函数签名与箭头、接口与类型别名、函数泛型与泛型调用、类型断言、`satisfies` 和同一行的后缀 `!`。显式的 `import type` / `export type` 不产生运行时模块请求；命名列表内的 `type` 项会被移除，值项及原有模块请求仍保留，即使列表变空也一样。不根据用法猜测哪些导入仅用于类型。

这不是完整的 TypeScript 编译器：不支持 `enum`（含 `const enum`）、带值的 `namespace`、构造器参数属性、TypeScript 专用装饰器、TSX 等。开启后，脚本也不再走 JSON/JSON5、JSONL 或 DOCNODE 根输入捷径。`eval`、`Function` 和 ShadowRealm 的运行时字符串编译仍只接受 JavaScript。诊断定位到原文，默认的 `RetainSource` 保留原始函数文本。

# Jaunt

A fully managed, **NativeAOT-compatible** JavaScript engine for .NET 8 / .NET 10 / .NET 11, built for
embedded scripts, rules and plugins: low host-boundary cost, shareable compiled code, isolated realms, budgeted
execution and explicit, reflection-free data mapping.

> Status: `1.0.1` ([changelog](CHANGELOG.md)). Design documents live in [`design/`](design/); the implementation follows the route
> chosen in [`design/01-research.md`](design/01-research.md) — **Acornima parser → Jaunt scope analysis /
> register bytecode → managed register VM**, with NativeAOT execution of post-publish source as a hard gate.
> See [`design/07-implementation-status.md`](design/07-implementation-status.md) for the evidence behind each
> research conclusion, and [`docs/FEATURES.md`](docs/FEATURES.md) for the exact supported surface.

```csharp
using Jaunt;

using var engine = new JsEngine();
engine.SetValue("price", 100.0);
engine.SetFunction("tax", (double amount) => amount * 0.13);
double total = engine.Evaluate("price * 2 + tax(price * 2)").AsNumber();   // 226
```

## Performance

![Warm per-call time relative to Jaunt NativeAOT, by workload category: overall QuickJS 1.49×, MoeJS 1.20×](docs/images/perf-aot-quickjs-moejs.svg)

Warm per-call time on the [`bench/cross`](bench/cross) workloads, Jaunt published with NativeAOT (commit `f4f9969`) against
QuickJS 2026-06-04 (release build, default Makefile) and MoeJS at source `9341716` (2026-11-09, default options). Each
bar is the geometric mean, per category, of each workload's time divided by Jaunt's; lower is better. Only the 53 workloads
whose results match Node on all three engines are counted. Measured on an Apple M4 on 2026-11-10: the engines ran one after
another in 3 interleaved rounds, and each figure is the median of those rounds. Jaunt was fastest on 34 workloads, MoeJS
on 13 and QuickJS on 6. Script compilation is a different story: QuickJS compiles in about 0.88× Jaunt's time, and MoeJS
matches Jaunt. Methodology and more comparisons are in [`docs/benchmarks.md`](docs/benchmarks.md); the latest CoreCLR
run against MoeJS **v0.1.1** measured a 1.25× warm MoeJS/Jaunt geomean and a 0.78× cold-start geomean (see
["MoeJS v0.1.1 comparison"](docs/benchmarks.md#moejs-v011-comparison-2026-12-04)).

## Architecture (short)

```text
JsCompiler ── Acornima AST (discarded) ─▶ ScopeAnalyzer ─▶ CodeGen ─▶ verified, immutable bytecode (JsScript / JsModule)
                                                                         │ shared by any number of engines/threads
JsEngine ── Realm (globals, lazily built intrinsics, module instances) ──┤
         └─ Vm: register interpreter, heap frames (no CLR recursion for JS calls), per-realm inline caches,
            job queue, budgets (time / work / depth / tracked bytes / output), cancellation
```

* **Values**: 16-byte `JsValue` (GC-visible reference + 64-bit payload; doubles XOR-encoded so `default` is
  `undefined`; references are never hidden in the bits).
* **Objects**: hidden-class shapes + slots, dictionary fallback; shapes for `Object/Function/Array.prototype`
  roles are realm-independent and shared process-wide (lock-free reads, bounded growth), so FreshRealm
  workloads don't rebuild layouts per request.
* **Inline caches** (own/prototype data, add-property transitions, globals, primitive string receivers) are
  realm-private feedback; compiled code holds no realm state.
* **Intrinsics** are created lazily per group (Array, String, Map/Set, Promise, …) on first use; builtin layouts
  are predicted from the first realm and filled directly; builtin methods materialize on first read.
* **NativeAOT**: no `Reflection.Emit`, expression compilation, `DynamicInvoke` or reflection fallback anywhere;
  `eval`/`Function` compile new Jaunt bytecode at run time and work in AOT binaries.

## API at a glance

| Need | API |
| --- | --- |
| evaluate source / reuse compiled code | `engine.Evaluate(string)`, `JsCompiler.CompileScript` → `engine.Evaluate(JsScript)` |
| ES modules | `JsCompiler.CompileModule`, `engine.LoadModule(module, resolver)`, `LoadModuleAsync` (top-level await), `instance.GetFunction` (fixed) / `GetExport` (live binding) |
| call JS from C# | `engine.Invoke(fn, a0, a1)`, `InvokeWithThis`, `InvokeAsync` |
| host functions | typed `SetFunction<T1,…,TR>` (static adapters), raw `JsNativeFunction(ref JsCallContext)`, `SetAsyncFunction` |
| one budget for a whole request | `engine.BeginExecution(options, token)` → `ParseJson` / `Invoke` / `ToJsonUtf8` / `FromObject` / `ToObject` → `Complete()` |
| DTO mapping | `JsTypeInfo.Object<T>()…Build()` by hand, or `[JsSerializable(typeof(T))] partial class X : JsBindingContext` (the source generator ships in the `Jaunt` package) |
| production plugins | `JsPlugin.Create(module, "export", inInfo, outInfo, options)` → FreshRealm per call, bounded concurrency |
| opt-in JIT (CoreCLR) | `Jaunt.Jit` package: `JsJit.CreateEngine()` or `new JsEngineOptions { JitCompiler = JsJitCompiler.Default }` (see [`docs/jit.md`](docs/jit.md)) |
| limits / isolation | `JsLimits` (Timeout, MaxInstructions, MaxStackDepth, MaxTrackedBytes, MaxOutputBytes, …), `JsProfile.Hardened` |

Errors: `JsCompileException` (with code/line/column), `JsException` (JS throw; engine stays usable),
`JsLimitExceededException` / `OperationCanceledException` (engine faulted), `JsAsyncRequiredException`,
`JsEngineFaultedException` (`UnjoinedAsyncWork`, internal errors), `JsConversionException` (member path).

## Repository layout

| Path | Content |
| --- | --- |
| `src/Jaunt` | the engine (`net8.0;net10.0`, plus `net11.0` when built with the .NET 11 SDK) |
| `src/Jaunt.Jit` | optional tiered IL JIT compiler (`Tier 1 Baseline`, `Tier 2 Type-Specialized`, `OSR`, unboxed `FastCall`); CoreCLR opt-in while keeping `Jaunt` 100% NativeAOT (see [`docs/jit.md`](docs/jit.md)) |
| `src/Jaunt.Generators` | Roslyn source generator for DTO bindings (diagnostics `JAUNT001`–`JAUNT005`) |
| `tests/Jaunt.Tests` | xUnit: language semantics, API contracts, limits, isolation, modules, async, DTO/JSON, generator |
| `tests/Jaunt.Jit.Tests` | xUnit: Tier 1/Tier 2/OSR/FastCall/deopt/budget/threading tests + all 59 cross-engine workloads verified against the interpreter |
| `samples/Jaunt.AotHost` | NativeAOT consumer host used by the release gate; its `bench` subcommand measures hot-path throughput under NativeAOT vs CoreCLR JIT |
| `bench/Jaunt.Benchmarks` | BenchmarkDotNet suites + `--quick` harness, compared with Jint 4.17.0, plus the `--deep` suite |
| `bench/deep` | deep-suite reference and chart renderer (`run.sh`, `render_charts.py`): tail latency, memory/GC, concurrency, compile scaling, host boundary, limits, soak |
| `bench/cross` | shared workload corpus, cross-engine protocol (`dotnet/CrossProtocol.cs`), `run.sh` (Jaunt/Jint/MoeJS) and `aot-vs-jit.sh` (NativeAOT vs JIT) |
| `tools/Jaunt.Test262` | test262 runner (pinned revision, feature-manifest skips, per-variant results) |
| `eng/verify-aot.sh` | publishes the AOT host for net8.0/net10.0/net11.0, writes **new** JS after publishing, runs the native binaries |
| `eng/verify-package.sh` | checks a `.nupkg` and installs it into a fresh consumer project that runs JS and the bundled generator |
| `docs/` | feature manifest, benchmark and conformance reports |

## Build, test, verify

```bash
dotnet test tests/Jaunt.Tests                      # unit + contract tests
dotnet test tests/Jaunt.Jit.Tests                  # JIT tests + all 59 cross-engine workloads
./eng/verify-aot.sh                                # NativeAOT gate (needs .NET 10 SDK; .NET 11 SDK via eng/sdk11)
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --quick
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --jit
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --jit-cross
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --deep all
dotnet run -c Release --project bench/Jaunt.Benchmarks -- --filter '*'   # BenchmarkDotNet
bench/cross/aot-vs-jit.sh                          # hot-path throughput: NativeAOT binary vs the same host on CoreCLR
git -C artifacts/test262 checkout 045bf6f9966ce3291b8fbc1e0403cd97b9201b00   # see docs/test262.md
dotnet run -c Release --project tools/Jaunt.Test262 -- artifacts/test262
```

The SDK used for the stable channel is pinned in `global.json`; NativeAOT/runtime packs are pinned to patched
servicing releases in `Directory.Build.targets`.

## Publishing with NativeAOT

Jaunt is a library, so these are settings of your application's project. For hosts that care about script throughput:

```xml
<PublishAot>true</PublishAot>
<OptimizationPreference>Speed</OptimizationPreference>
```

On the benchmark corpus `Speed` was about 2% faster overall and about 6% faster at compiling scripts, for about 0.3 MB of
binary size and about 2% on the first call. Measurements and the GC settings that were tried are in
[`docs/benchmarks.md`](docs/benchmarks.md).

## Releasing

Pushing a tag such as `v1.0.1` runs [`.github/workflows/release.yml`](.github/workflows/release.yml): the full
verification matrix, then pack and a consumer test, then a push to nuget.org. The tag is the package version.
Publishing uses [NuGet Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing), so no API
key is stored; the required nuget.org policy and `NUGET_USER` secret are listed at the top of the workflow.

## Versioning

Jaunt follows [Semantic Versioning](https://semver.org/) from 1.0.0. The public API is the public types and members of the
`Jaunt` assembly and the `[JsSerializable]` source generator's contract; a breaking change to them needs a new major version.
Not covered: bytecode and disassembly formats, error message and `stack` text, Intl output (it follows the platform ICU),
and performance figures. Changes that bring JavaScript behaviour closer to the specification ship in minor or patch
releases. The supported surface is listed in [`docs/FEATURES.md`](docs/FEATURES.md).

## Licensing

Jaunt is licensed under the [MIT License](LICENSE). Third-party obligations (Acornima, BSD-3-Clause)
are listed in [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).
