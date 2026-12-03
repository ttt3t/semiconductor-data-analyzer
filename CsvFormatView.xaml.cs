using System.Data;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer;

public partial class CsvFormatView : UserControl
{
    private Func<AnalyzerConfig> _readConfig = null!;
    private Action<AnalyzerConfig> _adopt = null!;
    private RecentFilesService _recentFiles = null!;
    private Action _refreshRecentFiles = null!;
    private CancellationTokenSource? _csvDetectionCancellation;
    private bool _closed;

    public CsvFormatView() => InitializeComponent();

    internal void Configure(Func<AnalyzerConfig> readConfig, Action<AnalyzerConfig> adopt, string sample,
        RecentFilesService recentFiles, Action refreshRecentFiles)
    {
        _readConfig = readConfig;
        _adopt = adopt;
        _recentFiles = recentFiles;
        _refreshRecentFiles = refreshRecentFiles;
        if (sample.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) TxtCsvSamplePath.Text = sample;
    }

    internal void Stop()
    {
        _closed = true;
        _csvDetectionCancellation?.Cancel();
    }

    private string _detectedCsvConfigName = "csv.auto.ini";

    private void BrowseCsvFormat_Click(object sender, RoutedEventArgs e)
    {
        var file = new OpenFileDialog { Filter = "CSV 文件 (*.csv;*.txt;*.tsv)|*.csv;*.txt;*.tsv|所有文件|*.*", Title = "选择 CSV 格式识别样本" };
        if (file.ShowDialog(Window.GetWindow(this)) == true) TxtCsvSamplePath.Text = file.FileName;
    }

    private void CsvSamplePath_Changed(object sender, TextChangedEventArgs e)
    {
        if (TxtDetectedCsvIni == null) return;
        TxtDetectedCsvIni.Clear(); TxtCsvFormatSummary.Text = TxtCsvFormatWarnings.Text = "";
        DgCsvFormatPreview.ItemsSource = null;
        TxtStatus.Text = "样本已更换";
        UpdateCsvFormatButtons();
    }

    private void DetectedCsvIni_Changed(object sender, TextChangedEventArgs e)
    { if (BtnUseCsvFormat != null) UpdateCsvFormatButtons(); }

    private void UpdateCsvFormatButtons()
    {
        bool ready = _csvDetectionCancellation == null && !string.IsNullOrWhiteSpace(TxtDetectedCsvIni.Text);
        BtnUseCsvFormat.IsEnabled = BtnSaveCsvFormat.IsEnabled = BtnPreviewCsvFormat.IsEnabled = ready;
    }

    private async void RecognizeCsv_Click(object sender, RoutedEventArgs e)
    {
        if (_csvDetectionCancellation != null) return;
        try
        {
            string path = TxtCsvSamplePath.Text.Trim();
            var seed = _readConfig();
            await RunCsvFormatTaskAsync(async token =>
            {
                var result = await Task.Run(() => CsvFormatDetector.Detect(path, seed, token), token);
                token.ThrowIfCancellationRequested();
                _detectedCsvConfigName = result.Config.ConfigFileName;
                TxtDetectedCsvIni.Text = ConfigLoader.Serialize(result.Config);
                TxtCsvFormatSummary.Text = result.Summary;
                TxtCsvFormatWarnings.Text = string.Join(Environment.NewLine, result.Warnings.Select(w => "• " + w));
                ShowCsvSample(result.Rows, result.Config);
                TxtStatus.Text = "识别完成";
            });
        }
        catch (Exception ex) { TxtStatus.Text = "识别失败：" + ex.Message; }
    }

    private async void PreviewCsvFormat_Click(object sender, RoutedEventArgs e)
    {
        if (_csvDetectionCancellation != null) return;
        try
        {
            string path = TxtCsvSamplePath.Text.Trim();
            var config = ConfigLoader.Parse(TxtDetectedCsvIni.Text, _detectedCsvConfigName);
            await RunCsvFormatTaskAsync(async token =>
            {
                var rows = await Task.Run(() => CsvFormatDetector.Preview(path, config, token), token);
                token.ThrowIfCancellationRequested(); ShowCsvSample(rows, config);
                TxtCsvFormatSummary.Text = $"编码 {config.EncodingName} · 名称行 {string.Join(",", CsvText.NameRows(config))} · 数据起始行 {config.DataStartRow} · 测项起始列 {config.TestItemStartColumn}";
                TxtStatus.Text = "预览已更新";
            });
        }
        catch (Exception ex) { TxtStatus.Text = "预览失败：" + ex.Message; }
    }

    private async Task RunCsvFormatTaskAsync(Func<CancellationToken, Task> task)
    {
        using var cancellation = new CancellationTokenSource();
        _csvDetectionCancellation = cancellation;
        TxtCsvSamplePath.IsEnabled = BtnBrowseCsvFormat.IsEnabled = BtnRecognizeCsv.IsEnabled = false;
        TxtDetectedCsvIni.IsReadOnly = true; BtnCancelCsvDetection.IsEnabled = true;
        UpdateCsvFormatButtons(); TxtStatus.Text = "正在采样识别…";
        try { await task(cancellation.Token); }
        catch (OperationCanceledException) { if (!_closed) TxtStatus.Text = "已取消格式识别"; }
        finally
        {
            _csvDetectionCancellation = null;
            TxtCsvSamplePath.IsEnabled = BtnBrowseCsvFormat.IsEnabled = BtnRecognizeCsv.IsEnabled = true;
            TxtDetectedCsvIni.IsReadOnly = false; BtnCancelCsvDetection.IsEnabled = false;
            UpdateCsvFormatButtons();
        }
    }

    private void CancelCsvDetection_Click(object sender, RoutedEventArgs e) => _csvDetectionCancellation?.Cancel();

    private void UseCsvFormat_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _adopt(ConfigLoader.Parse(TxtDetectedCsvIni.Text, _detectedCsvConfigName));
            TxtStatus.Text = "已载入当前布局";
        }
        catch (Exception ex) { TxtStatus.Text = "配置无效：" + ex.Message; }
    }

    private void SaveCsvFormat_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var config = ConfigLoader.Parse(TxtDetectedCsvIni.Text, _detectedCsvConfigName);
            var file = new SaveFileDialog { Title = "识别结果 INI 另存为", Filter = "INI 配置 (*.ini)|*.ini", DefaultExt = ".ini",
                AddExtension = true, FileName = _detectedCsvConfigName };
            if (file.ShowDialog(Window.GetWindow(this)) != true) return;
            ConfigLoader.Save(file.FileName, config);
            _recentFiles.RememberConfig(file.FileName);
            _refreshRecentFiles();
            TxtStatus.Text = "识别配置已另存；当前分析配置未改变：" + file.FileName;
        }
        catch (Exception ex) { TxtStatus.Text = "另存失败：" + ex.Message; }
    }

    private void ShowCsvSample(IReadOnlyList<string[]> rows, AnalyzerConfig config)
    {
        int available = rows.Count == 0 ? 0 : rows.Max(r => r.Length);
        var measurementColumns = config.TestItemColumns.Count > 0 ? config.TestItemColumns
            : Enumerable.Range(Math.Min(available + 1, config.TestItemStartColumn), Math.Max(0, available - config.TestItemStartColumn + 1)).ToList();
        var columns = measurementColumns.Take(8).Concat(Enumerable.Range(1, available)).Where(c => c > 0 && c <= available).Distinct().Take(16).ToArray();
        int width = columns.Length;
        var table = new DataTable(); table.Columns.Add("记录行", typeof(int));
        foreach (int c in columns) table.Columns.Add("C" + c);
        var indices = Enumerable.Range(0, Math.Min(12, rows.Count))
            .Concat(CsvText.NameRows(config).Concat(new[] { config.LowLimitRow, config.HighLimitRow, config.UnitRow, config.TestNumberRow }).Where(r => r > 0).Select(r => r - 1))
            .Concat(Enumerable.Range(Math.Min(rows.Count, config.DataStartRow - 1), Math.Min(5, Math.Max(0, rows.Count - config.DataStartRow + 1))))
            .Where(r => r >= 0 && r < rows.Count).Distinct().Order().Take(32);
        foreach (int r in indices)
        {
            var values = new object[width + 1]; values[0] = r + 1;
            for (int c = 0; c < width; c++) values[c + 1] = columns[c] <= rows[r].Length ? rows[r][columns[c] - 1] : "";
            table.Rows.Add(values);
        }
        DgCsvFormatPreview.ItemsSource = table.DefaultView;
    }

    private void CsvPreview_AutoGeneratingColumn(object sender, DataGridAutoGeneratingColumnEventArgs e)
        => e.Column.Width = new DataGridLength(e.PropertyName == "记录行" ? 54 : 104);
}
