using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Jaunt;
using Jaunt.Jit;

namespace Jaunt.Benchmarks;

// =========================================================================
// Complex real-world business DTOs (source-generated AOT-safe bindings)
// =========================================================================

public sealed record BizOrderLine(string Sku, string Category, int Qty, double UnitPrice, double DiscountRate, bool Taxable);

public sealed record BizOrder(
    string OrderId,
    string MerchantId,
    string Region,
    string CustomerTier,
    long TimestampMs,
    List<BizOrderLine> Lines);

public sealed record BizOrderBatch(string BatchId, List<BizOrder> Orders);

public sealed record BizOrderResult(
    string OrderId,
    string MerchantId,
    double Subtotal,
    double DiscountTotal,
    double TaxTotal,
    double NetTotal,
    double RiskScore,
    bool Flagged);

public sealed record BizBatchSummary(
    string BatchId,
    int OrderCount,
    int FlaggedCount,
    double GrossRevenue,
    double NetRevenue,
    double TaxCollected,
    Dictionary<string, double> MerchantTotals,
    List<BizOrderResult> Results);

[JsSerializable(typeof(BizOrderLine))]
[JsSerializable(typeof(BizOrder))]
[JsSerializable(typeof(BizOrderBatch))]
[JsSerializable(typeof(BizOrderResult))]
[JsSerializable(typeof(BizBatchSummary))]
public partial class BizBindingContext : JsBindingContext { }

/// <summary>
/// Complex enterprise business &amp; large-data transfer benchmarks (<c>--biz</c>):
/// 1. Large E-Commerce Batch Settlement (2,000 orders x 5 lines = 10,000 nested DTOs via FromObject/ToObject)
/// 2. Large UTF-8 JSON Telemetry ETL (~1.5 MB UTF-8 JSON ParseJson -> JS analytics -> WriteJson UTF-8)
/// 3. Large Numeric/Time-Series Analytics (100,000 float64 readings + 100,000 int32 buckets across boundary)
/// </summary>
public static class BusinessDataBench
{
    private const string OrderSettlementJs = """
        const TAX_RATES = { US: 0.0825, EU: 0.20, APAC: 0.10, LATAM: 0.15 };
        const TIER_BONUS = { bronze: 0.0, silver: 0.03, gold: 0.06, platinum: 0.10 };
        const CAT_RISK = { electronics: 1.6, luxury: 2.2, digital: 1.9, apparel: 0.7, grocery: 0.3 };

        function settleBatch(batch) {
          const orders = batch.orders;
          const n = orders.length;
          const results = new Array(n);
          const merchantTotals = Object.create(null);
          let grossRevenue = 0;
          let netRevenue = 0;
          let taxCollected = 0;
          let flaggedCount = 0;

          for (let i = 0; i < n; i++) {
            const o = orders[i];
            const taxRate = TAX_RATES[o.region] ?? 0.12;
            const tierBonus = TIER_BONUS[o.customerTier] ?? 0.0;
            const lines = o.lines;
            let sub = 0;
            let disc = 0;
            let tax = 0;
            let risk = 0;
            let totalQty = 0;

            for (let j = 0; j < lines.length; j++) {
              const ln = lines[j];
              const lineGross = ln.qty * ln.unitPrice;
              const effDisc = Math.min(0.45, ln.discountRate + tierBonus);
              const lineDisc = lineGross * effDisc;
              const lineNet = lineGross - lineDisc;
              const lineTax = ln.taxable ? lineNet * taxRate : 0;
              sub += lineGross;
              disc += lineDisc;
              tax += lineTax;
              totalQty += ln.qty;
              risk += (CAT_RISK[ln.category] ?? 1.0) * (lineNet > 500 ? 1.5 : 1.0);
            }

            if (totalQty > 20) risk += 1.25;
            if (sub > 2500) risk += 2.0;
            const net = sub - disc + tax;
            const flagged = risk >= 8.5;
            if (flagged) flaggedCount++;

            grossRevenue += sub;
            netRevenue += net;
            taxCollected += tax;
            merchantTotals[o.merchantId] = (merchantTotals[o.merchantId] || 0) + net;

            results[i] = {
              orderId: o.orderId,
              merchantId: o.merchantId,
              subtotal: sub,
              discountTotal: disc,
              taxTotal: tax,
              netTotal: net,
              riskScore: risk,
              flagged: flagged
            };
          }

          return {
            batchId: batch.batchId,
            orderCount: n,
            flaggedCount: flaggedCount,
            grossRevenue: grossRevenue,
            netRevenue: netRevenue,
            taxCollected: taxCollected,
            merchantTotals: merchantTotals,
            results: results
          };
        }
        """;

    private const string TelemetryEtlJs = """
        function aggregateTelemetry(payload) {
          const events = payload.events;
          const n = events.length;
          const byService = Object.create(null);
          const anomalies = [];
          let totalLatency = 0;
          let errorCount = 0;

          for (let i = 0; i < n; i++) {
            const ev = events[i];
            const svc = ev.service;
            let agg = byService[svc];
            if (!agg) {
              agg = { service: svc, count: 0, errors: 0, sumLat: 0, maxLat: 0, sumBytes: 0 };
              byService[svc] = agg;
            }
            const lat = ev.metrics.latencyMs;
            const bytes = ev.metrics.bytesOut;
            agg.count++;
            agg.sumLat += lat;
            if (lat > agg.maxLat) agg.maxLat = lat;
            agg.sumBytes += bytes;
            totalLatency += lat;
            if (ev.status >= 500) {
              agg.errors++;
              errorCount++;
            }
            if (lat > 420 || ev.status >= 500) {
              anomalies.push({
                id: ev.id,
                service: svc,
                region: ev.tags.region,
                status: ev.status,
                latencyMs: lat
              });
            }
          }

          const services = [];
          for (const k in byService) {
            const a = byService[k];
            services.push({
              service: a.service,
              count: a.count,
              errors: a.errors,
              avgLatencyMs: a.sumLat / a.count,
              maxLatencyMs: a.maxLat,
              totalBytes: a.sumBytes
            });
          }

          return {
            batchId: payload.batchId,
            processed: n,
            errorCount: errorCount,
            avgLatencyMs: totalLatency / n,
            services: services,
            anomalies: anomalies
          };
        }
        """;

    private const string NumericTimeSeriesJs = """
        function analyzeSeries(values, buckets, bucketCount) {
          const n = values.length;
          const ema = new Float64Array(n);
          const bucketSum = new Float64Array(bucketCount);
          const bucketCnt = new Int32Array(bucketCount);
          const alpha = 0.15;
          const oneMinus = 1.0 - alpha;
          let prev = values[0];
          let sum = 0;
          let sumSq = 0;
          for (let i = 0; i < n; i++) {
            const v = values[i];
            prev = alpha * v + oneMinus * prev;
            ema[i] = prev;
            sum += v;
            sumSq += v * v;
            const b = buckets[i];
            bucketSum[b] += v;
            bucketCnt[b]++;
          }
          const mean = sum / n;
          const std = Math.sqrt(Math.max(1e-9, sumSq / n - mean * mean));
          let spikes = 0;
          for (let i = 0; i < n; i++) {
            const z = (values[i] - mean) / std;
            if (z > 2.0 || z < -2.0) spikes++;
          }
          return { ema: ema, bucketSum: bucketSum, mean: mean, std: std, spikes: spikes };
        }
        """;

    public static void Run(string[] args)
    {
        bool useJit = args.Contains("--jit");
        Console.WriteLine($"# BusinessDataBench ({(useJit ? "Jaunt + JIT" : "Jaunt Interpreter")}, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription})");

        var batch = BuildOrderBatch(orderCount: 2000, linesPerOrder: 5);
        var telemetryUtf8 = BuildTelemetryUtf8(eventCount: 5000);
        var (seriesValues, seriesBuckets, bucketCount) = BuildSeriesData(count: 100_000, buckets: 64);

        Console.WriteLine($"# Payloads: Orders=2,000 (10,000 lines, ~70K props) | TelemetryUTF8={telemetryUtf8.Length / 1024.0:F1} KB (5,000 events) | Series=100,000 f64 + 100,000 i32 (1.2 MB)");
        Console.WriteLine();

        BenchOrderDto(batch, useJit);
        BenchTelemetryUtf8(telemetryUtf8, useJit);
        BenchNumericSeries(seriesValues, seriesBuckets, bucketCount, useJit);
        BenchNumericSeriesTypedArray(seriesValues, seriesBuckets, bucketCount, useJit);
    }

    private static void BenchOrderDto(BizOrderBatch batch, bool useJit)
    {
        var script = JsCompiler.CompileScript(OrderSettlementJs, new JsCompileOptions { SourceName = "settle.js" });
        var opts = new JsEngineOptions
        {
            Limits = new JsLimits { MaxInstructions = 50_000_000, MaxTrackedBytes = 256L << 20, MaxOutputBytes = 128L << 20 }
        };
        if (useJit) opts = opts.WithJit();
        using var engine = new JsEngine(opts);
        engine.Evaluate(script);
        var fn = engine.GetFunction("settleBatch");
        var inInfo = BizBindingContext.Default.BizOrderBatch;
        var outInfo = BizBindingContext.Default.BizBatchSummary;

        // Warmup
        for (int w = 0; w < 3; w++)
        {
            using var ex = engine.BeginExecution(new JsExecutionOptions { MaxInstructions = 50_000_000, MaxOutputBytes = 128L << 20 });
            var jsIn = ex.FromObject(batch, inInfo);
            var jsOut = ex.Invoke(fn, jsIn);
            var res = ex.ToObject(jsOut, outInfo);
            ex.Complete();
            if (res.OrderCount != batch.Orders.Count) throw new Exception("OrderCount mismatch");
        }

        const int runs = 10;
        double tWrite = 0, tExec = 0, tRead = 0;
        long allocWrite = 0, allocExec = 0, allocRead = 0;
        for (int r = 0; r < runs; r++)
        {
            using var ex = engine.BeginExecution(new JsExecutionOptions { MaxInstructions = 50_000_000, MaxOutputBytes = 128L << 20 });
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long s0 = Stopwatch.GetTimestamp();
            var jsIn = ex.FromObject(batch, inInfo);
            long s1 = Stopwatch.GetTimestamp();
            long a1 = GC.GetAllocatedBytesForCurrentThread();
            var jsOut = ex.Invoke(fn, jsIn);
            long s2 = Stopwatch.GetTimestamp();
            long a2 = GC.GetAllocatedBytesForCurrentThread();
            var res = ex.ToObject(jsOut, outInfo);
            long s3 = Stopwatch.GetTimestamp();
            long a3 = GC.GetAllocatedBytesForCurrentThread();
            ex.Complete();
            tWrite += Stopwatch.GetElapsedTime(s0, s1).TotalMilliseconds;
            tExec += Stopwatch.GetElapsedTime(s1, s2).TotalMilliseconds;
            tRead += Stopwatch.GetElapsedTime(s2, s3).TotalMilliseconds;
            allocWrite += a1 - a0;
            allocExec += a2 - a1;
            allocRead += a3 - a2;
        }
        Console.WriteLine($"[1] DTO Batch Settlement (2K orders / 10K lines):");
        Console.WriteLine($"    FromObject: {tWrite / runs,7:F2} ms ({allocWrite / runs / 1024.0,7:F1} KB) | JS Exec: {tExec / runs,7:F2} ms ({allocExec / runs / 1024.0,7:F1} KB) | ToObject: {tRead / runs,7:F2} ms ({allocRead / runs / 1024.0,7:F1} KB) | TOTAL: {(tWrite + tExec + tRead) / runs,7:F2} ms");
    }

    private static void BenchTelemetryUtf8(byte[] utf8, bool useJit)
    {
        var script = JsCompiler.CompileScript(TelemetryEtlJs, new JsCompileOptions { SourceName = "telemetry.js" });
        var opts = new JsEngineOptions
        {
            Limits = new JsLimits { MaxInstructions = 50_000_000, MaxTrackedBytes = 256L << 20, MaxOutputBytes = 128L << 20 }
        };
        if (useJit) opts = opts.WithJit();
        using var engine = new JsEngine(opts);
        engine.Evaluate(script);
        var fn = engine.GetFunction("aggregateTelemetry");
        var writer = new ArrayBufferWriter<byte>(256 * 1024);

        for (int w = 0; w < 3; w++)
        {
            writer.Clear();
            using var ex = engine.BeginExecution(new JsExecutionOptions { MaxInstructions = 50_000_000, MaxOutputBytes = 128L << 20 });
            var jsIn = ex.ParseJson(utf8);
            var jsOut = ex.Invoke(fn, jsIn);
            ex.WriteJson(jsOut, writer);
            ex.Complete();
            if (writer.WrittenCount < 1024) throw new Exception("Unexpected empty telemetry output");
        }

        const int runs = 10;
        double tParse = 0, tExec = 0, tWrite = 0;
        long allocParse = 0, allocExec = 0, allocWrite = 0;
        int outBytes = 0;
        for (int r = 0; r < runs; r++)
        {
            writer.Clear();
            using var ex = engine.BeginExecution(new JsExecutionOptions { MaxInstructions = 50_000_000, MaxOutputBytes = 128L << 20 });
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long s0 = Stopwatch.GetTimestamp();
            var jsIn = ex.ParseJson(utf8);
            long s1 = Stopwatch.GetTimestamp();
            long a1 = GC.GetAllocatedBytesForCurrentThread();
            var jsOut = ex.Invoke(fn, jsIn);
            long s2 = Stopwatch.GetTimestamp();
            long a2 = GC.GetAllocatedBytesForCurrentThread();
            ex.WriteJson(jsOut, writer);
            long s3 = Stopwatch.GetTimestamp();
            long a3 = GC.GetAllocatedBytesForCurrentThread();
            ex.Complete();
            outBytes = writer.WrittenCount;
            tParse += Stopwatch.GetElapsedTime(s0, s1).TotalMilliseconds;
            tExec += Stopwatch.GetElapsedTime(s1, s2).TotalMilliseconds;
            tWrite += Stopwatch.GetElapsedTime(s2, s3).TotalMilliseconds;
            allocParse += a1 - a0;
            allocExec += a2 - a1;
            allocWrite += a3 - a2;
        }
        Console.WriteLine($"[2] UTF-8 JSON Telemetry ETL (in={utf8.Length / 1024.0:F0} KB, out={outBytes / 1024.0:F0} KB):");
        Console.WriteLine($"    ParseJson:  {tParse / runs,7:F2} ms ({allocParse / runs / 1024.0,7:F1} KB) | JS Exec: {tExec / runs,7:F2} ms ({allocExec / runs / 1024.0,7:F1} KB) | WriteJson:{tWrite / runs,7:F2} ms ({allocWrite / runs / 1024.0,7:F1} KB) | TOTAL: {(tParse + tExec + tWrite) / runs,7:F2} ms");
    }

    private static void BenchNumericSeries(double[] values, int[] buckets, int bucketCount, bool useJit)
    {
        var script = JsCompiler.CompileScript(NumericTimeSeriesJs, new JsCompileOptions { SourceName = "series.js" });
        var opts = new JsEngineOptions
        {
            Limits = new JsLimits { MaxInstructions = 50_000_000, MaxTrackedBytes = 256L << 20, MaxOutputBytes = 128L << 20 }
        };
        if (useJit) opts = opts.WithJit();
        using var engine = new JsEngine(opts);
        engine.Evaluate(script);
        var fn = engine.GetFunction("analyzeSeries");
        var dblArrInfo = JsTypeInfo.Array(JsTypeInfo.Double);
        var intArrInfo = JsTypeInfo.Array(JsTypeInfo.Int32);

        for (int w = 0; w < 3; w++)
        {
            using var ex = engine.BeginExecution(new JsExecutionOptions { MaxInstructions = 50_000_000, MaxOutputBytes = 128L << 20 });
            var jv = ex.FromObject(values, dblArrInfo);
            var jb = ex.FromObject(buckets, intArrInfo);
            var jsOut = ex.Invoke(fn, jv, jb, JsValue.From(bucketCount));
            ex.Complete();
        }

        const int runs = 10;
        double tIn = 0, tExec = 0;
        long allocIn = 0, allocExec = 0;
        for (int r = 0; r < runs; r++)
        {
            using var ex = engine.BeginExecution(new JsExecutionOptions { MaxInstructions = 50_000_000, MaxOutputBytes = 128L << 20 });
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long s0 = Stopwatch.GetTimestamp();
            var jv = ex.FromObject(values, dblArrInfo);
            var jb = ex.FromObject(buckets, intArrInfo);
            long s1 = Stopwatch.GetTimestamp();
            long a1 = GC.GetAllocatedBytesForCurrentThread();
            var jsOut = ex.Invoke(fn, jv, jb, JsValue.From(bucketCount));
            long s2 = Stopwatch.GetTimestamp();
            long a2 = GC.GetAllocatedBytesForCurrentThread();
            ex.Complete();
            tIn += Stopwatch.GetElapsedTime(s0, s1).TotalMilliseconds;
            tExec += Stopwatch.GetElapsedTime(s1, s2).TotalMilliseconds;
            allocIn += a1 - a0;
            allocExec += a2 - a1;
        }
        Console.WriteLine($"[3a] Numeric Time-Series (100K f64 + 100K i32 via JsArray):");
        Console.WriteLine($"    MarshalIn:  {tIn / runs,7:F2} ms ({allocIn / runs / 1024.0,7:F1} KB) | JS Exec: {tExec / runs,7:F2} ms ({allocExec / runs / 1024.0,7:F1} KB) | TOTAL: {(tIn + tExec) / runs,7:F2} ms");
    }

    private static void BenchNumericSeriesTypedArray(double[] values, int[] buckets, int bucketCount, bool useJit)
    {
        var script = JsCompiler.CompileScript(NumericTimeSeriesJs, new JsCompileOptions { SourceName = "series-ta.js" });
        var opts = new JsEngineOptions
        {
            Limits = new JsLimits { MaxInstructions = 50_000_000, MaxTrackedBytes = 256L << 20, MaxOutputBytes = 128L << 20 }
        };
        if (useJit) opts = opts.WithJit();
        using var engine = new JsEngine(opts);
        engine.Evaluate(script);
        var fn = engine.GetFunction("analyzeSeries");
        var emaOut = new double[values.Length];

        var extractScript = JsCompiler.CompileScript("""
            function analyzeSeriesReturnEma(values, buckets, bucketCount) {
              return analyzeSeries(values, buckets, bucketCount).ema;
            }
            """, new JsCompileOptions { SourceName = "series-ta-extract.js" });
        engine.Evaluate(extractScript);
        var fnEma = engine.GetFunction("analyzeSeriesReturnEma");
        for (int w = 0; w < 3; w++)
        {
            using var ex = engine.BeginExecution(new JsExecutionOptions { MaxInstructions = 50_000_000, MaxOutputBytes = 128L << 20 });
            var jv = ex.FromFloat64Array(values);
            var jb = ex.FromInt32Array(buckets);
            var jsEma = ex.Invoke(fnEma, jv, jb, JsValue.From(bucketCount));
            int copied = ex.CopyFloat64Array(jsEma, emaOut);
            ex.Complete();
            if (copied != values.Length) throw new Exception("EMA length mismatch");
        }

        const int runs = 10;
        double tIn = 0, tExec = 0, tOut = 0;
        long allocIn = 0, allocExec = 0, allocOut = 0;
        for (int r = 0; r < runs; r++)
        {
            using var ex = engine.BeginExecution(new JsExecutionOptions { MaxInstructions = 50_000_000, MaxOutputBytes = 128L << 20 });
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long s0 = Stopwatch.GetTimestamp();
            var jv = ex.FromFloat64Array(values);
            var jb = ex.FromInt32Array(buckets);
            long s1 = Stopwatch.GetTimestamp();
            long a1 = GC.GetAllocatedBytesForCurrentThread();
            var jsEma = ex.Invoke(fnEma, jv, jb, JsValue.From(bucketCount));
            long s2 = Stopwatch.GetTimestamp();
            long a2 = GC.GetAllocatedBytesForCurrentThread();
            ex.CopyFloat64Array(jsEma, emaOut);
            long s3 = Stopwatch.GetTimestamp();
            long a3 = GC.GetAllocatedBytesForCurrentThread();
            ex.Complete();
            tIn += Stopwatch.GetElapsedTime(s0, s1).TotalMilliseconds;
            tExec += Stopwatch.GetElapsedTime(s1, s2).TotalMilliseconds;
            tOut += Stopwatch.GetElapsedTime(s2, s3).TotalMilliseconds;
            allocIn += a1 - a0;
            allocExec += a2 - a1;
            allocOut += a3 - a2;
        }
        Console.WriteLine($"[3b] Numeric Time-Series (100K f64 + 100K i32 in, 100K f64 out via Bulk TypedArray):");
        Console.WriteLine($"    MarshalIn:  {tIn / runs,7:F2} ms ({allocIn / runs / 1024.0,7:F1} KB) | JS Exec: {tExec / runs,7:F2} ms ({allocExec / runs / 1024.0,7:F1} KB) | CopyOut: {tOut / runs,7:F2} ms ({allocOut / runs / 1024.0,5:F1} KB) | TOTAL: {(tIn + tExec + tOut) / runs,7:F2} ms");
    }

    private static BizOrderBatch BuildOrderBatch(int orderCount, int linesPerOrder)
    {
        string[] regions = ["US", "EU", "APAC", "LATAM"];
        string[] tiers = ["bronze", "silver", "gold", "platinum"];
        string[] cats = ["electronics", "luxury", "digital", "apparel", "grocery"];
#if NET11_0_OR_GREATER
        List<BizOrder> orders = [with(capacity: orderCount)];
#else
        var orders = new List<BizOrder>(orderCount);
#endif
        for (int i = 0; i < orderCount; i++)
        {
#if NET11_0_OR_GREATER
            List<BizOrderLine> lines = [with(capacity: linesPerOrder)];
#else
            var lines = new List<BizOrderLine>(linesPerOrder);
#endif
            for (int j = 0; j < linesPerOrder; j++)
            {
                int k = i * linesPerOrder + j;
                lines.Add(new BizOrderLine(
                    Sku: $"SKU-{(k % 500):D4}",
                    Category: cats[k % cats.Length],
                    Qty: (k % 6) + 1,
                    UnitPrice: 19.95 + (k % 120) * 7.25,
                    DiscountRate: (k % 5) * 0.04,
                    Taxable: (k & 3) != 0));
            }
            orders.Add(new BizOrder(
                OrderId: $"ORD-{i:D6}",
                MerchantId: $"M-{(i % 40):D3}",
                Region: regions[i % regions.Length],
                CustomerTier: tiers[i % tiers.Length],
                TimestampMs: 1766450000000L + i * 1000L,
                Lines: lines));
        }
        return new BizOrderBatch("BATCH-2026-12-23", orders);
    }

    private static byte[] BuildTelemetryUtf8(int eventCount)
    {
        string[] services = ["api-gateway", "checkout", "inventory", "payments", "search", "auth", "pricing", "shipping"];
        string[] regions = ["us-east-1", "us-west-2", "eu-central-1", "ap-northeast-1"];
        var sb = new StringBuilder(eventCount * 220);
        sb.Append("{\"batchId\":\"TEL-2026-12-23\",\"events\":[");
        for (int i = 0; i < eventCount; i++)
        {
            if (i > 0) sb.Append(',');
            int status = (i % 47 == 0) ? 503 : (i % 19 == 0) ? 429 : 200;
            double lat = 12.5 + (i % 100) * 3.8 + (status >= 500 ? 350.0 : 0.0);
            sb.Append("{\"id\":\"ev-").Append(i)
              .Append("\",\"service\":\"").Append(services[i % services.Length])
              .Append("\",\"status\":").Append(status)
              .Append(",\"ts\":").Append(1766450000000L + i * 50L)
              .Append(",\"tags\":{\"region\":\"").Append(regions[i % regions.Length])
              .Append("\",\"env\":\"prod\",\"host\":\"node-").Append(i % 32)
              .Append("\"},\"metrics\":{\"latencyMs\":").Append(lat.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"bytesOut\":").Append(1024 + (i % 64) * 512)
              .Append(",\"cpuPct\":").Append((15.0 + (i % 70)).ToString("F1", System.Globalization.CultureInfo.InvariantCulture))
              .Append("}}");
        }
        sb.Append("]}");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static (double[] Values, int[] Buckets, int BucketCount) BuildSeriesData(int count, int buckets)
    {
        var values = new double[count];
        var b = new int[count];
        for (int i = 0; i < count; i++)
        {
            values[i] = 100.0 + Math.Sin(i * 0.017) * 18.0 + ((i % 997 == 0) ? 85.0 : (i % 13) * 0.4);
            b[i] = i % buckets;
        }
        return (values, b, buckets);
    }
}
