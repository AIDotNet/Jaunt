using System.Diagnostics;
using Jaunt;

namespace Jaunt.Benchmarks.Deep;

/// <summary>
/// Short soak / retention screening: continuous invocation on one engine, or engine create→evaluate→dispose churn.
/// Heap is sampled after full blocking collections; sampling pauses are excluded from interval throughput.
/// </summary>
public static class DeepSoak
{
    public static void Run(DeepOptions o, DeepRun run, string invokeSource)
    {
        foreach (string mode in o.SoakModes)
        {
            try
            {
                run.Soak.Add(MeasureMode(o, mode, invokeSource));
            }
            catch (Exception ex)
            {
                run.Errors.Add(new DeepError { Dimension = "soak", Case = mode, Message = ex.GetType().Name + ": " + ex.Message.Split('\n')[0] });
            }
        }
    }

    private static SoakRow MeasureMode(DeepOptions o, string mode, string invokeSource)
    {
        JsValue sink = default;
        JsEngine? engine = null;
        JsFunction? main = null;
        JsScript? churnScript = null;

        Action call;
        if (mode == "invoke")
        {
            engine = new JsEngine();
            engine.Evaluate(JsCompiler.CompileScript(invokeSource));
            main = engine.GetFunction("main");
            call = () => sink = engine.Invoke(main!);
        }
        else
        {
            churnScript = JsCompiler.CompileScript(Workloads.Small);
            call = () =>
            {
                using var e = new JsEngine();
                e.Evaluate(churnScript!);
                JsFunction f = e.GetFunction("main");
                sink = e.Invoke(f);
            };
        }

        try
        {
            DeepProtocol.Warmup(call, Math.Min(1000, o.SoakSeconds * 1000.0 / 4), Math.Min(2000, o.SoakSeconds * 1000.0 / 2), 32);
            DeepProtocol.FullGC();

            var heapSamples = new List<(double Seconds, double Bytes)> { (0.0, GC.GetTotalMemory(forceFullCollection: false)) };
            var intervalOps = new List<double>();
            var intervalWalls = new List<double>();
            double totalMeasuredWall = 0;
            double totalPauseMs = 0;
            long totalCalls = 0;
            long workingSet = 0;

            var total = Stopwatch.StartNew();
            long intervalStart = DeepProtocol.Timestamp();
            GcSnapshot intervalGc = GcSnapshot.Capture();
            long intervalCalls = 0;

            while (total.Elapsed.TotalSeconds < o.SoakSeconds)
            {
                call();
                intervalCalls++;
                if (DeepProtocol.ElapsedSeconds(intervalStart) < o.SoakSampleSeconds) continue;

                long intervalEnd = DeepProtocol.Timestamp();
                double wall = DeepProtocol.TicksToUs(intervalEnd - intervalStart) / 1_000_000.0;
                var gc = GcSnapshot.Capture().Delta(intervalGc);
                if (wall > 0)
                {
                    intervalOps.Add(intervalCalls / wall);
                    intervalWalls.Add(wall);
                    totalMeasuredWall += wall;
                    totalPauseMs += gc.PauseMs;
                    totalCalls += intervalCalls;
                }

                DeepProtocol.FullGC();
                workingSet = DeepProtocol.WorkingSetBytes();
                heapSamples.Add((total.Elapsed.TotalSeconds, GC.GetTotalMemory(forceFullCollection: false)));

                intervalStart = DeepProtocol.Timestamp();
                intervalGc = GcSnapshot.Capture();
                intervalCalls = 0;
            }

            if (intervalCalls > 0)
            {
                double wall = DeepProtocol.ElapsedSeconds(intervalStart);
                if (wall > 0)
                {
                    intervalOps.Add(intervalCalls / wall);
                    intervalWalls.Add(wall);
                    totalMeasuredWall += wall;
                    totalCalls += intervalCalls;
                }
            }

            DeepProtocol.FullGC();
            workingSet = DeepProtocol.WorkingSetBytes();
            heapSamples.Add((total.Elapsed.TotalSeconds, GC.GetTotalMemory(forceFullCollection: false)));

            double retainedKbPerMin = 0, r2 = 0, growthKb = 0;
            if (heapSamples.Count >= 3)
            {
                var fit = heapSamples.Skip(1).ToArray();
                double[] xs = fit.Select(x => x.Seconds).ToArray();
                double[] ys = fit.Select(x => x.Bytes).ToArray();
                (double slope, _, double fitR2) = DeepStats.LinearRegression(xs, ys);
                retainedKbPerMin = slope * 60.0 / 1024.0;
                r2 = fitR2;
                growthKb = (ys[^1] - ys[0]) / 1024.0;
            }

            double opsMedian = intervalOps.Count == 0 ? double.NaN : DeepStats.Median(intervalOps.ToArray());
            double pausePercent = totalMeasuredWall <= 0 ? double.NaN : totalPauseMs / (totalMeasuredWall * 1000.0) * 100.0;
            bool leak = retainedKbPerMin > o.SoakLeakKbPerMin && r2 > 0.5;
            bool screening = o.SoakSeconds < 300;

            string note = $"working set {workingSet / 1024.0 / 1024.0:F1} MB; " +
                          (screening ? "short run is a screening check only (use --soak-seconds 300+ for leak investigation)" : "long run");
            if (mode == "invoke" && engine is not null)
                note += $"; trackedBytes (cumulative accounting) {engine.GetStatistics().TrackedBytes}";

            return new SoakRow
            {
                Mode = mode,
                Seconds = o.SoakSeconds,
                Intervals = intervalOps.Count,
                Calls = totalCalls,
                OpsPerSecMedian = opsMedian,
                RetainedKbPerMin = retainedKbPerMin,
                R2 = r2,
                GrowthKb = growthKb,
                GcPausePercent = pausePercent,
                TrackedBytes = mode == "invoke" && engine is not null ? engine.GetStatistics().TrackedBytes : null,
                LeakSuspected = leak,
                ScreeningOnly = screening,
                Note = note,
            };
        }
        finally
        {
            engine?.Dispose();
            GC.KeepAlive(sink);
        }
    }
}
