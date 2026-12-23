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

    [Theory]
    [InlineData("// head\n{a: 1}", "{\"a\":1}")]
    [InlineData("{a: 1} // tail", "{\"a\":1}")]
    [InlineData("{\"a\": 1}\n// tail", "{\"a\":1}")]
    [InlineData("{ a: 1 /* ; } , */, b: 2 }", "{\"a\":1,\"b\":2}")]
    [InlineData("{\n// c\n}", "{}")]
    [InlineData("{ /* } */ a: 'x\\u0020y' }", "{\"a\":\"x y\"}")]
    public void Json5CommentsAroundAndInsideRoots(string source, string expected)
    {
        using var engine = new JsEngine();
        Assert.Equal(expected, engine.ToJsonString(engine.Evaluate(source)));
    }

    [Fact]
    public void ValidJavaScriptBlocksAndMultiLineStatementsStayJavaScript()
    {
        using var engine = new JsEngine();
        engine.Execute("var x = 0;");
        engine.Evaluate("{ x = true ? 1 : 2 }");
        Assert.Equal(2.0, engine.Evaluate("x").AsNumber());
        engine.Execute("var ran = false;");
        engine.Evaluate("{ outer: while(true) { ran = true; break outer; } }");
        Assert.True(engine.Evaluate("ran").AsBoolean());
        engine.Execute("var y = 0;");
        engine.Evaluate("{ y = /:/.test(':') ? 1 : 0 }");
        Assert.Equal(1.0, engine.Evaluate("y").AsNumber());
        engine.Execute("var z = 0;");
        engine.Evaluate("{ z = `:`.length }");
        Assert.Equal(1.0, engine.Evaluate("z").AsNumber());
        Assert.Equal(2.0, engine.Evaluate("1\n2").AsNumber());
        Assert.True(engine.Evaluate("[1,2]\n[3,4]").IsUndefined);
        Assert.Equal("b", engine.Evaluate("\"a\"\n\"b\"").AsString());
        Assert.False(engine.Evaluate("true\nfalse").AsBoolean());
        Assert.Equal(2.0, engine.Evaluate("1\n// comment\n2").AsNumber());
    }

    [Fact]
    public void JsonLinesObjectsStillWorkWithCommentsAndScalarsStayJavaScript()
    {
        using var engine = new JsEngine();
        Assert.Equal("[{\"id\":1},{\"id\":2}]", engine.ToJsonString(engine.Evaluate("{id: 1}\n// note\n{id: 2}")));
        Assert.Equal("[{\"__proto__\":{\"x\":1}},{\"a\":1}]", engine.ToJsonString(engine.Evaluate("{__proto__: {x: 1}}\n{a: 1}")));
    }

    [Fact]
    public void DocumentedShorthandAndNestedNodeExamplesWork()
    {
        using var engine = new JsEngine();
        Assert.Equal("{\"type\":\"h1\",\"value\":\"标题\"}", engine.ToJsonString(engine.Evaluate("h1.'标题'")));
        Assert.Equal("{\"type\":\"panel\",\"children\":[{\"type\":\"h1\",\"value\":\"标题\"}]}",
            engine.ToJsonString(engine.Evaluate("panel { h1.'标题' }")));
        Assert.Equal("{\"type\":\"item\",\"value\":{\"type\":\"child\"}}",
            engine.ToJsonString(engine.Evaluate("item { value: child {} }")));
        Assert.Equal("{\"type\":\"item\",\"value\":{\"type\":\"h1\",\"value\":\"标题\"}}",
            engine.ToJsonString(engine.Evaluate("item { value: h1.'标题' }")));
        Assert.Equal("{\"type\":\"panel\",\"children\":[{\"type\":\"button\",\"name\":\"save as\",\"value\":\"保存\"}]}",
            engine.ToJsonString(engine.Evaluate("panel { button.'save as' '保存' }")));
        Assert.Equal("{\"type\":\"group\",\"children\":[{\"type\":\"item\"}]}",
            engine.ToJsonString(engine.Evaluate("group { item\n{} }")));
    }

    [Fact]
    public void DocumentStringEscapesAndContinuationsMatchJavaScript()
    {
        using var engine = new JsEngine();
        Assert.Equal("{\"type\":\"p\",\"value\":\"a b\"}", engine.ToJsonString(engine.Evaluate("p'a\\u0020b'")));
        Assert.Equal("{\"type\":\"p\",\"value\":\"aAb\"}", engine.ToJsonString(engine.Evaluate("p'a\\u0041b'")));
        Assert.Equal("{\"type\":\"p\",\"value\":\"aAb\"}", engine.ToJsonString(engine.Evaluate("p'a\\u{41}b'")));
        Assert.Equal("{\"type\":\"p\",\"value\":\"aAb\"}", engine.ToJsonString(engine.Evaluate("p'a\\x41b'")));
        Assert.Equal("{\"type\":\"p\",\"value\":\"a b\"}", engine.ToJsonString(engine.Evaluate("p { 'a\\u0020b' }")));
        Assert.Equal("{\"type\":\"p\",\"value\":\"ab\"}", engine.ToJsonString(engine.Evaluate("p'a\\\nb'")));
        Assert.Equal("{\"type\":\"panel\",\"prop\":1}", engine.ToJsonString(engine.Evaluate("panel { \"\\u0070rop\": 1 }")));
    }

    [Fact]
    public void DocumentExpressionsSupportRegexCommentsAndTemplates()
    {
        using var engine = new JsEngine();
        Assert.Equal("{\"type\":\"panel\",\"re\":\"a,b\"}", engine.ToJsonString(engine.Evaluate("panel { re: /a,b/.source }")));
        Assert.Equal("{\"type\":\"panel\",\"re\":\"a;}\"}", engine.ToJsonString(engine.Evaluate("panel { re: /a;}/.source }")));
        Assert.Equal("{\"type\":\"panel\",\"x\":3}", engine.ToJsonString(engine.Evaluate("panel { x: 1 /* , ; } */ + 2 }")));
        Assert.Equal("{\"type\":\"panel\",\"x\":3}", engine.ToJsonString(engine.Evaluate("panel { x: 1 // , ; }\n + 2 }")));
        Assert.Equal("{\"type\":\"panel\",\"x\":\"a,b3,c\"}", engine.ToJsonString(engine.Evaluate("panel { x: `a,b${1 + 2},c` }")));
        Assert.Equal("{\"type\":\"panel\",\"x\":\"}\"}", engine.ToJsonString(engine.Evaluate("panel { x: `${'}'}` }")));
    }

    [Fact]
    public void DocumentSameLineRestrictionsAreEnforced()
    {
        using var engine = new JsEngine();
        engine.SetValue("p", 1);
        Assert.Equal("正文", engine.Evaluate("p\n'正文'").AsString());
        Assert.Throws<JsCompileException>(() => engine.Evaluate("panel { title\n'Overview' }"));
        Assert.Throws<JsCompileException>(() => engine.Evaluate("item { value: child\n{} }"));
        Assert.ThrowsAny<Exception>(() => engine.Evaluate("panel\n{}"));
    }

    [Fact]
    public void ProtoKeysStayOwnDataPropertiesForJsonAndDocuments()
    {
        using var engine = new JsEngine();
        var value = engine.Evaluate("{\"__proto__\": {\"polluted\": 1}, \"a\": 1}");
        Assert.Equal("{\"__proto__\":{\"polluted\":1},\"a\":1}", engine.ToJsonString(value));
        engine.SetValue("v", value);
        Assert.True(engine.Evaluate("Object.prototype.hasOwnProperty.call(v, '__proto__') && !('polluted' in v)").AsBoolean());
        Assert.Equal("{\"type\":\"panel\",\"__proto__\":{\"polluted\":1},\"a\":1}",
            engine.ToJsonString(engine.Evaluate("panel { \"__proto__\": {polluted: 1}, a: 1 }")));
    }
}
