using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jaunt.Runtime;

namespace Jaunt;

/// <summary>
/// An explicit root execution scope: holds the engine's exclusive right and one shared budget (deadline,
/// work, output) for every operation performed through it. Call <see cref="Complete"/> to run the final
/// checkpoint; results should be published only after it succeeds. <see cref="Dispose"/> never runs JS.
/// </summary>
public sealed class JsExecution : IDisposable, IAsyncDisposable
{
    private readonly JsEngine _engine;
    private readonly JsEngine.RootState _root;
    private bool _completed;
    private bool _disposed;
    private int _busy;

    internal JsExecution(JsEngine engine, JsEngine.RootState root)
    {
        _engine = engine;
        _root = root;
    }

    /// <summary>The engine this scope executes in.</summary>
    public JsEngine Engine => _engine;

    private void Enter()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(JsExecution));
        if (_completed) throw new InvalidOperationException("The execution scope has already been completed.");
        if (_engine.IsFaulted) throw new JsEngineFaultedException("Faulted", "The engine is faulted.");
        if (Interlocked.Exchange(ref _busy, 1) != 0) throw new InvalidOperationException("Operations of one JsExecution scope must not run concurrently.");
    }

    private void Exit() => Volatile.Write(ref _busy, 0);

    private Exception Map(Exception ex) => _engine.MapException(ex, _root);

    /// <summary>Evaluates source within this scope.</summary>
    public JsValue Evaluate(string source)
    {
        Enter();
        try
        {
            var t = JsCompiler.Compile(source, _engine.Options.CompileOptions, isModule: false, _root.Token, vm: _engine.Vm);
            return _engine.RunScriptTemplate(t, oneShot: true);
        }
        catch (Exception ex) when (ex is not JsCompileException) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Evaluates a compiled script within this scope.</summary>
    public JsValue Evaluate(JsScript script)
    {
        Enter();
        try { return _engine.RunScriptTemplate(script.Template, oneShot: false); }
        catch (Exception ex) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Invokes a function within this scope.</summary>
    public JsValue Invoke(JsFunction function, params JsValue[] args) => InvokeFunction(function, args);

#if NET10_0_OR_GREATER
    /// <summary>Invokes a function within this scope; inline arguments need no array allocation.</summary>
    [OverloadResolutionPriority(1)]
    public JsValue Invoke(JsFunction function, params ReadOnlySpan<JsValue> args) => InvokeFunction(function, args);
#endif

    private JsValue InvokeFunction(JsFunction function, ReadOnlySpan<JsValue> args)
    {
        function.Check(_engine);
        foreach (var a in args) _engine.EnsureOwned(a, nameof(args));
        Enter();
        try { return function.Target.Call(JsValue.Undefined, args); }
        catch (Exception ex) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Reads a live export and invokes it within this scope.</summary>
    public JsValue Invoke(JsExport export, params JsValue[] args) => InvokeExport(export, args);

#if NET10_0_OR_GREATER
    /// <summary>Reads a live export and invokes it; inline arguments need no array allocation.</summary>
    [OverloadResolutionPriority(1)]
    public JsValue Invoke(JsExport export, params ReadOnlySpan<JsValue> args) => InvokeExport(export, args);
#endif

    private JsValue InvokeExport(JsExport export, ReadOnlySpan<JsValue> args)
    {
        export.Check(_engine);
        foreach (var a in args) _engine.EnsureOwned(a, nameof(args));
        Enter();
        try { return _engine.Vm.CallValue(export.Read(), JsValue.Undefined, args); }
        catch (Exception ex) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Reads an export's current function object within this scope.</summary>
    public JsFunction GetFunction(JsModuleInstance instance, string name)
    {
        Enter();
        try { return instance.GetFunction(name); }
        finally { Exit(); }
    }

    /// <summary>Invokes asynchronously and awaits the result (scope must use <see cref="JsExecutionMode.Async"/>).</summary>
    public async ValueTask<JsValue> InvokeAsync(JsFunction function, params JsValue[] args)
    {
        function.Check(_engine);
        var snapshot = (JsValue[])args.Clone();
        foreach (var a in snapshot) _engine.EnsureOwned(a, nameof(args));
        RequireAsync();
        Enter();
        try
        {
            var r = function.Target.Call(JsValue.Undefined, snapshot);
            return await _engine.AwaitInRootAsync(r, _root).ConfigureAwait(false);
        }
        catch (Exception ex) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Invokes a live export asynchronously and awaits the result.</summary>
    public async ValueTask<JsValue> InvokeAsync(JsExport export, params JsValue[] args)
    {
        export.Check(_engine);
        var snapshot = (JsValue[])args.Clone();
        foreach (var a in snapshot) _engine.EnsureOwned(a, nameof(args));
        RequireAsync();
        Enter();
        try
        {
            var r = _engine.Vm.CallValue(export.Read(), JsValue.Undefined, snapshot);
            return await _engine.AwaitInRootAsync(r, _root).ConfigureAwait(false);
        }
        catch (Exception ex) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Awaits a promise obtained earlier in this scope.</summary>
    public async ValueTask<JsValue> AwaitAsync(JsValue promiseOrValue)
    {
        _engine.EnsureOwned(promiseOrValue, nameof(promiseOrValue));
        RequireAsync();
        Enter();
        try { return await _engine.AwaitInRootAsync(promiseOrValue, _root).ConfigureAwait(false); }
        catch (Exception ex) { throw Map(ex); }
        finally { Exit(); }
    }

    private void RequireAsync()
    {
        if (_root.Mode != JsExecutionMode.Async)
            throw new InvalidOperationException("Async operations require JsExecutionOptions.Mode = JsExecutionMode.Async.");
    }

    // ------------------------------------------------------------------ JSON channel

    /// <summary>Parses JSON text (full validation; budgeted).</summary>
    public JsValue ParseJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        Enter();
        try { return JsonBuiltins.Parse(_engine.Realm, json, maxDepth: 512); }
        catch (Exception ex) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Parses UTF-8 JSON directly without intermediate UTF-16 string transcoding. The engine takes its own copy; the caller may reuse the buffer afterwards.</summary>
    public JsValue ParseJson(ReadOnlySpan<byte> utf8Json)
    {
        Enter();
        try { return JsonUtf8.Parse(_engine.Realm, utf8Json, maxDepth: 512); }
        catch (Exception ex) when (ex is not JsConversionException) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>
    /// Serializes with <c>JSON.stringify</c> semantics (toJSON/getters run inside this scope's budget) directly into an
    /// independent UTF-8 array without intermediate UTF-16 string allocation. Values without a JSON representation (e.g. undefined) are an error.
    /// </summary>
    public byte[] ToJsonUtf8(JsValue value)
    {
        _engine.EnsureOwned(value, nameof(value));
        Enter();
        try { return JsonUtf8.ToUtf8Bytes(_engine.Realm, value, _root.MaxOutputBytes); }
        catch (Exception ex) when (ex is not JsConversionException) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Serializes with <c>JSON.stringify</c> semantics to a string.</summary>
    public string ToJsonString(JsValue value)
    {
        _engine.EnsureOwned(value, nameof(value));
        Enter();
        try
        {
            // the serializer stops early once the output has more UTF-16 units than the budget (a lower bound of its
            // UTF-8 size); the exact UTF-8 size is checked on the result
            var s = JsonBuiltins.Stringify(_engine.Realm, value, JsValue.Undefined, JsValue.Undefined, _root.MaxOutputBytes);
            if (s == null) throw new JsConversionException("$", "Value has no JSON representation");
            long bytes = s.Length > _root.MaxOutputBytes / 3 ? Encoding.UTF8.GetByteCount(s) : s.Length;
            if (bytes > _root.MaxOutputBytes)
                throw new JsTerminationException(TerminationKind.OutputBytes, $"JSON output exceeded its limit of {_root.MaxOutputBytes} UTF-8 bytes.", bytes, _root.MaxOutputBytes);
            return s;
        }
        catch (Exception ex) when (ex is not JsConversionException) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Writes UTF-8 JSON directly to a buffer writer without intermediate string or byte[] allocations. On failure the writer may contain partial output.</summary>
    public void WriteJson(JsValue value, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        _engine.EnsureOwned(value, nameof(value));
        Enter();
        try { JsonUtf8.Write(_engine.Realm, value, writer, _root.MaxOutputBytes); }
        catch (Exception ex) when (ex is not JsConversionException) { throw Map(ex); }
        finally { Exit(); }
    }

    // ------------------------------------------------------------------ Bulk binary / TypedArray channel

    /// <summary>Creates a JS <c>Uint8Array</c> populated from <paramref name="data"/> in one bulk copy (budgeted).</summary>
    public JsValue FromBytes(ReadOnlySpan<byte> data)
    {
        Enter();
        try { return new JsConversionContext(_engine.Realm, _root.MaxOutputBytes).CreateUint8Array(data); }
        catch (Exception ex) when (ex is not JsConversionException) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Creates a JS <c>Float64Array</c> populated from <paramref name="data"/> in one bulk copy (budgeted).</summary>
    public JsValue FromFloat64Array(ReadOnlySpan<double> data)
    {
        Enter();
        try { return new JsConversionContext(_engine.Realm, _root.MaxOutputBytes).CreateFloat64Array(data); }
        catch (Exception ex) when (ex is not JsConversionException) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Creates a JS <c>Int32Array</c> populated from <paramref name="data"/> in one bulk copy (budgeted).</summary>
    public JsValue FromInt32Array(ReadOnlySpan<int> data)
    {
        Enter();
        try { return new JsConversionContext(_engine.Realm, _root.MaxOutputBytes).CreateInt32Array(data); }
        catch (Exception ex) when (ex is not JsConversionException) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Reads a JS <c>Uint8Array</c> or <c>ArrayBuffer</c> into a new <c>byte[]</c> in one bulk copy.</summary>
    public byte[] ToBytes(JsValue value)
    {
        _engine.EnsureOwned(value, nameof(value));
        Enter();
        try { return new JsConversionContext(_engine.Realm, _root.MaxOutputBytes).ReadBytes(value); }
        catch (Exception ex) when (ex is not JsConversionException) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Reads a JS <c>Float64Array</c> into a new <c>double[]</c> in one bulk copy.</summary>
    public double[] ToFloat64Array(JsValue value)
    {
        _engine.EnsureOwned(value, nameof(value));
        Enter();
        try { return new JsConversionContext(_engine.Realm, _root.MaxOutputBytes).ReadFloat64Array(value); }
        catch (Exception ex) when (ex is not JsConversionException) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Reads a JS <c>Int32Array</c> into a new <c>int[]</c> in one bulk copy.</summary>
    public int[] ToInt32Array(JsValue value)
    {
        _engine.EnsureOwned(value, nameof(value));
        Enter();
        try { return new JsConversionContext(_engine.Realm, _root.MaxOutputBytes).ReadInt32Array(value); }
        catch (Exception ex) when (ex is not JsConversionException) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Copies a JS <c>Float64Array</c> directly into caller-provided <paramref name="destination"/> with zero heap allocation; returns elements copied.</summary>
    public int CopyFloat64Array(JsValue value, Span<double> destination)
    {
        _engine.EnsureOwned(value, nameof(value));
        Enter();
        try
        {
            if (value.Ref is not JsTypedArray ta || ta.Kind != TypedKind.Float64)
                throw new JsConversionException("$", $"Expected a Float64Array but found {value.TypeName}");
            if (ta.IsOutOfBounds) throw new JsConversionException("$", "Float64Array is detached or out of bounds");
            int len = ta.Length;
            if (destination.Length < len) throw new ArgumentException($"Destination span length {destination.Length} is smaller than Float64Array length {len}.", nameof(destination));
            var src = ta.Buffer.Data.AsSpan(ta.ByteOffset, len * sizeof(double));
            if (BitConverter.IsLittleEndian) System.Runtime.InteropServices.MemoryMarshal.Cast<byte, double>(src).CopyTo(destination);
            else for (int i = 0; i < len; i++) destination[i] = System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(src.Slice(i * 8, 8));
            return len;
        }
        catch (Exception ex) when (ex is not JsConversionException and not ArgumentException) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Copies a JS <c>Uint8Array</c> or <c>ArrayBuffer</c> directly into caller-provided <paramref name="destination"/> with zero heap allocation; returns bytes copied.</summary>
    public int CopyBytes(JsValue value, Span<byte> destination)
    {
        _engine.EnsureOwned(value, nameof(value));
        Enter();
        try
        {
            ReadOnlySpan<byte> src;
            if (value.Ref is JsTypedArray ta && ta.Kind is TypedKind.Uint8 or TypedKind.Uint8Clamped or TypedKind.Int8)
            {
                if (ta.IsOutOfBounds) throw new JsConversionException("$", "TypedArray is detached or out of bounds");
                src = ta.Buffer.Data.AsSpan(ta.ByteOffset, ta.Length);
            }
            else if (value.Ref is JsArrayBuffer ab)
            {
                if (ab.Detached) throw new JsConversionException("$", "ArrayBuffer is detached");
                src = ab.Data.AsSpan(0, ab.ByteLength);
            }
            else throw new JsConversionException("$", $"Expected a Uint8Array or ArrayBuffer but found {value.TypeName}");
            if (destination.Length < src.Length) throw new ArgumentException($"Destination span length {destination.Length} is smaller than buffer length {src.Length}.", nameof(destination));
            src.CopyTo(destination);
            return src.Length;
        }
        catch (Exception ex) when (ex is not JsConversionException and not ArgumentException) { throw Map(ex); }
        finally { Exit(); }
    }

    // ------------------------------------------------------------------ DTO channel

    /// <summary>Maps a CLR value to JS data through an explicit descriptor.</summary>
    public JsValue FromObject<T>(T value, JsTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        Enter();
        try { return typeInfo.Write(new JsConversionContext(_engine.Realm, _root.MaxOutputBytes), value); }
        catch (Exception ex) when (ex is not JsConversionException) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>Maps JS data to a new CLR value (data-only: no getters, proxies, functions or promises).</summary>
    public T ToObject<T>(JsValue value, JsTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        _engine.EnsureOwned(value, nameof(value));
        Enter();
        try { return typeInfo.Read(new JsConversionContext(_engine.Realm, _root.MaxOutputBytes), value); }
        catch (Exception ex) when (ex is not JsConversionException) { throw Map(ex); }
        finally { Exit(); }
    }

    // ------------------------------------------------------------------ completion

    /// <summary>
    /// Final checkpoint: drains ready jobs, reports unhandled rejections and verifies that no external host
    /// operation is still pending (otherwise <c>UnjoinedAsyncWork</c> faults the engine).
    /// </summary>
    public void Complete()
    {
        Enter();
        try
        {
            _engine.CheckpointRoot(_root);
            _engine.CloseRoot(_root, requireNoPendingWork: true);
            _completed = true;
        }
        catch (Exception ex) when (ex is not JsEngineFaultedException) { throw Map(ex); }
        finally { Exit(); }
    }

    /// <summary>
    /// Releases the scope. Does not run JS. Abandoning an incomplete scope cancels its host work; if host work
    /// was still pending the engine is faulted.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_completed && !_engine.IsFaulted)
        {
            bool pending = false;
            foreach (var op in _root.PendingOps) if (!op.Completed) { pending = true; break; }
            if (pending) _engine.Fault(new JsTerminationException(TerminationKind.UnjoinedAsyncWork, "Execution scope abandoned with pending host work."));
        }
        _engine.EndRoot(_root);
    }

    /// <inheritdoc cref="Dispose"/>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }
}

public sealed partial class JsEngine
{
    /// <summary>Parses JSON into a JS value owned by this engine (own budget).</summary>
    public JsValue ParseJson(string json)
    {
        using var ex = BeginExecution();
        var v = ex.ParseJson(json);
        ex.Complete();
        return v;
    }

    /// <summary>Serializes a value with JSON.stringify semantics into UTF-8 (own budget).</summary>
    public byte[] ToJsonUtf8(JsValue value)
    {
        using var ex = BeginExecution();
        var b = ex.ToJsonUtf8(value);
        ex.Complete();
        return b;
    }

    /// <summary>Serializes a value with JSON.stringify semantics (own budget).</summary>
    public string ToJsonString(JsValue value)
    {
        using var ex = BeginExecution();
        var s = ex.ToJsonString(value);
        ex.Complete();
        return s;
    }
}
