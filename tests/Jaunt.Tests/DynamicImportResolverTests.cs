using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jaunt;
using Jaunt.Compiler;
using Xunit;

namespace Jaunt.Tests;

public class DynamicImportResolverTests
{
    private delegate void DynamicImportStart(string specifier, string? referrerId, IReadOnlyDictionary<string, string> attributes,
        JsDynamicImportPhase phase, CancellationToken cancellationToken, Action<JsModuleSource?, Exception?> complete);

    private sealed class DelegateDynamicResolver : IJsDynamicModuleResolver
    {
        private readonly DynamicImportStart _start;
        public int Calls;
        public DelegateDynamicResolver(DynamicImportStart start) => _start = start;
        public JsModuleSource? Resolve(string specifier, string? referrerId) => null;
        public JsModuleSource? Resolve(string specifier, string? referrerId, IReadOnlyDictionary<string, string> attributes)
            => Resolve(specifier, referrerId);
        public void ResolveDynamicImport(string specifier, string? referrerId, IReadOnlyDictionary<string, string> attributes,
            JsDynamicImportPhase phase, CancellationToken cancellationToken, Action<JsModuleSource?, Exception?> complete)
        {
            Interlocked.Increment(ref Calls);
            _start(specifier, referrerId, attributes, phase, cancellationToken, complete);
        }
    }

    private static JsModule Module(string source, string name)
        => JsCompiler.CompileModule(source, new JsCompileOptions { SourceName = name });

    [Fact]
    public async Task AsyncResolverCompletionWakesEvaluateAsync()
    {
        var started = new TaskCompletionSource<Action<JsModuleSource?, Exception?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new DelegateDynamicResolver((specifier, referrer, attributes, phase, token, complete) =>
        {
            Assert.Equal("lazy.js", specifier);
            Assert.Equal(JsDynamicImportPhase.Evaluation, phase);
            started.TrySetResult(complete);
        });
        var module = Module("export const value = 42;", "lazy.js");

        using var engine = new JsEngine(new JsEngineOptions
        {
            Limits = new JsLimits { Timeout = TimeSpan.FromSeconds(10) }
        });
        engine.SetDynamicModuleResolver(resolver);

        var evaluating = engine.EvaluateAsync(
            "(async () => (await import('lazy.js')).value)()",
            new JsExecutionOptions { Timeout = TimeSpan.FromSeconds(5) }).AsTask();
        var complete = await started.Task;

        // Deliver from another thread after EvaluateAsync has entered its async pump.
        _ = Task.Run(async () =>
        {
            await Task.Delay(30);
            complete(new JsModuleSource("lazy.js", module), null);
        });

        Assert.Equal(42, (await evaluating).AsInt32());
    }

    [Fact]
    public async Task MaxModulesIsPropagatedInsteadOfRejectingAsTypeError()
    {
        var resolver = new DelegateDynamicResolver((specifier, referrer, attributes, phase, token, complete) =>
            complete(new JsModuleSource(specifier, Module($"export const name = '{specifier}';", specifier)), null));

        using var engine = new JsEngine(new JsEngineOptions { Limits = new JsLimits { MaxModules = 1 } });
        engine.SetDynamicModuleResolver(resolver);

        var ex = await Assert.ThrowsAsync<JsLimitExceededException>(async () =>
            await engine.EvaluateAsync("""
                (async () => {
                    await import('first.js');
                    await import('second.js');
                })()
                """));

        Assert.Equal(JsLimitKind.Modules, ex.Kind);
        Assert.False(engine.IsFaulted);
    }

    [Fact]
    public async Task CancelledTokenStopsDynamicImportBeforeModuleEvaluation()
    {
        using var cts = new CancellationTokenSource();
        int sideEffect = 0;
        var resolver = new DelegateDynamicResolver((specifier, referrer, attributes, phase, token, complete) =>
        {
            cts.Cancel();
            complete(new JsModuleSource(specifier, Module("mark(); export const value = 1;", specifier)), null);
        });

        using var engine = new JsEngine();
        engine.SetFunction("mark", () => { sideEffect++; });
        engine.SetDynamicModuleResolver(resolver);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await engine.EvaluateAsync("(async () => { await import('cancel.js'); return 1; })()", cancellationToken: cts.Token));

        Assert.Equal(0, sideEffect);
        Assert.True(engine.IsFaulted);
    }

    [Fact]
    public async Task ReferrerResolverIsNotBypassedByGlobalDynamicResolver()
    {
        using var engine = new JsEngine();
        int dynamicCalls = 0;
        engine.SetDynamicModuleResolver(new DelegateDynamicResolver((specifier, referrer, attributes, phase, token, complete) =>
        {
            dynamicCalls++;
            complete(null, new InvalidOperationException("global dynamic resolver must not be used"));
        }));
        var resolver = new JsDictionaryModuleResolver()
            .Add("dep.js", "export const value = 'from-referrer';")
            .Add("main.js", "const m = await import('./dep.js'); export const result = m.value;");

        var instance = await engine.LoadModuleAsync(
            Module("export { result } from './main.js';", "root.js"), resolver, "root.js");

        Assert.Equal("from-referrer", instance.GetValue("result").AsString());
        Assert.Equal(0, dynamicCalls);
    }

    [Fact]
    public void EmptyConstructorNameFallsBackToError()
    {
        using var engine = new JsEngine();
        var ex = Assert.Throws<JsException>(() =>
            engine.Evaluate("throw { constructor: { name: '' }, message: 'hello' }"));
        Assert.Equal("Error", ex.Name);
        Assert.Equal("hello", ex.ErrorMessage);
        Assert.Equal("Error: hello", ex.Message);

        var described = JsException.FromThrownValue(ex.ThrownValue);
        Assert.Equal("Error", described.Name);
        Assert.Equal("hello", described.ErrorMessage);
    }
}
