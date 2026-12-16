using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;
using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer;

public partial class SettingsWindow : Window
{
    private readonly Func<AnalyzerConfig, IReadOnlyDictionary<int, string>, Task> _apply;
    private readonly Action? _cancelApply;
    private readonly RecentFilesService _recentFiles;
    private readonly Func<string, Task>? _openCsv;
    private readonly CsvParseResult? _data;
    private readonly UiPreferencesService _uiPreferences;
    private readonly Action? _applyPreferences;
    private readonly IReadOnlyList<CsvImportSource> _layoutSources;
    private readonly CsvImportSource? _previewSource;
    private readonly bool _fixedTestMode;
    private readonly Func<string, string>? _exportText;
    private readonly Dictionary<int, string> _sourceDrafts = new();
    private Dictionary<int, string> _savedSources = new();
    private UiPreferences _savedPreferences;
    private string _iniText = "", _savedText, _fileName = "config.ini";
    private bool _syncing = true, _analysisDirty, _applying, _allowClose, _confirmingClose;
    private readonly TestAnalysisMode? _managedTestMode;

    public SettingsWindow(AnalyzerConfig config, Action<AnalyzerConfig> apply)
        : this(config, c => { apply(c); return Task.CompletedTask; }) { }

    public SettingsWindow(AnalyzerConfig config, Func<AnalyzerConfig, Task> apply,
        Func<string, Task>? openCsv = null, RecentFilesService? recentFiles = null,
        UiPreferencesService? uiPreferences = null, CsvParseResult? data = null, Action? cancelApply = null, string csvPath = "",
        Action? applyPreferences = null, UiPreferences? preferences = null,
        Func<AnalyzerConfig, IReadOnlyDictionary<int, string>, Task>? applyLayout = null,
        IReadOnlyList<CsvImportSource>? layoutSources = null, bool productDefaults = false,
        bool fixedTestMode = false, CsvImportSource? previewSource = null, Func<string, string>? exportText = null,
        TestAnalysisMode? managedTestMode = null)
    {
        _apply = applyLayout ?? ((value, _) => apply(value));
        _cancelApply = cancelApply;
        _openCsv = openCsv;
        _data = data;
        _recentFiles = recentFiles ?? RecentFilesService.Current;
        _uiPreferences = uiPreferences ?? UiPreferencesService.Current;
        _applyPreferences = applyPreferences;
        _layoutSources = layoutSources ?? Array.Empty<CsvImportSource>();
        _previewSource = previewSource ?? _layoutSources.FirstOrDefault(IniLayoutPreview.Supports);
        _fixedTestMode = fixedTestMode;
        _managedTestMode = managedTestMode;
        _exportText = exportText;
        _savedPreferences = (preferences ?? _uiPreferences.Value).Clone();
        InitializeComponent();
        WindowLayoutPersistence.FitToWorkArea(this);
        if (productDefaults)
        {
            Title = "产品默认解析配置";
            PreferencesPanel.Visibility = Visibility.Collapsed;
            ChartColorsTab.Visibility = Visibility.Collapsed;
        }
        ShowConfig(config);
        ShowPreferences(_savedPreferences);
        CsvFormat.Configure(ReadConfig, AdoptCsvFormat, csvPath, _recentFiles, RefreshRecentFiles);
        _savedText = _iniText;
        _syncing = false;
        RefreshRecentFiles();
        BtnRecentCsv.IsEnabled = _openCsv != null;
        Closing += Settings_Closing;
        var lease = new DatasetLease(data?.Records.AsEnumerable() ?? Enumerable.Empty<CsvRecord>());
        Closed += (_, _) =>
        {
            LayoutEditor.Stop();
            CsvFormat.Stop();
            RecentConfigs.ItemsSource = RecentCsvs.ItemsSource = null;
            lease.Dispose();
        };
    }

    private void RefreshRecentFiles()
    {
        RecentConfigs.ItemsSource = new ListCollectionView(_recentFiles.Configs.ToList());
        RecentCsvs.ItemsSource = new ListCollectionView(_recentFiles.Csvs.ToList());
        RecentConfigs.SelectedIndex = RecentConfigs.Items.Count > 0 ? 0 : -1;
        RecentCsvs.SelectedIndex = RecentCsvs.Items.Count > 0 ? 0 : -1;
    }

    private async void BtnRecentConfig_Click(object sender, RoutedEventArgs e)
    {
        if (RecentConfigs.SelectedItem is not RecentFileEntry file) { TxtStatus.Text = "请先选择一个配置文件。"; return; }
        await UseRecentFileAsync(file, config: true);
    }

    private async void BtnRecentCsv_Click(object sender, RoutedEventArgs e)
    {
        if (RecentCsvs.SelectedItem is not RecentFileEntry file) { TxtStatus.Text = "请先选择一个 CSV / STDF 文件。"; return; }
        await UseRecentFileAsync(file, config: false);
    }

    private void RecentConfig_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(RecentConfigs, source) is ListBoxItem)
        { e.Handled = true; BtnRecentConfig_Click(sender, e); }
    }

    private void RecentCsv_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(RecentCsvs, source) is ListBoxItem)
        { e.Handled = true; BtnRecentCsv_Click(sender, e); }
    }

    private async Task UseRecentFileAsync(RecentFileEntry file, bool config)
    {
        if (_applying) return;
        if (config) { LoadDraft(file.FilePath); return; }
        if (_openCsv == null || !await ConfirmChangesAsync()) return;
        try
        {
            SetApplying(true);
            await _openCsv(file.FilePath);
            _allowClose = true;
            Close();
        }
        catch (OperationCanceledException) { TxtStatus.Text = "已取消打开"; }
        catch (Exception ex) { TxtStatus.Text = "打开失败：" + ex.Message; RefreshRecentFiles(); }
        finally { SetApplying(false); }
    }

    private void ShowConfig(AnalyzerConfig config)
    {
        _fileName = string.IsNullOrWhiteSpace(config.ConfigFileName) ? "config.ini" : Path.ChangeExtension(config.ConfigFileName, ".ini");
        _iniText = config.IniText ?? ConfigLoader.Serialize(config);
        if (ConfigLoader.Parse(_iniText, _fileName).BinMode != config.BinMode)
            _iniText = UpdateAnalysisFields(_iniText, new() { ["BinMode"] = config.BinMode });
        ShowAnalysisControls(config);
        ShowLayoutEditor();
        ShowIniRules(ConfigLoader.Parse(_iniText, _fileName));
    }

    private AnalyzerConfig ReadConfig() => ReadDraft().Config;

    private (AnalyzerConfig Config, Dictionary<int, string> Sources) ReadDraft()
    {
        var (text, sources) = LayoutEditor.ReadSettings();
        var config = ConfigLoader.Parse(ReadIniRules(text), _fileName);
        if (_analysisDirty)
            config = ReadAnalysisSettings(config);
        return (config, CollectSourceDrafts(sources));
    }

    private AnalyzerConfig ReadAnalysisSettings(AnalyzerConfig config)
    {
        if (!double.TryParse(TxtOutlierSigma.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double sigma) || !double.IsFinite(sigma) || sigma <= 0)
            throw new InvalidDataException("离群阈值必须是大于 0 的有限数字，例如 6 或 3.5。");
        string bins = ReadBinCount(TxtBinCount, "固定等宽");
        string specZoneBins = ReadBinCount(TxtSpecZoneBinCount, "规格区间");
        string medianBins = ReadBinCount(TxtMedianBinCount, "中位数中心");
        if (!int.TryParse(TxtStdfLimitDigits.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int limitDigits) || limitDigits is < 1 or > 9)
            throw new InvalidDataException("STDF 阈值默认有效位数必须在 1 到 9 之间。");
        string mode = (CmbHistogramMode.SelectedItem as ComboBoxItem)?.Tag as string ?? "Fixed";
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["RemoveOutliers"] = (ChkRemoveOutliers.IsChecked == true).ToString(),
            ["OutlierSigma"] = sigma.ToString("R", CultureInfo.InvariantCulture),
            ["BinCount"] = bins, ["SpecZoneBinCount"] = specZoneBins, ["MedianBinCount"] = medianBins, ["BinMode"] = mode,
            ["StdfLimitSignificantDigits"] = limitDigits.ToString(CultureInfo.InvariantCulture),
            ["ShowLowLimit"] = (ChkShowLowLimit.IsChecked == true).ToString(),
            ["ShowHighLimit"] = (ChkShowHighLimit.IsChecked == true).ToString(),
            ["ShowMean"] = (ChkShowMean.IsChecked == true).ToString(),
            ["ShowCumulativePercentage"] = (ChkShowCumulativePercentage.IsChecked == true).ToString(),
            ["ShowThreeSigma"] = (ChkShowThreeSigma.IsChecked == true).ToString(),
            ["ScatterShowLowLimit"] = (ChkScatterShowLowLimit.IsChecked == true).ToString(),
            ["ScatterShowHighLimit"] = (ChkScatterShowHighLimit.IsChecked == true).ToString(),
            ["ScatterShowMean"] = (ChkScatterShowMean.IsChecked == true).ToString(),
            ["ScatterShowThreeSigma"] = (ChkScatterShowThreeSigma.IsChecked == true).ToString(),
            ["ScatterShowConnections"] = (ChkScatterShowConnections.IsChecked == true).ToString()
        };
        var updated = ConfigLoader.Parse(UpdateAnalysisFields(config.IniText!, fields), _fileName);
        return ConfigLoader.Serialize(config) == ConfigLoader.Serialize(updated) ? config : updated;
    }

    private static string ReadBinCount(TextBox box, string mode)
    {
        if (!int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) || count < 1)
            throw new InvalidDataException($"{mode}的分箱数量必须是大于 0 的整数。");
        return count.ToString(CultureInfo.InvariantCulture);
    }

    private static string UpdateAnalysisFields(string text, Dictionary<string, string> fields) =>
        IniLayoutEditor.UpdateValues(text, fields.Select(field => (field.Key switch
        {
            "StdfLimitSignificantDigits" => "Display",
            "RemoveOutliers" or "OutlierSigma" => "Robust",
            var key when key.StartsWith("Scatter", StringComparison.Ordinal) => "Scatter",
            _ => "Histogram"
        }, field.Key, field.Value)));

    private void ShowAnalysisControls(AnalyzerConfig config)
    {
        bool wasSyncing = _syncing; _syncing = true;
        try
        {
            ChkRemoveOutliers.IsChecked = config.RemoveOutliers;
            TxtOutlierSigma.Text = config.OutlierSigma.ToString("G", CultureInfo.InvariantCulture);
            TxtBinCount.Text = config.BinCount.ToString(CultureInfo.InvariantCulture);
            TxtSpecZoneBinCount.Text = config.SpecZoneBinCount.ToString(CultureInfo.InvariantCulture);
            TxtMedianBinCount.Text = config.MedianBinCount.ToString(CultureInfo.InvariantCulture);
            TxtStdfLimitDigits.Text = config.StdfLimitSignificantDigits.ToString(CultureInfo.InvariantCulture);
            CmbHistogramMode.SelectedIndex = config.BinMode.ToUpperInvariant() switch
            { "SPEC" or "SPECZONE" => 1, "MEAN" or "MEANCENTERED" or "MEDIAN" or "MEDIANCENTERED" => 2, _ => 0 };
            ChkShowLowLimit.IsChecked = config.ShowLowLimit;
            ChkShowHighLimit.IsChecked = config.ShowHighLimit;
            ChkShowMean.IsChecked = config.ShowMean;
            ChkShowThreeSigma.IsChecked = config.ShowThreeSigma;
            ChkShowCumulativePercentage.IsChecked = config.ShowCumulativePercentage;
            ChkScatterShowLowLimit.IsChecked = config.ScatterShowLowLimit;
            ChkScatterShowHighLimit.IsChecked = config.ScatterShowHighLimit;
            ChkScatterShowMean.IsChecked = config.ScatterShowMean;
            ChkScatterShowThreeSigma.IsChecked = config.ScatterShowThreeSigma;
            ChkScatterShowConnections.IsChecked = config.ScatterShowConnections;
            _analysisDirty = false;
        }
        finally { _syncing = wasSyncing; }
    }

    private void AnalysisControlChanged(object sender, RoutedEventArgs e) { if (!_syncing) _analysisDirty = true; }
    private void AnalysisTextChanged(object sender, TextChangedEventArgs e) { if (!_syncing) _analysisDirty = true; }
    private void AnalysisSelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_syncing) _analysisDirty = true; }

    private void BtnLoad_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "加载 INI 配置", Filter = "INI 配置 (*.ini)|*.ini|旧版文本配置 (*.txt)|*.txt" };
        if (dialog.ShowDialog(this) == true) LoadDraft(dialog.FileName);
    }

    private void LoadDraft(string path)
    {
        try
        {
            var config = ConfigLoader.Load(path);
            KeepSourceDrafts(CollectSourceDrafts(LayoutEditor.ReadSettings(includeDefault: false).Sources));
            ShowConfig(config);
            _recentFiles.RememberConfig(path);
            RefreshRecentFiles();
            TxtStatus.Text = $"已载入 {Path.GetFileName(path)}";
        }
        catch (Exception ex) { TxtStatus.Text = "加载失败：" + ex.Message; }
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var config = ReadConfig();
            string text = _exportText?.Invoke(config.IniText!) ?? config.IniText!;
            var dialog = new SaveFileDialog { Title = "导出 INI 配置", Filter = "INI 配置 (*.ini)|*.ini",
                DefaultExt = ".ini", AddExtension = true, FileName = _exportText == null ? "config.ini" : _fileName };
            if (dialog.ShowDialog(this) != true) return;
            ConfigLoader.SaveText(dialog.FileName, text);
            _recentFiles.RememberConfig(dialog.FileName);
            RefreshRecentFiles();
            TxtStatus.Text = "配置已导出：" + dialog.FileName;
        }
        catch (Exception ex) { TxtStatus.Text = "导出失败：" + ex.Message; }
    }

    private Dictionary<int, string> SourceChanges(Dictionary<int, string> drafts)
    {
        var changes = new Dictionary<int, string>();
        foreach (int index in _savedSources.Keys.Union(drafts.Keys))
        {
            string original = OriginalSourceIni(index);
            string saved = _savedSources.GetValueOrDefault(index, original);
            string draft = drafts.GetValueOrDefault(index, original);
            if (draft != saved) changes.Add(index, draft);
        }
        return changes;
    }

    private bool HasChanges()
    {
        if (ColorEditor.HasInputError) return true;
        try
        {
            var draft = ReadDraft();
            return draft.Config.IniText != _savedText || SourceChanges(draft.Sources).Count > 0 ||
                PreferenceValues(ReadPreferences()) != PreferenceValues(_savedPreferences);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException) { return true; }
    }

    private void Settings_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        if (_confirmingClose) { e.Cancel = true; return; }
        if (_applying)
        {
            e.Cancel = true;
            _cancelApply?.Invoke();
            return;
        }
        if (!HasChanges()) return;
        e.Cancel = true;
        _confirmingClose = true;
        _ = Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                if (!IsVisible || _applying || !await ConfirmChangesAsync()) return;
                _allowClose = true;
                Close();
            }
            finally { _confirmingClose = false; }
        }));
    }

    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        if (HasChanges() && !await SaveChangesAsync()) return;
        _allowClose = true;
        Close();
    }

    private void Storage_Click(object sender, RoutedEventArgs e) => new StorageSettingsWindow { Owner = this }.ShowDialog();

    private MessageBoxResult ConfirmSave()
    {
        MessageBoxResult answer = MessageBoxResult.Cancel;
        var dialog = new Window
        {
            Owner = this, Title = "保存设置", Width = 330, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, FontFamily = FontFamily, FontSize = FontSize,
            Background = (System.Windows.Media.Brush)FindResource("WorkspaceBackground")
        };
        var panel = new StackPanel { Margin = new(18) };
        panel.Children.Add(new TextBlock { Text = "保存本次设置？", Margin = new(0, 0, 0, 16) });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var (label, value, style) in new[]
        {
            ("保存", MessageBoxResult.Yes, "PrimaryButton"),
            ("不保存", MessageBoxResult.No, "WorkspaceButton"),
            ("取消", MessageBoxResult.Cancel, "WorkspaceButton")
        })
        {
            var button = new Button { Content = label, IsDefault = value == MessageBoxResult.Yes, IsCancel = value == MessageBoxResult.Cancel,
                Style = (Style)FindResource(style), Margin = new(5, 0, 0, 0) };
            button.Click += (_, _) => { answer = value; dialog.Close(); };
            actions.Children.Add(button);
        }
        panel.Children.Add(actions);
        dialog.Content = panel;
        dialog.ShowDialog();
        return answer;
    }

    private async Task<bool> ConfirmChangesAsync()
    {
        if (!HasChanges()) return true;
        var answer = ConfirmSave();
        if (answer != MessageBoxResult.Yes) return answer == MessageBoxResult.No;
        return await SaveChangesAsync();
    }

    private async Task<bool> SaveChangesAsync()
    {
        if (ColorEditor.HasInputError)
        {
            SettingsTabs.SelectedItem = ChartColorsTab;
            ColorEditor.BringIntoView();
            return false;
        }
        SetApplying(true);
        try
        {
            var preferences = ReadPreferences();
            var draft = ReadDraft();
            var sources = SourceChanges(draft.Sources);
            if (draft.Config.IniText != _savedText || sources.Count > 0)
            {
                await _apply(draft.Config, sources);
                _savedText = draft.Config.IniText!;
                _savedSources = draft.Sources;
            }
            if (PreferenceValues(preferences) != PreferenceValues(_savedPreferences))
            {
                _uiPreferences.Save(preferences);
                _savedPreferences = preferences;
                _applyPreferences?.Invoke();
            }
            return true;
        }
        catch (OperationCanceledException) { TxtStatus.Text = "已取消保存"; }
        catch (Exception ex) { TxtStatus.Text = "保存失败：" + ex.Message; }
        finally { SetApplying(false); }
        return false;
    }

    private void SetApplying(bool busy)
    {
        _applying = busy;
        SaveSettingsButton.IsEnabled = SettingsTabs.IsEnabled = ConfigActions.IsEnabled = !busy;
        if (busy) TxtStatus.Text = "处理中…";
    }
}
