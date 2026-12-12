using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text;
using SemiconductorCsvAnalyzer.Models;

namespace SemiconductorCsvAnalyzer.Services;

public static class IntegratedCsvService
{
    private const string Marker = "#CSVAnalyzerIntegrated,1";
    private const string Marker2 = "#CSVAnalyzerIntegrated,2";
    private const string Marker3 = "#CSVAnalyzerIntegrated,3";
    private const string Marker4 = "#CSVAnalyzerIntegrated,4";
    private const string Marker5 = "#CSVAnalyzerIntegrated,5";
    private const string ExtendedPrefix = "#CSVAnalyzerIntegrated,6,";
    private const int IdentityColumns = 10;
    private static readonly string[] ContextHeaders = { "Product", "Program", "Lot" };
    private static readonly string[] SourceSerialHeaders = { "OriginalSerialNumber", "SerialNumberReassigned" };
    private static readonly string[] UuidHeaders = { "FtUuid", "UuidTestNumbers" };
    private static readonly string[] UuidEncodingHeader = { "UuidEncoding" };
    private static readonly string[] Headers = { "Wafer", "RecordId", "SerialNumber", "X", "Y", "Site", "Result", "SBIN", "HBIN", "MeasuredTests" };

    public static bool IsIntegrated(string path)
    {
        using var file = SourceFileReader.Open(path);
        using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return EffectiveMarker(reader.ReadLine(), out _) != null;
    }
    private static string? EffectiveMarker(string? marker, out bool extended)
    {
        extended = marker != null && marker.StartsWith(ExtendedPrefix, StringComparison.Ordinal);
        if (extended && marker!.Length == ExtendedPrefix.Length + 1) marker = "#CSVAnalyzerIntegrated," + marker[^1];
        return marker is Marker or Marker2 or Marker3 or Marker4 or Marker5 ? marker : null;
    }

    public static void Save(string path, CsvParseResult data)
        => SaveRows(path, data.Items, data.Records);

    public static int Save(string path, CsvParseResult data, IReadOnlyCollection<string> wafers, RetestMode mode,
        double? outlierSigma = null, AnalyzerConfig? config = null, bool overwrite = true, CsvParseResult? history = null)
    {
        if (outlierSigma.HasValue && (!double.IsFinite(outlierSigma.Value) || outlierSigma.Value <= 0))
            throw new ArgumentOutOfRangeException(nameof(outlierSigma), "离群阈值必须大于 0 且为有限数字。");
        var records = SelectRecords(data, wafers, mode, config, history);
        var bounds = outlierSigma.HasValue ? CalculateOutlierBounds(data.Items, records, outlierSigma.Value) : null;
        SaveRows(path, data.Items, records, bounds, overwrite);
        return records.Count;
    }

    internal static List<CsvRecord> SelectRecords(CsvParseResult data, IReadOnlyCollection<string> wafers, RetestMode mode, AnalyzerConfig? config = null,
        CsvParseResult? history = null)
    {
        var selected = wafers.ToHashSet(StringComparer.Ordinal);
        if (selected.Count == 0 || selected.Except(data.Wafers).Any())
            throw new InvalidDataException("请至少选择一个有效晶圆。");
        // Site, wafer and column filters restrict output, never the history used to pick a retest.
        var records = DatasetService.SelectRetestRecords((history ?? data).Records, mode, config);
        if (history == null || ReferenceEquals(history, data))
            return selected.Count == data.Wafers.Count ? records : records.Where(r => selected.Contains(r.WaferId)).ToList();

        var visible = data.Records.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var result = new List<CsvRecord>();
        foreach (var row in records)
        {
            AnalysisOperation.CheckCancellation();
            if (!selected.Contains(row.WaferId) || !visible.TryGetValue(row.Id, out var scoped)) continue;
            if (ReferenceEquals(row, scoped)) { result.Add(row); continue; }
            var values = row.Measurements.SelectKeys(scoped.Measurements.ContainsKey);
            if (values.Count == 0 && row.Measurements.Count != 0) continue;
            if (ReferenceEquals(values, row.Measurements)) result.Add(row);
            else
            {
                var copy = DatasetService.CloneRecord(row);
                copy.Measurements = values;
                result.Add(copy);
            }
        }
        return result;
    }

    internal static (double Lower, double Upper)[] CalculateOutlierBounds(IReadOnlyList<TestItemData> items,
        IReadOnlyList<CsvRecord> records, double multiplier)
    {
        // Row-order reads reuse a pooled row buffer. Only one accumulator
        // per item is retained; do not rebuild columns or allocate per-cell objects.
        var stats = new (int Count, double Mean, double M2)[items.Count];
        byte[]? rowBuffer = null;
        MeasurementSchema? lastSchema = null;
        int[]? schemaIndices = null;
        try
        {
            foreach (var record in records)
            {
                AnalysisOperation.CheckCancellation();
                var measurements = record.Measurements;
                if (measurements.IsOnDisk && measurements.Schema is { } schema)
                {
                    if (measurements.Count == 0) continue;
                    if (!ReferenceEquals(schema, lastSchema))
                    {
                        lastSchema = schema;
                        schemaIndices = new int[items.Count];
                        for (int i = 0; i < items.Count; i++)
                            schemaIndices[i] = schema.Indices.TryGetValue(items[i].Id, out int idx) ? idx : -1;
                    }
                    var rawRow = measurements.ReadRow(ref rowBuffer);
                    var indices = schemaIndices!;
                    for (int i = 0; i < items.Count; i++)
                    {
                        int col = indices[i];
                        if (col < 0 || !measurements.PresentAt(col)) continue;
                        double value;
                        if (rawRow.IsNumeric(col))
                            value = rawRow.ReadNumeric(col);
                        else if (!DatasetService.TryValue(rawRow.RawTextSpan(col), out value))
                            continue;
                        ref var stat = ref stats[i];
                        stat.Count++;
                        double delta = value - stat.Mean;
                        stat.Mean += delta / stat.Count;
                        stat.M2 += delta * (value - stat.Mean);
                    }
                }
                else
                {
                    for (int i = 0; i < items.Count; i++)
                        if (measurements.TryGetText(items[i].Id, out var raw) && DatasetService.TryValue(raw, out double value))
                        {
                            ref var stat = ref stats[i];
                            stat.Count++;
                            double delta = value - stat.Mean;
                            stat.Mean += delta / stat.Count;
                            stat.M2 += delta * (value - stat.Mean);
                        }
                }
            }
        }
        finally
        {
            if (rowBuffer != null) ArrayPool<byte>.Shared.Return(rowBuffer);
        }
        return stats.Select(stat =>
        {
            double radius = stat.Count == 0 ? double.NaN : multiplier * Math.Sqrt(Math.Max(0, stat.M2 / stat.Count));
            // No numeric population (or overflow): never discard values on an undefined bound.
            return stat.Count == 0 || !double.IsFinite(stat.Mean) || double.IsNaN(radius)
                ? (double.NegativeInfinity, double.PositiveInfinity) : (stat.Mean - radius, stat.Mean + radius);
        }).ToArray();
    }

    internal static void SaveRows(string path, IReadOnlyList<TestItemData> items, IReadOnlyList<CsvRecord> records,
        (double Lower, double Upper)[]? outlierBounds = null, bool overwrite = true)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[]? rowBuffer = null;
        try
        {
            using (var writer = new StreamWriter(temp, false, new UTF8Encoding(true), 65536))
            {
                bool ftIdentity = records.Any(r => r.RetestUuid != null);
                bool sourceSerial = ftIdentity || records.Any(r => r.OriginalSerialNumber != null);
                bool context = sourceSerial || records.Any(r => r.Product.Length + r.Program.Length + r.Lot.Length > 0);
                int identityCount = IdentityColumns + (context ? 3 : 0) + (sourceSerial ? 2 : 0) + (ftIdentity ? 3 : 0);
                string marker = ftIdentity ? Marker5 : sourceSerial ? Marker3 : context ? Marker2 : Marker;
                bool extended = items.Any(i => i.UnitMergeSlot > 0) || ftIdentity && items.Any(i => i.DisplayFactor != 1) ||
                    records.Any(r => r.Measurements.Schema?.UnitFactors != null || r.PreferCachedUuid);
                writer.WriteLine(extended ? ExtendedPrefix + marker[^1] : marker);
                void Row(IEnumerable<string> fields) => writer.WriteLine(string.Join(",", fields.Select(Escape)));
                void Metadata(string label, Func<TestItemData, string> value) =>
                    Row(new[] { label }.Concat(Enumerable.Repeat("", identityCount - 1)).Concat(items.Select(value)));
                Row(Headers.Concat(context ? ContextHeaders : Array.Empty<string>())
                    .Concat(sourceSerial ? SourceSerialHeaders : Array.Empty<string>())
                    .Concat(ftIdentity ? UuidHeaders.Concat(UuidEncodingHeader) : Array.Empty<string>()).Concat(items.Select(i => i.Name)));
                Metadata("#TestNumber", i => i.TestNumber);
                Metadata("#LSL", i => LimitText(i.DisplayLowLimit, i.NonNumericLowLimitText));
                Metadata("#USL", i => LimitText(i.DisplayHighLimit, i.NonNumericHighLimitText));
                Metadata("#Unit", i => i.ShownUnit);
                Metadata("#SBIN", i => i.SBin);
                Metadata("#HBIN", i => i.HBin);
                Metadata("#DisplayName", i => i.DisplayName);
                if (extended) Metadata("#UnitMerge", UnitConversion.ExportMerge);
                var presence = new char[items.Count];
                var values = new string[items.Count];
                MeasurementSchema? lastSchema = null;
                int[]? schemaIndices = null;
                foreach (var record in records)
                {
                    AnalysisOperation.CheckCancellation();
                    var measurements = record.Measurements;
                    if (measurements.IsOnDisk && measurements.Schema is { } schema)
                    {
                        if (!ReferenceEquals(schema, lastSchema))
                        {
                            lastSchema = schema;
                            schemaIndices = new int[items.Count];
                            for (int i = 0; i < items.Count; i++)
                                schemaIndices[i] = schema.Indices.TryGetValue(items[i].Id, out int idx) ? idx : -1;
                        }
                        var rawRow = measurements.Count > 0 ? measurements.ReadRow(ref rowBuffer) : null;
                        var indices = schemaIndices!;
                        for (int i = 0; i < items.Count; i++)
                        {
                            int col = indices[i];
                            bool present = col >= 0 && rawRow != null && measurements.PresentAt(col);
                            if (!present)
                            {
                                presence[i] = '0';
                                values[i] = "";
                                continue;
                            }
                            if (rawRow!.IsNumeric(col))
                            {
                                double num = rawRow.ReadNumeric(col);
                                if (outlierBounds != null && (num < outlierBounds[i].Lower || num > outlierBounds[i].Upper))
                                {
                                    presence[i] = '0';
                                    values[i] = "";
                                }
                                else
                                {
                                    presence[i] = '1';
                                    values[i] = num.ToString("R", CultureInfo.InvariantCulture);
                                }
                            }
                            else
                            {
                                var raw = rawRow.RawTextSpan(col);
                                if (outlierBounds != null && DatasetService.TryValue(raw, out double value) &&
                                    (value < outlierBounds[i].Lower || value > outlierBounds[i].Upper))
                                {
                                    presence[i] = '0';
                                    values[i] = "";
                                }
                                else
                                {
                                    presence[i] = '1';
                                    values[i] = raw.IsEmpty ? "" : raw.ToString();
                                }
                            }
                        }
                    }
                    else
                    {
                        // Presence distinguishes an untested item from an actually blank measurement.
                        for (int i = 0; i < items.Count; i++)
                        {
                            bool present = measurements.TryGetText(items[i].Id, out var raw);
                            if (present && outlierBounds != null && DatasetService.TryValue(raw, out double value) &&
                                (value < outlierBounds[i].Lower || value > outlierBounds[i].Upper)) present = false;
                            // Removed values are absent, not new blank-value errors. Do not mutate the source.
                            presence[i] = present ? '1' : '0';
                            values[i] = present ? raw.ToString() : "";
                        }
                    }
                    for (int i = 0; i < items.Count; i++)
                        if (presence[i] == '1') values[i] = MeasurementDisplay.ExportText(items[i], values[i]);
                    Row(new[] { record.WaferId, record.Id, record.SerialNumber, record.X?.ToString(CultureInfo.InvariantCulture) ?? "",
                        record.Y?.ToString(CultureInfo.InvariantCulture) ?? "", record.Site, record.Result, record.SBin, record.HBin, new string(presence) }
                        .Concat(context ? new[] { record.Product, record.Program, record.Lot } : Array.Empty<string>())
                        .Concat(sourceSerial ? new[] { record.OriginalSerialNumber ?? "", record.OriginalSerialNumber != null ? "1" : "0" } : Array.Empty<string>())
                        .Concat(ftIdentity ? new[] { record.RetestUuid ?? "", record.UuidTestNumbers, record.UuidEncoding.ToString(CultureInfo.InvariantCulture) } : Array.Empty<string>()).Concat(values));
                }
            }
            AnalysisOperation.CheckCancellation();
            File.Move(temp, path, overwrite);
        }
        finally
        {
            if (rowBuffer != null) ArrayPool<byte>.Shared.Return(rowBuffer);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public static CsvParseResult Load(string path)
        => LoadCore(path, null);

    internal static CsvParseResult LoadCore(string path, AnalyzerConfig? yieldConfig, Action<CsvRecord>? yieldRow = null)
    {
        using var file = SourceFileReader.Open(path);
        var stamp = new SourceFileStamp(file);
        using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 65536, leaveOpen: true);
        using var rows = CsvText.ReadExactRecords(reader, AnalysisOperation.Token).GetEnumerator();
        string[]? ReadFields()
        {
            // Reuse the ordinary CSV reader. TextFieldParser creates large temporary
            // substrings for wide integrated records (thousands of measurements).
            while (rows.MoveNext())
                if (!string.IsNullOrWhiteSpace(rows.Current)) return CsvParser.ParseLine(rows.Current, ',', true);
            return null;
        }
        var marker = ReadFields();
        string? effectiveMarker = EffectiveMarker(marker == null ? null : string.Join(",", marker), out bool extended);
        bool uuidEncoding = effectiveMarker == Marker5;
        bool ftIdentity = uuidEncoding || effectiveMarker == Marker4;
        bool sourceSerial = ftIdentity || effectiveMarker == Marker3;
        bool context = sourceSerial || effectiveMarker == Marker2;
        int identityCount = IdentityColumns + (context ? 3 : 0) + (sourceSerial ? 2 : 0) + (ftIdentity ? 2 : 0) + (uuidEncoding ? 1 : 0);
        if (effectiveMarker == null) throw new InvalidDataException("不支持的整合 CSV 格式。");
        var header = ReadFields() ?? throw new InvalidDataException("整合 CSV 缺少表头。");
        if (header.Length < identityCount || !header.Take(identityCount).SequenceEqual(Headers.Concat(context ? ContextHeaders : Array.Empty<string>())
            .Concat(sourceSerial ? SourceSerialHeaders : Array.Empty<string>())
            .Concat(ftIdentity ? UuidHeaders : Array.Empty<string>()).Concat(uuidEncoding ? UuidEncodingHeader : Array.Empty<string>())))
            throw new InvalidDataException("整合 CSV 表头不完整。");
        string[] Metadata(string name)
        {
            var row = ReadFields();
            if (row == null || row.Length != header.Length || row[0] != name)
                throw new InvalidDataException($"整合 CSV 缺少或损坏了 {name} 定义。");
            return row;
        }
        var numbers = Metadata("#TestNumber"); var lsl = Metadata("#LSL"); var usl = Metadata("#USL");
        var units = Metadata("#Unit"); var sbin = Metadata("#SBIN"); var hbin = Metadata("#HBIN"); var names = Metadata("#DisplayName");
        var mergeDefinitions = extended ? Metadata("#UnitMerge") : null;
        var items = Enumerable.Range(identityCount, header.Length - identityCount).Select(c =>
        {
            var lower = DatasetService.ParseLimit(lsl[c]);
            var upper = DatasetService.ParseLimit(usl[c]);
            return new TestItemData
            {
                ColumnIndex = c, Name = header[c], DisplayName = names[c], TestNumber = numbers[c],
                LowLimit = lower.Number, HighLimit = upper.Number, Unit = units[c], SBin = sbin[c], HBin = hbin[c],
                NonNumericLowLimitText = lower.Text, NonNumericHighLimitText = upper.Text
            };
        }).ToList();
        if (mergeDefinitions != null)
            for (int i = 0; i < items.Count; i++) UnitConversion.ReadMerge(items[i], mergeDefinitions[identityCount + i]);
        int? Coordinate(string text) => text.Length == 0 ? null : int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? value : throw new InvalidDataException("整合 CSV 的坐标无效。");
        var records = new List<CsvRecord>();
        var schema = new MeasurementSchema(items.Select(i => i.Id));
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var projection = yieldConfig != null ? new YieldReadProjection(items, yieldConfig, yieldRow) : null;
        var rawStore = projection != null ? null : new RawMeasurementStore();
        var measurements = new string?[items.Count];
        try
        {
            using (ImportProgress.Stage(0, .75, "读取整合 CSV"))
            while (ReadFields() is { } row)
            {
                AnalysisOperation.CheckCancellation();
                if ((ids.Count & 255) == 0) ImportProgress.Report((double)file.Position / Math.Max(1, file.Length));
                if (row.Length != header.Length || string.IsNullOrWhiteSpace(row[0]) || string.IsNullOrEmpty(row[1]) || !ids.Add(row[1]) ||
                    row[9].Length != items.Count || row[9].Any(c => c != '0' && c != '1') ||
                    sourceSerial && (row[14] is not ("0" or "1") || row[14] == "0" && row[13].Length > 0) ||
                    uuidEncoding && row[17] is not ("0" or "1"))
                    throw new InvalidDataException("整合 CSV 的数据行、wafer、记录标识或测试项标识无效。");
                var record = new CsvRecord
                {
                    WaferId = row[0], Id = row[1], SerialNumber = row[2], X = Coordinate(row[3]), Y = Coordinate(row[4]),
                    OriginalSerialNumber = sourceSerial && row[14] == "1" ? row[13] : null,
                    IsFtIdentity = ftIdentity, RetestUuid = ftIdentity ? row[15] : null, UuidTestNumbers = ftIdentity ? row[16] : "",
                    UuidEncoding = uuidEncoding ? int.Parse(row[17], CultureInfo.InvariantCulture) : 0,
                    PreferCachedUuid = extended && uuidEncoding,
                    Site = row[5], Result = row[6], SBin = row[7], HBin = row[8],
                    Product = context ? row[10] : "", Program = context ? row[11] : "", Lot = context ? row[12] : ""
                };
                for (int i = 0; i < items.Count; i++)
                {
                    if (row[9][i] == '1') measurements[i] = row[identityCount + i];
                    else if (row[identityCount + i].Length != 0) throw new InvalidDataException("未测试项包含测量值，整合 CSV 数据不一致。");
                    else measurements[i] = null;
                }
                if (projection != null) projection.Capture(record, measurements);
                else record.Measurements = rawStore!.Append(schema, measurements);
                if (yieldRow == null) records.Add(record);
            }
            stamp.Validate(file);
            rawStore?.Seal();
            using var buildProgress = ImportProgress.Stage(.75, 1, "建立数值列与芯片索引");
            return projection != null ? projection.Complete(records) : DatasetService.Build(items, records);
        }
        catch { rawStore?.Dispose(); throw; }
    }

    private static string LimitText(double? value, string? text) => value?.ToString("R", CultureInfo.InvariantCulture) ?? text ?? "";
    private static string Escape(string value) => value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0
        ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
}
