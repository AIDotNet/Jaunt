using System;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Jaunt.Runtime;

internal static class NumberBuiltins
{
    internal static readonly NativeFn IsIntegerFn = static (in NativeArgs a) => JsValue.FromBool(a[0].IsNumber && double.IsFinite(a[0].Num) && Math.Truncate(a[0].Num) == a[0].Num);
    internal static readonly NativeFn IsSafeIntegerFn = static (in NativeArgs a) => JsValue.FromBool(a[0].IsNumber && double.IsFinite(a[0].Num) && Math.Truncate(a[0].Num) == a[0].Num && Math.Abs(a[0].Num) <= 9007199254740991.0);
    internal static readonly NativeFn IsFiniteFn = static (in NativeArgs a) => JsValue.FromBool(a[0].IsNumber && double.IsFinite(a[0].Num));
    internal static readonly NativeFn IsNaNFn = static (in NativeArgs a) => JsValue.FromBool(a[0].IsNumber && double.IsNaN(a[0].Num));

    public static void Setup(Realm r)
    {
        var proto = new JsPrimitiveWrapper(r, r.ObjectPrototype, JsValue.Zero);
        r.NumberPrototype = proto;
        var ctor = r.Constructor("Number", 1, static (in NativeArgs a) =>
        {
            double n = 0;
            if (a.Length > 0)
            {
                var prim = Operations.ToNumericValue(a.Realm, a[0]);
                n = prim.IsBigInt ? BigIntOps.ToDouble(prim.BigIntValue) : prim.Num;
            }
            if (!a.IsConstruct) return new JsValue(n);
            var p = Operations.GetPrototypeFromConstructor(a.Realm, a.NewTarget.AsObjectUnchecked, a.Realm.NumberPrototype);
            return JsValue.FromObject(new JsPrimitiveWrapper(a.Realm, p, new JsValue(n)));
        }, proto);
        r.DefineGlobal("Number", JsValue.FromObject(ctor));
        ctor.AddOwnProperty("MAX_SAFE_INTEGER", new JsValue(9007199254740991.0), PropFlags.None);
        ctor.AddOwnProperty("MIN_SAFE_INTEGER", new JsValue(-9007199254740991.0), PropFlags.None);
        ctor.AddOwnProperty("MAX_VALUE", new JsValue(double.MaxValue), PropFlags.None);
        ctor.AddOwnProperty("MIN_VALUE", new JsValue(double.Epsilon), PropFlags.None);
        ctor.AddOwnProperty("EPSILON", new JsValue(Math.Pow(2, -52)), PropFlags.None);
        ctor.AddOwnProperty("NaN", JsValue.NaN, PropFlags.None);
        ctor.AddOwnProperty("POSITIVE_INFINITY", new JsValue(double.PositiveInfinity), PropFlags.None);
        ctor.AddOwnProperty("NEGATIVE_INFINITY", new JsValue(double.NegativeInfinity), PropFlags.None);
        r.Method(ctor, "isInteger", 1, IsIntegerFn);
        r.Method(ctor, "isSafeInteger", 1, IsSafeIntegerFn);
        r.Method(ctor, "isFinite", 1, IsFiniteFn);
        r.Method(ctor, "isNaN", 1, IsNaNFn);
        // Number.parseFloat / parseInt are the same function objects as the globals
        r.Ensure(IntrinsicGroup.Globals);
        ctor.DefineHidden("parseFloat", r.GlobalObject.Get("parseFloat"));
        ctor.DefineHidden("parseInt", r.GlobalObject.Get("parseInt"));
        r.Method(proto, "toString", 1, static (in NativeArgs a) =>
        {
            double x = ThisNumber(a);
            int radix = a[0].IsUndefined ? 10 : (int)Operations.ToIntegerOrInfinity(a.Realm, a[0]);
            if (radix < 2 || radix > 36) throw JsErrors.RangeError(a.Realm, "toString() radix must be between 2 and 36");
            return new JsValue(NumberFormatting.ToRadixString(x, radix));
        });
        r.Method(proto, "toLocaleString", 0, static (in NativeArgs a) =>
        {
            double x = ThisNumber(a);
            // ECMA-402 20.2.1: format with a new %Intl.NumberFormat%(locales, options)
            if (FeatureSwitches.IntlEnabled && a.Realm.Intl != null) return new JsValue(IntlNumberFormat.CreateRecord(a.Realm, a[0], a[1]).Format(x));
            return new JsValue(x.ToString("#,##0.###", CultureInfo.InvariantCulture));
        });
        r.Method(proto, "valueOf", 0, static (in NativeArgs a) => new JsValue(ThisNumber(a)));
        r.Method(proto, "toFixed", 1, static (in NativeArgs a) =>
        {
            double x = ThisNumber(a);
            double f = Operations.ToIntegerOrInfinity(a.Realm, a[0]);
            if (f < 0 || f > 100 || double.IsInfinity(f)) throw JsErrors.RangeError(a.Realm, "toFixed() digits argument must be between 0 and 100");
            if (double.IsNaN(x)) return new JsValue("NaN");
            if (Math.Abs(x) >= 1e21) return new JsValue(NumberFormatting.ToString(x));
            return new JsValue(ExactDecimal.ToFixed(x, (int)f));
        });
        r.Method(proto, "toPrecision", 1, static (in NativeArgs a) =>
        {
            double x = ThisNumber(a);
            if (a[0].IsUndefined) return new JsValue(NumberFormatting.ToString(x));
            double p = Operations.ToIntegerOrInfinity(a.Realm, a[0]);
            if (!double.IsFinite(x)) return new JsValue(NumberFormatting.ToString(x));
            if (p < 1 || p > 100) throw JsErrors.RangeError(a.Realm, "toPrecision() argument must be between 1 and 100");
            if (x == 0) return new JsValue(p == 1 ? "0" : "0." + new string('0', (int)p - 1));
            var (digits, e) = ExactDecimal.Significant(x, (int)p);
            string sign = x < 0 ? "-" : "";
            if (e < -6 || e >= p)
            {
                string m = digits.Length > 1 ? digits[0] + "." + digits.Substring(1) : digits;
                return new JsValue(sign + m + "e" + (e >= 0 ? "+" : "-") + Math.Abs(e));
            }
            if (e >= 0)
            {
                string ip = digits.Substring(0, e + 1);
                string fp = digits.Substring(e + 1);
                return new JsValue(sign + ip + (fp.Length > 0 ? "." + fp : ""));
            }
            return new JsValue(sign + "0." + new string('0', -e - 1) + digits);
        });
        r.Method(proto, "toExponential", 1, static (in NativeArgs a) =>
        {
            double x = ThisNumber(a);
            double f = Operations.ToIntegerOrInfinity(a.Realm, a[0]);
            if (!double.IsFinite(x)) return new JsValue(NumberFormatting.ToString(x));
            if (f < 0 || f > 100) throw JsErrors.RangeError(a.Realm, "toExponential() argument must be between 0 and 100");
            string s;
            if (a[0].IsUndefined)
            {
                var shortest = NumberFormatting.ToString(Math.Abs(x));
                s = Math.Abs(x).ToString("E16", CultureInfo.InvariantCulture);
                // use the shortest representation's digit count
                var digits = shortest.Replace(".", "").TrimStart('0');
                int ePos0 = digits.IndexOf('e');
                if (ePos0 >= 0) digits = digits.Substring(0, ePos0);
                digits = digits.TrimEnd('0');
                s = Math.Abs(x).ToString("E" + Math.Max(0, digits.Length - 1), CultureInfo.InvariantCulture);
            }
            else if (x == 0) s = (f > 0 ? "0." + new string('0', (int)f) : "0") + "E+0";
            else
            {
                var (dg, ex) = ExactDecimal.Significant(x, (int)f + 1);
                s = (dg.Length > 1 ? dg[0] + "." + dg.Substring(1) : dg) + "E" + ex.ToString(CultureInfo.InvariantCulture);
            }
            int ePos = s.IndexOf('E');
            int exp = int.Parse(s.AsSpan(ePos + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            return new JsValue((x < 0 ? "-" : "") + s.Substring(0, ePos) + "e" + (exp >= 0 ? "+" : "-") + Math.Abs(exp));
        });

        // Boolean
        var bproto = new JsPrimitiveWrapper(r, r.ObjectPrototype, JsValue.False);
        r.BooleanPrototype = bproto;
        var bctor = r.Constructor("Boolean", 1, static (in NativeArgs a) =>
        {
            bool b = Operations.ToBoolean(a[0]);
            if (!a.IsConstruct) return JsValue.FromBool(b);
            var p = Operations.GetPrototypeFromConstructor(a.Realm, a.NewTarget.AsObjectUnchecked, a.Realm.BooleanPrototype);
            return JsValue.FromObject(new JsPrimitiveWrapper(a.Realm, p, JsValue.FromBool(b)));
        }, bproto);
        r.DefineGlobal("Boolean", JsValue.FromObject(bctor));
        r.Method(bproto, "toString", 0, static (in NativeArgs a) => new JsValue(ThisBool(a) ? "true" : "false"));
        r.Method(bproto, "valueOf", 0, static (in NativeArgs a) => JsValue.FromBool(ThisBool(a)));
    }

    public static void LinkParseFunctions(Realm r) { }

    private static double ThisNumber(in NativeArgs a)
    {
        if (a.This.IsNumber) return a.This.Num;
        if (a.This.Ref is JsPrimitiveWrapper w && w.Value.IsNumber) return w.Value.Num;
        throw JsErrors.TypeError(a.Realm, "Number.prototype method requires that 'this' be a Number");
    }

    private static bool ThisBool(in NativeArgs a)
    {
        if (a.This.IsBoolean) return a.This.IsTrue;
        if (a.This.Ref is JsPrimitiveWrapper w && w.Value.IsBoolean) return w.Value.IsTrue;
        throw JsErrors.TypeError(a.Realm, "Boolean.prototype method requires that 'this' be a Boolean");
    }
}

internal static class MathBuiltins
{
    [ThreadStatic] private static Random? _random;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Arg0(in NativeArgs a) { var x = a[0]; return x.IsNumber ? x.Num : Operations.ToNumber(a.Realm, x); }

    internal static readonly NativeFn AbsFn = static (in NativeArgs a) => new JsValue(Math.Abs(Arg0(a)));
    internal static readonly NativeFn CeilFn = static (in NativeArgs a) => new JsValue(Math.Ceiling(Arg0(a)));
    internal static readonly NativeFn CosFn = static (in NativeArgs a) => new JsValue(Math.Cos(Arg0(a)));
    internal static readonly NativeFn ExpFn = static (in NativeArgs a) => new JsValue(Math.Exp(Arg0(a)));
    internal static readonly NativeFn FloorFn = static (in NativeArgs a) => new JsValue(Math.Floor(Arg0(a)));
    internal static readonly NativeFn FroundFn = static (in NativeArgs a) => new JsValue((float)Arg0(a));
    internal static readonly NativeFn LogFn = static (in NativeArgs a) => new JsValue(Math.Log(Arg0(a)));
    internal static readonly NativeFn SinFn = static (in NativeArgs a) => new JsValue(Math.Sin(Arg0(a)));
    internal static readonly NativeFn SqrtFn = static (in NativeArgs a) => new JsValue(Math.Sqrt(Arg0(a)));
    internal static readonly NativeFn TruncFn = static (in NativeArgs a) => new JsValue(Math.Truncate(Arg0(a)));
    internal static readonly NativeFn RoundFn = static (in NativeArgs a) => new JsValue(Vm.JitMathRound(Arg0(a)));
    internal static readonly NativeFn Clz32Fn = static (in NativeArgs a) => new JsValue(Vm.JitMathClz32(Arg0(a)));
    internal static readonly NativeFn SignFn = static (in NativeArgs a) => new JsValue(Vm.JitMathSign(Arg0(a)));
    internal static readonly NativeFn CbrtFn = static (in NativeArgs a) => new JsValue(Math.Cbrt(Arg0(a)));
    internal static readonly NativeFn TanFn = static (in NativeArgs a) => new JsValue(Math.Tan(Arg0(a)));
    internal static readonly NativeFn Log10Fn = static (in NativeArgs a) => new JsValue(Math.Log10(Arg0(a)));
    internal static readonly NativeFn Log2Fn = static (in NativeArgs a) => new JsValue(Math.Log2(Arg0(a)));
    internal static readonly NativeFn HypotFn = static (in NativeArgs a) =>
    {
        double sum = 0;
        bool inf = false, nan = false;
        foreach (var v in a.Args)
        {
            double d = Operations.ToNumber(a.Realm, v);
            if (double.IsInfinity(d)) inf = true;
            if (double.IsNaN(d)) nan = true;
            sum += d * d;
        }
        return new JsValue(inf ? double.PositiveInfinity : nan ? double.NaN : Math.Sqrt(sum));
    };

    internal static readonly NativeFn Atan2Fn = static (in NativeArgs a) => new JsValue(Math.Atan2(Operations.ToNumber(a.Realm, a[0]), Operations.ToNumber(a.Realm, a[1])));
    internal static readonly NativeFn PowFn = static (in NativeArgs a) => new JsValue(Pow(Operations.ToNumber(a.Realm, a[0]), Operations.ToNumber(a.Realm, a[1])));
    internal static readonly NativeFn ImulFn = static (in NativeArgs a) => new JsValue(Operations.ToInt32(a.Realm, a[0]) * Operations.ToInt32(a.Realm, a[1]));
    internal static readonly NativeFn MaxFn = static (in NativeArgs a) =>
    {
        double best = double.NegativeInfinity;
        bool nan = false;
        foreach (var v in a.Args)
        {
            double d = v.IsNumber ? v.Num : Operations.ToNumber(a.Realm, v);
            if (double.IsNaN(d)) nan = true;
            else if (d > best || (d == 0 && best == 0 && !double.IsNegative(d))) best = d;
        }
        return new JsValue(nan ? double.NaN : best);
    };
    internal static readonly NativeFn MinFn = static (in NativeArgs a) =>
    {
        double best = double.PositiveInfinity;
        bool nan = false;
        foreach (var v in a.Args)
        {
            double d = v.IsNumber ? v.Num : Operations.ToNumber(a.Realm, v);
            if (double.IsNaN(d)) nan = true;
            else if (d < best || (d == 0 && best == 0 && double.IsNegative(d))) best = d;
        }
        return new JsValue(nan ? double.NaN : best);
    };

    public static double Pow(double a, double b)
    {
        if (double.IsNaN(b)) return double.NaN;
        if (b == 0) return 1;
        if (b == 2) return a * a;
        if ((a == 1 || a == -1) && double.IsInfinity(b)) return double.NaN;
        return Math.Pow(a, b);
    }

    internal static readonly NativeFn IsIntegerFn = static (in NativeArgs a) => JsValue.FromBool(a[0].IsNumber && double.IsFinite(a[0].Num) && Math.Truncate(a[0].Num) == a[0].Num);
    internal static readonly NativeFn IsSafeIntegerFn = static (in NativeArgs a) => JsValue.FromBool(a[0].IsNumber && double.IsFinite(a[0].Num) && Math.Truncate(a[0].Num) == a[0].Num && Math.Abs(a[0].Num) <= 9007199254740991.0);
    internal static readonly NativeFn IsFiniteFn = static (in NativeArgs a) => JsValue.FromBool(a[0].IsNumber && double.IsFinite(a[0].Num));
    internal static readonly NativeFn IsNaNFn = static (in NativeArgs a) => JsValue.FromBool(a[0].IsNumber && double.IsNaN(a[0].Num));

    public static void Setup(Realm r)
    {
        var m = new JsObject(r, r.ObjectPrototype);
        r.DefineGlobal("Math", JsValue.FromObject(m));
        m.AddOwnProperty(JsSymbol.ToStringTag, new JsValue("Math"), PropFlags.Configurable);
        m.AddOwnProperty("E", new JsValue(Math.E), PropFlags.None);
        m.AddOwnProperty("LN10", new JsValue(Math.Log(10)), PropFlags.None);
        m.AddOwnProperty("LN2", new JsValue(Math.Log(2)), PropFlags.None);
        m.AddOwnProperty("LOG10E", new JsValue(Math.Log10(Math.E)), PropFlags.None);
        m.AddOwnProperty("LOG2E", new JsValue(Math.Log2(Math.E)), PropFlags.None);
        m.AddOwnProperty("PI", new JsValue(Math.PI), PropFlags.None);
        m.AddOwnProperty("SQRT1_2", new JsValue(Math.Sqrt(0.5)), PropFlags.None);
        m.AddOwnProperty("SQRT2", new JsValue(Math.Sqrt(2)), PropFlags.None);

        r.Method(m, "abs", 1, AbsFn);
        r.Method(m, "acos", 1, static (in NativeArgs a) => new JsValue(Math.Acos(Arg0(a))));
        r.Method(m, "acosh", 1, static (in NativeArgs a) => new JsValue(Math.Acosh(Arg0(a))));
        r.Method(m, "asin", 1, static (in NativeArgs a) => new JsValue(Math.Asin(Arg0(a))));
        r.Method(m, "asinh", 1, static (in NativeArgs a) => new JsValue(Math.Asinh(Arg0(a))));
        r.Method(m, "atan", 1, static (in NativeArgs a) => new JsValue(Math.Atan(Arg0(a))));
        r.Method(m, "atanh", 1, static (in NativeArgs a) => new JsValue(Math.Atanh(Arg0(a))));
        r.Method(m, "cbrt", 1, CbrtFn);
        r.Method(m, "ceil", 1, CeilFn);
        r.Method(m, "cos", 1, CosFn);
        r.Method(m, "cosh", 1, static (in NativeArgs a) => new JsValue(Math.Cosh(Arg0(a))));
        r.Method(m, "exp", 1, ExpFn);
        r.Method(m, "expm1", 1, static (in NativeArgs a) => { double x = Arg0(a); return new JsValue(x == 0 ? x : Math.Abs(x) < 1e-5 ? x + x * x / 2 + x * x * x / 6 : Math.Exp(x) - 1); });
        r.Method(m, "floor", 1, FloorFn);
        r.Method(m, "fround", 1, FroundFn);
        r.Method(m, "log", 1, LogFn);
        r.Method(m, "log1p", 1, static (in NativeArgs a) => { double x = Arg0(a); return new JsValue(Math.Abs(x) < 1e-5 ? x - x * x / 2 + x * x * x / 3 : Math.Log(1 + x)); });
        r.Method(m, "log10", 1, Log10Fn);
        r.Method(m, "log2", 1, Log2Fn);
        r.Method(m, "sign", 1, SignFn);
        r.Method(m, "sin", 1, SinFn);
        r.Method(m, "sinh", 1, static (in NativeArgs a) => new JsValue(Math.Sinh(Arg0(a))));
        r.Method(m, "sqrt", 1, SqrtFn);
        r.Method(m, "tan", 1, TanFn);
        r.Method(m, "tanh", 1, static (in NativeArgs a) => new JsValue(Math.Tanh(Arg0(a))));
        r.Method(m, "trunc", 1, TruncFn);
        r.Method(m, "round", 1, RoundFn);
        r.Method(m, "clz32", 1, Clz32Fn);
        r.Method(m, "atan2", 2, Atan2Fn);
        r.Method(m, "pow", 2, PowFn);
        r.Method(m, "imul", 2, ImulFn);
        r.Method(m, "max", 2, MaxFn);
        r.Method(m, "min", 2, MinFn);
        Es2025Builtins.InstallMath(r, m);
        r.Method(m, "hypot", 2, HypotFn);
        r.Method(m, "random", 0, static (in NativeArgs a) => new JsValue((_random ??= new Random()).NextDouble()));
    }
}
