using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Jaunt.Compiler;
using Jaunt.Runtime;

namespace Jaunt.Jit;

/// <summary>
/// Pre-resolved reflection handles for IL emission. Resolved once per process so compiling a JS function
/// performs zero reflection lookups.
/// </summary>
internal static class IlMeta
{
    private const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AnyStat = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static FieldInfo F(Type t, string name) =>
        t.GetField(name, AnyInst | AnyStat) ?? throw new MissingFieldException(t.FullName, name);

    private static MethodInfo M(Type t, string name, params Type[] args) =>
        t.GetMethod(name, AnyInst | AnyStat, null, args, null) ?? throw new MissingMethodException(t.FullName, name);

    private static MethodInfo MAny(Type t, string name) =>
        t.GetMethod(name, AnyInst | AnyStat) ?? throw new MissingMethodException(t.FullName, name);

    private static ConstructorInfo C(Type t, params Type[] args) =>
        t.GetConstructor(AnyInst, null, args, null) ?? throw new MissingMethodException(t.FullName, ".ctor");

    // ---- Frame fields
    public static readonly FieldInfo Frame_Regs = F(typeof(Frame), nameof(Frame.Regs));
    public static readonly FieldInfo Frame_Base = F(typeof(Frame), nameof(Frame.Base));
    public static readonly FieldInfo Frame_Pc = F(typeof(Frame), nameof(Frame.Pc));
    public static readonly FieldInfo Frame_Env = F(typeof(Frame), nameof(Frame.Env));
    public static readonly FieldInfo Frame_EnvDepth = F(typeof(Frame), nameof(Frame.EnvDepth));
    public static readonly FieldInfo Frame_This = F(typeof(Frame), nameof(Frame.This));
    public static readonly FieldInfo Frame_ThisBox = F(typeof(Frame), nameof(Frame.ThisBox));
    public static readonly FieldInfo Frame_Callee = F(typeof(Frame), nameof(Frame.Callee));
    public static readonly FieldInfo Frame_Feedback = F(typeof(Frame), nameof(Frame.Feedback));

    // ---- Feedback & IcEntry fields
    public static readonly FieldInfo Feedback_Ics = F(typeof(Feedback), nameof(Feedback.Ics));
    public static readonly FieldInfo Feedback_Constants = F(typeof(Feedback), nameof(Feedback.Constants));
    public static readonly FieldInfo Feedback_JitEntry = F(typeof(Feedback), nameof(Feedback.JitEntry));
    public static readonly FieldInfo Feedback_JitFastEntry = F(typeof(Feedback), nameof(Feedback.JitFastEntry));
    public static readonly FieldInfo Ic_Shape = F(typeof(IcEntry), nameof(IcEntry.Shape));
    public static readonly FieldInfo Ic_Target = F(typeof(IcEntry), nameof(IcEntry.Target));
    public static readonly FieldInfo Ic_Slot = F(typeof(IcEntry), nameof(IcEntry.Slot));
    public static readonly FieldInfo Ic_Epoch = F(typeof(IcEntry), nameof(IcEntry.Epoch));
    public static readonly FieldInfo Ic_Kind = F(typeof(IcEntry), nameof(IcEntry.Kind));

    // ---- Vm fields
    public static readonly FieldInfo Vm_Realm = F(typeof(Vm), nameof(Vm.Realm));
    public static readonly FieldInfo Vm_ProtoEpoch = F(typeof(Vm), nameof(Vm.ProtoEpoch));
    public static readonly FieldInfo Vm_Ticks = F(typeof(Vm), nameof(Vm._ticks));
    public static readonly FieldInfo Vm_Sp = F(typeof(Vm), nameof(Vm.Sp));
    public static readonly FieldInfo Vm_SpLimit = F(typeof(Vm), nameof(Vm._spLimit));
    public static readonly FieldInfo Frame_Argc = F(typeof(Frame), nameof(Frame.Argc));

    // ---- Realm / GlobalCell / PropertyMap / Env / ThisBox
    public static readonly FieldInfo Realm_GlobalObject = F(typeof(Realm), nameof(Realm.GlobalObject));
    public static readonly FieldInfo Realm_GlobalVersion = F(typeof(Realm), nameof(Realm.GlobalVersion));
    public static readonly FieldInfo Realm_ObjectRootShape = F(typeof(Realm), nameof(Realm.ObjectRootShape));
    public static readonly FieldInfo GlobalCell_Value = F(typeof(GlobalCell), nameof(GlobalCell.Value));
    public static readonly FieldInfo PropertyMap_Values = F(typeof(PropertyMap), nameof(PropertyMap.Values));
    public static readonly FieldInfo Env_Slots = F(typeof(Env), nameof(Env.Slots));
    public static readonly FieldInfo Env_Parent = F(typeof(Env), nameof(Env.Parent));
    public static readonly ConstructorInfo Env_Ctor = C(typeof(Env), typeof(Env), typeof(int), typeof(int));
    public static readonly MethodInfo Env_CopyForIteration = M(typeof(Env), nameof(Env.CopyForIteration));
    public static readonly FieldInfo ThisBox_Value = F(typeof(ThisBox), nameof(ThisBox.Value));

    // ---- JsValue
    public static readonly FieldInfo JsValue_Ref = F(typeof(JsValue), nameof(JsValue.Ref));
    public static readonly FieldInfo JsValue_Bits = F(typeof(JsValue), nameof(JsValue.Bits));
    public static readonly ConstructorInfo JsValue_CtorDouble = C(typeof(JsValue), typeof(double));
    public static readonly MethodInfo JsValue_LoadNumber = M(typeof(JsValue), nameof(JsValue.LoadNumber), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo JsValue_StoreNumber = M(typeof(JsValue), nameof(JsValue.StoreNumber), typeof(JsValue).MakeByRefType(), typeof(double));
    public static readonly MethodInfo JsValue_Store = M(typeof(JsValue), nameof(JsValue.Store), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo JsValue_FromBool = M(typeof(JsValue), nameof(JsValue.FromBool), typeof(bool));
    public static readonly MethodInfo JsValue_FromObject = M(typeof(JsValue), nameof(JsValue.FromObject), typeof(JsObject));
    public static readonly MethodInfo JsValue_GetStringLength = M(typeof(JsValue), "get_" + nameof(JsValue.StringLength));
    public static readonly MethodInfo JsValue_GetAsStringUnchecked = M(typeof(JsValue), "get_" + nameof(JsValue.AsStringUnchecked));
    public static readonly MethodInfo JsValue_GetNull = M(typeof(JsValue), "get_" + nameof(JsValue.Null));
    public static readonly MethodInfo JsValue_GetTrue = M(typeof(JsValue), "get_" + nameof(JsValue.True));
    public static readonly MethodInfo JsValue_GetFalse = M(typeof(JsValue), "get_" + nameof(JsValue.False));
    public static readonly MethodInfo JsValue_GetEmpty = M(typeof(JsValue), "get_" + nameof(JsValue.Empty));

    // ---- JsObject / JsArray / JsTypedArray / JsClosure / JsBuiltin / Accessor
    public static readonly FieldInfo JsObject_Shape = F(typeof(JsObject), nameof(JsObject.Shape));
    public static readonly FieldInfo JsObject_Slots = F(typeof(JsObject), nameof(JsObject.Slots));
    public static readonly FieldInfo JsObject_Dict = F(typeof(JsObject), nameof(JsObject.Dict));
    public static readonly FieldInfo JsObject_Extensible = F(typeof(JsObject), nameof(JsObject.Extensible));
    public static readonly FieldInfo JsObject_IsPrototypeObject = F(typeof(JsObject), nameof(JsObject.IsPrototypeObject));
    public static readonly FieldInfo JsObject_ElementKind = F(typeof(JsObject), nameof(JsObject.ElementKind));
    public static readonly ConstructorInfo JsObject_CtorShapeCap = C(typeof(JsObject), typeof(Realm), typeof(Shape), typeof(int));
    public static readonly ConstructorInfo JsObject_CtorShapeSlots = C(typeof(JsObject), typeof(Realm), typeof(Shape), typeof(JsValue[]));

    public static readonly FieldInfo JsArray_Items = F(typeof(JsArray), nameof(JsArray.Items));
    public static readonly FieldInfo JsArray_Length = F(typeof(JsArray), nameof(JsArray.Length));
    public static readonly FieldInfo JsArray_Dense = F(typeof(JsArray), nameof(JsArray.Dense));
    public static readonly FieldInfo JsArray_LengthWritable = F(typeof(JsArray), nameof(JsArray.LengthWritable));
    public static readonly MethodInfo JsArray_Push = M(typeof(JsArray), nameof(JsArray.Push), typeof(JsValue));
    public static readonly MethodInfo JsArray_TryGetElement = M(typeof(JsArray), nameof(JsArray.TryGetElement), typeof(uint), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo JsArray_ProtoChainMayHaveIndices = M(typeof(JsArray), nameof(JsArray.ProtoChainMayHaveIndices), typeof(JsObject));
    public static readonly MethodInfo JsObject_GetProto = M(typeof(JsObject), "get_" + nameof(JsObject.Proto));

    public static readonly FieldInfo JsClosure_Feedback = F(typeof(JsClosure), nameof(JsClosure.Feedback));
    public static readonly FieldInfo JsBuiltin_IntrinsicId = F(typeof(JsBuiltin), nameof(JsBuiltin.IntrinsicId));
    public static readonly FieldInfo JsThrowException_Value = F(typeof(JsThrowException), nameof(JsThrowException.Value));

    // ---- MemoryMarshal / Unsafe / BitConverter / Math / Operations
    public static readonly MethodInfo MemoryMarshal_GetJsValueArrayRef =
        typeof(MemoryMarshal).GetMethod(nameof(MemoryMarshal.GetArrayDataReference), 1, new[] { Type.MakeGenericMethodParameter(0).MakeArrayType() })!
            .MakeGenericMethod(typeof(JsValue));
    public static readonly MethodInfo MemoryMarshal_GetIcArrayRef =
        typeof(MemoryMarshal).GetMethod(nameof(MemoryMarshal.GetArrayDataReference), 1, new[] { Type.MakeGenericMethodParameter(0).MakeArrayType() })!
            .MakeGenericMethod(typeof(IcEntry));
    public static readonly MethodInfo Unsafe_AddJsValue =
        typeof(Unsafe).GetMethod(nameof(Unsafe.Add), 1, new[] { Type.MakeGenericMethodParameter(0).MakeByRefType(), typeof(int) })!
            .MakeGenericMethod(typeof(JsValue));
    public static readonly MethodInfo Unsafe_AddIcEntry =
        typeof(Unsafe).GetMethod(nameof(Unsafe.Add), 1, new[] { Type.MakeGenericMethodParameter(0).MakeByRefType(), typeof(int) })!
            .MakeGenericMethod(typeof(IcEntry));
    private static readonly MethodInfo Unsafe_AsGeneric =
        typeof(Unsafe).GetMethod(nameof(Unsafe.As), 1, new[] { typeof(object) })!;
    public static readonly MethodInfo Unsafe_AsJsObject = Unsafe_AsGeneric.MakeGenericMethod(typeof(JsObject));
    public static readonly MethodInfo Unsafe_AsJsArray = Unsafe_AsGeneric.MakeGenericMethod(typeof(JsArray));
    public static readonly MethodInfo Unsafe_AsJsTypedArray = Unsafe_AsGeneric.MakeGenericMethod(typeof(JsTypedArray));
    public static readonly MethodInfo Unsafe_AsShape = Unsafe_AsGeneric.MakeGenericMethod(typeof(Shape));
    public static readonly MethodInfo Unsafe_AsGlobalCell = Unsafe_AsGeneric.MakeGenericMethod(typeof(GlobalCell));
    public static readonly MethodInfo Unsafe_AsAccessor = Unsafe_AsGeneric.MakeGenericMethod(typeof(Accessor));
    public static readonly MethodInfo Unsafe_AsJsPrivateName = Unsafe_AsGeneric.MakeGenericMethod(typeof(JsPrivateName));
    public static readonly MethodInfo Unsafe_AsThisBox = Unsafe_AsGeneric.MakeGenericMethod(typeof(ThisBox));
    public static readonly MethodInfo BitConverter_DoubleToInt64Bits = M(typeof(BitConverter), nameof(BitConverter.DoubleToInt64Bits), typeof(double));
    public static readonly MethodInfo BitConverter_Int64BitsToDouble = M(typeof(BitConverter), nameof(BitConverter.Int64BitsToDouble), typeof(long));
    public static readonly MethodInfo Operations_DoubleToInt32 = M(typeof(Operations), nameof(Operations.DoubleToInt32), typeof(double));
    public static readonly MethodInfo Operations_NumberBitsToInt32 = M(typeof(Operations), nameof(Operations.NumberBitsToInt32), typeof(ulong));
    public static readonly MethodInfo MathBuiltins_Pow = M(typeof(MathBuiltins), nameof(MathBuiltins.Pow), typeof(double), typeof(double));
    public static readonly MethodInfo Math_Sqrt = M(typeof(Math), nameof(Math.Sqrt), typeof(double));
    public static readonly MethodInfo Math_Abs = M(typeof(Math), nameof(Math.Abs), typeof(double));
    public static readonly MethodInfo Math_Floor = M(typeof(Math), nameof(Math.Floor), typeof(double));
    public static readonly MethodInfo Math_Ceiling = M(typeof(Math), nameof(Math.Ceiling), typeof(double));
    public static readonly MethodInfo Math_Truncate = M(typeof(Math), nameof(Math.Truncate), typeof(double));
    public static readonly MethodInfo Math_Sin = M(typeof(Math), nameof(Math.Sin), typeof(double));
    public static readonly MethodInfo Math_Cos = M(typeof(Math), nameof(Math.Cos), typeof(double));
    public static readonly MethodInfo Math_Tan = M(typeof(Math), nameof(Math.Tan), typeof(double));
    public static readonly MethodInfo Math_Cbrt = M(typeof(Math), nameof(Math.Cbrt), typeof(double));
    public static readonly MethodInfo Math_Log = M(typeof(Math), nameof(Math.Log), typeof(double));
    public static readonly MethodInfo Math_Log10 = M(typeof(Math), nameof(Math.Log10), typeof(double));
    public static readonly MethodInfo Math_Log2 = M(typeof(Math), nameof(Math.Log2), typeof(double));
    public static readonly MethodInfo Math_Exp = M(typeof(Math), nameof(Math.Exp), typeof(double));
    public static readonly MethodInfo Math_Atan2 = M(typeof(Math), nameof(Math.Atan2), typeof(double), typeof(double));
    public static readonly MethodInfo Realm_ChargeProperty = M(typeof(Realm), nameof(Realm.ChargeProperty));
    public static readonly MethodInfo Realm_ChargeProperties = M(typeof(Realm), nameof(Realm.ChargeProperties), typeof(int));

    // ---- Vm JIT bridge helpers
    public static readonly MethodInfo Vm_Checkpoint = M(typeof(Vm), nameof(Vm.Checkpoint));
    public static readonly MethodInfo Vm_JitDeoptResume = M(typeof(Vm), nameof(Vm.JitDeoptResume), typeof(Frame));
    public static readonly MethodInfo Vm_JitResumeInInterpreter = M(typeof(Vm), nameof(Vm.JitResumeInInterpreter), typeof(Frame));
    public static readonly MethodInfo Vm_JitPopFramesAbove = M(typeof(Vm), nameof(Vm.JitPopFramesAbove), typeof(int));
    public static readonly MethodInfo Vm_JitMatchLocalHandler = M(typeof(Vm), nameof(Vm.JitMatchLocalHandler), typeof(Frame), typeof(JsValue));
    public static readonly MethodInfo Vm_JitThrow = M(typeof(Vm), nameof(Vm.JitThrow), typeof(JsValue));
    public static readonly MethodInfo Vm_JitReturnThrow = M(typeof(Vm), nameof(Vm.JitReturnThrow), typeof(JsValue));
    public static readonly MethodInfo Vm_JitThrowTdz = M(typeof(Vm), nameof(Vm.JitThrowTdz), typeof(Frame), typeof(int));
    public static readonly MethodInfo Vm_JitThrowThisTdz = M(typeof(Vm), nameof(Vm.JitThrowThisTdz));
    public static readonly MethodInfo Vm_JitThrowNullishRead = M(typeof(Vm), nameof(Vm.JitThrowNullishRead), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitThrowNullishSet = M(typeof(Vm), nameof(Vm.JitThrowNullishSet), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitFastCallBudget = M(typeof(Vm), nameof(Vm.JitFastCallBudget));
    public static readonly MethodInfo Vm_JitFastCallProbeStack = M(typeof(Vm), nameof(Vm.JitFastCallProbeStack));
    public static readonly MethodInfo Vm_JitThrowStackOverflow = M(typeof(Vm), nameof(Vm.JitThrowStackOverflow));

    public static readonly MethodInfo Vm_JitCallClosure = M(typeof(Vm), nameof(Vm.JitCallClosure), typeof(Frame), typeof(JsClosure), typeof(int), typeof(int), typeof(int));
    public static readonly MethodInfo Vm_JitCallClosureNoThrow = M(typeof(Vm), nameof(Vm.JitCallClosureNoThrow), typeof(Frame), typeof(JsClosure), typeof(int), typeof(int), typeof(int));
    public static readonly MethodInfo Vm_JitCallGeneral = M(typeof(Vm), nameof(Vm.JitCallGeneral), typeof(Frame), typeof(JsValue), typeof(int), typeof(int), typeof(int));
    public static readonly MethodInfo Vm_JitCallGeneralNoThrow = M(typeof(Vm), nameof(Vm.JitCallGeneralNoThrow), typeof(Frame), typeof(JsValue), typeof(int), typeof(int), typeof(int));
    public static readonly MethodInfo Vm_JitCallMethodGeneral = M(typeof(Vm), nameof(Vm.JitCallMethodGeneral), typeof(Frame), typeof(JsValue), typeof(JsValue), typeof(JsValue), typeof(int), typeof(int), typeof(int));
    public static readonly MethodInfo Vm_JitCallMethodGeneralNoThrow = M(typeof(Vm), nameof(Vm.JitCallMethodGeneralNoThrow), typeof(Frame), typeof(JsValue), typeof(JsValue), typeof(JsValue), typeof(int), typeof(int), typeof(int));
    public static readonly MethodInfo Vm_TakePending = M(typeof(Vm), nameof(Vm.TakePending));
    public static readonly MethodInfo Vm_TdzError = M(typeof(Vm), nameof(Vm.JitGetTdzError), typeof(Frame), typeof(int));
    public static readonly MethodInfo Vm_ThisTdzError = M(typeof(Vm), nameof(Vm.JitGetThisTdzError));
    public static readonly MethodInfo Vm_JitNew = M(typeof(Vm), nameof(Vm.JitNew), typeof(Frame), typeof(JsValue), typeof(int), typeof(int));
    public static readonly MethodInfo Vm_JitSuperCall = M(typeof(Vm), nameof(Vm.JitSuperCall), typeof(Frame), typeof(int), typeof(int));
    public static readonly MethodInfo Vm_JitSuperBind = M(typeof(Vm), nameof(Vm.JitSuperBind), typeof(Frame), typeof(JsValue));
    public static readonly MethodInfo Vm_JitTailCall = M(typeof(Vm), nameof(Vm.JitTailCall), typeof(Frame), typeof(int));

    public static readonly MethodInfo Vm_JitGetGlobalSlow = M(typeof(Vm), nameof(Vm.JitGetGlobalSlow), typeof(string), typeof(IcEntry).MakeByRefType());
    public static readonly MethodInfo Vm_JitSetGlobalSlow = M(typeof(Vm), nameof(Vm.JitSetGlobalSlow), typeof(string), typeof(JsValue), typeof(IcEntry).MakeByRefType(), typeof(bool));
    public static readonly MethodInfo Vm_JitGetPropSlow = M(typeof(Vm), nameof(Vm.JitGetPropSlow), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(IcEntry).MakeByRefType());
    public static readonly MethodInfo Vm_JitGetPropSlowNoThrow = M(typeof(Vm), nameof(Vm.JitGetPropSlowNoThrow), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(IcEntry).MakeByRefType());
    public static readonly MethodInfo Vm_JitCallCachedGetter = M(typeof(Vm), nameof(Vm.JitCallCachedGetter), typeof(Accessor), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitCallCachedGetterNoThrow = M(typeof(Vm), nameof(Vm.JitCallCachedGetterNoThrow), typeof(Accessor), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitSetPropSlow = M(typeof(Vm), nameof(Vm.JitSetPropSlow), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(IcEntry).MakeByRefType(), typeof(bool));
    public static readonly MethodInfo Vm_JitGrowSlots = M(typeof(Vm), nameof(Vm.JitGrowSlots), typeof(JsObject), typeof(int));
    public static readonly MethodInfo Vm_JitGetElemSlow = M(typeof(Vm), nameof(Vm.JitGetElemSlow), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(IcEntry).MakeByRefType());
    public static readonly MethodInfo Vm_JitSetElemSlow = M(typeof(Vm), nameof(Vm.JitSetElemSlow), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(bool), typeof(IcEntry).MakeByRefType());
    public static readonly MethodInfo Vm_JitTryArrayAppend = M(typeof(Vm), nameof(Vm.JitTryArrayAppend), typeof(JsArray), typeof(uint), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitTryStringGetElem = M(typeof(Vm), nameof(Vm.JitTryStringGetElem), typeof(JsValue).MakeByRefType(), typeof(int));
    public static readonly MethodInfo Vm_JitDefinePropK = M(typeof(Vm), nameof(Vm.JitDefinePropK), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(IcEntry).MakeByRefType());
    public static readonly MethodInfo Vm_JitDefineFieldK = M(typeof(Vm), nameof(Vm.JitDefineFieldK), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(IcEntry).MakeByRefType());
    public static readonly MethodInfo Vm_JitTypedGetFast = M(typeof(Vm), nameof(Vm.JitTypedGetFast), typeof(JsTypedArray), typeof(double), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitTypedSetFast = M(typeof(Vm), nameof(Vm.JitTypedSetFast), typeof(JsTypedArray), typeof(double), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitTypedGetDouble = M(typeof(Vm), nameof(Vm.JitTypedGetDouble), typeof(JsTypedArray), typeof(int), typeof(double).MakeByRefType());
    public static readonly MethodInfo Vm_JitTypedSetDouble = M(typeof(Vm), nameof(Vm.JitTypedSetDouble), typeof(JsTypedArray), typeof(int), typeof(double));

    public static readonly MethodInfo Vm_JitAddSlow = M(typeof(Vm), nameof(Vm.JitAddSlow), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitAddConst = M(typeof(Vm), nameof(Vm.JitAddConst), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitAddConstInt32 = M(typeof(Vm), nameof(Vm.JitAddConstInt32), typeof(int), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitAddConstDouble = M(typeof(Vm), nameof(Vm.JitAddConstDouble), typeof(double), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitToString = M(typeof(Vm), nameof(Vm.JitToString), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitInt32ToString = M(typeof(Vm), nameof(Vm.JitInt32ToString), typeof(int));
    public static readonly MethodInfo Vm_JitDoubleToString = M(typeof(Vm), nameof(Vm.JitDoubleToString), typeof(double));
    public static readonly MethodInfo Vm_JitIn = M(typeof(Vm), nameof(Vm.JitIn), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitInNoThrow = M(typeof(Vm), nameof(Vm.JitInNoThrow), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitInstanceOf = M(typeof(Vm), nameof(Vm.JitInstanceOf), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitInstanceOfNoThrow = M(typeof(Vm), nameof(Vm.JitInstanceOfNoThrow), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitLooseEquals = M(typeof(Vm), nameof(Vm.JitLooseEquals), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitArithSlow = M(typeof(Vm), nameof(Vm.JitArithSlow), typeof(Op), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitArithImmSlow = M(typeof(Vm), nameof(Vm.JitArithImmSlow), typeof(Op), typeof(JsValue).MakeByRefType(), typeof(int));
    public static readonly MethodInfo Vm_JitCompareSlow = M(typeof(Vm), nameof(Vm.JitCompareSlow), typeof(Op), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitCompareImmSlow = M(typeof(Vm), nameof(Vm.JitCompareImmSlow), typeof(Op), typeof(JsValue).MakeByRefType(), typeof(int));
    public static readonly MethodInfo Vm_JitStrictEquals = M(typeof(Vm), nameof(Vm.JitStrictEquals), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitTruthy = M(typeof(Vm), nameof(Vm.JitTruthy), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitMod = M(typeof(Vm), nameof(Vm.JitMod), typeof(double), typeof(double));
    public static readonly MethodInfo Vm_JitTypeof = M(typeof(Vm), nameof(Vm.JitTypeof), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitNegSlow = M(typeof(Vm), nameof(Vm.JitNegSlow), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitPlusSlow = M(typeof(Vm), nameof(Vm.JitPlusSlow), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitPlusDoubleSlow = M(typeof(Vm), nameof(Vm.JitPlusDoubleSlow), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitToNumericSlow = M(typeof(Vm), nameof(Vm.JitToNumericSlow), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitIncSlow = M(typeof(Vm), nameof(Vm.JitIncSlow), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitDecSlow = M(typeof(Vm), nameof(Vm.JitDecSlow), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitToPropertyKey = M(typeof(Vm), nameof(Vm.JitToPropertyKey), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitToPropertyKeyChk = M(typeof(Vm), nameof(Vm.JitToPropertyKeyChk), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitDelProp = M(typeof(Vm), nameof(Vm.JitDelProp), typeof(JsValue).MakeByRefType(), typeof(string), typeof(bool));
    public static readonly MethodInfo Vm_JitDelElem = M(typeof(Vm), nameof(Vm.JitDelElem), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(bool));

    public static readonly MethodInfo Vm_JitNewObject = M(typeof(Vm), nameof(Vm.JitNewObject), typeof(int));
    public static readonly MethodInfo Vm_JitNewObjectLiteral = M(typeof(Vm), nameof(Vm.JitNewObjectLiteral), typeof(Frame), typeof(int), typeof(IcEntry).MakeByRefType(), typeof(int), typeof(int));
    public static readonly MethodInfo Vm_JitNewArray = M(typeof(Vm), nameof(Vm.JitNewArray), typeof(int));
    public static readonly MethodInfo Vm_JitClosure = M(typeof(Vm), nameof(Vm.JitClosure), typeof(Frame), typeof(int));
    public static readonly MethodInfo Vm_JitPrivateGet = M(typeof(Vm), nameof(Vm.JitPrivateGet), typeof(JsValue).MakeByRefType(), typeof(JsPrivateName));
    public static readonly MethodInfo Vm_JitPrivateSet = M(typeof(Vm), nameof(Vm.JitPrivateSet), typeof(JsValue).MakeByRefType(), typeof(JsPrivateName), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitPrivateDefine = M(typeof(Vm), nameof(Vm.JitPrivateDefine), typeof(JsValue).MakeByRefType(), typeof(JsPrivateName), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitPrivateGetFast = M(typeof(Vm), nameof(Vm.JitPrivateGetFast), typeof(JsValue).MakeByRefType(), typeof(JsPrivateName), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitPrivateSetFast = M(typeof(Vm), nameof(Vm.JitPrivateSetFast), typeof(JsValue).MakeByRefType(), typeof(JsPrivateName), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitIterNext = M(typeof(Vm), nameof(Vm.JitIterNext), typeof(Frame), typeof(int));
    public static readonly MethodInfo Vm_JitForInNext = M(typeof(Vm), nameof(Vm.JitForInNext), typeof(Frame), typeof(int));
    public static readonly MethodInfo Vm_JitDestructArray = M(typeof(Vm), nameof(Vm.JitDestructArray), typeof(Frame), typeof(JsValue).MakeByRefType(), typeof(int), typeof(int));
    public static readonly MethodInfo Vm_JitRareOp = M(typeof(Vm), nameof(Vm.JitRareOp), typeof(Frame), typeof(int));

    public static readonly MethodInfo Vm_JitMathRound = M(typeof(Vm), nameof(Vm.JitMathRound), typeof(double));
    public static readonly MethodInfo Vm_JitMathSign = M(typeof(Vm), nameof(Vm.JitMathSign), typeof(double));
    public static readonly MethodInfo Vm_JitMathHypot2 = M(typeof(Vm), nameof(Vm.JitMathHypot2), typeof(double), typeof(double));
    public static readonly MethodInfo Vm_JitMathMin2 = M(typeof(Vm), nameof(Vm.JitMathMin2), typeof(double), typeof(double));
    public static readonly MethodInfo Vm_JitMathMax2 = M(typeof(Vm), nameof(Vm.JitMathMax2), typeof(double), typeof(double));
    public static readonly MethodInfo Vm_JitMathMin3 = M(typeof(Vm), nameof(Vm.JitMathMin3), typeof(double), typeof(double), typeof(double));
    public static readonly MethodInfo Vm_JitMathMax3 = M(typeof(Vm), nameof(Vm.JitMathMax3), typeof(double), typeof(double), typeof(double));
    public static readonly MethodInfo Vm_JitMathMin4 = M(typeof(Vm), nameof(Vm.JitMathMin4), typeof(double), typeof(double), typeof(double), typeof(double));
    public static readonly MethodInfo Vm_JitMathMax4 = M(typeof(Vm), nameof(Vm.JitMathMax4), typeof(double), typeof(double), typeof(double), typeof(double));
    public static readonly MethodInfo Vm_JitStringCharCodeAt = M(typeof(Vm), nameof(Vm.JitStringCharCodeAt), typeof(JsValue).MakeByRefType(), typeof(int));
    public static readonly MethodInfo Vm_JitStringCharAt = M(typeof(Vm), nameof(Vm.JitStringCharAt), typeof(JsValue).MakeByRefType(), typeof(int));
    public static readonly MethodInfo Vm_JitStringCodePointAt = M(typeof(Vm), nameof(Vm.JitStringCodePointAt), typeof(JsValue).MakeByRefType(), typeof(int));
    public static readonly MethodInfo Vm_JitStringFromCharCode = M(typeof(Vm), nameof(Vm.JitStringFromCharCode), typeof(double));
    public static readonly MethodInfo Vm_JitMathClz32 = M(typeof(Vm), nameof(Vm.JitMathClz32), typeof(double));
    public static readonly MethodInfo Vm_JitMathFround = M(typeof(Vm), nameof(Vm.JitMathFround), typeof(double));
    public static readonly MethodInfo Vm_JitMathImul = M(typeof(Vm), nameof(Vm.JitMathImul), typeof(double), typeof(double));
    public static readonly MethodInfo Vm_JitNumberIsFinite = M(typeof(Vm), nameof(Vm.JitNumberIsFinite), typeof(double));
    public static readonly MethodInfo Vm_JitNumberIsNaN = M(typeof(Vm), nameof(Vm.JitNumberIsNaN), typeof(double));
    public static readonly MethodInfo Vm_JitNumberIsInteger = M(typeof(Vm), nameof(Vm.JitNumberIsInteger), typeof(double));
    public static readonly MethodInfo Vm_JitNumberIsSafeInteger = M(typeof(Vm), nameof(Vm.JitNumberIsSafeInteger), typeof(double));

    public static readonly MethodInfo Vm_JitTryArrayPop = M(typeof(Vm), nameof(Vm.JitTryArrayPop), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitTryMapGet = M(typeof(Vm), nameof(Vm.JitTryMapGet), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitTryMapGetDouble = M(typeof(Vm), nameof(Vm.JitTryMapGetDouble), typeof(JsValue).MakeByRefType(), typeof(double), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitTryMapHas = M(typeof(Vm), nameof(Vm.JitTryMapHas), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(bool).MakeByRefType());
    public static readonly MethodInfo Vm_JitTryMapHasDouble = M(typeof(Vm), nameof(Vm.JitTryMapHasDouble), typeof(JsValue).MakeByRefType(), typeof(double), typeof(bool).MakeByRefType());
    public static readonly MethodInfo Vm_JitTryMapSet = M(typeof(Vm), nameof(Vm.JitTryMapSet), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitTryMapDelete = M(typeof(Vm), nameof(Vm.JitTryMapDelete), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(bool).MakeByRefType());
    public static readonly MethodInfo Vm_JitTrySetHas = M(typeof(Vm), nameof(Vm.JitTrySetHas), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(bool).MakeByRefType());
    public static readonly MethodInfo Vm_JitTrySetHasDouble = M(typeof(Vm), nameof(Vm.JitTrySetHasDouble), typeof(JsValue).MakeByRefType(), typeof(double), typeof(bool).MakeByRefType());
    public static readonly MethodInfo Vm_JitTrySetAdd = M(typeof(Vm), nameof(Vm.JitTrySetAdd), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType());
    public static readonly MethodInfo Vm_JitTrySetAddDouble = M(typeof(Vm), nameof(Vm.JitTrySetAddDouble), typeof(JsValue).MakeByRefType(), typeof(double));
    public static readonly MethodInfo Vm_JitTrySetDelete = M(typeof(Vm), nameof(Vm.JitTrySetDelete), typeof(JsValue).MakeByRefType(), typeof(JsValue).MakeByRefType(), typeof(bool).MakeByRefType());
    public static readonly MethodInfo Vm_JitTrySetDeleteDouble = M(typeof(Vm), nameof(Vm.JitTrySetDeleteDouble), typeof(JsValue).MakeByRefType(), typeof(double), typeof(bool).MakeByRefType());
    public static readonly MethodInfo Vm_JitTryDataViewGet = M(typeof(Vm), nameof(Vm.JitTryDataViewGet), typeof(JsValue).MakeByRefType(), typeof(int), typeof(bool), typeof(int), typeof(double).MakeByRefType());
    public static readonly MethodInfo Vm_JitTryDataViewSet = M(typeof(Vm), nameof(Vm.JitTryDataViewSet), typeof(JsValue).MakeByRefType(), typeof(int), typeof(double), typeof(bool), typeof(int));

    public static readonly MethodInfo Vm_JitCallFallbackD0 = M(typeof(Vm), nameof(Vm.JitCallFallbackD0), typeof(JsValue));
    public static readonly MethodInfo Vm_JitCallFallbackD1 = M(typeof(Vm), nameof(Vm.JitCallFallbackD1), typeof(JsValue), typeof(double));
    public static readonly MethodInfo Vm_JitCallFallbackD2 = M(typeof(Vm), nameof(Vm.JitCallFallbackD2), typeof(JsValue), typeof(double), typeof(double));
    public static readonly MethodInfo Vm_JitCallFallbackD3 = M(typeof(Vm), nameof(Vm.JitCallFallbackD3), typeof(JsValue), typeof(double), typeof(double), typeof(double));
    public static readonly MethodInfo Vm_JitCallFallbackD4 = M(typeof(Vm), nameof(Vm.JitCallFallbackD4), typeof(JsValue), typeof(double), typeof(double), typeof(double), typeof(double));
    public static readonly MethodInfo Vm_JitCallMethodFallbackD1 = M(typeof(Vm), nameof(Vm.JitCallMethodFallbackD1), typeof(JsValue), typeof(JsValue), typeof(double));
    public static readonly MethodInfo Vm_JitCallMethodFallbackD2 = M(typeof(Vm), nameof(Vm.JitCallMethodFallbackD2), typeof(JsValue), typeof(JsValue), typeof(double), typeof(double));
    public static readonly MethodInfo Vm_JitCallMethodFallbackD3 = M(typeof(Vm), nameof(Vm.JitCallMethodFallbackD3), typeof(JsValue), typeof(JsValue), typeof(double), typeof(double), typeof(double));
    public static readonly MethodInfo Vm_JitCallMethodFallbackD4 = M(typeof(Vm), nameof(Vm.JitCallMethodFallbackD4), typeof(JsValue), typeof(JsValue), typeof(double), typeof(double), typeof(double), typeof(double));
    public static readonly FieldInfo JitFastCallBailout_Value = F(typeof(JitFastCallBailoutException), nameof(JitFastCallBailoutException.Value));

    public static readonly MethodInfo FastD0_Invoke = M(typeof(JsJitFastD0), nameof(JsJitFastD0.Invoke), typeof(Vm), typeof(JsClosure), typeof(int));
    public static readonly MethodInfo FastD1_Invoke = M(typeof(JsJitFastD1), nameof(JsJitFastD1.Invoke), typeof(Vm), typeof(JsClosure), typeof(double), typeof(int));
    public static readonly MethodInfo FastD2_Invoke = M(typeof(JsJitFastD2), nameof(JsJitFastD2.Invoke), typeof(Vm), typeof(JsClosure), typeof(double), typeof(double), typeof(int));
    public static readonly MethodInfo FastD3_Invoke = M(typeof(JsJitFastD3), nameof(JsJitFastD3.Invoke), typeof(Vm), typeof(JsClosure), typeof(double), typeof(double), typeof(double), typeof(int));
    public static readonly MethodInfo FastD4_Invoke = M(typeof(JsJitFastD4), nameof(JsJitFastD4.Invoke), typeof(Vm), typeof(JsClosure), typeof(double), typeof(double), typeof(double), typeof(double), typeof(int));
    public static readonly MethodInfo FastB1_Invoke = M(typeof(JsJitFastB1), nameof(JsJitFastB1.Invoke), typeof(Vm), typeof(JsClosure), typeof(double), typeof(int));
    public static readonly MethodInfo FastB2_Invoke = M(typeof(JsJitFastB2), nameof(JsJitFastB2.Invoke), typeof(Vm), typeof(JsClosure), typeof(double), typeof(double), typeof(int));

    // ---- IL emission helpers

    public static void EmitInt(this ILGenerator il, int v)
    {
        switch (v)
        {
            case -1: il.Emit(OpCodes.Ldc_I4_M1); break;
            case 0: il.Emit(OpCodes.Ldc_I4_0); break;
            case 1: il.Emit(OpCodes.Ldc_I4_1); break;
            case 2: il.Emit(OpCodes.Ldc_I4_2); break;
            case 3: il.Emit(OpCodes.Ldc_I4_3); break;
            case 4: il.Emit(OpCodes.Ldc_I4_4); break;
            case 5: il.Emit(OpCodes.Ldc_I4_5); break;
            case 6: il.Emit(OpCodes.Ldc_I4_6); break;
            case 7: il.Emit(OpCodes.Ldc_I4_7); break;
            case 8: il.Emit(OpCodes.Ldc_I4_8); break;
            default:
                if (v >= -128 && v <= 127) il.Emit(OpCodes.Ldc_I4_S, (sbyte)v);
                else il.Emit(OpCodes.Ldc_I4, v);
                break;
        }
    }

    /// <summary>Pushes <c>ref r0[reg]</c> onto the evaluation stack (using <paramref name="r0Local"/> of type <c>JsValue&amp;</c>).</summary>
    public static void EmitRegAddr(this ILGenerator il, LocalBuilder r0Local, int reg)
    {
        il.Emit(OpCodes.Ldloc, r0Local);
        if (reg != 0)
        {
            il.EmitInt(reg);
            il.Emit(OpCodes.Call, Unsafe_AddJsValue);
        }
    }

    /// <summary>Pushes <c>ref ics[icIndex]</c> onto the evaluation stack.</summary>
    public static void EmitIcAddr(this ILGenerator il, LocalBuilder icsLocal, int icIndex)
    {
        il.Emit(OpCodes.Ldloc, icsLocal);
        il.EmitInt(icIndex);
        il.Emit(OpCodes.Ldelema, typeof(IcEntry));
    }

    /// <summary>Pushes <c>ref k[constIndex]</c> onto the evaluation stack.</summary>
    public static void EmitConstAddr(this ILGenerator il, LocalBuilder kLocal, int constIndex)
    {
        il.Emit(OpCodes.Ldloc, kLocal);
        il.EmitInt(constIndex);
        il.Emit(OpCodes.Ldelema, typeof(JsValue));
    }

    /// <summary>Sets <c>frame.Pc = pc</c> (argument 1 is <c>Frame</c>).</summary>
    public static void EmitSetPc(this ILGenerator il, int pc)
    {
        il.Emit(OpCodes.Ldarg_1);
        il.EmitInt(pc);
        il.Emit(OpCodes.Stfld, Frame_Pc);
    }

    /// <summary>Emits inline back-edge budget tick check: <c>if (--vm._ticks &lt;= 0) { frame.Pc = pc + 1; vm.Checkpoint(); }</c>.</summary>
    public static void EmitBackEdgeTick(this ILGenerator il, int pc, LocalBuilder intScratch)
    {
        var ok = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, Vm_Ticks);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, intScratch);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, intScratch);
        il.Emit(OpCodes.Stfld, Vm_Ticks);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Bgt_S, ok);
        il.EmitSetPc(pc + 1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, Vm_Checkpoint);
        il.MarkLabel(ok);
    }

    /// <summary>Pushes <c>double</c> from <c>ref JsValue</c> currently on stack (must be a number).</summary>
    public static void EmitLoadNumberFromAddr(this ILGenerator il)
    {
        il.Emit(OpCodes.Call, JsValue_LoadNumber);
    }

    /// <summary>Stores <c>double</c> (on stack, after <c>ref JsValue</c> dest) via <see cref="JsValue.StoreNumber"/>.</summary>
    public static void EmitStoreNumberToAddr(this ILGenerator il)
    {
        il.Emit(OpCodes.Call, JsValue_StoreNumber);
    }
}
