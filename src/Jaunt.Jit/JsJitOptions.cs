using System;

namespace Jaunt.Jit;

/// <summary>Compilation tiering strategy for <see cref="JsJitCompiler"/>.</summary>
public enum JsJitMode
{
    /// <summary>
    /// Default tiered compilation: cold code runs in the interpreter, warm functions compile to Tier 1
    /// (Baseline IL JIT) or OSR, and hot functions upgrade to Tier 2 (Type-Specialized Optimizing JIT).
    /// </summary>
    Tiered = 0,
    /// <summary>Compile hot functions only to Tier 1 Baseline IL JIT (no speculative unboxing/deopt).</summary>
    BaselineOnly = 1,
    /// <summary>Compile hot functions directly to Tier 2 Optimizing JIT when eligible (falling back to Tier 1 otherwise).</summary>
    Optimizing = 2,
    /// <summary>Compile every eligible function eagerly on its very first invocation (CallThreshold = 0).</summary>
    Eager = 3,
}

/// <summary>Diagnostic event raised whenever <see cref="JsJitCompiler"/> compiles a function.</summary>
public readonly struct JsJitCompilationEvent
{
    /// <summary>Function display name (empty for anonymous functions).</summary>
    public string FunctionName { get; init; }
    /// <summary>Source file / script name.</summary>
    public string SourceName { get; init; }
    /// <summary>Compiled tier (1 = Baseline, 2 = Optimizing).</summary>
    public int Tier { get; init; }
    /// <summary>Whether compilation was triggered by a hot loop (OSR).</summary>
    public bool IsOsr { get; init; }
    /// <summary>Whether a specialized unboxed numeric fast-call entry was also generated.</summary>
    public bool HasFastCall { get; init; }
    /// <summary>Length of the bytecode word array.</summary>
    public int BytecodeLength { get; init; }
    /// <summary>Number of virtual registers in the function.</summary>
    public int RegisterCount { get; init; }
    /// <summary>Elapsed time spent compiling this function.</summary>
    public TimeSpan CompileDuration { get; init; }
}

/// <summary>Configuration for <see cref="JsJitCompiler"/>.</summary>
public sealed class JsJitOptions
{
    /// <summary>Default options (tiered JIT with OSR, Tier 2 specialization, fast calls, and intrinsics enabled).</summary>
    public static JsJitOptions Default { get; } = new();

    /// <summary>Compilation tiering strategy.</summary>
    public JsJitMode Mode { get; init; } = JsJitMode.Tiered;

    /// <summary>
    /// Invocations of a function in a realm before triggering JIT compilation. Ignored when <see cref="Mode"/> is
    /// <see cref="JsJitMode.Eager"/> (which uses 0). Default: 8.
    /// </summary>
    public int CallThreshold { get; init; } = 8;

    /// <summary>
    /// Loop back-edge iterations in a realm before triggering On-Stack Replacement (OSR). Default: 128.
    /// </summary>
    public int LoopThreshold { get; init; } = 128;

    /// <summary>
    /// Invocations in Tier 1 before upgrading to Tier 2 Optimizing JIT (in <see cref="JsJitMode.Tiered"/> mode). Default: 32.
    /// </summary>
    public int Tier2Threshold { get; init; } = 32;

    /// <summary>Enables On-Stack Replacement (entering JIT mid-loop on single-call scripts). Default: true.</summary>
    public bool EnableOsr { get; init; } = true;

    /// <summary>Enables Tier 2 type-specialized register unboxing (Int32/Double locals). Default: true.</summary>
    public bool EnableTier2 { get; init; } = true;

    /// <summary>Enables specialized unboxed numeric fast-call &amp; direct self-recursion entries. Default: true.</summary>
    public bool EnableFastCalls { get; init; } = true;

    /// <summary>Enables guarded inlining of hot builtins (<c>Math.*</c>, <c>Array.prototype.push</c>). Default: true.</summary>
    public bool EnableIntrinsics { get; init; } = true;

    /// <summary>Maximum bytecode word length eligible for JIT compilation (avoids compiling huge one-shot bundles). Default: 16384.</summary>
    public int MaxBytecodeLength { get; init; } = 16_384;

    /// <summary>Maximum virtual register count eligible for JIT compilation. Default: 256.</summary>
    public int MaxRegisterCount { get; init; } = 256;

    /// <summary>
    /// Maximum speculative deoptimizations per function in a realm before demoting permanently to Tier 1 Baseline JIT. Default: 4.
    /// </summary>
    public int MaxDeoptimizations { get; init; } = 4;

    /// <summary>
    /// When true, creating a <see cref="JsJitCompiler"/> on a runtime without dynamic code compilation (such as NativeAOT)
    /// throws <see cref="PlatformNotSupportedException"/> instead of falling back gracefully to the interpreter.
    /// </summary>
    public bool RequireJit { get; init; }

    /// <summary>Optional diagnostic callback invoked after each function compilation.</summary>
    public Action<JsJitCompilationEvent>? OnCompiled { get; init; }
}
