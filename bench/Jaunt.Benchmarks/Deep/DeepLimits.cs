using System.Diagnostics;
using Jaunt;

namespace Jaunt.Benchmarks.Deep;

/// <summary>Budget, timeout and cancellation behaviour of the VM: overshoot, latencies and checkpoint cost.</summary>
public static class DeepLimits
{
    public static void Run(DeepOptions o, DeepRun run)
    {
        TimeoutOvershoot(o, run);
        TokenCancellation(o, run);
        InterruptLatency(o, run);
        InstructionPrecision(o, run);
        CheckpointOverhead(o, run);
        BlockedHostCallback(o, run);
    }

    private static void TimeoutOvershoot(DeepOptions o, DeepRun run)
    {
        try
        {
            using (var warm = new JsEngine()) warm.Evaluate("1");
            var script = JsCompiler.CompileScript("for(;;){}");
            foreach (int timeoutMs in o.LimitTimeoutsMs)
            {
                var elapsed = new List<double>();
                var overshoot = new List<double>();
                string kind = "";
                int completed = 0;
                for (int attempt = 0; attempt < o.LimitAttempts; attempt++)
                {
                    var options = new JsEngineOptions { Limits = new JsLimits { Timeout = TimeSpan.FromMilliseconds(timeoutMs) } };
                    using var engine = new JsEngine(options);
                    engine.Evaluate("1");
                    long t0 = DeepProtocol.Timestamp();
                    try
                    {
                        engine.Evaluate(script);
                        completed++;
                        kind = "completed";
                    }
                    catch (JsLimitExceededException ex)
                    {
                        kind = ex.Kind.ToString();
                    }
                    double ms = DeepProtocol.ElapsedMs(t0);
                    elapsed.Add(ms);
                    overshoot.Add(ms - timeoutMs);
                }

                (double p50, double p99, double max) = P50P99Max(elapsed);
                run.Limits.Add(new LimitRow
                {
                    Case = $"timeout.{timeoutMs}ms",
                    Kind = kind,
                    Attempts = o.LimitAttempts,
                    P50Ms = p50,
                    P99Ms = p99,
                    MaxMs = max,
                    OvershootP99Ms = Percentile(overshoot, 99),
                    Note = completed == 0 ? "expected JsLimitExceededException(Timeout) on every attempt" : $"{completed} attempt(s) completed before the deadline",
                });
            }
        }
        catch (Exception ex)
        {
            run.Errors.Add(new DeepError { Dimension = "limits", Case = "timeout", Message = ex.GetType().Name + ": " + ex.Message.Split('\n')[0] });
        }
    }

    private static void TokenCancellation(DeepOptions o, DeepRun run)
    {
        var cancelCallUs = new List<double>();
        var signalToExceptionUs = new List<double>();
        string note = "";
        try
        {
            using (var warm = new JsEngine()) warm.Evaluate("1");
            var script = JsCompiler.CompileScript("for(;;){}");
            for (int attempt = 0; attempt < o.LimitAttempts; attempt++)
            {
                using var engine = new JsEngine();
                using var cts = new CancellationTokenSource();
                using var started = new ManualResetEventSlim(false);
                long exceptionTs = 0;
                Exception? unexpected = null;
                var worker = new Thread(() =>
                {
                    started.Set();
                    try { engine.Evaluate(script, cts.Token); }
                    catch (OperationCanceledException) { exceptionTs = DeepProtocol.Timestamp(); }
                    catch (Exception ex) { unexpected = ex; }
                }) { IsBackground = true };
                worker.Start();
                started.Wait();
                SpinWait.SpinUntil(() => engine.IsExecuting, TimeSpan.FromSeconds(5));
                long t0 = DeepProtocol.Timestamp();
                cts.Cancel();
                long t1 = DeepProtocol.Timestamp();
                if (!worker.Join(TimeSpan.FromSeconds(10)))
                {
                    engine.Dispose();
                    worker.Join(TimeSpan.FromSeconds(2));
                    note = "a cancellation attempt did not finish within 10 s";
                }
                cancelCallUs.Add(DeepProtocol.TicksToUs(t1 - t0));
                if (exceptionTs != 0) signalToExceptionUs.Add(DeepProtocol.TicksToUs(exceptionTs - t0));
                if (unexpected is not null) note = unexpected.GetType().Name + ": " + unexpected.Message;
            }

            if (cancelCallUs.Count == 0)
                throw new InvalidOperationException("no cancellation attempts completed");
            (double p50, double p99, double max) = P50P99Max(cancelCallUs);
            run.Limits.Add(new LimitRow
            {
                Case = "cancel.token",
                Kind = "OperationCanceled",
                Attempts = cancelCallUs.Count,
                P50Ms = p50 / 1000.0,
                P99Ms = p99 / 1000.0,
                MaxMs = max / 1000.0,
                OvershootP99Ms = signalToExceptionUs.Count == 0 ? null : Percentile(signalToExceptionUs, 99) / 1000.0,
                Note = (signalToExceptionUs.Count == 0 ? "no exception observed; " : $"signal->exception p50 {Percentile(signalToExceptionUs, 50) / 1000.0:F3} ms; ") + note,
            });
        }
        catch (Exception ex)
        {
            run.Errors.Add(new DeepError { Dimension = "limits", Case = "cancel.token", Message = ex.GetType().Name + ": " + ex.Message.Split('\n')[0] });
        }
    }

    private static void InterruptLatency(DeepOptions o, DeepRun run)
    {
        var interruptCallUs = new List<double>();
        var signalToExceptionUs = new List<double>();
        string note = "";
        try
        {
            using (var warm = new JsEngine()) warm.Evaluate("1");
            var script = JsCompiler.CompileScript("for(;;){}");
            for (int attempt = 0; attempt < o.LimitAttempts; attempt++)
            {
                using var engine = new JsEngine();
                using var started = new ManualResetEventSlim(false);
                long exceptionTs = 0;
                var worker = new Thread(() =>
                {
                    started.Set();
                    try { engine.Evaluate(script, CancellationToken.None); }
                    catch (OperationCanceledException) { exceptionTs = DeepProtocol.Timestamp(); }
                }) { IsBackground = true };
                worker.Start();
                started.Wait();
                SpinWait.SpinUntil(() => engine.IsExecuting, TimeSpan.FromSeconds(5));
                long t0 = DeepProtocol.Timestamp();
                engine.Interrupt();
                long t1 = DeepProtocol.Timestamp();
                if (!worker.Join(TimeSpan.FromSeconds(10)))
                {
                    engine.Dispose();
                    worker.Join(TimeSpan.FromSeconds(2));
                    note = "an interrupt attempt did not finish within 10 s";
                }
                interruptCallUs.Add(DeepProtocol.TicksToUs(t1 - t0));
                if (exceptionTs != 0) signalToExceptionUs.Add(DeepProtocol.TicksToUs(exceptionTs - t0));
            }

            if (interruptCallUs.Count == 0) throw new InvalidOperationException("no interrupt attempts completed");
            (double p50, double p99, double max) = P50P99Max(interruptCallUs);
            run.Limits.Add(new LimitRow
            {
                Case = "cancel.interrupt",
                Kind = "OperationCanceled",
                Attempts = interruptCallUs.Count,
                P50Ms = p50 / 1000.0,
                P99Ms = p99 / 1000.0,
                MaxMs = max / 1000.0,
                OvershootP99Ms = signalToExceptionUs.Count == 0 ? null : Percentile(signalToExceptionUs, 99) / 1000.0,
                Note = (signalToExceptionUs.Count == 0 ? "no exception observed; " : $"signal->exception p50 {Percentile(signalToExceptionUs, 50) / 1000.0:F3} ms; ") + note,
            });
        }
        catch (Exception ex)
        {
            run.Errors.Add(new DeepError { Dimension = "limits", Case = "cancel.interrupt", Message = ex.GetType().Name + ": " + ex.Message.Split('\n')[0] });
        }
    }

    private static void InstructionPrecision(DeepOptions o, DeepRun run)
    {
        try
        {
            const string source = "function main(){let s=0;for(let i=0;i<200000;i++)s=(s+i*3)%1000003;return s;}";
            var script = JsCompiler.CompileScript(source);

            long work;
            using (var baseline = new JsEngine())
            {
                baseline.Evaluate(script);
                JsFunction main = baseline.GetFunction("main");
                baseline.Invoke(main);
                work = baseline.GetStatistics().LastWorkUnits;
            }

            long limit = Math.Max(1, (long)(work * 0.99));
            string kind = "completed";
            long observed = 0;
            double elapsedMs;
            using (var limited = new JsEngine(new JsEngineOptions { Limits = new JsLimits { MaxInstructions = limit } }))
            {
                limited.Evaluate(script);
                JsFunction main = limited.GetFunction("main");
                long t0 = DeepProtocol.Timestamp();
                try { limited.Invoke(main); }
                catch (JsLimitExceededException ex)
                {
                    kind = ex.Kind.ToString();
                    observed = ex.Observed;
                }
                elapsedMs = DeepProtocol.ElapsedMs(t0);
            }

            run.Limits.Add(new LimitRow
            {
                Case = "instructions.precision",
                Kind = kind,
                Attempts = 1,
                P50Ms = elapsedMs,
                P99Ms = elapsedMs,
                MaxMs = elapsedMs,
                OvershootP99Ms = observed == 0 ? null : observed - limit,
                Note = $"unlimited work={work}; limit={limit}; observed={observed}; checkpoint granularity ~ {Math.Max(0, observed - limit)} units",
            });
        }
        catch (Exception ex)
        {
            run.Errors.Add(new DeepError { Dimension = "limits", Case = "instructions.precision", Message = ex.GetType().Name + ": " + ex.Message.Split('\n')[0] });
        }
    }

    private static void CheckpointOverhead(DeepOptions o, DeepRun run)
    {
        try
        {
            long iterations = 1_000_000;
            double calibration = TimeOnce(iterations, out _);
            if (calibration <= 0) calibration = 1;
            iterations = Math.Clamp((long)(iterations * o.LimitWorkTargetMs / calibration), 1_000, 2_000_000_000);
            string source = WorkSource(iterations);
            var script = JsCompiler.CompileScript(source);

            var configs = new (string Name, JsEngineOptions Options)[]
            {
                ("unlimited", new JsEngineOptions()),
                ("timeout=30s", new JsEngineOptions { Limits = new JsLimits { Timeout = TimeSpan.FromSeconds(30) } }),
                ("instructions=huge", new JsEngineOptions { Limits = new JsLimits { MaxInstructions = long.MaxValue / 4 } }),
                ("timeout+instructions", new JsEngineOptions { Limits = new JsLimits { Timeout = TimeSpan.FromSeconds(30), MaxInstructions = long.MaxValue / 4 } }),
            };

            var engines = new (string Name, JsEngine Engine, JsFunction Main)[configs.Length];
            try
            {
                for (int i = 0; i < configs.Length; i++)
                {
                    var engine = new JsEngine(configs[i].Options);
                    engine.Evaluate(script);
                    JsFunction main = engine.GetFunction("main");
                    engines[i] = (configs[i].Name, engine, main);
                    engine.Invoke(main); // engine-local warm-up, untimed
                }

                int rounds = Math.Max(3, o.Samples);
                var perConfig = new List<double>[configs.Length];
                for (int i = 0; i < perConfig.Length; i++) perConfig[i] = new List<double>(rounds);
                for (int round = 0; round < rounds; round++)
                {
                    bool reverse = (round & 1) == 1;
                    for (int step = 0; step < engines.Length; step++)
                    {
                        int i = reverse ? engines.Length - 1 - step : step;
                        long t0 = DeepProtocol.Timestamp();
                        engines[i].Engine.Invoke(engines[i].Main);
                        perConfig[i].Add(DeepProtocol.TicksToUs(DeepProtocol.Timestamp() - t0));
                    }
                }

                double baseline = Median(perConfig[0]);
                for (int i = 0; i < engines.Length; i++)
                {
                    double median = Median(perConfig[i]);
                    double spread = perConfig[i].Max() - perConfig[i].Min();
                    run.Checkpoints.Add(new CheckpointRow
                    {
                        Configuration = engines[i].Name,
                        Rounds = rounds,
                        MedianUs = median,
                        DeltaPercent = baseline == 0 ? 0 : (median - baseline) / baseline * 100.0,
                        SpreadPercent = median == 0 ? 0 : spread / median * 100.0,
                    });
                }
            }
            finally
            {
                foreach (var (_, engine, _) in engines) engine?.Dispose();
            }
        }
        catch (Exception ex)
        {
            run.Errors.Add(new DeepError { Dimension = "limits", Case = "checkpoint-overhead", Message = ex.GetType().Name + ": " + ex.Message.Split('\n')[0] });
        }
    }

    private static double TimeOnce(long iterations, out JsFunction main)
    {
        var script = JsCompiler.CompileScript(WorkSource(iterations));
        using var engine = new JsEngine();
        engine.Evaluate(script);
        main = engine.GetFunction("main");
        engine.Invoke(main);
        long t0 = DeepProtocol.Timestamp();
        engine.Invoke(main);
        return DeepProtocol.ElapsedMs(t0);
    }

    private static string WorkSource(long iterations) =>
        $"function main(){{let s=0;for(let i=0;i<{iterations};i++)s=(s+i*3)%1000003;return s;}}";

    private static void BlockedHostCallback(DeepOptions o, DeepRun run)
    {
        try
        {
            using (var warm = new JsEngine()) warm.Evaluate("1");
            var options = new JsEngineOptions { Limits = new JsLimits { Timeout = TimeSpan.FromMilliseconds(1) } };
            var elapsed = new List<double>();
            var overshoot = new List<double>();
            string kind = "";
            // One attempt: the deadline is checked every 1024 work units, so a blocking callback multiplies the overshoot.
            int attempts = 1;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                using var engine = new JsEngine(options);
                engine.SetFunction("sleep", (double ms) =>
                {
                    long until = DeepProtocol.Timestamp() + (long)(ms / 1000.0 * Stopwatch.Frequency);
                    while (DeepProtocol.Timestamp() < until) Thread.SpinWait(50);
                    return 0.0;
                });
                var script = JsCompiler.CompileScript("for(;;){sleep(2);}");
                long t0 = DeepProtocol.Timestamp();
                try { engine.Evaluate(script); kind = "completed"; }
                catch (JsLimitExceededException ex) { kind = ex.Kind.ToString(); }
                double ms = DeepProtocol.ElapsedMs(t0);
                elapsed.Add(ms);
                overshoot.Add(ms - 1);
            }
            (double p50, double p99, double max) = P50P99Max(elapsed);
            run.Limits.Add(new LimitRow
            {
                Case = "blocked-host",
                Kind = kind,
                Attempts = attempts,
                P50Ms = p50,
                P99Ms = p99,
                MaxMs = max,
                OvershootP99Ms = Percentile(overshoot, 99),
                Note = "limits are cooperative and the deadline is polled every 1024 work units: a 2 ms blocking callback makes a 1 ms timeout overshoot to seconds",
            });
        }
        catch (Exception ex)
        {
            run.Errors.Add(new DeepError { Dimension = "limits", Case = "blocked-host", Message = ex.GetType().Name + ": " + ex.Message.Split('\n')[0] });
        }
    }

    private static (double P50, double P99, double Max) P50P99Max(List<double> values)
    {
        double[] sorted = values.ToArray();
        Array.Sort(sorted);
        return (Percentile(sorted, 50), Percentile(sorted, 99), sorted.Length == 0 ? double.NaN : sorted[^1]);
    }

    private static double Percentile(List<double> values, double q) => Percentile(values.ToArray(), q);

    private static double Percentile(double[] values, double q)
    {
        Array.Sort(values);
        return DeepStats.Percentile(values, q);
    }

    private static double Median(List<double> values)
    {
        double[] sorted = values.ToArray();
        Array.Sort(sorted);
        return DeepStats.Percentile(sorted, 50);
    }
}
