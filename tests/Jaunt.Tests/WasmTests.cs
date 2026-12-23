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
    private const string RecursiveModuleBytes = "[0,97,115,109,1,0,0,0,1,4,1,96,0,0,3,2,1,0,7,5,1,1,102,0,0,10,6,1,4,0,16,0,11]";
    private const string I64NegativeModuleBytes = "[0,97,115,109,1,0,0,0,1,5,1,96,0,1,126,3,2,1,0,7,5,1,1,102,0,0,10,6,1,4,0,66,127,11]";
    private const string IdentityI32ModuleBytes = "[0,97,115,109,1,0,0,0,1,6,1,96,1,127,1,127,3,2,1,0,7,5,1,1,102,0,0,10,6,1,4,0,32,0,11]";
    private const string ImportMemoryMaxModuleBytes = "[0,97,115,109,1,0,0,0,1,4,1,96,0,0,2,11,1,3,101,110,118,1,109,2,1,1,1,7,5,1,1,109,2,0]";
    private const string MemoryExportModuleBytes = "[0,97,115,109,1,0,0,0,5,4,1,1,1,2,7,5,1,1,109,2,0]";
    private const string UnreachableModuleBytes = "[0,97,115,109,1,0,0,0,1,4,1,96,0,0,3,2,1,0,7,5,1,1,102,0,0,10,5,1,3,0,0,11]";
    private const string EmptyResultBodyModuleBytes = "[0,97,115,109,1,0,0,0,1,5,1,96,0,1,127,3,2,1,0,10,4,1,2,0,11]";
    private const string OverflowingBodyLengthModuleBytes = "[0,97,115,109,1,0,0,0,1,4,1,96,0,0,3,2,1,0,10,6,1,255,255,255,255,15]";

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

    private static string ErrorName(JsEngine engine, string source)
    {
        var ex = Assert.Throws<JsException>(() => engine.Evaluate(source));
        return ex.Name;
    }

    [Fact]
    public void RecursiveWasmCallStopsWithJsErrorInsteadOfProcessStackOverflow()
    {
        using var engine = new JsEngine();
        Assert.Equal("RuntimeError", ErrorName(engine, $"new WebAssembly.Instance(new WebAssembly.Module({RecursiveModuleBytes})).exports.f()"));
        Assert.Equal("true", engine.Evaluate("1 + 1 === 2").ToString());
    }

    [Fact]
    public void MalformedBuffersAndDescriptorsMapToJsErrorsAndDoNotFaultEngine()
    {
        using var engine = new JsEngine();
        Assert.Equal("SyntaxError", ErrorName(engine, "new WebAssembly.Module(new Uint8Array(1048577))"));
        Assert.Equal("SyntaxError", ErrorName(engine, $"new WebAssembly.Module(new Uint8Array({OverflowingBodyLengthModuleBytes}))"));
        Assert.Equal("TypeError", ErrorName(engine, "new WebAssembly.Table()"));
        Assert.Equal("TypeError", ErrorName(engine, "new WebAssembly.Table(5)"));
        Assert.Equal("TypeError", ErrorName(engine, "new WebAssembly.Table({initial:1})"));
        Assert.Equal("TypeError", ErrorName(engine, "new WebAssembly.Memory({})"));
        Assert.Equal("2", engine.Evaluate("1 + 1").ToString());
        Assert.Equal("true", engine.Evaluate("new WebAssembly.Memory({initial:1,maximum:undefined}) instanceof WebAssembly.Memory && new WebAssembly.Table({element:'anyfunc',initial:1,maximum:undefined}) instanceof WebAssembly.Table").ToString());
        Assert.Equal("true", engine.Evaluate("(()=>{let a=[0,97,115,109,1,0,0,0]; a[0]={valueOf(){a.push(0);return 0}}; return WebAssembly.validate(a)})()").ToString());
        Assert.Equal("true", engine.Evaluate($"WebAssembly.validate(new Int8Array({ModuleBytes}))").ToString());
    }

    [Fact]
    public void InstantiateOverloadsAndPromisesReturnCorrectShapesAndPrototypes()
    {
        using var engine = new JsEngine();
        engine.Evaluate($"globalThis.bytesRes=null; globalThis.modRes=null; globalThis.compiledMod=null; WebAssembly.instantiate({ModuleBytes}).then(r=>{{globalThis.bytesRes=r}}); WebAssembly.instantiate(new WebAssembly.Module({ModuleBytes})).then(r=>{{globalThis.modRes=r}}); WebAssembly.compile({ModuleBytes}).then(m=>{{globalThis.compiledMod=m}}); 1");
        Assert.Equal("true,true,42,true,true,42,true", engine.Evaluate("(()=>{let a=globalThis.bytesRes,b=globalThis.modRes,c=globalThis.compiledMod; return [a.module instanceof WebAssembly.Module,a.instance instanceof WebAssembly.Instance,a.instance.exports.answer(),b instanceof WebAssembly.Instance,!b.module,b.exports.answer(),c instanceof WebAssembly.Module].join()})()").ToString());
        engine.Evaluate($"globalThis.streamRes=null; WebAssembly.instantiateStreaming({{bytes:{ModuleBytes}}}).then(r=>{{globalThis.streamRes=r}}); 1");
        Assert.Equal("true,true,42", engine.Evaluate("(()=>{let r=globalThis.streamRes; return [r.module instanceof WebAssembly.Module,r.instance instanceof WebAssembly.Instance,r.instance.exports.answer()].join()})()").ToString());
        engine.Evaluate("globalThis.compileErr=null; WebAssembly.compile('x').then(()=>{globalThis.compileErr='resolved'},e=>{globalThis.compileErr=e.name}); 1");
        Assert.Equal("TypeError", engine.Evaluate("globalThis.compileErr").ToString());
    }

    [Fact]
    public void I64ConstSignExtendsAndExportedArgumentsCoerceAndIgnoreExtraArguments()
    {
        using var engine = new JsEngine();
        Assert.Equal("-1", engine.Evaluate($"new WebAssembly.Instance(new WebAssembly.Module({I64NegativeModuleBytes})).exports.f()").ToString());
        Assert.Equal("0,0,0,7", engine.Evaluate($"(()=>{{let f=new WebAssembly.Instance(new WebAssembly.Module({IdentityI32ModuleBytes})).exports.f; return [f(4294967296),f(-4294967296),f(),f(7,9)].join()}})()").ToString());
    }

    [Fact]
    public void ImportedMemoryMaximumMustFitDeclaredMaximum()
    {
        using var engine = new JsEngine();
        Assert.Equal("TypeError", ErrorName(engine, $"new WebAssembly.Instance(new WebAssembly.Module({ImportMemoryMaxModuleBytes}), {{env:{{m:new WebAssembly.Memory({{initial:1,maximum:2}})}}}})"));
        Assert.Equal("true", engine.Evaluate($"new WebAssembly.Instance(new WebAssembly.Module({ImportMemoryMaxModuleBytes}), {{env:{{m:new WebAssembly.Memory({{initial:1,maximum:1}})}}}}) instanceof WebAssembly.Instance").ToString());
    }

    [Fact]
    public void ExportObjectsAndErrorsUseSpecNamesAndPrototypes()
    {
        using var engine = new JsEngine();
        Assert.Equal("true,true,false", engine.Evaluate($"(()=>{{let m=new WebAssembly.Instance(new WebAssembly.Module({MemoryExportModuleBytes})).exports.m; return [m instanceof WebAssembly.Memory,Object.getPrototypeOf(m)===WebAssembly.Memory.prototype,Object.prototype.hasOwnProperty.call(m,'grow')].join()}})()").ToString());
        Assert.Equal("answer,42", engine.Evaluate($"(()=>{{let i=new WebAssembly.Instance(new WebAssembly.Module({ModuleBytes})); return [Object.keys(i.exports).join(),i.exports.answer()].join()}})()").ToString());
        Assert.Equal("RuntimeError,true", engine.Evaluate($"(()=>{{try{{new WebAssembly.Instance(new WebAssembly.Module({UnreachableModuleBytes})).exports.f()}}catch(e){{return e.name+','+(String(e).startsWith('RuntimeError'))}}}})()").ToString());
        Assert.Equal("false", engine.Evaluate($"WebAssembly.validate({EmptyResultBodyModuleBytes})").ToString());
        Assert.Equal("false", engine.Evaluate("WebAssembly.validate([0,97,115,109,1,0,0,0,1,4,1,96,0,0,3,2,1,0])").ToString());
        Assert.Equal("SyntaxError", ErrorName(engine, $"new WebAssembly.Module({EmptyResultBodyModuleBytes})"));
    }
}
