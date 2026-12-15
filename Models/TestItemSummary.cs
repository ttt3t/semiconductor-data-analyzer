using System.ComponentModel;

namespace SemiconductorCsvAnalyzer.Models;

public sealed class TestItemSummary : INotifyPropertyChanged
{
    public const string CombinedSite = "ALL";
    public const string CombinedWafer = "ALL";

    public TestItemData Data { get; set; } = null!;

    public string TestNumber => Data.TestNumber;
    public string DisplayName => Data.DisplayName;
    public string StepTemperature => Data.StepTemperature;
    public string SBin => Data.SBin;
    public string HBin => Data.HBin;
    public string Unit => Data.ShownUnit;

    // Null is the combined scope. "ALL" is also a valid source label.
    internal string? SiteFilter { get; set; }
    public string Site { get => SiteFilter ?? CombinedSite; set => SiteFilter = value; }
    public string Wafer { get; set; } = CombinedWafer;
    // Keep this explicit: a source wafer may itself be named "ALL".
    public bool IsWaferCombined { get; set; } = true;
    public string LslText { get; set; } = "-";
    public string UslText { get; set; } = "-";
    public LimitPresentation LslPresentation { get; set; }
    public LimitPresentation UslPresentation { get; set; }

    public long TestNumberValue { get; set; }
    public int Count { get; set; }
    public int Fails { get; set; }
    public double? Max { get; set; }
    public double? Min { get; set; }
    public double Mean { get; set; }
    private double? _runValue;
    // Only this cell changes when browsing a Run. Statistical bindings stay OneTime.
    public double? RunValue
    {
        get => _runValue;
        set
        {
            if (_runValue == value) return;
            _runValue = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RunValue)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RunValueFails)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    public bool RunValueFails => RunValue is double value && double.IsFinite(value) && Data != null &&
        (Data.DisplayLowLimit is double low && value < low || Data.DisplayHighLimit is double high && value > high);
    public double? Median { get; set; }
    public double Sigma { get; set; }
    public double? RobustMean { get; set; }
    public double? RobustSigma { get; set; }
    public double? Cpk { get; set; }
    public double? Cp { get; set; }
    public double InSpecPercent { get; set; }
    public double? SiteSigma { get; set; }
    public int Eorr { get; set; }

    public double SiteSort => NumericText.SortKey(Site);
    public double SBinSort => NumericText.SortKey(SBin);
    public double HBinSort => NumericText.SortKey(HBin);
    public double LslSort => NumericText.SortKey(Data?.DisplayLowLimit);
    public double UslSort => NumericText.SortKey(Data?.DisplayHighLimit);

    public bool IsCombined => SiteFilter == null;
}
