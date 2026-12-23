using System.Diagnostics;
using System.Text.Json;
using Jaunt;
using Jaunt.Jit;

namespace Jaunt.Benchmarks;

/// <summary>
/// Head-to-head benchmark comparing Jaunt Interpreter vs Jaunt.Jit (Tiered + Tier 2 Optimizing + FastCall + OSR)
/// across QuickBench workloads and the full 59-workload cross-engine corpus.
/// </summary>
public static class JitBench
{
    private static readonly (string Name, string Source, int Iterations)[] QuickCases =
    {
        ("numeric-loop", Workloads.NumericLoop, 200),
        ("fib(20)", Workloads.Fib, 200),
        ("objects", Workloads.Objects, 80),
        ("arrays", Workloads.Arrays, 80),
        ("strings", Workloads.Strings, 80),
        ("classes", Workloads.Classes, 80),
        ("json", Workloads.Json, 80),
        ("small-call", Workloads.Small, 200_000),
    };

    public static void RunQuick(string[] filter)
    {
        Console.WriteLine($"{"workload",-15} {"Interp (µs)",13} {"JIT (µs)",13} {"speedup",9}  {"T1/T2/FC/OSR/Deopt",-22}  status");
        double geoProduct = 1.0;
        int geoCount = 0;

        foreach (var (name, src, iters) in QuickCases)
        {
            if (filter.Length > 0 && !filter.Any(f => name.Contains(f, StringComparison.OrdinalIgnoreCase))) continue;
            var (ti, ri) = Measure(src, iters, jit: null);
            var jit = new JsJitCompiler(new JsJitOptions { Mode = JsJitMode.Tiered, CallThreshold = 4, Tier2Threshold = 12, LoopThreshold = 64 });
            var (tj, rj) = Measure(src, iters, jit);
            var st = jit.GetStatistics();
            double speedup = ti / tj;
            geoProduct *= speedup;
            geoCount++;
            string status = ri == rj ? "OK" : $"MISMATCH {ri} vs {rj}";
            Console.WriteLine($"{name,-15} {ti,13:F2} {tj,13:F2} {speedup,8:F2}x  {st.Tier1Compilations}/{st.Tier2Compilations}/{st.FastCallCompilations}/{st.OsrEntries}/{st.Deoptimizations,-14}  {status}");
        }

        if (geoCount > 0)
            Console.WriteLine($"{"GEOMEAN",-15} {"",13} {"",13} {Math.Pow(geoProduct, 1.0 / geoCount),8:F2}x");
    }

    public static void RunCross(string[] args)
    {
        string repoRoot = FindRepoRoot();
        string workloadsDir = Path.Combine(repoRoot, "bench", "cross", "workloads");
        string? filter = args.Length > 0 ? args[0] : null;
        var files = Directory.GetFiles(workloadsDir, "*.js", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        Console.WriteLine($"{"workload",-34} {"Interp (µs)",12} {"JIT (µs)",12} {"speedup",9}  {"T1/T2/FC/Deopt/ms",-19}  status");
        double geoAll = 1.0;
        int countAll = 0;
        var catGeo = new Dictionary<string, (double Prod, int Count)>();

        foreach (var file in files)
        {
            string rel = Path.GetRelativePath(workloadsDir, file).Replace('\\', '/');
            string name = rel.EndsWith(".js", StringComparison.Ordinal) ? rel[..^3] : rel;
            if (filter != null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            string cat = name.Split('/')[0];
            string src = File.ReadAllText(file);

            var (ti, ri) = MeasureCross(src, jit: null);
            var jit = new JsJitCompiler(new JsJitOptions { Mode = JsJitMode.Tiered, CallThreshold = 2, Tier2Threshold = 6, LoopThreshold = 64 });
            var (tj, rj) = MeasureCross(src, jit);
            var st = jit.GetStatistics();
            double speedup = ti / tj;
            string status = ri == rj ? "OK" : $"MISMATCH";
            if (status == "OK")
            {
                geoAll *= speedup;
                countAll++;
                var (p, c) = catGeo.GetValueOrDefault(cat, (1.0, 0));
                catGeo[cat] = (p * speedup, c + 1);
            }
            Console.WriteLine($"{name,-34} {ti,12:F1} {tj,12:F1} {speedup,8:F2}x  {st.Tier1Compilations}/{st.Tier2Compilations}/{st.FastCallCompilations}/{st.Deoptimizations}/{st.TotalCompileTime.TotalMilliseconds:F1}ms  {status}");
        }

        Console.WriteLine("\n--- Category Geomean Speedup (JIT vs Interpreter) ---");
        foreach (var (cat, (p, c)) in catGeo.OrderBy(kv => kv.Key))
            Console.WriteLine($"  {cat,-16} {Math.Pow(p, 1.0 / c),6:F2}x  ({c} workloads)");
        if (countAll > 0)
            Console.WriteLine($"  {"OVERALL",-16} {Math.Pow(geoAll, 1.0 / countAll),6:F2}x  ({countAll} workloads)");
    }

    private static (double us, string result) Measure(string src, int iters, JsJitCompiler? jit)
    {
        var script = JsCompiler.CompileScript(src);
        using var engine = new JsEngine(jit == null ? null : new JsEngineOptions { JitCompiler = jit });
        engine.Evaluate(script);
        var main = engine.GetFunction("main");
        JsValue r = default;
        var warm = Stopwatch.StartNew();
        for (int i = 0; warm.ElapsedMilliseconds < 400 || i < 40; i++) r = engine.Invoke(main, JsValue.From(i));
        var samples = new List<double>();
        for (int round = 0; round < 5; round++)
        {
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < iters; i++) r = engine.Invoke(main, JsValue.From(i));
            samples.Add(sw.Elapsed.TotalMicroseconds / iters);
        }
        samples.Sort();
        return (samples[2], r.ToString());
    }

    private static (double us, string result) MeasureCross(string src, JsJitCompiler? jit)
    {
        var script = JsCompiler.CompileScript(src);
        using var engine = new JsEngine(jit == null ? null : new JsEngineOptions { JitCompiler = jit });
        engine.Evaluate(script);
        var main = engine.GetFunction("main");
        JsValue r = default;
        var warm = Stopwatch.StartNew();
        int warmCalls = 0;
        while (warmCalls < 20 && warm.ElapsedMilliseconds < 250) { r = engine.Invoke(main); warmCalls++; }
        var sw = Stopwatch.StartNew();
        int calls = 0;
        while (calls < 3 || sw.ElapsedMilliseconds < 120) { r = engine.Invoke(main); calls++; }
        return (sw.Elapsed.TotalMicroseconds / calls, r.ToString());
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Jaunt.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? Directory.GetCurrentDirectory();
    }
}
