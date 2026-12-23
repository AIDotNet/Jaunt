using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;

namespace Jaunt.Runtime;

/// <summary>
/// Direct UTF-8 JSON parser and serializer for host boundary transfer (<see cref="JsExecution.ParseJson(ReadOnlySpan{byte})"/>,
/// <see cref="JsExecution.ToJsonUtf8"/>, <see cref="JsExecution.WriteJson"/>). Avoids intermediate multi-megabyte UTF-16
/// transcoding strings, uses SIMD <see cref="SearchValues{T}"/> scanning, direct UTF-8 key caching, shape-transition
/// caching, and buffered direct UTF-8 output into <see cref="IBufferWriter{T}"/>.
/// </summary>
internal static class JsonUtf8
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Safe printable ASCII bytes inside a JSON string: [0x20..0x7E] excluding '"' (0x22) and '\\' (0x5C).</summary>
    private static readonly SearchValues<byte> SafeAsciiStringBytes = BuildSafeAsciiBytes();
    private static readonly SearchValues<char> SafeAsciiStringChars = BuildSafeAsciiChars();

    private static SearchValues<byte> BuildSafeAsciiBytes()
    {
        Span<byte> buf = stackalloc byte[95];
        int n = 0;
        for (int b = 0x20; b <= 0x7E; b++)
            if (b != '"' && b != '\\') buf[n++] = (byte)b;
        return SearchValues.Create(buf[..n]);
    }

    private static SearchValues<char> BuildSafeAsciiChars()
    {
        Span<char> buf = stackalloc char[95];
        int n = 0;
        for (int c = 0x20; c <= 0x7E; c++)
            if (c != '"' && c != '\\') buf[n++] = (char)c;
        return SearchValues.Create(buf[..n]);
    }

    // ------------------------------------------------------------------ direct UTF-8 parser

    public static JsValue Parse(Realm realm, ReadOnlySpan<byte> utf8, int maxDepth = 512)
    {
        var p = new Parser(realm, utf8, maxDepth);
        p.SkipWs();
        var v = p.ParseValue(0);
        p.SkipWs();
        if (p.Error == null && !p.InvalidUtf8 && p.Pos != utf8.Length) p.Fail("Unexpected non-whitespace character after JSON");
        if (p.InvalidUtf8) throw new JsConversionException("$", "Input is not valid UTF-8");
        if (p.Error != null)
        {
            if (!Utf8.IsValid(utf8)) throw new JsConversionException("$", "Input is not valid UTF-8");
            throw new JsThrowException(p.ErrorValue());
        }
        return v;
    }

    private struct Utf8KeyEntry
    {
        public byte[]? Bytes;
        public string? Key;
    }

    private struct JsonTransition
    {
        public Shape? Prev;
        public string? Key;
        public Shape? Next;
        public int Slot;
    }

    private sealed class PredictedObjectLayout
    {
        public readonly Shape Shape;
        /// <summary>Pre-encoded expected key tokens <c>"key":</c> or raw key bytes for direct prefix match.</summary>
        public readonly byte[][] KeyBytes;
        public readonly string[] KeyStrings;

        public PredictedObjectLayout(Shape shape, byte[][] keyBytes, string[] keyStrings)
        {
            Shape = shape;
            KeyBytes = keyBytes;
            KeyStrings = keyStrings;
        }
    }

    private ref struct Parser
    {
        private readonly Realm _realm;
        private readonly ReadOnlySpan<byte> _buf;
        private readonly int _maxDepth;
        public int Pos;
        public string? Error;
        public int ErrorPos;
        public bool InvalidUtf8;
        private Utf8KeyEntry[]? _keyCache;
        private JsonTransition[]? _transCache;
        private PredictedObjectLayout?[]? _depthLayout;

        public Parser(Realm realm, ReadOnlySpan<byte> buf, int maxDepth)
        {
            _realm = realm;
            _buf = buf;
            _maxDepth = maxDepth;
            Pos = 0;
            Error = null;
            ErrorPos = 0;
            InvalidUtf8 = false;
            _keyCache = null;
            _transCache = null;
            _depthLayout = null;
        }

        public JsValue Fail(string msg)
        {
            if (Error == null) { Error = msg; ErrorPos = Pos; }
            Pos = _buf.Length;
            return default;
        }

        private string FailString(string msg) { Fail(msg); return ""; }
        private double FailNumber(string msg) { Fail(msg); return 0; }

        public JsValue ErrorValue() => JsValue.FromObject(JsError.Create(_realm, ErrorKind.SyntaxError, $"{Error} in JSON at position {ErrorPos}"));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SkipWs()
        {
            var buf = _buf;
            int p = Pos;
            int len = buf.Length;
            while (p < len)
            {
                byte b = buf[p];
                if (b == (byte)' ' || b == (byte)'\n' || b == (byte)'\r' || b == (byte)'\t') p++;
                else break;
            }
            Pos = p;
        }

        public JsValue ParseValue(int depth)
        {
            if (Pos >= _buf.Length) return Fail("Unexpected end of JSON input");
            byte b = _buf[Pos];
            switch (b)
            {
                case (byte)'{': return ParseObject(depth + 1);
                case (byte)'[': return ParseArray(depth + 1);
                case (byte)'"': return new JsValue(ParseString());
                case (byte)'t': Expect("true"u8); return JsValue.True;
                case (byte)'f': Expect("false"u8); return JsValue.False;
                case (byte)'n': Expect("null"u8); return JsValue.Null;
                default:
                    if (b == (byte)'-' || (uint)(b - (byte)'0') <= 9u) return new JsValue(ParseNumber());
                    return Fail($"Unexpected token '{(char)b}'");
            }
        }

        private void Expect(ReadOnlySpan<byte> word)
        {
            if (Pos + word.Length > _buf.Length || !_buf.Slice(Pos, word.Length).SequenceEqual(word))
            {
                Fail("Unexpected token");
                return;
            }
            Pos += word.Length;
        }

        private JsValue ParseObject(int depth)
        {
            if (depth > _maxDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
                throw JsErrors.RangeError(_realm, "JSON nesting exceeds the depth limit");
            Pos++;
            SkipWs();
            if (Pos < _buf.Length && _buf[Pos] == (byte)'}') { Pos++; return JsValue.FromObject(_realm.NewObject()); }

            // Predictive-shape fast path: key by (depth, first key byte) so sibling sub-objects at the same depth
            // (e.g. "tags":{...} and "metrics":{...}) never evict each other!
            var dl = _depthLayout;
            int layoutSlot = -1;
            if (depth < 16 && Pos + 2 < _buf.Length && _buf[Pos] == (byte)'"')
            {
                layoutSlot = ((depth * 17) ^ (_buf[Pos + 1] * 31) ^ _buf[Pos + 2]) & 63;
                if (dl != null && dl[layoutSlot] is { } pred)
                {
                    if (TryParsePredictedObject(depth, pred, out var predictedVal))
                        return predictedVal;
                    if (Error != null || InvalidUtf8) return default;
                }
            }

            var o = _realm.NewObject();
            int propIdx = 0;
            while (true)
            {
                SkipWs();
                if (Pos >= _buf.Length || _buf[Pos] != (byte)'"') return Fail("Expected property name");
                var key = ParseKey();
                SkipWs();
                if (Pos >= _buf.Length || _buf[Pos] != (byte)':') return Fail("Expected ':' after property name");
                Pos++;
                SkipWs();
                var v = ParseValue(depth);
                SetParsedProperty(o, key, in v);
                propIdx++;
                _realm.Vm.Tick();
                SkipWs();
                if (Pos >= _buf.Length) return Fail("Unexpected end of JSON input");
                byte c = _buf[Pos++];
                if (c == (byte)'}') break;
                if (c != (byte)',') { Pos--; return Fail("Expected ',' or '}' after property value"); }
            }
            if (layoutSlot >= 0 && o.Dict == null && o.Shape.Count == propIdx && propIdx is >= 1 and <= 16 && !o.Shape.IsUnique)
                RecordDepthLayout(layoutSlot, o.Shape);
            return JsValue.FromObject(o);
        }

        private void RecordDepthLayout(int layoutSlot, Shape shape)
        {
            int n = shape.Count;
            var keyBytes = new byte[n][];
            var keyStrings = new string[n];
            for (int i = 0; i < n; i++)
            {
                if (shape.Keys[i].Value is not string ks) return;
                if (ks.AsSpan().IndexOfAnyExcept(SafeAsciiStringChars) >= 0) return;
                keyStrings[i] = ks;
                // Store `"key"` with quotes so matching checks opening quote + bytes + closing quote in one SequenceEqual!
                var kb = new byte[ks.Length + 2];
                kb[0] = (byte)'"';
                Encoding.ASCII.GetBytes(ks, kb.AsSpan(1, ks.Length));
                kb[ks.Length + 1] = (byte)'"';
                keyBytes[i] = kb;
            }
            (_depthLayout ??= new PredictedObjectLayout?[64])[layoutSlot] = new PredictedObjectLayout(shape, keyBytes, keyStrings);
        }

        private bool TryParsePredictedObject(int depth, PredictedObjectLayout pred, out JsValue result)
        {
            var buf = _buf;
            int len = buf.Length;
            var expectedKeys = pred.KeyBytes;
            int count = expectedKeys.Length;
            int savedPos = Pos;
            var slots = new JsValue[count];
            for (int i = 0; i < count; i++)
            {
                SkipWs();
                var kb = expectedKeys[i];
                if (Pos + kb.Length > len || !buf.Slice(Pos, kb.Length).SequenceEqual(kb))
                {
                    if (i == 0) { Pos = savedPos; result = default; return false; }
                    // Mismatch mid-object: materialize partial object and finish remaining properties on general path!
                    result = FinishPartialObject(depth, pred, slots, i);
                    return true;
                }
                Pos += kb.Length;
                SkipWs();
                if (Pos >= len || buf[Pos] != (byte)':') { Fail("Expected ':' after property name"); result = default; return false; }
                Pos++;
                SkipWs();
                JsValue.Store(ref slots[i], ParseValue(depth));
                if (Error != null || InvalidUtf8) { result = default; return false; }
                SkipWs();
                if (Pos >= len) { Fail("Unexpected end of JSON input"); result = default; return false; }
                byte sep = buf[Pos++];
                if (i + 1 < count)
                {
                    if (sep == (byte)',') continue;
                    if (sep == (byte)'}')
                    {
                        // Fewer properties than predicted: build exact partial object and return!
                        result = MaterializePartial(pred, slots, i + 1);
                        return true;
                    }
                    Pos--;
                    Fail("Expected ',' or '}' after property value");
                    result = default;
                    return false;
                }
                else
                {
                    if (sep == (byte)'}')
                    {
                        _realm.Vm.Tick(count);
                        var obj = new JsObject(_realm, pred.Shape, slots);
                        _realm.ChargeProperties(count);
                        result = JsValue.FromObject(obj);
                        return true;
                    }
                    if (sep == (byte)',')
                    {
                        // More properties than predicted: materialize all `count` properties and continue parsing!
                        result = FinishPartialObject(depth, pred, slots, count);
                        return true;
                    }
                    Pos--;
                    Fail("Expected ',' or '}' after property value");
                    result = default;
                    return false;
                }
            }
            result = default;
            return false;
        }

        private JsValue MaterializePartial(PredictedObjectLayout pred, JsValue[] slots, int filled)
        {
            var o = new JsObject(_realm, _realm.ObjectRootShape, filled);
            for (int j = 0; j < filled; j++) SetParsedProperty(o, pred.KeyStrings[j], in slots[j]);
            _realm.Vm.Tick(filled);
            return JsValue.FromObject(o);
        }

        private JsValue FinishPartialObject(int depth, PredictedObjectLayout pred, JsValue[] slots, int filled)
        {
            var o = new JsObject(_realm, _realm.ObjectRootShape, Math.Max(filled + 2, 4));
            for (int j = 0; j < filled; j++) SetParsedProperty(o, pred.KeyStrings[j], in slots[j]);
            _realm.Vm.Tick(filled);
            int propIdx = filled;
            while (true)
            {
                SkipWs();
                if (Pos >= _buf.Length || _buf[Pos] != (byte)'"') return Fail("Expected property name");
                var key = ParseKey();
                SkipWs();
                if (Pos >= _buf.Length || _buf[Pos] != (byte)':') return Fail("Expected ':' after property name");
                Pos++;
                SkipWs();
                var v = ParseValue(depth);
                SetParsedProperty(o, key, in v);
                propIdx++;
                _realm.Vm.Tick();
                SkipWs();
                if (Pos >= _buf.Length) return Fail("Unexpected end of JSON input");
                byte c = _buf[Pos++];
                if (c == (byte)'}') break;
                if (c != (byte)',') { Pos--; return Fail("Expected ',' or '}' after property value"); }
            }
            if (depth < 16 && o.Dict == null && o.Shape.Count == propIdx && propIdx is >= 1 and <= 16 && !o.Shape.IsUnique && pred.KeyBytes[0].Length >= 3)
            {
                var kb0 = pred.KeyBytes[0];
                int slot = ((depth * 17) ^ (kb0[1] * 31) ^ kb0[2]) & 63;
                RecordDepthLayout(slot, o.Shape);
            }
            return JsValue.FromObject(o);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetParsedProperty(JsObject o, string key, in JsValue v)
        {
            if (o.Dict == null)
            {
                var prev = o.Shape;
                var tc = _transCache ??= new JsonTransition[64];
                int h = (prev.Hash ^ PropertyKey.CheapHash(key)) & 63;
                ref var e = ref tc[h];
                if (ReferenceEquals(e.Prev, prev) && ReferenceEquals(e.Key, key))
                {
                    int slot = e.Slot;
                    if (slot >= o.Slots.Length)
                    {
                        var grown = new JsValue[o.Slots.Length == 0 ? 4 : o.Slots.Length * 2];
                        if (o.Slots.Length > 0) Array.Copy(o.Slots, grown, o.Slots.Length);
                        o.Slots = grown;
                    }
                    JsValue.Store(ref o.Slots[slot], v);
                    o.Shape = e.Next!;
                    _realm.ChargeProperty();
                    return;
                }
                var pk = new PropertyKey(key);
                bool appends = !prev.IsUnique && prev.IndexOf(pk) < 0;
                o.CreateDataProperty(pk, v);
                if (appends && o.Dict == null && o.Shape.Count == prev.Count + 1)
                {
                    e.Prev = prev;
                    e.Key = key;
                    e.Next = o.Shape;
                    e.Slot = prev.Count;
                }
                return;
            }
            o.CreateDataProperty(new PropertyKey(key), v);
        }

        private JsValue ParseArray(int depth)
        {
            if (depth > _maxDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
                throw JsErrors.RangeError(_realm, "JSON nesting exceeds the depth limit");
            Pos++;
            var a = _realm.NewArray();
            SkipWs();
            if (Pos < _buf.Length && _buf[Pos] == (byte)']') { Pos++; return JsValue.FromObject(a); }
            while (true)
            {
                SkipWs();
                var elem = ParseValue(depth);
                a.PushDenseChecked(in elem);
                _realm.Vm.Tick();
                SkipWs();
                if (Pos >= _buf.Length) return Fail("Unexpected end of JSON input");
                byte c = _buf[Pos++];
                if (c == (byte)']') break;
                if (c != (byte)',') { Pos--; return Fail("Expected ',' or ']' after array element"); }
            }
            return JsValue.FromObject(a);
        }

        private string ParseKey()
        {
            int start = Pos + 1;
            var rem = _buf.Slice(start);
            int stop = rem.IndexOfAnyExcept(SafeAsciiStringBytes);
            if (stop >= 0 && rem[stop] == (byte)'"' && stop <= 32)
            {
                var raw = rem.Slice(0, stop);
                uint h = 2166136261;
                for (int i = 0; i < raw.Length; i++) h = (h ^ raw[i]) * 16777619;
                var cache = _keyCache ??= new Utf8KeyEntry[128];
                int slot = (int)((h ^ (uint)stop) & 127);
                ref var entry = ref cache[slot];
                if (entry.Key != null && entry.Bytes!.AsSpan().SequenceEqual(raw))
                {
                    Pos = start + stop + 1;
                    return entry.Key;
                }
                string key = stop == 0 ? "" : Encoding.ASCII.GetString(raw);
                entry.Bytes = raw.ToArray();
                entry.Key = key;
                Pos = start + stop + 1;
                return key;
            }
            return ParseString();
        }

        private string ParseString()
        {
            Pos++; // skip opening '"'
            int start = Pos;
            var rem = _buf.Slice(start);
            int stop = rem.IndexOfAnyExcept(SafeAsciiStringBytes);
            if (stop < 0) return FailString("Unterminated string");
            byte stopByte = rem[stop];
            if (stopByte == (byte)'"')
            {
                string r = stop == 0 ? "" : stop == 1 ? _realm.CharString((char)rem[0]) : Encoding.ASCII.GetString(rem.Slice(0, stop));
                Pos = start + stop + 1;
                return Charge(r);
            }
            if (stopByte < 0x20)
            {
                Pos = start + stop;
                return FailString("Bad control character in string literal");
            }
            // Non-ASCII UTF-8 without escapes fast path
            if (stopByte >= 0x80)
            {
                int scan = stop;
                while (scan < rem.Length)
                {
                    byte b = rem[scan];
                    if (b == (byte)'"')
                    {
                        try
                        {
                            string r = StrictUtf8.GetString(rem.Slice(0, scan));
                            Pos = start + scan + 1;
                            return Charge(r);
                        }
                        catch (DecoderFallbackException)
                        {
                            InvalidUtf8 = true;
                            Pos = _buf.Length;
                            return "";
                        }
                    }
                    if (b == (byte)'\\') break;
                    if (b < 0x20) { Pos = start + scan; return FailString("Bad control character in string literal"); }
                    scan++;
                }
                if (scan >= rem.Length) return FailString("Unterminated string");
                stop = scan;
            }
            // Slow path: string contains escape sequences
            var sb = new StringBuilder(stop + 16);
            if (stop > 0)
            {
                try { sb.Append(StrictUtf8.GetString(rem.Slice(0, stop))); }
                catch (DecoderFallbackException) { InvalidUtf8 = true; Pos = _buf.Length; return ""; }
            }
            Pos = start + stop;
            int chunkStart = Pos;
            while (true)
            {
                if (Pos >= _buf.Length) return FailString("Unterminated string");
                byte b = _buf[Pos++];
                if (b == (byte)'"')
                {
                    if (Pos - 1 > chunkStart)
                    {
                        try { sb.Append(StrictUtf8.GetString(_buf.Slice(chunkStart, Pos - 1 - chunkStart))); }
                        catch (DecoderFallbackException) { InvalidUtf8 = true; Pos = _buf.Length; return ""; }
                    }
                    break;
                }
                if (b < 0x20) { Pos--; return FailString("Bad control character in string literal"); }
                if (b != (byte)'\\') continue;
                if (Pos - 1 > chunkStart)
                {
                    try { sb.Append(StrictUtf8.GetString(_buf.Slice(chunkStart, Pos - 1 - chunkStart))); }
                    catch (DecoderFallbackException) { InvalidUtf8 = true; Pos = _buf.Length; return ""; }
                }
                if (Pos >= _buf.Length) return FailString("Bad escaped character");
                byte e = _buf[Pos++];
                switch (e)
                {
                    case (byte)'"': sb.Append('"'); break;
                    case (byte)'\\': sb.Append('\\'); break;
                    case (byte)'/': sb.Append('/'); break;
                    case (byte)'b': sb.Append('\b'); break;
                    case (byte)'f': sb.Append('\f'); break;
                    case (byte)'n': sb.Append('\n'); break;
                    case (byte)'r': sb.Append('\r'); break;
                    case (byte)'t': sb.Append('\t'); break;
                    case (byte)'u':
                        if (Pos + 4 > _buf.Length) return FailString("Bad Unicode escape");
                        int v = 0;
                        for (int i = 0; i < 4; i++)
                        {
                            int d = NumberFormatting.DigitValue((char)_buf[Pos + i]);
                            if (d < 0 || d > 15) return FailString("Bad Unicode escape");
                            v = v * 16 + d;
                        }
                        Pos += 4;
                        sb.Append((char)v);
                        break;
                    default: Pos--; return FailString("Bad escaped character");
                }
                chunkStart = Pos;
            }
            return Charge(sb.ToString());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string Charge(string str) => str.Length < 64 ? str : _realm.Charged(str);

        private double ParseNumber()
        {
            int start = Pos;
            var buf = _buf;
            int len = buf.Length;
            if (buf[Pos] == (byte)'-') Pos++;
            if (Pos >= len) return FailNumber("No number after minus sign");
            if (buf[Pos] == (byte)'0') Pos++;
            else if ((uint)(buf[Pos] - (byte)'1') <= 8u) { while (Pos < len && (uint)(buf[Pos] - (byte)'0') <= 9u) Pos++; }
            else return FailNumber("No number after minus sign");
            bool simple = true;
            if (Pos < len && buf[Pos] == (byte)'.')
            {
                simple = false;
                Pos++;
                if (Pos >= len || (uint)(buf[Pos] - (byte)'0') > 9u) return FailNumber("Unterminated fractional number");
                while (Pos < len && (uint)(buf[Pos] - (byte)'0') <= 9u) Pos++;
            }
            if (Pos < len && (buf[Pos] == (byte)'e' || buf[Pos] == (byte)'E'))
            {
                simple = false;
                Pos++;
                if (Pos < len && (buf[Pos] == (byte)'+' || buf[Pos] == (byte)'-')) Pos++;
                if (Pos >= len || (uint)(buf[Pos] - (byte)'0') > 9u) return FailNumber("Exponent part is missing a number");
                while (Pos < len && (uint)(buf[Pos] - (byte)'0') <= 9u) Pos++;
            }
            int numLen = Pos - start;
            if (simple && numLen <= 15)
            {
                long acc = 0;
                int i = start;
                bool neg = buf[i] == (byte)'-';
                if (neg) i++;
                for (; i < Pos; i++) acc = acc * 10 + (buf[i] - '0');
                return neg ? (acc == 0 ? -0.0 : -(double)acc) : (double)acc;
            }
            var slice = buf.Slice(start, numLen);
            if (Utf8Parser.TryParse(slice, out double val, out int consumed) && consumed == numLen)
                return val;
            return double.Parse(Encoding.ASCII.GetString(slice), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
    }

    // ------------------------------------------------------------------ direct UTF-8 serializer

    [ThreadStatic] private static ArrayBufferWriter<byte>? t_cachedWriter;

    public static byte[] ToUtf8Bytes(Realm realm, JsValue value, long maxOutputBytes)
    {
        var abw = t_cachedWriter;
        if (abw != null) { t_cachedWriter = null; abw.ResetWrittenCount(); }
        else abw = new ArrayBufferWriter<byte>(4096);
        try
        {
            Write(realm, value, abw, maxOutputBytes);
            return abw.WrittenSpan.ToArray();
        }
        finally
        {
            if (abw.Capacity <= 512 * 1024) { abw.ResetWrittenCount(); t_cachedWriter = abw; }
        }
    }

    public static void Write(Realm realm, JsValue value, IBufferWriter<byte> writer, long maxOutputBytes)
    {
        var st = new Utf8WriterState(realm, writer, maxOutputBytes);
        try
        {
            if (!st.SerializeRoot(value))
                throw new JsConversionException("$", "Value has no JSON representation");
            st.Flush();
        }
        finally { st.Release(); }
    }

    private sealed class Utf8WriterState
    {
        private const int StageSize = 8192;
        [ThreadStatic] private static byte[]? t_stage;

        private readonly Realm _realm;
        private readonly IBufferWriter<byte> _writer;
        private readonly long _maxOutput;
        private byte[] _buf;
        private int _pos;
        private long _flushedBytes;
        private long _chargedBytes;
        private readonly List<JsObject> _stack = new();
        private int _protoEpoch = -1;
        private bool _objectProtoHasToJson, _arrayProtoHasToJson;

        public Utf8WriterState(Realm realm, IBufferWriter<byte> writer, long maxOutput)
        {
            _realm = realm;
            _writer = writer;
            _maxOutput = maxOutput;
            var stage = t_stage;
            if (stage != null) { t_stage = null; _buf = stage; }
            else _buf = new byte[StageSize];
        }

        public void Release()
        {
            if (_buf.Length == StageSize) t_stage = _buf;
        }

        public void Flush()
        {
            if (_pos > 0)
            {
                var span = _writer.GetSpan(_pos);
                _buf.AsSpan(0, _pos).CopyTo(span);
                _writer.Advance(_pos);
                _flushedBytes += _pos;
                _pos = 0;
            }
            CheckOutputBudget(0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Ensure(int needed)
        {
            if (_pos + needed > _buf.Length) FlushOrGrow(needed);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void FlushOrGrow(int needed)
        {
            if (_pos > 0)
            {
                var span = _writer.GetSpan(_pos);
                _buf.AsSpan(0, _pos).CopyTo(span);
                _writer.Advance(_pos);
                _flushedBytes += _pos;
                _pos = 0;
            }
            CheckOutputBudget(needed);
            if (needed > _buf.Length)
                _buf = new byte[Math.Max(StageSize, needed)];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CheckOutputBudget(long extra)
        {
            long total = _flushedBytes + _pos + extra;
            if (total - _chargedBytes >= 4096)
            {
                _realm.ChargeOutput(total - _chargedBytes);
                _chargedBytes = total;
            }
            if (total > _maxOutput)
                ThrowOutputLimit(total);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ThrowOutputLimit(long total) =>
            throw new JsTerminationException(TerminationKind.OutputBytes, $"JSON output exceeded its limit of {_maxOutput} UTF-8 bytes.", total, _maxOutput);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteByte(byte b) { Ensure(1); _buf[_pos++] = b; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteBytes(ReadOnlySpan<byte> bytes)
        {
            Ensure(bytes.Length);
            bytes.CopyTo(_buf.AsSpan(_pos));
            _pos += bytes.Length;
        }

        private JsValue GetToJson(JsObject o, JsValue value)
        {
            var realm = _realm;
            if (_protoEpoch != realm.ProtoEpoch)
            {
                _protoEpoch = realm.ProtoEpoch;
                _objectProtoHasToJson = realm.ObjectPrototype.HasProperty("toJSON");
                _arrayProtoHasToJson = realm.ArrayPrototype.HasProperty("toJSON");
            }
            if (o.Dict == null && !o.IsExotic && o.Shape.Role == ProtoRole.RealmObjectPrototype && !_objectProtoHasToJson)
            {
                if (o.Shape.IndexOf("toJSON") < 0) return JsValue.Undefined;
            }
            else if (o is JsArray arr && arr.Dict == null && arr.Shape.Role == ProtoRole.RealmArrayPrototype && !_arrayProtoHasToJson)
            {
                if (arr.Shape.Count == 0) return JsValue.Undefined;
            }
            return o.Get("toJSON", value);
        }

        public bool SerializeRoot(JsValue value) => SerializeValue(value, key: "", index: 0, writeKey: false, needComma: false);

        private bool SerializeValue(JsValue value, string? key, uint index, bool writeKey, bool needComma)
        {
            var realm = _realm;
            realm.Vm.Tick();
            if (value.IsObject)
            {
                var toJson = GetToJson(value.AsObjectUnchecked, value);
                if (toJson.IsFunction) value = realm.Vm.Call(toJson, value, new[] { new JsValue(key ?? PropertyKey.IndexToString(index)) });
            }
            else if (value.IsBigInt)
            {
                var toJson = realm.BigIntPrototype.Get("toJSON", value);
                if (toJson.IsFunction) value = realm.Vm.Call(toJson, value, new[] { new JsValue(key ?? PropertyKey.IndexToString(index)) });
            }
            if (value.Ref is JsRawJson raw)
            {
                if (writeKey) EmitPropPrefix(key!, needComma);
                var rawStr = raw.Get("rawJSON").AsStringUnchecked;
                WriteUtf8Raw(rawStr);
                return true;
            }
            if (value.IsObject)
            {
                switch (value.Ref)
                {
                    case JsPrimitiveWrapper w when w.Value.IsNumber: value = new JsValue(Operations.ToNumber(realm, value)); break;
                    case JsStringObject: value = new JsValue(Operations.ToString(realm, value)); break;
                    case JsPrimitiveWrapper w when w.Value.IsBoolean: value = w.Value; break;
                    case JsPrimitiveWrapper w when w.Value.IsBigInt: value = w.Value; break;
                }
            }
            switch (value.Tag)
            {
                case JsTag.Null:
                    if (writeKey) EmitPropPrefix(key!, needComma);
                    WriteBytes("null"u8);
                    return true;
                case JsTag.Boolean:
                    if (writeKey) EmitPropPrefix(key!, needComma);
                    WriteBytes(value.IsTrue ? "true"u8 : "false"u8);
                    return true;
                case JsTag.String:
                    if (writeKey) EmitPropPrefix(key!, needComma);
                    WriteQuoted(value.AsStringUnchecked);
                    return true;
                case JsTag.Number:
                    if (writeKey) EmitPropPrefix(key!, needComma);
                    WriteNumber(value.Num);
                    return true;
                case JsTag.BigInt:
                    throw JsErrors.TypeError(realm, "Do not know how to serialize a BigInt");
                case JsTag.Object:
                    if (value.Ref is JsFunctionObject) return false;
                    if (writeKey) EmitPropPrefix(key!, needComma);
                    if (ArrayBuiltins.IsArray(realm, value)) SerializeArray(value.AsObjectUnchecked);
                    else SerializeObject(value.AsObjectUnchecked);
                    return true;
                default:
                    return false;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EmitPropPrefix(string key, bool needComma)
        {
            if (needComma) WriteByte((byte)',');
            WriteQuoted(key);
            WriteByte((byte)':');
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteNumber(double d)
        {
            if (double.IsFinite(d))
            {
                Ensure(32);
                int written = NumberFormatting.FormatFiniteUtf8(d, _buf.AsSpan(_pos));
                _pos += written;
            }
            else WriteBytes("null"u8);
            CheckOutputBudget(0);
        }

        private void WriteUtf8Raw(string s)
        {
            int maxBytes = Encoding.UTF8.GetMaxByteCount(s.Length);
            CheckOutputBudget(s.Length);
            if (maxBytes <= StageSize)
            {
                Ensure(maxBytes);
                _pos += Encoding.UTF8.GetBytes(s, _buf.AsSpan(_pos));
            }
            else
            {
                Flush();
                var span = _writer.GetSpan(maxBytes);
                int w = Encoding.UTF8.GetBytes(s, span);
                _writer.Advance(w);
                _flushedBytes += w;
            }
            CheckOutputBudget(0);
        }

        private void WriteQuoted(string s)
        {
            var span = s.AsSpan();
            // Fast path: pure printable ASCII without '"' or '\\' -> single SIMD-accelerated ASCII copy!
            if (span.IndexOfAnyExcept(SafeAsciiStringChars) < 0)
            {
                int need = span.Length + 2;
                CheckOutputBudget(need);
                if (need <= StageSize)
                {
                    Ensure(need);
                    _buf[_pos++] = (byte)'"';
                    if (span.Length > 0) _pos += Encoding.ASCII.GetBytes(span, _buf.AsSpan(_pos));
                    _buf[_pos++] = (byte)'"';
                }
                else
                {
                    Flush();
                    var dst = _writer.GetSpan(need);
                    dst[0] = (byte)'"';
                    Encoding.ASCII.GetBytes(span, dst.Slice(1));
                    dst[1 + span.Length] = (byte)'"';
                    _writer.Advance(need);
                    _flushedBytes += need;
                    CheckOutputBudget(0);
                }
                return;
            }
            WriteByte((byte)'"');
            int segStart = 0;
            for (int i = 0; i < span.Length; i++)
            {
                char c = span[i];
                if (c < 0x20 || c == '"' || c == '\\')
                {
                    if (i > segStart) WriteUtf8RawSpan(span.Slice(segStart, i - segStart));
                    switch (c)
                    {
                        case '"': WriteBytes("\\\""u8); break;
                        case '\\': WriteBytes("\\\\"u8); break;
                        case '\b': WriteBytes("\\b"u8); break;
                        case '\f': WriteBytes("\\f"u8); break;
                        case '\n': WriteBytes("\\n"u8); break;
                        case '\r': WriteBytes("\\r"u8); break;
                        case '\t': WriteBytes("\\t"u8); break;
                        default: WriteUnicodeEscape(c); break;
                    }
                    segStart = i + 1;
                }
                else if (char.IsSurrogate(c))
                {
                    bool paired = char.IsHighSurrogate(c) ? i + 1 < span.Length && char.IsLowSurrogate(span[i + 1]) : i > 0 && char.IsHighSurrogate(span[i - 1]);
                    if (!paired)
                    {
                        if (i > segStart) WriteUtf8RawSpan(span.Slice(segStart, i - segStart));
                        WriteUnicodeEscape(c);
                        segStart = i + 1;
                    }
                }
            }
            if (span.Length > segStart) WriteUtf8RawSpan(span.Slice(segStart));
            WriteByte((byte)'"');
            CheckOutputBudget(0);
        }

        private void WriteUtf8RawSpan(ReadOnlySpan<char> span)
        {
            int maxBytes = Encoding.UTF8.GetMaxByteCount(span.Length);
            if (maxBytes <= StageSize)
            {
                Ensure(maxBytes);
                _pos += Encoding.UTF8.GetBytes(span, _buf.AsSpan(_pos));
            }
            else
            {
                Flush();
                var dst = _writer.GetSpan(maxBytes);
                int w = Encoding.UTF8.GetBytes(span, dst);
                _writer.Advance(w);
                _flushedBytes += w;
            }
            CheckOutputBudget(0);
        }

        private void WriteUnicodeEscape(char c)
        {
            Ensure(6);
            int v = c;
            _buf[_pos++] = (byte)'\\';
            _buf[_pos++] = (byte)'u';
            _buf[_pos++] = HexChar((v >> 12) & 0xF);
            _buf[_pos++] = HexChar((v >> 8) & 0xF);
            _buf[_pos++] = HexChar((v >> 4) & 0xF);
            _buf[_pos++] = HexChar(v & 0xF);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte HexChar(int n) => (byte)(n < 10 ? '0' + n : 'a' + (n - 10));

        private void Enter(JsObject o)
        {
            foreach (var s in _stack)
                if (ReferenceEquals(s, o)) throw JsErrors.TypeError(_realm, "Converting circular structure to JSON");
            _stack.Add(o);
            _realm.Vm.EnterNative();
        }

        private void Exit()
        {
            _stack.RemoveAt(_stack.Count - 1);
            _realm.Vm.ExitNative();
        }

        private void SerializeObject(JsObject o)
        {
            Enter(o);
            try
            {
                WriteByte((byte)'{');
                bool any = false;
                if (!o.IsExotic && o.Dict == null && !o.Shape.HasIndexKeys && !o.Shape.HasSymbolKeys && !o.Shape.HasAccessors)
                {
                    var shape = o.Shape;
                    for (int i = 0; i < shape.Count; i++)
                    {
                        if ((shape.Flags[i] & PropFlags.Enumerable) == 0) continue;
                        var key = (string)shape.Keys[i].Value;
                        var v = ReferenceEquals(o.Shape, shape) ? o.Slots[i] : o.Get(key);
                        if (SerializeValue(v, key, 0, writeKey: true, needComma: any)) any = true;
                    }
                }
                else
                {
                    var self = JsValue.FromObject(o);
                    var pk = new List<PropertyKey>();
                    o.OwnPropertyKeys(pk);
                    foreach (var k in pk)
                    {
                        if (k.Value is not string s || !o.GetOwnProperty(k, out var d) || !d.Enumerable) continue;
                        var v = o.Get(k, self);
                        if (SerializeValue(v, s, 0, writeKey: true, needComma: any)) any = true;
                    }
                }
                WriteByte((byte)'}');
                CheckOutputBudget(0);
            }
            finally { Exit(); }
        }

        private void SerializeArray(JsObject o)
        {
            Enter(o);
            try
            {
                long len = Operations.LengthOfArrayLike(_realm, o);
                WriteByte((byte)'[');
                var self = JsValue.FromObject(o);
                for (long i = 0; i < len; i++)
                {
                    CheckOutputBudget(0);
                    _realm.Vm.Tick();
                    if (i > 0) WriteByte((byte)',');
                    JsValue v;
                    if (!(o is JsArray da && da.TryGetElement((uint)i, out v))) v = o.GetIndex((uint)i, self);
                    if (!SerializeValue(v, key: null, (uint)i, writeKey: false, needComma: false))
                        WriteBytes("null"u8);
                }
                WriteByte((byte)']');
                CheckOutputBudget(0);
            }
            finally { Exit(); }
        }
    }
}
