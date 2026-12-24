using System;
using System.Globalization;
using System.Text;

namespace Jaunt.Runtime;

internal static class StringBuiltins
{
    private static string TryNormalizeNfc(string s)
    {
        try { return s.IsNormalized(NormalizationForm.FormC) ? s : s.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return s; }   // lone surrogates
    }

    internal static readonly NativeFn CharCodeAtFn = static (in NativeArgs a) =>
    {
        var s = Str(a);
        var pv = a[0];
        double p = pv.IsNumber && pv.Num == (int)pv.Num ? pv.Num : Operations.ToIntegerOrInfinity(a.Realm, pv);
        return p < 0 || p >= s.Length ? JsValue.NaN : new JsValue((double)s[(int)p]);
    };

    internal static readonly NativeFn FromCharCodeFn = static (in NativeArgs a) =>
    {
        if (a.Length == 1) return new JsValue(a.Realm.CharString((char)Operations.ToUint32(a.Realm, a[0])));
        var sb = new StringBuilder(a.Length);
        foreach (var v in a.Args) sb.Append((char)(ushort)Operations.ToUint32(a.Realm, v));
        return new JsValue(sb.ToString());
    };

    internal static readonly NativeFn CharAtFn = static (in NativeArgs a) =>
    {
        var s = Str(a);
        double p = Operations.ToIntegerOrInfinity(a.Realm, a[0]);
        return p < 0 || p >= s.Length ? JsValue.EmptyString : new JsValue(a.Realm.CharString(s[(int)p]));
    };

    internal static readonly NativeFn CodePointAtFn = static (in NativeArgs a) =>
    {
        var s = Str(a);
        double p = Operations.ToIntegerOrInfinity(a.Realm, a[0]);
        if (p < 0 || p >= s.Length) return JsValue.Undefined;
        int i = (int)p;
        if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) return new JsValue(char.ConvertToUtf32(s[i], s[i + 1]));
        return new JsValue((double)s[i]);
    };

    public static void Setup(Realm r)
    {
        var proto = new JsStringObject(r, "", r.ObjectPrototype);
        r.StringPrototype = proto;
        var ctor = r.Constructor("String", 1, static (in NativeArgs a) =>
        {
            var realm = a.Realm;
            string s;
            if (a.Length == 0) s = "";
            else if (!a.IsConstruct && a[0].IsSymbol) s = ((JsSymbol)a[0].Ref!).ToString();
            else s = Operations.ToString(realm, a[0]);
            if (!a.IsConstruct) return new JsValue(s);
            var p = Operations.GetPrototypeFromConstructor(realm, a.NewTarget.AsObjectUnchecked, realm.StringPrototype);
            return JsValue.FromObject(new JsStringObject(realm, s, p));
        }, proto);
        r.DefineGlobal("String", JsValue.FromObject(ctor));
        r.Method(ctor, "fromCharCode", 1, FromCharCodeFn);
        r.Method(ctor, "fromCodePoint", 1, static (in NativeArgs a) =>
        {
            var sb = new StringBuilder(a.Length);
            foreach (var v in a.Args)
            {
                double d = Operations.ToNumber(a.Realm, v);
                if (d != Math.Floor(d) || d < 0 || d > 0x10FFFF) throw JsErrors.RangeError(a.Realm, $"Invalid code point {Operations.ToString(a.Realm, v)}");
                sb.Append(CharExtensions.ConvertFromUtf32IfValid((int)d));
            }
            return new JsValue(sb.ToString());
        });
        r.Method(ctor, "raw", 1, static (in NativeArgs a) =>
        {
            var realm = a.Realm;
            var cooked = Operations.ToObject(realm, a[0]);
            var raw = Operations.ToObject(realm, cooked.Get("raw"));
            long len = Operations.LengthOfArrayLike(realm, raw);
            var sb = new StringBuilder();
            for (long i = 0; i < len; i++)
            {
                sb.Append(Operations.ToString(realm, raw.GetIndex((uint)i, JsValue.FromObject(raw))));
                if (i + 1 < len && i + 1 < a.Length) sb.Append(Operations.ToString(realm, a[(int)i + 1]));
            }
            return new JsValue(sb.ToString());
        });

        r.Method(proto, "toString", 0, static (in NativeArgs a) => new JsValue(ThisString(a, "toString")));
        r.Method(proto, "valueOf", 0, static (in NativeArgs a) => new JsValue(ThisString(a, "valueOf")));
        r.Method(proto, "charAt", 1, CharAtFn);
        r.Method(proto, "charCodeAt", 1, CharCodeAtFn);
        r.Method(proto, "codePointAt", 1, CodePointAtFn);
        r.Method(proto, "at", 1, static (in NativeArgs a) =>
        {
            var s = Str(a);
            double rel = Operations.ToIntegerOrInfinity(a.Realm, a[0]);
            double k = rel >= 0 ? rel : s.Length + rel;
            return k < 0 || k >= s.Length ? JsValue.Undefined : new JsValue(a.Realm.CharString(s[(int)k]));
        });
        r.Method(proto, "indexOf", 1, static (in NativeArgs a) =>
        {
            var s = Str(a);
            var search = Operations.ToString(a.Realm, a[0]);
            double pos = Math.Min(Math.Max(Operations.ToIntegerOrInfinity(a.Realm, a[1]), 0), s.Length);
            return new JsValue(s.IndexOf(search, (int)pos, StringComparison.Ordinal));
        });
        r.Method(proto, "lastIndexOf", 1, static (in NativeArgs a) =>
        {
            var s = Str(a);
            var search = Operations.ToString(a.Realm, a[0]);
            double n = Operations.ToNumber(a.Realm, a[1]);
            double pos = double.IsNaN(n) ? double.PositiveInfinity : Math.Truncate(n);
            int start = (int)Math.Min(Math.Max(pos, 0), s.Length);
            for (int i = Math.Min(start, s.Length - search.Length); i >= 0; i--)
                if (string.CompareOrdinal(s, i, search, 0, search.Length) == 0) return new JsValue(i);
            return new JsValue(-1);
        });
        r.Method(proto, "includes", 1, static (in NativeArgs a) =>
        {
            var s = Str(a);
            if (IsRegExp(a.Realm, a[0])) throw JsErrors.TypeError(a.Realm, "First argument to String.prototype.includes must not be a regular expression");
            var search = Operations.ToString(a.Realm, a[0]);
            double pos = Math.Min(Math.Max(Operations.ToIntegerOrInfinity(a.Realm, a[1]), 0), s.Length);
            return JsValue.FromBool(s.IndexOf(search, (int)pos, StringComparison.Ordinal) >= 0);
        });
        r.Method(proto, "startsWith", 1, static (in NativeArgs a) =>
        {
            var s = Str(a);
            if (IsRegExp(a.Realm, a[0])) throw JsErrors.TypeError(a.Realm, "First argument to String.prototype.startsWith must not be a regular expression");
            var search = Operations.ToString(a.Realm, a[0]);
            int pos = (int)Math.Min(Math.Max(Operations.ToIntegerOrInfinity(a.Realm, a[1]), 0), s.Length);
            return JsValue.FromBool(pos + search.Length <= s.Length && string.CompareOrdinal(s, pos, search, 0, search.Length) == 0);
        });
        r.Method(proto, "endsWith", 1, static (in NativeArgs a) =>
        {
            var s = Str(a);
            if (IsRegExp(a.Realm, a[0])) throw JsErrors.TypeError(a.Realm, "First argument to String.prototype.endsWith must not be a regular expression");
            var search = Operations.ToString(a.Realm, a[0]);
            int end = a[1].IsUndefined ? s.Length : (int)Math.Min(Math.Max(Operations.ToIntegerOrInfinity(a.Realm, a[1]), 0), s.Length);
            int start = end - search.Length;
            return JsValue.FromBool(start >= 0 && string.CompareOrdinal(s, start, search, 0, search.Length) == 0);
        });
        r.Method(proto, "slice", 2, static (in NativeArgs a) =>
        {
            var s = Str(a);
            long from = Operations.RelativeIndex(a.Realm, a[0], s.Length, 0);
            long to = Operations.RelativeIndex(a.Realm, a[1], s.Length, s.Length);
            return from >= to ? JsValue.EmptyString : new JsValue(Sub(a.Realm, s, (int)from, (int)(to - from)));
        });
        r.Method(proto, "substring", 2, static (in NativeArgs a) =>
        {
            var s = Str(a);
            double start = Math.Min(Math.Max(Operations.ToIntegerOrInfinity(a.Realm, a[0]), 0), s.Length);
            double end = a[1].IsUndefined ? s.Length : Math.Min(Math.Max(Operations.ToIntegerOrInfinity(a.Realm, a[1]), 0), s.Length);
            int from = (int)Math.Min(start, end), to = (int)Math.Max(start, end);
            return new JsValue(Sub(a.Realm, s, from, to - from));
        });
        r.Method(proto, "substr", 2, static (in NativeArgs a) =>
        {
            var s = Str(a);
            long start = Operations.RelativeIndex(a.Realm, a[0], s.Length, 0);
            double len = a[1].IsUndefined ? s.Length : Operations.ToIntegerOrInfinity(a.Realm, a[1]);
            long end = (long)Math.Min(start + Math.Max(len, 0), s.Length);
            return start >= end ? JsValue.EmptyString : new JsValue(Sub(a.Realm, s, (int)start, (int)(end - start)));
        });
        r.Method(proto, "toUpperCase", 0, static (in NativeArgs a) => new JsValue(a.Realm.Charged(CaseMapping.ToUpper(Str(a)))));
        r.Method(proto, "toLowerCase", 0, static (in NativeArgs a) => new JsValue(a.Realm.Charged(CaseMapping.ToLower(Str(a)))));
        r.Method(proto, "toLocaleUpperCase", 0, static (in NativeArgs a) =>
        {
            var s = Str(a);
            return new JsValue(a.Realm.Charged(!FeatureSwitches.IntlEnabled || a.Realm.Intl == null ? CaseMapping.ToUpper(s) : IntlCollator.TransformCase(a.Realm, s, a[0], upper: true)));
        });
        r.Method(proto, "toLocaleLowerCase", 0, static (in NativeArgs a) =>
        {
            var s = Str(a);
            return new JsValue(a.Realm.Charged(!FeatureSwitches.IntlEnabled || a.Realm.Intl == null ? CaseMapping.ToLower(s) : IntlCollator.TransformCase(a.Realm, s, a[0], upper: false)));
        });
        r.Method(proto, "trim", 0, static (in NativeArgs a) => new JsValue(NumberFormatting.TrimJs(Str(a))));
        r.Method(proto, "trimStart", 0, static (in NativeArgs a) => new JsValue(NumberFormatting.TrimStartJs(Str(a))));
        r.Method(proto, "trimEnd", 0, static (in NativeArgs a) => new JsValue(NumberFormatting.TrimEndJs(Str(a))));
        proto.DefineHidden("trimLeft", proto.Get("trimStart"));
        proto.DefineHidden("trimRight", proto.Get("trimEnd"));
        r.Method(proto, "padStart", 1, static (in NativeArgs a) => new JsValue(Pad(a, start: true)));
        r.Method(proto, "padEnd", 1, static (in NativeArgs a) => new JsValue(Pad(a, start: false)));
        r.Method(proto, "repeat", 1, static (in NativeArgs a) =>
        {
            var s = Str(a);
            double n = Operations.ToIntegerOrInfinity(a.Realm, a[0]);
            if (n < 0 || double.IsInfinity(n)) throw JsErrors.RangeError(a.Realm, "Invalid count value: " + NumberFormatting.ToString(n));
            if (s.Length == 0 || n == 0) return JsValue.EmptyString;
            if (s.Length * n > a.Realm.MaxStringLength) throw JsErrors.RangeError(a.Realm, "Invalid string length");
            a.Realm.ChargeOutput((long)(s.Length * n));
            return new JsValue(string.Create((int)(s.Length * n), s, static (dest, unit) =>
            {
                if (unit.Length == 1) { dest.Fill(unit[0]); return; }
                unit.AsSpan().CopyTo(dest);
                // doubling copy of what is already written
                for (int done = unit.Length; done < dest.Length; done *= 2)
                    dest.Slice(0, Math.Min(done, dest.Length - done)).CopyTo(dest.Slice(done));
            }));
        });
        r.Method(proto, "concat", 1, static (in NativeArgs a) =>
        {
            var first = Str(a);
            int n = a.Args.Length;
            if (n == 0) return new JsValue(first);
            if (n == 1)
            {
                var second = Operations.ToString(a.Realm, a.Args[0]);
                long len = (long)first.Length + second.Length;
                if (len > a.Realm.MaxStringLength) throw JsErrors.RangeError(a.Realm, "Invalid string length");
                a.Realm.ChargeOutput(len);   // charged before allocating
                return new JsValue(string.Concat(first, second));
            }
            var parts = new string[n + 1];
            parts[0] = first;
            long total = first.Length;
            for (int i = 0; i < n; i++) { parts[i + 1] = Operations.ToString(a.Realm, a.Args[i]); total += parts[i + 1].Length; }
            if (total > a.Realm.MaxStringLength) throw JsErrors.RangeError(a.Realm, "Invalid string length");
            a.Realm.ChargeOutput(total);   // charged before allocating
            return new JsValue(string.Concat(parts));
        });
        r.Method(proto, "split", 2, static (in NativeArgs a) =>
        {
            var realm = a.Realm;
            if (!a.This.IsNullOrUndefined && a[0].IsObject)
            {
                var splitter = a[0].AsObjectUnchecked.Get(JsSymbol.Split);
                if (!splitter.IsNullOrUndefined) return realm.Vm.Call(splitter, a[0], new[] { a.This, a[1] });
            }
            var s = Str(a);
            uint lim = a[1].IsUndefined ? uint.MaxValue : Operations.ToUint32(realm, a[1]);
            var sep = Operations.ToString(realm, a[0]);   // before the limit check (observable)
            if (lim == 0) return JsValue.FromObject(realm.NewArray());
            if (a[0].IsUndefined)
            {
                var single = JsArray.TakingItems(realm, new[] { new JsValue(s) });
                return JsValue.FromObject(single);
            }
            if (sep.Length == 0)
            {
                int n = (int)Math.Min((uint)s.Length, lim);
                if (n == 0) return JsValue.FromObject(realm.NewArray());
                if (n > realm.MaxArrayLength) throw JsErrors.RangeError(realm, "Invalid array length");
                realm.Vm.Tick(n);
                var items = new JsValue[n];
                for (int i = 0; i < n; i++) items[i] = new JsValue(realm.CharString(s[i]));
                return JsValue.FromObject(JsArray.TakingItems(realm, items));
            }
            if (sep.Length == 1)
            {
                char ch = sep[0];
                var span = s.AsSpan();
                int count = span.Count(ch);
                long total = Math.Min((long)count + 1, lim);
                if (total > realm.MaxArrayLength) throw JsErrors.RangeError(realm, "Invalid array length");
                int n = (int)total;
                if (n > 1) realm.Vm.Tick(n - 1);
                var items = new JsValue[n];
                int pos = 0;
                for (int i = 0; i < n; i++)
                {
                    int idx = i + 1 < n || count >= n ? span.Slice(pos).IndexOf(ch) : -1;
                    if (idx < 0)
                    {
                        int rem = s.Length - pos;
                        items[i] = new JsValue(rem == 0 ? "" : rem == 1 ? realm.CharString(s[pos]) : pos == 0 ? s : s.Substring(pos));
                        break;
                    }
                    items[i] = new JsValue(idx == 0 ? "" : idx == 1 ? realm.CharString(s[pos]) : s.Substring(pos, idx));
                    pos += idx + 1;
                }
                return JsValue.FromObject(JsArray.TakingItems(realm, items));
            }
            var res = realm.NewArray();
            int cur = 0;
            while (res.Length < lim)
            {
                int idx = s.IndexOf(sep, cur, StringComparison.Ordinal);
                if (idx < 0) { res.PushDenseChecked(new JsValue(cur == 0 ? s : s.Substring(cur))); break; }
                res.PushDenseChecked(new JsValue(idx == cur ? "" : s.Substring(cur, idx - cur)));
                cur = idx + sep.Length;
                realm.Vm.Tick();
            }
            return JsValue.FromObject(res);
        });
        r.Method(proto, "replace", 2, static (in NativeArgs a) => Replace(a, all: false));
        r.Method(proto, "replaceAll", 2, static (in NativeArgs a) => Replace(a, all: true));
        r.Method(proto, "match", 1, static (in NativeArgs a) => DelegateRegExp(a, JsSymbol.Match, "match", flags: null));
        r.Method(proto, "matchAll", 1, static (in NativeArgs a) =>
        {
            if (a[0].IsObject && RegExpBuiltins.IsRegExpObject(a[0]))
            {
                var flags = Operations.ToString(a.Realm, a[0].AsObjectUnchecked.Get("flags"));
                if (!flags.Contains('g')) throw JsErrors.TypeError(a.Realm, "String.prototype.matchAll called with a non-global RegExp argument");
            }
            return DelegateRegExp(a, JsSymbol.MatchAll, "matchAll", flags: "g");
        });
        r.Method(proto, "search", 1, static (in NativeArgs a) => DelegateRegExp(a, JsSymbol.Search, "search", flags: null));
        r.Method(proto, "localeCompare", 1, static (in NativeArgs a) =>
        {
            var s = Str(a);
            var t = Operations.ToString(a.Realm, a[0]);
            if (FeatureSwitches.IntlEnabled && a.Realm.Intl != null) return new JsValue(IntlCollator.LocaleCompare(a.Realm, s, t, a[1], a[2]));
            // canonically equivalent strings must compare equal (§22.1.3.12): compare NFC forms
            s = TryNormalizeNfc(s);
            t = TryNormalizeNfc(t);
            if (string.Equals(s, t, StringComparison.Ordinal)) return new JsValue(0);
            return new JsValue(Math.Sign(string.Compare(s, t, CultureInfo.InvariantCulture, CompareOptions.None)));
        });
        r.Method(proto, "normalize", 0, static (in NativeArgs a) =>
        {
            var s = Str(a);
            var f = a[0].IsUndefined ? "NFC" : Operations.ToString(a.Realm, a[0]);
            var form = f switch
            {
                "NFC" => NormalizationForm.FormC,
                "NFD" => NormalizationForm.FormD,
                "NFKC" => NormalizationForm.FormKC,
                "NFKD" => NormalizationForm.FormKD,
                _ => throw JsErrors.RangeError(a.Realm, "The normalization form should be one of NFC, NFD, NFKC, NFKD."),
            };
            try { return new JsValue(a.Realm.Charged(s.Normalize(form))); }
            catch (ArgumentException) { return new JsValue(s); }
        });
        r.Method(proto, "isWellFormed", 0, static (in NativeArgs a) =>
        {
            var s = Str(a);
            for (int i = 0; i < s.Length; i++)
            {
                if (char.IsHighSurrogate(s[i])) { if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { i++; continue; } return JsValue.False; }
                if (char.IsLowSurrogate(s[i])) return JsValue.False;
            }
            return JsValue.True;
        });
        Es2025Builtins.InstallString(r, proto);
        // Annex B HTML methods (registered lazily so realms that never touch them allocate nothing)
        r.Method(proto, "anchor", 1, static (in NativeArgs a) => HtmlWrap(a, "a", "name"));
        r.Method(proto, "big", 0, static (in NativeArgs a) => HtmlWrap(a, "big", ""));
        r.Method(proto, "blink", 0, static (in NativeArgs a) => HtmlWrap(a, "blink", ""));
        r.Method(proto, "bold", 0, static (in NativeArgs a) => HtmlWrap(a, "b", ""));
        r.Method(proto, "fixed", 0, static (in NativeArgs a) => HtmlWrap(a, "tt", ""));
        r.Method(proto, "fontcolor", 1, static (in NativeArgs a) => HtmlWrap(a, "font", "color"));
        r.Method(proto, "fontsize", 1, static (in NativeArgs a) => HtmlWrap(a, "font", "size"));
        r.Method(proto, "italics", 0, static (in NativeArgs a) => HtmlWrap(a, "i", ""));
        r.Method(proto, "link", 1, static (in NativeArgs a) => HtmlWrap(a, "a", "href"));
        r.Method(proto, "small", 0, static (in NativeArgs a) => HtmlWrap(a, "small", ""));
        r.Method(proto, "strike", 0, static (in NativeArgs a) => HtmlWrap(a, "strike", ""));
        r.Method(proto, "sub", 0, static (in NativeArgs a) => HtmlWrap(a, "sub", ""));
        r.Method(proto, "sup", 0, static (in NativeArgs a) => HtmlWrap(a, "sup", ""));
        r.StringProtoIterator = r.Method(proto, JsSymbol.Iterator, "[Symbol.iterator]", 0, static (in NativeArgs a) => JsValue.FromObject(new JsStringIterator(a.Realm, Str(a))));
    }

    private static JsValue HtmlWrap(in NativeArgs a, string tag, string attr)
    {
        var s = Str(a);
        var sb = new StringBuilder("<").Append(tag);
        if (attr.Length > 0)
            sb.Append(' ').Append(attr).Append("=\"").Append(Operations.ToString(a.Realm, a[0]).Replace("\"", "&quot;")).Append('"');
        sb.Append('>').Append(s).Append("</").Append(tag).Append('>');
        return new JsValue(sb.ToString());
    }

    private static string ThisString(in NativeArgs a, string method)
    {
        if (a.This.IsString) return a.This.AsStringUnchecked;
        if (a.This.Ref is JsStringObject so) return so.Value;
        throw JsErrors.TypeError(a.Realm, $"String.prototype.{method} requires that 'this' be a String");
    }

    private static string Str(in NativeArgs a)
    {
        var t = a.This;
        if (t.IsString) return t.AsStringUnchecked;
        if (t.IsNullOrUndefined) throw JsErrors.TypeError(a.Realm, "String.prototype method called on null or undefined");
        return Operations.ToString(a.Realm, t);
    }

    private static string Sub(Realm realm, string s, int start, int len)
    {
        if (len == 1) return realm.CharString(s[start]);
        if (start == 0 && len == s.Length) return s;
        return s.Substring(start, len);
    }

    private static bool IsRegExp(Realm realm, in JsValue v)
    {
        if (v.IsNotObject) return false;
        var m = v.AsObjectUnchecked.Get(JsSymbol.Match);
        if (!m.IsUndefined) return Operations.ToBoolean(m);
        return v.Ref is JsRegExp;
    }

    private static string Pad(in NativeArgs a, bool start)
    {
        var s = Str(a);
        double max = Operations.ToLength(a.Realm, a[0]);
        if (max <= s.Length) return s;
        string filler = a[1].IsUndefined ? " " : Operations.ToString(a.Realm, a[1]);
        if (filler.Length == 0) return s;
        if (max > a.Realm.MaxStringLength) throw JsErrors.RangeError(a.Realm, "Invalid string length");
        a.Realm.ChargeOutput((long)max);   // charged before allocating
        return string.Create((int)max, (s, filler, start), static (dest, st) =>
        {
            var (str, fill, atStart) = st;
            str.AsSpan().CopyTo(atStart ? dest.Slice(dest.Length - str.Length) : dest);
            var gap = atStart ? dest.Slice(0, dest.Length - str.Length) : dest.Slice(str.Length);
            if (fill.Length == 1) { gap.Fill(fill[0]); return; }
            while (gap.Length > 0)
            {
                int n = Math.Min(gap.Length, fill.Length);
                fill.AsSpan(0, n).CopyTo(gap);
                gap = gap.Slice(n);
            }
        });
    }

    private static JsValue DelegateRegExp(in NativeArgs a, JsSymbol sym, string name, string? flags)
    {
        var realm = a.Realm;
        if (a.This.IsNullOrUndefined) throw JsErrors.TypeError(realm, $"String.prototype.{name} called on null or undefined");
        var rx = a[0];
        if (rx.IsObject)
        {
            var m = Operations.GetV(realm, rx, sym);
            if (!m.IsNullOrUndefined) return realm.Vm.Call(m, rx, new ReadOnlySpan<JsValue>(in a.This));
        }
        var s = Operations.ToString(realm, a.This);
        var re = RegExpBuiltins.Create(realm, rx.IsUndefined ? "" : Operations.ToString(realm, rx), flags ?? "");
        var method = re.Get(sym);
        var sv = new JsValue(s);
        return realm.Vm.Call(method, JsValue.FromObject(re), new ReadOnlySpan<JsValue>(in sv));
    }

    private static JsValue Replace(in NativeArgs a, bool all)
    {
        var realm = a.Realm;
        if (a.This.IsNullOrUndefined) throw JsErrors.TypeError(realm, "String.prototype.replace called on null or undefined");
        var searchValue = a[0];
        var replaceValue = a[1];
        if (searchValue.IsObject)
        {
            if (all && RegExpBuiltins.IsRegExpObject(searchValue))
            {
                var flags = Operations.ToString(realm, searchValue.AsObjectUnchecked.Get("flags"));
                if (!flags.Contains('g')) throw JsErrors.TypeError(realm, "replaceAll must be called with a global RegExp");
            }
            var replacer = Operations.GetV(realm, searchValue, JsSymbol.Replace);
            if (!replacer.IsNullOrUndefined) return realm.Vm.Call(replacer, searchValue, new[] { a.This, replaceValue });
        }
        var s = Operations.ToString(realm, a.This);
        var search = Operations.ToString(realm, searchValue);
        bool functional = replaceValue.IsFunction;
        string replaceStr = functional ? "" : Operations.ToString(realm, replaceValue);
        int advance = Math.Max(1, search.Length);
        int p = s.IndexOf(search, 0, StringComparison.Ordinal);
        if (p < 0) return new JsValue(s);
        var positions = System.Buffers.ArrayPool<int>.Shared.Rent(all ? 64 : 1);
        int count = 0;
        while (p >= 0)
        {
            if (count == positions.Length)
            {
                var grown = System.Buffers.ArrayPool<int>.Shared.Rent(count * 2);
                Array.Copy(positions, grown, count);
                System.Buffers.ArrayPool<int>.Shared.Return(positions);
                positions = grown;
            }
            positions[count++] = p;
            if (!all) break;
            p = p + advance > s.Length ? -1 : s.IndexOf(search, p + advance, StringComparison.Ordinal);
            realm.Vm.Tick();
        }
        string result = !functional && !replaceStr.Contains('$')
            ? ReplaceLiteral(realm, s, search, replaceStr, positions, count)
            : ReplaceEach(realm, s, search, replaceValue, functional, replaceStr, positions, count);
        System.Buffers.ArrayPool<int>.Shared.Return(positions);   // lost to the GC if a callback or limit throws: harmless
        return new JsValue(result);
    }

    /// <summary>A replacement text with no <c>$</c> is inserted as it is, so the result size is known before any copy.</summary>
    private static string ReplaceLiteral(Realm realm, string s, string search, string rep, int[] positions, int count)
    {
        int last = positions[count - 1];
        // everything up to the last replacement; the tail after it is copied unchecked as in ReplaceEach
        long upToLast = last + (count - 1L) * (rep.Length - search.Length) + rep.Length;
        realm.ChargeOutput(upToLast);
        if (upToLast > realm.MaxStringLength) throw JsErrors.RangeError(realm, "Invalid string length");
        long total = upToLast + (s.Length - (long)last - search.Length);
        if (total > int.MaxValue) throw JsErrors.RangeError(realm, "Invalid string length");
        return string.Create((int)total, (s, search.Length, rep, positions, count), static (dest, st) =>
        {
            var (src, searchLen, text, pos, n) = st;
            int from = 0, to = 0;
            for (int i = 0; i < n; i++)
            {
                int run = pos[i] - from;
                src.AsSpan(from, run).CopyTo(dest.Slice(to));
                to += run;
                text.AsSpan().CopyTo(dest.Slice(to));
                to += text.Length;
                from = pos[i] + searchLen;
            }
            src.AsSpan(from).CopyTo(dest.Slice(to));
        });
    }

    private static string ReplaceEach(Realm realm, string s, string search, in JsValue replaceValue, bool functional, string replaceStr, int[] positions, int count)
    {
        var sb = new StringBuilder();
        int end = 0;
        for (int i = 0; i < count; i++)
        {
            int idx = positions[i];
            sb.Append(s, end, idx - end);
            string rep = functional
                ? Operations.ToString(realm, realm.Vm.Call(replaceValue, JsValue.Undefined, new[] { new JsValue(search), new JsValue(idx), new JsValue(s) }))
                : RegExpBuiltins.GetSubstitution(search, s, idx, Array.Empty<JsValue>(), JsValue.Undefined, replaceStr, realm);
            sb.Append(rep);
            realm.ChargeOutput(idx - end + rep.Length);
            end = idx + search.Length;
            if (sb.Length > realm.MaxStringLength) throw JsErrors.RangeError(realm, "Invalid string length");
        }
        if (end < s.Length) sb.Append(s, end, s.Length - end);
        return sb.ToString();
    }
}

internal static class CharExtensions
{
    public static string ConvertFromUtf32IfValid(int cp) => cp is >= 0xD800 and <= 0xDFFF ? ((char)cp).ToString() : char.ConvertFromUtf32(cp);
}
