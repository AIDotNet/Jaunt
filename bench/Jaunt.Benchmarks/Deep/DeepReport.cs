using System.Globalization;
using System.Text;

namespace Jaunt.Benchmarks.Deep;

/// <summary>Generates the human-readable <c>report.md</c> that accompanies <c>results.json</c>.</summary>
public static class DeepReport
{
    public static void Write(DeepRun run, string path, IReadOnlyList<string> environmentWarnings)
    {
        var sb = new StringBuilder();

        sb.AppendLine("# Jaunt deep performance report");
        sb.AppendLine();
        sb.AppendLine($"- **Status:** {run.Status}");
        sb.AppendLine($"- **Started (UTC):** {run.StartedAtUtc}");
        sb.AppendLine($"- **Duration:** {F(run.DurationMs / 1000.0, 1)} s");
        sb.AppendLine($"- **Label:** {(run.Label.Length == 0 ? "(none)" : run.Label)}");
        sb.AppendLine($"- **Dimensions:** {string.Join(", ", run.Dimensions)}");
        sb.AppendLine($"- **Command:** `{run.CommandLine}`");
        if (run.ControlDriftPercent is not null)
            sb.AppendLine($"- **Control drift:** {F(run.ControlDriftPercent.Value, 2)}% between the start and end of the run");
        sb.AppendLine();

        if (environmentWarnings.Count > 0)
        {
            sb.AppendLine("## Environment warnings");
            sb.AppendLine();
            foreach (string warning in environmentWarnings) sb.AppendLine($"- {warning}");
            sb.AppendLine();
        }

        sb.AppendLine("## Environment");
        sb.AppendLine();
        sb.AppendLine("| Key | Value |");
        sb.AppendLine("| --- | --- |");
        foreach ((string key, string value) in run.Environment.ToFingerprint())
            sb.AppendLine($"| {Esc(key)} | {Esc(value)} |");
        sb.AppendLine();

        sb.AppendLine("## Methodology");
        sb.AppendLine();
        sb.AppendLine("- Timer: `Stopwatch.GetTimestamp()` (QPC), per-invocation for corpus workloads and batched for sub-microsecond host cases.");
        sb.AppendLine("- Warm-up: adaptive batches sized to ~50 ms; at least the configured call count and a 5% stability window, capped by `--warm-max-ms`.");
        sb.AppendLine("- Full blocking compacting GC runs immediately before and after each measurement window; GC collected between calls is not excluded from the window counters.");
        sb.AppendLine("- Percentiles are exact nearest-rank values over all measured calls; `p99.9` is omitted below 1,000 samples and flagged unreliable below 100.");
        sb.AppendLine("- `retainedBytesPerCall` is a short-window signed heap delta, not a leak verdict. `TrackedBytes` is cumulative engine accounting, not live memory.");
        sb.AppendLine("- CPU time is process-wide; in concurrent scenarios it is reported as aggregate utilization, never as per-thread CPU.");
        sb.AppendLine($"- Protocol: percentile `{run.Protocol.PercentileMethod}`; forced GC `{run.Protocol.ForcedGc}`; timer `{run.Protocol.Timer}`.");
        sb.AppendLine();

        if (run.Dimensions.Contains("latency")) WriteLatency(sb, run);
        if (run.Dimensions.Contains("memory")) WriteMemory(sb, run);
        if (run.Dimensions.Contains("concurrency")) WriteConcurrency(sb, run);
        if (run.Dimensions.Contains("compile")) WriteCompile(sb, run);
        if (run.Dimensions.Contains("host")) WriteHost(sb, run);
        if (run.Dimensions.Contains("limits")) WriteLimits(sb, run);
        if (run.Dimensions.Contains("soak")) WriteSoak(sb, run);
        if (run.Comparison is not null) WriteComparison(sb, run.Comparison);
        if (run.Errors.Count > 0) WriteErrors(sb, run);

        sb.AppendLine("## Reproduce");
        sb.AppendLine();
        sb.AppendLine("```bash");
        sb.AppendLine("dotnet run -c Release --project bench/Jaunt.Benchmarks -- --deep all");
        sb.AppendLine("dotnet run -c Release --project bench/Jaunt.Benchmarks -- --deep all --baseline artifacts/deep/results.json --gate-percent 10");
        sb.AppendLine("dotnet run -c Release --project bench/Jaunt.Benchmarks -- --cold 15");
        sb.AppendLine("bench/cross/aot-vs-jit.sh");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("Startup/cold-process costs stay in `--cold`; NativeAOT vs CoreCLR hot-path throughput stays in `bench/cross/aot-vs-jit.sh`.");
        sb.AppendLine();
        sb.AppendLine("## Limitations");
        sb.AppendLine();
        sb.AppendLine("- These are local measurements, not performance commitments; CI-class machines are too noisy for tail-latency gates.");
        sb.AppendLine("- The suite runs on CoreCLR with the benchmark project's workstation-GC configuration; NativeAOT and Server GC are separate measurements.");
        sb.AppendLine("- Short soak runs screen for gross retention only; use at least 300 s for a real leak investigation.");
        sb.AppendLine("- Mixed/hybrid CPUs do not scale linearly; the report shows measured scaling, not a guarantee.");
        sb.AppendLine();

        DeepIo.EnsureParent(path);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static void WriteLatency(StringBuilder sb, DeepRun run)
    {
        if (run.Latency.Count == 0) return;
        sb.AppendLine("## Latency");
        sb.AppendLine();
        sb.AppendLine("| Workload | n | p50 µs | p90 µs | p99 µs | p99.9 µs | max µs | ops/s | alloc B/call | CPU µs/call | status |");
        sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |");
        foreach (LatencyRow r in run.Latency)
            sb.AppendLine($"| {Esc(r.Workload)} | {r.N} | {F(r.P50Us)} | {F(r.P90Us)} | {F(r.P99Us)} | {F(r.P999Us)} | {F(r.MaxUs)} | {F(r.ThroughputPerSec, 0)} | {F(r.AllocBPerCall, 0)} | {F(r.CpuUsPerCall)} | {Esc(r.Status)} |");
        sb.AppendLine();

        var categories = run.Latency
            .GroupBy(r => r.Workload.Contains('/') ? r.Workload[..r.Workload.IndexOf('/')] : r.Workload, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (Category: g.Key, Count: g.Count(), P50: Median(g.Select(r => r.P50Us)), Alloc: Median(g.Select(r => r.AllocBPerCall)), Throughput: Median(g.Select(r => r.ThroughputPerSec))))
            .ToArray();
        sb.AppendLine("| Category | Workloads | median p50 µs | median alloc B/call | median ops/s |");
        sb.AppendLine("| --- | ---: | ---: | ---: | ---: |");
        foreach ((string category, int count, double p50, double alloc, double throughput) in categories)
            sb.AppendLine($"| {Esc(category)} | {count} | {F(p50)} | {F(alloc, 0)} | {F(throughput, 0)} |");
        sb.AppendLine();

        var unreliable = run.Latency.Where(r => !string.IsNullOrEmpty(r.Note)).ToArray();
        if (unreliable.Length > 0)
        {
            sb.AppendLine("Reliability / validation notes:");
            sb.AppendLine();
            foreach (LatencyRow r in unreliable) sb.AppendLine($"- `{r.Workload}`: {Esc(r.Note ?? "")}");
            sb.AppendLine();
        }
    }

    private static void WriteMemory(StringBuilder sb, DeepRun run)
    {
        if (run.Memory.Count == 0) return;
        sb.AppendLine("## Memory and GC");
        sb.AppendLine();
        sb.AppendLine("| Workload | n | alloc B/call | MB/s | gen0/1k | gen2/1k | pause ms/1k | retained B/call | tracked B/call | executions |");
        sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (MemoryRow r in run.Memory)
            sb.AppendLine($"| {Esc(r.Workload)} | {r.N} | {F(r.AllocBPerCall, 0)} | {F(r.AllocMBPerSec, 2)} | {F(r.Gen0PerKCalls, 2)} | {F(r.Gen2PerKCalls, 2)} | {F(r.PauseMsPerKCalls, 2)} | {F(r.RetainedBytesPerCall, 0)} | {F(r.TrackedBytesPerCall, 0)} | {r.ExecutionsDelta} |");
        sb.AppendLine();
        sb.AppendLine("`retained B/call` is the signed heap delta of this short window; `tracked B/call` is cumulative engine accounting. Neither alone is a leak verdict.");
        sb.AppendLine();
    }

    private static void WriteConcurrency(StringBuilder sb, DeepRun run)
    {
        if (run.Concurrency.Count == 0) return;
        sb.AppendLine("## Concurrency and throughput scaling");
        sb.AppendLine();
        sb.AppendLine("| Scenario | threads | ops/s | speedup | efficiency | CPU util | alloc B/call | GC pause ms/s | per-thread min/med/max ops/s | imbalance % |");
        sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | ---: |");
        foreach (ConcurrencyRow r in run.Concurrency)
        {
            string note = r.Oversubscribed ? " (oversubscribed)" : "";
            sb.AppendLine($"| {Esc(r.Scenario)}{note} | {r.Threads} | {F(r.OpsPerSec, 0)} | {F(r.Speedup)} | {F(r.ScalingEfficiency)} | {F(r.CpuUtilization)} | {F(r.AllocBPerCall, 0)} | {F(r.GcPauseMsPerSec, 2)} | {F(r.PerThreadMinOpsPerSec, 0)} / {F(r.PerThreadMedianOpsPerSec, 0)} / {F(r.PerThreadMaxOpsPerSec, 0)} | {F(r.ThreadImbalancePercent, 1)} |");
        }
        sb.AppendLine();
        sb.AppendLine("`shared` uses one immutable compiled script with one engine per worker thread; `plugin` uses a FreshRealm per invocation. A single engine is never entered concurrently.");
        sb.AppendLine();
    }

    private static void WriteCompile(StringBuilder sb, DeepRun run)
    {
        if (run.Compile.Rows.Count == 0) return;
        sb.AppendLine("## Compile scaling");
        sb.AppendLine();
        sb.AppendLine("| Target KB | source bytes | samples | median µs | min µs | alloc B | µs/KB | MB/s |");
        sb.AppendLine("| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (CompileRow r in run.Compile.Rows)
            sb.AppendLine($"| {r.TargetKb} | {r.SourceBytes} | {r.Samples} | {F(r.MedianUs)} | {F(r.MinUs)} | {F(r.AllocBPerCompile, 0)} | {F(r.UsPerKb, 3)} | {F(r.MbPerSec, 2)} |");
        sb.AppendLine();
        sb.AppendLine($"Log-log scaling exponent (≤256 KB, {run.Compile.FitPoints} points): {(run.Compile.ScalingExponent is null ? "-" : F(run.Compile.ScalingExponent.Value, 3))}; R² {(run.Compile.R2 is null ? "-" : F(run.Compile.R2.Value, 3))}. 1 MB points are reported but excluded from the fit.");
        sb.AppendLine();
    }

    private static void WriteHost(StringBuilder sb, DeepRun run)
    {
        if (run.Host.Count == 0) return;
        sb.AppendLine("## Host boundary");
        sb.AppendLine();
        sb.AppendLine("| Case | method | n | µs/op | ns/op | p50 µs | p99 µs | alloc B/op | MB/s | note |");
        sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |");
        foreach (HostRow r in run.Host)
            sb.AppendLine($"| {Esc(r.Case)} | {Esc(r.Method)} | {r.N} | {F(r.UsPerOp)} | {F(r.NsPerOp, 1)} | {F(r.P50Us)} | {F(r.P99Us)} | {F(r.AllocBPerOp, 1)} | {F(r.MbPerSec, 2)} | {Esc(r.Note ?? "")} |");
        sb.AppendLine();
    }

    private static void WriteLimits(StringBuilder sb, DeepRun run)
    {
        if (run.Limits.Count == 0 && run.Checkpoints.Count == 0) return;
        sb.AppendLine("## Limits, cancellation and checkpoints");
        sb.AppendLine();
        if (run.Limits.Count > 0)
        {
            sb.AppendLine("| Case | kind | attempts | p50 ms | p99 ms | max ms | overshoot p99 ms | note |");
            sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | --- |");
            foreach (LimitRow r in run.Limits)
                sb.AppendLine($"| {Esc(r.Case)} | {Esc(r.Kind)} | {r.Attempts} | {F(r.P50Ms)} | {F(r.P99Ms)} | {F(r.MaxMs)} | {F(r.OvershootP99Ms)} | {Esc(r.Note ?? "")} |");
            sb.AppendLine();
        }
        if (run.Checkpoints.Count > 0)
        {
            sb.AppendLine("Checkpoint overhead A/B (alternating order, medians):");
            sb.AppendLine();
            sb.AppendLine("| Configuration | rounds | median µs | Δ vs unlimited | spread % |");
            sb.AppendLine("| --- | ---: | ---: | ---: | ---: |");
            foreach (CheckpointRow r in run.Checkpoints)
                sb.AppendLine($"| {Esc(r.Configuration)} | {r.Rounds} | {F(r.MedianUs)} | {F(r.DeltaPercent, 2)}% | {F(r.SpreadPercent, 2)} |");
            sb.AppendLine();
        }
    }

    private static void WriteSoak(StringBuilder sb, DeepRun run)
    {
        if (run.Soak.Count == 0) return;
        sb.AppendLine("## Soak / retention screening");
        sb.AppendLine();
        sb.AppendLine("| Mode | seconds | intervals | calls | ops/s | retained KB/min | R² | growth KB | GC pause % | leak? | note |");
        sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | --- |");
        foreach (SoakRow r in run.Soak)
            sb.AppendLine($"| {Esc(r.Mode)} | {F(r.Seconds, 0)} | {r.Intervals} | {r.Calls} | {F(r.OpsPerSecMedian, 0)} | {F(r.RetainedKbPerMin, 2)} | {F(r.R2, 3)} | {F(r.GrowthKb, 1)} | {F(r.GcPausePercent, 2)} | {(r.LeakSuspected ? "**suspected**" : "no")} | {Esc(r.Note ?? "")} |");
        sb.AppendLine();
    }

    private static void WriteComparison(StringBuilder sb, DeepComparison comparison)
    {
        sb.AppendLine("## Baseline comparison");
        sb.AppendLine();
        sb.AppendLine($"- **Baseline:** `{comparison.BaselinePath}`");
        sb.AppendLine($"- **Environment match:** {(comparison.EnvironmentMatch ? "yes" : "no")}");
        sb.AppendLine($"- **Protocol match:** {(comparison.ProtocolMatch ? "yes" : "no")}");
        sb.AppendLine($"- **Threshold:** {F(comparison.GatePercent, 1)}%");
        sb.AppendLine($"- **Result:** {(comparison.Passed ? "PASS" : "FAIL")}");
        if (!string.IsNullOrEmpty(comparison.Note)) sb.AppendLine($"- **Note:** {Esc(comparison.Note)}");
        sb.AppendLine();

        var failures = comparison.Entries.Where(e => e.Gated && e.Comparable && !e.Pass).ToArray();
        if (failures.Length > 0)
        {
            sb.AppendLine("### Regressions");
            sb.AppendLine();
            foreach (DeepComparisonEntry entry in failures)
                sb.AppendLine($"- `{entry.Key}`: {F(entry.DeltaPercent, 2)}% (baseline {F(entry.Baseline)}, current {F(entry.Current)})");
            sb.AppendLine();
        }

        sb.AppendLine("| Metric | baseline | current | delta % | direction | gate | comparable | pass | reason |");
        sb.AppendLine("| --- | ---: | ---: | ---: | --- | --- | --- | --- | --- |");
        foreach (DeepComparisonEntry e in comparison.Entries)
            sb.AppendLine($"| {Esc(e.Key)} | {F(e.Baseline)} | {F(e.Current)} | {F(e.DeltaPercent, 2)} | {Esc(e.Direction)} | {(e.Gated ? "yes" : "no")} | {(e.Comparable ? "yes" : "no")} | {(e.Pass ? "yes" : "no")} | {Esc(e.Reason ?? "")} |");
        sb.AppendLine();
    }

    private static void WriteErrors(StringBuilder sb, DeepRun run)
    {
        sb.AppendLine("## Errors");
        sb.AppendLine();
        sb.AppendLine("| Dimension | Severity | Case | Message |");
        sb.AppendLine("| --- | --- | --- | --- |");
        foreach (DeepError error in run.Errors)
            sb.AppendLine($"| {Esc(error.Dimension)} | {Esc(error.Severity)} | {Esc(error.Case)} | {Esc(error.Message)} |");
        sb.AppendLine();
    }

    private static double Median(IEnumerable<double> values)
    {
        double[] sorted = values.Where(v => !double.IsNaN(v) && !double.IsInfinity(v)).OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return double.NaN;
        return sorted[sorted.Length / 2];
    }

    private static string F(double value, int digits = 3)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return "-";
        string format = digits <= 0 ? "0" : "0." + new string('#', digits);
        return value.ToString(format, CultureInfo.InvariantCulture);
    }

    private static string F(double? value, int digits = 3) => value is null ? "-" : F(value.Value, digits);

    private static string Esc(string value) => value.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
}
