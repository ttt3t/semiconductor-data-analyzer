namespace SemiconductorCsvAnalyzer.Models;

public sealed class TestItemData
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public TestItemFocus Focus { get; set; } = new();
    public int ColumnIndex { get; set; }
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    // Management metadata belongs to the open view, never to the reusable file cache.
    internal string StepTemperature { get; set; } = "";
    internal int StepIndex { get; set; }
    // Shared by all rounds. A missing reading leaves its chip's position empty.
    internal RetestAxis? RetestAxis { get; set; }
    internal string AnalysisLabel => StepTemperature.Length == 0 ? DisplayName : $"{StepTemperature} · {DisplayName}";
    public string TestNumber { get; set; } = "";
    public string BaseTestNumber => Services.TestNumberLabel.Base(TestNumber);
    internal string StdfChannel { get; set; } = "";
    internal string? UnitMergeNumber { get; set; }
    internal int UnitMergeSlot { get; set; }
    internal string? UnitMergeDisplayName { get; set; }
    public string SBin { get; set; } = "";
    public string HBin { get; set; } = "";
    public string Unit { get; set; } = "";
    // Presentation only. Raw columns, thresholds and UUID identities keep source units.
    public bool IsStdfMeasurement { get; set; }
    public StdfLimitDisplay? StdfLowLimitDisplay { get; set; }
    public StdfLimitDisplay? StdfHighLimitDisplay { get; set; }
    public double DisplayFactor { get; set; } = 1;
    public string DisplayUnit { get; set; } = "";
    public string ShownUnit => DisplayUnit.Length > 0 ? DisplayUnit : Unit;
    public double? DisplayLowLimit => LowLimit * DisplayFactor;
    public double? DisplayHighLimit => HighLimit * DisplayFactor;
    public double? LowLimit { get; set; }
    public double? HighLimit { get; set; }
    internal string? NonNumericLowLimitText { get; set; }
    internal string? NonNumericHighLimitText { get; set; }
    public TestValueColumn Values { get; internal set; } = new();
    public TestErrorRows Errors { get; } = new();
}

internal sealed record RetestAxis(IReadOnlyList<CsvRecord> Firsts, TestValueColumn Baseline, string TestName);
