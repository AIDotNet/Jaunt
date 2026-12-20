using Jaunt;
using Xunit;

namespace Jaunt.Tests;

public sealed class RootInputExtensionTests
{
    [Theory]
    [InlineData("{ answer: 42, nested: ['yes',], }", "{\"answer\":42,\"nested\":[\"yes\"]}")]
    [InlineData("{ 'quoted key': 'value', }", "{\"quoted key\":\"value\"}")]
    public void CompleteJson5RootsEvaluateAsData(string source, string expected)
    {
        using var engine = new JsEngine();
        Assert.Equal(expected, engine.ToJsonString(engine.Evaluate(source)));
    }

    [Fact]
    public void CompactRootAndBareValueShorthandAreSupported()
    {
        using var engine = new JsEngine();
        Assert.Equal("{\"type\":\"p\",\"value\":\"正文\"}", engine.ToJsonString(engine.Evaluate("p'正文'")));
        Assert.Equal("{\"type\":\"item\",\"value\":3}", engine.ToJsonString(engine.Evaluate("item { 3 }")));
    }

    [Fact]
    public void ChildOnlyBlockAndMultipleDocumentRootsAreSupported()
    {
        using var engine = new JsEngine();
        Assert.Equal("{\"type\":\"group\",\"children\":[{\"type\":\"item\"}]}", engine.ToJsonString(engine.Evaluate("group { item {} }")));
        Assert.Equal("[{\"type\":\"item\"},{\"type\":\"item\",\"value\":2}]", engine.ToJsonString(engine.Evaluate("item {}; item { 2 }")));
    }

    [Fact]
    public void DeclarationStyleNamesDecodeUnicodeAndEscapes()
    {
        using var engine = new JsEngine();
        var value = engine.Evaluate("\\u0070anel.保存 { 标题'概览' }");
        Assert.Equal("{\"type\":\"panel\",\"name\":\"保存\",\"标题\":\"概览\"}", engine.ToJsonString(value));
    }

    [Fact]
    public void JsonLinesRootsBecomeArraysOfRecords()
    {
        using var engine = new JsEngine();
        Assert.Equal("[{\"id\":1},{\"id\":2}]", engine.ToJsonString(engine.Evaluate("{id: 1}\n{id: 2}")));
    }

    [Fact]
    public void JsonLinesIgnoreBlankLinesAndPreserveSingleRecordShape()
    {
        using var engine = new JsEngine();
        Assert.Equal("{\"id\":1}", engine.ToJsonString(engine.Evaluate(" \n {id: 1} \n")));
        Assert.Equal("[{\"id\":1},{\"id\":2}]", engine.ToJsonString(engine.Evaluate(" \n {id: 1} \n\n {id: 2} \n")));
        Assert.True(engine.Evaluate(" \n \t ").IsUndefined);
    }

    [Fact]
    public void CompleteJson5ArrayRootsEvaluateAsData()
    {
        using var engine = new JsEngine();
        Assert.Equal("[1,2,3]", engine.ToJsonString(engine.Evaluate("[1, 0x2, +.3e1,]")));
    }

    [Fact]
    public void DeclarationStyleDocumentRootBuildsNodeAndChildren()
    {
        using var engine = new JsEngine();
        var value = engine.Evaluate("panel { title'Overview', button.save { text'Save', rank: 2 }, item { 3 } }");
        Assert.Equal("{\"type\":\"panel\",\"title\":\"Overview\",\"children\":[{\"type\":\"button\",\"name\":\"save\",\"text\":\"Save\",\"rank\":2},{\"type\":\"item\",\"value\":3}]}", engine.ToJsonString(value));
    }

    [Fact]
    public void OrdinaryJavaScriptBlockAndSingleRecordJsonStayJavaScript()
    {
        using var engine = new JsEngine();
        Assert.Equal(9.0, engine.Evaluate("let x = 0; const obj = { read: 1 }; obj.read\n{ x = 9; } x").AsNumber());
        Assert.Equal("{\"id\":1}", engine.ToJsonString(engine.Evaluate("{ id: 1 }")));
    }

    [Fact]
    public void OrdinaryJavaScriptAndStrictJsonApisAreUnaffected()
    {
        using var engine = new JsEngine();
        Assert.Equal(3.0, engine.Evaluate("1 + 2").AsNumber());
        Assert.Throws<JsException>(() => engine.Evaluate("JSON.parse('{a: 1}')"));
        Assert.Throws<JsCompileException>(() => JsCompiler.CompileJsonModule("{a: 1}"));
        Assert.False(JsCompiler.CompileModule("{a: 1}").IsJsonModule);
    }
}
