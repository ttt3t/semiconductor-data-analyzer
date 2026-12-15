using System.Globalization;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

/// <summary>
/// Shared parser sink for product statistics. Keep identities and selected UUID
/// text only; do not build numeric columns or a full raw-measurement snapshot.
/// </summary>
internal sealed class YieldReadProjection
{
    private readonly List<TestItemData> _items;
    private readonly int[] _columns;

    private readonly Action<CsvRecord>? _emit;
    private readonly RetestIdentityService.Reader? _reader;
    private readonly AnalyzerConfig _config;

    internal YieldReadProjection(List<TestItemData> items, AnalyzerConfig config, Action<CsvRecord>? emit = null)
    {
        _emit = emit;
        _config = config;
        _items = items;
        if (config.TestMode != TestAnalysisMode.FT || config.UuidTestNumbers.Count == 0) { _columns = Array.Empty<int>(); return; }
        // Apply exactly the analyzer's ambiguous/missing UUID definition rules.
        _reader = new RetestIdentityService.Reader(items, config);
        var numbers = RetestIdentityService.ParseTestNumbers(string.Join(",", config.UuidTestNumbers))
            .ToHashSet(StringComparer.Ordinal);
        _columns = Enumerable.Range(0, items.Count).Where(i =>
            ulong.TryParse(items[i].BaseTestNumber, out ulong number) &&
            numbers.Contains(number.ToString(CultureInfo.InvariantCulture))).ToArray();
    }

    internal void Capture(CsvRecord record, IReadOnlyList<string?> values)
    {
        record.HasNonblankMeasurements = false;
        for (int i = 0; i < values.Count; i++)
            if (!string.IsNullOrWhiteSpace(values[i])) { record.HasNonblankMeasurements = true; break; }
        foreach (int column in _columns)
            if (values[column] is { } value) record.Measurements.Add(_items[column].Id, value);
        if (_emit != null) Emit(record);
    }

    internal bool Streaming => _emit != null;

    internal void Emit(CsvRecord record)
    {
        // Management uses original SN. Run's display-only renumbering would require retaining every row.
        RetestIdentityService.SetMode(record, _config, _reader);
        _emit!(record);
    }

    internal void CaptureStdf(CsvRecord record, byte[] states, float[] numbers, Dictionary<int, string>? invalid)
    {
        record.HasNonblankMeasurements = states.Any(state =>
            state is RawMeasurementStore.StateNumeric or RawMeasurementStore.StateNotApplicable or RawMeasurementStore.StateText);
        foreach (int column in _columns)
        {
            if (states[column] == RawMeasurementStore.StateAbsent) continue;
            string value = states[column] switch
            {
                RawMeasurementStore.StateNumeric => ((double)numbers[column]).ToString("R", CultureInfo.InvariantCulture),
                RawMeasurementStore.StateNotApplicable => StdfParser.NotApplicableValue,
                RawMeasurementStore.StateText => invalid![column],
                _ => ""
            };
            record.Measurements.Add(_items[column].Id, value);
        }
    }

    internal CsvParseResult Complete(List<CsvRecord> records) =>
        new() { Items = _items, Records = records, IsYieldProjection = true };

    internal static CsvParseResult PrepareIdentity(CsvParseResult data, AnalyzerConfig config)
    {
        var reader = RetestIdentityService.CreateReader(data.Items, config);
        foreach (var record in data.Records)
        {
            AnalysisOperation.CheckCancellation();
            RetestIdentityService.SetMode(record, config, reader);
            if (reader != null && record.RetestUuid == "") data.MissingUuidCount++;
        }
        return data;
    }
}
