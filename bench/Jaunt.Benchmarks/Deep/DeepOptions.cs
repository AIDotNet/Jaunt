using System.Globalization;

namespace Jaunt.Benchmarks.Deep;

/// <summary>
/// Command line surface and validation for <c>--deep</c>. Options use the same <c>--key value</c> convention as the
/// cross-engine harness; a few boolean switches have no value.
/// </summary>
public sealed class DeepOptions
{
    public static readonly string[] CanonicalOrder = { "latency", "memory", "concurrency", "compile", "host", "limits", "soak" };

    public string[] Dimensions { get; private set; } = CanonicalOrder;
    public bool ShowHelp { get; private set; }
    public bool ShowList { get; private set; }
    public bool SelfCheck { get; private set; }

    public string Filter { get; private set; } = "";
    public string CaseFilter { get; private set; } = "";
    public string WorkloadsDir { get; private set; } = "";
    public string ExpectedPath { get; private set; } = "";

    public double WarmMs { get; private set; } = 1000;
    public double WarmMaxMs { get; private set; } = 5000;
    public int WarmMinCalls { get; private set; } = 64;

    public double LatencyTargetMs { get; private set; } = 1000;
    public int LatencyTargetCalls { get; private set; } = 1000;
    public double LatencyMaxMs { get; private set; } = 3000;
    public int LatencyMaxCalls { get; private set; } = 100_000;

    public int Samples { get; private set; } = 7;
    public int[] CompileSizesKb { get; private set; } = { 1, 4, 16, 64, 256 };
    public int CompileSamples { get; private set; } = 7;

    public int[] ConcLevels { get; private set; } = DefaultConcLevels();
    public double ConcMs { get; private set; } = 1000;
    public int ConcRounds { get; private set; } = 3;
    public double ConcWarmMs { get; private set; } = 500;
    public string[] ConcScenarios { get; private set; } = { "shared", "plugin" };
    public string ConcWorkload { get; private set; } = "compute/int-loop";

    public int HostBatch { get; private set; } = 10_000;
    public int HostSamples { get; private set; } = 5;

    public int[] LimitTimeoutsMs { get; private set; } = { 2, 5, 20 };
    public int LimitAttempts { get; private set; } = 20;
    public double LimitWorkTargetMs { get; private set; } = 200;

    public double SoakSeconds { get; private set; } = 15;
    public double SoakSampleSeconds { get; private set; } = 3;
    public string[] SoakModes { get; private set; } = { "invoke", "churn" };
    public string SoakWorkload { get; private set; } = "compute/int-loop";
    public double SoakLeakKbPerMin { get; private set; } = 2048;

    public string OutDir { get; private set; } = Path.Combine("artifacts", "deep");
    public string? JsonPath { get; private set; }
    public string? ReportPath { get; private set; }
    public string? BaselinePath { get; private set; }
    public bool Gate { get; internal set; }
    public double GatePercent { get; internal set; } = 10;
    public string? SaveBaselinePath { get; private set; }
    public bool StrictBaseline { get; private set; }

    public bool HighPriority { get; private set; }
    public bool NoControl { get; private set; }
    public bool FailOnError { get; private set; }
    public bool AllowErrors { get; private set; }
    public string Label { get; private set; } = "";

    public string ResultsJson => JsonPath ?? Path.Combine(OutDir, "results.json");
    public string ReportMarkdown => ReportPath ?? Path.Combine(OutDir, "report.md");

    public bool Has(string dimension) => Array.IndexOf(Dimensions, dimension) >= 0;

    private static int[] DefaultConcLevels()
    {
        int p = Environment.ProcessorCount;
        return new[] { 1, 2, 4, p }.Distinct().OrderBy(x => x).ToArray();
    }

    private static readonly HashSet<string> FlagOptions = new(StringComparer.Ordinal)
    {
        "--help", "-h", "--list", "--selfcheck", "--gate", "--strict-baseline",
        "--high-priority", "--no-control", "--fail-on-error", "--allow-errors",
    };

    private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
    {
        "--filter", "--case-filter", "--workloads-dir", "--expected",
        "--warm-ms", "--warm-max-ms", "--warm-min-calls",
        "--latency-target-ms", "--latency-target-calls", "--latency-max-ms", "--latency-max-calls",
        "--samples", "--compile-sizes", "--compile-samples",
        "--conc-levels", "--conc-ms", "--conc-rounds", "--conc-warm-ms", "--conc-scenarios",
        "--conc-workload", "--host-batch", "--host-samples",
        "--limit-timeouts", "--limit-attempts", "--limit-work-target-ms",
        "--soak-seconds", "--soak-sample-seconds", "--soak-modes", "--soak-workload", "--soak-leak-kb-per-min",
        "--out", "--json", "--report", "--baseline", "--gate-percent", "--save-baseline", "--label",
    };

    /// <summary>Parses the arguments after <c>--deep</c>. Returns false with a message for usage errors.</summary>
    public static bool TryParse(string[] args, out DeepOptions options, out string? error)
    {
        options = new DeepOptions();
        error = null;

        // Usage errors in the option walk are reported before a run starts.
        if (!ValidateTokens(args, out error)) return false;

        options.ShowHelp = Has(args, "--help") || Has(args, "-h");
        options.ShowList = Has(args, "--list");
        options.SelfCheck = Has(args, "--selfcheck");

        string[] dimensions = DefaultDimensions();
        if (args.Length > 0 && !args[0].StartsWith("-", StringComparison.Ordinal))
        {
            string first = args[0].Trim();
            if (first.Equals("list", StringComparison.OrdinalIgnoreCase)) options.ShowList = true;
            else if (first.Equals("selfcheck", StringComparison.OrdinalIgnoreCase)) options.SelfCheck = true;
            else if (first.Equals("help", StringComparison.OrdinalIgnoreCase)) options.ShowHelp = true;
            else if (first.Equals("all", StringComparison.OrdinalIgnoreCase)) dimensions = CanonicalOrder;
            else dimensions = Split(first, ',');
        }
        options.Dimensions = Canonicalize(dimensions, out string? dimError);
        if (dimError is not null) { error = dimError; return false; }

        options.Filter = Value(args, "--filter") ?? options.Filter;
        options.CaseFilter = Value(args, "--case-filter") ?? options.CaseFilter;
        options.WorkloadsDir = Value(args, "--workloads-dir") ?? options.WorkloadsDir;
        options.ExpectedPath = Value(args, "--expected") ?? options.ExpectedPath;

        options.WarmMs = ParseDouble(args, "--warm-ms", options.WarmMs, ref error);
        options.WarmMaxMs = ParseDouble(args, "--warm-max-ms", options.WarmMaxMs, ref error);
        options.WarmMinCalls = ParseInt(args, "--warm-min-calls", options.WarmMinCalls, ref error);

        options.LatencyTargetMs = ParseDouble(args, "--latency-target-ms", options.LatencyTargetMs, ref error);
        options.LatencyTargetCalls = ParseInt(args, "--latency-target-calls", options.LatencyTargetCalls, ref error);
        options.LatencyMaxMs = ParseDouble(args, "--latency-max-ms", options.LatencyMaxMs, ref error);
        options.LatencyMaxCalls = ParseInt(args, "--latency-max-calls", options.LatencyMaxCalls, ref error);

        options.Samples = ParseInt(args, "--samples", options.Samples, ref error);
        options.CompileSizesKb = ParseIntList(args, "--compile-sizes", options.CompileSizesKb, ref error);
        options.CompileSamples = ParseInt(args, "--compile-samples", options.CompileSamples, ref error);

        options.ConcLevels = ParseIntList(args, "--conc-levels", options.ConcLevels, ref error);
        options.ConcMs = ParseDouble(args, "--conc-ms", options.ConcMs, ref error);
        options.ConcRounds = ParseInt(args, "--conc-rounds", options.ConcRounds, ref error);
        options.ConcWarmMs = ParseDouble(args, "--conc-warm-ms", options.ConcWarmMs, ref error);
        options.ConcScenarios = ParseStringList(args, "--conc-scenarios", options.ConcScenarios, ref error);
        options.ConcWorkload = Value(args, "--conc-workload") ?? options.ConcWorkload;

        options.HostBatch = ParseInt(args, "--host-batch", options.HostBatch, ref error);
        options.HostSamples = ParseInt(args, "--host-samples", options.HostSamples, ref error);

        options.LimitTimeoutsMs = ParseIntList(args, "--limit-timeouts", options.LimitTimeoutsMs, ref error);
        options.LimitAttempts = ParseInt(args, "--limit-attempts", options.LimitAttempts, ref error);
        options.LimitWorkTargetMs = ParseDouble(args, "--limit-work-target-ms", options.LimitWorkTargetMs, ref error);

        options.SoakSeconds = ParseDouble(args, "--soak-seconds", options.SoakSeconds, ref error);
        options.SoakSampleSeconds = ParseDouble(args, "--soak-sample-seconds", options.SoakSampleSeconds, ref error);
        options.SoakModes = ParseStringList(args, "--soak-modes", options.SoakModes, ref error);
        options.SoakWorkload = Value(args, "--soak-workload") ?? options.SoakWorkload;
        options.SoakLeakKbPerMin = ParseDouble(args, "--soak-leak-kb-per-min", options.SoakLeakKbPerMin, ref error);

        options.OutDir = Value(args, "--out") ?? options.OutDir;
        options.JsonPath = Value(args, "--json");
        options.ReportPath = Value(args, "--report");
        options.BaselinePath = Value(args, "--baseline");
        options.StrictBaseline = Has(args, "--strict-baseline");
        options.SaveBaselinePath = Value(args, "--save-baseline");
        options.HighPriority = Has(args, "--high-priority");
        options.NoControl = Has(args, "--no-control");
        options.FailOnError = Has(args, "--fail-on-error");
        options.AllowErrors = Has(args, "--allow-errors");
        options.Label = Value(args, "--label") ?? options.Label;

        string? gateValue = Value(args, "--gate-percent");
        options.Gate = Has(args, "--gate");
        if (gateValue is not null)
        {
            options.Gate = true;
            if (!double.TryParse(gateValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double gp) || gp < 0 || gp > 100)
            {
                error = "--gate-percent must be a number between 0 and 100.";
                return false;
            }
            options.GatePercent = gp;
        }

        if (options.ShowHelp || options.ShowList || options.SelfCheck) return true;

        if (error is not null) return false;

        if (options.WarmMs <= 0 || options.WarmMaxMs < options.WarmMs || options.WarmMinCalls < 1)
        { error = "--warm-ms must be > 0, --warm-max-ms >= --warm-ms and --warm-min-calls >= 1."; return false; }
        if (options.LatencyTargetMs <= 0 || options.LatencyTargetCalls < 1 || options.LatencyMaxMs < options.LatencyTargetMs ||
            options.LatencyMaxCalls < options.LatencyTargetCalls)
        { error = "Latency budgets must satisfy target-ms > 0, target-calls >= 1, max-ms >= target-ms, max-calls >= target-calls."; return false; }
        if (options.Samples < 3) { error = "--samples must be >= 3."; return false; }
        if (options.CompileSamples < 3) { error = "--compile-samples must be >= 3."; return false; }
        options.CompileSizesKb = options.CompileSizesKb.Distinct().OrderBy(x => x).ToArray();
        if (options.CompileSizesKb.Length == 0 || options.CompileSizesKb.Any(x => x < 1 || x > 4096))
        { error = "--compile-sizes must contain sizes between 1 and 4096 KB."; return false; }
        options.ConcLevels = options.ConcLevels.Distinct().OrderBy(x => x).ToArray();
        if (options.ConcLevels.Length == 0 || options.ConcLevels.Any(x => x < 1 || x > 512))
        { error = "--conc-levels must contain thread counts between 1 and 512."; return false; }
        if (options.ConcMs <= 0 || options.ConcRounds < 1 || options.ConcWarmMs < 0)
        { error = "--conc-ms > 0, --conc-rounds >= 1 and --conc-warm-ms >= 0 are required."; return false; }
        foreach (string scenario in options.ConcScenarios)
            if (scenario is not ("shared" or "plugin"))
            { error = $"Unknown concurrency scenario '{scenario}' (use shared or plugin)."; return false; }
        if (options.HostBatch < 100 || options.HostSamples < 3)
        { error = "--host-batch >= 100 and --host-samples >= 3 are required."; return false; }
        if (options.LimitAttempts < 3 || options.LimitWorkTargetMs <= 0)
        { error = "--limit-attempts >= 3 and --limit-work-target-ms > 0 are required."; return false; }
        options.LimitTimeoutsMs = options.LimitTimeoutsMs.Distinct().OrderBy(x => x).ToArray();
        if (options.LimitTimeoutsMs.Length == 0 || options.LimitTimeoutsMs.Any(x => x < 1 || x > 1000))
        { error = "--limit-timeouts must contain timeouts between 1 and 1000 ms."; return false; }
        if (options.SoakSeconds < 2 || options.SoakSampleSeconds < 1 || options.SoakSampleSeconds >= options.SoakSeconds)
        { error = "--soak-seconds >= 2 and 1 <= --soak-sample-seconds < --soak-seconds are required."; return false; }
        foreach (string mode in options.SoakModes)
            if (mode is not ("invoke" or "churn"))
            { error = $"Unknown soak mode '{mode}' (use invoke or churn)."; return false; }
        if (options.SoakLeakKbPerMin < 0) { error = "--soak-leak-kb-per-min must be >= 0."; return false; }
        if (options.Gate && options.BaselinePath is null)
        { error = "--gate/--gate-percent needs --baseline <results.json>."; return false; }
        if (options.StrictBaseline && !options.Gate)
        { error = "--strict-baseline requires --gate/--gate-percent."; return false; }
        if (options.GatePercent < 0 || options.GatePercent > 100) { error = "--gate-percent must be between 0 and 100."; return false; }
        if (options.Gate) options.FailOnError = true;

        return true;
    }

    /// <summary>Resolves relative paths against the repository root discovered by the caller.</summary>
    public void ResolvePaths(string repoRoot)
    {
        if (WorkloadsDir.Length == 0) WorkloadsDir = Path.Combine(repoRoot, "bench", "cross", "workloads");
        if (ExpectedPath.Length == 0) ExpectedPath = Path.Combine(repoRoot, "bench", "cross", "expected.json");
        OutDir = Path.IsPathRooted(OutDir) ? OutDir : Path.Combine(repoRoot, OutDir);
        if (JsonPath is not null && !Path.IsPathRooted(JsonPath)) JsonPath = Path.Combine(repoRoot, JsonPath);
        if (ReportPath is not null && !Path.IsPathRooted(ReportPath)) ReportPath = Path.Combine(repoRoot, ReportPath);
        if (BaselinePath is not null && !Path.IsPathRooted(BaselinePath)) BaselinePath = Path.Combine(repoRoot, BaselinePath);
        if (SaveBaselinePath is not null && !Path.IsPathRooted(SaveBaselinePath)) SaveBaselinePath = Path.Combine(repoRoot, SaveBaselinePath);
    }

    private static string[] DefaultDimensions() => CanonicalOrder;

    private static string[] Canonicalize(string[] requested, out string? error)
    {
        error = null;
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (string raw in requested)
        {
            string name = raw.Trim();
            if (name.Length == 0) continue;
            if (Array.IndexOf(CanonicalOrder, name) < 0)
            {
                error = $"Unknown deep dimension '{name}'. Valid: {string.Join(", ", CanonicalOrder)}, all.";
                return Array.Empty<string>();
            }
            selected.Add(name);
        }
        if (selected.Count == 0)
        {
            error = "Select at least one deep dimension.";
            return Array.Empty<string>();
        }
        return CanonicalOrder.Where(selected.Contains).ToArray();
    }

    private static bool ValidateTokens(string[] args, out string? error)
    {
        error = null;
        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (!token.StartsWith("-", StringComparison.Ordinal) || token == "-") continue;
            string key = token;
            int eq = token.IndexOf('=');
            if (eq > 0) key = token[..eq];
            if (FlagOptions.Contains(key)) continue;
            if (ValueOptions.Contains(key))
            {
                if (eq < 0 && i + 1 >= args.Length)
                {
                    error = $"Option '{key}' needs a value.";
                    return false;
                }
                if (eq < 0) i++; // skip the value
                continue;
            }
            error = $"Unknown option '{token}' (use --deep --help).";
            return false;
        }
        return true;
    }

    private static bool Has(string[] args, string key) => args.Any(a => a == key || a.StartsWith(key + "=", StringComparison.Ordinal));

    private static string? Value(string[] args, string key)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == key) return i + 1 < args.Length ? args[i + 1] : "";
            if (args[i].StartsWith(key + "=", StringComparison.Ordinal)) return args[i][(key.Length + 1)..];
        }
        return null;
    }

    private static int ParseInt(string[] args, string key, int fallback, ref string? error)
    {
        string? raw = Value(args, key);
        if (raw is null) return fallback;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)) return value;
        error = $"Option '{key}' needs an integer, got '{raw}'.";
        return fallback;
    }

    private static double ParseDouble(string[] args, string key, double fallback, ref string? error)
    {
        string? raw = Value(args, key);
        if (raw is null) return fallback;
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) return value;
        error = $"Option '{key}' needs a number, got '{raw}'.";
        return fallback;
    }

    private static int[] ParseIntList(string[] args, string key, int[] fallback, ref string? error)
    {
        string? raw = Value(args, key);
        if (raw is null) return fallback;
        var result = new List<int>();
        foreach (string part in Split(raw, ','))
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            {
                error = $"Option '{key}' needs a comma-separated integer list, got '{raw}'.";
                return fallback;
            }
            result.Add(value);
        }
        return result.ToArray();
    }

    private static string[] ParseStringList(string[] args, string key, string[] fallback, ref string? error)
    {
        string? raw = Value(args, key);
        if (raw is null) return fallback;
        string[] result = Split(raw, ',');
        if (result.Length == 0) { error = $"Option '{key}' needs a comma-separated list."; return fallback; }
        return result;
    }

    private static string[] Split(string raw, char separator) =>
        raw.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
