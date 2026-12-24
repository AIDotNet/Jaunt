using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Jaunt.Compiler;

namespace Jaunt.Runtime;

internal sealed partial class Vm
{
    internal IJsJitRuntime? _jit;
    internal int _jitCallThreshold;
    internal int _jitLoopThreshold;
    internal int _jitTier2Threshold;
    internal bool _jitEnableOsr;

    /// <summary>
    /// Frame currently resuming in the interpreter after a Tier 2 deoptimization: when <see cref="RunLoop"/>
    /// returns from this frame, it leaves the frame on the stack so the JIT caller pops it uniformly.
    /// </summary>
    private Frame? _deoptReturnFrame;

    internal void AttachJit(IJsJitRuntime jit)
    {
        _jit = jit;
        _jitCallThreshold = jit.CallThreshold;
        _jitLoopThreshold = jit.LoopThreshold;
        _jitTier2Threshold = jit.Tier2Threshold;
        _jitEnableOsr = jit.EnableOsr;
    }

    // ------------------------------------------------------------------ JIT entry & OSR dispatch

    /// <summary>
    /// Returns a JIT entry for <paramref name="f"/> if ready or compiled now, updating hotness counters.
    /// Called only when <see cref="_jit"/> is non-null and <paramref name="f"/> is a non-coroutine frame.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsJitEntry? JitGetOrCompileOnEntry(Frame f)
    {
        var fb = f.Feedback;
        var entry = fb.JitEntry;
        if (entry != null)
        {
            if (fb.JitTier == 1 && ++fb.Hotness >= _jitTier2Threshold)
                return JitUpgradeTier2Slow(f, fb);
            return entry;
        }
        if (fb.JitTier == 255) return null;
        if (++fb.Hotness < _jitCallThreshold) return null;
        return JitCompileSlow(f, fb, isOsr: false, osrPc: 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsJitEntry? JitCompileSlow(Frame f, Feedback fb, bool isOsr, int osrPc)
    {
        var jit = _jit;
        if (jit == null) return null;
        return jit.CompileOrGet(fb.Template, fb, isOsr, osrPc);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsJitEntry? JitUpgradeTier2Slow(Frame f, Feedback fb)
    {
        var jit = _jit;
        if (jit == null) return fb.JitEntry;
        return jit.TryUpgradeTier2(fb.Template, fb) ?? fb.JitEntry;
    }

    /// <summary>Called on interpreter backward jumps when JIT is active.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsJitEntry? JitTryOsr(Frame f, int targetPc)
    {
        if (!_jitEnableOsr || (f.Flags & FrameFlags.Coroutine) != 0) return null;
        var fb = f.Feedback;
        if (fb.JitTier == 255) return null;
        if (++fb.Hotness < _jitLoopThreshold) return null;
        return _jit!.CompileOrGet(fb.Template, fb, isOsr: true, osrPc: targetPc);
    }

    /// <summary>Single out-of-line OSR hook for <see cref="RunLoop"/> so the interpreter loop keeps minimal locals/IL when JIT is off.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool JitTryOsrRun(Frame f, int targetPc, out JsValue result)
    {
        var osr = JitTryOsr(f, targetPc);
        if (osr == null) { result = default; return false; }
        f.Pc = targetPc;
        result = osr(this, f);
        return true;
    }

    /// <summary>Single out-of-line entry hook for <see cref="RunLoop"/>'s <c>EnterClosure</c> block.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool JitTryEnterRun(Frame f, out JsValue result)
    {
        var jitEntry = JitGetOrCompileOnEntry(f);
        if (jitEntry == null) { result = default; return false; }
        result = jitEntry(this, f);
        return true;
    }

    /// <summary>Out-of-line JIT dispatch for <see cref="RunGuarded"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool JitTryRunGuarded(Frame f, out JsValue result)
    {
        var jitEntry = JitGetOrCompileOnEntry(f);
        if (jitEntry == null) { result = default; return false; }
        result = jitEntry(this, f);
        return true;
    }

    /// <summary>Out-of-line fast-call dispatch for <see cref="CallClosure"/> so non-JIT calls stay EH-free.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool JitTryFastCall(JsClosure c, ReadOnlySpan<JsValue> args, out JsValue result)
    {
        var fast = c.Feedback.JitFastEntry;
        if (fast != null && ReferenceEquals(Realm, c.Realm))
        {
            if (fast is JsJitFastD1 f1 && args.Length >= 1 && args[0].IsNumber)
            {
                try { result = new JsValue(f1(this, c, JsValue.LoadNumber(args[0]), JitFastCallBudget())); return true; }
                catch (JitFastCallBailoutException b) { result = b.Value; return true; }
            }
            if (fast is JsJitFastD2 f2 && args.Length >= 2 && args[0].IsNumber && args[1].IsNumber)
            {
                try { result = new JsValue(f2(this, c, JsValue.LoadNumber(args[0]), JsValue.LoadNumber(args[1]), JitFastCallBudget())); return true; }
                catch (JitFastCallBailoutException b) { result = b.Value; return true; }
            }
            if (fast is JsJitFastD3 f3 && args.Length >= 3 && args[0].IsNumber && args[1].IsNumber && args[2].IsNumber)
            {
                try { result = new JsValue(f3(this, c, JsValue.LoadNumber(args[0]), JsValue.LoadNumber(args[1]), JsValue.LoadNumber(args[2]), JitFastCallBudget())); return true; }
                catch (JitFastCallBailoutException b) { result = b.Value; return true; }
            }
            if (fast is JsJitFastD4 f4 && args.Length >= 4 && args[0].IsNumber && args[1].IsNumber && args[2].IsNumber && args[3].IsNumber)
            {
                try { result = new JsValue(f4(this, c, JsValue.LoadNumber(args[0]), JsValue.LoadNumber(args[1]), JsValue.LoadNumber(args[2]), JsValue.LoadNumber(args[3]), JitFastCallBudget())); return true; }
                catch (JitFastCallBailoutException b) { result = b.Value; return true; }
            }
            if (fast is JsJitFastD0 f0)
            {
                try { result = new JsValue(f0(this, c, JitFastCallBudget())); return true; }
                catch (JitFastCallBailoutException b) { result = b.Value; return true; }
            }
            if (fast is JsJitFastB1 fb1 && args.Length >= 1 && args[0].IsNumber)
            {
                result = JsValue.FromBool(fb1(this, c, JsValue.LoadNumber(args[0]), JitFastCallBudget()));
                return true;
            }
            if (fast is JsJitFastB2 fb2 && args.Length >= 2 && args[0].IsNumber && args[1].IsNumber)
            {
                result = JsValue.FromBool(fb2(this, c, JsValue.LoadNumber(args[0]), JsValue.LoadNumber(args[1]), JitFastCallBudget()));
                return true;
            }
        }
        result = default;
        return false;
    }

    /// <summary>Out-of-line fast-call dispatch for <see cref="CallCallback"/> so non-JIT callbacks stay EH-free.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool JitTryFastCallback(JsClosure c, in JsValue a0, in JsValue a1, int argc, out JsValue result)
    {
        var fast = c.Feedback.JitFastEntry;
        if (fast != null && ReferenceEquals(Realm, c.Realm))
        {
            if (fast is JsJitFastD1 f1 && argc >= 1 && a0.IsNumber)
            {
                try { result = new JsValue(f1(this, c, JsValue.LoadNumber(a0), JitFastCallBudget())); return true; }
                catch (JitFastCallBailoutException ex) { result = ex.Value; return true; }
            }
            if (fast is JsJitFastB1 fb1 && argc >= 1 && a0.IsNumber)
            {
                result = JsValue.FromBool(fb1(this, c, JsValue.LoadNumber(a0), JitFastCallBudget()));
                return true;
            }
            if (fast is JsJitFastD2 f2 && argc >= 2 && a0.IsNumber && a1.IsNumber)
            {
                try { result = new JsValue(f2(this, c, JsValue.LoadNumber(a0), JsValue.LoadNumber(a1), JitFastCallBudget())); return true; }
                catch (JitFastCallBailoutException ex) { result = ex.Value; return true; }
            }
            if (fast is JsJitFastB2 fb2 && argc >= 2 && a0.IsNumber && a1.IsNumber)
            {
                result = JsValue.FromBool(fb2(this, c, JsValue.LoadNumber(a0), JsValue.LoadNumber(a1), JitFastCallBudget()));
                return true;
            }
            if (fast is JsJitFastD0 f0)
            {
                try { result = new JsValue(f0(this, c, JitFastCallBudget())); return true; }
                catch (JitFastCallBailoutException ex) { result = ex.Value; return true; }
            }
        }
        result = default;
        return false;
    }

    /// <summary>
    /// Seamless deoptimization: resumes <paramref name="f"/> in the interpreter starting at <c>f.Pc</c>
    /// (all promoted registers have already been spilled into <c>f.Regs</c>) and returns its result while
    /// leaving <paramref name="f"/> on the stack for the JIT caller to pop.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitDeoptResume(Frame f)
    {
        _jit?.RecordDeopt(f.T, f.Feedback);
        return JitResumeInInterpreter(f);
    }

    /// <summary>Resumes <paramref name="f"/> in the interpreter without recording a deopt.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitResumeInInterpreter(Frame f)
    {
        var prevDeopt = _deoptReturnFrame;
        var prevFlags = f.Flags;
        int startSp = Sp;
        bool prevHadEntry = (prevFlags & FrameFlags.Entry) != 0;
        _deoptReturnFrame = f;
        f.Flags = (prevFlags & ~FrameFlags.Construct) | FrameFlags.Entry;
        try
        {
            Frame cur = f;
            bool recovering = false;
            while (true)
            {
                try
                {
                    return RunLoop(cur, recovering);
                }
                catch (JsThrowException ex) when (CatchesEscape())
                {
                    Pending = ex.Value;
                }
                cur = FrameAt(Sp - 1);
                recovering = true;
            }
        }
        catch (JsThrowException)
        {
            // If f was itself the outer RunGuarded's entry frame and unwound past it, keep _escaping set
            // so the outer RunGuarded also lets the exception propagate to JsEngine.MapException.
            if (prevHadEntry && Sp < startSp) _escaping = true;
            throw;
        }
        finally
        {
            _deoptReturnFrame = prevDeopt;
            if (Sp >= startSp && ReferenceEquals(FrameAt(startSp - 1), f))
                f.Flags = prevFlags;
        }
    }

    // ------------------------------------------------------------------ JIT exception & stack helpers

    /// <summary>Pops any frames strictly above <paramref name="targetSp"/> (used when a JIT try/catch catches an exception from callees).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitPopFramesAbove(int targetSp)
    {
        while (Sp > targetSp) PopFrame(FrameAt(Sp - 1));
    }

    /// <summary>
    /// Matches <paramref name="thrown"/> against <paramref name="f"/>'s handler table at <c>f.Pc - 1</c>.
    /// If handled: unwinds <c>f.EnvDepth</c>, stores <paramref name="thrown"/> into <c>h.ExceptionReg</c>,
    /// and returns <c>h.Target</c>. Otherwise returns -1.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int JitMatchLocalHandler(Frame f, JsValue thrown)
    {
        int at = f.Pc - 1;
        var handlers = f.T.Handlers;
        for (int i = 0; i < handlers.Length; i++)
        {
            if (at >= handlers[i].Start && at < handlers[i].End)
            {
                ref readonly var h = ref handlers[i];
                while (f.EnvDepth > h.EnvDepth) { f.Env = f.Env!.Parent; f.EnvDepth--; }
                f.Regs[f.Base + h.ExceptionReg] = thrown;
                f.Pc = h.Target;
                return h.Target;
            }
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitThrow(JsValue value) => throw new JsThrowException(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue JitReturnThrow(JsValue value)
    {
        Pending = value;
        return JsValue.Empty;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitThrowTdz(Frame f, int constIndex) => throw new JsThrowException(TdzError(f.K[constIndex]));

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitThrowThisTdz() => throw new JsThrowException(ThisTdzError());

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitGetTdzError(Frame f, int constIndex) => TdzError(f.K[constIndex]);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitGetThisTdzError() => ThisTdzError();

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitThrowNullishRead(in JsValue v, in JsValue prop) => throw new JsThrowException(NullishReadError(v, prop));

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitThrowNullishSet(in JsValue v, in JsValue prop) => throw new JsThrowException(NullishSetError(v, prop));

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitThrowStackOverflow() => StackOverflowFrame();

    // ------------------------------------------------------------------ JIT call & fast-call helpers

    /// <summary>Computes exact remaining call-depth budget for a direct fast-call entry (zero runtime probe for leaf calls).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int JitFastCallBudget()
    {
        int rem = _spLimit - Sp;
        if (rem <= 0) StackOverflowFrame();
        return rem;
    }

    /// <summary>Called periodically during self-recursive fast-calls (every 32 frames) to guard CLR native stack safety.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitFastCallProbeStack() => EnsureNativeStack();

    /// <summary>
    /// Fast JIT-to-JIT or JIT-to-Interpreter closure invocation from <c>Op.Call</c> / <c>Op.CallMethod</c>.
    /// Preserves Jaunt's overlapping register window and zero-barrier pooled frames across both Tier 1 and Tier 2.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue JitCallClosure(Frame caller, JsClosure callee, int thisReg, int argStart, int argc)
    {
        if (--_ticks <= 0) Checkpoint();
        var t = callee.Template;
        var flags = t.Flags;
        var fb = callee.Feedback;
        int d = Sp;
        var callerRegs = caller.Regs;
        int bp = caller.Base;
        int absArgStart = bp + argStart;
        int end = absArgStart + t.RegisterCount;
        // Ultra-lean hot path: plain closure, same realm, compiled Tier 1 or Tier 2 JIT entry, overlapping register window!
        if ((flags & (InlineCallMask | FunctionFlags.NeedsArgsArray)) == 0
            && d < _spLimit
            && ReferenceEquals(callerRegs, _chunk)
            && end <= callerRegs.Length
            && ReferenceEquals(Realm, callee.Realm)
            && fb.JitEntry is { } jitEntry)
        {
            if ((d & 15) == 0) EnsureNativeStack();
            var f = _frames[d] ?? RentFrameSlow();
            Sp = d + 1;
            f.SavedTop = _top;
            f.Flags = FrameFlags.None;
            _top = end;
            if (end > _hwm) CallWindowHighWater(f, t, callerRegs, absArgStart, end);
            f.Base = absArgStart;
            if (!ReferenceEquals(f.Regs, callerRegs)) f.Regs = callerRegs;
            int n = argc < t.ParamCount ? argc : t.ParamCount;
            int initEnd = t.InitUndefEnd;
            while (n < initEnd) { callerRegs[absArgStart + n] = default; n++; }
            if (!ReferenceEquals(f.Callee, callee))
            {
                f.Callee = callee;
                if (!ReferenceEquals(f.Feedback, fb)) f.Feedback = fb;
            }
            f.Pc = 0;
            var env = callee.Env;
            if (!ReferenceEquals(f.Env, env)) f.Env = env;
            f.EnvDepth = 0;
            f.Suspend = SuspendKind.None;
            if ((flags & FunctionFlags.NoThisBinding) == 0)
            {
                if (thisReg < 0 || (flags & FunctionFlags.Arrow) != 0 || callee.HasRareParts || f.ThisBox != null)
                    BindThisSlow(f, callee, callerRegs, thisReg < 0 ? -1 : bp + thisReg);
                else
                {
                    ref readonly var tv = ref callerRegs[bp + thisReg];
                    if ((flags & FunctionFlags.Strict) != 0 || tv.IsObject)
                    {
                        if (!ReferenceEquals(f.This.Ref, tv.Ref) || f.This.Bits != tv.Bits) f.This = tv;
                    }
                    else f.This = CoerceSloppyThis(callee.Realm, tv);
                }
            }
            if (fb.JitTier == 1 && ++fb.Hotness >= _jitTier2Threshold)
                jitEntry = JitUpgradeTier2Slow(f, fb) ?? jitEntry;
            var r = jitEntry(this, f);
            if (f.Flags == FrameFlags.None) { _top = f.SavedTop; Sp = d; }
            else PopFrame(f);
            if (r.Bits == JsValue.EmptyBits) throw new JsThrowException(TakePending());
            return r;
        }
        return JitCallClosureSlow(caller, callee, thisReg, argStart, argc);
    }

    /// <summary>
    /// No-throw variant of <see cref="JitCallClosure"/> used inside JIT functions with <c>try/catch/finally</c> handlers:
    /// returns <see cref="JsValue.Empty"/> with <see cref="Pending"/> populated instead of throwing a CLR exception.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue JitCallClosureNoThrow(Frame caller, JsClosure callee, int thisReg, int argStart, int argc)
    {
        if (--_ticks <= 0) Checkpoint();
        var t = callee.Template;
        var flags = t.Flags;
        var fb = callee.Feedback;
        int d = Sp;
        var callerRegs = caller.Regs;
        int bp = caller.Base;
        int absArgStart = bp + argStart;
        int end = absArgStart + t.RegisterCount;
        if ((flags & (InlineCallMask | FunctionFlags.NeedsArgsArray)) == 0
            && d < _spLimit
            && ReferenceEquals(callerRegs, _chunk)
            && end <= callerRegs.Length
            && ReferenceEquals(Realm, callee.Realm)
            && fb.JitEntry is { } jitEntry)
        {
            if ((d & 15) == 0) EnsureNativeStack();
            var f = _frames[d] ?? RentFrameSlow();
            Sp = d + 1;
            f.SavedTop = _top;
            f.Flags = FrameFlags.None;
            _top = end;
            if (end > _hwm) CallWindowHighWater(f, t, callerRegs, absArgStart, end);
            f.Base = absArgStart;
            if (!ReferenceEquals(f.Regs, callerRegs)) f.Regs = callerRegs;
            int n = argc < t.ParamCount ? argc : t.ParamCount;
            int initEnd = t.InitUndefEnd;
            while (n < initEnd) { callerRegs[absArgStart + n] = default; n++; }
            if (!ReferenceEquals(f.Callee, callee))
            {
                f.Callee = callee;
                if (!ReferenceEquals(f.Feedback, fb)) f.Feedback = fb;
            }
            f.Pc = 0;
            var env = callee.Env;
            if (!ReferenceEquals(f.Env, env)) f.Env = env;
            f.EnvDepth = 0;
            f.Suspend = SuspendKind.None;
            if ((flags & FunctionFlags.NoThisBinding) == 0)
            {
                if (thisReg < 0 || (flags & FunctionFlags.Arrow) != 0 || callee.HasRareParts || f.ThisBox != null)
                    BindThisSlow(f, callee, callerRegs, thisReg < 0 ? -1 : bp + thisReg);
                else
                {
                    ref readonly var tv = ref callerRegs[bp + thisReg];
                    if ((flags & FunctionFlags.Strict) != 0 || tv.IsObject)
                    {
                        if (!ReferenceEquals(f.This.Ref, tv.Ref) || f.This.Bits != tv.Bits) f.This = tv;
                    }
                    else f.This = CoerceSloppyThis(callee.Realm, tv);
                }
            }
            if (fb.JitTier == 1 && ++fb.Hotness >= _jitTier2Threshold)
                jitEntry = JitUpgradeTier2Slow(f, fb) ?? jitEntry;
            var r = jitEntry(this, f);
            if (f.Flags == FrameFlags.None) { _top = f.SavedTop; Sp = d; }
            else PopFrame(f);
            return r;
        }
        return JitCallClosureSlowNoThrow(caller, callee, thisReg, argStart, argc);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsValue JitCallClosureSlowNoThrow(Frame caller, JsClosure callee, int thisReg, int argStart, int argc)
    {
        var t = callee.Template;
        var flags = t.Flags;
        if ((flags & InlineCallMask) != 0)
            return JitCallClosureSpecial(caller, callee, thisReg, argStart, argc);

        int d = Sp;
        if (d >= _spLimit) StackOverflowFrame();
        EnsureNativeStack();

        var callerRegs = caller.Regs;
        int bp = caller.Base;
        int absArgStart = bp + argStart;
        var f = PushCallFrameOutOfLine(callee, callerRegs, thisReg < 0 ? -1 : bp + thisReg, absArgStart, argc);
        var fb = f.Feedback;
        if (fb.JitEntry is { } jitEntry)
        {
            if (fb.JitTier == 1 && ++fb.Hotness >= _jitTier2Threshold)
                jitEntry = JitUpgradeTier2Slow(f, fb) ?? jitEntry;
            var r = jitEntry(this, f);
            PopFrame(f);
            return r;
        }
        return Run(f);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsValue JitCallClosureSlow(Frame caller, JsClosure callee, int thisReg, int argStart, int argc)
    {
        var t = callee.Template;
        var flags = t.Flags;
        if ((flags & InlineCallMask) != 0)
            return JitCallClosureSpecial(caller, callee, thisReg, argStart, argc);

        int d = Sp;
        if (d >= _spLimit) StackOverflowFrame();
        EnsureNativeStack();

        var callerRegs = caller.Regs;
        int bp = caller.Base;
        int absArgStart = bp + argStart;
        var f = PushCallFrameOutOfLine(callee, callerRegs, thisReg < 0 ? -1 : bp + thisReg, absArgStart, argc);
        var fb = f.Feedback;
        if (fb.JitEntry is { } jitEntry)
        {
            if (fb.JitTier == 1 && ++fb.Hotness >= _jitTier2Threshold)
                jitEntry = JitUpgradeTier2Slow(f, fb) ?? jitEntry;
            var r = jitEntry(this, f);
            PopFrame(f);
            if (r.Bits == JsValue.EmptyBits) throw new JsThrowException(TakePending());
            return r;
        }
        // Run(f) -> RunGuarded(f) invokes JitGetOrCompileOnEntry(f) ONCE (no double-increment of Hotness!)
        return Run(f);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsValue JitCallClosureSpecial(Frame caller, JsClosure callee, int thisReg, int argStart, int argc)
    {
        var regs = caller.Regs;
        int bp = caller.Base;
        JsValue thisVal = thisReg < 0 ? default : regs[bp + thisReg];
        return callee.Call(thisVal, new ReadOnlySpan<JsValue>(regs, bp + argStart, argc));
    }

    /// <summary>General <c>Op.Call</c> slow path for non-closure callables (builtins, bound functions, proxies, errors).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitCallGeneral(Frame caller, JsValue fv, int thisReg, int argStart, int argc)
    {
        if (fv.IsObject && fv.Ref is JsFunctionObject fo)
        {
            var regs = caller.Regs;
            int bp = caller.Base;
            JsValue thisVal = thisReg < 0 ? default : regs[bp + thisReg];
            var args = new ReadOnlySpan<JsValue>(regs, bp + argStart, argc);
            if (fo is JsBuiltin b)
            {
                var r = b.Fn(new NativeArgs(b.Realm, thisVal, args, JsValue.Undefined, b));
                if (r.IsEmpty) throw new JsThrowException(TakePending());
                return r;
            }
            if (fo is JsClosure c) return JitCallClosure(caller, c, thisReg, argStart, argc);
            return fo.Call(thisVal, args);
        }
        throw new JsThrowException(NotCallableError(fv));
    }

    /// <summary>General <c>Op.Call</c> returning <see cref="JsValue.Empty"/> on builtin <see cref="Raise"/> (zero CLR throw in try/catch!).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitCallGeneralNoThrow(Frame caller, JsValue fv, int thisReg, int argStart, int argc)
    {
        if (fv.IsObject && fv.Ref is JsFunctionObject fo)
        {
            var regs = caller.Regs;
            int bp = caller.Base;
            JsValue thisVal = thisReg < 0 ? default : regs[bp + thisReg];
            var args = new ReadOnlySpan<JsValue>(regs, bp + argStart, argc);
            if (fo is JsBuiltin b)
                return b.Fn(new NativeArgs(b.Realm, thisVal, args, JsValue.Undefined, b));
            if (fo is JsClosure c) return JitCallClosureNoThrow(caller, c, thisReg, argStart, argc);
            return fo.Call(thisVal, args);
        }
        return Raise(NotCallableError(fv));
    }

    /// <summary>General <c>Op.CallMethod</c> slow path for non-closure callables (builtins, bound functions, proxies, errors).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitCallMethodGeneral(Frame caller, JsValue receiver, JsValue propName, JsValue fv, int thisReg, int argStart, int argc)
    {
        if (fv.IsObject && fv.Ref is JsFunctionObject fo)
        {
            var regs = caller.Regs;
            int bp = caller.Base;
            var args = new ReadOnlySpan<JsValue>(regs, bp + argStart, argc);
            if (fo is JsBuiltin b)
            {
                var r = b.Fn(new NativeArgs(b.Realm, receiver, args, JsValue.Undefined, b));
                if (r.IsEmpty) throw new JsThrowException(TakePending());
                return r;
            }
            if (fo is JsClosure c) return JitCallClosure(caller, c, thisReg, argStart, argc);
            return fo.Call(receiver, args);
        }
        throw new JsThrowException(NotAFunctionError(receiver, propName));
    }

    /// <summary>General <c>Op.CallMethod</c> returning <see cref="JsValue.Empty"/> on builtin <see cref="Raise"/> (zero CLR throw in try/catch!).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitCallMethodGeneralNoThrow(Frame caller, JsValue receiver, JsValue propName, JsValue fv, int thisReg, int argStart, int argc)
    {
        if (fv.IsObject && fv.Ref is JsFunctionObject fo)
        {
            var regs = caller.Regs;
            int bp = caller.Base;
            var args = new ReadOnlySpan<JsValue>(regs, bp + argStart, argc);
            if (fo is JsBuiltin b)
                return b.Fn(new NativeArgs(b.Realm, receiver, args, JsValue.Undefined, b));
            if (fo is JsClosure c) return JitCallClosureNoThrow(caller, c, thisReg, argStart, argc);
            return fo.Call(receiver, args);
        }
        return Raise(NotAFunctionError(receiver, propName));
    }

    /// <summary>Executes <c>Op.New</c> from JIT code, dispatching into JIT for closure constructors.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitNew(Frame caller, JsValue fv, int argStart, int argc)
    {
        var regs = caller.Regs;
        int bp = caller.Base;
        if (fv.IsObject && fv.Ref is JsClosure c && (c.Template.Flags & InlineNewMask) == 0 && c.Template.IsConstructor)
        {
            if (--_ticks <= 0) Checkpoint();
            if ((Sp & 15) == 0) EnsureNativeStack();
            JsValue thisValue;
            if (!c.IsDerived && c.FieldInit == null && c.PrototypeFast() is { } fastProto)
            {
                thisValue = JsValue.FromObject(NewInstance(c, fastProto));
            }
            else if (c.IsDerived)
            {
                thisValue = JsValue.Empty;
            }
            else
            {
                var proto = ConstructPrototype(c);
                thisValue = JsValue.FromObject(NewInstance(c, proto));
                if (c.FieldInit != null) JitRunFieldInit(c.FieldInit, thisValue);
            }
            var f = PushConstructFrame(c, regs, bp + argStart, argc, thisValue, fv);
            if (f.Feedback.JitEntry is { } jitEntry)
            {
                if (f.Feedback.JitTier == 1 && ++f.Feedback.Hotness >= _jitTier2Threshold)
                    jitEntry = JitUpgradeTier2Slow(f, f.Feedback) ?? jitEntry;
                var res = jitEntry(this, f);
                if (res.Bits == JsValue.EmptyBits)
                {
                    var err = TakePending();
                    PopFrame(f);
                    throw new JsThrowException(err);
                }
                if (res.IsNotObject)
                {
                    if (thisValue.IsObject && f.ThisBox == null && !c.IsDerived)
                    {
                        LearnInstanceSlots(f, thisValue);
                        res = thisValue;
                    }
                    else
                    {
                        res = ConstructReturnValue(f, res);
                        if (res.IsEmpty)
                        {
                            var err = TakePending();
                            PopFrame(f);
                            throw new JsThrowException(err);
                        }
                    }
                }
                if (f.Flags == FrameFlags.Construct) { _top = f.SavedTop; Sp--; }
                else PopFrame(f);
                return res;
            }
            return Run(f);
        }
        return Construct(fv, new ReadOnlySpan<JsValue>(regs, bp + argStart, argc));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void JitRunFieldInit(JsClosure init, in JsValue thisValue)
    {
        if (init.Feedback.JitEntry is { } entry && (init.Template.Flags & InlineCallMask) == 0)
        {
            var f = PushGetterFrame(init, in thisValue);
            if (init.Feedback.JitTier == 1 && ++init.Feedback.Hotness >= _jitTier2Threshold)
                entry = JitUpgradeTier2Slow(f, init.Feedback) ?? entry;
            var r = entry(this, f);
            if (f.Flags == FrameFlags.None) { _top = f.SavedTop; Sp--; }
            else PopFrame(f);
            if (r.Bits == JsValue.EmptyBits) throw new JsThrowException(TakePending());
            return;
        }
        init.Call(thisValue, ReadOnlySpan<JsValue>.Empty);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitSuperCall(Frame caller, int argStart, int argc)
    {
        if (--_ticks <= 0) Checkpoint();
        var ctor = caller.Callee;
        if (ctor.IsDerived && (caller.Flags & FrameFlags.Construct) != 0 && argc >= 0
            && ctor.GetPrototypeOf() is JsClosure parent
            && (parent.Template.Flags & InlineNewMask) == 0 && parent.Template.IsConstructor && !parent.IsDerived)
        {
            if ((Sp & 15) == 0) EnsureNativeStack();
            var thisValue = ConstructThis(parent, caller.NewTarget);
            if (parent.FieldInit != null) JitRunFieldInit(parent.FieldInit, in thisValue);
            var pf = PushConstructFrame(parent, caller.Regs, caller.Base + argStart, argc, thisValue, caller.NewTarget);
            if (pf.Feedback.JitEntry is { } jitEntry)
            {
                if (pf.Feedback.JitTier == 1 && ++pf.Feedback.Hotness >= _jitTier2Threshold)
                    jitEntry = JitUpgradeTier2Slow(pf, pf.Feedback) ?? jitEntry;
                var res = jitEntry(this, pf);
                if (res.Bits == JsValue.EmptyBits)
                {
                    var err = TakePending();
                    PopFrame(pf);
                    throw new JsThrowException(err);
                }
                if (res.IsNotObject)
                {
                    if (thisValue.IsObject && pf.ThisBox == null)
                    {
                        LearnInstanceSlots(pf, thisValue);
                        res = thisValue;
                    }
                    else
                    {
                        res = ConstructReturnValue(pf, res);
                        if (res.IsEmpty)
                        {
                            var err = TakePending();
                            PopFrame(pf);
                            throw new JsThrowException(err);
                        }
                    }
                }
                if (pf.Flags == FrameFlags.Construct) { _top = pf.SavedTop; Sp--; }
                else PopFrame(pf);
                return res;
            }
            return Run(pf);
        }
        return SuperConstructFrom(caller, caller.Base + argStart, argc);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitSuperBind(Frame caller, JsValue result)
    {
        var init = SuperBind(caller, result);
        if (init != null) JitRunFieldInit(init, in result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitTailCall(Frame f, int pc)
    {
        // At shallow stack depth (well below _spLimit) for non-self tail calls (e.g. class methods calling sibling
        // methods in strict mode), dispatch directly into JIT without bouncing through JitResumeInInterpreter;
        // self/deep strict PTC still delegates to the interpreter for guaranteed O(1) stack depth.
        if (Sp < 32 && Sp + 4 < _spLimit)
        {
            var code = f.Code;
            var op = (Op)code[pc];
            if (op == Op.TailCall)
            {
                ref readonly var fv = ref f.Regs[f.Base + code[pc + 2]];
                if (fv.IsObject && fv.Ref is JsClosure c && !ReferenceEquals(c, f.Callee) && (c.Template.Flags & InlineCallMask) == 0)
                {
                    f.Pc = pc + 1;
                    return JitCallClosure(f, c, code[pc + 3], code[pc + 4], code[pc + 5]);
                }
            }
            else if (op == Op.TailCallMethod)
            {
                int objReg = code[pc + 2];
                ref readonly var ov = ref f.Regs[f.Base + objReg];
                ref var ic = ref f.Feedback.Ics[code[pc + 4]];
                JsValue fv = default;
                bool hit = false;
                if (ov.IsObject)
                {
                    var obj = Unsafe.As<JsObject>(ov.Ref!);
                    if (ReferenceEquals(obj.Shape, ic.Shape))
                    {
                        if (ic.Kind == IcKind.OwnData) { fv = obj.Slots[ic.Slot]; hit = fv.IsNotEmpty; }
                        else if (ic.Kind == IcKind.ProtoData && ic.Epoch == ProtoEpoch) { fv = Unsafe.As<JsObject>(ic.Target!).Slots[ic.Slot]; hit = fv.IsNotEmpty; }
                    }
                }
                if (!hit)
                {
                    f.Pc = pc + 1;
                    fv = GetPropSlow(ov, f.K[code[pc + 3]], ref ic);
                }
                if (fv.IsObject && fv.Ref is JsClosure c && !ReferenceEquals(c, f.Callee) && (c.Template.Flags & InlineCallMask) == 0)
                {
                    f.Pc = pc + 1;
                    return JitCallClosure(f, c, objReg, code[pc + 5], code[pc + 6]);
                }
            }
        }
        f.Pc = pc;
        return JitResumeInInterpreter(f);
    }

    // ------------------------------------------------------------------ JIT property / global / element helpers

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitGetGlobalSlow(string name, ref IcEntry ic) => GetGlobalSlow(name, ref ic, false);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitSetGlobalSlow(string name, JsValue value, ref IcEntry ic, bool strict) => SetGlobalSlow(name, value, ref ic, strict);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitGetPropSlow(in JsValue ov, in JsValue prop, ref IcEntry ic)
    {
        if (ov.IsNullOrUndefined) throw new JsThrowException(NullishReadError(ov, prop));
        return GetPropSlow(ov, prop, ref ic);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitGetPropSlowNoThrow(in JsValue ov, in JsValue prop, ref IcEntry ic)
    {
        if (ov.IsNullOrUndefined) return Raise(NullishReadError(ov, prop));
        return GetPropSlow(ov, prop, ref ic);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitCallCachedGetter(Accessor acc, in JsValue receiver)
    {
        if (acc.Getter is JsClosure c && (c.Template.Flags & InlineCallMask) == 0)
        {
            var fb = c.Feedback;
            if (fb.JitEntry is { } entry)
            {
                if (--_ticks <= 0) Checkpoint();
                if ((Sp & 15) == 0) EnsureNativeStack();
                var f = PushGetterFrame(c, in receiver);
                if (fb.JitTier == 1 && ++fb.Hotness >= _jitTier2Threshold)
                    entry = JitUpgradeTier2Slow(f, fb) ?? entry;
                var r = entry(this, f);
                if (f.Flags == FrameFlags.None) { _top = f.SavedTop; Sp--; }
                else PopFrame(f);
                if (r.Bits == JsValue.EmptyBits) throw new JsThrowException(TakePending());
                return r;
            }
        }
        return CallCachedGetter(acc, receiver);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitCallCachedGetterNoThrow(Accessor acc, in JsValue receiver)
    {
        if (acc.Getter is JsClosure c && (c.Template.Flags & InlineCallMask) == 0)
        {
            var fb = c.Feedback;
            if (fb.JitEntry is { } entry)
            {
                if (--_ticks <= 0) Checkpoint();
                if ((Sp & 15) == 0) EnsureNativeStack();
                var f = PushGetterFrame(c, in receiver);
                if (fb.JitTier == 1 && ++fb.Hotness >= _jitTier2Threshold)
                    entry = JitUpgradeTier2Slow(f, fb) ?? entry;
                var r = entry(this, f);
                if (f.Flags == FrameFlags.None) { _top = f.SavedTop; Sp--; }
                else PopFrame(f);
                return r;
            }
        }
        try { return CallCachedGetter(acc, receiver); }
        catch (JsThrowException ex) { return Raise(ex.Value); }
    }

    // ------------------------------------------------------------------ JIT hoisted unboxed & single-frame Array callback loops

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool EnsureCallbackJitCompiled(JsClosure cb, long remaining)
    {
        var fb = cb.Feedback;
        if (fb.JitTier == 255) return false;
        var jit = _jit;
        if (jit == null) return false;
        if (fb.JitEntry == null)
        {
            if (fb.Hotness + remaining < _jitCallThreshold) return false;
            fb.Hotness += (int)Math.Min(remaining, _jitCallThreshold);
            if (jit.CompileOrGet(fb.Template, fb, isOsr: false, osrPc: 0) == null) return false;
        }
        if (fb.JitTier == 1 && fb.Hotness + remaining >= _jitTier2Threshold)
        {
            fb.Hotness = _jitTier2Threshold;
            jit.TryUpgradeTier2(fb.Template, fb);
        }
        return fb.JitEntry != null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanReuseJitCallbackFrame(JsClosure cb, in JsValue thisArg)
    {
        var t = cb.Template;
        if ((t.Flags & (InlineCallMask | FunctionFlags.NeedsArgsArray)) != 0 || cb.HasRareParts || !ReferenceEquals(Realm, cb.Realm))
            return false;
        if ((t.Flags & (FunctionFlags.Strict | FunctionFlags.Arrow | FunctionFlags.NoThisBinding)) == 0
            && !thisArg.IsObject && !thisArg.IsNullOrUndefined)
            return false;
        return true;
    }

    /// <summary>Pushes one reusable callback frame for a compiled JIT closure across many iterations (e.g. sort/map/filter/reduce).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal Frame? BeginJitCallbackFrame(JsClosure cb, in JsValue thisArg, long expectedCalls)
    {
        if (!CanReuseJitCallbackFrame(cb, in thisArg)) return null;
        if (!EnsureCallbackJitCompiled(cb, expectedCalls)) return null;
        if (Depth + 1 > MaxDepth) StackOverflowFrame();
        if ((Sp & 15) == 0) EnsureNativeStack();
        var t = cb.Template;
        var f = RentFrame();
        f.SavedTop = _top;
        f.SavedChunkIndex = _chunkIndex;
        var regs = AllocRegs(t.RegisterCount, out f.Base, out f.ChunkIndex);
        if (!ReferenceEquals(f.Regs, regs)) f.Regs = regs;
        int initEnd = t.InitUndefEnd < 0 ? t.RegisterCount : t.InitUndefEnd;
        for (int j = 0; j < initEnd; j++) regs[f.Base + j] = default;
        SetupFrame(f, cb, thisArg, JsValue.Undefined, FrameFlags.None);
        return f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal double InvokeJitSortFrame(Frame f, JsClosure cb, in JsValue x, in JsValue y)
    {
        var fb = cb.Feedback;
        if (fb.JitFastEntry is JsJitFastD2 f2 && x.IsNumber && y.IsNumber)
        {
            if (--_ticks <= 0) Checkpoint();
            try { return f2(this, cb, JsValue.LoadNumber(x), JsValue.LoadNumber(y), JitFastCallBudget()); }
            catch (JitFastCallBailoutException ex) { return ex.Value.IsNumber ? ex.Value.Num : Operations.ToNumber(Realm, ex.Value); }
        }
        if (--_ticks <= 0) Checkpoint();
        var regs = f.Regs;
        int b = f.Base;
        var t = cb.Template;
        int pc = t.ParamCount;
        if (pc > 0)
        {
            JsValue.Store(ref regs[b], x);
            if (pc > 1) JsValue.Store(ref regs[b + 1], y);
        }
        int initEnd = t.InitUndefEnd < 0 ? t.RegisterCount : t.InitUndefEnd;
        for (int j = pc < 2 ? pc : 2; j < initEnd; j++) regs[b + j] = default;
        f.Pc = 0;
        var cbEnv = cb.Env;
        if (!ReferenceEquals(f.Env, cbEnv)) f.Env = cbEnv;
        f.EnvDepth = 0;
        var entry = fb.JitEntry!;
        if (fb.JitTier == 1 && ++fb.Hotness >= _jitTier2Threshold)
            entry = JitUpgradeTier2Slow(f, fb) ?? entry;
        var r = entry(this, f);
        if (r.Bits == JsValue.EmptyBits) throw new JsThrowException(TakePending());
        return r.IsNumber ? r.Num : Operations.ToNumber(Realm, r);
    }

    /// <summary>
    /// Runs a dense <c>Array</c> callback loop (<c>forEach</c>/<c>map</c>/<c>filter</c>/<c>some</c>/<c>every</c>)
    /// either via an unboxed <c>JitFastEntry</c> delegate OR via a single hoisted <see cref="Frame"/> against <c>JitEntry</c>
    /// (zero frame push/pop or <c>RunGuarded</c> try/catch per element).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool TryRunJitArrayIterate(
        JsArray arr, JsClosure cb, in JsValue thisArg, in JsValue self, ref long i, long len, int kind,
        JsValue[]? mapItems, JsValue[]? filterBuf, ref int filterCount, int filterLimit,
        out bool earlyExit, out JsValue earlyResult)
    {
        earlyExit = false;
        earlyResult = default;
        if (!ReferenceEquals(Realm, cb.Realm)) return false;
        if (!EnsureCallbackJitCompiled(cb, len - i)) return false;

        var fb = cb.Feedback;
        var fast = fb.JitFastEntry;
        if (fast != null)
        {
            var items = arr.Items;
            bool contiguous = !arr.IsQueue && len <= items.Length && arr.Length >= (uint)len;
            if (fast is JsJitFastD1 f1)
            {
                int budget = JitFastCallBudget();
                try
                {
                    if (kind == 1 && mapItems != null)
                    {
                        if (contiguous)
                        {
                            for (; i < len; i++)
                            {
                                ref readonly var v = ref items[(int)i];
                                if (v.Bits <= 15) goto FallThroughFrame;
                                if (--_ticks <= 0) Checkpoint();
                                JsValue.StoreNumber(ref mapItems[i], f1(this, cb, JsValue.LoadNumber(v), budget));
                            }
                            return true;
                        }
                        for (; i < len; i++)
                        {
                            if (!arr.TryGetElement((uint)i, out var v) || !v.IsNumber) goto FallThroughFrame;
                            if (--_ticks <= 0) Checkpoint();
                            JsValue.StoreNumber(ref mapItems[i], f1(this, cb, JsValue.LoadNumber(v), budget));
                        }
                        return true;
                    }
                    if (kind == 2 && filterBuf != null)
                    {
                        for (; i < len; i++)
                        {
                            JsValue v;
                            if (contiguous) { v = items[(int)i]; if (v.Bits <= 15) goto FallThroughFrame; }
                            else if (!arr.TryGetElement((uint)i, out v) || !v.IsNumber) goto FallThroughFrame;
                            if (--_ticks <= 0) Checkpoint();
                            double r = f1(this, cb, JsValue.LoadNumber(v), budget);
                            if (r != 0 && !double.IsNaN(r))
                            {
                                JsValue.Store(ref filterBuf[filterCount++], v);
                                if (filterCount == filterLimit) { i++; return false; }
                            }
                        }
                        return true;
                    }
                    if (kind == 0)
                    {
                        for (; i < len; i++)
                        {
                            JsValue v;
                            if (contiguous) { v = items[(int)i]; if (v.Bits <= 15) goto FallThroughFrame; }
                            else if (!arr.TryGetElement((uint)i, out v) || !v.IsNumber) goto FallThroughFrame;
                            if (--_ticks <= 0) Checkpoint();
                            f1(this, cb, JsValue.LoadNumber(v), budget);
                        }
                        return true;
                    }
                    if (kind == 3)
                    {
                        for (; i < len; i++)
                        {
                            JsValue v;
                            if (contiguous) { v = items[(int)i]; if (v.Bits <= 15) goto FallThroughFrame; }
                            else if (!arr.TryGetElement((uint)i, out v) || !v.IsNumber) goto FallThroughFrame;
                            if (--_ticks <= 0) Checkpoint();
                            double r = f1(this, cb, JsValue.LoadNumber(v), budget);
                            if (r != 0 && !double.IsNaN(r)) { earlyExit = true; earlyResult = JsValue.True; return true; }
                        }
                        return true;
                    }
                    if (kind == 4)
                    {
                        for (; i < len; i++)
                        {
                            JsValue v;
                            if (contiguous) { v = items[(int)i]; if (v.Bits <= 15) goto FallThroughFrame; }
                            else if (!arr.TryGetElement((uint)i, out v) || !v.IsNumber) goto FallThroughFrame;
                            if (--_ticks <= 0) Checkpoint();
                            double r = f1(this, cb, JsValue.LoadNumber(v), budget);
                            if (r == 0 || double.IsNaN(r)) { earlyExit = true; earlyResult = JsValue.False; return true; }
                        }
                        return true;
                    }
                }
                catch (JitFastCallBailoutException ex)
                {
                    var r = ex.Value;
                    switch (kind)
                    {
                        case 1: if (mapItems != null) JsValue.Store(ref mapItems[i], r); break;
                        case 2:
                            if (filterBuf != null && TruthyInline(r) && arr.TryGetElement((uint)i, out var ev))
                                JsValue.Store(ref filterBuf[filterCount++], ev);
                            break;
                        case 3: if (TruthyInline(r)) { earlyExit = true; earlyResult = JsValue.True; return true; } break;
                        case 4: if (!TruthyInline(r)) { earlyExit = true; earlyResult = JsValue.False; return true; } break;
                    }
                    i++;
                    return false;
                }
            }
            else if (fast is JsJitFastB1 fb1)
            {
                int budget = JitFastCallBudget();
                if (kind == 2 && filterBuf != null)
                {
                    for (; i < len; i++)
                    {
                        JsValue v;
                        if (contiguous) { v = items[(int)i]; if (v.Bits <= 15) goto FallThroughFrame; }
                        else if (!arr.TryGetElement((uint)i, out v) || !v.IsNumber) goto FallThroughFrame;
                        if (--_ticks <= 0) Checkpoint();
                        if (fb1(this, cb, JsValue.LoadNumber(v), budget))
                        {
                            JsValue.Store(ref filterBuf[filterCount++], v);
                            if (filterCount == filterLimit) { i++; return false; }
                        }
                    }
                    return true;
                }
                if (kind == 3)
                {
                    for (; i < len; i++)
                    {
                        JsValue v;
                        if (contiguous) { v = items[(int)i]; if (v.Bits <= 15) goto FallThroughFrame; }
                        else if (!arr.TryGetElement((uint)i, out v) || !v.IsNumber) goto FallThroughFrame;
                        if (--_ticks <= 0) Checkpoint();
                        if (fb1(this, cb, JsValue.LoadNumber(v), budget)) { earlyExit = true; earlyResult = JsValue.True; return true; }
                    }
                    return true;
                }
                if (kind == 4)
                {
                    for (; i < len; i++)
                    {
                        JsValue v;
                        if (contiguous) { v = items[(int)i]; if (v.Bits <= 15) goto FallThroughFrame; }
                        else if (!arr.TryGetElement((uint)i, out v) || !v.IsNumber) goto FallThroughFrame;
                        if (--_ticks <= 0) Checkpoint();
                        if (!fb1(this, cb, JsValue.LoadNumber(v), budget)) { earlyExit = true; earlyResult = JsValue.False; return true; }
                    }
                    return true;
                }
                if (kind == 1 && mapItems != null)
                {
                    for (; i < len; i++)
                    {
                        JsValue v;
                        if (contiguous) { v = items[(int)i]; if (v.Bits <= 15) goto FallThroughFrame; }
                        else if (!arr.TryGetElement((uint)i, out v) || !v.IsNumber) goto FallThroughFrame;
                        if (--_ticks <= 0) Checkpoint();
                        mapItems[i] = JsValue.FromBool(fb1(this, cb, JsValue.LoadNumber(v), budget));
                    }
                    return true;
                }
            }
            else if (fast is JsJitFastD2 f2 && kind == 1 && mapItems != null)
            {
                int budget = JitFastCallBudget();
                try
                {
                    for (; i < len; i++)
                    {
                        JsValue v;
                        if (contiguous) { v = items[(int)i]; if (v.Bits <= 15) goto FallThroughFrame; }
                        else if (!arr.TryGetElement((uint)i, out v) || !v.IsNumber) goto FallThroughFrame;
                        if (--_ticks <= 0) Checkpoint();
                        JsValue.StoreNumber(ref mapItems[i], f2(this, cb, JsValue.LoadNumber(v), i, budget));
                    }
                    return true;
                }
                catch (JitFastCallBailoutException ex)
                {
                    JsValue.Store(ref mapItems[i], ex.Value);
                    i++;
                    return false;
                }
            }
        }

    FallThroughFrame:
        // Hoisted Single-Frame JsJitEntry loop: handles object/string/closure callbacks at native JIT speed!
        if (!CanReuseJitCallbackFrame(cb, in thisArg)) return false;
        var jitEntry = fb.JitEntry;
        if (jitEntry == null) return false;

        var f = BeginJitCallbackFrame(cb, in thisArg, len - i);
        if (f == null) return false;
        try
        {
            var t = cb.Template;
            int pc = t.ParamCount < 3 ? t.ParamCount : 3;
            int initEnd = t.InitUndefEnd < 0 ? t.RegisterCount : t.InitUndefEnd;
            var cbEnv = cb.Env;
            var regs = f.Regs;
            int b = f.Base;
            if (pc > 2) JsValue.Store(ref regs[b + 2], self);

            for (; i < len; i++)
            {
                JsValue v;
                var curItems = arr.Items;
                if (arr.Dense && (uint)i < (uint)arr.Length && (uint)i < (uint)curItems.Length)
                {
                    v = curItems[(int)i];
                    if (v.Bits == JsValue.EmptyBits) return false;
                }
                else if (!arr.TryGetElement((uint)i, out v))
                {
                    return false;
                }

                if (--_ticks <= 0) Checkpoint();
                if (pc > 0)
                {
                    JsValue.Store(ref regs[b], v);
                    if (pc > 1)
                    {
                        JsValue.StoreNumber(ref regs[b + 1], i);
                        if (pc > 2 && !ReferenceEquals(regs[b + 2].Ref, self.Ref)) JsValue.Store(ref regs[b + 2], self);
                    }
                }
                for (int j = pc; j < initEnd; j++) regs[b + j] = default;
                f.Pc = 0;
                if (!ReferenceEquals(f.Env, cbEnv)) f.Env = cbEnv;
                if (f.EnvDepth != 0) f.EnvDepth = 0;

                jitEntry = fb.JitEntry;
                if (jitEntry == null) return false;
                if (fb.JitTier == 1 && ++fb.Hotness >= _jitTier2Threshold)
                    jitEntry = JitUpgradeTier2Slow(f, fb) ?? jitEntry;

                var r = jitEntry(this, f);
                if (r.Bits == JsValue.EmptyBits) throw new JsThrowException(TakePending());

                switch (kind)
                {
                    case 1:
                        if (mapItems != null) JsValue.Store(ref mapItems[i], r);
                        break;
                    case 2:
                        if (filterBuf != null && TruthyInline(r))
                        {
                            JsValue.Store(ref filterBuf[filterCount++], v);
                            if (filterCount == filterLimit) { i++; return false; }
                        }
                        break;
                    case 3:
                        if (TruthyInline(r)) { earlyExit = true; earlyResult = JsValue.True; return true; }
                        break;
                    case 4:
                        if (!TruthyInline(r)) { earlyExit = true; earlyResult = JsValue.False; return true; }
                        break;
                }
            }
            return true;
        }
        finally
        {
            PopFrame(f);
        }
    }

    /// <summary>Hoisted JIT loop for <c>Array.prototype.find</c>/<c>findIndex</c>/<c>findLast</c>/<c>findLastIndex</c>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool TryRunJitArrayFind(
        JsArray arr, JsClosure cb, in JsValue thisArg, in JsValue self,
        bool fromEnd, bool returnIndex, ref long n, long len, out bool matched, out JsValue matchResult)
    {
        matched = false;
        matchResult = default;
        if (!ReferenceEquals(Realm, cb.Realm)) return false;
        if (!EnsureCallbackJitCompiled(cb, len - n)) return false;
        var fb = cb.Feedback;

        if (fb.JitFastEntry is JsJitFastB1 fb1)
        {
            int budget = JitFastCallBudget();
            for (; n < len; n++)
            {
                long idx = fromEnd ? len - 1 - n : n;
                if (!arr.TryGetElement((uint)idx, out var v) || !v.IsNumber) goto FallThroughFrame;
                if (--_ticks <= 0) Checkpoint();
                if (fb1(this, cb, JsValue.LoadNumber(v), budget))
                {
                    matched = true;
                    matchResult = returnIndex ? new JsValue(idx) : v;
                    return true;
                }
            }
            return true;
        }

    FallThroughFrame:
        var f = BeginJitCallbackFrame(cb, in thisArg, len - n);
        if (f == null) return false;
        try
        {
            var t = cb.Template;
            int pc = t.ParamCount < 3 ? t.ParamCount : 3;
            int initEnd = t.InitUndefEnd < 0 ? t.RegisterCount : t.InitUndefEnd;
            var cbEnv = cb.Env;
            var regs = f.Regs;
            int b = f.Base;
            if (pc > 2) JsValue.Store(ref regs[b + 2], self);

            for (; n < len; n++)
            {
                long idx = fromEnd ? len - 1 - n : n;
                JsValue v;
                var curItems = arr.Items;
                if (arr.Dense && (uint)idx < (uint)arr.Length && (uint)idx < (uint)curItems.Length)
                {
                    v = curItems[(int)idx];
                    if (v.Bits == JsValue.EmptyBits) return false;
                }
                else if (!arr.TryGetElement((uint)idx, out v))
                {
                    return false;
                }

                if (--_ticks <= 0) Checkpoint();
                if (pc > 0)
                {
                    JsValue.Store(ref regs[b], v);
                    if (pc > 1)
                    {
                        JsValue.StoreNumber(ref regs[b + 1], idx);
                        if (pc > 2 && !ReferenceEquals(regs[b + 2].Ref, self.Ref)) JsValue.Store(ref regs[b + 2], self);
                    }
                }
                for (int j = pc; j < initEnd; j++) regs[b + j] = default;
                f.Pc = 0;
                if (!ReferenceEquals(f.Env, cbEnv)) f.Env = cbEnv;
                if (f.EnvDepth != 0) f.EnvDepth = 0;

                var jitEntry = fb.JitEntry;
                if (jitEntry == null) return false;
                if (fb.JitTier == 1 && ++fb.Hotness >= _jitTier2Threshold)
                    jitEntry = JitUpgradeTier2Slow(f, fb) ?? jitEntry;

                var r = jitEntry(this, f);
                if (r.Bits == JsValue.EmptyBits) throw new JsThrowException(TakePending());
                if (TruthyInline(r))
                {
                    matched = true;
                    matchResult = returnIndex ? new JsValue(idx) : v;
                    return true;
                }
            }
            return true;
        }
        finally
        {
            PopFrame(f);
        }
    }

    /// <summary>Hoisted single-frame JIT loop for <c>Array.from(arrayLike, mapFn, thisArg)</c>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool TryRunJitArrayFrom(
        JsObject source, JsClosure cb, in JsValue thisArg, ref long i, long len,
        JsValue[] buf, ref int count, int limit)
    {
        if (!ReferenceEquals(Realm, cb.Realm)) return false;
        if (!EnsureCallbackJitCompiled(cb, len - i)) return false;
        var f = BeginJitCallbackFrame(cb, in thisArg, len - i);
        if (f == null) return false;
        try
        {
            var fb = cb.Feedback;
            var t = cb.Template;
            int pc = t.ParamCount < 2 ? t.ParamCount : 2;
            int initEnd = t.InitUndefEnd < 0 ? t.RegisterCount : t.InitUndefEnd;
            var cbEnv = cb.Env;
            var regs = f.Regs;
            int b = f.Base;
            bool plainObj = source.GetType() == typeof(JsObject);
            var jsArr = source as JsArray;

            for (; i < len; i++)
            {
                JsValue v;
                if (plainObj && source.Dict == null && !source.Shape.HasIndexKeys && !JsArray.ProtoChainMayHaveIndices(source.Proto))
                {
                    v = JsValue.Undefined;
                }
                else if (jsArr != null && jsArr.TryGetElement((uint)i, out var elem))
                {
                    v = elem;
                }
                else
                {
                    return false;
                }

                if (--_ticks <= 0) Checkpoint();
                if (pc > 0)
                {
                    JsValue.Store(ref regs[b], v);
                    if (pc > 1) JsValue.StoreNumber(ref regs[b + 1], i);
                }
                for (int j = pc; j < initEnd; j++) regs[b + j] = default;
                f.Pc = 0;
                if (!ReferenceEquals(f.Env, cbEnv)) f.Env = cbEnv;
                if (f.EnvDepth != 0) f.EnvDepth = 0;

                var jitEntry = fb.JitEntry;
                if (jitEntry == null) return false;
                if (fb.JitTier == 1 && ++fb.Hotness >= _jitTier2Threshold)
                    jitEntry = JitUpgradeTier2Slow(f, fb) ?? jitEntry;

                var r = jitEntry(this, f);
                if (r.Bits == JsValue.EmptyBits) throw new JsThrowException(TakePending());
                JsValue.Store(ref buf[count++], r);
                if (count == limit) { i++; return false; }
            }
            return true;
        }
        finally
        {
            PopFrame(f);
        }
    }

    /// <summary>
    /// Runs a dense <c>Array.prototype.reduce</c>/<c>reduceRight</c> loop either via an unboxed <see cref="JsJitFastD2"/>
    /// delegate OR via a single hoisted <see cref="Frame"/> against <c>JitEntry</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool TryRunJitArrayReduce(JsArray arr, JsClosure cb, in JsValue self, ref long k, long len, bool right, ref JsValue acc)
    {
        if (!ReferenceEquals(Realm, cb.Realm)) return false;
        if (!EnsureCallbackJitCompiled(cb, len - k)) return false;
        var fb = cb.Feedback;

        if (acc.IsNumber && fb.JitFastEntry is JsJitFastD2 f2)
        {
            int budget = JitFastCallBudget();
            double dAcc = JsValue.LoadNumber(acc);
            var items = arr.Items;
            bool contiguous = !arr.IsQueue && len <= items.Length && arr.Length >= (uint)len;
            try
            {
                for (; k < len; k++)
                {
                    long idx = right ? len - 1 - k : k;
                    JsValue v;
                    if (contiguous) { v = items[(int)idx]; if (v.Bits <= 15) { acc = new JsValue(dAcc); goto FallThroughFrame; } }
                    else if (!arr.TryGetElement((uint)idx, out v) || !v.IsNumber) { acc = new JsValue(dAcc); goto FallThroughFrame; }
                    if (--_ticks <= 0) Checkpoint();
                    dAcc = f2(this, cb, dAcc, JsValue.LoadNumber(v), budget);
                }
                acc = new JsValue(dAcc);
                return true;
            }
            catch (JitFastCallBailoutException ex)
            {
                acc = ex.Value;
                k++;
                return false;
            }
        }

    FallThroughFrame:
        var f = BeginJitCallbackFrame(cb, JsValue.Undefined, len - k);
        if (f == null) return false;
        try
        {
            var t = cb.Template;
            int pc = t.ParamCount < 4 ? t.ParamCount : 4;
            int initEnd = t.InitUndefEnd < 0 ? t.RegisterCount : t.InitUndefEnd;
            var cbEnv = cb.Env;
            var regs = f.Regs;
            int b = f.Base;
            if (pc > 3) JsValue.Store(ref regs[b + 3], self);

            for (; k < len; k++)
            {
                long idx = right ? len - 1 - k : k;
                JsValue v;
                var curItems = arr.Items;
                if (arr.Dense && (uint)idx < (uint)arr.Length && (uint)idx < (uint)curItems.Length)
                {
                    v = curItems[(int)idx];
                    if (v.Bits == JsValue.EmptyBits) return false;
                }
                else if (!arr.TryGetElement((uint)idx, out v))
                {
                    return false;
                }

                if (--_ticks <= 0) Checkpoint();
                if (pc > 0)
                {
                    JsValue.Store(ref regs[b], acc);
                    if (pc > 1)
                    {
                        JsValue.Store(ref regs[b + 1], v);
                        if (pc > 2)
                        {
                            JsValue.StoreNumber(ref regs[b + 2], idx);
                            if (pc > 3 && !ReferenceEquals(regs[b + 3].Ref, self.Ref)) JsValue.Store(ref regs[b + 3], self);
                        }
                    }
                }
                for (int j = pc; j < initEnd; j++) regs[b + j] = default;
                f.Pc = 0;
                if (!ReferenceEquals(f.Env, cbEnv)) f.Env = cbEnv;
                if (f.EnvDepth != 0) f.EnvDepth = 0;

                var jitEntry = fb.JitEntry;
                if (jitEntry == null) return false;
                if (fb.JitTier == 1 && ++fb.Hotness >= _jitTier2Threshold)
                    jitEntry = JitUpgradeTier2Slow(f, fb) ?? jitEntry;

                var r = jitEntry(this, f);
                if (r.Bits == JsValue.EmptyBits) throw new JsThrowException(TakePending());
                acc = r;
            }
            return true;
        }
        finally
        {
            PopFrame(f);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitSetPropSlow(in JsValue ov, in JsValue prop, in JsValue value, ref IcEntry ic, bool strict)
    {
        if (ov.IsNullOrUndefined) throw new JsThrowException(NullishSetError(ov, prop));
        SetPropSlow(ov, prop, value, ref ic, strict);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void JitGrowSlots(JsObject obj, int slot) => GrowSlots(obj, slot);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitGetElemSlow(in JsValue ov, in JsValue kv, ref IcEntry ic)
    {
        if (ov.IsObject) return GetElemKeyed(ov, kv, ref ic);
        if (ov.IsNullOrUndefined) throw new JsThrowException(NullishReadError(ov, kv));
        return GetElemSlow(ov, kv);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitSetElemSlow(in JsValue ov, in JsValue kv, in JsValue value, bool strict, ref IcEntry ic)
    {
        if (ov.IsObject) { SetElemKeyed(ov, kv, value, strict, ref ic); return; }
        if (ov.IsNullOrUndefined && (kv.IsString || kv.IsNumber)) throw new JsThrowException(NullishSetError(ov, kv));
        SetElemSlow(ov, kv, value, strict);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitDelProp(in JsValue ov, string prop, bool strict)
    {
        var obj = ov.IsObject ? Unsafe.As<JsObject>(ov.Ref!) : Operations.ToObject(Realm, ov);
        bool ok = obj.Delete(new PropertyKey(prop));
        if (!ok && strict) throw JsErrors.TypeError(Realm, $"Cannot delete property '{prop}'");
        return JsValue.FromBool(ok);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitDelElem(in JsValue ov, in JsValue kv, bool strict)
    {
        var obj = ov.IsObject ? Unsafe.As<JsObject>(ov.Ref!) : Operations.ToObject(Realm, ov);
        var key = kv.IsString ? new PropertyKey(kv.AsStringUnchecked) : Operations.ToPropertyKey(Realm, kv);
        bool ok = obj.Delete(key);
        if (!ok && strict) throw JsErrors.TypeError(Realm, $"Cannot delete property '{key}'");
        return JsValue.FromBool(ok);
    }

    /// <summary>Fast element append (<c>arr[arr.length] = v</c>) on a pristine dense array.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTryArrayAppend(JsArray arr, uint idx, in JsValue value)
    {
        if (idx == arr.Length && idx < uint.MaxValue - 1 && arr.LengthWritable && arr.Extensible && !JsArray.ProtoChainMayHaveIndices(arr.Proto))
        {
            arr.Push(value);
            return true;
        }
        return false;
    }

    /// <summary>Fast string character element read (<c>str[idx]</c>) returning <see cref="JsValue.Empty"/> if out-of-bounds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue JitTryStringGetElem(in JsValue str, int idx)
    {
        if (str.Ref is string s)
            return (uint)idx < (uint)s.Length ? new JsValue(Realm.CharString(s[idx])) : JsValue.Empty;
        string flat = str.AsStringUnchecked;
        return (uint)idx < (uint)flat.Length ? new JsValue(Realm.CharString(flat[idx])) : JsValue.Empty;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitDefinePropK(in JsValue obj, in JsValue prop, in JsValue value, ref IcEntry ic) =>
        DefineLiteralProp(obj, prop, value, ref ic);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitDefineFieldK(in JsValue obj, in JsValue prop, in JsValue value, ref IcEntry ic) =>
        DefineFieldProp(obj, prop, value, ref ic);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTypedGetFast(JsTypedArray ta, double key, ref JsValue dst) =>
        ta.TryGetElementFast(key, ref dst);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTypedSetFast(JsTypedArray ta, double key, in JsValue v) =>
        ta.TrySetElementFast(key, v);

    /// <summary>Unboxed TypedArray element read directly into a <see cref="double"/> (no JsValue XOR).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTypedGetDouble(JsTypedArray ta, int idx, out double result) =>
        ta.TryGetDoubleFast(idx, out result);

    /// <summary>Unboxed TypedArray element write directly from a <see cref="double"/> (no JsValue XOR).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTypedSetDouble(JsTypedArray ta, int idx, double value) =>
        ta.TrySetDoubleFast(idx, value);

    // ------------------------------------------------------------------ JIT arithmetic / comparison / misc helpers

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitAddSlow(in JsValue a, in JsValue b) => Operations.Add(Realm, a, b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitAddConst(in JsValue a, in JsValue k)
    {
        if (a.IsNumber && k.IsString)
        {
            string s = NumberFormatting.ToString(JsValue.LoadNumber(a)) + k.AsStringUnchecked;
            Realm.ChargeOutput(s.Length);
            return new JsValue(s);
        }
        return Operations.Add(Realm, a, k);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitAddConstInt32(int a, in JsValue k)
    {
        if (k.IsString)
        {
            string s = NumberFormatting.IntToString(a) + k.AsStringUnchecked;
            Realm.ChargeOutput(s.Length);
            return new JsValue(s);
        }
        return Operations.Add(Realm, new JsValue(a), k);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitAddConstDouble(double a, in JsValue k)
    {
        if (k.IsString)
        {
            string s = NumberFormatting.ToString(a) + k.AsStringUnchecked;
            Realm.ChargeOutput(s.Length);
            return new JsValue(s);
        }
        return Operations.Add(Realm, new JsValue(a), k);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitToString(in JsValue a) => a.IsString ? a : new JsValue(Operations.ToString(Realm, a));

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitInt32ToString(int a) => new JsValue(NumberFormatting.IntToString(a));

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitDoubleToString(double a) => new JsValue(NumberFormatting.ToString(a));

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool JitIn(in JsValue key, in JsValue obj) => Operations.HasProperty(Realm, obj, key);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitInNoThrow(in JsValue key, in JsValue obj)
    {
        try { return JsValue.FromBool(Operations.HasProperty(Realm, obj, key)); }
        catch (JsThrowException ex) { return Raise(ex.Value); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool JitInstanceOf(in JsValue lhs, in JsValue rhs) => Operations.InstanceOf(Realm, lhs, rhs);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitInstanceOfNoThrow(in JsValue lhs, in JsValue rhs)
    {
        try { return JsValue.FromBool(Operations.InstanceOf(Realm, lhs, rhs)); }
        catch (JsThrowException ex) { return Raise(ex.Value); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool JitLooseEquals(in JsValue a, in JsValue b) => Operations.LooseEquals(Realm, a, b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitArithSlow(Op op, in JsValue a, in JsValue b) => BigIntOps.Arith(Realm, op, a, b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitArithImmSlow(Op op, in JsValue a, int imm) => ArithImmSlow(op, a, imm);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool JitCompareSlow(Op op, in JsValue a, in JsValue b) => CompareSlow(op, a, b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool JitCompareImmSlow(Op op, in JsValue a, int imm) => CompareImmSlow(op, a, imm);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitStrictEquals(in JsValue a, in JsValue b) => StrictEqualsInline(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTruthy(in JsValue v) => TruthyInline(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JitMod(double a, double b) => JsMod(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JsValue JitTypeof(in JsValue v) => TypeofValue(v);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitNegSlow(in JsValue a) => BigIntOps.Negate(Realm, a);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitPlusSlow(in JsValue a) => new JsValue(Operations.ToNumber(Realm, a));

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal double JitPlusDoubleSlow(in JsValue a) => Operations.ToNumber(Realm, a);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitToNumericSlow(in JsValue a) => Operations.ToNumericValue(Realm, a);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitIncSlow(in JsValue a) => BigIntOps.Increment(Realm, a, 1);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitDecSlow(in JsValue a) => BigIntOps.Increment(Realm, a, -1);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitToPropertyKey(in JsValue a)
    {
        if (a.IsNumber && Operations.IsArrayIndexNumber(JsValue.LoadNumber(a))) return a;
        if (a.IsString || a.IsSymbol) return a;
        return Operations.ToPropertyKeyValue(Realm, a);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitToPropertyKeyChk(in JsValue baseVal, in JsValue keyVal)
    {
        if (!baseVal.IsNotNullish) throw new JsThrowException(ErrorValue(ErrorKind.TypeError, "Cannot read properties of null or undefined"));
        return JitToPropertyKey(keyVal);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitNewObject(int capacity) => JsValue.FromObject(new JsObject(Realm, Realm.ObjectRootShape, capacity));

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitNewObjectLiteral(Frame f, int keysObjIdx, ref IcEntry ic, int valStart, int count) =>
        NewObjectLiteralSlow(f, keysObjIdx, ref ic, valStart, count);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitNewArray(int capacity) => JsValue.FromObject(new JsArray(Realm, capacity));

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitClosure(Frame f, int fi) => JsValue.FromObject(CreateClosure(f.T.Functions[fi], f.Env, f.Feedback.Child(fi), f));

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue JitPrivateGet(in JsValue ov, JsPrivateName name) => PrivateGet(ov, name);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitPrivateSet(in JsValue ov, JsPrivateName name, in JsValue value) => PrivateSet(ov, name, value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitPrivateDefine(in JsValue ov, JsPrivateName name, in JsValue value) => PrivateDefine(ov, name, value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool JitPrivateGetFast(in JsValue ov, JsPrivateName name, ref JsValue dst) => PrivateGetFast(ov, name, ref dst);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool JitPrivateSetFast(in JsValue ov, JsPrivateName name, in JsValue value) => PrivateSetFast(ov, name, value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int JitIterNext(Frame f, int pc) => IterNextOp(f, pc);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int JitForInNext(Frame f, int pc) => ForInNextOp(f, pc);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void JitDestructArray(Frame f, in JsValue sv, int dst, int n)
    {
        if (sv.IsObject && Unsafe.As<JsObject>(sv.Ref!).ElementKind == JsObject.ElementKindArray
            && TryDestructDense(Unsafe.As<JsArray>(sv.Ref!), ref f.Regs[f.Base + dst], n))
            return;
        DestructArraySlow(sv, f.Regs, f.Base + dst, n);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int JitRareOp(Frame f, int pc) => RareOp(f, pc);

    // ------------------------------------------------------------------ Math / String / Number / Map / Set / DataView intrinsic helpers for JIT

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JitMathRound(double x)
    {
        if (double.IsNaN(x) || double.IsInfinity(x) || x == 0) return x;
        if (x > 0 && x < 0.5) return 0;
        if (x < 0 && x >= -0.5) return -0.0;
        double fl = Math.Floor(x);
        if (fl == x) return x;
        return x - fl >= 0.5 ? fl + 1 : fl;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JitMathSign(double x) => double.IsNaN(x) ? double.NaN : x > 0 ? 1.0 : x < 0 ? -1.0 : x;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JitMathHypot2(double a, double b)
    {
        if (double.IsInfinity(a) || double.IsInfinity(b)) return double.PositiveInfinity;
        if (double.IsNaN(a) || double.IsNaN(b)) return double.NaN;
        return Math.Sqrt(a * a + b * b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JitMathMin2(double a, double b)
    {
        if (double.IsNaN(a) || double.IsNaN(b)) return double.NaN;
        if (a == 0 && b == 0) return double.IsNegative(a) ? a : b;
        return a < b ? a : b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JitMathMax2(double a, double b)
    {
        if (double.IsNaN(a) || double.IsNaN(b)) return double.NaN;
        if (a == 0 && b == 0) return double.IsNegative(a) ? b : a;
        return a > b ? a : b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JitMathMin3(double a, double b, double c) => JitMathMin2(JitMathMin2(a, b), c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JitMathMax3(double a, double b, double c) => JitMathMax2(JitMathMax2(a, b), c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JitMathMin4(double a, double b, double c, double d) => JitMathMin2(JitMathMin3(a, b, c), d);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JitMathMax4(double a, double b, double c, double d) => JitMathMax2(JitMathMax3(a, b, c), d);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JitStringCharCodeAt(in JsValue str, int idx)
    {
        if (str.Ref is string s)
            return (uint)idx < (uint)s.Length ? (double)s[idx] : double.NaN;
        string flat = str.AsStringUnchecked;
        return (uint)idx < (uint)flat.Length ? (double)flat[idx] : double.NaN;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue JitStringCharAt(in JsValue str, int idx)
    {
        string s = str.Ref as string ?? str.AsStringUnchecked;
        return (uint)idx < (uint)s.Length ? new JsValue(Realm.CharString(s[idx])) : JsValue.EmptyString;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JsValue JitStringCodePointAt(in JsValue str, int idx)
    {
        string s = str.Ref as string ?? str.AsStringUnchecked;
        if ((uint)idx >= (uint)s.Length) return JsValue.Undefined;
        if (char.IsHighSurrogate(s[idx]) && idx + 1 < s.Length && char.IsLowSurrogate(s[idx + 1]))
            return new JsValue(char.ConvertToUtf32(s[idx], s[idx + 1]));
        return new JsValue((double)s[idx]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue JitStringFromCharCode(double x) =>
        new JsValue(Realm.CharString((char)Operations.DoubleToInt32(x)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JitMathClz32(double x)
    {
        uint u = (uint)Operations.DoubleToInt32(x);
        return u == 0 ? 32 : System.Numerics.BitOperations.LeadingZeroCount(u);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JitMathFround(double x) => (float)x;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JitMathImul(double a, double b) => Operations.DoubleToInt32(a) * Operations.DoubleToInt32(b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitNumberIsFinite(double d) => double.IsFinite(d);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitNumberIsNaN(double d) => double.IsNaN(d);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitNumberIsInteger(double d) => double.IsFinite(d) && Math.Truncate(d) == d;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitNumberIsSafeInteger(double d) => double.IsFinite(d) && Math.Truncate(d) == d && Math.Abs(d) <= 9007199254740991.0;

    // ---- Guarded Map / Set / Array.pop / DataView helpers (return false on incompatible receiver / out-of-bounds so caller runs general builtin)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTryArrayPop(in JsValue receiver, out JsValue result)
    {
        if (receiver.IsObject && receiver.Ref is JsArray arr && arr.Dense && arr.LengthWritable && !arr.IsQueue && !JsArray.ProtoChainMayHaveIndices(arr.Proto))
        {
            uint len = arr.Length;
            if (len == 0) { result = JsValue.Undefined; return true; }
            uint last = len - 1;
            if (last < (uint)arr.Items.Length)
            {
                var v = arr.Items[last];
                if (v.Bits != JsValue.EmptyBits)
                {
                    arr.Items[last] = JsValue.Empty;
                    arr.Length = last;
                    result = v;
                    return true;
                }
            }
        }
        result = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTryMapGet(in JsValue receiver, in JsValue key, out JsValue result)
    {
        if (receiver.IsObject && receiver.Ref is JsMap { IsSet: false } m)
        {
            result = m.Table.TryGet(in key, out var v) ? v : JsValue.Undefined;
            return true;
        }
        result = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTryMapGetDouble(in JsValue receiver, double key, out JsValue result)
    {
        if (receiver.IsObject && receiver.Ref is JsMap { IsSet: false } m)
        {
            var kv = new JsValue(key);
            result = m.Table.TryGet(in kv, out var v) ? v : JsValue.Undefined;
            return true;
        }
        result = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTryMapHas(in JsValue receiver, in JsValue key, out bool has)
    {
        if (receiver.IsObject && receiver.Ref is JsMap { IsSet: false } m)
        {
            has = m.Table.Has(in key);
            return true;
        }
        has = false;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTryMapHasDouble(in JsValue receiver, double key, out bool has)
    {
        if (receiver.IsObject && receiver.Ref is JsMap { IsSet: false } m)
        {
            var kv = new JsValue(key);
            has = m.Table.Has(in kv);
            return true;
        }
        has = false;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool JitTryMapSet(in JsValue receiver, in JsValue key, in JsValue val)
    {
        if (receiver.IsObject && receiver.Ref is JsMap { IsSet: false } m)
        {
            m.Table.Set(Realm, key, val);
            return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTryMapDelete(in JsValue receiver, in JsValue key, out bool deleted)
    {
        if (receiver.IsObject && receiver.Ref is JsMap { IsSet: false } m)
        {
            deleted = m.Table.Delete(in key);
            return true;
        }
        deleted = false;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTrySetHas(in JsValue receiver, in JsValue key, out bool has)
    {
        if (receiver.IsObject && receiver.Ref is JsMap { IsSet: true } s)
        {
            has = s.Table.Has(in key);
            return true;
        }
        has = false;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTrySetHasDouble(in JsValue receiver, double key, out bool has)
    {
        if (receiver.IsObject && receiver.Ref is JsMap { IsSet: true } s)
        {
            var kv = new JsValue(key);
            has = s.Table.Has(in kv);
            return true;
        }
        has = false;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool JitTrySetAdd(in JsValue receiver, in JsValue key)
    {
        if (receiver.IsObject && receiver.Ref is JsMap { IsSet: true } s)
        {
            s.Table.Set(Realm, key, key);
            return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool JitTrySetAddDouble(in JsValue receiver, double key)
    {
        if (receiver.IsObject && receiver.Ref is JsMap { IsSet: true } s)
        {
            var kv = new JsValue(key);
            s.Table.Set(Realm, kv, kv);
            return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTrySetDelete(in JsValue receiver, in JsValue key, out bool deleted)
    {
        if (receiver.IsObject && receiver.Ref is JsMap { IsSet: true } s)
        {
            deleted = s.Table.Delete(in key);
            return true;
        }
        deleted = false;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTrySetDeleteDouble(in JsValue receiver, double key, out bool deleted)
    {
        if (receiver.IsObject && receiver.Ref is JsMap { IsSet: true } s)
        {
            var kv = new JsValue(key);
            deleted = s.Table.Delete(in kv);
            return true;
        }
        deleted = false;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTryDataViewGet(in JsValue receiver, int offset, bool littleEndian, int kind, out double result)
    {
        if (offset >= 0 && receiver.IsObject && receiver.Ref is JsDataView dv && !dv.IsOutOfBounds)
        {
            int size = kind == 2 ? 8 : 4;
            if ((long)offset + size <= dv.ByteLength)
            {
                var span = dv.Buffer.Data.AsSpan(dv.ByteOffset + offset, size);
                if (kind == 0)
                {
                    result = littleEndian ? BinaryPrimitives.ReadInt32LittleEndian(span) : BinaryPrimitives.ReadInt32BigEndian(span);
                    return true;
                }
                if (kind == 1)
                {
                    result = littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(span) : BinaryPrimitives.ReadUInt32BigEndian(span);
                    return true;
                }
                double d = littleEndian ? BinaryPrimitives.ReadDoubleLittleEndian(span) : BinaryPrimitives.ReadDoubleBigEndian(span);
                result = double.IsNaN(d) ? JsValue.CanonicalNaN : d;
                return true;
            }
        }
        result = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool JitTryDataViewSet(in JsValue receiver, int offset, double val, bool littleEndian, int kind)
    {
        if (offset >= 0 && receiver.IsObject && receiver.Ref is JsDataView dv && !dv.Buffer.Immutable && !dv.IsOutOfBounds)
        {
            int size = kind == 2 ? 8 : 4;
            if ((long)offset + size <= dv.ByteLength)
            {
                var span = dv.Buffer.Data.AsSpan(dv.ByteOffset + offset, size);
                if (kind < 2)
                {
                    uint u = (uint)Operations.DoubleToInt32(val);
                    if (littleEndian) BinaryPrimitives.WriteUInt32LittleEndian(span, u);
                    else BinaryPrimitives.WriteUInt32BigEndian(span, u);
                    return true;
                }
                if (littleEndian) BinaryPrimitives.WriteDoubleLittleEndian(span, val);
                else BinaryPrimitives.WriteDoubleBigEndian(span, val);
                return true;
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ Fast-call monkey-patch fallback helpers

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal double JitCallFallbackD0(JsValue fn)
    {
        var r = CallValue(fn, JsValue.Undefined, ReadOnlySpan<JsValue>.Empty);
        if (r.IsNumber) return r.Num;
        throw new JitFastCallBailoutException(r);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal double JitCallFallbackD1(JsValue fn, double a0)
    {
        var v0 = new JsValue(a0);
        var r = CallValue(fn, JsValue.Undefined, new ReadOnlySpan<JsValue>(in v0));
        if (r.IsNumber) return r.Num;
        throw new JitFastCallBailoutException(r);
    }

    [InlineArray(2)] private struct FastArgs2 { private JsValue _e0; }
    [InlineArray(3)] private struct FastArgs3 { private JsValue _e0; }
    [InlineArray(4)] private struct FastArgs4 { private JsValue _e0; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal double JitCallFallbackD2(JsValue fn, double a0, double a1)
    {
        FastArgs2 args = default;
        args[0] = new JsValue(a0);
        args[1] = new JsValue(a1);
        var r = CallValue(fn, JsValue.Undefined, args);
        if (r.IsNumber) return r.Num;
        throw new JitFastCallBailoutException(r);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal double JitCallFallbackD3(JsValue fn, double a0, double a1, double a2)
    {
        FastArgs3 args = default;
        args[0] = new JsValue(a0);
        args[1] = new JsValue(a1);
        args[2] = new JsValue(a2);
        var r = CallValue(fn, JsValue.Undefined, args);
        if (r.IsNumber) return r.Num;
        throw new JitFastCallBailoutException(r);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal double JitCallFallbackD4(JsValue fn, double a0, double a1, double a2, double a3)
    {
        FastArgs4 args = default;
        args[0] = new JsValue(a0);
        args[1] = new JsValue(a1);
        args[2] = new JsValue(a2);
        args[3] = new JsValue(a3);
        var r = CallValue(fn, JsValue.Undefined, args);
        if (r.IsNumber) return r.Num;
        throw new JitFastCallBailoutException(r);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal double JitCallMethodFallbackD1(JsValue fn, JsValue receiver, double a0)
    {
        var v0 = new JsValue(a0);
        var r = CallValue(fn, receiver, new ReadOnlySpan<JsValue>(in v0));
        if (r.IsNumber) return r.Num;
        throw new JitFastCallBailoutException(r);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal double JitCallMethodFallbackD2(JsValue fn, JsValue receiver, double a0, double a1)
    {
        FastArgs2 args = default;
        args[0] = new JsValue(a0);
        args[1] = new JsValue(a1);
        var r = CallValue(fn, receiver, args);
        if (r.IsNumber) return r.Num;
        throw new JitFastCallBailoutException(r);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal double JitCallMethodFallbackD3(JsValue fn, JsValue receiver, double a0, double a1, double a2)
    {
        FastArgs3 args = default;
        args[0] = new JsValue(a0);
        args[1] = new JsValue(a1);
        args[2] = new JsValue(a2);
        var r = CallValue(fn, receiver, args);
        if (r.IsNumber) return r.Num;
        throw new JitFastCallBailoutException(r);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal double JitCallMethodFallbackD4(JsValue fn, JsValue receiver, double a0, double a1, double a2, double a3)
    {
        FastArgs4 args = default;
        args[0] = new JsValue(a0);
        args[1] = new JsValue(a1);
        args[2] = new JsValue(a2);
        args[3] = new JsValue(a3);
        var r = CallValue(fn, receiver, args);
        if (r.IsNumber) return r.Num;
        throw new JitFastCallBailoutException(r);
    }
}

/// <summary>Internal signal when a monkey-patched callee returns a non-number inside a fast-call wrapper.</summary>
internal sealed class JitFastCallBailoutException : Exception
{
    public readonly JsValue Value;
    public JitFastCallBailoutException(JsValue value) => Value = value;
}
