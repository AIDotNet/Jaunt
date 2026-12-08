namespace Jaunt.Benchmarks.Deep;

/// <summary>Direction-aware baseline comparison. Environment/protocol mismatches make entries incomparable (strict mode fails).</summary>
public static class DeepGate
{
    public static (DeepComparison Comparison, List<string> StrictIssues) Compare(DeepOptions o, DeepRun run, BaselineFile baseline)
    {
        var strictIssues = new List<string>();
        List<string> environmentIssues = run.Environment.CompatibilityIssues(baseline.Environment);
        Dictionary<string, string> protocol = run.Protocol.ToFingerprint();
        var protocolIssues = new List<string>();
        foreach ((string key, string value) in protocol)
        {
            if (!baseline.Protocol.TryGetValue(key, out string? baselineValue) || baselineValue.Length == 0) continue;
            if (!string.Equals(baselineValue, value, StringComparison.Ordinal))
                protocolIssues.Add($"{key}: baseline '{baselineValue}' vs current '{value}'");
        }

        bool environmentMatch = environmentIssues.Count == 0;
        bool protocolMatch = protocolIssues.Count == 0;
        strictIssues.AddRange(environmentIssues.Select(x => "environment " + x));
        strictIssues.AddRange(protocolIssues.Select(x => "protocol " + x));

        var comparison = new DeepComparison
        {
            BaselinePath = o.BaselinePath,
            EnvironmentMatch = environmentMatch,
            ProtocolMatch = protocolMatch,
            GatePercent = o.GatePercent,
        };

        var currentGated = run.Metrics.Values.Where(m => m.Gate).ToList();
        var currentKeys = new HashSet<string>(run.Metrics.Keys, StringComparer.Ordinal);

        foreach (DeepMetric metric in currentGated)
        {
            var entry = new DeepComparisonEntry
            {
                Key = metric.Key,
                Current = metric.Value,
                Direction = metric.Direction,
                Gated = o.Gate,
            };

            if (!baseline.Metrics.TryGetValue(metric.Key, out BaselineMetric? baselineMetric))
            {
                entry.Comparable = false;
                entry.Pass = true;
                entry.Reason = "new gated metric (not in baseline)";
                if (o.StrictBaseline) strictIssues.Add($"gated metric '{metric.Key}' is missing from the baseline");
                comparison.Entries.Add(entry);
                continue;
            }

            entry.Baseline = baselineMetric.Value;
            if (entry.Current is null || baselineMetric.Value is null)
            {
                entry.Comparable = false;
                entry.Pass = true;
                entry.Reason = "metric has no numeric value in the current run or the baseline";
                comparison.Entries.Add(entry);
                continue;
            }

            double current = entry.Current.Value;
            double baseValue = baselineMetric.Value.Value;
            entry.DeltaPercent = baseValue == 0 ? null : (current - baseValue) / baseValue * 100.0;

            if (baseValue <= 0)
            {
                entry.Comparable = false;
                entry.Pass = true;
                entry.Reason = "baseline value is zero or negative";
                comparison.Entries.Add(entry);
                continue;
            }

            bool comparable = environmentMatch && protocolMatch;
            entry.Comparable = comparable;
            if (!comparable)
            {
                entry.Pass = true;
                entry.Reason = "environment/protocol mismatch; not gated";
                comparison.Entries.Add(entry);
                continue;
            }

            bool lowerIsBetter = string.Equals(metric.Direction, "lower", StringComparison.OrdinalIgnoreCase);
            bool pass = lowerIsBetter
                ? current <= baseValue * (1.0 + o.GatePercent / 100.0)
                : current >= baseValue * (1.0 - o.GatePercent / 100.0);
            entry.Pass = pass;
            entry.Reason = pass ? null : lowerIsBetter
                ? $"regression: {entry.DeltaPercent:F2}% (threshold {o.GatePercent:F1}%)"
                : $"regression: {entry.DeltaPercent:F2}% (threshold {o.GatePercent:F1}%)";
            comparison.Entries.Add(entry);
        }

        foreach ((string key, BaselineMetric baselineMetric) in baseline.Metrics)
        {
            if (!baselineMetric.Gate || currentKeys.Contains(key)) continue;
            comparison.Entries.Add(new DeepComparisonEntry
            {
                Key = key,
                Baseline = baselineMetric.Value,
                Direction = baselineMetric.Direction,
                Gated = o.Gate,
                Comparable = false,
                Pass = true,
                Reason = "gated metric missing from the current run",
            });
            if (o.StrictBaseline) strictIssues.Add($"gated metric '{key}' is present in the baseline but missing from this run");
        }

        comparison.Passed = comparison.Entries.All(e => !e.Gated || !e.Comparable || e.Pass);
        int incomparable = comparison.Entries.Count(e => !e.Comparable);
        if (!environmentMatch || !protocolMatch)
            comparison.Note = "environment or protocol differs from the baseline; gated entries were not enforced";
        else if (incomparable > 0)
            comparison.Note = $"{incomparable} gated entr{(incomparable == 1 ? "y was" : "ies were")} not comparable";
        comparison.Entries.Sort((a, b) =>
        {
            if (a.Gated != b.Gated) return a.Gated ? -1 : 1;
            if (a.Pass != b.Pass) return a.Pass ? 1 : -1;
            return string.CompareOrdinal(a.Key, b.Key);
        });

        return (comparison, strictIssues);
    }
}
