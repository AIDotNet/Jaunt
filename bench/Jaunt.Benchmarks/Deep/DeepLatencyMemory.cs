using System.Diagnostics;

namespace Jaunt.Benchmarks.Deep;

/// <summary>
/// One corpus pass that produces both the latency view (per-invocation percentiles) and the memory view
/// (allocation, GC pauses, retained delta) for every selected workload.
/// </summary>
public static class DeepLatencyMemory
{
    public static void Run(
        DeepOptions o,
        DeepRun run,
        IReadOnlyList<(string Name, string Path)> workloads,
        IReadOnlyDictionary<string, string> expected,
        bool collectLatency,
        bool collectMemory)
    {
        if (!collectLatency && !collectMemory) return;

        foreach ((string name, string path) in workloads)
        {
            try
            {
                Measure(o, run, name, path, expected, collectLatency, collectMemory);
            }
            catch (Exception ex)
            {
                string severity = ex is Jaunt.JsException { Name: "ReferenceError" } ? "unsupported" : "error";
                run.Errors.Add(new DeepError
                {
                    Dimension = "latency/memory",
                    Case = name,
                    Message = ex.GetType().Name + ": " + ex.Message.Split('\n')[0],
                    Severity = severity,
                });
            }
        }
    }

    private static void Measure(
        DeepOptions o,
        DeepRun run,
        string name,
        string path,
        IReadOnlyDictionary<string, string> expected,
        bool collectLatency,
        bool collectMemory)
    {
        string source = File.ReadAllText(path);
        using var runner = DeepWorkloadRunner.Create(source, name);

        WarmupResult warm = DeepProtocol.Warmup(() => runner.Call(), o.WarmMs, o.WarmMaxMs, o.WarmMinCalls);

        DeepProtocol.FullGC();
        long heapStart = GC.GetTotalMemory(forceFullCollection: false);
        GcSnapshot gcStart = GcSnapshot.Capture();
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        double cpuStart = DeepProtocol.ProcessCpuSeconds();
        Jaunt.JsEngineStatistics statsStart = runner.Engine.GetStatistics();

        var ticks = new long[o.LatencyMaxCalls];
        int calls = 0;
        string? firstResult = null;
        long start = DeepProtocol.Timestamp();
        while (calls < ticks.Length)
        {
            long t0 = DeepProtocol.Timestamp();
            string result = runner.Call();
            long t1 = DeepProtocol.Timestamp();
            ticks[calls++] = t1 - t0;
            firstResult ??= result;

            double elapsedMs = DeepProtocol.ElapsedMs(start);
            if (elapsedMs >= o.LatencyMaxMs) break;
            if (calls >= o.LatencyTargetCalls && elapsedMs >= o.LatencyTargetMs) break;
        }
        long end = DeepProtocol.Timestamp();

        long allocEnd = GC.GetAllocatedBytesForCurrentThread();
        GcSnapshot gcEnd = GcSnapshot.Capture();
        double cpuEnd = DeepProtocol.ProcessCpuSeconds();
        Jaunt.JsEngineStatistics statsEnd = runner.Engine.GetStatistics();

        DeepProtocol.FullGC();
        long heapAfter = GC.GetTotalMemory(forceFullCollection: false);

        double durationUs = DeepProtocol.TicksToUs(end - start);
        double durationMs = durationUs / 1000.0;
        double durationSec = durationUs / 1_000_000.0;

        var samples = new double[calls];
        for (int i = 0; i < calls; i++) samples[i] = DeepProtocol.TicksToUs(ticks[i]);
        Array.Sort(samples);

        double p50 = DeepStats.Percentile(samples, 50);
        double p90 = DeepStats.Percentile(samples, 90);
        double p99 = DeepStats.Percentile(samples, 99);
        double p999 = calls >= 1000 ? DeepStats.Percentile(samples, 99.9) : double.NaN;
        double max = calls == 0 ? double.NaN : samples[^1];
        double mean = DeepStats.Mean(samples);

        long allocBytes = allocEnd - allocStart;
        double allocPerCall = calls == 0 ? double.NaN : allocBytes / (double)calls;
        double cpuPerCallUs = calls == 0 ? double.NaN : (cpuEnd - cpuStart) * 1_000_000.0 / calls;
        var gc = gcEnd.Delta(gcStart);

        bool hasExpected = expected.TryGetValue(name, out string? expectedValue);
        bool resultOk = !hasExpected || string.Equals(firstResult, expectedValue, StringComparison.Ordinal);
        string status = resultOk ? "ok" : "mismatch";
        if (hasExpected && !resultOk)
            run.Errors.Add(new DeepError { Dimension = "latency/memory", Case = name, Message = $"result mismatch: expected '{expectedValue}', got '{firstResult}'" });

        var warnings = new List<string>();
        if (!warm.Stable) warnings.Add("warm-up did not meet the stability criterion");
        if (calls < 100) warnings.Add($"only {calls} samples; tail percentiles are unreliable");
        if (!hasExpected) warnings.Add("no expected.json entry; result was not validated");
        if (durationMs < 50) warnings.Add("measurement window shorter than 50 ms");

        if (collectLatency)
        {
            run.Latency.Add(new LatencyRow
            {
                Workload = name,
                N = calls,
                DurationMs = durationMs,
                ThroughputPerSec = durationSec == 0 ? double.NaN : calls / durationSec,
                P50Us = p50,
                P90Us = p90,
                P99Us = p99,
                P999Us = calls >= 1000 ? p999 : null,
                MaxUs = max,
                MeanUs = mean,
                AllocBPerCall = allocPerCall,
                CpuUsPerCall = cpuPerCallUs,
                Gen0 = gc.Gen0,
                Gen1 = gc.Gen1,
                Gen2 = gc.Gen2,
                PauseMs = gc.PauseMs,
                ResultOk = resultOk,
                TailReliable = calls >= 100,
                Expected = hasExpected ? expectedValue : null,
                Actual = firstResult,
                Status = status,
                Note = warnings.Count == 0 ? null : string.Join("; ", warnings),
            });
        }

        if (collectMemory)
        {
            run.Memory.Add(new MemoryRow
            {
                Workload = name,
                N = calls,
                AllocBPerCall = allocPerCall,
                AllocMBPerSec = durationSec == 0 ? double.NaN : allocBytes / durationSec / 1_000_000.0,
                Gen0PerKCalls = calls == 0 ? double.NaN : gc.Gen0 * 1000.0 / calls,
                Gen1PerKCalls = calls == 0 ? double.NaN : gc.Gen1 * 1000.0 / calls,
                Gen2PerKCalls = calls == 0 ? double.NaN : gc.Gen2 * 1000.0 / calls,
                PauseMsPerKCalls = calls == 0 ? double.NaN : gc.PauseMs * 1000.0 / calls,
                HeapAfterWarmKb = heapStart / 1024.0,
                RetainedBytesPerCall = calls == 0 ? double.NaN : (heapAfter - heapStart) / (double)calls,
                TrackedBytesPerCall = calls == 0 ? double.NaN : (statsEnd.TrackedBytes - statsStart.TrackedBytes) / (double)calls,
                ExecutionsDelta = statsEnd.Executions - statsStart.Executions,
                Note = "retainedBytesPerCall is this short window's signed heap delta, not a leak verdict; trackedBytes is cumulative accounting",
            });
        }
    }

    /// <summary>Short fixed-work control measurement used to detect machine drift between the start and end of a run.</summary>
    public static double ControlUs()
    {
        const string source = "function main(){let s=0;for(let i=0;i<200000;i++)s=(s+i*3)%1000003;return s;}";
        using var runner = DeepWorkloadRunner.Create(source, "control");
        DeepProtocol.Warmup(() => runner.Call(), 250, 750, 32);
        DeepProtocol.FullGC();
        double[] samples = DeepProtocol.MeasurePerCall(() => runner.Call(), 7);
        Array.Sort(samples);
        return DeepStats.Percentile(samples, 50);
    }
}
