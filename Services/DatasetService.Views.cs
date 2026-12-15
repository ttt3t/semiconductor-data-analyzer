using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public static partial class DatasetService
{
    /// <summary>Share numeric storage and one row mapping across all selected columns.</summary>
    internal static CsvParseResult CreateView(CsvParseResult source, List<CsvRecord> records, IReadOnlySet<string>? testIds = null,
        int[]? sourceRows = null)
    {
        var items = new List<TestItemData>(testIds?.Count ?? source.Items.Count);
        if (sourceRows != null)
            BindColumns(sourceRows, null, new Dictionary<CsvRecord, int>(), r => r);
        else if (source.Records.All(r => r.GeneratedId != Guid.Empty) && records.All(r => r.GeneratedId != Guid.Empty))
            MapRows(r => r.GeneratedId);
        else
            MapRows(r => r.Id);

        void MapRows<TKey>(Func<CsvRecord, TKey> id) where TKey : notnull
        {
            var index = new Dictionary<TKey, int>(source.Records.Count);
            for (int row = 0; row < source.Records.Count; row++)
            {
                if ((row & 1023) == 0) AnalysisOperation.CheckCancellation();
                index.Add(id(source.Records[row]), row);
            }
            var rows = new int[records.Count];
            bool sameOrder = records.Count == source.Records.Count;
            List<int>? changedRows = null;
            for (int row = 0; row < records.Count; row++)
            {
                if ((row & 1023) == 0) AnalysisOperation.CheckCancellation();
                rows[row] = index[id(records[row])];
                sameOrder &= rows[row] == row;
                if (!ReferenceEquals(records[row].Measurements, source.Records[rows[row]].Measurements))
                    (changedRows ??= new()).Add(row);
            }
            BindColumns(sameOrder && changedRows == null ? null : rows, changedRows, index, id);
        }

        void BindColumns<TKey>(int[]? rows, List<int>? changedRows, Dictionary<TKey, int> index, Func<CsvRecord, TKey> id)
            where TKey : notnull
        {
            // Once the forward mapping is complete, errors only need the reverse lookup.
            if (source.Items.Any(item => item.Errors.Count != 0))
            {
                index.Clear();
                for (int row = 0; row < records.Count; row++)
                {
                    if ((row & 1023) == 0) AnalysisOperation.CheckCancellation();
                    index.Add(id(records[row]), row);
                }
            }
            foreach (var original in source.Items)
            {
                AnalysisOperation.CheckCancellation();
                if (testIds != null && !testIds.Contains(original.Id)) continue;
                var item = CloneItem(original);
                if (rows == null) item.Values = original.Values.ShareWithRows(records);
                else item.Values.InitializeView(original.Values, records, rows, item.Id, changedRows);
                item.Errors.Reset(item.Values.OnSsd ? records : null);
                foreach (var error in original.Errors)
                    if (index.TryGetValue(id(error), out int row) && records[row].Measurements.ContainsKey(item.Id))
                        item.Errors.AddRow(row, records[row]);
                item.Errors.Complete();
                items.Add(item);
            }
        }
        return new CsvParseResult
        {
            Items = items, Records = records, DeviceRows = BuildDeviceRows(records),
            SourceDescription = source.SourceDescription, StdfMetadata = source.StdfMetadata,
            ImportWarning = source.ImportWarning,
            StdfWaferOrigins = source.StdfWaferOrigins,
            SerialNumberNotice = source.SerialNumberNotice, ReassignedSerialNumberCount = source.ReassignedSerialNumberCount,
            RetestIdentitySignature = source.RetestIdentitySignature, RetestIdentityNotice = source.RetestIdentityNotice,
            MissingUuidCount = source.MissingUuidCount
        };
    }
}
