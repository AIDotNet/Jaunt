using System.Diagnostics;
using Jaunt;

namespace Jaunt.Benchmarks.Deep;

public static class DeepStats
{
    /// <summary>Exact nearest-rank percentile over an ascending array; q is 0..100.</summary>
    public static double Percentile(double[] sorted, double q)
    {
        if (sorted.Length == 0) return double.NaN;
        int rank = (int)Math.Ceiling(q / 100.0 * sorted.Length);
        if (rank < 1) rank = 1;
        if (rank > sorted.Length) rank = sorted.Length;
        return sorted[rank - 1];
    }

    public static double Mean(double[] values)
    {
        if (values.Length == 0) return double.NaN;
        double sum = 0;
        foreach (double v in values) sum += v;
        return sum / values.Length;
    }

    public static double Median(double[] values)
    {
        if (values.Length == 0) return double.NaN;
        double[] sorted = (double[])values.Clone();
        Array.Sort(sorted);
        return Percentile(sorted, 50);
    }

    public static double StandardDeviation(double[] values)
    {
        if (values.Length < 2) return 0;
        double mean = Mean(values);
        double sum = 0;
        foreach (double v in values) { double d = v - mean; sum += d * d; }
        return Math.Sqrt(sum / (values.Length - 1));
    }

    public static (double Min, double Median, double Max) MinMedianMax(double[] values)
    {
        if (values.Length == 0) return (double.NaN, double.NaN, double.NaN);
        double[] sorted = (double[])values.Clone();
        Array.Sort(sorted);
        return (sorted[0], Percentile(sorted, 50), sorted[^1]);
    }

    /// <summary>Ordinary least squares fit y = a + b x, plus R².</summary>
    public static (double Slope, double Intercept, double R2) LinearRegression(double[] xs, double[] ys)
    {
        if (xs.Length != ys.Length || xs.Length < 2) return (double.NaN, double.NaN, double.NaN);
        double mx = Mean(xs), my = Mean(ys);
        double covariance = 0, varianceX = 0;
        for (int i = 0; i < xs.Length; i++)
        {
            double dx = xs[i] - mx;
            covariance += dx * (ys[i] - my);
            varianceX += dx * dx;
        }
        if (varianceX == 0) return (double.NaN, double.NaN, double.NaN);
        double slope = covariance / varianceX;
        double intercept = my - slope * mx;
        double ssRes = 0, ssTot = 0;
        for (int i = 0; i < xs.Length; i++)
        {
            double predicted = intercept + slope * xs[i];
            double residual = ys[i] - predicted;
            ssRes += residual * residual;
            double total = ys[i] - my;
            ssTot += total * total;
        }
        double r2 = ssTot == 0 ? 1.0 : 1.0 - ssRes / ssTot;
        return (slope, intercept, r2);
    }
}

public readonly record struct GcSnapshot(int Gen0, int Gen1, int Gen2, TimeSpan Pause)
{
    public static GcSnapshot Capture() =>
        new(GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalPauseDuration());

    public (int Gen0, int Gen1, int Gen2, double PauseMs) Delta(GcSnapshot before) =>
        (Gen0 - before.Gen0, Gen1 - before.Gen1, Gen2 - before.Gen2, (Pause - before.Pause).TotalMilliseconds);
}

public sealed class WarmupResult
{
    public long Calls { get; init; }
    public int Batches { get; init; }
    public bool Stable { get; init; }
    public double ElapsedMs { get; init; }
    public double LastBatchMs { get; init; }
}

public readonly record struct BatchResult(double MedianUs, double MinUs, double AllocBPerOp, int Samples);

/// <summary>Measurement primitives shared by every deep dimension.</summary>
public static class DeepProtocol
{
    private const double BatchTargetMs = 50;

    public static long Timestamp() => Stopwatch.GetTimestamp();

    public static double TicksToUs(long ticks) => ticks * 1_000_000.0 / Stopwatch.Frequency;

    public static double ElapsedSeconds(long start) => (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;

    public static double ElapsedMs(long start) => ElapsedSeconds(start) * 1000.0;

    public static double ProcessCpuSeconds()
    {
        var proc = Process.GetCurrentProcess();
        proc.Refresh();
        return proc.TotalProcessorTime.TotalSeconds;
    }

    public static long WorkingSetBytes()
    {
        var proc = Process.GetCurrentProcess();
        proc.Refresh();
        return proc.WorkingSet64;
    }

    /// <summary>Two full, blocking, compacting collections; used before/after measurement windows.</summary>
    public static void FullGC()
    {
        for (int i = 0; i < 2; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    /// <summary>
    /// Tier-aware warm-up: batches sized to ~50 ms until the elapsed time and call-count floors are met and the best of
    /// the last three batches is within 5% of the best of the preceding three (or the hard cap is reached).
    /// </summary>
    public static WarmupResult Warmup(Action call, double warmMs, double warmMaxMs, int minCalls)
    {
        var batches = new List<double>();
        long calls = 0;
        int k = 1;
        var total = Stopwatch.StartNew();
        bool stable = false;
        while (true)
        {
            var batch = Stopwatch.StartNew();
            for (int i = 0; i < k; i++) call();
            double perCallMs = batch.Elapsed.TotalMilliseconds / k;
            batches.Add(perCallMs);
            calls += k;
            double safe = Math.Max(perCallMs, 0.000001);
            k = Math.Min(50_000_000, Math.Max(1, (int)(BatchTargetMs / safe)));

            if (total.Elapsed.TotalMilliseconds >= warmMaxMs) break;
            if (total.Elapsed.TotalMilliseconds >= warmMs && calls >= minCalls && batches.Count >= 6)
            {
                double last = batches.Skip(batches.Count - 3).Min();
                double previous = batches.Skip(batches.Count - 6).Take(3).Min();
                if (Math.Abs(last - previous) <= 0.05 * Math.Max(previous, 0.000001))
                {
                    stable = true;
                    break;
                }
            }
            if (total.Elapsed.TotalMilliseconds >= warmMaxMs) break;
        }

        return new WarmupResult
        {
            Calls = calls,
            Batches = batches.Count,
            Stable = stable,
            ElapsedMs = total.Elapsed.TotalMilliseconds,
            LastBatchMs = batches.Count == 0 ? 0 : batches[^1],
        };
    }

    /// <summary>Times <paramref name="batch"/> calls as one unit, repeated <paramref name="samples"/> times.</summary>
    public static BatchResult MeasureBatch(Action action, int batch, int samples, bool collectBeforeEach = true)
    {
        if (batch < 1) batch = 1;
        if (samples < 1) samples = 1;
        var perCall = new double[samples];
        long alloc = 0;
        for (int s = 0; s < samples; s++)
        {
            if (collectBeforeEach) FullGC();
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < batch; i++) action();
            perCall[s] = sw.Elapsed.TotalMicroseconds / batch;
            alloc += GC.GetAllocatedBytesForCurrentThread() - a0;
        }
        var sorted = (double[])perCall.Clone();
        Array.Sort(sorted);
        return new BatchResult(sorted[samples / 2], sorted[0], alloc / (double)(samples * batch), samples);
    }

    /// <summary>Per-invocation QPC timings for <paramref name="calls"/> calls.</summary>
    public static double[] MeasurePerCall(Action action, int calls)
    {
        if (calls < 1) calls = 1;
        var samples = new double[calls];
        for (int i = 0; i < calls; i++)
        {
            long t0 = Timestamp();
            action();
            samples[i] = TicksToUs(Timestamp() - t0);
        }
        return samples;
    }
}

/// <summary>Compiles and evaluates a cross-corpus workload once, then calls <c>main()</c> and optional <c>result()</c>.</summary>
public sealed class DeepWorkloadRunner : IDisposable
{
    public JsEngine Engine { get; }
    public JsFunction Main { get; }
    private readonly JsFunction? _result;

    private DeepWorkloadRunner(JsEngine engine, JsFunction main, JsFunction? result)
    {
        Engine = engine;
        Main = main;
        _result = result;
    }

    public static DeepWorkloadRunner Create(string source, string name)
    {
        var script = JsCompiler.CompileScript(source, new JsCompileOptions { SourceName = name });
        var engine = new JsEngine();
        try
        {
            engine.Evaluate(script);
            var main = engine.GetFunction("main");
            JsFunction? result = null;
            try { result = engine.GetFunction("result"); } catch { }
            return new DeepWorkloadRunner(engine, main, result);
        }
        catch
        {
            engine.Dispose();
            throw;
        }
    }

    public string Call()
    {
        var value = Engine.Invoke(Main);
        if (_result is not null) value = Engine.Invoke(_result);
        return value.ToString();
    }

    public void Dispose() => Engine.Dispose();
}
