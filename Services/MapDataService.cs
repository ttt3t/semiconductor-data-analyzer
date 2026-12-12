using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public static class MapDataService
{
    public static List<WaferMapPage> PfPages(CsvParseResult data, TestItemData item, string? site, AnalyzerConfig? config = null)
    {
        if (config?.PreferGoodRetest == true)
        {
            data = DatasetService.SelectRetests(data, RetestMode.Last, config);
            item = data.Items.Single(i => i.Id == item.Id);
        }
        bool IncludeSite(string value) => site == null || (string.IsNullOrWhiteSpace(value) ? "(空)" : value) == site;
        // Pool all wafer measurements once. A wafer switch must not change the meaning of a color.
        // Retain the PF map's existing valid-measurement and Site population.
        var scale = HeatmapScale.Create(item.Values.Where(v => IncludeSite(v.Site)).Select(v => v.Value * item.DisplayFactor));
        return data.Records.GroupBy(r => (Lot: r.Lot.Trim(), r.WaferId)).Select(group =>
        {
            string wafer = group.Key.WaferId;
            var latest = new Dictionary<(int X, int Y), CsvRecord>();
            foreach (var record in group)
                if (IncludeSite(record.Site) && record.X.HasValue && record.Y.HasValue &&
                    record.Measurements.ContainsKey(item.Id)) latest[(record.X.Value, record.Y.Value)] = record;
            var dies = latest.Values.Select(r =>
            {
                AnalysisOperation.CheckCancellation();
                string raw = r.Measurements[item.Id];
                bool valid = DatasetService.TryValue(raw, out double value);
                string category = !valid ? "Eorr" :
                    (item.LowLimit.HasValue && value < item.LowLimit || item.HighLimit.HasValue && value > item.HighLimit) ? "FAIL" : "PASS";
                return new WaferDie
                {
                    WaferId = wafer, Lot = group.Key.Lot, X = r.X!.Value, Y = r.Y!.Value, Site = r.Site, SerialNumber = r.SerialNumber,
                    SBin = r.SBin, HBin = r.HBin, Result = r.Result, Unit = item.ShownUnit,
                    Value = valid ? value * item.DisplayFactor : null, RawValue = MeasurementDisplay.ExportText(item, raw), Category = category, Color = WaferMapWindow.ColorForCategory(category)
                };
            }).ToList();
            return new WaferMapPage(wafer, dies, scale, item.ShownUnit, true,
                dies.Count(d => d.Category == "PASS"), "当前测项 Pass / 有坐标且含该测项的芯片（含无效测量）", Lot: group.Key.Lot);
        }).ToList();
    }

    public static List<WaferMapPage> BinPages(CsvParseResult data, bool soft, AnalyzerConfig? config = null)
    {
        config ??= new AnalyzerConfig();
        var colors = BinPalette.ForBins(data.Records, soft, config);
        if (config.PreferGoodRetest) data = DatasetService.SelectRetests(data, RetestMode.Last, config);
        var classifier = new HBinClassifier(config);
        var sbins = soft ? HBinClassifier.ForSBin(config) : null;
        string basis = !soft ? "HBIN" : sbins == null ? "SBIN（沿用同记录的 HBIN 判定）" : "SBIN";
        var byWafer = data.DeviceProjection.Where(d => d.X.HasValue && d.Y.HasValue)
            .ToLookup(d => (Lot: d.Lot.Trim(), d.WaferId));
        return data.Records.Select(r => (Lot: r.Lot.Trim(), r.WaferId)).Distinct().Select(key =>
        {
            var dies = byWafer[key].Select(d =>
            {
                string category = BinPalette.Key(soft ? d.SBin : d.HBin);
                return new WaferDie
                {
                    WaferId = key.WaferId, Lot = key.Lot, X = d.X!.Value, Y = d.Y!.Value, Site = d.Site, SerialNumber = d.SerialNumber,
                    SBin = d.SBin, HBin = d.HBin, Result = d.Result,
                    Category = category, Color = colors[category]
                };
            }).ToList();
            return new WaferMapPage(key.WaferId, dies, PassCount: dies.Count(d => (soft
                    ? classifier.ClassifySBin(d.HBin, d.SBin, sbins) : classifier.Classify(d.HBin)) == OriginalDisposition.Pass),
                YieldBasis: $"配置的 {basis} Pass / 图中有坐标芯片；不含无坐标记录", Lot: key.Lot);
        }).ToList();
    }
}
