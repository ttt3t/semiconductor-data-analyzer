using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;
using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer;

public partial class TemperatureWindow : Window
{
    private sealed class Choice(TemperatureGroup group) : INotifyPropertyChanged
    {
        public TemperatureGroup Group => group;
        public string Pattern => group.Pattern;
        public int Count => group.Count;
        public string[] States { get; } = group.States;
        private bool _picked;
        public bool Picked
        {
            get => _picked;
            set
            {
                if (_picked == value) return;
                _picked = value;
                PropertyChanged?.Invoke(this, new(nameof(Picked)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
        public string Label => $"{Pattern} · {Count:N0} 颗";
    }

    private readonly ManagedProduct _product;
    private TemperatureSelection? _scan;
    private Choice[] _choices = [];
    private CancellationTokenSource? _operation;
    private string _initialFilter;
    internal (TemperatureSelection Scan, TemperatureGroup[] Groups, int[] Steps, string Name)? OpenRequest { get; private set; }

    internal TemperatureWindow(ManagedProduct product, string filter)
    {
        InitializeComponent();
        WindowLayoutPersistence.FitToWorkArea(this);
        _product = product;
        _initialFilter = filter;
        Heading.Text = product.Name + " · 跨温芯片查看与导出";
        Rule.Text = (product.PreferGoodRetest ? "良品优先" : product.RetestMode == RetestMode.First ? "首测" : "末测")
            + (product.IncludePartialPass ? " · PartialPass 算良品" : " · PartialPass 算不良");
        Mode.SelectedIndex = 0;
        Kind.ItemsSource = product.Flow.GroupBy(s => s.Kind).Where(g => g.Count() >= 2).Select(g => g.Key).ToArray();
        Kind.SelectedIndex = 0;
        Loaded += async (_, _) => await ScanAsync();
        Closed += (_, _) => { if (OpenRequest == null) _scan?.Dispose(); };
        Closing += (_, e) => { if (_operation != null) { e.Cancel = true; _operation.Cancel(); } };
    }

    private void Kind_Changed(object sender, SelectionChangedEventArgs e)
    {
        var ids = _product.Flow.Where(s => s.Kind == (string)Kind.SelectedItem).Select(s => s.Id).ToHashSet();
        var lots = _product.Files.Where(f => ids.Contains(f.StageId)).Select(f => f.Lot.Trim()).Distinct().Order().ToArray();
        Lot.ItemsSource = lots.Prepend("全部批次").ToArray();
        Lot.SelectedIndex = Array.IndexOf(lots, _initialFilter) + 1;
        if (Lot.SelectedIndex > 0) _initialFilter = "";
    }

    private void Scope_Changed(object sender, SelectionChangedEventArgs e) => ClearScan();

    private void ClearScan()
    {
        _scan?.Dispose();
        _scan = null;
        _choices = [];
        Patterns.ItemsSource = PreviewGroup.ItemsSource = Step.ItemsSource = Chips.ItemsSource = null;
        Patterns.Columns.Clear();
        Chips.Columns.Clear();
        Wafer.ItemsSource = new[] { "全部晶圆" };
        Wafer.SelectedIndex = 0;
        Wafer.IsEnabled = false;
        Warning.Text = Total.Text = "";
        Status.Text = "请点击「扫描组合」读取当前范围。";
        MergeButton.IsEnabled = OpenButton.IsEnabled = ExportButton.IsEnabled = false;
    }

    private async void Scan_Click(object sender, RoutedEventArgs e) => await ScanAsync();

    private async Task ScanAsync()
    {
        string kind = (string)Kind.SelectedItem;
        string? lot = Lot.SelectedIndex > 0 ? (string)Lot.SelectedItem : null;
        ClearScan();
        await RunAsync("正在扫描登记文件…", async progress =>
        {
            var scan = await Task.Run(() => ProductYieldService.ScanTemperatures(_product, kind, lot, progress: progress));
            Patterns.Columns.Add(new DataGridTemplateColumn
            {
                Header = "导出", Width = 58, CanUserSort = false, CanUserResize = false,
                HeaderStyle = (Style)FindResource("PickHeader"), CellTemplate = (DataTemplate)FindResource("PickGroup")
            });
            Patterns.Columns.Add(new DataGridTextColumn { Header = "组合", Binding = new Binding("Pattern"), MinWidth = 86 });
            string[] fields = ["LOT", "Wafer", "X", "Y", "SN / UUID"];
            for (int i = 0; i < fields.Length; i++)
                Chips.Columns.Add(new DataGridTextColumn { Header = fields[i], Binding = new Binding($"[{i}]"), MinWidth = i is 2 or 3 ? 48 : 100 });
            for (int i = 0; i < scan.Steps.Length; i++)
            {
                string title = scan.Steps[i].Label;
                Patterns.Columns.Add(new DataGridTextColumn { Header = title, Binding = new Binding($"States[{i}]"),
                    ElementStyle = (Style)FindResource("Verdict"), Width = new DataGridLength(1, DataGridLengthUnitType.Star), MinWidth = 140 });
                Chips.Columns.Add(new DataGridTextColumn { Header = title, Binding = new Binding($"[{fields.Length + i}]"),
                    Width = new DataGridLength(1, DataGridLengthUnitType.Star), MinWidth = 140 });
            }
            Patterns.Columns.Add(new DataGridTextColumn { Header = "颗数", Binding = new Binding("Count") { StringFormat = "N0" }, MinWidth = 82 });
            Warning.Text = string.Join("　", scan.Warnings);
            Step.ItemsSource = scan.Steps;
            Step.SelectedIndex = 0;
            string[] wafers = kind == "CP" ? scan.Groups.SelectMany(g => g.Wafers).Distinct().Order().ToArray() : [];
            Wafer.ItemsSource = wafers.Prepend("全部晶圆").ToArray();
            Wafer.SelectedIndex = kind == "CP" ? Array.IndexOf(wafers, _initialFilter) + 1 : 0;
            Wafer.IsEnabled = wafers.Length > 0;
            _initialFilter = "";
            _scan = scan;
            ShowGroups();
        });
    }

    private void Wafer_Changed(object sender, SelectionChangedEventArgs e) => ShowGroups();

    private void ShowGroups()
    {
        if (_scan == null) return;
        var groups = _scan.Groups;
        if (Wafer.SelectedIndex > 0)
            groups = groups.Select(g => g.ForWafer((string)Wafer.SelectedItem))
                .Where(g => g.Count > 0).ToArray();
        _choices = groups.Select(g => new Choice(g)).ToArray();
        Patterns.ItemsSource = PreviewGroup.ItemsSource = _choices;
        Patterns.SelectedIndex = _choices.Length > 0 ? 0 : -1;
        RefreshSelection();
    }

    private void Patterns_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Patterns.SelectedItem is Choice choice) PreviewGroup.SelectedItem = choice;
    }

    private void Preview_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (PreviewGroup.SelectedItem is not Choice choice) { Chips.ItemsSource = null; return; }
        Chips.ItemsSource = choice.Group.Chips.Take(100).Select(chip =>
        {
            var first = chip.Readings.First(r => r != null)!;
            return new[] { chip.Lot, chip.Wafer, first.X?.ToString() ?? "", first.Y?.ToString() ?? "", first.Uuid ?? first.Serial }
                .Concat(chip.Readings.Select(r => r == null ? "未测" : $"{(r.HBin.Length == 0 ? "—" : r.HBin)} / {(r.SBin.Length == 0 ? "—" : r.SBin)}")).ToArray();
        }).ToList();
    }

    private void Pick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: Choice choice } toggle)
        {
            choice.Picked = toggle.IsChecked == true;
            Patterns.SelectedItem = choice;
            PreviewGroup.SelectedItem = choice;
            RefreshSelection();
        }
    }

    private void PickHeader_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || _choices.Length == 0) return;
        e.Handled = true;
        bool pick = _choices.Any(c => !c.Picked);
        foreach (var choice in _choices) choice.Picked = pick;
        RefreshSelection();
    }

    private void Output_Changed(object sender, SelectionChangedEventArgs e) => RefreshSelection();

    private void RefreshSelection()
    {
        if (_scan == null || Step.SelectedIndex < 0) return;
        var selected = _choices.Where(c => c.Picked).ToArray();
        int count = selected.Sum(c => c.Count);
        int skipped = selected.Where(c => c.Pattern[Step.SelectedIndex] == 'M').Sum(c => c.Count);
        long measured = selected.Sum(c => (long)c.Count * c.Pattern.Count(code => code != 'M'));
        Total.Text = $"已选 {count:N0} / {_choices.Sum(c => c.Count):N0} 颗";
        OpenButton.IsEnabled = count > skipped;
        MergeButton.IsEnabled = measured > 0;
        ExportButton.IsEnabled = count > 0 && (Mode.SelectedIndex != (int)TemperatureMode.Step || count > skipped);
        StepLabel.Text = Mode.SelectedIndex == (int)TemperatureMode.Step ? "导出 / 打开温度" : "单温步骤";
        Status.Text = _choices.Length == 0 ? "没有可匹配的芯片。" : count == 0 ? "勾选组合，双击「导出」表头可全选。每组预览前 100 颗。" :
            $"已选 {selected.Length} 组。单温可打开 {count - skipped:N0} 颗，未测 {skipped:N0} 颗。跨温合并共 {measured:N0} 条实测记录。";
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_scan == null) return;
        var selected = _choices.Where(c => c.Picked).Select(c => c.Group).ToArray();
        bool merge = sender == MergeButton;
        int[] steps = merge ? Enumerable.Range(0, _scan.Steps.Length)
            .Where(i => selected.Any(group => group.Pattern[i] != 'M')).ToArray() : [Step.SelectedIndex];
        string title = merge ? $"跨温合并 · {steps.Length} 个步骤" : _scan.Steps[Step.SelectedIndex].Label;
        OpenRequest = (_scan, selected, steps,
            $"{_product.Name} · {title} · {string.Join(" + ", selected.Select(g => g.Pattern))}");
        DialogResult = true;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_scan is not { } scan) return;
        var selected = _choices.Where(c => c.Picked).Select(c => c.Group).ToArray();
        var mode = (TemperatureMode)Mode.SelectedIndex;
        int step = Step.SelectedIndex;
        string title = mode == TemperatureMode.Step ? scan.Steps[step].Name : mode == TemperatureMode.Chips ? "芯片清单" : "全部温度";
        var invalid = Path.GetInvalidFileNameChars();
        string name = new string(($"{_product.Name}-跨温-{title}").Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        var file = new SaveFileDialog { FileName = name, Filter = mode == TemperatureMode.Step ?
            "Excel 工作簿|*.xlsx|整合 CSV（分析器可重读）|*.csv" : "Excel 工作簿|*.xlsx", AddExtension = true };
        if (file.ShowDialog(this) != true) return;
        string output = file.FileName;
        await RunAsync("正在导出…", async progress =>
        {
            var result = await Task.Run(() => scan.Save(output, selected, mode, step, true, progress));
            Status.Text = $"已导出 {result.Chips:N0} 颗" + (result.SkippedUnmeasured > 0 ? $"，跳过未测 {result.SkippedUnmeasured:N0} 颗" : "") + " · " + output;
        });
    }

    private async Task RunAsync(string message, Func<IProgress<string>, Task> work)
    {
        using var cancel = new CancellationTokenSource();
        _operation = cancel;
        Body.IsEnabled = false;
        CloseButton.Content = "取消";
        Status.Text = message;
        using var operation = new AnalysisOperation(cancel.Token);
        try { await work(new Progress<string>(text => { if (_operation == cancel) Status.Text = text; })); }
        catch (OperationCanceledException) { Status.Text = "已取消。"; }
        catch (Exception ex) { Status.Text = "操作失败 · " + ex.Message; }
        finally { _operation = null; Body.IsEnabled = true; CloseButton.Content = "关闭"; }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_operation != null) _operation.Cancel();
        else Close();
    }
}
