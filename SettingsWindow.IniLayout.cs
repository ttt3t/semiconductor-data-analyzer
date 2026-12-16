using SemiconductorCsvAnalyzer.Models;
using SemiconductorCsvAnalyzer.Services;

namespace SemiconductorCsvAnalyzer;

public partial class SettingsWindow
{
    private void ShowLayoutEditor()
    {
        var targets = _layoutSources.Select((source, index) => new IniLayoutView.Target(index,
                source with { ConfigText = _sourceDrafts.GetValueOrDefault(index, source.ConfigText) }))
            .Where(target => target.Source.ConfigText.Length > 0 && IniLayoutPreview.Supports(target.Source)).ToList();
        if (targets.Count > 0)
            targets.Insert(0, new(-1, (_previewSource ?? new CsvImportSource("")) with { ConfigText = _iniText },
                _fixedTestMode ? "产品默认配置" : "默认配置"));
        LayoutEditor.Configure(_iniText, _previewSource, targets, _fileName);
    }

    private Dictionary<int, string> CollectSourceDrafts(IReadOnlyDictionary<int, string> layoutChanges)
    {
        var drafts = new Dictionary<int, string>(_sourceDrafts);
        foreach (var (index, text) in layoutChanges)
        {
            if (text == OriginalSourceIni(index)) drafts.Remove(index);
            else drafts[index] = text;
        }
        return drafts;
    }

    private string OriginalSourceIni(int index) => ConfigLoader.Parse(_layoutSources[index].ConfigText, _fileName).IniText!;

    private void KeepSourceDrafts(Dictionary<int, string> drafts)
    {
        _sourceDrafts.Clear();
        foreach (var (index, text) in drafts) _sourceDrafts.Add(index, text);
    }

    private void AdoptCsvFormat(AnalyzerConfig selected)
    {
        var draft = ReadDraft();
        string layout = IniLayoutEditor.CopyReadLayout(draft.Config.IniText!, selected);
        var config = ConfigLoader.Parse(layout, _fileName);
        KeepSourceDrafts(draft.Sources);
        ShowConfig(config);
        SettingsTabs.SelectedItem = IniLayoutTab;
    }

    private void ShowPreferences(UiPreferences preferences)
    {
        ChkCompactTable.IsChecked = preferences.CompactTable;
        ChkShowColumnFilters.IsChecked = preferences.ShowColumnFilters;
        ChkAlternateRows.IsChecked = preferences.AlternateRows;
        StackStyle.SelectedIndex = preferences.FlatStack ? 1 : 0;
        ColorEditor.Colors = preferences.ChartColors;
        RunSelection.SelectedIndex = preferences.RunSelection == RunSelectionMode.WaferCoordinates ? 1 : 0;
        DefaultStdfMode.SelectedIndex = preferences.DefaultStdfMode == StdfImportMode.Advantest93K ? 1 : 0;
    }

    private UiPreferences ReadPreferences() => new()
    {
        CompactTable = ChkCompactTable.IsChecked == true,
        ShowColumnFilters = ChkShowColumnFilters.IsChecked == true,
        AlternateRows = ChkAlternateRows.IsChecked == true,
        FlatStack = StackStyle.SelectedIndex == 1,
        ChartColors = ColorEditor.Colors,
        RunSelection = RunSelection.SelectedIndex == 1 ? RunSelectionMode.WaferCoordinates : RunSelectionMode.SerialNumber,
        DefaultStdfMode = DefaultStdfMode.SelectedIndex == 1 ? StdfImportMode.Advantest93K : StdfImportMode.Standard
    };

    private static (bool Compact, bool Filters, bool Alternating, bool FlatStack, RunSelectionMode Run, StdfImportMode Stdf, ChartColors Colors) PreferenceValues(UiPreferences value) =>
        (value.CompactTable, value.ShowColumnFilters, value.AlternateRows, value.FlatStack, value.RunSelection, value.DefaultStdfMode, value.ChartColors);
}
