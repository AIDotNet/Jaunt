using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Jaunt.Compiler;
using Jaunt.Runtime;

namespace Jaunt.Jit;

/// <summary>
/// Tier 2 Optimizing Type-Specialized IL JIT compiler &amp; Direct Unboxed Fast-Call generator.
/// <para>
/// Key optimizations:
/// <list type="bullet">
///   <item>Promotes <see cref="RegKind.Int32"/> registers to CLR <c>int</c> locals (CPU GP registers) and
///         <see cref="RegKind.Double"/> registers to CLR <c>double</c> locals (CPU XMM registers) — eliminating
///         heap register-file loads/stores, tag checks, and <see cref="JsValue.NumberXor"/> encoding inside hot loops.</item>
///   <item>Loop-bound-proven overflow-free <c>int32</c> counters + <c>long</c>-checked overflow/negative-zero guards
///         and native integer <c>%</c> (allowing RyuJIT magic-multiply division for constant divisors).</item>
///   <item>Unboxed dense <see cref="JsArray"/> and <see cref="JsTypedArray"/> element reads/writes directly
///         to/from <c>double</c>/<c>int</c> locals without boxing or XOR.</item>
///   <item>Unboxed inline-cached property loads/stores (<c>GetProp</c>/<c>SetProp</c>) directly to/from unboxed locals.</item>
///   <item>Guarded inlining of <c>Math.*</c> intrinsics (<c>sqrt</c>, <c>abs</c>, <c>floor</c>, <c>ceil</c>,
///         <c>trunc</c>, <c>round</c>, <c>sin</c>, <c>cos</c>, <c>log</c>, <c>exp</c>, <c>pow</c>, <c>imul</c>,
///         <c>min</c>, <c>max</c>, <c>clz32</c>, <c>fround</c>, <c>atan2</c>) and <c>Array.prototype.push</c>.</item>
///   <item>Unboxed numeric direct Fast-Call &amp; direct IL self-recursion (<see cref="JsJitFastD0"/>..D3) for pure
///         numeric / recursive functions (such as <c>fib</c>, <c>evalA</c>, math helpers).</item>
///   <item>Full On-Stack Replacement (OSR) into Tier 2 loops and seamless deoptimization spill back to the interpreter.</item>
/// </list>
/// </para>
/// </summary>
internal static class OptimizingJitCompiler
{
    public static (JsJitEntry Entry, Delegate? FastCall) Compile(FunctionTemplate t, BytecodeAnalysis analysis, JsJitOptions options)
    {
        Delegate? fastCall = null;
        if (analysis.FastCallEligible && options.EnableFastCalls)
        {
            fastCall = CompileFastCall(t, analysis);
        }

        var entry = CompileTier2(t, analysis, options, fastCall);
        return (entry, fastCall);
    }

    // =========================================================================
    // 1. Direct Unboxed Numeric Fast-Call & Self-Recursion Compiler
    // =========================================================================

    private static Delegate CompileFastCall(FunctionTemplate t, BytecodeAnalysis a)
    {
        int pCount = t.ParamCount;
        bool returnsBool = a.FastCallReturnsBool;
        var paramTypes = new Type[pCount + 3];
        paramTypes[0] = typeof(Vm);
        paramTypes[1] = typeof(JsClosure);
        for (int i = 0; i < pCount; i++) paramTypes[2 + i] = typeof(double);
        paramTypes[2 + pCount] = typeof(int); // depthRemaining

        var dm = new DynamicMethod(
            name: "Jaunt_Fast_" + (string.IsNullOrEmpty(t.Name) ? "anon" : t.Name),
            returnType: returnsBool ? typeof(bool) : typeof(double),
            parameterTypes: paramTypes,
            owner: typeof(Vm),
            skipVisibility: true);

        var il = dm.GetILGenerator();
        var code = t.Code;
        int regCount = t.RegisterCount;
        int depthArgIdx = 2 + pCount;

        // Every register gets a double local (reused registers like fib's r2/r3 work cleanly!)
        var dblLocals = new LocalBuilder[regCount];
        var boolLocals = returnsBool ? new LocalBuilder[regCount] : null;
        for (int r = 0; r < regCount; r++)
        {
            dblLocals[r] = il.DeclareLocal(typeof(double));
            if (returnsBool) boolLocals![r] = il.DeclareLocal(typeof(bool));
        }
        var locInt = il.DeclareLocal(typeof(int));
        var locJsVal = il.DeclareLocal(typeof(JsValue));
        var locIc = t.IcCount > 0 ? il.DeclareLocal(typeof(IcEntry).MakeByRefType()) : null;
        var locValRef = t.IcCount > 0 ? il.DeclareLocal(typeof(JsValue).MakeByRefType()) : null;

        // ---- Entry depth & budget tick check (only needed if function loops or recurses!)
        if (a.FastCallSelfRecursive || a.LoopHeaders.Count > 0)
        {
            // if (--depthRemaining <= 0) depthRemaining = vm.JitFastCallRenewDepth(MaxFastCallNativeDepth);
            if (a.FastCallSelfRecursive)
            {
                var lblDepthOk = il.DefineLabel();
                il.Emit(OpCodes.Ldarg, depthArgIdx);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Starg, depthArgIdx);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Bgt_S, lblDepthOk);
                il.Emit(OpCodes.Ldarg_0);
                il.EmitInt(Vm.MaxFastCallNativeDepth);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitFastCallRenewDepth);
                il.Emit(OpCodes.Starg, depthArgIdx);
                il.MarkLabel(lblDepthOk);
            }
            // if (--vm._ticks <= 0) vm.Checkpoint();
            var lblTickOk = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, IlMeta.Vm_Ticks);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, locInt);
            il.Emit(OpCodes.Stfld, IlMeta.Vm_Ticks);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Bgt_S, lblTickOk);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, IlMeta.Vm_Checkpoint);
            il.MarkLabel(lblTickOk);
        }

        // Load parameters into their double locals
        for (int p = 0; p < pCount; p++)
        {
            il.Emit(OpCodes.Ldarg, 2 + p);
            il.Emit(OpCodes.Stloc, dblLocals[p]!);
        }

        // Labels for every reachable instruction PC
        var labels = new Dictionary<int, Label>(code.Length / 3 + 4);
        for (int pc = 0; pc < code.Length; pc += OpInfo.Length(code, pc))
            if (a.Reachable.Contains(pc)) labels[pc] = il.DefineLabel();

        // Track global-self register -> (name, icIdx)
        var globalSelfReg = new Dictionary<int, (string Name, int Ic)>();
        var isBoolReg = new bool[regCount];

        for (int pc = 0; pc < code.Length;)
        {
            int len = OpInfo.Length(code, pc);
            if (!a.Reachable.Contains(pc)) { pc += len; continue; }
            il.MarkLabel(labels[pc]);
            var op = (Op)code[pc];

            switch (op)
            {
                case Op.Nop:
                    break;
                case Op.LoadInt:
                    il.Emit(OpCodes.Ldc_R8, (double)code[pc + 2]);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.LoadConst:
                    il.Emit(OpCodes.Ldc_R8, t.Constants[code[pc + 2]].Num);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.Mov:
                    if (returnsBool && isBoolReg[code[pc + 2]])
                    {
                        il.Emit(OpCodes.Ldloc, boolLocals![code[pc + 2]]);
                        il.Emit(OpCodes.Stloc, boolLocals[code[pc + 1]]);
                        isBoolReg[code[pc + 1]] = true;
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]);
                        il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]);
                        isBoolReg[code[pc + 1]] = false;
                    }
                    break;
                case Op.Lt:
                case Op.Le:
                case Op.Gt:
                case Op.Ge:
                case Op.StrictEq:
                case Op.StrictNe:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]);
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 3]]);
                    switch (op)
                    {
                        case Op.Lt: il.Emit(OpCodes.Clt); break;
                        case Op.Gt: il.Emit(OpCodes.Cgt); break;
                        case Op.Le: il.Emit(OpCodes.Cgt_Un); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); break;
                        case Op.Ge: il.Emit(OpCodes.Clt_Un); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); break;
                        case Op.StrictEq: il.Emit(OpCodes.Ceq); break;
                        case Op.StrictNe: il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); break;
                    }
                    il.Emit(OpCodes.Stloc, boolLocals![code[pc + 1]]);
                    isBoolReg[code[pc + 1]] = true;
                    break;
                case Op.Add:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 3]]!);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.Sub:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 3]]!);
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.Mul:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 3]]!);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.Div:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 3]]!);
                    il.Emit(OpCodes.Div);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.Mod:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 3]]!);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitMod);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.Exp:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 3]]!);
                    il.Emit(OpCodes.Call, IlMeta.MathBuiltins_Pow);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.AddI:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(OpCodes.Ldc_R8, (double)code[pc + 3]);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.SubI:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(OpCodes.Ldc_R8, (double)code[pc + 3]);
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.Inc:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(OpCodes.Ldc_R8, 1.0);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.Dec:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(OpCodes.Ldc_R8, 1.0);
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.Neg:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(OpCodes.Neg);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.Plus:
                case Op.ToNumeric:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.BitNot:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(OpCodes.Call, IlMeta.Operations_DoubleToInt32);
                    il.Emit(OpCodes.Not);
                    il.Emit(OpCodes.Conv_R8);
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;
                case Op.BitAnd:
                case Op.BitOr:
                case Op.BitXor:
                case Op.Shl:
                case Op.Shr:
                case Op.UShr:
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(OpCodes.Call, IlMeta.Operations_DoubleToInt32);
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 3]]!);
                    il.Emit(OpCodes.Call, IlMeta.Operations_DoubleToInt32);
                    switch (op)
                    {
                        case Op.BitAnd: il.Emit(OpCodes.And); il.Emit(OpCodes.Conv_R8); break;
                        case Op.BitOr: il.Emit(OpCodes.Or); il.Emit(OpCodes.Conv_R8); break;
                        case Op.BitXor: il.Emit(OpCodes.Xor); il.Emit(OpCodes.Conv_R8); break;
                        case Op.Shl: il.EmitInt(31); il.Emit(OpCodes.And); il.Emit(OpCodes.Shl); il.Emit(OpCodes.Conv_R8); break;
                        case Op.Shr: il.EmitInt(31); il.Emit(OpCodes.And); il.Emit(OpCodes.Shr); il.Emit(OpCodes.Conv_R8); break;
                        case Op.UShr: il.EmitInt(31); il.Emit(OpCodes.And); il.Emit(OpCodes.Shr_Un); il.Emit(OpCodes.Conv_R_Un); il.Emit(OpCodes.Conv_R8); break;
                    }
                    il.Emit(OpCodes.Stloc, dblLocals[code[pc + 1]]!);
                    break;

                case Op.LtIJmpFalse:
                case Op.LeIJmpFalse:
                case Op.GtIJmpFalse:
                case Op.GeIJmpFalse:
                case Op.LtIJmpTrue:
                case Op.LeIJmpTrue:
                case Op.GtIJmpTrue:
                case Op.GeIJmpTrue:
                {
                    int target = code[pc + 3];
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 1]]!);
                    il.Emit(OpCodes.Ldc_R8, (double)code[pc + 2]);
                    il.Emit(BaselineJitCompiler.BranchOpForFloatCompare(op), lblTake);
                    if (target <= pc)
                    {
                        var lblNext = il.DefineLabel();
                        il.Emit(OpCodes.Br_S, lblNext);
                        il.MarkLabel(lblTake);
                        EmitFastTick(il, locInt);
                        il.Emit(OpCodes.Br, labels[target]);
                        il.MarkLabel(lblNext);
                    }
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
                    int target = code[pc + 3];
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 1]]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(BaselineJitCompiler.BranchOpForFloatCompare(op), lblTake);
                    if (target <= pc)
                    {
                        var lblNext = il.DefineLabel();
                        il.Emit(OpCodes.Br_S, lblNext);
                        il.MarkLabel(lblTake);
                        EmitFastTick(il, locInt);
                        il.Emit(OpCodes.Br, labels[target]);
                        il.MarkLabel(lblNext);
                    }
                    break;
                }

                case Op.StrictEqJmpFalse:
                case Op.StrictNeJmpFalse:
                {
                    int target = code[pc + 3];
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 1]]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 2]]!);
                    il.Emit(op == Op.StrictEqJmpFalse ? OpCodes.Bne_Un : OpCodes.Beq, lblTake);
                    if (target <= pc)
                    {
                        var lblNext = il.DefineLabel();
                        il.Emit(OpCodes.Br_S, lblNext);
                        il.MarkLabel(lblTake);
                        EmitFastTick(il, locInt);
                        il.Emit(OpCodes.Br, labels[target]);
                        il.MarkLabel(lblNext);
                    }
                    break;
                }

                case Op.StrictEqKJmpFalse:
                case Op.StrictNeKJmpFalse:
                {
                    int target = code[pc + 3];
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 1]]!);
                    il.Emit(OpCodes.Ldc_R8, t.Constants[code[pc + 2]].Num);
                    il.Emit(op == Op.StrictEqKJmpFalse ? OpCodes.Bne_Un : OpCodes.Beq, lblTake);
                    if (target <= pc)
                    {
                        var lblNext = il.DefineLabel();
                        il.Emit(OpCodes.Br_S, lblNext);
                        il.MarkLabel(lblTake);
                        EmitFastTick(il, locInt);
                        il.Emit(OpCodes.Br, labels[target]);
                        il.MarkLabel(lblNext);
                    }
                    break;
                }

                case Op.Jmp:
                {
                    int target = code[pc + 1];
                    if (target <= pc) EmitFastTick(il, locInt);
                    il.Emit(OpCodes.Br, labels[target]);
                    break;
                }

                case Op.SwitchInt:
                {
                    int n = code[pc + 2];
                    var swLabels = new Label[n];
                    for (int i = 0; i < n; i++) swLabels[i] = labels[code[pc + 3 + i]];
                    il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 1]]!);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Switch, swLabels);
                    break;
                }

                case Op.GetGlobal:
                    // Remember which global IC slot holds self; verified at the Call site right below!
                    globalSelfReg[code[pc + 1]] = (t.Constants[code[pc + 2]].AsStringUnchecked, code[pc + 3]);
                    break;

                case Op.Call:
                {
                    // Guarded direct self-recursion: verify global still points to `callee` (arg1)!
                    // Deferred IC load keeps base-case leaf returns (e.g. n <= 1 in fib) zero-overhead!
                    int dstReg = code[pc + 1], fnReg = code[pc + 2], argStart = code[pc + 4], argc = code[pc + 5];
                    var (gname, icIdx) = globalSelfReg[fnReg];
                    var lblCheckCell = il.DefineLabel();
                    var lblSlowLookup = il.DefineLabel();
                    var lblDirectSelf = il.DefineLabel();
                    var lblFallbackCall = il.DefineLabel();
                    var lblDone = il.DefineLabel();

                    // ref IcEntry ic = ref callee.Feedback.Ics[icIdx];
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsClosure_Feedback);
                    il.Emit(OpCodes.Ldfld, IlMeta.Feedback_Ics);
                    il.EmitInt(icIdx);
                    il.Emit(OpCodes.Ldelema, typeof(IcEntry));
                    il.Emit(OpCodes.Stloc, locIc!);

                    // Fast global IC check: GlobalProp && Epoch == GlobalVersion
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
                    il.EmitInt(IcKind.GlobalProp);
                    il.Emit(OpCodes.Bne_Un, lblCheckCell);
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, IlMeta.Vm_Realm);
                    il.Emit(OpCodes.Ldfld, IlMeta.Realm_GlobalVersion);
                    il.Emit(OpCodes.Bne_Un, lblSlowLookup);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, IlMeta.Vm_Realm);
                    il.Emit(OpCodes.Ldfld, IlMeta.Realm_GlobalObject);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Dict);
                    il.Emit(OpCodes.Ldfld, IlMeta.PropertyMap_Values);
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
                    il.Emit(OpCodes.Ldelema, typeof(JsValue));
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, locValRef!);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Beq, lblDirectSelf);
                    il.Emit(OpCodes.Ldloc, locValRef!);
                    il.Emit(OpCodes.Ldobj, typeof(JsValue));
                    il.Emit(OpCodes.Stloc, locJsVal);
                    il.Emit(OpCodes.Br, lblFallbackCall);

                    // GlobalCell check
                    il.MarkLabel(lblCheckCell);
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
                    il.EmitInt(IcKind.GlobalCell);
                    il.Emit(OpCodes.Bne_Un, lblSlowLookup);
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Ldfld, IlMeta.Ic_Target);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsGlobalCell);
                    il.Emit(OpCodes.Ldflda, IlMeta.GlobalCell_Value);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, locValRef!);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Beq, lblDirectSelf);
                    il.Emit(OpCodes.Ldloc, locValRef!);
                    il.Emit(OpCodes.Ldobj, typeof(JsValue));
                    il.Emit(OpCodes.Stloc, locJsVal);
                    il.Emit(OpCodes.Br, lblFallbackCall);

                    il.MarkLabel(lblSlowLookup);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldstr, gname);
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitGetGlobalSlow);
                    il.Emit(OpCodes.Stloc, locJsVal);
                    il.Emit(OpCodes.Ldloca, locJsVal);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Bne_Un, lblFallbackCall);

                    // DIRECT NATIVE SELF-RECURSIVE CALL (IL `call` to dm itself -> x64 `call rel32`!)
                    il.MarkLabel(lblDirectSelf);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    for (int i = 0; i < argc; i++) il.Emit(OpCodes.Ldloc, dblLocals[argStart + i]!);
                    il.Emit(OpCodes.Ldarg, depthArgIdx);
                    il.Emit(OpCodes.Call, dm);
                    il.Emit(OpCodes.Stloc, dblLocals[dstReg]!);
                    il.Emit(OpCodes.Br, lblDone);

                    // Monkey-patched global fallback!
                    il.MarkLabel(lblFallbackCall);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldloc, locJsVal);
                    for (int i = 0; i < argc; i++) il.Emit(OpCodes.Ldloc, dblLocals[argStart + i]!);
                    il.Emit(OpCodes.Call, argc switch
                    {
                        0 => IlMeta.Vm_JitCallFallbackD0,
                        1 => IlMeta.Vm_JitCallFallbackD1,
                        2 => IlMeta.Vm_JitCallFallbackD2,
                        _ => IlMeta.Vm_JitCallFallbackD3,
                    });
                    il.Emit(OpCodes.Stloc, dblLocals[dstReg]!);

                    il.MarkLabel(lblDone);
                    break;
                }

                case Op.Ret:
                    if (returnsBool) il.Emit(OpCodes.Ldloc, boolLocals![code[pc + 1]]);
                    else il.Emit(OpCodes.Ldloc, dblLocals[code[pc + 1]]);
                    il.Emit(OpCodes.Ret);
                    break;
            }
            pc += len;
        }

        if (returnsBool) return dm.CreateDelegate<JsJitFastB1>();
        return pCount switch
        {
            0 => dm.CreateDelegate<JsJitFastD0>(),
            1 => dm.CreateDelegate<JsJitFastD1>(),
            2 => dm.CreateDelegate<JsJitFastD2>(),
            _ => dm.CreateDelegate<JsJitFastD3>(),
        };
    }

    private static void EmitFastTick(ILGenerator il, LocalBuilder locInt)
    {
        var lblOk = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_Ticks);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locInt);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Stfld, IlMeta.Vm_Ticks);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Bgt_S, lblOk);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, IlMeta.Vm_Checkpoint);
        il.MarkLabel(lblOk);
    }

    // =========================================================================
    // 2. Tier 2 Register-Promoted Optimizing JIT Compiler
    // =========================================================================

    private static JsJitEntry CompileTier2(FunctionTemplate t, BytecodeAnalysis a, JsJitOptions options, Delegate? fastCall)
    {
        // If we have a pure numeric/boolean FastCall entry and no OSR loop headers, wrap it directly!
        if (fastCall != null && (a.FastCallSelfRecursive || a.LoopHeaders.Count == 0))
            return CompileFastCallEntryWrapper(t, fastCall);

        var dm = new DynamicMethod(
            name: "Jaunt_T2_" + (string.IsNullOrEmpty(t.Name) ? "anon" : t.Name),
            returnType: typeof(JsValue),
            parameterTypes: new[] { typeof(Vm), typeof(Frame) },
            owner: typeof(Vm),
            skipVisibility: true);

        var il = dm.GetILGenerator();
        var code = t.Code;
        int regCount = t.RegisterCount;
        bool isStrict = t.IsStrict;
        var kinds = a.RegKinds;

        // ---- Locals (typed locals eliminate Castclass storms on hot property/array/IC paths!)
        var locR0 = il.DeclareLocal(typeof(JsValue).MakeByRefType());
        var locIcs = t.IcCount > 0 ? il.DeclareLocal(typeof(IcEntry[])) : null;
        var locIc = t.IcCount > 0 ? il.DeclareLocal(typeof(IcEntry).MakeByRefType()) : null;
        var locK = t.Constants.Length > 0 ? il.DeclareLocal(typeof(JsValue[])) : null;
        var locInt = il.DeclareLocal(typeof(int));
        var locInt2 = il.DeclareLocal(typeof(int));
        var locLong = il.DeclareLocal(typeof(long));
        var locDbl = il.DeclareLocal(typeof(double));
        var locDbl2 = il.DeclareLocal(typeof(double));
        var locObj = il.DeclareLocal(typeof(object));
        var locJsObj = il.DeclareLocal(typeof(JsObject));
        var locJsArr = il.DeclareLocal(typeof(JsArray));
        var locArrItems = il.DeclareLocal(typeof(JsValue[]));
        var locClosure = il.DeclareLocal(typeof(JsClosure));
        var locBuiltin = il.DeclareLocal(typeof(JsBuiltin));
        var locJsVal = il.DeclareLocal(typeof(JsValue));
        var locEnv = il.DeclareLocal(typeof(Env));
        var locDeoptPc = il.DeclareLocal(typeof(int));
        var locDeoptReg = il.DeclareLocal(typeof(int));

        // Promoted unboxed CLR locals: Int32 -> int, Double -> double!
        var unboxed = new LocalBuilder?[regCount];
        var promotedRegs = new List<int>();
        for (int r = 0; r < regCount; r++)
        {
            if (kinds[r] == RegKind.Int32) { unboxed[r] = il.DeclareLocal(typeof(int)); promotedRegs.Add(r); }
            else if (kinds[r] == RegKind.Double) { unboxed[r] = il.DeclareLocal(typeof(double)); promotedRegs.Add(r); }
        }

        // Labels for every instruction PC
        var labels = new Dictionary<int, Label>(code.Length / 3 + 4);
        for (int pc = 0; pc < code.Length; pc += OpInfo.Length(code, pc))
            labels[pc] = il.DefineLabel();

        var lblDeopt = il.DefineLabel();
        var lblDeoptWithVal = il.DefineLabel();
        var lblDeoptNoSpill = il.DefineLabel();

        // ---- Prologue: r0, ics, k
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldfld, IlMeta.Frame_Regs);
        il.Emit(OpCodes.Call, IlMeta.MemoryMarshal_GetJsValueArrayRef);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldfld, IlMeta.Frame_Base);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AddJsValue);
        il.Emit(OpCodes.Stloc, locR0);

        if (locIcs != null)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, IlMeta.Frame_Feedback);
            il.Emit(OpCodes.Ldfld, IlMeta.Feedback_Ics);
            il.Emit(OpCodes.Stloc, locIcs);
        }
        if (locK != null)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, IlMeta.Frame_Feedback);
            il.Emit(OpCodes.Ldfld, IlMeta.Feedback_Constants);
            il.Emit(OpCodes.Stloc, locK);
        }

        // ---- OSR entry check (f.Pc != 0): per-loop-header live-only unboxing eliminates false dead-register deopts!
        if (a.LoopHeaders.Count > 0)
        {
            var lblNormalEntry = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, IlMeta.Frame_Pc);
            il.Emit(OpCodes.Brfalse, lblNormalEntry);

            var osrLabels = new Dictionary<int, Label>(a.LoopHeaders.Count);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, IlMeta.Frame_Pc);
            il.Emit(OpCodes.Stloc, locInt);
            foreach (int lh in a.LoopHeaders)
            {
                var lOsr = il.DefineLabel();
                osrLabels[lh] = lOsr;
                il.Emit(OpCodes.Ldloc, locInt);
                il.EmitInt(lh);
                il.Emit(OpCodes.Beq, lOsr);
            }
            il.Emit(OpCodes.Br, lblDeoptNoSpill);

            foreach (int lh in a.LoopHeaders)
            {
                il.MarkLabel(osrLabels[lh]);
                // Only unbox promoted registers that are actually live at this loop header!
                foreach (int r in promotedRegs)
                {
                    if (!a.IsLiveAtLoopHeader(lh, r)) continue;
                    if (kinds[r] == RegKind.Int32)
                        EmitUnboxInt32Guard(il, locR0, r, unboxed[r]!, locDbl, locInt, lblDeoptNoSpill);
                    else
                        EmitUnboxDoubleGuard(il, locR0, r, unboxed[r]!, lblDeoptNoSpill);
                }
                il.Emit(OpCodes.Br, labels[lh]);
            }

            il.MarkLabel(lblNormalEntry);
        }

        // ---- Normal entry (f.Pc == 0): unbox promoted parameters from r0[0..ParamCount)
        for (int p = 0; p < t.ParamCount; p++)
        {
            if (kinds[p] == RegKind.Int32)
                EmitUnboxInt32Guard(il, locR0, p, unboxed[p]!, locDbl, locInt, lblDeoptNoSpill);
            else if (kinds[p] == RegKind.Double)
                EmitUnboxDoubleGuard(il, locR0, p, unboxed[p]!, lblDeoptNoSpill);
        }

        // ---- Helper lambdas for emitting reads/writes of any register kind (with entry-block constant propagation!)
        bool IsInt32At(int atPc, int reg, out int constVal, out bool isConst)
        {
            if (a.TryGetConstInt32At(atPc, reg, out constVal)) { isConst = true; return true; }
            if (kinds[reg] == RegKind.Int32) { constVal = 0; isConst = false; return true; }
            constVal = 0; isConst = false; return false;
        }

        bool IsNumericAt(int atPc, int reg) =>
            kinds[reg] <= RegKind.Double || a.TryGetConstInt32At(atPc, reg, out _) || a.TryGetConstDoubleAt(atPc, reg, out _);

        void EmitLoadAsDouble(int reg)
        {
            if (kinds[reg] == RegKind.Double) il.Emit(OpCodes.Ldloc, unboxed[reg]!);
            else if (kinds[reg] == RegKind.Int32) { il.Emit(OpCodes.Ldloc, unboxed[reg]!); il.Emit(OpCodes.Conv_R8); }
            else { il.EmitRegAddr(locR0, reg); il.EmitLoadNumberFromAddr(); }
        }

        void EmitLoadAsDoubleAt(int atPc, int reg)
        {
            if (a.TryGetConstDoubleAt(atPc, reg, out double dv)) il.Emit(OpCodes.Ldc_R8, dv);
            else if (a.TryGetConstInt32At(atPc, reg, out int cv)) il.Emit(OpCodes.Ldc_R8, (double)cv);
            else EmitLoadAsDouble(reg);
        }

        void EmitLoadAsInt32(int reg)
        {
            if (kinds[reg] == RegKind.Int32) il.Emit(OpCodes.Ldloc, unboxed[reg]!);
            else if (kinds[reg] == RegKind.Double) { il.Emit(OpCodes.Ldloc, unboxed[reg]!); il.Emit(OpCodes.Call, IlMeta.Operations_DoubleToInt32); }
            else { il.EmitRegAddr(locR0, reg); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Call, IlMeta.Operations_NumberBitsToInt32); }
        }

        void EmitLoadAsInt32At(int atPc, int reg)
        {
            if (a.TryGetConstInt32At(atPc, reg, out int cv)) il.EmitInt(cv);
            else EmitLoadAsInt32(reg);
        }

        void EmitDeoptAt(int deoptPc)
        {
            il.EmitInt(deoptPc);
            il.Emit(OpCodes.Stloc, locDeoptPc);
            il.Emit(OpCodes.Br, lblDeopt);
        }

        void EmitDeoptWithVal(int nextPc, int dstReg)
        {
            il.EmitInt(nextPc);
            il.Emit(OpCodes.Stloc, locDeoptPc);
            il.EmitInt(dstReg);
            il.Emit(OpCodes.Stloc, locDeoptReg);
            il.Emit(OpCodes.Br, lblDeoptWithVal);
        }

        bool IsImmediateRetOf(int pc, int len, int dstReg)
        {
            int nextPc = pc + len;
            return nextPc < code.Length && !a.JumpTargets.Contains(nextPc)
                && (Op)code[nextPc] == Op.Ret && code[nextPc + 1] == dstReg;
        }

        void MaterializeRegToMemory(int reg)
        {
            if (kinds[reg] == RegKind.Int32)
            {
                il.EmitRegAddr(locR0, reg);
                il.Emit(OpCodes.Ldloc, unboxed[reg]!);
                il.Emit(OpCodes.Conv_R8);
                il.EmitStoreNumberToAddr();
            }
            else if (kinds[reg] == RegKind.Double)
            {
                il.EmitRegAddr(locR0, reg);
                il.Emit(OpCodes.Ldloc, unboxed[reg]!);
                il.EmitStoreNumberToAddr();
            }
        }

        void EmitStoreBoxedResultIntoDst(int pc, int dstReg, LocalBuilder srcValLocal)
        {
            int len = OpInfo.Length(code, pc);
            if (IsImmediateRetOf(pc, len, dstReg))
            {
                il.Emit(OpCodes.Ldloc, srcValLocal);
                il.Emit(OpCodes.Ret);
                return;
            }
            if (kinds[dstReg] == RegKind.Boxed)
            {
                il.EmitRegAddr(locR0, dstReg);
                il.Emit(OpCodes.Ldloca, srcValLocal);
                il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
            }
            else if (kinds[dstReg] == RegKind.Double)
            {
                var lblOk = il.DefineLabel();
                il.Emit(OpCodes.Ldloca, srcValLocal);
                il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                il.Emit(OpCodes.Ldc_I8, 15L);
                il.Emit(OpCodes.Bgt_Un, lblOk);
                if (!ReferenceEquals(srcValLocal, locJsVal)) { il.Emit(OpCodes.Ldloc, srcValLocal); il.Emit(OpCodes.Stloc, locJsVal); }
                EmitDeoptWithVal(pc + len, dstReg);
                il.MarkLabel(lblOk);
                il.Emit(OpCodes.Ldloca, srcValLocal);
                il.EmitLoadNumberFromAddr();
                il.Emit(OpCodes.Stloc, unboxed[dstReg]!);
            }
            else // Int32
            {
                var lblFail = il.DefineLabel();
                var lblOk = il.DefineLabel();
                il.Emit(OpCodes.Ldloca, srcValLocal);
                il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                il.Emit(OpCodes.Ldc_I8, 15L);
                il.Emit(OpCodes.Ble_Un, lblFail);
                il.Emit(OpCodes.Ldloca, srcValLocal);
                il.EmitLoadNumberFromAddr();
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, locDbl);
                il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, locInt);
                il.Emit(OpCodes.Conv_R8);
                il.Emit(OpCodes.Ldloc, locDbl);
                il.Emit(OpCodes.Bne_Un, lblFail);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Brtrue_S, lblOk);
                il.Emit(OpCodes.Ldloc, locDbl);
                il.Emit(OpCodes.Call, IlMeta.BitConverter_DoubleToInt64Bits);
                il.Emit(OpCodes.Brfalse_S, lblOk);
                il.MarkLabel(lblFail);
                if (!ReferenceEquals(srcValLocal, locJsVal)) { il.Emit(OpCodes.Ldloc, srcValLocal); il.Emit(OpCodes.Stloc, locJsVal); }
                EmitDeoptWithVal(pc + len, dstReg);
                il.MarkLabel(lblOk);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Stloc, unboxed[dstReg]!);
            }
        }

        // Track known property name loaded into a register via GetProp within the same basic block
        // so `GetProp fnReg, objReg, k(min/sqrt/charCodeAt/push)` + `Call dst, fnReg, objReg, ...` inlines intrinsics!
        var regKnownPropName = new string?[regCount];

        // ---- Main instruction emission loop
        for (int pc = 0; pc < code.Length;)
        {
            il.MarkLabel(labels[pc]);
            if (a.JumpTargets.Contains(pc)) Array.Clear(regKnownPropName);
            var op = (Op)code[pc];
            int len = OpInfo.Length(code, pc);

            // Invalidate tracked prop name for any register written by this instruction (GetProp re-sets it below)
            if (op != Op.GetProp)
            {
                if (op == Op.SetElemK) { int d = code[pc + 1]; if ((uint)d < (uint)regCount) regKnownPropName[d] = null; }
                else if (op == Op.DestructArray) { int s = code[pc + 2], cnt = code[pc + 3]; for (int i = 0; i < cnt && s + i < regCount; i++) regKnownPropName[s + i] = null; }
                else
                {
                    var opK = OpInfo.Operands(op);
                    if (opK.Length > 0 && opK[0] == OperandKind.Reg)
                    {
                        int d = code[pc + 1];
                        if ((uint)d < (uint)regCount) regKnownPropName[d] = null;
                    }
                }
            }

            switch (op)
            {
                case Op.Nop:
                    break;

                case Op.LoadInt:
                {
                    int dst = code[pc + 1], imm = code[pc + 2];
                    if (kinds[dst] == RegKind.Int32) { il.EmitInt(imm); il.Emit(OpCodes.Stloc, unboxed[dst]!); }
                    else if (kinds[dst] == RegKind.Double) { il.Emit(OpCodes.Ldc_R8, (double)imm); il.Emit(OpCodes.Stloc, unboxed[dst]!); }
                    else { il.EmitRegAddr(locR0, dst); il.Emit(OpCodes.Ldc_R8, (double)imm); il.EmitStoreNumberToAddr(); }
                    break;
                }

                case Op.LoadConst:
                {
                    int dst = code[pc + 1], kIdx = code[pc + 2];
                    if (kinds[dst] == RegKind.Int32) { il.EmitInt((int)t.Constants[kIdx].Num); il.Emit(OpCodes.Stloc, unboxed[dst]!); }
                    else if (kinds[dst] == RegKind.Double) { il.Emit(OpCodes.Ldc_R8, t.Constants[kIdx].Num); il.Emit(OpCodes.Stloc, unboxed[dst]!); }
                    else { il.EmitRegAddr(locR0, dst); il.EmitConstAddr(locK!, kIdx); il.Emit(OpCodes.Call, IlMeta.JsValue_Store); }
                    break;
                }

                case Op.Mov:
                {
                    int dst = code[pc + 1], src = code[pc + 2];
                    var kd = kinds[dst];
                    if (kd == RegKind.Int32 && IsInt32At(pc, src, out int cv, out bool isConst))
                    {
                        if (isConst) il.EmitInt(cv); else il.Emit(OpCodes.Ldloc, unboxed[src]!);
                        il.Emit(OpCodes.Stloc, unboxed[dst]!);
                    }
                    else if (kd == RegKind.Double && IsNumericAt(pc, src))
                    {
                        EmitLoadAsDoubleAt(pc, src);
                        il.Emit(OpCodes.Stloc, unboxed[dst]!);
                    }
                    else if (kd == RegKind.Boxed && IsNumericAt(pc, src))
                    {
                        il.EmitRegAddr(locR0, dst);
                        EmitLoadAsDoubleAt(pc, src);
                        il.EmitStoreNumberToAddr();
                    }
                    else if (kd == RegKind.Boxed && kinds[src] == RegKind.Boxed)
                    {
                        il.EmitRegAddr(locR0, dst);
                        il.EmitRegAddr(locR0, src);
                        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                    }
                    else
                    {
                        // Boxed -> unboxed (guard)
                        il.EmitRegAddr(locR0, src);
                        il.Emit(OpCodes.Ldobj, typeof(JsValue));
                        il.Emit(OpCodes.Stloc, locJsVal);
                        EmitStoreBoxedResultIntoDst(pc, dst, locJsVal);
                    }
                    break;
                }

                case Op.LoadUndef:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Initobj, typeof(JsValue));
                    break;
                case Op.LoadNull:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Call, IlMeta.JsValue_GetNull);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;
                case Op.LoadTrue:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Call, IlMeta.JsValue_GetTrue);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;
                case Op.LoadFalse:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Call, IlMeta.JsValue_GetFalse);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;
                case Op.LoadEmpty:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Call, IlMeta.JsValue_GetEmpty);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;
                case Op.LoadThis:
                {
                    var lblNotEmpty = il.DefineLabel();
                    var lblThrow = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, IlMeta.Frame_This);
                    il.Emit(OpCodes.Stloc, locJsVal);
                    il.Emit(OpCodes.Ldloca, locJsVal);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
                    il.Emit(OpCodes.Bne_Un, lblNotEmpty);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, IlMeta.Frame_ThisBox);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, locObj);
                    il.Emit(OpCodes.Brfalse, lblThrow);
                    il.Emit(OpCodes.Ldloc, locObj);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsThisBox);
                    il.Emit(OpCodes.Ldfld, IlMeta.ThisBox_Value);
                    il.Emit(OpCodes.Stloc, locJsVal);
                    il.Emit(OpCodes.Ldloca, locJsVal);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
                    il.Emit(OpCodes.Beq, lblThrow);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldloc, locJsVal);
                    il.Emit(OpCodes.Stfld, IlMeta.Frame_This);
                    il.Emit(OpCodes.Br, lblNotEmpty);
                    il.MarkLabel(lblThrow);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitThrowThisTdz);
                    il.MarkLabel(lblNotEmpty);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldloc, locJsVal);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;
                }

                // -------------------------------------------------- UNBOXED ARITHMETIC (THE HOT CORE!)
                case Op.Inc:
                case Op.Dec:
                {
                    int dst = code[pc + 1], src = code[pc + 2];
                    bool isInc = op == Op.Inc;
                    if (kinds[dst] == RegKind.Int32 && kinds[src] == RegKind.Int32)
                    {
                        if (isInc && a.SafeInt32Counter[dst] && dst == src)
                        {
                            // Proven non-overflowing loop counter: single native `inc` / `add eax, 1`!
                            il.Emit(OpCodes.Ldloc, unboxed[src]!);
                            il.Emit(OpCodes.Ldc_I4_1);
                            il.Emit(OpCodes.Add);
                            il.Emit(OpCodes.Stloc, unboxed[dst]!);
                        }
                        else
                        {
                            // Overflow-checked int32 inc/dec
                            var lblOk = il.DefineLabel();
                            il.Emit(OpCodes.Ldloc, unboxed[src]!);
                            il.Emit(OpCodes.Ldc_I4, isInc ? int.MaxValue : int.MinValue);
                            il.Emit(OpCodes.Bne_Un_S, lblOk);
                            EmitDeoptAt(pc);
                            il.MarkLabel(lblOk);
                            il.Emit(OpCodes.Ldloc, unboxed[src]!);
                            il.Emit(OpCodes.Ldc_I4_1);
                            il.Emit(isInc ? OpCodes.Add : OpCodes.Sub);
                            il.Emit(OpCodes.Stloc, unboxed[dst]!);
                        }
                    }
                    else if (kinds[dst] == RegKind.Double && kinds[src] is RegKind.Int32 or RegKind.Double)
                    {
                        EmitLoadAsDouble(src);
                        il.Emit(OpCodes.Ldc_R8, 1.0);
                        il.Emit(isInc ? OpCodes.Add : OpCodes.Sub);
                        il.Emit(OpCodes.Stloc, unboxed[dst]!);
                    }
                    else
                    {
                        MaterializeRegToMemory(src);
                        EmitBoxedUnary(il, pc, dst, src, locR0, isInc ? static g => { g.Emit(OpCodes.Ldc_R8, 1.0); g.Emit(OpCodes.Add); } : static g => { g.Emit(OpCodes.Ldc_R8, 1.0); g.Emit(OpCodes.Sub); }, isInc ? IlMeta.Vm_JitIncSlow : IlMeta.Vm_JitDecSlow);
                    }
                    break;
                }

                case Op.AddI:
                case Op.SubI:
                {
                    int dst = code[pc + 1], src = code[pc + 2], imm = code[pc + 3];
                    bool isAdd = op == Op.AddI;
                    if (kinds[dst] == RegKind.Int32 && kinds[src] == RegKind.Int32)
                    {
                        if (isAdd && a.SafeInt32Counter[dst] && dst == src)
                        {
                            il.Emit(OpCodes.Ldloc, unboxed[src]!);
                            il.EmitInt(imm);
                            il.Emit(OpCodes.Add);
                            il.Emit(OpCodes.Stloc, unboxed[dst]!);
                        }
                        else
                        {
                            var lblOk = il.DefineLabel();
                            il.Emit(OpCodes.Ldloc, unboxed[src]!);
                            il.Emit(OpCodes.Conv_I8);
                            il.Emit(OpCodes.Ldc_I8, (long)imm);
                            il.Emit(isAdd ? OpCodes.Add : OpCodes.Sub);
                            il.Emit(OpCodes.Stloc, locLong);
                            il.Emit(OpCodes.Ldloc, locLong);
                            il.Emit(OpCodes.Conv_I4);
                            il.Emit(OpCodes.Conv_I8);
                            il.Emit(OpCodes.Ldloc, locLong);
                            il.Emit(OpCodes.Beq_S, lblOk);
                            EmitDeoptAt(pc);
                            il.MarkLabel(lblOk);
                            il.Emit(OpCodes.Ldloc, locLong);
                            il.Emit(OpCodes.Conv_I4);
                            il.Emit(OpCodes.Stloc, unboxed[dst]!);
                        }
                    }
                    else if (kinds[dst] == RegKind.Double && kinds[src] is RegKind.Int32 or RegKind.Double)
                    {
                        EmitLoadAsDouble(src);
                        il.Emit(OpCodes.Ldc_R8, (double)imm);
                        il.Emit(isAdd ? OpCodes.Add : OpCodes.Sub);
                        il.Emit(OpCodes.Stloc, unboxed[dst]!);
                    }
                    else
                    {
                        MaterializeRegToMemory(src);
                        EmitBoxedImmArith(il, pc, op, dst, src, imm, locR0);
                    }
                    break;
                }

                case Op.Add:
                case Op.Sub:
                case Op.Mul:
                {
                    int dst = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    if (kinds[dst] == RegKind.Int32
                        && IsInt32At(pc, ra, out int caVal, out bool raConst)
                        && IsInt32At(pc, rb, out int cbVal, out bool rbConst))
                    {
                        var lblOk = il.DefineLabel();
                        if (raConst) il.Emit(OpCodes.Ldc_I8, (long)caVal);
                        else { il.Emit(OpCodes.Ldloc, unboxed[ra]!); il.Emit(OpCodes.Conv_I8); }
                        if (rbConst) il.Emit(OpCodes.Ldc_I8, (long)cbVal);
                        else { il.Emit(OpCodes.Ldloc, unboxed[rb]!); il.Emit(OpCodes.Conv_I8); }
                        il.Emit(op == Op.Add ? OpCodes.Add : op == Op.Sub ? OpCodes.Sub : OpCodes.Mul);
                        il.Emit(OpCodes.Stloc, locLong);
                        il.Emit(OpCodes.Ldloc, locLong);
                        il.Emit(OpCodes.Conv_I4);
                        il.Emit(OpCodes.Conv_I8);
                        il.Emit(OpCodes.Ldloc, locLong);
                        il.Emit(OpCodes.Beq_S, lblOk);
                        EmitDeoptAt(pc);
                        il.MarkLabel(lblOk);
                        if (op == Op.Mul && !(rbConst && cbVal > 0 && (a.SafeInt32Counter[ra] || (raConst && caVal >= 0))))
                        {
                            // Exact -0 check: if res == 0 && (a | b) < 0 -> -0.0 -> deopt!
                            var lblNotNegZero = il.DefineLabel();
                            il.Emit(OpCodes.Ldloc, locLong);
                            il.Emit(OpCodes.Conv_I4);
                            il.Emit(OpCodes.Brtrue_S, lblNotNegZero);
                            if (rbConst && cbVal > 0 && !raConst)
                            {
                                il.Emit(OpCodes.Ldloc, unboxed[ra]!);
                                il.Emit(OpCodes.Ldc_I4_0);
                                il.Emit(OpCodes.Bge_S, lblNotNegZero);
                            }
                            else if (raConst && caVal > 0 && !rbConst)
                            {
                                il.Emit(OpCodes.Ldloc, unboxed[rb]!);
                                il.Emit(OpCodes.Ldc_I4_0);
                                il.Emit(OpCodes.Bge_S, lblNotNegZero);
                            }
                            else
                            {
                                EmitLoadAsInt32At(pc, ra);
                                EmitLoadAsInt32At(pc, rb);
                                il.Emit(OpCodes.Or);
                                il.Emit(OpCodes.Ldc_I4_0);
                                il.Emit(OpCodes.Bge_S, lblNotNegZero);
                            }
                            EmitDeoptAt(pc);
                            il.MarkLabel(lblNotNegZero);
                        }
                        il.Emit(OpCodes.Ldloc, locLong);
                        il.Emit(OpCodes.Conv_I4);
                        il.Emit(OpCodes.Stloc, unboxed[dst]!);
                    }
                    else if (kinds[dst] == RegKind.Double && IsNumericAt(pc, ra) && IsNumericAt(pc, rb))
                    {
                        EmitLoadAsDoubleAt(pc, ra);
                        EmitLoadAsDoubleAt(pc, rb);
                        il.Emit(op == Op.Add ? OpCodes.Add : op == Op.Sub ? OpCodes.Sub : OpCodes.Mul);
                        il.Emit(OpCodes.Stloc, unboxed[dst]!);
                    }
                    else
                    {
                        MaterializeRegToMemory(ra);
                        MaterializeRegToMemory(rb);
                        EmitBoxedBinaryArith(il, pc, op, dst, ra, rb, locR0);
                    }
                    break;
                }

                case Op.Div:
                case Op.Exp:
                {
                    int dst = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    if (kinds[dst] == RegKind.Double && IsNumericAt(pc, ra) && IsNumericAt(pc, rb))
                    {
                        EmitLoadAsDoubleAt(pc, ra);
                        EmitLoadAsDoubleAt(pc, rb);
                        if (op == Op.Div) il.Emit(OpCodes.Div);
                        else il.Emit(OpCodes.Call, IlMeta.MathBuiltins_Pow);
                        il.Emit(OpCodes.Stloc, unboxed[dst]!);
                    }
                    else
                    {
                        MaterializeRegToMemory(ra);
                        MaterializeRegToMemory(rb);
                        EmitBoxedBinaryArith(il, pc, op, dst, ra, rb, locR0);
                    }
                    break;
                }

                case Op.Mod:
                {
                    int dst = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    if (kinds[dst] == RegKind.Int32
                        && IsInt32At(pc, ra, out int caVal, out bool raConst)
                        && IsInt32At(pc, rb, out int cbVal, out bool rbConst))
                    {
                        // Fast non-negative int32 mod: a >= 0 && b > 0 -> native `rem`!
                        // When b is a dominating positive constant (e.g. 1000003), emitting `ldc.i4` lets RyuJIT
                        // compile `% 1000003` into a 3-cycle magic reciprocal multiply instead of a 35-cycle `idiv`!
                        bool rbPosConst = rbConst && cbVal > 0;
                        var lblDeoptMod = il.DefineLabel();
                        var lblDoneMod = il.DefineLabel();
                        if (!(raConst && caVal >= 0))
                        {
                            EmitLoadAsInt32At(pc, ra);
                            il.Emit(OpCodes.Ldc_I4_0);
                            il.Emit(OpCodes.Blt_S, lblDeoptMod);
                        }
                        if (!rbPosConst)
                        {
                            EmitLoadAsInt32At(pc, rb);
                            il.Emit(OpCodes.Ldc_I4_0);
                            il.Emit(OpCodes.Ble_S, lblDeoptMod);
                        }
                        EmitLoadAsInt32At(pc, ra);
                        if (rbPosConst) il.EmitInt(cbVal);
                        else EmitLoadAsInt32At(pc, rb);
                        il.Emit(OpCodes.Rem);
                        il.Emit(OpCodes.Stloc, unboxed[dst]!);
                        il.Emit(OpCodes.Br_S, lblDoneMod);
                        il.MarkLabel(lblDeoptMod);
                        EmitDeoptAt(pc);
                        il.MarkLabel(lblDoneMod);
                    }
                    else if (kinds[dst] == RegKind.Double && IsNumericAt(pc, ra) && IsNumericAt(pc, rb))
                    {
                        EmitLoadAsDoubleAt(pc, ra);
                        EmitLoadAsDoubleAt(pc, rb);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitMod);
                        il.Emit(OpCodes.Stloc, unboxed[dst]!);
                    }
                    else
                    {
                        MaterializeRegToMemory(ra);
                        MaterializeRegToMemory(rb);
                        EmitBoxedBinaryArith(il, pc, op, dst, ra, rb, locR0);
                    }
                    break;
                }

                case Op.BitAnd:
                case Op.BitOr:
                case Op.BitXor:
                case Op.Shl:
                case Op.Shr:
                {
                    int dst = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    if (kinds[dst] <= RegKind.Double && IsNumericAt(pc, ra) && IsNumericAt(pc, rb))
                    {
                        EmitLoadAsInt32At(pc, ra);
                        if ((op == Op.Shl || op == Op.Shr) && a.TryGetConstInt32At(pc, rb, out int sh))
                        {
                            il.EmitInt(sh & 31);
                            il.Emit(op == Op.Shl ? OpCodes.Shl : OpCodes.Shr);
                        }
                        else
                        {
                            EmitLoadAsInt32At(pc, rb);
                            switch (op)
                            {
                                case Op.BitAnd: il.Emit(OpCodes.And); break;
                                case Op.BitOr: il.Emit(OpCodes.Or); break;
                                case Op.BitXor: il.Emit(OpCodes.Xor); break;
                                case Op.Shl: il.EmitInt(31); il.Emit(OpCodes.And); il.Emit(OpCodes.Shl); break;
                                case Op.Shr: il.EmitInt(31); il.Emit(OpCodes.And); il.Emit(OpCodes.Shr); break;
                            }
                        }
                        if (kinds[dst] == RegKind.Int32) il.Emit(OpCodes.Stloc, unboxed[dst]!);
                        else { il.Emit(OpCodes.Conv_R8); il.Emit(OpCodes.Stloc, unboxed[dst]!); }
                    }
                    else
                    {
                        MaterializeRegToMemory(ra);
                        MaterializeRegToMemory(rb);
                        EmitBoxedBinaryBitwise(il, pc, op, dst, ra, rb, locR0);
                    }
                    break;
                }

                case Op.UShr:
                {
                    int dst = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    if (kinds[dst] == RegKind.Int32 && IsNumericAt(pc, ra) && a.TryGetConstInt32At(pc, rb, out int sh) && (sh & 31) >= 1)
                    {
                        // Unsigned right shift by >= 1 always clears the sign bit (result in 0..0x7FFFFFFF -> exact signed Int32!)
                        EmitLoadAsInt32At(pc, ra);
                        il.EmitInt(sh & 31);
                        il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Stloc, unboxed[dst]!);
                    }
                    else if (kinds[dst] == RegKind.Double && IsNumericAt(pc, ra) && IsNumericAt(pc, rb))
                    {
                        EmitLoadAsInt32At(pc, ra);
                        if (a.TryGetConstInt32At(pc, rb, out int sh2))
                        {
                            il.EmitInt(sh2 & 31);
                        }
                        else
                        {
                            EmitLoadAsInt32At(pc, rb);
                            il.EmitInt(31);
                            il.Emit(OpCodes.And);
                        }
                        il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Conv_R_Un);
                        il.Emit(OpCodes.Conv_R8);
                        il.Emit(OpCodes.Stloc, unboxed[dst]!);
                    }
                    else
                    {
                        MaterializeRegToMemory(ra);
                        MaterializeRegToMemory(rb);
                        EmitBoxedBinaryBitwise(il, pc, op, dst, ra, rb, locR0);
                    }
                    break;
                }

                case Op.BitNot:
                {
                    int dst = code[pc + 1], src = code[pc + 2];
                    if (kinds[dst] <= RegKind.Double && kinds[src] <= RegKind.Double)
                    {
                        EmitLoadAsInt32(src);
                        il.Emit(OpCodes.Not);
                        if (kinds[dst] == RegKind.Int32) il.Emit(OpCodes.Stloc, unboxed[dst]!);
                        else { il.Emit(OpCodes.Conv_R8); il.Emit(OpCodes.Stloc, unboxed[dst]!); }
                    }
                    else
                    {
                        MaterializeRegToMemory(src);
                        il.EmitSetPc(pc + 1);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.EmitInt(pc);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitRareOp);
                        il.Emit(OpCodes.Pop);
                    }
                    break;
                }

                case Op.Neg:
                {
                    int dst = code[pc + 1], src = code[pc + 2];
                    if (kinds[dst] == RegKind.Double && kinds[src] <= RegKind.Double)
                    {
                        EmitLoadAsDouble(src);
                        il.Emit(OpCodes.Neg);
                        il.Emit(OpCodes.Stloc, unboxed[dst]!);
                    }
                    else
                    {
                        MaterializeRegToMemory(src);
                        EmitBoxedUnary(il, pc, dst, src, locR0, static g => g.Emit(OpCodes.Neg), IlMeta.Vm_JitNegSlow);
                    }
                    break;
                }

                case Op.Plus:
                case Op.ToNumeric:
                {
                    int dst = code[pc + 1], src = code[pc + 2];
                    if (kinds[dst] == RegKind.Double && kinds[src] <= RegKind.Double)
                    {
                        EmitLoadAsDouble(src);
                        il.Emit(OpCodes.Stloc, unboxed[dst]!);
                    }
                    else
                    {
                        MaterializeRegToMemory(src);
                        EmitBoxedPlusOrToNumeric(il, pc, dst, src, locR0, op == Op.Plus ? IlMeta.Vm_JitPlusSlow : IlMeta.Vm_JitToNumericSlow);
                    }
                    break;
                }

                // -------------------------------------------------- UNBOXED COMPARISONS & BRANCHES
                case Op.LtIJmpFalse:
                case Op.LeIJmpFalse:
                case Op.GtIJmpFalse:
                case Op.GeIJmpFalse:
                case Op.LtIJmpTrue:
                case Op.LeIJmpTrue:
                case Op.GtIJmpTrue:
                case Op.GeIJmpTrue:
                {
                    int ra = code[pc + 1], imm = code[pc + 2], target = code[pc + 3];
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    if (kinds[ra] == RegKind.Int32)
                    {
                        il.Emit(OpCodes.Ldloc, unboxed[ra]!);
                        il.EmitInt(imm);
                        il.Emit(BranchOpForIntCompare(op), lblTake);
                    }
                    else if (kinds[ra] == RegKind.Double)
                    {
                        il.Emit(OpCodes.Ldloc, unboxed[ra]!);
                        il.Emit(OpCodes.Ldc_R8, (double)imm);
                        il.Emit(BaselineJitCompiler.BranchOpForFloatCompare(op), lblTake);
                    }
                    else
                    {
                        EmitBoxedCompareImmJmp(il, pc, op, ra, imm, target, labels[target], locR0, locInt);
                        break;
                    }
                    if (target <= pc)
                    {
                        var lblNext = il.DefineLabel();
                        il.Emit(OpCodes.Br_S, lblNext);
                        il.MarkLabel(lblTake);
                        il.EmitBackEdgeTick(pc, locInt);
                        il.Emit(OpCodes.Br, labels[target]);
                        il.MarkLabel(lblNext);
                    }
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
                    int ra = code[pc + 1], rb = code[pc + 2], target = code[pc + 3];
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    if (IsInt32At(pc, ra, out int caVal, out bool raConst) && IsInt32At(pc, rb, out int cbVal, out bool rbConst))
                    {
                        if (raConst) il.EmitInt(caVal); else il.Emit(OpCodes.Ldloc, unboxed[ra]!);
                        if (rbConst) il.EmitInt(cbVal); else il.Emit(OpCodes.Ldloc, unboxed[rb]!);
                        il.Emit(BranchOpForIntCompare(op), lblTake);
                    }
                    else if (IsNumericAt(pc, ra) && IsNumericAt(pc, rb))
                    {
                        EmitLoadAsDoubleAt(pc, ra);
                        EmitLoadAsDoubleAt(pc, rb);
                        il.Emit(BaselineJitCompiler.BranchOpForFloatCompare(op), lblTake);
                    }
                    else
                    {
                        MaterializeRegToMemory(ra);
                        MaterializeRegToMemory(rb);
                        EmitBoxedCompareRegJmp(il, pc, op, ra, rb, target, labels[target], locR0, locInt);
                        break;
                    }
                    if (target <= pc)
                    {
                        var lblNext = il.DefineLabel();
                        il.Emit(OpCodes.Br_S, lblNext);
                        il.MarkLabel(lblTake);
                        il.EmitBackEdgeTick(pc, locInt);
                        il.Emit(OpCodes.Br, labels[target]);
                        il.MarkLabel(lblNext);
                    }
                    break;
                }

                case Op.StrictEqJmpFalse:
                case Op.StrictNeJmpFalse:
                {
                    int ra = code[pc + 1], rb = code[pc + 2], target = code[pc + 3];
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    if (IsInt32At(pc, ra, out int caVal, out bool raConst) && IsInt32At(pc, rb, out int cbVal, out bool rbConst))
                    {
                        if (raConst) il.EmitInt(caVal); else il.Emit(OpCodes.Ldloc, unboxed[ra]!);
                        if (rbConst) il.EmitInt(cbVal); else il.Emit(OpCodes.Ldloc, unboxed[rb]!);
                        il.Emit(op == Op.StrictEqJmpFalse ? OpCodes.Bne_Un : OpCodes.Beq, lblTake);
                    }
                    else if (IsNumericAt(pc, ra) && IsNumericAt(pc, rb))
                    {
                        EmitLoadAsDoubleAt(pc, ra);
                        EmitLoadAsDoubleAt(pc, rb);
                        il.Emit(op == Op.StrictEqJmpFalse ? OpCodes.Bne_Un : OpCodes.Beq, lblTake);
                    }
                    else
                    {
                        MaterializeRegToMemory(ra);
                        MaterializeRegToMemory(rb);
                        var lblNext = il.DefineLabel();
                        il.EmitRegAddr(locR0, ra);
                        il.EmitRegAddr(locR0, rb);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitStrictEquals);
                        il.Emit(op == Op.StrictEqJmpFalse ? OpCodes.Brtrue : OpCodes.Brfalse, lblNext);
                        if (target <= pc) il.EmitBackEdgeTick(pc, locInt);
                        il.Emit(OpCodes.Br, labels[target]);
                        il.MarkLabel(lblNext);
                        break;
                    }
                    if (target <= pc)
                    {
                        var lblNext = il.DefineLabel();
                        il.Emit(OpCodes.Br_S, lblNext);
                        il.MarkLabel(lblTake);
                        il.EmitBackEdgeTick(pc, locInt);
                        il.Emit(OpCodes.Br, labels[target]);
                        il.MarkLabel(lblNext);
                    }
                    break;
                }

                case Op.StrictEqKJmpFalse:
                case Op.StrictNeKJmpFalse:
                {
                    int ra = code[pc + 1], kIdx = code[pc + 2], target = code[pc + 3];
                    var kv = t.Constants[kIdx];
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    if (kv.IsNumber && kinds[ra] == RegKind.Int32 && (int)kv.Num == kv.Num)
                    {
                        il.Emit(OpCodes.Ldloc, unboxed[ra]!);
                        il.EmitInt((int)kv.Num);
                        il.Emit(op == Op.StrictEqKJmpFalse ? OpCodes.Bne_Un : OpCodes.Beq, lblTake);
                    }
                    else if (kv.IsNumber && kinds[ra] <= RegKind.Double)
                    {
                        EmitLoadAsDouble(ra);
                        il.Emit(OpCodes.Ldc_R8, kv.Num);
                        il.Emit(op == Op.StrictEqKJmpFalse ? OpCodes.Bne_Un : OpCodes.Beq, lblTake);
                    }
                    else
                    {
                        MaterializeRegToMemory(ra);
                        var lblNext = il.DefineLabel();
                        il.EmitRegAddr(locR0, ra);
                        il.EmitConstAddr(locK!, kIdx);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitStrictEquals);
                        il.Emit(op == Op.StrictEqKJmpFalse ? OpCodes.Brtrue : OpCodes.Brfalse, lblNext);
                        if (target <= pc) il.EmitBackEdgeTick(pc, locInt);
                        il.Emit(OpCodes.Br, labels[target]);
                        il.MarkLabel(lblNext);
                        break;
                    }
                    if (target <= pc)
                    {
                        var lblNext = il.DefineLabel();
                        il.Emit(OpCodes.Br_S, lblNext);
                        il.MarkLabel(lblTake);
                        il.EmitBackEdgeTick(pc, locInt);
                        il.Emit(OpCodes.Br, labels[target]);
                        il.MarkLabel(lblNext);
                    }
                    break;
                }

                case Op.Lt:
                case Op.Le:
                case Op.Gt:
                case Op.Ge:
                {
                    int dst = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    if (kinds[ra] == RegKind.Int32 && kinds[rb] == RegKind.Int32)
                    {
                        il.EmitRegAddr(locR0, dst);
                        il.Emit(OpCodes.Ldloc, unboxed[ra]!);
                        il.Emit(OpCodes.Ldloc, unboxed[rb]!);
                        switch (op)
                        {
                            case Op.Lt: il.Emit(OpCodes.Clt); break;
                            case Op.Gt: il.Emit(OpCodes.Cgt); break;
                            case Op.Le: il.Emit(OpCodes.Cgt); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); break;
                            case Op.Ge: il.Emit(OpCodes.Clt); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); break;
                        }
                        il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    else if (kinds[ra] <= RegKind.Double && kinds[rb] <= RegKind.Double)
                    {
                        il.EmitRegAddr(locR0, dst);
                        EmitLoadAsDouble(ra);
                        EmitLoadAsDouble(rb);
                        switch (op)
                        {
                            case Op.Lt: il.Emit(OpCodes.Clt); break;
                            case Op.Gt: il.Emit(OpCodes.Cgt); break;
                            case Op.Le: il.Emit(OpCodes.Cgt_Un); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); break;
                            case Op.Ge: il.Emit(OpCodes.Clt_Un); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); break;
                        }
                        il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    else
                    {
                        MaterializeRegToMemory(ra);
                        MaterializeRegToMemory(rb);
                        EmitBoxedBinaryCompare(il, pc, op, dst, ra, rb, locR0);
                    }
                    break;
                }

                case Op.StrictEq:
                case Op.StrictNe:
                {
                    int dst = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    if (kinds[ra] == RegKind.Int32 && kinds[rb] == RegKind.Int32)
                    {
                        il.EmitRegAddr(locR0, dst);
                        il.Emit(OpCodes.Ldloc, unboxed[ra]!);
                        il.Emit(OpCodes.Ldloc, unboxed[rb]!);
                        il.Emit(OpCodes.Ceq);
                        if (op == Op.StrictNe) { il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); }
                        il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    else if (kinds[ra] <= RegKind.Double && kinds[rb] <= RegKind.Double)
                    {
                        il.EmitRegAddr(locR0, dst);
                        EmitLoadAsDouble(ra);
                        EmitLoadAsDouble(rb);
                        il.Emit(OpCodes.Ceq);
                        if (op == Op.StrictNe) { il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); }
                        il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    else
                    {
                        MaterializeRegToMemory(ra);
                        MaterializeRegToMemory(rb);
                        il.EmitRegAddr(locR0, dst);
                        il.EmitRegAddr(locR0, ra);
                        il.EmitRegAddr(locR0, rb);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitStrictEquals);
                        if (op == Op.StrictNe) { il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); }
                        il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    break;
                }

                case Op.Not:
                {
                    int dst = code[pc + 1], src = code[pc + 2];
                    il.EmitRegAddr(locR0, dst);
                    if (kinds[src] == RegKind.Int32)
                    {
                        il.Emit(OpCodes.Ldloc, unboxed[src]!);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ceq);
                    }
                    else if (kinds[src] == RegKind.Double)
                    {
                        // !d is true iff d == 0 || NaN, i.e., !(d != 0)
                        il.Emit(OpCodes.Ldloc, unboxed[src]!);
                        il.Emit(OpCodes.Ldc_R8, 0.0);
                        il.Emit(OpCodes.Ceq); // wait: NaN == 0 is false! Use (d > 0 || d < 0) == false: Math.Abs(d) > 0
                        il.Emit(OpCodes.Pop);
                        il.Emit(OpCodes.Ldloc, unboxed[src]!);
                        il.Emit(OpCodes.Call, IlMeta.Math_Abs);
                        il.Emit(OpCodes.Ldc_R8, 0.0);
                        il.Emit(OpCodes.Cgt);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ceq);
                    }
                    else
                    {
                        il.EmitRegAddr(locR0, src);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitTruthy);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ceq);
                    }
                    il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;
                }

                case Op.Typeof:
                {
                    int dst = code[pc + 1], src = code[pc + 2];
                    MaterializeRegToMemory(src);
                    il.EmitRegAddr(locR0, dst);
                    il.EmitRegAddr(locR0, src);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitTypeof);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;
                }

                // -------------------------------------------------- JUMPS
                case Op.Jmp:
                {
                    int target = code[pc + 1];
                    if (target <= pc) il.EmitBackEdgeTick(pc, locInt);
                    il.Emit(OpCodes.Br, labels[target]);
                    break;
                }

                case Op.JmpTrue:
                case Op.JmpFalse:
                {
                    int cond = code[pc + 1], target = code[pc + 2];
                    bool jmpTrue = op == Op.JmpTrue;
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    if (kinds[cond] == RegKind.Int32)
                    {
                        il.Emit(OpCodes.Ldloc, unboxed[cond]!);
                        il.Emit(jmpTrue ? OpCodes.Brtrue : OpCodes.Brfalse, lblTake);
                    }
                    else if (kinds[cond] == RegKind.Double)
                    {
                        il.Emit(OpCodes.Ldloc, unboxed[cond]!);
                        il.Emit(OpCodes.Call, IlMeta.Math_Abs);
                        il.Emit(OpCodes.Ldc_R8, 0.0);
                        il.Emit(jmpTrue ? OpCodes.Bgt : OpCodes.Ble_Un, lblTake);
                    }
                    else
                    {
                        il.EmitRegAddr(locR0, cond);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitTruthy);
                        il.Emit(jmpTrue ? OpCodes.Brtrue : OpCodes.Brfalse, lblTake);
                    }
                    if (target <= pc)
                    {
                        var lblNext = il.DefineLabel();
                        il.Emit(OpCodes.Br_S, lblNext);
                        il.MarkLabel(lblTake);
                        il.EmitBackEdgeTick(pc, locInt);
                        il.Emit(OpCodes.Br, labels[target]);
                        il.MarkLabel(lblNext);
                    }
                    break;
                }

                case Op.JmpNullish:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, (long)JsValue.NullBits);
                    il.Emit(OpCodes.Ble_Un, labels[code[pc + 2]]);
                    break;
                case Op.JmpNotNullish:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, (long)JsValue.NullBits);
                    il.Emit(OpCodes.Bgt_Un, labels[code[pc + 2]]);
                    break;
                case Op.JmpUndef:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Brfalse, labels[code[pc + 2]]);
                    break;
                case Op.JmpNotUndef:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Brtrue, labels[code[pc + 2]]);
                    break;

                case Op.SwitchInt:
                {
                    int n = code[pc + 2];
                    var swLabels = new Label[n];
                    for (int i = 0; i < n; i++) swLabels[i] = labels[code[pc + 3 + i]];
                    if (kinds[code[pc + 1]] == RegKind.Int32) il.Emit(OpCodes.Ldloc, unboxed[code[pc + 1]]!);
                    else { EmitLoadAsDouble(code[pc + 1]); il.Emit(OpCodes.Conv_I4); }
                    il.Emit(OpCodes.Switch, swLabels);
                    break;
                }

                // -------------------------------------------------- ENVIRONMENTS & GLOBALS
                case Op.LdEnv:
                {
                    int dst = code[pc + 1], depth = code[pc + 2], slot = code[pc + 3];
                    EmitWalkEnv(il, depth, locEnv);
                    il.Emit(OpCodes.Ldloc, locEnv);
                    il.Emit(OpCodes.Ldfld, IlMeta.Env_Slots);
                    il.EmitInt(slot);
                    il.Emit(OpCodes.Ldelem, typeof(JsValue));
                    il.Emit(OpCodes.Stloc, locJsVal);
                    EmitStoreBoxedResultIntoDst(pc, dst, locJsVal);
                    break;
                }

                case Op.LdEnvChk:
                {
                    int dst = code[pc + 1], depth = code[pc + 2], slot = code[pc + 3], nameConst = code[pc + 4];
                    var lblOk = il.DefineLabel();
                    EmitWalkEnv(il, depth, locEnv);
                    il.Emit(OpCodes.Ldloc, locEnv);
                    il.Emit(OpCodes.Ldfld, IlMeta.Env_Slots);
                    il.EmitInt(slot);
                    il.Emit(OpCodes.Ldelem, typeof(JsValue));
                    il.Emit(OpCodes.Stloc, locJsVal);
                    il.Emit(OpCodes.Ldloca, locJsVal);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
                    il.Emit(OpCodes.Bne_Un, lblOk);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(nameConst);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitThrowTdz);
                    il.MarkLabel(lblOk);
                    EmitStoreBoxedResultIntoDst(pc, dst, locJsVal);
                    break;
                }

                case Op.StEnv:
                {
                    int depth = code[pc + 1], slot = code[pc + 2], valReg = code[pc + 3];
                    EmitWalkEnv(il, depth, locEnv);
                    il.Emit(OpCodes.Ldloc, locEnv);
                    il.Emit(OpCodes.Ldfld, IlMeta.Env_Slots);
                    il.EmitInt(slot);
                    il.Emit(OpCodes.Ldelema, typeof(JsValue));
                    if (kinds[valReg] <= RegKind.Double) { EmitLoadAsDouble(valReg); il.EmitStoreNumberToAddr(); }
                    else { il.EmitRegAddr(locR0, valReg); il.Emit(OpCodes.Call, IlMeta.JsValue_Store); }
                    break;
                }

                case Op.StEnvChk:
                {
                    int depth = code[pc + 1], slot = code[pc + 2], valReg = code[pc + 3], nameConst = code[pc + 4];
                    var lblOk = il.DefineLabel();
                    EmitWalkEnv(il, depth, locEnv);
                    il.Emit(OpCodes.Ldloc, locEnv);
                    il.Emit(OpCodes.Ldfld, IlMeta.Env_Slots);
                    il.EmitInt(slot);
                    il.Emit(OpCodes.Ldelema, typeof(JsValue));
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
                    il.Emit(OpCodes.Bne_Un, lblOk);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(nameConst);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitThrowTdz);
                    il.MarkLabel(lblOk);
                    il.Emit(OpCodes.Ldloc, locEnv);
                    il.Emit(OpCodes.Ldfld, IlMeta.Env_Slots);
                    il.EmitInt(slot);
                    il.Emit(OpCodes.Ldelema, typeof(JsValue));
                    if (kinds[valReg] <= RegKind.Double) { EmitLoadAsDouble(valReg); il.EmitStoreNumberToAddr(); }
                    else { il.EmitRegAddr(locR0, valReg); il.Emit(OpCodes.Call, IlMeta.JsValue_Store); }
                    break;
                }

                case Op.PushEnv:
                {
                    int imm = code[pc + 1];
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, IlMeta.Frame_Env);
                    il.EmitInt(imm & 0xFFFF);
                    il.EmitInt(imm >> 16);
                    il.Emit(OpCodes.Newobj, IlMeta.Env_Ctor);
                    il.Emit(OpCodes.Stfld, IlMeta.Frame_Env);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, IlMeta.Frame_EnvDepth);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stfld, IlMeta.Frame_EnvDepth);
                    break;
                }

                case Op.PopEnv:
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, IlMeta.Frame_Env);
                    il.Emit(OpCodes.Ldfld, IlMeta.Env_Parent);
                    il.Emit(OpCodes.Stfld, IlMeta.Frame_Env);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, IlMeta.Frame_EnvDepth);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Stfld, IlMeta.Frame_EnvDepth);
                    break;

                case Op.CopyEnv:
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, IlMeta.Frame_Env);
                    il.Emit(OpCodes.Call, IlMeta.Env_CopyForIteration);
                    il.Emit(OpCodes.Stfld, IlMeta.Frame_Env);
                    break;

                case Op.GetGlobal:
                {
                    int dst = code[pc + 1], nameConst = code[pc + 2], icIdx = code[pc + 3];
                    EmitGetGlobalIntoLocal(il, pc, t.Constants[nameConst].AsStringUnchecked, icIdx, locIcs!, locIc!, locJsVal);
                    EmitStoreBoxedResultIntoDst(pc, dst, locJsVal);
                    break;
                }

                case Op.SetGlobal:
                {
                    int nameConst = code[pc + 1], valReg = code[pc + 2], icIdx = code[pc + 3];
                    MaterializeRegToMemory(valReg);
                    EmitSetGlobalBoxed(il, pc, t.Constants[nameConst].AsStringUnchecked, valReg, icIdx, isStrict, locR0, locIcs!, locIc!);
                    break;
                }

                // -------------------------------------------------- PROPERTIES & UNBOXED ELEMENTS
                case Op.GetProp:
                {
                    int dst = code[pc + 1], objReg = code[pc + 2], propConst = code[pc + 3], icIdx = code[pc + 4];
                    regKnownPropName[dst] = t.Constants[propConst].IsString ? t.Constants[propConst].AsStringUnchecked : null;
                    EmitGetPropTier2(il, pc, dst, objReg, propConst, icIdx, kinds[dst], unboxed[dst], locR0, locIcs!, locIc!, locK!, locJsObj, locObj, locJsVal, EmitStoreBoxedResultIntoDst);
                    break;
                }

                case Op.SetProp:
                {
                    int objReg = code[pc + 1], propConst = code[pc + 2], valReg = code[pc + 3], icIdx = code[pc + 4];
                    EmitSetPropTier2(il, pc, objReg, propConst, valReg, icIdx, isStrict, kinds[valReg], unboxed[valReg], locR0, locIcs!, locIc!, locK!, locJsObj, locInt, MaterializeRegToMemory);
                    break;
                }

                case Op.GetElem:
                {
                    int dst = code[pc + 1], objReg = code[pc + 2], keyReg = code[pc + 3], icIdx = code[pc + 4];
                    EmitGetElemTier2(il, pc, dst, objReg, keyReg, icIdx, kinds[dst], kinds[keyReg], unboxed[dst], unboxed[keyReg],
                        locR0, locIcs!, locIc!, locJsObj, locJsArr, locArrItems, locDbl, locInt, locJsVal, MaterializeRegToMemory, EmitStoreBoxedResultIntoDst);
                    break;
                }

                case Op.SetElem:
                {
                    int objReg = code[pc + 1], keyReg = code[pc + 2], valReg = code[pc + 3], icIdx = code[pc + 4];
                    EmitSetElemTier2(il, pc, objReg, keyReg, valReg, icIdx, isStrict, kinds[keyReg], kinds[valReg], unboxed[keyReg], unboxed[valReg],
                        locR0, locIcs!, locIc!, locJsObj, locJsArr, locArrItems, locDbl, locInt, MaterializeRegToMemory);
                    break;
                }

                case Op.SetElemK:
                {
                    int resReg = code[pc + 1], objReg = code[pc + 2], keyReg = code[pc + 3], kIdx = code[pc + 4], icIdx = code[pc + 5];
                    EmitSetElemKTier2(il, pc, resReg, objReg, keyReg, kIdx, icIdx, isStrict, kinds[keyReg], unboxed[keyReg],
                        locR0, locIcs!, locIc!, locK!, locJsObj, locJsArr, locArrItems, locDbl, locInt, MaterializeRegToMemory);
                    if (resReg >= 0 && kinds[resReg] <= RegKind.Double)
                    {
                        il.EmitConstAddr(locK!, kIdx);
                        il.Emit(OpCodes.Ldobj, typeof(JsValue));
                        il.Emit(OpCodes.Stloc, locJsVal);
                        EmitStoreBoxedResultIntoDst(pc, resReg, locJsVal);
                    }
                    break;
                }

                case Op.DefinePropK:
                {
                    // Inline AddTransition IC fast path for object literals ({ a: x, b: y, c: z })!
                    int objReg = code[pc + 1], propConst = code[pc + 2], valReg = code[pc + 3], icIdx = code[pc + 4];
                    var lblSlow = il.DefineLabel();
                    var lblDone = il.DefineLabel();
                    il.EmitIcAddr(locIcs!, icIdx);
                    il.Emit(OpCodes.Stloc, locIc!);
                    il.EmitRegAddr(locR0, objReg);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
                    il.Emit(OpCodes.Stloc, locJsObj);
                    il.Emit(OpCodes.Ldloc, locJsObj);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Shape);
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Ldfld, IlMeta.Ic_Shape);
                    il.Emit(OpCodes.Bne_Un, lblSlow);
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
                    il.EmitInt(IcKind.AddTransition);
                    il.Emit(OpCodes.Bne_Un, lblSlow);
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
                    il.Emit(OpCodes.Stloc, locInt);
                    il.Emit(OpCodes.Ldloc, locJsObj);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
                    il.Emit(OpCodes.Stloc, locArrItems);
                    il.Emit(OpCodes.Ldloc, locInt);
                    il.Emit(OpCodes.Ldloc, locArrItems);
                    il.Emit(OpCodes.Ldlen);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Bge, lblSlow);
                    il.Emit(OpCodes.Ldloc, locArrItems);
                    il.Emit(OpCodes.Ldloc, locInt);
                    il.Emit(OpCodes.Ldelema, typeof(JsValue));
                    if (kinds[valReg] == RegKind.Double) { il.Emit(OpCodes.Ldloc, unboxed[valReg]!); il.EmitStoreNumberToAddr(); }
                    else if (kinds[valReg] == RegKind.Int32) { il.Emit(OpCodes.Ldloc, unboxed[valReg]!); il.Emit(OpCodes.Conv_R8); il.EmitStoreNumberToAddr(); }
                    else { il.EmitRegAddr(locR0, valReg); il.Emit(OpCodes.Call, IlMeta.JsValue_Store); }
                    il.Emit(OpCodes.Ldloc, locJsObj);
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Ldfld, IlMeta.Ic_Target);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsShape);
                    il.Emit(OpCodes.Stfld, IlMeta.JsObject_Shape);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, IlMeta.Vm_Realm);
                    il.Emit(OpCodes.Call, IlMeta.Realm_ChargeProperty);
                    il.Emit(OpCodes.Br, lblDone);

                    il.MarkLabel(lblSlow);
                    MaterializeRegToMemory(valReg);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, objReg);
                    il.EmitConstAddr(locK!, propConst);
                    il.EmitRegAddr(locR0, valReg);
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitDefinePropK);
                    il.MarkLabel(lblDone);
                    break;
                }

                case Op.DefineFieldK:
                {
                    int objReg = code[pc + 1], propConst = code[pc + 2], valReg = code[pc + 3], icIdx = code[pc + 4];
                    MaterializeRegToMemory(valReg);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, objReg);
                    il.EmitConstAddr(locK!, propConst);
                    il.EmitRegAddr(locR0, valReg);
                    il.EmitIcAddr(locIcs!, icIdx);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitDefineFieldK);
                    break;
                }

                case Op.NewObject:
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, IlMeta.Vm_Realm);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Ldfld, IlMeta.Realm_ObjectRootShape);
                    il.EmitInt(code[pc + 2]);
                    il.Emit(OpCodes.Newobj, IlMeta.JsObject_CtorShapeCap);
                    il.Emit(OpCodes.Call, IlMeta.JsValue_FromObject);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.NewObjectLiteral:
                {
                    int dstReg = code[pc + 1], keysObj = code[pc + 2], icIdx = code[pc + 3], valStart = code[pc + 4], count = code[pc + 5];
                    var lblSlow = il.DefineLabel();
                    var lblDone = il.DefineLabel();
                    il.EmitIcAddr(locIcs!, icIdx);
                    il.Emit(OpCodes.Stloc, locIc!);
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Ldfld, IlMeta.Ic_Target);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, locObj);
                    il.Emit(OpCodes.Brfalse, lblSlow);
                    il.EmitInt(count);
                    il.Emit(OpCodes.Newarr, typeof(JsValue));
                    il.Emit(OpCodes.Stloc, locArrItems);
                    for (int i = 0; i < count; i++)
                    {
                        int vr = valStart + i;
                        il.Emit(OpCodes.Ldloc, locArrItems);
                        il.EmitInt(i);
                        il.Emit(OpCodes.Ldelema, typeof(JsValue));
                        if (kinds[vr] == RegKind.Double) { il.Emit(OpCodes.Ldloc, unboxed[vr]!); il.EmitStoreNumberToAddr(); }
                        else if (kinds[vr] == RegKind.Int32) { il.Emit(OpCodes.Ldloc, unboxed[vr]!); il.Emit(OpCodes.Conv_R8); il.EmitStoreNumberToAddr(); }
                        else { il.EmitRegAddr(locR0, vr); il.Emit(OpCodes.Call, IlMeta.JsValue_Store); }
                    }
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, dstReg);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, IlMeta.Vm_Realm);
                    il.Emit(OpCodes.Ldloc, locObj);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsShape);
                    il.Emit(OpCodes.Ldloc, locArrItems);
                    il.Emit(OpCodes.Newobj, IlMeta.JsObject_CtorShapeSlots);
                    il.Emit(OpCodes.Call, IlMeta.JsValue_FromObject);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, IlMeta.Vm_Realm);
                    il.EmitInt(count);
                    il.Emit(OpCodes.Call, IlMeta.Realm_ChargeProperties);
                    il.Emit(OpCodes.Br, lblDone);

                    il.MarkLabel(lblSlow);
                    for (int i = 0; i < count; i++) MaterializeRegToMemory(valStart + i);
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, dstReg);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(keysObj);
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.EmitInt(valStart);
                    il.EmitInt(count);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitNewObjectLiteral);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    il.MarkLabel(lblDone);
                    break;
                }

                case Op.NewArray:
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitInt(code[pc + 2]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitNewArray);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.ArrayPush:
                    MaterializeRegToMemory(code[pc + 2]);
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsArray);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Ldobj, typeof(JsValue));
                    il.Emit(OpCodes.Call, IlMeta.JsArray_Push);
                    break;

                // -------------------------------------------------- CALLS, FAST-CALLS & MATH INTRINSICS
                case Op.Call:
                {
                    int dstReg = code[pc + 1], fnReg = code[pc + 2], thisReg = code[pc + 3], argStart = code[pc + 4], argc = code[pc + 5];
                    string? knownProp = thisReg >= 0 ? regKnownPropName[fnReg] : null;
                    EmitCallTier2(il, pc, dstReg, fnReg, thisReg, argStart, argc, knownProp, options, kinds, unboxed,
                        locR0, locClosure, locBuiltin, locJsArr, locArrItems, locInt, locJsVal, locDbl, MaterializeRegToMemory, EmitLoadAsDouble, EmitStoreBoxedResultIntoDst);
                    break;
                }

                case Op.CallMethod:
                {
                    int dstReg = code[pc + 1], objReg = code[pc + 2], propConst = code[pc + 3], icIdx = code[pc + 4], argStart = code[pc + 5], argc = code[pc + 6];
                    EmitCallMethodTier2(il, pc, dstReg, objReg, propConst, icIdx, argStart, argc, t.Constants[propConst].AsStringUnchecked,
                        options, kinds, unboxed, locR0, locIcs!, locIc!, locK!, locJsObj, locJsArr, locArrItems, locClosure, locBuiltin, locInt, locJsVal, locDbl, locDbl2,
                        MaterializeRegToMemory, EmitLoadAsDouble, EmitStoreBoxedResultIntoDst);
                    break;
                }

                case Op.New:
                {
                    int dstReg = code[pc + 1], fnReg = code[pc + 2], argStart = code[pc + 3], argc = code[pc + 4];
                    for (int i = 0; i < argc; i++) MaterializeRegToMemory(argStart + i);
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, dstReg);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitRegAddr(locR0, fnReg);
                    il.Emit(OpCodes.Ldobj, typeof(JsValue));
                    il.EmitInt(argStart);
                    il.EmitInt(argc);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitNew);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;
                }

                case Op.SuperCall:
                {
                    int dstReg = code[pc + 1], argStart = code[pc + 2], argc = code[pc + 3];
                    for (int i = 0; i < argc; i++) MaterializeRegToMemory(argStart + i);
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, dstReg);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(argStart);
                    il.EmitInt(argc);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitSuperCall);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;
                }

                case Op.SuperBind:
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldobj, typeof(JsValue));
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitSuperBind);
                    break;

                case Op.TailCall:
                case Op.TailCallMethod:
                case Op.TailCallSpread:
                case Op.TailCallEval:
                    foreach (int r in promotedRegs) MaterializeRegToMemory(r);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(pc);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitTailCall);
                    il.Emit(OpCodes.Ret);
                    break;

                case Op.Closure:
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(code[pc + 2]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitClosure);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.PrivateGet:
                {
                    int dst = code[pc + 1], objReg = code[pc + 2], nameReg = code[pc + 3];
                    var lblDone = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, objReg);
                    il.EmitRegAddr(locR0, nameReg);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsPrivateName);
                    il.Emit(OpCodes.Ldloca, locJsVal);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitPrivateGetFast);
                    il.Emit(OpCodes.Brtrue, lblDone);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, objReg);
                    il.EmitRegAddr(locR0, nameReg);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsPrivateName);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitPrivateGet);
                    il.Emit(OpCodes.Stloc, locJsVal);
                    il.MarkLabel(lblDone);
                    EmitStoreBoxedResultIntoDst(pc, dst, locJsVal);
                    break;
                }

                case Op.PrivateSet:
                {
                    int objReg = code[pc + 1], nameReg = code[pc + 2], valReg = code[pc + 3];
                    MaterializeRegToMemory(valReg);
                    var lblDone = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, objReg);
                    il.EmitRegAddr(locR0, nameReg);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsPrivateName);
                    il.EmitRegAddr(locR0, valReg);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitPrivateSetFast);
                    il.Emit(OpCodes.Brtrue, lblDone);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, objReg);
                    il.EmitRegAddr(locR0, nameReg);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsPrivateName);
                    il.EmitRegAddr(locR0, valReg);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitPrivateSet);
                    il.MarkLabel(lblDone);
                    break;
                }

                case Op.PrivateDefine:
                    MaterializeRegToMemory(code[pc + 3]);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsPrivateName);
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitPrivateDefine);
                    break;

                case Op.IterNext:
                {
                    int dstReg = code[pc + 1], itReg = code[pc + 2], doneTarget = code[pc + 3];
                    var lblSlow = il.DefineLabel();
                    var lblNext = il.DefineLabel();
                    il.EmitRegAddr(locR0, itReg);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Isinst, typeof(JsArray));
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, locJsArr);
                    il.Emit(OpCodes.Brfalse, lblSlow);
                    il.EmitRegAddr(locR0, itReg);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldloc, locJsArr);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
                    il.Emit(OpCodes.Conv_U8);
                    var lblNotDone = il.DefineLabel();
                    il.Emit(OpCodes.Blt_Un, lblNotDone);
                    il.EmitRegAddr(locR0, itReg);
                    il.Emit(OpCodes.Ldc_I8, -1L);
                    il.Emit(OpCodes.Stfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Br, labels[doneTarget]);
                    il.MarkLabel(lblNotDone);
                    var lblHaveElem = il.DefineLabel();
                    var lblTryPaged = il.DefineLabel();
                    il.Emit(OpCodes.Ldloc, locJsArr);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Dense);
                    il.Emit(OpCodes.Brfalse, lblSlow);
                    il.EmitRegAddr(locR0, itReg);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Stloc, locInt);
                    il.Emit(OpCodes.Ldloc, locJsArr);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Items);
                    il.Emit(OpCodes.Stloc, locArrItems);
                    il.Emit(OpCodes.Ldloc, locInt);
                    il.Emit(OpCodes.Ldloc, locArrItems);
                    il.Emit(OpCodes.Ldlen);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Bge_Un, lblTryPaged);
                    il.Emit(OpCodes.Ldloc, locArrItems);
                    il.Emit(OpCodes.Ldloc, locInt);
                    il.Emit(OpCodes.Ldelem, typeof(JsValue));
                    il.Emit(OpCodes.Stloc, locJsVal);
                    il.Emit(OpCodes.Ldloca, locJsVal);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
                    il.Emit(OpCodes.Beq, lblSlow);
                    il.Emit(OpCodes.Br, lblHaveElem);

                    il.MarkLabel(lblTryPaged);
                    il.Emit(OpCodes.Ldloc, locJsArr);
                    il.Emit(OpCodes.Ldloc, locInt);
                    il.Emit(OpCodes.Ldloca, locJsVal);
                    il.Emit(OpCodes.Call, IlMeta.JsArray_TryGetElement);
                    il.Emit(OpCodes.Brfalse, lblSlow);

                    il.MarkLabel(lblHaveElem);
                    il.EmitRegAddr(locR0, itReg);
                    il.Emit(OpCodes.Ldloc, locInt);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Conv_U8);
                    il.Emit(OpCodes.Stfld, IlMeta.JsValue_Bits);
                    EmitStoreBoxedResultIntoDst(pc, dstReg, locJsVal);
                    il.Emit(OpCodes.Br, lblNext);

                    il.MarkLabel(lblSlow);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(pc);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitIterNext);
                    il.EmitInt(doneTarget);
                    il.Emit(OpCodes.Beq, labels[doneTarget]);
                    if (kinds[dstReg] <= RegKind.Double)
                    {
                        il.EmitRegAddr(locR0, dstReg);
                        il.Emit(OpCodes.Ldobj, typeof(JsValue));
                        il.Emit(OpCodes.Stloc, locJsVal);
                        EmitStoreBoxedResultIntoDst(pc, dstReg, locJsVal);
                    }
                    il.MarkLabel(lblNext);
                    break;
                }

                case Op.ForInNext:
                {
                    int doneTarget = code[pc + 3];
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(pc);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitForInNext);
                    il.EmitInt(doneTarget);
                    il.Emit(OpCodes.Beq, labels[doneTarget]);
                    break;
                }

                case Op.DestructArray:
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitInt(code[pc + 2]);
                    il.EmitInt(code[pc + 3]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitDestructArray);
                    break;

                case Op.Ret:
                {
                    int retReg = code[pc + 1];
                    if (kinds[retReg] == RegKind.Int32)
                    {
                        il.Emit(OpCodes.Ldloc, unboxed[retReg]!);
                        il.Emit(OpCodes.Conv_R8);
                        il.Emit(OpCodes.Newobj, IlMeta.JsValue_CtorDouble);
                    }
                    else if (kinds[retReg] == RegKind.Double)
                    {
                        il.Emit(OpCodes.Ldloc, unboxed[retReg]!);
                        il.Emit(OpCodes.Newobj, IlMeta.JsValue_CtorDouble);
                    }
                    else
                    {
                        il.EmitRegAddr(locR0, retReg);
                        il.Emit(OpCodes.Ldobj, typeof(JsValue));
                    }
                    il.Emit(OpCodes.Ret);
                    break;
                }

                case Op.RetUndef:
                case Op.RetFieldInit:
                    il.Emit(OpCodes.Ldloca, locJsVal);
                    il.Emit(OpCodes.Initobj, typeof(JsValue));
                    il.Emit(OpCodes.Ldloc, locJsVal);
                    il.Emit(OpCodes.Ret);
                    break;

                case Op.Throw:
                    MaterializeRegToMemory(code[pc + 1]);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldobj, typeof(JsValue));
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitReturnThrow);
                    il.Emit(OpCodes.Ret);
                    break;

                case Op.ToPropertyKey:
                    MaterializeRegToMemory(code[pc + 2]);
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitToPropertyKey);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.ToPropertyKeyChk:
                    MaterializeRegToMemory(code[pc + 3]);
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitToPropertyKeyChk);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                default:
                {
                    // Materialize any promoted operand registers before calling Vm.JitRareOp
                    var opKinds = OpInfo.Operands(op);
                    for (int i = 0; i < opKinds.Length; i++)
                    {
                        int v = code[pc + 1 + i];
                        if ((opKinds[i] == OperandKind.Reg || (opKinds[i] == OperandKind.OptReg && v >= 0)) && (uint)v < (uint)regCount)
                            MaterializeRegToMemory(v);
                        else if (opKinds[i] == OperandKind.Count && v > 0)
                        {
                            int start = code[pc + i];
                            for (int j = 0; j < v && start + j < regCount; j++) MaterializeRegToMemory(start + j);
                        }
                    }
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(pc);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitRareOp);
                    if (op == Op.DisposeNext)
                    {
                        int doneTarget = code[pc + 4];
                        il.EmitInt(doneTarget);
                        il.Emit(OpCodes.Beq, labels[doneTarget]);
                    }
                    else
                    {
                        il.Emit(OpCodes.Pop);
                    }
                    break;
                }
            }

            pc += len;
        }

        // ---- Deoptimization epilogue: spill all promoted unboxed locals back into r0[], set f.Pc, resume in interpreter!
        il.MarkLabel(lblDeopt);
        foreach (int r in promotedRegs) MaterializeRegToMemory(r);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, locDeoptPc);
        il.Emit(OpCodes.Stfld, IlMeta.Frame_Pc);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitDeoptResume);
        il.Emit(OpCodes.Ret);

        // ---- Deoptimization with boxed result value: spill all promoted locals FIRST, then overwrite r0[locDeoptReg] with locJsVal!
        il.MarkLabel(lblDeoptWithVal);
        foreach (int r in promotedRegs) MaterializeRegToMemory(r);
        il.Emit(OpCodes.Ldloc, locR0);
        il.Emit(OpCodes.Ldloc, locDeoptReg);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AddJsValue);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, locDeoptPc);
        il.Emit(OpCodes.Stfld, IlMeta.Frame_Pc);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitDeoptResume);
        il.Emit(OpCodes.Ret);

        // ---- Entry/OSR deopt (before any promoted local was modified, r0[] is already intact!)
        il.MarkLabel(lblDeoptNoSpill);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitDeoptResume);
        il.Emit(OpCodes.Ret);

        return dm.CreateDelegate<JsJitEntry>();
    }

    private static JsJitEntry CompileFastCallEntryWrapper(FunctionTemplate t, Delegate fastCall)
    {
        if (fastCall is JsJitFastB1 fb1)
        {
            return (vm, f) =>
            {
                if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                ref readonly var a0 = ref f.Regs[f.Base];
                if (!a0.IsNumber) return vm.JitDeoptResume(f);
                return JsValue.FromBool(fb1(vm, f.Callee, JsValue.LoadNumber(a0), vm.JitFastCallBudget()));
            };
        }
        int pCount = t.ParamCount;
        // Thin closure wrapper that guards numeric params and calls the compiled FastCall delegate directly!
        return pCount switch
        {
            0 => (vm, f) =>
            {
                if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                try { return new JsValue(((JsJitFastD0)fastCall)(vm, f.Callee, vm.JitFastCallBudget())); }
                catch (JitFastCallBailoutException b) { return b.Value; }
            },
            1 => (vm, f) =>
            {
                if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                ref readonly var a0 = ref f.Regs[f.Base];
                if (!a0.IsNumber) return vm.JitDeoptResume(f);
                try { return new JsValue(((JsJitFastD1)fastCall)(vm, f.Callee, JsValue.LoadNumber(a0), vm.JitFastCallBudget())); }
                catch (JitFastCallBailoutException b) { return b.Value; }
            },
            2 => (vm, f) =>
            {
                if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                var regs = f.Regs; int b = f.Base;
                ref readonly var a0 = ref regs[b];
                ref readonly var a1 = ref regs[b + 1];
                if (!a0.IsNumber || !a1.IsNumber) return vm.JitDeoptResume(f);
                try { return new JsValue(((JsJitFastD2)fastCall)(vm, f.Callee, JsValue.LoadNumber(a0), JsValue.LoadNumber(a1), vm.JitFastCallBudget())); }
                catch (JitFastCallBailoutException ex) { return ex.Value; }
            },
            _ => (vm, f) =>
            {
                if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                var regs = f.Regs; int b = f.Base;
                ref readonly var a0 = ref regs[b];
                ref readonly var a1 = ref regs[b + 1];
                ref readonly var a2 = ref regs[b + 2];
                if (!a0.IsNumber || !a1.IsNumber || !a2.IsNumber) return vm.JitDeoptResume(f);
                try { return new JsValue(((JsJitFastD3)fastCall)(vm, f.Callee, JsValue.LoadNumber(a0), JsValue.LoadNumber(a1), JsValue.LoadNumber(a2), vm.JitFastCallBudget())); }
                catch (JitFastCallBailoutException ex) { return ex.Value; }
            },
        };
    }

    // =========================================================================
    // 3. Tier 2 Specialized Emitters (Guards, Unboxed Properties, Arrays, Calls, Intrinsics)
    // =========================================================================

    private static void EmitUnboxDoubleGuard(ILGenerator il, LocalBuilder locR0, int reg, LocalBuilder dstLocal, Label lblDeopt)
    {
        il.EmitRegAddr(locR0, reg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblDeopt);
        il.EmitRegAddr(locR0, reg);
        il.EmitLoadNumberFromAddr();
        il.Emit(OpCodes.Stloc, dstLocal);
    }

    private static void EmitUnboxInt32Guard(ILGenerator il, LocalBuilder locR0, int reg, LocalBuilder dstLocal,
        LocalBuilder locDbl, LocalBuilder locInt, Label lblDeopt)
    {
        var lblOk = il.DefineLabel();
        il.EmitRegAddr(locR0, reg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblDeopt);
        il.EmitRegAddr(locR0, reg);
        il.EmitLoadNumberFromAddr();
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locDbl);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locInt);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Ldloc, locDbl);
        il.Emit(OpCodes.Bne_Un, lblDeopt);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Brtrue_S, lblOk);
        il.Emit(OpCodes.Ldloc, locDbl);
        il.Emit(OpCodes.Call, IlMeta.BitConverter_DoubleToInt64Bits);
        il.Emit(OpCodes.Brtrue, lblDeopt);
        il.MarkLabel(lblOk);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Stloc, dstLocal);
    }

    private static OpCode BranchOpForIntCompare(Op op) => op switch
    {
        Op.LtJmpFalse or Op.LtIJmpFalse => OpCodes.Bge,
        Op.LeJmpFalse or Op.LeIJmpFalse => OpCodes.Bgt,
        Op.GtJmpFalse or Op.GtIJmpFalse => OpCodes.Ble,
        Op.GeJmpFalse or Op.GeIJmpFalse => OpCodes.Blt,
        Op.LtJmpTrue or Op.LtIJmpTrue => OpCodes.Blt,
        Op.LeJmpTrue or Op.LeIJmpTrue => OpCodes.Ble,
        Op.GtJmpTrue or Op.GtIJmpTrue => OpCodes.Bgt,
        Op.GeJmpTrue or Op.GeIJmpTrue => OpCodes.Bge,
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    private static void EmitWalkEnv(ILGenerator il, int depth, LocalBuilder locEnv)
    {
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldfld, IlMeta.Frame_Env);
        for (int i = 0; i < depth; i++) il.Emit(OpCodes.Ldfld, IlMeta.Env_Parent);
        il.Emit(OpCodes.Stloc, locEnv);
    }

    private static void EmitGetGlobalIntoLocal(ILGenerator il, int pc, string name, int icIdx, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locJsVal)
    {
        var lblCheckCell = il.DefineLabel();
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Stloc, locIc);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.GlobalProp);
        il.Emit(OpCodes.Bne_Un, lblCheckCell);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_Realm);
        il.Emit(OpCodes.Ldfld, IlMeta.Realm_GlobalVersion);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_Realm);
        il.Emit(OpCodes.Ldfld, IlMeta.Realm_GlobalObject);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Dict);
        il.Emit(OpCodes.Ldfld, IlMeta.PropertyMap_Values);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelem, typeof(JsValue));
        il.Emit(OpCodes.Stloc, locJsVal);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
        il.Emit(OpCodes.Beq, lblSlow);
        il.Emit(OpCodes.Br, lblDone);

        il.MarkLabel(lblCheckCell);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.GlobalCell);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Target);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsGlobalCell);
        il.Emit(OpCodes.Ldfld, IlMeta.GlobalCell_Value);
        il.Emit(OpCodes.Stloc, locJsVal);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
        il.Emit(OpCodes.Beq, lblSlow);
        il.Emit(OpCodes.Br, lblDone);

        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, name);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitGetGlobalSlow);
        il.Emit(OpCodes.Stloc, locJsVal);

        il.MarkLabel(lblDone);
    }

    private static void EmitSetGlobalBoxed(ILGenerator il, int pc, string name, int valReg, int icIdx, bool strict, LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc)
    {
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Stloc, locIc);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.GlobalProp);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_Realm);
        il.Emit(OpCodes.Ldfld, IlMeta.Realm_GlobalVersion);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_Realm);
        il.Emit(OpCodes.Ldfld, IlMeta.Realm_GlobalObject);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Dict);
        il.Emit(OpCodes.Ldfld, IlMeta.PropertyMap_Values);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelema, typeof(JsValue));
        il.EmitRegAddr(locR0, valReg);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        il.Emit(OpCodes.Br, lblDone);

        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, name);
        il.EmitRegAddr(locR0, valReg);
        il.Emit(OpCodes.Ldobj, typeof(JsValue));
        il.Emit(OpCodes.Ldloc, locIc);
        il.EmitInt(strict ? 1 : 0);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitSetGlobalSlow);

        il.MarkLabel(lblDone);
    }

    private static void EmitGetPropTier2(ILGenerator il, int pc, int dstReg, int objReg, int propConst, int icIdx,
        RegKind dstKind, LocalBuilder? dstUnboxed, LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locK,
        LocalBuilder locJsObj, LocalBuilder locObj, LocalBuilder locJsVal, Action<int, int, LocalBuilder> emitStoreDst)
    {
        var lblNotObj = il.DefineLabel();
        var lblShapeMiss = il.DefineLabel();
        var lblCheckProto = il.DefineLabel();
        var lblCheckGetter = il.DefineLabel();
        var lblSlow = il.DefineLabel();
        var lblHaveVal = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Stloc, locIc);

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
        il.Emit(OpCodes.Bne_Un, lblNotObj);

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Stloc, locJsObj);

        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Shape);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Shape);
        il.Emit(OpCodes.Bne_Un, lblShapeMiss);

        // OwnData fast path -> directly unbox if dstKind == Double!
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.OwnData);
        il.Emit(OpCodes.Bne_Un, lblCheckProto);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelem, typeof(JsValue));
        il.Emit(OpCodes.Stloc, locJsVal);
        if (dstKind == RegKind.Double)
        {
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, 15L);
            il.Emit(OpCodes.Ble_Un, lblSlow);
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.EmitLoadNumberFromAddr();
            il.Emit(OpCodes.Stloc, dstUnboxed!);
            il.Emit(OpCodes.Br, lblDone);
        }
        else
        {
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
            il.Emit(OpCodes.Beq, lblSlow);
            il.Emit(OpCodes.Br, lblHaveVal);
        }

        // ProtoData
        il.MarkLabel(lblCheckProto);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.ProtoData);
        il.Emit(OpCodes.Bne_Un, lblCheckGetter);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_ProtoEpoch);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Target);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelem, typeof(JsValue));
        il.Emit(OpCodes.Stloc, locJsVal);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
        il.Emit(OpCodes.Beq, lblSlow);
        il.Emit(OpCodes.Br, lblHaveVal);

        // ProtoGetter
        il.MarkLabel(lblCheckGetter);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.ProtoGetter);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_ProtoEpoch);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Target);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelema, typeof(JsValue));
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Isinst, typeof(Accessor));
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locObj);
        il.Emit(OpCodes.Brfalse, lblSlow);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, locObj);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsAccessor);
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitCallCachedGetter);
        il.Emit(OpCodes.Stloc, locJsVal);
        il.Emit(OpCodes.Br, lblHaveVal);

        // Shape miss -> ArrayLength direct unboxed!
        il.MarkLabel(lblShapeMiss);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.ArrayLength);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_ElementKind);
        il.EmitInt(JsObject.ElementKindArray);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        if (dstKind == RegKind.Double)
        {
            il.Emit(OpCodes.Ldloc, locJsObj);
            il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsArray);
            il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
            il.Emit(OpCodes.Conv_R_Un);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Stloc, dstUnboxed!);
            il.Emit(OpCodes.Br, lblDone);
        }
        else if (dstKind == RegKind.Int32)
        {
            il.Emit(OpCodes.Ldloc, locJsObj);
            il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsArray);
            il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblSlow); // > int.MaxValue
            il.Emit(OpCodes.Stloc, dstUnboxed!);
            il.Emit(OpCodes.Br, lblDone);
        }
        else
        {
            il.EmitRegAddr(locR0, dstReg);
            il.Emit(OpCodes.Ldloc, locJsObj);
            il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsArray);
            il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
            il.Emit(OpCodes.Conv_R_Un);
            il.Emit(OpCodes.Conv_R8);
            il.EmitStoreNumberToAddr();
            il.Emit(OpCodes.Br, lblDone);
        }

        // Not object -> StringLength or StringProtoData!
        il.MarkLabel(lblNotObj);
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.StringBits);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        var lblCheckStrProto = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.StringLength);
        il.Emit(OpCodes.Bne_Un, lblCheckStrProto);
        if (dstKind == RegKind.Double)
        {
            il.EmitRegAddr(locR0, objReg);
            il.Emit(OpCodes.Call, IlMeta.JsValue_GetStringLength);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Stloc, dstUnboxed!);
            il.Emit(OpCodes.Br, lblDone);
        }
        else if (dstKind == RegKind.Int32)
        {
            il.EmitRegAddr(locR0, objReg);
            il.Emit(OpCodes.Call, IlMeta.JsValue_GetStringLength);
            il.Emit(OpCodes.Stloc, dstUnboxed!);
            il.Emit(OpCodes.Br, lblDone);
        }
        else
        {
            il.EmitRegAddr(locR0, dstReg);
            il.EmitRegAddr(locR0, objReg);
            il.Emit(OpCodes.Call, IlMeta.JsValue_GetStringLength);
            il.Emit(OpCodes.Conv_R8);
            il.EmitStoreNumberToAddr();
            il.Emit(OpCodes.Br, lblDone);
        }

        // StringProtoData (e.g. `a.charCodeAt` in GetProp + Call!)
        il.MarkLabel(lblCheckStrProto);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.StringProtoData);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_ProtoEpoch);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Target);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Stloc, locJsObj);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Shape);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Shape);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelem, typeof(JsValue));
        il.Emit(OpCodes.Stloc, locJsVal);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
        il.Emit(OpCodes.Beq, lblSlow);
        il.Emit(OpCodes.Br, lblHaveVal);

        // Slow path
        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitRegAddr(locR0, objReg);
        il.EmitConstAddr(locK, propConst);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitGetPropSlow);
        il.Emit(OpCodes.Stloc, locJsVal);

        // Store locJsVal into dstReg (with unbox guard if promoted)
        il.MarkLabel(lblHaveVal);
        emitStoreDst(pc, dstReg, locJsVal);

        il.MarkLabel(lblDone);
    }

    private static void EmitSetPropTier2(ILGenerator il, int pc, int objReg, int propConst, int valReg, int icIdx, bool strict,
        RegKind valKind, LocalBuilder? valUnboxed, LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locK,
        LocalBuilder locJsObj, LocalBuilder locInt, Action<int> materialize)
    {
        var lblCheckAdd = il.DefineLabel();
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        void EmitStoreValToSlotAddr()
        {
            if (valKind == RegKind.Double) { il.Emit(OpCodes.Ldloc, valUnboxed!); il.EmitStoreNumberToAddr(); }
            else if (valKind == RegKind.Int32) { il.Emit(OpCodes.Ldloc, valUnboxed!); il.Emit(OpCodes.Conv_R8); il.EmitStoreNumberToAddr(); }
            else { il.EmitRegAddr(locR0, valReg); il.Emit(OpCodes.Call, IlMeta.JsValue_Store); }
        }

        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Stloc, locIc);

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Stloc, locJsObj);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Shape);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Shape);
        il.Emit(OpCodes.Bne_Un, lblSlow);

        // OwnData fast store (ZERO write barrier for unboxed number!)
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.OwnData);
        il.Emit(OpCodes.Bne_Un, lblCheckAdd);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelema, typeof(JsValue));
        EmitStoreValToSlotAddr();
        il.Emit(OpCodes.Br, lblDone);

        // AddTransition fast path
        il.MarkLabel(lblCheckAdd);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.AddTransition);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_ProtoEpoch);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Extensible);
        il.Emit(OpCodes.Brfalse, lblSlow);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_IsPrototypeObject);
        il.Emit(OpCodes.Brtrue, lblSlow);

        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Stloc, locInt);
        var lblHasRoom = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Blt, lblHasRoom);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitGrowSlots);
        il.MarkLabel(lblHasRoom);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Ldelema, typeof(JsValue));
        EmitStoreValToSlotAddr();
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Target);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsShape);
        il.Emit(OpCodes.Stfld, IlMeta.JsObject_Shape);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_Realm);
        il.Emit(OpCodes.Call, IlMeta.Realm_ChargeProperty);
        il.Emit(OpCodes.Br, lblDone);

        il.MarkLabel(lblSlow);
        materialize(valReg);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitRegAddr(locR0, objReg);
        il.EmitConstAddr(locK, propConst);
        il.EmitRegAddr(locR0, valReg);
        il.Emit(OpCodes.Ldloc, locIc);
        il.EmitInt(strict ? 1 : 0);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitSetPropSlow);

        il.MarkLabel(lblDone);
    }

    private static void EmitGetElemTier2(ILGenerator il, int pc, int dstReg, int objReg, int keyReg, int icIdx,
        RegKind dstKind, RegKind keyKind, LocalBuilder? dstUnboxed, LocalBuilder? keyUnboxed,
        LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locJsObj, LocalBuilder locJsArr, LocalBuilder locArrItems,
        LocalBuilder locDbl, LocalBuilder locInt, LocalBuilder locJsVal, Action<int> materialize, Action<int, int, LocalBuilder> emitStoreDst)
    {
        var lblCheckTa = il.DefineLabel();
        var lblSlow = il.DefineLabel();
        var lblHaveVal = il.DefineLabel();
        var lblDone = il.DefineLabel();

        // Check ov.IsObject
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
        il.Emit(OpCodes.Bne_Un, lblSlow);

        // Extract integer index into locInt (zero XOR if keyKind is Int32!)
        if (keyKind == RegKind.Int32)
        {
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblSlow);
        }
        else if (keyKind == RegKind.Double)
        {
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblSlow);
            il.Emit(OpCodes.Ldloc, locInt);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Bne_Un, lblSlow);
        }
        else
        {
            il.EmitRegAddr(locR0, keyReg);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, 15L);
            il.Emit(OpCodes.Ble_Un, lblSlow);
            il.EmitRegAddr(locR0, keyReg);
            il.EmitLoadNumberFromAddr();
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locDbl);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblSlow);
            il.Emit(OpCodes.Ldloc, locInt);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Ldloc, locDbl);
            il.Emit(OpCodes.Bne_Un, lblSlow);
        }

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Stloc, locJsObj);

        // Dense JsArray fast path (ZERO Castclass!)
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_ElementKind);
        il.EmitInt(JsObject.ElementKindArray);
        il.Emit(OpCodes.Bne_Un, lblCheckTa);

        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsArray);
        il.Emit(OpCodes.Stloc, locJsArr);
        il.Emit(OpCodes.Ldloc, locJsArr);
        il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Dense);
        il.Emit(OpCodes.Brfalse, lblSlow);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Ldloc, locJsArr);
        il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
        il.Emit(OpCodes.Bge_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locJsArr);
        il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Items);
        il.Emit(OpCodes.Stloc, locArrItems);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Ldloc, locArrItems);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bge_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locArrItems);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Ldelem, typeof(JsValue));
        il.Emit(OpCodes.Stloc, locJsVal);
        if (dstKind == RegKind.Double)
        {
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, 15L);
            il.Emit(OpCodes.Ble_Un, lblSlow);
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.EmitLoadNumberFromAddr();
            il.Emit(OpCodes.Stloc, dstUnboxed!);
            il.Emit(OpCodes.Br, lblDone);
        }
        else
        {
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
            il.Emit(OpCodes.Beq, lblSlow);
            il.Emit(OpCodes.Br, lblHaveVal);
        }

        // TypedArray ZERO-XOR unboxed fast path (ZERO Castclass!)
        il.MarkLabel(lblCheckTa);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_ElementKind);
        il.EmitInt(JsObject.ElementKindTypedArray);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        if (dstKind == RegKind.Double)
        {
            il.Emit(OpCodes.Ldloc, locJsObj);
            il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsTypedArray);
            il.Emit(OpCodes.Ldloc, locInt);
            il.Emit(OpCodes.Ldloca, dstUnboxed!);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitTypedGetDouble);
            il.Emit(OpCodes.Brtrue, lblDone);
        }
        else
        {
            il.Emit(OpCodes.Ldloc, locJsObj);
            il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsTypedArray);
            il.Emit(OpCodes.Ldloc, locInt);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitTypedGetFast);
            il.Emit(OpCodes.Brtrue, lblHaveVal);
        }

        // Slow path
        il.MarkLabel(lblSlow);
        materialize(keyReg);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitRegAddr(locR0, objReg);
        il.EmitRegAddr(locR0, keyReg);
        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitGetElemSlow);
        il.Emit(OpCodes.Stloc, locJsVal);

        il.MarkLabel(lblHaveVal);
        emitStoreDst(pc, dstReg, locJsVal);

        il.MarkLabel(lblDone);
    }

    private static void EmitSetElemTier2(ILGenerator il, int pc, int objReg, int keyReg, int valReg, int icIdx, bool strict,
        RegKind keyKind, RegKind valKind, LocalBuilder? keyUnboxed, LocalBuilder? valUnboxed,
        LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locJsObj, LocalBuilder locJsArr, LocalBuilder locArrItems,
        LocalBuilder locDbl, LocalBuilder locInt, Action<int> materialize)
    {
        var lblCheckTa = il.DefineLabel();
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
        il.Emit(OpCodes.Bne_Un, lblSlow);

        // Extract integer index into locInt
        if (keyKind == RegKind.Int32)
        {
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblSlow);
        }
        else if (keyKind == RegKind.Double)
        {
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblSlow);
            il.Emit(OpCodes.Ldloc, locInt);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Bne_Un, lblSlow);
        }
        else
        {
            il.EmitRegAddr(locR0, keyReg);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, 15L);
            il.Emit(OpCodes.Ble_Un, lblSlow);
            il.EmitRegAddr(locR0, keyReg);
            il.EmitLoadNumberFromAddr();
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locDbl);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblSlow);
            il.Emit(OpCodes.Ldloc, locInt);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Ldloc, locDbl);
            il.Emit(OpCodes.Bne_Un, lblSlow);
        }

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Stloc, locJsObj);

        // Dense JsArray fast path (ZERO Castclass!)
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_ElementKind);
        il.EmitInt(JsObject.ElementKindArray);
        il.Emit(OpCodes.Bne_Un, lblCheckTa);

        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsArray);
        il.Emit(OpCodes.Stloc, locJsArr);
        il.Emit(OpCodes.Ldloc, locJsArr);
        il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Dense);
        il.Emit(OpCodes.Brfalse, lblSlow);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Ldloc, locJsArr);
        il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
        il.Emit(OpCodes.Bge_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locJsArr);
        il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Items);
        il.Emit(OpCodes.Stloc, locArrItems);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Ldloc, locArrItems);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bge_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locArrItems);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Ldelema, typeof(JsValue));
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
        il.Emit(OpCodes.Beq, lblSlow);
        il.Emit(OpCodes.Ldloc, locArrItems);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Ldelema, typeof(JsValue));
        if (valKind == RegKind.Double) { il.Emit(OpCodes.Ldloc, valUnboxed!); il.EmitStoreNumberToAddr(); }
        else if (valKind == RegKind.Int32) { il.Emit(OpCodes.Ldloc, valUnboxed!); il.Emit(OpCodes.Conv_R8); il.EmitStoreNumberToAddr(); }
        else { il.EmitRegAddr(locR0, valReg); il.Emit(OpCodes.Call, IlMeta.JsValue_Store); }
        il.Emit(OpCodes.Br, lblDone);

        // TypedArray ZERO-XOR unboxed fast path!
        il.MarkLabel(lblCheckTa);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_ElementKind);
        il.EmitInt(JsObject.ElementKindTypedArray);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        if (valKind <= RegKind.Double)
        {
            il.Emit(OpCodes.Ldloc, locJsObj);
            il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsTypedArray);
            il.Emit(OpCodes.Ldloc, locInt);
            il.Emit(OpCodes.Ldloc, valUnboxed!);
            if (valKind == RegKind.Int32) il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitTypedSetDouble);
            il.Emit(OpCodes.Brtrue, lblDone);
        }
        else
        {
            il.Emit(OpCodes.Ldloc, locJsObj);
            il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsTypedArray);
            il.Emit(OpCodes.Ldloc, locInt);
            il.Emit(OpCodes.Conv_R8);
            il.EmitRegAddr(locR0, valReg);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitTypedSetFast);
            il.Emit(OpCodes.Brtrue, lblDone);
        }

        il.MarkLabel(lblSlow);
        materialize(keyReg);
        materialize(valReg);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitRegAddr(locR0, objReg);
        il.EmitRegAddr(locR0, keyReg);
        il.EmitRegAddr(locR0, valReg);
        il.EmitInt(strict ? 1 : 0);
        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitSetElemSlow);

        il.MarkLabel(lblDone);
    }

    private static void EmitSetElemKTier2(ILGenerator il, int pc, int resReg, int objReg, int keyReg, int constIdx, int icIdx, bool strict,
        RegKind keyKind, LocalBuilder? keyUnboxed, LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locK,
        LocalBuilder locJsObj, LocalBuilder locJsArr, LocalBuilder locArrItems, LocalBuilder locDbl, LocalBuilder locInt, Action<int> materialize)
    {
        var lblCheckTa = il.DefineLabel();
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
        il.Emit(OpCodes.Bne_Un, lblSlow);

        // Extract integer index into locInt
        if (keyKind == RegKind.Int32)
        {
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblSlow);
        }
        else if (keyKind == RegKind.Double)
        {
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblSlow);
            il.Emit(OpCodes.Ldloc, locInt);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Bne_Un, lblSlow);
        }
        else
        {
            il.EmitRegAddr(locR0, keyReg);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, 15L);
            il.Emit(OpCodes.Ble_Un, lblSlow);
            il.EmitRegAddr(locR0, keyReg);
            il.EmitLoadNumberFromAddr();
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locDbl);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblSlow);
            il.Emit(OpCodes.Ldloc, locInt);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Ldloc, locDbl);
            il.Emit(OpCodes.Bne_Un, lblSlow);
        }

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Stloc, locJsObj);

        // Dense JsArray fast path (sieve: a[j] = false!)
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_ElementKind);
        il.EmitInt(JsObject.ElementKindArray);
        il.Emit(OpCodes.Bne_Un, lblCheckTa);

        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsArray);
        il.Emit(OpCodes.Stloc, locJsArr);
        il.Emit(OpCodes.Ldloc, locJsArr);
        il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Dense);
        il.Emit(OpCodes.Brfalse, lblSlow);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Ldloc, locJsArr);
        il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
        il.Emit(OpCodes.Bge_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locJsArr);
        il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Items);
        il.Emit(OpCodes.Stloc, locArrItems);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Ldloc, locArrItems);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bge_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locArrItems);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Ldelema, typeof(JsValue));
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
        il.Emit(OpCodes.Beq, lblSlow);
        il.Emit(OpCodes.Ldloc, locArrItems);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Ldelema, typeof(JsValue));
        il.EmitConstAddr(locK, constIdx);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        il.Emit(OpCodes.Br, lblDone);

        // TypedArray fast path
        il.MarkLabel(lblCheckTa);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_ElementKind);
        il.EmitInt(JsObject.ElementKindTypedArray);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsTypedArray);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Conv_R8);
        il.EmitConstAddr(locK, constIdx);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitTypedSetFast);
        il.Emit(OpCodes.Brtrue, lblDone);

        il.MarkLabel(lblSlow);
        materialize(keyReg);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitRegAddr(locR0, objReg);
        il.EmitRegAddr(locR0, keyReg);
        il.EmitConstAddr(locK, constIdx);
        il.EmitInt(strict ? 1 : 0);
        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitSetElemSlow);

        il.MarkLabel(lblDone);
        if (resReg >= 0)
        {
            il.EmitRegAddr(locR0, resReg);
            il.EmitConstAddr(locK, constIdx);
            il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        }
    }

    private static void EmitCallTier2(ILGenerator il, int pc, int dstReg, int fnReg, int thisReg, int argStart, int argc,
        string? knownPropName, JsJitOptions options, RegKind[] kinds, LocalBuilder?[] unboxed,
        LocalBuilder locR0, LocalBuilder locClosure, LocalBuilder locBuiltin, LocalBuilder locJsArr, LocalBuilder locArrItems, LocalBuilder locInt,
        LocalBuilder locJsVal, LocalBuilder locDbl,
        Action<int> materialize, Action<int> emitLoadAsDouble, Action<int, int, LocalBuilder> emitStoreDst)
    {
        var lblNormalClosure = il.DefineLabel();
        var lblCheckClosure = il.DefineLabel();
        var lblCheckBuiltin = il.DefineLabel();
        var lblGeneral = il.DefineLabel();
        var lblHaveVal = il.DefineLabel();
        var lblDone = il.DefineLabel();

        var mathIntrinsic = (options.EnableIntrinsics && knownPropName != null) ? TryResolveMathIntrinsic(knownPropName, argc) : null;
        bool checkCharCodeAt = options.EnableIntrinsics && thisReg >= 0 && argc == 1 && knownPropName == "charCodeAt";
        bool checkPush = options.EnableIntrinsics && thisReg >= 0 && argc == 1 && knownPropName == "push";

        il.EmitSetPc(pc + 1);

        // When calling a known Math.* or String.charCodeAt via GetProp + Call (e.g. levenshtein, float-loop),
        // check JsBuiltin intrinsic FIRST!
        if (mathIntrinsic.HasValue || checkCharCodeAt)
            il.Emit(OpCodes.Br, lblCheckBuiltin);

        il.MarkLabel(lblCheckClosure);
        il.EmitRegAddr(locR0, fnReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Isinst, typeof(JsClosure));
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locClosure);
        il.Emit(OpCodes.Brfalse, checkPush ? lblCheckBuiltin : lblGeneral);

        // Fast-call dispatch when calling a pure-numeric JsClosure with 0..3 unboxed args!
        bool allArgsUnboxed = options.EnableFastCalls && thisReg < 0 && argc <= 3;
        if (allArgsUnboxed)
        {
            for (int i = 0; i < argc; i++)
                if (kinds[argStart + i] == RegKind.Boxed) { allArgsUnboxed = false; break; }
        }
        if (allArgsUnboxed && kinds[dstReg] == RegKind.Double)
        {
            var fastType = argc switch
            {
                0 => typeof(JsJitFastD0),
                1 => typeof(JsJitFastD1),
                2 => typeof(JsJitFastD2),
                _ => typeof(JsJitFastD3),
            };
            var invokeMethod = argc switch
            {
                0 => IlMeta.FastD0_Invoke,
                1 => IlMeta.FastD1_Invoke,
                2 => IlMeta.FastD2_Invoke,
                _ => IlMeta.FastD3_Invoke,
            };
            il.Emit(OpCodes.Ldloc, locClosure);
            il.Emit(OpCodes.Ldfld, IlMeta.JsClosure_Feedback);
            il.Emit(OpCodes.Ldfld, IlMeta.Feedback_JitFastEntry);
            il.Emit(OpCodes.Isinst, fastType);
            il.Emit(OpCodes.Dup);
            var locFast = il.DeclareLocal(fastType);
            il.Emit(OpCodes.Stloc, locFast);
            il.Emit(OpCodes.Brfalse, lblNormalClosure);
            // Call fast(vm, callee, a0..a{argc-1}, vm.JitFastCallBudget()) directly!
            il.Emit(OpCodes.Ldloc, locFast);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, locClosure);
            for (int i = 0; i < argc; i++) emitLoadAsDouble(argStart + i);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitFastCallBudget);
            il.Emit(OpCodes.Callvirt, invokeMethod);
            il.Emit(OpCodes.Stloc, unboxed[dstReg]!);
            il.Emit(OpCodes.Br, lblDone);
        }

        il.MarkLabel(lblNormalClosure);
        for (int i = 0; i < argc; i++) materialize(argStart + i);
        if (thisReg >= 0) materialize(thisReg);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, locClosure);
        il.EmitInt(thisReg);
        il.EmitInt(argStart);
        il.EmitInt(argc);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitCallClosure);
        il.Emit(OpCodes.Stloc, locJsVal);
        il.Emit(OpCodes.Br, lblHaveVal);

        if (mathIntrinsic.HasValue || checkCharCodeAt || checkPush)
        {
            var builtinFailTarget = (mathIntrinsic.HasValue || checkCharCodeAt) ? lblCheckClosure : lblGeneral;
            il.MarkLabel(lblCheckBuiltin);
            il.EmitRegAddr(locR0, fnReg);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
            il.Emit(OpCodes.Isinst, typeof(JsBuiltin));
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locBuiltin);
            il.Emit(OpCodes.Brfalse, builtinFailTarget);

            if (mathIntrinsic.HasValue)
            {
                var (id, method) = mathIntrinsic.Value;
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.EmitInt((int)id);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                for (int i = 0; i < argc; i++)
                {
                    if (kinds[argStart + i] == RegKind.Boxed)
                    {
                        il.EmitRegAddr(locR0, argStart + i);
                        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                        il.Emit(OpCodes.Ldc_I8, 15L);
                        il.Emit(OpCodes.Ble_Un, lblGeneral);
                    }
                }
                for (int i = 0; i < argc; i++) emitLoadAsDouble(argStart + i);
                il.Emit(OpCodes.Call, method);
                if (kinds[dstReg] == RegKind.Double)
                {
                    il.Emit(OpCodes.Stloc, unboxed[dstReg]!);
                    il.Emit(OpCodes.Br, lblDone);
                }
                else
                {
                    il.Emit(OpCodes.Stloc, locDbl);
                    il.EmitRegAddr(locR0, dstReg);
                    il.Emit(OpCodes.Ldloc, locDbl);
                    il.EmitStoreNumberToAddr();
                    if (kinds[dstReg] == RegKind.Int32)
                    {
                        il.EmitRegAddr(locR0, dstReg);
                        il.Emit(OpCodes.Ldobj, typeof(JsValue));
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblHaveVal);
                    }
                    else il.Emit(OpCodes.Br, lblDone);
                }
            }
            else if (checkCharCodeAt)
            {
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.EmitInt((int)BuiltinIntrinsic.StringCharCodeAt);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                il.EmitRegAddr(locR0, thisReg);
                il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                il.Emit(OpCodes.Ldc_I8, (long)JsValue.StringBits);
                il.Emit(OpCodes.Bne_Un, lblGeneral);

                if (kinds[argStart] == RegKind.Int32)
                {
                    il.Emit(OpCodes.Ldloc, unboxed[argStart]!);
                    il.Emit(OpCodes.Stloc, locInt);
                }
                else if (kinds[argStart] == RegKind.Double)
                {
                    il.Emit(OpCodes.Ldloc, unboxed[argStart]!);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, locInt);
                    il.Emit(OpCodes.Conv_R8);
                    il.Emit(OpCodes.Ldloc, unboxed[argStart]!);
                    il.Emit(OpCodes.Bne_Un, lblGeneral);
                }
                else
                {
                    il.EmitRegAddr(locR0, argStart);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, 15L);
                    il.Emit(OpCodes.Ble_Un, lblGeneral);
                    il.EmitRegAddr(locR0, argStart);
                    il.EmitLoadNumberFromAddr();
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, locDbl);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, locInt);
                    il.Emit(OpCodes.Conv_R8);
                    il.Emit(OpCodes.Ldloc, locDbl);
                    il.Emit(OpCodes.Bne_Un, lblGeneral);
                }

                il.EmitRegAddr(locR0, thisReg);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitStringCharCodeAt);
                if (kinds[dstReg] == RegKind.Double)
                {
                    il.Emit(OpCodes.Stloc, unboxed[dstReg]!);
                    il.Emit(OpCodes.Br, lblDone);
                }
                else
                {
                    il.Emit(OpCodes.Stloc, locDbl);
                    il.EmitRegAddr(locR0, dstReg);
                    il.Emit(OpCodes.Ldloc, locDbl);
                    il.EmitStoreNumberToAddr();
                    if (kinds[dstReg] == RegKind.Int32)
                    {
                        il.EmitRegAddr(locR0, dstReg);
                        il.Emit(OpCodes.Ldobj, typeof(JsValue));
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblHaveVal);
                    }
                    else il.Emit(OpCodes.Br, lblDone);
                }
            }
            else if (checkPush)
            {
                var lblSlowPush = il.DefineLabel();
                var lblPushDone = il.DefineLabel();
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.EmitInt((int)BuiltinIntrinsic.ArrayPush);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                il.EmitRegAddr(locR0, thisReg);
                il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                il.EmitRegAddr(locR0, thisReg);
                il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                il.Emit(OpCodes.Isinst, typeof(JsArray));
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, locJsArr);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Dense);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Ldfld, IlMeta.JsArray_LengthWritable);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Extensible);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, locInt);
                il.Emit(OpCodes.Ldc_I4, unchecked((int)(uint.MaxValue - 1)));
                il.Emit(OpCodes.Bge_Un, lblGeneral);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Call, IlMeta.JsObject_GetProto);
                il.Emit(OpCodes.Call, IlMeta.JsArray_ProtoChainMayHaveIndices);
                il.Emit(OpCodes.Brtrue, lblGeneral);

                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Items);
                il.Emit(OpCodes.Stloc, locArrItems);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Ldloc, locArrItems);
                il.Emit(OpCodes.Ldlen);
                il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Bge_Un, lblSlowPush);

                il.Emit(OpCodes.Ldloc, locArrItems);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Ldelema, typeof(JsValue));
                if (kinds[argStart] == RegKind.Double) { il.Emit(OpCodes.Ldloc, unboxed[argStart]!); il.EmitStoreNumberToAddr(); }
                else if (kinds[argStart] == RegKind.Int32) { il.Emit(OpCodes.Ldloc, unboxed[argStart]!); il.Emit(OpCodes.Conv_R8); il.EmitStoreNumberToAddr(); }
                else { il.EmitRegAddr(locR0, argStart); il.Emit(OpCodes.Call, IlMeta.JsValue_Store); }
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stfld, IlMeta.JsArray_Length);
                il.Emit(OpCodes.Br, lblPushDone);

                il.MarkLabel(lblSlowPush);
                materialize(argStart);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Ldobj, typeof(JsValue));
                il.Emit(OpCodes.Call, IlMeta.JsArray_Push);

                il.MarkLabel(lblPushDone);
                if (kinds[dstReg] == RegKind.Double)
                {
                    il.Emit(OpCodes.Ldloc, locJsArr);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
                    il.Emit(OpCodes.Conv_R_Un);
                    il.Emit(OpCodes.Conv_R8);
                    il.Emit(OpCodes.Stloc, unboxed[dstReg]!);
                    il.Emit(OpCodes.Br, lblDone);
                }
                else if (kinds[dstReg] == RegKind.Int32)
                {
                    il.Emit(OpCodes.Ldloc, locJsArr);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
                    il.Emit(OpCodes.Conv_R_Un);
                    il.Emit(OpCodes.Conv_R8);
                    il.Emit(OpCodes.Newobj, IlMeta.JsValue_CtorDouble);
                    il.Emit(OpCodes.Stloc, locJsVal);
                    il.Emit(OpCodes.Br, lblHaveVal);
                }
                else
                {
                    il.EmitRegAddr(locR0, dstReg);
                    il.Emit(OpCodes.Ldloc, locJsArr);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
                    il.Emit(OpCodes.Conv_R_Un);
                    il.Emit(OpCodes.Conv_R8);
                    il.EmitStoreNumberToAddr();
                    il.Emit(OpCodes.Br, lblDone);
                }
            }
        }

        il.MarkLabel(lblGeneral);
        for (int i = 0; i < argc; i++) materialize(argStart + i);
        if (thisReg >= 0) materialize(thisReg);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.EmitRegAddr(locR0, fnReg);
        il.Emit(OpCodes.Ldobj, typeof(JsValue));
        il.EmitInt(thisReg);
        il.EmitInt(argStart);
        il.EmitInt(argc);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitCallGeneral);
        il.Emit(OpCodes.Stloc, locJsVal);

        il.MarkLabel(lblHaveVal);
        emitStoreDst(pc, dstReg, locJsVal);
        il.MarkLabel(lblDone);
    }

    private static (BuiltinIntrinsic Id, MethodInfo Method)? TryResolveMathIntrinsic(string propName, int argc)
    {
        if (argc == 1)
        {
            return propName switch
            {
                "sqrt" => (BuiltinIntrinsic.MathSqrt, IlMeta.Math_Sqrt),
                "abs" => (BuiltinIntrinsic.MathAbs, IlMeta.Math_Abs),
                "floor" => (BuiltinIntrinsic.MathFloor, IlMeta.Math_Floor),
                "ceil" => (BuiltinIntrinsic.MathCeil, IlMeta.Math_Ceiling),
                "trunc" => (BuiltinIntrinsic.MathTrunc, IlMeta.Math_Truncate),
                "round" => (BuiltinIntrinsic.MathRound, IlMeta.Vm_JitMathRound),
                "sin" => (BuiltinIntrinsic.MathSin, IlMeta.Math_Sin),
                "cos" => (BuiltinIntrinsic.MathCos, IlMeta.Math_Cos),
                "log" => (BuiltinIntrinsic.MathLog, IlMeta.Math_Log),
                "exp" => (BuiltinIntrinsic.MathExp, IlMeta.Math_Exp),
                "fround" => (BuiltinIntrinsic.MathFround, IlMeta.Vm_JitMathFround),
                "clz32" => (BuiltinIntrinsic.MathClz32, IlMeta.Vm_JitMathClz32),
                _ => null,
            };
        }
        if (argc == 2)
        {
            return propName switch
            {
                "pow" => (BuiltinIntrinsic.MathPow, IlMeta.MathBuiltins_Pow),
                "imul" => (BuiltinIntrinsic.MathImul, IlMeta.Vm_JitMathImul),
                "min" => (BuiltinIntrinsic.MathMin, IlMeta.Vm_JitMathMin2),
                "max" => (BuiltinIntrinsic.MathMax, IlMeta.Vm_JitMathMax2),
                "atan2" => (BuiltinIntrinsic.MathAtan2, IlMeta.Math_Atan2),
                _ => null,
            };
        }
        if (argc == 3)
        {
            return propName switch
            {
                "min" => (BuiltinIntrinsic.MathMin, IlMeta.Vm_JitMathMin3),
                "max" => (BuiltinIntrinsic.MathMax, IlMeta.Vm_JitMathMax3),
                _ => null,
            };
        }
        return null;
    }

    private static void EmitCallMethodTier2(ILGenerator il, int pc, int dstReg, int objReg, int propConst, int icIdx, int argStart, int argc,
        string propName, JsJitOptions options, RegKind[] kinds, LocalBuilder?[] unboxed,
        LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locK, LocalBuilder locJsObj, LocalBuilder locJsArr,
        LocalBuilder locArrItems, LocalBuilder locClosure, LocalBuilder locBuiltin, LocalBuilder locInt, LocalBuilder locJsVal,
        LocalBuilder locDbl, LocalBuilder locDbl2,
        Action<int> materialize, Action<int> emitLoadAsDouble, Action<int, int, LocalBuilder> emitStoreDst)
    {
        var lblNotObj = il.DefineLabel();
        var lblMiss = il.DefineLabel();
        var lblCheckProto = il.DefineLabel();
        var lblHaveFn = il.DefineLabel();
        var lblCheckClosure = il.DefineLabel();
        var lblCheckBuiltin = il.DefineLabel();
        var lblGeneral = il.DefineLabel();
        var lblHaveVal = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Stloc, locIc);

        // IC property lookup into locJsVal (ZERO Castclass! Supports Object OwnData/ProtoData + String StringProtoData!)
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
        il.Emit(OpCodes.Bne_Un, lblNotObj);
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Stloc, locJsObj);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Shape);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Shape);
        il.Emit(OpCodes.Bne_Un, lblMiss);

        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.OwnData);
        il.Emit(OpCodes.Bne_Un, lblCheckProto);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelem, typeof(JsValue));
        il.Emit(OpCodes.Stloc, locJsVal);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
        il.Emit(OpCodes.Beq, lblMiss);
        il.Emit(OpCodes.Br, lblHaveFn);

        il.MarkLabel(lblCheckProto);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.ProtoData);
        il.Emit(OpCodes.Bne_Un, lblMiss);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_ProtoEpoch);
        il.Emit(OpCodes.Bne_Un, lblMiss);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Target);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelem, typeof(JsValue));
        il.Emit(OpCodes.Stloc, locJsVal);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
        il.Emit(OpCodes.Beq, lblMiss);
        il.Emit(OpCodes.Br, lblHaveFn);

        // String.prototype cached method lookup (StringProtoData — critical for s.charCodeAt(i), s.indexOf, etc.!)
        il.MarkLabel(lblNotObj);
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.StringBits);
        il.Emit(OpCodes.Bne_Un, lblMiss);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.StringProtoData);
        il.Emit(OpCodes.Bne_Un, lblMiss);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_ProtoEpoch);
        il.Emit(OpCodes.Bne_Un, lblMiss);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Target);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Stloc, locJsObj);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Shape);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Shape);
        il.Emit(OpCodes.Bne_Un, lblMiss);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelem, typeof(JsValue));
        il.Emit(OpCodes.Stloc, locJsVal);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
        il.Emit(OpCodes.Beq, lblMiss);
        il.Emit(OpCodes.Br, lblHaveFn);

        il.MarkLabel(lblMiss);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitRegAddr(locR0, objReg);
        il.EmitConstAddr(locK, propConst);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitGetPropSlow);
        il.Emit(OpCodes.Stloc, locJsVal);

        il.MarkLabel(lblHaveFn);
        il.EmitSetPc(pc + 1);

        var mathIntrinsic = options.EnableIntrinsics ? TryResolveMathIntrinsic(propName, argc) : null;
        bool checkPush = options.EnableIntrinsics && argc == 1 && propName == "push";
        bool checkCharCodeAt = options.EnableIntrinsics && argc == 1 && propName == "charCodeAt";
        bool hasIntrinsic = mathIntrinsic.HasValue || checkPush || checkCharCodeAt;

        // When calling a known Math.* / String.charCodeAt intrinsic, check JsBuiltin FIRST (skips failed Isinst JsClosure!)
        if (mathIntrinsic.HasValue || checkCharCodeAt)
            il.Emit(OpCodes.Br, lblCheckBuiltin);

        // Closure check
        il.MarkLabel(lblCheckClosure);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Isinst, typeof(JsClosure));
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locClosure);
        il.Emit(OpCodes.Brfalse, checkPush ? lblCheckBuiltin : lblGeneral);

        for (int i = 0; i < argc; i++) materialize(argStart + i);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, locClosure);
        il.EmitInt(objReg);
        il.EmitInt(argStart);
        il.EmitInt(argc);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitCallClosure);
        il.Emit(OpCodes.Stloc, locJsVal);
        il.Emit(OpCodes.Br, lblHaveVal);

        if (hasIntrinsic)
        {
            var builtinFailTarget = (mathIntrinsic.HasValue || checkCharCodeAt) ? lblCheckClosure : lblGeneral;
            il.MarkLabel(lblCheckBuiltin);
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
            il.Emit(OpCodes.Isinst, typeof(JsBuiltin));
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locBuiltin);
            il.Emit(OpCodes.Brfalse, builtinFailTarget);

            if (mathIntrinsic.HasValue)
            {
                // Guarded Math.* intrinsic -> single native CPU instruction!
                var (id, method) = mathIntrinsic.Value;
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.EmitInt((int)id);
                il.Emit(OpCodes.Bne_Un, lblGeneral);

                // Check boxed args are numbers
                for (int i = 0; i < argc; i++)
                {
                    if (kinds[argStart + i] == RegKind.Boxed)
                    {
                        il.EmitRegAddr(locR0, argStart + i);
                        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                        il.Emit(OpCodes.Ldc_I8, 15L);
                        il.Emit(OpCodes.Ble_Un, lblGeneral);
                    }
                }
                for (int i = 0; i < argc; i++) emitLoadAsDouble(argStart + i);
                il.Emit(OpCodes.Call, method);
                if (kinds[dstReg] == RegKind.Double)
                {
                    il.Emit(OpCodes.Stloc, unboxed[dstReg]!);
                    il.Emit(OpCodes.Br, lblDone);
                }
                else
                {
                    il.Emit(OpCodes.Stloc, locDbl);
                    il.EmitRegAddr(locR0, dstReg);
                    il.Emit(OpCodes.Ldloc, locDbl);
                    il.EmitStoreNumberToAddr();
                    if (kinds[dstReg] == RegKind.Int32)
                    {
                        il.EmitRegAddr(locR0, dstReg);
                        il.Emit(OpCodes.Ldobj, typeof(JsValue));
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblHaveVal);
                    }
                    else il.Emit(OpCodes.Br, lblDone);
                }
            }
            else if (checkCharCodeAt)
            {
                // Guarded String.prototype.charCodeAt(idx) -> direct char read!
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.EmitInt((int)BuiltinIntrinsic.StringCharCodeAt);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                il.EmitRegAddr(locR0, objReg);
                il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                il.Emit(OpCodes.Ldc_I8, (long)JsValue.StringBits);
                il.Emit(OpCodes.Bne_Un, lblGeneral);

                // Extract integer index into locInt (if non-integer/NaN/Infinity, fall back to general)
                if (kinds[argStart] == RegKind.Int32)
                {
                    il.Emit(OpCodes.Ldloc, unboxed[argStart]!);
                    il.Emit(OpCodes.Stloc, locInt);
                }
                else if (kinds[argStart] == RegKind.Double)
                {
                    il.Emit(OpCodes.Ldloc, unboxed[argStart]!);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, locInt);
                    il.Emit(OpCodes.Conv_R8);
                    il.Emit(OpCodes.Ldloc, unboxed[argStart]!);
                    il.Emit(OpCodes.Bne_Un, lblGeneral);
                }
                else
                {
                    il.EmitRegAddr(locR0, argStart);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, 15L);
                    il.Emit(OpCodes.Ble_Un, lblGeneral);
                    il.EmitRegAddr(locR0, argStart);
                    il.EmitLoadNumberFromAddr();
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, locDbl);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, locInt);
                    il.Emit(OpCodes.Conv_R8);
                    il.Emit(OpCodes.Ldloc, locDbl);
                    il.Emit(OpCodes.Bne_Un, lblGeneral);
                }

                il.EmitRegAddr(locR0, objReg);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitStringCharCodeAt);
                if (kinds[dstReg] == RegKind.Double)
                {
                    il.Emit(OpCodes.Stloc, unboxed[dstReg]!);
                    il.Emit(OpCodes.Br, lblDone);
                }
                else
                {
                    il.Emit(OpCodes.Stloc, locDbl);
                    il.EmitRegAddr(locR0, dstReg);
                    il.Emit(OpCodes.Ldloc, locDbl);
                    il.EmitStoreNumberToAddr();
                    if (kinds[dstReg] == RegKind.Int32)
                    {
                        il.EmitRegAddr(locR0, dstReg);
                        il.Emit(OpCodes.Ldobj, typeof(JsValue));
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblHaveVal);
                    }
                    else il.Emit(OpCodes.Br, lblDone);
                }
            }
            else if (checkPush)
            {
                var lblSlowPush = il.DefineLabel();
                var lblPushDone = il.DefineLabel();
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.EmitInt((int)BuiltinIntrinsic.ArrayPush);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                il.EmitRegAddr(locR0, objReg);
                il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                il.EmitRegAddr(locR0, objReg);
                il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                il.Emit(OpCodes.Isinst, typeof(JsArray));
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, locJsArr);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Dense);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Ldfld, IlMeta.JsArray_LengthWritable);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Extensible);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, locInt);
                il.Emit(OpCodes.Ldc_I4, unchecked((int)(uint.MaxValue - 1)));
                il.Emit(OpCodes.Bge_Un, lblGeneral);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Call, IlMeta.JsObject_GetProto);
                il.Emit(OpCodes.Call, IlMeta.JsArray_ProtoChainMayHaveIndices);
                il.Emit(OpCodes.Brtrue, lblGeneral);

                // Ultra-fast inline append when len < items.Length (zero call, zero write barrier for numbers!)
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Items);
                il.Emit(OpCodes.Stloc, locArrItems);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Ldloc, locArrItems);
                il.Emit(OpCodes.Ldlen);
                il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Bge_Un, lblSlowPush);

                il.Emit(OpCodes.Ldloc, locArrItems);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Ldelema, typeof(JsValue));
                if (kinds[argStart] == RegKind.Double) { il.Emit(OpCodes.Ldloc, unboxed[argStart]!); il.EmitStoreNumberToAddr(); }
                else if (kinds[argStart] == RegKind.Int32) { il.Emit(OpCodes.Ldloc, unboxed[argStart]!); il.Emit(OpCodes.Conv_R8); il.EmitStoreNumberToAddr(); }
                else { il.EmitRegAddr(locR0, argStart); il.Emit(OpCodes.Call, IlMeta.JsValue_Store); }
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stfld, IlMeta.JsArray_Length);
                il.Emit(OpCodes.Br, lblPushDone);

                il.MarkLabel(lblSlowPush);
                materialize(argStart);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Ldobj, typeof(JsValue));
                il.Emit(OpCodes.Call, IlMeta.JsArray_Push);

                il.MarkLabel(lblPushDone);
                if (kinds[dstReg] == RegKind.Double)
                {
                    il.Emit(OpCodes.Ldloc, locJsArr);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
                    il.Emit(OpCodes.Conv_R_Un);
                    il.Emit(OpCodes.Conv_R8);
                    il.Emit(OpCodes.Stloc, unboxed[dstReg]!);
                    il.Emit(OpCodes.Br, lblDone);
                }
                else if (kinds[dstReg] == RegKind.Int32)
                {
                    il.Emit(OpCodes.Ldloc, locJsArr);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
                    il.Emit(OpCodes.Conv_R_Un);
                    il.Emit(OpCodes.Conv_R8);
                    il.Emit(OpCodes.Newobj, IlMeta.JsValue_CtorDouble);
                    il.Emit(OpCodes.Stloc, locJsVal);
                    il.Emit(OpCodes.Br, lblHaveVal);
                }
                else
                {
                    il.EmitRegAddr(locR0, dstReg);
                    il.Emit(OpCodes.Ldloc, locJsArr);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
                    il.Emit(OpCodes.Conv_R_Un);
                    il.Emit(OpCodes.Conv_R8);
                    il.EmitStoreNumberToAddr();
                    il.Emit(OpCodes.Br, lblDone);
                }
            }
        }

        il.MarkLabel(lblGeneral);
        for (int i = 0; i < argc; i++) materialize(argStart + i);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldobj, typeof(JsValue));
        il.EmitConstAddr(locK, propConst);
        il.Emit(OpCodes.Ldobj, typeof(JsValue));
        il.Emit(OpCodes.Ldloc, locJsVal);
        il.EmitInt(objReg);
        il.EmitInt(argStart);
        il.EmitInt(argc);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitCallMethodGeneral);
        il.Emit(OpCodes.Stloc, locJsVal);

        il.MarkLabel(lblHaveVal);
        emitStoreDst(pc, dstReg, locJsVal);
        il.MarkLabel(lblDone);
    }

    // ---- Boxed fallback emitters for mixed-type ops inside Tier 2
    private static void EmitBoxedBinaryArith(ILGenerator il, int pc, Op op, int dst, int a, int b, LocalBuilder locR0)
    {
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();
        il.EmitRegAddr(locR0, a); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Ldc_I8, 15L); il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, b); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Ldc_I8, 15L); il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, dst);
        il.EmitRegAddr(locR0, a); il.EmitLoadNumberFromAddr();
        il.EmitRegAddr(locR0, b); il.EmitLoadNumberFromAddr();
        switch (op)
        {
            case Op.Add: il.Emit(OpCodes.Add); break;
            case Op.Sub: il.Emit(OpCodes.Sub); break;
            case Op.Mul: il.Emit(OpCodes.Mul); break;
            case Op.Div: il.Emit(OpCodes.Div); break;
            case Op.Mod: il.Emit(OpCodes.Call, IlMeta.Vm_JitMod); break;
            case Op.Exp: il.Emit(OpCodes.Call, IlMeta.MathBuiltins_Pow); break;
        }
        il.EmitStoreNumberToAddr();
        il.Emit(OpCodes.Br, lblDone);
        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.EmitRegAddr(locR0, dst);
        il.Emit(OpCodes.Ldarg_0);
        if (op == Op.Add) { il.EmitRegAddr(locR0, a); il.EmitRegAddr(locR0, b); il.Emit(OpCodes.Call, IlMeta.Vm_JitAddSlow); }
        else { il.EmitInt((int)op); il.EmitRegAddr(locR0, a); il.EmitRegAddr(locR0, b); il.Emit(OpCodes.Call, IlMeta.Vm_JitArithSlow); }
        il.Emit(OpCodes.Stobj, typeof(JsValue));
        il.MarkLabel(lblDone);
    }

    private static void EmitBoxedBinaryBitwise(ILGenerator il, int pc, Op op, int dst, int a, int b, LocalBuilder locR0)
    {
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();
        il.EmitRegAddr(locR0, a); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Ldc_I8, 15L); il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, b); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Ldc_I8, 15L); il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, dst);
        il.EmitRegAddr(locR0, a); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Call, IlMeta.Operations_NumberBitsToInt32);
        il.EmitRegAddr(locR0, b); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Call, IlMeta.Operations_NumberBitsToInt32);
        switch (op)
        {
            case Op.BitAnd: il.Emit(OpCodes.And); il.Emit(OpCodes.Conv_R8); break;
            case Op.BitOr: il.Emit(OpCodes.Or); il.Emit(OpCodes.Conv_R8); break;
            case Op.BitXor: il.Emit(OpCodes.Xor); il.Emit(OpCodes.Conv_R8); break;
            case Op.Shl: il.EmitInt(31); il.Emit(OpCodes.And); il.Emit(OpCodes.Shl); il.Emit(OpCodes.Conv_R8); break;
            case Op.Shr: il.EmitInt(31); il.Emit(OpCodes.And); il.Emit(OpCodes.Shr); il.Emit(OpCodes.Conv_R8); break;
            case Op.UShr: il.EmitInt(31); il.Emit(OpCodes.And); il.Emit(OpCodes.Shr_Un); il.Emit(OpCodes.Conv_R_Un); il.Emit(OpCodes.Conv_R8); break;
        }
        il.EmitStoreNumberToAddr();
        il.Emit(OpCodes.Br, lblDone);
        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.EmitRegAddr(locR0, dst);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitInt((int)op);
        il.EmitRegAddr(locR0, a);
        il.EmitRegAddr(locR0, b);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitArithSlow);
        il.Emit(OpCodes.Stobj, typeof(JsValue));
        il.MarkLabel(lblDone);
    }

    private static void EmitBoxedImmArith(ILGenerator il, int pc, Op op, int dst, int a, int imm, LocalBuilder locR0)
    {
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();
        il.EmitRegAddr(locR0, a); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Ldc_I8, 15L); il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, dst);
        il.EmitRegAddr(locR0, a); il.EmitLoadNumberFromAddr();
        il.Emit(OpCodes.Ldc_R8, (double)imm);
        il.Emit(op == Op.AddI ? OpCodes.Add : OpCodes.Sub);
        il.EmitStoreNumberToAddr();
        il.Emit(OpCodes.Br, lblDone);
        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.EmitRegAddr(locR0, dst);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitInt((int)op);
        il.EmitRegAddr(locR0, a);
        il.EmitInt(imm);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitArithImmSlow);
        il.Emit(OpCodes.Stobj, typeof(JsValue));
        il.MarkLabel(lblDone);
    }

    private static void EmitBoxedUnary(ILGenerator il, int pc, int dst, int src, LocalBuilder locR0, Action<ILGenerator> emitOp, MethodInfo slowHelper)
    {
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();
        il.EmitRegAddr(locR0, src); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Ldc_I8, 15L); il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, dst);
        il.EmitRegAddr(locR0, src); il.EmitLoadNumberFromAddr();
        emitOp(il);
        il.EmitStoreNumberToAddr();
        il.Emit(OpCodes.Br, lblDone);
        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.EmitRegAddr(locR0, dst);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitRegAddr(locR0, src);
        il.Emit(OpCodes.Call, slowHelper);
        il.Emit(OpCodes.Stobj, typeof(JsValue));
        il.MarkLabel(lblDone);
    }

    private static void EmitBoxedPlusOrToNumeric(ILGenerator il, int pc, int dst, int src, LocalBuilder locR0, MethodInfo slowHelper)
    {
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();
        il.EmitRegAddr(locR0, src); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Ldc_I8, 15L); il.Emit(OpCodes.Ble_Un, lblSlow);
        if (dst != src) { il.EmitRegAddr(locR0, dst); il.EmitRegAddr(locR0, src); il.Emit(OpCodes.Ldobj, typeof(JsValue)); il.Emit(OpCodes.Stobj, typeof(JsValue)); }
        il.Emit(OpCodes.Br, lblDone);
        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.EmitRegAddr(locR0, dst);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitRegAddr(locR0, src);
        il.Emit(OpCodes.Call, slowHelper);
        il.Emit(OpCodes.Stobj, typeof(JsValue));
        il.MarkLabel(lblDone);
    }

    private static void EmitBoxedBinaryCompare(ILGenerator il, int pc, Op op, int dst, int a, int b, LocalBuilder locR0)
    {
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();
        il.EmitRegAddr(locR0, a); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Ldc_I8, 15L); il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, b); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Ldc_I8, 15L); il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, dst);
        il.EmitRegAddr(locR0, a); il.EmitLoadNumberFromAddr();
        il.EmitRegAddr(locR0, b); il.EmitLoadNumberFromAddr();
        switch (op)
        {
            case Op.Lt: il.Emit(OpCodes.Clt); break;
            case Op.Gt: il.Emit(OpCodes.Cgt); break;
            case Op.Le: il.Emit(OpCodes.Cgt_Un); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); break;
            case Op.Ge: il.Emit(OpCodes.Clt_Un); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); break;
        }
        il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
        il.Emit(OpCodes.Stobj, typeof(JsValue));
        il.Emit(OpCodes.Br, lblDone);
        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.EmitRegAddr(locR0, dst);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitInt((int)op);
        il.EmitRegAddr(locR0, a);
        il.EmitRegAddr(locR0, b);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitCompareSlow);
        il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
        il.Emit(OpCodes.Stobj, typeof(JsValue));
        il.MarkLabel(lblDone);
    }

    private static void EmitBoxedCompareImmJmp(ILGenerator il, int pc, Op op, int a, int imm, int targetPc, Label lblTarget,
        LocalBuilder locR0, LocalBuilder locInt)
    {
        bool jmpTrue = op >= Op.LtJmpTrue;
        var lblSlow = il.DefineLabel();
        var lblNext = il.DefineLabel();
        var lblTake = targetPc <= pc ? il.DefineLabel() : lblTarget;
        il.EmitRegAddr(locR0, a); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Ldc_I8, 15L); il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, a); il.EmitLoadNumberFromAddr();
        il.Emit(OpCodes.Ldc_R8, (double)imm);
        il.Emit(BaselineJitCompiler.BranchOpForFloatCompare(op), lblTake);
        il.Emit(OpCodes.Br, lblNext);
        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0); il.EmitInt((int)op); il.EmitRegAddr(locR0, a); il.EmitInt(imm);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitCompareImmSlow);
        il.Emit(jmpTrue ? OpCodes.Brtrue : OpCodes.Brfalse, lblTake);
        il.Emit(OpCodes.Br, lblNext);
        if (targetPc <= pc) { il.MarkLabel(lblTake); il.EmitBackEdgeTick(pc, locInt); il.Emit(OpCodes.Br, lblTarget); }
        il.MarkLabel(lblNext);
    }

    private static void EmitBoxedCompareRegJmp(ILGenerator il, int pc, Op op, int a, int b, int targetPc, Label lblTarget,
        LocalBuilder locR0, LocalBuilder locInt)
    {
        bool jmpTrue = op >= Op.LtJmpTrue;
        var lblSlow = il.DefineLabel();
        var lblNext = il.DefineLabel();
        var lblTake = targetPc <= pc ? il.DefineLabel() : lblTarget;
        il.EmitRegAddr(locR0, a); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Ldc_I8, 15L); il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, b); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Ldc_I8, 15L); il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, a); il.EmitLoadNumberFromAddr();
        il.EmitRegAddr(locR0, b); il.EmitLoadNumberFromAddr();
        il.Emit(BaselineJitCompiler.BranchOpForFloatCompare(op), lblTake);
        il.Emit(OpCodes.Br, lblNext);
        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0); il.EmitInt((int)BaselineJitCompiler.BaseCompareOp(op)); il.EmitRegAddr(locR0, a); il.EmitRegAddr(locR0, b);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitCompareSlow);
        il.Emit(jmpTrue ? OpCodes.Brtrue : OpCodes.Brfalse, lblTake);
        il.Emit(OpCodes.Br, lblNext);
        if (targetPc <= pc) { il.MarkLabel(lblTake); il.EmitBackEdgeTick(pc, locInt); il.Emit(OpCodes.Br, lblTarget); }
        il.MarkLabel(lblNext);
    }
}
