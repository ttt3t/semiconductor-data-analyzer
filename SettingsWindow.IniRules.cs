using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer;

public partial class SettingsWindow
{
    private sealed record Setting(string Section, string Key, string Original, Func<string> Read);
    private readonly List<Setting> _settings = new();

    private void ShowIniRules(AnalyzerConfig config)
    {
        _settings.Clear();
        var identity = UseRulesPanel(IniIdentityTab);
        var mode = new ComboBox { ItemsSource = new[] { "CP", "FT" }, SelectedIndex = (_managedTestMode ?? config.TestMode) == TestAnalysisMode.FT ? 1 : 0,
            IsEnabled = !_fixedTestMode };
        string configuredMode = config.TestMode.ToString();
        if (!_fixedTestMode)
            _settings.Add(new("RetestIdentity", "TestMode", configuredMode, () => (string?)mode.SelectedItem ?? configuredMode));
        AddInput(identity, "测试模式", mode);
        var uuid = AddValue(identity, "RetestIdentity", "UuidTestNumbers", "FT UUID 测试编号", string.Join(",", config.UuidTestNumbers));
        var preview = new Button { Content = "预览 UUID…", Style = (Style)FindResource("WorkspaceButton"),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new(155, 0, 0, 10) };
        preview.Click += async (_, _) =>
        {
            try
            {
                var window = new FtUuidWindow(uuid.Text, _data, ConfigLoader.Parse(_iniText, _fileName));
                if (await IndependentWindow.ShowAsync(window) && IsVisible) uuid.Text = window.TestNumbers;
            }
            catch (Exception ex) { TxtStatus.Text = ex.Message; }
        };
        identity.Children.Add(preview);
        AddSwitch(identity, "RetestSelection", "PreferGoodRetest", "良品优先", config.PreferGoodRetest);
        AddSwitch(identity, "RetestSelection", "GoodRetestIncludePartialPass", "良品包含 PartialPass", config.GoodRetestIncludePartialPass);

        var bin = UseRulesPanel(IniBinsTab);
        AddValue(bin, "HBINClassification", "PassHBins", "HBIN Pass", string.Join(",", config.PassHBins));
        AddValue(bin, "HBINClassification", "PartialPassHBins", "HBIN PartialPass", string.Join(",", config.PartialPassHBins));
        AddOptionalBins(bin, "PassSBins", "SBIN Pass", config.PassSBins);
        AddOptionalBins(bin, "PartialPassSBins", "SBIN PartialPass", config.PartialPassSBins);
        AddSection(bin, "SBinCategories", "SBIN 分类", config.SBinCategories.Select(pair => pair.Key + "=" + string.Join(",", pair.Value)));
        AddSection(bin, "SBinDescriptions", "SBIN 释义", config.SBinDescriptions.Select(pair => pair.Key + "=" + pair.Value));

        var prediction = UseRulesPanel(IniPredictionTab);
        AddValue(prediction, "PredictionContext", "Product", "默认产品", config.Product);
        AddValue(prediction, "PredictionContext", "Program", "默认程序", config.Program);
        AddValue(prediction, "PredictionContext", "Lot", "默认批次", config.Lot);
        AddValue(prediction, "PredictionContext", "NotApplicableTokens", "不适用标记", string.Join(",", config.NotApplicableTokens));
        AddValue(prediction, "PredictionContext", "MissingTokens", "未测标记", string.Join(",", config.MissingTokens));
        AddSection(prediction, "ProgramCompatibility", "兼容程序组", config.ProgramCompatibility.Select(pair => pair.Key + "=" + string.Join(",", pair.Value)));

        var display = UseRulesPanel(IniDisplayTab);
        AddValue(display, "Display", "DecimalPlaces", "小数位数", config.DecimalPlaces.ToString(CultureInfo.InvariantCulture));
        AddValue(display, "Display", "MaxTableRows", "原始值表最大行数", config.MaxTableRows.ToString(CultureInfo.InvariantCulture));
        AddSwitch(display, "Histogram", "IncludeOutOfLimitData", "直方图纳入超限值", config.IncludeOutOfLimitData);
    }

    private static StackPanel UseRulesPanel(TabItem tab)
    {
        var fields = new StackPanel { Margin = new(16), MaxWidth = 750 };
        tab.Content = new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        return fields;
    }

    private static void AddInput(StackPanel panel, string label, Control input)
    {
        var row = new DockPanel { Margin = new(0, 0, 0, 9) };
        var caption = new TextBlock { Text = label, Width = 155, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(caption, Dock.Left);
        row.Children.Add(caption);
        row.Children.Add(input);
        AutomationProperties.SetName(input, label);
        panel.Children.Add(row);
    }

    private TextBox AddValue(StackPanel panel, string section, string key, string label, string original)
    {
        var box = new TextBox { Text = original, Padding = new(5, 3, 5, 3) };
        AddInput(panel, label, box);
        _settings.Add(new(section, key, original, () => box.Text.Trim()));
        return box;
    }

    private void AddSwitch(StackPanel panel, string section, string key, string label, bool original)
    {
        var box = new CheckBox { Content = label, IsChecked = original, Margin = new(0, 0, 0, 10) };
        panel.Children.Add(box);
        _settings.Add(new(section, key, original.ToString(), () => (box.IsChecked == true).ToString()));
    }

    private void AddOptionalBins(StackPanel panel, string key, string label, List<string>? values)
    {
        var inherited = new CheckBox { Content = "默认", IsChecked = values == null, Margin = new(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center };
        var box = new TextBox { Text = values == null ? "" : string.Join(",", values), IsEnabled = values != null, Padding = new(5, 3, 5, 3) };
        inherited.Checked += (_, _) => box.IsEnabled = false;
        inherited.Unchecked += (_, _) => box.IsEnabled = true;
        var row = new DockPanel();
        DockPanel.SetDock(inherited, Dock.Right);
        row.Children.Add(inherited);
        row.Children.Add(box);
        var caption = new TextBlock { Text = label, Width = 155, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(caption, Dock.Left);
        var field = new DockPanel { Margin = new(0, 0, 0, 9) };
        field.Children.Add(caption);
        field.Children.Add(row);
        panel.Children.Add(field);
        AutomationProperties.SetName(box, label);
        AutomationProperties.SetName(inherited, label + " 默认");
        _settings.Add(new("SBINClassification", key, values == null ? "\0" : string.Join(",", values),
            () => inherited.IsChecked == true ? "\0" : box.Text.Trim()));
    }

    private void AddSection(StackPanel panel, string section, string label, IEnumerable<string> entries)
    {
        string original = string.Join("\n", entries);
        var box = new TextBox { Text = original, AcceptsReturn = true, MinHeight = 75, MaxHeight = 150,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(5, 3, 5, 3) };
        AddInput(panel, label, box);
        _settings.Add(new(section, "", original, () => box.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim()));
    }

    private string ReadIniRules(string configuration)
    {
        foreach (var setting in _settings)
        {
            string value = setting.Read();
            if (value == setting.Original) continue;
            if (setting.Key.Length == 0)
            {
                if (value.Split('\n').Any(line => line.TrimStart().StartsWith('[')))
                    throw new InvalidDataException($"[{setting.Section}] 中只能填写键和值。");
                configuration = IniLayoutEditor.ReplaceSection(configuration, setting.Section, value);
            }
            else if (value == "\0") configuration = IniLayoutEditor.RemoveKey(configuration, setting.Key);
            else configuration = IniLayoutEditor.UpdateValues(configuration, new[] { (setting.Section, setting.Key, value) });
        }
        return configuration;
    }
}
