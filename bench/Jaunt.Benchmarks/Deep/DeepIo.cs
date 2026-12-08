using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jaunt.Benchmarks.Deep;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(DeepRun))]
internal partial class DeepJsonContext : JsonSerializerContext
{
}

public sealed class BaselineMetric
{
    public double? Value { get; set; }
    public string Direction { get; set; } = "lower";
    public bool Gate { get; set; }
    public long? N { get; set; }
    public string Status { get; set; } = "ok";
}

public sealed class BaselineFile
{
    public string Schema { get; set; } = "";
    public Dictionary<string, string> Environment { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Protocol { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, BaselineMetric> Metrics { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>Reads/writes <c>results.json</c> and baseline files without reflection.</summary>
public static class DeepIo
{
    public static void WriteResults(DeepRun run, string path)
    {
        EnsureParent(path);
        string json = JsonSerializer.Serialize(run, DeepJsonContext.Default.DeepRun);
        File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static BaselineFile? ReadBaseline(string path, out string? error)
    {
        error = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
            JsonElement root = doc.RootElement;
            string schema = Str(root, "schema") ?? "";
            if (!string.Equals(schema, "jaunt-deep/1", StringComparison.Ordinal))
            {
                error = $"baseline schema is '{schema}', expected 'jaunt-deep/1'";
                return null;
            }

            var file = new BaselineFile
            {
                Schema = schema,
                Environment = ReadFingerprint(root, "environment"),
                Protocol = ReadFingerprint(root, "protocol"),
                Metrics = ReadMetrics(root),
            };
            return file;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }

    public static void SaveBaseline(string resultsPath, string target)
    {
        EnsureParent(target);
        if (string.Equals(Path.GetFullPath(resultsPath), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) return;
        File.Copy(resultsPath, target, overwrite: true);
    }

    public static void EnsureParent(string path)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    private static Dictionary<string, string> ReadFingerprint(JsonElement root, string name)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!root.TryGetProperty(name, out JsonElement element) || element.ValueKind != JsonValueKind.Object) return map;
        foreach (JsonProperty property in element.EnumerateObject())
        {
            map[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString() ?? "",
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Null => "",
                _ => property.Value.GetRawText(),
            };
        }
        return map;
    }

    private static Dictionary<string, BaselineMetric> ReadMetrics(JsonElement root)
    {
        var map = new Dictionary<string, BaselineMetric>(StringComparer.Ordinal);
        if (!root.TryGetProperty("metrics", out JsonElement metrics) || metrics.ValueKind != JsonValueKind.Object) return map;
        foreach (JsonProperty property in metrics.EnumerateObject())
        {
            JsonElement value = property.Value;
            var metric = new BaselineMetric
            {
                Direction = Str(value, "direction") ?? "lower",
                Gate = value.TryGetProperty("gate", out JsonElement gate) && gate.ValueKind == JsonValueKind.True,
                Status = Str(value, "status") ?? "ok",
            };
            if (value.TryGetProperty("value", out JsonElement v) && v.ValueKind == JsonValueKind.Number) metric.Value = v.GetDouble();
            if (value.TryGetProperty("n", out JsonElement n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out long nl)) metric.N = nl;
            map[property.Name] = metric;
        }
        return map;
    }

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
