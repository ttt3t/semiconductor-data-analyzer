using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer;

public partial class ProductEditorWindow : Window
{
    public ManagedProduct Product { get; private set; }
    private readonly ObservableCollection<ProductTestStage> _flow;
    private string _configText;
    public ProductEditorWindow(ManagedProduct? product = null)
    {
        InitializeComponent();
        WindowLayoutPersistence.FitToWorkArea(this);
        Product = product == null ? new() : ProductCatalogStore.Clone(product);
        if (product == null)
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.ini");
            Product.ConfigText = File.Exists(path) ? File.ReadAllText(path) : ConfigLoader.Serialize(new AnalyzerConfig());
            Product.Flow.Add(new());
        }
        _flow = new(Product.Flow);
        DgFlow.ItemsSource = _flow;
        _configText = Product.ConfigText;
        ShowProduct();
    }

    private void ShowProduct()
    {
        TxtName.Text = Product.Name; TxtDescription.Text = Product.Description;
        TxtUuid.Text = Product.UuidTestNumbers;
        HasFt.IsChecked = _flow.Any(s => s.Kind == "FT"); IncludePartial.IsChecked = Product.IncludePartialPass;
        FirstMode.IsChecked = Product.RetestMode == RetestMode.First;
        PreferGoodRetest.IsChecked = Product.PreferGoodRetest;
        CmbTestItemMatch.SelectedIndex = (int)Product.TestItemMatch;
        CmbMergeLimits.SelectedIndex = Product.MergeUseNewLimits ? 1 : 0;
        FirstMode.IsEnabled = Product.PreferGoodRetest == false;
        if (Product.PreferGoodRetest) LastMode.IsChecked = true;
    }

    private void PreferGoodRetest_Click(object sender, RoutedEventArgs e)
    {
        LastMode.IsChecked = true;
        FirstMode.IsEnabled = PreferGoodRetest.IsChecked != true;
    }
    private void Add(string kind)
    {
        int count = _flow.Count(s => s.Kind == kind);
        _flow.Add(new() { Kind = kind, Name = count == 0 ? "常温" : count == 1 ? "高温" : count == 2 ? "低温" : "步骤 " + (count + 1), Temperature = count == 1 ? 85 : count == 2 ? -40 : 25 });
        HasFt.IsChecked = _flow.Any(s => s.Kind == "FT");
    }
    private void AddCp_Click(object sender, RoutedEventArgs e) => Add("CP");
    private void AddFt_Click(object sender, RoutedEventArgs e) => Add("FT");
    private void HasFt_Click(object sender, RoutedEventArgs e)
    {
        if (HasFt.IsChecked == true && !_flow.Any(s => s.Kind == "FT")) Add("FT");
        else if (HasFt.IsChecked != true) foreach (var row in _flow.Where(s => s.Kind == "FT").ToArray()) _flow.Remove(row);
    }
    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (DgFlow.SelectedItem is ProductTestStage row) _flow.Remove(row);
        HasFt.IsChecked = _flow.Any(s => s.Kind == "FT");
    }
    private void Move(int delta)
    {
        int from = DgFlow.SelectedIndex, to = from + delta;
        if (from >= 0 && to >= 0 && to < _flow.Count) _flow.Move(from, to);
    }
    private void MoveUp_Click(object sender, RoutedEventArgs e) => Move(-1);
    private void MoveDown_Click(object sender, RoutedEventArgs e) => Move(1);
    private void EditIniLayout_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var original = ReadProduct();
            var sample = original.Files.Where(file => file.ConfigText.Length == 0 && File.Exists(file.FilePath))
                .Select(file => new CsvImportSource(file.FilePath, ArchiveEntry: file.ArchiveEntry, Worksheet: file.Worksheet))
                .FirstOrDefault(IniLayoutPreview.Supports);
            var config = ConfigLoader.Parse(original.ConfigText, original.Name.Length == 0 ? "config.ini" : original.Name + ".ini");
            var editor = new SettingsWindow(config, value =>
            {
                var draft = ProductCatalogStore.Clone(original);
                string text = value.IniText!;
                ProductIni.TryRead(text, draft);
                if (value.UuidTestNumbers.SequenceEqual(config.UuidTestNumbers) == false)
                    draft.UuidTestNumbers = string.Join(",", value.UuidTestNumbers);
                if (value.PreferGoodRetest != config.PreferGoodRetest)
                    draft.PreferGoodRetest = value.PreferGoodRetest;
                if (value.GoodRetestIncludePartialPass != config.GoodRetestIncludePartialPass)
                    draft.IncludePartialPass = value.GoodRetestIncludePartialPass;
                if (draft.PreferGoodRetest) draft.RetestMode = RetestMode.Last;
                VerifyRegisteredSteps(draft);
                draft.ConfigText = ProductIni.Write(ProductIni.ApplySharedRules(text, draft), draft);
                _configText = draft.ConfigText;
                Product = draft;
                _flow.Clear();
                foreach (var step in draft.Flow) _flow.Add(step);
                ShowProduct();
                TxtError.Text = "";
                return Task.CompletedTask;
            }, productDefaults: true, previewSource: sample,
            exportText: text =>
            {
                var draft = ProductCatalogStore.Clone(original);
                ProductIni.TryRead(text, draft);
                var settings = ConfigLoader.Parse(text);
                draft.UuidTestNumbers = string.Join(",", settings.UuidTestNumbers);
                draft.PreferGoodRetest = settings.PreferGoodRetest;
                draft.IncludePartialPass = settings.GoodRetestIncludePartialPass;
                if (draft.PreferGoodRetest) draft.RetestMode = RetestMode.Last;
                return ProductIni.Write(text, draft);
            }) { Owner = this };
            editor.Closed += (_, _) => IsEnabled = true;
            IsEnabled = false;
            try { editor.Show(); }
            catch { IsEnabled = true; throw; }
        }
        catch (Exception ex) { TxtError.Text = ex.Message; }
    }

    private ManagedProduct ReadProduct()
    {
        if (!DgFlow.CommitEdit(DataGridEditingUnit.Cell, true) || !DgFlow.CommitEdit(DataGridEditingUnit.Row, true))
            throw new InvalidDataException("请先修正流程中的温度输入。");
        var draft = ProductCatalogStore.Clone(Product);
        draft.Name = TxtName.Text.Trim();
        draft.Description = TxtDescription.Text.Trim();
        draft.UuidTestNumbers = string.Join(",", RetestIdentityService.ParseTestNumbers(TxtUuid.Text));
        draft.IncludePartialPass = IncludePartial.IsChecked == true;
        draft.PreferGoodRetest = PreferGoodRetest.IsChecked == true;
        draft.TestItemMatch = (ManagedTestItemMatch)CmbTestItemMatch.SelectedIndex;
        draft.MergeUseNewLimits = CmbMergeLimits.SelectedIndex == 1;
        draft.RetestMode = FirstMode.IsChecked == true ? RetestMode.First : RetestMode.Last;
        draft.Flow = _flow.ToList();
        string text = ConfigLoader.Parse(_configText).IniText!;
        draft.ConfigText = ProductIni.Write(ProductIni.ApplySharedRules(text, draft), draft);
        return draft;
    }

    private static void VerifyRegisteredSteps(ManagedProduct product)
    {
        if (product.Files.Any(f => !product.Flow.Any(s => s.Id == f.StageId) &&
            !(f.UseSpecifiedYield && f.StageId == "COMBINED:" + f.SpecifiedKind && product.Flow.Any(s => s.Kind == f.SpecifiedKind))))
            throw new InvalidDataException("该步骤已有登记文件，请先移除相应登记后再删除步骤。");
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var draft = ReadProduct();
            VerifyRegisteredSteps(draft);
            ProductYieldService.Validate(draft);
            Product = draft;
            DialogResult = true;
        }
        catch (Exception ex) { TxtError.Text = ex.Message; }
    }
}
