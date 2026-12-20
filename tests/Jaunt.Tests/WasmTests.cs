using Jaunt;
using Xunit;

namespace Jaunt.Tests;

public class WasmTests
{
    // (module (func (export "answer") (result i32) i32.const 42))
    private const string ModuleBytes = "[0,97,115,109,1,0,0,0,1,5,1,96,0,1,127,3,2,1,0,7,10,1,6,97,110,115,119,101,114,0,0,10,6,1,4,0,65,42,11]";
    private const string ImportFunctionBytes = "[0,97,115,109,1,0,0,0,1,7,1,96,2,127,127,1,127,2,11,1,3,101,110,118,3,97,100,100,0,0,3,2,1,0,7,7,1,3,115,117,109,0,1,10,10,1,8,0,32,0,32,1,16,0,11]";
    private const string MemoryModuleBytes = "[0,97,115,109,1,0,0,0,1,9,2,96,0,1,127,96,1,127,0,3,4,3,0,0,1,5,4,1,1,1,2,7,32,4,4,114,101,97,100,0,0,6,109,101,109,111,114,121,2,0,4,103,114,111,119,0,1,5,119,114,105,116,101,0,2,10,26,3,7,0,65,0,40,2,0,11,6,0,65,1,64,0,11,9,0,65,0,32,0,54,2,0,11,11,10,1,0,65,0,11,4,42,0,0,0]";
    private const string ImportedMemoryBytes = "[0,97,115,109,1,0,0,0,1,5,1,96,0,1,127,2,13,1,3,101,110,118,3,109,101,109,2,1,1,2,3,3,2,0,0,7,17,2,4,114,101,97,100,0,0,6,109,101,109,111,114,121,2,0,10,16,2,7,0,65,0,40,2,0,11,6,0,65,1,64,0,11,11,10,1,0,65,0,11,4,42,0,0,0]";

    [Fact]
    public void ValidatesAndRunsExportedIntegerFunction()
    {
        using var engine = new JsEngine();
        var result = engine.Evaluate($"WebAssembly.validate({ModuleBytes}) && new WebAssembly.Instance(new WebAssembly.Module({ModuleBytes})).exports.answer()");
        Assert.Equal("42", result.ToString());
    }

    [Fact]
    public void CompileInstantiateAndStreamingReturnPromises()
    {
        using var engine = new JsEngine();
        Assert.Equal("true,true", engine.Evaluate($"[WebAssembly.compile({ModuleBytes}) instanceof Promise, WebAssembly.instantiateStreaming({{bytes:{ModuleBytes}}}) instanceof Promise].join()").ToString());
        Assert.Equal("answer,function,0", engine.Evaluate($"(()=>{{let m=new WebAssembly.Module({ModuleBytes}); return WebAssembly.Module.exports(m).map(x=>x.name+','+x.kind).join()+','+WebAssembly.Module.imports(m).length}})()").ToString());
    }

    [Fact]
    public void ImportsMemoryDataSegmentsLoadsStoresAndGrowWork()
    {
        using var engine = new JsEngine();
        Assert.Equal(",99,1,131072", engine.Evaluate($"(()=>{{let i=new WebAssembly.Instance(new WebAssembly.Module({MemoryModuleBytes})); return [i.exports.write(99),i.exports.read(),i.exports.grow(),i.exports.memory.buffer.byteLength].join()}})()").ToString());
        Assert.Equal("42", engine.Evaluate($"new WebAssembly.Instance(new WebAssembly.Module({ImportedMemoryBytes}),{{env:{{mem:new WebAssembly.Memory({{initial:1,maximum:2}})}}}}).exports.read()").ToString());
        Assert.Equal("7", engine.Evaluate($"new WebAssembly.Instance(new WebAssembly.Module({ImportFunctionBytes}),{{env:{{add:(a,b)=>a+b}}}}).exports.sum(3,4)").ToString());
        Assert.Equal("env,add,function", engine.Evaluate($"WebAssembly.Module.imports(new WebAssembly.Module({ImportFunctionBytes})).map(x=>x.module+','+x.name+','+x.kind).join()").ToString());
    }

    [Fact]
    public void AcceptsArrayBufferViewsAndResponseArrayBufferPromises()
    {
        using var engine = new JsEngine();
        Assert.Equal("true,true,true", engine.Evaluate($"(()=>{{let src=new Uint8Array({ModuleBytes}); let b=new ArrayBuffer(src.length+2); new Uint8Array(b).set(src,1); let v=new Uint8Array(b,1,src.length); return [WebAssembly.validate(b.slice(1,-1)),WebAssembly.validate(v),WebAssembly.instantiateStreaming({{arrayBuffer:()=>new Uint8Array({ModuleBytes})}}) instanceof Promise].join()}})()").ToString());
        Assert.Equal("true", engine.Evaluate($"WebAssembly.instantiateStreaming({{arrayBuffer:()=>Promise.resolve(new Uint8Array({ModuleBytes}))}}) instanceof Promise").ToString());
    }

    [Fact]
    public void MemoryTableAndGlobalConstructorsHaveBoundedOperations()
    {
        using var engine = new JsEngine();
        Assert.Equal("1,131072,2,7,6,6", engine.Evaluate("let m=new WebAssembly.Memory({initial:1,maximum:2}); let old=m.grow(1); let t=new WebAssembly.Table({element:'anyfunc',initial:2,maximum:5}); t.set(1,7); let g=new WebAssembly.Global({value:'i32',mutable:true},5); g.value=6; [old,m.buffer.byteLength,t.length,t.get(1),g.value,g.valueOf()].join()").ToString());
    }

    [Fact]
    public void RejectsMalformedBinaryAndAcceptsEmptyImportSection()
    {
        using var engine = new JsEngine();
        Assert.Equal("false", engine.Evaluate("WebAssembly.validate([0,1,2])").ToString());
        Assert.Equal("true", engine.Evaluate("WebAssembly.validate([0,97,115,109,1,0,0,0,2,1,0])").ToString());
        Assert.Throws<JsException>(() => engine.Evaluate("new WebAssembly.Module([0,1,2])"));
    }
}
