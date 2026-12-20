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
        realm.Getter(this, "buffer", "buffer", (in NativeArgs a) => JsValue.FromObject(Buffer));
        realm.Method(this, "grow", 1, (in NativeArgs a) => Grow(realm, Operations.ToNumber(realm, a[0])));
    }
    private static JsArrayBuffer NewBuffer(Realm realm, int pages) => new(realm, realm.ArrayBufferPrototype, checked(pages * 65536));
    internal int GrowPages(int add)
    {
        if (add < 0) return -1;
        int old = Buffer.ByteLength / 65536;
        if (old + (long)add > Maximum) return -1;
        var next = NewBuffer(Realm, old + add); Buffer.Data.CopyTo(next.Data, 0); Buffer.Detach(); Buffer = next; return old;
    }
    private JsValue Grow(Realm realm, double delta)
    {
        if (!double.IsFinite(delta) || delta < 0 || delta > int.MaxValue) throw JsErrors.RangeError(realm,"memory limit exceeded");
        int old=GrowPages((int)delta); if(old<0)throw JsErrors.RangeError(realm,"memory limit exceeded"); return new JsValue(old);
    }
    public override string ClassName => "WebAssembly.Memory";
}
internal sealed class JsWasmTable : JsObject
{
    internal readonly List<JsValue> Items; internal readonly int Maximum;
    internal JsWasmTable(Realm realm, JsObject proto, int initial, int maximum, JsObject? instanceProto = null) : base(realm, instanceProto ?? proto)
    {
        Maximum=maximum; Items=new List<JsValue>(initial); for(int i=0;i<initial;i++) Items.Add(JsValue.Null);
        realm.Method(this,"get",1,(in NativeArgs a)=>JsValueFrom(a.Realm, Operations.ToNumber(a.Realm,a[0])));
        realm.Method(this,"set",2,(in NativeArgs a)=>{int i=Index(a.Realm,a[0]);if((uint)i>=(uint)Items.Count)throw JsErrors.RangeError(a.Realm,"table index out of range");Items[i]=a[1];return JsValue.Undefined;});
        realm.Method(this,"grow",1,(in NativeArgs a)=>{int n=Index(a.Realm,a[0]);if(n<0||Items.Count+(long)n>Maximum)throw JsErrors.RangeError(a.Realm,"table limit exceeded");int old=Items.Count;for(int i=0;i<n;i++)Items.Add(JsValue.Null);return new JsValue(old);});
        realm.Getter(this,"length","length",(in NativeArgs a)=>new JsValue(Items.Count));
    }
    private JsValue JsValueFrom(Realm r,double x){int i=Index(r,new JsValue(x));return (uint)i<(uint)Items.Count?Items[i]:throw JsErrors.RangeError(r,"table index out of range");}
    private static int Index(Realm r,JsValue v){double n=Operations.ToNumber(r,v);if(!double.IsFinite(n)||n<0||n>int.MaxValue)throw JsErrors.RangeError(r,"invalid table index");return (int)n;}
    public override string ClassName => "WebAssembly.Table";
}
internal sealed class JsWasmGlobal : JsObject
{
    internal JsValue Value; private readonly bool _mutable;
    internal JsWasmGlobal(Realm realm, JsObject proto, JsValue value, bool mutable, JsObject? instanceProto = null) : base(realm, instanceProto ?? proto)
    {
        Value=value;_mutable=mutable;
        realm.Getter(this,"value","value",(in NativeArgs a)=>Value, mutable?(in NativeArgs a)=>{Value=a[0];return JsValue.Undefined;}:null);
        realm.Method(this,"valueOf",0,(in NativeArgs a)=>Value);
    }
    internal void Set(JsValue value){if(!_mutable)throw JsErrors.TypeError(Realm,"WebAssembly.Global is immutable");Value=value;}
    public override string ClassName => "WebAssembly.Global";
}
