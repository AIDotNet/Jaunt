using System.Diagnostics;
using System.Text;
using Jaunt;
using Jaunt.Compiler;

namespace Jaunt.Benchmarks.Deep;

/// <summary>End-to-end compile scaling on deterministic, generated sources.</summary>
public static class DeepCompile
{
    public static void Run(DeepOptions o, DeepRun run)
    {
        var rows = new List<CompileRow>();
        foreach (int kb in o.CompileSizesKb)
        {
            try
            {
                rows.Add(MeasureSize(o, kb));
            }
            catch (Exception ex)
            {
                run.Errors.Add(new DeepError { Dimension = "compile", Case = kb + "KB", Message = ex.GetType().Name + ": " + ex.Message.Split('\n')[0] });
            }
        }

        run.Compile.Rows = rows;
        var fit = rows.Where(r => r.SourceBytes <= 256 * 1024 && r.MedianUs > 0).ToArray();
        if (fit.Length >= 2)
        {
            double[] xs = fit.Select(r => Math.Log(r.SourceBytes)).ToArray();
            double[] ys = fit.Select(r => Math.Log(r.MedianUs)).ToArray();
            (double slope, _, double r2) = DeepStats.LinearRegression(xs, ys);
            run.Compile.ScalingExponent = slope;
            run.Compile.R2 = r2;
            run.Compile.FitPoints = fit.Length;
        }
    }

    private static CompileRow MeasureSize(DeepOptions o, int kb)
    {
        int targetBytes = checked(kb * 1024);
        string source = Generate(targetBytes, out int units);
        long sourceBytes = Encoding.UTF8.GetByteCount(source);

        // Compile once before timing to load parser/codegen types, and verify every generated function survived.
        JsScript compiled = JsCompiler.CompileScript(source);
        int functionTemplates = CountTemplates(compiled.Template.Body);
        if (functionTemplates < units + 1)
            throw new InvalidOperationException($"generated {units + 1} functions but the template contains {functionTemplates}; size point would be misleading");

        int samples = kb >= 256 ? Math.Min(5, o.CompileSamples) : o.CompileSamples;
        int warmups = kb >= 1024 ? 1 : 3;
        for (int i = 0; i < warmups; i++) JsCompiler.CompileScript(source);

        var perUs = new double[samples];
        long alloc = 0;
        for (int i = 0; i < samples; i++)
        {
            DeepProtocol.FullGC();
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            JsCompiler.CompileScript(source);
            perUs[i] = sw.Elapsed.TotalMicroseconds;
            alloc += GC.GetAllocatedBytesForCurrentThread() - a0;
        }

        double[] sorted = (double[])perUs.Clone();
        Array.Sort(sorted);
        double median = sorted[samples / 2];
        double min = sorted[0];
        double allocPerCompile = alloc / (double)samples;

        return new CompileRow
        {
            TargetKb = kb,
            SourceBytes = sourceBytes,
            Samples = samples,
            MedianUs = median,
            MinUs = min,
            AllocBPerCompile = allocPerCompile,
            UsPerKb = median / (sourceBytes / 1024.0),
            MbPerSec = median == 0 ? double.NaN : sourceBytes / median,
        };
    }

    /// <summary>Builds valid ASCII JS of exactly <paramref name="targetBytes"/> bytes with unique shallow functions.</summary>
    private static string Generate(int targetBytes, out int units)
    {
        string main = "function main(){let t=0;t+=f0(1);return t;}\n";
        var sb = new StringBuilder(targetBytes + main.Length + 128);
        int i = 0;
        while (true)
        {
            string unit = $"function f{i}(x){{let s=x;for(let j=0;j<8;j++)s=(s*3+j+{i})%1000003;return s;}}\n";
            if (sb.Length + unit.Length + main.Length > targetBytes) break;
            sb.Append(unit);
            i++;
        }
        int remaining = targetBytes - sb.Length - main.Length;
        if (remaining >= 4)
            sb.Append("//").Append(' ', remaining - 3).Append('\n');
        else if (remaining > 0)
            sb.Append(' ', remaining);
        sb.Append(main);
        units = i;
        return sb.ToString();
    }

    private static int CountTemplates(FunctionTemplate template)
    {
        int count = 1;
        foreach (FunctionTemplate child in template.Functions) count += CountTemplates(child);
        return count;
    }
}
