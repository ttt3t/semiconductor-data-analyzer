using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer.Controls;

public partial class ManagementTrendView : UserControl
{
    private ManagementTrendData _data = new(Array.Empty<string>(), new());
    private List<WaferCategoryTrendWindow.CategoryChoice> _choices = new();
    private double _widthZoom = 1, _columnWidth, _headerWidth, _rightPadding;
    private const double DefaultColumnPitch = 64;
    private double? _pendingOffset;
    private ManagementChartLayout? _lastLayout;
    private bool CanZoom => _data.IsStacked || _data.Mode == ManagementChartMode.YieldBars;
    public ManagementTrendView()
    {
        InitializeComponent();
        Loaded += (_, _) => ResizeColumns();
    }
    public double ChartMinHeight { get => ChartRow.MinHeight; set => ChartRow.MinHeight = value; }
    public double TableMaxHeight
    {
        get => Table.MaxHeight;
        set { Table.MaxHeight = value; TableRow.MaxHeight = value; }
    }
    public void SetData(ManagementTrendData data)
    {
        bool sameColumns = _data.Mode == data.Mode && _data.Labels.SequenceEqual(data.Labels);
        _data = data;
        ReferencePanel.Visibility = data.Mode == ManagementChartMode.YieldBars ? Visibility.Visible : Visibility.Collapsed;
        CountDisplayPanel.Visibility = data.IsStacked ? Visibility.Visible : Visibility.Collapsed;
        Table.ItemsSource = null;
        if (!sameColumns)
        {
            while (Table.Columns.Count > 1) Table.Columns.RemoveAt(Table.Columns.Count - 1);
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Center));
            style.Setters.Add(new Setter(VerticalAlignmentProperty, VerticalAlignment.Center));
            for (int i = 0; i < data.Labels.Length; i++) Table.Columns.Add(new DataGridTextColumn
            {
                Header = data.Labels[i].Replace(" / ", "\n"), Width = 82, MinWidth = 0,
                Binding = new Binding($"Values[{i}]") { Mode = BindingMode.OneTime, StringFormat = ValueFormat, TargetNullValue = "–" }, ElementStyle = style
            });
        }
        UpdateLegend();
        _pendingOffset = 0; Chart.HorizontalOffset = 0; ResizeColumns(); Refresh();
    }
    private void UpdateLegend()
    {
        var previous = _choices.ToDictionary(c => c.Category, c => c.IsVisible);
        foreach (var choice in _choices) choice.PropertyChanged -= Choice_Changed;
        var series = CountDisplay == ManagementCountDisplay.PercentOfFailures ? _data.FailureSeries ?? _data.Series : _data.Series;
        _choices = series.Select(s => new WaferCategoryTrendWindow.CategoryChoice(s.Category, s.LineBrush)).ToList();
        bool restore = _choices.Any(c => previous.ContainsKey(c.Category));
        for (int i = 0; i < _choices.Count; i++)
            _choices[i].IsVisible = restore ? previous.GetValueOrDefault(_choices[i].Category, true) : _data.Mode != ManagementChartMode.YieldBars || i == _choices.Count - 1;
        // A single-step product has no combined series. If that was the only visible
        // choice, show the new default without undoing an intentional "hide all".
        if (restore && _data.Mode == ManagementChartMode.YieldBars &&
            previous.Values.Any(visible => visible) && !_choices.Any(choice => choice.IsVisible))
            _choices[^1].IsVisible = true;
        foreach (var choice in _choices) choice.PropertyChanged += Choice_Changed;
        Legend.ItemsSource = _choices;
    }
    public double TargetYield => double.TryParse(TxtTarget.Text, out double value) && double.IsFinite(value) && value is >= 0 and <= 100 ? value : 85;
    public ManagementCountDisplay CountDisplay
    {
        get => FailPercentMode?.IsChecked == true ? ManagementCountDisplay.PercentOfFailures : TotalPercentMode?.IsChecked == true ? ManagementCountDisplay.PercentOfTotal : ManagementCountDisplay.Count;
        set
        {
            if (value == ManagementCountDisplay.PercentOfFailures) FailPercentMode.IsChecked = true;
            else if (value == ManagementCountDisplay.PercentOfTotal) TotalPercentMode.IsChecked = true;
            else CountMode.IsChecked = true;
        }
    }
    private string ValueFormat => _data.Mode == ManagementChartMode.StackedCounts && CountDisplay == ManagementCountDisplay.Count ? "{0:N0}" : "{0:F1}%";
    public ManagementTrendData SelectedData
    {
        get
        {
            var data = ManagementTrendService.DisplayCounts(_data, CountDisplay);
            var visible = _choices.Where(choice => choice.IsVisible).Select(choice => choice.Category).ToHashSet(StringComparer.Ordinal);
            return data with { Series = data.Series.Where(series => visible.Contains(series.Category)).ToList(), TargetYield = TargetYield };
        }
    }
    private void Choice_Changed(object? sender, PropertyChangedEventArgs e) => Refresh();
    private void Refresh()
    {
        var selected = SelectedData; Table.ItemsSource = selected.Series; Chart.SetData(selected);
    }
    private void Target_Changed(object sender, RoutedEventArgs e) { if (Chart != null) Refresh(); }
    private void DisplayMode_Changed(object sender, RoutedEventArgs e)
    {
        if (Table == null || Chart == null) return;
        foreach (var column in Table.Columns.OfType<DataGridTextColumn>())
            if (column.Binding is Binding binding) column.Binding = new Binding(binding.Path.Path)
            { Mode = BindingMode.OneTime, StringFormat = ValueFormat, TargetNullValue = "–" };
        if (_data.FailureSeries != null) UpdateLegend();
        Refresh();
    }
    public double WidthZoom => _widthZoom;
    public ManagementChartLayout? ReportLayout
    {
        get
        {
            CaptureLayout();
            return _lastLayout ?? (CanZoom ? new ManagementChartLayout(DefaultColumnPitch * _widthZoom, 150, Math.Max(150, ChartRow.MinHeight)) : null);
        }
    }
    public void ZoomWidth(double factor, double anchor = 0)
    {
        if (!CanZoom || !double.IsFinite(factor) || factor <= 0) return;
        double zoom = Math.Clamp(_widthZoom * factor, .01, 100);
        var scroll = FindScrollViewer(Table);
        double offset = _pendingOffset ?? scroll?.HorizontalOffset ?? 0;
        _pendingOffset = Math.Max(0, (offset + Math.Max(0, anchor)) * zoom / _widthZoom - Math.Max(0, anchor));
        _widthZoom = zoom;
        TxtWidthZoom.Text = zoom.ToString("P0");
        ResizeColumns();
    }
    private void WidthZoom_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!CanZoom || (Keyboard.Modifiers & ModifierKeys.Control) == 0 || e.Delta == 0) return;
        ZoomWidth(Math.Pow(1.15, e.Delta / 120.0), Math.Max(0, e.GetPosition(Chart).X - _headerWidth - 1));
        e.Handled = true;
    }
    private void WidthZoom_Reset(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        _pendingOffset = 0; ZoomWidth(1 / _widthZoom); e.Handled = true;
    }
    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer scroll) return scroll;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } child) return child;
        return null;
    }
    private void CaptureLayout()
    {
        if (CanZoom && _columnWidth > 0 && Chart.ActualHeight >= 100)
            _lastLayout = new(_columnWidth, _headerWidth, Chart.ActualHeight, Table.RowHeight, Table.ColumnHeaderHeight, _rightPadding);
    }
    private void ResizeColumns()
    {
        // An inactive tab has no viewport yet. Zero-width columns prevent WPF's
        // virtualized grid from estimating its cells; size them when it is loaded.
        if (_data.Labels.Length == 0 || Table.ActualWidth <= 0) return;
        double header = Math.Min(150, Table.ActualWidth * .25);
        double available = Table.ActualWidth - header - 2 - SystemParameters.VerticalScrollBarWidth;
        if (available <= 0) return;
        double width = CanZoom ? DefaultColumnPitch * _widthZoom : available / _data.Labels.Length;
        Table.Columns[0].Width = header;
        foreach (var column in Table.Columns.Skip(1)) column.Width = width;
        _columnWidth = width; _headerWidth = header; _rightPadding = 1 + SystemParameters.VerticalScrollBarWidth;
        if (CanZoom) Chart.SetColumnLayout(width, header + 1, _rightPadding);
        else Chart.SetColumnLayout();
        CaptureLayout();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (_pendingOffset is not double offset || !IsLoaded) return;
            _pendingOffset = null;
            FindScrollViewer(Table)?.ScrollToHorizontalOffset(offset);
        }));
    }
    private void TrendArea_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Leave the plot its minimum height even when many series are selected.
        TableRow.MaxHeight = Math.Min(Table.MaxHeight, Math.Max(0, e.NewSize.Height - ChartRow.MinHeight - 4));
    }

    private void Chart_SizeChanged(object sender, SizeChangedEventArgs e) => CaptureLayout();
    private void Table_SizeChanged(object sender, SizeChangedEventArgs e) { if (e.WidthChanged) ResizeColumns(); }
    private void Table_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.HorizontalChange != 0) Chart.HorizontalOffset = e.HorizontalOffset;
    }
}
