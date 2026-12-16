namespace SemiconductorCsvAnalyzer.Models;

public readonly record struct Rgb(byte R, byte G, byte B)
{
    public override string ToString() => $"#{R:X2}{G:X2}{B:X2}";
}

public sealed record ChartColors
{
    public static ChartColors Default { get; } = new();
    public Rgb HistogramPass { get; init; } = new(70, 130, 180);
    public Rgb HistogramFail { get; init; } = new(220, 90, 90);
    public Rgb ScatterPass { get; init; } = new(20, 100, 20);
    public Rgb ScatterFail { get; init; } = new(220, 60, 60);
    public Rgb ScatterMark { get; init; } = new(30, 120, 200);
    public Rgb ScatterLine { get; init; } = new(30, 120, 200);
}

/// <summary>Local presentation preferences, deliberately separate from the analysis INI.</summary>
public sealed class UiPreferences
{
    public bool CompactTable { get; set; } = true;
    public bool ShowColumnFilters { get; set; } = true;
    public bool AlternateRows { get; set; } = true;
    public bool FlatStack { get; set; }
    public ChartColors ChartColors { get; set; } = ChartColors.Default;
    public RunSelectionMode RunSelection { get; set; } = RunSelectionMode.SerialNumber;
    public StdfImportMode DefaultStdfMode { get; set; } = StdfImportMode.Advantest93K;

    public UiPreferences Clone() => (UiPreferences)MemberwiseClone();
}
