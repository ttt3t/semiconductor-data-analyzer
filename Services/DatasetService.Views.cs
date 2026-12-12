using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public static partial class DatasetService
{
    /// <summary>Share numeric storage and one row mapping across all selected columns.</summary>
    internal static CsvParseResult CreateView(CsvParseResult source, List<CsvRecord> records, IReadOnlySet<string>? testIds = null)
    {
        var sourceRows = new Dictionary<string, int>(source.Records.Count, StringComparer.Ordinal);
        for (int row = 0; row < source.Records.Count; row++)
        {
            if ((row & 1023) == 0) AnalysisOperation.CheckCancellation();
            sourceRows.Add(source.Records[row].Id, row);
        }
        var rows = new int[records.Count];
        var selected = new Dictionary<string, int>(records.Count, StringComparer.Ordinal);
        for (int row = 0; row < records.Count; row++)
        {
            AnalysisOperation.CheckCancellation();
            rows[row] = sourceRows[records[row].Id];
            selected.Add(records[row].Id, row);
        }
        var items = new List<TestItemData>(testIds?.Count ?? source.Items.Count);
        foreach (var original in source.Items)
        {
            AnalysisOperation.CheckCancellation();
            if (testIds != null && !testIds.Contains(original.Id)) continue;
            var item = CloneItem(original);
            item.Values.InitializeView(original.Values, records, rows, item.Id);
            item.Errors.Reset(item.Values.OnSsd ? records : null);
            foreach (var error in original.Errors)
                if (selected.TryGetValue(error.Id, out int row) && records[row].Measurements.ContainsKey(item.Id))
                    item.Errors.AddRow(row, records[row]);
            item.Errors.Complete();
            items.Add(item);
        }
        return new CsvParseResult
        {
            Items = items, Records = records, Devices = BuildDevices(records),
            SourceDescription = source.SourceDescription, StdfMetadata = source.StdfMetadata,
            ImportWarning = source.ImportWarning,
            StdfWaferOrigins = source.StdfWaferOrigins,
            SerialNumberNotice = source.SerialNumberNotice, ReassignedSerialNumberCount = source.ReassignedSerialNumberCount,
            RetestIdentitySignature = source.RetestIdentitySignature, RetestIdentityNotice = source.RetestIdentityNotice,
            MissingUuidCount = source.MissingUuidCount
        };
    }
}
