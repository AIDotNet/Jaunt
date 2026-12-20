using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Jaunt.Runtime;

/// <summary>Bounded WebAssembly 1.0 decoder plus the integer-function subset of the interpreter.</summary>
internal sealed class WasmModuleData
{
    internal sealed record Function(int Type, int[] Locals, byte[] Code);
    internal readonly record struct FuncType(byte[] Parameters, byte[] Results);
    internal readonly record struct Import(string Module, string Name, byte Kind, uint TypeIndex, uint FunctionIndex, uint Minimum, uint Maximum);
    internal readonly record struct Export(string Name, byte Kind, uint Index);
    internal readonly record struct DataSegment(uint Offset, byte[] Bytes);
    internal readonly FuncType[] Types;
    internal readonly Function[] Functions;
    internal readonly Import[] Imports;
    internal readonly Export[] Exports;
    internal readonly DataSegment[] DataSegments;
    internal readonly uint[] FunctionTypes;
    internal readonly uint MemoryMinimum, MemoryMaximum;
    internal readonly bool HasMemory;
    internal readonly int ImportedFunctionCount;

    private WasmModuleData(FuncType[] types, Function[] functions, Import[] imports, Export[] exports, DataSegment[] segments, uint[] functionTypes, uint memoryMin, uint memoryMax, bool hasMemory, int importedFunctionCount)
        => (Types, Functions, Imports, Exports, DataSegments, FunctionTypes, MemoryMinimum, MemoryMaximum, HasMemory, ImportedFunctionCount) = (types, functions, imports, exports, segments, functionTypes, memoryMin, memoryMax, hasMemory, importedFunctionCount);

    internal static WasmModuleData Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > 1_048_576 || bytes.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 0x6d736100 || BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]) != 1) throw new FormatException("invalid WebAssembly header");
        var rd = new Reader(bytes[8..]); var types = new List<FuncType>(); var imports = new List<Import>(); var ftypes = new List<uint>(); var functions = new List<Function>(); var exports = new List<Export>(); var segments = new List<DataSegment>(); uint memoryMin=0,memoryMax=256; bool hasMemory=false; int importedFunctionCount=0,last=0;
        while (!rd.End)
        {
            byte id=rd.Byte(); uint size=rd.U32(); if(size>rd.Remaining)throw new FormatException("truncated section"); var s=new Reader(rd.Take((int)size));
            if(id!=0){if(id>11||id<=last)throw new FormatException("invalid section order");last=id;}
            switch(id)
            {
                case 0: break;
                case 1: {int n=s.Count(1000);for(int i=0;i<n;i++){if(s.Byte()!=0x60)throw new FormatException("invalid function type");var p=s.Types();var r=s.Types();if(r.Length>1)throw new FormatException("MVP permits one result");types.Add(new(p,r));}break;}
                case 2: {int n=s.Count(10000);for(int i=0;i<n;i++){string mod=s.Name(),name=s.Name();byte k=s.Byte();if(k==0){uint ti=s.U32();imports.Add(new(mod,name,k,ti,(uint)importedFunctionCount++,0,0));ftypes.Add(ti);}else if(k==2){var lim=s.Limits();imports.Add(new(mod,name,k,0,0,lim.Min,lim.Max));if(hasMemory)throw new FormatException("multiple memories are not MVP");hasMemory=true;memoryMin=lim.Min;memoryMax=lim.Max;}else throw new FormatException("only function and memory imports are supported");}break;}
                case 3: {int n=s.Count(10000);for(int i=0;i<n;i++)ftypes.Add(s.U32());break;}
                case 5: {int n=s.Count(1);if(n>0){if(hasMemory)throw new FormatException("multiple memories are not MVP");var lim=s.Limits();hasMemory=true;memoryMin=lim.Min;memoryMax=lim.Max;}break;}
                case 7: {int n=s.Count(10000);var names=new HashSet<string>(StringComparer.Ordinal);for(int i=0;i<n;i++){string name=s.Name();byte kind=s.Byte();uint ix=s.U32();if(!names.Add(name)||kind>3)throw new FormatException("invalid export");exports.Add(new(name,kind,ix));}break;}
                case 10: {int n=s.Count(10000);if(n!=ftypes.Count-importedFunctionCount)throw new FormatException("function/code count mismatch");for(int i=0;i<n;i++){int len=checked((int)s.U32());var b=new Reader(s.Take(len));int ng=b.Count(1000);var locals=new List<int>();for(int j=0;j<ng;j++){int count=checked((int)b.U32());byte t=b.Byte();ValType(t);if(count>100000||locals.Count+count>100000)throw new FormatException("too many locals");for(int z=0;z<count;z++)locals.Add(t);}var code=b.Take(b.Remaining).ToArray();if(code.Length==0||code[^1]!=0x0b)throw new FormatException("function body missing end");functions.Add(new((int)ftypes[importedFunctionCount+i],locals.ToArray(),code));}break;}
                case 11: {int n=s.Count(10000);for(int i=0;i<n;i++){uint mode=s.U32();if(mode!=0)throw new FormatException("only active memory-zero data segments are supported");if(s.Byte()!=0x41)throw new FormatException("invalid data offset expression");uint off=unchecked((uint)s.S32());if(s.Byte()!=0x0b)throw new FormatException("invalid data offset expression");int len=checked((int)s.U32());if(len>1_048_576)throw new FormatException("data segment limit exceeded");segments.Add(new(off,s.Take(len).ToArray()));}break;}
                default: throw new FormatException("unsupported WebAssembly section");
            }
            if(!s.End)throw new FormatException("section has trailing bytes");
        }
        foreach(var i in imports)if(i.Kind==0&&i.TypeIndex>=types.Count)throw new FormatException("invalid import type index");
        foreach(var t in ftypes)if(t>=types.Count)throw new FormatException("invalid function type index");
        if(hasMemory&&(memoryMin>256||memoryMax<memoryMin||memoryMax>256))throw new FormatException("memory limit exceeded");
        int localFunctions=ftypes.Count-imports.Count;foreach(var f in functions)ValidateCode(f,types[f.Type],ftypes.Count,hasMemory);
        foreach(var e in exports){if(e.Kind==0&&e.Index>=ftypes.Count)throw new FormatException("invalid function export");if(e.Kind==2&&(!hasMemory||e.Index!=0))throw new FormatException("invalid memory export");if(e.Kind is 1 or 3)throw new FormatException("table/global exports are unsupported");}
        if(segments.Count>0&&!hasMemory)throw new FormatException("data segment requires memory");
        return new(types.ToArray(),functions.ToArray(),imports.ToArray(),exports.ToArray(),segments.ToArray(),ftypes.ToArray(),memoryMin,memoryMax,hasMemory,importedFunctionCount);
    }

    private static void ValidateCode(Function f,FuncType t,int functionCount,bool hasMemory)
    {
        var r=new Reader(f.Code);int depth=1,steps=0;while(!r.End&&depth>0&&++steps<100000){byte op=r.Byte();switch(op){
            case 0x00:case 0x01:case 0x0f:break;case 0x0b:depth--;break;
            case 0x02:case 0x03:case 0x04:{byte bt=r.Byte();if(bt!=0x40&&bt!=0x7f&&bt!=0x7e&&bt!=0x7d&&bt!=0x7c)throw new FormatException("invalid block type");depth++;break;}
            case 0x05:break;case 0x0c:case 0x0d:r.U32();break;case 0x10:if(r.U32()>=functionCount)throw new FormatException("invalid call index");break;
            case 0x1a:case 0x1b:break;case 0x20:case 0x21:case 0x22:if(r.U32()>=t.Parameters.Length+f.Locals.Length)throw new FormatException("invalid local index");break;
            case 0x28:case 0x2d:case 0x36:case 0x3a:if(!hasMemory)throw new FormatException("memory instruction without memory");r.U32();r.U32();break;
            case 0x3f:case 0x40:if(!hasMemory||r.Byte()!=0)throw new FormatException("invalid memory immediate");break;
            case 0x41:r.S32();break;case 0x42:r.S64();break;case 0x43:r.Take(4);break;case 0x44:r.Take(8);break;
            case >=0x45 and <=0x8a:break;default:throw new FormatException($"unsupported opcode 0x{op:x2}");}}
        if(depth!=0||!r.End||steps>=100000)throw new FormatException("malformed function body");
    }
    private static void ValType(byte t){if(t is not(0x7f or 0x7e or 0x7d or 0x7c))throw new FormatException("invalid value type");}

    internal static JsValue Invoke(WasmExecution state,int index,ReadOnlySpan<JsValue> args)
    {
        var m=state.Module;var realm=state.Realm;if((uint)index>=(uint)m.FunctionTypes.Length)throw RuntimeError(realm,"function index out of range");
        if(index<m.ImportedFunctionCount){var imported=state.ImportedFunctions[index];var ty=m.Types[m.FunctionTypes[index]];if(args.Length!=ty.Parameters.Length)throw JsErrors.TypeError(realm,"WebAssembly function argument count mismatch");return imported.Call(JsValue.Undefined,args);}
        int di=index-m.ImportedFunctionCount;var fn=m.Functions[di];var type=m.Types[fn.Type];if(args.Length!=type.Parameters.Length)throw JsErrors.TypeError(realm,"WebAssembly function argument count mismatch");
        var locals=new long[type.Parameters.Length+fn.Locals.Length];for(int i=0;i<args.Length;i++)locals[i]=(long)Operations.ToNumber(realm,args[i]);var stack=new Stack<long>();var r=new Reader(fn.Code);int steps=0;
        while(!r.End&&++steps<1_000_000){byte op=r.Byte();switch(op){
            case 0x0b:case 0x0f:return type.Results.Length==0?JsValue.Undefined:new JsValue((double)stack.Pop());case 0x01:break;
            case 0x10:{int target=(int)r.U32();var ft=m.Types[m.FunctionTypes[target]];var aa=new JsValue[ft.Parameters.Length];for(int i=aa.Length-1;i>=0;i--)aa[i]=new JsValue((double)stack.Pop());var result=Invoke(state,target,aa);if(ft.Results.Length!=0)stack.Push((long)Operations.ToNumber(realm,result));break;}
            case 0x20:stack.Push(locals[(int)r.U32()]);break;case 0x21:locals[(int)r.U32()]=stack.Pop();break;case 0x22:{int i=(int)r.U32();locals[i]=stack.Peek();break;}
            case 0x41:stack.Push((int)r.S32());break;case 0x42:stack.Push(r.S64());break;
            case 0x3f:stack.Push(state.MemoryBytes!.Length/65536);r.Byte();break;case 0x40:{int d=(int)stack.Pop();int old=state.MemoryObject?.GrowPages(d)??GrowInternal(state,d);stack.Push(old);r.Byte();break;}
            case 0x28:{r.U32();uint off=r.U32();var mem=state.MemoryBytes!;int addr=Address(stack.Pop(),off,mem.Length,4,realm);stack.Push(BinaryPrimitives.ReadInt32LittleEndian(mem.AsSpan(addr,4)));break;}
            case 0x2d:{r.U32();uint off=r.U32();var mem=state.MemoryBytes!;int addr=Address(stack.Pop(),off,mem.Length,1,realm);stack.Push(mem[addr]);break;}
            case 0x36:{r.U32();uint off=r.U32();int val=(int)stack.Pop();var mem=state.MemoryBytes!;int addr=Address(stack.Pop(),off,mem.Length,4,realm);BinaryPrimitives.WriteInt32LittleEndian(mem.AsSpan(addr,4),val);break;}
            case 0x3a:{r.U32();uint off=r.U32();byte val=(byte)stack.Pop();var mem=state.MemoryBytes!;int addr=Address(stack.Pop(),off,mem.Length,1,realm);mem[addr]=val;break;}
            case 0x45:stack.Push(stack.Pop()==0?1:0);break;case 0x46:{long b=stack.Pop(),a=stack.Pop();stack.Push((int)a==(int)b?1:0);break;}case 0x47:{long b=stack.Pop(),a=stack.Pop();stack.Push((int)a!=(int)b?1:0);break;}
            case 0x6a:{int b=(int)stack.Pop(),a=(int)stack.Pop();stack.Push(unchecked(a+b));break;}case 0x6b:{int b=(int)stack.Pop(),a=(int)stack.Pop();stack.Push(unchecked(a-b));break;}case 0x6c:{int b=(int)stack.Pop(),a=(int)stack.Pop();stack.Push(unchecked(a*b));break;}
            case 0x7c:{long b=stack.Pop(),a=stack.Pop();stack.Push(unchecked(a+b));break;}case 0x7d:{long b=stack.Pop(),a=stack.Pop();stack.Push(unchecked(a-b));break;}case 0x7e:{long b=stack.Pop(),a=stack.Pop();stack.Push(unchecked(a*b));break;}
            default:throw RuntimeError(realm,"unsupported WebAssembly instruction");}}
        throw RuntimeError(realm,"WebAssembly instruction limit exceeded");
    }
    private static int GrowInternal(WasmExecution state,int delta){int old=state.Memory!.Length/65536;if(delta<0||old+(long)delta>state.Module.MemoryMaximum)return-1;Array.Resize(ref state.Memory,checked((old+delta)*65536));return old;}
    private static int Address(long baseAddress,uint offset,int length,int width,Realm realm){ulong a=(uint)baseAddress+(ulong)offset;if(a+(uint)width>(ulong)length)throw RuntimeError(realm,"memory access out of bounds");return(int)a;}
    private static JsThrowException RuntimeError(Realm r,string message){var e=JsError.Create(r,ErrorKind.Error,message);e.Name="RuntimeError";return new JsThrowException(JsValue.FromObject(e));}

    private ref struct Reader
    {
        private ReadOnlySpan<byte> _s;private int _p;internal Reader(ReadOnlySpan<byte>s){_s=s;_p=0;}internal int Remaining=>_s.Length-_p;internal bool End=>_p==_s.Length;
        internal byte Byte(){if(_p>=_s.Length)throw new FormatException("unexpected end of WebAssembly data");return _s[_p++];}
        internal ReadOnlySpan<byte> Take(int n){if(n<0||n>Remaining)throw new FormatException("unexpected end of WebAssembly data");var x=_s.Slice(_p,n);_p+=n;return x;}
        internal uint U32(){uint v=0;int shift=0;for(int i=0;i<5;i++){byte b=Byte();v|=(uint)(b&127)<<shift;if((b&128)==0)return v;shift+=7;}throw new FormatException("invalid LEB128");}
        internal int S32(){uint v=0;int shift=0;byte b;do{b=Byte();v|=(uint)(b&127)<<shift;shift+=7;}while((b&128)!=0&&shift<35);if(shift<32&&(b&64)!=0)v|=uint.MaxValue<<shift;return unchecked((int)v);}
        internal long S64(){ulong v=0;int shift=0;byte b;do{b=Byte();v|=(ulong)(b&127)<<shift;shift+=7;}while((b&128)!=0&&shift<70);return unchecked((long)v);}
        internal int Count(int max){uint n=U32();if(n>(uint)max)throw new FormatException("WebAssembly vector limit exceeded");return(int)n;}
        internal byte[] Types(){int n=Count(10000);var a=new byte[n];for(int i=0;i<n;i++){a[i]=Byte();ValType(a[i]);}return a;}
        internal string Name(){int n=Count(65536);return System.Text.Encoding.UTF8.GetString(Take(n));}
        internal (uint Min,uint Max) Limits(){uint flags=U32();if(flags>1)throw new FormatException("unsupported limits flags");uint min=U32(),max=flags==1?U32():256;if(max<min)throw new FormatException("invalid limits");return(min,max);}
    }
}

internal sealed class WasmExecution
{
    internal readonly Realm Realm;internal readonly WasmModuleData Module;internal readonly JsFunctionObject[] ImportedFunctions;internal byte[]? Memory;internal readonly JsWasmMemory? MemoryObject;internal byte[]? MemoryBytes=>MemoryObject?.Buffer.Data??Memory;
    internal WasmExecution(Realm realm,WasmModuleData module,JsFunctionObject[] funcs,JsWasmMemory? memory){Realm=realm;Module=module;ImportedFunctions=funcs;MemoryObject=memory;Memory=memory?.Buffer.Data;foreach(var d in module.DataSegments){long end=(long)d.Offset+d.Bytes.Length;var data=MemoryBytes;if(data==null||end>data.Length)throw JsErrors.RangeError(realm,"data segment is out of bounds");d.Bytes.CopyTo(data,(int)d.Offset);}}
}

internal sealed class JsWasmModule : JsObject
{
    internal readonly WasmModuleData Data;internal JsWasmModule(Realm r,WasmModuleData d,JsObject? p=null):base(r,p??r.ObjectPrototype)=>Data=d;public override string ClassName=>"WebAssembly.Module";
}
internal sealed class JsWasmInstance : JsObject
{
    internal readonly JsWasmModule Module;internal readonly JsObject Exports;internal readonly WasmExecution Execution;
    internal JsWasmInstance(Realm r,JsWasmModule m,JsObject e,WasmExecution state,JsObject? p=null):base(r,p??r.ObjectPrototype){Module=m;Exports=e;Execution=state;DefineHidden("exports",JsValue.FromObject(e));}public override string ClassName=>"WebAssembly.Instance";
}
