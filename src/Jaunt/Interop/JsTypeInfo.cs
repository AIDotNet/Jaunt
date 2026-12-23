using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Jaunt.Runtime;

namespace Jaunt;

/// <summary>
/// Conversion context for DTO mapping. Enforces the data-only contract (own data properties only; accessors,
/// proxies, functions and promises are rejected), node/depth/output budgets and member paths for errors.
/// </summary>
public sealed class JsConversionContext
{
    private struct PathSegment
    {
        public string? Name;
        public int Index;
    }

    internal readonly Realm Realm;
    private readonly long _maxNodes;
    private long _nodes;
    private PathSegment[]? _path;
    private int _depth;
    private const int MaxDepth = 256;

    // Active shape-slot cache state for re-entrant O(1) DTO reads
    internal ShapeReadCache? ActiveReadCache;
    internal int ActiveReadCursor;
    internal List<(string Name, int Slot)>? RecordingRead;
    internal Shape? RecordingShape;

    internal JsConversionContext(Realm realm, long maxNodes)
    {
        Realm = realm;
        _maxNodes = maxNodes;
    }

    internal string Path
    {
        get
        {
            var sb = new StringBuilder("$");
            var p = _path;
            if (p != null)
            {
                for (int i = 0; i < _depth; i++)
                {
                    if (p[i].Name is { } name) sb.Append('.').Append(name);
                    else sb.Append('[').Append(p[i].Index).Append(']');
                }
            }
            return sb.ToString();
        }
    }

    /// <summary>Fails the conversion at the current member path.</summary>
    public JsConversionException Fail(string message) => new(Path, message);

    /// <summary>Approximate size charged per value created or read (strings add 2 bytes per UTF-16 unit).</summary>
    internal const int ValueBytes = 16;

    /// <summary>
    /// Charges <paramref name="bytes"/> against the conversion's output budget (<c>MaxOutputBytes</c>: approximate bytes,
    /// <see cref="ValueBytes"/> per value plus string payloads), and VM work.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Count(long bytes = ValueBytes)
    {
        long before = _nodes;
        long after = before + bytes;
        _nodes = after;
        if (after > _maxNodes || after < before)
            ThrowBudgetExceeded(after);
        if ((before >> 12) != (after >> 12))
            Realm.Vm.Tick((int)Math.Min(int.MaxValue, Math.Max(1, (after - before) >> 12)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowBudgetExceeded(long used) =>
        throw new JsTerminationException(TerminationKind.OutputBytes, $"Conversion exceeded its output budget of {_maxNodes} bytes.", used, _maxNodes);

    /// <summary>Charges one primitive value written to JS (strings are charged with their payload by <see cref="String"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CountValue() => Count();

    /// <summary>Charges a string read from or written to JS.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CountString(int length) => Count(ValueBytes + 2L * length);

    /// <summary>A context for host-function argument/result conversion: the active execution's output budget.</summary>
    internal static JsConversionContext ForHost(Realm realm)
        => new(realm, realm.Engine?.CurrentRoot?.MaxOutputBytes ?? realm.Engine?.Options.Limits.MaxOutputBytes ?? JsEngineOptions.Default.Limits.MaxOutputBytes);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void PushProperty(string name)
    {
        int d = _depth;
        if (d >= MaxDepth) throw Fail("Maximum conversion depth exceeded");
        var p = _path;
        if (p == null || d >= p.Length) p = GrowPath(d);
        p[d].Name = name;
        _depth = d + 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void PushIndex(int index)
    {
        int d = _depth;
        if (d >= MaxDepth) throw Fail("Maximum conversion depth exceeded");
        var p = _path;
        if (p == null || d >= p.Length) p = GrowPath(d);
        p[d].Name = null;
        p[d].Index = index;
        _depth = d + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private PathSegment[] GrowPath(int needed)
    {
        var p = _path;
        int newLen = p == null ? 16 : Math.Min(MaxDepth, Math.Max(p.Length * 2, needed + 1));
        Array.Resize(ref p, newLen);
        _path = p;
        return p;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Pop() => _depth--;

    // ---- writing (CLR → JS)

    /// <summary>Creates a plain object.</summary>
    public JsValue CreateObject() { Count(); return JsValue.FromObject(Realm.NewObject()); }
    /// <summary>Creates an array.</summary>
    public JsValue CreateArray(int capacity = 0) { Count(); return JsValue.FromObject(new JsArray(Realm, capacity)); }
    /// <summary>Defines a data property.</summary>
    public void SetProperty(JsValue obj, string name, JsValue value)
    {
        if (obj.Ref is not JsObject o || !ReferenceEquals(o.Realm.Vm, Realm.Vm)) throw new ArgumentException("Not an object of this engine.", nameof(obj));
        JsEngine.CheckOwned(Realm, value, nameof(value));
        o.CreateDataPropertyOrThrow(name, value);
    }
    /// <summary>Appends to an array created by <see cref="CreateArray"/>.</summary>
    public void Append(JsValue array, JsValue value)
    {
        if (array.Ref is not JsArray a || !ReferenceEquals(a.Realm.Vm, Realm.Vm)) throw new ArgumentException("Not an array of this engine.", nameof(array));
        JsEngine.CheckOwned(Realm, value, nameof(value));
        a.Push(value);
    }
    /// <summary>Creates a string value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue String(string? s) { CountString(s?.Length ?? 0); return JsValue.From(s); }

    /// <summary>Creates a <c>Uint8Array</c> copied from <paramref name="data"/> in one bulk copy.</summary>
    internal JsValue CreateUint8Array(ReadOnlySpan<byte> data)
    {
        Count(ValueBytes + data.Length);
        var buf = new JsArrayBuffer(Realm, Realm.ArrayBufferPrototype, data.Length);
        data.CopyTo(buf.Data);
        return JsValue.FromObject(new JsTypedArray(Realm, Realm.TypedArrayPrototypeFor(TypedKind.Uint8), TypedKind.Uint8, buf, 0, data.Length));
    }

    /// <summary>Creates a <c>Float64Array</c> copied from <paramref name="data"/> in one bulk copy.</summary>
    internal JsValue CreateFloat64Array(ReadOnlySpan<double> data)
    {
        int byteLen = checked(data.Length * sizeof(double));
        Count(ValueBytes + byteLen);
        var buf = new JsArrayBuffer(Realm, Realm.ArrayBufferPrototype, byteLen);
        if (BitConverter.IsLittleEndian) MemoryMarshal.AsBytes(data).CopyTo(buf.Data);
        else
        {
            var dst = buf.Data.AsSpan();
            for (int i = 0; i < data.Length; i++) BinaryPrimitives.WriteDoubleLittleEndian(dst.Slice(i * 8, 8), data[i]);
        }
        return JsValue.FromObject(new JsTypedArray(Realm, Realm.TypedArrayPrototypeFor(TypedKind.Float64), TypedKind.Float64, buf, 0, data.Length));
    }

    /// <summary>Creates an <c>Int32Array</c> copied from <paramref name="data"/> in one bulk copy.</summary>
    internal JsValue CreateInt32Array(ReadOnlySpan<int> data)
    {
        int byteLen = checked(data.Length * sizeof(int));
        Count(ValueBytes + byteLen);
        var buf = new JsArrayBuffer(Realm, Realm.ArrayBufferPrototype, byteLen);
        if (BitConverter.IsLittleEndian) MemoryMarshal.AsBytes(data).CopyTo(buf.Data);
        else
        {
            var dst = buf.Data.AsSpan();
            for (int i = 0; i < data.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(i * 4, 4), data[i]);
        }
        return JsValue.FromObject(new JsTypedArray(Realm, Realm.TypedArrayPrototypeFor(TypedKind.Int32), TypedKind.Int32, buf, 0, data.Length));
    }

    // ---- reading (JS → CLR), data-only

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsObject RequireDataObject(JsValue v, bool allowArray)
    {
        Count();
        if (v.IsNotObject) throw Fail($"Expected an object but found {v.TypeName}");
        var o = Unsafe.As<JsObject>(v.Ref!);
        if (o.GetType() == typeof(JsObject)) return o;
        return ValidateSpecialDataObject(o, allowArray);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsObject ValidateSpecialDataObject(JsObject o, bool allowArray)
    {
        switch (o)
        {
            case JsFunctionObject: throw Fail("Functions cannot be converted to data");
            case JsPromise: throw Fail("Promises cannot be converted to data; await the value first");
            case JsProxy: throw Fail("Proxies are not supported by data-only conversion");
            case JsArray when !allowArray: throw Fail("Expected an object but found an array");
        }
        return o;
    }

    /// <summary>Reads an own data property. Returns false when absent; throws for accessors.</summary>
    public bool TryGetProperty(JsValue obj, string name, out JsValue value)
    {
        var o = RequireDataObject(obj, allowArray: false);
        return TryGetPropertyDirect(o, name, out value);
    }

    internal bool TryGetPropertyDirect(JsObject o, string name, out JsValue value)
    {
        if (o.IsExotic)
        {
            if (!o.GetOwnProperty(name, out var d)) { value = default; return false; }
            if (d.IsAccessor) throw Fail($"Property '{name}' is an accessor; data-only conversion does not run getters");
            value = d.Value;
            return true;
        }
        int i = o.FindOwn(name, out var f);
        if (i < 0) { value = default; return false; }
        if ((f & PropFlags.Accessor) != 0) throw Fail($"Property '{name}' is an accessor; data-only conversion does not run getters");
        value = o.ReadSlot(i);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetPropertyCached(JsObject o, bool fastObj, string name, out JsValue value)
    {
        Count();
        if (fastObj)
        {
            var cache = ActiveReadCache;
            if (cache != null)
            {
                int idx = ActiveReadCursor;
                if ((uint)idx < (uint)cache.Names.Length && ReferenceEquals(cache.Names[idx], name))
                {
                    ActiveReadCursor = idx + 1;
                    int slot = cache.Slots[idx];
                    if (slot < 0) { value = default; return false; }
                    value = o.Slots[slot];
                    if (value.IsEmpty) value = o.ReadSlot(slot);
                    return true;
                }
            }
            int found = o.Shape.IndexOf(new PropertyKey(name));
            if (RecordingRead != null && ReferenceEquals(RecordingShape, o.Shape))
                RecordingRead.Add((name, found));
            if (found < 0) { value = default; return false; }
            value = o.Slots[found];
            if (value.IsEmpty) value = o.ReadSlot(found);
            return true;
        }
        return TryGetPropertyDirect(o, name, out value);
    }

    internal JsArray RequireArray(JsValue v)
    {
        var o = RequireDataObject(v, allowArray: true);
        if (o is not JsArray a) throw Fail($"Expected an array but found {o.ClassName}");
        if (a.Length > Realm.MaxArrayLength || a.Length > Array.MaxLength) throw Fail($"Array of length {a.Length} is too large to convert");
        Count((long)a.Length * ValueBytes);
        return a;
    }

    /// <summary>Reads array element <paramref name="i"/> directly from <paramref name="a"/> without intermediate buffering.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue ReadArrayElement(JsArray a, uint i)
    {
        if (a.TryGetElement(i, out var x)) return x;
        return ReadArrayElementSlow(a, i);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsValue ReadArrayElementSlow(JsArray a, uint i)
    {
        if (a.GetOwnProperty(PropertyKey.FromIndex(i), out var d))
        {
            if (d.IsAccessor) throw Fail($"Element {i} is an accessor");
            return d.Value;
        }
        return default;
    }

    /// <summary>Reads array elements (dense or sparse; holes read as undefined).</summary>
    public IReadOnlyList<JsValue> GetArrayItems(JsValue v)
    {
        var a = RequireArray(v);
        int len = (int)a.Length;
        var list = new JsValue[len];
        for (uint i = 0; i < (uint)len; i++) list[i] = ReadArrayElement(a, i);
        return list;
    }

    /// <summary>Reads a <c>Uint8Array</c> (or <c>ArrayBuffer</c>) into a new <c>byte[]</c> in one bulk copy.</summary>
    internal byte[] ReadBytes(JsValue v)
    {
        if (v.Ref is JsTypedArray ta && ta.Kind is TypedKind.Uint8 or TypedKind.Uint8Clamped or TypedKind.Int8)
        {
            if (ta.IsOutOfBounds) throw Fail("TypedArray is detached or out of bounds");
            int len = ta.Length;
            Count(ValueBytes + len);
            var res = new byte[len];
            ta.Buffer.Data.AsSpan(ta.ByteOffset, len).CopyTo(res);
            return res;
        }
        if (v.Ref is JsArrayBuffer ab)
        {
            if (ab.Detached) throw Fail("ArrayBuffer is detached");
            int len = ab.ByteLength;
            Count(ValueBytes + len);
            var res = new byte[len];
            ab.Data.AsSpan(0, len).CopyTo(res);
            return res;
        }
        throw Fail($"Expected a Uint8Array or ArrayBuffer but found {v.TypeName}");
    }

    /// <summary>Reads a <c>Float64Array</c> into a new <c>double[]</c> in one bulk copy.</summary>
    internal double[] ReadFloat64Array(JsValue v)
    {
        if (v.Ref is JsTypedArray ta && ta.Kind == TypedKind.Float64)
        {
            if (ta.IsOutOfBounds) throw Fail("Float64Array is detached or out of bounds");
            int len = ta.Length;
            int byteLen = len * sizeof(double);
            Count(ValueBytes + byteLen);
            var res = new double[len];
            var src = ta.Buffer.Data.AsSpan(ta.ByteOffset, byteLen);
            if (BitConverter.IsLittleEndian) MemoryMarshal.Cast<byte, double>(src).CopyTo(res);
            else for (int i = 0; i < len; i++) res[i] = BinaryPrimitives.ReadDoubleLittleEndian(src.Slice(i * 8, 8));
            return res;
        }
        throw Fail($"Expected a Float64Array but found {v.TypeName}");
    }

    /// <summary>Reads an <c>Int32Array</c> into a new <c>int[]</c> in one bulk copy.</summary>
    internal int[] ReadInt32Array(JsValue v)
    {
        if (v.Ref is JsTypedArray ta && ta.Kind == TypedKind.Int32)
        {
            if (ta.IsOutOfBounds) throw Fail("Int32Array is detached or out of bounds");
            int len = ta.Length;
            int byteLen = len * sizeof(int);
            Count(ValueBytes + byteLen);
            var res = new int[len];
            var src = ta.Buffer.Data.AsSpan(ta.ByteOffset, byteLen);
            if (BitConverter.IsLittleEndian) MemoryMarshal.Cast<byte, int>(src).CopyTo(res);
            else for (int i = 0; i < len; i++) res[i] = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(i * 4, 4));
            return res;
        }
        throw Fail($"Expected an Int32Array but found {v.TypeName}");
    }

    /// <summary>Own enumerable string-keyed data properties in order.</summary>
    public IEnumerable<KeyValuePair<string, JsValue>> GetEntries(JsValue v)
    {
        var o = RequireDataObject(v, allowArray: false);
        var keys = new List<PropertyKey>();
        o.OwnPropertyKeys(keys);
        var result = new List<KeyValuePair<string, JsValue>>(keys.Count);
        foreach (var k in keys)
        {
            if (k.Value is not string s) continue;
            if (!o.GetOwnProperty(k, out var d) || !d.Enumerable) continue;
            if (d.IsAccessor) throw Fail($"Property '{s}' is an accessor; data-only conversion does not run getters");
            CountString(s.Length);   // each entry (its key) counts against the conversion's output budget
            result.Add(new(s, d.Value));
        }
        return result;
    }
}

/// <summary>Monomorphic shape → property-slot cache for O(1) homogeneous DTO reads.</summary>
internal sealed class ShapeReadCache
{
    public readonly Shape Shape;
    public readonly string[] Names;
    public readonly int[] Slots;

    public ShapeReadCache(Shape shape, string[] names, int[] slots)
    {
        Shape = shape;
        Names = names;
        Slots = slots;
    }
}

/// <summary>
/// Explicit, AOT-safe mapping between a CLR type and JS data. Instances are produced by
/// <see cref="JsTypeInfo"/> factory members, the <c>Jaunt.Generators</c> source generator, or hand-written
/// subclasses. No reflection or runtime code generation is ever used as a fallback.
/// </summary>
public abstract class JsTypeInfo<T>
{
    /// <summary>Converts a CLR value to JS.</summary>
    public abstract JsValue Write(JsConversionContext context, T value);
    /// <summary>Converts JS data to a new CLR value.</summary>
    public abstract T Read(JsConversionContext context, JsValue value);
}

/// <summary>Built-in type infos and builders.</summary>
public static class JsTypeInfo
{
    /// <summary>JS number ↔ double.</summary>
    public static JsTypeInfo<double> Double { get; } = new Prim<double>(
        static (c, v) => v.IsNumber ? v.Num : throw c.Fail($"Expected a number but found {v.TypeName}"),
        static (c, v) => new JsValue(v));

    /// <summary>JS number ↔ float.</summary>
    public static JsTypeInfo<float> Single { get; } = new Prim<float>(
        static (c, v) => v.IsNumber ? (float)v.Num : throw c.Fail($"Expected a number but found {v.TypeName}"),
        static (c, v) => new JsValue((double)v));

    /// <summary>JS integer number ↔ int (no truncation).</summary>
    public static JsTypeInfo<int> Int32 { get; } = new Prim<int>(
        static (c, v) => v.IsNumber && v.Num == (int)v.Num ? (int)v.Num : throw c.Fail($"Expected an Int32 integer but found {v}"),
        static (c, v) => new JsValue(v));

    /// <summary>JS safe integer ↔ long.</summary>
    public static JsTypeInfo<long> Int64 { get; } = new Prim<long>(
        static (c, v) => v.IsNumber && v.Num == Math.Floor(v.Num) && Math.Abs(v.Num) <= JsValue.MaxSafeInteger ? (long)v.Num : throw c.Fail($"Expected a safe integer but found {v}"),
        static (c, v) => v > JsValue.MaxSafeInteger || v < -JsValue.MaxSafeInteger ? throw c.Fail($"Value {v} exceeds the JavaScript safe integer range") : new JsValue(v));

    /// <summary>JS boolean ↔ bool.</summary>
    public static JsTypeInfo<bool> Boolean { get; } = new Prim<bool>(
        static (c, v) => v.IsBoolean ? v.IsTrue : throw c.Fail($"Expected a boolean but found {v.TypeName}"),
        static (c, v) => JsValue.FromBool(v));

    /// <summary>JS string ↔ string (null ↔ null; undefined reads as null).</summary>
    public static JsTypeInfo<string?> String { get; } = new StringPrim();

    /// <summary>ISO-8601 string ↔ DateTimeOffset (explicit; no culture guessing).</summary>
    public static JsTypeInfo<DateTimeOffset> IsoDateTime { get; } = new Prim<DateTimeOffset>(
        static (c, v) => v.IsString && DateTimeOffset.TryParse(v.AsStringUnchecked, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d : throw c.Fail("Expected an ISO-8601 date string"),
        static (c, v) => new JsValue(v.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>Bulk binary transfer: JS <c>Uint8Array</c> (or <c>ArrayBuffer</c> on read) ↔ <c>byte[]</c> via single memcpy.</summary>
    public static JsTypeInfo<byte[]?> Bytes { get; } = new BytesInfo();

    /// <summary>Bulk numeric transfer: JS <c>Float64Array</c> ↔ <c>double[]</c> via single memcpy.</summary>
    public static JsTypeInfo<double[]?> Float64Array { get; } = new Float64TypedArrayInfo();

    /// <summary>Bulk integer transfer: JS <c>Int32Array</c> ↔ <c>int[]</c> via single memcpy.</summary>
    public static JsTypeInfo<int[]?> Int32Array { get; } = new Int32TypedArrayInfo();

    /// <summary>Nullable value type (null/undefined ↔ null).</summary>
    public static JsTypeInfo<T?> Nullable<T>(JsTypeInfo<T> inner) where T : struct => new NullableInfo<T>(inner);

    /// <summary>JS array ↔ List&lt;T&gt; (with specialized zero-delegate fast paths for primitive lists).</summary>
    public static JsTypeInfo<List<T>> List<T>(JsTypeInfo<T> item)
    {
        if (typeof(T) == typeof(double) && ReferenceEquals(item, Double)) return (JsTypeInfo<List<T>>)(object)DoubleListInfo.Instance;
        if (typeof(T) == typeof(int) && ReferenceEquals(item, Int32)) return (JsTypeInfo<List<T>>)(object)Int32ListInfo.Instance;
        if (typeof(T) == typeof(string) && ReferenceEquals(item, String)) return (JsTypeInfo<List<T>>)(object)StringListInfo.Instance;
        return new ListInfo<T>(item);
    }

    /// <summary>JS array ↔ T[] (with specialized zero-delegate fast paths for primitive arrays).</summary>
    public static JsTypeInfo<T[]> Array<T>(JsTypeInfo<T> item)
    {
        if (typeof(T) == typeof(double) && ReferenceEquals(item, Double)) return (JsTypeInfo<T[]>)(object)DoubleArrayInfo.Instance;
        if (typeof(T) == typeof(int) && ReferenceEquals(item, Int32)) return (JsTypeInfo<T[]>)(object)Int32ArrayInfo.Instance;
        if (typeof(T) == typeof(string) && ReferenceEquals(item, String)) return (JsTypeInfo<T[]>)(object)StringArrayInfo.Instance;
        return new ArrayInfo<T>(item);
    }

    /// <summary>JS plain object ↔ Dictionary&lt;string, T&gt; (own enumerable data properties).</summary>
    public static JsTypeInfo<Dictionary<string, T>> Dictionary<T>(JsTypeInfo<T> value) => new DictInfo<T>(value);

    /// <summary>Defers creation of a descriptor (supports recursive DTO graphs in generated code).</summary>
    public static JsTypeInfo<T> Lazy<T>(Func<JsTypeInfo<T>> factory) => new LazyInfo<T>(factory);

    private sealed class LazyInfo<T> : JsTypeInfo<T>
    {
        private readonly Func<JsTypeInfo<T>> _factory;
        private JsTypeInfo<T>? _inner;
        public LazyInfo(Func<JsTypeInfo<T>> factory) => _factory = factory;
        private JsTypeInfo<T> Inner => _inner ??= _factory();
        public override T Read(JsConversionContext context, JsValue value) => Inner.Read(context, value);
        public override JsValue Write(JsConversionContext context, T value) => Inner.Write(context, value);
    }

    /// <summary>Starts an object descriptor for <typeparamref name="T"/>.</summary>
    public static JsObjectTypeInfoBuilder<T> Object<T>() => new();

    private sealed class Prim<T> : JsTypeInfo<T>
    {
        private readonly Func<JsConversionContext, JsValue, T> _read;
        private readonly Func<JsConversionContext, T, JsValue> _write;
        public Prim(Func<JsConversionContext, JsValue, T> read, Func<JsConversionContext, T, JsValue> write) { _read = read; _write = write; }
        public override T Read(JsConversionContext context, JsValue value) => _read(context, value);
        public override JsValue Write(JsConversionContext context, T value)
        {
            context.CountValue();
            return _write(context, value);
        }
    }

    private sealed class StringPrim : JsTypeInfo<string?>
    {
        public override string? Read(JsConversionContext context, JsValue value)
        {
            if (value.IsString) { var s = value.AsStringUnchecked; context.CountString(s.Length); return s; }
            if (value.IsNullOrUndefined) return null;
            throw context.Fail($"Expected a string but found {value.TypeName}");
        }
        public override JsValue Write(JsConversionContext context, string? value) => context.String(value);
    }

    private sealed class BytesInfo : JsTypeInfo<byte[]?>
    {
        public override byte[]? Read(JsConversionContext context, JsValue value) => value.IsNullOrUndefined ? null : context.ReadBytes(value);
        public override JsValue Write(JsConversionContext context, byte[]? value) => value == null ? JsValue.Null : context.CreateUint8Array(value);
    }

    private sealed class Float64TypedArrayInfo : JsTypeInfo<double[]?>
    {
        public override double[]? Read(JsConversionContext context, JsValue value) => value.IsNullOrUndefined ? null : context.ReadFloat64Array(value);
        public override JsValue Write(JsConversionContext context, double[]? value) => value == null ? JsValue.Null : context.CreateFloat64Array(value);
    }

    private sealed class Int32TypedArrayInfo : JsTypeInfo<int[]?>
    {
        public override int[]? Read(JsConversionContext context, JsValue value) => value.IsNullOrUndefined ? null : context.ReadInt32Array(value);
        public override JsValue Write(JsConversionContext context, int[]? value) => value == null ? JsValue.Null : context.CreateInt32Array(value);
    }

    private sealed class NullableInfo<T> : JsTypeInfo<T?> where T : struct
    {
        private readonly JsTypeInfo<T> _inner;
        public NullableInfo(JsTypeInfo<T> inner) => _inner = inner;
        public override T? Read(JsConversionContext context, JsValue value) => value.IsNullOrUndefined ? null : _inner.Read(context, value);
        public override JsValue Write(JsConversionContext context, T? value) => value.HasValue ? _inner.Write(context, value.Value) : JsValue.Null;
    }

    // ---- Specialized zero-delegate primitive array / list descriptors

    private sealed class DoubleArrayInfo : JsTypeInfo<double[]>
    {
        public static readonly DoubleArrayInfo Instance = new();
        public override double[] Read(JsConversionContext context, JsValue value)
        {
            if (value.Ref is JsTypedArray ta && ta.Kind == TypedKind.Float64) return context.ReadFloat64Array(value);
            var a = context.RequireArray(value);
            int n = (int)a.Length;
            var res = new double[n];
            if (a.Dense && n <= a.Items.Length)
            {
                var items = a.Items;
                for (int i = 0; i < n; i++)
                {
                    ref readonly var v = ref items[i];
                    if (v.IsNumber) res[i] = JsValue.LoadNumber(v);
                    else { context.PushIndex(i); throw context.Fail($"Expected a number but found {v.TypeName}"); }
                }
                return res;
            }
            for (int i = 0; i < n; i++)
            {
                var v = context.ReadArrayElement(a, (uint)i);
                if (v.IsNumber) res[i] = JsValue.LoadNumber(v);
                else { context.PushIndex(i); throw context.Fail($"Expected a number but found {v.TypeName}"); }
            }
            return res;
        }
        public override JsValue Write(JsConversionContext context, double[] value)
        {
            if (value == null) return JsValue.Null;
            int n = value.Length;
            context.Count(JsConversionContext.ValueBytes * (1L + n));
            if (n == 0) return JsValue.FromObject(new JsArray(context.Realm, 0));
            var items = new JsValue[n];
            for (int i = 0; i < n; i++) JsValue.StoreNumber(ref items[i], value[i]);
            return JsValue.FromObject(JsArray.TakingItems(context.Realm, items));
        }
    }

    private sealed class DoubleListInfo : JsTypeInfo<List<double>>
    {
        public static readonly DoubleListInfo Instance = new();
        public override List<double> Read(JsConversionContext context, JsValue value)
        {
            var a = context.RequireArray(value);
            int n = (int)a.Length;
#if NET11_0_OR_GREATER
            List<double> list = [with(capacity: n)];
#else
            var list = new List<double>(n);
#endif
            CollectionsMarshal.SetCount(list, n);
            var dst = CollectionsMarshal.AsSpan(list);
            if (a.Dense && n <= a.Items.Length)
            {
                var items = a.Items;
                for (int i = 0; i < n; i++)
                {
                    ref readonly var v = ref items[i];
                    if (v.IsNumber) dst[i] = JsValue.LoadNumber(v);
                    else { context.PushIndex(i); throw context.Fail($"Expected a number but found {v.TypeName}"); }
                }
                return list;
            }
            for (int i = 0; i < n; i++)
            {
                var v = context.ReadArrayElement(a, (uint)i);
                if (v.IsNumber) dst[i] = JsValue.LoadNumber(v);
                else { context.PushIndex(i); throw context.Fail($"Expected a number but found {v.TypeName}"); }
            }
            return list;
        }
        public override JsValue Write(JsConversionContext context, List<double> value)
        {
            if (value == null) return JsValue.Null;
            var src = CollectionsMarshal.AsSpan(value);
            int n = src.Length;
            context.Count(JsConversionContext.ValueBytes * (1L + n));
            if (n == 0) return JsValue.FromObject(new JsArray(context.Realm, 0));
            var items = new JsValue[n];
            for (int i = 0; i < n; i++) JsValue.StoreNumber(ref items[i], src[i]);
            return JsValue.FromObject(JsArray.TakingItems(context.Realm, items));
        }
    }

    private sealed class Int32ArrayInfo : JsTypeInfo<int[]>
    {
        public static readonly Int32ArrayInfo Instance = new();
        public override int[] Read(JsConversionContext context, JsValue value)
        {
            if (value.Ref is JsTypedArray ta && ta.Kind == TypedKind.Int32) return context.ReadInt32Array(value);
            var a = context.RequireArray(value);
            int n = (int)a.Length;
            var res = new int[n];
            if (a.Dense && n <= a.Items.Length)
            {
                var items = a.Items;
                for (int i = 0; i < n; i++)
                {
                    ref readonly var v = ref items[i];
                    if (v.IsNumber)
                    {
                        double d = JsValue.LoadNumber(v);
                        int iv = (int)d;
                        if (iv == d) { res[i] = iv; continue; }
                    }
                    context.PushIndex(i);
                    throw context.Fail($"Expected an Int32 integer but found {v}");
                }
                return res;
            }
            for (int i = 0; i < n; i++)
            {
                var v = context.ReadArrayElement(a, (uint)i);
                if (v.IsNumber)
                {
                    double d = JsValue.LoadNumber(v);
                    int iv = (int)d;
                    if (iv == d) { res[i] = iv; continue; }
                }
                context.PushIndex(i);
                throw context.Fail($"Expected an Int32 integer but found {v}");
            }
            return res;
        }
        public override JsValue Write(JsConversionContext context, int[] value)
        {
            if (value == null) return JsValue.Null;
            int n = value.Length;
            context.Count(JsConversionContext.ValueBytes * (1L + n));
            if (n == 0) return JsValue.FromObject(new JsArray(context.Realm, 0));
            var items = new JsValue[n];
            for (int i = 0; i < n; i++) JsValue.StoreNumber(ref items[i], value[i]);
            return JsValue.FromObject(JsArray.TakingItems(context.Realm, items));
        }
    }

    private sealed class Int32ListInfo : JsTypeInfo<List<int>>
    {
        public static readonly Int32ListInfo Instance = new();
        public override List<int> Read(JsConversionContext context, JsValue value)
        {
            var a = context.RequireArray(value);
            int n = (int)a.Length;
#if NET11_0_OR_GREATER
            List<int> list = [with(capacity: n)];
#else
            var list = new List<int>(n);
#endif
            CollectionsMarshal.SetCount(list, n);
            var dst = CollectionsMarshal.AsSpan(list);
            for (int i = 0; i < n; i++)
            {
                var v = context.ReadArrayElement(a, (uint)i);
                if (v.IsNumber)
                {
                    double d = JsValue.LoadNumber(v);
                    int iv = (int)d;
                    if (iv == d) { dst[i] = iv; continue; }
                }
                context.PushIndex(i);
                throw context.Fail($"Expected an Int32 integer but found {v}");
            }
            return list;
        }
        public override JsValue Write(JsConversionContext context, List<int> value)
        {
            if (value == null) return JsValue.Null;
            var src = CollectionsMarshal.AsSpan(value);
            int n = src.Length;
            context.Count(JsConversionContext.ValueBytes * (1L + n));
            if (n == 0) return JsValue.FromObject(new JsArray(context.Realm, 0));
            var items = new JsValue[n];
            for (int i = 0; i < n; i++) JsValue.StoreNumber(ref items[i], src[i]);
            return JsValue.FromObject(JsArray.TakingItems(context.Realm, items));
        }
    }

    private sealed class StringArrayInfo : JsTypeInfo<string?[]>
    {
        public static readonly StringArrayInfo Instance = new();
        public override string?[] Read(JsConversionContext context, JsValue value)
        {
            var a = context.RequireArray(value);
            int n = (int)a.Length;
            var res = new string?[n];
            for (int i = 0; i < n; i++)
            {
                var v = context.ReadArrayElement(a, (uint)i);
                if (v.IsString) { var s = v.AsStringUnchecked; context.CountString(s.Length); res[i] = s; }
                else if (v.IsNullOrUndefined) res[i] = null;
                else { context.PushIndex(i); throw context.Fail($"Expected a string but found {v.TypeName}"); }
            }
            return res;
        }
        public override JsValue Write(JsConversionContext context, string?[] value)
        {
            if (value == null) return JsValue.Null;
            int n = value.Length;
            context.Count();
            if (n == 0) return JsValue.FromObject(new JsArray(context.Realm, 0));
            var items = new JsValue[n];
            for (int i = 0; i < n; i++) items[i] = context.String(value[i]);
            return JsValue.FromObject(JsArray.TakingItems(context.Realm, items));
        }
    }

    private sealed class StringListInfo : JsTypeInfo<List<string?>>
    {
        public static readonly StringListInfo Instance = new();
        public override List<string?> Read(JsConversionContext context, JsValue value)
        {
            var a = context.RequireArray(value);
            int n = (int)a.Length;
#if NET11_0_OR_GREATER
            List<string?> list = [with(capacity: n)];
#else
            var list = new List<string?>(n);
#endif
            CollectionsMarshal.SetCount(list, n);
            var dst = CollectionsMarshal.AsSpan(list);
            for (int i = 0; i < n; i++)
            {
                var v = context.ReadArrayElement(a, (uint)i);
                if (v.IsString) { var s = v.AsStringUnchecked; context.CountString(s.Length); dst[i] = s; }
                else if (v.IsNullOrUndefined) dst[i] = null;
                else { context.PushIndex(i); throw context.Fail($"Expected a string but found {v.TypeName}"); }
            }
            return list;
        }
        public override JsValue Write(JsConversionContext context, List<string?> value)
        {
            if (value == null) return JsValue.Null;
            var src = CollectionsMarshal.AsSpan(value);
            int n = src.Length;
            context.Count();
            if (n == 0) return JsValue.FromObject(new JsArray(context.Realm, 0));
            var items = new JsValue[n];
            for (int i = 0; i < n; i++) items[i] = context.String(src[i]);
            return JsValue.FromObject(JsArray.TakingItems(context.Realm, items));
        }
    }

    // ---- General direct-storage List<T> and T[] descriptors (zero intermediate JsValue[]/List<T> copies!)

    private sealed class ListInfo<T> : JsTypeInfo<List<T>>
    {
        private readonly JsTypeInfo<T> _item;
        public ListInfo(JsTypeInfo<T> item) => _item = item;
        public override List<T> Read(JsConversionContext context, JsValue value)
        {
            var a = context.RequireArray(value);
            int n = (int)a.Length;
#if NET11_0_OR_GREATER
            List<T> list = [with(capacity: n)];
#else
            var list = new List<T>(n);
#endif
            CollectionsMarshal.SetCount(list, n);
            var dst = CollectionsMarshal.AsSpan(list);
            var item = _item;
            for (int i = 0; i < n; i++)
            {
                context.PushIndex(i);
                dst[i] = item.Read(context, context.ReadArrayElement(a, (uint)i));
                context.Pop();
            }
            return list;
        }
        public override JsValue Write(JsConversionContext context, List<T> value)
        {
            if (value == null) return JsValue.Null;
            var src = CollectionsMarshal.AsSpan(value);
            int n = src.Length;
            context.Count();
            if (n == 0) return JsValue.FromObject(new JsArray(context.Realm, 0));
            var items = new JsValue[n];
            var item = _item;
            for (int i = 0; i < n; i++)
            {
                context.PushIndex(i);
                JsValue.Store(ref items[i], item.Write(context, src[i]));
                context.Pop();
            }
            return JsValue.FromObject(JsArray.TakingItems(context.Realm, items));
        }
    }

    private sealed class ArrayInfo<T> : JsTypeInfo<T[]>
    {
        private readonly JsTypeInfo<T> _item;
        public ArrayInfo(JsTypeInfo<T> item) => _item = item;
        public override T[] Read(JsConversionContext context, JsValue value)
        {
            var a = context.RequireArray(value);
            int n = (int)a.Length;
            if (n == 0) return System.Array.Empty<T>();
            var res = new T[n];
            var item = _item;
            for (int i = 0; i < n; i++)
            {
                context.PushIndex(i);
                res[i] = item.Read(context, context.ReadArrayElement(a, (uint)i));
                context.Pop();
            }
            return res;
        }
        public override JsValue Write(JsConversionContext context, T[] value)
        {
            if (value == null) return JsValue.Null;
            int n = value.Length;
            context.Count();
            if (n == 0) return JsValue.FromObject(new JsArray(context.Realm, 0));
            var items = new JsValue[n];
            var item = _item;
            for (int i = 0; i < n; i++)
            {
                context.PushIndex(i);
                JsValue.Store(ref items[i], item.Write(context, value[i]));
                context.Pop();
            }
            return JsValue.FromObject(JsArray.TakingItems(context.Realm, items));
        }
    }

    private sealed class DictInfo<T> : JsTypeInfo<Dictionary<string, T>>
    {
        private readonly JsTypeInfo<T> _value;
        public DictInfo(JsTypeInfo<T> value) => _value = value;
        public override Dictionary<string, T> Read(JsConversionContext context, JsValue value)
        {
            var o = context.RequireDataObject(value, allowArray: false);
            var valInfo = _value;
            if (!o.IsExotic && o.Dict == null && !o.Shape.HasIndexKeys && !o.Shape.HasSymbolKeys && !o.Shape.HasAccessors)
            {
                var shape = o.Shape;
#if NET11_0_OR_GREATER
                Dictionary<string, T> dFast = [with(capacity: shape.Count, comparer: StringComparer.Ordinal)];
#else
                var dFast = new Dictionary<string, T>(shape.Count, StringComparer.Ordinal);
#endif
                for (int i = 0; i < shape.Count; i++)
                {
                    if ((shape.Flags[i] & PropFlags.Enumerable) == 0) continue;
                    var key = (string)shape.Keys[i].Value;
                    context.CountString(key.Length);
                    context.PushProperty(key);
                    var sv = o.Slots[i];
                    if (sv.IsEmpty) sv = o.ReadSlot(i);
                    dFast[key] = valInfo.Read(context, sv);
                    context.Pop();
                }
                return dFast;
            }
            var d = new Dictionary<string, T>(StringComparer.Ordinal);
            foreach (var kv in context.GetEntries(value))
            {
                context.PushProperty(kv.Key);
                d[kv.Key] = valInfo.Read(context, kv.Value);
                context.Pop();
            }
            return d;
        }
        public override JsValue Write(JsConversionContext context, Dictionary<string, T> value)
        {
            if (value == null) return JsValue.Null;
            var o = context.CreateObject();
            var valInfo = _value;
            foreach (var kv in value)
            {
                context.PushProperty(kv.Key);
                context.SetProperty(o, kv.Key, valInfo.Write(context, kv.Value));
                context.Pop();
            }
            return o;
        }
    }
}

/// <summary>Reads members of a JS data object during DTO construction.</summary>
public readonly struct JsObjectReader
{
    private readonly JsConversionContext _context;
    private readonly JsObject _obj;
    private readonly bool _fastObj;

    internal JsObjectReader(JsConversionContext context, JsObject obj, bool fastObj)
    {
        _context = context;
        _obj = obj;
        _fastObj = fastObj;
    }

    /// <summary>Reads a required member; missing members are conversion errors.</summary>
    public TProp Required<TProp>(string name, JsTypeInfo<TProp> info)
    {
        if (!_context.TryGetPropertyCached(_obj, _fastObj, name, out var v)) throw _context.Fail($"Required member '{name}' is missing");
        _context.PushProperty(name);
        var r = info.Read(_context, v);
        _context.Pop();
        return r;
    }

    /// <summary>Reads an optional member (missing or undefined → <paramref name="defaultValue"/>).</summary>
    public TProp Optional<TProp>(string name, JsTypeInfo<TProp> info, TProp defaultValue = default!)
    {
        if (!_context.TryGetPropertyCached(_obj, _fastObj, name, out var v) || v.IsUndefined) return defaultValue;
        _context.PushProperty(name);
        var r = info.Read(_context, v);
        _context.Pop();
        return r;
    }
}

/// <summary>Fluent builder for object descriptors (used by hand-written and generated bindings).</summary>
public sealed class JsObjectTypeInfoBuilder<T>
{
    private readonly List<PropWriter> _writers = new();
    private Func<JsObjectReader, T>? _factory;

    private abstract class PropWriter
    {
        public readonly string JsName;
        protected PropWriter(string jsName) => JsName = jsName;
        public abstract JsValue Write(JsConversionContext context, T obj);
    }

    private sealed class StringPropWriter : PropWriter
    {
        private readonly Func<T, string?> _getter;
        public StringPropWriter(string jsName, Func<T, string?> getter) : base(jsName) => _getter = getter;
        public override JsValue Write(JsConversionContext context, T obj) => context.String(_getter(obj));
    }

    private sealed class DoublePropWriter : PropWriter
    {
        private readonly Func<T, double> _getter;
        public DoublePropWriter(string jsName, Func<T, double> getter) : base(jsName) => _getter = getter;
        public override JsValue Write(JsConversionContext context, T obj) { context.CountValue(); return new JsValue(_getter(obj)); }
    }

    private sealed class SinglePropWriter : PropWriter
    {
        private readonly Func<T, float> _getter;
        public SinglePropWriter(string jsName, Func<T, float> getter) : base(jsName) => _getter = getter;
        public override JsValue Write(JsConversionContext context, T obj) { context.CountValue(); return new JsValue((double)_getter(obj)); }
    }

    private sealed class Int32PropWriter : PropWriter
    {
        private readonly Func<T, int> _getter;
        public Int32PropWriter(string jsName, Func<T, int> getter) : base(jsName) => _getter = getter;
        public override JsValue Write(JsConversionContext context, T obj) { context.CountValue(); return new JsValue(_getter(obj)); }
    }

    private sealed class Int64PropWriter : PropWriter
    {
        private readonly Func<T, long> _getter;
        public Int64PropWriter(string jsName, Func<T, long> getter) : base(jsName) => _getter = getter;
        public override JsValue Write(JsConversionContext context, T obj)
        {
            context.CountValue();
            long v = _getter(obj);
            if (v > JsValue.MaxSafeInteger || v < -JsValue.MaxSafeInteger)
            {
                context.PushProperty(JsName);
                throw context.Fail($"Value {v} exceeds the JavaScript safe integer range");
            }
            return new JsValue(v);
        }
    }

    private sealed class BoolPropWriter : PropWriter
    {
        private readonly Func<T, bool> _getter;
        public BoolPropWriter(string jsName, Func<T, bool> getter) : base(jsName) => _getter = getter;
        public override JsValue Write(JsConversionContext context, T obj) { context.CountValue(); return JsValue.FromBool(_getter(obj)); }
    }

    private sealed class GeneralPropWriter<TProp> : PropWriter
    {
        private readonly Func<T, TProp> _getter;
        private readonly JsTypeInfo<TProp> _info;
        public GeneralPropWriter(string jsName, Func<T, TProp> getter, JsTypeInfo<TProp> info) : base(jsName)
        {
            _getter = getter;
            _info = info;
        }
        public override JsValue Write(JsConversionContext context, T obj)
        {
            context.PushProperty(JsName);
            var v = _info.Write(context, _getter(obj));
            context.Pop();
            return v;
        }
    }

    /// <summary>Adds a member written to JS.</summary>
    public JsObjectTypeInfoBuilder<T> Property<TProp>(string jsName, Func<T, TProp> getter, JsTypeInfo<TProp> info)
    {
        ArgumentNullException.ThrowIfNull(getter);
        ArgumentNullException.ThrowIfNull(info);
        PropWriter w;
        if (typeof(TProp) == typeof(string) && ReferenceEquals(info, JsTypeInfo.String))
            w = new StringPropWriter(jsName, (Func<T, string?>)(object)getter);
        else if (typeof(TProp) == typeof(double) && ReferenceEquals(info, JsTypeInfo.Double))
            w = new DoublePropWriter(jsName, (Func<T, double>)(object)getter);
        else if (typeof(TProp) == typeof(float) && ReferenceEquals(info, JsTypeInfo.Single))
            w = new SinglePropWriter(jsName, (Func<T, float>)(object)getter);
        else if (typeof(TProp) == typeof(int) && ReferenceEquals(info, JsTypeInfo.Int32))
            w = new Int32PropWriter(jsName, (Func<T, int>)(object)getter);
        else if (typeof(TProp) == typeof(long) && ReferenceEquals(info, JsTypeInfo.Int64))
            w = new Int64PropWriter(jsName, (Func<T, long>)(object)getter);
        else if (typeof(TProp) == typeof(bool) && ReferenceEquals(info, JsTypeInfo.Boolean))
            w = new BoolPropWriter(jsName, (Func<T, bool>)(object)getter);
        else
            w = new GeneralPropWriter<TProp>(jsName, getter, info);
        _writers.Add(w);
        return this;
    }

    /// <summary>Sets how a new <typeparamref name="T"/> is created from JS data.</summary>
    public JsObjectTypeInfoBuilder<T> Factory(Func<JsObjectReader, T> factory)
    {
        _factory = factory;
        return this;
    }

    /// <summary>Builds the immutable descriptor.</summary>
    public JsTypeInfo<T> Build() => new Built(_writers.ToArray(), _factory);

    private sealed class Built : JsTypeInfo<T>
    {
        private readonly PropWriter[] _writers;
        private readonly Func<JsObjectReader, T>? _factory;
        private readonly bool _uniqueKeys;
        private Shape? _cachedWriteShape;
        private ShapeReadCache? _readCache;

        public Built(PropWriter[] writers, Func<JsObjectReader, T>? factory)
        {
            _writers = writers;
            _factory = factory;
            bool unique = writers.Length > 0 && writers.Length <= Shape.MaxShapeProperties;
            for (int i = 0; unique && i < writers.Length; i++)
            {
                for (int j = 0; j < i; j++)
                    if (string.Equals(writers[i].JsName, writers[j].JsName, StringComparison.Ordinal)) { unique = false; break; }
            }
            _uniqueKeys = unique;
        }

        private Shape? GetOrBuildWriteShape(Realm realm)
        {
            var s = Volatile.Read(ref _cachedWriteShape);
            if (s != null) return s;
            if (!_uniqueKeys) return null;
            Shape? cur = realm.ObjectRootShape;
            for (int i = 0; i < _writers.Length && cur != null; i++)
                cur = cur.AddProperty(new PropertyKey(_writers[i].JsName), PropFlags.Default);
            if (cur != null) Volatile.Write(ref _cachedWriteShape, cur);
            return cur;
        }

        public override T Read(JsConversionContext context, JsValue value)
        {
            if (_factory == null) throw context.Fail($"Type '{typeof(T).Name}' has no factory; it can only be written to JS");
            var o = context.RequireDataObject(value, allowArray: false);
            bool fastObj = o.Dict == null && !o.IsExotic && !o.Shape.HasAccessors;
            var prevCache = context.ActiveReadCache;
            int prevCursor = context.ActiveReadCursor;
            var prevRec = context.RecordingRead;
            var prevRecShape = context.RecordingShape;
            if (fastObj)
            {
                var cache = Volatile.Read(ref _readCache);
                if (cache != null && ReferenceEquals(cache.Shape, o.Shape))
                {
                    context.ActiveReadCache = cache;
                    context.ActiveReadCursor = 0;
                    context.RecordingRead = null;
                    try { return _factory(new JsObjectReader(context, o, fastObj: true)); }
                    finally
                    {
                        context.ActiveReadCache = prevCache;
                        context.ActiveReadCursor = prevCursor;
                        context.RecordingRead = prevRec;
                        context.RecordingShape = prevRecShape;
                    }
                }
                var rec = new List<(string Name, int Slot)>(_writers.Length > 0 ? _writers.Length : 8);
                context.ActiveReadCache = null;
                context.RecordingRead = rec;
                context.RecordingShape = o.Shape;
                try
                {
                    var res = _factory(new JsObjectReader(context, o, fastObj: true));
                    if (rec.Count > 0)
                    {
                        var names = new string[rec.Count];
                        var slots = new int[rec.Count];
                        for (int i = 0; i < rec.Count; i++) { names[i] = rec[i].Name; slots[i] = rec[i].Slot; }
                        Volatile.Write(ref _readCache, new ShapeReadCache(o.Shape, names, slots));
                    }
                    return res;
                }
                finally
                {
                    context.ActiveReadCache = prevCache;
                    context.ActiveReadCursor = prevCursor;
                    context.RecordingRead = prevRec;
                    context.RecordingShape = prevRecShape;
                }
            }
            context.ActiveReadCache = null;
            context.RecordingRead = null;
            try { return _factory(new JsObjectReader(context, o, fastObj: false)); }
            finally
            {
                context.ActiveReadCache = prevCache;
                context.ActiveReadCursor = prevCursor;
                context.RecordingRead = prevRec;
                context.RecordingShape = prevRecShape;
            }
        }

        public override JsValue Write(JsConversionContext context, T value)
        {
            if (value is null) return JsValue.Null;
            var realm = context.Realm;
            var writers = _writers;
            int k = writers.Length;
            var shape = GetOrBuildWriteShape(realm);
            if (shape != null)
            {
                context.Count();
                var slots = new JsValue[k];
                for (int i = 0; i < k; i++)
                    JsValue.Store(ref slots[i], writers[i].Write(context, value));
                var obj = new JsObject(realm, shape, slots);
                realm.ChargeProperties(k);
                return JsValue.FromObject(obj);
            }
            var o = context.CreateObject();
            for (int i = 0; i < k; i++)
                context.SetProperty(o, writers[i].JsName, writers[i].Write(context, value));
            return o;
        }
    }
}

/// <summary>Base class for source-generated binding contexts (<c>[JsSerializable(typeof(T))]</c>).</summary>
public abstract class JsBindingContext
{
}

/// <summary>Requests source generation of a <see cref="JsTypeInfo{T}"/> for a type on a partial <see cref="JsBindingContext"/>.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class JsSerializableAttribute : Attribute
{
    /// <summary>The DTO type.</summary>
    public Type Type { get; }
    /// <summary>Creates the attribute.</summary>
    public JsSerializableAttribute(Type type) => Type = type;
}

/// <summary>Overrides the JS member name used by generated bindings.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class JsPropertyNameAttribute : Attribute
{
    /// <summary>JS name.</summary>
    public string Name { get; }
    /// <summary>Creates the attribute.</summary>
    public JsPropertyNameAttribute(string name) => Name = name;
}

/// <summary>Excludes a member from generated bindings.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class JsIgnoreAttribute : Attribute
{
}
