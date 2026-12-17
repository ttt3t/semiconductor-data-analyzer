using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Controls;
using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer;

public partial class ExportDataWindow : Window
{
    public sealed class WaferChoice : INotifyPropertyChanged
    {
        public string Name { get; }
        private bool _isSelected = true;
        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected == value) return; _isSelected = value; PropertyChanged?.Invoke(this, new(nameof(IsSelected))); }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
        public WaferChoice(string name) => Name = name;
    }
    private readonly List<WaferChoice> _wafers;
    private readonly bool _report;
    public string[] SelectedWafers { get; private set; } = Array.Empty<string>();
    public double? OutlierSigma { get; private set; }
    public int HistogramMode => ReportHistogramMode.SelectedIndex;
    public event Action<int>? HistogramModeChanged;
    public ScatterOrder ScatterOrder => (ScatterOrder)ReportScatterMode.SelectedIndex;
    public bool ScatterUseLimitRange => ReportScatterLimit.IsChecked == true;
    public event Action<ScatterOrder>? ScatterModeChanged;
    public bool CombineSites => ReportCombineSites.IsChecked == true;
    public bool CombineWafers => ReportCombineWafers.IsChecked == true;
    public bool ShowBinNumbers => ReportBinNumbers.IsChecked == true;
    public bool ShowSiteBorders => ReportSiteBorders.IsChecked == true;
    public bool FailChipsOnly => ChkFailChips.IsChecked == true;
    private bool IsCsv => !_report && !FailChipsOnly;
    public bool IncludeAllCsvTests => IsCsv && AllCsvTests.IsChecked == true;
    public RetestMode Mode => KeepFirst.IsChecked == true ? RetestMode.First : KeepLast.IsChecked == true ? RetestMode.Last
        : KeepRetests.IsChecked == true ? RetestMode.OnlyRetests : RetestMode.All;
    public ExportDataWindow(IEnumerable<string> wafers, double defaultOutlierSigma = 6,
        bool report = false, int histogramMode = 0, bool combineSites = false, int focusedCount = 0, bool combineWafers = true,
        ScatterOrder scatterOrder = ScatterOrder.SerialNumber, bool scatterUseLimitRange = false, RetestMode retestMode = RetestMode.All)
    {
        InitializeComponent();
        _report = report;
        (retestMode switch
        {
            RetestMode.First => KeepFirst,
            RetestMode.Last => KeepLast,
            RetestMode.OnlyRetests => KeepRetests,
            _ => KeepAll
        }).IsChecked = true;
        TxtOutlierSigma.Text = (double.IsFinite(defaultOutlierSigma) && defaultOutlierSigma > 0
            ? defaultOutlierSigma : 6).ToString("G", CultureInfo.InvariantCulture);
        if (report)
        {
            DataFormatSettings.Visibility = Visibility.Collapsed;
            Title = "导出 XLSX 报告";
            Width = 870; MinWidth = 810;
            Height = 740; MinHeight = 600;
            DockPanel.SetDock(OptionsScroll, Dock.Right);
            OptionsScroll.Width = 430; OptionsScroll.Margin = new Thickness(14, 0, 0, 0);
            ReportSettings.Visibility = Visibility.Visible;
            ReportHistogramMode.SelectedIndex = Math.Clamp(histogramMode, 0, 2);
            ReportScatterMode.SelectedIndex = (int)scatterOrder;
            ReportScatterLimit.IsChecked = scatterUseLimitRange;
            ReportCombineSites.IsChecked = combineSites;
            ReportCombineWafers.IsChecked = combineWafers;
            ReportFocusInfo.Text = $"已关注 {focusedCount} 个测项";
        }
        WindowLayoutPersistence.FitToWorkArea(this);
        _wafers = wafers.Select(w => new WaferChoice(w)).ToList();
        WaferList.ItemsSource = new ListCollectionView(_wafers);
        Closed += (_, _) => { WaferList.ItemsSource = null; _wafers.Clear(); HistogramModeChanged = null; ScatterModeChanged = null; };
    }

    internal void ShowTestScope(AnalyzerExportSelection selection)
    {
        if (selection.TestScopes == null) return;
        int total = selection.Source.Items.Count;
        int matched = selection.TestScopes.Select(scope => scope.ItemId).Distinct(StringComparer.Ordinal).Count();
        TestScopePanel.Visibility = Visibility.Visible;
        TestScopeInfo.Text = $"主表列筛选命中 {matched:N0} / {total:N0} 个测项";
        AllCsvTests.Content = $"全部测项（{total:N0} 项）";
        FilteredCsvTests.Content = $"仅导出列筛选结果（{matched:N0} 项）";
        void UpdateFormat()
        {
            CsvTestScope.Visibility = IsCsv ? Visibility.Visible : Visibility.Collapsed;
            TestScopeNote.Text = IsCsv
                ? "两种范围均保留样品筛选、入选的 Site 和晶圆。"
                : "XLSX 沿用主表列筛选。如需全部测项，请先清除列筛选再打开导出。";
        }
        ChkFailChips.Checked += (_, _) => UpdateFormat();
        ChkFailChips.Unchecked += (_, _) => UpdateFormat();
        UpdateFormat();
    }

    private void ReportHistogramMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ReportHistogramMode?.SelectedIndex is >= 0 and <= 2)
            HistogramModeChanged?.Invoke(ReportHistogramMode.SelectedIndex);
    }
    private void ReportScatterMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ReportScatterMode?.SelectedIndex >= 0)
            ScatterModeChanged?.Invoke((ScatterOrder)ReportScatterMode.SelectedIndex);
    }
    private void SelectAll_Click(object sender, RoutedEventArgs e) { foreach (var w in _wafers) w.IsSelected = true; TxtError.Text = ""; }
    private void SelectNone_Click(object sender, RoutedEventArgs e) { foreach (var w in _wafers) w.IsSelected = false; }
    private void ClearError(object sender, RoutedEventArgs e) { if (TxtError != null) TxtError.Text = ""; }
    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        SelectedWafers = _wafers.Where(w => w.IsSelected).Select(w => w.Name).ToArray();
        if (SelectedWafers.Length == 0) { TxtError.Text = "请至少选择一个晶圆。"; return; }
        OutlierSigma = null;
        if (ChkRemoveOutliers.IsChecked == true)
        {
            if (!double.TryParse(TxtOutlierSigma.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double sigma) ||
                !double.IsFinite(sigma) || sigma <= 0)
            { TxtError.Text = "离群阈值必须是大于 0 的有限数字，例如 6 或 3.5。"; return; }
            OutlierSigma = sigma;
        }
        IndependentWindow.Accept(this);
    }
}
