namespace SemiconductorCsvAnalyzer.Models;

/// <summary>Local presentation preferences, deliberately separate from the analysis INI.</summary>
public sealed class UiPreferences
{
    public bool CompactTable { get; set; } = true;
    public bool ShowColumnFilters { get; set; } = true;
    public bool AlternateRows { get; set; } = true;
    public bool FlatStack { get; set; }
    public RunSelectionMode RunSelection { get; set; } = RunSelectionMode.SerialNumber;
    public StdfImportMode DefaultStdfMode { get; set; } = StdfImportMode.Advantest93K;

    public UiPreferences Clone() => (UiPreferences)MemberwiseClone();
}
