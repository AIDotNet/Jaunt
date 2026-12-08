using System.Diagnostics;
using System.Globalization;
using System.Text;
using Jaunt;

namespace Jaunt.Benchmarks.Deep;

/// <summary>Host boundary matrix: host→JS calls, JS→host callbacks, JSON, DTOs, modules and plugin end-to-end.</summary>
public static class DeepHost
{
    private static JsValue _valueSink;
    private static string? _stringSink;
    private static object? _objectSink;

    public static void Run(DeepOptions o, DeepRun run)
    {
        void Case(string id, Action body)
        {
            if (o.CaseFilter.Length > 0 && !id.Contains(o.CaseFilter, StringComparison.Ordinal)) return;
            try { body(); }
            catch (Exception ex) { run.Errors.Add(new DeepError { Dimension = "host", Case = id, Message = ex.GetType().Name + ": " + ex.Message.Split('\n')[0] }); }
        }

        Case("host-to-js.arity0", () => MeasureGlobalInvocation(o, run, "host-to-js.arity0", "function main(){return 42;}", static (e, f) => e.Invoke(f), true));
        Case("host-to-js.arity1", () => MeasureGlobalInvocation(o, run, "host-to-js.arity1", "function main(a){return a+1;}", static (e, f) => e.Invoke(f, JsValue.From(1)), true));
        Case("host-to-js.arity2", () => MeasureGlobalInvocation(o, run, "host-to-js.arity2", "function main(a,b){return a+b;}", static (e, f) => e.Invoke(f, JsValue.From(1), JsValue.From(2)), true));
        Case("host-to-js.arity3", () => MeasureGlobalInvocation(o, run, "host-to-js.arity3", "function main(a,b,c){return a+b+c;}", static (e, f) => e.Invoke(f, JsValue.From(1), JsValue.From(2), JsValue.From(3)), true));
        Case("host-to-js.span", () => MeasureGlobalInvocation(o, run, "host-to-js.span", "function main(a,b){return a+b;}", static (e, f) => e.Invoke(f, new[] { JsValue.From(1), JsValue.From(2) }), true));

        Case("js-to-host", () => MeasureJsToHost(o, run));
        Case("json", () => MeasureJson(o, run));
        Case("dto", () => MeasureDtos(o, run));
        Case("module.cached-export", () => MeasureModuleExport(o, run));
        Case("plugin.end-to-end", () => MeasurePlugin(o, run));
    }

    private static void MeasureGlobalInvocation(DeepOptions o, DeepRun run, string id, string source, Func<JsEngine, JsFunction, JsValue> invoke, bool gate)
    {
        using var engine = new JsEngine();
        engine.Evaluate(JsCompiler.CompileScript(source));
        JsFunction main = engine.GetFunction("main");

        DeepProtocol.Warmup(() => _valueSink = invoke(engine, main), o.WarmMs, o.WarmMaxMs, o.WarmMinCalls);
        BatchResult result = DeepProtocol.MeasureBatch(() => _valueSink = invoke(engine, main), o.HostBatch, o.HostSamples);

        run.Host.Add(new HostRow
        {
            Case = id,
            Method = "batch",
            N = o.HostBatch * o.HostSamples,
            UsPerOp = result.MedianUs,
            NsPerOp = result.MedianUs * 1000.0,
            AllocBPerOp = result.AllocBPerOp,
            Gate = gate,
        });
    }

    private static void MeasureJsToHost(DeepOptions o, DeepRun run)
    {
        const string loop = "function main(){let s=0;for(let i=0;i<10000;i++)s+=add(s,i);return s;}";
        int batch = Math.Max(5, o.HostBatch / 1000);

        double typedNs, rawNs, localNs;

        using (var typed = new JsEngine())
        {
            typed.SetFunction("add", (double a, double b) => a + b);
            typed.Evaluate(JsCompiler.CompileScript(loop));
            JsFunction main = typed.GetFunction("main");
            var typeResult = MeasureMain(typed, main, o, batch);
            typedNs = typeResult.NsPerRun / 10000.0;
            run.Host.Add(new HostRow
            {
                Case = "js-to-host.typed",
                Method = "batch(main=10k calls)",
                N = batch * o.HostSamples,
                UsPerOp = typeResult.MedianUs,
                NsPerOp = typedNs,
                AllocBPerOp = typeResult.AllocBPerOp / 10000.0,
                Gate = true,
                Note = "usPerOp per main() run; nsPerOp per host call",
            });
        }

        using (var raw = new JsEngine())
        {
            raw.SetFunction("add", static (ref JsCallContext c) => JsValue.From(c.GetNumber(0) + c.GetNumber(1)), 2);
            raw.Evaluate(JsCompiler.CompileScript(loop));
            JsFunction main = raw.GetFunction("main");
            var rawResult = MeasureMain(raw, main, o, batch);
            rawNs = rawResult.NsPerRun / 10000.0;
            run.Host.Add(new HostRow
            {
                Case = "js-to-host.raw",
                Method = "batch(main=10k calls)",
                N = batch * o.HostSamples,
                UsPerOp = rawResult.MedianUs,
                NsPerOp = rawNs,
                AllocBPerOp = rawResult.AllocBPerOp / 10000.0,
                Gate = true,
                Note = "usPerOp per main() run; nsPerOp per host call",
            });
        }

        using (var local = new JsEngine())
        {
            local.Evaluate(JsCompiler.CompileScript("function add(a,b){return a+b;}" + loop));
            JsFunction main = local.GetFunction("main");
            var localResult = MeasureMain(local, main, o, batch);
            localNs = localResult.NsPerRun / 10000.0;
            run.Host.Add(new HostRow
            {
                Case = "js-to-host.local-baseline",
                Method = "batch(main=10k calls)",
                N = batch * o.HostSamples,
                UsPerOp = localResult.MedianUs,
                NsPerOp = localNs,
                AllocBPerOp = localResult.AllocBPerOp / 10000.0,
                Gate = false,
                Note = "same loop with a JS-local add; nsPerOp per JS→JS call",
            });
            HostRow? typedRow = run.Host.FirstOrDefault(r => r.Case == "js-to-host.typed");
            if (typedRow is not null)
                typedRow.Note += $"; isolated host-call cost ≈ {typedNs - localNs:F2} ns vs JS→JS baseline";
            HostRow? rawRow = run.Host.FirstOrDefault(r => r.Case == "js-to-host.raw");
            if (rawRow is not null)
                rawRow.Note += $"; isolated host-call cost ≈ {rawNs - localNs:F2} ns vs JS→JS baseline";
        }
    }

    private readonly record struct MainResult(double MedianUs, double NsPerRun, double AllocBPerOp);

    private static MainResult MeasureMain(JsEngine engine, JsFunction main, DeepOptions o, int batch)
    {
        DeepProtocol.Warmup(() => _valueSink = engine.Invoke(main), o.WarmMs, o.WarmMaxMs, o.WarmMinCalls);
        BatchResult result = DeepProtocol.MeasureBatch(() => _valueSink = engine.Invoke(main), batch, o.HostSamples);
        return new MainResult(result.MedianUs, result.MedianUs * 1000.0, result.AllocBPerOp);
    }

    private static void MeasureJson(DeepOptions o, DeepRun run)
    {
        var payloads = new (string Label, string Json)[]
        {
            ("1kb", BuildJson(32)),
            ("100kb", BuildJson(3000)),
            ("1mb", BuildJson(30000)),
        };

        using var engine = new JsEngine();
        foreach ((string label, string json) in payloads)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(json);
            int batch = Math.Clamp(200_000 / Math.Max(utf8.Length, 1), 1, o.HostBatch);

            // string parse (engine-level root per call)
            DeepProtocol.Warmup(() => _valueSink = engine.ParseJson(json), o.WarmMs, o.WarmMaxMs, o.WarmMinCalls);
            BatchResult parse = DeepProtocol.MeasureBatch(() => _valueSink = engine.ParseJson(json), batch, o.HostSamples);
            run.Host.Add(MakeJsonRow($"json.parse-string.{label}", "batch", batch * o.HostSamples, parse, utf8.Length, false,
                "MB/s is payload bytes / median time"));

            // UTF-8 parse through an execution scope (scope creation included)
            DeepProtocol.Warmup(() =>
            {
                using var ex = engine.BeginExecution();
                _valueSink = ex.ParseJson(utf8);
                ex.Complete();
            }, o.WarmMs, o.WarmMaxMs, o.WarmMinCalls);
            BatchResult parseUtf8 = MeasureUtf8Parse(engine, utf8, batch, o.HostSamples);
            run.Host.Add(MakeJsonRow($"json.parse-utf8.{label}", "batch(scope-per-op)", batch * o.HostSamples, parseUtf8, utf8.Length, false,
                "scope creation is included; MB/s is payload bytes / median time"));

            JsValue parsed = engine.ParseJson(json);

            // stringify to string
            DeepProtocol.Warmup(() => _stringSink = engine.ToJsonString(parsed), o.WarmMs, o.WarmMaxMs, o.WarmMinCalls);
            BatchResult toText = DeepProtocol.MeasureBatch(() => _stringSink = engine.ToJsonString(parsed), batch, o.HostSamples);
            run.Host.Add(MakeJsonRow($"json.to-string.{label}", "batch", batch * o.HostSamples, toText, utf8.Length, false,
                "MB/s is payload bytes / median time"));

            if (label == "100kb")
            {
                DeepProtocol.Warmup(() => { _ = engine.ToJsonUtf8(parsed); }, o.WarmMs, o.WarmMaxMs, o.WarmMinCalls);
                BatchResult toUtf8 = DeepProtocol.MeasureBatch(() => { _ = engine.ToJsonUtf8(parsed); }, batch, o.HostSamples);
                run.Host.Add(MakeJsonRow("json.to-utf8.100kb", "batch", batch * o.HostSamples, toUtf8, utf8.Length, false,
                    "MB/s is payload bytes / median time"));
            }
        }
    }

    private static BatchResult MeasureUtf8Parse(JsEngine engine, byte[] utf8, int batch, int samples)
    {
        var perCall = new double[samples];
        long alloc = 0;
        for (int s = 0; s < samples; s++)
        {
            DeepProtocol.FullGC();
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < batch; i++)
            {
                using var ex = engine.BeginExecution();
                _valueSink = ex.ParseJson(utf8);
                ex.Complete();
            }
            perCall[s] = sw.Elapsed.TotalMicroseconds / batch;
            alloc += GC.GetAllocatedBytesForCurrentThread() - a0;
        }
        double[] sorted = (double[])perCall.Clone();
        Array.Sort(sorted);
        return new BatchResult(sorted[samples / 2], sorted[0], alloc / (double)(samples * batch), samples);
    }

    private static HostRow MakeJsonRow(string id, string method, int n, BatchResult result, int bytes, bool gate, string note) => new()
    {
        Case = id,
        Method = method,
        N = n,
        UsPerOp = result.MedianUs,
        NsPerOp = result.MedianUs * 1000.0,
        AllocBPerOp = result.AllocBPerOp,
        MbPerSec = result.MedianUs == 0 ? double.NaN : bytes / result.MedianUs,
        Gate = gate,
        Note = note,
    };

    private static void MeasureDtos(DeepOptions o, DeepRun run)
    {
        MeasureDto(o, run, "dto.flat.from-object", DeepDtos.CreateFlatDto(), DeepDtos.FlatDtoInfo);
        MeasureDto(o, run, "dto.flat.to-object", DeepDtos.CreateFlatDto(), DeepDtos.FlatDtoInfo);
        MeasureDto(o, run, "dto.nested.from-object", DeepDtos.CreateNestedDto(), DeepDtos.NestedDtoInfo);
        MeasureDto(o, run, "dto.nested.to-object", DeepDtos.CreateNestedDto(), DeepDtos.NestedDtoInfo);
    }

    private static void MeasureDto<T>(DeepOptions o, DeepRun run, string id, T dto, JsTypeInfo<T> info)
    {
        using var engine = new JsEngine();
        int batch = Math.Max(100, o.HostBatch / 10);
        bool toObject = id.EndsWith("to-object", StringComparison.Ordinal);

        JsValue jsValue = default;
        if (toObject)
        {
            using var setup = engine.BeginExecution();
            jsValue = setup.FromObject(dto, info);
            setup.Complete();
        }

        void Operation()
        {
            using var ex = engine.BeginExecution();
            if (toObject) _objectSink = ex.ToObject(jsValue, info);
            else _valueSink = ex.FromObject(dto, info);
            ex.Complete();
        }

        DeepProtocol.Warmup(Operation, o.WarmMs, o.WarmMaxMs, o.WarmMinCalls);
        BatchResult result = DeepProtocol.MeasureBatch(Operation, batch, o.HostSamples);
        run.Host.Add(new HostRow
        {
            Case = id,
            Method = "batch(scope-per-op)",
            N = batch * o.HostSamples,
            UsPerOp = result.MedianUs,
            NsPerOp = result.MedianUs * 1000.0,
            AllocBPerOp = result.AllocBPerOp,
            Gate = false,
            Note = "scope creation and conversion are both included",
        });
    }

    private static void MeasureModuleExport(DeepOptions o, DeepRun run)
    {
        var module = JsCompiler.CompileModule("export function transform(x){return x*2+1;}");
        using var engine = new JsEngine();
        var instance = engine.LoadModule(module);
        JsFunction transform = instance.GetFunction("transform");

        DeepProtocol.Warmup(() => _valueSink = engine.Invoke(transform, JsValue.From(7)), o.WarmMs, o.WarmMaxMs, o.WarmMinCalls);
        BatchResult result = DeepProtocol.MeasureBatch(() => _valueSink = engine.Invoke(transform, JsValue.From(7)), o.HostBatch, o.HostSamples);
        run.Host.Add(new HostRow
        {
            Case = "module.cached-export",
            Method = "batch",
            N = o.HostBatch * o.HostSamples,
            UsPerOp = result.MedianUs,
            NsPerOp = result.MedianUs * 1000.0,
            AllocBPerOp = result.AllocBPerOp,
            Gate = false,
            Note = "module compiled and instantiated once; per-call cost only",
        });
    }

    private static void MeasurePlugin(DeepOptions o, DeepRun run)
    {
        var module = JsCompiler.CompileModule(Workloads.PluginModule);
        using var plugin = JsPlugin.Create(
            module, "transform", DeepDtos.PluginInputInfo, DeepDtos.PluginOutputInfo,
            new JsPluginOptions { MaxConcurrency = 1 });
        PluginInput input = DeepDtos.CreatePluginInput();

        // Fresh realms are expensive; warm the JIT with a bounded count instead of a time-based loop.
        for (int i = 0; i < 512; i++) _objectSink = plugin.Invoke(input);

        int calls = Math.Max(200, o.HostBatch / 10);
        var perCall = new double[calls];
        DeepProtocol.FullGC();
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < calls; i++)
        {
            long t0 = DeepProtocol.Timestamp();
            _objectSink = plugin.Invoke(input);
            perCall[i] = DeepProtocol.TicksToUs(DeepProtocol.Timestamp() - t0);
        }
        long alloc = GC.GetAllocatedBytesForCurrentThread() - a0;
        double[] sorted = (double[])perCall.Clone();
        Array.Sort(sorted);
        double median = DeepStats.Percentile(sorted, 50);
        double p99 = DeepStats.Percentile(sorted, 99);

        run.Host.Add(new HostRow
        {
            Case = "plugin.end-to-end",
            Method = "per-call",
            N = calls,
            UsPerOp = median,
            NsPerOp = median * 1000.0,
            P50Us = median,
            P99Us = p99,
            AllocBPerOp = alloc / (double)calls,
            Gate = true,
            Note = "fresh engine + module init + JSON/DTO conversion + call + output per request",
        });
    }

    private static string BuildJson(int items)
    {
        var sb = new StringBuilder(items * 40 + 64);
        sb.Append("{\"id\":1,\"items\":[");
        for (int i = 0; i < items; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"i\":").Append(i)
              .Append(",\"s\":\"item-").Append(i)
              .Append("\",\"v\":").Append((i * 1.25).ToString("0.00", CultureInfo.InvariantCulture))
              .Append('}');
        }
        sb.Append("]}");
        return sb.ToString();
    }
}
