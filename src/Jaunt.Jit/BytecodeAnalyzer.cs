using System;
using System.Collections.Generic;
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
/// Linear-time static bytecode analysis for Tier 2 Optimizing JIT and Fast-Call specialization.
/// Infers unboxed <see cref="RegKind.Int32"/> and <see cref="RegKind.Double"/> register candidates,
/// proves non-overflowing loop counters, detects OSR loop headers, and checks pure-numeric fast-call eligibility.
/// </summary>
internal sealed class BytecodeAnalysis
{
    public readonly FunctionTemplate Template;
    public readonly RegKind[] RegKinds;
    /// <summary>True for Int32 registers proven to only increment/decrement within int32 bounds (no overflow check needed).</summary>
    public readonly bool[] SafeInt32Counter;
    /// <summary>True if register is defined by a dominating entry-block <c>LoadInt</c>.</summary>
    public readonly bool[] HasConstInt32;
    /// <summary>The compile-time constant int32 value for registers with <see cref="HasConstInt32"/> set.</summary>
    public readonly int[] ConstInt32;
    /// <summary>PC until which <see cref="ConstInt32"/> is guaranteed valid (no write or back-edge past this PC).</summary>
    public readonly int[] ConstInt32ValidUntil;
    /// <summary>PC at which <see cref="ConstInt32"/> was defined.</summary>
    public readonly int[] ConstInt32DefPc;
    /// <summary>True if register is defined by a dominating entry-block numeric <c>LoadConst</c>.</summary>
    public readonly bool[] HasConstDouble;
    public readonly double[] ConstDouble;
    public readonly int[] ConstDoubleValidUntil;
    public readonly int[] ConstDoubleDefPc;

    /// <summary>Returns true if register <paramref name="reg"/> is proven to hold compile-time int32 constant <paramref name="value"/> at <paramref name="pc"/>.</summary>
    public bool TryGetConstInt32At(int pc, int reg, out int value)
    {
        if (HasConstInt32[reg] && pc > ConstInt32DefPc[reg] && pc < ConstInt32ValidUntil[reg])
        {
            value = ConstInt32[reg];
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>Returns true if register <paramref name="reg"/> is proven to hold compile-time double constant <paramref name="value"/> at <paramref name="pc"/>.</summary>
    public bool TryGetConstDoubleAt(int pc, int reg, out double value)
    {
        if (HasConstDouble[reg] && pc > ConstDoubleDefPc[reg] && pc < ConstDoubleValidUntil[reg])
        {
            value = ConstDouble[reg];
            return true;
        }
        value = 0;
        return false;
    }
    /// <summary>Registers that can NEVER be promoted (used in-place by iterators, destructuring, etc.).</summary>
    public readonly bool[] PinnedBoxed;
    /// <summary>Backward-jump target PCs (loop headers eligible for OSR entry).</summary>
    public readonly SortedSet<int> LoopHeaders = new();
    /// <summary>Per-loop-header liveness bitset (which registers are live-in at each OSR loop header).</summary>
    public readonly Dictionary<int, bool[]> LiveAtLoopHeader = new();

    /// <summary>Returns true if register <paramref name="reg"/> may be read before being overwritten starting at loop header <paramref name="loopHeaderPc"/>.</summary>
    public bool IsLiveAtLoopHeader(int loopHeaderPc, int reg) =>
        !LiveAtLoopHeader.TryGetValue(loopHeaderPc, out var live) || live[reg];
    /// <summary>All jump target PCs in the function (for safe fusion checks).</summary>
    public readonly HashSet<int> JumpTargets = new();
    /// <summary>Reachable instruction PCs (excludes unreachable trailing RetUndef emitted by CodeGen).</summary>
    public readonly HashSet<int> Reachable = new();
    /// <summary>True if the function contains any dynamic scope / eval / with / mapped-arguments opcode.</summary>
    public bool HasDynamicScope;
    /// <summary>True if the function contains yield/await.</summary>
    public bool HasCoroutines;
    /// <summary>True if the function contains any TailCall* opcode.</summary>
    public bool HasTailCalls;
    /// <summary>True if the function is eligible for Tier 2 register-promoted compilation.</summary>
    public bool Tier2Eligible;
    /// <summary>Number of promoted Int32/Double registers in Tier 2.</summary>
    public int PromotedCount;
    /// <summary>True if the function is eligible for an unboxed numeric direct fast-call entry (<see cref="JsJitFastD0"/>..D3).</summary>
    public bool FastCallEligible;
    /// <summary>True if the fast-call function returns a boolean predicate (<see cref="JsJitFastB1"/>).</summary>
    public bool FastCallReturnsBool;
    /// <summary>True if the fast-call function calls itself via a global binding (e.g., <c>fib(n - 1)</c>).</summary>
    public bool FastCallSelfRecursive;

    private BytecodeAnalysis(FunctionTemplate t)
    {
        Template = t;
        RegKinds = new RegKind[t.RegisterCount];
        SafeInt32Counter = new bool[t.RegisterCount];
        HasConstInt32 = new bool[t.RegisterCount];
        ConstInt32 = new int[t.RegisterCount];
        ConstInt32ValidUntil = new int[t.RegisterCount];
        ConstInt32DefPc = new int[t.RegisterCount];
        HasConstDouble = new bool[t.RegisterCount];
        ConstDouble = new double[t.RegisterCount];
        ConstDoubleValidUntil = new int[t.RegisterCount];
        ConstDoubleDefPc = new int[t.RegisterCount];
        PinnedBoxed = new bool[t.RegisterCount];
    }

    public static BytecodeAnalysis Analyze(FunctionTemplate t, JsJitOptions options)
    {
        var a = new BytecodeAnalysis(t);
        var code = t.Code;
        int regCount = t.RegisterCount;
        var pinned = a.PinnedBoxed;
        var usedAsObjectOrNonNum = new bool[regCount];
        var usedNumerically = new bool[regCount];
        var hasEnvOps = false;
        var hasNonFastOps = false;
        var hasRetUndef = false;
        var writeCount = new int[regCount];
        var writtenBeforeUse = new bool[regCount];
        var readBeforeWrite = new bool[regCount];

        // ---- Pass 0: Compute reachable instruction PCs (ignores dead trailing RetUndef after Ret)
        ComputeReachable(t, a.Reachable, a.JumpTargets);

        // ---- Pass 1: structural scan (flags, loop headers, pinned registers, use-site kinds)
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

                case Op.PushEnv:
                case Op.PopEnv:
                case Op.CopyEnv:
                case Op.LdEnv:
                case Op.LdEnvChk:
                case Op.StEnv:
                case Op.StEnvChk:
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
                case Op.GetIterator:
                case Op.GetIteratorObj:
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
                case Op.GetProp:
                case Op.SetProp:
                case Op.GetElem:
                case Op.SetElem:
                case Op.SetElemK:
                case Op.LoadThis:
                case Op.LoadNewTarget:
                case Op.LoadCallee:
                case Op.ArgCount:
                case Op.ArgLength:
                case Op.ArgElem:
                case Op.ToStringOp:
                case Op.ToStrPart:
                case Op.StrConcat:
                case Op.AddConst:
                    hasNonFastOps = true;
                    break;
            }

            if (op is Op.PushEnv or Op.PopEnv or Op.CopyEnv or Op.LdEnv or Op.LdEnvChk or Op.StEnv or Op.StEnvChk)
                hasEnvOps = true;

            // Mark pinned registers and record read/write patterns
            MarkPinnedAndUses(t, code, pc, op, pinned, usedAsObjectOrNonNum, usedNumerically, writeCount, writtenBeforeUse, readBeforeWrite, ref hasRetUndef);
            pc += len;
        }

        if (a.HasCoroutines || a.HasDynamicScope || t.Handlers.Length > 0)
        {
            for (int r = 0; r < regCount; r++) a.RegKinds[r] = RegKind.Boxed;
            a.Tier2Eligible = false;
            a.FastCallEligible = false;
            return a;
        }

        // ---- Pass 1.5: Compute dominating entry-block constants valid up to their first overwrite (before inference!)
        FindDominatingConstants(t, a);

        // ---- Pass 2: Seed initial register types
        // Parameters [0..ParamCount): speculate Double if used numerically and never as object/non-numeric
        int initEnd = t.InitUndefEnd < 0 ? regCount : t.InitUndefEnd;
        for (int r = 0; r < regCount; r++)
        {
            if (pinned[r] || usedAsObjectOrNonNum[r])
            {
                a.RegKinds[r] = RegKind.Boxed;
            }
            else if (r < t.ParamCount)
            {
                a.RegKinds[r] = usedNumerically[r] ? RegKind.Double : RegKind.Boxed;
            }
            else if (r < initEnd && readBeforeWrite[r])
            {
                // Hoisted var or missing param read before definite write starts as undefined -> must stay Boxed
                a.RegKinds[r] = RegKind.Boxed;
            }
            else
            {
                a.RegKinds[r] = RegKind.Unknown;
            }
        }

        // ---- Pass 3: Fixed-point forward type inference (up to 6 iterations, converges in 2-3)
        bool changed = true;
        for (int iter = 0; iter < 6 && changed; iter++)
        {
            changed = false;
            for (int pc = 0; pc < code.Length;)
            {
                var op = (Op)code[pc];
                int len = OpInfo.Length(code, pc);
                if (a.Reachable.Contains(pc))
                    InferInstruction(t, a, code, pc, op, a.RegKinds, pinned, usedAsObjectOrNonNum, usedNumerically, ref changed);
                pc += len;
            }
        }

        // Finalize any still-Unknown registers to Boxed
        int promoted = 0;
        for (int r = 0; r < regCount; r++)
        {
            if (a.RegKinds[r] == RegKind.Unknown || pinned[r] || usedAsObjectOrNonNum[r])
                a.RegKinds[r] = RegKind.Boxed;
            else if (a.RegKinds[r] is RegKind.Int32 or RegKind.Double)
                promoted++;
        }
        a.PromotedCount = promoted;
        a.Tier2Eligible = options.EnableTier2 && promoted > 0;

        // ---- Pass 4: Prove non-overflowing Int32 loop counters & compute exact OSR loop-header liveness
        ProveSafeInt32Counters(code, a.RegKinds, a.SafeInt32Counter);
        if (a.Tier2Eligible && a.LoopHeaders.Count > 0)
            ComputeLoopHeaderLiveness(t, a);

        // ---- Pass 5: Check Fast-Call (unboxed numeric direct call / self-recursion / predicate) eligibility
        if (options.EnableFastCalls && !hasNonFastOps && !hasEnvOps && !hasRetUndef
            && t.ParamCount <= 3
            && (t.Flags & (FunctionFlags.NoThisBinding | FunctionFlags.NeedsArgsArray | FunctionFlags.ClassConstructor | FunctionFlags.Generator | FunctionFlags.Async)) == FunctionFlags.NoThisBinding)
        {
            CheckFastCallEligibility(t, a);
        }

        return a;
    }

    private static void ComputeReachable(FunctionTemplate t, HashSet<int> reachable, HashSet<int> jumpTargets)
    {
        var code = t.Code;
        var work = new Stack<int>();
        void Enqueue(int target)
        {
            if (target >= 0 && target < code.Length && reachable.Add(target))
                work.Push(target);
        }
        Enqueue(0);
        foreach (var h in t.Handlers) { jumpTargets.Add(h.Target); Enqueue(h.Target); }

        while (work.Count > 0)
        {
            int pc = work.Pop();
            while (pc < code.Length)
            {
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
                if (op is Op.Jmp or Op.Ret or Op.RetUndef or Op.RetFieldInit or Op.Throw or Op.ThrowTypeError or Op.ThrowRefError or Op.ThrowConstAssign)
                    break;
                pc += len;
                if (pc >= code.Length || !reachable.Add(pc)) break;
            }
        }
    }

    private static void FindDominatingConstants(FunctionTemplate t, BytecodeAnalysis a)
    {
        var code = t.Code;
        int regCount = t.RegisterCount;
        // Step 1: Collect LoadInt / numeric LoadConst in the entry basic block (before first jump target or branch)
        for (int pc = 0; pc < code.Length;)
        {
            if (pc > 0 && a.JumpTargets.Contains(pc)) break;
            var op = (Op)code[pc];
            int len = OpInfo.Length(code, pc);
            if (op == Op.LoadInt)
            {
                int r = code[pc + 1];
                a.HasConstInt32[r] = true;
                a.ConstInt32[r] = code[pc + 2];
                a.ConstInt32DefPc[r] = pc;
                a.ConstInt32ValidUntil[r] = int.MaxValue;
                a.HasConstDouble[r] = false;
            }
            else if (op == Op.LoadConst && t.Constants[code[pc + 2]].IsNumber)
            {
                int r = code[pc + 1];
                double d = t.Constants[code[pc + 2]].Num;
                if (IsExactInt32(d))
                {
                    a.HasConstInt32[r] = true;
                    a.ConstInt32[r] = (int)d;
                    a.ConstInt32DefPc[r] = pc;
                    a.ConstInt32ValidUntil[r] = int.MaxValue;
                }
                a.HasConstDouble[r] = true;
                a.ConstDouble[r] = d;
                a.ConstDoubleDefPc[r] = pc;
                a.ConstDoubleValidUntil[r] = int.MaxValue;
            }
            else
            {
                // Any other write in entry block kills prior entry constant for that reg
                var opKinds = OpInfo.Operands(op);
                if (opKinds.Length > 0 && opKinds[0] == OperandKind.Reg && IsDestFirstOp(op))
                {
                    int r = code[pc + 1];
                    if ((uint)r < (uint)regCount) { a.HasConstInt32[r] = false; a.HasConstDouble[r] = false; }
                }
            }
            if (BaselineJitCompiler.GetJumpTarget(code, pc, op).HasValue || op is Op.SwitchInt or Op.Ret or Op.RetUndef or Op.Throw)
                break;
            pc += len;
        }

        // Step 2: Find earliest overwrite PC for each entry constant after its defPc
        for (int pc = 0; pc < code.Length;)
        {
            var op = (Op)code[pc];
            int len = OpInfo.Length(code, pc);
            if (!a.Reachable.Contains(pc)) { pc += len; continue; }
            void Kill(int r)
            {
                if ((uint)r >= (uint)regCount) return;
                if (a.HasConstInt32[r] && pc > a.ConstInt32DefPc[r] && pc < a.ConstInt32ValidUntil[r])
                    a.ConstInt32ValidUntil[r] = pc;
                if (a.HasConstDouble[r] && pc > a.ConstDoubleDefPc[r] && pc < a.ConstDoubleValidUntil[r])
                    a.ConstDoubleValidUntil[r] = pc;
            }
            if (op == Op.SetElemK) { if (code[pc + 1] >= 0) Kill(code[pc + 1]); }
            else if (op == Op.DestructArray) { for (int i = 0; i < code[pc + 3]; i++) Kill(code[pc + 2] + i); }
            else
            {
                var opKinds = OpInfo.Operands(op);
                if (opKinds.Length > 0 && opKinds[0] == OperandKind.Reg && IsDestFirstOp(op))
                    Kill(code[pc + 1]);
            }
            pc += len;
        }

        // Step 3: If any backward jump from srcPc >= validUntil jumps to targetPc < validUntil,
        // clamp validUntil down to targetPc (so loop bodies that overwrite r never treat r as constant!)
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int pc = 0; pc < code.Length;)
            {
                var op = (Op)code[pc];
                int len = OpInfo.Length(code, pc);
                if (a.Reachable.Contains(pc))
                {
                    int? jt = BaselineJitCompiler.GetJumpTarget(code, pc, op);
                    if (jt.HasValue && jt.Value <= pc)
                    {
                        int target = jt.Value;
                        for (int r = 0; r < regCount; r++)
                        {
                            if (a.HasConstInt32[r] && pc >= a.ConstInt32ValidUntil[r] && target < a.ConstInt32ValidUntil[r])
                            {
                                a.ConstInt32ValidUntil[r] = target;
                                changed = true;
                            }
                            if (a.HasConstDouble[r] && pc >= a.ConstDoubleValidUntil[r] && target < a.ConstDoubleValidUntil[r])
                            {
                                a.ConstDoubleValidUntil[r] = target;
                                changed = true;
                            }
                        }
                    }
                }
                pc += len;
            }
        }
    }

    private static void MarkPinnedAndUses(FunctionTemplate t, int[] code, int pc, Op op, bool[] pinned, bool[] nonNum, bool[] numUse,
        int[] writeCount, bool[] writtenBeforeUse, bool[] readBeforeWrite, ref bool hasRetUndef)
    {
        void R(int reg) { if ((uint)reg < (uint)readBeforeWrite.Length && !writtenBeforeUse[reg]) readBeforeWrite[reg] = true; }
        void W(int reg) { if ((uint)reg < (uint)writeCount.Length) { writeCount[reg]++; writtenBeforeUse[reg] = true; } }

        switch (op)
        {
            case Op.Mov:
                R(code[pc + 2]); W(code[pc + 1]);
                break;
            case Op.LoadInt:
                W(code[pc + 1]);
                break;
            case Op.LoadConst:
                W(code[pc + 1]);
                break;
            case Op.LoadUndef:
            case Op.LoadNull:
            case Op.LoadTrue:
            case Op.LoadFalse:
            case Op.LoadEmpty:
            case Op.LoadThis:
            case Op.LoadNewTarget:
            case Op.LoadCallee:
                W(code[pc + 1]);
                nonNum[code[pc + 1]] = true;
                break;
            case Op.CheckTdz:
                pinned[code[pc + 1]] = true;
                nonNum[code[pc + 1]] = true;
                break;
            case Op.LdEnv:
            case Op.LdEnvChk:
                W(code[pc + 1]);
                break;
            case Op.StEnv:
            case Op.StEnvChk:
                R(code[pc + 3]);
                break;
            case Op.GetGlobal:
            case Op.GetGlobalTypeof:
                W(code[pc + 1]);
                break;
            case Op.SetGlobal:
            case Op.InitGlobalLex:
                R(code[pc + 2]);
                break;
            case Op.GetProp:
                R(code[pc + 2]); nonNum[code[pc + 2]] = true;
                W(code[pc + 1]);
                break;
            case Op.SetProp:
                R(code[pc + 1]); nonNum[code[pc + 1]] = true;
                R(code[pc + 3]);
                break;
            case Op.GetElem:
                R(code[pc + 2]); nonNum[code[pc + 2]] = true;
                R(code[pc + 3]); numUse[code[pc + 3]] = true;
                W(code[pc + 1]);
                // If GetElem feeds directly into JmpTrue/JmpFalse (e.g. `if (a[i])` in sieve), it likely reads booleans/objects -> keep Boxed!
                if (pc + 5 < code.Length && ((Op)code[pc + 5] is Op.JmpTrue or Op.JmpFalse) && code[pc + 6] == code[pc + 1])
                    nonNum[code[pc + 1]] = true;
                break;
            case Op.SetElem:
                R(code[pc + 1]); nonNum[code[pc + 1]] = true;
                R(code[pc + 2]); numUse[code[pc + 2]] = true;
                R(code[pc + 3]);
                break;
            case Op.SetElemK:
                R(code[pc + 2]); nonNum[code[pc + 2]] = true;
                R(code[pc + 3]); numUse[code[pc + 3]] = true;
                if (code[pc + 1] >= 0)
                {
                    W(code[pc + 1]);
                    if (!t.Constants[code[pc + 4]].IsNumber) nonNum[code[pc + 1]] = true;
                }
                break;
            case Op.DefinePropK:
            case Op.DefineFieldK:
                R(code[pc + 1]); nonNum[code[pc + 1]] = true;
                R(code[pc + 3]);
                break;
            case Op.NewObject:
            case Op.NewArray:
            case Op.Closure:
                W(code[pc + 1]);
                nonNum[code[pc + 1]] = true;
                break;
            case Op.NewObjectLiteral:
                W(code[pc + 1]);
                nonNum[code[pc + 1]] = true;
                for (int i = 0; i < code[pc + 5]; i++) R(code[pc + 4] + i);
                break;
            case Op.ArrayPush:
                R(code[pc + 1]); nonNum[code[pc + 1]] = true;
                R(code[pc + 2]);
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
                R(code[pc + 2]); R(code[pc + 3]);
                numUse[code[pc + 2]] = true; numUse[code[pc + 3]] = true;
                W(code[pc + 1]);
                break;
            case Op.AddI:
            case Op.SubI:
                R(code[pc + 2]); numUse[code[pc + 2]] = true;
                W(code[pc + 1]);
                break;
            case Op.AddConst:
                R(code[pc + 2]);
                W(code[pc + 1]); nonNum[code[pc + 1]] = true;
                break;
            case Op.Neg:
            case Op.Plus:
            case Op.ToNumeric:
            case Op.Inc:
            case Op.Dec:
            case Op.BitNot:
                R(code[pc + 2]); numUse[code[pc + 2]] = true;
                W(code[pc + 1]);
                break;
            case Op.Lt:
            case Op.Le:
            case Op.Gt:
            case Op.Ge:
                R(code[pc + 2]); R(code[pc + 3]);
                numUse[code[pc + 2]] = true; numUse[code[pc + 3]] = true;
                W(code[pc + 1]); nonNum[code[pc + 1]] = true;
                break;
            case Op.Eq:
            case Op.Ne:
            case Op.StrictEq:
            case Op.StrictNe:
            case Op.InstanceOf:
            case Op.In:
                R(code[pc + 2]); R(code[pc + 3]);
                W(code[pc + 1]); nonNum[code[pc + 1]] = true;
                break;
            case Op.Not:
            case Op.Typeof:
            case Op.ToStringOp:
            case Op.ToPropertyKey:
                R(code[pc + 2]);
                W(code[pc + 1]); nonNum[code[pc + 1]] = true;
                break;
            case Op.ToPropertyKeyChk:
                R(code[pc + 2]); nonNum[code[pc + 2]] = true;
                R(code[pc + 3]);
                W(code[pc + 1]); nonNum[code[pc + 1]] = true;
                break;
            case Op.LtIJmpFalse:
            case Op.LeIJmpFalse:
            case Op.GtIJmpFalse:
            case Op.GeIJmpFalse:
            case Op.LtIJmpTrue:
            case Op.LeIJmpTrue:
            case Op.GtIJmpTrue:
            case Op.GeIJmpTrue:
                R(code[pc + 1]); numUse[code[pc + 1]] = true;
                break;
            case Op.LtJmpFalse:
            case Op.LeJmpFalse:
            case Op.GtJmpFalse:
            case Op.GeJmpFalse:
            case Op.LtJmpTrue:
            case Op.LeJmpTrue:
            case Op.GtJmpTrue:
            case Op.GeJmpTrue:
                R(code[pc + 1]); R(code[pc + 2]);
                numUse[code[pc + 1]] = true; numUse[code[pc + 2]] = true;
                break;
            case Op.StrictEqJmpFalse:
            case Op.StrictNeJmpFalse:
                R(code[pc + 1]); R(code[pc + 2]);
                break;
            case Op.StrictEqKJmpFalse:
            case Op.StrictNeKJmpFalse:
                R(code[pc + 1]);
                if (!t.Constants[code[pc + 2]].IsNumber) nonNum[code[pc + 1]] = true;
                break;
            case Op.JmpTrue:
            case Op.JmpFalse:
                R(code[pc + 1]);
                break;
            case Op.JmpNullish:
            case Op.JmpNotNullish:
            case Op.JmpUndef:
            case Op.JmpNotUndef:
                R(code[pc + 1]);
                nonNum[code[pc + 1]] = true;
                break;
            case Op.SwitchInt:
                R(code[pc + 1]); numUse[code[pc + 1]] = true;
                break;
            case Op.Ret:
                R(code[pc + 1]);
                break;
            case Op.RetUndef:
            case Op.RetFieldInit:
                hasRetUndef = true;
                break;
            case Op.Call:
                R(code[pc + 2]); nonNum[code[pc + 2]] = true;
                if (code[pc + 3] >= 0) { R(code[pc + 3]); }
                for (int i = 0; i < code[pc + 5]; i++) R(code[pc + 4] + i);
                W(code[pc + 1]);
                break;
            case Op.CallMethod:
                R(code[pc + 2]); nonNum[code[pc + 2]] = true;
                for (int i = 0; i < code[pc + 6]; i++) R(code[pc + 5] + i);
                W(code[pc + 1]);
                break;
            case Op.New:
                R(code[pc + 2]); nonNum[code[pc + 2]] = true;
                for (int i = 0; i < code[pc + 4]; i++) R(code[pc + 3] + i);
                W(code[pc + 1]); nonNum[code[pc + 1]] = true;
                break;
            case Op.IterNext:
                pinned[code[pc + 2]] = true;
                nonNum[code[pc + 2]] = true;
                W(code[pc + 1]);
                break;
            case Op.ForInNext:
                pinned[code[pc + 2]] = true;
                nonNum[code[pc + 2]] = true;
                W(code[pc + 1]); nonNum[code[pc + 1]] = true;
                break;
            case Op.DestructArray:
                R(code[pc + 1]); nonNum[code[pc + 1]] = true;
                for (int i = 0; i < code[pc + 3]; i++)
                {
                    pinned[code[pc + 2] + i] = true;
                    nonNum[code[pc + 2] + i] = true;
                    W(code[pc + 2] + i);
                }
                break;
            case Op.ToStrPart:
            case Op.StrConcat:
            {
                int start = op == Op.ToStrPart ? code[pc + 3] : code[pc + 2];
                int count = op == Op.ToStrPart ? code[pc + 4] : code[pc + 3];
                for (int i = 0; i < count; i++) { pinned[start + i] = true; nonNum[start + i] = true; }
                pinned[code[pc + 1]] = true; nonNum[code[pc + 1]] = true;
                W(code[pc + 1]);
                break;
            }
            case Op.ObjectRest:
            {
                int start = code[pc + 3], count = code[pc + 4];
                if (start >= 0) for (int i = 0; i < count; i++) { pinned[start + i] = true; nonNum[start + i] = true; }
                pinned[code[pc + 1]] = true; nonNum[code[pc + 1]] = true;
                W(code[pc + 1]);
                break;
            }
            case Op.PrivateGet:
                R(code[pc + 2]); nonNum[code[pc + 2]] = true;
                R(code[pc + 3]); nonNum[code[pc + 3]] = true;
                W(code[pc + 1]);
                break;
            case Op.PrivateSet:
            case Op.PrivateDefine:
                R(code[pc + 1]); nonNum[code[pc + 1]] = true;
                R(code[pc + 2]); nonNum[code[pc + 2]] = true;
                R(code[pc + 3]);
                break;
            default:
            {
                // Conservative for any rare op: pin every register operand
                var kinds = OpInfo.Operands(op);
                for (int i = 0; i < kinds.Length; i++)
                {
                    int v = code[pc + 1 + i];
                    if (kinds[i] == OperandKind.Reg || (kinds[i] == OperandKind.OptReg && v >= 0))
                    {
                        if ((uint)v < (uint)pinned.Length)
                        {
                            pinned[v] = true;
                            nonNum[v] = true;
                        }
                    }
                    else if (kinds[i] == OperandKind.Count && v > 0)
                    {
                        int start = code[pc + i];
                        for (int j = 0; j < v && start + j < pinned.Length; j++)
                        {
                            pinned[start + j] = true;
                            nonNum[start + j] = true;
                        }
                    }
                }
                break;
            }
        }
    }

    private static void Join(RegKind[] kinds, int reg, RegKind incoming, bool[] pinned, bool[] nonNum, ref bool changed)
    {
        if (pinned[reg] || nonNum[reg]) incoming = RegKind.Boxed;
        var cur = kinds[reg];
        var next = (RegKind)Math.Max((byte)cur, (byte)incoming);
        if (next != cur) { kinds[reg] = next; changed = true; }
    }

    private static bool IsExactInt32(double d) => (int)d == d && (d != 0.0 || BitConverter.DoubleToInt64Bits(d) == 0);

    private static void InferInstruction(FunctionTemplate t, BytecodeAnalysis a, int[] code, int pc, Op op,
        RegKind[] kinds, bool[] pinned, bool[] nonNum, bool[] numUse, ref bool changed)
    {
        RegKind KindAt(int reg)
        {
            if (a.TryGetConstInt32At(pc, reg, out _)) return RegKind.Int32;
            if (a.TryGetConstDoubleAt(pc, reg, out _)) return RegKind.Double;
            return kinds[reg];
        }

        switch (op)
        {
            case Op.LoadInt:
                Join(kinds, code[pc + 1], RegKind.Int32, pinned, nonNum, ref changed);
                break;
            case Op.LoadConst:
            {
                var k = t.Constants[code[pc + 2]];
                if (k.IsNumber)
                    Join(kinds, code[pc + 1], IsExactInt32(k.Num) ? RegKind.Int32 : RegKind.Double, pinned, nonNum, ref changed);
                else
                    Join(kinds, code[pc + 1], RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }
            case Op.Mov:
            {
                var ks = KindAt(code[pc + 2]);
                if (ks != RegKind.Unknown)
                    Join(kinds, code[pc + 1], ks, pinned, nonNum, ref changed);
                break;
            }
            case Op.AddI:
            case Op.SubI:
            case Op.Inc:
            case Op.Dec:
            {
                var sk = KindAt(code[pc + 2]);
                if (sk == RegKind.Int32) Join(kinds, code[pc + 1], RegKind.Int32, pinned, nonNum, ref changed);
                else if (sk == RegKind.Double) Join(kinds, code[pc + 1], RegKind.Double, pinned, nonNum, ref changed);
                else if (sk == RegKind.Boxed) Join(kinds, code[pc + 1], RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }
            case Op.Add:
            case Op.Sub:
            case Op.Mul:
            case Op.Mod:
            {
                var ka = KindAt(code[pc + 2]);
                var kb = KindAt(code[pc + 3]);
                if (ka == RegKind.Unknown || kb == RegKind.Unknown) break;
                if (ka == RegKind.Int32 && kb == RegKind.Int32)
                    Join(kinds, code[pc + 1], RegKind.Int32, pinned, nonNum, ref changed);
                else if (ka <= RegKind.Double && kb <= RegKind.Double)
                    Join(kinds, code[pc + 1], RegKind.Double, pinned, nonNum, ref changed);
                else
                    Join(kinds, code[pc + 1], RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }
            case Op.Div:
            case Op.Exp:
            {
                var ka = KindAt(code[pc + 2]);
                var kb = KindAt(code[pc + 3]);
                if (ka == RegKind.Unknown || kb == RegKind.Unknown) break;
                Join(kinds, code[pc + 1], ka <= RegKind.Double && kb <= RegKind.Double ? RegKind.Double : RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }
            case Op.BitAnd:
            case Op.BitOr:
            case Op.BitXor:
            case Op.Shl:
            case Op.Shr:
            {
                var ka = KindAt(code[pc + 2]);
                var kb = KindAt(code[pc + 3]);
                if (ka == RegKind.Unknown || kb == RegKind.Unknown) break;
                Join(kinds, code[pc + 1], ka <= RegKind.Double && kb <= RegKind.Double ? RegKind.Int32 : RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }
            case Op.UShr:
            {
                var ka = KindAt(code[pc + 2]);
                var kb = KindAt(code[pc + 3]);
                if (ka == RegKind.Unknown || kb == RegKind.Unknown) break;
                if (ka <= RegKind.Double && kb <= RegKind.Double)
                {
                    // (uint)x >>> k with (k & 31) >= 1 always has top bit 0 -> exact Int32!
                    bool fitsInt32 = a.TryGetConstInt32At(pc, code[pc + 3], out int shift) && (shift & 31) >= 1;
                    Join(kinds, code[pc + 1], fitsInt32 ? RegKind.Int32 : RegKind.Double, pinned, nonNum, ref changed);
                }
                else
                    Join(kinds, code[pc + 1], RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }
            case Op.Neg:
            case Op.Plus:
            case Op.ToNumeric:
            {
                var sk = KindAt(code[pc + 2]);
                if (sk == RegKind.Unknown) break;
                Join(kinds, code[pc + 1], sk <= RegKind.Double ? RegKind.Double : RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }
            case Op.BitNot:
            {
                var sk = KindAt(code[pc + 2]);
                if (sk == RegKind.Unknown) break;
                Join(kinds, code[pc + 1], sk <= RegKind.Double ? RegKind.Int32 : RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }
            // Speculative numeric destinations for property/element/call/env/global reads ONLY when strictly used numerically
            case Op.GetProp:
            case Op.GetElem:
            case Op.Call:
            case Op.CallMethod:
            case Op.LdEnv:
            case Op.LdEnvChk:
            case Op.GetGlobal:
            case Op.PrivateGet:
            case Op.IterNext:
            {
                int dst = code[pc + 1];
                if (!pinned[dst] && !nonNum[dst] && numUse[dst])
                    Join(kinds, dst, RegKind.Double, pinned, nonNum, ref changed);
                else
                    Join(kinds, dst, RegKind.Boxed, pinned, nonNum, ref changed);
                break;
            }
        }
    }

    private static void ComputeLoopHeaderLiveness(FunctionTemplate t, BytecodeAnalysis a)
    {
        var code = t.Code;
        int regCount = t.RegisterCount;
        int words = (regCount + 63) >> 6;

        // Index reachable instructions in order
        var pcs = new List<int>(code.Length / 3 + 4);
        var pcToIdx = new Dictionary<int, int>(code.Length / 3 + 4);
        for (int pc = 0; pc < code.Length;)
        {
            int len = OpInfo.Length(code, pc);
            if (a.Reachable.Contains(pc))
            {
                pcToIdx[pc] = pcs.Count;
                pcs.Add(pc);
            }
            pc += len;
        }

        int n = pcs.Count;
        if (n == 0) return;

        var uses = new ulong[n * words];
        var defs = new ulong[n * words];
        var liveIn = new ulong[n * words];
        var succs = new int[n][];

        void SetBit(ulong[] arr, int idx, int r)
        {
            if ((uint)r < (uint)regCount)
                arr[idx * words + (r >> 6)] |= 1UL << (r & 63);
        }

        for (int i = 0; i < n; i++)
        {
            int pc = pcs[i];
            var op = (Op)code[pc];
            int len = OpInfo.Length(code, pc);

            // Compute uses & defs conservatively for every opcode
            CollectInstructionUsesDefs(code, pc, op, r => SetBit(uses, i, r), r => SetBit(defs, i, r));

            // Compute CFG successors
            var sList = new List<int>(2);
            bool fallsThrough = op is not (Op.Jmp or Op.Ret or Op.RetUndef or Op.RetFieldInit or Op.Throw
                or Op.TailCall or Op.TailCallMethod or Op.TailCallSpread or Op.TailCallEval);
            if (fallsThrough && pcToIdx.TryGetValue(pc + len, out int nextIdx))
                sList.Add(nextIdx);
            int? jt = BaselineJitCompiler.GetJumpTarget(code, pc, op);
            if (jt.HasValue && pcToIdx.TryGetValue(jt.Value, out int jIdx))
                sList.Add(jIdx);
            if (op == Op.SwitchInt)
            {
                int cnt = code[pc + 2];
                for (int k = 0; k < cnt; k++)
                    if (pcToIdx.TryGetValue(code[pc + 3 + k], out int swIdx))
                        sList.Add(swIdx);
            }
            succs[i] = sList.Count == 0 ? Array.Empty<int>() : sList.ToArray();
        }

        // Standard backward liveness fixpoint
        var tmpOut = new ulong[words];
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int i = n - 1; i >= 0; i--)
            {
                Array.Clear(tmpOut);
                var s = succs[i];
                for (int si = 0; si < s.Length; si++)
                {
                    int sOff = s[si] * words;
                    for (int w = 0; w < words; w++) tmpOut[w] |= liveIn[sOff + w];
                }
                int off = i * words;
                for (int w = 0; w < words; w++)
                {
                    ulong nextIn = uses[off + w] | (tmpOut[w] & ~defs[off + w]);
                    if (nextIn != liveIn[off + w])
                    {
                        liveIn[off + w] = nextIn;
                        changed = true;
                    }
                }
            }
        }

        foreach (int lh in a.LoopHeaders)
        {
            if (!pcToIdx.TryGetValue(lh, out int idx)) continue;
            var live = new bool[regCount];
            int off = idx * words;
            for (int r = 0; r < regCount; r++)
                live[r] = (liveIn[off + (r >> 6)] & (1UL << (r & 63))) != 0;
            a.LiveAtLoopHeader[lh] = live;
        }
    }

    private static void CollectInstructionUsesDefs(int[] code, int pc, Op op, Action<int> use, Action<int> def)
    {
        switch (op)
        {
            case Op.Nop:
            case Op.Jmp:
            case Op.RetUndef:
            case Op.RetFieldInit:
            case Op.PushEnv:
            case Op.PopEnv:
            case Op.CopyEnv:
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
            case Op.CreateRestArray:
            case Op.NewPrivateName:
            case Op.ArgCount:
            case Op.ArgLength:
            case Op.LdImport:
            case Op.ImportMeta:
            case Op.Intrinsic:
            case Op.ParseJsonConst:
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
            case Op.ArgElem:
                use(code[pc + 2]);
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
            case Op.PrivateGet:
            case Op.ToPropertyKeyChk:
                use(code[pc + 2]);
                use(code[pc + 3]);
                def(code[pc + 1]);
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
            case Op.PrivateSet:
            case Op.PrivateDefine:
                use(code[pc + 1]);
                use(code[pc + 2]);
                use(code[pc + 3]);
                break;
            case Op.SetElemK:
                use(code[pc + 2]);
                use(code[pc + 3]);
                if (code[pc + 1] >= 0) def(code[pc + 1]);
                break;
            case Op.ArrayPush:
                use(code[pc + 1]);
                use(code[pc + 2]);
                break;
            case Op.CheckTdz:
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
                use(code[pc + 2]);
                if (code[pc + 3] >= 0) use(code[pc + 3]);
                for (int i = 0; i < code[pc + 5]; i++) use(code[pc + 4] + i);
                def(code[pc + 1]);
                break;
            case Op.CallMethod:
                use(code[pc + 2]);
                for (int i = 0; i < code[pc + 6]; i++) use(code[pc + 5] + i);
                def(code[pc + 1]);
                break;
            case Op.New:
                use(code[pc + 2]);
                for (int i = 0; i < code[pc + 4]; i++) use(code[pc + 3] + i);
                def(code[pc + 1]);
                break;
            case Op.SuperCall:
                for (int i = 0; i < code[pc + 3]; i++) use(code[pc + 2] + i);
                def(code[pc + 1]);
                break;
            case Op.IterNext:
            case Op.ForInNext:
                use(code[pc + 2]);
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
            default:
            {
                // Conservative: mark every register operand as used (no false deadness!)
                var opKinds = OpInfo.Operands(op);
                for (int i = 0; i < opKinds.Length; i++)
                {
                    int v = code[pc + 1 + i];
                    if (opKinds[i] == OperandKind.Reg || (opKinds[i] == OperandKind.OptReg && v >= 0))
                        use(v);
                    else if (opKinds[i] == OperandKind.Count && v > 0)
                    {
                        int start = code[pc + i];
                        for (int j = 0; j < v; j++) use(start + j);
                    }
                }
                break;
            }
        }
    }

    private static void ProveSafeInt32Counters(int[] code, RegKind[] kinds, bool[] safe)
    {
        int n = kinds.Length;
        var hasBoundedUpperCheck = new bool[n];
        var onlySimpleInc = new bool[n];
        for (int r = 0; r < n; r++) onlySimpleInc[r] = kinds[r] == RegKind.Int32;

        for (int pc = 0; pc < code.Length;)
        {
            var op = (Op)code[pc];
            int len = OpInfo.Length(code, pc);
            switch (op)
            {
                case Op.LoadInt:
                    if (code[pc + 2] < 0 || code[pc + 2] > int.MaxValue - 1024) onlySimpleInc[code[pc + 1]] = false;
                    break;
                case Op.Inc:
                    if (code[pc + 1] != code[pc + 2]) onlySimpleInc[code[pc + 1]] = false;
                    break;
                case Op.AddI:
                    if (code[pc + 1] != code[pc + 2] || code[pc + 3] <= 0 || code[pc + 3] > 1024) onlySimpleInc[code[pc + 1]] = false;
                    break;
                case Op.LtIJmpFalse:
                case Op.LtIJmpTrue:
                case Op.LeIJmpFalse:
                case Op.LeIJmpTrue:
                    if (code[pc + 2] <= int.MaxValue - 1024) hasBoundedUpperCheck[code[pc + 1]] = true;
                    break;
                case Op.LtJmpFalse:
                case Op.LtJmpTrue:
                case Op.LeJmpFalse:
                case Op.LeJmpTrue:
                    if (kinds[code[pc + 2]] == RegKind.Int32) hasBoundedUpperCheck[code[pc + 1]] = true;
                    break;
                default:
                {
                    var opKinds = OpInfo.Operands(op);
                    if (opKinds.Length > 0 && opKinds[0] == OperandKind.Reg && IsDestFirstOp(op))
                    {
                        int dst = code[pc + 1];
                        if ((uint)dst < (uint)n) onlySimpleInc[dst] = false;
                    }
                    break;
                }
            }
            pc += len;
        }
        for (int r = 0; r < n; r++)
            safe[r] = kinds[r] == RegKind.Int32 && onlySimpleInc[r] && hasBoundedUpperCheck[r];
    }

    private static bool IsDestFirstOp(Op op) => op is not (Op.SetProp or Op.SetElem or Op.StEnv or Op.StEnvChk or Op.SetGlobal
        or Op.InitGlobalLex or Op.CheckTdz or Op.ArrayPush or Op.ArrayPushHole or Op.ArraySpread or Op.DefineProp
        or Op.DefinePropK or Op.DefineFieldK or Op.DefineAccessor or Op.DefineMethod or Op.SetProto or Op.CopyDataProps
        or Op.PrivateSet or Op.PrivateDefine or Op.PrivateMethod or Op.SetHomeObject or Op.SetFieldInit
        or Op.JmpTrue or Op.JmpFalse or Op.JmpNullish or Op.JmpNotNullish or Op.JmpUndef or Op.JmpNotUndef
        or Op.LtJmpFalse or Op.LeJmpFalse or Op.GtJmpFalse or Op.GeJmpFalse
        or Op.LtJmpTrue or Op.LeJmpTrue or Op.GtJmpTrue or Op.GeJmpTrue
        or Op.LtIJmpFalse or Op.LeIJmpFalse or Op.GtIJmpFalse or Op.GeIJmpFalse
        or Op.LtIJmpTrue or Op.LeIJmpTrue or Op.GtIJmpTrue or Op.GeIJmpTrue
        or Op.StrictEqJmpFalse or Op.StrictNeJmpFalse or Op.StrictEqKJmpFalse or Op.StrictNeKJmpFalse
        or Op.SwitchInt or Op.Ret or Op.Throw or Op.SuperBind or Op.IterClose or Op.IterCloseQuiet);

    private static void CheckFastCallEligibility(FunctionTemplate t, BytecodeAnalysis a)
    {
        var code = t.Code;
        // All parameters must be used numerically (not pinned/non-numeric)
        for (int p = 0; p < t.ParamCount; p++)
            if (a.PinnedBoxed[p] || a.RegKinds[p] == RegKind.Boxed) return;

        // Track boolean-producing registers (for 1-arg numeric -> bool predicates like x => x % 3 === 0)
        var boolRegs = new bool[t.RegisterCount];
        bool hasSelfCall = false;
        bool returnsBool = false;
        bool returnsNum = false;
        var globalFnRegs = new Dictionary<int, (string Name, int Ic)>();

        for (int pc = 0; pc < code.Length;)
        {
            var op = (Op)code[pc];
            int len = OpInfo.Length(code, pc);
            if (!a.Reachable.Contains(pc)) { pc += len; continue; }

            switch (op)
            {
                case Op.Nop:
                case Op.LoadInt:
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
                case Op.AddI:
                case Op.SubI:
                case Op.Neg:
                case Op.Plus:
                case Op.ToNumeric:
                case Op.Inc:
                case Op.Dec:
                case Op.BitNot:
                case Op.LtJmpFalse:
                case Op.LeJmpFalse:
                case Op.GtJmpFalse:
                case Op.GeJmpFalse:
                case Op.LtJmpTrue:
                case Op.LeJmpTrue:
                case Op.GtJmpTrue:
                case Op.GeJmpTrue:
                case Op.LtIJmpFalse:
                case Op.LeIJmpFalse:
                case Op.GtIJmpFalse:
                case Op.GeIJmpFalse:
                case Op.LtIJmpTrue:
                case Op.LeIJmpTrue:
                case Op.GtIJmpTrue:
                case Op.GeIJmpTrue:
                case Op.StrictEqJmpFalse:
                case Op.StrictNeJmpFalse:
                case Op.Jmp:
                case Op.SwitchInt:
                    break;

                case Op.StrictEqKJmpFalse:
                case Op.StrictNeKJmpFalse:
                    if (!t.Constants[code[pc + 2]].IsNumber) return;
                    break;

                case Op.LoadConst:
                    if (!t.Constants[code[pc + 2]].IsNumber) return;
                    break;

                case Op.Lt:
                case Op.Le:
                case Op.Gt:
                case Op.Ge:
                case Op.StrictEq:
                case Op.StrictNe:
                    if (t.ParamCount != 1) return;
                    if (boolRegs[code[pc + 2]] || boolRegs[code[pc + 3]]) return;
                    boolRegs[code[pc + 1]] = true;
                    break;

                case Op.Mov:
                    boolRegs[code[pc + 1]] = boolRegs[code[pc + 2]];
                    break;

                case Op.Ret:
                    if (boolRegs[code[pc + 1]]) returnsBool = true;
                    else returnsNum = true;
                    break;

                case Op.GetGlobal:
                {
                    string gname = t.Constants[code[pc + 2]].AsStringUnchecked;
                    if (string.IsNullOrEmpty(t.Name) || gname != t.Name) return;
                    globalFnRegs[code[pc + 1]] = (gname, code[pc + 3]);
                    break;
                }

                case Op.Call:
                {
                    int fnReg = code[pc + 2], thisReg = code[pc + 3], argc = code[pc + 5];
                    if (thisReg >= 0 || argc != t.ParamCount || !globalFnRegs.ContainsKey(fnReg)) return;
                    hasSelfCall = true;
                    break;
                }

                default:
                    return;
            }
            pc += len;
        }

        if (returnsBool && (returnsNum || hasSelfCall || t.ParamCount != 1)) return;
        if (!returnsBool && !returnsNum) return;

        a.FastCallEligible = true;
        a.FastCallReturnsBool = returnsBool;
        a.FastCallSelfRecursive = hasSelfCall;
    }
}
