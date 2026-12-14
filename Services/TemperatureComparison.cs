using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public sealed partial class CsvParseResult
{
    internal TemperatureComparison? Temperatures { get; init; }
    internal IReadOnlyList<CsvRecord> RunRecords => Temperatures == null ? Records : _deviceRows;
}

// Each part already contains one management winner per measured chip. Keep its
// columns and row order intact. Only Run navigation and range filters join chips.
internal sealed class TemperatureComparison(CsvParseResult[] parts)
{
    internal CsvParseResult[] Parts { get; } = parts;
    private readonly Dictionary<DatasetService.ChipIdentity, CsvRecord?[]> _readings = new();

    internal CsvRecord?[] Readings(CsvRecord run) => _readings[DatasetService.ChipKey(run)];

    internal static CsvParseResult Combine(CsvParseResult[] parts)
    {
        var comparison = new TemperatureComparison(parts);
        var records = new List<CsvRecord>(parts.Sum(p => p.Records.Count));
        var chips = new List<CsvRecord>();
        for (int step = 0; step < parts.Length; step++)
        {
            foreach (var record in parts[step].Records)
            {
                AnalysisOperation.CheckCancellation();
                var key = DatasetService.ChipKey(record);
                if (!comparison._readings.TryGetValue(key, out var readings))
                {
                    comparison._readings.Add(key, readings = new CsvRecord?[parts.Length]);
                    chips.Add(record);
                }
                readings[step] = record;
                records.Add(record);
            }
        }
        // LINQ grouping preserves both first test appearance and product flow order.
        var items = parts.SelectMany(p => p.Items).GroupBy(item => (item.TestNumber, item.DisplayName))
            .SelectMany(group => group).ToList();
        return new CsvParseResult
        {
            Temperatures = comparison, Items = items, Records = records, DeviceRows = chips.ToArray(),
            SourceDescription = $"跨温合并 · {parts.Length} 个步骤",
            ImportWarning = StdfWarnings.Combine(parts.Select(p => p.ImportWarning).ToArray()),
            SerialNumberNotice = string.Join("\n", parts.Select(p => p.SerialNumberNotice).Where(n => n.Length > 0).Distinct()),
            ReassignedSerialNumberCount = parts.Sum(p => p.ReassignedSerialNumberCount)
        };
    }

    internal CsvParseResult Filter(List<CsvRecord> selected)
    {
        var keep = selected.ToHashSet();
        return Combine(Parts.Select(part =>
        {
            var rows = part.Records.Where(keep.Contains).ToList();
            return rows.Count == part.Records.Count ? part : DatasetService.CreateView(part, rows);
        }).ToArray());
    }
}
