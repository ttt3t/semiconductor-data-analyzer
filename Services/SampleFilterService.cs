using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

// Bounds are stored in source units, so changing display prefixes never changes membership.
public sealed record SampleRange(string ItemId, double? Minimum, double? Maximum)
{
    public bool Outside { get; init; }
    public SampleDeviation? Deviation { get; init; }
}
public enum SampleMatchMode { Intersection, Union }
public enum SampleCalculation { Bounds, Relative, Absolute, StandardDeviation }
public enum SampleBaseline { Custom, Mean, Median, SpecCenter, Golden, WaferMean }
public sealed record SampleDeviation(SampleCalculation Calculation, SampleBaseline Baseline,
    double? Negative, double? Positive, double? Reference = null, string? GoldenLabel = null);
public readonly record struct SampleLocation(string Lot, string? Wafer = null)
{
    internal static SampleLocation FromRecord(CsvRecord record) => new(record.Lot.Trim(), record.WaferId);
}

public static partial class SampleFilterService
{
    public static CsvParseResult Apply(CsvParseResult data, IReadOnlyList<SampleRange> rules, RetestMode mode,
        SampleMatchMode match = SampleMatchMode.Intersection, AnalyzerConfig? config = null, IReadOnlyList<string>? sBins = null,
        IReadOnlyList<SampleLocation>? locations = null)
    {
        if (rules.Count == 0 && sBins is not { Count: > 0 } && locations is not { Count: > 0 }) return data;
        AnalysisOperation.CheckCancellation();
        var matchesRange = rules.Count > 0 ? RangeMatcher(data, rules, mode, match, config) : null;
        var allowedLocations = locations?.ToHashSet();
        var allowedBins = sBins?.Select(BinStatisticsService.NormalizeBin).ToHashSet(StringComparer.Ordinal);
        var byRawBin = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool MatchesBin(string bin)
        {
            if (allowedBins is not { Count: > 0 }) return true;
            if (!byRawBin.TryGetValue(bin, out bool keep))
                byRawBin[bin] = keep = allowedBins.Contains(BinStatisticsService.NormalizeBin(bin));
            return keep;
        }
        bool MatchesLocation(CsvRecord record)
        {
            if (allowedLocations is not { Count: > 0 }) return true;
            var location = SampleLocation.FromRecord(record);
            return allowedLocations.Contains(location) || allowedLocations.Contains(new(location.Lot));
        }
        var records = new List<CsvRecord>();
        for (int row = 0; row < data.Records.Count; row++)
        {
            AnalysisOperation.CheckCancellation();
            var record = data.Records[row];
            if (MatchesBin(record.SBin) && MatchesLocation(record) && (matchesRange == null || matchesRange(row)))
                records.Add(record);
        }
        AnalysisOperation.CheckCancellation();
        if (records.Count == data.Records.Count) return data;
        var result = data.Temperatures?.Filter(records) ?? DatasetService.CreateView(data, records);
        result.SourceDescription = data.SourceDescription;
        return result;
    }

    private static Func<int, bool> RangeMatcher(CsvParseResult data, IReadOnlyList<SampleRange> rules,
        RetestMode mode, SampleMatchMode match, AnalyzerConfig? config)
    {
        var selected = data.Temperatures != null ? data.Records : DatasetService.SelectRetestRecords(data.Records, mode, config);
        var items = data.Items.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var resolved = rules.Select(rule => Resolve(items.GetValueOrDefault(rule.ItemId), rule, selected)).ToArray();
        bool union = match == SampleMatchMode.Union;
        if (mode == RetestMode.All && data.Temperatures == null)
        {
            var columns = rules.Select(rule => items[rule.ItemId].Values)
                .Select(column => column.SharesRows(data.Records) ? column : null).ToArray();
            return row =>
            {
                var record = data.Records[row];
                for (int i = 0; i < rules.Count; i++)
                {
                    double value = columns[i]?.GetSourceRowValue(row) ?? ReadValue(record, rules[i].ItemId) ?? double.NaN;
                    bool included = double.IsFinite(value) && resolved[i].ForRecord(record) is { } range &&
                        range.Matches(value, rules[i].Outside);
                    if (included == union) return union;
                }
                return !union;
            };
        }
        // Partial retests and cross-temperature steps can carry conditions in different records of one chip.
        var matches = new Dictionary<DatasetService.ChipIdentity, bool[]>();
        foreach (var record in selected)
        {
            AnalysisOperation.CheckCancellation();
            var key = DatasetService.ChipKey(record);
            if (!matches.TryGetValue(key, out var flags)) matches[key] = flags = new bool[rules.Count];
            // OnlyRetests may retain several readings per item. A later miss cannot undo a hit.
            for (int i = 0; i < rules.Count; i++)
                if (!flags[i] && ReadValue(record, rules[i].ItemId) is double value &&
                    resolved[i].ForRecord(record) is { } interval && interval.Matches(value, rules[i].Outside))
                    flags[i] = true;
        }
        return row => matches.TryGetValue(DatasetService.ChipKey(data.Records[row]), out var flags) &&
            (union ? flags.Contains(true) : !flags.Contains(false));
    }
}
