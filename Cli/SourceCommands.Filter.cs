using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Cli;

internal static partial class SourceCommands
{
    private sealed record FilterSpec(SampleMatchMode Match = SampleMatchMode.Intersection, string[]? SBins = null,
        SampleLocation[]? Locations = null, RangeSpec[]? Ranges = null);

    private sealed record RangeSpec(string Test, double? Minimum, double? Maximum, bool Outside = false,
        DeviationSpec? Deviation = null);

    private sealed record DeviationSpec(SampleCalculation Calculation, SampleBaseline Baseline, double? Negative,
        double? Positive, double? Reference, int? GoldenRun);

    private static CsvParseResult ApplyFilter(CommandOptions options, CsvParseResult data, RetestMode mode, AnalyzerConfig config)
    {
        if (options.One("filter") == null) return data;
        var filter = options.ReadJson<FilterSpec>("filter");
        if (filter.SBins?.Any(string.IsNullOrWhiteSpace) == true ||
            filter.Locations?.Any(location => string.IsNullOrWhiteSpace(location.Lot) ||
                location.Wafer != null && string.IsNullOrWhiteSpace(location.Wafer)) == true)
            throw new CommandUsageException("筛选的 SBIN、批次和已填写的晶圆不能为空。");

        var rules = new List<SampleRange>();
        foreach (var range in filter.Ranges ?? [])
        {
            if (range == null || string.IsNullOrWhiteSpace(range.Test))
                throw new CommandUsageException("每个测项范围必须填写 test。");
            var items = data.Items.Where(item => MatchesTest(item, range.Test)).Take(2).ToArray();
            if (items.Length != 1)
                throw new InvalidDataException(items.Length == 0 ? $"找不到测项：{range.Test}" :
                    $"范围筛选的测项不唯一：{range.Test}。请使用唯一编号或完整名称。");
            SampleDeviation? deviation = null;
            if (range.Deviation is { } spec)
            {
                if (range.Minimum.HasValue || range.Maximum.HasValue)
                    throw new CommandUsageException("同一个测项范围只能填写边界或 deviation。");
                double? reference = spec.Reference;
                if (spec.GoldenRun is int run)
                {
                    if (spec.Baseline != SampleBaseline.Golden || reference.HasValue || run < 1 || run > data.Records.Count)
                        throw new CommandUsageException("goldenRun 须搭配 golden 基准，填写有效的原始记录序号，且不同时填写 reference。");
                    reference = SampleFilterService.ReadValue(data.Records[run - 1], items[0].Id)
                        ?? throw new InvalidDataException($"Golden 记录 {run} 没有测项 {range.Test} 的有效值。");
                }
                deviation = new SampleDeviation(spec.Calculation, spec.Baseline, spec.Negative, spec.Positive, reference);
            }
            rules.Add(new SampleRange(items[0].Id, range.Minimum, range.Maximum) { Outside = range.Outside, Deviation = deviation });
        }
        return SampleFilterService.Apply(data, rules, mode, filter.Match, config,
            filter.SBins?.Select(bin => bin.Trim()).ToArray(),
            filter.Locations?.Select(location => new SampleLocation(location.Lot.Trim(), location.Wafer?.Trim())).ToArray());
    }
}
