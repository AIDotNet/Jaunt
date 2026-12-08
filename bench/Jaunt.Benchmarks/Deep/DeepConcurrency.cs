using System.Diagnostics;
using Jaunt;

namespace Jaunt.Benchmarks.Deep;

/// <summary>
/// Throughput scaling across independent engines sharing one immutable compiled script, and across a FreshRealm
/// <see cref="JsPlugin{TInput,TOutput}"/>. One engine is never entered concurrently (the engine rejects that by design).
/// </summary>
public static class DeepConcurrency
{
    public static void Run(DeepOptions o, DeepRun run, string sharedSource)
    {
        foreach (string scenario in o.ConcScenarios)
        {
            double baselineOps = double.NaN;
            foreach (int threads in o.ConcLevels.OrderBy(x => x))
            {
                try
                {
                    var rounds = new List<Round>();
                    for (int r = 0; r < o.ConcRounds; r++) rounds.Add(MeasureRound(o, scenario, threads, sharedSource));
                    if (rounds.Count == 0) continue;

                    double[] ops = rounds.Select(x => x.TotalCalls / x.WallSeconds).ToArray();
                    Array.Sort(ops);
                    double medianOps = DeepStats.Percentile(ops, 50);
                    Round representative = rounds.OrderBy(x => Math.Abs(x.TotalCalls / x.WallSeconds - medianOps)).First();

                    double speedup = double.NaN;
                    double efficiency = double.NaN;
                    if (threads == 1) baselineOps = medianOps;
                    if (baselineOps > 0 && !double.IsNaN(baselineOps))
                    {
                        speedup = medianOps / baselineOps;
                        efficiency = speedup / threads;
                    }

                    (double perMin, double perMedian, double perMax) = DeepStats.MinMedianMax(representative.PerThreadOps);
                    double imbalance = perMedian == 0 ? 0 : (perMax - perMin) / perMedian * 100.0;

                    run.Concurrency.Add(new ConcurrencyRow
                    {
                        Scenario = scenario,
                        Threads = threads,
                        Rounds = rounds.Count,
                        WallMs = DeepStats.Median(rounds.Select(x => x.WallSeconds * 1000.0).ToArray()),
                        TotalCalls = (long)DeepStats.Median(rounds.Select(x => (double)x.TotalCalls).ToArray()),
                        OpsPerSec = medianOps,
                        Speedup = speedup,
                        ScalingEfficiency = efficiency,
                        CpuUtilization = DeepStats.Median(rounds.Select(x => x.CpuUtilization).ToArray()),
                        AllocBPerCall = DeepStats.Median(rounds.Select(x => x.AllocPerCall).ToArray()),
                        GcPauseMsPerSec = DeepStats.Median(rounds.Select(x => x.GcPauseMsPerSec).ToArray()),
                        PerThreadMinOpsPerSec = perMin,
                        PerThreadMedianOpsPerSec = perMedian,
                        PerThreadMaxOpsPerSec = perMax,
                        ThreadImbalancePercent = imbalance,
                        Oversubscribed = threads > Environment.ProcessorCount,
                        Note = threads > Environment.ProcessorCount ? "oversubscribed (more threads than logical processors)" : null,
                    });
                }
                catch (Exception ex)
                {
                    run.Errors.Add(new DeepError
                    {
                        Dimension = "concurrency",
                        Case = $"{scenario}.{threads}",
                        Message = ex.GetType().Name + ": " + ex.Message.Split('\n')[0],
                    });
                }
            }
        }
    }

    private sealed class Round
    {
        public double WallSeconds;
        public long TotalCalls;
        public double[] PerThreadOps = Array.Empty<double>();
        public double AllocPerCall;
        public double CpuUtilization;
        public double GcPauseMsPerSec;
    }

    private static Round MeasureRound(DeepOptions o, string scenario, int threads, string sharedSource)
    {
        JsScript? script = scenario == "shared" ? JsCompiler.CompileScript(sharedSource) : null;
        JsModule? module = scenario == "plugin" ? JsCompiler.CompileModule(Workloads.PluginModule) : null;
        JsPlugin<PluginInput, PluginOutput>? plugin = scenario == "plugin"
            ? JsPlugin.Create(module!, "transform", DeepDtos.PluginInputInfo, DeepDtos.PluginOutputInfo, new JsPluginOptions { MaxConcurrency = threads })
            : null;
        PluginInput input = DeepDtos.CreatePluginInput();

        try
        {
            var ready = new CountdownEvent(threads);
            using var start = new ManualResetEventSlim(false);
            var counts = new long[threads];
            var allocs = new long[threads];
            var ends = new long[threads];
            var errors = new Exception?[threads];
            long startTs = 0;
            int warmCalls = 16;

            var workers = new Thread[threads];
            for (int i = 0; i < threads; i++)
            {
                int index = i;
                workers[i] = new Thread(() =>
                {
                    bool signaled = false;
                    try
                    {
                        JsEngine? engine = null;
                        JsFunction? main = null;
                        if (script is not null)
                        {
                            engine = new JsEngine();
                            engine.Evaluate(script);
                            main = engine.GetFunction("main");
                        }

                        for (int w = 0; w < warmCalls; w++)
                        {
                            if (main is not null) engine!.Invoke(main);
                            else plugin!.Invoke(input);
                        }

                        long a0 = GC.GetAllocatedBytesForCurrentThread();
                        ready.Signal();
                        signaled = true;
                        start.Wait();
                        long localStart = Volatile.Read(ref startTs);
                        long count = 0;
                        JsValue last = default;
                        PluginOutput? lastOutput = null;
                        while (DeepProtocol.ElapsedSeconds(localStart) < o.ConcMs / 1000.0)
                        {
                            if (main is not null) last = engine!.Invoke(main);
                            else lastOutput = plugin!.Invoke(input);
                            count++;
                        }
                        counts[index] = count;
                        ends[index] = DeepProtocol.Timestamp();
                        allocs[index] = GC.GetAllocatedBytesForCurrentThread() - a0;
                        GC.KeepAlive(last);
                        GC.KeepAlive(lastOutput);
                        engine?.Dispose();
                    }
                    catch (Exception ex)
                    {
                        errors[index] = ex;
                    }
                    finally
                    {
                        if (!signaled)
                        {
                            try { ready.Signal(); } catch { }
                        }
                    }
                }) { IsBackground = true };
                workers[i].Start();
            }

            if (!ready.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("workers did not reach the start barrier");

            GcSnapshot gcStart = GcSnapshot.Capture();
            double cpuStart = DeepProtocol.ProcessCpuSeconds();
            startTs = DeepProtocol.Timestamp();
            Volatile.Write(ref startTs, startTs);
            start.Set();

            foreach (Thread worker in workers)
            {
                if (!worker.Join(TimeSpan.FromSeconds(120)))
                    throw new TimeoutException("a worker did not finish within 120 s");
            }

            double cpuSeconds = DeepProtocol.ProcessCpuSeconds() - cpuStart;
            var gc = GcSnapshot.Capture().Delta(gcStart);
            Exception? error = errors.FirstOrDefault(e => e is not null);
            if (error is not null) throw new AggregateException("a concurrency worker failed", error);

            long maxEnd = ends.Max();
            double wallSeconds = DeepProtocol.TicksToUs(maxEnd - startTs) / 1_000_000.0;
            if (wallSeconds <= 0) throw new InvalidOperationException("zero wall time");

            long totalCalls = counts.Sum();
            var perThreadOps = new double[threads];
            for (int i = 0; i < threads; i++)
            {
                double threadWall = DeepProtocol.TicksToUs(ends[i] - startTs) / 1_000_000.0;
                perThreadOps[i] = threadWall <= 0 ? 0 : counts[i] / threadWall;
            }

            return new Round
            {
                WallSeconds = wallSeconds,
                TotalCalls = totalCalls,
                PerThreadOps = perThreadOps,
                AllocPerCall = totalCalls == 0 ? double.NaN : allocs.Sum() / (double)totalCalls,
                CpuUtilization = wallSeconds * threads == 0 ? double.NaN : cpuSeconds / (wallSeconds * threads),
                GcPauseMsPerSec = wallSeconds == 0 ? double.NaN : gc.PauseMs / wallSeconds,
            };
        }
        finally
        {
            plugin?.Dispose();
        }
    }
}
