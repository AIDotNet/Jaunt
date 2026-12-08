using System.Text.Json.Serialization;

namespace Jaunt.Benchmarks.Deep;

public enum MetricDirection { Lower, Higher }

/// <summary>A flat, stable metric key for baselines and gates: <c>dimension.case.metric</c>.</summary>
public sealed class DeepMetric
{
    public string Key { get; set; } = "";
    public double? Value { get; set; }
    public string Unit { get; set; } = "";
    public string Direction { get; set; } = "lower";
    public bool Gate { get; set; }
    public long? N { get; set; }
    public string Status { get; set; } = "ok";
}

public sealed class DeepError
{
    public string Dimension { get; set; } = "";
    public string Case { get; set; } = "";
    public string Message { get; set; } = "";
    /// <summary><c>error</c> fails gate/fail-on-error runs; <c>unsupported</c> is a workload the engine cannot run (e.g. Intl).</summary>
    public string Severity { get; set; } = "error";
}

public sealed class DeepProtocolSettings
{
    public int WarmMs { get; set; }
    public int WarmMaxMs { get; set; }
    public int WarmMinCalls { get; set; }
    public int LatencyTargetMs { get; set; }
    public int LatencyTargetCalls { get; set; }
    public int LatencyMaxMs { get; set; }
    public int LatencyMaxCalls { get; set; }
    public int Samples { get; set; }
    public string PercentileMethod { get; set; } = "nearest-rank";
    public string ForcedGc { get; set; } = "full-blocking-before-window";
    public string Timer { get; set; } = "Stopwatch.GetTimestamp (QPC)";

    public Dictionary<string, string> ToFingerprint() => new(StringComparer.Ordinal)
    {
        ["warmMs"] = WarmMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["warmMaxMs"] = WarmMaxMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["warmMinCalls"] = WarmMinCalls.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["latencyTargetMs"] = LatencyTargetMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["latencyTargetCalls"] = LatencyTargetCalls.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["latencyMaxMs"] = LatencyMaxMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["latencyMaxCalls"] = LatencyMaxCalls.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["samples"] = Samples.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["percentileMethod"] = PercentileMethod,
        ["forcedGc"] = ForcedGc,
        ["timer"] = Timer,
    };
}

public sealed class LatencyRow
{
    public string Workload { get; set; } = "";
    public int N { get; set; }
    public double DurationMs { get; set; }
    public double ThroughputPerSec { get; set; }
    public double P50Us { get; set; }
    public double P90Us { get; set; }
    public double P99Us { get; set; }
    public double? P999Us { get; set; }
    public double MaxUs { get; set; }
    public double MeanUs { get; set; }
    public double AllocBPerCall { get; set; }
    public double CpuUsPerCall { get; set; }
    public int Gen0 { get; set; }
    public int Gen1 { get; set; }
    public int Gen2 { get; set; }
    public double PauseMs { get; set; }
    public bool ResultOk { get; set; }
    public bool TailReliable { get; set; }
    public string? Expected { get; set; }
    public string? Actual { get; set; }
    public string Status { get; set; } = "ok";
    public string? Note { get; set; }
}

public sealed class MemoryRow
{
    public string Workload { get; set; } = "";
    public int N { get; set; }
    public double AllocBPerCall { get; set; }
    public double AllocMBPerSec { get; set; }
    public double Gen0PerKCalls { get; set; }
    public double Gen1PerKCalls { get; set; }
    public double Gen2PerKCalls { get; set; }
    public double PauseMsPerKCalls { get; set; }
    public double HeapAfterWarmKb { get; set; }
    public double RetainedBytesPerCall { get; set; }
    public double TrackedBytesPerCall { get; set; }
    public long ExecutionsDelta { get; set; }
    public string? Note { get; set; }
}

public sealed class ConcurrencyRow
{
    public string Scenario { get; set; } = "";
    public int Threads { get; set; }
    public int Rounds { get; set; }
    public double WallMs { get; set; }
    public long TotalCalls { get; set; }
    public double OpsPerSec { get; set; }
    public double Speedup { get; set; }
    public double ScalingEfficiency { get; set; }
    public double CpuUtilization { get; set; }
    public double AllocBPerCall { get; set; }
    public double GcPauseMsPerSec { get; set; }
    public double PerThreadMinOpsPerSec { get; set; }
    public double PerThreadMedianOpsPerSec { get; set; }
    public double PerThreadMaxOpsPerSec { get; set; }
    public double ThreadImbalancePercent { get; set; }
    public bool Oversubscribed { get; set; }
    public string? Note { get; set; }
}

public sealed class CompileRow
{
    public int TargetKb { get; set; }
    public long SourceBytes { get; set; }
    public int Samples { get; set; }
    public double MedianUs { get; set; }
    public double MinUs { get; set; }
    public double AllocBPerCompile { get; set; }
    public double UsPerKb { get; set; }
    public double MbPerSec { get; set; }
    public string? Note { get; set; }
}

public sealed class CompileSection
{
    public List<CompileRow> Rows { get; set; } = new();
    public double? ScalingExponent { get; set; }
    public double? R2 { get; set; }
    public int FitPoints { get; set; }
}

public sealed class HostRow
{
    public string Case { get; set; } = "";
    public string Method { get; set; } = "per-call";
    public int N { get; set; }
    public double UsPerOp { get; set; }
    public double NsPerOp { get; set; }
    public double? P50Us { get; set; }
    public double? P99Us { get; set; }
    public double AllocBPerOp { get; set; }
    public double? MbPerSec { get; set; }
    public bool Gate { get; set; }
    public string? Note { get; set; }
}

public sealed class LimitRow
{
    public string Case { get; set; } = "";
    public string Kind { get; set; } = "";
    public int Attempts { get; set; }
    public double P50Ms { get; set; }
    public double P99Ms { get; set; }
    public double MaxMs { get; set; }
    public double? OvershootP99Ms { get; set; }
    public string? Note { get; set; }
}

public sealed class CheckpointRow
{
    public string Configuration { get; set; } = "";
    public int Rounds { get; set; }
    public double MedianUs { get; set; }
    public double DeltaPercent { get; set; }
    public double SpreadPercent { get; set; }
}

public sealed class SoakRow
{
    public string Mode { get; set; } = "";
    public double Seconds { get; set; }
    public int Intervals { get; set; }
    public long Calls { get; set; }
    public double OpsPerSecMedian { get; set; }
    public double RetainedKbPerMin { get; set; }
    public double R2 { get; set; }
    public double GrowthKb { get; set; }
    public double GcPausePercent { get; set; }
    public long? TrackedBytes { get; set; }
    public bool LeakSuspected { get; set; }
    public bool ScreeningOnly { get; set; }
    public string? Note { get; set; }
}

public sealed class DeepComparisonEntry
{
    public string Key { get; set; } = "";
    public double? Baseline { get; set; }
    public double? Current { get; set; }
    public double? DeltaPercent { get; set; }
    public string Direction { get; set; } = "lower";
    public bool Gated { get; set; }
    public bool Comparable { get; set; }
    public bool Pass { get; set; }
    public string? Reason { get; set; }
}

public sealed class DeepComparison
{
    public string? BaselinePath { get; set; }
    public bool EnvironmentMatch { get; set; }
    public bool ProtocolMatch { get; set; }
    public double GatePercent { get; set; }
    public List<DeepComparisonEntry> Entries { get; set; } = new();
    public bool Passed { get; set; }
    public string? Note { get; set; }
}

public sealed class DeepResults
{
    public List<LatencyRow> Latency { get; set; } = new();
    public List<MemoryRow> Memory { get; set; } = new();
    public List<ConcurrencyRow> Concurrency { get; set; } = new();
    public CompileSection Compile { get; set; } = new();
    public List<HostRow> Host { get; set; } = new();
    public List<LimitRow> Limits { get; set; } = new();
    public List<CheckpointRow> Checkpoints { get; set; } = new();
    public List<SoakRow> Soak { get; set; } = new();
}

public sealed class DeepRun
{
    public string Schema { get; set; } = "jaunt-deep/1";
    public string Suite { get; set; } = "deep";
    public string Label { get; set; } = "";
    public string StartedAtUtc { get; set; } = "";
    public string CommandLine { get; set; } = "";
    public long DurationMs { get; set; }
    public List<string> Dimensions { get; set; } = new();
    public DeepEnvironment Environment { get; set; } = new();
    public DeepProtocolSettings Protocol { get; set; } = new();
    public DeepResults Results { get; set; } = new();
    public Dictionary<string, DeepMetric> Metrics { get; set; } = new(StringComparer.Ordinal);
    public DeepComparison? Comparison { get; set; }
    public List<DeepError> Errors { get; set; } = new();
    public string Status { get; set; } = "ok";
    public double? ControlDriftPercent { get; set; }

    [JsonIgnore] public List<LatencyRow> Latency => Results.Latency;
    [JsonIgnore] public List<MemoryRow> Memory => Results.Memory;
    [JsonIgnore] public List<ConcurrencyRow> Concurrency => Results.Concurrency;
    [JsonIgnore] public CompileSection Compile => Results.Compile;
    [JsonIgnore] public List<HostRow> Host => Results.Host;
    [JsonIgnore] public List<LimitRow> Limits => Results.Limits;
    [JsonIgnore] public List<CheckpointRow> Checkpoints => Results.Checkpoints;
    [JsonIgnore] public List<SoakRow> Soak => Results.Soak;
}

/// <summary>Flattens the typed rows into the stable metric map used by baselines and gates.</summary>
public static class DeepMetrics
{
    public static void Build(DeepRun run)
    {
        run.Metrics.Clear();
        bool latencySelected = run.Dimensions.Contains("latency");

        foreach (LatencyRow r in run.Latency)
        {
            string b = "latency." + r.Workload + ".";
            bool ok = r.Status == "ok";
            Add(run, b + "p50Us", r.N >= 100 ? r.P50Us : null, "us", MetricDirection.Lower, r.N >= 100 && ok, r.N, r.Status);
            Add(run, b + "p90Us", r.N >= 50 ? r.P90Us : null, "us", MetricDirection.Lower, false, r.N, r.Status);
            Add(run, b + "p99Us", r.N >= 100 ? r.P99Us : null, "us", MetricDirection.Lower, false, r.N, r.Status);
            Add(run, b + "p999Us", r.P999Us, "us", MetricDirection.Lower, false, r.N, r.Status);
            Add(run, b + "maxUs", r.MaxUs, "us", MetricDirection.Lower, false, r.N, r.Status);
            Add(run, b + "meanUs", r.MeanUs, "us", MetricDirection.Lower, false, r.N, r.Status);
            Add(run, b + "throughputPerSec", r.ThroughputPerSec, "ops/s", MetricDirection.Higher, false, r.N, r.Status);
            Add(run, b + "allocBPerCall", r.N >= 100 ? r.AllocBPerCall : null, "B", MetricDirection.Lower, r.N >= 100 && ok, r.N, r.Status);
            Add(run, b + "cpuUsPerCall", r.CpuUsPerCall, "us", MetricDirection.Lower, false, r.N, r.Status);
        }

        foreach (MemoryRow r in run.Memory)
        {
            string b = "memory." + r.Workload + ".";
            Add(run, b + "allocBPerCall", r.AllocBPerCall, "B", MetricDirection.Lower, !latencySelected && r.N >= 100, r.N, "ok");
            Add(run, b + "allocMBPerSec", r.AllocMBPerSec, "MB/s", MetricDirection.Higher, false, r.N, "ok");
            Add(run, b + "gen0PerKCalls", r.Gen0PerKCalls, "count/1k", MetricDirection.Lower, false, r.N, "ok");
            Add(run, b + "gen2PerKCalls", r.Gen2PerKCalls, "count/1k", MetricDirection.Lower, false, r.N, "ok");
            Add(run, b + "pauseMsPerKCalls", r.PauseMsPerKCalls, "ms/1k", MetricDirection.Lower, false, r.N, "ok");
            Add(run, b + "retainedBytesPerCall", r.RetainedBytesPerCall, "B", MetricDirection.Lower, false, r.N, "ok");
            Add(run, b + "trackedBytesPerCall", r.TrackedBytesPerCall, "B", MetricDirection.Lower, false, r.N, "ok");
        }

        foreach (IGrouping<string, ConcurrencyRow> scenario in run.Concurrency.GroupBy(x => x.Scenario, StringComparer.Ordinal))
        {
            int maxLevel = scenario.Max(x => x.Threads);
            foreach (ConcurrencyRow r in scenario)
            {
                string b = $"concurrency.{r.Scenario}.{r.Threads}.";
                bool gate = r.Threads == maxLevel;
                Add(run, b + "opsPerSec", r.OpsPerSec, "ops/s", MetricDirection.Higher, gate, r.TotalCalls, "ok");
                Add(run, b + "speedup", r.Speedup, "x", MetricDirection.Higher, false, r.TotalCalls, "ok");
                Add(run, b + "scalingEfficiency", r.ScalingEfficiency, "x", MetricDirection.Higher, false, r.TotalCalls, "ok");
                Add(run, b + "cpuUtilization", r.CpuUtilization, "fraction", MetricDirection.Higher, false, r.TotalCalls, "ok");
                Add(run, b + "allocBPerCall", r.AllocBPerCall, "B", MetricDirection.Lower, false, r.TotalCalls, "ok");
            }
        }

        foreach (CompileRow r in run.Compile.Rows)
        {
            string b = $"compile.{r.TargetKb}KB.";
            bool gate = r.SourceBytes <= 256 * 1024;
            Add(run, b + "medianUs", r.MedianUs, "us", MetricDirection.Lower, gate, r.Samples, "ok");
            Add(run, b + "minUs", r.MinUs, "us", MetricDirection.Lower, false, r.Samples, "ok");
            Add(run, b + "allocBPerCompile", r.AllocBPerCompile, "B", MetricDirection.Lower, false, r.Samples, "ok");
            Add(run, b + "usPerKb", r.UsPerKb, "us/KB", MetricDirection.Lower, false, r.Samples, "ok");
            Add(run, b + "mbPerSec", r.MbPerSec, "MB/s", MetricDirection.Higher, false, r.Samples, "ok");
        }
        Add(run, "compile.scalingExponent", run.Compile.ScalingExponent, "exponent", MetricDirection.Lower, false, run.Compile.FitPoints, "ok");

        foreach (HostRow r in run.Host)
        {
            string b = "host." + Sanitize(r.Case) + ".";
            Add(run, b + "usPerOp", r.UsPerOp, "us", MetricDirection.Lower, r.Gate, r.N, "ok");
            Add(run, b + "nsPerOp", r.NsPerOp, "ns", MetricDirection.Lower, r.Gate, r.N, "ok");
            Add(run, b + "p50Us", r.P50Us, "us", MetricDirection.Lower, r.Gate && r.P50Us.HasValue, r.N, "ok");
            Add(run, b + "p99Us", r.P99Us, "us", MetricDirection.Lower, false, r.N, "ok");
            Add(run, b + "allocBPerOp", r.AllocBPerOp, "B", MetricDirection.Lower, false, r.N, "ok");
        }

        foreach (LimitRow r in run.Limits)
        {
            string b = "limits." + Sanitize(r.Case) + ".";
            Add(run, b + "p50Ms", r.P50Ms, "ms", MetricDirection.Lower, false, r.Attempts, "ok");
            Add(run, b + "p99Ms", r.P99Ms, "ms", MetricDirection.Lower, false, r.Attempts, "ok");
            Add(run, b + "maxMs", r.MaxMs, "ms", MetricDirection.Lower, false, r.Attempts, "ok");
            Add(run, b + "overshootP99Ms", r.OvershootP99Ms, "ms", MetricDirection.Lower, false, r.Attempts, "ok");
        }

        foreach (CheckpointRow r in run.Checkpoints)
        {
            string b = "limits.checkpoint." + Sanitize(r.Configuration) + ".";
            Add(run, b + "medianUs", r.MedianUs, "us", MetricDirection.Lower, false, r.Rounds, "ok");
            Add(run, b + "deltaPercent", r.DeltaPercent, "%", MetricDirection.Lower, false, r.Rounds, "ok");
        }

        foreach (SoakRow r in run.Soak)
        {
            string b = "soak." + r.Mode + ".";
            Add(run, b + "retainedKbPerMin", r.RetainedKbPerMin, "KB/min", MetricDirection.Lower, false, r.Intervals, "ok");
            Add(run, b + "opsPerSecMedian", r.OpsPerSecMedian, "ops/s", MetricDirection.Higher, false, r.Intervals, "ok");
            Add(run, b + "gcPausePercent", r.GcPausePercent, "%", MetricDirection.Lower, false, r.Intervals, "ok");
            Add(run, b + "growthKb", r.GrowthKb, "KB", MetricDirection.Lower, false, r.Intervals, "ok");
        }
    }

    private static void Add(DeepRun run, string key, double? value, string unit, MetricDirection direction, bool gate, long? n, string status) =>
        run.Metrics[key] = new DeepMetric
        {
            Key = key,
            Value = value,
            Unit = unit,
            Direction = direction == MetricDirection.Lower ? "lower" : "higher",
            Gate = gate && value.HasValue,
            N = n,
            Status = status,
        };

    private static string Sanitize(string name) =>
        name.Replace(' ', '-').Replace('/', '-').Replace('.', '-').ToLowerInvariant();
}
