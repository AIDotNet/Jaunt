using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Jaunt.Compiler;
using Jaunt.Runtime;

namespace Jaunt.Jit;

/// <summary>
/// Tier 2 Optimizing Web-Promoted IL JIT compiler &amp; Direct Unboxed Fast-Call generator.
/// <para>
/// Key optimizations:
/// <list type="bullet">
///   <item>Promotes Def-Use Register Webs (<see cref="RegKind.Int32"/> -&gt; CLR <c>int</c>, <see cref="RegKind.Double"/> -&gt; CLR <c>double</c>)
///         into CPU GP/XMM registers, completely immune to register reuse across sequential scopes/temporaries.</item>
///   <item>Supports functions with <c>try/catch/finally</c> and <c>for..of</c> exception handlers via zero-CLR-exception
///         local unwind while keeping inner numeric webs unboxed.</item>
///   <item>Zero-overflow loop counters and wrapping 32-bit bitwise-truncated expression trees (<c>(a + b) | 0</c>),
///         plus single-definition constant propagation across loops and magic-multiply <c>%</c>.</item>
///   <item>Live-only cold deoptimization stubs that never clobber reused registers or extend dead register live ranges.</item>
///   <item>Unboxed dense <see cref="JsArray"/>, <see cref="JsTypedArray"/>, <see cref="IcKind.KeyedOwnData"/>,
///         <see cref="IcKind.OwnGetter"/>, String element reads, and <c>DestructArray</c> unboxing.</item>
///   <item>Guarded inlining of 23 <c>Math.*</c> intrinsics, <c>String.*</c>, <c>Number.is*</c>, <c>Array.push/pop</c>,
///         <c>Map.*</c>, <c>Set.*</c>, and <c>DataView.*</c> methods.</item>
///   <item>Direct unboxed Fast-Call &amp; IL self-recursion (<see cref="JsJitFastD0"/>..D4, <see cref="JsJitFastB1"/>..B2)
///         including guarded <c>Math.*</c> intrinsics and exact <c>MaxStackDepth</c> enforcement.</item>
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
        bool hasBools = a.FastCallHasBools;
        var isBoolWeb = a.FastCallWebIsBool;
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
        int webCount = a.WebCount;
        int depthArgIdx = 2 + pCount;

        var dblLocals = new LocalBuilder?[webCount];
        var boolLocals = hasBools ? new LocalBuilder?[webCount] : null;
        for (int w = 0; w < webCount; w++)
        {
            if (hasBools && isBoolWeb[w]) boolLocals![w] = il.DeclareLocal(typeof(bool));
            else dblLocals[w] = il.DeclareLocal(typeof(double));
        }
        var locInt = il.DeclareLocal(typeof(int));
        var locJsVal = il.DeclareLocal(typeof(JsValue));
        var locJsVal2 = il.DeclareLocal(typeof(JsValue));
        var locJsObj = t.IcCount > 0 ? il.DeclareLocal(typeof(JsObject)) : null;
        var locBuiltin = t.IcCount > 0 ? il.DeclareLocal(typeof(JsBuiltin)) : null;
        var locIc = t.IcCount > 0 ? il.DeclareLocal(typeof(IcEntry).MakeByRefType()) : null;
        var locValRef = t.IcCount > 0 ? il.DeclareLocal(typeof(JsValue).MakeByRefType()) : null;

        // ---- Entry depth & budget tick check (only needed if function loops or recurses!)
        if (a.FastCallSelfRecursive || a.LoopHeaders.Count > 0)
        {
            if (a.FastCallSelfRecursive)
            {
                // 1. Exact MaxStackDepth check: if (--depthRemaining <= 0) vm.JitThrowStackOverflow();
                var lblDepthOk = il.DefineLabel();
                var lblProbeDone = il.DefineLabel();
                il.Emit(OpCodes.Ldarg, depthArgIdx);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Starg, depthArgIdx);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Bgt_S, lblDepthOk);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitThrowStackOverflow);
                il.MarkLabel(lblDepthOk);

                // 2. Periodic CLR stack guard every 32 recursive frames: if ((depthRemaining & 31) == 0) vm.JitFastCallProbeStack();
                il.Emit(OpCodes.Ldarg, depthArgIdx);
                il.EmitInt(31);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Brtrue_S, lblProbeDone);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitFastCallProbeStack);
                il.MarkLabel(lblProbeDone);
            }
            EmitFastTick(il, locInt);
        }

        // Load parameters into their entry web double locals
        for (int p = 0; p < pCount; p++)
        {
            int pw = a.ParamEntryWeb(p);
            il.Emit(OpCodes.Ldarg, 2 + p);
            il.Emit(OpCodes.Stloc, dblLocals[pw]!);
        }

        var labels = new Dictionary<int, Label>(code.Length / 3 + 4);
        for (int pc = 0; pc < code.Length; pc += OpInfo.Length(code, pc))
            if (a.Reachable.Contains(pc)) labels[pc] = il.DefineLabel();

        var globalSelfReg = new Dictionary<int, (string Name, int Ic)>();
        var mathPropNameByReg = new Dictionary<int, string>();
        var jsValWebLocals = new Dictionary<int, LocalBuilder>();
        LocalBuilder GetJsValWebLocal(int web) =>
            jsValWebLocals.TryGetValue(web, out var loc) ? loc : (jsValWebLocals[web] = il.DeclareLocal(typeof(JsValue)));

        int U(int pc, int reg) => a.UseWeb(pc, reg);
        int D(int pc, int reg) => a.DefWeb(pc, reg);

        void EmitFastLoadGlobalMath(int mathIcIdx, LocalBuilder dstLocal)
        {
            var lblMathCell = il.DefineLabel();
            var lblMathSlow = il.DefineLabel();
            var lblHaveMath = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, IlMeta.JsClosure_Feedback);
            il.Emit(OpCodes.Ldfld, IlMeta.Feedback_Ics);
            il.EmitInt(mathIcIdx);
            il.Emit(OpCodes.Ldelema, typeof(IcEntry));
            il.Emit(OpCodes.Stloc, locIc!);

            il.Emit(OpCodes.Ldloc, locIc!);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
            il.EmitInt(IcKind.GlobalProp);
            il.Emit(OpCodes.Bne_Un, lblMathCell);
            il.Emit(OpCodes.Ldloc, locIc!);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, IlMeta.Vm_Realm);
            il.Emit(OpCodes.Ldfld, IlMeta.Realm_GlobalVersion);
            il.Emit(OpCodes.Bne_Un, lblMathSlow);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, IlMeta.Vm_Realm);
            il.Emit(OpCodes.Ldfld, IlMeta.Realm_GlobalObject);
            il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Dict);
            il.Emit(OpCodes.Ldfld, IlMeta.PropertyMap_Values);
            il.Emit(OpCodes.Ldloc, locIc!);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
            il.Emit(OpCodes.Ldelem, typeof(JsValue));
            il.Emit(OpCodes.Stloc, dstLocal);
            il.Emit(OpCodes.Ldloca, dstLocal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
            il.Emit(OpCodes.Beq, lblMathSlow);
            il.Emit(OpCodes.Br, lblHaveMath);

            il.MarkLabel(lblMathCell);
            il.Emit(OpCodes.Ldloc, locIc!);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
            il.EmitInt(IcKind.GlobalCell);
            il.Emit(OpCodes.Bne_Un, lblMathSlow);
            il.Emit(OpCodes.Ldloc, locIc!);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Target);
            il.Emit(OpCodes.Call, IlMeta.Unsafe_AsGlobalCell);
            il.Emit(OpCodes.Ldfld, IlMeta.GlobalCell_Value);
            il.Emit(OpCodes.Stloc, dstLocal);
            il.Emit(OpCodes.Ldloca, dstLocal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
            il.Emit(OpCodes.Beq, lblMathSlow);
            il.Emit(OpCodes.Br, lblHaveMath);

            il.MarkLabel(lblMathSlow);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldstr, "Math");
            il.Emit(OpCodes.Ldloc, locIc!);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitGetGlobalSlow);
            il.Emit(OpCodes.Stloc, dstLocal);

            il.MarkLabel(lblHaveMath);
        }

        void EmitFastLoadPropFromLocal(LocalBuilder objLocal, int propConst, int propIcIdx, LocalBuilder dstLocal)
        {
            var lblPropSlow = il.DefineLabel();
            var lblHaveFn = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, IlMeta.JsClosure_Feedback);
            il.Emit(OpCodes.Ldfld, IlMeta.Feedback_Ics);
            il.EmitInt(propIcIdx);
            il.Emit(OpCodes.Ldelema, typeof(IcEntry));
            il.Emit(OpCodes.Stloc, locIc!);

            il.Emit(OpCodes.Ldloca, objLocal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
            il.Emit(OpCodes.Bne_Un, lblPropSlow);
            il.Emit(OpCodes.Ldloca, objLocal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
            il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
            il.Emit(OpCodes.Stloc, locJsObj!);
            il.Emit(OpCodes.Ldloc, locJsObj!);
            il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Shape);
            il.Emit(OpCodes.Ldloc, locIc!);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Shape);
            il.Emit(OpCodes.Bne_Un, lblPropSlow);
            il.Emit(OpCodes.Ldloc, locIc!);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
            il.EmitInt(IcKind.OwnData);
            il.Emit(OpCodes.Bne_Un, lblPropSlow);
            il.Emit(OpCodes.Ldloc, locJsObj!);
            il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
            il.Emit(OpCodes.Ldloc, locIc!);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
            il.Emit(OpCodes.Ldelem, typeof(JsValue));
            il.Emit(OpCodes.Stloc, dstLocal);
            il.Emit(OpCodes.Ldloca, dstLocal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
            il.Emit(OpCodes.Beq, lblPropSlow);
            il.Emit(OpCodes.Br, lblHaveFn);

            il.MarkLabel(lblPropSlow);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloca, objLocal);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, IlMeta.JsClosure_Feedback);
            il.Emit(OpCodes.Ldfld, IlMeta.Feedback_Constants);
            il.EmitInt(propConst);
            il.Emit(OpCodes.Ldelema, typeof(JsValue));
            il.Emit(OpCodes.Ldloc, locIc!);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitGetPropSlow);
            il.Emit(OpCodes.Stloc, dstLocal);

            il.MarkLabel(lblHaveFn);
        }

        void EmitFastInvokeMathIntrinsic(int pc, int dstWeb, LocalBuilder fnLocal, LocalBuilder receiverLocal, string propName, int argStart, int argc)
        {
            var (id, method) = TryResolveMathIntrinsic(propName, argc)!.Value;
            var lblFallback = il.DefineLabel();
            var lblDone = il.DefineLabel();

            il.Emit(OpCodes.Ldloca, fnLocal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
            il.Emit(OpCodes.Isinst, typeof(JsBuiltin));
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locBuiltin!);
            il.Emit(OpCodes.Brfalse, lblFallback);
            il.Emit(OpCodes.Ldloc, locBuiltin!);
            il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
            il.EmitInt((int)id);
            il.Emit(OpCodes.Bne_Un, lblFallback);

            for (int i = 0; i < argc; i++) il.Emit(OpCodes.Ldloc, dblLocals[U(pc, argStart + i)]!);
            if (method != null) il.Emit(OpCodes.Call, method);
            il.Emit(OpCodes.Stloc, dblLocals[dstWeb]!);
            il.Emit(OpCodes.Br, lblDone);

            il.MarkLabel(lblFallback);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, fnLocal);
            il.Emit(OpCodes.Ldloc, receiverLocal);
            for (int i = 0; i < argc; i++) il.Emit(OpCodes.Ldloc, dblLocals[U(pc, argStart + i)]!);
            il.Emit(OpCodes.Call, argc switch
            {
                1 => IlMeta.Vm_JitCallMethodFallbackD1,
                2 => IlMeta.Vm_JitCallMethodFallbackD2,
                3 => IlMeta.Vm_JitCallMethodFallbackD3,
                _ => IlMeta.Vm_JitCallMethodFallbackD4,
            });
            il.Emit(OpCodes.Stloc, dblLocals[dstWeb]!);

            il.MarkLabel(lblDone);
        }

        for (int pc = 0; pc < code.Length;)
        {
            int len = OpInfo.Length(code, pc);
            if (!a.Reachable.Contains(pc)) { pc += len; continue; }
            il.MarkLabel(labels[pc]);
            if (a.JumpTargets.Contains(pc))
            {
                globalSelfReg.Clear();
                mathPropNameByReg.Clear();
            }
            var op = (Op)code[pc];

            switch (op)
            {
                case Op.Nop:
                    break;
                case Op.LoadTrue:
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Stloc, boolLocals![D(pc, code[pc + 1])]!);
                    break;
                case Op.LoadFalse:
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stloc, boolLocals![D(pc, code[pc + 1])]!);
                    break;
                case Op.LoadInt:
                    il.Emit(OpCodes.Ldc_R8, (double)code[pc + 2]);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.LoadConst:
                    il.Emit(OpCodes.Ldc_R8, t.Constants[code[pc + 2]].Num);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.Mov:
                {
                    int sw = U(pc, code[pc + 2]), dw = D(pc, code[pc + 1]);
                    if (hasBools && isBoolWeb[sw])
                    {
                        il.Emit(OpCodes.Ldloc, boolLocals![sw]!);
                        il.Emit(OpCodes.Stloc, boolLocals[dw]!);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldloc, dblLocals[sw]!);
                        il.Emit(OpCodes.Stloc, dblLocals[dw]!);
                    }
                    break;
                }
                case Op.Lt:
                case Op.Le:
                case Op.Gt:
                case Op.Ge:
                case Op.StrictEq:
                case Op.StrictNe:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 3])]!);
                    switch (op)
                    {
                        case Op.Lt: il.Emit(OpCodes.Clt); break;
                        case Op.Gt: il.Emit(OpCodes.Cgt); break;
                        case Op.Le: il.Emit(OpCodes.Cgt_Un); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); break;
                        case Op.Ge: il.Emit(OpCodes.Clt_Un); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); break;
                        case Op.StrictEq: il.Emit(OpCodes.Ceq); break;
                        case Op.StrictNe: il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); break;
                    }
                    il.Emit(OpCodes.Stloc, boolLocals![D(pc, code[pc + 1])]!);
                    break;
                case Op.Not:
                {
                    int sw = U(pc, code[pc + 2]), dw = D(pc, code[pc + 1]);
                    if (hasBools && isBoolWeb[sw])
                    {
                        il.Emit(OpCodes.Ldloc, boolLocals![sw]!);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ceq);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldloc, dblLocals[sw]!);
                        il.Emit(OpCodes.Call, IlMeta.Math_Abs);
                        il.Emit(OpCodes.Ldc_R8, 0.0);
                        il.Emit(OpCodes.Cgt);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ceq);
                    }
                    il.Emit(OpCodes.Stloc, boolLocals![dw]!);
                    break;
                }
                case Op.Add:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 3])]!);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.Sub:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 3])]!);
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.Mul:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 3])]!);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.Div:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 3])]!);
                    il.Emit(OpCodes.Div);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.Mod:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 3])]!);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitMod);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.Exp:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 3])]!);
                    il.Emit(OpCodes.Call, IlMeta.MathBuiltins_Pow);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.AddI:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Ldc_R8, (double)code[pc + 3]);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.SubI:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Ldc_R8, (double)code[pc + 3]);
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.Inc:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Ldc_R8, 1.0);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.Dec:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Ldc_R8, 1.0);
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.Neg:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Neg);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.Plus:
                case Op.ToNumeric:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.BitNot:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Call, IlMeta.Operations_DoubleToInt32);
                    il.Emit(OpCodes.Not);
                    il.Emit(OpCodes.Conv_R8);
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
                    break;
                case Op.BitAnd:
                case Op.BitOr:
                case Op.BitXor:
                case Op.Shl:
                case Op.Shr:
                case Op.UShr:
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
                    il.Emit(OpCodes.Call, IlMeta.Operations_DoubleToInt32);
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 3])]!);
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
                    il.Emit(OpCodes.Stloc, dblLocals[D(pc, code[pc + 1])]!);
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
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 1])]!);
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
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 1])]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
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
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 1])]!);
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 2])]!);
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
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 1])]!);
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

                case Op.JmpTrue:
                case Op.JmpFalse:
                {
                    int cw = U(pc, code[pc + 1]), target = code[pc + 2];
                    bool jmpTrue = op == Op.JmpTrue;
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    if (hasBools && isBoolWeb[cw])
                    {
                        il.Emit(OpCodes.Ldloc, boolLocals![cw]!);
                        il.Emit(jmpTrue ? OpCodes.Brtrue : OpCodes.Brfalse, lblTake);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldloc, dblLocals[cw]!);
                        il.Emit(OpCodes.Call, IlMeta.Math_Abs);
                        il.Emit(OpCodes.Ldc_R8, 0.0);
                        il.Emit(jmpTrue ? OpCodes.Bgt : OpCodes.Ble_Un, lblTake);
                    }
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
                    il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 1])]!);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Switch, swLabels);
                    break;
                }

                case Op.GetGlobal:
                {
                    int dst = code[pc + 1];
                    string gname = t.Constants[code[pc + 2]].AsStringUnchecked;
                    if (!string.IsNullOrEmpty(t.Name) && gname == t.Name)
                    {
                        globalSelfReg[dst] = (gname, code[pc + 3]);
                    }
                    else
                    {
                        EmitFastLoadGlobalMath(code[pc + 3], GetJsValWebLocal(D(pc, dst)));
                    }
                    break;
                }

                case Op.GetProp:
                {
                    int dst = code[pc + 1], objReg = code[pc + 2], propConst = code[pc + 3], propIcIdx = code[pc + 4];
                    mathPropNameByReg[dst] = t.Constants[propConst].AsStringUnchecked;
                    EmitFastLoadPropFromLocal(GetJsValWebLocal(U(pc, objReg)), propConst, propIcIdx, GetJsValWebLocal(D(pc, dst)));
                    break;
                }

                case Op.Call:
                {
                    int dstWeb = D(pc, code[pc + 1]), fnReg = code[pc + 2], thisReg = code[pc + 3], argStart = code[pc + 4], argc = code[pc + 5];
                    if (thisReg >= 0)
                    {
                        // Guarded Math.<prop>(...) via GetProp + Call!
                        EmitFastInvokeMathIntrinsic(pc, dstWeb, GetJsValWebLocal(U(pc, fnReg)), GetJsValWebLocal(U(pc, thisReg)), mathPropNameByReg[fnReg], argStart, argc);
                        break;
                    }
                    var (gname, icIdx) = globalSelfReg[fnReg];
                    var lblCheckCell = il.DefineLabel();
                    var lblSlowLookup = il.DefineLabel();
                    var lblDirectSelf = il.DefineLabel();
                    var lblFallbackCall = il.DefineLabel();
                    var lblDone = il.DefineLabel();

                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsClosure_Feedback);
                    il.Emit(OpCodes.Ldfld, IlMeta.Feedback_Ics);
                    il.EmitInt(icIdx);
                    il.Emit(OpCodes.Ldelema, typeof(IcEntry));
                    il.Emit(OpCodes.Stloc, locIc!);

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

                    il.MarkLabel(lblDirectSelf);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    for (int i = 0; i < argc; i++) il.Emit(OpCodes.Ldloc, dblLocals[U(pc, argStart + i)]!);
                    il.Emit(OpCodes.Ldarg, depthArgIdx);
                    il.Emit(OpCodes.Call, dm);
                    il.Emit(OpCodes.Stloc, dblLocals[dstWeb]!);
                    il.Emit(OpCodes.Br, lblDone);

                    il.MarkLabel(lblFallbackCall);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldloc, locJsVal);
                    for (int i = 0; i < argc; i++) il.Emit(OpCodes.Ldloc, dblLocals[U(pc, argStart + i)]!);
                    il.Emit(OpCodes.Call, argc switch
                    {
                        0 => IlMeta.Vm_JitCallFallbackD0,
                        1 => IlMeta.Vm_JitCallFallbackD1,
                        2 => IlMeta.Vm_JitCallFallbackD2,
                        3 => IlMeta.Vm_JitCallFallbackD3,
                        _ => IlMeta.Vm_JitCallFallbackD4,
                    });
                    il.Emit(OpCodes.Stloc, dblLocals[dstWeb]!);

                    il.MarkLabel(lblDone);
                    break;
                }

                case Op.CallMethod:
                {
                    int dstWeb = D(pc, code[pc + 1]), objReg = code[pc + 2], propConst = code[pc + 3], propIcIdx = code[pc + 4], argStart = code[pc + 5], argc = code[pc + 6];
                    var mathLocal = GetJsValWebLocal(U(pc, objReg));
                    EmitFastLoadPropFromLocal(mathLocal, propConst, propIcIdx, locJsVal2);
                    EmitFastInvokeMathIntrinsic(pc, dstWeb, locJsVal2, mathLocal, t.Constants[propConst].AsStringUnchecked, argStart, argc);
                    break;
                }

                case Op.Ret:
                    if (returnsBool) il.Emit(OpCodes.Ldloc, boolLocals![U(pc, code[pc + 1])]!);
                    else il.Emit(OpCodes.Ldloc, dblLocals[U(pc, code[pc + 1])]!);
                    il.Emit(OpCodes.Ret);
                    break;
            }
            pc += len;
        }

        if (returnsBool)
        {
            return pCount == 1
                ? dm.CreateDelegate<JsJitFastB1>()
                : dm.CreateDelegate<JsJitFastB2>();
        }
        return pCount switch
        {
            0 => dm.CreateDelegate<JsJitFastD0>(),
            1 => dm.CreateDelegate<JsJitFastD1>(),
            2 => dm.CreateDelegate<JsJitFastD2>(),
            3 => dm.CreateDelegate<JsJitFastD3>(),
            _ => dm.CreateDelegate<JsJitFastD4>(),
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
    // 2. Tier 2 Web-Promoted Optimizing JIT Compiler
    // =========================================================================

    private static JsJitEntry CompileTier2(FunctionTemplate t, BytecodeAnalysis a, JsJitOptions options, Delegate? fastCall)
    {
        if (fastCall != null && (a.FastCallSelfRecursive || a.LoopHeaders.Count == 0))
            return CompileFastCallEntryWrapper(t, a, fastCall);

        var dm = new DynamicMethod(
            name: "Jaunt_T2_" + (string.IsNullOrEmpty(t.Name) ? "anon" : t.Name),
            returnType: typeof(JsValue),
            parameterTypes: new[] { typeof(Vm), typeof(Frame) },
            owner: typeof(Vm),
            skipVisibility: true);

        var il = dm.GetILGenerator();
        var code = t.Code;
        int regCount = t.RegisterCount;
        int webCount = a.WebCount;
        bool isStrict = t.IsStrict;
        bool hasHandlers = t.Handlers.Length > 0;
        var kinds = a.WebKinds;
        var origRegs = a.WebOrigReg;

        // ---- Locals
        var locR0 = il.DeclareLocal(typeof(JsValue).MakeByRefType());
        var locIcs = t.IcCount > 0 ? il.DeclareLocal(typeof(IcEntry[])) : null;
        var locIc = t.IcCount > 0 ? il.DeclareLocal(typeof(IcEntry).MakeByRefType()) : null;
        var locK = t.Constants.Length > 0 ? il.DeclareLocal(typeof(JsValue[])) : null;
        var locInt = il.DeclareLocal(typeof(int));
        var locInt2 = il.DeclareLocal(typeof(int));
        var locLong = il.DeclareLocal(typeof(long));
        var locDbl = il.DeclareLocal(typeof(double));
        var locDbl2 = il.DeclareLocal(typeof(double));
        var locBool = il.DeclareLocal(typeof(bool));
        var locObj = il.DeclareLocal(typeof(object));
        var locJsObj = il.DeclareLocal(typeof(JsObject));
        var locJsArr = il.DeclareLocal(typeof(JsArray));
        var locArrItems = il.DeclareLocal(typeof(JsValue[]));
        var locClosure = il.DeclareLocal(typeof(JsClosure));
        var locBuiltin = il.DeclareLocal(typeof(JsBuiltin));
        var locJsVal = il.DeclareLocal(typeof(JsValue));
        var locJsVal2 = il.DeclareLocal(typeof(JsValue));
        var locEnv = il.DeclareLocal(typeof(Env));
        var locDeoptPc = il.DeclareLocal(typeof(int));
        var locRet = hasHandlers ? il.DeclareLocal(typeof(JsValue)) : null;
        var locMySp = hasHandlers ? il.DeclareLocal(typeof(int)) : null;
        var locHandlerPc = hasHandlers ? il.DeclareLocal(typeof(int)) : null;
        var fastCallLocals = new Dictionary<Type, LocalBuilder>();

        // Promoted unboxed CLR locals per Web: Int32 -> int, Double -> double!
        var unboxed = new LocalBuilder?[webCount];
        for (int w = 0; w < webCount; w++)
        {
            if (kinds[w] == RegKind.Int32) unboxed[w] = il.DeclareLocal(typeof(int));
            else if (kinds[w] == RegKind.Double) unboxed[w] = il.DeclareLocal(typeof(double));
        }

        // Labels for reachable instruction PCs
        var labels = new Dictionary<int, Label>(code.Length / 3 + 4);
        for (int pc = 0; pc < code.Length; pc += OpInfo.Length(code, pc))
        {
            if (a.Reachable.Contains(pc))
                labels[pc] = il.DefineLabel();
        }

        var handlerTargets = hasHandlers ? new SortedSet<int>() : null;
        if (hasHandlers)
        {
            foreach (var h in t.Handlers)
                if (labels.ContainsKey(h.Target))
                    handlerTargets!.Add(h.Target);
        }

        var lblDeoptCommon = il.DefineLabel();
        var lblDeoptNoSpill = il.DefineLabel();
        var lblResumeNoDeopt = il.DefineLabel();
        var lblTryTop = hasHandlers ? il.DefineLabel() : default;
        var lblLocalUnwind = hasHandlers ? il.DefineLabel() : default;
        var lblAfterCatch = hasHandlers ? il.DefineLabel() : default;
        var lblExitReturn = hasHandlers ? il.DefineLabel() : default;
        var lblDeoptOutsideTry = hasHandlers ? il.DefineLabel() : default;
        var lblResumeOutsideTry = hasHandlers ? il.DefineLabel() : default;

        // Cold per-PC live-only deopt stub registries (emitted out-of-line at end of method)
        var deoptStubs = new Dictionary<int, Label>();
        var deoptWithValStubs = new Dictionary<(int NextPc, int DstWeb, int DstReg), Label>();
        var customDeoptStubs = new List<(Label Stub, int NextPc, HashSet<int> SkipWebs)>();

        Label GetDeoptStub(int deoptPc)
        {
            if (!deoptStubs.TryGetValue(deoptPc, out var lbl))
            {
                lbl = il.DefineLabel();
                deoptStubs[deoptPc] = lbl;
            }
            return lbl;
        }

        Label GetDeoptWithValStub(int nextPc, int dstWeb, int dstReg)
        {
            var key = (nextPc, dstWeb, dstReg);
            if (!deoptWithValStubs.TryGetValue(key, out var lbl))
            {
                lbl = il.DefineLabel();
                deoptWithValStubs[key] = lbl;
            }
            return lbl;
        }

        void EmitReturnFromStack()
        {
            if (hasHandlers)
            {
                il.Emit(OpCodes.Stloc, locRet!);
                il.Emit(OpCodes.Leave, lblExitReturn);
            }
            else
            {
                il.Emit(OpCodes.Ret);
            }
        }

        // ---- Prologue: r0, ics, k, mySp, handlerPc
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
        if (hasHandlers)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, IlMeta.Vm_Sp);
            il.Emit(OpCodes.Stloc, locMySp!);
            il.EmitInt(-1);
            il.Emit(OpCodes.Stloc, locHandlerPc!);

            il.MarkLabel(lblTryTop);
            il.BeginExceptionBlock();

            if (handlerTargets!.Count > 0)
            {
                var lblNotHandlerResume = il.DefineLabel();
                il.Emit(OpCodes.Ldloc, locHandlerPc!);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Blt, lblNotHandlerResume);
                il.Emit(OpCodes.Ldloc, locHandlerPc!);
                il.Emit(OpCodes.Stloc, locInt);
                il.EmitInt(-1);
                il.Emit(OpCodes.Stloc, locHandlerPc!);
                foreach (int ht in handlerTargets)
                {
                    il.Emit(OpCodes.Ldloc, locInt);
                    il.EmitInt(ht);
                    il.Emit(OpCodes.Beq, labels[ht]);
                }
                il.Emit(OpCodes.Br, lblResumeNoDeopt);
                il.MarkLabel(lblNotHandlerResume);
            }
        }

        // ---- OSR entry check (f.Pc != 0): live-only web unboxing per loop header!
        {
            var lblNormalEntry = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, IlMeta.Frame_Pc);
            il.Emit(OpCodes.Brfalse, lblNormalEntry);

            if (a.LoopHeaders.Count > 0)
            {
                var osrLabels = new Dictionary<int, Label>(a.LoopHeaders.Count);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldfld, IlMeta.Frame_Pc);
                il.Emit(OpCodes.Stloc, locInt);
                foreach (int lh in a.LoopHeaders)
                {
                    if (!labels.ContainsKey(lh)) continue;
                    var lOsr = il.DefineLabel();
                    osrLabels[lh] = lOsr;
                    il.Emit(OpCodes.Ldloc, locInt);
                    il.EmitInt(lh);
                    il.Emit(OpCodes.Beq, lOsr);
                }
                il.Emit(OpCodes.Br, lblResumeNoDeopt);

                foreach (var (lh, lOsr) in osrLabels)
                {
                    il.MarkLabel(lOsr);
                    foreach (int w in a.GetLivePromotedWebs(lh))
                    {
                        int r = origRegs[w];
                        if (kinds[w] == RegKind.Int32)
                            EmitUnboxInt32Guard(il, locR0, r, unboxed[w]!, locDbl, locInt, lblDeoptNoSpill);
                        else
                            EmitUnboxDoubleGuard(il, locR0, r, unboxed[w]!, lblDeoptNoSpill);
                    }
                    il.Emit(OpCodes.Br, labels[lh]);
                }
            }
            else
            {
                il.Emit(OpCodes.Br, lblResumeNoDeopt);
            }

            il.MarkLabel(lblNormalEntry);
        }

        // ---- Normal entry (f.Pc == 0): unbox promoted parameter webs from r0[0..ParamCount)
        for (int p = 0; p < t.ParamCount; p++)
        {
            int pw = a.ParamEntryWeb(p);
            if (kinds[pw] == RegKind.Int32)
                EmitUnboxInt32Guard(il, locR0, p, unboxed[pw]!, locDbl, locInt, lblDeoptNoSpill);
            else if (kinds[pw] == RegKind.Double)
                EmitUnboxDoubleGuard(il, locR0, p, unboxed[pw]!, lblDeoptNoSpill);
        }

        // ---- Helper lambdas operating on Web IDs
        int U(int pc, int reg) => a.UseWeb(pc, reg);
        int D(int pc, int reg) => a.DefWeb(pc, reg);

        bool IsInt32Web(int web, out int constVal, out bool isConst)
        {
            if (a.TryGetConstInt32Web(web, out constVal)) { isConst = true; return true; }
            if (kinds[web] == RegKind.Int32) { constVal = 0; isConst = false; return true; }
            constVal = 0; isConst = false; return false;
        }

        bool IsNumericWeb(int web) =>
            kinds[web] <= RegKind.Double || a.TryGetConstInt32Web(web, out _) || a.TryGetConstDoubleWeb(web, out _);

        void EmitLoadWebAsDouble(int web)
        {
            if (a.TryGetConstDoubleWeb(web, out double dv)) il.Emit(OpCodes.Ldc_R8, dv);
            else if (a.TryGetConstInt32Web(web, out int cv)) il.Emit(OpCodes.Ldc_R8, (double)cv);
            else if (kinds[web] == RegKind.Double) il.Emit(OpCodes.Ldloc, unboxed[web]!);
            else if (kinds[web] == RegKind.Int32) { il.Emit(OpCodes.Ldloc, unboxed[web]!); il.Emit(OpCodes.Conv_R8); }
            else { il.EmitRegAddr(locR0, origRegs[web]); il.EmitLoadNumberFromAddr(); }
        }

        void EmitLoadWebAsInt32(int web)
        {
            if (a.TryGetConstInt32Web(web, out int cv)) il.EmitInt(cv);
            else if (kinds[web] == RegKind.Int32) il.Emit(OpCodes.Ldloc, unboxed[web]!);
            else if (kinds[web] == RegKind.Double) { il.Emit(OpCodes.Ldloc, unboxed[web]!); il.Emit(OpCodes.Call, IlMeta.Operations_DoubleToInt32); }
            else { il.EmitRegAddr(locR0, origRegs[web]); il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits); il.Emit(OpCodes.Call, IlMeta.Operations_NumberBitsToInt32); }
        }

        void MaterializeWebToMemory(int web)
        {
            if ((uint)web >= (uint)webCount) return;
            int reg = origRegs[web];
            if (kinds[web] == RegKind.Int32)
            {
                il.EmitRegAddr(locR0, reg);
                il.Emit(OpCodes.Ldloc, unboxed[web]!);
                il.Emit(OpCodes.Conv_R8);
                il.EmitStoreNumberToAddr();
            }
            else if (kinds[web] == RegKind.Double)
            {
                il.EmitRegAddr(locR0, reg);
                il.Emit(OpCodes.Ldloc, unboxed[web]!);
                il.EmitStoreNumberToAddr();
            }
        }

        bool IsImmediateRetOf(int pc, int len, int dstReg)
        {
            int nextPc = pc + len;
            return nextPc < code.Length && a.Reachable.Contains(nextPc) && !a.JumpTargets.Contains(nextPc)
                && (Op)code[nextPc] == Op.Ret && code[nextPc + 1] == dstReg;
        }

        void EmitStoreBoxedResultIntoDst(int pc, int dstWeb, int dstReg, LocalBuilder srcValLocal)
        {
            int len = OpInfo.Length(code, pc);
            if (IsImmediateRetOf(pc, len, dstReg))
            {
                il.Emit(OpCodes.Ldloc, srcValLocal);
                EmitReturnFromStack();
                return;
            }
            if (kinds[dstWeb] == RegKind.Boxed)
            {
                il.EmitRegAddr(locR0, dstReg);
                il.Emit(OpCodes.Ldloca, srcValLocal);
                il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
            }
            else if (kinds[dstWeb] == RegKind.Double)
            {
                var lblOk = il.DefineLabel();
                il.Emit(OpCodes.Ldloca, srcValLocal);
                il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                il.Emit(OpCodes.Ldc_I8, 15L);
                il.Emit(OpCodes.Bgt_Un_S, lblOk);
                if (!ReferenceEquals(srcValLocal, locJsVal)) { il.Emit(OpCodes.Ldloc, srcValLocal); il.Emit(OpCodes.Stloc, locJsVal); }
                il.Emit(OpCodes.Br, GetDeoptWithValStub(pc + len, dstWeb, dstReg));
                il.MarkLabel(lblOk);
                il.Emit(OpCodes.Ldloca, srcValLocal);
                il.EmitLoadNumberFromAddr();
                il.Emit(OpCodes.Stloc, unboxed[dstWeb]!);
            }
            else // Int32
            {
                var lblFail = il.DefineLabel();
                var lblOk = il.DefineLabel();
                il.Emit(OpCodes.Ldloca, srcValLocal);
                il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                il.Emit(OpCodes.Ldc_I8, 15L);
                il.Emit(OpCodes.Ble_Un_S, lblFail);
                il.Emit(OpCodes.Ldloca, srcValLocal);
                il.EmitLoadNumberFromAddr();
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, locDbl);
                il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, locInt);
                il.Emit(OpCodes.Conv_R8);
                il.Emit(OpCodes.Ldloc, locDbl);
                il.Emit(OpCodes.Bne_Un_S, lblFail);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Brtrue_S, lblOk);
                il.Emit(OpCodes.Ldloc, locDbl);
                il.Emit(OpCodes.Call, IlMeta.BitConverter_DoubleToInt64Bits);
                il.Emit(OpCodes.Brfalse_S, lblOk);
                il.MarkLabel(lblFail);
                if (!ReferenceEquals(srcValLocal, locJsVal)) { il.Emit(OpCodes.Ldloc, srcValLocal); il.Emit(OpCodes.Stloc, locJsVal); }
                il.Emit(OpCodes.Br, GetDeoptWithValStub(pc + len, dstWeb, dstReg));
                il.MarkLabel(lblOk);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Stloc, unboxed[dstWeb]!);
            }
        }

        void EmitStoreDoubleIntoDst(int pc, int dstWeb, int dstReg)
        {
            if (kinds[dstWeb] == RegKind.Double)
            {
                il.Emit(OpCodes.Stloc, unboxed[dstWeb]!);
            }
            else if (kinds[dstWeb] == RegKind.Boxed)
            {
                il.Emit(OpCodes.Stloc, locDbl);
                il.EmitRegAddr(locR0, dstReg);
                il.Emit(OpCodes.Ldloc, locDbl);
                il.EmitStoreNumberToAddr();
            }
            else // Int32
            {
                il.Emit(OpCodes.Newobj, IlMeta.JsValue_CtorDouble);
                il.Emit(OpCodes.Stloc, locJsVal);
                EmitStoreBoxedResultIntoDst(pc, dstWeb, dstReg, locJsVal);
            }
        }

        var regKnownPropName = new string?[regCount];

        // ---- Main instruction emission loop
        for (int pc = 0; pc < code.Length;)
        {
            int len = OpInfo.Length(code, pc);
            if (!a.Reachable.Contains(pc)) { pc += len; continue; }
            il.MarkLabel(labels[pc]);
            if (a.JumpTargets.Contains(pc)) Array.Clear(regKnownPropName);
            var op = (Op)code[pc];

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
                    int dstReg = code[pc + 1], imm = code[pc + 2];
                    int dw = D(pc, dstReg);
                    if (kinds[dw] == RegKind.Int32) { il.EmitInt(imm); il.Emit(OpCodes.Stloc, unboxed[dw]!); }
                    else if (kinds[dw] == RegKind.Double) { il.Emit(OpCodes.Ldc_R8, (double)imm); il.Emit(OpCodes.Stloc, unboxed[dw]!); }
                    else { il.EmitRegAddr(locR0, dstReg); il.Emit(OpCodes.Ldc_R8, (double)imm); il.EmitStoreNumberToAddr(); }
                    break;
                }

                case Op.LoadConst:
                {
                    int dstReg = code[pc + 1], kIdx = code[pc + 2];
                    int dw = D(pc, dstReg);
                    if (kinds[dw] == RegKind.Int32) { il.EmitInt((int)t.Constants[kIdx].Num); il.Emit(OpCodes.Stloc, unboxed[dw]!); }
                    else if (kinds[dw] == RegKind.Double) { il.Emit(OpCodes.Ldc_R8, t.Constants[kIdx].Num); il.Emit(OpCodes.Stloc, unboxed[dw]!); }
                    else { il.EmitRegAddr(locR0, dstReg); il.EmitConstAddr(locK!, kIdx); il.Emit(OpCodes.Call, IlMeta.JsValue_Store); }
                    break;
                }

                case Op.Mov:
                {
                    int dstReg = code[pc + 1], srcReg = code[pc + 2];
                    int dw = D(pc, dstReg), sw = U(pc, srcReg);
                    var kd = kinds[dw];
                    if (kd == RegKind.Int32 && IsInt32Web(sw, out int cv, out bool isConst))
                    {
                        if (isConst) il.EmitInt(cv);
                        else if (dw != sw) il.Emit(OpCodes.Ldloc, unboxed[sw]!);
                        if (isConst || dw != sw) il.Emit(OpCodes.Stloc, unboxed[dw]!);
                    }
                    else if (kd == RegKind.Double && IsNumericWeb(sw))
                    {
                        if (dw != sw)
                        {
                            EmitLoadWebAsDouble(sw);
                            il.Emit(OpCodes.Stloc, unboxed[dw]!);
                        }
                    }
                    else if (kd == RegKind.Boxed && IsNumericWeb(sw))
                    {
                        il.EmitRegAddr(locR0, dstReg);
                        EmitLoadWebAsDouble(sw);
                        il.EmitStoreNumberToAddr();
                    }
                    else if (kd == RegKind.Boxed && kinds[sw] == RegKind.Boxed)
                    {
                        if (dstReg != srcReg)
                        {
                            il.EmitRegAddr(locR0, dstReg);
                            il.EmitRegAddr(locR0, srcReg);
                            il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                        }
                    }
                    else
                    {
                        il.EmitRegAddr(locR0, srcReg);
                        il.Emit(OpCodes.Ldobj, typeof(JsValue));
                        il.Emit(OpCodes.Stloc, locJsVal);
                        EmitStoreBoxedResultIntoDst(pc, dw, dstReg, locJsVal);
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

                case Op.ArgCount:
                {
                    int dstReg = code[pc + 1], dw = D(pc, dstReg);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, IlMeta.Frame_Argc);
                    if (kinds[dw] == RegKind.Int32) il.Emit(OpCodes.Stloc, unboxed[dw]!);
                    else if (kinds[dw] == RegKind.Double) { il.Emit(OpCodes.Conv_R8); il.Emit(OpCodes.Stloc, unboxed[dw]!); }
                    else { il.Emit(OpCodes.Conv_R8); il.Emit(OpCodes.Stloc, locDbl); il.EmitRegAddr(locR0, dstReg); il.Emit(OpCodes.Ldloc, locDbl); il.EmitStoreNumberToAddr(); }
                    break;
                }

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
                    if (hasHandlers)
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Call, IlMeta.Vm_ThisTdzError);
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblLocalUnwind);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitThrowThisTdz);
                    }
                    il.MarkLabel(lblNotEmpty);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldloc, locJsVal);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;
                }

                // -------------------------------------------------- UNBOXED ARITHMETIC
                case Op.Inc:
                case Op.Dec:
                {
                    int dstReg = code[pc + 1], srcReg = code[pc + 2];
                    int dw = D(pc, dstReg), sw = U(pc, srcReg);
                    bool isInc = op == Op.Inc;
                    if (kinds[dw] == RegKind.Int32 && IsInt32Web(sw, out int cv, out bool swConst))
                    {
                        bool noOverflow = a.WebOnlyBitwiseTruncated[dw]
                            || (isInc && a.WebSafeInt32Counter[dw] && dw == sw)
                            || (!isInc && a.WebSafeInt32Counter[sw] && dw != sw);
                        if (noOverflow)
                        {
                            if (swConst) il.EmitInt(cv); else il.Emit(OpCodes.Ldloc, unboxed[sw]!);
                            il.Emit(OpCodes.Ldc_I4_1);
                            il.Emit(isInc ? OpCodes.Add : OpCodes.Sub);
                            il.Emit(OpCodes.Stloc, unboxed[dw]!);
                        }
                        else
                        {
                            if (swConst) il.EmitInt(cv); else il.Emit(OpCodes.Ldloc, unboxed[sw]!);
                            il.Emit(OpCodes.Ldc_I4, isInc ? int.MaxValue : int.MinValue);
                            il.Emit(OpCodes.Beq, GetDeoptStub(pc));
                            if (swConst) il.EmitInt(cv); else il.Emit(OpCodes.Ldloc, unboxed[sw]!);
                            il.Emit(OpCodes.Ldc_I4_1);
                            il.Emit(isInc ? OpCodes.Add : OpCodes.Sub);
                            il.Emit(OpCodes.Stloc, unboxed[dw]!);
                        }
                    }
                    else if (kinds[dw] == RegKind.Double && IsNumericWeb(sw))
                    {
                        EmitLoadWebAsDouble(sw);
                        il.Emit(OpCodes.Ldc_R8, 1.0);
                        il.Emit(isInc ? OpCodes.Add : OpCodes.Sub);
                        il.Emit(OpCodes.Stloc, unboxed[dw]!);
                    }
                    else
                    {
                        MaterializeWebToMemory(sw);
                        EmitBoxedUnary(il, pc, dstReg, srcReg, locR0, isInc ? static g => { g.Emit(OpCodes.Ldc_R8, 1.0); g.Emit(OpCodes.Add); } : static g => { g.Emit(OpCodes.Ldc_R8, 1.0); g.Emit(OpCodes.Sub); }, isInc ? IlMeta.Vm_JitIncSlow : IlMeta.Vm_JitDecSlow);
                    }
                    break;
                }

                case Op.AddI:
                case Op.SubI:
                {
                    int dstReg = code[pc + 1], srcReg = code[pc + 2], imm = code[pc + 3];
                    int dw = D(pc, dstReg), sw = U(pc, srcReg);
                    bool isAdd = op == Op.AddI;
                    if (kinds[dw] == RegKind.Int32 && IsInt32Web(sw, out int cv, out bool swConst))
                    {
                        long signedDelta = isAdd ? (long)imm : -(long)imm;
                        bool noOverflow = a.WebOnlyBitwiseTruncated[dw]
                            || (isAdd && a.WebSafeInt32Counter[dw] && dw == sw)
                            || (a.WebSafeInt32Counter[sw] && signedDelta >= -1024 && signedDelta <= 0)
                            || (a.WebSafeInt32CounterMargin[sw] && signedDelta >= -1024 && signedDelta <= 1024);
                        if (noOverflow)
                        {
                            if (swConst) il.EmitInt(cv); else il.Emit(OpCodes.Ldloc, unboxed[sw]!);
                            il.EmitInt(imm);
                            il.Emit(isAdd ? OpCodes.Add : OpCodes.Sub);
                            il.Emit(OpCodes.Stloc, unboxed[dw]!);
                        }
                        else
                        {
                            if (swConst) il.Emit(OpCodes.Ldc_I8, (long)cv);
                            else { il.Emit(OpCodes.Ldloc, unboxed[sw]!); il.Emit(OpCodes.Conv_I8); }
                            il.Emit(OpCodes.Ldc_I8, (long)imm);
                            il.Emit(isAdd ? OpCodes.Add : OpCodes.Sub);
                            il.Emit(OpCodes.Stloc, locLong);
                            il.Emit(OpCodes.Ldloc, locLong);
                            il.Emit(OpCodes.Conv_I4);
                            il.Emit(OpCodes.Conv_I8);
                            il.Emit(OpCodes.Ldloc, locLong);
                            il.Emit(OpCodes.Bne_Un, GetDeoptStub(pc));
                            il.Emit(OpCodes.Ldloc, locLong);
                            il.Emit(OpCodes.Conv_I4);
                            il.Emit(OpCodes.Stloc, unboxed[dw]!);
                        }
                    }
                    else if (kinds[dw] == RegKind.Double && IsNumericWeb(sw))
                    {
                        EmitLoadWebAsDouble(sw);
                        il.Emit(OpCodes.Ldc_R8, (double)imm);
                        il.Emit(isAdd ? OpCodes.Add : OpCodes.Sub);
                        il.Emit(OpCodes.Stloc, unboxed[dw]!);
                    }
                    else
                    {
                        MaterializeWebToMemory(sw);
                        EmitBoxedImmArith(il, pc, op, dstReg, srcReg, imm, locR0);
                    }
                    break;
                }

                case Op.Add:
                case Op.Sub:
                case Op.Mul:
                {
                    int dstReg = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    int dw = D(pc, dstReg), wa = U(pc, ra), wb = U(pc, rb);
                    if (kinds[dw] == RegKind.Int32
                        && IsInt32Web(wa, out int caVal, out bool raConst)
                        && IsInt32Web(wb, out int cbVal, out bool rbConst))
                    {
                        bool wrappingBitwise = a.WebOnlyBitwiseTruncated[dw]
                            && (op != Op.Mul
                                || (raConst && Math.Abs((long)caVal) <= (1 << 20) && !a.WebOnlyBitwiseTruncated[wb])
                                || (rbConst && Math.Abs((long)cbVal) <= (1 << 20) && !a.WebOnlyBitwiseTruncated[wa]));
                        if (wrappingBitwise)
                        {
                            // Exact wrapping 32-bit add/sub/small-mul feeding bitwise truncation (`(a + b) | 0` in SHA-256 / codecs!)
                            if (raConst) il.EmitInt(caVal); else il.Emit(OpCodes.Ldloc, unboxed[wa]!);
                            if (rbConst) il.EmitInt(cbVal); else il.Emit(OpCodes.Ldloc, unboxed[wb]!);
                            il.Emit(op == Op.Add ? OpCodes.Add : op == Op.Sub ? OpCodes.Sub : OpCodes.Mul);
                            il.Emit(OpCodes.Stloc, unboxed[dw]!);
                        }
                        else
                        {
                            var lblDeopt = GetDeoptStub(pc);
                            if (raConst) il.Emit(OpCodes.Ldc_I8, (long)caVal);
                            else { il.Emit(OpCodes.Ldloc, unboxed[wa]!); il.Emit(OpCodes.Conv_I8); }
                            if (rbConst) il.Emit(OpCodes.Ldc_I8, (long)cbVal);
                            else { il.Emit(OpCodes.Ldloc, unboxed[wb]!); il.Emit(OpCodes.Conv_I8); }
                            il.Emit(op == Op.Add ? OpCodes.Add : op == Op.Sub ? OpCodes.Sub : OpCodes.Mul);
                            il.Emit(OpCodes.Stloc, locLong);
                            il.Emit(OpCodes.Ldloc, locLong);
                            il.Emit(OpCodes.Conv_I4);
                            il.Emit(OpCodes.Conv_I8);
                            il.Emit(OpCodes.Ldloc, locLong);
                            il.Emit(OpCodes.Bne_Un, lblDeopt);
                            if (op == Op.Mul && !(rbConst && cbVal > 0 && (a.WebSafeInt32Counter[wa] || (raConst && caVal >= 0)))
                                             && !(raConst && caVal > 0 && (a.WebSafeInt32Counter[wb] || (rbConst && cbVal >= 0))))
                            {
                                var lblNotNegZero = il.DefineLabel();
                                il.Emit(OpCodes.Ldloc, locLong);
                                il.Emit(OpCodes.Conv_I4);
                                il.Emit(OpCodes.Brtrue_S, lblNotNegZero);
                                if (rbConst && cbVal > 0 && !raConst)
                                {
                                    il.Emit(OpCodes.Ldloc, unboxed[wa]!);
                                    il.Emit(OpCodes.Ldc_I4_0);
                                    il.Emit(OpCodes.Blt, lblDeopt);
                                }
                                else if (raConst && caVal > 0 && !rbConst)
                                {
                                    il.Emit(OpCodes.Ldloc, unboxed[wb]!);
                                    il.Emit(OpCodes.Ldc_I4_0);
                                    il.Emit(OpCodes.Blt, lblDeopt);
                                }
                                else
                                {
                                    EmitLoadWebAsInt32(wa);
                                    EmitLoadWebAsInt32(wb);
                                    il.Emit(OpCodes.Or);
                                    il.Emit(OpCodes.Ldc_I4_0);
                                    il.Emit(OpCodes.Blt, lblDeopt);
                                }
                                il.MarkLabel(lblNotNegZero);
                            }
                            il.Emit(OpCodes.Ldloc, locLong);
                            il.Emit(OpCodes.Conv_I4);
                            il.Emit(OpCodes.Stloc, unboxed[dw]!);
                        }
                    }
                    else if (kinds[dw] == RegKind.Double && IsNumericWeb(wa) && IsNumericWeb(wb))
                    {
                        EmitLoadWebAsDouble(wa);
                        EmitLoadWebAsDouble(wb);
                        il.Emit(op == Op.Add ? OpCodes.Add : op == Op.Sub ? OpCodes.Sub : OpCodes.Mul);
                        il.Emit(OpCodes.Stloc, unboxed[dw]!);
                    }
                    else
                    {
                        MaterializeWebToMemory(wa);
                        MaterializeWebToMemory(wb);
                        EmitBoxedBinaryArith(il, pc, op, dstReg, ra, rb, locR0);
                    }
                    break;
                }

                case Op.Div:
                case Op.Exp:
                {
                    int dstReg = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    int dw = D(pc, dstReg), wa = U(pc, ra), wb = U(pc, rb);
                    if (kinds[dw] == RegKind.Double && IsNumericWeb(wa) && IsNumericWeb(wb))
                    {
                        EmitLoadWebAsDouble(wa);
                        EmitLoadWebAsDouble(wb);
                        if (op == Op.Div) il.Emit(OpCodes.Div);
                        else il.Emit(OpCodes.Call, IlMeta.MathBuiltins_Pow);
                        il.Emit(OpCodes.Stloc, unboxed[dw]!);
                    }
                    else
                    {
                        MaterializeWebToMemory(wa);
                        MaterializeWebToMemory(wb);
                        EmitBoxedBinaryArith(il, pc, op, dstReg, ra, rb, locR0);
                    }
                    break;
                }

                case Op.Mod:
                {
                    int dstReg = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    int dw = D(pc, dstReg), wa = U(pc, ra), wb = U(pc, rb);
                    if (kinds[dw] == RegKind.Int32
                        && IsInt32Web(wa, out int caVal, out bool raConst)
                        && IsInt32Web(wb, out int cbVal, out bool rbConst))
                    {
                        bool raNonNeg = a.WebSafeInt32Counter[wa] || (raConst && caVal >= 0);
                        bool rbPosConst = rbConst && cbVal > 0;
                        var lblDeopt = GetDeoptStub(pc);
                        if (!raNonNeg)
                        {
                            EmitLoadWebAsInt32(wa);
                            il.Emit(OpCodes.Ldc_I4_0);
                            il.Emit(OpCodes.Blt, lblDeopt);
                        }
                        if (!rbPosConst)
                        {
                            EmitLoadWebAsInt32(wb);
                            il.Emit(OpCodes.Ldc_I4_0);
                            il.Emit(OpCodes.Ble, lblDeopt);
                        }
                        EmitLoadWebAsInt32(wa);
                        if (rbPosConst) il.EmitInt(cbVal);
                        else EmitLoadWebAsInt32(wb);
                        il.Emit(OpCodes.Rem);
                        il.Emit(OpCodes.Stloc, unboxed[dw]!);
                    }
                    else if (kinds[dw] == RegKind.Double && IsNumericWeb(wa) && IsNumericWeb(wb))
                    {
                        EmitLoadWebAsDouble(wa);
                        EmitLoadWebAsDouble(wb);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitMod);
                        il.Emit(OpCodes.Stloc, unboxed[dw]!);
                    }
                    else
                    {
                        MaterializeWebToMemory(wa);
                        MaterializeWebToMemory(wb);
                        EmitBoxedBinaryArith(il, pc, op, dstReg, ra, rb, locR0);
                    }
                    break;
                }

                case Op.BitAnd:
                case Op.BitOr:
                case Op.BitXor:
                case Op.Shl:
                case Op.Shr:
                {
                    int dstReg = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    int dw = D(pc, dstReg), wa = U(pc, ra), wb = U(pc, rb);
                    if (kinds[dw] <= RegKind.Double && IsNumericWeb(wa) && IsNumericWeb(wb))
                    {
                        EmitLoadWebAsInt32(wa);
                        if ((op == Op.Shl || op == Op.Shr) && a.TryGetConstInt32Web(wb, out int sh))
                        {
                            if ((sh & 31) != 0)
                            {
                                il.EmitInt(sh & 31);
                                il.Emit(op == Op.Shl ? OpCodes.Shl : OpCodes.Shr);
                            }
                        }
                        else if (op == Op.BitOr && a.TryGetConstInt32Web(wb, out int orImm) && orImm == 0)
                        {
                            // `x | 0` -> already converted to Int32 by EmitLoadWebAsInt32(wa)!
                        }
                        else
                        {
                            EmitLoadWebAsInt32(wb);
                            switch (op)
                            {
                                case Op.BitAnd: il.Emit(OpCodes.And); break;
                                case Op.BitOr: il.Emit(OpCodes.Or); break;
                                case Op.BitXor: il.Emit(OpCodes.Xor); break;
                                case Op.Shl: il.EmitInt(31); il.Emit(OpCodes.And); il.Emit(OpCodes.Shl); break;
                                case Op.Shr: il.EmitInt(31); il.Emit(OpCodes.And); il.Emit(OpCodes.Shr); break;
                            }
                        }
                        if (kinds[dw] == RegKind.Int32) il.Emit(OpCodes.Stloc, unboxed[dw]!);
                        else { il.Emit(OpCodes.Conv_R8); il.Emit(OpCodes.Stloc, unboxed[dw]!); }
                    }
                    else
                    {
                        MaterializeWebToMemory(wa);
                        MaterializeWebToMemory(wb);
                        EmitBoxedBinaryBitwise(il, pc, op, dstReg, ra, rb, locR0);
                    }
                    break;
                }

                case Op.UShr:
                {
                    int dstReg = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    int dw = D(pc, dstReg), wa = U(pc, ra), wb = U(pc, rb);
                    if (kinds[dw] == RegKind.Int32 && IsNumericWeb(wa) && a.TryGetConstInt32Web(wb, out int sh) && (sh & 31) >= 1)
                    {
                        EmitLoadWebAsInt32(wa);
                        il.EmitInt(sh & 31);
                        il.Emit(OpCodes.Shr_Un);
                        il.Emit(OpCodes.Stloc, unboxed[dw]!);
                    }
                    else if (kinds[dw] == RegKind.Double && IsNumericWeb(wa) && IsNumericWeb(wb))
                    {
                        EmitLoadWebAsInt32(wa);
                        if (a.TryGetConstInt32Web(wb, out int sh2))
                        {
                            if ((sh2 & 31) != 0)
                            {
                                il.EmitInt(sh2 & 31);
                                il.Emit(OpCodes.Shr_Un);
                            }
                        }
                        else
                        {
                            EmitLoadWebAsInt32(wb);
                            il.EmitInt(31);
                            il.Emit(OpCodes.And);
                            il.Emit(OpCodes.Shr_Un);
                        }
                        il.Emit(OpCodes.Conv_R_Un);
                        il.Emit(OpCodes.Conv_R8);
                        il.Emit(OpCodes.Stloc, unboxed[dw]!);
                    }
                    else
                    {
                        MaterializeWebToMemory(wa);
                        MaterializeWebToMemory(wb);
                        EmitBoxedBinaryBitwise(il, pc, op, dstReg, ra, rb, locR0);
                    }
                    break;
                }

                case Op.BitNot:
                {
                    int dstReg = code[pc + 1], srcReg = code[pc + 2];
                    int dw = D(pc, dstReg), sw = U(pc, srcReg);
                    if (kinds[dw] <= RegKind.Double && IsNumericWeb(sw))
                    {
                        EmitLoadWebAsInt32(sw);
                        il.Emit(OpCodes.Not);
                        if (kinds[dw] == RegKind.Int32) il.Emit(OpCodes.Stloc, unboxed[dw]!);
                        else { il.Emit(OpCodes.Conv_R8); il.Emit(OpCodes.Stloc, unboxed[dw]!); }
                    }
                    else
                    {
                        MaterializeWebToMemory(sw);
                        var lblSlow = il.DefineLabel();
                        var lblDone = il.DefineLabel();
                        il.EmitRegAddr(locR0, srcReg);
                        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                        il.Emit(OpCodes.Ldc_I8, 15L);
                        il.Emit(OpCodes.Ble_Un, lblSlow);
                        il.EmitRegAddr(locR0, dstReg);
                        il.EmitRegAddr(locR0, srcReg);
                        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                        il.Emit(OpCodes.Call, IlMeta.Operations_NumberBitsToInt32);
                        il.Emit(OpCodes.Not);
                        il.Emit(OpCodes.Conv_R8);
                        il.EmitStoreNumberToAddr();
                        il.Emit(OpCodes.Br, lblDone);
                        il.MarkLabel(lblSlow);
                        il.EmitSetPc(pc + 1);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.EmitInt(pc);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitRareOp);
                        il.Emit(OpCodes.Pop);
                        il.MarkLabel(lblDone);
                    }
                    break;
                }

                case Op.Neg:
                {
                    int dstReg = code[pc + 1], srcReg = code[pc + 2];
                    int dw = D(pc, dstReg), sw = U(pc, srcReg);
                    if (kinds[dw] == RegKind.Double && IsNumericWeb(sw))
                    {
                        EmitLoadWebAsDouble(sw);
                        il.Emit(OpCodes.Neg);
                        il.Emit(OpCodes.Stloc, unboxed[dw]!);
                    }
                    else
                    {
                        MaterializeWebToMemory(sw);
                        EmitBoxedUnary(il, pc, dstReg, srcReg, locR0, static g => g.Emit(OpCodes.Neg), IlMeta.Vm_JitNegSlow);
                    }
                    break;
                }

                case Op.Plus:
                {
                    int dstReg = code[pc + 1], srcReg = code[pc + 2];
                    int dw = D(pc, dstReg), sw = U(pc, srcReg);
                    if (kinds[dw] == RegKind.Double)
                    {
                        if (IsNumericWeb(sw))
                        {
                            EmitLoadWebAsDouble(sw);
                            il.Emit(OpCodes.Stloc, unboxed[dw]!);
                        }
                        else
                        {
                            var lblNotNum = il.DefineLabel();
                            var lblNotTrue = il.DefineLabel();
                            var lblNotFalse = il.DefineLabel();
                            var lblStored = il.DefineLabel();
                            il.EmitRegAddr(locR0, srcReg);
                            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                            il.Emit(OpCodes.Ldc_I8, 15L);
                            il.Emit(OpCodes.Ble_Un, lblNotNum);
                            il.EmitRegAddr(locR0, srcReg);
                            il.EmitLoadNumberFromAddr();
                            il.Emit(OpCodes.Stloc, unboxed[dw]!);
                            il.Emit(OpCodes.Br, lblStored);

                            il.MarkLabel(lblNotNum);
                            il.EmitRegAddr(locR0, srcReg);
                            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                            il.Emit(OpCodes.Ldc_I8, (long)JsValue.TrueBits);
                            il.Emit(OpCodes.Bne_Un, lblNotTrue);
                            il.Emit(OpCodes.Ldc_R8, 1.0);
                            il.Emit(OpCodes.Stloc, unboxed[dw]!);
                            il.Emit(OpCodes.Br, lblStored);

                            il.MarkLabel(lblNotTrue);
                            il.EmitRegAddr(locR0, srcReg);
                            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                            il.Emit(OpCodes.Ldc_I8, (long)JsValue.FalseBits);
                            il.Emit(OpCodes.Bne_Un, lblNotFalse);
                            il.Emit(OpCodes.Ldc_R8, 0.0);
                            il.Emit(OpCodes.Stloc, unboxed[dw]!);
                            il.Emit(OpCodes.Br, lblStored);

                            il.MarkLabel(lblNotFalse);
                            il.EmitSetPc(pc + 1);
                            il.Emit(OpCodes.Ldarg_0);
                            il.EmitRegAddr(locR0, srcReg);
                            il.Emit(OpCodes.Call, IlMeta.Vm_JitPlusDoubleSlow);
                            il.Emit(OpCodes.Stloc, unboxed[dw]!);

                            il.MarkLabel(lblStored);
                        }
                    }
                    else
                    {
                        MaterializeWebToMemory(sw);
                        EmitBoxedPlusOrToNumeric(il, pc, dstReg, srcReg, locR0, IlMeta.Vm_JitPlusSlow);
                    }
                    break;
                }

                case Op.ToNumeric:
                {
                    int dstReg = code[pc + 1], srcReg = code[pc + 2];
                    int dw = D(pc, dstReg), sw = U(pc, srcReg);
                    if (kinds[dw] == RegKind.Double && IsNumericWeb(sw))
                    {
                        EmitLoadWebAsDouble(sw);
                        il.Emit(OpCodes.Stloc, unboxed[dw]!);
                    }
                    else
                    {
                        MaterializeWebToMemory(sw);
                        EmitBoxedPlusOrToNumeric(il, pc, dstReg, srcReg, locR0, IlMeta.Vm_JitToNumericSlow);
                    }
                    break;
                }

                case Op.AddConst:
                {
                    int dstReg = code[pc + 1], srcReg = code[pc + 2], kIdx = code[pc + 3];
                    int sw = U(pc, srcReg);
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, dstReg);
                    il.Emit(OpCodes.Ldarg_0);
                    if (IsInt32Web(sw, out int cv, out bool isConst))
                    {
                        if (isConst) il.EmitInt(cv); else il.Emit(OpCodes.Ldloc, unboxed[sw]!);
                        il.EmitConstAddr(locK!, kIdx);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitAddConstInt32);
                    }
                    else if (IsNumericWeb(sw))
                    {
                        EmitLoadWebAsDouble(sw);
                        il.EmitConstAddr(locK!, kIdx);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitAddConstDouble);
                    }
                    else
                    {
                        il.EmitRegAddr(locR0, srcReg);
                        il.EmitConstAddr(locK!, kIdx);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitAddConst);
                    }
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;
                }

                case Op.ToStringOp:
                {
                    int dstReg = code[pc + 1], srcReg = code[pc + 2];
                    int sw = U(pc, srcReg);
                    if (IsInt32Web(sw, out int cv, out bool isConst))
                    {
                        il.EmitRegAddr(locR0, dstReg);
                        il.Emit(OpCodes.Ldarg_0);
                        if (isConst) il.EmitInt(cv); else il.Emit(OpCodes.Ldloc, unboxed[sw]!);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitInt32ToString);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    else if (IsNumericWeb(sw))
                    {
                        il.EmitRegAddr(locR0, dstReg);
                        il.Emit(OpCodes.Ldarg_0);
                        EmitLoadWebAsDouble(sw);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitDoubleToString);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    else
                    {
                        var lblCall = il.DefineLabel();
                        var lblDone = il.DefineLabel();
                        il.EmitRegAddr(locR0, srcReg);
                        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                        il.Emit(OpCodes.Ldc_I8, (long)JsValue.StringBits);
                        il.Emit(OpCodes.Bne_Un, lblCall);
                        if (dstReg != srcReg)
                        {
                            il.EmitRegAddr(locR0, dstReg);
                            il.EmitRegAddr(locR0, srcReg);
                            il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                        }
                        il.Emit(OpCodes.Br, lblDone);
                        il.MarkLabel(lblCall);
                        il.EmitSetPc(pc + 1);
                        il.EmitRegAddr(locR0, dstReg);
                        il.Emit(OpCodes.Ldarg_0);
                        il.EmitRegAddr(locR0, srcReg);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitToString);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                        il.MarkLabel(lblDone);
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
                    int wa = U(pc, ra);
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    if (IsInt32Web(wa, out int caVal, out bool raConst))
                    {
                        if (raConst) il.EmitInt(caVal); else il.Emit(OpCodes.Ldloc, unboxed[wa]!);
                        il.EmitInt(imm);
                        il.Emit(BranchOpForIntCompare(op), lblTake);
                    }
                    else if (IsNumericWeb(wa))
                    {
                        EmitLoadWebAsDouble(wa);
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
                    int wa = U(pc, ra), wb = U(pc, rb);
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    if (IsInt32Web(wa, out int caVal, out bool raConst) && IsInt32Web(wb, out int cbVal, out bool rbConst))
                    {
                        if (raConst) il.EmitInt(caVal); else il.Emit(OpCodes.Ldloc, unboxed[wa]!);
                        if (rbConst) il.EmitInt(cbVal); else il.Emit(OpCodes.Ldloc, unboxed[wb]!);
                        il.Emit(BranchOpForIntCompare(op), lblTake);
                    }
                    else if (IsNumericWeb(wa) && IsNumericWeb(wb))
                    {
                        EmitLoadWebAsDouble(wa);
                        EmitLoadWebAsDouble(wb);
                        il.Emit(BaselineJitCompiler.BranchOpForFloatCompare(op), lblTake);
                    }
                    else
                    {
                        MaterializeWebToMemory(wa);
                        MaterializeWebToMemory(wb);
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
                    int wa = U(pc, ra), wb = U(pc, rb);
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    if (IsInt32Web(wa, out int caVal, out bool raConst) && IsInt32Web(wb, out int cbVal, out bool rbConst))
                    {
                        if (raConst) il.EmitInt(caVal); else il.Emit(OpCodes.Ldloc, unboxed[wa]!);
                        if (rbConst) il.EmitInt(cbVal); else il.Emit(OpCodes.Ldloc, unboxed[wb]!);
                        il.Emit(op == Op.StrictEqJmpFalse ? OpCodes.Bne_Un : OpCodes.Beq, lblTake);
                    }
                    else if (IsNumericWeb(wa) && IsNumericWeb(wb))
                    {
                        EmitLoadWebAsDouble(wa);
                        EmitLoadWebAsDouble(wb);
                        il.Emit(op == Op.StrictEqJmpFalse ? OpCodes.Bne_Un : OpCodes.Beq, lblTake);
                    }
                    else
                    {
                        MaterializeWebToMemory(wa);
                        MaterializeWebToMemory(wb);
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
                    int wa = U(pc, ra);
                    var kv = t.Constants[kIdx];
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    if (kv.IsNumber && IsInt32Web(wa, out int caVal, out bool raConst) && (int)kv.Num == kv.Num)
                    {
                        if (raConst) il.EmitInt(caVal); else il.Emit(OpCodes.Ldloc, unboxed[wa]!);
                        il.EmitInt((int)kv.Num);
                        il.Emit(op == Op.StrictEqKJmpFalse ? OpCodes.Bne_Un : OpCodes.Beq, lblTake);
                    }
                    else if (kv.IsNumber && IsNumericWeb(wa))
                    {
                        EmitLoadWebAsDouble(wa);
                        il.Emit(OpCodes.Ldc_R8, kv.Num);
                        il.Emit(op == Op.StrictEqKJmpFalse ? OpCodes.Bne_Un : OpCodes.Beq, lblTake);
                    }
                    else
                    {
                        MaterializeWebToMemory(wa);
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
                    int dstReg = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    int wa = U(pc, ra), wb = U(pc, rb);
                    if (IsInt32Web(wa, out int caVal, out bool raConst) && IsInt32Web(wb, out int cbVal, out bool rbConst))
                    {
                        il.EmitRegAddr(locR0, dstReg);
                        if (raConst) il.EmitInt(caVal); else il.Emit(OpCodes.Ldloc, unboxed[wa]!);
                        if (rbConst) il.EmitInt(cbVal); else il.Emit(OpCodes.Ldloc, unboxed[wb]!);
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
                    else if (IsNumericWeb(wa) && IsNumericWeb(wb))
                    {
                        il.EmitRegAddr(locR0, dstReg);
                        EmitLoadWebAsDouble(wa);
                        EmitLoadWebAsDouble(wb);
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
                        MaterializeWebToMemory(wa);
                        MaterializeWebToMemory(wb);
                        EmitBoxedBinaryCompare(il, pc, op, dstReg, ra, rb, locR0);
                    }
                    break;
                }

                case Op.StrictEq:
                case Op.StrictNe:
                case Op.Eq:
                case Op.Ne:
                {
                    int dstReg = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    int wa = U(pc, ra), wb = U(pc, rb);
                    bool invert = op is Op.StrictNe or Op.Ne;
                    if (IsInt32Web(wa, out int caVal, out bool raConst) && IsInt32Web(wb, out int cbVal, out bool rbConst))
                    {
                        il.EmitRegAddr(locR0, dstReg);
                        if (raConst) il.EmitInt(caVal); else il.Emit(OpCodes.Ldloc, unboxed[wa]!);
                        if (rbConst) il.EmitInt(cbVal); else il.Emit(OpCodes.Ldloc, unboxed[wb]!);
                        il.Emit(OpCodes.Ceq);
                        if (invert) { il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); }
                        il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    else if (IsNumericWeb(wa) && IsNumericWeb(wb))
                    {
                        il.EmitRegAddr(locR0, dstReg);
                        EmitLoadWebAsDouble(wa);
                        EmitLoadWebAsDouble(wb);
                        il.Emit(OpCodes.Ceq);
                        if (invert) { il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); }
                        il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    else
                    {
                        MaterializeWebToMemory(wa);
                        MaterializeWebToMemory(wb);
                        if (op is Op.Eq or Op.Ne) il.EmitSetPc(pc + 1);
                        il.EmitRegAddr(locR0, dstReg);
                        if (op is Op.Eq or Op.Ne) il.Emit(OpCodes.Ldarg_0);
                        il.EmitRegAddr(locR0, ra);
                        il.EmitRegAddr(locR0, rb);
                        il.Emit(OpCodes.Call, op is Op.Eq or Op.Ne ? IlMeta.Vm_JitLooseEquals : IlMeta.Vm_JitStrictEquals);
                        if (invert) { il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); }
                        il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    break;
                }

                case Op.In:
                case Op.InstanceOf:
                {
                    int dstReg = code[pc + 1], ra = code[pc + 2], rb = code[pc + 3];
                    MaterializeWebToMemory(U(pc, ra));
                    MaterializeWebToMemory(U(pc, rb));
                    il.EmitSetPc(pc + 1);
                    if (hasHandlers)
                    {
                        var lblOk = il.DefineLabel();
                        il.Emit(OpCodes.Ldarg_0);
                        il.EmitRegAddr(locR0, ra);
                        il.EmitRegAddr(locR0, rb);
                        il.Emit(OpCodes.Call, op == Op.In ? IlMeta.Vm_JitInNoThrow : IlMeta.Vm_JitInstanceOfNoThrow);
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Ldloca, locJsVal);
                        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
                        il.Emit(OpCodes.Bne_Un, lblOk);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Call, IlMeta.Vm_TakePending);
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblLocalUnwind);
                        il.MarkLabel(lblOk);
                        il.EmitRegAddr(locR0, dstReg);
                        il.Emit(OpCodes.Ldloca, locJsVal);
                        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                    }
                    else
                    {
                        il.EmitRegAddr(locR0, dstReg);
                        il.Emit(OpCodes.Ldarg_0);
                        il.EmitRegAddr(locR0, ra);
                        il.EmitRegAddr(locR0, rb);
                        il.Emit(OpCodes.Call, op == Op.In ? IlMeta.Vm_JitIn : IlMeta.Vm_JitInstanceOf);
                        il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    break;
                }

                case Op.Not:
                {
                    int dstReg = code[pc + 1], srcReg = code[pc + 2];
                    int sw = U(pc, srcReg);
                    il.EmitRegAddr(locR0, dstReg);
                    if (IsInt32Web(sw, out int cv, out bool isConst))
                    {
                        if (isConst) il.EmitInt(cv == 0 ? 1 : 0);
                        else
                        {
                            il.Emit(OpCodes.Ldloc, unboxed[sw]!);
                            il.Emit(OpCodes.Ldc_I4_0);
                            il.Emit(OpCodes.Ceq);
                        }
                    }
                    else if (IsNumericWeb(sw))
                    {
                        EmitLoadWebAsDouble(sw);
                        il.Emit(OpCodes.Call, IlMeta.Math_Abs);
                        il.Emit(OpCodes.Ldc_R8, 0.0);
                        il.Emit(OpCodes.Cgt);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ceq);
                    }
                    else
                    {
                        il.EmitRegAddr(locR0, srcReg);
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
                    int dstReg = code[pc + 1], srcReg = code[pc + 2];
                    MaterializeWebToMemory(U(pc, srcReg));
                    il.EmitRegAddr(locR0, dstReg);
                    il.EmitRegAddr(locR0, srcReg);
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
                    int condReg = code[pc + 1], target = code[pc + 2];
                    int cw = U(pc, condReg);
                    bool jmpTrue = op == Op.JmpTrue;
                    var lblTake = target <= pc ? il.DefineLabel() : labels[target];
                    if (IsInt32Web(cw, out int cv, out bool isConst))
                    {
                        if (isConst) il.EmitInt(cv); else il.Emit(OpCodes.Ldloc, unboxed[cw]!);
                        il.Emit(jmpTrue ? OpCodes.Brtrue : OpCodes.Brfalse, lblTake);
                    }
                    else if (IsNumericWeb(cw))
                    {
                        EmitLoadWebAsDouble(cw);
                        il.Emit(OpCodes.Call, IlMeta.Math_Abs);
                        il.Emit(OpCodes.Ldc_R8, 0.0);
                        il.Emit(jmpTrue ? OpCodes.Bgt : OpCodes.Ble_Un, lblTake);
                    }
                    else
                    {
                        il.EmitRegAddr(locR0, condReg);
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
                    int dw = U(pc, code[pc + 1]);
                    if (IsInt32Web(dw, out int cv, out bool isConst))
                    {
                        if (isConst) il.EmitInt(cv); else il.Emit(OpCodes.Ldloc, unboxed[dw]!);
                    }
                    else
                    {
                        EmitLoadWebAsDouble(dw);
                        il.Emit(OpCodes.Conv_I4);
                    }
                    il.Emit(OpCodes.Switch, swLabels);
                    break;
                }

                // -------------------------------------------------- ENVIRONMENTS & GLOBALS
                case Op.LdEnv:
                {
                    int dstReg = code[pc + 1], depth = code[pc + 2], slot = code[pc + 3];
                    EmitWalkEnv(il, depth, locEnv);
                    il.Emit(OpCodes.Ldloc, locEnv);
                    il.Emit(OpCodes.Ldfld, IlMeta.Env_Slots);
                    il.EmitInt(slot);
                    il.Emit(OpCodes.Ldelem, typeof(JsValue));
                    il.Emit(OpCodes.Stloc, locJsVal);
                    EmitStoreBoxedResultIntoDst(pc, D(pc, dstReg), dstReg, locJsVal);
                    break;
                }

                case Op.LdEnvChk:
                {
                    int dstReg = code[pc + 1], depth = code[pc + 2], slot = code[pc + 3], nameConst = code[pc + 4];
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
                    if (hasHandlers)
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.EmitInt(nameConst);
                        il.Emit(OpCodes.Call, IlMeta.Vm_TdzError);
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblLocalUnwind);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.EmitInt(nameConst);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitThrowTdz);
                    }
                    il.MarkLabel(lblOk);
                    EmitStoreBoxedResultIntoDst(pc, D(pc, dstReg), dstReg, locJsVal);
                    break;
                }

                case Op.StEnv:
                {
                    int depth = code[pc + 1], slot = code[pc + 2], valReg = code[pc + 3];
                    int vw = U(pc, valReg);
                    EmitWalkEnv(il, depth, locEnv);
                    il.Emit(OpCodes.Ldloc, locEnv);
                    il.Emit(OpCodes.Ldfld, IlMeta.Env_Slots);
                    il.EmitInt(slot);
                    il.Emit(OpCodes.Ldelema, typeof(JsValue));
                    if (IsNumericWeb(vw)) { EmitLoadWebAsDouble(vw); il.EmitStoreNumberToAddr(); }
                    else { il.EmitRegAddr(locR0, valReg); il.Emit(OpCodes.Call, IlMeta.JsValue_Store); }
                    break;
                }

                case Op.StEnvChk:
                {
                    int depth = code[pc + 1], slot = code[pc + 2], valReg = code[pc + 3], nameConst = code[pc + 4];
                    int vw = U(pc, valReg);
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
                    if (hasHandlers)
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.EmitInt(nameConst);
                        il.Emit(OpCodes.Call, IlMeta.Vm_TdzError);
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblLocalUnwind);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.EmitInt(nameConst);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitThrowTdz);
                    }
                    il.MarkLabel(lblOk);
                    il.Emit(OpCodes.Ldloc, locEnv);
                    il.Emit(OpCodes.Ldfld, IlMeta.Env_Slots);
                    il.EmitInt(slot);
                    il.Emit(OpCodes.Ldelema, typeof(JsValue));
                    if (IsNumericWeb(vw)) { EmitLoadWebAsDouble(vw); il.EmitStoreNumberToAddr(); }
                    else { il.EmitRegAddr(locR0, valReg); il.Emit(OpCodes.Call, IlMeta.JsValue_Store); }
                    break;
                }

                case Op.CheckTdz:
                {
                    int reg = code[pc + 1], nameConst = code[pc + 2];
                    var lblOk = il.DefineLabel();
                    il.EmitRegAddr(locR0, reg);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
                    il.Emit(OpCodes.Bne_Un, lblOk);
                    il.EmitSetPc(pc + 1);
                    if (hasHandlers)
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.EmitInt(nameConst);
                        il.Emit(OpCodes.Call, IlMeta.Vm_TdzError);
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblLocalUnwind);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.EmitInt(nameConst);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitThrowTdz);
                    }
                    il.MarkLabel(lblOk);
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
                    int dstReg = code[pc + 1], nameConst = code[pc + 2], icIdx = code[pc + 3];
                    EmitGetGlobalIntoLocal(il, pc, t.Constants[nameConst].AsStringUnchecked, icIdx, locIcs!, locIc!, locJsVal);
                    EmitStoreBoxedResultIntoDst(pc, D(pc, dstReg), dstReg, locJsVal);
                    break;
                }

                case Op.SetGlobal:
                {
                    int nameConst = code[pc + 1], valReg = code[pc + 2], icIdx = code[pc + 3];
                    MaterializeWebToMemory(U(pc, valReg));
                    EmitSetGlobalBoxed(il, pc, t.Constants[nameConst].AsStringUnchecked, valReg, icIdx, isStrict, locR0, locIcs!, locIc!);
                    break;
                }

                // -------------------------------------------------- PROPERTIES & UNBOXED ELEMENTS
                case Op.GetProp:
                {
                    int dstReg = code[pc + 1], objReg = code[pc + 2], propConst = code[pc + 3], icIdx = code[pc + 4];
                    int dw = D(pc, dstReg);
                    regKnownPropName[dstReg] = t.Constants[propConst].IsString ? t.Constants[propConst].AsStringUnchecked : null;
                    EmitGetPropTier2(il, pc, dstWeb: dw, dstReg, objReg, propConst, icIdx, kinds[dw], unboxed[dw],
                        hasHandlers, lblLocalUnwind, locR0, locIcs!, locIc!, locK!, locJsObj, locObj, locJsVal, EmitStoreBoxedResultIntoDst);
                    break;
                }

                case Op.SetProp:
                {
                    int objReg = code[pc + 1], propConst = code[pc + 2], valReg = code[pc + 3], icIdx = code[pc + 4];
                    int vw = U(pc, valReg);
                    EmitSetPropTier2(il, pc, objReg, propConst, valWeb: vw, valReg, icIdx, isStrict, kinds[vw], unboxed[vw],
                        locR0, locIcs!, locIc!, locK!, locJsObj, locInt, MaterializeWebToMemory);
                    break;
                }

                case Op.GetElem:
                {
                    int dstReg = code[pc + 1], objReg = code[pc + 2], keyReg = code[pc + 3], icIdx = code[pc + 4];
                    int dw = D(pc, dstReg), kw = U(pc, keyReg);
                    EmitGetElemTier2(il, pc, dstWeb: dw, dstReg, objReg, keyWeb: kw, keyReg, icIdx, kinds[dw], kinds[kw], unboxed[dw], unboxed[kw],
                        locR0, locIcs!, locIc!, locJsObj, locJsArr, locArrItems, locObj, locDbl, locInt, locJsVal, MaterializeWebToMemory, EmitStoreBoxedResultIntoDst);
                    break;
                }

                case Op.SetElem:
                {
                    int objReg = code[pc + 1], keyReg = code[pc + 2], valReg = code[pc + 3], icIdx = code[pc + 4];
                    int kw = U(pc, keyReg), vw = U(pc, valReg);
                    EmitSetElemTier2(il, pc, objReg, keyWeb: kw, keyReg, valWeb: vw, valReg, icIdx, isStrict, kinds[kw], kinds[vw], unboxed[kw], unboxed[vw],
                        locR0, locIcs!, locIc!, locJsObj, locJsArr, locArrItems, locObj, locDbl, locInt, MaterializeWebToMemory);
                    break;
                }

                case Op.SetElemK:
                {
                    int resReg = code[pc + 1], objReg = code[pc + 2], keyReg = code[pc + 3], kIdx = code[pc + 4], icIdx = code[pc + 5];
                    int kw = U(pc, keyReg);
                    EmitSetElemKTier2(il, pc, resReg, objReg, keyWeb: kw, keyReg, kIdx, icIdx, isStrict, kinds[kw], unboxed[kw],
                        locR0, locIcs!, locIc!, locK!, locJsObj, locJsArr, locArrItems, locObj, locDbl, locInt, MaterializeWebToMemory);
                    if (resReg >= 0)
                    {
                        int rw = D(pc, resReg);
                        if (kinds[rw] <= RegKind.Double)
                        {
                            il.EmitConstAddr(locK!, kIdx);
                            il.Emit(OpCodes.Ldobj, typeof(JsValue));
                            il.Emit(OpCodes.Stloc, locJsVal);
                            EmitStoreBoxedResultIntoDst(pc, rw, resReg, locJsVal);
                        }
                    }
                    break;
                }

                case Op.DefinePropK:
                {
                    int objReg = code[pc + 1], propConst = code[pc + 2], valReg = code[pc + 3], icIdx = code[pc + 4];
                    int vw = U(pc, valReg);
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
                    if (IsNumericWeb(vw)) { EmitLoadWebAsDouble(vw); il.EmitStoreNumberToAddr(); }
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
                    MaterializeWebToMemory(vw);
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
                    int vw = U(pc, valReg);
                    var lblSlow = il.DefineLabel();
                    var lblDone = il.DefineLabel();
                    il.EmitIcAddr(locIcs!, icIdx);
                    il.Emit(OpCodes.Stloc, locIc!);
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
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Ldfld, IlMeta.Ic_Shape);
                    il.Emit(OpCodes.Bne_Un, lblSlow);
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
                    il.EmitInt(IcKind.AddTransition);
                    il.Emit(OpCodes.Bne_Un, lblSlow);
                    il.Emit(OpCodes.Ldloc, locIc!);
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
                    il.Emit(OpCodes.Ldloc, locIc!);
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
                    if (IsNumericWeb(vw)) { EmitLoadWebAsDouble(vw); il.EmitStoreNumberToAddr(); }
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
                    MaterializeWebToMemory(vw);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, objReg);
                    il.EmitConstAddr(locK!, propConst);
                    il.EmitRegAddr(locR0, valReg);
                    il.Emit(OpCodes.Ldloc, locIc!);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitDefineFieldK);
                    il.MarkLabel(lblDone);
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
                        int vw = U(pc, vr);
                        il.Emit(OpCodes.Ldloc, locArrItems);
                        il.EmitInt(i);
                        il.Emit(OpCodes.Ldelema, typeof(JsValue));
                        if (IsNumericWeb(vw)) { EmitLoadWebAsDouble(vw); il.EmitStoreNumberToAddr(); }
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
                    for (int i = 0; i < count; i++) MaterializeWebToMemory(U(pc, valStart + i));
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
                {
                    int arrReg = code[pc + 1], valReg = code[pc + 2];
                    MaterializeWebToMemory(U(pc, valReg));
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, arrReg);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsArray);
                    il.EmitRegAddr(locR0, valReg);
                    il.Emit(OpCodes.Ldobj, typeof(JsValue));
                    il.Emit(OpCodes.Call, IlMeta.JsArray_Push);
                    break;
                }

                // -------------------------------------------------- CALLS, FAST-CALLS & INTRINSICS
                case Op.Call:
                {
                    int dstReg = code[pc + 1], fnReg = code[pc + 2], thisReg = code[pc + 3], argStart = code[pc + 4], argc = code[pc + 5];
                    string? knownProp = thisReg >= 0 ? regKnownPropName[fnReg] : null;
                    EmitCallTier2(il, pc, a, dstWeb: D(pc, dstReg), dstReg, fnReg, thisReg, argStart, argc, knownProp,
                        options, hasHandlers, lblLocalUnwind, kinds, unboxed, fastCallLocals,
                        locR0, locClosure, locBuiltin, locJsArr, locArrItems, locInt, locInt2, locBool, locJsVal, locJsVal2, locDbl,
                        MaterializeWebToMemory, EmitLoadWebAsDouble, EmitStoreBoxedResultIntoDst, EmitStoreDoubleIntoDst);
                    break;
                }

                case Op.CallMethod:
                {
                    int dstReg = code[pc + 1], objReg = code[pc + 2], propConst = code[pc + 3], icIdx = code[pc + 4], argStart = code[pc + 5], argc = code[pc + 6];
                    EmitCallMethodTier2(il, pc, a, dstWeb: D(pc, dstReg), dstReg, objReg, propConst, icIdx, argStart, argc,
                        t.Constants[propConst].AsStringUnchecked, options, hasHandlers, lblLocalUnwind, kinds, unboxed,
                        locR0, locIcs!, locIc!, locK!, locJsObj, locJsArr, locArrItems, locClosure, locBuiltin, locInt, locInt2, locBool, locJsVal, locJsVal2, locDbl,
                        MaterializeWebToMemory, EmitLoadWebAsDouble, EmitStoreBoxedResultIntoDst, EmitStoreDoubleIntoDst);
                    break;
                }

                case Op.New:
                {
                    int dstReg = code[pc + 1], fnReg = code[pc + 2], argStart = code[pc + 3], argc = code[pc + 4];
                    for (int i = 0; i < argc; i++) MaterializeWebToMemory(U(pc, argStart + i));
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
                    for (int i = 0; i < argc; i++) MaterializeWebToMemory(U(pc, argStart + i));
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
                    MaterializeWebToMemory(U(pc, code[pc + 1]));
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
                    foreach (int w in a.GetLivePromotedWebs(pc)) MaterializeWebToMemory(w);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(pc);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitTailCall);
                    EmitReturnFromStack();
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

                case Op.DelProp:
                    MaterializeWebToMemory(U(pc, code[pc + 2]));
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Ldstr, t.Constants[code[pc + 3]].AsStringUnchecked);
                    il.Emit(isStrict ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitDelProp);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.DelElem:
                    MaterializeWebToMemory(U(pc, code[pc + 2]));
                    MaterializeWebToMemory(U(pc, code[pc + 3]));
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.Emit(isStrict ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitDelElem);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.PrivateGet:
                {
                    int dstReg = code[pc + 1], objReg = code[pc + 2], nameReg = code[pc + 3];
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
                    EmitStoreBoxedResultIntoDst(pc, D(pc, dstReg), dstReg, locJsVal);
                    break;
                }

                case Op.PrivateSet:
                {
                    int objReg = code[pc + 1], nameReg = code[pc + 2], valReg = code[pc + 3];
                    MaterializeWebToMemory(U(pc, valReg));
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
                    MaterializeWebToMemory(U(pc, code[pc + 3]));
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
                    int dw = D(pc, dstReg);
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
                    EmitStoreBoxedResultIntoDst(pc, dw, dstReg, locJsVal);
                    il.Emit(OpCodes.Br, lblNext);

                    il.MarkLabel(lblSlow);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(pc);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitIterNext);
                    il.EmitInt(doneTarget);
                    il.Emit(OpCodes.Beq, labels[doneTarget]);
                    if (kinds[dw] <= RegKind.Double)
                    {
                        il.EmitRegAddr(locR0, dstReg);
                        il.Emit(OpCodes.Ldobj, typeof(JsValue));
                        il.Emit(OpCodes.Stloc, locJsVal);
                        EmitStoreBoxedResultIntoDst(pc, dw, dstReg, locJsVal);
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
                {
                    int srcReg = code[pc + 1], dstStart = code[pc + 2], count = code[pc + 3];
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitRegAddr(locR0, srcReg);
                    il.EmitInt(dstStart);
                    il.EmitInt(count);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitDestructArray);

                    // Unbox any promoted destination webs (r0[dstStart..dstStart+count-1] already has the boxed values!)
                    bool anyPromoted = false;
                    for (int i = 0; i < count; i++)
                    {
                        if (kinds[D(pc, dstStart + i)] <= RegKind.Double) { anyPromoted = true; break; }
                    }
                    if (anyPromoted)
                    {
                        var skip = new HashSet<int>(count);
                        for (int i = 0; i < count; i++) skip.Add(D(pc, dstStart + i));
                        var lblDestructDeopt = il.DefineLabel();
                        customDeoptStubs.Add((lblDestructDeopt, pc + len, skip));
                        for (int i = 0; i < count; i++)
                        {
                            int r = dstStart + i;
                            int dw = D(pc, r);
                            if (kinds[dw] == RegKind.Double)
                                EmitUnboxDoubleGuard(il, locR0, r, unboxed[dw]!, lblDestructDeopt);
                            else if (kinds[dw] == RegKind.Int32)
                                EmitUnboxInt32Guard(il, locR0, r, unboxed[dw]!, locDbl, locInt, lblDestructDeopt);
                        }
                    }
                    break;
                }

                case Op.Ret:
                {
                    int retReg = code[pc + 1];
                    int rw = U(pc, retReg);
                    if (IsInt32Web(rw, out int cv, out bool isConst))
                    {
                        if (isConst) il.Emit(OpCodes.Ldc_R8, (double)cv);
                        else { il.Emit(OpCodes.Ldloc, unboxed[rw]!); il.Emit(OpCodes.Conv_R8); }
                        il.Emit(OpCodes.Newobj, IlMeta.JsValue_CtorDouble);
                    }
                    else if (IsNumericWeb(rw))
                    {
                        EmitLoadWebAsDouble(rw);
                        il.Emit(OpCodes.Newobj, IlMeta.JsValue_CtorDouble);
                    }
                    else
                    {
                        il.EmitRegAddr(locR0, retReg);
                        il.Emit(OpCodes.Ldobj, typeof(JsValue));
                    }
                    EmitReturnFromStack();
                    break;
                }

                case Op.RetUndef:
                case Op.RetFieldInit:
                    il.Emit(OpCodes.Ldloca, locJsVal);
                    il.Emit(OpCodes.Initobj, typeof(JsValue));
                    il.Emit(OpCodes.Ldloc, locJsVal);
                    EmitReturnFromStack();
                    break;

                case Op.Throw:
                    MaterializeWebToMemory(U(pc, code[pc + 1]));
                    il.EmitSetPc(pc + 1);
                    if (hasHandlers)
                    {
                        il.EmitRegAddr(locR0, code[pc + 1]);
                        il.Emit(OpCodes.Ldobj, typeof(JsValue));
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblLocalUnwind);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.EmitRegAddr(locR0, code[pc + 1]);
                        il.Emit(OpCodes.Ldobj, typeof(JsValue));
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitReturnThrow);
                        il.Emit(OpCodes.Ret);
                    }
                    break;

                case Op.ToPropertyKey:
                    MaterializeWebToMemory(U(pc, code[pc + 2]));
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitToPropertyKey);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.ToPropertyKeyChk:
                    MaterializeWebToMemory(U(pc, code[pc + 3]));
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
                    foreach (int w in a.GetLivePromotedWebs(pc))
                        MaterializeWebToMemory(w);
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

        // ---- Cold Live-Only Deoptimization Stubs (zero dead-web clobbering, minimal CPU register lifetimes!)
        foreach (var (deoptPc, stubLbl) in deoptStubs)
        {
            il.MarkLabel(stubLbl);
            foreach (int w in a.GetLivePromotedWebs(deoptPc))
                MaterializeWebToMemory(w);
            il.EmitInt(deoptPc);
            il.Emit(OpCodes.Stloc, locDeoptPc);
            il.Emit(OpCodes.Br, lblDeoptCommon);
        }

        foreach (var ((nextPc, dstWeb, dstReg), stubLbl) in deoptWithValStubs)
        {
            il.MarkLabel(stubLbl);
            foreach (int w in a.GetLivePromotedWebs(nextPc))
            {
                if (w != dstWeb) MaterializeWebToMemory(w);
            }
            il.EmitRegAddr(locR0, dstReg);
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
            il.EmitInt(nextPc);
            il.Emit(OpCodes.Stloc, locDeoptPc);
            il.Emit(OpCodes.Br, lblDeoptCommon);
        }

        foreach (var (stubLbl, nextPc, skipWebs) in customDeoptStubs)
        {
            il.MarkLabel(stubLbl);
            foreach (int w in a.GetLivePromotedWebs(nextPc))
            {
                if (!skipWebs.Contains(w)) MaterializeWebToMemory(w);
            }
            il.EmitInt(nextPc);
            il.Emit(OpCodes.Stloc, locDeoptPc);
            il.Emit(OpCodes.Br, lblDeoptCommon);
        }

        il.MarkLabel(lblDeoptCommon);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, locDeoptPc);
        il.Emit(OpCodes.Stfld, IlMeta.Frame_Pc);

        il.MarkLabel(lblDeoptNoSpill);
        if (hasHandlers)
        {
            il.Emit(OpCodes.Leave, lblDeoptOutsideTry);
        }
        else
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitDeoptResume);
            il.Emit(OpCodes.Ret);
        }

        il.MarkLabel(lblResumeNoDeopt);
        if (hasHandlers)
        {
            il.Emit(OpCodes.Leave, lblResumeOutsideTry);
        }
        else
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitResumeInInterpreter);
            il.Emit(OpCodes.Ret);
        }

        // ---- Zero-CLR-exception local unwind + catch block when function has try/catch/finally or for..of handlers
        if (hasHandlers)
        {
            il.MarkLabel(lblLocalUnwind);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locJsVal);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitMatchLocalHandler);
            il.Emit(OpCodes.Stloc, locHandlerPc!);
            var lblEscape = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, locHandlerPc!);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblEscape);
            il.EmitInt(-1);
            il.Emit(OpCodes.Stloc, locHandlerPc!);
            foreach (int ht in handlerTargets!)
            {
                // Re-read f.Pc set by Vm_JitMatchLocalHandler
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldfld, IlMeta.Frame_Pc);
                il.EmitInt(ht);
                il.Emit(OpCodes.Beq, labels[ht]);
            }
            il.MarkLabel(lblEscape);
            il.EmitInt(-1);
            il.Emit(OpCodes.Stloc, locHandlerPc!);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, locJsVal);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitReturnThrow);
            il.Emit(OpCodes.Stloc, locRet!);
            il.Emit(OpCodes.Leave, lblExitReturn);

            il.BeginCatchBlock(typeof(JsThrowException));
            il.Emit(OpCodes.Stloc, locObj);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, locMySp!);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitPopFramesAbove);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locObj);
            il.Emit(OpCodes.Castclass, typeof(JsThrowException));
            il.Emit(OpCodes.Ldfld, IlMeta.JsThrowException_Value);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitMatchLocalHandler);
            il.Emit(OpCodes.Stloc, locHandlerPc!);
            var lblHandled = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, locHandlerPc!);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Bge, lblHandled);
            il.Emit(OpCodes.Rethrow);
            il.MarkLabel(lblHandled);
            il.Emit(OpCodes.Leave, lblAfterCatch);
            il.EndExceptionBlock();

            il.MarkLabel(lblAfterCatch);
            il.Emit(OpCodes.Br, lblTryTop);

            il.MarkLabel(lblDeoptOutsideTry);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitDeoptResume);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(lblResumeOutsideTry);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitResumeInInterpreter);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(lblExitReturn);
            il.Emit(OpCodes.Ldloc, locRet!);
            il.Emit(OpCodes.Ret);
        }

        return dm.CreateDelegate<JsJitEntry>();
    }

    private static JsJitEntry CompileFastCallEntryWrapper(FunctionTemplate t, BytecodeAnalysis a, Delegate fastCall)
    {
        byte mask = a.FastCallUsedParamMask;
        bool u0 = (mask & 1) != 0, u1 = (mask & 2) != 0, u2 = (mask & 4) != 0, u3 = (mask & 8) != 0;
        bool canBailout = a.FastCallCanBailout;

        if (fastCall is JsJitFastB1 fb1)
        {
            return (vm, f) =>
            {
                if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                ref readonly var a0 = ref f.Regs[f.Base];
                if (u0 && !a0.IsNumber) return vm.JitDeoptResume(f);
                return JsValue.FromBool(fb1(vm, f.Callee, u0 ? JsValue.LoadNumber(a0) : 0.0, vm.JitFastCallBudget()));
            };
        }
        if (fastCall is JsJitFastB2 fb2)
        {
            return (vm, f) =>
            {
                if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                var regs = f.Regs; int b = f.Base;
                ref readonly var a0 = ref regs[b];
                ref readonly var a1 = ref regs[b + 1];
                if ((u0 && !a0.IsNumber) || (u1 && !a1.IsNumber)) return vm.JitDeoptResume(f);
                return JsValue.FromBool(fb2(vm, f.Callee, u0 ? JsValue.LoadNumber(a0) : 0.0, u1 ? JsValue.LoadNumber(a1) : 0.0, vm.JitFastCallBudget()));
            };
        }
        switch (t.ParamCount)
        {
            case 0:
            {
                var fd0 = (JsJitFastD0)fastCall;
                if (!canBailout)
                {
                    return (vm, f) => f.Pc != 0
                        ? vm.JitResumeInInterpreter(f)
                        : new JsValue(fd0(vm, f.Callee, vm.JitFastCallBudget()));
                }
                return (vm, f) =>
                {
                    if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                    try { return new JsValue(fd0(vm, f.Callee, vm.JitFastCallBudget())); }
                    catch (JitFastCallBailoutException b) { return b.Value; }
                };
            }
            case 1:
            {
                var fd1 = (JsJitFastD1)fastCall;
                if (!canBailout)
                {
                    return (vm, f) =>
                    {
                        if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                        ref readonly var a0 = ref f.Regs[f.Base];
                        if (u0 && !a0.IsNumber) return vm.JitDeoptResume(f);
                        return new JsValue(fd1(vm, f.Callee, u0 ? JsValue.LoadNumber(a0) : 0.0, vm.JitFastCallBudget()));
                    };
                }
                return (vm, f) =>
                {
                    if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                    ref readonly var a0 = ref f.Regs[f.Base];
                    if (u0 && !a0.IsNumber) return vm.JitDeoptResume(f);
                    try { return new JsValue(fd1(vm, f.Callee, u0 ? JsValue.LoadNumber(a0) : 0.0, vm.JitFastCallBudget())); }
                    catch (JitFastCallBailoutException b) { return b.Value; }
                };
            }
            case 2:
            {
                var fd2 = (JsJitFastD2)fastCall;
                if (!canBailout)
                {
                    return (vm, f) =>
                    {
                        if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                        var regs = f.Regs; int b = f.Base;
                        ref readonly var a0 = ref regs[b];
                        ref readonly var a1 = ref regs[b + 1];
                        if ((u0 && !a0.IsNumber) || (u1 && !a1.IsNumber)) return vm.JitDeoptResume(f);
                        return new JsValue(fd2(vm, f.Callee, u0 ? JsValue.LoadNumber(a0) : 0.0, u1 ? JsValue.LoadNumber(a1) : 0.0, vm.JitFastCallBudget()));
                    };
                }
                return (vm, f) =>
                {
                    if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                    var regs = f.Regs; int b = f.Base;
                    ref readonly var a0 = ref regs[b];
                    ref readonly var a1 = ref regs[b + 1];
                    if ((u0 && !a0.IsNumber) || (u1 && !a1.IsNumber)) return vm.JitDeoptResume(f);
                    try { return new JsValue(fd2(vm, f.Callee, u0 ? JsValue.LoadNumber(a0) : 0.0, u1 ? JsValue.LoadNumber(a1) : 0.0, vm.JitFastCallBudget())); }
                    catch (JitFastCallBailoutException ex) { return ex.Value; }
                };
            }
            case 3:
            {
                var fd3 = (JsJitFastD3)fastCall;
                if (!canBailout)
                {
                    return (vm, f) =>
                    {
                        if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                        var regs = f.Regs; int b = f.Base;
                        ref readonly var a0 = ref regs[b];
                        ref readonly var a1 = ref regs[b + 1];
                        ref readonly var a2 = ref regs[b + 2];
                        if ((u0 && !a0.IsNumber) || (u1 && !a1.IsNumber) || (u2 && !a2.IsNumber)) return vm.JitDeoptResume(f);
                        return new JsValue(fd3(vm, f.Callee, u0 ? JsValue.LoadNumber(a0) : 0.0, u1 ? JsValue.LoadNumber(a1) : 0.0, u2 ? JsValue.LoadNumber(a2) : 0.0, vm.JitFastCallBudget()));
                    };
                }
                return (vm, f) =>
                {
                    if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                    var regs = f.Regs; int b = f.Base;
                    ref readonly var a0 = ref regs[b];
                    ref readonly var a1 = ref regs[b + 1];
                    ref readonly var a2 = ref regs[b + 2];
                    if ((u0 && !a0.IsNumber) || (u1 && !a1.IsNumber) || (u2 && !a2.IsNumber)) return vm.JitDeoptResume(f);
                    try { return new JsValue(fd3(vm, f.Callee, u0 ? JsValue.LoadNumber(a0) : 0.0, u1 ? JsValue.LoadNumber(a1) : 0.0, u2 ? JsValue.LoadNumber(a2) : 0.0, vm.JitFastCallBudget())); }
                    catch (JitFastCallBailoutException ex) { return ex.Value; }
                };
            }
            default:
            {
                var fd4 = (JsJitFastD4)fastCall;
                if (!canBailout)
                {
                    return (vm, f) =>
                    {
                        if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                        var regs = f.Regs; int b = f.Base;
                        ref readonly var a0 = ref regs[b];
                        ref readonly var a1 = ref regs[b + 1];
                        ref readonly var a2 = ref regs[b + 2];
                        ref readonly var a3 = ref regs[b + 3];
                        if ((u0 && !a0.IsNumber) || (u1 && !a1.IsNumber) || (u2 && !a2.IsNumber) || (u3 && !a3.IsNumber)) return vm.JitDeoptResume(f);
                        return new JsValue(fd4(vm, f.Callee, u0 ? JsValue.LoadNumber(a0) : 0.0, u1 ? JsValue.LoadNumber(a1) : 0.0, u2 ? JsValue.LoadNumber(a2) : 0.0, u3 ? JsValue.LoadNumber(a3) : 0.0, vm.JitFastCallBudget()));
                    };
                }
                return (vm, f) =>
                {
                    if (f.Pc != 0) return vm.JitResumeInInterpreter(f);
                    var regs = f.Regs; int b = f.Base;
                    ref readonly var a0 = ref regs[b];
                    ref readonly var a1 = ref regs[b + 1];
                    ref readonly var a2 = ref regs[b + 2];
                    ref readonly var a3 = ref regs[b + 3];
                    if ((u0 && !a0.IsNumber) || (u1 && !a1.IsNumber) || (u2 && !a2.IsNumber) || (u3 && !a3.IsNumber)) return vm.JitDeoptResume(f);
                    try { return new JsValue(fd4(vm, f.Callee, u0 ? JsValue.LoadNumber(a0) : 0.0, u1 ? JsValue.LoadNumber(a1) : 0.0, u2 ? JsValue.LoadNumber(a2) : 0.0, u3 ? JsValue.LoadNumber(a3) : 0.0, vm.JitFastCallBudget())); }
                    catch (JitFastCallBailoutException ex) { return ex.Value; }
                };
            }
        }
    }

    // =========================================================================
    // 3. Tier 2 Specialized Emitters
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

    private static void EmitGetPropTier2(
        ILGenerator il, int pc, int dstWeb, int dstReg, int objReg, int propConst, int icIdx,
        RegKind dstKind, LocalBuilder? dstUnboxed, bool hasHandlers, Label lblLocalUnwind,
        LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locK,
        LocalBuilder locJsObj, LocalBuilder locObj, LocalBuilder locJsVal,
        Action<int, int, int, LocalBuilder> emitStoreDst)
    {
        var lblNotObj = il.DefineLabel();
        var lblShapeMiss = il.DefineLabel();
        var lblCheckProto = il.DefineLabel();
        var lblCheckNotFound = il.DefineLabel();
        var lblCheckGetter = il.DefineLabel();
        var lblCheckOwnGetter = il.DefineLabel();
        var lblInvokeGetter = il.DefineLabel();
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
        il.Emit(OpCodes.Bne_Un, lblCheckNotFound);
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

        // NotFound
        il.MarkLabel(lblCheckNotFound);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.NotFound);
        il.Emit(OpCodes.Bne_Un, lblCheckGetter);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_ProtoEpoch);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Initobj, typeof(JsValue));
        il.Emit(OpCodes.Br, lblHaveVal);

        // ProtoGetter
        il.MarkLabel(lblCheckGetter);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.ProtoGetter);
        il.Emit(OpCodes.Bne_Un, lblCheckOwnGetter);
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
        il.Emit(OpCodes.Br, lblInvokeGetter);

        // OwnGetter
        il.MarkLabel(lblCheckOwnGetter);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.OwnGetter);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelema, typeof(JsValue));
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Isinst, typeof(Accessor));
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locObj);
        il.Emit(OpCodes.Brfalse, lblSlow);

        il.MarkLabel(lblInvokeGetter);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, locObj);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsAccessor);
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Call, hasHandlers ? IlMeta.Vm_JitCallCachedGetterNoThrow : IlMeta.Vm_JitCallCachedGetter);
        il.Emit(OpCodes.Stloc, locJsVal);
        if (hasHandlers)
        {
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
            il.Emit(OpCodes.Bne_Un, lblHaveVal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, IlMeta.Vm_TakePending);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblLocalUnwind);
        }
        else
        {
            il.Emit(OpCodes.Br, lblHaveVal);
        }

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
            il.Emit(OpCodes.Stloc, dstUnboxed!);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblSlow); // > int.MaxValue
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

        // StringProtoData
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
        il.Emit(OpCodes.Call, hasHandlers ? IlMeta.Vm_JitGetPropSlowNoThrow : IlMeta.Vm_JitGetPropSlow);
        il.Emit(OpCodes.Stloc, locJsVal);
        if (hasHandlers)
        {
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
            il.Emit(OpCodes.Bne_Un, lblHaveVal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, IlMeta.Vm_TakePending);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblLocalUnwind);
        }

        il.MarkLabel(lblHaveVal);
        emitStoreDst(pc, dstWeb, dstReg, locJsVal);

        il.MarkLabel(lblDone);
    }

    private static void EmitSetPropTier2(
        ILGenerator il, int pc, int objReg, int propConst, int valWeb, int valReg, int icIdx, bool strict,
        RegKind valKind, LocalBuilder? valUnboxed, LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locK,
        LocalBuilder locJsObj, LocalBuilder locInt, Action<int> materializeWeb)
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
        materializeWeb(valWeb);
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

    private static void EmitGetElemTier2(
        ILGenerator il, int pc, int dstWeb, int dstReg, int objReg, int keyWeb, int keyReg, int icIdx,
        RegKind dstKind, RegKind keyKind, LocalBuilder? dstUnboxed, LocalBuilder? keyUnboxed,
        LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locJsObj, LocalBuilder locJsArr, LocalBuilder locArrItems,
        LocalBuilder locObj, LocalBuilder locDbl, LocalBuilder locInt, LocalBuilder locJsVal,
        Action<int> materializeWeb, Action<int, int, int, LocalBuilder> emitStoreDst)
    {
        var lblNotObj = il.DefineLabel();
        var lblCheckTa = il.DefineLabel();
        var lblCheckKeyedIc = il.DefineLabel();
        var lblSlow = il.DefineLabel();
        var lblHaveVal = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
        il.Emit(OpCodes.Bne_Un, lblNotObj);

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Stloc, locJsObj);

        // Extract non-negative integer index into locInt; on non-integer/non-number key jump to KeyedOwnData IC!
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
            il.Emit(OpCodes.Ble_Un, lblCheckKeyedIc);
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

        // Dense JsArray fast path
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

        // TypedArray ZERO-XOR unboxed fast path
        il.MarkLabel(lblCheckTa);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_ElementKind);
        il.EmitInt(JsObject.ElementKindTypedArray);
        il.Emit(OpCodes.Bne_Un, lblCheckKeyedIc);
        if (dstKind == RegKind.Double)
        {
            il.Emit(OpCodes.Ldloc, locJsObj);
            il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsTypedArray);
            il.Emit(OpCodes.Ldloc, locInt);
            il.Emit(OpCodes.Ldloca, dstUnboxed!);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitTypedGetDouble);
            il.Emit(OpCodes.Brtrue, lblDone);
            il.Emit(OpCodes.Br, lblSlow);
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
            il.Emit(OpCodes.Br, lblSlow);
        }

        // KeyedOwnData IC fast path (computed string/number key on shaped object: bin[e.o], env.vars[n], obj[idx])
        var lblKeyedNum = il.DefineLabel();
        var lblKeyedHit = il.DefineLabel();
        il.MarkLabel(lblCheckKeyedIc);
        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Stloc, locIc);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.KeyedOwnData);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Shape);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Shape);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Target);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locObj);
        il.Emit(OpCodes.Brfalse, lblKeyedNum);
        if (keyKind != RegKind.Boxed) il.Emit(OpCodes.Br, lblSlow);
        else
        {
            il.Emit(OpCodes.Ldloc, locObj);
            il.EmitRegAddr(locR0, keyReg);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
            il.Emit(OpCodes.Bne_Un, lblSlow);
            il.Emit(OpCodes.Br, lblKeyedHit);
        }

        il.MarkLabel(lblKeyedNum);
        if (keyKind == RegKind.Int32)
        {
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Ldloc, locIc);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
            il.Emit(OpCodes.Bne_Un, lblSlow);
        }
        else if (keyKind == RegKind.Double)
        {
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Ldloc, locIc);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
            il.Emit(OpCodes.Conv_R8);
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
            il.Emit(OpCodes.Ldloc, locIc);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Bne_Un, lblSlow);
        }

        il.MarkLabel(lblKeyedHit);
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

        // String character index fast path (str[idx])
        il.MarkLabel(lblNotObj);
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.StringBits);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        if (keyKind == RegKind.Int32)
        {
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Stloc, locInt);
        }
        else if (keyKind == RegKind.Double)
        {
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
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
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Ldloc, locDbl);
            il.Emit(OpCodes.Bne_Un, lblSlow);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitTryStringGetElem);
        il.Emit(OpCodes.Stloc, locJsVal);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
        il.Emit(OpCodes.Beq, lblSlow);
        il.Emit(OpCodes.Br, lblHaveVal);

        // Slow path
        il.MarkLabel(lblSlow);
        materializeWeb(keyWeb);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitRegAddr(locR0, objReg);
        il.EmitRegAddr(locR0, keyReg);
        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitGetElemSlow);
        il.Emit(OpCodes.Stloc, locJsVal);

        il.MarkLabel(lblHaveVal);
        emitStoreDst(pc, dstWeb, dstReg, locJsVal);

        il.MarkLabel(lblDone);
    }

    private static void EmitSetElemTier2(
        ILGenerator il, int pc, int objReg, int keyWeb, int keyReg, int valWeb, int valReg, int icIdx, bool strict,
        RegKind keyKind, RegKind valKind, LocalBuilder? keyUnboxed, LocalBuilder? valUnboxed,
        LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locJsObj, LocalBuilder locJsArr, LocalBuilder locArrItems,
        LocalBuilder locObj, LocalBuilder locDbl, LocalBuilder locInt, Action<int> materializeWeb)
    {
        var lblCheckTa = il.DefineLabel();
        var lblCheckAppend = il.DefineLabel();
        var lblCheckKeyedIc = il.DefineLabel();
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        void EmitStoreValToAddr()
        {
            if (valKind == RegKind.Double) { il.Emit(OpCodes.Ldloc, valUnboxed!); il.EmitStoreNumberToAddr(); }
            else if (valKind == RegKind.Int32) { il.Emit(OpCodes.Ldloc, valUnboxed!); il.Emit(OpCodes.Conv_R8); il.EmitStoreNumberToAddr(); }
            else { il.EmitRegAddr(locR0, valReg); il.Emit(OpCodes.Call, IlMeta.JsValue_Store); }
        }

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
        il.Emit(OpCodes.Bne_Un, lblSlow);

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Stloc, locJsObj);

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
            il.Emit(OpCodes.Ble_Un, lblCheckKeyedIc);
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

        // Dense JsArray fast write + exact-length append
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
        il.Emit(OpCodes.Bge_Un, lblCheckAppend);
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
        EmitStoreValToAddr();
        il.Emit(OpCodes.Br, lblDone);

        il.MarkLabel(lblCheckAppend);
        materializeWeb(valWeb);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldloc, locJsArr);
        il.Emit(OpCodes.Ldloc, locInt);
        il.EmitRegAddr(locR0, valReg);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitTryArrayAppend);
        il.Emit(OpCodes.Brtrue, lblDone);
        il.Emit(OpCodes.Br, lblSlow);

        // TypedArray ZERO-XOR unboxed fast write
        il.MarkLabel(lblCheckTa);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_ElementKind);
        il.EmitInt(JsObject.ElementKindTypedArray);
        il.Emit(OpCodes.Bne_Un, lblCheckKeyedIc);
        if (valKind <= RegKind.Double)
        {
            il.Emit(OpCodes.Ldloc, locJsObj);
            il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsTypedArray);
            il.Emit(OpCodes.Ldloc, locInt);
            if (valKind == RegKind.Double) il.Emit(OpCodes.Ldloc, valUnboxed!);
            else { il.Emit(OpCodes.Ldloc, valUnboxed!); il.Emit(OpCodes.Conv_R8); }
            il.Emit(OpCodes.Call, IlMeta.Vm_JitTypedSetDouble);
            il.Emit(OpCodes.Brtrue, lblDone);
            il.Emit(OpCodes.Br, lblSlow);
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
            il.Emit(OpCodes.Br, lblSlow);
        }

        // KeyedOwnData IC fast write
        var lblKeyedNum = il.DefineLabel();
        var lblKeyedHit = il.DefineLabel();
        il.MarkLabel(lblCheckKeyedIc);
        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Stloc, locIc);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.KeyedOwnData);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Shape);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Shape);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Target);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locObj);
        il.Emit(OpCodes.Brfalse, lblKeyedNum);
        if (keyKind != RegKind.Boxed) il.Emit(OpCodes.Br, lblSlow);
        else
        {
            il.Emit(OpCodes.Ldloc, locObj);
            il.EmitRegAddr(locR0, keyReg);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
            il.Emit(OpCodes.Bne_Un, lblSlow);
            il.Emit(OpCodes.Br, lblKeyedHit);
        }

        il.MarkLabel(lblKeyedNum);
        if (keyKind == RegKind.Int32)
        {
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Ldloc, locIc);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
            il.Emit(OpCodes.Bne_Un, lblSlow);
        }
        else if (keyKind == RegKind.Double)
        {
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Ldloc, locIc);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
            il.Emit(OpCodes.Conv_R8);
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
            il.Emit(OpCodes.Ldloc, locIc);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Bne_Un, lblSlow);
        }

        il.MarkLabel(lblKeyedHit);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelema, typeof(JsValue));
        EmitStoreValToAddr();
        il.Emit(OpCodes.Br, lblDone);

        il.MarkLabel(lblSlow);
        materializeWeb(keyWeb);
        materializeWeb(valWeb);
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

    private static void EmitSetElemKTier2(
        ILGenerator il, int pc, int resReg, int objReg, int keyWeb, int keyReg, int constIdx, int icIdx, bool strict,
        RegKind keyKind, LocalBuilder? keyUnboxed,
        LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locK, LocalBuilder locJsObj, LocalBuilder locJsArr, LocalBuilder locArrItems,
        LocalBuilder locObj, LocalBuilder locDbl, LocalBuilder locInt, Action<int> materializeWeb)
    {
        var lblCheckTa = il.DefineLabel();
        var lblCheckAppend = il.DefineLabel();
        var lblCheckKeyedIc = il.DefineLabel();
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
        il.Emit(OpCodes.Bne_Un, lblSlow);

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Stloc, locJsObj);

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
            il.Emit(OpCodes.Ble_Un, lblCheckKeyedIc);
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
        il.Emit(OpCodes.Bge_Un, lblCheckAppend);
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

        il.MarkLabel(lblCheckAppend);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldloc, locJsArr);
        il.Emit(OpCodes.Ldloc, locInt);
        il.EmitConstAddr(locK, constIdx);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitTryArrayAppend);
        il.Emit(OpCodes.Brtrue, lblDone);
        il.Emit(OpCodes.Br, lblSlow);

        il.MarkLabel(lblCheckTa);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_ElementKind);
        il.EmitInt(JsObject.ElementKindTypedArray);
        il.Emit(OpCodes.Bne_Un, lblCheckKeyedIc);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsTypedArray);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Conv_R8);
        il.EmitConstAddr(locK, constIdx);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitTypedSetFast);
        il.Emit(OpCodes.Brtrue, lblDone);
        il.Emit(OpCodes.Br, lblSlow);

        var lblKeyedNum = il.DefineLabel();
        var lblKeyedHit = il.DefineLabel();
        il.MarkLabel(lblCheckKeyedIc);
        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Stloc, locIc);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.KeyedOwnData);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Shape);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Shape);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Target);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locObj);
        il.Emit(OpCodes.Brfalse, lblKeyedNum);
        if (keyKind != RegKind.Boxed) il.Emit(OpCodes.Br, lblSlow);
        else
        {
            il.Emit(OpCodes.Ldloc, locObj);
            il.EmitRegAddr(locR0, keyReg);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
            il.Emit(OpCodes.Bne_Un, lblSlow);
            il.Emit(OpCodes.Br, lblKeyedHit);
        }

        il.MarkLabel(lblKeyedNum);
        if (keyKind == RegKind.Int32)
        {
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Ldloc, locIc);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
            il.Emit(OpCodes.Bne_Un, lblSlow);
        }
        else if (keyKind == RegKind.Double)
        {
            il.Emit(OpCodes.Ldloc, keyUnboxed!);
            il.Emit(OpCodes.Ldloc, locIc);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
            il.Emit(OpCodes.Conv_R8);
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
            il.Emit(OpCodes.Ldloc, locIc);
            il.Emit(OpCodes.Ldfld, IlMeta.Ic_Epoch);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Bne_Un, lblSlow);
        }

        il.MarkLabel(lblKeyedHit);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelema, typeof(JsValue));
        il.EmitConstAddr(locK, constIdx);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        il.Emit(OpCodes.Br, lblDone);

        il.MarkLabel(lblSlow);
        materializeWeb(keyWeb);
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

    internal static (BuiltinIntrinsic Id, MethodInfo? Method)? TryResolveMathIntrinsic(string propName, int argc)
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
                "tan" => (BuiltinIntrinsic.MathTan, IlMeta.Math_Tan),
                "cbrt" => (BuiltinIntrinsic.MathCbrt, IlMeta.Math_Cbrt),
                "log" => (BuiltinIntrinsic.MathLog, IlMeta.Math_Log),
                "log10" => (BuiltinIntrinsic.MathLog10, IlMeta.Math_Log10),
                "log2" => (BuiltinIntrinsic.MathLog2, IlMeta.Math_Log2),
                "exp" => (BuiltinIntrinsic.MathExp, IlMeta.Math_Exp),
                "sign" => (BuiltinIntrinsic.MathSign, IlMeta.Vm_JitMathSign),
                "fround" => (BuiltinIntrinsic.MathFround, IlMeta.Vm_JitMathFround),
                "clz32" => (BuiltinIntrinsic.MathClz32, IlMeta.Vm_JitMathClz32),
                "min" => (BuiltinIntrinsic.MathMin, null), // 1-arg Math.min(x) on number is identity
                "max" => (BuiltinIntrinsic.MathMax, null), // 1-arg Math.max(x) on number is identity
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
                "hypot" => (BuiltinIntrinsic.MathHypot, IlMeta.Vm_JitMathHypot2),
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
        if (argc == 4)
        {
            return propName switch
            {
                "min" => (BuiltinIntrinsic.MathMin, IlMeta.Vm_JitMathMin4),
                "max" => (BuiltinIntrinsic.MathMax, IlMeta.Vm_JitMathMax4),
                _ => null,
            };
        }
        return null;
    }

    private static (BuiltinIntrinsic Id, MethodInfo Method)? TryResolveNumberIsIntrinsic(string propName, int argc)
    {
        if (argc != 1) return null;
        return propName switch
        {
            "isFinite" => (BuiltinIntrinsic.NumberIsFinite, IlMeta.Vm_JitNumberIsFinite),
            "isNaN" => (BuiltinIntrinsic.NumberIsNaN, IlMeta.Vm_JitNumberIsNaN),
            "isInteger" => (BuiltinIntrinsic.NumberIsInteger, IlMeta.Vm_JitNumberIsInteger),
            "isSafeInteger" => (BuiltinIntrinsic.NumberIsSafeInteger, IlMeta.Vm_JitNumberIsSafeInteger),
            _ => null,
        };
    }

    private static (BuiltinIntrinsic Id, int Kind, bool IsSet)? TryResolveDataViewIntrinsic(string propName, int argc)
    {
        return propName switch
        {
            "getInt32" when argc is 1 or 2 => (BuiltinIntrinsic.DataViewGetInt32, 0, false),
            "getUint32" when argc is 1 or 2 => (BuiltinIntrinsic.DataViewGetUint32, 1, false),
            "getFloat64" when argc is 1 or 2 => (BuiltinIntrinsic.DataViewGetFloat64, 2, false),
            "setInt32" when argc is 2 or 3 => (BuiltinIntrinsic.DataViewSetInt32, 0, true),
            "setUint32" when argc is 2 or 3 => (BuiltinIntrinsic.DataViewSetUint32, 1, true),
            "setFloat64" when argc is 2 or 3 => (BuiltinIntrinsic.DataViewSetFloat64, 2, true),
            _ => null,
        };
    }

    /// <summary>Emits inline <c>depthRemaining = vm._spLimit - vm.Sp; if (depthRemaining &lt;= 0) vm.JitThrowStackOverflow();</c> onto the IL stack.</summary>
    private static void EmitInlineFastCallBudget(ILGenerator il)
    {
        var lblOk = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_SpLimit);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, IlMeta.Vm_Sp);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Bgt_S, lblOk);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitThrowStackOverflow);
        il.EmitInt(1);
        il.MarkLabel(lblOk);
    }

    /// <summary>Extracts an exact integer index from <paramref name="argReg"/> (<paramref name="argWeb"/>) into <paramref name="locInt"/>, branching to <paramref name="lblFail"/> otherwise.</summary>
    private static void EmitExtractIntArgOrBranch(
        ILGenerator il, BytecodeAnalysis a, int argWeb, int argReg, RegKind[] kinds, LocalBuilder?[] unboxed,
        LocalBuilder locR0, LocalBuilder locDbl, LocalBuilder locInt, Label lblFail)
    {
        if (a.TryGetConstInt32Web(argWeb, out int cv))
        {
            il.EmitInt(cv);
            il.Emit(OpCodes.Stloc, locInt);
        }
        else if (kinds[argWeb] == RegKind.Int32)
        {
            il.Emit(OpCodes.Ldloc, unboxed[argWeb]!);
            il.Emit(OpCodes.Stloc, locInt);
        }
        else if (kinds[argWeb] == RegKind.Double)
        {
            il.Emit(OpCodes.Ldloc, unboxed[argWeb]!);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Ldloc, unboxed[argWeb]!);
            il.Emit(OpCodes.Bne_Un, lblFail);
        }
        else
        {
            il.EmitRegAddr(locR0, argReg);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, 15L);
            il.Emit(OpCodes.Ble_Un, lblFail);
            il.EmitRegAddr(locR0, argReg);
            il.EmitLoadNumberFromAddr();
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locDbl);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Ldloc, locDbl);
            il.Emit(OpCodes.Bne_Un, lblFail);
        }
    }

    private static void EmitGuardedBuiltinDispatch(
        ILGenerator il, int pc, BytecodeAnalysis a, int dstWeb, int dstReg, int receiverReg, int argStart, int argc,
        string propName, RegKind[] kinds, LocalBuilder?[] unboxed,
        LocalBuilder locR0, LocalBuilder locBuiltin, LocalBuilder locJsArr, LocalBuilder locArrItems,
        LocalBuilder locInt, LocalBuilder locInt2, LocalBuilder locBool, LocalBuilder locJsVal, LocalBuilder locJsVal2, LocalBuilder locDbl,
        Label lblGeneral, Label lblHaveVal, Label lblDone,
        Action<int> materializeWeb, Action<int> emitLoadWebAsDouble, Action<int, int, int> emitStoreDoubleDst)
    {
        var mathIntrinsic = TryResolveMathIntrinsic(propName, argc);
        if (mathIntrinsic.HasValue)
        {
            var (id, method) = mathIntrinsic.Value;
            il.Emit(OpCodes.Ldloc, locBuiltin);
            il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
            il.EmitInt((int)id);
            il.Emit(OpCodes.Bne_Un, lblGeneral);

            for (int i = 0; i < argc; i++)
            {
                int aw = a.UseWeb(pc, argStart + i);
                if (kinds[aw] == RegKind.Boxed && !a.TryGetConstDoubleWeb(aw, out _))
                {
                    il.EmitRegAddr(locR0, argStart + i);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, 15L);
                    il.Emit(OpCodes.Ble_Un, lblGeneral);
                }
            }
            for (int i = 0; i < argc; i++) emitLoadWebAsDouble(a.UseWeb(pc, argStart + i));
            if (method != null) il.Emit(OpCodes.Call, method);
            emitStoreDoubleDst(pc, dstWeb, dstReg);
            il.Emit(OpCodes.Br, lblDone);
            return;
        }

        var numIsIntrinsic = TryResolveNumberIsIntrinsic(propName, argc);
        if (numIsIntrinsic.HasValue)
        {
            var (id, method) = numIsIntrinsic.Value;
            il.Emit(OpCodes.Ldloc, locBuiltin);
            il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
            il.EmitInt((int)id);
            il.Emit(OpCodes.Bne_Un, lblGeneral);

            int aw = a.UseWeb(pc, argStart);
            if (kinds[aw] == RegKind.Boxed && !a.TryGetConstDoubleWeb(aw, out _))
            {
                var lblIsNum = il.DefineLabel();
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                il.Emit(OpCodes.Ldc_I8, 15L);
                il.Emit(OpCodes.Bgt_Un_S, lblIsNum);
                // Number.is*(nonNumber) is always false without coercion!
                il.Emit(OpCodes.Call, IlMeta.JsValue_GetFalse);
                il.Emit(OpCodes.Stloc, locJsVal);
                il.Emit(OpCodes.Br, lblHaveVal);
                il.MarkLabel(lblIsNum);
            }
            emitLoadWebAsDouble(aw);
            il.Emit(OpCodes.Call, method);
            il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblHaveVal);
            return;
        }

        if (argc == 1 && propName == "fromCharCode")
        {
            il.Emit(OpCodes.Ldloc, locBuiltin);
            il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
            il.EmitInt((int)BuiltinIntrinsic.StringFromCharCode);
            il.Emit(OpCodes.Bne_Un, lblGeneral);
            int aw = a.UseWeb(pc, argStart);
            if (kinds[aw] == RegKind.Boxed && !a.TryGetConstDoubleWeb(aw, out _))
            {
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                il.Emit(OpCodes.Ldc_I8, 15L);
                il.Emit(OpCodes.Ble_Un, lblGeneral);
            }
            il.Emit(OpCodes.Ldarg_0);
            emitLoadWebAsDouble(aw);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitStringFromCharCode);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblHaveVal);
            return;
        }

        if (receiverReg < 0) return;

        if (argc == 1 && propName is "charCodeAt" or "charAt" or "codePointAt")
        {
            var id = propName == "charCodeAt"
                ? BuiltinIntrinsic.StringCharCodeAt
                : propName == "charAt"
                    ? BuiltinIntrinsic.StringCharAt
                    : BuiltinIntrinsic.StringCodePointAt;
            il.Emit(OpCodes.Ldloc, locBuiltin);
            il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
            il.EmitInt((int)id);
            il.Emit(OpCodes.Bne_Un, lblGeneral);
            il.EmitRegAddr(locR0, receiverReg);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.StringBits);
            il.Emit(OpCodes.Bne_Un, lblGeneral);

            EmitExtractIntArgOrBranch(il, a, a.UseWeb(pc, argStart), argStart, kinds, unboxed, locR0, locDbl, locInt, lblGeneral);

            if (id == BuiltinIntrinsic.StringCharCodeAt)
            {
                il.EmitRegAddr(locR0, receiverReg);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitStringCharCodeAt);
                emitStoreDoubleDst(pc, dstWeb, dstReg);
                il.Emit(OpCodes.Br, lblDone);
            }
            else if (id == BuiltinIntrinsic.StringCharAt)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.EmitRegAddr(locR0, receiverReg);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitStringCharAt);
                il.Emit(OpCodes.Stloc, locJsVal);
                il.Emit(OpCodes.Br, lblHaveVal);
            }
            else
            {
                il.EmitRegAddr(locR0, receiverReg);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitStringCodePointAt);
                il.Emit(OpCodes.Stloc, locJsVal);
                il.Emit(OpCodes.Br, lblHaveVal);
            }
            return;
        }

        if (argc == 1 && propName == "push")
        {
            var lblSlowPush = il.DefineLabel();
            var lblPushDone = il.DefineLabel();
            int aw = a.UseWeb(pc, argStart);
            il.Emit(OpCodes.Ldloc, locBuiltin);
            il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
            il.EmitInt((int)BuiltinIntrinsic.ArrayPush);
            il.Emit(OpCodes.Bne_Un, lblGeneral);
            il.EmitRegAddr(locR0, receiverReg);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
            il.Emit(OpCodes.Bne_Un, lblGeneral);
            il.EmitRegAddr(locR0, receiverReg);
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
            if (kinds[aw] <= RegKind.Double || a.TryGetConstDoubleWeb(aw, out _)) { emitLoadWebAsDouble(aw); il.EmitStoreNumberToAddr(); }
            else { il.EmitRegAddr(locR0, argStart); il.Emit(OpCodes.Call, IlMeta.JsValue_Store); }
            il.Emit(OpCodes.Ldloc, locJsArr);
            il.Emit(OpCodes.Ldloc, locInt);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stfld, IlMeta.JsArray_Length);
            il.Emit(OpCodes.Br, lblPushDone);

            il.MarkLabel(lblSlowPush);
            materializeWeb(aw);
            il.Emit(OpCodes.Ldloc, locJsArr);
            il.EmitRegAddr(locR0, argStart);
            il.Emit(OpCodes.Ldobj, typeof(JsValue));
            il.Emit(OpCodes.Call, IlMeta.JsArray_Push);

            il.MarkLabel(lblPushDone);
            il.Emit(OpCodes.Ldloc, locJsArr);
            il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
            il.Emit(OpCodes.Conv_R_Un);
            il.Emit(OpCodes.Conv_R8);
            emitStoreDoubleDst(pc, dstWeb, dstReg);
            il.Emit(OpCodes.Br, lblDone);
            return;
        }

        if (argc == 0 && propName == "pop")
        {
            il.Emit(OpCodes.Ldloc, locBuiltin);
            il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
            il.EmitInt((int)BuiltinIntrinsic.ArrayPop);
            il.Emit(OpCodes.Bne_Un, lblGeneral);
            il.EmitRegAddr(locR0, receiverReg);
            il.Emit(OpCodes.Ldloca, locJsVal2);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitTryArrayPop);
            il.Emit(OpCodes.Brfalse, lblGeneral);
            il.Emit(OpCodes.Ldloc, locJsVal2);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblHaveVal);
            return;
        }

        if (argc == 1 && propName == "get")
        {
            int kw = a.UseWeb(pc, argStart);
            il.Emit(OpCodes.Ldloc, locBuiltin);
            il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
            il.EmitInt((int)BuiltinIntrinsic.MapGet);
            il.Emit(OpCodes.Bne_Un, lblGeneral);
            il.EmitRegAddr(locR0, receiverReg);
            if (kinds[kw] <= RegKind.Double || a.TryGetConstDoubleWeb(kw, out _))
            {
                emitLoadWebAsDouble(kw);
                il.Emit(OpCodes.Ldloca, locJsVal2);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitTryMapGetDouble);
            }
            else
            {
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Ldloca, locJsVal2);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitTryMapGet);
            }
            il.Emit(OpCodes.Brfalse, lblGeneral);
            il.Emit(OpCodes.Ldloc, locJsVal2);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblHaveVal);
            return;
        }

        if (argc == 1 && propName == "has")
        {
            int kw = a.UseWeb(pc, argStart);
            bool unboxedKey = kinds[kw] <= RegKind.Double || a.TryGetConstDoubleWeb(kw, out _);
            var lblCheckMapHas = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, locBuiltin);
            il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
            il.EmitInt((int)BuiltinIntrinsic.SetHas);
            il.Emit(OpCodes.Bne_Un, lblCheckMapHas);
            il.EmitRegAddr(locR0, receiverReg);
            if (unboxedKey) { emitLoadWebAsDouble(kw); il.Emit(OpCodes.Ldloca, locBool); il.Emit(OpCodes.Call, IlMeta.Vm_JitTrySetHasDouble); }
            else { il.EmitRegAddr(locR0, argStart); il.Emit(OpCodes.Ldloca, locBool); il.Emit(OpCodes.Call, IlMeta.Vm_JitTrySetHas); }
            il.Emit(OpCodes.Brfalse, lblGeneral);
            il.Emit(OpCodes.Ldloc, locBool);
            il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblHaveVal);

            il.MarkLabel(lblCheckMapHas);
            il.Emit(OpCodes.Ldloc, locInt);
            il.EmitInt((int)BuiltinIntrinsic.MapHas);
            il.Emit(OpCodes.Bne_Un, lblGeneral);
            il.EmitRegAddr(locR0, receiverReg);
            if (unboxedKey) { emitLoadWebAsDouble(kw); il.Emit(OpCodes.Ldloca, locBool); il.Emit(OpCodes.Call, IlMeta.Vm_JitTryMapHasDouble); }
            else { il.EmitRegAddr(locR0, argStart); il.Emit(OpCodes.Ldloca, locBool); il.Emit(OpCodes.Call, IlMeta.Vm_JitTryMapHas); }
            il.Emit(OpCodes.Brfalse, lblGeneral);
            il.Emit(OpCodes.Ldloc, locBool);
            il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblHaveVal);
            return;
        }

        if (argc == 2 && propName == "set")
        {
            il.Emit(OpCodes.Ldloc, locBuiltin);
            il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
            il.EmitInt((int)BuiltinIntrinsic.MapSet);
            il.Emit(OpCodes.Bne_Un, lblGeneral);
            materializeWeb(a.UseWeb(pc, argStart));
            materializeWeb(a.UseWeb(pc, argStart + 1));
            il.Emit(OpCodes.Ldarg_0);
            il.EmitRegAddr(locR0, receiverReg);
            il.EmitRegAddr(locR0, argStart);
            il.EmitRegAddr(locR0, argStart + 1);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitTryMapSet);
            il.Emit(OpCodes.Brfalse, lblGeneral);
            il.EmitRegAddr(locR0, receiverReg);
            il.Emit(OpCodes.Ldobj, typeof(JsValue));
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblHaveVal);
            return;
        }

        if (argc == 1 && propName == "add")
        {
            int kw = a.UseWeb(pc, argStart);
            il.Emit(OpCodes.Ldloc, locBuiltin);
            il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
            il.EmitInt((int)BuiltinIntrinsic.SetAdd);
            il.Emit(OpCodes.Bne_Un, lblGeneral);
            il.Emit(OpCodes.Ldarg_0);
            il.EmitRegAddr(locR0, receiverReg);
            if (kinds[kw] <= RegKind.Double || a.TryGetConstDoubleWeb(kw, out _))
            {
                emitLoadWebAsDouble(kw);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitTrySetAddDouble);
            }
            else
            {
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitTrySetAdd);
            }
            il.Emit(OpCodes.Brfalse, lblGeneral);
            il.EmitRegAddr(locR0, receiverReg);
            il.Emit(OpCodes.Ldobj, typeof(JsValue));
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblHaveVal);
            return;
        }

        if (argc == 1 && propName == "delete")
        {
            int kw = a.UseWeb(pc, argStart);
            bool unboxedKey = kinds[kw] <= RegKind.Double || a.TryGetConstDoubleWeb(kw, out _);
            var lblCheckMapDel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, locBuiltin);
            il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locInt);
            il.EmitInt((int)BuiltinIntrinsic.SetDelete);
            il.Emit(OpCodes.Bne_Un, lblCheckMapDel);
            il.EmitRegAddr(locR0, receiverReg);
            if (unboxedKey) { emitLoadWebAsDouble(kw); il.Emit(OpCodes.Ldloca, locBool); il.Emit(OpCodes.Call, IlMeta.Vm_JitTrySetDeleteDouble); }
            else { il.EmitRegAddr(locR0, argStart); il.Emit(OpCodes.Ldloca, locBool); il.Emit(OpCodes.Call, IlMeta.Vm_JitTrySetDelete); }
            il.Emit(OpCodes.Brfalse, lblGeneral);
            il.Emit(OpCodes.Ldloc, locBool);
            il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblHaveVal);

            il.MarkLabel(lblCheckMapDel);
            il.Emit(OpCodes.Ldloc, locInt);
            il.EmitInt((int)BuiltinIntrinsic.MapDelete);
            il.Emit(OpCodes.Bne_Un, lblGeneral);
            materializeWeb(kw);
            il.EmitRegAddr(locR0, receiverReg);
            il.EmitRegAddr(locR0, argStart);
            il.Emit(OpCodes.Ldloca, locBool);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitTryMapDelete);
            il.Emit(OpCodes.Brfalse, lblGeneral);
            il.Emit(OpCodes.Ldloc, locBool);
            il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblHaveVal);
            return;
        }

        var dvIntrinsic = TryResolveDataViewIntrinsic(propName, argc);
        if (dvIntrinsic.HasValue)
        {
            var (id, dvKind, isSet) = dvIntrinsic.Value;
            il.Emit(OpCodes.Ldloc, locBuiltin);
            il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
            il.EmitInt((int)id);
            il.Emit(OpCodes.Bne_Un, lblGeneral);

            EmitExtractIntArgOrBranch(il, a, a.UseWeb(pc, argStart), argStart, kinds, unboxed, locR0, locDbl, locInt, lblGeneral);

            if (!isSet)
            {
                // getInt32 / getUint32 / getFloat64(offset [, littleEndian])
                if (argc == 2)
                    EmitLoadTruthyAsBool(il, a, a.UseWeb(pc, argStart + 1), argStart + 1, kinds, unboxed, locR0, locInt2);
                else
                {
                    il.EmitInt(0);
                    il.Emit(OpCodes.Stloc, locInt2);
                }
                il.EmitRegAddr(locR0, receiverReg);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Ldloc, locInt2);
                il.EmitInt(dvKind);
                if (kinds[dstWeb] == RegKind.Double)
                {
                    il.Emit(OpCodes.Ldloca, unboxed[dstWeb]!);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitTryDataViewGet);
                    il.Emit(OpCodes.Brfalse, lblGeneral);
                    il.Emit(OpCodes.Br, lblDone);
                }
                else
                {
                    il.Emit(OpCodes.Ldloca, locDbl);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitTryDataViewGet);
                    il.Emit(OpCodes.Brfalse, lblGeneral);
                    il.Emit(OpCodes.Ldloc, locDbl);
                    emitStoreDoubleDst(pc, dstWeb, dstReg);
                    il.Emit(OpCodes.Br, lblDone);
                }
            }
            else
            {
                // setInt32 / setUint32 / setFloat64(offset, val [, littleEndian])
                int valW = a.UseWeb(pc, argStart + 1);
                if (kinds[valW] == RegKind.Boxed && !a.TryGetConstDoubleWeb(valW, out _))
                {
                    il.EmitRegAddr(locR0, argStart + 1);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, 15L);
                    il.Emit(OpCodes.Ble_Un, lblGeneral);
                }
                if (argc == 3)
                    EmitLoadTruthyAsBool(il, a, a.UseWeb(pc, argStart + 2), argStart + 2, kinds, unboxed, locR0, locInt2);
                else
                {
                    il.EmitInt(0);
                    il.Emit(OpCodes.Stloc, locInt2);
                }
                il.EmitRegAddr(locR0, receiverReg);
                il.Emit(OpCodes.Ldloc, locInt);
                emitLoadWebAsDouble(valW);
                il.Emit(OpCodes.Ldloc, locInt2);
                il.EmitInt(dvKind);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitTryDataViewSet);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.Emit(OpCodes.Ldloca, locJsVal);
                il.Emit(OpCodes.Initobj, typeof(JsValue));
                il.Emit(OpCodes.Br, lblHaveVal);
            }
        }
    }

    private static void EmitLoadTruthyAsBool(
        ILGenerator il, BytecodeAnalysis a, int web, int reg, RegKind[] kinds, LocalBuilder?[] unboxed,
        LocalBuilder locR0, LocalBuilder dstIntBool)
    {
        if (a.TryGetConstInt32Web(web, out int cv))
        {
            il.EmitInt(cv != 0 ? 1 : 0);
        }
        else if (kinds[web] == RegKind.Int32)
        {
            il.Emit(OpCodes.Ldloc, unboxed[web]!);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Cgt_Un);
        }
        else if (kinds[web] == RegKind.Double)
        {
            il.Emit(OpCodes.Ldloc, unboxed[web]!);
            il.Emit(OpCodes.Call, IlMeta.Math_Abs);
            il.Emit(OpCodes.Ldc_R8, 0.0);
            il.Emit(OpCodes.Cgt);
        }
        else
        {
            il.EmitRegAddr(locR0, reg);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitTruthy);
        }
        il.Emit(OpCodes.Stloc, dstIntBool);
    }

    private static bool CheckBuiltinPriority(string? propName, int argc, bool hasReceiver)
    {
        if (propName == null) return false;
        if (TryResolveMathIntrinsic(propName, argc).HasValue) return true;
        if (TryResolveNumberIsIntrinsic(propName, argc).HasValue) return true;
        if (argc == 1 && propName == "fromCharCode") return true;
        if (!hasReceiver) return false;
        if (argc == 1 && propName is "charCodeAt" or "charAt" or "codePointAt" or "has" or "add" or "delete") return true;
        if (TryResolveDataViewIntrinsic(propName, argc).HasValue) return true;
        return false;
    }

    private static bool CheckHasAnyIntrinsic(string? propName, int argc, bool hasReceiver)
    {
        if (propName == null) return false;
        if (CheckBuiltinPriority(propName, argc, hasReceiver)) return true;
        if (!hasReceiver) return false;
        return (argc == 1 && propName is "push" or "get")
            || (argc == 0 && propName == "pop")
            || (argc == 2 && propName == "set");
    }

    private static void EmitCallTier2(
        ILGenerator il, int pc, BytecodeAnalysis a, int dstWeb, int dstReg, int fnReg, int thisReg, int argStart, int argc,
        string? knownPropName, JsJitOptions options, bool hasHandlers, Label lblLocalUnwind,
        RegKind[] kinds, LocalBuilder?[] unboxed, Dictionary<Type, LocalBuilder> fastCallLocals,
        LocalBuilder locR0, LocalBuilder locClosure, LocalBuilder locBuiltin, LocalBuilder locJsArr, LocalBuilder locArrItems,
        LocalBuilder locInt, LocalBuilder locInt2, LocalBuilder locBool, LocalBuilder locJsVal, LocalBuilder locJsVal2, LocalBuilder locDbl,
        Action<int> materializeWeb, Action<int> emitLoadWebAsDouble,
        Action<int, int, int, LocalBuilder> emitStoreDst, Action<int, int, int> emitStoreDoubleDst)
    {
        LocalBuilder GetFastLocal(Type t) =>
            fastCallLocals.TryGetValue(t, out var lb) ? lb : (fastCallLocals[t] = il.DeclareLocal(t));
        var lblNormalClosure = il.DefineLabel();
        var lblCheckClosure = il.DefineLabel();
        var lblCheckBuiltin = il.DefineLabel();
        var lblGeneral = il.DefineLabel();
        var lblHaveVal = il.DefineLabel();
        var lblDone = il.DefineLabel();

        bool hasIntrinsic = options.EnableIntrinsics && CheckHasAnyIntrinsic(knownPropName, argc, thisReg >= 0);
        bool builtinFirst = options.EnableIntrinsics && CheckBuiltinPriority(knownPropName, argc, thisReg >= 0);

        il.EmitSetPc(pc + 1);
        if (builtinFirst)
            il.Emit(OpCodes.Br, lblCheckBuiltin);

        il.MarkLabel(lblCheckClosure);
        il.EmitRegAddr(locR0, fnReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Isinst, typeof(JsClosure));
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locClosure);
        il.Emit(OpCodes.Brfalse, (hasIntrinsic && !builtinFirst) ? lblCheckBuiltin : lblGeneral);

        // Fast-call dispatch when calling a pure-numeric JsClosure with 0..4 unboxed args!
        bool allArgsUnboxed = options.EnableFastCalls && thisReg < 0 && argc <= 4;
        if (allArgsUnboxed)
        {
            for (int i = 0; i < argc; i++)
            {
                int aw = a.UseWeb(pc, argStart + i);
                if (kinds[aw] == RegKind.Boxed && !a.TryGetConstDoubleWeb(aw, out _)) { allArgsUnboxed = false; break; }
            }
        }
        if (allArgsUnboxed && !hasHandlers && kinds[dstWeb] == RegKind.Double)
        {
            var fastType = argc switch
            {
                0 => typeof(JsJitFastD0),
                1 => typeof(JsJitFastD1),
                2 => typeof(JsJitFastD2),
                3 => typeof(JsJitFastD3),
                _ => typeof(JsJitFastD4),
            };
            var invokeMethod = argc switch
            {
                0 => IlMeta.FastD0_Invoke,
                1 => IlMeta.FastD1_Invoke,
                2 => IlMeta.FastD2_Invoke,
                3 => IlMeta.FastD3_Invoke,
                _ => IlMeta.FastD4_Invoke,
            };
            var locFast = GetFastLocal(fastType);
            il.Emit(OpCodes.Ldloc, locClosure);
            il.Emit(OpCodes.Ldfld, IlMeta.JsClosure_Feedback);
            il.Emit(OpCodes.Ldfld, IlMeta.Feedback_JitFastEntry);
            il.Emit(OpCodes.Isinst, fastType);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locFast);
            il.Emit(OpCodes.Brfalse, lblNormalClosure);

            il.Emit(OpCodes.Ldloc, locFast);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, locClosure);
            for (int i = 0; i < argc; i++) emitLoadWebAsDouble(a.UseWeb(pc, argStart + i));
            EmitInlineFastCallBudget(il);
            il.Emit(OpCodes.Callvirt, invokeMethod);
            il.Emit(OpCodes.Stloc, unboxed[dstWeb]!);
            il.Emit(OpCodes.Br, lblDone);
        }
        else if (allArgsUnboxed && (argc is 1 or 2) && kinds[dstWeb] == RegKind.Boxed)
        {
            // Fast boolean predicate call (JsJitFastB1 / JsJitFastB2) -> zero frame push!
            var fastBoolType = argc == 1 ? typeof(JsJitFastB1) : typeof(JsJitFastB2);
            var invokeBool = argc == 1 ? IlMeta.FastB1_Invoke : IlMeta.FastB2_Invoke;
            var locFastB = GetFastLocal(fastBoolType);
            il.Emit(OpCodes.Ldloc, locClosure);
            il.Emit(OpCodes.Ldfld, IlMeta.JsClosure_Feedback);
            il.Emit(OpCodes.Ldfld, IlMeta.Feedback_JitFastEntry);
            il.Emit(OpCodes.Isinst, fastBoolType);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locFastB);
            il.Emit(OpCodes.Brfalse, lblNormalClosure);

            il.Emit(OpCodes.Ldloc, locFastB);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, locClosure);
            for (int i = 0; i < argc; i++) emitLoadWebAsDouble(a.UseWeb(pc, argStart + i));
            EmitInlineFastCallBudget(il);
            il.Emit(OpCodes.Callvirt, invokeBool);
            il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblHaveVal);
        }

        il.MarkLabel(lblNormalClosure);
        for (int i = 0; i < argc; i++) materializeWeb(a.UseWeb(pc, argStart + i));
        if (thisReg >= 0) materializeWeb(a.UseWeb(pc, thisReg));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, locClosure);
        il.EmitInt(thisReg);
        il.EmitInt(argStart);
        il.EmitInt(argc);
        il.Emit(OpCodes.Call, hasHandlers ? IlMeta.Vm_JitCallClosureNoThrow : IlMeta.Vm_JitCallClosure);
        il.Emit(OpCodes.Stloc, locJsVal);
        if (hasHandlers)
        {
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
            il.Emit(OpCodes.Bne_Un, lblHaveVal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, IlMeta.Vm_TakePending);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblLocalUnwind);
        }
        else
        {
            il.Emit(OpCodes.Br, lblHaveVal);
        }

        if (hasIntrinsic)
        {
            il.MarkLabel(lblCheckBuiltin);
            il.EmitRegAddr(locR0, fnReg);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
            il.Emit(OpCodes.Isinst, typeof(JsBuiltin));
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locBuiltin);
            il.Emit(OpCodes.Brfalse, builtinFirst ? lblCheckClosure : lblGeneral);

            EmitGuardedBuiltinDispatch(il, pc, a, dstWeb, dstReg, thisReg, argStart, argc, knownPropName!,
                kinds, unboxed, locR0, locBuiltin, locJsArr, locArrItems, locInt, locInt2, locBool, locJsVal, locJsVal2, locDbl,
                lblGeneral, lblHaveVal, lblDone, materializeWeb, emitLoadWebAsDouble, emitStoreDoubleDst);
        }

        il.MarkLabel(lblGeneral);
        for (int i = 0; i < argc; i++) materializeWeb(a.UseWeb(pc, argStart + i));
        if (thisReg >= 0) materializeWeb(a.UseWeb(pc, thisReg));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.EmitRegAddr(locR0, fnReg);
        il.Emit(OpCodes.Ldobj, typeof(JsValue));
        il.EmitInt(thisReg);
        il.EmitInt(argStart);
        il.EmitInt(argc);
        il.Emit(OpCodes.Call, hasHandlers ? IlMeta.Vm_JitCallGeneralNoThrow : IlMeta.Vm_JitCallGeneral);
        il.Emit(OpCodes.Stloc, locJsVal);
        if (hasHandlers)
        {
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
            il.Emit(OpCodes.Bne_Un, lblHaveVal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, IlMeta.Vm_TakePending);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblLocalUnwind);
        }

        il.MarkLabel(lblHaveVal);
        emitStoreDst(pc, dstWeb, dstReg, locJsVal);
        il.MarkLabel(lblDone);
    }

    private static void EmitCallMethodTier2(
        ILGenerator il, int pc, BytecodeAnalysis a, int dstWeb, int dstReg, int objReg, int propConst, int icIdx, int argStart, int argc,
        string propName, JsJitOptions options, bool hasHandlers, Label lblLocalUnwind,
        RegKind[] kinds, LocalBuilder?[] unboxed,
        LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locK, LocalBuilder locJsObj, LocalBuilder locJsArr,
        LocalBuilder locArrItems, LocalBuilder locClosure, LocalBuilder locBuiltin, LocalBuilder locInt, LocalBuilder locInt2,
        LocalBuilder locBool, LocalBuilder locJsVal, LocalBuilder locJsVal2, LocalBuilder locDbl,
        Action<int> materializeWeb, Action<int> emitLoadWebAsDouble,
        Action<int, int, int, LocalBuilder> emitStoreDst, Action<int, int, int> emitStoreDoubleDst)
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
        il.Emit(OpCodes.Call, hasHandlers ? IlMeta.Vm_JitGetPropSlowNoThrow : IlMeta.Vm_JitGetPropSlow);
        il.Emit(OpCodes.Stloc, locJsVal);
        if (hasHandlers)
        {
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
            il.Emit(OpCodes.Bne_Un, lblHaveFn);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, IlMeta.Vm_TakePending);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblLocalUnwind);
        }

        il.MarkLabel(lblHaveFn);
        il.EmitSetPc(pc + 1);

        bool hasIntrinsic = options.EnableIntrinsics && CheckHasAnyIntrinsic(propName, argc, hasReceiver: true);
        bool builtinFirst = options.EnableIntrinsics && CheckBuiltinPriority(propName, argc, hasReceiver: true);

        if (builtinFirst)
            il.Emit(OpCodes.Br, lblCheckBuiltin);

        il.MarkLabel(lblCheckClosure);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Isinst, typeof(JsClosure));
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locClosure);
        il.Emit(OpCodes.Brfalse, (hasIntrinsic && !builtinFirst) ? lblCheckBuiltin : lblGeneral);

        for (int i = 0; i < argc; i++) materializeWeb(a.UseWeb(pc, argStart + i));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, locClosure);
        il.EmitInt(objReg);
        il.EmitInt(argStart);
        il.EmitInt(argc);
        il.Emit(OpCodes.Call, hasHandlers ? IlMeta.Vm_JitCallClosureNoThrow : IlMeta.Vm_JitCallClosure);
        il.Emit(OpCodes.Stloc, locJsVal);
        if (hasHandlers)
        {
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
            il.Emit(OpCodes.Bne_Un, lblHaveVal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, IlMeta.Vm_TakePending);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblLocalUnwind);
        }
        else
        {
            il.Emit(OpCodes.Br, lblHaveVal);
        }

        if (hasIntrinsic)
        {
            il.MarkLabel(lblCheckBuiltin);
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
            il.Emit(OpCodes.Isinst, typeof(JsBuiltin));
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locBuiltin);
            il.Emit(OpCodes.Brfalse, builtinFirst ? lblCheckClosure : lblGeneral);

            EmitGuardedBuiltinDispatch(il, pc, a, dstWeb, dstReg, objReg, argStart, argc, propName,
                kinds, unboxed, locR0, locBuiltin, locJsArr, locArrItems, locInt, locInt2, locBool, locJsVal, locJsVal2, locDbl,
                lblGeneral, lblHaveVal, lblDone, materializeWeb, emitLoadWebAsDouble, emitStoreDoubleDst);
        }

        il.MarkLabel(lblGeneral);
        for (int i = 0; i < argc; i++) materializeWeb(a.UseWeb(pc, argStart + i));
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
        il.Emit(OpCodes.Call, hasHandlers ? IlMeta.Vm_JitCallMethodGeneralNoThrow : IlMeta.Vm_JitCallMethodGeneral);
        il.Emit(OpCodes.Stloc, locJsVal);
        if (hasHandlers)
        {
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
            il.Emit(OpCodes.Bne_Un, lblHaveVal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, IlMeta.Vm_TakePending);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblLocalUnwind);
        }

        il.MarkLabel(lblHaveVal);
        emitStoreDst(pc, dstWeb, dstReg, locJsVal);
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
