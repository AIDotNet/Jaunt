using System;
using System.Collections.Generic;
using System.Numerics;
using Jaunt.Compiler;
using Jaunt.Runtime;

namespace Jaunt.Jit;

internal enum RegKind : byte
{
    Unknown = 0,
    Int32 = 1,
    Double = 2,
    Boxed = 3,
}

/// <summary>
/// Static CFG, Def-Use Register Web Splitting, Liveness, and Type-Specialization Analyzer for Tier 2 &amp; Fast-Call JIT.
/// <para>
/// Splits reused virtual registers into disjoint SSA-like Def-Use Webs so non-numeric setup code (arrays, closures,
/// booleans, iterators) never poisons hot loop counters/accumulators sharing the same register slot later.
/// Also supports functions with <c>try/catch/finally</c> and <c>for..of</c> exception handlers by keeping only
/// handler-live webs boxed in memory while unboxing all inner webs to CLR GP/XMM registers.
/// </para>
/// </summary>
internal sealed class BytecodeAnalysis
{
    public readonly FunctionTemplate Template;

    /// <summary>Number of disjoint Def-Use register webs in the function.</summary>
    public int WebCount { get; private set; }
    /// <summary>Maps each web ID <c>[0..WebCount)</c> back to its underlying bytecode register index <c>[0..RegisterCount)</c>.</summary>
    public int[] WebOrigReg { get; private set; } = Array.Empty<int>();
    /// <summary>Inferred storage kind for each web <c>[0..WebCount)</c>.</summary>
    public RegKind[] WebKinds { get; private set; } = Array.Empty<RegKind>();
    /// <summary>True if web must stay boxed in <c>r0[WebOrigReg[w]]</c> (in-place mutation, TDZ, or live across an exception handler entry).</summary>
    public bool[] WebPinnedBoxed { get; private set; } = Array.Empty<bool>();
    /// <summary>True for Int32 webs proven to stay within <c>[0, int.MaxValue]</c> with simple increments.</summary>
    public bool[] WebSafeInt32Counter { get; private set; } = Array.Empty<bool>();
    /// <summary>True for Int32 webs proven to stay within <c>[0, int.MaxValue - 1024]</c> (safe for <c>i + imm</c> without overflow).</summary>
    public bool[] WebSafeInt32CounterMargin { get; private set; } = Array.Empty<bool>();
    /// <summary>True for single-def Int32 expression webs whose every transitive use truncates via ECMA-262 <c>ToInt32</c>/<c>ToUint32</c>.</summary>
    public bool[] WebOnlyBitwiseTruncated { get; private set; } = Array.Empty<bool>();
    /// <summary>True if web has a single dominating <c>LoadInt</c> or exact-Int32 numeric <c>LoadConst</c> definition.</summary>
    public bool[] WebHasConstInt32 { get; private set; } = Array.Empty<bool>();
    public int[] WebConstInt32 { get; private set; } = Array.Empty<int>();
    /// <summary>True if web has a single dominating numeric <c>LoadConst</c> or <c>LoadInt</c> definition.</summary>
    public bool[] WebHasConstDouble { get; private set; } = Array.Empty<bool>();
    public double[] WebConstDouble { get; private set; } = Array.Empty<double>();

    /// <summary>Backward-jump target PCs (loop headers eligible for OSR entry).</summary>
    public readonly SortedSet<int> LoopHeaders = new();
    /// <summary>All jump and exception-handler target PCs in the function.</summary>
    public readonly HashSet<int> JumpTargets = new();
    /// <summary>Reachable instruction PCs (excludes unreachable trailing RetUndef emitted by CodeGen).</summary>
    public readonly HashSet<int> Reachable = new();

    public bool HasDynamicScope;
    public bool HasCoroutines;
    public bool HasTailCalls;
    public bool Tier2Eligible;
    public int PromotedCount;
    public bool FastCallEligible;
    public bool FastCallReturnsBool;
    public bool FastCallSelfRecursive;
    public bool FastCallCanBailout;
    public bool FastCallHasBools;
    public byte FastCallUsedParamMask;
    public bool[] FastCallWebIsBool = Array.Empty<bool>();

    // ---- Internal web & liveness lookup tables
    private bool _identityWebs;
    private readonly Dictionary<int, int> _pcToIdx = new();
    private ushort[] _webIn = Array.Empty<ushort>();
    private int[] _instDefStart = Array.Empty<int>();
    private int[] _defReg = Array.Empty<int>();
    private int[] _defToWeb = Array.Empty<int>();
    private int[] _entryWeb = Array.Empty<int>();
    private ulong[] _liveInBits = Array.Empty<ulong>();
    private int _regWords;
    private readonly Dictionary<int, int[]> _livePromotedCache = new();

    private BytecodeAnalysis(FunctionTemplate t)
    {
        Template = t;
    }

    public int ParamEntryWeb(int paramReg) => _identityWebs ? paramReg : _entryWeb[paramReg];

    public int UseWeb(int pc, int reg)
    {
        if (_identityWebs || !_pcToIdx.TryGetValue(pc, out int idx)) return reg;
        return _webIn[idx * Template.RegisterCount + reg];
    }

    public int DefWeb(int pc, int reg)
    {
        if (_identityWebs || !_pcToIdx.TryGetValue(pc, out int idx)) return reg;
        int start = _instDefStart[idx], end = _instDefStart[idx + 1];
        for (int d = start; d < end; d++)
        {
            if (_defReg[d] == reg) return _defToWeb[d];
        }
        return _webIn[idx * Template.RegisterCount + reg];
    }

    public bool TryGetConstInt32Web(int web, out int value)
    {
        if ((uint)web < (uint)WebHasConstInt32.Length && WebHasConstInt32[web])
        {
            value = WebConstInt32[web];
            return true;
        }
        value = 0;
        return false;
    }

    public bool TryGetConstDoubleWeb(int web, out double value)
    {
        if ((uint)web < (uint)WebHasConstDouble.Length && WebHasConstDouble[web])
        {
            value = WebConstDouble[web];
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>Returns the promoted (<c>Int32</c>/<c>Double</c>) webs that are live-in at <paramref name="pc"/> (at most one per underlying register).</summary>
    public int[] GetLivePromotedWebs(int pc)
    {
        if (_livePromotedCache.TryGetValue(pc, out var cached)) return cached;
        if (!_pcToIdx.TryGetValue(pc, out int idx))
        {
            _livePromotedCache[pc] = Array.Empty<int>();
            return Array.Empty<int>();
        }
        int regCount = Template.RegisterCount;
        int bitOff = idx * _regWords;
        var list = new List<int>(8);
        for (int r = 0; r < regCount; r++)
        {
            if ((_liveInBits[bitOff + (r >> 6)] & (1UL << (r & 63))) == 0) continue;
            int w = _identityWebs ? r : _webIn[idx * regCount + r];
            if (WebKinds[w] is RegKind.Int32 or RegKind.Double)
                list.Add(w);
        }
        var arr = list.Count == 0 ? Array.Empty<int>() : list.ToArray();
        _livePromotedCache[pc] = arr;
        return arr;
    }

    public static BytecodeAnalysis Analyze(FunctionTemplate t, JsJitOptions options)
    {
        var a = new BytecodeAnalysis(t);
        var code = t.Code;
        int regCount = t.RegisterCount;
        bool hasEnvOps = false;
        bool hasNonFastOps = false;
        bool hasRetUndef = false;

        // ---- Pass 0: Compute reachable instruction PCs (including handler targets of reachable try regions)
        ComputeReachable(t, a.Reachable, a.JumpTargets);

        // ---- Pass 1: Structural opcode scan
        for (int pc = 0; pc < code.Length;)
        {
            var op = (Op)code[pc];
            int len = OpInfo.Length(code, pc);
            if (!a.Reachable.Contains(pc)) { pc += len; continue; }
            int? jmpTarget = BaselineJitCompiler.GetJumpTarget(code, pc, op);
            if (jmpTarget.HasValue && jmpTarget.Value <= pc)
                a.LoopHeaders.Add(jmpTarget.Value);

            switch (op)
            {
                case Op.Yield:
                case Op.YieldRaw:
                case Op.Await:
                case Op.InitialYield:
                case Op.DelegateNext:
                    a.HasCoroutines = true;
                    hasNonFastOps = true;
                    break;

                case Op.PushWith:
                case Op.PushEnvNamed:
                case Op.LdName:
                case Op.LdNameCall:
                case Op.StName:
                case Op.DelName:
                case Op.CallEval:
                case Op.CallEvalSpread:
                case Op.TailCallEval:
                case Op.EvalDeclare:
                case Op.EvalInitVar:
                case Op.CreateMappedArguments:
                case Op.ResolveRef:
                case Op.LdRef:
                case Op.StRef:
                    a.HasDynamicScope = true;
                    hasNonFastOps = true;
                    break;

                case Op.TailCall:
                case Op.TailCallMethod:
                case Op.TailCallSpread:
                    a.HasTailCalls = true;
                    hasNonFastOps = true;
                    break;

                case Op.RetUndef:
                case Op.RetFieldInit:
                    hasRetUndef = true;
                    break;

                case Op.PushEnv:
                case Op.PopEnv:
                case Op.CopyEnv:
                case Op.LdEnv:
                case Op.LdEnvChk:
                case Op.StEnv:
                case Op.StEnvChk:
                    hasEnvOps = true;
                    hasNonFastOps = true;
                    break;

                case Op.Closure:
                case Op.ClassCreate:
                case Op.New:
                case Op.NewSpread:
                case Op.SuperCall:
                case Op.SuperCallSpread:
                case Op.SuperBind:
                case Op.CallSpread:
                case Op.CallSpread1:
                case Op.CallSpread2:
                case Op.NewObject:
                case Op.NewObjectLiteral:
                case Op.NewArray:
                case Op.ArrayPush:
                case Op.ArrayPushHole:
                case Op.ArraySpread:
                case Op.DefineProp:
                case Op.DefinePropK:
                case Op.DefineFieldK:
                case Op.DefineAccessor:
                case Op.DefineMethod:
                case Op.SetProto:
                case Op.CopyDataProps:
                case Op.ObjectRest:
                case Op.NewRegExp:
                case Op.GetTemplateObject:
                case Op.CreateArguments:
                case Op.CreateRestArray:
                case Op.PrivateGet:
                case Op.PrivateSet:
                case Op.PrivateDefine:
                case Op.PrivateIn:
                case Op.PrivateMethod:
                case Op.NewPrivateName:
                case Op.Throw:
                case Op.ThrowTypeError:
                case Op.ThrowRefError:
                case Op.ThrowConstAssign:
                case Op.ThrowIfNotObject:
                case Op.CheckTdz:
                case Op.GetIterator:
                case Op.GetIteratorObj:
                case Op.GetAsyncIterator:
                case Op.IterNext:
                case Op.IterNextOrUndef:
                case Op.IterRest:
                case Op.IterClose:
                case Op.IterCloseQuiet:
                case Op.DestructArray:
                case Op.ForInPrepare:
                case Op.ForInNext:
                case Op.NewDisposeStack:
                case Op.AddDisposable:
                case Op.DisposeSync:
                case Op.DisposeNext:
                case Op.DisposeMerge:
                case Op.DynamicImport:
                case Op.LdImport:
                case Op.ImportMeta:
                case Op.Intrinsic:
                case Op.ParseJsonConst:
                case Op.DelProp:
                case Op.DelElem:
                case Op.GetSuper:
                case Op.SetSuper:
                case Op.LoadSuperBase:
                case Op.SetHomeObject:
                case Op.SetFieldInit:
                case Op.SetGlobal:
                case Op.InitGlobalLex:
                case Op.GetGlobalTypeof:
                case Op.SetProp:
                case Op.GetElem:
                case Op.SetElem:
                case Op.SetElemK:
                case Op.LoadThis:
                case Op.LoadNewTarget:
                case Op.LoadCallee:
                case Op.LoadUndef:
                case Op.LoadNull:
                case Op.LoadEmpty:
                case Op.ArgCount:
                case Op.ArgLength:
                case Op.ArgElem:
                case Op.ToStringOp:
                case Op.ToStrPart:
                case Op.StrConcat:
                case Op.AddConst:
                case Op.ToPropertyKey:
                case Op.ToPropertyKeyChk:
                case Op.Typeof:
                case Op.Eq:
                case Op.Ne:
                case Op.In:
                case Op.InstanceOf:
                case Op.JmpNullish:
                case Op.JmpNotNullish:
                case Op.JmpUndef:
                case Op.JmpNotUndef:
                    // Note: CallMethod & GetGlobal ARE allowed for guarded Math.* intrinsics in CheckFastCallEligibility!
                    hasNonFastOps = true;
                    break;
            }
            pc += len;
        }

        if (a.HasCoroutines || a.HasDynamicScope)
        {
            a.InitIdentityFallback(regCount);
            for (int r = 0; r < regCount; r++) a.WebKinds[r] = RegKind.Boxed;
            a.Tier2Eligible = false;
            a.FastCallEligible = false;
            return a;
        }

        // ---- Pass 2: Build CFG, Exact Liveness (with handler edges), and Def-Use Register Webs
        BuildWebsAndLiveness(t, a, out var webDefCount, out var webSingleDefPc, out var webHasEntryDef, out var webHasHandlerDef);

        int webCount = a.WebCount;
        var pinned = a.WebPinnedBoxed;
        var nonNum = new bool[webCount];
        var numUse = new bool[webCount];
        var arithNumUse = new bool[webCount];
        var bigIntTaint = new bool[webCount];
        var strTaint = new bool[webCount];
        var flowsToStrAdd = new bool[webCount];
        var bitwiseDefWeb = new bool[webCount];
        var truthyOrNullishTested = new bool[webCount];

        // ---- Pass 2.5: Single-definition web constant detection + BigInt / String / nonNum taint seeding
        DetectWebConstantsAndSeedTaints(t, a, webDefCount, webSingleDefPc, webHasEntryDef, webHasHandlerDef, bigIntTaint, strTaint, nonNum, bitwiseDefWeb);
        PropagateTaints(t, a, bigIntTaint, strTaint, flowsToStrAdd, nonNum, truthyOrNullishTested);

        // ---- Pass 3: Mark per-web pinned, non-numeric, truthiness-tested, and numeric use properties
        for (int pc = 0; pc < code.Length;)
        {
            var op = (Op)code[pc];
            int len = OpInfo.Length(code, pc);
            if (a.Reachable.Contains(pc))
                MarkWebPinnedAndUses(t, a, code, pc, op, pinned, nonNum, numUse, arithNumUse, strTaint, flowsToStrAdd, truthyOrNullishTested);
            pc += len;
        }

        // ---- Pass 4: Seed initial web types
        int initEnd = t.InitUndefEnd < 0 ? regCount : t.InitUndefEnd;
        for (int w = 0; w < webCount; w++)
        {
            int origReg = a.WebOrigReg[w];
            if (pinned[w] || nonNum[w])
            {
                a.WebKinds[w] = RegKind.Boxed;
            }
            else if (webHasEntryDef[w])
            {
                if (origReg < t.ParamCount)
                {
                    // Speculate Double on numeric parameters unless tested for truthiness/undefined (e.g. `x = x || 0`)
                    a.WebKinds[w] = (numUse[w] && !truthyOrNullishTested[w]) ? RegKind.Double : RegKind.Boxed;
                }
                else if (origReg < initEnd)
                {
                    // Hoisted var or missing param whose initial `undefined` reaches a read -> must stay Boxed
                    a.WebKinds[w] = RegKind.Boxed;
                }
                else
                {
                    a.WebKinds[w] = RegKind.Unknown;
                }
            }
            else
            {
                a.WebKinds[w] = RegKind.Unknown;
            }
        }

        // ---- Pass 5: Fixed-point forward type inference over webs (converges in 2-4 iterations)
        bool changed = true;
        for (int iter = 0; iter < 6 && changed; iter++)
        {
            changed = false;
            for (int pc = 0; pc < code.Length;)
            {
                var op = (Op)code[pc];
                int len = OpInfo.Length(code, pc);
                if (a.Reachable.Contains(pc))
                    InferInstruction(t, a, code, pc, op, a.WebKinds, pinned, nonNum, numUse, arithNumUse, truthyOrNullishTested, bitwiseDefWeb, webDefCount, ref changed);
                pc += len;
            }
        }

        int promoted = 0;
        int nonConstPromoted = 0;
        for (int w = 0; w < webCount; w++)
        {
            if (a.WebKinds[w] == RegKind.Unknown || pinned[w] || nonNum[w])
            {
                a.WebKinds[w] = RegKind.Boxed;
            }
            else if (a.WebKinds[w] is RegKind.Int32 or RegKind.Double)
            {
                promoted++;
                if (!a.WebHasConstInt32[w] && !a.WebHasConstDouble[w])
                    nonConstPromoted++;
            }
        }
        a.PromotedCount = promoted;
        bool worthTier2 = nonConstPromoted > 0
            && (a.LoopHeaders.Count > 0 || t.Code.Length <= 160 || nonConstPromoted * 40 >= t.Code.Length);
        a.Tier2Eligible = options.EnableTier2 && worthTier2;

        // ---- Pass 6: Prove overflow-free Int32 loop counters & bitwise-truncated Int32 expression trees
        if (a.Tier2Eligible)
        {
            ProveSafeInt32Counters(t, a);
            ProveBitwiseTruncatedWebs(t, a, webDefCount, webHasEntryDef, webHasHandlerDef);
        }

        // ---- Pass 7: Check Fast-Call eligibility (0..4 numeric args -> double, or 1..2 numeric args -> bool)
        if (options.EnableFastCalls && !hasNonFastOps && !hasEnvOps && !hasRetUndef
            && t.Handlers.Length == 0
            && t.ParamCount <= 4
            && (t.Flags & (FunctionFlags.NoThisBinding | FunctionFlags.NeedsArgsArray | FunctionFlags.ClassConstructor | FunctionFlags.Generator | FunctionFlags.Async)) == FunctionFlags.NoThisBinding)
        {
            CheckFastCallEligibility(t, a, options, webHasEntryDef);
            if (a.FastCallEligible && options.EnableTier2)
                a.Tier2Eligible = true;
        }

        return a;
    }

    private void InitIdentityFallback(int regCount)
    {
        _identityWebs = true;
        WebCount = regCount;
        WebOrigReg = new int[regCount];
        for (int r = 0; r < regCount; r++) WebOrigReg[r] = r;
        WebKinds = new RegKind[regCount];
        WebPinnedBoxed = new bool[regCount];
        WebSafeInt32Counter = new bool[regCount];
        WebSafeInt32CounterMargin = new bool[regCount];
        WebOnlyBitwiseTruncated = new bool[regCount];
        WebHasConstInt32 = new bool[regCount];
        WebConstInt32 = new int[regCount];
        WebHasConstDouble = new bool[regCount];
        WebConstDouble = new double[regCount];
    }

    private static void ComputeReachable(FunctionTemplate t, HashSet<int> reachable, HashSet<int> jumpTargets)
    {
        var code = t.Code;
        var handlers = t.Handlers;
        var work = new Stack<int>();
        void Enqueue(int target)
        {
            if (target >= 0 && target < code.Length && reachable.Add(target))
                work.Push(target);
        }
        Enqueue(0);

        while (work.Count > 0)
        {
            int pc = work.Pop();
            while (pc < code.Length)
            {
                for (int h = 0; h < handlers.Length; h++)
                {
                    if (pc >= handlers[h].Start && pc < handlers[h].End)
                    {
                        jumpTargets.Add(handlers[h].Target);
                        Enqueue(handlers[h].Target);
                    }
                }

                var op = (Op)code[pc];
                int len = OpInfo.Length(code, pc);
                int? jt = BaselineJitCompiler.GetJumpTarget(code, pc, op);
                if (jt.HasValue)
                {
                    jumpTargets.Add(jt.Value);
                    Enqueue(jt.Value);
                }
                if (op == Op.SwitchInt)
                {
                    int n = code[pc + 2];
                    for (int i = 0; i < n; i++)
                    {
                        int st = code[pc + 3 + i];
                        jumpTargets.Add(st);
                        Enqueue(st);
                    }
                }
                if (op is Op.Jmp or Op.Ret or Op.RetUndef or Op.RetFieldInit
                    or Op.Throw or Op.ThrowTypeError or Op.ThrowRefError or Op.ThrowConstAssign
                    or Op.TailCall or Op.TailCallMethod or Op.TailCallSpread or Op.TailCallEval)
                {
                    break;
                }
                pc += len;
                if (pc >= code.Length || !reachable.Add(pc)) break;
            }
        }
    }

    private static bool SameEnclosingHandlers(HandlerEntry[] handlers, int pcA, int pcB)
    {
        for (int i = 0; i < handlers.Length; i++)
        {
            bool inA = pcA >= handlers[i].Start && pcA < handlers[i].End;
            bool inB = pcB >= handlers[i].Start && pcB < handlers[i].End;
            if (inA != inB) return false;
        }
        return true;
    }

    private static bool IsBlockTerminatorOrBranch(int[] code, int pc, Op op) =>
        BaselineJitCompiler.GetJumpTarget(code, pc, op).HasValue
        || op is Op.SwitchInt or Op.Jmp or Op.Ret or Op.RetUndef or Op.RetFieldInit
            or Op.Throw or Op.ThrowTypeError or Op.ThrowRefError or Op.ThrowConstAssign
            or Op.TailCall or Op.TailCallMethod or Op.TailCallSpread or Op.TailCallEval;

    private static void BuildWebsAndLiveness(
        FunctionTemplate t, BytecodeAnalysis a,
        out int[] webDefCount, out int[] webSingleDefPc, out bool[] webHasEntryDef, out bool[] webHasHandlerDef)
    {
        var code = t.Code;
        var handlers = t.Handlers;
        int regCount = t.RegisterCount;
        int regWords = Math.Max(1, (regCount + 63) >> 6);
        a._regWords = regWords;

        var pcs = new List<int>(code.Length / 3 + 4);
        for (int pc = 0; pc < code.Length;)
        {
            int len = OpInfo.Length(code, pc);
            if (a.Reachable.Contains(pc))
            {
                a._pcToIdx[pc] = pcs.Count;
                pcs.Add(pc);
            }
            pc += len;
        }

        int n = pcs.Count;
        if (n == 0)
        {
            a.InitIdentityFallback(regCount);
            a._liveInBits = Array.Empty<ulong>();
            webDefCount = new int[regCount];
            webSingleDefPc = new int[regCount];
            Array.Fill(webSingleDefPc, -1);
            webHasEntryDef = new bool[regCount];
            Array.Fill(webHasEntryDef, true);
            webHasHandlerDef = new bool[regCount];
            return;
        }

        // ---- Partition reachable instructions into basic blocks (aligned with handler [Start, End) boundaries)
        var bStarts = new List<int>(n / 4 + 4);
        var instBlock = new int[n];
        for (int i = 0; i < n; i++)
        {
            int pc = pcs[i];
            bool isLeader = i == 0
                || a.JumpTargets.Contains(pc)
                || IsBlockTerminatorOrBranch(code, pcs[i - 1], (Op)code[pcs[i - 1]])
                || (handlers.Length > 0 && !SameEnclosingHandlers(handlers, pcs[i - 1], pc));
            if (isLeader) bStarts.Add(i);
            instBlock[i] = bStarts.Count - 1;
        }
        int blockCount = bStarts.Count;
        var bStart = bStarts.ToArray();
        var bEnd = new int[blockCount];
        for (int b = 0; b < blockCount; b++)
            bEnd[b] = (b + 1 < blockCount ? bStart[b + 1] : n) - 1;

        var normSucc = new int[blockCount][];
        var excSucc = new (int Block, int ExcReg)[blockCount][];
        for (int b = 0; b < blockCount; b++)
        {
            int lastIdx = bEnd[b];
            int lastPc = pcs[lastIdx];
            var lastOp = (Op)code[lastPc];
            int lastLen = OpInfo.Length(code, lastPc);

            var ns = new List<int>(2);
            bool fallsThrough = lastOp is not (Op.Jmp or Op.Ret or Op.RetUndef or Op.RetFieldInit
                or Op.Throw or Op.ThrowTypeError or Op.ThrowRefError or Op.ThrowConstAssign
                or Op.TailCall or Op.TailCallMethod or Op.TailCallSpread or Op.TailCallEval);
            if (fallsThrough && a._pcToIdx.TryGetValue(lastPc + lastLen, out int nextIdx))
                ns.Add(instBlock[nextIdx]);
            int? jt = BaselineJitCompiler.GetJumpTarget(code, lastPc, lastOp);
            if (jt.HasValue && a._pcToIdx.TryGetValue(jt.Value, out int jIdx))
                ns.Add(instBlock[jIdx]);
            if (lastOp == Op.SwitchInt)
            {
                int cnt = code[lastPc + 2];
                for (int k = 0; k < cnt; k++)
                    if (a._pcToIdx.TryGetValue(code[lastPc + 3 + k], out int swIdx))
                        ns.Add(instBlock[swIdx]);
            }
            normSucc[b] = ns.Count == 0 ? Array.Empty<int>() : ns.ToArray();

            if (handlers.Length == 0)
            {
                excSucc[b] = Array.Empty<(int, int)>();
            }
            else
            {
                int repPc = pcs[bStart[b]];
                var es = new List<(int, int)>(2);
                for (int h = 0; h < handlers.Length; h++)
                {
                    if (repPc >= handlers[h].Start && repPc < handlers[h].End
                        && a._pcToIdx.TryGetValue(handlers[h].Target, out int hIdx))
                    {
                        es.Add((instBlock[hIdx], handlers[h].ExceptionReg));
                    }
                }
                excSucc[b] = es.Count == 0 ? Array.Empty<(int, int)>() : es.ToArray();
            }
        }

        // ---- Per-instruction register uses & unconditional defs for exact backward liveness
        var instUses = new ulong[n * regWords];
        var instKills = new ulong[n * regWords];
        for (int i = 0; i < n; i++)
        {
            int pc = pcs[i];
            var op = (Op)code[pc];
            CollectInstructionUsesDefsExt(code, pc, op,
                use: r => { if ((uint)r < (uint)regCount) instUses[i * regWords + (r >> 6)] |= 1UL << (r & 63); },
                def: r => { if ((uint)r < (uint)regCount) instKills[i * regWords + (r >> 6)] |= 1UL << (r & 63); },
                inPlaceDef: r =>
                {
                    if ((uint)r < (uint)regCount)
                        instUses[i * regWords + (r >> 6)] |= 1UL << (r & 63);
                });
        }

        // ---- Backward Register Liveness Fixpoint (including exceptional handler edges!)
        var liveIn = new ulong[n * regWords];
        a._liveInBits = liveIn;
        var tmpOut = new ulong[regWords];
        var excLive = new ulong[regWords];
        bool livenessChanged = true;
        while (livenessChanged)
        {
            livenessChanged = false;
            for (int b = blockCount - 1; b >= 0; b--)
            {
                Array.Clear(excLive);
                var es = excSucc[b];
                for (int ei = 0; ei < es.Length; ei++)
                {
                    int hFirstOff = bStart[es[ei].Block] * regWords;
                    int excReg = es[ei].ExcReg;
                    for (int w = 0; w < regWords; w++)
                    {
                        ulong bits = liveIn[hFirstOff + w];
                        if ((uint)excReg < (uint)regCount && (excReg >> 6) == w)
                            bits &= ~(1UL << (excReg & 63));
                        excLive[w] |= bits;
                    }
                }

                for (int i = bEnd[b]; i >= bStart[b]; i--)
                {
                    Array.Clear(tmpOut);
                    if (i < bEnd[b])
                    {
                        int nextOff = (i + 1) * regWords;
                        for (int w = 0; w < regWords; w++) tmpOut[w] = liveIn[nextOff + w];
                    }
                    else
                    {
                        var ns = normSucc[b];
                        for (int si = 0; si < ns.Length; si++)
                        {
                            int sOff = bStart[ns[si]] * regWords;
                            for (int w = 0; w < regWords; w++) tmpOut[w] |= liveIn[sOff + w];
                        }
                    }

                    int off = i * regWords;
                    for (int w = 0; w < regWords; w++)
                    {
                        // Any register live at an enclosing handler target is live-in before i runs (even if i defines it, since i may throw first!)
                        ulong nextIn = instUses[off + w] | excLive[w] | (tmpOut[w] & ~instKills[off + w]);
                        if (nextIn != liveIn[off + w])
                        {
                            liveIn[off + w] = nextIn;
                            livenessChanged = true;
                        }
                    }
                }
            }
        }

        // Fallback to 1-web-per-register only for abnormally large functions (> 1024 instructions)
        if (n > 1024 || regCount == 0)
        {
            a.InitIdentityFallback(regCount);
            webDefCount = new int[regCount];
            Array.Fill(webDefCount, 2);
            webSingleDefPc = new int[regCount];
            Array.Fill(webSingleDefPc, -1);
            webHasEntryDef = new bool[regCount];
            Array.Fill(webHasEntryDef, true);
            webHasHandlerDef = new bool[regCount];
            for (int h = 0; h < handlers.Length; h++)
            {
                if ((uint)handlers[h].ExceptionReg < (uint)regCount)
                {
                    a.WebPinnedBoxed[handlers[h].ExceptionReg] = true;
                    webHasHandlerDef[handlers[h].ExceptionReg] = true;
                }
                if (a._pcToIdx.TryGetValue(handlers[h].Target, out int hIdx))
                {
                    int hOff = hIdx * regWords;
                    for (int r = 0; r < regCount; r++)
                        if ((liveIn[hOff + (r >> 6)] & (1UL << (r & 63))) != 0)
                            a.WebPinnedBoxed[r] = true;
                }
            }
            return;
        }

        // ---- Enumerate all definitions:
        // [0 .. regCount): entry pseudo-defs
        // [regCount .. handlerDefEnd): handler ExceptionReg pseudo-defs at h.Target blocks
        // [handlerDefEnd .. totalDefs): instruction defs
        var defRegList = new List<int>(regCount + handlers.Length + n);
        var defPcList = new List<int>(regCount + handlers.Length + n);
        var defInPlaceList = new List<bool>(regCount + handlers.Length + n);
        var perRegDefs = new List<int>[regCount];
        for (int r = 0; r < regCount; r++)
        {
            perRegDefs[r] = new List<int>(4) { r };
            defRegList.Add(r);
            defPcList.Add(-1);
            defInPlaceList.Add(false);
        }

        var blockHandlerDefs = new List<int>?[blockCount];
        for (int h = 0; h < handlers.Length; h++)
        {
            int excReg = handlers[h].ExceptionReg;
            if ((uint)excReg < (uint)regCount && a._pcToIdx.TryGetValue(handlers[h].Target, out int hIdx))
            {
                int hb = instBlock[hIdx];
                int d = defRegList.Count;
                defRegList.Add(excReg);
                defPcList.Add(-2);
                defInPlaceList.Add(false);
                perRegDefs[excReg].Add(d);
                (blockHandlerDefs[hb] ??= new List<int>(2)).Add(d);
            }
        }
        int handlerDefEnd = defRegList.Count;

        var instDefStart = new int[n + 1];
        for (int i = 0; i < n; i++)
        {
            instDefStart[i] = defRegList.Count;
            int pc = pcs[i];
            var op = (Op)code[pc];
            CollectInstructionUsesDefsExt(code, pc, op,
                use: static _ => { },
                def: r =>
                {
                    if ((uint)r < (uint)regCount)
                    {
                        int d = defRegList.Count;
                        defRegList.Add(r);
                        defPcList.Add(pc);
                        defInPlaceList.Add(false);
                        perRegDefs[r].Add(d);
                    }
                },
                inPlaceDef: r =>
                {
                    if ((uint)r < (uint)regCount)
                    {
                        int d = defRegList.Count;
                        defRegList.Add(r);
                        defPcList.Add(pc);
                        defInPlaceList.Add(true);
                        perRegDefs[r].Add(d);
                    }
                });
        }
        instDefStart[n] = defRegList.Count;

        int totalDefs = defRegList.Count;
        var defRegArr = defRegList.ToArray();
        var defInPlaceArr = defInPlaceList.ToArray();
        a._instDefStart = instDefStart;
        a._defReg = defRegArr;

        // Map each global defId -> per-register local bit index [0 .. K_r)
        int maxDefsPerReg = 1;
        var defLocalBit = new int[totalDefs];
        var regLocalToGlobal = new int[regCount][];
        for (int r = 0; r < regCount; r++)
        {
            var list = perRegDefs[r];
            if (list.Count > maxDefsPerReg) maxDefsPerReg = list.Count;
            var arr = list.ToArray();
            regLocalToGlobal[r] = arr;
            for (int li = 0; li < arr.Length; li++) defLocalBit[arr[li]] = li;
        }

        int dWords = (maxDefsPerReg + 63) >> 6;
        int blockStride = regCount * dWords;
        var rchIn = new ulong[blockCount * blockStride];
        var blockOut = new ulong[blockCount * blockStride];
        var blockAllDefs = handlers.Length > 0 ? new ulong[blockCount * blockStride] : null;

        // Seed Block 0 entry defs & handler-target pseudo-defs
        for (int r = 0; r < regCount; r++)
            rchIn[r * dWords] = 1UL; // local bit 0 is always entryDef(r)

        for (int b = 0; b < blockCount; b++)
        {
            if (blockHandlerDefs[b] is { } hDefs)
            {
                for (int hi = 0; hi < hDefs.Count; hi++)
                {
                    int hd = hDefs[hi];
                    int r = defRegArr[hd];
                    int lb = defLocalBit[hd];
                    rchIn[b * blockStride + r * dWords + (lb >> 6)] |= 1UL << (lb & 63);
                }
            }
            if (blockAllDefs != null)
            {
                for (int i = bStart[b]; i <= bEnd[b]; i++)
                {
                    for (int d = instDefStart[i]; d < instDefStart[i + 1]; d++)
                    {
                        int r = defRegArr[d];
                        int lb = defLocalBit[d];
                        blockAllDefs[b * blockStride + r * dWords + (lb >> 6)] |= 1UL << (lb & 63);
                    }
                }
            }
        }

        // ---- Forward Basic-Block Reaching Definitions Fixpoint
        var cur = new ulong[blockStride];
        bool rchChanged = true;
        while (rchChanged)
        {
            rchChanged = false;
            for (int b = 0; b < blockCount; b++)
            {
                Array.Copy(rchIn, b * blockStride, cur, 0, blockStride);
                for (int i = bStart[b]; i <= bEnd[b]; i++)
                {
                    for (int d = instDefStart[i]; d < instDefStart[i + 1]; d++)
                    {
                        int r = defRegArr[d];
                        int lb = defLocalBit[d];
                        int rOff = r * dWords;
                        if (!defInPlaceArr[d])
                        {
                            for (int w = 0; w < dWords; w++) cur[rOff + w] = 0;
                        }
                        cur[rOff + (lb >> 6)] |= 1UL << (lb & 63);
                    }
                }

                // Propagate cur to normal successors
                int outOff = b * blockStride;
                Array.Copy(cur, 0, blockOut, outOff, blockStride);
                var ns = normSucc[b];
                for (int si = 0; si < ns.Length; si++)
                {
                    int sOff = ns[si] * blockStride;
                    for (int w = 0; w < blockStride; w++)
                    {
                        ulong merged = rchIn[sOff + w] | cur[w];
                        if (merged != rchIn[sOff + w]) { rchIn[sOff + w] = merged; rchChanged = true; }
                    }
                }

                // Propagate (rchIn[b] | blockAllDefs[b]) to exceptional successors (for r != ExcReg)
                var es = excSucc[b];
                for (int ei = 0; ei < es.Length; ei++)
                {
                    int hOff = es[ei].Block * blockStride;
                    int excReg = es[ei].ExcReg;
                    int bInOff = b * blockStride;
                    for (int r = 0; r < regCount; r++)
                    {
                        if (r == excReg) continue;
                        int rOff = r * dWords;
                        for (int w = 0; w < dWords; w++)
                        {
                            ulong excBits = rchIn[bInOff + rOff + w] | blockAllDefs![bInOff + rOff + w];
                            ulong merged = rchIn[hOff + rOff + w] | excBits;
                            if (merged != rchIn[hOff + rOff + w]) { rchIn[hOff + rOff + w] = merged; rchChanged = true; }
                        }
                    }
                }
            }
        }

        // ---- Union-Find over totalDefs to form minimal Def-Use Webs
        var parent = new int[totalDefs];
        for (int d = 0; d < totalDefs; d++) parent[d] = d;
        int Find(int x)
        {
            while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
            return x;
        }
        void Union(int x, int y)
        {
            int rx = Find(x), ry = Find(y);
            if (rx != ry)
            {
                if (rx < ry) parent[ry] = rx;
                else parent[rx] = ry;
            }
        }

        int FirstGlobalDef(int r)
        {
            int rOff = r * dWords;
            var map = regLocalToGlobal[r];
            for (int w = 0; w < dWords; w++)
            {
                ulong bits = cur[rOff + w];
                if (bits != 0)
                    return map[(w << 6) + BitOperations.TrailingZeroCount(bits)];
            }
            return r; // fallback to entryDef(r)
        }

        void UnionAllReaching(int r)
        {
            int rOff = r * dWords;
            var map = regLocalToGlobal[r];
            int first = -1;
            for (int w = 0; w < dWords; w++)
            {
                ulong bits = cur[rOff + w];
                while (bits != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(bits);
                    int gd = map[(w << 6) + bit];
                    if (first < 0) first = gd;
                    else Union(first, gd);
                    bits &= bits - 1;
                }
            }
        }

        var firstDefBefore = new int[n * regCount];
        for (int b = 0; b < blockCount; b++)
        {
            Array.Copy(rchIn, b * blockStride, cur, 0, blockStride);
            for (int i = bStart[b]; i <= bEnd[b]; i++)
            {
                int rowOff = i * regCount;
                for (int r = 0; r < regCount; r++)
                    firstDefBefore[rowOff + r] = FirstGlobalDef(r);

                int pc = pcs[i];
                var op = (Op)code[pc];
                CollectInstructionUsesDefsExt(code, pc, op,
                    use: r => { if ((uint)r < (uint)regCount) UnionAllReaching(r); },
                    def: static _ => { },
                    inPlaceDef: r => { if ((uint)r < (uint)regCount) UnionAllReaching(r); });

                for (int d = instDefStart[i]; d < instDefStart[i + 1]; d++)
                {
                    int r = defRegArr[d];
                    int lb = defLocalBit[d];
                    int rOff = r * dWords;
                    if (defInPlaceArr[d])
                    {
                        Union(d, firstDefBefore[rowOff + r]);
                    }
                    else
                    {
                        for (int w = 0; w < dWords; w++) cur[rOff + w] = 0;
                    }
                    cur[rOff + (lb >> 6)] |= 1UL << (lb & 63);
                }
            }
        }

        // ---- Compact Union-Find roots into contiguous Web IDs [0 .. WebCount)
        var rootToWeb = new int[totalDefs];
        Array.Fill(rootToWeb, -1);
        var defToWeb = new int[totalDefs];
        var origRegs = new List<int>(totalDefs);
        int nextWeb = 0;
        for (int d = 0; d < totalDefs; d++)
        {
            int root = Find(d);
            int w = rootToWeb[root];
            if (w < 0)
            {
                w = nextWeb++;
                rootToWeb[root] = w;
                origRegs.Add(defRegArr[root]);
            }
            defToWeb[d] = w;
        }

        a._identityWebs = false;
        a.WebCount = nextWeb;
        a.WebOrigReg = origRegs.ToArray();
        a.WebKinds = new RegKind[nextWeb];
        a.WebPinnedBoxed = new bool[nextWeb];
        a.WebSafeInt32Counter = new bool[nextWeb];
        a.WebSafeInt32CounterMargin = new bool[nextWeb];
        a.WebOnlyBitwiseTruncated = new bool[nextWeb];
        a.WebHasConstInt32 = new bool[nextWeb];
        a.WebConstInt32 = new int[nextWeb];
        a.WebHasConstDouble = new bool[nextWeb];
        a.WebConstDouble = new double[nextWeb];
        a._defToWeb = defToWeb;

        a._entryWeb = new int[regCount];
        for (int r = 0; r < regCount; r++) a._entryWeb[r] = defToWeb[r];

        var webIn = new ushort[n * regCount];
        for (int k = 0; k < webIn.Length; k++)
            webIn[k] = (ushort)defToWeb[firstDefBefore[k]];
        a._webIn = webIn;

        // Compute per-web definition metadata & pin handler webs!
        webDefCount = new int[nextWeb];
        webSingleDefPc = new int[nextWeb];
        Array.Fill(webSingleDefPc, -1);
        webHasEntryDef = new bool[nextWeb];
        webHasHandlerDef = new bool[nextWeb];

        for (int d = 0; d < totalDefs; d++)
        {
            int w = defToWeb[d];
            if (d < regCount)
            {
                // Entry pseudo-def only counts as an active definition if entryDef actually joined a web with uses or is live at pc 0!
                bool entryLive = (liveIn[d >> 6] & (1UL << (d & 63))) != 0;
                if (entryLive || Find(d) != d)
                {
                    webDefCount[w]++;
                    webHasEntryDef[w] = true;
                }
            }
            else if (d < handlerDefEnd)
            {
                webDefCount[w]++;
                webHasHandlerDef[w] = true;
                a.WebPinnedBoxed[w] = true;
            }
            else
            {
                webDefCount[w]++;
                webSingleDefPc[w] = webDefCount[w] == 1 ? defPcList[d] : -1;
            }
        }

        // Pin every web that is live-in at any reachable exception handler target PC!
        for (int h = 0; h < handlers.Length; h++)
        {
            if (!a._pcToIdx.TryGetValue(handlers[h].Target, out int hIdx)) continue;
            int hOff = hIdx * regWords;
            for (int r = 0; r < regCount; r++)
            {
                if ((liveIn[hOff + (r >> 6)] & (1UL << (r & 63))) != 0)
                {
                    int w = webIn[hIdx * regCount + r];
                    a.WebPinnedBoxed[w] = true;
                }
            }
        }
    }

    private static bool IsExactInt32(double d) => (int)d == d && (d != 0.0 || BitConverter.DoubleToInt64Bits(d) == 0);

    private static bool IsKnownNonNumericMethod(string name) => name is
        "stringify" or "toString" or "toFixed" or "toExponential" or "toPrecision" or "toISOString" or "toLocaleString"
        or "slice" or "substring" or "trim" or "trimStart" or "trimEnd" or "padStart" or "padEnd"
        or "replace" or "replaceAll" or "join" or "repeat" or "toUpperCase" or "toLowerCase" or "charAt"
        or "some" or "every" or "includes" or "has" or "delete" or "startsWith" or "endsWith" or "test" or "hasOwn" or "isArray";

    private static void DetectWebConstantsAndSeedTaints(
        FunctionTemplate t, BytecodeAnalysis a,
        int[] webDefCount, int[] webSingleDefPc, bool[] webHasEntryDef, bool[] webHasHandlerDef,
        bool[] bigIntTaint, bool[] strTaint, bool[] nonNum, bool[] bitwiseDefWeb)
    {
        var code = t.Code;
        // 1. Single-definition web constants (works anywhere in the CFG, including inside loops!)
        for (int w = 0; w < a.WebCount; w++)
        {
            if (webDefCount[w] == 1 && !webHasEntryDef[w] && !webHasHandlerDef[w] && webSingleDefPc[w] >= 0)
            {
                int pc = webSingleDefPc[w];
                var op = (Op)code[pc];
                if (op == Op.LoadInt)
                {
                    int imm = code[pc + 2];
                    a.WebHasConstInt32[w] = true;
                    a.WebConstInt32[w] = imm;
                    a.WebHasConstDouble[w] = true;
                    a.WebConstDouble[w] = imm;
                }
                else if (op == Op.LoadConst && t.Constants[code[pc + 2]].IsNumber)
                {
                    double d = t.Constants[code[pc + 2]].Num;
                    if (IsExactInt32(d))
                    {
                        a.WebHasConstInt32[w] = true;
                        a.WebConstInt32[w] = (int)d;
                    }
                    a.WebHasConstDouble[w] = true;
                    a.WebConstDouble[w] = d;
                }
            }
        }

        // 2. Seed BigInt, String, nonNum, and 32-bit bitwise hash-state taints from instructions
        for (int pc = 0; pc < code.Length;)
        {
            var op = (Op)code[pc];
            int len = OpInfo.Length(code, pc);
            if (!a.Reachable.Contains(pc)) { pc += len; continue; }
            switch (op)
            {
                case Op.LoadConst:
                {
                    var k = t.Constants[code[pc + 2]];
                    int dw = a.DefWeb(pc, code[pc + 1]);
                    if (k.IsBigInt) { bigIntTaint[dw] = true; nonNum[dw] = true; }
                    else if (k.IsString) { strTaint[dw] = true; nonNum[dw] = true; }
                    else if (!k.IsNumber) nonNum[dw] = true;
                    break;
                }
                case Op.LoadUndef:
                case Op.LoadNull:
                case Op.LoadTrue:
                case Op.LoadFalse:
                case Op.LoadEmpty:
                case Op.LoadThis:
                case Op.LoadNewTarget:
                case Op.LoadCallee:
                case Op.GetGlobalTypeof:
                case Op.NewObject:
                case Op.NewObjectLiteral:
                case Op.NewArray:
                case Op.Closure:
                case Op.Not:
                case Op.Eq:
                case Op.Ne:
                case Op.StrictEq:
                case Op.StrictNe:
                case Op.InstanceOf:
                case Op.In:
                case Op.Lt:
                case Op.Le:
                case Op.Gt:
                case Op.Ge:
                case Op.ToPropertyKey:
                case Op.ToPropertyKeyChk:
                case Op.DelProp:
                case Op.DelElem:
                case Op.SuperCall:
                    nonNum[a.DefWeb(pc, code[pc + 1])] = true;
                    break;
                case Op.New:
                    nonNum[a.UseWeb(pc, code[pc + 2])] = true;
                    nonNum[a.DefWeb(pc, code[pc + 1])] = true;
                    break;
                case Op.GetProp:
                case Op.GetElem:
                case Op.Call:
                    nonNum[a.UseWeb(pc, code[pc + 2])] = true;
                    break;
                case Op.SetProp:
                case Op.SetElem:
                case Op.DefinePropK:
                case Op.DefineFieldK:
                case Op.ArrayPush:
                    nonNum[a.UseWeb(pc, code[pc + 1])] = true;
                    break;
                case Op.CallMethod:
                {
                    nonNum[a.UseWeb(pc, code[pc + 2])] = true;
                    var pk = t.Constants[code[pc + 3]];
                    if (pk.IsString && IsKnownNonNumericMethod(pk.AsStringUnchecked))
                    {
                        int dw = a.DefWeb(pc, code[pc + 1]);
                        nonNum[dw] = true;
                        if (pk.AsStringUnchecked is "stringify" or "toString" or "toFixed" or "toExponential" or "toPrecision"
                            or "toISOString" or "toLocaleString" or "substring" or "trim" or "trimStart" or "trimEnd"
                            or "padStart" or "padEnd" or "replace" or "replaceAll" or "join" or "repeat"
                            or "toUpperCase" or "toLowerCase" or "charAt")
                        {
                            strTaint[dw] = true;
                        }
                    }
                    break;
                }
                case Op.AddConst:
                {
                    int dw = a.DefWeb(pc, code[pc + 1]);
                    nonNum[dw] = true;
                    if (t.Constants[code[pc + 3]].IsString) strTaint[dw] = true;
                    break;
                }
                case Op.ToStringOp:
                case Op.ToStrPart:
                case Op.StrConcat:
                case Op.Typeof:
                case Op.ForInNext:
                {
                    int dw = a.DefWeb(pc, code[pc + 1]);
                    strTaint[dw] = true;
                    nonNum[dw] = true;
                    break;
                }
                case Op.StrictEqKJmpFalse:
                case Op.StrictNeKJmpFalse:
                {
                    var k = t.Constants[code[pc + 2]];
                    if (k.IsBigInt)
                    {
                        int uw = a.UseWeb(pc, code[pc + 1]);
                        bigIntTaint[uw] = true;
                        nonNum[uw] = true;
                    }
                    else if (!k.IsNumber)
                    {
                        int uw = a.UseWeb(pc, code[pc + 1]);
                        nonNum[uw] = true;
                    }
                    break;
                }
                case Op.BitOr:
                case Op.BitXor:
                case Op.BitNot:
                case Op.Shl:
                case Op.Shr:
                case Op.UShr:
                    bitwiseDefWeb[a.DefWeb(pc, code[pc + 1])] = true;
                    break;
                case Op.BitAnd:
                {
                    int wa = a.UseWeb(pc, code[pc + 2]), wb = a.UseWeb(pc, code[pc + 3]);
                    bool smallMask = (a.TryGetConstInt32Web(wa, out int ma) && ma >= 0 && ma <= 32767)
                        || (a.TryGetConstInt32Web(wb, out int mb) && mb >= 0 && mb <= 32767);
                    if (!smallMask)
                        bitwiseDefWeb[a.DefWeb(pc, code[pc + 1])] = true;
                    break;
                }
            }
            pc += len;
        }
    }

    private static void PropagateTaints(
        FunctionTemplate t, BytecodeAnalysis a,
        bool[] bigIntTaint, bool[] strTaint, bool[] flowsToStrAdd, bool[] nonNum, bool[] truthyOrNullishTested)
    {
        var code = t.Code;
        bool changed = true;
        for (int iter = 0; iter < 6 && changed; iter++)
        {
            changed = false;
            for (int pc = 0; pc < code.Length;)
            {
                var op = (Op)code[pc];
                int len = OpInfo.Length(code, pc);
                if (!a.Reachable.Contains(pc)) { pc += len; continue; }

                switch (op)
                {
                    case Op.Mov:
                    {
                        int dw = a.DefWeb(pc, code[pc + 1]), sw = a.UseWeb(pc, code[pc + 2]);
                        if (bigIntTaint[sw] && !bigIntTaint[dw]) { bigIntTaint[dw] = true; nonNum[dw] = true; changed = true; }
                        if (bigIntTaint[dw] && !bigIntTaint[sw]) { bigIntTaint[sw] = true; nonNum[sw] = true; changed = true; }
                        if (strTaint[sw] && !strTaint[dw]) { strTaint[dw] = true; nonNum[dw] = true; changed = true; }
                        if (flowsToStrAdd[dw] && !flowsToStrAdd[sw]) { flowsToStrAdd[sw] = true; changed = true; }
                        break;
                    }
                    case Op.Neg:
                    case Op.BitNot:
                    case Op.Inc:
                    case Op.Dec:
                    case Op.ToNumeric:
                    {
                        int dw = a.DefWeb(pc, code[pc + 1]), sw = a.UseWeb(pc, code[pc + 2]);
                        if (bigIntTaint[sw] && !bigIntTaint[dw]) { bigIntTaint[dw] = true; nonNum[dw] = true; changed = true; }
                        if (bigIntTaint[dw] && !bigIntTaint[sw]) { bigIntTaint[sw] = true; nonNum[sw] = true; changed = true; }
                        break;
                    }
                    case Op.Add:
                    {
                        int dw = a.DefWeb(pc, code[pc + 1]);
                        int wa = a.UseWeb(pc, code[pc + 2]), wb = a.UseWeb(pc, code[pc + 3]);
                        if (strTaint[wa] || strTaint[wb])
                        {
                            if (!strTaint[dw]) { strTaint[dw] = true; nonNum[dw] = true; changed = true; }
                            if (!flowsToStrAdd[dw]) { flowsToStrAdd[dw] = true; changed = true; }
                        }
                        if (flowsToStrAdd[dw])
                        {
                            if (!flowsToStrAdd[wa]) { flowsToStrAdd[wa] = true; changed = true; }
                            if (!flowsToStrAdd[wb]) { flowsToStrAdd[wb] = true; changed = true; }
                        }
                        if (!strTaint[wa] && !strTaint[wb] && (bigIntTaint[wa] || bigIntTaint[wb] || bigIntTaint[dw]))
                        {
                            if (!bigIntTaint[wa]) { bigIntTaint[wa] = true; nonNum[wa] = true; changed = true; }
                            if (!bigIntTaint[wb]) { bigIntTaint[wb] = true; nonNum[wb] = true; changed = true; }
                            if (!bigIntTaint[dw]) { bigIntTaint[dw] = true; nonNum[dw] = true; changed = true; }
                        }
                        break;
                    }
                    case Op.Sub:
                    case Op.Mul:
                    case Op.Div:
                    case Op.Mod:
                    case Op.Exp:
                    case Op.BitAnd:
                    case Op.BitOr:
                    case Op.BitXor:
                    case Op.Shl:
                    case Op.Shr:
                    case Op.UShr:
                    {
                        int dw = a.DefWeb(pc, code[pc + 1]);
                        int wa = a.UseWeb(pc, code[pc + 2]), wb = a.UseWeb(pc, code[pc + 3]);
                        if (bigIntTaint[wa] || bigIntTaint[wb] || bigIntTaint[dw])
                        {
                            if (!bigIntTaint[wa]) { bigIntTaint[wa] = true; nonNum[wa] = true; changed = true; }
                            if (!bigIntTaint[wb]) { bigIntTaint[wb] = true; nonNum[wb] = true; changed = true; }
                            if (!bigIntTaint[dw]) { bigIntTaint[dw] = true; nonNum[dw] = true; changed = true; }
                        }
                        break;
                    }
                    case Op.Call:
                    {
                        int dw = a.DefWeb(pc, code[pc + 1]);
                        int argStart = code[pc + 4], argc = code[pc + 5];
                        if (argc > 0 && !bigIntTaint[dw])
                        {
                            for (int i = 0; i < argc; i++)
                            {
                                if (bigIntTaint[a.UseWeb(pc, argStart + i)])
                                {
                                    bigIntTaint[dw] = true;
                                    nonNum[dw] = true;
                                    changed = true;
                                    break;
                                }
                            }
                        }
                        break;
                    }
                    case Op.Lt:
                    case Op.Le:
                    case Op.Gt:
                    case Op.Ge:
                    {
                        int wa = a.UseWeb(pc, code[pc + 2]), wb = a.UseWeb(pc, code[pc + 3]);
                        if (bigIntTaint[wa] && !bigIntTaint[wb]) { bigIntTaint[wb] = true; nonNum[wb] = true; changed = true; }
                        if (bigIntTaint[wb] && !bigIntTaint[wa]) { bigIntTaint[wa] = true; nonNum[wa] = true; changed = true; }
                        break;
                    }
                    case Op.Eq:
                    case Op.Ne:
                    case Op.StrictEq:
                    case Op.StrictNe:
                    {
                        int wa = a.UseWeb(pc, code[pc + 2]), wb = a.UseWeb(pc, code[pc + 3]);
                        if (bigIntTaint[wa] && !bigIntTaint[wb]) { bigIntTaint[wb] = true; nonNum[wb] = true; changed = true; }
                        if (bigIntTaint[wb] && !bigIntTaint[wa]) { bigIntTaint[wa] = true; nonNum[wa] = true; changed = true; }
                        if (nonNum[wa] && !bigIntTaint[wa] && !truthyOrNullishTested[wb]) { truthyOrNullishTested[wb] = true; changed = true; }
                        if (nonNum[wb] && !bigIntTaint[wb] && !truthyOrNullishTested[wa]) { truthyOrNullishTested[wa] = true; changed = true; }
                        break;
                    }
                    case Op.LtJmpFalse:
                    case Op.LeJmpFalse:
                    case Op.GtJmpFalse:
                    case Op.GeJmpFalse:
                    case Op.LtJmpTrue:
                    case Op.LeJmpTrue:
                    case Op.GtJmpTrue:
                    case Op.GeJmpTrue:
                    {
                        int wa = a.UseWeb(pc, code[pc + 1]), wb = a.UseWeb(pc, code[pc + 2]);
                        if (bigIntTaint[wa] && !bigIntTaint[wb]) { bigIntTaint[wb] = true; nonNum[wb] = true; changed = true; }
                        if (bigIntTaint[wb] && !bigIntTaint[wa]) { bigIntTaint[wa] = true; nonNum[wa] = true; changed = true; }
                        break;
                    }
                    case Op.StrictEqJmpFalse:
                    case Op.StrictNeJmpFalse:
                    {
                        int wa = a.UseWeb(pc, code[pc + 1]), wb = a.UseWeb(pc, code[pc + 2]);
                        if (bigIntTaint[wa] && !bigIntTaint[wb]) { bigIntTaint[wb] = true; nonNum[wb] = true; changed = true; }
                        if (bigIntTaint[wb] && !bigIntTaint[wa]) { bigIntTaint[wa] = true; nonNum[wa] = true; changed = true; }
                        if (nonNum[wa] && !bigIntTaint[wa] && !truthyOrNullishTested[wb]) { truthyOrNullishTested[wb] = true; changed = true; }
                        if (nonNum[wb] && !bigIntTaint[wb] && !truthyOrNullishTested[wa]) { truthyOrNullishTested[wa] = true; changed = true; }
                        break;
                    }
                }
                pc += len;
            }
        }
    }

    private static void MarkWebPinnedAndUses(
        FunctionTemplate t, BytecodeAnalysis a, int[] code, int pc, Op op,
        bool[] pinned, bool[] nonNum, bool[] numUse, bool[] arithNumUse, bool[] strTaint, bool[] flowsToStrAdd, bool[] truthyOrNullishTested)
    {
        int U(int reg) => a.UseWeb(pc, reg);
        int D(int reg) => a.DefWeb(pc, reg);

        switch (op)
        {
            case Op.Mov:
            case Op.LoadInt:
            case Op.LoadConst:
            case Op.LdEnv:
            case Op.LdEnvChk:
            case Op.StEnv:
            case Op.StEnvChk:
            case Op.GetGlobal:
            case Op.SetGlobal:
            case Op.InitGlobalLex:
            case Op.Ret:
            case Op.RetUndef:
            case Op.RetFieldInit:
            case Op.Throw:
            case Op.ArgCount:
                break;

            case Op.LoadUndef:
            case Op.LoadNull:
            case Op.LoadTrue:
            case Op.LoadFalse:
            case Op.LoadEmpty:
            case Op.LoadThis:
            case Op.LoadNewTarget:
            case Op.LoadCallee:
            case Op.GetGlobalTypeof:
            case Op.NewObject:
            case Op.NewObjectLiteral:
            case Op.NewArray:
            case Op.Closure:
                nonNum[D(code[pc + 1])] = true;
                break;

            case Op.CheckTdz:
            {
                int uw = U(code[pc + 1]);
                pinned[uw] = true;
                nonNum[uw] = true;
                break;
            }

            case Op.GetProp:
                nonNum[U(code[pc + 2])] = true;
                break;

            case Op.SetProp:
            case Op.DefinePropK:
            case Op.DefineFieldK:
            case Op.ArrayPush:
                nonNum[U(code[pc + 1])] = true;
                break;

            case Op.GetElem:
            {
                nonNum[U(code[pc + 2])] = true;
                int dw = D(code[pc + 1]);
                if (pc + 5 < code.Length && ((Op)code[pc + 5] is Op.JmpTrue or Op.JmpFalse) && code[pc + 6] == code[pc + 1])
                    nonNum[dw] = true;
                break;
            }

            case Op.SetElem:
                nonNum[U(code[pc + 1])] = true;
                break;

            case Op.DelProp:
            case Op.DelElem:
                nonNum[D(code[pc + 1])] = true;
                break;

            case Op.SetElemK:
                nonNum[U(code[pc + 2])] = true;
                if (code[pc + 1] >= 0 && !t.Constants[code[pc + 4]].IsNumber)
                    nonNum[D(code[pc + 1])] = true;
                break;

            case Op.Add:
            {
                int wa = U(code[pc + 2]), wb = U(code[pc + 3]), dw = D(code[pc + 1]);
                if (strTaint[wa] || strTaint[wb] || strTaint[dw])
                {
                    nonNum[dw] = true;
                }
                else if (!flowsToStrAdd[dw] && !nonNum[wa] && !nonNum[wb])
                {
                    numUse[wa] = true;
                    numUse[wb] = true;
                    arithNumUse[wa] = true;
                    arithNumUse[wb] = true;
                }
                break;
            }

            case Op.Sub:
            case Op.Mul:
            case Op.Div:
            case Op.Mod:
            case Op.Exp:
            case Op.BitAnd:
            case Op.BitOr:
            case Op.BitXor:
            case Op.Shl:
            case Op.Shr:
            case Op.UShr:
            {
                int wa = U(code[pc + 2]), wb = U(code[pc + 3]);
                numUse[wa] = true;
                numUse[wb] = true;
                arithNumUse[wa] = true;
                arithNumUse[wb] = true;
                break;
            }

            case Op.Plus:
                // Unary `+expr` coerces strings/booleans to Number; do not speculatively unbox `expr` as already-numeric!
                break;

            case Op.AddI:
            case Op.SubI:
            case Op.Neg:
            case Op.ToNumeric:
            case Op.Inc:
            case Op.Dec:
            case Op.BitNot:
            {
                int uw = U(code[pc + 2]);
                numUse[uw] = true;
                arithNumUse[uw] = true;
                break;
            }

            case Op.AddConst:
            case Op.Not:
            case Op.Typeof:
            case Op.ToStringOp:
            case Op.ToPropertyKey:
                nonNum[D(code[pc + 1])] = true;
                break;

            case Op.ToPropertyKeyChk:
                nonNum[U(code[pc + 2])] = true;
                nonNum[D(code[pc + 1])] = true;
                break;

            case Op.Lt:
            case Op.Le:
            case Op.Gt:
            case Op.Ge:
                numUse[U(code[pc + 2])] = true;
                numUse[U(code[pc + 3])] = true;
                nonNum[D(code[pc + 1])] = true;
                break;

            case Op.Eq:
            case Op.Ne:
            case Op.StrictEq:
            case Op.StrictNe:
            case Op.InstanceOf:
            case Op.In:
                nonNum[D(code[pc + 1])] = true;
                if (op == Op.In) nonNum[U(code[pc + 3])] = true;
                break;

            case Op.LtIJmpFalse:
            case Op.LeIJmpFalse:
            case Op.GtIJmpFalse:
            case Op.GeIJmpFalse:
            case Op.LtIJmpTrue:
            case Op.LeIJmpTrue:
            case Op.GtIJmpTrue:
            case Op.GeIJmpTrue:
            case Op.SwitchInt:
                numUse[U(code[pc + 1])] = true;
                break;

            case Op.LtJmpFalse:
            case Op.LeJmpFalse:
            case Op.GtJmpFalse:
            case Op.GeJmpFalse:
            case Op.LtJmpTrue:
            case Op.LeJmpTrue:
            case Op.GtJmpTrue:
            case Op.GeJmpTrue:
                numUse[U(code[pc + 1])] = true;
                numUse[U(code[pc + 2])] = true;
                break;

            case Op.StrictEqJmpFalse:
            case Op.StrictNeJmpFalse:
                break;

            case Op.StrictEqKJmpFalse:
            case Op.StrictNeKJmpFalse:
                if (!t.Constants[code[pc + 2]].IsNumber)
                    nonNum[U(code[pc + 1])] = true;
                break;

            case Op.JmpTrue:
            case Op.JmpFalse:
                truthyOrNullishTested[U(code[pc + 1])] = true;
                break;

            case Op.JmpNullish:
            case Op.JmpNotNullish:
            case Op.JmpUndef:
            case Op.JmpNotUndef:
            {
                int uw = U(code[pc + 1]);
                truthyOrNullishTested[uw] = true;
                nonNum[uw] = true;
                break;
            }

            case Op.CallMethod:
            {
                nonNum[U(code[pc + 2])] = true;
                int propConst = code[pc + 3], argStart = code[pc + 5], argc = code[pc + 6];
                if (t.Constants[propConst].IsString
                    && OptimizingJitCompiler.TryResolveMathIntrinsic(t.Constants[propConst].AsStringUnchecked, argc) != null)
                {
                    for (int i = 0; i < argc; i++)
                    {
                        int aw = U(argStart + i);
                        numUse[aw] = true;
                        arithNumUse[aw] = true;
                    }
                }
                break;
            }

            case Op.Call:
                nonNum[U(code[pc + 2])] = true;
                break;

            case Op.New:
                nonNum[U(code[pc + 2])] = true;
                nonNum[D(code[pc + 1])] = true;
                break;

            case Op.SuperCall:
                nonNum[D(code[pc + 1])] = true;
                break;

            case Op.SuperBind:
                nonNum[U(code[pc + 1])] = true;
                break;

            case Op.IterNext:
            {
                int itW = U(code[pc + 2]);
                pinned[itW] = true;
                nonNum[itW] = true;
                int itDw = D(code[pc + 2]);
                pinned[itDw] = true;
                nonNum[itDw] = true;
                break;
            }

            case Op.ForInNext:
            {
                int itW = U(code[pc + 2]);
                pinned[itW] = true;
                nonNum[itW] = true;
                int itDw = D(code[pc + 2]);
                pinned[itDw] = true;
                nonNum[itDw] = true;
                nonNum[D(code[pc + 1])] = true;
                break;
            }

            case Op.DestructArray:
                // src is iterable object; destination webs [dst .. dst + count) are unpinned so numeric destructuring can unbox!
                nonNum[U(code[pc + 1])] = true;
                break;

            case Op.ToStrPart:
            case Op.StrConcat:
            {
                int start = op == Op.ToStrPart ? code[pc + 3] : code[pc + 2];
                int count = op == Op.ToStrPart ? code[pc + 4] : code[pc + 3];
                for (int i = 0; i < count; i++)
                {
                    int uw = U(start + i), dw = D(start + i);
                    pinned[uw] = true; nonNum[uw] = true;
                    pinned[dw] = true; nonNum[dw] = true;
                }
                int dstW = D(code[pc + 1]);
                pinned[dstW] = true; nonNum[dstW] = true;
                break;
            }

            case Op.ObjectRest:
            {
                int start = code[pc + 3], count = code[pc + 4];
                if (start >= 0)
                {
                    for (int i = 0; i < count; i++)
                    {
                        int uw = U(start + i);
                        pinned[uw] = true; nonNum[uw] = true;
                    }
                }
                nonNum[U(code[pc + 2])] = true;
                int dstW = D(code[pc + 1]);
                pinned[dstW] = true; nonNum[dstW] = true;
                break;
            }

            case Op.PrivateGet:
                nonNum[U(code[pc + 2])] = true;
                nonNum[U(code[pc + 3])] = true;
                break;

            case Op.PrivateSet:
            case Op.PrivateDefine:
                nonNum[U(code[pc + 1])] = true;
                nonNum[U(code[pc + 2])] = true;
                break;

            default:
            {
                // Conservative for rare ops: pin only the specific webs touched by this instruction!
                CollectInstructionUsesDefsExt(code, pc, op,
                    use: r => { if ((uint)r < (uint)t.RegisterCount) { int w = U(r); pinned[w] = true; nonNum[w] = true; } },
                    def: r => { if ((uint)r < (uint)t.RegisterCount) { int w = D(r); pinned[w] = true; nonNum[w] = true; } },
                    inPlaceDef: r => { if ((uint)r < (uint)t.RegisterCount) { int uw = U(r), dw = D(r); pinned[uw] = true; nonNum[uw] = true; pinned[dw] = true; nonNum[dw] = true; } });
                break;
            }
        }
    }

    private static void JoinWeb(RegKind[] kinds, int web, RegKind incoming, bool[] pinned, bool[] nonNum, ref bool changed)
    {
        if (pinned[web] || nonNum[web]) incoming = RegKind.Boxed;
        var cur = kinds[web];
        var next = (RegKind)Math.Max((byte)cur, (byte)incoming);
        if (next != cur) { kinds[web] = next; changed = true; }
    }

    private static void InferInstruction(
        FunctionTemplate t, BytecodeAnalysis a, int[] code, int pc, Op op,
        RegKind[] kinds, bool[] pinned, bool[] nonNum, bool[] numUse, bool[] arithNumUse, bool[] truthyOrNullishTested,
        bool[] bitwiseDefWeb, int[] webDefCount, ref bool changed)
    {
        RegKind KindOfUse(int reg)
        {
            int w = a.UseWeb(pc, reg);
            if (a.TryGetConstInt32Web(w, out _)) return RegKind.Int32;
            if (a.TryGetConstDoubleWeb(w, out _)) return RegKind.Double;
            return kinds[w];
        }

        switch (op)
        {
            case Op.LoadInt:
            case Op.ArgCount:
                JoinWeb(kinds, a.DefWeb(pc, code[pc + 1]), RegKind.Int32, pinned, nonNum, ref changed);
                break;

            case Op.LoadConst:
            {
                var k = t.Constants[code[pc + 2]];
                int dw = a.DefWeb(pc, code[pc + 1]);
                if (k.IsNumber)
                    JoinWeb(kinds, dw, IsExactInt32(k.Num) ? RegKind.Int32 : RegKind.Double, pinned, nonNum, ref changed);
                else
                    JoinWeb(kinds, dw, RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }

            case Op.Mov:
            {
                var ks = KindOfUse(code[pc + 2]);
                if (ks != RegKind.Unknown)
                    JoinWeb(kinds, a.DefWeb(pc, code[pc + 1]), ks, pinned, nonNum, ref changed);
                break;
            }

            case Op.AddI:
            case Op.SubI:
            case Op.Inc:
            case Op.Dec:
            {
                var sk = KindOfUse(code[pc + 2]);
                int dw = a.DefWeb(pc, code[pc + 1]);
                if (sk == RegKind.Int32) JoinWeb(kinds, dw, RegKind.Int32, pinned, nonNum, ref changed);
                else if (sk == RegKind.Double) JoinWeb(kinds, dw, RegKind.Double, pinned, nonNum, ref changed);
                else if (sk == RegKind.Boxed) JoinWeb(kinds, dw, RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }

            case Op.Add:
            case Op.Sub:
            case Op.Mod:
            {
                var ka = KindOfUse(code[pc + 2]);
                var kb = KindOfUse(code[pc + 3]);
                if (ka == RegKind.Unknown || kb == RegKind.Unknown) break;
                int dw = a.DefWeb(pc, code[pc + 1]);
                if (ka == RegKind.Int32 && kb == RegKind.Int32)
                    JoinWeb(kinds, dw, RegKind.Int32, pinned, nonNum, ref changed);
                else if (ka <= RegKind.Double && kb <= RegKind.Double)
                    JoinWeb(kinds, dw, RegKind.Double, pinned, nonNum, ref changed);
                else
                    JoinWeb(kinds, dw, RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }

            case Op.Mul:
            {
                var ka = KindOfUse(code[pc + 2]);
                var kb = KindOfUse(code[pc + 3]);
                if (ka == RegKind.Unknown || kb == RegKind.Unknown) break;
                int dw = a.DefWeb(pc, code[pc + 1]);
                if (ka == RegKind.Int32 && kb == RegKind.Int32)
                {
                    int wa = a.UseWeb(pc, code[pc + 2]), wb = a.UseWeb(pc, code[pc + 3]);
                    bool largeConst = (a.TryGetConstInt32Web(wa, out int ca) && Math.Abs((long)ca) > 32767)
                        || (a.TryGetConstInt32Web(wb, out int cb) && Math.Abs((long)cb) > 32767);
                    bool hashMul = (webDefCount[wa] > 1 && bitwiseDefWeb[wa] && !(a.TryGetConstInt32Web(wb, out int cb2) && Math.Abs((long)cb2) <= 1))
                        || (webDefCount[wb] > 1 && bitwiseDefWeb[wb] && !(a.TryGetConstInt32Web(wa, out int ca2) && Math.Abs((long)ca2) <= 1));
                    JoinWeb(kinds, dw, (largeConst || hashMul) ? RegKind.Double : RegKind.Int32, pinned, nonNum, ref changed);
                }
                else if (ka <= RegKind.Double && kb <= RegKind.Double)
                {
                    JoinWeb(kinds, dw, RegKind.Double, pinned, nonNum, ref changed);
                }
                else
                {
                    JoinWeb(kinds, dw, RegKind.Boxed, pinned, nonNum, ref changed);
                }
                break;
            }

            case Op.Div:
            case Op.Exp:
            {
                var ka = KindOfUse(code[pc + 2]);
                var kb = KindOfUse(code[pc + 3]);
                if (ka == RegKind.Unknown || kb == RegKind.Unknown) break;
                JoinWeb(kinds, a.DefWeb(pc, code[pc + 1]), ka <= RegKind.Double && kb <= RegKind.Double ? RegKind.Double : RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }

            case Op.BitAnd:
            case Op.BitOr:
            case Op.BitXor:
            case Op.Shl:
            case Op.Shr:
            {
                var ka = KindOfUse(code[pc + 2]);
                var kb = KindOfUse(code[pc + 3]);
                if (ka == RegKind.Unknown || kb == RegKind.Unknown) break;
                JoinWeb(kinds, a.DefWeb(pc, code[pc + 1]), ka <= RegKind.Double && kb <= RegKind.Double ? RegKind.Int32 : RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }

            case Op.UShr:
            {
                var ka = KindOfUse(code[pc + 2]);
                var kb = KindOfUse(code[pc + 3]);
                if (ka == RegKind.Unknown || kb == RegKind.Unknown) break;
                int dw = a.DefWeb(pc, code[pc + 1]);
                if (ka <= RegKind.Double && kb <= RegKind.Double)
                {
                    int shiftWeb = a.UseWeb(pc, code[pc + 3]);
                    bool fitsInt32 = a.TryGetConstInt32Web(shiftWeb, out int shift) && (shift & 31) >= 1;
                    JoinWeb(kinds, dw, fitsInt32 ? RegKind.Int32 : RegKind.Double, pinned, nonNum, ref changed);
                }
                else
                {
                    JoinWeb(kinds, dw, RegKind.Boxed, pinned, nonNum, ref changed);
                }
                break;
            }

            case Op.Plus:
                // ECMA-262 §13.5.4: Unary `+` always returns a Number (or throws TypeError on BigInt/Symbol)
                JoinWeb(kinds, a.DefWeb(pc, code[pc + 1]), RegKind.Double, pinned, nonNum, ref changed);
                break;

            case Op.Neg:
            case Op.ToNumeric:
            {
                var sk = KindOfUse(code[pc + 2]);
                if (sk == RegKind.Unknown) break;
                JoinWeb(kinds, a.DefWeb(pc, code[pc + 1]), sk <= RegKind.Double ? RegKind.Double : RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }

            case Op.BitNot:
            {
                var sk = KindOfUse(code[pc + 2]);
                if (sk == RegKind.Unknown) break;
                JoinWeb(kinds, a.DefWeb(pc, code[pc + 1]), sk <= RegKind.Double ? RegKind.Int32 : RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }

            case Op.SetElemK:
            {
                if (code[pc + 1] >= 0)
                {
                    int dw = a.DefWeb(pc, code[pc + 1]);
                    var kv = t.Constants[code[pc + 4]];
                    if (kv.IsNumber)
                        JoinWeb(kinds, dw, IsExactInt32(kv.Num) ? RegKind.Int32 : RegKind.Double, pinned, nonNum, ref changed);
                    else
                        JoinWeb(kinds, dw, RegKind.Boxed, pinned, nonNum, ref changed);
                }
                break;
            }

            case Op.GetProp:
            {
                int dw = a.DefWeb(pc, code[pc + 1]);
                if (!pinned[dw] && !nonNum[dw] && numUse[dw] && !truthyOrNullishTested[dw])
                {
                    var pk = t.Constants[code[pc + 3]];
                    bool isLength = pk.IsString && pk.AsStringUnchecked == "length";
                    JoinWeb(kinds, dw, isLength ? RegKind.Int32 : RegKind.Double, pinned, nonNum, ref changed);
                }
                else
                {
                    JoinWeb(kinds, dw, RegKind.Boxed, pinned, nonNum, ref changed);
                }
                break;
            }

            case Op.GetElem:
            {
                int dw = a.DefWeb(pc, code[pc + 1]);
                bool keyIsBoxed = KindOfUse(code[pc + 3]) == RegKind.Boxed;
                if (!pinned[dw] && !nonNum[dw] && numUse[dw] && !truthyOrNullishTested[dw] && (!keyIsBoxed || arithNumUse[dw]))
                    JoinWeb(kinds, dw, RegKind.Double, pinned, nonNum, ref changed);
                else
                    JoinWeb(kinds, dw, RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }

            case Op.Call:
            case Op.CallMethod:
            case Op.LdEnv:
            case Op.LdEnvChk:
            case Op.GetGlobal:
            case Op.PrivateGet:
            case Op.IterNext:
            {
                int dw = a.DefWeb(pc, code[pc + 1]);
                if (!pinned[dw] && !nonNum[dw] && numUse[dw] && !truthyOrNullishTested[dw])
                    JoinWeb(kinds, dw, RegKind.Double, pinned, nonNum, ref changed);
                else
                    JoinWeb(kinds, dw, RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }

            case Op.DestructArray:
            {
                int dstStart = code[pc + 2], count = code[pc + 3];
                for (int i = 0; i < count; i++)
                {
                    int dw = a.DefWeb(pc, dstStart + i);
                    if (!pinned[dw] && !nonNum[dw] && numUse[dw] && !truthyOrNullishTested[dw])
                        JoinWeb(kinds, dw, RegKind.Double, pinned, nonNum, ref changed);
                    else
                        JoinWeb(kinds, dw, RegKind.Boxed, pinned, nonNum, ref changed);
                }
                break;
            }
        }
    }

    private static void ProveSafeInt32Counters(FunctionTemplate t, BytecodeAnalysis a)
    {
        var code = t.Code;
        var kinds = a.WebKinds;
        int wc = a.WebCount;
        var onlySimpleInc = new bool[wc];
        var maxStep = new int[wc];
        var hasStrictInt32Upper = new bool[wc];   // i < int32Bound (guarantees i <= int.MaxValue - 1 before step)
        var hasMarginUpper = new bool[wc];        // i < C or i <= C with C <= int.MaxValue - 1024

        for (int w = 0; w < wc; w++)
            onlySimpleInc[w] = kinds[w] == RegKind.Int32;

        // Entry parameters could start negative or near int.MaxValue -> not proven non-negative loop counters
        for (int p = 0; p < t.ParamCount; p++)
            onlySimpleInc[a.ParamEntryWeb(p)] = false;

        for (int pc = 0; pc < code.Length;)
        {
            var op = (Op)code[pc];
            int len = OpInfo.Length(code, pc);
            if (!a.Reachable.Contains(pc)) { pc += len; continue; }

            switch (op)
            {
                case Op.LoadInt:
                {
                    int dw = a.DefWeb(pc, code[pc + 1]);
                    int imm = code[pc + 2];
                    if (imm < 0 || imm > int.MaxValue - 1024) onlySimpleInc[dw] = false;
                    break;
                }
                case Op.Inc:
                {
                    int dw = a.DefWeb(pc, code[pc + 1]), sw = a.UseWeb(pc, code[pc + 2]);
                    if (dw != sw) onlySimpleInc[dw] = false;
                    else if (maxStep[dw] < 1) maxStep[dw] = 1;
                    break;
                }
                case Op.AddI:
                {
                    int dw = a.DefWeb(pc, code[pc + 1]), sw = a.UseWeb(pc, code[pc + 2]), imm = code[pc + 3];
                    if (dw != sw || imm <= 0 || imm > 1024) onlySimpleInc[dw] = false;
                    else if (imm > maxStep[dw]) maxStep[dw] = imm;
                    break;
                }
                case Op.LtIJmpFalse:
                case Op.LtIJmpTrue:
                {
                    int uw = a.UseWeb(pc, code[pc + 1]), imm = code[pc + 2];
                    hasStrictInt32Upper[uw] = true;
                    if (imm <= int.MaxValue - 1024) hasMarginUpper[uw] = true;
                    break;
                }
                case Op.LeIJmpFalse:
                case Op.LeIJmpTrue:
                {
                    int uw = a.UseWeb(pc, code[pc + 1]), imm = code[pc + 2];
                    if (imm <= int.MaxValue - 1024) { hasStrictInt32Upper[uw] = true; hasMarginUpper[uw] = true; }
                    break;
                }
                case Op.LtJmpFalse:
                case Op.LtJmpTrue:
                {
                    int uw = a.UseWeb(pc, code[pc + 1]), bw = a.UseWeb(pc, code[pc + 2]);
                    if (kinds[bw] == RegKind.Int32)
                    {
                        hasStrictInt32Upper[uw] = true;
                        if (a.TryGetConstInt32Web(bw, out int cb) && cb <= int.MaxValue - 1024)
                            hasMarginUpper[uw] = true;
                    }
                    break;
                }
                case Op.LeJmpFalse:
                case Op.LeJmpTrue:
                {
                    int uw = a.UseWeb(pc, code[pc + 1]), bw = a.UseWeb(pc, code[pc + 2]);
                    if (a.TryGetConstInt32Web(bw, out int cb) && cb <= int.MaxValue - 1024)
                    {
                        hasStrictInt32Upper[uw] = true;
                        hasMarginUpper[uw] = true;
                    }
                    break;
                }
                default:
                {
                    CollectInstructionUsesDefsExt(code, pc, op,
                        use: static _ => { },
                        def: r => { if ((uint)r < (uint)t.RegisterCount) onlySimpleInc[a.DefWeb(pc, r)] = false; },
                        inPlaceDef: r => { if ((uint)r < (uint)t.RegisterCount) onlySimpleInc[a.DefWeb(pc, r)] = false; });
                    break;
                }
            }
            pc += len;
        }

        for (int w = 0; w < wc; w++)
        {
            if (kinds[w] != RegKind.Int32 || !onlySimpleInc[w]) continue;
            if (hasMarginUpper[w])
            {
                a.WebSafeInt32Counter[w] = true;
                a.WebSafeInt32CounterMargin[w] = true;
            }
            else if (hasStrictInt32Upper[w] && maxStep[w] <= 1)
            {
                a.WebSafeInt32Counter[w] = true;
            }
        }
    }

    /// <summary>
    /// Identifies single-definition <c>Int32</c> expression webs whose value ONLY flows into bitwise truncating
    /// operations (<c>&amp;</c>, <c>|</c>, <c>^</c>, <c>~</c>, <c>&lt;&lt;</c>, <c>&gt;&gt;</c>, <c>&gt;&gt;&gt;</c>),
    /// allowing wrapping 32-bit <c>add</c>/<c>sub</c> (and small-constant <c>mul</c>) with zero overflow checks or deopts.
    /// </summary>
    private static void ProveBitwiseTruncatedWebs(
        FunctionTemplate t, BytecodeAnalysis a,
        int[] webDefCount, bool[] webHasEntryDef, bool[] webHasHandlerDef)
    {
        var code = t.Code;
        var kinds = a.WebKinds;
        int wc = a.WebCount;
        var candidate = new bool[wc];
        var hasAnyUse = new bool[wc];

        for (int w = 0; w < wc; w++)
        {
            // Restrict to single-definition acyclic expression webs so loop-carried accumulators can never exceed 2^53!
            candidate[w] = kinds[w] == RegKind.Int32
                && webDefCount[w] == 1
                && !webHasEntryDef[w]
                && !webHasHandlerDef[w];
        }

        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int pc = 0; pc < code.Length;)
            {
                var op = (Op)code[pc];
                int len = OpInfo.Length(code, pc);
                if (!a.Reachable.Contains(pc)) { pc += len; continue; }

                switch (op)
                {
                    case Op.BitAnd:
                    case Op.BitOr:
                    case Op.BitXor:
                    case Op.Shl:
                    case Op.Shr:
                    case Op.UShr:
                        hasAnyUse[a.UseWeb(pc, code[pc + 2])] = true;
                        hasAnyUse[a.UseWeb(pc, code[pc + 3])] = true;
                        break;

                    case Op.BitNot:
                        hasAnyUse[a.UseWeb(pc, code[pc + 2])] = true;
                        break;

                    case Op.Add:
                    case Op.Sub:
                    {
                        int dw = a.DefWeb(pc, code[pc + 1]);
                        int wa = a.UseWeb(pc, code[pc + 2]);
                        int wb = a.UseWeb(pc, code[pc + 3]);
                        hasAnyUse[wa] = true;
                        hasAnyUse[wb] = true;
                        if (!candidate[dw])
                        {
                            if (candidate[wa]) { candidate[wa] = false; changed = true; }
                            if (candidate[wb]) { candidate[wb] = false; changed = true; }
                        }
                        break;
                    }

                    case Op.Mul:
                    {
                        int dw = a.DefWeb(pc, code[pc + 1]);
                        int wa = a.UseWeb(pc, code[pc + 2]);
                        int wb = a.UseWeb(pc, code[pc + 3]);
                        hasAnyUse[wa] = true;
                        hasAnyUse[wb] = true;
                        bool smallConst = (a.TryGetConstInt32Web(wa, out int ca) && Math.Abs((long)ca) <= 65536)
                            || (a.TryGetConstInt32Web(wb, out int cb) && Math.Abs((long)cb) <= 65536);
                        if (!smallConst && candidate[dw]) { candidate[dw] = false; changed = true; }
                        if (!candidate[dw])
                        {
                            if (candidate[wa]) { candidate[wa] = false; changed = true; }
                            if (candidate[wb]) { candidate[wb] = false; changed = true; }
                        }
                        break;
                    }

                    case Op.AddI:
                    case Op.SubI:
                    case Op.Inc:
                    case Op.Dec:
                    case Op.Mov:
                    {
                        int dw = a.DefWeb(pc, code[pc + 1]);
                        int sw = a.UseWeb(pc, code[pc + 2]);
                        hasAnyUse[sw] = true;
                        if (!candidate[dw] && candidate[sw])
                        {
                            candidate[sw] = false;
                            changed = true;
                        }
                        break;
                    }

                    default:
                    {
                        // Any other use of a web observes full Number value (not modulo 2^32) -> disqualify!
                        CollectInstructionUsesDefsExt(code, pc, op,
                            use: r =>
                            {
                                if ((uint)r < (uint)t.RegisterCount)
                                {
                                    int uw = a.UseWeb(pc, r);
                                    hasAnyUse[uw] = true;
                                    if (candidate[uw]) { candidate[uw] = false; changed = true; }
                                }
                            },
                            def: static _ => { },
                            inPlaceDef: r =>
                            {
                                if ((uint)r < (uint)t.RegisterCount)
                                {
                                    int uw = a.UseWeb(pc, r);
                                    hasAnyUse[uw] = true;
                                    if (candidate[uw]) { candidate[uw] = false; changed = true; }
                                }
                            });
                        break;
                    }
                }
                pc += len;
            }
        }

        for (int w = 0; w < wc; w++)
            a.WebOnlyBitwiseTruncated[w] = candidate[w] && hasAnyUse[w];
    }

    private static void CollectInstructionUsesDefsExt(
        int[] code, int pc, Op op,
        Action<int> use, Action<int> def, Action<int> inPlaceDef)
    {
        switch (op)
        {
            case Op.Nop:
            case Op.Debugger:
            case Op.InitFields:
            case Op.Jmp:
            case Op.RetUndef:
            case Op.RetFieldInit:
            case Op.PushEnv:
            case Op.PopEnv:
            case Op.CopyEnv:
            case Op.ThrowConstAssign:
            case Op.ThrowTypeError:
            case Op.ThrowRefError:
                break;

            case Op.LoadUndef:
            case Op.LoadNull:
            case Op.LoadTrue:
            case Op.LoadFalse:
            case Op.LoadEmpty:
            case Op.LoadInt:
            case Op.LoadConst:
            case Op.LoadThis:
            case Op.LoadNewTarget:
            case Op.LoadCallee:
            case Op.LoadSuperBase:
            case Op.LdEnv:
            case Op.LdEnvChk:
            case Op.GetGlobal:
            case Op.GetGlobalTypeof:
            case Op.NewObject:
            case Op.NewArray:
            case Op.Closure:
            case Op.NewRegExp:
            case Op.GetTemplateObject:
            case Op.CreateArguments:
            case Op.CreateMappedArguments:
            case Op.CreateRestArray:
            case Op.NewPrivateName:
            case Op.ArgCount:
            case Op.LdImport:
            case Op.ImportMeta:
            case Op.ParseJsonConst:
            case Op.NewDisposeStack:
                def(code[pc + 1]);
                break;

            case Op.Mov:
            case Op.Neg:
            case Op.Plus:
            case Op.ToNumeric:
            case Op.Inc:
            case Op.Dec:
            case Op.BitNot:
            case Op.Not:
            case Op.Typeof:
            case Op.ToStringOp:
            case Op.ToPropertyKey:
            case Op.AddI:
            case Op.SubI:
            case Op.AddConst:
            case Op.GetProp:
            case Op.DelProp:
            case Op.ArgLength:
            case Op.GetIterator:
            case Op.GetIteratorObj:
            case Op.GetAsyncIterator:
            case Op.ForInPrepare:
            case Op.CopyDataProps:
                use(code[pc + 2]);
                def(code[pc + 1]);
                break;

            case Op.ArgElem:
                use(code[pc + 2]);
                inPlaceDef(code[pc + 3]);
                def(code[pc + 1]);
                break;

            case Op.Add:
            case Op.Sub:
            case Op.Mul:
            case Op.Div:
            case Op.Mod:
            case Op.Exp:
            case Op.BitAnd:
            case Op.BitOr:
            case Op.BitXor:
            case Op.Shl:
            case Op.Shr:
            case Op.UShr:
            case Op.Lt:
            case Op.Le:
            case Op.Gt:
            case Op.Ge:
            case Op.Eq:
            case Op.Ne:
            case Op.StrictEq:
            case Op.StrictNe:
            case Op.InstanceOf:
            case Op.In:
            case Op.GetElem:
            case Op.DelElem:
            case Op.PrivateGet:
            case Op.PrivateIn:
            case Op.ToPropertyKeyChk:
                use(code[pc + 2]);
                use(code[pc + 3]);
                def(code[pc + 1]);
                break;

            case Op.GetSuper:
                use(code[pc + 2]);
                use(code[pc + 3]);
                use(code[pc + 4]);
                def(code[pc + 1]);
                break;

            case Op.SetSuper:
                use(code[pc + 1]);
                use(code[pc + 2]);
                use(code[pc + 3]);
                use(code[pc + 4]);
                break;

            case Op.StEnv:
            case Op.StEnvChk:
                use(code[pc + 3]);
                break;

            case Op.SetGlobal:
            case Op.InitGlobalLex:
                use(code[pc + 2]);
                break;

            case Op.SetProp:
            case Op.DefinePropK:
            case Op.DefineFieldK:
                use(code[pc + 1]);
                use(code[pc + 3]);
                break;

            case Op.SetElem:
            case Op.DefineProp:
            case Op.DefineAccessor:
            case Op.DefineMethod:
            case Op.PrivateSet:
            case Op.PrivateDefine:
                use(code[pc + 1]);
                use(code[pc + 2]);
                use(code[pc + 3]);
                break;

            case Op.SetProto:
            case Op.ArrayPush:
            case Op.ArraySpread:
            case Op.SetHomeObject:
            case Op.SetFieldInit:
            case Op.PrivateMethod:
            case Op.AddDisposable:
                use(code[pc + 1]);
                use(code[pc + 2]);
                break;

            case Op.ArrayPushHole:
            case Op.CheckTdz:
            case Op.ThrowIfNotObject:
            case Op.IterClose:
            case Op.IterCloseQuiet:
            case Op.Ret:
            case Op.Throw:
            case Op.SuperBind:
            case Op.JmpTrue:
            case Op.JmpFalse:
            case Op.JmpNullish:
            case Op.JmpNotNullish:
            case Op.JmpUndef:
            case Op.JmpNotUndef:
            case Op.LtIJmpFalse:
            case Op.LeIJmpFalse:
            case Op.GtIJmpFalse:
            case Op.GeIJmpFalse:
            case Op.LtIJmpTrue:
            case Op.LeIJmpTrue:
            case Op.GtIJmpTrue:
            case Op.GeIJmpTrue:
            case Op.StrictEqKJmpFalse:
            case Op.StrictNeKJmpFalse:
            case Op.SwitchInt:
                use(code[pc + 1]);
                break;

            case Op.SetElemK:
                use(code[pc + 2]);
                use(code[pc + 3]);
                if (code[pc + 1] >= 0) def(code[pc + 1]);
                break;

            case Op.LtJmpFalse:
            case Op.LeJmpFalse:
            case Op.GtJmpFalse:
            case Op.GeJmpFalse:
            case Op.LtJmpTrue:
            case Op.LeJmpTrue:
            case Op.GtJmpTrue:
            case Op.GeJmpTrue:
            case Op.StrictEqJmpFalse:
            case Op.StrictNeJmpFalse:
                use(code[pc + 1]);
                use(code[pc + 2]);
                break;

            case Op.Call:
            case Op.TailCall:
                use(code[pc + 2]);
                if (code[pc + 3] >= 0) use(code[pc + 3]);
                for (int i = 0; i < code[pc + 5]; i++) use(code[pc + 4] + i);
                def(code[pc + 1]);
                break;

            case Op.CallMethod:
            case Op.TailCallMethod:
                use(code[pc + 2]);
                for (int i = 0; i < code[pc + 6]; i++) use(code[pc + 5] + i);
                def(code[pc + 1]);
                break;

            case Op.CallSpread:
            case Op.CallSpread1:
            case Op.TailCallSpread:
                use(code[pc + 2]);
                if (code[pc + 3] >= 0) use(code[pc + 3]);
                use(code[pc + 4]);
                def(code[pc + 1]);
                break;

            case Op.CallSpread2:
                use(code[pc + 2]);
                if (code[pc + 3] >= 0) use(code[pc + 3]);
                use(code[pc + 4]);
                use(code[pc + 5]);
                def(code[pc + 1]);
                break;

            case Op.New:
                use(code[pc + 2]);
                for (int i = 0; i < code[pc + 4]; i++) use(code[pc + 3] + i);
                def(code[pc + 1]);
                break;

            case Op.NewSpread:
                use(code[pc + 2]);
                use(code[pc + 3]);
                def(code[pc + 1]);
                break;

            case Op.SuperCall:
                for (int i = 0; i < code[pc + 3]; i++) use(code[pc + 2] + i);
                def(code[pc + 1]);
                break;

            case Op.SuperCallSpread:
                use(code[pc + 2]);
                def(code[pc + 1]);
                break;

            case Op.ClassCreate:
                if (code[pc + 4] >= 0) use(code[pc + 4]);
                def(code[pc + 1]);
                def(code[pc + 2]);
                break;

            case Op.Intrinsic:
                for (int i = 0; i < code[pc + 4]; i++) use(code[pc + 3] + i);
                def(code[pc + 1]);
                break;

            case Op.DynamicImport:
                use(code[pc + 2]);
                if (code[pc + 3] >= 0) use(code[pc + 3]);
                def(code[pc + 1]);
                break;

            case Op.IterNext:
            case Op.ForInNext:
            case Op.IterNextOrUndef:
            case Op.IterRest:
                inPlaceDef(code[pc + 2]);
                def(code[pc + 1]);
                break;

            case Op.DestructArray:
                use(code[pc + 1]);
                for (int i = 0; i < code[pc + 3]; i++) def(code[pc + 2] + i);
                break;

            case Op.NewObjectLiteral:
                for (int i = 0; i < code[pc + 5]; i++) use(code[pc + 4] + i);
                def(code[pc + 1]);
                break;

            case Op.ObjectRest:
                use(code[pc + 2]);
                if (code[pc + 3] >= 0)
                    for (int i = 0; i < code[pc + 4]; i++) use(code[pc + 3] + i);
                def(code[pc + 1]);
                break;

            case Op.ToStrPart:
                use(code[pc + 2]);
                for (int i = 0; i < code[pc + 4]; i++) use(code[pc + 3] + i);
                def(code[pc + 1]);
                break;

            case Op.StrConcat:
                for (int i = 0; i < code[pc + 3]; i++) inPlaceDef(code[pc + 2] + i);
                def(code[pc + 1]);
                break;

            case Op.DisposeSync:
                use(code[pc + 1]);
                inPlaceDef(code[pc + 2]);
                inPlaceDef(code[pc + 3]);
                break;

            case Op.DisposeNext:
                use(code[pc + 3]);
                inPlaceDef(code[pc + 1]);
                inPlaceDef(code[pc + 2]);
                break;

            case Op.DisposeMerge:
                use(code[pc + 3]);
                inPlaceDef(code[pc + 1]);
                inPlaceDef(code[pc + 2]);
                break;

            default:
            {
                var opKinds = OpInfo.Operands(op);
                for (int i = 0; i < opKinds.Length; i++)
                {
                    int v = code[pc + 1 + i];
                    if (opKinds[i] == OperandKind.Reg || (opKinds[i] == OperandKind.OptReg && v >= 0))
                        inPlaceDef(v);
                    else if (opKinds[i] == OperandKind.Count && v > 0)
                    {
                        int start = code[pc + i];
                        for (int j = 0; j < v; j++) inPlaceDef(start + j);
                    }
                }
                break;
            }
        }
    }

    private static void CheckFastCallEligibility(FunctionTemplate t, BytecodeAnalysis a, JsJitOptions options, bool[] webHasEntryDef)
    {
        var code = t.Code;
        int wc = a.WebCount;

        // Reject if any non-parameter register's initial `undefined` reaches a read (e.g. uninitialized `var x;`),
        // or if any parameter web is pinned.
        for (int w = 0; w < wc; w++)
        {
            if (webHasEntryDef[w] && a.WebOrigReg[w] >= t.ParamCount) return;
        }
        for (int p = 0; p < t.ParamCount; p++)
        {
            if (a.WebPinnedBoxed[a.ParamEntryWeb(p)]) return;
        }

        var webHasBoolDef = new bool[wc];
        var webHasNumDef = new bool[wc];
        for (int p = 0; p < t.ParamCount; p++)
            webHasNumDef[a.ParamEntryWeb(p)] = true;

        var movEdges = new List<(int DstWeb, int SrcWeb)>();
        var numUses = new List<int>();
        var boolOrCondUses = new List<int>();
        var retWebs = new List<int>();

        bool hasSelfCall = false;
        bool hasMathCall = false;
        var globalSelfRegs = new Dictionary<int, (string Name, int Ic)>();
        var globalMathRegs = new Dictionary<int, int>();
        var mathPropRegs = new Dictionary<int, (int MathReg, string PropName)>();
        var globalWebs = new bool[wc];

        void ClearTrackedReg(int reg)
        {
            globalSelfRegs.Remove(reg);
            globalMathRegs.Remove(reg);
            mathPropRegs.Remove(reg);
        }

        for (int pc = 0; pc < code.Length;)
        {
            var op = (Op)code[pc];
            int len = OpInfo.Length(code, pc);
            if (!a.Reachable.Contains(pc)) { pc += len; continue; }
            if (a.JumpTargets.Contains(pc))
            {
                globalSelfRegs.Clear();
                globalMathRegs.Clear();
                mathPropRegs.Clear();
            }

            switch (op)
            {
                case Op.Nop:
                case Op.Jmp:
                    break;

                case Op.LoadTrue:
                case Op.LoadFalse:
                {
                    int dst = code[pc + 1];
                    webHasBoolDef[a.DefWeb(pc, dst)] = true;
                    ClearTrackedReg(dst);
                    break;
                }

                case Op.LoadInt:
                {
                    int dst = code[pc + 1];
                    webHasNumDef[a.DefWeb(pc, dst)] = true;
                    ClearTrackedReg(dst);
                    break;
                }

                case Op.LoadConst:
                {
                    if (!t.Constants[code[pc + 2]].IsNumber) return;
                    int dst = code[pc + 1];
                    webHasNumDef[a.DefWeb(pc, dst)] = true;
                    ClearTrackedReg(dst);
                    break;
                }

                case Op.Add:
                case Op.Sub:
                case Op.Mul:
                case Op.Div:
                case Op.Mod:
                case Op.Exp:
                case Op.BitAnd:
                case Op.BitOr:
                case Op.BitXor:
                case Op.Shl:
                case Op.Shr:
                case Op.UShr:
                {
                    int dst = code[pc + 1];
                    numUses.Add(a.UseWeb(pc, code[pc + 2]));
                    numUses.Add(a.UseWeb(pc, code[pc + 3]));
                    webHasNumDef[a.DefWeb(pc, dst)] = true;
                    ClearTrackedReg(dst);
                    break;
                }

                case Op.AddI:
                case Op.SubI:
                case Op.Neg:
                case Op.Plus:
                case Op.ToNumeric:
                case Op.Inc:
                case Op.Dec:
                case Op.BitNot:
                {
                    int dst = code[pc + 1];
                    numUses.Add(a.UseWeb(pc, code[pc + 2]));
                    webHasNumDef[a.DefWeb(pc, dst)] = true;
                    ClearTrackedReg(dst);
                    break;
                }

                case Op.LtJmpFalse:
                case Op.LeJmpFalse:
                case Op.GtJmpFalse:
                case Op.GeJmpFalse:
                case Op.LtJmpTrue:
                case Op.LeJmpTrue:
                case Op.GtJmpTrue:
                case Op.GeJmpTrue:
                case Op.StrictEqJmpFalse:
                case Op.StrictNeJmpFalse:
                    numUses.Add(a.UseWeb(pc, code[pc + 1]));
                    numUses.Add(a.UseWeb(pc, code[pc + 2]));
                    break;

                case Op.LtIJmpFalse:
                case Op.LeIJmpFalse:
                case Op.GtIJmpFalse:
                case Op.GeIJmpFalse:
                case Op.LtIJmpTrue:
                case Op.LeIJmpTrue:
                case Op.GtIJmpTrue:
                case Op.GeIJmpTrue:
                case Op.SwitchInt:
                    numUses.Add(a.UseWeb(pc, code[pc + 1]));
                    break;

                case Op.StrictEqKJmpFalse:
                case Op.StrictNeKJmpFalse:
                    if (!t.Constants[code[pc + 2]].IsNumber) return;
                    numUses.Add(a.UseWeb(pc, code[pc + 1]));
                    break;

                case Op.JmpTrue:
                case Op.JmpFalse:
                {
                    int uw = a.UseWeb(pc, code[pc + 1]);
                    if (globalWebs[uw]) return;
                    boolOrCondUses.Add(uw);
                    break;
                }

                case Op.Lt:
                case Op.Le:
                case Op.Gt:
                case Op.Ge:
                case Op.StrictEq:
                case Op.StrictNe:
                {
                    int dst = code[pc + 1];
                    numUses.Add(a.UseWeb(pc, code[pc + 2]));
                    numUses.Add(a.UseWeb(pc, code[pc + 3]));
                    webHasBoolDef[a.DefWeb(pc, dst)] = true;
                    ClearTrackedReg(dst);
                    break;
                }

                case Op.Not:
                {
                    int dst = code[pc + 1];
                    int uw = a.UseWeb(pc, code[pc + 2]);
                    if (globalWebs[uw]) return;
                    boolOrCondUses.Add(uw);
                    webHasBoolDef[a.DefWeb(pc, dst)] = true;
                    ClearTrackedReg(dst);
                    break;
                }

                case Op.Mov:
                {
                    int dst = code[pc + 1], src = code[pc + 2];
                    if (globalSelfRegs.ContainsKey(src) || globalMathRegs.ContainsKey(src) || mathPropRegs.ContainsKey(src)) return;
                    movEdges.Add((a.DefWeb(pc, dst), a.UseWeb(pc, src)));
                    ClearTrackedReg(dst);
                    break;
                }

                case Op.Ret:
                {
                    int r = code[pc + 1];
                    if (globalSelfRegs.ContainsKey(r) || globalMathRegs.ContainsKey(r) || mathPropRegs.ContainsKey(r)) return;
                    retWebs.Add(a.UseWeb(pc, r));
                    break;
                }

                case Op.GetGlobal:
                {
                    int dst = code[pc + 1];
                    string gname = t.Constants[code[pc + 2]].AsStringUnchecked;
                    ClearTrackedReg(dst);
                    globalWebs[a.DefWeb(pc, dst)] = true;
                    if (!string.IsNullOrEmpty(t.Name) && gname == t.Name)
                        globalSelfRegs[dst] = (gname, code[pc + 3]);
                    else if (options.EnableIntrinsics && gname == "Math")
                        globalMathRegs[dst] = code[pc + 3];
                    else
                        return;
                    break;
                }

                case Op.GetProp:
                {
                    int dst = code[pc + 1], objReg = code[pc + 2], propConst = code[pc + 3];
                    if (!options.EnableIntrinsics || !globalMathRegs.ContainsKey(objReg) || !t.Constants[propConst].IsString)
                        return;
                    ClearTrackedReg(dst);
                    globalWebs[a.DefWeb(pc, dst)] = true;
                    mathPropRegs[dst] = (objReg, t.Constants[propConst].AsStringUnchecked);
                    break;
                }

                case Op.Call:
                {
                    int dst = code[pc + 1], fnReg = code[pc + 2], thisReg = code[pc + 3], argStart = code[pc + 4], argc = code[pc + 5];
                    if (thisReg < 0)
                    {
                        if (argc != t.ParamCount || !globalSelfRegs.ContainsKey(fnReg)) return;
                        for (int i = 0; i < argc; i++)
                        {
                            int ar = argStart + i;
                            if (globalSelfRegs.ContainsKey(ar) || globalMathRegs.ContainsKey(ar) || mathPropRegs.ContainsKey(ar)) return;
                            numUses.Add(a.UseWeb(pc, ar));
                        }
                        hasSelfCall = true;
                    }
                    else
                    {
                        if (!options.EnableIntrinsics || argc < 1 || argc > 4
                            || !mathPropRegs.TryGetValue(fnReg, out var mp)
                            || mp.MathReg != thisReg
                            || !globalMathRegs.ContainsKey(thisReg)
                            || OptimizingJitCompiler.TryResolveMathIntrinsic(mp.PropName, argc) == null)
                        {
                            return;
                        }
                        for (int i = 0; i < argc; i++)
                        {
                            int ar = argStart + i;
                            if (globalSelfRegs.ContainsKey(ar) || globalMathRegs.ContainsKey(ar) || mathPropRegs.ContainsKey(ar)) return;
                            numUses.Add(a.UseWeb(pc, ar));
                        }
                        hasMathCall = true;
                    }
                    webHasNumDef[a.DefWeb(pc, dst)] = true;
                    ClearTrackedReg(dst);
                    break;
                }

                case Op.CallMethod:
                {
                    int dst = code[pc + 1], objReg = code[pc + 2], propConst = code[pc + 3], argStart = code[pc + 5], argc = code[pc + 6];
                    if (!options.EnableIntrinsics || argc < 1 || argc > 4 || !globalMathRegs.ContainsKey(objReg)) return;
                    string propName = t.Constants[propConst].AsStringUnchecked;
                    if (OptimizingJitCompiler.TryResolveMathIntrinsic(propName, argc) == null) return;
                    for (int i = 0; i < argc; i++)
                    {
                        int ar = argStart + i;
                        if (globalSelfRegs.ContainsKey(ar) || globalMathRegs.ContainsKey(ar) || mathPropRegs.ContainsKey(ar)) return;
                        numUses.Add(a.UseWeb(pc, ar));
                    }
                    webHasNumDef[a.DefWeb(pc, dst)] = true;
                    ClearTrackedReg(dst);
                    hasMathCall = true;
                    break;
                }

                default:
                    return;
            }
            pc += len;
        }

        // Propagate bool/num defs across Mov edges
        bool prop = true;
        while (prop)
        {
            prop = false;
            for (int i = 0; i < movEdges.Count; i++)
            {
                var (dw, sw) = movEdges[i];
                if (globalWebs[sw]) return;
                if (webHasBoolDef[sw] && !webHasBoolDef[dw]) { webHasBoolDef[dw] = true; prop = true; }
                if (webHasNumDef[sw] && !webHasNumDef[dw]) { webHasNumDef[dw] = true; prop = true; }
            }
        }

        // Reject mixed bool+num webs or bool/global webs used in numeric positions
        bool anyBools = false;
        for (int w = 0; w < wc; w++)
        {
            if (webHasBoolDef[w] && webHasNumDef[w]) return;
            if (globalWebs[w] && (webHasBoolDef[w] || webHasNumDef[w])) return;
            if (webHasBoolDef[w]) anyBools = true;
        }
        for (int i = 0; i < numUses.Count; i++)
        {
            int uw = numUses[i];
            if (webHasBoolDef[uw] || globalWebs[uw]) return;
        }

        bool returnsBool = false;
        bool returnsNum = false;
        for (int i = 0; i < retWebs.Count; i++)
        {
            int rw = retWebs[i];
            if (globalWebs[rw]) return;
            if (webHasBoolDef[rw]) returnsBool = true;
            else returnsNum = true;
        }

        if (returnsBool && (returnsNum || hasSelfCall || hasMathCall || t.ParamCount < 1 || t.ParamCount > 2)) return;
        if (!returnsBool && !returnsNum) return;
        // Non-recursive functions with loops run significantly faster in full Tier 2 (which promotes Int32 loop
        // counters & magic-multiply `%` into GP registers instead of double-only FastCall).
        if (!hasSelfCall && a.LoopHeaders.Count > 0) return;

        var webRead = new bool[wc];
        for (int i = 0; i < numUses.Count; i++) webRead[numUses[i]] = true;
        for (int i = 0; i < boolOrCondUses.Count; i++) webRead[boolOrCondUses[i]] = true;
        for (int i = 0; i < movEdges.Count; i++) webRead[movEdges[i].SrcWeb] = true;
        for (int i = 0; i < retWebs.Count; i++) webRead[retWebs[i]] = true;
        byte usedParamMask = 0;
        for (int p = 0; p < t.ParamCount; p++)
        {
            if (webRead[a.ParamEntryWeb(p)])
                usedParamMask |= (byte)(1 << p);
        }

        a.FastCallEligible = true;
        a.FastCallReturnsBool = returnsBool;
        a.FastCallSelfRecursive = hasSelfCall;
        a.FastCallCanBailout = hasSelfCall || hasMathCall;
        a.FastCallHasBools = anyBools;
        a.FastCallUsedParamMask = usedParamMask;
        a.FastCallWebIsBool = webHasBoolDef;
    }
}
