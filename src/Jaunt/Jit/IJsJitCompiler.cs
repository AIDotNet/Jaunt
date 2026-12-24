using System;
using Jaunt.Compiler;
using Jaunt.Runtime;

namespace Jaunt
{
    /// <summary>Snapshot of JIT compiler counters.</summary>
    public readonly struct JsJitStatistics
    {
        /// <summary>Total number of functions compiled into native machine code.</summary>
        public long CompiledFunctions { get; init; }
        /// <summary>Number of Tier 1 (baseline IL) compilations performed.</summary>
        public long Tier1Compilations { get; init; }
        /// <summary>Number of Tier 2 (optimizing type-specialized) compilations performed.</summary>
        public long Tier2Compilations { get; init; }
        /// <summary>Number of specialized unboxed fast-call entries compiled.</summary>
        public long FastCallCompilations { get; init; }
        /// <summary>Number of On-Stack Replacement (OSR) loop entries into JIT-compiled code.</summary>
        public long OsrEntries { get; init; }
        /// <summary>Number of speculative deoptimizations (bailouts back to baseline/interpreter).</summary>
        public long Deoptimizations { get; init; }
        /// <summary>Number of cache hits reusing an already-compiled function across realms/engines.</summary>
        public long CacheHits { get; init; }
        /// <summary>Number of functions skipped (unsupported shape, size limit, or policy).</summary>
        public long SkippedFunctions { get; init; }
        /// <summary>Cumulative time spent emitting IL and creating JIT methods.</summary>
        public TimeSpan TotalCompileTime { get; init; }
    }

    /// <summary>
    /// Pluggable JIT compiler backend for <see cref="JsEngine"/>. The core <c>Jaunt</c> package stays 100%
    /// NativeAOT-compatible without any dynamic code generation; users running on JIT-capable runtimes (CoreCLR)
    /// can install the <c>Jaunt.Jit</c> package and assign <see cref="JsEngineOptions.JitCompiler"/>.
    /// </summary>
    public interface IJsJitCompiler
    {
        /// <summary>Whether dynamic native code generation is supported in the current runtime.</summary>
        bool IsSupported { get; }

        /// <summary>Returns a snapshot of compilation and execution statistics.</summary>
        JsJitStatistics GetStatistics();

        /// <summary>Clears cached compiled methods.</summary>
        void ClearCache();
    }
}

namespace Jaunt.Runtime
{
    /// <summary>
    /// Compiled native entry point for a <see cref="FunctionTemplate"/>. Contract: <paramref name="frame"/> is
    /// already pushed at <c>vm.Sp - 1</c> and remains pushed on normal return (the caller applies [[Construct]]
    /// return semantics if needed and pops the frame). If <c>frame.Pc != 0</c>, execution enters at that OSR PC.
    /// </summary>
    internal delegate JsValue JsJitEntry(Vm vm, Frame frame);

    /// <summary>Unboxed numeric fast-call entry for 0-argument pure numeric functions.</summary>
    internal delegate double JsJitFastD0(Vm vm, JsClosure callee, int depthRemaining);
    /// <summary>Unboxed numeric fast-call entry for 1-argument pure numeric functions.</summary>
    internal delegate double JsJitFastD1(Vm vm, JsClosure callee, double a0, int depthRemaining);
    /// <summary>Unboxed numeric fast-call entry for 2-argument pure numeric functions.</summary>
    internal delegate double JsJitFastD2(Vm vm, JsClosure callee, double a0, double a1, int depthRemaining);
    /// <summary>Unboxed numeric fast-call entry for 3-argument pure numeric functions.</summary>
    internal delegate double JsJitFastD3(Vm vm, JsClosure callee, double a0, double a1, double a2, int depthRemaining);
    /// <summary>Unboxed numeric fast-call entry for 4-argument pure numeric functions.</summary>
    internal delegate double JsJitFastD4(Vm vm, JsClosure callee, double a0, double a1, double a2, double a3, int depthRemaining);
    /// <summary>Unboxed numeric-to-boolean predicate fast-call entry (e.g. Array.prototype.filter/some/every).</summary>
    internal delegate bool JsJitFastB1(Vm vm, JsClosure callee, double a0, int depthRemaining);
    /// <summary>Unboxed 2-argument numeric-to-boolean predicate fast-call entry.</summary>
    internal delegate bool JsJitFastB2(Vm vm, JsClosure callee, double a0, double a1, int depthRemaining);

    /// <summary>Built-in function intrinsic identity for sound, realm-independent JIT inlining.</summary>
    internal enum BuiltinIntrinsic : byte
    {
        None = 0,
        ArrayPush = 1,
        MathSqrt = 2,
        MathAbs = 3,
        MathFloor = 4,
        MathCeil = 5,
        MathTrunc = 6,
        MathRound = 7,
        MathSin = 8,
        MathCos = 9,
        MathLog = 10,
        MathExp = 11,
        MathFround = 12,
        MathClz32 = 13,
        MathPow = 14,
        MathImul = 15,
        MathMin = 16,
        MathMax = 17,
        MathAtan2 = 18,
        StringCharCodeAt = 19,
        MathSign = 20,
        MathCbrt = 21,
        MathTan = 22,
        MathLog10 = 23,
        MathLog2 = 24,
        MathHypot = 25,
        StringFromCharCode = 26,
        StringCharAt = 27,
        StringCodePointAt = 28,
        NumberIsFinite = 29,
        NumberIsInteger = 30,
        NumberIsNaN = 31,
        NumberIsSafeInteger = 32,
        MapGet = 33,
        MapHas = 34,
        MapSet = 35,
        MapDelete = 36,
        SetHas = 37,
        SetAdd = 38,
        SetDelete = 39,
        DataViewGetInt32 = 40,
        DataViewGetUint32 = 41,
        DataViewGetFloat64 = 42,
        DataViewSetInt32 = 43,
        DataViewSetUint32 = 44,
        DataViewSetFloat64 = 45,
        ArrayPop = 46,
    }

    /// <summary>Internal runtime contract implemented by <c>Jaunt.Jit</c>.</summary>
    internal interface IJsJitRuntime : IJsJitCompiler
    {
        int CallThreshold { get; }
        int LoopThreshold { get; }
        int Tier2Threshold { get; }
        bool EnableOsr { get; }

        /// <summary>Compiles or retrieves a cached compiled entry for <paramref name="template"/>.</summary>
        JsJitEntry? CompileOrGet(FunctionTemplate template, Feedback feedback, bool isOsr, int osrPc);

        /// <summary>Upgrades a hot Tier 1 function to Tier 2 optimizing code.</summary>
        JsJitEntry? TryUpgradeTier2(FunctionTemplate template, Feedback feedback);

        /// <summary>Records a speculative deoptimization bailout and optionally demotes to Tier 1.</summary>
        void RecordDeopt(FunctionTemplate template, Feedback feedback);
    }
}
