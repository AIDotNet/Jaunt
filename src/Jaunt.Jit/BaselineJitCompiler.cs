using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using Jaunt.Compiler;
using Jaunt.Runtime;

namespace Jaunt.Jit;

/// <summary>
/// Tier 1 Baseline Bytecode-to-IL JIT compiler.
/// Translates every verified Jaunt bytecode instruction into direct CLR IL (compiled to native x64/ARM64 by RyuJIT),
/// eliminating interpreter dispatch overhead while preserving 100% ECMA-262 semantics, inline caches, budgets,
/// exception handler tables, and OSR loop entry. Never deoptimizes.
/// </summary>
internal static class BaselineJitCompiler
{
    public static JsJitEntry Compile(FunctionTemplate t, JsJitOptions options)
    {
        var dm = new DynamicMethod(
            name: "Jaunt_T1_" + (string.IsNullOrEmpty(t.Name) ? "anon" : t.Name),
            returnType: typeof(JsValue),
            parameterTypes: new[] { typeof(Vm), typeof(Frame) },
            owner: typeof(Vm),
            skipVisibility: true);

        var il = dm.GetILGenerator();
        var code = t.Code;
        bool hasHandlers = t.Handlers.Length > 0;
        bool isStrict = t.IsStrict;

        // ---- Locals (typed locals eliminate Castclass storms on hot property/array/IC paths!)
        // arg0 = Vm vm, arg1 = Frame f
        var locR0 = il.DeclareLocal(typeof(JsValue).MakeByRefType()); // ref JsValue r0 = ref f.Regs[f.Base]
        var locIcs = t.IcCount > 0 ? il.DeclareLocal(typeof(IcEntry[])) : null;
        var locIc = t.IcCount > 0 ? il.DeclareLocal(typeof(IcEntry).MakeByRefType()) : null;
        var locK = t.Constants.Length > 0 ? il.DeclareLocal(typeof(JsValue[])) : null;
        var locInt = il.DeclareLocal(typeof(int));
        var locInt2 = il.DeclareLocal(typeof(int));
        var locDbl = il.DeclareLocal(typeof(double));
        var locObj = il.DeclareLocal(typeof(object));
        var locJsObj = il.DeclareLocal(typeof(JsObject));
        var locJsArr = il.DeclareLocal(typeof(JsArray));
        var locArrItems = il.DeclareLocal(typeof(JsValue[]));
        var locClosure = il.DeclareLocal(typeof(JsClosure));
        var locBuiltin = il.DeclareLocal(typeof(JsBuiltin));
        var locJsVal = il.DeclareLocal(typeof(JsValue));
        var locJsVal2 = il.DeclareLocal(typeof(JsValue));
        var locEnv = il.DeclareLocal(typeof(Env));
        var locRet = hasHandlers ? il.DeclareLocal(typeof(JsValue)) : null;
        var locMySp = hasHandlers ? il.DeclareLocal(typeof(int)) : null;
        var locHandlerPc = hasHandlers ? il.DeclareLocal(typeof(int)) : null;

        // ---- Map every instruction PC to an IL Label, and collect OSR / handler dispatch PCs
        var labels = new Dictionary<int, Label>(code.Length / 3 + 4);
        var entryPcs = new SortedSet<int>();
        var handlerTargets = hasHandlers ? new SortedSet<int>() : null;
        for (int pc = 0; pc < code.Length; pc += OpInfo.Length(code, pc))
        {
            labels[pc] = il.DefineLabel();
            var op = (Op)code[pc];
            // Backward jump targets are OSR entry points
            int? jmpTarget = GetJumpTarget(code, pc, op);
            if (jmpTarget.HasValue && jmpTarget.Value <= pc)
                entryPcs.Add(jmpTarget.Value);
        }
        if (hasHandlers)
        {
            foreach (var h in t.Handlers)
            {
                entryPcs.Add(h.Target);
                handlerTargets!.Add(h.Target);
            }
        }

        // ---- Prologue: load r0, ics, k, mySp
        // r0 = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(f.Regs), f.Base);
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
        }

        var lblExitReturn = hasHandlers ? il.DefineLabel() : default;
        var lblTryTop = hasHandlers ? il.DefineLabel() : default;
        var lblAfterCatch = hasHandlers ? il.DefineLabel() : default;
        var lblLocalUnwind = hasHandlers ? il.DefineLabel() : default;

        if (hasHandlers)
        {
            il.MarkLabel(lblTryTop);
            il.BeginExceptionBlock();
        }

        // ---- OSR / exception-handler resume dispatch (when f.Pc != 0)
        if (entryPcs.Count > 0)
        {
            var lblStart0 = labels[0];
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, IlMeta.Frame_Pc);
            il.Emit(OpCodes.Brfalse, lblStart0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, IlMeta.Frame_Pc);
            il.Emit(OpCodes.Stloc, locInt);
            foreach (int ep in entryPcs)
            {
                if (ep == 0) continue;
                il.Emit(OpCodes.Ldloc, locInt);
                il.EmitInt(ep);
                il.Emit(OpCodes.Beq, labels[ep]);
            }
            if (entryPcs.Contains(0))
                il.Emit(OpCodes.Br, lblStart0);
            else
            {
                // Fallback for any unexpected PC: resume in interpreter
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitResumeInInterpreter);
                EmitReturnFromStack(il, hasHandlers, locRet, lblExitReturn);
            }
        }

        // ---- Main instruction emission loop
        for (int pc = 0; pc < code.Length;)
        {
            il.MarkLabel(labels[pc]);
            var op = (Op)code[pc];
            int len = OpInfo.Length(code, pc);

            switch (op)
            {
                case Op.Nop:
                    break;

                case Op.Mov:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                    break;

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

                case Op.LoadInt:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldc_R8, (double)code[pc + 2]);
                    il.EmitStoreNumberToAddr();
                    break;

                case Op.LoadConst:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitConstAddr(locK!, code[pc + 2]);
                    il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                    break;

                case Op.LoadThis:
                {
                    var lblNotEmpty = il.DefineLabel();
                    var lblBoxOk = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, IlMeta.Frame_This);
                    il.Emit(OpCodes.Stloc, locJsVal);
                    il.Emit(OpCodes.Ldloca, locJsVal);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
                    il.Emit(OpCodes.Bne_Un, lblNotEmpty);
                    // Check ThisBox
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, IlMeta.Frame_ThisBox);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, locObj);
                    il.Emit(OpCodes.Brfalse, lblBoxOk); // reuse as throw
                    il.Emit(OpCodes.Ldloc, locObj);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsThisBox);
                    il.Emit(OpCodes.Ldfld, IlMeta.ThisBox_Value);
                    il.Emit(OpCodes.Stloc, locJsVal);
                    il.Emit(OpCodes.Ldloca, locJsVal);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
                    il.Emit(OpCodes.Beq, lblBoxOk);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldloc, locJsVal);
                    il.Emit(OpCodes.Stfld, IlMeta.Frame_This);
                    il.Emit(OpCodes.Br, lblNotEmpty);
                    il.MarkLabel(lblBoxOk);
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

                case Op.CheckTdz:
                {
                    var lblOk = il.DefineLabel();
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
                    il.Emit(OpCodes.Bne_Un, lblOk);
                    il.EmitSetPc(pc + 1);
                    if (hasHandlers)
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.EmitInt(code[pc + 2]);
                        il.Emit(OpCodes.Call, IlMeta.Vm_TdzError);
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblLocalUnwind);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.EmitInt(code[pc + 2]);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitThrowTdz);
                    }
                    il.MarkLabel(lblOk);
                    break;
                }

                // -------------------------------------------------- environments
                case Op.LdEnv:
                    EmitWalkEnv(il, code[pc + 2], locEnv);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldloc, locEnv);
                    il.Emit(OpCodes.Ldfld, IlMeta.Env_Slots);
                    il.EmitInt(code[pc + 3]);
                    il.Emit(OpCodes.Ldelema, typeof(JsValue));
                    il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                    break;

                case Op.LdEnvChk:
                {
                    var lblOk = il.DefineLabel();
                    EmitWalkEnv(il, code[pc + 2], locEnv);
                    il.Emit(OpCodes.Ldloc, locEnv);
                    il.Emit(OpCodes.Ldfld, IlMeta.Env_Slots);
                    il.EmitInt(code[pc + 3]);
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
                        il.EmitInt(code[pc + 4]);
                        il.Emit(OpCodes.Call, IlMeta.Vm_TdzError);
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblLocalUnwind);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.EmitInt(code[pc + 4]);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitThrowTdz);
                    }
                    il.MarkLabel(lblOk);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldloca, locJsVal);
                    il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                    break;
                }

                case Op.StEnv:
                    EmitWalkEnv(il, code[pc + 1], locEnv);
                    il.Emit(OpCodes.Ldloc, locEnv);
                    il.Emit(OpCodes.Ldfld, IlMeta.Env_Slots);
                    il.EmitInt(code[pc + 2]);
                    il.Emit(OpCodes.Ldelema, typeof(JsValue));
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                    break;

                case Op.StEnvChk:
                {
                    var lblOk = il.DefineLabel();
                    EmitWalkEnv(il, code[pc + 1], locEnv);
                    il.Emit(OpCodes.Ldloc, locEnv);
                    il.Emit(OpCodes.Ldfld, IlMeta.Env_Slots);
                    il.EmitInt(code[pc + 2]);
                    il.Emit(OpCodes.Ldelema, typeof(JsValue));
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
                    il.Emit(OpCodes.Bne_Un, lblOk);
                    il.EmitSetPc(pc + 1);
                    if (hasHandlers)
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.EmitInt(code[pc + 4]);
                        il.Emit(OpCodes.Call, IlMeta.Vm_TdzError);
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblLocalUnwind);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.EmitInt(code[pc + 4]);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitThrowTdz);
                    }
                    il.MarkLabel(lblOk);
                    il.Emit(OpCodes.Ldloc, locEnv);
                    il.Emit(OpCodes.Ldfld, IlMeta.Env_Slots);
                    il.EmitInt(code[pc + 2]);
                    il.Emit(OpCodes.Ldelema, typeof(JsValue));
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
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

                // -------------------------------------------------- globals
                case Op.GetGlobal:
                    EmitGetGlobal(il, pc, code[pc + 1], code[pc + 2], code[pc + 3], t.Constants[code[pc + 2]].AsStringUnchecked, locR0, locIcs!, locIc!, locJsVal);
                    break;

                case Op.SetGlobal:
                    EmitSetGlobal(il, pc, code[pc + 1], code[pc + 2], code[pc + 3], t.Constants[code[pc + 1]].AsStringUnchecked, isStrict, locR0, locIcs!, locIc!);
                    break;

                // -------------------------------------------------- properties
                case Op.GetProp:
                    EmitGetProp(il, pc, code[pc + 1], code[pc + 2], code[pc + 3], code[pc + 4], hasHandlers, lblLocalUnwind, locR0, locIcs!, locIc!, locK!, locJsObj, locObj, locJsVal);
                    break;

                case Op.SetProp:
                    EmitSetProp(il, pc, code[pc + 1], code[pc + 2], code[pc + 3], code[pc + 4], isStrict, locR0, locIcs!, locIc!, locK!, locJsObj, locInt);
                    break;

                case Op.GetElem:
                    EmitGetElem(il, pc, code[pc + 1], code[pc + 2], code[pc + 3], code[pc + 4], locR0, locIcs!, locIc!, locJsObj, locJsArr, locArrItems, locObj, locDbl, locInt, locJsVal);
                    break;

                case Op.SetElem:
                    EmitSetElem(il, pc, code[pc + 1], code[pc + 2], code[pc + 3], code[pc + 4], isStrict, locR0, locIcs!, locIc!, locJsObj, locJsArr, locArrItems, locObj, locDbl, locInt);
                    break;

                case Op.SetElemK:
                    EmitSetElemK(il, pc, code[pc + 1], code[pc + 2], code[pc + 3], code[pc + 4], code[pc + 5], isStrict, locR0, locIcs!, locIc!, locK!, locJsObj, locJsArr, locArrItems, locObj, locDbl, locInt);
                    break;

                case Op.DefinePropK:
                {
                    // Inline AddTransition IC fast path for object literals ({ a: x, b: y })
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
                    il.EmitRegAddr(locR0, valReg);
                    il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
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
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitConstAddr(locK!, code[pc + 2]);
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.EmitIcAddr(locIcs!, code[pc + 4]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitDefineFieldK);
                    break;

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
                        il.Emit(OpCodes.Ldloc, locArrItems);
                        il.EmitInt(i);
                        il.Emit(OpCodes.Ldelema, typeof(JsValue));
                        il.EmitRegAddr(locR0, valStart + i);
                        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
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
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsArray);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Ldobj, typeof(JsValue));
                    il.Emit(OpCodes.Call, IlMeta.JsArray_Push);
                    break;

                // -------------------------------------------------- arithmetic & bitwise
                case Op.Add:
                case Op.Sub:
                case Op.Mul:
                case Op.Div:
                case Op.Mod:
                case Op.Exp:
                    EmitBinaryNumberArith(il, pc, op, code[pc + 1], code[pc + 2], code[pc + 3], locR0);
                    break;

                case Op.BitAnd:
                case Op.BitOr:
                case Op.BitXor:
                case Op.Shl:
                case Op.Shr:
                case Op.UShr:
                    EmitBinaryBitwise(il, pc, op, code[pc + 1], code[pc + 2], code[pc + 3], locR0);
                    break;

                case Op.AddI:
                case Op.SubI:
                    EmitImmArith(il, pc, op, code[pc + 1], code[pc + 2], code[pc + 3], locR0);
                    break;

                case Op.AddConst:
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.EmitConstAddr(locK!, code[pc + 3]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitAddConst);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.ToStringOp:
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitToString);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.BitNot:
                {
                    var lblSlowBitNot = il.DefineLabel();
                    var lblDoneBitNot = il.DefineLabel();
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, 15L);
                    il.Emit(OpCodes.Ble_Un, lblSlowBitNot);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Call, IlMeta.Operations_NumberBitsToInt32);
                    il.Emit(OpCodes.Not);
                    il.Emit(OpCodes.Conv_R8);
                    il.EmitStoreNumberToAddr();
                    il.Emit(OpCodes.Br, lblDoneBitNot);
                    il.MarkLabel(lblSlowBitNot);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(pc);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitRareOp);
                    il.Emit(OpCodes.Pop);
                    il.MarkLabel(lblDoneBitNot);
                    break;
                }

                case Op.Eq:
                case Op.Ne:
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitLooseEquals);
                    if (op == Op.Ne) { il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); }
                    il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.In:
                    il.EmitSetPc(pc + 1);
                    if (hasHandlers)
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.EmitRegAddr(locR0, code[pc + 2]);
                        il.EmitRegAddr(locR0, code[pc + 3]);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitInNoThrow);
                        il.Emit(OpCodes.Stloc, locJsVal);
                        var lblInOk = il.DefineLabel();
                        il.Emit(OpCodes.Ldloca, locJsVal);
                        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
                        il.Emit(OpCodes.Bne_Un, lblInOk);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Call, IlMeta.Vm_TakePending);
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblLocalUnwind);
                        il.MarkLabel(lblInOk);
                        il.EmitRegAddr(locR0, code[pc + 1]);
                        il.Emit(OpCodes.Ldloc, locJsVal);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    else
                    {
                        il.EmitRegAddr(locR0, code[pc + 1]);
                        il.Emit(OpCodes.Ldarg_0);
                        il.EmitRegAddr(locR0, code[pc + 2]);
                        il.EmitRegAddr(locR0, code[pc + 3]);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitIn);
                        il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    break;

                case Op.InstanceOf:
                    il.EmitSetPc(pc + 1);
                    if (hasHandlers)
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.EmitRegAddr(locR0, code[pc + 2]);
                        il.EmitRegAddr(locR0, code[pc + 3]);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitInstanceOfNoThrow);
                        il.Emit(OpCodes.Stloc, locJsVal);
                        var lblInstOk = il.DefineLabel();
                        il.Emit(OpCodes.Ldloca, locJsVal);
                        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
                        il.Emit(OpCodes.Bne_Un, lblInstOk);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Call, IlMeta.Vm_TakePending);
                        il.Emit(OpCodes.Stloc, locJsVal);
                        il.Emit(OpCodes.Br, lblLocalUnwind);
                        il.MarkLabel(lblInstOk);
                        il.EmitRegAddr(locR0, code[pc + 1]);
                        il.Emit(OpCodes.Ldloc, locJsVal);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    else
                    {
                        il.EmitRegAddr(locR0, code[pc + 1]);
                        il.Emit(OpCodes.Ldarg_0);
                        il.EmitRegAddr(locR0, code[pc + 2]);
                        il.EmitRegAddr(locR0, code[pc + 3]);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitInstanceOf);
                        il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                        il.Emit(OpCodes.Stobj, typeof(JsValue));
                    }
                    break;

                case Op.ArgCount:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, IlMeta.Frame_Argc);
                    il.Emit(OpCodes.Conv_R8);
                    il.EmitStoreNumberToAddr();
                    break;

                case Op.StrictEq:
                case Op.StrictNe:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitStrictEquals);
                    if (op == Op.StrictNe) { il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); }
                    il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.Lt:
                case Op.Le:
                case Op.Gt:
                case Op.Ge:
                    EmitBinaryCompare(il, pc, op, code[pc + 1], code[pc + 2], code[pc + 3], locR0);
                    break;

                case Op.Neg:
                    EmitUnaryNum(il, pc, code[pc + 1], code[pc + 2], locR0, static g => g.Emit(OpCodes.Neg), IlMeta.Vm_JitNegSlow);
                    break;

                case Op.Plus:
                    EmitPlusOrToNumeric(il, pc, code[pc + 1], code[pc + 2], locR0, IlMeta.Vm_JitPlusSlow);
                    break;

                case Op.ToNumeric:
                    EmitPlusOrToNumeric(il, pc, code[pc + 1], code[pc + 2], locR0, IlMeta.Vm_JitToNumericSlow);
                    break;

                case Op.Inc:
                    EmitUnaryNum(il, pc, code[pc + 1], code[pc + 2], locR0, static g => { g.Emit(OpCodes.Ldc_R8, 1.0); g.Emit(OpCodes.Add); }, IlMeta.Vm_JitIncSlow);
                    break;

                case Op.Dec:
                    EmitUnaryNum(il, pc, code[pc + 1], code[pc + 2], locR0, static g => { g.Emit(OpCodes.Ldc_R8, 1.0); g.Emit(OpCodes.Sub); }, IlMeta.Vm_JitDecSlow);
                    break;

                case Op.Not:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitTruthy);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ceq);
                    il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.Typeof:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitTypeof);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.ToPropertyKey:
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitToPropertyKey);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.ToPropertyKeyChk:
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitToPropertyKeyChk);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                // -------------------------------------------------- fused compare-and-branch
                case Op.LtIJmpFalse:
                case Op.LeIJmpFalse:
                case Op.GtIJmpFalse:
                case Op.GeIJmpFalse:
                case Op.LtIJmpTrue:
                case Op.LeIJmpTrue:
                case Op.GtIJmpTrue:
                case Op.GeIJmpTrue:
                    EmitCompareImmJmp(il, pc, op, code[pc + 1], code[pc + 2], code[pc + 3], labels[code[pc + 3]], locR0, locInt);
                    break;

                case Op.LtJmpFalse:
                case Op.LeJmpFalse:
                case Op.GtJmpFalse:
                case Op.GeJmpFalse:
                case Op.LtJmpTrue:
                case Op.LeJmpTrue:
                case Op.GtJmpTrue:
                case Op.GeJmpTrue:
                    EmitCompareRegJmp(il, pc, op, code[pc + 1], code[pc + 2], code[pc + 3], labels[code[pc + 3]], locR0, locInt);
                    break;

                case Op.StrictEqJmpFalse:
                case Op.StrictNeJmpFalse:
                {
                    int target = code[pc + 3];
                    var lblNext = il.DefineLabel();
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitStrictEquals);
                    il.Emit(op == Op.StrictEqJmpFalse ? OpCodes.Brtrue : OpCodes.Brfalse, lblNext);
                    if (target <= pc) il.EmitBackEdgeTick(pc, locInt);
                    il.Emit(OpCodes.Br, labels[target]);
                    il.MarkLabel(lblNext);
                    break;
                }

                case Op.StrictEqKJmpFalse:
                case Op.StrictNeKJmpFalse:
                {
                    int target = code[pc + 3];
                    var lblNext = il.DefineLabel();
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitConstAddr(locK!, code[pc + 2]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitStrictEquals);
                    il.Emit(op == Op.StrictEqKJmpFalse ? OpCodes.Brtrue : OpCodes.Brfalse, lblNext);
                    if (target <= pc) il.EmitBackEdgeTick(pc, locInt);
                    il.Emit(OpCodes.Br, labels[target]);
                    il.MarkLabel(lblNext);
                    break;
                }

                // -------------------------------------------------- jumps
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
                    int target = code[pc + 2];
                    if (target <= pc)
                    {
                        var lblNo = il.DefineLabel();
                        il.EmitRegAddr(locR0, code[pc + 1]);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitTruthy);
                        il.Emit(op == Op.JmpTrue ? OpCodes.Brfalse : OpCodes.Brtrue, lblNo);
                        il.EmitBackEdgeTick(pc, locInt);
                        il.Emit(OpCodes.Br, labels[target]);
                        il.MarkLabel(lblNo);
                    }
                    else
                    {
                        il.EmitRegAddr(locR0, code[pc + 1]);
                        il.Emit(OpCodes.Call, IlMeta.Vm_JitTruthy);
                        il.Emit(op == Op.JmpTrue ? OpCodes.Brtrue : OpCodes.Brfalse, labels[target]);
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
                    var switchLabels = new Label[n];
                    for (int i = 0; i < n; i++) switchLabels[i] = labels[code[pc + 3 + i]];
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitLoadNumberFromAddr();
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Switch, switchLabels);
                    break;
                }

                // -------------------------------------------------- returns & throws
                case Op.Ret:
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldobj, typeof(JsValue));
                    EmitReturnFromStack(il, hasHandlers, locRet, lblExitReturn);
                    break;

                case Op.RetUndef:
                case Op.RetFieldInit:
                    il.Emit(OpCodes.Ldloca, locJsVal);
                    il.Emit(OpCodes.Initobj, typeof(JsValue));
                    il.Emit(OpCodes.Ldloc, locJsVal);
                    EmitReturnFromStack(il, hasHandlers, locRet, lblExitReturn);
                    break;

                case Op.Throw:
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

                // -------------------------------------------------- calls
                case Op.Call:
                    EmitCall(il, pc, code[pc + 1], code[pc + 2], code[pc + 3], code[pc + 4], code[pc + 5], hasHandlers, lblLocalUnwind, locR0, locClosure, locJsVal);
                    break;

                case Op.CallMethod:
                    EmitCallMethod(il, pc, code[pc + 1], code[pc + 2], code[pc + 3], code[pc + 4], code[pc + 5], code[pc + 6], t.Constants[code[pc + 3]].AsStringUnchecked, options.EnableIntrinsics, hasHandlers, lblLocalUnwind, locR0, locIcs!, locIc!, locK!, locJsObj, locJsArr, locArrItems, locClosure, locBuiltin, locDbl, locInt, locJsVal, locJsVal2);
                    break;

                case Op.New:
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Ldobj, typeof(JsValue));
                    il.EmitInt(code[pc + 3]);
                    il.EmitInt(code[pc + 4]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitNew);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                case Op.SuperCall:
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(code[pc + 2]);
                    il.EmitInt(code[pc + 3]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitSuperCall);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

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
                    // Hand off proper tail calls to the interpreter loop so O(1) stack depth is preserved!
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(pc);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitTailCall);
                    EmitReturnFromStack(il, hasHandlers, locRet, lblExitReturn);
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

                // -------------------------------------------------- private fields
                case Op.PrivateGet:
                {
                    var lblDone = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsPrivateName);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitPrivateGetFast);
                    il.Emit(OpCodes.Brtrue, lblDone);
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsPrivateName);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitPrivateGet);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    il.MarkLabel(lblDone);
                    break;
                }

                case Op.PrivateSet:
                {
                    var lblDone = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsPrivateName);
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitPrivateSetFast);
                    il.Emit(OpCodes.Brtrue, lblDone);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsPrivateName);
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitPrivateSet);
                    il.MarkLabel(lblDone);
                    break;
                }

                case Op.PrivateDefine:
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsPrivateName);
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitPrivateDefine);
                    break;

                case Op.DelProp:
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
                    il.EmitSetPc(pc + 1);
                    il.EmitRegAddr(locR0, code[pc + 1]);
                    il.Emit(OpCodes.Ldarg_0);
                    il.EmitRegAddr(locR0, code[pc + 2]);
                    il.EmitRegAddr(locR0, code[pc + 3]);
                    il.Emit(isStrict ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitDelElem);
                    il.Emit(OpCodes.Stobj, typeof(JsValue));
                    break;

                // -------------------------------------------------- iterators & destructuring
                case Op.IterNext:
                {
                    int dstReg = code[pc + 1], itReg = code[pc + 2], doneTarget = code[pc + 3];
                    var lblSlow = il.DefineLabel();
                    var lblNext = il.DefineLabel();
                    // Fast path: pristine dense JsArray iterator (itv.Ref is JsArray arr)
                    il.EmitRegAddr(locR0, itReg);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
                    il.Emit(OpCodes.Isinst, typeof(JsArray));
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, locJsArr);
                    il.Emit(OpCodes.Brfalse, lblSlow);
                    // idx64 = itv.Bits
                    il.EmitRegAddr(locR0, itReg);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Conv_U8);
                    il.Emit(OpCodes.Ldloc, locJsArr);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
                    il.Emit(OpCodes.Conv_U8);
                    var lblNotDone = il.DefineLabel();
                    il.Emit(OpCodes.Blt_Un, lblNotDone);
                    // Done! itv.Bits = ulong.MaxValue; goto doneTarget
                    il.EmitRegAddr(locR0, itReg);
                    il.Emit(OpCodes.Ldc_I8, -1L);
                    il.Emit(OpCodes.Stfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Br, labels[doneTarget]);
                    il.MarkLabel(lblNotDone);
                    // Check dense & in Items & not hole (with inline fallback to TryGetElement for paged arrays!)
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
                    il.EmitRegAddr(locR0, dstReg);
                    il.Emit(OpCodes.Ldloca, locJsVal);
                    il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                    il.EmitRegAddr(locR0, itReg);
                    il.Emit(OpCodes.Ldloc, locInt);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Conv_U8);
                    il.Emit(OpCodes.Stfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Br, lblNext);

                    il.MarkLabel(lblSlow);
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(pc);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitIterNext);
                    il.EmitInt(doneTarget);
                    il.Emit(OpCodes.Beq, labels[doneTarget]);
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

                case Op.DisposeNext:
                {
                    int doneTarget = code[pc + 4];
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(pc);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitRareOp);
                    il.EmitInt(doneTarget);
                    il.Emit(OpCodes.Beq, labels[doneTarget]);
                    break;
                }

                default:
                    // All remaining rare/uncommon opcodes delegate directly to Vm.JitRareOp(f, pc)
                    il.EmitSetPc(pc + 1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.EmitInt(pc);
                    il.Emit(OpCodes.Call, IlMeta.Vm_JitRareOp);
                    il.Emit(OpCodes.Pop);
                    break;
            }

            pc += len;
        }

        // ---- Zero-CLR-exception local unwind + catch block (only emitted when function has try/catch/finally handlers)
        if (hasHandlers)
        {
            // Fast in-method JS exception dispatch (~5 ns vs ~3500 ns for CLR exception!)
            // On entry: f.Pc is set to faulting pc + 1, locJsVal holds the thrown JsValue.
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
            foreach (int ht in handlerTargets!)
            {
                il.Emit(OpCodes.Ldloc, locHandlerPc!);
                il.EmitInt(ht);
                il.Emit(OpCodes.Beq, labels[ht]);
            }
            il.MarkLabel(lblEscape);
            // Exception escapes this function: park in vm.Pending and return JsValue.Empty (zero CLR throw!)
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, locJsVal);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitReturnThrow);
            il.Emit(OpCodes.Stloc, locRet!);
            il.Emit(OpCodes.Leave, lblExitReturn);

            il.BeginCatchBlock(typeof(JsThrowException));
            // Stack has JsThrowException on top (slow fallback when a callee threw a CLR JsThrowException)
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

            il.MarkLabel(lblExitReturn);
            il.Emit(OpCodes.Ldloc, locRet!);
            il.Emit(OpCodes.Ret);
        }

        return dm.CreateDelegate<JsJitEntry>();
    }

    internal static int? GetJumpTarget(int[] code, int pc, Op op) => op switch
    {
        Op.Jmp => code[pc + 1],
        Op.JmpTrue or Op.JmpFalse or Op.JmpNullish or Op.JmpNotNullish or Op.JmpUndef or Op.JmpNotUndef => code[pc + 2],
        Op.LtJmpFalse or Op.LeJmpFalse or Op.GtJmpFalse or Op.GeJmpFalse or
        Op.LtJmpTrue or Op.LeJmpTrue or Op.GtJmpTrue or Op.GeJmpTrue or
        Op.LtIJmpFalse or Op.LeIJmpFalse or Op.GtIJmpFalse or Op.GeIJmpFalse or
        Op.LtIJmpTrue or Op.LeIJmpTrue or Op.GtIJmpTrue or Op.GeIJmpTrue or
        Op.StrictEqJmpFalse or Op.StrictNeJmpFalse or
        Op.StrictEqKJmpFalse or Op.StrictNeKJmpFalse or
        Op.IterNext or Op.ForInNext => code[pc + 3],
        Op.DisposeNext => code[pc + 4],
        _ => null,
    };

    private static void EmitReturnFromStack(ILGenerator il, bool hasHandlers, LocalBuilder? locRet, Label lblExitReturn)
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

    private static void EmitWalkEnv(ILGenerator il, int depth, LocalBuilder locEnv)
    {
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldfld, IlMeta.Frame_Env);
        for (int i = 0; i < depth; i++)
            il.Emit(OpCodes.Ldfld, IlMeta.Env_Parent);
        il.Emit(OpCodes.Stloc, locEnv);
    }

    private static void EmitGetGlobal(ILGenerator il, int pc, int dstReg, int nameConst, int icIdx, string name,
        LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locJsVal)
    {
        var lblCheckCell = il.DefineLabel();
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Stloc, locIc);

        // Check ic.Kind == GlobalProp && ic.Epoch == vm.Realm.GlobalVersion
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
        // v = vm.Realm.GlobalObject.Dict.Values[ic.Slot]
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
        il.EmitRegAddr(locR0, dstReg);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        il.Emit(OpCodes.Br, lblDone);

        // Check ic.Kind == GlobalCell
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
        il.EmitRegAddr(locR0, dstReg);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        il.Emit(OpCodes.Br, lblDone);

        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.EmitRegAddr(locR0, dstReg);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, name);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitGetGlobalSlow);
        il.Emit(OpCodes.Stobj, typeof(JsValue));

        il.MarkLabel(lblDone);
    }

    private static void EmitSetGlobal(ILGenerator il, int pc, int nameConst, int valReg, int icIdx, string name, bool strict,
        LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc)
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

    private static void EmitGetProp(ILGenerator il, int pc, int dstReg, int objReg, int propConst, int icIdx,
        bool hasHandlers, Label lblLocalUnwind, LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locK,
        LocalBuilder locJsObj, LocalBuilder locObj, LocalBuilder locJsVal)
    {
        var lblNotObj = il.DefineLabel();
        var lblShapeMiss = il.DefineLabel();
        var lblCheckProto = il.DefineLabel();
        var lblCheckNotFound = il.DefineLabel();
        var lblCheckGetter = il.DefineLabel();
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Stloc, locIc);

        // Check ov.Bits == ObjectBits
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
        il.Emit(OpCodes.Bne_Un, lblNotObj);

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Stloc, locJsObj);

        // ReferenceEquals(obj.Shape, ic.Shape)
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Shape);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Shape);
        il.Emit(OpCodes.Bne_Un, lblShapeMiss);

        // OwnData fast path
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
        il.Emit(OpCodes.Beq, lblSlow);
        il.EmitRegAddr(locR0, dstReg);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        il.Emit(OpCodes.Br, lblDone);

        // ProtoData fast path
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
        il.EmitRegAddr(locR0, dstReg);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        il.Emit(OpCodes.Br, lblDone);

        // NotFound fast path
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
        il.EmitRegAddr(locR0, dstReg);
        il.Emit(OpCodes.Initobj, typeof(JsValue));
        il.Emit(OpCodes.Br, lblDone);

        // ProtoGetter / OwnGetter fast paths (Map.size, TypedArray.length, class & own getters)
        var lblCheckOwnGetter = il.DefineLabel();
        var lblInvokeGetter = il.DefineLabel();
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
        if (hasHandlers)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, locObj);
            il.Emit(OpCodes.Call, IlMeta.Unsafe_AsAccessor);
            il.EmitRegAddr(locR0, objReg);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitCallCachedGetterNoThrow);
            il.Emit(OpCodes.Stloc, locJsVal);
            var lblGetterOk = il.DefineLabel();
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
            il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
            il.Emit(OpCodes.Bne_Un, lblGetterOk);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, IlMeta.Vm_TakePending);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblLocalUnwind);
            il.MarkLabel(lblGetterOk);
            il.EmitRegAddr(locR0, dstReg);
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        }
        else
        {
            il.EmitRegAddr(locR0, dstReg);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, locObj);
            il.Emit(OpCodes.Call, IlMeta.Unsafe_AsAccessor);
            il.EmitRegAddr(locR0, objReg);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitCallCachedGetter);
            il.Emit(OpCodes.Stobj, typeof(JsValue));
        }
        il.Emit(OpCodes.Br, lblDone);

        // Shape miss -> check ArrayLength
        il.MarkLabel(lblShapeMiss);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.ArrayLength);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_ElementKind);
        il.EmitInt(JsObject.ElementKindArray);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.EmitRegAddr(locR0, dstReg);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsArray);
        il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
        il.Emit(OpCodes.Conv_R_Un);
        il.Emit(OpCodes.Conv_R8);
        il.EmitStoreNumberToAddr();
        il.Emit(OpCodes.Br, lblDone);

        // Not object -> check StringLength or StringProtoData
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
        il.EmitRegAddr(locR0, dstReg);
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Call, IlMeta.JsValue_GetStringLength);
        il.Emit(OpCodes.Conv_R8);
        il.EmitStoreNumberToAddr();
        il.Emit(OpCodes.Br, lblDone);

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
        il.EmitRegAddr(locR0, dstReg);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        il.Emit(OpCodes.Br, lblDone);

        // Slow path
        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        if (hasHandlers)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.EmitRegAddr(locR0, objReg);
            il.EmitConstAddr(locK, propConst);
            il.Emit(OpCodes.Ldloc, locIc);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitGetPropSlowNoThrow);
            il.Emit(OpCodes.Stloc, locJsVal);
            var lblOk = il.DefineLabel();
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
            il.EmitRegAddr(locR0, objReg);
            il.EmitConstAddr(locK, propConst);
            il.Emit(OpCodes.Ldloc, locIc);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitGetPropSlow);
            il.Emit(OpCodes.Stobj, typeof(JsValue));
        }

        il.MarkLabel(lblDone);
    }

    private static void EmitSetProp(ILGenerator il, int pc, int objReg, int propConst, int valReg, int icIdx, bool strict,
        LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locK, LocalBuilder locJsObj, LocalBuilder locInt)
    {
        var lblCheckAdd = il.DefineLabel();
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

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

        // OwnData fast store
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Kind);
        il.EmitInt(IcKind.OwnData);
        il.Emit(OpCodes.Bne_Un, lblCheckAdd);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelema, typeof(JsValue));
        il.EmitRegAddr(locR0, valReg);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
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
        il.EmitRegAddr(locR0, valReg);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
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

    private static void EmitGetElem(ILGenerator il, int pc, int dstReg, int objReg, int keyReg, int icIdx,
        LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locJsObj, LocalBuilder locJsArr, LocalBuilder locArrItems, LocalBuilder locObj, LocalBuilder locDbl, LocalBuilder locInt, LocalBuilder locJsVal)
    {
        var lblNotObj = il.DefineLabel();
        var lblCheckKeyedIc = il.DefineLabel();
        var lblCheckTa = il.DefineLabel();
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.ObjectBits);
        il.Emit(OpCodes.Bne_Un, lblNotObj);

        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsObject);
        il.Emit(OpCodes.Stloc, locJsObj);

        il.EmitRegAddr(locR0, keyReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblCheckKeyedIc);

        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_ElementKind);
        il.EmitInt(JsObject.ElementKindArray);
        il.Emit(OpCodes.Bne_Un, lblCheckTa);

        // Dense JsArray fast path
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsArray);
        il.Emit(OpCodes.Stloc, locJsArr);
        il.Emit(OpCodes.Ldloc, locJsArr);
        il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Dense);
        il.Emit(OpCodes.Brfalse, lblSlow);
        il.EmitRegAddr(locR0, keyReg);
        il.EmitLoadNumberFromAddr();
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locDbl);
        il.Emit(OpCodes.Conv_U4);
        il.Emit(OpCodes.Stloc, locInt);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Conv_R_Un);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Ldloc, locDbl);
        il.Emit(OpCodes.Bne_Un, lblSlow);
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
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
        il.Emit(OpCodes.Beq, lblSlow);
        il.EmitRegAddr(locR0, dstReg);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        il.Emit(OpCodes.Br, lblDone);

        // TypedArray fast path
        il.MarkLabel(lblCheckTa);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_ElementKind);
        il.EmitInt(JsObject.ElementKindTypedArray);
        il.Emit(OpCodes.Bne_Un, lblCheckKeyedIc);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Call, IlMeta.Unsafe_AsJsTypedArray);
        il.EmitRegAddr(locR0, keyReg);
        il.EmitLoadNumberFromAddr();
        il.EmitRegAddr(locR0, dstReg);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitTypedGetFast);
        il.Emit(OpCodes.Brtrue, lblDone);

        // KeyedOwnData IC fast path (computed string or number key on ordinary shaped object: bin[e.o], env.vars[n], groups[g])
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
        il.Emit(OpCodes.Ldloc, locObj);
        il.EmitRegAddr(locR0, keyReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Br, lblKeyedHit);

        il.MarkLabel(lblKeyedNum);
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

        il.MarkLabel(lblKeyedHit);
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
        il.EmitRegAddr(locR0, dstReg);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        il.Emit(OpCodes.Br, lblDone);

        // String character index fast path (str[idx])
        il.MarkLabel(lblNotObj);
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.StringBits);
        il.Emit(OpCodes.Bne_Un, lblSlow);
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
        il.Emit(OpCodes.Ldarg_0);
        il.EmitRegAddr(locR0, objReg);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitTryStringGetElem);
        il.Emit(OpCodes.Stloc, locJsVal);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, (long)JsValue.EmptyBits);
        il.Emit(OpCodes.Beq, lblSlow);
        il.EmitRegAddr(locR0, dstReg);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        il.Emit(OpCodes.Br, lblDone);

        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.EmitRegAddr(locR0, dstReg);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitRegAddr(locR0, objReg);
        il.EmitRegAddr(locR0, keyReg);
        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitGetElemSlow);
        il.Emit(OpCodes.Stobj, typeof(JsValue));

        il.MarkLabel(lblDone);
    }

    private static void EmitSetElem(ILGenerator il, int pc, int objReg, int keyReg, int valReg, int icIdx, bool strict,
        LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locJsObj, LocalBuilder locJsArr, LocalBuilder locArrItems, LocalBuilder locObj, LocalBuilder locDbl, LocalBuilder locInt)
    {
        var lblCheckKeyedIc = il.DefineLabel();
        var lblCheckTa = il.DefineLabel();
        var lblCheckAppend = il.DefineLabel();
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

        il.EmitRegAddr(locR0, keyReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblCheckKeyedIc);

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
        il.EmitRegAddr(locR0, keyReg);
        il.EmitLoadNumberFromAddr();
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locDbl);
        il.Emit(OpCodes.Conv_U4);
        il.Emit(OpCodes.Stloc, locInt);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Conv_R_Un);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Ldloc, locDbl);
        il.Emit(OpCodes.Bne_Un, lblSlow);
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
        il.EmitRegAddr(locR0, valReg);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        il.Emit(OpCodes.Br, lblDone);

        il.MarkLabel(lblCheckAppend);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldloc, locJsArr);
        il.Emit(OpCodes.Ldloc, locInt);
        il.EmitRegAddr(locR0, valReg);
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
        il.EmitRegAddr(locR0, keyReg);
        il.EmitLoadNumberFromAddr();
        il.EmitRegAddr(locR0, valReg);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitTypedSetFast);
        il.Emit(OpCodes.Brtrue, lblDone);

        // KeyedOwnData IC fast write (env.vars[s.n] = v, obj[key] = v)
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
        il.Emit(OpCodes.Ldloc, locObj);
        il.EmitRegAddr(locR0, keyReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Br, lblKeyedHit);

        il.MarkLabel(lblKeyedNum);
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

        il.MarkLabel(lblKeyedHit);
        il.Emit(OpCodes.Ldloc, locJsObj);
        il.Emit(OpCodes.Ldfld, IlMeta.JsObject_Slots);
        il.Emit(OpCodes.Ldloc, locIc);
        il.Emit(OpCodes.Ldfld, IlMeta.Ic_Slot);
        il.Emit(OpCodes.Ldelema, typeof(JsValue));
        il.EmitRegAddr(locR0, valReg);
        il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
        il.Emit(OpCodes.Br, lblDone);

        il.MarkLabel(lblSlow);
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

    private static void EmitSetElemK(ILGenerator il, int pc, int resReg, int objReg, int keyReg, int constIdx, int icIdx, bool strict,
        LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locK, LocalBuilder locJsObj, LocalBuilder locJsArr, LocalBuilder locArrItems, LocalBuilder locObj, LocalBuilder locDbl, LocalBuilder locInt)
    {
        var lblCheckKeyedIc = il.DefineLabel();
        var lblCheckTa = il.DefineLabel();
        var lblCheckAppend = il.DefineLabel();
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

        il.EmitRegAddr(locR0, keyReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblCheckKeyedIc);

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
        il.EmitRegAddr(locR0, keyReg);
        il.EmitLoadNumberFromAddr();
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locDbl);
        il.Emit(OpCodes.Conv_U4);
        il.Emit(OpCodes.Stloc, locInt);
        il.Emit(OpCodes.Ldloc, locInt);
        il.Emit(OpCodes.Conv_R_Un);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Ldloc, locDbl);
        il.Emit(OpCodes.Bne_Un, lblSlow);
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
        il.EmitRegAddr(locR0, keyReg);
        il.EmitLoadNumberFromAddr();
        il.EmitConstAddr(locK, constIdx);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitTypedSetFast);
        il.Emit(OpCodes.Brtrue, lblDone);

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
        il.Emit(OpCodes.Ldloc, locObj);
        il.EmitRegAddr(locR0, keyReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Bne_Un, lblSlow);
        il.Emit(OpCodes.Br, lblKeyedHit);

        il.MarkLabel(lblKeyedNum);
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

    private static void EmitBinaryNumberArith(ILGenerator il, int pc, Op op, int dst, int a, int b, LocalBuilder locR0)
    {
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitRegAddr(locR0, a);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, b);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblSlow);

        il.EmitRegAddr(locR0, dst);
        il.EmitRegAddr(locR0, a);
        il.EmitLoadNumberFromAddr();
        il.EmitRegAddr(locR0, b);
        il.EmitLoadNumberFromAddr();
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
        if (op == Op.Add)
        {
            il.EmitRegAddr(locR0, a);
            il.EmitRegAddr(locR0, b);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitAddSlow);
        }
        else
        {
            il.EmitInt((int)op);
            il.EmitRegAddr(locR0, a);
            il.EmitRegAddr(locR0, b);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitArithSlow);
        }
        il.Emit(OpCodes.Stobj, typeof(JsValue));

        il.MarkLabel(lblDone);
    }

    private static void EmitBinaryBitwise(ILGenerator il, int pc, Op op, int dst, int a, int b, LocalBuilder locR0)
    {
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitRegAddr(locR0, a);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, b);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblSlow);

        il.EmitRegAddr(locR0, dst);
        il.EmitRegAddr(locR0, a);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Call, IlMeta.Operations_NumberBitsToInt32);
        il.EmitRegAddr(locR0, b);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Call, IlMeta.Operations_NumberBitsToInt32);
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

    private static void EmitImmArith(ILGenerator il, int pc, Op op, int dst, int a, int imm, LocalBuilder locR0)
    {
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitRegAddr(locR0, a);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblSlow);

        il.EmitRegAddr(locR0, dst);
        il.EmitRegAddr(locR0, a);
        il.EmitLoadNumberFromAddr();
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

    private static void EmitBinaryCompare(ILGenerator il, int pc, Op op, int dst, int a, int b, LocalBuilder locR0)
    {
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitRegAddr(locR0, a);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, b);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblSlow);

        il.EmitRegAddr(locR0, dst);
        il.EmitRegAddr(locR0, a);
        il.EmitLoadNumberFromAddr();
        il.EmitRegAddr(locR0, b);
        il.EmitLoadNumberFromAddr();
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

    private static void EmitUnaryNum(ILGenerator il, int pc, int dst, int src, LocalBuilder locR0, Action<ILGenerator> emitOp, System.Reflection.MethodInfo slowHelper)
    {
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitRegAddr(locR0, src);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, dst);
        il.EmitRegAddr(locR0, src);
        il.EmitLoadNumberFromAddr();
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

    private static void EmitPlusOrToNumeric(ILGenerator il, int pc, int dst, int src, LocalBuilder locR0, System.Reflection.MethodInfo slowHelper)
    {
        var lblSlow = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitRegAddr(locR0, src);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblSlow);
        if (dst != src)
        {
            il.EmitRegAddr(locR0, dst);
            il.EmitRegAddr(locR0, src);
            il.Emit(OpCodes.Ldobj, typeof(JsValue));
            il.Emit(OpCodes.Stobj, typeof(JsValue));
        }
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

    private static void EmitCompareImmJmp(ILGenerator il, int pc, Op op, int a, int imm, int targetPc, Label lblTarget,
        LocalBuilder locR0, LocalBuilder locInt)
    {
        bool jmpTrue = op >= Op.LtJmpTrue;
        var lblSlow = il.DefineLabel();
        var lblNext = il.DefineLabel();
        var lblTake = targetPc <= pc ? il.DefineLabel() : lblTarget;

        il.EmitRegAddr(locR0, a);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblSlow);

        il.EmitRegAddr(locR0, a);
        il.EmitLoadNumberFromAddr();
        il.Emit(OpCodes.Ldc_R8, (double)imm);
        il.Emit(BranchOpForFloatCompare(op), lblTake);
        il.Emit(OpCodes.Br, lblNext);

        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitInt((int)op);
        il.EmitRegAddr(locR0, a);
        il.EmitInt(imm);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitCompareImmSlow);
        il.Emit(jmpTrue ? OpCodes.Brtrue : OpCodes.Brfalse, lblTake);
        il.Emit(OpCodes.Br, lblNext);

        if (targetPc <= pc)
        {
            il.MarkLabel(lblTake);
            il.EmitBackEdgeTick(pc, locInt);
            il.Emit(OpCodes.Br, lblTarget);
        }

        il.MarkLabel(lblNext);
    }

    private static void EmitCompareRegJmp(ILGenerator il, int pc, Op op, int a, int b, int targetPc, Label lblTarget,
        LocalBuilder locR0, LocalBuilder locInt)
    {
        bool jmpTrue = op >= Op.LtJmpTrue;
        var lblSlow = il.DefineLabel();
        var lblNext = il.DefineLabel();
        var lblTake = targetPc <= pc ? il.DefineLabel() : lblTarget;

        il.EmitRegAddr(locR0, a);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblSlow);
        il.EmitRegAddr(locR0, b);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
        il.Emit(OpCodes.Ldc_I8, 15L);
        il.Emit(OpCodes.Ble_Un, lblSlow);

        il.EmitRegAddr(locR0, a);
        il.EmitLoadNumberFromAddr();
        il.EmitRegAddr(locR0, b);
        il.EmitLoadNumberFromAddr();
        il.Emit(BranchOpForFloatCompare(op), lblTake);
        il.Emit(OpCodes.Br, lblNext);

        il.MarkLabel(lblSlow);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitInt((int)BaseCompareOp(op));
        il.EmitRegAddr(locR0, a);
        il.EmitRegAddr(locR0, b);
        il.Emit(OpCodes.Call, IlMeta.Vm_JitCompareSlow);
        il.Emit(jmpTrue ? OpCodes.Brtrue : OpCodes.Brfalse, lblTake);
        il.Emit(OpCodes.Br, lblNext);

        if (targetPc <= pc)
        {
            il.MarkLabel(lblTake);
            il.EmitBackEdgeTick(pc, locInt);
            il.Emit(OpCodes.Br, lblTarget);
        }

        il.MarkLabel(lblNext);
    }

    internal static OpCode BranchOpForFloatCompare(Op op) => op switch
    {
        Op.LtJmpFalse or Op.LtIJmpFalse => OpCodes.Bge_Un,
        Op.LeJmpFalse or Op.LeIJmpFalse => OpCodes.Bgt_Un,
        Op.GtJmpFalse or Op.GtIJmpFalse => OpCodes.Ble_Un,
        Op.GeJmpFalse or Op.GeIJmpFalse => OpCodes.Blt_Un,
        Op.LtJmpTrue or Op.LtIJmpTrue => OpCodes.Blt,
        Op.LeJmpTrue or Op.LeIJmpTrue => OpCodes.Ble,
        Op.GtJmpTrue or Op.GtIJmpTrue => OpCodes.Bgt,
        Op.GeJmpTrue or Op.GeIJmpTrue => OpCodes.Bge,
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    internal static Op BaseCompareOp(Op op) => op switch
    {
        Op.LtJmpFalse or Op.LtIJmpFalse or Op.LtJmpTrue or Op.LtIJmpTrue => Op.Lt,
        Op.LeJmpFalse or Op.LeIJmpFalse or Op.LeJmpTrue or Op.LeIJmpTrue => Op.Le,
        Op.GtJmpFalse or Op.GtIJmpFalse or Op.GtJmpTrue or Op.GtIJmpTrue => Op.Gt,
        _ => Op.Ge,
    };

    private static void EmitCall(ILGenerator il, int pc, int dstReg, int fnReg, int thisReg, int argStart, int argc,
        bool hasHandlers, Label lblLocalUnwind, LocalBuilder locR0, LocalBuilder locClosure, LocalBuilder locJsVal)
    {
        var lblGeneral = il.DefineLabel();
        var lblDone = il.DefineLabel();

        il.EmitSetPc(pc + 1);
        // Fast check: fv.Ref is JsClosure c
        il.EmitRegAddr(locR0, fnReg);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Isinst, typeof(JsClosure));
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locClosure);
        il.Emit(OpCodes.Brfalse, lblGeneral);

        if (hasHandlers)
        {
            var lblHaveRet = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locClosure);
            il.EmitInt(thisReg);
            il.EmitInt(argStart);
            il.EmitInt(argc);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitCallClosureNoThrow);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblHaveRet);

            il.MarkLabel(lblGeneral);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.EmitRegAddr(locR0, fnReg);
            il.Emit(OpCodes.Ldobj, typeof(JsValue));
            il.EmitInt(thisReg);
            il.EmitInt(argStart);
            il.EmitInt(argc);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitCallGeneralNoThrow);
            il.Emit(OpCodes.Stloc, locJsVal);

            il.MarkLabel(lblHaveRet);
            var lblOk = il.DefineLabel();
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
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locClosure);
            il.EmitInt(thisReg);
            il.EmitInt(argStart);
            il.EmitInt(argc);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitCallClosure);
            il.Emit(OpCodes.Stobj, typeof(JsValue));
            il.Emit(OpCodes.Br, lblDone);

            il.MarkLabel(lblGeneral);
            il.EmitRegAddr(locR0, dstReg);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.EmitRegAddr(locR0, fnReg);
            il.Emit(OpCodes.Ldobj, typeof(JsValue));
            il.EmitInt(thisReg);
            il.EmitInt(argStart);
            il.EmitInt(argc);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitCallGeneral);
            il.Emit(OpCodes.Stobj, typeof(JsValue));
        }

        il.MarkLabel(lblDone);
    }

    private static void EmitCallMethod(ILGenerator il, int pc, int dstReg, int objReg, int propConst, int icIdx, int argStart, int argc,
        string propName, bool enableIntrinsics, bool hasHandlers, Label lblLocalUnwind, LocalBuilder locR0, LocalBuilder locIcs, LocalBuilder locIc, LocalBuilder locK,
        LocalBuilder locJsObj, LocalBuilder locJsArr, LocalBuilder locArrItems, LocalBuilder locClosure, LocalBuilder locBuiltin, LocalBuilder locDbl, LocalBuilder locInt,
        LocalBuilder locJsVal, LocalBuilder locJsVal2)
    {
        var lblNotObj = il.DefineLabel();
        var lblMiss = il.DefineLabel();
        var lblCheckProto = il.DefineLabel();
        var lblHaveFn = il.DefineLabel();
        var lblCheckBuiltin = il.DefineLabel();
        var lblGeneral = il.DefineLabel();
        var lblDone = il.DefineLabel();

        var mathIntrinsic = enableIntrinsics ? OptimizingJitCompiler.TryResolveMathIntrinsic(propName, argc) : null;
        bool checkPush = enableIntrinsics && argc == 1 && propName == "push";
        bool checkPop = enableIntrinsics && argc == 0 && propName == "pop";
        bool checkCharCodeAt = enableIntrinsics && argc == 1 && propName == "charCodeAt";
        bool checkFromCharCode = enableIntrinsics && argc == 1 && propName == "fromCharCode";
        bool checkMapGet = enableIntrinsics && argc == 1 && propName == "get";
        bool checkHas = enableIntrinsics && argc == 1 && propName == "has";
        bool checkSet = enableIntrinsics && argc == 2 && propName == "set";
        bool checkAdd = enableIntrinsics && argc == 1 && propName == "add";
        bool checkDelete = enableIntrinsics && argc == 1 && propName == "delete";
        bool hasIntrinsic = mathIntrinsic.HasValue || checkPush || checkPop || checkCharCodeAt || checkFromCharCode
            || checkMapGet || checkHas || checkSet || checkAdd || checkDelete;

        il.EmitIcAddr(locIcs, icIdx);
        il.Emit(OpCodes.Stloc, locIc);

        // IC property lookup into locJsVal (fv)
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

        // Now locJsVal holds the callee JsValue
        var lblCheckClosure = il.DefineLabel();
        il.MarkLabel(lblHaveFn);
        il.EmitSetPc(pc + 1);
        if (mathIntrinsic.HasValue || checkCharCodeAt || checkFromCharCode || checkHas || checkAdd || checkDelete)
            il.Emit(OpCodes.Br, lblCheckBuiltin);

        il.MarkLabel(lblCheckClosure);
        il.Emit(OpCodes.Ldloca, locJsVal);
        il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
        il.Emit(OpCodes.Isinst, typeof(JsClosure));
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, locClosure);
        il.Emit(OpCodes.Brfalse, (checkPush || checkPop || checkMapGet || checkSet) ? lblCheckBuiltin : lblGeneral);

        var lblHaveRet = hasHandlers ? il.DefineLabel() : default;
        if (hasHandlers)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locClosure);
            il.EmitInt(objReg);
            il.EmitInt(argStart);
            il.EmitInt(argc);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitCallClosureNoThrow);
            il.Emit(OpCodes.Stloc, locJsVal);
            il.Emit(OpCodes.Br, lblHaveRet);
        }
        else
        {
            il.EmitRegAddr(locR0, dstReg);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locClosure);
            il.EmitInt(objReg);
            il.EmitInt(argStart);
            il.EmitInt(argc);
            il.Emit(OpCodes.Call, IlMeta.Vm_JitCallClosure);
            il.Emit(OpCodes.Stobj, typeof(JsValue));
            il.Emit(OpCodes.Br, lblDone);
        }

        if (hasIntrinsic)
        {
            var builtinFail = (mathIntrinsic.HasValue || checkCharCodeAt || checkFromCharCode || checkHas || checkAdd || checkDelete)
                ? lblCheckClosure
                : lblGeneral;
            il.MarkLabel(lblCheckBuiltin);
            il.Emit(OpCodes.Ldloca, locJsVal);
            il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Ref);
            il.Emit(OpCodes.Isinst, typeof(JsBuiltin));
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, locBuiltin);
            il.Emit(OpCodes.Brfalse, builtinFail);

            if (mathIntrinsic.HasValue)
            {
                var (id, method) = mathIntrinsic.Value;
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.EmitInt((int)id);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                for (int i = 0; i < argc; i++)
                {
                    il.EmitRegAddr(locR0, argStart + i);
                    il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                    il.Emit(OpCodes.Ldc_I8, 15L);
                    il.Emit(OpCodes.Ble_Un, lblGeneral);
                }
                il.EmitRegAddr(locR0, dstReg);
                for (int i = 0; i < argc; i++)
                {
                    il.EmitRegAddr(locR0, argStart + i);
                    il.EmitLoadNumberFromAddr();
                }
                if (method != null) il.Emit(OpCodes.Call, method);
                il.EmitStoreNumberToAddr();
                il.Emit(OpCodes.Br, lblDone);
            }
            else if (checkCharCodeAt)
            {
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.EmitInt((int)BuiltinIntrinsic.StringCharCodeAt);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                il.EmitRegAddr(locR0, objReg);
                il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                il.Emit(OpCodes.Ldc_I8, (long)JsValue.StringBits);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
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
                il.EmitRegAddr(locR0, dstReg);
                il.EmitRegAddr(locR0, objReg);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitStringCharCodeAt);
                il.EmitStoreNumberToAddr();
                il.Emit(OpCodes.Br, lblDone);
            }
            else if (checkFromCharCode)
            {
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.EmitInt((int)BuiltinIntrinsic.StringFromCharCode);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Ldfld, IlMeta.JsValue_Bits);
                il.Emit(OpCodes.Ldc_I8, 15L);
                il.Emit(OpCodes.Ble_Un, lblGeneral);
                il.EmitRegAddr(locR0, dstReg);
                il.Emit(OpCodes.Ldarg_0);
                il.EmitRegAddr(locR0, argStart);
                il.EmitLoadNumberFromAddr();
                il.Emit(OpCodes.Call, IlMeta.Vm_JitStringFromCharCode);
                il.Emit(OpCodes.Stobj, typeof(JsValue));
                il.Emit(OpCodes.Br, lblDone);
            }
            else if (checkPush)
            {
                // Fast inline arr.push(v) on a pristine dense array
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
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Ldloc, locInt);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stfld, IlMeta.JsArray_Length);
                il.Emit(OpCodes.Br, lblPushDone);

                il.MarkLabel(lblSlowPush);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Ldobj, typeof(JsValue));
                il.Emit(OpCodes.Call, IlMeta.JsArray_Push);

                il.MarkLabel(lblPushDone);
                il.EmitRegAddr(locR0, dstReg);
                il.Emit(OpCodes.Ldloc, locJsArr);
                il.Emit(OpCodes.Ldfld, IlMeta.JsArray_Length);
                il.Emit(OpCodes.Conv_R_Un);
                il.Emit(OpCodes.Conv_R8);
                il.EmitStoreNumberToAddr();
                il.Emit(OpCodes.Br, lblDone);
            }
            else if (checkPop)
            {
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.EmitInt((int)BuiltinIntrinsic.ArrayPop);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                il.EmitRegAddr(locR0, objReg);
                il.Emit(OpCodes.Ldloca, locJsVal2);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitTryArrayPop);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.EmitRegAddr(locR0, dstReg);
                il.Emit(OpCodes.Ldloca, locJsVal2);
                il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                il.Emit(OpCodes.Br, lblDone);
            }
            else if (checkMapGet)
            {
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.EmitInt((int)BuiltinIntrinsic.MapGet);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                il.EmitRegAddr(locR0, objReg);
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Ldloca, locJsVal2);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitTryMapGet);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.EmitRegAddr(locR0, dstReg);
                il.Emit(OpCodes.Ldloca, locJsVal2);
                il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                il.Emit(OpCodes.Br, lblDone);
            }
            else if (checkHas)
            {
                var lblCheckMapHas = il.DefineLabel();
                var locBool = il.DeclareLocal(typeof(bool));
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, locInt);
                il.EmitInt((int)BuiltinIntrinsic.SetHas);
                il.Emit(OpCodes.Bne_Un, lblCheckMapHas);
                il.EmitRegAddr(locR0, objReg);
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Ldloca, locBool);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitTrySetHas);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.EmitRegAddr(locR0, dstReg);
                il.Emit(OpCodes.Ldloc, locBool);
                il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                il.Emit(OpCodes.Stobj, typeof(JsValue));
                il.Emit(OpCodes.Br, lblDone);

                il.MarkLabel(lblCheckMapHas);
                il.Emit(OpCodes.Ldloc, locInt);
                il.EmitInt((int)BuiltinIntrinsic.MapHas);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                il.EmitRegAddr(locR0, objReg);
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Ldloca, locBool);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitTryMapHas);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.EmitRegAddr(locR0, dstReg);
                il.Emit(OpCodes.Ldloc, locBool);
                il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                il.Emit(OpCodes.Stobj, typeof(JsValue));
                il.Emit(OpCodes.Br, lblDone);
            }
            else if (checkSet)
            {
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.EmitInt((int)BuiltinIntrinsic.MapSet);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                il.Emit(OpCodes.Ldarg_0);
                il.EmitRegAddr(locR0, objReg);
                il.EmitRegAddr(locR0, argStart);
                il.EmitRegAddr(locR0, argStart + 1);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitTryMapSet);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.EmitRegAddr(locR0, dstReg);
                il.EmitRegAddr(locR0, objReg);
                il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                il.Emit(OpCodes.Br, lblDone);
            }
            else if (checkAdd)
            {
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.EmitInt((int)BuiltinIntrinsic.SetAdd);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                il.Emit(OpCodes.Ldarg_0);
                il.EmitRegAddr(locR0, objReg);
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitTrySetAdd);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.EmitRegAddr(locR0, dstReg);
                il.EmitRegAddr(locR0, objReg);
                il.Emit(OpCodes.Call, IlMeta.JsValue_Store);
                il.Emit(OpCodes.Br, lblDone);
            }
            else if (checkDelete)
            {
                var lblCheckMapDel = il.DefineLabel();
                var locBool = il.DeclareLocal(typeof(bool));
                il.Emit(OpCodes.Ldloc, locBuiltin);
                il.Emit(OpCodes.Ldfld, IlMeta.JsBuiltin_IntrinsicId);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, locInt);
                il.EmitInt((int)BuiltinIntrinsic.SetDelete);
                il.Emit(OpCodes.Bne_Un, lblCheckMapDel);
                il.EmitRegAddr(locR0, objReg);
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Ldloca, locBool);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitTrySetDelete);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.EmitRegAddr(locR0, dstReg);
                il.Emit(OpCodes.Ldloc, locBool);
                il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                il.Emit(OpCodes.Stobj, typeof(JsValue));
                il.Emit(OpCodes.Br, lblDone);

                il.MarkLabel(lblCheckMapDel);
                il.Emit(OpCodes.Ldloc, locInt);
                il.EmitInt((int)BuiltinIntrinsic.MapDelete);
                il.Emit(OpCodes.Bne_Un, lblGeneral);
                il.EmitRegAddr(locR0, objReg);
                il.EmitRegAddr(locR0, argStart);
                il.Emit(OpCodes.Ldloca, locBool);
                il.Emit(OpCodes.Call, IlMeta.Vm_JitTryMapDelete);
                il.Emit(OpCodes.Brfalse, lblGeneral);
                il.EmitRegAddr(locR0, dstReg);
                il.Emit(OpCodes.Ldloc, locBool);
                il.Emit(OpCodes.Call, IlMeta.JsValue_FromBool);
                il.Emit(OpCodes.Stobj, typeof(JsValue));
                il.Emit(OpCodes.Br, lblDone);
            }
        }

        il.MarkLabel(lblGeneral);
        if (hasHandlers)
        {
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
            il.Emit(OpCodes.Call, IlMeta.Vm_JitCallMethodGeneralNoThrow);
            il.Emit(OpCodes.Stloc, locJsVal);

            il.MarkLabel(lblHaveRet);
            var lblOk = il.DefineLabel();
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
            il.Emit(OpCodes.Stobj, typeof(JsValue));
        }

        il.MarkLabel(lblDone);
    }
}
