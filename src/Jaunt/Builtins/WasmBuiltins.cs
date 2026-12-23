using System;
using System.Collections.Generic;
using Jaunt.Runtime;

namespace Jaunt.Runtime;

internal static class WasmBuiltins
{
    internal static void Setup(Realm r)
    {
        var objectProto = r.ObjectPrototype;
        var moduleProto = new JsObject(r, objectProto); var instanceProto = new JsObject(r, objectProto);
        var memoryProto = new JsObject(r, objectProto); var tableProto = new JsObject(r, objectProto); var globalProto = new JsObject(r, objectProto);
        r.Getter(instanceProto, "exports", "exports", static (in NativeArgs a) => a.This.Ref is JsWasmInstance i ? JsValue.FromObject(i.Exports) : throw JsErrors.TypeError(a.Realm, "incompatible WebAssembly.Instance receiver"));
        r.Getter(memoryProto, "buffer", "buffer", static (in NativeArgs a) => a.This.Ref is JsWasmMemory m ? JsValue.FromObject(m.Buffer) : throw JsErrors.TypeError(a.Realm,"incompatible WebAssembly.Memory receiver"));
        r.Method(memoryProto, "grow", 1, static (in NativeArgs a) => a.This.Ref is JsWasmMemory m ? WasmMemoryGrow(a.Realm,m,a[0]) : throw JsErrors.TypeError(a.Realm,"incompatible WebAssembly.Memory receiver"));
        r.Getter(tableProto, "length", "length", static (in NativeArgs a) => a.This.Ref is JsWasmTable t ? new JsValue(t.Items.Count) : throw JsErrors.TypeError(a.Realm,"incompatible WebAssembly.Table receiver"));
        r.Method(tableProto, "get", 1, static (in NativeArgs a) => a.This.Ref is JsWasmTable t ? WasmTableGet(a.Realm,t,a[0]) : throw JsErrors.TypeError(a.Realm,"incompatible WebAssembly.Table receiver"));
        r.Method(tableProto, "set", 2, static (in NativeArgs a) => a.This.Ref is JsWasmTable t ? WasmTableSet(a.Realm,t,a[0],a[1]) : throw JsErrors.TypeError(a.Realm,"incompatible WebAssembly.Table receiver"));
        r.Method(tableProto, "grow", 1, static (in NativeArgs a) => a.This.Ref is JsWasmTable t ? WasmTableGrow(a.Realm,t,a[0]) : throw JsErrors.TypeError(a.Realm,"incompatible WebAssembly.Table receiver"));
        r.Getter(globalProto, "value", "value", static (in NativeArgs a) => a.This.Ref is JsWasmGlobal g ? g.Value : throw JsErrors.TypeError(a.Realm,"incompatible WebAssembly.Global receiver"), static (in NativeArgs a) => { if(a.This.Ref is not JsWasmGlobal g)throw JsErrors.TypeError(a.Realm,"incompatible WebAssembly.Global receiver");g.Set(a[0]);return JsValue.Undefined; });
        r.Method(globalProto, "valueOf", 0, static (in NativeArgs a) => a.This.Ref is JsWasmGlobal g ? g.Value : throw JsErrors.TypeError(a.Realm,"incompatible WebAssembly.Global receiver"));
        var moduleCtor = r.Constructor("Module", 1, (in NativeArgs a) =>
        {
            if (!a.IsConstruct) throw JsErrors.TypeError(a.Realm, "WebAssembly.Module requires new");
            try
            {
                var bytes = ReadBytes(a.Realm, a[0]);
                return JsValue.FromObject(new JsWasmModule(a.Realm, WasmModuleData.Decode(bytes), moduleProto));
            }
            catch (JsThrowException) { throw; }
            catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or IndexOutOfRangeException)
            { throw JsErrors.SyntaxError(a.Realm, ex.Message); }
        }, moduleProto);
        r.DefineGlobal("WebAssembly", JsValue.FromObject(new JsObject(r, objectProto)));
        var wasm = r.GlobalObject.Get("WebAssembly").AsObjectUnchecked;
        wasm.DefineHidden("Module", JsValue.FromObject(moduleCtor));
        r.Method(moduleCtor, "exports", 1, static (in NativeArgs a) => ModuleDescriptors(a, exports: true));
        r.Method(moduleCtor, "imports", 1, static (in NativeArgs a) => ModuleDescriptors(a, exports: false));
        var instanceCtor = r.Constructor("Instance", 1, (in NativeArgs a) =>
        {
            if (!a.IsConstruct) throw JsErrors.TypeError(a.Realm, "WebAssembly.Instance requires new");
            if (a[0].Ref is not JsWasmModule mod) throw JsErrors.TypeError(a.Realm, "argument must be a WebAssembly.Module");
            return JsValue.FromObject(CreateInstance(a.Realm, mod, a[1], instanceProto, memoryProto));
        }, instanceProto);
        wasm.DefineHidden("Instance", JsValue.FromObject(instanceCtor));
        wasm.DefineHidden("Memory", JsValue.FromObject(r.Constructor("Memory", 1, (in NativeArgs a) => CreateMemory(a, memoryProto), memoryProto)));
        wasm.DefineHidden("Table", JsValue.FromObject(r.Constructor("Table", 1, (in NativeArgs a) => CreateTable(a, tableProto), tableProto)));
        wasm.DefineHidden("Global", JsValue.FromObject(r.Constructor("Global", 1, (in NativeArgs a) => CreateGlobal(a, globalProto), globalProto)));
        r.Method(wasm, "validate", 1, static (in NativeArgs a) =>
        {
            try { WasmModuleData.Decode(ReadBytes(a.Realm, a[0])); return JsValue.True; }
            catch (JsThrowException) { throw; }
            catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or IndexOutOfRangeException) { return JsValue.False; }
        });
        r.Method(wasm, "compile", 1, (in NativeArgs a) =>
        {
            var promise = new JsPromise(a.Realm, a.Realm.Ensure(IntrinsicGroup.Promise).PromisePrototype);
            try
            {
                var bytes = ReadBytes(a.Realm, a[0]);
                promise.Fulfill(JsValue.FromObject(new JsWasmModule(a.Realm, WasmModuleData.Decode(bytes), moduleProto)));
            }
            catch (JsThrowException ex) { promise.RejectWith(ex.Value); }
            catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or IndexOutOfRangeException)
            { promise.RejectWith(JsErrors.SyntaxError(a.Realm, ex.Message).Value); }
            return JsValue.FromObject(promise);
        });
        r.Method(wasm, "instantiate", 2, (in NativeArgs a) =>
        {
            var promise = new JsPromise(a.Realm, a.Realm.Ensure(IntrinsicGroup.Promise).PromisePrototype);
            try
            {
                if (a[0].Ref is JsWasmModule m)
                {
                    promise.Fulfill(JsValue.FromObject(CreateInstance(a.Realm, m, a[1], instanceProto, memoryProto)));
                }
                else
                {
                    var mod = new JsWasmModule(a.Realm, WasmModuleData.Decode(ReadBytes(a.Realm, a[0])), moduleProto);
                    var inst = CreateInstance(a.Realm, mod, a[1], instanceProto, memoryProto);
                    var result = new JsObject(a.Realm, a.Realm.ObjectPrototype);
                    result.CreateDataProperty("module", JsValue.FromObject(mod));
                    result.CreateDataProperty("instance", JsValue.FromObject(inst));
                    promise.Fulfill(JsValue.FromObject(result));
                }
            }
            catch (JsThrowException ex) { promise.RejectWith(ex.Value); }
            catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or IndexOutOfRangeException)
            { promise.RejectWith(JsErrors.SyntaxError(a.Realm, ex.Message).Value); }
            return JsValue.FromObject(promise);
        });
        r.Method(wasm, "instantiateStreaming", 2, (in NativeArgs a) =>
        {
            var realm = a.Realm; var importsArg = a[1];
            var p = new JsPromise(realm, realm.Ensure(IntrinsicGroup.Promise).PromisePrototype);
            try
            {
                if (!a[0].IsObject) throw JsErrors.TypeError(a.Realm, "response object required");
                var response = a[0].AsObjectUnchecked;
                if (response.HasProperty("arrayBuffer"))
                {
                    var method = response.Get("arrayBuffer", a[0]); if (!method.IsFunction) throw JsErrors.TypeError(a.Realm, "response.arrayBuffer is not callable");
                    var bytes = a.Realm.Vm.Call(method, a[0], ReadOnlySpan<JsValue>.Empty);
                    if (bytes.Ref is JsPromise bytePromise)
                    {
                        if (bytePromise.State == PromiseState.Fulfilled) bytes = bytePromise.Result;
                        else if (bytePromise.State == PromiseState.Rejected) { p.RejectWith(bytePromise.Result); return JsValue.FromObject(p); }
                        else
                        {
                            var fulfill = new JsBuiltin(a.Realm, "", 1, (in NativeArgs x) => { try { FulfillStreaming(realm,p,x[0],importsArg,moduleProto,instanceProto,memoryProto); } catch(JsThrowException ex){p.RejectWith(ex.Value);} catch(Exception ex) when(ex is FormatException or OverflowException or ArgumentException or IndexOutOfRangeException){p.RejectWith(JsErrors.SyntaxError(realm,ex.Message).Value);} return JsValue.Undefined; });
                            var reject = new JsBuiltin(realm, "", 1, (in NativeArgs x) => { p.RejectWith(x[0]); return JsValue.Undefined; });
                            JsValue[] callbacks = [JsValue.FromObject(fulfill), JsValue.FromObject(reject)];
                            realm.Vm.Call(JsValue.FromObject(realm.PromiseThenFunction), bytes, callbacks); return JsValue.FromObject(p);
                        }
                    }
                    FulfillStreaming(realm,p,bytes,importsArg,moduleProto,instanceProto,memoryProto);
                }
                else if (response.HasProperty("bytes")) FulfillStreaming(realm,p,response.Get("bytes",a[0]),importsArg,moduleProto,instanceProto,memoryProto);
                else throw JsErrors.TypeError(a.Realm,"response must provide arrayBuffer()");
            }
            catch (JsThrowException ex) { p.RejectWith(ex.Value); }
            catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or IndexOutOfRangeException) { p.RejectWith(JsErrors.SyntaxError(a.Realm, ex.Message).Value); }
            return JsValue.FromObject(p);
        });
    }

    private static byte[] ReadBytes(Realm r, JsValue v)
    {
        if (v.Ref is JsArrayBuffer buffer) { if (buffer.Detached || buffer.Data.Length > 1_048_576) throw new FormatException("invalid WebAssembly buffer"); return (byte[])buffer.Data.Clone(); }
        if (v.Ref is JsTypedArray ta)
        {
            if (ta.Buffer.Detached || ta.IsOutOfBounds) throw new FormatException("invalid byte view");
            long byteLength = (long)ta.Length * JsTypedArray.ElementSize(ta.Kind);
            if (byteLength > 1_048_576 || (long)ta.ByteOffset + byteLength > ta.Buffer.Data.Length) throw new FormatException("invalid byte view");
            return ta.Buffer.Data.AsSpan(ta.ByteOffset, (int)byteLength).ToArray();
        }
        if (v.Ref is JsArray arr)
        {
            uint len = arr.Length;
            if (len > 1_048_576) throw new FormatException("byte sequence too large");
            var b = new byte[(int)len];
            for (uint i = 0; i < len; i++)
            {
                var x = arr.Get(ArrayBuiltins.Key(i)); double n = Operations.ToNumber(r, x);
                if (!double.IsFinite(n)) throw new FormatException("invalid byte sequence");
                b[i] = unchecked((byte)(int)n);
            }
            return b;
        }
        throw JsErrors.TypeError(r, "WebAssembly bytes must be an ArrayBuffer, TypedArray or byte array");
    }
    private static void FulfillStreaming(Realm r, JsPromise promise, JsValue bytes, JsValue imports, JsObject moduleProto, JsObject instanceProto, JsObject memoryProto)
    {
        var module = new JsWasmModule(r, WasmModuleData.Decode(ReadBytes(r,bytes)), moduleProto);
        var instance = CreateInstance(r,module,imports,instanceProto,memoryProto);
        var result=new JsObject(r,r.ObjectPrototype);
        result.CreateDataProperty("module",JsValue.FromObject(module)); result.CreateDataProperty("instance",JsValue.FromObject(instance)); promise.Fulfill(JsValue.FromObject(result));
    }
    private static JsWasmInstance CreateInstance(Realm r, JsWasmModule module, JsValue imports, JsObject? instanceProto = null, JsObject? memoryProto = null)
    {
        var imported = new JsFunctionObject[module.Data.ImportedFunctionCount]; JsWasmMemory? memory = null;
        for (int i = 0; i < module.Data.Imports.Length; i++)
        {
            var imp = module.Data.Imports[i];
            if (!imports.IsObject) throw JsErrors.TypeError(r, "WebAssembly imports must be an object");
            var ns = imports.AsObjectUnchecked.Get(imp.Module); if (!ns.IsObject) throw JsErrors.TypeError(r, $"missing import module '{imp.Module}'");
            var value = ns.AsObjectUnchecked.Get(imp.Name);
            if (imp.Kind == 0)
            {
                if (value.Ref is not JsFunctionObject fn) throw JsErrors.TypeError(r, $"import '{imp.Module}.{imp.Name}' is not a function");
                var expected = module.Data.Types[imp.TypeIndex];
                if (fn is JsBuiltin && fn.Get("length").IsNumber && (int)fn.Get("length").Num != expected.Parameters.Length) throw JsErrors.TypeError(r, "import function signature mismatch");
                imported[imp.FunctionIndex] = fn;
            }
            else if (imp.Kind == 2)
            {
                if (value.Ref is not JsWasmMemory mem || mem.Buffer.Detached || mem.Maximum > (long)imp.Maximum ||
                    mem.Buffer.ByteLength < (long)imp.Minimum * 65536 || mem.Buffer.ByteLength > (long)imp.Maximum * 65536)
                    throw JsErrors.TypeError(r, $"import '{imp.Module}.{imp.Name}' has incompatible memory");
                memory = mem;
            }
        }
        if (module.Data.HasMemory && memory == null) memory = new JsWasmMemory(r, memoryProto ?? r.ObjectPrototype, (int)module.Data.MemoryMinimum, (int)module.Data.MemoryMaximum);
        var execution = new WasmExecution(r, module.Data, imported, memory);
        var exports = new JsObject(r, r.ObjectPrototype);
        foreach (var e in module.Data.Exports)
        {
            if (e.Kind == 2) { if (memory == null) throw JsErrors.TypeError(r, "memory export without memory"); exports.AddOwnProperty(e.Name, JsValue.FromObject(memory), PropFlags.Enumerable); continue; }
            if (e.Kind != 0) continue;
            int ix = checked((int)e.Index); var f = new JsBuiltin(r, e.Name, module.Data.Types[module.Data.FunctionTypes[ix]].Parameters.Length,
                (in NativeArgs a) =>
                {
                    try { return WasmModuleData.Invoke(execution, ix, a.Args); }
                    catch (JsThrowException) { throw; }
                    catch (Exception ex) when (ex is InvalidOperationException or IndexOutOfRangeException or OverflowException) { throw RuntimeError(r, ex.Message); }
                }, proto: r.FunctionPrototype);
            exports.AddOwnProperty(e.Name, JsValue.FromObject(f), PropFlags.Enumerable);
        }
        return new JsWasmInstance(r, module, exports, execution, instanceProto);
    }
    private static JsValue ModuleDescriptors(in NativeArgs a, bool exports)
    {
        if (a[0].Ref is not JsWasmModule module) throw JsErrors.TypeError(a.Realm, "argument must be a WebAssembly.Module");
        var arr = a.Realm.NewArray();
        if (exports) foreach (var e in module.Data.Exports) { var item = new JsObject(a.Realm, a.Realm.ObjectPrototype); item.CreateDataProperty("name", new JsValue(e.Name)); item.CreateDataProperty("kind", new JsValue(e.Kind == 0 ? "function" : e.Kind == 1 ? "table" : e.Kind == 2 ? "memory" : "global")); arr.Push(JsValue.FromObject(item)); }
        else foreach (var i in module.Data.Imports) { var item = new JsObject(a.Realm, a.Realm.ObjectPrototype); item.CreateDataProperty("module", new JsValue(i.Module)); item.CreateDataProperty("name", new JsValue(i.Name)); item.CreateDataProperty("kind", new JsValue(i.Kind == 0 ? "function" : "memory")); arr.Push(JsValue.FromObject(item)); }
        return JsValue.FromObject(arr);
    }
    private static JsValue WasmMemoryGrow(Realm r,JsWasmMemory m,JsValue value){double d=Operations.ToNumber(r,value);if(!double.IsFinite(d)||d<0||d>int.MaxValue)throw JsErrors.RangeError(r,"memory limit exceeded");int old=m.GrowPages((int)d);if(old<0)throw JsErrors.RangeError(r,"memory limit exceeded");return new JsValue(old);}
    private static int WasmTableIndex(Realm r,JsValue v){double n=Operations.ToNumber(r,v);if(!double.IsFinite(n)||n<0||n>int.MaxValue)throw JsErrors.RangeError(r,"invalid table index");return (int)n;}
    private static JsValue WasmTableGet(Realm r,JsWasmTable t,JsValue value){int i=WasmTableIndex(r,value);if((uint)i>=(uint)t.Items.Count)throw JsErrors.RangeError(r,"table index out of range");return t.Items[i];}
    private static JsValue WasmTableSet(Realm r,JsWasmTable t,JsValue index,JsValue value){int i=WasmTableIndex(r,index);if((uint)i>=(uint)t.Items.Count)throw JsErrors.RangeError(r,"table index out of range");t.Items[i]=value;return JsValue.Undefined;}
    private static JsValue WasmTableGrow(Realm r,JsWasmTable t,JsValue value){int n=WasmTableIndex(r,value);if(t.Items.Count+(long)n>t.Maximum)throw JsErrors.RangeError(r,"table limit exceeded");int old=t.Items.Count;for(int i=0;i<n;i++)t.Items.Add(JsValue.Null);return new JsValue(old);}
    private static int ReadMemoryLimit(Realm r, JsValue v)
    {
        double d = Operations.ToNumber(r, v);
        if (double.IsNaN(d)) throw JsErrors.TypeError(r, "memory limit must be a number");
        double t = Math.Truncate(d);
        if (!double.IsFinite(t) || t < 0 || t > 256) throw JsErrors.RangeError(r, "memory limit exceeded");
        return (int)t;
    }
    private static int ReadTableLimit(Realm r, JsValue v)
    {
        double d = Operations.ToNumber(r, v);
        if (double.IsNaN(d)) throw JsErrors.TypeError(r, "table limit must be a number");
        double t = Math.Truncate(d);
        if (!double.IsFinite(t) || t < 0 || t > 100000) throw JsErrors.RangeError(r, "table limit exceeded");
        return (int)t;
    }
    private static JsValue CreateMemory(in NativeArgs a, JsObject proto)
    {
        if (!a.IsConstruct) throw JsErrors.TypeError(a.Realm, "WebAssembly.Memory requires new");
        if (!a[0].IsObject) throw JsErrors.TypeError(a.Realm, "memory descriptor required");
        var d = a[0].AsObjectUnchecked;
        var initV = d.Get("initial");
        if (initV.IsUndefined) throw JsErrors.TypeError(a.Realm, "memory descriptor requires initial");
        int initial = ReadMemoryLimit(a.Realm, initV);
        var maxV = d.Get("maximum");
        int maximum = maxV.IsUndefined ? 256 : ReadMemoryLimit(a.Realm, maxV);
        if (maximum < initial) throw JsErrors.RangeError(a.Realm, "memory limit exceeded");
        return JsValue.FromObject(new JsWasmMemory(a.Realm, a.Realm.ObjectPrototype, initial, maximum, proto));
    }
    private static JsValue CreateTable(in NativeArgs a, JsObject proto)
    {
        if (!a.IsConstruct) throw JsErrors.TypeError(a.Realm, "WebAssembly.Table requires new");
        if (!a[0].IsObject) throw JsErrors.TypeError(a.Realm, "table descriptor required");
        var d = a[0].AsObjectUnchecked;
        var element = d.Get("element");
        if (!element.IsString || element.AsStringUnchecked != "anyfunc") throw JsErrors.TypeError(a.Realm, "table element type must be 'anyfunc'");
        var initV = d.Get("initial");
        if (initV.IsUndefined) throw JsErrors.TypeError(a.Realm, "table descriptor requires initial");
        int n = ReadTableLimit(a.Realm, initV);
        var maxV = d.Get("maximum");
        int max = maxV.IsUndefined ? 100000 : ReadTableLimit(a.Realm, maxV);
        if (max < n) throw JsErrors.RangeError(a.Realm, "table limit exceeded");
        return JsValue.FromObject(new JsWasmTable(a.Realm, a.Realm.ObjectPrototype, n, max, proto));
    }
    private static JsValue CreateGlobal(in NativeArgs a, JsObject proto)
    {
        if (!a.IsConstruct) throw JsErrors.TypeError(a.Realm, "WebAssembly.Global requires new"); if(!a[0].IsObject)throw JsErrors.TypeError(a.Realm,"global descriptor required"); var d=a[0].AsObjectUnchecked; var valueType=d.Get("value"); if(!valueType.IsString||valueType.AsStringUnchecked is not ("i32" or "i64" or "f32" or "f64"))throw JsErrors.TypeError(a.Realm,"invalid global value type"); bool mutable=d.Get("mutable").IsTrue; return JsValue.FromObject(new JsWasmGlobal(a.Realm,a.Realm.ObjectPrototype,a[1],mutable,proto));
    }
    private static JsThrowException RuntimeError(Realm realm, string message)
    {
        var error = JsError.Create(realm, ErrorKind.Error, message); error.Name = "RuntimeError"; error.DefineHidden("name", new JsValue("RuntimeError")); return new JsThrowException(JsValue.FromObject(error));
    }
}
