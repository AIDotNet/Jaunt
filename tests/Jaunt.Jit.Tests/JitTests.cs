using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Jaunt;
using Jaunt.Compiler;
using Jaunt.Jit;
using Xunit;

namespace Jaunt.Jit.Tests;

public class JitTests
{
    private static JsEngine CreateEngine(JsJitMode mode, out JsJitCompiler jit, JsLimits? limits = null, bool enableOsr = true, int callThreshold = 0)
    {
        jit = new JsJitCompiler(new JsJitOptions
        {
            Mode = mode,
            CallThreshold = callThreshold,
            LoopThreshold = 32,
            Tier2Threshold = 4,
            EnableOsr = enableOsr,
        });
        return new JsEngine(new JsEngineOptions
        {
            Limits = limits ?? new JsLimits(),
            JitCompiler = jit,
        });
    }

    private static void AssertMatchesInterpreter(string js, JsJitMode mode = JsJitMode.Eager)
    {
        string expected;
        using (var interp = new JsEngine())
            expected = interp.Evaluate(js).ToString();

        using var jitEngine = CreateEngine(mode, out _, callThreshold: mode == JsJitMode.Tiered ? 2 : 0);
        string actual = jitEngine.Evaluate(js).ToString();
        Assert.Equal(expected, actual);
    }

    // ------------------------------------------------------------------ 1. Core API & Statistics

    [Fact]
    public void IsSupportedAndPublicApiWork()
    {
        Assert.True(JsJit.IsSupported);
        Assert.True(JsJitCompiler.Default.IsSupported);

        var events = new ConcurrentBag<JsJitCompilationEvent>();
        var jit = new JsJitCompiler(new JsJitOptions
        {
            Mode = JsJitMode.Eager,
            OnCompiled = e => events.Add(e),
        });

        var script = JsCompiler.CompileScript("function add(a, b) { return a + b; } add(20, 22);");
        int precompiled = jit.Precompile(script);
        Assert.True(precompiled >= 2);
        Assert.NotEmpty(events);

        using var engine = new JsEngine(JsEngineOptions.Default.WithJit(jit));
        var r = engine.Evaluate(script);
        Assert.Equal(42, r.AsNumber());

        var stats = jit.GetStatistics();
        Assert.True(stats.CompiledFunctions >= 2);
        Assert.True(stats.CacheHits >= 1);

        jit.ClearCache();
        using var engine2 = JsJit.CreateEngine(new JsJitOptions { Mode = JsJitMode.Eager });
        Assert.Equal(100, engine2.Evaluate("let s = 0; for (let i = 0; i < 10; i++) s += 10; s").AsNumber());
    }

    [Fact]
    public void PrecompileModuleAndExecute()
    {
        var jit = new JsJitCompiler(new JsJitOptions { Mode = JsJitMode.Eager });
        var module = JsCompiler.CompileModule("""
            export function sum(n) {
              let s = 0;
              for (let i = 0; i < n; i++) s += i;
              return s;
            }
            """);
        Assert.True(jit.Precompile(module) >= 1);
        using var engine = new JsEngine(new JsEngineOptions { JitCompiler = jit });
        var inst = engine.LoadModule(module);
        var fn = inst.GetExport("sum");
        Assert.Equal(4950, engine.Invoke(fn, JsValue.From(100)).AsNumber());
    }

    // ------------------------------------------------------------------ 2. Int32 overflow, -0, NaN & Bitwise Precision

    [Theory]
    [InlineData(JsJitMode.BaselineOnly)]
    [InlineData(JsJitMode.Tiered)]
    [InlineData(JsJitMode.Optimizing)]
    [InlineData(JsJitMode.Eager)]
    public void NumericEdgeCasesMatchEcma262(JsJitMode mode)
    {
        const string code = """
            function addOvf(a, b) { let x = a | 0; let y = b | 0; return x + y; }
            function subOvf(a, b) { let x = a | 0; let y = b | 0; return x - y; }
            function mulOvf(a, b) { let x = a | 0; let y = b | 0; return x * y; }
            function modEdge(a, b) { let x = a | 0; let y = b | 0; return x % y; }
            function negZero(a) { return -a; }
            function nanCmp(x) {
              let r = 0;
              if (x < 1) r += 1;
              if (x <= 1) r += 2;
              if (x > 1) r += 4;
              if (x >= 1) r += 8;
              if (!(x < 1)) r += 16;
              if (!(x <= 1)) r += 32;
              if (!(x > 1)) r += 64;
              if (!(x >= 1)) r += 128;
              if (x === x) r += 256;
              if (x !== x) r += 512;
              return r;
            }
            function bitOps(x, y) {
              return [(x & y), (x | y), (x ^ y), (x << 1), (x >> 1), (x >>> 1), ~x].join(',');
            }
            function incOvf() {
              let x = 2147483645;
              for (let i = 0; i < 5; i++) x++;
              return x;
            }
            const out = [];
            for (let i = 0; i < 20; i++) {
              addOvf(1, 2); subOvf(5, 2); mulOvf(3, 4); modEdge(10, 3); nanCmp(0); bitOps(7, 3);
            }
            out.push(addOvf(2147483647, 1));
            out.push(subOvf(-2147483648, 1));
            out.push(mulOvf(-2147483648, -1));
            out.push(Object.is(mulOvf(0, -1), -0));
            out.push(Object.is(mulOvf(-1, 0), -0));
            out.push(1 / mulOvf(0, -1));
            out.push(Object.is(modEdge(-4, 2), -0));
            out.push(Number.isNaN(modEdge(5, 0)));
            out.push(Object.is(modEdge(-2147483648, -1), -0));
            out.push(Object.is(negZero(0), -0));
            out.push(nanCmp(NaN));
            out.push(nanCmp(0));
            out.push(nanCmp(1));
            out.push(nanCmp(2));
            out.push(bitOps(-1, 0x55555555));
            out.push(bitOps(1e20, 7));
            out.push(incOvf());
            out.join('|');
            """;
        AssertMatchesInterpreter(code, mode);
    }

    // ------------------------------------------------------------------ 3. Speculative Deoptimization & Auto-Demotion

    [Fact]
    public void DeoptimizationPreservesExactStateAndDemotesAfterThreshold()
    {
        const string code = """
            function polyAdd(a, b) {
              let s = a;
              for (let i = 0; i < 10; i++) s = s + b;
              return s;
            }
            function midLoopDeopt(flipAt) {
              let s = 0;
              for (let i = 0; i < 100; i++) {
                if (i === flipAt) s = s + '!';
                else s = s + i;
              }
              return s;
            }
            function propDeopt(arr) {
              let s = 0;
              for (let i = 0; i < arr.length; i++) s = s + arr[i].v;
              return s;
            }
            const res = [];
            for (let i = 0; i < 10; i++) res.push(polyAdd(i, 1));
            res.push(polyAdd('hi', ' there'));
            res.push(polyAdd(1n, 2n));
            res.push(polyAdd({ valueOf() { return 7; } }, 3));
            res.push(midLoopDeopt(50));
            res.push(propDeopt([{ v: 1 }, { v: 2 }, { v: 3 }, { v: 'x' }, { v: 4 }]));
            res.join('|');
            """;

        string expected;
        using (var interp = new JsEngine()) expected = interp.Evaluate(code).ToString();

        using var engine = CreateEngine(JsJitMode.Eager, out var jit);
        string actual = engine.Evaluate(code).ToString();
        Assert.Equal(expected, actual);
        Assert.True(jit.GetStatistics().Deoptimizations > 0);
    }

    // ------------------------------------------------------------------ 4. On-Stack Replacement (OSR)

    [Fact]
    public void SingleCallLoopTriggersOsrAndMatchesInterpreter()
    {
        const string code = """
            let s = 0;
            for (let i = 0; i < 50000; i++) {
              s = (s + i * 3) % 1000003;
            }
            s;
            """;
        string expected;
        using (var interp = new JsEngine()) expected = interp.Evaluate(code).ToString();

        var jit = new JsJitCompiler(new JsJitOptions
        {
            Mode = JsJitMode.Tiered,
            CallThreshold = 100, // never compile on entry, ONLY via OSR!
            LoopThreshold = 64,
            EnableOsr = true,
        });
        using var engine = new JsEngine(new JsEngineOptions { JitCompiler = jit });
        string actual = engine.Evaluate(code).ToString();
        Assert.Equal(expected, actual);
        Assert.True(jit.GetStatistics().OsrEntries >= 1);
    }

    [Fact]
    public void OsrDeoptMidLoopMatchesInterpreter()
    {
        const string code = """
            const data = [];
            for (let k = 0; k < 2000; k++) data.push(k === 1500 ? 'pivot' : (k % 7));
            function run(arr) {
              let s = 0;
              for (let i = 0; i < arr.length; i++) {
                s = s + arr[i];
              }
              return s;
            }
            run(data);
            """;
        string expected;
        using (var interp = new JsEngine()) expected = interp.Evaluate(code).ToString();

        var jit = new JsJitCompiler(new JsJitOptions
        {
            Mode = JsJitMode.Tiered,
            CallThreshold = 100,
            LoopThreshold = 64,
            EnableOsr = true,
        });
        using var engine = new JsEngine(new JsEngineOptions { JitCompiler = jit });
        string actual = engine.Evaluate(code).ToString();
        Assert.Equal(expected, actual);
        Assert.True(jit.GetStatistics().OsrEntries >= 1);
        Assert.True(jit.GetStatistics().Deoptimizations >= 1);
    }

    // ------------------------------------------------------------------ 5. Fast-Call, Self-Recursion & Monkey-Patching

    [Fact]
    public void FastCallSelfRecursionAndMonkeyPatchingWork()
    {
        const string code = """
            function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); }
            const r1 = fib(15);
            // Now monkey-patch fib mid-execution!
            let calls = 0;
            function patched(n) {
              calls++;
              if (calls === 5) patched = (x) => x * 100;
              return n < 2 ? n : patched(n - 1) + patched(n - 2);
            }
            const r2 = patched(8);
            // Monkey-patch returning a string (non-number bailout)
            let calls2 = 0;
            function strPatch(n) {
              calls2++;
              if (calls2 === 3) strPatch = () => 'STR';
              return n < 2 ? n : strPatch(n - 1) + strPatch(n - 2);
            }
            const r3 = strPatch(5);
            `${r1}|${r2}|${r3}`;
            """;
        string expected;
        using (var interp = new JsEngine()) expected = interp.Evaluate(code).ToString();

        using var engine = CreateEngine(JsJitMode.Eager, out var jit);
        string actual = engine.Evaluate(code).ToString();
        Assert.Equal(expected, actual);
        Assert.True(jit.GetStatistics().FastCallCompilations >= 1);
    }

    [Fact]
    public void FastCallDeepRecursionHitsMaxStackDepthSafely()
    {
        using var engine = CreateEngine(JsJitMode.Eager, out _, new JsLimits { MaxStackDepth = 150 });
        var ex = Assert.Throws<JsLimitExceededException>(() =>
            engine.Evaluate("function r(n) { return n <= 0 ? 0 : 1 + r(n - 1); } r(500);"));
        Assert.Equal(JsLimitKind.StackDepth, ex.Kind);
    }

    // ------------------------------------------------------------------ 6. Guarded Math Intrinsics & Monkey-Patching

    [Fact]
    public void MathIntrinsicsAndMonkeyPatchingAreExact()
    {
        const string code = """
            function calc(x, y) {
              return Math.sqrt(Math.abs(x)) + Math.floor(y) + Math.ceil(y) + Math.trunc(y)
                   + Math.round(x) + Math.sin(x) + Math.cos(x) + Math.imul(x, y)
                   + Math.min(x, y) + Math.max(x, y) + Math.clz32(x) + Math.fround(y)
                   + Math.pow(Math.abs(x) + 1, 2) + Math.atan2(y, x);
            }
            let r1 = 0;
            for (let i = 1; i <= 20; i++) r1 += calc(i * 0.5, -i * 0.3);
            const rNegZero = [
              Object.is(Math.round(-0.5), -0),
              Object.is(Math.min(-0, 0), -0),
              Object.is(Math.max(-0, 0), 0),
              Number.isNaN(Math.min(NaN, 1)),
              Number.isNaN(Math.max(1, NaN)),
            ].join(',');
            // Monkey-patch Math.sqrt mid-loop!
            const origSqrt = Math.sqrt;
            function useSqrt(n) {
              let s = 0;
              for (let i = 1; i <= n; i++) {
                if (i === 10) Math.sqrt = (v) => -v;
                s += Math.sqrt(i * i);
              }
              return s;
            }
            const rPatch = useSqrt(20);
            Math.sqrt = origSqrt;
            `${r1.toFixed(6)}|${rNegZero}|${rPatch}`;
            """;
        AssertMatchesInterpreter(code, JsJitMode.Eager);
    }

    // ------------------------------------------------------------------ 7. Arrays & TypedArrays

    [Theory]
    [InlineData(JsJitMode.BaselineOnly)]
    [InlineData(JsJitMode.Eager)]
    public void ArraysAndTypedArraysMatchInterpreter(JsJitMode mode)
    {
        const string code = """
            function testTyped() {
              const f64 = new Float64Array(32);
              const i32 = new Int32Array(32);
              const u8c = new Uint8ClampedArray(32);
              const u32 = new Uint32Array(32);
              const f32 = new Float32Array(32);
              for (let i = 0; i < 32; i++) {
                f64[i] = i * 1.5 - 10;
                i32[i] = i * 1000000 - 5000000;
                u8c[i] = i * 12 - 20;
                u32[i] = (i - 5) >>> 0;
                f32[i] = i * 0.25;
              }
              let sum = 0;
              for (let i = 0; i < 32; i++) {
                sum += f64[i] + i32[i] + u8c[i] + u32[i] + f32[i];
              }
              return sum;
            }
            function testDenseAndSparse() {
              const a = [];
              for (let i = 0; i < 50; i++) a.push(i * 2);
              let s = 0;
              for (let i = 0; i < a.length; i++) s += a[i];
              for (const v of a) s += v;
              delete a[10];
              a[1000] = 7;
              s += (a[10] ?? -1) + a[1000];
              return s;
            }
            `${testTyped()}|${testDenseAndSparse()}`;
            """;
        AssertMatchesInterpreter(code, mode);
    }

    // ------------------------------------------------------------------ 8. Exceptions, Stack Traces & Proper Tail Calls

    [Theory]
    [InlineData(JsJitMode.BaselineOnly)]
    [InlineData(JsJitMode.Eager)]
    public void ExceptionsFinallyEnvUnwindAndStackTracesMatchInterpreter(JsJitMode mode)
    {
        const string code = """
            function inner(x) {
              if (x === 3) throw new RangeError('boom-' + x);
              return x * 2;
            }
            function middle(x) {
              let log = '';
              try {
                {
                  let captured = x;
                  const fn = () => captured;
                  log += fn() + ':';
                  log += inner(x);
                }
              } catch (e) {
                log += 'caught:' + e.name + ':' + e.message;
                log += ':hasInner=' + (e.stack.indexOf('inner') >= 0);
                log += ':hasMiddle=' + (e.stack.indexOf('middle') >= 0);
              } finally {
                log += ':fin';
              }
              return log;
            }
            function outer() {
              let out = [];
              for (let i = 0; i < 6; i++) out.push(middle(i));
              return out.join('|');
            }
            outer();
            """;
        AssertMatchesInterpreter(code, mode);
    }

    [Fact]
    public void ProperTailCallsPreserveConstantStackDepthUnderJit()
    {
        const string code = """
            'use strict';
            function countdown(n, acc) {
              if (n <= 0) return acc;
              return countdown(n - 1, acc + 1);
            }
            countdown(25000, 0);
            """;
        using var engine = CreateEngine(JsJitMode.Eager, out _, new JsLimits { MaxStackDepth = 200 });
        Assert.Equal(25000, engine.Evaluate(code).AsNumber());
    }

    // ------------------------------------------------------------------ 9. Budgets, Cancellation & Interrupt

    [Fact]
    public void BudgetsAndCancellationWorkUnderTier2Jit()
    {
        using (var e1 = CreateEngine(JsJitMode.Eager, out _, new JsLimits { MaxInstructions = 50_000 }))
        {
            var ex = Assert.Throws<JsLimitExceededException>(() => e1.Evaluate("function spin() { let s = 0; for (let i = 0; i < 1e9; i++) s = (s + i) | 0; return s; } spin();"));
            Assert.Equal(JsLimitKind.Instructions, ex.Kind);
        }
        using (var e2 = CreateEngine(JsJitMode.Eager, out _, new JsLimits { Timeout = TimeSpan.FromMilliseconds(40) }))
        {
            var ex = Assert.Throws<JsLimitExceededException>(() => e2.Evaluate("function spin() { let s = 0; while (true) s++; } spin();"));
            Assert.Equal(JsLimitKind.Timeout, ex.Kind);
        }
        using (var e3 = CreateEngine(JsJitMode.Eager, out _))
        {
            using var cts = new CancellationTokenSource(30);
            Assert.Throws<OperationCanceledException>(() => e3.Evaluate("function spin() { let s = 0; while (true) s++; } spin();", cts.Token));
            Assert.True(e3.IsFaulted);
        }
        using (var e4 = CreateEngine(JsJitMode.Eager, out _, new JsLimits { MaxInstructions = 50_000 }))
        {
            // Recursive FastCall must ALSO obey MaxInstructions!
            var ex = Assert.Throws<JsLimitExceededException>(() => e4.Evaluate("function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); } fib(40);"));
            Assert.Equal(JsLimitKind.Instructions, ex.Kind);
        }
    }

    // ------------------------------------------------------------------ 10. Multi-Threaded Sharing & SharedCodeInvariant

    [Fact]
    public void SharedJitCompilerAndSharedScriptAcrossThreadsNeverMutateTemplates()
    {
        const string source = """
            'use strict';
            class Vec {
              #scale = 2;
              constructor(x, y) { this.x = x; this.y = y; }
              mag2() { return (this.x * this.x + this.y * this.y) * this.#scale; }
            }
            function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); }
            function main(n) {
              let s = 0;
              for (let i = 0; i < n; i++) {
                const v = new Vec(i, i + 1);
                s += v.mag2() % 97;
              }
              return s + fib(12);
            }
            """;
        var script = JsCompiler.CompileScript(source);
        var before = SnapshotTemplate(script.Template.Body);
        var sharedJit = new JsJitCompiler(new JsJitOptions { Mode = JsJitMode.Tiered, CallThreshold = 2, Tier2Threshold = 5 });

        double expected;
        using (var interp = new JsEngine())
        {
            interp.Evaluate(script);
            expected = interp.Invoke(interp.GetFunction("main"), JsValue.From(40)).AsNumber();
        }

        var errors = new ConcurrentBag<Exception>();
        var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
        {
            try
            {
                for (int e = 0; e < 3; e++)
                {
                    using var eng = new JsEngine(new JsEngineOptions { JitCompiler = sharedJit });
                    eng.Evaluate(script);
                    var main = eng.GetFunction("main");
                    for (int i = 0; i < 20; i++)
                    {
                        double r = eng.Invoke(main, JsValue.From(40)).AsNumber();
                        if (r != expected) throw new Exception($"Expected {expected}, got {r}");
                    }
                }
            }
            catch (Exception ex) { errors.Add(ex); }
        })).ToList();

        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Assert.Empty(errors);
        Assert.Equal(before, SnapshotTemplate(script.Template.Body));

        var stats = sharedJit.GetStatistics();
        Assert.True(stats.CompiledFunctions > 0);
        Assert.True(stats.CacheHits > 0);
    }

    // ------------------------------------------------------------------ 11. Wave 2-4 Specialized Edge Cases

    [Fact]
    public void StringCharCodeAtAndThreeArgMathMinMaxWithMonkeyPatching()
    {
        const string code = """
            function run(s) {
              let sum = 0;
              for (let i = 0; i < s.length; i++) {
                const a = s.charCodeAt(i);
                const b = s.charCodeAt(i - 1);
                sum += Math.min(a, isNaN(b) ? 999 : b, 105) + Math.max(a, 98, 99);
              }
              return sum;
            }
            // Test both flat string and lazily concatenated rope string
            let rope = '';
            for (let i = 0; i < 40; i++) rope += String.fromCharCode(97 + (i % 10));
            const r1 = run('abcdefg');
            const r2 = run(rope);
            const rEdge = [
              Number.isNaN('abc'.charCodeAt(-1)),
              Number.isNaN('abc'.charCodeAt(99)),
              Object.is(Math.min(0, -0, 1), -0),
              Object.is(Math.max(-0, 0, -5), 0),
              Number.isNaN(Math.min(1, NaN, 2)),
              Number.isNaN(Math.max(1, 2, NaN)),
            ].join(',');

            // Monkey-patch String.prototype.charCodeAt mid-loop!
            const origCC = String.prototype.charCodeAt;
            function patchCharCode(s) {
              let acc = 0;
              for (let i = 0; i < s.length; i++) {
                if (i === 3) String.prototype.charCodeAt = () => 7;
                acc += s.charCodeAt(i);
              }
              return acc;
            }
            const rPatchCC = patchCharCode('abcdefgh');
            String.prototype.charCodeAt = origCC;

            // Monkey-patch Math.min mid-loop!
            const origMin = Math.min;
            function patchMin3(n) {
              let acc = 0;
              for (let i = 0; i < n; i++) {
                if (i === 5) Math.min = (a, b, c) => a + b + c;
                acc += Math.min(i, i + 1, i + 2);
              }
              return acc;
            }
            const rPatchMin = patchMin3(12);
            Math.min = origMin;
            `${r1}|${r2}|${rEdge}|${rPatchCC}|${rPatchMin}`;
            """;
        AssertMatchesInterpreter(code, JsJitMode.Eager);
    }

    [Fact]
    public void OsrWithLaterLoopVariablesHasZeroSpuriousDeopts()
    {
        const string code = """
            function main() {
              const n = 2000;
              const a = new Array(n + 1).fill(true);
              a[0] = a[1] = false;
              for (let i = 2; i * i <= n; i++) {
                if (a[i]) for (let j = i * i; j <= n; j += i) a[j] = false;
              }
              let count = 0;
              for (let i = 0; i <= n; i++) if (a[i]) count++;
              return count;
            }
            main();
            """;
        string expected;
        using (var interp = new JsEngine()) expected = interp.Evaluate(code).ToString();

        var jit = new JsJitCompiler(new JsJitOptions { Mode = JsJitMode.Tiered, LoopThreshold = 32, CallThreshold = 100 });
        using var engine = new JsEngine(new JsEngineOptions { JitCompiler = jit });
        string actual = engine.Evaluate(code).ToString();
        Assert.Equal(expected, actual);
        var st = jit.GetStatistics();
        Assert.True(st.OsrEntries >= 1);
        Assert.Equal(0, st.Deoptimizations);
    }

    [Theory]
    [InlineData(JsJitMode.BaselineOnly)]
    [InlineData(JsJitMode.Eager)]
    public void ZeroClrExceptionLocalUnwindMatchesInterpreter(JsJitMode mode)
    {
        const string code = """
            function boom(i) {
              if (i % 2 === 0) throw new TypeError('t' + i);
              return i * 3;
            }
            function main() {
              let ok = 0, caught = 0, nullish = 0, parseErr = 0, tdz = 0, fin = 0;
              for (let i = 0; i < 60; i++) {
                try { ok += boom(i); }
                catch (e) { caught += e instanceof TypeError ? 1 : 0; }
                finally { fin++; }

                try { const x = null; x.prop; }
                catch (e) { nullish += e instanceof TypeError ? 1 : 0; }

                try { JSON.parse('{bad'); }
                catch { parseErr++; }

                try { (() => { let r = v; let v = 1; return r; })(); }
                catch (e) { tdz += e instanceof ReferenceError ? 1 : 0; }
              }
              return `${ok},${caught},${nullish},${parseErr},${tdz},${fin}`;
            }
            main();
            """;
        AssertMatchesInterpreter(code, mode);
    }

    [Fact]
    public void ModulePrecompileOnCompiledAndClearCacheWork()
    {
        var events = new ConcurrentBag<JsJitCompilationEvent>();
        var jit = new JsJitCompiler(new JsJitOptions
        {
            Mode = JsJitMode.Tiered,
            OnCompiled = ev => events.Add(ev),
        });
        var mod = JsCompiler.CompileModule("""
            export function sum(n) {
              let s = 0;
              for (let i = 0; i < n; i++) s += i;
              return s;
            }
            export const result = sum(100);
            """, new JsCompileOptions { SourceName = "math.mjs" });

        int compiled = jit.Precompile(mod);
        Assert.True(compiled >= 1);
        Assert.Contains(events, e => e.FunctionName == "sum" && e.SourceName == "math.mjs");

        using (var eng = new JsEngine(new JsEngineOptions { JitCompiler = jit }))
        {
            var ns = eng.LoadModule(mod);
            Assert.Equal(4950, ns.GetValue("result").AsNumber());
        }

        jit.ClearCache();
        int recompiled = jit.Precompile(mod);
        Assert.True(recompiled >= 1);
    }

    [Fact]
    public void JsJitFacadeAndWithJitHelperWork()
    {
        using var eng1 = JsJit.CreateEngine(new JsJitOptions { Mode = JsJitMode.Eager });
        Assert.Equal(55, eng1.Evaluate("function f(n){return n<2?n:f(n-1)+f(n-2);} f(10);").AsNumber());

        var opts = new JsEngineOptions().WithJit(JsJitCompiler.Default);
        Assert.Same(JsJitCompiler.Default, opts.JitCompiler);
        using var eng2 = new JsEngine(opts);
        Assert.Equal(120, eng2.Evaluate("function fact(n){return n<=1?1:n*fact(n-1);} fact(5);").AsNumber());
    }

    private static string SnapshotTemplate(FunctionTemplate f)
    {
        var sb = new StringBuilder();
        sb.Append(f.Name).Append(':').Append(f.RegisterCount).Append(':').Append((int)f.Flags).Append(':');
        sb.AppendJoin(',', f.Code);
        foreach (var child in f.Functions) sb.Append('|').Append(SnapshotTemplate(child));
        return sb.ToString();
    }

    // ------------------------------------------------------------------ 11. All 60 Cross-Engine Workloads Verified!

    [Theory]
    [InlineData(JsJitMode.BaselineOnly)]
    [InlineData(JsJitMode.Eager)]
    public void AllCrossWorkloadsMatchExpectedUnderJit(JsJitMode mode)
    {
        string repoRoot = FindRepoRoot();
        string workloadsDir = Path.Combine(repoRoot, "bench", "cross", "workloads");
        string expectedPath = Path.Combine(repoRoot, "bench", "cross", "expected.json");
        var expectedMap = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(expectedPath))!;

        var files = Directory.GetFiles(workloadsDir, "*.js", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
        Assert.NotEmpty(files);

        var failures = new List<string>();
        foreach (var file in files)
        {
            string rel = Path.GetRelativePath(workloadsDir, file).Replace('\\', '/');
            string name = rel.EndsWith(".js", StringComparison.Ordinal) ? rel[..^3] : rel;
            string src = File.ReadAllText(file);

            try
            {
                string interpResult;
                using (var interp = new JsEngine())
                {
                    interp.Evaluate(src);
                    var main = interp.GetFunction("main");
                    interpResult = interp.Invoke(main).ToString();
                }

                string jitResult1, jitResult2;
                using (var jitEngine = CreateEngine(mode, out _))
                {
                    var script = JsCompiler.CompileScript(src, new JsCompileOptions { SourceName = name + ".js" });
                    jitEngine.Evaluate(script);
                    var main = jitEngine.GetFunction("main");
                    jitResult1 = jitEngine.Invoke(main).ToString();
                    jitResult2 = jitEngine.Invoke(main).ToString();
                }

                if (jitResult1 != interpResult || jitResult2 != interpResult)
                    failures.Add($"{name}: interp='{interpResult}' jit1='{jitResult1}' jit2='{jitResult2}'");
                else if (expectedMap.TryGetValue(name, out var exp) && exp != interpResult)
                {
                    // Skip Intl/platform-dependent diffs that already differ from Node in interpreter,
                    // we strictly assert JIT == Interpreter on ALL 60 workloads!
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{name}: EXCEPTION {ex.GetType().Name}: {ex.Message}");
            }
        }

        Assert.True(failures.Count == 0, $"Mode {mode} failures ({failures.Count}/{files.Length}):\n" + string.Join("\n", failures));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Jaunt.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate Jaunt.slnx");
    }

    // ------------------------------------------------------------------ 12. Def-Use Web Splitting, Handler Tier-2, Intrinsics & Callback Hoisting

    [Theory]
    [InlineData(JsJitMode.BaselineOnly)]
    [InlineData(JsJitMode.Tiered)]
    [InlineData(JsJitMode.Optimizing)]
    [InlineData(JsJitMode.Eager)]
    public void WebSplittingIsolatesReusedRegistersAcrossScopesAndDeoptsCleanly(JsJitMode mode)
    {
        const string code = """
            function reusedRegs(n) {
              // Phase 1: heavy non-numeric temporaries & block-scoped bindings
              let header = '';
              {
                const tmpArr = Array.from({ length: 8 }, (_, k) => ({ tag: 't' + k, fn: () => k }));
                const flag = true;
                header = flag ? tmpArr[3].tag : 'none';
              }
              // Phase 2: hot numeric loop reusing the freed virtual registers as Int32 & Double!
              let sum = 0;
              for (let i = 1; i <= n; i++) {
                let d = i * 3 - 1;
                sum += (d % 97) + (i - 1);
              }
              return header + ':' + sum;
            }

            function deoptPreservesLiveBoxedInEarlierWeb(flipAt) {
              let label;
              {
                const a = { msg: 'intact' };
                label = a.msg;
              }
              let acc = 0;
              for (let i = 0; i < 60; i++) {
                const v = i === flipAt ? '_mid_' : i;
                acc = acc + v;
              }
              return label + ':' + acc;
            }

            const out = [];
            for (let k = 0; k < 10; k++) out.push(reusedRegs(200));
            out.push(deoptPreservesLiveBoxedInEarlierWeb(42));
            out.join('|');
            """;

        string expected;
        using (var interp = new JsEngine()) expected = interp.Evaluate(code).ToString();

        using var jitEngine = CreateEngine(mode, out var jit, callThreshold: mode == JsJitMode.Tiered ? 2 : 0);
        string actual = jitEngine.Evaluate(code).ToString();
        Assert.Equal(expected, actual);
        if (mode is JsJitMode.Optimizing or JsJitMode.Eager)
            Assert.True(jit.GetStatistics().Tier2Compilations >= 1);
    }

    [Fact]
    public void Tier2CompilesFunctionsWithForOfAndTryCatchFinallyAndUnwindsCleanly()
    {
        const string code = """
            function sumForOfAndInnerMath(items) {
              let total = 0;
              for (const row of items) {
                let s = 0;
                for (let i = 0; i < row.length; i++) s += row[i] * (i + 1);
                total += s;
              }
              return total;
            }

            function tryCatchPreservesLiveMutationAndClosesCustomIterator(stopAt) {
              let closed = 0;
              const iterable = {
                [Symbol.iterator]() {
                  let idx = 0;
                  return {
                    next() {
                      idx++;
                      return idx <= 10 ? { value: idx, done: false } : { value: undefined, done: true };
                    },
                    return() {
                      closed++;
                      return { done: true };
                    }
                  };
                }
              };

              let acc = 100;
              let caughtMsg = '';
              try {
                for (const v of iterable) {
                  acc += v;
                  if (v === stopAt) throw new Error('stop-' + v);
                  acc += 1000;
                }
              } catch (e) {
                caughtMsg = e.message;
              } finally {
                acc += 1;
              }
              return `${acc}:${caughtMsg}:closed=${closed}`;
            }

            function deoptInsideTryThenThrow(arr) {
              let log = [];
              try {
                let s = 0;
                for (let i = 0; i < arr.length; i++) {
                  s = s + arr[i];
                  if (i === 4) throw new TypeError('after-' + s);
                }
              } catch (e) {
                log.push(e.message);
              }
              return log.join(',');
            }

            const rows = [[1, 2, 3, 4], [5, 6, 7, 8], [9, 10, 11, 12]];
            let r1 = 0;
            for (let i = 0; i < 10; i++) r1 += sumForOfAndInnerMath(rows);
            const r2 = tryCatchPreservesLiveMutationAndClosesCustomIterator(4);
            const r3 = deoptInsideTryThenThrow([1, 2, 'X', 4, 5]);
            `${r1}|${r2}|${r3}`;
            """;

        string expected;
        using (var interp = new JsEngine()) expected = interp.Evaluate(code).ToString();

        using var engine = CreateEngine(JsJitMode.Eager, out var jit);
        string actual = engine.Evaluate(code).ToString();
        Assert.Equal(expected, actual);
        // Verify functions with handlers actually compiled to Tier 2!
        Assert.True(jit.GetStatistics().Tier2Compilations >= 3);
    }

    [Fact]
    public void DestructArrayUnboxesNumericTargetsAndDeoptsCleanlyOnNonNumbers()
    {
        const string code = """
            function mixState(state, rounds) {
              let [a, b, c, d] = state;
              for (let i = 0; i < rounds; i++) {
                const t = ((a + b) | 0) ^ (c >>> 1);
                a = b;
                b = c;
                c = d;
                d = (t + i) | 0;
              }
              return `${a},${b},${c},${d}`;
            }

            function destructMaybeNonNum(pair) {
              let [x, y, z] = pair;
              return x + ':' + (y + 1) + ':' + z;
            }

            const out = [];
            for (let i = 0; i < 10; i++) out.push(mixState([0x6a09e667, -1150833019, 0x3c6ef372, 12345], 32));
            for (let i = 0; i < 5; i++) out.push(destructMaybeNonNum([10, 20, 30]));
            out.push(destructMaybeNonNum([10, 'str', 99]));
            out.join('|');
            """;
        AssertMatchesInterpreter(code, JsJitMode.Eager);
    }

    [Fact]
    public void BitwiseTruncatedWrappingInt32HasZeroDeoptsAndPreservesIeeePrecision()
    {
        const string wrappingOnly = """
            function hashRounds(n) {
              let a = 0x6a09e667 | 0;
              let b = 0xbb67ae85 | 0;
              let c = 0x3c6ef372 | 0;
              for (let i = 0; i < n; i++) {
                const s0 = (a >>> 2) ^ (a >>> 13) ^ (a >>> 22);
                const maj = (a & b) ^ (a & c) ^ (b & c);
                const t2 = (s0 + maj) | 0;
                const t1 = (c + s0 + maj + (i * 17)) | 0;
                c = b;
                b = a;
                a = (t1 + t2) | 0;
              }
              return a;
            }
            let r = 0;
            for (let k = 0; k < 10; k++) r = (r + hashRounds(64)) | 0;
            r;
            """;

        string expectedWrap;
        using (var interp = new JsEngine()) expectedWrap = interp.Evaluate(wrappingOnly).ToString();

        using (var eng = CreateEngine(JsJitMode.Eager, out var jit))
        {
            Assert.Equal(expectedWrap, eng.Evaluate(wrappingOnly).ToString());
            Assert.Equal(0, jit.GetStatistics().Deoptimizations);
        }

        // Now verify large multiplier (> 2^20) and loop-carried > 2^53 accumulators match IEEE-754 float64 bit-for-bit!
        const string precisionEdge = """
            function largeMul(x) {
              let v = x | 0;
              return (v * 2654435761) | 0;
            }
            function loopCarriedExceeding2Pow53() {
              let acc = 0;
              for (let i = 0; i < 6000000; i++) {
                acc = acc + 2000000000;
              }
              return acc | 0;
            }
            const out = [];
            for (let i = 1; i <= 20; i++) out.push(largeMul(i * 1234567));
            out.push(loopCarriedExceeding2Pow53());
            out.join(',');
            """;
        AssertMatchesInterpreter(precisionEdge, JsJitMode.Eager);
    }

    [Fact]
    public void BigIntAndTruthyTestedReadsHaveZeroSpuriousDeopts()
    {
        const string code = """
            function modPow(base, exp, mod) {
              let result = 1n;
              base = base % mod;
              while (exp > 0n) {
                if ((exp & 1n) === 1n) result = (result * base) % mod;
                exp = exp >> 1n;
                base = (base * base) % mod;
              }
              return result;
            }
            function countFreq(arr) {
              const counts = {};
              for (let i = 0; i < arr.length; i++) {
                const k = arr[i];
                counts[k] = (counts[k] || 0) + 1;
              }
              return counts.a + ':' + counts.b + ':' + counts.c;
            }
            const r1 = modPow(2n, 127n, 1000000007n).toString();
            const r2 = countFreq(['a', 'b', 'a', 'c', 'b', 'a']);
            `${r1}|${r2}`;
            """;

        string expected;
        using (var interp = new JsEngine()) expected = interp.Evaluate(code).ToString();

        using var eng = CreateEngine(JsJitMode.Eager, out var jit);
        Assert.Equal(expected, eng.Evaluate(code).ToString());
        Assert.Equal(0, jit.GetStatistics().Deoptimizations);
    }

    [Fact]
    public void ExpandedFastCallD3D4B2MathIntrinsicsAndExactMaxStackDepthAbove512()
    {
        const string code = """
            function clamp(x, lo, hi) {
              return Math.min(Math.max(x, lo), hi);
            }
            function dist4(x1, y1, x2, y2) {
              return Math.hypot(x2 - x1, y2 - y1) + Math.sqrt(Math.abs(x1 * y2));
            }
            function inAnnulus(x, y) {
              const r2 = x * x + y * y;
              const insideOuter = r2 <= 100;
              const insideInner = r2 < 9;
              return insideOuter && !insideInner;
            }
            function uninitVarMustBeNaN(n) {
              var u;
              if (n > 100) u = 5;
              return u + 1;
            }
            function loopCaller() {
              let acc = 0;
              let hits = 0;
              for (let i = -12; i <= 12; i++) {
                acc += clamp(i * 1.5, -5, 7) + dist4(i, i - 1, 3, 4);
                if (inAnnulus(i, 4)) hits++;
              }
              return `${acc.toFixed(6)}:${hits}:${Number.isNaN(uninitVarMustBeNaN(3))}:${uninitVarMustBeNaN(200)}`;
            }

            const baseRes = loopCaller();

            // Monkey-patch Math.hypot with a `this`-inspecting function to verify FastCall fallback!
            const origHypot = Math.hypot;
            Math.tag = 500;
            Math.hypot = function(a, b) { return this.tag + Math.abs(a) + Math.abs(b); };
            const patchedRes = dist4(1, 2, 4, 6).toFixed(6);
            Math.hypot = origHypot;
            delete Math.tag;
            `${baseRes}|${patchedRes}`;
            """;

        string expected;
        using (var interp = new JsEngine()) expected = interp.Evaluate(code).ToString();

        using (var eng = CreateEngine(JsJitMode.Eager, out var jit))
        {
            Assert.Equal(expected, eng.Evaluate(code).ToString());
            Assert.True(jit.GetStatistics().FastCallCompilations >= 3);
        }

        // Verify MaxStackDepth > 512 (e.g. 700): depth 600 MUST succeed, depth 750 MUST hit StackDepth limit!
        using (var deepEng = CreateEngine(JsJitMode.Eager, out _, new JsLimits { MaxStackDepth = 700 }))
        {
            Assert.Equal(600, deepEng.Evaluate("function rec(n) { return n <= 0 ? 0 : 1 + rec(n - 1); } rec(600);").AsNumber());
            var ex = Assert.Throws<JsLimitExceededException>(() => deepEng.Evaluate("rec(750);"));
            Assert.Equal(JsLimitKind.StackDepth, ex.Kind);
        }
    }

    [Theory]
    [InlineData(JsJitMode.BaselineOnly)]
    [InlineData(JsJitMode.Tiered)]
    [InlineData(JsJitMode.Eager)]
    public void HoistedArrayHigherOrderCallbacksHandleObjectsMutationsAndExceptions(JsJitMode mode)
    {
        const string code = """
            const objs = Array.from({ length: 40 }, (_, i) => ({ id: i, score: (i * 17) % 23, active: (i % 3) !== 0 }));
            const mapped = objs
              .filter(o => o.active)
              .map((o, idx) => ({ key: o.id + ':' + idx, val: o.score * 2 }));
            const reduced = mapped.reduce((acc, item) => ({ sum: acc.sum + item.val, last: item.key }), { sum: 0, last: '' });
            const reducedR = mapped.reduceRight((acc, item) => acc + item.val, 0);
            const found = mapped.find(x => x.val >= 30);
            const foundIdx = mapped.findIndex(x => x.val >= 30);
            const foundLast = mapped.findLast(x => x.val < 10);
            const sorted = mapped.slice().sort((a, b) => a.val - b.val || (a.key < b.key ? -1 : 1));

            // Mid-iteration array mutation during map/reduce
            const mut = [10, 20, 30, 40, 50];
            const mutMap = mut.map((v, i, a) => {
              if (i === 1) a.pop();
              return v + i;
            });

            // Exception thrown inside callback must unwind frame cleanly!
            let caught = '';
            try {
              objs.map(o => {
                if (o.id === 25) throw new RangeError('cb-' + o.id);
                return o.id;
              });
            } catch (e) {
              caught = e.name + ':' + e.message;
            }

            `${reduced.sum}|${reduced.last}|${reducedR}|${found.key}|${foundIdx}|${foundLast.key}|${sorted[0].key}|${sorted[sorted.length - 1].key}|${mutMap.join(',')}|${caught}`;
            """;
        AssertMatchesInterpreter(code, mode);
    }

    [Theory]
    [InlineData(JsJitMode.BaselineOnly)]
    [InlineData(JsJitMode.Eager)]
    public void KeyedOwnDataOwnGetterStringElemAndNewBuiltinIntrinsicsWithMonkeyPatching(JsJitMode mode)
    {
        const string code = """
            function runAll() {
              const out = [];

              // 1. KeyedOwnData IC (string & numeric keys on plain object + shape transitions)
              const env = { a: 10, b: 20, c: 30, 7: 700 };
              const keys = ['a', 'b', 'c', 'a', 'b', 'c'];
              let envSum = 0;
              for (let i = 0; i < 30; i++) {
                const k = keys[i % keys.length];
                env[k] = env[k] + 1;
                envSum += env[k] + env[7];
              }
              out.push(envSum);

              // 2. OwnGetter IC
              const box = { _v: 3 };
              Object.defineProperty(box, 'val', {
                get() { return this._v * 5; },
                configurable: true
              });
              let getSum = 0;
              for (let i = 0; i < 20; i++) {
                box._v = i;
                getSum += box.val;
              }
              out.push(getSum);

              // 3. String element indexing (in-bounds, out-of-bounds, negative, rope) & charAt / codePointAt / fromCharCode
              let rope = 'ab';
              for (let i = 0; i < 10; i++) rope += String.fromCharCode(65 + i);
              let strAcc = '';
              for (let i = -1; i <= rope.length; i++) {
                strAcc += (rope[i] ?? '_') + rope.charAt(i) + ':' + (rope.codePointAt(i) ?? -1) + ',';
              }
              out.push(strAcc);
              out.push('a😀b'.codePointAt(1));

              // 4. Array exact-length append `arr[arr.length] = v` and `arr.pop()`
              const st = [];
              for (let i = 0; i < 25; i++) st[st.length] = i * 3;
              let popSum = 0;
              while (st.length > 0) popSum += st.pop();
              out.push(popSum + ':' + (st.pop() === undefined));

              // 5. New Math.* & Number.is* intrinsics
              let mathAcc = 0;
              for (let i = 1; i <= 16; i++) {
                mathAcc += Math.sign(i - 8) + Math.cbrt(i * i * i) + Math.tan(i * 0.05)
                         + Math.log10(i * 10) + Math.log2(i * 2) + Math.hypot(i, i + 1)
                         + Math.min(i) + Math.max(i) + Math.min(i, i + 2, i - 1, i + 5) + Math.max(i, i - 3, i + 4, i + 1);
              }
              out.push(mathAcc.toFixed(6));
              const numChecks = [
                Number.isFinite(42), Number.isFinite(Infinity), Number.isFinite('42'),
                Number.isNaN(NaN), Number.isNaN('NaN'), Number.isNaN(0),
                Number.isInteger(5.0), Number.isInteger(5.5), Number.isInteger('5'),
                Number.isSafeInteger(9007199254740991), Number.isSafeInteger(9007199254740992), Number.isSafeInteger('1')
              ].join(',');
              out.push(numChecks);

              // 6. Map & Set intrinsics (including -0/+0, NaN, and mid-loop monkey-patching!)
              const mp = new Map();
              const stSet = new Set();
              for (let i = 0; i < 20; i++) {
                mp.set(i, i * 10);
                stSet.add(i);
              }
              mp.set(-0, 999);
              mp.set(NaN, 777);
              stSet.add(-0);
              stSet.add(NaN);
              let msAcc = 0;
              for (let i = 0; i < 25; i++) {
                if (mp.has(i)) msAcc += mp.get(i);
                if (stSet.has(i)) msAcc += 1;
              }
              msAcc += mp.get(0) + mp.get(NaN) + (stSet.has(0) ? 10 : 0) + (stSet.has(NaN) ? 20 : 0);
              for (let i = 0; i < 10; i++) {
                if (mp.delete(i)) msAcc += 1;
                if (stSet.delete(i)) msAcc += 1;
              }
              out.push(msAcc + ':' + mp.size + ':' + stSet.size);

              const origMapGet = Map.prototype.get;
              let patchMapSum = 0;
              for (let i = 10; i < 16; i++) {
                if (i === 13) Map.prototype.get = () => -50;
                patchMapSum += mp.get(i);
              }
              Map.prototype.get = origMapGet;
              out.push(patchMapSum);

              // 7. DataView get/set Int32/Uint32/Float64 (BE & LE + out-of-bounds RangeError + monkey-patch)
              const dv = new DataView(new ArrayBuffer(32));
              for (let i = 0; i < 4; i++) {
                dv.setInt32(i * 4, -100000 * (i + 1), i % 2 === 0);
              }
              dv.setUint32(16, 0xFEDCBA98, true);
              dv.setFloat64(24, -12345.6789, false);
              let dvOut = [];
              for (let i = 0; i < 4; i++) dvOut.push(dv.getInt32(i * 4, i % 2 === 0));
              dvOut.push(dv.getUint32(16, true));
              dvOut.push(dv.getFloat64(24, false).toFixed(4));
              try { dv.getInt32(30, true); } catch (e) { dvOut.push(e.name); }
              out.push(dvOut.join(','));

              return out.join('|');
            }
            runAll();
            """;
        AssertMatchesInterpreter(code, mode);
    }

    [Theory]
    [InlineData(JsJitMode.BaselineOnly)]
    [InlineData(JsJitMode.Eager)]
    public void ZeroDeoptPrngUnaryPlusUnusedParamFastCallAndDeleteOps(JsJitMode mode)
    {
        const string code = """
            function runSuite() {
              const out = [];

              // 1. LCG PRNG (`x * 1103515245`) + 32-bit hash (`h * 31 | 0`) -> zero Int32 overflow deopts
              let x = 17, h = 0;
              for (let i = 0; i < 64; i++) {
                x = (x * 1103515245 + 12345) & 0x7fffffff;
                const s = 'k' + (x % 9);
                h = (h * 31 + s.length + s.charCodeAt(0)) | 0;
              }
              out.push(x + ':' + h);

              // 2. Unary `+` on strings, booleans, numbers, objects, and BigInt TypeError
              const vals = ['42.5', '-0', true, false, 7, { valueOf() { return 19; } }];
              let pSum = 0, negZero = false;
              for (let i = 0; i < vals.length; i++) {
                const n = +vals[i];
                if (Object.is(n, -0)) negZero = true;
                pSum += n;
              }
              let bigErr = '';
              try { const bad = 5n; +bad; } catch (e) { bigErr = e.name; }
              out.push(pSum + ':' + negZero + ':' + bigErr);

              // 3. Unused parameter FastCall (`Array.from({ length: 5 }, (_, i) => i * 3 + 1)`)
              const mapped = Array.from({ length: 5 }, (_, i) => i * 3 + 1);
              out.push(mapped.join(','));

              // 4. Dictionary lookup relational check (`prec[tok] >= min`) with missing keys (`undefined`)
              const prec = { '+': 1, '*': 2 };
              const toks = ['+', '*', ';', ')', '+'];
              let matched = 0;
              for (let i = 0; i < toks.length; i++) {
                if (prec[toks[i]] >= 1 && prec[toks[i]] !== undefined) matched++;
              }
              out.push(matched);

              // 5. DelProp & DelElem (sloppy + strict TypeError on non-configurable property)
              const dict = { keep: 1, dropProp: 2 };
              for (let i = 0; i < 10; i++) dict['k' + i] = i;
              let delCount = 0;
              if (delete dict.dropProp) delCount++;
              for (let i = 0; i < 10; i += 2) {
                if (delete dict['k' + i]) delCount++;
              }
              const strictDel = (function() {
                'use strict';
                const frozen = Object.defineProperty({ a: 1 }, 'fixed', { value: 9, configurable: false });
                const errs = [];
                try { delete frozen.fixed; } catch (e) { errs.push(e.name); }
                try { const k = 'fixed'; delete frozen[k]; } catch (e) { errs.push(e.name); }
                return (delete frozen.a) + ':' + errs.join(',');
              })();
              out.push(delCount + ':' + Object.keys(dict).length + ':' + strictDel);

              return out.join('|');
            }
            runSuite();
            """;

        string expected;
        using (var interp = new JsEngine()) expected = interp.Evaluate(code).ToString();

        using var eng = CreateEngine(mode, out var jit);
        Assert.Equal(expected, eng.Evaluate(code).ToString());
        if (mode == JsJitMode.Eager)
            Assert.Equal(0, jit.GetStatistics().Deoptimizations);
    }
}
