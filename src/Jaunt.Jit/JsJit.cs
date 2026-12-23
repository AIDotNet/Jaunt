using System;
using System.Runtime.CompilerServices;

namespace Jaunt.Jit;

/// <summary>
/// Convenience helpers for creating JIT-accelerated <see cref="JsEngine"/> instances and configuring
/// <see cref="JsEngineOptions"/> with <see cref="JsJitCompiler"/>.
/// </summary>
public static class JsJit
{
    /// <summary>True when the current .NET runtime supports JIT compiling dynamically emitted IL into native machine code.</summary>
    public static bool IsSupported => RuntimeFeature.IsDynamicCodeCompiled;

    /// <summary>Creates a <see cref="JsEngine"/> with JIT compilation enabled.</summary>
    public static JsEngine CreateEngine(JsJitOptions? jitOptions = null, JsEngineOptions? baseOptions = null)
    {
        var compiler = jitOptions == null ? JsJitCompiler.Default : new JsJitCompiler(jitOptions);
        var opts = baseOptions == null
            ? new JsEngineOptions { JitCompiler = compiler }
            : CloneWithJit(baseOptions, compiler);
        return new JsEngine(opts);
    }

    /// <summary>Creates a <see cref="JsEngineOptions"/> configured with <see cref="JsJitCompiler"/>.</summary>
    public static JsEngineOptions CreateOptions(JsJitOptions? jitOptions = null) =>
        new() { JitCompiler = jitOptions == null ? JsJitCompiler.Default : new JsJitCompiler(jitOptions) };

    /// <summary>Returns a copy of <paramref name="options"/> with <see cref="JsEngineOptions.JitCompiler"/> set.</summary>
    public static JsEngineOptions WithJit(this JsEngineOptions options, IJsJitCompiler? compiler = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        return CloneWithJit(options, compiler ?? JsJitCompiler.Default);
    }

    private static JsEngineOptions CloneWithJit(JsEngineOptions o, IJsJitCompiler compiler) => new()
    {
        Profile = o.Profile,
        Limits = o.Limits,
        TimeZone = o.TimeZone,
        Clock = o.Clock,
        ExposeHostExceptionMessages = o.ExposeHostExceptionMessages,
        UnhandledRejection = o.UnhandledRejection,
        ModuleResolver = o.ModuleResolver,
        CompileOptions = o.CompileOptions,
        CanBlock = o.CanBlock,
        JitCompiler = compiler,
    };
}
