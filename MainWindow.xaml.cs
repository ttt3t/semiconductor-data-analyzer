using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;
using SemiconductorCsvAnalyzer.Controls;

namespace SemiconductorCsvAnalyzer;

public partial class MainWindow : Window
{
    private AnalyzerConfig _config = new();
    private readonly RecentFilesService _recentFiles;
    private readonly UiPreferencesService _uiPreferences;
    private UiPreferences _windowPreferences;
    private List<TestItemData> _allItems = new();
    private IReadOnlyList<TestItemSummary> _summaries = [];
    private ListCollectionView? _summaryView;
    private readonly IdleMemoryReclaimer _memoryReclaimer;
    private int _deviceCount;
    private List<string> _allSites = new();
    private TestItemData? _currentItem;
    private string? _currentSite;
    private string? _currentWafer;
    private string _lastConfigPath = "";
    private string _currentCsvPath = "";
    private string _currentDataName = "尚未打开文件";
    private bool _managedConfigLoaded;
    private CsvParseResult _data = new();
    private List<CsvImportSource> _sources = new();
    private int _binMode;
    private double _histogramRangeScale = 1, _histogramCenterOffset;
    private double? _histogramDragX;
    private int _displayedHistogramMode;
    private bool _combineSites = true;
    private bool _combineWafers = true;
    private ScatterOrder _scatterOrder;
    private RetestMode _retestMode = RetestMode.Last;
    private bool _isBusy;
    private CancellationTokenSource? _operationCancellation;
    private DatasetLease? _datasetLease;
    private bool _closeAfterOperation;
    private bool _operationCommitting;
    private readonly Dictionary<string, ColumnSearchState> _columnFilters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _columnValueFilters = new(StringComparer.OrdinalIgnoreCase);
    private ColumnValueFilterPopup? _valueFilterPopup;
    private readonly DispatcherTimer _filterTimer;
    private readonly DispatcherTimer _detailTimer;
    private bool _imeComposing;
    private CancellationTokenSource? _detailCancellation;
    private readonly SemaphoreSlim _detailGate = new(1, 1);
    private DetailCache _detailCache = new();
    private TestItemData? _displayedItem;
    private string? _displayedSite;
    private string? _displayedWafer;
    private List<HistogramBin>? _displayedBins;
    private ScatterSeries? _displayedScatter;
    private long _detailVersion;
    private bool _closing;
    private bool _detailPending;
    internal bool CanReclaimMemory => !_closing && !_isBusy && !_detailPending && _detailGate.CurrentCount == 1
        && DgTestItems != null && !DgTestItems.IsScrollActive && !_filterTimer.IsEnabled;

    public MainWindow() : this(null) { }

    public MainWindow(LayoutSettings? layoutSettings, RecentFilesService? recentFiles = null,
        UiPreferencesService? uiPreferences = null, bool temperatureComparison = false)
    {
        _recentFiles = recentFiles ?? RecentFilesService.Current;
        _uiPreferences = uiPreferences ?? UiPreferencesService.Current;
        _windowPreferences = _uiPreferences.Value;
        _filterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _filterTimer.Tick += (_, _) =>
        {
            _filterTimer.Stop();
            ApplySearchFilter(_currentItem?.DisplayName, _currentSite, _currentWafer);
        };

        _detailTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.Zero };
        _detailTimer.Tick += async (_, _) =>
        {
            _detailTimer.Stop();
            await UpdateDetailAsync();
        };

        InitializeComponent();
        IndependentWindow.Configure(this);
        InitializeColumnSearch();
        ApplyUiPreferences();
        _memoryReclaimer = new IdleMemoryReclaimer(Dispatcher, () => CanReclaimMemory);
        Loaded += (_, _) => _memoryReclaimer.RequestStartup();
        Closing += (_, e) =>
        {
            if (!_isBusy) return;
            e.Cancel = true; _closeAfterOperation = true; CancelOperation();
        };
        // app.ico is optional during development; when present it is embedded as a WPF resource.
        try
        {
            Icon = new BitmapImage(new Uri("pack://application:,,,/app.ico", UriKind.Absolute));
        }
        catch (IOException) { }
        catch (InvalidOperationException) { }
        DgTestItems.ScrollActivityChanged += OnListScrollActivityChanged;

        var settings = layoutSettings ?? LayoutSettings.Current;
        string layoutKey = temperatureComparison ? "TemperatureAnalysis" : "Main";
        var layout = new WindowLayoutPersistence(this, layoutKey, settings);
        layout.TrackTable("TestItems", DgTestItems);
        var savedColumns = settings.Get(layoutKey)?.Tables?.GetValueOrDefault("TestItems")?.Columns;
        if (savedColumns?.Any(c => c.Key == "Data.Focus.IsFocused") != true) FocusColumn.DisplayIndex = 0;
        if (savedColumns?.Any(c => c.Key == nameof(TestItemSummary.Wafer)) != true)
            DgTestItems.Columns.First(c => c.SortMemberPath == "Wafer").DisplayIndex =
                DgTestItems.Columns.First(c => c.SortMemberPath == "SiteSort").DisplayIndex + 1;
        if (savedColumns?.Any(c => c.Key == nameof(TestItemSummary.StepTemperature)) != true)
            StepTemperatureColumn.DisplayIndex = DgTestItems.Columns.First(c => c.SortMemberPath == "DisplayName").DisplayIndex + 1;
        if (savedColumns?.Any(c => c.Key == nameof(TestItemSummary.RunValue)) != true)
        {
            var anchor = temperatureComparison ? StepTemperatureColumn : DgTestItems.Columns.First(c => c.SortMemberPath == "Mean");
            RunValueColumn.DisplayIndex = anchor.DisplayIndex + 1;
            if (temperatureComparison)
                DgTestItems.Columns.First(c => c.SortMemberPath == "Unit").DisplayIndex = RunValueColumn.DisplayIndex + 1;
        }
        StepTemperatureColumn.Visibility = Visibility.Collapsed;
        layout.TrackColumns("ListAndCharts", MainListColumn, ChartsColumn);
        layout.TrackRows("HistogramAndScatter", HistogramRow, ScatterRow);
        settings.SaveFailed += OnLayoutSaveFailed;
        Closed += (_, _) =>
        {
            _closing = true;
            DetachManagedConfiguration();
            CloseValueFilter();
            _detailVersion++;
            _detailTimer.Stop();
            _filterTimer.Stop();
            _detailCancellation?.Cancel();
            _memoryReclaimer.Dispose();
            ClearDetail();
            ScatterPlot.ClearChipMarks();
            DgTestItems.ItemsSource = null;
            if (_summaryView != null) _summaryView.Filter = null;
            _summaryView = null;
            _currentItem = null;
            _summaries = [];
            _allItems = new();
            _deviceCount = 0;
            _data = new(); _scopeData = _scopeSource = null; _sampleRanges = _scopeRanges = Array.Empty<SampleRange>(); _sampleIncludedRecords = null;
            _sampleSBins = _scopeSBins = Array.Empty<string>();
            _sampleLocations = _scopeLocations = Array.Empty<SampleLocation>();
            _sampleFilterDraft = null;
            _sources.Clear();
            _datasetLease?.Dispose(); _datasetLease = null;
            _runIndex = -1;
            _runLookup = new([], 0);
            _comparisonLookup = null;
            DgTestItems.ScrollActivityChanged -= OnListScrollActivityChanged;
            settings.SaveFailed -= OnLayoutSaveFailed;
        };

        TextCompositionManager.AddPreviewTextInputStartHandler(this, (_, _) => _imeComposing = true);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(this, (_, e) =>
        {
            if (e.TextComposition != null && string.IsNullOrEmpty(e.TextComposition.CompositionText))
                _imeComposing = false;
        });
        TextCompositionManager.AddPreviewTextInputHandler(this, (_, _) =>
        {
            _imeComposing = false;
            if (!RunSelector.IsKeyboardFocusWithin) ScheduleFilter();
        });

        TryLoadDefaultConfig();
    }

    #region 配置加载

    private void OnLayoutSaveFailed(string message) => TxtStatus.Text = message;

    private void ApplyUiPreferences()
    {
        var preferences = _windowPreferences;
        DgTestItems.RowHeight = preferences.CompactTable ? 22 : 28;
        DgTestItems.FontSize = preferences.CompactTable ? 12 : 13;
        DgTestItems.ColumnHeaderHeight = preferences.ShowColumnFilters ? 44 : 28;
        DgTestItems.AlternatingRowBackground = preferences.AlternateRows
            ? (Brush)new BrushConverter().ConvertFromString("#F7F9FC")! : Brushes.Transparent;
        SetColumnSearchVisibility(preferences.ShowColumnFilters);
        Histogram.Colors = preferences.ChartColors;
        ScatterPlot.Colors = preferences.ChartColors;
        Histogram.SetFlatStack(preferences.FlatStack);
        ScatterPlot.SetFlatStack(preferences.FlatStack);
        ChkHistogramStack.ToolTip = preferences.FlatStack
            ? "依次选择测项，在同一坐标轴上用半透明颜色叠加。可在设置中切换三维堆叠。"
            : "依次选择测项，左键拖动旋转三维瀑布图。可在设置中切换二维堆叠。";
        ChkScatterStack.ToolTip = preferences.FlatStack
            ? "二维堆叠两个不同测项时，首项用左轴、第二项用右轴，两个中位数对齐在中线。其他情况共用纵轴。"
            : ChkHistogramStack.ToolTip;
        ApplyRunSelectionMode(preferences.RunSelection);
    }

    private void TryLoadDefaultConfig()
    {
        AppSettings.Load();
        WindowMessages.Current.Add(MessageKind.Warning, "默认设置", AppSettings.LoadNotice);

        string[] candidates =
        {
            AppSettings.LastConfigCopyPath,
            AppSettings.LastConfigCopyPath + ".bak",
            AppSettings.LastConfigPath ?? "",
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Configs", "config.ini"),
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.ini"),
            "config.ini",
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "last_analyzer_config.txt"),
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Configs", "analyzer_config.txt"),
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "analyzer_config.txt"),
            "analyzer_config.txt"
        };

        string? configError = null;
        foreach (var p in candidates)
        {
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
            {
                if (LoadConfig(p, remember: false))
                {
                    if (configError != null)
                        WindowMessages.Current.Add(MessageKind.Warning, "默认配置读取失败", configError + $"\n已改用 {p}。");
                    return;
                }
                configError ??= $"{p}\n{TxtStatus.Text}";
            }
        }

        UpdateWindowTitle();
        TxtStatus.Text = "请先加载配置文件";
        WindowMessages.Current.Add(MessageKind.Errors, "配置加载失败", configError);
    }

    private void Workspace_KeyDown(object sender, KeyEventArgs e)
    {
        if (_isBusy || e.IsRepeat) return;
        Button? action = (Keyboard.Modifiers, e.Key) switch
        {
            (ModifierKeys.Control, Key.O) => OpenDataButton,
            (ModifierKeys.Control | ModifierKeys.Shift, Key.O) => ImportDataButton,
            (ModifierKeys.Control, Key.OemComma) => SettingsButton,
            _ => null
        };
        if (action?.IsEnabled == true)
        {
            e.Handled = true;
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            var column = DgTestItems.Columns.First(c => c.SortMemberPath == "DisplayName");
            var search = FilterBox(column)!;
            if (search.IsEnabled && _windowPreferences.ShowColumnFilters && column.Visibility == Visibility.Visible)
            {
                DgTestItems.ScrollIntoView(null, column);
                search.BringIntoView();
                search.Focus();
                search.SelectAll();
            }
            else TxtStatus.Text = "请先显示 Test Item 列和表头筛选框，并清除此列的右键筛选。";
            e.Handled = true;
        }
    }

    private void Management_Click(object sender, RoutedEventArgs e)
    {
        var management = Application.Current.Windows.OfType<ProductManagementWindow>().FirstOrDefault();
        if (management == null) new ProductManagementWindow().Show();
        else
        {
            if (management.WindowState == WindowState.Minimized) management.WindowState = WindowState.Normal;
            management.Activate();
        }
    }

    private void BtnAbout_Click(object sender, RoutedEventArgs e)
        => IndependentWindow.Show(new AboutWindow());

    private void BtnMessageCenter_Click(object sender, RoutedEventArgs e) => MessageCenterWindow.ShowFor(this);

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        try
        {
            var source = _data;
            var originalConfig = _config;
            var link = _managedConfiguration;
            var product = link?.Read();
            var settings = product == null ? _config : ManagedAnalysisConfiguration.SettingsConfig(product, _sources);
            async Task ApplyDraft(AnalyzerConfig config, IReadOnlyDictionary<int, string> overrides)
            {
                EnsureWindowSource(source);
                if (!ReferenceEquals(_config, originalConfig))
                    throw new InvalidOperationException("当前分析配置已更新，请重新打开设置。");
                await ApplySettingsCore(config, overrides, link, product);
                source = _data;
                originalConfig = _config;
                product = link?.Read();
            }
            IndependentWindow.Show(new SettingsWindow(settings,
                config => ApplyDraft(config, new Dictionary<int, string>()),
                path => { EnsureWindowSource(source); return OpenCsvAsync(path); },
                _recentFiles, _uiPreferences, source, CancelOperation, _currentCsvPath,
                () => { if (!_closing) { _windowPreferences = _uiPreferences.Value; ApplyUiPreferences(); } },
                _windowPreferences, ApplyDraft, _sources.ToArray(), fixedTestMode: link != null,
                managedTestMode: link == null ? null : _config.TestMode));
        }
        catch (Exception ex) { TxtStatus.Text = "打开设置失败：" + ex.Message; }
    }

    private Task ApplySettings(AnalyzerConfig config) => ApplySettingsCore(config);

    private Task ApplySettingsCore(AnalyzerConfig config, IReadOnlyDictionary<int, string>? overrides = null,
        ManagedAnalysisConfiguration? link = null, ManagedProduct? original = null)
    {
        if (link != null && original != null)
        {
            if (!ReferenceEquals(link, _managedConfiguration) || ManagedAnalysisConfiguration.Key(link.Read()) != ManagedAnalysisConfiguration.Key(original))
                throw new InvalidOperationException("产品配置已更新，请重新打开设置。");
            var product = ManagedAnalysisConfiguration.Edit(original, config, _sources, overrides ?? new Dictionary<int, string>());
            return ApplyLinkedConfigurationAsync(link, product, original);
        }

        var sources = _sources.ToList();
        if (overrides != null)
            foreach (var (index, text) in overrides)
                sources[index] = sources[index] with { ConfigText = text };
        bool standalone = !_managedConfigLoaded;
        return CommitSettingsAsync(config, sources, _retestMode, standalone, null);
    }

    private async Task CommitSettingsAsync(AnalyzerConfig config, List<CsvImportSource> sources,
        RetestMode mode, bool standalone, Action? commit)
    {
        bool reload = !string.IsNullOrEmpty(_currentCsvPath) &&
            (SourceDefinitionsChanged(_sources, sources, _config, config)
             || (_sources.Count == 0 && ConfigLoader.CsvDefinitionChanged(_config, config)));
        async Task ApplyAsync()
        {
            var data = reload ? await ReadImportAsync(() => sources.Count > 0
                ? DatasetService.LoadSources(sources, config) : DataFileService.Parse(_currentCsvPath, config)) : _data;
            var oldMode = _retestMode;
            _retestMode = mode;
            bool committed = false;
            try
            {
                var prepared = await PrepareAnalysisAsync(data, config);
                AnalysisOperation.CheckCancellation();
                _operationCommitting = true;
                BtnCancelOperation.IsEnabled = false;
                commit?.Invoke();
                if (standalone)
                {
                    await Task.Run(() => AppSettings.SaveConfig(config));
                    _lastConfigPath = AppSettings.LastConfigCopyPath;
                }
                _sources = sources;
                _config = config;
                LstRetestMode.SelectedIndex = (int)mode;
                UpdateConfigInfo();
                CommitAnalysis(data, prepared);
                committed = true;
                TxtStatus.Text = reload ? "配置已保存，已重新解析并计算" : "配置已保存，已重新计算";
                if (reload) PostImportNotices(_data);
                else PostRetestIdentityNotice(_data);
            }
            finally { if (!committed) _retestMode = oldMode; }
        }
        if (reload) await RunImportAsync(ApplyAsync);
        else await RunBusyAsync(ApplyAsync);
    }

    private static bool SourceDefinitionsChanged(IReadOnlyList<CsvImportSource> before, IReadOnlyList<CsvImportSource> after,
        AnalyzerConfig previous, AnalyzerConfig next)
    {
        if (before.Count != after.Count) return true;
        for (int i = 0; i < before.Count; i++)
        {
            var a = before[i];
            var b = after[i];
            if (a with { ConfigText = "" } != b with { ConfigText = "" }) return true;
            if (ConfigLoader.CsvDefinitionChanged(
                a.ConfigText.Length == 0 ? previous : ConfigLoader.Parse(a.ConfigText),
                b.ConfigText.Length == 0 ? next : ConfigLoader.Parse(b.ConfigText))) return true;
        }
        return false;
    }

    private void UpdateWindowTitle()
    {
        string configName = string.IsNullOrWhiteSpace(_config.ConfigFileName) ? "未加载配置" : _config.ConfigFileName;
        Title = $"CSV Analyzer · V2.1.18 | 当前数据：{_currentDataName} | 配置：{configName}";
    }

    private void UpdateConfigInfo()
    {
        UpdateWindowTitle();
        Histogram.ShowCumulativePercentage = _config.ShowCumulativePercentage;
        UpdateRetestControls();
        TxtBottomInfo.Text = $"测项名称行 {string.Join(",", CsvText.NameRows(_config))}   ·   数据起始行 {_config.DataStartRow}   ·   测项起始列 {_config.TestItemStartColumn}";
        CmbBinMode.SelectedIndex = _config.BinMode.ToUpperInvariant() switch
        {
            "SPEC" or "SPECZONE" => 1,
            "MEAN" or "MEANCENTERED" or "MEDIAN" or "MEDIANCENTERED" => 2,
            _ => 0
        };
    }

    private void UpdateRetestControls()
    {
        bool comparison = _data.Temperatures != null;
        if (comparison || _config.PreferGoodRetest) _retestMode = comparison ? RetestMode.All : RetestMode.Last;
        BtnRetestCompare.IsEnabled = !comparison && _data.Records.Count > 0;
        BtnRetestCompare.IsChecked = Retests != null;
        LstRetestMode.SelectedIndex = Retests != null ? -1 : (int)_retestMode;
        LstRetestMode.IsEnabled = !comparison && !_config.PreferGoodRetest;
        LstRetestMode.ToolTip = comparison ? "跨温合并已按管理规则逐步选定记录，各步骤互不覆盖。" :
            _config.PreferGoodRetest ? "良品优先已启用；在设置中取消后可选择首测或全部记录作对照。" : "默认按最新复测；可选择其他口径作对照。";
        ImportDataButton.IsEnabled = !comparison;
    }

    private bool LoadConfig(string path, bool remember = false)
    {
        try
        {
            _config = ConfigLoader.Load(path);
            _lastConfigPath = path;
            UpdateConfigInfo();
            TxtStatus.Text = $"配置已加载 | 编码={_config.EncodingName} 分隔符='{_config.Delimiter}'";

            if (remember)
            {
                AppSettings.SaveLastConfig(path);
                TxtStatus.Text += "  | 已保存为默认配置";
            }
            return true;
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "配置加载失败：" + ex.Message;
            return false;
        }
    }

    #endregion

    #region 打开 CSV

    private async void BtnOpenCsv_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var dlg = new OpenFileDialog
        {
            Filter = DataFileService.OpenFilter,
            Title = "打开 CSV / STDF / Excel / ZIP / TAR（支持批量选择）",
            Multiselect = true
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            await OpenSelectedFilesAsync(dlg.FileNames);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            WindowMessages.Current.Add(MessageKind.Errors, "数据解析失败", OpenFailureReport.Describe(ex, dlg.FileNames));
            TxtStatus.Text = "数据解析失败";
        }
    }

    private async Task OpenCsvAsync(string path)
    {
        if (_isBusy) throw new InvalidOperationException("正在处理数据，请稍后重试。");
        await OpenSelectedFilesAsync(new[] { path });
    }

    private async Task OpenDataAsync(string path, StdfImportMode mode, CsvImportSource? selected = null)
    {
        if (_isBusy) throw new InvalidOperationException("正在处理数据，请稍后重试。");
        if (!File.Exists(path)) throw new FileNotFoundException("找不到数据文件：" + path);
        selected ??= new(path, StdfMode: mode);
        if (!_managedConfigLoaded && string.IsNullOrEmpty(_lastConfigPath) && await Task.Run(() => DataFileService.NeedsLayout(selected)))
            throw new InvalidOperationException("CSV / Excel 需要先在设置中加载行列配置；STDF 可直接打开。");
        await RunImportAsync(async () =>
        {
            TxtStatus.Text = "正在导入文件…";
            var result = await ReadImportAsync(() => DataFileService.Parse(path, _config, stdfMode: mode,
                archiveEntry: selected.ArchiveEntry, worksheet: selected.Worksheet));
            var prepared = await PrepareAnalysisAsync(result, _config);
            ResetColumnFilters();
            CommitAnalysis(result, prepared);
            if (_managedConfiguration != null) DetachManagedConfiguration();
            _sources = new List<CsvImportSource> { selected };
            _currentCsvPath = path;
            _currentDataName = ImportContainerService.DisplayName(selected);
            UpdateWindowTitle();
            TxtStatus.Text = _recentFiles.RememberCsv(path) ? "解析完成" : "解析完成（最近文件记录未能保存）";
            if (result.SourceDescription.Length > 0) TxtStatus.Text += " | " + result.SourceDescription;
            PostImportNotices(_data);
        });
    }

    #endregion

    public async Task OpenManagedFileAsync(string path, AnalyzerConfig config, StdfImportMode mode, RetestMode retestMode)
    {
        if (_isBusy) throw new InvalidOperationException("正在处理数据。");
        var previousConfig = _config; var previousMode = _retestMode; bool previousManaged = _managedConfigLoaded;
        _config = ConfigLoader.Parse(ConfigLoader.Serialize(config), config.ConfigFileName);
        _managedConfigLoaded = true;
        _retestMode = retestMode; LstRetestMode.SelectedIndex = (int)retestMode;
        UpdateConfigInfo();
        try { await OpenDataAsync(path, mode); }
        catch
        {
            _config = previousConfig; _retestMode = previousMode; _managedConfigLoaded = previousManaged;
            LstRetestMode.SelectedIndex = (int)previousMode; UpdateConfigInfo(); throw;
        }
    }

    public async Task OpenManagedFilesAsync(IReadOnlyList<CsvImportSource> sources, AnalyzerConfig config, RetestMode retestMode)
    {
        if (_isBusy) throw new InvalidOperationException("正在处理数据。");
        if (sources.Count == 0) throw new InvalidOperationException("未选择数据文件。");
        await RunImportAsync(async () =>
        {
            var activeConfig = ConfigLoader.Parse(ConfigLoader.Serialize(config), config.ConfigFileName);
            var result = await ReadImportAsync(() => DatasetService.LoadSources(sources, activeConfig));
            var oldRetestMode = _retestMode;
            _retestMode = retestMode;
            PreparedAnalysis prepared;
            try { prepared = await PrepareAnalysisAsync(result, activeConfig); }
            catch { _retestMode = oldRetestMode; throw; }
            _config = activeConfig; _managedConfigLoaded = true;
            LstRetestMode.SelectedIndex = (int)retestMode;
            ResetColumnFilters();
            CommitAnalysis(result, prepared);
            _sources = sources.ToList(); _currentCsvPath = sources[0].Path;
            _currentDataName = sources.Count == 1 ? ImportContainerService.DisplayName(sources[0]) : $"整合数据（{sources.Count} 个文件 / {result.Wafers.Count} 个 wafer）";
            UpdateConfigInfo();
            TxtStatus.Text = "已按登记顺序打开，保留全部原始测试记录；复测显示沿用产品设置。";
            PostImportNotices(_data);
        });
    }

    private async void BtnImportData_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (_data.Temperatures != null)
        { TxtStatus.Text = "请先在数据管理登记新数据所属的步骤，再重新扫描跨温组合。"; return; }
        if (_data.Records.Count == 0)
        { BtnOpenCsv_Click(sender, e); return; }
        var file = new OpenFileDialog { Filter = DataFileService.OpenFilter, Title = "选择要追加的数据（支持多选 / 批量导入）", Multiselect = true };
        if (file.ShowDialog(this) != true) return;
        var source = _data;
        try
        {
            var selected = await ImportSourceSelection.SelectAsync(file.FileNames);
            if (selected == null) return;
            EnsureWindowSource(source);
            var choices = new ImportDataWindow(selected, _data.Wafers);
            if (!await IndependentWindow.ShowAsync(choices)) return;
            EnsureWindowSource(source);
            var mode = _windowPreferences.DefaultStdfMode;
            var sources = choices.SelectedSources.Select(selected => selected with { Options = choices.Options, StdfMode = mode }).ToArray();
            await AppendFilesAsync(sources);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            WindowMessages.Current.Add(MessageKind.Errors, "导入失败", OpenFailureReport.Describe(ex, file.FileNames));
            TxtStatus.Text = "导入失败";
        }
    }

    private AnalyzerExportSelection CaptureExportSelection()
    {
        var matches = BuildColumnFilter();
        int step = _currentItem?.StepIndex ?? 0;
        return new(ActiveStepData, matches == null ? null : _summaries
            .Where(summary => summary.Data.StepIndex == step && matches(summary))
            .Select(summary => new ExportTestScope(summary.Data.Id,
                summary.SiteFilter, summary.IsWaferCombined ? null : summary.Wafer)).ToArray());
    }

    private async void BtnExportData_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var selection = CaptureExportSelection();
        var availableWafers = selection.Wafers();
        if (availableWafers.Length == 0)
        { MessageBox.Show("没有可导出的数据，请先清除列筛选或调整样品筛选。", "导出数据", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var config = ConfigLoader.Parse(ConfigLoader.Serialize(_config));
        using var lease = new DatasetLease(_runLookup.Stores);
        var options = new ExportDataWindow(availableWafers, config.OutlierSigma, retestMode: ActiveStepMode);
        options.ShowTestScope(selection);
        if (ActiveData.Temperatures != null || Retests != null) options.Title += " · " + CurrentStepLabel.Text;
        if (!await IndependentWindow.ShowAsync(options, keepOpenOnAccept: true)) return;
        var wafers = options.SelectedWafers;
        var mode = options.Mode;
        var outlierSigma = options.OutlierSigma;
        bool failOnly = options.FailChipsOnly;
        bool includeAllTests = options.IncludeAllCsvTests;
        var file = new SaveFileDialog { Filter = failOnly ? "Excel 文件 (*.xlsx)|*.xlsx" : "CSV 文件 (*.csv)|*.csv",
            DefaultExt = failOnly ? ".xlsx" : ".csv", AddExtension = true,
            FileName = failOnly ? "Fail芯片数据.xlsx" : "integrated.csv", Title = "导出数据" };
        if (file.ShowDialog(options) != true) { options.Close(); return; }
        var exporting = IndependentOperationWindow.RunAsync("导出数据", async () =>
        {
            var scope = await Task.Run(() => selection.Prepare(wafers, includeAllTests));
            if (failOnly)
            {
                var exported = await Task.Run(() => FailChipXlsxService.Save(file.FileName, scope.Data, config, scope.Wafers, mode, outlierSigma, fullHistory: selection.Source));
                return $"已导出 2 个工作表，{scope.Data.Items.Count:N0} 个测项，{exported.FailChips} 颗 Fail 芯片、{exported.RetestGoodChips} 颗复测良品芯片，共 {exported.Records} 条记录。\n{file.FileName}";
            }
            int count = await Task.Run(() => IntegratedCsvService.Save(file.FileName, scope.Data, scope.Wafers, mode, outlierSigma, config, history: selection.Source));
            return $"已导出 {scope.Data.Items.Count:N0} / {selection.Source.Items.Count:N0} 个测项，{scope.Wafers.Length} 个 wafer，{count:N0} 条测试记录（含异常原文）。\n{file.FileName}";
        });
        options.Close();
        await exporting;
    }

    private async void BtnExportReport_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var selection = CaptureExportSelection();
        var availableWafers = selection.Wafers();
        if (availableWafers.Length == 0)
        { MessageBox.Show("没有可导出的数据，请先打开文件或调整数据筛选。", "导出报告", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var selectedTests = selection.TestScopes?.Select(scope => scope.ItemId).ToHashSet(StringComparer.Ordinal);
        var focused = selection.Source.Items.Where(i => i.Focus.IsFocused && (selectedTests == null || selectedTests.Contains(i.Id))).Select(i => i.Id).ToArray();
        var config = ConfigLoader.Parse(ConfigLoader.Serialize(_config));
        var dataName = _currentDataName + (ActiveData.Temperatures != null || Retests != null ? " · " + CurrentStepLabel.Text : "") +
            (SampleFilterCount > 0 || selection.TestScopes != null ? "（已应用筛选）" : "");
        var histogramSize = ReportChartSize(Histogram, _histogramImageSize);
        var chartColors = _windowPreferences.ChartColors;
        bool histogramShowBinCounts = Histogram.ShowBinCounts;
        bool histogramAutoLogFrequency = Histogram.AutoLogFrequency;
        bool histogramShowPercentage = Histogram.ShowPercentage;
        var scatterSize = ReportChartSize(ScatterPlot, _scatterImageSize);
        using var lease = new DatasetLease(_runLookup.Stores);
        var options = new ExportDataWindow(availableWafers, config.OutlierSigma, report: true,
            histogramMode: _binMode, combineSites: _combineSites, focusedCount: focused.Length,
            combineWafers: _combineWafers, scatterOrder: _scatterOrder,
            scatterUseLimitRange: ScatterPlot.UseLimitRange, retestMode: ActiveStepMode);
        options.ShowTestScope(selection);
        if (ActiveData.Temperatures != null || Retests != null) options.Title += " · " + CurrentStepLabel.Text;
        if (!await IndependentWindow.ShowAsync(options, keepOpenOnAccept: true)) return;
        var file = new SaveFileDialog { Filter = "Excel 报告 (*.xlsx)|*.xlsx", DefaultExt = ".xlsx", AddExtension = true,
            FileName = "测试分析报告.xlsx", Title = "导出 XLSX 报告" };
        if (file.ShowDialog(options) != true) { options.Close(); return; }
        var report = new XlsxReportOptions(options.SelectedWafers, options.Mode, options.OutlierSigma,
            options.HistogramMode, options.CombineSites, focused, options.ShowBinNumbers, options.ShowSiteBorders,
            options.CombineWafers, options.ScatterOrder,
            histogramSize, scatterSize,
            options.ScatterUseLimitRange, histogramShowBinCounts, histogramAutoLogFrequency, histogramShowPercentage,
            selection.TestScopes) { Colors = chartColors };
        var exporting = IndependentOperationWindow.RunAsync("导出 XLSX 报告", async () =>
        {
            var scope = await Task.Run(() => selection.Prepare(report.Wafers.ToArray()));
            var reportFocus = focused;
            if (scope.Data.Items.Count < selection.Source.Items.Count)
            {
                var exportedTests = scope.Data.Items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
                reportFocus = focused.Where(exportedTests.Contains).ToArray();
            }
            await XlsxReportService.SaveAsync(file.FileName, scope.Data, config, report with { Wafers = scope.Wafers, FocusedItemIds = reportFocus, History = selection.Source }, dataName);
            return $"报告已导出：4 个工作表，{reportFocus.Length} 个关注测项。\n{file.FileName}";
        });
        options.Close();
        await exporting;
    }

    #region 测试项列表 / Combine Site / 列头筛选

    private async void BtnCombineSite_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        bool previous = _combineSites;
        _combineSites = BtnCombineSite.IsChecked == true;
        try { await RunBusyAsync(RefreshTestItemList); }
        catch (Exception ex)
        {
            _combineSites = previous; BtnCombineSite.IsChecked = previous;
            if (ex is not OperationCanceledException) MessageBox.Show(ex.Message, "重算失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void RetestMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || _isBusy || LstRetestMode.SelectedIndex < 0) return;
        var mode = (RetestMode)LstRetestMode.SelectedIndex;
        if (mode == _retestMode && Retests == null) return;
        BtnRetestCompare.IsChecked = false;
        await ChangeRetestModeAsync(mode);
    }

    private async void RetestCompare_Click(object sender, RoutedEventArgs e)
    {
        if (!_isBusy) await ChangeRetestModeAsync(_retestMode);
    }

    private async Task ChangeRetestModeAsync(RetestMode mode)
    {
        var previous = _retestMode;
        _retestMode = mode;
        try { await RunBusyAsync(RefreshTestItemList); }
        catch (Exception ex)
        {
            _retestMode = previous;
            UpdateRetestControls();
            if (ex is not OperationCanceledException) MessageBox.Show(ex.Message, "重算失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnCombineWafer_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        bool previous = _combineWafers;
        _combineWafers = BtnCombineWafer.IsChecked == true;
        try { await RunBusyAsync(RefreshTestItemList); }
        catch (Exception ex)
        {
            _combineWafers = previous; BtnCombineWafer.IsChecked = previous;
            if (ex is not OperationCanceledException) MessageBox.Show(ex.Message, "重算失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private sealed record PreparedAnalysis(List<TestItemData> Items, List<string> Sites, IReadOnlyList<TestItemSummary> Summaries,
        CsvParseResult Source, CsvParseResult Scope, IReadOnlyList<SampleRange> Ranges, SampleMatchMode Match, IReadOnlyList<string> SBins,
        IReadOnlyList<SampleLocation> Locations, RunLookup? NewRunLookup, RunLookup? ComparisonLookup, HashSet<CsvRecord>? IncludedRecords, int RunRow);

    private Task<PreparedAnalysis> PrepareAnalysisAsync(CsvParseResult data, AnalyzerConfig config)
    {
        var currentSource = _data;
        var currentLookup = _runLookup;
        int currentRun = _runIndex;
        var runMode = _runSelectionMode;
        var scopeSource = _scopeSource;
        var mode = data.Temperatures != null ? RetestMode.All : config.PreferGoodRetest ? RetestMode.Last : _retestMode;
        string definition = RetestPreference.Signature(config);
        bool combine = _combineSites;
        bool combineWafers = _combineWafers;
        bool sameSource = ReferenceEquals(data, currentSource);
        bool compare = sameSource && data.Temperatures == null && BtnRetestCompare.IsChecked == true;
        var currentComparison = _comparisonLookup;
        var ranges = sameSource ? _sampleRanges.ToArray() : Array.Empty<SampleRange>();
        var match = sameSource ? _sampleMatch : SampleMatchMode.Intersection;
        var sBins = sameSource ? _sampleSBins : Array.Empty<string>();
        var locations = sameSource ? _sampleLocations : Array.Empty<SampleLocation>();
        var cachedScope = ReferenceEquals(data, scopeSource) && _scopeRetestDefinition == definition && _scopeMode == mode &&
            _scopeMatch == match && _scopeRanges.SequenceEqual(ranges) && _scopeSBins.SequenceEqual(sBins) &&
            _scopeLocations.SequenceEqual(locations) ? _scopeData : null;
        return Task.Run(() =>
        {
            using var progress = ImportProgress.Stage(.85, .99, "计算统计");
            AnalysisOperation.CheckCancellation();
            using (ImportProgress.Stage(0, .1, "匹配芯片身份"))
                if (data.Temperatures == null) data = RetestIdentityService.Prepare(data, config);
            CsvParseResult scope;
            using (ImportProgress.Stage(.1, .3, "筛选数据"))
                scope = ReferenceEquals(data, scopeSource) && cachedScope != null ? cachedScope :
                    SampleFilterService.Apply(data, ranges, mode, match, config, sBins, locations);
            HashSet<CsvRecord>? included = null;
            if (!ReferenceEquals(scope, data))
            {
                included = new(scope.Records.Count);
                foreach (var record in scope.Records)
                {
                    AnalysisOperation.CheckCancellation();
                    included.Add(record);
                }
            }
            List<TestItemData> items;
            RunLookup? comparisonLookup = null;
            using (ImportProgress.Stage(.3, .65, "整理复测记录"))
            {
                if (compare)
                {
                    if (ReferenceEquals(scope, cachedScope)) comparisonLookup = currentComparison;
                    if (comparisonLookup == null)
                    {
                        var retests = RetestComparison.Build(data, included);
                        comparisonLookup = RunLookup.Build(retests.Runs, retests);
                    }
                    items = comparisonLookup.Comparison!.Items;
                }
                else items = DatasetService.SelectRetests(scope, mode, config).Items;
            }
            List<string> sites;
            IReadOnlyList<TestItemSummary> summaries;
            using (ImportProgress.Stage(.65, .95, "生成测试项统计"))
            {
                sites = SummaryService.CollectSites(scope.Items, scope.Records);
                summaries = SummaryService.Build(items, sites, scope.Wafers, combine, combineWafers, config);
                ImportProgress.Report(1, true);
            }
            using (ImportProgress.Stage(.95, 1, "准备 Run 索引"))
            {
                var lookup = ReferenceEquals(currentSource, data) ? null : RunLookup.Build(data);
                AnalysisOperation.CheckCancellation();
                var runs = comparisonLookup?.Comparison?.Runs ?? data;
                var navigation = comparisonLookup ?? lookup ?? currentLookup;
                int row = lookup == null && currentComparison == comparisonLookup ? currentRun : FirstRun(runs, navigation, runMode);
                SetRunValues(summaries, runs, navigation, row, included, AnalysisOperation.Token);
                return new PreparedAnalysis(items, sites, summaries, data, scope, ranges, match, sBins, locations, lookup, comparisonLookup, included, row);
            }
        });
    }

    private async Task RefreshTestItemList()
    {
        var prepared = await PrepareAnalysisAsync(_data, _config);
        CommitAnalysis(_data, prepared);
    }

    private void CommitAnalysis(CsvParseResult data, PreparedAnalysis prepared)
    {
        using var progress = ImportProgress.Stage(.99, 1, "更新界面");
        AnalysisOperation.CheckCancellation();
        data = prepared.Source;
        string? keepName = _currentItem?.DisplayName;
        string? keepSite = _combineSites ? null : _currentSite;
        string? keepWafer = _combineWafers ? null : _currentWafer;
        ClearDetail();
        if (prepared.NewRunLookup is { } lookup)
        {
            _sampleFilterDraft = null;
            var lease = new DatasetLease(lookup.Stores);
            var previousLease = _datasetLease;
            _datasetLease = lease;
            previousLease?.Dispose();
            ScatterPlot.ClearChipMarks();
        }
        _data = data;
        bool showStep = data.Items.Any(item => item.StepTemperature.Length > 0);
        StepTemperatureColumn.Visibility = showStep ? Visibility.Visible : Visibility.Collapsed;
        if (prepared.NewRunLookup != null)
        {
            _columnValueFilters.Remove(nameof(TestItemSummary.StepTemperature));
            ColumnSearch(nameof(TestItemSummary.StepTemperature)).Enable(false);
            FilterBox(StepTemperatureColumn)?.Clear();
            UpdateValueFilterHeaders();
        }
        _sampleRanges = prepared.Ranges;
        _scopeData = prepared.Scope;
        _scopeSource = data; _scopeMode = _retestMode; _scopeRetestDefinition = RetestPreference.Signature(_config); _scopeRanges = prepared.Ranges;
        _sampleMatch = _scopeMatch = prepared.Match;
        _sampleSBins = _scopeSBins = prepared.SBins;
        _sampleLocations = _scopeLocations = prepared.Locations;
        _sampleIncludedRecords = prepared.IncludedRecords;
        TxtSampleFilterAction.Text = SampleFilterCount == 0 ? "数据筛选" : $"数据筛选（{SampleFilterCount}）";
        _allItems = prepared.Items;
        _deviceCount = prepared.ComparisonLookup?.Comparison?.Runs.Records.Count ?? prepared.Scope.DeviceCount;
        _allSites = prepared.Sites;
        _summaries = prepared.Summaries;
        InitializeRun(prepared.NewRunLookup, prepared.ComparisonLookup, prepared.RunRow);
        UpdateRetestControls();
        TemperatureScope.Visibility = data.Temperatures == null && Retests == null ? Visibility.Collapsed : Visibility.Visible;
        ComparisonTitle.Text = Retests != null ? "复测对比" : "跨温合并";
        ComparisonHint.Text = Retests != null
            ? "re0 为复测芯片的首测，re1 起为各轮复测。Run 和散点按芯片对齐，缺测留空。晶圆图、统计和导出跟随所选轮次"
            : "Run 按芯片对齐，未测显示「-」。晶圆图、BIN 统计、晶圆表、预测和导出跟随所选行的步骤";
        ApplySearchFilter(keepName, keepSite, keepWafer);
        CurrentStepLabel.Text = ActiveStepLabel;
        UpdateBottomInfo();
        ScheduleDetail();
    }

    private async Task RunBusyAsync(Func<Task> operation)
    {
        if (_isBusy) throw new InvalidOperationException("正在处理，请稍后再试。");
        using var cancellation = new CancellationTokenSource();
        _operationCancellation = cancellation;
        _operationCommitting = false;
        using var scope = new AnalysisOperation(cancellation.Token);
        SetBusy(true);
        try
        {
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
            await operation();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { TxtStatus.Text = "已取消，保留上次有效结果。"; throw; }
        finally
        {
            _operationCancellation = null;
            _operationCommitting = false;
            SetBusy(false); _memoryReclaimer.Request();
            if (_closeAfterOperation) _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(Close));
            else QueueManagedRefresh();
        }
    }

    private void CancelOperation()
    {
        if (_operationCommitting) { TxtStatus.Text = "正在完成配置保存…"; return; }
        _operationCancellation?.Cancel();
        BtnCancelOperation.IsEnabled = false;
        TxtStatus.Text = _closeAfterOperation ? "正在停止处理并关闭…" : "正在取消，保留上次结果…";
    }
    private void CancelOperation_Click(object sender, RoutedEventArgs e) => CancelOperation();

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        BusyIndicator.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        MainToolbar.IsEnabled = MainContent.IsEnabled = !busy;
        BtnCancelOperation.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BtnCancelOperation.IsEnabled = busy;
        if (busy)
        {
            EndHistogramDrag();
            CloseValueFilter();
            _detailVersion++;
            _detailTimer.Stop();
            _detailCancellation?.Cancel();
        }
        else if (_currentItem != null) ScheduleDetail();
    }

    private void ScheduleFilter()
    {
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    private void CloseValueFilter()
    {
        if (_valueFilterPopup != null) _valueFilterPopup.IsOpen = false;
        _valueFilterPopup = null;
    }

    private void TestItems_HeaderRightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Right) return;
        DependencyObject? node = e.OriginalSource as DependencyObject;
        while (node != null && node is not DataGridColumnHeader)
            node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        if (_isBusy || node is not DataGridColumnHeader { Column: { } column } header || FilterKey(column) is not { } key) return;
        e.Handled = true;
        OpenValueFilter(header, column, key);
    }

    private void OpenValueFilter(FrameworkElement target, DataGridColumn column, string key)
    {
        CloseValueFilter();
        string title = column.Header is Panel panel ? panel.Children.OfType<TextBlock>().FirstOrDefault()?.Text ?? key : key;
        _columnValueFilters.TryGetValue(key, out var selected);
        var matches = BuildColumnFilter(key);
        var candidates = matches == null ? _summaries : _summaries.Where(matches);
        var popup = new ColumnValueFilterPopup(title, candidates.Select(s => ColumnText(s, key)), selected, values =>
        {
            if (values == null) _columnValueFilters.Remove(key);
            else _columnValueFilters[key] = values;
            UpdateValueFilterHeaders();
            ScheduleFilter();
        }, filterHint: "候选值已按其他列筛选；应用后接管此列搜索", restrictedCandidates: matches != null) { PlacementTarget = target };
        popup.Closed += (_, _) => { if (ReferenceEquals(_valueFilterPopup, popup)) _valueFilterPopup = null; };
        _valueFilterPopup = popup;
        popup.IsOpen = true;
    }

    private void HeaderFilter_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is TextBox tb && !tb.IsKeyboardFocusWithin)
        {
            tb.Focus();
            e.Handled = true;
        }
    }

    private void ApplySearchFilter(string? keepName = null, string? keepSite = null, string? keepWafer = null)
    {
        string? keepId = _currentItem?.Id;
        if (_summaryView == null || !ReferenceEquals(_summaryView.SourceCollection, _summaries))
        {
            if (_summaryView != null) _summaryView.Filter = null;
            _summaryView = new ListCollectionView((System.Collections.IList)_summaries);
            DgTestItems.ItemsSource = _summaryView;
        }

        var view = _summaryView;
        if (view != null)
        {
            var matches = BuildColumnFilter();
            view.Filter = matches == null ? null : o => o is TestItemSummary s && matches(s);
        }

        int filterCount = _columnValueFilters.Count + _columnFilters.Values.Count(c => c.IsSearchActive);
        ClearColumnsButton.Visibility = filterCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearColumnsButton.Content = $"清除列筛选 ({filterCount})";
        int visible = DgTestItems.Items.Count;
        TxtVisibleRows.Text = filterCount == 0 ? $"{visible:N0} 行" : $"{visible:N0} / {_summaries.Count:N0} 行";
        EmptyTable.Visibility = visible == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool loaded = _data.Records.Count > 0 || _data.Items.Count > 0;
        EmptyOpenButton.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
        bool noRetests = Retests is { Parts.Count: 0 };
        EmptyTableTitle.Text = !loaded ? "打开测试数据" : noRetests ? "当前范围没有复测芯片" : filterCount > 0 ? "没有符合列筛选的测试项" : "当前范围没有测试项";
        EmptyTableHint.Text = !loaded ? "支持 CSV、STDF、Excel 和压缩包，可多选文件" : noRetests
            ? "确认芯片身份设置和数据筛选，或再次点击「复测对比」返回原口径" : filterCount > 0
            ? "修改表头条件，或点击上方的“清除列筛选”" : "请检查复测口径、样品筛选和解析设置";

        TestItemSummary? match = null;
        int matchScore = -1;
        if (!string.IsNullOrEmpty(keepName) && view != null)
        {
            foreach (TestItemSummary s in view)
            {
                if (s.Data.Id == keepId && s.SiteFilter == keepSite && s.Data.StepIndex == (_currentItem?.StepIndex ?? 0) &&
                    (s.IsWaferCombined ? null : s.Wafer) == keepWafer)
                {
                    match = s;
                    break;
                }
                if (s.DisplayName == keepName || s.Data.Id == keepId)
                {
                    int score = (s.Data.Id == keepId ? 4 : 0) + (s.SiteFilter == keepSite ? 1 : 0) + ((s.IsWaferCombined ? null : s.Wafer) == keepWafer ? 2 : 0);
                    if (score > matchScore) { match = s; matchScore = score; }
                }
            }
        }

        if (match != null)
        {
            if (!ReferenceEquals(DgTestItems.SelectedItem, match))
                DgTestItems.SelectedItem = match;
        }
        else if (view != null && !view.IsEmpty && DgTestItems.SelectedItem == null)
        {
            view.MoveCurrentToFirst();
        }
    }

    // Snapshot the active rules once per refresh, checklist or export. Run/Focus
    // values remain live; numeric comparisons use the unrounded value directly.
    private Func<TestItemSummary, bool>? BuildColumnFilter(string? exceptColumn = null)
    {
        var choices = _columnValueFilters.Where(pair => pair.Key != exceptColumn).ToArray();
        var searches = _columnFilters.Where(pair => pair.Key != exceptColumn && pair.Value.IsSearchActive)
            .Select(pair => (pair.Key, pair.Value.Rule)).ToArray();
        if (choices.Length == 0 && searches.Length == 0) return null;

        return summary =>
        {
            foreach (var (key, values) in choices)
                if (!values.Contains(ColumnText(summary, key))) return false;
            foreach (var (key, rule) in searches)
                if (!rule.Matches(rule.NeedsText ? ColumnText(summary, key) : "", ColumnNumber(summary, key))) return false;
            return true;
        };
    }

    private static string ColumnText(TestItemSummary s, string key) => key switch
    {
        "Focus" => s.Data.Focus.IsFocused ? "1" : "0",
        "TestNumber" => s.TestNumber,
        "DisplayName" => s.DisplayName ?? "",
        "StepTemperature" => s.StepTemperature,
        "Site" => s.Site ?? "",
        "Wafer" => s.Wafer ?? "",
        "SBin" => s.SBin ?? "",
        "HBin" => s.HBin ?? "",
        "Unit" => s.Unit ?? "",
        "Lsl" => s.LslText ?? "",
        "Usl" => s.UslText ?? "",
        "Count" => s.Count.ToString(),
        "Fails" => s.Fails.ToString(),
        "Max" => s.Max?.ToString("G6") ?? "-",
        "Min" => s.Min?.ToString("G6") ?? "-",
        "Eorr" => s.Eorr.ToString(),
        "SiteSigma" => s.SiteSigma?.ToString("G6") ?? "-",
        "Mean" => s.Mean.ToString("G6"),
        "RunValue" => s.RunValue?.ToString("G9") ?? "-",
        "Median" => s.Median?.ToString("G6") ?? "-",
        "Sigma" => s.Sigma.ToString("G6"),
        "RobustMean" => s.RobustMean?.ToString("G6") ?? "-",
        "RobustSigma" => s.RobustSigma?.ToString("G6") ?? "-",
        "Cpk" => s.Cpk.HasValue ? s.Cpk.Value.ToString("F3") : "-",
        "InSpec" => s.InSpecPercent.ToString("F1"),
        _ => ""
    };

    private void UpdateBottomInfo()
    {
        if (Retests is { Parts.Count: 0 }) { TxtBottomInfo.Text = "复测对比 | 当前范围没有复测芯片"; return; }
        if (_allItems.Count == 0) return;
        TxtBottomInfo.Text =
            $"测试项 {_allItems.Count} 个 | Site {_allSites.Count} 个 | Wafer {ActiveData.Wafers.Count} 个 | 表格 {_summaries.Count} 行 | 唯一芯片 {_deviceCount} 颗" +
            (Retests != null ? $" | 复测对比 re0–re{Retests.Parts.Count - 1}" : _config.PreferGoodRetest ? " | 良品优先" : "") +
            (SampleFilterCount > 0 ? $" | 筛选记录 {ActiveData.Records.Count:N0}/{_data.Records.Count:N0}" : "");
    }

    #endregion

    #region 选中测试项 / 直方图 / 散点图

    private void DgTestItems_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DgTestItems.SelectedItem is TestItemSummary summary)
        {
            string? wafer = summary.IsWaferCombined ? null : summary.Wafer;
            if (ReferenceEquals(_currentItem, summary.Data) && _currentSite == summary.SiteFilter && _currentWafer == wafer)
                return;

            _currentItem = summary.Data;
            CurrentStepLabel.Text = ActiveStepLabel;
            _currentSite = summary.SiteFilter;
            _currentWafer = wafer;
            ResetHistogramRange();
            ScheduleDetail();
        }
        else
        {
            _currentItem = null;
            CurrentStepLabel.Text = ActiveStepLabel;
            ClearDetail();
        }
    }

    private void CmbBinMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int mode = CmbBinMode.SelectedIndex;
        if (mode < 0) return;
        if (_binMode != mode) ResetHistogramRange();
        _binMode = mode;
        _config.BinMode = _binMode switch { 1 => "SpecZone", 2 => "MedianCentered", _ => "Fixed" };
        ScheduleDetail();
    }

    private void Histogram_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;
        e.Handled = ChangeHistogramRange(_histogramRangeScale * Math.Pow(1.2, -e.Delta / 120.0));
    }

    private void Histogram_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            EndHistogramDrag();
            e.Handled = UpdateHistogramRange(1, 0);
        }
        else e.Handled = BeginHistogramDrag(e.GetPosition(Histogram));
    }

    private bool ChangeHistogramRange(double scale)
        => UpdateHistogramRange(scale, _histogramCenterOffset);

    private bool CanAdjustHistogramRange =>
        !_isBusy && !_closing && _currentItem != null && ReferenceEquals(_currentItem, _displayedItem) &&
        _displayedHistogramMode == _binMode && _displayedWafer == _currentWafer &&
        _displayedSite == _currentSite &&
        (Histogram.HasOverlay || Histogram.View.HasValue);

    private bool UpdateHistogramRange(double scale, double centerOffset)
    {
        if (!CanAdjustHistogramRange || double.IsNaN(scale) || !double.IsFinite(centerOffset)) return false;
        double next = Math.Clamp(scale, 0.0001, 10000);
        if (Math.Abs(next - 1) < 1e-12) next = 1;
        if (Math.Abs(centerOffset) < 1e-12) centerOffset = 0;
        if (next != _histogramRangeScale || centerOffset != _histogramCenterOffset)
        {
            _histogramRangeScale = next;
            _histogramCenterOffset = centerOffset;
            // Let the current rebin finish during continuous dragging, then render the latest position.
            if (!_detailPending) ScheduleDetail();
        }
        return true;
    }

    private bool BeginHistogramDrag(Point position)
    {
        if (!CanAdjustHistogramRange || !Histogram.PlotBounds.Contains(position) || !Histogram.CaptureMouse()) return false;
        _histogramDragX = position.X;
        Histogram.Cursor = Cursors.SizeWE;
        return true;
    }

    private void MoveHistogramDrag(double x)
    {
        if (_histogramDragX is not double previous || Histogram.PlotBounds.IsEmpty) return;
        _histogramDragX = x;
        double offset = _histogramCenterOffset - (x - previous) / Histogram.PlotBounds.Width * _histogramRangeScale;
        UpdateHistogramRange(_histogramRangeScale, offset);
    }

    private void Histogram_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_histogramDragX.HasValue) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndHistogramDrag(); return; }
        MoveHistogramDrag(e.GetPosition(Histogram).X);
        e.Handled = true;
    }

    private void Histogram_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_histogramDragX.HasValue) return;
        MoveHistogramDrag(e.GetPosition(Histogram).X);
        EndHistogramDrag();
        e.Handled = true;
    }

    private void Histogram_LostMouseCapture(object sender, MouseEventArgs e) => EndHistogramDrag();

    private void EndHistogramDrag()
    {
        if (!_histogramDragX.HasValue) return;
        _histogramDragX = null;
        Histogram.ClearValue(CursorProperty);
        if (Histogram.IsMouseCaptured) Histogram.ReleaseMouseCapture();
    }

    private void ResetHistogramRange()
    {
        EndHistogramDrag();
        _histogramRangeScale = 1;
        _histogramCenterOffset = 0;
    }

    private void ScheduleDetail()
    {
        RememberPlotSelection();
        _detailPending = _currentItem != null;
        _detailVersion++;
        _detailCancellation?.Cancel();
        _detailTimer.Stop();
        // Background priority coalesces pending input. Scroll activity and version
        // cancellation suppress superseded work in both storage modes.
        if (!_closing && !_isBusy && _detailPending && !DgTestItems.IsScrollActive) _detailTimer.Start();
    }

    private void ScatterSortMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ScatterSortMode?.SelectedIndex is not (>= 0)) return;
        var order = (ScatterOrder)ScatterSortMode.SelectedIndex;
        if (_scatterOrder == order) return;
        _scatterOrder = order;
        _descendingStack = null;
        ScheduleDetail();
    }

    private void OnListScrollActivityChanged(object? sender, EventArgs e)
    {
        if (_closing || _isBusy || !_detailPending) return;
        _detailTimer.Stop();
        if (DgTestItems.IsScrollActive)
        {
            // List scrolling remains immediate; only obsolete chart work is postponed.
            _detailVersion++;
            _detailCancellation?.Cancel();
        }
        else _detailTimer.Start();
    }

    private IReadOnlyList<TestValue> CurrentFilteredValues()
    {
        if (_currentItem == null)
            return Array.Empty<TestValue>();

        string? site = _currentSite;
        if (site == null && _currentWafer == null)
            return _currentItem.Values;

        return IndexedTestValues.ForScope(_currentItem.Values, site, _currentWafer);
    }

    private async Task UpdateDetailAsync()
    {
        if (_currentItem == null || Histogram == null || _closing || DgTestItems.IsScrollActive) return;
        long version = _detailVersion;
        bool descending = _scatterOrder == ScatterOrder.ValueDescending && _scatterSelections.Count > 0 && _plotView != "Histogram";
        var retestAxis = descending ? _scatterSelections[0].Item.RetestAxis : null;
        if (descending && retestAxis == null)
            _descendingStack ??= new(byRecord: ActiveData.Temperatures == null && _retestMode is RetestMode.All or RetestMode.OnlyRetests);
        var request = new DetailRequest(_currentItem,
            _currentSite,
            _binMode, _config.HistogramBinCount(_binMode), _config.IncludeOutOfLimitData,
            _config.ShowLowLimit, _config.ShowHighLimit, _config.ShowMean, _config.ShowThreeSigma,
            _currentWafer, _scatterOrder, _data.Wafers, _histogramRangeScale, _histogramCenterOffset)
        {
            IncludeHistogram = _plotView != "Scatter",
            StackAxis = retestAxis,
            StackOrder = descending ? _descendingStack : null,
            IncludeScatter = _plotView != "Histogram"
        };
        var histogramSelections = request.IncludeHistogram ? _histogramSelections.ToArray() : [];
        var scatterSelections = request.IncludeScatter ? _scatterSelections.ToArray() : [];
        var overlayCache = _overlayCache;
        using var cancellation = new CancellationTokenSource();
        _detailCancellation = cancellation;
        string siteLabel = request.Site == null ? "ALL Sites" : $"Site {request.Site}";
        string waferLabel = request.Wafer == null ? "ALL Wafers" : $"Wafer {request.Wafer}";
        string itemTitle = $"{request.Item.AnalysisLabel} · {waferLabel} · {siteLabel}";
        if (!ReferenceEquals(_displayedItem, request.Item) || _displayedSite != request.Site || _displayedWafer != request.Wafer)
        {
            // Keep the last complete pair until the newest result can replace it in one UI turn.
            TxtUnit.Text = $"正在计算：{request.Item.AnalysisLabel}…";
        }
        bool entered = false;
        try
        {
            // One worker at a time prevents obsolete requests competing with the newest selection.
            await _detailGate.WaitAsync(cancellation.Token);
            entered = true;
            using var lease = request.Item.Values.OnSsd ? new DatasetLease(_runLookup.Stores) : null;
            var cache = _detailCache;
            var (result, overlays) = await Task.Run(() =>
            {
                if (request.StackOrder is { } order)
                    while (order.LayerCount < scatterSelections.Length)
                    {
                        var layer = scatterSelections[order.LayerCount];
                        order.Append(layer.Item.Values, layer.Site, layer.Wafer, cancellation.Token);
                    }
                var detail = cache.Calculate(request, cancellation.Token);
                return (detail, BuildPlotOverlays(request, detail, histogramSelections, scatterSelections, overlayCache, cancellation.Token));
            }, cancellation.Token);
            if (_closing || cancellation.IsCancellationRequested || version != _detailVersion ||
                DgTestItems.IsScrollActive) return;
            var stats = result.Statistics;
            TxtItemTitle.Text = itemTitle;
            TxtUnit.Text = string.IsNullOrWhiteSpace(request.Item.ShownUnit)
                ? $"Count={stats.Count}  InSpec%={stats.InSpecPercent:F1}%"
                : $"Unit：{request.Item.ShownUnit}    Count={stats.Count}  InSpec%={stats.InSpecPercent:F1}%";
            Histogram.Title = ScatterPlot.Title = request.Item.AnalysisLabel;
            string? lslText = request.Item.StdfLowLimitDisplay == null ? null : LimitDisplay.Present(request.Item, false, _config).Text;
            string? uslText = request.Item.StdfHighLimitDisplay == null ? null : LimitDisplay.Present(request.Item, true, _config).Text;
            bool changed = _displayedItem != request.Item || _displayedSite != request.Site || _displayedWafer != request.Wafer;
            if (request.IncludeHistogram)
            {
                if (!ReferenceEquals(_displayedBins, result.Bins) || Histogram.LslText != lslText || Histogram.UslText != uslText)
                    Histogram.Apply(result.Bins, request.Item.DisplayLowLimit, request.Item.DisplayHighLimit,
                        result.Mean, result.Sigma, request.ShowLsl, request.ShowUsl, request.ShowMean,
                        request.ShowThreeSigma, request.Item.ShownUnit, lslText, uslText, view: result.HistogramView);
                Histogram.SetOverlay(overlays.Histogram.Layers, request.HistogramRangeScale, request.HistogramCenterOffset, overlays.Histogram.Active);
                _displayedHistogramMode = request.BinMode;
                _displayedBins = result.Bins;
            }
            else if (changed && _displayedBins != null)
            {
                Histogram.SetOverlay([], 1, 0);
                Histogram.Apply(null, null, null, null, null, true, true, true, true);
                _displayedBins = null;
            }
            if (request.IncludeScatter)
            {
                if (!ReferenceEquals(_displayedScatter, result.Scatter))
                    ScatterPlot.SetSeries(result.Scatter, request.Item.DisplayLowLimit, request.Item.DisplayHighLimit, request.Item.ShownUnit);
                ScatterPlot.SetOverlay(overlays.Scatter.Layers, overlays.Scatter.Active);
                ScatterPlot.ShowConnections = _config.ScatterShowConnections;
                ScatterPlot.SetReferenceLines(stats.Count > 0 ? stats.Mean * request.Item.DisplayFactor : null,
                    stats.Count > 0 ? stats.StdDev * request.Item.DisplayFactor : null,
                    _config.ScatterShowLowLimit, _config.ScatterShowHighLimit, _config.ScatterShowMean, _config.ScatterShowThreeSigma);
                _displayedScatter = result.Scatter;
            }
            else if (changed && _displayedScatter != null)
            {
                ScatterPlot.SetOverlay([]);
                ScatterPlot.SetSeries(ScatterSeries.Empty, null, null, "");
                _displayedScatter = null;
            }
            _displayedItem = request.Item;
            _displayedSite = request.Site;
            _displayedWafer = request.Wafer;
            _detailPending = false;
            if (request.HistogramRangeScale != _histogramRangeScale ||
                request.HistogramCenterOffset != _histogramCenterOffset) ScheduleDetail();
            else if (request.Item.Values.OnSsd && DgTestItems.SelectedIndex >= 0)
            {
                int selected = DgTestItems.SelectedIndex;
                var neighbours = new[] { selected + 1, selected - 1 }
                    .Where(i => i >= 0 && i < DgTestItems.Items.Count)
                    .Select(i => (DgTestItems.Items[i] as TestItemSummary)?.Data.Values)
                    .OfType<TestValueColumn>().Where(v => v != request.Item.Values).Distinct().ToArray();
                await Task.Run(() =>
                {
                    foreach (var column in neighbours) column.Prefetch(cancellation.Token);
                }, cancellation.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closing && version == _detailVersion)
            {
                TxtUnit.Text = "图表计算失败：" + ex.Message;
                _detailPending = false;
            }
        }
        finally
        {
            if (entered) _detailGate.Release();
            if (ReferenceEquals(_detailCancellation, cancellation)) _detailCancellation = null;
        }
    }
    private void ClearDetail()
    {
        _detailPending = false;
        ResetHistogramRange();
        _displayedItem = null;
        _displayedScatter = null;
        _displayedBins = null;
        _detailVersion++;
        _detailTimer.Stop();
        _detailCancellation?.Cancel();
        // Drop the old item/row references even when filtering leaves no selection.
        // An already running worker finishes against its own cache instance.
        _detailCache = new DetailCache();
        _histogramSelections.Clear();
        _scatterSelections.Clear();
        _descendingStack = null;
        _overlayCache = new();
        Histogram?.SetOverlay([], 1, 0);
        ScatterPlot?.SetOverlay([]);
        if (TxtItemTitle != null) TxtItemTitle.Text = "选择测试项查看分布";
        if (TxtUnit != null) TxtUnit.Text = "";
        if (Histogram != null) Histogram.Title = "";
        if (ScatterPlot != null) ScatterPlot.Title = "";
        Histogram?.Apply(null, null, null, null, null, true, true, true, true);
        ScatterPlot?.SetSeries(ScatterSeries.Empty, null, null, "");
    }

    #endregion

    #region Value 表弹窗

    private void BtnShowValues_Click(object sender, RoutedEventArgs e)
    {
        if (_currentItem == null)
        {
            MessageBox.Show("请先打开数据并选择一个测试项", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var filtered = CurrentFilteredValues();
        if (filtered.Count > _config.MaxTableRows)
            filtered = filtered.Take(_config.MaxTableRows).ToList();

        string siteLabel = _currentSite == null
            ? "ALL Sites"
            : $"Site {_currentSite}";
        string title = $"Value 表  {_currentItem.AnalysisLabel}  ({(_currentWafer == null ? "ALL Wafers" : "Wafer " + _currentWafer)} · {siteLabel})";

        IndependentWindow.Show(new ValuesWindow(title + " · " + _currentItem.ShownUnit, filtered, _currentItem.DisplayFactor));
    }

    #endregion

    #region 复制

    private void BtnCopyAllStats_Click(object sender, RoutedEventArgs e)
    {
        var list = DgTestItems.Items.OfType<TestItemSummary>().ToList();
        if (list.Count == 0)
        {
            TxtStatus.Text = "没有可复制的数据";
            return;
        }

        var sb = new StringBuilder();
        bool steps = StepTemperatureColumn.Visibility == Visibility.Visible;
        sb.Append("Test Num\tTest Item\t");
        if (steps) sb.Append("步骤/温度\t");
        sb.AppendLine("Site\tWafer\tSBIN\tHBIN\tUnit\tLSL\tUSL\tCount\tFails\tError\tSite σ\tMean\tMax\tMin\tValue\tMedian\tσ\tRobust Mean\tRobust Sigma\tCpk\tInSpec%");

        foreach (var s in list)
        {
            sb.Append(s.TestNumber).Append('\t')
              .Append(s.DisplayName).Append('\t');
            if (steps) sb.Append(s.StepTemperature).Append('\t');
            sb.Append(s.Site).Append('\t')
              .Append(s.Wafer).Append('\t')
              .Append(s.SBin).Append('\t')
              .Append(s.HBin).Append('\t')
              .Append(s.Unit).Append('\t')
              .Append(s.LslText).Append('\t')
              .Append(s.UslText).Append('\t')
              .Append(s.Count).Append('\t')
              .Append(s.Fails).Append('\t')
              .Append(s.Eorr).Append('\t')
              .Append(s.SiteSigma?.ToString("G6") ?? "-").Append('\t')
              .Append(s.Mean.ToString("G6")).Append('\t')
              .Append(s.Max?.ToString("G6") ?? "-").Append('\t')
              .Append(s.Min?.ToString("G6") ?? "-").Append('\t')
              .Append(s.RunValue?.ToString("G9") ?? "-").Append('\t')
              .Append(s.Median?.ToString("G6") ?? "-").Append('\t')
              .Append(s.Sigma.ToString("G6")).Append('\t')
              .Append(s.RobustMean?.ToString("G6") ?? "-").Append('\t')
              .Append(s.RobustSigma?.ToString("G6") ?? "-").Append('\t')
              .Append(s.Cpk.HasValue ? s.Cpk.Value.ToString("F3") : "-").Append('\t')
              .Append(s.InSpecPercent.ToString("F1")).Append('%')
              .AppendLine();
        }

        try
        {
            Clipboard.SetText(sb.ToString());
            TxtStatus.Text = $"已复制 {list.Count} 行统计数据到剪贴板（可直接粘贴到 Excel）";
        }
        catch (Exception ex)
        {
            MessageBox.Show("复制失败：" + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DgTestItems_PreviewMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject origin)
        {
            bool headerInput = false;
            for (var node = origin; node != null; node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            {
                if (node is TextBox or CheckBox) headerInput = true;
                if (node is Thumb) return; // Keep column-edge auto sizing intact.
                if (node is DataGridColumnHeader header)
                {
                    if (!headerInput && header.Column == FocusColumn && !_isBusy)
                    {
                        ToggleVisibleFocus();
                        e.Handled = true;
                    }
                    return;
                }
            }
        }
        if (e.ChangedButton != MouseButton.Left || _isBusy) return;
        if (e.OriginalSource is DependencyObject source)
        {
            for (var node = source; node != null; node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
                if (node is CheckBox) return;
        }
        DependencyObject? dep = e.OriginalSource as DependencyObject;
        while (dep != null && dep is not DataGridCell)
            dep = dep is Visual ? VisualTreeHelper.GetParent(dep) : LogicalTreeHelper.GetParent(dep);

        if (dep is not DataGridCell cell) return;

        string? text = cell.Content switch
        {
            TextBlock tb => tb.Text,
            TextBox tbox => tbox.Text,
            { } content => content.ToString(),
            _ => null
        };

        if (text == null) return;
        FillColumnSearchFromCell(cell.Column, text);
        try
        {
            Clipboard.SetText(text);
            TxtStatus.Text = $"已复制并填入列搜索（未启用）：{text}";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            TxtStatus.Text = "已填入列搜索（未启用）；剪贴板正忙，请重试复制。";
        }

        e.Handled = true;
    }

    private void Focus_PreviewMouseDoubleClick(object sender, MouseButtonEventArgs e) => e.Handled = true;

    #endregion

    #region SBIN / HBIN 统计与 Map

    private void BtnYieldSimulation_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (_data.Records.Count == 0) { MessageBox.Show("请先打开 CSV / STDF 文件。", "良率预测"); return; }
        try { IndependentWindow.Show(new YieldSimulationWindow(ActiveStepData, _config, ActiveStepMode)); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "良率预测"); }
        finally { _memoryReclaimer.Request(); }
    }

    private async void BtnBinStats_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (_data.Records.Count == 0)
        {
            MessageBox.Show("请先打开 CSV / STDF 文件", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            BinStatisticsWindow? window = null;
            await RunBusyAsync(async () =>
            {
                var result = await Task.Run(() => (
                    First: BinStatisticsService.Build(ActiveStepData.Records, RetestMode.First, _config),
                    Last: BinStatisticsService.Build(ActiveStepData.Records, RetestMode.Last, _config)));
                window = new BinStatisticsWindow(result.First, result.Last);
            });
            IndependentWindow.Show(window!);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Bin 统计失败", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { _memoryReclaimer.Request(); }
    }
    private async void BtnWaferTable_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (_data.Records.Count == 0) { MessageBox.Show("请先打开 CSV / STDF 文件", "Wafer Table"); return; }
        try
        {
            WaferTableWindow? window = null;
            await RunBusyAsync(async () =>
            {
                var result = await Task.Run(() => (
                    First: WaferStatisticsService.Build(ActiveStepData.Records, RetestMode.First, _config),
                    Last: WaferStatisticsService.Build(ActiveStepData.Records, RetestMode.Last, _config)));
                window = new WaferTableWindow(result.First, result.Last);
            });
            IndependentWindow.Show(window!);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Wafer Table 统计失败", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { _memoryReclaimer.Request(); }
    }

    private void BtnSbinMap_Click(object sender, RoutedEventArgs e)
    {
        ShowBinMap("SBIN", true);
    }

    private void BtnHbinMap_Click(object sender, RoutedEventArgs e)
    {
        ShowBinMap("HBIN", false);
    }

    private async void BtnPfMap_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (_currentItem == null)
        {
            MessageBox.Show("请先选择一个测试项", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string? site = _currentSite;
        var mapItem = ActiveStepData.Items.FirstOrDefault(i => i.Id == _currentItem.Id) ?? _currentItem;
        List<WaferMapPage> pages = [];
        if (mapItem.Values.OnSsd)
        {
            try
            {
                await RunBusyAsync(async () =>
                {
                    var snapshot = ActiveStepData;
                    pages = await Task.Run(() => MapDataService.PfPages(snapshot, mapItem, site, _config));
                    AnalysisOperation.CheckCancellation();
                });
            }
            catch (OperationCanceledException) { return; }
            catch (IOException ex) { MessageBox.Show(ex.Message, "P/F Map 读取失败"); return; }
        }
        else pages = MapDataService.PfPages(ActiveStepData, mapItem, site, _config);
        if (pages.All(p => p.Dies.Count == 0))
        {
            MessageBox.Show("当前测试项没有有效的 X/Y 坐标", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string siteLabel = _currentSite == null ? "ALL Sites" : $"Site {_currentSite}";
        var mapWindow = new WaferMapWindow($"P/F Map  {_currentItem.AnalysisLabel}  ({siteLabel})", pages);
        if (_currentWafer != null) mapWindow.SelectWafer(_currentWafer);
        IndependentWindow.Show(mapWindow);
    }

    private void ShowBinMap(string binName, bool soft)
    {
        if (_deviceCount == 0)
        {
            MessageBox.Show("请先打开 CSV / STDF 文件", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var pages = MapDataService.BinPages(ActiveStepData, soft, _config);
        if (pages.All(p => p.Dies.Count == 0))
        {
            MessageBox.Show("没有有效的 X/Y 坐标，无法绘制 Map", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        IndependentWindow.Show(new WaferMapWindow($"{binName} Map  （按 LOT / wafer 分开，{(_config.PreferGoodRetest ? "良品优先，无良品取末次" : "同坐标取最新")}）", pages, binName));
    }

    private void EnsureWindowSource(CsvParseResult source)
    {
        if (_closing) throw new InvalidOperationException("对应的分析器已关闭；此窗口保留原数据，无法再向该分析器应用修改。");
        if (_isBusy) throw new InvalidOperationException("对应的分析器正在处理数据，请稍后再应用。");
        if (!ReferenceEquals(_data, source)) throw new InvalidOperationException("对应的分析器已更换数据，请从当前分析器重新打开设置或筛选窗口。");
    }

    private static bool IsInSpec(double value, double? lsl, double? usl)
    {
        if (lsl.HasValue && value < lsl.Value) return false;
        if (usl.HasValue && value > usl.Value) return false;
        return true;
    }

    #endregion
}


