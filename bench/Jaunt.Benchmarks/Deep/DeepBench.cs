using System.Diagnostics;
using System.Globalization;
using System.Text;
using Jaunt.CrossBench;

namespace Jaunt.Benchmarks.Deep;

/// <summary>Entry point for <c>--deep</c>: runs the selected dimensions, writes results.json/report.md and gates a baseline.</summary>
public static class DeepBench
{
    public static int Run(string[] args)
    {
        if (!DeepOptions.TryParse(args, out DeepOptions o, out string? parseError))
        {
            Console.Error.WriteLine("deep: " + parseError);
            Console.Error.WriteLine(Usage);
            return 2;
        }
        if (o.ShowHelp) { Console.WriteLine(Usage); return 0; }
        if (o.ShowList) { PrintList(); return 0; }
        if (o.SelfCheck) return SelfCheck();

        string repoRoot = FindRepoRoot();
        o.ResolvePaths(repoRoot);

        if (!Directory.Exists(o.WorkloadsDir))
        {
            Console.Error.WriteLine($"deep: workload directory '{o.WorkloadsDir}' does not exist.");
            return 2;
        }

        var all = CrossProtocol.Workloads(o.WorkloadsDir, "").ToList();
        var selected = CrossProtocol.Workloads(o.WorkloadsDir, o.Filter).ToList();
        bool corpus = o.Has("latency") || o.Has("memory");
        if (corpus && selected.Count == 0)
        {
            Console.Error.WriteLine($"deep: filter '{o.Filter}' matched no workload under '{o.WorkloadsDir}'.");
            return 2;
        }

        Dictionary<string, string> expected = File.Exists(o.ExpectedPath)
            ? CrossProtocol.ReadExpected(o.ExpectedPath)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        if (corpus && expected.Count == 0)
            Console.Error.WriteLine($"deep: warning: expected results '{o.ExpectedPath}' not found; workload results will not be validated.");

        string? concSource = SourceFor(all, o.ConcWorkload);
        string? soakSource = SourceFor(all, o.SoakWorkload);

        if (o.BaselinePath is not null && !File.Exists(o.BaselinePath))
        {
            Console.Error.WriteLine($"deep: baseline '{o.BaselinePath}' does not exist.");
            return 2;
        }

        try
        {
            DeepIo.EnsureParent(o.ResultsJson);
            DeepIo.EnsureParent(o.ReportMarkdown);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"deep: output directory is not writable: {ex.Message}");
            return 2;
        }

        var process = Process.GetCurrentProcess();
        ProcessPriorityClass originalPriority;
        try { originalPriority = process.PriorityClass; } catch { originalPriority = ProcessPriorityClass.Normal; }

        var run = new DeepRun
        {
            Label = o.Label,
            CommandLine = "dotnet Jaunt.Benchmarks --deep " + string.Join(' ', args),
            StartedAtUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Dimensions = o.Dimensions.ToList(),
            Environment = DeepEnvironment.Capture(),
            Protocol = new DeepProtocolSettings
            {
                WarmMs = (int)o.WarmMs,
                WarmMaxMs = (int)o.WarmMaxMs,
                WarmMinCalls = o.WarmMinCalls,
                LatencyTargetMs = (int)o.LatencyTargetMs,
                LatencyTargetCalls = o.LatencyTargetCalls,
                LatencyMaxMs = (int)o.LatencyMaxMs,
                LatencyMaxCalls = o.LatencyMaxCalls,
                Samples = o.Samples,
            },
        };
        List<string> environmentWarnings = run.Environment.Warnings();
        var total = Stopwatch.StartNew();
        double? controlBefore = null;

        try
        {
            if (o.HighPriority)
            {
                try { process.PriorityClass = ProcessPriorityClass.High; }
                catch (Exception ex) { run.Errors.Add(new DeepError { Dimension = "environment", Case = "priority", Message = ex.Message }); }
            }

            if (!o.NoControl)
            {
                try { controlBefore = DeepLatencyMemory.ControlUs(); }
                catch (Exception ex) { run.Errors.Add(new DeepError { Dimension = "control", Case = "drift-before", Message = ex.Message }); }
            }

            if (o.Has("latency") || o.Has("memory"))
            {
                Console.WriteLine("[deep] latency/memory ...");
                try { DeepLatencyMemory.Run(o, run, selected, expected, o.Has("latency"), o.Has("memory")); }
                catch (Exception ex) { run.Errors.Add(new DeepError { Dimension = "latency/memory", Case = "*", Message = ex.GetType().Name + ": " + ex.Message }); }
            }

            if (o.Has("concurrency"))
            {
                Console.WriteLine("[deep] concurrency ...");
                if (concSource is null)
                    run.Errors.Add(new DeepError { Dimension = "concurrency", Case = o.ConcWorkload, Message = "workload not found in corpus" });
                else
                    try { DeepConcurrency.Run(o, run, concSource); }
                    catch (Exception ex) { run.Errors.Add(new DeepError { Dimension = "concurrency", Case = "*", Message = ex.GetType().Name + ": " + ex.Message }); }
            }

            if (o.Has("compile"))
            {
                Console.WriteLine("[deep] compile ...");
                try { DeepCompile.Run(o, run); }
                catch (Exception ex) { run.Errors.Add(new DeepError { Dimension = "compile", Case = "*", Message = ex.GetType().Name + ": " + ex.Message }); }
            }

            if (o.Has("host"))
            {
                Console.WriteLine("[deep] host boundary ...");
                try { DeepHost.Run(o, run); }
                catch (Exception ex) { run.Errors.Add(new DeepError { Dimension = "host", Case = "*", Message = ex.GetType().Name + ": " + ex.Message }); }
            }

            if (o.Has("limits"))
            {
                Console.WriteLine("[deep] limits and cancellation ...");
                try { DeepLimits.Run(o, run); }
                catch (Exception ex) { run.Errors.Add(new DeepError { Dimension = "limits", Case = "*", Message = ex.GetType().Name + ": " + ex.Message }); }
            }

            if (o.Has("soak"))
            {
                Console.WriteLine("[deep] soak ...");
                if (soakSource is null)
                    run.Errors.Add(new DeepError { Dimension = "soak", Case = o.SoakWorkload, Message = "workload not found in corpus" });
                else
                    try { DeepSoak.Run(o, run, soakSource); }
                    catch (Exception ex) { run.Errors.Add(new DeepError { Dimension = "soak", Case = "*", Message = ex.GetType().Name + ": " + ex.Message }); }
            }

            if (controlBefore is > 0)
            {
                try
                {
                    double after = DeepLatencyMemory.ControlUs();
                    run.ControlDriftPercent = (after - controlBefore.Value) / controlBefore.Value * 100.0;
                }
                catch (Exception ex) { run.Errors.Add(new DeepError { Dimension = "control", Case = "drift-after", Message = ex.Message }); }
            }

            total.Stop();
            run.DurationMs = (long)total.Elapsed.TotalMilliseconds;
            run.Status = run.Errors.Count == 0 ? "ok" : "partial";
            DeepMetrics.Build(run);

            int exit = 0;
            if (o.BaselinePath is not null)
            {
                BaselineFile? baseline = DeepIo.ReadBaseline(o.BaselinePath, out string? baselineError);
                if (baseline is null)
                {
                    run.Errors.Add(new DeepError { Dimension = "baseline", Case = o.BaselinePath, Message = baselineError ?? "could not read baseline" });
                    run.Status = "partial";
                    exit = 2;
                }
                else
                {
                    (DeepComparison comparison, List<string> strictIssues) = DeepGate.Compare(o, run, baseline);
                    run.Comparison = comparison;
                    if (o.StrictBaseline && strictIssues.Count > 0)
                    {
                        foreach (string issue in strictIssues) Console.Error.WriteLine("deep: strict baseline: " + issue);
                        exit = 2;
                    }
                    if (o.Gate && !comparison.Passed) exit = Math.Max(exit, 1);
                }
            }

            if ((o.FailOnError || o.Gate) && run.Errors.Any(e => e.Severity != "unsupported") && !o.AllowErrors)
                exit = Math.Max(exit, 1);

            DeepIo.WriteResults(run, o.ResultsJson);
            DeepReport.Write(run, o.ReportMarkdown, environmentWarnings);
            if (o.SaveBaselinePath is not null) DeepIo.SaveBaseline(o.ResultsJson, o.SaveBaselinePath);

            Console.WriteLine();
            Console.WriteLine($"deep performance run finished in {run.DurationMs / 1000.0:F1} s");
            Console.WriteLine($"  results: {Path.GetFullPath(o.ResultsJson)}");
            Console.WriteLine($"  report:  {Path.GetFullPath(o.ReportMarkdown)}");
            if (run.Comparison is not null)
                Console.WriteLine($"  baseline: {(run.Comparison.Passed ? "PASS" : "FAIL")} (threshold {run.Comparison.GatePercent:F1}%)");
            if (run.Errors.Count > 0)
                Console.WriteLine($"  errors:  {run.Errors.Count} (see the report)");
            if (o.SaveBaselinePath is not null)
                Console.WriteLine($"  baseline saved: {Path.GetFullPath(o.SaveBaselinePath)}");
            return exit;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("deep: unexpected failure: " + ex);
            return 1;
        }
        finally
        {
            if (o.HighPriority)
            {
                try { process.PriorityClass = originalPriority; } catch { }
            }
        }
    }

    private static string? SourceFor(IReadOnlyList<(string Name, string Path)> workloads, string name)
    {
        foreach ((string n, string path) in workloads)
            if (string.Equals(n, name, StringComparison.Ordinal)) return File.ReadAllText(path);
        return null;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "bench", "cross", "workloads"))) return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    private static void PrintList()
    {
        Console.WriteLine("Deep performance dimensions (comma-separated; `all` runs every one):");
        Console.WriteLine();
        Console.WriteLine("  latency       per-invocation p50/p90/p99/p99.9/max over the 59-workload corpus   (~2-3 min)");
        Console.WriteLine("  memory        allocation, gen0/1/2, GC pause and retained delta (shares latency)  (+0 s)");
        Console.WriteLine("  concurrency   shared-script and FreshRealm plugin throughput at 1,2,4,cores  (~20-40 s)");
        Console.WriteLine("  compile       generated 1/4/16/64/256 KB sources, scaling exponent          (~10-20 s)");
        Console.WriteLine("  host          host->JS arities, JS->host typed/raw, JSON, DTO, plugin       (~10-20 s)");
        Console.WriteLine("  limits        timeout overshoot, cancel/interrupt latency, checkpoint cost  (~10-20 s)");
        Console.WriteLine("  soak          invoke and engine-churn retention screening                   (~40-60 s)");
        Console.WriteLine();
        Console.WriteLine("Defaults: --warm-ms 1000 --latency-target-ms 1000 --latency-target-calls 1000 --samples 7");
        Console.WriteLine("          --compile-sizes 1,4,16,64,256 --conc-levels 1,2,4,<ProcessorCount> --conc-ms 1000");
        Console.WriteLine("          --soak-seconds 15 --out artifacts/deep");
    }

    private static int SelfCheck()
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("selfcheck failed: " + message);
        }

        try
        {
            double[] sorted = { 1, 2, 3, 4, 5 };
            Check(Math.Abs(DeepStats.Percentile(sorted, 0) - 1) < 1e-9, "p0");
            Check(Math.Abs(DeepStats.Percentile(sorted, 50) - 3) < 1e-9, "p50");
            Check(Math.Abs(DeepStats.Percentile(sorted, 100) - 5) < 1e-9, "p100");

            (double slope, double intercept, double r2) = DeepStats.LinearRegression(new double[] { 0, 1, 2 }, new double[] { 1, 3, 5 });
            Check(Math.Abs(slope - 2) < 1e-9 && Math.Abs(intercept - 1) < 1e-9 && Math.Abs(r2 - 1) < 1e-9, "linear regression");

            var run = new DeepRun
            {
                Dimensions = new List<string> { "latency" },
                Environment = DeepEnvironment.Capture(),
                Protocol = new DeepProtocolSettings(),
            };
            run.Latency.Add(new LatencyRow
            {
                Workload = "check",
                N = 1000,
                P50Us = 100,
                P90Us = 110,
                P99Us = 120,
                MaxUs = 130,
                MeanUs = 105,
                AllocBPerCall = 10,
                Status = "ok",
            });
            DeepMetrics.Build(run);
            DeepMetric? p50 = run.Metrics.TryGetValue("latency.check.p50Us", out DeepMetric? found) ? found : null;
            Check(p50 is { Gate: true }, "latency p50 is not a gated metric");

            var baseline = new BaselineFile
            {
                Environment = run.Environment.ToFingerprint(),
                Protocol = run.Protocol.ToFingerprint(),
            };
            baseline.Metrics["latency.check.p50Us"] = new BaselineMetric { Value = 100, Direction = "lower", Gate = true, N = 1000 };

            var options = new DeepOptions { Gate = true, GatePercent = 10 };
            (DeepComparison same, _) = DeepGate.Compare(options, run, baseline);
            Check(same.Passed, "equal baseline should pass");

            baseline.Metrics["latency.check.p50Us"].Value = 10;
            (DeepComparison regression, _) = DeepGate.Compare(options, run, baseline);
            Check(!regression.Passed, "10x slower should fail the 10% gate");

            Console.WriteLine("selfcheck ok");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private const string Usage = """
        Usage: dotnet Jaunt.Benchmarks --deep [dimensions] [options]

        dimensions (comma-separated, default all):
          latency, memory, concurrency, compile, host, limits, soak, all

        Common options:
          --filter <substr>              workload filter for latency/memory (case-sensitive substring)
          --case-filter <substr>         host/limits case filter
          --workloads-dir <dir>          default: bench/cross/workloads
          --expected <file>              default: bench/cross/expected.json
          --warm-ms 1000 --warm-max-ms 5000 --warm-min-calls 64
          --latency-target-ms 1000 --latency-target-calls 1000 --latency-max-ms 3000 --latency-max-calls 100000
          --samples 7                    samples for batch-based dimensions
          --compile-sizes 1,4,16,64,256  KB sizes for compile scaling
          --conc-levels 1,2,4,<cores> --conc-ms 1000 --conc-rounds 3
          --conc-scenarios shared,plugin --conc-workload compute/int-loop
          --host-batch 10000 --host-samples 5
          --limit-timeouts 2,5,20 --limit-attempts 20 --limit-work-target-ms 200
          --soak-seconds 15 --soak-sample-seconds 3 --soak-modes invoke,churn
          --soak-workload compute/int-loop --soak-leak-kb-per-min 2048
          --out artifacts/deep --json <path> --report <path> --label <text>
          --baseline <results.json>      compare and report (no gate)
          --gate / --gate-percent 10    enable the regression gate (requires --baseline)
          --strict-baseline              environment/protocol mismatch or missing gated key -> exit 2
          --save-baseline <path>         copy this run's results.json to <path>
          --high-priority --no-control --fail-on-error --allow-errors
          --list                         list dimensions and defaults
          --selfcheck                    verify statistics/gate logic

        Exit codes: 0 ok; 1 gate regression or enforced errors; 2 usage/configuration error.
        """;
}
