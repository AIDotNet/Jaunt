using System;
using System.Collections.Generic;

namespace Jaunt.Runtime;

internal sealed class JsWasmMemory : JsObject
{
    internal JsArrayBuffer Buffer;
    internal readonly int Maximum;
    internal JsWasmMemory(Realm realm, JsObject proto, int initial, int maximum, JsObject? instanceProto = null) : base(realm, instanceProto ?? proto)
    {
        Maximum = maximum; Buffer = NewBuffer(realm, initial);
    }
    private static JsArrayBuffer NewBuffer(Realm realm, int pages) => new(realm, realm.ArrayBufferPrototype, checked(pages * 65536));
    internal int GrowPages(int add)
    {
        if (add < 0) return -1;
        if (Buffer.Detached) throw JsErrors.TypeError(Realm, "WebAssembly.Memory buffer is detached");
        int old = Buffer.ByteLength / 65536;
        if (old + (long)add > Maximum) return -1;
        var next = NewBuffer(Realm, old + add); Buffer.Data.CopyTo(next.Data, 0); Buffer.Detach(); Buffer = next; return old;
    }
    public override string ClassName => "WebAssembly.Memory";
}
internal sealed class JsWasmTable : JsObject
{
    internal readonly List<JsValue> Items; internal readonly int Maximum;
    internal JsWasmTable(Realm realm, JsObject proto, int initial, int maximum, JsObject? instanceProto = null) : base(realm, instanceProto ?? proto)
    {
        Maximum=maximum; Items=new List<JsValue>(initial); for(int i=0;i<initial;i++) Items.Add(JsValue.Null);
    }
    public override string ClassName => "WebAssembly.Table";
}
internal sealed class JsWasmGlobal : JsObject
{
    internal JsValue Value; private readonly bool _mutable;
    internal JsWasmGlobal(Realm realm, JsObject proto, JsValue value, bool mutable, JsObject? instanceProto = null) : base(realm, instanceProto ?? proto)
    {
        Value=value;_mutable=mutable;
    }
    internal void Set(JsValue value){if(!_mutable)throw JsErrors.TypeError(Realm,"WebAssembly.Global is immutable");Value=value;}
    public override string ClassName => "WebAssembly.Global";
}
