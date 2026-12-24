using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using Jaunt.Compiler;
using Jaunt.Runtime;

namespace Jaunt.Jit;

/// <summary>
/// Thread-safe, shareable tiered IL JIT compiler for <see cref="JsEngine"/>.
/// <para>
/// Compiled native code is cached per <see cref="FunctionTemplate"/> in a <see cref="ConditionalWeakTable{TKey, TValue}"/>
/// so that:
/// <list type="bullet">
///   <item>Compiled <see cref="JsScript"/> and <see cref="JsModule"/> instances remain 100% immutable and shareable across engines and threads.</item>
///   <item>Multiple <see cref="JsEngine"/> / <see cref="JsPlugin{TInput, TOutput}"/> FreshRealm instances share the same JIT-compiled machine code while keeping inline caches (<c>Feedback.Ics</c>) strictly realm-private.</item>
///   <item>Compiled methods are automatically collected by the GC when their <see cref="JsScript"/> / <see cref="JsModule"/> becomes unreachable.</item>
/// </list>
/// </para>
/// </summary>
public sealed class JsJitCompiler : IJsJitCompiler, IJsJitRuntime
{
    /// <summary>Shared default JIT compiler instance (Tiered mode, OSR + Tier 2 + FastCalls + Intrinsics enabled).</summary>
    public static JsJitCompiler Default { get; } = new();

    private readonly JsJitOptions _options;
    private ConditionalWeakTable<FunctionTemplate, CompiledFunction> _cache = new();

    private long _compiledFunctions;
    private long _tier1Compilations;
    private long _tier2Compilations;
    private long _fastCallCompilations;
    private long _osrEntries;
    private long _deoptimizations;
    private long _cacheHits;
    private long _skippedFunctions;
    private long _compileTicks;

    /// <summary>Creates a new JIT compiler with the given options (or <see cref="JsJitOptions.Default"/>).</summary>
    public JsJitCompiler(JsJitOptions? options = null)
    {
        _options = options ?? JsJitOptions.Default;
        if (_options.RequireJit && !IsSupported)
            throw new PlatformNotSupportedException("Jaunt.Jit requires a .NET runtime that supports dynamic native code generation (CoreCLR). On NativeAOT hosts, omit JitCompiler or set RequireJit = false.");
    }

    /// <summary>Options this compiler was created with.</summary>
    public JsJitOptions Options => _options;

    /// <inheritdoc />
    public bool IsSupported => RuntimeFeature.IsDynamicCodeCompiled;

    int IJsJitRuntime.CallThreshold => _options.Mode == JsJitMode.Eager ? 0 : Math.Max(0, _options.CallThreshold);
    int IJsJitRuntime.LoopThreshold => _options.Mode == JsJitMode.Eager ? 1 : Math.Max(1, _options.LoopThreshold);
    int IJsJitRuntime.Tier2Threshold => _options.Mode == JsJitMode.Tiered ? Math.Max(1, _options.Tier2Threshold) : int.MaxValue;
    bool IJsJitRuntime.EnableOsr => _options.EnableOsr;

    /// <inheritdoc />
    public JsJitStatistics GetStatistics() => new()
    {
        CompiledFunctions = Volatile.Read(ref _compiledFunctions),
        Tier1Compilations = Volatile.Read(ref _tier1Compilations),
        Tier2Compilations = Volatile.Read(ref _tier2Compilations),
        FastCallCompilations = Volatile.Read(ref _fastCallCompilations),
        OsrEntries = Volatile.Read(ref _osrEntries),
        Deoptimizations = Volatile.Read(ref _deoptimizations),
        CacheHits = Volatile.Read(ref _cacheHits),
        SkippedFunctions = Volatile.Read(ref _skippedFunctions),
        TotalCompileTime = TimeSpan.FromTicks((long)(Volatile.Read(ref _compileTicks) * (10_000_000.0 / Stopwatch.Frequency))),
    };

    /// <inheritdoc />
    public void ClearCache() => Volatile.Write(ref _cache, new ConditionalWeakTable<FunctionTemplate, CompiledFunction>());

    /// <summary>
    /// Eagerly JIT-compiles functions in <paramref name="script"/> so the very first invocation runs native code.
    /// Returns the number of functions compiled.
    /// </summary>
    public int Precompile(JsScript script, bool includeNested = true)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (!IsSupported) return 0;
        return PrecompileTemplate(script.Template.Body, includeNested);
    }

    /// <summary>
    /// Eagerly JIT-compiles functions in <paramref name="module"/> so the very first invocation runs native code.
    /// Returns the number of functions compiled.
    /// </summary>
    public int Precompile(JsModule module, bool includeNested = true)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (!IsSupported) return 0;
        return PrecompileTemplate(module.Template.Body, includeNested);
    }

    private int PrecompileTemplate(FunctionTemplate t, bool includeNested)
    {
        int count = 0;
        var entry = GetOrCreateEntry(t);
        if (!entry.Skipped && EnsureCompiled(t, entry, wantTier2: _options.EnableTier2 && _options.Mode != JsJitMode.BaselineOnly, isOsr: false) != null)
            count++;
        if (includeNested)
        {
            foreach (var child in t.Functions)
                count += PrecompileTemplate(child, includeNested: true);
        }
        return count;
    }

    JsJitEntry? IJsJitRuntime.CompileOrGet(FunctionTemplate t, Feedback fb, bool isOsr, int osrPc)
    {
        // Avoid compiling throwaway one-shot eval / new Function scripts unless they are genuinely hot or have a hot loop!
        if (!isOsr && _options.Mode != JsJitMode.Eager)
        {
            if ((t.Flags & FunctionFlags.ScriptBody) != 0 && t.Code.Length < 128 && fb.Hotness < 256)
                return null;
            if (t.Script?.SourceName is "<eval>" or "anonymous" or "<Function>" && fb.Hotness < 64)
                return null;
        }
        var entry = GetOrCreateEntry(t);
        if (entry.Skipped)
        {
            fb.JitTier = 255;
            return null;
        }
        var an = entry.Analysis;
        if (an == null && IsEligibleForJit(t))
        {
            lock (entry)
            {
                an = entry.Analysis ??= BytecodeAnalyzerCache(t);
            }
        }
        // In Tiered mode, defer Baseline compilation of non-Tier2 loopless functions until genuinely hot
        // so one-shot outer wrappers / large AST dispatchers don't stall warmup with multi-ms RyuJIT churn.
        if (!isOsr && _options.Mode == JsJitMode.Tiered && an is { HasCoroutines: false, HasDynamicScope: false, Tier2Eligible: false }
            && an.LoopHeaders.Count == 0 && t.Code.Length >= 40)
        {
            int minHotness = Math.Max(_options.CallThreshold * 16, t.Code.Length);
            if (fb.Hotness < minHotness)
                return null;
        }
        bool allowTier2 = _options.EnableTier2
            && _options.Mode != JsJitMode.BaselineOnly
            && fb.JitDeoptCount < _options.MaxDeoptimizations;
        // OSR / Optimizing / Eager, OR FastCall-eligible pure numeric functions: go straight to Tier 2 on first compile!
        bool directTier2 = an is { Tier2Eligible: true, FastCallEligible: true };
        bool wantTier2 = allowTier2 && (isOsr || directTier2 || _options.Mode is JsJitMode.Optimizing or JsJitMode.Eager);

        var compiled = EnsureCompiled(t, entry, wantTier2, isOsr);
        if (compiled == null)
        {
            fb.JitTier = 255;
            return null;
        }

        if (isOsr) Interlocked.Increment(ref _osrEntries);
        fb.JitEntry = compiled;
        // Mark JitTier = 2 (final tier) whenever no further upgrade is possible so JitCallClosure hits its inline fast path
        // and JitGetOrCompileOnEntry never re-invokes TryUpgradeTier2 for Tier-2-ineligible or BaselineOnly functions!
        bool isFinalTier = entry.Tier2 != null
            || entry.Tier2Ineligible
            || !allowTier2;
        fb.JitTier = isFinalTier ? (byte)2 : (byte)1;
        if (entry.Tier2 != null && ReferenceEquals(compiled, entry.Tier2) && entry.FastCall != null)
            fb.JitFastEntry = entry.FastCall;
        return compiled;
    }

    JsJitEntry? IJsJitRuntime.TryUpgradeTier2(FunctionTemplate t, Feedback fb)
    {
        if (!_options.EnableTier2 || _options.Mode == JsJitMode.BaselineOnly || fb.JitDeoptCount >= _options.MaxDeoptimizations)
        {
            fb.JitTier = 2; // stop checking upgrade threshold
            return fb.JitEntry;
        }
        var entry = GetOrCreateEntry(t);
        if (entry.Skipped) return fb.JitEntry;
        var t2 = EnsureCompiled(t, entry, wantTier2: true, isOsr: false);
        if (t2 != null && entry.Tier2 != null)
        {
            fb.JitEntry = entry.Tier2;
            fb.JitTier = 2;
            if (entry.FastCall != null) fb.JitFastEntry = entry.FastCall;
            return entry.Tier2;
        }
        fb.JitTier = 2; // not eligible for Tier 2; stay on Tier 1 without re-checking
        return fb.JitEntry;
    }

    void IJsJitRuntime.RecordDeopt(FunctionTemplate t, Feedback fb)
    {
        Interlocked.Increment(ref _deoptimizations);
        if (fb.JitDeoptCount < byte.MaxValue) fb.JitDeoptCount++;
        if (fb.JitDeoptCount >= _options.MaxDeoptimizations)
        {
            // Demote this realm's Feedback to Tier 1 Baseline (never deopts!)
            var entry = GetOrCreateEntry(t);
            var t1 = EnsureCompiled(t, entry, wantTier2: false, isOsr: false);
            fb.JitFastEntry = null;
            if (t1 != null)
            {
                fb.JitEntry = t1;
                fb.JitTier = 2; // prevent re-upgrading to Tier 2
            }
            else
            {
                fb.JitEntry = null;
                fb.JitTier = 255;
            }
        }
    }

    private CompiledFunction GetOrCreateEntry(FunctionTemplate t)
    {
        var cache = Volatile.Read(ref _cache);
        if (cache.TryGetValue(t, out var existing))
            return existing;
        return cache.GetValue(t, static _ => new CompiledFunction());
    }

    private JsJitEntry? EnsureCompiled(FunctionTemplate t, CompiledFunction entry, bool wantTier2, bool isOsr)
    {
        // Fast lock-free cache hit check
        if (wantTier2)
        {
            var t2 = Volatile.Read(ref entry.Tier2);
            if (t2 != null) { Interlocked.Increment(ref _cacheHits); return t2; }
            if (entry.Tier2Ineligible)
            {
                var t1Hit = Volatile.Read(ref entry.Tier1);
                if (t1Hit != null) { Interlocked.Increment(ref _cacheHits); return t1Hit; }
            }
        }
        else
        {
            var t1 = Volatile.Read(ref entry.Tier1);
            if (t1 != null) { Interlocked.Increment(ref _cacheHits); return t1; }
        }

        lock (entry)
        {
            if (entry.Skipped) return null;
            if (!IsEligibleForJit(t))
            {
                entry.Skipped = true;
                Interlocked.Increment(ref _skippedFunctions);
                return null;
            }

            entry.Analysis ??= BytecodeAnalyzerCache(t);
            if (entry.Analysis.HasCoroutines || entry.Analysis.HasDynamicScope)
            {
                entry.Skipped = true;
                Interlocked.Increment(ref _skippedFunctions);
                return null;
            }

            if (wantTier2 && !entry.Tier2Ineligible)
            {
                if (entry.Tier2 != null) { Interlocked.Increment(ref _cacheHits); return entry.Tier2; }
                if (entry.Analysis.Tier2Eligible)
                {
                    long ts = Stopwatch.GetTimestamp();
                    var (t2, fast) = OptimizingJitCompiler.Compile(t, entry.Analysis, _options);
                    long elapsed = Stopwatch.GetTimestamp() - ts;
                    entry.FastCall = fast;
                    Volatile.Write(ref entry.Tier2, t2);
                    Interlocked.Add(ref _compileTicks, elapsed);
                    Interlocked.Increment(ref _compiledFunctions);
                    Interlocked.Increment(ref _tier2Compilations);
                    if (fast != null) Interlocked.Increment(ref _fastCallCompilations);
                    NotifyCompiled(t, tier: 2, isOsr, hasFastCall: fast != null, elapsed);
                    return t2;
                }
                entry.Tier2Ineligible = true;
            }

            if (entry.Tier1 != null) { Interlocked.Increment(ref _cacheHits); return entry.Tier1; }
            {
                long ts = Stopwatch.GetTimestamp();
                var t1 = BaselineJitCompiler.Compile(t, _options);
                long elapsed = Stopwatch.GetTimestamp() - ts;
                Volatile.Write(ref entry.Tier1, t1);
                Interlocked.Add(ref _compileTicks, elapsed);
                Interlocked.Increment(ref _compiledFunctions);
                Interlocked.Increment(ref _tier1Compilations);
                NotifyCompiled(t, tier: 1, isOsr, hasFastCall: false, elapsed);
                return t1;
            }
        }
    }

    private BytecodeAnalysis BytecodeAnalyzerCache(FunctionTemplate t) => BytecodeAnalysis.Analyze(t, _options);

    private bool IsEligibleForJit(FunctionTemplate t)
    {
        if (t.IsGenerator || t.IsAsync) return false;
        if (t.Code.Length == 0 || t.Code.Length > _options.MaxBytecodeLength) return false;
        if (t.RegisterCount > _options.MaxRegisterCount) return false;
        return true;
    }

    private void NotifyCompiled(FunctionTemplate t, int tier, bool isOsr, bool hasFastCall, long elapsedTicks)
    {
        var cb = _options.OnCompiled;
        if (cb == null) return;
        cb(new JsJitCompilationEvent
        {
            FunctionName = t.Name,
            SourceName = t.Script?.SourceName ?? "",
            Tier = tier,
            IsOsr = isOsr,
            HasFastCall = hasFastCall,
            BytecodeLength = t.Code.Length,
            RegisterCount = t.RegisterCount,
            CompileDuration = TimeSpan.FromTicks((long)(elapsedTicks * (10_000_000.0 / Stopwatch.Frequency))),
        });
    }

    private sealed class CompiledFunction
    {
        public BytecodeAnalysis? Analysis;
        public JsJitEntry? Tier1;
        public JsJitEntry? Tier2;
        public Delegate? FastCall;
        public bool Tier2Ineligible;
        public bool Skipped;
    }
}
