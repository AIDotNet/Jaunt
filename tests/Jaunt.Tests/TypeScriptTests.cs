using Jaunt;
using Xunit;

namespace Jaunt.Tests;

public sealed class TypeScriptTests
{
    private static readonly JsCompileOptions TypeScript = new() { EnableTypeScript = true };

    private static JsValue Evaluate(string source)
    {
        using var engine = new JsEngine();
        return engine.Evaluate(JsCompiler.CompileScript(source, TypeScript));
    }

    private static JsEngine CreateTypeScriptEngine() => new(new JsEngineOptions { CompileOptions = TypeScript });

    [Fact]
    public async Task TypeScriptIsOptInForScriptsModulesAndHostEvaluation()
    {
        const string script = "const answer: number = 42; answer;";
        const string module = "export const answer: number = 42;";
        Assert.Throws<JsCompileException>(() => JsCompiler.CompileScript(script));
        Assert.Throws<JsCompileException>(() => JsCompiler.CompileModule(module));

        using var plain = new JsEngine();
        Assert.Throws<JsCompileException>(() => plain.Evaluate(script));
        // The option controls compilation, not execution of a compiled template.
        Assert.Equal(42, plain.Evaluate(JsCompiler.CompileScript(script, TypeScript)).AsInt32());
        Assert.Equal(42, plain.LoadModule(JsCompiler.CompileModule(module, TypeScript)).GetValue("answer").AsInt32());

        using var typed = CreateTypeScriptEngine();
        Assert.Equal(42, typed.Evaluate("let one: number = 41; one + 1;").AsInt32());
        Assert.Equal(42, (await typed.EvaluateAsync("const two: number = 40; two + 2;")).AsInt32());
        using var execution = typed.BeginExecution();
        Assert.Equal(42, execution.Evaluate("var three: number = 39; three + 3;").AsInt32());
        execution.Complete();
    }

    [Fact]
    public void RuntimeStringCompilersRemainJavaScriptOnly()
    {
        using var engine = CreateTypeScriptEngine();
        Assert.Equal("SyntaxError,SyntaxError,SyntaxError,SyntaxError,SyntaxError,2,3,4", engine.Evaluate("""
            const source: string = 'let x: number = 1; x;';
            const realm = new ShadowRealm();
            function outcome(run: Function) {
                try { return run(); } catch (error) { return error.name; }
            }
            [outcome(() => eval(source)), outcome(() => (0, eval)(source)),
             outcome(() => new Function(source)()), outcome(() => Function('x: number', 'return x')(1)),
             outcome(() => realm.evaluate(source)),
             outcome(() => eval('1 + 1')), outcome(() => Function('return 3')()),
             outcome(() => realm.evaluate('2 + 2'))].join();
            """).AsString());
    }

    [Fact]
    public void VariableAndParameterDestructuringKeepTheirJavaScriptMeaning()
    {
        Assert.Equal("1,2,3,4,5,9", Evaluate("""
            var a: number = 1, b: number = 2;
            let { x: renamed, missing = 4 }: { x: number; missing?: number } = { x: 3 };
            const [head, ...tail]: number[] = [5, 6, 7];
            function total({ n: value }: { n: number }, [first]: number[]): number {
                return value + first;
            }
            [a, b, renamed, missing, head, total({ n: 3 }, tail)].join();
            """).AsString());
    }

    [Fact]
    public void FunctionAnnotationsPreserveArityDefaultsRestAndReceiver()
    {
        Assert.Equal("1,6,12,1,4,1,10,0,6,7,8,9", Evaluate("""
            function sum(a: number, b: number = 5, ...rest: number[]): number {
                return a + b + rest.reduce((x, y) => x + y, 0);
            }
            const optional = (n?: number): number => n ?? 4;
            const generic = <T extends number = number>(n: T): T => n;
            const expression = function <T>(n: T): T { return n; };
            const obj = {
                base: 6,
                add<T extends number>(this: { base: number }, n: T): number { return this.base + n; },
                baseValue(this: { base: number }): number { return this.base; }
            };
            class Counter {
                bump<T extends number>(n: T, step: number = 1): number { return n + step; }
            }
            [sum.length, sum(1), sum(1, 2, 4, 5), optional.length, optional(),
             obj.add.length, obj.add<number>(4), obj.baseValue.length, obj.baseValue(),
             generic<number>(7), expression<number>(8), new Counter().bump(8)].join();
            """).AsString());
    }

    [Fact]
    public void AliasesInterfacesAndTypeExpressionsDoNotIntroduceRuntimeBindingsOrChecks()
    {
        Assert.Equal("runtime,undefined,undefined,ReferenceError,object", Evaluate("""
            interface Base<T> { readonly current: T; }
            interface Box<T> extends Base<T> { entries?: T[]; }
            type Pair<T> = readonly [T, T?];
            type Callback = (value: number, label?: string) => void;
            type Key = keyof Box<number>;
            type Input = ({ key: Box<number>['current'] } & { [name: string]: number }) | null;
            type Literal = 'left' | 'right' | 0;
            type Query = typeof globalThis;
            type Qualified = Models.Item<Pair<boolean>>;
            let value: Box<number> = 'runtime';
            type SameName = number;
            const SameName = {};
            let readError;
            try { Pair; } catch (error) { readError = error.name; }
            [value, typeof Box, typeof Callback, readError, typeof SameName].join();
            """).AsString());
    }

    [Fact]
    public void AssertionsAndGenericCallsKeepValuesIdentityAndEvaluationOrder()
    {
        Assert.Equal("true,true,true,true,true,true,3,2", Evaluate("""
            let hits = 0;
            const original = { n: 1 };
            function get<T>(): T { hits++; return original; }
            const a = get<Array<Array<number>>>();
            const b = get<number>() as string;
            const c = <number>get<boolean>();
            const d = original satisfies { n: string };
            const e = original!;
            const f = { n: 1 } as const;
            f.n = 2;
            [a === original, b === original, c === original, d === original, e === original,
             (null!) === null, hits, f.n].join();
            """).AsString());
    }

    [Fact]
    public void MixedModuleListsRetainValueBindingsAndOriginalRequestOrder()
    {
        var root = JsCompiler.CompileModule("""
            export type { External } from './never-resolved.ts';
            export type * from './never-resolved.ts';
            export { type Hidden, item as forwarded } from './forward.js';
            import type { Missing } from './also-never-resolved.ts';
            import type * as Types from './also-never-resolved.ts';
            import { type Shape, type as kind, amount } from './values.ts';
            import './forward.js';
            export interface PublicShape { amount: number; }
            export type PublicAlias = Shape;
            type Local = number;
            export { type Local, amount as publicAmount };
            export const result: string = [kind, amount, typeof Shape, typeof Missing, ...globalThis.effects].join();
            """, TypeScript);
        Assert.Equal(new[] { "./forward.js", "./values.ts" }, root.RequestedModules);

        var resolver = new JsDictionaryModuleResolver()
            .Add("forward.js", "globalThis.effects.push('forward'); export const item = 7;")
            .Add("values.ts", JsCompiler.CompileModule("""
                globalThis.effects.push('values');
                export type Shape = { amount: number };
                export const type = 'value';
                export const amount: number = 42;
                """, TypeScript));
        using var engine = new JsEngine();
        engine.Execute("globalThis.effects = [];");
        var module = engine.LoadModule(root, resolver, "root.ts");
        Assert.Equal(new[] { "forwarded", "publicAmount", "result" }, module.ExportNames);
        Assert.Equal("value,42,undefined,undefined,forward,values", module.GetValue("result").AsString());
        Assert.Equal(7, module.GetValue("forwarded").AsInt32());
        Assert.Equal(42, module.GetValue("publicAmount").AsInt32());
    }

    [Theory]
    [InlineData("import {} from './side-effect.js';")]
    [InlineData("export {} from './side-effect.js';")]
    [InlineData("import { type Missing } from './side-effect.js';")]
    [InlineData("export { type Missing } from './side-effect.js';")]
    public void EmptyRuntimeSpecifierListsStillRequestTheirModule(string declaration)
    {
        var root = JsCompiler.CompileModule(declaration + "\nexport const runs: number = globalThis.runs;", TypeScript);
        Assert.Equal(new[] { "./side-effect.js" }, root.RequestedModules);
        var resolver = new JsDictionaryModuleResolver().Add("side-effect.js", "globalThis.runs = (globalThis.runs ?? 0) + 1;");
        using var engine = new JsEngine();
        var module = engine.LoadModule(root, resolver, "root.ts");
        Assert.Equal(new[] { "runs" }, module.ExportNames);
        Assert.Equal(1, module.GetValue("runs").AsInt32());
    }

    [Fact]
    public void ErasurePreservesJavaScriptAmbiguitiesRegexAndTemplates()
    {
        Assert.Equal("true,8,4,7,1,type X = number; number:3", Evaluate("""
            const type = 1, as = 2, satisfies = 3;
            const comparison = type < as && satisfies > as;
            const shift = 32 >> as;
            const quotient = 48 / 4 / 3;
            const o = { type: 3, as: 4, satisfies: 5 };
            const { as: renamed } = o;
            const conditional = comparison ? o.type + renamed : o.satisfies;
            let matches: number = 0;
            if (conditional) /[<>()?!:]/.test('!') && matches++;
            const text = `type X = number; ${`${typeof (o.type as number)}:${satisfies}`}`;
            [comparison, shift, quotient, conditional, matches, text].join();
            """).AsString());
    }

    [Theory]
    [InlineData("if (true) !(false);")]
    [InlineData("function decl() {} !(false);")]
    public void PrefixNegationAfterAStatementIsNotANonNullAssertion(string source)
    {
        Assert.True(Evaluate(source).AsBoolean());
    }

    [Fact]
    public void TernaryColonIsNotAnArrowReturnTypeAnnotation()
    {
        // `x` is never read: the true branch is separate from the arrow in the false branch.
        Assert.Equal(7, Evaluate("const pick = false ? (x) : y => y; pick(7);").AsInt32());
    }

    [Fact]
    public void ErasurePreservesStrictDirectiveAndAutomaticSemicolonInsertion()
    {
        Assert.Equal("true,true,true,false", Evaluate("""
            'use strict';
            type Value = number
            function strictReceiver(): unknown { return this; }
            function lineBreak(): unknown {
                return
                <Value>42
            }
            function sameLine(value: boolean): boolean {
                return value!
            }
            let value: boolean = true
            const result = [strictReceiver() === undefined, lineBreak() === undefined, sameLine(value), !value]
            result.join()
            """).AsString());
        // An assertion expression is not a directive, even if its runtime value is a directive string.
        Assert.True(Evaluate("'use strict' as string; (function (): any { return this; })() === globalThis;").AsBoolean());
        Assert.True(Evaluate("<string>'use strict'; (function (): any { return this; })() === globalThis;").AsBoolean());
        Assert.True(Evaluate("'<test>'!; 'use strict'; (function () { return this; })() === globalThis;").AsBoolean());
    }

    [Fact]
    public void ExplicitStrictOptionStillAppliesAfterErasure()
    {
        using var engine = new JsEngine();
        var script = JsCompiler.CompileScript("function receiver(): unknown { return this; } receiver();",
            new JsCompileOptions { EnableTypeScript = true, Strict = true });
        Assert.True(engine.Evaluate(script).IsUndefined);
    }

    [Fact]
    public void RemovingATypeDeclarationDoesNotJoinAdjacentStatements()
    {
        Assert.Equal("a,b", Evaluate("""
            const calls: string[] = [];
            function a() { calls.push('a'); return () => calls.push('continued'); }
            function b() { calls.push('b'); }
            a()
            type Erased = number
            (b)()
            calls.join()
            """).AsString());
    }

    [Theory]
    [InlineData("(other)()")]
    [InlineData("[other()]")]
    [InlineData("`${other()}`")]
    public void RemovingAnAssertionDoesNotJoinAdjacentStatements(string nextStatement)
    {
        Assert.Equal("first,other", Evaluate($$"""
            const calls: string[] = [];
            function first() {
                calls.push('first');
                const result = () => calls.push('joined');
                Object.defineProperty(result, 'key', { get() { calls.push('indexed'); } });
                return result;
            }
            function other() { calls.push('other'); return 'key'; }
            first() as Function
            {{nextStatement}};
            calls.join();
            """).AsString());
    }

    [Theory]
    [InlineData("let n: number = 1; n\n!n")]
    [InlineData("let n: number = 1; n /*\r\n*/ !n")]
    public void NonNullAssertionCannotStartOnAnotherLine(string source)
    {
        Assert.False(Evaluate(source).AsBoolean());
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    public void CompileDiagnosticsUseOriginalSourceCoordinates(string lineSeparator)
    {
        // The return annotation's newline cannot remain before the emitted JavaScript `=>`.
        var source = string.Join(lineSeparator, "type Value = number;", "const f = ():", "    Value => 1;",
            "const value: '\U0001F4A1' = 1; const = 2;");
        var error = Assert.Throws<JsCompileException>(() => JsCompiler.CompileScript(source,
            new JsCompileOptions { EnableTypeScript = true, SourceName = "original.ts" }));
        Assert.Equal("SyntaxError", error.Code);
        Assert.Equal("original.ts", error.SourceName);
        Assert.Equal(4, error.Line);
        Assert.Equal(30, error.Column); // the second '=' on line 4, counting UTF-16 code units
    }

    [Fact]
    public void RetainSourceReturnsOriginalFunctionTextAndDoesNotAffectStackLocations()
    {
        const string function = "function fail(message: string): never { throw new Error(message); }";
        const string original = "type Failure = string;\r\n" + function + "\r\nfail('boom' as Failure);";
        const string erased = "                      \r\nfunction fail(message        )        { throw new Error(message); }\r\nfail('boom'           );";
        const string name = "original.ts";
        using var typed = new JsEngine();
        using var plain = new JsEngine();
        var withoutRetention = JsCompiler.CompileScript(original,
            new JsCompileOptions { EnableTypeScript = true, RetainSource = false, SourceName = name });
        var expected = Assert.Throws<JsException>(() => plain.Evaluate(JsCompiler.CompileScript(erased, new JsCompileOptions { SourceName = name })));
        var actual = Assert.Throws<JsException>(() => typed.Evaluate(withoutRetention));
        Assert.Contains("fail (original.ts:2:", actual.JsStackTrace);
        Assert.Equal(expected.JsStackTrace, actual.JsStackTrace);
        Assert.Equal("function fail() { [native code] }", typed.Evaluate("fail.toString()").AsString());
        Assert.Equal(function, Evaluate("type Failure = string;\n" + function + "\nfail.toString();").AsString());
    }

    [Theory]
    [InlineData("(<T>(x: T) => x! as T satisfies T).toString()", "<T>(x: T) => x! as T satisfies T")]
    [InlineData("((() => {}) as Function).toString()", "() => {}")]
    public void RetainedArrowSourceIncludesOwnedSyntaxButNotAnOuterAssertion(string source, string expected)
    {
        Assert.Equal(expected, Evaluate(source).AsString());
    }

    [Fact]
    public void MultilineArrowReturnTypeKeepsOriginalSourceAndStackLines()
    {
        const string arrow = "(n: number):\r\n    number => {\r\n    throw new Error('boom');\r\n}";
        var script = JsCompiler.CompileScript("const fail = " + arrow + ";\r\nfail.toString();",
            new JsCompileOptions { EnableTypeScript = true, SourceName = "arrow.ts" });
        using var engine = new JsEngine();
        Assert.Equal(arrow, engine.Evaluate(script).AsString());
        var error = Assert.Throws<JsException>(() => engine.Evaluate("fail(1);"));
        Assert.Contains("fail (arrow.ts:3:", error.JsStackTrace);
    }

    [Fact]
    public void CompilationCountsTheOriginalSourceAndRemainingAst()
    {
        Assert.Equal("SourceTooLarge", Assert.Throws<JsCompileException>(() => JsCompiler.CompileScript(
            "type Erased = number; 1;", new JsCompileOptions { EnableTypeScript = true, MaxSourceLength = 8 })).Code);
        string manyNodes = "let n: number = 0; " + string.Concat(Enumerable.Repeat("n += 1; ", 100));
        Assert.Equal("TooManyNodes", Assert.Throws<JsCompileException>(() => JsCompiler.CompileScript(
            manyNodes, new JsCompileOptions { EnableTypeScript = true, MaxNodes = 50 })).Code);
        string erasedNodes = "type Union = " + string.Join(" | ", Enumerable.Repeat("unknown", 100)) + ";";
        Assert.Equal("TooManyNodes", Assert.Throws<JsCompileException>(() => JsCompiler.CompileScript(
            erasedNodes, new JsCompileOptions { EnableTypeScript = true, MaxNodes = 50 })).Code);
    }

    [Fact]
    public void ErasureHonorsNestingLimitEvenInTypeOnlySyntax()
    {
        string nestedType = "type Deep = " + new string('(', 80) + "number" + new string(')', 80) + ";";
        Assert.Equal("NestingTooDeep", Assert.Throws<JsCompileException>(() => JsCompiler.CompileScript(
            nestedType, new JsCompileOptions { EnableTypeScript = true, MaxNestingDepth = 16 })).Code);
    }

    [Fact]
    public void TypeScriptCompilationHonorsTimeoutAndCancellation()
    {
        string source = "type Union = " + string.Join(" | ", Enumerable.Repeat("unknown", 1000)) + ";";
        Assert.Equal("CompileTimeout", Assert.Throws<JsCompileException>(() => JsCompiler.CompileScript(
            source, new JsCompileOptions { EnableTypeScript = true, Timeout = TimeSpan.Zero })).Code);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => JsCompiler.CompileScript(source, TypeScript, cancelled.Token));
    }

    [Theory]
    [InlineData("enum Color { Red }")]
    [InlineData("namespace Counter { export const value = 1; }")]
    [InlineData("class Counter { constructor(public value: number) {} }")]
    [InlineData("const value = <div />;")]
    [InlineData("type Broken = ;")]
    [InlineData("const value: = 1;")]
    public void UnsupportedAndMalformedSyntaxIsNotSilentlyErased(string source)
    {
        var error = Assert.Throws<JsCompileException>(() => JsCompiler.CompileScript(source, TypeScript));
        Assert.Equal(1, error.Line);
        Assert.True(error.Column > 0);
    }

    [Fact]
    public void AssertionTypesEraseCompletelyOrRejectPartialTypes()
    {
        Assert.Equal(8, Evaluate("const x = 8;\nx as number | `5`;").AsInt32());
        Assert.Equal(8, Evaluate("const x = 8;\nx satisfies number | `5`;").AsInt32());
        Assert.Equal(1, Evaluate("const a = 1;\nconst y = a as keyof\n{x: number}\n;\ny;").AsInt32());
        Assert.Equal("a", Evaluate("const key: keyof 'abc' = 'a'; key;").AsString());
        Assert.Equal(1, Evaluate("const values = [1] as readonly number[]; values.length;").AsInt32());
        Assert.Equal(7, Evaluate("type K = keyof\n{x: number}; type V = keyof 1; 7;").AsInt32());
        Assert.Equal("axb", Evaluate("type T = `a${string}b`; const s: T = 'axb'; s;").AsString());
    }

    [Theory]
    [InlineData("const x = 1; x as number | { [K in keyof X]: Y };")]
    [InlineData("const x = 1; x satisfies number & { [K in keyof X]: Y };")]
    [InlineData("const x = 1; x as import('./x').T;")]
    [InlineData("const x = 1; x as typeof import('./x');")]
    [InlineData("const x = 1; x as new () => object;")]
    [InlineData("const x = 1; x as number extends string ? true : false;")]
    [InlineData("const x = 1; x as number();")]
    [InlineData("const x = 1; x as number?.toString;")]
    [InlineData("const x = 1; x as number = 2;")]
    [InlineData("const x = 1; x as number++;")]
    [InlineData("const x = 1; x as number `x`;")]
    public void UnsupportedAssertionTypesFailInsteadOfLeavingJavaScript(string source)
    {
        var error = Assert.Throws<JsCompileException>(() => JsCompiler.CompileScript(source, TypeScript));
        Assert.Equal("SyntaxError", error.Code);
        Assert.Equal(1, error.Line);
        Assert.True(error.Column > 0);
    }

    [Fact]
    public void DefaultInitializersWithNestedGenericSignaturesErase()
    {
        Assert.Equal("9,8,x,2", Evaluate("""
            function arrowDefault(a = (x: number): Map<string, number> => x, b: number = 9) { return a(b); }
            function functionDefault(a = function (x: number): Map<string, number> { return x; }, b: number = 8) { return a(b); }
            function genericArrow(a = <T, U>(x: T, y: U): [T, U] => [x, y], b: number = 2) { return a('x', b)[0] + ',' + b; }
            [arrowDefault(), functionDefault(), genericArrow()].join();
            """).AsString());
        Assert.Equal(2, Evaluate("""
            function g<T>(x: T): T { return x; }
            function f(a = g<Array<number>>([1]).length, b: number = 2) { return b; }
            f();
            """).AsInt32());
    }

    [Fact]
    public void ErasureEmitsTheSameBytecodeAsUntypedJavaScript()
    {
        var typed = JsCompiler.CompileScript("""
            interface Unused { n: number; }
            type NumberAlias = number;
            function identity<T>(value: T): T { return value!; }
            const n: NumberAlias = identity<NumberAlias>(42 as number);
            n satisfies NumberAlias;
            """, TypeScript);
        var plain = JsCompiler.CompileScript("""
            function identity(value) { return value; }
            const n = identity(42);
            n;
            """);
        Assert.Equal(plain.Disassemble(), typed.Disassemble());
    }
}
