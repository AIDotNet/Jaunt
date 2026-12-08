using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Jaunt.Benchmarks.Deep;

/// <summary>Environment fingerprint recorded with every run and compared against a baseline.</summary>
public sealed class DeepEnvironment
{
    public string Os { get; set; } = "";
    public string Architecture { get; set; } = "";
    public string ProcessArchitecture { get; set; } = "";
    public int ProcessorCount { get; set; }
    public string Runtime { get; set; } = "";
    public string RuntimeVersion { get; set; } = "";
    public bool ServerGC { get; set; }
    public string LatencyMode { get; set; } = "";
    public long StopwatchFrequency { get; set; }
    public bool StopwatchHighResolution { get; set; }
    public string TieredCompilation { get; set; } = "";
    public string TieredPGO { get; set; } = "";
    public string CallCountThreshold { get; set; } = "";
    public string ReadyToRun { get; set; } = "";
    public string GcServer { get; set; } = "";
    public string GcConcurrent { get; set; } = "";
    public string GcGen0Size { get; set; } = "";
    public string GcLohThreshold { get; set; } = "";
    public bool Debug { get; set; }
    public bool DebuggerAttached { get; set; }
    public string ProcessPriority { get; set; } = "";

    /// <summary>Keys that must match for a baseline comparison to be meaningful.</summary>
    public static readonly string[] ComparableKeys =
    {
        "os", "architecture", "processorCount", "runtimeMajorMinor", "serverGC", "latencyMode",
        "stopwatchFrequency", "tieredCompilation", "tieredPGO", "gcServer", "gcConcurrent",
    };

    public static DeepEnvironment Capture()
    {
        string priority = "unknown";
        try { priority = Process.GetCurrentProcess().PriorityClass.ToString(); } catch { }

        return new DeepEnvironment
        {
            Os = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            ProcessorCount = Environment.ProcessorCount,
            Runtime = RuntimeInformation.FrameworkDescription,
            RuntimeVersion = Environment.Version.Major + "." + Environment.Version.Minor,
            ServerGC = GCSettings.IsServerGC,
            LatencyMode = GCSettings.LatencyMode.ToString(),
            StopwatchFrequency = Stopwatch.Frequency,
            StopwatchHighResolution = Stopwatch.IsHighResolution,
            TieredCompilation = Env("DOTNET_TieredCompilation"),
            TieredPGO = Env("DOTNET_TieredPGO"),
            CallCountThreshold = Env("DOTNET_TC_CallCountThreshold"),
            ReadyToRun = Env("DOTNET_ReadyToRun"),
            GcServer = Env("DOTNET_gcServer"),
            GcConcurrent = Env("DOTNET_gcConcurrent"),
            GcGen0Size = Env("DOTNET_GCgen0size"),
            GcLohThreshold = Env("DOTNET_GCLOHThreshold"),
            Debug = IsDebugBuild(),
            DebuggerAttached = Debugger.IsAttached,
            ProcessPriority = priority,
        };
    }

    public Dictionary<string, string> ToFingerprint() => new(StringComparer.Ordinal)
    {
        ["os"] = Os,
        ["architecture"] = Architecture,
        ["processorCount"] = ProcessorCount.ToString(CultureInfo.InvariantCulture),
        ["runtime"] = Runtime,
        ["runtimeMajorMinor"] = RuntimeVersion,
        ["serverGC"] = ServerGC ? "true" : "false",
        ["latencyMode"] = LatencyMode,
        ["stopwatchFrequency"] = StopwatchFrequency.ToString(CultureInfo.InvariantCulture),
        ["stopwatchHighResolution"] = StopwatchHighResolution ? "true" : "false",
        ["tieredCompilation"] = TieredCompilation,
        ["tieredPGO"] = TieredPGO,
        ["callCountThreshold"] = CallCountThreshold,
        ["readyToRun"] = ReadyToRun,
        ["gcServer"] = GcServer,
        ["gcConcurrent"] = GcConcurrent,
        ["gcGen0Size"] = GcGen0Size,
        ["gcLohThreshold"] = GcLohThreshold,
        ["debug"] = Debug ? "true" : "false",
        ["debuggerAttached"] = DebuggerAttached ? "true" : "false",
        ["processPriority"] = ProcessPriority,
    };

    public List<string> CompatibilityIssues(IReadOnlyDictionary<string, string> baseline)
    {
        var issues = new List<string>();
        Dictionary<string, string> current = ToFingerprint();
        foreach (string key in ComparableKeys)
        {
            if (!baseline.TryGetValue(key, out string? b) || b.Length == 0) continue;
            string c = current.TryGetValue(key, out string? value) ? value : "";
            if (!string.Equals(b, c, StringComparison.Ordinal)) issues.Add($"{key}: baseline '{b}' vs current '{c}'");
        }
        return issues;
    }

    public List<string> Warnings()
    {
        var warnings = new List<string>();
        if (Debug) warnings.Add("Debug build (run with -c Release).");
        if (DebuggerAttached) warnings.Add("A debugger is attached.");
        if (!StopwatchHighResolution) warnings.Add("Stopwatch is not high-resolution on this platform.");
        if (ServerGC) warnings.Add("Server GC is enabled; the benchmark project defaults to workstation GC.");
        if (!string.Equals(TieredCompilation, "0", StringComparison.Ordinal))
            warnings.Add("Tiered compilation is at its default; results include tiering warm-up.");
        return warnings;
    }

    private static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? "(default)";

    private static bool IsDebugBuild()
    {
#if DEBUG
        return true;
#else
        return false;
#endif
    }
}
