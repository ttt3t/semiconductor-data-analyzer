using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using ClosedXML.Excel;
using SemiconductorCsvAnalyzer.Controls;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public sealed record XlsxReportOptions(IReadOnlyCollection<string> Wafers, RetestMode RetestMode,
    double? OutlierSigma, int HistogramMode, bool CombineSites, IReadOnlyCollection<string> FocusedItemIds,
    bool ShowBinNumbers = false, bool ShowSiteBorders = false, bool CombineWafers = true,
    ScatterOrder ScatterOrder = ScatterOrder.SerialNumber,
    ChartImageSize? HistogramSize = null, ChartImageSize? ScatterSize = null, bool ScatterUseLimitRange = false,
    bool HistogramShowBinCounts = false, bool HistogramAutoLogFrequency = true, bool HistogramShowPercentage = false,
    IReadOnlyList<ExportTestScope>? TestScopes = null)
{
    internal CsvParseResult? History { get; init; }
    public ChartColors Colors { get; init; } = ChartColors.Default;
}

public static class XlsxReportService
{
    private static readonly string[] SummaryHeaders = { "关注", "Test Num", "Test Item", "Site", "Wafer", "SBIN", "HBIN", "Unit",
        "LSL", "USL", "Count", "Fails", "Error", "Site σ", "Mean", "Max", "Min", "Median", "σ", "Robust Mean", "Robust Sigma", "Cpk", "InSpec%" };
    private static int SummaryLastColumn => SummaryHeaders.Length + 1;
    private static readonly XLColor Ink = XLColor.FromHtml("#20344A"), Header = XLColor.FromHtml("#315B82"),
        Stripe = XLColor.FromHtml("#F1F5F9"), Rule = XLColor.FromHtml("#CBD5E1");

    // A separate STA owns temporary WPF drawings. The main dispatcher keeps animating;
    // workbook/images and its rendering dispatcher are released when this export ends.
    public static Task SaveAsync(string path, CsvParseResult data, AnalyzerConfig config,
        XlsxReportOptions options, string sourceName, CancellationToken cancellationToken = default)
    {
        if (!cancellationToken.CanBeCanceled) cancellationToken = AnalysisOperation.Token;
        var token = cancellationToken;
        var lease = new DatasetLease((options.History ?? data).Records);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                using (lease)
                {
                    using var operation = new AnalysisOperation(token);
                    token.ThrowIfCancellationRequested();
                    Save(path, data, config, options, sourceName);
                }
                completion.SetResult();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { completion.SetCanceled(token); }
            catch (Exception ex) { completion.SetException(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true, Name = "XLSX report export" };
        worker.SetApartmentState(ApartmentState.STA);
        try { worker.Start(); }
        catch { lease.Dispose(); throw; }
        return completion.Task;
    }

    private sealed class ExportProgress
    {
        public string Stage { get; private set; } = "准备报告";
        public string Item { get; private set; } = "";
        public void At(string stage, TestItemData? item = null, int index = -1)
        {
            Stage = stage;
            Item = item == null ? "" : $"第 {index + 1} 项 | Test Num={item.TestNumber} | {item.DisplayName} | ID={item.Id}";
        }
    }

    public static void Save(string path, CsvParseResult data, AnalyzerConfig config,
        XlsxReportOptions options, string sourceName)
    {
        var progress = new ExportProgress();
        try { SaveCore(path, data, config, options, sourceName, progress); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Preserve the original exception and stack. The UI writes these diagnostics only on failure.
            ex.Data["ReportStage"] = progress.Stage;
            ex.Data["ReportItem"] = progress.Item;
            ex.Data["ReportContext"] = $"记录={data.Records.Count}; 测项={data.Items.Count}; 晶圆={options.Wafers.Count}; " +
                $"关注={options.FocusedItemIds.Count}; 直方图={HistogramName(options.HistogramMode)}({options.HistogramMode}); 分箱={config.HistogramBinCount(options.HistogramMode)}; 散点={options.ScatterOrder}; " +
                $"复测={options.RetestMode}; 合并Site={options.CombineSites}; 合并Wafer={options.CombineWafers}; " +
                $"离群阈值={options.OutlierSigma?.ToString(CultureInfo.InvariantCulture) ?? "关闭"}; " +
                $"直方图尺寸={options.HistogramSize}; 散点图尺寸={options.ScatterSize}";
            throw;
        }
    }

    private static void SaveCore(string path, CsvParseResult data, AnalyzerConfig config,
        XlsxReportOptions options, string sourceName, ExportProgress progress)
    {
        AnalysisOperation.CheckCancellation();
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("报告绘图需要 STA 线程，请调用 SaveAsync。");
        if (data.Records.Count == 0) throw new InvalidDataException("没有可导出的测试记录。");
        if (options.HistogramMode is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(options.HistogramMode));
        if (!Enum.IsDefined(options.ScatterOrder)) throw new ArgumentOutOfRangeException(nameof(options.ScatterOrder));
        var histogramSize = options.HistogramSize ?? new ChartImageSize(1440, 400);
        var scatterSize = options.ScatterSize ?? new ChartImageSize(1440, 400);
        histogramSize.Validate(); scatterSize.Validate();
        // Default worksheet rows are 18 pt = 24 logical pixels. Reserve the full image height plus a gap.
        int histogramRows = (int)Math.Ceiling(histogramSize.Height / 24) + 1;
        int scatterRows = (int)Math.Ceiling(scatterSize.Height / 24) + 1;
        int focusRows = 3 + histogramRows + scatterRows + 2;
        if (7L + options.FocusedItemIds.Distinct().Count() * (long)focusRows > 1_048_576)
            throw new InvalidDataException("关注图表高度超过 Excel 工作表上限，请减少关注测项或缩小图表。");
        if (options.OutlierSigma is double n && (!double.IsFinite(n) || n <= 0))
            throw new ArgumentOutOfRangeException(nameof(options.OutlierSigma));
        progress.At("筛选晶圆与复测记录");
        var records = IntegratedCsvService.SelectRecords(data, options.Wafers, options.RetestMode, config, options.History);
        progress.At("计算导出离群范围");
        var bounds = options.OutlierSigma.HasValue
            ? IntegratedCsvService.CalculateOutlierBounds(data.Items, records, options.OutlierSigma.Value) : null;
        var rowsById = records.Select((record, index) => (record.Id, index)).ToDictionary(p => p.Id, p => p.index);
        var sites = data.Records.Where(r => options.Wafers.Contains(r.WaferId) && r.Measurements.Count > 0)
            .Select(r => r.SiteKey).Distinct()
            .OrderBy(NumericText.SortKey).ThenBy(s => s, StringComparer.Ordinal).ToArray();
        if (sites.Length == 0) sites = [CsvRecord.EmptySite];
        var wafers = data.Wafers.Where(options.Wafers.Contains).ToArray();
        var focused = options.FocusedItemIds.ToHashSet(StringComparer.Ordinal);
        bool splitSites = !options.CombineSites && options.TestScopes?.Any(scope => scope.Site != null) == true;
        bool splitWafers = !options.CombineWafers && options.TestScopes?.Any(scope => scope.Wafer != null) == true;
        var allowedSummaries = options.TestScopes?
            .Where(scope => scope.Wafer == null || options.Wafers.Contains(scope.Wafer))
            .Select(scope => new ExportTestScope(scope.ItemId, splitSites ? scope.Site : null, splitWafers ? scope.Wafer : null))
            .ToHashSet();
        if (allowedSummaries == null && (long)data.Items.Count * (options.CombineSites ? 1 : sites.Length) *
            (options.CombineWafers ? 1 : wafers.Length) > 1_048_568)
            throw new InvalidDataException("统计行数超过 Excel 单个工作表上限，请减少所选晶圆或合并 Site / Wafer。");
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".xlsx";
        try
        {
            using (var workbook = new XLWorkbook())
            {
                workbook.Style.Font.FontName = "Microsoft YaHei";
                workbook.Style.Font.FontSize = 10;
                workbook.Style.Font.FontColor = Ink;
                progress.At("创建报告工作表");
                var summaries = Sheet(workbook, "Testitem Yield", "测试项统计", sourceName, Context(options, config));
                var sbins = Sheet(workbook, "SBIN Map", "SBIN 分布与分类", sourceName, BinContext(options, config));
                var hbins = Sheet(workbook, "HBIN Map", "HBIN 分布与统计", sourceName, BinContext(options, config));
                var favorites = Sheet(workbook, "关注测项", "关注测试项", sourceName,
                    Context(options, config) + "；关注图表合并 Site 和 Wafer；直方图：" + HistogramName(options.HistogramMode) +
                    $"（{config.HistogramBinCount(options.HistogramMode)} 箱）" +
                    "；散点排序：" + (options.ScatterOrder switch { ScatterOrder.Site => "Site → SN", ScatterOrder.Wafer => "晶圆 → SN",
                        ScatterOrder.ValueDescending => "值降序", _ => "SN" }) +
                    (options.ScatterUseLimitRange ? "；Zoom limit" : "；Zoom all"));
                SummaryColumns(summaries); SummaryColumns(favorites);
                WriteHeader(summaries, 7, 2, SummaryHeaders);
                int summaryRow = 8, focusRow = 7;
                for (int i = 0; i < data.Items.Count; i++)
                {
                    AnalysisOperation.CheckCancellation();
                    // Build just this item's selected column, not an extra copy of the full dataset.
                    progress.At("读取测项数据", data.Items[i], i);
                    var item = SelectItem(data.Items[i], records, rowsById, bounds?[i]);
                    progress.At("计算测项统计", item, i);
                    foreach (var summary in SummaryService.Build(new[] { item }, sites, wafers,
                        options.CombineSites, options.CombineWafers, config))
                    {
                        if (allowedSummaries != null && !allowedSummaries.Contains(new ExportTestScope(item.Id,
                            splitSites ? summary.Site : null, splitWafers ? summary.Wafer : null))) continue;
                        if (summaryRow > 1_048_576)
                            throw new InvalidDataException("统计行数超过 Excel 单个工作表上限，请减少所选晶圆或合并 Site / Wafer。");
                        WriteSummary(summaries, summaryRow++, summary, focused.Contains(item.Id));
                    }
                    if (!focused.Contains(item.Id)) continue;
                    progress.At("计算关注项统计", item, i);
                    var combined = SummaryService.Build(new[] { item }, sites, true, config)[0];
                    WriteHeader(favorites, focusRow, 2, SummaryHeaders);
                    WriteSummary(favorites, focusRow + 1, combined, true);
                    progress.At("计算关注项直方图与散点", item, i);
                    var detail = DetailCalculator.Calculate(new(item, null, options.HistogramMode, config.HistogramBinCount(options.HistogramMode),
                        config.IncludeOutOfLimitData, config.ShowLowLimit, config.ShowHighLimit, config.ShowMean, config.ShowThreeSigma,
                        ScatterOrder: options.ScatterOrder, WaferOrder: wafers), AnalysisOperation.Token);
                    progress.At("绘制关注项直方图", item, i);
                    var histogram = new HistogramControl { Colors = options.Colors, Title = item.DisplayName, ShowBinCounts = options.HistogramShowBinCounts,
                        AutoLogFrequency = options.HistogramAutoLogFrequency, ShowPercentage = options.HistogramShowPercentage,
                        ShowCumulativePercentage = config.ShowCumulativePercentage };
                    histogram.Apply(detail.Bins, item.DisplayLowLimit, item.DisplayHighLimit, detail.Mean, detail.Sigma,
                        config.ShowLowLimit, config.ShowHighLimit, config.ShowMean, config.ShowThreeSigma, item.ShownUnit,
                        item.StdfLowLimitDisplay == null ? null : combined.LslText,
                        item.StdfHighLimitDisplay == null ? null : combined.UslText, view: detail.HistogramView);
                    Plot(favorites, focusRow + 3, 2, histogram, "Histogram_" + i, histogramSize);
                    progress.At("绘制关注项散点图", item, i);
                    var scatter = new ScatterPlotControl { Colors = options.Colors, Title = item.DisplayName, UseLimitRange = options.ScatterUseLimitRange,
                        ShowConnections = config.ScatterShowConnections };
                    scatter.SetSeries(detail.Scatter, item.DisplayLowLimit, item.DisplayHighLimit, item.ShownUnit);
                    scatter.SetReferenceLines(detail.Statistics.Count > 0 ? detail.Statistics.Mean * item.DisplayFactor : null,
                        detail.Statistics.Count > 0 ? detail.Statistics.StdDev * item.DisplayFactor : null,
                        config.ScatterShowLowLimit, config.ScatterShowHighLimit, config.ScatterShowMean, config.ScatterShowThreeSigma);
                    Plot(favorites, focusRow + 3 + histogramRows, 2, scatter, "Scatter_" + i, scatterSize);
                    histogram.Bins = null; scatter.SetSeries(ScatterSeries.Empty, null, null, "");
                    favorites.PageSetup.AddHorizontalPageBreak(focusRow + focusRows - 2);
                    focusRow += focusRows;
                }
                if (summaryRow > 8) summaries.Range(7, 2, summaryRow - 1, SummaryLastColumn).SetAutoFilter();
                if (data.Items.Count == 0) summaries.Cell(8, 2).Value = "源文件仅包含芯片/BIN 信息，没有逐项测试结果。";
                summaries.SheetView.Freeze(7, 4);
                summaries.PageSetup.SetRowsToRepeatAtTop(7, 7);
                if (focusRow == 7) favorites.Cell(7, 2).Value = "未勾选关注测项。可在主列表的“关注”列选择后重新导出。";
                progress.At("生成 SBIN Map 与统计");
                BinSheet(sbins, data, config, options, soft: true);
                progress.At("生成 HBIN Map 与统计");
                BinSheet(hbins, data, config, options, soft: false);
                summaries.PageSetup.PrintAreas.Add(1, 2, Math.Max(8, summaryRow - 1), SummaryLastColumn);
                favorites.PageSetup.PrintAreas.Add(1, 2, Math.Max(8, focusRow - 2), SummaryLastColumn);
                AnalysisOperation.CheckCancellation();
                progress.At("保存 XLSX 文件");
                workbook.SaveAs(temp);
            }
            AnalysisOperation.CheckCancellation();
            progress.At("写入目标文件");
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static TestItemData SelectItem(TestItemData source, List<CsvRecord> records,
        Dictionary<string, int> rowsById, (double Lower, double Upper)? bounds)
    {
        var item = DatasetService.CloneItem(source);
        item.Values.Initialize(records, item.Id, item.IsStdfMeasurement);
        foreach (var sample in source.Values)
        {
            AnalysisOperation.CheckCancellation();
            if (rowsById.TryGetValue(sample.Record.Id, out int row) && records[row].Measurements.ContainsKey(item.Id) &&
                (!bounds.HasValue || sample.Value >= bounds.Value.Lower && sample.Value <= bounds.Value.Upper))
                item.Values.SetRow(row, sample.Value);
        }
        item.Values.Complete();
        foreach (var error in source.Errors)
            if (rowsById.TryGetValue(error.Id, out int row) && records[row].Measurements.ContainsKey(item.Id))
                item.Errors.AddRow(row, records[row]);
        return item;
    }

    private static string ModeName(RetestMode mode) => mode switch
    { RetestMode.First => "只保留首测", RetestMode.Last => "复测覆盖首测",
        RetestMode.OnlyRetests => "只保留复测", _ => "首测与复测均保留" };
    private static string HistogramName(int mode) => mode switch { 1 => "规格区间", 2 => "中位数中心", _ => "固定等宽" };
    private static string Context(XlsxReportOptions options, AnalyzerConfig config) =>
        $"晶圆 {options.Wafers.Count} 个 | {(config.PreferGoodRetest && options.RetestMode == RetestMode.Last ? "良品优先，无良品取末次" : ModeName(options.RetestMode))} | " +
        (options.OutlierSigma.HasValue ? $"剔除均值 ± {options.OutlierSigma.Value:G}σ 以外的测项值（单次）" : "不剔除离群点") +
        (options.CombineSites ? " | 合并 Site" : " | 按 Site 分行") +
        (options.CombineWafers ? " | 合并 Wafer" : " | 按 Wafer 分行");
    private static string BinContext(XlsxReportOptions options, AnalyzerConfig config) =>
        (options.RetestMode == RetestMode.OnlyRetests ? "仅统计有复测测项的芯片；" : "") +
        "按晶圆与芯片选择整条" + (options.RetestMode == RetestMode.First ? "首测" : config.PreferGoodRetest ? "最新良品（无良品取末次）" : "末测") +
        "记录；Map 仅绘制有完整坐标的芯片。BIN 占比以有相应 BIN 的芯片为分母。";

    private static IXLWorksheet Sheet(XLWorkbook workbook, string name, string title, string source, string context)
    {
        var sheet = workbook.Worksheets.Add(name);
        sheet.ShowGridLines = false;
        sheet.TabColor = Header;
        sheet.Column(1).Width = 3;
        sheet.RowHeight = 18;
        sheet.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        sheet.Cell(2, 2).Value = title;
        sheet.Cell(2, 2).Style.Font.FontSize = 16;
        sheet.Cell(2, 2).Style.Font.Bold = true;
        sheet.Row(2).Height = 28;
        sheet.Cell(3, 2).Value = "数据：" + source;
        sheet.Cell(4, 2).Value = context;
        sheet.Row(4).Height = 25;
        sheet.Range(5, 2, 5, 20).Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        sheet.Range(5, 2, 5, 20).Style.Border.BottomBorderColor = Rule;
        sheet.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        sheet.PageSetup.PaperSize = XLPaperSize.A3Paper;
        sheet.PageSetup.FitToPages(1, 0);
        sheet.SheetView.ZoomScale = 85;
        return sheet;
    }

    private static void SummaryColumns(IXLWorksheet sheet)
    {
        double[] widths = { 6, 12, 34, 9, 16, 9, 9, 10, 14, 14, 11, 9, 9, 13, 15, 15, 15, 15, 15, 16, 16, 12, 12 };
        for (int i = 0; i < widths.Length; i++) sheet.Column(i + 2).Width = widths[i];
    }

    private static void WriteHeader(IXLWorksheet sheet, int row, int col, params string[] headers)
    {
        for (int i = 0; i < headers.Length; i++) sheet.Cell(row, col + i).Value = headers[i];
        var range = sheet.Range(row, col, row, col + headers.Length - 1);
        range.Style.Fill.BackgroundColor = Header;
        range.Style.Font.FontColor = XLColor.White;
        range.Style.Font.Bold = true;
        range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        range.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        range.Style.Border.InsideBorderColor = XLColor.White;
        sheet.Row(row).Height = 26;
    }

    private static void WriteSummary(IXLWorksheet sheet, int row, TestItemSummary summary, bool focused)
    {
        var item = summary.Data;
        object?[] values = { focused ? "✓" : "", item.TestNumber, item.DisplayName, summary.Site, summary.Wafer, item.SBin, item.HBin, item.ShownUnit,
            (object?)summary.LslPresentation.ReportValue ?? item.NonNumericLowLimitText,
            (object?)summary.UslPresentation.ReportValue ?? item.NonNumericHighLimitText,
            summary.Count, summary.Fails, summary.Eorr, summary.SiteSigma,
            summary.Count > 0 ? summary.Mean : null, summary.Max, summary.Min, summary.Median, summary.Count > 0 ? summary.Sigma : null,
            summary.RobustMean, summary.RobustSigma, summary.Cpk, summary.Count > 0 ? summary.InSpecPercent / 100 : null };
        for (int i = 0; i < values.Length; i++) Value(sheet.Cell(row, i + 2), values[i]);
        if (summary.LslPresentation.ExcelFormat is string lslFormat) sheet.Cell(row, 10).Style.NumberFormat.Format = lslFormat;
        if (summary.UslPresentation.ExcelFormat is string uslFormat) sheet.Cell(row, 11).Style.NumberFormat.Format = uslFormat;
        var range = sheet.Range(row, 2, row, SummaryLastColumn);
        if (row % 2 == 0) range.Style.Fill.BackgroundColor = Stripe;
        range.Style.Alignment.WrapText = false;
        sheet.Row(row).Height = 25;
        sheet.Cell(row, 4).Style.Alignment.WrapText = true;
        int textWidth = item.DisplayName.Sum(c => c > 255 ? 2 : 1);
        if (textWidth > 32) sheet.Row(row).Height = 25 * Math.Ceiling(textWidth / 32.0);
        sheet.Cell(row, 12).Style.NumberFormat.Format = "#,##0";
        sheet.Cell(row, 13).Style.NumberFormat.Format = "#,##0";
        sheet.Cell(row, 14).Style.NumberFormat.Format = "#,##0";
        sheet.Cell(row, SummaryLastColumn).Style.NumberFormat.Format = "0.00%";
        sheet.Cell(row, SummaryLastColumn - 1).Style.NumberFormat.Format = "0.000";
        sheet.Cell(row, 13).Style.Fill.BackgroundColor = XLColor.FromHtml(summary.Fails == 0 ? "#DCF3E2" : "#FCE0E8");
        if (summary.Eorr > 0) sheet.Cell(row, 14).Style.Font.FontColor = XLColor.FromHtml("#B42318");
    }

    private static void Value(IXLCell cell, object? value)
    {
        if (value is double number)
        {
            if (!double.IsFinite(number)) { cell.Value = "-"; return; }
            cell.Value = number;
            cell.Style.NumberFormat.Format = number != 0 && (Math.Abs(number) < .0001 || Math.Abs(number) >= 1e9)
                ? "0.00000E+00" : "0.######";
        }
        else if (value is int count) { cell.Value = count; cell.Style.NumberFormat.Format = "#,##0"; }
        else cell.Value = value?.ToString() ?? "-";
    }

    private static void BinSheet(IXLWorksheet sheet, CsvParseResult data, AnalyzerConfig config, XlsxReportOptions options, bool soft)
    {
        var colors = BinPalette.ForBins(data.Records, soft, config);
        XLColor BinColor(string bin)
        {
            var color = ((SolidColorBrush)colors[BinPalette.Key(bin)]).Color;
            return XLColor.FromArgb(color.R, color.G, color.B);
        }
        sheet.Columns(2, 11).Width = 11;
        sheet.Column(12).Width = 3;
        sheet.Column(13).Width = 8; sheet.Column(14).Width = 18;
        sheet.Columns(15, 20).Width = 12;
        int row = 7, index = 0;
        var mode = options.RetestMode == RetestMode.First ? RetestMode.First : RetestMode.Last;
        var history = (options.History ?? data).Records;
        var retained = BinStatisticsService.SelectChips(history, mode, config);
        if (options.RetestMode == RetestMode.OnlyRetests)
        {
            var retested = DatasetService.SelectRetestRecords(history, RetestMode.OnlyRetests)
                .Select(DatasetService.ChipKey).ToHashSet();
            retained.RemoveAll(r => !retested.Contains(DatasetService.ChipKey(r)));
        }
        var chosenIds = retained.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var group in data.Records.Where(r => !r.IsBlank && options.Wafers.Contains(r.WaferId)).GroupBy(r => (Lot: r.Lot.Trim(), r.WaferId)))
        {
            AnalysisOperation.CheckCancellation();
            string wafer = group.Key.WaferId;
            var chosen = group.Where(r => chosenIds.Contains(r.Id)).ToList();
            var dies = chosen.Where(r => r.X.HasValue && r.Y.HasValue).Select(r =>
            {
                string category = soft ? r.SBin : r.HBin;
                if (string.IsNullOrWhiteSpace(category)) category = "(空)";
                return new WaferDie { X = r.X!.Value, Y = r.Y!.Value, WaferId = wafer, Lot = group.Key.Lot, Site = r.Site,
                    Category = category, Color = colors[category] };
            }).ToList();
            var stats = BinStatisticsService.Summarize(chosen, config);
            sheet.Cell(row, 2).Value = (group.Key.Lot.Length > 0 ? "LOT：" + group.Key.Lot + " · " : "") + "Wafer：" + wafer;
            sheet.Cell(row, 2).Style.Font.Bold = true;
            sheet.Row(row).Height = 27;
            sheet.Cell(row + 1, 2).Value = $"芯片 {stats.ChipCount:N0} | 可绘制 {dies.Count:N0} | 缺完整坐标 {stats.ChipCount - dies.Count:N0} | 无 BIN {(soft ? stats.MissingSBin : stats.MissingHBin):N0}";
            var map = new WaferMapControl { Dies = dies,
                ShowBinNumbers = options.ShowBinNumbers, ShowSiteBorders = options.ShowSiteBorders };
            if (dies.Count > 0) Plot(sheet, row + 3, 2, map, "Wafer_" + index++, 740, 500);
            else sheet.Cell(row + 4, 2).Value = chosen.Count == 0
                ? "该晶圆没有符合当前复测口径的记录。" : "该晶圆没有完整 X/Y 坐标，无法绘制 Map；统计如下。";
            map.Dies = null;
            WriteHeader(sheet, row + 3, 13, "颜色", soft ? "SBIN" : "HBIN");
            int legendRow = row + 4;
            foreach (string category in dies.Select(d => d.Category).Distinct().OrderBy(NumericText.SortKey).ThenBy(s => s))
            {
                sheet.Cell(legendRow, 13).Style.Fill.BackgroundColor = BinColor(category);
                sheet.Cell(legendRow++, 14).Value = category;
            }
            int statRow = Math.Max(row + 26, legendRow + 2);
            var bins = soft ? stats.SBins : stats.HBins;
            WriteHeader(sheet, statRow, 2, soft ? new[] { "SBIN", "数量", "占比", "分类", "释义", "判定" } : new[] { "HBIN", "数量", "占比", "判定" });
            int detailRow = statRow + 1;
            foreach (var bin in bins)
            {
                sheet.Cell(detailRow, 2).Value = bin.Bin;
                sheet.Cell(detailRow, 2).Style.Fill.BackgroundColor = BinColor(bin.Bin);
                var color = ((SolidColorBrush)colors[BinPalette.Key(bin.Bin)]).Color;
                sheet.Cell(detailRow, 2).Style.Font.FontColor = color.R * .299 + color.G * .587 + color.B * .114 < 150 ? XLColor.White : Ink;
                Value(sheet.Cell(detailRow, 3), bin.Count);
                sheet.Cell(detailRow, 4).Value = bin.Percent / 100;
                sheet.Cell(detailRow, 4).Style.NumberFormat.Format = "0.00%";
                if (soft) { sheet.Cell(detailRow, 5).Value = bin.Category; sheet.Cell(detailRow, 6).Value = bin.Description; }
                sheet.Cell(detailRow, soft ? 7 : 5).Value = bin.DispositionText;
                detailRow++;
            }
            if (soft)
            {
                WriteHeader(sheet, statRow, 8, "分类", "数量", "占比");
                int categoryRow = statRow + 1;
                foreach (var category in stats.Categories)
                {
                    sheet.Cell(categoryRow, 8).Value = category.Category;
                    Value(sheet.Cell(categoryRow, 9), category.Count);
                    sheet.Cell(categoryRow, 10).Value = category.Percent / 100;
                    sheet.Cell(categoryRow, 10).Style.NumberFormat.Format = "0.00%";
                    categoryRow++;
                }
                detailRow = Math.Max(detailRow, categoryRow);
            }
            row = Math.Max(detailRow, statRow + 2) + 4;
            sheet.PageSetup.AddHorizontalPageBreak(row - 2);
        }
        sheet.PageSetup.PrintAreas.Add(1, 2, Math.Max(8, row - 2), 20);
    }

    private static void Plot(IXLWorksheet sheet, int row, int col, FrameworkElement control, string name, int width, int height)
        => Plot(sheet, row, col, control, name, new ChartImageSize(width, height, 144, 144));

    private static void Plot(IXLWorksheet sheet, int row, int col, FrameworkElement control, string name, ChartImageSize size)
    {
        if (control is CachedPlotControl cached) cached.UseBitmapCache = false;
        control.Width = size.Width; control.Height = size.Height;
        control.Measure(new Size(size.Width, size.Height));
        control.Arrange(new Rect(0, 0, size.Width, size.Height));
        using var stream = ChartImage.Png(ChartImage.Capture(control, size));
        var picture = sheet.AddPicture(stream);
        picture.Name = name;
        picture.MoveTo(sheet.Cell(row, col)).WithSize((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height));
    }
}
