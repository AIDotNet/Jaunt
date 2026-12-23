using System;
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

    /// <summary>Maximum CLR-stack depth for unboxed direct fast-call recursion before probing / faulting.</summary>
    internal const int MaxFastCallNativeDepth = 512;

    /// <summary>Computes safe remaining depth for a direct fast-call entry, ensuring native stack safety.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int JitFastCallBudget()
    {
        EnsureNativeStack();
        int rem = _spLimit - Sp;
        if (rem <= 0) StackOverflowFrame();
        return rem < MaxFastCallNativeDepth ? rem : MaxFastCallNativeDepth;
    }

    /// <summary>Called when a direct fast-call exhausts its native depth chunk: checks MaxDepth and probes CLR stack.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int JitFastCallRenewDepth(int depthConsumed)
    {
        int rem = _spLimit - Sp - depthConsumed;
        if (rem <= 0) StackOverflowFrame();
        EnsureNativeStack();
        return rem < MaxFastCallNativeDepth ? rem : MaxFastCallNativeDepth;
    }

    /// <summary>
    /// Fast JIT-to-JIT or JIT-to-Interpreter closure invocation from <c>Op.Call</c> / <c>Op.CallMethod</c>.
    /// Preserves Jaunt's overlapping register window and zero-barrier pooled frames.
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
        // Ultra-lean hot path: plain closure, same realm, compiled JIT entry, overlapping register window!
        if ((flags & (InlineCallMask | FunctionFlags.NeedsArgsArray)) == 0
            && d < _spLimit
            && ReferenceEquals(callerRegs, _chunk)
            && end <= callerRegs.Length
            && ReferenceEquals(Realm, callee.Realm)
            && fb.JitTier >= 2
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
        if (fb.JitTier >= 2 && fb.JitEntry is { } jitEntry)
        {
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
        if (fb.JitTier >= 2 && fb.JitEntry is { } jitEntry)
        {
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
            if (f.Feedback.JitTier >= 2 && f.Feedback.JitEntry is { } jitEntry)
            {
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
        if (init.Feedback.JitTier >= 2 && init.Feedback.JitEntry is { } entry && (init.Template.Flags & InlineCallMask) == 0)
        {
            var f = PushGetterFrame(init, in thisValue);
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
            if (pf.Feedback.JitTier >= 2 && pf.Feedback.JitEntry is { } jitEntry)
            {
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
            if (fb.JitTier >= 2 && fb.JitEntry is { } entry)
            {
                if (--_ticks <= 0) Checkpoint();
                if ((Sp & 15) == 0) EnsureNativeStack();
                var f = PushGetterFrame(c, in receiver);
                var r = entry(this, f);
                if (f.Flags == FrameFlags.None) { _top = f.SavedTop; Sp--; }
                else PopFrame(f);
                if (r.Bits == JsValue.EmptyBits) throw new JsThrowException(TakePending());
                return r;
            }
        }
        return CallCachedGetter(acc, receiver);
    }

    // ------------------------------------------------------------------ JIT hoisted unboxed Array callback loops

    /// <summary>
    /// Runs a dense numeric <c>Array</c> callback loop (<c>forEach</c>/<c>map</c>/<c>filter</c>/<c>some</c>/<c>every</c>)
    /// directly against a Tier 2 unboxed <c>JitFastEntry</c> delegate, hoisting the delegate cast, native-stack probe,
    /// and bailout handler out of the per-element loop. Returns true if the entire remaining range completed or exited early.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool TryRunJitArrayIterate(
        JsArray arr, JsClosure cb, ref long i, long len, int kind,
        JsValue[]? mapItems, JsValue[]? filterBuf, ref int filterCount, int filterLimit,
        out bool earlyExit, out JsValue earlyResult)
    {
        earlyExit = false;
        earlyResult = default;
        if (!ReferenceEquals(Realm, cb.Realm)) return false;
        var fast = cb.Feedback.JitFastEntry;
        if (fast == null) return false;
        if (fast is JsJitFastD1 f1)
        {
            int budget = JitFastCallBudget();
            try
            {
                if (kind == 1 && mapItems != null)
                {
                    for (; i < len; i++)
                    {
                        if (!arr.TryGetElement((uint)i, out var v) || !v.IsNumber) return false;
                        if (--_ticks <= 0) Checkpoint();
                        JsValue.StoreNumber(ref mapItems[i], f1(this, cb, JsValue.LoadNumber(v), budget));
                    }
                    return true;
                }
                if (kind == 2 && filterBuf != null)
                {
                    for (; i < len; i++)
                    {
                        if (!arr.TryGetElement((uint)i, out var v) || !v.IsNumber) return false;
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
                        if (!arr.TryGetElement((uint)i, out var v) || !v.IsNumber) return false;
                        if (--_ticks <= 0) Checkpoint();
                        f1(this, cb, JsValue.LoadNumber(v), budget);
                    }
                    return true;
                }
                if (kind == 3)
                {
                    for (; i < len; i++)
                    {
                        if (!arr.TryGetElement((uint)i, out var v) || !v.IsNumber) return false;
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
                        if (!arr.TryGetElement((uint)i, out var v) || !v.IsNumber) return false;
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
                    if (!arr.TryGetElement((uint)i, out var v) || !v.IsNumber) return false;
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
                    if (!arr.TryGetElement((uint)i, out var v) || !v.IsNumber) return false;
                    if (--_ticks <= 0) Checkpoint();
                    if (fb1(this, cb, JsValue.LoadNumber(v), budget)) { earlyExit = true; earlyResult = JsValue.True; return true; }
                }
                return true;
            }
            if (kind == 4)
            {
                for (; i < len; i++)
                {
                    if (!arr.TryGetElement((uint)i, out var v) || !v.IsNumber) return false;
                    if (--_ticks <= 0) Checkpoint();
                    if (!fb1(this, cb, JsValue.LoadNumber(v), budget)) { earlyExit = true; earlyResult = JsValue.False; return true; }
                }
                return true;
            }
            if (kind == 1 && mapItems != null)
            {
                for (; i < len; i++)
                {
                    if (!arr.TryGetElement((uint)i, out var v) || !v.IsNumber) return false;
                    if (--_ticks <= 0) Checkpoint();
                    mapItems[i] = JsValue.FromBool(fb1(this, cb, JsValue.LoadNumber(v), budget));
                }
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Runs a dense numeric <c>Array.prototype.reduce</c>/<c>reduceRight</c> loop directly against a Tier 2 unboxed
    /// <see cref="JsJitFastD2"/> delegate, keeping <c>double acc</c> unboxed in an XMM register across the entire array.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool TryRunJitArrayReduce(JsArray arr, JsClosure cb, ref long k, long len, bool right, ref JsValue acc)
    {
        if (!ReferenceEquals(Realm, cb.Realm) || !acc.IsNumber || cb.Feedback.JitFastEntry is not JsJitFastD2 f2) return false;
        int budget = JitFastCallBudget();
        double dAcc = JsValue.LoadNumber(acc);
        try
        {
            for (; k < len; k++)
            {
                long idx = right ? len - 1 - k : k;
                if (!arr.TryGetElement((uint)idx, out var v) || !v.IsNumber) { acc = new JsValue(dAcc); return false; }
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

    // ------------------------------------------------------------------ Math intrinsic helpers for JIT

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
    internal static double JitStringCharCodeAt(in JsValue str, int idx)
    {
        if (str.Ref is string s)
            return (uint)idx < (uint)s.Length ? (double)s[idx] : double.NaN;
        string flat = str.AsStringUnchecked;
        return (uint)idx < (uint)flat.Length ? (double)flat[idx] : double.NaN;
    }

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
}

/// <summary>Internal signal when a monkey-patched callee returns a non-number inside a fast-call wrapper.</summary>
internal sealed class JitFastCallBailoutException : Exception
{
    public readonly JsValue Value;
    public JitFastCallBailoutException(JsValue value) => Value = value;
}
